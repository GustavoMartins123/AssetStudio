using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Scripting;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly SceneGlbExportService _sceneGlbExportService = new();
    private readonly UnityProjectExporterService _unityProjectExporterService = new();
    private SceneExportOptions _lastSceneExportOptions = new();

    internal sealed class PreparedSceneExportData
    {
        public required List<GameObject> RootGameObjects { get; init; }
        public required List<SerializedFile> ClosureSeeds { get; init; }
        public SceneDependencyClosureResult? DependencyClosure { get; init; }
        public List<SceneScriptSpawnAttachment>? CompanionAttachments { get; init; }
        public bool UsedInactiveFallback { get; init; }
    }

    internal sealed class SceneExportResolverContext
    {
        public HashSet<Material> VisitedMaterials { get; } = new();
        public HashSet<string> VisitedTextures { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Mesh?> MeshCache { get; } = new(StringComparer.Ordinal);
        public Dictionary<Renderer, List<Material?>> RendererMaterialsCache { get; } = new();

        public void Clear()
        {
            VisitedMaterials.Clear();
            VisitedTextures.Clear();
            MeshCache.Clear();
            RendererMaterialsCache.Clear();
        }
    }

    private sealed class SceneExportMemoryCleanupScope : IDisposable
    {
        private readonly MainWindow _owner;
        private readonly HashSet<SerializedFile> _preExistingFiles;
        private bool _disposed;

        public SceneExportMemoryCleanupScope(MainWindow owner)
        {
            _owner = owner;
            _preExistingFiles = new HashSet<SerializedFile>(
                owner.assetsManager.SnapshotAssetsFiles(),
                ReferenceEqualityComparer.Instance);
        }

        public void ReleaseExportOnlyDependencyFiles(IReadOnlyCollection<SerializedFile>? keepSeedFiles)
        {
            if (_disposed || !_owner.assetsManager.LazyLoading)
            {
                return;
            }

            var protectedFiles = _owner.CollectFilesPinnedBySceneHierarchy();
            if (keepSeedFiles != null)
            {
                foreach (var seed in keepSeedFiles)
                {
                    if (seed != null)
                    {
                        protectedFiles.Add(seed);
                    }
                }
            }

            UnloadExportAddedFiles(protectedFiles);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try
            {
                if (_owner.assetsManager.LazyLoading)
                {
                    var pinnedFiles = _owner.CollectFilesPinnedBySceneHierarchy();
                    UnloadExportAddedFiles(pinnedFiles);
                    _owner.assetsManager.LruCache.EvictToBudget();
                }

                SkiaSharp.SKGraphics.PurgeAllCaches();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            catch
            {
            }
        }

        private void UnloadExportAddedFiles(HashSet<SerializedFile> protectedFiles)
        {
            var currentFiles = _owner.assetsManager.SnapshotAssetsFiles();
            var toUnload = new List<SerializedFile>();
            for (int i = 0; i < currentFiles.Length; i++)
            {
                var sf = currentFiles[i];
                if (sf != null && !_preExistingFiles.Contains(sf) && !protectedFiles.Contains(sf))
                {
                    toUnload.Add(sf);
                }
            }

            if (toUnload.Count == 0)
            {
                return;
            }

            var unloaded = _owner.assetsManager.UnloadSerializedFiles(
                toUnload,
                shouldKeepFile: sf => protectedFiles.Contains(sf));

            if (unloaded.Count > 0)
            {
                _owner.PruneMaterialMainTextureCacheForFiles(unloaded);
            }
        }
    }

    private SceneExportMemoryCleanupScope BeginSceneExportMemoryScope() => new SceneExportMemoryCleanupScope(this);

    private HashSet<SerializedFile> CollectFilesPinnedBySceneHierarchy()
    {
        var pinned = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        void CollectFromRoots(IList<GameObjectNode>? roots)
        {
            if (roots == null || roots.Count == 0)
            {
                return;
            }

            var stack = new Stack<GameObjectNode>();
            for (int i = 0; i < roots.Count; i++)
            {
                var r = roots[i];
                if (r != null)
                {
                    stack.Push(r);
                }
            }

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.GameObject?.assetsFile != null)
                {
                    pinned.Add(node.GameObject.assetsFile);
                }

                var children = node.Children;
                for (int i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (child != null && !child.IsPlaceholder)
                    {
                        if (child.GameObject?.assetsFile != null)
                        {
                            pinned.Add(child.GameObject.assetsFile);
                        }
                        if (!child.IsFromPersistentCache && child.Children.Count > 0)
                        {
                            stack.Push(child);
                        }
                    }
                }
            }
        }

        try
        {
            CollectFromRoots(SceneHierarchy.Nodes);
            CollectFromRoots(sceneTreeNodes);
        }
        catch
        {
        }

        return pinned;
    }

    private void PruneMaterialMainTextureCacheForFiles(IReadOnlyCollection<SerializedFile> unloadedFiles)
    {
        if (unloadedFiles == null || unloadedFiles.Count == 0)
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
                for (int i = 0; i < keysToRemove.Count; i++)
                {
                    materialMainTextureCache.Remove(keysToRemove[i]);
                }
            }
        }
    }

    internal sealed class SceneCandidateBinding
    {
        public required SceneExportCandidate Candidate { get; init; }
        public GameObjectNode? LoadedSceneRootNode { get; init; }
        public SerializedFile? LoadedSerializedFile { get; init; }
        public IReadOnlyList<(string SerializedFileName, string OriginalPath)>? CompanionStageFiles { get; init; }
    }

    private Task ExportSceneGlbCommandHandlerAsync()
        => ExportSceneGlbCommandHandlerAsync(preselectedSceneNode: null);

    internal async Task ExportSceneGlbCommandHandlerAsync(GameObjectNode? preselectedSceneNode)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var (candidates, bindingMap) = GatherAvailableSceneExportCandidates(preselectedSceneNode);
        if (candidates.Count == 0)
        {
            await ViewModel.DialogService.ShowMessageAsync(
                "Export Scene to .glb",
                "No loaded Scene Hierarchy, BuildSettings scene, .unity scene bundle, streamed scene bundle, or Addressables SceneProvider entry was detected.\n\n" +
                "Load a Unity game folder or scene file (such as level0 or a scene bundle) first.");
            return;
        }

        var dialogRequest = new SceneExportDialogRequest(
            scenes: candidates,
            initialOptions: _lastSceneExportOptions,
            dialogTitle: "Export Unity Scene to .glb (Instanced)");

        var dialogResult = await ViewModel.DialogService.ShowSceneExportDialogAsync(dialogRequest);
        if (dialogResult == null || dialogResult.SelectedScenes.Count == 0)
        {
            return;
        }

        _lastSceneExportOptions = dialogResult.Options;

        var selectedBindings = new List<SceneCandidateBinding>(dialogResult.SelectedScenes.Count);
        foreach (var selectedCandidate in dialogResult.SelectedScenes)
        {
            if (bindingMap.TryGetValue(selectedCandidate.Id, out var binding))
            {
                selectedBindings.Add(binding);
            }
            else
            {
                selectedBindings.Add(new SceneCandidateBinding { Candidate = selectedCandidate });
            }
        }

        var primaryCandidate = selectedBindings[0].Candidate;
        var suggestedBaseName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name}_Combined";
        var suggestedFileName = FixFileName(string.IsNullOrWhiteSpace(suggestedBaseName) ? "Scene" : suggestedBaseName) + ".glb";

        var saveFile = await PickSaveSceneGlbDialogAsync("Export Scene to .glb (Instanced)", suggestedFileName);
        if (string.IsNullOrWhiteSpace(saveFile))
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(saveFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            SaveExportFolder(exportFolder);
        }

        var displaySceneName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name} (+{selectedBindings.Count - 1} additive)";
        var outputSceneName = !string.IsNullOrWhiteSpace(primaryCandidate.Name) && selectedBindings.Count == 1
            ? primaryCandidate.Name
            : Path.GetFileNameWithoutExtension(saveFile);

        var ctsToken = ExportState.BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            exportFolder,
            $"Preparing scene '{displaySceneName}'...");
        StatusStripUpdate($"Exporting scene '{displaySceneName}' to {Path.GetFileName(saveFile)}...");

        SceneGlbExportResult? result = null;
        try
        {
            var sceneExportOptions = dialogResult.Options;
            var includeAnimations = exportOptions.ExportAnimations;
            var cacheFolder = GetCurrentCacheFolderPath();
            var cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder)
                ? _sqliteCache.GetFolderSignature(currentScanResult)
                : null;
            var projectRoot = !string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
                ? assetsManager.ProjectRoot
                : cacheFolder;

            await Task.Run(() =>
            {
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);
                using var compositeBakerScope = PushCompositeAlbedoBakerScope(ctsToken);

                ctsToken.ThrowIfCancellationRequested();
                ReportSceneExportProgress(4, $"Loading {selectedBindings.Count} selected scene(s)...");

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
                    result = new SceneGlbExportResult
                    {
                        Success = false,
                        OutputPath = saveFile,
                        SceneName = outputSceneName,
                        ErrorMessage = $"No GameObject hierarchy was found inside '{displaySceneName}'."
                    };
                    return;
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
                    ExportSkins = exportOptions.ExportSkins,
                    ExportBlendShape = exportOptions.ExportBlendShape,
                    EnableInstancing = true,
                    ScaleFactor = (float)exportOptions.ScaleFactor,
                    ImageFormat = exportOptions.ConvertTextureFormat,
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

                result = _sceneGlbExportService.ExportScene(
                    prepared.RootGameObjects,
                    options,
                    textureResolver: ResolveTextureForModelConverter,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                        ReportSceneExportProgress(mappedPct, status);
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
                OutputPath = saveFile,
                SceneName = outputSceneName,
                ErrorMessage = "Scene export cancelled."
            };
        }

        await CompleteSceneGlbExportUiAsync(result, exportFolder);
    }

    private static HashSet<ClassIDType> BuildRequiredUnitySceneObjectTypes(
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

    internal Task ExportSceneToUnityProjectCommandHandlerAsync()
        => ExportSceneToUnityProjectCommandHandlerAsync(preselectedSceneNode: null);

    internal Task ExportSceneToUnityProjectCommandHandlerAsync(GameObjectNode? preselectedSceneNode)
        => ExportSceneToUnityProjectCoreAsync(packageOnlyMode: false, preselectedSceneNode: preselectedSceneNode);

    internal Task ExportSceneToUnityPackageCommandHandlerAsync()
        => ExportSceneToUnityPackageCommandHandlerAsync(preselectedSceneNode: null);

    internal Task ExportSceneToUnityPackageCommandHandlerAsync(GameObjectNode? preselectedSceneNode)
        => ExportSceneToUnityProjectCoreAsync(packageOnlyMode: true, preselectedSceneNode: preselectedSceneNode);

    private async Task ExportSceneToUnityProjectCoreAsync(bool packageOnlyMode, GameObjectNode? preselectedSceneNode = null)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var actionTitle = packageOnlyMode ? "Export Scene to .unitypackage" : "Export Scene to Unity Project";
        var (candidates, bindingMap) = GatherAvailableSceneExportCandidates(preselectedSceneNode);
        if (candidates.Count == 0)
        {
            await ViewModel.DialogService.ShowMessageAsync(
                actionTitle,
                "No loaded Scene Hierarchy, BuildSettings scene, .unity scene bundle, streamed scene bundle, or Addressables SceneProvider entry was detected.\n\n" +
                "Load a Unity game folder or scene file (such as level0 or a scene bundle) first.");
            return;
        }

        var dialogRequest = new SceneExportDialogRequest(
            scenes: candidates,
            initialOptions: _lastSceneExportOptions,
            dialogTitle: packageOnlyMode ? "Export Unity Scene to .unitypackage" : "Export Unity Scene to Unity Project");

        var dialogResult = await ViewModel.DialogService.ShowSceneExportDialogAsync(dialogRequest);
        if (dialogResult == null || dialogResult.SelectedScenes.Count == 0)
        {
            return;
        }

        _lastSceneExportOptions = dialogResult.Options;

        var selectedBindings = new List<SceneCandidateBinding>(dialogResult.SelectedScenes.Count);
        foreach (var selectedCandidate in dialogResult.SelectedScenes)
        {
            if (bindingMap.TryGetValue(selectedCandidate.Id, out var binding))
            {
                selectedBindings.Add(binding);
            }
            else
            {
                selectedBindings.Add(new SceneCandidateBinding { Candidate = selectedCandidate });
            }
        }

        var primaryCandidate = selectedBindings[0].Candidate;
        var suggestedBaseName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name}_Combined";
        var outputSceneName = string.IsNullOrWhiteSpace(suggestedBaseName) ? "Scene" : suggestedBaseName;
        var safeSceneName = UnityProjectExporterService.SanitizeFileName(outputSceneName, "Scene");

        string projectOutputDir;
        string? unityPackageOutputPath = null;
        string? folderToOpenAfterExport;
        bool alsoBuildUnityPackage;
        string? stagingDirToCleanup = null;

        if (packageOnlyMode)
        {
            var suggestedPackageFileName = safeSceneName + ".unitypackage";
            var savePackagePath = await PickSaveUnityPackageDialogAsync("Export Unity Scene to .unitypackage", suggestedPackageFileName);
            if (string.IsNullOrWhiteSpace(savePackagePath))
            {
                return;
            }

            folderToOpenAfterExport = Path.GetDirectoryName(savePackagePath);
            if (!string.IsNullOrEmpty(folderToOpenAfterExport))
            {
                SaveExportFolder(folderToOpenAfterExport);
            }

            stagingDirToCleanup = Path.Combine(Path.GetTempPath(), $"AssetStudio_UnityPkg_{Guid.NewGuid():N}");
            projectOutputDir = stagingDirToCleanup;
            unityPackageOutputPath = savePackagePath;
            alsoBuildUnityPackage = true;
        }
        else
        {
            var selectedFolder = await ViewModel.DialogService.PickOpenFolderAsync(new FolderPickerRequest(
                title: "Select Output Folder for Unity Project",
                suggestedStartDirectory: GetSuggestedExportStartDirectory()));
            if (string.IsNullOrWhiteSpace(selectedFolder))
            {
                return;
            }

            SaveExportFolder(selectedFolder);
            var projectFolderName = safeSceneName + "_UnityProject";
            projectOutputDir = Path.Combine(selectedFolder, projectFolderName);
            folderToOpenAfterExport = projectOutputDir;

            alsoBuildUnityPackage = await ViewModel.DialogService.ConfirmAsync(
                "Also Pack .unitypackage Archive",
                $"Would you also like to pack the exported Unity project into a ready-to-import '{safeSceneName}.unitypackage' archive alongside the project folder?");
            if (alsoBuildUnityPackage)
            {
                unityPackageOutputPath = Path.Combine(selectedFolder, safeSceneName + ".unitypackage");
            }
        }

        var discoveredScripts = DiscoverCurrentScriptSources(out _);
        var includeScriptsInUnityProject = false;
        if (discoveredScripts.HasAnySource)
        {
            includeScriptsInUnityProject = await ViewModel.DialogService.ConfirmAsync(
                "Include C# Scripts",
                "Script sources were detected for this project.\n\n" +
                "Would you also like to export the game's C# scripts into Assets/Scripts/ with matching deterministic .cs.meta GUIDs so MonoBehaviour components link automatically in Unity?");
        }

        var displaySceneName = selectedBindings.Count == 1
            ? primaryCandidate.Name
            : $"{primaryCandidate.Name} (+{selectedBindings.Count - 1} additive)";

        var ctsToken = ExportState.BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            folderToOpenAfterExport,
            $"Preparing {(packageOnlyMode ? ".unitypackage" : "Unity project")} export for '{displaySceneName}'...");
        StatusStripUpdate($"Exporting scene '{displaySceneName}' to {(packageOnlyMode ? Path.GetFileName(unityPackageOutputPath) : Path.GetFileName(projectOutputDir))}...");

        UnityProjectExportResult? result = null;
        try
        {
            var sceneExportOptions = dialogResult.Options;
            var cacheFolder = GetCurrentCacheFolderPath();
            var cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder)
                ? _sqliteCache.GetFolderSignature(currentScanResult)
                : null;
            var projectRoot = !string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
                ? assetsManager.ProjectRoot
                : cacheFolder;

            await Task.Run(() =>
            {
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);

                ctsToken.ThrowIfCancellationRequested();
                ReportSceneExportProgress(4, $"Loading {selectedBindings.Count} selected scene(s)...");

                var requiredObjectTypes = BuildRequiredUnitySceneObjectTypes(
                    includeAnimations: exportOptions.ExportAnimations,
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
                    result = new UnityProjectExportResult
                    {
                        Success = false,
                        OutputDirectory = projectOutputDir,
                        SceneName = outputSceneName,
                        ErrorMessage = $"No GameObject hierarchy was found inside '{displaySceneName}'."
                    };
                    return;
                }

                // Reuse the exact same SceneScriptSpawnAnalyzer pipeline as Scene .glb export
                // so script-populated worlds and companion stage presets appear identically in Unity.
                var mergedSpawnAttachments = new List<SceneScriptSpawnAttachment>();
                if (prepared.CompanionAttachments is { Count: > 0 })
                {
                    mergedSpawnAttachments.AddRange(prepared.CompanionAttachments);
                }
                if (sceneExportOptions.ResolveStaticScriptSpawns)
                {
                    ReportSceneExportProgress(18, $"Analyzing static script spawns for '{displaySceneName}'...");
                    var scriptSpawnOptions = BuildSceneScriptSpawnAnalysisOptions(
                        sceneExportOptions,
                        prepared.DependencyClosure?.AddressablesCatalogs,
                        projectRoot,
                        requiredObjectTypes,
                        ctsToken);
                    var analyzer = new SceneScriptSpawnAnalyzer();
                    var spawnAnalysis = analyzer.AnalyzeScene(prepared.RootGameObjects, scriptSpawnOptions, ctsToken);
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
                    OutputDirectory = projectOutputDir,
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
                    AlsoBuildUnityPackage = alsoBuildUnityPackage,
                    UnityPackageOutputPath = unityPackageOutputPath,
                    WriteManifest = !packageOnlyMode && sceneExportOptions.WriteManifest,
                    IncludeScriptsCallback = includeScriptsCallback,
                    MeshResolver = renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
                    MaterialResolver = (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
                    TextureResolver = ResolveTextureForModelConverter,
                    ObjectResolver = ResolvePPtrObjectForUiOrParticles,
                    MonoBehaviourFieldProvider = ReadMonoBehaviourFieldsSync,
                    NativeObjectFieldProvider = ReadNativeObjectFieldsWithFallback,
                    AssemblyLoader = assemblyLoader,
                    AdditionalSceneNames = selectedBindings.Skip(1).Select(static b => b.Candidate.Name).ToList(),
                    ResolvedDependencies = prepared.DependencyClosure?.ResolvedDependencies,
                    MissingDependencies = prepared.DependencyClosure?.MissingDependencies,
                    ScriptSpawnAttachments = mergedSpawnAttachments.Count > 0 ? mergedSpawnAttachments : null,
                    MaxScriptSpawnInstances = sceneExportOptions.MaxScriptSpawnInstances
                };

                result = _unityProjectExporterService.ExportSceneToUnityProject(
                    prepared.RootGameObjects,
                    unityOptions,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                        ReportSceneExportProgress(mappedPct, status);
                    },
                    cancellationToken: ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = projectOutputDir,
                SceneName = outputSceneName,
                ErrorMessage = packageOnlyMode ? "Unity package export cancelled." : "Unity project export cancelled."
            };
        }
        finally
        {
            TryCleanupStagingDirectory(stagingDirToCleanup);
        }

        await CompleteUnityProjectExportUiAsync(result, folderToOpenAfterExport, packageOnlyMode ? "Unity Package" : "Unity Project");
    }

    internal async Task ExportSelectedPrefabToUnityProjectCommandHandlerAsync(bool buildUnityPackage = false)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var actionTitle = buildUnityPackage ? "Export Prefab to .unitypackage" : "Export Prefab to Unity Project";
        var prefabRoot = TryResolveSelectedPrefabRootGameObject(out var selectionError);
        if (prefabRoot == null)
        {
            await ViewModel.DialogService.ShowMessageAsync(
                actionTitle,
                selectionError ?? "Select a GameObject or Prefab in the Scene Hierarchy or Asset List first.");
            return;
        }

        var prefabName = !string.IsNullOrWhiteSpace(prefabRoot.m_Name)
            ? prefabRoot.m_Name
            : $"Prefab_{prefabRoot.m_PathID}";
        var safePrefabName = UnityProjectExporterService.SanitizeFileName(prefabName, "Prefab");

        string projectOutputDir;
        string? unityPackageOutputPath = null;
        string? folderToOpenAfterExport;
        bool alsoBuildUnityPackage;
        string? stagingDirToCleanup = null;

        if (buildUnityPackage)
        {
            var savePackagePath = await PickSaveUnityPackageDialogAsync(
                $"Export Prefab '{prefabName}' to .unitypackage",
                safePrefabName + ".unitypackage");
            if (string.IsNullOrWhiteSpace(savePackagePath))
            {
                return;
            }

            folderToOpenAfterExport = Path.GetDirectoryName(savePackagePath);
            if (!string.IsNullOrEmpty(folderToOpenAfterExport))
            {
                SaveExportFolder(folderToOpenAfterExport);
            }

            stagingDirToCleanup = Path.Combine(Path.GetTempPath(), $"AssetStudio_PrefabPkg_{Guid.NewGuid():N}");
            projectOutputDir = stagingDirToCleanup;
            unityPackageOutputPath = savePackagePath;
            alsoBuildUnityPackage = true;
        }
        else
        {
            var selectedFolder = await ViewModel.DialogService.PickOpenFolderAsync(new FolderPickerRequest(
                title: $"Select Output Folder for Prefab '{prefabName}'",
                suggestedStartDirectory: GetSuggestedExportStartDirectory()));
            if (string.IsNullOrWhiteSpace(selectedFolder))
            {
                return;
            }

            SaveExportFolder(selectedFolder);
            projectOutputDir = Path.Combine(selectedFolder, safePrefabName + "_UnityPrefab");
            folderToOpenAfterExport = projectOutputDir;

            alsoBuildUnityPackage = await ViewModel.DialogService.ConfirmAsync(
                "Also Pack .unitypackage Archive",
                $"Would you also like to pack '{safePrefabName}.prefab' and its dependencies into '{safePrefabName}.unitypackage'?");
            if (alsoBuildUnityPackage)
            {
                unityPackageOutputPath = Path.Combine(selectedFolder, safePrefabName + ".unitypackage");
            }
        }

        var discoveredScripts = DiscoverCurrentScriptSources(out _);
        var includeScripts = false;
        if (discoveredScripts.HasAnySource)
        {
            includeScripts = await ViewModel.DialogService.ConfirmAsync(
                "Include C# Scripts",
                "Script sources were detected for this project.\n\n" +
                "Would you also like to export the game's C# scripts into Assets/Scripts/ with matching deterministic .cs.meta GUIDs so MonoBehaviour components on this prefab link automatically in Unity?");
        }

        var ctsToken = ExportState.BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            folderToOpenAfterExport,
            $"Preparing prefab export for '{prefabName}'...");
        StatusStripUpdate($"Exporting prefab '{prefabName}'...");

        UnityProjectExportResult? result = null;
        try
        {
            var cacheFolder = GetCurrentCacheFolderPath();
            var cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder)
                ? _sqliteCache.GetFolderSignature(currentScanResult)
                : null;
            var projectRoot = !string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
                ? assetsManager.ProjectRoot
                : cacheFolder;

            await Task.Run(() =>
            {
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);

                ctsToken.ThrowIfCancellationRequested();

                SceneDependencyClosureResult? depClosure = null;
                if (prefabRoot.assetsFile != null)
                {
                    ReportSceneExportProgress(8, $"Resolving dependencies for prefab '{prefabName}'...");
                    var requiredObjectTypes = BuildRequiredUnitySceneObjectTypes(
                        includeAnimations: exportOptions.ExportAnimations,
                        includeCamerasAndLights: true,
                        resolveStaticScriptSpawns: true,
                        includeUnityProjectExtras: true);

                    depClosure = ResolveAndMaterializeSceneDependenciesDemandDriven(
                        seedFiles: new[] { prefabRoot.assetsFile },
                        companionFiles: null,
                        requiredObjectTypes: requiredObjectTypes,
                        includeColliders: true,
                        includeAnimations: exportOptions.ExportAnimations,
                        includeScriptSpawns: true,
                        cacheFolder: cacheFolder,
                        cacheSignature: cacheSignature,
                        projectRoot: projectRoot,
                        maxAdditionalFiles: _lastSceneExportOptions.MaxExternalFilesToLoad,
                        reportProgress: ReportSceneExportProgress,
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
                    OutputDirectory = projectOutputDir,
                    SceneName = safePrefabName,
                    IncludeInactive = true,
                    ExportMeshes = true,
                    ExportTextures = true,
                    ExportMaterials = true,
                    ExportMonoBehaviours = true,
                    ExportTerrains = true,
                    ExportColliders = true,
                    ExportColliderAuxiliaryMeshes = true,
                    AlsoBuildUnityPackage = alsoBuildUnityPackage,
                    UnityPackageOutputPath = unityPackageOutputPath,
                    WriteManifest = !buildUnityPackage && _lastSceneExportOptions.WriteManifest,
                    IncludeScriptsCallback = includeScriptsCallback,
                    MeshResolver = renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
                    MaterialResolver = (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
                    TextureResolver = ResolveTextureForModelConverter,
                    ObjectResolver = ResolvePPtrObjectForUiOrParticles,
                    MonoBehaviourFieldProvider = ReadMonoBehaviourFieldsSync,
                    NativeObjectFieldProvider = ReadNativeObjectFieldsWithFallback,
                    AssemblyLoader = assemblyLoader,
                    ResolvedDependencies = depClosure?.ResolvedDependencies,
                    MissingDependencies = depClosure?.MissingDependencies
                };

                result = _unityProjectExporterService.ExportPrefabToUnityProject(
                    prefabRoot,
                    unityOptions,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                        ReportSceneExportProgress(mappedPct, status);
                    },
                    cancellationToken: ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = projectOutputDir,
                SceneName = safePrefabName,
                ErrorMessage = "Unity prefab export cancelled."
            };
        }
        finally
        {
            TryCleanupStagingDirectory(stagingDirToCleanup);
        }

        await CompleteUnityProjectExportUiAsync(result, folderToOpenAfterExport, buildUnityPackage ? "Unity Prefab Package" : "Unity Prefab");
    }

    private Func<string, CancellationToken, UnityProjectScriptExportSummary?>? BuildUnityProjectIncludeScriptsCallback(
        bool includeScripts,
        DiscoveredScriptSources discoveredScripts,
        string projectName)
    {
        if (!includeScripts || !discoveredScripts.HasAnySource)
        {
            return null;
        }

        var effectiveScriptRoot = ResolveEffectiveScriptProjectRoot();
        var customScriptsDir = _customScriptsDirectory;
        return (scriptsOutputDir, ct) =>
        {
            ReportSceneExportProgress(88, "Exporting C# scripts into Assets/Scripts with matching GUIDs...");
            var scriptExportResult = _csharpProjectExporter.Export(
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
        bool assetListTabActive = LeftTabControl?.SelectedIndex == 1;

        GameObject? TryFromSceneHierarchy()
        {
            var resolvedNodes = ResolveSelectedSceneHierarchyNodes();
            GameObjectNode? targetNode = resolvedNodes.Count > 0 ? resolvedNodes[0] : null;

            if (targetNode == null)
            {
                return null;
            }

            if (targetNode.IsFromPersistentCache)
            {
                SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                    assetsManager,
                    targetNode,
                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                    beforeLoadFile: RemovePendingFileFromProgressiveQueue);
            }

            if (targetNode.GameObject != null)
            {
                return targetNode.GameObject;
            }

            var roots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
            if (roots.Count == 0 && SceneRootHasUnhydratedCachedNodes(targetNode))
            {
                roots = HydrateSceneNodeForExport(targetNode);
            }

            return roots.FirstOrDefault();
        }

        GameObject? TryFromAssetList()
        {
            var candidateItem = assetContextItem ?? AssetListDataGrid?.SelectedItem as AssetItem;
            if (candidateItem == null)
            {
                var selected = GetSelectedAssets();
                if (selected.Count > 0)
                {
                    candidateItem = selected[0];
                }
            }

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
                EnsureLazyAssetsLoadedForExport(new List<AssetItem> { candidateItem });
            }

            var resolvedObj = candidateItem.Asset;
            if (resolvedObj == null && candidateItem.Handle != null)
            {
                resolvedObj = ResolveSemanticRelationHandleForPreview(candidateItem.Handle);
            }

            if (resolvedObj is GameObject go)
            {
                return go;
            }

            if (resolvedObj is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull && comp.m_GameObject.TryGet(out var compGo) && compGo != null)
            {
                return compGo;
            }

            if (resolvedObj != null && resolvedObj.assetsFile != null)
            {
                try
                {
                    var dict = resolvedObj.ToType();
                    if (dict != null && dict.Contains("m_RootGameObject"))
                    {
                        var rootObj = ResolvePPtr(dict["m_RootGameObject"], resolvedObj.assetsFile);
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

        var found = assetListTabActive
            ? (TryFromAssetList() ?? TryFromSceneHierarchy())
            : (TryFromSceneHierarchy() ?? TryFromAssetList());

        if (found == null)
        {
            selectionError = "No GameObject or Prefab is currently selected.\n\nSelect a GameObject node in Scene Hierarchy or a GameObject/Prefab entry in Asset List first.";
        }

        return found;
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

    internal static bool SceneRootHasUnhydratedCachedNodes(GameObjectNode? rootNode)
    {
        if (rootNode == null)
        {
            return false;
        }

        if (rootNode.IsFromPersistentCache || (rootNode.IsLazySceneRoot && !rootNode.IsSceneLoaded))
        {
            return true;
        }

        var children = rootNode.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child != null && !child.IsPlaceholder && child.IsFromPersistentCache)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node)
    {
        if (node == null)
        {
            return false;
        }

        if (node.IsFromPersistentCache || (node.IsLazySceneRoot && !node.IsSceneLoaded))
        {
            return true;
        }

        var stack = new Stack<GameObjectNode>();
        var rootChildren = node.Children;
        for (var i = rootChildren.Count - 1; i >= 0; i--)
        {
            var child = rootChildren[i];
            if (child != null && !child.IsPlaceholder)
            {
                stack.Push(child);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.IsFromPersistentCache)
            {
                return true;
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (child != null && !child.IsPlaceholder)
                {
                    stack.Push(child);
                }
            }
        }

        return false;
    }

    internal List<GameObject> HydrateSceneNodeForExport(
        GameObjectNode? targetNode,
        CancellationToken cancellationToken = default)
    {
        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null)
        {
            return new List<GameObject>();
        }

        var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);

        List<SerializedFile> LoadAndMaterializeSceneFilesForNode(GameObjectNode node, GameObjectNode root)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (root.LazyScene != null)
            {
                return SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
                    assetsManager,
                    root.LazyScene,
                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                    beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                    cancellationToken: cancellationToken);
            }

            var cachedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(node.CachedSerializedFileName))
            {
                cachedFileNames.Add(node.CachedSerializedFileName);
            }

            var children = node.Children;
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child != null && !child.IsPlaceholder && !string.IsNullOrWhiteSpace(child.CachedSerializedFileName))
                {
                    cachedFileNames.Add(child.CachedSerializedFileName);
                }
            }

            var loadedFiles = new List<SerializedFile>();
            var seenFiles = new HashSet<SerializedFile>();
            var types = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
            types.Add(ClassIDType.LODGroup);
            types.Add(ClassIDType.Light);

            foreach (var sfName in cachedFileNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!assetsManager.TryFindSerializedFile(sfName, null, out var sf) || sf?.reader == null)
                {
                    var diskPath = ResolveSceneDependencyDiskPath(sfName);
                    if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                    {
                        RemovePendingFileFromProgressiveQueue(diskPath);
                        if (assetsManager.LazyLoading)
                        {
                            assetsManager.LoadFilesForPreview(diskPath);
                        }
                        else
                        {
                            assetsManager.LoadFiles(diskPath);
                        }
                        assetsManager.WaitForAssetsFileLoaded(sfName, 5000);
                        assetsManager.TryFindSerializedFile(sfName, null, out sf);
                    }
                }

                if (sf != null && seenFiles.Add(sf))
                {
                    SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(assetsManager, sf, types, cancellationToken);
                    loadedFiles.Add(sf);
                }
            }

            return loadedFiles;
        }

        // Scene root node (GameObject == null, not itself a cached GameObject): hydrate ALL root children so
        // selecting a scene root exports 100% of all root GameObjects and never drops sibling roots.
        if (targetNode.GameObject == null && !targetNode.IsFromPersistentCache)
        {
            List<SerializedFile>? loadedSceneFiles = null;
            var existingRoots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
            if (SceneRootHasUnhydratedCachedNodes(targetNode) || existingRoots.Count == 0)
            {
                loadedSceneFiles = LoadAndMaterializeSceneFilesForNode(targetNode, sceneRoot);
                var children = targetNode.Children;
                for (var i = 0; i < children.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var child = children[i];
                    if (child != null && !child.IsPlaceholder && child.IsFromPersistentCache)
                    {
                        SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                            assetsManager,
                            child,
                            resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                            beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                            cancellationToken: cancellationToken);
                    }
                }

                existingRoots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
            }

            if (existingRoots.Count == 0 && loadedSceneFiles is { Count: > 0 })
            {
                var seen = new HashSet<GameObject>();
                for (var i = 0; i < loadedSceneFiles.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sfRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(loadedSceneFiles[i], includeInactive: true);
                    for (var r = 0; r < sfRoots.Count; r++)
                    {
                        if (sfRoots[r] != null && seen.Add(sfRoots[r]))
                        {
                            existingRoots.Add(sfRoots[r]);
                        }
                    }
                }
            }

            for (var i = 0; i < existingRoots.Count; i++)
            {
                SceneGlbExportService.EnsureGameObjectComponentsLinked(existingRoots[i]);
            }

            return existingRoots;
        }

        // GameObject node (cached or partially hydrated with cached descendants): ensure scene files are
        // materialized so the entire subtree's transforms, renderers, and components are present.
        if (NodeSubtreeHasUnhydratedCachedNodes(targetNode))
        {
            _ = LoadAndMaterializeSceneFilesForNode(targetNode, sceneRoot);
            if (targetNode.IsFromPersistentCache)
            {
                SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                    assetsManager,
                    targetNode,
                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                    beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                    cancellationToken: cancellationToken);
            }
        }

        if (targetNode.GameObject != null)
        {
            SceneGlbExportService.EnsureGameObjectComponentsLinked(targetNode.GameObject);
            return new List<GameObject> { targetNode.GameObject };
        }

        return new List<GameObject>();
    }

    internal SceneDependencyClosureResult? PrepareDependenciesAndMaterializeForGameObjects(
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

        var cacheFolder = GetCurrentCacheFolderPath();
        var cacheSignature = currentScanResult != null && _sqliteCache != null && !string.IsNullOrWhiteSpace(cacheFolder)
            ? _sqliteCache.GetFolderSignature(currentScanResult)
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
            maxAdditionalFiles: _lastSceneExportOptions.MaxExternalFilesToLoad,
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
        bool includeColliders = false)
    {
        var rootGameObjects = new List<GameObject>();
        var seenRoots = new HashSet<GameObject>();
        var seedSerializedFiles = new List<SerializedFile>();
        var seenSeedFiles = new HashSet<SerializedFile>();
        var hydratedSeedFiles = new HashSet<SerializedFile>();

        // Step 1: Resolve and load every selected scene (supports additive multi-scene merging!).
        for (var i = 0; i < selectedBindings.Count; i++)
        {
            ctsToken.ThrowIfCancellationRequested();
            var binding = selectedBindings[i];

            if (binding.LoadedSceneRootNode != null && !SceneRootHasUnhydratedCachedNodes(binding.LoadedSceneRootNode))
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

            var targetFiles = EnsureSceneCandidateSerializedFilesLoaded(binding, ctsToken);
            if (targetFiles.Count == 0 && binding.LoadedSceneRootNode?.LazyScene != null)
            {
                targetFiles = SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
                    assetsManager,
                    binding.LoadedSceneRootNode.LazyScene,
                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                    beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                    cancellationToken: ctsToken);
            }

            foreach (var sf in targetFiles)
            {
                if (sf != null && seenSeedFiles.Add(sf))
                {
                    seedSerializedFiles.Add(sf);
                }
            }
        }

        // Step 1b: Resolve modular companion stage preset bundles (if any) BEFORE dependency closure
        // so cross-bundle Mesh/Material/Texture2D dependencies of companion stage prefabs are also loaded.
        var companionGroups = new List<(string StageStem, IReadOnlyList<SerializedFile> CompanionFiles)>();
        var companionSerializedFilesSet = new HashSet<SerializedFile>();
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
                var compDiskPath = TryResolveExistingPath(compOrigPath) ?? ResolveSceneDependencyDiskPath(compSfName);
                if (!string.IsNullOrWhiteSpace(compDiskPath) && File.Exists(compDiskPath))
                {
                    if (!assetsManager.TryFindSerializedFile(compSfName, null, out var existingComp) || existingComp?.reader == null)
                    {
                        RemovePendingFileFromProgressiveQueue(compDiskPath);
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

        // Step 2: Demand-driven asset dependency chasing (loads only referenced bundles with lazy LZ4 block
        // decompression and materializes only exact referenced Meshes/Materials/Textures/Shaders/Terrains).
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
                reportProgress: ReportSceneExportProgress,
                displayLabel: displaySceneName,
                cancellationToken: ctsToken);
        }

        // Step 3: Collect roots for any lazily loaded scene files not already coming from hydrated SceneTreeNodes.
        var lazySeedFiles = seedSerializedFiles
            .Where(sf => !hydratedSeedFiles.Contains(sf))
            .ToList();

        var usedInactiveFallback = false;
        if (lazySeedFiles.Count > 0)
        {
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
                    var siblingFiles = GetLoadedFilesSnapshot()
                        .Where(sf => sf?.reader != null
                            && !seenSeedFiles.Contains(sf)
                            && candidatePaths.Any(srcPath => IsSameLazySource(sf.originalPath, srcPath) || IsSameLazySource(sf.fullName, srcPath)))
                        .ToList();
                    foreach (var sf in siblingFiles)
                    {
                        MaterializeSceneObjectsForSerializedFile(sf, requiredObjectTypes, ctsToken);
                    }
                    if (siblingFiles.Count > 0)
                    {
                        collectedLazyRoots = includeInactiveRoots
                            ? siblingFiles.SelectMany(sf => SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true)).ToList()
                            : SceneGlbExportService.CollectRootGameObjectsWithInactiveFallback(siblingFiles, out usedInactiveFallback);
                    }
                }
            }

            foreach (var go in collectedLazyRoots)
            {
                if (go != null && seenRoots.Add(go))
                {
                    rootGameObjects.Add(go);
                }
            }
        }

        // Step 4: Resolve modular companion stage preset attachments (if any).
        List<SceneScriptSpawnAttachment>? companionAttachments = null;
        if (companionGroups.Count > 0 && rootGameObjects.Count > 0)
        {
            companionAttachments = SceneGlbExportService.ResolveCompanionStagePresetAttachments(
                rootGameObjects,
                companionGroups,
                assemblyLoader,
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

    private async Task CompleteUnityProjectExportUiAsync(UnityProjectExportResult? result, string? exportFolder, string label = "Unity Project")
    {
        ViewModel.LoadingProgress = 100;
        if (result != null && result.Status == ExportOutcomeStatus.Cancelled)
        {
            var cancelMsg = result.ErrorMessage ?? $"{label} export cancelled.";
            ExportState.Complete(0, statusText: cancelMsg, wasCancelled: true);
            StatusStripUpdate(cancelMsg);
            return;
        }

        if (result != null && result.Success)
        {
            var isPartial = result.Status == ExportOutcomeStatus.Partial || result.IsPartial;
            var title = isPartial ? $"{label} Export Complete (Partial)" : $"{label} Export Complete";
            ExportState.Complete(1, statusText: result.SummaryMessage, errorLogPath: result.ManifestPath);
            StatusStripUpdate(result.SummaryMessage);

            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
            else
            {
                await ViewModel.DialogService.ShowMessageAsync(title, result.SummaryMessage);
            }
        }
        else
        {
            var errorMsg = result?.ErrorMessage ?? $"{label} export failed.";
            ExportState.Fail(errorMsg, null);
            StatusStripUpdate($"{label} export failed: {errorMsg}");
            await ViewModel.DialogService.ShowErrorAsync($"{label} Export Failed", errorMsg);
        }
    }

    private Task ExportSelectedSubtreeGlbCommandHandlerAsync()
        => ExportSelectedSubtreeGlbCommandHandlerAsync(preResolvedRoots: null, explicitTargetNode: null);

    private async Task ExportSelectedSubtreeGlbCommandHandlerAsync(
        List<GameObject>? preResolvedRoots,
        GameObjectNode? explicitTargetNode)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        GameObjectNode? targetNode = explicitTargetNode;
        if (targetNode == null)
        {
            var resolved = ResolveSelectedSceneHierarchyNodes();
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
            StatusStripUpdate("Select a GameObject or Scene node in Scene Hierarchy first.");
            return;
        }

        var roots = preResolvedRoots is { Count: > 0 }
            ? preResolvedRoots
            : SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
        if (preResolvedRoots is not { Count: > 0 } && (roots.Count == 0 || NodeSubtreeHasUnhydratedCachedNodes(targetNode)))
        {
            roots = await Task.Run(() => HydrateSceneNodeForExport(targetNode));
            if (IsWindowClosingOrClosed)
            {
                return;
            }
        }

        if (roots.Count == 0)
        {
            StatusStripUpdate("Selected node contains no GameObjects to export.");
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

    private async Task RunSceneGlbExportAsync(
        string sceneName,
        List<GameObject> rootGameObjects,
        LazySceneDescriptor? lazyScene = null)
    {
        var suggestedFileName = FixFileName(sceneName) + ".glb";
        var exportFile = await PickSaveSceneGlbDialogAsync($"Export Scene '{sceneName}' to .glb (Instanced)", suggestedFileName);
        if (string.IsNullOrWhiteSpace(exportFile))
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            SaveExportFolder(exportFolder);
        }

        var ctsToken = ExportState.BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            exportFolder,
            $"Exporting scene '{sceneName}'...");
        StatusStripUpdate($"Exporting scene '{sceneName}' to {Path.GetFileName(exportFile)}...");

        SceneGlbExportResult? result = null;
        try
        {
            var hasActiveRoot = rootGameObjects.Any(static go => go != null && go.m_IsActive);
            var scenePreviewShowsInactive = ViewModel?.Scene3DPreview?.IsSceneModeActive == true
                && ViewModel.Scene3DPreview.ShowInactiveObjects;
            var effectiveIncludeInactive = _lastSceneExportOptions.IncludeInactive || scenePreviewShowsInactive || !hasActiveRoot;
            await Task.Run(() =>
            {
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);
                using var compositeBakerScope = PushCompositeAlbedoBakerScope(ctsToken);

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
                        includeAnimations: exportOptions.ExportAnimations,
                        exportCamerasAndLights: _lastSceneExportOptions.ExportCamerasAndLights,
                        resolveStaticScriptSpawns: false);

                    dependencyClosure = PrepareDependenciesAndMaterializeForGameObjects(
                        rootGameObjects,
                        requiredObjectTypes,
                        ctsToken,
                        ReportSceneExportProgress,
                        sceneName);
                }
                else
                {
                    // Subtree export: only link local hierarchy components; cross-bundle meshes, materials,
                    // and textures are resolved strictly on demand by ResolveSceneMeshForRenderer /
                    // ResolveSceneMaterialForSubmesh / ResolveTextureForModelConverter instead of opening
                    // every external bundle of the entire scene.
                    for (int i = 0; i < seedFiles.Count; i++)
                    {
                        EnsureLocalHierarchyObjectsLoadedForFile(seedFiles[i]);
                    }
                    for (int i = 0; i < rootGameObjects.Count; i++)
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

                result = _sceneGlbExportService.ExportScene(
                    rootGameObjects,
                    options,
                    textureResolver: ResolveTextureForModelConverter,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 20 + (int)(Math.Clamp(pct, 0, 100) * 0.8);
                        ReportSceneExportProgress(mappedPct, status);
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

    internal (List<SceneExportCandidate> Candidates, Dictionary<string, SceneCandidateBinding> Bindings) GatherAvailableSceneExportCandidates(
        GameObjectNode? preselectedSceneNode = null)
    {
        var candidates = new List<SceneExportCandidate>();
        var bindings = new Dictionary<string, SceneCandidateBinding>(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Collect all Scene Hierarchy roots from both SceneHierarchy.Nodes (unexpanded lazy roots)
        // and code-behind sceneTreeNodes (eager/headless tests), deduplicated by reference.
        var hierarchyRoots = new List<GameObjectNode>(SceneHierarchy.Nodes.Count + sceneTreeNodes.Count);
        var seenHierarchyRoots = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < SceneHierarchy.Nodes.Count; i++)
        {
            var node = SceneHierarchy.Nodes[i];
            if (node != null && seenHierarchyRoots.Add(node))
            {
                hierarchyRoots.Add(node);
            }
        }
        for (var i = 0; i < sceneTreeNodes.Count; i++)
        {
            var node = sceneTreeNodes[i];
            if (node != null && seenHierarchyRoots.Add(node))
            {
                hierarchyRoots.Add(node);
            }
        }

        // Pre-select ONLY from an explicit Scene Hierarchy target/selection, checked hierarchy node,
        // or the currently active Full-Scene 3D Preview scene — never unrelated Asset List items.
        GameObjectNode? targetSelection = preselectedSceneNode
            ?? SceneTreeView?.SelectedItem as GameObjectNode
            ?? SceneHierarchy.SelectedNode;
        while (targetSelection != null && targetSelection.IsPlaceholder)
        {
            targetSelection = targetSelection.Parent;
        }

        GameObjectNode? activeSceneRoot = targetSelection != null
            ? SceneGlbExportService.FindSceneRootNode(targetSelection)
            : null;
        if (activeSceneRoot == null)
        {
            var checkedNodes = GetSelectedParentNodes();
            if (checkedNodes.Count > 0)
            {
                activeSceneRoot = SceneGlbExportService.FindSceneRootNode(checkedNodes[0]);
            }
        }

        string? activePreviewSourceFile = null;
        string? activePreviewTitle = null;
        if (activeSceneRoot == null && ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            var previewSnapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
            activePreviewTitle = !string.IsNullOrWhiteSpace(previewSnapshot?.SceneTitle)
                ? previewSnapshot.SceneTitle
                : ViewModel.Scene3DPreview.SceneTitle;
            if (previewSnapshot?.Items != null)
            {
                for (var i = 0; i < previewSnapshot.Items.Count; i++)
                {
                    var sfName = previewSnapshot.Items[i]?.SourceFileName;
                    if (!string.IsNullOrWhiteSpace(sfName))
                    {
                        activePreviewSourceFile = sfName;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(activePreviewSourceFile) || !string.IsNullOrWhiteSpace(activePreviewTitle))
            {
                for (var i = 0; i < hierarchyRoots.Count; i++)
                {
                    var candidateRoot = hierarchyRoots[i];
                    var lazy = candidateRoot.LazyScene;
                    if (!string.IsNullOrWhiteSpace(activePreviewSourceFile)
                        && lazy != null
                        && string.Equals(lazy.SerializedFileName, activePreviewSourceFile, StringComparison.OrdinalIgnoreCase))
                    {
                        activeSceneRoot = candidateRoot;
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(activePreviewTitle)
                        && (string.Equals(candidateRoot.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase)
                            || (lazy != null && string.Equals(lazy.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase))))
                    {
                        activeSceneRoot = candidateRoot;
                        break;
                    }
                }
            }
        }

        if (activeSceneRoot != null && seenHierarchyRoots.Add(activeSceneRoot))
        {
            hierarchyRoots.Add(activeSceneRoot);
        }

        // Fetch indexed scenes from SQLite v16 cache (if available) + live discovery.
        var indexedScenes = new List<IndexedSceneRecord>();
        var cacheFolder = GetCurrentCacheFolderPath();
        if (currentScanResult != null && _sqliteCache != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            var signature = _sqliteCache.GetFolderSignature(currentScanResult);
            indexedScenes.AddRange(_sqliteCache.GetIndexedScenes(cacheFolder, signature));
        }

        var discovered = ProjectLoadingService.DiscoverScenesAndExternals(
            assetsManager,
            !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot);

        // Prefer live discovered metadata (which includes fresh multi-CAB resolution and streamed RenderSettings scenes),
        // then fill any persisted SQLite entries not re-discovered live.
        var combinedIndexed = discovered.Scenes.Concat(indexedScenes).ToList();

        // Build lookup from SerializedFileName -> richer BuildSettings/Bundle metadata.
        var richByFileName = new Dictionary<string, IndexedSceneRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in combinedIndexed)
        {
            if (rec != null && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName))
            {
                richByFileName.TryAdd(rec.EntrySerializedFileName, rec);
            }
        }

        (int GoCount, int RendererCount) LookupSceneStats(string? sfName, string? originalPath = null, SerializedFile? loadedSf = null)
        {
            if (ProjectLoadingService.TryGetSceneFileStats(discovered.SceneFileStats, sfName, originalPath ?? loadedSf?.originalPath, out var stats))
            {
                return stats;
            }

            if (loadedSf != null)
            {
                var (goCount, rendererCount, _) = ProjectLoadingService.CountSceneObjectsInSerializedFile(loadedSf);
                return (goCount, rendererCount);
            }

            return (-1, -1);
        }

        static bool IsMatchingActiveSceneRoot(GameObjectNode? activeRoot, IndexedSceneRecord rec)
        {
            if (activeRoot == null || rec == null)
            {
                return false;
            }

            if (activeRoot.LazyScene is { } lazy)
            {
                if (!string.IsNullOrWhiteSpace(lazy.ScenePath)
                    && !string.IsNullOrWhiteSpace(rec.ScenePath)
                    && string.Equals(lazy.ScenePath, rec.ScenePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(lazy.SerializedFileName)
                    && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName)
                    && string.Equals(lazy.SerializedFileName, rec.EntrySerializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var cachedSfName = activeRoot.Children
                .FirstOrDefault(static c => c != null && !c.IsPlaceholder && !string.IsNullOrWhiteSpace(c.CachedSerializedFileName))
                ?.CachedSerializedFileName;
            if (!string.IsNullOrWhiteSpace(cachedSfName)
                && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName)
                && string.Equals(cachedSfName, rec.EntrySerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(activeRoot.Name)
                && !string.IsNullOrWhiteSpace(rec.Name)
                && string.Equals(activeRoot.Name, rec.Name, StringComparison.OrdinalIgnoreCase);
        }

        void AddCandidate(
            SceneExportCandidate candidate,
            GameObjectNode? rootNode = null,
            SerializedFile? loadedFile = null,
            IReadOnlyList<(string SerializedFileName, string OriginalPath)>? fallbackCompanionFiles = null)
        {
            var dedupKey = !string.IsNullOrWhiteSpace(candidate.ScenePath)
                ? $"path:{candidate.ScenePath}"
                : (!string.IsNullOrWhiteSpace(candidate.SerializedFileName)
                    ? $"file:{candidate.SerializedFileName}"
                    : $"id:{candidate.Id}");
            if (!seenKeys.Add(dedupKey))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(candidate.SerializedFileName))
            {
                seenKeys.Add($"file:{candidate.SerializedFileName}");
            }

            IReadOnlyList<(string SerializedFileName, string OriginalPath)>? companionFiles = null;
            if (!string.IsNullOrWhiteSpace(candidate.SerializedFileName)
                && discovered.CompanionStageFilesBySceneSf.TryGetValue(candidate.SerializedFileName, out var foundCompanions))
            {
                companionFiles = foundCompanions;
            }
            else if (fallbackCompanionFiles is { Count: > 0 })
            {
                companionFiles = fallbackCompanionFiles;
            }

            if (companionFiles != null && companionFiles.Count > 0)
            {
                var discoveredPresets = DiscoverStagePresetsForCompanionFiles(candidate.Name, candidate.ScenePath, companionFiles);
                if (discoveredPresets.Count > 0)
                {
                    candidate = new SceneExportCandidate
                    {
                        Id = candidate.Id,
                        Name = candidate.Name,
                        ScenePath = candidate.ScenePath,
                        BuildIndex = candidate.BuildIndex,
                        SourceKind = candidate.SourceKind,
                        SerializedFileName = candidate.SerializedFileName,
                        OriginalPath = candidate.OriginalPath,
                        ContainerKey = candidate.ContainerKey,
                        IsPreselected = candidate.IsPreselected,
                        GameObjectCount = candidate.GameObjectCount,
                        RendererCount = candidate.RendererCount,
                        AvailableStagePresets = discoveredPresets
                    };
                }
            }

            candidates.Add(candidate);

            bindings[candidate.Id] = new SceneCandidateBinding
            {
                Candidate = candidate,
                LoadedSceneRootNode = rootNode,
                LoadedSerializedFile = loadedFile,
                CompanionStageFiles = companionFiles
            };
        }

        static bool IsSameSceneRootNode(GameObjectNode candidateRoot, GameObjectNode? activeRoot)
        {
            if (activeRoot == null)
            {
                return false;
            }

            if (ReferenceEquals(candidateRoot, activeRoot))
            {
                return true;
            }

            if (candidateRoot.LazyScene is { } leftLazy && activeRoot.LazyScene is { } rightLazy)
            {
                if (!string.IsNullOrWhiteSpace(leftLazy.ScenePath)
                    && !string.IsNullOrWhiteSpace(rightLazy.ScenePath)
                    && string.Equals(leftLazy.ScenePath, rightLazy.ScenePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(leftLazy.SerializedFileName)
                    && !string.IsNullOrWhiteSpace(rightLazy.SerializedFileName)
                    && string.Equals(leftLazy.SerializedFileName, rightLazy.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // 1. Scene Hierarchy roots (Eager mode, loaded scenes, and unexpanded lazy scene roots).
        for (var i = 0; i < hierarchyRoots.Count; i++)
        {
            var rootNode = hierarchyRoots[i];
            if (rootNode == null)
            {
                continue;
            }

            var isPreselected = IsSameSceneRootNode(rootNode, activeSceneRoot);
            var hasUnhydratedCachedNodes = SceneRootHasUnhydratedCachedNodes(rootNode);
            var hydratedRoots = hasUnhydratedCachedNodes
                ? null
                : SceneGlbExportService.CollectRootGameObjectsFromSceneNode(rootNode);

            // Never register an unhydrated or partially-hydrated SQLite-cached scene root as a
            // LoadedSceneRootNode candidate (which would export 0 or partial roots and shadow the real
            // indexed scene). Carry its LazyScene metadata with rootNode: null so PrepareSelectedScenesForExport
            // cleanly loads 100% of the scene roots via EnsureSceneCandidateSerializedFilesLoaded, or skip it
            // so indexed scene discovery registers the real scene instead.
            if (hasUnhydratedCachedNodes || hydratedRoots == null || hydratedRoots.Count == 0)
            {
                if (rootNode.LazyScene is { } lazyDesc)
                {
                    var lazySfName = lazyDesc.SerializedFileName;
                    IndexedSceneRecord? lazyRich = null;
                    if (!string.IsNullOrWhiteSpace(lazySfName))
                    {
                        richByFileName.TryGetValue(lazySfName, out lazyRich);
                    }

                    var resolvedSfName = !string.IsNullOrWhiteSpace(lazySfName)
                        ? lazySfName
                        : (lazyRich?.EntrySerializedFileName ?? string.Empty);
                    var resolvedOrigPath = !string.IsNullOrWhiteSpace(lazyDesc.OriginalPath)
                        ? lazyDesc.OriginalPath
                        : (lazyRich?.EntryOriginalPath ?? string.Empty);
                    var resolvedScenePath = !string.IsNullOrWhiteSpace(lazyDesc.ScenePath)
                        ? lazyDesc.ScenePath
                        : (lazyRich?.ScenePath ?? resolvedSfName);
                    var resolvedName = !string.IsNullOrWhiteSpace(lazyDesc.Name)
                        ? lazyDesc.Name
                        : (!string.IsNullOrWhiteSpace(lazyRich?.Name) ? lazyRich.Name : rootNode.Name);
                    var (lazyGoCount, lazyRendererCount) = LookupSceneStats(resolvedSfName, resolvedOrigPath);
                    if (lazyGoCount < 0 && lazyDesc.GameObjectCount >= 0)
                    {
                        lazyGoCount = lazyDesc.GameObjectCount;
                    }
                    if (lazyRendererCount < 0 && lazyDesc.RendererCount >= 0)
                    {
                        lazyRendererCount = lazyDesc.RendererCount;
                    }

                    AddCandidate(new SceneExportCandidate
                    {
                        Id = $"lazy:{i}:{lazyDesc.SourceKind}:{resolvedScenePath}:{resolvedSfName}",
                        Name = string.IsNullOrWhiteSpace(resolvedName) ? $"Scene_{i}" : resolvedName,
                        ScenePath = resolvedScenePath,
                        BuildIndex = lazyDesc.BuildIndex >= 0 ? lazyDesc.BuildIndex : (lazyRich?.BuildIndex ?? -1),
                        SourceKind = !string.IsNullOrWhiteSpace(lazyDesc.SourceKind)
                            ? lazyDesc.SourceKind
                            : (lazyRich != null && !string.IsNullOrWhiteSpace(lazyRich.SourceKind) ? lazyRich.SourceKind : "Indexed"),
                        SerializedFileName = resolvedSfName,
                        OriginalPath = resolvedOrigPath,
                        ContainerKey = !string.IsNullOrWhiteSpace(lazyDesc.ContainerKey)
                            ? lazyDesc.ContainerKey
                            : (lazyRich?.ContainerKey ?? string.Empty),
                        IsPreselected = isPreselected,
                        GameObjectCount = lazyGoCount,
                        RendererCount = lazyRendererCount
                    }, rootNode: null, loadedFile: null, fallbackCompanionFiles: lazyDesc.CompanionStageFiles);
                }

                continue;
            }

            var rawName = string.IsNullOrWhiteSpace(rootNode.Name) ? $"Scene_{i}" : rootNode.Name;
            var firstGo = hydratedRoots[0];
            var sf = firstGo?.assetsFile;
            var sfName = sf?.fileName ?? rootNode.LazyScene?.SerializedFileName ?? rawName;
            richByFileName.TryGetValue(sfName, out var rich);

            var displayName = rich != null && !string.IsNullOrWhiteSpace(rich.Name)
                ? rich.Name
                : (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.Name) ? rootNode.LazyScene.Name : rawName);
            var resolvedOrigPath2 = sf?.originalPath ?? rich?.EntryOriginalPath ?? rootNode.LazyScene?.OriginalPath ?? string.Empty;
            var (goCount, rendererCount) = LookupSceneStats(sfName, resolvedOrigPath2, sf);

            AddCandidate(new SceneExportCandidate
            {
                Id = $"loaded:{i}:{sfName}",
                Name = displayName,
                ScenePath = rich?.ScenePath ?? (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.ScenePath) ? rootNode.LazyScene.ScenePath : sfName),
                BuildIndex = rich?.BuildIndex ?? rootNode.LazyScene?.BuildIndex ?? -1,
                SourceKind = rich != null && !string.IsNullOrWhiteSpace(rich.SourceKind)
                    ? rich.SourceKind
                    : (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.SourceKind) ? rootNode.LazyScene.SourceKind : "Loaded"),
                SerializedFileName = sfName,
                OriginalPath = resolvedOrigPath2,
                ContainerKey = rich?.ContainerKey ?? rootNode.LazyScene?.ContainerKey ?? string.Empty,
                IsPreselected = isPreselected,
                GameObjectCount = goCount,
                RendererCount = rendererCount
            }, rootNode: rootNode, loadedFile: sf, fallbackCompanionFiles: rootNode.LazyScene?.CompanionStageFiles);
        }

        // 2. Live Discovered + Persisted SQLite v16 Scenes (BuildSettings, AssetBundle .unity, Addressables SceneProvider, Streamed SceneBundle, Heuristic).
        var hasPreselected = candidates.Any(static c => c.IsPreselected);
        for (var i = 0; i < combinedIndexed.Count; i++)
        {
            var rec = combinedIndexed[i];
            if (rec == null)
            {
                continue;
            }

            var (goCount, rendererCount) = LookupSceneStats(rec.EntrySerializedFileName, rec.EntryOriginalPath);
            var matchActive = !hasPreselected && (IsMatchingActiveSceneRoot(activeSceneRoot, rec)
                || (activeSceneRoot == null
                    && ((!string.IsNullOrWhiteSpace(activePreviewSourceFile)
                            && string.Equals(rec.EntrySerializedFileName, activePreviewSourceFile, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(activePreviewTitle)
                            && string.Equals(rec.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase)))));
            if (matchActive)
            {
                hasPreselected = true;
            }

            AddCandidate(new SceneExportCandidate
            {
                Id = $"indexed:{i}:{rec.SourceKind}:{rec.ScenePath}:{rec.EntrySerializedFileName}",
                Name = string.IsNullOrWhiteSpace(rec.Name) ? rec.EntrySerializedFileName : rec.Name,
                ScenePath = rec.ScenePath,
                BuildIndex = rec.BuildIndex,
                SourceKind = string.IsNullOrWhiteSpace(rec.SourceKind) ? "Indexed" : rec.SourceKind,
                SerializedFileName = rec.EntrySerializedFileName,
                OriginalPath = rec.EntryOriginalPath,
                ContainerKey = rec.ContainerKey,
                IsPreselected = matchActive,
                GameObjectCount = goCount,
                RendererCount = rendererCount
            });
        }

        // 3. Final fallback ONLY when no real Unity scenes exist anywhere (e.g. user directly loaded a single standalone .assets/bundle file).
        if (candidates.Count == 0)
        {
            foreach (var sf in GetLoadedFilesSnapshot())
            {
                if (sf == null || ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
                {
                    continue;
                }

                var hasReader = sf.reader != null;
                var existingPath = TryResolveExistingPath(sf.originalPath) ?? TryResolveExistingPath(sf.fullName);
                if (!hasReader && string.IsNullOrWhiteSpace(existingPath))
                {
                    continue;
                }

                var (goCount, rendererCount) = LookupSceneStats(sf.fileName, existingPath ?? sf.originalPath, sf);
                if (goCount <= 0)
                {
                    continue;
                }

                var name = !string.IsNullOrWhiteSpace(sf.fileName) ? sf.fileName : Path.GetFileNameWithoutExtension(existingPath ?? "Scene");
                AddCandidate(new SceneExportCandidate
                {
                    Id = $"loadedFile:{sf.fileName}",
                    Name = name,
                    ScenePath = sf.fileName ?? string.Empty,
                    BuildIndex = -1,
                    SourceKind = "Loaded",
                    SerializedFileName = sf.fileName ?? string.Empty,
                    OriginalPath = existingPath ?? string.Empty,
                    IsPreselected = false,
                    GameObjectCount = goCount,
                    RendererCount = rendererCount
                }, loadedFile: hasReader ? sf : null);
            }
        }

        // Sort candidates so explicitly preselected Scene Hierarchy roots appear first, followed by scenes with
        // real 3D geometry (RendererCount > 0), unknown (-1), and 0-renderer bootstrap/controller shells at the bottom.
        candidates.Sort(static (a, b) =>
        {
            var pre = (a.IsPreselected ? 0 : 1).CompareTo(b.IsPreselected ? 0 : 1);
            if (pre != 0) return pre;

            static int RankRenderers(int rendererCount) => rendererCount > 0 ? 0 : (rendererCount < 0 ? 1 : 2);
            var rendRank = RankRenderers(a.RendererCount).CompareTo(RankRenderers(b.RendererCount));
            if (rendRank != 0) return rendRank;

            static int RankDebugScene(SceneExportCandidate c)
            {
                var n = c.Name ?? string.Empty;
                var p = c.ScenePath ?? string.Empty;
                return (n.StartsWith("Debug", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("/Debug/", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
            }
            var debugRank = RankDebugScene(a).CompareTo(RankDebugScene(b));
            if (debugRank != 0) return debugRank;

            var hasBuild = (a.BuildIndex >= 0 ? 0 : 1).CompareTo(b.BuildIndex >= 0 ? 0 : 1);
            if (hasBuild != 0) return hasBuild;

            if (a.BuildIndex >= 0 && b.BuildIndex >= 0)
            {
                var buildCmp = a.BuildIndex.CompareTo(b.BuildIndex);
                if (buildCmp != 0) return buildCmp;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return (candidates, bindings);
    }

    private SceneScriptSpawnAnalysisOptions BuildSceneScriptSpawnAnalysisOptions(
        SceneExportOptions exportOpts,
        IReadOnlyList<ParsedAddressablesCatalog>? catalogs,
        string? projectRoot,
        HashSet<ClassIDType> requiredObjectTypes,
        CancellationToken cancellationToken)
    {
        var managedDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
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
        }

        var loadedExtraPrefabBundles = 0;
        const int maxExtraPrefabBundles = 32;
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var materializedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var materializedSerializedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        var loadedPrefabDiskPaths = new HashSet<string>(pathComparer);
        var resolvedFileCache = new Dictionary<string, SerializedFile?>(StringComparer.OrdinalIgnoreCase);
        var externalGoCache = new Dictionary<(string FileName, long PathId), GameObject?>();
        var addressablesPrefabCache = new Dictionary<string, GameObject?>(StringComparer.OrdinalIgnoreCase);

        void MaterializePrefabFileOnce(SerializedFile sf)
        {
            if (sf == null)
            {
                return;
            }

            var alreadyByRef = !materializedSerializedFiles.Add(sf);
            var fileName = sf.fileName ?? string.Empty;
            var alreadyByName = !string.IsNullOrEmpty(fileName) && !materializedFiles.Add(fileName);
            if (alreadyByRef || alreadyByName)
            {
                return;
            }

            MaterializeSceneObjectsForSerializedFile(sf, requiredObjectTypes, cancellationToken);
        }

        SerializedFile? EnsureExternalPrefabFileLoaded(string targetFileName, long targetPathId)
        {
            if (string.IsNullOrWhiteSpace(targetFileName))
            {
                return null;
            }

            if (resolvedFileCache.TryGetValue(targetFileName, out var cachedSf))
            {
                return cachedSf;
            }

            if (assetsManager.TryFindSerializedFile(targetFileName, null, out var existing) && existing?.reader != null)
            {
                resolvedFileCache[targetFileName] = existing;
                return existing;
            }

            // Before loading an unloaded bundle from disk, check the project index to skip non-GameObject/Transform targets.
            if (targetPathId != 0
                && assetsManager.TryFindIndexedAssetByFileNameAndPathId(targetFileName, targetPathId, out _, out var indexedType, out _, out _)
                && indexedType != ClassIDType.UnknownType
                && indexedType != ClassIDType.GameObject
                && indexedType != ClassIDType.Transform
                && indexedType != ClassIDType.RectTransform)
            {
                return null;
            }

            if (loadedExtraPrefabBundles >= maxExtraPrefabBundles)
            {
                return null;
            }

            var diskPath = ResolveSceneDependencyDiskPath(targetFileName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                resolvedFileCache[targetFileName] = null;
                return null;
            }

            try
            {
                AssetsManager.ThrowIfMemoryPressureTooHigh("script-spawn prefab loading");
                var fullDiskPath = Path.GetFullPath(diskPath);
                if (loadedPrefabDiskPaths.Add(fullDiskPath))
                {
                    RemovePendingFileFromProgressiveQueue(fullDiskPath);
                    if (assetsManager.LazyLoading)
                    {
                        assetsManager.LoadFilesForPreview(fullDiskPath, lazyBlockDecompression: true);
                    }
                    else
                    {
                        assetsManager.LoadFilesForPreview(fullDiskPath);
                    }
                    assetsManager.WaitForAssetsFileLoaded(targetFileName, 3000);
                    loadedExtraPrefabBundles++;
                }

                if (assetsManager.TryFindSerializedFile(targetFileName, null, out var loaded) && loaded?.reader != null)
                {
                    resolvedFileCache[targetFileName] = loaded;
                    return loaded;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Script-spawn resolver failed to load '{targetFileName}': {ex.Message}");
            }

            resolvedFileCache[targetFileName] = null;
            return null;
        }

        GameObject? ResolveExternalPrefabGameObject(string targetFileName, long targetPathId)
        {
            if (string.IsNullOrWhiteSpace(targetFileName) || targetPathId == 0)
            {
                return null;
            }

            var lookupKey = (targetFileName.ToLowerInvariant(), targetPathId);
            if (externalGoCache.TryGetValue(lookupKey, out var cachedGo))
            {
                return cachedGo;
            }

            GameObject? resolved = null;
            var sf = EnsureExternalPrefabFileLoaded(targetFileName, targetPathId);
            if (sf != null)
            {
                // Check already-materialized object first.
                if (sf.TryGetObject(targetPathId, out var existingObj) && existingObj != null)
                {
                    if (existingObj is GameObject existingGo)
                    {
                        SceneGlbExportService.EnsureGameObjectComponentsLinked(existingGo);
                        resolved = existingGo;
                    }
                    else if (existingObj is Transform existingTr
                        && existingTr.m_GameObject != null
                        && existingTr.m_GameObject.TryGet(out var existingTrGo)
                        && existingTrGo != null)
                    {
                        SceneGlbExportService.EnsureGameObjectComponentsLinked(existingTrGo);
                        resolved = existingTrGo;
                    }

                    externalGoCache[lookupKey] = resolved;
                    return resolved;
                }

                // Check ObjectInfoDic BEFORE materializing the entire file: only materialize if target is GameObject/Transform!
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
                        if (obj is GameObject go)
                        {
                            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
                            resolved = go;
                        }
                        else if (obj is Transform tr && tr.m_GameObject != null && tr.m_GameObject.TryGet(out var trGo) && trGo != null)
                        {
                            SceneGlbExportService.EnsureGameObjectComponentsLinked(trGo);
                            resolved = trGo;
                        }
                    }
                }
            }

            externalGoCache[lookupKey] = resolved;
            return resolved;
        }

        bool IsBundlePathAlreadyLoaded(string bundlePath)
        {
            var fullPath = Path.GetFullPath(bundlePath);
            if (loadedPrefabDiskPaths.Contains(fullPath))
            {
                return true;
            }

            var loadedSnapshot = GetLoadedFilesSnapshot();
            for (var i = 0; i < loadedSnapshot.Count; i++)
            {
                var sf = loadedSnapshot[i];
                if (sf?.reader != null && (IsSameLazySource(sf.originalPath, fullPath) || IsSameLazySource(sf.fullName, fullPath)))
                {
                    loadedPrefabDiskPaths.Add(fullPath);
                    return true;
                }
            }

            return false;
        }

        GameObject? ResolveAddressablesPrefab(string guid, CatalogAssetEntry entry)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                return null;
            }

            if (addressablesPrefabCache.TryGetValue(guid, out var cachedPrefab))
            {
                return cachedPrefab;
            }

            if (catalogs == null || catalogs.Count == 0)
            {
                addressablesPrefabCache[guid] = null;
                return null;
            }

            if (!AddressablesCatalogDependencyResolver.TryResolveGuidToBundlePaths(
                    catalogs,
                    guid,
                    out var matches,
                    projectRoot)
                || matches.Count == 0)
            {
                addressablesPrefabCache[guid] = null;
                return null;
            }

            var match = matches[0];
            if (string.IsNullOrWhiteSpace(match.PrimaryBundlePath) || !File.Exists(match.PrimaryBundlePath))
            {
                addressablesPrefabCache[guid] = null;
                return null;
            }

            try
            {
                if (!IsBundlePathAlreadyLoaded(match.PrimaryBundlePath))
                {
                    if (loadedExtraPrefabBundles >= maxExtraPrefabBundles)
                    {
                        addressablesPrefabCache[guid] = null;
                        return null;
                    }

                    AssetsManager.ThrowIfMemoryPressureTooHigh("addressables script-spawn prefab loading");
                    var fullPrimary = Path.GetFullPath(match.PrimaryBundlePath);
                    RemovePendingFileFromProgressiveQueue(fullPrimary);
                    if (assetsManager.LazyLoading)
                    {
                        assetsManager.LoadFilesForPreview(fullPrimary, lazyBlockDecompression: true);
                    }
                    else
                    {
                        assetsManager.LoadFilesForPreview(fullPrimary);
                    }
                    loadedPrefabDiskPaths.Add(fullPrimary);
                    loadedExtraPrefabBundles++;
                }

                foreach (var depPath in match.DependencyBundlePaths)
                {
                    if (loadedExtraPrefabBundles >= maxExtraPrefabBundles || string.IsNullOrWhiteSpace(depPath) || !File.Exists(depPath))
                    {
                        break;
                    }

                    if (IsBundlePathAlreadyLoaded(depPath))
                    {
                        continue;
                    }

                    var fullDep = Path.GetFullPath(depPath);
                    RemovePendingFileFromProgressiveQueue(fullDep);
                    if (assetsManager.LazyLoading)
                    {
                        assetsManager.LoadFilesForPreview(fullDep, lazyBlockDecompression: true);
                    }
                    else
                    {
                        assetsManager.LoadFilesForPreview(fullDep);
                    }
                    loadedPrefabDiskPaths.Add(fullDep);
                    loadedExtraPrefabBundles++;
                }

                var bundleFiles = GetLoadedFilesSnapshot()
                    .Where(sf => sf?.reader != null
                        && (IsSameLazySource(sf.originalPath, match.PrimaryBundlePath) || IsSameLazySource(sf.fullName, match.PrimaryBundlePath)))
                    .ToList();

                foreach (var sf in bundleFiles)
                {
                    MaterializePrefabFileOnce(sf);
                }

                // Try matching AssetBundle.m_Container by entry.InternalId or PrimaryKey first.
                foreach (var sf in bundleFiles)
                {
                    AssetStudio.Object[] objs;
                    lock (sf)
                    {
                        objs = sf.Objects.ToArray();
                    }

                    foreach (var obj in objs)
                    {
                        if (obj is AssetBundle ab && ab.m_Container != null)
                        {
                            foreach (var containerEntry in ab.m_Container)
                            {
                                if (string.Equals(containerEntry.Key, entry.InternalId, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(containerEntry.Key, entry.PrimaryKey, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (containerEntry.Value?.asset != null
                                        && containerEntry.Value.asset.TryGet(out var targetObj)
                                        && targetObj is GameObject prefabGo)
                                    {
                                        SceneGlbExportService.EnsureGameObjectComponentsLinked(prefabGo);
                                        addressablesPrefabCache[guid] = prefabGo;
                                        return prefabGo;
                                    }
                                }
                            }
                        }
                    }
                }

                // Fallback to the first root GameObject in the prefab bundle.
                var roots = SceneGlbExportService.CollectRootGameObjectsWithInactiveFallback(bundleFiles, out _);
                var fallbackRoot = roots.FirstOrDefault();
                addressablesPrefabCache[guid] = fallbackRoot;
                return fallbackRoot;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Addressables script-spawn prefab resolver failed for GUID '{guid}': {ex.Message}");
                addressablesPrefabCache[guid] = null;
                return null;
            }
        }

        return new SceneScriptSpawnAnalysisOptions
        {
            IncludeInactiveGameObjects = exportOpts.IncludeInactive,
            MaxSpawnedInstances = exportOpts.MaxScriptSpawnInstances,
            EnableMonoIlConfidenceBoost = managedDirs.Count > 0,
            AddressablesCatalogs = catalogs,
            ManagedAssemblySearchDirectories = managedDirs,
            AssemblyLoader = assemblyLoader,
            ExternalGameObjectResolver = ResolveExternalPrefabGameObject,
            AddressablesPrefabResolver = ResolveAddressablesPrefab
        };
    }

    private readonly record struct SceneDependencyDiskPathCacheEntry(
        string? DiskPath,
        int IndexCountAtNegative,
        int LazyMapCountAtNegative,
        int LoadedFileCountAtNegative,
        int ScanFileCountAtNegative);

    private readonly ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry> _sceneDependencyDiskPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sceneDependencyDiskPathCacheResetLock = new();
    private string _sceneDependencyDiskPathCacheRoot = string.Empty;
    private ProjectScanResult? _sceneDependencyCachedScan;
    private string? _sceneDependencyCachedFolderSignature;

    private string? ResolveSceneDependencyDiskPath(string serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        string currentRoot = assetsManager.ProjectRoot ?? string.Empty;
        if (!string.Equals(Volatile.Read(ref _sceneDependencyDiskPathCacheRoot), currentRoot, StringComparison.OrdinalIgnoreCase))
        {
            lock (_sceneDependencyDiskPathCacheResetLock)
            {
                if (!string.Equals(_sceneDependencyDiskPathCacheRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
                {
                    _sceneDependencyDiskPathCache.Clear();
                    _sceneDependencyDiskPathCacheRoot = currentRoot;
                    _sceneDependencyCachedScan = null;
                    _sceneDependencyCachedFolderSignature = null;
                }
            }
        }

        string trimmed = serializedFileName.Trim();
        int currentIndexCount = assetsManager.ProjectIndex.Count;
        int currentLazyMapCount = lazySourcePathBySerializedFile.Count;
        int currentLoadedFileCount;
        lock (assetsManager.loadLock)
        {
            currentLoadedFileCount = assetsManager.assetsFileList.Count;
        }
        var currentScan = currentScanResult;
        int currentScanFileCount = currentScan?.Files.Count ?? -1;

        if (TryGetCachedSceneDependencyDiskPath(trimmed, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount, out string? cachedPath))
        {
            return cachedPath;
        }

        var candidates = BuildSceneDependencyLookupCandidates(trimmed, out string leaf);
        if (!string.IsNullOrEmpty(leaf)
            && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCachedSceneDependencyDiskPath(leaf, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount, out cachedPath))
        {
            StoreSceneDependencyDiskPathCache(trimmed, cachedPath, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
            return cachedPath;
        }

        string? resolved = ResolveSceneDependencyDiskPathUncached(trimmed, leaf, candidates, currentRoot);
        StoreSceneDependencyDiskPathCache(trimmed, resolved, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
        if (!string.IsNullOrEmpty(leaf) && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            StoreSceneDependencyDiskPathCache(leaf, resolved, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
        }

        return resolved;
    }

    private bool TryGetCachedSceneDependencyDiskPath(
        string key,
        int currentIndexCount,
        int currentLazyMapCount,
        int currentLoadedFileCount,
        int currentScanFileCount,
        out string? diskPath)
    {
        if (_sceneDependencyDiskPathCache.TryGetValue(key, out var entry))
        {
            if (!string.IsNullOrEmpty(entry.DiskPath))
            {
                diskPath = entry.DiskPath;
                return true;
            }

            // Never trust a negative cache hit if project scan/indexing is still running or index/maps grew.
            if (currentScanFileCount > 0
                && !isBuildingAssetStructures
                && !isBuildingLazyConnections
                && entry.IndexCountAtNegative == currentIndexCount
                && entry.LazyMapCountAtNegative == currentLazyMapCount
                && entry.LoadedFileCountAtNegative == currentLoadedFileCount
                && entry.ScanFileCountAtNegative == currentScanFileCount)
            {
                diskPath = null;
                return true;
            }
        }

        diskPath = null;
        return false;
    }

    private void StoreSceneDependencyDiskPathCache(
        string key,
        string? diskPath,
        int currentIndexCount,
        int currentLazyMapCount,
        int currentLoadedFileCount,
        int currentScanFileCount)
    {
        if (!string.IsNullOrEmpty(diskPath))
        {
            _sceneDependencyDiskPathCache[key] = new SceneDependencyDiskPathCacheEntry(diskPath, 0, 0, 0, 0);
            return;
        }

        if (currentScanFileCount <= 0 || isBuildingAssetStructures || isBuildingLazyConnections)
        {
            return;
        }

        _sceneDependencyDiskPathCache[key] = new SceneDependencyDiskPathCacheEntry(
            null,
            currentIndexCount,
            currentLazyMapCount,
            currentLoadedFileCount,
            currentScanFileCount);
    }

    private string? ResolveSceneDependencyDiskPathUncached(
        string trimmed,
        string leaf,
        List<string> candidates,
        string projectRoot)
    {
        var direct = TryResolveExistingPath(trimmed);
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (lazySourcePathBySerializedFile.TryGetValue(candidate, out var mapped))
            {
                direct = TryResolveExistingPath(mapped);
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }
            }
        }

        if (!string.IsNullOrEmpty(projectRoot))
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (candidate.IndexOf(':') >= 0)
                {
                    continue;
                }

                direct = TryResolveExistingPath(Path.Combine(projectRoot, candidate));
                if (!string.IsNullOrEmpty(direct))
                {
                    RememberLazySourcePathForSerializedFile(leaf, direct);
                    return direct;
                }
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(candidate))
            {
                string? indexedPath = ResolveLazyHandleSourcePath(handle);
                if (!string.IsNullOrWhiteSpace(indexedPath) && File.Exists(indexedPath))
                {
                    RememberLazySourcePathForSerializedFile(leaf, indexedPath);
                    return indexedPath;
                }
            }
        }

        var scan = currentScanResult;
        if (scan != null)
        {
            string? cacheFolder = GetCurrentCacheFolderPath();
            if (!string.IsNullOrWhiteSpace(cacheFolder))
            {
                string? signature = GetCachedSceneDependencyFolderSignature(scan);
                if (!string.IsNullOrWhiteSpace(signature))
                {
                    var sqlitePaths = _sqliteCache.GetSourceFilePathsByNames(cacheFolder, signature, candidates);
                    foreach (var kvp in sqlitePaths)
                    {
                        string? resolvedFromSqlite = TryResolveExistingPath(kvp.Value);
                        if (!string.IsNullOrEmpty(resolvedFromSqlite))
                        {
                            RememberLazySourcePathForSerializedFile(leaf, resolvedFromSqlite);
                            return resolvedFromSqlite;
                        }
                    }
                }
            }
        }

        if (IsBuiltInUnityVirtualResourceName(leaf) && !string.IsNullOrEmpty(projectRoot) && Directory.Exists(projectRoot))
        {
            direct = TryResolveExistingPath(Path.Combine(projectRoot, "Resources", leaf));
            if (!string.IsNullOrEmpty(direct))
            {
                RememberLazySourcePathForSerializedFile(leaf, direct);
                return direct;
            }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(projectRoot, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    direct = TryResolveExistingPath(Path.Combine(subDir, "Resources", leaf));
                    if (!string.IsNullOrEmpty(direct))
                    {
                        RememberLazySourcePathForSerializedFile(leaf, direct);
                        return direct;
                    }
                }
            }
            catch
            {
            }
        }

        // When currentScanResult already scanned the project folder, every file on disk is already registered
        // in lazySourcePathBySerializedFile by filename, so avoid recursive directory scans across 19,000+ bundles.
        bool skipRecursiveScan = IsBuiltInUnityVirtualResourceName(leaf)
            || (scan != null && scan.Files.Count > 0);
        if (!skipRecursiveScan && !string.IsNullOrEmpty(leaf))
        {
            string? found = FindSourceFileByNameInProjectRoot(leaf);
            if (!string.IsNullOrEmpty(found))
            {
                RememberLazySourcePathForSerializedFile(leaf, found);
                return found;
            }
        }

        return null;
    }

    private string? GetCachedSceneDependencyFolderSignature(ProjectScanResult scan)
    {
        if (ReferenceEquals(Volatile.Read(ref _sceneDependencyCachedScan), scan))
        {
            return Volatile.Read(ref _sceneDependencyCachedFolderSignature);
        }

        string signature = _sqliteCache.GetFolderSignature(scan);
        lock (_sceneDependencyDiskPathCacheResetLock)
        {
            _sceneDependencyCachedScan = scan;
            _sceneDependencyCachedFolderSignature = signature;
        }
        return signature;
    }

    private static List<string> BuildSceneDependencyLookupCandidates(string trimmed, out string leaf)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(4);

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                list.Add(value);
            }
        }

        Add(trimmed);

        string normalized = trimmed.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
            Add(normalized);
        }

        int lastSlash = normalized.LastIndexOf('/');
        leaf = lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
        Add(leaf);

        // AssetIndexArena indexes serialized file names with StringComparer.Ordinal; Unity m_Externals
        // often uses lowercase "cab-..." while bundle entries are canonical uppercase "CAB-...".
        if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
            && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
        {
            Add("CAB-" + leaf[4..]);
        }

        return list;
    }

    private static bool IsBuiltInUnityVirtualResourceName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (string.Equals(name, "unity default resources", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tuanjie default resources", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tuanjie_builtin_extra", StringComparison.OrdinalIgnoreCase));

    private List<SerializedFile> EnsureSceneCandidateSerializedFilesLoaded(SceneCandidateBinding binding, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var loaded = FindMatchingLoadedSerializedFiles(binding);
        if (loaded.Count > 0 && loaded.Any(SerializedFileContainsGameObjects))
        {
            return loaded;
        }

        var srcPath = TryResolveExistingPath(binding.Candidate.OriginalPath)
            ?? ResolveSceneDependencyDiskPath(binding.Candidate.SerializedFileName);

        if (!string.IsNullOrWhiteSpace(srcPath) && File.Exists(srcPath))
        {
            RemovePendingFileFromProgressiveQueue(srcPath);
            if (assetsManager.LazyLoading)
            {
                assetsManager.LoadFilesForPreview(srcPath, lazyBlockDecompression: true);
            }
            else
            {
                assetsManager.LoadFilesForPreview(srcPath);
            }
            if (!string.IsNullOrWhiteSpace(binding.Candidate.SerializedFileName))
            {
                assetsManager.WaitForAssetsFileLoaded(binding.Candidate.SerializedFileName, 5000);
            }

            loaded = FindMatchingLoadedSerializedFiles(binding, resolvedDiskPath: srcPath);
        }

        return loaded;
    }

    private static bool SerializedFileContainsGameObjects(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (var i = 0; i < sf.m_Objects.Count; i++)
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
        if (sf?.m_Objects == null)
        {
            return false;
        }

        for (var i = 0; i < sf.m_Objects.Count; i++)
        {
            var info = sf.m_Objects[i];
            if (info != null && info.classID == (int)ClassIDType.RenderSettings)
            {
                return true;
            }
        }

        return false;
    }

    private List<SerializedFile> FindMatchingLoadedSerializedFiles(SceneCandidateBinding binding, string? resolvedDiskPath = null)
    {
        if (binding.LoadedSerializedFile?.reader != null)
        {
            return new List<SerializedFile> { binding.LoadedSerializedFile };
        }

        var sourcePath = !string.IsNullOrWhiteSpace(resolvedDiskPath) ? resolvedDiskPath : binding.Candidate.OriginalPath;
        var sfName = binding.Candidate.SerializedFileName;
        var snapshot = GetLoadedFilesSnapshot();

        SerializedFile? TryMatchExactSceneCabFromAssetBundle(IReadOnlyList<SerializedFile> bundleFiles)
        {
            if (bundleFiles.Count <= 1)
            {
                return null;
            }

            var wantedPath = binding.Candidate.ScenePath?.Trim().Replace('\\', '/') ?? string.Empty;
            var wantedKey = binding.Candidate.ContainerKey?.Trim().Replace('\\', '/') ?? string.Empty;
            var wantedLeaf = BuildSettings.ExtractSceneDisplayName(!string.IsNullOrEmpty(wantedPath) ? wantedPath : wantedKey);
            if (wantedPath.Length == 0 && wantedKey.Length == 0 && string.IsNullOrWhiteSpace(wantedLeaf))
            {
                return null;
            }

            var abTypeSet = new HashSet<ClassIDType> { ClassIDType.AssetBundle };
            for (var i = 0; i < bundleFiles.Count; i++)
            {
                var bsf = bundleFiles[i];
                if (bsf?.reader == null)
                {
                    continue;
                }

                SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, bsf, abTypeSet);
                AssetStudio.Object[] objs;
                lock (bsf)
                {
                    objs = bsf.Objects != null ? bsf.Objects.ToArray() : Array.Empty<AssetStudio.Object>();
                }

                for (var o = 0; o < objs.Length; o++)
                {
                    if (objs[o] is not AssetBundle ab || ab.m_SceneHashes == null || ab.m_SceneHashes.Length == 0)
                    {
                        continue;
                    }

                    for (var h = 0; h < ab.m_SceneHashes.Length; h++)
                    {
                        var hashKey = ab.m_SceneHashes[h].Key?.Trim().Replace('\\', '/') ?? string.Empty;
                        var cabName = ab.m_SceneHashes[h].Value;
                        if (string.IsNullOrWhiteSpace(hashKey) || string.IsNullOrWhiteSpace(cabName))
                        {
                            continue;
                        }

                        var hashLeaf = BuildSettings.ExtractSceneDisplayName(hashKey);
                        if ((wantedPath.Length > 0 && string.Equals(hashKey, wantedPath, StringComparison.OrdinalIgnoreCase))
                            || (wantedKey.Length > 0 && string.Equals(hashKey, wantedKey, StringComparison.OrdinalIgnoreCase))
                            || (!string.IsNullOrWhiteSpace(wantedLeaf) && string.Equals(hashLeaf, wantedLeaf, StringComparison.OrdinalIgnoreCase)))
                        {
                            var exactCab = bundleFiles.FirstOrDefault(sf =>
                                sf?.reader != null && string.Equals(sf.fileName, cabName, StringComparison.OrdinalIgnoreCase));
                            if (exactCab != null)
                            {
                                return exactCab;
                            }
                        }
                    }
                }
            }

            return null;
        }

        List<SerializedFile> PreferSceneFilesInSameBundle(SerializedFile matched)
        {
            var bundlePath = !string.IsNullOrWhiteSpace(sourcePath)
                ? sourcePath
                : (!string.IsNullOrWhiteSpace(matched.originalPath) ? matched.originalPath : matched.fullName);

            if (!string.IsNullOrWhiteSpace(bundlePath)
                && (ProjectLoadingService.IsSharedAssetsCompanionName(matched.fileName) || !SerializedFileContainsGameObjects(matched)))
            {
                var allInBundle = snapshot
                    .Where(sf => sf?.reader != null
                        && (IsSameLazySource(sf.originalPath, bundlePath) || IsSameLazySource(sf.fullName, bundlePath)))
                    .ToList();

                var exactFromHashes = TryMatchExactSceneCabFromAssetBundle(allInBundle);
                if (exactFromHashes != null)
                {
                    return new List<SerializedFile> { exactFromHashes };
                }

                var siblings = allInBundle.Where(sf => !ReferenceEquals(sf, matched)).ToList();

                var renderSettingsSiblings = siblings
                    .Where(static sf => SerializedFileContainsRenderSettings(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
                    .ToList();
                if (renderSettingsSiblings.Count > 0)
                {
                    return renderSettingsSiblings;
                }

                var goSiblings = siblings
                    .Where(static sf => SerializedFileContainsGameObjects(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
                    .ToList();
                if (goSiblings.Count > 0)
                {
                    return goSiblings;
                }
            }

            return new List<SerializedFile> { matched };
        }

        if (!string.IsNullOrWhiteSpace(sfName))
        {
            var exactMatch = snapshot.FirstOrDefault(sf =>
                sf?.reader != null
                && string.Equals(sf.fileName, sfName, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(sourcePath)
                    || IsSameLazySource(sf.originalPath, sourcePath)
                    || IsSameLazySource(sf.fullName, sourcePath)));
            if (exactMatch != null)
            {
                return PreferSceneFilesInSameBundle(exactMatch);
            }

            var nameMatch = snapshot.FirstOrDefault(sf =>
                sf?.reader != null
                && string.Equals(sf.fileName, sfName, StringComparison.OrdinalIgnoreCase));
            if (nameMatch != null)
            {
                return PreferSceneFilesInSameBundle(nameMatch);
            }
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var byPath = snapshot
                .Where(sf => sf?.reader != null
                    && (IsSameLazySource(sf.originalPath, sourcePath)
                        || IsSameLazySource(sf.fullName, sourcePath)))
                .ToList();

            var exactFromHashes = TryMatchExactSceneCabFromAssetBundle(byPath);
            if (exactFromHashes != null)
            {
                return new List<SerializedFile> { exactFromHashes };
            }

            var withRenderSettings = byPath
                .Where(static sf => SerializedFileContainsRenderSettings(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
                .ToList();
            if (withRenderSettings.Count > 0)
            {
                return withRenderSettings;
            }

            var withGameObjects = byPath
                .Where(static sf => SerializedFileContainsGameObjects(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
                .ToList();
            if (withGameObjects.Count > 0)
            {
                return withGameObjects;
            }

            return byPath;
        }

        return new List<SerializedFile>();
    }

    private List<string> DiscoverStagePresetsForCompanionFiles(
        string? sceneName,
        string? scenePath,
        IReadOnlyList<(string SerializedFileName, string OriginalPath)> companionFiles)
    {
        var presets = new List<string>();
        var stageStem = ProjectLoadingService.ExtractSceneStageStem(sceneName, scenePath);
        if (stageStem.Length < 6 || companionFiles == null || companionFiles.Count == 0)
        {
            return presets;
        }

        var prefix = stageStem + "_";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < companionFiles.Count; i++)
        {
            var sfName = companionFiles[i].SerializedFileName;
            if (string.IsNullOrWhiteSpace(sfName))
            {
                continue;
            }

            foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(sfName))
            {
                if (handle == null || handle.Type != ClassIDType.MonoBehaviour || string.IsNullOrWhiteSpace(handle.Name))
                {
                    continue;
                }

                if (!handle.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var suffix = handle.Name.Substring(prefix.Length).Trim();
                if (!string.IsNullOrEmpty(suffix) && seen.Add(suffix))
                {
                    presets.Add(suffix);
                }
            }
        }

        presets.Sort(static (a, b) =>
        {
            var cmp = SceneGlbExportService.ScoreStagePresetName(b).CompareTo(SceneGlbExportService.ScoreStagePresetName(a));
            return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        return presets;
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
        var binary = !outputPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase);
        return new SceneGlbExportOptions
        {
            OutputPath = outputPath,
            SceneName = sceneName,
            ScenePath = scenePath ?? string.Empty,
            BuildIndex = buildIndex,
            IncludeInactive = includeInactive,
            SkipDisabledRenderers = true,
            LodMode = _lastSceneExportOptions.LodMode,
            ExportCamerasAndLights = _lastSceneExportOptions.ExportCamerasAndLights,
            HideAuxiliaryAndShadowOnlyRenderers = _lastSceneExportOptions.HideAuxiliaryAndShadowOnlyRenderers,
            PreferredStagePresetName = _lastSceneExportOptions.PreferredStagePresetName,
            ResolveStaticScriptSpawns = false,
            WriteManifest = _lastSceneExportOptions.WriteManifest,
            IncludeAnimations = exportOptions.ExportAnimations,
            ExportSkins = exportOptions.ExportSkins,
            ExportBlendShape = exportOptions.ExportBlendShape,
            EnableInstancing = true,
            ScaleFactor = (float)exportOptions.ScaleFactor,
            ImageFormat = exportOptions.ConvertTextureFormat,
            Binary = binary,
            ResolvedDependencies = resolvedDependencies,
            MissingDependencies = missingDependencies,
            SceneSerializedFiles = sceneSerializedFiles,
            OnConversionCompleted = onConversionCompleted
        };
    }

    private void MaterializeSceneObjectsForSerializedFile(
        SerializedFile sourceFile,
        HashSet<ClassIDType> objectTypes,
        CancellationToken cancellationToken)
    {
        if (sourceFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, sourceFile, objectTypes, cancellationToken);
    }

    private sealed class DemandDrivenRefKeyComparer : IEqualityComparer<(string FileName, long PathId)>
    {
        public static readonly DemandDrivenRefKeyComparer Instance = new();

        public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y)
            => x.PathId == y.PathId && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string FileName, long PathId) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId);
    }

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
        CancellationToken cancellationToken)
    {
        var result = new SceneDependencyClosureResult();
        if (seedFiles == null || seedFiles.Count == 0)
        {
            return result;
        }

        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var effectiveBudget = Math.Max(0, maxAdditionalFiles);
        var validSeeds = seedFiles.Where(static sf => sf != null).Distinct().ToList();
        if (validSeeds.Count == 0)
        {
            return result;
        }

        var seedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedDiskPaths = new HashSet<string>(pathComparer);
        var initialDiskPaths = new List<string>();
        var searchDirectories = new HashSet<string>(pathComparer);
        var trackedFilesSet = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        var resolvedDepsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingDepsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var externalPathHints = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var newlyLoadedDiskFiles = 0;

        static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        static bool IsStreamingSidecar(string name)
            => name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);

        void TrackLoadedFile(SerializedFile sf, bool isSeed)
        {
            if (sf == null)
            {
                return;
            }

            if (trackedFilesSet.Add(sf))
            {
                result.AllLoadedFiles.Add(sf);
            }

            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                loadedFileNames.Add(sf.fileName);
                if (isSeed)
                {
                    seedFileNames.Add(sf.fileName);
                }
                else if (!seedFileNames.Contains(sf.fileName))
                {
                    resolvedDepsSet.Add(sf.fileName);
                }
            }

            var diskPath = TryResolveExistingPath(sf.originalPath) ?? TryResolveExistingPath(sf.fullName);
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                var full = SafeFullPath(diskPath);
                loadedDiskPaths.Add(full);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    searchDirectories.Add(dir);
                }
            }
        }

        var loadedFilesByName = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        void RefreshLoadedFilesIndex()
        {
            var snapshot = assetsManager.SnapshotAssetsFiles();
            for (var i = 0; i < snapshot.Length; i++)
            {
                var sf = snapshot[i];
                if (sf?.reader != null && !string.IsNullOrWhiteSpace(sf.fileName))
                {
                    loadedFilesByName[sf.fileName] = sf;
                }
            }
        }

        RefreshLoadedFilesIndex();

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            searchDirectories.Add(SafeFullPath(projectRoot));
        }

        foreach (var seed in validSeeds)
        {
            TrackLoadedFile(seed, isSeed: true);
            if (!string.IsNullOrWhiteSpace(seed.fileName))
            {
                loadedFilesByName[seed.fileName] = seed;
            }
            var seedDisk = TryResolveExistingPath(seed.originalPath) ?? TryResolveExistingPath(seed.fullName);
            if (!string.IsNullOrWhiteSpace(seedDisk))
            {
                initialDiskPaths.Add(SafeFullPath(seedDisk));
            }
        }

        string? TryFindBuiltInOrSiblingPath(string externalLeaf, string? externalPathName)
        {
            foreach (var dir in searchDirectories)
            {
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                var direct = TryResolveExistingPath(Path.Combine(dir, externalLeaf));
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }

                if (IsBuiltInUnityVirtualResourceName(externalLeaf))
                {
                    var directResources = TryResolveExistingPath(Path.Combine(dir, "Resources", externalLeaf));
                    if (!string.IsNullOrEmpty(directResources))
                    {
                        return directResources;
                    }

                    try
                    {
                        if (Directory.Exists(dir))
                        {
                            foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                            {
                                var dataResources = TryResolveExistingPath(Path.Combine(dataDir, "Resources", externalLeaf));
                                if (!string.IsNullOrEmpty(dataResources))
                                {
                                    return dataResources;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        var parent = Directory.GetParent(dir);
                        for (var depth = 0; depth < 4 && parent != null; depth++, parent = parent.Parent)
                        {
                            var ancestorResources = TryResolveExistingPath(Path.Combine(parent.FullName, "Resources", externalLeaf));
                            if (!string.IsNullOrEmpty(ancestorResources))
                            {
                                return ancestorResources;
                            }
                        }
                    }
                    catch
                    {
                    }
                }
                else
                {
                    try
                    {
                        if (Directory.Exists(dir))
                        {
                            foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                            {
                                var inDataDir = TryResolveExistingPath(Path.Combine(dataDir, externalLeaf));
                                if (!string.IsNullOrEmpty(inDataDir))
                                {
                                    return inDataDir;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(externalPathName))
            {
                var directPath = TryResolveExistingPath(externalPathName);
                if (!string.IsNullOrEmpty(directPath))
                {
                    return directPath;
                }
            }

            return null;
        }

        void EnsureExternalFilesLoaded(IEnumerable<string> requestedFileNames)
        {
            var toResolve = new List<string>();
            var seenRequested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawName in requestedFileNames)
            {
                if (string.IsNullOrWhiteSpace(rawName) || IsStreamingSidecar(rawName) || !seenRequested.Add(rawName))
                {
                    continue;
                }

                if (loadedFilesByName.TryGetValue(rawName, out var alreadyInRam))
                {
                    TrackLoadedFile(alreadyInRam, isSeed: false);
                    continue;
                }

                toResolve.Add(rawName);
            }

            if (toResolve.Count == 0)
            {
                return;
            }

            // Batch-query SQLite once for all unresolved CAB names in this wave.
            Dictionary<string, string>? sqliteBatchPaths = null;
            if (_sqliteCache != null
                && !string.IsNullOrWhiteSpace(cacheFolder)
                && !string.IsNullOrWhiteSpace(cacheSignature))
            {
                var queryCandidates = new List<string>(toResolve.Count * 2);
                for (var i = 0; i < toResolve.Count; i++)
                {
                    var name = toResolve[i];
                    queryCandidates.Add(name);
                    if (name.StartsWith("cab-", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("CAB-", StringComparison.Ordinal))
                    {
                        queryCandidates.Add("CAB-" + name[4..]);
                    }
                }
                sqliteBatchPaths = _sqliteCache.GetSourceFilePathsByNames(cacheFolder, cacheSignature, queryCandidates);
            }

            // Map each needed CAB -> distinct physical disk bundle path so multi-CAB bundles load at most once.
            var diskPathToNames = new Dictionary<string, List<string>>(pathComparer);
            for (var i = 0; i < toResolve.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var extName = toResolve[i];
                var isBuiltIn = IsBuiltInUnityVirtualResourceName(extName);
                externalPathHints.TryGetValue(extName, out var extPathHint);

                string? diskPath = null;
                if (sqliteBatchPaths != null)
                {
                    if (sqliteBatchPaths.TryGetValue(extName, out var fromSqlite) && File.Exists(fromSqlite))
                    {
                        diskPath = fromSqlite;
                    }
                    else if (extName.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
                        && sqliteBatchPaths.TryGetValue("CAB-" + extName[4..], out var fromSqliteUpper)
                        && File.Exists(fromSqliteUpper))
                    {
                        diskPath = fromSqliteUpper;
                    }
                }

                diskPath ??= ResolveSceneDependencyDiskPath(extName);
                if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(extPathHint))
                {
                    var altLeaf = SceneGlbExportService.NormalizeExternalLeafName(extPathHint);
                    if (!string.IsNullOrEmpty(altLeaf) && !string.Equals(altLeaf, extName, StringComparison.OrdinalIgnoreCase))
                    {
                        diskPath = ResolveSceneDependencyDiskPath(altLeaf);
                    }
                }
                diskPath ??= TryFindBuiltInOrSiblingPath(extName, extPathHint);

                if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
                {
                    if (!isBuiltIn)
                    {
                        missingDepsSet.Add(extName);
                    }
                    continue;
                }

                var fullDiskPath = SafeFullPath(diskPath);
                if (loadedDiskPaths.Contains(fullDiskPath))
                {
                    RefreshLoadedFilesIndex();
                    if (loadedFilesByName.TryGetValue(extName, out var loadedAlready))
                    {
                        TrackLoadedFile(loadedAlready, isSeed: false);
                    }
                    continue;
                }

                if (!diskPathToNames.TryGetValue(fullDiskPath, out var names))
                {
                    names = new List<string>(2);
                    diskPathToNames[fullDiskPath] = names;
                }
                names.Add(extName);
            }

            if (diskPathToNames.Count == 0)
            {
                return;
            }

            foreach (var kvp in diskPathToNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullDiskPath = kvp.Key;
                var expectedNames = kvp.Value;

                if (loadedDiskPaths.Contains(fullDiskPath))
                {
                    continue;
                }

                if (newlyLoadedDiskFiles >= effectiveBudget)
                {
                    foreach (var missed in expectedNames)
                    {
                        if (!IsBuiltInUnityVirtualResourceName(missed))
                        {
                            missingDepsSet.Add(missed);
                        }
                    }
                    continue;
                }

                try
                {
                    AssetsManager.ThrowIfMemoryPressureTooHigh("demand-driven scene dependency loading");
                }
                catch (MemoryPressureException)
                {
                    foreach (var missed in expectedNames)
                    {
                        if (!IsBuiltInUnityVirtualResourceName(missed))
                        {
                            missingDepsSet.Add(missed);
                        }
                    }
                    break;
                }

                try
                {
                    RemovePendingFileFromProgressiveQueue(fullDiskPath);
                    if (assetsManager.LazyLoading)
                    {
                        assetsManager.LoadFilesForPreview(fullDiskPath, lazyBlockDecompression: true);
                    }
                    else
                    {
                        assetsManager.LoadFiles(fullDiskPath);
                    }

                    if (expectedNames.Count > 0 && !string.IsNullOrWhiteSpace(expectedNames[0]))
                    {
                        assetsManager.WaitForAssetsFileLoaded(expectedNames[0], 3000);
                    }

                    newlyLoadedDiskFiles++;
                    loadedDiskPaths.Add(fullDiskPath);

                    var dir = Path.GetDirectoryName(fullDiskPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        searchDirectories.Add(dir);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Scene export could not load dependency '{Path.GetFileName(fullDiskPath)}': {ex.Message}");
                    foreach (var missed in expectedNames)
                    {
                        if (!IsBuiltInUnityVirtualResourceName(missed))
                        {
                            missingDepsSet.Add(missed);
                        }
                    }
                }
            }

            RefreshLoadedFilesIndex();
            foreach (var kvp in diskPathToNames)
            {
                foreach (var extName in kvp.Value)
                {
                    if (loadedFilesByName.TryGetValue(extName, out var loadedSf))
                    {
                        TrackLoadedFile(loadedSf, isSeed: false);
                        missingDepsSet.Remove(extName);
                    }
                }
            }
        }

        void TryAddPPtrRef(SerializedFile? ownerFile, int fileId, long pathId, HashSet<(string FileName, long PathId)> target)
        {
            if (ownerFile == null || pathId == 0 || fileId < 0)
            {
                return;
            }

            if (fileId == 0)
            {
                if (!string.IsNullOrWhiteSpace(ownerFile.fileName))
                {
                    target.Add((ownerFile.fileName, pathId));
                }
                return;
            }

            var externals = ownerFile.m_Externals;
            if (externals == null || fileId - 1 >= externals.Count)
            {
                return;
            }

            var ext = externals[fileId - 1];
            if (ext == null)
            {
                return;
            }

            var leaf = SceneGlbExportService.NormalizeExternalLeafName(
                !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
            if (string.IsNullOrWhiteSpace(leaf) || IsStreamingSidecar(leaf))
            {
                return;
            }

            target.Add((leaf, pathId));
            if (!string.IsNullOrWhiteSpace(ext.pathName))
            {
                externalPathHints.TryAdd(leaf, ext.pathName);
            }
        }

        static List<AssetStudio.Object> SnapshotMaterializedObjects(SerializedFile sf)
        {
            var list = new List<AssetStudio.Object>();
            var infos = sf.m_Objects;
            if (infos != null && infos.Count > 0)
            {
                for (var i = 0; i < infos.Count; i++)
                {
                    var info = infos[i];
                    if (info != null && sf.TryGetObject(info.m_PathID, out var obj) && obj != null)
                    {
                        list.Add(obj);
                    }
                }
                return list;
            }

            lock (sf)
            {
                if (sf.Objects != null)
                {
                    list.AddRange(sf.Objects);
                }
            }
            return list;
        }

        Dictionary<string, List<long>> GroupByFileName(IEnumerable<(string FileName, long PathId)> refs)
        {
            var grouped = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (fileName, pathId) in refs)
            {
                if (string.IsNullOrWhiteSpace(fileName) || pathId == 0)
                {
                    continue;
                }

                if (!grouped.TryGetValue(fileName, out var list))
                {
                    list = new List<long>();
                    grouped[fileName] = list;
                }
                list.Add(pathId);
            }
            return grouped;
        }

        // Phase 1: Materialize ONLY scene-file graph & component types on seed files.
        var labelText = string.IsNullOrWhiteSpace(displayLabel) ? "scene" : $"'{displayLabel}'";
        reportProgress?.Invoke(8, $"Materializing scene graph for {labelText}...");

        var sceneGraphTypes = new HashSet<ClassIDType>
        {
            ClassIDType.GameObject,
            ClassIDType.Transform,
            ClassIDType.RectTransform,
            ClassIDType.MeshFilter,
            ClassIDType.MeshRenderer,
            ClassIDType.SkinnedMeshRenderer,
            ClassIDType.SpriteRenderer,
            ClassIDType.LODGroup,
            ClassIDType.Terrain,
            ClassIDType.Animator,
            ClassIDType.Animation,
            ClassIDType.RenderSettings,
            ClassIDType.LightmapSettings
        };

        if (requiredObjectTypes.Contains(ClassIDType.Camera))
        {
            sceneGraphTypes.Add(ClassIDType.Camera);
        }
        if (requiredObjectTypes.Contains(ClassIDType.Light))
        {
            sceneGraphTypes.Add(ClassIDType.Light);
        }
        if (includeColliders)
        {
            sceneGraphTypes.Add(ClassIDType.BoxCollider);
            sceneGraphTypes.Add(ClassIDType.SphereCollider);
            sceneGraphTypes.Add(ClassIDType.CapsuleCollider);
            sceneGraphTypes.Add(ClassIDType.MeshCollider);
            sceneGraphTypes.Add(ClassIDType.TerrainCollider);
        }
        if (includeScriptSpawns || requiredObjectTypes.Contains(ClassIDType.MonoBehaviour))
        {
            sceneGraphTypes.Add(ClassIDType.MonoBehaviour);
            sceneGraphTypes.Add(ClassIDType.MonoScript);
            sceneGraphTypes.Add(ClassIDType.AssetBundle);
        }

        HashSet<ClassIDType>? companionGraphTypes = null;
        if (companionFiles != null && companionFiles.Count > 0)
        {
            companionGraphTypes = new HashSet<ClassIDType>(sceneGraphTypes)
            {
                ClassIDType.MonoBehaviour,
                ClassIDType.MonoScript,
                ClassIDType.AssetBundle
            };
        }

        var graphFiles = new List<SerializedFile>(validSeeds.Count);
        var seenGraphFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < validSeeds.Count; i++)
        {
            var sf = validSeeds[i];
            var types = companionGraphTypes != null && companionFiles!.Contains(sf)
                ? companionGraphTypes
                : sceneGraphTypes;
            SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, sf, types, cancellationToken);
            if (seenGraphFiles.Add(sf))
            {
                graphFiles.Add(sf);
            }
        }

        // Companion stage presets can reference prefabs stored in their direct m_Externals; load & materialize
        // those direct companion externals so ResolveCompanionStagePresetAttachments & asset chasing see them.
        if (companionFiles != null && companionFiles.Count > 0)
        {
            var companionDirectExternals = new List<string>();
            foreach (var compSf in companionFiles)
            {
                if (compSf?.m_Externals == null) continue;
                for (var e = 0; e < compSf.m_Externals.Count; e++)
                {
                    var ext = compSf.m_Externals[e];
                    if (ext == null) continue;
                    var leaf = SceneGlbExportService.NormalizeExternalLeafName(
                        !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                    if (!string.IsNullOrWhiteSpace(leaf) && !IsStreamingSidecar(leaf))
                    {
                        companionDirectExternals.Add(leaf);
                        if (!string.IsNullOrWhiteSpace(ext.pathName))
                        {
                            externalPathHints.TryAdd(leaf, ext.pathName);
                        }
                    }
                }
            }

            if (companionDirectExternals.Count > 0)
            {
                EnsureExternalFilesLoaded(companionDirectExternals);
                foreach (var extName in companionDirectExternals)
                {
                    if (loadedFilesByName.TryGetValue(extName, out var extSf) && seenGraphFiles.Add(extSf))
                    {
                        SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, extSf, companionGraphTypes!, cancellationToken);
                        graphFiles.Add(extSf);
                    }
                }
            }
        }

        // Phase 2: Collect exact referenced (FileName, PathID) sets from all materialized scene/companion objects.
        var meshRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var materialRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var terrainDataRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var spriteRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var avatarRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var controllerRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var animClipRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var monoScriptRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var wantMonoScripts = includeScriptSpawns || requiredObjectTypes.Contains(ClassIDType.MonoScript)
            || (companionFiles != null && companionFiles.Count > 0);

        for (var f = 0; f < graphFiles.Count; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sf = graphFiles[f];
            var objs = SnapshotMaterializedObjects(sf);
            for (var i = 0; i < objs.Count; i++)
            {
                var obj = objs[i];
                switch (obj)
                {
                    case MeshFilter mf:
                        if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                        {
                            TryAddPPtrRef(mf.assetsFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, meshRefs);
                        }
                        break;
                    case SkinnedMeshRenderer smr:
                        if (smr.m_Mesh != null && !smr.m_Mesh.IsNull)
                        {
                            TryAddPPtrRef(smr.assetsFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, meshRefs);
                        }
                        if (smr.m_Materials != null)
                        {
                            for (var m = 0; m < smr.m_Materials.Length; m++)
                            {
                                var matPtr = smr.m_Materials[m];
                                if (matPtr != null && !matPtr.IsNull)
                                {
                                    TryAddPPtrRef(smr.assetsFile, matPtr.m_FileID, matPtr.m_PathID, materialRefs);
                                }
                            }
                        }
                        break;
                    case SpriteRenderer sr:
                        if (sr.m_Sprite != null && !sr.m_Sprite.IsNull)
                        {
                            TryAddPPtrRef(sr.assetsFile, sr.m_Sprite.m_FileID, sr.m_Sprite.m_PathID, spriteRefs);
                        }
                        if (sr.m_Materials != null)
                        {
                            for (var m = 0; m < sr.m_Materials.Length; m++)
                            {
                                var matPtr = sr.m_Materials[m];
                                if (matPtr != null && !matPtr.IsNull)
                                {
                                    TryAddPPtrRef(sr.assetsFile, matPtr.m_FileID, matPtr.m_PathID, materialRefs);
                                }
                            }
                        }
                        break;
                    case Renderer rend:
                        if (rend.m_Materials != null)
                        {
                            for (var m = 0; m < rend.m_Materials.Length; m++)
                            {
                                var matPtr = rend.m_Materials[m];
                                if (matPtr != null && !matPtr.IsNull)
                                {
                                    TryAddPPtrRef(rend.assetsFile, matPtr.m_FileID, matPtr.m_PathID, materialRefs);
                                }
                            }
                        }
                        break;
                    case Terrain terrain:
                        if (terrain.m_TerrainData != null && !terrain.m_TerrainData.IsNull)
                        {
                            TryAddPPtrRef(terrain.assetsFile, terrain.m_TerrainData.m_FileID, terrain.m_TerrainData.m_PathID, terrainDataRefs);
                        }
                        if (terrain.m_MaterialTemplate != null && !terrain.m_MaterialTemplate.IsNull)
                        {
                            TryAddPPtrRef(terrain.assetsFile, terrain.m_MaterialTemplate.m_FileID, terrain.m_MaterialTemplate.m_PathID, materialRefs);
                        }
                        break;
                    case Animator animator:
                        if (animator.m_Avatar != null && !animator.m_Avatar.IsNull)
                        {
                            TryAddPPtrRef(animator.assetsFile, animator.m_Avatar.m_FileID, animator.m_Avatar.m_PathID, avatarRefs);
                        }
                        if (includeAnimations && animator.m_Controller != null && !animator.m_Controller.IsNull)
                        {
                            TryAddPPtrRef(animator.assetsFile, animator.m_Controller.m_FileID, animator.m_Controller.m_PathID, controllerRefs);
                        }
                        break;
                    case Animation anim:
                        if (includeAnimations && anim.m_Animations != null)
                        {
                            for (var a = 0; a < anim.m_Animations.Length; a++)
                            {
                                var clipPtr = anim.m_Animations[a];
                                if (clipPtr != null && !clipPtr.IsNull)
                                {
                                    TryAddPPtrRef(anim.assetsFile, clipPtr.m_FileID, clipPtr.m_PathID, animClipRefs);
                                }
                            }
                        }
                        break;
                    case MonoBehaviour mb:
                        if (wantMonoScripts && mb.m_Script != null && !mb.m_Script.IsNull)
                        {
                            TryAddPPtrRef(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, monoScriptRefs);
                        }
                        break;
                    case RenderSettings rs:
                        if (rs.m_SkyboxMaterial != null && !rs.m_SkyboxMaterial.IsNull)
                        {
                            TryAddPPtrRef(rs.assetsFile, rs.m_SkyboxMaterial.m_FileID, rs.m_SkyboxMaterial.m_PathID, materialRefs);
                        }
                        break;
                    default:
                        if (includeColliders
                            && obj.type == ClassIDType.MeshCollider
                            && ColliderMeshConverter.TryExtractColliderProperties(obj, fieldProvider: null, out var colProps)
                            && colProps.MeshPathId != 0)
                        {
                            TryAddPPtrRef(obj.assetsFile, colProps.MeshFileId, colProps.MeshPathId, meshRefs);
                        }
                        break;
                }
            }
        }

        // Phase 3: Load ONLY the distinct disk bundles owning the primary referenced CABs with lazy block decompression.
        reportProgress?.Invoke(11, $"Loading referenced asset bundles for {labelText}...");
        var primaryAssetFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void CollectFileNames(IEnumerable<(string FileName, long PathId)> refs, HashSet<string> dest)
        {
            foreach (var r in refs)
            {
                if (!string.IsNullOrWhiteSpace(r.FileName))
                {
                    dest.Add(r.FileName);
                }
            }
        }

        CollectFileNames(meshRefs, primaryAssetFileNames);
        CollectFileNames(materialRefs, primaryAssetFileNames);
        CollectFileNames(terrainDataRefs, primaryAssetFileNames);
        CollectFileNames(spriteRefs, primaryAssetFileNames);
        CollectFileNames(avatarRefs, primaryAssetFileNames);
        CollectFileNames(controllerRefs, primaryAssetFileNames);
        CollectFileNames(animClipRefs, primaryAssetFileNames);
        CollectFileNames(monoScriptRefs, primaryAssetFileNames);
        EnsureExternalFilesLoaded(primaryAssetFileNames);

        // Phase 4: Materialize ONLY referenced Materials (chasing m_Parent variants up to depth 8) + collect Shaders & Textures.
        var shaderRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var textureRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
        var visitedMaterialKeys = new HashSet<(string FileName, long PathId)>(materialRefs, DemandDrivenRefKeyComparer.Instance);
        var currentMaterialWave = new List<(string FileName, long PathId)>(materialRefs);

        for (var variantDepth = 0; variantDepth <= 8 && currentMaterialWave.Count > 0; variantDepth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (variantDepth > 0)
            {
                var parentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFileNames(currentMaterialWave, parentFiles);
                EnsureExternalFilesLoaded(parentFiles);
            }

            var nextMaterialWave = new List<(string FileName, long PathId)>();
            var groupedMats = GroupByFileName(currentMaterialWave);
            foreach (var kvp in groupedMats)
            {
                if (!loadedFilesByName.TryGetValue(kvp.Key, out var matSf))
                {
                    continue;
                }

                SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, matSf, kvp.Value, cancellationToken);
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    if (!matSf.TryGetObject(kvp.Value[i], out var matObj) || matObj is not Material mat)
                    {
                        continue;
                    }

                    if (mat.m_Shader != null && !mat.m_Shader.IsNull)
                    {
                        TryAddPPtrRef(mat.assetsFile, mat.m_Shader.m_FileID, mat.m_Shader.m_PathID, shaderRefs);
                    }

                    var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
                    if (texEnvs != null)
                    {
                        for (var t = 0; t < texEnvs.Length; t++)
                        {
                            var texPtr = texEnvs[t].Value?.m_Texture;
                            if (texPtr != null && !texPtr.IsNull)
                            {
                                TryAddPPtrRef(mat.assetsFile, texPtr.m_FileID, texPtr.m_PathID, textureRefs);
                            }
                        }
                    }

                    if (mat.m_Parent != null && !mat.m_Parent.IsNull)
                    {
                        var tempParent = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
                        TryAddPPtrRef(mat.assetsFile, mat.m_Parent.m_FileID, mat.m_Parent.m_PathID, tempParent);
                        foreach (var parentKey in tempParent)
                        {
                            if (visitedMaterialKeys.Add(parentKey))
                            {
                                nextMaterialWave.Add(parentKey);
                            }
                        }
                    }
                }
            }

            currentMaterialWave = nextMaterialWave;
        }

        // Phase 4b: Materialize referenced TerrainData -> chase TerrainLayers & splat/alpha Textures.
        if (terrainDataRefs.Count > 0)
        {
            var terrainLayerRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
            foreach (var kvp in GroupByFileName(terrainDataRefs))
            {
                if (!loadedFilesByName.TryGetValue(kvp.Key, out var tdSf)) continue;
                SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, tdSf, kvp.Value, cancellationToken);
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    if (!tdSf.TryGetObject(kvp.Value[i], out var tdObj) || tdObj is not TerrainData td) continue;
                    var splatDb = td.m_SplatDatabase;
                    if (splatDb == null) continue;
                    if (splatDb.m_TerrainLayers != null)
                    {
                        for (var l = 0; l < splatDb.m_TerrainLayers.Count; l++)
                        {
                            var lp = splatDb.m_TerrainLayers[l];
                            if (lp != null && !lp.IsNull) TryAddPPtrRef(td.assetsFile, lp.m_FileID, lp.m_PathID, terrainLayerRefs);
                        }
                    }
                    if (splatDb.m_AlphaTextures != null)
                    {
                        for (var a = 0; a < splatDb.m_AlphaTextures.Count; a++)
                        {
                            var ap = splatDb.m_AlphaTextures[a];
                            if (ap != null && !ap.IsNull) TryAddPPtrRef(td.assetsFile, ap.m_FileID, ap.m_PathID, textureRefs);
                        }
                    }
                    if (splatDb.m_Splats != null)
                    {
                        for (var s = 0; s < splatDb.m_Splats.Count; s++)
                        {
                            var sp = splatDb.m_Splats[s];
                            if (sp?.texture != null && !sp.texture.IsNull) TryAddPPtrRef(td.assetsFile, sp.texture.m_FileID, sp.texture.m_PathID, textureRefs);
                            if (sp?.normalMap != null && !sp.normalMap.IsNull) TryAddPPtrRef(td.assetsFile, sp.normalMap.m_FileID, sp.normalMap.m_PathID, textureRefs);
                        }
                    }
                }
            }

            if (terrainLayerRefs.Count > 0)
            {
                var layerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFileNames(terrainLayerRefs, layerFiles);
                EnsureExternalFilesLoaded(layerFiles);
                foreach (var kvp in GroupByFileName(terrainLayerRefs))
                {
                    if (!loadedFilesByName.TryGetValue(kvp.Key, out var tlSf)) continue;
                    SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, tlSf, kvp.Value, cancellationToken);
                    for (var i = 0; i < kvp.Value.Count; i++)
                    {
                        if (!tlSf.TryGetObject(kvp.Value[i], out var tlObj) || tlObj is not TerrainLayer tl) continue;
                        if (tl.m_DiffuseTexture != null && !tl.m_DiffuseTexture.IsNull) TryAddPPtrRef(tl.assetsFile, tl.m_DiffuseTexture.m_FileID, tl.m_DiffuseTexture.m_PathID, textureRefs);
                        if (tl.m_NormalMapTexture != null && !tl.m_NormalMapTexture.IsNull) TryAddPPtrRef(tl.assetsFile, tl.m_NormalMapTexture.m_FileID, tl.m_NormalMapTexture.m_PathID, textureRefs);
                        if (tl.m_MaskMapTexture != null && !tl.m_MaskMapTexture.IsNull) TryAddPPtrRef(tl.assetsFile, tl.m_MaskMapTexture.m_FileID, tl.m_MaskMapTexture.m_PathID, textureRefs);
                    }
                }
            }
        }

        // Phase 4c: Materialize referenced Sprites -> chase SpriteAtlas & Textures.
        if (spriteRefs.Count > 0)
        {
            var spriteAtlasRefs = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
            foreach (var kvp in GroupByFileName(spriteRefs))
            {
                if (!loadedFilesByName.TryGetValue(kvp.Key, out var spSf)) continue;
                SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, spSf, kvp.Value, cancellationToken);
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    if (!spSf.TryGetObject(kvp.Value[i], out var spObj) || spObj is not Sprite sp) continue;
                    if (sp.m_RD?.texture != null && !sp.m_RD.texture.IsNull) TryAddPPtrRef(sp.assetsFile, sp.m_RD.texture.m_FileID, sp.m_RD.texture.m_PathID, textureRefs);
                    if (sp.m_RD?.alphaTexture != null && !sp.m_RD.alphaTexture.IsNull) TryAddPPtrRef(sp.assetsFile, sp.m_RD.alphaTexture.m_FileID, sp.m_RD.alphaTexture.m_PathID, textureRefs);
                    if (sp.m_SpriteAtlas != null && !sp.m_SpriteAtlas.IsNull) TryAddPPtrRef(sp.assetsFile, sp.m_SpriteAtlas.m_FileID, sp.m_SpriteAtlas.m_PathID, spriteAtlasRefs);
                }
            }

            if (spriteAtlasRefs.Count > 0)
            {
                var atlasFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFileNames(spriteAtlasRefs, atlasFiles);
                EnsureExternalFilesLoaded(atlasFiles);
                foreach (var kvp in GroupByFileName(spriteAtlasRefs))
                {
                    if (!loadedFilesByName.TryGetValue(kvp.Key, out var saSf)) continue;
                    SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, saSf, kvp.Value, cancellationToken);
                    for (var i = 0; i < kvp.Value.Count; i++)
                    {
                        if (!saSf.TryGetObject(kvp.Value[i], out var saObj) || saObj is not SpriteAtlas sa || sa.m_RenderDataMap == null) continue;
                        foreach (var data in sa.m_RenderDataMap.Values)
                        {
                            if (data?.texture != null && !data.texture.IsNull) TryAddPPtrRef(sa.assetsFile, data.texture.m_FileID, data.texture.m_PathID, textureRefs);
                            if (data?.alphaTexture != null && !data.alphaTexture.IsNull) TryAddPPtrRef(sa.assetsFile, data.alphaTexture.m_FileID, data.alphaTexture.m_PathID, textureRefs);
                        }
                    }
                }
            }
        }

        // Phase 4d: If animations are enabled, materialize referenced AnimatorControllers/Overrides -> chase AnimationClips.
        if (includeAnimations && controllerRefs.Count > 0)
        {
            var visitedControllers = new HashSet<(string FileName, long PathId)>(controllerRefs, DemandDrivenRefKeyComparer.Instance);
            var currentControllers = new List<(string FileName, long PathId)>(controllerRefs);
            for (var ctrlDepth = 0; ctrlDepth <= 4 && currentControllers.Count > 0; ctrlDepth++)
            {
                if (ctrlDepth > 0)
                {
                    var nextCtrlFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    CollectFileNames(currentControllers, nextCtrlFiles);
                    EnsureExternalFilesLoaded(nextCtrlFiles);
                }

                var nextControllers = new List<(string FileName, long PathId)>();
                foreach (var kvp in GroupByFileName(currentControllers))
                {
                    if (!loadedFilesByName.TryGetValue(kvp.Key, out var acSf)) continue;
                    SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, acSf, kvp.Value, cancellationToken);
                    for (var i = 0; i < kvp.Value.Count; i++)
                    {
                        if (!acSf.TryGetObject(kvp.Value[i], out var acObj)) continue;
                        if (acObj is AnimatorController ac && ac.m_AnimationClips != null)
                        {
                            for (var c = 0; c < ac.m_AnimationClips.Length; c++)
                            {
                                var clipPtr = ac.m_AnimationClips[c];
                                if (clipPtr != null && !clipPtr.IsNull) TryAddPPtrRef(ac.assetsFile, clipPtr.m_FileID, clipPtr.m_PathID, animClipRefs);
                            }
                        }
                        else if (acObj is AnimatorOverrideController aoc)
                        {
                            if (aoc.m_Clips != null)
                            {
                                for (var c = 0; c < aoc.m_Clips.Length; c++)
                                {
                                    var overPtr = aoc.m_Clips[c]?.m_OverrideClip;
                                    if (overPtr != null && !overPtr.IsNull) TryAddPPtrRef(aoc.assetsFile, overPtr.m_FileID, overPtr.m_PathID, animClipRefs);
                                    var origPtr = aoc.m_Clips[c]?.m_OriginalClip;
                                    if (origPtr != null && !origPtr.IsNull) TryAddPPtrRef(aoc.assetsFile, origPtr.m_FileID, origPtr.m_PathID, animClipRefs);
                                }
                            }
                            if (aoc.m_Controller != null && !aoc.m_Controller.IsNull)
                            {
                                var tempBase = new HashSet<(string FileName, long PathId)>(DemandDrivenRefKeyComparer.Instance);
                                TryAddPPtrRef(aoc.assetsFile, aoc.m_Controller.m_FileID, aoc.m_Controller.m_PathID, tempBase);
                                foreach (var baseKey in tempBase)
                                {
                                    if (visitedControllers.Add(baseKey)) nextControllers.Add(baseKey);
                                }
                            }
                        }
                    }
                }
                currentControllers = nextControllers;
            }
        }

        // Phase 5: Load ONLY distinct texture/shader/clip bundles with lazy block decompression, then
        // materialize ONLY the exact referenced Meshes, Textures, Shaders, Avatars, AnimationClips, and MonoScripts!
        reportProgress?.Invoke(15, $"Materializing referenced meshes, textures & shaders for {labelText}...");
        var secondaryAssetFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectFileNames(textureRefs, secondaryAssetFileNames);
        CollectFileNames(shaderRefs, secondaryAssetFileNames);
        CollectFileNames(animClipRefs, secondaryAssetFileNames);
        EnsureExternalFilesLoaded(secondaryAssetFileNames);

        var finalRefsByFile = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        void MergeFinalRefs(IEnumerable<(string FileName, long PathId)> refs)
        {
            foreach (var (fileName, pathId) in refs)
            {
                if (string.IsNullOrWhiteSpace(fileName) || pathId == 0) continue;
                if (!finalRefsByFile.TryGetValue(fileName, out var set))
                {
                    set = new HashSet<long>();
                    finalRefsByFile[fileName] = set;
                }
                set.Add(pathId);
            }
        }

        MergeFinalRefs(meshRefs);
        MergeFinalRefs(textureRefs);
        MergeFinalRefs(shaderRefs);
        MergeFinalRefs(avatarRefs);
        MergeFinalRefs(animClipRefs);
        MergeFinalRefs(monoScriptRefs);

        foreach (var kvp in finalRefsByFile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (loadedFilesByName.TryGetValue(kvp.Key, out var targetSf))
            {
                SceneGlbExportService.MaterializeSpecificObjectsForFile(assetsManager, targetSf, kvp.Value, cancellationToken);
            }
        }

        // Phase 6: Lightweight Addressables catalog metadata load (no blind bundle loading) so
        // SceneScriptSpawnAnalyzer can resolve m_AssetGUID on demand if ResolveStaticScriptSpawns is enabled.
        if (initialDiskPaths.Count > 0 || !string.IsNullOrWhiteSpace(projectRoot))
        {
            var catalogs = AddressablesCatalogDependencyResolver.LoadCatalogsForFiles(initialDiskPaths, projectRoot);
            if (catalogs.Count > 0)
            {
                result.AddressablesCatalogs.AddRange(catalogs);
            }
        }

        foreach (var loadedName in loadedFileNames)
        {
            missingDepsSet.Remove(loadedName);
        }

        result.ResolvedDependencies.AddRange(resolvedDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        result.MissingDependencies.AddRange(missingDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        return result;
    }

    private Mesh? ResolveSceneMeshForRenderer(Renderer renderer, SceneExportResolverContext context)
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
        if (!meshPtr.TryGet(out resolved) && assetsManager.LazyLoading)
        {
            var meshHandle = FindMeshHandleForPPtr(meshOwner, meshPtr);
            if (meshHandle != null)
            {
                resolved = ResolveSemanticRelationHandleForPreview(meshHandle) as Mesh;
            }
        }

        context.MeshCache[cacheKey] = resolved;
        return resolved;
    }

    private AssetHandle? FindMeshHandleForPPtr(AssetStudio.Object owner, PPtr<Mesh> meshRef)
    {
        if (owner?.assetsFile == null || meshRef == null || meshRef.IsNull)
        {
            return null;
        }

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

    private Material? ResolveSceneMaterialForSubmesh(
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

    private List<Material?> ResolveSceneMaterialsForRenderer(
        Renderer renderer,
        Mesh mesh,
        SceneExportResolverContext context)
    {
        // Reuse Export Model's exact material + Material Variant + texture materialization pipeline.
        var materials = ResolveExportMaterialsForPart(
            mesh,
            renderer,
            context.VisitedMaterials,
            context.VisitedTextures);

        // When a multi-material renderer resolved some local slots directly via PPtr while other cross-bundle
        // slots remained null, fill the remaining null slots from SQLite v15 per-renderer/mesh resolution.
        if (assetsManager.LazyLoading && materials.Any(static m => m == null))
        {
            var effectiveRendererId = GetPreviewObjectKey(renderer);
            var resolvedSlots = TryLoadResolvedMeshMaterialsForPreview(mesh, effectiveRendererId);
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
                        ? ResolvePreviewCandidateAsset(slot.MaterialAssetId) as Material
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
                            ? ResolvePreviewCandidateAsset(slot.MainTextureAssetId) as Texture2D
                            : assetsManager.ProjectIndex?.GetHandle(slot.MainTextureAssetId)?.RealObject as Texture2D;

                        if (resolvedTex != null)
                        {
                            lock (previewCacheLock)
                            {
                                materialMainTextureCache ??= new Dictionary<Material, Texture2D?>();
                                materialMainTextureCache[resolvedMat] = resolvedTex;
                            }
                        }
                    }
                }

                if (newlyResolved.Count > 0)
                {
                    EnsureMaterialTexturesLoadedForExport(newlyResolved, context.VisitedMaterials, context.VisitedTextures);
                }
            }
        }

        return materials;
    }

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

    private async Task CompleteSceneGlbExportUiAsync(SceneGlbExportResult? result, string? exportFolder)
    {
        ViewModel.LoadingProgress = 100;
        if (result != null && result.Success)
        {
            ExportState.Complete(1, statusText: result.SummaryMessage, errorLogPath: null);
            StatusStripUpdate(result.SummaryMessage);

            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
            else
            {
                await ViewModel.DialogService.ShowMessageAsync("Scene Export Complete", result.SummaryMessage);
            }
        }
        else
        {
            var errorMsg = result?.ErrorMessage ?? "Scene export failed.";
            ExportState.Fail(errorMsg, null);
            StatusStripUpdate($"Scene export failed: {errorMsg}");
            await ViewModel.DialogService.ShowErrorAsync("Scene Export Failed", errorMsg);
        }
    }

    private async Task<string?> PickSaveSceneGlbDialogAsync(string title, string suggestedFileName)
    {
        var filters = new[]
        {
            new FileTypeFilterSpec("glTF Binary Scene (*.glb)", "*.glb"),
            new FileTypeFilterSpec("glTF Separate Scene (*.gltf)", "*.gltf")
        };

        var result = await ViewModel.DialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "glb",
            suggestedStartDirectory: GetSuggestedExportStartDirectory(),
            fileTypeFilters: filters));

        return result;
    }

    private async Task<string?> PickSaveUnityPackageDialogAsync(string title, string suggestedFileName)
    {
        var filters = new[]
        {
            new FileTypeFilterSpec("Unity Package (*.unitypackage)", "*.unitypackage")
        };

        return await ViewModel.DialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "unitypackage",
            suggestedStartDirectory: GetSuggestedExportStartDirectory(),
            fileTypeFilters: filters));
    }

    private string? GetSuggestedExportStartDirectory()
    {
        if (!string.IsNullOrWhiteSpace(appSettings.ExportFolderPath) && Directory.Exists(appSettings.ExportFolderPath))
        {
            return appSettings.ExportFolderPath;
        }
        return null;
    }
}
