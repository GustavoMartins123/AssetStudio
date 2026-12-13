#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SceneExportLazyCacheParityTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void GatherAvailableSceneExportCandidates_SqliteCachedUnhydratedSceneRoot_DoesNotShadowLazyCandidateOrProduceZeroRoots()
    {
        var tempRoot = CreateTempDirectory("cached_scene_candidates");
        try
        {
            var projectDir = Path.Combine(tempRoot, "Project");
            var cacheDir = Path.Combine(tempRoot, "Cache");
            Directory.CreateDirectory(projectDir);

            var fixtureSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var bundlePath = Path.Combine(projectDir, "fixture_scene.bundle");
            File.Copy(fixtureSource, bundlePath);

            // 1. Discover real root GameObjects and persist them into SQLite scene hierarchy cache.
            string sceneSfName;
            int expectedRootCount;
            List<GameObjectNode> coldNodes;
            using (var seedManager = new AssetsManager { LazyLoading = true })
            {
                seedManager.LoadFiles(bundlePath);
                var sf = Assert.Single(seedManager.assetsFileList);
                sceneSfName = sf.fileName;
                SceneGlbExportService.MaterializeSceneObjectsForFile(
                    seedManager,
                    sf,
                    SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes());

                var coldRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                Assert.NotEmpty(coldRoots);
                expectedRootCount = coldRoots.Count;

                coldNodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(
                    coldRoots,
                    companionAttachments: null,
                    out _,
                    out _);
            }

            var scan = ProjectScanner.ScanFolder(projectDir);
            using var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
            var signature = sqliteCache.GetFolderSignature(scan);

            var descriptor = new LazySceneDescriptor
            {
                Id = "test:fixture_scene",
                Name = "FixtureScene",
                ScenePath = "Assets/Scenes/FixtureScene.unity",
                BuildIndex = 0,
                SourceKind = "AssetBundle",
                SerializedFileName = sceneSfName,
                OriginalPath = bundlePath,
                GameObjectCount = 10,
                RendererCount = 2
            };

            Assert.True(sqliteCache.SaveIndexCache(
                projectDir,
                signature,
                scan,
                "6000.5.0f1",
                new[]
                {
                    CreateHandle(sceneSfName, bundlePath, 1, "FixtureRoot", ClassIDType.GameObject)
                },
                markIndexingCompleted: true));
            Assert.True(sqliteCache.SaveScenes(projectDir, signature, new[]
            {
                new IndexedSceneRecord
                {
                    Name = descriptor.Name,
                    ScenePath = descriptor.ScenePath,
                    BuildIndex = descriptor.BuildIndex,
                    EntrySerializedFileName = descriptor.SerializedFileName,
                    EntryOriginalPath = descriptor.OriginalPath,
                    SourceKind = descriptor.SourceKind
                }
            }));

            var cacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);
            Assert.True(sqliteCache.SaveCachedSceneHierarchy(
                projectDir,
                signature,
                cacheKey,
                sceneSfName,
                coldNodes,
                totalGameObjects: 10,
                rendererCount: 2,
                companionAttachmentCount: 0));

            Assert.True(sqliteCache.TryLoadCachedSceneHierarchy(projectDir, signature, cacheKey, out var cachedHierarchy));
            Assert.NotNull(cachedHierarchy);
            Assert.Equal(expectedRootCount, cachedHierarchy!.RootChildren.Count);
            Assert.All(cachedHierarchy.RootChildren, static child =>
            {
                Assert.Null(child.GameObject);
                Assert.True(child.IsFromPersistentCache);
            });

            // 2. Simulate Lazy Mode after user expanded the SQLite-cached scene root (added to sceneTreeNodes).
            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            using var vm = new MainWindowViewModel();
            var window = CreateHeadlessMainWindow(manager, vm, sqliteCache, scan);

            var cachedSceneRoot = new GameObjectNode
            {
                Name = descriptor.Name,
                IsLazySceneRoot = true,
                IsSceneLoaded = true,
                LazyScene = descriptor
            };
            cachedSceneRoot.ReplaceChildren(cachedHierarchy.RootChildren);
            GetSceneTreeNodes(window).Add(cachedSceneRoot);

            Assert.True(MainWindow.SceneRootHasUnhydratedCachedNodes(cachedSceneRoot));

            // 3. GatherAvailableSceneExportCandidates must NOT register a broken loaded:0:<Name> binding
            //    with LoadedSceneRootNode = cachedSceneRoot; it must preserve real lazy metadata with rootNode = null.
            var (candidates, bindings) = window.GatherAvailableSceneExportCandidates();
            var sceneCandidate = Assert.Single(candidates, c => string.Equals(c.Name, descriptor.Name, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(candidates, c => c.Id.StartsWith("loaded:", StringComparison.Ordinal));
            Assert.Equal(sceneSfName, sceneCandidate.SerializedFileName);
            Assert.Equal(bundlePath, sceneCandidate.OriginalPath);

            var binding = bindings[sceneCandidate.Id];
            Assert.Null(binding.LoadedSceneRootNode);

            // 4. PrepareSelectedScenesForExport loads 100% of the scene's roots (never 0!).
            var requiredTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
                includeAnimations: false,
                exportCamerasAndLights: true,
                resolveStaticScriptSpawns: false);

            var prepared = window.PrepareSelectedScenesForExport(
                new List<MainWindow.SceneCandidateBinding> { binding },
                descriptor.Name,
                new SceneExportOptions(),
                requiredTypes,
                projectDir,
                signature,
                projectDir,
                includeInactiveRoots: true,
                CancellationToken.None);

            Assert.Equal(expectedRootCount, prepared.RootGameObjects.Count);

            // 5. Defense-in-depth: even if a binding directly references an unhydrated cached LoadedSceneRootNode,
            //    PrepareSelectedScenesForExport falls through to EnsureSceneCandidateSerializedFilesLoaded.
            var directCachedBinding = new MainWindow.SceneCandidateBinding
            {
                Candidate = sceneCandidate,
                LoadedSceneRootNode = cachedSceneRoot
            };
            var preparedFromDirect = window.PrepareSelectedScenesForExport(
                new List<MainWindow.SceneCandidateBinding> { directCachedBinding },
                descriptor.Name,
                new SceneExportOptions(),
                requiredTypes,
                projectDir,
                signature,
                projectDir,
                includeInactiveRoots: true,
                CancellationToken.None);

            Assert.Equal(expectedRootCount, preparedFromDirect.RootGameObjects.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void HydrateSceneNodeForExport_CachedMultiRootScene_HydratesAllRootsAndSupportsCheckedMergeExport()
    {
        var tempRoot = CreateTempDirectory("cached_multi_root_hydrate");
        try
        {
            var projectDir = Path.Combine(tempRoot, "Project");
            var cacheDir = Path.Combine(tempRoot, "Cache");
            Directory.CreateDirectory(projectDir);

            // Build a real serialized file on disk containing 3 distinct root GameObjects (Environment, Character, Items)
            // plus a nested child and a disabled renderer to verify hydration + filtering parity.
            var levelPath = Path.Combine(projectDir, "level1");
            File.WriteAllBytes(levelPath, BuildMultiRootSceneSerializedFile("2022.3.40f1"));

            var descriptor = new LazySceneDescriptor
            {
                Id = "test:multi_root",
                Name = "MultiRootScene",
                ScenePath = "Assets/Scenes/MultiRootScene.unity",
                BuildIndex = 1,
                SourceKind = "BuildSettings",
                SerializedFileName = "level1",
                OriginalPath = levelPath,
                GameObjectCount = 5,
                RendererCount = 2
            };

            // Persist the 3-root tree into SQLite cache, then load it back completely unhydrated.
            List<GameObjectNode> coldNodes;
            using (var seedManager = new AssetsManager { LazyLoading = true })
            {
                seedManager.LoadFiles(levelPath);
                var sf = Assert.Single(seedManager.assetsFileList);
                SceneGlbExportService.MaterializeSceneObjectsForFile(
                    seedManager,
                    sf,
                    SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes());

                var coldRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                Assert.Equal(3, coldRoots.Count);
                coldNodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(
                    coldRoots,
                    companionAttachments: null,
                    out _,
                    out _);
            }

            var scan = ProjectScanner.ScanFolder(projectDir);
            using var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
            var signature = sqliteCache.GetFolderSignature(scan);
            Assert.True(sqliteCache.SaveIndexCache(
                projectDir,
                signature,
                scan,
                "2022.3.40f1",
                new[]
                {
                    CreateHandle("level1", levelPath, 100, "Environment", ClassIDType.GameObject)
                },
                markIndexingCompleted: true));

            var cacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);
            Assert.True(sqliteCache.SaveCachedSceneHierarchy(
                projectDir,
                signature,
                cacheKey,
                "level1",
                coldNodes,
                totalGameObjects: 5,
                rendererCount: 2,
                companionAttachmentCount: 0));

            Assert.True(sqliteCache.TryLoadCachedSceneHierarchy(projectDir, signature, cacheKey, out var cached));
            Assert.NotNull(cached);
            Assert.Equal(3, cached!.RootChildren.Count);

            // Simulate partially-hydrated scene root: user clicked ONLY 'Environment' in Inspector,
            // leaving 'Character' and 'Items' unhydrated (IsFromPersistentCache == true).
            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            using var vm = new MainWindowViewModel();
            var window = CreateHeadlessMainWindow(manager, vm, sqliteCache, scan);

            var sceneRoot = new GameObjectNode
            {
                Name = descriptor.Name,
                IsLazySceneRoot = true,
                IsSceneLoaded = true,
                LazyScene = descriptor
            };
            sceneRoot.ReplaceChildren(cached.RootChildren);
            GetSceneTreeNodes(window).Add(sceneRoot);

            var envNode = Assert.Single(sceneRoot.Children, static c => c.Name == "Environment");
            var hydratedEnv = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(manager, envNode);
            Assert.NotNull(hydratedEnv);
            Assert.NotNull(envNode.GameObject);
            Assert.True(MainWindow.SceneRootHasUnhydratedCachedNodes(sceneRoot));
            Assert.True(MainWindow.NodeSubtreeHasUnhydratedCachedNodes(envNode));

            // 1. Selecting scene root must hydrate and return ALL 3 root GameObjects (never dropping siblings!).
            var allRoots = window.HydrateSceneNodeForExport(sceneRoot);
            Assert.Equal(3, allRoots.Count);
            Assert.Contains(allRoots, static go => go.m_Name == "Environment");
            Assert.Contains(allRoots, static go => go.m_Name == "Character");
            Assert.Contains(allRoots, static go => go.m_Name == "Items");

            // 2. GatherAvailableSceneExportCandidates on a fresh partially-hydrated cached root must also NOT
            //    shadow with a partial loaded binding.
            Assert.True(sqliteCache.TryLoadCachedSceneHierarchy(projectDir, signature, cacheKey, out var freshCached));
            var freshRoot = new GameObjectNode
            {
                Name = descriptor.Name,
                IsLazySceneRoot = true,
                IsSceneLoaded = true,
                LazyScene = descriptor
            };
            freshRoot.ReplaceChildren(freshCached!.RootChildren);

            using var manager2 = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            using var vm2 = new MainWindowViewModel();
            var window2 = CreateHeadlessMainWindow(manager2, vm2, sqliteCache, scan);
            GetSceneTreeNodes(window2).Add(freshRoot);

            // Check SQLite-cached nodes directly -> GetSelectedParentNodes + HydrateSelectedGameObjectNodesForExport
            // must collect and hydrate them instead of silently returning 0 GameObjects.
            var characterNode = Assert.Single(freshRoot.Children, static c => c.Name == "Character");
            var itemsNode = Assert.Single(freshRoot.Children, static c => c.Name == "Items");
            characterNode.IsChecked = true;
            itemsNode.IsChecked = true;
            Assert.Null(characterNode.GameObject);
            Assert.Null(itemsNode.GameObject);

            var checkedNodes = window2.GetSelectedParentNodes();
            Assert.Equal(2, checkedNodes.Count);

            var hydratedSelection = window2.HydrateSelectedGameObjectNodesForExport(checkedNodes);
            Assert.Equal(2, hydratedSelection.Count);
            Assert.Contains(hydratedSelection, static go => go.m_Name == "Character");
            Assert.Contains(hydratedSelection, static go => go.m_Name == "Items");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SceneGlbExporter_ResolveAndLoadSceneDependencies_ResolvesBuiltInDefaultResourcesWhenOnDisk_AndNonFatalWhenAbsent()
    {
        var tempRoot = CreateTempDirectory("builtin_resources_closure");
        try
        {
            var dataDir = Path.Combine(tempRoot, "SampleApp_Data");
            var resourcesDir = Path.Combine(dataDir, "Resources");
            Directory.CreateDirectory(resourcesDir);

            var levelPath = Path.Combine(dataDir, "level1");
            var builtInDefaultPath = Path.Combine(resourcesDir, "unity default resources");

            // level1 references unity default resources, unity_builtin_extra (absent), and a .resS streaming sidecar.
            File.WriteAllBytes(
                levelPath,
                BuildSerializedFileWithExternals(
                    "2022.3.40f1",
                    "library/unity default resources",
                    "Resources/unity_builtin_extra",
                    "level1.resS"));

            // Put a real SerializedFile at *_Data/Resources/unity default resources.
            var textPayload = BuildTextAssetBinary("QuadBuiltIn", "quad");
            File.WriteAllBytes(
                builtInDefaultPath,
                FormatsAndCliTests.BuildSerializedFileWithObjects(
                    "2022.3.40f1",
                    new[] { (10210L, (int)ClassIDType.TextAsset, textPayload, false) }));

            // Case A: unity default resources IS present on disk -> MUST be resolved and loaded!
            using (var manager = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false, ProjectRoot = tempRoot })
            {
                manager.LoadFiles(levelPath);
                var levelSf = Assert.Single(manager.assetsFileList);

                var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
                    manager,
                    new[] { levelSf },
                    projectRoot: tempRoot);

                Assert.Contains("unity default resources", closure.ResolvedDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.Contains(closure.AllLoadedFiles, static sf => string.Equals(sf.fileName, "unity default resources", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(closure.DependencyFiles, static sf => string.Equals(sf.fileName, "unity default resources", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain("unity_builtin_extra", closure.MissingDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain("level1.resS", closure.MissingDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.Empty(closure.MissingDependencies);
            }

            // Case B: unity default resources is ABSENT on disk -> non-fatal, NOT reported as missing error.
            File.Delete(builtInDefaultPath);
            using (var manager = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false, ProjectRoot = tempRoot })
            {
                manager.LoadFiles(levelPath);
                var levelSf = Assert.Single(manager.assetsFileList);

                var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
                    manager,
                    new[] { levelSf },
                    projectRoot: tempRoot);

                Assert.DoesNotContain("unity default resources", closure.ResolvedDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain("unity default resources", closure.MissingDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain("unity_builtin_extra", closure.MissingDependencies, StringComparer.OrdinalIgnoreCase);
                Assert.Empty(closure.MissingDependencies);
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ObjectExportService_SceneGlbExport_WiresProjectRootAndResolvesExternalDependenciesAndLazyAssets()
    {
        var tempRoot = CreateTempDirectory("object_export_project_root");
        try
        {
            var projectDir = Path.Combine(tempRoot, "Project");
            var dataDir = Path.Combine(projectDir, "App_Data");
            var looseDir = Path.Combine(tempRoot, "LooseInput");
            var outputDir = Path.Combine(tempRoot, "Output");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(looseDir);

            // Place sharedassets0.assets ONLY under projectDir/App_Data/ (reachable via manager.ProjectRoot!).
            var sharedPath = Path.Combine(dataDir, "sharedassets0.assets");
            var texBytes = FormatsAndCliTests.BuildTexture2DBinary(
                "ExternalAlbedo",
                2,
                2,
                TextureFormat.RGBA32,
                new byte[]
                {
                    255, 0, 0, 255, 0, 255, 0, 255,
                    0, 0, 255, 255, 255, 255, 0, 255
                });
            File.WriteAllBytes(
                sharedPath,
                FormatsAndCliTests.BuildSerializedFileWithObjects(
                    "2022.3.40f1",
                    new[] { (777L, (int)ClassIDType.Texture2D, texBytes, false) }));

            // Place level0 in a DIFFERENT directory so it can ONLY discover sharedassets0.assets through manager.ProjectRoot!
            var levelPath = Path.Combine(looseDir, "level0");
            File.WriteAllBytes(
                levelPath,
                BuildSingleRootSceneWithExternal("2022.3.40f1", "sharedassets0.assets"));

            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadExternalDependencies = false,
                ProjectRoot = projectDir
            };
            manager.LoadFiles(levelPath);
            var levelSf = Assert.Single(manager.assetsFileList);

            // Verify sharedassets0.assets is NOT loaded prior to ObjectExportService.Export.
            Assert.DoesNotContain(manager.assetsFileList, static f => string.Equals(f.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));

            ObjectExportService.Export(
                manager,
                new ExportObjectReference(levelSf, 100L),
                "scene-glb",
                outputDir,
                new ObjectExportOptions());

            var glbPath = Path.Combine(outputDir, "scene.glb");
            var manifestPath = Path.Combine(outputDir, "scene.manifest.json");
            Assert.True(File.Exists(glbPath));
            Assert.True(File.Exists(manifestPath));

            // sharedassets0.assets MUST have been resolved via manager.ProjectRoot and loaded!
            Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));
            using var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var resolvedDeps = manifestDoc.RootElement
                .GetProperty("resolvedDependencies")
                .EnumerateArray()
                .Select(static e => e.GetString())
                .ToList();
            Assert.Contains("sharedassets0.assets", resolvedDeps, StringComparer.OrdinalIgnoreCase);

            using var glbDoc = ParseGlbJson(glbPath);
            var nodeNames = glbDoc.RootElement
                .GetProperty("nodes")
                .EnumerateArray()
                .Select(static n => n.TryGetProperty("name", out var nm) ? nm.GetString() : null)
                .ToList();
            Assert.Contains("SceneRoot", nodeNames);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void FullSceneExport_OnUnityFixture_MatchesScene3DActiveMeshInstanceCountOneToOne()
    {
        var tempRoot = CreateTempDirectory("fixture_scene3d_parity");
        try
        {
            var projectDir = Path.Combine(tempRoot, "Project");
            var cacheDir = Path.Combine(tempRoot, "Cache");
            Directory.CreateDirectory(projectDir);

            var fixtureSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var bundlePath = Path.Combine(projectDir, "fixture_scene.bundle");
            File.Copy(fixtureSource, bundlePath);

            // 1. Cold-load the real Unity fixture and compute Scene 3D's exact visible mesh draw count.
            int scene3DVisibleMeshDraws;
            int scene3DVisibleMeshGameObjects;
            int coldExportMeshInstances;
            int coldExportPrimitiveDraws;
            string sceneSfName;
            List<GameObjectNode> coldNodes;

            using (var coldManager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir })
            {
                coldManager.LoadFiles(bundlePath);
                var sf = Assert.Single(coldManager.assetsFileList);
                sceneSfName = sf.fileName;

                var requiredTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
                    includeAnimations: false,
                    exportCamerasAndLights: true,
                    resolveStaticScriptSpawns: false);
                requiredTypes.Add(ClassIDType.Texture2D);

                SceneGlbExportService.MaterializeSceneObjectsForFile(coldManager, sf, requiredTypes);
                var coldRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                Assert.NotEmpty(coldRoots);

                coldNodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(
                    coldRoots,
                    companionAttachments: null,
                    out _,
                    out _);

                var scene3DSnapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(
                    coldRoots,
                    sceneTitle: "FixtureScene");

                var visibleItems = scene3DSnapshot.Items
                    .Where(static item => !item.IsCollider && item.IsActive && !item.IsShadowsOnly)
                    .ToList();
                scene3DVisibleMeshDraws = visibleItems.Count;
                scene3DVisibleMeshGameObjects = visibleItems.Select(static i => i.GameObjectPathId).Distinct().Count();
                Assert.True(scene3DVisibleMeshDraws > 0, "Expected at least one visible mesh in the Unity fixture.");

                var coldGlbPath = Path.Combine(tempRoot, "cold.glb");
                var coldResult = new SceneGlbExportService().ExportScene(
                    coldRoots,
                    new SceneGlbExportOptions
                    {
                        OutputPath = coldGlbPath,
                        SceneName = "FixtureScene",
                        IncludeInactive = false,
                        SkipDisabledRenderers = true,
                        LodMode = SceneLodExportMode.Lod0Only,
                        HideAuxiliaryAndShadowOnlyRenderers = true,
                        WriteManifest = true
                    });

                Assert.True(coldResult.Success, coldResult.ErrorMessage);
                coldExportMeshInstances = coldResult.Stats.TotalMeshInstances;
                coldExportPrimitiveDraws = CountVisibleGlbPrimitives(coldGlbPath);
            }

            // Exact 1-to-1 parity between Scene 3D visible draws and cold GLB export!
            Assert.Equal(scene3DVisibleMeshGameObjects, coldExportMeshInstances);
            Assert.Equal(scene3DVisibleMeshDraws, coldExportPrimitiveDraws);

            // 2. Now run the SQLite-cached Scene Hierarchy path (completely cold AssetsManager + SQLite cached tree)
            //    and assert the EXACT SAME 1-to-1 active mesh instance & primitive count!
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
            var signature = sqliteCache.GetFolderSignature(scan);

            var descriptor = new LazySceneDescriptor
            {
                Id = "test:fixture_parity",
                Name = "FixtureScene",
                ScenePath = "Assets/Scenes/FixtureScene.unity",
                BuildIndex = 0,
                SourceKind = "AssetBundle",
                SerializedFileName = sceneSfName,
                OriginalPath = bundlePath
            };

            Assert.True(sqliteCache.SaveIndexCache(
                projectDir,
                signature,
                scan,
                "6000.5.0f1",
                new[]
                {
                    CreateHandle(sceneSfName, bundlePath, 1, "FixtureRoot", ClassIDType.GameObject)
                },
                markIndexingCompleted: true));

            var cacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);
            Assert.True(sqliteCache.SaveCachedSceneHierarchy(
                projectDir,
                signature,
                cacheKey,
                sceneSfName,
                coldNodes,
                totalGameObjects: 10,
                rendererCount: scene3DVisibleMeshGameObjects,
                companionAttachmentCount: 0));
            Assert.True(sqliteCache.TryLoadCachedSceneHierarchy(projectDir, signature, cacheKey, out var cached));

            using var cachedManager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            using var vm = new MainWindowViewModel();
            var window = CreateHeadlessMainWindow(cachedManager, vm, sqliteCache, scan);

            var cachedRootNode = new GameObjectNode
            {
                Name = descriptor.Name,
                IsLazySceneRoot = true,
                IsSceneLoaded = true,
                LazyScene = descriptor
            };
            cachedRootNode.ReplaceChildren(cached!.RootChildren);
            GetSceneTreeNodes(window).Add(cachedRootNode);

            // Hydrate via the exact Scene Hierarchy subtree/root export path and materialize dependencies.
            var hydratedRoots = window.HydrateSceneNodeForExport(cachedRootNode);
            Assert.NotEmpty(hydratedRoots);

            var exportTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
                includeAnimations: false,
                exportCamerasAndLights: true,
                resolveStaticScriptSpawns: false);
            var closure = window.PrepareDependenciesAndMaterializeForGameObjects(
                hydratedRoots,
                exportTypes,
                CancellationToken.None);
            Assert.NotNull(closure);

            var cachedGlbPath = Path.Combine(tempRoot, "cached.glb");
            var cachedResult = new SceneGlbExportService().ExportScene(
                hydratedRoots,
                new SceneGlbExportOptions
                {
                    OutputPath = cachedGlbPath,
                    SceneName = "FixtureScene",
                    IncludeInactive = false,
                    SkipDisabledRenderers = true,
                    LodMode = SceneLodExportMode.Lod0Only,
                    HideAuxiliaryAndShadowOnlyRenderers = true,
                    WriteManifest = true
                });

            Assert.True(cachedResult.Success, cachedResult.ErrorMessage);
            Assert.Equal(scene3DVisibleMeshGameObjects, cachedResult.Stats.TotalMeshInstances);
            Assert.Equal(scene3DVisibleMeshDraws, CountVisibleGlbPrimitives(cachedGlbPath));

            // 3. Also verify BuildMergedObjectsSceneModelConverter aligns renderer filtering on the same fixture
            //    (skips disabled/inactive renderers cleanly, matches Scene 3D visible mesh count).
            var mergedConverted = window.BuildMergedObjectsSceneModelConverter("FixtureScene", hydratedRoots);
            Assert.Equal(scene3DVisibleMeshGameObjects, mergedConverted.MeshList.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BuildMergedObjectsSceneModelConverter_FiltersDisabledRenderersAndInactiveObjects_MatchingSceneExport()
    {
        var tempRoot = CreateTempDirectory("merged_filter_parity");
        try
        {
            var fixtureSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(fixtureSource);
            var sf = Assert.Single(manager.assetsFileList);

            var requiredTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
                includeAnimations: false,
                exportCamerasAndLights: true,
                resolveStaticScriptSpawns: false);
            SceneGlbExportService.MaterializeSceneObjectsForFile(manager, sf, requiredTypes);
            var roots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
            Assert.NotEmpty(roots);

            // Disable the first MeshRenderer in the fixture and verify BuildMergedObjectsSceneModelConverter skips it.
            var allRenderers = sf.Objects.OfType<Renderer>().Where(static r => r.m_Enabled).ToList();
            Assert.True(allRenderers.Count >= 1);

            using var vm = new MainWindowViewModel();
            using var cache = new SQLiteProjectIndexCache(Path.Combine(tempRoot, "Cache"));
            var window = CreateHeadlessMainWindow(manager, vm, cache, scanResult: null);

            var baseline = window.BuildMergedObjectsSceneModelConverter("Baseline", roots);
            var baselineCount = baseline.MeshList.Count;
            Assert.True(baselineCount > 0);

            allRenderers[0].m_Enabled = false;
            var filtered = window.BuildMergedObjectsSceneModelConverter("Filtered", roots);
            Assert.Equal(baselineCount - 1, filtered.MeshList.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ObjectExportService_SceneGlbExport_ResolvesLazyExternalMeshAndMaterialFromProjectIndex()
    {
        var tempRoot = CreateTempDirectory("object_export_lazy_resolvers");
        try
        {
            var fixtureSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var projectDir = Path.Combine(tempRoot, "Project");
            var outputDir = Path.Combine(tempRoot, "Output");
            Directory.CreateDirectory(projectDir);

            var bundlePath = Path.Combine(projectDir, "fixture_bundle");
            File.Copy(fixtureSource, bundlePath);

            // Load the real fixture in Lazy Mode with ProjectRoot set, export via ObjectExportService ("scene-glb"),
            // and verify every active mesh and material resolves cleanly into scene.glb.
            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            var rootHandle = Assert.Single(manager.ProjectIndex.GetHandles(), static h => h.Type == ClassIDType.GameObject && h.Name == "FixtureRoot");
            ObjectExportService.Export(
                manager,
                new ExportObjectReference(sf, rootHandle.PathID),
                "scene-glb",
                outputDir,
                new ObjectExportOptions());

            var glbPath = Path.Combine(outputDir, "scene.glb");
            Assert.True(File.Exists(glbPath));
            using var glbDoc = ParseGlbJson(glbPath);
            Assert.True(glbDoc.RootElement.GetProperty("meshes").GetArrayLength() > 0);
            Assert.True(glbDoc.RootElement.GetProperty("materials").GetArrayLength() > 0);
            Assert.True(CountVisibleGlbPrimitives(glbPath) > 0);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BuildSplitObjectModelConverter_AndExportSplitObjects_ResolvesLazyUnmaterializedMeshesAndMaterials()
    {
        var tempRoot = CreateTempDirectory("split_export_lazy_resolvers");
        try
        {
            var fixtureSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var projectDir = Path.Combine(tempRoot, "Project");
            var outputDir = Path.Combine(tempRoot, "Output");
            Directory.CreateDirectory(projectDir);

            var bundlePath = Path.Combine(projectDir, "fixture_bundle");
            File.Copy(fixtureSource, bundlePath);

            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            // Materialize ONLY hierarchy objects (GameObject, Transform, MeshFilter, MeshRenderer, SkinnedMeshRenderer),
            // leaving Mesh and Material unmaterialized in Lazy mode (the exact state when a scene is opened in Lazy mode!).
            var hierarchyTypes = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
            SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(manager, sf, hierarchyTypes, CancellationToken.None);

            var renderableGos = sf.Objects
                .OfType<GameObject>()
                .Select(go =>
                {
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
                    return go;
                })
                .Where(static go => go.m_MeshFilter != null || go.m_SkinnedMeshRenderer != null)
                .ToList();
            Assert.NotEmpty(renderableGos);

            // Prove cross-bundle lazy resolution: when a renderer's PPtr points to an unloaded external bundle (fileId=1),
            // raw ModelConverter(GameObject) yields 0 meshes while passing meshResolver recovers the mesh cleanly.
            var firstGo = renderableGos[0];
            var firstMesh = firstGo.m_SkinnedMeshRenderer != null
                ? (firstGo.m_SkinnedMeshRenderer.m_Mesh.TryGet(out var sm) ? sm : null)
                : (firstGo.m_MeshFilter != null && firstGo.m_MeshFilter.m_Mesh.TryGet(out var mf) ? mf : null);
            Assert.NotNull(firstMesh);

            var originalMeshPtr = firstGo.m_SkinnedMeshRenderer != null
                ? firstGo.m_SkinnedMeshRenderer.m_Mesh
                : firstGo.m_MeshFilter!.m_Mesh;
            var unloadedExternalPtr = new PPtr<Mesh>(1, 99999999L, sf);
            try
            {
                if (firstGo.m_SkinnedMeshRenderer != null)
                {
                    firstGo.m_SkinnedMeshRenderer.m_Mesh = unloadedExternalPtr;
                }
                else
                {
                    firstGo.m_MeshFilter!.m_Mesh = unloadedExternalPtr;
                }

                var rawUnresolved = new ModelConverter(firstGo, ImageFormat.Png);
                Assert.Empty(rawUnresolved.MeshList);

                int meshResolverCalls = 0;
                var resolvedViaHook = new ModelConverter(
                    firstGo,
                    ImageFormat.Png,
                    meshResolver: _ =>
                    {
                        meshResolverCalls++;
                        return firstMesh;
                    });
                Assert.True(meshResolverCalls > 0);
                Assert.NotEmpty(resolvedViaHook.MeshList);
            }
            finally
            {
                if (firstGo.m_SkinnedMeshRenderer != null)
                {
                    firstGo.m_SkinnedMeshRenderer.m_Mesh = originalMeshPtr;
                }
                else
                {
                    firstGo.m_MeshFilter!.m_Mesh = originalMeshPtr;
                }
            }

            using var vm = new MainWindowViewModel();
            using var cache = new SQLiteProjectIndexCache(Path.Combine(tempRoot, "Cache"));
            var window = CreateHeadlessMainWindow(manager, vm, cache, scanResult: null);

            var exportNodes = renderableGos
                .Take(2)
                .Select(static go => new GameObjectNode { Name = go.m_Name ?? string.Empty, GameObject = go })
                .ToList();

            var resolverContext = new MainWindow.SceneExportResolverContext();
            var resolverLock = new object();
            var exportService = new AssetExportService();
            var options = new ExportOptionsState { ModelFormat = ModelExportFormat.Glb };

            var summary = exportService.ExportSplitObjects(
                outputDir,
                exportNodes,
                clips: null,
                createObjectFolders: false,
                options,
                modelConverterFactory: (go, clips, _) =>
                    window.BuildSplitObjectModelConverter(go, clips, resolverContext, resolverLock));

            Assert.Equal(exportNodes.Count, summary.Exported);
            Assert.Equal(0, summary.Failed);

            var glbFiles = Directory.GetFiles(outputDir, "*.glb");
            Assert.Equal(exportNodes.Count, glbFiles.Length);
            foreach (var glbPath in glbFiles)
            {
                Assert.True(CountVisibleGlbPrimitives(glbPath) > 0, $"Exported split GLB '{Path.GetFileName(glbPath)}' must contain geometry primitives.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ModelConverter_EnsureBoneTransformsInHierarchy_StopsAtLowestCommonAncestorWithoutUnrelatedSiblings()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        SetField(sf, "objectCollectionLock", new object());
        sf.fileName = "CAB-lca-rig";
        sf.version = [2022, 3, 39, 1];
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();

        long nextId = 100;
        (GameObject Go, Transform Tr) MakeNode(string name, Transform? parent, Vector3 pos)
        {
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = nextId++;
            go.m_Name = name;
            go.m_IsActive = true;
            go.m_Components = Array.Empty<PPtr<Component>>();

            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = nextId++;
            tr.m_LocalPosition = pos;
            tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
            tr.m_LocalScale = Vector3.One;
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            tr.m_Father = parent != null
                ? new PPtr<Transform>(0, parent.m_PathID, sf)
                : new PPtr<Transform>(0, 0, sf);

            go.m_Transform = tr;
            sf.Objects.Add(go);
            sf.Objects.Add(tr);
            sf.ObjectsDic[go.m_PathID] = go;
            sf.ObjectsDic[tr.m_PathID] = tr;

            if (parent != null)
            {
                var list = parent.m_Children.ToList();
                list.Add(new PPtr<Transform>(0, tr.m_PathID, sf));
                parent.m_Children = list.ToArray();
            }

            return (go, tr);
        }

        Mesh MakeSkinnedTriangleMesh(string name)
        {
            var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
            mesh.assetsFile = sf;
            mesh.m_PathID = nextId++;
            mesh.m_Name = name;
            mesh.m_VertexCount = 3;
            mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
            mesh.m_Indices = [0u, 1u, 2u];
            mesh.m_SubMeshes = [new SubMesh { firstByte = 0, indexCount = 3, firstVertex = 0, vertexCount = 3 }];
            mesh.m_BindPose = [new Matrix4x4([1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f])];
            mesh.m_Skin =
            [
                new BoneWeights4 { boneIndex = [0, 0, 0, 0], weight = [1f, 0f, 0f, 0f] },
                new BoneWeights4 { boneIndex = [0, 0, 0, 0], weight = [1f, 0f, 0f, 0f] },
                new BoneWeights4 { boneIndex = [0, 0, 0, 0], weight = [1f, 0f, 0f, 0f] }
            ];
            SetField(mesh, "m_DataProcessed", true);
            sf.Objects.Add(mesh);
            sf.ObjectsDic[mesh.m_PathID] = mesh;
            return mesh;
        }

        SkinnedMeshRenderer AttachSmr(GameObject go, Mesh mesh, Transform boneTr)
        {
            var smr = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
            smr.assetsFile = sf;
            smr.m_PathID = nextId++;
            smr.m_Enabled = true;
            smr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            smr.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
            smr.m_Materials = Array.Empty<PPtr<Material>>();
            smr.m_Bones = [new PPtr<Transform>(0, boneTr.m_PathID, sf)];
            go.m_SkinnedMeshRenderer = smr;
            sf.Objects.Add(smr);
            sf.ObjectsDic[smr.m_PathID] = smr;
            return smr;
        }

        var (_, folderTr) = MakeNode("CutSceneFolder", null, Vector3.Zero);
        MakeNode("UnrelatedSibling", folderTr, new Vector3(10f, 0f, 0f));
        var (_, charTr) = MakeNode("CharacterRoot", folderTr, Vector3.Zero);
        var (_, bipTr) = MakeNode("Bip001", charTr, Vector3.Zero);
        var (_, spineTr) = MakeNode("Spine", bipTr, new Vector3(0f, 1f, 0f));
        var (_, equipTr) = MakeNode("Equipments", charTr, new Vector3(0f, 0.5f, 0f));
        var (bodyGo, _) = MakeNode("BodyMesh", equipTr, Vector3.Zero);
        var (weaponGo, _) = MakeNode("WeaponMesh", equipTr, Vector3.Zero);

        AttachSmr(bodyGo, MakeSkinnedTriangleMesh("Body"), spineTr);
        AttachSmr(weaponGo, MakeSkinnedTriangleMesh("Weapon"), spineTr);

        var converted = new ModelConverter("MergedRig", new List<GameObject> { bodyGo, weaponGo }, ImageFormat.Png);
        Assert.Equal(2, converted.MeshList.Count);
        Assert.All(converted.MeshList, m =>
        {
            Assert.NotNull(m.BoneList);
            Assert.Single(m.BoneList!);
        });

        // Must pull in Bip001 + minimal Equipments spine (with both BodyMesh & WeaponMesh under Equipments)
        // and MUST NOT walk above CharacterRoot to pull in CutSceneFolder or UnrelatedSibling.
        Assert.Null(converted.RootFrame.FindChild("CutSceneFolder", recursive: true));
        Assert.Null(converted.RootFrame.FindChild("UnrelatedSibling", recursive: true));
        var bipFrame = converted.RootFrame.FindChild("Bip001", recursive: false);
        Assert.NotNull(bipFrame);
        var equipFrame = converted.RootFrame.FindChild("Equipments", recursive: false);
        Assert.NotNull(equipFrame);
        Assert.NotNull(equipFrame!.FindChild("BodyMesh", recursive: false));
        Assert.NotNull(equipFrame.FindChild("WeaponMesh", recursive: false));

        // Also verify FBX export of a single nested skinned GameObject (whose Armature parent sits beneath
        // non-identity ancestor transforms) emits TransformAssociateModel so Blender does not double-apply
        // parent transforms onto the skinned mesh.
        var tempRoot = CreateTempDirectory("fbx_nonroot_armature_assoc");
        try
        {
            var singleConverted = new ModelConverter(bodyGo, ImageFormat.Png);
            Assert.Single(singleConverted.MeshList);

            var fbxPath = Path.Combine(tempRoot, "nested_skinned_ascii.fbx");
            var fbxExporter = new FbxSharpieExporter(
                fbxPath,
                scaleFactor: 1f,
                versionIndex: 3,
                isAscii: true,
                is60Fps: false,
                exportSkins: true,
                exportAnimations: false,
                exportBlendShape: false,
                castToBone: false,
                boneSize: 10f,
                exportMeshes: true,
                writeExportReport: false);
            fbxExporter.Export(singleConverted, fbxPath);

            var fbxText = File.ReadAllText(fbxPath);
            Assert.Contains("TransformAssociateModel:", fbxText, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void ModelConverter_AndGltfExporter_UnresolvedHdrpShader_DoesNotExportResidualWhiteEmission()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        SetField(sf, "objectCollectionLock", new object());
        sf.fileName = "CAB-hdrp-lazy-emissive";
        sf.version = [2022, 3, 39, 1];
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();

        // Unresolved/placeholder shader name ("Unnamed_Shader_...") mimicking Lazy Mode before shader bundle loads.
        var placeholderShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        placeholderShader.assetsFile = sf;
        placeholderShader.m_PathID = 50L;
        placeholderShader.m_Name = "Unnamed_Shader_99912345";
        sf.Objects.Add(placeholderShader);
        sf.ObjectsDic[placeholderShader.m_PathID] = placeholderShader;

        Material CreateHdrpMat(long id, string name, Color hdrpEmissive, float useIntensity, float intensity, bool enableEmissionKeyword = false)
        {
            var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            mat.assetsFile = sf;
            mat.m_PathID = id;
            mat.m_Name = name;
            mat.m_Shader = new PPtr<Shader>(0, placeholderShader.m_PathID, sf);
            mat.m_ValidKeywords = enableEmissionKeyword
                ? ["_DISABLE_SSR_TRANSPARENT", "_MASKMAP", "_NORMALMAP", "_EMISSIVE_COLOR_MAP"]
                : ["_DISABLE_SSR_TRANSPARENT", "_MASKMAP", "_NORMALMAP"];
            mat.m_LightmapFlags = 4;
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_Colors =
                [
                    new("_BaseColor", new Color(1f, 1f, 1f, 1f)),
                    new("_EmissionColor", new Color(1f, 1f, 1f, 1f)), // legacy residual white serialized by Unity HDRP!
                    new("_EmissiveColor", hdrpEmissive)
                ],
                m_Floats =
                [
                    new("_SurfaceType", 0f),
                    new("_EmissiveColorMode", 1f),
                    new("_UseEmissiveIntensity", useIntensity),
                    new("_EmissiveIntensity", intensity)
                ]
            };
            sf.Objects.Add(mat);
            sf.ObjectsDic[mat.m_PathID] = mat;
            return mat;
        }

        var matOpaque = CreateHdrpMat(101L, "HdrpNonEmissive", new Color(0f, 0f, 0f, 1f), useIntensity: 0f, intensity: 1f);
        var matZeroInt = CreateHdrpMat(102L, "HdrpZeroIntensity", new Color(1f, 0.5f, 0.2f, 1f), useIntensity: 1f, intensity: 0f, enableEmissionKeyword: true);
        var matRealGlow = CreateHdrpMat(103L, "HdrpRealGlow", new Color(0.8f, 0.2f, 0.0f, 1f), useIntensity: 0f, intensity: 1f, enableEmissionKeyword: true);

        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = 200L;
        go.m_Name = "TestProps";
        go.m_IsActive = true;
        go.m_Components = Array.Empty<PPtr<Component>>();

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = 201L;
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = Vector3.One;
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_Father = new PPtr<Transform>(0, 0, sf);
        go.m_Transform = tr;

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.m_PathID = 202L;
        mesh.m_Name = "ThreeSubmesh";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        mesh.m_Indices = [0u, 1u, 2u, 0u, 1u, 2u, 0u, 1u, 2u];
        mesh.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = 3, firstVertex = 0, vertexCount = 3 },
            new SubMesh { firstByte = 12, indexCount = 3, firstVertex = 0, vertexCount = 3 },
            new SubMesh { firstByte = 24, indexCount = 3, firstVertex = 0, vertexCount = 3 }
        ];
        SetField(mesh, "m_DataProcessed", true);

        var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        mf.assetsFile = sf;
        mf.m_PathID = 203L;
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        go.m_MeshFilter = mf;

        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf;
        mr.m_PathID = 204L;
        mr.m_Enabled = true;
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Materials =
        [
            new PPtr<Material>(0, matOpaque.m_PathID, sf),
            new PPtr<Material>(0, matZeroInt.m_PathID, sf),
            new PPtr<Material>(0, matRealGlow.m_PathID, sf)
        ];
        go.m_MeshRenderer = mr;

        sf.Objects.AddRange([go, tr, mesh, mf, mr]);
        sf.ObjectsDic[go.m_PathID] = go;
        sf.ObjectsDic[tr.m_PathID] = tr;
        sf.ObjectsDic[mesh.m_PathID] = mesh;
        sf.ObjectsDic[mf.m_PathID] = mf;
        sf.ObjectsDic[mr.m_PathID] = mr;

        var converted = new ModelConverter(go, ImageFormat.Png);
        var cOpaque = Assert.Single(converted.MaterialList, static m => m.Name == "HdrpNonEmissive");
        var cZeroInt = Assert.Single(converted.MaterialList, static m => m.Name == "HdrpZeroIntensity");
        var cRealGlow = Assert.Single(converted.MaterialList, static m => m.Name == "HdrpRealGlow");

        Assert.Equal(0f, cOpaque.Emissive.R);
        Assert.Equal(0f, cZeroInt.Emissive.R);
        Assert.True(cRealGlow.Emissive.R > 0.7f);

        var tempRoot = CreateTempDirectory("hdrp_emissive_glb");
        try
        {
            var glbPath = Path.Combine(tempRoot, "hdrp_emissive.glb");
            new GltfExporter(binary: true).Export(converted, glbPath);
            using var doc = ParseGlbJson(glbPath);
            var mats = doc.RootElement.GetProperty("materials").EnumerateArray().ToDictionary(static m => m.GetProperty("name").GetString()!);

            Assert.False(mats["HdrpNonEmissive"].TryGetProperty("emissiveFactor", out _));
            Assert.False(mats["HdrpZeroIntensity"].TryGetProperty("emissiveFactor", out _));
            Assert.True(mats["HdrpRealGlow"].TryGetProperty("emissiveFactor", out var glowFactor));
            Assert.True(glowFactor[0].GetSingle() > 0.7f);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static AssetHandle CreateHandle(string sfName, string origPath, long pathId, string name, ClassIDType type, string container = "")
    {
        return new AssetHandle
        {
            SerializedFileName = sfName,
            OriginalPath = origPath,
            PathID = pathId,
            Name = name,
            Type = type,
            Container = container,
            ByteStart = 0,
            ByteSize = 64,
            UniqueID = $"{sfName}#{pathId}"
        };
    }

    private static MainWindow CreateHeadlessMainWindow(
        AssetsManager manager,
        MainWindowViewModel viewModel,
        SQLiteProjectIndexCache sqliteCache,
        ProjectScanResult? scanResult)
    {
        var window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        SetField(window, "<ViewModel>k__BackingField", viewModel);
        SetField(window, "assetsManager", manager);
        SetField(window, "appSettings", new AppSettings { LoadFolderPath = manager.ProjectRoot ?? string.Empty });
        SetField(window, "sceneTreeNodes", new List<GameObjectNode>());
        SetField(window, "exportOptions", new ExportOptionsState());
        SetField(window, "_lastSceneExportOptions", new SceneExportOptions());
        SetField(window, "_sceneGlbExportService", new SceneGlbExportService());
        SetField(window, "_sqliteCache", sqliteCache);
        SetField(window, "currentScanResult", scanResult);
        SetField(window, "previewCacheLock", new object());
        SetField(window, "lazySourcePathBySerializedFile", new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        SetField(window, "lazySourceFileSearchCache", new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        SetField(window, "resolvedSourcePathCache", new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        SetField(window, "_sceneDependencyDiskPathCache", new ConcurrentDictionary<string, ValueTuple<string?, int, int, int, int>>(StringComparer.OrdinalIgnoreCase));
        SetField(window, "_sceneDependencyDiskPathCacheResetLock", new object());
        SetField(window, "_sceneDependencyDiskPathCacheRoot", string.Empty);

        // Initialize the real strongly-typed private _sceneDependencyDiskPathCache field directly via its declared type.
        var cacheField = typeof(MainWindow).GetField("_sceneDependencyDiskPathCache", PrivateInstance)!;
        var cacheInstance = Activator.CreateInstance(cacheField.FieldType, StringComparer.OrdinalIgnoreCase)!;
        cacheField.SetValue(window, cacheInstance);

        return window;
    }

    private static List<GameObjectNode> GetSceneTreeNodes(MainWindow window)
    {
        return (List<GameObjectNode>)typeof(MainWindow).GetField("sceneTreeNodes", PrivateInstance)!.GetValue(window)!;
    }

    private static void SetField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, PrivateInstance);
        if (field != null && (value == null || field.FieldType.IsInstanceOfType(value)))
        {
            field.SetValue(target, value);
        }
    }

    private static int CountVisibleGlbPrimitives(string glbPath)
    {
        using var doc = ParseGlbJson(glbPath);
        var root = doc.RootElement;
        if (!root.TryGetProperty("nodes", out var nodes) || !root.TryGetProperty("meshes", out var meshes))
        {
            return 0;
        }

        var meshPrimCounts = meshes.EnumerateArray()
            .Select(static m => m.TryGetProperty("primitives", out var p) ? p.GetArrayLength() : 0)
            .ToArray();

        int visiblePrimitives = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            if (!node.TryGetProperty("mesh", out var meshProp))
            {
                continue;
            }

            if (node.TryGetProperty("extensions", out var exts)
                && exts.TryGetProperty("KHR_node_visibility", out var vis)
                && vis.TryGetProperty("visible", out var visFlag)
                && !visFlag.GetBoolean())
            {
                continue;
            }

            int meshIdx = meshProp.GetInt32();
            if (meshIdx >= 0 && meshIdx < meshPrimCounts.Length)
            {
                visiblePrimitives += meshPrimCounts[meshIdx];
            }
        }

        return visiblePrimitives;
    }

    private static JsonDocument ParseGlbJson(string glbPath)
    {
        var bytes = File.ReadAllBytes(glbPath);
        Assert.True(bytes.Length >= 20);
        Assert.Equal("glTF", Encoding.ASCII.GetString(bytes, 0, 4));
        var jsonLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
        var json = Encoding.UTF8.GetString(bytes, 20, jsonLen).TrimEnd('\0', ' ');
        return JsonDocument.Parse(json);
    }

    private static byte[] BuildMultiRootSceneSerializedFile(string unityVersion)
    {
        // Root 1: Environment (PathID 100) + Transform (101) -> Child Room (110) + Transform (111)
        // Root 2: Character (PathID 200) + Transform (201)
        // Root 3: Items (PathID 300) + Transform (301)
        var entries = new List<(long PathId, int ClassId, byte[] Data)>
        {
            (100L, (int)ClassIDType.GameObject, BuildGameObjectBinary("Environment", isActive: true, componentPathIds: new[] { 101L })),
            (101L, (int)ClassIDType.Transform, BuildTransformBinary(gameObjectPathId: 100L, fatherPathId: 0L, childPathIds: new[] { 111L })),
            (110L, (int)ClassIDType.GameObject, BuildGameObjectBinary("Room", isActive: true, componentPathIds: new[] { 111L })),
            (111L, (int)ClassIDType.Transform, BuildTransformBinary(gameObjectPathId: 110L, fatherPathId: 101L, childPathIds: Array.Empty<long>())),
            (200L, (int)ClassIDType.GameObject, BuildGameObjectBinary("Character", isActive: true, componentPathIds: new[] { 201L })),
            (201L, (int)ClassIDType.Transform, BuildTransformBinary(gameObjectPathId: 200L, fatherPathId: 0L, childPathIds: Array.Empty<long>())),
            (300L, (int)ClassIDType.GameObject, BuildGameObjectBinary("Items", isActive: true, componentPathIds: new[] { 301L })),
            (301L, (int)ClassIDType.Transform, BuildTransformBinary(gameObjectPathId: 300L, fatherPathId: 0L, childPathIds: Array.Empty<long>()))
        };

        return BuildSerializedFileWithObjectsAndExternals(unityVersion, entries, Array.Empty<string>());
    }

    private static byte[] BuildSingleRootSceneWithExternal(string unityVersion, string externalFileName)
    {
        var entries = new List<(long PathId, int ClassId, byte[] Data)>
        {
            (100L, (int)ClassIDType.GameObject, BuildGameObjectBinary("SceneRoot", isActive: true, componentPathIds: new[] { 101L })),
            (101L, (int)ClassIDType.Transform, BuildTransformBinary(gameObjectPathId: 100L, fatherPathId: 0L, childPathIds: Array.Empty<long>()))
        };

        return BuildSerializedFileWithObjectsAndExternals(unityVersion, entries, new[] { externalFileName });
    }

    private static byte[] BuildGameObjectBinary(string name, bool isActive, long[] componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(componentPathIds.Length);
        for (var i = 0; i < componentPathIds.Length; i++)
        {
            bw.Write(0); // m_FileID
            bw.Write(componentPathIds[i]); // m_PathID
        }
        bw.Write(0); // m_Layer
        WriteAlignedString(bw, ms, name);
        bw.Write((ushort)0); // m_Tag
        bw.Write(isActive); // m_IsActive
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildTransformBinary(long gameObjectPathId, long fatherPathId, long[] childPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0); // m_GameObject.m_FileID
        bw.Write(gameObjectPathId); // m_GameObject.m_PathID
        // m_LocalRotation (0, 0, 0, 1)
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);
        // m_LocalPosition (0, 0, 0)
        bw.Write(0f); bw.Write(0f); bw.Write(0f);
        // m_LocalScale (1, 1, 1)
        bw.Write(1f); bw.Write(1f); bw.Write(1f);
        // m_Children
        bw.Write(childPathIds.Length);
        for (var i = 0; i < childPathIds.Length; i++)
        {
            bw.Write(0); // m_FileID
            bw.Write(childPathIds[i]); // m_PathID
        }
        // m_Father
        bw.Write(0);
        bw.Write(fatherPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildTextAssetBinary(string name, string text)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        WriteAlignedString(bw, ms, text);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        while (ms.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static byte[] BuildSerializedFileWithExternals(string unityVersion, params string[] externalFileNames)
    {
        return BuildSerializedFileWithObjectsAndExternals(
            unityVersion,
            Array.Empty<(long PathId, int ClassId, byte[] Data)>(),
            externalFileNames);
    }

    private static byte[] BuildSerializedFileWithObjectsAndExternals(
        string unityVersion,
        IReadOnlyList<(long PathId, int ClassId, byte[] Data)> entries,
        IReadOnlyList<string> externalFileNames)
    {
        var distinctTypes = entries.Select(static e => e.ClassId).Distinct().ToList();
        var typeIndexMap = new Dictionary<int, int>();
        for (var i = 0; i < distinctTypes.Count; i++)
        {
            typeIndexMap[distinctTypes[i]] = i;
        }

        byte[] metadata;
        byte[] objectData;
        using (var dataMs = new MemoryStream())
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            metaBw.Write(Encoding.UTF8.GetBytes(unityVersion));
            metaBw.Write((byte)0);
            metaBw.Write((int)BuildTarget.StandaloneWindows64);
            metaBw.Write(false); // m_EnableTypeTree

            metaBw.Write(distinctTypes.Count);
            for (var i = 0; i < distinctTypes.Count; i++)
            {
                metaBw.Write(distinctTypes[i]); // classID
                metaBw.Write(false); // m_IsStrippedType
                metaBw.Write((short)-1); // m_ScriptTypeIndex
                metaBw.Write(new byte[16]); // m_OldTypeHash
            }

            metaBw.Write(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                while (metaMs.Position % 4 != 0) metaBw.Write((byte)0);
                var entry = entries[i];
                var byteStart = (uint)dataMs.Position;
                dataMs.Write(entry.Data, 0, entry.Data.Length);
                while (dataMs.Position % 8 != 0) dataMs.WriteByte(0);

                metaBw.Write(entry.PathId);
                metaBw.Write(byteStart);
                metaBw.Write((uint)entry.Data.Length);
                metaBw.Write(typeIndexMap[entry.ClassId]);
            }

            metaBw.Write(0); // scriptCount
            metaBw.Write(externalFileNames.Count);
            for (var i = 0; i < externalFileNames.Count; i++)
            {
                metaBw.Write((byte)0); // tempEmpty
                metaBw.Write(new byte[16]); // guid
                metaBw.Write(0); // type
                metaBw.Write(Encoding.UTF8.GetBytes(externalFileNames[i]));
                metaBw.Write((byte)0); // pathName
            }
            metaBw.Write((byte)0); // userInformation
            metaBw.Flush();
            metadata = metaMs.ToArray();
            objectData = dataMs.ToArray();
        }

        const int headerSize = 20;
        var dataOffset = (uint)((headerSize + metadata.Length + 15) & ~15);
        var totalSize = dataOffset + (uint)objectData.Length;
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), dataOffset);
        fullBytes[16] = 0; // little endian
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);
        Buffer.BlockCopy(objectData, 0, fullBytes, (int)dataOffset, objectData.Length);
        return fullBytes;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
