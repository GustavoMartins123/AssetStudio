#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using K4os.Compression.LZ4;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SceneShaderAndHdrpFidelityTests
{
    // -------------------------------------------------------------------------
    // 1. Large Monolithic Shader Program Blobs (>64 MB) & Fatal-Segment Short-Circuit
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreview_DecompressesMonolithicSegmentOver64MB_WithoutArtificialCap()
    {
        const int paddingBeforeEntries = 65 * 1024 * 1024; // Past the historical 64 MB ceiling.
        byte[] expectedVs = BuildSyntheticDxbc(tag: 0x55AA0001u, payloadBytes: 128);
        byte[] expectedPs = BuildSyntheticDxbc(tag: 0x55AA0002u, payloadBytes: 128);

        var shader = BuildSyntheticLargeSegmentShader(expectedVs, expectedPs, paddingBeforeEntries);
        var reader = Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));

        var subShader = reader.SubShaders[0];
        var passDef = subShader.Passes[0];
        var emptyKeywords = new HashSet<string>(StringComparer.Ordinal);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);

        var prepared = reader.PreparePass(subShader, passDef, emptyKeywords, emptyValues);
        Assert.Equal(expectedVs, prepared.Vertex.Bytecode);
        Assert.Equal(expectedPs, prepared.Fragment.Bytecode);
    }

    [Fact]
    public void SerializedShaderPreview_RejectsCorruptSegmentBounds_AsFatalProgramBlobError()
    {
        byte[] vsCode = BuildSyntheticDxbc(tag: 0x11223344u, payloadBytes: 64);
        byte[] psCode = BuildSyntheticDxbc(tag: 0x55667788u, payloadBytes: 64);

        // Case A: segment offset + compressedLength exceeds compressedBlob length (truncated stream).
        var truncated = BuildSyntheticLargeSegmentShader(vsCode, psCode, leadingZeroPaddingBytes: 0);
        truncated.compressedLengths![0][0] = (uint)(truncated.compressedBlob!.Length + 16);
        var truncatedReader = ShaderPreviewReader.Read(truncated);
        var exTruncated = Assert.Throws<InvalidDataException>(() =>
            truncatedReader.PreparePass(
                truncatedReader.SubShaders[0],
                truncatedReader.SubShaders[0].Passes[0],
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)));
        Assert.True(ShaderPreviewReader.IsFatalProgramBlobException(exTruncated));

        // Case B: impossible LZ4 expansion ratio (> 256x + 64 bytes) from corrupt decompressedLength header.
        var impossibleRatio = BuildSyntheticLargeSegmentShader(vsCode, psCode, leadingZeroPaddingBytes: 0);
        impossibleRatio.decompressedLengths![0][0] = uint.MaxValue - 16u;
        var ratioReader = ShaderPreviewReader.Read(impossibleRatio);
        var exRatio = Assert.Throws<InvalidDataException>(() =>
            ratioReader.PreparePass(
                ratioReader.SubShaders[0],
                ratioReader.SubShaders[0].Passes[0],
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)));
        Assert.True(ShaderPreviewReader.IsFatalProgramBlobException(exRatio));
    }

    [Fact]
    public void RelaxedKeywordRetry_ShortCircuitsImmediatelyOnFatalProgramBlobFailure()
    {
        // Build 12 distinct vertex and 12 distinct pixel variants (144 candidate pairs if not short-circuited).
        var variants = Enumerable.Range(0, 12)
            .Select(i => new[] { $"_KW_{i}" })
            .ToArray();

        // 1) Generic pipeline matcher (Built-in / HDRP relaxed keyword loop)
        var builtinPass = new CountingFatalPassDef("ForwardBase", "ForwardBase", variants, variants);
        var builtinSubShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            string.Empty,
            [builtinPass]);
        var builtinReader = new CountingFatalShaderPreviewReader("Synthetic/FatalBuiltin", [builtinSubShader]);

        var fatalEx = Assert.Throws<InvalidDataException>(() =>
            RenderPipelineKeywordMatcher.PreparePassBestMatch(
                builtinReader,
                builtinSubShader,
                builtinPass,
                new HashSet<string>(StringComparer.Ordinal) { "_KW_0", "_EXTRA_A", "_EXTRA_B" },
                new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                allowRelaxed: true));
        Assert.True(ShaderPreviewReader.IsFatalProgramBlobException(fatalEx));
        Assert.Equal(1, builtinReader.PreparePassCalls);

        // 2) Universal Render Pipeline best-match preparation loop
        var urpPass = new CountingFatalPassDef("ForwardLit", "UniversalForward", variants, variants);
        var urpSubShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [urpPass]);
        var urpReader = new CountingFatalShaderPreviewReader("Universal Render Pipeline/FatalShader", [urpSubShader]);

        var urpMaterial = CreateSyntheticMaterial(["_KW_0", "_EXTRA_A", "_EXTRA_B"]);
        var urpEx = Assert.Throws<NotSupportedException>(() => ShaderPreviewService.PrepareFromReader(urpReader, urpMaterial));
        Assert.Contains("Synthetic fatal segment corruption", urpEx.Message, StringComparison.Ordinal);
        Assert.Equal(1, urpReader.PreparePassCalls);
    }

    // -------------------------------------------------------------------------
    // 2. Property-Driven Boolean Shader States & Custom Sky Shader Preparation
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreviewState_AllowsPropertyDrivenFloatBooleans_WhileValidatingLiteralAndEnumRanges()
    {
        var state = CreateMinimalShaderState();
        state.alphaToMask = MakeFloatVal(0f, "_AlphaToMask");
        state.zWrite = MakeFloatVal(1f, "_ZWrite");
        state.zClip = MakeFloatVal(1f, "_ZClip");
        state.culling = MakeFloatVal(2f, "_Cull");

        // Property-driven positive non-binary float (e.g. 6.5) evaluates truthy (>= 0.5) without throwing.
        var nonBinaryProps = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_AlphaToMask"] = new(6.5f, 0f, 0f, 0f),
            ["_ZWrite"] = new(0.25f, 0f, 0f, 0f),
            ["_ZClip"] = new(-2.0f, 0f, 0f, 0f)
        };
        var parsed = ReadSerializedState(state, nonBinaryProps);
        Assert.True(parsed.AlphaToMask);
        Assert.False(parsed.ZWrite);
        Assert.True(parsed.ZClip);

        // NaN / Infinity property values must still fail validation.
        var nonFinite = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_AlphaToMask"] = new(float.NaN, 0f, 0f, 0f)
        };
        Assert.Throws<InvalidDataException>(() => ReadSerializedState(state, nonFinite));

        // Literal (non-property) boolean states outside {0, 1} must still fail validation.
        var badLiteralState = CreateMinimalShaderState();
        badLiteralState.alphaToMask = MakeFloatVal(6.5f, "<noninit>");
        Assert.Throws<InvalidDataException>(() =>
            ReadSerializedState(badLiteralState, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)));

        // Non-integer enum states (like _Cull = 1.25) must still be rejected.
        var badCull = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_Cull"] = new(1.25f, 0f, 0f, 0f)
        };
        Assert.Throws<InvalidDataException>(() => ReadSerializedState(state, badCull));
    }

    [Fact]
    public void PrepareFromReader_CustomSkyShaderWithNonBinaryAlphaToMaskProperty_PreparesWithoutNotSupportedException()
    {
        var shaderState = CreateMinimalShaderState();
        shaderState.alphaToMask = MakeFloatVal(0f, "_AlphaToMask");
        shaderState.zWrite = MakeFloatVal(0f, "_ZWrite");
        shaderState.culling = MakeFloatVal(2f, "_Cull");

        var vsStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var psStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SerializedStatePassDef("SkyPass", "UniversalForward", shaderState, [([], vsStage)], [([], psStage)]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [passDef]);
        var reader = new SerializedStateShaderPreviewReader("Synthetic/SkyObject", [subShader]);

        var material = CreateSyntheticMaterial([]);
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [],
            m_Floats =
            [
                new KeyValuePair<string, float>("_AlphaToMask", 6.5f),
                new KeyValuePair<string, float>("_ZWrite", 0f),
                new KeyValuePair<string, float>("_Cull", 2f)
            ],
            m_Ints = [],
            m_Colors = []
        };

        var scene = ShaderPreviewService.PrepareFromReader(reader, material);
        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        Assert.True(draw.Pass.State.AlphaToMask);
        Assert.False(draw.Pass.State.ZWrite);
        Assert.Equal(ShaderPreviewCull.Back, draw.Pass.State.Cull);
    }

    // -------------------------------------------------------------------------
    // 3. Scene3DPreviewViewModel Inactive Toggle Reset & Volumetric/Height Fog Proxy Filtering
    // -------------------------------------------------------------------------

    [Fact]
    public void Scene3DPreviewViewModel_ClearSceneAndActiveReload_ResetAutoEnabledShowInactiveObjects()
    {
        var inactiveOnly = new Scene3DPreviewSnapshot
        {
            SceneTitle = "InactiveOnlyScene",
            Items =
            [
                new Scene3DRenderItem { Index = 0, Name = "InactiveProp", IsActive = false }
            ]
        };
        var activeScene = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ActiveScene",
            Items =
            [
                new Scene3DRenderItem { Index = 0, Name = "ActiveProp", IsActive = true },
                new Scene3DRenderItem { Index = 1, Name = "InactiveVolume", IsActive = false }
            ]
        };

        var vm = new Scene3DPreviewViewModel();
        Assert.False(vm.ShowInactiveObjects);

        // Auto-enabled when loading an all-inactive scene, then auto-cleared when loading an active scene.
        vm.LoadSnapshot(inactiveOnly);
        Assert.True(vm.ShowInactiveObjects);
        vm.LoadSnapshot(activeScene);
        Assert.False(vm.ShowInactiveObjects);

        // ClearScene always resets ShowInactiveObjects back to false.
        vm.LoadSnapshot(inactiveOnly);
        Assert.True(vm.ShowInactiveObjects);
        vm.ClearScene();
        Assert.False(vm.ShowInactiveObjects);

        // Manual user enable is preserved across active scene loads, and reset by ClearScene.
        vm.LoadSnapshot(activeScene);
        vm.ShowInactiveObjects = true;
        vm.LoadSnapshot(activeScene);
        Assert.True(vm.ShowInactiveObjects);
        vm.ClearScene();
        Assert.False(vm.ShowInactiveObjects);
    }

    [Fact]
    public void SceneRenderer_SkipsUnconfiguredVolumetricAndHeightFogProxies_WhileRenderingValidGeometry()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        byte[] vsCode = CompileHlsl("""
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VSIn { float3 pos : POSITION; };
            struct VSOut { float4 pos : SV_Position; };
            VSOut main(VSIn i) {
                VSOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(i.pos, 1.0));
                o.pos = mul(unity_MatrixVP, wp);
                return o;
            }
            """, "main", "vs_5_0");
        byte[] psGreen = CompileHlsl("""
            float4 main() : SV_Target { return float4(0.05, 0.85, 0.10, 1.0); }
            """, "main", "ps_5_0");
        byte[] psWhiteOverlay = CompileHlsl("""
            float4 main() : SV_Target { return float4(1.0, 1.0, 1.0, 1.0); }
            """, "main", "ps_5_0");

        var vsBuffers = new[]
        {
            new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 64,
            [
                new("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)
            ]),
            new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
            [
                new("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)
            ])
        };

        var opaqueState = new ShaderPreviewState
        {
            Blend = false,
            ZWrite = true,
            ZTest = ShaderPreviewDepth.LEqual,
            Cull = ShaderPreviewCull.Off
        };
        var transparentFrontCullState = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
            ZWrite = false,
            ZTest = ShaderPreviewDepth.Always,
            Cull = ShaderPreviewCull.Off
        };

        ShaderPreviewScene MakeSimpleScene(string shaderName, byte[] psBytes, ShaderPreviewState state, int queue)
        {
            var vsStage = new ShaderPreviewStage(vsCode, vsBuffers, []);
            var psStage = new ShaderPreviewStage(psBytes, [], []);
            var pass = new LegacyShaderPreviewPass(shaderName, "Forward", "UniversalForward", [], state, vsStage, psStage);
            var light = new ShaderPreviewLight(NumericsVector3.UnitZ, NumericsVector3.One);
            return new ShaderPreviewScene(
                shaderName,
                ShaderPreviewGeometry.Plane,
                IsAnimated: false,
                Operations: [new ShaderPreviewDraw(pass, light)],
                AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
                Lights: [light],
                Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
                UnusedMaterialKeywords: [],
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>(StringComparer.Ordinal))
            {
                SerializedShader = true,
                UniversalPipeline = true,
                PipelineKind = RenderPipelineKind.Urp,
                PipelineProvider = UrpRenderPipelineProvider.Instance,
                RenderQueue = queue
            };
        }

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMaterial(1, MakeSimpleScene("Universal Render Pipeline/Unlit", psGreen, opaqueState, queue: 2000));
        renderer.AddMaterial(2, MakeSimpleScene("VolumetricFog2/VolumetricFog2DURP", psWhiteOverlay, transparentFrontCullState, queue: 3100));
        renderer.AddMaterial(3, MakeSimpleScene("BOXOPHOBIC/Atmospherics/Height Fog Standalone", psWhiteOverlay, transparentFrontCullState, queue: 3000));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 3f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = 0.1f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = "URP" };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = true };

        var bgWorld = NumericsMatrix4x4.CreateScale(3f, 3f, 1f);
        var overlayWorld = NumericsMatrix4x4.CreateScale(3f, 3f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.5f);

        // Both unconfigured volumetric fog and unconfigured height fog (HeightFog == null) must be skipped,
        // leaving the green scene geometry cleanly visible instead of flooding white.
        var unconfiguredFrame = renderer.Render(
            [
                new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: bgWorld, ViewDepth: 3.0f),
                new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: overlayWorld, ViewDepth: 2.5f),
                new(2, MaterialKey: 3, MeshKey: 1, WorldUnity: overlayWorld, ViewDepth: 2.4f, HeightFog: null)
            ],
            view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        var unconfiguredPx = ReadPixel(unconfiguredFrame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(unconfiguredPx.G > 160 && unconfiguredPx.R < 100 && unconfiguredPx.B < 110,
            $"Expected unconfigured fog proxies to be skipped so green geometry shows, got {unconfiguredPx}.");

        // When a real Scene3DHeightFog controller IS bound, the Height Fog overlay renders normally.
        var configuredFog = new Scene3DHeightFog(
            Owner: new Scene3DAssetRef("synthetic_scene", 1L),
            RenderQueue: 3000,
            CameraRelativeBasis: null,
            Volumes:
            [
                new Scene3DHeightFogVolume(
                    new Scene3DVolumeCollider(NumericsVector3.Zero, NumericsQuaternion.Identity, new NumericsVector3(10f, 10f, 10f), 0f),
                    FadeDistance: 1f,
                    Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal))
            ]);
        var configuredFrame = renderer.Render(
            [
                new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: bgWorld, ViewDepth: 3.0f),
                new(2, MaterialKey: 3, MeshKey: 1, WorldUnity: overlayWorld, ViewDepth: 2.4f, HeightFog: configuredFog)
            ],
            view, projection, eye, size, size, 0f, CancellationToken.None, opts, lighting, camera.NearPlane, camera.FarPlane);

        var configuredPx = ReadPixel(configuredFrame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(configuredPx.R > 220 && configuredPx.G > 220 && configuredPx.B > 220,
            $"Expected configured Height Fog overlay to render when controller is present, got {configuredPx}.");
    }

    // -------------------------------------------------------------------------
    // 4. URP Shader Graph Uniform & Runtime RenderTexture Fallback Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void UrpRenderPipelineProvider_ResolvesSunColorAndRenderingLayer_WithoutOverridingMaterialValues()
    {
        var sunLight = new ShaderPreviewLight(
            Direction: NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.8f, -0.5f)),
            Color: new NumericsVector3(1.25f, 0.95f, 0.70f));
        var ctxWithSun = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, sunLight);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("unity_RenderingLayer", 1, 0, in ctxWithSun, out var layerVec));
        Assert.Equal(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat, layerVec.X);
        Assert.Equal(0f, layerVec.Y);
        Assert.Equal(0f, layerVec.Z);
        Assert.Equal(0f, layerVec.W);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_SunColor", 1, 0, in ctxWithSun, out var sunCol));
        Assert.InRange(sunCol.X, 1.24f, 1.26f);
        Assert.InRange(sunCol.Y, 0.94f, 0.96f);
        Assert.InRange(sunCol.Z, 0.69f, 0.71f);
        Assert.Equal(1f, sunCol.W);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_SunColor1", 1, 0, in ctxWithSun, out var sunCol1));
        Assert.Equal(sunCol, sunCol1);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_SunDir", 1, 0, in ctxWithSun, out var sunDir));
        Assert.InRange(NumericsVector3.Distance(new NumericsVector3(sunDir.X, sunDir.Y, sunDir.Z), sunLight.Direction), 0f, 1e-4f);

        // When no directional light radiance exists, _SunColor falls back to white instead of zero/black.
        var zeroLight = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.Zero);
        var ctxNoSun = CreateUniformContext(RenderPipelineKind.Urp, UrpRenderPipelineProvider.Instance, zeroLight);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_SunColor", 1, 0, in ctxNoSun, out var fallbackSun));
        Assert.Equal(NumericsVector4.One, fallbackSun);
    }

    [Fact]
    public void PrepareMaterial_WithRuntimeRenderTextureSlot_UsesDark2DFallbackOnBothCoreAndUniversalPaths()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "rt_fallback_test.assets", majorVersion: 6000, minorVersion: 4);

        var rtInfo = new ObjectInfo { m_PathID = 9400L, classID = (int)ClassIDType.RenderTexture };
        file.m_Objects.Add(rtInfo);
        file.ObjectInfoDic[9400L] = rtInfo;
        var rtObject = (AssetStudio.Object)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Object));
        rtObject.assetsFile = file;
        rtObject.m_PathID = 9400L;
        rtObject.type = ClassIDType.RenderTexture;
        file.AddObject(rtObject);

        Material CreateRtMaterial(long pathId, string matName)
        {
            var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            mat.assetsFile = file;
            mat.m_PathID = pathId;
            mat.type = ClassIDType.Material;
            mat.m_Name = matName;
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs =
                [
                    new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(
                        new PPtr<Texture>(0, 9400L, file),
                        new Vector2(1f, 1f),
                        new Vector2(0f, 0f)))
                ],
                m_Floats = [],
                m_Ints = [],
                m_Colors = []
            };
            mat.m_ValidKeywords = [];
            file.AddObject(mat);
            return mat;
        }

        var vsStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var psStage = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var texDefaults = new Dictionary<string, string>(StringComparer.Ordinal) { ["_MainTex"] = "white" };

        // 1) URP path (ShaderPreviewService.Universal.cs -> CreateUniversalTexture)
        var urpPass = new SimplePassDef("UniversalForward", "UniversalForward", new ShaderPreviewState(), vsStage, psStage);
        var urpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            string.Empty,
            [urpPass]);
        var urpReader = new SimpleShaderPreviewReader("Shader Graphs/ScreenDisplay", [urpSub], texDefaults);
        var urpScene = ShaderPreviewService.PrepareFromReader(urpReader, CreateRtMaterial(9401L, "UrpDisplayMat"));
        Assert.True(urpScene.Textures.TryGetValue("_MainTex", out var urpTex));
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, urpTex.Dimension);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, urpTex.Pixels);

        // 2) Core Built-in path (ShaderPreviewService.Preparation.cs)
        var builtinPass = new SimplePassDef("ForwardBase", "ForwardBase", new ShaderPreviewState(), vsStage, psStage);
        var builtinSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            string.Empty,
            [builtinPass]);
        var builtinReader = new SimpleShaderPreviewReader("Custom/ScreenDisplay", [builtinSub], texDefaults);
        var builtinScene = ShaderPreviewService.PrepareFromReader(builtinReader, CreateRtMaterial(9402L, "BuiltinDisplayMat"));
        Assert.True(builtinScene.Textures.TryGetValue("_MainTex", out var builtinTex));
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, builtinTex.Dimension);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, builtinTex.Pixels);
    }

    // -------------------------------------------------------------------------
    // 5. HDRP ambient lighting and punctual light range
    // -------------------------------------------------------------------------

    [Fact]
    public void HdrpDeferredRender_WithoutSky_UsesOnlySelectedLightingAndSceneProbes()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMaterial(1, BuildSyntheticHdrpGBufferMaterial(
            diffuse: new NumericsVector3(0.65f, 0.65f, 0.65f),
            perceptualRoughness: 0.55f,
            includeAmbientShInGbuffer3: true));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = null
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], false, env, camera.Position);
        var quadWorld = NumericsMatrix4x4.CreateScale(1.1f, 1.1f, 1f);
        Scene3DShaderDraw[] draws = [new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: quadWorld, ViewDepth: 4.0f)];

        // Hiding the backdrop should leave the selected studio lighting intact.
        var noSkyFrame = renderer.Render(
            draws, view, projection, eye, size, size, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false },
            lighting, camera.NearPlane, camera.FarPlane);
        var centerNoSky = ReadPixel(noSkyFrame.RgbaPixels, size, size / 2, size / 2);
        var cornerNoSky = ReadPixel(noSkyFrame.RgbaPixels, size, 2, 2);
        Assert.True(centerNoSky.R > 40 && centerNoSky.G > 40 && centerNoSky.B > 40,
            $"Expected studio lighting on the quad, got {centerNoSky}.");
        Assert.True(cornerNoSky.R < 5 && cornerNoSky.G < 5 && cornerNoSky.B < 5,
            $"Expected empty corner to stay dark with EnableSkybox=false, got {cornerNoSky}.");

        var withSkyFrame = renderer.Render(
            draws, view, projection, eye, size, size, 0f, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true, EnableFog = false },
            lighting, camera.NearPlane, camera.FarPlane);
        var cornerWithSky = ReadPixel(withSkyFrame.RgbaPixels, size, 2, 2);
        Assert.True(cornerWithSky.R > 40 && cornerWithSky.G > 40 && cornerWithSky.B > 40,
            $"Expected the selected studio backdrop, got {cornerWithSky}.");

        var skyNone = new Scene3DHdrpVolumeStack(null,
        [
            new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                VisualEnvironment: new(Scene3DHdrpSkyType.None),
                Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation)),
                Tonemapping: new(Scene3DHdrpTonemappingMode.None))
        ]);

        (byte R, byte G, byte B, byte A) RenderScene(Scene3DEnvironmentInfo environment, bool enableSkybox)
        {
            var scene = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, environment, camera.Position);
            var frame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = enableSkybox, EnableFog = false },
                scene, camera.NearPlane, camera.FarPlane);
            var corner = ReadPixel(frame.RgbaPixels, size, 2, 2);
            Assert.True(corner.R < 5 && corner.G < 5 && corner.B < 5, $"Unexpected background light: {corner}.");
            return ReadPixel(frame.RgbaPixels, size, size / 2, size / 2);
        }

        foreach (var volumes in new Scene3DHdrpVolumeStack?[] { null, skyNone })
        {
            var empty = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = env.HdrpSettings,
                HdrpVolumes = volumes
            };
            foreach (bool enableSkybox in new[] { true, false })
            {
                var dark = RenderScene(empty, enableSkybox);
                Assert.True(dark.R < 5 && dark.G < 5 && dark.B < 5, $"Unexpected light without a sky or probes: {dark}.");
            }

            var coefficients = new float[SphericalHarmonicsL2.CoefficientCount];
            coefficients[0] = 0.5f;
            var custom = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = env.HdrpSettings,
                HdrpVolumes = volumes,
                HasRenderSettings = true,
                AmbientMode = 4,
                AmbientProbeSh = coefficients
            };
            var red = RenderScene(custom, true);
            Assert.True(red.R > 40 && red.G < 5 && red.B < 5, $"Expected the red custom probe, got {red}.");
            Assert.Equal(red, RenderScene(custom, false));

            renderer.SetAdaptiveProbeVolume(AdaptiveProbeVolumeData.FromProbes(
                [new AdaptiveProbeVolumeSample(NumericsVector3.Zero, NumericsVector3.UnitZ, default, default, default)],
                gridX: 2, gridY: 2, gridZ: 2));
            var blue = RenderScene(custom, true);
            Assert.True(blue.R < 5 && blue.G < 5 && blue.B > 40, $"Expected the blue adaptive probe, got {blue}.");
            renderer.SetAdaptiveProbeVolume(null);
            Assert.Equal(red, RenderScene(custom, true));
        }
    }

    [Fact]
    public void HdrpProbeKernel_PreservesUniformRadianceAndWidensWithRoughness()
    {
        Span<NumericsVector4> samples = stackalloc NumericsVector4[89];
        float previous = float.PositiveInfinity;
        for (int mip = 0; mip <= 6; mip++)
        {
            D3D11ShaderPreviewRenderer.SceneRenderer.BuildHdrpProbeKernel(mip, samples);
            float total = 0f, cosine = 0f;
            foreach (var s in samples)
            {
                if (s.W == 0f)
                    continue;
                Assert.InRange(s.W, 0f, 1f);
                Assert.InRange(s.Z, 0f, 1f);
                Assert.InRange(new NumericsVector3(s.X, s.Y, s.Z).LengthSquared(), 0.99999f, 1.00001f);
                total += s.W;
                cosine += s.Z * s.W;
            }
            Assert.InRange(total, 0.99999f, 1.00001f);
            Assert.True(cosine < previous);
            previous = cosine;
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.01f)]
    [InlineData(0.05f)]
    [InlineData(0.1f)]
    [InlineData(1f)]
    public void HdrpLit_PreservesSmoothnessInSceneAndMaterialPreview(float roughness)
    {
        foreach (var slot in new MaterialPbrTextureSlot?[] { null, new() { PropertyName = "_MaskMap" } })
        {
            var surface = new MaterialPbrSurface
            {
                ShaderName = "HDRP/Lit", SubFamily = ShaderPreviewSubFamily.HdrpLit,
                Metallic = 1f, Roughness = roughness, MetallicRoughnessOrMaskSlot = slot
            };
            Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(surface, out float metallic, out float sceneRoughness);
            Assert.Equal(1f, metallic);
            Assert.Equal(roughness, sceneRoughness);
            var asset = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(surface, "Metal");
            Assert.Equal(roughness, asset.Roughness);
            var item = new Scene3DRenderItem { ShaderName = surface.ShaderName, Metallic = metallic, Roughness = sceneRoughness };
            Assert.Equal(1f - roughness, Avalonia.MainWindow.BuildFallbackPbrMaterialDataForTest(item).Smoothness);
        }
    }

    [Fact]
    public void HdrpLit_ScalesBothProbeIntensitiesWithoutChangingProjectionPadding()
    {
        var scaled = D3D11ShaderPreviewRenderer.SceneRenderer.ScaleFallbackSpecCubeHdr(
            new NumericsVector4(2f, 4f, -0.125f, 0.25f), 0.5f);
        Assert.Equal(new NumericsVector4(1f, 2f, -0.125f, 0.25f), scaled);
    }

    [Fact]
    public void HdrpLit_DirectionalReflectionWidthUsesAngularDiameter()
    {
        Assert.InRange(HdrpRenderPipelineProvider.DirectionalMinRoughness(0.5f), 0.0001249f, 0.0001251f);
        Assert.True(HdrpRenderPipelineProvider.DirectionalMinRoughness(5f) > 0.01f);
        Assert.Equal(0f, HdrpRenderPipelineProvider.DirectionalMinRoughness(0f));
    }

    [Fact]
    public void HdrpLit_SamplesProbeVolumeOnceAndLeavesMetalLightmapAndUnlitUnchanged()
    {
        if (!IsD3D11Available())
            return;

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        AddUnitQuadMesh(renderer, 1);
        var diffuse = new FallbackPbrMaterialData(NumericsVector4.One, default, new(1, 1, 0, 0),
            Smoothness: 0.75f, IsDoubleSided: true);
        renderer.SetFallbackMaterial(1, diffuse);
        renderer.SetFallbackMaterial(2, diffuse with { Metallic = 1f });
        renderer.SetFallbackMaterial(3, diffuse with { IsUnlit = true, BaseColorLinear = new(0.4f, 0.1f, 0.2f, 1f) });
        Half[] texel = [(Half)0f, (Half)0.5f, (Half)0f, (Half)1f];
        renderer.SetLightmaps([new Scene3DLightmapGpuEntry(0, new ShaderPreviewTexture(1, 1, 1,
            PreviewTextureFormat.Rgba16Float, 8, false, MemoryMarshal.AsBytes(texel.AsSpan()).ToArray(),
            1, 1, 1, 0, Srgb: false))]);

        var eye = new NumericsVector3(0, 0, 4);
        var (view, projection, cameraEye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY),
            NumericsMatrix4x4.CreateOrthographic(4f, 4f, 0.1f, 50f), eye);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(new Scene3DHdrpVolume(true, 0, 1, 0, 0,
                VisualEnvironment: new(Scene3DHdrpSkyType.None),
                Exposure: new(Scene3DHdrpExposureMode.Fixed, -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation)),
                Tonemapping: new(Scene3DHdrpTonemappingMode.None)), [])
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        static Scene3DShaderDraw Quad(int index, int material, float x, float y, int lightmap = -1) =>
            new(index, material, 1, NumericsMatrix4x4.CreateScale(0.9f) * NumericsMatrix4x4.CreateTranslation(x, y, 0),
                4, IsFallbackPbr: true, LightmapIndex: lightmap);
        Scene3DShaderDraw[] draws = [Quad(0, 1, 1, 1), Quad(1, 2, -1, 1), Quad(2, 1, 1, -1, 0), Quad(3, 3, -1, -1)];
        byte[] Render(AdaptiveProbeVolumeData? volume)
        {
            renderer.SetAdaptiveProbeVolume(volume);
            var frame = renderer.Render(draws, view, projection, cameraEye, 128, 128, 0, CancellationToken.None, options, lighting);
            Assert.Equal(4, frame.RenderedItemIndices.Count);
            Assert.Equal(0, renderer.LastFrameAdvancedPostFxPassCount);
            Assert.Equal(volume?.HasSpatialVariation == true, renderer.LastFrameApvActive);
            return frame.RgbaPixels;
        }

        var dark = Render(null);
        var red = NumericsVector3.UnitX;
        var blue = NumericsVector3.UnitZ;
        var volume = AdaptiveProbeVolumeData.FromBrickGrid(new(-2f), new(2f), 2, 1, 1, [red, blue]);
        var gradient = Render(volume);
        var reversed = Render(AdaptiveProbeVolumeData.FromBrickGrid(new(-2f), new(2f), 2, 1, 1, [blue, red]));
        var uniform = Render(AdaptiveProbeVolumeData.FromBrickGrid(new(-2f), new(2f), 1, 1, 1, [new(0.25f, 0, 0.75f)]));
        var probe = ReadPixel(gradient, 128, 32, 32);
        var expected = ReadPixel(uniform, 128, 32, 32);
        Assert.True(expected.B > expected.R && expected.R > 80, $"Expected blue diffuse light, got {expected}.");
        Assert.InRange(Math.Abs(probe.R - expected.R), 0, 2);
        Assert.InRange(Math.Abs(probe.B - expected.B), 0, 2);
        Assert.InRange(Math.Abs(ReadPixel(reversed, 128, 32, 32).R - probe.B), 0, 2);
        Assert.True(ReadPixel(dark, 128, 32, 96).G > 100);
        Assert.True(ReadPixel(dark, 128, 96, 96).R > 80);
        foreach (var (x, y) in new[] { (96, 32), (32, 96), (96, 96) })
        {
            Assert.Equal(ReadPixel(dark, 128, x, y), ReadPixel(gradient, 128, x, y));
            Assert.Equal(ReadPixel(dark, 128, x, y), ReadPixel(reversed, 128, x, y));
        }
        Assert.Equal(dark, Render(null));

        // A native GBuffer shader still needs the spatial pass. Its presence must not alter Lit.
        renderer.AddMaterial(4, BuildSyntheticHdrpGBufferMaterial(NumericsVector3.One, 0.5f, includeAmbientShInGbuffer3: true));
        var native = Quad(4, 4, 1, -1) with { IsFallbackPbr = false };
        renderer.SetAdaptiveProbeVolume(volume);
        var nativeFrame = renderer.Render([native], view, projection, cameraEye, 128, 128, 0, CancellationToken.None, options, lighting);
        Assert.Contains(4, nativeFrame.RenderedItemIndices);
        var nativePixel = ReadPixel(nativeFrame.RgbaPixels, 128, 32, 96);
        Assert.True(nativePixel.B > nativePixel.R + 20, $"Expected a spatially sampled native surface, got {nativePixel}.");
        var mixed = renderer.Render([draws[0], native, draws[1], draws[3]], view, projection, cameraEye, 128, 128, 0,
            CancellationToken.None, options, lighting);
        Assert.Equal(4, mixed.RenderedItemIndices.Count);
        Assert.Equal(1, renderer.LastFrameAdvancedPostFxPassCount);
        Assert.Equal(nativePixel, ReadPixel(mixed.RgbaPixels, 128, 32, 96));
        Assert.Equal(probe, ReadPixel(mixed.RgbaPixels, 128, 32, 32));
        Assert.Equal(ReadPixel(dark, 128, 96, 32), ReadPixel(mixed.RgbaPixels, 128, 96, 32));

        var metal = Quad(1, 2, 1, -1);
        foreach (float z in new[] { -0.5f, 0.5f })
        {
            var layer = metal with { WorldUnity = metal.WorldUnity * NumericsMatrix4x4.CreateTranslation(0, 0, z) };
            var overlap = renderer.Render([layer, native], view, projection, cameraEye, 128, 128, 0,
                CancellationToken.None, options, lighting);
            Assert.Equal(z > 0f ? ReadPixel(dark, 128, 96, 32) : nativePixel, ReadPixel(overlap.RgbaPixels, 128, 32, 96));
        }
        Assert.Equal(gradient, Render(volume));
        Assert.Equal(dark, Render(null));
    }

    [Fact]
    public void HdrpLit_UsesLightsBeyondFirstTileWordAndRespectsLayersAndRemoval()
    {
        if (!IsD3D11Available())
            return;

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        AddUnitQuadMesh(renderer, 1, faceCamera: true);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            NumericsVector4.One, NumericsVector4.Zero, new(1, 1, 0, 0), Metallic: 0f, Smoothness: 0.1f, IsDoubleSided: true));
        var eye = new NumericsVector3(0, 0, 4);
        var (view, projection, cameraEye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY),
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 50f), eye);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(true, false, 3),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(true, 0, 1, 0, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Scene3DHdrpExposureMode.Fixed, -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation)),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None))
            ])
        };
        var lighting = new Scene3DEffectiveLighting(NumericsVector3.UnitZ, default, default, default, default, true, "")
        {
            UseSceneLights = true, Environment = env
        };
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        byte[] Render(uint layer, params Scene3DLightInfo[] lights)
        {
            Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.Identity, 4, IsFallbackPbr: true, RenderingLayerMask: layer)];
            return renderer.Render(draws, view, projection, cameraEye, 65, 65, 0f, CancellationToken.None,
                options, lighting with { AdditionalLights = lights }).RgbaPixels;
        }

        var point = new Scene3DLightInfo("Point", LightType.Point, new(0, 0, 1), NumericsVector3.UnitX,
            1f, 3f, true, RenderingLayerMask: 2);
        var dark = Render(2);
        var lit = Render(2, point);
        Assert.True(ReadPixel(lit, 65, 32, 32).R > ReadPixel(dark, 65, 32, 32).R + 50);
        Assert.Equal(dark, Render(1, point));
        Assert.Equal(dark, Render(2, point with { IsEnabled = false }));
        var lights = Enumerable.Repeat(point with { RenderingLayerMask = 1 }, 32).Append(point).ToArray();
        Assert.Equal(lit, Render(2, lights));
        Assert.Equal(dark, Render(2));
    }

    [Fact]
    public void HdrpLit_UsesOriginalProbeRadianceAndClearsItWhenRemoved()
    {
        if (!IsD3D11Available())
            return;

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        AddUnitQuadMesh(renderer, 1);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            NumericsVector4.One, NumericsVector4.Zero, new(1, 1, 0, 0), Metallic: 1f, Smoothness: 0.1f, IsDoubleSided: true));
        var eye = new NumericsVector3(0, 0, 4);
        var (view, projection, cameraEye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY),
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 50f), eye);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(true, 0, 1, 0, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Scene3DHdrpExposureMode.Fixed, -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation)),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None))
            ])
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };
        (byte R, byte G, byte B, byte A) Render(int index, int secondary = -1, float weight = 1f)
        {
            Scene3DShaderDraw[] draws = [new(0, 1, 1, NumericsMatrix4x4.Identity, 4, IsFallbackPbr: true,
                ReflectionProbeIndex: index, SecondaryReflectionProbeIndex: secondary, ReflectionProbeBlendWeight: weight)];
            var frame = renderer.Render(draws, view, projection, cameraEye, 64, 64, 0f, CancellationToken.None, options, lighting);
            Assert.Contains(0, frame.RenderedItemIndices);
            return ReadPixel(frame.RgbaPixels, 64, 32, 32);
        }

        // Each face has a red 2x2 base level and a deliberately green 1x1 mip.
        var pixels = new byte[6 * 5 * 4];
        for (int i = 0; i < 30; i++)
        {
            pixels[4 * i + (i % 5 == 4 ? 1 : 0)] = 128;
            pixels[4 * i + 3] = 255;
        }
        var cube = new ShaderPreviewTexture(2, 2, 2, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 2, 1, 1, 0,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
        var probe = new Scene3DReflectionProbeGpuEntry(NumericsVector3.Zero, new(-5f), new(5f), 1, 0, false, 1,
            false, cube, TextureFormat.RGBA32) { IsHdrpProbe = true };
        renderer.SetReflectionProbes([probe]);
        var red = Render(0);
        Assert.True(red.R > 150 && red.G < 4 && red.B < 4, $"Expected the original probe color, got {red}.");
        var memory = renderer.CaptureMemoryMetrics();
        Assert.Equal(red, Render(-1));
        Assert.Equal(memory.TextureBytes, renderer.CaptureMemoryMetrics().TextureBytes);
        var blue = (byte[])pixels.Clone();
        for (int i = 0; i < blue.Length; i += 4)
            (blue[i], blue[i + 2]) = (blue[i + 2], blue[i]);
        var blueProbe = probe with { Cubemap = cube with { Pixels = blue } };
        renderer.SetReflectionProbes([probe, blueProbe]);
        Assert.Equal(red, Render(0, 1, 1f));
        var second = Render(0, 1, 0f);
        Assert.True(second.B > 150 && second.G < 4 && second.R < 4, $"Expected blue, got {second}.");
        var mixed = Render(0, 1, 0.5f);
        Assert.True(mixed.R > 90 && mixed.B > 90 && mixed.G < 4, $"Expected both probes, got {mixed}.");
        Assert.Equal(mixed, Render(-1));
        renderer.SetReflectionProbes([probe with { Intensity = 0f }, blueProbe]);
        var disabled = Render(0, 1, 1f);
        Assert.True(disabled.B < 4, $"Zero-weight probe contributed blue: {disabled}.");
        Assert.Equal(second, Render(0, 1, 0f));
        var fade = probe with { BoxMinUnity = new(-5f), BoxMaxUnity = new(1f, 5f, 5f), BlendDistance = 2f };
        renderer.SetReflectionProbes([fade]);
        Assert.InRange(Render(-1).R, (byte)70, (byte)(red.R - 5));
        renderer.SetReflectionProbes(null);
        var dark = Render(-1);
        Assert.True(dark.R < 4 && dark.G < 4 && dark.B < 4, $"Unexpected reflection after removing the probe: {dark}.");
    }

    [Fact]
    public void HdrpPunctualLight_WithNonPositiveFadeDistance_IsRetainedAndIlluminatesDeferredSurface()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int size = 64;
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        renderer.AddMaterial(1, BuildSyntheticHdrpGBufferMaterial(
            diffuse: new NumericsVector3(0.85f, 0.85f, 0.85f),
            perceptualRoughness: 0.7f,
            includeAmbientShInGbuffer3: false));
        AddUnitQuadMesh(renderer, meshKey: 1);

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 4f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            FovDegrees = 60f,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);

        float evUnit = -MathF.Log2(HdrpVolumeSettings.ImperfectLensAttenuation);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(
                    true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: evUnit),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.None))
            ])
        };

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = true };
        var quadWorld = NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f);
        Scene3DShaderDraw[] draws = [new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: quadWorld, ViewDepth: 4.0f)];

        // Baseline: zero lights + SkyType.None + EnableSkybox=false must render dark.
        var darkLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
        var darkFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, darkLighting, camera.NearPlane, camera.FarPlane);
        var darkCenter = ReadPixel(darkFrame.RgbaPixels, size, size / 2, size / 2);
        Assert.True(darkCenter.R < 5 && darkCenter.G < 5 && darkCenter.B < 5, $"Expected dark baseline, got {darkCenter}.");

        // Point light with FadeDistance == 0f (infinite fade / no distance fade in Unity HDRP) must NOT be culled.
        foreach (float fadeDistance in new[] { 0f, -1f })
        {
            var pointLight = new Scene3DLightInfo(
                Name: "InfiniteFadePoint",
                Kind: LightType.Point,
                DirectionOrPositionRH: new NumericsVector3(0f, 0f, 1.5f),
                ColorRgb: new NumericsVector3(1f, 0.85f, 0.6f),
                Intensity: 180f,
                Range: 10f,
                IsEnabled: true)
            {
                Hdrp = new Scene3DHdrpLight(
                    Radius: 0.05f,
                    FadeDistance: fadeDistance,
                    ApplyRangeAttenuation: true,
                    AffectDiffuse: true,
                    AffectSpecular: true,
                    SpotShape: 0)
            };

            var litLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([pointLight], env), true, env, camera.Position);
            var litFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, opts, litLighting, camera.NearPlane, camera.FarPlane);
            var litCenter = ReadPixel(litFrame.RgbaPixels, size, size / 2, size / 2);
            Assert.True(litCenter.R > 80 && litCenter.G > 60,
                $"Expected point light with FadeDistance={fadeDistance} to illuminate deferred quad, got {litCenter}.");
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsD3D11Available()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            using var dev = new D3D11PreviewDevice();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] rgba, int width, int x, int y)
    {
        int offset = (y * width + x) * 4;
        return (rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
    }

    private static void AddUnitQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, bool faceCamera = false)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = faceCamera ? [0u, 2u, 1u, 0u, 3u, 2u] : [0u, 1u, 2u, 0u, 2u, 3u];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static ShaderPreviewScene BuildSyntheticHdrpGBufferMaterial(
        NumericsVector3 diffuse,
        float perceptualRoughness,
        bool includeAmbientShInGbuffer3)
    {
        byte[] vsCode = CompileHlsl("""
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VSIn { float3 pos : POSITION; };
            struct VSOut { float4 pos : SV_Position; };
            VSOut main(VSIn i) {
                VSOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(i.pos, 1.0));
                o.pos = mul(unity_MatrixVP, wp);
                return o;
            }
            """, "main", "vs_5_0");

        string psSource = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            """
            cbuffer UnityPerDraw : register(b0) {{
                float4 unity_SHAr;
                float4 unity_SHAg;
                float4 unity_SHAb;
            }};
            struct PSOut {{
                float4 g0 : SV_Target0;
                float4 g1 : SV_Target1;
                float4 g2 : SV_Target2;
                float4 g3 : SV_Target3;
            }};
            PSOut main() {{
                PSOut o;
                float3 albedo = float3({0}, {1}, {2});
                o.g0 = float4(albedo, 1.0);
                o.g1 = float4(0.0, 0.0, 136.0 / 255.0, {3});
                o.g2 = float4(0.04, 0.04, 0.04, 0.0);
                float3 ambient = {4} ? max(float3(0.0, 0.0, 0.0), float3(unity_SHAr.w, unity_SHAg.w, unity_SHAb.w)) * albedo : float3(0.0, 0.0, 0.0);
                o.g3 = float4(ambient, 0.0);
                return o;
            }}
            """,
            diffuse.X, diffuse.Y, diffuse.Z, perceptualRoughness, includeAmbientShInGbuffer3 ? "true" : "false");

        byte[] psCode = CompileHlsl(psSource, "main", "ps_5_0");

        var vsStage = new ShaderPreviewStage(
            vsCode,
            [
                new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 64,
                [
                    new("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)
                ]),
                new ShaderPreviewBuffer("UnityPerFrame", Slot: 1, Size: 64,
                [
                    new("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)
                ])
            ],
            []);
        var psStage = new ShaderPreviewStage(
            psCode,
            [
                new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 48,
                [
                    new("unity_SHAr", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0),
                    new("unity_SHAg", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 16),
                    new("unity_SHAb", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 32)
                ])
            ],
            []);

        var state = new ShaderPreviewState
        {
            Blend = false,
            ZWrite = true,
            ZTest = ShaderPreviewDepth.LEqual,
            Cull = ShaderPreviewCull.Off
        };
        var pass = new LegacyShaderPreviewPass("HDRP/Lit", "GBuffer", "GBuffer", [], state, vsStage, psStage);
        var light = new ShaderPreviewLight(NumericsVector3.UnitZ, NumericsVector3.One);
        return new ShaderPreviewScene(
            "HDRP/Lit",
            ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light)],
            AmbientLinear: new NumericsVector3(0.05f, 0.05f, 0.05f),
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            PipelineKind = RenderPipelineKind.Hdrp,
            PipelineProvider = HdrpRenderPipelineProvider.Instance,
            RenderQueue = 2000
        };
    }

    private static Shader BuildSyntheticLargeSegmentShader(
        byte[] vsCode,
        byte[] psCode,
        int leadingZeroPaddingBytes)
    {
        static byte[] BuildPlayerProgramEntry(ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write((int)gpuType);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            var programCode = new byte[6 + dxbc.Length];
            programCode[0] = 1;
            dxbc.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        static byte[] BuildPlayerParameterEntry(string cbName, int cbSize, int slot)
        {
            static void WriteAlignedString(BinaryWriter writer, string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                writer.Write(bytes.Length);
                writer.Write(bytes);
                int pad = (4 - (bytes.Length % 4)) % 4;
                for (int p = 0; p < pad; p++) writer.Write((byte)0);
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write(1);
            WriteAlignedString(bw, cbName);
            bw.Write(cbSize);
            bw.Write(1);
            WriteAlignedString(bw, "_BaseColor");
            bw.Write(0);
            bw.Write(1);
            bw.Write(4);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(1);
            WriteAlignedString(bw, cbName);
            bw.Write(1);
            bw.Write(slot);
            bw.Write(0);
            return ms.ToArray();
        }

        byte[][] entryPayloads =
        [
            BuildPlayerProgramEntry(ShaderGpuProgramType.DX11VertexSM50, vsCode),
            BuildPlayerParameterEntry("UnityPerDraw", 64, 0),
            BuildPlayerProgramEntry(ShaderGpuProgramType.DX11PixelSM50, psCode),
            BuildPlayerParameterEntry("UnityPerMaterial", 64, 1)
        ];

        int tableHeaderBytes = 4 + entryPayloads.Length * 12;
        int alignedPadding = (leadingZeroPaddingBytes + 3) & ~3;
        int totalSegBytes = tableHeaderBytes + alignedPadding;
        for (int i = 0; i < entryPayloads.Length; i++)
        {
            totalSegBytes = (totalSegBytes + 3) & ~3;
            totalSegBytes += entryPayloads[i].Length;
        }

        byte[] rawSegment0 = new byte[totalSegBytes];
        int cursor = tableHeaderBytes + alignedPadding;
        var offsets = new int[entryPayloads.Length];
        for (int i = 0; i < entryPayloads.Length; i++)
        {
            cursor = (cursor + 3) & ~3;
            offsets[i] = cursor;
            Buffer.BlockCopy(entryPayloads[i], 0, rawSegment0, cursor, entryPayloads[i].Length);
            cursor += entryPayloads[i].Length;
        }

        using (var tableMs = new MemoryStream(rawSegment0, 0, tableHeaderBytes, writable: true))
        using (var bw = new BinaryWriter(tableMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(entryPayloads.Length);
            for (int i = 0; i < entryPayloads.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entryPayloads[i].Length);
                bw.Write(0);
            }
        }

        byte[] compBuf = new byte[LZ4Codec.MaximumOutputSize(rawSegment0.Length)];
        int compLen = LZ4Codec.Encode(rawSegment0, 0, rawSegment0.Length, compBuf, 0, compBuf.Length);
        byte[] compressedBlob = compBuf[..compLen];

        var vsSub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
        vsSub.m_BlobIndex = 0u;
        vsSub.m_KeywordIndices = [];
        vsSub.m_GpuProgramType = ShaderGpuProgramType.DX11VertexSM50;

        var psSub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
        psSub.m_BlobIndex = 2u;
        psSub.m_KeywordIndices = [];
        psSub.m_GpuProgramType = ShaderGpuProgramType.DX11PixelSM50;

        var commonParams = (SerializedProgramParameters)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgramParameters));
        commonParams.m_ConstantBuffers = [];
        commonParams.m_ConstantBufferBindings = [];
        commonParams.m_VectorParams = [];
        commonParams.m_MatrixParams = [];
        commonParams.m_TextureParams = [];
        commonParams.m_BufferParams = [];
        commonParams.m_UAVParams = [];
        commonParams.m_Samplers = [];
        commonParams.m_SpecializationConstantParams = [];

        SerializedProgram MakeProg(SerializedPlayerSubProgram[] subs, uint[] paramIndices)
        {
            var prog = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
            prog.m_SubPrograms = [];
            prog.m_PlayerSubPrograms = subs.Length == 0 ? [] : [subs];
            prog.m_ParameterBlobIndices = paramIndices.Length == 0 ? [] : [paramIndices];
            prog.m_CommonParameters = subs.Length == 0 ? null : commonParams;
            return prog;
        }

        var passState = CreateMinimalShaderState();
        passState.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        passState.m_Tags.tags = [new KeyValuePair<string, string>("LightMode", "ForwardBase")];

        var emptyProg = MakeProg([], []);
        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = passState;
        pass.m_Tags = passState.m_Tags;
        pass.m_NameIndices = [];
        pass.progVertex = MakeProg([vsSub], [1u]);
        pass.progFragment = MakeProg([psSub], [3u]);
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [];
        subShader.m_Passes = [pass];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = [];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Synthetic/LargeMonolithicBlobShader";
        form.m_FallbackName = string.Empty;
        form.m_PropInfo = propInfo;
        form.m_Dependencies = [];
        form.m_KeywordNames = [];
        form.m_SubShaders = [subShader];

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2022, 3, 20, 1];
        shader.m_Name = form.m_Name;
        shader.m_ParsedForm = form;
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        shader.offsets = [[0u]];
        shader.compressedLengths = [[(uint)compLen]];
        shader.decompressedLengths = [[(uint)rawSegment0.Length]];
        shader.compressedBlob = compressedBlob;
        return shader;
    }

    private static byte[] BuildSyntheticDxbc(uint tag, int payloadBytes)
    {
        int alignedPayload = (Math.Max(16, payloadBytes) + 3) & ~3;
        int headerAndTableSize = 36;
        int totalSize = headerAndTableSize + 8 + alignedPayload;
        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("DXBC"u8);
        bw.Write(tag);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(1u);
        bw.Write((uint)totalSize);
        bw.Write(1u);
        bw.Write((uint)headerAndTableSize);
        bw.Write("SHDR"u8);
        bw.Write((uint)alignedPayload);
        var body = new byte[alignedPayload];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)((tag + (uint)i) & 0xFF);
        }
        bw.Write(body);
        return ms.ToArray();
    }

    private static ShaderPreviewState ReadSerializedState(SerializedShaderState state, IReadOnlyDictionary<string, NumericsVector4> values)
    {
        var type = typeof(ShaderPreviewReader).Assembly.GetType("AssetStudio.SerializedShaderPreviewState", throwOnError: true)!;
        var method = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        try
        {
            return (ShaderPreviewState)method.Invoke(null, [state, values])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static SerializedShaderFloatValue MakeFloatVal(float val, string name)
    {
        var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
        fv.val = val;
        fv.name = name;
        return fv;
    }

    private static SerializedShaderState CreateMinimalShaderState()
    {
        static SerializedStencilOp MakeStencil()
        {
            var s = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            s.pass = MakeFloatVal(0f, "<noninit>");
            s.fail = MakeFloatVal(0f, "<noninit>");
            s.zFail = MakeFloatVal(0f, "<noninit>");
            s.comp = MakeFloatVal(8f, "<noninit>");
            return s;
        }

        var rtBlend = new SerializedShaderRTBlendState[8];
        for (int i = 0; i < 8; i++)
        {
            var rt = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
            rt.srcBlend = MakeFloatVal(1f, "<noninit>");
            rt.destBlend = MakeFloatVal(0f, "<noninit>");
            rt.srcBlendAlpha = MakeFloatVal(1f, "<noninit>");
            rt.destBlendAlpha = MakeFloatVal(0f, "<noninit>");
            rt.blendOp = MakeFloatVal(0f, "<noninit>");
            rt.blendOpAlpha = MakeFloatVal(0f, "<noninit>");
            rt.colMask = MakeFloatVal(15f, "<noninit>");
            rtBlend[i] = rt;
        }

        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = "Forward";
        state.rtBlend = rtBlend;
        state.rtSeparateBlend = false;
        state.alphaToMask = MakeFloatVal(0f, "<noninit>");
        state.zClip = MakeFloatVal(1f, "<noninit>");
        state.zTest = MakeFloatVal(4f, "<noninit>");
        state.zWrite = MakeFloatVal(1f, "<noninit>");
        state.culling = MakeFloatVal(2f, "<noninit>");
        state.offsetFactor = MakeFloatVal(0f, "<noninit>");
        state.offsetUnits = MakeFloatVal(0f, "<noninit>");
        state.stencilRef = MakeFloatVal(0f, "<noninit>");
        state.stencilReadMask = MakeFloatVal(255f, "<noninit>");
        state.stencilWriteMask = MakeFloatVal(255f, "<noninit>");
        state.stencilOp = MakeStencil();
        state.stencilOpFront = MakeStencil();
        state.stencilOpBack = MakeStencil();
        state.fogMode = FogMode.Unknown;
        return state;
    }

    private static Material CreateSyntheticMaterial(string[] validKeywords)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_Name = "SyntheticMaterial";
        material.m_ValidKeywords = validKeywords;
        material.stringTagMap = [];
        material.m_CustomRenderQueue = -1;
        material.m_SavedProperties = new UnityPropertySheet();
        return material;
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, int majorVersion, int minorVersion)
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.assetsManager = manager;
        file.fileName = fileName;
        file.originalPath = fileName;
        file.fullName = fileName;
        file.version = [majorVersion, minorVersion, 0, 1];
        file.m_Objects = [];
        file.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        file.Objects = [];
        file.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        file.m_Externals = [];
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(file, new object());
        return file;
    }

    private static PipelineUniformContext CreateUniformContext(
        RenderPipelineKind kind,
        IRenderPipelineProvider provider,
        ShaderPreviewLight light)
    {
        var stage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var pass = new LegacyShaderPreviewPass("Synthetic/Shader", "Forward", "UniversalForward", [], new ShaderPreviewState(), stage, stage);
        var draw = new ShaderPreviewDraw(pass, light);
        var scene = new ShaderPreviewScene(
            "Synthetic/Shader",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [draw],
            AmbientLinear: new NumericsVector3(0.05f, 0.05f, 0.06f),
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            UniversalPipeline = kind == RenderPipelineKind.Urp,
            PipelineKind = kind,
            PipelineProvider = provider
        };
        return new PipelineUniformContext(
            scene,
            draw,
            NumericsMatrix4x4.Identity,
            NumericsMatrix4x4.Identity,
            new NumericsVector3(0f, 0f, 4f),
            size: 256,
            time: 0f,
            deltaTime: 0f,
            lighting: null,
            motion: null,
            billboardTransform: null);
    }

    private sealed record CountingFatalPassDef(
        string PassName,
        string Mode,
        string[][] VertexVariants,
        string[][] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, string.Empty, [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class CountingFatalShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders) : ShaderPreviewReader
    {
        public int PreparePassCalls { get; private set; }
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not CountingFatalPassDef def)
            {
                return [];
            }
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants,
                ShaderPreviewProgramKind.Pixel => def.PixelVariants,
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            PreparePassCalls++;
            throw CreateFatalProgramBlobException("Synthetic fatal segment corruption.");
        }
    }

    private sealed record SerializedStatePassDef(
        string PassName,
        string Mode,
        SerializedShaderState RawState,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, string.Empty, [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SerializedStateShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SerializedStatePassDef def)
            {
                return [];
            }
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            var def = (SerializedStatePassDef)pass;
            var state = ReadSerializedState(def.RawState, values);
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, [], state, def.VertexVariants[0].Stage, def.PixelVariants[0].Stage);
        }
    }

    private sealed record SimplePassDef(
        string PassName,
        string Mode,
        ShaderPreviewState State,
        ShaderPreviewStage Vertex,
        ShaderPreviewStage Fragment)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, string.Empty, [0], [0])
    {
        public override bool HasDirect3D11 => true;
    }

    private sealed class SimpleShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, string> textureDefaults) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = textureDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            kind is ShaderPreviewProgramKind.Vertex or ShaderPreviewProgramKind.Pixel ? [Array.Empty<string>()] : [];

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            var def = (SimplePassDef)pass;
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, [], def.State, def.Vertex, def.Fragment);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "fidelity_test.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({target}/{entryPoint}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errBlob != 0) Marshal.Release(errBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtbl, 4 * nint.Size));
        nint data = getPtr(blob);
        int len = checked((int)getSize(blob));
        var result = new byte[len];
        Marshal.Copy(data, result, 0, len);
        return result;
    }
}
