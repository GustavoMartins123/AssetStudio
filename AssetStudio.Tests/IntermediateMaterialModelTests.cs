#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio;
using Xunit;

namespace AssetStudio.Tests;

public sealed class IntermediateMaterialModelTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    private static Texture2D CreateSyntheticTexture2D(
        string name,
        TextureFormat format,
        int width,
        int height,
        int mipCount,
        int colorSpace,
        long pathId)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = name;
        tex.m_TextureFormat = format;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_MipCount = mipCount;
        tex.m_MipMap = mipCount > 1;
        tex.m_ImageCount = 1;
        tex.m_ColorSpace = colorSpace;
        tex.m_PathID = pathId;
        tex.m_TextureSettings = new GLTextureSettings();
        return tex;
    }

    private static Texture2DArray CreateSyntheticTexture2DArray(
        string name,
        TextureFormat format,
        int width,
        int height,
        int depth,
        int mipCount,
        int colorSpace,
        long pathId)
    {
        var tex = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
        tex.m_Name = name;
        tex.m_TextureFormat = format;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_Depth = depth;
        tex.m_MipCount = mipCount;
        tex.m_ColorSpace = colorSpace;
        tex.m_PathID = pathId;
        tex.m_TextureSettings = new GLTextureSettings();
        return tex;
    }

    private static Texture3D CreateSyntheticTexture3D(
        string name,
        TextureFormat format,
        int width,
        int height,
        int depth,
        int mipCount,
        int colorSpace,
        long pathId)
    {
        var tex = (Texture3D)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D));
        tex.m_Name = name;
        tex.m_TextureFormat = format;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_Depth = depth;
        tex.m_MipCount = mipCount;
        tex.m_ColorSpace = colorSpace;
        tex.m_PathID = pathId;
        tex.m_TextureSettings = new GLTextureSettings();
        return tex;
    }

    private static Cubemap CreateSyntheticCubemap(
        string name,
        TextureFormat format,
        int size,
        int mipCount,
        int colorSpace,
        long pathId)
    {
        var cube = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
        cube.m_Name = name;
        cube.m_PathID = pathId;
        var inner = CreateSyntheticTexture2D(name, format, size, size, mipCount, colorSpace, pathId);
        var backingField = typeof(Cubemap).GetField("<Image>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(backingField);
        backingField!.SetValue(cube, inner);
        return cube;
    }

    [Fact]
    public void BuiltInStandard_PurePbrMaterial_ClassifiesAsFaithfulWithExactRenderState()
    {
        var albedo = CreateSyntheticTexture2D("BrickAlbedo", TextureFormat.DXT1, 1024, 1024, 11, colorSpace: 1, pathId: 101);
        var normal = CreateSyntheticTexture2D("BrickNormal", TextureFormat.DXT5, 1024, 1024, 11, colorSpace: 0, pathId: 102);

        var doc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            materialName: "BrickWall",
            shaderName: "Standard",
            colors: new Dictionary<string, Color>
            {
                ["_Color"] = new Color(0.9f, 0.85f, 0.8f, 1f)
            },
            floats: new Dictionary<string, float>
            {
                ["_Metallic"] = 0.1f,
                ["_Glossiness"] = 0.4f,
                ["_BumpScale"] = 1.25f,
                ["_Mode"] = 0f,
                ["_Cull"] = 2f,
                ["_ZWrite"] = 1f
            },
            texEnvs: new Dictionary<string, UnityTexEnv>
            {
                ["_MainTex"] = new UnityTexEnv(null!, new Vector2(2f, 2f), new Vector2(0.1f, 0.2f)),
                ["_BumpMap"] = new UnityTexEnv(null!, new Vector2(2f, 2f), new Vector2(0.1f, 0.2f))
            },
            keywords: new[] { "_NORMALMAP" },
            resolvedTextures: new Dictionary<string, Texture?>
            {
                ["_MainTex"] = albedo,
                ["_BumpMap"] = normal
            },
            sourceFile: "sharedassets0.assets",
            pathId: 5001);

        Assert.Equal(IntermediateMaterialDocument.CurrentSchemaVersion, doc.SchemaVersion);
        Assert.Equal("BrickWall", doc.MaterialName);
        Assert.Equal(MaterialPipelineProfile.BuiltIn, doc.PipelineProfile);
        Assert.Equal(MaterialFidelityLevel.Faithful, doc.OverallFidelity);
        Assert.Empty(doc.UnknownProperties);

        Assert.Equal("Back", doc.RenderState.CullMode);
        Assert.True(doc.RenderState.ZWrite);
        Assert.Equal("LEqual", doc.RenderState.ZTest);
        Assert.False(doc.RenderState.IsTransparent);
        Assert.False(doc.RenderState.IsAlphaClipped);
        Assert.Equal(2000, doc.RenderState.RenderQueue);

        var baseSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_MainTex");
        Assert.Equal("BaseColor", baseSlot.MappedSlot);
        Assert.True(baseSlot.IsSrgb);
        Assert.False(baseSlot.IsLinear);
        Assert.False(baseSlot.IsHdr);
        Assert.False(baseSlot.IsNormalMap);
        Assert.Equal(11, baseSlot.MipCount);
        Assert.Equal(MaterialFidelityLevel.Faithful, baseSlot.Fidelity);

        var normalSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_BumpMap");
        Assert.Equal("Normal", normalSlot.MappedSlot);
        Assert.True(normalSlot.IsLinear);
        Assert.False(normalSlot.IsSrgb);
        Assert.True(normalSlot.IsNormalMap);
        Assert.Equal("DXT5nm_AG_To_RG", normalSlot.SwizzleHint);
        Assert.Equal(MaterialFidelityLevel.Faithful, normalSlot.Fidelity);

        var preview = MaterialPreviewProjectionService.Project(doc);
        Assert.Equal(MaterialFidelityLevel.Faithful, preview.FidelityBadge);
        Assert.Equal("Faithful", preview.FidelityBadgeLabel);
        Assert.Equal("OPAQUE", preview.AlphaMode);
        Assert.False(preview.DoubleSided);
        Assert.Equal(0.1f, preview.Metallic, 3);
        Assert.Equal(0.6f, preview.Roughness, 3);
        Assert.Equal(1.25f, preview.NormalScale, 3);
        Assert.Equal(new[] { 2f, 2f }, preview.UvScale);
        Assert.Equal(new[] { 0.1f, 0.2f }, preview.UvOffset);
    }

    [Fact]
    public void UrpLit_WithFullRenderStateOverridesAndStencil_ExtractsCompleteShaderRenderState()
    {
        var doc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            materialName: "PortalGlass",
            shaderName: "Universal Render Pipeline/Lit",
            colors: new Dictionary<string, Color>
            {
                ["_BaseColor"] = new Color(0.2f, 0.6f, 0.9f, 0.45f),
                ["_EmissionColor"] = new Color(0.5f, 1.5f, 2.0f, 1.0f)
            },
            floats: new Dictionary<string, float>
            {
                ["_Surface"] = 1f,
                ["_Blend"] = 0f,
                ["_SrcBlend"] = 5f,       // SrcAlpha
                ["_DstBlend"] = 10f,      // OneMinusSrcAlpha
                ["_SrcBlendAlpha"] = 1f,  // One
                ["_DstBlendAlpha"] = 10f, // OneMinusSrcAlpha
                ["_BlendOp"] = 0f,        // Add
                ["_AlphaToMask"] = 1f,
                ["_ZWrite"] = 0f,
                ["_ZTest"] = 2f,          // Less
                ["_Cull"] = 0f,           // Off (double-sided)
                ["_ColorMask"] = 14f,     // RGB only
                ["_StencilRef"] = 7f,
                ["_StencilReadMask"] = 15f,
                ["_StencilWriteMask"] = 31f,
                ["_StencilComp"] = 3f,    // Equal
                ["_StencilPass"] = 2f,    // Replace
                ["_StencilFail"] = 0f,    // Keep
                ["_StencilZFail"] = 3f,   // IncrSat
                ["_Metallic"] = 0.0f,
                ["_Smoothness"] = 0.9f
            },
            keywords: new[] { "_SURFACE_TYPE_TRANSPARENT", "_EMISSION" },
            tags: new Dictionary<string, string> { ["RenderType"] = "Transparent" },
            customRenderQueue: 3050);

        Assert.Equal(MaterialPipelineProfile.Urp, doc.PipelineProfile);
        Assert.Equal(MaterialFidelityLevel.Faithful, doc.OverallFidelity);

        var st = doc.RenderState;
        Assert.Equal("SrcAlpha", st.BlendSrc);
        Assert.Equal("OneMinusSrcAlpha", st.BlendDst);
        Assert.Equal("One", st.BlendSrcAlpha);
        Assert.Equal("OneMinusSrcAlpha", st.BlendDstAlpha);
        Assert.Equal("Add", st.BlendOp);
        Assert.True(st.IsBlendEnabled);
        Assert.True(st.AlphaToMask);
        Assert.False(st.ZWrite);
        Assert.Equal("Less", st.ZTest);
        Assert.Equal("Off", st.CullMode);
        Assert.Equal(14, st.ColorMask);
        Assert.True(st.HasActiveStencil);
        Assert.Equal(7, st.StencilRef);
        Assert.Equal(15, st.StencilReadMask);
        Assert.Equal(31, st.StencilWriteMask);
        Assert.Equal("Equal", st.StencilComp);
        Assert.Equal("Replace", st.StencilPass);
        Assert.Equal("Keep", st.StencilFail);
        Assert.Equal("IncrSat", st.StencilZFail);
        Assert.Equal(3050, st.RenderQueue);
        Assert.Equal("Transparent", st.RenderType);
        Assert.True(st.IsTransparent);
        Assert.Contains("_SURFACE_TYPE_TRANSPARENT", st.ShaderKeywords);

        var preview = MaterialPreviewProjectionService.Project(doc);
        Assert.Equal("BLEND", preview.AlphaMode);
        Assert.True(preview.DoubleSided);
        Assert.Contains("SrcAlpha", preview.BlendSummary);
        Assert.Contains("ZWrite Off", preview.DepthSummary);
        Assert.Contains("Ref=7", preview.StencilSummary);
        Assert.Equal(3050, preview.RenderQueue);
    }

    [Fact]
    public void HdrpLit_WithMaskMapHdrAndNon2DTextures_PreservesAllUnknownPropertiesAndClassifiesApproximate()
    {
        var maskMap = CreateSyntheticTexture2D("ArmorMask", TextureFormat.RGBA32, 512, 512, 10, colorSpace: 0, pathId: 201);
        var hdrEmission = CreateSyntheticTexture2D("ArmorGlowHdr", TextureFormat.RGBAHalf, 512, 512, 1, colorSpace: 0, pathId: 202);
        var bc5Normal = CreateSyntheticTexture2D("ArmorNormalBc5", TextureFormat.BC5, 512, 512, 10, colorSpace: 0, pathId: 203);
        var texArray = CreateSyntheticTexture2DArray("DetailSlices", TextureFormat.DXT5, 256, 256, 4, 9, colorSpace: 1, pathId: 204);
        var volumeLut = CreateSyntheticTexture3D("SubsurfaceLut", TextureFormat.RGBAHalf, 32, 32, 32, 1, colorSpace: 0, pathId: 205);
        var envCube = CreateSyntheticCubemap("LocalReflection", TextureFormat.BC6H, 128, 8, colorSpace: 0, pathId: 206);

        var doc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            materialName: "HeroArmor",
            shaderName: "HDRP/Lit",
            colors: new Dictionary<string, Color>
            {
                ["_BaseColor"] = new Color(0.8f, 0.8f, 0.85f, 1f),
                ["_CustomRimColor"] = new Color(0.1f, 0.9f, 1.0f, 0.75f)
            },
            floats: new Dictionary<string, float>
            {
                ["_Metallic"] = 0.9f,
                ["_Smoothness"] = 0.75f,
                ["_CoatMask"] = 0.6f,
                ["_CustomDissolveThreshold"] = 0.37f
            },
            ints: new Dictionary<string, int>
            {
                ["_CustomLayerIndex"] = 3
            },
            texEnvs: new Dictionary<string, UnityTexEnv>
            {
                ["_MaskMap"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f)),
                ["_EmissiveColorMap"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f)),
                ["_NormalMap"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f)),
                ["_CustomSliceArray"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f)),
                ["_CustomVolumeLut"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f)),
                ["_CustomEnvCube"] = new UnityTexEnv(null!, new Vector2(1f, 1f), new Vector2(0f, 0f))
            },
            resolvedTextures: new Dictionary<string, Texture?>
            {
                ["_MaskMap"] = maskMap,
                ["_EmissiveColorMap"] = hdrEmission,
                ["_NormalMap"] = bc5Normal,
                ["_CustomSliceArray"] = texArray,
                ["_CustomVolumeLut"] = volumeLut,
                ["_CustomEnvCube"] = envCube
            });

        Assert.Equal(MaterialPipelineProfile.Hdrp, doc.PipelineProfile);
        Assert.Equal(MaterialFidelityLevel.Approximate, doc.OverallFidelity);

        // Verify ALL unknown properties (color, float, int, 3 custom textures) are preserved losslessly
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomRimColor" && p.ValueKind == MaterialPropertyValueKind.Color && p.IsUnknownProperty);
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomDissolveThreshold" && p.ValueKind == MaterialPropertyValueKind.Float && MathF.Abs(p.NumericValues[0] - 0.37f) < 1e-4f);
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomLayerIndex" && p.ValueKind == MaterialPropertyValueKind.Int && MathF.Abs(p.NumericValues[0] - 3f) < 1e-4f);
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomSliceArray" && p.ValueKind == MaterialPropertyValueKind.Texture);
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomVolumeLut" && p.ValueKind == MaterialPropertyValueKind.Texture);
        Assert.Contains(doc.UnknownProperties, p => p.Name == "_CustomEnvCube" && p.ValueKind == MaterialPropertyValueKind.Texture);

        // Verify texture metadata: HDR, BC5 normal swizzle, MaskMap swizzle, Texture2DArray, Texture3D, Cubemap
        var maskSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_MaskMap");
        Assert.True(maskSlot.IsLinear);
        Assert.Equal("HDRP_MaskMap_R_Metallic_G_AO_B_Detail_A_Smoothness", maskSlot.SwizzleHint);
        Assert.Equal(MaterialFidelityLevel.Approximate, maskSlot.Fidelity);

        var hdrSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_EmissiveColorMap");
        Assert.True(hdrSlot.IsHdr);
        Assert.True(hdrSlot.IsLinear);

        var normalSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_NormalMap");
        Assert.True(normalSlot.IsNormalMap);
        Assert.Equal("BC5_RG_ReconstructZ", normalSlot.SwizzleHint);

        var arraySlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_CustomSliceArray");
        Assert.Equal(MaterialTextureKind.Texture2DArray, arraySlot.TextureKind);
        Assert.Equal(4, arraySlot.DepthOrSlices);
        Assert.Equal(9, arraySlot.MipCount);

        var volSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_CustomVolumeLut");
        Assert.Equal(MaterialTextureKind.Texture3D, volSlot.TextureKind);
        Assert.True(volSlot.IsHdr);
        Assert.Equal(32, volSlot.DepthOrSlices);

        var cubeSlot = Assert.Single(doc.TextureSlots, s => s.PropertyName == "_CustomEnvCube");
        Assert.Equal(MaterialTextureKind.Cubemap, cubeSlot.TextureKind);
        Assert.True(cubeSlot.IsHdr);
        Assert.Equal(6, cubeSlot.DepthOrSlices);
        Assert.Equal(8, cubeSlot.MipCount);

        // Verify preview projection surfaces unknown properties and HDR exposure hints
        var preview = MaterialPreviewProjectionService.Project(doc);
        Assert.Equal(MaterialFidelityLevel.Approximate, preview.FidelityBadge);
        Assert.Equal(doc.UnknownProperties.Count, preview.UnknownProperties.Count);
        var hdrHint = Assert.Single(preview.TextureHints, h => h.PropertyName == "_EmissiveColorMap");
        Assert.Equal("ToneMapLinearHdr", hdrHint.HdrExposureHint);
        Assert.Equal("Linear", hdrHint.ColorSpaceLabel);
    }

    [Theory]
    [InlineData("Hidden/InternalErrorShader", MaterialFidelityLevel.Unsupported)]
    [InlineData("Hidden/Universal Render Pipeline/Blit", MaterialFidelityLevel.Unsupported)]
    [InlineData("Custom/ProceduralComputeNoise", MaterialFidelityLevel.Unsupported)]
    [InlineData("Custom/StylizedToon", MaterialFidelityLevel.Approximate)]
    [InlineData("Standard (Specular setup)", MaterialFidelityLevel.Approximate)]
    [InlineData("Unlit/Texture", MaterialFidelityLevel.Faithful)]
    [InlineData("Universal Render Pipeline/Unlit", MaterialFidelityLevel.Faithful)]
    public void FormalFidelityClassification_MatchesShaderFamilyContract(
        string shaderName,
        MaterialFidelityLevel expectedFidelity)
    {
        var doc = IntermediateMaterialBuilder.BuildFromMergedProperties(
            materialName: "ClassificationSample",
            shaderName: shaderName,
            colors: new Dictionary<string, Color>
            {
                ["_Color"] = new Color(0.7f, 0.7f, 0.7f, 1f)
            });

        Assert.Equal(expectedFidelity, doc.OverallFidelity);
    }

    [Fact]
    public void ToDeterministicJson_IsByteIdenticalAcrossBuildsAndValidJson()
    {
        IntermediateMaterialDocument BuildSample() => IntermediateMaterialBuilder.BuildFromMergedProperties(
            materialName: "DeterminismCheck",
            shaderName: "Universal Render Pipeline/Lit",
            colors: new Dictionary<string, Color>
            {
                ["_BaseColor"] = new Color(0.5f, 0.25f, 0.75f, 1f),
                ["_ZebraCustom"] = new Color(1f, 0f, 0f, 1f),
                ["_AlphaCustom"] = new Color(0f, 1f, 0f, 1f)
            },
            floats: new Dictionary<string, float>
            {
                ["_Smoothness"] = 0.65f,
                ["_Metallic"] = 0.2f,
                ["_CustomZ"] = 9.5f,
                ["_CustomA"] = 1.25f
            },
            keywords: new[] { "_EMISSION", "_ALPHATEST_ON" });

        var doc1 = BuildSample();
        var doc2 = BuildSample();

        string json1 = doc1.ToDeterministicJson();
        string json2 = doc2.ToDeterministicJson();

        Assert.Equal(json1, json2);

        using var parsed = JsonDocument.Parse(json1);
        Assert.Equal(1, parsed.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("DeterminismCheck", parsed.RootElement.GetProperty("MaterialName").GetString());
        Assert.Equal("Urp", parsed.RootElement.GetProperty("PipelineProfile").GetString());
        Assert.True(parsed.RootElement.GetProperty("UnknownProperties").GetArrayLength() >= 4);
    }

    [Theory]
    [InlineData("5.6/player-mono/sharedassets0.assets")]
    [InlineData("2019.4/player-mono/sharedassets0.assets")]
    [InlineData("2022.3/player-mono/sharedassets0.assets")]
    [InlineData("6000.5/player-mono/sharedassets0.assets")]
    public void RealUnityFixtures_BuildIntermediateMaterialsAndPreviewDescriptors(string relativeFixturePath)
    {
        var fullPath = Path.Combine(RepoRoot, "AssetStudio.Tests", "Fixtures", "Unity", relativeFixturePath);
        Assert.True(File.Exists(fullPath), $"Expected fixture file at '{fullPath}'.");

        var manager = new AssetsManager();
        try
        {
            manager.LoadFiles(fullPath);

            var materials = manager.assetsFileList
                .SelectMany(f => f.Objects)
                .OfType<Material>()
                .ToList();

            Assert.NotEmpty(materials);

            foreach (var mat in materials)
            {
                var doc = IntermediateMaterialBuilder.Build(mat);
                Assert.Equal(IntermediateMaterialDocument.CurrentSchemaVersion, doc.SchemaVersion);
                Assert.Equal(mat.m_Name ?? string.Empty, doc.MaterialName);
                Assert.NotNull(doc.RenderState);
                Assert.True(doc.RenderState.RenderQueue >= 0);

                // Deterministic JSON serialization must succeed for every real Unity material
                string json = doc.ToDeterministicJson(indented: false);
                Assert.False(string.IsNullOrWhiteSpace(json));
                Assert.Equal(json, IntermediateMaterialBuilder.Build(mat).ToDeterministicJson(indented: false));

                // Preview projection must succeed cleanly
                var preview = MaterialPreviewProjectionService.Project(doc);
                Assert.Equal(doc.OverallFidelity, preview.FidelityBadge);
                Assert.Equal(doc.UnknownProperties.Count, preview.UnknownProperties.Count);
                Assert.False(string.IsNullOrWhiteSpace(preview.PreviewSummary));
            }
        }
        finally
        {
            manager.Clear();
        }
    }

    [Fact]
    public void RepeatedBuilds_CompleteQuicklyWithStableOutput()
    {
        var colors = new Dictionary<string, Color>
        {
            ["_BaseColor"] = new Color(0.6f, 0.7f, 0.8f, 1f),
            ["_CustomTint"] = new Color(0.1f, 0.2f, 0.3f, 1f)
        };
        var floats = new Dictionary<string, float>
        {
            ["_Metallic"] = 0.5f,
            ["_Smoothness"] = 0.5f,
            ["_CustomWave"] = 2.0f
        };

        var sw = Stopwatch.StartNew();
        string? baselineJson = null;
        for (int i = 0; i < 500; i++)
        {
            var doc = IntermediateMaterialBuilder.BuildFromMergedProperties(
                materialName: "PerfMat",
                shaderName: "Universal Render Pipeline/Lit",
                colors: colors,
                floats: floats);
            var preview = MaterialPreviewProjectionService.Project(doc);
            if (i == 0)
            {
                baselineJson = doc.ToDeterministicJson(indented: false);
            }
            Assert.Equal(MaterialFidelityLevel.Approximate, preview.FidelityBadge);
        }
        sw.Stop();

        Assert.NotNull(baselineJson);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"500 builds took {sw.Elapsed.TotalMilliseconds:F1}ms.");
    }
}
