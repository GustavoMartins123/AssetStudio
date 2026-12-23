#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ParserAndLazyMaterializationTests
{
    private const long MiB = 1024L * 1024L;
    private const int FourMiB = 4 * 1024 * 1024;

    [Fact]
    public void MaterializationLevels_HeaderDescriptorNameReferencesAndEssentials_LeaveObjectsUnmaterialized()
    {
        using var workDir = new TempDir("mat-levels");
        var layout = BuildRichMultiClassSerializedFile(
            unityVersion: "2022.3.20f1",
            formatVersion: 22,
            out byte[] fileBytes,
            includeShaderWithoutBaseName: true,
            isTuanjie: false);

        string filePath = Path.Combine(workDir.Root, "rich_scene.assets");
        File.WriteAllBytes(filePath, fileBytes);

        using (var probeReader = new FileReader(filePath))
        {
            probeReader.Position = 0;
            Assert.True(SerializedFile.TryReadFileHeaderOnly(probeReader, out var header, out string unityVersion, out var platform));
            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, header.m_Version);
            Assert.Equal("2022.3.20f1", unityVersion);
            Assert.Equal(BuildTarget.StandaloneWindows64, platform);
            Assert.Equal(0, probeReader.Position);
            Assert.Equal(EndianType.BigEndian, probeReader.Endian);

            Assert.True(SerializedFile.TryReadFileHeaderOnly(probeReader, out var header2, out string unityVersion2, out var platform2, out bool enableTypeTree));
            Assert.Equal(header.m_DataOffset, header2.m_DataOffset);
            Assert.Equal("2022.3.20f1", unityVersion2);
            Assert.Equal(BuildTarget.StandaloneWindows64, platform2);
            Assert.False(enableTypeTree);
            Assert.Equal(0, probeReader.Position);
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(filePath);
        Assert.Single(manager.assetsFileList);
        var sf = manager.assetsFileList[0];
        Assert.Empty(sf.Objects);
        Assert.Empty(sf.ObjectsDic);

        foreach (var objInfo in sf.m_Objects)
        {
            Assert.True(sf.TryGetCompactDescriptor(objInfo.m_PathID, out var desc));
            Assert.Equal(objInfo.m_PathID, desc.PathId);
            Assert.Equal(objInfo.classID, (int)desc.ClassId);
            Assert.Equal(objInfo.byteStart, desc.ByteStart);
            Assert.Equal(objInfo.byteSize, desc.ByteSize);
            Assert.Equal(AssetMaterializationLevel.Location, desc.CurrentLevel);
        }

        Assert.True(sf.TryReadObjectNameSelective(layout.GameObjectPathId, out string goName));
        Assert.Equal("HeroRoot", goName);
        Assert.True(sf.TryReadObjectNameSelective(layout.TexturePathId, out string texName));
        Assert.Equal("AlbedoTex", texName);
        Assert.True(sf.TryReadObjectNameSelective(layout.ShaderPathId, out string shaderName));
        Assert.Equal("Custom/SelectiveLit", shaderName);
        Assert.True(sf.TryReadObjectNameSelective(layout.ResourceManagerPathId, out string rmName));
        Assert.Equal("ResourceManager", rmName);
        Assert.True(sf.TryReadObjectNameSelective(layout.AssetBundlePathId, out string abName));
        Assert.Equal("bundle_hero", abName);
        Assert.True(sf.TryReadObjectNameSelective(layout.TextAssetPathId, out string textName));
        Assert.Equal("HeroConfig", textName);

        using (var sharedReader = sf.reader!.Clone())
        {
            Assert.True(sf.TryReadObjectNameSelective(layout.GameObjectPathId, sharedReader, out string goNameShared));
            Assert.Equal("HeroRoot", goNameShared);
        }

        var refs = new List<SelectiveObjectReference>();
        Assert.True(sf.TryReadObjectReferencesSelective(layout.GameObjectPathId, refs));
        Assert.Contains(new SelectiveObjectReference(0, layout.TransformPathId), refs);

        refs.Clear();
        Assert.True(sf.TryReadObjectReferencesSelective(layout.TransformPathId, refs));
        Assert.Contains(new SelectiveObjectReference(0, layout.GameObjectPathId), refs);
        Assert.Contains(new SelectiveObjectReference(0, layout.ChildTransformPathId), refs);
        Assert.Contains(new SelectiveObjectReference(0, layout.FatherTransformPathId), refs);

        refs.Clear();
        Assert.True(sf.TryReadObjectReferencesSelective(layout.MaterialPathId, refs));
        Assert.Contains(new SelectiveObjectReference(0, layout.ShaderPathId), refs);
        Assert.Contains(new SelectiveObjectReference(0, layout.TexturePathId), refs);

        refs.Clear();
        Assert.True(sf.TryReadObjectReferencesSelective(layout.AssetBundlePathId, refs));
        Assert.Contains(new SelectiveObjectReference(0, layout.TexturePathId), refs);
        Assert.Contains(new SelectiveObjectReference(0, layout.GameObjectPathId), refs);

        refs.Clear();
        Assert.True(sf.TryReadObjectReferencesSelective(layout.ResourceManagerPathId, refs));
        Assert.Contains(new SelectiveObjectReference(0, layout.TextAssetPathId), refs);

        Assert.True(sf.TryReadEssentialFieldsSelective(layout.TexturePathId, out var texFields));
        Assert.Equal(ClassIDType.Texture2D, texFields.ClassId);
        Assert.Equal("AlbedoTex", texFields.Name);
        Assert.Equal(64, texFields.Width);
        Assert.Equal(32, texFields.Height);
        Assert.Equal(TextureFormat.RGBA32, texFields.TextureFormat);
        Assert.Equal(1, texFields.MipCount);
        Assert.Equal(0, texFields.InlineDataSize);
        Assert.True(texFields.HasStreamData);
        Assert.Equal(128L, texFields.StreamOffset);
        Assert.Equal(8192L, texFields.StreamSize);
        Assert.Equal("archive:/CAB-hero/CAB-hero.resS", texFields.StreamPath);

        Assert.True(sf.TryReadEssentialFieldsSelective(layout.AudioClipPathId, out var audioFields));
        Assert.Equal(ClassIDType.AudioClip, audioFields.ClassId);
        Assert.Equal("FootstepSfx", audioFields.Name);
        Assert.Equal(2, audioFields.Channels);
        Assert.Equal(44100, audioFields.Frequency);
        Assert.Equal(1.5f, audioFields.Length, 3);
        Assert.Equal(1, audioFields.AudioFormat);
        Assert.Equal("shared.resource", audioFields.StreamPath);
        Assert.Equal(64L, audioFields.StreamOffset);
        Assert.Equal(4096L, audioFields.StreamSize);

        Assert.True(sf.TryReadEssentialFieldsSelective(layout.MeshPathId, out var meshFields));
        Assert.Equal(ClassIDType.Mesh, meshFields.ClassId);
        Assert.Equal("QuadMesh", meshFields.Name);
        Assert.Equal(1, meshFields.SubMeshCount);
        Assert.Equal(4u, meshFields.VertexCount);

        Assert.True(sf.TryReadEssentialFieldsSelective(layout.MonoBehaviourPathId, out var mbFields));
        Assert.Equal(ClassIDType.MonoBehaviour, mbFields.ClassId);
        Assert.Equal("HeroController", mbFields.Name);
        Assert.Equal(0, mbFields.ScriptFileID);
        Assert.Equal(layout.ScriptPathId, mbFields.ScriptPathID);

        Assert.True(sf.TryReadEssentialFieldsSelective(layout.ShaderPathId, out var shaderFields));
        Assert.Equal(ClassIDType.Shader, shaderFields.ClassId);
        Assert.Equal("Custom/SelectiveLit", shaderFields.Name);

        Assert.Empty(sf.Objects);
        Assert.Empty(sf.ObjectsDic);
        Assert.Equal(0L, manager.MaterializationDecodeCount);
    }

    [Fact]
    public void ZeroObjectDiscoveryIndexingQueryFilterSortCountsAndDuplicates_KeepSerializedFilesEmpty()
    {
        using var workDir = new TempDir("zero-obj");
        string dataDir = Path.Combine(workDir.Root, "project");
        Directory.CreateDirectory(dataDir);

        for (int f = 0; f < 3; f++)
        {
            var assets = new (long PathId, string Name, string Script)[12];
            for (int i = 0; i < assets.Length; i++)
            {
                long pathId = (f + 1) * 1000L + i + 1;
                bool isSharedDup = (f == 0 && i == 0) || (f == 1 && i == 0);
                string assetName = isSharedDup ? "SharedDupText" : (i % 2 == 0 ? $"HeroText_{f}_{i:D2}" : $"PropNote_{f}_{i:D2}");
                string payload = isSharedDup
                    ? "shared-duplicate-payload-body"
                    : $"unique-file-{f}-item-{i}-" + new string('x', f * 37 + i * 11);
                assets[i] = (pathId, assetName, payload);
            }
            File.WriteAllBytes(Path.Combine(dataDir, $"pack_{f}.assets"), SyntheticSerializedFile.BuildTextAssets(assets, out _));
        }

        using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = dataDir };
        manager.LoadFolder(dataDir);

        Assert.Equal(3, manager.assetsFileList.Count);
        Assert.All(manager.assetsFileList, static sf => Assert.Empty(sf.Objects));

        var arena = manager.ProjectIndex.Arena;
        Assert.Equal(36, arena.Count);
        Assert.Equal(36, arena.CountByClass(ClassIDType.TextAsset));
        var classCounts = arena.CountAllClasses();
        Assert.Equal(36, classCounts[ClassIDType.TextAsset]);

        int[] allIndices = Enumerable.Range(0, arena.Count).ToArray();
        int[] filtered = AssetListQuery.FilterArena(
            arena,
            allIndices.AsSpan(),
            classFilter: null,
            selectedTypes: new HashSet<ClassIDType> { ClassIDType.TextAsset },
            filterText: "HeroText",
            CancellationToken.None);
        Assert.Equal(16, filtered.Length);
        AssetListQuery.SortArenaInPlace(arena, filtered, filtered.Length, "Name", descending: true);
        Assert.Equal("HeroText_2_10", arena.GetName(filtered[0]));

        var classItems = AssetListQuery.BuildArenaAssetClassItems(arena);
        Assert.Single(classItems);
        Assert.Equal(36, classItems[0].ObjectCount);

        var search = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = "HeroText_1", MaxResults = 100 },
            manager.ProjectIndex,
            assetsManager: manager);
        Assert.Equal(5, search.Hits.Count);
        Assert.Equal(GlobalSearchIndexSource.ProjectIndex, search.Coverage.IndexSource);

        var dupReport = AssetDuplicateDetector.DetectFromSerializedFiles(
            manager.assetsFileList,
            baseDirectory: dataDir,
            options: new DuplicateDetectionOptions
            {
                DetectExactDuplicates = true,
                DetectStructuralDuplicates = false
            },
            sourceLabel: "lazy-zero-obj");
        Assert.Equal(36, dupReport.TotalAssetsInspected);
        Assert.Equal(1, dupReport.ExactDuplicateGroupCount);
        Assert.Equal(1, dupReport.ExactDuplicateAssetCount);
        Assert.Equal(2, dupReport.ExactGroups[0].MemberCount);

        Assert.All(manager.assetsFileList, static sf =>
        {
            Assert.Empty(sf.Objects);
            Assert.Empty(sf.ObjectsDic);
        });
    }

    [Fact]
    public void Utf8StringPool_PagedSlabsOversizedStringsAndContainerPriorityTrim_RoundtripCleanly()
    {
        var arena = new AssetIndexArena();
        var origin = AssetHandleOrigin.Intern("CAB-slabtest", @"C:\Synthetic\slab.assets", unityVersion: "2022.3.20f1");

        string slabChunkA = BuildPatternString('A', 1_700_000);
        string slabChunkB = BuildPatternString('B', 1_700_000);
        string slabChunkC = BuildPatternString('C', 1_700_000);
        string oversized = BuildPatternString('Z', FourMiB + 512_000);
        const string unicodeName = "Herói_café_日本語_🎮";
        const string unicodeContainer = "assets/characters/herói/nível_01/modelo.prefab";

        int idxA = arena.AddRecord(origin.SerializedFileName, origin.OriginalPath, 1, slabChunkA, ClassIDType.TextAsset, "assets/slab/a");
        int idxB = arena.AddRecord(origin.SerializedFileName, origin.OriginalPath, 2, slabChunkB, ClassIDType.TextAsset, "assets/slab/b");
        int idxC = arena.AddRecord(origin.SerializedFileName, origin.OriginalPath, 3, slabChunkC, ClassIDType.TextAsset, "assets/slab/c");
        int idxOver = arena.AddRecord(origin.SerializedFileName, origin.OriginalPath, 4, oversized, ClassIDType.TextAsset, "assets/slab/over");
        int idxUni = arena.AddRecord(origin.SerializedFileName, origin.OriginalPath, 5, unicodeName, ClassIDType.TextAsset, unicodeContainer);

        Assert.Equal(slabChunkA, arena.GetName(idxA));
        Assert.Equal(slabChunkB, arena.GetName(idxB));
        Assert.Equal(slabChunkC, arena.GetName(idxC));
        Assert.Equal(oversized, arena.GetName(idxOver));
        Assert.Equal(unicodeName, arena.GetName(idxUni));
        Assert.Equal(unicodeContainer, arena.GetContainer(idxUni));

        long estimatedBytes = arena.EstimateMemoryBytes();
        Assert.True(estimatedBytes > 9L * MiB, $"Expected slab estimate > 9 MiB, got {estimatedBytes}.");

        var key = new AssetHandleKey(origin.KeyOriginId, 5);
        Assert.True(arena.ApplyContainer(key, new AssetContainerPath("assets/low", Priority: 1)));
        Assert.Equal("assets/low", arena.GetContainer(idxUni));
        Assert.True(arena.ApplyContainer(key, new AssetContainerPath("assets/mid", Priority: 3)));
        Assert.Equal("assets/mid", arena.GetContainer(idxUni));
        Assert.True(arena.ApplyContainer(key, new AssetContainerPath("assets/lower", Priority: 2)));
        Assert.Equal("assets/mid", arena.GetContainer(idxUni));

        arena.CompleteIndexing();
        arena.TrimExcess();

        Assert.Equal(slabChunkA, arena.GetName(idxA));
        Assert.Equal(oversized, arena.GetName(idxOver));
        Assert.Equal("assets/mid", arena.GetContainer(idxUni));

        // Re-allocates container priority storage safely after CompleteIndexing/TrimExcess released it.
        Assert.True(arena.ApplyContainer(key, new AssetContainerPath("assets/override", Priority: 5)));
        Assert.Equal("assets/override", arena.GetContainer(idxUni));
        Assert.True(arena.ApplyContainer(key, new AssetContainerPath("assets/stale", Priority: 2)));
        Assert.Equal("assets/override", arena.GetContainer(idxUni));
    }

    [Fact]
    public void PersistenceRoundtrip_SqliteAndMmapSidecarAndWindowedMmap_ExactParityWithZeroObjectsMaterialized()
    {
        using var workDir = new TempDir("persist-rt");
        string dataDir = Path.Combine(workDir.Root, "data");
        string cacheDir = Path.Combine(workDir.Root, "cache");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(cacheDir);

        try
        {
            string fileA = Path.Combine(dataDir, "alpha.assets");
            string fileB = Path.Combine(dataDir, "beta.assets");
            File.WriteAllBytes(fileA, SyntheticSerializedFile.BuildTextAssets(
                [
                    (101, "Alpha_Herói", "payload-a1"),
                    (102, "Alpha_Café", "payload-a2"),
                    (103, "Alpha_日本語", "payload-a3")
                ],
                out _));
            File.WriteAllBytes(fileB, SyntheticSerializedFile.BuildTextAssets(
                [
                    (201, "Beta_Mesh", "payload-b1"),
                    (202, "Beta_Tex", "payload-b2")
                ],
                out _));

            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = dataDir };
            manager.LoadFolder(dataDir);
            Assert.Equal(2, manager.assetsFileList.Count);
            Assert.All(manager.assetsFileList, static sf => Assert.Empty(sf.Objects));

            var sourceArena = manager.ProjectIndex.Arena;
            for (int i = 0; i < sourceArena.Count; i++)
            {
                var origin = sourceArena.GetSerializedFileName(i);
                sourceArena.SetContainer(i, origin.Contains("alpha", StringComparison.OrdinalIgnoreCase)
                    ? $"assets/heróis/pack_a/item_{i}.txt"
                    : $"assets/props/pack_b/item_{i}.txt");
            }
            var customOrigin = AssetHandleOrigin.Intern("custom.assets", Path.Combine(dataDir, "custom.assets"), "2022.3.20f1");
            int customIdx = sourceArena.AddRecord(
                customOrigin.SerializedFileName,
                customOrigin.OriginalPath,
                999,
                "CustomUniqueEntry",
                ClassIDType.TextAsset,
                "assets/custom/entry.txt",
                byteStart: 512,
                byteSize: 128,
                customUniqueId: "CUSTOM-UID-999-αβγ");
            Assert.True(customIdx >= 0);

            var expected = SnapshotArenaRows(sourceArena);

            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scan = ProjectScanner.ScanFolder(dataDir);
            string sig = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(dataDir, sig, scan, "2022.3.20f1", sourceArena, preserveSemanticRelations: false, markIndexingCompleted: true));

            var sidecarIndex = new ProjectIndex();
            Assert.True(cache.LoadIndexCacheIntoProjectIndex(dataDir, sig, sidecarIndex, out var sidecarSources));
            Assert.NotNull(sidecarSources);
            AssertRowsEqual(expected, SnapshotArenaRows(sidecarIndex.Arena));

            var sqliteOnlyIndex = new ProjectIndex();
            Assert.True(cache.LoadIndexCacheIntoProjectIndexFromSqliteOnly(dataDir, sig, sqliteOnlyIndex, out var sqliteSources));
            Assert.NotNull(sqliteSources);
            AssertRowsEqual(expected, SnapshotArenaRows(sqliteOnlyIndex.Arena));

            string idxPath = Path.Combine(workDir.Root, "direct_test.idx");
            Assert.True(MmapProjectIndexSidecar.TryStageSidecar(idxPath, sig, SQLiteProjectIndexCache.SemanticSchemaVersion, sourceArena, OperatingSystem.IsLinux(), out string stagedPath));
            Assert.True(MmapProjectIndexSidecar.TryPublishStagedSidecar(stagedPath, idxPath, alreadyValidated: true));

            Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(idxPath, sig, SQLiteProjectIndexCache.SemanticSchemaVersion, out var fullSnap));
            Assert.NotNull(fullSnap);
            using (fullSnap)
            {
                var fullArenaIndex = new ProjectIndex();
                int loaded = fullSnap.PopulateArena(fullArenaIndex, out _);
                Assert.Equal(expected.Count, loaded);
                AssertRowsEqual(expected, SnapshotArenaRows(fullArenaIndex.Arena));

                var alphaOnly = new HashSet<(string SerializedFileName, string OriginalPath)>(
                    expected.Where(r => r.SerializedFileName == "alpha.assets").Select(r => (r.SerializedFileName, r.OriginalPath)).Distinct());
                var filteredIndex = new ProjectIndex();
                int filteredCount = fullSnap.PopulateArenaFiltered(filteredIndex, alphaOnly, out _);
                Assert.Equal(3, filteredCount);
                AssertRowsEqual(
                    expected.Where(r => r.SerializedFileName == "alpha.assets").OrderBy(r => r.UniqueId, StringComparer.Ordinal).ToList(),
                    SnapshotArenaRows(filteredIndex.Arena));
            }

            Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(
                idxPath,
                sig,
                SQLiteProjectIndexCache.SemanticSchemaVersion,
                fullMapThresholdBytes: 1,
                out var windowedSnap,
                windowSizeBytes: 512));
            Assert.NotNull(windowedSnap);
            using (windowedSnap)
            {
                Assert.True(windowedSnap.IsWindowed);
                var winIndex = new ProjectIndex();
                int winLoaded = windowedSnap.PopulateArena(winIndex, out _);
                Assert.Equal(expected.Count, winLoaded);
                AssertRowsEqual(expected, SnapshotArenaRows(winIndex.Arena));

                var betaOnly = new HashSet<(string SerializedFileName, string OriginalPath)>(
                    expected.Where(r => r.SerializedFileName == "beta.assets").Select(r => (r.SerializedFileName, r.OriginalPath)).Distinct());
                var winFilteredIndex = new ProjectIndex();
                int winFilteredCount = windowedSnap.PopulateArenaFiltered(winFilteredIndex, betaOnly, out _);
                Assert.Equal(2, winFilteredCount);
                AssertRowsEqual(
                    expected.Where(r => r.SerializedFileName == "beta.assets").OrderBy(r => r.UniqueId, StringComparer.Ordinal).ToList(),
                    SnapshotArenaRows(winFilteredIndex.Arena));
            }

            Assert.All(manager.assetsFileList, static sf => Assert.Empty(sf.Objects));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void SelectiveScanners_TuanjieGameObject_Unity55Shader_InvalidNames_AndContainerExtraction()
    {
        using var workDir = new TempDir("scanners");

        byte[] tuanjieBytes = BuildStrippedMultiObjectFile(
            "2022.3.2t13",
            22,
            [(ClassIDType.GameObject, 501L, EncodeGameObjectPayload(componentPathIds: [502L], layer: 8, name: "TuanjieHero", isTuanjie: true, hasEditorInfo: true))]);
        string tuanjiePath = Path.Combine(workDir.Root, "tuanjie.assets");
        File.WriteAllBytes(tuanjiePath, tuanjieBytes);

        using (var manager = new AssetsManager { LazyLoading = true })
        {
            manager.LoadFiles(tuanjiePath);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.True(sf.IsTuanjie);
            Assert.True(sf.TryReadObjectNameSelective(501L, out string name));
            Assert.Equal("TuanjieHero", name);

            var objInfo = sf.m_Objects[0];
            using var reader = sf.reader!.Clone();
            var objReader = new ObjectReader(reader, sf, objInfo);
            using var staged = new StagedAssetNames();
            Assert.True(AssetHandle.TryReadObjectNameUtf8(objReader, staged));
            Assert.Equal("TuanjieHero", Encoding.UTF8.GetString(staged.Take()));
            Assert.Empty(sf.Objects);
        }

        byte[] shaderBytes = BuildStrippedMultiObjectFile(
            "2022.3.20f1",
            22,
            [(ClassIDType.Shader, 601L, EncodeShaderPayload(baseName: "", parsedDisplayName: "Custom/HiddenDisplayName"))]);
        string shaderPath = Path.Combine(workDir.Root, "shader.assets");
        File.WriteAllBytes(shaderPath, shaderBytes);

        using (var manager = new AssetsManager { LazyLoading = true })
        {
            manager.LoadFiles(shaderPath);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.True(sf.TryReadObjectNameSelective(601L, out string shaderName));
            Assert.Equal("Custom/HiddenDisplayName", shaderName);
            Assert.True(sf.TryReadEssentialFieldsSelective(601L, out var essentials));
            Assert.Equal("Custom/HiddenDisplayName", essentials.Name);

            using var reader = sf.reader!.Clone();
            var objReader = new ObjectReader(reader, sf, sf.m_Objects[0]);
            using var staged = new StagedAssetNames();
            Assert.True(AssetHandle.TryReadObjectNameUtf8(objReader, staged));
            Assert.Equal("Custom/HiddenDisplayName", Encoding.UTF8.GetString(staged.Take()));
            Assert.Empty(sf.Objects);
        }

        byte[] negativeNameBytes = BuildStrippedMultiObjectFile(
            "2022.3.20f1",
            22,
            [(ClassIDType.TextAsset, 701L, BitConverter.GetBytes(-5))]);
        byte[] truncatedNameBytes = BuildStrippedMultiObjectFile(
            "2022.3.20f1",
            22,
            [(ClassIDType.TextAsset, 702L, [0x20, 0x00, 0x00, 0x00, (byte)'A', (byte)'B'])]);
        string negPath = Path.Combine(workDir.Root, "neg.assets");
        string truncPath = Path.Combine(workDir.Root, "trunc.assets");
        File.WriteAllBytes(negPath, negativeNameBytes);
        File.WriteAllBytes(truncPath, truncatedNameBytes);

        foreach (var (badPath, badPid) in new[] { (negPath, 701L), (truncPath, 702L) })
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(badPath);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.False(sf.TryReadObjectNameSelective(badPid, out _));
            using var reader = sf.reader!.Clone();
            var objReader = new ObjectReader(reader, sf, sf.m_Objects[0]);
            using var staged = new StagedAssetNames();
            Assert.False(AssetHandle.TryReadObjectNameUtf8(objReader, staged));
            Assert.Empty(sf.Objects);
        }

        byte[] containerBytes = BuildStrippedMultiObjectFile(
            "2022.3.20f1",
            22,
            [
                (ClassIDType.AssetBundle, 801L, EncodeAssetBundlePayload("ab_main", preload: [(0, 810L), (0, 811L)], containerPath: "assets/ui/panel.prefab", primary: (0, 810L), preloadIndex: 0, preloadSize: 2, mainAsset: (0, 810L))),
                (ClassIDType.ResourceManager, 802L, EncodeResourceManagerPayload([("ui/font", 0, 812L)]))
            ]);
        string containerPath = Path.Combine(workDir.Root, "containers.assets");
        File.WriteAllBytes(containerPath, containerBytes);

        using (var manager = new AssetsManager { LazyLoading = true })
        {
            manager.LoadFiles(containerPath);
            var sf = Assert.Single(manager.assetsFileList);
            using var reader = sf.reader!.Clone();

            List<AssetContainerReference>? abContainers = null;
            var abReader = new ObjectReader(reader, sf, sf.m_Objects.First(o => o.m_PathID == 801L));
            Assert.True(SerializedFile.TryReadContainerReferencesSelective(abReader, out string? abName, ref abContainers));
            Assert.Equal("ab_main", abName);
            Assert.NotNull(abContainers);
            Assert.Contains(abContainers!, c => c.IsPrimary && c.Pointer.m_PathID == 810L && c.Path == "assets/ui/panel.prefab");
            Assert.Contains(abContainers!, c => !c.IsPrimary && c.Pointer.m_PathID == 811L && c.Path == "assets/ui/panel.prefab");

            List<AssetContainerReference>? rmContainers = null;
            var rmReader = new ObjectReader(reader, sf, sf.m_Objects.First(o => o.m_PathID == 802L));
            Assert.True(SerializedFile.TryReadContainerReferencesSelective(rmReader, out string? rmName, ref rmContainers));
            Assert.Equal("ResourceManager", rmName);
            Assert.NotNull(rmContainers);
            Assert.Contains(rmContainers!, c => c.IsPrimary && c.Pointer.m_PathID == 812L && c.Path == "ui/font");
            Assert.Empty(sf.Objects);
        }
    }

    [Fact]
    public async Task SingleFlightMaterialization_ConcurrentDistinctHandlesAndPPtr_DecodesOnce()
    {
        using var workDir = new TempDir("single-flight");
        string filePath = Path.Combine(workDir.Root, "shared.assets");
        byte[] fileBytes = SyntheticSerializedFile.BuildTextAssets([(4242L, "SharedText", "hello-single-flight")], out var objs);
        File.WriteAllBytes(filePath, fileBytes);

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(filePath);
        var sf = Assert.Single(manager.assetsFileList);
        var origin = AssetHandleOrigin.Intern(sf);

        using var gateState = new ReadGateState();
        var originalReader = sf.reader;
        var gatedReader = new FileReader(filePath, new GatedReadStream(fileBytes, gateState))
        {
            Endian = originalReader.Endian,
            FileType = originalReader.FileType
        };
        sf.reader = gatedReader;
        originalReader.Dispose();
        gateState.Arm();

        var distinctHandles = Enumerable.Range(0, 8)
            .Select(_ => AssetHandle.CreateCanonical(
                origin,
                4242L,
                "SharedText",
                ClassIDType.TextAsset,
                container: null,
                byteStart: sf.m_Objects[0].byteStart,
                byteSize: objs[0].Size,
                sourceFile: sf))
            .ToArray();
        var pptr = new PPtr<TextAsset>(0, 4242L, sf);

        const int totalThreads = 12;
        var results = new Object?[totalThreads];
        var tasks = new Task[totalThreads];

        try
        {
            tasks[0] = Task.Run(() =>
            {
                results[0] = manager.ResolveHandle(distinctHandles[0]);
            });

            Assert.True(gateState.FirstReadEntered.Wait(TimeSpan.FromSeconds(5)), "Owner decode did not enter gated read.");

            for (int i = 1; i < totalThreads; i++)
            {
                int slot = i;
                tasks[i] = Task.Run(() =>
                {
                    if (slot < 8)
                    {
                        results[slot] = manager.ResolveHandle(distinctHandles[slot]);
                    }
                    else
                    {
                        Assert.True(pptr.TryGet(out var resolved));
                        results[slot] = resolved;
                    }
                });
            }

            Assert.True(
                SpinWait.SpinUntil(() => manager.CoalescedMaterializationCount >= 1L, TimeSpan.FromSeconds(5)),
                "No concurrent waiter coalesced on the active single-flight materialization.");
        }
        finally
        {
            gateState.AllowFirstReadToContinue.Set();
            var startedTasks = tasks.Where(static t => t != null).ToArray();
            if (startedTasks.Length > 0)
            {
                await Task.WhenAll(startedTasks);
            }
        }

        var first = results[0];
        Assert.NotNull(first);
        for (int i = 1; i < totalThreads; i++)
        {
            Assert.Same(first, results[i]);
        }

        Assert.Equal(1L, manager.MaterializationDecodeCount);
        Assert.True(manager.CoalescedMaterializationCount >= 1L, $"Expected coalesced count >= 1, got {manager.CoalescedMaterializationCount}.");
    }

    [Fact]
    public void PPtrTryGetObjectFromLoadedFiles_SamePathIdAcrossFiles_MaterializesOnlyWinner()
    {
        using var workDir = new TempDir("pptr-winner");
        string winnerDir = Path.Combine(workDir.Root, "same");
        string loserDir = Path.Combine(workDir.Root, "other");
        Directory.CreateDirectory(winnerDir);
        Directory.CreateDirectory(loserDir);

        string referrerPath = Path.Combine(winnerDir, "hero_ref.assets");
        string winnerPath = Path.Combine(winnerDir, "hero_ref_shared.assets");
        string loserPath = Path.Combine(loserDir, "unrelated.assets");

        File.WriteAllBytes(referrerPath, SyntheticSerializedFile.BuildTextAssets([(1L, "Referrer", "ref")], out _));
        File.WriteAllBytes(winnerPath, SyntheticSerializedFile.BuildTextAssets([(777L, "WinnerPayload", "win")], out _));
        File.WriteAllBytes(loserPath, SyntheticSerializedFile.BuildTextAssets([(777L, "LoserPayload", "lose")], out _));

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(referrerPath, loserPath, winnerPath);
        Assert.Equal(3, manager.assetsFileList.Count);
        var refFile = manager.assetsFileList.Single(f => f.originalPath == referrerPath);
        var winnerFile = manager.assetsFileList.Single(f => f.originalPath == winnerPath);
        var loserFile = manager.assetsFileList.Single(f => f.originalPath == loserPath);

        // No m_Externals entries forces PPtr<TextAsset>.TryGet through TryGetObjectFromLoadedFiles scoring.
        var pptr = new PPtr<TextAsset>(fileID: 1, pathID: 777L, refFile);
        Assert.True(pptr.TryGet(out var resolved));
        Assert.NotNull(resolved);
        Assert.Equal("WinnerPayload", resolved!.m_Name);
        Assert.Single(winnerFile.Objects);
        Assert.Empty(loserFile.Objects);
        Assert.Empty(refFile.Objects);
    }

    [Fact]
    public async Task EvictionAndRematerialization_ReleasesWeakReference_PreservesMetadata_AndHandlesConcurrencyStress()
    {
        using var workDir = new TempDir("evict-remat");
        var layout = BuildRichMultiClassSerializedFile(
            unityVersion: "2022.3.20f1",
            formatVersion: 22,
            out byte[] fileBytes,
            includeShaderWithoutBaseName: false,
            isTuanjie: false,
            externals: ["archive:/CAB-ext/shared_ext.assets"]);
        string filePath = Path.Combine(workDir.Root, "evict_scene.assets");
        File.WriteAllBytes(filePath, fileBytes);

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(filePath);
        var sf = Assert.Single(manager.assetsFileList);
        var textHandle = manager.ProjectIndex.GetHandle(sf, layout.TextAssetPathId)!;
        var meshHandle = manager.ProjectIndex.GetHandle(sf, layout.MeshPathId)!;
        Assert.NotNull(textHandle);
        Assert.NotNull(meshHandle);
        var textKey = new AssetHandleKey(AssetHandleOrigin.Intern(sf).KeyOriginId, layout.TextAssetPathId);
        Assert.True(manager.ProjectIndex.TryGetIndex(textKey, out int textArenaIndex));
        manager.ProjectIndex.Arena.SetContainer(textArenaIndex, "assets/data/hero_config.txt");

        var originalType = sf.m_Objects.First(o => o.m_PathID == layout.TextAssetPathId).serializedType;
        var weakRef = MaterializeAndCaptureWeakRef(manager, textHandle, out string expectedName);
        Assert.Equal("HeroConfig", expectedName);
        Assert.True(manager.LruCache.Count >= 1);

        manager.LruCache.MaxByteBudget = 1;
        manager.LruCache.EvictToBudget(keepAtLeastOne: false);
        Assert.Empty(sf.Objects);
        Assert.Null(textHandle.RealObject);

        bool collected = WaitForWeakRefCollection(weakRef);
        Assert.True(collected, "Evicted object should be eligible for GC collection.");

        manager.LruCache.MaxByteBudget = AssetsManager.AssetLruCache.DefaultMaxByteBudget;
        var rematerialized = manager.ResolveHandle(textHandle);
        Assert.NotNull(rematerialized);
        Assert.Equal(layout.TextAssetPathId, rematerialized!.m_PathID);
        Assert.Equal(ClassIDType.TextAsset, rematerialized.type);
        Assert.Equal("HeroConfig", Assert.IsType<TextAsset>(rematerialized).m_Name);
        Assert.Equal("assets/data/hero_config.txt", textHandle.Container);
        Assert.Single(sf.m_Externals);
        Assert.Equal("archive:/CAB-ext/shared_ext.assets", sf.m_Externals[0].pathName);
        Assert.Same(originalType, rematerialized.serializedType);

        var pptr = new PPtr<TextAsset>(0, layout.TextAssetPathId, sf);
        manager.LruCache.EvictCount(10);
        Assert.Empty(sf.Objects);
        Assert.True(pptr.TryGet(out var viaPPtr));
        Assert.Equal("HeroConfig", viaPPtr!.m_Name);

        // Concurrent ResolveHandle vs EvictCount/TrimUnpinnedToFraction stress.
        var stressHandles = new[] { textHandle, meshHandle };
        var exceptions = new List<Exception>();
        object exLock = new();
        using var stop = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 60; i++)
                {
                    var h = stressHandles[(i + t) & 1];
                    var obj = manager.ResolveHandle(h);
                    if (obj != null)
                    {
                        Assert.Equal(h.PathID, obj.m_PathID);
                        if (obj is Mesh mesh)
                        {
                            Assert.NotNull(mesh.m_VertexData);
                            Assert.Equal(4u, mesh.m_VertexData!.m_VertexCount);
                            Assert.Single(mesh.m_SubMeshes);
                        }
                        else if (obj is TextAsset ta)
                        {
                            Assert.Equal("HeroConfig", ta.m_Name);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lock (exLock) exceptions.Add(ex);
            }
        })).ToArray();

        var evictor = Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    manager.LruCache.EvictCount(2);
                    manager.LruCache.TrimUnpinnedToFraction(0.25);
                    Thread.Yield();
                }
            }
            catch (Exception ex)
            {
                lock (exLock) exceptions.Add(ex);
            }
        });

        await Task.WhenAll(readers);
        stop.Cancel();
        await evictor;
        Assert.Empty(exceptions);

        // Verify ClearMaterializedObjects synchronizes SerializedFile, LruCache, and Arena._realObjectsByIndex.
        Assert.NotNull(manager.ResolveHandle(textHandle));
        Assert.NotNull(manager.ResolveHandle(meshHandle));
        Assert.True(manager.LruCache.Count > 0);
        int cleared = sf.ClearMaterializedObjects();
        Assert.True(cleared > 0);
        Assert.Empty(sf.Objects);
        Assert.Equal(0, manager.LruCache.Count);
        Assert.Null(textHandle.RealObject);
        Assert.Null(meshHandle.RealObject);
        Assert.NotNull(manager.ResolveHandle(textHandle));
    }

    [Fact]
    public void FormatCompatibility_RealCorpusAndSyntheticFormats_LazyLoadPoolEvictAndRematerialize()
    {
        using var workDir = new TempDir("fmt-compat");

        string[] realFixtures =
        [
            "2022.3/player-mono/sharedassets0.assets",
            "6000.5/fixture/StandaloneWindows64/lz4/fixture",
            "6000.7/fixture/StandaloneWindows64/lz4/fixture",
            "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"
        ];

        foreach (var rel in realFixtures)
        {
            string fullPath = UnityFixtureCorpus.File(rel);
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(fullPath);
            Assert.NotEmpty(manager.assetsFileList);
            Assert.All(manager.assetsFileList, static sf => Assert.Empty(sf.Objects));

            var sfWithObj = manager.assetsFileList.First(f => f.m_Objects.Count > 0);
            var targetInfo = sfWithObj.m_Objects.FirstOrDefault(o => o.classID is (int)ClassIDType.TextAsset or (int)ClassIDType.GameObject or (int)ClassIDType.Material)
                ?? sfWithObj.m_Objects[0];
            Assert.True(sfWithObj.TryGetCompactDescriptor(targetInfo.m_PathID, out var desc));
            Assert.Equal(targetInfo.m_PathID, desc.PathId);
            Assert.Equal(AssetMaterializationLevel.Location, desc.CurrentLevel);

            var handle = manager.ProjectIndex.GetHandle(sfWithObj, targetInfo.m_PathID);
            Assert.NotNull(handle);
            var obj1 = manager.ResolveHandle(handle);
            Assert.NotNull(obj1);
            var savedType = obj1!.type;
            var savedSerializedType = obj1.serializedType;

            manager.LruCache.EvictCount(int.MaxValue);
            Assert.Empty(sfWithObj.Objects);

            var obj2 = manager.ResolveHandle(handle);
            Assert.NotNull(obj2);
            Assert.Equal(targetInfo.m_PathID, obj2!.m_PathID);
            Assert.Equal(savedType, obj2.type);
            Assert.Same(savedSerializedType, obj2.serializedType);
        }

        // Synthetic stripped + external TypeTree schema.
        var customHash = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        byte[] strippedWithHash = SyntheticSerializedFile.BuildStrippedNativeObjects(
            (int)ClassIDType.TextAsset,
            customHash,
            [(10L, EncodeTextAssetPayload("SchemaText", "schema-body"))],
            out _);
        string strippedPath = Path.Combine(workDir.Root, "stripped_ext.assets");
        File.WriteAllBytes(strippedPath, strippedWithHash);

        using (var manager = new AssetsManager { LazyLoading = true })
        {
            var tree = BuildTextAssetTypeTree();
            manager.TypeTreeStore.AddExternalSchemas([
                new ExternalTypeTreeEntry((int)ClassIDType.TextAsset, tree, typeHash: customHash)
            ]);
            manager.LoadFiles(strippedPath);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.Empty(sf.Objects);
            var handle = manager.ProjectIndex.GetHandle(sf, 10L)!;
            var ta = Assert.IsType<TextAsset>(manager.ResolveHandle(handle));
            Assert.Equal("SchemaText", ta.m_Name);
            sf.ClearMaterializedObjects();
            Assert.Empty(sf.Objects);
            Assert.Equal("SchemaText", Assert.IsType<TextAsset>(manager.ResolveHandle(handle)).m_Name);
        }

        // Synthetic v23 TTHM, v26 SharedTypeTrees, v28 SharedTypeTrees, Tuanjie v22, and historical < v14 (format 9).
        var textTree = BuildTextAssetTypeTree();
        var v23a = BuildModernTypeTreeTextAssetFile(23, "2023.2.10f1", textTree, "V23_A", "body-23a");
        var v23b = BuildModernTypeTreeTextAssetFile(23, "2023.2.10f1", textTree, "V23_B", "body-23b");
        var v26 = BuildModernTypeTreeTextAssetFile(26, "6000.7.0a1", textTree, "V26_Asset", "body-26");
        var v28 = BuildModernTypeTreeTextAssetFile(28, "7000.0.0a22", textTree, "V28_Asset", "body-28");
        var tuanjie = BuildStrippedMultiObjectFile("2022.3.2t13", 22, [(ClassIDType.TextAsset, 55L, EncodeTextAssetPayload("TuanjieText", "tj-body"))]);
        var legacyV9 = BuildLegacyFormat9TextAssetFile("4.7.2f1", 12, "LegacyV9", "old-body");

        var synthSpecs = new (string FileName, byte[] Bytes, long PathId, string ExpectedName, bool ExpectTuanjie)[]
        {
            ("v23_a.assets", v23a, 1L, "V23_A", false),
            ("v23_b.assets", v23b, 1L, "V23_B", false),
            ("v26.assets", v26, 1L, "V26_Asset", false),
            ("v28.assets", v28, 1L, "V28_Asset", false),
            ("tuanjie_txt.assets", tuanjie, 55L, "TuanjieText", true),
            ("legacy_v9.assets", legacyV9, 12L, "LegacyV9", false)
        };

        using (var manager = new AssetsManager { LazyLoading = true })
        {
            var paths = synthSpecs.Select(s =>
            {
                string p = Path.Combine(workDir.Root, s.FileName);
                File.WriteAllBytes(p, s.Bytes);
                return p;
            }).ToArray();

            manager.LoadFiles(paths);
            Assert.Equal(synthSpecs.Length, manager.assetsFileList.Count);
            Assert.True(manager.TypeTreePool.CacheHits >= 1, $"Expected canonical TypeTree pool hits >= 1, got {manager.TypeTreePool.CacheHits}.");

            foreach (var spec in synthSpecs)
            {
                string fullPath = Path.Combine(workDir.Root, spec.FileName);
                var sf = manager.assetsFileList.Single(f => f.originalPath == fullPath);
                Assert.Equal(spec.ExpectTuanjie, sf.IsTuanjie);
                Assert.Empty(sf.Objects);
                Assert.True(sf.TryGetCompactDescriptor(spec.PathId, out var desc));
                Assert.Equal(ClassIDType.TextAsset, desc.ClassId);
                Assert.Equal(AssetMaterializationLevel.Location, desc.CurrentLevel);

                var handle = manager.ProjectIndex.GetHandle(sf, spec.PathId)!;
                var obj1 = Assert.IsType<TextAsset>(manager.ResolveHandle(handle));
                Assert.Equal(spec.ExpectedName, obj1.m_Name);

                sf.ClearMaterializedObjects();
                Assert.Empty(sf.Objects);

                var obj2 = Assert.IsType<TextAsset>(manager.ResolveHandle(handle));
                Assert.Equal(spec.ExpectedName, obj2.m_Name);
            }
        }
    }

    [Fact]
    public async Task ResourceReader_ConcurrentDisjointAndOverlappingReads_BitExact()
    {
        using var workDir = new TempDir("res-reader-conc");
        const int totalLength = 2 * 1024 * 1024;
        byte[] source = new byte[totalLength];
        new Random(1337).NextBytes(source);
        string resPath = Path.Combine(workDir.Root, "shared.resS");
        File.WriteAllBytes(resPath, source);

        using var fs = new FileStream(resPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var binaryReader = new BinaryReader(fs);
        var reader = new ResourceReader(binaryReader, offset: 0, size: totalLength);

        var ranges = new (long Offset, int Length)[]
        {
            (0, 128 * 1024),
            (64 * 1024, 192 * 1024),
            (256 * 1024, 128 * 1024),
            (512 * 1024, 256 * 1024),
            (600 * 1024, 200 * 1024),
            (1024 * 1024, 128 * 1024),
            (1500 * 1024, 256 * 1024),
            (1600 * 1024, 256 * 1024)
        };

        using var barrier = new Barrier(ranges.Length);
        var tasks = ranges.Select((range, idx) => Task.Run(() =>
        {
            byte[] buf = new byte[range.Length];
            barrier.SignalAndWait();
            for (int iter = 0; iter < 12; iter++)
            {
                reader.ReadSegment(range.Offset, buf, 0, range.Length);
                Assert.True(buf.AsSpan().SequenceEqual(source.AsSpan((int)range.Offset, range.Length)),
                    $"Mismatch on thread {idx} iteration {iter} at offset {range.Offset}.");
            }
        })).ToArray();

        await Task.WhenAll(tasks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Object> MaterializeAndCaptureWeakRef(AssetsManager manager, AssetHandle handle, out string name)
    {
        var obj = manager.ResolveHandle(handle);
        Assert.NotNull(obj);
        name = Assert.IsType<TextAsset>(obj).m_Name;
        return new WeakReference<Object>(obj!);
    }

    private sealed class ReadGateState : IDisposable
    {
        public readonly ManualResetEventSlim FirstReadEntered = new(false);
        public readonly ManualResetEventSlim AllowFirstReadToContinue = new(false);
        private int _armed;
        public int ReadGateUsed;

        public bool IsArmed => Volatile.Read(ref _armed) != 0;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public void Dispose()
        {
            AllowFirstReadToContinue.Set();
            FirstReadEntered.Dispose();
            AllowFirstReadToContinue.Dispose();
        }
    }

    private sealed class GatedReadStream(byte[] data, ReadGateState state) : Stream, IIndependentPositionStream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public Stream CloneWithIndependentPosition() => new GatedReadStream(data, state);

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (state.IsArmed && Interlocked.CompareExchange(ref state.ReadGateUsed, 1, 0) == 0)
            {
                state.FirstReadEntered.Set();
                state.AllowFirstReadToContinue.Wait(TimeSpan.FromSeconds(5));
            }

            if (_position >= data.Length || buffer.IsEmpty)
            {
                return 0;
            }

            int available = (int)Math.Min(buffer.Length, data.Length - _position);
            data.AsSpan((int)_position, available).CopyTo(buffer);
            _position += available;
            return available;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => data.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0)
            {
                throw new IOException("Attempted to seek before the beginning of the stream.");
            }
            _position = next;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static bool WaitForWeakRefCollection(WeakReference<Object> weakRef)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!weakRef.TryGetTarget(out _))
            {
                return true;
            }
            Thread.Sleep(5);
        }
        return !weakRef.TryGetTarget(out _);
    }

    private static string BuildPatternString(char seed, int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = (char)('a' + ((seed - 'a' + i) % 26));
        }
        return new string(chars);
    }

    private readonly record struct ArenaRowSnapshot(
        string UniqueId,
        long PathId,
        long ByteStart,
        long ByteSize,
        ClassIDType ClassId,
        string Name,
        string Container,
        string SerializedFileName,
        string OriginalPath);

    private static List<ArenaRowSnapshot> SnapshotArenaRows(AssetIndexArena arena)
    {
        var rows = new List<ArenaRowSnapshot>(arena.Count);
        for (int i = 0; i < arena.Count; i++)
        {
            rows.Add(new ArenaRowSnapshot(
                arena.GetUniqueId(i),
                arena.GetPathId(i),
                arena.GetByteStart(i),
                arena.GetByteSize(i),
                arena.GetType(i),
                arena.GetName(i),
                arena.GetContainer(i),
                arena.GetSerializedFileName(i),
                arena.GetOriginalPath(i)));
        }
        rows.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.UniqueId, b.UniqueId));
        return rows;
    }

    private static void AssertRowsEqual(List<ArenaRowSnapshot> expected, List<ArenaRowSnapshot> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }

    private sealed record RichFileLayout(
        long GameObjectPathId,
        long TransformPathId,
        long ChildTransformPathId,
        long FatherTransformPathId,
        long MaterialPathId,
        long ShaderPathId,
        long TexturePathId,
        long AudioClipPathId,
        long MeshPathId,
        long MonoBehaviourPathId,
        long ScriptPathId,
        long AssetBundlePathId,
        long ResourceManagerPathId,
        long TextAssetPathId);

    private static RichFileLayout BuildRichMultiClassSerializedFile(
        string unityVersion,
        uint formatVersion,
        out byte[] fileBytes,
        bool includeShaderWithoutBaseName,
        bool isTuanjie,
        string[]? externals = null)
    {
        const long goId = 10;
        const long tfId = 11;
        const long childTfId = 12;
        const long fatherTfId = 13;
        const long matId = 14;
        const long shaderId = 15;
        const long texId = 16;
        const long audioId = 17;
        const long meshId = 18;
        const long mbId = 19;
        const long scriptId = 20;
        const long abId = 21;
        const long rmId = 22;
        const long textId = 23;

        var objects = new (ClassIDType ClassId, long PathId, byte[] Data)[]
        {
            (ClassIDType.GameObject, goId, EncodeGameObjectPayload([tfId], layer: 0, "HeroRoot", isTuanjie, hasEditorInfo: isTuanjie)),
            (ClassIDType.Transform, tfId, EncodeTransformPayload(goId, [childTfId], fatherTfId)),
            (ClassIDType.Transform, childTfId, EncodeTransformPayload(goId, [], tfId)),
            (ClassIDType.Transform, fatherTfId, EncodeTransformPayload(goId, [], 0)),
            (ClassIDType.Material, matId, EncodeMaterialPayload("HeroMat", shaderId, texId)),
            (ClassIDType.Shader, shaderId, EncodeShaderPayload(includeShaderWithoutBaseName ? "" : "Custom/SelectiveLit", "Custom/SelectiveLit")),
            (ClassIDType.Texture2D, texId, EncodeTexture2DPayload("AlbedoTex", 64, 32, TextureFormat.RGBA32, mipCount: 1, streamOffset: 128, streamSize: 8192, streamPath: "archive:/CAB-hero/CAB-hero.resS")),
            (ClassIDType.AudioClip, audioId, EncodeAudioClipPayload("FootstepSfx", channels: 2, frequency: 44100, length: 1.5f, format: 1, streamPath: "shared.resource", streamOffset: 64, streamSize: 4096)),
            (ClassIDType.Mesh, meshId, EncodeMeshPayload("QuadMesh", vertexCount: 4)),
            (ClassIDType.MonoBehaviour, mbId, EncodeMonoBehaviourPayload(goId, enabled: 1, scriptFileId: 0, scriptPathId: scriptId, name: "HeroController")),
            (ClassIDType.MonoScript, scriptId, EncodeTextAssetPayload("HeroController", "ns")),
            (ClassIDType.AssetBundle, abId, EncodeAssetBundlePayload("bundle_hero", [(0, texId), (0, goId)], "assets/hero/main.prefab", (0, goId), preloadIndex: 0, preloadSize: 2, mainAsset: (0, goId))),
            (ClassIDType.ResourceManager, rmId, EncodeResourceManagerPayload([("data/hero", 0, textId)])),
            (ClassIDType.TextAsset, textId, EncodeTextAssetPayload("HeroConfig", "speed=10"))
        };

        fileBytes = BuildStrippedMultiObjectFile(unityVersion, formatVersion, objects, externals);
        return new RichFileLayout(goId, tfId, childTfId, fatherTfId, matId, shaderId, texId, audioId, meshId, mbId, scriptId, abId, rmId, textId);
    }

    private static byte[] BuildStrippedMultiObjectFile(
        string unityVersion,
        uint formatVersion,
        (ClassIDType ClassId, long PathId, byte[] Data)[] objects,
        string[]? externals = null)
    {
        const int headerSize = 48;
        var uniqueTypes = objects.Select(o => (int)o.ClassId).Distinct().ToList();
        var typeIndexByClass = uniqueTypes.Select((cid, idx) => (cid, idx)).ToDictionary(p => p.cid, p => p.idx);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(false);

        bw.Write(uniqueTypes.Count);
        foreach (int cid in uniqueTypes)
        {
            bw.Write(cid);
            bw.Write(false);
            bw.Write((short)-1);
            if (cid == (int)ClassIDType.MonoBehaviour)
            {
                bw.Write(new byte[16]);
            }
            bw.Write(new byte[16]);
        }

        bw.Write(objects.Length);
        long start = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Data.Length);
            bw.Write(typeIndexByClass[(int)objects[i].ClassId]);
            start += (objects[i].Data.Length + 7L) & ~7L;
        }

        bw.Write(0); // script types
        int extCount = externals?.Length ?? 0;
        bw.Write(extCount);
        if (externals != null)
        {
            foreach (string ext in externals)
            {
                bw.Write(Encoding.ASCII.GetBytes("\0")); // tempEmpty
                bw.Write(new byte[16]); // guid
                bw.Write(0); // type
                bw.Write(Encoding.UTF8.GetBytes(ext + "\0"));
            }
        }
        bw.Write(0); // ref types
        bw.Write((byte)0); // user info
        bw.Flush();

        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0) bw.Write((byte)0);
        long dataOffset = ms.Position;

        foreach (var obj in objects)
        {
            bw.Write(obj.Data);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
        }
        bw.Flush();

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), formatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static byte[] BuildModernTypeTreeTextAssetFile(uint formatVersion, string unityVersion, TypeTree tree, string name, string body)
    {
        byte[] payload = EncodeTextAssetPayload(name, body);
        using var meta = new MemoryStream();
        using var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(true);
        bw.Write(1);
        bw.Write((int)ClassIDType.TextAsset);
        bw.Write(false);
        bw.Write((short)-1);
        bw.Write(new byte[16]); // m_OldTypeHash
        if (formatVersion is 23 or 26 or 28)
        {
            bw.Write(new byte[16]); // m_TypeTreeHash
            using var tthm = new MemoryStream();
            using var tw = new BinaryWriter(tthm, Encoding.UTF8, leaveOpen: true);
            tw.Write(0x7474686Du);
            tw.Write(formatVersion == 23 ? 23u : (formatVersion == 26 ? 33u : 35u));
            WriteTypeTreeBlob(tthm, tree);
            if (formatVersion is 26 or 28)
            {
                tw.Write(0); // shared hash count
            }
            tw.Flush();
            byte[] block = tthm.ToArray();
            bw.Write((uint)block.Length);
            bw.Write(block);
        }
        else
        {
            WriteTypeTreeBlob(meta, tree);
        }
        bw.Write(0); // typeDependencies

        bw.Write(1); // objects
        while (meta.Position % 4 != 0) bw.Write((byte)0);
        bw.Write(1L);
        bw.Write(0L);
        bw.Write((uint)payload.Length);
        bw.Write(0);
        bw.Write(0); // script types
        bw.Write(0); // externals
        bw.Write(0); // ref types
        if (formatVersion is 26 or 28)
        {
            bw.Write(0); // sharedTypeTrees
        }
        bw.Write((byte)0); // user info
        bw.Flush();

        byte[] metaBytes = meta.ToArray();
        const int headerSize = 48;
        long dataOffset = (headerSize + metaBytes.Length + 15L) & ~15L;
        byte[] result = new byte[dataOffset + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), formatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20), (uint)metaBytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(24), result.Length);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(32), dataOffset);
        metaBytes.CopyTo(result, headerSize);
        payload.CopyTo(result, dataOffset);
        return result;
    }

    private static byte[] BuildLegacyFormat9TextAssetFile(string unityVersion, int pathId, string name, string body)
    {
        byte[] payload = EncodeTextAssetPayload(name, body);
        using var meta = new MemoryStream();
        using var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(0); // typeCount
        bw.Write(0); // bigIDEnabled
        bw.Write(1); // objectCount
        bw.Write(pathId);
        bw.Write(0u); // byteStart
        bw.Write((uint)payload.Length);
        bw.Write((int)ClassIDType.TextAsset); // typeID
        bw.Write((ushort)ClassIDType.TextAsset); // classID
        bw.Write((ushort)0); // isDestroyed
        bw.Write(0); // externals
        bw.Write((byte)0); // userInformation
        bw.Flush();

        byte[] metaBytes = meta.ToArray();
        const int headerSize = 20;
        uint dataOffset = (uint)((headerSize + metaBytes.Length + 15) & ~15);
        byte[] result = new byte[dataOffset + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0), (uint)metaBytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), (uint)result.Length);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), 9u);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12), dataOffset);
        result[16] = 0; // little endian
        metaBytes.CopyTo(result, headerSize);
        payload.CopyTo(result, (int)dataOffset);
        return result;
    }

    private static TypeTree BuildTextAssetTypeTree()
    {
        return new TypeTree
        {
            m_Nodes =
            [
                new TypeTreeNode { m_Level = 0, m_Type = "TextAsset", m_Name = "Base", m_ByteSize = -1 },
                new TypeTreeNode { m_Level = 1, m_Type = "string", m_Name = "m_Name", m_ByteSize = -1 },
                new TypeTreeNode { m_Level = 2, m_Type = "Array", m_Name = "Array", m_ByteSize = -1, m_TypeFlags = 1, m_MetaFlag = 0x4000 },
                new TypeTreeNode { m_Level = 3, m_Type = "int", m_Name = "size", m_ByteSize = 4 },
                new TypeTreeNode { m_Level = 3, m_Type = "char", m_Name = "data", m_ByteSize = 1 },
                new TypeTreeNode { m_Level = 1, m_Type = "string", m_Name = "m_Script", m_ByteSize = -1 },
                new TypeTreeNode { m_Level = 2, m_Type = "Array", m_Name = "Array", m_ByteSize = -1, m_TypeFlags = 1, m_MetaFlag = 0x4000 },
                new TypeTreeNode { m_Level = 3, m_Type = "int", m_Name = "size", m_ByteSize = 4 },
                new TypeTreeNode { m_Level = 3, m_Type = "char", m_Name = "data", m_ByteSize = 1 }
            ]
        };
    }

    private static void WriteTypeTreeBlob(MemoryStream ms, TypeTree tree)
    {
        var nodes = tree.m_Nodes;
        var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strBuf = new MemoryStream();
        uint Intern(string s)
        {
            if (offsets.TryGetValue(s, out uint off)) return off;
            off = (uint)strBuf.Position;
            strBuf.Write(Encoding.UTF8.GetBytes(s));
            strBuf.WriteByte(0);
            offsets[s] = off;
            return off;
        }

        var nodeOffsets = nodes.Select(n => (Type: Intern(n.m_Type), Name: Intern(n.m_Name))).ToArray();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(nodes.Count);
        bw.Write((int)strBuf.Length);
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            bw.Write((ushort)(n.m_Version == 0 ? 1 : n.m_Version));
            bw.Write((byte)n.m_Level);
            bw.Write((byte)n.m_TypeFlags);
            bw.Write(nodeOffsets[i].Type);
            bw.Write(nodeOffsets[i].Name);
            bw.Write(n.m_ByteSize == 0 ? -1 : n.m_ByteSize);
            bw.Write(i);
            bw.Write(n.m_MetaFlag);
            bw.Write(n.m_RefTypeHash);
        }
        bw.Flush();
        strBuf.WriteTo(ms);
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        while (ms.Position % 4 != 0) bw.Write((byte)0);
    }

    private static void Align4(BinaryWriter bw, MemoryStream ms)
    {
        while (ms.Position % 4 != 0) bw.Write((byte)0);
    }

    private static byte[] EncodeTextAssetPayload(string name, string script)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        WriteAlignedString(bw, ms, script);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeGameObjectPayload(long[] componentPathIds, int layer, string name, bool isTuanjie, bool hasEditorInfo)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(componentPathIds.Length);
        foreach (long pid in componentPathIds)
        {
            bw.Write(0);
            bw.Write(pid);
        }
        bw.Write(layer);
        if (isTuanjie)
        {
            bw.Write(hasEditorInfo);
            Align4(bw, ms);
        }
        WriteAlignedString(bw, ms, name);
        bw.Write((ushort)0); // m_Tag
        bw.Write(true); // m_IsActive
        Align4(bw, ms);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTransformPayload(long gameObjectPathId, long[] childPathIds, long fatherPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0); bw.Write(gameObjectPathId);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f); // rotation
        bw.Write(0f); bw.Write(0f); bw.Write(0f); // position
        bw.Write(1f); bw.Write(1f); bw.Write(1f); // scale
        bw.Write(childPathIds.Length);
        foreach (long pid in childPathIds)
        {
            bw.Write(0);
            bw.Write(pid);
        }
        bw.Write(0); bw.Write(fatherPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMaterialPayload(string name, long shaderPathId, long texturePathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); bw.Write(shaderPathId);
        bw.Write(0); // m_ValidKeywords
        bw.Write(0); // m_InvalidKeywords
        bw.Write(0); // m_LightmapFlags
        bw.Write(false); // m_EnableInstancingVariants
        bw.Write(false); // m_DoubleSidedGI
        Align4(bw, ms);
        bw.Write(-1); // m_CustomRenderQueue
        bw.Write(0); // stringTagMap
        bw.Write(0); // disabledShaderPasses
        bw.Write(1); // m_TexEnvs count
        WriteAlignedString(bw, ms, "_MainTex");
        bw.Write(0); bw.Write(texturePathId);
        bw.Write(1f); bw.Write(1f); // scale
        bw.Write(0f); bw.Write(0f); // offset
        bw.Write(0); // m_Ints
        bw.Write(0); // m_Floats
        bw.Write(0); // m_Colors
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeShaderPayload(string baseName, string parsedDisplayName)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, baseName);
        bw.Write(0); // m_PropInfo.m_Props
        bw.Write(0); // m_SubShaders
        bw.Write(0); // m_KeywordNames
        bw.Write(0); // m_KeywordFlags
        Align4(bw, ms);
        WriteAlignedString(bw, ms, parsedDisplayName);
        WriteAlignedString(bw, ms, ""); // m_CustomEditorName
        WriteAlignedString(bw, ms, ""); // m_FallbackName
        bw.Write(0); // m_Dependencies
        bw.Write(0); // m_CustomEditorForRenderPipelines
        bw.Write(false); // m_DisableNoSubshadersMessage
        Align4(bw, ms);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTexture2DPayload(
        string name,
        int width,
        int height,
        TextureFormat format,
        int mipCount,
        long streamOffset,
        uint streamSize,
        string streamPath)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); // m_ForcedFallbackFormat
        bw.Write(false); // m_DownscaleFallback
        bw.Write(false); // m_IsAlphaChannelOptional
        Align4(bw, ms);
        bw.Write(width);
        bw.Write(height);
        bw.Write((int)streamSize); // m_CompleteImageSize
        bw.Write(0); // m_MipsStripped
        bw.Write((int)format);
        bw.Write(mipCount);
        bw.Write(false); // m_IsReadable
        bw.Write(false); // m_IsPreProcessed
        bw.Write(false); // m_IgnoreMipmapLimit
        Align4(bw, ms);
        WriteAlignedString(bw, ms, ""); // m_MipmapLimitGroupName
        bw.Write(false); // m_StreamingMipmaps
        Align4(bw, ms);
        bw.Write(0); // m_StreamingMipmapsPriority
        bw.Write(1); // m_ImageCount
        bw.Write(2); // m_TextureDimension
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // GLTextureSettings (24 bytes)
        bw.Write(0); // m_LightmapFormat
        bw.Write(0); // m_ColorSpace
        bw.Write(0); // m_PlatformBlob
        Align4(bw, ms);
        bw.Write(0); // image data size (0 = streamed)
        bw.Write(streamOffset);
        bw.Write(streamSize);
        WriteAlignedString(bw, ms, streamPath);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeAudioClipPayload(
        string name,
        int channels,
        int frequency,
        float length,
        int format,
        string streamPath,
        long streamOffset,
        long streamSize)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); // m_LoadType
        bw.Write(channels);
        bw.Write(frequency);
        bw.Write(16); // m_BitsPerSample
        bw.Write(length);
        bw.Write(false); // m_IsTrackerFormat
        Align4(bw, ms);
        bw.Write(0); // m_SubsoundIndex
        bw.Write(true); // m_PreloadAudioData
        bw.Write(false); // m_LoadInBackground
        bw.Write(false); // m_Legacy3D
        Align4(bw, ms);
        WriteAlignedString(bw, ms, streamPath);
        bw.Write(streamOffset);
        bw.Write(streamSize);
        bw.Write(format);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMeshPayload(string name, uint vertexCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(1); // m_SubMeshes count
        bw.Write(new byte[48]); // single submesh (2017.3+)
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // BlendShapeData
        bw.Write(0); // m_BindPose
        bw.Write(0); // m_BoneNameHashes
        bw.Write(0u); // m_RootBoneNameHash
        bw.Write(0); // m_BonesAABB
        bw.Write(0); // m_VariableBoneCountWeights
        bw.Write((byte)0); // m_MeshCompression
        bw.Write(true); // m_IsReadable
        bw.Write(false); // m_KeepVertices
        bw.Write(false); // m_KeepIndices
        Align4(bw, ms);
        bw.Write(0); // m_IndexFormat (16-bit)
        bw.Write(0); // m_IndexBuffer
        Align4(bw, ms);
        bw.Write(vertexCount);
        bw.Write(0); // m_Channels
        bw.Write(0); // m_DataSize
        Align4(bw, ms);
        // CompressedMesh (5.0+): 2 PackedFloatVector, 3 PackedFloatVector, 3 PackedIntVector, 1 PackedFloatVector, 2 PackedIntVector, m_UVInfo
        WriteEmptyPackedFloatVector(bw); // m_Vertices
        WriteEmptyPackedFloatVector(bw); // m_UV
        WriteEmptyPackedFloatVector(bw); // m_Normals
        WriteEmptyPackedFloatVector(bw); // m_Tangents
        WriteEmptyPackedIntVector(bw);   // m_Weights
        WriteEmptyPackedIntVector(bw);   // m_NormalSigns
        WriteEmptyPackedIntVector(bw);   // m_TangentSigns
        WriteEmptyPackedFloatVector(bw); // m_FloatColors
        WriteEmptyPackedIntVector(bw);   // m_BoneIndices
        WriteEmptyPackedIntVector(bw);   // m_Triangles
        bw.Write(0u); // m_UVInfo
        bw.Write(new byte[24]); // m_LocalAABB
        bw.Write(0); // m_MeshUsageFlags
        bw.Write(0); // m_CookingOptions
        bw.Write(0); // m_BakedConvexCollisionMesh
        bw.Write(0); // m_BakedTriangleCollisionMesh
        bw.Write(1f); bw.Write(1f); // m_MeshMetrics
        bw.Write(0L); // m_StreamData.offset
        bw.Write(0u); // m_StreamData.size
        bw.Write(0); // m_StreamData.path
        bw.Flush();
        return ms.ToArray();

        static void WriteEmptyPackedFloatVector(BinaryWriter writer)
        {
            writer.Write(0u); // m_NumItems
            writer.Write(0f); // m_Range
            writer.Write(0f); // m_Start
            writer.Write(0);  // m_Data length
            writer.Write((byte)0); // m_BitSize
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((byte)0);
        }

        static void WriteEmptyPackedIntVector(BinaryWriter writer)
        {
            writer.Write(0u); // m_NumItems
            writer.Write(0);  // m_Data length
            writer.Write((byte)0); // m_BitSize
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((byte)0);
        }
    }

    private static byte[] EncodeMonoBehaviourPayload(long gameObjectPathId, byte enabled, int scriptFileId, long scriptPathId, string name)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0); bw.Write(gameObjectPathId);
        bw.Write(enabled);
        Align4(bw, ms);
        bw.Write(scriptFileId);
        bw.Write(scriptPathId);
        WriteAlignedString(bw, ms, name);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeAssetBundlePayload(
        string name,
        (int FileId, long PathId)[] preload,
        string containerPath,
        (int FileId, long PathId) primary,
        int preloadIndex,
        int preloadSize,
        (int FileId, long PathId) mainAsset)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, ms, name);
        bw.Write(preload.Length);
        foreach (var p in preload)
        {
            bw.Write(p.FileId);
            bw.Write(p.PathId);
        }
        bw.Write(1);
        WriteAlignedString(bw, ms, containerPath);
        bw.Write(preloadIndex);
        bw.Write(preloadSize);
        bw.Write(primary.FileId);
        bw.Write(primary.PathId);
        bw.Write(0); // m_MainAsset.preloadIndex
        bw.Write(0); // m_MainAsset.preloadSize
        bw.Write(mainAsset.FileId);
        bw.Write(mainAsset.PathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeResourceManagerPayload((string Path, int FileId, long PathId)[] entries)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(entries.Length);
        foreach (var e in entries)
        {
            WriteAlignedString(bw, ms, e.Path);
            bw.Write(e.FileId);
            bw.Write(e.PathId);
        }
        bw.Flush();
        return ms.ToArray();
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; }

        public TempDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"AssetStudio_ParserLazy_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

