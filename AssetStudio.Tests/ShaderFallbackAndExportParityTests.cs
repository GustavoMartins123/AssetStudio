using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests
{
    public class ShaderFallbackAndExportParityTests
    {
        [Fact]
        public void StandardPbrMaterial_ExportsWithZeroFallbackDiagnosticsAndCompletedStatus()
        {
            using var temp = new TempDir("std_pbr_no_fallback");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-std-pbr", "2022.3.40f1");

            var shader = CreateSyntheticShader(sf, 1, "Universal Render Pipeline/Lit", renderType: "Opaque", queue: "Geometry");
            var albedoTex = CreateSolidRgbaTexture2D(sf, 2, "T_Crate_Albedo", 180, 140, 100, 255);
            var normalTex = CreateSolidRgbaTexture2D(sf, 3, "T_Crate_Normal", 128, 128, 255, 255);
            var mat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_StandardCrate",
                shader,
                texEnvs: new[]
                {
                    ("_BaseMap", albedoTex),
                    ("_BumpMap", normalTex)
                },
                floats: new[]
                {
                    ("_Surface", 0f),
                    ("_Metallic", 0.25f),
                    ("_Smoothness", 0.6f)
                },
                colors: new[]
                {
                    ("_BaseColor", new Color(1f, 1f, 1f, 1f))
                });

            var rootGo = CreateMeshGameObject(sf, 100, "Crate", CreateUnitTriangleMesh(sf, 20, "Mesh_Crate"), mat);
            var outPath = Path.Combine(temp.Path, "standard_pbr.glb");

            var result = new SceneGlbExporter().ExportScene(
                new[] { rootGo },
                new SceneGlbExportOptions { OutputPath = outPath, SceneName = "StandardScene", WriteManifest = true });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Completed, result.Status);
            Assert.False(result.IsPartial);
            Assert.NotNull(result.Manifest);
            Assert.NotNull(result.Report);
            Assert.Equal(0, result.Report!.FailedCount);
            Assert.Equal(0, result.Report.PartialCount);

            var resolution = Assert.Single(result.Manifest!.ShaderResolutions);
            Assert.Equal("Mat_StandardCrate", resolution.MaterialName);
            Assert.Equal("Universal Render Pipeline/Lit", resolution.ShaderName);
            Assert.Equal(MaterialShaderResolutionKind.StandardPbr, resolution.ResolutionKind);
            Assert.False(resolution.RequiresFallbackDiagnostic);
            Assert.Equal(1, result.Manifest.Statistics.StandardPbrShaderMaterials);
            Assert.Equal(0, result.Manifest.Statistics.GenericFallbackShaderMaterials);
            Assert.Equal(0, result.Manifest.Statistics.UnresolvedShaderMaterials);

            Assert.DoesNotContain(result.Report.Diagnostics, d => d.Code is "ShaderFallbackApproximation" or "UnresolvedShaderFallback");
            Assert.DoesNotContain(result.Manifest.Diagnostics, d => d.Code is "ShaderFallbackApproximation" or "UnresolvedShaderFallback");
        }

        [Fact]
        public void CustomUnknownAndUnresolvedShaders_EmitStructuredFallbackDiagnosticsWithoutFailingExport()
        {
            using var temp = new TempDir("custom_unresolved_fallback");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-custom-fallback", "2022.3.40f1");

            var customShader = CreateSyntheticShader(sf, 1, "CustomStudio/ProprietaryCloth", renderType: "Opaque", queue: "Geometry");
            var albedoTex = CreateSolidRgbaTexture2D(sf, 2, "T_Cloth_Base", 120, 160, 220, 255);
            var auxNoiseTex = CreateSolidRgbaTexture2D(sf, 3, "T_Sparkle_Noise", 200, 200, 200, 255);

            var customMat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_ProprietaryCloth",
                customShader,
                texEnvs: new[]
                {
                    ("_AlbedoMap", albedoTex),
                    ("_SparkleNoiseTex", auxNoiseTex)
                },
                floats: new[] { ("_Roughness", 0.35f) },
                colors: new[] { ("_AlbedoColor", new Color(0.9f, 0.95f, 1f, 1f)) });

            var unresolvedMat = CreateSyntheticMaterial(
                sf,
                11,
                "Mat_MissingShader",
                shader: null,
                texEnvs: new[] { ("_MainTex", albedoTex) },
                floats: new[] { ("_Metallic", 0.1f) });

            var meshA = CreateUnitTriangleMesh(sf, 20, "Mesh_Cloth");
            var meshB = CreateUnitTriangleMesh(sf, 21, "Mesh_Missing");
            var goA = CreateMeshGameObject(sf, 100, "ClothNode", meshA, customMat);
            var goB = CreateMeshGameObject(sf, 200, "MissingShaderNode", meshB, unresolvedMat);

            var outPath = Path.Combine(temp.Path, "fallback_scene.glb");
            var result = new SceneGlbExporter().ExportScene(
                new[] { goA, goB },
                new SceneGlbExportOptions { OutputPath = outPath, SceneName = "FallbackScene", WriteManifest = true });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Completed, result.Status);
            Assert.False(result.IsPartial);
            Assert.NotNull(result.Manifest);
            Assert.NotNull(result.Report);
            Assert.Equal(0, result.Report!.FailedCount);
            Assert.Equal(0, result.Report.PartialCount);

            Assert.Equal(2, result.Manifest!.ShaderResolutions.Count);
            Assert.Equal(1, result.Manifest.Statistics.GenericFallbackShaderMaterials);
            Assert.Equal(1, result.Manifest.Statistics.UnresolvedShaderMaterials);

            var customRes = Assert.Single(result.Manifest.ShaderResolutions, r => r.MaterialName == "Mat_ProprietaryCloth");
            Assert.Equal(MaterialShaderResolutionKind.GenericPropertyFallback, customRes.ResolutionKind);
            Assert.Contains(customRes.MappedSlots, s => s.Equals("diffuse:_AlbedoMap", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("_SparkleNoiseTex", customRes.UnmappedTextureSlots);

            var unresolvedRes = Assert.Single(result.Manifest.ShaderResolutions, r => r.MaterialName == "Mat_MissingShader");
            Assert.Equal(MaterialShaderResolutionKind.UnresolvedShaderFallback, unresolvedRes.ResolutionKind);

            var customDiag = Assert.Single(result.Report.Diagnostics, d => d.Code == "ShaderFallbackApproximation" && d.AssetName == "Mat_ProprietaryCloth");
            Assert.Equal(ExportDiagnosticSeverity.Warning, customDiag.Severity);
            Assert.Equal(ExportItemOutcome.Exported, customDiag.Outcome);
            Assert.Equal("CustomStudio/ProprietaryCloth", customDiag.FieldOrResource);
            Assert.Contains("diffuse:_AlbedoMap", customDiag.Message);
            Assert.Contains("_SparkleNoiseTex", customDiag.Message);

            var unresolvedDiag = Assert.Single(result.Report.Diagnostics, d => d.Code == "UnresolvedShaderFallback" && d.AssetName == "Mat_MissingShader");
            Assert.Equal(ExportDiagnosticSeverity.Warning, unresolvedDiag.Severity);
            Assert.Equal(ExportItemOutcome.Exported, unresolvedDiag.Outcome);
            Assert.Contains("UnresolvedShaderFallback", unresolvedDiag.Message);

            Assert.Contains("shader fallback/approximated material(s)", result.SummaryMessage);
        }

        [Fact]
        public void Preview3DFallbackSummary_ReportsNativeRelaxedApproximatedAndBasicFallbacks()
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-preview-summary", "2022.3.40f1");

            using var session = new Scene3DShaderAssetSession(am, _ => null);
            session.RecordShaderOutcome("Mat_Hero", "Universal Render Pipeline/Lit", ShaderPreviewFallbackKind.NativeCompiled);
            session.RecordShaderOutcome("Mat_Hair", "Custom/StylizedHair", ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback, "Relaxed keyword match (missing _HAIR_ANISO)");
            session.RecordShaderOutcome("Mat_Water", "Custom/OceanSurface", ShaderPreviewFallbackKind.ApproximatedPbr, "No compiled D3D11 variant available");
            session.RecordShaderOutcome("Mat_Water", "Custom/OceanSurface", ShaderPreviewFallbackKind.ApproximatedPbr, "No compiled D3D11 variant available");
            session.RecordShaderOutcome("Mat_Missing", null, ShaderPreviewFallbackKind.BasicFallback, "Material asset could not be loaded");

            var summary = session.GetShaderFallbackSummary();
            Assert.Equal(5, summary.TotalMaterials);
            Assert.Equal(1, summary.NativeCompiledCount);
            Assert.Equal(1, summary.RelaxedCompiledCount);
            Assert.Equal(2, summary.ApproximatedPbrCount);
            Assert.Equal(1, summary.BasicFallbackCount);
            Assert.Equal(4, summary.TotalFallbackOrApproximatedCount);
            Assert.True(summary.HasAnyFallback);

            var status = summary.FormatStatusSummary();
            Assert.Contains("1 native", status);
            Assert.Contains("1 relaxed", status);
            Assert.Contains("2 approximated PBR", status);
            Assert.Contains("1 basic fallback", status);

            var report = summary.FormatDetailedReport();
            Assert.Contains("Custom/OceanSurface (x2)", report);
            Assert.Contains("Custom/StylizedHair", report);
            Assert.Contains("Mat_Missing", report);

            // Also verify snapshot-level fallback summary when real compiled shaders are not active.
            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "FallbackPreviewScene",
                Items = new List<Scene3DRenderItem>
                {
                    new Scene3DRenderItem
                    {
                        Name = "ToonCharacter",
                        MaterialName = "Mat_Toon",
                        ShaderName = "Toon/StylizedCel",
                        ShadingMode = Scene3DShadingMode.ToonApproximation
                    },
                    new Scene3DRenderItem
                    {
                        Name = "UntexturedProxy",
                        MaterialName = "Mat_Broken",
                        ShaderName = string.Empty,
                        ShadingMode = Scene3DShadingMode.BasicFallback
                    }
                }
            };

            var snapshotSummary = Scene3DSceneBuilder.BuildShaderFallbackSummary(snapshot);
            Assert.Equal(2, snapshotSummary.TotalMaterials);
            Assert.Equal(0, snapshotSummary.NativeCompiledCount);
            Assert.Equal(1, snapshotSummary.ApproximatedPbrCount);
            Assert.Equal(1, snapshotSummary.BasicFallbackCount);
            Assert.True(snapshotSummary.HasAnyFallback);
            Assert.Contains("Toon/StylizedCel", snapshotSummary.FormatDetailedReport());
            Assert.Contains("<unresolved>", snapshotSummary.FormatDetailedReport());

            // Verify unbound URP texture default colors prevent white emission blowout.
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_EmissionMap"));
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_Emissive_Tex"));
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_GlowMap"));
            Assert.Equal(new byte[] { 128, 128, 255, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_BumpMap"));
            Assert.Equal(new byte[] { 128, 128, 255, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_Tex_Nrm"));
            Assert.Equal(new byte[] { 255, 255, 255, 255 }, ShaderPreviewService.ResolveNeutralUniversalFallbackColor("_BaseMap"));
        }

        [Fact]
        public void PreviewAndExportParity_StylizedToonShader_AlignsShadeFallbackCutoutEmissionAndCullMode()
        {
            using var temp = new TempDir("toon_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-toon-parity", "2022.3.40f1");

            var toonShader = CreateSyntheticShader(sf, 1, "Custom/ToonNPR", renderType: "Opaque", queue: "Geometry");
            var shadeTex = CreateSolidRgbaTexture2D(sf, 2, "T_Avatar_Cloth_Shade", 210, 175, 160, 255);
            var emissiveTex = CreateSolidRgbaTexture2D(sf, 3, "T_Avatar_Runes_Glow", 60, 200, 255, 255);
            var normalTex = CreateSolidRgbaTexture2D(sf, 4, "T_Avatar_Cloth_Nrm", 128, 128, 255, 255);

            var mat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_ToonAvatar",
                toonShader,
                texEnvs: new[]
                {
                    ("_1st_ShadeMap", shadeTex),
                    ("_Emissive_Tex", emissiveTex),
                    ("_Tex_NormalMap", normalTex)
                },
                floats: new[]
                {
                    ("_Clipping_Level", 0.35f),
                    ("_CullMode", 0f)
                },
                colors: new[]
                {
                    ("_1st_ShadeColor", new Color(0.9f, 0.85f, 0.8f, 1f)),
                    ("_EmissiveColor", new Color(0.2f, 0.8f, 1f, 1f))
                },
                keywords: new[] { "_IS_CLIPPING_MODE" });

            var previewSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(mat);
            var glbMat = ExportSingleMaterialToGlb(sf, mat, temp.Path, "toon_avatar.glb", out var exportResult);

            // Both Preview 3D and GLB export promote _1st_ShadeMap to diffuse when no primary diffuse exists.
            Assert.Same(shadeTex, previewSurface.DirectTexture);
            Assert.Same(emissiveTex, previewSurface.DirectEmissionTexture);
            Assert.Same(normalTex, previewSurface.DirectNormalTexture);
            Assert.Equal((int)MaterialPbrAlphaMode.Mask, previewSurface.AlphaMode);
            Assert.Equal(0.35f, previewSurface.AlphaCutoff, 3);
            Assert.True(previewSurface.IsDoubleSided);
            Assert.True(previewSurface.IsToon);

            Assert.True(glbMat.GetProperty("pbrMetallicRoughness").TryGetProperty("baseColorTexture", out _));
            Assert.True(glbMat.TryGetProperty("emissiveTexture", out _));
            Assert.True(glbMat.TryGetProperty("normalTexture", out _));
            Assert.Equal("MASK", glbMat.GetProperty("alphaMode").GetString());
            Assert.Equal(0.35f, glbMat.GetProperty("alphaCutoff").GetSingle(), 3);
            Assert.True(glbMat.GetProperty("doubleSided").GetBoolean());

            var res = Assert.Single(exportResult.Manifest!.ShaderResolutions);
            Assert.Equal(MaterialShaderResolutionKind.KnownCustomMapping, res.ResolutionKind);
            Assert.True(res.UsedFallbackDiffusePromotion);
        }

        [Fact]
        public void PreviewAndExportParity_PackedHairDiffuseSlotAndDetailNormal_MapConsistently()
        {
            using var temp = new TempDir("hair_packed_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-hair-packed", "2022.3.40f1");

            var hairShader = CreateSyntheticShader(sf, 1, "Custom/CharacterHair", renderType: "Opaque", queue: "Geometry");
            var hairDiffuse = CreateSolidRgbaTexture2D(sf, 2, "T_Hero_Hair_Diffuse", 70, 50, 40, 255);
            var detailNormal = CreateSolidRgbaTexture2D(sf, 3, "T_Hair_DetailNormal", 128, 128, 255, 255);

            var mat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_CharacterHair",
                hairShader,
                texEnvs: new[]
                {
                    ("_Tex_ColorA_HairSpecMap", hairDiffuse),
                    ("_RockDetailNormal", detailNormal)
                },
                floats: new[] { ("_CULL_MODE", 0f) });

            Assert.Equal(0, ModelConverter.GetTextureDestination("_Tex_ColorA_HairSpecMap"));
            Assert.Equal(1, ModelConverter.GetTextureDestination("_RockDetailNormal"));

            var previewSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(mat);
            var glbMat = ExportSingleMaterialToGlb(sf, mat, temp.Path, "hair_packed.glb", out _);

            Assert.Same(hairDiffuse, previewSurface.DirectTexture);
            Assert.Same(detailNormal, previewSurface.DirectNormalTexture);
            Assert.True(previewSurface.IsDoubleSided);

            Assert.True(glbMat.GetProperty("pbrMetallicRoughness").TryGetProperty("baseColorTexture", out _));
            Assert.True(glbMat.TryGetProperty("normalTexture", out _));
            Assert.True(glbMat.GetProperty("doubleSided").GetBoolean());
        }

        [Fact]
        public void PreviewAndExportParity_ShaderGraphCustomSlotsAndUrpOpaqueOverridingStaleHdrpSurfaceType()
        {
            using var temp = new TempDir("shadergraph_urp_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-sg-urp", "2022.3.40f1");

            var sgShader = CreateSyntheticShader(sf, 1, "Shader Graphs/StylizedFoliage", renderType: "Opaque", queue: "AlphaTest");
            var leafTex = CreateSolidRgbaTexture2D(sf, 2, "T_Canopy_Albedo", 60, 160, 55, 255);
            var normalTex = CreateSolidRgbaTexture2D(sf, 3, "T_Canopy_Normal", 128, 128, 255, 255);

            // Real-world URP Shader Graph vegetation often serializes stale HDRP _SurfaceType=1 alongside URP _Surface=0 + _AlphaClip=1.
            var mat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_CanopyCard",
                sgShader,
                texEnvs: new[]
                {
                    ("_AlbedoMap", leafTex),
                    ("_NormalTex", normalTex)
                },
                floats: new[]
                {
                    ("_Surface", 0f),
                    ("_SurfaceType", 1f),
                    ("_AlphaClip", 1f),
                    ("_MaskClipValue", 0.42f),
                    ("_DoubleSidedEnable", 1f),
                    ("_NormalStrength", 1.5f)
                },
                keywords: new[] { "_ALPHATEST_ON" });

            var previewSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(mat);
            var glbMat = ExportSingleMaterialToGlb(sf, mat, temp.Path, "sg_foliage.glb", out _);

            Assert.Same(leafTex, previewSurface.DirectTexture);
            Assert.Same(normalTex, previewSurface.DirectNormalTexture);
            Assert.Equal((int)MaterialPbrAlphaMode.Mask, previewSurface.AlphaMode);
            Assert.Equal(0.42f, previewSurface.AlphaCutoff, 3);
            Assert.Equal(1.5f, previewSurface.NormalScale, 3);
            Assert.True(previewSurface.IsDoubleSided);

            Assert.Equal("MASK", glbMat.GetProperty("alphaMode").GetString());
            Assert.Equal(0.42f, glbMat.GetProperty("alphaCutoff").GetSingle(), 3);
            Assert.True(glbMat.GetProperty("doubleSided").GetBoolean());
            Assert.Equal(1.5f, glbMat.GetProperty("normalTexture").GetProperty("scale").GetSingle(), 3);
        }

        [Fact]
        public void PreviewAndExportParity_CutoutFoliageVsExplicitOpaqueGrassAndDisabledUseAlphaClip()
        {
            using var temp = new TempDir("foliage_vs_opaque_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-foliage-opaque", "2022.3.40f1");

            var leafTex = CreateSolidRgbaTexture2D(sf, 2, "T_Leaf_Color", 70, 180, 70, 255);

            // 1. Cutout foliage with _LeafTex
            var leafShader = CreateSyntheticShader(sf, 1, "Custom/FoliageLeaves", renderType: "Opaque", queue: "Geometry");
            var leafMat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_TreeLeaves",
                leafShader,
                texEnvs: new[] { ("_LeafTex", leafTex) });

            var leafPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(leafMat);
            var leafGlb = ExportSingleMaterialToGlb(sf, leafMat, temp.Path, "leaf.glb", out _);
            Assert.Same(leafTex, leafPreview.DirectTexture);
            Assert.Equal((int)MaterialPbrAlphaMode.Mask, leafPreview.AlphaMode);
            Assert.True(leafPreview.IsDoubleSided);
            Assert.Equal("MASK", leafGlb.GetProperty("alphaMode").GetString());
            Assert.True(leafGlb.GetProperty("doubleSided").GetBoolean());

            // 2. Explicitly opaque stylized grass (_AlphaClipping = 0, Queue = 2000)
            var grassShader = CreateSyntheticShader(sf, 11, "Custom/StylizedGrass", renderType: "Opaque", queue: "Geometry");
            var grassMat = CreateSyntheticMaterial(
                sf,
                12,
                "Mat_OpaqueGrass",
                grassShader,
                texEnvs: new[] { ("_BaseMap", leafTex) },
                floats: new[] { ("_AlphaClipping", 0f) });
            grassMat.m_CustomRenderQueue = 2000;

            var grassPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(grassMat);
            var grassGlb = ExportSingleMaterialToGlb(sf, grassMat, temp.Path, "grass.glb", out _);
            Assert.Equal((int)MaterialPbrAlphaMode.Opaque, grassPreview.AlphaMode);
            Assert.False(grassGlb.TryGetProperty("alphaMode", out var grassAlpha) && grassAlpha.GetString() != "OPAQUE");

            // 3. Custom shader with _AlphaClip = 0.50 threshold but _UseAlphaClip = 0.00 toggle -> must remain OPAQUE
            var fxShader = CreateSyntheticShader(sf, 13, "Custom/OpaquePanel", renderType: "Opaque", queue: "Geometry");
            var fxMat = CreateSyntheticMaterial(
                sf,
                14,
                "Mat_ThresholdOnlyPanel",
                fxShader,
                texEnvs: new[] { ("_MainTex", leafTex) },
                floats: new[]
                {
                    ("_AlphaClip", 0.50f),
                    ("_UseAlphaClip", 0.0f)
                });

            var fxPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(fxMat);
            var fxGlb = ExportSingleMaterialToGlb(sf, fxMat, temp.Path, "panel.glb", out _);
            Assert.Equal((int)MaterialPbrAlphaMode.Opaque, fxPreview.AlphaMode);
            Assert.False(fxGlb.TryGetProperty("alphaMode", out var fxAlpha) && fxAlpha.GetString() != "OPAQUE");
        }

        [Fact]
        public void PreviewAndExportParity_CustomEmissivePropertiesAndTextMeshProGlowGuard()
        {
            using var temp = new TempDir("emission_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-emission", "2022.3.40f1");

            // 1. Custom emissive shader using _EmissionCol + _EmisIntensity + _UseEmission
            var customEmShader = CreateSyntheticShader(sf, 1, "Custom/NeonSign", renderType: "Opaque", queue: "Geometry");
            var neonMat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_NeonSign",
                customEmShader,
                floats: new[]
                {
                    ("_UseEmission", 1f),
                    ("_EmisIntensity", 2.0f)
                },
                colors: new[]
                {
                    ("_Color", new Color(0.1f, 0.1f, 0.1f, 1f)),
                    ("_EmissionCol", new Color(0.5f, 0.25f, 0.0f, 1f))
                });

            var neonPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(neonMat);
            var neonGlb = ExportSingleMaterialToGlb(sf, neonMat, temp.Path, "neon.glb", out _);
            Assert.True(neonPreview.EmissionColor.X > 0.8f);
            Assert.True(neonGlb.TryGetProperty("emissiveFactor", out var neonEm));
            Assert.True(neonEm[0].GetSingle() > 0.5f);

            // 2. TextMeshPro/Distance Field with _GlowColor but WITHOUT GLOW_ON -> non-emissive in both Preview 3D and GLB!
            var tmpShader = CreateSyntheticShader(sf, 2, "TextMeshPro/Distance Field", renderType: "Transparent", queue: "Transparent");
            var tmpNoGlowMat = CreateSyntheticMaterial(
                sf,
                11,
                "Mat_TmpPlain",
                tmpShader,
                colors: new[]
                {
                    ("_FaceColor", new Color(1f, 1f, 1f, 1f)),
                    ("_GlowColor", new Color(1f, 0.5f, 0f, 1f))
                });

            var tmpNoGlowPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(tmpNoGlowMat);
            var tmpNoGlowGlb = ExportSingleMaterialToGlb(sf, tmpNoGlowMat, temp.Path, "tmp_noglow.glb", out _);
            Assert.True(tmpNoGlowPreview.EmissionColor.LengthSquared() <= 1e-6f);
            Assert.False(tmpNoGlowGlb.TryGetProperty("emissiveFactor", out var noGlowEm)
                && (noGlowEm[0].GetSingle() > 1e-3f || noGlowEm[1].GetSingle() > 1e-3f || noGlowEm[2].GetSingle() > 1e-3f));

            // 3. TextMeshPro/Distance Field WITH GLOW_ON -> emissive in both Preview 3D and GLB!
            var tmpGlowMat = CreateSyntheticMaterial(
                sf,
                12,
                "Mat_TmpGlowing",
                tmpShader,
                colors: new[]
                {
                    ("_FaceColor", new Color(1f, 1f, 1f, 1f)),
                    ("_GlowColor", new Color(0.2f, 0.9f, 1f, 1f))
                },
                keywords: new[] { "GLOW_ON" });

            var tmpGlowPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(tmpGlowMat);
            var tmpGlowGlb = ExportSingleMaterialToGlb(sf, tmpGlowMat, temp.Path, "tmp_glow.glb", out _);
            Assert.True(tmpGlowPreview.EmissionColor.Z > 0.5f);
            Assert.True(tmpGlowGlb.TryGetProperty("emissiveFactor", out var glowEm) && glowEm[2].GetSingle() > 0.5f);
        }

        [Fact]
        public void PreviewAndExportParity_SubShaderBlendTagsAdditiveUnlitAndSkyboxVsWater()
        {
            using var temp = new TempDir("subshader_tags_parity");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-subshader-parity", "2022.3.40f1");

            // 1. Custom additive particle shader defined via SubShader tags + pass blend/cull state (no _Surface/_Mode float!)
            var fxShader = CreateSyntheticShader(
                sf,
                1,
                "Custom/BeamEffect",
                renderType: "Transparent",
                queue: "Transparent",
                srcBlend: 5f,   // SrcAlpha
                dstBlend: 1f,   // One (Additive)
                culling: 0f);   // Cull Off
            var beamMat = CreateSyntheticMaterial(
                sf,
                10,
                "Mat_LightBeam",
                fxShader,
                colors: new[] { ("_TintColor", new Color(1f, 0.85f, 0.4f, 0.6f)) });

            var beamPreview = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(beamMat);
            var beamGlb = ExportSingleMaterialToGlb(sf, beamMat, temp.Path, "beam.glb", out _);
            Assert.Equal((int)MaterialPbrAlphaMode.Blend, beamPreview.AlphaMode);
            Assert.True(beamPreview.IsUnlit);
            Assert.True(beamPreview.IsDoubleSided);
            Assert.Equal("BLEND", beamGlb.GetProperty("alphaMode").GetString());
            Assert.True(beamGlb.GetProperty("doubleSided").GetBoolean());
            Assert.True(beamGlb.TryGetProperty("extensions", out var beamExts)
                && beamExts.TryGetProperty("KHR_materials_unlit", out _));

            // 2. Custom/Skybox with wave/cloud parameters must classify as Sky (Unlit), NOT Water/Transmission!
            var skyShader = CreateSyntheticShader(sf, 2, "Custom/Skybox", renderType: "Background", queue: "Background");
            var skyMat = CreateSyntheticMaterial(
                sf,
                11,
                "Mat_DaySkybox",
                skyShader,
                floats: new[] { ("_CloudWaveSpeed", 0.2f) },
                colors: new[] { ("_SkyTint", new Color(0.35f, 0.6f, 0.95f, 1f)) });

            var skyGlb = ExportSingleMaterialToGlb(sf, skyMat, temp.Path, "sky.glb", out var skyResult);
            var skyRes = Assert.Single(skyResult.Manifest!.ShaderResolutions);
            Assert.Equal("Sky", skyRes.Classification);
            Assert.True(skyGlb.TryGetProperty("extensions", out var skyExts)
                && skyExts.TryGetProperty("KHR_materials_unlit", out _)
                && !skyExts.TryGetProperty("KHR_materials_transmission", out _));
        }

        private static JsonElement ExportSingleMaterialToGlb(
            SerializedFile sf,
            Material mat,
            string tempDir,
            string fileName,
            out SceneGlbExportResult result)
        {
            long baseId = mat.m_PathID * 100 + 5000;
            var mesh = CreateUnitTriangleMesh(sf, baseId, $"Mesh_{mat.m_Name}");
            var go = CreateMeshGameObject(sf, baseId + 1, $"Node_{mat.m_Name}", mesh, mat);
            var outPath = Path.Combine(tempDir, fileName);

            result = new SceneGlbExporter().ExportScene(
                new[] { go },
                new SceneGlbExportOptions { OutputPath = outPath, SceneName = "ParityScene", WriteManifest = true });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(File.Exists(outPath));
            using var doc = ParseGlbJson(outPath);
            var materials = doc.RootElement.GetProperty("materials");
            Assert.True(materials.GetArrayLength() >= 1);
            return materials[0].Clone();
        }

        private static JsonDocument ParseGlbJson(string glbPath)
        {
            var bytes = File.ReadAllBytes(glbPath);
            Assert.True(bytes.Length >= 20);
            Assert.Equal("glTF", Encoding.ASCII.GetString(bytes, 0, 4));
            int jsonChunkLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
            Assert.Equal(0x4E4F534A, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4)));
            var jsonSpan = bytes.AsSpan(20, jsonChunkLen);
            return JsonDocument.Parse(Encoding.UTF8.GetString(jsonSpan).TrimEnd('\0', ' '));
        }

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>())) { Endian = EndianType.LittleEndian };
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
            var info = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
            sf.ObjectInfoDic[pathId] = info;
            sf.m_Objects.Add(info);
            return obj;
        }

        private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
            => new PPtr<T>(fileId, pathId, sf);

        private static Shader CreateSyntheticShader(
            SerializedFile sf,
            long pathId,
            string shaderName,
            string? renderType = null,
            string? queue = null,
            float srcBlend = 1f,
            float dstBlend = 0f,
            float culling = 2f)
        {
            var shader = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
            shader.m_Name = shaderName;

            var tagList = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(renderType))
            {
                tagList.Add(new KeyValuePair<string, string>("RenderType", renderType));
            }
            if (!string.IsNullOrWhiteSpace(queue))
            {
                tagList.Add(new KeyValuePair<string, string>("Queue", queue));
            }

            var rtBlend0 = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
            rtBlend0.srcBlend = MakeFloatVal(srcBlend);
            rtBlend0.destBlend = MakeFloatVal(dstBlend);
            rtBlend0.srcBlendAlpha = MakeFloatVal(srcBlend);
            rtBlend0.destBlendAlpha = MakeFloatVal(dstBlend);
            rtBlend0.colMask = MakeFloatVal(15f);

            var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
            state.m_Name = "Forward";
            state.rtBlend = new[] { rtBlend0 };
            state.culling = MakeFloatVal(culling);
            state.zWrite = MakeFloatVal(dstBlend > 0.5f ? 0f : 1f);

            var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
            pass.m_Name = "ForwardBase";
            pass.m_Type = PassType.Normal;
            pass.m_State = state;
            pass.m_Tags = MakeTagMap(Array.Empty<KeyValuePair<string, string>>());

            var sub = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
            sub.m_Tags = MakeTagMap(tagList.ToArray());
            sub.m_Passes = new[] { pass };

            var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
            propInfo.m_Props = Array.Empty<SerializedProperty>();

            var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            parsed.m_Name = shaderName;
            parsed.m_PropInfo = propInfo;
            parsed.m_SubShaders = new[] { sub };
            shader.m_ParsedForm = parsed;
            return shader;
        }

        private static SerializedShaderFloatValue MakeFloatVal(float value)
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = value;
            fv.name = string.Empty;
            return fv;
        }

        private static SerializedTagMap MakeTagMap(KeyValuePair<string, string>[] tags)
        {
            var tm = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
            tm.tags = tags;
            return tm;
        }

        private static Material CreateSyntheticMaterial(
            SerializedFile sf,
            long pathId,
            string name,
            Shader? shader,
            (string Key, Texture2D Texture)[]? texEnvs = null,
            (string Key, float Value)[]? floats = null,
            (string Key, Color Value)[]? colors = null,
            string[]? keywords = null)
        {
            var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
            mat.m_Name = name;
            mat.m_Shader = shader != null ? CreatePPtr<Shader>(sf, 0, shader.m_PathID) : CreatePPtr<Shader>(sf, 0, 0);
            mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
            mat.m_CustomRenderQueue = -1;
            mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs = texEnvs != null
                    ? texEnvs.Select(t =>
                    {
                        var env = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
                        env.m_Texture = CreatePPtr<Texture>(sf, 0, t.Texture.m_PathID);
                        env.m_Scale = new Vector2(1f, 1f);
                        env.m_Offset = new Vector2(0f, 0f);
                        return new KeyValuePair<string, UnityTexEnv>(t.Key, env);
                    }).ToArray()
                    : Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
                m_Floats = floats != null
                    ? floats.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray()
                    : Array.Empty<KeyValuePair<string, float>>(),
                m_Ints = Array.Empty<KeyValuePair<string, int>>(),
                m_Colors = colors != null
                    ? colors.Select(c => new KeyValuePair<string, Color>(c.Key, c.Value)).ToArray()
                    : Array.Empty<KeyValuePair<string, Color>>()
            };
            return mat;
        }

        private static GameObject CreateMeshGameObject(SerializedFile sf, long baseId, string name, Mesh mesh, Material mat)
        {
            var go = CreateSyntheticObject<GameObject>(sf, baseId, ClassIDType.GameObject);
            go.m_Name = name;
            go.m_IsActive = true;
            go.m_Layer = 0;

            var tr = CreateSyntheticObject<Transform>(sf, baseId + 1, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            tr.m_LocalPosition = Vector3.Zero;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = Vector3.One;
            tr.m_Father = CreatePPtr<Transform>(sf, 0, 0);
            tr.m_Children = Array.Empty<PPtr<Transform>>();

            var mf = CreateSyntheticObject<MeshFilter>(sf, baseId + 2, ClassIDType.MeshFilter);
            mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sf, 0, mesh.m_PathID);

            var mr = CreateSyntheticObject<MeshRenderer>(sf, baseId + 3, ClassIDType.MeshRenderer);
            mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mr.m_Enabled = true;
            mr.m_CastShadows = Renderer.ShadowCastingModeOn;
            mr.m_ReceiveShadows = 1;
            mr.m_Materials = new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) };
            mr.m_SubsetIndices = Array.Empty<uint>();

            go.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, tr.m_PathID),
                CreatePPtr<Component>(sf, 0, mf.m_PathID),
                CreatePPtr<Component>(sf, 0, mr.m_PathID)
            };
            return go;
        }

        private static Mesh CreateUnitTriangleMesh(SerializedFile sf, long pathId, string name)
        {
            var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
            mesh.m_Name = name;
            mesh.m_VertexCount = 3;
            mesh.m_Vertices = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            mesh.m_Normals = new[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_UV0 = new[] { 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_Indices = new List<uint> { 0, 1, 2 };
            var sub0 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            sub0.firstByte = 0;
            sub0.indexCount = 3;
            sub0.topology = GfxPrimitiveType.Triangles;
            sub0.firstVertex = 0;
            sub0.vertexCount = 3;
            mesh.m_SubMeshes = new[] { sub0 };
            typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
            typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
            return mesh;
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
            tex.m_TextureSettings = new GLTextureSettings();
            tex.image_data = new ResourceReader(pixels);
            return tex;
        }

        private sealed class TempDir : IDisposable
        {
            public string Path { get; }

            public TempDir(string prefix)
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
                Directory.CreateDirectory(Path);
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
