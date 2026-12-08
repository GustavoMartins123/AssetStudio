#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UrpShaderVariantDeduplicationTests
{
    private const string Unity2022Fixture = "2022.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string Unity2019Fixture = "2019.4/fixture/StandaloneWindows64/lz4/fixture";
    private const string Unity6Fixture = "6000.3/fixture/StandaloneWindows64/lz4/fixture";

    [Fact]
    public void PlayerSubPrograms_DuplicateIdenticalProgram_ResolvesCleanlyWithoutAmbiguousVariant()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var shader = LoadFirstShader(manager, Unity2022Fixture);
        var pass = FindFirstPlayerProgramPass(shader);

        DuplicateMatchingPlayerSubProgram(pass.progVertex, blobDelta: 0, paramDelta: 0);
        DuplicateMatchingPlayerSubProgram(pass.progFragment, blobDelta: 0, paramDelta: 0);

        var reader = ShaderPreviewReader.Read(shader);
        var subShader = reader.SubShaders.First(s => s.Passes.Any(p => p.HasDirect3D11));
        var previewPass = subShader.Passes.First(p => p.HasDirect3D11);

        var prepared = reader.PreparePass(subShader, previewPass, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, NumericsVector4>(StringComparer.Ordinal));
        Assert.True(prepared.Vertex.Bytecode.AsSpan().StartsWith("DXBC"u8));
        Assert.True(prepared.Fragment.Bytecode.AsSpan().StartsWith("DXBC"u8));
    }

    [Theory]
    [InlineData(1u, 0u)]
    [InlineData(0u, 1u)]
    public void PlayerSubPrograms_DistinctAmbiguousPrograms_StillThrowsAmbiguousVariant(uint blobDelta, uint paramDelta)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var shader = LoadFirstShader(manager, Unity2022Fixture);
        var pass = FindFirstPlayerProgramPass(shader);

        DuplicateMatchingPlayerSubProgram(pass.progVertex, blobDelta, paramDelta);

        var reader = ShaderPreviewReader.Read(shader);
        var subShader = reader.SubShaders.First(s => s.Passes.Any(p => p.HasDirect3D11));
        var previewPass = subShader.Passes.First(p => p.HasDirect3D11);

        var error = Assert.Throws<NotSupportedException>(() =>
            reader.PreparePass(subShader, previewPass, new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)));
        Assert.Contains("ambiguous", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacySubPrograms_DuplicateIdenticalResolvesAndDistinctAmbiguousThrows()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var shader = LoadFirstShader(manager, Unity2019Fixture);
        var pass = FindFirstLegacyProgramPass(shader);

        // Duplicate identical (BlobIndex, GpuProgramType) resolves cleanly.
        var duplicates = DuplicateAllLegacySubPrograms(pass.progVertex, blobDelta: 0);
        var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
            manager.ResolveHandle, CancellationToken.None, cache: new ShaderPreviewSceneCache());
        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        Assert.True(draw.Pass.Vertex.Bytecode.AsSpan().StartsWith("DXBC"u8));

        // Mutating BlobIndex on the duplicates makes the programs genuinely distinct and ambiguous.
        foreach (var duplicate in duplicates)
        {
            duplicate.m_BlobIndex += 1;
        }

        var error = Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None, cache: new ShaderPreviewSceneCache()));
        Assert.Contains("ambiguous", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("UniversalForward")]
    [InlineData("UniversalForwardOnly")]
    public void UrpSubShader_WhenPrimaryForwardFailsAndOnlySrpDefaultUnlitSurvives_RejectsOutlineOnlyOutput(string primaryLightMode)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var shader = LoadFirstShader(manager, Unity6Fixture);
        var templatePass = FindFirstPlayerProgramPass(shader);

        var forwardPass = ClonePassWithLightMode(templatePass, "ForwardLit", primaryLightMode);
        // Make the primary forward pass fail variant selection with genuinely distinct ambiguous variants.
        DuplicateMatchingPlayerSubProgram(forwardPass.progVertex, blobDelta: 1, paramDelta: 0);

        var outlinePass = ClonePassWithLightMode(templatePass, "Outline", "SRPDefaultUnlit");

        var parsedForm = shader.m_ParsedForm ?? throw new InvalidOperationException("Fixture shader has no parsed form.");
        var subShader = parsedForm.m_SubShaders[0];
        subShader.m_Tags.tags = [new KeyValuePair<string, string>("RenderPipeline", "UniversalPipeline")];
        subShader.m_Passes = [forwardPass, outlinePass];
        parsedForm.m_SubShaders = [subShader];

        var prepareError = Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None, cache: new ShaderPreviewSceneCache()));
        Assert.Contains("no usable", prepareError.Message, StringComparison.OrdinalIgnoreCase);

        var universalError = Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareUniversal(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None, sceneCameraTextures: false, cache: new ShaderPreviewSceneCache()));
        Assert.Contains("no usable", universalError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UrpSubShader_WithOnlySrpDefaultUnlitPass_SucceedsWithoutForwardPass()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var shader = LoadFirstShader(manager, Unity6Fixture);
        var templatePass = FindFirstPlayerProgramPass(shader);

        var unlitPass = ClonePassWithLightMode(templatePass, "Unlit", "SRPDefaultUnlit");

        var parsedForm = shader.m_ParsedForm ?? throw new InvalidOperationException("Fixture shader has no parsed form.");
        var subShader = parsedForm.m_SubShaders[0];
        subShader.m_Tags.tags = [new KeyValuePair<string, string>("RenderPipeline", "UniversalPipeline")];
        subShader.m_Passes = [unlitPass];
        parsedForm.m_SubShaders = [subShader];

        var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
            manager.ResolveHandle, CancellationToken.None, cache: new ShaderPreviewSceneCache());
        Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());

        var universalScene = ShaderPreviewService.PrepareUniversal(shader, null, (_, _) => throw new InvalidDataException(),
            manager.ResolveHandle, CancellationToken.None, sceneCameraTextures: false, cache: new ShaderPreviewSceneCache());
        Assert.Single(universalScene.Operations.OfType<ShaderPreviewDraw>());
    }

    [Fact]
    public void UrpOfficialUniforms_AdditionalShadowAndRenderingLayerScalars_ResolveWithValidNonZeroDefaults()
    {
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0f, 1f, 0f)), NumericsVector3.One);
        var pass = new LegacyShaderPreviewPass(
            "Universal Render Pipeline/Lit",
            "ForwardLit",
            "UniversalForward",
            [],
            new ShaderPreviewState(),
            new ShaderPreviewStage([], [], []),
            new ShaderPreviewStage([], [], []));
        var draw = new ShaderPreviewDraw(pass, light);
        var scene = new ShaderPreviewScene(
            "Universal Render Pipeline/Lit",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [draw],
            new NumericsVector3(0.1f, 0.1f, 0.1f),
            [light],
            new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };
        var ctx = new PipelineUniformContext(
            scene,
            draw,
            NumericsMatrix4x4.Identity,
            NumericsMatrix4x4.Identity,
            new NumericsVector3(0f, 0f, -3f),
            384,
            0f,
            0f,
            lighting: null,
            motion: null,
            billboardTransform: null,
            height: 384);

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_AdditionalShadowmapSize", 1, 0, ctx, out var shadowMapSize));
        Assert.True(shadowMapSize.X > 0f && shadowMapSize.Y > 0f && shadowMapSize.Z >= 1f && shadowMapSize.W >= 1f);

        foreach (string zeroScalar in new[]
        {
            "_MainLightShadowFadeParams",
            "_AdditionalShadowOffset0",
            "_AdditionalShadowOffset1",
            "_AdditionalShadowOffset2",
            "_AdditionalShadowOffset3",
            "_AdditionalShadowFadeParams",
            "_AlphaToMaskAvailable"
        })
        {
            Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector(zeroScalar, 1, 0, ctx, out var resolved),
                $"Expected official URP scalar '{zeroScalar}' to resolve.");
            Assert.Equal(NumericsVector4.Zero, resolved);
        }

        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_RenderingLayerMaxInt", 1, 0, ctx, out var maxInt));
        Assert.Equal(255f, maxInt.X);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_RenderingLayerRcpMaxInt", 1, 0, ctx, out var rcpMaxInt));
        Assert.Equal(1f / 255f, rcpMaxInt.X, precision: 6);
        Assert.True(UrpRenderPipelineProvider.Instance.TryResolveVector("_GlobalMipBias", 1, 0, ctx, out var mipBias));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), mipBias);

        // Verify uint packing for _RenderingLayerMaxInt (type=1 uint/int) and float packing for _RenderingLayerRcpMaxInt.
        var cbuffer = new ShaderPreviewBuffer("$Globals", 0, 32,
        [
            new ShaderPreviewParameter("_RenderingLayerMaxInt", Type: 1, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 0),
            new ShaderPreviewParameter("_RenderingLayerRcpMaxInt", Type: 0, Rows: 1, Columns: 1, IsMatrix: false, ArraySize: 1, Offset: 4)
        ]);
        byte[] packed = new byte[32];
        ShaderPreviewService.BindConstantsInto(
            packed,
            scene,
            draw,
            cbuffer,
            NumericsMatrix4x4.Identity,
            NumericsMatrix4x4.Identity,
            new NumericsVector3(0f, 0f, -3f),
            384,
            384,
            new HashSet<string>(StringComparer.Ordinal),
            0f,
            0f,
            lighting: null,
            cameraTextures: null,
            motion: null,
            billboardTransform: null,
            unusedVertexParameter: null);
        Assert.Equal(255, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(0, 4)));
        Assert.Equal(1f / 255f, BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(4, 4)), precision: 6);
    }

    [Fact]
    public void UrpMainLightOcclusionProbesChannel_DefaultValue_SignalsNoBakedShadowmaskChannel()
    {
        Assert.Equal(new NumericsVector4(-1f, 0f, 0f, 0f), UrpRenderPipelineProvider.DefaultOcclusionProbeChannel);
    }

    private static Shader LoadFirstShader(AssetsManager manager, string fixturePath)
    {
        manager.LoadFiles(UnityFixtureCorpus.File(fixturePath));
        var handle = manager.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Shader);
        return Assert.IsType<Shader>(manager.ResolveHandle(handle));
    }

    private static SerializedPass FindFirstPlayerProgramPass(Shader shader) =>
        (shader.m_ParsedForm ?? throw new InvalidOperationException("Fixture shader has no parsed form.")).m_SubShaders
            .SelectMany(static sub => sub.m_Passes)
            .First(static pass => pass.m_Type == PassType.Normal
                && pass.progVertex.m_PlayerSubPrograms.Any(static tier => tier.Length > 0)
                && pass.progFragment.m_PlayerSubPrograms.Any(static tier => tier.Length > 0));

    private static SerializedPass FindFirstLegacyProgramPass(Shader shader) =>
        (shader.m_ParsedForm ?? throw new InvalidOperationException("Fixture shader has no parsed form.")).m_SubShaders
            .SelectMany(static sub => sub.m_Passes)
            .First(static pass => pass.m_Type == PassType.Normal
                && pass.progVertex.m_SubPrograms.Length > 0
                && pass.progFragment.m_SubPrograms.Length > 0
                && !pass.progVertex.m_PlayerSubPrograms.Any(static tier => tier.Length > 0));

    private static void DuplicateMatchingPlayerSubProgram(SerializedProgram program, uint blobDelta, uint paramDelta)
    {
        bool duplicatedAny = false;
        for (int tier = 0; tier < program.m_PlayerSubPrograms.Length; tier++)
        {
            var tierPrograms = program.m_PlayerSubPrograms[tier];
            if (tierPrograms.Length == 0)
            {
                continue;
            }

            var newPrograms = new List<SerializedPlayerSubProgram>(tierPrograms.Length * 2);
            newPrograms.AddRange(tierPrograms);
            var hasParams = tier < program.m_ParameterBlobIndices.Length && program.m_ParameterBlobIndices[tier].Length == tierPrograms.Length;
            var newParams = hasParams ? new List<uint>(program.m_ParameterBlobIndices[tier].Length * 2) : null;
            if (hasParams)
            {
                newParams!.AddRange(program.m_ParameterBlobIndices[tier]);
            }

            for (int i = 0; i < tierPrograms.Length; i++)
            {
                var source = tierPrograms[i];
                var clone = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
                clone.m_BlobIndex = source.m_BlobIndex + blobDelta;
                clone.m_KeywordIndices = [.. source.m_KeywordIndices];
                clone.m_ShaderRequirements = source.m_ShaderRequirements;
                clone.m_GpuProgramType = source.m_GpuProgramType;
                newPrograms.Add(clone);
                if (hasParams)
                {
                    newParams!.Add(program.m_ParameterBlobIndices[tier][i] + paramDelta);
                }
                duplicatedAny = true;
            }

            program.m_PlayerSubPrograms[tier] = [.. newPrograms];
            if (hasParams)
            {
                program.m_ParameterBlobIndices[tier] = [.. newParams!];
            }
        }

        if (!duplicatedAny)
        {
            throw new InvalidOperationException("No player subprograms found in fixture shader.");
        }
    }

    private static List<SerializedSubProgram> DuplicateAllLegacySubPrograms(SerializedProgram program, uint blobDelta)
    {
        var duplicates = new List<SerializedSubProgram>(program.m_SubPrograms.Length);
        foreach (var source in program.m_SubPrograms)
        {
            var clone = (SerializedSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubProgram));
            clone.m_BlobIndex = source.m_BlobIndex + blobDelta;
            clone.m_Channels = source.m_Channels;
            clone.m_KeywordIndices = [.. source.m_KeywordIndices];
            clone.m_ShaderHardwareTier = source.m_ShaderHardwareTier;
            clone.m_GpuProgramType = source.m_GpuProgramType;
            clone.m_Parameters = source.m_Parameters;
            clone.m_VectorParams = source.m_VectorParams;
            clone.m_MatrixParams = source.m_MatrixParams;
            clone.m_TextureParams = source.m_TextureParams;
            clone.m_BufferParams = source.m_BufferParams;
            clone.m_ConstantBuffers = source.m_ConstantBuffers;
            clone.m_ConstantBufferBindings = source.m_ConstantBufferBindings;
            clone.m_UAVParams = source.m_UAVParams;
            clone.m_Samplers = source.m_Samplers;
            duplicates.Add(clone);
        }

        if (duplicates.Count == 0)
        {
            throw new InvalidOperationException("No legacy subprograms found in fixture shader.");
        }

        program.m_SubPrograms = [.. program.m_SubPrograms, .. duplicates];
        return duplicates;
    }

    private static SerializedPass ClonePassWithLightMode(SerializedPass source, string passName, string lightMode)
    {
        var clone = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        clone.m_SerializedDynamicBranchKeywordMask = source.m_SerializedDynamicBranchKeywordMask;
        clone.m_EditorDataHash = source.m_EditorDataHash;
        clone.m_Platforms = source.m_Platforms;
        clone.m_LocalKeywordMask = source.m_LocalKeywordMask;
        clone.m_GlobalKeywordMask = source.m_GlobalKeywordMask;
        clone.m_NameIndices = source.m_NameIndices;
        clone.m_Type = source.m_Type;
        clone.m_ProgramMask = source.m_ProgramMask;
        clone.progVertex = CloneProgram(source.progVertex);
        clone.progFragment = CloneProgram(source.progFragment);
        clone.progGeometry = CloneProgram(source.progGeometry);
        clone.progHull = CloneProgram(source.progHull);
        clone.progDomain = CloneProgram(source.progDomain);
        clone.progRayTracing = source.progRayTracing == null ? null : CloneProgram(source.progRayTracing);
        clone.m_HasInstancingVariant = source.m_HasInstancingVariant;
        clone.m_HasProceduralInstancingVariant = source.m_HasProceduralInstancingVariant;
        clone.m_UseName = source.m_UseName;
        clone.m_Name = passName;
        clone.m_TextureName = source.m_TextureName;
        clone.m_SerializedKeywordStateMask = source.m_SerializedKeywordStateMask;
        clone.m_PackageRequirements = source.m_PackageRequirements;

        var tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        tags.tags = [new KeyValuePair<string, string>("LightMode", lightMode)];
        clone.m_Tags = tags;

        var state = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        state.m_Name = passName;
        state.rtBlend = source.m_State.rtBlend;
        state.rtSeparateBlend = source.m_State.rtSeparateBlend;
        state.zClip = source.m_State.zClip;
        state.zTest = source.m_State.zTest;
        state.zWrite = source.m_State.zWrite;
        state.culling = source.m_State.culling;
        state.conservative = source.m_State.conservative;
        state.offsetFactor = source.m_State.offsetFactor;
        state.offsetUnits = source.m_State.offsetUnits;
        state.alphaToMask = source.m_State.alphaToMask;
        state.stencilOp = source.m_State.stencilOp;
        state.stencilOpFront = source.m_State.stencilOpFront;
        state.stencilOpBack = source.m_State.stencilOpBack;
        state.stencilReadMask = source.m_State.stencilReadMask;
        state.stencilWriteMask = source.m_State.stencilWriteMask;
        state.stencilRef = source.m_State.stencilRef;
        state.fogStart = source.m_State.fogStart;
        state.fogEnd = source.m_State.fogEnd;
        state.fogDensity = source.m_State.fogDensity;
        state.fogColor = source.m_State.fogColor;
        state.fogMode = source.m_State.fogMode;
        state.gpuProgramID = source.m_State.gpuProgramID;
        state.m_Tags = tags;
        state.m_LOD = source.m_State.m_LOD;
        state.lighting = source.m_State.lighting;
        clone.m_State = state;

        return clone;
    }

    private static SerializedProgram CloneProgram(SerializedProgram source)
    {
        var clone = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
        clone.m_SubPrograms = [.. source.m_SubPrograms];
        clone.m_PlayerSubPrograms = source.m_PlayerSubPrograms.Select(static tier => tier.ToArray()).ToArray();
        clone.m_ParameterBlobIndices = source.m_ParameterBlobIndices.Select(static tier => tier.ToArray()).ToArray();
        clone.m_CommonParameters = source.m_CommonParameters;
        clone.m_SerializedKeywordStateMask = [.. source.m_SerializedKeywordStateMask];
        return clone;
    }
}
