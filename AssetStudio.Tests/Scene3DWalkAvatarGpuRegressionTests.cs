#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DWalkAvatarGpuRegressionTests(ITestOutputHelper output)
{
    public enum TestGpuBackend
    {
        Direct3D11,
        Vulkan
    }

    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private static bool IsD3D11Available() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

    private bool TryCreateBackend(
        TestGpuBackend backend,
        out IDisposable? device,
        out D3D11ShaderPreviewRenderer.SceneRenderer? renderer,
        out Scene3DShaderRenderOptions opts)
    {
        device = null;
        renderer = null;
        opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableGpuOcclusionCulling = true,
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false
        };

        if (backend == TestGpuBackend.Direct3D11)
        {
            if (!IsD3D11Available())
            {
                _output.WriteLine("Skipping live Direct3D11 GPU test: backend unavailable on current host.");
                return false;
            }

            var d3d = new D3D11PreviewDevice();
            device = d3d;
            renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(d3d);
            return true;
        }

        var (available, reason) = VulkanAvailability.Value;
        if (!available)
        {
            _output.WriteLine($"Skipping live Vulkan GPU test: {reason}");
            return false;
        }

        var vk = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false));
        device = vk;
        renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(vk);
        opts = opts with
        {
            RequireCpuReadback = true,
            ReuseReadbackBuffer = true
        };
        return true;
    }

    [Fact]
    public void WalkAvatarBuiltinShaders_All9TranslateToSpirVAndGlsl_WithUInt32BlendIndices()
    {
        Assert.Equal(9, WalkAvatarBuiltinShaders.AllShaders.Count);
        Assert.Equal(5, WalkAvatarBuiltinShaders.AllPipelines.Count);
        Assert.Contains(
            WalkAvatarBuiltinShaders.VertexAttributes,
            a => a.SemanticName == "BLENDINDICES"
                && a.SemanticIndex == 0
                && a.ByteOffset == 80
                && a.ComponentCount == 4
                && a.Format == PreviewVertexAttributeFormat.UInt32);

        foreach (var shader in WalkAvatarBuiltinShaders.AllShaders)
        {
            var parsed = DxbcParser.Parse(shader.Bytecode);
            byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(parsed, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spirv.Length >= 20, $"{shader.Name}: translated SPIR-V is too small ({spirv.Length} bytes).");
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(0, 4));
            Assert.Equal(0x07230203u, magic);
            _output.WriteLine($"{shader.Name} SPIR-V: {spirv.Length} bytes");
        }

        foreach (var pipe in WalkAvatarBuiltinShaders.AllPipelines)
        {
            foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
            {
                var translated = DxbcToGlslTranslator.TranslateGraphics(
                    new DxbcGraphicsTranslationRequest(pipe.VertexBytecode, pipe.FragmentBytecode, profile));
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.Contains("gl_Position", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.NotNull(translated.Fragment);
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Fragment!.GlslSource, StringComparison.Ordinal);
                Assert.Contains("void main()", translated.Fragment.GlslSource, StringComparison.Ordinal);
                _output.WriteLine($"{pipe.Name} GLSL {profile.GlslVersion}: VS={translated.Vertex.GlslSource.Length}ch, PS={translated.Fragment.GlslSource.Length}ch");
            }
        }
    }

    [Fact]
    public void SceneRendererBuiltinShaders_HasNoWalkAvatarOrOutlineHacks_AndAll13TranslateCleanly()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string path = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "SceneRendererBuiltinShaders.cs");
        string source = File.ReadAllText(path);

        Assert.DoesNotContain("WalkAvatar", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IsWalkAvatar", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FLAG_WALK_AVATAR", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Outline", source, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(13, SceneRendererBuiltinShaders.AllShaders.Count);
        Assert.Equal(9, SceneRendererBuiltinShaders.AllPipelines.Count);

        foreach (var shader in SceneRendererBuiltinShaders.AllShaders)
        {
            Assert.DoesNotContain("WalkAvatar", shader.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Outline", shader.Name, StringComparison.OrdinalIgnoreCase);

            var parsed = DxbcParser.Parse(shader.Bytecode);
            byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(parsed, VulkanShaderTargetProfile.DefaultVulkan11);
            Assert.True(spirv.Length >= 20, $"{shader.Name}: translated SPIR-V is too small ({spirv.Length} bytes).");
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(0, 4));
            Assert.Equal(0x07230203u, magic);
        }

        foreach (var pipe in SceneRendererBuiltinShaders.AllPipelines)
        {
            foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
            {
                var translated = DxbcToGlslTranslator.TranslateGraphics(
                    new DxbcGraphicsTranslationRequest(pipe.VertexBytecode, pipe.FragmentBytecode, profile));
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.Contains("gl_Position", translated.Vertex.GlslSource, StringComparison.Ordinal);
                Assert.NotNull(translated.Fragment);
                Assert.StartsWith($"#version {profile.GlslVersion} core", translated.Fragment!.GlslSource, StringComparison.Ordinal);
                Assert.Contains("void main()", translated.Fragment.GlslSource, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_ToonIsBrightUnderOverheadShadow_AndDiffersFromPbr(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 256;
        const int height = 256;

        var quadVerts = CreateFrontQuadVertices(-0.45f, 0.45f, 0.2f, 1.4f, z: 0f);
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        var whiteMat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: NVector4.One,
            MetallicFactor: 0f,
            RoughnessFactor: 0.45f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);

        var toonPayload = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 100,
            Vertices: quadVerts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, quadIndices)],
            Materials: [whiteMat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0.8f, 0f),
            WorldBoundsExtentUnity: new NVector3(0.45f, 0.6f, 0.1f),
            ViewDepth: 2.3f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0f,
            HasExplicitLighting: true,
            LightDirUnity: NVector3.Normalize(new NVector3(0.15f, 0.35f, 0.92f)),
            LightColor: new NVector3(1.55f, 1.50f, 1.42f),
            AmbientSky: new NVector3(0.52f, 0.58f, 0.68f),
            AmbientGround: new NVector3(0.24f, 0.22f, 0.20f));
        var pbrPayload = toonPayload with { ShadingMode = WalkCharacterShadingMode.Pbr };

        // Overhead shadow caster directly between the sun and the avatar position.
        var casterMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.15f, 0.15f, 0.18f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);
        var groundMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.35f, 0.38f, 0.42f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);

        renderer!.SetFallbackMaterial(-1, groundMat);
        renderer.SetFallbackMaterial(-2, casterMat);
        AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 5f, y: 0f);
        AddHorizontalGroundQuad(renderer, meshKey: 2, halfExtent: 3f, y: 2.6f);

        Scene3DShaderDraw[] sceneDraws =
        [
            new(0, -1, 1, NMatrix.Identity, 2.3f, true, CastShadows: 0, ReceiveShadows: 1, WorldCenterUnity: NVector3.Zero, WorldBoundsExtentUnity: new NVector3(5f, 0.05f, 5f)),
            new(1, -2, 2, NMatrix.Identity, 2.3f, true, CastShadows: 1, ReceiveShadows: 0, WorldCenterUnity: new NVector3(0f, 2.6f, 0.5f), WorldBoundsExtentUnity: new NVector3(3f, 0.05f, 3f))
        ];

        var eyeRH = new NVector3(0f, 0.8f, 2.3f);
        var targetRH = new NVector3(0f, 0.8f, 0f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, targetRH, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        var sun = new Scene3DLightInfo(
            "OverheadSun",
            LightType.Directional,
            NVector3.Normalize(new NVector3(0.05f, -0.92f, -0.38f)),
            NVector3.One,
            2.2f,
            0f,
            true,
            ShadowType: 2,
            ShadowStrength: 1f);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eyeRH);

        renderer.ClearWalkAvatar();
        var emptyFrame = renderer.Render(sceneDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.05f, 100f);
        byte[] emptyPixels = emptyFrame.RgbaPixels.ToArray();

        renderer.SetWalkAvatar(toonPayload);
        var toonFrame = renderer.Render(sceneDraws, view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, lighting, 0.05f, 100f);
        byte[] toonPixels = toonFrame.RgbaPixels.ToArray();

        renderer.SetWalkAvatar(pbrPayload);
        var pbrFrame = renderer.Render(sceneDraws, view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, lighting, 0.05f, 100f);
        byte[] pbrPixels = pbrFrame.RgbaPixels.ToArray();

        var (toonR, toonG, toonB, toonLuma, toonCount) = MeasureMaskedColor(toonPixels, emptyPixels, width, height, diffThreshold: 6);
        var (pbrR, pbrG, pbrB, pbrLuma, pbrCount) = MeasureMaskedColor(pbrPixels, emptyPixels, width, height, diffThreshold: 6);
        int toonVsPbrDiff = CountDifferentPixels(toonPixels, pbrPixels, threshold: 4);

        _output.WriteLine(
            $"{backend} Toon vs Pbr under overhead shadow: toonPx={toonCount} rgb=({toonR:F1},{toonG:F1},{toonB:F1}) luma={toonLuma:F1} | pbrPx={pbrCount} rgb=({pbrR:F1},{pbrG:F1},{pbrB:F1}) luma={pbrLuma:F1} | diffPx={toonVsPbrDiff}");

        Assert.True(toonCount > 2000, $"Expected > 2000 lit Toon avatar pixels, got {toonCount}.");
        Assert.True(pbrCount > 2000, $"Expected > 2000 lit PBR avatar pixels, got {pbrCount}.");
        Assert.True(toonLuma >= 180.0, $"Expected bright Toon luminance >= 180 under overhead shadow (no shadow/ACES crush), got {toonLuma:F1}.");
        Assert.True(toonVsPbrDiff > 500, $"Expected Toon and PBR shading modes to produce distinct pixels, got {toonVsPbrDiff} diffs.");
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_ExplicitLightDirAndLocalPointLight_MeasurablyLightBody(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 200;
        const int height = 200;

        var quadVerts = CreateFrontQuadVertices(-0.5f, 0.5f, 0.2f, 1.2f, z: 0f);
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        var whiteMat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: NVector4.One,
            MetallicFactor: 0f,
            RoughnessFactor: 0.5f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);

        var frontLitPayload = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 101,
            Vertices: quadVerts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, quadIndices)],
            Materials: [whiteMat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0.7f, 0f),
            WorldBoundsExtentUnity: new NVector3(0.5f, 0.5f, 0.1f),
            ViewDepth: 2.2f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Pbr,
            OutlineWidthMeters: 0f,
            HasExplicitLighting: true,
            LightDirUnity: NVector3.Normalize(new NVector3(0.05f, 0.10f, 0.99f)),
            LightColor: new NVector3(1.8f, 1.8f, 1.8f),
            AmbientSky: new NVector3(0.08f, 0.08f, 0.10f),
            AmbientGround: new NVector3(0.04f, 0.04f, 0.05f));

        var backLitPayload = frontLitPayload with
        {
            LightDirUnity = NVector3.Normalize(new NVector3(0f, -0.10f, -0.99f))
        };

        var localLight = new Scene3DWalkAvatarLocalLight(
            PositionLH: new NVector3(0f, 0.7f, 0.75f),
            Range: 5.0f,
            Color: new NVector3(4.0f, 0.35f, 0.15f));
        var pointLitPayload = backLitPayload with
        {
            LocalLights = [localLight],
            LocalLightCount = 1
        };

        var eyeRH = new NVector3(0f, 0.7f, 2.2f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, new NVector3(0f, 0.7f, 0f), NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        opts = opts with { EnableShadows = false, EnableGpuOcclusionCulling = false };

        renderer!.ClearWalkAvatar();
        var emptyFrame = renderer.Render([], view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.05f, 100f);
        byte[] emptyPixels = emptyFrame.RgbaPixels.ToArray();

        renderer.SetWalkAvatar(frontLitPayload);
        byte[] frontPixels = renderer.Render([], view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(backLitPayload);
        byte[] backPixels = renderer.Render([], view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(pointLitPayload);
        byte[] pointPixels = renderer.Render([], view, proj, eye, width, height, 0.048f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        var (_, _, _, frontLuma, frontPx) = MeasureMaskedColor(frontPixels, emptyPixels, width, height, diffThreshold: 2);
        var (backR, _, _, backLuma, _) = MeasureRegionColor(backPixels, width, height, x0: 70, y0: 70, x1: 130, y1: 130);
        var (ptR, ptG, ptB, ptLuma, _) = MeasureRegionColor(pointPixels, width, height, x0: 70, y0: 70, x1: 130, y1: 130);
        int pointDiffPx = CountDifferentPixels(backPixels, pointPixels, threshold: 4);

        _output.WriteLine(
            $"{backend} ExplicitLighting/PointLight: frontPx={frontPx} frontLuma={frontLuma:F1} backLuma={backLuma:F1} backR={backR:F1} | pointRGB=({ptR:F1},{ptG:F1},{ptB:F1}) pointLuma={ptLuma:F1} pointDiffPx={pointDiffPx}");

        Assert.True(frontPx > 1000, $"Expected > 1000 front-lit avatar pixels, got {frontPx}.");
        Assert.True(frontLuma > backLuma + 40.0, $"Expected front-lit LightDirUnity ({frontLuma:F1}) to be much brighter than back-lit ({backLuma:F1}).");
        Assert.True(ptR > backR + 25.0, $"Expected red local point light to boost R channel (backR={backR:F1}, ptR={ptR:F1}).");
        Assert.True(ptR > ptG + 15.0 && ptR > ptB + 15.0, $"Expected red-dominant point light tint, got ({ptR:F1},{ptG:F1},{ptB:F1}).");
        Assert.True(pointDiffPx > 500, $"Expected local point light to affect > 500 pixels, got {pointDiffPx}.");
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkCharacter_RendersSmoothOutline_SkipsOutlineInPbr_AndBoneShiftMovesPixels(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        string? glbPath = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
        Assert.False(string.IsNullOrWhiteSpace(glbPath), "WalkAvatar.glb must exist in Assets.");
        Assert.True(File.Exists(glbPath), $"WalkAvatar.glb missing at '{glbPath}'.");

        using var _dev = device;
        using var _ren = renderer!;
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath!);
        Assert.True(asset.HasCpuGeometry);
        Assert.True(asset.JointCount > 1);

        var animator = new Scene3DWalkCharacterAnimator(asset);
        animator.EvaluateBindPose();

        var thickToon = BuildWalkCharacterPayload(asset, animator, WalkCharacterShadingMode.Toon, outlineWidthMeters: 0.008f) with
        {
            HasExplicitLighting = true,
            LightDirUnity = NVector3.Normalize(new NVector3(0.1f, 0.35f, 0.93f)),
            LightColor = new NVector3(1.55f, 1.50f, 1.42f),
            AmbientSky = new NVector3(0.52f, 0.58f, 0.68f),
            AmbientGround = new NVector3(0.24f, 0.22f, 0.20f)
        };
        var mediumToon = thickToon with { OutlineWidthMeters = 0.0033f };
        var noOutlineToon = thickToon with { OutlineWidthMeters = 0f };
        var thickPbr = thickToon with { ShadingMode = WalkCharacterShadingMode.Pbr, OutlineWidthMeters = 0.008f };
        var noOutlinePbr = thickPbr with { OutlineWidthMeters = 0f };

        Assert.All(thickToon.Vertices, v =>
        {
            Assert.Equal(1f, v.SmoothNormal.W);
            float nLen = new NVector3(v.SmoothNormal.X, v.SmoothNormal.Y, v.SmoothNormal.Z).Length();
            Assert.InRange(nLen, 0.99f, 1.01f);
        });

        // Keep joint 0 at Identity and translate every non-zero joint along +X so a dropped BLENDINDICES attribute
        // (collapsing indices to 0) would leave skinned vertices stationary.
        var shiftedSkin = (NMatrix[])thickToon.SkinMatrices!.Clone();
        var shiftMatrix = NMatrix.CreateTranslation(0.45f, 0f, 0f);
        for (int i = 1; i < shiftedSkin.Length; i++)
        {
            shiftedSkin[i] = shiftMatrix * shiftedSkin[i];
        }
        var shiftedToon = thickToon with { SkinMatrices = shiftedSkin, SkinPoseHash = 42 };

        const int width = 320;
        const int height = 320;
        var eyeRH = new NVector3(0f, 0.95f, 2.25f);
        var targetRH = new NVector3(0f, 0.85f, 0f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, targetRH, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix((float)width / height);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            NVector3.Normalize(new NVector3(0.35f, -0.75f, -0.55f)),
            NVector3.One,
            2.0f,
            0f,
            true,
            ShadowType: 2,
            ShadowStrength: 1f);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eyeRH);

        var groundMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.35f, 0.38f, 0.42f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsDoubleSided: true);

        renderer!.SetFallbackMaterial(-1, groundMat);
        AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 4f, y: 0f);
        var groundDraw = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: -1,
            MeshKey: 1,
            WorldUnity: NMatrix.Identity,
            ViewDepth: 2.25f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 1,
            WorldCenterUnity: NVector3.Zero,
            WorldBoundsExtentUnity: new NVector3(4f, 0.05f, 4f));

        renderer.ClearWalkAvatar();
        byte[] emptyPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(thickToon);
        byte[] thickToonPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();
        Assert.True(renderer.LastGpuHiZBuildActive, "Expected GPU Hi-Z occlusion culling to be active.");
        Assert.True(renderer.LastIndirectDrawCount > 0, "Expected ground draw to execute via indirect draw.");

        renderer.SetWalkAvatar(mediumToon);
        byte[] mediumToonPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.024f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(noOutlineToon);
        byte[] noOutlineToonPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(thickPbr);
        byte[] thickPbrPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.040f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(noOutlinePbr);
        byte[] noOutlinePbrPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.048f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(shiftedToon);
        byte[] shiftedPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.064f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        int avatarPixels = CountDifferentPixels(emptyPixels, thickToonPixels, threshold: 4);
        var (_, _, _, avatarLuma, _) = MeasureMaskedColor(thickToonPixels, emptyPixels, width, height, diffThreshold: 6);
        int thickVsOffToon = CountDifferentPixels(noOutlineToonPixels, thickToonPixels, threshold: 4);
        int thickVsMediumToon = CountDifferentPixels(mediumToonPixels, thickToonPixels, threshold: 4);
        int thickVsOffPbr = CountDifferentPixels(noOutlinePbrPixels, thickPbrPixels, threshold: 0);
        int toonVsPbrDiff = CountDifferentPixels(thickToonPixels, thickPbrPixels, threshold: 4);
        int boneShiftDiff = CountDifferentPixels(thickToonPixels, shiftedPixels, threshold: 4);

        _output.WriteLine(
            $"{backend} WalkCharacter: avatarPx={avatarPixels}, avatarLuma={avatarLuma:F1}, thickVsOffToon={thickVsOffToon}, thickVsMedium={thickVsMediumToon}, thickVsOffPbr={thickVsOffPbr}, toonVsPbr={toonVsPbrDiff}, boneShift={boneShiftDiff}");

        Assert.True(avatarPixels > 1000, $"Expected > 1000 avatar pixels drawn, got {avatarPixels}.");
        Assert.True(avatarLuma >= 65.0, $"Expected lit WalkAvatar.glb luminance >= 65.0 (not inside-out/dark), got {avatarLuma:F1}.");
        Assert.True(thickVsOffToon > 10, $"Expected visible Toon outline pixels vs Off, got {thickVsOffToon}.");
        Assert.True(thickVsMediumToon > 0, "Expected Thick (0.008m) vs Medium (0.0033m) outline widths to differ.");
        Assert.Equal(0, thickVsOffPbr);
        Assert.True(toonVsPbrDiff > 500, $"Expected Toon vs PBR character shading to differ, got {toonVsPbrDiff}.");
        Assert.True(boneShiftDiff > 1000, $"Expected bone matrix change to move rendered pixels, got {boneShiftDiff}.");
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_AlphaBlendSkipsOutline_AndContactShadowDarkensGround(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 256;
        const int height = 256;

        // Closed 3D boxes are required because the inverted-hull outline culls front faces.
        // Under ConvertSceneCamera's X-mirror, +X_lh projects to the LEFT half of the screen and -X_lh to the RIGHT.
        var (leftOpaqueVerts, leftIndices) = CreateClosedBoxGeometry(0.35f, 0.95f, 0.25f, 1.15f, -0.15f, 0.15f, vertexOffset: 0u);
        var (rightBlendVerts, rightIndices) = CreateClosedBoxGeometry(-0.95f, -0.35f, 0.25f, 1.15f, -0.15f, 0.15f, vertexOffset: (uint)leftOpaqueVerts.Length);
        var allVerts = new WalkAvatarVertex[leftOpaqueVerts.Length + rightBlendVerts.Length];
        Array.Copy(leftOpaqueVerts, 0, allVerts, 0, leftOpaqueVerts.Length);
        Array.Copy(rightBlendVerts, 0, allVerts, leftOpaqueVerts.Length, rightBlendVerts.Length);

        var opaqueMat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: new NVector4(0.75f, 0.78f, 0.85f, 1f),
            MetallicFactor: 0f,
            RoughnessFactor: 0.45f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);
        var alphaBlendMat = opaqueMat with
        {
            AlphaMode = 2,
            BaseColorFactor = new NVector4(0.75f, 0.78f, 0.85f, 0.55f)
        };

        var contactShadow = new Scene3DWalkContactShadowPayload(
            WorldUnity: NMatrix.CreateScale(0.95f, 1f, 0.95f) * NMatrix.CreateTranslation(0f, 0.01f, 0f),
            WorldCenterUnity: new NVector3(0f, 0.01f, 0f),
            WorldBoundsExtentUnity: new NVector3(0.95f, 0.05f, 0.95f),
            ViewDepth: 2.8f,
            Opacity: 0.85f,
            LeftFootLocalXZ: new NVector2(-0.2f, 0f),
            RightFootLocalXZ: new NVector2(0.2f, 0f),
            LeftFootStrength: 1f,
            RightFootStrength: 1f);

        var mixedPayload = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 200,
            Vertices: allVerts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, leftIndices), new Scene3DWalkAvatarGpuBatch(1, rightIndices)],
            Materials: [opaqueMat, alphaBlendMat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0.7f, 0f),
            WorldBoundsExtentUnity: new NVector3(1f, 0.6f, 0.1f),
            ViewDepth: 2.8f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0.008f,
            ContactShadow: contactShadow,
            HasExplicitLighting: true,
            LightDirUnity: NVector3.Normalize(new NVector3(0.2f, 0.4f, 0.9f)),
            LightColor: new NVector3(1.5f, 1.5f, 1.5f),
            AmbientSky: new NVector3(0.5f, 0.55f, 0.65f),
            AmbientGround: new NVector3(0.25f, 0.23f, 0.21f));

        var groundMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.62f, 0.62f, 0.62f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);

        renderer!.SetFallbackMaterial(-1, groundMat);
        AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 4f, y: 0f);
        var groundDraw = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: -1,
            MeshKey: 1,
            WorldUnity: NMatrix.Identity,
            ViewDepth: 2.8f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 1,
            WorldCenterUnity: NVector3.Zero,
            WorldBoundsExtentUnity: new NVector3(4f, 0.05f, 4f));

        var eyeRH = new NVector3(0f, 1.45f, 2.8f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, new NVector3(0f, 0.25f, 0f), NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        opts = opts with { EnableShadows = false };

        var noOutlineNoContact = mixedPayload with { OutlineWidthMeters = 0f, ContactShadow = null };
        var outlineNoContact = mixedPayload with { ContactShadow = null };

        renderer.SetWalkAvatar(noOutlineNoContact);
        byte[] noOutlinePixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(outlineNoContact);
        byte[] outlinePixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(mixedPayload);
        byte[] withContactPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels.ToArray();

        int opaqueOutlineDiff = CountDifferentPixelsInRegion(noOutlinePixels, outlinePixels, width, height, 0, 0, width / 2, height, threshold: 4);
        int alphaBlendOutlineDiff = CountDifferentPixelsInRegion(noOutlinePixels, outlinePixels, width, height, width / 2, 0, width, height, threshold: 0);
        int contactDiffPixels = CountDifferentPixels(outlinePixels, withContactPixels, threshold: 4);
        var (_, _, _, lumaWithoutContact, _) = MeasureRegionColor(outlinePixels, width, height, 100, 140, 156, 200);
        var (_, _, _, lumaWithContact, _) = MeasureRegionColor(withContactPixels, width, height, 100, 140, 156, 200);

        _output.WriteLine(
            $"{backend} AlphaBlend/ContactShadow: opaqueOutlineDiff={opaqueOutlineDiff}, alphaBlendOutlineDiff={alphaBlendOutlineDiff}, contactDiffPx={contactDiffPixels}, groundLuma={lumaWithoutContact:F1}->{lumaWithContact:F1}");

        Assert.True(opaqueOutlineDiff > 10, $"Expected opaque batch to emit outline pixels, got {opaqueOutlineDiff}.");
        Assert.Equal(0, alphaBlendOutlineDiff);
        Assert.True(contactDiffPixels > 50, $"Expected contact shadow quad to darken ground pixels, got {contactDiffPixels}.");
        Assert.True(lumaWithContact < lumaWithoutContact, $"Expected contact shadow to darken ground ({lumaWithoutContact:F1} -> {lumaWithContact:F1}).");
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_StaticShadowCacheHitsOnPoseChange_AndUpdatesAvatarGroundShadow(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 256;
        const int height = 256;

        // Tall vertical skinned quad (uses bone 1) so shifting skin[1] slides the avatar shadow across the ground
        // while WorldUnity, WorldBoundsExtentUnity, static scene, camera, and sun remain completely unchanged.
        var skinRest = new NMatrix[WalkAvatarBuiltinShaders.MaxSkinJoints];
        var skinShifted = new NMatrix[WalkAvatarBuiltinShaders.MaxSkinJoints];
        Array.Fill(skinRest, NMatrix.Identity);
        Array.Fill(skinShifted, NMatrix.Identity);
        // Under X-mirror, -X moves the avatar and its shadow toward the RIGHT half of the screen away from static pillars at +X.
        skinShifted[1] = NMatrix.CreateTranslation(-0.9f, 0f, 0f);

        var avatarVerts = CreateFrontQuadVertices(-0.22f, 0.22f, 0.05f, 1.35f, z: 0f, blendIndex0: 1u, blendWeight0: 1f);
        uint[] avatarIndices = [0, 1, 2, 0, 2, 3];
        var avatarMat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: new NVector4(0.9f, 0.9f, 0.95f, 1f),
            MetallicFactor: 0f,
            RoughnessFactor: 0.5f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);

        var avatarRest = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 300,
            Vertices: avatarVerts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, avatarIndices)],
            Materials: [avatarMat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0.7f, 0f),
            WorldBoundsExtentUnity: new NVector3(1.5f, 0.7f, 0.5f),
            ViewDepth: 4.5f,
            SkinMatrices: skinRest,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0f,
            SkinPoseHash: 10);
        var avatarShifted = avatarRest with { SkinMatrices = skinShifted, SkinPoseHash = 11 };

        var groundMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.72f, 0.72f, 0.72f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.15f,
            IsDoubleSided: true);
        var pillarMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.55f, 0.45f, 0.40f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);

        renderer!.SetFallbackMaterial(-1, groundMat);
        renderer.SetFallbackMaterial(-2, pillarMat);
        AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 6f, y: 0f);
        // Distinct mesh keys prevent instancing collapse so cold shadow build draws all 4 static pillars + avatar (>= 5).
        AddVerticalQuad(renderer, meshKey: 2, minX: -0.25f, maxX: 0.25f, minY: 0f, maxY: 1.8f, z: 0f);
        AddVerticalQuad(renderer, meshKey: 3, minX: -0.25f, maxX: 0.25f, minY: 0f, maxY: 1.8f, z: 0f);
        AddVerticalQuad(renderer, meshKey: 4, minX: -0.25f, maxX: 0.25f, minY: 0f, maxY: 1.8f, z: 0f);
        AddVerticalQuad(renderer, meshKey: 5, minX: -0.25f, maxX: 0.25f, minY: 0f, maxY: 1.8f, z: 0f);

        Scene3DShaderDraw[] sceneDraws =
        [
            new(0, -1, 1, NMatrix.Identity, 4.5f, true, CastShadows: 0, ReceiveShadows: 1, WorldCenterUnity: NVector3.Zero, WorldBoundsExtentUnity: new NVector3(6f, 0.05f, 6f)),
            new(1, -2, 2, NMatrix.CreateTranslation(1.7f, 0f, -0.2f), 4.5f, true, CastShadows: 1, ReceiveShadows: 1, WorldCenterUnity: new NVector3(1.7f, 0.9f, -0.2f), WorldBoundsExtentUnity: new NVector3(0.3f, 0.9f, 0.1f)),
            new(2, -2, 3, NMatrix.CreateTranslation(2.5f, 0f, -0.6f), 4.5f, true, CastShadows: 1, ReceiveShadows: 1, WorldCenterUnity: new NVector3(2.5f, 0.9f, -0.6f), WorldBoundsExtentUnity: new NVector3(0.3f, 0.9f, 0.1f)),
            new(3, -2, 4, NMatrix.CreateTranslation(1.7f, 0f, -1.2f), 4.5f, true, CastShadows: 1, ReceiveShadows: 1, WorldCenterUnity: new NVector3(1.7f, 0.9f, -1.2f), WorldBoundsExtentUnity: new NVector3(0.3f, 0.9f, 0.1f)),
            new(4, -2, 5, NMatrix.CreateTranslation(2.5f, 0f,  0.4f), 4.5f, true, CastShadows: 1, ReceiveShadows: 1, WorldCenterUnity: new NVector3(2.5f, 0.9f,  0.4f), WorldBoundsExtentUnity: new NVector3(0.3f, 0.9f, 0.1f))
        ];

        // Elevated camera looking across the ground shadow plane behind the standing avatar and static pillars.
        var eyeRH = new NVector3(0f, 3.6f, 4.2f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, new NVector3(0f, 0.2f, -0.8f), NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        // Light coming from front-left-above so shadows fall cleanly back-right across the visible ground.
        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            NVector3.Normalize(new NVector3(0.50f, -0.68f, -0.54f)),
            NVector3.One,
            2.2f,
            0f,
            true,
            ShadowType: 2,
            ShadowStrength: 1f);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eyeRH);

        opts = opts with { EnableGpuOcclusionCulling = false };

        // Frame 0: cold build (4 static casters + 1 Walk Avatar caster).
        renderer.SetWalkAvatar(avatarRest);
        byte[] restPixels = renderer.Render(sceneDraws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();
        bool coldHit = renderer.LastFrameDirShadowCacheHit;
        int coldDraws = renderer.LastFrameDirShadowDrawCount;

        // Frame 1: identical pose -> cache hit with zero shadow draws.
        _ = renderer.Render(sceneDraws, view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, lighting, 0.05f, 100f);
        bool sameHit = renderer.LastFrameDirShadowCacheHit;
        int sameDraws = renderer.LastFrameDirShadowDrawCount;

        // Frame 2: only SkinMatrices + SkinPoseHash changed -> static shadow cache HIT, only Walk Avatar shadow re-draws!
        renderer.SetWalkAvatar(avatarShifted);
        byte[] shiftedPixels = renderer.Render(sceneDraws, view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();
        bool shiftedHit = renderer.LastFrameDirShadowCacheHit;
        int shiftedDraws = renderer.LastFrameDirShadowDrawCount;

        // Camera looks from (0, 3.6, 4.2) toward (0, 0.2, -0.8) with X-mirror:
        // - Static pillars at +X_lh cast shadows in the left half (x ~ 10..90).
        // - Rest avatar body projects near x ~ 120..136; its ground shadow projects to x ~ 145..175, y ~ 115..180.
        // - Shifted avatar body projects near x ~ 153..172; its ground shadow projects to x ~ 178..220, y ~ 115..180.
        int shiftedShadowRegionDiff = CountDifferentPixelsInRegion(restPixels, shiftedPixels, width, height, x0: 178, y0: 115, x1: 225, y1: 185, threshold: 4);

        // Verify the static left-side pillar shadow stayed unchanged after restoring _staticShadowMap.
        int leftStaticDiff = CountDifferentPixelsInRegion(restPixels, shiftedPixels, width, height, x0: 10, y0: 40, x1: 90, y1: 140, threshold: 4);

        // Confirm shadows really exist on pure ground (no avatar body overlap) at both poses.
        renderer.ClearWalkAvatar();
        byte[] noAvatarPixels = renderer.Render(sceneDraws, view, proj, eye, width, height, 0.048f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();
        int restAvatarShadowDiff = CountDifferentPixelsInRegion(noAvatarPixels, restPixels, width, height, x0: 145, y0: 115, x1: 175, y1: 185, threshold: 4);
        int shiftedAvatarShadowDiff = CountDifferentPixelsInRegion(noAvatarPixels, shiftedPixels, width, height, x0: 178, y0: 115, x1: 225, y1: 185, threshold: 4);

        _output.WriteLine(
            $"{backend} ShadowCache: cold(hit={coldHit},draws={coldDraws}) same(hit={sameHit},draws={sameDraws}) shifted(hit={shiftedHit},draws={shiftedDraws}) | shiftedShadowRegionDiff={shiftedShadowRegionDiff}, leftStaticDiff={leftStaticDiff}, restShadowPx={restAvatarShadowDiff}, shiftedShadowPx={shiftedAvatarShadowDiff}");

        Assert.False(coldHit, "Expected cold first frame to miss directional shadow cache.");
        Assert.True(coldDraws >= 5, $"Expected cold rebuild to draw 4 static casters + avatar (>= 5), got {coldDraws}.");
        Assert.True(sameHit, "Expected identical pose frame to hit directional shadow cache.");
        Assert.Equal(0, sameDraws);
        Assert.True(shiftedHit, "Expected pose-only change to HIT static directional shadow cache (no full static scene rebuild).");
        Assert.Equal(1, shiftedDraws);
        Assert.True(shiftedDraws < coldDraws, "Expected animated avatar shadow update to draw strictly fewer casters than full rebuild.");
        Assert.True(restAvatarShadowDiff > 50, $"Expected avatar to cast visible directional shadow onto ground at rest, got {restAvatarShadowDiff}.");
        Assert.True(shiftedAvatarShadowDiff > 50, $"Expected avatar to cast visible directional shadow onto ground after pose shift, got {shiftedAvatarShadowDiff}.");
        Assert.True(shiftedShadowRegionDiff > 50, $"Expected animated avatar ground shadow to move when SkinMatrices changed, got {shiftedShadowRegionDiff}.");
        Assert.Equal(0, leftStaticDiff);
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_SkinnedQuadWithNonZeroUInt32BlendIndex_MovesUnderGpuOcclusionCulling(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 128;
        const int height = 128;
        const uint nonZeroBone = 5u;

        var verts = CreateFrontQuadVertices(-0.6f, 0.6f, -0.6f, 0.6f, z: 0f, blendIndex0: nonZeroBone, blendWeight0: 1f);
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var redMat = new Scene3DWalkAvatarMaterialData(
            BaseColorFactor: new NVector4(1f, 0.05f, 0.05f, 1f),
            MetallicFactor: 0f,
            RoughnessFactor: 0.3f,
            Region: WalkCharacterMaterialRegion.Default,
            AlphaMode: 0,
            AlphaCutoff: 0.5f,
            DoubleSided: true,
            BaseColorMap: null,
            MetallicRoughnessMap: null,
            NormalMap: null);

        var skinRest = new NMatrix[WalkAvatarBuiltinShaders.MaxSkinJoints];
        var skinMoved = new NMatrix[WalkAvatarBuiltinShaders.MaxSkinJoints];
        Array.Fill(skinRest, NMatrix.Identity);
        Array.Fill(skinMoved, NMatrix.Identity);
        skinMoved[nonZeroBone] = NMatrix.CreateTranslation(10f, 0f, 0f);

        var payloadRest = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 400,
            Vertices: verts,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, indices)],
            Materials: [redMat],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: NVector3.Zero,
            WorldBoundsExtentUnity: new NVector3(0.6f, 0.6f, 0.1f),
            ViewDepth: 2.5f,
            SkinMatrices: skinRest,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0f,
            SkinPoseHash: 1,
            HasExplicitLighting: true,
            LightDirUnity: NVector3.Normalize(new NVector3(0f, 0.2f, 0.98f)),
            LightColor: new NVector3(1.6f, 1.6f, 1.6f),
            AmbientSky: new NVector3(0.6f, 0.6f, 0.6f),
            AmbientGround: new NVector3(0.4f, 0.4f, 0.4f));
        var payloadMoved = payloadRest with { SkinMatrices = skinMoved, SkinPoseHash = 2 };

        var groundMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.15f, 0.15f, 0.20f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.2f,
            IsDoubleSided: true);
        renderer!.SetFallbackMaterial(-1, groundMat);
        AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 4f, y: -1.5f);
        var groundDraw = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: -1,
            MeshKey: 1,
            WorldUnity: NMatrix.Identity,
            ViewDepth: 2.5f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 1,
            WorldCenterUnity: new NVector3(0f, -1.5f, 0f),
            WorldBoundsExtentUnity: new NVector3(4f, 0.05f, 4f));

        var eyeRH = new NVector3(0f, 0f, 2.5f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, NVector3.Zero, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.1f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        renderer.SetWalkAvatar(payloadRest);
        byte[] restPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.1f, 100f).RgbaPixels.ToArray();
        Assert.True(renderer.LastGpuHiZBuildActive);
        Assert.True(renderer.LastIndirectDrawCount > 0);

        renderer.SetWalkAvatar(payloadMoved);
        byte[] movedPixels = renderer.Render([groundDraw], view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, null, 0.1f, 100f).RgbaPixels.ToArray();

        int redRest = CountRedDominantPixels(restPixels);
        int redMoved = CountRedDominantPixels(movedPixels);
        _output.WriteLine($"{backend} SkinnedQuad bone[{nonZeroBone}]: restRed={redRest}, movedRed={redMoved}, indirect={renderer.LastIndirectDrawCount}");

        Assert.True(redRest > 500, $"Expected > 500 red pixels at rest pose, got {redRest}.");
        Assert.Equal(0, redMoved);
    }

    [Theory]
    [InlineData(TestGpuBackend.Direct3D11)]
    [InlineData(TestGpuBackend.Vulkan)]
    public void LiveGpu_WalkAvatar_ProceduralCapsuleMode_RendersCleanlyWithOutlineAndGpuOcclusionCulling(TestGpuBackend backend)
    {
        if (!TryCreateBackend(backend, out var device, out var renderer, out var opts))
        {
            return;
        }

        using var _dev = device;
        using var _ren = renderer!;

        const int width = 256;
        const int height = 256;

        var capsule = new ProceduralCapsuleAvatarDescriptor(0.35f, 1.75f);
        var basePayload = BuildCapsulePayload(capsule, outlineWidthMeters: 0.008f);
        var noOutlinePayload = basePayload with { OutlineWidthMeters = 0f };

        var eyeRH = new NVector3(0f, 0.95f, 2.5f);
        var targetRH = new NVector3(0f, 0.875f, 0f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, targetRH, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            NVector3.Normalize(new NVector3(0.4f, -0.7f, -0.5f)),
            NVector3.One,
            2.0f,
            0f,
            true,
            ShadowType: 2,
            ShadowStrength: 1f);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eyeRH);

        renderer!.ClearWalkAvatar();
        byte[] emptyPixels = renderer.Render([], view, proj, eye, width, height, 0f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(basePayload);
        byte[] outlinedPixels = renderer.Render([], view, proj, eye, width, height, 0.016f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        renderer.SetWalkAvatar(noOutlinePayload);
        byte[] noOutlinePixels = renderer.Render([], view, proj, eye, width, height, 0.032f, CancellationToken.None, opts, lighting, 0.05f, 100f).RgbaPixels.ToArray();

        int capsulePixels = CountDifferentPixels(emptyPixels, outlinedPixels, threshold: 4);
        int outlineDiffPixels = CountDifferentPixels(noOutlinePixels, outlinedPixels, threshold: 4);
        _output.WriteLine($"{backend} Capsule: capsulePx={capsulePixels}, outlineDiffPx={outlineDiffPixels}");

        Assert.True(capsulePixels > 1000, $"Expected > 1000 single-sided capsule pixels, got {capsulePixels}.");
        Assert.True(outlineDiffPixels > 10, $"Expected visible outline pixels on capsule, got {outlineDiffPixels}.");
    }

    [Fact]
    public void ComputeScene3DShaderRenderSignature_ChangesWhenWalkAvatarStateLightingOrContactShadowChanges()
    {
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "WalkAvatarSigScene" };
        var view = NMatrix.CreateLookAt(new NVector3(0f, 1.5f, 4f), NVector3.Zero, NVector3.UnitY);
        var proj = new FreeFlyCameraState().ComputeProjectionMatrix(16f / 9f);
        var draws = Array.Empty<Scene3DShaderDraw>();

        var avatar = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 7,
            Vertices: [],
            Batches: [],
            Materials: [],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: NVector3.Zero,
            WorldBoundsExtentUnity: NVector3.One,
            ViewDepth: 4f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: 0.004f,
            SkinPoseHash: 100);

        var requestNoAvatar = new Scene3DShaderViewRequest(
            view, proj, new NVector3(0f, 1.5f, 4f), 1280, 720, snapshot, [], WalkAvatar: null);
        var requestBase = requestNoAvatar with { WalkAvatar = avatar };

        int sigNoAvatar = MainWindow.ComputeScene3DShaderRenderSignature(requestNoAvatar, Scene3DDisplayMode.LitPbr, draws);
        int sigBase = MainWindow.ComputeScene3DShaderRenderSignature(requestBase, Scene3DDisplayMode.LitPbr, draws);
        int sigSame = MainWindow.ComputeScene3DShaderRenderSignature(requestBase, Scene3DDisplayMode.LitPbr, draws);
        int sigModeChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ShadingMode = WalkCharacterShadingMode.Pbr } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigPoseChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { SkinPoseHash = 101 } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigOutlineChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { OutlineWidthMeters = 0.008f } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigWorldChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { WorldUnity = NMatrix.CreateTranslation(1.25f, 0f, -0.5f) } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigGeometryChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { GeometryVersion = 8 } },
            Scene3DDisplayMode.LitPbr,
            draws);

        Assert.Equal(sigBase, sigSame);
        Assert.NotEqual(sigNoAvatar, sigBase);
        Assert.NotEqual(sigBase, sigModeChanged);
        Assert.NotEqual(sigBase, sigPoseChanged);
        Assert.NotEqual(sigBase, sigOutlineChanged);
        Assert.NotEqual(sigBase, sigWorldChanged);
        Assert.NotEqual(sigBase, sigGeometryChanged);

        var localLight = new Scene3DWalkAvatarLocalLight(new NVector3(1f, 1.5f, 0.5f), 6f, new NVector3(2f, 1f, 0.5f));
        var litAvatar = avatar with
        {
            HasExplicitLighting = true,
            LightDirUnity = NVector3.Normalize(new NVector3(0.3f, 0.8f, 0.4f)),
            LightColor = new NVector3(1.5f, 1.4f, 1.3f),
            AmbientSky = new NVector3(0.5f, 0.55f, 0.65f),
            AmbientGround = new NVector3(0.2f, 0.2f, 0.2f),
            LocalLights = [localLight],
            LocalLightCount = 1
        };
        int sigLitBase = MainWindow.ComputeScene3DShaderRenderSignature(requestBase with { WalkAvatar = litAvatar }, Scene3DDisplayMode.LitPbr, draws);
        int sigLightDir = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { LightDirUnity = NVector3.Normalize(new NVector3(-0.6f, 0.5f, 0.2f)) } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigLightColor = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { LightColor = new NVector3(0.8f, 1.0f, 1.4f) } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigAmbientSky = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { AmbientSky = new NVector3(0.2f, 0.3f, 0.4f) } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigAmbientGround = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { AmbientGround = new NVector3(0.4f, 0.3f, 0.2f) } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigLocalLightChanged = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { LocalLights = [localLight with { Color = new NVector3(0.2f, 2f, 0.2f) }] } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigLocalLightCount = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = litAvatar with { LocalLightCount = 0 } },
            Scene3DDisplayMode.LitPbr,
            draws);

        Assert.NotEqual(sigBase, sigLitBase);
        Assert.NotEqual(sigLitBase, sigLightDir);
        Assert.NotEqual(sigLitBase, sigLightColor);
        Assert.NotEqual(sigLitBase, sigAmbientSky);
        Assert.NotEqual(sigLitBase, sigAmbientGround);
        Assert.NotEqual(sigLitBase, sigLocalLightChanged);
        Assert.NotEqual(sigLitBase, sigLocalLightCount);

        var contactShadow = new Scene3DWalkContactShadowPayload(
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: NVector3.Zero,
            WorldBoundsExtentUnity: NVector3.One,
            ViewDepth: 4f,
            Opacity: 0.7f,
            LeftFootLocalXZ: new NVector2(-0.15f, 0f),
            RightFootLocalXZ: new NVector2(0.15f, 0f),
            LeftFootStrength: 1f,
            RightFootStrength: 1f);
        int sigWithShadow = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ContactShadow = contactShadow } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigShadowOpacity = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ContactShadow = contactShadow with { Opacity = 0.4f } } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigShadowFeet = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ContactShadow = contactShadow with { LeftFootLocalXZ = new NVector2(-0.25f, 0.1f) } } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigShadowStrength = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ContactShadow = contactShadow with { RightFootStrength = 0.2f } } },
            Scene3DDisplayMode.LitPbr,
            draws);
        int sigShadowWorld = MainWindow.ComputeScene3DShaderRenderSignature(
            requestBase with { WalkAvatar = avatar with { ContactShadow = contactShadow with { WorldUnity = NMatrix.CreateTranslation(0.5f, 0f, 0f) } } },
            Scene3DDisplayMode.LitPbr,
            draws);

        Assert.NotEqual(sigBase, sigWithShadow);
        Assert.NotEqual(sigWithShadow, sigShadowOpacity);
        Assert.NotEqual(sigWithShadow, sigShadowFeet);
        Assert.NotEqual(sigWithShadow, sigShadowStrength);
        Assert.NotEqual(sigWithShadow, sigShadowWorld);
    }

    [Fact]
    public void Scene3DWalkAvatarMaterials_Prepare_ReusesDecodedTexturesWithoutCloning_AndValidatesInputs()
    {
        byte[] albedoPng = CreateSolidPngBytes(2, 2, new SKColor(220, 180, 140, 255));
        byte[] maskPng = CreateSolidPngBytes(2, 2, new SKColor(0, 128, 32, 255));
        byte[][] images = [albedoPng, maskPng];

        WalkCharacterMaterial[] materials =
        [
            new("Body", NVector4.One, 0.1f, 0.6f, BaseColorImageIndex: 0, MetallicRoughnessImageIndex: 1, NormalImageIndex: -1, DoubleSided: false, WalkCharacterMaterialRegion.Default),
            new("Sleeve", new NVector4(0.9f, 0.9f, 0.9f, 1f), 0.2f, 0.5f, BaseColorImageIndex: 0, MetallicRoughnessImageIndex: 1, NormalImageIndex: -1, DoubleSided: true, WalkCharacterMaterialRegion.Default),
            new("ReuseAsMask", NVector4.One, 0f, 0.8f, BaseColorImageIndex: -1, MetallicRoughnessImageIndex: 0, NormalImageIndex: -1, DoubleSided: false, WalkCharacterMaterialRegion.FaceSkin)
        ];

        var prepared = Scene3DWalkAvatarMaterials.Prepare(materials, images);
        Assert.Equal(3, prepared.Length);

        Assert.NotNull(prepared[0].BaseColorMap);
        Assert.True(prepared[0].BaseColorMap!.Srgb);
        Assert.NotNull(prepared[0].MetallicRoughnessMap);
        Assert.False(prepared[0].MetallicRoughnessMap!.Srgb);
        Assert.Null(prepared[0].NormalMap);

        Assert.True(prepared[1].BaseColorMap!.Srgb);
        Assert.False(prepared[1].MetallicRoughnessMap!.Srgb);
        Assert.Same(prepared[0].BaseColorMap!.Pixels, prepared[1].BaseColorMap!.Pixels);
        Assert.Same(prepared[0].MetallicRoughnessMap!.Pixels, prepared[1].MetallicRoughnessMap!.Pixels);

        Assert.Null(prepared[2].BaseColorMap);
        Assert.NotNull(prepared[2].MetallicRoughnessMap);
        Assert.False(prepared[2].MetallicRoughnessMap!.Srgb);
        Assert.Same(prepared[0].BaseColorMap!.Pixels, prepared[2].MetallicRoughnessMap!.Pixels);

        Assert.Throws<InvalidDataException>(() =>
            Scene3DWalkAvatarMaterials.Prepare([materials[0] with { MetallicFactor = 1.5f }], images));
        Assert.Throws<InvalidDataException>(() =>
            Scene3DWalkAvatarMaterials.Prepare([materials[0] with { BaseColorImageIndex = 9 }], images));
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_ClearsIsRenderBusy_BeforeRenderTaskContinuationObservesIt()
    {
        for (int i = 0; i < 10; i++)
        {
            using var failWorker = new Scene3DShaderViewWorker(
                static () => throw new InvalidOperationException("synthetic render failure"));
            bool busyOnFailContinuation = true;
            var failTask = failWorker.ScheduleRender(static (_, _) => 1);
            var observeFail = failTask.ContinueWith(
                _ => busyOnFailContinuation = failWorker.IsRenderBusy,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await failTask);
            await observeFail;
            Assert.False(busyOnFailContinuation, $"Iteration {i}: IsRenderBusy was still true on failure continuation.");
        }

        for (int i = 0; i < 10; i++)
        {
            using var cancelWorker = new Scene3DShaderViewWorker(
                static () => throw new OperationCanceledException());
            bool busyOnCancelContinuation = true;
            var cancelTask = cancelWorker.ScheduleRender(static (_, _) => 1);
            var observeCancel = cancelTask.ContinueWith(
                _ => busyOnCancelContinuation = cancelWorker.IsRenderBusy,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelTask);
            await observeCancel;
            Assert.False(busyOnCancelContinuation, $"Iteration {i}: IsRenderBusy was still true on cancel continuation.");
        }

        if (IsD3D11Available())
        {
            using var okWorker = new Scene3DShaderViewWorker(
                static () => new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice()));
            for (int i = 0; i < 10; i++)
            {
                bool busyOnSuccessContinuation = true;
                var renderTask = okWorker.ScheduleRender(static (_, _) => 42);
                var observeSuccess = renderTask.ContinueWith(
                    _ => busyOnSuccessContinuation = okWorker.IsRenderBusy,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                Assert.Equal(42, await renderTask);
                await observeSuccess;
                Assert.False(busyOnSuccessContinuation, $"Iteration {i}: IsRenderBusy was still true on success continuation.");
                Assert.False(okWorker.IsRenderBusy);
            }
        }
    }

    [Fact]
    public void WorkspaceTabs_Scene3DSaveAndRestore_PreservesCameraPoseWalkModeAndThirdPersonState()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"assetstudio-walktab-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storePath = Path.Combine(tempDir, "workspace-productivity.json");
            var firstPersonState = new WorkspaceTabScene3DState
            {
                SceneTitle = "Cathedral_FP",
                SceneSerializedFileName = "level1",
                SceneCacheKey = "path:Assets/Scenes/Cathedral_FP.unity|orig:1111",
                EntireScene = true,
                HasCameraPose = true,
                CameraPosX = 3.25f,
                CameraPosY = 1.7f,
                CameraPosZ = -9.5f,
                CameraYaw = 0.85f,
                CameraPitch = -0.18f,
                CameraMoveSpeed = 12.0,
                IsWalkModeEnabled = true,
                IsThirdPersonWalkCamera = false,
                IsShaderViewEnabled = true
            };
            var thirdPersonState = new WorkspaceTabScene3DState
            {
                SceneTitle = "Courtyard_TP",
                SceneSerializedFileName = "level2",
                SceneCacheKey = "path:Assets/Scenes/Courtyard_TP.unity|orig:2222",
                EntireScene = true,
                HasCameraPose = true,
                CameraPosX = -14.0f,
                CameraPosY = 5.5f,
                CameraPosZ = 22.0f,
                CameraYaw = -2.1f,
                CameraPitch = -0.35f,
                CameraMoveSpeed = 6.5,
                IsWalkModeEnabled = true,
                IsThirdPersonWalkCamera = true,
                IsShaderViewEnabled = true
            };

            var store = new WorkspaceProductivityStore(storePath);
            using (var tabs = new WorkspaceTabsViewModel(store, initialProjectKey: "proj-walk-restore"))
            {
                Assert.True(tabs.ApplyScene3DContext(firstPersonState, "Cathedral_FP", "Scene 3D"));
                var fpTab = tabs.ActiveTab!;

                var tpTab = tabs.OpenNewTab();
                Assert.True(tabs.ApplyScene3DContext(thirdPersonState, "Courtyard_TP", "Scene 3D"));

                _ = tabs.OpenNewTab();
                Assert.True(tabs.ActivateTab(fpTab));
                Assert.True(tabs.ActivateTab(tpTab));
                tabs.SaveToStore();
            }

            var reloadedStore = new WorkspaceProductivityStore(storePath);
            using var reloaded = new WorkspaceTabsViewModel(reloadedStore, initialProjectKey: "proj-walk-restore");
            Assert.Equal(3, reloaded.TabCount);

            var restoredFp = reloaded.Tabs[0].Scene3DState;
            Assert.NotNull(restoredFp);
            Assert.True(restoredFp!.HasCameraPose);
            Assert.Equal(3.25f, restoredFp.CameraPosX);
            Assert.Equal(1.7f, restoredFp.CameraPosY);
            Assert.Equal(-9.5f, restoredFp.CameraPosZ);
            Assert.Equal(0.85f, restoredFp.CameraYaw);
            Assert.Equal(-0.18f, restoredFp.CameraPitch);
            Assert.Equal(12.0, restoredFp.CameraMoveSpeed);
            Assert.True(restoredFp.IsWalkModeEnabled);
            Assert.False(restoredFp.IsThirdPersonWalkCamera);
            Assert.True(restoredFp.IsShaderViewEnabled);

            var restoredTp = reloaded.Tabs[1].Scene3DState;
            Assert.NotNull(restoredTp);
            Assert.True(restoredTp!.HasCameraPose);
            Assert.Equal(-14.0f, restoredTp.CameraPosX);
            Assert.Equal(5.5f, restoredTp.CameraPosY);
            Assert.Equal(22.0f, restoredTp.CameraPosZ);
            Assert.Equal(-2.1f, restoredTp.CameraYaw);
            Assert.Equal(-0.35f, restoredTp.CameraPitch);
            Assert.Equal(6.5, restoredTp.CameraMoveSpeed);
            Assert.True(restoredTp.IsWalkModeEnabled);
            Assert.True(restoredTp.IsThirdPersonWalkCamera);
            Assert.True(restoredTp.IsShaderViewEnabled);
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
    public void ShaderPreviewRendererFactory_WindowsProbeOrder_PrefersDirect3D12AfterVulkanAndBeforeOpenGL()
    {
        static ShaderPreviewBackendRegistration FakeBackend(ShaderPreviewBackendKind kind, bool available) =>
            new(
                kind,
                kind.ToString(),
                () => available ? ShaderPreviewBackendSupport.HardwarePresentation : ShaderPreviewBackendSupport.Unavailable,
                () => throw new NotSupportedException());

        var allFactory = new ShaderPreviewRendererFactory(
            () =>
            [
                FakeBackend(ShaderPreviewBackendKind.OpenGL, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D12, true),
                FakeBackend(ShaderPreviewBackendKind.Vulkan, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D11, true)
            ],
            () => null,
            () => true);
        Assert.Equal(ShaderPreviewBackendKind.Direct3D11, allFactory.PreferredBackend);

        var noD3D11Factory = new ShaderPreviewRendererFactory(
            () =>
            [
                FakeBackend(ShaderPreviewBackendKind.OpenGL, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D12, true),
                FakeBackend(ShaderPreviewBackendKind.Vulkan, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D11, false)
            ],
            () => null,
            () => true);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, noD3D11Factory.PreferredBackend);

        var d3d12OverOpenGlFactory = new ShaderPreviewRendererFactory(
            () =>
            [
                FakeBackend(ShaderPreviewBackendKind.OpenGL, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D12, true),
                FakeBackend(ShaderPreviewBackendKind.Vulkan, false),
                FakeBackend(ShaderPreviewBackendKind.Direct3D11, false)
            ],
            () => null,
            () => true);
        Assert.Equal(ShaderPreviewBackendKind.Direct3D12, d3d12OverOpenGlFactory.PreferredBackend);

        var openGlFallbackFactory = new ShaderPreviewRendererFactory(
            () =>
            [
                FakeBackend(ShaderPreviewBackendKind.OpenGL, true),
                FakeBackend(ShaderPreviewBackendKind.Direct3D12, false),
                FakeBackend(ShaderPreviewBackendKind.Vulkan, false),
                FakeBackend(ShaderPreviewBackendKind.Direct3D11, false)
            ],
            () => null,
            () => true);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, openGlFallbackFactory.PreferredBackend);
    }

    private static WalkAvatarVertex[] CreateFrontQuadVertices(
        float minX,
        float maxX,
        float minY,
        float maxY,
        float z,
        uint blendIndex0 = 0u,
        float blendWeight0 = 0f)
    {
        var n = new NVector4(0f, 0f, 1f, 0f);
        var sn = new NVector4(0f, 0f, 1f, 1f);
        var bw = new NVector4(blendWeight0, 0f, 0f, 0f);
        // Under ConvertSceneCamera's X-mirror, +X_lh projects left and -X_lh projects right; order CCW in screen space.
        return
        [
            new(new(maxX, minY, z, 1f), n, sn, new(0f, 1f, 0f, 0f), bw, blendIndex0, 0u, 0u, 0u),
            new(new(minX, minY, z, 1f), n, sn, new(1f, 1f, 0f, 0f), bw, blendIndex0, 0u, 0u, 0u),
            new(new(minX, maxY, z, 1f), n, sn, new(1f, 0f, 0f, 0f), bw, blendIndex0, 0u, 0u, 0u),
            new(new(maxX, maxY, z, 1f), n, sn, new(0f, 0f, 0f, 0f), bw, blendIndex0, 0u, 0u, 0u)
        ];
    }

    private static (WalkAvatarVertex[] Vertices, uint[] Indices) CreateClosedBoxGeometry(
        float minX,
        float maxX,
        float minY,
        float maxY,
        float minZ,
        float maxZ,
        uint vertexOffset)
    {
        var vertices = new WalkAvatarVertex[24];
        var indices = new uint[36];
        int v = 0;
        int idx = 0;

        NVector4 CornerSmoothNormal(float x, float y, float z)
        {
            float sx = x == minX ? -1f : 1f;
            float sy = y == minY ? -1f : 1f;
            float sz = z == minZ ? -1f : 1f;
            return new NVector4(NVector3.Normalize(new NVector3(sx, sy, sz)), 1f);
        }

        void AddFace(NVector3 p0, NVector3 p1, NVector3 p2, NVector3 p3, NVector3 normal)
        {
            uint baseIndex = vertexOffset + (uint)v;
            var n = new NVector4(normal, 0f);
            vertices[v++] = new(new(p0, 1f), n, CornerSmoothNormal(p0.X, p0.Y, p0.Z), new(0f, 1f, 0f, 0f), NVector4.Zero, 0u, 0u, 0u, 0u);
            vertices[v++] = new(new(p1, 1f), n, CornerSmoothNormal(p1.X, p1.Y, p1.Z), new(1f, 1f, 0f, 0f), NVector4.Zero, 0u, 0u, 0u, 0u);
            vertices[v++] = new(new(p2, 1f), n, CornerSmoothNormal(p2.X, p2.Y, p2.Z), new(1f, 0f, 0f, 0f), NVector4.Zero, 0u, 0u, 0u, 0u);
            vertices[v++] = new(new(p3, 1f), n, CornerSmoothNormal(p3.X, p3.Y, p3.Z), new(0f, 0f, 0f, 0f), NVector4.Zero, 0u, 0u, 0u, 0u);
            indices[idx++] = baseIndex + 0;
            indices[idx++] = baseIndex + 1;
            indices[idx++] = baseIndex + 2;
            indices[idx++] = baseIndex + 0;
            indices[idx++] = baseIndex + 2;
            indices[idx++] = baseIndex + 3;
        }

        // Wound CCW in screen space under ConvertSceneCamera's X-mirror (FrontCounterClockwise = true).
        AddFace(new(maxX, minY, maxZ), new(minX, minY, maxZ), new(minX, maxY, maxZ), new(maxX, maxY, maxZ), new(0f, 0f, 1f));
        AddFace(new(minX, minY, minZ), new(maxX, minY, minZ), new(maxX, maxY, minZ), new(minX, maxY, minZ), new(0f, 0f, -1f));
        AddFace(new(minX, minY, maxZ), new(minX, minY, minZ), new(minX, maxY, minZ), new(minX, maxY, maxZ), new(-1f, 0f, 0f));
        AddFace(new(maxX, minY, minZ), new(maxX, minY, maxZ), new(maxX, maxY, maxZ), new(maxX, maxY, minZ), new(1f, 0f, 0f));
        AddFace(new(maxX, maxY, maxZ), new(minX, maxY, maxZ), new(minX, maxY, minZ), new(maxX, maxY, minZ), new(0f, 1f, 0f));
        AddFace(new(maxX, minY, minZ), new(minX, minY, minZ), new(minX, minY, maxZ), new(maxX, minY, maxZ), new(0f, -1f, 0f));

        return (vertices, indices);
    }

    private static Scene3DWalkAvatarGpuPayload BuildWalkCharacterPayload(
        Scene3DWalkCharacterAsset asset,
        Scene3DWalkCharacterAnimator animator,
        WalkCharacterShadingMode mode,
        float outlineWidthMeters)
    {
        var vertices = new WalkAvatarVertex[asset.VertexCount];
        var source = asset.InterleavedVertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            int o = i * Scene3DWalkCharacterAsset.VertexFloatStride;
            var normal = new NVector3(-source[o + 3], source[o + 4], source[o + 5]);
            float normalLength = normal.LengthSquared();
            normal = normalLength > 1e-8f ? normal / MathF.Sqrt(normalLength) : NVector3.UnitY;
            var smoothNormal = new NVector3(-source[o + 16], source[o + 17], source[o + 18]);
            float smoothLength = smoothNormal.LengthSquared();
            smoothNormal = smoothLength > 1e-8f ? smoothNormal / MathF.Sqrt(smoothLength) : normal;
            uint b0 = (uint)Math.Clamp((int)MathF.Round(source[o + 8]), 0, Scene3DWalkCharacterAsset.MaxGpuUniformJoints - 1);
            uint b1 = (uint)Math.Clamp((int)MathF.Round(source[o + 9]), 0, Scene3DWalkCharacterAsset.MaxGpuUniformJoints - 1);
            uint b2 = (uint)Math.Clamp((int)MathF.Round(source[o + 10]), 0, Scene3DWalkCharacterAsset.MaxGpuUniformJoints - 1);
            uint b3 = (uint)Math.Clamp((int)MathF.Round(source[o + 11]), 0, Scene3DWalkCharacterAsset.MaxGpuUniformJoints - 1);
            vertices[i] = new WalkAvatarVertex(
                Position: new NVector4(-source[o], source[o + 1], source[o + 2], 1f),
                Normal: new NVector4(normal, 0f),
                SmoothNormal: new NVector4(smoothNormal, 1f),
                Uv: new NVector4(source[o + 6], source[o + 7], 0f, 0f),
                BlendWeights: new NVector4(source[o + 12], source[o + 13], source[o + 14], source[o + 15]),
                BlendIndex0: b0,
                BlendIndex1: b1,
                BlendIndex2: b2,
                BlendIndex3: b3);
        }

        var sourceIndices = asset.Indices;
        var batches = asset.DrawBatches;
        var gpuBatches = new Scene3DWalkAvatarGpuBatch[batches.Length];
        for (int i = 0; i < batches.Length; i++)
        {
            var batch = batches[i];
            // ConvertSceneCamera mirrors X back, so original RH CCW indices stay front-facing with FrontCounterClockwise = true.
            var batchIndices = sourceIndices.Slice(batch.IndexOffset, batch.IndexCount).ToArray();
            gpuBatches[i] = new Scene3DWalkAvatarGpuBatch(batch.MaterialIndex, batchIndices);
        }

        var encodedImages = new byte[asset.Images.Count][];
        for (int i = 0; i < encodedImages.Length; i++)
        {
            encodedImages[i] = asset.Images[i].EncodedBytes;
        }
        var materials = Scene3DWalkAvatarMaterials.Prepare(asset.Materials.ToArray(), encodedImages);

        var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(asset.LocalNormalizationMatrix);
        var localCenter = (asset.NormalizedBoundsMin + asset.NormalizedBoundsMax) * 0.5f;
        var centerRH = NVector3.Transform(localCenter, asset.LocalNormalizationMatrix);
        var centerUnity = new NVector3(-centerRH.X, centerRH.Y, centerRH.Z);
        var extent = NVector3.Abs(asset.NormalizedBoundsMax - asset.NormalizedBoundsMin) * 0.5f;
        var skin = animator.SkinMatrices.ToArray();
        if (skin.Length > Scene3DWalkCharacterAsset.MaxGpuUniformJoints)
        {
            Array.Resize(ref skin, Scene3DWalkCharacterAsset.MaxGpuUniformJoints);
        }
        for (int i = 0; i < skin.Length; i++)
        {
            skin[i] = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(skin[i]);
        }

        return new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 1,
            Vertices: vertices,
            Batches: gpuBatches,
            Materials: materials,
            WorldUnity: worldUnity,
            WorldCenterUnity: centerUnity,
            WorldBoundsExtentUnity: extent,
            ViewDepth: 2.25f,
            SkinMatrices: skin,
            ShadingMode: mode,
            OutlineWidthMeters: outlineWidthMeters,
            SkinPoseHash: 1);
    }

    private static Scene3DWalkAvatarGpuPayload BuildCapsulePayload(
        ProceduralCapsuleAvatarDescriptor capsule,
        float outlineWidthMeters)
    {
        var capVerts = capsule.InterleavedPositionsAndNormals;
        var capIndices = capsule.TriangleIndices;
        var vertices = new WalkAvatarVertex[capVerts.Length / 6];
        for (int i = 0; i < vertices.Length; i++)
        {
            int o = i * 6;
            var normal = new NVector3(-capVerts[o + 3], capVerts[o + 4], capVerts[o + 5]);
            float nLen = normal.LengthSquared();
            normal = nLen > 1e-8f ? normal / MathF.Sqrt(nLen) : NVector3.UnitY;
            vertices[i] = new WalkAvatarVertex(
                Position: new NVector4(-capVerts[o], capVerts[o + 1], capVerts[o + 2], 1f),
                Normal: new NVector4(normal, 0f),
                SmoothNormal: new NVector4(normal, 1f),
                Uv: NVector4.Zero,
                BlendWeights: NVector4.Zero,
                BlendIndex0: 0u,
                BlendIndex1: 0u,
                BlendIndex2: 0u,
                BlendIndex3: 0u);
        }

        // ConvertSceneCamera mirrors X back, so original RH CCW indices stay front-facing with FrontCounterClockwise = true.
        var originalIndices = new uint[capIndices.Length];
        for (int i = 0; i < capIndices.Length; i++)
        {
            originalIndices[i] = (uint)capIndices[i];
        }

        return new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 2,
            Vertices: vertices,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, originalIndices)],
            Materials:
            [
                new Scene3DWalkAvatarMaterialData(
                    BaseColorFactor: new NVector4(0.08f, 0.56f, 0.90f, 1f),
                    MetallicFactor: 0.05f,
                    RoughnessFactor: 0.45f,
                    Region: WalkCharacterMaterialRegion.Default,
                    AlphaMode: 0,
                    AlphaCutoff: 0.5f,
                    DoubleSided: false,
                    BaseColorMap: null,
                    MetallicRoughnessMap: null,
                    NormalMap: null)
            ],
            WorldUnity: NMatrix.Identity,
            WorldCenterUnity: new NVector3(0f, 0.875f, 0f),
            WorldBoundsExtentUnity: new NVector3(0.35f, 0.875f, 0.35f),
            ViewDepth: 2.5f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Toon,
            OutlineWidthMeters: outlineWidthMeters,
            SkinPoseHash: 0);
    }

    private static void AddHorizontalGroundQuad(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, float halfExtent, float y)
    {
        var n = new NVector4(0f, 1f, 0f, 0f);
        var t = new NVector4(1f, 0f, 0f, 1f);
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new(new(-halfExtent, y, -halfExtent, 1f), n, t, NVector4.One, new(0f, 1f, 0f, 0f)),
            new(new( halfExtent, y, -halfExtent, 1f), n, t, NVector4.One, new(1f, 1f, 0f, 0f)),
            new(new( halfExtent, y,  halfExtent, 1f), n, t, NVector4.One, new(1f, 0f, 0f, 0f)),
            new(new(-halfExtent, y,  halfExtent, 1f), n, t, NVector4.One, new(0f, 0f, 0f, 0f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static void AddVerticalQuad(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        int meshKey,
        float minX,
        float maxX,
        float minY,
        float maxY,
        float z)
    {
        var n = new NVector4(0f, 0f, 1f, 0f);
        var t = new NVector4(1f, 0f, 0f, 1f);
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new(new(minX, minY, z, 1f), n, t, NVector4.One, new(0f, 1f, 0f, 0f)),
            new(new(maxX, minY, z, 1f), n, t, NVector4.One, new(1f, 1f, 0f, 0f)),
            new(new(maxX, maxY, z, 1f), n, t, NVector4.One, new(1f, 0f, 0f, 0f)),
            new(new(minX, maxY, z, 1f), n, t, NVector4.One, new(0f, 0f, 0f, 0f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, verts, indices);
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static int CountDifferentPixels(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int threshold)
    {
        int count = 0;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i + 3 < len; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > threshold
                || Math.Abs(a[i + 1] - b[i + 1]) > threshold
                || Math.Abs(a[i + 2] - b[i + 2]) > threshold)
            {
                count++;
            }
        }
        return count;
    }

    private static int CountDifferentPixelsInRegion(
        ReadOnlySpan<byte> a,
        ReadOnlySpan<byte> b,
        int width,
        int height,
        int x0,
        int y0,
        int x1,
        int y1,
        int threshold)
    {
        int count = 0;
        int cx0 = Math.Clamp(x0, 0, width);
        int cx1 = Math.Clamp(x1, 0, width);
        int cy0 = Math.Clamp(y0, 0, height);
        int cy1 = Math.Clamp(y1, 0, height);
        for (int y = cy0; y < cy1; y++)
        {
            for (int x = cx0; x < cx1; x++)
            {
                int o = (y * width + x) * 4;
                if (Math.Abs(a[o] - b[o]) > threshold
                    || Math.Abs(a[o + 1] - b[o + 1]) > threshold
                    || Math.Abs(a[o + 2] - b[o + 2]) > threshold)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static (double R, double G, double B, double Luma, int Count) MeasureMaskedColor(
        ReadOnlySpan<byte> pixels,
        ReadOnlySpan<byte> baseline,
        int width,
        int height,
        int diffThreshold)
    {
        double sumR = 0, sumG = 0, sumB = 0;
        int count = 0;
        int total = width * height;
        for (int i = 0; i < total; i++)
        {
            int o = i * 4;
            if (Math.Abs(pixels[o] - baseline[o]) > diffThreshold
                || Math.Abs(pixels[o + 1] - baseline[o + 1]) > diffThreshold
                || Math.Abs(pixels[o + 2] - baseline[o + 2]) > diffThreshold)
            {
                sumR += pixels[o];
                sumG += pixels[o + 1];
                sumB += pixels[o + 2];
                count++;
            }
        }
        if (count == 0) return (0, 0, 0, 0, 0);
        double r = sumR / count;
        double g = sumG / count;
        double b = sumB / count;
        return (r, g, b, 0.2126 * r + 0.7152 * g + 0.0722 * b, count);
    }

    private static (double R, double G, double B, double Luma, int Count) MeasureRegionColor(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int x0,
        int y0,
        int x1,
        int y1)
    {
        double sumR = 0, sumG = 0, sumB = 0;
        int count = 0;
        int cx0 = Math.Clamp(x0, 0, width);
        int cx1 = Math.Clamp(x1, 0, width);
        int cy0 = Math.Clamp(y0, 0, height);
        int cy1 = Math.Clamp(y1, 0, height);
        for (int y = cy0; y < cy1; y++)
        {
            for (int x = cx0; x < cx1; x++)
            {
                int o = (y * width + x) * 4;
                sumR += pixels[o];
                sumG += pixels[o + 1];
                sumB += pixels[o + 2];
                count++;
            }
        }
        if (count == 0) return (0, 0, 0, 0, 0);
        double r = sumR / count;
        double g = sumG / count;
        double b = sumB / count;
        return (r, g, b, 0.2126 * r + 0.7152 * g + 0.0722 * b, count);
    }

    private static int CountRedDominantPixels(ReadOnlySpan<byte> rgba)
    {
        int count = 0;
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i] > 140 && rgba[i] > rgba[i + 1] + 50 && rgba[i] > rgba[i + 2] + 50)
            {
                count++;
            }
        }
        return count;
    }
}
