using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Avalonia.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly SceneGlbExportService _sceneGlbExportService = new();
    private readonly UnityProjectExporterService _unityProjectExporterService = new();
    private SceneExportOptions _lastSceneExportOptions = new();
    private readonly ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry> _sceneDependencyDiskPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sceneDependencyDiskPathCacheResetLock = new();
    private string _sceneDependencyDiskPathCacheRoot = string.Empty;
    private SceneExportCoordinator? _sceneExportCoordinator;

    internal sealed class SceneExportResolverContext : AssetStudio.SceneExportResolverContext
    {
    }

    internal sealed class SceneCandidateBinding : AssetStudio.Avalonia.Services.Export.SceneCandidateBinding
    {
    }

    private SceneExportCoordinator GetSceneExportCoordinator()
    {
        var existing = Volatile.Read(ref _sceneExportCoordinator);
        if (existing != null)
        {
            return existing;
        }

        var created = CreateSceneExportCoordinator();
        return Interlocked.CompareExchange(ref _sceneExportCoordinator, created, null) ?? created;
    }

    private SceneExportCoordinator CreateSceneExportCoordinator()
    {
        return new SceneExportCoordinator(new SceneExportHostCallbacks
        {
            GetAssetsManager = () => assetsManager,
            GetSceneGlbExportService = () => _sceneGlbExportService ?? new SceneGlbExportService(),
            GetUnityProjectExporterService = () => _unityProjectExporterService ?? new UnityProjectExporterService(),
            GetExportOptions = () => exportOptions ?? new ExportOptionsState(),
            GetLastSceneExportOptions = () => _lastSceneExportOptions ?? new SceneExportOptions(),
            SetLastSceneExportOptions = options => _lastSceneExportOptions = options,
            GetSqliteCache = () => _sqliteCache,
            GetCurrentScanResult = () => currentScanResult,
            GetCurrentCacheFolderPath = () => appSettings != null ? GetCurrentCacheFolderPath() : assetsManager.ProjectRoot,
            GetAssemblyLoader = () => assemblyLoader,
            GetCSharpProjectExporter = () => _csharpProjectExporter,
            GetCustomScriptsDirectory = () => _customScriptsDirectory,
            ResolveEffectiveScriptProjectRoot = ResolveEffectiveScriptProjectRoot,
            DiscoverCurrentScriptSources = () => DiscoverCurrentScriptSources(out _),
            GetDialogService = () => ViewModel.DialogService,
            GetExportState = () => ExportState,
            GetSceneHierarchy = () => ViewModel?.SceneHierarchy,
            GetSceneTreeNodes = () => sceneTreeNodes,
            GetScene3DPreview = () => ViewModel?.Scene3DPreview,
            IsClosingOrClosed = () => IsWindowClosingOrClosed,
            GetSuggestedExportStartDirectory = GetSuggestedExportStartDirectory,
            SaveExportFolder = SaveExportFolder,
            UpdateStatus = StatusStripUpdate,
            ReportProgress = ReportSceneExportProgress,
            SetLoadingProgress = percent =>
            {
                if (ViewModel != null)
                {
                    ViewModel.LoadingProgress = percent;
                }
            },
            OpenFolder = OpenFolder,
            FixFileName = FixFileName,
            GetSelectedSceneTreeNode = () => SceneTreeView?.SelectedItem as GameObjectNode,
            GetCheckedParentNodes = () => GetSelectedParentNodes(),
            ResolveSelectedSceneHierarchyNodes = () => ResolveSelectedSceneHierarchyNodes(),
            IsAssetListTabActive = () => LeftTabControl?.SelectedIndex == 1,
            GetSelectedAssetItem = GetSelectedAssetItemForPrefabExport,
            EnsureLazyAssetsLoadedForExport = EnsureLazyAssetsLoadedForExport,
            ResolvePPtr = ResolvePPtr,
            GetLazySourcePathMap = () => lazySourcePathBySerializedFile,
            RememberLazySourcePathForSerializedFile = RememberLazySourcePathForSerializedFile,
            ResolveLazyHandleSourcePath = ResolveLazyHandleSourcePath,
            FindSourceFileByNameInProjectRoot = FindSourceFileByNameInProjectRoot,
            TryResolveExistingPath = TryResolveExistingPath,
            RemovePendingFileFromProgressiveQueue = RemovePendingFileFromProgressiveQueue,
            IsIndexingInProgress = () => isBuildingAssetStructures || isBuildingLazyConnections,
            GetLoadedFilesSnapshot = GetLoadedFilesSnapshot,
            IsSameLazySource = IsSameLazySource,
            EnsureLocalHierarchyObjectsLoadedForFile = sf => EnsureLocalHierarchyObjectsLoadedForFile(sf),
            ResolveSemanticRelationHandleForPreview = ResolveSemanticRelationHandleForPreview,
            ResolveTextureForModelConverter = ResolveTextureForModelConverter,
            PushCompositeAlbedoBakerScope = token => PushCompositeAlbedoBakerScope(token),
            ResolvePPtrObjectForUiOrParticles = ResolvePPtrObjectForUiOrParticles,
            ReadMonoBehaviourFieldsSync = ReadMonoBehaviourFieldsSync,
            ReadNativeObjectFieldsWithFallback = ReadNativeObjectFieldsWithFallback,
            ResolveExportMaterialsForPart = (mesh, renderer, visitedMats, visitedTex) =>
                ResolveExportMaterialsForPart(mesh, renderer, visitedMats, visitedTex),
            GetPreviewObjectKey = GetPreviewObjectKey,
            TryLoadResolvedMeshMaterialsForPreview = (mesh, rendererId) =>
                TryLoadResolvedMeshMaterialsForPreview(mesh, rendererId),
            ResolvePreviewCandidateAsset = ResolvePreviewCandidateAsset,
            EnsureMaterialTexturesLoadedForExport = (materials, visitedMats, visitedTex) =>
                EnsureMaterialTexturesLoadedForExport(materials, visitedMats, visitedTex),
            SetCachedMaterialMainTexture = SetCachedMaterialMainTexture,
            PruneMaterialMainTextureCacheForFiles = PruneMaterialMainTextureCacheForFiles,
            DiskPathCacheBacking = _sceneDependencyDiskPathCache
                ?? new ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry>(StringComparer.OrdinalIgnoreCase),
            DiskPathCacheResetLock = _sceneDependencyDiskPathCacheResetLock ?? new object(),
            GetDiskPathCacheRoot = () => Volatile.Read(ref _sceneDependencyDiskPathCacheRoot) ?? string.Empty,
            SetDiskPathCacheRoot = root => Volatile.Write(ref _sceneDependencyDiskPathCacheRoot, root)
        });
    }

    internal static void ValidateExportableSnapshotItem(Scene3DRenderItem? item, string context) =>
        ExportPreparationService.EnsureExportableRenderItem(item, context);

    internal static void ValidateExportableUniqueMesh(Scene3DUniqueMesh? uniqueMesh, string context) =>
        ExportPreparationService.EnsureExportableUniqueMesh(uniqueMesh, context);

    private SceneExportMemoryCleanupScope BeginSceneExportMemoryScope() =>
        GetSceneExportCoordinator().BeginSceneExportMemoryScope();

    private Task ExportSceneGlbCommandHandlerAsync() =>
        ExportSceneGlbCommandHandlerAsync(preselectedSceneNode: null);

    internal Task ExportSceneGlbCommandHandlerAsync(GameObjectNode? preselectedSceneNode) =>
        GetSceneExportCoordinator().ExportSceneGlbAsync(preselectedSceneNode);

    internal Task ExportSceneToUnityProjectCommandHandlerAsync() =>
        ExportSceneToUnityProjectCommandHandlerAsync(preselectedSceneNode: null);

    internal Task ExportSceneToUnityProjectCommandHandlerAsync(GameObjectNode? preselectedSceneNode) =>
        GetSceneExportCoordinator().ExportSceneToUnityProjectCoreAsync(packageOnlyMode: false, preselectedSceneNode: preselectedSceneNode);

    internal Task ExportSceneToUnityPackageCommandHandlerAsync() =>
        ExportSceneToUnityPackageCommandHandlerAsync(preselectedSceneNode: null);

    internal Task ExportSceneToUnityPackageCommandHandlerAsync(GameObjectNode? preselectedSceneNode) =>
        GetSceneExportCoordinator().ExportSceneToUnityProjectCoreAsync(packageOnlyMode: true, preselectedSceneNode: preselectedSceneNode);

    internal Task ExportSelectedPrefabToUnityProjectCommandHandlerAsync(bool buildUnityPackage = false) =>
        GetSceneExportCoordinator().ExportSelectedPrefabToUnityProjectAsync(buildUnityPackage);

    private Task ExportSelectedSubtreeGlbCommandHandlerAsync() =>
        ExportSelectedSubtreeGlbCommandHandlerAsync(preResolvedRoots: null, explicitTargetNode: null);

    private Task ExportSelectedSubtreeGlbCommandHandlerAsync(
        List<GameObject>? preResolvedRoots,
        GameObjectNode? explicitTargetNode) =>
        GetSceneExportCoordinator().ExportSelectedSubtreeGlbAsync(preResolvedRoots, explicitTargetNode);

    private Task CompleteUnityProjectExportUiAsync(
        UnityProjectExportResult? result,
        string? exportFolder,
        string label = "Unity Project") =>
        GetSceneExportCoordinator().CompleteUnityProjectExportUiAsync(result, exportFolder, label);

    internal static bool SceneRootHasUnhydratedCachedNodes(GameObjectNode? rootNode) =>
        SceneExportCandidateService.SceneRootHasUnhydratedCachedNodes(rootNode);

    internal static bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node) =>
        SceneExportCandidateService.NodeSubtreeHasUnhydratedCachedNodes(node);

    internal List<GameObject> HydrateSceneNodeForExport(
        GameObjectNode? targetNode,
        CancellationToken cancellationToken = default) =>
        GetSceneExportCoordinator().HydrateSceneNodeForExport(targetNode, cancellationToken);

    internal SceneDependencyClosureResult? PrepareDependenciesAndMaterializeForGameObjects(
        IReadOnlyList<GameObject> rootGameObjects,
        HashSet<ClassIDType> requiredObjectTypes,
        CancellationToken cancellationToken,
        Action<int, string>? reportProgress = null,
        string? displayLabel = null) =>
        GetSceneExportCoordinator().PrepareDependenciesAndMaterializeForGameObjects(
            rootGameObjects,
            requiredObjectTypes,
            cancellationToken,
            reportProgress,
            displayLabel);

    internal PreparedSceneExportData PrepareSelectedScenesForExport(
        List<SceneCandidateBinding> selectedBindings,
        string displaySceneName,
        SceneExportOptions sceneExportOptions,
        HashSet<ClassIDType> requiredObjectTypes,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        bool includeInactiveRoots,
        CancellationToken ctsToken,
        bool includeColliders = false) =>
        GetSceneExportCoordinator().PrepareSelectedScenesForExport(
            selectedBindings,
            displaySceneName,
            sceneExportOptions,
            requiredObjectTypes,
            cacheFolder,
            cacheSignature,
            projectRoot,
            includeInactiveRoots,
            ctsToken,
            includeColliders);

    internal (List<SceneExportCandidate> Candidates, Dictionary<string, SceneCandidateBinding> Bindings) GatherAvailableSceneExportCandidates(
        GameObjectNode? preselectedSceneNode = null)
    {
        var (candidates, rawBindings) = GetSceneExportCoordinator().GatherAvailableSceneExportCandidates(preselectedSceneNode);
        var bindings = new Dictionary<string, SceneCandidateBinding>(rawBindings.Count, StringComparer.Ordinal);
        foreach (var kvp in rawBindings)
        {
            bindings[kvp.Key] = new SceneCandidateBinding
            {
                Candidate = kvp.Value.Candidate,
                LoadedSceneRootNode = kvp.Value.LoadedSceneRootNode,
                LoadedSerializedFile = kvp.Value.LoadedSerializedFile,
                CompanionStageFiles = kvp.Value.CompanionStageFiles
            };
        }
        return (candidates, bindings);
    }

    private string? ResolveSceneDependencyDiskPath(string serializedFileName) =>
        GetSceneExportCoordinator().ResolveSceneDependencyDiskPath(serializedFileName);

    internal SceneDependencyClosureResult ResolveAndMaterializeSceneDependenciesDemandDriven(
        IReadOnlyList<SerializedFile> seedFiles,
        HashSet<SerializedFile>? companionFiles,
        HashSet<ClassIDType> requiredObjectTypes,
        bool includeColliders,
        bool includeAnimations,
        bool includeScriptSpawns,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        int maxAdditionalFiles,
        Action<int, string>? reportProgress,
        string? displayLabel,
        CancellationToken cancellationToken) =>
        GetSceneExportCoordinator().ResolveAndMaterializeSceneDependenciesDemandDriven(
            seedFiles,
            companionFiles,
            requiredObjectTypes,
            includeColliders,
            includeAnimations,
            includeScriptSpawns,
            cacheFolder,
            cacheSignature,
            projectRoot,
            maxAdditionalFiles,
            reportProgress,
            displayLabel,
            cancellationToken);

    private Mesh? ResolveSceneMeshForRenderer(Renderer renderer, SceneExportResolverContext context) =>
        GetSceneExportCoordinator().ResolveSceneMeshForRenderer(renderer, context);

    private Material? ResolveSceneMaterialForSubmesh(
        Renderer renderer,
        Mesh mesh,
        int slotIndex,
        SceneExportResolverContext context) =>
        GetSceneExportCoordinator().ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, context);

    private void ReportSceneExportProgress(int percent, string status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed)
            {
                return;
            }
            ViewModel.LoadingProgress = Math.Clamp(percent, 0, 100);
            StatusStripUpdate(status);
        }, DispatcherPriority.Background);
    }

    private AssetItem? GetSelectedAssetItemForPrefabExport()
    {
        var candidateItem = assetContextItem ?? AssetListDataGrid?.SelectedItem as AssetItem;
        if (candidateItem != null)
        {
            return candidateItem;
        }

        var selected = GetSelectedAssets();
        return selected.Count > 0 ? selected[0] : null;
    }

    private string? GetSuggestedExportStartDirectory()
    {
        var exportFolderPath = appSettings?.ExportFolderPath;
        return !string.IsNullOrWhiteSpace(exportFolderPath) && Directory.Exists(exportFolderPath)
            ? exportFolderPath
            : null;
    }

    private void SetCachedMaterialMainTexture(Material material, Texture2D? texture) =>
        SetCachedMaterialMainTexture(material, texture, Scene3DRepresentationKind.FullQuality);

    internal void SetCachedMaterialMainTexture(
        Material material,
        Texture2D? texture,
        Scene3DRepresentationKind representationKind)
    {
        Scene3DRepresentationGuard.EnsureExportable(representationKind, nameof(SetCachedMaterialMainTexture));
        if (previewCacheLock == null)
        {
            return;
        }

        lock (previewCacheLock)
        {
            materialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
            materialMainTextureCache[material] = texture;
        }
    }

    private void PruneMaterialMainTextureCacheForFiles(IReadOnlyCollection<SerializedFile> unloadedFiles)
    {
        if (unloadedFiles == null || unloadedFiles.Count == 0 || previewCacheLock == null)
        {
            return;
        }

        var unloadedSet = new HashSet<SerializedFile>(unloadedFiles, ReferenceEqualityComparer.Instance);
        lock (previewCacheLock)
        {
            if (materialMainTextureCache == null || materialMainTextureCache.Count == 0)
            {
                return;
            }

            List<Material>? keysToRemove = null;
            foreach (var kv in materialMainTextureCache)
            {
                if ((kv.Key?.assetsFile != null && unloadedSet.Contains(kv.Key.assetsFile))
                    || (kv.Value?.assetsFile != null && unloadedSet.Contains(kv.Value.assetsFile)))
                {
                    (keysToRemove ??= new List<Material>()).Add(kv.Key!);
                }
            }

            if (keysToRemove != null)
            {
                for (var i = 0; i < keysToRemove.Count; i++)
                {
                    materialMainTextureCache.Remove(keysToRemove[i]);
                }
            }
        }
    }
}
