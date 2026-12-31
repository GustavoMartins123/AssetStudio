#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class MaterialGpuAndPreviewParityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void FallbackPbrPs_TranslatesToValidSpirVAndOpenGlGlsl()
    {
        var vsProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrVs);
        var psProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrPs);

        var vk11 = VulkanShaderTargetProfile.DefaultVulkan11;
        var vk12 = vk11 with { TargetApiVersion = VulkanApi.VK_API_VERSION_1_2, MaxSpirVVersion = SpirVConstants.Version15 };
        var vkBindless = vk11 with { SupportsBindlessTextures = true };

        foreach (var (profile, env, label) in new[]
        {
            (vk11, "vulkan1.1", "FallbackPbrPs_vk11"),
            (vk12, "vulkan1.2", "FallbackPbrPs_vk12")
        })
        {
            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(psProg, profile);
            ValidateSpirV(spv, profile.MaxSpirVVersion, env, label);
        }

        ValidateSpirV(
            VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(psProg, vk11, bindless: false),
            vk11.MaxSpirVVersion, "vulkan1.1", "FallbackPbrPs_mdi_nonbindless");
        ValidateSpirV(
            VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(psProg, vkBindless, bindless: true),
            vkBindless.MaxSpirVVersion, "vulkan1.1", "FallbackPbrPs_mdi_bindless");

        var gl45 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            SceneRendererBuiltinShaders.FallbackPbrVs,
            SceneRendererBuiltinShaders.FallbackPbrPs,
            GlslTargetProfile.OpenGl45Core));
        Assert.NotNull(gl45.Fragment);
        Assert.False(string.IsNullOrWhiteSpace(gl45.Fragment!.GlslSource));
        Assert.False(string.IsNullOrWhiteSpace(gl45.Vertex.GlslSource));

        var gl41 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            SceneRendererBuiltinShaders.FallbackPbrVs,
            SceneRendererBuiltinShaders.FallbackPbrPs,
            GlslTargetProfile.OpenGl41Core));
        Assert.NotNull(gl41.Fragment);
        Assert.False(string.IsNullOrWhiteSpace(gl41.Fragment!.GlslSource));
        Assert.True(gl41.CombinedSamplers.Count < 16, $"Expected <16 combined samplers for GL 4.1, got {gl41.CombinedSamplers.Count}.");
        Assert.True(vsProg.Instructions.Count > 0);
    }

    public static TheoryData<ShaderPreviewBackendKind> MaterialBackends
    {
        get
        {
            var cases = new TheoryData<ShaderPreviewBackendKind>();
            if (OperatingSystem.IsWindows())
                cases.Add(ShaderPreviewBackendKind.Direct3D11);
            cases.Add(ShaderPreviewBackendKind.Vulkan);
            cases.Add(ShaderPreviewBackendKind.OpenGL);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(MaterialBackends))]
    public void ExtendedFallbackPbr_AllMaterialFeatures_ProduceVisibleGpuChanges(ShaderPreviewBackendKind backend)
    {
        AssertBackendAvailable(backend);
        const int size = 64;

        var errors = new ConcurrentQueue<string>();
        var prevLogger = Logger.Default;
        Logger.Default = new CapturingErrorLogger(errors);
        try
        {
            using var device = CreateDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

            AddLitQuadMesh(renderer, meshKey: 1, uvMax: 1f);
            AddLitQuadMesh(renderer, meshKey: 2, uvMax: 3f);

            var frontLight = new Scene3DEffectiveLighting(
                KeyLightDirection: NumericsVector3.Normalize(new NumericsVector3(0.05f, -0.72f, 0.69f)),
                KeyLightColor: new NumericsVector3(2.2f, 2.2f, 2.2f),
                FillLightDirection: NumericsVector3.Normalize(new NumericsVector3(0.4f, 0.2f, 0.6f)),
                FillLightColor: new NumericsVector3(0.3f, 0.3f, 0.35f),
                AmbientColor: new NumericsVector3(0.08f, 0.08f, 0.1f),
                UsingSceneLights: true,
                SummaryText: "FrontLit");
            var backLight = frontLight with
            {
                KeyLightDirection = NumericsVector3.Normalize(new NumericsVector3(0.0f, 0.0f, -1.0f)),
                KeyLightColor = new NumericsVector3(3.0f, 3.0f, 3.0f),
                AmbientColor = new NumericsVector3(0.04f, 0.04f, 0.04f),
                FillLightColor = NumericsVector3.Zero
            };

            var frontView = BuildCamera(new NumericsVector3(0f, 0f, 2.5f), NumericsVector3.Zero, size);
            var obliqueView = BuildCamera(new NumericsVector3(1.45f, 0.15f, 2.1f), NumericsVector3.Zero, size);

            var neutralBase = new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.55f, 0.55f, 0.55f, 1f),
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                Metallic: 0.0f,
                Smoothness: 0.4f,
                IsDoubleSided: false);

            byte[] RenderMat(FallbackPbrMaterialData mat, int meshKey, Scene3DEffectiveLighting lighting,
                (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye) cam)
            {
                renderer.SetFallbackMaterial(1, mat);
                var frame = renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: meshKey, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 2.5f, IsFallbackPbr: true)],
                    cam.View, cam.Proj, cam.Eye, size, size, 0f, CancellationToken.None,
                    Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false },
                    lighting, 0.1f, 50f);
                return frame.RgbaPixels;
            }

            // DXT5nm normal map encoding and FlipGreen orientation
            var dxt5Flat = CreateSolidRgbaTexture(4, 4, 255, 128, 255, 128);
            var dxt5Tilted = CreateSolidRgbaTexture(4, 4, 255, 220, 255, 210);
            var dxt5DescGl = new NormalMapDescriptor(NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.OpenGLPositiveY, 1.5f, true, TextureFormat.DXT5, "DXT5nm GL");
            var dxt5DescDx = dxt5DescGl with { VerticalOrientation = NormalMapVerticalOrientation.DirectXNegativeY };
            var pxFlat = RenderMat(neutralBase with { NormalMap = dxt5Flat, NormalMapDescriptor = dxt5DescGl, NormalScale = 1.5f }, 1, frontLight, frontView);
            var pxTiltedGl = RenderMat(neutralBase with { NormalMap = dxt5Tilted, NormalMapDescriptor = dxt5DescGl, NormalScale = 1.5f }, 1, frontLight, frontView);
            var pxTiltedDx = RenderMat(neutralBase with { NormalMap = dxt5Tilted, NormalMapDescriptor = dxt5DescDx, NormalScale = 1.5f }, 1, frontLight, frontView);
            AssertVisibleDiff(pxFlat, pxTiltedGl, $"{backend}/DXT5nm", minMae: 4.0);
            AssertVisibleDiff(pxTiltedGl, pxTiltedDx, $"{backend}/NormalFlipGreen", minMae: 3.0);

            // Object-space normal encoding
            var objNormTex = CreateSolidRgbaTexture(4, 4, 230, 180, 128, 255);
            var objDesc = new NormalMapDescriptor(NormalMapEncoding.ObjectSpaceRgb, NormalMapSpace.ObjectSpace, NormalMapVerticalOrientation.OpenGLPositiveY, 1f, false, TextureFormat.RGBA32, "ObjectSpace");
            var pxBase = RenderMat(neutralBase, 1, frontLight, frontView);
            var pxObjNorm = RenderMat(neutralBase with { NormalMap = objNormTex, NormalMapDescriptor = objDesc }, 1, frontLight, frontView);
            AssertVisibleDiff(pxBase, pxObjNorm, $"{backend}/ObjectSpaceNormal", minMae: 4.0);

            // Specular workflow with tinted specular F0
            var pxSpec = RenderMat(neutralBase with
            {
                BaseColorLinear = new NumericsVector4(0.15f, 0.15f, 0.15f, 1f),
                Smoothness = 0.85f,
                IsSpecularWorkflow = true,
                SpecularColorLinear = new NumericsVector3(0.95f, 0.35f, 0.1f)
            }, 1, frontLight, frontView);
            var pxDielectric = RenderMat(neutralBase with
            {
                BaseColorLinear = new NumericsVector4(0.15f, 0.15f, 0.15f, 1f),
                Smoothness = 0.85f
            }, 1, frontLight, frontView);
            AssertVisibleDiff(pxDielectric, pxSpec, $"{backend}/SpecularWorkflow", minMae: 2.0);

            // Clear coat secondary lobe (dark matte base + mirror-aligned camera hits the specular peak on N=(0,0,1))
            var coatView = BuildCamera(new NumericsVector3(-0.10f, 1.44f, 1.38f), NumericsVector3.Zero, size);
            var coatBase = neutralBase with { BaseColorLinear = new NumericsVector4(0.04f, 0.04f, 0.04f, 1f), Smoothness = 0.25f };
            var pxNoCoat = RenderMat(coatBase with { ClearCoat = 0f }, 1, frontLight, coatView);
            var pxWithCoat = RenderMat(coatBase with { ClearCoat = 1.0f, ClearCoatRoughness = 0.18f }, 1, frontLight, coatView);
            AssertVisibleDiff(pxNoCoat, pxWithCoat, $"{backend}/ClearCoat", minMae: 1.5);

            // Detail albedo and detail normal
            var detailRed = CreateSolidRgbaTexture(4, 4, 255, 0, 0, 255) with { Srgb = true };
            var detailNorm = CreateSolidRgbaTexture(4, 4, 220, 210, 140, 255);
            var pxDetAlbedo = RenderMat(neutralBase with { DetailAlbedoMap = detailRed, DetailAlbedoScale = 1.8f }, 1, frontLight, frontView);
            var pxDetNormal = RenderMat(neutralBase with { DetailNormalMap = detailNorm, DetailNormalScale = 1.5f }, 1, frontLight, frontView);
            AssertVisibleDiff(pxBase, pxDetAlbedo, $"{backend}/DetailAlbedo", minMae: 4.0);
            AssertVisibleDiff(pxBase, pxDetNormal, $"{backend}/DetailNormal", minMae: 2.0);

            // Height/parallax UV offset
            var parallaxSplitTex = CreateLeftRightSplitTexture(32, 32);
            var heightHigh = CreateSolidRgbaTexture(4, 4, 255, 255, 255, 255);
            var parallaxView = BuildCamera(new NumericsVector3(1.1f, 0.1f, 0.85f), NumericsVector3.Zero, size);
            var pxNoParallax = RenderMat(neutralBase with { BaseMap = parallaxSplitTex, HeightMap = heightHigh, ParallaxScale = 0f }, 2, frontLight, parallaxView);
            var pxParallax = RenderMat(neutralBase with { BaseMap = parallaxSplitTex, HeightMap = heightHigh, ParallaxScale = 0.25f }, 2, frontLight, parallaxView);
            AssertVisibleDiff(pxNoParallax, pxParallax, $"{backend}/HeightParallax", minMae: 3.0);

            // Backlit transmission and subsurface scattering
            var pxBackBase = RenderMat(neutralBase with { BaseColorLinear = new NumericsVector4(0.6f, 0.6f, 0.6f, 1f) }, 1, backLight, frontView);
            var pxTrans = RenderMat(neutralBase with { BaseColorLinear = new NumericsVector4(0.6f, 0.6f, 0.6f, 1f), Transmission = 0.9f, Ior = 1.5f }, 1, backLight, frontView);
            var pxSss = RenderMat(neutralBase with { BaseColorLinear = new NumericsVector4(0.6f, 0.6f, 0.6f, 1f), SubsurfaceMask = 0.95f, SubsurfaceColorLinear = new NumericsVector3(1f, 0.2f, 0.1f) }, 1, backLight, frontView);
            AssertVisibleDiff(pxBackBase, pxTrans, $"{backend}/Transmission", minMae: 4.0);
            AssertVisibleDiff(pxBackBase, pxSss, $"{backend}/SubsurfaceScattering", minMae: 4.0);

            // OcclusionStrength attenuation (isolate ambient/indirect lighting where physically-based AO applies)
            var ambientLight = frontLight with
            {
                KeyLightColor = NumericsVector3.Zero,
                FillLightColor = NumericsVector3.Zero,
                AmbientColor = new NumericsVector3(0.85f, 0.85f, 0.85f)
            };
            var darkAoMask = CreateSolidRgbaTexture(4, 4, 0, 20, 0, 200);
            var pxOcc0 = RenderMat(neutralBase with { MaskMap = darkAoMask, MaskMode = FallbackMaskPackingMode.OcclusionOnly, OcclusionStrength = 0f }, 1, ambientLight, frontView);
            var pxOcc1 = RenderMat(neutralBase with { MaskMap = darkAoMask, MaskMode = FallbackMaskPackingMode.OcclusionOnly, OcclusionStrength = 1f }, 1, ambientLight, frontView);
            AssertVisibleDiff(pxOcc0, pxOcc1, $"{backend}/OcclusionStrength", minMae: 2.0);

            // Mask modes 5, 6, 7, 8, 9
            var maskModes = new[]
            {
                (FallbackMaskPackingMode.OrmRoughnessMetallic, CreateSolidRgbaTexture(4, 4, 20, 230, 230, 255), "Mask5_ORM"),
                (FallbackMaskPackingMode.UnitySpecGloss, CreateSolidRgbaTexture(4, 4, 240, 80, 30, 240), "Mask6_SpecGloss"),
                (FallbackMaskPackingMode.RmaRoughnessMetallicAo, CreateSolidRgbaTexture(4, 4, 230, 230, 20, 255), "Mask7_RMA"),
                (FallbackMaskPackingMode.MraoMetallicRoughnessAo, CreateSolidRgbaTexture(4, 4, 230, 230, 20, 255), "Mask8_MRAO"),
                (FallbackMaskPackingMode.AlbedoAlphaSmoothness, CreateSolidRgbaTexture(4, 4, 180, 180, 180, 240), "Mask9_AlbedoAlpha")
            };
            foreach (var (mode, tex, label) in maskModes)
            {
                var matMode = mode == FallbackMaskPackingMode.AlbedoAlphaSmoothness
                    ? neutralBase with { BaseMap = tex, MaskMode = mode, SmoothnessFromAlbedoAlpha = true, Smoothness = 1f }
                    : neutralBase with { MaskMap = tex, MaskMode = mode, OcclusionStrength = 1f, Smoothness = 1f, Metallic = 1f };
                var modeView = mode == FallbackMaskPackingMode.AlbedoAlphaSmoothness ? coatView : frontView;
                var pxMode = RenderMat(matMode, 1, frontLight, modeView);
                var pxNoMode = RenderMat(neutralBase with { MaskMode = FallbackMaskPackingMode.None, BaseMap = mode == FallbackMaskPackingMode.AlbedoAlphaSmoothness ? tex : null }, 1, frontLight, modeView);
                AssertVisibleDiff(pxNoMode, pxMode, $"{backend}/{label}", minMae: 1.5);
            }

            // Samplers: Clamp vs Repeat on UV [0..3], Point vs Trilinear on high-frequency checkerboard.
            var samplerBase = neutralBase with { BaseColorLinear = NumericsVector4.One, IsUnlit = true };
            var clampView = BuildCamera(new NumericsVector3(0f, 0f, 1.75f), NumericsVector3.Zero, size);
            var filterView = BuildCamera(new NumericsVector3(1.0f, 0.1f, 1.3f), NumericsVector3.Zero, size);
            var splitTex = CreateLeftRightSplitTexture(16, 16);
            var pxClamp = RenderMat(samplerBase with
            {
                BaseMap = splitTex,
                BaseSampler = new MaterialSamplerSettings(1, 1, 1, 1, 1, 0f, true)
            }, 2, frontLight, clampView);
            var pxRepeat = RenderMat(samplerBase with
            {
                BaseMap = splitTex,
                BaseSampler = new MaterialSamplerSettings(0, 0, 0, 1, 1, 0f, true)
            }, 2, frontLight, clampView);
            AssertVisibleDiff(pxClamp, pxRepeat, $"{backend}/ClampVsRepeat", minMae: 15.0);

            var checker = CreateCheckerTexture(64, 64);
            var pxPoint = RenderMat(samplerBase with
            {
                BaseMap = checker with { Filter = 0 },
                UvScaleOffset = new NumericsVector4(3.3f, 3.3f, 0.13f, 0.17f),
                BaseSampler = new MaterialSamplerSettings(0, 0, 0, 0, 1, 0f, true)
            }, 2, frontLight, filterView);
            var pxTrilinear = RenderMat(samplerBase with
            {
                BaseMap = checker with { Filter = 2, Anisotropy = 8 },
                UvScaleOffset = new NumericsVector4(3.3f, 3.3f, 0.13f, 0.17f),
                BaseSampler = new MaterialSamplerSettings(0, 0, 0, 2, 8, 0f, true)
            }, 2, frontLight, filterView);
            AssertVisibleDiff(pxPoint, pxTrilinear, $"{backend}/PointVsTrilinear", minMae: 5.0);

            Assert.Empty(errors);
        }
        finally
        {
            Logger.Default = prevLogger;
        }
    }

    [Fact]
    public void ExtendedFallbackPbr_CrossBackendParity_MatchesClosely()
    {
        AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        const int size = 64;
        var errors = new ConcurrentQueue<string>();
        var prevLogger = Logger.Default;
        Logger.Default = new CapturingErrorLogger(errors);
        try
        {
            var lighting = new Scene3DEffectiveLighting(
                KeyLightDirection: NumericsVector3.Normalize(new NumericsVector3(-0.4f, 0.5f, 0.76f)),
                KeyLightColor: new NumericsVector3(2.0f, 1.9f, 1.8f),
                FillLightDirection: NumericsVector3.Normalize(new NumericsVector3(0.5f, 0.2f, 0.5f)),
                FillLightColor: new NumericsVector3(0.35f, 0.35f, 0.45f),
                AmbientColor: new NumericsVector3(0.12f, 0.12f, 0.14f),
                UsingSceneLights: true,
                SummaryText: "Parity");
            var cam = BuildCamera(new NumericsVector3(0.35f, 0.1f, 2.4f), NumericsVector3.Zero, size);

            var extendedMat = new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.65f, 0.5f, 0.35f, 1f),
                EmissionColorLinear: new NumericsVector4(0.15f, 0.05f, 0.0f, 1f),
                UvScaleOffset: new NumericsVector4(2f, 2f, 0.1f, 0.2f),
                Metallic: 0.4f,
                Smoothness: 0.72f,
                NormalScale: 1.25f,
                OcclusionStrength: 0.8f,
                IsDoubleSided: true,
                BaseMap: CreateVerticalStripesTexture(16, 16),
                NormalMap: CreateSolidRgbaTexture(4, 4, 255, 175, 255, 165))
            {
                DetailAlbedoMap = CreateSolidRgbaTexture(4, 4, 210, 225, 240, 255),
                DetailNormalMap = CreateSolidRgbaTexture(4, 4, 190, 145, 130, 255),
                BaseSampler = new MaterialSamplerSettings(0, 1, 0, 1, 4, 0f, true),
                NormalSampler = new MaterialSamplerSettings(2, 2, 0, 1, 4, 0f, true),
                NormalMapDescriptor = new NormalMapDescriptor(NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.DirectXNegativeY, 1.25f, true, TextureFormat.DXT5, "DXT5nm DX"),
                DetailUvScaleOffset = new NumericsVector4(3f, 3f, 0f, 0f),
                DetailAlbedoScale = 1.15f,
                DetailNormalScale = 0.8f,
                ClearCoat = 0.65f,
                ClearCoatRoughness = 0.12f,
                Anisotropy = 0.35f
            };

            byte[] RenderOn(ShaderPreviewBackendKind backend)
            {
                using var device = CreateDevice(backend);
                using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
                AddLitQuadMesh(renderer, meshKey: 1, uvMax: 1f);
                renderer.SetFallbackMaterial(1, extendedMat);
                var frame = renderer.Render(
                    [new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 2.4f, IsFallbackPbr: true)],
                    cam.View, cam.Proj, cam.Eye, size, size, 0f, CancellationToken.None,
                    Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false },
                    lighting, 0.1f, 50f);
                return frame.RgbaPixels;
            }

            var vk = RenderOn(ShaderPreviewBackendKind.Vulkan);
            var gl = RenderOn(ShaderPreviewBackendKind.OpenGL);

            if (OperatingSystem.IsWindows())
            {
                AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
                var d3d = RenderOn(ShaderPreviewBackendKind.Direct3D11);
                double maeD3dVk = ComputeMaeRgb(d3d, vk);
                double maeD3dGl = ComputeMaeRgb(d3d, gl);
                _output.WriteLine($"Extended PBR parity MAE (0..255): D3D11-VK={maeD3dVk:F3}, D3D11-GL={maeD3dGl:F3}");
                Assert.True(maeD3dVk <= 4.0, $"D3D11 vs Vulkan MAE too high: {maeD3dVk:F3}");
                Assert.True(maeD3dGl <= 6.0, $"D3D11 vs OpenGL MAE too high: {maeD3dGl:F3}");
            }
            double maeVkGl = ComputeMaeRgb(vk, gl);
            _output.WriteLine($"Extended PBR parity MAE (0..255): VK-GL={maeVkGl:F3}");
            Assert.True(maeVkGl <= 6.0, $"Vulkan vs OpenGL MAE too high: {maeVkGl:F3}");
            Assert.Empty(errors);
        }
        finally
        {
            Logger.Default = prevLogger;
        }
    }

    [Fact]
    public void ExtendedFallbackPbr_VulkanMdiBatch_MatchesReferenceOutput()
    {
        var referenceBackend = OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.OpenGL;
        AssertBackendAvailable(referenceBackend);
        AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);

        const int size = 64;
        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NumericsVector3.Normalize(new NumericsVector3(-0.3f, 0.45f, 0.84f)),
            KeyLightColor: new NumericsVector3(2.0f, 2.0f, 2.0f),
            FillLightDirection: NumericsVector3.Normalize(new NumericsVector3(0.4f, 0.1f, 0.5f)),
            FillLightColor: new NumericsVector3(0.25f, 0.25f, 0.3f),
            AmbientColor: new NumericsVector3(0.1f, 0.1f, 0.12f),
            UsingSceneLights: true,
            SummaryText: "MdiParity");
        var cam = BuildCamera(new NumericsVector3(0f, 0f, 3.8f), NumericsVector3.Zero, size);

        var standardMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.4f, 0.55f, 0.7f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.35f,
            IsDoubleSided: true);
        var extendedMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.25f, 0.25f, 0.25f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.85f,
            IsDoubleSided: true,
            NormalMap: CreateSolidRgbaTexture(4, 4, 255, 200, 255, 190))
        {
            DetailAlbedoMap = CreateSolidRgbaTexture(4, 4, 240, 120, 60, 255),
            IsSpecularWorkflow = true,
            SpecularColorLinear = new NumericsVector3(0.95f, 0.5f, 0.15f),
            ClearCoat = 0.9f,
            ClearCoatRoughness = 0.08f,
            DetailAlbedoScale = 1.4f,
            NormalSampler = new MaterialSamplerSettings(0, 0, 0, 0, 1, 0f, true),
            NormalMapDescriptor = new NormalMapDescriptor(NormalMapEncoding.Dxt5nm, NormalMapSpace.TangentSpace, NormalMapVerticalOrientation.DirectXNegativeY, 1.3f, true, TextureFormat.DXT5, "DXT5nm DX")
        };

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, NumericsMatrix4x4.CreateTranslation(-1.2f, 0f, 0f), 3.8f, IsFallbackPbr: true),
            new(1, 1, 1, NumericsMatrix4x4.CreateTranslation(-0.4f, 0.6f, 0f), 3.8f, IsFallbackPbr: true),
            new(2, 2, 1, NumericsMatrix4x4.CreateTranslation(0.6f, 0f, 0f), 3.8f, IsFallbackPbr: true),
            new(3, 2, 1, NumericsMatrix4x4.CreateTranslation(1.2f, -0.5f, 0f), 3.8f, IsFallbackPbr: true)
        ];

        byte[] RenderScene(ShaderPreviewBackendKind backend)
        {
            using var device = CreateDevice(backend);
            using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
            AddLitQuadMesh(renderer, meshKey: 1, uvMax: 1f, halfExtent: 0.45f);
            renderer.SetFallbackMaterial(1, standardMat);
            renderer.SetFallbackMaterial(2, extendedMat);
            var frame = renderer.Render(
                draws, cam.View, cam.Proj, cam.Eye, size, size, 0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false },
                lighting, 0.1f, 50f);
            return frame.RgbaPixels;
        }

        double mae = ComputeMaeRgb(RenderScene(referenceBackend), RenderScene(ShaderPreviewBackendKind.Vulkan));
        _output.WriteLine($"Vulkan MDI mixed standard+extended vs {referenceBackend} MAE = {mae:F3}");
        Assert.True(mae <= 4.0, $"Expected Vulkan MDI mixed batch to match {referenceBackend} closely, got MAE={mae:F3}.");
    }

    private static void ValidateSpirV(byte[] spirv, uint maxSpirVVersion, string targetEnv, string label)
    {
        var validation = SpirVBinaryValidator.Validate(
            spirv,
            new SpirVValidationOptions(
                MaxSpirVVersion: maxSpirVVersion,
                ExpectedExecutionModel: SpirVExecutionModel.Fragment,
                ExpectedEntryPoint: "main",
                RequireStrictStringTermination: true));
        Assert.True(validation.InstructionCount > 0, $"{label}: expected instructions.");
        bool extOk = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diag, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available on PATH.");
        Assert.True(extOk, $"spirv-val ({targetEnv}) failed for {label}: {diag}");
    }

    private static void AssertBackendAvailable(ShaderPreviewBackendKind backend)
    {
        switch (backend)
        {
            case ShaderPreviewBackendKind.Direct3D11:
                Assert.True(OperatingSystem.IsWindows(), "Direct3D 11 requires Windows.");
                Assert.True(D3D11PreviewDevice.IsSupportedOnCurrentHost(), "Direct3D 11 device is unavailable.");
                break;
            case ShaderPreviewBackendKind.Vulkan:
                Assert.True(VulkanPreviewDevice.IsAvailable(out string? vkDiag, forceSoftware: false), $"Vulkan device unavailable: {vkDiag}");
                break;
            case ShaderPreviewBackendKind.OpenGL:
                Assert.True(OpenGlOffscreenContext.IsAvailable(out string? glDiag), $"OpenGL context unavailable: {glDiag}");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend), backend, null);
        }
    }

    private static IShaderPreviewDevice CreateDevice(ShaderPreviewBackendKind backend) =>
        GraphicsTestProfile.CreateDevice(backend);

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Proj, NumericsVector3 Eye) BuildCamera(
        NumericsVector3 position,
        NumericsVector3 target,
        int size)
    {
        var view = NumericsMatrix4x4.CreateLookAt(position, target, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        _ = size;
        return ShaderPreviewRenderer.ConvertSceneCamera(view, proj, position);
    }

    private static void AddLitQuadMesh(
        ShaderPreviewRenderer.SceneRenderer renderer,
        int meshKey,
        float uvMax,
        float halfExtent = 1f)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( halfExtent, -halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(uvMax, 0f, uvMax, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( halfExtent,  halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(uvMax, uvMax, uvMax, uvMax), BlendWeights: NumericsVector4.UnitX),
            new(new(-halfExtent,  halfExtent, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, uvMax, 0f, uvMax), BlendWeights: NumericsVector4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 2u, 1u, 0u, 3u, 2u]);
    }

    private static ShaderPreviewTexture CreateSolidRgbaTexture(int width, int height, byte r, byte g, byte b, byte a)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static ShaderPreviewTexture CreateVerticalStripesTexture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool bright = ((x / 2) & 1) == 0;
                int o = (y * width + x) * 4;
                pixels[o] = bright ? (byte)230 : (byte)30;
                pixels[o + 1] = bright ? (byte)180 : (byte)60;
                pixels[o + 2] = bright ? (byte)50 : (byte)210;
                pixels[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static ShaderPreviewTexture CreateHorizontalGradientTexture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte v = (byte)(x * 255 / Math.Max(1, width - 1));
                int o = (y * width + x) * 4;
                pixels[o] = v;
                pixels[o + 1] = v;
                pixels[o + 2] = v;
                pixels[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static ShaderPreviewTexture CreateLeftRightSplitTexture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool left = x < width / 2;
                int o = (y * width + x) * 4;
                pixels[o] = left ? (byte)240 : (byte)20;
                pixels[o + 1] = 20;
                pixels[o + 2] = left ? (byte)20 : (byte)240;
                pixels[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static ShaderPreviewTexture CreateCheckerTexture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte c = ((x ^ y) & 1) == 0 ? (byte)255 : (byte)0;
                int o = (y * width + x) * 4;
                pixels[o] = c;
                pixels[o + 1] = c;
                pixels[o + 2] = c;
                pixels[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, Filter: 0, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static double ComputeMaeRgb(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        double sum = 0.0;
        int channels = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            channels += 3;
        }
        return channels > 0 ? sum / channels : 0.0;
    }

    private void AssertVisibleDiff(byte[] a, byte[] b, string label, double minMae)
    {
        double mae = ComputeMaeRgb(a, b);
        _output.WriteLine($"{label}: MAE = {mae:F3} / 255");
        Assert.True(mae >= minMae, $"Expected visible GPU difference for {label} (MAE >= {minMae:F2}), got {mae:F3}.");
    }

    private sealed class CapturingErrorLogger(ConcurrentQueue<string> errors) : ILogger
    {
        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent == LoggerEvent.Error)
            {
                errors.Enqueue(message);
            }
        }
    }
}
