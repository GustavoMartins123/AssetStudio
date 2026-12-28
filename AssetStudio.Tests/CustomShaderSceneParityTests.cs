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
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class CustomShaderSceneParityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<bool> D3D11Supported = new(static () =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private static readonly Scene3DCameraGrading AllLayersGrading = new(uint.MaxValue, null);

    private bool IsD3D11Available()
    {
        if (D3D11Supported.Value)
        {
            return true;
        }
        _output.WriteLine("Skipping live Direct3D 11 GPU test: hardware D3D11 device is unavailable.");
        return false;
    }

    private bool IsVulkanAvailable()
    {
        var (available, reason) = VulkanAvailability.Value;
        if (available)
        {
            return true;
        }
        _output.WriteLine($"Skipping live Vulkan GPU test: {reason}");
        return false;
    }

    // -------------------------------------------------------------------------
    // 1. Built-in Deferred-Only Shaders (LightMode = "Deferred") & GPU Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void BuiltInDeferredOnlyShader_PreparesWithUnityHdrOnAndDeferredResolveOperation()
    {
        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildBuiltInDeferredGBufferPixelShaderDxbc(
            albedo: new NumericsVector4(0.65f, 0.35f, 0.20f, 1.0f),
            encodedNormal: new NumericsVector4(0.5f, 0.5f, 1.0f, 1.0f),
            emission: new NumericsVector4(0.05f, 0.08f, 0.12f, 1.0f));

        var deferredPass = new SyntheticPassDef(
            "DeferredPass",
            "Deferred",
            [["UNITY_HDR_ON"]],
            [["UNITY_HDR_ON"]],
            vsDxbc,
            psDxbc,
            BuildMvpVertexBuffers(),
            []);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            string.Empty,
            [deferredPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/BuiltInDeferredOnly", [subShader]);

        // Provider accepts Deferred when no ForwardBase/Always/Vertex/PrepassFinal/VertexLM pass exists.
        Assert.True(BuiltInRenderPipelineProvider.Instance.IsColorPass(
            reader, deferredPass, [deferredPass], BuiltInLightingPass.None, lightCount: 1));

        // Provider rejects Deferred when a standard ForwardBase pass also exists.
        var forwardPass = new SyntheticPassDef("ForwardPass", "ForwardBase", [[]], [[]], vsDxbc, psDxbc, BuildMvpVertexBuffers(), []);
        Assert.False(BuiltInRenderPipelineProvider.Instance.IsColorPass(
            reader, deferredPass, [forwardPass, deferredPass], BuiltInLightingPass.None, lightCount: 1));

        var scene = ShaderPreviewService.PrepareFromReader(reader, CreateSyntheticMaterial([]));
        var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToList();
        Assert.Equal(2, draws.Count);
        Assert.Equal("Deferred", draws[0].Pass.LightMode);
        Assert.Contains("UNITY_HDR_ON", draws[0].Pass.Keywords);
        Assert.NotNull(draws[0].Output);
        Assert.NotNull(draws[0].AdditionalOutputs);
        Assert.Equal(3, draws[0].AdditionalOutputs!.Count);
        Assert.Equal(BuiltInRenderPipelineProvider.DeferredResolvePassName, draws[1].Pass.PassName);
        Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(scene, out string? reason), reason);
    }

    [Fact]
    public void BuiltInDeferredOnlyShader_SceneRenderer_RendersLitOutputWithD3D11AndVulkanParity()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildBuiltInDeferredGBufferPixelShaderDxbc(
            albedo: new NumericsVector4(0.80f, 0.40f, 0.25f, 1.0f),
            encodedNormal: new NumericsVector4(0.5f, 0.5f, 1.0f, 1.0f), // unpacks to (0, 0, +1)
            emission: new NumericsVector4(0.06f, 0.04f, 0.02f, 1.0f));

        var deferredPass = new SyntheticPassDef(
            "DeferredPass",
            "Deferred",
            [["UNITY_HDR_ON"]],
            [["UNITY_HDR_ON"]],
            vsDxbc,
            psDxbc,
            BuildMvpVertexBuffers(),
            []);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            string.Empty,
            [deferredPass]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/BuiltInDeferredOnlyScene", [subShader]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, CreateSyntheticMaterial([]));

        const int size = 64;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 3f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new NumericsVector3(0.4f, 0.4f, 0.45f),
            AmbientEquatorColor = new NumericsVector3(0.4f, 0.4f, 0.45f),
            AmbientIntensity = 1f
        };
        var lighting = CreateBasicLighting(env, eye, lightDirRH: new NumericsVector3(0f, 0f, -1f), intensity: 1.2f);
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(3f, 3f, 1f), ViewDepth: 3f)
        ];

        byte[] d3dPixels;
        using (var d3dRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice()))
        {
            d3dRenderer.AddMaterial(1, scene);
            AddUnitQuadMesh(d3dRenderer, meshKey: 1);
            var frame = d3dRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far);
            d3dPixels = frame.RgbaPixels;
        }

        var d3dCenter = ReadPixel(d3dPixels, size, size / 2, size / 2);
        Assert.True(d3dCenter.R > 90 && d3dCenter.R > d3dCenter.G && d3dCenter.G > d3dCenter.B,
            $"Expected warm lit Built-in deferred output at center, got {d3dCenter}.");

        if (IsVulkanAvailable())
        {
            byte[] vkPixels;
            using (var vkRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice()))
            {
                vkRenderer.AddMaterial(1, scene);
                AddUnitQuadMesh(vkRenderer, meshKey: 1);
                var vkFrame = vkRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far);
                vkPixels = vkFrame.RgbaPixels;
            }

            var vkCenter = ReadPixel(vkPixels, size, size / 2, size / 2);
            _output.WriteLine($"Built-in Deferred center pixel: D3D11={d3dCenter}, Vulkan={vkCenter}");
            Assert.InRange(Math.Abs(d3dCenter.R - vkCenter.R), 0, 2);
            Assert.InRange(Math.Abs(d3dCenter.G - vkCenter.G), 0, 2);
            Assert.InRange(Math.Abs(d3dCenter.B - vkCenter.B), 0, 2);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Built-in Unset Custom $Globals Zero-Init & Directional Light Aliases
    // -------------------------------------------------------------------------

    [Fact]
    public void BuiltInCustomGlobals_ZeroInitializesUnsetCustomUniforms_WhileStillRejectingReservedEngineUniforms()
    {
        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildConstantColorPixelShaderDxbc(cbSlot: 0, cbIndex: 0);

        // Pass 1: Custom unset $Globals uniforms (both non-underscore and underscore on explicit Built-in ForwardBase)
        // + Built-in directional light aliases (_DirLightColor / _DirLightDir / _DirLightDirection / _DirLightParams)
        var customGlobalsBuffer = new ShaderPreviewBuffer(
            "$Globals",
            Slot: 0,
            Size: 96,
            [
                new ShaderPreviewParameter("CustomWorldTint", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
                new ShaderPreviewParameter("_DirLightColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16),
                new ShaderPreviewParameter("_DirLightDir", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 32),
                new ShaderPreviewParameter("_DirLightDirection", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 48),
                new ShaderPreviewParameter("_DirLightParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 64),
                new ShaderPreviewParameter("_CustomSceneEffectParams", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 80)
            ]);
        var validPass = new SyntheticPassDef(
            "ForwardBase",
            "ForwardBase",
            [[]],
            [[]],
            vsDxbc,
            psDxbc,
            BuildMvpVertexBuffers(),
            [customGlobalsBuffer]);
        var validReader = new SyntheticShaderPreviewReader(
            "Synthetic/BuiltInCustomGlobals",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), string.Empty, [validPass])]);

        var prepared = ShaderPreviewService.PrepareFromReader(validReader, CreateSyntheticMaterial([]));
        var draw = Assert.Single(prepared.Operations.OfType<ShaderPreviewDraw>());
        var emptyCaptures = new HashSet<string>(StringComparer.Ordinal);
        var globalsData = ShaderPreviewService.BindConstants(
            prepared,
            draw,
            draw.Pass.Fragment.Buffers[0],
            NumericsMatrix4x4.Identity,
            NumericsMatrix4x4.Identity,
            NumericsVector3.Zero,
            128,
            emptyCaptures,
            0f,
            0f,
            lighting: null,
            cameraTextures: null,
            motion: null,
            billboardTransform: null,
            unusedVertexParameter: null);

        // Unset CustomWorldTint, _DirLightParams, and _CustomSceneEffectParams zero-initialize cleanly;
        // _DirLightColor and _DirLightDir resolve to non-zero light values.
        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(0)));
        var resolvedDirLightColor = MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(16));
        var resolvedDirLightDir = MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(32));
        var resolvedDirLightDirection = MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(48));
        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(64)));
        Assert.Equal(NumericsVector4.Zero, MemoryMarshal.Read<NumericsVector4>(globalsData.AsSpan(80)));
        Assert.True(resolvedDirLightColor.X > 0f && resolvedDirLightColor.W == 1f);
        Assert.True(new NumericsVector3(resolvedDirLightDir.X, resolvedDirLightDir.Y, resolvedDirLightDir.Z).Length() > 0.9f);
        Assert.Equal(resolvedDirLightDir, resolvedDirLightDirection);

        // Pass 2 & 3: Reserved unity_* / SRP engine uniforms on ForwardBase AND underscore-prefixed unknown uniforms on
        // tagless 'Always' Built-in passes must STILL fail strictly with NotSupportedException!
        var rejectedCases = new (string LightMode, string UniformName)[]
        {
            ("ForwardBase", "unity_NonExistentBuiltInEngineUniform"),
            ("ForwardBase", "_MainLightNonExistentUrpGlobal"),
            ("Always", "_UnknownTaglessPipelineGlobal")
        };
        foreach (var (lightMode, rejectedName) in rejectedCases)
        {
            var rejectedBuffer = new ShaderPreviewBuffer(
                "$Globals",
                Slot: 0,
                Size: 16,
                [new ShaderPreviewParameter(rejectedName, Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)]);
            var invalidPass = new SyntheticPassDef(
                lightMode,
                lightMode,
                [[]],
                [[]],
                vsDxbc,
                psDxbc,
                BuildMvpVertexBuffers(),
                [rejectedBuffer]);
            var invalidReader = new SyntheticShaderPreviewReader(
                "Synthetic/BuiltInUnknownRejected",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), string.Empty, [invalidPass])]);
            var invalidScene = ShaderPreviewService.PrepareFromReader(invalidReader, CreateSyntheticMaterial([]));
            var invalidDraw = Assert.Single(invalidScene.Operations.OfType<ShaderPreviewDraw>());
            Assert.Throws<NotSupportedException>(() => ShaderPreviewService.BindConstants(
                invalidScene,
                invalidDraw,
                invalidDraw.Pass.Fragment.Buffers[0],
                NumericsMatrix4x4.Identity,
                NumericsMatrix4x4.Identity,
                NumericsVector3.Zero,
                128,
                emptyCaptures,
                0f,
                0f,
                lighting: null,
                cameraTextures: null,
                motion: null,
                billboardTransform: null,
                unusedVertexParameter: null));
        }
    }

    // -------------------------------------------------------------------------
    // 3. HDRP 13 (Unity 2022.1) Stripped Binary Pipeline, Volumes, Camera & Lights
    // -------------------------------------------------------------------------

    [Fact]
    public void Hdrp13StrippedAssets_ReadGraphicsSettingsPipelineGlobalSettingsVolumesCameraAndLights()
    {
        const string HdrpNs = "UnityEngine.Rendering.HighDefinition";
        const string RenderingNs = "UnityEngine.Rendering";

        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0", [2022, 1, 23, 1]);
        file.originalPath = Path.Combine(Path.GetTempPath(), "synthetic-hdrp13-test", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        EnsureType(file, ClassIDType.Camera);
        EnsureType(file, ClassIDType.Light);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", HdrpNs);
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", HdrpNs);
        AddMonoScript(file, 12, "Volume", RenderingNs);
        AddMonoScript(file, 13, "VolumeProfile", RenderingNs);
        AddMonoScript(file, 14, "VisualEnvironment", HdrpNs);
        AddMonoScript(file, 15, "Exposure", HdrpNs);
        AddMonoScript(file, 16, "Tonemapping", HdrpNs);
        AddMonoScript(file, 17, "HDShadowSettings", HdrpNs);
        AddMonoScript(file, 18, "Bloom", HdrpNs);
        AddMonoScript(file, 19, "DiffusionProfileSettings", HdrpNs);
        AddMonoScript(file, 20, "HDAdditionalCameraData", HdrpNs);
        AddMonoScript(file, 21, "HDAdditionalLightData", HdrpNs);
        AddMonoScript(file, 22, "DecalProjector", HdrpNs);

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        // Unity 2022.1 GraphicsSettings (05CF5BC9B953BFF55F4DC77A2E600449): 8 built-in shaders
        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "05CF5BC9B953BFF55F4DC77A2E600449", w =>
        {
            w.Write(new byte[8 * 16 + 4]); // 8 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            w.Write(0); // preloading time limit
            WritePPtr(w, 0, 0);   // default sprite mat
            WritePPtr(w, 0, 100); // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + tier settings
            w.Write(0); // lightmap modes / platforms
            w.Write(new byte[12]); // 12B flags in Unity 2021-2022.1
            // m_SRPDefaultSettings map: 1 entry -> HDRenderPipeline -> #101
            w.Write(1);
            WriteAlignedString(w, HdrpFrameSettings.PipelineType);
            WritePPtr(w, 0, 101);
        });

        // HDRP 13 HDRenderPipelineAsset (0ABB9CB736C08B77CA97FA55C3407CE0)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP13Asset", "0ABB9CB736C08B77CA97FA55C3407CE0", w =>
        {
            w.Write(new byte[6 * 4]);  // supportShadowMask..supportSubsurfaceScattering
            WriteEmptyScalableSetting(w); // sssSampleBudget
            w.Write(new byte[2 * 4]);  // supportVolumetrics, supportVolumetricClouds
            WriteAlignedBool(w, true); // supportLightLayers
            w.Write(new byte[8 * 4]);  // supportDistortion..supportedLitShaderMode (HDRP 13)
            WriteEmptyScalableSetting(w); // planarReflectionResolution
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            WriteAlignedBool(w, true); // supportSurfaceGradient
            WriteAlignedBool(w, false); // decalNormalBufferHP
            w.Write(new byte[10 * 4]); // msaaSampleCount..supportedRayTracingMode
            w.Write(new byte[21 * 4]); // GlobalLightLoopSettings (HDRP 13)
            w.Write(new byte[13 * 4]); // HDRP 13 hdShadowInitParams prefix (13 ints before shadowResolutionDirectional)
            WriteIntScalableSetting(w, 512, 1024, 2048, 4096); // directional
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);  // punctual
            WriteEmptyScalableSetting(w);                      // area
            w.Write(new byte[6 * 4]);  // shadow limits
            w.Write(750);              // decal drawDistance
            w.Write(2048);             // atlasWidth
            w.Write(2048);             // atlasHeight
            WriteAlignedBool(w, true); // perChannelMask -> 4RT
        });

        // HDRP 13 HDRenderPipelineGlobalSettings (101477DFC89C408ABAE6B04F0823E0ED)
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRP13Globals", "101477DFC89C408ABAE6B04F0823E0ED", w =>
        {
            WritePPtr(w, 0, 200); // m_DefaultVolumeProfile
            w.Write((1UL << 30) | (1UL << 12)); // camera bitDatas.data1: LightLayers | Decals
            w.Write(1UL << (96 - 64));          // camera bitDatas.data2: DecalLayers
            w.Write(new byte[44 + 2 * 60]);     // remainder of 3 FrameSettings (60B each)
            w.Write(1); // m_DiffusionProfileSettingsList count = 1
            WritePPtr(w, 0, 210);
        });

        // HDRP 13 VolumeProfile #200 (2D9AC64A08F83218F5DCEBB3C31D2189)
        AddMonoBehaviour(file, bw, 200, 0, 1, 13, "DefaultProfile13", "2D9AC64A08F83218F5DCEBB3C31D2189", w =>
        {
            w.Write(5);
            WritePPtr(w, 0, 201); // VisualEnvironment
            WritePPtr(w, 0, 202); // Exposure
            WritePPtr(w, 0, 203); // Tonemapping
            WritePPtr(w, 0, 204); // HDShadowSettings (84B)
            WritePPtr(w, 0, 205); // Bloom
        });

        // VisualEnvironment (06DAD793B14E56F7E74FAEA73DA530D8)
        AddMonoBehaviour(file, bw, 201, 0, 1, 14, "VisualEnvironment", "06DAD793B14E56F7E74FAEA73DA530D8", w =>
        {
            WriteAlignedBool(w, true); // active
            WriteIntParam(w, true, (int)Scene3DHdrpSkyType.Hdri);
            WriteIntParam(w, false, 0); // cloudType
            WriteIntParam(w, true, (int)Scene3DHdrpSkyAmbientMode.Dynamic);
        });

        // Exposure (3E4BBC503322E5042885093E9221EE00)
        AddMonoBehaviour(file, bw, 202, 0, 1, 15, "Exposure", "3E4BBC503322E5042885093E9221EE00", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.Fixed);
            WriteIntParam(w, true, 2); // meteringMode
            WriteIntParam(w, true, 1); // luminanceSource
            WriteFloatParam(w, true, 12.0f); // fixedExposure
            WriteFloatParam(w, true, 0.5f);  // compensation
            WriteFloatParam(w, true, -10f);  // limitMin
            WriteFloatParam(w, true, 10f);   // limitMax
        });

        // Tonemapping (81CD1F7254EC90401738357995554251)
        AddMonoBehaviour(file, bw, 203, 0, 1, 16, "Tonemapping", "81CD1F7254EC90401738357995554251", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpTonemappingMode.Aces);
        });

        // HDShadowSettings (2AE4C5F5054DCB8899852A3A022C4DD1) — 84B HDRP 13 layout without interCascadeBorders
        AddMonoBehaviour(file, bw, 204, 0, 1, 17, "HDShadowSettings", "2AE4C5F5054DCB8899852A3A022C4DD1", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 150f); // maxShadowDistance
            WriteFloatParam(w, false, 1f);  // directionalTransmissionMultiplier
            WriteIntParam(w, true, 4);      // cascadeShadowSplitCount
            WriteFloatParam(w, true, 0.05f);
            WriteFloatParam(w, true, 0.15f);
            WriteFloatParam(w, true, 0.30f);
            WriteFloatParam(w, true, 0.10f);
            WriteFloatParam(w, true, 0.08f);
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, false, 0f);
        });

        // Bloom (370BE7AF90A2C7EA54373D5235FD3DE2)
        AddMonoBehaviour(file, bw, 205, 0, 1, 18, "Bloom", "370BE7AF90A2C7EA54373D5235FD3DE2", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 0); // quality
            WriteFloatParam(w, true, 3.0f);
            WriteFloatParam(w, true, 0.7f);
            WriteFloatParam(w, true, 0.6f);
            WriteColorParam(w, false, 1f, 1f, 1f, 1f);
            w.Write(new byte[16]); // dirtTexture
            WriteFloatParam(w, false, 0f);
        });

        // DiffusionProfileSettings (85C1D08BBB91988E0B09ED40701C2D78) — 64B layout with scatteringDistanceMultiplier
        AddMonoBehaviour(file, bw, 210, 0, 1, 19, "Profile13", "85C1D08BBB91988E0B09ED40701C2D78", w =>
        {
            w.Write(0.5f); w.Write(0.25f); w.Write(0.15f); w.Write(1f); // scatteringDistance
            w.Write(1.75f);                                              // scatteringDistanceMultiplier
            w.Write(1f); w.Write(0.9f); w.Write(0.8f); w.Write(1f);     // transmissionTint
            w.Write(0u);                                                 // texturingMode
            w.Write(1u);                                                 // transmissionMode
            w.Write(0.1f); w.Write(4.5f);                                // thicknessRemap
            w.Write(1.2f);                                               // worldScale
            w.Write(1.38f);                                              // ior
            w.Write(0x13572468u);                                        // hash
        });

        // Scene Camera + HDAdditionalCameraData (2E1513218E3CF2A5855357D90ED22778)
        AddGameObjectAndTransform(file, goId: 300, trId: 301, "MainCamera", isActive: true, layer: 0, components: [301, 302, 303]);
        AddStubCamera(file, camId: 302, goId: 300);
        AddMonoBehaviour(file, bw, 303, 300, 1, 20, string.Empty, "2E1513218E3CF2A5855357D90ED22778", w =>
        {
            w.Write((int)Scene3DHdrpClearColorMode.Color);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f); // backgroundColorHDR
            WriteAlignedBool(w, true); // clearDepth
            w.Write(0x3u);             // volumeLayerMask
            WritePPtr(w, 0, 0);        // volumeAnchorOverride
            w.Write(new byte[108]);    // skipToProbe
            w.Write(0xFu);             // probeLayerMask
        });

        // Scene Directional Light + HDAdditionalLightData (8A9403AD22E412545736E24704C6F43A)
        AddGameObjectAndTransform(file, goId: 400, trId: 401, "SunLight", isActive: true, layer: 0, components: [401, 402, 403]);
        AddStubLight(file, lightId: 402, goId: 400, LightType.Directional, intensity: 4000f);
        AddMonoBehaviour(file, bw, 403, 400, 1, 21, string.Empty, "8A9403AD22E412545736E24704C6F43A", w =>
        {
            WriteHdrp12Or13LightBody(w, lightDimmer: 0.5f, lightLayersMask: 3, shadowDimmer: 0.85f, shadowResOverride: 2048);
        });

        // Scene DecalProjector (4BBF364F2DBB8476C3E9CFE9FDCF2F7C)
        AddStubMaterial(file, 505, "SyntheticHdrp13DecalMat");
        AddGameObjectAndTransform(file, goId: 500, trId: 501, "DecalObj", isActive: true, layer: 0, components: [501, 502]);
        AddMonoBehaviour(file, bw, 502, 500, 1, 22, string.Empty, "4BBF364F2DBB8476C3E9CFE9FDCF2F7C", w =>
        {
            WritePPtr(w, 0, 505);
            w.Write(500f);  // drawDistance
            w.Write(0.9f);  // fadeScale
            w.Write(10f);   // startAngleFade
            w.Write(80f);   // endAngleFade
            w.Write(1f); w.Write(1f); // uvScale
            w.Write(0f); w.Write(0f); // uvBias
            WriteAlignedBool(w, false); // affectsTransparency
            w.Write(0x5);   // decalLayerMask
            w.Write(0);     // scaleMode
            w.Write(0f); w.Write(0f); w.Write(0.5f); // offset
            w.Write(2f); w.Write(2f); w.Write(1f);   // size
            w.Write(0.95f); // fadeFactor
            w.Write(2);     // m_Version
        });

        FinalizeBinaryFile(file, backing);
        RegisterSyntheticGlobalGameManagers(manager, file);

        var lights = new List<Scene3DLightInfo>
        {
            new(
                Name: "SunLight",
                Kind: LightType.Directional,
                DirectionOrPositionRH: new NumericsVector3(0f, -1f, 0f),
                ColorRgb: NumericsVector3.One,
                Intensity: 4000f,
                Range: 1000f,
                SpotAngle: 30f,
                IsEnabled: true,
                SourceFileName: "level0",
                LightPathId: 402)
        };

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, lights, CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpSettings);
        Assert.Equal(13, data.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(data.HdrpSettings.Value.LightLayers);
        Assert.True(data.HdrpSettings.Value.Decals);
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(750f, data.HdrpSettings.Value.DecalDrawDistance);
        Assert.Equal(2048, data.HdrpSettings.Value.DirectionalShadowResolution2);

        Assert.NotNull(data.HdrpVolumes);
        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes!, NumericsVector3.Zero);
        Assert.Equal(Scene3DHdrpExposureMode.Fixed, evaluated.Exposure.Mode);
        Assert.Equal(12.0f, evaluated.Exposure.FixedExposure, precision: 4);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, evaluated.TonemappingMode);
        Assert.Equal(150f, evaluated.Shadows.MaxShadowDistance, precision: 4);
        Assert.Equal(0.7f, evaluated.Bloom.Intensity, precision: 4);

        var dp = Assert.Single(data.HdrpVolumes!.DiffusionProfiles!);
        Assert.Equal(0x13572468u, dp.Hash);
        Assert.Equal(1.75f, dp.ScatteringDistanceMultiplier, precision: 4);

        var cam = Assert.Single(data.Cameras);
        Assert.NotNull(cam.Hdrp);
        Assert.Equal(Scene3DHdrpClearColorMode.Color, cam.Hdrp!.Value.ClearColorMode);
        Assert.Equal(0x3u, cam.Hdrp.Value.VolumeLayerMask);
        Assert.Equal(0xFu, cam.Hdrp.Value.ProbeLayerMask);

        // Directional light scaled by lightDimmer (4000 * 0.5 = 2000) and shadow dimmer applied!
        Assert.NotNull(lights[0].Hdrp);
        Assert.Equal(2000f, lights[0].Intensity, precision: 2);
        Assert.Equal(3u, lights[0].RenderingLayerMask);
        Assert.Equal(0.85f, lights[0].Hdrp!.Value.ShadowDimmer, precision: 4);

        var decal = Assert.Single(data.HdrpDecalProjectors!);
        Assert.Equal("SyntheticHdrp13DecalMat", decal.MaterialName);
        Assert.Equal(500f, decal.DrawDistance, precision: 2);
    }

    [Fact]
    public void HdrpSceneReader_UnknownStrippedAdditionalLightLayout_LogsWarningWithoutDroppingPipeline()
    {
        const string HdrpNs = "UnityEngine.Rendering.HighDefinition";

        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0", [2022, 1, 23, 1]);
        file.originalPath = Path.Combine(Path.GetTempPath(), "synthetic-hdrp13-resilient-light", "level0");
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        EnsureType(file, ClassIDType.Light);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", HdrpNs);
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", HdrpNs);
        AddMonoScript(file, 21, "HDAdditionalLightData", HdrpNs);

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "05CF5BC9B953BFF55F4DC77A2E600449", w =>
        {
            w.Write(new byte[8 * 16 + 4]);
            w.Write(0); w.Write(0); w.Write(0);
            WritePPtr(w, 0, 0);
            WritePPtr(w, 0, 100);
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[12]);
            w.Write(1);
            WriteAlignedString(w, HdrpFrameSettings.PipelineType);
            WritePPtr(w, 0, 101);
        });
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP13Asset", "0ABB9CB736C08B77CA97FA55C3407CE0", w =>
        {
            w.Write(new byte[6 * 4]);
            WriteEmptyScalableSetting(w);
            w.Write(new byte[2 * 4]);
            WriteAlignedBool(w, false); // supportLightLayers
            w.Write(new byte[8 * 4]);
            WriteEmptyScalableSetting(w); // planarReflectionResolution
            WriteAlignedBool(w, false); // supportDecals
        });
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRP13Globals", "101477DFC89C408ABAE6B04F0823E0ED", w =>
        {
            WritePPtr(w, 0, 0);
            w.Write(0UL); w.Write(0UL);
            w.Write(new byte[44 + 2 * 60]);
            w.Write(0);
        });

        // Attach an unrecognized stripped HDAdditionalLightData hash (not 12/13/14/17) with a short payload.
        AddGameObjectAndTransform(file, goId: 400, trId: 401, "UnknownHdrpLight", isActive: true, layer: 0, components: [401, 402, 403]);
        AddStubLight(file, lightId: 402, goId: 400, LightType.Directional, intensity: 1000f);
        AddMonoBehaviour(file, bw, 403, 400, 1, 21, string.Empty, "DEADBEEFCAFEBABE0123456789ABCDEF", w => w.Write(new byte[16]));

        FinalizeBinaryFile(file, backing);
        RegisterSyntheticGlobalGameManagers(manager, file);

        var lights = new List<Scene3DLightInfo>
        {
            new(
                Name: "UnknownHdrpLight",
                Kind: LightType.Directional,
                DirectionOrPositionRH: new NumericsVector3(0f, -1f, 0f),
                ColorRgb: NumericsVector3.One,
                Intensity: 1000f,
                Range: 1000f,
                IsEnabled: true,
                SpotAngle: 30f,
                SourceFileName: "level0",
                LightPathId: 402)
        };

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, lights, CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpSettings);
        Assert.Null(lights[0].Hdrp);
    }

    // -------------------------------------------------------------------------
    // 4. HDRP Custom/Shader Graph Keywords, Strict Fallback & Default Textures
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpCustomShader_InjectsDefaultOffKeywordsAndStrictColorFallback_WhilePreservingStrictGuardrails()
    {
        Assert.False(HdrpRenderPipelineProvider.Instance.AllowRelaxedKeywordMatching);
        Assert.False(HdrpRenderPipelineProvider.Instance.AllowSoftUniformFallbacks);

        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildConstantColorPixelShaderDxbc(cbSlot: 0, cbIndex: 0);
        var frame3Rt = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 3);
        var frame4Rt = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4);

        // Case A: Custom Shader Graph color pass requiring _BLENDMODE_OFF, _REFRACTION_OFF, stage-invariant _CUSTOM_LOCKED,
        // and stripped LOD_FADE_CROSSFADE on an opaque color pass -> must prepare cleanly for matching 3RT frame settings.
        string[] colorVariant = ["DECALS_3RT", "LIGHT_LAYERS", "_BLENDMODE_OFF", "_REFRACTION_OFF", "_CUSTOM_LOCKED", "LOD_FADE_CROSSFADE"];
        var colorPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [colorVariant], [colorVariant], vsDxbc, psDxbc, BuildMvpVertexBuffers(), []);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            string.Empty,
            [colorPass]);
        var reader = new SyntheticShaderPreviewReader("Shader Graphs/SyntheticHdrpCustom", [sub]);

        var prepared = HdrpRenderPipelineProvider.PreparePass(
            reader, sub, colorPass, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal), compatible: null, frame: frame3Rt);
        Assert.Contains("_BLENDMODE_OFF", prepared.Keywords);
        Assert.Contains("_REFRACTION_OFF", prepared.Keywords);
        Assert.Contains("_CUSTOM_LOCKED", prepared.Keywords);
        Assert.Contains("DECALS_3RT", prepared.Keywords);

        // Case B: Mismatched DBuffer (4RT requested when only 3RT exists) must STILL fail strictly!
        Assert.Throws<NotSupportedException>(() => HdrpRenderPipelineProvider.PreparePass(
            reader, sub, colorPass, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal), compatible: null, frame: frame4Rt));

        // Case C: DEBUG_DISPLAY-only color pass must STILL be rejected strictly!
        string[] debugOnlyVariant = ["DECALS_3RT", "LIGHT_LAYERS", "DEBUG_DISPLAY"];
        var debugPass = new SyntheticPassDef("ForwardOnly", "ForwardOnly", [debugOnlyVariant], [debugOnlyVariant], vsDxbc, psDxbc, BuildMvpVertexBuffers(), []);
        var debugSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            string.Empty,
            [debugPass]);
        var debugReader = new SyntheticShaderPreviewReader("Shader Graphs/SyntheticDebugOnly", [debugSub]);
        Assert.Throws<NotSupportedException>(() => HdrpRenderPipelineProvider.PreparePass(
            debugReader, debugSub, debugPass, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal), compatible: null, frame: frame3Rt));

        // Case D: DecalProjector pass with only LOD_FADE_CROSSFADE variant must STILL fail when material does not enable LOD_FADE_CROSSFADE!
        string[] decalVariant = ["DECALS_3RT", "LOD_FADE_CROSSFADE"];
        var decalPass = new SyntheticPassDef("DBufferProjector", "DBufferProjector", [decalVariant], [decalVariant], vsDxbc, psDxbc, BuildMvpVertexBuffers(), []);
        var decalSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            string.Empty,
            [decalPass]);
        var decalReader = new SyntheticShaderPreviewReader("HDRP/SyntheticDecal", [decalSub]);
        Assert.Throws<NotSupportedException>(() => HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
            decalReader, decalSub, decalPass, new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal), compatible: null, frame: frame3Rt));
    }

    [Fact]
    public void HdrpRenderPipelineProvider_ProvidesNeutralDefaultTexturesForAtmosphericScatteringAndColorPyramid()
    {
        var provider = HdrpRenderPipelineProvider.Instance;
        var ambient = new NumericsVector3(0.25f, 0.30f, 0.35f);

        foreach (string lutName in new[] { "_AirSingleScatteringTexture", "_AerosolSingleScatteringTexture", "_MultipleScatteringTexture" })
        {
            var tex3d = provider.TryProvideDefaultTexture(lutName, ShaderPreviewTextureDimension.Texture3D, ambient, reversedZ: true);
            Assert.NotNull(tex3d);
            Assert.Equal(ShaderPreviewTextureDimension.Texture3D, tex3d!.Dimension);
        }

        var colorPyr2d = provider.TryProvideDefaultTexture("_ColorPyramidTexture", ShaderPreviewTextureDimension.Texture2D, ambient, reversedZ: true);
        Assert.NotNull(colorPyr2d);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, colorPyr2d!.Dimension);

        var colorPyrArr = provider.TryProvideDefaultTexture("_ColorPyramidTexture", ShaderPreviewTextureDimension.Texture2DArray, ambient, reversedZ: true);
        Assert.NotNull(colorPyrArr);
        Assert.Equal(ShaderPreviewTextureDimension.Texture2DArray, colorPyrArr!.Dimension);
    }

    // -------------------------------------------------------------------------
    // 5. Vulkan DXBC-to-SPIR-V SwapC (Opcode 142): Bit-Preservation, Aliasing,
    //    Null Dest, Float Modifiers & D3D11/Vulkan Execution Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanDxbcTranslator_SwapC_PreservesBitsHandlesAliasingNullDestAndMatchesD3D11()
    {
        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildSwapCTestPixelShaderDxbc();

        // 1. Validate DXBC parsing & SPIR-V translation statically even on headless hosts.
        var parsedPs = DxbcParser.Parse(psDxbc);
        Assert.Contains(parsedPs.Instructions, inst => inst.Opcode == DxbcOpcode.SwapC);

        byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(parsedPs, VulkanShaderTargetProfile.DefaultVulkan11);
        var validator = new VulkanShaderTranslator();
        var resolved = validator.ResolveStage(spirv, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Pixel, "main");
        Assert.Equal(PreviewShaderIrFormat.SpirV, resolved.SourceFormat);
        Assert.True(spirv.Length >= 20);

        // 2. Also validate Null-destination + aliased + float-modifier SwapC shader translates to valid SPIR-V.
        byte[] edgePsDxbc = BuildSwapCEdgeCasesPixelShaderDxbc();
        byte[] edgeSpirv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(edgePsDxbc), VulkanShaderTargetProfile.DefaultVulkan11);
        var edgeResolved = validator.ResolveStage(edgeSpirv, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Pixel, "main");
        Assert.Equal(PreviewShaderIrFormat.SpirV, edgeResolved.SourceFormat);

        if (!IsD3D11Available())
        {
            return;
        }

        // 3. Render both on D3D11 and Vulkan and verify exact expected RGBA + 0 channel diff!
        // Shader executes:
        //   r0 = (0.20, 0.40, 0.60, 1.00)
        //   r1 = (0.85, 0.15, 0.90, 1.00)
        //   r2 = (1.0,  0.0,  1.0,  0.0)   (cond: x!=0 swap, y==0 keep, z!=0 swap, w==0 keep)
        //   swapc r0.xyzw, r1.xyzw, r2.xyzw, r0.xyzw, r1.xyzw  (aliased dst0=src1=r0, dst1=src2=r1!)
        //   -> r0 becomes (0.85, 0.40, 0.90, 1.00), r1 becomes (0.20, 0.15, 0.60, 1.00)
        //   swapc null, r3.xyzw, l(1, 1, 0, 0), r0.xyzw, r1.xyzw
        //   -> r3 gets dst1 = (r0.x, r0.y, r1.z, r1.w) = (0.85, 0.40, 0.60, 1.00)
        //   o0 = r3
        var passDef = new SyntheticPassDef("Always", "Always", [[]], [[]], vsDxbc, psDxbc, BuildMvpVertexBuffers(), []);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Synthetic/SwapCParity", [sub]);
        var scene = ShaderPreviewService.PrepareFromReader(reader, CreateSyntheticMaterial([]));

        const int size = 32;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 3f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        var noTonemapEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: false, AllLayersGrading, [new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.None)])
        };
        var lighting = CreateBasicLighting(noTonemapEnv, eye);
        Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.CreateScale(4f, 4f, 1f), 3f)];

        byte[] d3dPixels;
        using (var d3dRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice()))
        {
            d3dRenderer.AddMaterial(1, scene);
            AddUnitQuadMesh(d3dRenderer, 1);
            d3dPixels = d3dRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
        }

        var d3dPx = ReadPixel(d3dPixels, size, size / 2, size / 2);
        // Expected linear (0.85, 0.40, 0.60) -> sRGB approx (237, 170, 203)
        Assert.InRange(d3dPx.R, 228, 245);
        Assert.InRange(d3dPx.G, 160, 180);
        Assert.InRange(d3dPx.B, 195, 212);

        if (IsVulkanAvailable())
        {
            byte[] vkPixels;
            using (var vkRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice()))
            {
                vkRenderer.AddMaterial(1, scene);
                AddUnitQuadMesh(vkRenderer, 1);
                vkPixels = vkRenderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far).RgbaPixels;
            }

            var vkPx = ReadPixel(vkPixels, size, size / 2, size / 2);
            _output.WriteLine($"SwapC pixel parity: D3D11={d3dPx}, Vulkan={vkPx}");
            Assert.InRange(Math.Abs(d3dPx.R - vkPx.R), 0, 1);
            Assert.InRange(Math.Abs(d3dPx.G - vkPx.G), 0, 1);
            Assert.InRange(Math.Abs(d3dPx.B - vkPx.B), 0, 1);
        }
    }

    // -------------------------------------------------------------------------
    // 6. Property-Driven ShaderLab Out-of-Range Enum Fallback vs Literal Guard
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreviewState_OutOfRangePropertyBackedEnum_FallsBackToDefault_WhileLiteralStillThrows()
    {
        var propertyBackedState = CreateDefaultSerializedShaderState();
        propertyBackedState.stencilOp.comp = MakeFloatValue(3f, string.Empty); // Equal (forces non-default stencil)
        propertyBackedState.stencilOp.fail = MakeFloatValue(0f, "_StencilFailOp");

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_StencilFailOp"] = new(8f, 0f, 0f, 0f) // Out-of-range for StencilOp [0..7]
        };

        var parsed = SerializedShaderPreviewState.Read(propertyBackedState, values);
        Assert.NotNull(parsed.Stencil);
        Assert.Equal(ShaderPreviewStencilOp.Keep, parsed.Stencil!.Front.Fail);

        // Literal out-of-range ShaderLab constant (no property name) must STILL throw InvalidDataException.
        var literalBadState = CreateDefaultSerializedShaderState();
        literalBadState.stencilOp.fail = MakeFloatValue(8f, string.Empty);
        Assert.Throws<InvalidDataException>(() => SerializedShaderPreviewState.Read(literalBadState, values));
    }

    // -------------------------------------------------------------------------
    // 7. URP Out-of-Bounds Camera Renderer Index, Stylized Global Tint Defaults
    //    & LDR Bloom Prefilter Clamping
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpCameraColorReader_OutOfBoundsCameraRendererIndex_FallsBackToDefaultRenderer()
    {
        const string UrpNs = PlayerRenderPipelineSettings.UniversalNamespace;
        using var manager = new AssetsManager();
        var gga = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", [6000, 0, 28, 1]);
        var ggm = CreateSyntheticSerializedFile(manager, "globalgamemanagers", [6000, 0, 28, 1]);
        ggm.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });

        var scene = CreateSyntheticSerializedFile(manager, "level0", [6000, 0, 28, 1]);
        scene.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });
        EnsureType(scene, ClassIDType.GameObject);
        EnsureType(scene, ClassIDType.Transform);
        EnsureType(scene, ClassIDType.Camera);
        EnsureType(scene, ClassIDType.MonoBehaviour);

        AddMonoScript(gga, 1001, "UniversalRenderPipelineAsset", UrpNs);
        AddMonoScript(gga, 1002, "UniversalRendererData", UrpNs);
        AddMonoScript(gga, 1003, "UniversalAdditionalCameraData", UrpNs);

        using var ggaStream = new MemoryStream();
        using var ggaBw = new BinaryWriter(ggaStream);
        // UniversalRendererData (#2001): 24B prefix + 0 features + 28B tail + renderingMode=1 (Deferred)
        AddMonoBehaviour(gga, ggaBw, 2001, 0, 1, 1002, "DefaultUrpRenderer", "AABBCCDDEEFF00112233445566778801", w =>
        {
            w.Write(new byte[24]); // m_RendererFeatures prefix
            w.Write(0);            // feature count = 0
            w.Write(new byte[28]); // tail before m_RenderingMode
            w.Write(1);            // RenderingMode = Deferred
        });

        // UniversalRenderPipelineAsset (#2002) with only 1 renderer (index 0)
        AddMonoBehaviour(gga, ggaBw, 2002, 0, 1, 1001, "UrpAsset", "AABBCCDDEEFF00112233445566778802", w =>
        {
            w.Write(12); // k_AssetVersion
            w.Write(12); // k_AssetPreviousVersion
            w.Write(1);  // m_RendererType
            WritePPtr(w, 0, 0); // m_RendererData (obsolete)
            w.Write(1);  // m_RendererDataList count = 1
            WritePPtr(w, 0, 2001);
            byte[] post = new byte[320];
            BitConverter.TryWriteBytes(post.AsSpan(0, 4), 0);    // m_DefaultRendererIndex = 0
            post[4] = 1;                                          // m_RequireDepthTexture
            post[8] = 0;                                          // m_RequireOpaqueTexture
            post[20] = 1;                                         // m_SupportsHDR
            BitConverter.TryWriteBytes(post.AsSpan(64, 4), 256);
            BitConverter.TryWriteBytes(post.AsSpan(68, 4), 512);
            BitConverter.TryWriteBytes(post.AsSpan(72, 4), 1024);
            BitConverter.TryWriteBytes(post.AsSpan(76, 4), 1);    // probeBlending
            BitConverter.TryWriteBytes(post.AsSpan(80, 4), 1);    // probeBoxProjection
            BitConverter.TryWriteBytes(post.AsSpan(84, 4), 0);    // probeAtlas
            BitConverter.TryWriteBytes(post.AsSpan(212, 4), 1);   // m_ColorGradingMode = HDR
            BitConverter.TryWriteBytes(post.AsSpan(216, 4), 32);  // LUT size
            w.Write(post);
        });
        FinalizeBinaryFile(gga, ggaStream);

        using var ggmStream = new MemoryStream();
        using var ggmBw = new BinaryWriter(ggmStream);
        AddBinaryObject(ggm, ggmBw, 1, ClassIDType.GraphicsSettings, "B256A381CA4E71209D4957BC77A56694", w =>
        {
            w.Write(new byte[7 * 16 + 4]);
            w.Write(0); w.Write(0); w.Write(0);
            WritePPtr(w, 0, 0);
            WritePPtr(w, 1, 2002); // m_CustomRenderPipeline -> gga#2002
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[8]);
            WritePPtr(w, 0, 0); // no global settings
            w.Write(1);
            w.Write((short)0);
        });
        FinalizeBinaryFile(ggm, ggmStream);

        // Camera referencing out-of-bounds rendererIndex = 3 when only 1 renderer exists!
        using var sceneStream = new MemoryStream();
        using var sceneBw = new BinaryWriter(sceneStream);
        AddGameObjectAndTransform(scene, goId: 300, trId: 301, "MainCamera", isActive: true, layer: 0, components: [301, 302, 303]);
        AddStubCamera(scene, camId: 302, goId: 300);
        AddMonoBehaviour(scene, sceneBw, 303, 300, 1, 1003, string.Empty, "AABBCCDDEEFF00112233445566778803", w =>
        {
            WriteAlignedBool(w, true);  // m_RenderShadows
            w.Write(-1);                // m_RequiresDepthTextureOption
            w.Write(-1);                // m_RequiresOpaqueTextureOption
            w.Write(0);                 // m_CameraType = Base
            w.Write(0);                 // m_Cameras count
            byte[] post = new byte[128];
            BitConverter.TryWriteBytes(post.AsSpan(0, 4), 3);    // m_RendererIndex = 3 (OUT OF BOUNDS for 1-element list!)
            BitConverter.TryWriteBytes(post.AsSpan(4, 4), 1u);   // m_VolumeLayerMask
            BitConverter.TryWriteBytes(post.AsSpan(20, 4), 0);   // m_VolumeFrameworkUpdateModeOption
            post[24] = 0;                                        // m_RenderPostProcessing
            w.Write(post);
        }, scriptFileId: 1);
        FinalizeBinaryFile(scene, sceneStream);

        var data = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, data.ActiveRenderPipeline);
        Assert.NotNull(data.UrpSettings);
    }

    [Fact]
    public void UrpRenderPipelineProvider_StylizedGlobalMultiplicativeDefaults_ResolveToNeutralValues()
    {
        var provider = UrpRenderPipelineProvider.Instance;
        var dummyScene = ShaderPreviewService.PrepareFromReader(
            new SyntheticShaderPreviewReader("Synthetic/UrpDummy",
                [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, string.Empty,
                    [new SyntheticPassDef("UniversalForward", "UniversalForward", [[]], [[]], BuildTransformPosVertexShaderDxbc(), BuildConstantColorPixelShaderDxbc(0, 0), BuildMvpVertexBuffers(), [])])]),
            CreateSyntheticMaterial([]));
        var dummyDraw = Assert.Single(dummyScene.Operations.OfType<ShaderPreviewDraw>());
        var ctx = new PipelineUniformContext(dummyScene, dummyDraw, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsVector3.Zero, 64, 0f, 0f, null, null, null, 64);

        Assert.True(provider.TryResolveVector("_NiloToonGlobalEnviGITintColor", 1, 0, in ctx, out var giTint));
        Assert.Equal(NumericsVector4.One, giTint);
        Assert.True(provider.TryResolveVector("_NiloToonGlobalLightColorMultiplier", 1, 0, in ctx, out var lightMul));
        Assert.Equal(NumericsVector4.One, lightMul);
        Assert.True(provider.TryResolveVector("_NiloToonGlobalSurfaceColorMultiplier", 1, 0, in ctx, out var surfMul));
        Assert.Equal(NumericsVector4.One, surfMul);
        Assert.True(provider.TryResolveVector("_NiloToonGlobalEnviShadowBorderTintColor", 1, 0, in ctx, out var borderTint));
        Assert.Equal(new NumericsVector4(1f, 1f, 1f, 0f), borderTint);
    }

    [Fact]
    public void UrpLdrBloom_ClampsHdrInputToUnitRange_PreventingUnclampedBloomWhiteout()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 128;
        var (view, projection, eye, near, far) = CreateFrontCamera(distance: 4f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var darkBgMat = BuildUrpUnlitColorMaterial("Synthetic/LdrBloomBg", new NumericsVector4(0.02f, 0.02f, 0.02f, 1f));
        var superBrightMat = BuildUrpUnlitColorMaterial("Synthetic/LdrBloomSpike", new NumericsVector4(20f, 18f, 12f, 1f));

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(6f, 6f, 1f), ViewDepth: 4.0f),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.45f, 0.45f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.1f), ViewDepth: 3.9f)
        ];

        Scene3DShaderFrame Render(D3D11ShaderPreviewRenderer.SceneRenderer r, bool hdrGrading, bool? cameraHdr = null)
        {
            var volume = new Scene3DColorVolume(
                Weight: 1f, BlendDistance: 0f, Colliders: null,
                PostExposure: 0f, Contrast: 0f, Saturation: 0f,
                Tonemapping: Scene3DTonemapping.Neutral)
            {
                Bloom = new Scene3DUrpBloomOverride(true, Threshold: 0.85f, Intensity: 1.4f, Scatter: 0.55f, Clamp: 65472f, TintLinear: NumericsVector3.One)
            };
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: hdrGrading, AllLayersGrading, [volume])
            };
            var lighting = CreateBasicLighting(env, eye);
            if (cameraHdr.HasValue)
            {
                var camera = new Scene3DCameraInfo(default, "Bloom", eye, -NumericsVector3.UnitZ, NumericsVector3.UnitY,
                    near, far, 60f, null, uint.MaxValue, true, true, false, null, AllLayersGrading)
                {
                    AllowHdr = cameraHdr.Value
                };
                lighting = lighting with { Camera = camera };
            }
            return r.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, near, far);
        }

        using var d3dRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        d3dRenderer.AddMaterial(1, darkBgMat);
        d3dRenderer.AddMaterial(2, superBrightMat);
        AddUnitQuadMesh(d3dRenderer, 1);

        var hdrFrame = Render(d3dRenderer, hdrGrading: true);
        var ldrFrame = Render(d3dRenderer, hdrGrading: false);

        // Sample surrounding dark background outside the bright quad (offset +22px from center 64,64).
        var hdrHalo = ReadPixel(hdrFrame.RgbaPixels, size, 86, 64);
        var ldrHalo = ReadPixel(ldrFrame.RgbaPixels, size, 86, 64);
        _output.WriteLine($"URP Bloom halo @ (86,64): HDR={hdrHalo}, LDR={ldrHalo}");

        Assert.True(hdrHalo.R > ldrHalo.R + 40,
            $"Expected LDR URP bloom to clamp HDR spike to [0,1] and stay well below HDR bloom halo: hdr={hdrHalo}, ldr={ldrHalo}.");
        Assert.True(ldrHalo.R < 140,
            $"Expected LDR URP bloom halo around dark background not to blow out white: ldr={ldrHalo}.");
        var hdrCamera = Render(d3dRenderer, hdrGrading: false, cameraHdr: true);
        var ldrCamera = Render(d3dRenderer, hdrGrading: true, cameraHdr: false);
        Assert.True(ReadPixel(hdrCamera.RgbaPixels, size, 86, 64).R > ReadPixel(ldrCamera.RgbaPixels, size, 86, 64).R + 40);

        if (IsVulkanAvailable())
        {
            using var vkRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice());
            vkRenderer.AddMaterial(1, darkBgMat);
            vkRenderer.AddMaterial(2, superBrightMat);
            AddUnitQuadMesh(vkRenderer, 1);
            var vkLdrFrame = Render(vkRenderer, hdrGrading: false);
            var vkLdrHalo = ReadPixel(vkLdrFrame.RgbaPixels, size, 86, 64);
            Assert.InRange(Math.Abs(ldrHalo.R - vkLdrHalo.R), 0, 2);
            Assert.InRange(Math.Abs(ldrHalo.G - vkLdrHalo.G), 0, 2);
            Assert.InRange(Math.Abs(ldrHalo.B - vkLdrHalo.B), 0, 2);
        }
    }

    // -------------------------------------------------------------------------
    // Synthetic Fixtures & DXBC Builders
    // -------------------------------------------------------------------------

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        IReadOnlyList<string[]> VertexVariants,
        IReadOnlyList<string[]> FragmentVariants,
        byte[] VsDxbc,
        byte[] PsDxbc,
        ShaderPreviewBuffer[] VsBuffers,
        ShaderPreviewBuffer[] PsBuffers)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, string.Empty, [0], [0])
    {
        public override bool HasDirect3D11 => true;
    }

    private sealed class SyntheticShaderPreviewReader(string name, IReadOnlyList<ShaderPreviewSubShader> subShaders)
        : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef s)
            {
                return [];
            }
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => s.VertexVariants,
                ShaderPreviewProgramKind.Pixel => s.FragmentVariants,
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> keywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            var s = (SyntheticPassDef)pass;
            string[]? matchedV = MatchVariant(s.VertexVariants, keywords);
            string[]? matchedF = MatchVariant(s.FragmentVariants, keywords);
            if (matchedV == null || matchedF == null)
            {
                throw new NotSupportedException($"No matching synthetic variant for pass '{pass.DisplayName}'.");
            }
            var used = matchedV.Concat(matchedF).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var vsStage = new ShaderPreviewStage(s.VsDxbc, s.VsBuffers, []);
            var psStage = new ShaderPreviewStage(s.PsDxbc, s.PsBuffers, []);
            var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual };
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, used, state, vsStage, psStage);
        }

        private static string[]? MatchVariant(IReadOnlyList<string[]> variants, IReadOnlySet<string> active)
        {
            var declared = variants.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
            var filtered = active.Where(declared.Contains).ToHashSet(StringComparer.Ordinal);
            foreach (var v in variants)
            {
                if (v.Length == filtered.Count && v.All(filtered.Contains))
                {
                    return v;
                }
            }
            return null;
        }
    }

    private static ShaderPreviewScene BuildUrpUnlitColorMaterial(string name, NumericsVector4 color)
    {
        byte[] vsDxbc = BuildTransformPosVertexShaderDxbc();
        byte[] psDxbc = BuildConstantColorPixelShaderDxbc(cbSlot: 0, cbIndex: 0);
        var psBuf = new ShaderPreviewBuffer("$Globals", 0, 16,
            [new ShaderPreviewParameter("_BaseColor", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)]);
        var passDef = new SyntheticPassDef("ForwardLit", "UniversalForward", [[]], [[]], vsDxbc, psDxbc, BuildMvpVertexBuffers(), [psBuf]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [passDef]);
        var reader = new SyntheticShaderPreviewReader(name, [sub]);
        var mat = CreateSyntheticMaterial([]);
        mat.m_SavedProperties.m_Colors = [new KeyValuePair<string, Color>("_BaseColor", new Color(color.X, color.Y, color.Z, color.W))];
        return ShaderPreviewService.PrepareFromReader(reader, mat);
    }

    private static ShaderPreviewBuffer[] BuildMvpVertexBuffers() =>
    [
        new ShaderPreviewBuffer("UnityPerDraw", 0, 64,
            [new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)]),
        new ShaderPreviewBuffer("UnityPerFrame", 1, 64,
            [new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)])
    ];

    private static Material CreateSyntheticMaterial(string[] keywords)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = "SyntheticMaterial";
        mat.m_ValidKeywords = keywords;
        mat.m_InvalidKeywords = [];
        mat.m_CustomRenderQueue = 2000;
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [],
            m_Floats = [],
            m_Colors = [],
            m_Ints = []
        };
        return mat;
    }

    private static SerializedShaderFloatValue MakeFloatValue(float val, string name)
    {
        var v = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
        v.val = val;
        v.name = name;
        return v;
    }

    private static SerializedShaderState CreateDefaultSerializedShaderState()
    {
        SerializedShaderFloatValue F(float v) => MakeFloatValue(v, string.Empty);
        SerializedStencilOp Stencil()
        {
            var s = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            s.pass = F(0); s.fail = F(0); s.zFail = F(0); s.comp = F(8);
            return s;
        }
        var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        rt.srcBlend = F(1); rt.destBlend = F(0); rt.srcBlendAlpha = F(1); rt.destBlendAlpha = F(0);
        rt.blendOp = F(0); rt.blendOpAlpha = F(0); rt.colMask = F(15);

        var fogCol = (SerializedShaderVectorValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderVectorValue));
        fogCol.x = F(0); fogCol.y = F(0); fogCol.z = F(0); fogCol.w = F(0); fogCol.name = string.Empty;
        var tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        tags.tags = [];

        var st = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        st.m_Name = "Pass";
        st.rtBlend = [rt];
        st.rtSeparateBlend = false;
        st.zClip = F(1);
        st.zTest = F(4);
        st.zWrite = F(1);
        st.culling = F(2);
        st.offsetFactor = F(0);
        st.offsetUnits = F(0);
        st.alphaToMask = F(0);
        st.stencilOp = Stencil();
        st.stencilOpFront = Stencil();
        st.stencilOpBack = Stencil();
        st.stencilReadMask = F(255);
        st.stencilWriteMask = F(255);
        st.stencilRef = F(0);
        st.fogStart = F(0);
        st.fogEnd = F(0);
        st.fogDensity = F(0);
        st.fogColor = fogCol;
        st.fogMode = FogMode.Unknown;
        st.gpuProgramID = 0;
        st.m_Tags = tags;
        st.m_LOD = 0;
        st.lighting = false;
        return st;
    }

    private static Scene3DEffectiveLighting CreateBasicLighting(
        Scene3DEnvironmentInfo env,
        NumericsVector3 eye,
        NumericsVector3? lightDirRH = null,
        float intensity = 1.5f)
    {
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, lightDirRH ?? new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, intensity, 0f, true);
        return Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye, float Near, float Far) CreateFrontCamera(float distance)
    {
        const float near = 0.1f;
        const float far = 100f;
        var eye = new NumericsVector3(0f, 0f, distance);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, near, far);
        return (view, projection, eye, near, far);
    }

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int o = (y * width + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    // --- DXBC Hand-Assembled Minimal SM4.0 Shaders ---

    private static byte[] BuildTransformPosVertexShaderDxbc()
    {
        byte[] isgn = BuildDxbcSig([("POSITION", 0, 0, 3, 0, 7)]);
        byte[] osgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        uint oneF = BitConverter.SingleToUInt32Bits(1f);

        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
            // dcl_constantbuffer cb0[4], immediateIndexed (unity_ObjectToWorld)
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 4u,
            // dcl_constantbuffer cb1[4], immediateIndexed (unity_MatrixVP)
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 1u, 4u,
            // dcl_input v0.xyz
            (3u << 24) | 95u, EncodeDst(1, 0x7), 0u,
            // dcl_output_siv o0.xyzw, position
            (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
            // dcl_temps 2
            (2u << 24) | 104u, 2u,
            // world = v0.x*cb0[0] + v0.y*cb0[1] + v0.z*cb0[2] + cb0[3]
            (8u << 24) | 56u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x00), 0u, EncodeCbSrc(0xE4), 0u, 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x55), 0u, EncodeCbSrc(0xE4), 0u, 1u, EncodeSrc(0, 0xE4), 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0xAA), 0u, EncodeCbSrc(0xE4), 0u, 2u, EncodeSrc(0, 0xE4), 0u,
            (8u << 24) | 0u, EncodeDst(0, 0xF), 0u, EncodeSrc(0, 0xE4), 0u, EncodeCbSrc(0xE4), 0u, 3u,
            // clip = r0.x*cb1[0] + r0.y*cb1[1] + r0.z*cb1[2] + r0.w*cb1[3]
            (8u << 24) | 56u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0x00), 0u, EncodeCbSrc(0xE4), 1u, 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0x55), 0u, EncodeCbSrc(0xE4), 1u, 1u, EncodeSrc(0, 0xE4), 1u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0xAA), 0u, EncodeCbSrc(0xE4), 1u, 2u, EncodeSrc(0, 0xE4), 1u,
            (10u << 24) | 50u, EncodeDst(2, 0xF), 0u, EncodeSrc(0, 0xFF), 0u, EncodeCbSrc(0xE4), 1u, 3u, EncodeSrc(0, 0xE4), 1u,
            (1u << 24) | 62u
        ];
        _ = oneF;
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", WordsToBytes(words))]);
    }

    private static byte[] BuildConstantColorPixelShaderDxbc(uint cbSlot, uint cbIndex)
    {
        byte[] isgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([("SV_Target", 0, 0, 3, 0, 15)]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            (4u << 24) | 89u, (2u << 20) | (8u << 12), cbSlot, cbIndex + 1u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (6u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeCbSrc(0xE4), cbSlot, cbIndex,
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", WordsToBytes(words))]);
    }

    private static byte[] BuildBuiltInDeferredGBufferPixelShaderDxbc(
        NumericsVector4 albedo,
        NumericsVector4 encodedNormal,
        NumericsVector4 emission)
    {
        byte[] isgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([
            ("SV_Target", 0, 0, 3, 0, 15),
            ("SV_Target", 1, 0, 3, 1, 15),
            ("SV_Target", 2, 0, 3, 2, 15),
            ("SV_Target", 3, 0, 3, 3, 15)
        ]);
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 2u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 3u,
            // mov o0, albedo
            (8u << 24) | 54u, EncodeDst(2, 0xF), 0u, (2u << 0) | (4u << 12), Bits(albedo.X), Bits(albedo.Y), Bits(albedo.Z), Bits(albedo.W),
            // mov o1, (0.04, 0.04, 0.04, 0.5)
            (8u << 24) | 54u, EncodeDst(2, 0xF), 1u, (2u << 0) | (4u << 12), Bits(0.04f), Bits(0.04f), Bits(0.04f), Bits(0.5f),
            // mov o2, encodedNormal
            (8u << 24) | 54u, EncodeDst(2, 0xF), 2u, (2u << 0) | (4u << 12), Bits(encodedNormal.X), Bits(encodedNormal.Y), Bits(encodedNormal.Z), Bits(encodedNormal.W),
            // mov o3, emission
            (8u << 24) | 54u, EncodeDst(2, 0xF), 3u, (2u << 0) | (4u << 12), Bits(emission.X), Bits(emission.Y), Bits(emission.Z), Bits(emission.W),
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", WordsToBytes(words))]);
    }

    private static byte[] BuildSwapCTestPixelShaderDxbc()
    {
        // SM5.0 (SHEX) pixel shader executing aliased swapc + null-destination swapc (DxbcOpcode.SwapC = 142).
        byte[] isgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([("SV_Target", 0, 0, 3, 0, 15)]);
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
        const uint nullOperand = 13u << 12; // DxbcOperandType.Null, 0-D index, 0-comp
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0050u, 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (2u << 24) | 104u, 4u, // dcl_temps 4
            // mov r0, l(0.20, 0.40, 0.60, 1.00)
            (8u << 24) | 54u, EncodeDst(0, 0xF), 0u, (2u << 0) | (4u << 12), Bits(0.20f), Bits(0.40f), Bits(0.60f), Bits(1.00f),
            // mov r1, l(0.85, 0.15, 0.90, 1.00)
            (8u << 24) | 54u, EncodeDst(0, 0xF), 1u, (2u << 0) | (4u << 12), Bits(0.85f), Bits(0.15f), Bits(0.90f), Bits(1.00f),
            // mov r2, l(1.0, 0.0, 1.0, 0.0)
            (8u << 24) | 54u, EncodeDst(0, 0xF), 2u, (2u << 0) | (4u << 12), Bits(1.0f), Bits(0.0f), Bits(1.0f), Bits(0.0f),
            // swapc r0.xyzw, r1.xyzw, r2.xyzw, r0.xyzw, r1.xyzw  (1 + 2 + 2 + 2 + 2 + 2 = 11 words)
            (11u << 24) | 142u,
            EncodeDst(0, 0xF), 0u,
            EncodeDst(0, 0xF), 1u,
            EncodeSrc(0, 0xE4), 2u,
            EncodeSrc(0, 0xE4), 0u,
            EncodeSrc(0, 0xE4), 1u,
            // swapc null, r3.xyzw, l(1.0, 1.0, 0.0, 0.0), r0.xyzw, r1.xyzw (1 + 1 + 2 + 5 + 2 + 2 = 13 words)
            (13u << 24) | 142u,
            nullOperand,
            EncodeDst(0, 0xF), 3u,
            (2u << 0) | (4u << 12), Bits(1.0f), Bits(1.0f), Bits(0.0f), Bits(0.0f),
            EncodeSrc(0, 0xE4), 0u,
            EncodeSrc(0, 0xE4), 1u,
            // mov o0, r3
            (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(0, 0xE4), 3u,
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHEX", WordsToBytes(words))]);
    }

    private static byte[] BuildSwapCEdgeCasesPixelShaderDxbc()
    {
        // Tests float neg modifier on src1 + null dst1.
        byte[] isgn = BuildDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDxbcSig([("SV_Target", 0, 0, 3, 0, 15)]);
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
        const uint nullOperand = 13u << 12;
        // Extended operand with negate modifier: bit31 = extended, ext token = (1 << 6) | 1 (Negate = bit 6, type 1 = Modifier)
        uint negSrc0Token = EncodeSrc(0, 0xE4) | 0x80000000u;
        const uint negModifierToken = (1u << 6) | 1u;
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0050u, 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (2u << 24) | 104u, 3u,
            (8u << 24) | 54u, EncodeDst(0, 0xF), 0u, (2u << 0) | (4u << 12), Bits(-0.5f), Bits(-0.5f), Bits(-0.5f), Bits(-1.0f),
            (8u << 24) | 54u, EncodeDst(0, 0xF), 1u, (2u << 0) | (4u << 12), Bits(0.25f), Bits(0.25f), Bits(0.25f), Bits(1.0f),
            // swapc r2.xyzw, null, l(0, 1, 0, 1), -r0.xyzw, r1.xyzw  (1 + 2 + 1 + 5 + 3 + 2 = 14 words)
            (14u << 24) | 142u,
            EncodeDst(0, 0xF), 2u,
            nullOperand,
            (2u << 0) | (4u << 12), Bits(0f), Bits(1f), Bits(0f), Bits(1f),
            negSrc0Token, negModifierToken, 0u,
            EncodeSrc(0, 0xE4), 1u,
            (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(0, 0xE4), 2u,
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHEX", WordsToBytes(words))]);
    }

    private static uint EncodeDst(uint regType, uint writeMask) =>
        (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

    private static uint EncodeSrc(uint regType, uint swizzle) =>
        (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

    private static uint EncodeCbSrc(uint swizzle) =>
        (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

    private static byte[] WordsToBytes(uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static byte[] BuildDxbcSig((string Name, uint Index, uint SysVal, uint CompType, uint Register, byte Mask)[] elements)
    {
        int headerBytes = 8 + elements.Length * 24;
        var strings = new List<byte>();
        var nameOffsets = new int[elements.Length];
        for (int i = 0; i < elements.Length; i++)
        {
            nameOffsets[i] = headerBytes + strings.Count;
            strings.AddRange(Encoding.ASCII.GetBytes(elements[i].Name));
            strings.Add(0);
        }
        while ((strings.Count & 3) != 0) strings.Add(0);
        var chunk = new byte[headerBytes + strings.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0), (uint)elements.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), 8u);
        for (int i = 0; i < elements.Length; i++)
        {
            int off = 8 + i * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 0), (uint)nameOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 4), elements[i].Index);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 8), elements[i].SysVal);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 12), elements[i].CompType);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 16), elements[i].Register);
            chunk[off + 20] = elements[i].Mask;
            chunk[off + 21] = elements[i].Mask;
        }
        strings.CopyTo(chunk, headerBytes);
        return chunk;
    }

    private static byte[] PackDxbc((string Tag, byte[] Payload)[] chunks)
    {
        int offset = 32 + chunks.Length * 4;
        int total = offset;
        foreach (var (_, payload) in chunks) total += 8 + payload.Length;
        var dxbc = new byte[total];
        Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28), (uint)chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32 + i * 4), (uint)offset);
            Encoding.ASCII.GetBytes(chunks[i].Tag).CopyTo(dxbc, offset);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(offset + 4), (uint)chunks[i].Payload.Length);
            chunks[i].Payload.CopyTo(dxbc, offset + 8);
            offset += 8 + chunks[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, dxbc.AsSpan(4, 16));
        return dxbc;
    }

    // --- Synthetic SerializedFile / Stripped Binary Helpers ---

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
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = version;
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void RegisterSyntheticGlobalGameManagers(AssetsManager manager, SerializedFile source)
    {
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers", source.version);
        managers.originalPath = Path.Combine(Path.GetDirectoryName(source.originalPath)!, "globalgamemanagers");
        managers.m_Types = source.m_Types;
        managers.m_Objects = source.m_Objects;
        managers.Objects = source.Objects;
        managers.ObjectsDic = source.ObjectsDic;
        managers.ObjectInfoDic = source.ObjectInfoDic;
        managers.reader = source.reader.Clone();
    }

    private static void EnsureType(SerializedFile file, ClassIDType classId)
    {
        if (!file.m_Types.Any(t => t.classID == (int)classId))
        {
            file.m_Types.Add(new SerializedType { classID = (int)classId });
        }
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Synthetic.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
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

    private static void AddStubCamera(SerializedFile file, long camId, long goId)
    {
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = file;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, file);
        cam.m_Enabled = 1;
        cam.m_FieldOfView = 60f;
        cam.m_NearClipPlane = 0.1f;
        cam.m_FarClipPlane = 1000f;
        cam.m_BackGroundColor = new Color(0.1f, 0.1f, 0.1f, 1f);
        cam.m_CullingMask = uint.MaxValue;
        file.Objects.Add(cam);
        file.ObjectsDic[camId] = cam;
        var info = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera, typeID = (int)ClassIDType.Camera };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[camId] = info;
    }

    private static void AddStubLight(SerializedFile file, long lightId, long goId, LightType kind, float intensity)
    {
        var light = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        light.assetsFile = file;
        light.m_PathID = lightId;
        light.type = ClassIDType.Light;
        light.m_GameObject = new PPtr<GameObject>(0, goId, file);
        light.m_Enabled = 1;
        light.m_Type = kind;
        light.m_Intensity = intensity;
        light.m_Color = new Color(1f, 1f, 1f, 1f);
        light.m_Range = 1000f;
        light.m_SpotAngle = 30f;
        file.Objects.Add(light);
        file.ObjectsDic[lightId] = light;
        var info = new ObjectInfo { m_PathID = lightId, classID = (int)ClassIDType.Light, typeID = (int)ClassIDType.Light };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[lightId] = info;
    }

    private static void AddStubMaterial(SerializedFile file, long matId, string name)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = file;
        mat.m_PathID = matId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        file.Objects.Add(mat);
        file.ObjectsDic[matId] = mat;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)classId,
            typeID = (int)classId,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goId, byte enabled,
        long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody, int scriptFileId = 0)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goId);
        bw.Write(enabled);
        bw.Write(new byte[3]);
        WritePPtr(bw, scriptFileId, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType { classID = (int)ClassIDType.MonoBehaviour, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            typeID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;

        var mb = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
        mb.assetsFile = file;
        mb.m_PathID = pathId;
        mb.type = ClassIDType.MonoBehaviour;
        mb.serializedType = st;
        mb.byteSize = (uint)size;
        mb.m_GameObject = new PPtr<GameObject>(0, goId, file);
        mb.m_Enabled = enabled;
        mb.m_Script = new PPtr<MonoScript>(scriptFileId, scriptPathId, file);
        mb.m_Name = name;
        file.Objects.Add(mb);
        file.ObjectsDic[pathId] = mb;
    }

    private static void FinalizeBinaryFile(SerializedFile file, MemoryStream backing)
    {
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.fileName, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        foreach (var obj in file.Objects)
        {
            if (file.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) && info.byteSize > 0)
            {
                obj.reader = new ObjectReader(file.reader.Clone(), file, info);
            }
        }
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write(value ? (byte)1 : (byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter w)
    {
        w.Write(0); // m_Values count = 0
        w.Write(0); // ScalableSettingSchemaId.m_Id length = 0
    }

    private static void WriteIntScalableSetting(BinaryWriter w, int v0, int v1, int v2, int v3)
    {
        w.Write(4);
        w.Write(v0); w.Write(v1); w.Write(v2); w.Write(v3);
        w.Write(0); // schemaId length = 0
    }

    private static void WriteIntParam(BinaryWriter w, bool ov, int val)
    {
        WriteAlignedBool(w, ov);
        w.Write(val);
    }

    private static void WriteFloatParam(BinaryWriter w, bool ov, float val)
    {
        WriteAlignedBool(w, ov);
        w.Write(val);
    }

    private static void WriteColorParam(BinaryWriter w, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(w, ov);
        w.Write(r); w.Write(g); w.Write(b); w.Write(a);
    }

    private static void WriteHdrp12Or13LightBody(BinaryWriter w, float lightDimmer, int lightLayersMask, float shadowDimmer, int shadowResOverride)
    {
        w.Write(4000f); // m_Intensity
        WriteAlignedBool(w, true); // m_EnableSpotReflector
        w.Write(1f);    // m_LuxAtDistance
        w.Write(0f);    // innerSpotPercent
        w.Write(100f);  // spotIesCutoffPercent
        w.Write(lightDimmer);
        w.Write(1f);    // m_VolumetricDimmer
        w.Write(2);     // m_LightUnit
        w.Write(10000f); // fadeDistance
        w.Write(10000f); // volumetricFadeDistance
        WriteAlignedBool(w, true);  // affectDiffuse
        WriteAlignedBool(w, true);  // affectSpecular
        WriteAlignedBool(w, false); // nonLightmappedOnly
        w.Write(0.5f); w.Write(0.5f); w.Write(1f); w.Write(0.025f); // width, height, aspect, radius
        w.Write(1f);    // softnessScale
        WriteAlignedBool(w, false); // useCustomSpotCone
        w.Write(30f);   // customSpotCone
        w.Write(0.99f); // maxSmoothness
        WriteAlignedBool(w, true);  // applyRangeAtten
        WriteAlignedBool(w, false); // displayAreaLightEmissiveMesh
        WritePPtr(w, 0, 0);         // areaCookie
        w.Write(new byte[24]);      // IESPoint, IESSpot
        w.Write(new byte[128]);     // raytracing..evsmBlurPasses
        w.Write(lightLayersMask);
        WriteAlignedBool(w, false); // linkShadowLayers
        w.Write(0.1f);              // shadowNearPlane
        w.Write(new byte[24]);      // blocker..maxDepthBias
        w.Write(shadowResOverride);
        WriteAlignedBool(w, true);  // shadowResUseOverride
        w.Write(2);                 // shadowResLevel
        w.Write(shadowDimmer);
        w.Write(1f);                // volumetricShadowDimmer
        w.Write(10000f);            // shadowFadeDistance
        w.Write(new byte[16]);      // useContactShadow + rayTracedContactShadow
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // shadowTint
        WriteAlignedBool(w, false); // penumbraTint
        w.Write(0.75f);             // normalBias
        w.Write(0.5f);              // slopeBias
        w.Write(new byte[20]);      // shadowUpdateMode..cachedShadowAngularThreshold
        w.Write(90f);               // barnDoorAngle
        w.Write(0.05f);             // barnDoorLength
        w.Write(new byte[8]);       // preserveCachedShadow, onDemandShadowRenderOnPlacement
        w.Write(0);                 // ratioCount
        w.Write(0);                 // borderCount
        w.Write(new byte[56]);      // shadowAlgorithm..obsoleteContactShadows
        w.Write(0); w.Write(0); w.Write(0); // pointLightHdType, spotLightShape, areaLightShape
    }
}
