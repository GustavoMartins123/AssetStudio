#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetStudio;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Scripting;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityEditorSrpRoundtripTests
{
    public const string SrpExportDirectoryVariable = "ASSETSTUDIO_SRP_ROUNDTRIP_EXPORT_DIR";

    [Fact]
    public void WholeSceneExport_UsesTheOwningPlayersScriptsWhenAssembliesHaveTheSameName()
    {
        var sources = new DiscoveredScriptSources();
        string player = Path.GetFullPath(Path.Combine("Main", "Player_Data"));
        string expected = Path.Combine(player, "Managed");
        sources.ManagedDirectories.Add(Path.GetFullPath(Path.Combine("Extra", "Player_Data", "Managed")));
        sources.ManagedDirectories.Add(expected + Path.DirectorySeparatorChar);
        sources.ManagedDirectories.Add(Path.GetFullPath(Path.Combine("Tools", "Player_Data", "Managed")));
        Assert.Equal(expected, SceneExportCoordinator.GetSceneManagedDirectory(sources, player));
        Assert.Null(SceneExportCoordinator.GetSceneManagedDirectory(sources, Path.GetFullPath("Other_Data")));
        Assert.Equal(3, sources.ManagedDirectories.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdditiveSceneExport_PreservesEachComponentOnlyProfileAndCountsScriptsOnce(bool missingFirstProfileFields)
    {
        string destination = CreateTempDirectory("AdditiveUrpProfiles");
        try
        {
            using var manager = new AssetsManager();
            var fields = new Dictionary<MonoBehaviour, OrderedDictionary>();
            static OrderedDictionary Pointer(long id) => new() { ["m_FileID"] = 0, ["m_PathID"] = id };
            MonoBehaviour Add(SerializedFile file, long id, string name, string type, OrderedDictionary data, long owner = 0)
            {
                var script = CreateSyntheticObject<MonoScript>(file, id + 100, ClassIDType.MonoScript);
                bool urp = type is "UniversalRenderPipelineAsset" or "UniversalRendererData";
                script.m_AssemblyName = urp ? "Unity.RenderPipelines.Universal.Runtime.dll" : "Example.Runtime.dll";
                script.m_Namespace = urp ? "UnityEngine.Rendering.Universal" : "Example.Rendering";
                script.m_Name = script.m_ClassName = type;
                var asset = CreateSyntheticObject<MonoBehaviour>(file, id, ClassIDType.MonoBehaviour);
                asset.m_Name = name;
                asset.m_Enabled = 1;
                asset.m_GameObject = CreatePPtr<GameObject>(file, 0, owner);
                asset.m_Script = CreatePPtr<MonoScript>(file, 0, script.m_PathID);
                fields.Add(asset, data);
                return asset;
            }

            var settings = CreateSyntheticSerializedFile(manager, "settings.assets", "2022.3.40f1");
            var pipeline = Add(settings, 10, "Pipeline", "UniversalRenderPipelineAsset",
                new() { ["m_RendererDataList"] = new[] { Pointer(11) }, ["m_DefaultRendererIndex"] = 0 });
            Add(settings, 11, "Renderer", "UniversalRendererData", new() { ["m_RendererFeatures"] = new[] { Pointer(12) } });
            Add(settings, 12, "Outline", "OutlineFeature", new() { ["m_Active"] = 1 });
            UnityAdditiveSceneDescriptor MakeScene(string name, int intensity)
            {
                var file = CreateSyntheticSerializedFile(manager, name, "2022.3.40f1");
                var root = BuildMeshScene(file, name, []);
                var component = Add(file, 13, "Target", "OutlineTarget", new() { ["profile"] = Pointer(14) }, root.m_PathID);
                Add(file, 14, name + "Profile", "OutlineProfile", new() { ["intensity"] = intensity });
                root.m_Components = [.. root.m_Components, CreatePPtr<Component>(file, 0, component.m_PathID)];
                return new UnityAdditiveSceneDescriptor { SceneName = name, ScenePath = $"Assets/{name}.unity", RootGameObjects = [root] };
            }

            var result = new UnityProjectExporterService().ExportAdditiveScenesToUnityProject(
                [MakeScene("Forest", 17), MakeScene("Harbor", 31)], new UnityProjectExportOptions
                {
                    SceneName = "Forest",
                    OutputDirectory = destination,
                    TargetRenderPipeline = UnityProjectRenderPipelineMode.Urp,
                    SourceUrpPipeline = pipeline,
                    PipelineFieldProvider = (mb, _) => missingFirstProfileFields && mb.m_Name == "ForestProfile" ? null : fields[mb],
                    MonoBehaviourFieldProvider = mb => fields[mb],
                    AlsoBuildUnityPackage = true
                });
            Assert.True(result.Success, result.ErrorMessage);
            var manifest = Assert.IsType<UnityProjectExportManifest>(result.Manifest);
            Assert.Equal(2, manifest.AdditiveScenes.Count);
            Assert.Equal(1, Assert.Single(manifest.ScriptsReferenced, s => s.ClassName == "OutlineFeature").InstanceCount);
            Assert.Equal(2, Assert.Single(manifest.ScriptsReferenced, s => s.ClassName == "OutlineTarget").InstanceCount);
            Assert.Equal(2, Assert.Single(manifest.ScriptsReferenced, s => s.ClassName == "OutlineProfile").InstanceCount);
            var package = UnityPackageExporterService.InspectUnityPackage(result.UnityPackagePath!);
            Assert.True(package.IsValid, package.ErrorMessage);
            foreach (var (name, intensity) in new[] { ("Forest", 17), ("Harbor", 31) })
            {
                var profile = Path.Combine(destination, "Assets", "Settings", name + "Profile.asset");
                var guid = ExtractMetaGuid(profile + ".meta");
                Assert.Contains(guid, package.Guids);
                var scene = Assert.Single(manifest.AdditiveScenes, entry => entry.SceneName == name);
                Assert.Contains(guid, scene.SharedAssetGuids);
                Assert.Contains($"profile: {{fileID: 11400000, guid: {guid}, type: 2}}",
                    File.ReadAllText(Path.Combine(destination, scene.AssetPath)));
                if (missingFirstProfileFields && name == "Forest")
                {
                    Assert.DoesNotContain("intensity:", File.ReadAllText(profile));
                    Assert.Contains(manifest.Diagnostics, d => d.Code == "UrpAssetFieldsUnavailable" && d.AssetName == "ForestProfile");
                }
                else
                {
                    Assert.Contains($"intensity: {intensity}", File.ReadAllText(profile));
                }
            }
        }
        finally
        {
            TryDeleteDirectory(destination);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WholeSceneExport_PreservesRendererFeaturesAndComponentReferencesInProjectAndPackage(bool includeScripts)
    {
        string destination = CreateTempDirectory("UrpFeatures");
        try
        {
            using var manager = new AssetsManager();
            var file = CreateSyntheticSerializedFile(manager, "level0", "2022.3.40f1");
            var root = BuildMeshScene(file, "SceneRoot", []);
            var fields = new Dictionary<MonoBehaviour, OrderedDictionary>();
            const string runtime = "Example.Rendering";
            const string universal = "UnityEngine.Rendering.Universal";
            const string assembly = "Assembly-CSharp.dll";
            MonoBehaviour AddAsset(long id, string name, string ns, string typeName, OrderedDictionary data, long owner = 0)
            {
                var script = CreateSyntheticObject<MonoScript>(file, id + 100, ClassIDType.MonoScript);
                script.m_Namespace = ns;
                script.m_ClassName = typeName;
                script.m_Name = typeName;
                script.m_AssemblyName = ns == runtime ? assembly : "Unity.RenderPipelines.Universal.Runtime.dll";
                var asset = CreateSyntheticObject<MonoBehaviour>(file, id, ClassIDType.MonoBehaviour);
                asset.m_Name = name;
                asset.m_Enabled = 1;
                asset.m_GameObject = CreatePPtr<GameObject>(file, 0, owner);
                asset.m_Script = CreatePPtr<MonoScript>(file, 0, script.m_PathID);
                fields.Add(asset, data);
                return asset;
            }
            static OrderedDictionary Pointer(long id) => new() { ["m_FileID"] = 0, ["m_PathID"] = id };
            var pipeline = AddAsset(10, "SourcePipeline", universal, "UniversalRenderPipelineAsset", new()
            {
                ["m_RendererDataList"] = new[] { Pointer(11), Pointer(12) },
                ["m_DefaultRendererIndex"] = 1,
                ["m_ShadowDistance"] = 735f
            });
            AddAsset(11, "FirstRenderer", universal, "UniversalRendererData", new()
            {
                ["m_RendererFeatures"] = Array.Empty<OrderedDictionary>()
            });
            AddAsset(12, "SecondRenderer", universal, "UniversalRendererData", new()
            {
                ["m_RendererFeatures"] = new[] { Pointer(14), Pointer(13) },
                ["m_RendererFeatureMap"] = new long[] { 456, -27 },
                ["shaders"] = new OrderedDictionary { ["copyDepthPS"] = Pointer(21) },
                ["m_RenderingMode"] = 2
            });
            AddAsset(13, "Outline", runtime, "OutlineFeature", new()
            {
                ["m_Active"] = 1, ["material"] = Pointer(20), ["settings"] = Pointer(16), ["shader"] = Pointer(19)
            });
            AddAsset(14, "DisabledOutline", runtime, "OutlineFeature", new() { ["m_Active"] = 0 });
            var component = AddAsset(15, "OutlineTarget", runtime, "OutlineTarget",
                new() { ["target"] = Pointer(root.m_PathID), ["profile"] = Pointer(16) }, root.m_PathID);
            AddAsset(16, "Profile", runtime, "OutlineProfile", new() { ["intensity"] = 0.625f });
            root.m_Components = [.. root.m_Components, CreatePPtr<Component>(file, 0, component.m_PathID)];
            var shader = CreateSyntheticShader(file, 19, "Universal Render Pipeline/Unlit");
            CreateSyntheticShader(file, 21, "Hidden/Universal Render Pipeline/CopyDepth");
            CreateSyntheticMaterial(file, 20, "OutlineMat", shader, [], [], [], 2000);
            const string source = "namespace Example.Rendering { public class OutlineTarget : UnityEngine.MonoBehaviour { public UnityEngine.GameObject target; public OutlineProfile profile; } }";
            const string profile = "namespace Example.Rendering { public class OutlineProfile : UnityEngine.ScriptableObject { public float intensity; } }";
            const string feature = """
                using UnityEngine;
                using UnityEngine.Rendering;
                using UnityEngine.Rendering.Universal;
                namespace Example.Rendering
                {
                    public class OutlineFeature : ScriptableRendererFeature
                    {
                        public Material material;
                        public Shader shader;
                        public OutlineProfile settings;
                        private OutlinePass pass;
                        public override void Create() => pass = new OutlinePass();
                        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
                        {
                            if (settings == null || material == null) return;
                            pass.intensity = settings.intensity;
                            renderer.EnqueuePass(pass);
                        }
                        private sealed class OutlinePass : ScriptableRenderPass
                        {
                            public float intensity;
                            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
                            {
                                var cmd = CommandBufferPool.Get();
                                cmd.SetGlobalFloat("_OutlineIntensity", intensity);
                                context.ExecuteCommandBuffer(cmd);
                                CommandBufferPool.Release(cmd);
                            }
                        }
                    }
                }
                """;
            static string ScriptGuid(string name) => UnityProjectExporterService.ComputeMonoScriptGuid(assembly, runtime, name);
            static UnityProjectScriptExportSummary WriteScripts(string path, System.Threading.CancellationToken token)
            {
                foreach (var (name, code) in new[] { ("OutlineFeature", feature), ("OutlineTarget", source), ("OutlineProfile", profile) })
                {
                    token.ThrowIfCancellationRequested();
                    File.WriteAllText(Path.Combine(path, name + ".cs"), code);
                    File.WriteAllText(Path.Combine(path, name + ".cs.meta"), UnityProjectGuidUtility.BuildMonoScriptMetaContent(ScriptGuid(name)));
                }
                return new UnityProjectScriptExportSummary { OutputDirectory = path, ExportedScriptFiles = 3, ExportedAssemblies = 1 };
            }
            var result = new UnityProjectExporterService().ExportSceneToUnityProject([root], new UnityProjectExportOptions
            {
                SceneName = "FeatureScene",
                OutputDirectory = destination,
                TargetRenderPipeline = UnityProjectRenderPipelineMode.Auto,
                SourceUrpPipeline = pipeline,
                MonoBehaviourFieldProvider = mb => fields[mb],
                IncludeScriptsCallback = includeScripts ? WriteScripts : null,
                AlsoBuildUnityPackage = true
            });
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("URP", result.Manifest!.EffectiveRenderPipeline);
            string settings = Path.Combine(destination, "Assets", "Settings");
            string Asset(string name) => File.ReadAllText(Path.Combine(settings, name + ".asset"));
            string GuidFor(string name) => ExtractMetaGuid(Path.Combine(settings, name + ".asset.meta"));
            Assert.Contains(GuidFor("ExportedUrpAsset"), File.ReadAllText(Path.Combine(destination, "ProjectSettings", "GraphicsSettings.asset")));
            Assert.Contains(GuidFor("ExportedUrpAsset"), File.ReadAllText(Path.Combine(destination, "ProjectSettings", "QualitySettings.asset")));
            string pipelineYaml = Asset("ExportedUrpAsset");
            Assert.Contains("SourcePipeline", pipelineYaml);
            Assert.Contains("m_DefaultRendererIndex: 1", pipelineYaml);
            Assert.Contains("m_ShadowDistance: 735", pipelineYaml);
            Assert.Contains(GuidFor("FirstRenderer"), pipelineYaml);
            Assert.Contains(GuidFor("SecondRenderer"), pipelineYaml);
            Assert.Contains("m_RendererFeatures: []", Asset("FirstRenderer"));
            string renderer = Asset("SecondRenderer");
            Assert.Contains("m_RendererFeatures:\n  - {fileID: 456}\n  - {fileID: -27}", renderer);
            Assert.Contains("m_RendererFeatureMap: c801000000000000e5ffffffffffffff", renderer);
            Assert.Contains("--- !u!114 &456", renderer);
            Assert.Contains("--- !u!114 &-27", renderer);
            Assert.Contains("m_Active: 0", renderer);
            Assert.Contains("m_Active: 1", renderer);
            Assert.Contains("m_RenderingMode: 2", renderer);
            Assert.Contains("copyDepthPS: {fileID: 4800000, guid: d6dae50ee9e1bfa4db75f19f99355220, type: 3}", renderer);
            Assert.Contains(ScriptGuid("OutlineFeature"), renderer);
            Assert.Contains($"shader: {{fileID: 4800000, guid: {UnityProjectExporterService.UrpUnlitShaderGuid}, type: 3}}", renderer);
            Assert.Contains(GuidFor("Profile"), renderer);
            Assert.Contains(ExtractMetaGuid(Path.Combine(destination, "Assets", "Materials", "OutlineMat.mat.meta")), renderer);
            Assert.Contains("intensity: 0.625", Asset("Profile"));
            string scene = File.ReadAllText(result.SceneFilePath!);
            string rootFileId = Regex.Match(scene, @"--- !u!1 &(\d+)").Groups[1].Value;
            Assert.NotEmpty(rootFileId);
            Assert.Contains($"target: {{fileID: {rootFileId}}}", scene);
            Assert.Contains(GuidFor("Profile"), scene);
            Assert.Contains(ScriptGuid("OutlineTarget"), scene);
            Assert.Contains(result.Manifest.ScriptsReferenced, s => s.Namespace == runtime && s.Assembly == assembly
                && s.ClassName == "OutlineFeature" && s.InstanceCount == 2 && s.DeterministicGuid == ScriptGuid(s.ClassName));
            var package = UnityPackageExporterService.InspectUnityPackage(result.UnityPackagePath!);
            Assert.True(package.IsValid, package.ErrorMessage);
            Assert.Contains("Assets/Settings/SecondRenderer.asset", package.Pathnames);
            Assert.Contains("Assets/Settings/ExportedUrpAsset.asset", package.Pathnames);
            Assert.Contains("Assets/Settings/Profile.asset", package.Pathnames);
            Assert.Contains("Assets/Materials/OutlineMat.mat", package.Pathnames);
            var payloads = new Dictionary<string, string>();
            using var archive = new GZipStream(File.OpenRead(result.UnityPackagePath!), CompressionMode.Decompress);
            using var tar = new TarReader(archive);
            while (tar.GetNextEntry() is { } entry)
            {
                if (!entry.Name.EndsWith("/asset", StringComparison.Ordinal) || entry.DataStream == null) continue;
                using var reader = new StreamReader(entry.DataStream);
                payloads.Add(entry.Name[..^6], reader.ReadToEnd());
            }
            Assert.Equal(renderer, payloads[GuidFor("SecondRenderer")]);
            if (includeScripts)
            {
                Assert.Equal(feature, payloads[ScriptGuid("OutlineFeature")]);
                Assert.Equal(source, payloads[ScriptGuid("OutlineTarget")]);
                Assert.Equal(profile, payloads[ScriptGuid("OutlineProfile")]);
                Assert.DoesNotContain(result.Manifest.Diagnostics, d => d.Code == "UrpScriptUnavailable");
            }
            else
            {
                Assert.DoesNotContain(ScriptGuid("OutlineFeature"), package.Guids);
                Assert.Contains(result.Manifest.Diagnostics, d => d.Code == "UrpScriptUnavailable" && d.AssetName == "OutlineFeature");
            }
        }
        finally
        {
            TryDeleteDirectory(destination);
        }
    }

    [Fact]
    public void OfficialSrpShaderAndPipelineScriptGuids_MatchVerifiedUnityPackageAssets()
    {
        var allGuids = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(UnityProjectExporterService.UrpLitShaderGuid)] = UnityProjectExporterService.UrpLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpSimpleLitShaderGuid)] = UnityProjectExporterService.UrpSimpleLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpUnlitShaderGuid)] = UnityProjectExporterService.UrpUnlitShaderGuid,
            [nameof(UnityProjectExporterService.UrpBakedLitShaderGuid)] = UnityProjectExporterService.UrpBakedLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpComplexLitShaderGuid)] = UnityProjectExporterService.UrpComplexLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpTerrainLitShaderGuid)] = UnityProjectExporterService.UrpTerrainLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpParticlesLitShaderGuid)] = UnityProjectExporterService.UrpParticlesLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpParticlesSimpleLitShaderGuid)] = UnityProjectExporterService.UrpParticlesSimpleLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpParticlesUnlitShaderGuid)] = UnityProjectExporterService.UrpParticlesUnlitShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpriteLitShaderGuid)] = UnityProjectExporterService.UrpSpriteLitShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpriteUnlitShaderGuid)] = UnityProjectExporterService.UrpSpriteUnlitShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpriteMaskShaderGuid)] = UnityProjectExporterService.UrpSpriteMaskShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpeedTree7ShaderGuid)] = UnityProjectExporterService.UrpSpeedTree7ShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpeedTree7BillboardShaderGuid)] = UnityProjectExporterService.UrpSpeedTree7BillboardShaderGuid,
            [nameof(UnityProjectExporterService.UrpSpeedTree8ShaderGuid)] = UnityProjectExporterService.UrpSpeedTree8ShaderGuid,
            [nameof(UnityProjectExporterService.UrpAssetVersionScriptGuid)] = UnityProjectExporterService.UrpAssetVersionScriptGuid,
            [nameof(UnityProjectExporterService.HdrpLitShaderGuid)] = UnityProjectExporterService.HdrpLitShaderGuid,
            [nameof(UnityProjectExporterService.HdrpLitTessellationShaderGuid)] = UnityProjectExporterService.HdrpLitTessellationShaderGuid,
            [nameof(UnityProjectExporterService.HdrpLayeredLitShaderGuid)] = UnityProjectExporterService.HdrpLayeredLitShaderGuid,
            [nameof(UnityProjectExporterService.HdrpLayeredLitTessellationShaderGuid)] = UnityProjectExporterService.HdrpLayeredLitTessellationShaderGuid,
            [nameof(UnityProjectExporterService.HdrpUnlitShaderGuid)] = UnityProjectExporterService.HdrpUnlitShaderGuid,
            [nameof(UnityProjectExporterService.HdrpTerrainLitShaderGuid)] = UnityProjectExporterService.HdrpTerrainLitShaderGuid,
            [nameof(UnityProjectExporterService.HdrpDecalShaderGuid)] = UnityProjectExporterService.HdrpDecalShaderGuid,
            [nameof(UnityProjectExporterService.HdrpAxfShaderGuid)] = UnityProjectExporterService.HdrpAxfShaderGuid,
            [nameof(UnityProjectExporterService.HdrpAssetVersionScriptGuid)] = UnityProjectExporterService.HdrpAssetVersionScriptGuid,
            [nameof(UnityProjectExporterService.UrpPipelineAssetScriptGuid)] = UnityProjectExporterService.UrpPipelineAssetScriptGuid,
            [nameof(UnityProjectExporterService.UrpRendererDataScriptGuid)] = UnityProjectExporterService.UrpRendererDataScriptGuid,
            [nameof(UnityProjectExporterService.UrpDefaultPostProcessDataGuid)] = UnityProjectExporterService.UrpDefaultPostProcessDataGuid,
            [nameof(UnityProjectExporterService.HdrpPipelineAssetScriptGuid)] = UnityProjectExporterService.HdrpPipelineAssetScriptGuid
        };

        var hex32 = new Regex("^[0-9a-f]{32}$", RegexOptions.Compiled);
        foreach (var (name, guid) in allGuids)
        {
            Assert.True(hex32.IsMatch(guid), $"SRP GUID '{name}' is not a valid 32-char lowercase hex GUID: '{guid}'.");
        }

        Assert.Equal(allGuids.Count, allGuids.Values.Distinct(StringComparer.Ordinal).Count());

        // Lock exact Unity BuiltInPackage GUIDs verified across Unity 2022.3, 6000.0, and 6000.3.
        Assert.Equal("933532a4fcc9baf4fa0491de14d08ed7", UnityProjectExporterService.UrpLitShaderGuid);
        Assert.Equal("650dd9526735d5b46b79224bc6e94025", UnityProjectExporterService.UrpUnlitShaderGuid);
        Assert.Equal("d0353a89b1f911e48b9e16bdc9f2e058", UnityProjectExporterService.UrpAssetVersionScriptGuid);
        Assert.Equal("bf2edee5c58d82540a51f03df9d42094", UnityProjectExporterService.UrpPipelineAssetScriptGuid);
        Assert.Equal("de640fe3d0db1804a85f9fc8f5cadab6", UnityProjectExporterService.UrpRendererDataScriptGuid);
        Assert.Equal("41439944d30ece34e96484bdb6645b55", UnityProjectExporterService.UrpDefaultPostProcessDataGuid);
        Assert.Equal("6e4ae4064600d784cac1e41a9e6f2e59", UnityProjectExporterService.HdrpLitShaderGuid);
        Assert.Equal("c4edd00ff2db5b24391a4fcb1762e459", UnityProjectExporterService.HdrpUnlitShaderGuid);
        Assert.Equal("da692e001514ec24dbc4cca1949ff7e8", UnityProjectExporterService.HdrpAssetVersionScriptGuid);
        Assert.Equal("0cf1dab834d4ec34195b920ea7bbf9ec", UnityProjectExporterService.HdrpPipelineAssetScriptGuid);
    }

    [Theory]
    [InlineData("2022.3.62f3", "14.0.12", 11)]
    [InlineData("6000.0.85f2", "17.0.4", 12)]
    [InlineData("6000.3.18f1", "17.3.0", 13)]
    [InlineData("6000.5.10f1", "17.5.0", 13)]
    public void UrpProjectRoundtrip_AllShaderFamiliesSurfaceBlendsKeywordsAndPipelineAssets_MatchUnitySchema(
        string unityVersion,
        string expectedUrpVersion,
        int expectedAssetVersion)
    {
        var tempRoot = CreateTempDirectory("srp_rt_urp");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", unityVersion);

            var albedo = CreateSolidRgbaTexture2D(sf, 10, "T_Main_Diffuse", 210, 175, 135, 255);
            var normal = CreateSolidRgbaTexture2D(sf, 11, "T_Main_Normal", 128, 180, 240, 255);
            var metallic = CreateSolidRgbaTexture2D(sf, 12, "T_Main_Metallic", 220, 255, 0, 200);
            var mask = CreateSolidRgbaTexture2D(sf, 13, "T_Main_MaskMap", 210, 230, 0, 190);
            var occlusion = CreateSolidRgbaTexture2D(sf, 14, "T_Main_AO", 190, 190, 190, 255);
            var emission = CreateSolidRgbaTexture2D(sf, 15, "T_Main_Emission", 255, 140, 40, 255);
            var sgDiff = CreateSolidRgbaTexture2D(sf, 16, "CliffRock_01_Diffuse", 170, 160, 150, 255);
            var sgNorm = CreateSolidRgbaTexture2D(sf, 17, "CliffRock_01_Normal", 128, 128, 255, 255);
            var sgMix = CreateSolidRgbaTexture2D(sf, 18, "CliffRock_01_Mix", 180, 240, 0, 160);
            var dissolveTex = CreateSolidRgbaTexture2D(sf, 19, "Tex_dissolve_noise", 120, 120, 120, 255);

            var materials = new List<Material>
            {
                // Native URP shaders
                CreateSyntheticMaterial(sf, 100, "Mat_UrpLit_Opaque",
                    CreateSyntheticShader(sf, 200, "Universal Render Pipeline/Lit"),
                    new[] { ("_BaseMap", albedo), ("_BumpMap", normal), ("_MetallicGlossMap", metallic), ("_OcclusionMap", occlusion), ("_EmissionMap", emission) },
                    new[] { ("_BaseColor", new Color(0.9f, 0.8f, 0.7f, 1f)), ("_EmissionColor", new Color(1.2f, 0.5f, 0.2f, 1f)) },
                    new[] { ("_Surface", 0f), ("_Smoothness", 0.75f), ("_Metallic", 0.85f), ("_BumpScale", 1.1f) },
                    2000, new[] { "_NORMALMAP", "_METALLICSPECGLOSSMAP", "_OCCLUSIONMAP", "_EMISSION" }),

                CreateSyntheticMaterial(sf, 101, "Mat_UrpLit_Cutout",
                    CreateSyntheticShader(sf, 201, "Universal Render Pipeline/Lit"),
                    new[] { ("_BaseMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.8f, 0.9f, 0.7f, 1f)) },
                    new[] { ("_Surface", 0f), ("_AlphaClip", 1f), ("_Cutoff", 0.42f) },
                    2450, new[] { "_ALPHATEST_ON" }, tags: new[] { ("RenderType", "TransparentCutout") }),

                CreateSyntheticMaterial(sf, 102, "Mat_UrpSimpleLit",
                    CreateSyntheticShader(sf, 202, "Universal Render Pipeline/Simple Lit"),
                    new[] { ("_BaseMap", albedo), ("_BumpMap", normal) },
                    new[] { ("_BaseColor", new Color(0.85f, 0.85f, 0.95f, 1f)) },
                    new[] { ("_Surface", 0f) }, 2000),

                CreateSyntheticMaterial(sf, 103, "Mat_UrpUnlit",
                    CreateSyntheticShader(sf, 203, "Universal Render Pipeline/Unlit"),
                    new[] { ("_BaseMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.3f, 0.8f, 0.9f, 1f)) },
                    Array.Empty<(string, float)>(), 2000),

                CreateSyntheticMaterial(sf, 104, "Mat_UrpTerrainLit",
                    CreateSyntheticShader(sf, 204, "Universal Render Pipeline/Terrain/Lit"),
                    new[] { ("_BaseMap", albedo) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), 2000),

                // Cross-mapped Legacy Particles Additive with stale opaque floats & white _Color + colored _TintColor
                CreateSyntheticMaterial(sf, 105, "Mat_LegacyParticles_Additive",
                    CreateSyntheticShader(sf, 205, "Legacy Shaders/Particles/Additive"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_Color", new Color(1f, 1f, 1f, 1f)), ("_TintColor", new Color(0.8f, 0.4f, 0.2f, 0.5f)) },
                    new[] { ("_Mode", 0f), ("_SrcBlend", 1f), ("_DstBlend", 0f), ("_ZWrite", 1f) },
                    -1,
                    invalidKeywords: new[] { "_SURFACE_TYPE_TRANSPARENT", "_LEGACY_UNUSED" },
                    tags: new[] { ("RenderType", "Opaque") }),

                CreateSyntheticMaterial(sf, 106, "Mat_LegacyParticles_AlphaBlended",
                    CreateSyntheticShader(sf, 206, "Legacy Shaders/Particles/Alpha Blended"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_TintColor", new Color(0.6f, 0.7f, 0.8f, 0.45f)) },
                    Array.Empty<(string, float)>(), -1),

                CreateSyntheticMaterial(sf, 107, "Mat_LegacyParticles_Multiply",
                    CreateSyntheticShader(sf, 207, "Legacy Shaders/Particles/Multiply"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f)) },
                    Array.Empty<(string, float)>(), -1),

                // Cross-mapped Built-in Standard Cutout & Transparent with unset queue (-1)
                CreateSyntheticMaterial(sf, 108, "Mat_BuiltInStd_Cutout",
                    CreateSyntheticShader(sf, 208, "Standard"),
                    new[] { ("_MainTex", albedo), ("_BumpMap", normal) },
                    new[] { ("_Color", new Color(0.75f, 0.55f, 0.35f, 1f)) },
                    new[] { ("_Mode", 1f), ("_Cutoff", 0.35f), ("_Glossiness", 0.65f) }, -1),

                CreateSyntheticMaterial(sf, 109, "Mat_BuiltInStd_Transparent",
                    CreateSyntheticShader(sf, 209, "Standard"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_Color", new Color(0.4f, 0.6f, 0.9f, 0.5f)) },
                    new[] { ("_Mode", 3f), ("_SrcBlend", 1f), ("_DstBlend", 0f), ("_ZWrite", 1f) }, -1),

                // Cross-mapped Built-in Sprites/Default -> URP/2D/Sprite-Unlit-Default
                CreateSyntheticMaterial(sf, 110, "Mat_BuiltInSprite",
                    CreateSyntheticShader(sf, 210, "Sprites/Default"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_Color", new Color(0.95f, 0.85f, 0.75f, 1f)) },
                    Array.Empty<(string, float)>(), 3000),

                // Cross-mapped HDRP/Lit (Additive + MaskMap) & HDRP/Lit (Premultiply) & HDRP/Unlit -> URP
                CreateSyntheticMaterial(sf, 111, "Mat_HdrpLit_AdditiveToUrp",
                    CreateSyntheticShader(sf, 211, "HDRP/Lit"),
                    new[] { ("_BaseColorMap", albedo), ("_NormalMap", normal), ("_MaskMap", mask), ("_EmissiveColorMap", emission) },
                    new[] { ("_BaseColor", new Color(0.6f, 0.8f, 0.9f, 0.7f)), ("_EmissiveColor", new Color(0.3f, 0.9f, 1.1f, 1f)) },
                    new[] { ("_SurfaceType", 1f), ("_BlendMode", 1f), ("_DoubleSidedEnable", 1f), ("_NormalScale", 1.2f) },
                    -1,
                    invalidKeywords: new[] { "_NORMALMAP", "_METALLICSPECGLOSSMAP", "_EMISSION" }),

                CreateSyntheticMaterial(sf, 112, "Mat_HdrpLit_PremulToUrp",
                    CreateSyntheticShader(sf, 212, "HDRP/Lit"),
                    new[] { ("_BaseColorMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.9f, 0.9f, 1f, 0.6f)) },
                    new[] { ("_SurfaceType", 1f), ("_BlendMode", 4f) }, -1),

                CreateSyntheticMaterial(sf, 113, "Mat_HdrpUnlit_ToUrp",
                    CreateSyntheticShader(sf, 213, "HDRP/Unlit"),
                    new[] { ("_UnlitColorMap", albedo) },
                    new[] { ("_UnlitColor", new Color(0.9f, 0.3f, 0.6f, 1f)) },
                    new[] { ("_SurfaceType", 0f) }, 2000),

                // Custom mesh shader with "Terrain" in name must NOT route to URP/Terrain/Lit
                CreateSyntheticMaterial(sf, 114, "Mat_CustomTerrainMesh",
                    CreateSyntheticShader(sf, 214, "Custom/TerrainMesh"),
                    new[] { ("_DiffuseAtlas", albedo), ("_NormalAtlas", normal), ("_MaskAtlas", mask) },
                    new[] { ("_Color", new Color(0.8f, 0.8f, 0.8f, 1f)) },
                    Array.Empty<(string, float)>(), 2000),

                // ShaderGraph auto-generated Texture2D_* slots + non-semantic _DissolveTexture exclusion
                CreateSyntheticMaterial(sf, 115, "CliffRock_01",
                    CreateSyntheticShader(sf, 215, "Shader Graphs/EnvironmentRock"),
                    new[] { ("Texture2D_7A4467E", sgDiff), ("Texture2D_9B6BC605", sgNorm), ("Texture2D_4882045C", sgMix), ("_DissolveTexture", dissolveTex) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), -1)
            };

            var rootGo = BuildMeshScene(sf, "UrpRoundtripRoot", materials);
            var outDir = ResolveExportDirectory(tempRoot, $"srp-urp-{unityVersion}");

            var res = new UnityProjectExporterService().ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = outDir,
                    SceneName = "UrpRoundtripScene",
                    UnityVersion = unityVersion,
                    TargetRenderPipeline = UnityProjectRenderPipelineMode.Urp,
                    WriteManifest = true
                });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal("URP", res.Manifest!.EffectiveRenderPipeline);

            // 1) Package manifest version check
            var pkgManifest = File.ReadAllText(Path.Combine(outDir, "Packages", "manifest.json"));
            Assert.Contains($"\"com.unity.render-pipelines.universal\": \"{expectedUrpVersion}\"", pkgManifest);

            // 2) Active SRP pipeline assets + ProjectSettings wiring
            var urpAssetPath = Path.Combine(outDir, "Assets", "Settings", "ExportedUrpAsset.asset");
            var urpAssetMetaPath = urpAssetPath + ".meta";
            var urpRendererPath = Path.Combine(outDir, "Assets", "Settings", "ExportedUrpRenderer.asset");
            var urpRendererMetaPath = urpRendererPath + ".meta";
            var graphicsPath = Path.Combine(outDir, "ProjectSettings", "GraphicsSettings.asset");
            var qualityPath = Path.Combine(outDir, "ProjectSettings", "QualitySettings.asset");

            Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Settings.meta")));
            Assert.True(File.Exists(urpAssetPath));
            Assert.True(File.Exists(urpAssetMetaPath));
            Assert.True(File.Exists(urpRendererPath));
            Assert.True(File.Exists(urpRendererMetaPath));
            Assert.True(File.Exists(graphicsPath));
            Assert.True(File.Exists(qualityPath));

            var pipelineGuid = ExtractMetaGuid(urpAssetMetaPath);
            var rendererGuid = ExtractMetaGuid(urpRendererMetaPath);
            var urpAssetYaml = File.ReadAllText(urpAssetPath);
            var urpRendererYaml = File.ReadAllText(urpRendererPath);
            var graphicsYaml = File.ReadAllText(graphicsPath);
            var qualityYaml = File.ReadAllText(qualityPath);

            Assert.Contains($"guid: {UnityProjectExporterService.UrpPipelineAssetScriptGuid}, type: 3", urpAssetYaml);
            Assert.Contains($"k_AssetVersion: {expectedAssetVersion}", urpAssetYaml);
            Assert.Contains($"k_AssetPreviousVersion: {expectedAssetVersion}", urpAssetYaml);
            Assert.Contains($"guid: {rendererGuid}, type: 2", urpAssetYaml);
            Assert.Contains($"guid: {UnityProjectExporterService.UrpRendererDataScriptGuid}, type: 3", urpRendererYaml);
            Assert.Contains($"guid: {UnityProjectExporterService.UrpDefaultPostProcessDataGuid}, type: 2", urpRendererYaml);
            Assert.Contains($"m_CustomRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}", graphicsYaml);
            Assert.Contains($"customRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}", qualityYaml);

            // 3) Validate every exported material has no Built-in fallback, no invalid/valid keyword overlap, and URP AssetVersion
            var materialsDir = Path.Combine(outDir, "Assets", "Materials");
            foreach (var matFile in Directory.GetFiles(materialsDir, "*.mat"))
            {
                var yaml = File.ReadAllText(matFile);
                Assert.DoesNotContain("{fileID: 46,", yaml);
                Assert.Contains(UnityProjectExporterService.UrpAssetVersionScriptGuid, yaml);
                Assert.DoesNotContain(UnityProjectExporterService.HdrpAssetVersionScriptGuid, yaml);
                AssertNoKeywordOverlap(yaml, Path.GetFileName(matFile));
            }

            // 4) Legacy Particles Additive / Alpha / Multiply fidelity
            var addYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_LegacyParticles_Additive.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpParticlesUnlitShaderGuid}, type: 3", addYaml);
            Assert.Contains("- _Surface: 1", addYaml);
            Assert.Contains("- _Blend: 2", addYaml);
            Assert.Contains("- _SrcBlend: 5", addYaml);
            Assert.Contains("- _DstBlend: 1", addYaml);
            Assert.Contains("- _ZWrite: 0", addYaml);
            Assert.Contains("m_CustomRenderQueue: 3000", addYaml);
            Assert.Contains("RenderType: Transparent", addYaml);
            Assert.Contains("- _SURFACE_TYPE_TRANSPARENT", addYaml);
            Assert.Contains("- _BaseColor: {r: 0.8, g: 0.4, b: 0.2, a: 0.5}", addYaml);

            var alphaYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_LegacyParticles_AlphaBlended.mat"));
            Assert.Contains("- _Surface: 1", alphaYaml);
            Assert.Contains("- _Blend: 0", alphaYaml);
            Assert.Contains("- _SrcBlend: 5", alphaYaml);
            Assert.Contains("- _DstBlend: 10", alphaYaml);
            Assert.Contains("- _ZWrite: 0", alphaYaml);
            Assert.Contains("m_CustomRenderQueue: 3000", alphaYaml);
            Assert.Contains("- _BaseColor: {r: 0.6, g: 0.7, b: 0.8, a: 0.45}", alphaYaml);

            var mulYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_LegacyParticles_Multiply.mat"));
            Assert.Contains("- _Surface: 1", mulYaml);
            Assert.Contains("- _Blend: 3", mulYaml);
            Assert.Contains("- _SrcBlend: 2", mulYaml);
            Assert.Contains("- _DstBlend: 0", mulYaml);
            Assert.Contains("- _ALPHAMODULATE_ON", mulYaml);
            Assert.Contains("m_CustomRenderQueue: 3000", mulYaml);

            // 5) Built-in Standard Cutout & Transparent queues/blends
            var stdCutoutYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_BuiltInStd_Cutout.mat"));
            Assert.Contains("m_CustomRenderQueue: 2450", stdCutoutYaml);
            Assert.Contains("- _AlphaClip: 1", stdCutoutYaml);
            Assert.Contains("- _ALPHATEST_ON", stdCutoutYaml);

            var stdTransYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_BuiltInStd_Transparent.mat"));
            Assert.Contains("m_CustomRenderQueue: 3000", stdTransYaml);
            Assert.Contains("- _Surface: 1", stdTransYaml);
            Assert.Contains("- _Blend: 1", stdTransYaml);
            Assert.Contains("- _SrcBlend: 1", stdTransYaml);
            Assert.Contains("- _DstBlend: 10", stdTransYaml);
            Assert.Contains("- _ALPHAPREMULTIPLY_ON", stdTransYaml);

            // 6) Sprite-Unlit-Default binds _MainTex & _Color
            var spriteYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_BuiltInSprite.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpSpriteUnlitShaderGuid}, type: 3", spriteYaml);
            Assert.Contains("- _MainTex:", spriteYaml);
            Assert.Contains("- _Color:", spriteYaml);

            // 7) HDRP -> URP cross-mapping: _MaskMap -> _MetallicGlossMap, Additive/Premultiply direction, _UnlitColor -> _BaseColor
            var hdrpAddToUrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_HdrpLit_AdditiveToUrp.mat"));
            Assert.Contains("- _MetallicGlossMap:", hdrpAddToUrp);
            Assert.Contains("- _METALLICSPECGLOSSMAP", hdrpAddToUrp);
            Assert.Contains("- _Blend: 2", hdrpAddToUrp);
            Assert.Contains("- _SrcBlend: 5", hdrpAddToUrp);
            Assert.Contains("- _DstBlend: 1", hdrpAddToUrp);
            Assert.Contains("m_CustomRenderQueue: 3000", hdrpAddToUrp);

            var hdrpPremulToUrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_HdrpLit_PremulToUrp.mat"));
            Assert.Contains("- _Blend: 1", hdrpPremulToUrp);
            Assert.Contains("- _ALPHAPREMULTIPLY_ON", hdrpPremulToUrp);

            var hdrpUnlitToUrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_HdrpUnlit_ToUrp.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpUnlitShaderGuid}, type: 3", hdrpUnlitToUrp);
            Assert.Contains("- _BaseMap:", hdrpUnlitToUrp);
            Assert.Contains("- _BaseColor: {r: 0.9, g: 0.3, b: 0.6, a: 1}", hdrpUnlitToUrp);

            // 8) Custom/TerrainMesh routes to URP/Lit (NOT Terrain/Lit) and binds atlas textures
            var customTerrainYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_CustomTerrainMesh.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpLitShaderGuid}, type: 3", customTerrainYaml);
            Assert.DoesNotContain(UnityProjectExporterService.UrpTerrainLitShaderGuid, customTerrainYaml);
            Assert.Contains("- _BaseMap:", customTerrainYaml);
            Assert.Contains("- _BumpMap:", customTerrainYaml);
            Assert.Contains("- _MetallicGlossMap:", customTerrainYaml);

            // 9) ShaderGraph Texture2D_* fallback binds Diffuse/Normal/Mix slots and ignores _DissolveTexture
            var sgYaml = File.ReadAllText(Path.Combine(materialsDir, "CliffRock_01.mat"));
            Assert.Contains("- _BaseMap:", sgYaml);
            Assert.Contains("- _BumpMap:", sgYaml);
            Assert.Contains("- _MetallicGlossMap:", sgYaml);
            Assert.Contains("- _NORMALMAP", sgYaml);
            Assert.Contains("- _METALLICSPECGLOSSMAP", sgYaml);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Theory]
    [InlineData("2022.3.62f3", "14.0.12")]
    [InlineData("6000.0.85f2", "17.0.4")]
    [InlineData("6000.3.18f1", "17.3.0")]
    public void HdrpProjectRoundtrip_AllShaderFamiliesUnlitMaskQueueAssetVersionAndPipelineAssets_MatchUnitySchema(
        string unityVersion,
        string expectedHdrpVersion)
    {
        var tempRoot = CreateTempDirectory("srp_rt_hdrp");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", unityVersion);

            var albedo = CreateSolidRgbaTexture2D(sf, 10, "T_Hdrp_Diffuse", 200, 170, 140, 255);
            var normal = CreateSolidRgbaTexture2D(sf, 11, "T_Hdrp_Normal", 128, 175, 240, 255);
            var mask = CreateSolidRgbaTexture2D(sf, 12, "T_Hdrp_Mask", 220, 240, 0, 185);
            var emission = CreateSolidRgbaTexture2D(sf, 13, "T_Hdrp_Emissive", 60, 190, 255, 255);
            var sgDiff = CreateSolidRgbaTexture2D(sf, 14, "HillStone_02_Diffuse", 150, 155, 160, 255);
            var sgNorm = CreateSolidRgbaTexture2D(sf, 15, "HillStone_02_Normal", 128, 128, 255, 255);
            var sgMix = CreateSolidRgbaTexture2D(sf, 16, "HillStone_02_Mix", 190, 245, 0, 175);

            var materials = new List<Material>
            {
                CreateSyntheticMaterial(sf, 100, "Mat_HdrpLit_Opaque",
                    CreateSyntheticShader(sf, 200, "HDRP/Lit"),
                    new[] { ("_BaseColorMap", albedo), ("_NormalMap", normal), ("_MaskMap", mask), ("_EmissiveColorMap", emission) },
                    new[] { ("_BaseColor", new Color(0.9f, 0.85f, 0.8f, 1f)), ("_EmissiveColor", new Color(0.2f, 0.8f, 1.2f, 1f)) },
                    new[] { ("_SurfaceType", 0f), ("_Smoothness", 0.72f), ("_Metallic", 0.85f) },
                    2225, new[] { "_NORMALMAP", "_NORMALMAP_TANGENT_SPACE", "_MASKMAP", "_EMISSIVE_COLOR_MAP" }),

                CreateSyntheticMaterial(sf, 101, "Mat_HdrpLit_Cutout",
                    CreateSyntheticShader(sf, 201, "HDRP/Lit"),
                    new[] { ("_BaseColorMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.8f, 0.9f, 0.6f, 1f)) },
                    new[] { ("_SurfaceType", 0f), ("_AlphaCutoffEnable", 1f), ("_AlphaCutoff", 0.45f) },
                    -1),

                CreateSyntheticMaterial(sf, 102, "Mat_HdrpUnlit_Native",
                    CreateSyntheticShader(sf, 202, "HDRP/Unlit"),
                    new[] { ("_UnlitColorMap", albedo) },
                    new[] { ("_UnlitColor", new Color(0.4f, 0.9f, 0.5f, 1f)) },
                    new[] { ("_SurfaceType", 0f) }, 2000),

                CreateSyntheticMaterial(sf, 103, "Mat_HdrpDecal",
                    CreateSyntheticShader(sf, 203, "HDRP/Decal"),
                    new[] { ("_BaseColorMap", albedo), ("_NormalMap", normal), ("_MaskMap", mask) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), 2000),

                CreateSyntheticMaterial(sf, 104, "Mat_HdrpTerrainLit",
                    CreateSyntheticShader(sf, 204, "HDRP/TerrainLit"),
                    new[] { ("_BaseColorMap", albedo) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), 2225),

                // Cross-mapped Unlit variants -> HDRP/Unlit MUST bind _UnlitColorMap + _UnlitColor!
                CreateSyntheticMaterial(sf, 105, "Mat_UrpUnlit_ToHdrp",
                    CreateSyntheticShader(sf, 205, "Universal Render Pipeline/Unlit"),
                    new[] { ("_BaseMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.3f, 0.7f, 0.9f, 1f)) },
                    new[] { ("_Surface", 0f) }, 2000),

                CreateSyntheticMaterial(sf, 106, "Mat_BuiltInUnlit_ToHdrp",
                    CreateSyntheticShader(sf, 206, "Unlit/Texture"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_Color", new Color(0.8f, 0.5f, 0.2f, 1f)) },
                    Array.Empty<(string, float)>(), 2000),

                CreateSyntheticMaterial(sf, 107, "Mat_BuiltInSprite_ToHdrp",
                    CreateSyntheticShader(sf, 207, "Sprites/Default"),
                    new[] { ("_MainTex", albedo) },
                    new[] { ("_Color", new Color(0.95f, 0.85f, 0.75f, 1f)) },
                    Array.Empty<(string, float)>(), 3000),

                // Cross-mapped URP/Lit Additive & Premultiply -> HDRP/Lit exact _BlendMode + keywords + queue
                CreateSyntheticMaterial(sf, 108, "Mat_UrpLit_AdditiveToHdrp",
                    CreateSyntheticShader(sf, 208, "Universal Render Pipeline/Lit"),
                    new[] { ("_BaseMap", albedo), ("_BumpMap", normal), ("_MetallicGlossMap", mask) },
                    new[] { ("_BaseColor", new Color(1f, 0.7f, 0.3f, 0.75f)) },
                    new[] { ("_Surface", 1f), ("_Blend", 2f), ("_Cull", 0f) },
                    -1,
                    invalidKeywords: new[] { "_DOUBLESIDED_ON", "_NORMALMAP_TANGENT_SPACE" }),

                CreateSyntheticMaterial(sf, 109, "Mat_UrpLit_PremulToHdrp",
                    CreateSyntheticShader(sf, 209, "Universal Render Pipeline/Lit"),
                    new[] { ("_BaseMap", albedo) },
                    new[] { ("_BaseColor", new Color(0.6f, 0.8f, 1f, 0.65f)) },
                    new[] { ("_Surface", 1f), ("_Blend", 1f) }, -1),

                // Custom mesh shader with "Terrain" in name must route to HDRP/Lit (NOT HDRP/TerrainLit)
                CreateSyntheticMaterial(sf, 110, "Mat_CustomTerrainMesh_Hdrp",
                    CreateSyntheticShader(sf, 210, "Custom/TerrainMesh"),
                    new[] { ("_DiffuseAtlas", albedo), ("_NormalAtlas", normal), ("_MaskAtlas", mask) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), 2000),

                // ShaderGraph Texture2D_* fallback
                CreateSyntheticMaterial(sf, 111, "HillStone_02",
                    CreateSyntheticShader(sf, 211, "Shader Graphs/Environment"),
                    new[] { ("Texture2D_7A4467E", sgDiff), ("Texture2D_9B6BC605", sgNorm), ("Texture2D_4882045C", sgMix) },
                    Array.Empty<(string, Color)>(), Array.Empty<(string, float)>(), -1)
            };

            var rootGo = BuildMeshScene(sf, "HdrpRoundtripRoot", materials);
            var outDir = ResolveExportDirectory(tempRoot, $"srp-hdrp-{unityVersion}");

            var res = new UnityProjectExporterService().ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = outDir,
                    SceneName = "HdrpRoundtripScene",
                    UnityVersion = unityVersion,
                    TargetRenderPipeline = UnityProjectRenderPipelineMode.Hdrp,
                    WriteManifest = true
                });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal("HDRP", res.Manifest!.EffectiveRenderPipeline);

            // 1) Package manifest version check
            var pkgManifest = File.ReadAllText(Path.Combine(outDir, "Packages", "manifest.json"));
            Assert.Contains($"\"com.unity.render-pipelines.high-definition\": \"{expectedHdrpVersion}\"", pkgManifest);

            // 2) Active HDRP pipeline asset + ProjectSettings wiring
            var hdrpAssetPath = Path.Combine(outDir, "Assets", "Settings", "ExportedHdrpAsset.asset");
            var hdrpAssetMetaPath = hdrpAssetPath + ".meta";
            var graphicsPath = Path.Combine(outDir, "ProjectSettings", "GraphicsSettings.asset");
            var qualityPath = Path.Combine(outDir, "ProjectSettings", "QualitySettings.asset");

            Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Settings.meta")));
            Assert.True(File.Exists(hdrpAssetPath));
            Assert.True(File.Exists(hdrpAssetMetaPath));
            Assert.True(File.Exists(graphicsPath));
            Assert.True(File.Exists(qualityPath));

            var pipelineGuid = ExtractMetaGuid(hdrpAssetMetaPath);
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpPipelineAssetScriptGuid}, type: 3", File.ReadAllText(hdrpAssetPath));
            Assert.Contains($"m_CustomRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}", File.ReadAllText(graphicsPath));
            Assert.Contains($"customRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}", File.ReadAllText(qualityPath));

            // 3) Validate every HDRP material carries HDRP AssetVersion (never URP AssetVersion) and has zero keyword overlap
            var materialsDir = Path.Combine(outDir, "Assets", "Materials");
            foreach (var matFile in Directory.GetFiles(materialsDir, "*.mat"))
            {
                var yaml = File.ReadAllText(matFile);
                Assert.DoesNotContain("{fileID: 46,", yaml);
                Assert.Contains(UnityProjectExporterService.HdrpAssetVersionScriptGuid, yaml);
                Assert.Contains("version: 13", yaml);
                Assert.DoesNotContain(UnityProjectExporterService.UrpAssetVersionScriptGuid, yaml);
                AssertNoKeywordOverlap(yaml, Path.GetFileName(matFile));
            }

            // 4) Cross-mapped Unlit -> HDRP/Unlit binds _UnlitColorMap + _UnlitColor
            var urpUnlitToHdrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_UrpUnlit_ToHdrp.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpUnlitShaderGuid}, type: 3", urpUnlitToHdrp);
            Assert.Contains("- _UnlitColorMap:", urpUnlitToHdrp);
            Assert.Contains("- _UnlitColor: {r: 0.3, g: 0.7, b: 0.9, a: 1}", urpUnlitToHdrp);

            var builtInUnlitToHdrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_BuiltInUnlit_ToHdrp.mat"));
            Assert.Contains("- _UnlitColorMap:", builtInUnlitToHdrp);
            Assert.Contains("- _UnlitColor: {r: 0.8, g: 0.5, b: 0.2, a: 1}", builtInUnlitToHdrp);

            var spriteToHdrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_BuiltInSprite_ToHdrp.mat"));
            Assert.Contains("- _UnlitColorMap:", spriteToHdrp);
            Assert.Contains("- _UnlitColor: {r: 0.95, g: 0.85, b: 0.75, a: 1}", spriteToHdrp);

            // 5) URP -> HDRP Additive & Premultiply blend mapping + queues + blend factors + keywords
            var urpAddToHdrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_UrpLit_AdditiveToHdrp.mat"));
            Assert.Contains("- _SurfaceType: 1", urpAddToHdrp);
            Assert.Contains("- _BlendMode: 1", urpAddToHdrp);
            Assert.Contains("- _SrcBlend: 1", urpAddToHdrp);
            Assert.Contains("- _DstBlend: 1", urpAddToHdrp);
            Assert.Contains("- _ZWrite: 0", urpAddToHdrp);
            Assert.Contains("- _BLENDMODE_ADD", urpAddToHdrp);
            Assert.Contains("- _DOUBLESIDED_ON", urpAddToHdrp);
            Assert.Contains("m_CustomRenderQueue: 3000", urpAddToHdrp);

            var urpPremulToHdrp = File.ReadAllText(Path.Combine(materialsDir, "Mat_UrpLit_PremulToHdrp.mat"));
            Assert.Contains("- _SurfaceType: 1", urpPremulToHdrp);
            Assert.Contains("- _BlendMode: 4", urpPremulToHdrp);
            Assert.Contains("- _SrcBlend: 1", urpPremulToHdrp);
            Assert.Contains("- _DstBlend: 10", urpPremulToHdrp);
            Assert.Contains("- _BLENDMODE_PRE_MULTIPLY", urpPremulToHdrp);
            Assert.Contains("m_CustomRenderQueue: 3000", urpPremulToHdrp);

            // 6) Cutout queue synthesized to 2475
            var cutoutYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_HdrpLit_Cutout.mat"));
            Assert.Contains("m_CustomRenderQueue: 2475", cutoutYaml);
            Assert.Contains("- _ALPHATEST_ON", cutoutYaml);

            // 7) Custom/TerrainMesh routes to HDRP/Lit (NOT HDRP/TerrainLit) with opaque queue 2225 and atlas slots
            var customTerrainYaml = File.ReadAllText(Path.Combine(materialsDir, "Mat_CustomTerrainMesh_Hdrp.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpLitShaderGuid}, type: 3", customTerrainYaml);
            Assert.DoesNotContain(UnityProjectExporterService.HdrpTerrainLitShaderGuid, customTerrainYaml);
            Assert.Contains("m_CustomRenderQueue: 2225", customTerrainYaml);
            Assert.Contains("- _BaseColorMap:", customTerrainYaml);
            Assert.Contains("- _NormalMap:", customTerrainYaml);
            Assert.Contains("- _MaskMap:", customTerrainYaml);

            // 8) ShaderGraph Texture2D_* fallback binds BaseColorMap, NormalMap, MaskMap
            var sgYaml = File.ReadAllText(Path.Combine(materialsDir, "HillStone_02.mat"));
            Assert.Contains("- _BaseColorMap:", sgYaml);
            Assert.Contains("- _NormalMap:", sgYaml);
            Assert.Contains("- _MaskMap:", sgYaml);
            Assert.Contains("- _NORMALMAP", sgYaml);
            Assert.Contains("- _NORMALMAP_TANGENT_SPACE", sgYaml);
            Assert.Contains("- _MASKMAP", sgYaml);
            Assert.Contains("m_CustomRenderQueue: 2225", sgYaml);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SrpEditorVerificationReportParser_ValidatesZeroPinkActivePipelineAndTextureBindingThresholds()
    {
        const string passingUrpReport = """
            {
              "unityVersion": "6000.3.18f1",
              "activeRenderPipelineAsset": "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset:ExportedUrpAsset",
              "qualityRenderPipelineAsset": "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset:ExportedUrpAsset",
              "installedSrpPackage": "com.unity.render-pipelines.universal",
              "installedSrpVersion": "17.3.0",
              "totalMaterials": 22,
              "resolvedUrpMaterials": 22,
              "resolvedHdrpMaterials": 0,
              "pinkErrorMaterials": 0,
              "nullShaderMaterials": 0,
              "materialsWithPrimaryAlbedoBound": 22,
              "missingFbxMeshes": 0,
              "sceneRenderersWithNullMesh": 0,
              "sceneRendererNullMaterialSlots": 0,
              "sceneRendererPinkMaterialSlots": 0,
              "verifierErrorCount": 0,
              "verifierErrors": []
            }
            """;

        var passViolations = EvaluateSrpRoundtripReportJson(passingUrpReport, expectedPipeline: "URP");
        Assert.Empty(passViolations);

        const string failingHdrpReport = """
            {
              "unityVersion": "6000.0.85f2",
              "activeRenderPipelineAsset": "",
              "qualityRenderPipelineAsset": "",
              "installedSrpPackage": "com.unity.render-pipelines.high-definition",
              "installedSrpVersion": "17.0.4",
              "totalMaterials": 17,
              "resolvedUrpMaterials": 0,
              "resolvedHdrpMaterials": 16,
              "pinkErrorMaterials": 1,
              "nullShaderMaterials": 0,
              "materialsWithPrimaryAlbedoBound": 13,
              "missingFbxMeshes": 0,
              "sceneRenderersWithNullMesh": 0,
              "sceneRendererNullMaterialSlots": 0,
              "sceneRendererPinkMaterialSlots": 1,
              "verifierErrorCount": 1,
              "verifierErrors": ["Error: Shader failed"]
            }
            """;

        var failViolations = EvaluateSrpRoundtripReportJson(failingHdrpReport, expectedPipeline: "HDRP");
        Assert.Contains(failViolations, v => v.Contains("activeRenderPipelineAsset", StringComparison.Ordinal));
        Assert.Contains(failViolations, v => v.Contains("pinkErrorMaterials", StringComparison.Ordinal));
        Assert.Contains(failViolations, v => v.Contains("verifierErrorCount", StringComparison.Ordinal));
    }

    internal static List<string> EvaluateSrpRoundtripReportJson(string reportJson, string expectedPipeline)
    {
        var violations = new List<string>();
        using var doc = JsonDocument.Parse(reportJson);
        var root = doc.RootElement;

        var activeRp = root.GetProperty("activeRenderPipelineAsset").GetString() ?? string.Empty;
        var qualityRp = root.GetProperty("qualityRenderPipelineAsset").GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(activeRp))
        {
            violations.Add("Missing activeRenderPipelineAsset in GraphicsSettings.");
        }
        if (string.IsNullOrWhiteSpace(qualityRp))
        {
            violations.Add("Missing qualityRenderPipelineAsset in QualitySettings.");
        }

        int pink = root.GetProperty("pinkErrorMaterials").GetInt32();
        int nullShaders = root.GetProperty("nullShaderMaterials").GetInt32();
        int scenePink = root.GetProperty("sceneRendererPinkMaterialSlots").GetInt32();
        int missingFbx = root.GetProperty("missingFbxMeshes").GetInt32();
        int verifierErrors = root.GetProperty("verifierErrorCount").GetInt32();
        int totalMaterials = root.GetProperty("totalMaterials").GetInt32();

        if (pink != 0) violations.Add($"pinkErrorMaterials={pink} (expected 0).");
        if (nullShaders != 0) violations.Add($"nullShaderMaterials={nullShaders} (expected 0).");
        if (scenePink != 0) violations.Add($"sceneRendererPinkMaterialSlots={scenePink} (expected 0).");
        if (missingFbx != 0) violations.Add($"missingFbxMeshes={missingFbx} (expected 0).");
        if (verifierErrors != 0) violations.Add($"verifierErrorCount={verifierErrors} (expected 0).");

        if (string.Equals(expectedPipeline, "URP", StringComparison.OrdinalIgnoreCase))
        {
            int urpCount = root.GetProperty("resolvedUrpMaterials").GetInt32();
            if (totalMaterials > 0 && urpCount == 0)
            {
                violations.Add("Expected resolvedUrpMaterials > 0 for URP report.");
            }
        }
        else if (string.Equals(expectedPipeline, "HDRP", StringComparison.OrdinalIgnoreCase))
        {
            int hdrpCount = root.GetProperty("resolvedHdrpMaterials").GetInt32();
            if (totalMaterials > 0 && hdrpCount == 0)
            {
                violations.Add("Expected resolvedHdrpMaterials > 0 for HDRP report.");
            }
        }

        return violations;
    }

    private static string ResolveExportDirectory(string tempRoot, string subDirName)
    {
        var externalRoot = Environment.GetEnvironmentVariable(SrpExportDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(externalRoot))
        {
            var dir = Path.Combine(externalRoot, subDirName);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            return dir;
        }
        return tempRoot;
    }

    private static string ExtractMetaGuid(string metaPath)
    {
        var text = File.ReadAllText(metaPath);
        var match = Regex.Match(text, @"^guid:\s*([0-9a-f]{32})\s*$", RegexOptions.Multiline);
        Assert.True(match.Success, $"Could not find 32-hex GUID in '{metaPath}'.");
        return match.Groups[1].Value;
    }

    private static void AssertNoKeywordOverlap(string materialYaml, string matFileName)
    {
        var valid = ExtractYamlArraySection(materialYaml, "  m_ValidKeywords");
        var invalid = ExtractYamlArraySection(materialYaml, "  m_InvalidKeywords");
        var overlap = valid.Intersect(invalid, StringComparer.Ordinal).ToArray();
        Assert.True(overlap.Length == 0,
            $"Material '{matFileName}' has overlapping m_ValidKeywords / m_InvalidKeywords: {string.Join(", ", overlap)}");
    }

    private static HashSet<string> ExtractYamlArraySection(string yaml, string headerPrefix)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var lines = yaml.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i] == headerPrefix + ": []")
            {
                return result;
            }
            if (lines[i] == headerPrefix + ":")
            {
                for (int j = i + 1; j < lines.Length; j++)
                {
                    if (lines[j].StartsWith("  - ", StringComparison.Ordinal))
                    {
                        result.Add(lines[j][4..].Trim());
                    }
                    else
                    {
                        break;
                    }
                }
                break;
            }
        }
        return result;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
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
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        lock (am.loadLock)
        {
            am.assetsFileList.Add(sf);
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
            pixels[i * 4 + 0] = r;
            pixels[i * 4 + 1] = g;
            pixels[i * 4 + 2] = b;
            pixels[i * 4 + 3] = a;
        }
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = 4;
        tex.m_Height = 4;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(pixels);
        return tex;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        Shader shader,
        (string Key, Texture2D Texture)[] texEnvs,
        (string Key, Color Color)[] colors,
        (string Key, float Value)[] floats,
        int renderQueue,
        string[]? validKeywords = null,
        string[]? invalidKeywords = null,
        (string Key, string Value)[]? tags = null)
    {
        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = CreatePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
        mat.m_CustomRenderQueue = renderQueue;
        mat.m_ValidKeywords = validKeywords ?? Array.Empty<string>();
        mat.m_InvalidKeywords = invalidKeywords ?? Array.Empty<string>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.stringTagMap = tags != null
            ? tags.Select(t => new KeyValuePair<string, string>(t.Key, t.Value)).ToArray()
            : Array.Empty<KeyValuePair<string, string>>();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs.Select(t => new KeyValuePair<string, UnityTexEnv>(
                t.Key,
                new UnityTexEnv(CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID), new Vector2(1f, 1f), Vector2.Zero))).ToArray(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Floats = floats.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray(),
            m_Colors = colors.Select(c => new KeyValuePair<string, Color>(c.Key, c.Color)).ToArray()
        };
        return mat;
    }

    private static GameObject BuildMeshScene(SerializedFile sf, string rootName, IReadOnlyList<Material> materials)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, 50, ClassIDType.Mesh);
        mesh.m_Name = "SM_SrpQuad";
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = new float[] { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0 };
        mesh.m_Normals = new float[] { 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1 };
        mesh.m_UV0 = new float[] { 0, 0, 1, 0, 1, 1, 0, 1 };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 0, 2, 3 };
        var sub = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub.firstByte = 0; sub.indexCount = 6; sub.topology = GfxPrimitiveType.Triangles; sub.vertexCount = 4;
        mesh.m_SubMeshes = new[] { sub };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());

        var rootGo = CreateSyntheticObject<GameObject>(sf, 1000, ClassIDType.GameObject);
        rootGo.m_Name = rootName;
        rootGo.m_IsActive = true;
        var rootTr = CreateSyntheticObject<Transform>(sf, 1001, ClassIDType.Transform);
        rootTr.m_GameObject = CreatePPtr<GameObject>(sf, 0, rootGo.m_PathID);
        rootTr.m_LocalPosition = Vector3.Zero;
        rootTr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        rootTr.m_LocalScale = Vector3.One;
        rootTr.m_Father = CreatePPtr<Transform>(sf, 0, 0);
        rootGo.m_Transform = rootTr;

        var childPtrs = new List<PPtr<Transform>>(materials.Count);
        for (int i = 0; i < materials.Count; i++)
        {
            long baseId = 2000 + i * 10L;
            var go = CreateSyntheticObject<GameObject>(sf, baseId, ClassIDType.GameObject);
            go.m_Name = $"Node_{materials[i].m_Name}";
            go.m_IsActive = true;

            var tr = CreateSyntheticObject<Transform>(sf, baseId + 1, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            tr.m_LocalPosition = new Vector3(i * 2f, 0f, 0f);
            tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
            tr.m_LocalScale = Vector3.One;
            tr.m_Father = CreatePPtr<Transform>(sf, 0, rootTr.m_PathID);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            go.m_Transform = tr;

            var mf = CreateSyntheticObject<MeshFilter>(sf, baseId + 2, ClassIDType.MeshFilter);
            mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sf, 0, mesh.m_PathID);
            go.m_MeshFilter = mf;

            var mr = CreateSyntheticObject<MeshRenderer>(sf, baseId + 3, ClassIDType.MeshRenderer);
            mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mr.m_Enabled = true;
            mr.m_CastShadows = 1;
            mr.m_ReceiveShadows = 1;
            mr.m_Materials = new[] { CreatePPtr<Material>(sf, 0, materials[i].m_PathID) };
            go.m_MeshRenderer = mr;

            go.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, tr.m_PathID),
                CreatePPtr<Component>(sf, 0, mf.m_PathID),
                CreatePPtr<Component>(sf, 0, mr.m_PathID)
            };
            childPtrs.Add(CreatePPtr<Transform>(sf, 0, tr.m_PathID));
        }

        rootTr.m_Children = childPtrs.ToArray();
        rootGo.m_Components = new[] { CreatePPtr<Component>(sf, 0, rootTr.m_PathID) };
        return rootGo;
    }
}
