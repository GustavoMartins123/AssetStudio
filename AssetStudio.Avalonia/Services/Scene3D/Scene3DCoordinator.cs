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
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal enum Scene3DLeavePromptChoice
{
    SendToBatchQueue = 0,
    Discard = 1,
    Cancel = 2
}

internal sealed record Scene3DSnapshotBuildRequest(
    GameObjectNode? SceneRoot,
    GameObjectNode? PreviewTargetNode,
    LazySceneDescriptor? Descriptor,
    string Title,
    bool EntireScene,
    int ReportedRenderers,
    string InitialCountHint,
    IReadOnlyList<SerializedFile> LoadedFilesSnapshot,
    string? CacheFolder,
    ProjectScanResult? ScanResultForCache,
    bool HasCacheFolder,
    string? ProjectRoot,
    string? SceneCacheKey,
    bool CanUseFullScene3DCache);

internal sealed record Scene3DSnapshotBuildResult(
    Scene3DPreviewSnapshot? Snapshot,
    bool LoadedFromCache,
    bool UseStreamingGpuUpload,
    string? CacheSignature);

internal interface IScene3DHost
{
    bool IsClosingOrClosed { get; }
    bool IsWindowVisible { get; }
    bool IsViewportAvailable { get; }
    bool IsSceneModeActive { get; }
    bool IsTransformGizmoDragging { get; }
    AssetsManager AssetsManager { get; }
    SQLiteProjectIndexCache SqliteCache { get; }
    Scene3DPreviewViewModel Scene3DPreview { get; }
    SceneTransformEditorViewModel? DockedTransformEditorVm { get; }
    MaterialEditorViewModel? DockedMaterialEditorVm { get; }
    int MaxCachedPreviewTextureDimension { get; }

    void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal);
    void StatusStripUpdate(string text);
    Task ShowErrorAsync(string title, string message);
    Task<Scene3DLeavePromptChoice> ShowLeaveSceneSessionPromptAsync(int pendingCount);
    Task<bool> ShowOpenModdingHubAfterQueuePromptAsync(int stagedCount, int totalQueued, int distinctFiles);
    Task OpenModdingHubAsync(int initialTabIndex);

    string? ResolveDiskPath(string serializedFileName);
    void RemovePendingFileFromProgressiveQueue(string diskPath);
    Task ExpandLazySceneNodeAsync(GameObjectNode sceneRoot);
    Func<Renderer, Mesh?> CreateSceneMeshResolver();

    AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr);
    AssetHandle? FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr);
    AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle);
    string GetPreviewObjectKey(AssetStudio.Object obj);
    Texture2D? ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr);
    bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null);
    bool ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint);
    List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey);
    AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string materialAssetId);
    Material? ResolveMaterialForPreview(Material rootMat);
    Texture2D? FindTextureForMaterial(Material mat);
    bool IsDecalMeshOrObjectName(string? name);
    string GetPreviewHandleName(string assetId, string fallback);
    float ClampPreviewColor(float channel);
    string? ResolveLazyHandleSourcePath(AssetHandle handle);
    TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(string assetId, int maxDimension, bool isNormalMap);
    TexturePreviewImageResult? LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension, bool isNormalMap);
    byte[]? ConvertPreviewImageToRgbaBytes(TexturePreviewImageResult? image, out int width, out int height, bool preserveAlpha, bool preserveRawAlpha);
    void ConvertBgraToPreviewRgbaInPlace(byte[] bgra, bool preserveAlpha);

    (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes);
    void ApplyScene3DMeshBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch, bool forceGlUpload = false);
    long GetPendingScene3DMeshUploadBytes();
    int GetPendingScene3DTextureUploadCount();
    void ApplyScene3DTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch, bool forceGlUpload = false);
    void NotifyDeferredGlFallbackSyncCompleted(Scene3DPreviewSnapshot snapshot, bool syncedMeshes, bool syncedTextures, bool completedSuccessfully);
    void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot);

    void SetScene3DAnimationFrame(Scene3DAnimationFrame frame);
    void ClearScene3DAnimationFrame();
    void SetAnimationScrubberSmallChange(double smallChange);
    void StartAnimationTimer();
    void StopAnimationTimer();
    Task<AssetItem?> ResolveAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName);
    AssetStudio.Object? ResolveAssetForPreview(AssetItem item);
    void EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? file);

    void StopShaderView();
    void CloseAllDockedEditors(bool restoreLivePreview);
    void ClearDockedAssetSessionEdit();
    void RefreshActiveEditHistory();
    void UpdateSelectedItemEditBadge();
    void ForgetSessionAsset(Scene3DAssetSessionEdit edit);
    void ClearAllViewportOverrides();
    void ApplyLiveTransformOverride(Scene3DLiveTransformOverride liveOverride);
    void RemoveLiveTransformOverride(string sourceFileName, long gameObjectPathId);
    void SyncDockedTransformGizmo();
    void SetSessionMaterialOverride(MaterialLivePreviewOverride liveOverride);
    void RemoveSessionMaterialOverride(string fileName, long pathId);
    string? ResolveCurrentProjectRootForHistory();
    string? TryFindMatchingAddressablesCatalog(string sourceFilePath);
    string DescribeTransformSpecSummary(TransformEditSpec spec);
    string DescribeGameObjectSpecSummary(GameObjectEditSpec spec);
    string DescribeMaterialSpecSummary(MaterialEditSpec spec);
    bool TryResolveLocalTextureEditTarget(
        MaterialPendingLocalTextureEdit localEdit,
        SerializedFile? materialSourceFile,
        string materialDiskPath,
        string? materialSerializedEntryName,
        out string? targetDiskPath,
        out string? targetSerializedEntry);

    ExecutionContextToken CaptureExecutionContextToken() => ExecutionContextToken.Empty;
    ModBatchQueueService? SessionModBatchQueue => null;
}

internal sealed class Scene3DCoordinator : IDisposable
{
    public const int AnimationFrameIntervalMs = 33;

    private readonly Scene3DSessionState _state;
    private readonly IScene3DHost _host;
    private volatile bool _isSuspendedForHiddenTab;

