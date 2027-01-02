#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AssetStudio;
using AssetStudio.CLI;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class UnityNativeTerrainPrefabAndComponentsTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("assetstudio-native-reconstruct-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. Streaming Native TerrainData (.asset + .terrainlayer) + Terrain (218) + TerrainCollider (154)
    // =========================================================================

    [Fact]
    public void NativeTerrainDataExport_StreamsHeightmapLayersAlphamapsHolesDetailsTreesAndSceneLinks()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-native-terrain", "2022.3.62f3");

        var grassDiff = CreateSolidRgbaTexture2D(sf, 10, "T_Grass_D", 60, 175, 55, 255);
        var grassNorm = CreateSolidRgbaTexture2D(sf, 11, "T_Grass_N", 128, 128, 255, 255);
        var grassMask = CreateSolidRgbaTexture2D(sf, 12, "T_Grass_M", 20, 230, 0, 110);
        var rockDiff = CreateSolidRgbaTexture2D(sf, 13, "T_Rock_D", 130, 125, 120, 255);
        var alphaTex = CreateSolidRgbaTexture2D(sf, 14, "SplatAlpha0", 180, 75, 0, 0);
        var detailTex = CreateSolidRgbaTexture2D(sf, 15, "T_GrassBlade", 40, 200, 45, 255);

        var layer0 = CreateSyntheticTerrainLayer(sf, 20, "TL_Grass", grassDiff, grassNorm, grassMask, new Vector2(12f, 14f), new Vector2(1f, 2f), 0.15f, 0.45f, 1.2f);
        var layer1 = CreateSyntheticTerrainLayer(sf, 21, "TL_Rock", rockDiff, null, null, new Vector2(20f, 20f), Vector2.Zero, 0.05f, 0.2f, 1f);

        const int res = 9;
        var heights = new short[res * res];
        for (int i = 0; i < heights.Length; i++)
        {
            heights[i] = (short)((i * 397) & 0x7FFF);
        }
        var holes = new byte[(res - 1) * (res - 1)];
        Array.Fill(holes, (byte)1);
        holes[0] = 0;
        holes[17] = 0;

        var td = CreateSyntheticTerrainData(sf, 30, "AlpineRidge", res, res, new Vector3(2f, 80f, 2f), heights, holes);
        td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layer0.m_PathID));
        td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layer1.m_PathID));
        td.m_SplatDatabase.m_AlphaTextures.Add(CreatePPtr<Texture2D>(sf, 0, alphaTex.m_PathID));
        td.m_SplatDatabase.m_AlphamapResolution = 32;
        td.m_SplatDatabase.m_BaseMapResolution = 256;

        td.m_DetailDatabase.m_PatchCount = 4;
        td.m_DetailDatabase.m_PatchSamples = 16;
        td.m_DetailDatabase.m_Patches.Add(new TerrainDetailPatch
        {
            layerIndices = new byte[] { 0, 1 },
            numberOfObjects = new byte[] { 3, 7, 1, 5 }
        });
        td.m_DetailDatabase.m_DetailPrototypes.Add(new TerrainDetailPrototype
        {
            prototypeTexture = CreatePPtr<Texture2D>(sf, 0, detailTex.m_PathID),
            minWidth = 0.7f,
            maxWidth = 1.5f,
            minHeight = 0.5f,
            maxHeight = 1.3f,
            density = 1.25f
        });
        td.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { bendFactor = 0.35f, navMeshLod = 1 });
        td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance
        {
            position = new Vector3(0.25f, 0.5f, 0.75f),
            widthScale = 1.1f,
            heightScale = 1.35f,
            rotation = 1.57f,
            color = 0xFFFFFFFFu,
            lightmapColor = 0xFFEEDDCCu,
            index = 0
        });
        td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance
        {
            position = new Vector3(0.8f, 0.2f, 0.1f),
            widthScale = 0.9f,
            heightScale = 1.0f,
            rotation = 0.5f,
            color = 0xFFFFFFFFu,
            lightmapColor = 0xFFFFFFFFu,
            index = 0
        });

        var go = CreateSyntheticGameObject(sf, 100, "AlpineTerrain", true, 0);
        var tr = CreateSyntheticTransform(sf, 101, go, null, new Vector3(0f, 0f, 0f));
        var terrain = CreateSyntheticTerrain(sf, 102, go, td);
        terrain.m_TreeDistance = 4200f;
        terrain.m_HeightmapPixelError = 3.5f;
        terrain.m_DrawInstanced = true;
        var collider = CreateSyntheticObject<AssetStudio.Object>(sf, 103, ClassIDType.TerrainCollider);
        AttachComponents(go, tr, terrain, collider);

        var outDir = Path.Combine(_tempRoot, "native_terrain_out");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportSceneToUnityProject(new[] { go }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "NativeTerrainScene",
            TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
            WriteManifest = true
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.IsPartial);
        Assert.NotNull(result.Manifest);
        Assert.Equal(1, result.Manifest!.Statistics.Terrains);
        Assert.Equal(1, result.Manifest.Statistics.NativeTerrains);
        Assert.Equal(2, result.Manifest.Statistics.TerrainLayers);

        // Verify .terrainlayer files + .meta
        var tlGrassPath = Path.Combine(outDir, "Assets", "TerrainLayers", "TL_Grass.terrainlayer");
        var tlRockPath = Path.Combine(outDir, "Assets", "TerrainLayers", "TL_Rock.terrainlayer");
        Assert.True(File.Exists(tlGrassPath));
        Assert.True(File.Exists(tlGrassPath + ".meta"));
        Assert.True(File.Exists(tlRockPath));

        var tlGrassYaml = File.ReadAllText(tlGrassPath);
        Assert.StartsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1953259897 &1953259897\nTerrainLayer:\n", tlGrassYaml);
        Assert.Contains("m_TileSize: {x: 12, y: 14}", tlGrassYaml);
        Assert.Contains("m_TileOffset: {x: 1, y: 2}", tlGrassYaml);
        Assert.Contains("m_Metallic: 0.15", tlGrassYaml);
        Assert.Contains("m_Smoothness: 0.45", tlGrassYaml);
        Assert.Contains("m_NormalScale: 1.2", tlGrassYaml);
        var expectedGrassDiffGuid = UnityProjectExporterService.ComputeUnityAssetGuid("texture2d", "CAB-native-terrain", grassDiff.m_PathID, "T_Grass_D");
        var expectedGrassNormGuid = UnityProjectExporterService.ComputeUnityAssetGuid("texture2d", "CAB-native-terrain", grassNorm.m_PathID, "T_Grass_N");
        var expectedGrassMaskGuid = UnityProjectExporterService.ComputeUnityAssetGuid("texture2d", "CAB-native-terrain", grassMask.m_PathID, "T_Grass_M");
        Assert.Contains($"m_DiffuseTexture: {{fileID: 2800000, guid: {expectedGrassDiffGuid}, type: 3}}", tlGrassYaml);
        Assert.Contains($"m_NormalMapTexture: {{fileID: 2800000, guid: {expectedGrassNormGuid}, type: 3}}", tlGrassYaml);
        Assert.Contains($"m_MaskMapTexture: {{fileID: 2800000, guid: {expectedGrassMaskGuid}, type: 3}}", tlGrassYaml);

        // Verify native TerrainData .asset + .meta
        var tdAssetPath = Path.Combine(outDir, "Assets", "Terrains", "AlpineRidge.asset");
        Assert.True(File.Exists(tdAssetPath));
        Assert.True(File.Exists(tdAssetPath + ".meta"));
        var tdMeta = File.ReadAllText(tdAssetPath + ".meta");
        var expectedTdGuid = UnityProjectExporterService.ComputeUnityAssetGuid("terrain-data", "CAB-native-terrain", td.m_PathID, "AlpineRidge");
        Assert.Contains($"guid: {expectedTdGuid}", tdMeta);
        Assert.Contains("mainObjectFileID: 15600000", tdMeta);

        var tdYaml = File.ReadAllText(tdAssetPath);
        Assert.StartsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!156 &15600000\nTerrainData:\n", tdYaml);
        Assert.Contains("  m_SplatDatabase:\n    serializedVersion: 2\n", tdYaml);
        Assert.Contains("  m_DetailDatabase:\n    serializedVersion: 5\n", tdYaml);
        Assert.Contains("    m_Patches:\n    - serializedVersion: 2\n      layerIndices: 0001\n      coverage: 03070105\n", tdYaml);
        Assert.Contains("    m_DetailPrototypes:\n    - serializedVersion: 2\n      prototype: {fileID: 0}\n", tdYaml);
        Assert.Contains("m_Resolution: 9", tdYaml);
        Assert.Contains("m_HeightmapResolution: 9", tdYaml);
        Assert.Contains("m_Scale: {x: 2, y: 80, z: 2}", tdYaml);
        Assert.Contains("m_AlphamapResolution: 32", tdYaml);
        Assert.Contains("m_BaseMapResolution: 256", tdYaml);
        Assert.Contains("layerIndices: 0001", tdYaml);
        Assert.Contains("coverage: 03070105", tdYaml);
        Assert.Contains("bendFactor: 0.35", tdYaml);
        Assert.Contains("position: {x: 0.25, y: 0.5, z: 0.75}", tdYaml);
        Assert.Contains("heightScale: 1.35", tdYaml);

        // Decode m_Heights hex back into short[] and assert bit-exact roundtrip for every sample!
        string heightsHex = ExtractYamlFieldValue(tdYaml, "    m_Heights:");
        Assert.Equal(heights.Length * 4, heightsHex.Length);
        for (int i = 0; i < heights.Length; i++)
        {
            byte lo = Convert.ToByte(heightsHex.Substring(i * 4, 2), 16);
            byte hi = Convert.ToByte(heightsHex.Substring(i * 4 + 2, 2), 16);
            short decoded = unchecked((short)(lo | (hi << 8)));
            Assert.Equal(heights[i], decoded);
        }

        // Decode m_Holes hex back into byte[] and verify holes PNG exists!
        string holesHex = ExtractYamlFieldValue(tdYaml, "    m_Holes:");
        Assert.Equal(holes.Length * 2, holesHex.Length);
        Assert.Equal("00", holesHex.Substring(0, 2));
        Assert.Equal("00", holesHex.Substring(17 * 2, 2));
        Assert.Equal("01", holesHex.Substring(1 * 2, 2));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Textures", "AlpineRidge_Holes.png")));

        // Verify scene YAML emits native Terrain (218) + TerrainCollider (154) referencing exact TerrainData GUID (zero FBX!)
        var sceneYaml = File.ReadAllText(result.SceneFilePath);
        Assert.Contains("--- !u!218 &", sceneYaml);
        Assert.Contains("Terrain:\n", sceneYaml);
        Assert.Contains($"m_TerrainData: {{fileID: 15600000, guid: {expectedTdGuid}, type: 2}}", sceneYaml);
        Assert.Contains("m_TreeDistance: 4200", sceneYaml);
        Assert.Contains("m_HeightmapPixelError: 3.5", sceneYaml);
        Assert.Contains("m_DrawInstanced: 1", sceneYaml);
        Assert.Contains("--- !u!154 &", sceneYaml);
        Assert.Contains("TerrainCollider:\n", sceneYaml);
        Assert.Empty(Directory.GetFiles(Path.Combine(outDir, "Assets", "Meshes"), "*.fbx"));

        // Verify ExportManifest.json documents native TerrainData export cleanly
        var manifestEntry = Assert.Single(result.Manifest.TerrainExports);
        Assert.Equal("NativeTerrainData", manifestEntry.Mode);
        Assert.Null(manifestEntry.FallbackReason);
        Assert.Equal(expectedTdGuid, manifestEntry.TerrainDataGuid);
        Assert.Equal(2, manifestEntry.TerrainLayerCount);
        Assert.Equal(1, manifestEntry.AlphamapTextureCount);
        Assert.True(manifestEntry.HasHoles);
        Assert.Equal(1, manifestEntry.DetailPrototypeCount);
        Assert.Equal(1, manifestEntry.DetailPatchCount);
        Assert.Equal(1, manifestEntry.TreePrototypeCount);
        Assert.Equal(2, manifestEntry.TreeInstanceCount);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, true, true)]
    [InlineData(1, false, true)]
    [InlineData(2, true, false)]
    public void MeshCollider_UnresolvedPointerCannotBorrowAnotherFilesMeshByPathId(int fileId, bool exportMeshes, bool auxiliary)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "CAB-level", "2022.3.62f3");
        var unrelated = CreateSyntheticSerializedFile(manager, "CAB-unrelated", "2022.3.62f3");
        var mesh = CreateSyntheticQuadMesh(unrelated, 88, "WrongMesh");
        var referenced = CreateSyntheticSerializedFile(manager, "CAB-referenced", "2022.3.62f3");
        file.m_Externals.Add(new FileIdentifier { fileName = referenced.fileName, pathName = referenced.fileName });
        var go = CreateSyntheticGameObject(file, 100, "Collider", true, 0);
        var tr = CreateSyntheticTransform(file, 101, go, null, Vector3.Zero);
        var component = CreateSyntheticObject<AssetStudio.Object>(file, 102, ClassIDType.MeshCollider);
        AttachComponents(go, tr, component);

        var outDir = Path.Combine(_tempRoot, "unresolved");
        var result = new UnityProjectExporterService().ExportSceneToUnityProject([go], new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            ExportMeshes = exportMeshes,
            ExportColliderAuxiliaryMeshes = auxiliary,
            ColliderFieldProvider = _ => new OrderedDictionary
            {
                ["m_IsTrigger"] = false,
                ["m_Mesh"] = new OrderedDictionary { ["m_FileID"] = fileId, ["m_PathID"] = mesh.m_PathID }
            }
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.IsPartial);
        Assert.True(File.Exists(result.SceneFilePath));
        Assert.NotNull(result.Manifest);
        Assert.Contains(result.Manifest.MissingAssets, m => m.AssetType == "Mesh" && m.PathId == 88);
        Assert.Contains(result.Manifest.Diagnostics, d =>
            d.Severity == ExportDiagnosticSeverity.Warning
            && d.Message.Contains($"FileID {fileId}, PathID 88", StringComparison.Ordinal));

        var sceneYaml = File.ReadAllText(result.SceneFilePath);
        Assert.DoesNotContain("WrongMesh", sceneYaml, StringComparison.Ordinal);
        Assert.DoesNotContain(
            UnityProjectExporterService.ComputeUnityAssetGuid("mesh", unrelated.fileName, mesh.m_PathID, "WrongMesh"),
            sceneYaml,
            StringComparison.Ordinal);

        var meshesDir = Path.Combine(outDir, "Assets", "Meshes");
        if (Directory.Exists(meshesDir))
        {
            Assert.Empty(Directory.GetFiles(meshesDir, "*", SearchOption.AllDirectories));
        }

        var collidersDir = Path.Combine(outDir, "Assets", "Colliders");
        if (Directory.Exists(collidersDir))
        {
            Assert.Empty(Directory.GetFiles(collidersDir, "*", SearchOption.AllDirectories));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MeshCollider_ResolvesOnlyTheNamedFileWhenPathIdsCollide(int fileId)
    {
        using var manager = new AssetsManager();
        var owner = CreateSyntheticSerializedFile(manager, "CAB-owner", "2022.3.62f3");
        var unrelated = CreateSyntheticSerializedFile(manager, "CAB-other", "2022.3.62f3");
        var referenced = CreateSyntheticSerializedFile(manager, "CAB-reference", "2022.3.62f3");
        owner.m_Externals.Add(new FileIdentifier { fileName = referenced.fileName, pathName = referenced.fileName });
        var local = CreateSyntheticQuadMesh(owner, 88, "LocalMesh");
        CreateSyntheticQuadMesh(unrelated, 88, "WrongMesh");
        var external = CreateSyntheticQuadMesh(referenced, 88, "ExternalMesh");

        var pointer = CreatePPtr<Mesh>(owner, fileId, 88);
        Assert.Same(fileId == 0 ? local : external, ColliderMeshConverter.ResolveReferencedMesh(pointer));
    }

    [Fact]
    public void MeshCollider_OutOfRangeFileIdReturnsNull()
    {
        using var manager = new AssetsManager();
        var owner = CreateSyntheticSerializedFile(manager, "CAB-owner", "2022.3.62f3");
        var unrelated = CreateSyntheticSerializedFile(manager, "CAB-other", "2022.3.62f3");
        var referenced = CreateSyntheticSerializedFile(manager, "CAB-reference", "2022.3.62f3");
        owner.m_Externals.Add(new FileIdentifier { fileName = referenced.fileName, pathName = referenced.fileName });
        CreateSyntheticQuadMesh(unrelated, 88, "WrongMesh");
        CreateSyntheticQuadMesh(referenced, 88, "ExternalMesh");

        var pointer = CreatePPtr<Mesh>(owner, 2, 88);
        Assert.Null(ColliderMeshConverter.ResolveReferencedMesh(pointer));
    }

    [Fact]
    public void NativeTerrainDataExport_CorruptOrMissingHeightmap_FallsBackExplicitlyToMeshAndDocumentsManifest()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-corrupt-terrain", "2022.3.62f3");

        var diffTex = CreateSolidRgbaTexture2D(sf, 10, "T_Fallback", 90, 150, 70, 255);
        var layer = CreateSyntheticTerrainLayer(sf, 20, "TL_Fallback", diffTex, null, null, new Vector2(10f, 10f), Vector2.Zero, 0f, 0.2f, 1f);

        // Corrupt TerrainData: m_Heights is empty -> HasValidHeightmap == false!
        var corruptTd = CreateSyntheticTerrainData(sf, 30, "BrokenRidge", 33, 33, new Vector3(1f, 20f, 1f), Array.Empty<short>(), Array.Empty<byte>());
        corruptTd.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layer.m_PathID));
        Assert.False(corruptTd.HasValidHeightmap);

        var go = CreateSyntheticGameObject(sf, 100, "BrokenTerrainNode", true, 0);
        var tr = CreateSyntheticTransform(sf, 101, go, null, Vector3.Zero);
        var terrain = CreateSyntheticTerrain(sf, 102, go, corruptTd);
        AttachComponents(go, tr, terrain);

        var outDir = Path.Combine(_tempRoot, "corrupt_terrain_fallback");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportSceneToUnityProject(new[] { go }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "FallbackTerrainScene",
            TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
            WriteManifest = true
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.IsPartial);
        Assert.NotNull(result.Manifest);

        // Fallback .fbx + baked splatmap .png + .mat exported explicitly!
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Meshes"), "*.fbx"));
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Textures"), "*_Albedo.png"));
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Materials"), "*_Mat.mat"));
        Assert.False(Directory.Exists(Path.Combine(outDir, "Assets", "Terrains")));

        var entry = Assert.Single(result.Manifest!.TerrainExports);
        Assert.Equal("ConvertedMeshFallback", entry.Mode);
        Assert.Equal("HeightmapMissingOrCorrupt", entry.FallbackReason);
        Assert.Contains(result.Manifest.Diagnostics, d => d.Code == "NativeTerrainFallbackToMesh");
    }

    [Theory]
    [InlineData("2022.3/StandaloneWindows64/hdr-terrain")]
    [InlineData("6000.0/StandaloneWindows64/hdr-terrain")]
    public void CliSceneExport_NativeTerrainFlag_ExportsRealFixtureCorpusAsNativeTerrainDataAndLayers(string fixtureRelPath)
    {
        var fixture = UnityFixtureCorpus.File(fixtureRelPath);
        var outDir = Path.Combine(_tempRoot, "cli_native_" + fixtureRelPath.Replace('/', '_'));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = CliRunner.Run(new[]
        {
            "export-scene", fixture,
            "--output", outDir,
            "--mode", "unity-project",
            "--terrain-mode", "native",
            "--no-local-profiles", "--no-decompression-cache"
        }, stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Terrains"), "*.asset"));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(outDir, "Assets", "TerrainLayers"), "*.terrainlayer").Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(outDir, "Assets", "Meshes"), "*.fbx"));

        var sceneFile = Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Scenes"), "*.unity"));
        var sceneYaml = File.ReadAllText(sceneFile);
        Assert.Contains("--- !u!218 &", sceneYaml);
        Assert.Contains("--- !u!154 &", sceneYaml);

        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "ExportManifest.json")));
        var stats = manifestDoc.RootElement.GetProperty("statistics");
        Assert.Equal(1, stats.GetProperty("nativeTerrains").GetInt32());
        Assert.Equal(2, stats.GetProperty("terrainLayers").GetInt32());
    }

    [Fact]
    public void TerrainDataBinaryParser_ReadsDetailDatabasePatchesPrototypesAndTreeInstancesCompactly()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-td-bin-trees", "2022.3.62f3");

        byte[] payload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, "ForestTerrain");
            // SplatDatabase
            bw.Write(0); // layers
            bw.Write(0); // alphas
            bw.Write(64); bw.Write(256);

            // DetailDatabase.m_Patches (2 patches: 1 populated, 1 empty -> shares singleton!)
            bw.Write(2);
            bw.Write(2); bw.Write((byte)0); bw.Write((byte)1); Align(bw);
            bw.Write(2); bw.Write((byte)5); bw.Write((byte)9); Align(bw);
            bw.Write(0); bw.Write(0);

            // m_DetailPrototypes (1 fixed 116-byte 2022.3 prototype)
            bw.Write(1);
            bw.Write(0); bw.Write(0L); // prototype GO
            bw.Write(0); bw.Write(77L); // prototypeTexture
            bw.Write(0.75f); bw.Write(1.5f); bw.Write(0.5f); bw.Write(1.25f);
            bw.Write(0f); bw.Write(0.2f); bw.Write(0f);
            bw.Write(0.2f); bw.Write(0.9f); bw.Write(0.2f); bw.Write(1f);
            bw.Write(0.8f); bw.Write(0.7f); bw.Write(0.1f); bw.Write(1f);
            bw.Write(1f); bw.Write(2); bw.Write(0); bw.Write(1);
            bw.Write(new byte[16]); // trailing 2022.3 floats to complete 92 bytes

            bw.Write(8); bw.Write(16); // m_PatchCount, m_PatchSamples
            bw.Write(0.5f); bw.Write(0.6f); bw.Write(0.4f); bw.Write(0f); // WavingGrassTint
            bw.Write(0.3f); bw.Write(0.4f); bw.Write(0.5f); // strength, amount, speed
            bw.Write(1); // m_DetailScatterMode

            // m_TreeInstances (3 trees)
            bw.Write(3);
            for (int t = 0; t < 3; t++)
            {
                bw.Write(0.1f * (t + 1)); bw.Write(0.2f); bw.Write(0.3f * (t + 1));
                bw.Write(1.1f); bw.Write(1.2f); bw.Write(0.5f * t);
                bw.Write(0xFFFFFFFFu); bw.Write(0xFFEEDDCCu);
                bw.Write(t % 2);
            }

            // m_TreePrototypes (2 prototypes)
            bw.Write(2);
            bw.Write(0); bw.Write(500L); bw.Write(0.4f); bw.Write(0);
            bw.Write(0); bw.Write(501L); bw.Write(0.2f); bw.Write(1);

            bw.Write(0); // m_PreloadTextureAtlasData

            // Heightmap (3x3)
            bw.Write(9);
            for (int i = 0; i < 9; i++) bw.Write((short)(i * 1000));
            Align(bw);
            bw.Write(4); bw.Write(new byte[] { 1, 0, 1, 1 });
            bw.Write(0); // m_HolesLOD
            bw.Write(true); bw.Write(new byte[3]);
            bw.Write(0); bw.Write(0);
            bw.Write(3); bw.Write(1);
            bw.Write(10f); bw.Write(50f); bw.Write(10f);
            bw.Write(0); // m_PreloadShaders

            payload = ms.ToArray();
        }

        using var readerMs = new MemoryStream(payload);
        using var br = new EndianBinaryReader(readerMs, EndianType.LittleEndian);
        var info = new ObjectInfo { m_PathID = 900, byteStart = 0, byteSize = (uint)payload.Length, classID = (int)ClassIDType.TerrainData, serializedType = new SerializedType { classID = (int)ClassIDType.TerrainData } };
        var td = new TerrainData(new ObjectReader(br, sf, info));

        Assert.False(td.IsTruncated);
        Assert.True(td.HasValidHeightmap);
        Assert.Equal(2, td.m_DetailDatabase.m_Patches.Count);
        Assert.Same(TerrainDetailPatch.Empty, td.m_DetailDatabase.m_Patches[1]);
        Assert.Single(td.m_DetailDatabase.m_DetailPrototypes);
        Assert.Equal(77L, td.m_DetailDatabase.m_DetailPrototypes[0].prototypeTexture!.m_PathID);
        Assert.Equal(3, td.m_DetailDatabase.m_TreeInstances.Count);
        Assert.Equal(0.3f, td.m_DetailDatabase.m_TreeInstances[2].position.X, 4);
        Assert.Equal(2, td.m_DetailDatabase.m_TreePrototypes.Count);
        Assert.Equal(501L, td.m_DetailDatabase.m_TreePrototypes[1].prefab!.m_PathID);
        Assert.Equal(1, td.m_DetailDatabase.m_TreePrototypes[1].navMeshLod);
    }

    // =========================================================================
    // 2. Nested Prefabs, Prefab Variants & Property Overrides (ClassID 1001)
    // =========================================================================

    [Fact]
    public void NestedPrefabInstancesAndPrefabVariants_EmitGenuineClass1001YamlWithModificationsAndBasePrefabLinks()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "level0", "2022.3.62f3");

        var shader = CreateSyntheticShader(sf, 10, "Standard");
        var matBase = CreateSyntheticMaterial(sf, 20, "M_BaseCrate", shader);
        var matOverride = CreateSyntheticMaterial(sf, 21, "M_RustyCrate", shader);
        var mesh = CreateSyntheticQuadMesh(sf, 30, "SM_Crate");

        // Base Prefab definition
        var baseGo = CreateSyntheticGameObject(sf, 100, "PF_Crate", true, 0);
        var baseTr = CreateSyntheticTransform(sf, 101, baseGo, null, Vector3.Zero);
        var baseMf = CreateSyntheticMeshFilter(sf, 102, baseGo, mesh.m_PathID);
        var baseMr = CreateSyntheticMeshRenderer(sf, 103, baseGo, new[] { CreatePPtr<Material>(sf, 0, matBase.m_PathID) });
        AttachComponents(baseGo, baseTr, baseMf, baseMr);

        // Scene root + overridden nested instance
        var sceneRoot = CreateSyntheticGameObject(sf, 200, "WarehouseRoot", true, 0);
        var sceneRootTr = CreateSyntheticTransform(sf, 201, sceneRoot, null, Vector3.Zero);

        var instGo = CreateSyntheticGameObject(sf, 210, "PF_Crate_Rusty", false, 0); // Name + active override!
        var instTr = CreateSyntheticTransform(sf, 211, instGo, sceneRootTr, new Vector3(4.5f, 1.25f, -2f), new Quaternion(0, 0, 0, 1), new Vector3(2f, 2f, 2f));
        var instMf = CreateSyntheticMeshFilter(sf, 212, instGo, mesh.m_PathID);
        var instMr = CreateSyntheticMeshRenderer(sf, 213, instGo, new[] { CreatePPtr<Material>(sf, 0, matOverride.m_PathID) });
        AttachComponents(instGo, instTr, instMf, instMr);

        var prefabChild = CreateSyntheticGameObject(sf, 215, "CrateLid", true, 0);
        var prefabChildTr = CreateSyntheticTransform(sf, 216, prefabChild, instTr, new Vector3(0f, 0.5f, 0f));
        AttachComponents(prefabChild, prefabChildTr);

        var addedChild = CreateSyntheticGameObject(sf, 220, "AddedLabel", true, 0);
        var addedTr = CreateSyntheticTransform(sf, 221, addedChild, instTr, new Vector3(0f, 1f, 0f));
        AttachComponents(addedChild, addedTr);
        instTr.m_Children = new[]
        {
            CreatePPtr<Transform>(sf, 0, prefabChildTr.m_PathID),
            CreatePPtr<Transform>(sf, 0, addedTr.m_PathID)
        };
        sceneRootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, instTr.m_PathID) };
        AttachComponents(sceneRoot, sceneRootTr);

        // 1) Export Scene with nested PrefabInstance (automatic delta detection + removed/added lists)
        var sceneDir = Path.Combine(_tempRoot, "nested_prefab_scene");
        var exporter = new UnityProjectExporterService();
        var sceneRes = exporter.ExportSceneToUnityProject(new[] { sceneRoot }, new UnityProjectExportOptions
        {
            OutputDirectory = sceneDir,
            SceneName = "WarehouseScene",
            WriteManifest = true,
            PrefabInstances = new[]
            {
                new UnityPrefabInstanceDescriptor
                {
                    Name = "PF_Crate",
                    SourcePrefabRoot = baseGo,
                    InstanceRootGameObject = instGo,
                    ParentTransform = sceneRootTr,
                    RemovedComponents = { new UnityPrefabObjectRef { FileId = 9999 } },
                    RemovedGameObjects = { new UnityPrefabObjectRef { FileId = 8888 } },
                    AddedGameObjects = { addedChild }
                }
            }
        });

        Assert.True(sceneRes.Success, sceneRes.ErrorMessage);
        Assert.Equal(1, sceneRes.Manifest!.Statistics.PrefabInstances);

        // Base prefab was automatically exported with deterministic GUID AND base-only material M_BaseCrate.mat!
        var basePrefabPath = Path.Combine(sceneDir, "Assets", "Prefabs", "PF_Crate.prefab");
        Assert.True(File.Exists(basePrefabPath));
        Assert.True(File.Exists(basePrefabPath + ".meta"));
        var expectedBaseGuid = UnityProjectExporterService.ComputeUnityAssetGuid("prefab", "level0", baseGo.m_PathID, "PF_Crate");
        Assert.Contains($"guid: {expectedBaseGuid}", File.ReadAllText(basePrefabPath + ".meta"));

        var baseMatPath = Path.Combine(sceneDir, "Assets", "Materials", "M_BaseCrate.mat");
        Assert.True(File.Exists(baseMatPath), "Base-only material M_BaseCrate.mat must be exported for PF_Crate.prefab.");
        var expectedBaseMatGuid = UnityProjectExporterService.ComputeUnityAssetGuid("material", "level0", matBase.m_PathID, "M_BaseCrate");
        var basePrefabYaml = File.ReadAllText(basePrefabPath);
        Assert.Contains($"{{fileID: 2100000, guid: {expectedBaseMatGuid}, type: 2}}", basePrefabYaml);
        Assert.DoesNotContain("m_Materials:\n  - {fileID: 0}", basePrefabYaml);

        var sceneYaml = File.ReadAllText(sceneRes.SceneFilePath);
        Assert.Contains("--- !u!1001 &", sceneYaml);
        Assert.Contains("PrefabInstance:\n", sceneYaml);
        Assert.Contains($"m_SourcePrefab: {{fileID: 100100000, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        // Verify Prefab subtree descendants are linked AND Transform components use their own PathID (not GameObject's PathID)!
        Assert.Contains($"m_CorrespondingSourceObject: {{fileID: {instGo.m_PathID}, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains($"m_CorrespondingSourceObject: {{fileID: {instTr.m_PathID}, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains($"m_CorrespondingSourceObject: {{fileID: {prefabChild.m_PathID}, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains($"m_CorrespondingSourceObject: {{fileID: {prefabChildTr.m_PathID}, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.DoesNotContain($"m_CorrespondingSourceObject: {{fileID: {addedChild.m_PathID}, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains("propertyPath: m_Name", sceneYaml);
        Assert.Contains("value: PF_Crate_Rusty", sceneYaml);
        Assert.Contains("propertyPath: m_IsActive", sceneYaml);
        Assert.Contains("propertyPath: m_LocalPosition.x", sceneYaml);
        Assert.Contains("value: 4.5", sceneYaml);
        Assert.Contains("propertyPath: m_LocalScale.y", sceneYaml);
        Assert.Contains("propertyPath: m_Materials.Array.data[0]", sceneYaml);
        var expectedOverrideMatGuid = UnityProjectExporterService.ComputeUnityAssetGuid("material", "level0", matOverride.m_PathID, "M_RustyCrate");
        Assert.Contains($"objectReference: {{fileID: 2100000, guid: {expectedOverrideMatGuid}, type: 2}}", sceneYaml);
        Assert.Contains($"m_RemovedComponents:\n    - {{fileID: 9999, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains($"m_RemovedGameObjects:\n    - {{fileID: 8888, guid: {expectedBaseGuid}, type: 3}}", sceneYaml);
        Assert.Contains("m_AddedGameObjects:", sceneYaml);

        // 2) Export Prefab Variant pointing to base prefab!
        var variantDir = Path.Combine(_tempRoot, "prefab_variant_out");
        var variantRes = exporter.ExportPrefabToUnityProject(instGo, new UnityProjectExportOptions
        {
            OutputDirectory = variantDir,
            SceneName = "PF_Crate_Rusty_Variant",
            WriteManifest = true,
            PrefabVariantSource = new UnityPrefabVariantSource
            {
                BasePrefabName = "PF_Crate",
                BasePrefabRoot = baseGo
            }
        });

        Assert.True(variantRes.Success, variantRes.ErrorMessage);
        Assert.Equal(1, variantRes.Manifest!.Statistics.PrefabVariants);
        Assert.True(File.Exists(Path.Combine(variantDir, "Assets", "Prefabs", "PF_Crate.prefab")));
        var variantYaml = File.ReadAllText(variantRes.PrefabFilePath!);
        Assert.Contains("--- !u!1001 &", variantYaml);
        Assert.Contains($"m_SourcePrefab: {{fileID: 100100000, guid: {expectedBaseGuid}, type: 3}}", variantYaml);
        Assert.Contains("propertyPath: m_Name", variantYaml);
    }

    [Fact]
    public void SerializedPrefabInstanceClass1001_EmitsGenuineYamlBlockWithModificationsAndTransformParent()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-ser-prefab", "2022.3.62f3");

        var rootGo = CreateSyntheticGameObject(sf, 10, "SceneRoot", true, 0);
        var rootTr = CreateSyntheticTransform(sf, 11, rootGo, null, Vector3.Zero);
        var instGo = CreateSyntheticGameObject(sf, 20, "OverriddenBarrel", true, 0);
        var instTr = CreateSyntheticTransform(sf, 21, instGo, rootTr, new Vector3(1f, 2f, 3f));
        AttachComponents(instGo, instTr);
        rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, instTr.m_PathID) };
        AttachComponents(rootGo, rootTr);

        var sourcePrefabStub = CreateSyntheticGameObject(sf, 50, "PF_Barrel", true, 0);
        var prefabInstObj = CreateSyntheticObject<AssetStudio.Object>(sf, 60, ClassIDType.PrefabInstance);

        OrderedDictionary? NativeProvider(AssetStudio.Object o)
        {
            if (ReferenceEquals(o, prefabInstObj))
            {
                return new OrderedDictionary
                {
                    ["m_SourcePrefab"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = sourcePrefabStub.m_PathID },
                    ["m_RootGameObject"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = instGo.m_PathID },
                    ["m_Modification"] = new OrderedDictionary
                    {
                        ["m_TransformParent"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = rootTr.m_PathID },
                        ["m_Modifications"] = new object[]
                        {
                            new OrderedDictionary
                            {
                                ["target"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 1001L },
                                ["propertyPath"] = "m_LocalPosition.y",
                                ["value"] = "2",
                                ["objectReference"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L }
                            }
                        },
                        ["m_RemovedComponents"] = new object[]
                        {
                            new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 777L }
                        },
                        ["m_RemovedGameObjects"] = new object[]
                        {
                            new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 888L }
                        }
                    }
                };
            }
            return null;
        }

        var outDir = Path.Combine(_tempRoot, "serialized_prefab_inst");
        var res = new UnityProjectExporterService().ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "SerializedPrefabScene",
            WriteManifest = true,
            NativeObjectFieldProvider = NativeProvider
        });

        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(1, res.Manifest!.Statistics.PrefabInstances);
        var yaml = File.ReadAllText(res.SceneFilePath);
        Assert.Contains("--- !u!1001 &", yaml);
        Assert.Contains("PrefabInstance:\n", yaml);
        Assert.Contains("propertyPath: m_LocalPosition.y", yaml);
        Assert.Contains("value: 2", yaml);
        Assert.Contains("fileID: 777", yaml);
        Assert.Contains("fileID: 888", yaml);
        Assert.Contains("m_PrefabInstance: {fileID: ", yaml);
    }

    [Fact]
    public void CliSceneExport_AdditiveSceneFlag_ExportsMultipleScenesAndEditorBuildSettings()
    {
        var fix1 = UnityFixtureCorpus.File("2022.3/StandaloneWindows64/hdr-terrain");
        var fix2 = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        var outDir = Path.Combine(_tempRoot, "cli_additive_out");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = CliRunner.Run(new[]
        {
            "export-scene", fix1,
            "--additive-scene", fix2,
            "--output", outDir,
            "--mode", "unity-project",
            "--terrain-mode", "native",
            "--include-physics",
            "--no-local-profiles", "--no-decompression-cache"
        }, stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(outDir, "Assets", "Scenes"), "*.unity").Length);
        Assert.True(File.Exists(Path.Combine(outDir, "ProjectSettings", "EditorBuildSettings.asset")));
        var buildSettings = File.ReadAllText(Path.Combine(outDir, "ProjectSettings", "EditorBuildSettings.asset"));
        Assert.Contains("EditorBuildSettings:", buildSettings);
        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "ExportManifest.json")));
        Assert.Equal(2, manifestDoc.RootElement.GetProperty("additiveScenes").GetArrayLength());
    }

    // =========================================================================
    // 3. Additive / Chunk Multi-Scene Export & Shared Cross-Scene Deduplication
    // =========================================================================

    [Fact]
    public void AdditiveChunkScenesExport_DeduplicatesSharedAssetGuidsAndWritesEditorBuildSettingsAndManifest()
    {
        using var am = new AssetsManager();
        var sfShared = CreateSyntheticSerializedFile(am, "sharedassets0.assets", "2022.3.62f3");
        var sfMain = CreateSyntheticSerializedFile(am, "level0", "2022.3.62f3");
        var sfChunkA = CreateSyntheticSerializedFile(am, "level1", "2022.3.62f3");
        var sfChunkB = CreateSyntheticSerializedFile(am, "level2", "2022.3.62f3");

        var shader = CreateSyntheticShader(sfShared, 1, "Standard");
        var sharedTex = CreateSolidRgbaTexture2D(sfShared, 2, "T_SharedStone", 140, 140, 145, 255);
        var sharedMat = CreateSyntheticMaterial(sfShared, 3, "M_SharedStone", shader, ("_MainTex", sharedTex));
        var sharedMesh = CreateSyntheticQuadMesh(sfShared, 4, "SM_SharedPillar");

        GameObject BuildChunkRoot(SerializedFile sf, long baseId, string name, Vector3 pos)
        {
            var go = CreateSyntheticGameObject(sf, baseId, name, true, 0);
            var tr = CreateSyntheticTransform(sf, baseId + 1, go, null, pos);
            var mf = CreateSyntheticMeshFilter(sf, baseId + 2, go, sharedMesh.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sfShared, 0, sharedMesh.m_PathID);
            var mr = CreateSyntheticMeshRenderer(sf, baseId + 3, go, new[] { CreatePPtr<Material>(sfShared, 0, sharedMat.m_PathID) });
            AttachComponents(go, tr, mf, mr);
            return go;
        }

        var mainRoot = BuildChunkRoot(sfMain, 100, "MainHub", Vector3.Zero);
        var chunkARoot = BuildChunkRoot(sfChunkA, 200, "Sector_0_0", new Vector3(100, 0, 0));
        var chunkBRoot = BuildChunkRoot(sfChunkB, 300, "Sector_1_0", new Vector3(200, 0, 0));

        var outDir = Path.Combine(_tempRoot, "additive_world");
        bool scriptCallbackRan = false;
        var exporter = new UnityProjectExporterService();
        var res = exporter.ExportAdditiveScenesToUnityProject(
            new[]
            {
                new UnityAdditiveSceneDescriptor { SceneName = "World_Main", ScenePath = "Assets/Scenes/World_Main.unity", RootGameObjects = new[] { mainRoot }, IsPrimary = true, ChunkId = "root" },
                new UnityAdditiveSceneDescriptor { SceneName = "Chunk_0_0", ScenePath = "Assets/Scenes/Chunk_0_0.unity", RootGameObjects = new[] { chunkARoot }, ChunkId = "0_0", ChunkOrigin = new Vector3(100, 0, 0) },
                new UnityAdditiveSceneDescriptor { SceneName = "Chunk_1_0", ScenePath = "Assets/Scenes/Chunk_1_0.unity", RootGameObjects = new[] { chunkBRoot }, ChunkId = "1_0", ChunkOrigin = new Vector3(200, 0, 0) }
            },
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "World_Main",
                WriteManifest = true,
                IncludeScriptsCallback = (scriptsDir, _) =>
                {
                    scriptCallbackRan = true;
                    File.WriteAllText(Path.Combine(scriptsDir, "ChunkLoader.cs"), "public class ChunkLoader {}\n");
                    return new UnityProjectScriptExportSummary { ExportedScriptFiles = 1, OutputDirectory = scriptsDir };
                }
            });

        Assert.True(res.Success, res.ErrorMessage);
        Assert.True(scriptCallbackRan);
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Scripts", "ChunkLoader.cs")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Scripts.meta")));
        Assert.NotNull(res.Manifest);
        Assert.Equal(3, res.Manifest!.AdditiveScenes.Count);
        // Exact non-doubled scene statistics across all 3 additive scenes!
        Assert.Equal(3, res.Manifest.Statistics.GameObjects);
        Assert.Equal(3, res.Manifest.Statistics.ActiveGameObjects);
        Assert.Equal(0, res.Manifest.Statistics.InactiveGameObjects);
        Assert.Equal(3, res.Manifest.Statistics.Transforms);
        Assert.Equal(3, res.Manifest.Statistics.MeshFilters);
        Assert.Equal(3, res.Manifest.Statistics.MeshRenderers);
        Assert.Equal(1, res.Manifest.Statistics.UniqueMeshes);
        Assert.Equal(1, res.Manifest.Statistics.UniqueMaterials);
        Assert.Equal(1, res.Manifest.Statistics.UniqueTextures);
        Assert.Equal(1, res.Manifest.ScriptExportSummary?.ExportedScriptFiles);

        // All 3 scenes exist and reference the EXACT same deduplicated Mesh & Material GUID!
        var expectedMeshGuid = UnityProjectExporterService.ComputeUnityAssetGuid("mesh", "sharedassets0.assets", sharedMesh.m_PathID, "SM_SharedPillar");
        var expectedMatGuid = UnityProjectExporterService.ComputeUnityAssetGuid("material", "sharedassets0.assets", sharedMat.m_PathID, "M_SharedStone");
        foreach (var sceneName in new[] { "World_Main", "Chunk_0_0", "Chunk_1_0" })
        {
            var scenePath = Path.Combine(outDir, "Assets", "Scenes", sceneName + ".unity");
            Assert.True(File.Exists(scenePath));
            var yaml = File.ReadAllText(scenePath);
            Assert.Contains($"guid: {expectedMeshGuid}", yaml);
            Assert.Contains($"guid: {expectedMatGuid}", yaml);
        }

        // Verify EditorBuildSettings.asset lists all 3 scenes with exact matching GUIDs!
        var buildSettingsPath = Path.Combine(outDir, "ProjectSettings", "EditorBuildSettings.asset");
        Assert.True(File.Exists(buildSettingsPath));
        var buildSettingsYaml = File.ReadAllText(buildSettingsPath);
        Assert.Contains("--- !u!1045 &1", buildSettingsYaml);
        Assert.Contains("EditorBuildSettings:", buildSettingsYaml);
        foreach (var entry in res.Manifest.AdditiveScenes)
        {
            Assert.Contains($"path: {entry.AssetPath}", buildSettingsYaml);
            Assert.Contains($"guid: {entry.Guid}", buildSettingsYaml);
        }

        // Shared dependency map tracks cross-scene usage!
        Assert.True(res.Manifest.SharedCrossSceneDependencies.ContainsKey(expectedMeshGuid));
        Assert.Equal(3, res.Manifest.SharedCrossSceneDependencies[expectedMeshGuid].Count);
    }

    // =========================================================================
    // 4. Remaining Unity Components: Physics, NavMesh, VFX Graph, UI Toolkit
    // =========================================================================

    [Fact]
    public void RemainingUnityComponents_RigidbodyJointsNavMeshVfxGraphAndUiToolkit_EmitValidStreamingYamlAndAssets()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-components", "2022.3.62f3");

        var rootGo = CreateSyntheticGameObject(sf, 1, "ComponentsSceneRoot", true, 0);
        var rootTr = CreateSyntheticTransform(sf, 2, rootGo, null, Vector3.Zero);

        // A) Physics: Rigidbody + FixedJoint + HingeJoint + SpringJoint + CharacterJoint + ConfigurableJoint
        var bodyAGo = CreateSyntheticGameObject(sf, 10, "PhysicsAnchor", true, 0);
        var bodyATr = CreateSyntheticTransform(sf, 11, bodyAGo, rootTr, new Vector3(0f, 2f, 0f));
        var rbA = CreateSyntheticObject<AssetStudio.Object>(sf, 12, ClassIDType.Rigidbody);
        AttachComponents(bodyAGo, bodyATr, rbA);

        var bodyBGo = CreateSyntheticGameObject(sf, 20, "PhysicsJointed", true, 0);
        var bodyBTr = CreateSyntheticTransform(sf, 21, bodyBGo, rootTr, new Vector3(2f, 2f, 0f));
        var rbB = CreateSyntheticObject<AssetStudio.Object>(sf, 22, ClassIDType.Rigidbody);
        var fixedJoint = CreateSyntheticObject<AssetStudio.Object>(sf, 23, ClassIDType.FixedJoint);
        var hingeJoint = CreateSyntheticObject<AssetStudio.Object>(sf, 24, ClassIDType.HingeJoint);
        var springJoint = CreateSyntheticObject<AssetStudio.Object>(sf, 25, ClassIDType.SpringJoint);
        var charJoint = CreateSyntheticObject<AssetStudio.Object>(sf, 26, ClassIDType.CharacterJoint);
        var configJoint = CreateSyntheticObject<AssetStudio.Object>(sf, 27, ClassIDType.ConfigurableJoint);
        AttachComponents(bodyBGo, bodyBTr, rbB, fixedJoint, hingeJoint, springJoint, charJoint, configJoint);

        // B) Navigation: NavMeshData + NavMeshAgent + NavMeshObstacle + OffMeshLink
        var navData = CreateSyntheticObject<NamedObject>(sf, 30, ClassIDType.NavMeshData);
        navData.m_Name = "ArenaNavMesh";
        var navGo = CreateSyntheticGameObject(sf, 31, "NavActor", true, 0);
        var navTr = CreateSyntheticTransform(sf, 32, navGo, rootTr, new Vector3(5f, 0f, 0f));
        var navAgent = CreateSyntheticObject<AssetStudio.Object>(sf, 33, ClassIDType.NavMeshAgent);
        var navObstacle = CreateSyntheticObject<AssetStudio.Object>(sf, 34, ClassIDType.NavMeshObstacle);
        var offMeshLink = CreateSyntheticObject<AssetStudio.Object>(sf, 35, ClassIDType.OffMeshLink);
        AttachComponents(navGo, navTr, navAgent, navObstacle, offMeshLink);

        // C) VFX Graph: VisualEffect + VisualEffectAsset + exposed Texture2D parameter
        var vfxTex = CreateSolidRgbaTexture2D(sf, 40, "T_SparkParticle", 255, 220, 120, 255);
        var vfxAsset = CreateSyntheticObject<NamedObject>(sf, 41, ClassIDType.VisualEffectAsset);
        vfxAsset.m_Name = "VFX_Sparks";
        var vfxGo = CreateSyntheticGameObject(sf, 42, "SparkEmitter", true, 0);
        var vfxTr = CreateSyntheticTransform(sf, 43, vfxGo, rootTr, new Vector3(-3f, 1f, 0f));
        var vfxComp = CreateSyntheticObject<AssetStudio.Object>(sf, 44, ClassIDType.VisualEffect);
        AttachComponents(vfxGo, vfxTr, vfxComp);

        // D) UI Toolkit: UIDocument + PanelSettings + VisualTreeAsset (.uxml) + StyleSheet (.uss)
        var uiDocScript = CreateSyntheticMonoScript(sf, 50, "UnityEngine.UIElements", "UIDocument", "UnityEngine.UIElementsModule");
        var panelScript = CreateSyntheticMonoScript(sf, 51, "UnityEngine.UIElements", "PanelSettings", "UnityEngine.UIElementsModule");
        var vtaScript = CreateSyntheticMonoScript(sf, 52, "UnityEngine.UIElements", "VisualTreeAsset", "UnityEngine.UIElementsModule");
        var ussScript = CreateSyntheticMonoScript(sf, 53, "UnityEngine.UIElements", "StyleSheet", "UnityEngine.UIElementsModule");

        var styleSheet = CreateSyntheticMonoBehaviour(sf, 54, null, ussScript, "HudStyles");
        var standaloneStyleSheet = CreateSyntheticMonoBehaviour(sf, 60, null, ussScript, "StandaloneTheme");
        var panelSettings = CreateSyntheticMonoBehaviour(sf, 55, null, panelScript, "MainPanelSettings");
        var vta = CreateSyntheticMonoBehaviour(sf, 56, null, vtaScript, "HudLayout");

        var uiGo = CreateSyntheticGameObject(sf, 57, "HudDocument", true, 5);
        var uiTr = CreateSyntheticTransform(sf, 58, uiGo, rootTr, Vector3.Zero);
        var uiDoc = CreateSyntheticMonoBehaviour(sf, 59, uiGo, uiDocScript, "HudUIDocument");
        AttachComponents(uiGo, uiTr, uiDoc);

        rootTr.m_Children = new[]
        {
            CreatePPtr<Transform>(sf, 0, bodyATr.m_PathID),
            CreatePPtr<Transform>(sf, 0, bodyBTr.m_PathID),
            CreatePPtr<Transform>(sf, 0, navTr.m_PathID),
            CreatePPtr<Transform>(sf, 0, vfxTr.m_PathID),
            CreatePPtr<Transform>(sf, 0, uiTr.m_PathID)
        };
        AttachComponents(rootGo, rootTr);

        OrderedDictionary? NativeFieldProvider(AssetStudio.Object o)
        {
            if (ReferenceEquals(o, rbA))
            {
                return new OrderedDictionary { ["m_Mass"] = 25f, ["m_UseGravity"] = false, ["m_IsKinematic"] = true, ["m_Constraints"] = 126 };
            }
            if (ReferenceEquals(o, hingeJoint))
            {
                return new OrderedDictionary
                {
                    ["m_ConnectedBody"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = rbA.m_PathID },
                    ["m_UseMotor"] = true,
                    ["m_Motor"] = new OrderedDictionary { ["targetVelocity"] = 120f, ["force"] = 50f, ["freeSpin"] = false }
                };
            }
            if (ReferenceEquals(o, springJoint))
            {
                return new OrderedDictionary
                {
                    ["m_ConnectedBody"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = rbA.m_PathID },
                    ["m_Spring"] = 42.5f,
                    ["m_Damper"] = 1.5f
                };
            }
            if (ReferenceEquals(o, navAgent))
            {
                return new OrderedDictionary { ["m_Enabled"] = true, ["m_Speed"] = 6.5f, ["m_Radius"] = 0.6f, ["m_Height"] = 2.1f };
            }
            if (ReferenceEquals(o, navObstacle))
            {
                return new OrderedDictionary { ["m_Enabled"] = true, ["m_Carve"] = true, ["m_Extents"] = new Vector3(1.5f, 1f, 2f) };
            }
            if (ReferenceEquals(o, offMeshLink))
            {
                return new OrderedDictionary
                {
                    ["m_Enabled"] = true,
                    ["m_Start"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = bodyATr.m_PathID },
                    ["m_End"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = bodyBTr.m_PathID },
                    ["m_BiDirectional"] = true
                };
            }
            if (ReferenceEquals(o, navData))
            {
                return new OrderedDictionary
                {
                    ["m_AgentTypeID"] = 0,
                    ["m_NavMeshTiles"] = new object[] { new OrderedDictionary { ["m_MeshData"] = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF } } }
                };
            }
            if (ReferenceEquals(o, vfxComp))
            {
                return new OrderedDictionary
                {
                    ["m_Enabled"] = true,
                    ["m_Asset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vfxAsset.m_PathID },
                    ["m_InitialEventName"] = "OnBurst",
                    ["m_PropertySheet"] = new OrderedDictionary
                    {
                        ["m_Float"] = new OrderedDictionary { ["m_Array"] = new object[] { new OrderedDictionary { ["m_Value"] = 3.5f, ["m_Name"] = "SpawnRate", ["m_Overridden"] = true } } },
                        ["m_NamedObject"] = new OrderedDictionary { ["m_Array"] = new object[] { new OrderedDictionary { ["m_Value"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vfxTex.m_PathID }, ["m_Name"] = "MainTex", ["m_Overridden"] = true } } }
                    }
                };
            }
            return null;
        }

        OrderedDictionary? MbFieldProvider(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, uiDoc))
            {
                return new OrderedDictionary
                {
                    ["m_PanelSettings"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = panelSettings.m_PathID },
                    ["sourceAsset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vta.m_PathID },
                    ["m_SortingOrder"] = 10f
                };
            }
            if (ReferenceEquals(mb, panelSettings))
            {
                return new OrderedDictionary
                {
                    ["themeStyleSheet"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = styleSheet.m_PathID },
                    ["m_ReferenceResolution"] = new Vector2(1920f, 1080f),
                    ["m_SortingOrder"] = 10f
                };
            }
            if (ReferenceEquals(mb, vta))
            {
                return new OrderedDictionary
                {
                    ["stylesheets"] = new object[] { new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = styleSheet.m_PathID } },
                    ["m_VisualElementAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 1, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.VisualElement",
                            ["m_Classes"] = new[] { "hud-root" },
                            ["m_Properties"] = new[] { "name", "RootContainer" }
                        },
                        new OrderedDictionary
                        {
                            ["m_Id"] = 2, ["m_ParentId"] = 1, ["m_OrderInDocument"] = 1,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.Button",
                            ["m_Classes"] = new[] { "primary-btn" },
                            ["m_Properties"] = new[] { "name", "PlayBtn", "text", "Start Game" }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, styleSheet))
            {
                return new OrderedDictionary
                {
                    ["floats"] = new[] { 1.0f },
                    ["dimensions"] = new object[] { new OrderedDictionary { ["value"] = 24f, ["unit"] = 1 } },
                    ["colors"] = new object[] { new Color(0.2f, 0.4f, 0.8f, 1f) },
                    ["strings"] = new[] { "bold" },
                    ["m_Rules"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Properties"] = new object[]
                            {
                                new OrderedDictionary { ["m_Name"] = "font-size", ["m_Values"] = new object[] { new OrderedDictionary { ["m_ValueType"] = 3, ["valueIndex"] = 0 } } },
                                new OrderedDictionary { ["m_Name"] = "background-color", ["m_Values"] = new object[] { new OrderedDictionary { ["m_ValueType"] = 4, ["valueIndex"] = 0 } } }
                            }
                        }
                    },
                    ["m_ComplexSelectors"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["ruleIndex"] = 0,
                            ["m_Selectors"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_PreviousRelationship"] = 0,
                                    ["m_Parts"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_Type"] = 3, ["m_Value"] = "primary-btn" },
                                        new OrderedDictionary { ["m_Type"] = 4, ["m_Value"] = "hover" }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            return null;
        }

        var outDir = Path.Combine(_tempRoot, "remaining_components");
        var exporter = new UnityProjectExporterService();
        var res = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "AllComponentsScene",
            ExportPhysicsComponents = true,
            WriteManifest = true,
            NativeObjectFieldProvider = NativeFieldProvider,
            MonoBehaviourFieldProvider = MbFieldProvider
        });

        Assert.True(res.Success, res.ErrorMessage);
        var stats = res.Manifest!.Statistics;
        Assert.Equal(2, stats.Rigidbodies);
        Assert.Equal(5, stats.Joints);
        Assert.Equal(1, stats.NavMeshDataAssets);
        Assert.Equal(3, stats.NavMeshComponents);
        Assert.Equal(1, stats.VisualEffects);
        Assert.Equal(1, stats.VisualEffectAssets);
        Assert.Equal(1, stats.UiDocuments);
        Assert.Equal(4, stats.UiToolkitAssets);

        var sceneYaml = File.ReadAllText(res.SceneFilePath);

        // Physics assertions
        Assert.Contains("--- !u!54 &", sceneYaml);
        Assert.Contains("m_Mass: 25", sceneYaml);
        Assert.Contains("--- !u!138 &", sceneYaml); // FixedJoint
        Assert.Contains("--- !u!59 &", sceneYaml);  // HingeJoint
        Assert.Contains("targetVelocity: 120", sceneYaml);
        Assert.Contains("--- !u!145 &", sceneYaml); // SpringJoint
        Assert.Contains("m_Spring: 42.5", sceneYaml);
        Assert.Contains("--- !u!144 &", sceneYaml); // CharacterJoint
        Assert.Contains("--- !u!153 &", sceneYaml); // ConfigurableJoint

        // Navigation assertions
        var navAssetPath = Path.Combine(outDir, "Assets", "NavMesh", "ArenaNavMesh.asset");
        Assert.True(File.Exists(navAssetPath));
        Assert.Contains("m_MeshData: deadbeef", File.ReadAllText(navAssetPath));
        var expectedNavGuid = UnityProjectExporterService.ComputeUnityAssetGuid("navmeshdata", "CAB-components", navData.m_PathID, "ArenaNavMesh");
        Assert.Contains($"m_NavMeshData: {{fileID: 23800000, guid: {expectedNavGuid}, type: 2}}", sceneYaml);
        Assert.Contains("--- !u!195 &", sceneYaml); // NavMeshAgent
        Assert.Contains("m_Speed: 6.5", sceneYaml);
        Assert.Contains("--- !u!208 &", sceneYaml); // NavMeshObstacle
        Assert.Contains("m_Carve: 1", sceneYaml);
        Assert.Contains("--- !u!191 &", sceneYaml); // OffMeshLink

        // VFX Graph assertions
        var vfxAssetPath = Path.Combine(outDir, "Assets", "VFX", "VFX_Sparks.vfx");
        Assert.True(File.Exists(vfxAssetPath));
        Assert.True(File.Exists(vfxAssetPath + ".meta"));
        var vfxMetaText = File.ReadAllText(vfxAssetPath + ".meta");
        Assert.Contains("NativeFormatImporter:", vfxMetaText);
        Assert.Contains("mainObjectFileID: 8926484042661614526", vfxMetaText);
        Assert.DoesNotContain("VisualEffectImporter:", vfxMetaText);
        var expectedVfxGuid = UnityProjectExporterService.ComputeUnityAssetGuid("vfx-asset", "CAB-components", vfxAsset.m_PathID, "VFX_Sparks");
        var expectedVfxTexGuid = UnityProjectExporterService.ComputeUnityAssetGuid("texture2d", "CAB-components", vfxTex.m_PathID, "T_SparkParticle");
        Assert.Contains("--- !u!2083052967 &", sceneYaml);
        Assert.Contains($"m_Asset: {{fileID: 8926484042661614526, guid: {expectedVfxGuid}, type: 3}}", sceneYaml);
        Assert.Contains("m_InitialEventName: OnBurst", sceneYaml);
        Assert.Contains("m_Name: SpawnRate", sceneYaml);
        Assert.Contains($"guid: {expectedVfxTexGuid}", sceneYaml);

        // UI Toolkit assertions (UIDocument, PanelSettings .asset, VisualTreeAsset .uxml, StyleSheet .uss)
        Assert.Contains("m_Script: {fileID: 19102, guid: 0000000000000000e000000000000000, type: 0}", sceneYaml);
        var panelPath = Path.Combine(outDir, "Assets", "UI", "MainPanelSettings.asset");
        var uxmlPath = Path.Combine(outDir, "Assets", "UI", "HudLayout.uxml");
        var ussPath = Path.Combine(outDir, "Assets", "UI", "HudStyles.uss");
        var standaloneUssPath = Path.Combine(outDir, "Assets", "UI", "StandaloneTheme.uss");
        Assert.True(File.Exists(panelPath));
        Assert.True(File.Exists(uxmlPath));
        Assert.True(File.Exists(ussPath));
        Assert.True(File.Exists(standaloneUssPath), "Standalone StyleSheet MonoBehaviour must be discovered and exported.");
        _ = standaloneStyleSheet;

        // Parse .uxml with XDocument to prove strict valid XML!
        var uxmlDoc = XDocument.Load(uxmlPath);
        Assert.Equal("UXML", uxmlDoc.Root!.Name.LocalName);
        var uxmlText = File.ReadAllText(uxmlPath);
        Assert.Contains("<Style src=\"project://database/Assets/UI/HudStyles.uss", uxmlText);
        Assert.Contains("name=\"RootContainer\"", uxmlText);
        Assert.Contains("class=\"primary-btn\"", uxmlText);
        Assert.Contains("text=\"Start Game\"", uxmlText);

        var ussText = File.ReadAllText(ussPath);
        Assert.Contains(".primary-btn:hover {", ussText);
        Assert.Contains("font-size: 24px;", ussText);
        Assert.Contains("background-color: rgba(51, 102, 204, 1);", ussText);

        // Packages/manifest.json declares VFX Graph, AI Navigation, and UIElements!
        var pkgManifest = File.ReadAllText(Path.Combine(outDir, "Packages", "manifest.json"));
        Assert.Contains("\"com.unity.visualeffectgraph\": \"14.0.12\"", pkgManifest);
        Assert.Contains("\"com.unity.modules.ai\": \"1.0.0\"", pkgManifest);
        Assert.Contains("\"com.unity.modules.uielements\": \"1.0.0\"", pkgManifest);
    }

    // =========================================================================
    // 5. Large-Terrain Memory-Less Streaming Bounds Test (1025x1025 + 25,000 Trees)
    // =========================================================================

    [Fact]
    public void LargeNativeTerrainStreaming_1025x1025With25000Trees_StaysMemoryLessAndDeterministic()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-heavy-terrain", "2022.3.62f3");

        const int res = 1025;
        const int treeCount = 25_000;
        var heights = new short[res * res];
        for (int i = 0; i < heights.Length; i++)
        {
            heights[i] = (short)((i * 31) & 0x7FFF);
        }
        var holes = new byte[(res - 1) * (res - 1)];
        Array.Fill(holes, (byte)1);
        holes[1024] = 0;

        var td = CreateSyntheticTerrainData(sf, 10, "HeavyWorldTile", res, res, new Vector3(1f, 200f, 1f), heights, holes);
        td.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { bendFactor = 0.2f });
        td.m_DetailDatabase.m_TreeInstances.Capacity = treeCount;
        for (int t = 0; t < treeCount; t++)
        {
            td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance
            {
                position = new Vector3((t % 500) / 500f, 0.25f, (t / 500) / 50f),
                widthScale = 1f,
                heightScale = 1.1f,
                rotation = 0.25f,
                color = 0xFFFFFFFFu,
                lightmapColor = 0xFFFFFFFFu,
                index = 0
            });
        }

        var go = CreateSyntheticGameObject(sf, 20, "HeavyTile", true, 0);
        var tr = CreateSyntheticTransform(sf, 21, go, null, Vector3.Zero);
        var terrain = CreateSyntheticTerrain(sf, 22, go, td);
        AttachComponents(go, tr, terrain);

        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        var outDir1 = Path.Combine(_tempRoot, "heavy_run1");
        var exporter = new UnityProjectExporterService();
        var res1 = exporter.ExportSceneToUnityProject(new[] { go }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir1,
            SceneName = "HeavyTileScene",
            TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
            ExportTextures = false,
            WriteManifest = true
        });

        long allocDeltaBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        Assert.True(res1.Success, res1.ErrorMessage);

        var tdPath = Path.Combine(outDir1, "Assets", "Terrains", "HeavyWorldTile.asset");
        var tdSize = new FileInfo(tdPath).Length;
        Assert.True(tdSize > 8L * 1024 * 1024, $"Expected >8 MB streamed TerrainData.asset, got {tdSize:N0} bytes.");

        // Streaming must allocate far less managed memory than the output file size (zero StringBuilder / zero full-file string!).
        Assert.True(allocDeltaBytes < 20L * 1024 * 1024,
            $"Streaming 1025x1025 + 25k trees allocated {allocDeltaBytes / (1024.0 * 1024.0):F2} MB (expected < 20 MB).");

        // Verify streamed line counts & zero CRLF without loading full file into one string!
        int treeEntries = 0;
        int heightsHexChars = 0;
        using (var sr = new StreamReader(tdPath, Encoding.UTF8))
        {
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (line.StartsWith("    - position: ", StringComparison.Ordinal)) treeEntries++;
                if (line.StartsWith("    m_Heights: ", StringComparison.Ordinal)) heightsHexChars = line.Length - "    m_Heights: ".Length;
            }
        }
        Assert.Equal(treeCount, treeEntries);
        Assert.Equal(res * res * 4, heightsHexChars);
    }

    [Fact]
    public void RepeatedNativeTerrainStreaming_WarmupAndSteadyState_HasZeroOsHandleLeak()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-handle-steady", "2022.3.62f3");

        var diff = CreateSolidRgbaTexture2D(sf, 10, "T_Steady_D", 70, 150, 65, 255);
        var norm = CreateSolidRgbaTexture2D(sf, 11, "T_Steady_N", 128, 128, 255, 255);
        var alpha = CreateSolidRgbaTexture2D(sf, 12, "SplatAlpha0", 255, 0, 0, 0);
        var layer = CreateSyntheticTerrainLayer(sf, 20, "TL_Steady", diff, norm, null, new Vector2(12f, 12f), Vector2.Zero, 0.1f, 0.3f, 1f);

        const int res = 257;
        var heights = new short[res * res];
        for (int i = 0; i < heights.Length; i++) heights[i] = (short)((i * 19) & 0x7FFF);
        var holes = new byte[(res - 1) * (res - 1)];
        Array.Fill(holes, (byte)1);
        holes[33] = 0;

        var td = CreateSyntheticTerrainData(sf, 30, "SteadyTile", res, res, new Vector3(1f, 80f, 1f), heights, holes);
        td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layer.m_PathID));
        td.m_SplatDatabase.m_AlphaTextures.Add(CreatePPtr<Texture2D>(sf, 0, alpha.m_PathID));
        td.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { bendFactor = 0.2f });
        for (int t = 0; t < 2_000; t++)
        {
            td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance
            {
                position = new Vector3((t % 100) / 100f, 0.1f, (t / 100) / 20f),
                widthScale = 1f, heightScale = 1f, rotation = 0f,
                color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu, index = 0
            });
        }

        var go = CreateSyntheticGameObject(sf, 40, "SteadyTerrain", true, 0);
        var tr = CreateSyntheticTransform(sf, 41, go, null, Vector3.Zero);
        var terrain = CreateSyntheticTerrain(sf, 42, go, td);
        AttachComponents(go, tr, terrain);

        var exporter = new UnityProjectExporterService();
        void RunExport(string subName)
        {
            var dir = Path.Combine(_tempRoot, subName);
            var r = exporter.ExportSceneToUnityProject(new[] { go }, new UnityProjectExportOptions
            {
                OutputDirectory = dir,
                SceneName = "SteadyScene",
                TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
                WriteManifest = true
            });
            Assert.True(r.Success, r.ErrorMessage);
        }

        // Warm up runtime/threadpool/Skia one-time handles
        RunExport("steady_warm_1");
        RunExport("steady_warm_2");
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();

        int handlesBefore;
        using (var proc = Process.GetCurrentProcess())
        {
            handlesBefore = proc.HandleCount;
        }

        for (int i = 0; i < 8; i++)
        {
            RunExport($"steady_iter_{i}");
        }

        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();

        int handlesAfter;
        using (var proc = Process.GetCurrentProcess())
        {
            handlesAfter = proc.HandleCount;
        }

        // Steady-state repeated native terrain exports must not leak OS file/GDI/sync handles.
        Assert.InRange(handlesAfter - handlesBefore, -16, 8);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string ExtractYamlFieldValue(string yaml, string prefix)
    {
        foreach (var line in yaml.Split('\n'))
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line[prefix.Length..].Trim();
            }
        }
        return string.Empty;
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align(bw);
    }

    private static void Align(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
        {
            for (int i = 0; i < 4 - mod; i++) bw.Write((byte)0);
        }
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.fullName = fileName;
        sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>()));
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        lock (am.loadLock) { am.assetsFileList.Add(sf); }
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType type) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        obj.platform = BuildTarget.StandaloneWindows64;
        sf.AddObject(obj);
        sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
        return obj;
    }

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
        => new(fileId, pathId, sf);

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
    {
        var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Tag = 0;
        go.m_Components = Array.Empty<PPtr<Component>>();
        return go;
    }

    private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go, Transform? parent, Vector3 pos, Quaternion? rot = null, Vector3? scale = null)
    {
        var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
        tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        tr.m_LocalPosition = pos;
        tr.m_LocalRotation = rot ?? new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = scale ?? Vector3.One;
        tr.m_Father = parent != null ? CreatePPtr<Transform>(sf, 0, parent.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        return tr;
    }

    private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject go, long meshPathId)
    {
        var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
        mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mf.m_Mesh = CreatePPtr<Mesh>(sf, 0, meshPathId);
        go.m_MeshFilter = mf;
        return mf;
    }

    private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject go, PPtr<Material>[] mats)
    {
        var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
        mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mr.m_Enabled = true;
        mr.m_CastShadows = 1;
        mr.m_ReceiveShadows = 1;
        mr.m_Materials = mats;
        go.m_MeshRenderer = mr;
        return mr;
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
    {
        var shader = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
        shader.m_Name = shaderName;
        var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        parsed.m_Name = shaderName;
        parsed.m_SubShaders = Array.Empty<SerializedSubShader>();
        shader.m_ParsedForm = parsed;
        return shader;
    }

    private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a)
    {
        var pixels = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            pixels[i * 4 + 0] = r; pixels[i * 4 + 1] = g; pixels[i * 4 + 2] = b; pixels[i * 4 + 3] = a;
        }
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name; tex.m_Width = 4; tex.m_Height = 4;
        tex.m_TextureFormat = TextureFormat.RGBA32; tex.m_MipCount = 1; tex.m_ImageCount = 1; tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(pixels);
        return tex;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, Shader shader, params (string Key, Texture2D Texture)[] texEnvs)
    {
        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = CreatePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
        mat.m_CustomRenderQueue = -1;
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs.Select(t => new KeyValuePair<string, UnityTexEnv>(t.Key, new UnityTexEnv(CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID), new Vector2(1f, 1f), Vector2.Zero))).ToArray(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Colors = new[] { new KeyValuePair<string, Color>("_Color", new Color(1f, 1f, 1f, 1f)) }
        };
        return mat;
    }

    private static Mesh CreateSyntheticQuadMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
        mesh.m_Name = name;
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = new float[] { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0 };
        mesh.m_Normals = new float[] { 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1 };
        mesh.m_UV0 = new float[] { 0, 0, 1, 0, 1, 1, 0, 1 };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 0, 2, 3 };
        var sub0 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub0.firstByte = 0; sub0.indexCount = 6; sub0.topology = GfxPrimitiveType.Triangles; sub0.vertexCount = 4;
        mesh.m_SubMeshes = new[] { sub0 };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }

    private static TerrainData CreateSyntheticTerrainData(SerializedFile sf, long pathId, string name, int w, int h, Vector3 scale, short[] heights, byte[] holes)
    {
        var td = CreateSyntheticObject<TerrainData>(sf, pathId, ClassIDType.TerrainData);
        td.m_Name = name;
        td.m_SplatDatabase = new TerrainSplatDatabase();
        td.m_DetailDatabase = new TerrainDetailDatabase();
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Width = w, m_Height = h, m_Resolution = Math.Max(w, h),
            m_Scale = scale, m_Heights = heights, m_Holes = holes
        };
        return td;
    }

    private static TerrainLayer CreateSyntheticTerrainLayer(SerializedFile sf, long pathId, string name, Texture2D diff, Texture2D? norm, Texture2D? mask, Vector2 tile, Vector2 offset, float metallic, float smoothness, float normalScale)
    {
        var layer = CreateSyntheticObject<TerrainLayer>(sf, pathId, ClassIDType.TerrainLayer);
        layer.m_Name = name;
        layer.m_DiffuseTexture = CreatePPtr<Texture2D>(sf, 0, diff.m_PathID);
        layer.m_NormalMapTexture = norm != null ? CreatePPtr<Texture2D>(sf, 0, norm.m_PathID) : CreatePPtr<Texture2D>(sf, 0, 0);
        layer.m_MaskMapTexture = mask != null ? CreatePPtr<Texture2D>(sf, 0, mask.m_PathID) : CreatePPtr<Texture2D>(sf, 0, 0);
        layer.m_TileSize = tile;
        layer.m_TileOffset = offset;
        layer.m_Metallic = metallic;
        layer.m_Smoothness = smoothness;
        layer.m_NormalScale = normalScale;
        layer.m_DiffuseRemapMax = new Vector4(1, 1, 1, 1);
        layer.m_MaskMapRemapMax = new Vector4(1, 1, 1, 1);
        return layer;
    }

    private static Terrain CreateSyntheticTerrain(SerializedFile sf, long pathId, GameObject go, TerrainData td)
    {
        var terrain = CreateSyntheticObject<Terrain>(sf, pathId, ClassIDType.Terrain);
        terrain.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        terrain.m_Enabled = 1;
        terrain.m_DrawHeightmap = true;
        terrain.m_DrawTreesAndFoliage = true;
        terrain.m_TerrainData = CreatePPtr<TerrainData>(sf, 0, td.m_PathID);
        terrain.m_MaterialTemplate = CreatePPtr<Material>(sf, 0, 0);
        terrain.m_TreeDistance = 5000f;
        terrain.m_TreeBillboardDistance = 50f;
        terrain.m_TreeCrossFadeLength = 5f;
        terrain.m_TreeMaximumFullLODCount = 50;
        terrain.m_DetailObjectDistance = 80f;
        terrain.m_DetailObjectDensity = 1f;
        terrain.m_HeightmapPixelError = 5f;
        terrain.m_SplatMapDistance = 1000f;
        terrain.m_ShadowCastingMode = 2;
        terrain.m_ReflectionProbeUsage = 1;
        return terrain;
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string ns, string className, string assemblyName)
    {
        var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_Name = className;
        ms.m_Namespace = ns;
        ms.m_ClassName = className;
        ms.m_AssemblyName = assemblyName;
        return ms;
    }

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject? ownerGo, MonoScript script, string name)
    {
        var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_GameObject = ownerGo != null ? CreatePPtr<GameObject>(sf, 0, ownerGo.m_PathID) : CreatePPtr<GameObject>(sf, 0, 0);
        mb.m_Enabled = 1;
        mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
        mb.m_Name = name;
        return mb;
    }

    private static void AttachComponents(GameObject go, params AssetStudio.Object[] components)
    {
        go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
    }
}
