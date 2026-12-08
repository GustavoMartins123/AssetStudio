using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests
{
    public class MultiBuildSceneDiscoveryTests
    {
        [Fact]
        public void DiscoverScenesAndExternals_SiblingBuilds_ResolvesOwnLevelFilesAndIsolatesRendererStats()
        {
            var tempRoot = CreateTempDirectory("multibuild_sibling_scenes");
            try
            {
                var buildAData = Path.Combine(tempRoot, "BuildA_Data");
                var buildBData = Path.Combine(tempRoot, "BuildB_Data");
                Directory.CreateDirectory(buildAData);
                Directory.CreateDirectory(buildBData);

                var buildAGgm = Path.Combine(buildAData, "globalgamemanagers");
                var buildALevel0 = Path.Combine(buildAData, "level0");
                var buildALevel2 = Path.Combine(buildAData, "level2");

                var buildBGgm = Path.Combine(buildBData, "globalgamemanagers");
                var buildBLevel0 = Path.Combine(buildBData, "level0");
                var buildBLevel2 = Path.Combine(buildBData, "level2");

                foreach (var f in new[] { buildAGgm, buildALevel0, buildALevel2, buildBGgm, buildBLevel0, buildBLevel2 })
                {
                    File.WriteAllBytes(f, new byte[] { 1, 2, 3, 4 });
                }

                var collector = new ProjectLoadingService.SceneIndexingMetadataCollector();
                collector.RecordFile(
                    buildBGgm,
                    new List<SourceFileExternalRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>
                    {
                        ("level0", 0, "Assets/Scenes/ToolEntry.unity", buildBGgm),
                        ("level2", 2, "Assets/Scenes/ToolPreview.unity", buildBGgm)
                    });
                collector.RecordFile(
                    buildAGgm,
                    new List<SourceFileExternalRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>
                    {
                        ("level0", 0, "Assets/Scenes/LogoState.unity", buildAGgm),
                        ("level2", 2, "Assets/Scenes/HubWorld.unity", buildAGgm)
                    });

                var handles = new List<AssetHandle>();

                // Intentionally place BuildB handles first and keep identical SerializedFileName ("level0")
                // adjacent across BuildB and BuildA to verify both sibling resolution and run flushing on OriginalPath change.
                handles.Add(CreateHandle("level0", buildBLevel0, 1, "ToolRoot", ClassIDType.GameObject));
                handles.Add(CreateHandle("level0", buildBLevel0, 2, "RenderSettings", ClassIDType.RenderSettings));
                for (var i = 0; i < 28; i++)
                {
                    handles.Add(CreateHandle("level0", buildBLevel0, 100 + i, $"ToolSkinned_{i}", ClassIDType.SkinnedMeshRenderer));
                }

                handles.Add(CreateHandle("level0", buildALevel0, 1, "LogoCanvasRoot", ClassIDType.GameObject));
                handles.Add(CreateHandle("level0", buildALevel0, 2, "RenderSettings", ClassIDType.RenderSettings));
                // BuildA level0 has 0 geometry renderers (UI-only scene).

                handles.Add(CreateHandle("level2", buildBLevel2, 1, "PreviewRoot", ClassIDType.GameObject));
                handles.Add(CreateHandle("level2", buildBLevel2, 2, "RenderSettings", ClassIDType.RenderSettings));
                // BuildB level2 has 0 geometry renderers.

                handles.Add(CreateHandle("level2", buildALevel2, 1, "HubRoot", ClassIDType.GameObject));
                handles.Add(CreateHandle("level2", buildALevel2, 2, "RenderSettings", ClassIDType.RenderSettings));
                for (var i = 0; i < 1520; i++)
                {
                    handles.Add(CreateHandle("level2", buildALevel2, 1000 + i, $"HubMesh_{i}", ClassIDType.MeshRenderer));
                }

                using var am = new AssetsManager();
                var discovered = ProjectLoadingService.DiscoverScenesAndExternals(
                    am,
                    tempRoot,
                    handles: handles,
                    collectorOverride: collector,
                    catalogsOverride: Array.Empty<ParsedAddressablesCatalog>());

                var buildSettingsScenes = discovered.Scenes
                    .Where(static s => string.Equals(s.SourceKind, "BuildSettings", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.Equal(4, buildSettingsScenes.Count);

                var logo = Assert.Single(buildSettingsScenes, static s => s.Name == "LogoState");
                var hub = Assert.Single(buildSettingsScenes, static s => s.Name == "HubWorld");
                var toolEntry = Assert.Single(buildSettingsScenes, static s => s.Name == "ToolEntry");
                var toolPreview = Assert.Single(buildSettingsScenes, static s => s.Name == "ToolPreview");

                Assert.Equal(Path.GetFullPath(buildALevel0), Path.GetFullPath(logo.EntryOriginalPath));
                Assert.Equal(Path.GetFullPath(buildALevel2), Path.GetFullPath(hub.EntryOriginalPath));
                Assert.Equal(Path.GetFullPath(buildBLevel0), Path.GetFullPath(toolEntry.EntryOriginalPath));
                Assert.Equal(Path.GetFullPath(buildBLevel2), Path.GetFullPath(toolPreview.EntryOriginalPath));

                // Bare colliding names must NOT contain summed cross-directory stats.
                Assert.False(discovered.SceneFileStats.ContainsKey("level0"));
                Assert.False(discovered.SceneFileStats.ContainsKey("level2"));

                // Per-(SerializedFileName, OriginalPath) stats must stay isolated.
                Assert.True(ProjectLoadingService.TryGetSceneFileStats(discovered.SceneFileStats, "level0", buildALevel0, out var buildALevel0Stats));
                Assert.Equal((1, 0), buildALevel0Stats);

                Assert.True(ProjectLoadingService.TryGetSceneFileStats(discovered.SceneFileStats, "level0", buildBLevel0, out var buildBLevel0Stats));
                Assert.Equal((1, 28), buildBLevel0Stats);

                Assert.True(ProjectLoadingService.TryGetSceneFileStats(discovered.SceneFileStats, "level2", buildALevel2, out var buildALevel2Stats));
                Assert.Equal((1, 1520), buildALevel2Stats);

                Assert.True(ProjectLoadingService.TryGetSceneFileStats(discovered.SceneFileStats, "level2", buildBLevel2, out var buildBLevel2Stats));
                Assert.Equal((1, 0), buildBLevel2Stats);

                // Lazy scene descriptors must bind each scene to its own OriginalPath and isolated renderer count.
                var descriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                    discovered.Scenes,
                    sqliteIndexedScenes: null,
                    sceneFileStats: discovered.SceneFileStats,
                    companionStageFilesBySceneSf: discovered.CompanionStageFilesBySceneSf);

                Assert.Equal(4, descriptors.Count);

                var logoDesc = Assert.Single(descriptors, static d => d.Name == "LogoState");
                Assert.Equal(Path.GetFullPath(buildALevel0), Path.GetFullPath(logoDesc.OriginalPath));
                Assert.Equal(0, logoDesc.RendererCount);

                var hubDesc = Assert.Single(descriptors, static d => d.Name == "HubWorld");
                Assert.Equal(Path.GetFullPath(buildALevel2), Path.GetFullPath(hubDesc.OriginalPath));
                Assert.Equal(1520, hubDesc.RendererCount);

                var toolEntryDesc = Assert.Single(descriptors, static d => d.Name == "ToolEntry");
                Assert.Equal(Path.GetFullPath(buildBLevel0), Path.GetFullPath(toolEntryDesc.OriginalPath));
                Assert.Equal(28, toolEntryDesc.RendererCount);

                var toolPreviewDesc = Assert.Single(descriptors, static d => d.Name == "ToolPreview");
                Assert.Equal(Path.GetFullPath(buildBLevel2), Path.GetFullPath(toolPreviewDesc.OriginalPath));
                Assert.Equal(0, toolPreviewDesc.RendererCount);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void BuildLazySceneDescriptors_IdenticalScenePathAcrossSiblingBuilds_PreservesBothDescriptorsWithIsolatedStats()
        {
            var tempRoot = CreateTempDirectory("multibuild_same_scenepath");
            try
            {
                var buildAData = Path.Combine(tempRoot, "BuildA_Data");
                var buildBData = Path.Combine(tempRoot, "BuildB_Data");
                Directory.CreateDirectory(buildAData);
                Directory.CreateDirectory(buildBData);

                var buildAGgm = Path.Combine(buildAData, "globalgamemanagers");
                var buildALevel0 = Path.Combine(buildAData, "level0");
                var buildBGgm = Path.Combine(buildBData, "globalgamemanagers");
                var buildBLevel0 = Path.Combine(buildBData, "level0");

                foreach (var f in new[] { buildAGgm, buildALevel0, buildBGgm, buildBLevel0 })
                {
                    File.WriteAllBytes(f, new byte[] { 1, 2, 3, 4 });
                }

                var collector = new ProjectLoadingService.SceneIndexingMetadataCollector();
                collector.RecordFile(
                    buildAGgm,
                    new List<SourceFileExternalRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>
                    {
                        ("level0", 0, "Assets/Scenes/Main.unity", buildAGgm)
                    });
                collector.RecordFile(
                    buildBGgm,
                    new List<SourceFileExternalRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>
                    {
                        ("level0", 0, "Assets/Scenes/Main.unity", buildBGgm)
                    });

                var handles = new List<AssetHandle>
                {
                    CreateHandle("level0", buildALevel0, 1, "RootA", ClassIDType.GameObject),
                    CreateHandle("level0", buildBLevel0, 1, "RootB", ClassIDType.GameObject),
                    CreateHandle("level0", buildBLevel0, 2, "RendererB1", ClassIDType.MeshRenderer),
                    CreateHandle("level0", buildBLevel0, 3, "RendererB2", ClassIDType.MeshRenderer)
                };

                using var am = new AssetsManager();
                var discovered = ProjectLoadingService.DiscoverScenesAndExternals(
                    am,
                    tempRoot,
                    handles: handles,
                    collectorOverride: collector,
                    catalogsOverride: Array.Empty<ParsedAddressablesCatalog>());

                var descriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                    discovered.Scenes,
                    sqliteIndexedScenes: null,
                    sceneFileStats: discovered.SceneFileStats);

                Assert.Equal(2, descriptors.Count);

                var descA = Assert.Single(descriptors, d => string.Equals(Path.GetFullPath(d.OriginalPath), Path.GetFullPath(buildALevel0), StringComparison.OrdinalIgnoreCase));
                var descB = Assert.Single(descriptors, d => string.Equals(Path.GetFullPath(d.OriginalPath), Path.GetFullPath(buildBLevel0), StringComparison.OrdinalIgnoreCase));

                Assert.Equal(0, descA.RendererCount);
                Assert.Equal(2, descB.RendererCount);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void TryGetSceneFileStats_FallsBackToBareSerializedFileName_WhenOriginalPathIsEmptyOrUnique()
        {
            var stats = new Dictionary<string, (int GameObjectCount, int RendererCount)>(StringComparer.OrdinalIgnoreCase)
            {
                ["level0"] = (10, 4)
            };

            Assert.True(ProjectLoadingService.TryGetSceneFileStats(stats, "level0", string.Empty, out var emptyPathStats));
            Assert.Equal((10, 4), emptyPathStats);

            Assert.True(ProjectLoadingService.TryGetSceneFileStats(stats, "level0", @"C:\SingleBuild\level0", out var uniqueFallbackStats));
            Assert.Equal((10, 4), uniqueFallbackStats);
        }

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
                UniqueID = $"{origPath}|{sfName}#{pathId}"
            };
        }

        private static string CreateTempDirectory(string prefix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AssetStudioTests_{prefix}_{Guid.NewGuid():N}");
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
}