    public Scene3DCoordinator(Scene3DSessionState state, IScene3DHost host)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
    }

    public Scene3DSessionState State => _state;

    public bool IsSessionEditingActive => _host.IsSceneModeActive && _host.IsViewportAvailable;

    public bool IsSuspendedForHiddenTab => _isSuspendedForHiddenTab;

    public bool IsStreamingActive =>
        _state.IsAssetStreamingActive
        || _state.IsMeshStreamingActive
        || Volatile.Read(ref _state.GlMeshFallbackSyncCts) != null
        || Volatile.Read(ref _state.GlTextureFallbackSyncCts) != null;

    public void SuspendForHiddenTab()
    {
        _isSuspendedForHiddenTab = true;
        _state.CancelPendingPreview();
        if (_host.Scene3DPreview.IsLoading)
        {
            _host.Scene3DPreview.EndLoading();
        }
    }

    public void ResumeAfterHiddenTab()
    {
        _isSuspendedForHiddenTab = false;
    }

    public void CancelPendingPreview() => _state.CancelPendingPreview();

    private bool IsExecutionTokenCurrent(ExecutionContextToken captured)
    {
        if (captured.IsEmpty)
        {
            return true;
        }

        var current = _host.CaptureExecutionContextToken();
        if (current.IsEmpty)
        {
            return false;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, current)
            : ExecutionContextValidator.IsSessionCurrent(captured, current);
    }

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
            maxAdditionalFiles: 2048,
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
            ClassIDType.CapsuleCollider, ClassIDType.MeshCollider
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

    public async Task StreamScenePreviewAssetsAsync(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        bool streamMeshes,
        CancellationToken token,
        CancellationTokenSource ownedCts)
    {
        if (_isSuspendedForHiddenTab)
        {
            _state.ReleasePreviewCtsIfCurrent(ownedCts);
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken();
        Interlocked.Increment(ref _state.ActiveStreamCount);
        try
        {
            int totalMeshes = snapshot.UniqueMeshCount;
            int totalTextures = snapshot.UniqueTextures.Count;
            int loadedTexCount = 0;
            var deferred = _host.DeferScene3DInspectionAssets(snapshot, streamMeshes);

            await Task.Run(() =>
            {
                if (streamMeshes && totalMeshes > 0 && !deferred.Meshes)
                {
                    StreamSceneUniqueMeshesStage(snapshot, title, cacheSuffix, token, capturedToken);
                }

                if (totalTextures == 0 || deferred.Textures || _isSuspendedForHiddenTab || !IsExecutionTokenCurrent(capturedToken))
                {
                    return;
                }

                loadedTexCount = StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => token.IsCancellationRequested || _isSuspendedForHiddenTab || !IsExecutionTokenCurrent(capturedToken),
                    cancellationToken: token,
                    onProgress: (done, total) =>
                    {
                        loadedTexCount = done;
                        _host.PostToUi(() =>
                        {
                            if (!_host.IsClosingOrClosed
                                && !token.IsCancellationRequested
                                && !_isSuspendedForHiddenTab
                                && IsExecutionTokenCurrent(capturedToken)
                                && _host.IsSceneModeActive)
                            {
                                _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), {snapshot.UniqueMeshCount:N0} mesh(es), textures {done:N0}/{total:N0}...");
                            }
                        }, Scene3DUiDispatchPriority.Background);
                    });
            }, token);

            if (!_host.IsClosingOrClosed
                && !token.IsCancellationRequested
                && !_isSuspendedForHiddenTab
                && IsExecutionTokenCurrent(capturedToken)
                && _host.IsSceneModeActive)
            {
                _host.PostToUi(() =>
                {
                    if (!_host.IsClosingOrClosed
                        && !token.IsCancellationRequested
                        && !_isSuspendedForHiddenTab
                        && IsExecutionTokenCurrent(capturedToken)
                        && _host.IsSceneModeActive)
                    {
                        string textures = deferred.Textures ? "" : $", {loadedTexCount:N0}/{totalTextures:N0} texture(s)";
                        _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s) ({snapshot.UniqueMeshCount:N0} unique mesh(es){textures}), {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D preview streaming error for '{title}': {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _state.ActiveStreamCount);
            _state.ReleasePreviewCtsIfCurrent(ownedCts);
        }
    }

    private void StreamSceneUniqueMeshesStage(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        CancellationToken token,
        ExecutionContextToken capturedToken)
    {
        Interlocked.Increment(ref _state.ActiveMeshStreamCount);
        try
        {
            Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                mainAssetsManager: _host.AssetsManager,
                snapshot: snapshot,
                resolveDiskPathByFileName: _host.ResolveDiskPath,
                onMeshBatch: batch =>
                {
                    if (!token.IsCancellationRequested
                        && !_isSuspendedForHiddenTab
                        && IsExecutionTokenCurrent(capturedToken))
                    {
                        _host.ApplyScene3DMeshBatch(snapshot, batch);
                    }
                },
                getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                onProgress: (done, total) =>
                {
                    _host.PostToUi(() =>
                    {
                        if (!_host.IsClosingOrClosed
                            && !token.IsCancellationRequested
                            && !_isSuspendedForHiddenTab
                            && IsExecutionTokenCurrent(capturedToken)
                            && _host.IsSceneModeActive)
                        {
                            _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), meshes {done:N0}/{total:N0}...");
                        }
                    }, Scene3DUiDispatchPriority.Background);
                },
                cancellationToken: token);
        }
        finally
        {
            Interlocked.Decrement(ref _state.ActiveMeshStreamCount);
            if (!_host.IsClosingOrClosed
                && !token.IsCancellationRequested
                && !_isSuspendedForHiddenTab
                && IsExecutionTokenCurrent(capturedToken))
            {
                _host.OnScene3DMeshStreamingCompleted(snapshot);
            }
        }
    }

    public void RequestGlFallbackSync(Scene3DPreviewSnapshot snapshot, bool needMeshes, bool needTextures)
    {
        if (snapshot == null || (!needMeshes && !needTextures) || _host.IsClosingOrClosed || !_host.IsViewportAvailable || _isSuspendedForHiddenTab)
        {
            return;
        }

        if (needMeshes)
        {
            StartGlFallbackMeshSync(snapshot);
        }

        if (needTextures)
        {
            StartGlFallbackTextureSync(snapshot);
        }
    }

    private void StartGlFallbackMeshSync(Scene3DPreviewSnapshot snapshot)
    {
        var capturedToken = _host.CaptureExecutionContextToken();
        var meshCts = _state.ReplaceGlMeshFallbackSyncCts(new CancellationTokenSource())!;
        var meshToken = meshCts.Token;
        _ = Task.Run(() =>
        {
            bool completed = false;
            try
            {
                if (snapshot.UniqueMeshCount > 0 && !_isSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken))
                {
                    Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                        mainAssetsManager: _host.AssetsManager,
                        snapshot: snapshot,
                        resolveDiskPathByFileName: _host.ResolveDiskPath,
                        onMeshBatch: batch =>
                        {
                            if (!meshToken.IsCancellationRequested
                                && !_isSuspendedForHiddenTab
                                && IsExecutionTokenCurrent(capturedToken))
                            {
                                _host.ApplyScene3DMeshBatch(snapshot, batch, forceGlUpload: true);
                            }
                        },
                        getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                        cancellationToken: meshToken);
                }
                completed = !meshToken.IsCancellationRequested && !_isSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D OpenGL fallback mesh sync error: {ex.Message}");
            }
            finally
            {
                if (!_host.IsClosingOrClosed && IsExecutionTokenCurrent(capturedToken))
                {
                    _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: true, syncedTextures: false, completedSuccessfully: completed);
                }
                _state.ReleaseGlMeshFallbackSyncCtsIfCurrent(meshCts);
            }
        }, meshToken);
    }

    private void StartGlFallbackTextureSync(Scene3DPreviewSnapshot snapshot)
    {
        var capturedToken = _host.CaptureExecutionContextToken();
        var texCts = _state.ReplaceGlTextureFallbackSyncCts(new CancellationTokenSource())!;
        var texToken = texCts.Token;
        _ = Task.Run(() =>
        {
            bool completed = false;
            try
            {
                if (snapshot.UniqueTextureCount > 0 && !_isSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken))
                {
                    StreamSnapshotTexturesToGpu(
                        snapshot,
                        shouldCancel: () => texToken.IsCancellationRequested || _isSuspendedForHiddenTab || !IsExecutionTokenCurrent(capturedToken),
                        forceGlUpload: true,
                        cancellationToken: texToken);
                }
                completed = !texToken.IsCancellationRequested && !_isSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D OpenGL fallback texture sync error: {ex.Message}");
            }
            finally
            {
                if (!_host.IsClosingOrClosed && IsExecutionTokenCurrent(capturedToken))
                {
                    _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: false, syncedTextures: true, completedSuccessfully: completed);
                }
                _state.ReleaseGlTextureFallbackSyncCtsIfCurrent(texCts);
            }
        }, texToken);
    }

    private readonly record struct ColdTextureRequest(
        int TexIndex,
        string SfName,
        long PathId,
        bool PreserveAlpha,
        bool IsNormalMap,
        bool IsBaseMap,
        bool IsMaskMap);

    public int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default)
    {
        if (snapshot == null || snapshot.UniqueTextures.Count == 0 || !_host.IsViewportAvailable)
        {
            return 0;
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var (baseMapTextureIndices, maskTextureIndices, prioritizedTextures) = BuildPrioritizedTextureList(snapshot, textureIndexFilter);
        var pendingBatch = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(24);
        var coldMissesByDiskPath = new Dictionary<string, List<ColdTextureRequest>>(StringComparer.OrdinalIgnoreCase);
        var coldMissDiskOrder = new List<string>(32);
        var coldMissesNoDisk = new List<ColdTextureRequest>();
        int loadedTexCount = 0;

        void FlushBatch(bool force)
        {
            if (pendingBatch.Count == 0 || (!force && pendingBatch.Count < 16))
            {
                return;
            }

            WaitForTextureBackpressure(shouldCancel);
            if (shouldCancel()) return;

            var batchCopy = pendingBatch.ToArray();
            pendingBatch.Clear();
            if (onTextureBatch != null)
                onTextureBatch(batchCopy);
            else
                _host.ApplyScene3DTextureBatch(snapshot, batchCopy, forceGlUpload);
            onProgress?.Invoke(loadedTexCount, totalTextures);
        }

        ProcessWarmAndInMemoryTexturesPass(
            snapshot, prioritizedTextures, baseMapTextureIndices, maskTextureIndices,
            shouldCancel, cancellationToken, pendingBatch, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
            FlushBatch, ref loadedTexCount);
        if (shouldCancel()) return loadedTexCount;

        FlushBatch(force: true);

        StreamColdBundleTexturesPass(
            coldMissDiskOrder, coldMissesByDiskPath, shouldCancel, pendingBatch, FlushBatch, ref loadedTexCount);
        if (shouldCancel()) return loadedTexCount;

        ProcessNonDiskTexturesPass(
            coldMissesNoDisk, shouldCancel, pendingBatch, FlushBatch, ref loadedTexCount);

        FlushBatch(force: true);
        if (_host.AssetsManager.LazyLoading)
        {
            snapshot.ReleaseRetainedUnityAssets();
        }

        return loadedTexCount;
    }

    private void WaitForTextureBackpressure(Func<bool> shouldCancel)
    {
        int waits = 0;
        while (!shouldCancel()
            && _host.GetPendingScene3DTextureUploadCount() >= 24
            && waits++ < 250)
        {
            Thread.Sleep(10);
        }
    }

    private static (HashSet<int> BaseMaps, HashSet<int> MaskMaps, List<Scene3DTextureRef> Prioritized) BuildPrioritizedTextureList(
        Scene3DPreviewSnapshot snapshot,
        Func<int, bool>? textureIndexFilter)
    {
        var baseMapTextureIndices = new HashSet<int>();
        var maskTextureIndices = new HashSet<int>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var renderItem = snapshot.Items[i];
            if (renderItem == null) continue;
            if (renderItem.TextureIndex >= 0) baseMapTextureIndices.Add(renderItem.TextureIndex);
            if (renderItem.MaskTextureIndex >= 0) maskTextureIndices.Add(renderItem.MaskTextureIndex);
            if (renderItem.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    (map.Srgb ? baseMapTextureIndices : maskTextureIndices).Add(map.TextureIndex);
                }
            }
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var prioritized = new List<Scene3DTextureRef>(totalTextures);
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if ((textureIndexFilter == null || textureIndexFilter(texRef.TextureIndex))
                && baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritized.Add(texRef);
            }
        }
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if ((textureIndexFilter == null || textureIndexFilter(texRef.TextureIndex))
                && !baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritized.Add(texRef);
            }
        }

        return (baseMapTextureIndices, maskTextureIndices, prioritized);
    }

    private void ProcessWarmAndInMemoryTexturesPass(
        Scene3DPreviewSnapshot snapshot,
        List<Scene3DTextureRef> prioritizedTextures,
        HashSet<int> baseMapTextureIndices,
        HashSet<int> maskTextureIndices,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        List<string> coldMissDiskOrder,
        List<ColdTextureRequest> coldMissesNoDisk,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int i = 0; i < prioritizedTextures.Count; i++)
        {
            if (shouldCancel()) return;
            var texRef = prioritizedTextures[i];
            if (texRef.TerrainMeshIndex >= 0)
            {
                using var terrainAssets = new Scene3DShaderAssetSession(_host.AssetsManager, _host.ResolveDiskPath);
                var paint = terrainAssets.ReadTerrainAlbedo(
                    snapshot.UniqueMeshes[texRef.TerrainMeshIndex],
                    TerrainMeshConverter.DefaultMaxBakedTextureSize,
                    cancellationToken);
                _host.ConvertBgraToPreviewRgbaInPlace(paint.Bgra, false);
                pendingBatch.Add((texRef.TextureIndex, paint.Bgra, paint.Width, paint.Height, false));
                loadedTexCount++;
                flushBatch(false);
                continue;
            }
            if (string.IsNullOrWhiteSpace(texRef.AssetUniqueId)) continue;

            bool isBaseMap = baseMapTextureIndices.Contains(texRef.TextureIndex);
            bool isMaskMap = maskTextureIndices.Contains(texRef.TextureIndex);
            bool preserveRawAlpha = texRef.PreserveAlpha || isBaseMap || isMaskMap;

            if (TryDecodeWarmOrDirectTexture(snapshot, texRef, preserveRawAlpha, pendingBatch))
            {
                loadedTexCount++;
                flushBatch(false);
                continue;
            }

            QueueColdTextureMiss(texRef, isBaseMap, isMaskMap, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk);
        }
    }

    private bool TryDecodeWarmOrDirectTexture(
        Scene3DPreviewSnapshot snapshot,
        Scene3DTextureRef texRef,
        bool preserveRawAlpha,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch)
    {
        if (_host.AssetsManager.LazyLoading)
        {
            try
            {
                using var cachedThumb = _host.TryLoadCachedTexturePreviewThumbnailByAssetId(
                    texRef.AssetUniqueId, _host.MaxCachedPreviewTextureDimension, texRef.IsNormalMap);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(cachedThumb, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                    return true;
                }
            }
            catch
            {
            }
        }

        if (snapshot.DirectTexturesByIndex != null
            && snapshot.DirectTexturesByIndex.TryGetValue(texRef.TextureIndex, out var directTex)
            && directTex != null)
        {
            try
            {
                using var previewImg = _host.LoadTexturePreviewThumbnail(
                    directTex, _host.MaxCachedPreviewTextureDimension, texRef.IsNormalMap);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private void QueueColdTextureMiss(
        Scene3DTextureRef texRef,
        bool isBaseMap,
        bool isMaskMap,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        List<string> coldMissDiskOrder,
        List<ColdTextureRequest> coldMissesNoDisk)
    {
        string? sfName = null;
        long pathId = 0;
        string? diskPath = null;

        var handle = _host.AssetsManager.ProjectIndex.GetHandle(texRef.AssetUniqueId);
        if (handle != null)
        {
            sfName = handle.SerializedFileName;
            pathId = handle.PathID;
            diskPath = _host.ResolveLazyHandleSourcePath(handle)
                ?? (!string.IsNullOrWhiteSpace(sfName) ? _host.ResolveDiskPath(sfName) : null);
        }
        else if (TryParseSceneAssetUniqueId(texRef.AssetUniqueId, out var parsedSf, out var parsedPid))
        {
            sfName = parsedSf;
            pathId = parsedPid;
            diskPath = _host.ResolveDiskPath(parsedSf);
        }

        if (string.IsNullOrWhiteSpace(sfName) || pathId == 0)
        {
            return;
        }

        var request = new ColdTextureRequest(texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap);
        if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            if (!coldMissesByDiskPath.TryGetValue(diskPath, out var list))
            {
                list = new List<ColdTextureRequest>(4);
                coldMissesByDiskPath[diskPath] = list;
                coldMissDiskOrder.Add(diskPath);
            }
            list.Add(request);
        }
        else
        {
            coldMissesNoDisk.Add(request);
        }
    }

    private void StreamColdBundleTexturesPass(
        List<string> coldMissDiskOrder,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        Func<bool> shouldCancel,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int g = 0; g < coldMissDiskOrder.Count; g++)
        {
            if (shouldCancel()) return;
            string diskPath = coldMissDiskOrder[g];
            var items = coldMissesByDiskPath[diskPath];
            using var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: _host.AssetsManager.ProjectRoot,
                specifyUnityVersion: _host.AssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: _host.AssetsManager.TypeTreeStore,
                serializedFilesOnly: false,
                lazyBlockDecompression: true);
            if (scope == null) continue;

            for (int i = 0; i < items.Count; i++)
            {
                if (shouldCancel()) return;
                var item = items[i];
                try
                {
                    var tex = scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false);
                    if (tex != null && TryConvertDecodedTexture(tex, item, pendingBatch))
                    {
                        loadedTexCount++;
                        flushBatch(false);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private void ProcessNonDiskTexturesPass(
        List<ColdTextureRequest> coldMissesNoDisk,
        Func<bool> shouldCancel,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int i = 0; i < coldMissesNoDisk.Count; i++)
        {
            if (shouldCancel()) return;
            var item = coldMissesNoDisk[i];
            try
            {
                if (_host.AssetsManager.TryFindSerializedFile(item.SfName, null, out var sf) && sf != null)
                {
                    Texture2D? tex = null;
                    if (sf.TryGetObject(item.PathId, out var existing) && existing is Texture2D existingTex)
                    {
                        tex = existingTex;
                    }
                    else if (sf.reader != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(item.PathId, out var info))
                    {
                        using var localReader = sf.reader.Clone();
                        tex = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Texture2D;
                    }

                    if (tex != null && TryConvertDecodedTexture(tex, item, pendingBatch))
                    {
                        loadedTexCount++;
                        flushBatch(false);
                    }
                }
            }
            catch
            {
            }
        }
    }

    private bool TryConvertDecodedTexture(
        Texture2D tex,
        ColdTextureRequest item,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch)
    {
        using var previewImg = _host.LoadTexturePreviewThumbnail(tex, _host.MaxCachedPreviewTextureDimension, item.IsNormalMap);
        var rgba = _host.ConvertPreviewImageToRgbaBytes(
            previewImg, out var tw, out var th, item.PreserveAlpha,
            preserveRawAlpha: item.PreserveAlpha || item.IsBaseMap || item.IsMaskMap);
        if (rgba == null) return false;
        pendingBatch.Add((item.TexIndex, rgba, tw, th, item.PreserveAlpha));
        return true;
    }

    public Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        var displayMat = _host.ResolveMaterialForPreview(rootMat) ?? rootMat;
        var pbr = MaterialPbrApproximationResolver.Resolve(displayMat);

        var (baseTexId, directBaseTex) = ResolveUnifiedBaseTexture(displayMat, pbr);
        var (normalTexId, directNormalTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.NormalSlot?.PropertyName, Scene3DSceneBuilder.NormalTextureSlotOrder);
        var (maskTexId, directMaskTex, maskPackingKind) = ResolveUnifiedMaskTexture(displayMat, pbr);
        var (emissionTexId, directEmissionTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.EmissionSlot?.PropertyName, Scene3DSceneBuilder.EmissionTextureSlotOrder);

        string matSfName = rootMat.assetsFile?.fileName ?? string.Empty;
        string matAssetId = rootMat.assetsFile != null ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID) : string.Empty;
        bool preserveAlpha = _host.IsDecalMeshOrObjectName(meshOrObjectNameHint) || _host.ShouldPreserveMaterialTextureAlpha(displayMat);

        var surface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: pbr,
            materialName: rootMat.m_Name ?? string.Empty,
            materialSourceFileName: matSfName,
            materialPathId: rootMat.m_PathID,
            materialAssetId: matAssetId,
            baseTexAssetId: baseTexId,
            normalTexAssetId: normalTexId,
            maskTexAssetId: maskTexId,
            maskPackingKind: maskPackingKind,
            emissionTexAssetId: emissionTexId,
            preserveAlpha: preserveAlpha);

        return surface with
        {
            DirectTexture = directBaseTex,
            DirectNormalTexture = directNormalTex,
            DirectMaskTexture = directMaskTex,
            HdrpLit = pbr.HdrpLit?.ResolveMaps(map =>
            {
                string textureId = string.Empty;
                Texture2D? texture = null;
                TryResolveMaterialSlotTexture(displayMat, map.Property, ref textureId, ref texture);
                return map with { AssetId = textureId, Texture = texture };
            }),
            DirectEmissionTexture = directEmissionTex
        };
    }

    private (string TexId, Texture2D? DirectTex) ResolveUnifiedBaseTexture(Material displayMat, MaterialPbrSurface pbr)
    {
        var (texId, directTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.BaseColorSlot?.PropertyName, MaterialPreviewBuilder.PreferredTextureSlots);
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            var foundTex = _host.FindTextureForMaterial(displayMat);
            if (foundTex != null)
            {
                directTex = foundTex;
                texId = _host.GetPreviewObjectKey(foundTex);
            }
        }
        return (texId, directTex);
    }

    private (string TexId, Texture2D? DirectTex, int PackingKind) ResolveUnifiedMaskTexture(Material displayMat, MaterialPbrSurface pbr)
    {
        string maskTexId = string.Empty;
        Texture2D? directMaskTex = null;
        int maskPackingKind = 0;

        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            TryResolveMaterialSlotTexture(displayMat, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, ref maskTexId, ref directMaskTex);
            if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
            {
                return (maskTexId, directMaskTex, Scene3DSceneBuilder.MapMaskPackingKind(pbr.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName));
            }
        }

        (string[] Slots, int Kind)[] orderedPackings =
        [
            (Scene3DSceneBuilder.HdrpMaskTextureSlotOrder, 2),
            (Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder, 3),
            (Scene3DSceneBuilder.UnityMetallicGlossSlotOrder, 1)
        ];
        for (int p = 0; p < orderedPackings.Length; p++)
        {
            foreach (var slot in orderedPackings[p].Slots)
            {
                TryResolveMaterialSlotTexture(displayMat, slot, ref maskTexId, ref directMaskTex);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
                {
                    return (maskTexId, directMaskTex, orderedPackings[p].Kind);
                }
            }
        }

        (maskTexId, directMaskTex) = ResolveUnifiedSlotWithFallback(displayMat, pbr.OcclusionSlot?.PropertyName, Scene3DSceneBuilder.OcclusionTextureSlotOrder);
        if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
        {
            maskPackingKind = 4;
        }
        return (maskTexId, directMaskTex, maskPackingKind);
    }

    private (string TexId, Texture2D? DirectTex) ResolveUnifiedSlotWithFallback(
        Material displayMat,
        string? preferredSlot,
        IEnumerable<string> fallbackSlots)
    {
        string texId = string.Empty;
        Texture2D? directTex = null;
        TryResolveMaterialSlotTexture(displayMat, preferredSlot, ref texId, ref directTex);
        if (string.IsNullOrEmpty(texId) && directTex == null)
        {
            foreach (var slot in fallbackSlots)
            {
                TryResolveMaterialSlotTexture(displayMat, slot, ref texId, ref directTex);
                if (!string.IsNullOrEmpty(texId) || directTex != null) break;
            }
        }
        return (texId, directTex);
    }

    private void TryResolveMaterialSlotTexture(
        Material displayMat,
        string? slotName,
        ref string texId,
        ref Texture2D? directTex)
    {
        if (string.IsNullOrWhiteSpace(slotName) || !string.IsNullOrEmpty(texId) || directTex != null)
        {
            return;
        }

        var envs = displayMat.m_SavedProperties?.m_TexEnvs;
        if (envs == null) return;
        for (int i = 0; i < envs.Length; i++)
        {
            if (!string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase)) continue;
            var pptr = envs[i].Value?.m_Texture;
            if (pptr == null || pptr.IsNull) continue;

            var handle = _host.FindTextureHandleForPPtr(displayMat, pptr);
            if (handle != null && !string.IsNullOrWhiteSpace(handle.UniqueID))
            {
                texId = handle.UniqueID;
                return;
            }

            var fallback = _host.ResolveTexturePPtrForPreview(displayMat, pptr);
            if (fallback != null)
            {
                directTex = fallback;
                texId = _host.GetPreviewObjectKey(fallback);
                return;
            }
        }
    }

    public Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        if (!string.IsNullOrWhiteSpace(slot.MaterialAssetId))
        {
            var matHandle = _host.ResolveMaterialHandleByAssetIdForPreview(slot.MaterialAssetId);
            if (matHandle?.RealObject is Material loadedInMem)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedInMem, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }

            if (matHandle != null && _host.ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedMat, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }
        }

        Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var matSfName, out var matPathId);
        var (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset) =
            ReadCachedMaterialTextureSlots(slot, cacheFolder, cacheSignature);

        string baseTexId = !string.IsNullOrWhiteSpace(slot.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.MainTextureSlotName)
            ? slot.MainTextureAssetId
            : string.Empty;
        string matName = !string.IsNullOrWhiteSpace(slot.MaterialName)
            ? slot.MaterialName
            : (!string.IsNullOrWhiteSpace(slot.MaterialAssetId) ? _host.GetPreviewHandleName(slot.MaterialAssetId, "Material") : string.Empty);

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), matName, shaderName);
        bool preserveAlpha = _host.ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshOrObjectNameHint)
            || inferredAlpha != MaterialPbrAlphaMode.Opaque;
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque ? MaterialPbrAlphaMode.Mask : inferredAlpha;
        bool isUnlit = !string.IsNullOrWhiteSpace(shaderName) && shaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(null, matName, shaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(null, effectiveAlpha, matName, shaderName);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit, isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(baseTexId),
            hasSecondaryPbrMaps: !string.IsNullOrEmpty(normalTexId) || !string.IsNullOrEmpty(maskTexId) || !string.IsNullOrEmpty(emissionTexId),
            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(shaderName) || !string.IsNullOrWhiteSpace(matName));

        var baseColor = new Vector4(
            _host.ClampPreviewColor(slot.BaseColorR),
            _host.ClampPreviewColor(slot.BaseColorG),
            _host.ClampPreviewColor(slot.BaseColorB),
            _host.ClampPreviewColor(slot.BaseColorA));

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: baseTexId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: matName,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(emissionTexId) ? Vector3.One : default,
            NormalTextureAssetId: normalTexId,
            MaskTextureAssetId: maskTexId,
            MaskPackingKind: maskPackingKind,
            EmissionTextureAssetId: emissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: shaderName,
            MaterialAssetId: slot.MaterialAssetId ?? string.Empty,
            MaterialSourceFileName: matSfName,
            MaterialPathId: matPathId);
    }

    private (string NormalTexId, string MaskTexId, int MaskPackingKind, string EmissionTexId, string ShaderName, Vector4 UvScaleOffset)
        ReadCachedMaterialTextureSlots(ResolvedMeshSubMeshMaterial slot, string? cacheFolder, string? cacheSignature)
    {
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        int maskPackingKind = 0;
        string emissionTexId = string.Empty;
        string shaderName = string.Empty;
        var uvScaleOffset = new Vector4(1f, 1f, 0f, 0f);

        if (string.IsNullOrWhiteSpace(slot.MaterialAssetId)
            || string.IsNullOrWhiteSpace(cacheFolder)
            || string.IsNullOrWhiteSpace(cacheSignature))
        {
            return (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset);
        }

        var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, slot.MaterialAssetId);
        if (cachedMat != null)
        {
            shaderName = cachedMat.ShaderName ?? string.Empty;
        }

        var texSlots = _host.SqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, slot.MaterialAssetId);
        for (int i = 0; i < texSlots.Count; i++)
        {
            var ts = texSlots[i];
            if (string.IsNullOrWhiteSpace(ts.SlotName) || string.IsNullOrWhiteSpace(ts.TextureAssetId)) continue;
            if (string.Equals(ts.SlotName, slot.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ts.TextureAssetId, slot.MainTextureAssetId, StringComparison.Ordinal))
            {
                float sx = float.IsFinite(ts.ScaleX) && MathF.Abs(ts.ScaleX) > 1e-5f ? ts.ScaleX : 1f;
                float sy = float.IsFinite(ts.ScaleY) && MathF.Abs(ts.ScaleY) > 1e-5f ? ts.ScaleY : 1f;
                float ox = float.IsFinite(ts.OffsetX) ? ts.OffsetX : 0f;
                float oy = float.IsFinite(ts.OffsetY) ? ts.OffsetY : 0f;
                uvScaleOffset = new Vector4(sx, sy, ox, oy);
            }
            else if (string.IsNullOrEmpty(normalTexId) && Scene3DSceneBuilder.NormalTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                normalTexId = ts.TextureAssetId;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 2;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 3;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 1;
            }
            else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                maskTexId = ts.TextureAssetId;
                maskPackingKind = 4;
            }
            else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
            {
                emissionTexId = ts.TextureAssetId;
            }
        }

        return (normalTexId, maskTexId, maskPackingKind, emissionTexId, shaderName, uvScaleOffset);
    }

    public async Task PrepareAnimationAsync(Scene3DRenderItem item)
    {
        if (_host.IsClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        int generation = ++_state.AnimationGeneration;
        var snapshot = _host.Scene3DPreview.CurrentSnapshot;
        _host.StatusStripUpdate($"Looking for animations on '{item.Name}'...");
        var goItem = await _host.ResolveAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        var go = goItem == null ? null : goItem.Asset as GameObject ?? _host.ResolveAssetForPreview(goItem) as GameObject;
        if (go == null)
        {
            _host.StatusStripUpdate($"Could not load GameObject '{item.Name}' to look for animations.");
            return;
        }

        var clipSet = await Task.Run(() =>
        {
            try
            {
                return Scene3DAnimationClipSet.Find(go, candidate =>
                {
                    _host.EnsureLocalHierarchyObjectsLoadedForFile(candidate.assetsFile);
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(candidate);
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D animation lookup failed: {ex.Message}");
                return null;
            }
        });
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        if (clipSet == null)
        {
            _host.StatusStripUpdate($"'{item.Name}' and its parents have no Animator or Animation clips.");
            return;
        }

        if (!ReferenceEquals(_state.AnimationClipSet?.Root, clipSet.Root))
        {
            _state.AnimationRig = null;
        }

        _state.AnimationClipSet = clipSet;
        var choices = clipSet.Clips
            .Select((clip, index) => new Scene3DAnimationChoice(
                string.IsNullOrWhiteSpace(clip.m_Name) ? $"Clip {index + 1}" : clip.m_Name, index))
            .ToList();
        _host.Scene3DPreview.SetAnimationChoices(choices, choices.Count == 1 ? choices[0] : null);
        _host.StatusStripUpdate(choices.Count == 1
            ? $"Playing the only clip of '{clipSet.OwnerName}'."
            : $"'{clipSet.OwnerName}' has {choices.Count} clips. Pick one in the list next to Animate.");
        if (choices.Count == 1)
        {
            await PlayAnimationChoiceAsync(choices[0]);
        }
    }

    public async Task PlayAnimationChoiceAsync(Scene3DAnimationChoice choice)
    {
        var clipSet = _state.AnimationClipSet;
        var snapshot = _host.Scene3DPreview.CurrentSnapshot;
        if (_host.IsClosingOrClosed || choice == null || clipSet == null || snapshot == null
            || (uint)choice.Index >= (uint)clipSet.Clips.Count)
        {
            return;
        }

        int generation = ++_state.AnimationGeneration;
        var clip = clipSet.Clips[choice.Index];
        var existingRig = _state.AnimationRig;
        _host.StatusStripUpdate($"Preparing clip '{choice.Name}'...");
        var prepared = await Task.Run(() =>
        {
            try
            {
                var rig = existingRig ?? Scene3DAnimationRig.Build(clipSet.Root);
                var playback = Scene3DAnimationPlayback.Create(rig, clip, clipSet.Avatar, snapshot, out string reason);
                return (Rig: rig, Playback: playback, FirstFrame: playback?.Evaluate(0f), Reason: reason);
            }
            catch (Exception ex)
            {
                return (Rig: existingRig, Playback: (Scene3DAnimationPlayback?)null, FirstFrame: (Scene3DAnimationFrame?)null, Reason: ex.Message);
            }
        });
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        _state.AnimationRig = prepared.Rig;
        if (prepared.Playback == null || prepared.FirstFrame == null)
        {
            _host.StatusStripUpdate($"Could not play '{choice.Name}': {prepared.Reason}");
            return;
        }

        StopAnimation(keepChoices: true);
        var scene = _host.Scene3DPreview;
        scene.AnimationClipName = prepared.Playback.ClipName;
        scene.AnimationDuration = prepared.Playback.Duration;
        scene.AnimationFrameCount = prepared.Playback.FrameCount;
        double scrubRate = prepared.Playback.SampleRate > 0.0 ? prepared.Playback.SampleRate : FrameTimelineClock.DefaultFps;
        _host.SetAnimationScrubberSmallChange(1.0 / scrubRate);
        _state.AnimationPlayback = prepared.Playback;
        _state.AnimationClock.Configure(
            prepared.Playback.FrameCount, prepared.Playback.SampleRate, prepared.Playback.Duration,
            scene.AnimationLooping, scene.AnimationSpeed);
        scene.IsAnimationPlaying = true;
        _host.SetScene3DAnimationFrame(prepared.FirstFrame);
        ApplyAnimationTime(_state.AnimationClock.Play(), render: false);
        _host.StatusStripUpdate($"Playing '{prepared.Playback.ClipName}' on {prepared.Playback.AnimatedObjectCount} object(s).");
    }

    public void ApplyAnimationTime(FrameTimelineSnapshot timeline, bool render = true)
    {
        var playback = _state.AnimationPlayback;
        if (playback == null || _host.IsClosingOrClosed)
        {
            return;
        }

        var scene = _host.Scene3DPreview;
        scene.IsAnimationPaused = !timeline.IsPlaying;
        scene.SetAnimationPosition(timeline.CurrentTimeSeconds);
        scene.AnimationStatusText = string.Create(
            CultureInfo.InvariantCulture,
            $"{timeline.CurrentTimeSeconds:0.00} / {playback.Duration:0.00} s{(timeline.IsCompleted ? " (end)" : "")}");
        if (timeline.IsPlaying) _host.StartAnimationTimer();
        else _host.StopAnimationTimer();

        if (render)
        {
            _state.AnimationPendingTime = (float)timeline.CurrentTimeSeconds;
            _ = RenderAnimationFramesAsync();
        }
    }

    private async Task RenderAnimationFramesAsync()
    {
        if (_state.AnimationEvaluating) return;

        _state.AnimationEvaluating = true;
        try
        {
            while (_state.AnimationPendingTime is float time && _state.AnimationPlayback is { } playback && !_host.IsClosingOrClosed)
            {
                _state.AnimationPendingTime = null;
                long seekGeneration = _state.AnimationClock.SeekGeneration;
                var frame = await Task.Run(() => playback.Evaluate(time));
                if (ReferenceEquals(playback, _state.AnimationPlayback)
                    && seekGeneration == _state.AnimationClock.SeekGeneration
                    && !_host.IsClosingOrClosed)
                {
                    _host.SetScene3DAnimationFrame(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D animation frame failed: {ex.Message}");
        }
        finally
        {
            _state.AnimationEvaluating = false;
        }
    }

    public void ToggleAnimationPause()
    {
        if (_state.AnimationPlayback is not { Duration: > 0f }) return;
        var timeline = _state.AnimationClock.IsPlaying ? _state.AnimationClock.Pause() : _state.AnimationClock.Play();
        ApplyAnimationTime(timeline);
    }

    public void StepAnimation(int direction)
    {
        if (_state.AnimationPlayback is not { FrameCount: > 1 } playback) return;

        _state.AnimationResumeAfterScrub = false;
        var timeline = _state.AnimationClock.Pause();
        if (timeline.CurrentTimeSeconds >= playback.Duration)
        {
            timeline = direction < 0
                ? _state.AnimationClock.SeekFrame(playback.FrameCount - 2)
                : _state.AnimationClock.SeekTime(_state.AnimationClock.IsLooping ? 0.0 : playback.Duration);
        }
        else
        {
            timeline = _state.AnimationClock.StepFrame(direction);
            if (timeline.CurrentFrame == playback.FrameCount - 1)
            {
                timeline = _state.AnimationClock.SeekTime(playback.Duration);
            }
        }

        ApplyAnimationTime(timeline);
    }

    public void OnAnimationLoopChanged(bool looping)
    {
        _state.AnimationClock.SetLooping(looping);
        if (_state.AnimationPlayback is { } playback && _state.AnimationClock.CurrentTimeSeconds >= playback.Duration)
        {
            ApplyAnimationTime(_state.AnimationClock.SeekTime(playback.Duration));
        }
    }

    public void OnAnimationScrubStarted()
    {
        _state.AnimationResumeAfterScrub = _state.AnimationClock.IsPlaying;
        if (_state.AnimationResumeAfterScrub)
        {
            _state.AnimationClock.Pause();
            _host.StopAnimationTimer();
        }
    }

    public void OnAnimationScrubCompleted()
    {
        if (_state.AnimationResumeAfterScrub && !_state.AnimationClock.IsCompleted)
        {
            ApplyAnimationTime(_state.AnimationClock.Play());
        }
        _state.AnimationResumeAfterScrub = false;
    }

    public void StopAnimation(bool keepChoices = false)
    {
        _state.AnimationGeneration++;
        _host.StopAnimationTimer();
        _state.AnimationClock.Stop();
        _state.AnimationPendingTime = null;
        _state.AnimationResumeAfterScrub = false;
        bool wasPlaying = _state.AnimationPlayback != null;
        _state.AnimationPlayback = null;
        var scene = _host.Scene3DPreview;
        scene.IsAnimationPlaying = false;
        scene.AnimationClipName = string.Empty;
        scene.AnimationDuration = 0.0;
        scene.AnimationFrameCount = 0;
        scene.SetAnimationPosition(0.0);
        scene.AnimationStatusText = string.Empty;
        if (!keepChoices)
        {
            _state.AnimationClipSet = null;
            _state.AnimationRig = null;
            scene.SetAnimationChoices(Array.Empty<Scene3DAnimationChoice>());
        }

        if (wasPlaying)
        {
            _host.ClearScene3DAnimationFrame();
        }
    }

    public void OnSessionEditsChanged()
    {
        _host.Scene3DPreview.PendingEditCount = _state.SessionEdits.PendingCount;
        _host.Scene3DPreview.QueuedEditCount = _state.SessionEdits.QueuedCount;
        _host.UpdateSelectedItemEditBadge();
    }

    public void ResetSessionEdits(bool stopShaderView = true)
    {
        StopAnimation();
        if (stopShaderView)
        {
            _host.StopShaderView();
        }
        _state.DockedTransformSessionEdit = null;
        _state.DockedMaterialSessionEdit = null;
        _host.ClearDockedAssetSessionEdit();
        _state.SessionEdits.Clear();
        _host.Scene3DPreview.PendingEditCount = 0;
        _host.Scene3DPreview.QueuedEditCount = 0;
        _host.Scene3DPreview.SelectedItemEditBadge = string.Empty;
        _host.RefreshActiveEditHistory();
    }

    public void DiscardSessionEdits()
    {
        _host.CloseAllDockedEditors(restoreLivePreview: true);
        ResetSessionEdits(stopShaderView: false);
        _host.ClearAllViewportOverrides();
    }

    public static Scene3DTransformEditState CreateTransformEditState(SceneTransformEditorViewModel vm) =>
        new(vm.CurrentLocalPosition, vm.CurrentLocalRotation, vm.CurrentLocalScale, vm.IsActive, vm.Layer);

    public void AttachSessionToTransformEditor(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName,
        Vector3 initialLocalPos,
        Quaternion initialLocalRot,
        Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer)
    {
        _state.DockedTransformSessionEdit = null;
        if (!IsSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath)) return;

        var edit = _state.SessionEdits.GetOrAddTransform(
            vm.ObjectName, vm.SourceFileName, vm.GameObjectPathId, vm.TransformPathId,
            sourcePath, serializedEntryName, vm.ParentWorldMatrixLH,
            new Scene3DTransformEditState(initialLocalPos, initialLocalRot, initialLocalScale, initialIsActive, Math.Clamp(initialLayer, 0, 31)));
        _state.DockedTransformSessionEdit = edit;
        _state.SessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }
    }

    public void ApplyTransformStateToEditor(SceneTransformEditorViewModel vm, Scene3DTransformEditState state)
    {
        bool previous = _state.SuppressSessionCommit;
        _state.SuppressSessionCommit = true;
        try
        {
            vm.ApplyFromGizmo(state.LocalPosition, state.LocalRotation, state.LocalScale);
            vm.IsActive = state.IsActive;
            vm.Layer = state.Layer;
        }
        finally
        {
            _state.SuppressSessionCommit = previous;
        }
    }

    public bool TryHandleTransformLivePreview(SceneTransformEditorViewModel vm)
    {
        var edit = _state.DockedTransformSessionEdit;
        if (edit == null || !IsSessionEditingActive) return false;

        if (!_state.SuppressSessionCommit)
        {
            _state.SessionEdits.CommitTransformState(edit, CreateTransformEditState(vm));
        }

        SyncTransformRenderer(edit);
        return true;
    }

    public void SyncTransformRenderer(Scene3DTransformSessionEdit edit)
    {
        if (!_host.IsViewportAvailable) return;

        var openVm = _host.DockedTransformEditorVm;
        bool editorShowsOriginal = openVm != null && ReferenceEquals(_state.DockedTransformSessionEdit, edit) && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified)
        {
            _host.ApplyLiveTransformOverride(new Scene3DLiveTransformOverride(
                edit.SourceFileName, edit.GameObjectPathId, edit.ComputeWorldMatrixRH(), edit.Current.IsActive));
        }
        else
        {
            _host.RemoveLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
        }

        if (openVm != null && ReferenceEquals(_state.DockedTransformSessionEdit, edit) && !_host.IsTransformGizmoDragging)
        {
            _host.SyncDockedTransformGizmo();
        }
    }

    public void OnTransformStateApplied(Scene3DTransformSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _host.DockedTransformEditorVm is { } vm && ReferenceEquals(_state.DockedTransformSessionEdit, edit))
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }

        SyncTransformRenderer(edit);
    }

    public void ForgetTransform(Scene3DTransformSessionEdit? edit)
    {
        if (edit == null) return;
        if (ReferenceEquals(_state.DockedTransformSessionEdit, edit)) _state.DockedTransformSessionEdit = null;
        _state.SessionEdits.RemoveTransform(edit);
        _host.RemoveLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
    }

    public void AttachSessionToMaterialEditor(
        MaterialEditorViewModel vm,
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName)
    {
        _state.DockedMaterialSessionEdit = null;
        if (!IsSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath)) return;

        var sourceFile = resolvedMaterial.assetsFile ?? item.SourceFile;
        string keyFileName = serializedEntryName ?? sourceFile?.fileName ?? string.Empty;
        var edit = _state.SessionEdits.GetOrAddMaterial(
            materialDisplayName, keyFileName, item.PathID, sourcePath, item, resolvedMaterial);
        _state.DockedMaterialSessionEdit = edit;
        _state.SessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }
    }

    public void ApplyMaterialStateToEditor(MaterialEditorViewModel vm, Scene3DMaterialEditState state)
    {
        bool previous = _state.SuppressSessionCommit;
        _state.SuppressSessionCommit = true;
        try
        {
            vm.ResetAll();
            if (state.Spec != null) vm.ApplySpec(state.Spec);
            foreach (var local in state.LocalTextureEdits)
            {
                foreach (var row in vm.Textures)
                {
                    if (string.Equals(row.PropertyName, local.SlotPropertyName, StringComparison.Ordinal))
                    {
                        row.SetLocalReplacementImage(local.LocalImageFilePath, null, local.ImageWidth, local.ImageHeight);
                        break;
                    }
                }
            }
        }
        finally
        {
            _state.SuppressSessionCommit = previous;
        }
    }

    public bool TryHandleMaterialSuppressed()
    {
        var edit = _state.DockedMaterialSessionEdit;
        if (edit == null || !_state.SuppressSessionCommit || !IsSessionEditingActive) return false;
        SyncMaterialRenderer(edit);
        return true;
    }

    public bool TryCommitMaterial(MaterialEditorViewModel vm, MaterialLivePreviewOverride liveOverride)
    {
        var edit = _state.DockedMaterialSessionEdit;
        if (edit == null || !IsSessionEditingActive) return false;

        if (!_state.SuppressSessionCommit)
        {
            var state = new Scene3DMaterialEditState(vm.BuildEditSpec(), vm.GetPendingLocalTextureReplacements(), liveOverride);
            _state.SessionEdits.CommitMaterialState(edit, state);
        }

        SyncMaterialRenderer(edit);
        return true;
    }

    public void SyncMaterialRenderer(Scene3DMaterialSessionEdit edit)
    {
        if (!_host.IsViewportAvailable) return;

        var openVm = _host.DockedMaterialEditorVm;
        bool editorShowsOriginal = openVm != null && ReferenceEquals(_state.DockedMaterialSessionEdit, edit) && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified && edit.Current.LiveOverride != null)
        {
            _host.SetSessionMaterialOverride(edit.Current.LiveOverride);
        }
        else
        {
            _host.RemoveSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
        }
    }

    public void OnMaterialStateApplied(Scene3DMaterialSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _host.DockedMaterialEditorVm is { } vm && ReferenceEquals(_state.DockedMaterialSessionEdit, edit))
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }

        SyncMaterialRenderer(edit);
    }

    public void ForgetMaterial(Scene3DMaterialSessionEdit? edit)
    {
        if (edit == null) return;
        if (ReferenceEquals(_state.DockedMaterialSessionEdit, edit)) _state.DockedMaterialSessionEdit = null;
        _state.SessionEdits.RemoveMaterial(edit);
        _host.RemoveSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
    }

    public async Task<bool> ConfirmLeaveSessionAsync()
    {
        if (!_state.SessionEdits.HasPendingEdits) return true;

        if (!_host.IsWindowVisible || _host.IsClosingOrClosed)
        {
            DiscardSessionEdits();
            return true;
        }

        var choice = await _host.ShowLeaveSceneSessionPromptAsync(_state.SessionEdits.PendingCount);
        switch (choice)
        {
            case Scene3DLeavePromptChoice.SendToBatchQueue:
                return await QueueAllSessionEditsAsync(promptToOpenHub: false);
            case Scene3DLeavePromptChoice.Discard:
                DiscardSessionEdits();
                _host.StatusStripUpdate("Discarded unsaved scene edits.");
                return true;
            default:
                return false;
        }
    }

    public bool DeferUntilSessionResolved(Action continuation)
    {
        if (!IsSessionEditingActive || !_state.SessionEdits.HasPendingEdits) return false;
        if (_state.LeavePromptActive) return true;

        var capturedToken = _host.CaptureExecutionContextToken();
        _state.LeavePromptActive = true;
        _host.PostToUi(async () =>
        {
            try
            {
                if (await ConfirmLeaveSessionAsync()
                    && !_host.IsClosingOrClosed
                    && IsExecutionTokenCurrent(capturedToken))
                {
                    continuation();
                }
            }
            finally
            {
                _state.LeavePromptActive = false;
            }
        });
        return true;
    }

    public async Task<bool> QueueAllSessionEditsAsync(bool promptToOpenHub)
    {
        if (!_state.SessionEdits.HasPendingEdits) return true;

        _host.CloseAllDockedEditors(restoreLivePreview: true);
        string? projectRoot = _host.ResolveCurrentProjectRootForHistory();
        var staged = new List<(Scene3DSessionEditEntry Entry, List<ModBatchQueuedItem> Items)>();
        var reverted = new List<Scene3DSessionEditEntry>();

        try
        {
            foreach (var entry in _state.SessionEdits.AllEntries.ToArray())
            {
                if (!entry.IsPending) continue;
                if (!entry.IsModified)
                {
                    reverted.Add(entry);
                    continue;
                }

                var items = await BuildSessionQueueItemsAsync(entry, projectRoot);
                if (items == null) return false;
                if (items.Count > 0) staged.Add((entry, items));
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error preparing scene edits for the Batch Queue", ex);
            await _host.ShowErrorAsync("Send Scene Edits to Batch Queue", ex.Message);
            return false;
        }

        var batchQueue = _host.SessionModBatchQueue ?? ModBatchQueueService.Default;
        ApplyRevertedSessionEdits(reverted, batchQueue);
        int stagedCount = EnqueueStagedSessionEdits(staged, batchQueue);
        _state.SessionEdits.CompleteQueueRound();

        int totalQueued = batchQueue.Count;
        int distinctFiles = batchQueue.GroupBySourceFile().Count;
        _host.StatusStripUpdate($"Queued {stagedCount} edit(s) from {staged.Count} scene object(s) or asset(s) ({totalQueued} total across {distinctFiles} file(s)). They stay visible in the scene and are marked as in the queue.");

        if (promptToOpenHub && _host.IsWindowVisible
            && await _host.ShowOpenModdingHubAfterQueuePromptAsync(stagedCount, totalQueued, distinctFiles))
        {
            await _host.OpenModdingHubAsync(initialTabIndex: 2);
        }

        return true;
    }

    private void ApplyRevertedSessionEdits(List<Scene3DSessionEditEntry> reverted, ModBatchQueueService batchQueue)
    {
        foreach (var entry in reverted)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                batchQueue.Remove(id);
            }

            switch (entry)
            {
                case Scene3DTransformSessionEdit transform: ForgetTransform(transform); break;
                case Scene3DMaterialSessionEdit material: ForgetMaterial(material); break;
                case Scene3DAssetSessionEdit asset: _host.ForgetSessionAsset(asset); break;
            }
        }
    }

    private int EnqueueStagedSessionEdits(
        List<(Scene3DSessionEditEntry Entry, List<ModBatchQueuedItem> Items)> staged,
        ModBatchQueueService batchQueue)
    {
        int stagedCount = 0;
        foreach (var (entry, items) in staged)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                batchQueue.Remove(id);
            }

            var ids = new List<string>(items.Count);
            foreach (var item in items)
            {
                ids.Add(batchQueue.Enqueue(item, replaceExistingSameTarget: true).Id);
            }

            _state.SessionEdits.MarkQueued(entry, ids);
            stagedCount += items.Count;
        }
        return stagedCount;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildSessionQueueItemsAsync(Scene3DSessionEditEntry entry, string? projectRoot) =>
        entry switch
        {
            Scene3DTransformSessionEdit transform => BuildTransformQueueItems(transform, projectRoot),
            Scene3DMaterialSessionEdit material => await BuildMaterialQueueItemsAsync(material, projectRoot),
            Scene3DAssetSessionEdit asset => await BuildAssetQueueItemsAsync(asset, projectRoot),
            _ => new List<ModBatchQueuedItem>()
        };

    private List<ModBatchQueuedItem> BuildTransformQueueItems(Scene3DTransformSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>(2);
        string? catalogPath = _host.TryFindMatchingAddressablesCatalog(edit.SourcePath);
        var trSpec = edit.BuildTransformSpec();
        if (trSpec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "Transform", edit.ObjectName, edit.TransformPathId,
                _host.DescribeTransformSpecSummary(trSpec),
                new BatchTransformEdit(edit.SerializedEntryName, edit.TransformPathId, trSpec),
                projectRoot, catalogPath));
        }

        var goSpec = edit.BuildGameObjectSpec();
        if (goSpec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "GameObject", edit.ObjectName, edit.GameObjectPathId,
                _host.DescribeGameObjectSpecSummary(goSpec),
                new BatchGameObjectEdit(edit.SerializedEntryName, edit.GameObjectPathId, goSpec),
                projectRoot, catalogPath));
        }
        return items;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildMaterialQueueItemsAsync(Scene3DMaterialSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>();
        var spec = edit.Current.Spec;
        if (spec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "Material", edit.DisplayName, edit.MaterialPathId,
                _host.DescribeMaterialSpecSummary(spec),
                new BatchMaterialEdit(edit.SerializedEntryName, edit.MaterialPathId, spec),
                projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
        }

        foreach (var texEdit in edit.Current.LocalTextureEdits)
        {
            if (string.IsNullOrWhiteSpace(texEdit.LocalImageFilePath) || !File.Exists(texEdit.LocalImageFilePath))
            {
                await _host.ShowErrorAsync(
                    "Send Scene Edits to Batch Queue",
                    $"Replacement image file for slot '{texEdit.SlotPropertyName}' of Material '{edit.DisplayName}' was not found:\n{texEdit.LocalImageFilePath}");
                return null;
            }

            if (!_host.TryResolveLocalTextureEditTarget(
                    texEdit, edit.Material?.assetsFile ?? edit.Item.SourceFile, edit.SourcePath, edit.SerializedEntryName,
                    out string? targetDiskPath, out string? targetSerializedEntry)
                || string.IsNullOrWhiteSpace(targetDiskPath) || !File.Exists(targetDiskPath))
            {
                await _host.ShowErrorAsync(
                    "Send Scene Edits to Batch Queue",
                    $"Could not locate the source file on disk for Texture2D '{texEdit.TargetTextureName}' (slot {texEdit.SlotPropertyName} of Material '{edit.DisplayName}').");
                return null;
            }

            var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                texEdit.LocalImageFilePath, generateMipmaps: true, writeToStreamedResS: null));
            items.Add(ModBatchQueuedItem.Create(
                targetDiskPath, targetSerializedEntry, "Texture2D", texEdit.TargetTextureName, texEdit.TargetPathId,
                DescribeTextureQueueSummary(texSpec, texEdit.LocalImageFilePath, texEdit.SlotPropertyName),
                new BatchTexture2DEdit(targetSerializedEntry, texEdit.TargetPathId, texSpec),
                projectRoot, _host.TryFindMatchingAddressablesCatalog(targetDiskPath)));
        }

        return items;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildAssetQueueItemsAsync(Scene3DAssetSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>(1);
        switch (edit.Current)
        {
            case Scene3DTextureEditState { IsEmpty: false } texture:
            {
                string path = texture.ReplacementFilePath!;
                if (!File.Exists(path))
                {
                    await _host.ShowErrorAsync("Send Scene Edits to Batch Queue", $"Replacement image for Texture2D '{edit.DisplayName}' was not found:\n{path}");
                    return null;
                }

                var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(path, generateMipmaps: texture.GenerateMipmaps, writeToStreamedResS: null));
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "Texture2D", edit.DisplayName, edit.PathId,
                    DescribeTextureQueueSummary(texSpec, path, null),
                    new BatchTexture2DEdit(edit.SerializedEntryName, edit.PathId, texSpec),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DMeshEditState { IsEmpty: false } mesh:
            {
                var spec = mesh.Spec!;
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "Mesh", edit.DisplayName, edit.PathId,
                    string.Create(CultureInfo.InvariantCulture, $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(mesh.ReplacementFilePath)})"),
                    new BatchMeshEdit(edit.SerializedEntryName, edit.PathId, spec),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DMonoBehaviourEditState { IsEmpty: false } mb:
            {
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "MonoBehaviour", edit.DisplayName, edit.PathId,
                    string.Create(CultureInfo.InvariantCulture, $"{mb.Patches.Count} field patch(es)"),
                    new BatchMonoBehaviourEdit(edit.SerializedEntryName, edit.PathId, mb.Patches, edit.Context as TypeTree),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
        }

        return items;
    }

    private static string DescribeTextureQueueSummary(Texture2DReplacementSpec texSpec, string imagePath, string? slotName) =>
        string.IsNullOrWhiteSpace(slotName)
            ? string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)})")
            : string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)}) [{slotName}]");

    public void Dispose() => _state.Dispose();

    private sealed class EagerSceneSurfaceResolver
    {
        private readonly IScene3DHost _host;
        private readonly string? _cacheFolder;
        private readonly string? _cacheSignature;
        private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatPtrKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Scene3DResolvedSurface?> _surfaceByMatAssetId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ResolvedMeshSubMeshMaterial>> _resolvedSlotsByMeshRendererKey = new(StringComparer.Ordinal);

        public EagerSceneSurfaceResolver(IScene3DHost host, string? cacheFolder, string? cacheSignature)
        {
            _host = host;
            _cacheFolder = cacheFolder;
            _cacheSignature = cacheSignature;
        }

        public Scene3DResolvedSurface? ResolveForRendererSlot(Renderer renderer, Mesh mesh, int slotIndex)
        {
            var matPtr = SelectMaterialPPtr(renderer, slotIndex);
            if (matPtr != null && !matPtr.IsNull)
            {
                var ptrKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
                if (_surfaceByMatPtrKey.TryGetValue(ptrKey, out var cached))
                {
                    return cached;
                }

                var resolved = ResolveFromMaterialPPtr(renderer, matPtr);
                _surfaceByMatPtrKey[ptrKey] = resolved;
                if (resolved != null) return resolved;
            }

            return TryResolveFromMeshMaterialCache(renderer, mesh, slotIndex);
        }

        private static PPtr<Material>? SelectMaterialPPtr(Renderer renderer, int slotIndex)
        {
            if (renderer.m_Materials == null || renderer.m_Materials.Length == 0) return null;
            int idx = slotIndex;
            if (idx < 0 || idx >= renderer.m_Materials.Length)
            {
                if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi
                    && slotIndex + sbi.firstSubMesh < renderer.m_Materials.Length)
                {
                    idx = slotIndex + sbi.firstSubMesh;
                }
                else
                {
                    idx = Math.Clamp(slotIndex, 0, renderer.m_Materials.Length - 1);
                }
            }
            return renderer.m_Materials[idx];
        }

        private Scene3DResolvedSurface? ResolveFromMaterialPPtr(Renderer renderer, PPtr<Material> matPtr)
        {
            if (_host.AssetsManager.LazyLoading)
            {
                var matHandle = _host.FindMaterialHandleForPPtr(renderer, matPtr);
                if (matHandle != null && !string.IsNullOrWhiteSpace(matHandle.UniqueID))
                {
                    var fromId = ResolveByMaterialAssetId(matHandle.UniqueID);
                    if (fromId != null) return fromId;
                }
            }

            if (matPtr.TryGet(out var directMat) && directMat != null)
            {
                return ResolveFromLoadedMaterial(directMat);
            }

            return null;
        }

        private Scene3DResolvedSurface? TryResolveFromMeshMaterialCache(Renderer renderer, Mesh mesh, int slotIndex)
        {
            if (!_host.AssetsManager.LazyLoading || mesh.assetsFile == null) return null;

            var rendererId = _host.GetPreviewObjectKey(renderer);
            var meshKey = $"{mesh.assetsFile.fileName}|{mesh.m_PathID}|{rendererId}";
            if (!_resolvedSlotsByMeshRendererKey.TryGetValue(meshKey, out var resolvedSlots))
            {
                resolvedSlots = _host.TryLoadResolvedMeshMaterialsForPreview(mesh, rendererId);
                _resolvedSlotsByMeshRendererKey[meshKey] = resolvedSlots;
            }

            if (resolvedSlots.Count == 0) return null;

            ResolvedMeshSubMeshMaterial? chosen = null;
            for (int s = 0; s < resolvedSlots.Count; s++)
            {
                if (resolvedSlots[s].SubMeshIndex == slotIndex) { chosen = resolvedSlots[s]; break; }
            }
            chosen ??= resolvedSlots[0];

            if (!string.IsNullOrWhiteSpace(chosen.MainTextureAssetId)
                && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(chosen.MainTextureSlotName))
            {
                var baseColor = new Vector4(
                    Math.Clamp(float.IsFinite(chosen.BaseColorR) ? chosen.BaseColorR : 1f, 0.05f, 1f),
                    Math.Clamp(float.IsFinite(chosen.BaseColorG) ? chosen.BaseColorG : 1f, 0.05f, 1f),
                    Math.Clamp(float.IsFinite(chosen.BaseColorB) ? chosen.BaseColorB : 1f, 0.05f, 1f),
                    Math.Clamp(float.IsFinite(chosen.BaseColorA) ? chosen.BaseColorA : 1f, 0.20f, 1f));
                bool preserveAlpha = _host.ShouldPreserveResolvedSlotTextureAlphaForPreview(chosen, mesh.m_Name);
                Scene3DSceneBuilder.TrySplitAssetUniqueId(chosen.MaterialAssetId, out var chosenMatSfName, out var chosenMatPathId);
                return new Scene3DResolvedSurface(
                    BaseColor: baseColor,
                    TextureAssetId: chosen.MainTextureAssetId,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    PreserveAlpha: preserveAlpha,
                    MaterialName: chosen.MaterialName,
                    MaterialAssetId: chosen.MaterialAssetId ?? string.Empty,
                    MaterialSourceFileName: chosenMatSfName,
                    MaterialPathId: chosenMatPathId);
            }

            return !string.IsNullOrWhiteSpace(chosen.MaterialAssetId)
                ? ResolveByMaterialAssetId(chosen.MaterialAssetId)
                : null;
        }

        private Scene3DResolvedSurface? ResolveByMaterialAssetId(string matAssetId)
        {
            if (string.IsNullOrWhiteSpace(matAssetId)) return null;
            if (_surfaceByMatAssetId.TryGetValue(matAssetId, out var cachedSurface)) return cachedSurface;

            Scene3DResolvedSurface? resolved = null;
            var matHandle = _host.ResolveMaterialHandleByAssetIdForPreview(matAssetId);
            if (matHandle?.RealObject is Material inMemoryMat)
            {
                resolved = ResolveFromLoadedMaterial(inMemoryMat);
            }
            else if (matHandle != null && _host.ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
            {
                resolved = ResolveFromLoadedMaterial(loadedMat);
            }

            if (resolved == null && !string.IsNullOrWhiteSpace(_cacheFolder) && !string.IsNullOrWhiteSpace(_cacheSignature))
            {
                Scene3DSceneBuilder.TrySplitAssetUniqueId(matAssetId, out var cachedMatSfName, out var cachedMatPathId);
                resolved = Scene3DStreamingSceneAssembler.ResolveSurfaceFromSqliteMaterialCacheById(
                    matAssetId, cachedMatSfName, cachedMatPathId,
                    (mat, sh) => _host.ShouldPreserveMaterialTextureAlpha(mat, sh),
                    _host.SqliteCache, _cacheFolder, _cacheSignature);
            }

            _surfaceByMatAssetId[matAssetId] = resolved;
            return resolved;
        }

        private Scene3DResolvedSurface ResolveFromLoadedMaterial(Material rootMat)
        {
            var variantChain = CollectMaterialVariantChain(rootMat);
            var (resolvedShader, resolvedShaderName) = ResolveVariantChainShader(variantChain);
            var (cutoutTag, transparentTag, forwardBlend) = InspectVariantChainAlphaTags(variantChain, resolvedShader);

            var pbr = MaterialPbrApproximationResolver.Resolve(rootMat, string.IsNullOrWhiteSpace(resolvedShaderName) ? null : resolvedShaderName);
            string effectiveNameForAlpha = string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName;
            var alphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(pbr, rootMat.m_Name, effectiveNameForAlpha, cutoutTag, transparentTag, forwardBlend);
            bool preserveAlpha = alphaMode != MaterialPbrAlphaMode.Opaque || _host.ShouldPreserveMaterialTextureAlpha(rootMat, effectiveNameForAlpha);
            if (preserveAlpha && alphaMode == MaterialPbrAlphaMode.Opaque) alphaMode = MaterialPbrAlphaMode.Mask;
            Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(pbr, out float effectiveMetallic, out float effectiveRoughness);

            var (texAssetId, directTex, uvScaleOffset) = ResolveVariantChainDiffuseTexture(variantChain, pbr);
            string rootMatSfName = rootMat.assetsFile?.fileName ?? string.Empty;
            string rootMatAssetId = rootMat.assetsFile != null ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID) : string.Empty;
            string effectiveShaderName = !string.IsNullOrWhiteSpace(resolvedShaderName) ? resolvedShaderName : (pbr.ShaderName ?? string.Empty);
            bool isUnlit = pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit;
            bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(pbr, rootMat.m_Name ?? string.Empty, effectiveShaderName);
            bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(pbr, alphaMode, rootMat.m_Name ?? string.Empty, effectiveShaderName);
            HashSet<string>? rootMatKeywords = rootMat.m_ValidKeywords is { Length: > 0 } vk ? new HashSet<string>(vk, StringComparer.OrdinalIgnoreCase) : null;
            bool isVertexColorMaterial = Scene3DSceneBuilder.InferIsVertexColorMaterial(effectiveShaderName, keywords: rootMatKeywords);
            var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
                isUnlit, isToon,
                hasDiffuseTexture: !string.IsNullOrEmpty(texAssetId) || directTex != null,
                hasSecondaryPbrMaps: false,
                hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(effectiveShaderName) || !string.IsNullOrWhiteSpace(rootMat.m_Name));

            return new Scene3DResolvedSurface(
                BaseColor: pbr.BaseColor,
                TextureAssetId: texAssetId,
                UvScaleOffset: uvScaleOffset,
                PreserveAlpha: preserveAlpha,
                MaterialName: rootMat.m_Name ?? string.Empty,
                DirectTexture: directTex,
                Metallic: effectiveMetallic,
                Roughness: effectiveRoughness,
                AlphaCutoff: pbr.AlphaCutoff,
                AlphaMode: (int)alphaMode,
                IsUnlit: isUnlit,
                EmissionColor: pbr.EmissionColor,
                NormalScale: float.IsFinite(pbr.NormalScale) ? Math.Clamp(pbr.NormalScale, 0f, 4f) : 1f,
                IsDoubleSided: isDoubleSided,
                IsToon: isToon,
                ShadingMode: shadingMode,
                ShaderName: effectiveShaderName,
                MaterialAssetId: rootMatAssetId,
                MaterialSourceFileName: rootMatSfName,
                MaterialPathId: rootMat.m_PathID,
                HdrpLit: pbr.HdrpLit?.ResolveMaps(map => ResolveVariantChainHdrpMap(variantChain, map)),
                IsVertexColorMaterial: isVertexColorMaterial);
        }

        private List<Material> CollectMaterialVariantChain(Material rootMat)
        {
            var variantChain = new List<Material>(4);
            var seenMats = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            Material? cursor = rootMat;
            int depth = 0;
            while (cursor != null && depth++ < 8 && seenMats.Add(cursor))
            {
                variantChain.Add(cursor);
                if (cursor.m_Parent == null || cursor.m_Parent.IsNull) break;

                if (!cursor.m_Parent.TryGet(out var parentMat) && _host.AssetsManager.LazyLoading)
                {
                    var parentHandle = _host.FindMaterialHandleForPPtr(cursor, cursor.m_Parent);
                    parentMat = parentHandle != null ? _host.ResolveSemanticRelationHandleForPreview(parentHandle) as Material : null;
                }
                cursor = parentMat;
            }
            return variantChain;
        }

        private (Shader? Shader, string Name) ResolveVariantChainShader(List<Material> variantChain)
        {
            for (int m = 0; m < variantChain.Count; m++)
            {
                var shaderPtr = variantChain[m].m_Shader;
                if (shaderPtr == null || shaderPtr.IsNull) continue;
                if (shaderPtr.TryGet(out var loadedShader) && loadedShader != null)
                {
                    string name = !string.IsNullOrWhiteSpace(loadedShader.m_ParsedForm?.m_Name)
                        ? loadedShader.m_ParsedForm!.m_Name.Trim()
                        : (loadedShader.m_Name ?? string.Empty).Trim();
                    return (loadedShader, name);
                }

                if (_host.AssetsManager.LazyLoading && shaderPtr.TryGetAssetsFile(out var shaderSf) && shaderSf != null)
                {
                    var shHandle = _host.AssetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(shaderSf, shaderPtr.m_PathID));
                    if (shHandle != null)
                    {
                        if (_host.ResolveSemanticRelationHandleForPreview(shHandle) is Shader lazyShader)
                        {
                            string name = !string.IsNullOrWhiteSpace(lazyShader.m_ParsedForm?.m_Name)
                                ? lazyShader.m_ParsedForm!.m_Name.Trim()
                                : (lazyShader.m_Name ?? shHandle.Name ?? string.Empty).Trim();
                            return (lazyShader, name);
                        }
                        if (!string.IsNullOrWhiteSpace(shHandle.Name))
                        {
                            return (null, shHandle.Name.Trim());
                        }
                    }
                }
            }

            return (null, string.Empty);
        }

        private static (bool Cutout, bool Transparent, bool ForwardBlend) InspectVariantChainAlphaTags(
            List<Material> variantChain,
            Shader? resolvedShader)
        {
            bool cutout = false;
            bool transparent = false;
            bool forwardBlend = false;

            for (int m = 0; m < variantChain.Count && !cutout; m++)
            {
                var vm = variantChain[m];
                if (vm.m_ValidKeywords != null)
                {
                    for (int ki = 0; ki < vm.m_ValidKeywords.Length; ki++)
                    {
                        var kw = vm.m_ValidKeywords[ki];
                        if (!string.IsNullOrWhiteSpace(kw)
                            && (kw.Contains("ALPHATEST", StringComparison.OrdinalIgnoreCase)
                                || kw.Contains("ALPHACLIP", StringComparison.OrdinalIgnoreCase)
                                || kw.Contains("ALPHA_TEST", StringComparison.OrdinalIgnoreCase)
                                || kw.Contains("ALPHA_CLIP", StringComparison.OrdinalIgnoreCase)
                                || kw.Contains("CUTOUT", StringComparison.OrdinalIgnoreCase)))
                        {
                            cutout = true;
                            break;
                        }
                    }
                }

                var vmFloats = vm.m_SavedProperties?.m_Floats;
                if (!cutout && vmFloats != null)
                {
                    for (int fi = 0; fi < vmFloats.Length; fi++)
                    {
                        var fk = vmFloats[fi].Key;
                        if (!string.IsNullOrWhiteSpace(fk) && vmFloats[fi].Value >= 0.5f
                            && (string.Equals(fk, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(fk, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(fk, "_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(fk, "_EnableAlphaCutoff", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(fk, "_AlphaClipping", StringComparison.OrdinalIgnoreCase)))
                        {
                            cutout = true;
                            break;
                        }
                    }
                }
            }

            var parsedSubShaders = resolvedShader?.m_ParsedForm?.m_SubShaders;
            if (parsedSubShaders is { Length: > 0 } && parsedSubShaders[0] is { } sub0)
            {
                if (sub0.m_Tags?.tags != null)
                {
                    for (int ti = 0; ti < sub0.m_Tags.tags.Length; ti++)
                    {
                        var kv = sub0.m_Tags.tags[ti];
                        if (string.Equals(kv.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.Equals(kv.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase)) cutout = true;
                            else if (string.Equals(kv.Value, "Transparent", StringComparison.OrdinalIgnoreCase)) transparent = true;
                        }
                        else if (string.Equals(kv.Key, "Queue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            if (kv.Value.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase)) cutout = true;
                            else if (kv.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                                || kv.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase)) transparent = true;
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
                            forwardBlend = true;
                            break;
                        }
                    }
                }
            }

            return (cutout, transparent, forwardBlend);
        }

        private (string TexAssetId, Texture2D? DirectTex, Vector4 UvScaleOffset) ResolveVariantChainDiffuseTexture(
            List<Material> variantChain,
            MaterialPbrSurface pbr)
        {
            string texAssetId = string.Empty;
            Texture2D? directTex = null;
            var uvScaleOffset = new Vector4(
                float.IsFinite(pbr.BaseColorScale.X) && MathF.Abs(pbr.BaseColorScale.X) > 1e-5f ? pbr.BaseColorScale.X : 1f,
                float.IsFinite(pbr.BaseColorScale.Y) && MathF.Abs(pbr.BaseColorScale.Y) > 1e-5f ? pbr.BaseColorScale.Y : 1f,
                float.IsFinite(pbr.BaseColorOffset.X) ? pbr.BaseColorOffset.X : 0f,
                float.IsFinite(pbr.BaseColorOffset.Y) ? pbr.BaseColorOffset.Y : 0f);

            bool TryAccept(Material ownerMat, UnityTexEnv? env)
            {
                if (env?.m_Texture == null || env.m_Texture.IsNull) return false;
                if (env.m_Texture.TryGet(out var loaded) && loaded is Texture2D t2d)
                {
                    directTex = t2d;
                    texAssetId = _host.GetPreviewObjectKey(t2d);
                    uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                    return true;
                }
                if (_host.AssetsManager.LazyLoading)
                {
                    var texHandle = _host.FindTextureHandleForPPtr(ownerMat, env.m_Texture);
                    if (texHandle != null && !string.IsNullOrWhiteSpace(texHandle.UniqueID))
                    {
                        texAssetId = texHandle.UniqueID;
                        uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                        return true;
                    }
                    var fallbackTex = _host.ResolveTexturePPtrForPreview(ownerMat, env.m_Texture);
                    if (fallbackTex != null)
                    {
                        directTex = fallbackTex;
                        texAssetId = _host.GetPreviewObjectKey(fallbackTex);
                        uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                        return true;
                    }
                }
                return false;
            }

            if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
            {
                TryFindSlotInVariantChain(variantChain, pbr.BaseColorSlot!.PropertyName, TryAccept);
            }

            if (string.IsNullOrEmpty(texAssetId) && directTex == null)
            {
                foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
                {
                    if (TryFindSlotInVariantChain(variantChain, preferredSlot, TryAccept)) break;
                }
            }

            if (string.IsNullOrEmpty(texAssetId) && directTex == null)
            {
                for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId) && directTex == null; m++)
                {
                    var envs = variantChain[m].m_SavedProperties?.m_TexEnvs;
                    if (envs == null) continue;
                    for (int i = 0; i < envs.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(envs[i].Key) || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(envs[i].Key)) continue;
                        if (TryAccept(variantChain[m], envs[i].Value)) break;
                    }
                }
            }

            if (string.IsNullOrEmpty(texAssetId) && directTex == null
                && _host.AssetsManager.LazyLoading && !string.IsNullOrWhiteSpace(_cacheFolder) && !string.IsNullOrWhiteSpace(_cacheSignature))
            {
                for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId); m++)
                {
                    var owner = variantChain[m];
                    if (owner.assetsFile == null) continue;
                    var matUniqueId = AssetHandle.BuildUniqueID(owner.assetsFile, owner.m_PathID);
                    var cachedMat = _host.SqliteCache.LoadMaterialCacheEntry(_cacheFolder, _cacheSignature, matUniqueId);
                    if (cachedMat != null && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                        && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                    {
                        texAssetId = cachedMat.MainTextureAssetId;
                        break;
                    }
                    var texIds = _host.SqliteCache.LoadMaterialTextureAssetIds(_cacheFolder, _cacheSignature, matUniqueId, slotName: null);
                    if (texIds.Count > 0)
                    {
                        texAssetId = texIds[0];
                        break;
                    }
                }
            }

            return (texAssetId, directTex, uvScaleOffset);
        }

        private static bool TryFindSlotInVariantChain(
            List<Material> variantChain,
            string slotName,
            Func<Material, UnityTexEnv?, bool> accept)
        {
            for (int m = 0; m < variantChain.Count; m++)
            {
                var envs = variantChain[m].m_SavedProperties?.m_TexEnvs;
                if (envs == null) continue;
                for (int i = 0; i < envs.Length; i++)
                {
                    if (string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase) && accept(variantChain[m], envs[i].Value))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private HdrpLitMap ResolveVariantChainHdrpMap(List<Material> variantChain, HdrpLitMap map)
        {
            foreach (var owner in variantChain)
            {
                if (owner.m_SavedProperties?.m_TexEnvs is not { } slots) continue;
                foreach (var slot in slots)
                {
                    if (slot.Key != map.Property || slot.Value?.m_Texture is not { IsNull: false } ptr) continue;
                    if (ptr.TryGet(out var value) && value is Texture2D texture)
                        return map with { AssetId = _host.GetPreviewObjectKey(texture), Texture = texture };
                    if (_host.FindTextureHandleForPPtr(owner, ptr) is { } handle)
                        return map with { AssetId = handle.UniqueID };
                }
            }
            throw new InvalidOperationException($"Cannot resolve HDRP texture {map.Property}.");
        }
    }
}
