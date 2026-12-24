using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Export;

public class ExportConversionContext : AssetStudio.Modding.ExportConversionContext
{
    public ExportConversionContext(List<SerializedFile> assetsFiles, object? filesLock = null)
        : base(assetsFiles, filesLock)
    {
    }
}

public sealed class CompositeBakeExportScope : IDisposable
{
    private readonly IDisposable _session;
    private readonly IDisposable _scope;
    private bool _disposed;

    public CompositeBakeExportScope(IDisposable session, IDisposable scope)
    {
        _session = session;
        _scope = scope;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _scope.Dispose();
            _session.Dispose();
        }
    }
}

internal sealed class SceneExportMemoryScopeHandle : IDisposable
{
    private readonly IDisposable _scope;
    private readonly Action<IReadOnlyCollection<SerializedFile>?> _releaseExportOnlyDependencyFiles;

    public SceneExportMemoryScopeHandle(
        IDisposable scope,
        Action<IReadOnlyCollection<SerializedFile>?> releaseExportOnlyDependencyFiles)
    {
        _scope = scope;
        _releaseExportOnlyDependencyFiles = releaseExportOnlyDependencyFiles;
    }

    public void ReleaseExportOnlyDependencyFiles(IReadOnlyCollection<SerializedFile>? keepSeedFiles)
        => _releaseExportOnlyDependencyFiles(keepSeedFiles);

    public void Dispose() => _scope.Dispose();
}

internal sealed class SceneExportResolverHandle
{
    public required Func<Renderer, Mesh?> ResolveMesh { get; init; }
    public required Func<Renderer, Mesh, int, Material?> ResolveMaterial { get; init; }
    public required Action Clear { get; init; }
}

internal sealed class ExportHostContext
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public required Func<ExportOptionsState> GetExportOptions { get; init; }
    public required Func<SceneExportOptions> GetLastSceneExportOptions { get; init; }
    public required Func<AssemblyLoader?> GetAssemblyLoader { get; init; }
    public required Func<ExportViewModel> GetExportState { get; init; }
    public required Func<SQLiteProjectIndexCache?> GetSqliteCache { get; init; }
    public required Func<ProjectScanResult?> GetCurrentScanResult { get; init; }
    public required Func<string> GetCurrentCacheFolderPath { get; init; }
    public required Func<bool> GetIsArenaAssetListMode { get; init; }
    public required Func<int[]> SnapshotExportableArenaIndices { get; init; }
    public required Func<int[]> SnapshotVisibleArenaIndices { get; init; }
    public required Func<List<AssetItem>> GetEagerExportableAssets { get; init; }
    public required Func<List<AssetItem>> GetEagerVisibleAssets { get; init; }
    public required Func<List<GameObjectNode>> GetSceneTreeNodes { get; init; }
    public required Func<IReadOnlyList<GameObjectNode>?> GetHierarchyNodes { get; init; }
    public required Func<GameObjectNode?> GetSelectedSceneTreeNode { get; init; }
    public required Func<bool> GetIsSceneHierarchyTabActive { get; init; }
    public required Func<List<AssetItem>> GetSelectedAssets { get; init; }
    public required Func<AssetItem?> GetSelectedAssetItem { get; init; }
    public required Func<bool> HasActiveScene3DSelection { get; init; }
    public required Func<Task> ExportActiveScene3DSelectionAsync { get; init; }
    public required Func<bool> GetShowInactiveObjectsInScenePreview { get; init; }
    public required Func<bool> GetIsSessionClosingOrClosed { get; init; }
    public required Func<PreviewSurfaceKind> GetActivePreviewSurfaceKind { get; init; }
    public required Func<PreviewCandidateItem?> GetSelectedPreviewCandidate { get; init; }
    public required Func<Mesh?> GetCurrentPreviewMesh { get; init; }
    public required Func<Avatar?> GetCurrentPreviewAvatar { get; init; }
    public required Func<AnimationClip?> GetCurrentPreviewAnimationClip { get; init; }
    public required Func<bool> GetShowFullModelGroup { get; init; }
    public required Func<string[]> GetLoggedErrors { get; init; }
    public required Func<SerializedFile, AssetStudio.Object[]> SnapshotFileObjects { get; init; }
    public required Func<List<SerializedFile>> GetLoadedFilesSnapshot { get; init; }
    public required Func<Task> EnsureAssemblyLoaderReadyAsync { get; init; }
    public required Func<AssetItem, string> ResolveLazyExportSourceKey { get; init; }
    public required Action<LazyExportSourceBatch, CancellationToken> EnsureLazyBatchLoadedForExport { get; init; }
    public required Action<LazyExportSourceBatch, HashSet<string>?> ReleaseLazyExportBatch { get; init; }
    public required Action<List<AssetItem>> EnsureLazyAssetsLoadedForExport { get; init; }
    public required Func<AssetHandle, string?> ResolveLazyHandleSourcePath { get; init; }
    public required Func<AssetHandle, AssetStudio.Object?> ResolveSemanticRelationHandleForPreview { get; init; }
    public required Func<AssetStudio.Object, string> FormatPrefab { get; init; }
    public required Func<AssetStudio.Object?, string> GetPreviewObjectKey { get; init; }
    public required Func<string, string, string> GetPreviewHandleName { get; init; }
    public required Func<AssetStudio.Object?, AssetStudio.Object?, bool> AreSamePreviewObject { get; init; }
    public required Func<string?, AssetStudio.Object?> ResolvePreviewCandidateAsset { get; init; }
    public required Func<string?, Mesh?> ResolveMeshPreviewCandidate { get; init; }
    public required Func<string?, Avatar?> ResolveAvatarPreviewCandidate { get; init; }
    public required Func<string, ModelGroupInfo?> LoadModelGroupByIdForPreview { get; init; }
    public required Func<string, List<ModelGroupMeshInfo>> LoadModelGroupMeshesForPreview { get; init; }
    public required Func<string, List<ModelGroupCandidateInfo>> LoadModelGroupCandidatesForMeshAssetIdForPreview { get; init; }
    public required Func<IReadOnlyList<string>, Dictionary<string, List<ModelGroupInfo>>> LoadModelGroupsByAvatarIdsForPreview { get; init; }
    public required Func<AssetStudio.Object, PPtr<Material>, AssetHandle?> FindMaterialHandleForPPtr { get; init; }
    public required Func<Mesh, string?, List<ResolvedMeshSubMeshMaterial>> TryLoadResolvedMeshMaterialsForPreview { get; init; }
    public required Func<Mesh, List<Material?>> FindMaterialsForMesh { get; init; }
    public required Func<Material, PPtr<Texture>, Texture2D?> ResolveTexturePPtrForPreview { get; init; }
    public required Func<Material, string?, Texture2D?> TryLoadTextureForMaterialFromSemanticCache { get; init; }
    public required Func<Material, Texture2D?> TryGetCachedMaterialMainTexture { get; init; }
    public required Action<Material, Texture2D> CacheMaterialMainTexture { get; init; }
    public required Action<SerializedFile?, CancellationToken> EnsureLocalHierarchyObjectsLoadedForFile { get; init; }
    public required Action<SerializedFile, CancellationToken> EnsureIndexedExternalSourcesLoaded { get; init; }
    public required Action<SerializedFile, HashSet<ClassIDType>> MaterializeReferenceObjects { get; init; }
    public required Func<RenderPipelineKind?> GetDetectedProjectRenderPipelineHint { get; init; }
    public required Func<Mesh, Avatar?> FindBestAvatarForMesh { get; init; }
    public required Func<Avatar?, Mesh, SkinnedMeshRenderer?> FindSkinnedRendererForAvatarMesh { get; init; }
    public required Func<Avatar, List<Mesh>> FindMeshesForAvatar { get; init; }
    public required Func<AnimationClip, List<Avatar>> FindCandidateAvatarsForAnimationClip { get; init; }
    public required Func<AnimationClip, List<Mesh>> TryLoadMeshesForAnimationClipFromSemanticCache { get; init; }
    public required Func<AnimationClip, Avatar?, Mesh?, List<PreviewCandidateItem>> BuildAnimationClipPreviewCandidates { get; init; }
    public required Func<AnimationClip, Avatar, bool> IsAnimationClipCompatibleWithAvatar { get; init; }
    public required Func<AnimationClip, Mesh?, bool> IsAnimationClipCompatibleWithMesh { get; init; }
    public required Func<PreviewCandidateItem?, bool, PreviewCandidateItem?> ResolveAnimationClipPreviewCandidate { get; init; }
    public required Func<PreviewCandidateItem, CancellationToken, List<Mesh>> ResolveModelGroupMeshesForPreview { get; init; }
    public required Func<PreviewCandidateItem, int, IReadOnlyList<float[]?>> ResolveModelGroupTransformsForPreview { get; init; }
    public required Func<GameObjectNode?, CancellationToken, List<GameObject>> HydrateSceneNodeForExport { get; init; }
    public required Func<GameObjectNode?, bool> NodeSubtreeHasUnhydratedCachedNodes { get; init; }
    public required Func<SceneExportMemoryScopeHandle> BeginSceneExportMemoryScope { get; init; }
    public required Func<SceneExportResolverHandle> CreateSceneExportResolverHandle { get; init; }
    public required Action<string> StatusUpdate { get; init; }
    public required Action<int> PostLoadingProgress { get; init; }
    public required Action<int> PostProgressBarValue { get; init; }
    public required Action<double> SetProgressBarValue { get; init; }
    public required Action<Action> DispatchToUi { get; init; }
    public required Func<string, Task<string?>> PickExportFolderAsync { get; init; }
    public required Func<string, Task<string?>> PickLoadFolderAsync { get; init; }
    public required Func<string, bool, Task<IReadOnlyList<string>>> PickOpenFilesAsync { get; init; }
    public required Func<string, string, Task<string?>> PickSaveModelAsync { get; init; }
    public required Func<SaveFilePickerRequest, Task<string?>> PickSaveFileAsync { get; init; }
    public required Action<string> SaveExportFolder { get; init; }
    public required Action<string> SaveLoadFolder { get; init; }
    public required Func<string, string, Task> ShowMessageAsync { get; init; }
    public required Func<string, string, Task> ShowErrorAsync { get; init; }
    public required Func<IReadOnlyList<ObjectExportItem>, IEnumerable<SerializedFile>, Task<ObjectExportDialogResult?>> ShowObjectExportDialogAsync { get; init; }
    public required Func<string, IReadOnlyList<BatchAnimationClipItemViewModel>, ExportOptionsState, Task<BatchAnimationExportDialogResult?>> ShowBatchAnimationExportDialogAsync { get; init; }
}

