#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Settings;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class ProjectAndTabIsolationTests
{
    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static string Fixture60005BundlePath =>
        Path.Combine(LocateRepoRoot(), "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "fixture", "StandaloneWindows64", "lz4", "fixture");

    private static string Fixture20223StandaloneAssetsPath =>
        Path.Combine(LocateRepoRoot(), "AssetStudio.Tests", "Fixtures", "Unity", "2022.3", "player-mono", "sharedassets0.assets");

    private static string Fixture60005AnimatedMeshBundlePath =>
        Path.Combine(LocateRepoRoot(), "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "animated-mesh", "sail.bundle");

    private static AssetItem CreateTestAssetItem(string name, long pathId, ClassIDType type, string sourceFile = "test.assets")
    {
        var handle = new AssetHandle
        {
            Name = name,
            PathID = pathId,
            Type = type,
            SerializedFileName = sourceFile
        };
        return new AssetItem(handle) { TypeString = type.ToString() };
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(TempTestDir temp, IUiDispatcher? uiDispatcher = null)
    {
        return new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(temp.Root, "project-analysis"))
        });
    }

    [Fact]
    public async Task TwoConcurrentProjects_RealFixtures_ZeroCrossProjectStateOrCacheLeakage()
    {
        using var temp = new TempTestDir("isolation-two-projects-");
        Assert.True(File.Exists(Fixture60005BundlePath), $"Missing real fixture: {Fixture60005BundlePath}");
        Assert.True(File.Exists(Fixture20223StandaloneAssetsPath), $"Missing real fixture: {Fixture20223StandaloneAssetsPath}");

        var projectACacheDir = temp.CreateSubDir("sqlite-a");
        var projectBCacheDir = temp.CreateSubDir("sqlite-b");
        var projectABundleCacheDir = temp.CreateSubDir("bundle-cache-a");
        var projectBBundleCacheDir = temp.CreateSubDir("bundle-cache-b");
        var projectARoot = Path.GetDirectoryName(Fixture60005BundlePath)!;
        var projectBRoot = Path.GetDirectoryName(Fixture20223StandaloneAssetsPath)!;

        var loggerA = new CapturingLogger();
        var loggerB = new CapturingLogger();
        var progressA = new List<int>();
        var progressB = new List<int>();

        using var root = CreateIsolatedCompositionRoot(temp);
        var registry = root.ProjectSessionRegistry;

        var sessionA = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "project-a-6000-5",
            ProjectRootPath = projectARoot,
            IndexCacheDirectory = projectACacheDir,
            IsLazyMode = false
        }, activate: true);

        var sessionB = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "project-b-2022-3",
            ProjectRootPath = projectBRoot,
            IndexCacheDirectory = projectBCacheDir,
            IsLazyMode = false
        }, activate: false);

        var scopeA = sessionA.ProjectSession;
        var scopeB = sessionB.ProjectSession;

        Assert.NotEqual(scopeA.SessionId, scopeB.SessionId);
        Assert.NotSame(scopeA.AssetsManager, scopeB.AssetsManager);
        Assert.NotSame(scopeA.ProjectIndex, scopeB.ProjectIndex);
        Assert.NotSame(scopeA.SqliteIndexCache, scopeB.SqliteIndexCache);
        Assert.NotSame(scopeA.AssemblyLoader, scopeB.AssemblyLoader);
        Assert.NotSame(scopeA.ShaderSceneCache, scopeB.ShaderSceneCache);
        Assert.NotSame(scopeA.ModBatchQueue, scopeB.ModBatchQueue);
        Assert.NotSame(scopeA.NavigationHistory, scopeB.NavigationHistory);
        Assert.NotSame(scopeA.Selection, scopeB.Selection);
        Assert.NotSame(scopeA.LoadState, scopeB.LoadState);
        Assert.NotSame(scopeA.ExportState, scopeB.ExportState);
        Assert.NotSame(scopeA.RelationCaches, scopeB.RelationCaches);
        Assert.NotSame(scopeA.SceneHierarchyState, scopeB.SceneHierarchyState);

        scopeA.AssetsManager.InstanceLogger = loggerA;
        scopeA.AssetsManager.InstanceProgress = new SynchronousProgress(v => progressA.Add(v));
        scopeA.AssetsManager.InstanceCacheDirectory = projectABundleCacheDir;
        scopeA.AssetsManager.InstanceDisableMemoryPressureCheck = true;

        scopeB.AssetsManager.InstanceLogger = loggerB;
        scopeB.AssetsManager.InstanceProgress = new SynchronousProgress(v => progressB.Add(v));
        scopeB.AssetsManager.InstanceCacheDirectory = projectBBundleCacheDir;
        scopeB.AssetsManager.InstanceDisableMemoryPressureCheck = true;

        var loadTaskA = Task.Run(() => scopeA.AssetsManager.LoadFiles(Fixture60005BundlePath));
        var loadTaskB = Task.Run(() => scopeB.AssetsManager.LoadFiles(Fixture20223StandaloneAssetsPath));
        await Task.WhenAll(loadTaskA, loadTaskB);

        Assert.NotEmpty(scopeA.AssetsManager.assetsFileList);
        Assert.NotEmpty(scopeB.AssetsManager.assetsFileList);
        var countObjectsA = scopeA.AssetsManager.assetsFileList.Sum(static f => f.Objects.Count);
        var countObjectsB = scopeB.AssetsManager.assetsFileList.Sum(static f => f.Objects.Count);
        Assert.True(countObjectsA > 0, "Project A 6000.5 fixture must load real Unity objects.");
        Assert.True(countObjectsB > 0, "Project B 2022.3 fixture must load real Unity objects.");

        var fileNamesA = scopeA.AssetsManager.assetsFileList.Select(static f => f.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fileNamesB = scopeB.AssetsManager.assetsFileList.Select(static f => f.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("sharedassets0.assets", fileNamesB);
        Assert.DoesNotContain("sharedassets0.assets", fileNamesA);

        scopeA.AssetsManager.InstanceShouldStopLoading = true;
        Assert.False(scopeB.AssetsManager.InstanceShouldStopLoading);
        Assert.Equal(projectABundleCacheDir, scopeA.AssetsManager.InstanceCacheDirectory);
        Assert.Equal(projectBBundleCacheDir, scopeB.AssetsManager.InstanceCacheDirectory);
        Assert.NotEmpty(loggerA.Messages);
        Assert.NotEmpty(loggerB.Messages);

        scopeA.Selection.SelectedAssetUniqueId = "projectA#101";
        scopeA.Selection.ActiveSearchQuery = "hero_shader";
        scopeA.Selection.SelectedClassTypes.Add(ClassIDType.Texture2D);
        scopeA.Selection.SortColumn = "Size";
        scopeA.Selection.SortDescending = true;

        scopeB.Selection.SelectedAssetUniqueId = "projectB#202";
        scopeB.Selection.ActiveSearchQuery = "terrain_mat";
        scopeB.Selection.SelectedClassTypes.Add(ClassIDType.Material);

        Assert.Equal("projectB#202", scopeB.Selection.SelectedAssetUniqueId);
        Assert.Equal("terrain_mat", scopeB.Selection.ActiveSearchQuery);
        Assert.Single(scopeB.Selection.SelectedClassTypes);
        Assert.Contains(ClassIDType.Material, scopeB.Selection.SelectedClassTypes);
        Assert.DoesNotContain(ClassIDType.Texture2D, scopeB.Selection.SelectedClassTypes);

        using var previewVmA = new PreviewSessionViewModel(
            dispatchToUi: static a => a(),
            dialogueCardBuilder: null,
            textureMipmap: null,
            textureArraySlice: null,
            navigationHistory: scopeA.NavigationHistory);
        using var previewVmB = new PreviewSessionViewModel(
            dispatchToUi: static a => a(),
            dialogueCardBuilder: null,
            textureMipmap: null,
            textureArraySlice: null,
            navigationHistory: scopeB.NavigationHistory);

        previewVmA.ShaderPreview.SetSceneCache(scopeA.ShaderSceneCache);
        previewVmB.ShaderPreview.SetSceneCache(scopeB.ShaderSceneCache);
        Assert.Same(scopeA.ShaderSceneCache, previewVmA.ShaderPreview.SceneCache);
        Assert.Same(scopeB.ShaderSceneCache, previewVmB.ShaderPreview.SceneCache);

        scopeA.NavigationHistory.Push(new AssetNavigationEntry
        {
            AssetUniqueId = "a#1",
            Name = "HeroTex",
            AssetType = ClassIDType.Texture2D,
            PathId = 1,
            SerializedFileName = "bundleA"
        });
        scopeA.NavigationHistory.Push(new AssetNavigationEntry
        {
            AssetUniqueId = "a#2",
            Name = "HeroMesh",
            AssetType = ClassIDType.Mesh,
            PathId = 2,
            SerializedFileName = "bundleA"
        });
        Assert.True(scopeA.NavigationHistory.CanGoBack);
        Assert.False(scopeB.NavigationHistory.CanGoBack);

        var modEditA = ModBatchQueuedItem.Create(
            Fixture60005BundlePath,
            scopeA.AssetsManager.assetsFileList[0].fileName,
            "TextAsset",
            "notes_a",
            12345,
            "project A edit",
            new BatchTextAssetEdit(scopeA.AssetsManager.assetsFileList[0].fileName, 12345, Encoding.UTF8.GetBytes("A")));
        var modEditB = ModBatchQueuedItem.Create(
            Fixture20223StandaloneAssetsPath,
            "sharedassets0.assets",
            "TextAsset",
            "notes_b",
            67890,
            "project B edit",
            new BatchTextAssetEdit("sharedassets0.assets", 67890, Encoding.UTF8.GetBytes("B")));

        var modCoordA = new ModdingCoordinator(scopeA.ModBatchQueue);
        var modCoordB = new ModdingCoordinator(scopeB.ModBatchQueue);
        modCoordA.ResolveBatchQueue().Enqueue(modEditA);
        modCoordB.ResolveBatchQueue().Enqueue(modEditB);
        var queueSnapA = scopeA.ModBatchQueue.GetSnapshot();
        var queueSnapB = scopeB.ModBatchQueue.GetSnapshot();
        Assert.Single(queueSnapA);
        Assert.Single(queueSnapB);
        Assert.Equal("notes_a", queueSnapA[0].AssetName);
        Assert.Equal("notes_b", queueSnapB[0].AssetName);

        var texKeyA = new ShaderPreviewSceneCache.TextureCacheKey("bundleA", 111, false);
        var texKeyB = new ShaderPreviewSceneCache.TextureCacheKey("sharedassets0.assets", 222, false);
        var sharedCanaryKey = new ShaderPreviewSceneCache.TextureCacheKey("shared_canary", 999, false);

        static ShaderPreviewTexture MakeTestTex(string tag) =>
            new(2, 2, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[16], 1, 0, 1, 0f) { AssetCacheKey = tag };

        scopeA.ShaderSceneCache.GetOrAddTexture(texKeyA, static () => MakeTestTex("A"));
        scopeB.ShaderSceneCache.GetOrAddTexture(texKeyB, static () => MakeTestTex("B"));
        ShaderPreviewSceneCache.Shared.GetOrAddTexture(sharedCanaryKey, static () => MakeTestTex("SHARED"));

        Assert.True(scopeA.ShaderSceneCache.TryGetTexture(texKeyA, out _));
        Assert.False(scopeB.ShaderSceneCache.TryGetTexture(texKeyA, out _));
        Assert.True(scopeB.ShaderSceneCache.TryGetTexture(texKeyB, out _));
        Assert.False(scopeA.ShaderSceneCache.TryGetTexture(texKeyB, out _));

        scopeA.RelationCaches.ActivePreviewDependencyFileNames.Add("depA.assets");
        scopeB.RelationCaches.ActivePreviewDependencyFileNames.Add("depB.assets");
        scopeA.LoadState.LastLoadedPaths = new[] { Fixture60005BundlePath };
        scopeB.LoadState.LastLoadedPaths = new[] { Fixture20223StandaloneAssetsPath };
        scopeA.ExportState.BeginExport(Path.Combine(temp.Root, "export-a"));
        scopeB.ExportState.BeginExport(Path.Combine(temp.Root, "export-b"));

        var scanB = ProjectScanner.ScanFolder(projectBRoot);
        Assert.NotNull(scanB);
        var sigB = scopeB.SqliteIndexCache.GetFolderSignature(scanB);
        Assert.False(string.IsNullOrWhiteSpace(sigB));

        Assert.True(ActiveSessionRegistry.HasOtherActiveSessions(scopeA));
        Assert.True(await registry.CloseSessionAsync(sessionA.SessionId));

        Assert.True(sessionA.IsDisposed);
        Assert.True(scopeA.IsDisposed);
        Assert.True(scopeA.CancellationToken.IsCancellationRequested);
        Assert.Empty(scopeA.AssetsManager.assetsFileList);
        Assert.Empty(scopeA.RelationCaches.ActivePreviewDependencyFileNames);
        Assert.Equal(0, scopeA.ShaderSceneCache.TextureCount);

        Assert.True(ActiveSessionRegistry.HasActiveSessions);
        Assert.False(sessionB.IsDisposed);
        Assert.False(scopeB.IsDisposed);
        Assert.False(scopeB.CancellationToken.IsCancellationRequested);
        Assert.NotEmpty(scopeB.AssetsManager.assetsFileList);
        Assert.Equal(countObjectsB, scopeB.AssetsManager.assetsFileList.Sum(static f => f.Objects.Count));
        Assert.True(scopeB.ShaderSceneCache.TryGetTexture(texKeyB, out _));
        Assert.Contains("depB.assets", scopeB.RelationCaches.ActivePreviewDependencyFileNames);
        var queueSnapBAfter = scopeB.ModBatchQueue.GetSnapshot();
        Assert.Single(queueSnapBAfter);
        Assert.Equal("notes_b", queueSnapBAfter[0].AssetName);
        Assert.True(
            ShaderPreviewSceneCache.Shared.TryGetTexture(sharedCanaryKey, out _),
            "Closing Project A while Project B is open must NOT clear process-wide ShaderPreviewSceneCache.Shared.");

        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
        Assert.True(
            ShaderPreviewSceneCache.Shared.TryGetTexture(sharedCanaryKey, out _),
            "Memory reclaimer must preserve shared caches while sibling Project B remains registered.");

        var scanBAfter = ProjectScanner.ScanFolder(projectBRoot);
        Assert.Equal(sigB, scopeB.SqliteIndexCache.GetFolderSignature(scanBAfter));

        Assert.True(await registry.CloseSessionAsync(sessionB.SessionId));
        Assert.True(sessionB.IsDisposed);
        Assert.False(ActiveSessionRegistry.HasActiveSessions);

        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
        Assert.False(ShaderPreviewSceneCache.Shared.TryGetTexture(sharedCanaryKey, out _));
    }

    [Fact]
    public void All13PerTabStateCategories_CaptureRestoreAndPersistRoundTrip_WithZeroTabBleed()
    {
        using var temp = new TempTestDir("isolation-13-categories-");
        var deferredUi = new DeferredTestUiDispatcher();
        using var root = CreateIsolatedCompositionRoot(temp, deferredUi);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-tab-state",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var host = new RichWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, deferredUi);
        coordinator.Initialize();

        var assetA = CreateTestAssetItem("HeroAvatar", 1001, ClassIDType.Mesh, "a.assets");
        var assetA2 = CreateTestAssetItem("HeroTex", 1002, ClassIDType.Texture2D, "a.assets");
        var assetB = CreateTestAssetItem("VillainMat", 2001, ClassIDType.Material, "b.assets");
        var assetB2 = CreateTestAssetItem("VillainClip", 2002, ClassIDType.AnimationClip, "b.assets");
        mainVm.AssetList.EagerExportableAssets = new List<AssetItem> { assetA, assetA2, assetB, assetB2 };

        var classMesh = new AssetClassItem { ClassID = (int)ClassIDType.Mesh, Name = "Mesh", UnityVersion = "6000.5", SourceFile = "a.assets", SourceKind = "Serialized" };
        var classMat = new AssetClassItem { ClassID = (int)ClassIDType.Material, Name = "Material", UnityVersion = "6000.5", SourceFile = "b.assets", SourceKind = "Serialized" };
        mainVm.AssetList.SetAssetClasses(new List<AssetClassItem> { classMesh, classMat });

        var node1 = new GameObjectNode { Name = "RootA", CachedGameObjectPathId = 101, CachedSerializedFileName = "sceneA" };
        var node2 = new GameObjectNode { Name = "ChildA", CachedGameObjectPathId = 102, CachedSerializedFileName = "sceneA" };
        var node3 = new GameObjectNode { Name = "RootB", CachedGameObjectPathId = 201, CachedSerializedFileName = "sceneB" };
        node1.AddChild(node2);
        host.SceneRoots.Add(node1);
        host.SceneRoots.Add(node3);

        var folderA = new ContainerTreeNode("Characters", "assets/characters", isFolder: true);
        var leafA = new ContainerTreeNode("hero.prefab", "assets/characters/hero.prefab", isFolder: false, pathId: 1001, serializedFileName: "a.assets");
        folderA.Children.Add(leafA);
        var folderB = new ContainerTreeNode("Environments", "assets/environments", isFolder: true);
        var leafB = new ContainerTreeNode("cave.mat", "assets/environments/cave.mat", isFolder: false, pathId: 2001, serializedFileName: "b.assets");
        folderB.Children.Add(leafB);
        mainVm.SceneHierarchy.ContainerNodes.ReplaceAll(new[] { folderA, folderB });

        var bsSmile = new MeshBlendShapeChannelViewModel(0, "Face", "Smile", 0.0, 0.0, 100.0, false, null);
        var bsBlink = new MeshBlendShapeChannelViewModel(1, "Face", "Blink", 0.0, 0.0, 100.0, false, null);
        mainVm.MeshPreview.SetBlendShapes(new[] { bsSmile, bsBlink });

        var matSlot0 = new MeshMaterialPreviewSlot
        {
            SlotIndex = 0,
            MaterialName = "BodyMat",
            BaseColor = new OpenTK.Mathematics.Vector4(1f, 1f, 1f, 1f),
            CurrentColor = new OpenTK.Mathematics.Vector4(1f, 1f, 1f, 1f)
        };
        mainVm.MeshPreview.SetMaterialSlots(new[] { matSlot0 });

        var animCandA = new PreviewCandidateItem { Label = "WalkClip", AvatarId = "avA", MeshId = "mA" };
        var animCandB = new PreviewCandidateItem { Label = "IdleClip", AvatarId = "avB", MeshId = "mB" };
        mainVm.MeshPreview.AvailableAnimations.ReplaceAll(new[] { animCandA, animCandB });
        mainVm.PreviewSession.SetCandidates(new[] { animCandA, animCandB }, animCandA, "Model");

        var tabA = mainVm.WorkspaceTabs.ActiveTab!;
        coordinator.OnAssetSelected(assetA);

        host.MultiSelectedKeys = new[] { "a#1001", "a#1002" };
        host.SelectedAssetClassKey = WorkspaceTabStateCapturer.BuildAssetClassKey(classMesh);
        host.SelectedContainerNode = leafA;
        mainVm.SceneHierarchy.SelectedContainerNode = leafA;
        host.ScrollOffsets = new WorkspaceTabExtendedScrollOffsets(111.5, 222.5, 333.5, 44.5, 55.5, 66.5, 77.5, 88.5);
        mainVm.SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
        mainVm.SceneHierarchy.SearchQuery = "HeroRoot";
        host.NextSearchMatchIndex = 3;
        node1.IsExpanded = true;
        node2.IsExpanded = true;
        node3.IsExpanded = false;
        folderA.IsExpanded = true;
        folderB.IsExpanded = false;

        var viewMatA = Enumerable.Range(1, 16).Select(static i => (float)i).ToArray();
        var modelMatA = Enumerable.Range(17, 16).Select(static i => (float)i).ToArray();
        host.AssetCamera = new WorkspaceTabAssetCameraCapture(true, 1.25f, -0.35f, 6.5f, 1f, 2f, 3f, 45f, true, viewMatA, modelMatA);
        host.ShaderCamera = (0.4f, 0.2f, 3.5f, 0.1f, -0.2f);
        host.TextureViewport = new WorkspaceTab2DViewportCapture(true, 12.0, -8.0, 2.25);
        host.Live2DViewport = new WorkspaceTab2DViewportCapture(true, 5.0, -3.0, 1.5);
        mainVm.UiCanvasPreview.IsActive = true;
        mainVm.UiCanvasPreview.PanX = 24f;
        mainVm.UiCanvasPreview.PanY = -12f;
        mainVm.UiCanvasPreview.Zoom = 1.75;
        mainVm.UiCanvasPreview.ShowBounds = true;
        mainVm.UiCanvasPreview.ShowAnchors = true;
        mainVm.UiCanvasPreview.ShowInactive = true;
        mainVm.ParticleSystemPreview.IsActive = true;
        mainVm.ParticleSystemPreview.Camera.YawDeg = 72f;
        mainVm.ParticleSystemPreview.Camera.PitchDeg = 18f;
        mainVm.ParticleSystemPreview.Camera.Distance = 12f;
        mainVm.ParticleSystemPreview.Camera.Target = new global::System.Numerics.Vector3(1f, 2f, 3f);
        mainVm.ParticleSystemPreview.ShowGrid = false;
        mainVm.ParticleSystemPreview.CurrentTimeSeconds = 1.8;
        mainVm.ParticleSystemPreview.IsPlaying = true;
        mainVm.ParticleSystemPreview.PlaybackSpeed = 1.5;

        host.TransformState = new WorkspaceTabTransformCapture(2, "Rotate", "Local", new[] { "sceneA#101" });

        mainVm.MeshPreview.SelectedAnimation = animCandA;
        mainVm.MeshPreview.SetAnimationState(isLoaded: true, clipName: "WalkClip", durationSeconds: 3.0, currentTimeSeconds: 1.25, isPlaying: true);
        mainVm.MeshPreview.SetPlaybackSpeed(1.5);
        mainVm.MeshPreview.IsLooping = false;
        mainVm.MediaPlayback.BeginAudioLoad("bgm");
        mainVm.MediaPlayback.UpdatePosition(42.5);
        mainVm.MediaPlayback.SetVolume(65);
        mainVm.MediaPlayback.SetMuted(true);
        mainVm.MediaPlayback.SetLooping(true);
        bsSmile.Weight = 78.5;
        bsBlink.Weight = 12.0;

        mainVm.MeshPreview.WireframeMode = 2;
        mainVm.MeshPreview.ShadeMode = 1;
        mainVm.MeshPreview.NormalMode = 1;
        mainVm.MeshPreview.ShowMesh = true;
        mainVm.MeshPreview.UseTextures = false;
        mainVm.MeshPreview.ShowSkeleton = true;
        mainVm.MeshPreview.SkeletonXRay = true;
        mainVm.MeshPreview.ViewPreset = MeshPreviewViewPreset.Back;
        mainVm.MeshPreview.BoneScale = 2.4;
        mainVm.MeshPreview.MeshDensityPercent = 65.0;
        mainVm.MeshPreview.ShowFullModelGroup = false;
        mainVm.MeshPreview.IncludeInactiveFullObjectParts = true;
        matSlot0.CurrentColor = new OpenTK.Mathematics.Vector4(0.8f, 0.4f, 0.2f, 0.9f);
        mainVm.PreviewSession.ChannelMask = PreviewChannelMask.Red | PreviewChannelMask.Green;
        mainVm.PreviewSession.DialogueDisplayMode = TextAssetDisplayMode.Text;
        mainVm.Scene3DPreview.EnableShadows = false;
        mainVm.Scene3DPreview.EnableSkybox = false;
        mainVm.Scene3DPreview.EnableSceneFog = false;

        mainVm.AssetList.SortColumn = "Size";
        mainVm.AssetList.SortDescending = true;
        mainVm.AssetList.ClassFilterOverride = classMesh;
        mainVm.AssetList.ViewMode = AssetListViewMode.Gallery;
        mainVm.AssetList.GalleryTileSize = AssetGalleryTileSize.Large;
        host.SearchBoxText = "hero";
        mainVm.PreviewSession.IsMonoBehaviourJsonMode = true;
        mainVm.PreviewSession.MonoBehaviourFilterText = "hp";
        mainVm.PreviewSession.InspectorFilterText = "Skinned";
        mainVm.PreviewSession.ReferencesFilterText = "tex";
        mainVm.PreviewSession.ActiveReferencesTypeFilter = ReferencesTypeFilter.Textures;
        mainVm.PreviewSession.ScriptSearchText = "Update";
        mainVm.PreviewSession.IsScriptWordWrapEnabled = false;
        host.ExpandedInspectorSections = new[] { "PreviewInfo", "BlendShapes" };

        mainVm.WorkspaceLayout.ShowLeftPane = false;
        mainVm.WorkspaceLayout.LeftPaneWidthRatio = 0.27;
        mainVm.PreviewSession.IsInfoExpanded = false;
        mainVm.MeshPreview.IsControlsExpanded = false;
        mainVm.MeshPreview.IsBlendShapesExpanded = true;
        mainVm.PreviewSession.IsVisualReferencesExpanded = false;
        mainVm.PreviewSession.IsAssemblyExplorerVisible = true;
        host.DockedEditorMetadata = new WorkspaceTabDockedEditorMetadata("Material", "a#1001", true);
        mainVm.PreviewSession.ComputeShaderPreview.ActiveViewTab = ComputeShaderViewTab.Disassembly;

        var tabB = mainVm.WorkspaceTabs.OpenNewTab();
        deferredUi.DrainAll();
        coordinator.OnAssetSelected(assetB);

        host.MultiSelectedKeys = new[] { "b#2001" };
        host.SelectedAssetClassKey = WorkspaceTabStateCapturer.BuildAssetClassKey(classMat);
        host.SelectedContainerNode = leafB;
        mainVm.SceneHierarchy.SelectedContainerNode = leafB;
        host.ScrollOffsets = new WorkspaceTabExtendedScrollOffsets(5.0, 10.0, 15.0, 20.0, 25.0, 30.0, 35.0, 40.0);
        mainVm.SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Containers);
        mainVm.SceneHierarchy.SearchQuery = "Villain";
        host.NextSearchMatchIndex = 1;
        node1.IsExpanded = false;
        node2.IsExpanded = false;
        node3.IsExpanded = true;
        folderA.IsExpanded = false;
        folderB.IsExpanded = true;
        host.AssetCamera = new WorkspaceTabAssetCameraCapture(true, -0.5f, 0.2f, 2.0f, 0f, 0f, 0f, 60f, false, null, null);
        host.TransformState = new WorkspaceTabTransformCapture(0, "Translate", "World", Array.Empty<string>());
        bsSmile.Weight = 0.0;
        bsBlink.Weight = 45.0;
        mainVm.MeshPreview.WireframeMode = 0;
        mainVm.MeshPreview.UseTextures = true;
        mainVm.MeshPreview.ShowSkeleton = false;
        mainVm.AssetList.SortColumn = "Name";
        mainVm.AssetList.SortDescending = false;
        mainVm.AssetList.ClassFilterOverride = classMat;
        mainVm.AssetList.ViewMode = AssetListViewMode.Table;
        host.SearchBoxText = "villain";
        mainVm.PreviewSession.IsMonoBehaviourJsonMode = false;
        mainVm.PreviewSession.ScriptSearchText = "Awake";
        mainVm.WorkspaceLayout.ShowLeftPane = true;
        mainVm.WorkspaceLayout.LeftPaneWidthRatio = 0.42;
        host.DockedEditorMetadata = default;

        Assert.True(mainVm.WorkspaceTabs.ActivateTab(tabA.TabId));
        deferredUi.DrainAll();

        Assert.True(node1.IsExpanded, "Tab A root node must expand.");
        Assert.True(node2.IsExpanded, "Tab A child node must expand.");
        Assert.False(node3.IsExpanded, "Tab B expanded node must be explicitly COLLAPSED when switching to Tab A.");
        Assert.True(folderA.IsExpanded, "Tab A container folder must expand.");
        Assert.False(folderB.IsExpanded, "Tab B container folder must be explicitly COLLAPSED when switching to Tab A.");

        Assert.Equal(111.5, host.RestoredScrollOffsets.AssetListY, 3);
        Assert.Equal(222.5, host.RestoredScrollOffsets.SceneTreeY, 3);
        Assert.Equal(333.5, host.RestoredScrollOffsets.ContainerTreeY, 3);
        Assert.Equal(44.5, host.RestoredScrollOffsets.AssetClassesY, 3);
        Assert.Equal(55.5, host.RestoredScrollOffsets.GalleryY, 3);
        Assert.Equal(66.5, host.RestoredScrollOffsets.TextDumpY, 3);
        Assert.Equal(77.5, host.RestoredScrollOffsets.ScriptY, 3);
        Assert.Equal(88.5, host.RestoredScrollOffsets.ReferencesY, 3);

        Assert.Equal(SceneHierarchyViewMode.Scenes, mainVm.SceneHierarchy.ActiveMode);
        Assert.Equal("HeroRoot", mainVm.SceneHierarchy.SearchQuery);
        Assert.Equal(3, host.NextSearchMatchIndex);
        Assert.Equal("Size", mainVm.AssetList.SortColumn);
        Assert.True(mainVm.AssetList.SortDescending);
        Assert.Equal(AssetListViewMode.Gallery, mainVm.AssetList.ViewMode);
        Assert.Equal(AssetGalleryTileSize.Large, mainVm.AssetList.GalleryTileSize);
        Assert.Equal("hero", host.SearchBoxText);
        Assert.True(mainVm.PreviewSession.IsMonoBehaviourJsonMode);
        Assert.Equal("hp", mainVm.PreviewSession.MonoBehaviourFilterText);
        Assert.Equal("Skinned", mainVm.PreviewSession.InspectorFilterText);
        Assert.Equal("tex", mainVm.PreviewSession.ReferencesFilterText);
        Assert.Equal(ReferencesTypeFilter.Textures, mainVm.PreviewSession.ActiveReferencesTypeFilter);
        Assert.Equal("Update", mainVm.PreviewSession.ScriptSearchText);
        Assert.False(mainVm.PreviewSession.IsScriptWordWrapEnabled);
        Assert.Equal(new[] { "PreviewInfo", "BlendShapes" }, host.RestoredExpandedInspectorSections);
        Assert.Equal(new[] { "a#1001", "a#1002" }, host.RestoredMultiSelectedKeys);
        Assert.False(mainVm.WorkspaceLayout.ShowLeftPane);
        Assert.Equal(0.27, mainVm.WorkspaceLayout.LeftPaneWidthRatio, 3);
        Assert.False(mainVm.PreviewSession.IsInfoExpanded);
        Assert.False(mainVm.MeshPreview.IsControlsExpanded);
        Assert.True(mainVm.MeshPreview.IsBlendShapesExpanded);
        Assert.False(mainVm.PreviewSession.IsVisualReferencesExpanded);
        Assert.True(mainVm.PreviewSession.IsAssemblyExplorerVisible);
        Assert.Equal(2, mainVm.MeshPreview.WireframeMode);
        Assert.Equal(1, mainVm.MeshPreview.ShadeMode);
        Assert.Equal(1, mainVm.MeshPreview.NormalMode);
        Assert.False(mainVm.MeshPreview.UseTextures);
        Assert.True(mainVm.MeshPreview.ShowSkeleton);
        Assert.True(mainVm.MeshPreview.SkeletonXRay);
        Assert.Equal(MeshPreviewViewPreset.Back, mainVm.MeshPreview.ViewPreset);
        Assert.Equal(2.4, mainVm.MeshPreview.BoneScale, 3);
        Assert.Equal(65.0, mainVm.MeshPreview.MeshDensityPercent, 3);
        Assert.False(mainVm.MeshPreview.ShowFullModelGroup);
        Assert.True(mainVm.MeshPreview.IncludeInactiveFullObjectParts);
        Assert.False(mainVm.Scene3DPreview.EnableShadows);
        Assert.False(mainVm.Scene3DPreview.EnableSkybox);
        Assert.False(mainVm.Scene3DPreview.EnableSceneFog);
        Assert.Equal(ComputeShaderViewTab.Disassembly, mainVm.PreviewSession.ComputeShaderPreview.ActiveViewTab);

        Assert.NotNull(coordinator.PendingPostLoadRestore);
        Assert.True(coordinator.ApplyPendingPostLoadStateForActiveTab());

        Assert.True(host.RestoredAssetCamera.HasOrbit);
        Assert.Equal(1.25f, host.RestoredAssetCamera.Yaw, 3);
        Assert.Equal(-0.35f, host.RestoredAssetCamera.Pitch, 3);
        Assert.Equal(6.5f, host.RestoredAssetCamera.Distance, 3);
        Assert.Equal(45f, host.RestoredAssetCamera.FieldOfViewDegrees, 3);
        Assert.Equal(viewMatA, host.RestoredAssetCamera.ViewMatrix16);
        Assert.Equal(modelMatA, host.RestoredAssetCamera.ModelMatrix16);
        Assert.Equal(2, host.RestoredTransformState.FocusedSubMeshIndex);
        Assert.Equal("Rotate", host.RestoredTransformState.GizmoMode);
        Assert.Equal("Local", host.RestoredTransformState.GizmoSpace);
        Assert.Equal("WalkClip", host.RestoredAnimationState?.ActiveClipUniqueId);
        Assert.Equal(1.25, host.RestoredAnimationState?.CurrentTimeSeconds ?? -1.0, 3);
        Assert.True(host.RestoredAnimationState?.IsPlaying);
        Assert.Equal(78.5, bsSmile.Weight, 2);
        Assert.Equal(12.0, bsBlink.Weight, 2);
        Assert.Equal(0.8f, matSlot0.CurrentColor.X, 3);
        Assert.Equal(42.5, host.RestoredMediaPositionSeconds, 3);
        Assert.Equal("Material", host.RestoredDockedEditorMetadata.Kind);
        Assert.Equal("a#1001", host.RestoredDockedEditorMetadata.TargetId);
        Assert.True(host.RestoredDockedEditorMetadata.HasUnsavedChanges);

        Assert.True(mainVm.WorkspaceTabs.ActivateTab(tabB.TabId));
        deferredUi.DrainAll();
        Assert.True(coordinator.ApplyPendingPostLoadStateForActiveTab());
        Assert.False(node1.IsExpanded, "Tab A expanded node1 must collapse when switching to Tab B.");
        Assert.False(node2.IsExpanded, "Tab A expanded node2 must collapse when switching to Tab B.");
        Assert.True(node3.IsExpanded, "Tab B expanded node3 must restore.");
        Assert.False(folderA.IsExpanded, "Tab A container folder must collapse when switching to Tab B.");
        Assert.True(folderB.IsExpanded, "Tab B container folder must restore.");
        Assert.Equal(0.0, bsSmile.Weight, 2);
        Assert.Equal(45.0, bsBlink.Weight, 2);

        coordinator.SnapshotAndSaveIfReady();
        var exportedJson = mainVm.WorkspaceTabs.ExportSnapshotJson();
        using var importedTabs = new WorkspaceTabsViewModel(store: null);
        Assert.True(importedTabs.ImportSnapshotJson(exportedJson, persist: false));
        Assert.Equal(2, importedTabs.TabCount);

        var importedTabA = importedTabs.FindTabById(tabA.TabId);
        Assert.NotNull(importedTabA?.ExtendedState);
        Assert.Equal(111.5, importedTabA!.ExtendedState!.Scroll.AssetListY, 3);
        Assert.Equal(1.25f, importedTabA.ExtendedState.OrbitCamera.Yaw, 3);
        Assert.Equal(2, importedTabA.ExtendedState.Transform.FocusedSubMeshIndex);
        Assert.Equal(78.5f, importedTabA.ExtendedState.Animation.BlendShapeWeights["Smile"], 2);
        Assert.Equal(2, importedTabA.ExtendedState.Visualization.WireframeMode);
        Assert.Equal("Update", importedTabA.ExtendedState.Inspector.ScriptSearchText);
        Assert.Equal("Material", importedTabA.ExtendedState.Panels.ActiveDockedEditorKind);
        Assert.Equal((int)ComputeShaderViewTab.Disassembly, importedTabA.ExtendedState.PreviewSpecific.ComputeShaderActiveViewTab);
    }

    [Fact]
    public async Task StaleAsyncRejection_UnifiedExecutionContextToken_RejectsAcrossAllBackgroundPipelines()
    {
        using var temp = new TempTestDir("isolation-stale-async-");
        var deferredUi = new DeferredTestUiDispatcher();

        var token1 = ExecutionContextToken.CreateSession("session-1", 1L, "op-1").WithTab("tab-a", 10L).WithRequest(100L);
        var token2 = ExecutionContextToken.CreateSession("session-2", 2L, "op-1").WithTab("tab-a", 10L).WithRequest(100L);
        var token1TabB = token1.WithTab("tab-b", 11L);
        var token1Req2 = token1.WithRequest(101L);

        Assert.True(ExecutionContextValidator.IsCurrent(token1, token1));
        Assert.False(ExecutionContextValidator.IsCurrent(token1, token2));
        Assert.False(ExecutionContextValidator.IsTabCurrent(token1, token1TabB));
        Assert.False(ExecutionContextValidator.IsCurrent(token1, token1Req2));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            Assert.False(ExecutionContextValidator.IsCurrent(token1, token1, canceled.Token));
        }

        // 1. OperationCoordinator.ProjectAnalysis: rotate session token before delayed UI post runs.
        var activeAnalysisToken = ExecutionContextToken.CreateSession("session-alpha", 1L);
        var analysisService = new ProjectAnalysisService(Path.Combine(temp.Root, "analysis-cache"));
        using var opCoord = new OperationCoordinator(
            uiDispatcher: deferredUi,
            projectAnalysisService: analysisService)
        {
            ExecutionContextProvider = () => activeAnalysisToken
        };
        var projectSessionVm = new ProjectSessionViewModel(static a => a());
        var analysisRoot = temp.CreateSubDir("analysis-proj");
        var statusUpdates = new List<string>();
        opCoord.StartProjectAnalysis(
            analysisRoot,
            forceRefresh: true,
            projectSession: projectSessionVm,
            isLazyMode: false,
            projectContext: null,
            isProgressiveIndexingActive: static () => false,
            reportStatus: s => statusUpdates.Add(s));

        await WaitUntilAsync(() => deferredUi.PendingCount > 0, TimeSpan.FromSeconds(10));
        activeAnalysisToken = ExecutionContextToken.CreateSession("session-beta", 2L);
        deferredUi.DrainAll();
        Assert.Null(opCoord.CurrentProjectAnalysisReport);
        Assert.Null(projectSessionVm.CurrentAnalysisReport);

        // 2. ProjectLoadingCoordinator eager build stale session rejection.
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-stale-load",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("stale-load-idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var loadHost = new StaleProjectLoadingHostFake(mainVm, session.AssetsManager, session.SqliteIndexCache)
        {
            CurrentToken = ExecutionContextToken.CreateSession(session.SessionId, session.SessionGeneration)
        };
        var loadingCoord = new ProjectLoadingCoordinator();
        loadingCoord.InvalidateActiveLoads();
        loadHost.CurrentToken = ExecutionContextToken.CreateSession("rotated-session", 99L);
        await loadingCoord.BuildAssetStructuresAsync(loadHost, incremental: false, showStructureProgress: false);
        Assert.DoesNotContain("ApplyEagerBuildResult", loadHost.CallLog);

        // 3. WorkspaceCoordinator.ApplyAdvancedSavedFilterQueryAsync overlapping/tab-switched rejection.
        var wsHost = new StaleWorkspaceHostFake(mainVm, session, workspace);
        using var wsCoord = new WorkspaceCoordinator(wsHost);
        var query1 = new SavedFilterQueryEntry { Id = "q1", Name = "SlowQuery", QueryText = "type:Texture2D" };
        var query2 = new SavedFilterQueryEntry { Id = "q2", Name = "FastQuery", QueryText = "type:Mesh" };
        var spec1 = new AssetAdvancedFilterSpec { QueryText = query1.QueryText };
        var spec2 = new AssetAdvancedFilterSpec { QueryText = query2.QueryText };

        var gateSlowQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        wsHost.EagerExportableAssetsOverride = new List<AssetItem>
        {
            CreateTestAssetItem("TexOne", 1, ClassIDType.Texture2D, "f.assets"),
            CreateTestAssetItem("MeshTwo", 2, ClassIDType.Mesh, "f.assets")
        };
        wsHost.BeforeSnapshotHook = () =>
        {
            if (wsHost.SnapshotCalls == 1)
            {
                gateSlowQuery.Task.GetAwaiter().GetResult();
            }
        };

        var task1 = Task.Run(() => wsCoord.ApplyAdvancedSavedFilterQueryAsync(query1, spec1));
        await WaitUntilAsync(() => wsHost.SnapshotCalls >= 1, TimeSpan.FromSeconds(5));
        wsHost.CurrentToken = wsHost.CurrentToken.WithTab("tab-2", 2L);
        var task2 = wsCoord.ApplyAdvancedSavedFilterQueryAsync(query2, spec2);
        await task2;
        gateSlowQuery.TrySetResult(true);
        await task1;

        Assert.Single(wsHost.LastFilteredEagerAssets);
        Assert.Equal("MeshTwo", wsHost.LastFilteredEagerAssets[0].Name);

        // 4. PreviewControlsCoordinator candidate selection stale tab rejection.
        var previewToken = ExecutionContextToken.CreateSession("sess-pc", 1L).WithTab("tab-A", 1L);
        var previewMeshCalls = 0;
        var controlsCoord = new PreviewControlsCoordinator(
            new PreviewControlsHostContext
            {
                GetAppSettings = static () => new AppSettings(),
                GetAssetsManager = () => session.AssetsManager,
                GetMeshPreview = () => mainVm.MeshPreview,
                GetPreviewSession = () => mainVm.PreviewSession,
                IsClosingOrClosed = static () => false,
                GetSelectedAsset = static () => CreateTestAssetItem("A", 1, ClassIDType.Mesh, "f.assets"),
                GetSelectedPreviewCandidate = static () => null,
                GetCurrentPreviewAvatar = static () => null,
                GetCurrentPreviewMesh = static () => null,
                GetCurrentPreviewAnimationClip = static () => null,
                QueueSettingsSave = static () => { },
                UpdateStatus = static _ => { },
                LogError = static _ => { },
                SetGlWireframeMode = static _ => { },
                SetGlShowMesh = static _ => { },
                SetGlUseTextures = static _ => { },
                SetGlShowSkeleton = static _ => { },
                SetGlSkeletonXRay = static _ => { },
                SetGlViewPreset = static _ => { },
                SetGlBoneScale = static _ => { },
                SetGlMeshDensityPercent = static _ => { },
                SetGlMaterialOverrides = static _ => { },
                IsGlScene3DMode = static () => false,
                SetGlScene3DAnimationFrame = static _ => { },
                ClearGlScene3DAnimationFrame = static () => { },
                SyncActiveAnimationLoopAndSpeed = static () => { },
                SyncRenderModeSelectorIndex = static _ => { },
                SetShowFullModelGroupSilently = static _ => { },
                SyncCandidateSelectorSelectionSilently = static _ => { },
                TryApplyCachedAnimationTargetPreview = static (_, _) => false,
                ResolveAnimationClipPreviewCandidate = static (_, _) => null,
                ResolveMeshPreviewCandidate = _ =>
                {
                    previewToken = previewToken.WithTab("tab-B", 2L);
                    return null;
                },
                ResolveModelGroupMeshesForPreview = static (_, _) => new List<Mesh>(),
                ResolveModelGroupTransformsForPreview = static (_, _) => Array.Empty<float[]?>(),
                GetPreviewObjectKey = static _ => string.Empty,
                GetPreviewHandleName = static (_, fb) => fb,
                ResolveMaterialForPreview = static m => m,
                PreviewAnimationClip = static (_, _, _, _, _, _, _) => { },
                PreviewAvatar = static (_, _, _, _, _) => { },
                PreviewModelGroupCandidate = static _ => { },
                PreviewMesh = (_, _, _, _, _) => previewMeshCalls++,
                CaptureExecutionContextToken = () => previewToken
            },
            deferredUi);

        controlsCoord.QueuePreviewCandidateSelection(new PreviewCandidateItem { Label = "CandidateMesh", MeshId = "m#1" });
        await Task.Delay(50);
        deferredUi.DrainAll();
        Assert.Equal(0, previewMeshCalls);

        // 5. WorkspaceTabCoordinator.ApplyPendingPostLoadStateForActiveTab rejects mismatched ExecutionContextToken.
        var tabHost = new RichWorkspaceTabHostFake(mainVm, session, workspace);
        using var tabCoord = new WorkspaceTabCoordinator(tabHost, () => workspace, ImmediateUiDispatcher.Instance);
        tabCoord.Initialize();
        var t1 = mainVm.WorkspaceTabs.ActiveTab!;
        var tabAsset = CreateTestAssetItem("TabMesh", 7001, ClassIDType.Mesh, "t.assets");
        mainVm.AssetList.EagerExportableAssets = new List<AssetItem> { tabAsset };
        tabCoord.OnAssetSelected(tabAsset);
        tabHost.AssetCamera = new WorkspaceTabAssetCameraCapture(true, 0.9f, 0.2f, 5f, 0f, 0f, 0f, 50f, false, null, null);
        var t2 = mainVm.WorkspaceTabs.OpenNewTab();
        tabHost.AssetCamera = default;
        Assert.True(mainVm.WorkspaceTabs.ActivateTab(t1.TabId));
        Assert.NotNull(tabCoord.PendingPostLoadRestore);
        var restoreCallsBefore = tabHost.RestoreAssetCameraCallCount;
        var staleTabToken = ExecutionContextToken.CreateSession("wrong-session", 999L).WithTab(t2.TabId, 999L);
        Assert.False(tabCoord.ApplyPendingPostLoadStateForActiveTab(staleTabToken));
        Assert.Equal(restoreCallsBefore, tabHost.RestoreAssetCameraCallCount);
        Assert.NotNull(tabCoord.PendingPostLoadRestore);
        Assert.True(tabCoord.ApplyPendingPostLoadStateForActiveTab());
        Assert.Equal(restoreCallsBefore + 1, tabHost.RestoreAssetCameraCallCount);
        Assert.Null(tabCoord.PendingPostLoadRestore);
        Assert.Equal(0.9f, tabHost.RestoredAssetCamera.Yaw, 3);

        // 6. ScopedAsyncGate (docked texture preview / live overrides / export) cancels prior work and rejects stale results.
        using var gate = new ScopedAsyncGate("docked-tex");
        var disposedStaleResults = 0;
        var (req1Token, req1Ct) = gate.BeginNext(session, workspace.ActiveTabScope, "tex-1");
        var (req2Token, req2Ct) = gate.BeginNext(session, workspace.ActiveTabScope, "tex-2");
        Assert.True(req1Ct.IsCancellationRequested);
        Assert.False(req2Ct.IsCancellationRequested);
        Assert.False(gate.IsCurrent(req1Token, req1Ct));
        Assert.True(gate.IsCurrent(req2Token, req2Ct));
        using (var stalePayload = new TrackingDisposable(() => Interlocked.Increment(ref disposedStaleResults)))
        {
            if (!gate.IsCurrent(req1Token, req1Ct))
            {
                stalePayload.Dispose();
            }
        }
        Assert.Equal(1, disposedStaleResults);

        // 7. AssetSelectionCoordinator gallery decode quiesces and cancels cleanly on tab suspend.
        var selectionToken = ExecutionContextToken.CreateSession(session.SessionId, session.SessionGeneration).WithTab("tab-1", 1L);
        var selectionCoord = new AssetSelectionCoordinator(
            new AssetSelectionHostContext
            {
                GetAssetsManager = () => session.AssetsManager,
                GetAssetListViewModel = () => mainVm.AssetList,
                IsClosingOrClosed = static () => false,
                GetPrimarySelectedAsset = static () => null,
                GetGalleryAvailableWidth = static () => 600.0,
                PrioritizeUserInteraction = static () => { },
                UpdateStatus = static _ => { },
                LogError = static (_, _) => { },
                EnsureAssetListItemsSource = static () => { },
                SyncFilterInputsToViewModel = static () => { },
                CaptureSelectionToViewModel = static () => { },
                RestoreSelectionFromViewModel = static () => { },
                UpdateSortHeaderIndicators = static () => { },
                CopyTextToClipboardAsync = static _ => Task.FromResult(true),
                ShowOriginalFile = static _ => { },
                CaptureExecutionContextToken = () => selectionToken,
                GetProjectSelectionState = () => session.Selection
            },
            ImmediateUiDispatcher.Instance);
        selectionCoord.InitializeGallery(isAssetListTabActive: true);
        selectionCoord.SuspendGalleryDecodes();
        Assert.True(selectionCoord.IsGallerySuspendedForHiddenTab);
        Assert.Equal(0, selectionCoord.ActiveBackgroundDecodeCount);
        selectionCoord.DisposeGallery();
    }

    [Fact]
    public async Task DeterministicSuspendResume_HiddenTabResourceQuiescence_ZeroActiveTicksRendersOrStreams()
    {
        using var temp = new TempTestDir("isolation-suspend-resume-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-quiescence",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        var tabScope = workspace.CreateTabScope("tab-quiescent", new WorkspaceTabContext { TabId = "tab-quiescent" }, activate: true);
        Assert.Equal(TabLifecycleState.Active, tabScope.LifecycleState);

        var suspension = new TabSuspensionCoordinator();

        // Scenario A: All preview subsystems actively playing / streaming / ticking.
        var targetPlaying = new FakeSuspensionTarget("tab-quiescent")
        {
            Is3DAnimPlaying = true,
            Is2DAnimPlaying = true,
            IsScene3DAnimPlaying = true,
            IsLive2DPlaying = true,
            IsParticlePlaying = true,
            IsAudioPlaying = true,
            IsVideoPlaying = true,
            IsShaderPreviewActive = true,
            ActiveTimerCount = 6,
            ActiveRafLoopCount = 3,
            ActivePrepWaveCount = 2,
            ActiveStreamCount = 2,
            PendingNativeMeshRenderCount = 1,
            ActiveMediaPlayerCount = 2,
            ActiveBackgroundDecodeCount = 4
        };

        var snapA = suspension.SuspendTab(tabScope, targetPlaying);
        Assert.True(suspension.IsSuspended);
        Assert.Equal(TabLifecycleState.Suspended, tabScope.LifecycleState);
        Assert.True(snapA.WasLive2DPlaying);
        Assert.True(snapA.Was3DAnimPlaying);
        Assert.True(snapA.WasParticlePlaying);

        var quiescence = suspension.CaptureQuiescenceStatus(targetPlaying);
        Assert.True(quiescence.IsQuiescent);
        Assert.Equal(0, quiescence.ActiveTimerCount);
        Assert.Equal(0, quiescence.ActiveRafLoopCount);
        Assert.Equal(0, quiescence.ActivePrepWaveCount);
        Assert.Equal(0, quiescence.ActiveStreamCount);
        Assert.Equal(0, quiescence.PendingNativeMeshRenderCount);
        Assert.Equal(0, quiescence.ActiveMediaPlayerCount);
        Assert.Equal(0, quiescence.ActiveBackgroundDecodeCount);

        Assert.True(suspension.ResumeTab(tabScope, targetPlaying));
        Assert.False(suspension.IsSuspended);
        Assert.Equal(TabLifecycleState.Active, tabScope.LifecycleState);
        Assert.Equal(true, targetPlaying.LastResumedLive2DRestartTimer);
        Assert.Equal(true, targetPlaying.LastResumedParticleRestartLoop);
        Assert.Equal(true, targetPlaying.LastResumed3DAnim);
        Assert.Equal(true, targetPlaying.LastResumedAudio);
        Assert.Equal(true, targetPlaying.LastResumedVideo);

        // Scenario B: Paused Live2D MUST remain paused on resume!
        var targetPausedLive2D = new FakeSuspensionTarget("tab-quiescent")
        {
            IsLive2DPlaying = false,
            IsParticlePlaying = false,
            Is3DAnimPlaying = false,
            ActiveTimerCount = 1
        };

        var snapB = suspension.SuspendTab(tabScope, targetPausedLive2D);
        Assert.False(snapB.WasLive2DPlaying);
        Assert.True(suspension.CaptureQuiescenceStatus(targetPausedLive2D).IsQuiescent);

        Assert.True(suspension.ResumeTab(tabScope, targetPausedLive2D));
        Assert.Equal(false, targetPausedLive2D.LastResumedLive2DRestartTimer);
        Assert.Equal(false, targetPausedLive2D.LastResumedParticleRestartLoop);
        Assert.Equal(false, targetPausedLive2D.LastResumed3DAnim);

        // Scenario C: ParticleSystem RAF generation guard prevents duplicate parallel RAF chains across rapid suspend/resume.
        var particleVm = new ParticleSystemPreviewViewModel();
        var uiVm = new UiCanvasPreviewViewModel();
        var uiParticleCoord = new UiAndParticlePreviewCoordinator(new UiAndParticlePreviewHost
        {
            GetAssetsManager = () => session.AssetsManager,
            GetAssemblyLoader = () => session.AssemblyLoader,
            GetLogger = static () => new DummyLogger(),
            GetUnityProjectExporterService = static () => new UnityProjectExporterService(),
            GetUiCanvasPreview = () => uiVm,
            GetParticleSystemPreview = () => particleVm,
            GetPreviewSession = static () => new PreviewSessionViewModel(static a => a()),
            GetSceneHierarchy = static () => new SceneHierarchyViewModel(static a => a()),
            GetExportState = static () => new ExportViewModel(static a => a()),
            GetDialogService = static () => HeadlessDialogService.Instance,
            IsClosingOrClosed = static () => false,
            PostToUi = static a => a(),
            StatusStripUpdate = static _ => { },
            PrioritizeUserInteraction = static _ => { },
            ConfirmLeaveScene3DSessionAsync = static () => Task.FromResult(true),
            EnsureAssemblyLoaderReadyAsync = static _ => Task.CompletedTask,
            BeginAsyncPreviewRequest = static () => (CancellationToken.None, 1L, 1L),
            IsPreviewRequestCurrent = static (_, _, _) => true,
            ClearScene3DAndLive2DPreviewState = static () => { },
            HideStandardPreviewSurfacesForInteractivePanel = static () => { },
            StartParticleAnimationLoop = static () => { },
            PreviewDefaultDumpAsync = static (_, _, _) => { },
            ResolveSceneDependencyDiskPath = static _ => null,
            RemovePendingFileFromProgressiveQueue = static _ => { },
            ResolveScene3DAssetItem = static (_, _, _, _) => null,
            ResolveAssetForPreview = static _ => null,
            PickExportFolderDialogAsync = static _ => Task.FromResult<string?>(null),
            SaveExportFolder = static _ => { },
            BeginSceneExportMemoryScope = static () => new SceneExportMemoryCleanupScope(new AssetsManager(), static () => new HashSet<SerializedFile>()),
            ReportSceneExportProgress = static (_, _) => { },
            ResolveTextureForModelConverter = static (_, _, _) => null,
            CreateSceneExportResolvers = static () => (static _ => null, static (_, _, _) => null),
            CompleteUnityProjectExportUiAsync = static (_, _, _) => Task.CompletedTask
        });

        Assert.True(uiParticleCoord.BeginParticleRafLoop(out var gen1));
        Assert.False(uiParticleCoord.BeginParticleRafLoop(out var dupGen), "Re-arming an already armed Particle RAF generation must NOT spawn a duplicate loop.");
        Assert.Equal(gen1, dupGen);

        uiParticleCoord.StopParticleRafLoop();
        Assert.False(uiParticleCoord.IsParticleAnimationLoopActive);
        Assert.False(uiParticleCoord.HandleParticleAnimationFrame(gen1, TimeSpan.FromMilliseconds(16), isClosingOrClosed: false));

        Assert.True(uiParticleCoord.BeginParticleRafLoop(out var gen2));
        Assert.True(gen2 > gen1);
        Assert.False(uiParticleCoord.HandleParticleAnimationFrame(gen1, TimeSpan.FromMilliseconds(32), isClosingOrClosed: false), "Stale gen1 callback must be rejected after rapid hide/show.");
        uiParticleCoord.StopParticleRafLoop();

        // Scenario D: SceneRenderingCoordinator + Scene3DCoordinator + ShaderPreviewViewModel hidden-tab quiescence.
        using var sceneState = new Scene3DShaderViewSessionState { RafActive = true, Preparing = true, EnvironmentLoading = true };
        var renderHost = new FakeSceneRenderingHost(session.AssetsManager);
        using var sceneRendering = new SceneRenderingCoordinator(sceneState, renderHost, session.ShaderSceneCache);
        sceneRendering.SuspendForHiddenTab();
        Assert.True(sceneState.IsSuspendedForHiddenTab);
        Assert.True(sceneState.CaptureQuiescenceMetrics().IsQuiescent);
        Assert.True(renderHost.StopFrameLoopCalled);

        using var scene3DState = new Scene3DSessionState();
        var dummyCts = scene3DState.ReplacePreviewCts(new CancellationTokenSource())!;
        using var scene3DCoord = new Scene3DCoordinator(scene3DState, new MinimalScene3DHostFake(session.AssetsManager, session.SqliteIndexCache));
        scene3DCoord.SuspendForHiddenTab();
        Assert.True(scene3DCoord.IsSuspendedForHiddenTab);
        Assert.True(dummyCts.IsCancellationRequested);
        Assert.False(scene3DCoord.IsStreamingActive);

        var renderStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shaderVm = new ShaderPreviewViewModel(
            dispatchToUi: static a => a(),
            rendererFactory: new BlockingShaderRendererFactory(),
            sceneCache: session.ShaderSceneCache);
        shaderVm.Open(ct =>
        {
            renderStarted.TrySetResult(true);
            try
            {
                Task.Delay(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                renderCancelled.TrySetResult(true);
                throw;
            }
            throw new OperationCanceledException(ct);
        });

        await WaitUntilAsync(() => renderStarted.Task.IsCompleted, TimeSpan.FromSeconds(5));
        shaderVm.SetSuspended(true, cancelInFlight: true);
        Assert.True(await Task.WhenAny(renderCancelled.Task, Task.Delay(TimeSpan.FromSeconds(5))) == renderCancelled.Task);
    }

    [Fact]
    public async Task IndependentTabDisposal_AndRefCountedSharedResources_PreserveSiblingTabsAndSessions()
    {
        using var temp = new TempTestDir("isolation-refcount-tab-disposal-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-refcount",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var host = new RichWorkspaceTabHostFake(mainVm, session, workspace);
        using var tabCoord = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
        tabCoord.Initialize();

        var sharedDeviceDisposeCount = 0;
        var sharedDevice = new TrackingDisposable(() => Interlocked.Increment(ref sharedDeviceDisposeCount));
        using var refCountedDevice = new RefCountedSharedResource<TrackingDisposable>(sharedDevice, disposeWhenLastLeaseReleased: true);

        var tab1 = mainVm.WorkspaceTabs.ActiveTab!;
        var tab2 = mainVm.WorkspaceTabs.OpenNewTab();

        var closedTabIds = new List<string>();
        mainVm.WorkspaceTabs.TabClosed += closed => closedTabIds.Add(closed.TabId);

        var tab1Scope = tabCoord.EnsureTabScope(tab1, activate: false)!;
        var tab2Scope = tabCoord.EnsureTabScope(tab2, activate: true)!;

        var tab1PrivateDisposed = 0;
        var tab2PrivateDisposed = 0;
        var tab1Preview = tab1Scope.BeginPreview("Mesh", "mesh#1", PreviewSurfaceKind.Mesh3D);
        var tab2Preview = tab2Scope.BeginPreview("Texture", "tex#2", PreviewSurfaceKind.Texture);
        tab1Scope.TrackResource(new TrackingDisposable(() => Interlocked.Increment(ref tab1PrivateDisposed)));
        tab2Scope.TrackResource(new TrackingDisposable(() => Interlocked.Increment(ref tab2PrivateDisposed)));

        var lease1 = refCountedDevice.AcquireLease(tab1.TabId);
        var lease2 = refCountedDevice.AcquireLease(tab2.TabId);
        tab1Scope.TrackResource(lease1);
        tab2Scope.TrackResource(lease2);

        var renderLease1 = root.AcquireRenderDeviceLease("tab-1");
        var renderLease2 = root.AcquireRenderDeviceLease("tab-2");
        Assert.Same(renderLease1.Value, renderLease2.Value);
        Assert.Equal(2, renderLease1.ActiveLeaseCount);
        Assert.Equal(2, refCountedDevice.ActiveLeaseCount);

        // Close INACTIVE tab1 -> eager TabClosed event disposes ONLY tab1 scope/preview/lease.
        Assert.True(mainVm.WorkspaceTabs.CloseTab(tab1));
        Assert.Contains(tab1.TabId, closedTabIds);
        Assert.True(tab1Scope.IsDisposed);
        Assert.True(tab1Preview.IsDisposed);
        Assert.Equal(1, tab1PrivateDisposed);
        Assert.True(lease1.IsDisposed);
        Assert.Equal(1, refCountedDevice.ActiveLeaseCount);
        Assert.Equal(0, sharedDeviceDisposeCount);
        Assert.False(refCountedDevice.IsDisposed);

        // Sibling tab2 and ProjectSessionScope remain 100% live and healthy.
        Assert.False(tab2Scope.IsDisposed);
        Assert.False(tab2Preview.IsDisposed);
        Assert.Equal(0, tab2PrivateDisposed);
        Assert.False(lease2.IsDisposed);
        Assert.False(session.IsDisposed);
        Assert.False(workspace.IsDisposed);

        // Open tab3 as active, then close ACTIVE tab3 -> eager disposal, tab2 resumes as active.
        var tab3 = mainVm.WorkspaceTabs.OpenNewTab();
        var tab3Scope = tabCoord.EnsureTabScope(tab3, activate: true)!;
        var tab3PrivateDisposed = 0;
        tab3Scope.TrackResource(new TrackingDisposable(() => Interlocked.Increment(ref tab3PrivateDisposed)));

        Assert.True(mainVm.WorkspaceTabs.CloseTab(tab3));
        Assert.Contains(tab3.TabId, closedTabIds);
        Assert.True(tab3Scope.IsDisposed);
        Assert.Equal(1, tab3PrivateDisposed);
        Assert.Equal(tab2.TabId, mainVm.WorkspaceTabs.ActiveTabId);
        Assert.False(tab2Scope.IsDisposed);

        // Dispose renderLease1 -> shared RenderDeviceScope stays alive for renderLease2.
        renderLease1.Dispose();
        Assert.False(renderLease2.Value.IsDisposed);
        Assert.Equal(1, renderLease2.ActiveLeaseCount);

        // Dispose final tab2 & final renderLease2 -> shared resources dispose deterministically and idempotently.
        await workspace.DisposeAsync();
        Assert.True(tab2Scope.IsDisposed);
        Assert.Equal(1, tab2PrivateDisposed);
        Assert.Equal(0, refCountedDevice.ActiveLeaseCount);
        Assert.True(refCountedDevice.IsDisposed);
        Assert.Equal(1, sharedDeviceDisposeCount);

        lease2.Dispose();
        refCountedDevice.Dispose();
        Assert.Equal(1, sharedDeviceDisposeCount);

        var sharedRenderScope = renderLease2.Value;
        renderLease2.Dispose();
        Assert.True(sharedRenderScope.IsDisposed);
    }

    [Fact]
    public async Task MultiSessionAndTabLifecycle_OpenCloseReorderRestore_EndToEnd()
    {
        using var temp = new TempTestDir("isolation-multi-session-lifecycle-");
        using var root = CreateIsolatedCompositionRoot(temp);
        var registry = root.ProjectSessionRegistry;

        var session1 = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "multi-session-1",
            ProjectRootPath = Path.GetDirectoryName(Fixture60005BundlePath)!,
            IndexCacheDirectory = temp.CreateSubDir("s1-idx"),
            IsLazyMode = true
        }, activate: true);

        var session2 = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "multi-session-2",
            ProjectRootPath = Path.GetDirectoryName(Fixture20223StandaloneAssetsPath)!,
            IndexCacheDirectory = temp.CreateSubDir("s2-idx"),
            IsLazyMode = true
        }, activate: false);

        var session3 = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "multi-session-3",
            ProjectRootPath = Path.GetDirectoryName(Fixture60005AnimatedMeshBundlePath)!,
            IndexCacheDirectory = temp.CreateSubDir("s3-idx"),
            IsLazyMode = true
        }, activate: false);

        Assert.Equal(3, registry.SessionCount);
        Assert.Equal(session1.SessionId, registry.ActiveSession?.SessionId);

        PopulateSessionTabs(session1, "S1", pinnedCount: 2, totalTabs: 5);
        PopulateSessionTabs(session2, "S2", pinnedCount: 1, totalTabs: 4);
        PopulateSessionTabs(session3, "S3", pinnedCount: 2, totalTabs: 6);

        // Verify pinned-safe MoveTab reordering in session1.
        var tabs1 = session1.Workspace.Tabs;
        var initialPinned0 = tabs1.Tabs[0].TabId;
        var initialPinned1 = tabs1.Tabs[1].TabId;
        var initialUnpinned2 = tabs1.Tabs[2].TabId;
        var initialUnpinned3 = tabs1.Tabs[3].TabId;
        var initialUnpinned4 = tabs1.Tabs[4].TabId;

        Assert.True(tabs1.ActivateTab(initialUnpinned3));
        Assert.True(tabs1.MoveTab(0, 1));
        Assert.Equal(initialPinned1, tabs1.Tabs[0].TabId);
        Assert.Equal(initialPinned0, tabs1.Tabs[1].TabId);
        Assert.Equal(initialUnpinned3, tabs1.ActiveTabId);

        // Attempt to cross pinned/unpinned partition -> clamped within partition.
        Assert.False(tabs1.MoveTab(1, 4), "Pinned tab at boundary must NOT cross into unpinned zone.");
        Assert.True(tabs1.Tabs[0].IsPinned);
        Assert.True(tabs1.Tabs[1].IsPinned);
        Assert.False(tabs1.Tabs[2].IsPinned);

        // Reorder unpinned tabs using MoveActiveTabLeftCommand / MoveActiveTabRightCommand.
        Assert.True(tabs1.MoveActiveTabLeftCommand.CanExecute(null));
        tabs1.MoveActiveTabLeftCommand.Execute(null);
        Assert.Equal(initialUnpinned3, tabs1.Tabs[2].TabId);
        Assert.Equal(initialUnpinned2, tabs1.Tabs[3].TabId);
        Assert.Equal(initialUnpinned3, tabs1.ActiveTabId);

        Assert.False(tabs1.MoveActiveTabLeft(), "Unpinned tab at pinned boundary cannot cross into pinned zone.");
        Assert.True(tabs1.MoveActiveTabRightCommand.CanExecute(null));
        tabs1.MoveActiveTabRightCommand.Execute(null);
        Assert.Equal(initialUnpinned3, tabs1.Tabs[3].TabId);

        // Reorder sessions in registry and verify SessionOrder + ActiveSession switching suspends/resumes tabs.
        var reorderEvents = new List<ProjectSessionsReorderedEventArgs>();
        registry.SessionsReordered += e => reorderEvents.Add(e);

        Assert.True(registry.ReorderSession(0, 2));
        Assert.Single(reorderEvents);
        Assert.Equal(new[] { session2.SessionId, session3.SessionId, session1.SessionId }, registry.Sessions.Select(static s => s.SessionId).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, registry.Sessions.Select(static s => s.SessionOrder).ToArray());

        var s1ActiveScope = session1.Workspace.ActiveTabScope!;
        var s3ActiveScope = session3.Workspace.ActiveTabScope!;
        Assert.True(registry.ActivateSession(session3.SessionId));
        Assert.Equal(TabLifecycleState.Suspended, s1ActiveScope.LifecycleState);
        Assert.Equal(TabLifecycleState.Active, s3ActiveScope.LifecycleState);

        // Close middle session (session3, index 1) -> sibling sessions 2 and 1 remain intact.
        Assert.True(await registry.CloseSessionAsync(session3.SessionId));
        Assert.True(session3.IsDisposed);
        Assert.Equal(2, registry.SessionCount);
        Assert.False(session1.IsDisposed);
        Assert.False(session2.IsDisposed);

        // Close and reopen a tab on session1.
        Assert.True(tabs1.CloseTab(initialUnpinned4));
        Assert.Equal(4, tabs1.TabCount);
        Assert.True(tabs1.CanReopenClosedTab);
        var reopenedTab = tabs1.ReopenLastClosedTab();
        Assert.NotNull(reopenedTab);
        Assert.Equal(5, tabs1.TabCount);
        Assert.Equal(reopenedTab!.TabId, tabs1.ActiveTabId);
        Assert.True(tabs1.ActivateTab(initialUnpinned3));
        Assert.Equal(initialUnpinned3, tabs1.ActiveTabId);

        // Multi-session recovery snapshot export, persist, teardown, and full restore.
        using var recoveryCoord = new SessionRecoveryCoordinator(
            root.SessionRecovery,
            session1.Workspace.SessionRecovery,
            session1.Workspace.Layout,
            new AssetListViewModel(),
            new LocalizationViewModel(root.Localization, root.KeyboardShortcuts));
        var recoveryFile = Path.Combine(temp.Root, "multi-session-recovery.json");

        Assert.True(registry.ActivateSession(session1.SessionId));
        var captured = recoveryCoord.CaptureMultiSessionRecoverySnapshot(registry, isCleanShutdown: true);
        Assert.Equal(2, captured.Sessions.Count);
        Assert.Equal(session1.SessionId, captured.ActiveSessionId);

        recoveryCoord.SaveMultiSessionRecoverySnapshot(captured, recoveryFile);
        Assert.True(File.Exists(recoveryFile));

        var loaded = recoveryCoord.TryLoadMultiSessionRecoverySnapshot(recoveryFile);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Sessions.Count);
        Assert.Equal(new[] { "multi-session-2", "multi-session-1" }, loaded.Sessions.Select(static s => s.ProjectKey).ToArray());
        Assert.Equal(4, loaded.Sessions[0].OpenTabs.Count);
        Assert.Equal(5, loaded.Sessions[1].OpenTabs.Count);
        Assert.Equal(2, loaded.Sessions[1].OpenTabs.Count(static t => t.IsPinned));

        var restoredSessions = await recoveryCoord.RestoreSessionsIntoRegistryAsync(
            registry,
            loaded,
            optionsFactory: entry => new ProjectSessionScopeOptions
            {
                ProjectKey = entry.ProjectKey,
                ProjectRootPath = entry.ProjectRootPath,
                IndexCacheDirectory = temp.CreateSubDir("restored-" + entry.ProjectKey),
                IsLazyMode = entry.IsLazyMode
            },
            closeExistingFirst: true);

        Assert.Equal(2, restoredSessions.Count);
        Assert.Equal(2, registry.SessionCount);
        Assert.Equal("multi-session-1", registry.ActiveSession?.ProjectKey);
        Assert.Equal(4, restoredSessions[0].Workspace.Tabs.TabCount);
        Assert.Equal(5, restoredSessions[1].Workspace.Tabs.TabCount);
        Assert.Equal(2, restoredSessions[1].Workspace.Tabs.PinnedTabCount);
        Assert.Equal(initialUnpinned3, restoredSessions[1].Workspace.Tabs.ActiveTabId);

        var restoredPinned0 = restoredSessions[1].Workspace.Tabs.Tabs[0];
        var restoredPinned1 = restoredSessions[1].Workspace.Tabs.Tabs[1];
        Assert.Equal(initialPinned1, restoredPinned0.TabId);
        Assert.Equal(initialPinned0, restoredPinned1.TabId);
        Assert.NotNull(restoredPinned0.ExtendedState);
        Assert.NotNull(restoredPinned1.ExtendedState);
        Assert.Equal(124.5, restoredPinned0.ExtendedState!.Scroll.AssetListY, 2);
        Assert.Equal(123.5, restoredPinned1.ExtendedState!.Scroll.AssetListY, 2);
    }

    [Fact]
    public void MainWindow_IsolationIntegrationSurface_PreservesPublicConstructorsAndWiresIsolationContracts()
    {
        var mainWindowType = typeof(MainWindow);
        var publicCtors = mainWindowType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(2, publicCtors.Length);
        Assert.Contains(publicCtors, static c => c.GetParameters().Length == 0);
        Assert.Contains(publicCtors, static c =>
            c.GetParameters().Length == 1
            && c.GetParameters()[0].ParameterType == typeof(ProjectLaunchContext));

        Assert.True(typeof(ITabSuspensionTarget).IsAssignableFrom(mainWindowType));
        Assert.True(typeof(IWorkspaceTabHost).IsAssignableFrom(mainWindowType));
        Assert.True(typeof(IProjectLoadingHost).IsAssignableFrom(mainWindowType));
        Assert.True(typeof(IWorkspaceHost).IsAssignableFrom(mainWindowType));
        Assert.True(typeof(IScene3DHost).IsAssignableFrom(mainWindowType));
        Assert.True(typeof(IModdingWorkflowHost).IsAssignableFrom(mainWindowType));

        var captureTokenMethod = mainWindowType.GetMethod(
            "CaptureCurrentExecutionToken",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(captureTokenMethod);
        Assert.Equal(typeof(ExecutionContextToken), captureTokenMethod!.ReturnType);

        var tabSuspensionProp = mainWindowType.GetProperty(
            "TabSuspensionCoordinator",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(tabSuspensionProp);
        Assert.Equal(typeof(TabSuspensionCoordinator), tabSuspensionProp!.PropertyType);

        var renderLeaseProp = mainWindowType.GetProperty(
            "ActiveRenderDeviceLease",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(renderLeaseProp);
        Assert.Equal(typeof(SharedResourceLease<RenderDeviceScope>), renderLeaseProp!.PropertyType);
    }

    private static void PopulateSessionTabs(ManagedProjectSession session, string prefix, int pinnedCount, int totalTabs)
    {
        var tabs = session.Workspace.Tabs;
        var contexts = new List<WorkspaceTabContext>(totalTabs);
        for (var i = 0; i < totalTabs; i++)
        {
            var tabId = $"{prefix}-tab-{i}";
            var isPinned = i < pinnedCount;
            var kind = (i % 3) switch
            {
                0 => WorkspaceTabContentKind.Asset,
                1 => WorkspaceTabContentKind.Scene3D,
                _ => WorkspaceTabContentKind.SceneHierarchyNode
            };

            var ctx = new WorkspaceTabContext
            {
                TabId = tabId,
                ContentKind = kind,
                Title = $"{prefix} Tab {i}",
                AssetUniqueId = kind == WorkspaceTabContentKind.Asset ? $"{prefix}#{(i + 1) * 100}" : string.Empty,
                PathId = kind == WorkspaceTabContentKind.Asset ? (i + 1) * 100 : 0,
                Scene3DState = kind == WorkspaceTabContentKind.Scene3D
                    ? new WorkspaceTabScene3DState { SceneTitle = $"{prefix} Scene {i}", SceneCacheKey = $"{prefix}-scene-{i}", HasCameraPose = true, CameraPosX = i }
                    : null,
                HierarchyNodeName = kind == WorkspaceTabContentKind.SceneHierarchyNode ? $"{prefix}Node{i}" : string.Empty,
                HierarchyNodePathId = kind == WorkspaceTabContentKind.SceneHierarchyNode ? 500 + i : 0,
                IsPinned = isPinned,
                ExtendedState = new WorkspaceTabExtendedState
                {
                    Scroll = new WorkspaceTabScrollState { AssetListY = 123.5 + i },
                    OrbitCamera = new WorkspaceTabOrbitCameraState { HasOrbit = true, Yaw = 0.25f * i, Pitch = 0.1f, Distance = 3.0f + i }
                }
            };
            contexts.Add(ctx);
        }

        tabs.RestoreFromContexts(contexts, contexts[0].TabId, persist: false, raiseActivatedEvent: false);
        for (var i = 0; i < tabs.Tabs.Count; i++)
        {
            var tabVm = tabs.Tabs[i];
            session.Workspace.CreateTabScope(tabVm.TabId, tabVm.ToContext(), activate: i == 0);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout.TotalSeconds:0.#}s.");
            }

            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private sealed class TempTestDir : IDisposable
    {
        private readonly DirectoryInfo _dir;

        public TempTestDir(string prefix)
        {
            _dir = Directory.CreateTempSubdirectory(prefix);
        }

        public string Root => _dir.FullName;

        public string CreateSubDir(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (_dir.Exists)
                {
                    _dir.Delete(recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public void Log(LoggerEvent loggerEvent, string message) => Messages.Enqueue($"{loggerEvent}: {message}");
    }

    private sealed class SynchronousProgress : IProgress<int>
    {
        private readonly Action<int> _onReport;
        public SynchronousProgress(Action<int> onReport) => _onReport = onReport;
        public void Report(int value) => _onReport(value);
    }

    private sealed class TrackingDisposable : IDisposable
    {
        private readonly Action _onDispose;
        private int _disposed;

        public TrackingDisposable(Action onDispose) => _onDispose = onDispose;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _onDispose();
            }
        }
    }

    private sealed class DeferredTestUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public int PendingCount => _queue.Count;

        public bool CheckAccess() => true;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => _queue.Enqueue(action);

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            _queue.Enqueue(action);
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => Task.FromResult(func());

        public Task InvokeAsync(Func<Task> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => func();

        public Task<T> InvokeAsync<T>(Func<Task<T>> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => func();

        public void DrainAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class RichWorkspaceTabHostFake : IWorkspaceTabHost
    {
        private readonly ProjectSessionScope _session;
        private readonly WorkspaceScope _workspace;

        public RichWorkspaceTabHostFake(MainWindowViewModel viewModel, ProjectSessionScope session, WorkspaceScope workspace)
        {
            ViewModel = viewModel;
            _session = session;
            _workspace = workspace;
        }

        public bool IsClosingOrClosed { get; set; }
        public bool IsReturningToProjectManager { get; set; }
        public bool IsNavigatingHistory { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager => _session.AssetsManager;
        public SQLiteProjectIndexCache SqliteCache => _session.SqliteIndexCache;
        public ProjectScanResult? CurrentScanResult => null;
        public long LazyIndexingSessionId => 1;
        public IReadOnlyList<AssetItem> EagerExportableAssets => ViewModel.AssetList.EagerExportableAssets;
        public List<GameObjectNode> SceneRoots { get; } = new();
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes => SceneRoots;
        public bool HasExplicitAssetContextItem => false;

        public int SelectedLeftTabIndex { get; set; } = 1;
        public int SelectedRightTabIndex { get; set; }
        public string SearchBoxText { get; set; } = string.Empty;
        public AssetItem? SelectedAsset { get; set; }
        public GameObjectNode? SelectedSceneNode { get; set; }
        public ContainerTreeNode? SelectedContainerNode { get; set; }
        public WorkspaceTabExtendedScrollOffsets ScrollOffsets { get; set; }
        public WorkspaceTabExtendedScrollOffsets RestoredScrollOffsets { get; private set; }
        public IReadOnlyList<string> MultiSelectedKeys { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> RestoredMultiSelectedKeys { get; private set; } = Array.Empty<string>();
        public string? SelectedAssetClassKey { get; set; }
        public string? RestoredAssetClassKey { get; private set; }
        public int NextSearchMatchIndex { get; set; }
        public IReadOnlyList<string> ExpandedInspectorSections { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> RestoredExpandedInspectorSections { get; private set; } = Array.Empty<string>();
        public WorkspaceTabAssetCameraCapture AssetCamera { get; set; }
        public WorkspaceTabAssetCameraCapture RestoredAssetCamera { get; private set; }
        public int RestoreAssetCameraCallCount { get; private set; }
        public int ResumePreviewAfterHiddenTabCallCount { get; private set; }
        public List<string> ClearedTabSuspensionSnapshots { get; } = new();
        public (float Yaw, float Pitch, float Distance, float PanX, float PanY)? ShaderCamera { get; set; }
        public WorkspaceTab2DViewportCapture TextureViewport { get; set; }
        public WorkspaceTab2DViewportCapture Live2DViewport { get; set; }
        public WorkspaceTabTransformCapture TransformState { get; set; } = new(-1, null, null, null);
        public WorkspaceTabTransformCapture RestoredTransformState { get; private set; } = new(-1, null, null, null);
        public WorkspaceTabAnimationSnapshotState? RestoredAnimationState { get; private set; }
        public double RestoredMediaPositionSeconds { get; private set; }
        public WorkspaceTabDockedEditorMetadata DockedEditorMetadata { get; set; }
        public WorkspaceTabDockedEditorMetadata RestoredDockedEditorMetadata { get; private set; }

        public string GetCurrentProductivityProjectKey() => _session.ProjectKey;
        public string? GetCurrentCacheFolderPath() => _session.ProjectRootPath;
        public int? GetSelectedLeftTabIndex() => SelectedLeftTabIndex;
        public int? GetSelectedRightTabIndex() => SelectedRightTabIndex;
        public void SetSelectedLeftTabIndex(int index) => SelectedLeftTabIndex = index;
        public void SetSelectedRightTabIndex(int index) => SelectedRightTabIndex = index;
        public string GetCurrentSearchBoxText() => SearchBoxText;
        public void SetSearchBoxText(string text, bool cancelDebounce) => SearchBoxText = text;
        public AssetItem? GetSelectedAssetItem() => SelectedAsset;
        public AssetItem? GetNewTabTargetAssetItem() => SelectedAsset;
        public GameObjectNode? GetSelectedSceneTreeNode() => SelectedSceneNode;
        public ContainerTreeNode? GetSelectedContainerTreeNode() => SelectedContainerNode;
        public AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node) => null;
        public void SelectAssetItemInList(AssetItem? item, bool scrollIntoView) => SelectedAsset = item;
        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView) => SelectedSceneNode = node;
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes)
        {
            ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
        }
        public WorkspaceTabScrollOffsets CaptureScrollOffsets()
            => new(ScrollOffsets.AssetListY, ScrollOffsets.SceneTreeY, ScrollOffsets.ContainerTreeY);
        public void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets)
            => RestoredScrollOffsets = new WorkspaceTabExtendedScrollOffsets(offsets.AssetListOffset, offsets.SceneTreeOffset, offsets.ContainerTreeOffset, 0, 0, 0, 0, 0);
        public WorkspaceTabExtendedScrollOffsets CaptureExtendedScrollOffsets() => ScrollOffsets;
        public void RestoreExtendedScrollOffsets(WorkspaceTabExtendedScrollOffsets offsets)
        {
            ScrollOffsets = offsets;
            RestoredScrollOffsets = offsets;
        }
        public WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata() => DockedEditorMetadata;
        public void ResetFormCore() { }
        public void CancelPendingPreview() { }
        public void CancelPendingScene3DPreview() { }
        public void SuspendPreviewForHiddenTab() { }
        public void ResumeGlPreviewAfterHiddenTab() { }
        public void ResumePreviewAfterHiddenTab() => ResumePreviewAfterHiddenTabCallCount++;
        public void ClearTabSuspensionSnapshot(string tabId) => ClearedTabSuspensionSnapshots.Add(tabId);
        public void ClearScene3DAndLive2DPreviewState() { }
        public void ClearPreview(string? message = null) { }
        public void QueuePreviewAsset(AssetItem item, bool immediate) { }
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab) { }
        public void RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) => Task.CompletedTask;
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target)
            => Task.FromResult(EagerExportableAssets.FirstOrDefault(a => a.PathID == target.PathId));
        public Task UpdateDumpForSelectedAssetAsync() => Task.CompletedTask;
        public Task UpdateReferencesForActiveSelectionAsync() => Task.CompletedTask;
        public Task UpdateScriptForActiveSelectionAsync() => Task.CompletedTask;
        public Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene, WorkspaceTabScene3DState? restoreSceneState, bool skipWorkspaceTabUpdate)
            => Task.CompletedTask;
        public Task NavigateBackFallbackAsync() => Task.CompletedTask;
        public Task NavigateForwardFallbackAsync() => Task.CompletedTask;
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;
        public bool TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose) { pose = default; return false; }
        public bool TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose) => false;
        public void SyncScene3DSettingsFromViewModel() { }
        public void ReportStatus(string message) { }
        public IReadOnlyList<string> CaptureMultiSelectedAssetKeys() => MultiSelectedKeys;
        public void RestoreMultiSelectedAssetKeys(IReadOnlyList<string> assetKeys)
        {
            MultiSelectedKeys = assetKeys.ToArray();
            RestoredMultiSelectedKeys = assetKeys.ToArray();
        }
        public string? GetSelectedAssetClassKey() => SelectedAssetClassKey;
        public void RestoreSelectedAssetClassKey(string? assetClassKey)
        {
            SelectedAssetClassKey = assetClassKey;
            RestoredAssetClassKey = assetClassKey;
        }
        public void SelectContainerTreeNode(ContainerTreeNode? node, bool scrollIntoView) => SelectedContainerNode = node;
        public int GetSceneTreeNextSearchMatchIndex() => NextSearchMatchIndex;
        public void RestoreSceneTreeSearchState(string searchQuery, int nextMatchIndex)
        {
            ViewModel.SceneHierarchy.SearchQuery = searchQuery;
            NextSearchMatchIndex = nextMatchIndex;
        }
        public IReadOnlyList<string> CaptureExpandedInspectorSections() => ExpandedInspectorSections;
        public void RestoreExpandedInspectorSections(IReadOnlyList<string> sectionKeys)
        {
            ExpandedInspectorSections = sectionKeys.ToArray();
            RestoredExpandedInspectorSections = sectionKeys.ToArray();
        }
        public bool TryCaptureAssetCameraState(out WorkspaceTabAssetCameraCapture camera)
        {
            camera = AssetCamera;
            return camera.HasOrbit || camera.HasLegacyMatrices;
        }
        public bool TryRestoreAssetCameraState(WorkspaceTabAssetCameraCapture camera)
        {
            RestoreAssetCameraCallCount++;
            AssetCamera = camera;
            RestoredAssetCamera = camera;
            return true;
        }
        public bool TryCaptureShaderPreviewCamera(out float yaw, out float pitch, out float distance, out float panX, out float panY)
        {
            if (ShaderCamera is { } cam)
            {
                yaw = cam.Yaw;
                pitch = cam.Pitch;
                distance = cam.Distance;
                panX = cam.PanX;
                panY = cam.PanY;
                return true;
            }

            yaw = pitch = panX = panY = 0f;
            distance = 4f;
            return false;
        }
        public bool TryRestoreShaderPreviewCamera(float yaw, float pitch, float distance, float panX, float panY)
        {
            ShaderCamera = (yaw, pitch, distance, panX, panY);
            return true;
        }
        public bool TryCaptureTextureViewport(out WorkspaceTab2DViewportCapture viewport)
        {
            viewport = TextureViewport;
            return viewport.HasViewport;
        }
        public bool TryRestoreTextureViewport(WorkspaceTab2DViewportCapture viewport)
        {
            TextureViewport = viewport;
            return true;
        }
        public bool TryCaptureLive2DViewport(out WorkspaceTab2DViewportCapture viewport)
        {
            viewport = Live2DViewport;
            return viewport.HasViewport;
        }
        public bool TryRestoreLive2DViewport(WorkspaceTab2DViewportCapture viewport)
        {
            Live2DViewport = viewport;
            return true;
        }
        public WorkspaceTabTransformCapture CaptureTransformState() => TransformState;
        public void RestoreTransformState(WorkspaceTabTransformCapture transform)
        {
            TransformState = transform;
            RestoredTransformState = transform;
        }
        public bool TryRestoreActiveAnimationState(WorkspaceTabAnimationSnapshotState animationState)
        {
            RestoredAnimationState = animationState;
            return true;
        }
        public bool TryRestoreMediaPosition(double positionSeconds)
        {
            RestoredMediaPositionSeconds = positionSeconds;
            return true;
        }
        public bool TryRestoreDockedEditor(WorkspaceTabDockedEditorMetadata metadata)
        {
            DockedEditorMetadata = metadata;
            RestoredDockedEditorMetadata = metadata;
            return true;
        }
        public ExecutionContextToken CaptureCurrentExecutionToken()
        {
            var activeTab = _workspace.ActiveTabScope;
            return _session.CreateExecutionToken(
                tabId: activeTab?.TabId ?? ViewModel.WorkspaceTabs.ActiveTabId,
                tabGeneration: activeTab?.TabGeneration ?? 0L);
        }
    }

    private sealed class FakeSuspensionTarget : ITabSuspensionTarget
    {
        public FakeSuspensionTarget(string activeTabId) => ActiveTabId = activeTabId;

        public string ActiveTabId { get; }
        public bool Is3DAnimPlaying { get; set; }
        public bool Is2DAnimPlaying { get; set; }
        public bool IsScene3DAnimPlaying { get; set; }
        public bool IsLive2DPlaying { get; set; }
        public bool IsParticlePlaying { get; set; }
        public bool IsAudioPlaying { get; set; }
        public bool IsVideoPlaying { get; set; }
        public bool IsShaderPreviewActive { get; set; }

        public int ActiveTimerCount { get; set; }
        public int ActiveRafLoopCount { get; set; }
        public int ActivePrepWaveCount { get; set; }
        public int ActiveStreamCount { get; set; }
        public int PendingNativeMeshRenderCount { get; set; }
        public int ActiveMediaPlayerCount { get; set; }
        public int ActiveBackgroundDecodeCount { get; set; }

        public bool? LastResumed3DAnim { get; private set; }
        public bool? LastResumedLive2DRestartTimer { get; private set; }
        public bool? LastResumedParticleRestartLoop { get; private set; }
        public bool? LastResumedAudio { get; private set; }
        public bool? LastResumedVideo { get; private set; }

        public void CancelPendingPreviewAndLoads() { }
        public void SuspendScene3DShaderAndRendering() { ActiveRafLoopCount = Math.Max(0, ActiveRafLoopCount - 1); ActivePrepWaveCount = 0; }
        public void SuspendScene3DStreaming() { ActiveStreamCount = 0; }
        public void SuspendMeshPreview() { Is3DAnimPlaying = false; PendingNativeMeshRenderCount = 0; ActiveRafLoopCount = Math.Max(0, ActiveRafLoopCount - 1); ActiveTimerCount = Math.Max(0, ActiveTimerCount - 1); }
        public void Suspend2DAnimation() { Is2DAnimPlaying = false; ActiveTimerCount = Math.Max(0, ActiveTimerCount - 1); }
        public void SuspendScene3DAnimation() { IsScene3DAnimPlaying = false; ActiveTimerCount = Math.Max(0, ActiveTimerCount - 1); }
        public void SuspendLive2D() { IsLive2DPlaying = false; ActiveTimerCount = Math.Max(0, ActiveTimerCount - 1); }
        public void SuspendParticleSystem() { IsParticlePlaying = false; ActiveRafLoopCount = 0; ActiveTimerCount = Math.Max(0, ActiveTimerCount - 1); }
        public void SuspendAudioAndVideo() { IsAudioPlaying = false; IsVideoPlaying = false; ActiveMediaPlayerCount = 0; ActiveTimerCount = 0; }
        public void SuspendMaterialShaderPreview() { IsShaderPreviewActive = false; }
        public void SuspendGalleryThumbnailDecodes() { ActiveBackgroundDecodeCount = 0; }

        public void ResumeMeshPreview(bool resume3DAnimation) { LastResumed3DAnim = resume3DAnimation; Is3DAnimPlaying = resume3DAnimation; }
        public void ResumeScene3DShaderAndRendering() { }
        public void ResumeScene3DStreaming() { }
        public void Resume2DAnimation() { Is2DAnimPlaying = true; }
        public void ResumeScene3DAnimation() { IsScene3DAnimPlaying = true; }
        public void ResumeLive2D(bool restartTimer) { LastResumedLive2DRestartTimer = restartTimer; IsLive2DPlaying = restartTimer; }
        public void ResumeParticleSystem(bool restartLoop) { LastResumedParticleRestartLoop = restartLoop; IsParticlePlaying = restartLoop; }
        public void ResumeAudio(bool resumePlayback) { LastResumedAudio = resumePlayback; IsAudioPlaying = resumePlayback; }
        public void ResumeVideo(bool resumePlayback) { LastResumedVideo = resumePlayback; IsVideoPlaying = resumePlayback; }
        public void ResumeMaterialShaderPreview() { IsShaderPreviewActive = true; }
        public void RequestCleanSurfaceRedraw() { }

        public int GetActiveTimerCount() => ActiveTimerCount;
        public int GetActiveRafLoopCount() => ActiveRafLoopCount;
        public int GetActivePrepWaveCount() => ActivePrepWaveCount;
        public int GetActiveStreamCount() => ActiveStreamCount;
        public int GetPendingNativeMeshRenderCount() => PendingNativeMeshRenderCount;
        public int GetActiveMediaPlayerCount() => ActiveMediaPlayerCount;
        public int GetActiveBackgroundDecodeCount() => ActiveBackgroundDecodeCount;
    }

    private sealed class BlockingShaderRendererFactory : IShaderPreviewRendererFactory
    {
        public bool IsAvailable => true;
        public ShaderPreviewBackendKind? PreferredBackend => ShaderPreviewBackendKind.Direct3D11;
        public string? PreferredBackendName => "Fake";
        public IShaderPreviewRenderer Create(ShaderPreviewScene scene) => throw new OperationCanceledException();
    }

    private sealed class FakeSceneRenderingHost : ISceneRenderingHost
    {
        public FakeSceneRenderingHost(AssetsManager assetsManager) => AssetsManager = assetsManager;

        public bool StopFrameLoopCalled { get; private set; }
        public bool SuspendForHiddenTabCalled { get; private set; }
        public bool ResumeAfterHiddenTabCalled { get; private set; }
        public bool IsClosingOrClosed => false;
        public bool IsWindowMinimized => false;
        public bool IsRenderingPaused => false;
        public bool IsViewportAvailable => true;
        public bool IsSceneModeActive => true;
        public bool IsShaderViewEnabled => true;
        public bool IsShaderViewAvailable { get; set; }
        public bool IsMeshDebugModeActive => false;
        public bool ShowInactiveObjects => false;
        public bool Uses2DRenderer => false;
        public bool EnableShadows => true;
        public bool EnableSkybox => true;
        public bool EnableSceneFog => true;
        public bool IsWalkModeActive => false;
        public bool IsAssetStreamingActive => false;
        public bool IsMeshStreamingActive => false;
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; }
        public AssetStudio.Avalonia.Services.OpenGl.OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;

        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => 0;
        public (int Width, int Height) GetPendingTargetPixelSize() => (640, 480);
        public Scene3DShaderViewRequest? CaptureViewRequest() => null;
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(AssetStudio.Avalonia.Services.Vulkan.VulkanZeroCopyFramePacket packet) => false;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() => StopFrameLoopCalled = true;
        public void SetShaderFrame(Scene3DShaderFrame? frame, global::System.Numerics.Matrix4x4? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() => SuspendForHiddenTabCalled = true;
        public void ResumeAfterHiddenTab() => ResumeAfterHiddenTabCalled = true;
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(AssetStudio.Avalonia.Services.Vulkan.VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(Scene3DPreviewSnapshot snapshot, Func<bool> shouldCancel, Func<int, bool> textureIndexFilter, Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch, Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch, CancellationToken cancellationToken) { }
    }

    private sealed class MinimalScene3DHostFake : IScene3DHost
    {
        public MinimalScene3DHostFake(AssetsManager assetsManager, SQLiteProjectIndexCache sqliteCache)
        {
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            Scene3DPreview = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
        }

        public bool IsClosingOrClosed => false;
        public bool IsWindowVisible => true;
        public bool IsViewportAvailable => true;
        public bool IsSceneModeActive => true;
        public bool IsTransformGizmoDragging => false;
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public Scene3DPreviewViewModel Scene3DPreview { get; }
        public SceneTransformEditorViewModel? DockedTransformEditorVm => null;
        public MaterialEditorViewModel? DockedMaterialEditorVm => null;
        public int MaxCachedPreviewTextureDimension => 512;

        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StatusStripUpdate(string text) { }
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task<Scene3DLeavePromptChoice> ShowLeaveSceneSessionPromptAsync(int pendingCount) => Task.FromResult(Scene3DLeavePromptChoice.Discard);
        public Task<bool> ShowOpenModdingHubAfterQueuePromptAsync(int stagedCount, int totalQueued, int distinctFiles) => Task.FromResult(false);
        public Task OpenModdingHubAsync(int initialTabIndex) => Task.CompletedTask;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void RemovePendingFileFromProgressiveQueue(string diskPath) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRoot) => Task.CompletedTask;
        public Func<Renderer, Mesh?> CreateSceneMeshResolver() => static _ => null;
        public AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr) => null;
        public AssetHandle? FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr) => null;
        public AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle) => null;
        public string GetPreviewObjectKey(AssetStudio.Object obj) => string.Empty;
        public Texture2D? ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr) => null;
        public bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null) => false;
        public bool ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint) => false;
        public List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey) => new();
        public AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string materialAssetId) => null;
        public Material? ResolveMaterialForPreview(Material rootMat) => rootMat;
        public Texture2D? FindTextureForMaterial(Material mat) => null;
        public bool IsDecalMeshOrObjectName(string? name) => false;
        public string GetPreviewHandleName(string assetId, string fallback) => fallback;
        public float ClampPreviewColor(float channel) => Math.Clamp(channel, 0f, 1f);
        public string? ResolveLazyHandleSourcePath(AssetHandle handle) => null;
        public TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(string assetId, int maxDimension, bool isNormalMap) => null;
        public TexturePreviewImageResult? LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension, bool isNormalMap) => null;
        public byte[]? ConvertPreviewImageToRgbaBytes(TexturePreviewImageResult? image, out int width, out int height, bool preserveAlpha, bool preserveRawAlpha) { width = 0; height = 0; return null; }
        public void ConvertBgraToPreviewRgbaInPlace(byte[] bgra, bool preserveAlpha) { }
        public (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes) => (false, false);
        public void ApplyScene3DMeshBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch, bool forceGlUpload = false) { }
        public long GetPendingScene3DMeshUploadBytes() => 0;
        public long GetPendingScene3DTextureUploadBytes() => 0;
        public void ApplyScene3DTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch, bool forceGlUpload = false) { }
        public void NotifyDeferredGlFallbackSyncCompleted(Scene3DPreviewSnapshot snapshot, bool syncedMeshes, bool syncedTextures, bool completedSuccessfully) { }
        public void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot) { }
        public void SetScene3DAnimationFrame(Scene3DAnimationFrame frame) { }
        public void ClearScene3DAnimationFrame() { }
        public void SetAnimationScrubberSmallChange(double smallChange) { }
        public void StartAnimationTimer() { }
        public void StopAnimationTimer() { }
        public Task<AssetItem?> ResolveAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName) => Task.FromResult<AssetItem?>(null);
        public AssetStudio.Object? ResolveAssetForPreview(AssetItem item) => null;
        public void EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? file) { }
        public void StopShaderView() { }
        public void CloseAllDockedEditors(bool restoreLivePreview) { }
        public void ClearDockedAssetSessionEdit() { }
        public void RefreshActiveEditHistory() { }
        public void UpdateSelectedItemEditBadge() { }
        public void ForgetSessionAsset(Scene3DAssetSessionEdit edit) { }
        public void ClearAllViewportOverrides() { }
        public void ApplyLiveTransformOverride(Scene3DLiveTransformOverride liveOverride) { }
        public void RemoveLiveTransformOverride(string sourceFileName, long gameObjectPathId) { }
        public void SyncDockedTransformGizmo() { }
        public void SetSessionMaterialOverride(MaterialLivePreviewOverride liveOverride) { }
        public void RemoveSessionMaterialOverride(string fileName, long pathId) { }
        public string? ResolveCurrentProjectRootForHistory() => null;
        public string? TryFindMatchingAddressablesCatalog(string sourceFilePath) => null;
        public string DescribeTransformSpecSummary(TransformEditSpec spec) => string.Empty;
        public string DescribeGameObjectSpecSummary(GameObjectEditSpec spec) => string.Empty;
        public string DescribeMaterialSpecSummary(MaterialEditSpec spec) => string.Empty;
        public bool TryResolveLocalTextureEditTarget(MaterialPendingLocalTextureEdit localEdit, SerializedFile? materialSourceFile, string materialDiskPath, string? materialSerializedEntryName, out string? targetDiskPath, out string? targetSerializedEntry)
        {
            targetDiskPath = null;
            targetSerializedEntry = null;
            return false;
        }
    }

    private sealed class StaleProjectLoadingHostFake : IProjectLoadingHost
    {
        public StaleProjectLoadingHostFake(MainWindowViewModel viewModel, AssetsManager assetsManager, SQLiteProjectIndexCache sqliteCache)
        {
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
        }

        public List<string> CallLog { get; } = new();
        public Action<string>? OnStatusStripUpdate { get; set; }
        public ProjectSessionScope? ProjectSessionScope { get; set; }
        public ExecutionContextToken CurrentToken { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public AppSettings AppSettings { get; } = new();
        public ProjectLaunchContext? ProjectContext => null;
        public IUiDispatcher UiDispatcher => ImmediateUiDispatcher.Instance;
        public ProjectScanResult? CurrentScanResult { get; set; }
        public bool IsWindowClosingOrClosed { get; set; }
        public bool IsReturningToProjectManager { get; set; }
        public long LazyIndexingSessionId => 1;
        public int LastReadableAssetFileCount => 0;
        public int LastEncryptedFileCount => 0;
        public bool IsArenaAssetListMode { get; set; }
        public bool IsBuildingAssetStructures { get; set; }
        public bool IsBuildingLazyConnections { get; set; }
        public int ExportableAssetCount => 0;
        public int VisibleAssetCount => 0;
        public IReadOnlyList<AssetItem> VisibleAssets => Array.Empty<AssetItem>();
        public VirtualAssetList VisibleAssetItems => ViewModel.AssetList.VisibleItems;
        public IReadOnlyList<AssetClassItem> AssetClassItems => Array.Empty<AssetClassItem>();
        public AssetClassItem? ClassFilterOverride => null;
        public string? AssetListSortMember => null;
        public bool AssetListSortDescending => false;
        public string? CurrentSearchText => null;
        public string? CurrentlySelectedUniqueId => null;
        public int ForegroundLazyLoadCount => 0;
        public bool ActiveMeshMaterialsLoading => false;
        public bool IsVideoPreviewBusyForPreload => false;
        public ConcurrentDictionary<string, string> LazySourcePathBySerializedFile { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> LazySourceFileSearchCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ResolvedSourcePathCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public object PreviewCacheLock { get; } = new();
        public object PreloaderLock { get; } = new();
        public HashSet<string> PreloadedUniqueIds { get; } = new(StringComparer.Ordinal);
        public ExecutionContextToken CaptureExecutionContextToken() => CurrentToken;

        public HashSet<ClassIDType>? GetSelectedFilterTypesIfNotAll() => null;
        public List<ClassIDType> GetActiveFilterTypesList() => new();
        public Task<IReadOnlyList<string>> PickOpenFilesDialogAsync(string title, bool allowMultiple) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<string?> PickLoadFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickExportFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<RiskyLoadChoice> ConfirmFolderLoadIfRiskyAsync(string folderPath) => Task.FromResult(RiskyLoadChoice.Cancel);
        public Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(string[] filePaths, bool allowPrompt)
            => Task.FromResult<(int, int, IReadOnlyList<StreamEncryptionBarrier>)>((0, 0, Array.Empty<StreamEncryptionBarrier>()));
        public Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(string folderPath, ProjectScanResult scanResult, string statusPrefix) => Task.FromResult(scanResult);
        public void EnsureLocalDecryptionLoaded(string? projectRoot) { }
        public void RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix) { }
        public void ApplyManualCoverageToUi(int readableCount, int encryptedCount, IReadOnlyList<StreamEncryptionBarrier> barriers) { }
        public void ApplyScanCoverageToUi(ProjectScanResult? scanResult) { }
        public double ComputeEffectiveLoadingProgress(double stagePercent) => stagePercent;
        public string FormatPartialCoverageSuffix() => string.Empty;
        public void SaveLoadFolder(string path) { }
        public void SaveExportFolder(string path) { }
        public void ResetFormPreservingWorkspaceTabs() => CallLog.Add("ResetFormPreservingWorkspaceTabs");
        public void PrepareWorkspaceTabsForLoadedProject() { }
        public void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() { }
        public void ApplyUnityVersionOption() { }
        public void StartProjectAnalysisAsync(string folderPath, bool forceRefresh) { }
        public bool PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount) => false;
        public void ShowMemoryPressureError(MemoryPressureException ex) { }
        public void StatusStripUpdate(string text) => OnStatusStripUpdate?.Invoke(text);
        public void Log(LoggerEvent loggerEvent, string message) { }
        public void ShowIndexingProgressPanel(IndexingProgressUpdate update, int percentDecimals = 1) { }
        public void ShowIndexingProgressPanel(ProjectIndexingState state, int percentDecimals = 1) { }
        public void ShowIndexingProgressPanel(string status, int processedFiles, int totalFiles, int pendingFiles, double percentComplete, string currentFile, string lastReadFile, DateTime? updatedAt, int percentDecimals = 1) { }
        public void BuildFilterTypeMenu() { }
        public void EnsureAssetListItemsSource() { }
        public void SyncFilterInputsToAssetListViewModel() { }
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public void FilterAssetClasses() { }
        public void UpdateAssetClassesIncremental(List<AssetClassItem> items) { }
        public void RefreshLazySceneHierarchyAsync(long sessionId) { }
        public void ResetAssetGalleryThumbnails() { }
        public void TriggerAutoRefreshActivePreviewIfNeeded() { }
        public void SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount) { }
        public void ClearObjectToAssetItemCache() { }
        public void ClearPreviewSessionCachesAfterCacheClear() { }
        public void ApplyEagerBuildResult(ProjectAssetStructuresBuildResult result, bool incremental) => CallLog.Add("ApplyEagerBuildResult");
        public void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots) => CallLog.Add("ApplyEagerSceneHierarchy");
        public bool IsIdentityArenaIndices(int[] indices, int count) => false;
        public bool IsStrictlyIncreasingIndices(int[] indices, int count) => false;
        public bool ShouldPauseBackgroundWork() => false;
        public Task WaitForUserInteractionPriorityToClearAsync(CancellationToken token) => Task.CompletedTask;
        public void YieldBackgroundWorkForUserInteraction() { }
        public string FormatAssetClass(AssetClassItem item) => item.Name;
        public bool ShouldSkipPreloadWindowForVideo(AssetItem currentItem) => false;
        public void RemovePendingFileFromProgressiveQueue(string sourcePath) { }
        public string? ResolveLazyHandleSourcePath(AssetHandle handle) => null;
        public void RememberLazySourcePath(string? sourcePath) { }
        public void RememberLazyHandleSourcePath(AssetHandle handle) { }
        public void RememberLazySourcePathForSerializedFile(string? serializedFileName, string? sourcePath) { }
        public OperationScope? BeginScopedOperation(TaskCenterCategory category, string title, string? detail = null, bool canCancel = true, CancellationToken externalCancellationToken = default) => null;
    }

    private sealed class StaleWorkspaceHostFake : IWorkspaceHost
    {
        private readonly ProjectSessionScope _session;
        private readonly WorkspaceScope _workspace;
        private int _snapshotCalls;

        public StaleWorkspaceHostFake(MainWindowViewModel viewModel, ProjectSessionScope session, WorkspaceScope workspace)
        {
            ViewModel = viewModel;
            _session = session;
            _workspace = workspace;
            CurrentToken = session.CreateExecutionToken(tabId: "tab-1", tabGeneration: 1L);
        }

        public int SnapshotCalls => Volatile.Read(ref _snapshotCalls);
        public Action? BeforeSnapshotHook { get; set; }
        public ExecutionContextToken CurrentToken { get; set; }
        public List<AssetItem> EagerExportableAssetsOverride { get; set; } = new();
        public List<AssetItem> LastFilteredEagerAssets { get; private set; } = new();

        public bool IsClosingOrClosed => false;
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager => _session.AssetsManager;
        public AppSettings AppSettings => _session.Settings;
        public ProjectLaunchContext? ProjectContext => null;
        public WorkspaceProductivityStore ProductivityStore => _workspace.Layout.Store;
        public bool IsArenaAssetListMode => false;
        public IReadOnlyList<AssetItem> EagerExportableAssets
        {
            get
            {
                Interlocked.Increment(ref _snapshotCalls);
                BeforeSnapshotHook?.Invoke();
                return EagerExportableAssetsOverride;
            }
        }

        public string? GetCurrentCacheFolderPath() => _session.ProjectRootPath;
        public IReadOnlyList<string>? GetLastLoadedPaths() => null;
        public AssetItem? GetSelectedAssetItem() => null;
        public AssetItem? GetBookmarkTargetAssetItem() => null;
        public string GetCurrentSearchBoxText() => string.Empty;
        public IReadOnlyList<ClassIDType> GetSelectedFilterTypes() => Array.Empty<ClassIDType>();
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) { }
        public void ApplyLayoutPresetToView(WorkspaceLayoutPreset preset, bool applyTabs) { }
        public void ApplySplitColumnsToView(WorkspaceSplitLayoutUpdate layout) { }
        public void ApplyTabIndicesToView(int? leftTabIndex, int? rightTabIndex) { }
        public void ApplySearchBoxTextToView(string text, bool cancelDebounce) { }
        public void SyncKeyBindingsToView(IReadOnlyList<WorkspaceCommandBindingEntry> bindings) { }
        public void SaveAppSettings() { }
        public void ReportStatus(string message) { }
        public void LogError(string message) { }
        public void PrioritizeUserInteraction() { }
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public int[] SnapshotExportableArenaIndices() => Array.Empty<int>();
        public void ApplyFilteredArenaIndices(int[] matchedIndices) { }
        public void ApplyFilteredEagerAssets(List<AssetItem> matchedItems) => LastFilteredEagerAssets = new List<AssetItem>(matchedItems);
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;
        public Task NavigateBackHistoryAsync() => Task.CompletedTask;
        public Task NavigateForwardHistoryAsync() => Task.CompletedTask;
        public Task ClearAssetListFiltersForNavigationAsync() => Task.CompletedTask;
        public Task ExportSelectedAssetsAsync() => Task.CompletedTask;
        public bool FocusSearchBox() => false;
        public bool FocusNavigationRegion() => false;
        public bool FocusPreviewRegion() => false;
        public bool FocusTaskCenterRegion() => false;
        public ExecutionContextToken CaptureExecutionContextToken() => CurrentToken;
        public CancellationToken SessionCancellationToken => _session.CancellationToken;
        public CancellationToken ActiveTabCancellationToken => _workspace.ActiveTabScope?.CancellationToken ?? CancellationToken.None;
        public ModBatchQueueService? SessionModBatchQueue => _session.ModBatchQueue;
    }

    [Fact]
    public async Task CancelledProgressiveFolderScan_DoesNotClearOrReindexActiveProject()
    {
        using var temp = new TempTestDir("isolation-cancel-scan-");
        Assert.True(File.Exists(Fixture60005BundlePath), $"Missing real fixture: {Fixture60005BundlePath}");

        var scanDir = temp.CreateSubDir("scan-target");
        File.Copy(Fixture60005BundlePath, Path.Combine(scanDir, "fixture.bundle"));

        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "active-project-before-cancel",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        session.AssetsManager.InstanceDisableMemoryPressureCheck = true;
        session.AssetsManager.LoadFiles(Fixture60005BundlePath);
        int initialFileCount = session.AssetsManager.assetsFileList.Count;
        int initialObjectCount = session.AssetsManager.assetsFileList.Sum(static sf => sf.Objects.Count);
        Assert.True(initialFileCount > 0);
        Assert.True(initialObjectCount > 0);

        var coordinator = new ProjectLoadingCoordinator();
        var host = new StaleProjectLoadingHostFake(mainVm, session.AssetsManager, session.SqliteIndexCache)
        {
            ProjectSessionScope = session,
            CurrentToken = session.CreateExecutionToken(),
            OnStatusStripUpdate = status =>
            {
                if (status.Contains("scanning folder...", StringComparison.Ordinal))
                {
                    coordinator.CancelProgressiveScan();
                }
            }
        };

        await coordinator.BeginProgressiveLoadAsync(host, new[] { scanDir }, "Indexing folder");

        Assert.Null(host.CurrentScanResult);
        Assert.DoesNotContain("ResetFormPreservingWorkspaceTabs", host.CallLog);
        Assert.DoesNotContain("ApplyEagerBuildResult", host.CallLog);
        Assert.Equal(initialFileCount, session.AssetsManager.assetsFileList.Count);
        Assert.Equal(initialObjectCount, session.AssetsManager.assetsFileList.Sum(static sf => sf.Objects.Count));
    }

    [Fact]
    public async Task MultiProjectClearResetSharedStateFalse_AndModdingHubUsesActiveSessionQueueWithoutWipingOnClose()
    {
        using var temp = new TempTestDir("isolation-multi-clear-modhub-");
        Assert.True(File.Exists(Fixture60005BundlePath), $"Missing real fixture: {Fixture60005BundlePath}");
        Assert.True(File.Exists(Fixture20223StandaloneAssetsPath), $"Missing real fixture: {Fixture20223StandaloneAssetsPath}");

        using var root = CreateIsolatedCompositionRoot(temp);
        var registry = root.ProjectSessionRegistry;

        var sessionA = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-a-clear",
            ProjectRootPath = Path.GetDirectoryName(Fixture60005BundlePath)!,
            IndexCacheDirectory = temp.CreateSubDir("idx-a"),
            IsLazyMode = false
        }, activate: true);

        var sessionB = registry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-b-sibling",
            ProjectRootPath = Path.GetDirectoryName(Fixture20223StandaloneAssetsPath)!,
            IndexCacheDirectory = temp.CreateSubDir("idx-b"),
            IsLazyMode = false
        }, activate: false);

        var scopeA = sessionA.ProjectSession;
        var scopeB = sessionB.ProjectSession;
        scopeA.AssetsManager.InstanceDisableMemoryPressureCheck = true;
        scopeB.AssetsManager.InstanceDisableMemoryPressureCheck = true;
        scopeA.AssetsManager.LoadFiles(Fixture60005BundlePath);
        scopeB.AssetsManager.LoadFiles(Fixture20223StandaloneAssetsPath);

        int siblingFilesBefore = scopeB.AssetsManager.assetsFileList.Count;
        int siblingObjectsBefore = scopeB.AssetsManager.assetsFileList.Sum(static sf => sf.Objects.Count);
        Assert.True(siblingFilesBefore > 0);
        Assert.True(siblingObjectsBefore > 0);

        var previousGlobalCacheDir = BundleFile.CacheDirectory;
        var sentinelCacheDir = temp.CreateSubDir("shared-bundle-cache-sentinel");
        try
        {
            BundleFile.CacheDirectory = sentinelCacheDir;
            scopeA.AssetsManager.Clear(resetSharedState: false);

            Assert.Empty(scopeA.AssetsManager.assetsFileList);
            Assert.Equal(siblingFilesBefore, scopeB.AssetsManager.assetsFileList.Count);
            Assert.Equal(siblingObjectsBefore, scopeB.AssetsManager.assetsFileList.Sum(static sf => sf.Objects.Count));
            Assert.Equal(sentinelCacheDir, BundleFile.CacheDirectory);
        }
        finally
        {
            BundleFile.CacheDirectory = previousGlobalCacheDir;
        }

        // Verify ModdingCoordinator.CreateModdingHubViewModel(host) uses active session's ModBatchQueue
        // and closing the project session does NOT wipe queued edits.
        var queuedEdit = ModBatchQueuedItem.Create(
            Fixture20223StandaloneAssetsPath,
            "sharedassets0.assets",
            "TextAsset",
            "persisted_edit",
            424242,
            "keep queued edit across close",
            new BatchTextAssetEdit("sharedassets0.assets", 424242, Encoding.UTF8.GetBytes("edited")));
        scopeB.ModBatchQueue.Enqueue(queuedEdit);

        var modCoord = new ModdingCoordinator();
        var modHost = new MinimalModdingWorkflowHostFake(scopeB.AssetsManager, scopeB.ProjectRootPath, scopeB.ModBatchQueue);
        var historyStore = new ModHistoryStore(Path.Combine(temp.Root, "mod-hub-history.json"));
        var hubVm = modCoord.CreateModdingHubViewModel(modHost, initialTabIndex: 2, historyStore: historyStore);
        try
        {
            Assert.Equal(1, hubVm.BatchQueueCount);
            Assert.Contains(hubVm.FilteredBatchQueueItems, item => item.Item.PathId == 424242 && item.Item.AssetName == "persisted_edit");
        }
        finally
        {
            hubVm.Dispose();
        }

        Assert.True(await registry.CloseSessionAsync(sessionA.SessionId));
        Assert.True(await registry.CloseSessionAsync(sessionB.SessionId));

        var remainingSnapshot = scopeB.ModBatchQueue.GetSnapshot();
        Assert.Single(remainingSnapshot);
        Assert.Equal("persisted_edit", remainingSnapshot[0].AssetName);
    }

    [Fact]
    public void Scene3DCoordinator_SuspendForHiddenTab_ClearsIsLoadingSo3DPreviewNeverSticks()
    {
        using var temp = new TempTestDir("isolation-scene3d-suspend-");
        using var manager = new AssetsManager();
        using var sqliteCache = new SQLiteProjectIndexCache(temp.CreateSubDir("sqlite"));
        var host = new MinimalScene3DHostFake(manager, sqliteCache);
        using var coordinator = new Scene3DCoordinator(new Scene3DSessionState(), host);

        host.Scene3DPreview.BeginLoading("TestScene", "Loading test scene...");
        Assert.True(host.Scene3DPreview.IsLoading);

        coordinator.SuspendForHiddenTab();

        Assert.True(coordinator.IsSuspendedForHiddenTab);
        Assert.False(host.Scene3DPreview.IsLoading);
    }

    [Fact]
    public void WorkspaceTabCoordinator_CallsResumePreviewAfterHiddenTabOnSwitch_AndClearTabSuspensionSnapshotOnClose()
    {
        using var temp = new TempTestDir("isolation-tab-resume-clear-");
        var deferredUi = new DeferredTestUiDispatcher();
        using var root = CreateIsolatedCompositionRoot(temp, deferredUi);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-tab-hooks",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var host = new RichWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, deferredUi);
        coordinator.Initialize();

        var assetA = CreateTestAssetItem("AssetAlpha", 111, ClassIDType.Texture2D, "a.assets");
        var assetB = CreateTestAssetItem("AssetBeta", 222, ClassIDType.Material, "b.assets");
        mainVm.AssetList.EagerExportableAssets = new List<AssetItem> { assetA, assetB };

        coordinator.OnAssetSelected(assetA);
        var tabA = mainVm.WorkspaceTabs.ActiveTab!;

        var tabB = mainVm.WorkspaceTabs.OpenNewTab();
        coordinator.OnAssetSelected(assetB);
        deferredUi.DrainAll();

        int resumeBeforeSwitch = host.ResumePreviewAfterHiddenTabCallCount;
        mainVm.WorkspaceTabs.ActivateTab(tabA);
        deferredUi.DrainAll();

        Assert.True(
            host.ResumePreviewAfterHiddenTabCallCount > resumeBeforeSwitch,
            "Activating a workspace tab with Preview visible must invoke IWorkspaceTabHost.ResumePreviewAfterHiddenTab().");

        Assert.True(mainVm.WorkspaceTabs.CloseTab(tabB));
        deferredUi.DrainAll();

        Assert.Contains(tabB.TabId, host.ClearedTabSuspensionSnapshots);
    }

    [Fact]
    public void Scene3D_AfterHiddenTabSuspend_LoadAndResumeKeepFreeCameraAndWalkPhysicsActive()
    {
        var floorVerts = new float[]
        {
            -20f, 0f, -20f, 0f, 1f, 0f, 0f, 0f,
             20f, 0f, -20f, 0f, 1f, 0f, 1f, 0f,
             20f, 0f,  20f, 0f, 1f, 0f, 1f, 1f,
            -20f, 0f,  20f, 0f, 1f, 0f, 0f, 1f
        };
        var floorIndices = new int[] { 0, 2, 1, 0, 3, 2 };
        var floorMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            MeshSourceFileName = "scene_walk_test.assets",
            MeshPathId = 1001,
            LocalMin = new System.Numerics.Vector3(-20f, -0.1f, -20f),
            LocalMax = new System.Numerics.Vector3(20f, 0.1f, 20f),
            PreparedGeometry = new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = floorVerts,
                Indices = floorIndices
            }
        };
        var floorItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "WalkFloor",
            SourceFileName = "scene_walk_test.assets",
            GameObjectPathId = 2001,
            IsActive = true,
            IsCollider = true,
            ColliderKind = ColliderKind.Box,
            WorldMatrix = System.Numerics.Matrix4x4.Identity,
            WorldMin = new System.Numerics.Vector3(-20f, -0.5f, -20f),
            WorldMax = new System.Numerics.Vector3(20f, 0f, 20f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "walk_e2e_scene",
            BoundsMin = new System.Numerics.Vector3(-20f, -1f, -20f),
            BoundsMax = new System.Numerics.Vector3(20f, 10f, 20f),
            UniqueMeshes = new List<Scene3DUniqueMesh> { floorMesh },
            Items = new List<Scene3DRenderItem> { floorItem }
        };

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
        vm.LoadSnapshot(snapshot);
        vm.IsFreeCameraEnabled = true;

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));

        // 1) Simulate leaving a previous tab (sets both _suspendedForHiddenTab and scene3DSuspendedByHiddenTab).
        control.SuspendForHiddenTab();
        Assert.True(control.IsSuspendedForHiddenTab);

        // 2) Load Scene3D via streaming (real Preview 3D path). Incoming load MUST clear hidden-tab suspension.
        control.LoadFullScene3DStreaming(snapshot, vm);
        Assert.False(control.IsSuspendedForHiddenTab);
        Assert.False(control.IsScene3DSuspendedByHiddenTab);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pressedKeys = (HashSet<global::Avalonia.Input.Key>)typeof(MeshPreviewControl)
            .GetField("pressedFlyKeys", flags)!
            .GetValue(control)!;
        var ensureFly = typeof(MeshPreviewControl).GetMethod("EnsureSceneFlyTimerRunning", flags)!;
        var lastSteppedField = typeof(MeshPreviewControl).GetField("sceneFlyLastSteppedTimestamp", flags)!;
        var lastTickField = typeof(MeshPreviewControl).GetField("sceneFlyLastTickTimestamp", flags)!;
        var navCamProp = typeof(MeshPreviewControl).GetProperty("NavigationCamera", flags)!;
        System.Numerics.Vector3 ReadCameraPos()
        {
            var cam = navCamProp.GetValue(control)!;
            return (System.Numerics.Vector3)cam.GetType().GetProperty("Position")!.GetValue(cam)!;
        }

        // 3) Free camera WASD continuous movement MUST start loop and move camera without repeated clicks.
        var posBefore = ReadCameraPos();
        pressedKeys.Add(global::Avalonia.Input.Key.W);
        ensureFly.Invoke(control, null);
        Assert.True(control.IsSceneNavigationLoopActive, "Free camera navigation loop must start after LoadFullScene3DStreaming.");

        long fakeStep = System.Diagnostics.Stopwatch.Frequency / 30;
        lastSteppedField.SetValue(control, 0L);
        lastTickField.SetValue(control, System.Diagnostics.Stopwatch.GetTimestamp() - fakeStep);
        control.StepActiveNavigationFrameFromHost();
        var posAfter = ReadCameraPos();
        Assert.True(
            System.Numerics.Vector3.Distance(posBefore, posAfter) > 0.01f,
            $"Free camera W movement must advance position continuously (before={posBefore}, after={posAfter}).");
        pressedKeys.Clear();
        control.StepActiveNavigationFrameFromHost();
        Assert.False(control.IsSceneNavigationLoopActive, "Free camera loop should stop cleanly when no movement keys are held.");

        // 4) Walk Mode MUST build colliders, engage physics/navigation loop, and move avatar on W.
        vm.IsWalkModeEnabled = true;
        control.SyncScene3DSettingsFromViewModel();
        Assert.True(control.IsSceneNavigationLoopActive, "Walk mode must activate the physics/navigation loop.");

        var colliderField = typeof(MeshPreviewControl).GetField("sceneColliderIndex", flags)!;
        var tryApplyCollider = typeof(MeshPreviewControl).GetMethod("TryApplyPendingColliderIndexOnUiThread", flags)!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (colliderField.GetValue(control) == null && sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            tryApplyCollider.Invoke(control, new object?[] { vm });
            if (colliderField.GetValue(control) == null)
            {
                Thread.Sleep(15);
            }
        }
        Assert.NotNull(colliderField.GetValue(control));

        var walkPosBefore = control.WalkController.FeetPosition;
        pressedKeys.Add(global::Avalonia.Input.Key.W);
        ensureFly.Invoke(control, null);
        for (int step = 0; step < 8; step++)
        {
            lastSteppedField.SetValue(control, 0L);
            lastTickField.SetValue(control, System.Diagnostics.Stopwatch.GetTimestamp() - fakeStep);
            control.StepActiveNavigationFrameFromHost();
        }
        var walkPosAfter = control.WalkController.FeetPosition;
        Assert.True(
            System.Numerics.Vector3.Distance(walkPosBefore, walkPosAfter) > 0.01f,
            $"Walk avatar must react to W input with physics active (before={walkPosBefore}, after={walkPosAfter}).");
        pressedKeys.Clear();

        // 5) Suspend -> ResumeScene3DAfterHiddenTab MUST clear BOTH flags and restart walk loop.
        control.SuspendForHiddenTab();
        Assert.True(control.IsSuspendedForHiddenTab);
        Assert.True(control.IsScene3DSuspendedByHiddenTab);
        Assert.False(control.IsSceneNavigationLoopActive);

        control.ResumeScene3DAfterHiddenTab();
        Assert.False(control.IsSuspendedForHiddenTab);
        Assert.False(control.IsScene3DSuspendedByHiddenTab);
        Assert.True(control.IsSceneNavigationLoopActive, "Resuming Scene3D after hidden tab must restart walk physics loop.");
    }

    [Fact]
    public void SceneFrameBuilder_CapturesMaterialVariantsAndIsolatesItemDenseCacheAcrossReset()
    {
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "MaterialObj",
            SourceFileName = "scene_variants.assets",
            MaterialSourceFileName = "scene_variants.assets",
            MaterialPathId = 4242,
            GameObjectPathId = 100,
            IsActive = true,
            WorldMatrix = System.Numerics.Matrix4x4.Identity,
            WorldMin = new System.Numerics.Vector3(-1f, -1f, -1f),
            WorldMax = new System.Numerics.Vector3(1f, 1f, 1f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "variants_isolation_test",
            Items = new List<Scene3DRenderItem> { item }
        };

        using var state = new Scene3DShaderViewSessionState { Snapshot = snapshot };
        var variantsA = state.Variants;
        // Advance variantsA's key counter so its resolved material key differs from a fresh scene.
        variantsA.ReserveKey();
        variantsA.ReserveKey();

        var drawStateA = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState> { [3] = Scene3DShaderAssetState.Ready },
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int> { 0 },
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            environmentLoadCompleted: true,
            System.Collections.Frozen.FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
            Array.Empty<Scene3DReflectionProbeBounds>(),
            variantsA);

        var request = new Scene3DShaderViewRequest(
            System.Numerics.Matrix4x4.Identity,
            System.Numerics.Matrix4x4.Identity,
            System.Numerics.Vector3.Zero,
            64,
            64,
            snapshot,
            new[] { new Scene3DShaderViewItem(item, System.Numerics.Matrix4x4.Identity, 1f) });

        var builder = new SceneFrameBuilder(state);
        using var device = new Scene3DShaderViewTests.RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Recording");
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        // Reset scene before retired worker runs with drawStateA.
        state.ClearSceneState();
        state.Snapshot = snapshot;
        var variantsB = state.Variants;
        Assert.NotSame(variantsA, variantsB);
        Assert.Null(state.ItemDenseCache);

        _ = builder.BuildAndRenderFrame(
            renderer, request, drawStateA, Scene3DDisplayMode.LitPbr,
            enableShadows: false, enableSkybox: false, enableFog: false,
            allowSharedPresent: false, forceRender: true, time: 0f, CancellationToken.None);

        // Retired drawStateA must NEVER pollute variantsB or install its dense cache onto the new scene.
        Assert.Null(state.ItemDenseCache);
        Assert.True(variantsB.TryGetRealMaterialKey(
            item,
            System.Collections.Frozen.FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
            uses2DRenderer: false,
            out int keyInB,
            out _,
            out _,
            out _));
        Assert.Equal(1, keyInB);

        // Rendering with drawStateB installs a cache keyed to variantsB and never reuses variantsA's keys.
        var drawStateB = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState> { [1] = Scene3DShaderAssetState.Ready },
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int> { 0 },
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            environmentLoadCompleted: true,
            System.Collections.Frozen.FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
            Array.Empty<Scene3DReflectionProbeBounds>(),
            variantsB);

        _ = builder.BuildAndRenderFrame(
            renderer, request, drawStateB, Scene3DDisplayMode.LitPbr,
            enableShadows: false, enableSkybox: false, enableFog: false,
            allowSharedPresent: false, forceRender: true, time: 0f, CancellationToken.None);

        Assert.NotNull(state.ItemDenseCache);
        Assert.Same(variantsB, state.ItemDenseCache!.Variants);
        Assert.Equal(1, state.ItemDenseCache.RealMaterialKeys[0]);
    }

    [Fact]
    public void SceneRenderingCoordinator_AbortedTransition_RecreatesPrepCtsAndClearsDispatchedFastMeshes()
    {
        using var manager = new AssetsManager();
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "aborted_transition_scene" };
        using var state = new Scene3DShaderViewSessionState { Snapshot = snapshot };
        using var device = new Scene3DShaderViewTests.RecordingScenePreviewDevice(ShaderPreviewBackendKind.Vulkan, "Recording");
        using var worker = new Scene3DShaderViewWorker(() => new D3D11ShaderPreviewRenderer.SceneRenderer(device));
        state.Worker = worker;
        state.ReplacePrepCts(new CancellationTokenSource());
        state.DispatchedFastMeshIndices.Add(7);

        var host = new FakeSceneRenderingHost(manager)
        {
            IsShaderViewAvailable = true,
            CurrentSnapshot = snapshot
        };
        using var coordinator = new SceneRenderingCoordinator(state, host);

        coordinator.PauseForSceneTransition();
        Assert.Null(state.PrepCts);
        Assert.Empty(state.DispatchedFastMeshIndices);
        Assert.True(host.SuspendForHiddenTabCalled);

        coordinator.ResumeAfterAbortedTransition();
        Assert.True(host.ResumeAfterHiddenTabCalled);
        Assert.NotNull(state.PrepCts);
        Assert.False(state.PrepCts!.IsCancellationRequested);
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_PresentLifecycleDuringDispose_DoesNotConstructRenderer()
    {
        int factoryCalls = 0;
        using var worker = new Scene3DShaderViewWorker(() =>
        {
            Interlocked.Increment(ref factoryCalls);
            throw new InvalidOperationException("Present lifecycle drain must not construct a renderer.");
        });

        var packet = new AssetStudio.Avalonia.Services.Vulkan.VulkanZeroCopyFramePacket(
            1, 0, 8, 8, PreviewTextureFormat.Rgba8Unorm, true, true, default, null, null, 0, 1);
        var discardTask = worker.DiscardVulkanPresentFrameAsync(packet);
        var notifyTask = worker.NotifyVulkanPresentConsumerCompletedAsync(packet, consumerSignaledExternalSemaphore: true);
        worker.Dispose();

        await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(await discardTask);
        Assert.False(await notifyTask);
        Assert.Equal(0, Volatile.Read(ref factoryCalls));
    }

    [Fact]
    public async Task NativeMeshPresentationGate_ResetAsync_ReleasesResourcesWithoutClosingGate()
    {
        var gate = new NativeMeshPresentationGate();
        int resets = 0;
        int closes = 0;

        await gate.ResetAsync(() => resets++);
        Assert.Equal(1, resets);
        Assert.False(gate.IsClosed);

        await gate.WaitAsync();
        gate.Release();

        await gate.CloseAsync(() => closes++);
        Assert.Equal(1, closes);
        Assert.True(gate.IsClosed);

        Assert.True(MainWindow.GpuPresentationShutdownTimeout > TimeSpan.Zero
            && MainWindow.GpuPresentationShutdownTimeout <= TimeSpan.FromSeconds(10));
        Assert.Equal(2, typeof(MainWindow).GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length);
    }

    [Fact]
    public async Task WorkspaceTabCoordinator_Scene3DActivation_ReleasesUiSyncSuppressionAcrossAwaits()
    {
        using var temp = new TempTestDir("isolation-uisync-scene3d-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-uisync-scene3d",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = true
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var host = new UiSyncObservingWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
        host.SuppressionProbe = () => coordinator.IsSuppressingFeedback;
        coordinator.Initialize();

        var sceneRoot = new GameObjectNode
        {
            Name = "LazyScene3D",
            IsLazySceneRoot = true,
            IsSceneLoaded = false,
            LazyScene = new LazySceneDescriptor
            {
                Name = "LazyScene3D",
                SerializedFileName = "lazy_scene.assets"
            }
        };
        var childNode = new GameObjectNode
        {
            Name = "TargetChild3D",
            CachedGameObjectPathId = 9001,
            CachedSerializedFileName = "lazy_scene.assets"
        };
        mainVm.SceneHierarchy.SetLazySceneRoots(new[] { sceneRoot }, realGeometrySceneCount: 1);

        var filterEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var filterGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expandEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expandGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        host.OnFilterAssetListAsync = async _ =>
        {
            filterEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await filterGate.Task.ConfigureAwait(false);
        };
        host.OnExpandLazySceneNodeAsync = async node =>
        {
            Assert.Same(sceneRoot, node);
            expandEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await expandGate.Task.ConfigureAwait(false);
            sceneRoot.AddChild(childNode);
            sceneRoot.IsSceneLoaded = true;
            sceneRoot.IsExpanded = true;
            mainVm.SceneHierarchy.RebuildVisibleNodes();
        };
        host.OnPreviewScene3DAsync = async (node, entireScene, restoreState) =>
        {
            Assert.Same(childNode, node);
            Assert.False(entireScene);
            Assert.NotNull(restoreState);
            previewEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await previewGate.Task.ConfigureAwait(false);
        };

        var sceneContext = new WorkspaceTabContext
        {
            TabId = "tab-scene3d",
            Title = "LazyScene3D",
            ContentKind = WorkspaceTabContentKind.Scene3D,
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "scene_filter",
            Scene3DState = new WorkspaceTabScene3DState
            {
                SceneTitle = "LazyScene3D",
                SceneSerializedFileName = "lazy_scene.assets",
                EntireScene = false,
                TargetNodeName = "TargetChild3D",
                TargetNodePathId = 9001
            },
            ExtendedState = new WorkspaceTabExtendedState
            {
                OrbitCamera = new WorkspaceTabOrbitCameraState { HasOrbit = true, Yaw = 0.5f, Pitch = 0.25f, Distance = 6f }
            }
        };
        mainVm.WorkspaceTabs.RestoreFromContexts(new[] { sceneContext }, sceneContext.TabId, persist: false, raiseActivatedEvent: false);
        var sceneTab = mainVm.WorkspaceTabs.ActiveTab!;

        var applyTask = InvokeApplyWorkspaceTabContextAsync(coordinator, sceneTab);

        Assert.False(await filterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "SetSelectedLeftTabIndex", "SetSelectedRightTabIndex", "SetSearchBoxText");

        filterGate.SetResult(true);
        Assert.False(await expandEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "RestoreExtendedScrollOffsets");

        expandGate.SetResult(true);
        Assert.False(await previewEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "SelectSceneTreeNode");

        previewGate.SetResult(true);
        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "TryRestoreAssetCameraState");
    }

    [Fact]
    public async Task WorkspaceTabCoordinator_HierarchyNodeActivation_ReleasesUiSyncSuppressionAcrossAwaits()
    {
        using var temp = new TempTestDir("isolation-uisync-hier-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-uisync-hier",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = true
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var host = new UiSyncObservingWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
        host.SuppressionProbe = () => coordinator.IsSuppressingFeedback;
        coordinator.Initialize();

        var sceneRoot = new GameObjectNode
        {
            Name = "HierScene",
            IsLazySceneRoot = true,
            IsSceneLoaded = false,
            LazyScene = new LazySceneDescriptor
            {
                Name = "HierScene",
                SerializedFileName = "hier.assets"
            }
        };
        var targetNode = new GameObjectNode
        {
            Name = "TargetHierNode",
            CachedGameObjectPathId = 9002,
            CachedSerializedFileName = "hier.assets"
        };
        mainVm.SceneHierarchy.SetLazySceneRoots(new[] { sceneRoot }, realGeometrySceneCount: 1);
        mainVm.Scene3DPreview.BeginLoading("PreviousScene", "Loading...");
        mainVm.Options.EnablePreview = true;

        var filterEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var filterGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expandEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expandGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        host.OnFilterAssetListAsync = async _ =>
        {
            filterEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await filterGate.Task.ConfigureAwait(false);
        };
        host.OnExpandLazySceneNodeAsync = async node =>
        {
            Assert.Same(sceneRoot, node);
            expandEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await expandGate.Task.ConfigureAwait(false);
            sceneRoot.AddChild(targetNode);
            sceneRoot.IsSceneLoaded = true;
        };

        var hierContext = new WorkspaceTabContext
        {
            TabId = "tab-hier",
            Title = "TargetHierNode",
            ContentKind = WorkspaceTabContentKind.SceneHierarchyNode,
            HierarchyNodeName = "TargetHierNode",
            HierarchyNodePathId = 9002,
            HierarchySceneFileName = "hier.assets",
            HierarchyViewMode = "Scenes",
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "hier_filter"
        };
        mainVm.WorkspaceTabs.RestoreFromContexts(new[] { hierContext }, hierContext.TabId, persist: false, raiseActivatedEvent: false);
        var hierTab = mainVm.WorkspaceTabs.ActiveTab!;

        var applyTask = InvokeApplyWorkspaceTabContextAsync(coordinator, hierTab);

        Assert.False(await filterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "SetSelectedLeftTabIndex", "SetSelectedRightTabIndex", "SetSearchBoxText");

        filterGate.SetResult(true);
        Assert.False(await expandEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "ClearScene3DAndLive2DPreviewState");

        expandGate.SetResult(true);
        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "SelectSceneTreeNode", "InspectSceneHierarchyNode");
        Assert.Same(targetNode, host.SelectedSceneNode);
    }

    [Theory]
    [InlineData(WorkspaceRightTab.Preview)]
    [InlineData(WorkspaceRightTab.Dump)]
    [InlineData(WorkspaceRightTab.References)]
    [InlineData(WorkspaceRightTab.Script)]
    public async Task WorkspaceTabCoordinator_AssetActivation_ReleasesUiSyncSuppressionAcrossAwaits(WorkspaceRightTab rightTab)
    {
        using var temp = new TempTestDir("isolation-uisync-asset-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-uisync-asset",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var asset = CreateTestAssetItem("TargetAsset", 1001, ClassIDType.TextAsset, "a.assets");
        var host = new UiSyncObservingWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
        host.SuppressionProbe = () => coordinator.IsSuppressingFeedback;
        coordinator.Initialize();

        mainVm.Scene3DPreview.BeginLoading("PreviousScene", "Loading...");

        var filterEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var filterGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateGate = new TaskCompletionSource<AssetItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightTabEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightTabGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        host.OnFilterAssetListAsync = async _ =>
        {
            filterEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await filterGate.Task.ConfigureAwait(false);
        };
        host.OnLocateAssetItemInAssetListAsync = async _ =>
        {
            locateEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            return await locateGate.Task.ConfigureAwait(false);
        };
        var invokedRightTabHandlers = new ConcurrentQueue<WorkspaceRightTab>();
        Task EnterRightTabAsync(WorkspaceRightTab handlerTab)
        {
            invokedRightTabHandlers.Enqueue(handlerTab);
            rightTabEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            return rightTabGate.Task;
        }
        host.OnUpdateDumpAsync = () => EnterRightTabAsync(WorkspaceRightTab.Dump);
        host.OnUpdateReferencesAsync = () => EnterRightTabAsync(WorkspaceRightTab.References);
        host.OnUpdateScriptAsync = () => EnterRightTabAsync(WorkspaceRightTab.Script);

        var assetContext = new WorkspaceTabContext
        {
            TabId = "tab-asset",
            Title = "TargetAsset",
            ContentKind = WorkspaceTabContentKind.Asset,
            AssetUniqueId = "a#1001",
            PathId = 1001,
            AssetType = "TextAsset",
            AssetTypeId = (int)ClassIDType.TextAsset,
            SerializedFileName = "a.assets",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = rightTab,
            SearchQuery = "asset_filter"
        };
        mainVm.WorkspaceTabs.RestoreFromContexts(new[] { assetContext }, assetContext.TabId, persist: false, raiseActivatedEvent: false);
        var assetTab = mainVm.WorkspaceTabs.ActiveTab!;

        var applyTask = InvokeApplyWorkspaceTabContextAsync(coordinator, assetTab);

        Assert.False(await filterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "SetSelectedLeftTabIndex", "SetSelectedRightTabIndex", "SetSearchBoxText");

        filterGate.SetResult(true);
        Assert.False(await locateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        AssertUiCallsSuppressed(host, "ClearScene3DAndLive2DPreviewState");

        locateGate.SetResult(asset);
        if (rightTab == WorkspaceRightTab.Preview)
        {
            await applyTask.WaitAsync(TimeSpan.FromSeconds(5));
            AssertUiCallsSuppressed(host, "SelectAssetItemInList", "QueuePreviewAsset");
            Assert.Empty(invokedRightTabHandlers);
        }
        else
        {
            Assert.False(await rightTabEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(coordinator.IsSuppressingFeedback);
            AssertUiCallsSuppressed(host, "SelectAssetItemInList");

            rightTabGate.SetResult(true);
            await applyTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { rightTab }, invokedRightTabHandlers.ToArray());
        }

        Assert.False(coordinator.IsSuppressingFeedback);
        Assert.Same(asset, host.SelectedAsset);
    }

    [Fact]
    public async Task WorkspaceTabCoordinator_WhenAwaitFaultsOrIsCanceledOrSuperseded_ResetsUiSyncSuppression()
    {
        using var temp = new TempTestDir("isolation-uisync-recovery-");
        using var root = CreateIsolatedCompositionRoot(temp);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-uisync-recovery",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var assetA = CreateTestAssetItem("AssetA", 2001, ClassIDType.TextAsset, "a.assets");
        var assetB = CreateTestAssetItem("AssetB", 2002, ClassIDType.TextAsset, "b.assets");
        var host = new UiSyncObservingWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
        host.SuppressionProbe = () => coordinator.IsSuppressingFeedback;
        coordinator.Initialize();

        var ctxA = new WorkspaceTabContext
        {
            TabId = "tab-a",
            Title = "AssetA",
            ContentKind = WorkspaceTabContentKind.Asset,
            AssetUniqueId = "a#2001",
            PathId = 2001,
            AssetType = "TextAsset",
            AssetTypeId = (int)ClassIDType.TextAsset,
            SerializedFileName = "a.assets",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "filter_a"
        };
        var ctxB = new WorkspaceTabContext
        {
            TabId = "tab-b",
            Title = "AssetB",
            ContentKind = WorkspaceTabContentKind.Asset,
            AssetUniqueId = "b#2002",
            PathId = 2002,
            AssetType = "TextAsset",
            AssetTypeId = (int)ClassIDType.TextAsset,
            SerializedFileName = "b.assets",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "filter_b"
        };

        mainVm.WorkspaceTabs.RestoreFromContexts(new[] { ctxA, ctxB }, ctxA.TabId, persist: false, raiseActivatedEvent: false);
        var tabA = mainVm.WorkspaceTabs.FindTabById(ctxA.TabId)!;
        var tabB = mainVm.WorkspaceTabs.FindTabById(ctxB.TabId)!;

        // Async throw during FilterAssetListAsync.
        var filterThrowGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var filterThrowEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnFilterAssetListAsync = async _ =>
        {
            filterThrowEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await filterThrowGate.Task.ConfigureAwait(false);
        };
        var filterThrowTask = InvokeApplyWorkspaceTabContextAsync(coordinator, tabA);
        Assert.False(await filterThrowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        filterThrowGate.SetException(new InvalidOperationException("filter boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => filterThrowTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);

        // Synchronous throw inside RunWithUiSyncSuppressed.
        host.OnSetSelectedLeftTabIndex = _ => throw new InvalidOperationException("sync ui boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeApplyWorkspaceTabContextAsync(coordinator, tabA).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        host.OnSetSelectedLeftTabIndex = null;

        // Async throw during LocateAssetItemInAssetListAsync.
        host.OnFilterAssetListAsync = _ => Task.CompletedTask;
        host.OnLocateAssetItemInAssetListAsync = _ => Task.FromException<AssetItem?>(new InvalidOperationException("locate boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeApplyWorkspaceTabContextAsync(coordinator, tabA).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);

        // Explicit cancellation while suspended at FilterAssetListAsync.
        host.SearchBoxText = string.Empty;
        mainVm.AssetList.SearchText = string.Empty;
        var cancelEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateCallsAfterCancel = 0;
        host.OnFilterAssetListAsync = async _ =>
        {
            cancelEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            await cancelGate.Task.ConfigureAwait(false);
        };
        host.OnLocateAssetItemInAssetListAsync = _ =>
        {
            Interlocked.Increment(ref locateCallsAfterCancel);
            return Task.FromResult<AssetItem?>(assetA);
        };
        var cancelTask = InvokeApplyWorkspaceTabContextAsync(coordinator, tabA);
        Assert.False(await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);
        coordinator.CancelPendingActivation();
        cancelGate.SetResult(true);
        await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(coordinator.IsSuppressingFeedback);
        Assert.Equal(0, Volatile.Read(ref locateCallsAfterCancel));

        // Real ActivateTab supersede while tabA is suspended at FilterAssetListAsync.
        host.SyncEvents.Clear();
        host.SearchBoxText = string.Empty;
        mainVm.AssetList.SearchText = string.Empty;
        var supersedeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supersedeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnFilterAssetListAsync = async _ =>
        {
            if (string.Equals(mainVm.AssetList.SearchText, "filter_a", StringComparison.Ordinal))
            {
                supersedeEntered.TrySetResult(coordinator.IsSuppressingFeedback);
                await supersedeGate.Task.ConfigureAwait(false);
            }
        };
        host.OnLocateAssetItemInAssetListAsync = target =>
        {
            Interlocked.Increment(ref locateCallsAfterCancel);
            return Task.FromResult<AssetItem?>(target.PathId == assetB.PathID ? assetB : assetA);
        };

        var tabATask = InvokeApplyWorkspaceTabContextAsync(coordinator, tabA);
        Assert.False(await supersedeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsSuppressingFeedback);

        Assert.True(mainVm.WorkspaceTabs.ActivateTab(tabB.TabId));
        Assert.Same(assetB, host.SelectedAsset);
        AssertUiCallsSuppressed(host, "SelectAssetItemInList", "QueuePreviewAsset");
        Assert.False(coordinator.IsSuppressingFeedback);

        supersedeGate.SetResult(true);
        await tabATask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(coordinator.IsSuppressingFeedback);
        Assert.Same(assetB, host.SelectedAsset);
        Assert.Equal(1, Volatile.Read(ref locateCallsAfterCancel));
    }

    [Theory]
    [InlineData("filter", "asset")]
    [InlineData("filter", "scene3d")]
    [InlineData("filter", "hierarchy")]
    [InlineData("locate", "asset")]
    [InlineData("locate", "scene3d")]
    [InlineData("locate", "hierarchy")]
    public async Task WorkspaceTabCoordinator_UserSelectionDuringAwait_CancelsPendingActivation(string awaitPoint, string userSelectionKind)
    {
        using var temp = new TempTestDir("isolation-uisync-user-cancel-");
        var deferredUi = new DeferredTestUiDispatcher();
        using var root = CreateIsolatedCompositionRoot(temp, deferredUi);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-uisync-user-cancel",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = temp.CreateSubDir("idx"),
            IsLazyMode = false
        });
        using var workspace = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(workspace, session);

        var staleAsset = CreateTestAssetItem("StaleAsset", 3001, ClassIDType.TextAsset, "stale.assets");
        var userAsset = CreateTestAssetItem("UserAsset", 5001, ClassIDType.Texture2D, "user.assets");
        var userSceneState = new WorkspaceTabScene3DState
        {
            SceneTitle = "UserScene",
            SceneSerializedFileName = "user_scene.assets",
            EntireScene = true
        };
        var userNode = new GameObjectNode
        {
            Name = "UserNode",
            CachedGameObjectPathId = 5002,
            CachedSerializedFileName = "user_hier.assets"
        };

        var host = new UiSyncObservingWorkspaceTabHostFake(mainVm, session, workspace);
        using var coordinator = new WorkspaceTabCoordinator(host, () => workspace, deferredUi);
        host.SuppressionProbe = () => coordinator.IsSuppressingFeedback;
        coordinator.Initialize();

        var filterEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var filterGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateGate = new TaskCompletionSource<AssetItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locateCalls = 0;

        host.OnFilterAssetListAsync = async token =>
        {
            filterEntered.TrySetResult(token);
            if (string.Equals(awaitPoint, "filter", StringComparison.Ordinal))
            {
                await filterGate.Task.ConfigureAwait(false);
            }
        };
        host.OnLocateAssetItemInAssetListAsync = async _ =>
        {
            Interlocked.Increment(ref locateCalls);
            locateEntered.TrySetResult(coordinator.IsSuppressingFeedback);
            return await locateGate.Task.ConfigureAwait(false);
        };

        var staleContext = new WorkspaceTabContext
        {
            TabId = "tab-stale",
            Title = "StaleAsset",
            ContentKind = WorkspaceTabContentKind.Asset,
            AssetUniqueId = "stale#3001",
            PathId = 3001,
            AssetType = "TextAsset",
            AssetTypeId = (int)ClassIDType.TextAsset,
            SerializedFileName = "stale.assets",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "stale_filter",
            ExtendedState = new WorkspaceTabExtendedState
            {
                Scroll = new WorkspaceTabScrollState { AssetListY = 123.0 },
                OrbitCamera = new WorkspaceTabOrbitCameraState { HasOrbit = true, Yaw = 0.75f, Pitch = 0.25f, Distance = 4f }
            }
        };
        mainVm.WorkspaceTabs.RestoreFromContexts(new[] { staleContext }, staleContext.TabId, persist: false, raiseActivatedEvent: false);
        var staleTab = mainVm.WorkspaceTabs.ActiveTab!;
        deferredUi.DrainAll();

        var applyTask = InvokeApplyWorkspaceTabContextAsync(coordinator, staleTab);

        var activationCt = await filterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(coordinator.IsSuppressingFeedback);

        if (string.Equals(awaitPoint, "filter", StringComparison.Ordinal))
        {
            Assert.Equal(0, deferredUi.PendingCount);
        }
        else
        {
            Assert.False(await locateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(coordinator.IsSuppressingFeedback);
            Assert.Equal(1, deferredUi.PendingCount);
        }

        Assert.NotNull(coordinator.PendingPostLoadRestore);
        var eventCountBeforeSelection = host.SyncEvents.Count;

        switch (userSelectionKind)
        {
            case "asset":
                host.SelectedAsset = userAsset;
                host.SelectedSceneNode = null;
                coordinator.OnAssetSelected(userAsset);
                break;
            case "scene3d":
                host.SelectedAsset = null;
                host.SelectedSceneNode = userNode;
                coordinator.OnScene3DOpened(userSceneState, "UserScene");
                break;
            case "hierarchy":
                host.SelectedAsset = null;
                host.SelectedSceneNode = userNode;
                coordinator.OnSceneHierarchyNodeSelected(userNode);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(userSelectionKind), userSelectionKind, null);
        }

        Assert.True(activationCt.IsCancellationRequested);
        Assert.Null(coordinator.PendingPostLoadRestore);
        var pendingAfterSelection = deferredUi.PendingCount;

        if (string.Equals(awaitPoint, "filter", StringComparison.Ordinal))
        {
            filterGate.SetResult(true);
        }
        else
        {
            locateGate.SetResult(staleAsset);
        }

        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(pendingAfterSelection, deferredUi.PendingCount);
        if (string.Equals(awaitPoint, "filter", StringComparison.Ordinal))
        {
            Assert.Equal(0, deferredUi.PendingCount);
            Assert.Equal(0, Volatile.Read(ref locateCalls));
        }
        else
        {
            Assert.Equal(1, Volatile.Read(ref locateCalls));
        }

        deferredUi.DrainAll();

        var postSelectionCalls = host.SyncEvents.Skip(eventCountBeforeSelection).Select(e => e.Call).ToList();
        Assert.Empty(postSelectionCalls);
        Assert.False(coordinator.IsSuppressingFeedback);
        Assert.Null(coordinator.PendingPostLoadRestore);

        var activeTab = mainVm.WorkspaceTabs.ActiveTab!;
        switch (userSelectionKind)
        {
            case "asset":
                Assert.Same(userAsset, host.SelectedAsset);
                Assert.Equal(WorkspaceTabContentKind.Asset, activeTab.ContentKind);
                Assert.Equal(userAsset.PathID, activeTab.PathId);
                Assert.Equal("UserAsset", activeTab.Title);
                break;
            case "scene3d":
                Assert.Null(host.SelectedAsset);
                Assert.Same(userNode, host.SelectedSceneNode);
                Assert.Equal(WorkspaceTabContentKind.Scene3D, activeTab.ContentKind);
                Assert.Equal("UserScene", activeTab.Scene3DState?.SceneTitle);
                break;
            case "hierarchy":
                Assert.Null(host.SelectedAsset);
                Assert.Same(userNode, host.SelectedSceneNode);
                Assert.Equal(WorkspaceTabContentKind.SceneHierarchyNode, activeTab.ContentKind);
                Assert.Equal("UserNode", activeTab.HierarchyNodeName);
                Assert.Equal(5002, activeTab.HierarchyNodePathId);
                break;
        }
    }

    private static Task InvokeApplyWorkspaceTabContextAsync(WorkspaceTabCoordinator coordinator, WorkspaceTabItemViewModel tab)
    {
        coordinator.SynchronizeWorkspaceTabScopes();
        var nextVersion = coordinator.NextActivationVersion();
        return coordinator.ApplyWorkspaceTabContextAsync(tab, nextVersion);
    }

    private static void AssertUiCallsSuppressed(UiSyncObservingWorkspaceTabHostFake host, params string[] callNames)
    {
        foreach (var callName in callNames)
        {
            var matching = host.SyncEvents.Where(e => string.Equals(e.Call, callName, StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(matching);
            Assert.All(matching, e => Assert.True(e.IsSuppressing, $"Expected IsSuppressingFeedback to be true during {callName}."));
        }
    }

    private sealed class UiSyncObservingWorkspaceTabHostFake : IWorkspaceTabHost
    {
        private readonly ProjectSessionScope _session;
        private readonly WorkspaceScope _workspace;

        public UiSyncObservingWorkspaceTabHostFake(MainWindowViewModel viewModel, ProjectSessionScope session, WorkspaceScope workspace)
        {
            ViewModel = viewModel;
            _session = session;
            _workspace = workspace;
        }

        public Func<bool> SuppressionProbe { get; set; } = static () => false;
        public List<(string Call, bool IsSuppressing)> SyncEvents { get; } = new();
        public Action<int>? OnSetSelectedLeftTabIndex { get; set; }
        public Func<CancellationToken, Task>? OnFilterAssetListAsync { get; set; }
        public Func<GameObjectNode, Task>? OnExpandLazySceneNodeAsync { get; set; }
        public Func<AssetReferenceItem, Task<AssetItem?>>? OnLocateAssetItemInAssetListAsync { get; set; }
        public Func<Task>? OnUpdateDumpAsync { get; set; }
        public Func<Task>? OnUpdateReferencesAsync { get; set; }
        public Func<Task>? OnUpdateScriptAsync { get; set; }
        public Func<GameObjectNode?, bool, WorkspaceTabScene3DState?, Task>? OnPreviewScene3DAsync { get; set; }

        public bool IsClosingOrClosed { get; set; }
        public bool IsReturningToProjectManager { get; set; }
        public bool IsNavigatingHistory { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager => _session.AssetsManager;
        public SQLiteProjectIndexCache SqliteCache => _session.SqliteIndexCache;
        public ProjectScanResult? CurrentScanResult => null;
        public long LazyIndexingSessionId => 1;
        public IReadOnlyList<AssetItem> EagerExportableAssets => ViewModel.AssetList.EagerExportableAssets;
        public List<GameObjectNode> SceneRoots { get; } = new();
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes => SceneRoots;
        public bool HasExplicitAssetContextItem => false;

        public int SelectedLeftTabIndex { get; set; } = 1;
        public int SelectedRightTabIndex { get; set; }
        public string SearchBoxText { get; set; } = string.Empty;
        public AssetItem? SelectedAsset { get; set; }
        public GameObjectNode? SelectedSceneNode { get; set; }

        private void Record(string callName) => SyncEvents.Add((callName, SuppressionProbe()));

        public string GetCurrentProductivityProjectKey() => _session.ProjectKey;
        public string? GetCurrentCacheFolderPath() => _session.ProjectRootPath;
        public int? GetSelectedLeftTabIndex() => SelectedLeftTabIndex;
        public int? GetSelectedRightTabIndex() => SelectedRightTabIndex;

        public void SetSelectedLeftTabIndex(int index)
        {
            Record(nameof(SetSelectedLeftTabIndex));
            OnSetSelectedLeftTabIndex?.Invoke(index);
            SelectedLeftTabIndex = index;
        }

        public void SetSelectedRightTabIndex(int index)
        {
            Record(nameof(SetSelectedRightTabIndex));
            SelectedRightTabIndex = index;
        }

        public string GetCurrentSearchBoxText() => SearchBoxText;

        public void SetSearchBoxText(string text, bool cancelDebounce)
        {
            Record(nameof(SetSearchBoxText));
            SearchBoxText = text;
        }

        public AssetItem? GetSelectedAssetItem() => SelectedAsset;
        public AssetItem? GetNewTabTargetAssetItem() => SelectedAsset;
        public GameObjectNode? GetSelectedSceneTreeNode() => SelectedSceneNode;
        public ContainerTreeNode? GetSelectedContainerTreeNode() => null;
        public AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node) => null;

        public void SelectAssetItemInList(AssetItem? item, bool scrollIntoView)
        {
            Record(nameof(SelectAssetItemInList));
            SelectedAsset = item;
        }

        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView)
        {
            Record(nameof(SelectSceneTreeNode));
            SelectedSceneNode = node;
        }

        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes)
        {
            Record(nameof(ApplyTypeFilterSelection));
            ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
        }

        public WorkspaceTabScrollOffsets CaptureScrollOffsets() => default;
        public void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets) => Record(nameof(RestoreScrollOffsets));
        public void RestoreExtendedScrollOffsets(WorkspaceTabExtendedScrollOffsets offsets) => Record(nameof(RestoreExtendedScrollOffsets));
        public WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata() => default;
        public void ResetFormCore() { }
        public void CancelPendingPreview() { }
        public void CancelPendingScene3DPreview() { }
        public void SuspendPreviewForHiddenTab() { }
        public void ResumeGlPreviewAfterHiddenTab() { }
        public void ClearScene3DAndLive2DPreviewState() => Record(nameof(ClearScene3DAndLive2DPreviewState));
        public void ClearPreview(string? message = null) => Record(nameof(ClearPreview));
        public void QueuePreviewAsset(AssetItem item, bool immediate) => Record(nameof(QueuePreviewAsset));
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab) => Record(nameof(InspectSceneHierarchyNode));
        public void RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) => OnExpandLazySceneNodeAsync?.Invoke(sceneRootNode) ?? Task.CompletedTask;
        public Task FilterAssetListAsync(CancellationToken token) => OnFilterAssetListAsync?.Invoke(token) ?? Task.CompletedTask;
        public Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target) => OnLocateAssetItemInAssetListAsync?.Invoke(target) ?? Task.FromResult<AssetItem?>(null);
        public Task UpdateDumpForSelectedAssetAsync() => OnUpdateDumpAsync?.Invoke() ?? Task.CompletedTask;
        public Task UpdateReferencesForActiveSelectionAsync() => OnUpdateReferencesAsync?.Invoke() ?? Task.CompletedTask;
        public Task UpdateScriptForActiveSelectionAsync() => OnUpdateScriptAsync?.Invoke() ?? Task.CompletedTask;
        public Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene, WorkspaceTabScene3DState? restoreSceneState, bool skipWorkspaceTabUpdate)
            => OnPreviewScene3DAsync?.Invoke(selectedNode, entireScene, restoreSceneState) ?? Task.CompletedTask;
        public Task NavigateBackFallbackAsync() => Task.CompletedTask;
        public Task NavigateForwardFallbackAsync() => Task.CompletedTask;
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;
        public bool TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose) { pose = default; return false; }
        public bool TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose) => false;
        public void SyncScene3DSettingsFromViewModel() { }
        public void ReportStatus(string message) { }
        public bool TryRestoreAssetCameraState(WorkspaceTabAssetCameraCapture camera)
        {
            Record(nameof(TryRestoreAssetCameraState));
            return true;
        }
        public ExecutionContextToken CaptureCurrentExecutionToken()
        {
            var activeTab = _workspace.ActiveTabScope;
            return _session.CreateExecutionToken(
                tabId: activeTab?.TabId ?? ViewModel.WorkspaceTabs.ActiveTabId,
                tabGeneration: activeTab?.TabGeneration ?? 0L);
        }
    }

    private sealed class MinimalModdingWorkflowHostFake : IModdingWorkflowHost
    {
        public MinimalModdingWorkflowHostFake(AssetsManager assetsManager, string? projectFolderPath, ModBatchQueueService sessionBatchQueue)
        {
            AssetsManager = assetsManager;
            ProjectFolderPath = projectFolderPath;
            SessionBatchQueue = sessionBatchQueue;
        }

        public AssetsManager AssetsManager { get; }
        public IDialogService Dialogs { get; } = HeadlessDialogService.Instance;
        public bool IsUiVisible => false;
        public bool IsShuttingDown => false;
        public string? ProjectFolderPath { get; }
        public string? CacheFolderPath => ProjectFolderPath;
        public ModBatchQueueService? SessionBatchQueue { get; }

        public void UpdateStatus(string text) { }
        public Task<string?> PickExportFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<MessageBoxResult> ShowMessageBoxAsync(MessageBoxViewModel viewModel) => Task.FromResult(MessageBoxResult.None);
        public Task<bool> ShowConfirmationAsync(string message, string title, string confirmLabel, string cancelLabel) => Task.FromResult(false);
        public Task OpenModdingHubAsync(int initialTabIndex) => Task.CompletedTask;
        public string? FindMatchingAddressablesCatalog(string sourcePath) => null;
    }
}
