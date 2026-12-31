#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class HdrpRenderPipelineFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static ShaderPreviewBackendKind[] GetAvailableBackends(bool includeOpenGl)
    {
        var backends = new List<ShaderPreviewBackendKind>();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            backends.Add(ShaderPreviewBackendKind.Direct3D11);
        }
        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan))
        {
            backends.Add(ShaderPreviewBackendKind.Vulkan);
        }
        if (includeOpenGl && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL))
        {
            backends.Add(ShaderPreviewBackendKind.OpenGL);
        }
        Assert.NotEmpty(backends);
        return backends.ToArray();
    }

    [Theory]
    [InlineData(2019, 3, 15, 7, 7, 0, "7")]
    [InlineData(2019, 4, 41, 7, 7, 7, "7.7")]
    [InlineData(2020, 1, 17, 8, 8, 0, "8")]
    [InlineData(2020, 3, 48, 10, 10, 0, "10")]
    [InlineData(2021, 2, 19, 12, 12, 0, "12")]
    [InlineData(2021, 3, 45, 12, 12, 1, "12.1")]
    [InlineData(2022, 1, 24, 13, 13, 0, "13")]
    [InlineData(2022, 3, 50, 14, 14, 0, "14")]
    [InlineData(2023, 1, 20, 15, 15, 0, "15")]
    [InlineData(6000, 0, 85, 17, 17, 0, "17")]
    [InlineData(6000, 1, 10, 17, 17, 1, "17.1")]
    [InlineData(6000, 2, 12, 17, 17, 2, "17.2")]
    [InlineData(6000, 3, 8, 17, 17, 3, "17.3")]
    [InlineData(6000, 5, 2, 17, 17, 5, "17.5")]
    public void HdrpGenerationMapping_ResolvesDetailedVersionsAndPipelineHashes(
        int major,
        int minor,
        int build,
        int expectedCompatGeneration,
        int expectedDetailedMajor,
        int expectedDetailedMinor,
        string expectedLabel)
    {
        int[] version = [major, minor, build];
        Assert.Equal(expectedCompatGeneration, HdrpPipelineRules.DetectGenerationFromUnityVersion(version));
        Assert.Equal((expectedDetailedMajor, expectedDetailedMinor), HdrpPipelineRules.DetectDetailedGenerationFromUnityVersion(version));
        Assert.Equal(expectedLabel, HdrpPipelineRules.DetectGenerationLabelFromUnityVersion(version));

        Assert.True(HdrpPipelineRules.IsHdrpCameraResourceInput("_ColorPyramidTexture"));
        Assert.True(HdrpPipelineRules.IsHdrpCameraResourceInput("_CameraDepthTexture"));
        Assert.True(HdrpPipelineRules.IsHdrpCameraResourceInput("_DepthTexture"));
        Assert.True(HdrpPipelineRules.IsHdrpCameraResourceInput("_NormalBufferTexture"));
        Assert.True(HdrpPipelineRules.IsHdrpCameraResourceInput("_CameraMotionVectorsTexture"));
        Assert.False(HdrpPipelineRules.IsHdrpCameraResourceInput("_MainTex"));

        Assert.True(HdrpPipelineRules.IsHdrpLightMode("DecalMeshForwardEmissive"));
        Assert.True(HdrpPipelineRules.IsNonInstancedOrNonShadowPassMode("DecalMeshForwardEmissive"));
        Assert.True(HdrpPipelineRules.IsHdrpLightMode("TransparentBackface"));
        Assert.True(HdrpPipelineRules.IsHdrpLightMode("TransparentDepthPrepass"));
        Assert.True(HdrpPipelineRules.IsHdrpLightMode("TransparentDepthPostpass"));

        Assert.True(HdrpPipelineRules.IsStrictControlledKeyword("_MATERIAL_FEATURE_SPECULAR_COLOR"));
        Assert.True(HdrpPipelineRules.IsStrictControlledKeyword("_BLENDMODE_PRESERVE_SPECULAR_LIGHTING"));
        Assert.True(HdrpPipelineRules.IsStrictControlledKeyword("_REFRACTION_PLANE"));
        Assert.True(HdrpPipelineRules.IsStrictControlledKeyword("_MASKMAP"));
        Assert.True(HdrpPipelineRules.IsStrictControlledKeyword("_DETAIL_MAP"));

        Assert.True(HdrpPipelineRules.IsHdrpShaderName("Hidden/HDRP/FinalPass"));
        Assert.True(HdrpPipelineRules.IsHdrpShaderName("Hidden/High Definition Render Pipeline/Blit"));

        string[] hashes =
        [
            PlayerRenderPipelineSettings.Hdrp8PipelineHash,
            PlayerRenderPipelineSettings.Hdrp10PipelineHash,
            PlayerRenderPipelineSettings.Hdrp12PipelineHash,
            PlayerRenderPipelineSettings.Hdrp13PipelineHash,
            PlayerRenderPipelineSettings.Hdrp14PipelineHash,
            PlayerRenderPipelineSettings.Hdrp17PipelineHash,
            PlayerRenderPipelineSettings.Hdrp17Point3PipelineHash,
            PlayerRenderPipelineSettings.Hdrp17Point5PipelineHash
        ];
        Assert.All(hashes, static h => Assert.Equal(32, h.Length));
        Assert.Equal(hashes.Length, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AllHdrpShaderFamilies_ClassifyAndResolveHdrpLitAndReconstructor()
    {
        Assert.Equal(ShaderPreviewSubFamily.HdrpLit, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Lit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpLayeredLit, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/LayeredLit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpUnlit, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Unlit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpStackLit, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/StackLit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpFabric, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Fabric").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpHair, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Hair").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpEye, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Eye").SubFamily);
        Assert.NotEqual(ShaderPreviewSubFamily.HdrpEye, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/Eyebrow").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpAxF, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/AxF").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.HdrpTerrainLit, MaterialPbrApproximationResolver.ClassifySubFamily("HDRP/TerrainLit").SubFamily);
        Assert.Equal(ShaderPreviewSubFamily.ShaderGraph, MaterialPbrApproximationResolver.ClassifySubFamily("Shader Graphs/HdrpCustom").SubFamily);

        Assert.True(ShaderConversionClassifier.IsHdrpShader("Hidden/HDRP/MaterialError"));
        Assert.True(ShaderConversionClassifier.IsHdrpShader("Hidden/High Definition Render Pipeline/CopyDepthBuffer"));

        var families = new (string Shader, HdrpSpecializedSurfaceKind ExpectedKind, string[] TexProps)[]
        {
            ("HDRP/Lit", HdrpSpecializedSurfaceKind.None, ["_CoatMaskMap", "_AnisotropyMap", "_TangentMap"]),
            ("HDRP/LayeredLit", HdrpSpecializedSurfaceKind.None, ["_LayerMaskMap", "_BaseColorMap1", "_MaskMap1", "_NormalMap1"]),
            ("HDRP/Unlit", HdrpSpecializedSurfaceKind.Unlit, []),
            ("HDRP/StackLit", HdrpSpecializedSurfaceKind.StackLit, ["_CoatMaskMap", "_AnisotropyMap", "_TangentMap", "_IridescenceMaskMap", "_IridescenceThicknessMap", "_SubsurfaceMaskMap", "_ThicknessMap"]),
            ("HDRP/Fabric", HdrpSpecializedSurfaceKind.Fabric, ["_CoatMaskMap", "_SubsurfaceMaskMap", "_ThicknessMap", "_TransmissionMaskMap", "_ThreadMap", "_FuzzDetailMap"]),
            ("HDRP/Hair", HdrpSpecializedSurfaceKind.Hair, ["_AnisotropyMap", "_TangentMap", "_ThicknessMap", "_StrandDirMap"]),
            ("HDRP/Eye", HdrpSpecializedSurfaceKind.Eye, ["_IrisMap", "_ScleraMap", "_IrisNormalMap"]),
            ("HDRP/AxF", HdrpSpecializedSurfaceKind.AxF, ["_CoatMaskMap", "_AnisotropyMap", "_TangentMap", "_ClearcoatNormalMap", "_SVBRDFHeightMap"]),
            ("Shader Graphs/HdrpCustom", HdrpSpecializedSurfaceKind.ShaderGraph, ["_MaskMap", "_CoatMaskMap"])
        };

        foreach (var (shaderName, expectedKind, texProps) in families)
        {
            var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
            foreach (string prop in texProps)
            {
                texEnvs[prop] = MakeBoundTexEnv(texEnvs.Count + 10);
            }

            var floats = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_CoatMask"] = 0.75f,
                ["_SurfaceType"] = 0f,
                ["_Smoothness"] = 0.6f,
                ["_Metallic"] = 0.25f,
                ["_LayerCount"] = 2f,
                ["_Anisotropy"] = shaderName is "HDRP/Lit" ? 0.5f : 0.35f,
                ["_FabricType"] = 1f,
                ["_IOR"] = 1.41f,
                ["_ClearCoatSmoothness"] = 0.9f
            };
            var colors = new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["_BaseColor"] = new(0.6f, 0.7f, 0.8f, 1f),
                ["_BaseColor0"] = new(0.6f, 0.7f, 0.8f, 1f),
                ["_BaseColor1"] = new(0.3f, 0.4f, 0.5f, 1f),
                ["_SheenColor"] = new(0.9f, 0.8f, 0.7f, 1f),
                ["_SpecularTint"] = new(0.5f, 0.4f, 0.3f, 1f),
                ["_IrisColor"] = new(0.1f, 0.4f, 0.8f, 1f)
            };
            var tags = shaderName.StartsWith("Shader Graphs/", StringComparison.Ordinal)
                ? new[] { new KeyValuePair<string, string>("RenderPipeline", "HDRenderPipeline") }
                : [];
            var keywords = shaderName == "HDRP/Fabric"
                ? new[] { "_MATERIAL_FEATURE_SILK" }
                : Array.Empty<string>();

            var mat = CreateSyntheticMaterial(keywords, floats, colors, ints: [], texEnvs, tags);
            var surface = MaterialPbrApproximationResolver.Resolve(mat, shaderName);
            var reconstructed = UnifiedMaterialReconstructor.Reconstruct(mat, resolvedShaderName: shaderName);
            var item = CreateRenderItem(shaderName, reconstructed, surface.HdrpLit);
            var fallback = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride: null, textureMeta: null, sessionTextureOverrides: null);

            Assert.NotNull(reconstructed);
            Assert.NotNull(surface.HdrpLit);
            Assert.Equal(expectedKind, surface.HdrpLit!.SpecializedKind);
            Assert.Same(surface.HdrpLit, fallback.HdrpLit);

            int[] slots = surface.HdrpLit.Maps.Select(static m => m.Slot).ToArray();
            Assert.Equal(slots.Length, slots.Distinct().Count());
            if (expectedKind is HdrpSpecializedSurfaceKind.Fabric or HdrpSpecializedSurfaceKind.Hair or HdrpSpecializedSurfaceKind.Eye or HdrpSpecializedSurfaceKind.StackLit or HdrpSpecializedSurfaceKind.AxF)
            {
                Assert.All(slots, static s => Assert.InRange(s, 0, 6));
                Assert.Equal(texProps.Length, slots.Length);
            }
            if (expectedKind == HdrpSpecializedSurfaceKind.Fabric)
            {
                Assert.Equal(2u, surface.HdrpLit.SpecializedFlags);
            }
            if (expectedKind == HdrpSpecializedSurfaceKind.Eye)
            {
                Assert.Equal(1.41f, surface.HdrpLit.SpecializedParams0.W, precision: 4);
            }
        }
    }

    [Fact]
    public void HdrpSurfaceFeatures_ResolveAllNineFeaturesRemapsIntsAndSpecularColor()
    {
        const uint exactIntProfileHash = 0xDEADBEEF;
        var coreFloats = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["_MetallicRemapMin"] = 0.15f,
            ["_MetallicRemapMax"] = 0.85f,
            ["_SmoothnessRemapMin"] = 0.2f,
            ["_SmoothnessRemapMax"] = 0.9f,
            ["_AORemapMin"] = 0.1f,
            ["_AORemapMax"] = 0.95f,
            ["_DetailAlbedoScale"] = 1.4f,
            ["_DetailNormalScale"] = 0.65f,
            ["_DetailSmoothnessScale"] = 0.8f,
            ["_CoatMask"] = 0.72f,
            ["_Anisotropy"] = -0.6f,
            ["_TransmissionEnable"] = 1f,
            ["_TransmissionMask"] = 0.8f,
            ["_Thickness"] = 0.33f,
            ["_SubsurfaceMask"] = 0.9f,
            ["_IridescenceMask"] = 0.55f,
            ["_IridescenceThickness"] = 0.42f,
            ["_MaterialID"] = 0f
        };
        var coreColors = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = new(0.7f, 0.5f, 0.4f, 1f),
            ["_SpecularColor"] = new(0.6f, 0.3f, 0.15f, 1f)
        };
        var coreTexEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal)
        {
            ["_MaskMap"] = MakeBoundTexEnv(1),
            ["_DetailMap"] = MakeBoundTexEnv(2),
            ["_CoatMaskMap"] = MakeBoundTexEnv(3, scaleX: 2f, scaleY: 3f, offX: 0.25f, offY: -0.5f),
            ["_AnisotropyMap"] = MakeBoundTexEnv(4),
            ["_ThicknessMap"] = MakeBoundTexEnv(5),
            ["_SubsurfaceMaskMap"] = MakeBoundTexEnv(6)
        };
        var intMaterial = CreateSyntheticMaterial(
            ["_MASKMAP", "_DETAIL_MAP", "_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"],
            coreFloats,
            coreColors,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["_DiffusionProfileHash"] = unchecked((int)exactIntProfileHash)
            },
            coreTexEnvs);

        var intSurface = MaterialPbrApproximationResolver.Resolve(intMaterial, "HDRP/Lit");
        var lit = Assert.IsType<HdrpLitMaterial>(intSurface.HdrpLit);
        Assert.Equal(HdrpLitFeature.Subsurface, lit.Feature);
        Assert.Equal(exactIntProfileHash, lit.DiffusionProfileHash);
        Assert.Equal(new NumericsVector4(0.15f, 0.85f, 0.2f, 0.9f), lit.MetallicSmoothnessRemap);
        Assert.Equal(0.1f, lit.AoRemapMin, precision: 5);
        Assert.Equal(0.95f, lit.AoRemapMax, precision: 5);
        Assert.Equal(1.4f, lit.DetailAlbedoScale, precision: 5);
        Assert.Equal(0.65f, lit.DetailNormalScale, precision: 5);
        Assert.Equal(0.8f, lit.DetailSmoothnessScale, precision: 5);
        Assert.Equal(0.72f, lit.CoatMask, precision: 5);
        Assert.Equal(new NumericsVector4(2f, 3f, 0.25f, -0.5f), lit.CoatMaskScaleOffset);
        Assert.Equal(-0.6f, lit.Anisotropy, precision: 5);
        Assert.Equal(0.8f, lit.TransmissionMask, precision: 5);
        Assert.Equal(0.33f, lit.Thickness, precision: 5);
        Assert.Equal(0.9f, lit.SubsurfaceMask, precision: 5);
        Assert.Equal(0.55f, lit.IridescenceMask, precision: 5);
        Assert.Equal(0.42f, lit.IridescenceThickness, precision: 5);
        Assert.DoesNotContain(intSurface.UnsupportedFeatures, static f => f.Contains("detail map", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(intSurface.UnsupportedFeatures, static f => f.Contains("Diffusion Profile", StringComparison.OrdinalIgnoreCase));

        const uint floatProfileHash = 0x12345678;
        var floatFloats = new Dictionary<string, float>(coreFloats, StringComparer.Ordinal)
        {
            ["_DiffusionProfileHash"] = BitConverter.UInt32BitsToSingle(floatProfileHash)
        };
        var floatSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "FloatProfile", "HDRP/Lit", coreColors, floatFloats, coreTexEnvs,
            new HashSet<string>(["_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"], StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal), 2000);
        Assert.Equal(floatProfileHash, floatSurface.HdrpLit!.DiffusionProfileHash);

        var profile = new Scene3DHdrpDiffusionProfile(
            exactIntProfileHash,
            new NumericsVector3(0.8f, 0.4f, 0.2f),
            1.25f,
            new NumericsVector3(0.9f, 0.3f, 0.1f),
            new NumericsVector2(0.01f, 0.5f),
            WorldScale: 1.5f,
            Ior: 1.45f,
            TransmissionMode: 1u,
            TexturingMode: 0u)
        {
            SmoothnessMultiplierA = 0.7f,
            SmoothnessMultiplierB = 1.15f,
            LobeMix = 0.35f,
            DiffuseShadingPower = 1.8f,
            BorderAttenuationColor = new NumericsVector3(0.6f, 0.2f, 0.1f)
        };
        Assert.Equal(0.7f, profile.SmoothnessMultiplierA, precision: 5);
        Assert.Equal(1.15f, profile.SmoothnessMultiplierB, precision: 5);
        Assert.Equal(0.35f, profile.LobeMix, precision: 5);
        Assert.Equal(1.8f, profile.DiffuseShadingPower, precision: 5);
        AssertVec3Equal(new NumericsVector3(0.6f, 0.2f, 0.1f), profile.BorderAttenuationColor);

        var specFloats = new Dictionary<string, float>(coreFloats, StringComparer.Ordinal)
        {
            ["_MaterialID"] = 4f
        };
        var specMat = CreateSyntheticMaterial([], specFloats, coreColors, [], coreTexEnvs);
        var specSurface = MaterialPbrApproximationResolver.Resolve(specMat, "HDRP/Lit");
        Assert.Equal(HdrpLitFeature.SpecularColor, specSurface.HdrpLit!.Feature);
        Assert.Equal(0.6f, specSurface.HdrpLit.SpecularColor.X, precision: 5);
        Assert.Equal(0.3f, specSurface.HdrpLit.SpecularColor.Y, precision: 5);
        Assert.Equal(0.15f, specSurface.HdrpLit.SpecularColor.Z, precision: 5);

        var anisoSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "Aniso", "HDRP/Lit", coreColors, new(coreFloats) { ["_MaterialID"] = 2f }, coreTexEnvs,
            new HashSet<string>(["_MATERIAL_FEATURE_ANISOTROPY"], StringComparer.Ordinal), new(), 2000);
        Assert.Equal(HdrpLitFeature.Anisotropy, anisoSurface.HdrpLit!.Feature);

        var iridSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "Irid", "HDRP/Lit", coreColors, new(coreFloats) { ["_MaterialID"] = 3f }, coreTexEnvs,
            new HashSet<string>(["_MATERIAL_FEATURE_IRIDESCENCE"], StringComparer.Ordinal), new(), 2000);
        Assert.Equal(HdrpLitFeature.Iridescence, iridSurface.HdrpLit!.Feature);

        var unlitDetailSurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "UnlitDetail", "HDRP/Unlit", coreColors, coreFloats,
            new Dictionary<string, UnityTexEnv> { ["_DetailMap"] = MakeBoundTexEnv(2) },
            new HashSet<string>(StringComparer.Ordinal), new(), 2000);
        Assert.Contains(unlitDetailSurface.UnsupportedFeatures, static f => f.Contains("detail map", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(0f, 0f, 0f, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, false, false, false, false)]
    [InlineData(1f, 0f, 0f, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.One, true, false, false, false)]
    [InlineData(4f, 0f, 0f, ShaderPreviewBlend.One, ShaderPreviewBlend.OneMinusSrcAlpha, false, true, false, false)]
    [InlineData(0f, 1f, 0f, ShaderPreviewBlend.One, ShaderPreviewBlend.OneMinusSrcAlpha, false, true, false, false)]
    [InlineData(0f, 0f, 1f, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, false, false, true, false)]
    [InlineData(0f, 0f, 0f, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha, false, false, false, true)]
    public void HdrpRenderStateAndEmission_PreservesBlendModesCutoutTransparentAndUnclampedEmission(
        float blendMode,
        float preserveSpecular,
        float transparentZWrite,
        ShaderPreviewBlend expectedSrc,
        ShaderPreviewBlend expectedDst,
        bool expectedAdditive,
        bool expectedPremultiplied,
        bool expectedZWrite,
        bool alphaCutoffEnable)
    {
        var floats = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["_SurfaceType"] = 1f,
            ["_BlendMode"] = blendMode,
            ["_EnableBlendModePreserveSpecularLighting"] = preserveSpecular,
            ["_TransparentZWrite"] = transparentZWrite,
            ["_AlphaCutoffEnable"] = alphaCutoffEnable ? 1f : 0f,
            ["_UseEmissiveIntensity"] = 1f,
            ["_EmissiveIntensity"] = 1500f,
            ["_EmissiveExposureWeight"] = 0.25f
        };
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = new(0.8f, 0.8f, 0.8f, 0.5f),
            ["_EmissiveColorLDR"] = new(1f, 0.5f, 0.2f, 1f),
            ["_EmissiveColor"] = new(0.2f, 0.1f, 0.05f, 1f)
        };
        var mat = CreateSyntheticMaterial(["_SURFACE_TYPE_TRANSPARENT"], floats, colors, [], []);
        var surface = MaterialPbrApproximationResolver.Resolve(mat, "HDRP/Lit");
        var reconstructed = UnifiedMaterialReconstructor.Reconstruct(mat, resolvedShaderName: "HDRP/Lit");
        var item = CreateRenderItem("HDRP/Lit", reconstructed, surface.HdrpLit);
        var fallback = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride: null, textureMeta: null, sessionTextureOverrides: null);

        Assert.Equal(2, fallback.AlphaMode);
        Assert.Equal(expectedSrc, fallback.SrcBlend);
        Assert.Equal(expectedDst, fallback.DstBlend);
        Assert.Equal(expectedAdditive, fallback.IsAdditiveBlend);
        Assert.Equal(expectedPremultiplied, fallback.IsPremultipliedAlpha);
        Assert.Equal(expectedZWrite, fallback.ZWrite);
        Assert.Equal(alphaCutoffEnable, fallback.AutoAlphaClip);

        Assert.Equal(1500f, surface.EmissionColor.X, precision: 2);
        Assert.Equal(ShaderPreviewRenderer.SrgbToLinearChannel(0.5f) * 1500f, surface.EmissionColor.Y, precision: 2);
        Assert.Equal(ShaderPreviewRenderer.SrgbToLinearChannel(0.2f) * 1500f, surface.EmissionColor.Z, precision: 2);
        Assert.Equal(0.25f, surface.EmissiveExposureWeight, precision: 5);
        Assert.Equal(0.25f, fallback.EmissiveExposureWeight, precision: 5);
        Assert.Null(surface.HdrpLit);

        var coatedFloats = new Dictionary<string, float>(floats, StringComparer.Ordinal)
        {
            ["_CoatMask"] = 0.5f
        };
        var coatedMat = CreateSyntheticMaterial(["_SURFACE_TYPE_TRANSPARENT"], coatedFloats, colors, [], []);
        var coatedSurface = MaterialPbrApproximationResolver.Resolve(coatedMat, "HDRP/Lit");
        Assert.NotNull(coatedSurface.HdrpLit);
        Assert.True(coatedSurface.HdrpLit!.UseEmissiveIntensity);
        Assert.Equal(1500f, coatedSurface.HdrpLit.EmissiveIntensity, precision: 2);
        Assert.Equal(0.25f, coatedSurface.HdrpLit.EmissiveExposureWeight, precision: 5);

        var resolvedWithUseIntensity = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            pbrEmission: NumericsVector3.Zero,
            shaderName: "HDRP/Lit",
            colors: colors,
            floats: floats,
            keywords: new HashSet<string>(StringComparer.Ordinal),
            hasEmissionTexture: false);
        Assert.Equal(1500f, resolvedWithUseIntensity.X, precision: 2);
        Assert.Equal(ShaderPreviewRenderer.SrgbToLinearChannel(0.5f) * 1500f, resolvedWithUseIntensity.Y, precision: 2);
        Assert.Equal(ShaderPreviewRenderer.SrgbToLinearChannel(0.2f) * 1500f, resolvedWithUseIntensity.Z, precision: 2);
        Assert.Equal(0.25f, Scene3DSceneBuilder.ResolveEmissiveExposureWeight(floats), precision: 5);

        var floatsRawEmission = new Dictionary<string, float>(floats, StringComparer.Ordinal)
        {
            ["_UseEmissiveIntensity"] = 0f
        };
        var resolvedWithoutUseIntensity = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            pbrEmission: NumericsVector3.Zero,
            shaderName: "HDRP/Lit",
            colors: colors,
            floats: floatsRawEmission,
            keywords: new HashSet<string>(StringComparer.Ordinal),
            hasEmissionTexture: false);
        Assert.Equal(0.2f, resolvedWithoutUseIntensity.X, precision: 4);
    }

    [Fact]
    public void HdrpPhotometricUnits_ConvertDirectionalPointSpotAndAreaAccurately()
    {
        Assert.Equal(100000f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 100000f, lightUnit: 2), precision: 3);
        float dirEv100 = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 10f, lightUnit: 4, lensAttenuation: 1.2f);
        float dirEv100Perfect = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 10f, lightUnit: 4, lensAttenuation: 1.0f);
        Assert.Equal(MathF.Pow(2f, 10f) * 2.5f, dirEv100, precision: 2);
        Assert.Equal(dirEv100, dirEv100Perfect, precision: 2);

        float pointLumen = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 1000f, lightUnit: 0);
        Assert.Equal(1000f / (4f * MathF.PI), pointLumen, precision: 3);
        Assert.Equal(250f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 250f, lightUnit: 1), precision: 3);
        Assert.Equal(180f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 20f, lightUnit: 2, luxAtDistance: 3f), precision: 3);
        float pointEv100 = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 8f, lightUnit: 4, lensAttenuation: 1.2f);
        float pointEv100Perfect = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 8f, lightUnit: 4, lensAttenuation: 1.0f);
        Assert.Equal(MathF.Pow(2f, 8f - 3f), pointEv100, precision: 3);
        Assert.Equal(pointEv100, pointEv100Perfect, precision: 3);

        float spotNoReflector = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Spot, 1000f, lightUnit: 0, outerSpotAngleDeg: 60f, enableSpotReflector: false);
        Assert.Equal(1000f / (4f * MathF.PI), spotNoReflector, precision: 3);
        float halfAngleRad = 60f * (MathF.PI / 360f);
        float expectedSolidAngle = 2f * MathF.PI * (1f - MathF.Cos(halfAngleRad));
        float spotReflector = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Spot, 1000f, lightUnit: 0, outerSpotAngleDeg: 60f, enableSpotReflector: true);
        Assert.Equal(1000f / expectedSolidAngle, spotReflector, precision: 3);
        Assert.True(spotReflector > spotNoReflector * 4f);
        Assert.Equal(400f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Spot, 400f, lightUnit: 1), precision: 3);
        Assert.Equal(80f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Spot, 20f, lightUnit: 2, luxAtDistance: 2f), precision: 3);

        float rectArea = 2f * 3f;
        Assert.Equal(600f / (MathF.PI * rectArea),
            Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Area, 600f, lightUnit: 0, shapeWidth: 2f, shapeHeight: 3f, areaLightShape: 0), precision: 3);
        float discArea = MathF.PI * 1.5f * 1.5f;
        Assert.Equal(600f / (MathF.PI * discArea),
            Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Disc, 600f, lightUnit: 0, shapeRadius: 1.5f, areaLightShape: 2), precision: 3);
        float tubeArea = 2f * MathF.PI * 0.25f * 4f;
        Assert.Equal(600f / (MathF.PI * tubeArea),
            Scene3DLightInfo.ConvertHdrpIntensityToPhysical((LightType)7, 600f, lightUnit: 0, shapeWidth: 4f, shapeRadius: 0.25f, areaLightShape: 1), precision: 3);
        Assert.Equal(150f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Area, 150f, lightUnit: 3), precision: 3);
        float areaEv100 = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Area, 9f, lightUnit: 4, lensAttenuation: 1.2f);
        float areaEv100Perfect = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Area, 9f, lightUnit: 4, lensAttenuation: 1.0f);
        Assert.Equal(MathF.Pow(2f, 9f - 3f), areaEv100, precision: 3);
        Assert.Equal(areaEv100, areaEv100Perfect, precision: 3);
    }

    [Fact]
    public void HdrpColorTemperature_ProducesLinearRgbWithoutDoubleGammaSkew()
    {
        var warm = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(2500f);
        var neutral = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(6500f);
        var cool = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(12000f);

        Assert.True(warm.X > warm.Y && warm.Y > warm.Z && warm.X > warm.Z * 3f);
        Assert.InRange(MathF.Abs(neutral.X - neutral.Z), 0f, 0.12f);
        Assert.InRange(MathF.Abs(neutral.X - neutral.Y), 0f, 0.12f);
        Assert.True(cool.Z > cool.Y && cool.Y > cool.X && cool.Z > cool.X * 1.4f);

        var midGrayLight = new Scene3DLightInfo(
            "LinearCheck", LightType.Directional, NumericsVector3.UnitZ,
            new NumericsVector3(0.5f, 0.5f, 0.5f), 1f, 0f, true,
            DirectionRH: -NumericsVector3.UnitY,
            UseColorTemperature: false);
        float expectedLinearHalf = ShaderPreviewRenderer.SrgbToLinearChannel(0.5f);
        AssertVec3Equal(new NumericsVector3(expectedLinearHalf), midGrayLight.EffectiveColorLinear, tolerance: 1e-4f);

        var tintedWarmLight = midGrayLight with { UseColorTemperature = true, ColorTemperature = 2500f };
        AssertVec3Equal(new NumericsVector3(expectedLinearHalf) * warm, tintedWarmLight.EffectiveColorLinear, tolerance: 1e-4f);
    }

    [Fact]
    public void HdrpExposureAndSkyIntensity_PhysicalCameraCurveMappingAndLuxDefaults()
    {
        var camF16 = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "CamF16", NumericsVector3.Zero, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
            0.1f, 100f, 60f, null, uint.MaxValue, true, true, false,
            new Scene3DPhysicalLens(35f, new NumericsVector2(36f, 24f), NumericsVector2.Zero, 0)
            {
                Iso = 200,
                ShutterSpeed = 0.005f,
                Aperture = 16f,
                HasPhysicalExposure = true
            },
            null);
        var physStack = new Scene3DHdrpVolumeStack(
            new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.UsePhysicalCamera, Compensation: 0f)),
            []);

        var evalF16 = HdrpVolumeSettings.Evaluate(physStack, NumericsVector3.Zero, camF16);
        float expectedF16 = MathF.Log2((16f * 16f / 0.005f) * (100f / 200f));
        Assert.Equal(expectedF16, evalF16.Exposure.EffectiveEv100, precision: 4);
        Assert.NotEqual(0f, evalF16.Exposure.EffectiveEv100);

        var camF4 = camF16 with { Lens = camF16.Lens! with { Aperture = 4f } };
        var evalF4 = HdrpVolumeSettings.Evaluate(physStack, NumericsVector3.Zero, camF4);
        Assert.Equal(expectedF16 - 4f, evalF4.Exposure.EffectiveEv100, precision: 4);

        var camIso800 = camF16 with { Lens = camF16.Lens! with { Iso = 800 } };
        var evalIso800 = HdrpVolumeSettings.Evaluate(physStack, NumericsVector3.Zero, camIso800);
        Assert.Equal(expectedF16 - 2f, evalIso800.Exposure.EffectiveEv100, precision: 4);

        var clampedStack = new Scene3DHdrpVolumeStack(
            new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.UsePhysicalCamera, Compensation: 1f, LimitMin: 2f, LimitMax: 12f)),
            []);
        var evalClamped = HdrpVolumeSettings.Evaluate(clampedStack, NumericsVector3.Zero, camF16);
        Assert.Equal(11f, evalClamped.Exposure.EffectiveEv100, precision: 4);

        var curveStack = new Scene3DHdrpVolumeStack(
            new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.CurveMapping, Compensation: 0.5f, LimitMin: -4f, LimitMax: 16f)
                {
                    CurveMap = [new(0f, 2f), new(10f, 12f)],
                    LimitMinCurveMap = [new(0f, 1f), new(10f, 4f)],
                    LimitMaxCurveMap = [new(0f, 8f), new(10f, 10f)]
                }),
            []);
        var evalCurve = HdrpVolumeSettings.Evaluate(curveStack, NumericsVector3.Zero);
        Assert.Equal(6.5f, evalCurve.Exposure.EvaluateCurveMappedEv100(5f), precision: 4);
        Assert.Equal(1.5f, evalCurve.Exposure.EvaluateCurveMappedEv100(0f), precision: 4);
        Assert.Equal(9.5f, evalCurve.Exposure.EvaluateCurveMappedEv100(10f), precision: 4);

        float luxDefault = HdrpVolumeSettings.ComputeSkyIntensityMultiplier(
            Scene3DHdrpSkyIntensityMode.Lux, exposure: 0f, multiplier: 1f, upperHemisphereLuxValue: 0f, desiredLuxValue: 20000f);
        Assert.Equal(1f, luxDefault, precision: 4);
        float luxExplicitOne = HdrpVolumeSettings.ComputeSkyIntensityMultiplier(
            Scene3DHdrpSkyIntensityMode.Lux, exposure: 0f, multiplier: 1f, upperHemisphereLuxValue: 1f, desiredLuxValue: 20000f);
        Assert.Equal(20000f, luxExplicitOne, precision: 3);
        float luxCustom = HdrpVolumeSettings.ComputeSkyIntensityMultiplier(
            Scene3DHdrpSkyIntensityMode.Lux, exposure: 0f, multiplier: 1f, upperHemisphereLuxValue: 10000f, desiredLuxValue: 5000f);
        Assert.Equal(0.5f, luxCustom, precision: 4);
    }

    [Fact]
    public void HdrpExtendedVolumeOverrides_ParseFromTypeTreeAndBlendCorrectly()
    {
        var (file, bw) = CreateSyntheticFile("level0", 2022, 3, 50);
        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 20, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 11, "Volume", "UnityEngine.Rendering", "Unity.RenderPipelines.Core.Runtime.dll");
        AddMonoScript(file, 12, "VolumeProfile", "UnityEngine.Rendering", "Unity.RenderPipelines.Core.Runtime.dll");
        AddMonoScript(file, 13, "WhiteBalance", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 14, "LiftGammaGain", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 15, "ShadowsMidtonesHighlights", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 16, "ScreenSpaceReflection", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 17, "MicroShadows", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 18, "GlobalIllumination", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddMonoScript(file, 19, "ColorAdjustments", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");

        AddTypeTreeObject(file, bw, 1, ClassIDType.GraphicsSettings,
        [
            Node("GraphicsSettings", "Base", 0, false, -1),
            Node("PPtr<MonoBehaviour>", "m_CustomRenderPipeline", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("map", "m_SRPDefaultSettings", 1, false, -1),
            Node("Array", "Array", 2, false, -1),
            Node("int", "size", 3, false, 4),
            Node("pair", "data", 3, false, -1),
            Node("string", "first", 4, true, -1),
            Node("PPtr<MonoBehaviour>", "second", 4, false, 12),
            Node("int", "m_FileID", 5, false, 4),
            Node("SInt64", "m_PathID", 5, false, 8)
        ], w =>
        {
            WritePPtr(w, 0, 100);
            w.Write(1);
            WriteAlignedString(w, HdrpFrameSettings.PipelineType);
            WritePPtr(w, 0, 101);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 100, 0, 1, 10, "HdrpAsset",
        [
            Node("RenderPipelineSettings", "m_RenderPipelineSettings", 1, false, -1),
            Node("UInt8", "supportSubsurfaceScattering", 2, true, 1),
            Node("UInt8", "supportLightLayers", 2, true, 1),
            Node("UInt8", "supportDecals", 2, true, 1),
            Node("UInt8", "supportDecalLayers", 2, true, 1),
            Node("UInt8", "supportSurfaceGradient", 2, true, 1),
            Node("UInt8", "decalNormalBufferHP", 2, true, 1),
            Node("int", "supportedLitShaderMode", 2, false, 4),
            Node("DecalSettings", "decalSettings", 2, false, -1),
            Node("int", "drawDistance", 3, false, 4),
            Node("UInt8", "perChannelMask", 3, true, 1)
        ], w =>
        {
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
            w.Write(2);
            w.Write(1000);
            WriteAlignedBool(w, false);
        });
        AddMonoBehaviourWithTypeTree(file, bw, 101, 0, 1, 20, "HdrpGlobalSettings",
        [
            Node("FrameSettings", "m_RenderingPathDefaultCameraFrameSettings", 1, false, -1),
            Node("BitArray128", "bitDatas", 2, false, -1),
            Node("UInt64", "data1", 3, false, 8),
            Node("UInt64", "data2", 3, false, 8)
        ], w =>
        {
            w.Write((1UL << 30) | (1UL << 12));
            w.Write(0UL);
        });
        AddGameObjectAndTransform(file, 200, 201, "GlobalVolumeGo", isActive: true, layer: 0, components: [201, 202]);

        AddMonoBehaviourWithTypeTree(file, bw, 202, 200, 1, 11, "GlobalVolume",
        [
            Node("UInt8", "m_IsGlobal", 1, true, 1),
            Node("float", "priority", 1, false, 4),
            Node("float", "blendDistance", 1, false, 4),
            Node("float", "weight", 1, false, 4),
            Node("PPtr<MonoBehaviour>", "sharedProfile", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8)
        ], w =>
        {
            WriteAlignedBool(w, true);
            w.Write(5f);
            w.Write(0f);
            w.Write(1f);
            WritePPtr(w, 0, 300);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 300, 0, 1, 12, "TestVolumeProfile",
        [
            Node("vector", "components", 1, false, -1),
            Node("Array", "Array", 2, false, -1),
            Node("int", "size", 3, false, 4),
            Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
            Node("int", "m_FileID", 4, false, 4),
            Node("SInt64", "m_PathID", 4, false, 8)
        ], w =>
        {
            w.Write(7);
            for (long id = 301; id <= 307; id++) WritePPtr(w, 0, id);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 301, 0, 1, 13, "WhiteBalance",
        [
            Node("UInt8", "active", 1, true, 1),
            .. FloatParamNodes("temperature"),
            .. FloatParamNodes("tint")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 24f);
            WriteFloatParam(w, true, -12f);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 302, 0, 1, 14, "LiftGammaGain",
        [
            Node("UInt8", "active", 1, true, 1),
            .. Vec4ParamNodes("lift"),
            .. Vec4ParamNodes("gamma"),
            .. Vec4ParamNodes("gain")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteVec4Param(w, true, 1.05f, 1.0f, 0.95f, 0.1f);
            WriteVec4Param(w, true, 1.0f, 1.1f, 1.0f, 0f);
            WriteVec4Param(w, true, 1.2f, 1.15f, 1.1f, 0.2f);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 303, 0, 1, 15, "ShadowsMidtonesHighlights",
        [
            Node("UInt8", "active", 1, true, 1),
            .. Vec4ParamNodes("shadows"),
            .. Vec4ParamNodes("midtones"),
            .. Vec4ParamNodes("highlights"),
            .. FloatParamNodes("shadowsStart"),
            .. FloatParamNodes("shadowsEnd"),
            .. FloatParamNodes("highlightsStart"),
            .. FloatParamNodes("highlightsEnd")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteVec4Param(w, true, 0.9f, 0.95f, 1.05f, 0f);
            WriteVec4Param(w, true, 1.0f, 1.0f, 1.0f, 0f);
            WriteVec4Param(w, true, 1.1f, 1.05f, 0.95f, 0f);
            WriteFloatParam(w, true, 0.05f);
            WriteFloatParam(w, true, 0.35f);
            WriteFloatParam(w, true, 0.6f);
            WriteFloatParam(w, true, 0.95f);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 304, 0, 1, 16, "ScreenSpaceReflection",
        [
            Node("UInt8", "active", 1, true, 1),
            .. BoolParamNodes("enabled"),
            .. IntParamNodes("usedAlgorithm"),
            .. FloatParamNodes("minSmoothness"),
            .. FloatParamNodes("smoothnessFadeStart"),
            .. IntParamNodes("m_RayMaxIterations"),
            .. FloatParamNodes("screenFadeDistance"),
            .. FloatParamNodes("depthBufferThickness")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteBoolParam(w, true, true);
            WriteIntParam(w, true, 1);
            WriteFloatParam(w, true, 0.55f);
            WriteFloatParam(w, true, 0.7f);
            WriteIntParam(w, true, 48);
            WriteFloatParam(w, true, 0.2f);
            WriteFloatParam(w, true, 0.04f);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 305, 0, 1, 17, "MicroShadows",
        [
            Node("UInt8", "active", 1, true, 1),
            .. BoolParamNodes("enable"),
            .. FloatParamNodes("opacity")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteBoolParam(w, true, true);
            WriteFloatParam(w, true, 0.65f);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 306, 0, 1, 18, "GlobalIllumination",
        [
            Node("UInt8", "active", 1, true, 1),
            .. BoolParamNodes("enable"),
            .. IntParamNodes("m_MaxRaySteps"),
            .. FloatParamNodes("maxRayDistance"),
            .. FloatParamNodes("depthBufferThickness"),
            .. BoolParamNodes("m_FullResolution")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteBoolParam(w, true, true);
            WriteIntParam(w, true, 64);
            WriteFloatParam(w, true, 35f);
            WriteFloatParam(w, true, 0.15f);
            WriteBoolParam(w, true, true);
        });

        AddMonoBehaviourWithTypeTree(file, bw, 307, 0, 1, 19, "ColorAdjustments",
        [
            Node("UInt8", "active", 1, true, 1),
            .. FloatParamNodes("postExposure"),
            .. FloatParamNodes("contrast"),
            .. ColorParamNodes("colorFilter"),
            .. FloatParamNodes("hueShift"),
            .. FloatParamNodes("saturation")
        ], w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 0.25f);
            WriteFloatParam(w, true, 10f);
            WriteColorParam(w, true, 0.8f, 0.5f, 0.25f, 1f);
            WriteFloatParam(w, true, 0f);
            WriteFloatParam(w, true, 5f);
        });

        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        FinalizeSyntheticFile(file, bw);

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, file.assetsManager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(data.HdrpVolumes);
        var state = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, NumericsVector3.Zero);

        Assert.NotNull(state.WhiteBalance);
        Assert.Equal(24f, state.WhiteBalance!.Value.Temperature, precision: 4);
        Assert.Equal(-12f, state.WhiteBalance.Value.Tint, precision: 4);
        Assert.NotNull(state.LiftGammaGain);
        Assert.Equal(new NumericsVector4(1.05f, 1.0f, 0.95f, 0.1f), state.LiftGammaGain!.Value.Lift);
        Assert.NotNull(state.ShadowsMidtonesHighlights);
        Assert.Equal(0.35f, state.ShadowsMidtonesHighlights!.Value.ShadowsEnd, precision: 4);
        Assert.NotNull(state.ScreenSpaceReflection);
        Assert.True(state.ScreenSpaceReflection!.Value.Enabled);
        Assert.Equal(48, state.ScreenSpaceReflection.Value.MaxRaySteps);
        Assert.Equal(0.55f, state.ScreenSpaceReflection.Value.MinSmoothness!.Value, precision: 4);
        Assert.NotNull(state.MicroShadows);
        Assert.True(state.MicroShadows!.Value.Enable);
        Assert.Equal(0.65f, state.MicroShadows.Value.Opacity!.Value, precision: 4);
        Assert.NotNull(state.GlobalIllumination);
        Assert.True(state.GlobalIllumination!.Value.Enable);
        Assert.Equal(64, state.GlobalIllumination.Value.RaySteps);
        Assert.True(state.GlobalIllumination.Value.FullResolution);
        AssertVec3Equal(new NumericsVector3(0.8f, 0.5f, 0.25f), state.ColorAdjustments.ColorFilter);

        var blendedStack = new Scene3DHdrpVolumeStack(
            data.HdrpVolumes!.Volumes[0],
            [
                new Scene3DHdrpVolume(true, Priority: 10f, Weight: 0.5f, BlendDistance: 0f, Layer: 0)
                {
                    WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 0f, Tint: 8f),
                    MicroShadows = new Scene3DHdrpMicroShadowsOverride(Enable: true, Opacity: 0.25f)
                }
            ]);
        var blended = HdrpVolumeSettings.Evaluate(blendedStack, NumericsVector3.Zero);
        Assert.Equal(12f, blended.WhiteBalance!.Value.Temperature, precision: 4);
        Assert.Equal(-2f, blended.WhiteBalance.Value.Tint, precision: 4);
        Assert.Equal(0.45f, blended.MicroShadows!.Value.Opacity!.Value, precision: 4);
    }

    [Fact]
    public void HdrpCustomPasses_SortDeterministicallyTrackOutcomesAndTraceDivergences()
    {
        var (file, bw) = CreateSyntheticFile("level0", 2022, 3, 50);
        AddMonoScript(file, 10, "CustomPassVolume", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        AddGameObjectAndTransform(file, 100, 101, "CustomPassLate", isActive: true, layer: 0, components: [101, 102]);
        AddGameObjectAndTransform(file, 110, 111, "CustomPassEarly", isActive: true, layer: 0, components: [111, 112]);

        AddCustomPassVolumeWithTypeTree(file, bw, 102, 100, 10, "VolumeBeforePost",
            injectionPoint: (int)HdrpCustomPassInjectionPoint.BeforePostProcess,
            fadeRadius: 4f,
            entries:
            [
                (1L, "FullScreenCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime", "ScreenTint", true, 500L, 1, uint.MaxValue, "CustomTintPass"),
                (2L, "FullScreenCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime", "MissingMatPass", true, 0L, 0, uint.MaxValue, ""),
                (3L, "GameCustomOutlinePass", "Assembly-CSharp", "CustomOutline", true, 0L, 0, uint.MaxValue, "")
            ]);

        AddCustomPassVolumeWithTypeTree(file, bw, 112, 110, 10, "VolumeBeforeTransparent",
            injectionPoint: (int)HdrpCustomPassInjectionPoint.BeforeTransparent,
            fadeRadius: 2f,
            entries:
            [
                (4L, "DrawRenderersCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime", "DrawSpecial", true, 0L, 0, 0x15u, ""),
                (5L, "FullScreenCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime", "DisabledTint", false, 500L, 0, uint.MaxValue, "")
            ]);

        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        FinalizeSyntheticFile(file, bw);

        var passes = SceneCameraReader.ReadHdrpCustomPasses(
            [file], resolveDiskPath: null, file.assetsManager.TypeTreeStore, CancellationToken.None,
            resolveAssetRef: static (_, _, pathId) => pathId > 0 ? new Scene3DAssetRef("level0", pathId) : Scene3DAssetRef.Empty);

        Assert.Equal(5, passes.Count);
        Assert.Equal(
            ["DrawSpecial", "DisabledTint", "ScreenTint", "MissingMatPass", "CustomOutline"],
            passes.Select(static p => p.Name).ToArray());

        Assert.Equal(Scene3DRendererFeatureSupportKind.Supported, passes[0].SupportKind);
        Assert.Equal(0x15u, passes[0].LayerMask);
        Assert.Equal(Scene3DRendererFeatureSupportKind.Disabled, passes[1].SupportKind);
        Assert.Equal(Scene3DRendererFeatureSupportKind.Supported, passes[2].SupportKind);
        Assert.Equal(1, passes[2].FullScreenPassIndex);
        Assert.Equal(500L, passes[2].FullScreenMaterial.PathId);
        Assert.Equal("CustomTintPass", passes[2].MaterialPassName);
        Assert.Equal(Scene3DRendererFeatureSupportKind.MissingResource, passes[3].SupportKind);
        Assert.Equal(Scene3DRendererFeatureSupportKind.UnavailableCustomLogic, passes[4].SupportKind);
        Assert.Equal("Assembly-CSharp", passes[4].AssemblyName);

        var tracker = new Scene3DShaderOutcomeTracker();
        tracker.RecordHdrpCustomPasses(passes);
        var diagnostics = tracker.GetSessionDiagnostics();
        Assert.Contains(diagnostics, static d => d.Category == "unavailable-custom-pass" && d.Message.Contains("CustomOutline", StringComparison.Ordinal));
        Assert.Contains(diagnostics, static d => d.Category == "missing-custom-pass-resource" && d.Message.Contains("MissingMatPass", StringComparison.Ordinal));

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpCustomPasses = passes
        };
        Assert.Single(env.GetUnavailableHdrpCustomPasses());

        var legacyReport = new RendererPipelineTraceReport("Direct3D11", false, "HDRP", 0, 0, [])
        {
            HdrpCustomPasses = passes
        };
        Assert.Equal("CustomOutline", Assert.Single(legacyReport.UnavailableCustomFeatures).Name);

        var traceWithOverload = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Direct3D11, "Synthetic", isSoftwareBackend: true,
            sceneLighting: Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, NumericsVector3.Zero),
            enableShadows: false, enableSkybox: false, enableFog: false,
            unifiedMode: true, captureHdrPixels: false,
            hdrpCustomPasses: passes,
            renderPipeline: PlayerRenderPipelineSettings.HighDefinition);
        var unavailable = Assert.Single(traceWithOverload.UnavailableCustomFeatures);
        Assert.Equal("CustomOutline", unavailable.Name);
        var compositionStage = traceWithOverload.Stages.Single(static s => s.Stage == RendererPipelineStageKind.Composition);
        Assert.Contains(compositionStage.KnownDivergences, static d => d.Contains("CustomOutline", StringComparison.Ordinal));

        var traceLegacyOverload = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Direct3D11, "Synthetic", isSoftwareBackend: true,
            sceneLighting: Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, NumericsVector3.Zero),
            enableShadows: false, enableSkybox: false, enableFog: false,
            unifiedMode: true, captureHdrPixels: false,
            renderPipeline: PlayerRenderPipelineSettings.HighDefinition);
        Assert.Equal("CustomOutline", Assert.Single(traceLegacyOverload.UnavailableCustomFeatures).Name);
    }

    [Fact]
    public void MultiCameraHdrpIsolation_ProducesDistinctSignaturesHashesAndFrameSettings()
    {
        var globalFrame = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0, HdrpGeneration: 14);
        var overrideFrame = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4, HdrpGeneration: 17);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = globalFrame
        };

        var camA = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "CameraA", NumericsVector3.Zero, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
            0.1f, 100f, 60f, null, uint.MaxValue, true, true, false,
            new Scene3DPhysicalLens(35f, new NumericsVector2(36f, 24f), NumericsVector2.Zero, 0)
            {
                Iso = 200,
                ShutterSpeed = 0.005f,
                Aperture = 4f,
                HasPhysicalExposure = true
            },
            null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Sky, NumericsVector4.Zero, VolumeLayerMask: 1u, CustomRenderingSettings: true)
            {
                FrameSettingsOverride = overrideFrame,
                StopNaNs = true,
                AntialiasingMode = 2,
                Dithering = true,
                ClearDepth = true
            }
        };

        var camB = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "CameraB", NumericsVector3.Zero, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
            0.1f, 100f, 60f, null, uint.MaxValue, true, false, false,
            new Scene3DPhysicalLens(35f, new NumericsVector2(36f, 24f), NumericsVector2.Zero, 0)
            {
                Iso = 200,
                ShutterSpeed = 0.005f,
                Aperture = 16f,
                HasPhysicalExposure = true
            },
            null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color, new NumericsVector4(0.1f, 0.2f, 0.3f, 1f), VolumeLayerMask: 4u, CustomRenderingSettings: false)
            {
                FrameSettingsOverride = null,
                StopNaNs = false,
                AntialiasingMode = 0,
                Dithering = false,
                ClearDepth = false
            }
        };

        Assert.Equal(overrideFrame, env.ResolveHdrpFrameSettingsForCamera(camA));
        Assert.Equal(globalFrame, env.ResolveHdrpFrameSettingsForCamera(camB));

        string sigA = env.ComputeEffectivePipelineSignature(camA);
        string sigB = env.ComputeEffectivePipelineSignature(camB);
        Assert.NotEqual(sigA, sigB);

        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(
            MaterialPbrApproximationResolver.ResolveFromMergedProperties("Mat", "HDRP/Lit", new(), new(), new(), new(), new(), 2000));
        var lightingA = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, NumericsVector3.Zero) with { Camera = camA };
        var lightingB = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, NumericsVector3.Zero) with { Camera = camB };
        var reqA = new Scene3DShaderViewRequest(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero, 128, 128, snapshot, [], EffectiveLighting: lightingA);
        var reqB = new Scene3DShaderViewRequest(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero, 128, 128, snapshot, [], EffectiveLighting: lightingB);
        Assert.NotEqual(
            SceneFrameBuilder.ComputeRenderSignature(reqA, Scene3DDisplayMode.LitPbr, []),
            SceneFrameBuilder.ComputeRenderSignature(reqB, Scene3DDisplayMode.LitPbr, []));

        var reqBModifiedFrame = reqB with
        {
            EffectiveLighting = lightingB with
            {
                Camera = camB with { Hdrp = camB.Hdrp!.Value with { FrameSettingsOverride = overrideFrame } }
            }
        };
        Assert.NotEqual(
            SceneFrameBuilder.ComputeRenderSignature(reqB, Scene3DDisplayMode.LitPbr, []),
            SceneFrameBuilder.ComputeRenderSignature(reqBModifiedFrame, Scene3DDisplayMode.LitPbr, []));
    }

    [Fact]
    public void LiveGpu_NoBlackMetalsAmbientIblFallback_AndForwardOnlyProbeOutsideContainsEye()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var ambientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount];
        ambientProbeSh[0] = 2.5f;
        ambientProbeSh[9] = 2.5f;
        ambientProbeSh[18] = 2.5f;

        var envZeroAmbient = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 4,
            AmbientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount]
        };
        var envWithAmbient = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 4,
            AmbientProbeSh = ambientProbeSh
        };

        var metalMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.95f, 0.95f, 0.95f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 1f,
            Smoothness: 0.85f,
            IsDoubleSided: true);

        var cyanProbeCube = SoftUniformDefaults.CreateSolidCube([0, 220, 255, 255]);
        var outsideProbeEntry = new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: NumericsVector3.Zero,
            BoxMinUnity: new NumericsVector3(-0.75f, -0.75f, -0.75f),
            BoxMaxUnity: new NumericsVector3(0.75f, 0.75f, 0.75f),
            Intensity: 4f,
            BlendDistance: 0f,
            BoxProjection: false,
            Importance: 10,
            IsHdr: false,
            Cubemap: cyanProbeCube,
            SourceFormat: TextureFormat.RGBA32)
        {
            IsHdrpProbe = true,
            LightLayerMask = uint.MaxValue,
            SourceProbeInfo = new Scene3DReflectionProbeInfo(
                "OutsideProbe",
                WorldPositionRH: NumericsVector3.Zero,
                BoxSize: new NumericsVector3(1.5f, 1.5f, 1.5f),
                BoxOffsetRH: NumericsVector3.Zero,
                Intensity: 4f,
                BlendDistance: 0f,
                BoxProjection: false,
                Importance: 10,
                IsHdr: false,
                Mode: 1,
                IsEnabled: true,
                BakedTexture: Scene3DAssetRef.Empty,
                CustomBakedTexture: Scene3DAssetRef.Empty)
            {
                IsHdrpProbe = true,
                ProbeType = 0,
                LightLayerMask = uint.MaxValue,
                ProbeWeight = 1f
            }
        };

        var forwardOnlyProbeMat = BuildHdrpForwardScene(
            "HDRP/ForwardOnlyProbeSample",
            "ForwardOnly",
            HdrpTestDxbc.BuildCubeSamplePsStage(),
            cameraTextures: null,
            transparent: false,
            textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["unity_SpecCube0"] = SoftUniformDefaults.CreateSolidCube([0, 0, 0, 255])
            });
        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: true))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.SetFallbackMaterial(1, metalMat);
            renderer.AddMaterial(2, forwardOnlyProbeMat);

            Scene3DShaderDraw[] metalDraw = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.4f, 1.4f, 1f), 5f, IsFallbackPbr: true)];
            var darkPixels = renderer.Render(
                metalDraw, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envZeroAmbient, eye), near, far).RgbaPixels;
            var ambientPixels = renderer.Render(
                metalDraw, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envWithAmbient, eye), near, far).RgbaPixels;

            var darkCenter = ReadPixel(darkPixels, size, cx, cy);
            var ambCenter = ReadPixel(ambientPixels, size, cx, cy);
            double darkLuma = 0.2126 * darkCenter.R + 0.7152 * darkCenter.G + 0.0722 * darkCenter.B;
            double ambLuma = 0.2126 * ambCenter.R + 0.7152 * ambCenter.G + 0.0722 * ambCenter.B;
            Assert.True(ambLuma > 20.0 && ambLuma > darkLuma + 15.0,
                $"[{backend}] Metallic HDRP surface with RenderSettings ambient IBL fallback must not render black; dark={darkCenter}, ambient={ambCenter}.");

            renderer.SetReflectionProbes([outsideProbeEntry]);
            Scene3DShaderDraw[] probeDraw = [new(0, 2, 1, NumericsMatrix4x4.CreateScale(1.4f, 1.4f, 1f), 5f)];
            var probePixels = renderer.Render(
                probeDraw, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envZeroAmbient, eye), near, far).RgbaPixels;
            var probeCenter = ReadPixel(probePixels, size, cx, cy);
            Assert.True(probeCenter.B > 60 && probeCenter.G > 50 && probeCenter.B > probeCenter.R + 40,
                $"[{backend}] ForwardOnly HDRP shader must bind highest-ranked visible probe even outside ContainsEye; got={probeCenter}.");

            _output.WriteLine($"[{backend}] IBL/ForwardOnly OK: dark={darkCenter}, ambient={ambCenter}, probe={probeCenter}");
        }
    }

    [Fact]
    public void LiveGpu_EmissivePreExposure_WeightZeroStaysBrightUnderDaylightEv100_13()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, FixedExposure: 13f)),
                [])
        };

        var emissiveWeight0 = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new NumericsVector4(1.5f, 0.8f, 0.2f, 1f),
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Smoothness: 0f,
            IsDoubleSided: true)
        {
            EmissiveExposureWeight = 0f
        };
        var emissiveWeight1 = emissiveWeight0 with { EmissiveExposureWeight = 1f };

        var leftWorld = NumericsMatrix4x4.CreateScale(0.75f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.0f, 0f, 0f);
        var rightWorld = NumericsMatrix4x4.CreateScale(0.75f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(1.0f, 0f, 0f);
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, leftWorld, 5f, IsFallbackPbr: true),
            new(1, 2, 1, rightWorld, 5f, IsFallbackPbr: true)
        ];

        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-1.0f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(1.0f, 0f, 0f), view, projection, size, size);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);

        foreach (var backend in GetAvailableBackends(includeOpenGl: true))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.SetFallbackMaterial(1, emissiveWeight0);
            renderer.SetFallbackMaterial(2, emissiveWeight1);

            var pixels = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
            var leftPx = ReadPixel(pixels, size, lx, ly);
            var rightPx = ReadPixel(pixels, size, rx, ry);

            Assert.True(leftPx.R > 120 && leftPx.G > 80,
                $"[{backend}] _EmissiveExposureWeight=0 must stay visibly bright under EV100=13; got={leftPx}.");
            Assert.True(rightPx.R <= 15 && rightPx.G <= 15 && rightPx.B <= 15,
                $"[{backend}] _EmissiveExposureWeight=1 must scale down with EV100=13 exposure; got={rightPx}.");

            _output.WriteLine($"[{backend}] EmissivePreExposure OK: weight0={leftPx}, weight1={rightPx}");
        }
    }

    [Fact]
    public void LiveGpu_MixedLightLayersDeferred_PureDeferredSsao_CharlieLutAndShadowLayout()
    {
        var charlieLut = HdrpDeferredLighting.PreintegratedCharlieFgd;
        Assert.Equal(64, charlieLut.Width);
        Assert.Equal(64, charlieLut.Height);
        Assert.Equal(PreviewTextureFormat.Rgba16Float, charlieLut.Format);
        var halfPixels = MemoryMarshal.Cast<byte, Half>(charlieLut.Pixels);
        Assert.Equal(64 * 64 * 4, halfPixels.Length);
        int nonZeroSamples = 0;
        for (int i = 0; i < halfPixels.Length; i += 4)
        {
            float c = (float)halfPixels[i];
            float a = (float)halfPixels[i + 1];
            float d = (float)halfPixels[i + 2];
            Assert.True(float.IsFinite(c) && float.IsFinite(a) && float.IsFinite(d));
            if (c > 1e-3f || a > 1e-3f) nonZeroSamples++;
        }
        Assert.True(nonZeroSamples > 1000);

        byte[] deferredDxbc = HdrpDeferredLighting.SceneFragment.Value.Bytecode;
        Assert.True(deferredDxbc.Length >= 36);
        Assert.Equal("DXBC", Encoding.ASCII.GetString(deferredDxbc, 0, 4));
        Span<byte> computedChecksum = stackalloc byte[16];
        UrpRenderPipelineProvider.ComputeDxbcChecksum(deferredDxbc, computedChecksum);
        Assert.True(deferredDxbc.AsSpan(4, 16).SequenceEqual(computedChecksum), "HdrpDeferredSceneLighting.dxbc internal DXBC checksum mismatch.");
        Assert.Equal("1B41B2C8B3A1DF9516B5870B0CACCD17", Convert.ToHexString(computedChecksum));
        Assert.Equal("E2FA2C7F7644B1ACD7FBA354371D2142", Convert.ToHexString(System.Security.Cryptography.MD5.HashData(deferredDxbc)));

        var shadowBytes = new byte[HdrpRenderPipelineProvider.HdShadowDataStride];
        shadowBytes.AsSpan().Fill(0xCC);
        var filterParams = new NumericsVector4(0.125f, 0.25f, 0.5f, 1.0f);
        HdrpRenderPipelineProvider.WriteHdShadowData(
            shadowBytes,
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            NumericsVector3.Zero, NumericsVector4.One, NumericsVector2.Zero,
            worldTexelSize: 0.05f, normalBias: 0.5f, shadowMapSize: new NumericsVector2(512f, 512f),
            shadowFilterParams0: filterParams);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(shadowBytes.AsSpan(104)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(shadowBytes.AsSpan(108)));
        Assert.Equal(filterParams, MemoryMarshal.Read<NumericsVector4>(shadowBytes.AsSpan(112)));

        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var layeredRedMat = BuildHdrpDeferredMaterial(
            "HDRP/SyntheticLayeredRed",
            lightLayers: true,
            new NumericsVector4(0.9f, 0.05f, 0.05f, 1f),
            new NumericsVector4(0.5f, 0.5f, 0.5f, 0.4f),
            new NumericsVector4(0.04f, 0.04f, 0.04f, 0f),
            new NumericsVector4(0.75f, 0.05f, 0.05f, 0f),
            new NumericsVector4(0f, 0f, 0f, 1f / 255f));
        var unlayeredBlueMat = BuildHdrpDeferredMaterial(
            "HDRP/SyntheticUnlayeredBlue",
            lightLayers: false,
            new NumericsVector4(0.05f, 0.1f, 0.95f, 1f),
            new NumericsVector4(0.5f, 0.5f, 0.5f, 0.4f),
            new NumericsVector4(0.04f, 0.04f, 0.04f, 0f),
            new NumericsVector4(0.05f, 0.12f, 0.8f, 0f));

        var leftWorld = NumericsMatrix4x4.CreateScale(0.75f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.0f, 0f, 0f);
        var rightWorld = NumericsMatrix4x4.CreateScale(0.75f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(1.0f, 0f, 0f);
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, leftWorld, 5f, RenderingLayerMask: 1u),
            new(1, 2, 1, rightWorld, 5f, RenderingLayerMask: 1u)
        ];

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: false, DecalBufferCount: 0, HdrpGeneration: 14),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f),
                    AmbientOcclusion: new Scene3DHdrpAoOverride(Intensity: 1.0f, Radius: 2.0f)),
                [])
        };
        var sun = new Scene3DLightInfo(
            "Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f),
            NumericsVector3.One, 2f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            RenderingLayerMask: 1u, IsSun: true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, env, eye);

        var (lx, ly) = ProjectWorldToPixel(new NumericsVector3(-1.0f, 0f, 0f), view, projection, size, size);
        var (rx, ry) = ProjectWorldToPixel(new NumericsVector3(1.0f, 0f, 0f), view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.AddMaterial(1, layeredRedMat);
            renderer.AddMaterial(2, unlayeredBlueMat);

            var pixels = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
            var leftPx = ReadPixel(pixels, size, lx, ly);
            var rightPx = ReadPixel(pixels, size, rx, ry);

            Assert.True(leftPx.R > 120 && leftPx.R > leftPx.B + 80,
                $"[{backend}] LightLayers=true HDRP deferred partition must render red quad intact; got={leftPx}.");
            Assert.True(rightPx.B > 120 && rightPx.B > rightPx.R + 80,
                $"[{backend}] LightLayers=false HDRP deferred partition must render blue quad intact; got={rightPx}.");

            _output.WriteLine($"[{backend}] MixedLightLayersDeferred+SSAO OK: layeredRed={leftPx}, unlayeredBlue={rightPx}");
        }
    }

    [Fact]
    public void LiveGpu_ColorPyramidDepthPyramidRefractiveSample_AndBeforePostProcessCustomPass()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var opaqueBackdropMat = BuildHdrpForwardScene(
            "HDRP/OpaqueGreenBackdrop",
            "ForwardOnly",
            HdrpTestDxbc.BuildSolidColorStage(new NumericsVector4(0.05f, 0.85f, 0.12f, 1f)),
            cameraTextures: null,
            transparent: false);

        var refractiveMat = BuildHdrpForwardScene(
            "HDRP/RefractiveColorPyramidSample",
            "ForwardOnly",
            HdrpTestDxbc.BuildColorPyramidSamplePsStage(),
            cameraTextures: new HashSet<string>(StringComparer.Ordinal) { "_ColorPyramidTexture" },
            transparent: true);

        var customPassBlueMat = BuildHdrpForwardScene(
            "HDRP/FullScreenBlueCustomPass",
            "ForwardOnly",
            HdrpTestDxbc.BuildSolidColorStage(new NumericsVector4(0.04f, 0.12f, 0.9f, 1f)),
            cameraTextures: null,
            transparent: false,
            geometry: ShaderPreviewGeometry.ScreenQuad);

        var backdropWorld = NumericsMatrix4x4.CreateScale(1.8f, 1.8f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, -0.5f);
        var glassWorld = NumericsMatrix4x4.CreateScale(0.7f, 0.7f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.25f);
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, backdropWorld, 5.5f),
            new(1, 2, 1, glassWorld, 4.75f)
        ];

        var envNoCustomPass = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0, HdrpGeneration: 14),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f)),
                [])
        };
        var envWithCustomPass = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = envNoCustomPass.HdrpSettings,
            HdrpVolumes = envNoCustomPass.HdrpVolumes,
            HdrpCustomPasses =
            [
                new Scene3DHdrpCustomPassDescriptor(
                    "BlueBeforePost", "FullScreenCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime",
                    (int)HdrpCustomPassInjectionPoint.BeforePostProcess, 0, true,
                    Scene3DRendererFeatureSupportKind.Supported, "Blue fullscreen pass")
            ]
        };

        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.AddMaterial(1, opaqueBackdropMat);
            renderer.AddMaterial(2, refractiveMat);

            var beforePixels = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envNoCustomPass, eye), near, far).RgbaPixels;
            var refractedCenter = ReadPixel(beforePixels, size, cx, cy);
            Assert.True(refractedCenter.G > 140 && refractedCenter.G > refractedCenter.R + 70 && refractedCenter.G > refractedCenter.B + 70,
                $"[{backend}] Transparent HDRP shader sampling _ColorPyramidTexture must sample real green opaque backdrop; got={refractedCenter}.");

            renderer.SetHdrpCustomPassMaterial((int)HdrpCustomPassInjectionPoint.BeforePostProcess, 0, customPassBlueMat);
            var afterPixels = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                Scene3DSceneBuilder.ComputeEffectiveLighting([], true, envWithCustomPass, eye), near, far).RgbaPixels;
            var customCenter = ReadPixel(afterPixels, size, cx, cy);
            Assert.True(customCenter.B > refractedCenter.B + 40 && customCenter.B > customCenter.R + 80,
                $"[{backend}] FullScreenCustomPass at BeforePostProcess must visibly transform frame toward blue; before={refractedCenter}, after={customCenter}.");

            renderer.ClearHdrpCustomPassMaterials();
            _output.WriteLine($"[{backend}] ColorPyramid+CustomPass OK: refracted={refractedCenter}, afterCustomPass={customCenter}");
        }
    }

    [Fact]
    public void LiveGpu_PerCameraExposureAndClearColorMode_ShiftsLuminanceAndBackground()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.UsePhysicalCamera)),
                [])
        };

        var brightSun = new Scene3DLightInfo(
            "DaySun", LightType.Directional, new NumericsVector3(0f, 0f, -1f),
            NumericsVector3.One, 8000f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            IsSun: true);

        var camBright = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "BrightCam", eye, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
            near, far, 60f, null, uint.MaxValue, true, true, false,
            new Scene3DPhysicalLens(35f, new NumericsVector2(36f, 24f), NumericsVector2.Zero, 0)
            {
                Iso = 200,
                ShutterSpeed = 0.005f,
                Aperture = 4f,
                HasPhysicalExposure = true
            },
            null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color, new NumericsVector4(100f, 100f, 100f, 1f), VolumeLayerMask: uint.MaxValue)
        };

        var camDark = camBright with
        {
            Name = "DarkCam",
            Lens = camBright.Lens! with { Aperture = 16f },
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color, new NumericsVector4(30000f, 500f, 30000f, 1f), VolumeLayerMask: uint.MaxValue)
        };

        var whiteMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.8f, 0.8f, 0.8f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f), 5f, IsFallbackPbr: true)];

        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);
        var (bx, by) = ProjectWorldToPixel(new NumericsVector3(-1.9f, 1.9f, 0f), view, projection, size, size);
        var baseLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([brightSun], true, env, eye);

        foreach (var backend in GetAvailableBackends(includeOpenGl: true))
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddUnitQuadMesh(renderer, 1);
            renderer.SetFallbackMaterial(1, whiteMat);

            var brightFrame = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                baseLighting with { Camera = camBright }, near, far).RgbaPixels;
            var darkFrame = renderer.Render(
                draws, view, projection, eye, size, size, 0f, CancellationToken.None, options,
                baseLighting with { Camera = camDark }, near, far).RgbaPixels;

            var brightCenter = ReadPixel(brightFrame, size, cx, cy);
            var darkCenter = ReadPixel(darkFrame, size, cx, cy);
            double brightLuma = 0.2126 * brightCenter.R + 0.7152 * brightCenter.G + 0.0722 * brightCenter.B;
            double darkLuma = 0.2126 * darkCenter.R + 0.7152 * darkCenter.G + 0.0722 * darkCenter.B;

            Assert.True(brightLuma > darkLuma + 40.0,
                $"[{backend}] Physical camera Aperture=4 must render noticeably brighter than Aperture=16; bright={brightCenter}, dark={darkCenter}.");

            var brightBg = ReadPixel(brightFrame, size, bx, by);
            var darkBg = ReadPixel(darkFrame, size, bx, by);
            Assert.True(darkBg.R > darkBg.G + 20 && darkBg.B > darkBg.G + 20 && darkBg.R > brightBg.R + 10,
                $"[{backend}] Camera ClearColorMode.Color must apply per-camera background HDR color; brightBg={brightBg}, darkBg={darkBg}.");

            _output.WriteLine($"[{backend}] PerCameraExposure OK: bright={brightCenter} (bg={brightBg}), dark={darkCenter} (bg={darkBg})");
        }
    }

    [Fact]
    public void EmissiveColorLdr_ConvertsSrgbToLinearBeforeScaling()
    {
        var floats = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["_UseEmissiveIntensity"] = 1f,
            ["_EmissiveIntensity"] = 100f
        };
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["_EmissiveColorLDR"] = new(0.5f, 0.5f, 0.5f, 1f)
        };
        var mat = CreateSyntheticMaterial([], floats, colors, [], []);
        var surface = MaterialPbrApproximationResolver.Resolve(mat, "HDRP/Lit");
        float expected = ShaderPreviewRenderer.SrgbToLinearChannel(0.5f) * 100f;
        Assert.InRange(expected, 20f, 23f);
        Assert.Equal(expected, surface.EmissionColor.X, precision: 2);
        Assert.Equal(expected, surface.EmissionColor.Y, precision: 2);
        Assert.Equal(expected, surface.EmissionColor.Z, precision: 2);
    }

    [Fact]
    public void Light_HasSerializedLightUnit_DistinguishesUnity6000ZeroUnitFromUninitialized()
    {
        var uninit = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        Assert.False(uninit.HasSerializedLightUnit);

        var (file, bw) = CreateSyntheticFile("level0", 6000, 0, 85);
        var nodes = new List<TypeTreeNode>
        {
            Node("Light", "Base", 0, false, -1),
            Node("PPtr<GameObject>", "m_GameObject", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("UInt8", "m_Enabled", 1, true, 1),
            Node("int", "m_LightUnit", 1, false, 4),
            Node("float", "m_LuxAtDistance", 1, false, 4),
            Node("UInt8", "m_EnableSpotReflector", 1, true, 1)
        };
        AddTypeTreeObject(file, bw, 42, ClassIDType.Light, nodes, w =>
        {
            WritePPtr(w, 0, 0);
            WriteAlignedBool(w, true);
            w.Write(0);
            w.Write(0f);
            WriteAlignedBool(w, true);
        });
        FinalizeSyntheticFile(file, bw);

        var info = file.ObjectInfoDic[42];
        var parsed = new Light(new ObjectReader(file.reader, file, info));
        Assert.True(parsed.HasSerializedLightUnit);
        Assert.Equal(0, parsed.m_LightUnit);
        Assert.Equal(0f, parsed.m_LuxAtDistance);
        Assert.True(parsed.m_EnableSpotReflector);
    }

    [Fact]
    public void DiffusionProfileHash_ChildFloatOverridesParentInt()
    {
        var (file, _) = CreateSyntheticFile("level0", 2022, 3, 50);
        var parent = CreateSyntheticMaterial(
            ["_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"],
            new Dictionary<string, float>(StringComparer.Ordinal) { ["_MaterialID"] = 0f },
            [],
            new Dictionary<string, int>(StringComparer.Ordinal) { ["_DiffusionProfileHash"] = unchecked((int)0x55AA55AA) },
            []);
        parent.assetsFile = file;
        parent.m_PathID = 10L;
        file.Objects.Add(parent);
        file.ObjectsDic[10L] = parent;

        const uint childHash = 0x40400000u;
        var child = CreateSyntheticMaterial(
            ["_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"],
            new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["_MaterialID"] = 0f,
                ["_DiffusionProfileHash"] = BitConverter.UInt32BitsToSingle(childHash)
            },
            [],
            [],
            []);
        child.assetsFile = file;
        child.m_Parent = new PPtr<Material>(0, 10L, file);

        var surface = MaterialPbrApproximationResolver.Resolve(child, "HDRP/Lit");
        Assert.Equal(childHash, surface.HdrpLit!.DiffusionProfileHash);
    }

    [Fact]
    public void SqliteSceneCacheV37_RoundTripsAllHdrpCameraLightExposureDiffusionVolumeAndCustomPassFields()
    {
        Assert.Equal(43, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

        var camOverrideFrame = new Scene3DHdrpFrameSettings(
            LightLayers: true, Decals: true, DecalBufferCount: 4, DecalSurfaceGradient: true,
            HighPrecisionDecalNormal: true, DecalLayers: true, DecalDrawDistance: 321f,
            HdrpGeneration: 17, SubsurfaceSampleBudget: 14, SupportedLitShaderMode: 1);
        var camera = new Scene3DCameraInfo(
            new Scene3DAssetRef("level0", 77L), "HdrpCam", NumericsVector3.UnitZ, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
            0.2f, 250f, 55f, null, uint.MaxValue, true, true, false,
            new Scene3DPhysicalLens(50f, new NumericsVector2(36f, 24f), new NumericsVector2(0.1f, -0.05f), 1)
            {
                Iso = 400,
                ShutterSpeed = 0.004f,
                Aperture = 5.6f,
                HasPhysicalExposure = true
            },
            null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color, new NumericsVector4(1f, 2f, 3f, 1f), VolumeLayerMask: 9u,
                ProbeLayerMask: 7u, SubsurfaceSampleBudget: 14, SupportedLitShaderMode: 1, CameraLitShaderMode: 1, CustomRenderingSettings: true)
            {
                FrameSettingsOverride = camOverrideFrame,
                StopNaNs = true,
                AntialiasingMode = 2,
                Dithering = true,
                ClearDepth = false
            }
        };

        var light = new Scene3DLightInfo(
            "PhotometricSpot", LightType.Spot, NumericsVector3.UnitY, new NumericsVector3(1f, 0.9f, 0.8f),
            450f, 25f, true, DirectionRH: -NumericsVector3.UnitY, SpotAngle: 42f,
            UseColorTemperature: true, ColorTemperature: 3200f)
        {
            LightUnit = 2,
            LuxAtDistance = 4.5f,
            EnableSpotReflector = true,
            InteractsWithSky = false
        };

        var diffProfile = new Scene3DHdrpDiffusionProfile(
            0x2468ACE0u, new NumericsVector3(0.9f, 0.4f, 0.2f), 1.5f,
            new NumericsVector3(0.8f, 0.3f, 0.1f), new NumericsVector2(0.02f, 0.6f),
            WorldScale: 1.25f, Ior: 1.44f, TransmissionMode: 1u, TexturingMode: 0u)
        {
            SmoothnessMultiplierA = 0.8f,
            SmoothnessMultiplierB = 1.2f,
            LobeMix = 0.4f,
            DiffuseShadingPower = 1.75f,
            BorderAttenuationColor = new NumericsVector3(0.7f, 0.25f, 0.15f)
        };

        var volume = new Scene3DHdrpVolume(
            true, 3f, 1f, 0f, 0,
            Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.CurveMapping, Compensation: 0.5f, LimitMin: -2f, LimitMax: 14f)
            {
                CurveMap = [new(0f, 1f), new(8f, 9f)],
                LimitMinCurveMap = [new(0f, -1f), new(8f, 2f)],
                LimitMaxCurveMap = [new(0f, 10f), new(8f, 12f)]
            })
        {
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 15f, Tint: -6f),
            LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                new NumericsVector4(1.02f, 1f, 0.98f, 0.05f),
                new NumericsVector4(1f, 1.05f, 1f, 0f),
                new NumericsVector4(1.1f, 1.05f, 0.95f, 0.1f)),
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                new NumericsVector4(0.9f, 0.95f, 1f, 0f),
                new NumericsVector4(1f, 1f, 1f, 0f),
                new NumericsVector4(1.1f, 1f, 0.9f, 0f),
                0.05f, 0.35f, 0.6f, 0.95f),
            ScreenSpaceReflection = new Scene3DHdrpSsrOverride(true, 1, 0.6f, 0.75f, 48, 0.2f, 0.05f),
            MicroShadows = new Scene3DHdrpMicroShadowsOverride(true, 0.7f),
            GlobalIllumination = new Scene3DHdrpGlobalIlluminationOverride(true, 64, 40f, 0.2f, true)
        };

        var customPass = new Scene3DHdrpCustomPassDescriptor(
            "PassTint", "FullScreenCustomPass", "Unity.RenderPipelines.HighDefinition.Runtime",
            (int)HdrpCustomPassInjectionPoint.BeforePostProcess, 2, true,
            Scene3DRendererFeatureSupportKind.Supported, "Tint pass",
            new Scene3DAssetRef("level0", 900L), FullScreenPassIndex: 1, LayerMask: 0x3Fu, ClearFlags: 1, FadeRadius: 3.5f)
        {
            MaterialPassName = "CustomTintPass"
        };

        var emissiveItem = new Scene3DRenderItem
        {
            Name = "EmissiveWeightItem",
            ShaderName = "HDRP/Lit",
            EmissiveExposureWeight = 0.25f
        };
        var fabricLit = new HdrpLitMaterial
        {
            Feature = HdrpLitFeature.Standard,
            SpecializedKind = HdrpSpecializedSurfaceKind.Fabric,
            EmissiveExposureWeight = 0.35f,
            UseEmissiveIntensity = true,
            EmissiveIntensity = 420f,
            DetailAlbedoScale = 1.5f,
            SpecularColor = new NumericsVector4(0.4f, 0.5f, 0.6f, 1f)
        };
        var fabricItem = new Scene3DRenderItem
        {
            Name = "FabricHdrpLitItem",
            ShaderName = "HDRP/Fabric",
            HdrpLit = fabricLit
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "HdrpV37",
            BoundsMin = new NumericsVector3(-1f),
            BoundsMax = new NumericsVector3(1f),
            FocusBoundsMin = new NumericsVector3(-1f),
            FocusBoundsMax = new NumericsVector3(1f),
            Items = [emissiveItem, fabricItem],
            SceneLights = [light],
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                Cameras = [camera],
                HdrpVolumes = new Scene3DHdrpVolumeStack(volume, [], DiffusionProfiles: [diffProfile]),
                HdrpCustomPasses = [customPass]
            }
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "hdrp_v37");
        Assert.NotNull(restored?.Environment);

        Assert.Equal(2, restored!.Items.Count);
        Assert.Equal(0.25f, restored.Items[0].EmissiveExposureWeight, precision: 5);
        var rFabric = Assert.IsType<HdrpLitMaterial>(restored.Items[1].HdrpLit);
        Assert.Equal(HdrpSpecializedSurfaceKind.Fabric, rFabric.SpecializedKind);
        Assert.Equal(0.35f, rFabric.EmissiveExposureWeight, precision: 5);
        Assert.True(rFabric.UseEmissiveIntensity);
        Assert.Equal(420f, rFabric.EmissiveIntensity, precision: 3);
        Assert.Equal(1.5f, rFabric.DetailAlbedoScale, precision: 5);
        Assert.Equal(new NumericsVector4(0.4f, 0.5f, 0.6f, 1f), rFabric.SpecularColor);

        var rCam = Assert.Single(restored.Environment!.Cameras);
        Assert.Equal(400, rCam.Lens!.Iso);
        Assert.Equal(0.004f, rCam.Lens.ShutterSpeed, precision: 5);
        Assert.Equal(5.6f, rCam.Lens.Aperture, precision: 4);
        Assert.True(rCam.Lens.HasPhysicalExposure);
        Assert.Equal(camOverrideFrame, rCam.Hdrp!.Value.FrameSettingsOverride);
        Assert.False(rCam.Hdrp.Value.ClearDepth);
        Assert.True(rCam.Hdrp.Value.StopNaNs);
        Assert.Equal(2, rCam.Hdrp.Value.AntialiasingMode);
        Assert.True(rCam.Hdrp.Value.Dithering);

        var rLight = Assert.Single(restored.SceneLights);
        Assert.Equal(2, rLight.LightUnit);
        Assert.True(rLight.UseColorTemperature);
        Assert.Equal(3200f, rLight.ColorTemperature, precision: 3);
        Assert.Equal(4.5f, rLight.LuxAtDistance, precision: 4);
        Assert.True(rLight.EnableSpotReflector);
        Assert.False(rLight.InteractsWithSky);

        var rVol = restored.Environment.HdrpVolumes!.DefaultProfile!;
        Assert.Equal(2, rVol.Exposure!.CurveMap!.Count);
        Assert.Equal(9f, rVol.Exposure.CurveMap[1].Value, precision: 4);
        Assert.Equal(2f, rVol.Exposure.LimitMinCurveMap![1].Value, precision: 4);
        Assert.Equal(12f, rVol.Exposure.LimitMaxCurveMap![1].Value, precision: 4);
        Assert.Equal(15f, rVol.WhiteBalance!.Temperature!.Value, precision: 4);
        Assert.Equal(-6f, rVol.WhiteBalance.Tint!.Value, precision: 4);
        Assert.Equal(new NumericsVector4(1.02f, 1f, 0.98f, 0.05f), rVol.LiftGammaGain!.Lift!.Value);
        Assert.Equal(0.35f, rVol.ShadowsMidtonesHighlights!.ShadowsEnd!.Value, precision: 4);
        Assert.Equal(48, rVol.ScreenSpaceReflection!.Value.MaxRaySteps);
        Assert.Equal(0.7f, rVol.MicroShadows!.Value.Opacity!.Value, precision: 4);
        Assert.True(rVol.GlobalIllumination!.Value.FullResolution);

        var rDp = Assert.Single(restored.Environment.HdrpVolumes.DiffusionProfiles!);
        Assert.Equal(0.8f, rDp.SmoothnessMultiplierA, precision: 4);
        Assert.Equal(1.2f, rDp.SmoothnessMultiplierB, precision: 4);
        Assert.Equal(0.4f, rDp.LobeMix, precision: 4);
        Assert.Equal(1.75f, rDp.DiffuseShadingPower, precision: 4);
        AssertVec3Equal(new NumericsVector3(0.7f, 0.25f, 0.15f), rDp.BorderAttenuationColor, tolerance: 1e-4f);

        var rPass = Assert.Single(restored.Environment.HdrpCustomPasses!);
        Assert.Equal("CustomTintPass", rPass.MaterialPassName);
        Assert.Equal(900L, rPass.FullScreenMaterial.PathId);
        Assert.Equal(1, rPass.FullScreenPassIndex);
        Assert.Equal(0x3Fu, rPass.LayerMask);
        Assert.Equal(3.5f, rPass.FadeRadius, precision: 4);
    }

    [Fact]
    public void LiveGpu_CurveMappingAutoExposure_SingleCompensationAndDistinctCurveOffsets()
    {
        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 5f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };
        var sun = new Scene3DLightInfo(
            "Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f),
            NumericsVector3.One, 4f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            IsSun: true);
        var mat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.8f, 0.8f, 0.8f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(1.2f, 1.2f, 1f), 5f, IsFallbackPbr: true)];
        var (cx, cy) = ProjectWorldToPixel(NumericsVector3.Zero, view, projection, size, size);

        static Scene3DEnvironmentInfo MakeCurveEnv(float curveEv, float compensation) => new()
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(
                        Scene3DHdrpExposureMode.CurveMapping,
                        Compensation: compensation,
                        LimitMin: -6f,
                        LimitMax: 16f,
                        AdaptationMode: 0)
                    {
                        CurveMap = [new(-10f, curveEv), new(20f, curveEv)]
                    }),
                [])
        };

        foreach (var backend in GetAvailableBackends(includeOpenGl: false))
        {
            double RenderConvergedLuma(float curveEv, float compensation)
            {
                using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
                using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
                AddUnitQuadMesh(renderer, 1);
                renderer.SetFallbackMaterial(1, mat);
                var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, MakeCurveEnv(curveEv, compensation), eye);
                _ = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far);
                var converged = renderer.Render(draws, view, projection, eye, size, size, 0.016f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
                var px = ReadPixel(converged, size, cx, cy);
                return 0.2126 * px.R + 0.7152 * px.G + 0.0722 * px.B;
            }

            double lumaEv2 = RenderConvergedLuma(2f, 0f);
            double lumaEv6 = RenderConvergedLuma(6f, 0f);
            double lumaEv6Comp4 = RenderConvergedLuma(6f, 4f);

            Assert.True(lumaEv2 > lumaEv6 + 50.0,
                $"[{backend}] CurveMapping EV 2 must render brighter than EV 6; ev2={lumaEv2:0.##}, ev6={lumaEv6:0.##}.");
            Assert.True(Math.Abs(lumaEv6Comp4 - lumaEv2) <= 10.0 && lumaEv6Comp4 < 220.0,
                $"[{backend}] CurveMapping compensation must be subtracted once (EV6-Comp4 == EV2-Comp0); ev2={lumaEv2:0.##}, ev6Comp4={lumaEv6Comp4:0.##}.");

            _output.WriteLine($"[{backend}] CurveMapping OK: ev2={lumaEv2:0.##}, ev6={lumaEv6:0.##}, ev6Comp4={lumaEv6Comp4:0.##}");
        }
    }

    [Fact]
    public void LiveGpu_AlphaToMask_NonMsaaAndDepthOnly_MatchAcrossDesktopBackends()
    {
        const int size = 128;
        const float cutoffX = 64f;
        var expectedColor = new NumericsVector4(0.9f, 0.25f, 0.1f, 0.25f);
        byte expectedR = (byte)MathF.Round(expectedColor.X * 255f);
        byte expectedG = (byte)MathF.Round(expectedColor.Y * 255f);
        byte expectedB = (byte)MathF.Round(expectedColor.Z * 255f);

        var backends = GetAvailableBackends(includeOpenGl: true);
        var referenceBackend = OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.Vulkan;
        Assert.Equal(referenceBackend, backends[0]);
        Assert.Contains(ShaderPreviewBackendKind.Vulkan, backends);
        Assert.Contains(ShaderPreviewBackendKind.OpenGL, backends);

        var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
        var depthCutoutPs = HdrpTestDxbc.BuildCutoutDiscardPsStage(cutoffX, new NumericsVector4(0f, 0f, 0f, 0.2f));
        var colorCutoutPs = HdrpTestDxbc.BuildCutoutDiscardPsStage(cutoffX, expectedColor);

        byte[]? referencePixels = null;
        foreach (var backend in backends)
        {
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var contextScope = device.EnterContextScope();
            var colorTex = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                SampleCount: 1));
            var depthTex = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil,
                SampleCount: 1));
            var depthOnlyPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: depthCutoutPs,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.LEqual,
                    ZWrite = true,
                    AlphaToMask = true,
                    Blend = false,
                    ColorMask = 0
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0,
                Multisampled: false,
                DepthOnly: true));
            var colorPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: colorCutoutPs,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Equal,
                    ZWrite = false,
                    AlphaToMask = true,
                    Blend = false,
                    ColorMask = 0xF
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0,
                Multisampled: false,
                DepthOnly: false));

            device.ClearBindings();
            device.ClearColor(colorTex, new NumericsVector4(0f, 0f, 0f, 1f));
            device.ClearDepth(depthTex, 1f);

            device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: default,
                DepthTarget: depthTex,
                Pipeline: depthOnlyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: size,
                ViewportHeight: size));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.DrawVertices(3);

            device.ClearBindings();
            device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTex,
                DepthTarget: depthTex,
                Pipeline: colorPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: size,
                ViewportHeight: size));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.DrawVertices(3);

            var pixels = device.ReadPixels(colorTex, size, size, PreviewTextureFormat.Rgba8Unorm);

            int discardedCount = 0;
            int coloredCount = 0;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    var px = ReadPixel(pixels, size, x, y);
                    if (x < 60)
                    {
                        Assert.True(px.R == 0 && px.G == 0 && px.B == 0,
                            $"[{backend}] Discarded cutout region at ({x},{y}) must stay black; got={px}.");
                        discardedCount++;
                    }
                    else if (x >= 68)
                    {
                        Assert.True(
                            Math.Abs(px.R - expectedR) <= 2
                            && Math.Abs(px.G - expectedG) <= 2
                            && Math.Abs(px.B - expectedB) <= 2,
                            $"[{backend}] Non-MSAA DepthOnly/Color AlphaToMask cutout at ({x},{y}) must keep full coverage; expected~({expectedR},{expectedG},{expectedB}), got={px}.");
                        coloredCount++;
                    }
                }
            }

            Assert.True(discardedCount > 7000 && coloredCount > 7000,
                $"[{backend}] Unexpected cutout coverage counts: discarded={discardedCount}, colored={coloredCount}.");

            if (referencePixels == null)
            {
                referencePixels = pixels;
            }
            else
            {
                int maxDelta = 0;
                int mismatched = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int d = Math.Max(Math.Abs(pixels[i] - referencePixels[i]),
                        Math.Max(Math.Abs(pixels[i + 1] - referencePixels[i + 1]),
                            Math.Abs(pixels[i + 2] - referencePixels[i + 2])));
                    if (d > maxDelta) maxDelta = d;
                    if (d > 2) mismatched++;
                }
                Assert.True(mismatched == 0,
                    $"[{backend}] AlphaToMask non-MSAA cutout parity diverged from {referenceBackend}: mismatched={mismatched}, maxDelta={maxDelta}.");
            }

            _output.WriteLine($"[{backend}] AlphaToMask non-MSAA+DepthOnly OK: discarded={discardedCount}, colored={coloredCount}, sample={ReadPixel(pixels, size, 96, 64)}");
        }
    }

    [Fact]
    public void LiveGpu_OpenGlDBufferArrayTargets_NonLayeredDepthAndExplicitMultiLayerFboCompleteness()
    {
        const int size = 64;
        Assert.True(
            Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL),
            "OpenGL backend must be available for DBuffer array FBO completeness verification.");

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(ShaderPreviewBackendKind.OpenGL);
        using var contextScope = device.EnterContextScope();
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, device.BackendKind);

        var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
        var rt0Color = new NumericsVector4(0.8f, 0.2f, 0.1f, 1f);
        var rt1Color = new NumericsVector4(0.5f, 0.5f, 0.5f, 1f);
        var rt2Color = new NumericsVector4(0.1f, 0.7f, 0.9f, 1f);
        var layeredColorVal = new NumericsVector4(0f, 0.8f, 0.2f, 1f);
        var layeredDepthColorVal = new NumericsVector4(0.2f, 0.4f, 0.9f, 1f);

        var dbufferRt0 = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture2DArray,
            ArraySize: 1));
        var dbufferRt1 = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture2DArray,
            ArraySize: 1));
        var dbufferRt2 = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture2DArray,
            ArraySize: 1));
        var nonArrayDepth = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil,
            ShaderPreviewTextureDimension.Texture2D));
        var readback2D = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture2D));

        var mrtPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: fsVs,
            Fragment: HdrpTestDxbc.BuildGBufferPsStage(rt0Color, rt1Color, rt2Color),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0,
            HasSecondaryColorTarget: true,
            ColorTargetCount: 3,
            ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm]));

        device.ClearBindings();
        device.ClearColor(dbufferRt0, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 0);
        device.ClearColor(dbufferRt1, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 0);
        device.ClearColor(dbufferRt2, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 0);
        device.ClearDepth(nonArrayDepth, 1f);

        device.SetRenderPass(new PreviewRenderPassDesc(
            ColorTarget: dbufferRt0,
            DepthTarget: nonArrayDepth,
            Pipeline: mrtPipeline,
            ViewportX: 0,
            ViewportY: 0,
            ViewportWidth: size,
            ViewportHeight: size,
            SecondaryColorTarget: dbufferRt1,
            AdditionalColorTargets: [dbufferRt2],
            RenderTargetArraySlice: -1));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.DrawVertices(3);

        device.CopySubresource(dbufferRt0, 0, 0, readback2D, 0, 0);
        var rt0Pixels = device.ReadPixels(readback2D, size, size, PreviewTextureFormat.Rgba8Unorm);
        device.CopySubresource(dbufferRt2, 0, 0, readback2D, 0, 0);
        var rt2Pixels = device.ReadPixels(readback2D, size, size, PreviewTextureFormat.Rgba8Unorm);

        AssertSolidColorNear(rt0Pixels, size, rt0Color, "OpenGL DBuffer Texture2DArray(ArraySize=1) RT0");
        AssertSolidColorNear(rt2Pixels, size, rt2Color, "OpenGL DBuffer Texture2DArray(ArraySize=1) RT2");

        var layeredArray = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture2DArray,
            ArraySize: 2));
        var layeredDepth = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil,
            ShaderPreviewTextureDimension.Texture2DArray,
            ArraySize: 2));

        var singleNoDepthPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: fsVs,
            Fragment: HdrpTestDxbc.BuildSolidColorStage(layeredColorVal),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0));
        var singleDepthPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: fsVs,
            Fragment: HdrpTestDxbc.BuildSolidColorStage(layeredDepthColorVal),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0));

        device.ClearBindings();
        device.ClearColor(layeredArray, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 0);
        device.ClearColor(layeredArray, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 1);
        device.SetRenderPass(new PreviewRenderPassDesc(
            ColorTarget: layeredArray,
            DepthTarget: default,
            Pipeline: singleNoDepthPipeline,
            ViewportX: 0,
            ViewportY: 0,
            ViewportWidth: size,
            ViewportHeight: size,
            RenderTargetArraySlice: -1));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.DrawVertices(3);

        device.CopySubresource(layeredArray, 0, 0, readback2D, 0, 0);
        var slice0ColorOnly = device.ReadPixels(readback2D, size, size, PreviewTextureFormat.Rgba8Unorm);
        device.CopySubresource(layeredArray, 0, 1, readback2D, 0, 0);
        var slice1ColorOnly = device.ReadPixels(readback2D, size, size, PreviewTextureFormat.Rgba8Unorm);
        AssertSolidColorNear(slice0ColorOnly, size, layeredColorVal, "OpenGL layered Texture2DArray(ArraySize=2) color-only slice 0");
        AssertSolidColorNear(slice1ColorOnly, size, new NumericsVector4(0f, 0f, 0f, 1f), "OpenGL layered Texture2DArray(ArraySize=2) color-only slice 1");

        device.ClearBindings();
        device.ClearColor(layeredArray, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 0);
        device.ClearColor(layeredArray, new NumericsVector4(0f, 0f, 0f, 1f), arraySlice: 1);
        device.ClearDepth(layeredDepth, 1f);
        device.SetRenderPass(new PreviewRenderPassDesc(
            ColorTarget: layeredArray,
            DepthTarget: layeredDepth,
            Pipeline: singleDepthPipeline,
            ViewportX: 0,
            ViewportY: 0,
            ViewportWidth: size,
            ViewportHeight: size,
            RenderTargetArraySlice: -1));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.DrawVertices(3);

        device.CopySubresource(layeredArray, 0, 0, readback2D, 0, 0);
        var slice0WithDepth = device.ReadPixels(readback2D, size, size, PreviewTextureFormat.Rgba8Unorm);
        AssertSolidColorNear(slice0WithDepth, size, layeredDepthColorVal, "OpenGL layered Texture2DArray(ArraySize=2) color+depth slice 0");

        _output.WriteLine($"OpenGL DBuffer array FBO OK: rt0={ReadPixel(rt0Pixels, size, 32, 32)}, rt2={ReadPixel(rt2Pixels, size, 32, 32)}, layered={ReadPixel(slice0ColorOnly, size, 32, 32)}, layeredDepth={ReadPixel(slice0WithDepth, size, 32, 32)}");
    }

    [Fact]
    public void LiveGpu_GpuOcclusionCulling_MidChunkCbRingWrapSafety_MatchesUnculledReference()
    {
        const int size = 128;
        const int maxInstances = 16;
        var backends = GetAvailableBackends(includeOpenGl: false);
        if (OperatingSystem.IsWindows())
            Assert.Contains(ShaderPreviewBackendKind.Direct3D11, backends);
        Assert.Contains(ShaderPreviewBackendKind.Vulkan, backends);

        var (_, _, eye, _, _) = CreateFrontCamera(distance: 6f);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0, HdrpGeneration: 14),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.None),
                    Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f)),
                [])
        };
        var sun = new Scene3DLightInfo(
            "Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f),
            NumericsVector3.One, 2f, 0f, true,
            DirectionRH: new NumericsVector3(0f, 0f, -1f),
            IsSun: true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], true, env, eye);
        var optsRef = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false
        };
        var optsCull = optsRef with { EnableGpuOcclusionCulling = true };

        var instGreenMat = BuildHdrpForwardInstancedScene(
            "HDRP/SyntheticInstancedGreen",
            new NumericsVector4(0.1f, 0.85f, 0.2f, 1f),
            maxInstances);
        var singleCyanMat = BuildHdrpForwardScene(
            "HDRP/SyntheticSingleCyan",
            "ForwardOnly",
            HdrpTestDxbc.BuildSolidColorStage(new NumericsVector4(0.1f, 0.75f, 0.9f, 1f)),
            cameraTextures: null,
            transparent: false);

        var fbBatchRed = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.95f, 0.12f, 0.1f, 1f),
            EmissionColorLinear: new NumericsVector4(0.35f, 0.04f, 0.03f, 1f),
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);
        var fbSingleGold = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.95f, 0.75f, 0.1f, 1f),
            EmissionColorLinear: new NumericsVector4(0.4f, 0.3f, 0.04f, 1f),
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);
        var fbOccluder = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.18f, 0.2f, 0.24f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);

        var draws = new List<Scene3DShaderDraw>();
        int drawId = 0;
        for (int i = 0; i < 4; i++)
        {
            float x = -1.65f + i * 1.1f;
            var world = NumericsMatrix4x4.CreateScale(0.36f, 0.36f, 1f) * NumericsMatrix4x4.CreateTranslation(x, 1.3f, 0.4f);
            draws.Add(new(drawId++, MaterialKey: 1, MeshKey: 1, WorldUnity: world, ViewDepth: 5.6f));
        }
        draws.Add(new(drawId++, MaterialKey: 2, MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.CreateScale(0.36f, 0.36f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.65f, 0.1f, 0.5f),
            ViewDepth: 5.5f));
        draws.Add(new(drawId++, MaterialKey: -3, MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.CreateScale(0.75f, 0.65f, 1f) * NumericsMatrix4x4.CreateTranslation(1.0f, 0.1f, 1.2f),
            ViewDepth: 4.8f, IsFallbackPbr: true));
        for (int i = 0; i < 4; i++)
        {
            float x = -1.65f + i * 1.1f;
            float z = i == 2 ? -0.6f : 0.45f;
            var world = NumericsMatrix4x4.CreateScale(0.36f, 0.36f, 1f) * NumericsMatrix4x4.CreateTranslation(x, -1.2f, z);
            draws.Add(new(drawId++, MaterialKey: -1, MeshKey: 1, WorldUnity: world, ViewDepth: 6f - z, IsFallbackPbr: true));
        }
        draws.Add(new(drawId++, MaterialKey: -2, MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.CreateScale(0.36f, 0.36f, 1f) * NumericsMatrix4x4.CreateTranslation(1.0f, 0.1f, -0.5f),
            ViewDepth: 6.5f, IsFallbackPbr: true));
        draws.Add(new(drawId++, MaterialKey: -2, MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.CreateScale(0.36f, 0.36f, 1f) * NumericsMatrix4x4.CreateTranslation(-0.45f, 0.1f, 0.5f),
            ViewDepth: 5.5f, IsFallbackPbr: true));
        var drawArray = draws.ToArray();

        var cbRingAllocatedField = typeof(ShaderPreviewRenderer.SceneRenderer)
            .GetField("_cbRingAllocatedBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cbRingOffsetField = typeof(ShaderPreviewRenderer.SceneRenderer)
            .GetField("_cbRingOffset", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(cbRingAllocatedField);
        Assert.NotNull(cbRingOffsetField);

        int[] tailRemainders = [0, 256, 2048];
        foreach (var backend in backends)
        {
            using var devRef = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renRef = new ShaderPreviewRenderer.SceneRenderer(devRef);
            using var devCull = Scene3DVisualCaptureService.CreateHeadlessDevice(backend);
            using var renCull = new ShaderPreviewRenderer.SceneRenderer(devCull);

            foreach (var r in new[] { renRef, renCull })
            {
                AddUnitQuadMesh(r, 1);
                r.AddMaterial(1, instGreenMat);
                r.AddMaterial(2, singleCyanMat);
                r.SetFallbackMaterial(-1, fbBatchRed);
                r.SetFallbackMaterial(-2, fbSingleGold);
                r.SetFallbackMaterial(-3, fbOccluder);
            }

            for (int f = 0; f < tailRemainders.Length; f++)
            {
                if (tailRemainders[f] > 0)
                {
                    int allocated = (int)cbRingAllocatedField.GetValue(renCull)!;
                    Assert.True(allocated > tailRemainders[f],
                        $"[{backend}] Expected allocated CB ring > {tailRemainders[f]}, got {allocated}.");
                    cbRingOffsetField.SetValue(renCull, allocated - tailRemainders[f]);
                }

                var (frameView, frameProj, frameEye, frameNear, frameFar) = CreateFrontCamera(distance: 6f + f * 0.05f);
                var (frameInstX, frameInstY) = ProjectWorldToPixel(new NumericsVector3(-1.65f, 1.3f, 0.4f), frameView, frameProj, size, size);
                var (frameCyanX, frameCyanY) = ProjectWorldToPixel(new NumericsVector3(-1.65f, 0.1f, 0.5f), frameView, frameProj, size, size);
                var (frameRedX, frameRedY) = ProjectWorldToPixel(new NumericsVector3(-1.65f, -1.2f, 0.45f), frameView, frameProj, size, size);
                var (frameGoldX, frameGoldY) = ProjectWorldToPixel(new NumericsVector3(-0.45f, 0.1f, 0.5f), frameView, frameProj, size, size);

                var refPixels = renRef.Render(drawArray, frameView, frameProj, frameEye, size, size, f * 0.016f, CancellationToken.None, optsRef, lighting, frameNear, frameFar).RgbaPixels;
                var cullPixels = renCull.Render(drawArray, frameView, frameProj, frameEye, size, size, f * 0.016f, CancellationToken.None, optsCull, lighting, frameNear, frameFar).RgbaPixels;

                Assert.True(renCull.LastGpuHiZBuildActive, $"[{backend}] Frame {f}: expected Hi-Z build active.");
                Assert.True(renCull.LastIndirectDrawCount > 0, $"[{backend}] Frame {f}: expected indirect draws > 0.");
                Assert.True(renCull.LastFrameInstancedDrawCallCount > 0, $"[{backend}] Frame {f}: expected instanced draw batching active.");
                if (f >= 1)
                {
                    Assert.True(renCull.LastGpuPhase2RescueDispatched,
                        $"[{backend}] Frame {f}: expected rescue pass dispatch with prior Hi-Z history.");
                }

                int diffCount = 0;
                int maxDelta = 0;
                for (int i = 0; i < refPixels.Length; i += 4)
                {
                    int d = Math.Max(Math.Abs(refPixels[i] - cullPixels[i]),
                        Math.Max(Math.Abs(refPixels[i + 1] - cullPixels[i + 1]),
                            Math.Abs(refPixels[i + 2] - cullPixels[i + 2])));
                    if (d > maxDelta) maxDelta = d;
                    if (d != 0) diffCount++;
                }
                Assert.True(diffCount == 0,
                    $"[{backend}] Frame {f} (tail={tailRemainders[f]}): GPU occlusion culling differed from reference (diff={diffCount}, maxDelta={maxDelta}).");

                var instPx = ReadPixel(cullPixels, size, frameInstX, frameInstY);
                var cyanPx = ReadPixel(cullPixels, size, frameCyanX, frameCyanY);
                var redPx = ReadPixel(cullPixels, size, frameRedX, frameRedY);
                var goldPx = ReadPixel(cullPixels, size, frameGoldX, frameGoldY);

                Assert.True(instPx.G > 140 && instPx.G > instPx.R + 60,
                    $"[{backend}] Frame {f}: instanced real-shader green quad missing; got={instPx}.");
                Assert.True(cyanPx.B > 140 && cyanPx.G > 120,
                    $"[{backend}] Frame {f}: single real-shader cyan quad missing; got={cyanPx}.");
                Assert.True(redPx.R > 100 && redPx.R > redPx.B + 40,
                    $"[{backend}] Frame {f}: fallback PBR batch red quad missing; got={redPx}.");
                Assert.True(goldPx.R > 100 && goldPx.G > 80 && goldPx.R > goldPx.B + 40,
                    $"[{backend}] Frame {f}: fallback PBR single gold quad missing; got={goldPx}.");

                _output.WriteLine($"[{backend}] GpuCull wrap frame {f} (tail={tailRemainders[f]}) OK: maps={renCull.LastFrameCbRingMapCount}, indirect={renCull.LastIndirectDrawCount}, instDraws={renCull.LastFrameInstancedDrawCallCount}, rescue={renCull.LastGpuPhase2RescueDispatched}");
            }
        }
    }

    private static ShaderPreviewScene BuildHdrpForwardInstancedScene(
        string name,
        NumericsVector4 color,
        int maxInstances)
    {
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true,
            Blend = false
        };
        var ps = HdrpTestDxbc.BuildSolidColorStage(color);
        var pass = new LegacyShaderPreviewPass(name, "ForwardOnly", "ForwardOnly", [], state,
            HdrpTestDxbc.BuildWorldTransformVsStage(), ps);
        var instPass = new LegacyShaderPreviewPass(name, "ForwardOnly", "ForwardOnly", ["INSTANCING_ON"], state,
            HdrpTestDxbc.BuildInstancedWorldTransformVsStage(maxInstances), ps);
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        var draw = new ShaderPreviewDraw(pass, dummyLight) { InstancedPass = instPass };
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.Hdrp,
            PipelineProvider = HdrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private static void AssertSolidColorNear(byte[] pixels, int size, NumericsVector4 expectedLinear, string label)
    {
        byte er = (byte)MathF.Round(expectedLinear.X * 255f);
        byte eg = (byte)MathF.Round(expectedLinear.Y * 255f);
        byte eb = (byte)MathF.Round(expectedLinear.Z * 255f);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                var px = ReadPixel(pixels, size, x, y);
                Assert.True(
                    Math.Abs(px.R - er) <= 2 && Math.Abs(px.G - eg) <= 2 && Math.Abs(px.B - eb) <= 2,
                    $"{label} at ({x},{y}): expected~({er},{eg},{eb}), got={px}.");
            }
        }
    }

    private static ShaderPreviewScene BuildHdrpForwardScene(
        string name,
        string lightMode,
        ShaderPreviewStage fragment,
        IReadOnlySet<string>? cameraTextures,
        bool transparent,
        ShaderPreviewGeometry geometry = ShaderPreviewGeometry.Plane,
        IReadOnlyDictionary<string, ShaderPreviewTexture>? textures = null)
    {
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = !transparent,
            Blend = transparent,
            Source = transparent ? ShaderPreviewBlend.SrcAlpha : ShaderPreviewBlend.One,
            Destination = transparent ? ShaderPreviewBlend.OneMinusSrcAlpha : ShaderPreviewBlend.Zero
        };
        var vs = geometry == ShaderPreviewGeometry.ScreenQuad
            ? SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs)
            : HdrpTestDxbc.BuildWorldTransformVsStage();
        var pass = new LegacyShaderPreviewPass(name, lightMode, lightMode, [], state, vs, fragment);
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        var draw = geometry == ShaderPreviewGeometry.ScreenQuad
            ? new ShaderPreviewDraw(pass, dummyLight) { Geometry = ShaderPreviewGeometry.ScreenQuad, ProceduralVertexCount = 3 }
            : new ShaderPreviewDraw(pass, dummyLight);
        return new ShaderPreviewScene(
            name,
            geometry,
            IsAnimated: false,
            [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: textures ?? new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: cameraTextures ?? new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.Hdrp,
            PipelineProvider = HdrpRenderPipelineProvider.Instance,
            LinearColorSpace = true,
            RenderQueue = transparent ? 3000 : 2000
        };
    }

    private static ShaderPreviewScene BuildHdrpDeferredMaterial(
        string name,
        bool lightLayers,
        params NumericsVector4[] targets)
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            name, "GBuffer", "GBuffer", lightLayers ? ["LIGHT_LAYERS"] : [], state,
            HdrpTestDxbc.BuildWorldTransformVsStage(),
            HdrpTestDxbc.BuildGBufferPsStage(targets));
        var dummyLight = new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One);
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, dummyLight)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.Hdrp,
            PipelineProvider = HdrpRenderPipelineProvider.Instance,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: lightLayers, Decals: false, DecalBufferCount: 0, HdrpGeneration: 14),
            LinearColorSpace = true,
            RenderQueue = 2000
        };
    }

    private static Scene3DRenderItem CreateRenderItem(string shaderName, ReconstructedMaterial reconstructed, HdrpLitMaterial? hdrpLit) =>
        new()
        {
            ShaderName = shaderName,
            ReconstructedMaterial = reconstructed,
            HdrpLit = hdrpLit
        };

    private static Material CreateSyntheticMaterial(
        string[] validKeywords,
        Dictionary<string, float> floats,
        Dictionary<string, Color> colors,
        Dictionary<string, int> ints,
        Dictionary<string, UnityTexEnv> texEnvs,
        KeyValuePair<string, string>[]? tags = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = "SyntheticHdrpMat";
        mat.m_Shader = new PPtr<Shader>(0, 0, null!);
        mat.m_ValidKeywords = validKeywords;
        mat.m_InvalidKeywords = [];
        mat.disabledShaderPasses = [];
        mat.stringTagMap = tags ?? [];
        mat.m_CustomRenderQueue = -1;
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs.Select(static kv => new KeyValuePair<string, UnityTexEnv>(kv.Key, kv.Value)).ToArray(),
            m_Ints = ints.Select(static kv => new KeyValuePair<string, int>(kv.Key, kv.Value)).ToArray(),
            m_Floats = floats.Select(static kv => new KeyValuePair<string, float>(kv.Key, kv.Value)).ToArray(),
            m_Colors = colors.Select(static kv => new KeyValuePair<string, Color>(kv.Key, kv.Value)).ToArray()
        };
        return mat;
    }

    private static UnityTexEnv MakeBoundTexEnv(long pathId, float scaleX = 1f, float scaleY = 1f, float offX = 0f, float offY = 0f) =>
        new(new PPtr<Texture>(0, pathId, null!), new Vector2(scaleX, scaleY), new Vector2(offX, offY));

    private static (SerializedFile File, BinaryWriter Writer) CreateSyntheticFile(string name, int major, int minor, int build)
    {
        var manager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = name;
        sf.fullName = name;
        sf.originalPath = name;
        sf.unityVersion = $"{major}.{minor}.{build}f1";
        sf.version = [major, minor, build, 1];
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.m_Types = [];
        sf.m_Objects = [];
        sf.Objects = [];
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = [];
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, true);
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[name] = manager.assetsFileList.Count - 1;
        return (sf, new BinaryWriter(new MemoryStream(), Encoding.UTF8, leaveOpen: true));
    }

    private static void FinalizeSyntheticFile(SerializedFile file, BinaryWriter bw)
    {
        bw.Flush();
        var bytes = ((MemoryStream)bw.BaseStream).ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        bw.Dispose();

        var managers = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        managers.assetsManager = file.assetsManager;
        managers.fileName = "globalgamemanagers";
        managers.fullName = "globalgamemanagers";
        managers.originalPath = file.originalPath;
        managers.unityVersion = file.unityVersion;
        managers.version = file.version;
        managers.buildType = file.buildType;
        managers.m_TargetPlatform = file.m_TargetPlatform;
        managers.header = file.header;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.m_Externals = file.m_Externals;
        managers.reader = file.reader.Clone();
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, new object());
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, true);
        file.assetsManager.assetsFileList.Add(managers);
        file.assetsManager.assetsFileIndexCache["globalgamemanagers"] = file.assetsManager.assetsFileList.Count - 1;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
        {
            file.m_Types.Add(new SerializedType { classID = (int)id });
        }
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns, string assemblyName)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = assemblyName;
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)ClassIDType.MonoScript };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddGameObjectAndTransform(
        SerializedFile file,
        long goId,
        long trId,
        string name,
        bool isActive,
        int layer,
        params long[] components)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = components.Select(id => new PPtr<Component>(0, id, file)).ToArray();

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;

        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
    }

    private static void AddTypeTreeObject(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        ClassIDType classId,
        List<TypeTreeNode> nodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_Type = new TypeTree { m_Nodes = nodes }, HasEmbeddedTypeTree = true };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviourWithTypeTree(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        long goPathId,
        byte enabled,
        long scriptPathId,
        string name,
        List<TypeTreeNode> fieldNodes,
        Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var nodes = new List<TypeTreeNode>
        {
            Node("MonoBehaviour", "Base", 0, false, -1),
            Node("PPtr<GameObject>", "m_GameObject", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("UInt8", "m_Enabled", 1, true, 1),
            Node("PPtr<MonoScript>", "m_Script", 1, false, 12),
            Node("int", "m_FileID", 2, false, 4),
            Node("SInt64", "m_PathID", 2, false, 8),
            Node("string", "m_Name", 1, true, -1)
        };
        nodes.AddRange(fieldNodes);

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_Type = new TypeTree { m_Nodes = nodes },
            HasEmbeddedTypeTree = true
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)ClassIDType.MonoBehaviour, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddCustomPassVolumeWithTypeTree(
        SerializedFile file,
        BinaryWriter bw,
        long pathId,
        long goPathId,
        long scriptPathId,
        string name,
        int injectionPoint,
        float fadeRadius,
        (long Rid, string ClassName, string AssemblyName, string PassName, bool Enabled, long MaterialPathId, int PassIndex, uint LayerMask, string MaterialPassName)[] entries)
    {
        var fieldNodes = new List<TypeTreeNode>
        {
            Node("int", "injectionPoint", 1, false, 4),
            Node("float", "fadeRadius", 1, false, 4),
            Node("vector", "customPasses", 1, false, -1),
            Node("Array", "Array", 2, false, -1),
            Node("int", "size", 3, false, 4),
            Node("ManagedReference", "data", 3, false, -1),
            Node("SInt64", "rid", 4, false, 8),
            Node("ManagedReferencesRegistry", "references", 1, false, -1),
            Node("int", "version", 2, false, 4),
            Node("vector", "RefIds", 2, false, -1),
            Node("Array", "Array", 3, false, -1),
            Node("int", "size", 4, false, 4),
            Node("RefEntry", "data", 4, false, -1),
            Node("SInt64", "rid", 5, false, 8),
            Node("RefType", "type", 5, false, -1),
            Node("string", "class", 6, true, -1),
            Node("string", "asm", 6, true, -1),
            Node("RefData", "data", 5, false, -1),
            Node("string", "name", 6, true, -1),
            Node("UInt8", "enabled", 6, true, 1),
            Node("PPtr<Material>", "fullscreenPassMaterial", 6, false, 12),
            Node("int", "m_FileID", 7, false, 4),
            Node("SInt64", "m_PathID", 7, false, 8),
            Node("int", "passIndex", 6, false, 4),
            Node("string", "materialPassName", 6, true, -1),
            Node("unsigned int", "layerMask", 6, false, 4)
        };

        AddMonoBehaviourWithTypeTree(file, bw, pathId, goPathId, 1, scriptPathId, name, fieldNodes, w =>
        {
            w.Write(injectionPoint);
            w.Write(fadeRadius);
            w.Write(entries.Length);
            foreach (var entry in entries)
            {
                w.Write(entry.Rid);
            }
            w.Write(2);
            w.Write(entries.Length);
            foreach (var entry in entries)
            {
                w.Write(entry.Rid);
                WriteAlignedString(w, entry.ClassName);
                WriteAlignedString(w, entry.AssemblyName);
                WriteAlignedString(w, entry.PassName);
                WriteAlignedBool(w, entry.Enabled);
                WritePPtr(w, 0, entry.MaterialPathId);
                w.Write(entry.PassIndex);
                WriteAlignedString(w, entry.MaterialPassName);
                w.Write(entry.LayerMask);
            }
        });
    }

    private static TypeTreeNode[] FloatParamNodes(string name) =>
    [
        Node("FloatParameter", name, 1, false, -1),
        Node("UInt8", "m_OverrideState", 2, true, 1),
        Node("float", "m_Value", 2, false, 4)
    ];

    private static TypeTreeNode[] IntParamNodes(string name) =>
    [
        Node("IntParameter", name, 1, false, -1),
        Node("UInt8", "m_OverrideState", 2, true, 1),
        Node("int", "m_Value", 2, false, 4)
    ];

    private static TypeTreeNode[] BoolParamNodes(string name) =>
    [
        Node("BoolParameter", name, 1, false, -1),
        Node("UInt8", "m_OverrideState", 2, true, 1),
        Node("UInt8", "m_Value", 2, true, 1)
    ];

    private static TypeTreeNode[] Vec4ParamNodes(string name) =>
    [
        Node("Vector4Parameter", name, 1, false, -1),
        Node("UInt8", "m_OverrideState", 2, true, 1),
        Node("Vector4f", "m_Value", 2, false, 16),
        Node("float", "x", 3, false, 4),
        Node("float", "y", 3, false, 4),
        Node("float", "z", 3, false, 4),
        Node("float", "w", 3, false, 4)
    ];

    private static TypeTreeNode[] ColorParamNodes(string name) =>
    [
        Node("ColorParameter", name, 1, false, -1),
        Node("UInt8", "m_OverrideState", 2, true, 1),
        Node("ColorRGBA", "m_Value", 2, false, 16),
        Node("float", "r", 3, false, 4),
        Node("float", "g", 3, false, 4),
        Node("float", "b", 3, false, 4),
        Node("float", "a", 3, false, 4)
    ];

    private static TypeTreeNode Node(string type, string name, int level, bool align, int byteSize) =>
        new(type, name, level, align) { m_ByteSize = byteSize };

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter bw, bool value)
    {
        bw.Write((byte)(value ? 1 : 0));
        Align4(bw);
    }

    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteIntParam(BinaryWriter bw, bool ov, int value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteBoolParam(BinaryWriter bw, bool ov, bool value)
    {
        WriteAlignedBool(bw, ov);
        WriteAlignedBool(bw, value);
    }

    private static void WriteVec4Param(BinaryWriter bw, bool ov, float x, float y, float z, float w)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(x);
        bw.Write(y);
        bw.Write(z);
        bw.Write(w);
    }

    private static void WriteColorParam(BinaryWriter bw, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(r);
        bw.Write(g);
        bw.Write(b);
        bw.Write(a);
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        while ((bw.BaseStream.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye, float Near, float Far) CreateFrontCamera(float distance)
    {
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, distance),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        return (view, projection, eye, camera.NearPlane, camera.FarPlane);
    }

    private static void AddUnitQuadMesh(ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 2u, 1u, 0u, 3u, 2u]);
    }

    private static (int X, int Y) ProjectWorldToPixel(NumericsVector3 worldLH, NumericsMatrix4x4 view, NumericsMatrix4x4 projection, int width, int height)
    {
        var clip = NumericsVector4.Transform(new NumericsVector4(worldLH, 1f), view * projection);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int x = Math.Clamp((int)MathF.Round((ndcX * 0.5f + 0.5f) * (width - 1)), 0, width - 1);
        int y = Math.Clamp((int)MathF.Round((0.5f - ndcY * 0.5f) * (height - 1)), 0, height - 1);
        return (x, y);
    }

    private static Rgba8 ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return new(rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]);
    }

    private static void AssertVec3Equal(NumericsVector3 expected, NumericsVector3 actual, float tolerance = 1e-5f)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tolerance
            && MathF.Abs(expected.Y - actual.Y) <= tolerance
            && MathF.Abs(expected.Z - actual.Z) <= tolerance,
            $"Expected {expected}, got {actual} (tol={tolerance}).");
    }

    private readonly record struct Rgba8(byte R, byte G, byte B, byte A);

    private static class HdrpTestDxbc
    {
        private readonly record struct SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);
        private static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCb(0, 8));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitMat4Mul(body, 0, DxbcOperandType.Input, 0, 0);
            EmitMat4Mul(body, 1, DxbcOperandType.Temp, 0, 4);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildInstancedWorldTransformVsStage(int maxInstances)
        {
            uint instVec4Count = checked((uint)(maxInstances * 4));
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 1u, OpCb(0, instVec4Count));
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0u, OpCb(1, 4u));
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0u, OpCb(2, 1u));
            EmitInst(body, DxbcOpcode.DclInput, 0u, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclInputSgv, 0u, OpReg(DxbcOperandType.Input, 1, 0x1), (uint)DxbcSystemValue.InstanceId);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0u, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclTemps, 0u, 3u);
            EmitInst(body, DxbcOpcode.IAdd, 0u, OpReg(DxbcOperandType.Temp, 0, 0x1),
                OpSrcSelect(DxbcOperandType.Input, 1, 0), OpCbSrcSelect(2, 0, 0));
            EmitInst(body, DxbcOpcode.IShl, 0u, OpReg(DxbcOperandType.Temp, 0, 0x1),
                OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(2u));
            EmitInst(body, DxbcOpcode.Mul, 0u, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrcSelect(DxbcOperandType.Input, 0, 0), OpCbRelSrc(0, 0u, 0u, 0u));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrcSelect(DxbcOperandType.Input, 0, 1), OpCbRelSrc(0, 1u, 0u, 0u), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrcSelect(DxbcOperandType.Input, 0, 2), OpCbRelSrc(0, 2u, 0u, 0u), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrcSelect(DxbcOperandType.Input, 0, 3), OpCbRelSrc(0, 3u, 0u, 0u), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mul, 0u, OpReg(DxbcOperandType.Temp, 2, 0xF),
                OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpCbSrc(1, 0u));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 2, 0xF),
                OpSrcSelect(DxbcOperandType.Temp, 1, 1), OpCbSrc(1, 1u), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 2, 0xF),
                OpSrcSelect(DxbcOperandType.Temp, 1, 2), OpCbSrc(1, 2u), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Mad, 0u, OpReg(DxbcOperandType.Temp, 2, 0xF),
                OpSrcSelect(DxbcOperandType.Temp, 1, 3), OpCbSrc(1, 3u), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Mov, 0u, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 2));
            EmitInst(body, DxbcOpcode.Ret, 0u);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [
                    new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                    new("SV_InstanceID", 0, DxbcSystemValue.InstanceId, DxbcComponentType.UInt32, 1, 0x1)
                ],
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityInstancing_PerDraw0", Slot: 0, Size: maxInstances * 64,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)
                    ])
                    {
                        InstancedArrays =
                        [
                            new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 64, maxInstances,
                            [
                                new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)
                            ])
                        ]
                    },
                    new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
                    [
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 0)
                    ]),
                    new ShaderPreviewBuffer("UnityDrawCallInfo", Slot: 2, Size: 16,
                    [
                        new("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                        new("unity_InstanceCount", 5, 1, 1, false, 1, 4)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildCutoutDiscardPsStage(float cutoffX, NumericsVector4 outputColor)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInputPsSiv, (uint)DxbcInterpolationMode.LinearNoPerspective,
                OpReg(DxbcOperandType.Input, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclOutput, 0u, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0u, 1u);
            EmitInst(body, DxbcOpcode.Lt, 0u, OpReg(DxbcOperandType.Temp, 0, 0x1),
                OpSrcSelect(DxbcOperandType.Input, 0, 0), OpImm1(FloatBits(cutoffX)));
            EmitInst(body, DxbcOpcode.Discard, 1u << 7, OpSrcSelect(DxbcOperandType.Temp, 0, 0));
            EmitInst(body, DxbcOpcode.Mov, 0u, OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(outputColor.X), FloatBits(outputColor.Y), FloatBits(outputColor.Z), FloatBits(outputColor.W)));
            EmitInst(body, DxbcOpcode.Ret, 0u);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(bytecode, [], []);
        }

        public static ShaderPreviewStage BuildSolidColorStage(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W)));
            EmitInst(body, DxbcOpcode.Ret, 0);
            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(bytecode, [], []);
        }

        public static ShaderPreviewStage BuildColorPyramidSamplePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF),
                OpImm4(FloatBits(0.5f), FloatBits(0.5f), 0u, 0u));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [],
                [new ShaderPreviewTextureBinding("_ColorPyramidTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        }

        public static ShaderPreviewStage BuildCubeSamplePsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCube, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF),
                OpImm4(0u, 0u, FloatBits(1f), 0u));
            EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 1, 0xF),
                OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [],
                [new ShaderPreviewTextureBinding("unity_SpecCube0", 0, 0, ShaderPreviewTextureDimension.Cube)]);
        }

        public static ShaderPreviewStage BuildGBufferPsStage(params NumericsVector4[] targets)
        {
            var body = new List<uint>();
            var outputs = new List<SigSpec>(targets.Length);
            for (int i = 0; i < targets.Length; i++)
            {
                uint reg = (uint)i;
                EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, reg, 0xF));
                outputs.Add(new("SV_Target", reg, DxbcSystemValue.Target, DxbcComponentType.Float32, reg, 0xF));
            }
            for (int i = 0; i < targets.Length; i++)
            {
                var t = targets[i];
                EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, (uint)i, 0xF),
                    OpImm4(FloatBits(t.X), FloatBits(t.Y), FloatBits(t.Z), FloatBits(t.W)));
            }
            EmitInst(body, DxbcOpcode.Ret, 0);

            var bytecode = Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                outputs,
                body);
            return new ShaderPreviewStage(bytecode, [], []);
        }

        private static void EmitMat4Mul(List<uint> body, uint dstTemp, DxbcOperandType srcType, uint srcReg, uint cbStart)
        {
            EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 0), OpCbSrc(0, cbStart));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 1), OpCbSrc(0, cbStart + 1), OpSrc(DxbcOperandType.Temp, dstTemp));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 2), OpCbSrc(0, cbStart + 2), OpSrc(DxbcOperandType.Temp, dstTemp));
            EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, dstTemp, 0xF), OpSrcSelect(srcType, srcReg, 3), OpCbSrc(0, cbStart + 3), OpSrc(DxbcOperandType.Temp, dstTemp));
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpSimple(DxbcOperandType type, uint reg) =>
            [1u | ((uint)type << 12) | (1u << 20), reg];
        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];
        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];
        private static uint[] OpCbSrcSelect(uint slot, uint index, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];
        private static uint[] OpCbRelSrc(uint slot, uint index, uint relTempReg, uint relLane) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20) | (3u << 25),
             slot, index,
             2u | (2u << 2) | (relLane << 4) | ((uint)DxbcOperandType.Temp << 12) | (1u << 20), relTempReg];
        private static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];
        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(static c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
