#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using AssetStudio.Scripting;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MultiPlayerUiAndPreviewIsolationTests : IDisposable
{
    private const string HdrpNs = "UnityEngine.Rendering.HighDefinition";
    private const string RenderingNs = "UnityEngine.Rendering";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();

    public void Dispose()
    {
        try
        {
            _temp.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private (string Root, string PlayerAData, string PlayerBData) CreateTwoPlayerDirectories(bool createFiles = true)
    {
        string root = Path.Combine(_temp.FullName, "Workspace_" + Guid.NewGuid().ToString("N"));
        string playerA = Path.Combine(root, "Alpha", "Player_Data");
        string playerB = Path.Combine(root, "Beta", "Player_Data");
        Directory.CreateDirectory(playerA);
        Directory.CreateDirectory(playerB);
        if (createFiles)
        {
            foreach (string dir in new[] { playerA, playerB })
            {
                File.WriteAllBytes(Path.Combine(dir, "level0"), [1, 2, 3, 4]);
                File.WriteAllBytes(Path.Combine(dir, "sharedassets0.assets"), [5, 6, 7, 8]);
                Directory.CreateDirectory(Path.Combine(dir, "Resources"));
                File.WriteAllBytes(Path.Combine(dir, "Resources", "unity_builtin_extra"), [9, 10, 11, 12]);
            }
        }
        return (root, playerA, playerB);
    }

    [Fact]
    public void SceneHierarchyGrouping_DistinguishesIdenticalScenePaths_FormatsRootContext_AndResetsParentWhenUngrouped()
    {
        var (_, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: false);
        var descA1 = new LazySceneDescriptor
        {
            Name = "Main",
            ScenePath = "Assets/Scenes/Main.unity",
            SerializedFileName = "level0",
            OriginalPath = Path.Combine(playerA, "level0")
        };
        var descA2 = new LazySceneDescriptor
        {
            Name = "Menu",
            ScenePath = "Assets/Scenes/Menu.unity",
            SerializedFileName = "level1",
            OriginalPath = Path.Combine(playerA, "level1")
        };
        var descB1 = new LazySceneDescriptor
        {
            Name = "Main",
            ScenePath = "Assets/Scenes/Main.unity",
            SerializedFileName = "level0",
            OriginalPath = Path.Combine(playerB, "level0")
        };

        Assert.NotEqual(
            SQLiteProjectIndexCache.BuildSceneCacheKey(descA1),
            SQLiteProjectIndexCache.BuildSceneCacheKey(descB1));

        var nodeA1 = new GameObjectNode { Name = "Main", IsLazySceneRoot = true, IsSceneLoaded = true, LazyScene = descA1 };
        var nodeA2 = new GameObjectNode { Name = "Menu", IsLazySceneRoot = true, LazyScene = descA2 };
        var nodeB1 = new GameObjectNode { Name = "Main", IsLazySceneRoot = true, LazyScene = descB1 };

        using var vm = new SceneHierarchyViewModel();
        vm.SetLazySceneRoots([nodeA1, nodeB1]);

        var groupHeaders = vm.VisibleNodes.OfType<SceneProjectGroup>().ToList();
        Assert.Equal(2, groupHeaders.Count);
        Assert.IsType<SceneProjectGroup>(nodeA1.Parent);
        Assert.IsType<SceneProjectGroup>(nodeB1.Parent);
        Assert.Equal(1, nodeA1.Depth);

        var tabContext = MainWindowPresentationFormatters.BuildSceneHierarchyTabContext(
            nodeA1,
            SceneHierarchyViewMode.Scenes,
            searchQuery: string.Empty);
        Assert.Equal(WorkspaceTabContentKind.Scene3D, tabContext.ContentKind);
        Assert.NotNull(tabContext.Scene3DState);
        Assert.True(tabContext.Scene3DState!.EntireScene);
        Assert.Equal(descA1.OriginalPath, tabContext.Scene3DState.SceneSourcePath);

        var plainGroupedRoot = new GameObjectNode { Name = "LoadedScene" };
        var syntheticGroup = new SceneProjectGroup(playerA);
        syntheticGroup.AddChild(plainGroupedRoot);
        var plainTabContext = MainWindowPresentationFormatters.BuildSceneHierarchyTabContext(
            plainGroupedRoot,
            SceneHierarchyViewMode.Scenes,
            searchQuery: string.Empty);
        Assert.Equal(WorkspaceTabContentKind.Scene3D, plainTabContext.ContentKind);

        vm.SetLazySceneRoots([nodeA1, nodeA2]);

        Assert.Empty(vm.VisibleNodes.OfType<SceneProjectGroup>());
        Assert.Null(nodeA1.Parent);
        Assert.Equal(0, nodeA1.Depth);
        Assert.Null(nodeB1.Parent);
        Assert.Equal(0, nodeB1.Depth);
    }

    [Fact]
    public void TopBarRendererBadge_SwitchesBetweenMultiProjectSummary_Players_AndResetsOnClear()
    {
        var (root, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: false);
        var report = new ProjectAnalysisReport
        {
            ProjectRoot = root,
            Status = ProjectAnalysisStatus.Ready,
            UnityVersion = "2022.3.10f1",
            PlayerPipelines =
            [
                new PlayerPipelineInfo
                {
                    DataDirectory = playerA,
                    UnityVersion = "2022.3.10f1",
                    Descriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp, ColorSpace = "Linear" }
                },
                new PlayerPipelineInfo
                {
                    DataDirectory = playerB,
                    UnityVersion = "2021.3.20f1",
                    Descriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" }
                }
            ]
        };

        var session = new ProjectSessionViewModel();
        var preview = new Scene3DPreviewViewModel();
        var emittedSources = new List<string?>();
        preview.ActiveSourceChanged += session.SetActiveSceneSource;
        preview.ActiveSourceChanged += emittedSources.Add;

        session.ApplyProjectAnalysis(report);
        string summaryBanner = session.RuntimeBannerText;
        Assert.Contains("2 projects", summaryBanner, StringComparison.Ordinal);
        Assert.Contains("URP", summaryBanner, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Built-in", summaryBanner, StringComparison.OrdinalIgnoreCase);

        string sceneA = Path.Combine(playerA, "level0");
        string sceneB = Path.Combine(playerB, "level0");

        preview.LoadSceneSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "SceneA" }, root, sceneA, raiseFiltersChanged: false);
        Assert.Contains("URP", session.RuntimeBannerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2 projects", session.RuntimeBannerText, StringComparison.Ordinal);

        preview.LoadSceneSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "SceneB" }, root, sceneB, raiseFiltersChanged: false);
        Assert.Contains("Built-in", session.RuntimeBannerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2 projects", session.RuntimeBannerText, StringComparison.Ordinal);

        preview.ClearScene();
        Assert.Equal(summaryBanner, session.RuntimeBannerText);
        Assert.Null(preview.ActiveSourcePath);
        Assert.Null(emittedSources[^1]);

        emittedSources.Clear();
        preview.IsSceneModeActive = false;
        preview.LoadSceneSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "SceneA" }, root, sceneA, raiseFiltersChanged: false);
        preview.IsSceneModeActive = false;
        emittedSources.Clear();
        preview.ClearScene();
        Assert.Equal([null], emittedSources);
        Assert.Equal(summaryBanner, session.RuntimeBannerText);
    }

    [Fact]
    public void AssetDiskPathResolver_ResolvesPathNameOnlyExternals_AndIsolatesCollidingPlayers()
    {
        var (root, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: true);
        using var manager = new AssetsManager { ProjectRoot = root };
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        string levelA = Path.Combine(playerA, "level0");
        string levelB = Path.Combine(playerB, "level0");
        string cabB = Path.Combine(playerB, "CAB-11223344");
        File.WriteAllBytes(cabB, [1, 2, 3, 4]);

        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 42, "MeshA", ClassIDType.Mesh);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 42, "MeshB", ClassIDType.Mesh);
        manager.ProjectIndex.AddRecord("CAB-11223344", cabB, 7, "BundleAssetB", ClassIDType.Material);

        var resolver = new AssetDiskPathResolver(manager, static _ => null);

        string? resolvedA = resolver.ResolveExternalDiskPath(
            new FileIdentifier { fileName = "sharedassets0.assets", pathName = "sharedassets0.assets" },
            levelA);
        string? resolvedB = resolver.ResolveExternalDiskPath(
            new FileIdentifier { fileName = "sharedassets0.assets", pathName = "sharedassets0.assets" },
            levelB);
        Assert.Equal(sharedA, resolvedA);
        Assert.Equal(sharedB, resolvedB);

        string relativeToB = Path.GetRelativePath(playerA, sharedB);
        string? resolvedCross = resolver.ResolveExternalDiskPath(
            new FileIdentifier { fileName = "", pathName = relativeToB },
            levelA);
        Assert.Equal(Path.GetFullPath(sharedB), Path.GetFullPath(resolvedCross!));

        string? resolvedArchive = resolver.ResolveExternalDiskPath(
            new FileIdentifier { fileName = "", pathName = "archive:/CAB-11223344/CAB-11223344" },
            levelB);
        Assert.Equal(cabB, resolvedArchive);

        string? resolvedBuiltin = resolver.ResolveExternalDiskPath(
            new FileIdentifier { fileName = "", pathName = "Resources/unity_builtin_extra" },
            levelA);
        Assert.Equal(Path.Combine(playerA, "Resources", "unity_builtin_extra"), resolvedBuiltin);

        Assert.Equal(sharedA, resolver.ResolveDiskPathForSerializedFileName("sharedassets0.assets", levelA));
        Assert.Equal(sharedB, resolver.ResolveDiskPathForSerializedFileName("sharedassets0.assets", levelB));

        Assert.True(resolver.TryResolveIndexedOriginForAsset(
            "sharedassets0.assets",
            42,
            ClassIDType.Mesh,
            out _,
            out var originA,
            assetId: null,
            referrerOriginalPath: levelA));
        Assert.Equal(sharedA, originA);

        Assert.True(resolver.TryResolveIndexedOriginForAsset(
            "sharedassets0.assets",
            42,
            ClassIDType.Mesh,
            out _,
            out var originB,
            assetId: null,
            referrerOriginalPath: levelB));
        Assert.Equal(sharedB, originB);
    }

    [Fact]
    public void HdrpReaders_IgnoreDiffusionProfilesAndGlobalSettingsFromOtherPlayers()
    {
        var (_, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: false);
        using var manager = new AssetsManager();

        var sceneA = BuildHdrp13SceneWithoutGlobalSettings(manager, Path.Combine(playerA, "level0"), profileHash: 0xAAAAAAAAu);
        var globalsB = BuildHdrp13GlobalSettingsFile(manager, Path.Combine(playerB, "globalgamemanagers.assets"), profileHash: 0xBBBBBBBBu);
        Assert.NotNull(globalsB);

        var profileA = SceneCameraReader.ReadMaterialDiffusionProfile(sceneA, 0xAAAAAAAAu, CancellationToken.None);
        Assert.Equal(0xAAAAAAAAu, profileA.Hash);

        Assert.Throws<InvalidDataException>(() =>
            SceneCameraReader.ReadMaterialDiffusionProfile(sceneA, 0xBBBBBBBBu, CancellationToken.None));

        var missingGlobalsData = SceneCameraReader.Read([sceneA], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(missingGlobalsData.ShaderError);
        Assert.Contains("global settings", missingGlobalsData.ShaderError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(missingGlobalsData.HdrpVolumes);

        BuildHdrp13GlobalSettingsFile(manager, Path.Combine(playerA, "globalgamemanagers.assets"), profileHash: 0xCCCCCCCCu);
        var cameraData = SceneCameraReader.Read([sceneA], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(cameraData);
        Assert.NotNull(cameraData.HdrpVolumes);
        Assert.NotNull(cameraData.HdrpVolumes!.DiffusionProfiles);
        Assert.Contains(cameraData.HdrpVolumes.DiffusionProfiles!, p => p.Hash == 0xCCCCCCCCu);
        Assert.DoesNotContain(cameraData.HdrpVolumes.DiffusionProfiles!, p => p.Hash == 0xBBBBBBBBu);
    }

    [Fact]
    public void SceneExportCandidateServiceAndCoordinator_IsolateCollidingPlayers()
    {
        var (root, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: true);
        using var manager = new AssetsManager { ProjectRoot = root, LazyLoading = true };

        var levelA = CreateSyntheticSerializedFile(manager, "level0", Path.Combine(playerA, "level0"), [2022, 3, 10, 1]);
        var levelB = CreateSyntheticSerializedFile(manager, "level0", Path.Combine(playerB, "level0"), [2022, 3, 10, 1]);
        levelA.reader = new FileReader(levelA.originalPath, new MemoryStream([1, 2, 3, 4], writable: false));
        levelB.reader = new FileReader(levelB.originalPath, new MemoryStream([1, 2, 3, 4], writable: false));

        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        levelA.m_Externals.Add(new FileIdentifier { fileName = "sharedassets0.assets", pathName = "sharedassets0.assets" });
        levelB.m_Externals.Add(new FileIdentifier { fileName = "sharedassets0.assets", pathName = "sharedassets0.assets" });

        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 42, "MeshPlayerA", ClassIDType.Mesh);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 42, "MeshPlayerB", ClassIDType.Mesh);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 100, "Stage_Main_Night", ClassIDType.MonoBehaviour);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 101, "Stage_Main_Day", ClassIDType.MonoBehaviour);

        var resolvedHandles = new List<AssetHandle>();
        var host = CreateMinimalExportHost(manager, resolvedHandles);
        var candidateService = new SceneExportCandidateService(host, static _ => null);

        var bindingA = new SceneCandidateBinding
        {
            Candidate = new SceneExportCandidate
            {
                Id = "A",
                Name = "Stage_Main",
                ScenePath = "Assets/Scenes/Stage_Main.unity",
                SerializedFileName = "level0",
                OriginalPath = levelA.originalPath
            }
        };
        var matchedFiles = candidateService.FindMatchingLoadedSerializedFiles(bindingA);
        Assert.Same(levelA, Assert.Single(matchedFiles));

        var presetsA = candidateService.DiscoverStagePresetsForCompanionFiles(
            manager,
            "Stage_Main",
            "Assets/Scenes/Stage_Main.unity",
            [("sharedassets0.assets", sharedA)]);
        Assert.Equal(["Night"], presetsA);

        var coordinator = new SceneExportCoordinator(host);
        var context = new SceneExportResolverContext();
        var smrA = CreateSkinnedMeshRenderer(levelA, 1, 42);
        var smrB = CreateSkinnedMeshRenderer(levelB, 1, 42);
        Assert.Null(coordinator.ResolveSceneMeshForRenderer(smrA, context));
        Assert.Null(coordinator.ResolveSceneMeshForRenderer(smrB, context));

        Assert.Equal(2, resolvedHandles.Count);
        Assert.Equal(sharedA, resolvedHandles[0].OriginalPath);
        Assert.Equal(sharedB, resolvedHandles[1].OriginalPath);
    }

    private static SkinnedMeshRenderer CreateSkinnedMeshRenderer(SerializedFile ownerFile, int fileId, long pathId)
    {
        var smr = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        smr.assetsFile = ownerFile;
        smr.type = ClassIDType.SkinnedMeshRenderer;
        smr.m_Mesh = new PPtr<Mesh>(fileId, pathId, ownerFile);
        return smr;
    }

    private static SceneExportHostCallbacks CreateMinimalExportHost(AssetsManager manager, List<AssetHandle> resolvedHandles)
    {
        var diskCache = new ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry>(StringComparer.OrdinalIgnoreCase);
        string diskRoot = manager.ProjectRoot ?? string.Empty;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return new SceneExportHostCallbacks
        {
            GetAssetsManager = () => manager,
            GetSceneGlbExportService = static () => throw new NotSupportedException(),
            GetUnityProjectExporterService = static () => throw new NotSupportedException(),
            GetExportOptions = static () => new ExportOptionsState(),
            GetLastSceneExportOptions = static () => new SceneExportOptions(),
            SetLastSceneExportOptions = static _ => { },
            GetSqliteCache = static () => null,
            GetCurrentScanResult = static () => null,
            GetCurrentCacheFolderPath = static () => null,
            GetAssemblyLoader = static () => null,
            GetCSharpProjectExporter = static () => null,
            GetCustomScriptsDirectory = static () => null,
            ResolveEffectiveScriptProjectRoot = () => manager.ProjectRoot,
            DiscoverCurrentScriptSources = static () => new DiscoveredScriptSources(),
            GetDialogService = static () => throw new NotSupportedException(),
            GetExportState = static () => new ExportViewModel(),
            GetSceneHierarchy = static () => null,
            GetSceneTreeNodes = static () => null,
            GetScene3DPreview = static () => null,
            IsClosingOrClosed = static () => false,
            GetSuggestedExportStartDirectory = static () => null,
            SaveExportFolder = static _ => { },
            UpdateStatus = static _ => { },
            ReportProgress = static (_, _) => { },
            SetLoadingProgress = static _ => { },
            OpenFolder = static _ => { },
            FixFileName = static s => s ?? string.Empty,
            GetSelectedSceneTreeNode = static () => null,
            GetCheckedParentNodes = static () => Array.Empty<GameObjectNode>(),
            ResolveSelectedSceneHierarchyNodes = static () => Array.Empty<GameObjectNode>(),
            IsAssetListTabActive = static () => false,
            GetSelectedAssetItem = static () => null,
            EnsureLazyAssetsLoadedForExport = static _ => { },
            ResolvePPtr = static (_, _) => null,
            GetLazySourcePathMap = static () => null,
            RememberLazySourcePathForSerializedFile = static (_, _) => { },
            ResolveLazyHandleSourcePath = static h => h.OriginalPath,
            FindSourceFileByNameInProjectRoot = static _ => null,
            TryResolveExistingPath = static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null,
            RemovePendingFileFromProgressiveQueue = static _ => { },
            IsIndexingInProgress = static () => false,
            GetLoadedFilesSnapshot = () =>
            {
                lock (manager.loadLock) return manager.assetsFileList.ToList();
            },
            IsSameLazySource = (a, b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
                && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), pathComparison),
            EnsureLocalHierarchyObjectsLoadedForFile = static _ => { },
            ResolveSemanticRelationHandleForPreview = handle =>
            {
                resolvedHandles.Add(handle);
                return null;
            },
            ResolveTextureForModelConverter = static (_, _, _) => null,
            PushCompositeAlbedoBakerScope = static _ => NoOpDisposable.Instance,
            ResolvePPtrObjectForUiOrParticles = static (_, _, _) => null,
            ReadMonoBehaviourFieldsSync = static _ => null,
            ReadNativeObjectFieldsWithFallback = static _ => null,
            ResolveExportMaterialsForPart = static (_, _, _, _) => new List<Material?>(),
            GetPreviewObjectKey = static _ => string.Empty,
            TryLoadResolvedMeshMaterialsForPreview = static (_, _) => new List<ResolvedMeshSubMeshMaterial>(),
            ResolvePreviewCandidateAsset = static _ => null,
            EnsureMaterialTexturesLoadedForExport = static (_, _, _) => { },
            SetCachedMaterialMainTexture = static (_, _) => { },
            PruneMaterialMainTextureCacheForFiles = static _ => { },
            DiskPathCacheBacking = diskCache,
            DiskPathCacheResetLock = new object(),
            GetDiskPathCacheRoot = () => diskRoot,
            SetDiskPathCacheRoot = v => diskRoot = v
        };
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private static SerializedFile BuildHdrp13SceneWithoutGlobalSettings(AssetsManager manager, string originalPath, uint profileHash)
    {
        var file = CreateSyntheticSerializedFile(manager, "level0", originalPath, [2022, 1, 23, 1]);
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        EnsureType(file, ClassIDType.Camera);
        AddMonoScript(file, 10, "HDRenderPipelineAsset", HdrpNs);
        AddMonoScript(file, 19, "DiffusionProfileSettings", HdrpNs);
        AddMonoScript(file, 20, "HDAdditionalCameraData", HdrpNs);

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing, Encoding.UTF8, leaveOpen: true);

        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "05CF5BC9B953BFF55F4DC77A2E600449", w =>
        {
            w.Write(new byte[8 * 16 + 4]);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            WritePPtr(w, 0, 0);
            WritePPtr(w, 0, 100);
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[12]);
            w.Write(0);
        });

        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP13Asset", "0ABB9CB736C08B77CA97FA55C3407CE0", w =>
        {
            w.Write(new byte[6 * 4]);
            WriteEmptyScalableSetting(w);
            w.Write(new byte[2 * 4]);
            WriteAlignedBool(w, true);
            w.Write(new byte[8 * 4]);
            WriteEmptyScalableSetting(w);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, false);
            w.Write(new byte[10 * 4]);
            w.Write(new byte[21 * 4]);
            w.Write(new byte[13 * 4]);
            WriteIntScalableSetting(w, 512, 1024, 2048, 4096);
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);
            WriteEmptyScalableSetting(w);
            w.Write(new byte[6 * 4]);
            w.Write(750);
            w.Write(2048);
            w.Write(2048);
            WriteAlignedBool(w, true);
        });

        AddMonoBehaviour(file, bw, 210, 0, 1, 19, "Profile", "85C1D08BBB91988E0B09ED40701C2D78", w =>
        {
            w.Write(0.5f); w.Write(0.25f); w.Write(0.15f); w.Write(1f);
            w.Write(1.75f);
            w.Write(1f); w.Write(0.9f); w.Write(0.8f); w.Write(1f);
            w.Write(0u);
            w.Write(1u);
            w.Write(0.1f); w.Write(4.5f);
            w.Write(1.2f);
            w.Write(1.38f);
            w.Write(profileHash);
        });

        AddGameObjectAndTransform(file, 300, 301, "MainCamera", true, 0, [301, 302, 303]);
        AddStubCamera(file, 302, 300);
        AddMonoBehaviour(file, bw, 303, 300, 1, 20, string.Empty, "2E1513218E3CF2A5855357D90ED22778", w =>
        {
            w.Write((int)Scene3DHdrpClearColorMode.Color);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f);
            WriteAlignedBool(w, true);
            w.Write(0x3u);
            WritePPtr(w, 0, 0);
            w.Write(new byte[108]);
            w.Write(0xFu);
        });

        FinalizeBinaryFile(file, backing);
        RegisterSyntheticGlobalGameManagers(manager, file);
        return file;
    }

    private static void RegisterSyntheticGlobalGameManagers(AssetsManager manager, SerializedFile source)
    {
        var managers = CreateSyntheticSerializedFile(
            manager,
            "globalgamemanagers",
            Path.Combine(Path.GetDirectoryName(source.originalPath)!, "globalgamemanagers"),
            source.version);
        managers.m_Types = source.m_Types;
        managers.m_Objects = source.m_Objects;
        managers.Objects = source.Objects;
        managers.ObjectsDic = source.ObjectsDic;
        managers.ObjectInfoDic = source.ObjectInfoDic;
        managers.reader = source.reader.Clone();
    }

    private static SerializedFile BuildHdrp13GlobalSettingsFile(AssetsManager manager, string originalPath, uint profileHash)
    {
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", originalPath, [2022, 1, 23, 1]);
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", HdrpNs);
        AddMonoScript(file, 13, "VolumeProfile", RenderingNs);
        AddMonoScript(file, 19, "DiffusionProfileSettings", HdrpNs);

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing, Encoding.UTF8, leaveOpen: true);

        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRP13Globals", "101477DFC89C408ABAE6B04F0823E0ED", w =>
        {
            WritePPtr(w, 0, 200);
            w.Write((1UL << 30) | (1UL << 12));
            w.Write(1UL << (96 - 64));
            w.Write(new byte[44 + 2 * 60]);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(1);
            WritePPtr(w, 0, 210);
        });

        AddMonoBehaviour(file, bw, 200, 0, 1, 13, "DefaultProfile13", "2D9AC64A08F83218F5DCEBB3C31D2189", w =>
        {
            w.Write(0);
        });

        AddMonoBehaviour(file, bw, 210, 0, 1, 19, "Profile", "85C1D08BBB91988E0B09ED40701C2D78", w =>
        {
            w.Write(0.5f); w.Write(0.25f); w.Write(0.15f); w.Write(1f);
            w.Write(1.75f);
            w.Write(1f); w.Write(0.9f); w.Write(0.8f); w.Write(1f);
            w.Write(0u);
            w.Write(1u);
            w.Write(0.1f); w.Write(4.5f);
            w.Write(1.2f);
            w.Write(1.38f);
            w.Write(profileHash);
        });

        FinalizeBinaryFile(file, backing);
        return file;
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, string originalPath, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = originalPath;
        sf.originalPath = originalPath;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = version;
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void EnsureType(SerializedFile file, ClassIDType classId)
    {
        if (!file.m_Types.Any(t => t.classID == (int)classId))
        {
            file.m_Types.Add(new SerializedType { classID = (int)classId });
        }
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Synthetic.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = components.Select(id => new PPtr<Component>(0, id, file)).ToArray();

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;

        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
    }

    private static void AddStubCamera(SerializedFile file, long camId, long goId)
    {
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = file;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, file);
        cam.m_Enabled = 1;
        cam.m_FieldOfView = 60f;
        cam.m_NearClipPlane = 0.1f;
        cam.m_FarClipPlane = 1000f;
        file.Objects.Add(cam);
        file.ObjectsDic[camId] = cam;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)classId,
            typeID = (int)classId,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goId, byte enabled,
        long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goId);
        bw.Write(enabled);
        bw.Write(new byte[3]);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType { classID = (int)ClassIDType.MonoBehaviour, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            typeID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;

        var mb = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
        mb.assetsFile = file;
        mb.m_PathID = pathId;
        mb.type = ClassIDType.MonoBehaviour;
        mb.serializedType = st;
        mb.byteSize = (uint)size;
        mb.m_GameObject = new PPtr<GameObject>(0, goId, file);
        mb.m_Enabled = enabled;
        mb.m_Script = new PPtr<MonoScript>(0, scriptPathId, file);
        mb.m_Name = name;
        file.Objects.Add(mb);
        file.ObjectsDic[pathId] = mb;
    }

    private static void FinalizeBinaryFile(SerializedFile file, MemoryStream backing)
    {
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.fileName, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        foreach (var obj in file.Objects)
        {
            if (file.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) && info.byteSize > 0)
            {
                obj.reader = new ObjectReader(file.reader.Clone(), file, info);
            }
        }
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write(value ? (byte)1 : (byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter w)
    {
        w.Write(0);
        w.Write(0);
    }

    private static void WriteIntScalableSetting(BinaryWriter w, int v0, int v1, int v2, int v3)
    {
        w.Write(4);
        w.Write(v0); w.Write(v1); w.Write(v2); w.Write(v3);
        w.Write(0);
    }

    [Fact]
    public void DetectProjectRenderPipelineHint_DoesNotLeakActiveScenePipelineAcrossPlayers()
    {
        var (_, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: false);
        string sceneA = Path.Combine(playerA, "level0");
        string assetA = Path.Combine(playerA, "sharedassets0.assets");
        string assetB = Path.Combine(playerB, "sharedassets0.assets");

        var urpDesc = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp };
        var builtInDesc = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn };

        var samePlayerHint = global::AssetStudio.Avalonia.Services.Preview.MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: true,
            sceneUsesUniversalPipeline: true,
            sceneActiveRenderPipeline: "URP",
            projectSessionPipeline: "Built-in",
            currentAnalysisReportPipeline: null,
            currentAnalysisResultPipeline: null,
            sceneDescriptor: urpDesc,
            projectDescriptor: builtInDesc,
            activeSceneSourcePath: sceneA,
            assetSourcePath: assetA);
        Assert.Equal(global::AssetStudio.Avalonia.Services.Pipelines.RenderPipelineKind.Urp, samePlayerHint);

        var crossPlayerHint = global::AssetStudio.Avalonia.Services.Preview.MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: true,
            sceneUsesUniversalPipeline: true,
            sceneActiveRenderPipeline: "URP",
            projectSessionPipeline: "Built-in",
            currentAnalysisReportPipeline: null,
            currentAnalysisResultPipeline: null,
            sceneDescriptor: urpDesc,
            projectDescriptor: builtInDesc,
            activeSceneSourcePath: sceneA,
            assetSourcePath: assetB);
        Assert.Equal(global::AssetStudio.Avalonia.Services.Pipelines.RenderPipelineKind.BuiltIn, crossPlayerHint);

        var builtInSceneHint = global::AssetStudio.Avalonia.Services.Preview.MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: true,
            sceneUsesUniversalPipeline: false,
            sceneActiveRenderPipeline: "Built-in",
            projectSessionPipeline: "URP",
            currentAnalysisReportPipeline: null,
            currentAnalysisResultPipeline: null,
            sceneDescriptor: builtInDesc,
            projectDescriptor: urpDesc,
            activeSceneSourcePath: sceneA,
            assetSourcePath: assetA);
        Assert.Equal(global::AssetStudio.Avalonia.Services.Pipelines.RenderPipelineKind.BuiltIn, builtInSceneHint);
    }

    [Fact]
    public void SceneRenderingCoordinator_ResolveDiskPathForActiveScene_ScopesToActivePlayer()
    {
        var (root, playerA, playerB) = CreateTwoPlayerDirectories(createFiles: true);
        using var manager = new AssetsManager { ProjectRoot = root };
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        string levelA = Path.Combine(playerA, "level0");
        string levelB = Path.Combine(playerB, "level0");

        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 10, "AssetA", ClassIDType.Texture2D);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 10, "AssetB", ClassIDType.Texture2D);

        Assert.Equal(sharedA, global::AssetStudio.Avalonia.Services.Scene3D.SceneRenderingCoordinator.ResolveDiskPathForActiveScene(
            manager, "sharedassets0.assets", levelA, static _ => null));
        Assert.Equal(sharedB, global::AssetStudio.Avalonia.Services.Scene3D.SceneRenderingCoordinator.ResolveDiskPathForActiveScene(
            manager, "sharedassets0.assets", levelB, static _ => null));

        string? rejectedCrossPlayerFallback = global::AssetStudio.Avalonia.Services.Scene3D.SceneRenderingCoordinator.ResolveDiskPathForActiveScene(
            manager, "unindexed.assets", levelA, _ => sharedB);
        Assert.Null(rejectedCrossPlayerFallback);

        string? acceptedSamePlayerFallback = global::AssetStudio.Avalonia.Services.Scene3D.SceneRenderingCoordinator.ResolveDiskPathForActiveScene(
            manager, "unindexed.assets", levelA, _ => sharedA);
        Assert.Equal(sharedA, acceptedSamePlayerFallback);
    }
}