[Collection("ProjectCloseMemoryRelease")]
public sealed class AdaptiveMemoryBridgePressureTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    [Fact]
    public void AvaloniaAdaptiveMemoryBridge_TryEvaluateActivePressure_ExecutesCleanlyAndTriggersRecovery()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_AdaptivePressure_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "pressure.assets");
            File.WriteAllBytes(filePath, SyntheticSerializedFile.BuildTextAssets(
                [
                    (1L, "PinnedAsset", new string('P', 2048)),
                    (2L, "EvictableAssetA", new string('A', 2048)),
                    (3L, "EvictableAssetB", new string('B', 2048))
                ],
                out _));

            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(filePath);
            var sf = Assert.Single(manager.assetsFileList);

            var pinnedHandle = manager.ProjectIndex.GetHandle(sf, 1L)!;
            var evictA = manager.ProjectIndex.GetHandle(sf, 2L)!;
            var evictB = manager.ProjectIndex.GetHandle(sf, 3L)!;

            using var pinLease = manager.LruCache.PinHandle(pinnedHandle);
            Assert.NotNull(manager.ResolveHandle(pinnedHandle));
            Assert.NotNull(manager.ResolveHandle(evictA));
            Assert.NotNull(manager.ResolveHandle(evictB));
            Assert.Equal(3, manager.LruCache.Count);

            var sensor = new ConstrainedMemorySensor();
            using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
            {
                MaxTotalMemoryBytes = 16L * MiB,
                MaxReadBufferPoolBytes = 4L * MiB,
                MaxDecompressionMemoryBytes = 4L * MiB,
                MaxPreviewMemoryBytes = 4L * MiB,
                MaxExportMemoryBytes = 4L * MiB
            });
            using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor);
            using var bridge = new AvaloniaAdaptiveMemoryBridge(
                coordinator,
                tracker,
                sharedDevicePool: null,
                activeManagersProvider: () => [manager]);

            AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure();

            Assert.NotNull(pinnedHandle.RealObject);
            Assert.Null(evictA.RealObject);
            Assert.Null(evictB.RealObject);
            Assert.Single(sf.Objects);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class ConstrainedMemorySensor : ISystemMemorySensor
    {
        public SystemMemoryTelemetry Capture(int activeProjectCount, int concurrentOperationCount, string? tempSpillDirectory = null)
        {
            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: 8L * GiB,
                AvailablePhysicalMemoryBytes: 128L * MiB,
                EffectiveProcessMemoryLimitBytes: 8L * GiB,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: 98.5,
                ProcessWorkingSetBytes: 6L * GiB,
                OtherApplicationsMemoryBytes: 1800L * MiB,
                AvailableTempDiskBytes: 2L * GiB,
                GpuBudgetBytes: 2L * GiB,
                GpuUsageBytes: 1L * GiB,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: DateTimeOffset.UtcNow);
        }
    }
}
