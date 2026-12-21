using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.Services.Export;

internal sealed class SceneExportCoordinator
{
    private readonly SceneExportHostCallbacks _host;
    private readonly SceneDependencyDiskPathCache _diskPathCache;
    private readonly SceneDependencyClosureResolver _closureResolver = new();
    private readonly SceneExportCandidateService _candidateService;
    private ProjectScanResult? _cachedDependencyScan;
    private string? _cachedDependencyFolderSignature;

    public SceneExportCoordinator(SceneExportHostCallbacks host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _diskPathCache = new SceneDependencyDiskPathCache(new SceneDependencyDiskPathResolverOptions
        {
            GetAssetsManager = host.GetAssetsManager,
            TryGetLazySourcePath = key =>
            {
                var map = host.GetLazySourcePathMap();
                return map != null && map.TryGetValue(key, out var mapped) ? mapped : null;
            },
            GetLazyMapCount = () => host.GetLazySourcePathMap()?.Count ?? 0,
            RememberLazySourcePath = (sfName, path) => host.RememberLazySourcePathForSerializedFile(sfName, path),
            ResolveLazyHandleSourcePath = host.ResolveLazyHandleSourcePath,
            GetDependencyIndex = () => host.GetSqliteCache(),
            GetCacheFolderPath = host.GetCurrentCacheFolderPath,
            GetCacheSignature = GetCachedDependencyFolderSignature,
            GetScanFileCount = () => host.GetCurrentScanResult()?.Files.Count ?? -1,
            IsIndexingInProgress = host.IsIndexingInProgress,
            FindSourceFileByNameInProjectRoot = leaf => host.FindSourceFileByNameInProjectRoot(leaf),
            TryResolveExistingPath = host.TryResolveExistingPath,
            OnCacheReset = () =>
            {
                _cachedDependencyScan = null;
                _cachedDependencyFolderSignature = null;
            },
            BackingCache = host.DiskPathCacheBacking,
            ResetLock = host.DiskPathCacheResetLock,
            GetCachedRoot = host.GetDiskPathCacheRoot,
            SetCachedRoot = host.SetDiskPathCacheRoot
        });
        _candidateService = new SceneExportCandidateService(host, ResolveSceneDependencyDiskPath);
    }

    public SceneExportMemoryCleanupScope BeginSceneExportMemoryScope() =>
        new(
            _host.GetAssetsManager(),
            () => SceneExportMemoryCleanupScope.CollectFilesPinnedBySceneHierarchy(
                _host.GetSceneHierarchy()?.Nodes,
                _host.GetSceneTreeNodes()),
            _host.PruneMaterialMainTextureCacheForFiles);

    public string? ResolveSceneDependencyDiskPath(string serializedFileName) =>
        _diskPathCache.Resolve(serializedFileName);

    public (List<SceneExportCandidate> Candidates, Dictionary<string, SceneCandidateBinding> Bindings) GatherAvailableSceneExportCandidates(
        GameObjectNode? preselectedSceneNode = null) =>
        _candidateService.GatherAvailableSceneExportCandidates(preselectedSceneNode);

    public List<GameObject> HydrateSceneNodeForExport(
        GameObjectNode? targetNode,
        CancellationToken cancellationToken = default) =>
        _candidateService.HydrateSceneNodeForExport(targetNode, cancellationToken);

    public SceneDependencyClosureResult ResolveAndMaterializeSceneDependenciesDemandDriven(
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
        CancellationToken cancellationToken)
    {
        return _closureResolver.ResolveAndMaterializeDemandDriven(
            new SceneDependencyClosureRequest
            {
                AssetsManager = _host.GetAssetsManager(),
                SeedFiles = seedFiles,
                CompanionFiles = companionFiles,
                RequiredObjectTypes = requiredObjectTypes,
                IncludeColliders = includeColliders,
                IncludeAnimations = includeAnimations,
                IncludeScriptSpawns = includeScriptSpawns,
                DependencyIndex = _host.GetSqliteCache(),
                CacheFolder = cacheFolder,
                CacheSignature = cacheSignature,
                ProjectRoot = projectRoot,
                MaxAdditionalFiles = maxAdditionalFiles,
                ResolveSourcePathByFileName = ResolveSceneDependencyDiskPath,
                BeforeLoadFile = _host.RemovePendingFileFromProgressiveQueue,
                TryResolveExistingPath = _host.TryResolveExistingPath,
                ReportProgress = reportProgress,
                DisplayLabel = displayLabel
            },
            cancellationToken);
    }

    public SceneDependencyClosureResult? PrepareDependenciesAndMaterializeForGameObjects(
        IReadOnlyList<GameObject> rootGameObjects,
        HashSet<ClassIDType> requiredObjectTypes,
        CancellationToken cancellationToken,
        Action<int, string>? reportProgress = null,
        string? displayLabel = null)
    {
        if (rootGameObjects == null || rootGameObjects.Count == 0)
        {
            return null;
        }

        var seedFiles = new List<SerializedFile>();
        var seenSeedFiles = new HashSet<SerializedFile>();
        for (var i = 0; i < rootGameObjects.Count; i++)
        {
            var sf = rootGameObjects[i]?.assetsFile;
            if (sf != null && seenSeedFiles.Add(sf))
            {
                seedFiles.Add(sf);
            }
        }

        if (seedFiles.Count == 0)
        {
            return null;
        }

        var assetsManager = _host.GetAssetsManager();
        var cacheFolder = _host.GetCurrentCacheFolderPath();
        var scanResult = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        var cacheSignature = scanResult != null && sqliteCache != null && !string.IsNullOrWhiteSpace(cacheFolder)
            ? sqliteCache.GetFolderSignature(scanResult)
            : null;
        var projectRoot = !string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
            ? assetsManager.ProjectRoot
            : cacheFolder;

        var includeAnimations = requiredObjectTypes.Contains(ClassIDType.AnimationClip)
            || requiredObjectTypes.Contains(ClassIDType.AnimatorController);
        var includeScriptSpawns = requiredObjectTypes.Contains(ClassIDType.MonoBehaviour);
        var includeColliders = requiredObjectTypes.Contains(ClassIDType.Texture2D);

        var closure = ResolveAndMaterializeSceneDependenciesDemandDriven(
            seedFiles: seedFiles,
            companionFiles: null,
            requiredObjectTypes: requiredObjectTypes,
            includeColliders: includeColliders,
            includeAnimations: includeAnimations,
            includeScriptSpawns: includeScriptSpawns,
            cacheFolder: cacheFolder,
            cacheSignature: cacheSignature,
            projectRoot: projectRoot,
            maxAdditionalFiles: _host.GetLastSceneExportOptions().MaxExternalFilesToLoad,
            reportProgress: reportProgress,
            displayLabel: displayLabel,
            cancellationToken: cancellationToken);

        for (var i = 0; i < rootGameObjects.Count; i++)
        {
            var go = rootGameObjects[i];
            if (go != null)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            }
        }

