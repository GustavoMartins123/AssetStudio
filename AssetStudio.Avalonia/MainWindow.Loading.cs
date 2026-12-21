#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal ProjectSessionCoordinatorService ProjectSessionCoordinator => _projectSessionCoordinator;
    internal PreviewResolutionCoordinatorService PreviewResolutionCoordinator => _previewResolutionCoordinator;

    private ProjectSessionActivation BeginProjectSessionTransition(string? projectKey = null)
    {
        var activation = GetSessionLifecycleCoordinator().BeginSessionTransition(projectKey);
        System.Threading.Interlocked.Exchange(ref _exportCoordinator, null);
        SyncSceneRenderingSessionCache();
        return activation;
    }

    private void TeardownActiveProjectSession()
        => GetSessionLifecycleCoordinator().TeardownActiveSession();

    private struct BuildAssetStructuresResult
    {
        public string? ProductName;
        public List<AssetItem> ExportableAssets;
        public List<AssetItem> NewExportableAssets;
        public List<GameObjectNode> SceneTreeNodes;
        public Dictionary<AssetStudio.Object, AssetItem> ObjectToAssetItemCache;
        public Dictionary<Mesh, List<Material?>> MeshToMaterialsCache;
        public Dictionary<Mesh, List<string>> MeshAssociatedRenderersCache;
        public Dictionary<Mesh, HashSet<string>> MeshSourceTypesCache;
        public Dictionary<Material, Texture2D?> MaterialMainTextureCache;
        public Dictionary<Material, Material?> MaterialPreviewMaterialCache;
        public Dictionary<Material, Dictionary<string, Texture2D?>> MaterialTextureSlotsCache;
        public SemanticAssetRelations SemanticRelations;
        public Dictionary<AnimationClip, Avatar?> AnimationClipAvatarCache;
        public Dictionary<Avatar, Mesh?> AvatarMeshCache;
        public Dictionary<Mesh, Avatar?> MeshAvatarCache;
        public Dictionary<AnimationClip, HashSet<uint>> AnimationClipTransformBindingsCache;
        public List<AssetClassItem> AssetClassItems;
        public Dictionary<AssetHandleKey, AssetItem> LazyAssetItemsByHandleId;
        public HashSet<AssetHandleKey> ExportableAssetHandleIds;
        public HashSet<ClassIDType> ExportableAssetTypes;
    }

    private static BuildAssetStructuresResult ToLegacyBuildResult(ProjectAssetStructuresBuildResult r) => new()
    {
        ProductName = r.ProductName,
        ExportableAssets = r.ExportableAssets,
        NewExportableAssets = r.NewExportableAssets,
        SceneTreeNodes = r.SceneTreeNodes,
        ObjectToAssetItemCache = r.ObjectToAssetItemCache,
        MeshToMaterialsCache = r.MeshToMaterialsCache,
        MeshAssociatedRenderersCache = r.MeshAssociatedRenderersCache,
        MeshSourceTypesCache = r.MeshSourceTypesCache,
        MaterialMainTextureCache = r.MaterialMainTextureCache,
        MaterialPreviewMaterialCache = r.MaterialPreviewMaterialCache,
        MaterialTextureSlotsCache = r.MaterialTextureSlotsCache,
        SemanticRelations = r.SemanticRelations,
        AnimationClipAvatarCache = r.AnimationClipAvatarCache,
        AvatarMeshCache = r.AvatarMeshCache,
        MeshAvatarCache = r.MeshAvatarCache,
        AnimationClipTransformBindingsCache = r.AnimationClipTransformBindingsCache,
        AssetClassItems = r.AssetClassItems,
        LazyAssetItemsByHandleId = r.LazyAssetItemsByHandleId,
        ExportableAssetHandleIds = r.ExportableAssetHandleIds,
        ExportableAssetTypes = r.ExportableAssetTypes
    };

    // Consolidated shims from former MainWindow.Loading.{Eager,SemanticGraph,SemanticResolution,Materials,Animation,ModelGroups}.cs
    private static bool IsLazyExportableType(ClassIDType type) => ProjectLoadingService.IsLazyExportableType(type);
    private static void LinkAssetItemsToSceneNodesBackground(List<SerializedFile> assetsFileList, Dictionary<GameObject, GameObjectNode> treeNodeDictionary, Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic) => ProjectLoadingService.LinkAssetItemsToSceneNodesBackground(assetsFileList, treeNodeDictionary, objectAssetItemDic);
    internal static string? ResolveFbxContainerFast(string? container) => ProjectLoadingService.ResolveFbxContainerFast(container);
    internal static int GetSemanticGraphMaxDegreeOfParallelism(int? processorCountOverride = null, string? environmentValueOverride = null) => SemanticGraphService.GetSemanticGraphMaxDegreeOfParallelism(processorCountOverride, environmentValueOverride);
    internal static ParallelOptions CreateSemanticGraphParallelOptions(int maxDegreeOfParallelism = 0) => SemanticGraphService.CreateSemanticGraphParallelOptions(maxDegreeOfParallelism);
    internal static void BuildSemanticRelationsForFilesBackground(IReadOnlyList<SerializedFile> assetsFileList, SemanticAssetRelations targetRelations) => SemanticGraphService.BuildSemanticRelationsForFilesBackground(assetsFileList, targetRelations);
    internal static void BuildSemanticRelationsForFilesBackground(IReadOnlyList<SerializedFile> assetsFileList, SemanticAssetRelations targetRelations, int maxDegreeOfParallelism) => SemanticGraphService.BuildSemanticRelationsForFilesBackground(assetsFileList, targetRelations, maxDegreeOfParallelism);
    private static void BuildAssetReferenceIndexesBackground(List<SerializedFile> assetsFileList, List<AssetItem> localExportableAssets, out Dictionary<AssetStudio.Object, AssetItem> objectToAssetItemCacheOut, out Dictionary<Mesh, List<Material?>> meshToMaterialsCacheOut, out Dictionary<Mesh, List<string>> meshAssociatedRenderersCacheOut, out Dictionary<Mesh, HashSet<string>> meshSourceTypesCacheOut, out Dictionary<Material, Texture2D?> materialMainTextureCacheOut, out Dictionary<Material, Material?> materialPreviewMaterialCacheOut, out Dictionary<Material, Dictionary<string, Texture2D?>> materialTextureSlotsCacheOut, out SemanticAssetRelations semanticRelationsOut) => SemanticGraphService.BuildAssetReferenceIndexesBackground(assetsFileList, localExportableAssets, out objectToAssetItemCacheOut, out meshToMaterialsCacheOut, out meshAssociatedRenderersCacheOut, out meshSourceTypesCacheOut, out materialMainTextureCacheOut, out materialPreviewMaterialCacheOut, out materialTextureSlotsCacheOut, out semanticRelationsOut);
    private static Transform? ResolveTransformForGameObjectBackground(SerializedFile sourceFile, GameObject gameObject) => SemanticGraphService.ResolveTransformForGameObjectBackground(sourceFile, gameObject);
    private static Transform? ResolveTransformBackground(SerializedFile sourceFile, PPtr<Transform> pptr) => SemanticGraphService.ResolveTransformBackground(sourceFile, pptr);
    private static GameObject? ResolveGameObjectBackground(SerializedFile sourceFile, PPtr<GameObject> pptr) => SemanticGraphService.ResolveGameObjectBackground(sourceFile, pptr);
    private static string GetSemanticAssetId(AssetStudio.Object? asset) => SemanticGraphService.GetSemanticAssetId(asset);
    private static string GetSemanticAssetIdFromPPtr<T>(SerializedFile sourceFile, PPtr<T> pptr, ClassIDType expectedType) where T : AssetStudio.Object => SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, pptr, expectedType);
    private static Material? ResolveMaterialForPreviewUncachedBackground(Material material) => SemanticGraphService.ResolveMaterialForPreviewUncachedBackground(material);
    private static Texture2D? ResolveTexturePPtrBackground(Material material, PPtr<Texture> textureRef) => SemanticGraphService.ResolveTexturePPtrBackground(material, textureRef);
    private static int ScoreMaterialsStatic(List<Material?> mats) => SemanticGraphService.ScoreMaterialsStatic(mats);
    internal const int MaxClipBoneHashProbes = SemanticGraphService.MaxClipBoneHashProbes;
    internal const int MaxRigBoneHashProbes = SemanticGraphService.MaxRigBoneHashProbes;
    internal static uint[] SelectDeterministicBoneHashProbes(IReadOnlyCollection<uint> boneHashes, int maxProbes = MaxClipBoneHashProbes) => SemanticGraphService.SelectDeterministicBoneHashProbes(boneHashes, maxProbes);
    internal static uint ComputeUnityBonePathHash(string? path) => SemanticGraphService.ComputeUnityBonePathHash(path);
    private static void BuildAnimationPreviewIndexesBackground(List<SerializedFile> assetsFileList, out Dictionary<AnimationClip, Avatar?> animationClipAvatarCacheOut, out Dictionary<Avatar, Mesh?> avatarMeshCacheOut, out Dictionary<Mesh, Avatar?> meshAvatarCacheOut, out Dictionary<AnimationClip, HashSet<uint>> animationClipTransformBindingsCacheOut) => SemanticGraphService.BuildAnimationPreviewIndexesBackground(assetsFileList, out animationClipAvatarCacheOut, out avatarMeshCacheOut, out meshAvatarCacheOut, out animationClipTransformBindingsCacheOut);
    internal static HashSet<uint> GetTransformBindingPathsBackground(AnimationClip clip) => SemanticGraphService.GetTransformBindingPathsBackground(clip);
    private static bool IsStrongAnimationAvatarMatch(int bindingCount, int overlap) => SemanticGraphService.IsStrongAnimationAvatarMatch(bindingCount, overlap);
    private static bool IsStrongMeshAvatarMatch(int boneCount, int overlap) => SemanticGraphService.IsStrongMeshAvatarMatch(boneCount, overlap);
    private static bool IsSameOrDescendantGameObject(SerializedFile sourceFile, GameObject child, GameObject ancestor) => SemanticGraphService.IsSameOrDescendantGameObject(sourceFile, child, ancestor);
    private static float[]? BuildLocalToGroupRootMatrix(SerializedFile sourceFile, GameObject? gameObject, string rootGameObjectId) => SemanticGraphService.BuildLocalToGroupRootMatrix(sourceFile, gameObject, rootGameObjectId);
}

internal static class FbxSceneNodeIndex
{
    internal const int ParallelContainerThreshold = ProjectLoadingService.ParallelFbxContainerThreshold;
    internal static Dictionary<string, GameObjectNode> BuildNameIndex(IReadOnlyList<GameObjectNode> roots) => ProjectLoadingService.BuildFbxSceneNameIndex(roots);
    internal static Dictionary<string, GameObjectNode> BuildSubtreeIndex(GameObjectNode root) => ProjectLoadingService.BuildFbxSceneSubtreeIndex(root);
    internal static Dictionary<string, GameObjectNode> ResolveFbxNodes(IReadOnlyList<GameObjectNode?> itemTreeNodes, IReadOnlyList<string?> fbxContainers, IReadOnlyList<GameObjectNode> roots) => ProjectLoadingService.ResolveFbxNodes(itemTreeNodes, fbxContainers, roots);
}
