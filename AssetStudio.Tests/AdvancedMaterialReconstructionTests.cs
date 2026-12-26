#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Modding;
using SkiaSharp;
using Xunit;
using Color = AssetStudio.Color;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;
using UnityVector2 = AssetStudio.Vector2;

namespace AssetStudio.Tests;

public sealed class AdvancedMaterialReconstructionTests
{
    private const float FloatTol = 1e-4f;

    [Fact]
    public void AllTwentyMaterialProperties_RoundTripAcrossCanonicalSurfaceIntermediateAndProjection()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "all_twenty.assets", [2022, 3, 20, 1]);

        var albedoTex = CreateSyntheticTexture2D(sf, 10, "BaseTex", TextureFormat.RGBA32, 64, 64, 7, colorSpace: 1,
            new GLTextureSettings { m_WrapMode = 0, m_WrapV = 0, m_WrapW = 0, m_FilterMode = 2, m_Aniso = 4, m_MipBias = 0f });
        var normalTex = CreateSyntheticTexture2D(sf, 11, "NormalTex", TextureFormat.DXT5, 64, 64, 7, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 0, m_WrapV = 0, m_WrapW = 0, m_FilterMode = 2, m_Aniso = 4, m_MipBias = 0f });
        var maskTex = CreateSyntheticTexture2D(sf, 12, "MaskTex", TextureFormat.RGBA32, 64, 64, 7, colorSpace: 0);
        var emissionTex = CreateSyntheticTexture2D(sf, 13, "EmissionTex", TextureFormat.RGBAHalf, 32, 32, 6, colorSpace: 0);
        var detailAlbedoTex = CreateSyntheticTexture2D(sf, 14, "DetailAlbedoTex", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 1);
        var detailNormalTex = CreateSyntheticTexture2D(sf, 15, "DetailNormalTex", TextureFormat.DXT5, 32, 32, 6, colorSpace: 0);
        var heightTex = CreateSyntheticTexture2D(sf, 16, "HeightTex", TextureFormat.R8, 32, 32, 6, colorSpace: 0);

        var metallicMat = CreateSyntheticMaterial(
            sf,
            pathId: 100,
            name: "FullPbrMetallic",
            shaderName: "HDRP/Lit",
            colors:
            [
                new("_BaseColor", new Color(0.62f, 0.44f, 0.28f, 0.85f)),
                new("_TintColor", new Color(0.5f, 0.75f, 1.0f, 1.0f)),
                new("_EmissiveColorLDR", new Color(2.25f, 1.125f, 0.375f, 1.0f)),
                new("_DetailColor", new Color(0.9f, 0.8f, 0.7f, 1.0f)),
                new("_SubsurfaceColor", new Color(0.95f, 0.25f, 0.15f, 1.0f)),
                new("_DiffusionProfileAsset", new Color(0.1f, 0.2f, 0.3f, 0.4f))
            ],
            floats:
            [
                new("_Metallic", 0.73f),
                new("_Smoothness", 0.68f),
                new("_OcclusionStrength", 0.81f),
                new("_AORemapMin", 0.12f),
                new("_AORemapMax", 0.94f),
                new("_UseEmissiveIntensity", 1f),
                new("_EmissiveIntensity", 2.0f),
                new("_AlphaCutoffEnable", 1f),
                new("_AlphaCutoff", 0.37f),
                new("_NormalScale", 1.6f),
                new("_HeightAmplitude", 0.08f),
                new("_Parallax", 0.045f),
                new("_DetailAlbedoScale", 1.35f),
                new("_DetailNormalMapScale", 0.85f),
                new("_CoatMask", 0.72f),
                new("_ClearCoatSmoothness", 0.9f),
                new("_Anisotropy", 0.65f),
                new("_Transmission", 0.55f),
                new("_TransmissionEnable", 1f),
                new("_IOR", 1.45f),
                new("_SubsurfaceMask", 0.82f),
                new("_DiffusionProfileHash", 42f)
            ],
            texEnvs:
            [
                new("_BaseColorMap", MakeTexEnv(sf, albedoTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_NormalMap", MakeTexEnv(sf, normalTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_MaskMap", MakeTexEnv(sf, maskTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_EmissiveColorMap", MakeTexEnv(sf, emissionTex.m_PathID, 1f, 1f, 0f, 0f)),
                new("_DetailAlbedoMap", MakeTexEnv(sf, detailAlbedoTex.m_PathID, 4f, 4f, 0.25f, 0.5f)),
                new("_DetailNormalMap", MakeTexEnv(sf, detailNormalTex.m_PathID, 4f, 4f, 0.25f, 0.5f)),
                new("_HeightMap", MakeTexEnv(sf, heightTex.m_PathID, 2f, 3f, 0.1f, 0.2f))
            ],
            validKeywords: ["_NORMALMAP", "_EMISSIVE_COLOR_MAP", "_MASKMAP", "_DETAIL_MAP", "_ALPHATEST_ON"]);

        var rec = UnifiedMaterialReconstructor.Reconstruct(metallicMat, resolvedShaderName: "HDRP/Lit");
        var pbr = rec.ToPbrSurface();
        var doc = IntermediateMaterialBuilder.Build(metallicMat, explicitShaderName: "HDRP/Lit");
        var projFromDoc = MaterialPreviewProjectionService.Project(doc);
        var projFromRec = MaterialPreviewProjectionService.Project(rec);

        // Verify base color and separate tint without double-tinting BaseColor.
        AssertVec4Near(new NumericsVector4(0.62f, 0.44f, 0.28f, 0.85f), rec.BaseColor, FloatTol);
        AssertVec4Near(rec.BaseColor, rec.Albedo, FloatTol);
        AssertVec4Near(new NumericsVector4(0.5f, 0.75f, 1.0f, 1.0f), rec.Tint, FloatTol);
        Assert.Equal(0.85f, rec.Opacity, 4);
        Assert.Equal(0.73f, rec.Metallic, 4);
        Assert.Equal(0.68f, rec.Smoothness, 4);
        Assert.Equal(0.32f, rec.Roughness, 4);
        Assert.Equal(0.81f, rec.AmbientOcclusion, 4);
        Assert.Equal(0.12f, rec.AoRemapMin, 4);
        Assert.Equal(0.94f, rec.AoRemapMax, 4);
        AssertVec3Near(new NumericsVector3(4.5f, 2.25f, 0.75f), rec.Emission, FloatTol);
        Assert.Equal(0.37f, rec.AlphaCutoff, 4);
        Assert.Equal(MaterialPbrAlphaMode.Mask, rec.AlphaMode);
        Assert.Equal(1.6f, rec.NormalStrength, 4);
        Assert.Equal(0.08f, rec.Height, 4);
        Assert.Equal(0.045f, rec.Parallax, 4);
        AssertVec4Near(new NumericsVector4(0.9f * 1.35f, 0.8f * 1.35f, 0.7f * 1.35f, 1.0f), rec.DetailAlbedo, FloatTol);
        Assert.Equal(0.85f, rec.DetailNormal, 4);
        Assert.Equal(0.72f, rec.ClearCoat, 4);
        Assert.Equal(0.10f, rec.ClearCoatRoughness, 4);
        Assert.Equal(0.65f, rec.Anisotropy, 4);
        Assert.Equal(0.55f, rec.Transmission, 4);
        Assert.Equal(1.45f, rec.Ior, 4);
        Assert.Equal(0.82f, rec.SubsurfaceScattering, 4);
        Assert.True(rec.UnknownProperties.Count == 0);
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "Emission" && d.Reason.Contains("Unclamped HDR", StringComparison.OrdinalIgnoreCase));

        // MaterialPbrSurface parity
        AssertVec4Near(rec.BaseColor, pbr.BaseColor, FloatTol);
        Assert.Equal(rec.Metallic, pbr.Metallic, 4);
        Assert.Equal(rec.Smoothness, pbr.Smoothness, 4);
        Assert.Equal(rec.Roughness, pbr.Roughness, 4);
        Assert.Equal(rec.AmbientOcclusion, pbr.OcclusionStrength, 4);
        AssertVec3Near(rec.Emission, pbr.EmissionColor, FloatTol);
        Assert.Equal(rec.AlphaCutoff, pbr.AlphaCutoff, 4);
        Assert.Equal(rec.NormalStrength, pbr.NormalScale, 4);
        Assert.Equal(rec.ClearCoat, pbr.ClearCoat, 4);
        Assert.Equal(rec.ClearCoatRoughness, pbr.ClearCoatRoughness, 4);
        Assert.Equal(rec.Transmission, pbr.Transmission, 4);
        Assert.Equal(rec.Ior, pbr.Ior, 4);
        Assert.Equal(rec.AoRemapMin, pbr.AoRemapMin, 4);
        Assert.Equal(rec.AoRemapMax, pbr.AoRemapMax, 4);

        // IntermediateMaterialDocument & MaterialPreviewProjectionService parity
        Assert.NotNull(doc.Reconstructed);
        Assert.Contains(doc.StandardProperties, p => p.Name == "_DiffusionProfileAsset" && p.MappedPbrSlot == "SubsurfaceProfile");
        Assert.Contains(doc.StandardProperties, p => p.Name == "_SubsurfaceColor" && p.MappedPbrSlot == "SubsurfaceColor");
        Assert.Contains(doc.StandardProperties, p => p.Name == "_SubsurfaceMask" && p.MappedPbrSlot == "SubsurfaceMask");

        foreach (var proj in new[] { projFromDoc, projFromRec })
        {
            Assert.Equal(0.62f, proj.BaseColor[0], 4);
            Assert.Equal(0.44f, proj.BaseColor[1], 4);
            Assert.Equal(0.28f, proj.BaseColor[2], 4);
            Assert.Equal(0.85f, proj.BaseColor[3], 4);
            Assert.Equal(0.73f, proj.Metallic, 4);
            Assert.Equal(0.68f, proj.Smoothness, 4);
            Assert.Equal(0.32f, proj.Roughness, 4);
            Assert.Equal(0.81f, proj.OcclusionStrength, 4);
            Assert.Equal(4.5f, proj.EmissionColor[0], 4);
            Assert.Equal(2.25f, proj.EmissionColor[1], 4);
            Assert.Equal(0.75f, proj.EmissionColor[2], 4);
            Assert.Equal(0.37f, proj.AlphaCutoff, 4);
            Assert.Equal(1.6f, proj.NormalScale, 4);
            Assert.Equal(0.08f, proj.Height, 4);
            Assert.Equal(0.045f, proj.Parallax, 4);
            Assert.Equal(0.9f * 1.35f, proj.DetailAlbedo[0], 4);
            Assert.Equal(0.85f, proj.DetailNormal, 4);
            Assert.Equal(0.72f, proj.ClearCoat, 4);
            Assert.Equal(0.10f, proj.ClearCoatRoughness, 4);
            Assert.Equal(0.65f, proj.Anisotropy, 4);
            Assert.Equal(0.55f, proj.Transmission, 4);
            Assert.Equal(1.45f, proj.Ior, 4);
            Assert.Equal(0.82f, proj.SubsurfaceScattering, 4);
        }

        // Specular workflow + explicit Roughness bidirectional sync
        var specTex = CreateSyntheticTexture2D(sf, 20, "SpecGlossTex", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 1);
        var specMat = CreateSyntheticMaterial(
            sf,
            pathId: 101,
            name: "UrpSpecularRough",
            shaderName: "Universal Render Pipeline/Lit",
            colors:
            [
                new("_BaseColor", new Color(0.3f, 0.5f, 0.7f, 1.0f)),
                new("_SpecColor", new Color(0.85f, 0.65f, 0.45f, 1.0f))
            ],
            floats:
            [
                new("_WorkflowMode", 0f),
                new("_Roughness", 0.27f)
            ],
            texEnvs:
            [
                new("_SpecGlossMap", MakeTexEnv(sf, specTex.m_PathID, 1f, 1f, 0f, 0f))
            ],
            validKeywords: ["_SPECULAR_SETUP"]);

        var specRec = UnifiedMaterialReconstructor.Reconstruct(specMat, resolvedShaderName: "Universal Render Pipeline/Lit");
        Assert.Equal(MaterialPbrWorkflow.SpecularGlossiness, specRec.Workflow);
        AssertVec3Near(new NumericsVector3(0.85f, 0.65f, 0.45f), specRec.Specular, FloatTol);
        Assert.Equal(0.27f, specRec.Roughness, 4);
        Assert.Equal(0.73f, specRec.Smoothness, 4);
        Assert.Equal(MaskMapPackingKind.SpecularAlphaSmoothness, specRec.MaskPacking);
        Assert.NotNull(specRec.GetTextureBinding("Specular"));
    }

    [Fact]
    public void PackedChannelMapResolver_ResolvesLegacyStandardUrpHdrpAndGltfLayouts()
    {
        var legacy = PackedChannelMapResolver.Resolve(
            [4, 6, 7], MaterialRenderPipelineKind.Unknown, "Specular",
            keywords: null,
            new Dictionary<string, float> { ["_Shininess"] = 0.64f },
            "_MainTex");
        Assert.NotNull(legacy);
        Assert.Equal(PackedChannelMapKind.LegacyDiffuseAlphaGloss, legacy!.Kind);
        Assert.Equal(MaterialRenderPipelineKind.BuiltIn, legacy.Pipeline);
        Assert.Contains(legacy.Channels, c => c.SourceChannel == "A" && c.Source == PackedChannelSource.Gloss && c.ScalePropertyName == "_Shininess");

        var std53 = PackedChannelMapResolver.Resolve(
            [5, 3, 4], MaterialRenderPipelineKind.BuiltIn, "Standard",
            keywords: null,
            new Dictionary<string, float> { ["_Glossiness"] = 0.55f },
            "_MetallicGlossMap");
        Assert.NotNull(std53);
        Assert.Equal(PackedChannelMapKind.StandardMetallicGloss, std53!.Kind);
        Assert.Contains(std53.Channels, c => c.SourceChannel == "A" && c.ScalePropertyName == "_Glossiness" && MathF.Abs((c.ScaleValue ?? 0f) - 0.55f) < FloatTol);

        var std56 = PackedChannelMapResolver.Resolve(
            [5, 6, 0], MaterialRenderPipelineKind.BuiltIn, "Standard",
            keywords: null,
            new Dictionary<string, float> { ["_Glossiness"] = 0.4f, ["_GlossMapScale"] = 0.88f },
            "_MetallicGlossMap");
        Assert.NotNull(std56);
        Assert.Equal(PackedChannelMapKind.StandardMetallicGloss, std56!.Kind);
        Assert.Contains(std56.Channels, c => c.SourceChannel == "A" && c.ScalePropertyName == "_GlossMapScale" && MathF.Abs((c.ScaleValue ?? 0f) - 0.88f) < FloatTol);

        var albedoAlpha = PackedChannelMapResolver.Resolve(
            [2022, 3, 10], MaterialRenderPipelineKind.BuiltIn, "Standard",
            keywords: null,
            new Dictionary<string, float> { ["_SmoothnessTextureChannel"] = 1f, ["_GlossMapScale"] = 0.77f },
            "_MainTex");
        Assert.NotNull(albedoAlpha);
        Assert.Equal(PackedChannelMapKind.AlbedoAlphaSmoothness, albedoAlpha!.Kind);
        Assert.Contains(albedoAlpha.Channels, c => c.SourceChannel == "A" && c.Source == PackedChannelSource.Smoothness);

        Assert.Equal(MaterialRenderPipelineKind.Lwrp, PackedChannelMapResolver.InferPipeline("Lightweight Render Pipeline/Lit", [2019, 2, 0]));
        var urpSpec = PackedChannelMapResolver.Resolve(
            [2021, 3, 1], MaterialRenderPipelineKind.Urp, "Universal Render Pipeline/Lit",
            keywords: null,
            new Dictionary<string, float> { ["_WorkflowMode"] = 0f, ["_Smoothness"] = 0.6f },
            "_SpecGlossMap");
        Assert.NotNull(urpSpec);
        Assert.Equal(PackedChannelMapKind.StandardSpecGloss, urpSpec!.Kind);
        Assert.Contains(urpSpec.Channels, c => c.SourceChannel == "RGB" && c.Source == PackedChannelSource.Specular);

        var urpOcc = PackedChannelMapResolver.Resolve(
            [2021, 3, 1], MaterialRenderPipelineKind.Urp, "Universal Render Pipeline/Lit",
            keywords: null,
            new Dictionary<string, float> { ["_OcclusionStrength"] = 0.75f },
            "_OcclusionMap");
        Assert.NotNull(urpOcc);
        Assert.Equal(PackedChannelMapKind.UrpOcclusionGreen, urpOcc!.Kind);
        Assert.Contains(urpOcc.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.AmbientOcclusion && c.ScalePropertyName == "_OcclusionStrength");

        var urpCoat = PackedChannelMapResolver.Resolve(
            [2021, 3, 1], MaterialRenderPipelineKind.Urp, "Universal Render Pipeline/Lit",
            keywords: null, numericProperties: null, "_ClearCoatMap");
        Assert.NotNull(urpCoat);
        Assert.Equal(PackedChannelMapKind.UrpClearCoatMap, urpCoat!.Kind);
        Assert.Contains(urpCoat.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.CoatMask);
        Assert.Contains(urpCoat.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.CoatSmoothness);

        var hdrpMask = PackedChannelMapResolver.Resolve(
            [2022, 3, 20], MaterialRenderPipelineKind.Hdrp, "HDRP/Lit",
            keywords: null,
            new Dictionary<string, float>
            {
                ["_MetallicRemapMin"] = 0.1f,
                ["_MetallicRemapMax"] = 0.9f,
                ["_AORemapMin"] = 0.2f,
                ["_AORemapMax"] = 0.8f,
                ["_SmoothnessRemapMin"] = 0.15f,
                ["_SmoothnessRemapMax"] = 0.95f
            },
            "_MaskMap");
        Assert.NotNull(hdrpMask);
        Assert.Equal(PackedChannelMapKind.HdrpMaskMap, hdrpMask!.Kind);
        Assert.Contains(hdrpMask.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.Metallic && MathF.Abs(c.RemapMin - 0.1f) < FloatTol && MathF.Abs(c.RemapMax - 0.9f) < FloatTol);
        Assert.Contains(hdrpMask.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.AmbientOcclusion && MathF.Abs(c.RemapMin - 0.2f) < FloatTol && MathF.Abs(c.RemapMax - 0.8f) < FloatTol);
        Assert.Contains(hdrpMask.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.DetailMask);
        Assert.Contains(hdrpMask.Channels, c => c.SourceChannel == "A" && c.Source == PackedChannelSource.Smoothness && MathF.Abs(c.RemapMin - 0.15f) < FloatTol && MathF.Abs(c.RemapMax - 0.95f) < FloatTol);

        var hdrpDetail = PackedChannelMapResolver.Resolve(
            [2022, 3, 20], MaterialRenderPipelineKind.Hdrp, "HDRP/Lit",
            keywords: null, numericProperties: null, "_DetailMap");
        Assert.NotNull(hdrpDetail);
        Assert.Equal(PackedChannelMapKind.HdrpDetailMap, hdrpDetail!.Kind);
        Assert.Equal(4, hdrpDetail.Channels.Count);
        Assert.Contains(hdrpDetail.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.DetailAlbedo);
        Assert.Contains(hdrpDetail.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.NormalY);
        Assert.Contains(hdrpDetail.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.Smoothness);
        Assert.Contains(hdrpDetail.Channels, c => c.SourceChannel == "A" && c.Source == PackedChannelSource.NormalX);

        var gltf = PackedChannelMapResolver.Resolve([2022, 3, 20], MaterialRenderPipelineKind.Custom, "glTF/Pbr", null, null, "_MetallicRoughnessMap");
        Assert.NotNull(gltf);
        Assert.Equal(PackedChannelMapKind.GltfMetallicRoughness, gltf!.Kind);
        Assert.Contains(gltf.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.Roughness);
        Assert.Contains(gltf.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.Metallic);

        var orm = PackedChannelMapResolver.Resolve([2022, 3, 20], MaterialRenderPipelineKind.Custom, "Custom/Orm", null, null, "_ORMMap");
        Assert.NotNull(orm);
        Assert.Equal(PackedChannelMapKind.OrmMap, orm!.Kind);
        Assert.Contains(orm.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.AmbientOcclusion);
        Assert.Contains(orm.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.Roughness);
        Assert.Contains(orm.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.Metallic);

        var rma = PackedChannelMapResolver.Resolve([2022, 3, 20], MaterialRenderPipelineKind.Custom, "Custom/Rma", null, null, "_RMAMap");
        Assert.NotNull(rma);
        Assert.Equal(PackedChannelMapKind.RmaMap, rma!.Kind);
        Assert.Contains(rma.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.Roughness);
        Assert.Contains(rma.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.Metallic);
        Assert.Contains(rma.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.AmbientOcclusion);

        var mrao = PackedChannelMapResolver.Resolve([2022, 3, 20], MaterialRenderPipelineKind.Custom, "Custom/Mrao", null, null, "_MRAOMap");
        Assert.NotNull(mrao);
        Assert.Equal(PackedChannelMapKind.MraoMap, mrao!.Kind);
        Assert.Contains(mrao.Channels, c => c.SourceChannel == "R" && c.Source == PackedChannelSource.Metallic);
        Assert.Contains(mrao.Channels, c => c.SourceChannel == "G" && c.Source == PackedChannelSource.Roughness);
        Assert.Contains(mrao.Channels, c => c.SourceChannel == "B" && c.Source == PackedChannelSource.AmbientOcclusion);
    }

    [Fact]
    public void TextureSamplerAndUvConfig_PreservedAcrossReconstructorSurfaceRenderItemFallbackDrawPlannerAndGltf()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "samplers.assets", [2022, 3, 20, 1]);

        var baseTex = CreateSyntheticTexture2D(sf, 201, "BasePointClamp", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 1,
            new GLTextureSettings { m_WrapMode = 0, m_WrapV = 1, m_WrapW = 2, m_FilterMode = 0, m_Aniso = 8, m_MipBias = -0.75f });
        var normalTex = CreateSyntheticTexture2D(sf, 202, "NormalBilinearMirror", TextureFormat.DXT5, 32, 32, 6, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 2, m_WrapV = 3, m_WrapW = 1, m_FilterMode = 1, m_Aniso = 2, m_MipBias = 0.25f });
        var maskTex = CreateSyntheticTexture2D(sf, 203, "MaskTrilinear", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 1, m_WrapV = 1, m_WrapW = 1, m_FilterMode = 2, m_Aniso = 16, m_MipBias = -0.5f });
        var emissionTex = CreateSyntheticTexture2D(sf, 204, "EmissionClamp", TextureFormat.RGBAHalf, 16, 16, 5, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 1, m_WrapV = 0, m_WrapW = 0, m_FilterMode = 2, m_Aniso = 4, m_MipBias = 0f });
        var detailTex = CreateSyntheticTexture2D(sf, 205, "DetailRepeat", TextureFormat.RGBA32, 16, 16, 5, colorSpace: 1,
            new GLTextureSettings { m_WrapMode = 0, m_WrapV = 0, m_WrapW = 0, m_FilterMode = 2, m_Aniso = 8, m_MipBias = 0.5f });
        var heightTex = CreateSyntheticTexture2D(sf, 206, "HeightClamp", TextureFormat.R8, 16, 16, 5, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 1, m_WrapV = 1, m_WrapW = 1, m_FilterMode = 1, m_Aniso = 1, m_MipBias = 0f });

        // Pre-2017 textures mirror m_WrapMode across WrapV and WrapW.
        var pre2017Tex = CreateSyntheticTexture2D(sf, 207, "Pre2017Clamp", TextureFormat.RGBA32, 16, 16, 1, colorSpace: 1,
            new GLTextureSettings { m_WrapMode = 1, m_WrapV = 0, m_WrapW = 2, m_FilterMode = 1, m_Aniso = 2, m_MipBias = 0f },
            version: [5, 6, 7, 1]);
        var pre2017Sampler = MaterialSamplerSettings.FromTexture(pre2017Tex);
        Assert.Equal(1, pre2017Sampler.WrapU);
        Assert.Equal(1, pre2017Sampler.WrapV);
        Assert.Equal(1, pre2017Sampler.WrapW);

        // Texture2DArray preserves independent WrapU/WrapV/WrapW.
        var texArray = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
        texArray.assetsFile = sf;
        texArray.version = [2022, 3, 20, 1];
        texArray.m_Name = "ArrayWrapTest";
        texArray.m_TextureSettings = new GLTextureSettings { m_WrapMode = 0, m_WrapV = 2, m_WrapW = 3, m_FilterMode = 2, m_Aniso = 4, m_MipBias = 0.125f };
        var arraySampler = MaterialSamplerSettings.FromTexture(texArray);
        Assert.Equal(0, arraySampler.WrapU);
        Assert.Equal(2, arraySampler.WrapV);
        Assert.Equal(3, arraySampler.WrapW);
        Assert.Equal(0.125f, arraySampler.MipBias, 4);

        var mat = CreateSyntheticMaterial(
            sf,
            pathId: 300,
            name: "SamplerRichMat",
            shaderName: "HDRP/Lit",
            colors: [new("_BaseColor", new Color(1f, 1f, 1f, 1f))],
            floats:
            [
                new("_UVBase", 1f),
                new("_UVDetail", 1f),
                new("_UVSec", 1f),
                new("_NormalScale", 1.2f),
                new("_Parallax", 0.03f)
            ],
            texEnvs:
            [
                new("_BaseColorMap", MakeTexEnv(sf, baseTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_NormalMap", MakeTexEnv(sf, normalTex.m_PathID, 4f, 5f, 0.3f, 0.4f)),
                new("_MaskMap", MakeTexEnv(sf, maskTex.m_PathID, 6f, 7f, 0.5f, 0.6f)),
                new("_EmissiveColorMap", MakeTexEnv(sf, emissionTex.m_PathID, 1.5f, 2.5f, 0.05f, 0.15f)),
                new("_DetailAlbedoMap", MakeTexEnv(sf, detailTex.m_PathID, 8f, 9f, 0.25f, 0.35f)),
                new("_HeightMap", MakeTexEnv(sf, heightTex.m_PathID, 3f, 4f, 0.11f, 0.22f))
            ],
            validKeywords: ["_NORMALMAP", "_MASKMAP", "_EMISSIVE_COLOR_MAP", "_DETAIL_MAP"]);

        var rec = UnifiedMaterialReconstructor.Reconstruct(mat, resolvedShaderName: "HDRP/Lit");
        Assert.Equal(1, rec.GetTextureBinding("BaseColor")!.UvChannel);
        Assert.Equal(1, rec.GetTextureBinding("DetailAlbedo")!.UvChannel);
        Assert.Equal(new MaterialSamplerSettings(0, 1, 2, 0, 8, -0.75f, true), rec.GetTextureBinding("BaseColor")!.Sampler);
        Assert.Equal(new MaterialSamplerSettings(2, 3, 1, 1, 2, 0.25f, true), rec.GetTextureBinding("Normal")!.Sampler);
        Assert.Equal(new MaterialSamplerSettings(1, 1, 1, 2, 16, -0.5f, true), rec.GetTextureBinding("MaskMap")!.Sampler);

        var surface = SceneMaterialResolver.BuildResolvedSurfaceFromReconstructed(
            rootMat: mat,
            reconstructed: rec,
            baseTexAssetId: "sf#201",
            directBaseTex: baseTex,
            normalTexAssetId: "sf#202",
            directNormalTex: normalTex,
            maskTexAssetId: "sf#203",
            directMaskTex: maskTex,
            maskPackingKind: 2,
            emissionTexAssetId: "sf#204",
            directEmissionTex: emissionTex,
            detailAlbedoTexAssetId: "sf#205",
            directDetailAlbedoTex: detailTex,
            heightTexAssetId: "sf#206",
            directHeightTex: heightTex);

        Assert.Equal(1, surface.BaseUvChannel);
        Assert.Equal(1, surface.DetailUvChannel);
        AssertVec4Near(new NumericsVector4(2f, 3f, 0.1f, 0.2f), surface.UvScaleOffset, FloatTol);
        AssertVec4Near(new NumericsVector4(4f, 5f, 0.3f, 0.4f), surface.NormalUvScaleOffset, FloatTol);
        AssertVec4Near(new NumericsVector4(6f, 7f, 0.5f, 0.6f), surface.MaskUvScaleOffset, FloatTol);
        AssertVec4Near(new NumericsVector4(1.5f, 2.5f, 0.05f, 0.15f), surface.EmissionUvScaleOffset, FloatTol);
        AssertVec4Near(new NumericsVector4(8f, 9f, 0.25f, 0.35f), surface.DetailUvScaleOffset, FloatTol);
        AssertVec4Near(new NumericsVector4(3f, 4f, 0.11f, 0.22f), surface.HeightUvScaleOffset, FloatTol);
        Assert.Equal(rec.GetTextureBinding("BaseColor")!.Sampler, surface.BaseSampler);
        Assert.Equal(rec.GetTextureBinding("Normal")!.Sampler, surface.NormalSampler);
        Assert.Equal(rec.GetTextureBinding("MaskMap")!.Sampler, surface.MaskSampler);
        Assert.Equal(rec.GetTextureBinding("Emission")!.Sampler, surface.EmissionSampler);
        Assert.Equal(rec.GetTextureBinding("DetailAlbedo")!.Sampler, surface.DetailAlbedoSampler);
        Assert.Equal(rec.GetTextureBinding("Height")!.Sampler, surface.HeightSampler);

        var mesh = CreateSimpleQuadMesh(sf, 400, "SamplerQuad");
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
            [new UnifiedMeshPartInput { Mesh = mesh, Name = "Part0", SubMeshSurfaces = [surface] }],
            "SamplerMesh");
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(surface.BaseSampler, item.BaseSampler);
        Assert.Equal(surface.NormalSampler, item.NormalSampler);
        Assert.Equal(surface.MaskSampler, item.MaskSampler);
        Assert.Equal(surface.NormalUvScaleOffset, item.NormalUvScaleOffset);
        Assert.Equal(surface.MaskUvScaleOffset, item.MaskUvScaleOffset);
        Assert.Equal(surface.EmissionUvScaleOffset, item.EmissionUvScaleOffset);
        Assert.Equal(surface.DetailUvScaleOffset, item.DetailUvScaleOffset);
        Assert.Equal(surface.HeightUvScaleOffset, item.HeightUvScaleOffset);
        Assert.Equal(1, item.BaseUvChannel);
        Assert.Equal(1, item.DetailUvChannel);

        var fallback = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, null, null, null);
        Assert.Equal(surface.BaseSampler, fallback.BaseSampler);
        Assert.Equal(surface.NormalSampler, fallback.NormalSampler);
        Assert.Equal(surface.MaskSampler, fallback.MaskSampler);
        Assert.Equal(0, fallback.WrapU);
        Assert.Equal(1, fallback.WrapV);
        AssertVec4Near(surface.NormalUvScaleOffset, fallback.NormalUvScaleOffset, FloatTol);
        AssertVec4Near(surface.HeightUvScaleOffset, fallback.HeightUvScaleOffset, FloatTol);
        Assert.Equal(1, fallback.BaseUvChannel);
        Assert.Equal(1, fallback.DetailUvChannel);

        // SceneDrawPlanner keeps distinct samplers in separate batch buckets with exact MipBiasBits.
        var altItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = item.MeshIndex,
            TextureIndex = item.TextureIndex,
            NormalTextureIndex = item.NormalTextureIndex,
            MaskTextureIndex = item.MaskTextureIndex,
            EmissionTextureIndex = item.EmissionTextureIndex,
            DetailAlbedoTextureIndex = item.DetailAlbedoTextureIndex,
            DetailNormalTextureIndex = item.DetailNormalTextureIndex,
            HeightTextureIndex = item.HeightTextureIndex,
            MaskPackingKind = item.MaskPackingKind,
            BaseSampler = item.BaseSampler! with { MipBias = 0.75f },
            NormalSampler = item.NormalSampler,
            MaskSampler = item.MaskSampler,
            EmissionSampler = item.EmissionSampler,
            DetailAlbedoSampler = item.DetailAlbedoSampler,
            DetailNormalSampler = item.DetailNormalSampler,
            HeightSampler = item.HeightSampler,
            NormalMapDescriptor = item.NormalMapDescriptor,
            DetailNormalMapDescriptor = item.DetailNormalMapDescriptor,
            MaskPackedLayout = item.MaskPackedLayout,
            UvScaleOffset = item.UvScaleOffset,
            NormalUvScaleOffset = item.NormalUvScaleOffset,
            MaskUvScaleOffset = item.MaskUvScaleOffset,
            EmissionUvScaleOffset = item.EmissionUvScaleOffset,
            DetailUvScaleOffset = item.DetailUvScaleOffset,
            HeightUvScaleOffset = item.HeightUvScaleOffset,
            BaseUvChannel = item.BaseUvChannel,
            DetailUvChannel = item.DetailUvChannel,
            OcclusionStrength = item.OcclusionStrength,
            NormalScale = item.NormalScale,
            Metallic = item.Metallic,
            Roughness = item.Roughness,
            AlphaMode = item.AlphaMode,
            AlphaCutoff = item.AlphaCutoff,
            IsDoubleSided = item.IsDoubleSided,
            ShadingMode = item.ShadingMode,
            Tint = item.Tint,
            WorldMatrix = item.WorldMatrix,
            IsActive = item.IsActive
        };
        var planner = new SceneDrawPlanner();
        var dummyMesh = new SceneUniqueGpuMesh { IndexCount = 6, VertexCount = 4 };
        var gpuTextures = new int[snapshot.UniqueTextures.Count];
        var gpuAlpha = new bool[snapshot.UniqueTextures.Count];
        for (int i = 0; i < gpuTextures.Length; i++) gpuTextures[i] = i + 1;

        var visible = new List<Scene3DRenderItem> { item, altItem };
        planner.Build(
            visible, [dummyMesh], null, gpuTextures, gpuAlpha,
            enableSceneTextures: true, usePbrShader: true, isUnifiedSingle: false,
            liveOverride: null, transformOverrides: [], sessionSlots: [], singleAssetTints: null,
            liveOverrideBaseTexId: 0, liveOverrideNormalTexId: 0, liveOverrideMaskTexId: 0, liveOverrideEmissionTexId: 0,
            liveOverrideBaseHasAlpha: false, uniqueTextures: snapshot.UniqueTextures);
        planner.Pack(visible.Count, snapshot, NumericsVector3.Zero, null, [], [], null);

        Assert.Equal(2, planner.Cullable.Count);
        var biasBits = planner.Cullable.Select(s => s.Key.Extended.BaseSampler.MipBiasBits).OrderBy(b => b).ToArray();
        Assert.Contains(BitConverter.SingleToInt32Bits(-0.75f), biasBits);
        Assert.Contains(BitConverter.SingleToInt32Bits(0.75f), biasBits);
        Assert.All(planner.Cullable, s =>
        {
            Assert.Equal(0, s.Key.Extended.BaseSampler.FilterMode);
            Assert.Equal(1, s.Key.Extended.BaseSampler.WrapV);
            AssertVec4Near(surface.NormalUvScaleOffset, s.Key.Extended.NormalUvScaleOffset, FloatTol);
        });

        // Verify glTF export emits deduplicated samplers and texCoord > 0 without duplicating image bytes.
        var tempDir = Path.Combine(Path.GetTempPath(), $"assetstudio-gltf-smp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] pngBytes = CreateTinyPngBytes(255, 128, 64, 255);
            var rootFrame = new ImportedFrame { Name = "Root", LocalScale = new AssetStudio.Vector3(1f, 1f, 1f) };
            var meshFrame = new ImportedFrame { Name = "Quad", Parent = rootFrame, LocalScale = new AssetStudio.Vector3(1f, 1f, 1f) };
            rootFrame.AddChild(meshFrame);

            var model = new TestImported(rootFrame);
            model.TextureList.Add(new ImportedTexture(pngBytes, "SharedTex"));
            model.MaterialList.Add(new ImportedMaterial
            {
                Name = "MatPointClamp",
                Diffuse = new Color(1f, 1f, 1f, 1f),
                Textures =
                [
                    new ImportedMaterialTexture
                    {
                        Name = "SharedTex",
                        Dest = 0,
                        Scale = new UnityVector2(2f, 3f),
                        Offset = new UnityVector2(0.1f, 0.2f),
                        UvChannel = 1,
                        WrapU = 0,
                        WrapV = 1,
                        FilterMode = 0,
                        AnisoLevel = 4,
                        MipBias = -0.5f
                    }
                ]
            });
            model.MaterialList.Add(new ImportedMaterial
            {
                Name = "MatTrilinearMirror",
                Diffuse = new Color(1f, 1f, 1f, 1f),
                Textures =
                [
                    new ImportedMaterialTexture
                    {
                        Name = "SharedTex",
                        Dest = 0,
                        Scale = new UnityVector2(1f, 1f),
                        Offset = UnityVector2.Zero,
                        UvChannel = 0,
                        WrapU = 2,
                        WrapV = 2,
                        FilterMode = 2
                    }
                ]
            });
            model.MeshList.Add(CreateImportedQuadMesh(meshFrame, "MatPointClamp"));
            model.MeshList.Add(CreateImportedQuadMesh(meshFrame, "MatTrilinearMirror"));

            string gltfPath = Path.Combine(tempDir, "samplers.gltf");
            using (var exporter = new GltfExporter(binary: false))
            {
                exporter.Export(model, gltfPath);
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(gltfPath));
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("images").GetArrayLength());
            Assert.Equal(2, root.GetProperty("textures").GetArrayLength());
            var samplers = root.GetProperty("samplers");
            Assert.Equal(2, samplers.GetArrayLength());

            bool foundPointClamp = false;
            bool foundTrilinearMirror = false;
            foreach (var smp in samplers.EnumerateArray())
            {
                int mag = smp.GetProperty("magFilter").GetInt32();
                int min = smp.GetProperty("minFilter").GetInt32();
                int wrapS = smp.GetProperty("wrapS").GetInt32();
                int wrapT = smp.GetProperty("wrapT").GetInt32();
                if (mag == 9728 && min == 9984 && wrapS == 10497 && wrapT == 33071) foundPointClamp = true;
                if (mag == 9729 && min == 9987 && wrapS == 33648 && wrapT == 33648) foundTrilinearMirror = true;
            }
            Assert.True(foundPointClamp, "Expected Point + Repeat/Clamp glTF sampler.");
            Assert.True(foundTrilinearMirror, "Expected Trilinear + Mirror glTF sampler.");

            var mat0Tex = root.GetProperty("materials")[0].GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture");
            Assert.Equal(1, mat0Tex.GetProperty("texCoord").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void NormalMapReconstructionAndSimdUnpacking_CoversAllEncodingsScaleFlipGreenAndSimdParity()
    {
        // DXT5nm: A -> X, G -> Y, Z = sqrt(1 - x^2 - y^2)
        byte[] dxt5 = [0, 191, 255, 191];
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(dxt5, TextureFormat.DXT5, isNormalMap: true, forceUnpack: true));
        float dx = dxt5[2] / 255f * 2f - 1f;
        float dy = dxt5[1] / 255f * 2f - 1f;
        float dz = dxt5[0] / 255f * 2f - 1f;
        Assert.InRange(dx, 0.45f, 0.55f);
        Assert.InRange(dy, 0.45f, 0.55f);
        Assert.InRange(dz, 0.65f, 0.76f);
        Assert.Equal(255, dxt5[3]);

        // Legacy BC5 forceUnpack: false leaves buffer untouched; isNormalMap: true unpacks automatically.
        byte[] bc5Legacy = [0, 128, 191, 255];
        byte[] bc5LegacyOrig = (byte[])bc5Legacy.Clone();
        Assert.False(Texture2DConverter.UnpackNormalMapBgra32(bc5Legacy, TextureFormat.BC5, forceUnpack: false));
        Assert.Equal(bc5LegacyOrig, bc5Legacy);

        byte[] bc5Auto = [0, 128, 191, 255];
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(bc5Auto, TextureFormat.BC5, isNormalMap: true, forceUnpack: false));
        Assert.InRange(bc5Auto[0] / 255f * 2f - 1f, 0.80f, 0.92f);

        // BC5 Classify always returns Bc5UnsignedRg even when name/keywords mention snorm or _bc5s.
        var bc5Desc = NormalMapReconstruction.Classify(TextureFormat.BC5, "Rock_snorm_bc5s", "_BumpMap", "Standard", ["BC5S_SNORM"]);
        Assert.Equal(NormalMapEncoding.Bc5UnsignedRg, bc5Desc.Encoding);
        Assert.False(bc5Desc.IsEncodingVerifiedFromPixels);

        // Unverified DXT5nm and ASTC AG descriptors must preserve RGB-packed normal maps (A=255) without swizzling.
        byte[] rgbDxt5 = [220, 128, 190, 255, 215, 132, 185, 255, 225, 124, 195, 255, 218, 130, 188, 255];
        byte[] rgbDxt5Orig = (byte[])rgbDxt5.Clone();
        var unverifiedDxt5 = new NormalMapDescriptor(
            NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.OpenGLPositiveY,
            1f, true, TextureFormat.DXT5, "unverified dxt5", IsEncodingVerifiedFromPixels: false);
        Assert.False(Texture2DConverter.UnpackNormalMapBgra32(rgbDxt5, unverifiedDxt5, forceUnpack: true));
        Assert.Equal(rgbDxt5Orig, rgbDxt5);

        byte[] rgbAstc = (byte[])rgbDxt5Orig.Clone();
        var unverifiedAstc = new NormalMapDescriptor(
            NormalMapEncoding.AstcAg, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.OpenGLPositiveY,
            1f, true, TextureFormat.ASTC_RGBA_4x4, "unverified astc", IsEncodingVerifiedFromPixels: false);
        Assert.False(Texture2DConverter.UnpackNormalMapBgra32(rgbAstc, unverifiedAstc, forceUnpack: true));
        Assert.Equal(rgbDxt5Orig, rgbAstc);

        // ScenePbrMaterials strips Dxt5nm to TangentRgb while preserving DirectXNegativeY orientation for GPU shaders.
        var dxt5DxPrimary = new NormalMapDescriptor(
            NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.DirectXNegativeY,
            1.4f, true, TextureFormat.DXT5, "dxt5 dx primary", IsEncodingVerifiedFromPixels: true);
        var dxt5DxDetail = new NormalMapDescriptor(
            NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.DirectXNegativeY,
            0.8f, true, TextureFormat.DXT5, "dxt5 dx detail", IsEncodingVerifiedFromPixels: true);
        var stripItem = new Scene3DRenderItem
        {
            NormalMapDescriptor = dxt5DxPrimary,
            DetailNormalMapDescriptor = dxt5DxDetail
        };
        var strippedFallback = ScenePbrMaterials.BuildFallbackPbrMaterialData(stripItem, null, null, null);
        Assert.Equal(NormalMapEncoding.TangentRgb, strippedFallback.NormalMapDescriptor!.Encoding);
        Assert.False(strippedFallback.NormalMapDescriptor.ReconstructZ);
        Assert.Equal(NormalMapVerticalOrientation.DirectXNegativeY, strippedFallback.NormalMapDescriptor.VerticalOrientation);
        Assert.Equal(NormalMapEncoding.TangentRgb, strippedFallback.DetailNormalMapDescriptor!.Encoding);
        Assert.False(strippedFallback.DetailNormalMapDescriptor.ReconstructZ);
        Assert.Equal(NormalMapVerticalOrientation.DirectXNegativeY, strippedFallback.DetailNormalMapDescriptor.VerticalOrientation);

        // Signed BC5 uses two's complement sbyte channels when explicitly requested.
        byte[] bc5Signed = [0, unchecked((byte)(sbyte)(-64)), unchecked((byte)(sbyte)64), 255];
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(
            bc5Signed, TextureFormat.BC5, isNormalMap: true, forceUnpack: true, explicitEncoding: NormalMapEncoding.Bc5SignedRg));
        Assert.InRange(bc5Signed[2] / 255f * 2f - 1f, 0.46f, 0.54f);
        Assert.InRange(bc5Signed[1] / 255f * 2f - 1f, -0.54f, -0.46f);
        Assert.InRange(bc5Signed[0] / 255f * 2f - 1f, 0.65f, 0.76f);

        // EAC_RG and EAC_RG_SIGNED reconstruct Z without double-biasing signed decoded bytes.
        byte[] eacRg = [0, 128, 191, 255];
        byte[] eacRgSigned = [0, 128, 191, 255];
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(eacRg, TextureFormat.EAC_RG, isNormalMap: true, forceUnpack: true));
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(eacRgSigned, TextureFormat.EAC_RG_SIGNED, isNormalMap: true, forceUnpack: true));
        Assert.Equal(eacRg, eacRgSigned);

        // ASTC AG-packed heuristic detection & negative controls.
        byte[] astcMaxRed = new byte[64 * 4];
        byte[] astcGray = new byte[64 * 4];
        byte[] astcWhite = new byte[64 * 4];
        for (int p = 0; p < 64; p++)
        {
            byte gx = (byte)(90 + (p % 75));
            byte ax = (byte)(90 + ((p * 3) % 75));
            astcMaxRed[p * 4 + 0] = 255; astcMaxRed[p * 4 + 1] = gx; astcMaxRed[p * 4 + 2] = 255; astcMaxRed[p * 4 + 3] = ax;
            astcGray[p * 4 + 0] = gx; astcGray[p * 4 + 1] = gx; astcGray[p * 4 + 2] = gx; astcGray[p * 4 + 3] = ax;
            astcWhite[p * 4 + 0] = 255; astcWhite[p * 4 + 1] = 255; astcWhite[p * 4 + 2] = 255; astcWhite[p * 4 + 3] = 255;
        }
        Assert.True(NormalMapReconstruction.IsLikelyAstcAgNormalMap(astcMaxRed));
        Assert.True(NormalMapReconstruction.IsLikelyAstcAgNormalMap(astcGray));
        Assert.False(NormalMapReconstruction.IsLikelyAstcAgNormalMap(astcWhite));
        var astcDesc = NormalMapReconstruction.Classify(TextureFormat.ASTC_RGBA_4x4, "Cliff_nrm", "_BumpMap", "Standard", null, astcMaxRed, normalScale: 1.5f);
        Assert.Equal(NormalMapEncoding.AstcAg, astcDesc.Encoding);
        Assert.True(astcDesc.ReconstructZ);
        Assert.True(astcDesc.IsEncodingVerifiedFromPixels);

        // Object-space normal descriptor leaves XY unscaled while flipGreen flips Y.
        var objDesc = NormalMapReconstruction.Classify(
            TextureFormat.RGBA32, "Character_OSN", "_ObjectSpaceNormal", "Custom/ObjNormal",
            keywords: ["NORMAL_DX"], normalScale: 3.0f);
        Assert.Equal(NormalMapSpace.ObjectSpace, objDesc.Space);
        Assert.Equal(NormalMapEncoding.ObjectSpaceRgb, objDesc.Encoding);
        Assert.Equal(NormalMapVerticalOrientation.DirectXNegativeY, objDesc.VerticalOrientation);
        Assert.False(objDesc.ReconstructZ);
        byte[] objPx = [220, 191, 160, 255];
        Assert.True(Texture2DConverter.UnpackNormalMapBgra32(objPx, objDesc, forceUnpack: true));
        Assert.InRange(objPx[1] / 255f * 2f - 1f, -0.60f, -0.35f);
        Assert.True(MathF.Abs((objPx[2] / 255f * 2f - 1f)) < 0.40f);

        // NormalScale amplifies XY before normalization; DirectX flipGreen inverts Y.
        byte[] unscaled = [0, 165, 255, 165];
        byte[] scaled = [0, 165, 255, 165];
        byte[] flipped = [0, 165, 255, 165];
        Texture2DConverter.UnpackNormalMapBgra32(unscaled, TextureFormat.DXT5, isNormalMap: true, forceUnpack: true, normalScale: 1.0f, flipGreen: false);
        Texture2DConverter.UnpackNormalMapBgra32(scaled, TextureFormat.DXT5, isNormalMap: true, forceUnpack: true, normalScale: 2.5f, flipGreen: false);
        Texture2DConverter.UnpackNormalMapBgra32(flipped, TextureFormat.DXT5, isNormalMap: true, forceUnpack: true, normalScale: 1.0f, flipGreen: true);
        Assert.True(scaled[1] > unscaled[1] && scaled[0] < unscaled[0]);
        Assert.True(flipped[1] < 128 && unscaled[1] > 128);

        // SIMD vs scalar exact equivalence across AVX2, SSE, and scalar tail (1027 pixels).
        const int pixelCount = 1027;
        byte[] source = new byte[pixelCount * 4];
        for (int p = 0; p < pixelCount; p++)
        {
            source[p * 4 + 0] = (byte)(60 + (p * 17) % 140);
            source[p * 4 + 1] = (byte)(64 + (p * 29) % 128);
            source[p * 4 + 2] = (byte)(64 + (p * 37) % 128);
            source[p * 4 + 3] = (byte)(64 + (p * 43) % 128);
        }

        NormalMapEncoding[] simdEncodings = [NormalMapEncoding.Dxt5nm, NormalMapEncoding.Bc5UnsignedRg, NormalMapEncoding.EacRg, NormalMapEncoding.AstcAg];
        foreach (var encoding in simdEncodings)
        {
            foreach (var (scale, flip) in new[] { (1.0f, false), (1.75f, true) })
            {
                byte[] simdBuf = (byte[])source.Clone();
                byte[] scalarBuf = (byte[])source.Clone();
                bool simdOk = Texture2DConverter.UnpackNormalMapBgra32(simdBuf, TextureFormat.RGBA32, isNormalMap: true, forceUnpack: true, normalScale: scale, flipGreen: flip, explicitEncoding: encoding, forceScalar: false);
                bool scalarOk = Texture2DConverter.UnpackNormalMapBgra32(scalarBuf, TextureFormat.RGBA32, isNormalMap: true, forceUnpack: true, normalScale: scale, flipGreen: flip, explicitEncoding: encoding, forceScalar: true);
                Assert.Equal(scalarOk, simdOk);
                Assert.Equal(scalarBuf, simdBuf);
            }
        }
    }

    [Fact]
    public void MaterialVariantsAndInstanceOverrides_SupportDeepChainsCyclesKeywordsAndIsolation()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "variants.assets", [2022, 3, 20, 1]);
        var sharedTex = CreateSyntheticTexture2D(sf, 500, "ParentBaseTex", TextureFormat.RGBA32, 32, 32, 1, colorSpace: 1);

        // Build a 12-level variant chain to verify no depth cap exists.
        Material? prev = null;
        for (int level = 11; level >= 0; level--)
        {
            var node = CreateSyntheticMaterial(
                sf,
                pathId: 600 + level,
                name: $"Variant_L{level}",
                shaderName: level == 11 ? "Standard" : string.Empty,
                colors: level == 11 ? [new("_Color", new Color(0.2f, 0.4f, 0.6f, 1.0f))] : [],
                floats: level switch
                {
                    11 => [new("_Metallic", 0.9f), new("_Glossiness", 0.25f)],
                    5 => [new("_Glossiness", 0.82f)],
                    _ => []
                },
                texEnvs: level switch
                {
                    11 => [new("_MainTex", MakeTexEnv(sf, sharedTex.m_PathID, 1f, 1f, 0f, 0f))],
                    0 => [new("_MainTex", MakeTexEnv(sf, 0L, 3.5f, 4.5f, 0.2f, 0.3f))],
                    _ => []
                },
                validKeywords: level == 11 ? ["_EMISSION", "_NORMALMAP", "_DETAIL_MULX2"] : [],
                invalidKeywords: level == 0 ? ["_DETAIL_MULX2"] : [],
                parent: prev);
            if (level == 0)
            {
                node.m_ModifiedSerializedProperties = ["_MainTex", "_Glossiness"];
                node.m_LockedProperties = ["_Metallic"];
                node.m_BuildTextureStacks = [new BuildTextureStackReference("GroupA", "ItemB")];
            }
            prev = node;
        }

        var leaf = prev!;
        var rec = UnifiedMaterialReconstructor.Reconstruct(leaf, resolvedShaderName: "Standard");
        Assert.Equal(11, rec.VariantChainLength);
        AssertVec4Near(new NumericsVector4(0.2f, 0.4f, 0.6f, 1.0f), rec.BaseColor, FloatTol);
        Assert.Equal(0.9f, rec.Metallic, 4);
        Assert.Equal(0.82f, rec.Smoothness, 4);
        Assert.Contains("_EMISSION", rec.ValidKeywords);
        Assert.Contains("_NORMALMAP", rec.ValidKeywords);
        Assert.DoesNotContain("_DETAIL_MULX2", rec.ValidKeywords);
        Assert.Contains("_DETAIL_MULX2", rec.InvalidKeywords);
        Assert.Contains("_MainTex", rec.ModifiedSerializedProperties);
        Assert.Contains("_Metallic", rec.LockedProperties);
        Assert.Single(rec.BuildTextureStacks);

        var baseBinding = rec.GetTextureBinding("BaseColor");
        Assert.NotNull(baseBinding);
        Assert.Equal("ParentBaseTex", baseBinding!.TextureName);
        AssertVec2Near(new NumericsVector2(3.5f, 4.5f), baseBinding.Scale, FloatTol);
        AssertVec2Near(new NumericsVector2(0.2f, 0.3f), baseBinding.Offset, FloatTol);

        // SIMD normalization handles huge normalScale without producing NaN bytes.
        byte[] overflowBuf = new byte[16 * 4];
        for (int p = 0; p < 16; p++)
        {
            overflowBuf[p * 4 + 0] = 0;
            overflowBuf[p * 4 + 1] = 200;
            overflowBuf[p * 4 + 2] = 255;
            overflowBuf[p * 4 + 3] = 200;
        }
        Texture2DConverter.UnpackNormalMapBgra32(overflowBuf, TextureFormat.DXT5, isNormalMap: true, forceUnpack: true, normalScale: 1e25f, flipGreen: false);
        Assert.Equal((byte)128, overflowBuf[2]);
        Assert.Equal((byte)128, overflowBuf[1]);
        Assert.Equal((byte)255, overflowBuf[0]);

        // Cycle protection: A -> B -> A must terminate cleanly.
        var cycleA = CreateSyntheticMaterial(sf, 701, "CycleA", "Standard", [new("_Color", new Color(0.5f, 0.5f, 0.5f, 1f))], [], [], []);
        var cycleB = CreateSyntheticMaterial(sf, 702, "CycleB", string.Empty, [], [new("_Metallic", 0.4f)], [], [], parent: cycleA);
        cycleA.m_Parent = new PPtr<Material>(0, cycleB.m_PathID, sf);
        var cycleRec = UnifiedMaterialReconstructor.Reconstruct(cycleA, resolvedShaderName: "Standard");
        Assert.Equal(1, cycleRec.VariantChainLength);
        Assert.Equal(0.4f, cycleRec.Metallic, 4);

        // 3-level cross-file variant chain passes each hop's owning Material to ownerAwareParentResolver.
        var midSf = CreateSyntheticSerializedFile(manager, "mid.assets", [2022, 3, 20, 1]);
        var rootSf = CreateSyntheticSerializedFile(manager, "root.assets", [2022, 3, 20, 1]);
        var childSf = CreateSyntheticSerializedFile(manager, "child.assets", [2022, 3, 20, 1]);
        var crossRoot = CreateSyntheticMaterial(
            rootSf, pathId: 10, "CrossRoot", "Standard",
            [new("_Color", new Color(0.15f, 0.35f, 0.75f, 1.0f))],
            [new("_Metallic", 0.88f), new("_Glossiness", 0.31f)], [], []);
        var crossMid = CreateSyntheticMaterial(
            midSf, pathId: 10, "CrossMid", string.Empty, [], [new("_Glossiness", 0.64f)], [], []);
        crossMid.m_Parent = new PPtr<Material>(fileID: 1, pathID: 10, midSf);
        var crossChild = CreateSyntheticMaterial(
            childSf, pathId: 10, "CrossChild", string.Empty, [], [], [], []);
        crossChild.m_Parent = new PPtr<Material>(fileID: 1, pathID: 10, childSf);

        var observedOwners = new List<string>();
        var crossRec = UnifiedMaterialReconstructor.Reconstruct(
            crossChild,
            ownerAwareParentResolver: (owner, pptr) =>
            {
                observedOwners.Add(owner.assetsFile!.fileName);
                if (owner.assetsFile.fileName == "child.assets" && pptr.m_FileID == 1 && pptr.m_PathID == 10) return crossMid;
                if (owner.assetsFile.fileName == "mid.assets" && pptr.m_FileID == 1 && pptr.m_PathID == 10) return crossRoot;
                return null;
            },
            resolvedShaderName: "Standard");
        Assert.Equal(["child.assets", "mid.assets"], observedOwners);
        Assert.Equal(2, crossRec.VariantChainLength);
        AssertVec4Near(new NumericsVector4(0.15f, 0.35f, 0.75f, 1.0f), crossRec.BaseColor, FloatTol);
        Assert.Equal(0.88f, crossRec.Metallic, 4);
        Assert.Equal(0.64f, crossRec.Smoothness, 4);

        // Per-instance overrides across two renderers sharing one base Material.
        var sharedMat = CreateSyntheticMaterial(
            sf, 800, "SharedBase", "Standard",
            [new("_Color", new Color(0.8f, 0.8f, 0.8f, 1.0f))],
            [new("_Metallic", 0.2f), new("_Glossiness", 0.5f)],
            [new("_MainTex", MakeTexEnv(sf, sharedTex.m_PathID, 1f, 1f, 0f, 0f))],
            []);
        var mesh = CreateSimpleQuadMesh(sf, 801, "InstancedQuad");

        var meshRenderer = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        meshRenderer.assetsFile = sf;
        meshRenderer.m_PathID = 802;
        meshRenderer.m_LightmapIndex = 2;
        meshRenderer.m_LightmapTilingOffset = new AssetStudio.Vector4(0.5f, 0.5f, 0.1f, 0.2f);
        meshRenderer.m_RenderingLayerMask = 4u;
        meshRenderer.m_AdditionalVertexStreams = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        meshRenderer.m_Materials = [new PPtr<Material>(0, sharedMat.m_PathID, sf)];

        var spriteRenderer = (SpriteRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderer));
        spriteRenderer.assetsFile = sf;
        spriteRenderer.m_PathID = 803;
        spriteRenderer.m_LightmapIndex = 0xFFFF;
        spriteRenderer.m_RenderingLayerMask = 1u;
        spriteRenderer.m_Color = new Color(0.5f, 0.25f, 1.0f, 0.75f);
        spriteRenderer.m_Materials = [new PPtr<Material>(0, sharedMat.m_PathID, sf)];

        var host = new StubSceneSurfaceHost(manager);
        var eagerResolver = new EagerSceneSurfaceResolver(host, null, null);
        var surfA = eagerResolver.ResolveForRendererSlot(meshRenderer, mesh, 0)!;
        var surfB = eagerResolver.ResolveForRendererSlot(spriteRenderer, mesh, 0)!;

        Assert.NotNull(surfA.InstanceOverrides);
        Assert.Equal(2, surfA.InstanceOverrides!.LightmapIndex);
        Assert.True(surfA.InstanceOverrides.HasAdditionalVertexStreams);
        Assert.Equal(4u, surfA.InstanceOverrides.RenderingLayerMask);
        AssertVec4Near(new NumericsVector4(0.8f, 0.8f, 0.8f, 1.0f), surfA.BaseColor, FloatTol);

        Assert.NotNull(surfB.InstanceOverrides);
        Assert.True(surfB.IsDoubleSided);
        AssertVec4Near(new NumericsVector4(0.4f, 0.2f, 0.8f, 0.75f), surfB.BaseColor, FloatTol);

        // Base material remains unmutated and custom overrides stay isolated.
        var customOverride = new MaterialInstanceOverrides
        {
            FloatOverrides = new Dictionary<string, float> { ["_Metallic"] = 0.95f },
            ColorOverrides = new Dictionary<string, Color> { ["_Color"] = new Color(0.1f, 0.9f, 0.2f, 1.0f) }
        };
        var overriddenRec = UnifiedMaterialReconstructor.Reconstruct(sharedMat, customOverride, resolvedShaderName: "Standard");
        Assert.Equal(0.95f, overriddenRec.Metallic, 4);
        AssertVec4Near(new NumericsVector4(0.1f, 0.9f, 0.2f, 1.0f), overriddenRec.BaseColor, FloatTol);
        Assert.Equal(0.2f, sharedMat.m_SavedProperties!.m_Floats.First(f => f.Key == "_Metallic").Value, 4);
    }

    [Fact]
    public void FiveWayPreviewConsistency_ProducesIdenticalResolvedSurfaceAcrossAllPreviewPaths()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "five_way.assets", [2022, 3, 20, 1]);

        var baseTex = CreateSyntheticTexture2D(sf, 901, "Base", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 1,
            new GLTextureSettings { m_WrapMode = 0, m_WrapV = 1, m_WrapW = 0, m_FilterMode = 2, m_Aniso = 8, m_MipBias = -0.25f });
        var normalTex = CreateSyntheticTexture2D(sf, 902, "Normal_nrm", TextureFormat.DXT5, 32, 32, 6, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 2, m_WrapV = 2, m_WrapW = 0, m_FilterMode = 1, m_Aniso = 4, m_MipBias = 0f });
        var maskTex = CreateSyntheticTexture2D(sf, 903, "Mask", TextureFormat.RGBA32, 32, 32, 6, colorSpace: 0,
            new GLTextureSettings { m_WrapMode = 1, m_WrapV = 1, m_WrapW = 1, m_FilterMode = 2, m_Aniso = 4, m_MipBias = 0f });
        var emissionTex = CreateSyntheticTexture2D(sf, 904, "Emission", TextureFormat.RGBAHalf, 16, 16, 5, colorSpace: 0);
        var detailAlbedoTex = CreateSyntheticTexture2D(sf, 905, "DetailAlbedo", TextureFormat.RGBA32, 16, 16, 5, colorSpace: 1);
        var detailNormalTex = CreateSyntheticTexture2D(sf, 906, "DetailNormal_nrm", TextureFormat.DXT5, 16, 16, 5, colorSpace: 0);
        var heightTex = CreateSyntheticTexture2D(sf, 907, "Height", TextureFormat.R8, 16, 16, 5, colorSpace: 0);

        var parentMat = CreateSyntheticMaterial(
            sf, 950, "FiveWayParent", "HDRP/Lit",
            colors: [new("_BaseColor", new Color(0.55f, 0.45f, 0.35f, 1.0f))],
            floats: [new("_Metallic", 0.6f), new("_Smoothness", 0.7f)],
            texEnvs: [new("_BaseColorMap", MakeTexEnv(sf, baseTex.m_PathID, 1f, 1f, 0f, 0f))],
            validKeywords: ["_NORMALMAP", "_MASKMAP"]);

        var richMat = CreateSyntheticMaterial(
            sf, 951, "FiveWayChild", string.Empty,
            colors:
            [
                new("_EmissiveColorLDR", new Color(1.5f, 0.75f, 0.25f, 1.0f)),
                new("_SubsurfaceColor", new Color(0.9f, 0.3f, 0.2f, 1.0f))
            ],
            floats:
            [
                new("_UseEmissiveIntensity", 1f),
                new("_EmissiveIntensity", 2.0f),
                new("_OcclusionStrength", 0.85f),
                new("_MetallicRemapMin", 0.1f),
                new("_MetallicRemapMax", 0.9f),
                new("_AORemapMin", 0.2f),
                new("_AORemapMax", 0.95f),
                new("_SmoothnessRemapMin", 0.15f),
                new("_SmoothnessRemapMax", 0.85f),
                new("_AlphaCutoffEnable", 1f),
                new("_AlphaCutoff", 0.4f),
                new("_NormalScale", 1.3f),
                new("_HeightAmplitude", 0.06f),
                new("_Parallax", 0.03f),
                new("_DetailAlbedoScale", 1.2f),
                new("_DetailNormalMapScale", 0.9f),
                new("_CoatMask", 0.5f),
                new("_ClearCoatSmoothness", 0.8f),
                new("_Anisotropy", 0.45f),
                new("_Transmission", 0.35f),
                new("_IOR", 1.52f),
                new("_SubsurfaceMask", 0.65f),
                new("_UVBase", 0f),
                new("_UVDetail", 1f)
            ],
            texEnvs:
            [
                new("_BaseColorMap", MakeTexEnv(sf, 0L, 2f, 3f, 0.1f, 0.2f)),
                new("_NormalMap", MakeTexEnv(sf, normalTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_MaskMap", MakeTexEnv(sf, maskTex.m_PathID, 2f, 3f, 0.1f, 0.2f)),
                new("_EmissiveColorMap", MakeTexEnv(sf, emissionTex.m_PathID, 1f, 1f, 0f, 0f)),
                new("_DetailAlbedoMap", MakeTexEnv(sf, detailAlbedoTex.m_PathID, 5f, 5f, 0.2f, 0.3f)),
                new("_DetailNormalMap", MakeTexEnv(sf, detailNormalTex.m_PathID, 5f, 5f, 0.2f, 0.3f)),
                new("_HeightMap", MakeTexEnv(sf, heightTex.m_PathID, 2f, 3f, 0.1f, 0.2f))
            ],
            validKeywords: ["_EMISSIVE_COLOR_MAP", "_DETAIL_MAP", "_ALPHATEST_ON"],
            parent: parentMat);

        var host = new StubSceneSurfaceHost(manager);
        var resolver = new SceneMaterialResolver(host);
        var mesh = CreateSimpleQuadMesh(sf, 960, "SharedQuad");

        // Material Preview
        var matPreviewBuilder = new MaterialPreviewBuilder(
            manager,
            static m => m.m_Parent != null && m.m_Parent.TryGet(out var p) ? p : m,
            static (m, slot) => m.m_SavedProperties?.m_TexEnvs.FirstOrDefault(t => string.Equals(t.Key, slot, StringComparison.OrdinalIgnoreCase)).Value?.m_Texture is { IsNull: false } ptr
                && ptr.TryGet(out var t) && t is Texture2D t2d ? t2d : null,
            static _ => null);
        var matPreviewData = matPreviewBuilder.Build(richMat);
        var sphereSnap = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(
            matPreviewData.PbrSurface!,
            materialSourceFileName: sf.fileName,
            materialPathId: richMat.m_PathID,
            hasBaseColorTexture: matPreviewData.PreviewTexture != null,
            hasNormalTexture: matPreviewData.NormalTexture != null,
            hasMaskTexture: matPreviewData.MaskOrMetallicRoughnessTexture != null,
            hasEmissionTexture: matPreviewData.EmissionTexture != null,
            hasDetailAlbedoTexture: matPreviewData.DetailAlbedoTexture != null,
            hasDetailNormalTexture: matPreviewData.DetailNormalTexture != null,
            hasHeightTexture: matPreviewData.HeightTexture != null);
        var sphereItem = Assert.Single(sphereSnap.Items);

        // Mesh Preview
        var meshSurface = resolver.ResolveUnifiedPbrSurfaceForMaterial(richMat, null, null, "MeshPart");
        var meshSnap = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
            [new UnifiedMeshPartInput { Mesh = mesh, Name = "SingleMesh", SubMeshSurfaces = [meshSurface] }],
            "MeshPreview");
        var meshItem = Assert.Single(meshSnap.Items);

        // Model Preview (multi-part)
        var modelSnap = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
            [
                new UnifiedMeshPartInput { Mesh = mesh, Name = "PartA", SubMeshSurfaces = [meshSurface] },
                new UnifiedMeshPartInput { Mesh = mesh, Name = "PartB", SubMeshSurfaces = [meshSurface] }
            ],
            "ModelPreview");
        var modelItem = modelSnap.Items[0];

        // Animation Preview (skinned path)
        var animSurface = resolver.ResolveUnifiedPbrSurfaceForMaterial(richMat, null, null, "SkinnedMesh");

        // Scene3D Eager
        var eagerSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(richMat);

        // Scene3D EagerLazy
        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf;
        mr.m_PathID = 970;
        mr.m_LightmapIndex = 0xFFFF;
        mr.m_RenderingLayerMask = 1u;
        mr.m_Materials = [new PPtr<Material>(0, richMat.m_PathID, sf)];
        var eagerLazySurface = new EagerSceneSurfaceResolver(host, null, null).ResolveForRendererSlot(mr, mesh, 0)!;

        // Scene3D Streaming
        var streamingSurface = InvokeResolveSurfaceFromRawMaterialChain(richMat, parentMat, "HDRP/Lit", sf,
            [baseTex, normalTex, maskTex, emissionTex, detailAlbedoTex, detailNormalTex, heightTex]);

        // Verify parity across all five preview paths.
        void AssertMatches(Scene3DResolvedSurface candidate, string label)
        {
            AssertVec4Near(meshSurface.BaseColor, candidate.BaseColor, FloatTol);
            Assert.True(MathF.Abs(meshSurface.Metallic - candidate.Metallic) <= FloatTol, $"{label} Metallic");
            Assert.True(MathF.Abs(meshSurface.Roughness - candidate.Roughness) <= FloatTol, $"{label} Roughness");
            Assert.True(MathF.Abs(meshSurface.OcclusionStrength - candidate.OcclusionStrength) <= FloatTol, $"{label} OcclusionStrength");
            Assert.Equal(meshSurface.AlphaMode, candidate.AlphaMode);
            Assert.True(MathF.Abs(meshSurface.AlphaCutoff - candidate.AlphaCutoff) <= FloatTol, $"{label} AlphaCutoff");
            Assert.True(MathF.Abs(meshSurface.NormalScale - candidate.NormalScale) <= FloatTol, $"{label} NormalScale");
            AssertVec3Near(meshSurface.EmissionColor, candidate.EmissionColor, FloatTol);
            Assert.Equal(meshSurface.MaskPackingKind, candidate.MaskPackingKind);
            Assert.Equal(meshSurface.NormalMapDescriptor?.Encoding, candidate.NormalMapDescriptor?.Encoding);
            Assert.Equal(meshSurface.BaseSampler, candidate.BaseSampler);
            Assert.Equal(meshSurface.NormalSampler, candidate.NormalSampler);
            Assert.Equal(meshSurface.MaskSampler, candidate.MaskSampler);
            AssertVec4Near(meshSurface.DetailUvScaleOffset, candidate.DetailUvScaleOffset, FloatTol);
            Assert.Equal(meshSurface.BaseUvChannel, candidate.BaseUvChannel);
            Assert.Equal(meshSurface.DetailUvChannel, candidate.DetailUvChannel);
            Assert.True(MathF.Abs(meshSurface.ClearCoat - candidate.ClearCoat) <= FloatTol, $"{label} ClearCoat");
            Assert.True(MathF.Abs(meshSurface.Anisotropy - candidate.Anisotropy) <= FloatTol, $"{label} Anisotropy");
            Assert.True(MathF.Abs(meshSurface.Transmission - candidate.Transmission) <= FloatTol, $"{label} Transmission");
            Assert.True(MathF.Abs(meshSurface.Ior - candidate.Ior) <= FloatTol, $"{label} Ior");
            Assert.True(MathF.Abs(meshSurface.SubsurfaceMask - candidate.SubsurfaceMask) <= FloatTol, $"{label} SubsurfaceMask");
            AssertVec3Near(meshSurface.SubsurfaceColor, candidate.SubsurfaceColor, FloatTol);
        }

        AssertMatches(animSurface, "Animation");
        AssertMatches(eagerSurface, "Scene3D.Eager");
        AssertMatches(eagerLazySurface, "Scene3D.EagerLazy");
        AssertMatches(streamingSurface, "Scene3D.Streaming");

        // Verify snapshot items (Material Sphere, Mesh, Model) also match and mark normal maps IsNormalMap = true.
        foreach (var (snap, item, label) in new[]
        {
            (sphereSnap, sphereItem, "MaterialSphere"),
            (meshSnap, meshItem, "Mesh"),
            (modelSnap, modelItem, "Model")
        })
        {
            AssertVec4Near(meshSurface.BaseColor, item.Tint, FloatTol);
            Assert.True(MathF.Abs(meshSurface.Metallic - item.Metallic) <= FloatTol, $"{label} Metallic");
            Assert.True(MathF.Abs(meshSurface.Roughness - item.Roughness) <= FloatTol, $"{label} Roughness");
            Assert.Equal(meshSurface.MaskPackingKind, item.MaskPackingKind);
            Assert.Equal(meshSurface.BaseSampler, item.BaseSampler);
            Assert.Equal(meshSurface.NormalSampler, item.NormalSampler);
            Assert.Equal(meshSurface.MaskSampler, item.MaskSampler);
            Assert.Equal(meshSurface.NormalMapDescriptor?.Encoding, item.NormalMapDescriptor?.Encoding);
            Assert.Equal(meshSurface.DetailUvChannel, item.DetailUvChannel);
            Assert.True(MathF.Abs(meshSurface.ClearCoat - item.ClearCoat) <= FloatTol, $"{label} ClearCoat");
            Assert.True(MathF.Abs(meshSurface.Transmission - item.Transmission) <= FloatTol, $"{label} Transmission");
            Assert.True(MathF.Abs(meshSurface.SubsurfaceMask - item.SubsurfaceMask) <= FloatTol, $"{label} SubsurfaceMask");
            Assert.True(item.NormalTextureIndex >= 0, $"{label} NormalTextureIndex");
            Assert.True(snap.UniqueTextures[item.NormalTextureIndex].IsNormalMap, $"{label} Normal IsNormalMap");
            Assert.True(item.DetailNormalTextureIndex >= 0, $"{label} DetailNormalTextureIndex");
            Assert.True(snap.UniqueTextures[item.DetailNormalTextureIndex].IsNormalMap, $"{label} DetailNormal IsNormalMap");
        }
    }

    [Fact]
    public void ShaderDefaultsUnknownPropertiesAndProvenanceDecisions_ArePreservedExplicitly()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "provenance.assets", [2022, 3, 20, 1]);
        var unknownTex = CreateSyntheticTexture2D(sf, 1001, "MysteryTex", TextureFormat.RGBA32, 8, 8, 1, colorSpace: 0);

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.m_PathID = 1002;
        shader.m_Name = "Custom/WithDefaults";
        shader.m_ParsedForm = new SerializedShader
        {
            m_Name = "Custom/WithDefaults",
            m_PropInfo = new SerializedProperties
            {
                m_Props =
                [
                    MakeShaderProp("_Color", SerializedPropertyType.Color, 0.25f, 0.5f, 0.75f, 1.0f),
                    MakeShaderProp("_Metallic", SerializedPropertyType.Range, 0.63f, 0f, 0f, 0f),
                    MakeShaderProp("_Smoothness", SerializedPropertyType.Range, 0.71f, 0f, 0f, 0f),
                    MakeShaderProp("_BumpScale", SerializedPropertyType.Float, 1.4f, 0f, 0f, 0f),
                    MakeShaderProp("_OcclusionStrength", SerializedPropertyType.Range, 0.55f, 0f, 0f, 0f),
                    MakeShaderProp("_Cutoff", SerializedPropertyType.Range, 0.33f, 0f, 0f, 0f)
                ]
            }
        };
        sf.AddObject(shader);

        var matWithShader = CreateSyntheticMaterial(
            sf, 1003, "DefaultsAndUnknowns", "Custom/WithDefaults",
            colors: [new("_UnknownColor", new Color(0.11f, 0.22f, 0.33f, 0.44f))],
            floats: [new("_UnknownFloat", 12.34f)],
            texEnvs: [new("_UnknownTex", MakeTexEnv(sf, unknownTex.m_PathID, 2f, 2f, 0f, 0f))],
            validKeywords: []);
        matWithShader.m_Shader = new PPtr<Shader>(0, shader.m_PathID, sf);

        var rec = UnifiedMaterialReconstructor.Reconstruct(matWithShader);
        AssertVec4Near(new NumericsVector4(0.25f, 0.5f, 0.75f, 1.0f), rec.BaseColor, FloatTol);
        Assert.Equal(0.63f, rec.Metallic, 4);
        Assert.Equal(0.71f, rec.Smoothness, 4);
        Assert.Equal(1.4f, rec.NormalStrength, 4);
        Assert.Equal(0.55f, rec.AmbientOcclusion, 4);
        Assert.Equal(0.33f, rec.AlphaCutoff, 4);

        Assert.Contains(rec.Decisions, d => d.PropertyKey == "BaseColor" && d.Source == MaterialPropertySource.ShaderDefault);
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "Metallic" && d.Source == MaterialPropertySource.ShaderDefault);
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "Smoothness" && d.Source == MaterialPropertySource.ShaderDefault);

        Assert.Contains(rec.UnknownProperties, p => p.Name == "_UnknownFloat");
        Assert.Contains(rec.UnknownProperties, p => p.Name == "_UnknownColor");
        Assert.Contains(rec.UnknownProperties, p => p.Name == "_UnknownTex");
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "_UnknownFloat" && d.Source == MaterialPropertySource.UnknownPreserved);
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "_UnknownColor" && d.Source == MaterialPropertySource.UnknownPreserved);
        Assert.Contains(rec.Decisions, d => d.PropertyKey == "_UnknownTex" && d.Source == MaterialPropertySource.UnknownPreserved);

        // Without a shader, fallback defaults carry FallbackDefault source and non-empty reason.
        var bareMat = CreateSyntheticMaterial(sf, 1004, "BareNoShader", string.Empty, [], [], [], []);
        var bareRec = UnifiedMaterialReconstructor.Reconstruct(bareMat);
        var fallbackDecisions = bareRec.Decisions.Where(d => d.Source == MaterialPropertySource.FallbackDefault).ToList();
        Assert.NotEmpty(fallbackDecisions);
        Assert.All(fallbackDecisions, d => Assert.False(string.IsNullOrWhiteSpace(d.Reason)));
    }

    private static SerializedProperty MakeShaderProp(string name, SerializedPropertyType type, float v0, float v1, float v2, float v3) =>
        new()
        {
            m_Name = name,
            m_Type = type,
            m_DefValue = [v0, v1, v2, v3]
        };

    private static Scene3DResolvedSurface InvokeResolveSurfaceFromRawMaterialChain(
        Material childMat,
        Material parentMat,
        string shaderName,
        SerializedFile sf,
        Texture2D[] textures)
    {
        var assemblerType = typeof(Scene3DStreamingSceneAssembler);
        var assetRefKeyType = assemblerType.GetNestedType("AssetRefKey", BindingFlags.NonPublic | BindingFlags.Public)!;
        var rawMatType = assemblerType.GetNestedType("RawMaterialData", BindingFlags.NonPublic)!;
        var rawShaderType = assemblerType.GetNestedType("RawShaderData", BindingFlags.NonPublic)!;

        object MakeKey(long pathId) => Activator.CreateInstance(assetRefKeyType, [sf.fileName, pathId, null])!;
        var childKey = MakeKey(childMat.m_PathID);
        var parentKey = MakeKey(parentMat.m_PathID);
        var shaderKey = MakeKey(9999L);

        var texById = textures.ToDictionary(t => t.m_PathID);
        object BuildRawMat(Material mat, object parentRef, object shRef)
        {
            var raw = Activator.CreateInstance(rawMatType)!;
            rawMatType.GetField("Name")!.SetValue(raw, mat.m_Name);
            rawMatType.GetField("UniqueId")!.SetValue(raw, AssetHandle.BuildUniqueID(sf, mat.m_PathID));
            rawMatType.GetField("CustomRenderQueue")!.SetValue(raw, mat.m_CustomRenderQueue);
            rawMatType.GetField("UnityVersion")!.SetValue(raw, mat.version ?? [2022, 3, 20, 1]);
            rawMatType.GetField("ValidKeywords")!.SetValue(raw, mat.m_ValidKeywords);
            rawMatType.GetField("InvalidKeywords")!.SetValue(raw, mat.m_InvalidKeywords);
            rawMatType.GetField("Colors")!.SetValue(raw, mat.m_SavedProperties!.m_Colors);
            rawMatType.GetField("Floats")!.SetValue(raw, mat.m_SavedProperties.m_Floats);
            rawMatType.GetField("Ints")!.SetValue(raw, mat.m_SavedProperties.m_Ints);
            rawMatType.GetField("StringTags")!.SetValue(raw, mat.stringTagMap ?? []);
            rawMatType.GetField("ParentRef")!.SetValue(raw, parentRef);
            rawMatType.GetField("ShaderRef")!.SetValue(raw, shRef);

            var list = rawMatType.GetField("TexEnvs")!.GetValue(raw)!;
            var addMethod = list.GetType().GetMethod("Add")!;
            var meta = new Dictionary<string, (TextureFormat Format, string Name, MaterialSamplerSettings Sampler)>(StringComparer.Ordinal);
            foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
            {
                long tid = kv.Value.m_Texture?.m_PathID ?? 0L;
                string assetId = tid != 0 ? AssetHandle.BuildUniqueID(sf, tid) : string.Empty;
                var uvSt = new NumericsVector4(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                addMethod.Invoke(list, [(kv.Key, assetId, uvSt, kv.Value)]);
                if (tid != 0 && texById.TryGetValue(tid, out var tex))
                {
                    meta[assetId] = (tex.m_TextureFormat, tex.m_Name, MaterialSamplerSettings.FromTexture(tex));
                }
            }
            rawMatType.GetField("TextureMetaByAssetId")!.SetValue(raw, meta);
            return raw;
        }

        var rawMats = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(assetRefKeyType, rawMatType))!;
        var addMat = rawMats.GetType().GetMethod("Add")!;
        addMat.Invoke(rawMats, [childKey, BuildRawMat(childMat, parentKey, Activator.CreateInstance(assetRefKeyType, [string.Empty, 0L, null])!)]);
        addMat.Invoke(rawMats, [parentKey, BuildRawMat(parentMat, Activator.CreateInstance(assetRefKeyType, [string.Empty, 0L, null])!, shaderKey)]);

        var rawShader = Activator.CreateInstance(rawShaderType)!;
        rawShaderType.GetField("Name")!.SetValue(rawShader, shaderName);
        var rawShaders = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(assetRefKeyType, rawShaderType))!;
        rawShaders.GetType().GetMethod("Add")!.Invoke(rawShaders, [shaderKey, rawShader]);

        var method = assemblerType.GetMethod("ResolveSurfaceFromRawMaterialChain", BindingFlags.NonPublic | BindingFlags.Static)!;
        Func<Material?, string?, bool> preserveAlpha = static (_, _) => false;
        return Assert.IsType<Scene3DResolvedSurface>(
            method.Invoke(null, [childKey, rawMats, rawShaders, preserveAlpha, null, null, null]));
    }

    private sealed class StubSceneSurfaceHost(AssetsManager manager) : ISceneSurfaceHost
    {
        public AssetsManager AssetsManager => manager;
        public SQLiteProjectIndexCache SqliteCache => null!;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr) => null;
        public AssetHandle? FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr) => null;
        public AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle) => null;
        public string GetPreviewObjectKey(AssetStudio.Object obj) => $"{obj.assetsFile?.fileName}#{obj.m_PathID}";
        public Texture2D? ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr)
            => pptr != null && !pptr.IsNull && pptr.TryGet(out var t) && t is Texture2D t2d ? t2d : null;
        public bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null) => false;
        public bool ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint) => false;
        public List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey) => [];
        public AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string materialAssetId) => null;
        public Material? ResolveMaterialForPreview(Material rootMat)
            => rootMat.m_Parent != null && !rootMat.m_Parent.IsNull && rootMat.m_Parent.TryGet(out var p) ? p : rootMat;
        public Texture2D? FindTextureForMaterial(Material mat) => null;
        public bool IsDecalMeshOrObjectName(string? name) => false;
        public string GetPreviewHandleName(string assetId, string fallback) => fallback;
        public float ClampPreviewColor(float channel) => channel;
    }

    private sealed class TestImported(ImportedFrame rootFrame) : IImported
    {
        public ImportedFrame RootFrame { get; } = rootFrame;
        public List<ImportedMesh> MeshList { get; } = [];
        public List<ImportedMaterial> MaterialList { get; } = [];
        public List<ImportedTexture> TextureList { get; } = [];
        public List<ImportedKeyframedAnimation> AnimationList { get; } = [];
        public List<ImportedMorph> MorphList { get; } = [];
    }

    private static ImportedMesh CreateImportedQuadMesh(ImportedFrame frame, string materialName)
    {
        var vertices = new List<ImportedVertex>
        {
            new() { Vertex = new(0f, 0f, 0f), Normal = new(0f, 0f, 1f), Tangent = new(1f, 0f, 0f, 1f), UV = [[0f, 0f], [0f, 0f]] },
            new() { Vertex = new(1f, 0f, 0f), Normal = new(0f, 0f, 1f), Tangent = new(1f, 0f, 0f, 1f), UV = [[1f, 0f], [1f, 0f]] },
            new() { Vertex = new(1f, 1f, 0f), Normal = new(0f, 0f, 1f), Tangent = new(1f, 0f, 0f, 1f), UV = [[1f, 1f], [1f, 1f]] },
            new() { Vertex = new(0f, 1f, 0f), Normal = new(0f, 0f, 1f), Tangent = new(1f, 0f, 0f, 1f), UV = [[0f, 1f], [0f, 1f]] }
        };
        var submesh = new ImportedSubmesh
        {
            Material = materialName,
            FaceList =
            [
                new ImportedFace { VertexIndices = [0, 1, 2] },
                new ImportedFace { VertexIndices = [0, 2, 3] }
            ]
        };
        return new ImportedMesh
        {
            Path = frame.Name,
            TargetFrame = frame,
            VertexList = vertices,
            SubmeshList = [submesh]
        };
    }

    private static byte[] CreateTinyPngBytes(byte r, byte g, byte b, byte a)
    {
        using var bmp = new SKBitmap(2, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(new SKColor(r, g, b, a));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = version;
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Texture2D CreateSyntheticTexture2D(
        SerializedFile sf,
        long pathId,
        string name,
        TextureFormat format,
        int width,
        int height,
        int mipCount,
        int colorSpace,
        GLTextureSettings? settings = null,
        int[]? version = null)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = sf;
        tex.m_PathID = pathId;
        tex.type = ClassIDType.Texture2D;
        tex.m_Name = name;
        tex.m_TextureFormat = format;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_MipCount = mipCount;
        tex.m_MipMap = mipCount > 1;
        tex.m_ImageCount = 1;
        tex.m_ColorSpace = colorSpace;
        tex.m_TextureSettings = settings ?? new GLTextureSettings();
        tex.version = version ?? sf.version;
        tex.image_data = new ResourceReader(Array.Empty<byte>());
        sf.AddObject(tex);
        return tex;
    }

    private static UnityTexEnv MakeTexEnv(SerializedFile sf, long pathId, float sx, float sy, float ox, float oy) =>
        new(new PPtr<Texture>(0, pathId, sf), new UnityVector2(sx, sy), new UnityVector2(ox, oy));

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        string shaderName,
        KeyValuePair<string, Color>[] colors,
        KeyValuePair<string, float>[] floats,
        KeyValuePair<string, UnityTexEnv>[] texEnvs,
        string[] validKeywords,
        string[]? invalidKeywords = null,
        Material? parent = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.version = sf.version;
        mat.m_Name = name;
        mat.m_Shader = new PPtr<Shader>(0, 0, sf);
        mat.m_Parent = parent != null ? new PPtr<Material>(0, parent.m_PathID, sf) : new PPtr<Material>(0, 0, sf);
        mat.m_ValidKeywords = validKeywords;
        mat.m_InvalidKeywords = invalidKeywords ?? [];
        mat.m_ModifiedSerializedProperties = [];
        mat.m_LockedProperties = [];
        mat.m_BuildTextureStacks = [];
        mat.stringTagMap = [];
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_Colors = colors,
            m_Floats = floats,
            m_Ints = [],
            m_TexEnvs = texEnvs
        };
        if (!string.IsNullOrEmpty(shaderName))
        {
            var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
            shader.assetsFile = sf;
            shader.m_PathID = pathId + 100000;
            shader.type = ClassIDType.Shader;
            shader.m_Name = shaderName;
            shader.m_ParsedForm = new SerializedShader { m_Name = shaderName, m_PropInfo = new SerializedProperties() };
            sf.AddObject(shader);
            mat.m_Shader = new PPtr<Shader>(0, shader.m_PathID, sf);
        }
        sf.AddObject(mat);
        return mat;
    }

    private static Mesh CreateSimpleQuadMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = name;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = [-1f, -1f, 0f, 1f, -1f, 0f, 1f, 1f, 0f, -1f, 1f, 0f];
        mesh.m_Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f];
        mesh.m_UV0 = [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f];
        mesh.m_Indices = [0, 1, 2, 0, 2, 3];
        mesh.m_SubMeshes = [new SubMesh { firstByte = 0, indexCount = 6, topology = GfxPrimitiveType.Triangles }];
        sf.AddObject(mesh);
        return mesh;
    }

    private static void AssertVec2Near(NumericsVector2 expected, NumericsVector2 actual, float tol)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tol && MathF.Abs(expected.Y - actual.Y) <= tol,
            $"Vector2 mismatch: expected {expected}, actual {actual}");
    }

    private static void AssertVec3Near(NumericsVector3 expected, NumericsVector3 actual, float tol)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tol
            && MathF.Abs(expected.Y - actual.Y) <= tol
            && MathF.Abs(expected.Z - actual.Z) <= tol,
            $"Vector3 mismatch: expected {expected}, actual {actual}");
    }

    private static void AssertVec4Near(NumericsVector4 expected, NumericsVector4 actual, float tol)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tol
            && MathF.Abs(expected.Y - actual.Y) <= tol
            && MathF.Abs(expected.Z - actual.Z) <= tol
            && MathF.Abs(expected.W - actual.W) <= tol,
            $"Vector4 mismatch: expected {expected}, actual {actual}");
    }
}
