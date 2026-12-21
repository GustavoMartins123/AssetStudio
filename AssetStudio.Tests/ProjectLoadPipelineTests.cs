using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Modding;
using Xunit;
using static AssetStudio.Tests.RuntimeGameCaptureTests;
using Collector = AssetStudio.Modding.ProjectLoadingService.SceneIndexingMetadataCollector;

namespace AssetStudio.Tests
{
    public sealed class ProjectLoadPipelineTests
    {
        [Fact]
        public void TypeAndOriginLookupRejectsStaleGenerationsAndOutOfRangeIndices()
        {
            var index = new ProjectIndex();
            var arena = index.Arena;
            int slot = index.AddRecord("CAB-a", "a.bundle", 12, "First", ClassIDType.Mesh);
            int generation = arena.Generation;
            Assert.True(arena.TryGetTypeAndOrigin(slot, generation, out var type, out var origin));
            Assert.Equal(ClassIDType.Mesh, type);
            Assert.Equal("CAB-a", origin.SerializedFileName);
            Assert.Equal("a.bundle", origin.OriginalPath);
            Assert.False(arena.TryGetTypeAndOrigin(-1, generation, out _, out _));
            Assert.False(arena.TryGetTypeAndOrigin(arena.Count, generation, out _, out _));

            index.Clear();
            Assert.Equal(slot, index.AddRecord("CAB-b", "b.bundle", 37, "Second", ClassIDType.Texture2D));
            Assert.False(arena.TryGetTypeAndOrigin(slot, generation, out type, out origin));
            Assert.Equal(default(ClassIDType), type);
            Assert.Same(SourceOriginRecord.Empty, origin);
            Assert.True(arena.TryGetTypeAndOrigin(slot, arena.Generation, out type, out origin));
            Assert.Equal(ClassIDType.Texture2D, type);
            Assert.Equal("CAB-b", origin.SerializedFileName);
        }

