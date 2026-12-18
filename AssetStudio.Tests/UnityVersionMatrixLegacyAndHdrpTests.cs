#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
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
using AssetStudio.Models;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UnityVersionMatrixLegacyAndHdrpTests
{
    private static readonly ShaderPreviewStage MinimalDxbcStage = new([0x44, 0x58, 0x42, 0x43], [], []);

    // =========================================================================
    // 1. Real Committed Unity Fixture Matrix: 5.6, 2017.4, 2018.4, 2019.4, 2020.3, 6000.3, 6000.5
    // =========================================================================

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData("5.6/fixture/StandaloneWindows64/lzma/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, false)]
    [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", null, "2017.4.40f1", SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", null, "2018.4.36f1", SerializedFileFormatVersion.RefactorTypeData, true)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, true)]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", null, "2020.3.48f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
    [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, "6000.3.18f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true)]
    [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, false)]
    [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true)]
    public void RealUnityFixtures_LegacyThrough6000_5_LoadDecodeAndPrepareShadersMaterialsMeshesTexturesAnimations(
        string fixturePath,
        string? extractedTypeTreesPath,
        string expectedUnityVersion,
        SerializedFileFormatVersion expectedFormat,
        bool expectTypeTrees)
    {
        var inputs = extractedTypeTreesPath == null
            ? new[] { UnityFixtureCorpus.File(fixturePath) }
            : new[] { UnityFixtureCorpus.File(fixturePath), UnityFixtureCorpus.File(extractedTypeTreesPath) };

        using var manager = new AssetsManager();
        manager.LoadFiles(inputs);

        var sf = Assert.Single(manager.assetsFileList);
        Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
        Assert.Equal(expectedFormat, sf.header.m_Version);
        if (expectTypeTrees)
        {
            Assert.True(sf.m_Types.Any(t => t.m_Type != null), $"{fixturePath}: expected TypeTrees");
        }

        // Meshes: valid vertices, indices, and submeshes (process deferred vertex/index buffers)
        var meshes = sf.Objects.OfType<Mesh>().ToArray();
        Assert.NotEmpty(meshes);
        foreach (var mesh in meshes)
        {
            mesh.EnsureProcessed();
            Assert.True(mesh.m_VertexCount > 0, $"{fixturePath}: Mesh '{mesh.m_Name}' has 0 vertices");
            Assert.NotEmpty(mesh.m_SubMeshes);
            Assert.NotEmpty(mesh.m_Indices);
            Assert.NotNull(mesh.m_Vertices);
            Assert.Equal(mesh.m_VertexCount * 3, mesh.m_Vertices.Length);
        }

        // Textures: decode all non-empty textures cleanly to PNG (dynamic font atlases may be 0x0)
        var textures = sf.Objects.OfType<Texture2D>().ToArray();
        Assert.NotEmpty(textures);
        int decodedTextures = 0;
        foreach (var tex in textures)
        {
            if (tex.m_Width <= 0 || tex.m_Height <= 0)
                continue;
            using var png = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(png);
            Assert.True(png!.Length > 32);
            decodedTextures++;
        }
        Assert.True(decodedTextures > 0, $"{fixturePath}: expected at least one decodable Texture2D");

        // Animations: parse clips without truncation
        var clips = sf.Objects.OfType<AnimationClip>().ToArray();
        Assert.NotEmpty(clips);
        Assert.All(clips, clip => Assert.True(clip.m_SampleRate > 0f));

        // Shaders & Materials: detect Built-in pipeline and prepare executable DXBC preview draws
        var shaders = sf.Objects.OfType<Shader>().ToArray();
        Assert.NotEmpty(shaders);
        foreach (var shader in shaders)
        {
            Assert.True(ShaderPreviewReader.SupportsVersion(shader.version));
            var reader = ShaderPreviewReader.Read(shader);
            Assert.NotEmpty(reader.SubShaders);
            var detected = RenderPipelineDetector.Detect(reader);
            Assert.Equal(RenderPipelineKind.BuiltIn, detected);

            var scene = ShaderPreviewService.Prepare(
                shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
            Assert.NotEmpty(draws);
            Assert.All(draws, draw =>
            {
                Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Vertex.Bytecode));
                Assert.Equal(ShaderIrFormat.Dxbc, MultiIrShaderExtractor.DetectDxContainerFormat(draw.Pass.Fragment.Bytecode));
            });
        }

        var materials = sf.Objects.OfType<Material>().ToArray();
        Assert.NotEmpty(materials);
        foreach (var mat in materials)
        {
            if (mat.m_Shader.TryGet(out var matShader) && matShader != null)
            {
                var matScene = ShaderPreviewService.Prepare(
                    matShader, mat, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, CancellationToken.None);
                Assert.NotEmpty(matScene.Operations.OfType<ShaderPreviewDraw>());
            }
        }
    }

    [Theory]
    [InlineData("5.6/player-mono/sharedassets0.assets", "5.6.7f1")]
    [InlineData("2019.4/player-mono/sharedassets0.assets", "2019.4.41f2")]
    [InlineData("6000.5/player-mono/sharedassets0.assets", "6000.5.10f1")]
    public void RealPlayerMonoScenes_5_6_2019_4_6000_5_LoadCamerasLightsShadersAndMaterials(
        string assetRelativePath,
        string expectedVersion)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(assetRelativePath));

        var sf = Assert.Single(manager.assetsFileList);
        Assert.StartsWith(expectedVersion, sf.unityVersion, StringComparison.Ordinal);

        var shaders = sf.Objects.OfType<Shader>().ToArray();
        Assert.NotEmpty(shaders);
        foreach (var shader in shaders)
        {
            var scene = ShaderPreviewService.Prepare(
                shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            Assert.NotEmpty(scene.Operations.OfType<ShaderPreviewDraw>());
        }

        var lights = new List<Scene3DLightInfo>();
        var cameraData = SceneCameraReader.Read([sf], resolveDiskPath: null, manager.TypeTreeStore, lights, CancellationToken.None);
        Assert.Null(cameraData.ShaderError);
        Assert.NotEmpty(sf.Objects.OfType<Mesh>());
        Assert.NotEmpty(sf.Objects.OfType<Texture2D>());
    }

    [Theory]
    [InlineData("5.6/StandaloneWindows64/sprites", "5.6.7f1")]
    [InlineData("2019.4/StandaloneWindows64/sprites", "2019.4.41f2")]
    [InlineData("2019.4/StandaloneWindows64/hdr-terrain", "2019.4.41f2")]
    [InlineData("6000.5/StandaloneWindows64/sprites", "6000.5.10f1")]
    public void RealAuxiliaryFixtures_LegacyAnd6000_5_LoadCleanlyWithoutTruncation(
        string fixturePath,
        string expectedVersion)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(fixturePath));

        var sf = Assert.Single(manager.assetsFileList);
        Assert.StartsWith(expectedVersion, sf.unityVersion, StringComparison.Ordinal);
        Assert.NotEmpty(sf.Objects);
        Assert.All(sf.Objects.OfType<Terrain>(), t => Assert.False(t.IsTruncated));
        Assert.All(sf.Objects.OfType<Sprite>(), s => Assert.True(s.m_Rect.width > 0f && s.m_Rect.height > 0f));
    }

    // =========================================================================
    // 2. BuiltInRenderPipelineProvider Legacy (5.6-2019.4) Pass, Uniform, Texture & Lightmap Parity
    // =========================================================================

    [Fact]
    public void BuiltInProvider_IsColorPass_SupportsLegacyPrepassFinalAndVertexLmWhenNoForwardBaseExists()
    {
        var prepassBase = new SyntheticPassDef("PrepassBase", "PREPASSBASE", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var prepassFinal = new SyntheticPassDef("PrepassFinal", "PREPASSFINAL", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var vertexLmRgbm = new SyntheticPassDef("VertexLMRGBM", "VERTEXLMRGBM", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var vertexLm = new SyntheticPassDef("VertexLM", "VERTEXLM", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var shadowCaster = new SyntheticPassDef("ShadowCaster", "SHADOWCASTER", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);
        var forwardBase = new SyntheticPassDef("ForwardBase", "FORWARDBASE", [([], MinimalDxbcStage)], [([], MinimalDxbcStage)]);

        var legacySub = new ShaderPreviewSubShader(new Dictionary<string, string>(), "", [prepassBase, prepassFinal, shadowCaster]);
        var legacyReader = new SyntheticShaderPreviewReader("Legacy/PrepassOnly", [legacySub]);
        Assert.False(BuiltInRenderPipelineProvider.Instance.IsColorPass(legacyReader, prepassBase, legacySub.Passes, BuiltInLightingPass.None, 1));
        Assert.True(BuiltInRenderPipelineProvider.Instance.IsColorPass(legacyReader, prepassFinal, legacySub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(BuiltInRenderPipelineProvider.Instance.IsColorPass(legacyReader, shadowCaster, legacySub.Passes, BuiltInLightingPass.None, 1));

        var lmSub = new ShaderPreviewSubShader(new Dictionary<string, string>(), "", [vertexLmRgbm, vertexLm]);
        var lmReader = new SyntheticShaderPreviewReader("Legacy/VertexLitLm", [lmSub]);
        Assert.True(BuiltInRenderPipelineProvider.Instance.IsColorPass(lmReader, vertexLmRgbm, lmSub.Passes, BuiltInLightingPass.None, 1));
        Assert.True(BuiltInRenderPipelineProvider.Instance.IsColorPass(lmReader, vertexLm, lmSub.Passes, BuiltInLightingPass.None, 1));

        // When ForwardBase exists, PrepassFinal and VertexLMRGBM are NOT selected as extra color passes.
        var standardSub = new ShaderPreviewSubShader(new Dictionary<string, string>(), "", [forwardBase, prepassBase, prepassFinal, vertexLmRgbm]);
        var standardReader = new SyntheticShaderPreviewReader("Standard", [standardSub]);
        Assert.True(BuiltInRenderPipelineProvider.Instance.IsColorPass(standardReader, forwardBase, standardSub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(BuiltInRenderPipelineProvider.Instance.IsColorPass(standardReader, prepassFinal, standardSub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(BuiltInRenderPipelineProvider.Instance.IsColorPass(standardReader, vertexLmRgbm, standardSub.Passes, BuiltInLightingPass.None, 1));
    }

    [Fact]
    public void BuiltInProvider_ResolvesLegacyUnity5_6Through2019_4MatricesVectorsTexturesAndLightmapInstructions()
    {
        var ctx = CreateDummyUniformContext(hdrpSettings: null);
        var provider = BuiltInRenderPipelineProvider.Instance;

        foreach (string matName in new[]
        {
            "glstate_matrix_transpose_modelview0",
            "unity_CameraProjection",
            "unity_CameraInvProjection",
            "unity_WorldToCamera",
            "_WorldToCamera",
            "unity_CameraToWorld",
            "_CameraToWorld",
            "unity_World2Shadow0",
            "unity_World2Shadow1",
            "unity_World2Shadow2",
            "unity_World2Shadow3",
            "_World2Shadow",
            "unity_ShadowToWorld"
        })
        {
            Assert.True(provider.TryResolveMatrix(matName, 1, 0, ctx, out _), $"Expected Built-in matrix '{matName}' to resolve.");
        }

        foreach (string stereoMat in new[]
        {
            "unity_StereoMatrixP",
            "unity_StereoMatrixV",
            "unity_StereoMatrixInvV",
            "unity_StereoMatrixVP",
            "unity_StereoCameraProjection",
            "unity_StereoCameraInvProjection",
            "unity_StereoWorldToCamera",
            "unity_StereoCameraToWorld"
        })
        {
            Assert.True(provider.TryResolveMatrix(stereoMat, 2, 0, ctx, out _), $"Expected Built-in stereo matrix '{stereoMat}[0]' to resolve.");
            Assert.True(provider.TryResolveMatrix(stereoMat, 2, 1, ctx, out _), $"Expected Built-in stereo matrix '{stereoMat}[1]' to resolve.");
        }

        Assert.True(provider.TryResolveVector("unity_ShadowSplitSpheres", 4, 2, ctx, out var splitSphere));
        Assert.Equal(NumericsVector4.Zero, splitSphere);
        Assert.True(provider.TryResolveVector("unity_SpotDirection", 8, 3, ctx, out var spotDir));
        Assert.Equal(new NumericsVector4(0f, 0f, 1f, 0f), spotDir);
        Assert.True(provider.TryResolveVector("unity_ShadowColor", 1, 0, ctx, out var shadowCol));
        Assert.Equal(0.42f, shadowCol.X, precision: 3);
        Assert.True(provider.TryResolveVector("_LightPositionRange", 1, 0, ctx, out var lightPosRange));
        Assert.True(lightPosRange.W > 0f);

        foreach (string vecName in new[]
        {
            "unity_ShadowSplitSqRadii",
            "unity_HalfStereoSeparation",
            "_LightProjectionParams",
            "unity_LightColor0",
            "unity_LightColor1",
            "unity_LightColor2",
            "unity_LightColor3",
            "unity_StereoScaleOffset"
        })
        {
            Assert.True(provider.TryResolveVector(vecName, 1, 0, ctx, out _), $"Expected Built-in vector '{vecName}' to resolve.");
        }

        Assert.True(provider.TryResolveVector("unity_StereoWorldSpaceCameraPos", 2, 0, ctx, out _));
        Assert.True(provider.TryResolveVector("unity_StereoScaleOffset", 2, 1, ctx, out _));
        Assert.True(provider.TryResolveVector("unity_StereoEyeIndices", 2, 1, ctx, out var eye1));
        Assert.Equal(1f, eye1.X);

        foreach (string texName in new[] { "_LightBuffer", "_CameraDepthNormalsTexture", "_CameraNormalsTexture", "_CameraOpaqueTexture", "_GrabTexture" })
        {
            var tex = provider.TryProvideDefaultTexture(texName, ShaderPreviewTextureDimension.Texture2D, new NumericsVector3(0.2f), reversedZ: true);
            Assert.NotNull(tex);
        }

        var rgbmLinear = BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, linearColorSpace: true);
        var rgbmGamma = BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, linearColorSpace: false);
        var dldrLinear = BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: false, linearColorSpace: true);
        var dldrGamma = BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: false, linearColorSpace: false);
        Assert.Equal(34.493242f, rgbmLinear.X, precision: 4);
        Assert.Equal(2.2f, rgbmLinear.Y, precision: 4);
        Assert.Equal(5.0f, rgbmGamma.X, precision: 4);
        Assert.Equal(1.0f, rgbmGamma.Y, precision: 4);
        Assert.Equal(4.5947938f, dldrLinear.X, precision: 4);
        Assert.Equal(2.0f, dldrGamma.X, precision: 4);
    }

    // =========================================================================
    // 3. HDRP 10 (2020.3) & HDRP 17.3 / 17.5 (6000.3 / 6000.5) Detection, Strides, Uniforms & Keywords
    // =========================================================================

    [Theory]
    [InlineData(new[] { 2020, 3, 48, 1 }, 10)]
    [InlineData(new[] { 2021, 3, 45, 2 }, 12)]
    [InlineData(new[] { 2022, 3, 62, 3 }, 14)]
    [InlineData(new[] { 6000, 0, 85, 2 }, 17)]
    [InlineData(new[] { 6000, 3, 18, 1 }, 17)]
    [InlineData(new[] { 6000, 5, 10, 1 }, 17)]
    public void HdrpProvider_DetectGenerationFromUnityVersion_MapsAllGenerations(int[] version, int expectedGeneration)
    {
        Assert.Equal(expectedGeneration, HdrpRenderPipelineProvider.DetectGenerationFromUnityVersion(version));
    }

    [Fact]
    public void HdrpProvider_DetectGenerationFromStructuredStrides_DistinguishesHdrp10_12_14_17()
    {
        Assert.Equal(10, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(244, 240, 96, 208));
        Assert.Equal(10, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(0, 240, 0, 0));
        Assert.Equal(12, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(236, 288, 96, 208));
        Assert.Equal(14, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(236, 288, 104, 208));
        Assert.Equal(17, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(176, 288, 104, 240));
        Assert.Equal(17, HdrpRenderPipelineProvider.DetectGenerationFromStructuredStrides(0, 0, 0, 240));
    }

    [Fact]
    public void HdrpProvider_WriteDirectionalLightData_PacksExact244ByteHdrp10Layout()
    {
        Assert.Equal(244, HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10);
        Assert.Equal(240, HdrpRenderPipelineProvider.EnvLightDataStrideHdrp10);

        var bytes = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10];
        bytes.AsSpan().Fill(0xCC);
        var shadowTint = new NumericsVector3(0.1f, 0.2f, 0.3f);
        var color = new NumericsVector3(4f, 3.5f, 3f);

        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            bytes,
            forwardLH: new NumericsVector3(0f, -1f, 0f),
            linearColorIntensity: color,
            lightLayers: 0x3Du,
            affectDiffuse: true,
            affectSpecular: false,
            shadowIndex: 2,
            shadowTintLinear: shadowTint,
            shadowDimmer: 0.8f,
            penumbraTint: 0.5f,
            shadowMaskChannel: 1,
            lightDimmer: 0.9f);

        // HDRP 10 offsets: 12=lightLayers, 16=lightDimmer, 68=shadowIndex, 88=color, 104=shadowTint, 116=shadowDimmer,
        // 136=shadowMaskSelector, 152..159=cascadesBorderFadeScaleBias (0), 160=diffuseDimmer, 164=specularDimmer,
        // 168=penumbraTint, 176=distanceFromCamera (-1).
        Assert.Equal(0x3Du, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(0.9f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(16)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(68)));
        Assert.Equal(color, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(88)));
        Assert.Equal(shadowTint, MemoryMarshal.Read<NumericsVector3>(bytes.AsSpan(104)));
        Assert.Equal(0.8f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(116)));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), MemoryMarshal.Read<NumericsVector4>(bytes.AsSpan(136)));
        Assert.Equal(NumericsVector2.Zero, MemoryMarshal.Read<NumericsVector2>(bytes.AsSpan(152)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(160)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(164)));
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(168)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(176)));
    }

    [Fact]
    public void HdrpProvider_PostProcessOperations_AdaptsDxbcStructuredStridesForHdrp10DirAndEnvLights()
    {
        byte[] hdrp10Dxbc = BuildMinimalDxbcWithStructuredBuffers((0, 244), (1, 240));
        Assert.True(HdrpRenderPipelineProvider.TryReadDxbcStructuredStride(hdrp10Dxbc, 0, out int dirStride));
        Assert.True(HdrpRenderPipelineProvider.TryReadDxbcStructuredStride(hdrp10Dxbc, 1, out int envStride));
        Assert.Equal(244, dirStride);
        Assert.Equal(240, envStride);

        var stage = new ShaderPreviewStage(hdrp10Dxbc, [], [])
        {
            StructuredBuffers =
            [
                new ShaderPreviewStructuredBufferBinding("_DirectionalLightDatas", 0),
                new ShaderPreviewStructuredBufferBinding("_EnvLightDatas", 1)
            ]
        };
        var pass = new LegacyShaderPreviewPass("HDRP/Lit", "Forward", "Forward", [], new ShaderPreviewState(), stage, stage);
        var light = new ShaderPreviewLight(new NumericsVector3(0f, 1f, 0f), new NumericsVector3(2f, 1.5f, 1f));
        var initialBuffers = HdrpRenderPipelineProvider.Instance.CreateStructuredBuffers([light], 64);
        var draw = new ShaderPreviewDraw(pass, light) { StructuredBuffers = initialBuffers };

        var passDef = new SyntheticPassDef("Forward", "Forward", [([], stage)], [([], stage)]);
        var sub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [passDef]);
        var reader = new SyntheticShaderPreviewReader("HDRP/Lit", [sub]);

        var processed = HdrpRenderPipelineProvider.Instance.PostProcessOperations(
            reader, sub, [draw], [light], new Dictionary<string, NumericsVector4>(), new Dictionary<string, ShaderPreviewTexture>(), 64);

        var adaptedDraw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(processed));
        Assert.Equal(244, adaptedDraw.StructuredBuffers!["_DirectionalLightDatas"].Stride);
        Assert.Equal(244, adaptedDraw.StructuredBuffers["_DirectionalLightDatas"].Data.Length);
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(adaptedDraw.StructuredBuffers["_DirectionalLightDatas"].Data.AsSpan(160)));
        Assert.Equal(240, adaptedDraw.StructuredBuffers["_EnvLightDatas"].Stride);
        Assert.Equal(240, adaptedDraw.StructuredBuffers["_EnvLightDatas"].Data.Length);
    }

    [Fact]
    public void HdrpProvider_ResolvesHdrp10And17_3And17_5ShaderVariablesGlobalAndKeywords()
    {
        var ctx10 = CreateDummyUniformContext(new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4, HdrpGeneration: 10));
        var ctx17 = CreateDummyUniformContext(new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4, HdrpGeneration: 17));
        var provider = HdrpRenderPipelineProvider.Instance;

        // Dynamic _HdrpGeneration uniform reflects scene generation
        Assert.True(provider.TryResolveVector("_HdrpGeneration", 1, 0, ctx10, out var gen10));
        Assert.Equal(10f, gen10.X);
        Assert.True(provider.TryResolveVector("_HdrpGeneration", 1, 0, ctx17, out var gen17));
        Assert.Equal(17f, gen17.X);

        // HDRP 17.3 (6000.3) & 17.5 (6000.5) ShaderVariablesGlobal additions
        Assert.True(provider.TryResolveVector("_BorderAttenuationColor", 16, 0, ctx17, out var border0));
        Assert.True(provider.TryResolveVector("_BorderAttenuationColor", 16, 15, ctx17, out var border15));
        Assert.Equal(NumericsVector4.Zero, border0);
        Assert.Equal(NumericsVector4.Zero, border15);
        Assert.True(provider.TryResolveVector("_ContactShadowDirectionalOnly", 1, 0, ctx17, out _));
        Assert.True(provider.TryResolveVector("_ContactShadowHalfResolution", 1, 0, ctx17, out _));
        Assert.True(provider.TryResolveVector("_GlobalPadding0", 1, 0, ctx17, out _));
        Assert.True(provider.TryResolveVector("_GlobalPadding1", 1, 0, ctx17, out _));

        // HDRP 10 (2020.3) ShaderVariablesGlobal probe volume & padding uniforms
        Assert.True(provider.TryResolveVector("_ProbeVolumeAmbientProbeFallbackPackedCoeffs", 7, 6, ctx10, out _));
        Assert.True(provider.TryResolveVector("_ProbeVolumeAtlasResolutionAndSliceCount", 1, 0, ctx10, out var pvRes));
        Assert.Equal(NumericsVector4.One, pvRes);
        Assert.True(provider.TryResolveVector("_ProbeVolumeLeakMitigationMode", 1, 0, ctx10, out _));
        Assert.True(provider.TryResolveVector("_Pad0", 1, 0, ctx10, out _));
        Assert.True(provider.TryResolveVector("_Pad9", 1, 0, ctx10, out _));

        // HDRP 10 Forward keyword selection: falls back to SHADOW_HIGH when SHADOW_MEDIUM is declared only on VS or stripped on PS,
        // and does not fail if DecalSurfaceGradient is true on settings when shader does not declare DECAL_SURFACE_GRADIENT.
        var hdrp10Forward = new SyntheticPassDef(
            "Forward",
            "Forward",
            [
                (["DECALS_4RT", "LIGHT_LAYERS", "SHADOW_MEDIUM", "USE_CLUSTERED_LIGHTLIST"], MinimalDxbcStage),
                (["DECALS_4RT", "LIGHT_LAYERS", "SHADOW_HIGH", "USE_CLUSTERED_LIGHTLIST"], MinimalDxbcStage)
            ],
            [
                (["DECALS_4RT", "LIGHT_LAYERS", "SHADOW_HIGH", "USE_CLUSTERED_LIGHTLIST"], MinimalDxbcStage)
            ]);
        var sub10 = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [hdrp10Forward]);
        var reader10 = new SyntheticShaderPreviewReader("HDRP/Lit", [sub10]);
        var frame10 = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: true, DecalBufferCount: 4, DecalSurfaceGradient: true, HdrpGeneration: 10);
        var prepared10 = HdrpRenderPipelineProvider.PreparePass(
            reader10, sub10, hdrp10Forward, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, NumericsVector4>(), compatible: null, frame10);
        Assert.Contains("DECALS_4RT", prepared10.Keywords);
        Assert.Contains("LIGHT_LAYERS", prepared10.Keywords);
        Assert.Contains("SHADOW_HIGH", prepared10.Keywords);
        Assert.DoesNotContain("DECAL_SURFACE_GRADIENT", prepared10.Keywords);

        // HDRP 17.5 (6000.5) Forward CONTACT_SHADOWS_OFF fallback & ShadowCaster stripping of CONTACT_SHADOWS_OFF / LIGHTMAP_BICUBIC_SAMPLING
        var hdrp175Forward = new SyntheticPassDef(
            "ForwardOnly",
            "ForwardOnly",
            [(["DECALS_OFF", "USE_FPTL_LIGHTLIST"], MinimalDxbcStage)],
            [(["DECALS_OFF", "USE_FPTL_LIGHTLIST", "CONTACT_SHADOWS_OFF"], MinimalDxbcStage)]);
        var sub175 = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [hdrp175Forward]);
        var reader175 = new SyntheticShaderPreviewReader("HDRP/Lit", [sub175]);
        var prepared175 = HdrpRenderPipelineProvider.PreparePass(
            reader175, sub175, hdrp175Forward, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, NumericsVector4>(), compatible: null);
        Assert.Contains("CONTACT_SHADOWS_OFF", prepared175.Keywords);

        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster", [(["_ALPHATEST_ON"], MinimalDxbcStage)], [(["_ALPHATEST_ON"], MinimalDxbcStage)]);
        var shadowSub = new ShaderPreviewSubShader(new Dictionary<string, string> { ["RenderPipeline"] = "HDRenderPipeline" }, "", [shadowPass]);
        var shadowReader = new SyntheticShaderPreviewReader("HDRP/Lit", [shadowSub]);
        var preparedShadow = HdrpRenderPipelineProvider.PrepareShadowCasterPass(
            shadowReader, shadowSub, shadowPass,
            new HashSet<string>(["_ALPHATEST_ON", "CONTACT_SHADOWS_OFF", "LIGHTMAP_BICUBIC_SAMPLING", "MINIMAL_GBUFFER"], StringComparer.Ordinal),
            new Dictionary<string, NumericsVector4>(), compatible: null);
        Assert.Contains("_ALPHATEST_ON", preparedShadow.Keywords);
        Assert.DoesNotContain("CONTACT_SHADOWS_OFF", preparedShadow.Keywords);
        Assert.DoesNotContain("LIGHTMAP_BICUBIC_SAMPLING", preparedShadow.Keywords);
    }

    // =========================================================================
    // 4. SceneCameraReader.Hdrp: HDRP 10 (2020.3) Stripped Binary & TypeTree Decoders
    // =========================================================================

    [Fact]
    public void SceneCameraReader_Hdrp10_2020_3_StrippedBinary_DecodesPipelineCameraLightDecalAndVolumesWithoutGlobalSettings()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0", [2020, 3, 48, 1]);
        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing, Encoding.UTF8, leaveOpen: true);

        // MonoScripts (no HDRenderPipelineGlobalSettings in HDRP 10!)
        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 12, "VisualEnvironment", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 13, "HDRISky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 14, "PhysicallyBasedSky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "HDShadowSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "AmbientOcclusion", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 17, "Fog", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 18, "Exposure", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 19, "DiffusionProfileSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 20, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 21, "DecalProjector", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 22, "HDAdditionalLightData", "UnityEngine.Rendering.HighDefinition");

        // Real Unity 2020.3 GraphicsSettings (C6012F70E1F99F05270B166223CC9230): points directly to HDRenderPipelineAsset #100 (no global settings in HDRP 10!)
        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "C6012F70E1F99F05270B166223CC9230", w =>
        {
            w.Write(new byte[8 * 16 + 4]); // 8 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            WritePPtr(w, 0, 0); // default sprite mat
            WritePPtr(w, 0, 100); // m_CustomRenderPipeline
        });

        // Camera GameObject #300 + Transform #301 + Camera #302 + HDAdditionalCameraData #303
        AddGameObjectAndTransform(file, 300, 301, "MainCam10", true, 0, [301, 302, 303]);
        AddCameraObject(file, 302, 300);
        AddMonoBehaviour(file, bw, 303, 300, 1, 20, "HDAdditionalCameraData", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", w =>
        {
            w.Write((int)Scene3DHdrpClearColorMode.Color); // clearColorMode
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f); // backgroundColorHDR
            WriteAlignedBool(w, true); // clearDepth
            w.Write(0x05u); // volumeLayerMask
            WritePPtr(w, 0, 0); // volumeAnchorOverride
            w.Write(new byte[96]); // HDRP 10 antialiasing..invertFaceCulling (96B)
            w.Write(0x0Fu); // probeLayerMask
        });

        // DecalProjector GameObject #310 + Transform #311 + DecalProjector #312 + Material #313
        AddGameObjectAndTransform(file, 310, 311, "Decal10", true, 2, [311, 312]);
        AddMaterialObject(file, 313, "DecalMat10");
        AddMonoBehaviour(file, bw, 312, 310, 1, 21, "DecalProjector", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", w =>
        {
            WritePPtr(w, 0, 313); // m_Material
            w.Write(250f); // m_DrawDistance
            w.Write(0.8f); // m_FadeScale
            w.Write(15f);  // m_StartAngleFade
            w.Write(75f);  // m_EndAngleFade
            w.Write(2f); w.Write(3f); // m_UVScale
            w.Write(0.1f); w.Write(0.2f); // m_UVBias
            WriteAlignedBool(w, true); // m_AffectsTransparency
            w.Write(0x03); // m_DecalLayerMask
            // NO m_ScaleMode in HDRP 10!
            w.Write(0f); w.Write(0f); w.Write(0.5f); // m_Offset
            w.Write(2f); w.Write(2f); w.Write(1f); // m_Size
            w.Write(0.75f); // m_FadeFactor
        });

        // Directional Light GameObject #320 + Transform #321 + Light #322 + HDAdditionalLightData #323
        AddGameObjectAndTransform(file, 320, 321, "Sun10", true, 0, [321, 322, 323]);
        AddLightObject(file, 322, 320, LightType.Spot, spotAngle: 60f, innerSpotAngle: 20f);
        AddMonoBehaviour(file, bw, 323, 320, 1, 22, "HDAdditionalLightData", "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", w =>
        {
            w.Write(new byte[12]); // m_Intensity, m_EnableSpotReflector, m_LuxAtDistance
            w.Write(50f); // m_InnerSpotPercent -> 60 * 0.5 = 30 deg
            w.Write(90f); // m_SpotIESCutoffPercent
            w.Write(2.0f); // m_LightDimmer
            w.Write(new byte[8]); // m_VolumetricDimmer, m_LightUnit
            w.Write(500f); // m_FadeDistance
            w.Write(0f); // m_VolumetricFadeDistance
            WriteAlignedBool(w, true);  // m_AffectDiffuse
            WriteAlignedBool(w, false); // m_AffectSpecular
            w.Write(0); // m_NonLightmappedOnly
            w.Write(1.5f); w.Write(2.5f); w.Write(1.25f); w.Write(0.15f); // width, height, aspect, radius
            w.Write(1f); // m_SoftnessScale
            WriteAlignedBool(w, false);
            w.Write(30f); // m_CustomSpotLightShadowCone
            w.Write(0.99f); // m_MaxSmoothness
            WriteAlignedBool(w, true); // m_ApplyRangeAttenuation
            WriteAlignedBool(w, false); // m_DisplayAreaLightEmissiveMesh
            WritePPtr(w, 0, 0); // m_AreaLightCookie
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 0); // m_IESPoint, m_IESSpot
            w.Write(new byte[16]); // m_IncludeForRayTracing through m_InteractsWithSky
            w.Write(0.75f); // m_AngularDiameter
            w.Write(new byte[108]);
            w.Write(0x05); // m_LightlayersMask
            WriteAlignedBool(w, false); // m_LinkShadowLayers
            w.Write(0.2f); // m_ShadowNearPlane
            w.Write(new byte[24]); // blocker..maxDepthBias
            w.Write(1024); WriteAlignedBool(w, true); w.Write(2); // m_ShadowResolution
            w.Write(0.9f); // m_ShadowDimmer
            w.Write(1f); // m_VolumetricShadowDimmer
            w.Write(200f); // m_ShadowFadeDistance
            w.Write(new byte[16]); // contactShadow
            w.Write(0.5f); w.Write(0f); w.Write(0f); w.Write(1f); // m_ShadowTint
            WriteAlignedBool(w, true); // m_PenumbraTint
            w.Write(0.6f); w.Write(0.4f); // normalBias, slopeBias
            w.Write(new byte[20]); // cached shadow params
            w.Write(60f); w.Write(0.25f); // barnDoorAngle, barnDoorLength
            w.Write(0); // m_preserveCachedShadow (4B only in HDRP 10!)
            w.Write(0); // ratioCount
            w.Write(0); // borderCount
            w.Write(new byte[36 + 24]); // m_ShadowAlgorithm..m_ObsoleteContactShadows (incl. m_LightLayers)
            w.Write(0); // pointLightHDType
            w.Write(0); // spotLightShape (Cone)
            w.Write(0); // areaLightShape
        });

        // HDRP 10 HDRenderPipelineAsset #100 (NO HDRenderPipelineGlobalSettings!)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP10Asset", "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD", w =>
        {
            WritePPtr(w, 0, 0); // m_RenderPipelineResources
            WritePPtr(w, 0, 0); // m_RenderPipelineRayTracingResources
            WritePPtr(w, 0, 200); // m_DefaultVolumeProfile
            w.Write(1); // m_LensAttenuation = Perfect
            WriteAlignedBool(w, true); // m_UseRenderGraph
            WritePPtr(w, 0, 0); // m_DefaultLookDevProfile
            // m_RenderingPathDefaultCameraFrameSettings (60B): bitDatas(16) + 11*4B
            w.Write((1UL << 30) | (1UL << 12)); // LightLayers | Decals
            w.Write(1UL << (96 - 64));          // DecalLayers
            w.Write(new byte[44]);
            w.Write(new byte[60]); // BakedOrCustomReflectionFrameSettings
            w.Write(new byte[60]); // RealtimeReflectionFrameSettings
            // m_RenderPipelineSettings (HDRP 10)
            w.Write(new byte[6 * 4]); // supportShadowMask..supportSubsurfaceScattering
            WriteEmptyScalableSetting(w); // sssSampleBudget
            WriteAlignedBool(w, true); // supportVolumetrics
            WriteAlignedBool(w, true); // supportLightLayers
            w.Write(new byte[7 * 4]); // supportDistortion..supportedLitShaderMode
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            w.Write(new byte[8 * 4]); // msaaSampleCount..supportRayTracing
            w.Write(new byte[20 * 4]); // probeVolumeSettings + lightLoopSettings
            w.Write(new byte[11 * 4]); // hdShadowInitParams prefix
            WriteIntScalableSetting(w, 512, 1024, 2048, 4096); // dir res
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);  // punctual res
            WriteEmptyScalableSetting(w); // area res
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(750); w.Write(2048); w.Write(2048); // decalSettings drawDistance/atlasW/atlasH
            WriteAlignedBool(w, true); // perChannelMask -> 4RT
        });

        // Default VolumeProfile #200 with VisualEnvironment, PhysicallyBasedSky, HDShadowSettings, AmbientOcclusion, Fog, Exposure
        AddMonoBehaviour(file, bw, 200, 0, 1, 11, "DefaultProfile10", "EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE", w =>
        {
            w.Write(6);
            WritePPtr(w, 0, 201);
            WritePPtr(w, 0, 202);
            WritePPtr(w, 0, 203);
            WritePPtr(w, 0, 204);
            WritePPtr(w, 0, 205);
            WritePPtr(w, 0, 206);
        });
        // VisualEnvironment #201 (HDRP 10: active, skyType, skyAmbientMode — NO cloudType!)
        AddMonoBehaviour(file, bw, 201, 0, 1, 12, "VisualEnv10", "F1111111111111111111111111111111", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyType.PhysicallyBased);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyAmbientMode.Static);
            WriteIntParam(w, false, 0); // fogType
        });
        // PhysicallyBasedSky #202 (HDRP 10: has numberOfBounces 8B before groundTint!)
        AddMonoBehaviour(file, bw, 202, 0, 1, 14, "PbsSky10", "F2222222222222222222222222222222", w =>
        {
            WriteAlignedBool(w, true);
            WriteBinarySkyBase(w, rotation: 30f, exposure: 1.5f);
            WriteIntParam(w, true, (int)Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced); // type
            w.Write(new byte[8 + 8 + 8 + 16]); // sphericalMode, seaLevel, planetaryRadius, planetCenterPosition
            WriteFloatParam(w, true, 0.25f); // airDensityR
            WriteFloatParam(w, true, 0.5f);  // airDensityG
            WriteFloatParam(w, true, 0.75f); // airDensityB
            WriteColorParam(w, true, 0.8f, 0.85f, 1f, 1f); // airTint
            w.Write(new byte[8]); // airMaximumAltitude
            WriteFloatParam(w, true, 0.3f); // aerosolDensity
            WriteColorParam(w, true, 1f, 0.9f, 0.8f, 1f); // aerosolTint
            w.Write(new byte[8]); // aerosolMaximumAltitude
            WriteFloatParam(w, true, 0.7f); // aerosolAnisotropy
            WriteIntParam(w, false, 4); // numberOfBounces (HDRP 10!)
            WriteColorParam(w, true, 0.2f, 0.15f, 0.1f, 1f); // groundTint
            w.Write(new byte[16 + 16]); // groundColorTexture, groundEmissionTexture
            WriteFloatParam(w, true, 1.25f); // groundEmissionMultiplier
            w.Write(new byte[16 + 16]); // planetRotation, spaceEmissionTexture
            WriteFloatParam(w, true, 2.5f); // spaceEmissionMultiplier
            w.Write(new byte[16]); // spaceRotation
            WriteFloatParam(w, true, 0.9f); // colorSaturation
            w.Write(new byte[8 + 8]); // alphaSaturation, alphaMultiplier
            WriteColorParam(w, true, 0.9f, 0.7f, 0.5f, 1f); // horizonTint
            WriteColorParam(w, true, 0.2f, 0.4f, 0.9f, 1f); // zenithTint
            WriteFloatParam(w, true, 0.15f); // horizonZenithShift
        });
        // HDShadowSettings #203 (HDRP 10: 84B, NO interCascadeBorders!)
        AddMonoBehaviour(file, bw, 203, 0, 1, 15, "Shadows10", "F3333333333333333333333333333333", w =>
        {
            WriteAlignedBool(w, true); // active
            WriteFloatParam(w, true, 180f); // maxShadowDistance
            WriteFloatParam(w, true, 0.75f); // directionalTransmissionMultiplier
            WriteIntParam(w, true, 3); // cascadeShadowSplitCount
            WriteFloatParam(w, true, 0.08f);
            WriteFloatParam(w, true, 0.22f);
            WriteFloatParam(w, true, 0.5f);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, true, 0.2f);
        });
        // AmbientOcclusion #204 (HDRP 10: 108B, NO specularOcclusion / motion rejection!)
        AddMonoBehaviour(file, bw, 204, 0, 1, 16, "Ao10", "F4444444444444444444444444444444", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, false, false); // rayTracing
            WriteFloatParam(w, true, 0.65f); // intensity
            WriteFloatParam(w, true, 0.2f); // directLightingStrength
            WriteFloatParam(w, true, 1.75f); // radius
            w.Write(new byte[5 * 8]); // spatialBilateral..layerMask
            WriteIntParam(w, true, 8); // m_StepCount
            WriteBoolParam(w, false, false); // m_FullResolution
            WriteIntParam(w, true, 48); // m_MaximumRadiusInPixels
        });
        // Fog #205
        AddMonoBehaviour(file, bw, 205, 0, 1, 17, "Fog10", "F5555555555555555555555555555555", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, true, true); // enabled
            WriteIntParam(w, true, 0); // ConstantColor
            WriteColorParam(w, true, 0.3f, 0.4f, 0.5f, 1f); // color
            WriteColorParam(w, false, 1f, 1f, 1f, 1f); // tint
            WriteFloatParam(w, true, 600f); // maxFogDistance
            WriteFloatParam(w, false, 0.5f);
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, false, 1000f);
            WriteFloatParam(w, true, 5f); // baseHeight
            WriteFloatParam(w, true, 45f); // maximumHeight
            WriteFloatParam(w, true, 90f); // meanFreePath
            WriteBoolParam(w, false, false);
        });
        // Exposure #206
        AddMonoBehaviour(file, bw, 206, 0, 1, 18, "Exposure10", "F6666666666666666666666666666666", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.Fixed);
            WriteIntParam(w, false, 0);
            WriteIntParam(w, false, 0);
            WriteFloatParam(w, true, 2.5f); // fixedExposure
            WriteFloatParam(w, true, 0.5f); // compensation
            WriteFloatParam(w, false, -1f);
            WriteFloatParam(w, false, 14f);
        });
        // Standalone DiffusionProfileSettings #210 (HDRP 10 64B)
        AddMonoBehaviour(file, bw, 210, 0, 1, 19, "SkinProfile10", "F7777777777777777777777777777777", w =>
        {
            w.Write(0.6f); w.Write(0.2f); w.Write(0.1f); w.Write(1f); // scatteringDistance
            w.Write(1f); w.Write(0.7f); w.Write(0.5f); w.Write(1f); // transmissionTint
            w.Write(0u); // texturingMode
            w.Write(1u); // transmissionMode
            w.Write(0f); w.Write(1.2f); // thicknessRemap
            w.Write(1.5f); // worldScale
            w.Write(1.35f); // ior
            w.Write(0x10203040u); // hash
        });

        FinalizeSyntheticPlayerFile(manager, file, backing);

        var sceneLights = new List<Scene3DLightInfo>
        {
            new("Sun10", LightType.Spot, new NumericsVector3(0f, -1f, 0f), NumericsVector3.One, 10f, 25f, true)
            {
                SpotAngle = 60f,
                InnerSpotAngle = 20f,
                ShadowType = 2,
                SourceFileName = file.fileName,
                LightPathId = 322
            }
        };

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, sceneLights, CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpSettings);
        Assert.Equal(10, data.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(data.HdrpSettings.Value.LightLayers);
        Assert.True(data.HdrpSettings.Value.Decals);
        Assert.True(data.HdrpSettings.Value.DecalLayers);
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(750f, data.HdrpSettings.Value.DecalDrawDistance);
        Assert.Equal(2048, data.HdrpSettings.Value.ResolveDirectionalShadowResolution(2));

        // Camera (96B HDRP 10 skip -> probeLayerMask = 0x0F)
        var cam = Assert.Single(data.Cameras);
        Assert.NotNull(cam.Hdrp);
        Assert.Equal(Scene3DHdrpClearColorMode.Color, cam.Hdrp!.Value.ClearColorMode);
        Assert.Equal(0x05u, cam.Hdrp.Value.VolumeLayerMask);
        Assert.Equal(0x0Fu, cam.Hdrp.Value.ProbeLayerMask);

        // DecalProjector (80B HDRP 10 layout -> ScaleMode defaults to 0)
        var decal = Assert.Single(data.HdrpDecalProjectors!);
        Assert.Equal(250f, decal.DrawDistance, precision: 3);
        Assert.Equal(0.75f, decal.FadeFactor, precision: 3);
        Assert.Equal(0x03u, decal.DecalLayerMask);
        Assert.Equal(0, decal.ScaleMode);

        // HDAdditionalLightData (HDRP 10)
        var lightOut = Assert.Single(sceneLights);
        Assert.NotNull(lightOut.Hdrp);
        Assert.Equal(20f, lightOut.Intensity, precision: 3);
        Assert.Equal(30f, lightOut.InnerSpotAngle, precision: 3);
        Assert.Equal(0x05u, lightOut.RenderingLayerMask);
        Assert.Equal(1024, lightOut.Hdrp!.Value.ShadowResolution);
        Assert.Equal(0.75f, lightOut.Hdrp.Value.AngularDiameter);
        Assert.True(lightOut.Hdrp.Value.AffectDiffuse);
        Assert.False(lightOut.Hdrp.Value.AffectSpecular);

        // Volumes & DiffusionProfile
        Assert.NotNull(data.HdrpVolumes);
        Assert.Equal(1, data.HdrpVolumes!.LensAttenuationMode);
        var dp = Assert.Single(data.HdrpVolumes.DiffusionProfiles!);
        Assert.Equal(0x10203040u, dp.Hash);
        Assert.Equal(1.35f, dp.Ior, precision: 4);

        var eval = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, NumericsVector3.Zero);
        Assert.Equal(Scene3DHdrpSkyType.PhysicallyBased, eval.SkyType);
        Assert.Equal(Scene3DHdrpSkyAmbientMode.Static, eval.SkyAmbientMode);
        Assert.Equal(0.2f, eval.PhysicallyBasedSky.GroundTint.X, precision: 4);
        Assert.Equal(2.5f, eval.PhysicallyBasedSky.SpaceEmissionMultiplier, precision: 4);
        Assert.Equal(180f, eval.Shadows.MaxShadowDistance, precision: 3);
        Assert.Equal(3, eval.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.65f, eval.AmbientOcclusion.Intensity, precision: 4);
        Assert.Equal(8, eval.AmbientOcclusion.StepCount);
        Assert.Equal(48, eval.AmbientOcclusion.MaximumRadiusInPixels);
        Assert.True(eval.Fog.Enabled);
        Assert.Equal(90f, eval.Fog.MeanFreePath, precision: 3);
        Assert.Equal(2.0f, eval.Exposure.EffectiveEv100, precision: 4); // fixedExposure (2.5) - compensation (0.5)
    }

    // =========================================================================
    // 5. SceneCameraReader.Hdrp: HDRP 17.3 (6000.3) & 17.5 (6000.5) Stripped Binary & Migrated Light Fields
    // =========================================================================

    [Theory]
    [InlineData(6000, 3, 18, false)]
    [InlineData(6000, 5, 10, true)]
    public void SceneCameraReader_Hdrp17_3And17_5_StrippedBinary_DecodesExtendedAssetDiffusionProfileContactShadowsAndMigratedLights(
        int major,
        int minor,
        int patch,
        bool is17Point5)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0", [major, minor, patch, 1]);
        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing, Encoding.UTF8, leaveOpen: true);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "ContactShadows", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 14, "DiffusionProfileSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "HDAdditionalLightData", "UnityEngine.Rendering.HighDefinition");

        // Real Unity 6 GraphicsSettings (B256A381CA4E71209D4957BC77A56694): m_CustomRenderPipeline=#100, m_CurrentRenderPipelineGlobalSettings=#101
        AddBinaryObject(file, bw, 1, ClassIDType.GraphicsSettings, "B256A381CA4E71209D4957BC77A56694", w =>
        {
            w.Write(new byte[7 * 16 + 4]); // 7 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            w.Write(0); // preloading time limit
            WritePPtr(w, 0, 0); // default sprite mat
            WritePPtr(w, 0, 100); // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sorting + tier settings
            w.Write(0); // platforms count
            w.Write(new byte[8]); // 8B aligned flags
            WritePPtr(w, 0, 101); // m_CurrentRenderPipelineGlobalSettings
            w.Write(1); // m_DefaultRenderingLayerMask
            w.Write((short)0);
        });

        // HDRP 17.3 / 17.5 HDRenderPipelineAsset #100 (new hash, stripped)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP17NextAsset", is17Point5 ? "55555555555555555555555555555555" : "33333333333333333333333333333333", w =>
        {
            w.Write(9); // m_Version
            w.Write(new byte[3 * 172]); // 3x ObsoleteFrameSettings
            w.Write(new byte[2 * 12]);  // 2x obsolete profiles
            w.Write(new byte[3 * 64]);  // 3x FrameSettings
            w.Write(0); w.Write(0); w.Write(0); w.Write(0); // 4x custom post lists
            w.Write(0); w.Write(0); // obsolete log level + lens attenuation
            w.Write(0); // obsolete diffusion profile list
            // 6000.3: m_ShouldUseConservativeEnclosingSphere (4B); 6000.5: + m_NumIterationsEnclosingSphere (4B)
            WriteAlignedBool(w, true);
            if (is17Point5) w.Write(64);

            // RenderPipelineSettings 17.3 / 17.5
            w.Write(new byte[7 * 4]); // 6 flags + subsurfaceScatteringAttenuation
            WriteEmptyScalableSetting(w); // sssSampleBudget
            WriteEmptyScalableSetting(w); // sssDownsampleSteps
            w.Write(new byte[2 * 4]); // volumetrics, clouds
            WriteAlignedBool(w, true); // supportLightLayers
            WriteAlignedBool(w, true); // renderingLayerMaskBuffer
            w.Write(new byte[(is17Point5 ? 23 : 22) * 4]); // water..litShaderMode (6000.3: +3; 6000.5: +4)
            WriteEmptyScalableSetting(w); // planar
            WriteEmptyScalableSetting(w); // cube
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            WriteAlignedBool(w, true); // supportSurfaceGradient
            WriteAlignedBool(w, true); // decalNormalBufferHP
            w.Write(new byte[21 * 4]); // highQualityLineRendering..supportedRayTracingMode
            w.Write(new byte[26 * 4]); // lightLoopSettings
            w.Write(new byte[14 * 4]); // hdShadowInitParams
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);
            WriteEmptyScalableSetting(w); // area
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(1200); w.Write(2048); w.Write(2048);
            WriteEmptyScalableSetting(w); // transparentTextureResolution
            WriteAlignedBool(w, true); // perChannelMask -> 4RT
        });

        // HDRenderPipelineGlobalSettings #101 (ManagedReferencesRegistry v2)
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRP17NextGlobals", "51E738DF7DAED2400FC32DD96CFD2D8E", w =>
        {
            WriteManagedRefHeader(w, "LensSettings");
            w.Write(0); w.Write(1);
            WriteManagedRefHeader(w, "RenderingPathFrameSettings");
            w.Write(0);
            w.Write((1UL << 30) | (1UL << 12));
            w.Write(1UL << (96 - 64));
            WriteManagedRefHeader(w, "HDRPDefaultVolumeProfileSettings");
            w.Write(0); WritePPtr(w, 0, 200);
            WriteManagedRefHeader(w, "HDRenderPipelineRuntimeAssets");
            w.Write(0); WritePPtr(w, 0, 210);
        });

        // VolumeProfile #200 -> ContactShadows #201
        AddMonoBehaviour(file, bw, 200, 0, 1, 12, "Profile17Next", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(1);
            WritePPtr(w, 0, 201);
        });
        AddMonoBehaviour(file, bw, 201, 0, 1, 13, "ContactShadows17Next", is17Point5 ? "66666666666666666666666666666666" : "4EE522268A4A674C67AE84FED33C642A", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, true, true); // enable
            if (is17Point5)
            {
                WriteBoolParam(w, true, true);  // directionalOnly (6000.5)
                WriteBoolParam(w, true, false); // halfResolution (6000.5)
            }
            WriteFloatParam(w, true, 0.22f); // length
            WriteFloatParam(w, true, 0.9f);  // opacity
            WriteFloatParam(w, true, 0.5f);  // distanceScaleFactor
            WriteFloatParam(w, true, 60f);   // maxDistance
            WriteFloatParam(w, true, 0.2f);  // minDistance
            WriteFloatParam(w, true, 5f);    // fadeDistance
            WriteFloatParam(w, true, 0.4f);  // fadeInDistance
            WriteFloatParam(w, true, 0.25f); // rayBias
            WriteFloatParam(w, true, 0.18f); // thicknessScale
            WriteIntParam(w, true, 16);      // m_SampleCount
        });

        // DiffusionProfileSettings #210 (100B in 6000.3/6000.5 with 16B borderAttenuationColor!)
        AddMonoBehaviour(file, bw, 210, 0, 1, 14, "SkinProfile173", "77777777777777777777777777777777", w =>
        {
            w.Write(3); // m_Version
            w.Write(0.8f); w.Write(0.3f); w.Write(0.2f); w.Write(1f); // scatteringDistance
            w.Write(1.5f); // scatteringDistanceMultiplier
            w.Write(1f); w.Write(0.9f); w.Write(0.7f); w.Write(1f); // transmissionTint
            w.Write(1u); // texturingMode
            w.Write(1f); w.Write(1f); w.Write(0.5f); w.Write(1f); // smoothnessMultipliers, lobeMix, diffuseShadingPower
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f); // borderAttenuationColor (16B NEW in 6000.3/6000.5!)
            w.Write(1u); // transmissionMode
            w.Write(0.1f); w.Write(2.5f); // thicknessRemap
            w.Write(1.2f); // worldScale
            w.Write(1.45f); // ior
            w.Write(0x60003005u); // hash
        });

        // Light #300 with migrated native Light.m_InnerSpotAngle, Light.m_AreaSize, Light.m_ShapeRadius
        // and HDAdditionalLightData #303 carrying -1.0f migrated sentinels!
        AddGameObjectAndTransform(file, 300, 301, "MigratedSpot", true, 0, [301, 302, 303]);
        AddLightObject(file, 302, 300, LightType.Spot, spotAngle: 50f, innerSpotAngle: 35f, areaSize: new Vector2(3f, 4f), shapeRadius: 0.42f);
        AddMonoBehaviour(file, bw, 303, 300, 1, 15, "HDAdditionalLightData17Next", is17Point5 ? "88888888888888888888888888888888" : "99999999999999999999999999999999", w =>
        {
            w.Write(0); w.Write(0); w.Write(0); // pointLightHdType, spotLightShape, areaLightShape
            w.Write(new byte[16]); // m_EnableSpotReflector..m_Intensity
            w.Write(-1f); // m_InnerSpotPercent migrated sentinel!
            w.Write(-1f); // m_ShapeWidth migrated sentinel!
            w.Write(-1f); // m_ShapeHeight migrated sentinel!
            w.Write(-1f); // m_AspectRatio migrated sentinel!
            if (is17Point5) w.Write(-1f); // m_ShapeRadius migrated sentinel (moved to Deprecated.cs in 6000.5!)
            w.Write(new byte[20]); // Migration.cs
            w.Write(100f); // m_SpotIESCutoffPercent
            w.Write(1.5f); // m_LightDimmer
            w.Write(1f); // m_VolumetricDimmer
            w.Write(1000f); // m_FadeDistance
            w.Write(1000f); // m_VolumetricFadeDistance
            WriteAlignedBool(w, true); // m_AffectDiffuse
            WriteAlignedBool(w, true); // m_AffectSpecular
            w.Write(0); // m_NonLightmappedOnly
            if (!is17Point5) w.Write(0.33f); // m_ShapeRadius still in HDAdditionalLightData.cs in 6000.3
            w.Write(1f); // m_SoftnessScale
            WriteAlignedBool(w, false); w.Write(30f);
            w.Write(0.99f);
            WriteAlignedBool(w, true); WriteAlignedBool(w, false);
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 0); WritePPtr(w, 0, 0);
            w.Write(new byte[20]); // HDRP 17 includes m_IncludeForPathTracing
            w.Write(1.25f); // m_AngularDiameter
            w.Write(new byte[is17Point5 ? 168 : 172]);
            w.Write(0x0305); // m_LightlayersMask (16-bit HDRP 17 mask!)
            WriteAlignedBool(w, false); // m_LinkShadowLayers
            w.Write(0.15f); // m_ShadowNearPlane
            w.Write(new byte[56]); // blocker..maxDepthBias + DirLightPCSS
            w.Write(512); WriteAlignedBool(w, true); w.Write(1); // m_ShadowResolution
            w.Write(1f); w.Write(1f); w.Write(500f);
            w.Write(new byte[16]); // contact shadow
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // m_ShadowTint
            WriteAlignedBool(w, false); // m_PenumbraTint
            w.Write(0.75f); w.Write(0.5f);
            w.Write(new byte[20]);
            w.Write(90f); w.Write(0.05f);
        });

        FinalizeSyntheticPlayerFile(manager, file, backing);

        var sceneLights = new List<Scene3DLightInfo>
        {
            new("MigratedSpot", LightType.Spot, new NumericsVector3(0f, -1f, 0f), NumericsVector3.One, 10f, 30f, true)
            {
                SpotAngle = 50f,
                InnerSpotAngle = 35f,
                ShadowType = 2,
                SourceFileName = file.fileName,
                LightPathId = 302
            }
        };

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, sceneLights, CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(17, data.HdrpSettings!.Value.HdrpGeneration);
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(1200f, data.HdrpSettings.Value.DecalDrawDistance);
        Assert.True(data.HdrpSettings.Value.HighPrecisionDecalNormal);

        var dp = Assert.Single(data.HdrpVolumes!.DiffusionProfiles!);
        Assert.Equal(0x60003005u, dp.Hash);
        Assert.Equal(1.45f, dp.Ior, precision: 4);
        Assert.Equal(1.5f, dp.ScatteringDistanceMultiplier, precision: 4);

        var eval = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, NumericsVector3.Zero);
        Assert.True(eval.ContactShadows.Enable);
        Assert.Equal(0.22f, eval.ContactShadows.Length, precision: 4);
        Assert.Equal(16, eval.ContactShadows.SampleCount);

        var lightOut = Assert.Single(sceneLights);
        Assert.Equal(15f, lightOut.Intensity, precision: 3);
        Assert.Equal(35f, lightOut.InnerSpotAngle, precision: 3); // preserved native Light.m_InnerSpotAngle (not -0.5!)
        Assert.Equal(0x0305u, lightOut.RenderingLayerMask);
        Assert.Equal(3f, lightOut.Hdrp!.Value.ShapeWidth, precision: 3);
        Assert.Equal(4f, lightOut.Hdrp.Value.ShapeHeight, precision: 3);
        Assert.Equal(is17Point5 ? 0.42f : 0.33f, lightOut.Hdrp.Value.Radius, precision: 4);
        Assert.Equal(1.25f, lightOut.Hdrp.Value.AngularDiameter);
    }

    [Fact]
    public void ReadHdrpLight_SupportsUnity6RenderingLayerMaskStructAndPyramidAspectDerivation()
    {
        var baseLight = new Scene3DLightInfo("Pyramid6000", (LightType)5, new NumericsVector3(0f, -1f, 0f), NumericsVector3.One, 10f, 20f, true)
        {
            SpotAngle = 60f,
            // Unity 6000.3/6000.5 migration formula: innerSpotAngle = 360/PI * atan(aspect * tan(spotAngle * PI/360))
            // For aspect = 2.0, spotAngle = 60 deg -> tan(30 deg) = 0.57735027 -> atan(1.15470054) * 360/PI = 98.21321 deg
            InnerSpotAngle = (360f / MathF.PI) * MathF.Atan(2.0f * MathF.Tan(60f * MathF.PI / 360f))
        };

        var fields = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["m_LinkShadowLayers"] = false,
            ["m_LightlayersMask"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["m_Bits"] = 0x1234u },
            ["m_LightDimmer"] = 1.0f,
            ["m_InnerSpotPercent"] = -1.0f,
            ["m_ShapeWidth"] = -1.0f,
            ["m_ShapeHeight"] = -1.0f,
            ["m_AspectRatio"] = -1.0f,
            ["m_ShapeRadius"] = -1.0f,
            ["m_FadeDistance"] = 1000f,
            ["m_ApplyRangeAttenuation"] = true,
            ["m_AffectDiffuse"] = true,
            ["m_AffectSpecular"] = true
        };

        var frame = new Scene3DHdrpFrameSettings(LightLayers: true, Decals: false, DecalBufferCount: 0, HdrpGeneration: 17);
        var resolved = SceneCameraReader.ReadHdrpLight(
            baseLight,
            fields,
            frame,
            lightAreaSize: new NumericsVector2(2.5f, 1.5f),
            lightShapeRadius: 0.25f);

        Assert.Equal(0x1234u, resolved.RenderingLayerMask);
        Assert.Equal(3, resolved.Hdrp!.Value.GpuLightType);
        Assert.Equal(2.0f, resolved.Hdrp.Value.AspectRatio, precision: 3);
        Assert.Equal(2.5f, resolved.Hdrp.Value.ShapeWidth, precision: 4);
        Assert.Equal(1.5f, resolved.Hdrp.Value.ShapeHeight, precision: 4);
        Assert.Equal(0.25f, resolved.Hdrp.Value.Radius, precision: 4);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static PipelineUniformContext CreateDummyUniformContext(Scene3DHdrpFrameSettings? hdrpSettings)
    {
        var light = new ShaderPreviewLight(new NumericsVector3(0f, 1f, 0f), NumericsVector3.One);
        var pass = new LegacyShaderPreviewPass("Test/Dummy", "Dummy", "Always", [], new ShaderPreviewState(), MinimalDxbcStage, MinimalDxbcStage);
        var draw = new ShaderPreviewDraw(pass, light);
        var scene = new ShaderPreviewScene(
            "Test/Dummy",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [draw],
            new NumericsVector3(0.2f),
            [light],
            new Dictionary<string, NumericsVector4>(),
            new Dictionary<string, ShaderPreviewTexture>(),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>())
        {
            SerializedShader = true,
            HdrpSettings = hdrpSettings
        };
        return new PipelineUniformContext(
            scene,
            draw,
            NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 0f, 3f), NumericsVector3.Zero, NumericsVector3.UnitY),
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f),
            new NumericsVector3(0f, 0f, 3f),
            size: 128,
            time: 1f,
            deltaTime: 1f / 60f,
            lighting: null,
            motion: null,
            billboardTransform: null);
    }

    private static byte[] BuildMinimalDxbcWithStructuredBuffers(params (int Slot, int Stride)[] buffers)
    {
        var words = new List<uint>
        {
            0x00000050u, // ps_5_0 version token
            0u           // placeholder total dword count
        };
        foreach (var (slot, stride) in buffers)
        {
            // Opcode 162 = DclResourceStructured, length = 4 words
            words.Add((4u << 24) | 162u);
            words.Add(1u << 20); // resource operand token
            words.Add((uint)slot);
            words.Add((uint)stride);
        }
        words[1] = (uint)words.Count;

        int shexPayloadLen = words.Count * 4;
        int chunkOffset = 32 + 4; // header(32) + 1 chunk offset(4)
        int totalLen = chunkOffset + 8 + shexPayloadLen;
        var bytes = new byte[totalLen];
        "DXBC"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), (uint)chunkOffset);
        "SHEX"u8.CopyTo(bytes.AsSpan(chunkOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(chunkOffset + 4), (uint)shexPayloadLen);
        for (int i = 0; i < words.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(chunkOffset + 8 + i * 4), words[i]);
        }
        return bytes;
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = Path.Combine(Path.GetTempPath(), "hdrp-matrix-synthetic", fileName);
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

    private static void FinalizeSyntheticPlayerFile(AssetsManager manager, SerializedFile file, MemoryStream backing)
    {
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers", file.version);
        managers.originalPath = file.originalPath;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.reader = file.reader.Clone();
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Unity.RenderPipelines.HighDefinition.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
    {
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = new PPtr<Component>[components.Length];
        for (int i = 0; i < components.Length; i++)
            go.m_Components[i] = new PPtr<Component>(0, components[i], file);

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

    private static void AddCameraObject(SerializedFile file, long camId, long goId)
    {
        EnsureType(file, ClassIDType.Camera);
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = file;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_Enabled = 1;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, file);
        cam.m_NearClipPlane = 0.1f;
        cam.m_FarClipPlane = 1000f;
        cam.m_FieldOfView = 60f;
        cam.m_CullingMask = uint.MaxValue;
        file.Objects.Add(cam);
        file.ObjectsDic[camId] = cam;
        var info = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[camId] = info;
    }

    private static void AddMaterialObject(SerializedFile file, long matId, string name)
    {
        EnsureType(file, ClassIDType.Material);
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = file;
        mat.m_PathID = matId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        file.Objects.Add(mat);
        file.ObjectsDic[matId] = mat;
        var info = new ObjectInfo { m_PathID = matId, classID = (int)ClassIDType.Material };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[matId] = info;
    }

    private static void AddLightObject(
        SerializedFile file,
        long lightId,
        long goId,
        LightType kind,
        float spotAngle = 30f,
        float innerSpotAngle = 15f,
        Vector2 areaSize = default,
        float shapeRadius = 0f)
    {
        EnsureType(file, ClassIDType.Light);
        var light = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        light.assetsFile = file;
        light.m_PathID = lightId;
        light.type = ClassIDType.Light;
        light.m_Enabled = 1;
        light.m_GameObject = new PPtr<GameObject>(0, goId, file);
        light.m_Type = kind;
        light.m_SpotAngle = spotAngle;
        light.m_InnerSpotAngle = innerSpotAngle;
        light.m_AreaSize = areaSize;
        light.m_ShapeRadius = shapeRadius;
        light.m_Shadows = new ShadowSettings { m_Type = 2 };
        light.m_BakingOutput = new LightBakingOutput();
        file.Objects.Add(light);
        file.ObjectsDic[lightId] = light;
        var info = new ObjectInfo { m_PathID = lightId, classID = (int)ClassIDType.Light };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[lightId] = info;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goPathId, byte enabled, long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        WriteAlignedString(bw, name);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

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

    private static void WriteBoolParam(BinaryWriter bw, bool ov, bool value)
    {
        WriteAlignedBool(bw, ov);
        WriteAlignedBool(bw, value);
    }

    private static void WriteIntParam(BinaryWriter bw, bool ov, int value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteColorParam(BinaryWriter bw, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a);
    }

    private static void WriteBinarySkyBase(BinaryWriter bw, float rotation, float exposure)
    {
        WriteFloatParam(bw, true, rotation);
        WriteIntParam(bw, true, (int)Scene3DHdrpSkyIntensityMode.Exposure);
        WriteFloatParam(bw, true, exposure);
        WriteFloatParam(bw, false, 1f);
        WriteFloatParam(bw, false, 1f);
        bw.Write(new byte[16]); // upperHemisphereLuxColor
        WriteFloatParam(bw, false, 20000f);
        bw.Write(new byte[8 + 8 + 8]); // updateMode, updatePeriod, includeSunInBaking
    }

    private static void WriteManagedRefHeader(BinaryWriter bw, string className)
    {
        bw.Write(1L);
        WriteAlignedString(bw, className);
        WriteAlignedString(bw, "UnityEngine.Rendering.HighDefinition");
        WriteAlignedString(bw, "Unity.RenderPipelines.HighDefinition.Runtime");
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter bw)
    {
        bw.Write(0);
        bw.Write(0);
    }

    private static void WriteIntScalableSetting(BinaryWriter bw, params int[] values)
    {
        bw.Write(values.Length);
        for (int i = 0; i < values.Length; i++)
            bw.Write(values[i]);
        bw.Write(0);
    }

    private static void Align4(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
            for (long i = 0; i < 4 - mod; i++) bw.Write((byte)0);
    }

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [], [])
    {
        public override bool HasDirect3D11 => true;
        public ShaderPreviewState State { get; init; } = new()
        {
            Cull = ShaderPreviewCull.Back,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true
        };
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, NumericsVector4>? values = null) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = values ?? new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<string> DefaultKeywords { get; } = [];
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef synthetic) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => synthetic.VertexVariants.Select(v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => synthetic.PixelVariants.Select(p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (pass is not SyntheticPassDef synthetic)
            {
                throw new NotSupportedException($"Unsupported synthetic pass '{pass.DisplayName}'.");
            }
            var vs = MatchStage(synthetic.VertexVariants, enabledKeywords, pass.DisplayName, "vertex");
            var ps = MatchStage(synthetic.PixelVariants, enabledKeywords, pass.DisplayName, "pixel");
            var combined = vs.Keywords.Concat(ps.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, pass.Name, pass.LightMode, combined, synthetic.State, vs.Stage, ps.Stage);
        }

        private static (string[] Keywords, ShaderPreviewStage Stage) MatchStage(
            (string[] Keywords, ShaderPreviewStage Stage)[] variants,
            IReadOnlySet<string> enabledKeywords,
            string passName,
            string stageName)
        {
            var stageDeclared = new HashSet<string>(variants.SelectMany(v => v.Keywords), StringComparer.Ordinal);
            var expected = new HashSet<string>(enabledKeywords.Where(stageDeclared.Contains), StringComparer.Ordinal);
            foreach (var variant in variants)
            {
                if (variant.Keywords.Length == expected.Count && variant.Keywords.All(expected.Contains))
                {
                    return variant;
                }
            }
            throw new NotSupportedException($"Pass '{passName}' has no exact synthetic {stageName} variant for [{string.Join(", ", expected)}].");
        }
    }
}