        return closure;
    }

    public PreparedSceneExportData PrepareSelectedScenesForExport(
        IReadOnlyList<SceneCandidateBinding> selectedBindings,
        string displaySceneName,
        SceneExportOptions sceneExportOptions,
        HashSet<ClassIDType> requiredObjectTypes,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        bool includeInactiveRoots,
        CancellationToken ctsToken,
        bool includeColliders = false)
    {
        var assetsManager = _host.GetAssetsManager();
        var rootGameObjects = new List<GameObject>();
        var seenRoots = new HashSet<GameObject>();
        var seedSerializedFiles = new List<SerializedFile>();
        var seenSeedFiles = new HashSet<SerializedFile>();
        var hydratedSeedFiles = new HashSet<SerializedFile>();

        LoadSelectedSceneSeeds(
            assetsManager,
            selectedBindings,
            rootGameObjects,
            seenRoots,
            seedSerializedFiles,
            seenSeedFiles,
            hydratedSeedFiles,
            ctsToken);

        var companionGroups = LoadCompanionStageGroups(
            assetsManager,
            selectedBindings,
            out var companionSerializedFilesSet,
            ctsToken);

        var closureSeeds = companionSerializedFilesSet.Count > 0
            ? seedSerializedFiles.Concat(companionSerializedFilesSet).Distinct().ToList()
            : seedSerializedFiles;

        SceneDependencyClosureResult? dependencyClosure = null;
        if (closureSeeds.Count > 0)
        {
            var includeAnimations = requiredObjectTypes.Contains(ClassIDType.AnimationClip)
                || requiredObjectTypes.Contains(ClassIDType.AnimatorController);
            var includeScriptSpawns = sceneExportOptions.ResolveStaticScriptSpawns
                || requiredObjectTypes.Contains(ClassIDType.MonoBehaviour);

            dependencyClosure = ResolveAndMaterializeSceneDependenciesDemandDriven(
                seedFiles: closureSeeds,
                companionFiles: companionSerializedFilesSet,
                requiredObjectTypes: requiredObjectTypes,
                includeColliders: includeColliders,
                includeAnimations: includeAnimations,
                includeScriptSpawns: includeScriptSpawns,
                cacheFolder: cacheFolder,
                cacheSignature: cacheSignature,
                projectRoot: projectRoot,
                maxAdditionalFiles: sceneExportOptions.MaxExternalFilesToLoad,
                reportProgress: _host.ReportProgress,
                displayLabel: displaySceneName,
                cancellationToken: ctsToken);
        }

        var usedInactiveFallback = CollectLazySceneRootsWithSiblingFallback(
            selectedBindings,
            seedSerializedFiles,
            hydratedSeedFiles,
            seenSeedFiles,
            requiredObjectTypes,
            includeInactiveRoots,
            rootGameObjects,
            seenRoots,
            ctsToken);

        List<SceneScriptSpawnAttachment>? companionAttachments = null;
        if (companionGroups.Count > 0 && rootGameObjects.Count > 0)
        {
            companionAttachments = SceneGlbExportService.ResolveCompanionStagePresetAttachments(
                rootGameObjects,
                companionGroups,
                _host.GetAssemblyLoader(),
                ctsToken,
                preferredStagePresetName: sceneExportOptions.PreferredStagePresetName);
        }

        return new PreparedSceneExportData
        {
            RootGameObjects = rootGameObjects,
            ClosureSeeds = closureSeeds,
            DependencyClosure = dependencyClosure,
            CompanionAttachments = companionAttachments,
            UsedInactiveFallback = usedInactiveFallback
        };
    }

    public async Task ExportSceneGlbAsync(GameObjectNode? preselectedSceneNode = null)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var dialogSelection = await PromptForSceneSelectionAsync(
            preselectedSceneNode,
            emptyTitle: "Export Scene to .glb",
            dialogTitle: "Export Unity Scene to .glb (Instanced)");
        if (dialogSelection == null)
        {
            return;
        }

        var (selectedBindings, sceneExportOptions) = dialogSelection.Value;
        var primaryCandidate = selectedBindings[0].Candidate;
        var suggestedBaseName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name}_Combined";
        var suggestedFileName = _host.FixFileName(string.IsNullOrWhiteSpace(suggestedBaseName) ? "Scene" : suggestedBaseName) + ".glb";

        var saveFile = await PickSaveSceneGlbDialogAsync("Export Scene to .glb (Instanced)", suggestedFileName);
        if (string.IsNullOrWhiteSpace(saveFile))
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(saveFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            _host.SaveExportFolder(exportFolder);
        }

        var displaySceneName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name} (+{selectedBindings.Count - 1} additive)";
        var outputSceneName = !string.IsNullOrWhiteSpace(primaryCandidate.Name) && selectedBindings.Count == 1
            ? primaryCandidate.Name
            : Path.GetFileNameWithoutExtension(saveFile);

        var ctsToken = _host.GetExportState().BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            exportFolder,
            $"Preparing scene '{displaySceneName}'...");
        _host.UpdateStatus($"Exporting scene '{displaySceneName}' to {Path.GetFileName(saveFile)}...");

        SceneGlbExportResult? result = null;
        try
        {
            var exportOpts = _host.GetExportOptions();
            var includeAnimations = exportOpts.ExportAnimations;
            ResolveCacheContext(out var cacheFolder, out var cacheSignature, out var projectRoot);

            await Task.Run(() =>
            {
                result = ExecuteSceneGlbExportWorker(
                    selectedBindings,
                    primaryCandidate,
                    displaySceneName,
                    outputSceneName,
                    saveFile,
                    sceneExportOptions,
                    exportOpts,
                    includeAnimations,
                    cacheFolder,
                    cacheSignature,
                    projectRoot,
                    ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new SceneGlbExportResult
            {
                Success = false,
                OutputPath = saveFile,
                SceneName = outputSceneName,
                ErrorMessage = "Scene export cancelled."
            };
        }

        await CompleteSceneGlbExportUiAsync(result, exportFolder);
    }

    public async Task ExportSceneToUnityProjectCoreAsync(bool packageOnlyMode, GameObjectNode? preselectedSceneNode = null)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var actionTitle = packageOnlyMode ? "Export Scene to .unitypackage" : "Export Scene to Unity Project";
        var dialogTitle = packageOnlyMode ? "Export Unity Scene to .unitypackage" : "Export Unity Scene to Unity Project";
        var dialogSelection = await PromptForSceneSelectionAsync(preselectedSceneNode, actionTitle, dialogTitle);
        if (dialogSelection == null)
        {
            return;
        }

        var (selectedBindings, sceneExportOptions) = dialogSelection.Value;
        var primaryCandidate = selectedBindings[0].Candidate;
        var suggestedBaseName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name}_Combined";
        var outputSceneName = string.IsNullOrWhiteSpace(suggestedBaseName) ? "Scene" : suggestedBaseName;
        var safeSceneName = UnityProjectExporterService.SanitizeFileName(outputSceneName, "Scene");

        var dest = await PickUnityProjectDestinationAsync(
            packageOnlyMode,
            safeSceneName,
            packageDialogTitle: "Export Unity Scene to .unitypackage",
            folderDialogTitle: "Select Output Folder for Unity Project",
            folderSuffix: "_UnityProject",
            stagingPrefix: "AssetStudio_UnityPkg_",
            packageConfirmMessage: $"Would you also like to pack the exported Unity project into a ready-to-import '{safeSceneName}.unitypackage' archive alongside the project folder?");
        if (dest == null)
        {
            return;
        }

        var discoveredScripts = _host.DiscoverCurrentScriptSources();
        var includeScripts = await PromptIncludeScriptsAsync(
            discoveredScripts,
            "Script sources were detected for this project.\n\n" +
            "Would you also like to export the game's C# scripts into Assets/Scripts/ with matching deterministic .cs.meta GUIDs so MonoBehaviour components link automatically in Unity?");

        var displaySceneName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name} (+{selectedBindings.Count - 1} additive)";

        var ctsToken = _host.GetExportState().BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            dest.FolderToOpenAfterExport,
            $"Preparing {(packageOnlyMode ? ".unitypackage" : "Unity project")} export for '{displaySceneName}'...");
        _host.UpdateStatus($"Exporting scene '{displaySceneName}' to {(packageOnlyMode ? Path.GetFileName(dest.UnityPackageOutputPath) : Path.GetFileName(dest.ProjectOutputDir))}...");

        UnityProjectExportResult? result = null;
        try
        {
            ResolveCacheContext(out var cacheFolder, out var cacheSignature, out var projectRoot);
            await Task.Run(() =>
            {
                result = ExecuteSceneUnityProjectExportWorker(
                    selectedBindings,
                    primaryCandidate,
                    displaySceneName,
                    outputSceneName,
                    packageOnlyMode,
                    dest,
                    sceneExportOptions,
                    includeScripts,
                    discoveredScripts,
                    cacheFolder,
                    cacheSignature,
                    projectRoot,
                    ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = dest.ProjectOutputDir,
                SceneName = outputSceneName,
                ErrorMessage = packageOnlyMode ? "Unity package export cancelled." : "Unity project export cancelled."
            };
        }
        finally
        {
            TryCleanupStagingDirectory(dest.StagingDirToCleanup);
        }

        await CompleteUnityProjectExportUiAsync(result, dest.FolderToOpenAfterExport, packageOnlyMode ? "Unity Package" : "Unity Project");
    }

    public async Task ExportSelectedPrefabToUnityProjectAsync(bool buildUnityPackage = false)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var actionTitle = buildUnityPackage ? "Export Prefab to .unitypackage" : "Export Prefab to Unity Project";
        var prefabRoot = TryResolveSelectedPrefabRootGameObject(out var selectionError);
        if (prefabRoot == null)
        {
            await _host.GetDialogService().ShowMessageAsync(
                actionTitle,
                selectionError ?? "Select a GameObject or Prefab in the Scene Hierarchy or Asset List first.");
            return;
        }

        var prefabName = !string.IsNullOrWhiteSpace(prefabRoot.m_Name)
            ? prefabRoot.m_Name
            : $"Prefab_{prefabRoot.m_PathID}";
        var safePrefabName = UnityProjectExporterService.SanitizeFileName(prefabName, "Prefab");

        var dest = await PickUnityProjectDestinationAsync(
            buildUnityPackage,
            safePrefabName,
            packageDialogTitle: $"Export Prefab '{prefabName}' to .unitypackage",
            folderDialogTitle: $"Select Output Folder for Prefab '{prefabName}'",
            folderSuffix: "_UnityPrefab",
            stagingPrefix: "AssetStudio_PrefabPkg_",
            packageConfirmMessage: $"Would you also like to pack '{safePrefabName}.prefab' and its dependencies into '{safePrefabName}.unitypackage'?");
        if (dest == null)
        {
            return;
        }

        var discoveredScripts = _host.DiscoverCurrentScriptSources();
        var includeScripts = await PromptIncludeScriptsAsync(
            discoveredScripts,
            "Script sources were detected for this project.\n\n" +
            "Would you also like to export the game's C# scripts into Assets/Scripts/ with matching deterministic .cs.meta GUIDs so MonoBehaviour components on this prefab link automatically in Unity?");

        var ctsToken = _host.GetExportState().BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            dest.FolderToOpenAfterExport,
            $"Preparing prefab export for '{prefabName}'...");
        _host.UpdateStatus($"Exporting prefab '{prefabName}'...");

        UnityProjectExportResult? result = null;
        try
        {
            ResolveCacheContext(out var cacheFolder, out var cacheSignature, out var projectRoot);
            await Task.Run(() =>
            {
                result = ExecutePrefabUnityProjectExportWorker(
                    prefabRoot,
                    prefabName,
                    safePrefabName,
                    buildUnityPackage,
                    dest,
                    includeScripts,
                    discoveredScripts,
                    cacheFolder,
                    cacheSignature,
                    projectRoot,
                    ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = dest.ProjectOutputDir,
                SceneName = safePrefabName,
                ErrorMessage = "Unity prefab export cancelled."
            };
        }
        finally
        {
            TryCleanupStagingDirectory(dest.StagingDirToCleanup);
        }

        await CompleteUnityProjectExportUiAsync(result, dest.FolderToOpenAfterExport, buildUnityPackage ? "Unity Prefab Package" : "Unity Prefab");
    }

    public async Task ExportSelectedSubtreeGlbAsync(
        List<GameObject>? preResolvedRoots = null,
        GameObjectNode? explicitTargetNode = null)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var targetNode = explicitTargetNode;
        if (targetNode == null)
        {
            var resolved = _host.ResolveSelectedSceneHierarchyNodes();
            if (resolved.Count > 0)
            {
                targetNode = resolved[0];
            }
        }

        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null)
        {
            _host.UpdateStatus("Select a GameObject or Scene node in Scene Hierarchy first.");
            return;
        }

        var roots = preResolvedRoots is { Count: > 0 }
            ? preResolvedRoots
            : SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
        if (preResolvedRoots is not { Count: > 0 } && (roots.Count == 0 || SceneExportCandidateService.NodeSubtreeHasUnhydratedCachedNodes(targetNode)))
        {
            var nodeToHydrate = targetNode;
            roots = await Task.Run(() => HydrateSceneNodeForExport(nodeToHydrate));
            if (_host.IsClosingOrClosed())
            {
                return;
            }
        }

        if (roots.Count == 0)
        {
            _host.UpdateStatus("Selected node contains no GameObjects to export.");
            return;
        }

        var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
        var lazyScene = targetNode.GameObject == null && roots.Count > 1 && preResolvedRoots == null
            ? sceneRoot.LazyScene
            : (targetNode.GameObject == null && targetNode.IsLazySceneRoot ? sceneRoot.LazyScene : null);
        var sceneName = roots.Count > 1 && preResolvedRoots != null
            ? (string.IsNullOrWhiteSpace(targetNode.Name) ? "SelectedObjects" : $"{targetNode.Name}_and_{roots.Count - 1}_more")
            : (string.IsNullOrWhiteSpace(targetNode.Name) ? "Subtree" : targetNode.Name);
        await RunSceneGlbExportAsync(sceneName, roots, lazyScene);
    }

    public async Task CompleteUnityProjectExportUiAsync(
        UnityProjectExportResult? result,
        string? exportFolder,
        string label = "Unity Project")
    {
        _host.SetLoadingProgress(100);
        if (result != null && result.Status == ExportOutcomeStatus.Cancelled)
        {
            var cancelMsg = result.ErrorMessage ?? $"{label} export cancelled.";
            _host.GetExportState().Complete(0, statusText: cancelMsg, wasCancelled: true);
            _host.UpdateStatus(cancelMsg);
            return;
        }

        if (result != null && result.Success)
        {
            var isPartial = result.Status == ExportOutcomeStatus.Partial || result.IsPartial;
            var title = isPartial ? $"{label} Export Complete (Partial)" : $"{label} Export Complete";
            _host.GetExportState().Complete(1, statusText: result.SummaryMessage, errorLogPath: result.ManifestPath);
            _host.UpdateStatus(result.SummaryMessage);

            if (_host.GetExportOptions().OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                _host.OpenFolder(exportFolder);
            }
            else
            {
                await _host.GetDialogService().ShowMessageAsync(title, result.SummaryMessage);
            }
        }
        else
        {
            var errorMsg = result?.ErrorMessage ?? $"{label} export failed.";
            _host.GetExportState().Fail(errorMsg, null);
            _host.UpdateStatus($"{label} export failed: {errorMsg}");
            await _host.GetDialogService().ShowErrorAsync($"{label} Export Failed", errorMsg);
        }
    }

    public Mesh? ResolveSceneMeshForRenderer(Renderer renderer, SceneExportResolverContext context)
    {
        if (renderer == null)
        {
            return null;
        }

        PPtr<Mesh>? meshPtr = null;
        AssetStudio.Object? meshOwner = null;
        if (renderer is SkinnedMeshRenderer smr)
        {
            meshPtr = smr.m_Mesh;
            meshOwner = smr;
        }
        else
        {
            GameObject? go = null;
            if (renderer.m_GameObject != null && !renderer.m_GameObject.IsNull)
            {
                renderer.m_GameObject.TryGet(out go);
            }

            if (go != null)
            {
                if (go.m_MeshFilter == null)
                {
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
                }

                if (go.m_MeshFilter != null)
                {
                    meshPtr = go.m_MeshFilter.m_Mesh;
                    meshOwner = go.m_MeshFilter;
                }
            }
        }

        if (meshPtr == null || meshPtr.IsNull || meshOwner == null)
        {
            return null;
        }

        var cacheKey = $"{meshOwner.assetsFile?.fileName ?? string.Empty}|{meshPtr.m_FileID}|{meshPtr.m_PathID}";
        if (context.MeshCache.TryGetValue(cacheKey, out var cachedMesh))
        {
            return cachedMesh;
        }

        Mesh? resolved = null;
        if (!meshPtr.TryGet(out resolved) && _host.GetAssetsManager().LazyLoading)
        {
            var meshHandle = FindMeshHandleForPPtr(meshOwner, meshPtr);
            if (meshHandle != null)
            {
                resolved = _host.ResolveSemanticRelationHandleForPreview(meshHandle) as Mesh;
            }
        }

        context.MeshCache[cacheKey] = resolved;
        return resolved;
    }

    public Material? ResolveSceneMaterialForSubmesh(
        Renderer renderer,
        Mesh mesh,
        int slotIndex,
        SceneExportResolverContext context)
    {
        if (renderer == null || mesh == null || slotIndex < 0)
        {
            return null;
        }

        if (!context.RendererMaterialsCache.TryGetValue(renderer, out var resolvedMaterials))
        {
            resolvedMaterials = ResolveSceneMaterialsForRenderer(renderer, mesh, context);
            context.RendererMaterialsCache[renderer] = resolvedMaterials;
        }

        var material = SceneGlbExportService.SelectMaterialForSlot(resolvedMaterials, slotIndex);
        if (material == null && renderer.m_StaticBatchInfo?.subMeshCount > 0)
        {
            material = SceneGlbExportService.SelectMaterialForSlot(resolvedMaterials, slotIndex + renderer.m_StaticBatchInfo.firstSubMesh);
        }
        if (material == null && resolvedMaterials.Count > 0 && slotIndex >= resolvedMaterials.Count)
        {
            material = resolvedMaterials[resolvedMaterials.Count - 1];
        }

        return material;
    }

    public ModelConverter BuildMergedObjectsSceneModelConverter(
        string rootName,
        IReadOnlyList<GameObject> gameObjects,
        CancellationToken cancellationToken = default,
        SceneExportResolverContext? resolverContext = null)
    {
        var lastOptions = _host.GetLastSceneExportOptions();
        var exportOpts = _host.GetExportOptions();
        var previewVm = _host.GetScene3DPreview();
        var hasActiveRoot = gameObjects.Any(static go => go != null && go.m_IsActive);
        var scenePreviewShowsInactive = previewVm?.IsSceneModeActive == true && previewVm.ShowInactiveObjects;
        var effectiveIncludeInactive = lastOptions.IncludeInactive || scenePreviewShowsInactive || !hasActiveRoot;
        resolverContext ??= new SceneExportResolverContext();

        var sceneOptions = new SceneConversionOptions
        {
            LodExportMode = lastOptions.LodMode,
            IncludeCamerasAndLights = lastOptions.ExportCamerasAndLights,
            SkipDisabledCamerasAndLights = true,
            IncludeNodeProvenanceExtras = true,
            HideAuxiliaryAndShadowOnlyRenderers = lastOptions.HideAuxiliaryAndShadowOnlyRenderers,
            EnableTempSpillStorage = true
        };

        var sceneName = gameObjects.Count == 1 && !string.IsNullOrWhiteSpace(gameObjects[0].m_Name)
            ? gameObjects[0].m_Name
            : (string.IsNullOrWhiteSpace(rootName) ? "MergedModel" : rootName);

        return ModelConverter.CreateForScene(
            sceneName: sceneName,
            rootGameObjects: gameObjects,
            imageFormat: exportOpts.ConvertTextureFormat,
            includeInactive: effectiveIncludeInactive,
            includeAnimations: exportOpts.ExportAnimations,
            textureResolver: _host.ResolveTextureForModelConverter,
            cancellationToken: cancellationToken,
            meshResolver: renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
            materialResolver: (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
            skipDisabledRenderers: true,
            sceneOptions: sceneOptions);
    }

    public ModelConverter BuildSplitObjectModelConverter(
        GameObject gameObject,
        AnimationClip[]? clips,
        SceneExportResolverContext resolverContext,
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
                    return ResolveSceneMeshForRenderer(r, resolverContext);
                }
            }
            return ResolveSceneMeshForRenderer(r, resolverContext);
        }

        Material? ResolveMaterial(Renderer r, Mesh m, int slot)
        {
            if (resolverLock != null)
            {
                lock (resolverLock)
                {
                    return ResolveSceneMaterialForSubmesh(r, m, slot, resolverContext);
                }
            }
            return ResolveSceneMaterialForSubmesh(r, m, slot, resolverContext);
        }

        Texture2D? ResolveTexture(Material mat, string prop, PPtr<Texture>? texRef)
        {
            if (resolverLock != null)
            {
                lock (resolverLock)
                {
                    return _host.ResolveTextureForModelConverter(mat, prop, texRef);
                }
            }
            return _host.ResolveTextureForModelConverter(mat, prop, texRef);
        }

        var imageFormat = _host.GetExportOptions().ConvertTextureFormat;
        return clips == null
            ? new ModelConverter(gameObject, imageFormat, textureResolver: ResolveTexture, meshResolver: ResolveMesh, materialResolver: ResolveMaterial)
            : new ModelConverter(gameObject, imageFormat, clips, textureResolver: ResolveTexture, meshResolver: ResolveMesh, materialResolver: ResolveMaterial);
    }

    public static HashSet<ClassIDType> BuildRequiredUnitySceneObjectTypes(
        bool includeAnimations,
        bool includeCamerasAndLights,
        bool resolveStaticScriptSpawns,
        bool includeUnityProjectExtras)
    {
        var required = SceneGlbExportService.GetRequiredSceneObjectTypes(
            includeAnimations: includeAnimations,
            exportCamerasAndLights: includeCamerasAndLights,
            resolveStaticScriptSpawns: resolveStaticScriptSpawns);

        if (includeUnityProjectExtras)
        {
            required.Add(ClassIDType.Texture2D);
            required.Add(ClassIDType.Sprite);
            required.Add(ClassIDType.Font);
            required.Add(ClassIDType.RectTransform);
            required.Add(ClassIDType.Canvas);
            required.Add(ClassIDType.CanvasGroup);
            required.Add(ClassIDType.CanvasRenderer);
            required.Add(ClassIDType.ParticleSystem);
            required.Add(ClassIDType.ParticleSystemRenderer);
            required.Add(ClassIDType.MonoBehaviour);
            required.Add(ClassIDType.MonoScript);
            required.Add(ClassIDType.BoxCollider);
            required.Add(ClassIDType.SphereCollider);
            required.Add(ClassIDType.CapsuleCollider);
            required.Add(ClassIDType.MeshCollider);
            required.Add(ClassIDType.TerrainCollider);
        }

        return required;
    }

    private SceneGlbExportResult ExecuteSceneGlbExportWorker(
        List<SceneCandidateBinding> selectedBindings,
        SceneExportCandidate primaryCandidate,
        string displaySceneName,
        string outputSceneName,
        string saveFile,
        SceneExportOptions sceneExportOptions,
        ExportOptionsState exportOpts,
        bool includeAnimations,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        CancellationToken ctsToken)
    {
        var assetsManager = _host.GetAssetsManager();
        using var exportMemoryScope = BeginSceneExportMemoryScope();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(_host.ResolveTextureForModelConverter);
        using var compositeBakerScope = _host.PushCompositeAlbedoBakerScope(ctsToken);

        ctsToken.ThrowIfCancellationRequested();
        _host.ReportProgress(4, $"Loading {selectedBindings.Count} selected scene(s)...");

        var requiredObjectTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
            includeAnimations: includeAnimations,
            exportCamerasAndLights: sceneExportOptions.ExportCamerasAndLights,
            resolveStaticScriptSpawns: sceneExportOptions.ResolveStaticScriptSpawns);

        var prepared = PrepareSelectedScenesForExport(
            selectedBindings,
            displaySceneName,
            sceneExportOptions,
            requiredObjectTypes,
            cacheFolder,
            cacheSignature,
            projectRoot,
            includeInactiveRoots: sceneExportOptions.IncludeInactive,
            ctsToken,
            includeColliders: false);

        if (prepared.RootGameObjects.Count == 0)
        {
            return new SceneGlbExportResult
            {
                Success = false,
                OutputPath = saveFile,
                SceneName = outputSceneName,
                ErrorMessage = $"No GameObject hierarchy was found inside '{displaySceneName}'."
            };
        }

        SceneScriptSpawnAnalysisOptions? scriptSpawnOptions = null;
        if (sceneExportOptions.ResolveStaticScriptSpawns)
        {
            scriptSpawnOptions = BuildSceneScriptSpawnAnalysisOptions(
                sceneExportOptions,
                prepared.DependencyClosure?.AddressablesCatalogs,
                projectRoot,
                requiredObjectTypes,
                ctsToken);
        }

        var effectiveIncludeInactive = sceneExportOptions.IncludeInactive
            || prepared.UsedInactiveFallback
            || !prepared.RootGameObjects.Any(static go => go != null && go.m_IsActive);

        var resolverContext = new SceneExportResolverContext();
        var options = new SceneGlbExportOptions
        {
            OutputPath = saveFile,
            SceneName = outputSceneName,
            ScenePath = primaryCandidate.ScenePath,
            BuildIndex = primaryCandidate.BuildIndex,
            AdditionalSceneNames = selectedBindings.Skip(1).Select(static b => b.Candidate.Name).ToList(),
            IncludeInactive = effectiveIncludeInactive,
            SkipDisabledRenderers = true,
            LodMode = sceneExportOptions.LodMode,
            ExportCamerasAndLights = sceneExportOptions.ExportCamerasAndLights,
            HideAuxiliaryAndShadowOnlyRenderers = sceneExportOptions.HideAuxiliaryAndShadowOnlyRenderers,
            PreferredStagePresetName = sceneExportOptions.PreferredStagePresetName,
            ResolveStaticScriptSpawns = sceneExportOptions.ResolveStaticScriptSpawns,
            WriteManifest = sceneExportOptions.WriteManifest,
            MaxScriptSpawnInstances = sceneExportOptions.MaxScriptSpawnInstances,
            IncludeAnimations = includeAnimations,
            ExportSkins = exportOpts.ExportSkins,
            ExportBlendShape = exportOpts.ExportBlendShape,
            EnableInstancing = true,
            ScaleFactor = (float)exportOpts.ScaleFactor,
            ImageFormat = exportOpts.ConvertTextureFormat,
            Binary = !saveFile.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase),
            ResolvedDependencies = prepared.DependencyClosure?.ResolvedDependencies,
            MissingDependencies = prepared.DependencyClosure?.MissingDependencies,
            SceneSerializedFiles = prepared.ClosureSeeds,
            ScriptSpawnAnalysisOptions = scriptSpawnOptions,
            PreResolvedScriptSpawnAttachments = prepared.CompanionAttachments,
            OnConversionCompleted = () =>
            {
                resolverContext.Clear();
                exportMemoryScope.ReleaseExportOnlyDependencyFiles(prepared.ClosureSeeds);
            }
        };

        return _host.GetSceneGlbExportService().ExportScene(
            prepared.RootGameObjects,
            options,
            textureResolver: _host.ResolveTextureForModelConverter,
            progressCallback: (pct, _, status) =>
            {
                var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                _host.ReportProgress(mappedPct, status);
            },
            cancellationToken: ctsToken,
            meshResolver: renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
            materialResolver: (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext));
    }

    private UnityProjectExportResult ExecuteSceneUnityProjectExportWorker(
        List<SceneCandidateBinding> selectedBindings,
        SceneExportCandidate primaryCandidate,
        string displaySceneName,
        string outputSceneName,
        bool packageOnlyMode,
        UnityProjectDestination dest,
        SceneExportOptions sceneExportOptions,
        bool includeScriptsInUnityProject,
        DiscoveredScriptSources discoveredScripts,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        CancellationToken ctsToken)
    {
        var assetsManager = _host.GetAssetsManager();
        using var exportMemoryScope = BeginSceneExportMemoryScope();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(_host.ResolveTextureForModelConverter);

        ctsToken.ThrowIfCancellationRequested();
        _host.ReportProgress(4, $"Loading {selectedBindings.Count} selected scene(s)...");

        var requiredObjectTypes = BuildRequiredUnitySceneObjectTypes(
            includeAnimations: _host.GetExportOptions().ExportAnimations,
            includeCamerasAndLights: true,
            resolveStaticScriptSpawns: true,
            includeUnityProjectExtras: true);

        var prepared = PrepareSelectedScenesForExport(
            selectedBindings,
            displaySceneName,
            sceneExportOptions,
            requiredObjectTypes,
            cacheFolder,
            cacheSignature,
            projectRoot,
            includeInactiveRoots: sceneExportOptions.IncludeInactive,
            ctsToken,
            includeColliders: true);

        if (prepared.RootGameObjects.Count == 0)
        {
            return new UnityProjectExportResult
            {
                Success = false,
                OutputDirectory = dest.ProjectOutputDir,
                SceneName = outputSceneName,
                ErrorMessage = $"No GameObject hierarchy was found inside '{displaySceneName}'."
            };
        }

        var mergedSpawnAttachments = new List<SceneScriptSpawnAttachment>();
        if (prepared.CompanionAttachments is { Count: > 0 })
        {
            mergedSpawnAttachments.AddRange(prepared.CompanionAttachments);
        }

        if (sceneExportOptions.ResolveStaticScriptSpawns)
        {
            _host.ReportProgress(18, $"Analyzing static script spawns for '{displaySceneName}'...");
            var scriptSpawnOptions = BuildSceneScriptSpawnAnalysisOptions(
                sceneExportOptions,
                prepared.DependencyClosure?.AddressablesCatalogs,
                projectRoot,
                requiredObjectTypes,
                ctsToken);
            var spawnAnalysis = new SceneScriptSpawnAnalyzer().AnalyzeScene(prepared.RootGameObjects, scriptSpawnOptions, ctsToken);
            var analyzedAttachments = spawnAnalysis.ToModelConverterAttachments();
            if (analyzedAttachments.Count > 0)
            {
                mergedSpawnAttachments.AddRange(analyzedAttachments);
            }
        }

        var effectiveIncludeInactive = sceneExportOptions.IncludeInactive
            || prepared.UsedInactiveFallback
            || !prepared.RootGameObjects.Any(static go => go != null && go.m_IsActive);

        var includeScriptsCallback = BuildUnityProjectIncludeScriptsCallback(
            includeScriptsInUnityProject,
            discoveredScripts,
            outputSceneName);

        var resolverContext = new SceneExportResolverContext();
        var unityOptions = new UnityProjectExportOptions
        {
            OutputDirectory = dest.ProjectOutputDir,
            SceneName = outputSceneName,
            ScenePath = primaryCandidate.ScenePath,
            IncludeInactive = effectiveIncludeInactive,
            ExportMeshes = true,
            ExportTextures = true,
            ExportMaterials = true,
            ExportMonoBehaviours = true,
            ExportTerrains = true,
            ExportColliders = true,
            ExportColliderAuxiliaryMeshes = true,
            TargetLodLevel = sceneExportOptions.LodMode == SceneLodExportMode.Lod0Only ? 0 : null,
            AlsoBuildUnityPackage = dest.AlsoBuildUnityPackage,
            UnityPackageOutputPath = dest.UnityPackageOutputPath,
            WriteManifest = !packageOnlyMode && sceneExportOptions.WriteManifest,
            IncludeScriptsCallback = includeScriptsCallback,
            MeshResolver = renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
            MaterialResolver = (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
            TextureResolver = _host.ResolveTextureForModelConverter,
            ObjectResolver = _host.ResolvePPtrObjectForUiOrParticles,
            MonoBehaviourFieldProvider = _host.ReadMonoBehaviourFieldsSync,
            NativeObjectFieldProvider = _host.ReadNativeObjectFieldsWithFallback,
            AssemblyLoader = _host.GetAssemblyLoader(),
            AdditionalSceneNames = selectedBindings.Skip(1).Select(static b => b.Candidate.Name).ToList(),
            ResolvedDependencies = prepared.DependencyClosure?.ResolvedDependencies,
            MissingDependencies = prepared.DependencyClosure?.MissingDependencies,
            ScriptSpawnAttachments = mergedSpawnAttachments.Count > 0 ? mergedSpawnAttachments : null,
            MaxScriptSpawnInstances = sceneExportOptions.MaxScriptSpawnInstances
        };

        return _host.GetUnityProjectExporterService().ExportSceneToUnityProject(
            prepared.RootGameObjects,
            unityOptions,
            progressCallback: (pct, _, status) =>
            {
                var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                _host.ReportProgress(mappedPct, status);
            },
            cancellationToken: ctsToken);
    }

    private UnityProjectExportResult ExecutePrefabUnityProjectExportWorker(
        GameObject prefabRoot,
        string prefabName,
        string safePrefabName,
        bool buildUnityPackage,
        UnityProjectDestination dest,
        bool includeScripts,
        DiscoveredScriptSources discoveredScripts,
        string? cacheFolder,
        string? cacheSignature,
        string? projectRoot,
        CancellationToken ctsToken)
    {
        var assetsManager = _host.GetAssetsManager();
        var lastSceneOpts = _host.GetLastSceneExportOptions();
        var exportOpts = _host.GetExportOptions();
        using var exportMemoryScope = BeginSceneExportMemoryScope();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(_host.ResolveTextureForModelConverter);

        ctsToken.ThrowIfCancellationRequested();

        SceneDependencyClosureResult? depClosure = null;
        if (prefabRoot.assetsFile != null)
        {
            _host.ReportProgress(8, $"Resolving dependencies for prefab '{prefabName}'...");
            var requiredObjectTypes = BuildRequiredUnitySceneObjectTypes(
                includeAnimations: exportOpts.ExportAnimations,
                includeCamerasAndLights: true,
                resolveStaticScriptSpawns: true,
                includeUnityProjectExtras: true);

            depClosure = ResolveAndMaterializeSceneDependenciesDemandDriven(
                seedFiles: new[] { prefabRoot.assetsFile },
                companionFiles: null,
                requiredObjectTypes: requiredObjectTypes,
                includeColliders: true,
                includeAnimations: exportOpts.ExportAnimations,
                includeScriptSpawns: true,
                cacheFolder: cacheFolder,
                cacheSignature: cacheSignature,
                projectRoot: projectRoot,
                maxAdditionalFiles: lastSceneOpts.MaxExternalFilesToLoad,
                reportProgress: _host.ReportProgress,
                displayLabel: prefabName,
                cancellationToken: ctsToken);
        }

        SceneGlbExportService.EnsureGameObjectComponentsLinked(prefabRoot);

        var includeScriptsCallback = BuildUnityProjectIncludeScriptsCallback(
            includeScripts,
            discoveredScripts,
            safePrefabName);

        var resolverContext = new SceneExportResolverContext();
        var unityOptions = new UnityProjectExportOptions
        {
            OutputDirectory = dest.ProjectOutputDir,
            SceneName = safePrefabName,
            IncludeInactive = true,
            ExportMeshes = true,
            ExportTextures = true,
            ExportMaterials = true,
            ExportMonoBehaviours = true,
            ExportTerrains = true,
            ExportColliders = true,
            ExportColliderAuxiliaryMeshes = true,
            AlsoBuildUnityPackage = dest.AlsoBuildUnityPackage,
            UnityPackageOutputPath = dest.UnityPackageOutputPath,
            WriteManifest = !buildUnityPackage && lastSceneOpts.WriteManifest,
            IncludeScriptsCallback = includeScriptsCallback,
            MeshResolver = renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
            MaterialResolver = (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
            TextureResolver = _host.ResolveTextureForModelConverter,
            ObjectResolver = _host.ResolvePPtrObjectForUiOrParticles,
            MonoBehaviourFieldProvider = _host.ReadMonoBehaviourFieldsSync,
            NativeObjectFieldProvider = _host.ReadNativeObjectFieldsWithFallback,
            AssemblyLoader = _host.GetAssemblyLoader(),
            ResolvedDependencies = depClosure?.ResolvedDependencies,
            MissingDependencies = depClosure?.MissingDependencies
        };

        return _host.GetUnityProjectExporterService().ExportPrefabToUnityProject(
            prefabRoot,
            unityOptions,
            progressCallback: (pct, _, status) =>
            {
                var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                _host.ReportProgress(mappedPct, status);
            },
            cancellationToken: ctsToken);
    }

    private async Task RunSceneGlbExportAsync(
        string sceneName,
        List<GameObject> rootGameObjects,
        LazySceneDescriptor? lazyScene = null)
    {
        var suggestedFileName = _host.FixFileName(sceneName) + ".glb";
        var exportFile = await PickSaveSceneGlbDialogAsync($"Export Scene '{sceneName}' to .glb (Instanced)", suggestedFileName);
        if (string.IsNullOrWhiteSpace(exportFile))
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            _host.SaveExportFolder(exportFolder);
        }

        var ctsToken = _host.GetExportState().BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            exportFolder,
            $"Exporting scene '{sceneName}'...");
        _host.UpdateStatus($"Exporting scene '{sceneName}' to {Path.GetFileName(exportFile)}...");

        SceneGlbExportResult? result = null;
        try
        {
            var lastSceneOpts = _host.GetLastSceneExportOptions();
            var previewVm = _host.GetScene3DPreview();
            var hasActiveRoot = rootGameObjects.Any(static go => go != null && go.m_IsActive);
            var scenePreviewShowsInactive = previewVm?.IsSceneModeActive == true && previewVm.ShowInactiveObjects;
            var effectiveIncludeInactive = lastSceneOpts.IncludeInactive || scenePreviewShowsInactive || !hasActiveRoot;

            await Task.Run(() =>
            {
                var assetsManager = _host.GetAssetsManager();
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(_host.ResolveTextureForModelConverter);
                using var compositeBakerScope = _host.PushCompositeAlbedoBakerScope(ctsToken);

                ctsToken.ThrowIfCancellationRequested();
                var seedFiles = rootGameObjects
                    .Select(static go => go?.assetsFile)
                    .Where(static sf => sf != null)
                    .Cast<SerializedFile>()
                    .Distinct()
                    .ToList();

                SceneDependencyClosureResult? dependencyClosure = null;
                if (lazyScene != null)
                {
                    var requiredObjectTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
                        includeAnimations: _host.GetExportOptions().ExportAnimations,
                        exportCamerasAndLights: lastSceneOpts.ExportCamerasAndLights,
                        resolveStaticScriptSpawns: false);

                    dependencyClosure = PrepareDependenciesAndMaterializeForGameObjects(
                        rootGameObjects,
                        requiredObjectTypes,
                        ctsToken,
                        _host.ReportProgress,
                        sceneName);
                }
                else
                {
                    for (var i = 0; i < seedFiles.Count; i++)
                    {
                        _host.EnsureLocalHierarchyObjectsLoadedForFile(seedFiles[i]);
                    }
                    for (var i = 0; i < rootGameObjects.Count; i++)
                    {
                        if (rootGameObjects[i] != null)
                        {
                            SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGameObjects[i]);
                        }
                    }
                }

                var resolverContext = new SceneExportResolverContext();
                var options = BuildSceneGlbExportOptions(
                    exportFile,
                    sceneName,
                    includeInactive: effectiveIncludeInactive,
                    scenePath: lazyScene?.ScenePath,
                    buildIndex: lazyScene?.BuildIndex ?? -1,
                    resolvedDependencies: dependencyClosure?.ResolvedDependencies,
                    missingDependencies: dependencyClosure?.MissingDependencies,
                    sceneSerializedFiles: seedFiles.Count > 0 ? seedFiles : dependencyClosure?.AllLoadedFiles,
                    onConversionCompleted: () =>
                    {
                        resolverContext.Clear();
                        exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
                    });

                result = _host.GetSceneGlbExportService().ExportScene(
                    rootGameObjects,
                    options,
                    textureResolver: _host.ResolveTextureForModelConverter,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                        _host.ReportProgress(mappedPct, status);
                    },
                    cancellationToken: ctsToken,
                    meshResolver: renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
                    materialResolver: (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext));
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new SceneGlbExportResult
            {
                Success = false,
                OutputPath = exportFile,
                SceneName = sceneName,
                ErrorMessage = "Scene export cancelled."
            };
        }

        await CompleteSceneGlbExportUiAsync(result, exportFolder);
    }

    private void LoadSelectedSceneSeeds(
        AssetsManager assetsManager,
        IReadOnlyList<SceneCandidateBinding> selectedBindings,
        List<GameObject> rootGameObjects,
        HashSet<GameObject> seenRoots,
        List<SerializedFile> seedSerializedFiles,
        HashSet<SerializedFile> seenSeedFiles,
        HashSet<SerializedFile> hydratedSeedFiles,
        CancellationToken ctsToken)
    {
        for (var i = 0; i < selectedBindings.Count; i++)
        {
            ctsToken.ThrowIfCancellationRequested();
            var binding = selectedBindings[i];

            if (binding.LoadedSceneRootNode != null && !SceneExportCandidateService.SceneRootHasUnhydratedCachedNodes(binding.LoadedSceneRootNode))
            {
                var nodeRoots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(binding.LoadedSceneRootNode);
                if (nodeRoots.Count > 0)
                {
                    foreach (var go in nodeRoots)
                    {
                        if (go != null && seenRoots.Add(go))
                        {
                            rootGameObjects.Add(go);
                            if (go.assetsFile != null)
                            {
                                hydratedSeedFiles.Add(go.assetsFile);
                                if (seenSeedFiles.Add(go.assetsFile))
                                {
                                    seedSerializedFiles.Add(go.assetsFile);
                                }
                            }
                        }
                    }
                    continue;
                }
            }

            var targetFiles = _candidateService.EnsureSceneCandidateSerializedFilesLoaded(binding, ctsToken);
            if (targetFiles.Count == 0 && binding.LoadedSceneRootNode?.LazyScene != null)
            {
                targetFiles = SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
                    assetsManager,
                    binding.LoadedSceneRootNode.LazyScene,
                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                    beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                    cancellationToken: ctsToken);
            }

            for (var f = 0; f < targetFiles.Count; f++)
            {
                var sf = targetFiles[f];
                if (sf != null && seenSeedFiles.Add(sf))
                {
                    seedSerializedFiles.Add(sf);
                }
            }
        }
    }

    private List<(string StageStem, IReadOnlyList<SerializedFile> CompanionFiles)> LoadCompanionStageGroups(
        AssetsManager assetsManager,
        IReadOnlyList<SceneCandidateBinding> selectedBindings,
        out HashSet<SerializedFile> companionSerializedFilesSet,
        CancellationToken ctsToken)
    {
        var companionGroups = new List<(string StageStem, IReadOnlyList<SerializedFile> CompanionFiles)>();
        companionSerializedFilesSet = new HashSet<SerializedFile>();

        for (var i = 0; i < selectedBindings.Count; i++)
        {
            ctsToken.ThrowIfCancellationRequested();
            var binding = selectedBindings[i];
            var stageStem = ProjectLoadingService.ExtractSceneStageStem(binding.Candidate.Name, binding.Candidate.ScenePath);
            if (stageStem.Length < 6 || binding.CompanionStageFiles == null || binding.CompanionStageFiles.Count == 0)
            {
                continue;
            }

            var groupFiles = new List<SerializedFile>();
            foreach (var (compSfName, compOrigPath) in binding.CompanionStageFiles)
            {
                var compDiskPath = _host.TryResolveExistingPath(compOrigPath) ?? ResolveSceneDependencyDiskPath(compSfName);
                if (!string.IsNullOrWhiteSpace(compDiskPath) && File.Exists(compDiskPath))
                {
                    if (!assetsManager.TryFindSerializedFile(compSfName, null, out var existingComp) || existingComp?.reader == null)
                    {
                        _host.RemovePendingFileFromProgressiveQueue(compDiskPath);
                        if (assetsManager.LazyLoading)
                        {
                            assetsManager.LoadFilesForPreview(compDiskPath, lazyBlockDecompression: true);
                        }
                        else
                        {
                            assetsManager.LoadFilesForPreview(compDiskPath);
                        }

                        if (!string.IsNullOrWhiteSpace(compSfName))
                        {
                            assetsManager.WaitForAssetsFileLoaded(compSfName, 5000);
                        }
                    }
                }

                if (assetsManager.TryFindSerializedFile(compSfName, null, out var loadedComp) && loadedComp?.reader != null)
                {
                    if (!groupFiles.Contains(loadedComp))
                    {
                        groupFiles.Add(loadedComp);
                    }
                    companionSerializedFilesSet.Add(loadedComp);
                }
            }

            if (groupFiles.Count > 0)
            {
                companionGroups.Add((stageStem, groupFiles));
            }
        }

        return companionGroups;
    }

    private bool CollectLazySceneRootsWithSiblingFallback(
        IReadOnlyList<SceneCandidateBinding> selectedBindings,
        List<SerializedFile> seedSerializedFiles,
        HashSet<SerializedFile> hydratedSeedFiles,
        HashSet<SerializedFile> seenSeedFiles,
        HashSet<ClassIDType> requiredObjectTypes,
        bool includeInactiveRoots,
        List<GameObject> rootGameObjects,
        HashSet<GameObject> seenRoots,
        CancellationToken ctsToken)
    {
        var lazySeedFiles = seedSerializedFiles
            .Where(sf => !hydratedSeedFiles.Contains(sf))
            .ToList();

        var usedInactiveFallback = false;
        if (lazySeedFiles.Count == 0)
        {
            return false;
        }

        var collectedLazyRoots = includeInactiveRoots
            ? lazySeedFiles.SelectMany(sf => SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true)).ToList()
            : SceneGlbExportService.CollectRootGameObjectsWithInactiveFallback(lazySeedFiles, out usedInactiveFallback);

        if (collectedLazyRoots.Count == 0)
        {
            var candidatePaths = selectedBindings
                .Select(static b => b.Candidate.OriginalPath)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidatePaths.Count > 0)
            {
                var assetsManager = _host.GetAssetsManager();
                var siblingFiles = _host.GetLoadedFilesSnapshot()
                    .Where(sf => sf?.reader != null
                        && !seenSeedFiles.Contains(sf)
                        && candidatePaths.Any(srcPath => _host.IsSameLazySource(sf.originalPath, srcPath) || _host.IsSameLazySource(sf.fullName, srcPath)))
                    .ToList();
                for (var i = 0; i < siblingFiles.Count; i++)
                {
                    ctsToken.ThrowIfCancellationRequested();
                    SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, siblingFiles[i], requiredObjectTypes, ctsToken);
                }
                if (siblingFiles.Count > 0)
                {
                    collectedLazyRoots = includeInactiveRoots
                        ? siblingFiles.SelectMany(sf => SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true)).ToList()
                        : SceneGlbExportService.CollectRootGameObjectsWithInactiveFallback(siblingFiles, out usedInactiveFallback);
                }
            }
        }

        for (var i = 0; i < collectedLazyRoots.Count; i++)
        {
            var go = collectedLazyRoots[i];
            if (go != null && seenRoots.Add(go))
            {
                rootGameObjects.Add(go);
            }
        }

        return usedInactiveFallback;
    }

    private SceneScriptSpawnAnalysisOptions BuildSceneScriptSpawnAnalysisOptions(
        SceneExportOptions exportOpts,
        IReadOnlyList<ParsedAddressablesCatalog>? catalogs,
        string? projectRoot,
        HashSet<ClassIDType> requiredObjectTypes,
        CancellationToken cancellationToken)
    {
        var managedDirs = DiscoverManagedDirectories(projectRoot);
        var resolver = new ScriptSpawnPrefabResolver(
            _host,
            ResolveSceneDependencyDiskPath,
            catalogs,
            projectRoot,
            requiredObjectTypes,
            cancellationToken);

        return new SceneScriptSpawnAnalysisOptions
        {
            IncludeInactiveGameObjects = exportOpts.IncludeInactive,
            MaxSpawnedInstances = exportOpts.MaxScriptSpawnInstances,
            EnableMonoIlConfidenceBoost = managedDirs.Count > 0,
            AddressablesCatalogs = catalogs,
            ManagedAssemblySearchDirectories = managedDirs,
            AssemblyLoader = _host.GetAssemblyLoader(),
            ExternalGameObjectResolver = resolver.ResolveExternalPrefabGameObject,
            AddressablesPrefabResolver = resolver.ResolveAddressablesPrefab
        };
    }

    private static List<string> DiscoverManagedDirectories(string? projectRoot)
    {
        var managedDirs = new List<string>();
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            return managedDirs;
        }

        try
        {
            var directManaged = Path.Combine(projectRoot, "Managed");
            if (Directory.Exists(directManaged))
            {
                managedDirs.Add(directManaged);
            }

            foreach (var dataDir in Directory.EnumerateDirectories(projectRoot, "*_Data", SearchOption.TopDirectoryOnly))
            {
                var subManaged = Path.Combine(dataDir, "Managed");
                if (Directory.Exists(subManaged))
                {
                    managedDirs.Add(subManaged);
                }
            }

            foreach (var backupManaged in ProjectRuntimeDetector.DiscoverBackupManagedDirectories(projectRoot))
            {
                if (!managedDirs.Contains(backupManaged, StringComparer.OrdinalIgnoreCase))
                {
                    managedDirs.Add(backupManaged);
                }
            }
        }
        catch
        {
        }

        return managedDirs;
    }

    private Func<string, CancellationToken, UnityProjectScriptExportSummary?>? BuildUnityProjectIncludeScriptsCallback(
        bool includeScripts,
        DiscoveredScriptSources discoveredScripts,
        string projectName)
    {
        var exporter = _host.GetCSharpProjectExporter();
        if (!includeScripts || !discoveredScripts.HasAnySource || exporter == null)
        {
            return null;
        }

        var effectiveScriptRoot = _host.ResolveEffectiveScriptProjectRoot();
        var customScriptsDir = _host.GetCustomScriptsDirectory();
        return (scriptsOutputDir, ct) =>
        {
            _host.ReportProgress(88, "Exporting C# scripts into Assets/Scripts with matching GUIDs...");
            var scriptExportResult = exporter.Export(
                new CSharpProjectExportOptions
                {
                    OutputDirectory = scriptsOutputDir,
                    ProjectName = ScriptExportPathSanitizer.SanitizeSegment(projectName, "ExportedScripts"),
                    LayoutMode = CSharpProjectLayoutMode.UnityAssetsScripts,
                    IncludeEngineAndThirdPartyAssemblies = false,
                    GenerateUnityMetaFiles = true,
                    GenerateAsmdefFiles = true,
                    CopyReferenceDlls = false,
                    ManagedDirectories = discoveredScripts.ManagedDirectories,
                    DummyDllDirectories = discoveredScripts.DummyDllDirectories,
                    DumpCsPath = discoveredScripts.DumpCsPath,
                    ScriptJsonPath = discoveredScripts.ScriptJsonPath,
                    GlobalMetadataPath = discoveredScripts.GlobalMetadataPath,
                    GameAssemblyPath = discoveredScripts.GameAssemblyPath,
                    ProjectRoot = effectiveScriptRoot,
                    CustomScriptsDirectory = customScriptsDir
                },
                cancellationToken: ct);

            var warnings = new List<string>();
            if (!scriptExportResult.Success && !string.IsNullOrWhiteSpace(scriptExportResult.ErrorMessage))
            {
                warnings.Add(scriptExportResult.ErrorMessage);
            }
            if (scriptExportResult.FailedTypesCount > 0)
            {
                warnings.Add($"{scriptExportResult.FailedTypesCount:N0} type(s) emitted as comment stubs due to decompiler errors.");
            }

            return new UnityProjectScriptExportSummary
            {
                ExportedScriptFiles = scriptExportResult.TotalTypesExported,
                ExportedAssemblies = scriptExportResult.GameAssembliesCount,
                OutputDirectory = scriptsOutputDir,
                Warnings = warnings
            };
        };
    }

    private GameObject? TryResolveSelectedPrefabRootGameObject(out string? selectionError)
    {
        selectionError = null;
        var assetListTabActive = _host.IsAssetListTabActive();
        var found = assetListTabActive
            ? (TryResolvePrefabFromAssetList() ?? TryResolvePrefabFromSceneHierarchy())
            : (TryResolvePrefabFromSceneHierarchy() ?? TryResolvePrefabFromAssetList());

        if (found == null)
        {
            selectionError = "No GameObject or Prefab is currently selected.\n\nSelect a GameObject node in Scene Hierarchy or a GameObject/Prefab entry in Asset List first.";
        }

        return found;
    }

    private GameObject? TryResolvePrefabFromSceneHierarchy()
    {
        var resolvedNodes = _host.ResolveSelectedSceneHierarchyNodes();
        var targetNode = resolvedNodes.Count > 0 ? resolvedNodes[0] : null;
        if (targetNode == null)
        {
            return null;
        }

        if (targetNode.IsFromPersistentCache)
        {
            SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                _host.GetAssetsManager(),
                targetNode,
                resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue);
        }

        if (targetNode.GameObject != null)
        {
            return targetNode.GameObject;
        }

        var roots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
        if (roots.Count == 0 && SceneExportCandidateService.SceneRootHasUnhydratedCachedNodes(targetNode))
        {
            roots = HydrateSceneNodeForExport(targetNode);
        }

        return roots.FirstOrDefault();
    }

    private GameObject? TryResolvePrefabFromAssetList()
    {
        var candidateItem = _host.GetSelectedAssetItem();
        if (candidateItem == null)
        {
            return null;
        }

        if (candidateItem.TreeNode?.GameObject != null)
        {
            return candidateItem.TreeNode.GameObject;
        }

        if (candidateItem.Asset == null)
        {
            _host.EnsureLazyAssetsLoadedForExport(new List<AssetItem> { candidateItem });
        }

        var resolvedObj = candidateItem.Asset;
        if (resolvedObj == null && candidateItem.Handle != null)
        {
            resolvedObj = _host.ResolveSemanticRelationHandleForPreview(candidateItem.Handle);
        }

        if (resolvedObj is GameObject go)
        {
            return go;
        }

        if (resolvedObj is Component comp
            && comp.m_GameObject != null
            && !comp.m_GameObject.IsNull
            && comp.m_GameObject.TryGet(out var compGo)
            && compGo != null)
        {
            return compGo;
        }

        if (resolvedObj?.assetsFile != null)
        {
            try
            {
                var dict = resolvedObj.ToType();
                if (dict != null && dict.Contains("m_RootGameObject"))
                {
                    var rootObj = _host.ResolvePPtr(dict["m_RootGameObject"], resolvedObj.assetsFile);
                    if (rootObj is GameObject prefabGo)
                    {
                        return prefabGo;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private AssetHandle? FindMeshHandleForPPtr(AssetStudio.Object owner, PPtr<Mesh> meshRef)
    {
        if (owner?.assetsFile == null || meshRef == null || meshRef.IsNull)
        {
            return null;
        }

        var assetsManager = _host.GetAssetsManager();
        if (meshRef.TryGetAssetsFile(out var loadedSourceFile))
        {
            var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(loadedSourceFile, meshRef.m_PathID));
            if (handle != null && handle.PathID == meshRef.m_PathID && handle.Type == ClassIDType.Mesh)
            {
                return handle;
            }
        }

        var candidateFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (meshRef.m_FileID == 0)
        {
            candidateFileNames.Add(owner.assetsFile.fileName);
        }
        else if (meshRef.m_FileID > 0
            && owner.assetsFile.m_Externals != null
            && meshRef.m_FileID - 1 < owner.assetsFile.m_Externals.Count)
        {
            var external = owner.assetsFile.m_Externals[meshRef.m_FileID - 1];
            AddCandidateFileName(candidateFileNames, external.fileName);
            AddCandidateFileName(candidateFileNames, external.pathName);

            if (assetsManager.TryFindSerializedFile(external.fileName, external.pathName, out var sourceFile))
            {
                AddCandidateFileName(candidateFileNames, sourceFile.fileName);
                var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sourceFile, meshRef.m_PathID));
                if (handle != null && handle.PathID == meshRef.m_PathID && handle.Type == ClassIDType.Mesh)
                {
                    return handle;
                }
            }
        }

        foreach (var fileName in candidateFileNames)
        {
            var handle = assetsManager.ProjectIndex
                .GetHandlesForFile(fileName)
                .FirstOrDefault(candidate => candidate != null
                    && candidate.PathID == meshRef.m_PathID
                    && candidate.Type == ClassIDType.Mesh);
            if (handle != null)
            {
                return handle;
            }
        }

        return null;
    }

    private List<Material?> ResolveSceneMaterialsForRenderer(
        Renderer renderer,
        Mesh mesh,
        SceneExportResolverContext context)
    {
        var materials = _host.ResolveExportMaterialsForPart(
            mesh,
            renderer,
            context.VisitedMaterials,
            context.VisitedTextures);

        var assetsManager = _host.GetAssetsManager();
        if (assetsManager.LazyLoading && materials.Any(static m => m == null))
        {
            var effectiveRendererId = _host.GetPreviewObjectKey(renderer);
            var resolvedSlots = _host.TryLoadResolvedMeshMaterialsForPreview(mesh, effectiveRendererId);
            if (resolvedSlots.Count > 0)
            {
                var newlyResolved = new List<Material?>();
                foreach (var slot in resolvedSlots)
                {
                    if (slot.SubMeshIndex < 0)
                    {
                        continue;
                    }

                    while (materials.Count <= slot.SubMeshIndex)
                    {
                        materials.Add(null);
                    }

                    if (materials[slot.SubMeshIndex] != null)
                    {
                        continue;
                    }

                    var resolvedMat = !string.IsNullOrWhiteSpace(slot.MaterialAssetId)
                        ? _host.ResolvePreviewCandidateAsset(slot.MaterialAssetId) as Material
                        : null;
                    if (resolvedMat == null)
                    {
                        continue;
                    }

                    materials[slot.SubMeshIndex] = resolvedMat;
                    newlyResolved.Add(resolvedMat);

                    if (!string.IsNullOrWhiteSpace(slot.MainTextureAssetId))
                    {
                        Texture2D? resolvedTex = context.VisitedTextures.Add($"resolvedTex|{slot.MainTextureAssetId}")
                            ? _host.ResolvePreviewCandidateAsset(slot.MainTextureAssetId) as Texture2D
                            : assetsManager.ProjectIndex?.GetHandle(slot.MainTextureAssetId)?.RealObject as Texture2D;

                        if (resolvedTex != null)
                        {
                            _host.SetCachedMaterialMainTexture(resolvedMat, resolvedTex);
                        }
                    }
                }

                if (newlyResolved.Count > 0)
                {
                    _host.EnsureMaterialTexturesLoadedForExport(newlyResolved, context.VisitedMaterials, context.VisitedTextures);
                }
            }
        }

        return materials;
    }

    private SceneGlbExportOptions BuildSceneGlbExportOptions(
        string outputPath,
        string sceneName,
        bool includeInactive = false,
        string? scenePath = null,
        int buildIndex = -1,
        IReadOnlyList<string>? resolvedDependencies = null,
        IReadOnlyList<string>? missingDependencies = null,
        IReadOnlyList<SerializedFile>? sceneSerializedFiles = null,
        Action? onConversionCompleted = null)
    {
        var lastSceneOpts = _host.GetLastSceneExportOptions();
        var exportOpts = _host.GetExportOptions();
        var binary = !outputPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase);
        return new SceneGlbExportOptions
        {
            OutputPath = outputPath,
            SceneName = sceneName,
            ScenePath = scenePath ?? string.Empty,
            BuildIndex = buildIndex,
            IncludeInactive = includeInactive,
            SkipDisabledRenderers = true,
            LodMode = lastSceneOpts.LodMode,
            ExportCamerasAndLights = lastSceneOpts.ExportCamerasAndLights,
            HideAuxiliaryAndShadowOnlyRenderers = lastSceneOpts.HideAuxiliaryAndShadowOnlyRenderers,
            PreferredStagePresetName = lastSceneOpts.PreferredStagePresetName,
            ResolveStaticScriptSpawns = false,
            WriteManifest = lastSceneOpts.WriteManifest,
            IncludeAnimations = exportOpts.ExportAnimations,
            ExportSkins = exportOpts.ExportSkins,
            ExportBlendShape = exportOpts.ExportBlendShape,
            EnableInstancing = true,
            ScaleFactor = (float)exportOpts.ScaleFactor,
            ImageFormat = exportOpts.ConvertTextureFormat,
            Binary = binary,
            ResolvedDependencies = resolvedDependencies,
            MissingDependencies = missingDependencies,
            SceneSerializedFiles = sceneSerializedFiles,
            OnConversionCompleted = onConversionCompleted
        };
    }

    private async Task<(List<SceneCandidateBinding> SelectedBindings, SceneExportOptions Options)?> PromptForSceneSelectionAsync(
        GameObjectNode? preselectedSceneNode,
        string emptyTitle,
        string dialogTitle)
    {
        var (candidates, bindingMap) = GatherAvailableSceneExportCandidates(preselectedSceneNode);
        if (candidates.Count == 0)
        {
            await _host.GetDialogService().ShowMessageAsync(
                emptyTitle,
                "No loaded Scene Hierarchy, BuildSettings scene, .unity scene bundle, streamed scene bundle, or Addressables SceneProvider entry was detected.\n\n" +
                "Load a Unity game folder or scene file (such as level0 or a scene bundle) first.");
            return null;
        }

        var dialogRequest = new SceneExportDialogRequest(
            scenes: candidates,
            initialOptions: _host.GetLastSceneExportOptions(),
            dialogTitle: dialogTitle);

        var dialogResult = await _host.GetDialogService().ShowSceneExportDialogAsync(dialogRequest);
        if (dialogResult == null || dialogResult.SelectedScenes.Count == 0)
        {
            return null;
        }

        _host.SetLastSceneExportOptions(dialogResult.Options);

        var selectedBindings = new List<SceneCandidateBinding>(dialogResult.SelectedScenes.Count);
        foreach (var selectedCandidate in dialogResult.SelectedScenes)
        {
            selectedBindings.Add(bindingMap.TryGetValue(selectedCandidate.Id, out var binding)
                ? binding
                : new SceneCandidateBinding { Candidate = selectedCandidate });
        }

        return (selectedBindings, dialogResult.Options);
    }

    private async Task<UnityProjectDestination?> PickUnityProjectDestinationAsync(
        bool packageOnlyMode,
        string safeBaseName,
        string packageDialogTitle,
        string folderDialogTitle,
        string folderSuffix,
        string stagingPrefix,
        string packageConfirmMessage)
    {
        if (packageOnlyMode)
        {
            var savePackagePath = await PickSaveUnityPackageDialogAsync(packageDialogTitle, safeBaseName + ".unitypackage");
            if (string.IsNullOrWhiteSpace(savePackagePath))
            {
                return null;
            }

            var folderToOpen = Path.GetDirectoryName(savePackagePath);
            if (!string.IsNullOrEmpty(folderToOpen))
            {
                _host.SaveExportFolder(folderToOpen);
            }

            var stagingDir = Path.Combine(Path.GetTempPath(), $"{stagingPrefix}{Guid.NewGuid():N}");
            return new UnityProjectDestination(
                ProjectOutputDir: stagingDir,
                UnityPackageOutputPath: savePackagePath,
                FolderToOpenAfterExport: folderToOpen,
                AlsoBuildUnityPackage: true,
                StagingDirToCleanup: stagingDir);
        }

        var selectedFolder = await _host.GetDialogService().PickOpenFolderAsync(new FolderPickerRequest(
            title: folderDialogTitle,
            suggestedStartDirectory: _host.GetSuggestedExportStartDirectory()));
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            return null;
        }

        _host.SaveExportFolder(selectedFolder);
        var projectOutputDir = Path.Combine(selectedFolder, safeBaseName + folderSuffix);
        var alsoBuildUnityPackage = await _host.GetDialogService().ConfirmAsync(
            "Also Pack .unitypackage Archive",
            packageConfirmMessage);
        var unityPackagePath = alsoBuildUnityPackage
            ? Path.Combine(selectedFolder, safeBaseName + ".unitypackage")
            : null;

        return new UnityProjectDestination(
            ProjectOutputDir: projectOutputDir,
            UnityPackageOutputPath: unityPackagePath,
            FolderToOpenAfterExport: projectOutputDir,
            AlsoBuildUnityPackage: alsoBuildUnityPackage,
            StagingDirToCleanup: null);
    }

    private async Task<bool> PromptIncludeScriptsAsync(DiscoveredScriptSources discoveredScripts, string message)
    {
        if (!discoveredScripts.HasAnySource)
        {
            return false;
        }

        return await _host.GetDialogService().ConfirmAsync("Include C# Scripts", message);
    }

    private async Task CompleteSceneGlbExportUiAsync(SceneGlbExportResult? result, string? exportFolder)
    {
        _host.SetLoadingProgress(100);
        if (result != null && result.Success)
        {
            _host.GetExportState().Complete(1, statusText: result.SummaryMessage, errorLogPath: null);
            _host.UpdateStatus(result.SummaryMessage);

            if (_host.GetExportOptions().OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                _host.OpenFolder(exportFolder);
            }
            else
            {
                await _host.GetDialogService().ShowMessageAsync("Scene Export Complete", result.SummaryMessage);
            }
        }
        else
        {
            var errorMsg = result?.ErrorMessage ?? "Scene export failed.";
            _host.GetExportState().Fail(errorMsg, null);
            _host.UpdateStatus($"Scene export failed: {errorMsg}");
            await _host.GetDialogService().ShowErrorAsync("Scene Export Failed", errorMsg);
        }
    }

    private Task<string?> PickSaveSceneGlbDialogAsync(string title, string suggestedFileName)
    {
        var filters = new[]
        {
            new FileTypeFilterSpec("glTF Binary Scene (*.glb)", "*.glb"),
            new FileTypeFilterSpec("glTF Separate Scene (*.gltf)", "*.gltf")
        };

        return _host.GetDialogService().PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "glb",
            suggestedStartDirectory: _host.GetSuggestedExportStartDirectory(),
            fileTypeFilters: filters));
    }

    private Task<string?> PickSaveUnityPackageDialogAsync(string title, string suggestedFileName)
    {
        var filters = new[]
        {
            new FileTypeFilterSpec("Unity Package (*.unitypackage)", "*.unitypackage")
        };

        return _host.GetDialogService().PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "unitypackage",
            suggestedStartDirectory: _host.GetSuggestedExportStartDirectory(),
            fileTypeFilters: filters));
    }

    private void ResolveCacheContext(out string? cacheFolder, out string? cacheSignature, out string? projectRoot)
    {
        var assetsManager = _host.GetAssetsManager();
        cacheFolder = _host.GetCurrentCacheFolderPath();
        var scanResult = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        cacheSignature = scanResult != null && sqliteCache != null && !string.IsNullOrWhiteSpace(cacheFolder)
            ? sqliteCache.GetFolderSignature(scanResult)
            : null;
        projectRoot = !string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
            ? assetsManager.ProjectRoot
            : cacheFolder;
    }

    private string? GetCachedDependencyFolderSignature()
    {
        var scan = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        if (scan == null || sqliteCache == null)
        {
            return null;
        }

        if (ReferenceEquals(Volatile.Read(ref _cachedDependencyScan), scan))
        {
            return Volatile.Read(ref _cachedDependencyFolderSignature);
        }

        var signature = sqliteCache.GetFolderSignature(scan);
        lock (_host.DiskPathCacheResetLock)
        {
            _cachedDependencyScan = scan;
            _cachedDependencyFolderSignature = signature;
        }

        return signature;
    }

    private static void TryCleanupStagingDirectory(string? stagingDir)
    {
        if (string.IsNullOrWhiteSpace(stagingDir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void AddCandidateFileName(HashSet<string> candidates, string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return;
        }

        candidates.Add(fileNameOrPath);
        var safeName = Path.GetFileName(fileNameOrPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(safeName))
        {
            candidates.Add(safeName);
        }
    }

    private sealed record UnityProjectDestination(
        string ProjectOutputDir,
        string? UnityPackageOutputPath,
        string? FolderToOpenAfterExport,
        bool AlsoBuildUnityPackage,
        string? StagingDirToCleanup);

    private sealed class ScriptSpawnPrefabResolver
    {
        private const int MaxExtraPrefabBundles = 32;
        private readonly SceneExportHostCallbacks _host;
        private readonly AssetsManager _assetsManager;
        private readonly Func<string, string?> _resolveDependencyDiskPath;
        private readonly IReadOnlyList<ParsedAddressablesCatalog>? _catalogs;
        private readonly string? _projectRoot;
        private readonly HashSet<ClassIDType> _requiredObjectTypes;
        private readonly CancellationToken _cancellationToken;
        private readonly HashSet<string> _materializedFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<SerializedFile> _materializedSerializedFiles = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _loadedPrefabDiskPaths;
        private readonly Dictionary<string, SerializedFile?> _resolvedFileCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string FileName, long PathId), GameObject?> _externalGoCache = new();
        private readonly Dictionary<string, GameObject?> _addressablesPrefabCache = new(StringComparer.OrdinalIgnoreCase);
        private int _loadedExtraPrefabBundles;

        public ScriptSpawnPrefabResolver(
            SceneExportHostCallbacks host,
            Func<string, string?> resolveDependencyDiskPath,
            IReadOnlyList<ParsedAddressablesCatalog>? catalogs,
            string? projectRoot,
            HashSet<ClassIDType> requiredObjectTypes,
            CancellationToken cancellationToken)
        {
            _host = host;
            _assetsManager = host.GetAssetsManager();
            _resolveDependencyDiskPath = resolveDependencyDiskPath;
            _catalogs = catalogs;
            _projectRoot = projectRoot;
            _requiredObjectTypes = requiredObjectTypes;
            _cancellationToken = cancellationToken;
            var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            _loadedPrefabDiskPaths = new HashSet<string>(pathComparer);
        }

        public GameObject? ResolveExternalPrefabGameObject(string targetFileName, long targetPathId)
        {
            if (string.IsNullOrWhiteSpace(targetFileName) || targetPathId == 0)
            {
                return null;
            }

            var lookupKey = (targetFileName.ToLowerInvariant(), targetPathId);
            if (_externalGoCache.TryGetValue(lookupKey, out var cachedGo))
            {
                return cachedGo;
            }

            GameObject? resolved = null;
            var sf = EnsureExternalPrefabFileLoaded(targetFileName, targetPathId);
            if (sf != null)
            {
                if (sf.TryGetObject(targetPathId, out var existingObj) && existingObj != null)
                {
                    resolved = ExtractLinkedGameObject(existingObj);
                    _externalGoCache[lookupKey] = resolved;
                    return resolved;
                }

                var shouldMaterialize = true;
                if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(targetPathId, out var oi) && oi != null)
                {
                    var classId = ClassIDTypeHelper.FromClassId(oi.classID);
                    shouldMaterialize = classId == ClassIDType.GameObject
                        || classId == ClassIDType.Transform
                        || classId == ClassIDType.RectTransform;
                }

                if (shouldMaterialize)
                {
                    MaterializePrefabFileOnce(sf);
                    if (sf.TryGetObject(targetPathId, out var obj) && obj != null)
                    {
                        resolved = ExtractLinkedGameObject(obj);
                    }
                }
            }

            _externalGoCache[lookupKey] = resolved;
            return resolved;
        }

        public GameObject? ResolveAddressablesPrefab(string guid, CatalogAssetEntry entry)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                return null;
            }

            if (_addressablesPrefabCache.TryGetValue(guid, out var cachedPrefab))
            {
                return cachedPrefab;
            }

            if (_catalogs == null || _catalogs.Count == 0
                || !AddressablesCatalogDependencyResolver.TryResolveGuidToBundlePaths(_catalogs, guid, out var matches, _projectRoot)
                || matches.Count == 0)
            {
                _addressablesPrefabCache[guid] = null;
                return null;
            }

            var match = matches[0];
            if (string.IsNullOrWhiteSpace(match.PrimaryBundlePath) || !File.Exists(match.PrimaryBundlePath))
            {
                _addressablesPrefabCache[guid] = null;
                return null;
            }

            try
            {
                if (!LoadAddressablesPrefabBundles(match.PrimaryBundlePath, match.DependencyBundlePaths))
                {
                    _addressablesPrefabCache[guid] = null;
                    return null;
                }

                var bundleFiles = _host.GetLoadedFilesSnapshot()
                    .Where(sf => sf?.reader != null
                        && (_host.IsSameLazySource(sf.originalPath, match.PrimaryBundlePath)
                            || _host.IsSameLazySource(sf.fullName, match.PrimaryBundlePath)))
                    .ToList();

                for (var i = 0; i < bundleFiles.Count; i++)
                {
                    MaterializePrefabFileOnce(bundleFiles[i]);
                }

                var containerPrefab = TryFindContainerPrefab(bundleFiles, entry);
                if (containerPrefab != null)
                {
                    _addressablesPrefabCache[guid] = containerPrefab;
                    return containerPrefab;
                }

                var roots = SceneGlbExportService.CollectRootGameObjectsWithInactiveFallback(bundleFiles, out _);
                var fallbackRoot = roots.FirstOrDefault();
                _addressablesPrefabCache[guid] = fallbackRoot;
                return fallbackRoot;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Addressables script-spawn prefab resolver failed for GUID '{guid}': {ex.Message}");
                _addressablesPrefabCache[guid] = null;
                return null;
            }
        }

        private SerializedFile? EnsureExternalPrefabFileLoaded(string targetFileName, long targetPathId)
        {
            if (string.IsNullOrWhiteSpace(targetFileName))
            {
                return null;
            }

            if (_resolvedFileCache.TryGetValue(targetFileName, out var cachedSf))
            {
                return cachedSf;
            }

            if (_assetsManager.TryFindSerializedFile(targetFileName, null, out var existing) && existing?.reader != null)
            {
                _resolvedFileCache[targetFileName] = existing;
                return existing;
            }

            if (targetPathId != 0
                && _assetsManager.TryFindIndexedAssetByFileNameAndPathId(targetFileName, targetPathId, out _, out var indexedType, out _, out _)
                && indexedType != ClassIDType.UnknownType
                && indexedType != ClassIDType.GameObject
                && indexedType != ClassIDType.Transform
                && indexedType != ClassIDType.RectTransform)
            {
                return null;
            }

            if (_loadedExtraPrefabBundles >= MaxExtraPrefabBundles)
            {
                return null;
            }

            var diskPath = _resolveDependencyDiskPath(targetFileName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                _resolvedFileCache[targetFileName] = null;
                return null;
            }

            try
            {
                AssetsManager.ThrowIfMemoryPressureTooHigh("script-spawn prefab loading");
                var fullDiskPath = Path.GetFullPath(diskPath);
                if (_loadedPrefabDiskPaths.Add(fullDiskPath))
                {
                    LoadPreviewBundle(fullDiskPath);
                    _assetsManager.WaitForAssetsFileLoaded(targetFileName, 3000);
                    _loadedExtraPrefabBundles++;
                }

                if (_assetsManager.TryFindSerializedFile(targetFileName, null, out var loaded) && loaded?.reader != null)
                {
                    _resolvedFileCache[targetFileName] = loaded;
                    return loaded;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Script-spawn resolver failed to load '{targetFileName}': {ex.Message}");
            }

            _resolvedFileCache[targetFileName] = null;
            return null;
        }

        private bool LoadAddressablesPrefabBundles(string primaryBundlePath, List<string> dependencyBundlePaths)
        {
            if (!IsBundlePathAlreadyLoaded(primaryBundlePath))
            {
                if (_loadedExtraPrefabBundles >= MaxExtraPrefabBundles)
                {
                    return false;
                }

                AssetsManager.ThrowIfMemoryPressureTooHigh("addressables script-spawn prefab loading");
                var fullPrimary = Path.GetFullPath(primaryBundlePath);
                LoadPreviewBundle(fullPrimary);
                _loadedPrefabDiskPaths.Add(fullPrimary);
                _loadedExtraPrefabBundles++;
            }

            foreach (var depPath in dependencyBundlePaths)
            {
                if (_loadedExtraPrefabBundles >= MaxExtraPrefabBundles || string.IsNullOrWhiteSpace(depPath) || !File.Exists(depPath))
                {
                    break;
                }

                if (IsBundlePathAlreadyLoaded(depPath))
                {
                    continue;
                }

                var fullDep = Path.GetFullPath(depPath);
                LoadPreviewBundle(fullDep);
                _loadedPrefabDiskPaths.Add(fullDep);
                _loadedExtraPrefabBundles++;
            }

            return true;
        }

        private void LoadPreviewBundle(string fullDiskPath)
        {
            _host.RemovePendingFileFromProgressiveQueue(fullDiskPath);
            if (_assetsManager.LazyLoading)
            {
                _assetsManager.LoadFilesForPreview(fullDiskPath, lazyBlockDecompression: true);
            }
            else
            {
                _assetsManager.LoadFilesForPreview(fullDiskPath);
            }
        }

        private bool IsBundlePathAlreadyLoaded(string bundlePath)
        {
            var fullPath = Path.GetFullPath(bundlePath);
            if (_loadedPrefabDiskPaths.Contains(fullPath))
            {
                return true;
            }

            var loadedSnapshot = _host.GetLoadedFilesSnapshot();
            for (var i = 0; i < loadedSnapshot.Count; i++)
            {
                var sf = loadedSnapshot[i];
                if (sf?.reader != null && (_host.IsSameLazySource(sf.originalPath, fullPath) || _host.IsSameLazySource(sf.fullName, fullPath)))
                {
                    _loadedPrefabDiskPaths.Add(fullPath);
                    return true;
                }
            }

            return false;
        }

        private void MaterializePrefabFileOnce(SerializedFile sf)
        {
            if (sf == null)
            {
                return;
            }

            var alreadyByRef = !_materializedSerializedFiles.Add(sf);
            var fileName = sf.fileName ?? string.Empty;
            var alreadyByName = !string.IsNullOrEmpty(fileName) && !_materializedFiles.Add(fileName);
            if (alreadyByRef || alreadyByName)
            {
                return;
            }

            _cancellationToken.ThrowIfCancellationRequested();
            SceneGlbExportService.MaterializeSceneObjectsForFile(_assetsManager, sf, _requiredObjectTypes, _cancellationToken);
        }

        private static GameObject? ExtractLinkedGameObject(AssetStudio.Object obj)
        {
            if (obj is GameObject go)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
                return go;
            }

            if (obj is Transform tr && tr.m_GameObject != null && tr.m_GameObject.TryGet(out var trGo) && trGo != null)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(trGo);
                return trGo;
            }

            return null;
        }

        private static GameObject? TryFindContainerPrefab(List<SerializedFile> bundleFiles, CatalogAssetEntry entry)
        {
            for (var i = 0; i < bundleFiles.Count; i++)
            {
                var sf = bundleFiles[i];
                AssetStudio.Object[] objs;
                lock (sf)
                {
                    objs = sf.Objects.ToArray();
                }

                for (var o = 0; o < objs.Length; o++)
                {
                    if (objs[o] is not AssetBundle ab || ab.m_Container == null)
                    {
                        continue;
                    }

                    foreach (var containerEntry in ab.m_Container)
                    {
                        if ((string.Equals(containerEntry.Key, entry.InternalId, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(containerEntry.Key, entry.PrimaryKey, StringComparison.OrdinalIgnoreCase))
                            && containerEntry.Value?.asset != null
                            && containerEntry.Value.asset.TryGet(out var targetObj)
                            && targetObj is GameObject prefabGo)
                        {
                            SceneGlbExportService.EnsureGameObjectComponentsLinked(prefabGo);
                            return prefabGo;
                        }
                    }
                }
            }

            return null;
        }
    }
}
