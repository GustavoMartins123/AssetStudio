#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio;
using AssetStudio.CLI;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class UnityProjectSrpAndHumanoidExportTests
{
    private const string BlenderExeEnvVar = "ASSETSTUDIO_BLENDER_EXE";

    [Theory]
    [InlineData("2022.3.62f3", "14.0.12")]
    [InlineData("6000.0.85f2", "17.0.4")]
    [InlineData("6000.3.18f1", "17.3.0")]
    public void UnityProjectExporter_UrpMaterials_PreserveNativeShaderGuidsKeywordsSurfaceAndPackageManifest(
        string unityVersion,
        string expectedUrpVersion)
    {
        var tempRoot = CreateTempDirectory("srp_urp_export");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", unityVersion);

            var urpLitShader = CreateSyntheticShader(sf, 10, "Universal Render Pipeline/Lit");
            var urpSimpleShader = CreateSyntheticShader(sf, 11, "Universal Render Pipeline/Simple Lit");
            var urpUnlitShader = CreateSyntheticShader(sf, 12, "Universal Render Pipeline/Unlit");
            var urpParticlesShader = CreateSyntheticShader(sf, 13, "Universal Render Pipeline/Particles/Unlit");
            var builtInShader = CreateSyntheticShader(sf, 14, "Standard");

            var albedoTex = CreateSolidRgbaTexture2D(sf, 20, "T_Metal_Albedo", 180, 190, 210, 255);
            var normalTex = CreateSolidRgbaTexture2D(sf, 21, "T_Metal_Normal", 128, 180, 240, 255);
            var metalTex = CreateSolidRgbaTexture2D(sf, 22, "T_Metal_Metallic", 230, 255, 0, 200);
            var emTex = CreateSolidRgbaTexture2D(sf, 23, "T_Metal_Emission", 255, 120, 30, 255);

            var urpLitMat = CreateSyntheticMaterial(
                sf, 30, "Mat_UrpTransparentLit", urpLitShader,
                texEnvs: new[]
                {
                    ("_BaseMap", albedoTex),
                    ("_BumpMap", normalTex),
                    ("_MetallicGlossMap", metalTex),
                    ("_EmissionMap", emTex)
                },
                colors: new[]
                {
                    ("_BaseColor", new Color(0.85f, 0.9f, 1f, 0.75f)),
                    ("_EmissionColor", new Color(1.5f, 0.4f, 0.1f, 1f))
                },
                floats: new[]
                {
                    ("_Surface", 1f),
                    ("_Blend", 0f),
                    ("_AlphaClip", 1f),
                    ("_Cutoff", 0.35f),
                    ("_Cull", 0f),
                    ("_Smoothness", 0.82f),
                    ("_Metallic", 0.9f),
                    ("_BumpScale", 1.25f)
                },
                renderQueue: 3050,
                keywords: new[] { "_SURFACE_TYPE_TRANSPARENT", "_ALPHATEST_ON", "_NORMALMAP", "_METALLICSPECGLOSSMAP", "_EMISSION" },
                tags: new[] { ("RenderType", "Transparent") });

            var urpSimpleMat = CreateSyntheticMaterial(
                sf, 31, "Mat_UrpSimple", urpSimpleShader,
                texEnvs: new[] { ("_BaseMap", albedoTex) },
                colors: new[] { ("_BaseColor", new Color(1f, 1f, 1f, 1f)) },
                floats: new[] { ("_Surface", 0f) },
                renderQueue: 2000);

            var urpUnlitMat = CreateSyntheticMaterial(
                sf, 32, "Mat_UrpUnlit", urpUnlitShader,
                texEnvs: new[] { ("_BaseMap", albedoTex) },
                colors: new[] { ("_BaseColor", new Color(0.2f, 0.8f, 0.4f, 1f)) },
                floats: Array.Empty<(string, float)>(),
                renderQueue: 2000);

            var urpPartMat = CreateSyntheticMaterial(
                sf, 33, "Mat_UrpParticles", urpParticlesShader,
                texEnvs: new[] { ("_BaseMap", albedoTex) },
                colors: new[] { ("_BaseColor", new Color(1f, 0.9f, 0.5f, 0.6f)) },
                floats: new[] { ("_Surface", 1f), ("_Blend", 2f) },
                renderQueue: 3000);

            // Built-in material exported into a URP project should map cleanly to URP Lit with synthesized URP slots/keywords.
            var convertedBuiltInMat = CreateSyntheticMaterial(
                sf, 34, "Mat_LegacyCutout", builtInShader,
                texEnvs: new[] { ("_MainTex", albedoTex), ("_BumpMap", normalTex) },
                colors: new[] { ("_Color", new Color(0.7f, 0.5f, 0.3f, 1f)) },
                floats: new[] { ("_Mode", 1f), ("_Cutoff", 0.4f), ("_Glossiness", 0.65f) },
                renderQueue: 2450);

            var mesh = CreateSyntheticQuadMesh(sf, 40, "SM_Panel");
            var rootGo = CreateSyntheticGameObject(sf, 100, "UrpRoot", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
            var mf = CreateSyntheticMeshFilter(sf, 102, rootGo, 0, mesh.m_PathID);
            var mr = CreateSyntheticMeshRenderer(sf, 103, rootGo, true, new[]
            {
                CreatePPtr<Material>(sf, 0, urpLitMat.m_PathID),
                CreatePPtr<Material>(sf, 0, urpSimpleMat.m_PathID),
                CreatePPtr<Material>(sf, 0, urpUnlitMat.m_PathID),
                CreatePPtr<Material>(sf, 0, urpPartMat.m_PathID),
                CreatePPtr<Material>(sf, 0, convertedBuiltInMat.m_PathID)
            });
            AttachComponents(rootGo, rootTr, mf, mr);

            var exporter = new UnityProjectExporterService();
            var res = exporter.ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempRoot,
                    SceneName = "UrpScene",
                    UnityVersion = unityVersion,
                    TargetRenderPipeline = UnityProjectRenderPipelineMode.Auto,
                    WriteManifest = true
                });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.NotNull(res.Manifest);
            Assert.Equal("URP", res.Manifest!.DetectedRenderPipeline);
            Assert.Equal("URP", res.Manifest.EffectiveRenderPipeline);
            Assert.Equal(5, res.Manifest.MaterialPipelineSummary.TotalMaterials);
            Assert.Equal(4, res.Manifest.MaterialPipelineSummary.UrpMaterials);
            Assert.Equal(4, res.Manifest.MaterialPipelineSummary.NativeShaderPreservedCount);
            Assert.Equal(1, res.Manifest.MaterialPipelineSummary.RemappedShaderCount);

            // Official URP package shader GUIDs preserved (never flattened to Built-in fileID: 46)
            var litYaml = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_UrpTransparentLit.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpLitShaderGuid}, type: 3", litYaml);
            Assert.DoesNotContain("{fileID: 46,", litYaml);
            Assert.Contains("m_CustomRenderQueue: 3050", litYaml);
            Assert.Contains("- _SURFACE_TYPE_TRANSPARENT", litYaml);
            Assert.Contains("- _ALPHATEST_ON", litYaml);
            Assert.Contains("- _NORMALMAP", litYaml);
            Assert.Contains("- _METALLICSPECGLOSSMAP", litYaml);
            Assert.Contains("- _EMISSION", litYaml);
            Assert.Contains("- _BaseMap:", litYaml);
            Assert.Contains("- _BumpMap:", litYaml);
            Assert.Contains("- _MetallicGlossMap:", litYaml);
            Assert.Contains("- _EmissionMap:", litYaml);
            Assert.Contains("- _Surface: 1", litYaml);
            Assert.Contains("- _Blend: 0", litYaml);
            Assert.Contains("- _AlphaClip: 1", litYaml);
            Assert.Contains("- _Cutoff: 0.35", litYaml);
            Assert.Contains("- _Cull: 0", litYaml);
            Assert.Contains("- _Smoothness: 0.82", litYaml);
            Assert.Contains(UnityProjectExporterService.UrpAssetVersionScriptGuid, litYaml);

            Assert.Contains($"guid: {UnityProjectExporterService.UrpSimpleLitShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_UrpSimple.mat")));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpUnlitShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_UrpUnlit.mat")));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpParticlesUnlitShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_UrpParticles.mat")));

            // Cross-mapped Built-in cutout material synthesized URP slots + keywords cleanly
            var legacyYaml = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_LegacyCutout.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpLitShaderGuid}, type: 3", legacyYaml);
            Assert.Contains("- _BaseMap:", legacyYaml);
            Assert.Contains("- _BaseColor:", legacyYaml);
            Assert.Contains("- _AlphaClip: 1", legacyYaml);
            Assert.Contains("- _Smoothness: 0.65", legacyYaml);
            Assert.Contains("- _ALPHATEST_ON", legacyYaml);
            Assert.Contains("- _NORMALMAP", legacyYaml);

            // Linear metallic map exported with linearTexture: 1, sRGBTexture: 0, textureType: 0
            var metalMeta = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Textures", "T_Metal_Metallic.png.meta"));
            Assert.Contains("sRGBTexture: 0", metalMeta);
            Assert.Contains("linearTexture: 1", metalMeta);
            Assert.Contains("textureType: 0", metalMeta);

            // Packages/manifest.json declares matched URP package version
            var pkgManifest = File.ReadAllText(Path.Combine(tempRoot, "Packages", "manifest.json"));
            Assert.Contains($"\"com.unity.render-pipelines.universal\": \"{expectedUrpVersion}\"", pkgManifest);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UnityProjectExporter_HdrpMaterials_PreserveNativeShaderGuidsMaskMapSurfaceAndPackageManifest()
    {
        var tempRoot = CreateTempDirectory("srp_hdrp_export");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", "6000.3.18f1");

            var hdrpLitShader = CreateSyntheticShader(sf, 10, "HDRP/Lit");
            var hdrpUnlitShader = CreateSyntheticShader(sf, 11, "HDRP/Unlit");
            var hdrpLayeredShader = CreateSyntheticShader(sf, 12, "HDRP/LayeredLit");
            var hdrpDecalShader = CreateSyntheticShader(sf, 13, "HDRP/Decal");
            var urpLitShader = CreateSyntheticShader(sf, 14, "Universal Render Pipeline/Lit");

            var baseTex = CreateSolidRgbaTexture2D(sf, 20, "T_Hdrp_Base", 200, 150, 120, 255);
            var nrmTex = CreateSolidRgbaTexture2D(sf, 21, "T_Hdrp_Normal", 128, 128, 255, 255);
            var maskTex = CreateSolidRgbaTexture2D(sf, 22, "T_Hdrp_Mask", 220, 240, 0, 180);
            var emTex = CreateSolidRgbaTexture2D(sf, 23, "T_Hdrp_Emissive", 40, 180, 255, 255);

            var hdrpLit = CreateSyntheticMaterial(
                sf, 30, "Mat_HdrpLit", hdrpLitShader,
                texEnvs: new[]
                {
                    ("_BaseColorMap", baseTex),
                    ("_NormalMap", nrmTex),
                    ("_MaskMap", maskTex),
                    ("_EmissiveColorMap", emTex)
                },
                colors: new[]
                {
                    ("_BaseColor", new Color(0.95f, 0.9f, 0.85f, 1f)),
                    ("_EmissiveColor", new Color(0.2f, 0.8f, 1.4f, 1f))
                },
                floats: new[]
                {
                    ("_SurfaceType", 0f),
                    ("_BlendMode", 0f),
                    ("_AlphaCutoffEnable", 1f),
                    ("_AlphaCutoff", 0.45f),
                    ("_DoubleSidedEnable", 1f),
                    ("_CullMode", 0f),
                    ("_Metallic", 0.85f),
                    ("_Smoothness", 0.72f),
                    ("_AORemapMin", 0.1f),
                    ("_AORemapMax", 1f)
                },
                renderQueue: 2225,
                keywords: new[] { "_NORMALMAP", "_NORMALMAP_TANGENT_SPACE", "_MASKMAP", "_EMISSIVE_COLOR_MAP", "_DOUBLESIDED_ON" });

            var hdrpUnlit = CreateSyntheticMaterial(sf, 31, "Mat_HdrpUnlit", hdrpUnlitShader,
                texEnvs: new[] { ("_UnlitColorMap", baseTex) },
                colors: new[] { ("_UnlitColor", new Color(1f, 1f, 1f, 1f)) },
                floats: new[] { ("_SurfaceType", 1f) },
                renderQueue: 3000);

            var hdrpLayered = CreateSyntheticMaterial(sf, 32, "Mat_HdrpLayered", hdrpLayeredShader,
                texEnvs: new[] { ("_BaseColorMap0", baseTex) },
                colors: Array.Empty<(string, Color)>(),
                floats: new[] { ("_SurfaceType", 0f) },
                renderQueue: 2225);

            var hdrpDecal = CreateSyntheticMaterial(sf, 33, "Mat_HdrpDecal", hdrpDecalShader,
                texEnvs: new[] { ("_BaseColorMap", baseTex) },
                colors: Array.Empty<(string, Color)>(),
                floats: Array.Empty<(string, float)>(),
                renderQueue: 2000);

            // URP material converted into HDRP project should synthesize HDRP slots cleanly
            var crossUrpMat = CreateSyntheticMaterial(sf, 34, "Mat_CrossFromUrp", urpLitShader,
                texEnvs: new[] { ("_BaseMap", baseTex), ("_BumpMap", nrmTex) },
                colors: new[] { ("_BaseColor", new Color(0.5f, 0.7f, 0.9f, 0.8f)) },
                floats: new[] { ("_Surface", 1f), ("_Cull", 0f), ("_Smoothness", 0.55f) },
                renderQueue: 3000);

            var mesh = CreateSyntheticQuadMesh(sf, 40, "SM_HdrpMesh");
            var rootGo = CreateSyntheticGameObject(sf, 100, "HdrpRoot", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
            var mf = CreateSyntheticMeshFilter(sf, 102, rootGo, 0, mesh.m_PathID);
            var mr = CreateSyntheticMeshRenderer(sf, 103, rootGo, true, new[]
            {
                CreatePPtr<Material>(sf, 0, hdrpLit.m_PathID),
                CreatePPtr<Material>(sf, 0, hdrpUnlit.m_PathID),
                CreatePPtr<Material>(sf, 0, hdrpLayered.m_PathID),
                CreatePPtr<Material>(sf, 0, hdrpDecal.m_PathID),
                CreatePPtr<Material>(sf, 0, crossUrpMat.m_PathID)
            });
            AttachComponents(rootGo, rootTr, mf, mr);

            var exporter = new UnityProjectExporterService();
            var res = exporter.ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempRoot,
                    SceneName = "HdrpScene",
                    UnityVersion = "6000.3.18f1",
                    TargetRenderPipeline = UnityProjectRenderPipelineMode.Auto,
                    WriteManifest = true
                });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal("HDRP", res.Manifest!.DetectedRenderPipeline);
            Assert.Equal("HDRP", res.Manifest.EffectiveRenderPipeline);
            Assert.Equal(4, res.Manifest.MaterialPipelineSummary.HdrpMaterials);
            Assert.Equal(4, res.Manifest.MaterialPipelineSummary.NativeShaderPreservedCount);

            var litYaml = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_HdrpLit.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpLitShaderGuid}, type: 3", litYaml);
            Assert.Contains("m_CustomRenderQueue: 2225", litYaml);
            Assert.Contains("- _BaseColorMap:", litYaml);
            Assert.Contains("- _NormalMap:", litYaml);
            Assert.Contains("- _MaskMap:", litYaml);
            Assert.Contains("- _EmissiveColorMap:", litYaml);
            Assert.Contains("- _SurfaceType: 0", litYaml);
            Assert.Contains("- _AlphaCutoffEnable: 1", litYaml);
            Assert.Contains("- _AlphaCutoff: 0.45", litYaml);
            Assert.Contains("- _DoubleSidedEnable: 1", litYaml);
            Assert.Contains("- _MASKMAP", litYaml);
            Assert.Contains("- _DOUBLESIDED_ON", litYaml);
            Assert.DoesNotContain(UnityProjectExporterService.UrpAssetVersionScriptGuid, litYaml);

            Assert.Contains($"guid: {UnityProjectExporterService.HdrpUnlitShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_HdrpUnlit.mat")));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpLayeredLitShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_HdrpLayered.mat")));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpDecalShaderGuid}, type: 3",
                File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_HdrpDecal.mat")));

            var crossYaml = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_CrossFromUrp.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpLitShaderGuid}, type: 3", crossYaml);
            Assert.Contains("- _BaseColorMap:", crossYaml);
            Assert.Contains("- _NormalMap:", crossYaml);
            Assert.Contains("- _SurfaceType: 1", crossYaml);
            Assert.Contains("- _DoubleSidedEnable: 1", crossYaml);
            Assert.Contains("- _SURFACE_TYPE_TRANSPARENT", crossYaml);
            Assert.Contains("- _DOUBLESIDED_ON", crossYaml);

            var maskMeta = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Textures", "T_Hdrp_Mask.png.meta"));
            Assert.Contains("sRGBTexture: 0", maskMeta);
            Assert.Contains("linearTexture: 1", maskMeta);

            var pkgManifest = File.ReadAllText(Path.Combine(tempRoot, "Packages", "manifest.json"));
            Assert.Contains("\"com.unity.render-pipelines.high-definition\": \"17.3.0\"", pkgManifest);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UnityProjectExporter_BuiltInDefaultMode_RemainsBackwardsCompatibleAndReportsDetectedPipeline()
    {
        var tempRoot = CreateTempDirectory("srp_builtin_compat");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", "2022.3.62f3");

            var urpShader = CreateSyntheticShader(sf, 10, "Universal Render Pipeline/Lit");
            var albedo = CreateSolidRgbaTexture2D(sf, 20, "T_Compat_Albedo", 100, 150, 200, 255);
            var urpMat = CreateSyntheticMaterial(sf, 30, "Mat_Compat", urpShader,
                texEnvs: new[] { ("_BaseMap", albedo) },
                colors: new[] { ("_BaseColor", new Color(0.9f, 0.8f, 0.7f, 1f)) },
                floats: new[] { ("_Smoothness", 0.5f) },
                renderQueue: 3500);

            var mesh = CreateSyntheticQuadMesh(sf, 40, "SM_Compat");
            var rootGo = CreateSyntheticGameObject(sf, 100, "CompatRoot", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
            var mf = CreateSyntheticMeshFilter(sf, 102, rootGo, 0, mesh.m_PathID);
            var mr = CreateSyntheticMeshRenderer(sf, 103, rootGo, true, new[] { CreatePPtr<Material>(sf, 0, urpMat.m_PathID) });
            AttachComponents(rootGo, rootTr, mf, mr);

            var exporter = new UnityProjectExporterService();
            var res = exporter.ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempRoot,
                    SceneName = "CompatScene",
                    WriteManifest = true
                });

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal("URP", res.Manifest!.DetectedRenderPipeline);
            Assert.Equal("BuiltIn", res.Manifest.EffectiveRenderPipeline);
            Assert.Equal(1, res.Manifest.MaterialPipelineSummary.FallbackToStandardCount);

            var matYaml = File.ReadAllText(Path.Combine(tempRoot, "Assets", "Materials", "Mat_Compat.mat"));
            Assert.Contains("m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}", matYaml);
            Assert.Contains("- _MainTex:", matYaml);
            Assert.Contains("- _BaseMap:", matYaml);
            Assert.Contains("- _Color:", matYaml);
            Assert.Contains("- _BaseColor:", matYaml);
            Assert.False(File.Exists(Path.Combine(tempRoot, "Packages", "manifest.json")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void CliSceneExport_RenderPipelineOption_SupportsAutoUrpHdrpAndRejectsInvalid()
    {
        var fixture = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        var tempRoot = CreateTempDirectory("cli_srp_pipeline");
        try
        {
            using var badOut = new StringWriter();
            using var badErr = new StringWriter();
            int badExit = CliRunner.Run(new[]
            {
                "export-scene", fixture,
                "--output", Path.Combine(tempRoot, "bad"),
                "--mode", "unity-project",
                "--render-pipeline", "unknown-rp",
                "--no-local-profiles", "--no-decompression-cache"
            }, badOut, badErr);
            Assert.Equal(CliRunner.ExitInvalidArguments, badExit);

            var urpOutDir = Path.Combine(tempRoot, "urp-out");
            using var urpOut = new StringWriter();
            using var urpErr = new StringWriter();
            int urpExit = CliRunner.Run(new[]
            {
                "export-scene", fixture,
                "--output", urpOutDir,
                "--mode", "unity-project",
                "--render-pipeline", "urp",
                "--no-local-profiles", "--no-decompression-cache"
            }, urpOut, urpErr);
            Assert.Equal(0, urpExit);
            Assert.True(File.Exists(Path.Combine(urpOutDir, "Packages", "manifest.json")));
            Assert.Contains("com.unity.render-pipelines.universal",
                File.ReadAllText(Path.Combine(urpOutDir, "Packages", "manifest.json")));
            var manifestJson = File.ReadAllText(Path.Combine(urpOutDir, "ExportManifest.json"));
            Assert.Contains("\"effectiveRenderPipeline\": \"URP\"", manifestJson);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void TerrainExport_MultiLayerNormalMaskRemapAndTangents_PreservesFidelityAcrossGlbUnityProjectAndBlender()
    {
        var tempRoot = CreateTempDirectory("terrain_pbr_fidelity");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "level0", "6000.0.85f2");

            // Layer 0: white diffuse tinted green by DiffuseRemapMax, tilted normal, mask map with metallic=0.2, AO=0.8, smoothness=0.6
            var whiteTex = CreateSolidRgbaTexture2D(sf, 20, "T_White", 255, 255, 255, 255);
            var normalA = CreateSolidRgbaTexture2D(sf, 21, "T_NormalA", 200, 128, 220, 255);
            var maskA = CreateSolidRgbaTexture2D(sf, 22, "T_MaskA", 51, 204, 0, 153);

            // Layer 1: stone diffuse, opposite tilted normal, mask map with metallic=0.8, AO=1.0, smoothness=0.9
            var stoneTex = CreateSolidRgbaTexture2D(sf, 23, "T_Stone", 160, 160, 160, 255);
            var normalB = CreateSolidRgbaTexture2D(sf, 24, "T_NormalB", 60, 180, 220, 255);
            var maskB = CreateSolidRgbaTexture2D(sf, 25, "T_MaskB", 204, 255, 0, 230);

            // Layer 2: sand diffuse with NO normal and NO mask, scalar metallic=0.0, smoothness=0.2
            var sandTex = CreateSolidRgbaTexture2D(sf, 26, "T_Sand", 210, 190, 130, 255);

            var l0 = CreateSyntheticTerrainLayer(sf, 30, "L_Grass", whiteTex, normalA, maskA,
                metallic: 0.2f, smoothness: 0.6f, normalScale: 1.5f,
                diffuseMin: Vector4.Zero, diffuseMax: new Vector4(0.25f, 0.75f, 0.2f, 1f));
            var l1 = CreateSyntheticTerrainLayer(sf, 31, "L_MetalRock", stoneTex, normalB, maskB,
                metallic: 0.8f, smoothness: 0.9f, normalScale: 1.0f);
            var l2 = CreateSyntheticTerrainLayer(sf, 32, "L_Sand", sandTex, null, null,
                metallic: 0.0f, smoothness: 0.2f, normalScale: 1.0f);

            // 4x4 alphamap painting all 3 layers (bottom rows = L0 & L1, top rows = L2 & 50/50 blend of L0+L1)
            var alphaPixels = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int off = (y * 4 + x) * 4;
                    if (y < 2 && x < 2) { alphaPixels[off] = 255; } // Layer 0
                    else if (y < 2 && x >= 2) { alphaPixels[off + 1] = 255; } // Layer 1
                    else if (y >= 2 && x < 2) { alphaPixels[off + 2] = 255; } // Layer 2
                    else { alphaPixels[off] = 128; alphaPixels[off + 1] = 127; } // 50/50 L0+L1
                }
            }
            var alphaTex = CreateCustomRgbaTexture2D(sf, 35, "SplatAlpha0", 4, 4, alphaPixels);

            const int res = 9;
            var heights = new short[res * res];
            for (int z = 0; z < res; z++)
            {
                for (int x = 0; x < res; x++)
                {
                    float fx = x / (float)(res - 1);
                    float fz = z / (float)(res - 1);
                    heights[z * res + x] = (short)(Math.Sin(fx * Math.PI) * Math.Sin(fz * Math.PI) * 32766f);
                }
            }

            var td = CreateSyntheticTerrainData(sf, 40, "TD_PbrHill", res, res, new Vector3(4f, 18f, 4f), heights);
            td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, l0.m_PathID));
            td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, l1.m_PathID));
            td.m_SplatDatabase.m_TerrainLayers.Add(CreatePPtr<TerrainLayer>(sf, 0, l2.m_PathID));
            td.m_SplatDatabase.m_AlphaTextures.Add(CreatePPtr<Texture2D>(sf, 0, alphaTex.m_PathID));
            td.m_SplatDatabase.m_AlphamapResolution = 4;

            var meshData = TerrainMeshConverter.BuildTerrainMeshData(td, new TerrainConversionOptions
            {
                MaxGridResolution = 9,
                MaxBakedTextureSize = 64,
                CompositeSplatmap = true,
                CompositeNormalMap = true,
                CompositeMaskMap = true,
                GenerateTangents = true
            });

            Assert.NotNull(meshData);
            Assert.NotNull(meshData!.BakedAlbedoBytes);
            Assert.NotNull(meshData.BakedNormalBytes);
            Assert.NotNull(meshData.BakedMaskMapBytes);
            Assert.NotNull(meshData.Tangents);
            Assert.Equal(meshData.Positions.Length, meshData.Tangents!.Length);
            Assert.Equal(2, meshData.NormalLayerCount);
            Assert.Equal(2, meshData.MaskLayerCount);
            Assert.True(meshData.HasCustomPbrScalars);
            Assert.InRange(meshData.AverageMetallic, 0.25f, 0.45f);
            Assert.InRange(meshData.AverageSmoothness, 0.45f, 0.70f);

            // Verify orthogonality & Unity LH handedness (w = -1) of analytical tangents to vertex normals
            for (int i = 0; i < meshData.Normals.Length; i++)
            {
                var n = meshData.Normals[i];
                var t = meshData.Tangents[i];
                float dot = n.X * t.X + n.Y * t.Y + n.Z * t.Z;
                float tLen = MathF.Sqrt(t.X * t.X + t.Y * t.Y + t.Z * t.Z);
                Assert.True(MathF.Abs(dot) < 1e-4f, $"Tangent {i} not orthogonal to normal (dot={dot}).");
                Assert.InRange(tLen, 0.999f, 1.001f);
                Assert.Equal(-1f, t.W);
            }

            // Verify ConvertToImported mirrors X and flips W (-1 LH -> +1 RH) to match ModelConverter/glTF2
            var convertedTerrain = TerrainMeshConverter.ConvertToImported(null, td, null, "PbrHill", new TerrainConversionOptions
            {
                MaxGridResolution = 9,
                MaxBakedTextureSize = 64,
                CompositeSplatmap = true,
                CompositeNormalMap = true,
                CompositeMaskMap = true,
                GenerateTangents = true
            });
            Assert.NotNull(convertedTerrain);
            Assert.True(convertedTerrain!.Mesh.hasTangent);
            Assert.All(convertedTerrain.Mesh.VertexList, v => Assert.Equal(1f, v.Tangent.W));

            // Verify DiffuseRemapMax tint on bottom-left (Layer 0) albedo pixel: white * (0.25, 0.75, 0.2) ~= (64, 191, 51)
            using (var albedoBmp = SKBitmap.Decode(meshData.BakedAlbedoBytes))
            {
                Assert.NotNull(albedoBmp);
                var l0Px = albedoBmp!.GetPixel(0, 3); // PNG bottom-left = Unity v=0, u=0 = Layer 0
                Assert.InRange(l0Px.Red, 58, 70);
                Assert.InRange(l0Px.Green, 185, 198);
                Assert.InRange(l0Px.Blue, 45, 57);
            }

            // Verify baked normal map has perturbed XY on Layer 0 (bottom-left) and flat (128,128,255) on Layer 2 (top-left)
            using (var normalBmp = SKBitmap.Decode(meshData.BakedNormalBytes))
            {
                Assert.NotNull(normalBmp);
                var l0N = normalBmp!.GetPixel(0, 3);
                var l2N = normalBmp.GetPixel(0, 0);
                Assert.True(l0N.Red > 165, $"Expected tilted +X normal on Layer 0, got R={l0N.Red}.");
                Assert.InRange(l2N.Red, 126, 130);
                Assert.InRange(l2N.Green, 126, 130);
                Assert.InRange(l2N.Blue, 252, 255);
            }

            // Verify baked MaskMap RGBA channels (R=Metallic, G=AO, A=Smoothness) on Layer 1 (bottom-right)
            using (var maskBmp = SKBitmap.Decode(meshData.BakedMaskMapBytes))
            {
                Assert.NotNull(maskBmp);
                var l1M = maskBmp!.GetPixel(3, 3); // Layer 1
                Assert.InRange(l1M.Red, 198, 210);   // Metallic ~0.8
                Assert.InRange(l1M.Green, 250, 255); // AO 1.0
                Assert.InRange(l1M.Alpha, 224, 236); // Smoothness ~0.9
            }

            // Wire into a scene GameObject and verify BOTH SceneGlbExporter AND UnityProjectExporterService (URP & HDRP)
            var rootGo = CreateSyntheticGameObject(sf, 100, "TerrainSceneRoot", true, 0);
            var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
            var terrainGo = CreateSyntheticGameObject(sf, 110, "PbrHill", true, 0);
            var terrainTr = CreateSyntheticTransform(sf, 111, terrainGo, rootTr, Vector3.Zero);
            var terrainComp = CreateSyntheticObject<Terrain>(sf, 112, ClassIDType.Terrain);
            terrainComp.m_GameObject = CreatePPtr<GameObject>(sf, 0, terrainGo.m_PathID);
            terrainComp.m_Enabled = 1;
            terrainComp.m_DrawHeightmap = true;
            terrainComp.m_TerrainData = CreatePPtr<TerrainData>(sf, 0, td.m_PathID);
            terrainComp.m_MaterialTemplate = CreatePPtr<Material>(sf, 0, 0);
            AttachComponents(terrainGo, terrainTr, terrainComp);
            rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, terrainTr.m_PathID) };
            AttachComponents(rootGo, rootTr);

            // 1) SceneGlbExporter embeds Albedo + Normal + MetallicRoughness + Occlusion + TANGENT
            var glbPath = Path.Combine(tempRoot, "pbr_terrain.glb");
            var glbRes = new SceneGlbExporter().ExportScene(new[] { rootGo }, new SceneGlbExportOptions
            {
                OutputPath = glbPath,
                SceneName = "PbrTerrainScene"
            });
            Assert.True(glbRes.Success, glbRes.ErrorMessage);
            var glbVal = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbVal.IsValid, string.Join("; ", glbVal.Errors));
            var glbJsonChunk = ExtractGlbJson(glbPath);
            Assert.Contains("\"normalTexture\"", glbJsonChunk);
            Assert.Contains("\"metallicRoughnessTexture\"", glbJsonChunk);
            Assert.Contains("\"occlusionTexture\"", glbJsonChunk);
            Assert.Contains("\"TANGENT\"", glbJsonChunk);

            // 2) UnityProjectExporterService URP & HDRP terrain export
            var urpProjDir = Path.Combine(tempRoot, "TerrainUrpProj");
            var urpRes = new UnityProjectExporterService().ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
            {
                OutputDirectory = urpProjDir,
                SceneName = "TerrainUrp",
                TargetRenderPipeline = UnityProjectRenderPipelineMode.Urp
            });
            Assert.True(urpRes.Success, urpRes.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(urpProjDir, "Assets", "Textures", "PbrHill_Terrain_Albedo.png")));
            Assert.True(File.Exists(Path.Combine(urpProjDir, "Assets", "Textures", "PbrHill_Terrain_Normal.png")));
            Assert.True(File.Exists(Path.Combine(urpProjDir, "Assets", "Textures", "PbrHill_Terrain_MaskMap.png")));
            var urpTerrainMat = File.ReadAllText(Path.Combine(urpProjDir, "Assets", "Materials", "PbrHill_Terrain_Mat.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.UrpLitShaderGuid}, type: 3", urpTerrainMat);
            Assert.Contains("- _BaseMap:", urpTerrainMat);
            Assert.Contains("- _BumpMap:", urpTerrainMat);
            Assert.Contains("- _MetallicGlossMap:", urpTerrainMat);
            Assert.Contains("- _Smoothness: 1", urpTerrainMat);
            Assert.Contains("- _NORMALMAP", urpTerrainMat);
            Assert.Contains("textureType: 1", File.ReadAllText(Path.Combine(urpProjDir, "Assets", "Textures", "PbrHill_Terrain_Normal.png.meta")));
            Assert.Contains("linearTexture: 1", File.ReadAllText(Path.Combine(urpProjDir, "Assets", "Textures", "PbrHill_Terrain_MaskMap.png.meta")));

            var hdrpProjDir = Path.Combine(tempRoot, "TerrainHdrpProj");
            var hdrpRes = new UnityProjectExporterService().ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
            {
                OutputDirectory = hdrpProjDir,
                SceneName = "TerrainHdrp",
                TargetRenderPipeline = UnityProjectRenderPipelineMode.Hdrp
            });
            Assert.True(hdrpRes.Success, hdrpRes.ErrorMessage);
            var hdrpTerrainMat = File.ReadAllText(Path.Combine(hdrpProjDir, "Assets", "Materials", "PbrHill_Terrain_Mat.mat"));
            Assert.Contains($"guid: {UnityProjectExporterService.HdrpLitShaderGuid}, type: 3", hdrpTerrainMat);
            Assert.Contains("- _BaseColorMap:", hdrpTerrainMat);
            Assert.Contains("- _NormalMap:", hdrpTerrainMat);
            Assert.Contains("- _MaskMap:", hdrpTerrainMat);
            Assert.Contains("- _MASKMAP", hdrpTerrainMat);

            // 3) Blender 5.3.1 headless roundtrip verification (when ASSETSTUDIO_BLENDER_EXE is available)
            if (TryGetBlenderExecutable(out var blenderExe))
            {
                var blenderCheck = RunBlenderHeadlessInspect(blenderExe, tempRoot, glbPath, isFbx: false);
                Assert.True(blenderCheck.Ok, blenderCheck.Diagnostic);
                Assert.True(blenderCheck.Meshes >= 1);
                Assert.True(blenderCheck.Materials >= 1);
                Assert.True(blenderCheck.Images >= 3, $"Expected >=3 terrain images (albedo+normal+MR/AO) in Blender, got {blenderCheck.Images}.");
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Theory]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
    public void CommittedUnityFixtures_2022_6000_0_6000_3_ExportValidProjectsAcrossRenderPipelines(string fixtureRelPath)
    {
        var fixturePath = UnityFixtureCorpus.File(fixtureRelPath);
        var tempRoot = CreateTempDirectory("committed_fixture_srp");
        try
        {
            using var am = new AssetsManager();
            am.LoadFiles(fixturePath);
            var roots = am.assetsFileList.SelectMany(f => f.Objects).OfType<GameObject>()
                .Where(g => g.m_Transform != null && g.m_Transform.m_Father.IsNull)
                .ToList();
            Assert.NotEmpty(roots);

            foreach (var pipeline in new[] { UnityProjectRenderPipelineMode.BuiltIn, UnityProjectRenderPipelineMode.Urp, UnityProjectRenderPipelineMode.Hdrp })
            {
                var outDir = Path.Combine(tempRoot, pipeline.ToString());
                var res = new UnityProjectExporterService().ExportSceneToUnityProject(roots, new UnityProjectExportOptions
                {
                    OutputDirectory = outDir,
                    SceneName = "FixtureScene",
                    TargetRenderPipeline = pipeline,
                    WriteManifest = true
                });

                Assert.True(res.Success, $"{fixtureRelPath} ({pipeline}): {res.ErrorMessage}");
                Assert.True(File.Exists(res.SceneFilePath));
                Assert.True(File.Exists(res.ManifestPath));
                Assert.Equal(pipeline == UnityProjectRenderPipelineMode.BuiltIn ? "BuiltIn" : pipeline.ToString().ToUpperInvariant(),
                    res.Manifest!.EffectiveRenderPipeline);
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void HumanoidAnimationClip_AnimYamlExport_PreservesMusclesRootMotionGoalsTdofAndZeroCopyStreamed()
    {
        var tempRoot = CreateTempDirectory("humanoid_anim_yaml");
        try
        {
            var sf = CreateSyntheticSerializedFile(new AssetsManager(), "humanoid_anim.assets", "6000.0.85f2");

            // Build a modern Unity 6000 Humanoid clip with MotionT/Q, RootT/Q, LeftFoot Goal, Body + Finger Muscles, TDoF, AND GameObject.m_IsActive
            var bindings = new[]
            {
                new GenericBinding { path = 0u, attribute = 0u, typeID = ClassIDType.Animator, customType = 8 },   // 0: MotionT.x (streamed)
                new GenericBinding { path = 0u, attribute = 7u, typeID = ClassIDType.Animator, customType = 8 },   // 1: RootT.x (streamed)
                new GenericBinding { path = 0u, attribute = 17u, typeID = ClassIDType.Animator, customType = 8 },  // 2: LeftFootQ.x (streamed)
                new GenericBinding { path = 0u, attribute = 42u, typeID = ClassIDType.Animator, customType = 8 },  // 3: Spine Front-Back (streamed)
                new GenericBinding { path = 0u, attribute = 48u, typeID = ClassIDType.Animator, customType = 8 },  // 4: UpperChest Front-Back (streamed)
                new GenericBinding { path = 0u, attribute = 101u, typeID = ClassIDType.Animator, customType = 8 }, // 5: LeftHand.Index.1 Stretched (streamed)
                new GenericBinding { path = 0u, attribute = 138u, typeID = ClassIDType.Animator, customType = 8 }, // 6: SpineTDOF.y (streamed TDoF!)
                new GenericBinding { path = 12345u, attribute = 2086281974u, typeID = ClassIDType.GameObject },    // 7: m_IsActive (streamed)
                new GenericBinding { path = 0u, attribute = 54u, typeID = ClassIDType.Animator, customType = 8 },  // 8: Head Nod Down-Up (dense)
                new GenericBinding { path = 0u, attribute = 82u, typeID = ClassIDType.Animator, customType = 8 },  // 9: Left Arm Front-Back (constant)
            };

            var streamed = BuildStreamedClip(8, new (float, (int, float, float, float, float)[])[]
            {
                (-3.4e38f, new[] { (0, 0f, 0f, 0f, -999f), (3, 0f, 0f, 0f, -999f) }),
                (0.0f, new[]
                {
                    (0, 0f, 0f, 2f, 0.0f),
                    (1, 0f, 0f, 0.5f, 0.1f),
                    (2, 0f, 0f, 0f, 0.25f),
                    (3, 0f, 0f, 1.5f, -0.2f),
                    (4, 0f, 0f, 0f, 0.35f),
                    (5, 0f, 0f, 0f, 0.75f),
                    (6, 0f, 0f, 0f, 0.125f),
                    (7, 0f, 0f, 0f, 1.0f)
                }),
                (0.5f, new[]
                {
                    (0, 0f, 0f, 2f, 1.0f),
                    (1, 0f, 0f, 0.5f, 0.35f),
                    (3, 0f, 0f, 0f, 0.55f),
                    (6, 0f, 0f, 0f, 0.225f),
                    (7, 0f, 0f, 0f, 0.0f)
                }),
                (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 999f), (3, 0f, 0f, 0f, 999f) })
            });

            var dense = new DenseClip
            {
                m_FrameCount = 2,
                m_CurveCount = 1,
                m_SampleRate = 2f,
                m_BeginTime = 0f,
                m_SampleArray = new[] { 0.15f, -0.45f }
            };

            var constant = (ConstantClip)RuntimeHelpers.GetUninitializedObject(typeof(ConstantClip));
            constant.data = new[] { 0.625f, 0.875f }; // slot 9 bound via genericBindings, slot 10 orphan m_IndexArray-only!

            var indexArray = new int[200];
            Array.Fill(indexArray, -1);
            indexArray[0] = 0;   // MotionT.x
            indexArray[7] = 1;   // RootT.x
            indexArray[17] = 2;  // LeftFootQ.x
            indexArray[42] = 3;  // Spine Front-Back
            indexArray[48] = 4;  // UpperChest Front-Back
            indexArray[101] = 5; // LeftHand.Index.1 Stretched
            indexArray[138] = 6; // SpineTDOF.y
            indexArray[54] = 8;  // Head Nod Down-Up
            indexArray[82] = 9;  // Left Arm Front-Back
            indexArray[90] = 10; // Right Arm Down-Up (intentionally omitted from genericBindings to verify m_IndexArray fallback!)

            var clip = BuildHumanoidClip(sf, "Humanoid_FullCurveParity", new[] { 6000, 0, 85, 2 }, 30f, 0f, 0.5f, streamed, dense, constant, indexArray, bindings);

            var animPath = Path.Combine(tempRoot, "humanoid_full.anim");
            var boneHash = new Dictionary<uint, string> { [12345u] = "PropMesh" };
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, animPath, boneHash, new Dictionary<uint, string>()));

            var yaml = File.ReadAllText(animPath, Encoding.UTF8);

            // Verify all Humanoid curve categories exported with official Unity attribute names & classID: 95 / customType: 8
            Assert.Contains("attribute: MotionT.x", yaml);
            Assert.Contains("attribute: RootT.x", yaml);
            Assert.Contains("attribute: LeftFootQ.x", yaml);
            Assert.Contains("attribute: Spine Front-Back", yaml);
            Assert.Contains("attribute: UpperChest Front-Back", yaml);
            Assert.Contains("attribute: LeftHand.Index.1 Stretched", yaml);
            Assert.Contains("attribute: SpineTDOF.y", yaml);
            Assert.Contains("attribute: Head Nod Down-Up", yaml);
            Assert.Contains("attribute: Left Arm Front-Back", yaml);
            Assert.Contains("attribute: Right Arm Down-Up", yaml); // m_IndexArray orphan fallback!
            Assert.Contains("classID: 95", yaml);
            Assert.Contains("typeID: 95", yaml);
            Assert.Contains("customType: 8", yaml);
            Assert.Contains("m_HasMotionFloatCurves: 1", yaml);

            // Verify GameObject.m_IsActive fixed to classID: 1 / typeID: 1 (not 137)
            Assert.Contains("attribute: m_IsActive", yaml);
            Assert.Contains("classID: 1", yaml);
            Assert.Contains("typeID: 1", yaml);

            // Verify sentinel frames never leak
            Assert.DoesNotContain("-999", yaml);
            Assert.DoesNotContain("999", yaml);

            // Verify Hermite slope preserved on streamed Animator curve (MotionT.x has outSlope: 2)
            Assert.Contains("outSlope: 2", yaml);

            // Verify legacy Unity 5.3 92-muscle slot shifting (slot 48 in legacy 92-muscle clip = Neck Nod Down-Up, NOT UpperChest!)
            Assert.True(AnimationClipHumanoidSlots.TryGetSlotAttributeName(48, isLegacy92: false, out var modern48));
            Assert.Equal("UpperChest Front-Back", modern48);
            Assert.True(AnimationClipHumanoidSlots.TryGetSlotAttributeName(48, isLegacy92: true, out var legacy48));
            Assert.Equal("Neck Nod Down-Up", legacy48);
            Assert.True(AnimationClipHumanoidSlots.TryGetSlotAttributeName(134, isLegacy92: true, out var legacyTdof));
            Assert.Equal("SpineTDOF.x", legacyTdof);

            // Verify all 200 modern Humanoid slots produce 200 distinct attribute names (no IK Goal vs TDoF collision)
            var allModernNames = new HashSet<string>(StringComparer.Ordinal);
            for (int slot = 0; slot < 200; slot++)
            {
                Assert.True(AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92: false, out var slotName));
                Assert.True(allModernNames.Add(slotName), $"Duplicate Humanoid slot name '{slotName}' at slot {slot}.");
            }
            Assert.Equal(200, allModernNames.Count);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void HumanoidAnimationClip_3DExport_DecodesTdofMotionFallbackAndRoundtripsThroughBlender()
    {
        var tempRoot = CreateTempDirectory("humanoid_3d_roundtrip");
        try
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "humanoid_rig.assets", "6000.3.18f1");

            var (rootGo, avatar) = BuildSyntheticRiggedHumanoid(sf, scale: 1.2f);

            // Clip A: RootT/Q + Spine muscle rotation + Spine TDoF translation (slots 137..139)
            var streamedA = BuildStreamedClip(8, new (float, (int, float, float, float, float)[])[]
            {
                (-3.4e38f, new[] { (0, 0f, 0f, 0f, -99f) }),
                (0.0f, new[]
                {
                    (0, 0f, 0f, 0f, 0.0f),   // RootT.y
                    (1, 0f, 0f, 0f, 0.0f),   // RootQ.x
                    (2, 0f, 0f, 0f, 0.0f),   // RootQ.y
                    (3, 0f, 0f, 0f, 0.0f),   // RootQ.z
                    (4, 0f, 0f, 0f, 1.0f),   // RootQ.w
                    (5, 0f, 0f, 0f, 0.0f),   // Spine Front-Back
                    (6, 0f, 0f, 0f, 0.0f),   // SpineTDOF.y == 0 at rest -> must preserve restT.Y (0.25)
                    (7, 0f, 0f, 0f, 0.0f)    // SpineTDOF.z == 0 at rest -> must preserve restT.Z (0.0)
                }),
                (0.5f, new[]
                {
                    (0, 0f, 0f, 0f, 0.25f),
                    (5, 0f, 0f, 0f, 0.8f),
                    (6, 0f, 0f, 0f, 0.5f),
                    (7, 0f, 0f, 0f, 0.2f)
                }),
                (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 99f) })
            });

            var idxA = new int[200];
            Array.Fill(idxA, -1);
            idxA[8] = 0;   // RootT.y
            idxA[10] = 1;  // RootQ.x
            idxA[11] = 2;  // RootQ.y
            idxA[12] = 3;  // RootQ.z
            idxA[13] = 4;  // RootQ.w
            idxA[42] = 5;  // Spine Front-Back
            idxA[138] = 6; // SpineTDOF.y
            idxA[139] = 7; // SpineTDOF.z

            var clipTdof = BuildHumanoidClip(sf, "Clip_MuscleAndTdof", new[] { 6000, 3, 18, 1 }, 30f, 0f, 0.5f, streamedA, null, null, idxA, Array.Empty<GenericBinding>());

            // Clip B: MotionT/MotionQ ONLY (no RootT/RootQ) -> verifies root-motion fallback animates Pelvis!
            var streamedB = BuildStreamedClip(7, new (float, (int, float, float, float, float)[])[]
            {
                (-3.4e38f, new[] { (0, 0f, 0f, 0f, -99f) }),
                (0.0f, new[]
                {
                    (0, 0f, 0f, 0f, 0.0f), (1, 0f, 0f, 0f, 0.0f), (2, 0f, 0f, 0f, 0.0f),
                    (3, 0f, 0f, 0f, 0.0f), (4, 0f, 0f, 0f, 0.0f), (5, 0f, 0f, 0f, 0.0f), (6, 0f, 0f, 0f, 1.0f)
                }),
                (0.5f, new[]
                {
                    (0, 0f, 0f, 0f, 0.5f), (1, 0f, 0f, 0f, 0.25f), (2, 0f, 0f, 0f, 1.0f),
                    (3, 0f, 0f, 0f, 0.0f), (4, 0f, 0f, 0f, 0.3826834f), (5, 0f, 0f, 0f, 0.0f), (6, 0f, 0f, 0f, 0.9238795f)
                }),
                (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 99f) })
            });
            var idxB = new int[200];
            Array.Fill(idxB, -1);
            for (int s = 0; s < 7; s++) idxB[s] = s;
            var clipMotionOnly = BuildHumanoidClip(sf, "Clip_MotionOnly", new[] { 6000, 3, 18, 1 }, 30f, 0f, 0.5f, streamedB, null, null, idxB, Array.Empty<GenericBinding>());

            using var converter = new ModelConverter(rootGo, ImageFormat.Png, new[] { clipTdof, clipMotionOnly });
            Assert.Equal(2, converter.AnimationList.Count);

            var animA = Assert.Single(converter.AnimationList, a => a.Name == "Clip_MuscleAndTdof");
            var spineTrack = animA.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("Spine", StringComparison.Ordinal));
            Assert.NotNull(spineTrack);
            Assert.NotEmpty(spineTrack!.Rotations);
            Assert.NotEmpty(spineTrack.Translations); // TDoF translation offset decoded onto Spine!
            // At t=0 (tdof == 0), Spine must preserve restT = (0, 0.25, 0) instead of collapsing onto Pelvis!
            Assert.InRange(spineTrack.Translations.First().value.Y, 0.249f, 0.251f);
            Assert.InRange(spineTrack.Translations.First().value.Z, -0.001f, 0.001f);
            // At t=0.5 (tdof = (0, 0.5, 0.2), humanScale = 1.2), Spine = restT + (0, 0.6, 0.24) = (0, 0.85, 0.24).
            Assert.InRange(spineTrack.Translations.Last().value.Y, 0.84f, 0.86f);
            Assert.InRange(spineTrack.Translations.Last().value.Z, 0.23f, 0.25f);

            var animB = Assert.Single(converter.AnimationList, a => a.Name == "Clip_MotionOnly");
            var hipsTrackB = animB.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("Hips", StringComparison.Ordinal));
            Assert.NotNull(hipsTrackB);
            Assert.NotEmpty(hipsTrackB!.Translations);
            Assert.NotEmpty(hipsTrackB.Rotations);
            // At t=0 (MotionT == 0), Pelvis must preserve restT = (0, 1.0, 0) instead of dropping to origin!
            Assert.InRange(hipsTrackB.Translations.First().value.Y, 0.999f, 1.001f);
            // At t=0.5 (MotionT = (0.5, 0.25, 1.0), humanScale = 1.2), Pelvis = restT + (0.6, 0.3, 1.2) -> RH (-0.6, 1.3, 1.2).
            Assert.InRange(hipsTrackB.Translations.Last().value.X, -0.61f, -0.59f);
            Assert.InRange(hipsTrackB.Translations.Last().value.Y, 1.29f, 1.31f);
            Assert.InRange(hipsTrackB.Translations.Last().value.Z, 1.19f, 1.21f);

            // Export GLB + FBX and validate structurally + via Blender 5.3.1 headless roundtrip
            var glbPath = Path.Combine(tempRoot, "humanoid_tdof.glb");
            new GltfExporter(binary: true, scaleFactor: 1f, exportSkins: true, exportAnimations: true).Export(converter, glbPath);
            var glbVal = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbVal.IsValid, string.Join("; ", glbVal.Errors));
            Assert.Equal(2, glbVal.AnimationCount);

            var fbxPath = Path.Combine(tempRoot, "humanoid_tdof.fbx");
            ModelExporter.ExportFbx(fbxPath, converter, skins: true, animation: true, blendShape: false, castToBone: false, boneSize: 10f, scaleFactor: 1f, versionIndex: 4, isAscii: false, combineMeshes: false, writeExportReport: false);
            Assert.True(File.Exists(fbxPath));

            if (TryGetBlenderExecutable(out var blenderExe))
            {
                var glbBlender = RunBlenderHeadlessInspect(blenderExe, tempRoot, glbPath, isFbx: false);
                Assert.True(glbBlender.Ok, glbBlender.Diagnostic);
                Assert.True(glbBlender.Armatures >= 1);
                Assert.True(glbBlender.Actions >= 2, $"Expected >=2 GLB actions in Blender, got {glbBlender.Actions}.");

                var fbxBlender = RunBlenderHeadlessInspect(blenderExe, tempRoot, fbxPath, isFbx: true);
                Assert.True(fbxBlender.Ok, fbxBlender.Diagnostic);
                Assert.True(fbxBlender.Armatures >= 1);
                Assert.True(fbxBlender.Actions >= 1);
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void HumanoidAnimationClip_TdofCrossVersionAndMotionAncestorUnwrap_PreservesBoneMappingAndContinuity()
    {
        // Verify cross-version Avatar layout mapping on HumanTdofBoneDef
        var upperChestDef = Assert.Single(AnimationClipHumanoidSlots.ModernTdofBones, b => b.AttributePrefix == "UpperChestTDOF");
        Assert.Equal(9, upperChestDef.GetBodyBoneIndex(isLegacyAvatar24: false));
        Assert.Equal(-1, upperChestDef.GetBodyBoneIndex(isLegacyAvatar24: true));

        var neckLegacyDef = Assert.Single(AnimationClipHumanoidSlots.LegacyTdofBones, b => b.AttributePrefix == "NeckTDOF");
        Assert.Equal(10, neckLegacyDef.GetBodyBoneIndex(isLegacyAvatar24: false));
        Assert.Equal(9, neckLegacyDef.GetBodyBoneIndex(isLegacyAvatar24: true));

        var lShoulderLegacyDef = Assert.Single(AnimationClipHumanoidSlots.LegacyTdofBones, b => b.AttributePrefix == "LeftShoulderTDOF");
        Assert.Equal(12, lShoulderLegacyDef.GetBodyBoneIndex(isLegacyAvatar24: false));
        Assert.Equal(11, lShoulderLegacyDef.GetBodyBoneIndex(isLegacyAvatar24: true));

        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "cross_ver_humanoid.assets", "6000.0.85f2");

        // Build a 25-bone modern Avatar with an Armature ancestor (rotated 90deg Y, scaled 2x),
        // Hips -> UpperChest (bodyIdx 9), Neck (bodyIdx 10), Head (bodyIdx 11), LeftShoulder (bodyIdx 12).
        var rootGo = CreateSyntheticGameObject(sf, 300, "CrossVerHero", true, 0);
        var rootTr = CreateSyntheticTransform(sf, 301, rootGo, null, Vector3.Zero);
        var armGo = CreateSyntheticGameObject(sf, 302, "Armature", true, 0);
        var armTr = CreateSyntheticTransform(sf, 303, armGo, rootTr, Vector3.Zero);
        float s45 = MathF.Sin(MathF.PI * 0.25f); // +90 deg around Y in Unity LH
        armTr.m_LocalRotation = new Quaternion(0f, s45, 0f, s45);
        armTr.m_LocalScale = new Vector3(2f, 2f, 2f);

        var hipsGo = CreateSyntheticGameObject(sf, 304, "Hips", true, 0);
        var hipsTr = CreateSyntheticTransform(sf, 305, hipsGo, armTr, new Vector3(0f, 0.5f, 0f)); // 0.5 * 2 = 1.0m in Avatar space
        var upperChestGo = CreateSyntheticGameObject(sf, 306, "UpperChest", true, 0);
        var upperChestTr = CreateSyntheticTransform(sf, 307, upperChestGo, hipsTr, new Vector3(0f, 0.2f, 0f));
        var neckGo = CreateSyntheticGameObject(sf, 308, "Neck", true, 0);
        var neckTr = CreateSyntheticTransform(sf, 309, neckGo, upperChestTr, new Vector3(0f, 0.15f, 0f));
        var headGo = CreateSyntheticGameObject(sf, 310, "Head", true, 0);
        var headTr = CreateSyntheticTransform(sf, 311, headGo, neckTr, new Vector3(0f, 0.12f, 0f));
        var lShoulderGo = CreateSyntheticGameObject(sf, 312, "LeftShoulder", true, 0);
        var lShoulderTr = CreateSyntheticTransform(sf, 313, lShoulderGo, upperChestTr, new Vector3(-0.1f, 0.1f, 0f));

        neckTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, headTr.m_PathID) };
        upperChestTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, neckTr.m_PathID), CreatePPtr<Transform>(sf, 0, lShoulderTr.m_PathID) };
        hipsTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, upperChestTr.m_PathID) };
        armTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, hipsTr.m_PathID) };
        rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, armTr.m_PathID) };

        AttachComponents(headGo, headTr);
        AttachComponents(lShoulderGo, lShoulderTr);
        AttachComponents(neckGo, neckTr);
        AttachComponents(upperChestGo, upperChestTr);
        AttachComponents(hipsGo, hipsTr);
        AttachComponents(armGo, armTr);

        uint armId = ComputeUnityCrc32("Armature");
        uint hipsId = ComputeUnityCrc32("Armature/Hips");
        uint upperChestId = ComputeUnityCrc32("Armature/Hips/UpperChest");
        uint neckId = ComputeUnityCrc32("Armature/Hips/UpperChest/Neck");
        uint headId = ComputeUnityCrc32("Armature/Hips/UpperChest/Neck/Head");
        uint lShoulderId = ComputeUnityCrc32("Armature/Hips/UpperChest/LeftShoulder");

        static Node MakeNode(int parentId)
        {
            var n = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node));
            n.m_ParentId = parentId;
            n.m_AxesId = -1;
            return n;
        }
        static XForm MakeXf(Vector3 t, Quaternion q, Vector3 s)
        {
            var xf = (XForm)RuntimeHelpers.GetUninitializedObject(typeof(XForm));
            xf.t = t; xf.q = q; xf.s = s;
            return xf;
        }
        var idQ = new Quaternion(0f, 0f, 0f, 1f);
        var avSkel = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
        avSkel.m_Node = new[] { MakeNode(-1), MakeNode(0), MakeNode(1), MakeNode(2), MakeNode(3), MakeNode(4), MakeNode(3) };
        avSkel.m_ID = new[] { 0u, armId, hipsId, upperChestId, neckId, headId, lShoulderId };
        avSkel.m_AxesArray = Array.Empty<Axes>();

        var defPose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
        defPose.m_X = new[]
        {
            MakeXf(Vector3.Zero, idQ, Vector3.One),
            MakeXf(Vector3.Zero, new Quaternion(0f, s45, 0f, s45), new Vector3(2f, 2f, 2f)), // Armature
            MakeXf(new Vector3(0f, 0.5f, 0f), idQ, Vector3.One),                              // Hips
            MakeXf(new Vector3(0f, 0.2f, 0f), idQ, Vector3.One),                              // UpperChest
            MakeXf(new Vector3(0f, 0.15f, 0f), idQ, Vector3.One),                             // Neck
            MakeXf(new Vector3(0f, 0.12f, 0f), idQ, Vector3.One),                             // Head
            MakeXf(new Vector3(-0.1f, 0.1f, 0f), idQ, Vector3.One)                            // LeftShoulder
        };

        var hSkel = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
        hSkel.m_Node = new[] { MakeNode(-1), MakeNode(0), MakeNode(1), MakeNode(2), MakeNode(3), MakeNode(2) };
        hSkel.m_ID = new[] { 0u, hipsId, upperChestId, neckId, headId, lShoulderId };
        hSkel.m_AxesArray = Array.Empty<Axes>();

        var hPose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
        hPose.m_X = new[]
        {
            MakeXf(Vector3.Zero, idQ, Vector3.One),
            MakeXf(new Vector3(0f, 1.0f, 0f), new Quaternion(0f, s45, 0f, s45), Vector3.One), // Pelvis in Avatar space
            MakeXf(new Vector3(0f, 0.2f, 0f), idQ, Vector3.One),
            MakeXf(new Vector3(0f, 0.15f, 0f), idQ, Vector3.One),
            MakeXf(new Vector3(0f, 0.12f, 0f), idQ, Vector3.One),
            MakeXf(new Vector3(-0.1f, 0.1f, 0f), idQ, Vector3.One)
        };

        var humanBoneIndex = new int[25];
        Array.Fill(humanBoneIndex, -1);
        humanBoneIndex[0] = 1;  // Hips
        humanBoneIndex[9] = 2;  // UpperChest
        humanBoneIndex[10] = 3; // Neck
        humanBoneIndex[11] = 4; // Head
        humanBoneIndex[12] = 5; // LeftShoulder

        var human = (Human)RuntimeHelpers.GetUninitializedObject(typeof(Human));
        human.m_RootX = MakeXf(new Vector3(0f, 1.0f, 0f), idQ, Vector3.One);
        human.m_Skeleton = hSkel;
        human.m_SkeletonPose = hPose;
        human.m_HumanBoneIndex = humanBoneIndex;
        human.m_Scale = 1.0f;
        human.m_HasTDoF = true;

        var avConst = (AvatarConstant)RuntimeHelpers.GetUninitializedObject(typeof(AvatarConstant));
        avConst.m_AvatarSkeleton = avSkel;
        avConst.m_AvatarSkeletonPose = defPose;
        avConst.m_DefaultPose = defPose;
        avConst.m_Human = human;
        avConst.m_HumanSkeletonIndexArray = new[] { 0, 2, 3, 4, 5, 6 }; // hSkel -> avNode

        var avatar = CreateSyntheticObject<Avatar>(sf, 320, ClassIDType.Avatar);
        avatar.m_Name = "CrossVerAvatar25";
        avatar.m_Avatar = avConst;
        avatar.m_TOS = new[]
        {
            new KeyValuePair<uint, string>(0u, string.Empty),
            new KeyValuePair<uint, string>(armId, "Armature"),
            new KeyValuePair<uint, string>(hipsId, "Armature/Hips"),
            new KeyValuePair<uint, string>(upperChestId, "Armature/Hips/UpperChest"),
            new KeyValuePair<uint, string>(neckId, "Armature/Hips/UpperChest/Neck"),
            new KeyValuePair<uint, string>(headId, "Armature/Hips/UpperChest/Neck/Head"),
            new KeyValuePair<uint, string>(lShoulderId, "Armature/Hips/UpperChest/LeftShoulder")
        };

        var animator = CreateSyntheticObject<Animator>(sf, 321, ClassIDType.Animator);
        animator.m_GameObject = CreatePPtr<GameObject>(sf, 0, rootGo.m_PathID);
        animator.m_Avatar = CreatePPtr<Avatar>(sf, 0, avatar.m_PathID);
        animator.m_HasTransformHierarchy = true;
        rootGo.m_Animator = animator;
        AttachComponents(rootGo, rootTr, animator);

        // Build a LEGACY Unity 5.3 92-muscle clip (155 slots) with:
        // - MotionT + MotionQ rotating across +170deg -> +190deg (-170deg) around Y (tests ancestor transform + Euler unwrap!)
        // - Legacy NeckTDOF.y (slot 134 + 2*3 + 1 = 141) and LeftShoulderTDOF.y (slot 134 + 5*3 + 1 = 150)
        //   on the 25-bone Avatar -> must target Neck (idx 10) & LeftShoulder (idx 12), NOT UpperChest (idx 9) / Head (idx 11)!
        static Quaternion YawQuat(float deg)
        {
            float rad = deg * MathF.PI / 180f * 0.5f;
            return new Quaternion(0f, MathF.Sin(rad), 0f, MathF.Cos(rad));
        }

        var dense = new DenseClip
        {
            m_FrameCount = 4,
            m_CurveCount = 9, // 0..2: MotionT, 3..6: MotionQ, 7: NeckTDOF.y, 8: LeftShoulderTDOF.y
            m_SampleRate = 10f,
            m_BeginTime = 0f,
            m_SampleArray = new float[4 * 9]
        };
        float[] yaws = { 0f, 120f, 175f, 200f }; // crosses +/-180 deg boundary!
        float[] motionZ = { 0f, 0f, 0f, 2.0f };  // +2m along Avatar +Z -> in Armature (+90deg Y, scale 2) local space: +1.0 along local -X!
        for (int f = 0; f < 4; f++)
        {
            var q = YawQuat(yaws[f]);
            int o = f * 9;
            dense.m_SampleArray[o + 0] = 0f;
            dense.m_SampleArray[o + 1] = 0f;
            dense.m_SampleArray[o + 2] = motionZ[f];
            dense.m_SampleArray[o + 3] = q.X;
            dense.m_SampleArray[o + 4] = q.Y;
            dense.m_SampleArray[o + 5] = q.Z;
            dense.m_SampleArray[o + 6] = q.W;
            dense.m_SampleArray[o + 7] = f == 0 ? 0f : 0.05f; // NeckTDOF.y
            dense.m_SampleArray[o + 8] = f == 0 ? 0f : 0.08f; // LeftShoulderTDOF.y
        }

        var legacyIdx = new int[155];
        Array.Fill(legacyIdx, -1);
        for (int s = 0; s < 7; s++) legacyIdx[s] = s;
        legacyIdx[141] = 7; // Legacy NeckTDOF.y
        legacyIdx[150] = 8; // Legacy LeftShoulderTDOF.y

        var legacyClip = BuildHumanoidClip(sf, "Clip_Legacy92OnModern25", new[] { 5, 3, 8, 1 }, 10f, 0f, 0.3f, null, dense, null, legacyIdx, Array.Empty<GenericBinding>());

        using var conv = new ModelConverter(rootGo, ImageFormat.Png, new[] { legacyClip });
        var anim = Assert.Single(conv.AnimationList, a => a.Name == "Clip_Legacy92OnModern25");

        // 1. Cross-version TDoF mapping: Neck and LeftShoulder receive TDoF offsets; UpperChest and Head do NOT!
        var neckTrack = anim.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("/Neck", StringComparison.Ordinal));
        var lShoulderTrack = anim.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("/LeftShoulder", StringComparison.Ordinal));
        var upperChestTrack = anim.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("/UpperChest", StringComparison.Ordinal));
        var headTrack = anim.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("/Head", StringComparison.Ordinal));
        Assert.NotNull(neckTrack);
        Assert.NotNull(lShoulderTrack);
        Assert.True(upperChestTrack == null || upperChestTrack.Translations.Count == 0, "Legacy NeckTDOF must not leak onto UpperChest.");
        Assert.True(headTrack == null || headTrack.Translations.Count == 0, "Legacy LeftShoulderTDOF must not leak onto Head.");
        Assert.InRange(neckTrack!.Translations[0].value.Y, 0.149f, 0.151f); // restT preserved at tdof==0
        Assert.InRange(neckTrack.Translations[3].value.Y, 0.199f, 0.201f);  // 0.15 + 0.05
        Assert.InRange(lShoulderTrack!.Translations[0].value.Y, 0.099f, 0.101f);
        Assert.InRange(lShoulderTrack.Translations[3].value.Y, 0.179f, 0.181f); // 0.10 + 0.08

        // 2. MotionT/MotionQ through rotated+scaled Armature ancestor:
        //    - t=0 preserves Hips rest local Y=0.5 (not 0)
        //    - t=3 Avatar +2m Z transformed by inv(+90deg Y) = (-2, 0, 0) Unity local, divided by scale 2 = (-1, 0, 0) Unity -> (+1, 0.5, 0) RH!
        var hipsTrack = anim.TrackList.FirstOrDefault(t => t.Path != null && t.Path.EndsWith("/Hips", StringComparison.Ordinal));
        Assert.NotNull(hipsTrack);
        Assert.Equal(4, hipsTrack!.Translations.Count);
        Assert.InRange(hipsTrack.Translations[0].value.Y, 0.499f, 0.501f);
        Assert.InRange(hipsTrack.Translations[0].value.X, -0.001f, 0.001f);
        Assert.InRange(hipsTrack.Translations[3].value.X, 0.99f, 1.01f);
        Assert.InRange(hipsTrack.Translations[3].value.Y, 0.499f, 0.501f);
        Assert.InRange(hipsTrack.Translations[3].value.Z, -0.01f, 0.01f);

        // 3. UnwrapEulerKeyframes continuity across +/-180 deg boundary (no >180 deg step on Y)
        Assert.Equal(4, hipsTrack.Rotations.Count);
        for (int i = 1; i < hipsTrack.Rotations.Count; i++)
        {
            float dy = MathF.Abs(hipsTrack.Rotations[i].value.Y - hipsTrack.Rotations[i - 1].value.Y);
            Assert.True(dy < 180f, $"Expected unwrapped Euler continuity on MotionQ Y, got jump of {dy} deg between frames {i - 1} and {i}.");
        }
    }

    // =========================================================================
    // Synthetic Factories & Headless Blender Helper
    // =========================================================================

    private static bool TryGetBlenderExecutable(out string exePath)
    {
        exePath = Environment.GetEnvironmentVariable(BlenderExeEnvVar) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
    }

    private sealed record BlenderInspectResult(bool Ok, int Meshes, int Armatures, int Actions, int Materials, int Images, string Diagnostic);

    private static BlenderInspectResult RunBlenderHeadlessInspect(string blenderExe, string workDir, string filePath, bool isFbx)
    {
        var scriptPath = Path.Combine(workDir, isFbx ? "inspect_fbx.py" : "inspect_glb.py");
        var op = isFbx ? "bpy.ops.import_scene.fbx(filepath=sys.argv[-1])" : "bpy.ops.import_scene.gltf(filepath=sys.argv[-1])";
        var py = $"import bpy, json, sys\nbpy.ops.wm.read_factory_settings(use_empty=True)\n{op}\n" +
                 "print('BLENDER_JSON:' + json.dumps({'meshes':sum(1 for o in bpy.data.objects if o.type=='MESH'),'armatures':sum(1 for o in bpy.data.objects if o.type=='ARMATURE'),'actions':len(bpy.data.actions),'materials':len(bpy.data.materials),'images':len(bpy.data.images)}))\n";
        File.WriteAllText(scriptPath, py, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = blenderExe,
            Arguments = $"--background --factory-startup --python-exit-code 1 --python \"{scriptPath}\" -- \"{filePath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);

        var marker = stdout.Split('\n').FirstOrDefault(l => l.StartsWith("BLENDER_JSON:", StringComparison.Ordinal));
        if (proc.ExitCode == 0 && marker != null)
        {
            using var doc = JsonDocument.Parse(marker["BLENDER_JSON:".Length..].Trim());
            var root = doc.RootElement;
            return new BlenderInspectResult(
                true,
                root.GetProperty("meshes").GetInt32(),
                root.GetProperty("armatures").GetInt32(),
                root.GetProperty("actions").GetInt32(),
                root.GetProperty("materials").GetInt32(),
                root.GetProperty("images").GetInt32(),
                string.Empty);
        }

        return new BlenderInspectResult(false, 0, 0, 0, 0, 0, $"Blender exit={proc.ExitCode}; stderr={stderr}");
    }

    private static string ExtractGlbJson(string glbPath)
    {
        var bytes = File.ReadAllBytes(glbPath);
        int jsonLen = BitConverter.ToInt32(bytes, 12);
        return Encoding.UTF8.GetString(bytes, 20, jsonLen);
    }

    private static string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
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
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sf, new object());
        lock (am.loadLock) am.assetsFileList.Add(sf);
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

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object => new(fileId, pathId, sf);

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

    private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject go, int fileId, long meshPathId)
    {
        var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
        mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mf.m_Mesh = CreatePPtr<Mesh>(sf, fileId, meshPathId);
        go.m_MeshFilter = mf;
        return mf;
    }

    private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject go, bool enabled, PPtr<Material>[] mats)
    {
        var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
        mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mr.m_Enabled = enabled;
        mr.m_CastShadows = 1;
        mr.m_ReceiveShadows = 1;
        mr.m_Materials = mats;
        go.m_MeshRenderer = mr;
        return mr;
    }

    private static void AttachComponents(GameObject go, params AssetStudio.Object[] components)
    {
        go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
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
        return CreateCustomRgbaTexture2D(sf, pathId, name, 4, 4, pixels);
    }

    private static Texture2D CreateCustomRgbaTexture2D(SerializedFile sf, long pathId, string name, int w, int h, byte[] rgbaPixels)
    {
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = w;
        tex.m_Height = h;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(rgbaPixels);
        return tex;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf, long pathId, string name, Shader shader,
        (string Key, Texture2D Texture)[] texEnvs,
        (string Key, Color Color)[] colors,
        (string Key, float Value)[] floats,
        int renderQueue = -1,
        string[]? keywords = null,
        (string Key, string Value)[]? tags = null)
    {
        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = CreatePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
        mat.m_CustomRenderQueue = renderQueue;
        mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.stringTagMap = (tags ?? Array.Empty<(string, string)>()).Select(t => new KeyValuePair<string, string>(t.Key, t.Value)).ToArray();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs.Select(t => new KeyValuePair<string, UnityTexEnv>(t.Key, new UnityTexEnv(CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID), new Vector2(1f, 1f), Vector2.Zero))).ToArray(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Floats = floats.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray(),
            m_Colors = colors.Select(c => new KeyValuePair<string, Color>(c.Key, c.Color)).ToArray()
        };
        return mat;
    }

    private static Mesh CreateSyntheticQuadMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
        mesh.m_Name = name;
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = new float[] { 0, 0, 0,  1, 0, 0,  1, 1, 0,  0, 1, 0 };
        mesh.m_Normals = new float[] { 0, 0, -1,  0, 0, -1,  0, 0, -1,  0, 0, -1 };
        mesh.m_UV0 = new float[] { 0, 0,  1, 0,  1, 1,  0, 1 };
        mesh.m_Indices = new List<uint> { 0, 1, 2, 0, 2, 3 };
        var sub0 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub0.firstByte = 0; sub0.indexCount = 6; sub0.topology = GfxPrimitiveType.Triangles; sub0.vertexCount = 4;
        mesh.m_SubMeshes = new[] { sub0 };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }

    private static TerrainLayer CreateSyntheticTerrainLayer(
        SerializedFile sf, long pathId, string name,
        Texture2D diffuse, Texture2D? normal, Texture2D? mask,
        float metallic = 0f, float smoothness = 0f, float normalScale = 1f,
        Vector4? diffuseMin = null, Vector4? diffuseMax = null)
    {
        var layer = CreateSyntheticObject<TerrainLayer>(sf, pathId, ClassIDType.TerrainLayer);
        layer.m_Name = name;
        layer.m_DiffuseTexture = CreatePPtr<Texture2D>(sf, 0, diffuse.m_PathID);
        layer.m_NormalMapTexture = normal != null ? CreatePPtr<Texture2D>(sf, 0, normal.m_PathID) : CreatePPtr<Texture2D>(sf, 0, 0);
        layer.m_MaskMapTexture = mask != null ? CreatePPtr<Texture2D>(sf, 0, mask.m_PathID) : CreatePPtr<Texture2D>(sf, 0, 0);
        layer.m_TileSize = new Vector2(4f, 4f);
        layer.m_TileOffset = Vector2.Zero;
        layer.m_Metallic = metallic;
        layer.m_Smoothness = smoothness;
        layer.m_NormalScale = normalScale;
        layer.m_DiffuseRemapMin = diffuseMin ?? Vector4.Zero;
        layer.m_DiffuseRemapMax = diffuseMax ?? new Vector4(1f, 1f, 1f, 1f);
        layer.m_MaskMapRemapMin = Vector4.Zero;
        layer.m_MaskMapRemapMax = new Vector4(1f, 1f, 1f, 1f);
        return layer;
    }

    private static TerrainData CreateSyntheticTerrainData(SerializedFile sf, long pathId, string name, int w, int h, Vector3 scale, short[] heights)
    {
        var td = CreateSyntheticObject<TerrainData>(sf, pathId, ClassIDType.TerrainData);
        td.m_Name = name;
        td.m_SplatDatabase = new TerrainSplatDatabase();
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Width = w, m_Height = h, m_Resolution = Math.Max(w, h),
            m_Scale = scale, m_Heights = heights, m_Holes = Array.Empty<byte>()
        };
        return td;
    }

    private static StreamedClip BuildStreamedClip(uint curveCount, (float Time, (int CurveIdx, float C0, float C1, float C2, float C3)[] Keys)[] frames)
    {
        var words = new List<uint>();
        foreach (var (time, keys) in frames)
        {
            words.Add(BitConverter.SingleToUInt32Bits(time));
            words.Add(unchecked((uint)keys.Length));
            foreach (var (cIdx, c0, c1, c2, c3) in keys)
            {
                words.Add(unchecked((uint)cIdx));
                words.Add(BitConverter.SingleToUInt32Bits(c0));
                words.Add(BitConverter.SingleToUInt32Bits(c1));
                words.Add(BitConverter.SingleToUInt32Bits(c2));
                words.Add(BitConverter.SingleToUInt32Bits(c3));
            }
        }
        var sc = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
        sc.data = words.ToArray();
        sc.curveCount = curveCount;
        return sc;
    }

    private static AnimationClip BuildHumanoidClip(
        SerializedFile sf, string name, int[] version, float sampleRate, float startTime, float stopTime,
        StreamedClip? streamed, DenseClip? dense, ConstantClip? constant, int[] indexArray, GenericBinding[] bindings)
    {
        var inner = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        inner.m_StreamedClip = streamed!;
        inner.m_DenseClip = dense!;
        inner.m_ConstantClip = constant;

        var mc = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        mc.m_Clip = inner;
        mc.m_StartTime = startTime;
        mc.m_StopTime = stopTime;
        mc.m_IndexArray = indexArray;
        mc.m_LoopTime = true;

        var clip = CreateSyntheticObject<AnimationClip>(sf, 500 + sf.Objects.Count, ClassIDType.AnimationClip);
        clip.m_Name = name;
        clip.version = version;
        clip.m_SampleRate = sampleRate;
        clip.m_MuscleClip = mc;
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant { genericBindings = bindings };
        return clip;
    }

    private static uint ComputeUnityCrc32(string text)
    {
        var crc = new SevenZip.CRC();
        var bytes = Encoding.UTF8.GetBytes(text);
        crc.Update(bytes, 0, (uint)bytes.Length);
        return crc.GetDigest();
    }

    private static (GameObject Root, Avatar Avatar) BuildSyntheticRiggedHumanoid(SerializedFile sf, float scale)
    {
        var rootGo = CreateSyntheticGameObject(sf, 200, "HumanoidHero", true, 0);
        var rootTr = CreateSyntheticTransform(sf, 201, rootGo, null, Vector3.Zero);
        var hipsGo = CreateSyntheticGameObject(sf, 202, "Hips", true, 0);
        var hipsTr = CreateSyntheticTransform(sf, 203, hipsGo, rootTr, new Vector3(0f, 1.0f, 0f));
        var spineGo = CreateSyntheticGameObject(sf, 204, "Spine", true, 0);
        var spineTr = CreateSyntheticTransform(sf, 205, spineGo, hipsTr, new Vector3(0f, 0.25f, 0f));
        var meshGo = CreateSyntheticGameObject(sf, 206, "BodyMesh", true, 0);
        var meshTr = CreateSyntheticTransform(sf, 207, meshGo, rootTr, Vector3.Zero);

        hipsTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, spineTr.m_PathID) };
        rootTr.m_Children = new[] { CreatePPtr<Transform>(sf, 0, hipsTr.m_PathID), CreatePPtr<Transform>(sf, 0, meshTr.m_PathID) };

        var riggedMesh = CreateSyntheticQuadMesh(sf, 210, "SK_HeroBody");
        riggedMesh.m_BindPose = new[]
        {
            new Matrix4x4(new float[] { 1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1f, 0, 1 }),
            new Matrix4x4(new float[] { 1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1.25f, 0, 1 })
        };
        riggedMesh.m_Skin = new[]
        {
            new BoneWeights4 { weight = new[] { 1f, 0f, 0f, 0f }, boneIndex = new[] { 0, 0, 0, 0 } },
            new BoneWeights4 { weight = new[] { 1f, 0f, 0f, 0f }, boneIndex = new[] { 0, 0, 0, 0 } },
            new BoneWeights4 { weight = new[] { 1f, 0f, 0f, 0f }, boneIndex = new[] { 1, 0, 0, 0 } },
            new BoneWeights4 { weight = new[] { 1f, 0f, 0f, 0f }, boneIndex = new[] { 1, 0, 0, 0 } }
        };

        var smr = CreateSyntheticObject<SkinnedMeshRenderer>(sf, 211, ClassIDType.SkinnedMeshRenderer);
        smr.m_GameObject = CreatePPtr<GameObject>(sf, 0, meshGo.m_PathID);
        smr.m_Enabled = true;
        smr.m_Mesh = CreatePPtr<Mesh>(sf, 0, riggedMesh.m_PathID);
        smr.m_Materials = Array.Empty<PPtr<Material>>();
        smr.m_Bones = new[] { CreatePPtr<Transform>(sf, 0, hipsTr.m_PathID), CreatePPtr<Transform>(sf, 0, spineTr.m_PathID) };
        smr.m_RootBone = CreatePPtr<Transform>(sf, 0, hipsTr.m_PathID);

        // Minimal valid Avatar with Hips (node 1) -> Spine (node 2)
        uint hipsId = ComputeUnityCrc32("Hips");
        uint spineId = ComputeUnityCrc32("Hips/Spine");

        var nodeRoot = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node)); nodeRoot.m_ParentId = -1; nodeRoot.m_AxesId = -1;
        var nodeHips = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node)); nodeHips.m_ParentId = 0; nodeHips.m_AxesId = -1;
        var nodeSpine = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node)); nodeSpine.m_ParentId = 1; nodeSpine.m_AxesId = 0;

        var spineAxes = (Axes)RuntimeHelpers.GetUninitializedObject(typeof(Axes));
        spineAxes.m_PreQ = new Vector4(0, 0, 0, 1);
        spineAxes.m_PostQ = new Vector4(0, 0, 0, 1);
        spineAxes.m_Sgn = new Vector3(1, 1, 1);
        var limit = (Limit)RuntimeHelpers.GetUninitializedObject(typeof(Limit));
        limit.m_Min = new Vector3(-0.7f, -0.7f, -0.7f);
        limit.m_Max = new Vector3(0.7f, 0.7f, 0.7f);
        spineAxes.m_Limit = limit;
        spineAxes.m_Length = 0.25f;

        var avSkel = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
        avSkel.m_Node = new[] { nodeRoot, nodeHips, nodeSpine };
        avSkel.m_ID = new[] { 0u, hipsId, spineId };
        avSkel.m_AxesArray = new[] { spineAxes };

        static XForm MakeXForm(Vector3 t)
        {
            var xf = (XForm)RuntimeHelpers.GetUninitializedObject(typeof(XForm));
            xf.t = t; xf.q = new Quaternion(0, 0, 0, 1); xf.s = Vector3.One;
            return xf;
        }

        var pose = (SkeletonPose)RuntimeHelpers.GetUninitializedObject(typeof(SkeletonPose));
        pose.m_X = new[] { MakeXForm(Vector3.Zero), MakeXForm(new Vector3(0f, 1.0f, 0f)), MakeXForm(new Vector3(0f, 0.25f, 0f)) };

        var humanBoneIndex = new int[25];
        Array.Fill(humanBoneIndex, -1);
        humanBoneIndex[0] = 1; // Hips -> hSkel 1
        humanBoneIndex[7] = 2; // Spine -> hSkel 2

        var human = (Human)RuntimeHelpers.GetUninitializedObject(typeof(Human));
        human.m_RootX = MakeXForm(new Vector3(0f, 1.0f, 0f));
        human.m_Skeleton = avSkel;
        human.m_SkeletonPose = pose;
        human.m_HumanBoneIndex = humanBoneIndex;
        human.m_Scale = scale;
        human.m_HasTDoF = true;

        var avConst = (AvatarConstant)RuntimeHelpers.GetUninitializedObject(typeof(AvatarConstant));
        avConst.m_AvatarSkeleton = avSkel;
        avConst.m_AvatarSkeletonPose = pose;
        avConst.m_DefaultPose = pose;
        avConst.m_Human = human;
        avConst.m_HumanSkeletonIndexArray = new[] { 0, 1, 2 };

        var avatar = CreateSyntheticObject<Avatar>(sf, 220, ClassIDType.Avatar);
        avatar.m_Name = "HumanoidHeroAvatar";
        avatar.m_Avatar = avConst;
        avatar.m_TOS = new[]
        {
            new KeyValuePair<uint, string>(0u, string.Empty),
            new KeyValuePair<uint, string>(hipsId, "Hips"),
            new KeyValuePair<uint, string>(spineId, "Hips/Spine")
        };

        var animator = CreateSyntheticObject<Animator>(sf, 221, ClassIDType.Animator);
        animator.m_GameObject = CreatePPtr<GameObject>(sf, 0, rootGo.m_PathID);
        animator.m_Avatar = CreatePPtr<Avatar>(sf, 0, avatar.m_PathID);
        animator.m_HasTransformHierarchy = true;
        rootGo.m_Animator = animator;

        AttachComponents(hipsGo, hipsTr);
        AttachComponents(spineGo, spineTr);
        AttachComponents(meshGo, meshTr, smr);
        AttachComponents(rootGo, rootTr, animator);

        return (rootGo, avatar);
    }
}