        [Theory]
        [InlineData("level4", true, true, "Heuristic", 4)]
        [InlineData("level5.assets", true, false, "Heuristic", 5)]
        [InlineData("mainData", true, false, "Heuristic", -1)]
        [InlineData("CAB-hash", false, true, "SceneBundle", -1)]
        [InlineData("CAB-hash", true, false, null, -1)]
        [InlineData("CAB-hash.sharedAssets", true, true, null, -1)]
        [InlineData("sharedassets0.assets", true, true, null, -1)]
        public void MetadataClassificationRespectsSceneSignalsAndCompanionFiles(
            string name, bool hasObjects, bool hasRenderSettings, string? source, int index)
        {
            var candidate = SceneMetadataReader.IdentifyScene(name, "map.bundle", hasObjects, hasRenderSettings);
            Assert.Equal(source, candidate?.SourceKind);
            if (source != null)
            {
                Assert.NotNull(candidate);
                Assert.Equal(index, candidate.BuildIndex);
                Assert.Equal(name, candidate.EntrySerializedFileName);
                Assert.Equal("map.bundle", candidate.EntryOriginalPath);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(127)]
        [InlineData(128)]
        [InlineData(1024)]
        public void CompanionPresetsMatchRegardlessOfPositionInArenaAndExplicitHandles(int preceding)
        {
            using var manager = new AssetsManager();
            var index = manager.ProjectIndex;
            index.AddRecord("CAB-map", "map.bundle", 1, "City_Center_Model", ClassIDType.GameObject,
                container: "Assets/City_Center.unity");
            index.AddRecord("CAB-props", "props.bundle", 1, "Tree", ClassIDType.GameObject);
            index.AddRecord("CAB-props", "props.bundle", 2, "Mesh", ClassIDType.MeshRenderer);
            for (var i = 0; i < preceding; i++)
            {
                index.AddRecord("CAB-props", "props.bundle", i + 3, $"Another_Area_{i}", ClassIDType.MonoBehaviour);
            }
            index.AddRecord("CAB-props", "props.bundle", preceding + 3, "City_Center_Winter", ClassIDType.MonoBehaviour);

            Verify(SceneDiscovery.DiscoverScenesAndExternals(manager, null));
            Verify(ProjectLoadingService.DiscoverScenesAndExternals(null, null, index.GetHandles().ToArray()));

            static void Verify(ProjectLoadingService.SceneDiscoveryResult discovered)
            {
                Assert.Equal("City_Center", Assert.Single(discovered.Scenes).Name);
                Assert.True(discovered.CompanionStageFilesBySceneSf.TryGetValue("CAB-map", out var companions));
                Assert.Equal(("CAB-props", "props.bundle"), Assert.Single(companions));
                Assert.Equal((2, 1), discovered.SceneFileStats["CAB-map"]);
                Assert.Equal((2, 1), discovered.SceneFileStats[SceneDiscoveryRules.BuildSceneFileStatsKey("CAB-map", "map.bundle")]);
            }
        }

        [Fact]
        public void ArenaAndInterleavedHandlesProduceTheSameRendererCountsAndRankedNames()
        {
            using var manager = new AssetsManager();
            var index = manager.ProjectIndex;
            index.AddRecord("", "unnamed.bundle", 99, "No_Source_Model", ClassIDType.GameObject);
            index.AddRecord("", "unnamed.bundle", 98, "", ClassIDType.MeshRenderer);
            index.AddRecord("CAB-1", "one.bundle", -77, "Nested_Model", ClassIDType.GameObject);
            index.AddRecord("CAB-1", "one.bundle", 12, "Second_Model", ClassIDType.GameObject);
            index.AddRecord("CAB-1", "one.bundle", 1, "First_Model", ClassIDType.GameObject);
            index.AddRecord("CAB-1", "one.bundle", 2, "", ClassIDType.RenderSettings);
            index.AddRecord("CAB-1", "one.bundle", 3, "", ClassIDType.MeshRenderer);
            index.AddRecord("CAB-1", "one.bundle", 4, "", ClassIDType.SkinnedMeshRenderer);
            index.AddRecord("CAB-1", "one.bundle", 5, "", ClassIDType.SpriteRenderer);
            index.AddRecord("CAB-1", "one.bundle", 6, "", ClassIDType.ParticleSystemRenderer);
            index.AddRecord("CAB-1", "one.bundle", 7, "", ClassIDType.Terrain);
            index.AddRecord("CAB-1", "one.bundle", 8, "", ClassIDType.Mesh);
            index.AddRecord("CAB-2", "two.bundle", 10, "", ClassIDType.RenderSettings);
            index.AddRecord("CAB-2", "two.bundle", 2, "Other_Model", ClassIDType.GameObject);
            var handles = index.GetHandles().OrderByDescending(h => h.PathID).ToArray();
            var arena = SceneDiscovery.DiscoverScenesAndExternals(manager, null);
            var explicitHandles = SceneDiscovery.DiscoverScenesAndExternals(null, null, handles);

            Assert.Equal(2, arena.Scenes.Count);
            Assert.Equal(new[] { "First (CAB-1)", "Other (CAB-2)" }, arena.Scenes.Select(s => s.Name));
            Assert.Equal((3, 5), arena.SceneFileStats["CAB-1"]);
            Assert.Equal((1, 0), arena.SceneFileStats["CAB-2"]);
            Assert.Equal(arena.Scenes.Select(s => (s.SceneId, s.Name, s.GameObjectCount, s.RendererCount)),
                explicitHandles.Scenes.Select(s => (s.SceneId, s.Name, s.GameObjectCount, s.RendererCount)));
        }

        [Fact]
        public void SourcePriorityAndDeduplicationAreStableAcrossBuildSettingsBundlesAndCatalogs()
        {
            var metadata = new SceneMetadata();
            metadata.BuildSettingsMappings.Add(("level0", 0, @"Assets\Start.unity", "globalgamemanagers"));
            metadata.BundleScenes.Add(new IndexedSceneRecord { ScenePath = "Assets/Start.unity", Name = "Wrong" });
            metadata.BundleScenes.Add(new IndexedSceneRecord
            {
                ScenePath = "Assets/Bonus.unity", EntrySerializedFileName = "CAB-assets.sharedAssets",
                EntryOriginalPath = "bonus.bundle"
            });
            var catalog = new ParsedAddressablesCatalog();
            catalog.SceneEntries.Add(new CatalogAssetEntry { InternalId = "assets/BONUS.unity" });
            catalog.SceneEntries.Add(new CatalogAssetEntry { InternalId = "Assets/Other.unity", PrimaryKey = "other" });
            var sources = new SceneSourceIndex();
            var result = new ProjectLoadingService.SceneDiscoveryResult();
            using var manager = new AssetsManager();
            manager.ProjectIndex.AddRecord("CAB-primary", "bonus.bundle", 1, "", ClassIDType.RenderSettings);
            sources.Collect(manager, null, metadata, result);
            new SceneCandidateMerger(sources).Merge(metadata, new[] { catalog }, null, result);

            Assert.Equal(new[] { "BuildSettings", "AssetBundle", "Addressables" }, result.Scenes.Select(s => s.SourceKind));
            Assert.Equal(new[] { 1, 2, 3 }, result.Scenes.Select(s => s.SceneId));
            Assert.Equal("Start", result.Scenes[0].Name);
            Assert.Equal("CAB-primary", result.Scenes[1].EntrySerializedFileName);
            Assert.Equal("other", result.Scenes[2].ContainerKey);
        }

        [Fact]
        public void MetadataCollectorKeepsConcurrentSegmentsSeparateFromAnotherManagerAndClearsPerSource()
        {
            using var first = new AssetsManager();
            using var second = new AssetsManager();
            var collector = SceneDiscovery.GetOrCreateSceneMetadataCollector(first);
            Parallel.For(0, 256, i =>
            {
                var item = new SourceFileExternalRecord
                {
                    SourceOriginalPath = "pack.bundle", SourceSerializedFileName = "CAB-a",
                    ExternalIndex = i, ExternalFileName = $"dep{i}.assets"
                };
                collector.AppendFile("pack.bundle", new() { item, item }, null, null, null);
            });
            collector.AppendFile("other.bundle", new()
            {
                new SourceFileExternalRecord { SourceOriginalPath = "other.bundle", SourceSerializedFileName = "CAB-a" }
            }, null, null, null);

            Assert.Equal(257, SceneDiscovery.DiscoverScenesAndExternals(first, null).Externals.Count);
            Assert.Empty(SceneDiscovery.DiscoverScenesAndExternals(second, null).Externals);
            collector.RemoveByOriginalPath(Path.GetFullPath("pack.bundle"));
            Assert.Equal("other.bundle", Assert.Single(SceneDiscovery.DiscoverScenesAndExternals(first, null).Externals).SourceOriginalPath);
            Assert.Same(collector, SceneDiscovery.ResetSceneMetadataCollector(first));
            Assert.Empty(SceneDiscovery.DiscoverScenesAndExternals(first, null).Externals);
        }

        [Fact]
        public void ColdIndexReusesScanAndRethrowsMergeFailureBeforeEnumeration()
        {
            var scan = new ProjectScanResult("input", new[]
            {
                new ScannedFileInfo("a.assets", 16, ProjectFileKind.SerializedFile),
                new ScannedFileInfo("b.assets", 8, ProjectFileKind.SerializedFile)
            });
            Assert.Equal(new[] { "a.assets", "b.assets" }, ProjectIndexInputs.ResolveColdIndexFiles(
                "input", scan, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
            scan.Files.Add(new ScannedFileInfo("a.assets.split0", 12, ProjectFileKind.SerializedFile));
            var failure = new IOException("split source is unreadable");
            Assert.Same(failure, Assert.Throws<IOException>(() => ProjectIndexInputs.ResolveColdIndexFiles(
                "input", scan, _ => throw failure, _ => throw new InvalidOperationException())));
        }

        [Fact]
        public void SavedProjectReloadsSceneExternalsAndProgressAndClearsTheCollector()
        {
            var temp = Directory.CreateTempSubdirectory();
            try
            {
                var folder = temp.CreateSubdirectory("Project").FullName;
                var path = Path.Combine(folder, "level0");
                File.WriteAllBytes(path, SerializedScene());
                var scan = ProjectScanner.ScanFolder(folder);
                using var cache = new SQLiteProjectIndexCache(Path.Combine(temp.FullName, "Cache"));
                using var manager = new AssetsManager { LazyLoading = true, SpecifyUnityVersion = "2022.3.20f1" };
                manager.ProjectIndex.AddRecord("level0", path, 1, "RenderSettings", ClassIDType.RenderSettings);
                var collector = SceneDiscovery.GetOrCreateSceneMetadataCollector(manager);
                collector.AppendFile(path, new()
                {
                    new SourceFileExternalRecord
                    {
                        SourceOriginalPath = path, SourceSerializedFileName = "level0",
                        ExternalIndex = 0, ExternalFileName = "sharedassets0.assets"
                    }
                }, null, null, null);
                var reports = new List<string>();
                ProjectIndexPersistence.SaveIndexCache(cache, manager, folder, scan,
                    showProgressPanel: (update, _) => reports.Add(update.Status));

                var signature = cache.GetFolderSignature(scan);
                Assert.Equal("saving_index", reports.First());
                Assert.Equal("completed", reports.Last());
                Assert.Equal("level0", Assert.Single(cache.GetIndexedScenes(folder, signature)).EntrySerializedFileName);
                Assert.Equal("sharedassets0.assets", Assert.Single(cache.GetSourceFileExternals(folder, signature)).ExternalFileName);
                Assert.Equal("completed", ProjectIndexProgress.TryLoadIndexingProgress(cache, folder, scan)?.Status);
                var loaded = ProjectLoadingService.LoadIndexCache(cache, folder, scan);
                Assert.NotNull(loaded);
                Assert.Equal(ClassIDType.RenderSettings, Assert.Single(loaded).Type);
                Assert.Empty(SceneDiscovery.DiscoverScenesAndExternals(manager, null).Externals);
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }

        [Fact]
        public void TruncatedHeaderDoesNotReplacePreviouslyCollectedExternalMetadataOrLockTheSource()
        {
            using var temp = new TemporaryBundle();
            File.WriteAllBytes(temp.Path, "UnityFS\0"u8.ToArray());
            var collector = new Collector();
            collector.AppendFile(temp.Path, new()
            {
                new SourceFileExternalRecord
                {
                    SourceOriginalPath = temp.Path, SourceSerializedFileName = "CAB-segment",
                    ExternalFileName = "sharedassets0.assets"
                }
            }, null, null, null);

            SceneMetadataReader.TryCollectHeaderExternalsAndScenesFromFile(temp.Path, null, null, collector);
            var metadata = new SceneMetadata();
            metadata.Append(collector);
            Assert.Equal("sharedassets0.assets", Assert.Single(metadata.Externals).ExternalFileName);
            Assert.Empty(metadata.HeuristicScenes);
            using var exclusive = File.Open(temp.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [Fact]
        public void HeaderScanReadsFollowingSegmentsAndReleasesSource()
        {
            using var temp = new TemporaryBundle();
            using (var output = File.Create(temp.Path))
            {
                output.Write(BuildLz4Bundle("CAB-a", SerializedScene()));
                output.Write(BuildLz4Bundle("CAB-b", SerializedScene()));
            }
            var collector = new Collector();
            ProjectLoadingService.TryCollectHeaderExternalsAndScenesFromFile(temp.Path, null, null, collector);
            var metadata = new SceneMetadata();
            metadata.Append(collector);
            Assert.Equal(new[] { "CAB-a", "CAB-b" }, metadata.HeuristicScenes.Select(s => s.EntrySerializedFileName));
            Assert.All(metadata.HeuristicScenes, s => Assert.Equal(temp.Path, s.EntryOriginalPath));
            using var exclusive = File.Open(temp.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [Fact]
        public void UncachedLzmaDirectoryFindsSceneWithoutReadingLargeResourceBlocks()
        {
            using var temp = new TemporaryBundle();
            WriteBundleWithLargeResource(temp.Path, SerializedScene());
            using (var reader = new FileReader(temp.Path))
            using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false,
                lowMemoryThresholdOverride: null, serializedFilesOnly: true, lazyBlockDecompression: true))
            {
                Assert.Equal(1, bundle.DecompressedBlockCount);
                Assert.Single(bundle.fileList);
            }
            var collector = new Collector();
            SceneMetadataReader.TryCollectHeaderExternalsAndScenesFromFile(temp.Path, null, null, collector);
            var result = SceneDiscovery.DiscoverScenesAndExternals(null, null, collectorOverride: collector);
            var scene = Assert.Single(result.Scenes);
            Assert.Equal("CAB-world", scene.EntrySerializedFileName);
            Assert.Equal("SceneBundle", scene.SourceKind);
        }

        private static byte[] SerializedScene() => FormatsAndCliTests.BuildSerializedFileWithObjects(
            "2022.3.20f1", new[] { (1L, (int)ClassIDType.RenderSettings, new byte[4], false) });

        private static void WriteBundleWithLargeResource(string path, byte[] serialized)
        {
            const uint resourceSize = 17 * 1024 * 1024;
            using var info = new MemoryStream();
            info.Write(new byte[16]);
            WriteUInt32BE(info, 2);
            WriteUInt32BE(info, (uint)serialized.Length);
            WriteUInt32BE(info, (uint)serialized.Length);
            info.Write(new byte[2]);
            WriteUInt32BE(info, resourceSize);
            WriteUInt32BE(info, resourceSize);
            info.Write(new byte[2]);
            WriteUInt32BE(info, 2);
            WriteInt64BE(info, 0);
            WriteInt64BE(info, serialized.Length);
            WriteUInt32BE(info, 4);
            info.Write("CAB-world\0"u8);
            WriteInt64BE(info, serialized.Length);
            WriteInt64BE(info, resourceSize);
            WriteUInt32BE(info, 0);
            info.Write("textures.resS\0"u8);
            info.Position = 0;
            using var compressed = new MemoryStream();
            SevenZipHelper.StreamCompress(info, compressed, info.Length);
            using var output = File.Create(path);
            output.Write("UnityFS\0"u8);
            WriteUInt32BE(output, 8);
            output.Write("5.x.x\0"u8);
            output.Write("2022.3.20f1\0"u8);
            var headerSize = (output.Position + 20 + 15) & ~15L;
            var bundleSize = headerSize + compressed.Length + serialized.Length + resourceSize;
            WriteInt64BE(output, bundleSize);
            WriteUInt32BE(output, (uint)compressed.Length);
            WriteUInt32BE(output, (uint)info.Length);
            WriteUInt32BE(output, (uint)CompressionType.Lzma);
            output.Position = headerSize;
            compressed.WriteTo(output);
            output.Write(serialized);
            output.SetLength(bundleSize);
        }

        private sealed class TemporaryBundle : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"test-{Guid.NewGuid():N}.bundle");
            public void Dispose() => File.Delete(Path);
        }
    }
}