public sealed class ExportPreparationService
{
    private readonly ExportHostContext _host;
    private readonly ExportPresetCoordinator _presetCoordinator;

    internal ExportPreparationService(ExportHostContext host, ExportPresetCoordinator presetCoordinator)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _presetCoordinator = presetCoordinator ?? throw new ArgumentNullException(nameof(presetCoordinator));
    }

    public static bool IsExportableRepresentation(Scene3DRepresentationKind representationKind)
        => !Scene3DRepresentationGuard.IsTemporary(representationKind);

    public static void EnsureExportableRepresentation(Scene3DRepresentationKind representationKind, string context)
        => Scene3DRepresentationGuard.EnsureExportable(representationKind, context);

    public static void EnsureExportableUniqueMesh(Scene3DUniqueMesh? uniqueMesh, string context)
    {
        if (uniqueMesh == null)
        {
            return;
        }

        Scene3DRepresentationGuard.EnsureExportable(uniqueMesh.RepresentationKind, context);
        if (uniqueMesh.PreparedGeometry != null)
        {
            Scene3DRepresentationGuard.EnsureExportable(uniqueMesh.PreparedGeometry.RepresentationKind, context);
        }
    }

    public static void EnsureExportableMeshPayload(Scene3DMeshGeometryPayload? payload, string context)
    {
        if (payload == null)
        {
            return;
        }

        Scene3DRepresentationGuard.EnsureExportable(payload.RepresentationKind, context);
    }

    public static void EnsureExportableTextureRef(Scene3DTextureRef? textureRef, string context)
    {
        if (textureRef == null)
        {
            return;
        }

        Scene3DRepresentationGuard.EnsureExportable(textureRef.RepresentationKind, context);
    }

    public static void EnsureExportableRenderItem(Scene3DRenderItem? renderItem, string context)
    {
        if (renderItem == null)
        {
            return;
        }

        Scene3DRepresentationGuard.EnsureExportable(renderItem.RepresentationKind, context);
    }

    public static IReadOnlyList<Scene3DRenderItem> FilterExportableRenderItems(IReadOnlyList<Scene3DRenderItem>? items)
    {
        if (items == null || items.Count == 0)
        {
            return Array.Empty<Scene3DRenderItem>();
        }

        List<Scene3DRenderItem>? filtered = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.IsTemporaryRepresentation)
            {
                filtered ??= new List<Scene3DRenderItem>(items.Count - 1);
                if (filtered.Count == 0 && i > 0)
                {
                    for (var j = 0; j < i; j++)
                    {
                        var prior = items[j];
                        if (prior != null && !prior.IsTemporaryRepresentation)
                        {
                            filtered.Add(prior);
                        }
                    }
                }
                continue;
            }

            filtered?.Add(item);
        }

        return filtered ?? items;
    }

    public static List<AssetItem> FilterAndOrderAssetsForExport(IReadOnlyList<AssetItem> items, ExportMode mode)
        => AssetExportService.FilterAndOrderAssetsForExport(items, mode);

    public static bool ShouldSkipConvertedAsset(AssetItem item)
        => AssetExportService.ShouldSkipConvertedAsset(item);

    public static bool ArenaIndicesContainType(
        AssetIndexArena arena,
        IReadOnlyList<int> arenaIndices,
        ClassIDType targetType)
        => AssetExportService.ArenaIndicesContainType(arena, arenaIndices, targetType);

    public static List<AssetItem> MaterializeArenaItemsForExport(
        AssetIndexArena arena,
        IReadOnlyList<int> arenaIndices,
        ExportMode mode)
        => AssetExportService.MaterializeArenaItemsForExport(arena, arenaIndices, mode);

    public static int WriteArenaAssetsXml(
        AssetIndexArena arena,
        IReadOnlyList<int> arenaIndices,
        string filename,
        CancellationToken cancellationToken = default)
        => AssetExportService.WriteArenaAssetsXml(arena, arenaIndices, filename, cancellationToken);

    public static string ReserveUniqueDirectoryPath(
        string directoryPath,
        ConcurrentDictionary<string, byte> reservedPaths)
        => AssetExportService.ReserveUniqueDirectoryPath(directoryPath, reservedPaths);

    public static string ReserveUniqueFilePath(
        string filePath,
        ConcurrentDictionary<string, byte> reservedPaths)
        => AssetExportService.ReserveUniqueFilePath(filePath, reservedPaths);

    public static string GetUniqueFilePath(string filePath)
        => AssetExportService.GetUniqueFilePath(filePath);

    public static Dictionary<Mesh, EagerModelGroupEntry> BuildEagerModelGroupLookup(
        IReadOnlyList<SerializedFile> filesSnapshot)
        => AssetExportService.BuildEagerModelGroupLookup(filesSnapshot);

    public static string FixFileName(string? name)
        => AssetExportService.FixFileName(name);

    public static string GetSafeRelativeExportDirectory(string? container)
        => AssetExportService.GetSafeRelativeExportDirectory(container);

    public static string FormatCurrentExportContent(
        string? typeString,
        string? name,
        long pathId,
        string? source,
        int index,
        int count)
        => AssetExportService.FormatCurrentExportContent(typeString, name, pathId, source, index, count);

    public static string GetAssetSourcePath(AssetItem asset)
        => AssetExportService.GetAssetSourcePath(asset);

    public static void WriteTextExport(string filePath, string text)
        => AssetExportService.WriteTextExport(filePath, text);

    public static string? GetFbxContainerPath(string? container)
        => AssetExportService.GetFbxContainerPath(container);

    public static string SanitizeExtension(string? extension, string fallback)
        => AssetExportService.SanitizeExtension(extension, fallback);

    public static Animator? FindAnimatorForModelExport(AssetItem item)
        => ContextualModelExport.FindAnimator(item);

    public static bool NeedsAssemblyLoader(ExportMode mode, IReadOnlyList<AssetItem> items, bool alreadyLoaded)
        => !alreadyLoaded
            && (mode == ExportMode.Convert || mode == ExportMode.Dump)
            && items.Any(static x => x.Type == ClassIDType.MonoBehaviour);

    public static List<GameObjectNode> GetSelectedParentNodes(
        IReadOnlyList<GameObjectNode>? sceneTreeNodes,
        IReadOnlyList<GameObjectNode>? hierarchyNodes)
    {
        var nodes = new List<GameObjectNode>();
        var visitedRoots = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);

        if (sceneTreeNodes != null)
        {
            for (var i = 0; i < sceneTreeNodes.Count; i++)
            {
                var root = sceneTreeNodes[i];
                if (root != null && visitedRoots.Add(root))
                {
                    CollectSelectedParentNodes(root, nodes);
                }
            }
        }

        if (hierarchyNodes is { Count: > 0 })
        {
            for (var i = 0; i < hierarchyNodes.Count; i++)
            {
                var root = hierarchyNodes[i];
                if (root != null && visitedRoots.Add(root))
                {
                    CollectSelectedParentNodes(root, nodes);
                }
            }
        }

        return nodes;
    }

    public static void CollectSelectedParentNodes(GameObjectNode node, List<GameObjectNode> nodes)
    {
        if (node == null || node.IsPlaceholder)
        {
            return;
        }

        if (node.IsChecked)
        {
            if (node.GameObject != null
                || node.IsFromPersistentCache
                || (node.IsLazySceneRoot && !node.IsSceneLoaded && node.LazyScene != null))
            {
                nodes.Add(node);
                return;
            }
        }

        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            CollectSelectedParentNodes(children[i], nodes);
        }
    }

    public static List<GameObjectNode> ResolveSelectedSceneHierarchyNodes(
        IReadOnlyList<GameObjectNode>? sceneTreeNodes,
        IReadOnlyList<GameObjectNode>? hierarchyNodes,
        GameObjectNode? selectedNode)
    {
        var checkedNodes = GetSelectedParentNodes(sceneTreeNodes, hierarchyNodes);
        if (checkedNodes.Count > 0)
        {
            return checkedNodes;
        }

        while (selectedNode != null && selectedNode.IsPlaceholder)
        {
            selectedNode = selectedNode.Parent;
        }

        return selectedNode != null
            ? new List<GameObjectNode> { selectedNode }
            : new List<GameObjectNode>();
    }

    public static bool HasModelContent(GameObjectNode node)
    {
        var gameObjects = new List<GameObject>();
        var seen = new HashSet<GameObject>();
        CollectGameObjects(node, gameObjects, seen);
        for (int i = 0; i < gameObjects.Count; i++)
        {
            var go = gameObjects[i];
            if (go.m_SkinnedMeshRenderer != null || go.m_MeshFilter != null || go.m_MeshRenderer != null)
            {
                return true;
            }
        }
        return false;
    }

    public static void CollectGameObjects(GameObjectNode node, List<GameObject> gameObjects, HashSet<GameObject> seen)
    {
        if (node.GameObject != null)
        {
            CollectUnitySubtreeGameObjects(node.GameObject, gameObjects, seen);
        }

        foreach (var child in node.Children)
        {
            if (child != null && !child.IsPlaceholder)
            {
                CollectGameObjects(child, gameObjects, seen);
            }
        }
    }

    public static void CollectUnitySubtreeGameObjects(GameObject go, List<GameObject> gameObjects, HashSet<GameObject> seen)
    {
        if (go == null || !seen.Add(go))
        {
            return;
        }

        if (go.m_Transform == null || (go.m_SkinnedMeshRenderer == null && go.m_MeshFilter == null && go.m_MeshRenderer == null))
        {
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
        }

        gameObjects.Add(go);

        var children = go.m_Transform?.m_Children;
        if (children == null)
        {
            return;
        }

        for (int i = 0; i < children.Length; i++)
        {
            var childPtr = children[i];
            if (childPtr != null && !childPtr.IsNull && childPtr.TryGet(out var childTrans) && childTrans != null
                && childTrans.m_GameObject != null && !childTrans.m_GameObject.IsNull
                && childTrans.m_GameObject.TryGet(out var childGo) && childGo != null)
            {
                CollectUnitySubtreeGameObjects(childGo, gameObjects, seen);
            }
        }
    }

    public static GameObjectNode GetFbxRootNode(GameObjectNode node, string fbxContainer)
    {
        var fbxName = Path.GetFileNameWithoutExtension(fbxContainer);
        var current = node;
        while (current.Parent?.GameObject != null)
        {
            current = current.Parent;
        }

        var namedRoot = FindNodeByName(current, fbxName);
        return namedRoot ?? current;
    }

    public static GameObjectNode? FindNodeByName(GameObjectNode node, string name)
    {
        if (node == null || node.IsPlaceholder)
        {
            return null;
        }

        if (node.GameObject != null && string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var match = FindNodeByName(child, name);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    public static GameObjectNode? FindSceneNodeByName(IReadOnlyList<GameObjectNode> sceneTreeNodes, string name)
    {
        foreach (var root in sceneTreeNodes)
        {
            var match = FindNodeByName(root, name);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    public static Mesh? FindFirstMeshUnderGameObject(GameObject root)
    {
        var meshes = new List<Mesh>();
        var renderers = new List<Renderer>();
        AssetExportService.CollectSubtreeMeshesAndRenderers(root, meshes, renderers);
        return meshes.Count > 0 ? meshes[0] : null;
    }

    public static Avatar? TryResolveAvatarFromRendererHierarchy(Renderer? renderer)
    {
        if (renderer?.m_GameObject == null || renderer.m_GameObject.IsNull || !renderer.m_GameObject.TryGet(out var go) || go == null)
        {
            return null;
        }

        var visited = new HashSet<Transform>();
        var current = go.m_Transform;
        while (current != null && visited.Add(current))
        {
            if (current.m_GameObject != null && current.m_GameObject.TryGet(out var curGo) && curGo != null)
            {
                if (curGo.m_Animator?.m_Avatar != null && curGo.m_Animator.m_Avatar.TryGet(out var av) && av != null)
                {
                    return av;
                }

                if (curGo.m_Components != null)
                {
                    for (int i = 0; i < curGo.m_Components.Length; i++)
                    {
                        var compPtr = curGo.m_Components[i];
                        if (compPtr != null && !compPtr.IsNull && compPtr.TryGet(out var comp) && comp is Animator anim)
                        {
                            curGo.m_Animator ??= anim;
                            if (anim.m_Avatar != null && anim.m_Avatar.TryGet(out var animAv) && animAv != null)
                            {
                                return animAv;
                            }
                        }
                    }
                }
            }

            if (current.m_Father == null || current.m_Father.IsNull || !current.m_Father.TryGet(out var father))
            {
                break;
            }
            current = father;
        }

        return null;
    }

    public static void CollectClipsFromController(
        RuntimeAnimatorController? controller,
        Action<AnimationClip, string> onClipFound)
    {
        if (controller == null)
        {
            return;
        }

        switch (controller)
        {
            case AnimatorController ac when ac.m_AnimationClips != null:
                foreach (var clipPtr in ac.m_AnimationClips)
                {
                    if (clipPtr != null && clipPtr.TryGet(out var clip) && clip != null)
                    {
                        onClipFound(clip, "AnimatorController");
                    }
                }
                break;

            case AnimatorOverrideController aoc:
                if (aoc.m_Clips != null)
                {
                    foreach (var pair in aoc.m_Clips)
                    {
                        if (pair?.m_OverrideClip != null && pair.m_OverrideClip.TryGet(out var ovClip) && ovClip != null)
                        {
                            onClipFound(ovClip, "AnimatorOverrideController");
                        }
                        else if (pair?.m_OriginalClip != null && pair.m_OriginalClip.TryGet(out var origClip) && origClip != null)
                        {
                            onClipFound(origClip, "AnimatorOverrideController");
                        }
                    }
                }
                if (aoc.m_Controller != null && aoc.m_Controller.TryGet(out var baseCtrl) && baseCtrl != null && !ReferenceEquals(baseCtrl, aoc))
                {
                    CollectClipsFromController(baseCtrl, onClipFound);
                }
                break;
        }
    }

    public static ObjectExportItem[] BuildObjectExportItems(IReadOnlyList<AssetItem> selected)
    {
        return selected.Select(item => new ObjectExportItem(
            item.Name,
            item.Type,
            new ExportObjectReference(
                item.SourceFile
                ?? item.Asset?.assetsFile
                ?? throw new InvalidDataException($"Missing serialized file for {item.Name}."),
                item.PathID))).ToArray();
    }

    public static ObjectExportOptions BuildObjectExportOptions(ObjectExportDialogResult selection, string? assemblies)
    {
        ExportObjectReference[] Selected(ClassIDType type) =>
            selection.Extras.Where(i => i.Type == type).Select(i => i.Reference).ToArray();

        return new ObjectExportOptions
        {
            Assemblies = assemblies,
            Roots = Selected(ClassIDType.GameObject),
            Clips = Selected(ClassIDType.AnimationClip),
            Materials = Selected(ClassIDType.Material),
            Textures = Selected(ClassIDType.Texture2D),
            Dependencies = selection.Dependencies
        };
    }

    public List<GameObjectNode> GetSelectedParentNodes()
        => GetSelectedParentNodes(_host.GetSceneTreeNodes(), _host.GetHierarchyNodes());

    public List<GameObjectNode> ResolveSelectedSceneHierarchyNodes()
        => ResolveSelectedSceneHierarchyNodes(
            _host.GetSceneTreeNodes(),
            _host.GetHierarchyNodes(),
            _host.GetSelectedSceneTreeNode());

    public async Task<List<AssetItem>> ResolveSelectedAssetsForBulkExportAsync()
    {
        bool sceneHierarchyActive = _host.GetIsSceneHierarchyTabActive();
        var selectedAssets = _host.GetSelectedAssets();
        if (!sceneHierarchyActive && selectedAssets.Count > 0)
        {
            return selectedAssets;
        }

        var selectedNodes = ResolveSelectedSceneHierarchyNodes();
        if (selectedNodes.Count > 0)
        {
            var gameObjects = await Task.Run(() => HydrateSelectedGameObjectNodesForExport(selectedNodes));
            if (gameObjects.Count > 0)
            {
                var items = new List<AssetItem>(gameObjects.Count);
                for (int i = 0; i < gameObjects.Count; i++)
                {
                    var go = gameObjects[i];
                    if (go != null)
                    {
                        items.Add(new AssetItem(go));
                    }
                }
                if (items.Count > 0)
                {
                    return items;
                }
            }
        }

        return selectedAssets;
    }

    public List<GameObject> HydrateSelectedGameObjectNodesForExport(
        IReadOnlyList<GameObjectNode> selectedNodes,
        CancellationToken cancellationToken = default)
    {
        var collected = new List<GameObject>();
        var seen = new HashSet<GameObject>();

        for (var i = 0; i < selectedNodes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = selectedNodes[i];
            if (node == null || node.IsPlaceholder)
            {
                continue;
            }

            var hydrated = _host.HydrateSceneNodeForExport(node, cancellationToken);
            for (var j = 0; j < hydrated.Count; j++)
            {
                var go = hydrated[j];
                if (go != null && seen.Add(go))
                {
                    collected.Add(go);
                }
            }
        }

        return collected.Count > 1
            ? SceneGlbExportService.GetTopLevelGameObjects(collected)
            : collected;
    }

    public List<GameObjectNode> HydrateSelectedNodesForSplitExport(
        IReadOnlyList<GameObjectNode> selectedNodes,
        CancellationToken cancellationToken = default)
    {
        var result = new List<GameObjectNode>();
        var seen = new HashSet<GameObject>();

        for (var i = 0; i < selectedNodes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = selectedNodes[i];
            if (node == null || node.IsPlaceholder)
            {
                continue;
            }

            var hydrated = _host.HydrateSceneNodeForExport(node, cancellationToken);
            if (node.GameObject != null && seen.Add(node.GameObject))
            {
                result.Add(node);
                continue;
            }

            for (var j = 0; j < hydrated.Count; j++)
            {
                var go = hydrated[j];
                if (go != null && seen.Add(go))
                {
                    result.Add(new GameObjectNode
                    {
                        Name = go.m_Name ?? string.Empty,
                        GameObject = go
                    });
                }
            }
        }

        return result;
    }

    public AnimationClip[]? GetSelectedAnimationClips()
    {
        var selectedClipItems = _host.GetSelectedAssets()
            .Where(static x => x.Type == ClassIDType.AnimationClip)
            .ToList();
        if (selectedClipItems.Count == 0)
        {
            return null;
        }

        var assetsManager = _host.GetAssetsManager();
        if (assetsManager.LazyLoading && selectedClipItems.Any(static x => x.Asset == null))
        {
            _host.EnsureLazyAssetsLoadedForExport(selectedClipItems);
        }

        var clips = selectedClipItems
            .Select(static x => x.Asset as AnimationClip)
            .Where(static clip => clip != null)
            .Cast<AnimationClip>()
            .ToArray();
        return clips.Length == 0 ? null : clips;
    }

    public IDisposable PushCompositeAlbedoBakerScope(CancellationToken token = default)
    {
        var session = MaterialShaderBakeService.CreateSession(
            _host.EnsureIndexedExternalSourcesLoaded,
            _host.ResolveSemanticRelationHandleForPreview,
            fallbackPipelineHint: _host.GetDetectedProjectRenderPipelineHint(),
            token: token);
        var scope = ModelConverter.PushCompositeAlbedoBaker(session.BakeCompositeAlbedo);
        return new CompositeBakeExportScope(session, scope);
    }

    public Texture2D? ResolveTextureForModelConverter(
        Material? material,
        string? propertyName,
        PPtr<Texture>? textureRef)
    {
        if (material == null)
        {
            return null;
        }

        if (textureRef != null && !textureRef.IsNull)
        {
            var resolved = _host.ResolveTexturePPtrForPreview(material, textureRef);
            if (resolved != null)
            {
                return resolved;
            }
        }

        if (!string.IsNullOrWhiteSpace(propertyName))
        {
            var bySlot = _host.TryLoadTextureForMaterialFromSemanticCache(material, propertyName);
            if (bySlot != null)
            {
                return bySlot;
            }
        }
        else
        {
            var cachedMain = _host.TryGetCachedMaterialMainTexture(material);
            if (cachedMain != null)
            {
                return cachedMain;
            }

            var semanticMain = _host.TryLoadTextureForMaterialFromSemanticCache(material, null);
            if (semanticMain != null)
            {
                return semanticMain;
            }
        }

        return null;
    }

    public List<Material?> ResolveExportMaterialsForPart(
        Mesh mesh,
        Renderer? renderer,
        HashSet<Material> visitedMaterials,
        HashSet<string> visitedTextures,
        string? rendererAssetId = null)
    {
        var assetsManager = _host.GetAssetsManager();
        var materials = new List<Material?>();

        if (renderer?.m_Materials != null && renderer.m_Materials.Length > 0)
        {
            for (var i = 0; i < renderer.m_Materials.Length; i++)
            {
                var matPtr = renderer.m_Materials[i];
                if (matPtr == null || matPtr.IsNull)
                {
                    materials.Add(null);
                    continue;
                }

                Material? mat = null;
                if (!matPtr.TryGet(out mat) && assetsManager.LazyLoading)
                {
                    var matHandle = _host.FindMaterialHandleForPPtr(renderer, matPtr);
                    if (matHandle != null)
                    {
                        mat = _host.ResolveSemanticRelationHandleForPreview(matHandle) as Material;
                    }
                }
                materials.Add(mat);
            }
        }

        if (assetsManager.LazyLoading && !materials.Any(static m => m != null))
        {
            var effectiveRendererId = !string.IsNullOrWhiteSpace(rendererAssetId)
                ? rendererAssetId
                : (renderer != null ? _host.GetPreviewObjectKey(renderer) : null);
            var resolvedSlots = _host.TryLoadResolvedMeshMaterialsForPreview(mesh, effectiveRendererId);
            if (resolvedSlots.Count > 0)
            {
                var slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, resolvedSlots.Max(static s => s.SubMeshIndex) + 1);
                var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
                for (var s = 0; s < resolvedSlots.Count; s++)
                {
                    var slot = resolvedSlots[s];
                    if (slot.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(slot.SubMeshIndex))
                    {
                        bySubMesh[slot.SubMeshIndex] = slot;
                    }
                }

                materials.Clear();
                for (var s = 0; s < slotCount; s++)
                {
                    if (bySubMesh.TryGetValue(s, out var slot))
                    {
                        var resolvedMat = !string.IsNullOrWhiteSpace(slot.MaterialAssetId)
                            ? _host.ResolvePreviewCandidateAsset(slot.MaterialAssetId) as Material
                            : null;
                        if (!string.IsNullOrWhiteSpace(slot.MainTextureAssetId))
                        {
                            Texture2D? resolvedTex = visitedTextures.Add($"resolvedTex|{slot.MainTextureAssetId}")
                                ? _host.ResolvePreviewCandidateAsset(slot.MainTextureAssetId) as Texture2D
                                : assetsManager.ProjectIndex?.GetHandle(slot.MainTextureAssetId)?.RealObject as Texture2D;

                            if (resolvedMat != null && resolvedTex != null)
                            {
                                _host.CacheMaterialMainTexture(resolvedMat, resolvedTex);
                            }
                        }
                        materials.Add(resolvedMat);
                    }
                    else
                    {
                        materials.Add(null);
                    }
                }
            }
        }

        if (!materials.Any(static m => m != null))
        {
            materials = _host.FindMaterialsForMesh(mesh);
        }

        if (assetsManager.LazyLoading && materials.Count > 0)
        {
            EnsureMaterialTexturesLoadedForExport(materials, visitedMaterials, visitedTextures);
        }

        return materials;
    }

    public void EnsureRendererMaterialsLoadedForExport(
        Renderer renderer,
        HashSet<Material>? visitedMaterials = null,
        HashSet<string>? visitedTextures = null)
    {
        if (renderer.m_Materials == null)
        {
            return;
        }

        var assetsManager = _host.GetAssetsManager();
        var loadedMaterials = new List<Material?>(renderer.m_Materials.Length);
        for (int i = 0; i < renderer.m_Materials.Length; i++)
        {
            var matPtr = renderer.m_Materials[i];
            if (matPtr == null || matPtr.IsNull)
            {
                continue;
            }

            Material? mat = null;
            if (!matPtr.TryGet(out mat) && assetsManager.LazyLoading)
            {
                var matHandle = _host.FindMaterialHandleForPPtr(renderer, matPtr);
                if (matHandle != null)
                {
                    mat = _host.ResolveSemanticRelationHandleForPreview(matHandle) as Material;
                }
            }
            if (mat != null)
            {
                loadedMaterials.Add(mat);
            }
        }

        EnsureMaterialTexturesLoadedForExport(loadedMaterials, visitedMaterials, visitedTextures);
    }

    public void EnsureMaterialTexturesLoadedForExport(
        IReadOnlyList<Material?> materials,
        HashSet<Material>? visitedMaterials = null,
        HashSet<string>? visitedTextures = null)
    {
        if (materials == null || materials.Count == 0)
        {
            return;
        }

        var assetsManager = _host.GetAssetsManager();
        for (int i = 0; i < materials.Count; i++)
        {
            var rootMat = materials[i];
            if (rootMat == null)
            {
                continue;
            }

            Material? currentMat = rootMat;
            int depth = 0;
            while (currentMat != null && depth++ < 8)
            {
                if (visitedMaterials != null && !visitedMaterials.Add(currentMat))
                {
                    break;
                }

                var texEnvs = currentMat.m_SavedProperties?.m_TexEnvs;
                bool resolvedAnyTexture = false;
                if (texEnvs != null)
                {
                    var matFile = currentMat.assetsFile?.fileName ?? string.Empty;
                    foreach (var texEnv in texEnvs)
                    {
                        var texRef = texEnv.Value?.m_Texture;
                        if (texRef != null && !texRef.IsNull)
                        {
                            if (visitedTextures != null && !visitedTextures.Add($"{matFile}|{texRef.m_FileID}|{texRef.m_PathID}"))
                            {
                                resolvedAnyTexture = true;
                                continue;
                            }

                            if (_host.ResolveTexturePPtrForPreview(currentMat, texRef) != null)
                            {
                                resolvedAnyTexture = true;
                            }
                        }
                    }
                }

                if (assetsManager.LazyLoading && !resolvedAnyTexture)
                {
                    _ = _host.TryLoadTextureForMaterialFromSemanticCache(currentMat, null);
                }

                if (currentMat.m_Parent != null && !currentMat.m_Parent.IsNull)
                {
                    if (!currentMat.m_Parent.TryGet(out var parentMat) && assetsManager.LazyLoading)
                    {
                        var parentHandle = _host.FindMaterialHandleForPPtr(currentMat, currentMat.m_Parent);
                        parentMat = parentHandle != null
                            ? _host.ResolveSemanticRelationHandleForPreview(parentHandle) as Material
                            : null;
                    }
                    currentMat = parentMat;
                }
                else
                {
                    break;
                }
            }
        }
    }

    public void HydrateAnimatorHierarchyMaterialsForExport(Animator animator, IReadOnlyList<GameObject> selectedGameObjects)
    {
        if (!_host.GetAssetsManager().LazyLoading)
        {
            return;
        }

        var visitedMaterials = new HashSet<Material>();
        var visitedTextures = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<GameObject>();
        if (selectedGameObjects.Count > 0)
        {
            roots.AddRange(selectedGameObjects);
        }
        else if (animator.m_GameObject != null && animator.m_GameObject.TryGet(out var animGo) && animGo != null)
        {
            roots.Add(animGo);
        }

        var subMeshes = new List<Mesh>();
        var subRenderers = new List<Renderer>();
        foreach (var root in roots)
        {
            AssetExportService.CollectSubtreeMeshesAndRenderers(root, subMeshes, subRenderers);
        }

        foreach (var renderer in subRenderers)
        {
            EnsureRendererMaterialsLoadedForExport(renderer, visitedMaterials, visitedTextures);
        }
    }

    public List<SerializedFile> CollectSeedFilesAndLinkComponents(IReadOnlyList<GameObject> gameObjects)
    {
        var seedFiles = new List<SerializedFile>();
        var seenSeedFiles = new HashSet<SerializedFile>();
        for (var i = 0; i < gameObjects.Count; i++)
        {
            var go = gameObjects[i];
            if (go == null)
            {
                continue;
            }

            if (go.assetsFile != null && seenSeedFiles.Add(go.assetsFile))
            {
                _host.EnsureLocalHierarchyObjectsLoadedForFile(go.assetsFile, CancellationToken.None);
                seedFiles.Add(go.assetsFile);
            }
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
        }

        return seedFiles;
    }

    public ModelConverter CreateModelConverter(
        string rootName,
        List<GameObject> gameObjects,
        AnimationClip[]? clips,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<Renderer, Mesh, int, Material?>? materialResolver = null,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver = null)
    {
        var exportOptions = _host.GetExportOptions();
        var effectiveTexResolver = textureResolver ?? ResolveTextureForModelConverter;
        return clips == null
            ? new ModelConverter(rootName, gameObjects, exportOptions.ConvertTextureFormat, textureResolver: effectiveTexResolver, meshResolver: meshResolver, materialResolver: materialResolver)
            : new ModelConverter(rootName, gameObjects, exportOptions.ConvertTextureFormat, clips, textureResolver: effectiveTexResolver, meshResolver: meshResolver, materialResolver: materialResolver);
    }

    public ModelConverter CreateModelConverter(
        GameObject gameObject,
        AnimationClip[]? clips,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<Renderer, Mesh, int, Material?>? materialResolver = null,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver = null)
    {
        var exportOptions = _host.GetExportOptions();
        var effectiveTexResolver = textureResolver ?? ResolveTextureForModelConverter;
        return clips == null
            ? new ModelConverter(gameObject, exportOptions.ConvertTextureFormat, textureResolver: effectiveTexResolver, meshResolver: meshResolver, materialResolver: materialResolver)
            : new ModelConverter(gameObject, exportOptions.ConvertTextureFormat, clips, textureResolver: effectiveTexResolver, meshResolver: meshResolver, materialResolver: materialResolver);
    }

    public ModelConverter BuildMergedObjectsSceneModelConverter(
        string rootName,
        IReadOnlyList<GameObject> gameObjects,
        Func<Renderer, Mesh?> meshResolver,
        Func<Renderer, Mesh, int, Material?> materialResolver,
        CancellationToken cancellationToken = default)
    {
        var exportOptions = _host.GetExportOptions();
        var lastSceneExportOptions = _host.GetLastSceneExportOptions();
        var hasActiveRoot = gameObjects.Any(static go => go != null && go.m_IsActive);
        var effectiveIncludeInactive = lastSceneExportOptions.IncludeInactive || !hasActiveRoot;
        var sceneOptions = _presetCoordinator.BuildSceneConversionOptions(lastSceneExportOptions);

        var sceneName = gameObjects.Count == 1 && !string.IsNullOrWhiteSpace(gameObjects[0].m_Name)
            ? gameObjects[0].m_Name
            : (string.IsNullOrWhiteSpace(rootName) ? "MergedModel" : rootName);

        return ModelConverter.CreateForScene(
            sceneName: sceneName,
            rootGameObjects: gameObjects,
            imageFormat: exportOptions.ConvertTextureFormat,
            includeInactive: effectiveIncludeInactive,
            includeAnimations: exportOptions.ExportAnimations,
            textureResolver: ResolveTextureForModelConverter,
            cancellationToken: cancellationToken,
            meshResolver: meshResolver,
            materialResolver: materialResolver,
            skipDisabledRenderers: true,
            sceneOptions: sceneOptions);
    }

    public ModelConverter BuildSplitObjectModelConverter(
        GameObject gameObject,
        AnimationClip[]? clips,
        Func<Renderer, Mesh?> meshResolver,
        Func<Renderer, Mesh, int, Material?> materialResolver,
        object? resolverLock = null)
    {
        ArgumentNullException.ThrowIfNull(gameObject);
        SceneGlbExportService.EnsureGameObjectComponentsLinked(gameObject);

        Mesh? ResolveMesh(Renderer r)
        {
            if (resolverLock != null)
            {
                lock (resolverLock)
                {
                    return meshResolver(r);
                }
            }
            return meshResolver(r);
        }

        Material? ResolveMaterial(Renderer r, Mesh m, int slot)
        {
            if (resolverLock != null)
            {
                lock (resolverLock)
                {
                    return materialResolver(r, m, slot);
                }
            }
            return materialResolver(r, m, slot);
        }

        Texture2D? ResolveTexture(Material mat, string prop, PPtr<Texture>? texRef)
        {
            if (resolverLock != null)
            {
                lock (resolverLock)
                {
                    return ResolveTextureForModelConverter(mat, prop, texRef);
                }
            }
            return ResolveTextureForModelConverter(mat, prop, texRef);
        }

        return CreateModelConverter(
            gameObject,
            clips,
            meshResolver: ResolveMesh,
            materialResolver: ResolveMaterial,
            textureResolver: ResolveTexture);
    }

    public AssetBatchExportOptions CreateBatchExportOptions(
        Action<int>? uiProgressCallback,
        int maxDegreeOfParallelism,
        int maxSourceFilesPerBatch,
        long maxAssetBytesPerBatch,
        Action<LazyExportSourceBatch, int>? onBatchLoaded) =>
        CreateBatchExportOptions(
            uiProgressCallback,
            maxDegreeOfParallelism,
            maxSourceFilesPerBatch,
            maxAssetBytesPerBatch,
            onBatchLoaded,
            sourceFilesLocked: false);

    internal AssetBatchExportOptions CreateBatchExportOptions(
        Action<int>? uiProgressCallback,
        int maxDegreeOfParallelism,
        int maxSourceFilesPerBatch,
        long maxAssetBytesPerBatch,
        Action<LazyExportSourceBatch, int>? onBatchLoaded,
        bool sourceFilesLocked)
    {
        var assetsManager = _host.GetAssetsManager();
        return new AssetBatchExportOptions
        {
            ExportOptions = _host.GetExportOptions(),
            AssetsManager = assetsManager,
            AssemblyLoader = _host.GetAssemblyLoader(),
            IsLazyLoading = assetsManager.LazyLoading,
            LazySourceKeyResolver = _host.ResolveLazyExportSourceKey,
            EnsureLazyBatchLoaded = _host.EnsureLazyBatchLoadedForExport,
            PrepareExportBatch = materials => EnsureMaterialTexturesLoadedForExport(materials.Cast<Material?>().ToList()),
            ReleaseLazyBatch = _host.ReleaseLazyExportBatch,
            SnapshotInitiallyLoadedFileNames = () =>
            {
                lock (assetsManager.loadLock)
                {
                    return assetsManager.assetsFileList
                        .Select(static f => f.fileName)
                        .Where(static n => !string.IsNullOrEmpty(n))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
            },
            SuspendLruEviction = () => assetsManager.LruCache.SuspendEviction(),
            ConvertAssetExporter = ExportConvertFile,
            FindIndexedModelGroup = FindIndexedModelGroupForExport,
            FormatPrefab = _host.FormatPrefab,
            ProgressReporter = _host.GetExportState(),
            UiProgressCallback = uiProgressCallback,
            StatusUpdate = _host.StatusUpdate,
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            MaxSourceFilesPerBatch = maxSourceFilesPerBatch,
            MaxAssetBytesPerBatch = maxAssetBytesPerBatch,
            CurrentExportWriteIntervalMs = AssetExportService.DefaultCurrentExportWriteIntervalMs,
            UiProgressIntervalMs = AssetExportService.DefaultExportUiProgressIntervalMs,
            OnBatchLoaded = onBatchLoaded,
            ThrowOnCancellation = false,
            SourceFilesLocked = sourceFilesLocked
        };
    }

    public bool ExportConvertFile(
        AssetItem item,
        string exportPath,
        AssetStudio.Modding.ExportConversionContext conversionContext)
    {
        var exportOptions = _host.GetExportOptions();
        if (ContextualModelExport.CanExport(item.Type))
        {
            return ContextualModelExport.Export(
                item,
                exportPath,
                conversionContext,
                exportOptions,
                useLoadedHierarchy: !_host.GetAssetsManager().LazyLoading,
                findIndexedGroup: conversionContext.GetIndexedModelGroup,
                textureResolver: ResolveTextureForModelConverter);
        }

        return AssetExportService.ExportStandardConvertedAsset(
            item,
            exportPath,
            conversionContext,
            exportOptions,
            _host.GetAssemblyLoader(),
            _host.FormatPrefab);
    }

    internal ModelExportGroupReference? FindIndexedModelGroupForExport(AssetItem item)
    {
        ModelGroupInfo? group = null;
        List<ModelGroupMeshInfo>? parts = null;
        string assetId = item.Handle?.UniqueID ?? _host.GetPreviewObjectKey(item.Asset);
        var found = item.Type switch
        {
            ClassIDType.Mesh => TryFindModelGroupForMesh(assetId, out group, out parts),
            ClassIDType.Animator when item.Asset is Animator animator => TryFindModelGroupForAnimator(animator, out group, out parts),
            ClassIDType.Avatar => TryFindModelGroupForAvatar(assetId, out group, out parts),
            _ => false
        };

        return found && group != null && parts is { Count: > 0 }
            ? new ModelExportGroupReference(group.GroupId, group.GroupName, () => ResolveModelGroupForExport(group, parts))
            : null;
    }

    internal ModelExportGroup ResolveModelGroupForExport(
        ModelGroupInfo group,
        IReadOnlyList<ModelGroupMeshInfo> groupMeshes)
    {
        var assetsManager = _host.GetAssetsManager();
        var visitedMaterials = new HashSet<Material>();
        var visitedTextures = new HashSet<string>(StringComparer.Ordinal);

        var rootGameObject = !string.IsNullOrWhiteSpace(group.RootGameObjectAssetId)
            ? _host.ResolvePreviewCandidateAsset(group.RootGameObjectAssetId) as GameObject
            : null;
        var animator = !string.IsNullOrWhiteSpace(group.AnimatorAssetId)
            ? _host.ResolvePreviewCandidateAsset(group.AnimatorAssetId) as Animator
            : null;
        if (rootGameObject == null && animator?.m_GameObject != null)
        {
            animator.m_GameObject.TryGet(out rootGameObject);
        }

        var avatar = !string.IsNullOrWhiteSpace(group.AvatarAssetId)
            ? _host.ResolveAvatarPreviewCandidate(group.AvatarAssetId)
            : null;
        if (avatar == null && animator?.m_Avatar != null)
        {
            animator.m_Avatar.TryGet(out avatar);
        }

        var resolvedMeshes = new List<Mesh>(groupMeshes.Count);
        var resolvedRenderers = new List<Renderer>(groupMeshes.Count);
        var partTransforms = new List<float[]?>(groupMeshes.Count);
        var partMaterials = new List<IReadOnlyList<Material>>(groupMeshes.Count);
        var partNames = new List<string>(groupMeshes.Count);

        for (int i = 0; i < groupMeshes.Count; i++)
        {
            var part = groupMeshes[i];
            if (string.IsNullOrWhiteSpace(part.MeshAssetId))
            {
                continue;
            }

            var mesh = _host.ResolveMeshPreviewCandidate(part.MeshAssetId);
            if (mesh == null)
            {
                continue;
            }

            var renderer = !string.IsNullOrWhiteSpace(part.RendererAssetId)
                ? _host.ResolvePreviewCandidateAsset(part.RendererAssetId) as Renderer
                : null;
            if (renderer == null)
            {
                if (assetsManager.LazyLoading && mesh.assetsFile != null)
                {
                    _host.EnsureLocalHierarchyObjectsLoadedForFile(mesh.assetsFile, CancellationToken.None);
                }
                renderer = _host.FindSkinnedRendererForAvatarMesh(avatar, mesh)
                    ?? TryFindRendererForMeshFromSemanticCache(mesh)
                    ?? FindSingleRendererForMeshForExport(mesh);
            }
            if (assetsManager.LazyLoading)
            {
                _host.EnsureLocalHierarchyObjectsLoadedForFile(renderer?.assetsFile ?? mesh.assetsFile, CancellationToken.None);
            }

            var materials = ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures, part.RendererAssetId);
            var nonNullMaterials = materials.Where(static m => m != null).Cast<Material>().ToList();

            resolvedMeshes.Add(mesh);
            resolvedRenderers.Add(renderer!);
            partTransforms.Add(part.TransformMatrix);
            partMaterials.Add(nonNullMaterials);
            partNames.Add(!string.IsNullOrWhiteSpace(part.GameObjectName) ? part.GameObjectName : mesh.m_Name ?? $"Part_{i}");
        }

        var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
            ? group.GroupName
            : group.RootGameObjectName;
        return new ModelExportGroup(
            groupName,
            rootGameObject,
            resolvedMeshes,
            resolvedRenderers,
            avatar,
            partTransforms,
            partMaterials,
            partNames);
    }

    internal bool TryFindModelGroupForMesh(
        Mesh mesh,
        out ModelGroupInfo? group,
        out List<ModelGroupMeshInfo> groupMeshes)
        => TryFindModelGroupForMesh(_host.GetPreviewObjectKey(mesh), out group, out groupMeshes);

    internal bool TryFindModelGroupForMesh(
        string meshId,
        out ModelGroupInfo? group,
        out List<ModelGroupMeshInfo> groupMeshes)
    {
        group = null;
        groupMeshes = new List<ModelGroupMeshInfo>();
        if (string.IsNullOrWhiteSpace(meshId))
        {
            return false;
        }

        var candidates = _host.LoadModelGroupCandidatesForMeshAssetIdForPreview(meshId);
        if (candidates.Count == 0)
        {
            return false;
        }

        ModelGroupCandidateInfo? best = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.Meshes.Count == 0)
            {
                continue;
            }

            if (best == null)
            {
                best = candidate;
                continue;
            }

            bool bestIsMulti = best.Meshes.Count > 1;
            bool candIsMulti = candidate.Meshes.Count > 1;
            if (candIsMulti && !bestIsMulti)
            {
                best = candidate;
            }
            else if (candIsMulti == bestIsMulti && candidate.Group.Confidence > best.Group.Confidence)
            {
                best = candidate;
            }
        }

        if (best == null)
        {
            return false;
        }

        group = best.Group;
        groupMeshes = best.Meshes;
        return true;
    }

    internal bool TryFindModelGroupForAvatar(
        Avatar avatar,
        out ModelGroupInfo? group,
        out List<ModelGroupMeshInfo> groupMeshes)
        => TryFindModelGroupForAvatar(_host.GetPreviewObjectKey(avatar), out group, out groupMeshes);

    internal bool TryFindModelGroupForAvatar(
        string avatarId,
        out ModelGroupInfo? group,
        out List<ModelGroupMeshInfo> groupMeshes)
    {
        group = null;
        groupMeshes = new List<ModelGroupMeshInfo>();
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return false;
        }

        var groupsByAvatar = _host.LoadModelGroupsByAvatarIdsForPreview(new[] { avatarId });
        if (!groupsByAvatar.TryGetValue(avatarId, out var groups) || groups.Count == 0)
        {
            return false;
        }

        var orderedGroups = groups
            .OrderByDescending(static g => !string.IsNullOrWhiteSpace(g.AnimatorAssetId))
            .ThenByDescending(static g => !string.IsNullOrWhiteSpace(g.RootGameObjectAssetId))
            .ThenByDescending(static g => !g.GroupId.StartsWith("modelgroup:avatar:", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static g => g.Confidence)
            .ToList();

        for (int i = 0; i < orderedGroups.Count; i++)
        {
            var candidate = orderedGroups[i];
            var meshes = _host.LoadModelGroupMeshesForPreview(candidate.GroupId);
            if (meshes.Count > 0)
            {
                group = candidate;
                groupMeshes = meshes;
                return true;
            }
        }

        return false;
    }

    internal bool TryFindModelGroupForAnimator(
        Animator animator,
        out ModelGroupInfo? group,
        out List<ModelGroupMeshInfo> groupMeshes)
    {
        group = null;
        groupMeshes = new List<ModelGroupMeshInfo>();

        if (animator.m_Avatar != null && animator.m_Avatar.TryGet(out var avatar) && avatar != null)
        {
            if (TryFindModelGroupForAvatar(avatar, out group, out groupMeshes))
            {
                return true;
            }
        }

        if (animator.m_GameObject != null && animator.m_GameObject.TryGet(out var go) && go != null)
        {
            var firstMesh = FindFirstMeshUnderGameObject(go);
            if (firstMesh != null && TryFindModelGroupForMesh(firstMesh, out group, out groupMeshes))
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryNarrowMultiRootModelGroupMeshes(
        IReadOnlyList<ModelGroupMeshInfo> groupMeshes,
        string? groupName,
        Avatar? avatar,
        out List<ModelGroupMeshInfo> narrowedParts,
        out GameObject? selectedRootGo,
        out Animator? selectedAnimator)
    {
        narrowedParts = new List<ModelGroupMeshInfo>();
        selectedRootGo = null;
        selectedAnimator = null;

        var buckets = new Dictionary<Transform, List<(ModelGroupMeshInfo Info, Renderer? Renderer)>>();
        for (int i = 0; i < groupMeshes.Count; i++)
        {
            var part = groupMeshes[i];
            Renderer? renderer = !string.IsNullOrWhiteSpace(part.RendererAssetId)
                ? _host.ResolvePreviewCandidateAsset(part.RendererAssetId) as Renderer
                : null;
            GameObject? partGo = null;
            if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var rgo))
            {
                partGo = rgo;
            }
            else if (!string.IsNullOrWhiteSpace(part.GameObjectAssetId))
            {
                partGo = _host.ResolvePreviewCandidateAsset(part.GameObjectAssetId) as GameObject;
            }

            var rootTr = SemanticGraphService.FindTopRootTransform(partGo?.m_Transform);
            if (rootTr == null)
            {
                continue;
            }

            if (!buckets.TryGetValue(rootTr, out var list))
            {
                list = new List<(ModelGroupMeshInfo, Renderer?)>();
                buckets[rootTr] = list;
            }
            list.Add((part, renderer));
        }

        if (buckets.Count <= 1)
        {
            return false;
        }

        var rigHashes = avatar != null ? SemanticGraphService.ExtractAvatarRigBoneHashes(avatar) : null;
        string targetStem = SemanticGraphService.NormalizeModelGroupStem(avatar?.m_Name ?? groupName);
        double bestScore = double.NegativeInfinity;
        List<(ModelGroupMeshInfo Info, Renderer? Renderer)>? bestBucket = null;
        GameObject? bestGo = null;
        Animator? bestAnim = null;

        foreach (var (rootTr, list) in buckets)
        {
            GameObject? rootGo = null;
            rootTr.m_GameObject?.TryGet(out rootGo);
            var rootAnim = rootGo?.m_Animator;

            bool reasonableScale = SemanticGraphService.IsReasonablePositiveRootScale(rootTr.m_LocalScale);

            double score = reasonableScale ? 1000.0 : 0.0;
            if (rootAnim != null && avatar != null && rootAnim.m_Avatar != null
                && rootAnim.m_Avatar.TryGet(out var animAv) && ReferenceEquals(animAv, avatar))
            {
                score += 500.0;
            }

            string rootStem = SemanticGraphService.NormalizeModelGroupStem(rootGo?.m_Name);
            if (!string.IsNullOrEmpty(targetStem) && !string.IsNullOrEmpty(rootStem))
            {
                if (string.Equals(rootStem, targetStem, StringComparison.OrdinalIgnoreCase))
                {
                    score += 300.0;
                }
                else if (rootStem.Contains(targetStem, StringComparison.OrdinalIgnoreCase)
                    || targetStem.Contains(rootStem, StringComparison.OrdinalIgnoreCase))
                {
                    score += 150.0;
                }
            }

            if (rigHashes != null && rigHashes.Count > 0)
            {
                int overlap = 0;
                int total = 0;
                foreach (var entry in list)
                {
                    if (entry.Renderer is SkinnedMeshRenderer smr && smr.m_Mesh != null && smr.m_Mesh.TryGet(out var m)
                        && m?.m_BoneNameHashes != null && m.m_BoneNameHashes.Length > 0)
                    {
                        total += m.m_BoneNameHashes.Length;
                        for (int b = 0; b < m.m_BoneNameHashes.Length; b++)
                        {
                            if (rigHashes.Contains(m.m_BoneNameHashes[b]))
                            {
                                overlap++;
                            }
                        }
                    }
                }
                if (total > 0)
                {
                    score += ((double)overlap / total) * 200.0;
                }
            }

            score += Math.Min(list.Count, 16) * 5.0;

            if (score > bestScore)
            {
                bestScore = score;
                bestBucket = list;
                bestGo = rootGo;
                bestAnim = rootAnim;
            }
        }

        if (bestBucket == null || bestBucket.Count == 0)
        {
            return false;
        }

        narrowedParts = bestBucket.Select(static x => x.Info).ToList();
        selectedRootGo = bestGo;
        selectedAnimator = bestAnim;
        Logger.Info($"Narrowed multi-root ModelGroup '{groupName}' from {groupMeshes.Count} parts across {buckets.Count} prefabs to {narrowedParts.Count} part(s) under '{bestGo?.m_Name ?? "root"}'.");
        return true;
    }

    public bool TryBuildEagerModelGroupForMesh(
        Mesh mesh,
        out string groupName,
        out GameObject? rootGameObject,
        out List<Mesh> meshes,
        out List<Renderer> renderers,
        out Avatar? avatar)
    {
        groupName = mesh.m_Name ?? "Model";
        rootGameObject = null;
        meshes = new List<Mesh>();
        renderers = new List<Renderer>();
        avatar = null;

        var assetsManager = _host.GetAssetsManager();
        List<SerializedFile> filesSnapshot;
        lock (assetsManager.loadLock)
        {
            filesSnapshot = assetsManager.assetsFileList.ToList();
        }

        if (!BuildEagerModelGroupLookup(filesSnapshot).TryGetValue(mesh, out var entry) || entry.Meshes.Count == 0)
        {
            return false;
        }

        groupName = entry.GroupName;
        rootGameObject = entry.RootGameObject;
        meshes = entry.Meshes;
        renderers = entry.Renderers;
        avatar = entry.Avatar;
        return true;
    }

    public bool TryBuildEagerModelGroupForAvatar(
        Avatar avatar,
        out string groupName,
        out GameObject? rootGameObject,
        out List<Mesh> meshes,
        out List<Renderer> renderers)
    {
        groupName = avatar.m_Name ?? "Avatar";
        rootGameObject = null;
        meshes = new List<Mesh>();
        renderers = new List<Renderer>();

        var assetsManager = _host.GetAssetsManager();
        List<SerializedFile> filesSnapshot;
        lock (assetsManager.loadLock)
        {
            filesSnapshot = assetsManager.assetsFileList.ToList();
        }

        for (int f = 0; f < filesSnapshot.Count && rootGameObject == null; f++)
        {
            var objects = _host.SnapshotFileObjects(filesSnapshot[f]);
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i] is Animator anim
                    && anim.m_Avatar != null
                    && anim.m_Avatar.TryGet(out var animAvatar)
                    && ReferenceEquals(animAvatar, avatar)
                    && anim.m_GameObject != null
                    && anim.m_GameObject.TryGet(out var animGo)
                    && animGo != null)
                {
                    rootGameObject = animGo;
                    break;
                }
            }
        }

        if (rootGameObject == null)
        {
            return false;
        }

        groupName = !string.IsNullOrWhiteSpace(rootGameObject.m_Name) ? rootGameObject.m_Name : groupName;
        AssetExportService.CollectSubtreeMeshesAndRenderers(rootGameObject, meshes, renderers);
        return meshes.Count > 0;
    }

    public Dictionary<string, Mesh> BuildInMemoryPreviewMeshLookup(PreviewModelExportTarget target)
    {
        var map = new Dictionary<string, Mesh>(StringComparer.Ordinal);
        void AddMesh(Mesh? m)
        {
            if (m == null)
            {
                return;
            }
            var key = _host.GetPreviewObjectKey(m);
            if (!string.IsNullOrWhiteSpace(key))
            {
                map.TryAdd(key, m);
            }
        }

        AddMesh(target.PrimaryMesh);
        for (var i = 0; i < target.CandidateMeshes.Count; i++)
        {
            AddMesh(target.CandidateMeshes[i]);
        }
        return map;
    }

    public Renderer? FindSingleRendererForMeshForExport(Mesh mesh)
    {
        if (mesh.assetsFile != null)
        {
            var localMatch = FindSingleRendererForMeshInFile(mesh, mesh.assetsFile);
            if (localMatch != null)
            {
                return localMatch;
            }
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        for (var f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file == null || ReferenceEquals(file, mesh.assetsFile))
            {
                continue;
            }
            var match = FindSingleRendererForMeshInFile(mesh, file);
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    public Renderer? FindSingleRendererForMeshInFile(Mesh mesh, SerializedFile file)
    {
        var objs = _host.SnapshotFileObjects(file);

        for (var i = 0; i < objs.Length; i++)
        {
            if (objs[i] is SkinnedMeshRenderer smr
                && smr.m_Mesh != null
                && ((smr.m_Mesh.m_FileID == 0 && smr.m_Mesh.m_PathID == mesh.m_PathID && ReferenceEquals(file, mesh.assetsFile))
                    || (smr.m_Mesh.TryGet(out var smrMesh) && _host.AreSamePreviewObject(smrMesh, mesh))))
            {
                return smr;
            }

            if (objs[i] is MeshFilter mf
                && mf.m_Mesh != null
                && ((mf.m_Mesh.m_FileID == 0 && mf.m_Mesh.m_PathID == mesh.m_PathID && ReferenceEquals(file, mesh.assetsFile))
                    || (mf.m_Mesh.TryGet(out var mfMesh) && _host.AreSamePreviewObject(mfMesh, mesh)))
                && mf.m_GameObject != null
                && mf.m_GameObject.TryGet(out var mfGo)
                && mfGo != null)
            {
                if (mfGo.m_MeshRenderer != null)
                {
                    return mfGo.m_MeshRenderer;
                }

                if (mfGo.m_Components != null)
                {
                    for (int c = 0; c < mfGo.m_Components.Length; c++)
                    {
                        var compPtr = mfGo.m_Components[c];
                        if (compPtr != null && !compPtr.IsNull && compPtr.TryGet(out var comp) && comp is MeshRenderer mr)
                        {
                            mfGo.m_MeshRenderer = mr;
                            return mr;
                        }
                    }
                }
            }
        }

        return null;
    }

    public Renderer? TryFindRendererForMeshFromSemanticCache(Mesh mesh)
    {
        var assetsManager = _host.GetAssetsManager();
        var currentScanResult = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        if (!assetsManager.LazyLoading || mesh.assetsFile == null || currentScanResult == null || sqliteCache == null)
        {
            return null;
        }

        var folderPath = _host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return null;
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        if (string.IsNullOrWhiteSpace(meshAssetId))
        {
            return null;
        }

        var signature = sqliteCache.GetFolderSignature(currentScanResult);
        var rendererIds = sqliteCache.LoadMeshRendererAssetIds(folderPath, signature, meshAssetId);
        foreach (var rendererId in rendererIds)
        {
            if (string.IsNullOrWhiteSpace(rendererId))
            {
                continue;
            }

            var handle = assetsManager.ProjectIndex?.GetHandle(rendererId);
            if (handle != null && _host.ResolveSemanticRelationHandleForPreview(handle) is Renderer resolvedRenderer)
            {
                return resolvedRenderer;
            }
        }

        return null;
    }

    public Avatar? TryResolveAvatarFromClipsOrHierarchy(
        IReadOnlyList<AnimationClip> clips,
        AssetItem? modelAssetItem,
        GameObject? rootGo)
    {
        if (modelAssetItem != null)
        {
            var anim = FindAnimatorForModelExport(modelAssetItem);
            if (anim?.m_Avatar != null && anim.m_Avatar.TryGet(out var animAv) && animAv != null)
            {
                return animAv;
            }
        }

        if (rootGo?.m_Animator?.m_Avatar != null && rootGo.m_Animator.m_Avatar.TryGet(out var goAv) && goAv != null)
        {
            return goAv;
        }

        for (var i = 0; i < clips.Count; i++)
        {
            var avatars = _host.FindCandidateAvatarsForAnimationClip(clips[i]);
            if (avatars.Count > 0)
            {
                return avatars[0];
            }
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        for (var f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file == null)
            {
                continue;
            }

            var objs = _host.SnapshotFileObjects(file);
            foreach (var av in objs.OfType<Avatar>())
            {
                if (clips.Any(c => _host.IsAnimationClipCompatibleWithAvatar(c, av)))
                {
                    return av;
                }
            }
        }

        return null;
    }

    public Mesh? TryFindCompatibleMeshForClipsInLoadedFiles(IReadOnlyList<AnimationClip> clips)
    {
        for (var i = 0; i < clips.Count; i++)
        {
            var cachedMeshes = _host.TryLoadMeshesForAnimationClipFromSemanticCache(clips[i]);
            if (cachedMeshes.Count > 0)
            {
                return cachedMeshes[0];
            }
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        for (var f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file == null)
            {
                continue;
            }

            var objs = _host.SnapshotFileObjects(file);
            foreach (var mesh in objs.OfType<Mesh>())
            {
                if (clips.Any(c => _host.IsAnimationClipCompatibleWithMesh(c, mesh)))
                {
                    return mesh;
                }
            }
        }

        return null;
    }
}
