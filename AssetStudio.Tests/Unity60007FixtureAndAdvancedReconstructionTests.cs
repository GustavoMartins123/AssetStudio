#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AssetStudio;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class Unity60007FixtureAndAdvancedReconstructionTests : IDisposable
{
    private const string FixtureRelativePath = "6000.7/fixture/StandaloneWindows64/lz4/fixture";
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("as-u60007-recon-").FullName;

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

    [Fact]
    public void RealUnity6000_7Fixture_ManifestBundleFormat26ComputeShaderAndAssets_ReadAndExportCleanly()
    {
        var fixturePath = UnityFixtureCorpus.File(FixtureRelativePath);
        var rawBytes = File.ReadAllBytes(fixturePath);

        // 1) Manifest integrity for the committed Unity 6000.7.1f1 fixture.
        using (var manifestDoc = JsonDocument.Parse(File.ReadAllBytes(UnityFixtureCorpus.File("manifest.json"))))
        {
            var entry = manifestDoc.RootElement.GetProperty("files")
                .EnumerateArray()
                .Single(e => string.Equals(e.GetProperty("path").GetString(), FixtureRelativePath, StringComparison.Ordinal));

            Assert.Equal("6000.7.1f1", entry.GetProperty("unity").GetString());
            Assert.Equal("StandaloneWindows64", entry.GetProperty("target").GetString());
            Assert.Equal("ChunkBasedCompression (LZ4)", entry.GetProperty("build").GetString());
            Assert.Equal(rawBytes.LongLength, entry.GetProperty("size").GetInt64());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant(),
                entry.GetProperty("sha256").GetString());
        }

        // 2) Verify UnityFS v9 container header.
        using (var bundleStream = File.OpenRead(fixturePath))
        {
            var bundle = new BundleFile(new FileReader(fixturePath, bundleStream));
            Assert.Equal("UnityFS", bundle.m_Header.signature);
            Assert.Equal(9u, bundle.m_Header.version);
            Assert.Equal("6000.7.1f1", bundle.m_Header.unityRevision);
            Assert.NotEmpty(bundle.fileList);
        }

        // 3) Load through AssetsManager and verify format 26 SerializedFile + all asset classes.
        using var manager = new AssetsManager();
        manager.LoadFiles(fixturePath);
        var sf = Assert.Single(manager.assetsFileList);

        Assert.Equal(SerializedFileFormatVersion.SharedTypeTreesFormat26, sf.header.m_Version);
        Assert.Equal(26u, (uint)sf.header.m_Version);
        Assert.Equal("6000.7.1f1", sf.unityVersion);
        Assert.Equal(0, sf.ExternalTypeTreeCount);
        Assert.Contains(sf.m_Types, t => t.m_Type != null && t.m_Type.m_Nodes.Count > 0);

        Assert.NotEmpty(sf.Objects.OfType<Texture2D>());
        Assert.NotEmpty(sf.Objects.OfType<Mesh>());
        Assert.NotEmpty(sf.Objects.OfType<AudioClip>());
        Assert.NotEmpty(sf.Objects.OfType<Shader>());
        Assert.NotEmpty(sf.Objects.OfType<TextAsset>());
        Assert.NotEmpty(sf.Objects.OfType<Font>());
        Assert.NotEmpty(sf.Objects.OfType<AnimationClip>());
        Assert.NotEmpty(sf.Objects.OfType<MonoBehaviour>());

        // 4) Real Unity 6000.7.1f1 ComputeShader verification (format 26 8-byte Binding, 0 trailing bytes, 0 fallbacks).
        var computeAssets = sf.Objects.Where(o => o.type == ClassIDType.ComputeShader).ToList();
        var computeObj = Assert.Single(computeAssets);
        var csReport = ComputeShaderInspector.TryInspect(computeObj);

        Assert.True(csReport.Success, string.Join("; ", csReport.Diagnostics.Select(d => d.Message)));
        Assert.Equal("FixtureCompute", csReport.Name);
        Assert.False(csReport.ParsedWithTypeTreeFallback);
        Assert.Equal(0L, csReport.TrailingBytes);
        Assert.True(csReport.BytesConsumed > 0);
        Assert.Equal(csReport.TotalPayloadBytes, csReport.BytesConsumed);
        Assert.Equal(new[] { 6000, 7, 1, 1 }, csReport.UnityVersion);
        Assert.NotEmpty(csReport.Variants);
        Assert.True(csReport.TotalKernelParentCount >= 1);
        Assert.DoesNotContain(csReport.Diagnostics, d => d.Severity == ComputeShaderDiagnosticSeverity.Error);

        // Verify kernel resource bindings decoded cleanly from the format 26 8-byte Binding struct.
        var allKernels = csReport.Variants
            .SelectMany(v => v.KernelParents)
            .SelectMany(p => p.UniqueVariants)
            .ToList();
        Assert.NotEmpty(allKernels);
        Assert.Contains(allKernels, k => k.InBuffers.Count + k.OutBuffers.Count + k.ConstantBuffers.Count + k.Textures.Count > 0);

        // 5) Real CLI export against the committed Unity 6000.7.1f1 fixture.
        var cliOutDir = Path.Combine(_tempRoot, "cli-export-6000-7");
        using var errWriter = new StringWriter();
        var exportTypes = "Texture2D,Mesh,AudioClip,TextAsset,Font,AnimationClip,ComputeShader";
        if (OperatingSystem.IsWindows())
        {
            exportTypes += ",Shader";
        }
        int exitCode = CliRunner.Run(
            [
                "export", fixturePath,
                "--type", exportTypes,
                "--output", cliOutDir,
                "--no-local-profiles",
                "--no-decompression-cache",
                "--format", "json"
            ],
            TextWriter.Null,
            errWriter);
        Assert.True(exitCode == 0, $"CLI export failed: {errWriter}");

        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.png", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.glb", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.wav", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.anim", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.ttf", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(cliOutDir, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public void AdditiveMultiSceneExport_WritesDistinctScenesEditorBuildSettings1045SharedGuidsAndChunkMetadata()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-additive-u60007", "6000.7.1f1");

        var shader = CreateSyntheticShader(sf, 10, "Standard");
        var sharedTex = CreateSolidRgbaTexture2D(sf, 11, "T_SharedStone", 140, 145, 150, 255);
        var sharedMat = CreateSyntheticMaterial(sf, 20, "M_SharedStone", shader, ("_MainTex", sharedTex));
        var sharedMesh = CreateSyntheticQuadMesh(sf, 30, "SM_Crate");

        var mainGo = CreateSyntheticGameObject(sf, 100, "MainAnchor", true, 0);
        var mainTr = CreateSyntheticTransform(sf, 101, mainGo, null, Vector3.Zero);
        var mainMf = CreateSyntheticMeshFilter(sf, 102, mainGo, sharedMesh.m_PathID);
        var mainMr = CreateSyntheticMeshRenderer(sf, 103, mainGo, new[] { CreatePPtr<Material>(sf, 0, sharedMat.m_PathID) }, true, 1);
        AttachComponents(mainGo, mainTr, mainMf, mainMr);

        var eastGo = CreateSyntheticGameObject(sf, 200, "EastChunkProp", true, 0);
        var eastTr = CreateSyntheticTransform(sf, 201, eastGo, null, new Vector3(64f, 0f, 0f));
        var eastMf = CreateSyntheticMeshFilter(sf, 202, eastGo, sharedMesh.m_PathID);
        var eastMr = CreateSyntheticMeshRenderer(sf, 203, eastGo, new[] { CreatePPtr<Material>(sf, 0, sharedMat.m_PathID) }, true, 1);
        AttachComponents(eastGo, eastTr, eastMf, eastMr);

        var northGo = CreateSyntheticGameObject(sf, 300, "NorthChunkProp", true, 0);
        var northTr = CreateSyntheticTransform(sf, 301, northGo, null, new Vector3(0f, 0f, 64f));
        var northMf = CreateSyntheticMeshFilter(sf, 302, northGo, sharedMesh.m_PathID);
        var northMr = CreateSyntheticMeshRenderer(sf, 303, northGo, new[] { CreatePPtr<Material>(sf, 0, sharedMat.m_PathID) }, true, 1);
        AttachComponents(northGo, northTr, northMf, northMr);

        var outDir = Path.Combine(_tempRoot, "additive-project");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportAdditiveScenesToUnityProject(
            new[]
            {
                new UnityAdditiveSceneDescriptor
                {
                    SceneName = "World_Main",
                    RootGameObjects = new[] { mainGo },
                    IsPrimary = true,
                    EnabledInBuildSettings = true,
                    ChunkId = "0_0",
                    ChunkOrigin = Vector3.Zero
                },
                new UnityAdditiveSceneDescriptor
                {
                    SceneName = "Chunk_East",
                    RootGameObjects = new[] { eastGo },
                    IsPrimary = false,
                    EnabledInBuildSettings = true,
                    ChunkId = "1_0",
                    ChunkOrigin = new Vector3(64f, 0f, 0f)
                },
                new UnityAdditiveSceneDescriptor
                {
                    SceneName = "Chunk_North",
                    RootGameObjects = new[] { northGo },
                    IsPrimary = false,
                    EnabledInBuildSettings = true,
                    ChunkId = "0_1",
                    ChunkOrigin = new Vector3(0f, 0f, 64f)
                }
            },
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "World_Main",
                ExportMeshes = true,
                ExportMaterials = true,
                ExportTextures = true,
                WriteManifest = true
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.Manifest);
        Assert.Equal(3, result.Manifest!.AdditiveScenes.Count);
        Assert.Equal(new[] { "World_Main", "Chunk_East", "Chunk_North" }, result.Manifest.AdditiveScenes.Select(s => s.SceneName));
        Assert.Equal(new[] { 0, 1, 2 }, result.Manifest.AdditiveScenes.Select(s => s.BuildIndex));
        Assert.True(result.Manifest.AdditiveScenes[0].IsPrimary);
        Assert.False(result.Manifest.AdditiveScenes[1].IsPrimary);
        Assert.Equal("1_0", result.Manifest.AdditiveScenes[1].ChunkId);
        Assert.Equal(64f, result.Manifest.AdditiveScenes[1].ChunkOriginX);
        Assert.Equal("0_1", result.Manifest.AdditiveScenes[2].ChunkId);
        Assert.Equal(64f, result.Manifest.AdditiveScenes[2].ChunkOriginZ);

        // Shared assets exported once and referenced with identical GUIDs across all 3 scenes.
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Meshes"), "*.fbx"));
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Materials"), "*.mat"));
        Assert.Single(Directory.GetFiles(Path.Combine(outDir, "Assets", "Textures"), "*.png"));

        var expectedMeshGuid = UnityProjectExporterService.ComputeUnityAssetGuid("mesh", "CAB-additive-u60007", sharedMesh.m_PathID, "SM_Crate");
        var expectedMatGuid = UnityProjectExporterService.ComputeUnityAssetGuid("material", "CAB-additive-u60007", sharedMat.m_PathID, "M_SharedStone");
        foreach (var entry in result.Manifest.AdditiveScenes)
        {
            var scenePath = Path.Combine(outDir, entry.AssetPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(scenePath));
            Assert.True(File.Exists(scenePath + ".meta"));
            var sceneYaml = File.ReadAllText(scenePath);
            Assert.Contains($"guid: {expectedMeshGuid}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains($"guid: {expectedMatGuid}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains($"guid: {entry.Guid}", File.ReadAllText(scenePath + ".meta"), StringComparison.Ordinal);
        }

        Assert.True(result.Manifest.SharedCrossSceneDependencies.TryGetValue(expectedMeshGuid, out var meshUsers));
        Assert.Equal(3, meshUsers!.Count);
        Assert.True(result.Manifest.SharedCrossSceneDependencies.TryGetValue(expectedMatGuid, out var matUsers));
        Assert.Equal(3, matUsers!.Count);

        // EditorBuildSettings.asset must use ClassID 1045 (EditorBuildSettings), never 159 (EditorSettings).
        var buildSettingsPath = Path.Combine(outDir, "ProjectSettings", "EditorBuildSettings.asset");
        Assert.True(File.Exists(buildSettingsPath));
        var buildSettingsYaml = File.ReadAllText(buildSettingsPath);
        Assert.Contains("--- !u!1045 &1", buildSettingsYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("--- !u!159 &1", buildSettingsYaml, StringComparison.Ordinal);
        int idx0 = buildSettingsYaml.IndexOf("path: Assets/Scenes/World_Main.unity", StringComparison.Ordinal);
        int idx1 = buildSettingsYaml.IndexOf("path: Assets/Scenes/Chunk_East.unity", StringComparison.Ordinal);
        int idx2 = buildSettingsYaml.IndexOf("path: Assets/Scenes/Chunk_North.unity", StringComparison.Ordinal);
        Assert.True(idx0 >= 0 && idx1 > idx0 && idx2 > idx1);
    }

    [Fact]
    public void PrefabVariantChain_EmitsValidNonReservedFileIdsXorTargetsAndStrippedBuildDiagnostics()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-prefab-variants", "6000.7.1f1");

        var shader = CreateSyntheticShader(sf, 10, "Standard");
        var tex = CreateSolidRgbaTexture2D(sf, 11, "T_Metal", 180, 180, 190, 255);
        var baseMat = CreateSyntheticMaterial(sf, 20, "M_BaseGrey", shader, ("_MainTex", tex));
        var redMat = CreateSyntheticMaterial(sf, 21, "M_VariantRed", shader, ("_MainTex", tex));
        var mesh = CreateSyntheticQuadMesh(sf, 30, "SM_Turret");
        var monoScript = CreateSyntheticMonoScript(sf, 40, "Gameplay", "TurretConfig", "Assembly-CSharp");

        // Base prefab
        var baseGo = CreateSyntheticGameObject(sf, 100, "PF_Turret_Base", true, 0);
        var baseTr = CreateSyntheticTransform(sf, 101, baseGo, null, Vector3.Zero, new Quaternion(0, 0, 0, 1), Vector3.One);
        var baseMf = CreateSyntheticMeshFilter(sf, 102, baseGo, mesh.m_PathID);
        var baseMr = CreateSyntheticMeshRenderer(sf, 103, baseGo, new[] { CreatePPtr<Material>(sf, 0, baseMat.m_PathID) }, enabled: true, castShadows: 1);
        var baseMb = CreateSyntheticMonoBehaviour(sf, 104, baseGo, monoScript, "TurretConfig");
        AttachComponents(baseGo, baseTr, baseMf, baseMr, baseMb);

        // Variant A overrides scale, castShadows, material, and MonoBehaviour scalar field
        var varAGo = CreateSyntheticGameObject(sf, 110, "PF_Turret_VariantA", true, 0);
        var varATr = CreateSyntheticTransform(sf, 111, varAGo, null, Vector3.Zero, new Quaternion(0, 0, 0, 1), new Vector3(1.5f, 2f, 1.5f));
        var varAMf = CreateSyntheticMeshFilter(sf, 112, varAGo, mesh.m_PathID);
        var varAMr = CreateSyntheticMeshRenderer(sf, 113, varAGo, new[] { CreatePPtr<Material>(sf, 0, redMat.m_PathID) }, enabled: true, castShadows: 2);
        var varAMb = CreateSyntheticMonoBehaviour(sf, 114, varAGo, monoScript, "TurretConfig");
        AttachComponents(varAGo, varATr, varAMf, varAMr, varAMb);

        // Variant B chains from Variant A, overriding position and disabling MeshRenderer
        var varBGo = CreateSyntheticGameObject(sf, 120, "PF_Turret_VariantB", true, 0);
        var varBTr = CreateSyntheticTransform(sf, 121, varBGo, null, new Vector3(3f, 1f, -2f), new Quaternion(0, 0, 0, 1), new Vector3(1.5f, 2f, 1.5f));
        var varBMf = CreateSyntheticMeshFilter(sf, 122, varBGo, mesh.m_PathID);
        var varBMr = CreateSyntheticMeshRenderer(sf, 123, varBGo, new[] { CreatePPtr<Material>(sf, 0, redMat.m_PathID) }, enabled: false, castShadows: 2);
        var varBMb = CreateSyntheticMonoBehaviour(sf, 124, varBGo, monoScript, "TurretConfig");
        AttachComponents(varBGo, varBTr, varBMf, varBMr, varBMb);

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, baseMb)) return new OrderedDictionary { ["fireRate"] = 1.0f, ["burstCount"] = 3 };
            if (ReferenceEquals(mb, varAMb)) return new OrderedDictionary { ["fireRate"] = 2.5f, ["burstCount"] = 3 };
            if (ReferenceEquals(mb, varBMb)) return new OrderedDictionary { ["fireRate"] = 2.5f, ["burstCount"] = 5 };
            return null;
        }

        var outDir = Path.Combine(_tempRoot, "prefab-variant-project");
        var exporter = new UnityProjectExporterService();
        var variantResult = exporter.ExportPrefabToUnityProject(
            varBGo,
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "PF_Turret_VariantB",
                ExportMeshes = true,
                ExportMaterials = true,
                ExportTextures = true,
                ExportMonoBehaviours = true,
                ExportPrefabInstances = true,
                MonoBehaviourFieldProvider = MbFields,
                PrefabVariantSource = new UnityPrefabVariantSource
                {
                    BasePrefabName = "PF_Turret_VariantA",
                    BasePrefabRoot = varAGo,
                    ParentVariantSource = new UnityPrefabVariantSource
                    {
                        BasePrefabName = "PF_Turret_Base",
                        BasePrefabRoot = baseGo
                    }
                }
            });

        Assert.True(variantResult.Success, variantResult.ErrorMessage);
        var basePath = Path.Combine(outDir, "Assets", "Prefabs", "PF_Turret_Base.prefab");
        var varAPath = Path.Combine(outDir, "Assets", "Prefabs", "PF_Turret_VariantA.prefab");
        var varBPath = Path.Combine(outDir, "Assets", "Prefabs", "PF_Turret_VariantB.prefab");
        Assert.True(File.Exists(basePath));
        Assert.True(File.Exists(varAPath));
        Assert.True(File.Exists(varBPath));

        var varAYaml = File.ReadAllText(varAPath);
        var varBYaml = File.ReadAllText(varBPath);
        var baseGuid = ExtractMetaGuid(File.ReadAllText(basePath + ".meta"));
        var varAGuid = ExtractMetaGuid(File.ReadAllText(varAPath + ".meta"));

        // Neither variant may declare its own root PrefabInstance with reserved fileID 100100000.
        long varAInstanceId = ExtractPrefabInstanceHeaderFileId(varAYaml);
        long varBInstanceId = ExtractPrefabInstanceHeaderFileId(varBYaml);
        Assert.NotEqual(100100000L, varAInstanceId);
        Assert.NotEqual(100100000L, varBInstanceId);
        Assert.True(varAInstanceId >= 200_000_000L);
        Assert.True(varBInstanceId >= 200_000_000L);

        // Variant A targets PF_Turret_Base's exact fileIDs (1000 GO, 1001 Transform, 1003 MeshRenderer, 1004 MonoBehaviour).
        Assert.Contains($"m_SourcePrefab: {{fileID: 100100000, guid: {baseGuid}, type: 3}}", varAYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: 1000, guid: {baseGuid}, type: 3}}", varAYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: 1001, guid: {baseGuid}, type: 3}}\n      propertyPath: m_LocalScale.x\n      value: 1.5", varAYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: 1003, guid: {baseGuid}, type: 3}}\n      propertyPath: m_CastShadows\n      value: 2", varAYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: 1003, guid: {baseGuid}, type: 3}}\n      propertyPath: m_Materials.Array.data[0]", varAYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: 1004, guid: {baseGuid}, type: 3}}\n      propertyPath: fireRate\n      value: 2.5", varAYaml, StringComparison.Ordinal);

        // Variant B targets PF_Turret_VariantA using Unity's exact (varAInstanceId ^ baseObjFileId) XOR formula.
        Assert.Contains($"m_SourcePrefab: {{fileID: 100100000, guid: {varAGuid}, type: 3}}", varBYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: {varAInstanceId ^ 1000L}, guid: {varAGuid}, type: 3}}\n      propertyPath: m_Name\n      value: PF_Turret_VariantB", varBYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: {varAInstanceId ^ 1001L}, guid: {varAGuid}, type: 3}}\n      propertyPath: m_LocalPosition.x\n      value: 3", varBYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: {varAInstanceId ^ 1003L}, guid: {varAGuid}, type: 3}}\n      propertyPath: m_Enabled\n      value: 0", varBYaml, StringComparison.Ordinal);
        Assert.Contains($"target: {{fileID: {varAInstanceId ^ 1004L}, guid: {varAGuid}, type: 3}}\n      propertyPath: burstCount\n      value: 5", varBYaml, StringComparison.Ordinal);

        // Stripped player-build scene with no prefab lineage records an explicit honest diagnostic and lineage note.
        var strippedOutDir = Path.Combine(_tempRoot, "stripped-lineage-scene");
        var strippedResult = exporter.ExportSceneToUnityProject(
            new[] { baseGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = strippedOutDir,
                SceneName = "StrippedBuildScene",
                ExportPrefabInstances = true,
                WriteManifest = true
            });
        Assert.True(strippedResult.Success, strippedResult.ErrorMessage);
        Assert.NotNull(strippedResult.Manifest);
        Assert.Contains(strippedResult.Manifest!.Diagnostics, d => d.Code == "StrippedPrefabLineage" && d.Severity == ExportDiagnosticSeverity.Info);
        Assert.NotEmpty(strippedResult.Manifest.PrefabLineageNotes);
    }

    [Fact]
    public void FullNativeTerrain_PreservesHolesTreesDetailsNeighborLinksAndStreamingMemoryDiscipline()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-terrain-full", "6000.7.1f1");

        var shader = CreateSyntheticShader(sf, 10, "Standard");
        var grassTex = CreateSolidRgbaTexture2D(sf, 11, "T_Grass", 60, 175, 50, 255);
        var rockTex = CreateSolidRgbaTexture2D(sf, 12, "T_Rock", 125, 120, 115, 255);
        var alphaTex = CreateSolidRgbaTexture2D(sf, 13, "T_Alpha", 200, 55, 0, 0, size: 16);
        var detailTex = CreateSolidRgbaTexture2D(sf, 14, "T_Blade", 45, 200, 45, 255);
        var mat = CreateSyntheticMaterial(sf, 20, "M_Pine", shader, ("_MainTex", grassTex));
        var mesh = CreateSyntheticQuadMesh(sf, 30, "SM_Pine");

        var layerGrass = CreateSyntheticTerrainLayer(sf, 200, "TL_Grass", grassTex, new Vector2(10f, 10f));
        var layerRock = CreateSyntheticTerrainLayer(sf, 201, "TL_Rock", rockTex, new Vector2(16f, 16f));

        var pineGo = CreateSyntheticGameObject(sf, 210, "PF_PineTree", true, 0);
        var pineTr = CreateSyntheticTransform(sf, 211, pineGo, null, Vector3.Zero);
        var pineMf = CreateSyntheticMeshFilter(sf, 212, pineGo, mesh.m_PathID);
        var pineMr = CreateSyntheticMeshRenderer(sf, 213, pineGo, new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) }, true, 1);
        AttachComponents(pineGo, pineTr, pineMf, pineMr);

        const int res = 33;
        var heightsW = new short[res * res];
        var heightsE = new short[res * res];
        for (int z = 0; z < res; z++)
        {
            for (int x = 0; x < res; x++)
            {
                heightsW[z * res + x] = (short)((x * 200 + z * 100) & 0x7FFF);
                heightsE[z * res + x] = (short)((((res - 1 - x) * 200) + z * 100) & 0x7FFF);
            }
        }

        int holesSide = res - 1;
        var holesW = new byte[holesSide * holesSide];
        Array.Fill(holesW, (byte)1);
        for (int y = 4; y < 8; y++)
        {
            for (int x = 4; x < 8; x++)
            {
                holesW[y * holesSide + x] = 0;
            }
        }

        var tdWest = CreateSyntheticTerrainData(sf, 220, "TD_West", res, res, new Vector3(1f, 16f, 1f), heightsW, holesW);
        tdWest.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layerGrass.m_PathID));
        tdWest.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layerRock.m_PathID));
        tdWest.m_SplatDatabase.m_AlphaTextures.Add(CreatePPtr<Texture2D>(sf, 0, alphaTex.m_PathID));
        tdWest.m_SplatDatabase.m_AlphamapResolution = 16;
        tdWest.m_SplatDatabase.m_BaseMapResolution = 128;
        tdWest.m_DetailDatabase.m_PatchCount = 2;
        tdWest.m_DetailDatabase.m_PatchSamples = 8;
        for (int p = 0; p < 4; p++)
        {
            var cov = new byte[64];
            for (int k = 0; k < 64; k++) cov[k] = (byte)(k % 4 == 0 ? 3 : 0);
            tdWest.m_DetailDatabase.m_Patches.Add(new TerrainDetailPatch { layerIndices = new byte[] { 0 }, numberOfObjects = cov });
        }
        tdWest.m_DetailDatabase.m_DetailPrototypes.Add(new TerrainDetailPrototype
        {
            prototypeTexture = CreatePPtr<Texture2D>(sf, 0, detailTex.m_PathID),
            minWidth = 0.8f, maxWidth = 1.4f, minHeight = 0.6f, maxHeight = 1.2f, density = 1f
        });
        tdWest.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { prefab = CreatePPtr<GameObject>(sf, 0, pineGo.m_PathID), bendFactor = 0.25f });
        tdWest.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { prefab = CreatePPtr<GameObject>(sf, 0, 0), bendFactor = 0.1f });
        tdWest.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance { position = new Vector3(0.55f, 0.1f, 0.55f), widthScale = 1.1f, heightScale = 1.25f, rotation = 0.5f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu, index = 0 });
        tdWest.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance { position = new Vector3(0.85f, 0.2f, 0.85f), widthScale = 1.0f, heightScale = 1.1f, rotation = 1.5f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu, index = 1 });

        var tdEast = CreateSyntheticTerrainData(sf, 221, "TD_East", res, res, new Vector3(1f, 16f, 1f), heightsE, Array.Empty<byte>());
        tdEast.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, layerGrass.m_PathID));
        tdEast.m_SplatDatabase.m_AlphaTextures.Add(CreatePPtr<Texture2D>(sf, 0, alphaTex.m_PathID));

        var westGo = CreateSyntheticGameObject(sf, 230, "Terrain_West", true, 0);
        var westTr = CreateSyntheticTransform(sf, 231, westGo, null, Vector3.Zero);
        var westTerrain = CreateSyntheticTerrain(sf, 232, westGo, tdWest, groupingId: 7, allowAutoConnect: true);
        AttachComponents(westGo, westTr, westTerrain);

        var eastGo = CreateSyntheticGameObject(sf, 240, "Terrain_East", true, 0);
        var eastTr = CreateSyntheticTransform(sf, 241, eastGo, null, new Vector3(32f, 0f, 0f));
        var eastTerrain = CreateSyntheticTerrain(sf, 242, eastGo, tdEast, groupingId: 7, allowAutoConnect: true);
        AttachComponents(eastGo, eastTr, eastTerrain);

        var outDir = Path.Combine(_tempRoot, "terrain-full-project");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportSceneToUnityProject(
            new[] { westGo, eastGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "TerrainWorld",
                TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
                ExportTerrains = true,
                ExportTextures = true,
                ExportMaterials = true,
                ExportMeshes = true,
                WriteManifest = true
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.Manifest);

        var tdWestYaml = File.ReadAllText(Path.Combine(outDir, "Assets", "Terrains", "TD_West.asset"));
        Assert.Contains("  m_DetailDatabase:\n    serializedVersion: 5\n", tdWestYaml, StringComparison.Ordinal);
        Assert.Contains("      coverage: ", tdWestYaml, StringComparison.Ordinal);
        Assert.Contains("    m_Resolution: 33\n", tdWestYaml, StringComparison.Ordinal);
        Assert.Contains("    m_Levels: 1\n", tdWestYaml, StringComparison.Ordinal);
        Assert.Contains("    m_HolesLOD: 0101010101\n", tdWestYaml, StringComparison.Ordinal);

        // Tree prototypes must reference root GameObject fileID 1000 (PPtr<GameObject>), never 100100000 (Prefab asset).
        var treeSection = tdWestYaml.Split("    m_TreePrototypes:")[1].Split("    m_PreloadTextureAtlasData:")[0];
        Assert.Contains("prefab: {fileID: 1000, guid: ", treeSection, StringComparison.Ordinal);
        Assert.DoesNotContain("fileID: 100100000", treeSection, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Prefabs", "PF_PineTree.prefab")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Prefabs", "TD_West_TreePrototype_1.prefab")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Textures", "TD_West_Holes.png")));

        // Neighbor linker script uses Terrain.activeTerrains without static fields (zero Unity 6000.7 warnings).
        var linkerPath = Path.Combine(outDir, "Assets", "Editor", "TerrainNeighborLinker.cs");
        Assert.True(File.Exists(linkerPath));
        var linkerCs = File.ReadAllText(linkerPath);
        Assert.Contains("Terrain.activeTerrains", linkerCs, StringComparison.Ordinal);
        Assert.DoesNotContain("private static readonly", linkerCs, StringComparison.Ordinal);
        Assert.Contains("new NeighborSpec(\"Terrain_West\", \"\", \"\", \"Terrain_East\", \"\")", linkerCs, StringComparison.Ordinal);
        Assert.Contains("new NeighborSpec(\"Terrain_East\", \"Terrain_West\", \"\", \"\", \"\")", linkerCs, StringComparison.Ordinal);

        // Scene YAML and manifest preserve grouping, auto-connect, neighbors, and placeholder count.
        var sceneYaml = File.ReadAllText(Path.Combine(outDir, "Assets", "Scenes", "TerrainWorld.unity"));
        Assert.Contains("  m_GroupingID: 7\n", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("  m_AllowAutoConnect: 1\n", sceneYaml, StringComparison.Ordinal);

        var westEntry = Assert.Single(result.Manifest!.TerrainExports, t => t.TerrainName == "TD_West");
        Assert.Equal(7, westEntry.GroupingId);
        Assert.True(westEntry.AllowAutoConnect);
        Assert.Equal("Terrain_East", westEntry.RightNeighborTerrain);
        Assert.Equal(1, westEntry.PlaceholderTreePrototypeCount);
        Assert.Equal(2, westEntry.TreePrototypeCount);
        Assert.Equal(2, westEntry.TreeInstanceCount);
        Assert.True(westEntry.HasHoles);

        // Streaming memory discipline: 257x257 heightmap + 256x256 holes + 25,000 trees stays bounded.
        const int bigRes = 257;
        var bigHeights = new short[bigRes * bigRes];
        var bigHoles = new byte[(bigRes - 1) * (bigRes - 1)];
        Array.Fill(bigHoles, (byte)1);
        var bigTd = CreateSyntheticTerrainData(sf, 290, "TD_Streaming", bigRes, bigRes, new Vector3(1f, 64f, 1f), bigHeights, bigHoles);
        bigTd.m_DetailDatabase.m_TreePrototypes.Add(new TerrainTreePrototype { prefab = CreatePPtr<GameObject>(sf, 0, pineGo.m_PathID) });
        for (int i = 0; i < 25_000; i++)
        {
            bigTd.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance
            {
                position = new Vector3((i % 250) / 250f, 0f, (i / 250) / 100f),
                widthScale = 1f, heightScale = 1f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu, index = 0
            });
        }
        var bigGo = CreateSyntheticGameObject(sf, 291, "Terrain_Big", true, 0);
        var bigTr = CreateSyntheticTransform(sf, 292, bigGo, null, Vector3.Zero);
        var bigTerrain = CreateSyntheticTerrain(sf, 293, bigGo, bigTd, groupingId: 0, allowAutoConnect: false);
        AttachComponents(bigGo, bigTr, bigTerrain);

        var streamDir = Path.Combine(_tempRoot, "terrain-streaming-bench");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(forceFullCollection: true);
        var streamResult = exporter.ExportSceneToUnityProject(
            new[] { bigGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = streamDir,
                SceneName = "StreamingTerrainScene",
                TerrainExportMode = UnityTerrainExportMode.NativeTerrainData,
                ExportTerrains = true,
                ExportTextures = false,
                ExportMaterials = false,
                ExportMeshes = false,
                WriteManifest = false
            });
        long memAfter = GC.GetTotalMemory(forceFullCollection: false);

        Assert.True(streamResult.Success, streamResult.ErrorMessage);
        Assert.True(memAfter - memBefore < 96L * 1024L * 1024L, $"Streaming terrain export retained excessive heap: {(memAfter - memBefore) / (1024 * 1024)} MiB");
        var bigTdPath = Path.Combine(streamDir, "Assets", "Terrains", "TD_Streaming.asset");
        Assert.True(new FileInfo(bigTdPath).Length > 1_000_000L);
        int streamedTreeCount = File.ReadLines(bigTdPath).Count(l => l.StartsWith("      widthScale: ", StringComparison.Ordinal));
        Assert.Equal(25_000, streamedTreeCount);
    }

    [Fact]
    public void PlayableDirectorAndTimelineAsset_ReconstructsDescriptorAndSerializedTracksAndSceneBindings()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-timeline-u60007", "6000.7.1f1");

        var animClip = CreateSyntheticObject<AnimationClip>(sf, 300, ClassIDType.AnimationClip);
        animClip.m_Name = "HeroWave";
        animClip.m_SampleRate = 60f;
        var kf0 = (Keyframe<Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<Vector3>));
        kf0.time = 0f;
        kf0.value = Vector3.Zero;
        var kf1 = (Keyframe<Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<Vector3>));
        kf1.time = 2f;
        kf1.value = new Vector3(0f, 1.5f, 0f);
        var curve = (AnimationCurve<Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<Vector3>));
        curve.m_Curve = new[] { kf0, kf1 };
        curve.m_PreInfinity = 2;
        curve.m_PostInfinity = 2;
        curve.m_RotationOrder = 4;
        var posCurve = (Vector3Curve)RuntimeHelpers.GetUninitializedObject(typeof(Vector3Curve));
        posCurve.path = string.Empty;
        posCurve.curve = curve;
        animClip.m_PositionCurves = new[] { posCurve };

        var audioClip = CreateSyntheticObject<AudioClip>(sf, 301, ClassIDType.AudioClip);
        audioClip.m_Name = "Chime";
        audioClip.m_Channels = 1;
        audioClip.m_Frequency = 44100;
        audioClip.m_Length = 0.5f;

        var heroGo = CreateSyntheticGameObject(sf, 310, "HeroActor", true, 0);
        var heroTr = CreateSyntheticTransform(sf, 311, heroGo, null, Vector3.Zero);
        var heroAnimator = CreateSyntheticComponent(sf, 312, ClassIDType.Animator, heroGo);
        AttachComponents(heroGo, heroTr, heroAnimator);

        var fxGo = CreateSyntheticGameObject(sf, 320, "FxNode", true, 0);
        var fxTr = CreateSyntheticTransform(sf, 321, fxGo, null, Vector3.Zero);
        AttachComponents(fxGo, fxTr);

        var audioGo = CreateSyntheticGameObject(sf, 330, "AudioEmitter", true, 0);
        var audioTr = CreateSyntheticTransform(sf, 331, audioGo, null, Vector3.Zero);
        var audioSource = CreateSyntheticComponent(sf, 332, ClassIDType.AudioSource, audioGo);
        AttachComponents(audioGo, audioTr, audioSource);

        var directorGo = CreateSyntheticGameObject(sf, 340, "DirectorRoot", true, 0);
        var directorTr = CreateSyntheticTransform(sf, 341, directorGo, null, Vector3.Zero);
        AttachComponents(directorGo, directorTr);

        // Path A: Descriptor-driven PlayableDirector + TimelineAsset
        var outDir = Path.Combine(_tempRoot, "timeline-descriptor");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportSceneToUnityProject(
            new[] { heroGo, fxGo, audioGo, directorGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "TimelineScene",
                ExportPlayableDirectors = true,
                WriteManifest = true,
                Timelines = new[]
                {
                    new UnityTimelineDescriptor
                    {
                        Name = "IntroSequence",
                        DirectorOwnerGameObject = directorGo,
                        PlayOnAwake = true,
                        WrapMode = 1,
                        DirectorUpdateMode = 1,
                        InitialTime = 0.25,
                        Framerate = 60.0,
                        Tracks =
                        {
                            new UnityTimelineTrackDescriptor
                            {
                                Name = "Hero Anim",
                                Kind = UnityTimelineTrackKind.Animation,
                                SceneBindingTarget = heroAnimator,
                                Clips =
                                {
                                    new UnityTimelineClipDescriptor
                                    {
                                        DisplayName = "HeroWaveClip",
                                        Start = 0.5,
                                        Duration = 2.0,
                                        TimeScale = 1.5,
                                        ClipIn = 0.1,
                                        AnimationClip = animClip
                                    }
                                }
                            },
                            new UnityTimelineTrackDescriptor
                            {
                                Name = "FX Activation",
                                Kind = UnityTimelineTrackKind.Activation,
                                SceneBindingTarget = fxGo,
                                PostPlaybackState = 1,
                                Clips =
                                {
                                    new UnityTimelineClipDescriptor
                                    {
                                        DisplayName = "ShowFX",
                                        Start = 0.25,
                                        Duration = 1.5
                                    }
                                }
                            },
                            new UnityTimelineTrackDescriptor
                            {
                                Name = "SFX Track",
                                Kind = UnityTimelineTrackKind.Audio,
                                SceneBindingTarget = audioSource,
                                Volume = 0.8f,
                                Clips =
                                {
                                    new UnityTimelineClipDescriptor
                                    {
                                        DisplayName = "ChimeClip",
                                        Start = 0.0,
                                        Duration = 1.25,
                                        Volume = 0.75f,
                                        AudioClip = audioClip
                                    }
                                }
                            }
                        }
                    }
                }
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.Manifest);
        Assert.Equal(1, result.Manifest!.Statistics.PlayableDirectors);
        Assert.Equal(1, result.Manifest.Statistics.TimelineAssets);
        Assert.Equal(3, result.Manifest.Statistics.TimelineTracks);
        Assert.Equal(3, result.Manifest.Statistics.TimelineClips);

        var playablePath = Path.Combine(outDir, "Assets", "Timelines", "IntroSequence.playable");
        var animPath = Path.Combine(outDir, "Assets", "Animations", "HeroWave.anim");
        var wavPath = Path.Combine(outDir, "Assets", "Audio", "Chime.wav");
        Assert.True(File.Exists(playablePath));
        Assert.True(File.Exists(playablePath + ".meta"));
        Assert.True(File.Exists(animPath));
        Assert.True(File.Exists(wavPath));

        var playableYaml = File.ReadAllText(playablePath);
        var animGuid = ExtractMetaGuid(File.ReadAllText(animPath + ".meta"));
        var wavGuid = ExtractMetaGuid(File.ReadAllText(wavPath + ".meta"));
        var tlGuid = ExtractMetaGuid(File.ReadAllText(playablePath + ".meta"));

        // Authentic com.unity.timeline script GUIDs + clip timing + asset links.
        Assert.Contains("guid: bfda56da833e2384a9677cd3c976a436", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: d21dcc2386d650c4597f3633c75a1f98", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: 030f85c3f73729f4f976f66ffb23b875", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: 21bf7f712d84d26478ebe6a299f21738", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: fde0d25a170598d46a0b9dc16b4527a5", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: 8b22792c3b570444eb18cb78c2af3a74", playableYaml, StringComparison.Ordinal);
        Assert.Contains("guid: 4f10dd60657c6004587f237a7e90f8e4", playableYaml, StringComparison.Ordinal);
        Assert.Contains($"m_Clip: {{fileID: 7400000, guid: {animGuid}, type: 2}}", playableYaml, StringComparison.Ordinal);
        Assert.Contains($"m_Clip: {{fileID: 8300000, guid: {wavGuid}, type: 3}}", playableYaml, StringComparison.Ordinal);
        Assert.Contains("m_Start: 0.5", playableYaml, StringComparison.Ordinal);
        Assert.Contains("m_ClipIn: 0.1", playableYaml, StringComparison.Ordinal);
        Assert.Contains("m_TimeScale: 1.5", playableYaml, StringComparison.Ordinal);

        // Scene PlayableDirector (ClassID 320) binds all 3 track keys to Animator (95), GameObject (1), and AudioSource (82).
        var sceneYaml = File.ReadAllText(Path.Combine(outDir, "Assets", "Scenes", "TimelineScene.unity"));
        Assert.Contains("--- !u!320 &", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"m_PlayableAsset: {{fileID: 11400000, guid: {tlGuid}, type: 2}}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("m_InitialState: 1", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("m_WrapMode: 1", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("m_InitialTime: 0.25", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400100, guid: {tlGuid}, type: 2}}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400101, guid: {tlGuid}, type: 2}}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400102, guid: {tlGuid}, type: 2}}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("--- !u!95 &", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("--- !u!82 &", sceneYaml, StringComparison.Ordinal);

        // Packages/manifest.json declares com.unity.timeline + animation/audio/director modules.
        var pkgManifest = File.ReadAllText(Path.Combine(outDir, "Packages", "manifest.json"));
        Assert.Contains("\"com.unity.timeline\"", pkgManifest, StringComparison.Ordinal);
        Assert.Contains("\"com.unity.modules.director\"", pkgManifest, StringComparison.Ordinal);
        Assert.Contains("\"com.unity.modules.animation\"", pkgManifest, StringComparison.Ordinal);
        Assert.Contains("\"com.unity.modules.audio\"", pkgManifest, StringComparison.Ordinal);

        // Path B: Serialized PlayableDirector (ClassID 320) + TimelineAsset MonoBehaviour TypeTree.
        var tlScript = CreateSyntheticMonoScript(sf, 400, "UnityEngine.Timeline", "TimelineAsset", "Unity.Timeline");
        var animTrackScript = CreateSyntheticMonoScript(sf, 401, "UnityEngine.Timeline", "AnimationTrack", "Unity.Timeline");
        var animClipAssetScript = CreateSyntheticMonoScript(sf, 402, "UnityEngine.Timeline", "AnimationPlayableAsset", "Unity.Timeline");
        var actTrackScript = CreateSyntheticMonoScript(sf, 403, "UnityEngine.Timeline", "ActivationTrack", "Unity.Timeline");
        var actClipAssetScript = CreateSyntheticMonoScript(sf, 404, "UnityEngine.Timeline", "ActivationPlayableAsset", "Unity.Timeline");
        var audioTrackScript = CreateSyntheticMonoScript(sf, 405, "UnityEngine.Timeline", "AudioTrack", "Unity.Timeline");
        var audioClipAssetScript = CreateSyntheticMonoScript(sf, 406, "UnityEngine.Timeline", "AudioPlayableAsset", "Unity.Timeline");

        var tlMb = CreateSyntheticMonoBehaviour(sf, 410, null, tlScript, "SerializedCutscene");
        var animTrackMb = CreateSyntheticMonoBehaviour(sf, 411, null, animTrackScript, "AnimTrack");
        var animClipAssetMb = CreateSyntheticMonoBehaviour(sf, 412, null, animClipAssetScript, "AnimPlayable");
        var actTrackMb = CreateSyntheticMonoBehaviour(sf, 413, null, actTrackScript, "ActTrack");
        var actClipAssetMb = CreateSyntheticMonoBehaviour(sf, 414, null, actClipAssetScript, "ActPlayable");
        var audioTrackMb = CreateSyntheticMonoBehaviour(sf, 415, null, audioTrackScript, "AudioTrack");
        var audioClipAssetMb = CreateSyntheticMonoBehaviour(sf, 416, null, audioClipAssetScript, "AudioPlayable");

        var serDirectorGo = CreateSyntheticGameObject(sf, 420, "SerializedDirector", true, 0);
        var serDirectorTr = CreateSyntheticTransform(sf, 421, serDirectorGo, null, Vector3.Zero);
        var serDirectorComp = CreateSyntheticObject<AssetStudio.Object>(sf, 422, ClassIDType.PlayableDirector);
        AttachComponents(serDirectorGo, serDirectorTr, serDirectorComp);

        OrderedDictionary? SerMbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, tlMb))
            {
                return new OrderedDictionary
                {
                    ["m_Tracks"] = new object[]
                    {
                        PPtrDict(animTrackMb.m_PathID),
                        PPtrDict(actTrackMb.m_PathID),
                        PPtrDict(audioTrackMb.m_PathID)
                    }
                };
            }
            if (ReferenceEquals(mb, animTrackMb))
            {
                return new OrderedDictionary
                {
                    ["m_Clips"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Start"] = 0.25,
                            ["m_Duration"] = 1.75,
                            ["m_TimeScale"] = 1.0,
                            ["m_ClipIn"] = 0.0,
                            ["m_DisplayName"] = "SerAnimClip",
                            ["m_Asset"] = PPtrDict(animClipAssetMb.m_PathID)
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, animClipAssetMb))
            {
                return new OrderedDictionary { ["m_Clip"] = PPtrDict(animClip.m_PathID) };
            }
            if (ReferenceEquals(mb, actTrackMb))
            {
                return new OrderedDictionary
                {
                    ["m_PostPlaybackState"] = 0,
                    ["m_Clips"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Start"] = 0.0,
                            ["m_Duration"] = 1.0,
                            ["m_DisplayName"] = "SerActClip",
                            ["m_Asset"] = PPtrDict(actClipAssetMb.m_PathID)
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, audioTrackMb))
            {
                return new OrderedDictionary
                {
                    ["m_Clips"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Start"] = 0.5,
                            ["m_Duration"] = 0.5,
                            ["m_DisplayName"] = "SerAudioClip",
                            ["m_Asset"] = PPtrDict(audioClipAssetMb.m_PathID)
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, audioClipAssetMb))
            {
                return new OrderedDictionary { ["m_Clip"] = PPtrDict(audioClip.m_PathID) };
            }
            return null;
        }

        OrderedDictionary? SerNativeFields(AssetStudio.Object obj)
        {
            if (ReferenceEquals(obj, serDirectorComp))
            {
                return new OrderedDictionary
                {
                    ["m_Enabled"] = 1,
                    ["m_PlayableAsset"] = PPtrDict(tlMb.m_PathID),
                    ["m_InitialState"] = 1,
                    ["m_WrapMode"] = 2,
                    ["m_DirectorUpdateMode"] = 1,
                    ["m_InitialTime"] = 0.5,
                    ["m_SceneBindings"] = new object[]
                    {
                        new OrderedDictionary { ["key"] = PPtrDict(animTrackMb.m_PathID), ["value"] = PPtrDict(heroAnimator.m_PathID) },
                        new OrderedDictionary { ["key"] = PPtrDict(actTrackMb.m_PathID), ["value"] = PPtrDict(fxGo.m_PathID) },
                        new OrderedDictionary { ["key"] = PPtrDict(audioTrackMb.m_PathID), ["value"] = PPtrDict(audioSource.m_PathID) }
                    }
                };
            }
            return null;
        }

        var serOutDir = Path.Combine(_tempRoot, "timeline-serialized");
        var serResult = exporter.ExportSceneToUnityProject(
            new[] { heroGo, fxGo, audioGo, serDirectorGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = serOutDir,
                SceneName = "SerializedTimelineScene",
                ExportPlayableDirectors = true,
                WriteManifest = true,
                MonoBehaviourFieldProvider = SerMbFields,
                NativeObjectFieldProvider = SerNativeFields
            });

        Assert.True(serResult.Success, serResult.ErrorMessage);
        Assert.NotNull(serResult.Manifest);
        Assert.Equal(1, serResult.Manifest!.Statistics.PlayableDirectors);
        Assert.Equal(1, serResult.Manifest.Statistics.TimelineAssets);
        Assert.Equal(3, serResult.Manifest.Statistics.TimelineTracks);
        Assert.Equal(3, serResult.Manifest.Statistics.TimelineClips);

        var serPlayablePath = Path.Combine(serOutDir, "Assets", "Timelines", "SerializedCutscene.playable");
        Assert.True(File.Exists(serPlayablePath));
        var serPlayableYaml = File.ReadAllText(serPlayablePath);
        Assert.Contains("m_DisplayName: SerAnimClip", serPlayableYaml, StringComparison.Ordinal);
        Assert.Contains("m_DisplayName: SerActClip", serPlayableYaml, StringComparison.Ordinal);
        Assert.Contains("m_DisplayName: SerAudioClip", serPlayableYaml, StringComparison.Ordinal);

        var serSceneYaml = File.ReadAllText(Path.Combine(serOutDir, "Assets", "Scenes", "SerializedTimelineScene.unity"));
        var serTlGuid = ExtractMetaGuid(File.ReadAllText(serPlayablePath + ".meta"));
        Assert.Contains($"m_PlayableAsset: {{fileID: 11400000, guid: {serTlGuid}, type: 2}}", serSceneYaml, StringComparison.Ordinal);
        Assert.Contains("m_WrapMode: 2", serSceneYaml, StringComparison.Ordinal);
        Assert.Contains("m_InitialTime: 0.5", serSceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400100, guid: {serTlGuid}, type: 2}}", serSceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400101, guid: {serTlGuid}, type: 2}}", serSceneYaml, StringComparison.Ordinal);
        Assert.Contains($"key: {{fileID: 11400102, guid: {serTlGuid}, type: 2}}", serSceneYaml, StringComparison.Ordinal);
    }

    private static string ExtractMetaGuid(string metaText)
    {
        var line = metaText.Split('\n').First(l => l.StartsWith("guid:", StringComparison.Ordinal));
        return line.Substring("guid:".Length).Trim();
    }

    private static long ExtractPrefabInstanceHeaderFileId(string prefabYaml)
    {
        var line = prefabYaml.Split('\n').First(l => l.StartsWith("--- !u!1001 &", StringComparison.Ordinal));
        return long.Parse(line.Substring("--- !u!1001 &".Length).Trim());
    }

    private static OrderedDictionary PPtrDict(long pathId, int fileId = 0) => new()
    {
        ["m_FileID"] = fileId,
        ["m_PathID"] = pathId
    };

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>()));
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_RefTypes = new List<SerializedType>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.SharedTypeTreesFormat26 };
        sf.SetVersion(unityVersion);
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        lock (manager.loadLock)
        {
            manager.assetsFileList.Add(sf);
        }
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
        go.m_Components = Array.Empty<PPtr<Component>>();
        return go;
    }

    private static Transform CreateSyntheticTransform(
        SerializedFile sf,
        long pathId,
        GameObject owner,
        Transform? parent,
        Vector3 pos,
        Quaternion? rot = null,
        Vector3? scale = null)
    {
        var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
        tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, owner.m_PathID);
        tr.m_LocalPosition = pos;
        tr.m_LocalRotation = rot ?? new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = scale ?? Vector3.One;
        tr.m_Father = parent != null ? CreatePPtr<Transform>(sf, 0, parent.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        owner.m_Transform = tr;
        if (parent != null)
        {
            var list = parent.m_Children.ToList();
            list.Add(CreatePPtr<Transform>(sf, 0, tr.m_PathID));
            parent.m_Children = list.ToArray();
        }
        return tr;
    }

    private static AssetStudio.Object CreateSyntheticComponent(SerializedFile sf, long pathId, ClassIDType type, GameObject owner)
    {
        if (type == ClassIDType.Animator)
        {
            var anim = CreateSyntheticObject<Animator>(sf, pathId, ClassIDType.Animator);
            anim.m_GameObject = CreatePPtr<GameObject>(sf, 0, owner.m_PathID);
            return anim;
        }
        return CreateSyntheticObject<AssetStudio.Object>(sf, pathId, type);
    }

    private static void AttachComponents(GameObject go, params AssetStudio.Object[] comps)
    {
        go.m_Components = comps.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
        foreach (var c in comps)
        {
            if (c is MeshFilter mf) go.m_MeshFilter = mf;
            else if (c is MeshRenderer mr) go.m_MeshRenderer = mr;
        }
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string name)
    {
        var sh = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
        sh.m_Name = name;
        var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        parsed.m_Name = name;
        parsed.m_SubShaders = Array.Empty<SerializedSubShader>();
        sh.m_ParsedForm = parsed;
        return sh;
    }

    private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a, int size = 4)
    {
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = size;
        tex.m_Height = size;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_ColorSpace = 1;
        var rgba = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }
        tex.image_data = new ResourceReader(rgba);
        return tex;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, Shader shader, params (string Prop, Texture2D Tex)[] texEnvs)
    {
        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = CreatePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_TexEnvs = texEnvs.Select(kv =>
        {
            var env = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
            env.m_Texture = CreatePPtr<Texture>(sf, 0, kv.Tex.m_PathID);
            env.m_Scale = new Vector2(1f, 1f);
            env.m_Offset = Vector2.Zero;
            return new KeyValuePair<string, UnityTexEnv>(kv.Prop, env);
        }).ToArray();
        mat.m_SavedProperties.m_Floats = Array.Empty<KeyValuePair<string, float>>();
        mat.m_SavedProperties.m_Colors = new[] { new KeyValuePair<string, Color>("_Color", new Color(1f, 1f, 1f, 1f)) };
        return mat;
    }

    private static Mesh CreateSyntheticQuadMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
        mesh.m_Name = name;
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = new[] { -0.5f, 0f, -0.5f, 0.5f, 0f, -0.5f, 0.5f, 0f, 0.5f, -0.5f, 0f, 0.5f };
        mesh.m_Normals = new[] { 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f };
        mesh.m_UV0 = new[] { 0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 0, 2, 3 };
        var sub = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub.firstByte = 0;
        sub.indexCount = 6;
        sub.topology = GfxPrimitiveType.Triangles;
        sub.vertexCount = 4;
        mesh.m_SubMeshes = new[] { sub };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }

    private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject owner, long meshPathId)
    {
        var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
        mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, owner.m_PathID);
        mf.m_Mesh = CreatePPtr<Mesh>(sf, 0, meshPathId);
        return mf;
    }

    private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject owner, PPtr<Material>[] mats, bool enabled, byte castShadows)
    {
        var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
        mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, owner.m_PathID);
        mr.m_Enabled = enabled;
        mr.m_CastShadows = castShadows;
        mr.m_ReceiveShadows = 1;
        mr.m_Materials = mats;
        return mr;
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

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject? owner, MonoScript script, string name)
    {
        var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_Name = name;
        mb.m_GameObject = owner != null ? CreatePPtr<GameObject>(sf, 0, owner.m_PathID) : CreatePPtr<GameObject>(sf, 0, 0);
        mb.m_Enabled = 1;
        mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
        return mb;
    }

    private static TerrainLayer CreateSyntheticTerrainLayer(SerializedFile sf, long pathId, string name, Texture2D diffuse, Vector2 tileSize)
    {
        var layer = CreateSyntheticObject<TerrainLayer>(sf, pathId, ClassIDType.TerrainLayer);
        layer.m_Name = name;
        layer.m_DiffuseTexture = CreatePPtr<Texture2D>(sf, 0, diffuse.m_PathID);
        layer.m_TileSize = tileSize;
        layer.m_TileOffset = Vector2.Zero;
        layer.m_Specular = new Color(0f, 0f, 0f, 1f);
        layer.m_NormalScale = 1f;
        layer.m_DiffuseRemapMax = new Vector4(1f, 1f, 1f, 1f);
        layer.m_MaskMapRemapMax = new Vector4(1f, 1f, 1f, 1f);
        return layer;
    }

    private static TerrainData CreateSyntheticTerrainData(SerializedFile sf, long pathId, string name, int w, int h, Vector3 scale, short[] heights, byte[] holes)
    {
        var td = CreateSyntheticObject<TerrainData>(sf, pathId, ClassIDType.TerrainData);
        td.m_Name = name;
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Width = w,
            m_Height = h,
            m_Resolution = Math.Max(w, h),
            m_Scale = scale,
            m_Heights = heights,
            m_Holes = holes,
            m_EnableHolesTextureCompression = false
        };
        td.m_SplatDatabase = new TerrainSplatDatabase();
        td.m_DetailDatabase = new TerrainDetailDatabase();
        return td;
    }

    private static Terrain CreateSyntheticTerrain(SerializedFile sf, long pathId, GameObject owner, TerrainData td, int groupingId, bool allowAutoConnect)
    {
        var t = CreateSyntheticObject<Terrain>(sf, pathId, ClassIDType.Terrain);
        t.m_GameObject = CreatePPtr<GameObject>(sf, 0, owner.m_PathID);
        t.m_Enabled = 1;
        t.m_TerrainData = CreatePPtr<TerrainData>(sf, 0, td.m_PathID);
        t.m_MaterialTemplate = CreatePPtr<Material>(sf, 0, 0);
        t.m_DrawHeightmap = true;
        t.m_DrawTreesAndFoliage = true;
        t.m_ShadowCastingMode = 2;
        t.m_GroupingID = groupingId;
        t.m_RenderingLayerMask = 1;
        t.m_AllowAutoConnect = allowAutoConnect;
        return t;
    }
}
