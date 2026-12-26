#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using K4os.Compression.LZ4;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ShaderResolutionAndVariantDiagnosticsTests
{
    private const string FixtureUnity60005 = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string FixtureUnity7000 = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";
    private const string FixtureUnity20194 = "2019.4/fixture/StandaloneWindows64/lz4/fixture";

    [Fact]
    public void SubProgramAndPass_PreserveLocalVsGlobalKeywordsMasksAndMetadata()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(FixtureUnity20194));

        var shaders = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .Where(static s => s.m_ParsedForm?.m_SubShaders is { Length: > 0 })
            .ToArray();
        Assert.NotEmpty(shaders);

        bool sawKeywordSplit = false;
        foreach (var shader in shaders)
        {
            var form = shader.m_ParsedForm!;
            foreach (var sub in form.m_SubShaders)
            {
                foreach (var pass in sub.m_Passes)
                {
                    foreach (var sp in pass.progVertex.m_SubPrograms.Concat(pass.progFragment.m_SubPrograms))
                    {
                        Assert.Equal(sp.m_GlobalKeywordIndices.Length + sp.m_LocalKeywordIndices.Length, sp.m_KeywordIndices.Length);
                        if (sp.m_GlobalKeywordIndices.Length > 0 || sp.m_LocalKeywordIndices.Length > 0)
                        {
                            sawKeywordSplit = true;
                        }
                    }
                }
            }
        }
        Assert.True(sawKeywordSplit, "Expected at least one Unity 2019.4 subprogram with separated global/local keyword indices.");

        var modernShader = shaders
            .First(static s =>
                s.platforms.Contains(ShaderCompilerPlatform.D3D11)
                && s.m_ParsedForm?.m_SubShaders is { Length: > 0 } subs
                && subs.Any(static sub => sub.m_Passes.Any(static p =>
                    p.m_Type == PassType.Normal
                    && p.progVertex.m_SubPrograms.Any(static sp => sp.m_GpuProgramType is ShaderGpuProgramType.DX11VertexSM40 or ShaderGpuProgramType.DX11VertexSM50)
                    && p.progFragment.m_SubPrograms.Any(static sp => sp.m_GpuProgramType is ShaderGpuProgramType.DX11PixelSM40 or ShaderGpuProgramType.DX11PixelSM50))));

        var reader = ShaderPreviewReader.Read(modernShader);
        Assert.Equal(ShaderCompilerPlatform.D3D11, reader.Platform);
        Assert.Contains(ShaderCompilerPlatform.D3D11, reader.AvailablePlatforms);
        Assert.NotEmpty(reader.SubShaders);

        int subIdx = -1;
        int passIdx = -1;
        for (int s = 0; s < reader.SubShaders.Count; s++)
        {
            for (int p = 0; p < reader.SubShaders[s].Passes.Count; p++)
            {
                if (reader.SubShaders[s].Passes[p].HasDirect3D11)
                {
                    subIdx = s;
                    passIdx = p;
                    break;
                }
            }
            if (subIdx >= 0) break;
        }
        Assert.True(subIdx >= 0 && passIdx >= 0);

        var firstSub = reader.SubShaders[subIdx];
        var srcSub = modernShader.m_ParsedForm!.m_SubShaders[subIdx];
        Assert.Equal(srcSub.m_LOD, firstSub.Lod);

        var firstPass = firstSub.Passes[passIdx];
        var srcPass = srcSub.m_Passes[passIdx];
        Assert.Equal(srcPass.m_HasInstancingVariant, firstPass.HasInstancingVariant);
        Assert.Equal(srcPass.m_HasProceduralInstancingVariant, firstPass.HasProceduralInstancingVariant);
        Assert.Equal(srcPass.m_LocalKeywordMask ?? [], firstPass.LocalKeywordMask);
        Assert.Equal(srcPass.m_GlobalKeywordMask ?? [], firstPass.GlobalKeywordMask);
        Assert.Equal(srcPass.m_State.m_LOD, firstPass.Lod);

        var vsKws = reader.GetVariantKeywords(firstPass, vertex: true).ToArray();
        var psKws = reader.GetVariantKeywords(firstPass, vertex: false).ToArray();
        LegacyShaderPreviewPass? compiled = null;
        for (int vi = 0; vi < vsKws.Length && compiled == null; vi++)
        {
            for (int pi = 0; pi < psKws.Length && compiled == null; pi++)
            {
                var candidate = new HashSet<string>(vsKws[vi], StringComparer.Ordinal);
                candidate.UnionWith(psKws[pi]);
                try
                {
                    compiled = reader.PreparePass(firstSub, firstPass, candidate, reader.Values);
                }
                catch (NotSupportedException)
                {
                }
            }
        }
        Assert.NotNull(compiled);
        Assert.Equal(ShaderCompilerPlatform.D3D11.ToString(), compiled.Platform);
        Assert.NotNull(compiled.Vertex.LocalKeywords);
        Assert.NotNull(compiled.Vertex.GlobalKeywords);
        Assert.NotNull(compiled.LocalKeywords);
        Assert.NotNull(compiled.GlobalKeywords);
        Assert.True(compiled.Vertex.ShaderModel >= 40);
        Assert.NotEqual(ShaderGpuProgramType.Unknown, compiled.Vertex.GpuProgramType);

        using var modernManager = new AssetsManager { LazyLoading = true };
        modernManager.LoadFiles(UnityFixtureCorpus.File(FixtureUnity60005));
        var unity6Shader = modernManager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(modernManager.ResolveHandle(h)))
            .First(static s => s.platforms.Contains(ShaderCompilerPlatform.D3D11) && s.m_ParsedForm?.m_SubShaders is { Length: > 0 });
        var unity6Reader = ShaderPreviewReader.Read(unity6Shader);
        Assert.Equal(ShaderCompilerPlatform.D3D11, unity6Reader.Platform);
        Assert.Contains(ShaderCompilerPlatform.D3D11, unity6Reader.AvailablePlatforms);
    }

    [Fact]
    public void PlatformDiscovery_IncludesWebGpuAndMapsConverterProperly()
    {
        Assert.Equal(26, (int)ShaderCompilerPlatform.WebGPU);
        Assert.Equal("webgpu", ShaderConverter.GetPlatformString(ShaderCompilerPlatform.WebGPU));
        Assert.True(ShaderConverter.CheckGpuProgramUsable(ShaderCompilerPlatform.WebGPU, ShaderGpuProgramType.WebGPU));
        Assert.False(ShaderConverter.CheckGpuProgramUsable(ShaderCompilerPlatform.WebGPU, ShaderGpuProgramType.DX11VertexSM50));

        var synthetic = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        synthetic.platforms =
        [
            ShaderCompilerPlatform.D3D11,
            ShaderCompilerPlatform.D3D12,
            ShaderCompilerPlatform.Vulkan,
            ShaderCompilerPlatform.OpenGLCore,
            ShaderCompilerPlatform.GLES3Plus,
            ShaderCompilerPlatform.Metal,
            ShaderCompilerPlatform.WebGPU,
            ShaderCompilerPlatform.WebGPU,
            ShaderCompilerPlatform.None
        ];
        var supported = ShaderPreviewReader.GetSupportedPlatforms(synthetic);
        Assert.Equal(
        [
            ShaderCompilerPlatform.D3D11,
            ShaderCompilerPlatform.D3D12,
            ShaderCompilerPlatform.Vulkan,
            ShaderCompilerPlatform.OpenGLCore,
            ShaderCompilerPlatform.GLES3Plus,
            ShaderCompilerPlatform.Metal,
            ShaderCompilerPlatform.WebGPU
        ], supported);
    }

    [Fact]
    public void MergedTags_PrecedenceIsSubShaderThenPassThenState_AndLightModeFlagIgnoresSubShaderOnly()
    {
        var subOnly = BuildTagTestShader(
            subTags: [new("LightMode", "SubShaderOnly"), new("RenderType", "Opaque"), new("Custom", "FromSub")],
            passTags: [new("Custom", "FromPass"), new("TagA", "PassA")],
            stateTags: [new("TagA", "StateA")]);
        var subOnlyReader = ShaderPreviewReader.Read(subOnly);
        var subOnlyPass = Assert.Single(subOnlyReader.SubShaders[0].Passes);
        Assert.False(subOnlyPass.HasLightModeTag);
        Assert.Equal("Always", subOnlyPass.LightMode);
        Assert.NotNull(subOnlyPass.Tags);
        Assert.Equal("Opaque", subOnlyPass.Tags!["RenderType"]);
        Assert.Equal("FromPass", subOnlyPass.Tags["Custom"]);
        Assert.Equal("StateA", subOnlyPass.Tags["TagA"]);

        var stateOverride = BuildTagTestShader(
            subTags: [new("LightMode", "SubShaderOnly"), new("RenderType", "Opaque")],
            passTags: [new("LightMode", "PassMode")],
            stateTags: [new("LightMode", "ForwardBase")]);
        var stateReader = ShaderPreviewReader.Read(stateOverride);
        var statePass = Assert.Single(stateReader.SubShaders[0].Passes);
        Assert.True(statePass.HasLightModeTag);
        Assert.Equal("ForwardBase", statePass.LightMode);
    }

    [Fact]
    public void RenderState_DecodesConservativeExplicitStencilOverridesMrtBlends_AndInstancingCompatibility()
    {
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var state = CreateDefaultShaderState();
        state.conservative = new SerializedShaderFloatValue { val = 1f };
        state.stencilRef = new SerializedShaderFloatValue { val = 7f };
        state.stencilReadMask = new SerializedShaderFloatValue { val = 255f };
        state.stencilWriteMask = new SerializedShaderFloatValue { val = 15f };
        state.stencilOp.comp = new SerializedShaderFloatValue { val = 3f, name = "<noninit>" };
        state.stencilOp.pass = new SerializedShaderFloatValue { val = 2f, name = "<noninit>" };
        state.stencilOp.fail = new SerializedShaderFloatValue { val = 2f, name = "<noninit>" };
        state.stencilOp.zFail = new SerializedShaderFloatValue { val = 2f, name = "<noninit>" };
        state.stencilOpFront.comp = new SerializedShaderFloatValue { val = 8f };
        state.stencilOpFront.pass = new SerializedShaderFloatValue { val = 0f };
        state.stencilOpFront.fail = new SerializedShaderFloatValue { val = 0f };
        state.stencilOpFront.zFail = new SerializedShaderFloatValue { val = 0f };
        state.stencilOpBack.comp = new SerializedShaderFloatValue { val = 8f };
        state.stencilOpBack.pass = new SerializedShaderFloatValue { val = 0f };
        state.stencilOpBack.fail = new SerializedShaderFloatValue { val = 2f };
        state.stencilOpBack.zFail = new SerializedShaderFloatValue { val = 0f };
        state.rtSeparateBlend = true;
        for (int i = 0; i < 4; i++)
        {
            state.rtBlend[i].srcBlend = new SerializedShaderFloatValue { val = 5f };
            state.rtBlend[i].destBlend = new SerializedShaderFloatValue { val = 10f };
            state.rtBlend[i].srcBlendAlpha = new SerializedShaderFloatValue { val = 1f };
            state.rtBlend[i].destBlendAlpha = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].blendOp = new SerializedShaderFloatValue { val = i };
            state.rtBlend[i].blendOpAlpha = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].colMask = new SerializedShaderFloatValue { val = 15f };
        }

        var decoded = SerializedShaderPreviewState.ReadPassState(state, values, colorTargetCount: 4);
        Assert.True(decoded.Conservative);
        Assert.NotNull(decoded.Stencil);
        Assert.Equal(ShaderPreviewDepth.Always, decoded.Stencil!.Front.Function);
        Assert.Equal(ShaderPreviewStencilOp.Keep, decoded.Stencil.Front.Pass);
        Assert.Equal(ShaderPreviewDepth.Always, decoded.Stencil.Back.Function);
        Assert.Equal(ShaderPreviewStencilOp.Keep, decoded.Stencil.Back.Pass);
        Assert.NotNull(decoded.ColorTargetBlends);
        Assert.Equal(4, decoded.ColorTargetBlends!.Count);
        Assert.Equal(ShaderPreviewBlendOp.Add, decoded.ColorTargetBlends[0].Operation);
        Assert.Equal(ShaderPreviewBlendOp.Sub, decoded.ColorTargetBlends[1].Operation);
        Assert.Equal(ShaderPreviewBlendOp.RevSub, decoded.ColorTargetBlends[2].Operation);
        Assert.Equal(ShaderPreviewBlendOp.Min, decoded.ColorTargetBlends[3].Operation);

        var nonConservative = decoded with { Conservative = false };
        Assert.NotEqual(decoded, nonConservative);
        Assert.NotEqual(decoded.GetHashCode(), nonConservative.GetHashCode());

        var dummyStage = new ShaderPreviewStage([1, 2, 3, 4], [], []);
        var basePass = new LegacyShaderPreviewPass("S", "P", "UniversalGBuffer", [], decoded, dummyStage, dummyStage);
        var identicalPass = basePass with { Keywords = ["INSTANCING_ON"], State = decoded with { } };
        var diffOp = basePass with { State = decoded with { Operation = ShaderPreviewBlendOp.Max } };
        var diffAlphaOp = basePass with { State = decoded with { AlphaOperation = ShaderPreviewBlendOp.RevSub } };
        var diffCons = basePass with { State = nonConservative };
        var modifiedTargets = decoded.ColorTargetBlends.ToArray();
        modifiedTargets[2] = modifiedTargets[2] with { ColorMask = 7 };
        var diffMrt = basePass with { State = decoded with { ColorTargetBlends = modifiedTargets } };

        Assert.True(InstancedVariantSelector.AreInstancedPassStatesCompatible(basePass, identicalPass));
        Assert.False(InstancedVariantSelector.AreInstancedPassStatesCompatible(basePass, diffOp));
        Assert.False(InstancedVariantSelector.AreInstancedPassStatesCompatible(basePass, diffAlphaOp));
        Assert.False(InstancedVariantSelector.AreInstancedPassStatesCompatible(basePass, diffCons));
        Assert.False(InstancedVariantSelector.AreInstancedPassStatesCompatible(basePass, diffMrt));
    }

    [Fact]
    public void ShaderRequirementsDecoder_RanksModelsAndDecodesFlags_WhileSameSmDistinctBlobsStayAmbiguous()
    {
        Assert.Equal(60, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.DX12VertexSM60));
        Assert.Equal(50, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.DX11VertexSM50));
        Assert.Equal(40, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.DX11VertexSM40));
        Assert.Equal(43, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.GLCore43));
        Assert.Equal(32, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.GLCore32));
        Assert.Equal(30, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.GLES3));
        Assert.Equal(20, ShaderRequirementsDecoder.GetShaderModelRank(ShaderGpuProgramType.DX9VertexSM20));
        Assert.Equal("SM 6.0", ShaderRequirementsDecoder.FormatShaderModel(ShaderGpuProgramType.DX12PixelSM60));
        Assert.Equal("SM 5.0", ShaderRequirementsDecoder.FormatShaderModel(ShaderGpuProgramType.DX11VertexSM50));
        Assert.Equal("SM 4.0", ShaderRequirementsDecoder.FormatShaderModel(ShaderGpuProgramType.DX11VertexSM40));
        Assert.Equal("GLES 3.0", ShaderRequirementsDecoder.FormatShaderModel(ShaderGpuProgramType.GLES3));

        Assert.Equal("SM 2.0", ShaderRequirementsDecoder.FormatMinimumShaderModelFromRequirements(0));
        Assert.Equal("SM 4.0", ShaderRequirementsDecoder.FormatMinimumShaderModelFromRequirements(1L << 5));
        Assert.Equal("SM 5.0", ShaderRequirementsDecoder.FormatMinimumShaderModelFromRequirements(1L << 14));
        Assert.Equal("SM 6.0", ShaderRequirementsDecoder.FormatMinimumShaderModelFromRequirements(1L << 22));
        var flags = ShaderRequirementsDecoder.DecodeFeatureFlags((1L << 5) | (1L << 11) | (1L << 22) | (1L << 23));
        Assert.Contains("instancing", flags);
        Assert.Contains("cubearray", flags);
        Assert.Contains("waveops", flags);
        Assert.Contains("int64", flags);

        var smTieBreakShader = BuildSyntheticSmTieBreakShader(
            [
                (0u, ShaderGpuProgramType.DX11VertexSM50, 1L << 5),
                (1u, ShaderGpuProgramType.DX11VertexSM40, 1L << 22)
            ],
            pixelProgramType: ShaderGpuProgramType.DX11PixelSM40,
            pixelBlobIndex: 2u,
            blobTypes:
            [
                ShaderGpuProgramType.DX11VertexSM50,
                ShaderGpuProgramType.DX11VertexSM40,
                ShaderGpuProgramType.DX11PixelSM40
            ]);
        var smReader = ShaderPreviewReader.Read(smTieBreakShader);
        var smPass = smReader.SubShaders[0].Passes[0];
        var chosen = smReader.PreparePass(smReader.SubShaders[0], smPass, new HashSet<string>(StringComparer.Ordinal), smReader.Values);
        Assert.Equal(50, chosen.Vertex.ShaderModel);
        Assert.Equal(ShaderGpuProgramType.DX11VertexSM50, chosen.Vertex.GpuProgramType);

        var ambiguousShader = BuildSyntheticSmTieBreakShader(
            [
                (0u, ShaderGpuProgramType.DX11VertexSM50, 1L << 5),
                (1u, ShaderGpuProgramType.DX11VertexSM50, 1L << 22)
            ],
            pixelProgramType: ShaderGpuProgramType.DX11PixelSM40,
            pixelBlobIndex: 2u,
            blobTypes:
            [
                ShaderGpuProgramType.DX11VertexSM50,
                ShaderGpuProgramType.DX11VertexSM50,
                ShaderGpuProgramType.DX11PixelSM40
            ]);
        var ambReader = ShaderPreviewReader.Read(ambiguousShader);
        var ambPass = ambReader.SubShaders[0].Passes[0];
        var ex = Assert.Throws<NotSupportedException>(() =>
            ambReader.PreparePass(ambReader.SubShaders[0], ambPass, new HashSet<string>(StringComparer.Ordinal), ambReader.Values));
        Assert.Contains("ambiguous", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeShaderInspector_WgslRawAndGwcs6And16Byte_VulkanSetGlslAtomicAndViewModel()
    {
        const string wgslSource = """
            // Padding comment to exceed legacy short attribute regex gap between group and binding declarations
            @binding(2)
            /* block comment pushing binding and group well past 160 characters ............................................................................................................ */
            @group(1)
            var<storage, read_write> outBuf: array<u32>;
            @group(2) @binding(0)
            var<uniform> params: vec4<f32>;

            @compute @workgroup_size(8, 4, 1)
            fn CSMain(@builtin(global_invocation_id) id: vec3<u32>) {
                outBuf[id.x] = u32(params.x);
            }

            @compute @workgroup_size(4, 2, 2)
            fn CSAlt(@builtin(global_invocation_id) id: vec3<u32>) {
                outBuf[id.x] = id.x;
            }
            """;

        byte[] rawWgslBytes = Encoding.UTF8.GetBytes(wgslSource);
        byte[] gwcs6 = BuildGwcsContainer(extendedHeader: false, [(0x00020002u, 0u, "r32uint")], wgslSource);
        byte[] gwcs16 = BuildGwcsContainer(extendedHeader: true, [(0x00020002u, 0u, "rgba16float")], wgslSource);

        Assert.True(ComputeShaderInspector.TryExtractGwcsWgsl(gwcs6, out var entries6, out string extracted6));
        Assert.Single(entries6);
        Assert.Equal("r32uint", entries6[0].FormatName);
        Assert.Contains("CSMain", extracted6, StringComparison.Ordinal);

        Assert.True(ComputeShaderInspector.TryExtractGwcsWgsl(gwcs16, out var entries16, out string extracted16));
        Assert.Single(entries16);
        Assert.Equal("rgba16float", entries16[0].FormatName);
        Assert.Contains("CSAlt", extracted16, StringComparison.Ordinal);

        uint vkEncodedSetAndSlot = (2u << 16) | 5u;
        var decodedVk = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.Vulkan, unchecked((int)vkEncodedSetAndSlot));
        Assert.Equal(2, decodedVk.DescriptorSet);
        Assert.Equal(5, decodedVk.Slot);

        const string glslAtomicSource = """
            #version 430 core
            layout(local_size_x = 8, local_size_y = 1, local_size_z = 1) in;
            layout(binding = 5, offset = 0) uniform atomic_uint gCounter;
            void main() { atomicCounterIncrement(gCounter); }
            """;

        byte[] payload = BuildComputeVariantsPayload(
            is6000_3OrUp: true,
            variants:
            [
                new ComputeVariantDef(
                    ComputeShaderRenderer.WebGpu,
                    0,
                    [
                        new ComputeParentDef(
                            "CSMain",
                            [
                                new ComputeKernelDef("KW_ALT", [0u], [], [], rawWgslBytes, [8u, 4u, 1u], 0x4001L),
                                new ComputeKernelDef(string.Empty, [0u], [], [], gwcs16, [8u, 4u, 1u], 0x4001L)
                            ],
                            [("KW_ALT", 0u), (string.Empty, 1u)])
                    ]),
                new ComputeVariantDef(
                    ComputeShaderRenderer.OpenGLCore,
                    43,
                    [
                        new ComputeParentDef(
                            "CSAtomic",
                            [
                                new ComputeKernelDef(string.Empty, [0u], [], [], Encoding.UTF8.GetBytes(glslAtomicSource), [8u, 1u, 1u], 0x4001L)
                            ],
                            [(string.Empty, 0u)])
                    ]),
                new ComputeVariantDef(
                    ComputeShaderRenderer.Vulkan,
                    50,
                    [
                        new ComputeParentDef(
                            "CSVkSet",
                            [
                                new ComputeKernelDef(
                                    string.Empty,
                                    [0u],
                                    [new ComputeResourceDef("Params", unchecked((int)vkEncodedSetAndSlot), -1, -1, 0)],
                                    [],
                                    gwcs6,
                                    [8u, 4u, 1u],
                                    0x4001L)
                            ],
                            [(string.Empty, 0u)])
                    ])
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 5, 10, 1], "MultiFormatCompute");
        Assert.True(report.Success);

        var rawKernel = report.Variants[0].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.Wgsl, rawKernel.BytecodeFormat);
        var rawDisasm = ComputeShaderInspector.DisassembleKernel(rawKernel);
        Assert.True(rawDisasm.Success);
        Assert.Contains("@compute", rawDisasm.Text, StringComparison.Ordinal);

        var gwcsKernel = report.Variants[0].KernelParents[0].UniqueVariants[1];
        Assert.Equal(ComputeShaderBytecodeFormat.WgslGwcs, gwcsKernel.BytecodeFormat);

        var glslKernel = report.Variants[1].KernelParents[0].UniqueVariants[0];
        Assert.Contains(glslKernel.BytecodeReflection.Resources, static r => r.Name == "gCounter" && r.BindPoint == 5);

        var vkKernel = report.Variants[2].KernelParents[0].UniqueVariants[0];
        Assert.Equal(2, vkKernel.ConstantBuffers[0].DecodedBindPoint.DescriptorSet);
        Assert.Equal(5, vkKernel.ConstantBuffers[0].DecodedBindPoint.Slot);

        var preview = SerializedComputeShaderPreview.ReadFromPayload("MultiFormatCompute", [6000, 5, 10, 1], payload, TargetGraphicsBackend.WebGPU);
        var defaultKernel = preview.GetKernel("CSMain", TargetGraphicsBackend.WebGPU);
        Assert.Empty(defaultKernel.Keywords);
        Assert.Equal(ShaderIrFormat.Wgsl, defaultKernel.IrFormat);

        Assert.Equal("WGSL", ComputeShaderPreviewViewModel.FormatBytecodeFormatLabel(ComputeShaderBytecodeFormat.Wgsl));

        var vm = new ComputeShaderPreviewViewModel();
        vm.Load(report);
        Assert.True(vm.Variants.Count >= 2);
        string firstHlsl = vm.ReconstructedHlslText;
        Assert.NotEmpty(firstHlsl);
        Assert.True(vm.IsReconstructedHlslCached);
        vm.SelectedVariant = vm.Variants[1];
        Assert.True(vm.IsReconstructedHlslCached);
        string secondHlsl = vm.ReconstructedHlslText;
        Assert.Equal(firstHlsl, secondHlsl);
        string variantSpecificHlsl = ComputeShaderExporter.ReconstructComputeShader(
            report, new ComputeShaderExportOptions { PreferredRenderer = vm.Variants[1].Variant.TargetRenderer });
        Assert.NotEmpty(variantSpecificHlsl);
    }

    [Fact]
    public void MultiIrShaderExtractor_ReflectsGlslAndWgslStagesAndMatchesWebGpuZeroConversion()
    {
        Assert.True(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.WebGPU, ShaderIrFormat.Wgsl));
        Assert.False(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.Direct3D11, ShaderIrFormat.Wgsl));

        const string glslCompute = """
            #version 450 core
            // uniform FakeComment { vec4 ignored; };
            layout(local_size_x = 16, local_size_y = 8, local_size_z = 2) in;
            layout(std140, binding = 1) uniform FrameParams {
                row_major mat4 uViewProj;
                vec4 uTint;
            };
            uniform float uScale;
            layout(std430, binding = 3) buffer OutputData { uint values[]; } outData;
            layout(rgba16f, binding = 4) uniform image2D uOutTex;
            layout(binding = 5) uniform sampler2D uAlbedo;
            in vec2 vUv;
            out vec4 oColor;
            void main() {}
            """;

        var glslStages = MultiIrShaderExtractor.ExtractGlslStages(
            Encoding.UTF8.GetBytes(glslCompute),
            ShaderGpuProgramType.GLCore43,
            ["USE_GLSL"],
            hardwareTier: 0,
            fallbackStage: ShaderStageKind.Compute);
        var glsl = Assert.Single(glslStages);
        Assert.Equal([16u, 8u, 2u], glsl.WorkgroupSize);
        Assert.Contains(glsl.Buffers, static b => b.Name == "FrameParams" && b.Parameters.Any(static p => p.Name == "uViewProj" && p.IsRowMajor));
        Assert.Contains(glsl.Buffers, static b => b.Name == "$Globals" && b.Parameters.Any(static p => p.Name == "uScale"));
        Assert.Contains(glsl.Uavs, static u => u.Name == "OutputData" && u.Slot == 3);
        Assert.Contains(glsl.Uavs, static u => u.Name == "uOutTex" && u.Slot == 4);
        Assert.Contains(glsl.Textures, static t => t.Name == "uAlbedo" && t.Slot == 5);
        Assert.Contains(glsl.StageInputs, static i => i.Name == "vUv");
        Assert.Contains(glsl.StageOutputs, static o => o.Name == "oColor");

        const string wgslCode = """
            @binding(7)
            // Spacer comment longer than 160 characters .............................................................................................................................................
            @group(2)
            var<storage, read_write> dstBuf: array<u32>;
            @group(0) @binding(1)
            var<uniform> camBuf: vec4<f32>;
            @group(1) @binding(3)
            var tex0: texture_2d<f32>;
            @group(1) @binding(4)
            var samp0: sampler;

            @vertex
            fn vs_main(@location(0) pos: vec3<f32>, @builtin(vertex_index) vid: u32) -> @builtin(position) vec4<f32> {
                return vec4<f32>(pos, 1.0);
            }

            @fragment
            fn fs_main(@location(0) uv: vec2<f32>) -> @location(0) vec4<f32> {
                return vec4<f32>(uv, 0.0, 1.0);
            }

            @compute @workgroup_size(8, 4, 2)
            fn cs_main(@builtin(global_invocation_id) gid: vec3<u32>) {
                dstBuf[gid.x] = gid.x;
            }
            """;

        var wgslStages = MultiIrShaderExtractor.ExtractWgslStages(
            Encoding.UTF8.GetBytes(wgslCode),
            ["USE_WGSL"],
            hardwareTier: 0);
        Assert.Equal(3, wgslStages.Count);

        var wgslCs = wgslStages.Single(static s => s.Stage == ShaderStageKind.Compute);
        Assert.Equal(ShaderIrFormat.Wgsl, wgslCs.Format);
        Assert.Equal([8u, 4u, 2u], wgslCs.WorkgroupSize);
        Assert.Contains(wgslCs.Uavs, static u => u.Name == "dstBuf" && u.DescriptorSet == 2 && u.Slot == 7);
        Assert.Contains(wgslCs.Buffers, static b => b.Name == "camBuf" && b.DescriptorSet == 0 && b.Slot == 1);
        Assert.Contains(wgslCs.Textures, static t => t.Name == "tex0" && t.DescriptorSet == 1 && t.Slot == 3);
        Assert.Contains(wgslCs.InlineSamplers, static s => s.Slot == 4);

        var wgslVs = wgslStages.Single(static s => s.Stage == ShaderStageKind.Vertex);
        Assert.Contains(wgslVs.StageInputs, static i => i.Name == "pos" && i.Location == 0);
        Assert.Contains(wgslVs.StageInputs, static i => i.Name == "vid" && i.BuiltIn == "vertex_index");
        Assert.Contains(wgslVs.StageOutputs, static o => o.BuiltIn == "position");
    }

    [Fact]
    public void ShaderGraphRules_InfersExpandedKeywords_And_DefaultTextureResolverReturnsNeutralPackedColors()
    {
        var allKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "_ALPHATEST_ON",
            "_SURFACE_TYPE_TRANSPARENT",
            "_ALPHAPREMULTIPLY_ON",
            "_NORMALMAP",
            "_METALLICSPECGLOSSMAP",
            "_EMISSION"
        };
        var dummyReader = new StubKeywordReader("Shader Graphs/TestSurface", allKeywords, []);
        var sub = dummyReader.SubShaders[0];
        var bumpTexEnv = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
        bumpTexEnv.m_Texture = (PPtr<Texture>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<Texture>));
        bumpTexEnv.m_Texture.m_PathID = 101;
        var metallicTexEnv = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
        metallicTexEnv.m_Texture = (PPtr<Texture>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<Texture>));
        metallicTexEnv.m_Texture.m_PathID = 102;
        var emissionTexEnv = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
        emissionTexEnv.m_Texture = (PPtr<Texture>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<Texture>));
        emissionTexEnv.m_Texture.m_PathID = 103;
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new("_BumpMap", bumpTexEnv),
                new("_MetallicGlossMap", metallicTexEnv),
                new("_EmissionMap", emissionTexEnv)
            ]
        };
        material.m_InvalidKeywords = ["_EMISSION"];
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_Surface"] = new NumericsVector4(1f, 0f, 0f, 0f),
            ["_Blend"] = new NumericsVector4(1f, 0f, 0f, 0f)
        };
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        ShaderGraphRules.InferStructuralSurfaceKeywords(dummyReader, sub, material, enabled, values);

        Assert.Contains("_SURFACE_TYPE_TRANSPARENT", enabled);
        Assert.Contains("_ALPHAPREMULTIPLY_ON", enabled);
        Assert.Contains("_NORMALMAP", enabled);
        Assert.Contains("_METALLICSPECGLOSSMAP", enabled);
        Assert.DoesNotContain("_EMISSION", enabled);

        Assert.Equal([0, 255, 0, 128], ShaderDefaultTextureResolver.ResolveNeutralUniversalFallbackColor("_MaskMap"));
        Assert.Equal([0, 0, 0, 128], ShaderDefaultTextureResolver.ResolveNeutralUniversalFallbackColor("_MetallicGlossMap"));
        Assert.Equal([0, 0, 0, 255], ShaderDefaultTextureResolver.ResolveNeutralUniversalFallbackColor("_DetailMask"));
    }

    [Fact]
    public void ExecutionModes_VariantDiagnostics_ZeroSilentFallback_And_UnlimitedOutcomeWarnings()
    {
        var tracker = new Scene3DShaderOutcomeTracker();
        for (int i = 0; i < 30; i++)
        {
            tracker.LogWarningOnce($"key-{i}", $"reason-{i}", $"warning {i}");
            tracker.LogWarningOnce($"key-{i}", $"reason-{i}", $"warning {i} duplicate");
            tracker.RecordVariantDiagnostic(new ShaderVariantDiagnosticReport(
                ShaderName: $"Shader{i}",
                SubShaderIndex: 0,
                PassName: "Forward",
                LightMode: "UniversalForward",
                ExecutionMode: (i % 4) switch
                {
                    0 => ShaderExecutionMode.OriginalNative,
                    1 => ShaderExecutionMode.CompatibleTranslation,
                    2 => ShaderExecutionMode.ApproximateInterpretation,
                    _ => ShaderExecutionMode.UnsupportedFallback
                },
                SourceIrFormat: "DXBC",
                TargetBackend: "Vulkan",
                MatchedKeywords: [],
                LocalKeywords: [],
                GlobalKeywords: [],
                DroppedKeywords: [],
                ShaderRequirements: 0,
                Platform: "D3D11",
                Incompatibilities: [new ShaderVariantIncompatibility(ShaderResourceIncompatibilityKind.MissingTextureBinding, "_MainTex", 0, 0, "PS", "missing")],
                Notes: [$"note {i}"]));
        }
        Assert.Equal(30, tracker.UniqueWarningCount);
        Assert.Equal(30, tracker.GetVariantDiagnostics().Count);

        tracker.RecordExecutionMode(ShaderExecutionMode.OriginalNative);
        tracker.RecordExecutionMode(ShaderExecutionMode.CompatibleTranslation);
        tracker.RecordExecutionMode(ShaderExecutionMode.ApproximateInterpretation);
        tracker.RecordExecutionMode(ShaderExecutionMode.UnsupportedFallback);
        Assert.Equal(1, tracker.OriginalNativeExecutionCount);
        Assert.Equal(1, tracker.CompatibleTranslationExecutionCount);
        Assert.Equal(1, tracker.ApproximateInterpretationExecutionCount);
        Assert.Equal(1, tracker.UnsupportedFallbackExecutionCount);

        var attrib = new Scene3DDrawAttribution(
            0, "Obj", 1, "Obj", "scene", 1, "Mat", 2, "scene", false, [],
            "TestShader", 3, "URP", "v0", [], [], "Forward", 0, "UniversalForward", 2000,
            ExecutionMode: ShaderExecutionMode.CompatibleTranslation,
            SourceIrFormat: "DXIL",
            TargetBackend: "Vulkan",
            FallbackReason: "translated",
            Incompatibilities: []);
        Assert.Equal(ShaderExecutionMode.CompatibleTranslation, attrib.ExecutionMode);
        Assert.Equal("DXIL", attrib.SourceIrFormat);

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Vulkan,
            "TestGpu",
            isSoftwareBackend: false,
            sceneLighting: null,
            enableShadows: false,
            enableSkybox: false,
            enableFog: false,
            unifiedMode: true,
            captureHdrPixels: false,
            realShaderDrawCount: 2,
            fallbackPbrDrawCount: 0,
            executionMode: ShaderExecutionMode.CompatibleTranslation,
            originalNativeDrawCount: 1,
            compatibleTranslationDrawCount: 1);
        Assert.Equal(ShaderExecutionMode.CompatibleTranslation, trace.ExecutionMode);
        Assert.Equal(1, trace.OriginalNativeDrawCount);
        Assert.Equal(1, trace.CompatibleTranslationDrawCount);

        var dummyFallback = new MaterialFallbackPreviewResult(
            MaterialFallbackRenderOutcomeKind.TextOnly,
            new ShaderPreviewDiagnosticInfo { ShaderName = "S" },
            InfoText: "info",
            StatusText: "fallback",
            ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
            VariantDiagnostics: tracker.GetVariantDiagnostics());
        Assert.Equal(ShaderExecutionMode.ApproximateInterpretation, dummyFallback.ExecutionMode);
        Assert.Equal(30, dummyFallback.VariantDiagnostics!.Count);

        var failingReader = new StubKeywordReader(
            "Custom/AllFail",
            new HashSet<string>(StringComparer.Ordinal) { "KW_A", "KW_B" },
            [
                new[] { "KW_A" },
                new[] { "KW_B" }
            ],
            failureFactory: kws => new NotSupportedException($"fail-for-{string.Join('+', kws)}"));
        var pairEx = Assert.Throws<NotSupportedException>(() =>
            VariantPairMatcher.PrepareUniversalPassBestMatch(
                failingReader,
                failingReader.SubShaders[0],
                failingReader.SubShaders[0].Passes[0],
                new HashSet<string>(StringComparer.Ordinal) { "KW_A", "KW_B" },
                failingReader.Values));
        Assert.Contains("fail-for-KW_A", pairEx.Message, StringComparison.Ordinal);
        Assert.Contains("fail-for-KW_B", pairEx.Message, StringComparison.Ordinal);

        var scene = new ShaderPreviewScene(
            "AnimTest", ShaderPreviewGeometry.Sphere, IsAnimated: false, [],
            NumericsVector3.Zero, [new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One)],
            new Dictionary<string, NumericsVector4>(), new Dictionary<string, ShaderPreviewTexture>(),
            [], BuiltInLightingPass.None, null, new HashSet<string>())
        {
            ExecutionMode = ShaderExecutionMode.CompatibleTranslation,
            FallbackReason = "translated-ir"
        };
        Assert.Equal(ShaderExecutionMode.CompatibleTranslation, scene.ExecutionMode);
        Assert.Equal("translated-ir", scene.FallbackReason);

        var glslTimeSource = Encoding.UTF8.GetBytes("uniform vec4 _LastTimeParameters; void main() { float t = _LastTimeParameters.x; }");
        var glslUnusedBoilerplate = Encoding.UTF8.GetBytes("layout(std140) uniform UnityPerFrame { vec4 _LastTimeParameters; }; void main() {}");
        var wgslTimeSource = Encoding.UTF8.GetBytes("@fragment fn main() -> vec4<f32> { return _Time; }");
        byte[] dxilMagic = [0x44, 0x58, 0x42, 0x43, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 48, 0, 0, 0, 1, 0, 0, 0, 36, 0, 0, 0, 0x44, 0x58, 0x49, 0x4C, 8, 0, 0, 0, 0, 0, 0, 0];
        var spirvHeader = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(spirvHeader.AsSpan(0, 4), SpirVConstants.MagicNumber);
        var timeParam = new ShaderPreviewParameter("_LastTimeParameters", 0, 1, 4, false, 1, 0);
        var shortTimeParam = new ShaderPreviewParameter("_Time", 0, 1, 4, false, 1, 0);
        var boilerplateCb = new ShaderPreviewBuffer("UnityPerFrame", 0, 16, [timeParam]);
        var customCb = new ShaderPreviewBuffer("CustomCB", 0, 16, [shortTimeParam]);

        Assert.True(HasAnimatedStage(glslTimeSource, customCb with { Parameters = [timeParam] }));
        Assert.False(HasAnimatedStage(glslUnusedBoilerplate, boilerplateCb));
        Assert.True(HasAnimatedStage(wgslTimeSource, customCb));
        Assert.True(HasAnimatedStage(dxilMagic, customCb));
        Assert.True(HasAnimatedStage(spirvHeader, customCb));

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(FixtureUnity7000));
        var d3d12Shader = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .First(static s => s.platforms.Contains(ShaderCompilerPlatform.D3D12));
        var d3d12Scene = BytecodeExtractionStage.PrepareD3d12DxilScene(
            d3d12Shader,
            material: null,
            loadExternalSources: static (_, _) => { },
            resolveAsset: manager.ResolveHandle,
            cancellationToken: CancellationToken.None,
            lights: null,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ProjectLinearColorSpace = true });
        Assert.Equal(ShaderExecutionMode.CompatibleTranslation, d3d12Scene.ExecutionMode);
        Assert.True(d3d12Scene.LinearColorSpace);
        Assert.NotEmpty(d3d12Scene.VariantDiagnostics);
        Assert.All(d3d12Scene.VariantDiagnostics, static r => Assert.Equal(ShaderExecutionMode.CompatibleTranslation, r.ExecutionMode));

        var tex3dKernel = new ShaderPreviewComputeKernel(
            "Cs3d", "main", new ShaderPreviewStage([], [], []), 1, 1, 1,
            [new ShaderPreviewComputeOutput("Out3D", 0, ShaderPreviewTextureDimension.Texture3D)]);
        var dispatch3d = new ShaderPreviewDispatch(tex3dKernel, 1, 1, 1);
        var ex3d = Assert.Throws<NotSupportedException>(() =>
            ComputeShaderRules.ValidateDispatch(dispatch3d, static (_, _) => { }, new HashSet<ShaderPreviewRenderTarget>(), new HashSet<ShaderPreviewComputeBuffer>(), 1024));
        Assert.Contains("unsupported texture dimension", ex3d.Message, StringComparison.OrdinalIgnoreCase);

        var tex2dTarget = new ShaderPreviewRenderTarget("Out2D", 64) { Height = 32, MipLevels = 4, ArraySize = 2, UnorderedAccess = true };
        var tex2dKernel = new ShaderPreviewComputeKernel(
            "Cs2d", "main", new ShaderPreviewStage([], [], []), 1, 1, 1,
            [new ShaderPreviewComputeOutput("Out2D", 0, ShaderPreviewTextureDimension.Texture2DArray)]);
        var dispatch2d = new ShaderPreviewDispatch(tex2dKernel, 1, 1, 1)
        {
            TextureOutputs = new Dictionary<string, ShaderPreviewRenderTarget>(StringComparer.Ordinal) { ["Out2D"] = tex2dTarget }
        };
        Assert.True(ComputeShaderRules.ValidateDispatch(dispatch2d, static (_, _) => { }, new HashSet<ShaderPreviewRenderTarget>(), new HashSet<ShaderPreviewComputeBuffer>(), 0));
    }

    [Fact]
    public async Task Caches_And_VulkanComputeBarrierPlanner_PreserveCoalescingFingerprintsMultiSemaphoreAndZeroAllocReuse()
    {
        var sfCache = new SingleFlightCache<string, int>();
        int factoryRuns = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            sfCache.GetOrAdd("shared", _ => Interlocked.Increment(ref factoryRuns) + 41))));
        Assert.All(results, static v => Assert.Equal(42, v));
        Assert.Equal(1, factoryRuns);

        var sceneCache = new ShaderPreviewSceneCache(maxReaderEntries: 4, maxTextureEntries: 4, maxTextureBytes: 1024 * 1024);
        var texKey = new ShaderPreviewSceneCache.TextureCacheKey("a#1", 1, true);
        int texBuilds = 0;
        var tex = new ShaderPreviewTexture(4, 4, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[64], 1, 0, 1, 0f);
        Assert.Same(tex, sceneCache.GetOrAddTexture(texKey, () => { texBuilds++; return tex; }));
        Assert.Same(tex, sceneCache.GetOrAddTexture(texKey, () => { texBuilds++; return tex; }));
        Assert.Equal(1, texBuilds);

        var profileA = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = false, SupportsShaderOutputViewportIndex = false };
        var profileB = profileA with { SupportsShaderOutputViewportIndex = true };
        Assert.NotEqual(profileA, profileB);
        Assert.NotEqual(profileA.GetHashCode(), profileB.GetHashCode());

        using var hub = new ShaderArtifactShareHub(new ShaderDiskCacheOptions(Enabled: false));
        var translator = new VulkanShaderTranslator(profileA, hub);
        byte[] dummySpv = BuildMinimalValidSpirV();
        var rSpv = translator.ResolveStage(dummySpv, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Compute, "main", profileA);
        Assert.False(rSpv.WasTranslated);
        Assert.Equal(1L, translator.NativeSpirVCount);

        byte[] space1Dxil = LoadEmbeddedSpace1Dxil();
        var r1 = translator.ResolveStage(space1Dxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Compute, "main", profileA);
        var r2 = translator.ResolveStage(space1Dxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Compute, "main", profileA);
        Assert.False(r1.FromCache);
        Assert.True(r2.FromCache);
        Assert.Equal(1L, translator.CacheHitCount);

        var dedicatedTopo = new VulkanComputeQueueTopology(
            GraphicsQueueFamilyIndex: 0u,
            DedicatedComputeQueueFamilyIndex: 1u,
            HasAsyncComputeQueueOnDevice: true,
            TotalQueueFamilies: 2u,
            ComputeCapableQueueCount: 2u);
        var bufDesc = new RenderGraphBufferDesc(256, 4);
        var reusablePlan = new VulkanAsyncComputeSubmissionPlan();

        using var mockDevice = new NoOpPreviewDevice();
        using var graph = new Scene3DRenderGraph(mockDevice);
        graph.ConfigureVulkanQueueTopology(dedicatedTopo);

        void ExecuteDiamondGraph()
        {
            graph.BeginFrame();
            var bA = graph.CreateTransientBuffer("A", bufDesc);
            var bB = graph.CreateTransientBuffer("B", bufDesc);
            var bC = graph.CreateTransientBuffer("C", bufDesc);
            var bD = graph.CreateTransientBuffer("D", bufDesc);

            graph.AddGraphicsPass("GfxProducer1", [Scene3DGraphResourceAccess.FromBuffer(bA, Scene3DRenderGraphAccess.Write)], null);
            graph.AddComputePass("AsyncC1",
            [
                Scene3DGraphResourceAccess.FromBuffer(bA, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromBuffer(bB, Scene3DRenderGraphAccess.Write)
            ], null, enableAsyncCompute: true);
            graph.AddGraphicsPass("GfxProducer2", [Scene3DGraphResourceAccess.FromBuffer(bC, Scene3DRenderGraphAccess.Write)], null);
            graph.AddComputePass("AsyncFanIn",
            [
                Scene3DGraphResourceAccess.FromBuffer(bB, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromBuffer(bC, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromBuffer(bD, Scene3DRenderGraphAccess.Write)
            ], null, enableAsyncCompute: true);
            graph.AddGraphicsPass("GfxConsumer", [Scene3DGraphResourceAccess.FromBuffer(bD, Scene3DRenderGraphAccess.Read)], null);

            graph.Compile();
            VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, dedicatedTopo, reusablePlan);
        }

        ExecuteDiamondGraph();
        Assert.True(reusablePlan.UsesAsyncComputeQueue);
        Assert.True(reusablePlan.QueueBatches.Count >= 3);
        Assert.True(reusablePlan.BatchWaitSemaphoreCount >= 2);
        Assert.True(reusablePlan.BatchSignalSemaphoreCount >= 2);
        for (int i = 0; i < reusablePlan.QueueBatches.Count; i++)
        {
            var waits = reusablePlan.GetBatchWaitSemaphores(i);
            var signals = reusablePlan.GetBatchSignalSemaphores(i);
            Assert.Equal(reusablePlan.QueueBatches[i].WaitSemaphoreCount, waits.Length);
            Assert.Equal(reusablePlan.QueueBatches[i].SignalSemaphoreCount, signals.Length);
        }

        reusablePlan.Reset(dedicatedTopo, false, false, false);
        reusablePlan.AppendOrMergeBatchWaitSemaphore(0, 7, VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT);
        reusablePlan.AppendOrMergeBatchWaitSemaphore(0, 7, VulkanApi.VK_PIPELINE_STAGE_TRANSFER_BIT);
        reusablePlan.AppendOrMergeBatchWaitSemaphore(0, 9, VulkanApi.VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT);
        reusablePlan.AppendUniqueBatchSignalSemaphore(0, 3);
        reusablePlan.AppendUniqueBatchSignalSemaphore(0, 3);
        reusablePlan.AppendUniqueBatchSignalSemaphore(0, 5);
        reusablePlan.AddQueueBatch(new VulkanPlannedQueueBatch(0, true, 1u, 0, 0, 1, 7, 0u, 3, 0, 2, 0, 2));
        var mergedWaits = reusablePlan.GetBatchWaitSemaphores(0);
        Assert.Equal(2, mergedWaits.Length);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VulkanApi.VK_PIPELINE_STAGE_TRANSFER_BIT, mergedWaits[0].WaitDstStageMask);
        Assert.Equal(2, reusablePlan.GetBatchSignalSemaphores(0).Length);

        ExecuteDiamondGraph();
        ExecuteDiamondGraph();
        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, dedicatedTopo, reusablePlan);
        long afterBytes = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, afterBytes - beforeBytes);
    }

    private static bool HasAnimatedStage(byte[] bytecode, ShaderPreviewBuffer buffer)
    {
        var stage = new ShaderPreviewStage(bytecode, [buffer], []);
        var draw = new ShaderPreviewDraw(
            new LegacyShaderPreviewPass("S", "P", "Always", [], new ShaderPreviewState(), stage, stage),
            new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
        return CompatibilityAndFallbackStage.HasAnimatedOperationsCached([draw]);
    }

    private static SerializedShaderState CreateDefaultShaderState()
    {
        var state = new SerializedShaderState
        {
            culling = new SerializedShaderFloatValue { val = 2f },
            zTest = new SerializedShaderFloatValue { val = 4f },
            zWrite = new SerializedShaderFloatValue { val = 1f },
            alphaToMask = new SerializedShaderFloatValue { val = 0f },
            offsetFactor = new SerializedShaderFloatValue { val = 0f },
            offsetUnits = new SerializedShaderFloatValue { val = 0f },
            stencilRef = new SerializedShaderFloatValue { val = 0f },
            stencilReadMask = new SerializedShaderFloatValue { val = 255f },
            stencilWriteMask = new SerializedShaderFloatValue { val = 255f }
        };
        for (int i = 0; i < 8; i++)
        {
            state.rtBlend[i].srcBlend = new SerializedShaderFloatValue { val = 1f };
            state.rtBlend[i].destBlend = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].srcBlendAlpha = new SerializedShaderFloatValue { val = 1f };
            state.rtBlend[i].destBlendAlpha = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].blendOp = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].blendOpAlpha = new SerializedShaderFloatValue { val = 0f };
            state.rtBlend[i].colMask = new SerializedShaderFloatValue { val = 15f };
        }
        return state;
    }

    private static Shader BuildTagTestShader(
        KeyValuePair<string, string>[] subTags,
        KeyValuePair<string, string>[] passTags,
        KeyValuePair<string, string>[] stateTags)
    {
        var state = CreateDefaultShaderState();
        state.m_Tags = new SerializedTagMap { tags = stateTags };
        var pass = new SerializedPass
        {
            m_Name = "TagPass",
            m_Type = PassType.Normal,
            m_Tags = new SerializedTagMap { tags = passTags },
            m_State = state
        };
        var sub = new SerializedSubShader
        {
            m_Tags = new SerializedTagMap { tags = subTags },
            m_Passes = [pass]
        };
        var tagShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        tagShader.version = [2022, 3, 0, 1];
        tagShader.platforms = [ShaderCompilerPlatform.D3D11];
        tagShader.m_ParsedForm = new SerializedShader
        {
            m_Name = "Test/Tags",
            m_SubShaders = [sub],
            m_PropInfo = new SerializedProperties()
        };
        return tagShader;
    }

    private static Shader BuildSyntheticSmTieBreakShader(
        (uint BlobIndex, ShaderGpuProgramType ProgramType, long Requirements)[] vertexSubPrograms,
        ShaderGpuProgramType pixelProgramType,
        uint pixelBlobIndex,
        ShaderGpuProgramType[] blobTypes)
    {
        byte[] rawBlob;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(blobTypes.Length);
            long tablePos = ms.Position;
            for (int i = 0; i < blobTypes.Length; i++)
            {
                bw.Write(0);
                bw.Write(0);
            }

            var offsets = new int[blobTypes.Length];
            var lengths = new int[blobTypes.Length];
            for (int i = 0; i < blobTypes.Length; i++)
            {
                offsets[i] = (int)ms.Position;
                bw.Write(201806140);
                bw.Write((int)blobTypes[i]);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                uint versionWord = blobTypes[i] switch
                {
                    ShaderGpuProgramType.DX11VertexSM50 => 0x00010050u,
                    ShaderGpuProgramType.DX11VertexSM40 => 0x00010040u,
                    _ => 0x00000040u
                };
                const int dxbcSize = 56;
                byte[] programCode = new byte[6 + dxbcSize];
                programCode[0] = 1;
                "DXBC"u8.CopyTo(programCode.AsSpan(6));
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 20, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 24, 4), dxbcSize);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 28, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 32, 4), 36u);
                "SHEX"u8.CopyTo(programCode.AsSpan(6 + 36));
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 40, 4), 12u);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 44, 4), versionWord);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 48, 4), 3u);
                BinaryPrimitives.WriteUInt32LittleEndian(programCode.AsSpan(6 + 52, 4), 0x0100003Eu);
                bw.Write(programCode.Length);
                bw.Write(programCode);
                Align4(bw);
                lengths[i] = (int)ms.Position - offsets[i];
            }

            ms.Position = tablePos;
            for (int i = 0; i < blobTypes.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(lengths[i]);
            }
            rawBlob = ms.ToArray();
        }

        byte[] compressedBuffer = new byte[LZ4Codec.MaximumOutputSize(rawBlob.Length)];
        int compressedLen = LZ4Codec.Encode(rawBlob, 0, rawBlob.Length, compressedBuffer, 0, compressedBuffer.Length, LZ4Level.L00_FAST);
        byte[] compressedBlob = compressedBuffer.AsSpan(0, compressedLen).ToArray();

        var vsPrograms = vertexSubPrograms.Select(static v => new SerializedSubProgram
        {
            m_BlobIndex = v.BlobIndex,
            m_Channels = new ParserBindChannels(),
            m_KeywordIndices = [],
            m_GlobalKeywordIndices = [],
            m_LocalKeywordIndices = [],
            m_ShaderHardwareTier = 0,
            m_GpuProgramType = v.ProgramType,
            m_ShaderRequirements = v.Requirements
        }).ToArray();

        var psProgram = new SerializedSubProgram
        {
            m_BlobIndex = pixelBlobIndex,
            m_Channels = new ParserBindChannels(),
            m_KeywordIndices = [],
            m_GlobalKeywordIndices = [],
            m_LocalKeywordIndices = [],
            m_ShaderHardwareTier = 0,
            m_GpuProgramType = pixelProgramType
        };

        var pass = new SerializedPass
        {
            m_Name = "Main",
            m_Type = PassType.Normal,
            m_State = CreateDefaultShaderState(),
            m_Tags = new SerializedTagMap(),
            progVertex = new SerializedProgram { m_SubPrograms = vsPrograms },
            progFragment = new SerializedProgram { m_SubPrograms = [psProgram] }
        };
        var sub = new SerializedSubShader
        {
            m_Passes = [pass],
            m_Tags = new SerializedTagMap()
        };

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2019, 1, 0, 1];
        shader.platforms = [ShaderCompilerPlatform.D3D11];
        shader.offsets = [[0u]];
        shader.compressedLengths = [[(uint)compressedBlob.Length]];
        shader.decompressedLengths = [[(uint)rawBlob.Length]];
        shader.compressedBlob = compressedBlob;
        shader.stageCounts = [1u];
        shader.m_ParsedForm = new SerializedShader
        {
            m_Name = "Test/TieBreak",
            m_PropInfo = new SerializedProperties(),
            m_KeywordNames = [],
            m_KeywordFlags = [],
            m_SubShaders = [sub]
        };
        return shader;
    }

    private sealed class StubKeywordReader : ShaderPreviewReader
    {
        private readonly string _name;
        private readonly ShaderPreviewSubShader[] _subShaders;
        private readonly string[][] _variantKeywords;
        private readonly Func<IReadOnlySet<string>, Exception>? _failureFactory;

        public StubKeywordReader(
            string name,
            HashSet<string> declared,
            string[][] variantKeywords,
            Func<IReadOnlySet<string>, Exception>? failureFactory = null)
        {
            _name = name;
            _variantKeywords = variantKeywords.Length == 0 ? [declared.ToArray()] : variantKeywords;
            _failureFactory = failureFactory;
            var pass = new ShaderPreviewPassDefinition(PassType.Normal, "Main", "UniversalForward", string.Empty, [0], [0]);
            _subShaders = [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), string.Empty, [pass])];
        }

        public override string Name => _name;
        public override IReadOnlyDictionary<string, NumericsVector4> Values { get; } = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => _subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            kind is ShaderPreviewProgramKind.Vertex or ShaderPreviewProgramKind.Pixel ? _variantKeywords : [];

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values)
        {
            if (_failureFactory != null)
            {
                throw _failureFactory(enabledKeywords);
            }
            var st = new ShaderPreviewStage([], [], []);
            return new LegacyShaderPreviewPass(_name, pass.Name, pass.LightMode, enabledKeywords.ToArray(), new ShaderPreviewState(), st, st);
        }
    }

    private sealed class NoOpPreviewDevice : IShaderPreviewDevice
    {
        public string BackendName => "NoOp";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Vulkan;
        public PreviewDeviceCapabilities Capabilities { get; } = new(
            SupportsCompute: true, SupportsAppendBuffer: true, SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true, SupportsS3tc: true, SupportsRgtc: true, SupportsBptc: true,
            MaxMsaaSamples: 4, IsSoftwareRenderer: false, SupportsNativeSpirV: true, SupportsSeparateSamplers: true);
        public IDisposable EnterContextScope() => NoOpScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => default;
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => default;
        public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) { }
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => default;
        public void DestroyAppendBuffer(GpuAppendBufferHandle buffer) { }
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => default;
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => default;
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => default;
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => default;
        public void DestroyComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset) { }
        public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) { }
        public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => [];
        public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) { }
        public void Dispose() { }
        private sealed class NoOpScope : IDisposable { public static readonly NoOpScope Instance = new(); public void Dispose() { } }
    }

    private readonly record struct ComputeResourceDef(string Name, int BindPoint, int Secondary, int TexDim, int ResType);
    private readonly record struct ComputeKernelDef(string CacheKey, uint[] CbIndices, ComputeResourceDef[] Cbs, ComputeResourceDef[] OutBuffers, byte[] Code, uint[] Threads, long Requirements);
    private readonly record struct ComputeParentDef(string Name, ComputeKernelDef[] UniqueVariants, (string Key, uint Idx)[] Aliases);
    private readonly record struct ComputeVariantDef(ComputeShaderRenderer Renderer, int TargetLevel, ComputeParentDef[] Parents);

    private static byte[] BuildGwcsContainer(bool extendedHeader, (uint EncodedBind, uint WgslOffset, string Format)[] entries, string wgslSource)
    {
        int headerBytes = extendedHeader ? 16 : 6;
        byte[] wgslBytes = Encoding.UTF8.GetBytes(wgslSource);
        byte[] result = new byte[headerBytes + entries.Length * 40 + wgslBytes.Length];
        "GWCS"u8.CopyTo(result);
        result[4] = 1;
        result[5] = (byte)entries.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            int off = headerBytes + i * 40;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off), entries[i].EncodedBind);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 4), entries[i].WgslOffset);
            Encoding.ASCII.GetBytes(entries[i].Format).CopyTo(result, off + 8);
        }
        wgslBytes.CopyTo(result, headerBytes + entries.Length * 40);
        return result;
    }

    private static byte[] BuildComputeVariantsPayload(bool is6000_3OrUp, ComputeVariantDef[] variants)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(variants.Length);
        foreach (var v in variants)
        {
            bw.Write((int)v.Renderer);
            bw.Write(v.TargetLevel);
            bw.Write(v.Parents.Length);
            foreach (var p in v.Parents)
            {
                WriteAlignedString(bw, p.Name);
                bw.Write(p.UniqueVariants.Length);
                foreach (var uv in p.UniqueVariants)
                {
                    bw.Write(uv.CbIndices.Length);
                    foreach (uint ci in uv.CbIndices) bw.Write(ci);
                    WriteResources(bw, uv.Cbs, is6000_3OrUp);
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);
                    WriteResources(bw, uv.OutBuffers, is6000_3OrUp);
                    bw.Write(uv.Code.Length);
                    bw.Write(uv.Code);
                    Align4(bw);
                    bw.Write(uv.Threads.Length);
                    foreach (uint t in uv.Threads) bw.Write(t);
                    bw.Write(uv.Requirements);
                }
                bw.Write(p.Aliases.Length);
                foreach (var (key, idx) in p.Aliases)
                {
                    WriteAlignedString(bw, key);
                    bw.Write(idx);
                }
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
            }
            bw.Write(0);
            bw.Write(true);
            Align4(bw);
        }
        return ms.ToArray();
    }

    private static void WriteResources(BinaryWriter bw, ComputeResourceDef[] items, bool is6000_3OrUp)
    {
        bw.Write(items.Length);
        foreach (var r in items)
        {
            WriteAlignedString(bw, r.Name);
            WriteAlignedString(bw, string.Empty);
            bw.Write(r.BindPoint);
            bw.Write(r.Secondary);
            bw.Write(r.TexDim);
            if (is6000_3OrUp) bw.Write(r.ResType);
        }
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
        long rem = bw.BaseStream.Position & 3;
        if (rem != 0)
        {
            for (int i = 0; i < 4 - rem; i++) bw.Write((byte)0);
        }
    }

    private static byte[] LoadEmbeddedSpace1Dxil()
    {
        var field = typeof(DxilSm6AndUnity7000ShaderTests).GetField("Space1GzipBase64", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        string b64 = Assert.IsType<string>(field!.GetValue(null));
        using var input = new MemoryStream(Convert.FromBase64String(b64), writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] BuildMinimalValidSpirV()
    {
        uint[] words =
        [
            SpirVConstants.MagicNumber,
            SpirVConstants.Version13,
            0u, 8u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 4u, 0x6E69616Du, 0u,
            (6u << 16) | SpirVOp.ExecutionMode, 4u, SpirVExecutionMode.LocalSize, 1u, 1u, 1u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 4u, 0u, 2u,
            (2u << 16) | SpirVOp.Label, 5u,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.FunctionEnd
        ];
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), words[i]);
        }
        return bytes;
    }
}
