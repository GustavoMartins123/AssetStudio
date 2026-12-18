#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ComputeShaderCoreAndDisassemblyTests
{
    // =========================================================================
    // 1. Core ComputeShader Type & AssetsManager Registration
    // =========================================================================

    [Fact]
    public void AssetsManager_RegistersComputeShaderAsNamedObject()
    {
        Assert.Equal(typeof(ComputeShader), AssetsManager.GetObjectRuntimeType(ClassIDType.ComputeShader));
        Assert.True(AssetsManager.IsClassIdCompatibleWith<ComputeShader>(ClassIDType.ComputeShader));
        Assert.True(AssetsManager.IsClassIdCompatibleWith<NamedObject>(ClassIDType.ComputeShader));
    }

    [Fact]
    public void ComputeShader_ReadsNameAndStreamsVariantsPayloadLazilyAfterDetach()
    {
        byte[] variantsPayload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSMain",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [],
                                    [],
                                    [],
                                    [new ResourceSpec("_Result", "", 0, -1, -1, 0)],
                                    BuildValidDxbcComputeShader(8, 8, 1),
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Scale", 0, 0, 0, 1, 1)])],
                    true)
            ]);

        var (cs, assetsFile) = CreateInMemoryComputeShaderObject(
            "StreamingTestCompute",
            [6000, 3, 1, 1],
            variantsPayload);

        using (assetsFile.reader)
        {
            Assert.Equal("StreamingTestCompute", cs.m_Name);
            Assert.Equal(1, cs.SerializedVariantCount);
            Assert.Equal(variantsPayload.LongLength, cs.VariantsPayloadLength);

            // Detaching temporary reader must still allow on-demand payload streaming via SerializedFile.reader.Clone()
            cs.DetachTemporaryReader();

            byte[] streamedBytes = cs.ReadVariantsPayload();
            Assert.Equal(variantsPayload, streamedBytes);

            int variantCountFromCallback = cs.ReadVariantsPayload((r, _) => r.ReadInt32());
            Assert.Equal(1, variantCountFromCallback);

            var report = ComputeShaderInspector.TryInspect(cs);
            Assert.True(report.Success);
            Assert.Equal("StreamingTestCompute", report.Name);
            Assert.Equal(0L, report.TrailingBytes);
            Assert.Single(report.Variants);
            Assert.Equal("CSMain", report.Variants[0].KernelParents[0].Name);
        }
    }

    [Fact]
    public void TuanjieVersionNormalization_MapsToUnity2022BaseSchema()
    {
        int[] normalized = ComputeShaderInspector.NormalizeUnityVersion([1, 2, 3, 1], isTuanjie: true, rawUnityVersion: "2022.3.2t13");
        Assert.True(normalized.Length >= 2);
        Assert.Equal(2022, normalized[0]);
        Assert.Equal(3, normalized[1]);

        Assert.True(SerializedComputeShaderPreview.SupportsVersion([1, 2, 0, 1]));

        byte[] payload2022 = SerializeModern2022Plus(
            is6000_3OrUp: false,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSTuanjie",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    BuildValidDxbcComputeShader(4, 4, 1),
                                    [4u, 4u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Time", 0, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload2022, [1, 2, 0, 1], "TuanjieCompute");
        Assert.True(report.Success);
        Assert.Equal(2022, report.EffectiveUnityVersion[0]);
        Assert.Equal(0L, report.TrailingBytes);
        Assert.Equal("CSTuanjie", report.Variants[0].KernelParents[0].Name);
    }

    // =========================================================================
    // 2. Exact Multi-Version Binary Schema Matrix (Unity 5.0 through 6000.5+)
    // =========================================================================

    [Theory]
    [InlineData(5, 0, 4, 0, false, false, false)]
    [InlineData(5, 2, 5, 1, false, false, false)]
    [InlineData(5, 3, 8, 2, false, false, true)]
    [InlineData(5, 4, 6, 2, true, true, true)]
    [InlineData(5, 6, 7, 2, true, true, true)]
    [InlineData(2017, 4, 19, 2, true, true, true)]
    [InlineData(2018, 1, 9, 3, true, true, true)]
    [InlineData(2018, 2, 20, 4, true, true, true)]
    [InlineData(2019, 4, 40, 4, true, true, true)]
    public void LegacyBinarySchemas_ParseWithZeroTrailingBytesAcrossUnity50To2019(
        int major,
        int minor,
        int patch,
        int resourceLayoutMode,
        bool hasBuiltinSamplers,
        bool hasThreadGroupSize,
        bool hasResourcesResolved)
    {
        byte[] dxbc = BuildValidDxbcComputeShader(16, 8, 1);
        byte[] payload = SerializeLegacyVariant(
            resourceLayoutMode,
            hasBuiltinSamplers,
            hasThreadGroupSize,
            hasResourcesResolved,
            dxbc);

        var report = ComputeShaderInspector.InspectBytes(payload, [major, minor, patch, 1], $"Legacy_{major}_{minor}");

        Assert.True(report.Success, string.Join("; ", report.Diagnostics.Select(static d => d.Message)));
        Assert.Equal(0L, report.TrailingBytes);
        Assert.Equal(payload.LongLength, report.BytesConsumed);
        Assert.Single(report.Variants);

        var variant = report.Variants[0];
        Assert.Equal(ComputeShaderRenderer.Direct3D11, variant.TargetRenderer);
        Assert.True(variant.ResourcesResolved);
        var kernel = variant.KernelParents[0].UniqueVariants[0];
        Assert.Equal("KEyeHistogram", kernel.KernelName);
        Assert.Equal(16u, kernel.ThreadGroupSizeX);
        Assert.Equal(8u, kernel.ThreadGroupSizeY);
        Assert.Equal(1u, kernel.ThreadGroupSizeZ);
        Assert.Equal(ComputeShaderBytecodeFormat.Dxbc, kernel.BytecodeFormat);
        Assert.Single(kernel.ConstantBuffers);
        Assert.NotNull(kernel.ConstantBuffers[0].ConstantBufferLayout);
        Assert.Equal("Params", kernel.ConstantBuffers[0].ConstantBufferLayout!.Name);
    }

    [Fact]
    public void Unity2020And2021Schemas_ParseCacheKeyCbVariantIndicesKeywordsAndRequirementsBoundary()
    {
        byte[] dxbc = BuildValidDxbcComputeShader(8, 8, 1);

        // 2020.3: cacheKey + cbVariantIndices + valid/invalidKeywords, NO requirements (int64)
        byte[] payload2020 = Serialize2020To2021(hasRequirements: false, dxbc);
        var report2020 = ComputeShaderInspector.InspectBytes(payload2020, [2020, 3, 48, 1], "Compute2020");
        Assert.True(report2020.Success);
        Assert.Equal(0L, report2020.TrailingBytes);
        var parent2020 = report2020.Variants[0].KernelParents[0];
        Assert.Equal(["USE_HDR"], parent2020.ValidKeywords);
        Assert.Equal(["LEGACY_PATH"], parent2020.InvalidKeywords);
        Assert.Equal(2, parent2020.UniqueVariants.Count);
        Assert.Equal(string.Empty, parent2020.UniqueVariants[0].CacheKey);
        Assert.Equal("USE_HDR", parent2020.UniqueVariants[1].CacheKey);
        Assert.Equal(["USE_HDR"], parent2020.UniqueVariants[1].Keywords);
        Assert.Equal(0L, parent2020.UniqueVariants[0].Requirements);

        // 2021.1 & 2021.3: adds int64 requirements after threadGroupSize
        byte[] payload2021 = Serialize2020To2021(hasRequirements: true, dxbc);
        var report2021_1 = ComputeShaderInspector.InspectBytes(payload2021, [2021, 1, 0, 1], "Compute2021_1");
        Assert.True(report2021_1.Success);
        Assert.Equal(0L, report2021_1.TrailingBytes);
        Assert.Equal(0x4001L, report2021_1.Variants[0].KernelParents[0].UniqueVariants[0].Requirements);

        var report2021_3 = ComputeShaderInspector.InspectBytes(payload2021, [2021, 3, 35, 1], "Compute2021_3");
        Assert.True(report2021_3.Success);
        Assert.Equal(0L, report2021_3.TrailingBytes);
        Assert.Equal(0x4001L, report2021_3.Variants[0].KernelParents[0].UniqueVariants[1].Requirements);
    }

    [Fact]
    public void DuplicateConstantBufferNames_ResolvedAccuratelyViaCbVariantIndicesAndPreservesAllKeywordAliases()
    {
        byte[] dxbc = BuildValidDxbcComputeShader(64, 1, 1);

        // Two distinct "$Globals" CBs in variant.ConstantBuffers (index 0: 16 bytes, index 1: 64 bytes)
        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSMultiCb",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    dxbc,
                                    [64u, 1u, 1u],
                                    0x4001L),
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [1u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    dxbc,
                                    [64u, 1u, 1u],
                                    0x4001L)
                            ],
                            // Multiple keyword aliases mapping to the same uniqueVariant index 0 and 1
                            [
                                ("", 0u),
                                ("LOW_QUALITY", 0u),
                                ("HIGH_QUALITY", 1u),
                                ("HIGH_QUALITY EXTRA_DETAIL", 1u)
                            ],
                            ["HIGH_QUALITY"],
                            ["LOW_QUALITY", "EXTRA_DETAIL"],
                            ["DYNAMIC_BRANCH_A"])
                    ],
                    [
                        new CbSpec("$Globals", 16, [new ParamSpec("_FastParam", 0, 0, 0, 1, 1)]),
                        new CbSpec("$Globals", 64, [
                            new ParamSpec("_HighQualityMatrix", 0, 0, 0, 4, 4)
                        ])
                    ],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 18, 1], "MultiCbCompute");
        Assert.True(report.Success);
        Assert.Equal(0L, report.TrailingBytes);

        var parent = report.Variants[0].KernelParents[0];
        Assert.Equal(4, parent.VariantAliases.Count);
        Assert.Equal(2, parent.UniqueVariants.Count);

        // Verify duplicate "$Globals" CBs are NOT clobbered!
        var uv0 = parent.UniqueVariants[0];
        var uv1 = parent.UniqueVariants[1];
        Assert.Equal(0, uv0.ConstantBuffers[0].ConstantBufferVariantIndex);
        Assert.Equal(16, uv0.ConstantBuffers[0].ConstantBufferLayout!.ByteSize);
        Assert.Equal("_FastParam", uv0.ConstantBuffers[0].ConstantBufferLayout!.Params[0].Name);

        Assert.Equal(1, uv1.ConstantBuffers[0].ConstantBufferVariantIndex);
        Assert.Equal(64, uv1.ConstantBuffers[0].ConstantBufferLayout!.ByteSize);
        Assert.Equal("_HighQualityMatrix", uv1.ConstantBuffers[0].ConstantBufferLayout!.Params[0].Name);

        // Verify all keyword aliases preserved on uniqueVariants
        Assert.Equal(["", "LOW_QUALITY"], uv0.KeywordAliases);
        Assert.Equal(["HIGH_QUALITY", "HIGH_QUALITY EXTRA_DETAIL"], uv1.KeywordAliases);

        // Verify SerializedComputeShaderPreview also picks the right CB layout per keyword!
        var preview = SerializedComputeShaderPreview.ReadFromPayload("MultiCbCompute", [6000, 3, 18, 1], payload);
        var kLow = preview.GetKernel("CSMultiCb", TargetGraphicsBackend.Direct3D11, new HashSet<string>(["LOW_QUALITY"]));
        Assert.Equal(16, kLow.Stage.Buffers[0].Size);
        Assert.Equal("_FastParam", kLow.Stage.Buffers[0].Parameters[0].Name);

        var kHigh = preview.GetKernel("CSMultiCb", TargetGraphicsBackend.Direct3D11, new HashSet<string>(["HIGH_QUALITY", "EXTRA_DETAIL"]));
        Assert.Equal(64, kHigh.Stage.Buffers[0].Size);
        Assert.Equal("_HighQualityMatrix", kHigh.Stage.Buffers[0].Parameters[0].Name);
    }

    // =========================================================================
    // 3. Bit-Packed Negative BindPoint Decoding & Edge Cases
    // =========================================================================

    [Fact]
    public void BitPackedNegativeBindPoints_DecodeCleanlyWithoutThrowingAcrossD3D11VulkanAndWebGpu()
    {
        var d3d11 = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.Direct3D11, unchecked((int)0xFFFF0000));
        Assert.True(d3d11.IsBitPacked);
        Assert.Equal(0, d3d11.Slot);
        Assert.Equal(-1, d3d11.SecondarySlot);
        Assert.Equal(0xFFFFu, d3d11.BindingFlags);

        var d3d11WithSampler = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.Direct3D11, unchecked((int)0x00020001));
        Assert.Equal(1, d3d11WithSampler.Slot);
        Assert.Equal(2, d3d11WithSampler.SecondarySlot);

        var vulkan = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.Vulkan, unchecked((int)0x8280000B));
        Assert.True(vulkan.IsBitPacked);
        Assert.Equal(11, vulkan.Slot);
        Assert.Equal(0x8280u, vulkan.BindingFlags);

        var webgpu = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.WebGpu, unchecked((int)0xC2200003));
        Assert.True(webgpu.IsBitPacked);
        Assert.Equal(3, webgpu.Slot);
        Assert.Equal(0xC220u, webgpu.BindingFlags);

        var webgpuGroup1 = ComputeShaderInspector.DecodeBindPoint(ComputeShaderRenderer.WebGpu, 0x00010000);
        Assert.Equal(0, webgpuGroup1.Slot);
        Assert.Equal(1, webgpuGroup1.DescriptorSet);

        // End-to-end SerializedComputeShaderPreview must NOT throw BindError on 2017.4 0xFFFF0000 or Vulkan 0x8280000B!
        byte[] dxbc = BuildValidDxbcComputeShader(16, 16, 1);
        byte[] payload2017 = SerializeLegacyVariant(
            resourceLayoutMode: 2,
            hasBuiltinSamplers: true,
            hasThreadGroupSize: true,
            hasResourcesResolved: true,
            dxbc,
            textureRawBindPoint: unchecked((int)0xFFFF0000));

        var preview2017 = SerializedComputeShaderPreview.ReadFromPayload("BitPacked2017", [2017, 4, 19, 1], payload2017);
        var k2017 = preview2017.GetKernel("KEyeHistogram");
        Assert.Equal(0, k2017.Stage.Textures[0].Slot);
        Assert.Equal(-1, k2017.Stage.Textures[0].SamplerSlot);
    }

    [Fact]
    public void EdgeCases_ZeroVariantsStrippedEmptyCodeAndCorruptPayloadReportCleanDiagnostics()
    {
        // A. Zero-variant include-only ComputeShader
        byte[] emptyVariantsPayload = [0, 0, 0, 0];
        var emptyReport = ComputeShaderInspector.InspectBytes(emptyVariantsPayload, [6000, 4, 0, 1], "IncludeOnlyHelper");
        Assert.True(emptyReport.Success);
        Assert.True(emptyReport.IsIncludeOnly);
        Assert.Empty(emptyReport.Variants);
        Assert.Contains(emptyReport.Diagnostics, static d => d.Code == "ComputeShaderHasNoCompiledVariants");

        // Meta exporter chooses ShaderIncludeImporter automatically for include-only ComputeShader!
        string includeMeta = ComputeShaderExporter.BuildComputeShaderMeta("0123456789abcdef0123456789abcdef", emptyReport);
        Assert.Contains("ShaderIncludeImporter:", includeMeta);
        Assert.DoesNotContain("ComputeShaderImporter:", includeMeta);

        // B. Stripped/empty kernel code + (0,0,0) threadGroupSize
        byte[] strippedPayload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSStripped",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [], [], [], [], [], [],
                                    Array.Empty<byte>(),
                                    [0u, 0u, 0u],
                                    0L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [],
                    true)
            ]);

        var strippedReport = ComputeShaderInspector.InspectBytes(strippedPayload, [6000, 3, 1, 1], "StrippedCompute");
        Assert.True(strippedReport.Success);
        var uv = strippedReport.Variants[0].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.Empty, uv.BytecodeFormat);
        Assert.Equal(0, uv.BytecodeSize);
        Assert.Contains(uv.Diagnostics, static d => d.Code == "ComputeShaderKernelEmptyCode");
        Assert.Contains(uv.Diagnostics, static d => d.Code == "ComputeShaderZeroThreadGroupSize");

        var disasmEmpty = ComputeShaderInspector.DisassembleKernel(uv);
        Assert.False(disasmEmpty.Success);
        Assert.Equal(ComputeShaderBytecodeFormat.Empty, disasmEmpty.Format);

        // C. Truncated / corrupt payload returns structured error with exact StreamOffset (never throws)
        byte[] corrupt = [1, 0, 0, 0, 2, 0, 0, 0, 50, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F];
        var corruptReport = ComputeShaderInspector.InspectBytes(corrupt, [6000, 3, 1, 1], "CorruptCompute");
        Assert.False(corruptReport.Success);
        var err = Assert.Single(corruptReport.Diagnostics, static d => d.Code == "ComputeShaderBinaryParseError");
        Assert.Equal(12L, err.StreamOffset);
    }

    [Fact]
    public void TypeTreeFallback_ParsesCustomEngineForkWithExtraFieldCleanly()
    {
        // Simulate a custom Unity 2021.3 fork that inserted an extra SInt32 field between outBuffers and code.
        byte[] dxbc = BuildValidDxbcComputeShader(8, 4, 1);
        byte[] customForkVariantsPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(1); // variants.size
            bw.Write((int)ComputeShaderRenderer.Direct3D11);
            bw.Write(0); // targetLevel
            bw.Write(1); // kernels.size
            WriteAlignedString(bw, "CSForkKernel");
            bw.Write(1); // uniqueVariants.size
            WriteAlignedString(bw, "FORK_KW"); // cacheKey
            bw.Write(0); // cbVariantIndices
            bw.Write(0); // cbs
            bw.Write(0); // textures
            bw.Write(0); // builtinSamplers
            bw.Write(0); // inBuffers
            bw.Write(0); // outBuffers
            bw.Write(12345); // EXTRA CUSTOM FORK FIELD!
            bw.Write(dxbc.Length);
            bw.Write(dxbc);
            Align4(bw);
            bw.Write(3); bw.Write(8u); bw.Write(4u); bw.Write(1u); // threadGroupSize
            bw.Write(0x4001L); // requirements
            bw.Write(1); WriteAlignedString(bw, "FORK_KW"); // validKeywords
            bw.Write(0); // invalidKeywords
            bw.Write(0); // constantBuffers
            bw.Write(true); Align4(bw); // resourcesResolved
            customForkVariantsPayload = ms.ToArray();
        }

        var customTypeTree = BuildCustomForkTypeTree2021();
        var (cs, assetsFile) = CreateInMemoryComputeShaderObject(
            "CustomForkCompute",
            [2021, 3, 34, 5],
            customForkVariantsPayload,
            customTypeTree);

        using (assetsFile.reader)
        {
            var report = ComputeShaderInspector.TryInspect(cs);
            Assert.True(report.Success, string.Join("; ", report.Diagnostics.Select(static d => d.Message)));
            Assert.True(report.ParsedWithTypeTreeFallback);
            Assert.Contains(report.Diagnostics, static d => d.Code == "ComputeShaderTypeTreeFallbackUsed");
            Assert.Single(report.Variants);
            var kernel = report.Variants[0].KernelParents[0].UniqueVariants[0];
            Assert.Equal("CSForkKernel", kernel.KernelName);
            Assert.Equal("FORK_KW", kernel.CacheKey);
            Assert.Equal(8u, kernel.ThreadGroupSizeX);
            Assert.Equal(4u, kernel.ThreadGroupSizeY);
            Assert.Equal(1u, kernel.ThreadGroupSizeZ);
            Assert.Equal(ComputeShaderBytecodeFormat.Dxbc, kernel.BytecodeFormat);
        }
    }

    // =========================================================================
    // 4. Bytecode Reflection & Multi-API Disassembly (DXBC, DXIL, SPIR-V, SMOL-V, GWCS WGSL, GLSL, Metal)
    // =========================================================================

    [Fact]
    public void DxbcReflection_DetectsRdefAndShexResourceKindsAndDisassembles()
    {
        byte[] dxbcWithRdef = BuildDxbcWithRdefAndShex();
        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: false,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSReflect",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [new ResourceSpec("_ColorTex", "", 0, 0, 2, 0)],
                                    [(0x55u, 0)], // LinearClamp (filter=1, wrapU=1, wrapV=1, wrapW=1) at slot 0
                                    [
                                        new ResourceSpec("_StructuredIn", "", 1, -1, -1, 0),
                                        new ResourceSpec("_RawIn", "", 2, -1, -1, 0)
                                    ],
                                    [
                                        new ResourceSpec("_AppendOut", "", 0, -1, -1, 0),
                                        new ResourceSpec("_RawOut", "", 1, -1, -1, 0),
                                        new ResourceSpec("_RwTexOut", "", 2, -1, 2, 0)
                                    ],
                                    dxbcWithRdef,
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [new CbSpec("$Globals", 32, [new ParamSpec("_Weights", 0, 0, 0, 1, 4)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [2022, 3, 21, 1], "DxbcReflectCompute");
        Assert.True(report.Success);
        var uv = report.Variants[0].KernelParents[0].UniqueVariants[0];

        Assert.Equal(ComputeShaderBytecodeFormat.Dxbc, uv.BytecodeFormat);
        Assert.Equal("cs_5_0", uv.BytecodeReflection.ShaderModel);
        Assert.Contains("RDEF", uv.BytecodeReflection.ContainerChunks);
        Assert.Contains("SHEX", uv.BytecodeReflection.ContainerChunks);
        Assert.Contains(0, uv.BytecodeReflection.CounterUavSlots);

        Assert.Equal(ComputeShaderResourceKind.StructuredBuffer, uv.InBuffers[0].InferredKind);
        Assert.Equal(ComputeShaderResourceKind.ByteAddressBuffer, uv.InBuffers[1].InferredKind);
        Assert.Equal(ComputeShaderResourceKind.AppendStructuredBuffer, uv.OutBuffers[0].InferredKind);
        Assert.Equal(ComputeShaderResourceKind.RWByteAddressBuffer, uv.OutBuffers[1].InferredKind);
        Assert.Equal(ComputeShaderResourceKind.RWTexture, uv.OutBuffers[2].InferredKind);
        Assert.Single(uv.CounterResources);
        Assert.Equal("sampler_LinearClamp", uv.BuiltinSamplers[0].HlslSamplerName);

        // On Windows, also verify authentic FXC-compiled cs_5_0 DXBC reflection & D3DDisassemble end-to-end!
        if (OperatingSystem.IsWindows())
        {
            const string hlsl = """
                StructuredBuffer<uint> _StructuredIn : register(t0);
                ByteAddressBuffer _RawIn : register(t1);
                AppendStructuredBuffer<uint> _AppendOut : register(u0);
                RWByteAddressBuffer _RawOut : register(u1);
                RWTexture2D<float4> _RwTexOut : register(u2);

                [numthreads(8, 8, 1)]
                void CSReflect(uint3 id : SV_DispatchThreadID)
                {
                    uint v = _StructuredIn[id.x] + _RawIn.Load(id.x * 4);
                    _AppendOut.Append(v);
                    _RawOut.Store(id.x * 4, v);
                    _RwTexOut[id.xy] = float4(1, 0, 0, 1);
                }
                """;
            byte[] compiledDxbc = CompileHlslComputeShaderForTest(hlsl, "CSReflect", "cs_5_0");
            byte[] compiledPayload = SerializeModern2022Plus(
                is6000_3OrUp: false,
                variants:
                [
                    new ModernVariantSpec(
                        ComputeShaderRenderer.Direct3D11,
                        50,
                        [
                            new ModernKernelParentSpec(
                                "CSReflect",
                                [
                                    new ModernKernelVariantSpec(
                                        string.Empty,
                                        [],
                                        [], [], [],
                                        [
                                            new ResourceSpec("_StructuredIn", "", 0, -1, -1, 0),
                                            new ResourceSpec("_RawIn", "", 1, -1, -1, 0)
                                        ],
                                        [
                                            new ResourceSpec("_AppendOut", "", 0, -1, -1, 0),
                                            new ResourceSpec("_RawOut", "", 1, -1, -1, 0),
                                            new ResourceSpec("_RwTexOut", "", 2, -1, 2, 0)
                                        ],
                                        compiledDxbc,
                                        [0u, 0u, 0u],
                                        0x4001L)
                                ],
                                [("", 0u)],
                                [], [], [])
                        ],
                        [],
                        true)
                ]);

            var compiledReport = ComputeShaderInspector.InspectBytes(compiledPayload, [2022, 3, 21, 1], "CompiledDxbcTest");
            Assert.True(compiledReport.Success);
            var compiledUv = compiledReport.Variants[0].KernelParents[0].UniqueVariants[0];
            Assert.Equal(8u, compiledUv.ThreadGroupSizeX);
            Assert.Equal(8u, compiledUv.ThreadGroupSizeY);
            Assert.Equal(1u, compiledUv.ThreadGroupSizeZ);
            Assert.Equal(ComputeShaderResourceKind.StructuredBuffer, compiledUv.InBuffers[0].InferredKind);
            Assert.Equal(ComputeShaderResourceKind.ByteAddressBuffer, compiledUv.InBuffers[1].InferredKind);
            Assert.Equal(ComputeShaderResourceKind.AppendStructuredBuffer, compiledUv.OutBuffers[0].InferredKind);
            Assert.Equal(ComputeShaderResourceKind.RWByteAddressBuffer, compiledUv.OutBuffers[1].InferredKind);
            Assert.Equal(ComputeShaderResourceKind.RWTexture, compiledUv.OutBuffers[2].InferredKind);

            var disasm = ComputeShaderInspector.DisassembleKernel(compiledUv);
            Assert.True(disasm.Success, $"DXBC disassembly failed: {disasm.Diagnostic}");
            Assert.Contains("cs_5_0", disasm.Text);
            Assert.Contains("dcl_thread_group 8, 8, 1", disasm.Text);
        }
    }

    [Fact]
    public void WebGpuGwcsContainer_ParsesStorageFormatTableAndExtractsCleanWgsl()
    {
        const string wgslSource =
            "//Packages/com.unity.render-pipelines.core/Runtime/Test/Sample.compute\n" +
            "diagnostic(off, derivative_uniformity);\n\n" +
            "@group(1) @binding(0) var<uniform> x_0 : CGlobals;\n" +
            "@group(0) @binding(3) var x_tex : texture_storage_2d<r32uint             , write>;\n\n" +
            "@compute @workgroup_size(8u, 8u, 1u)\n" +
            "fn CSMain(@builtin(global_invocation_id) id : vec3u) {}\n";

        byte[] gwcsBlob = BuildGwcsContainer(
            [(0x38000003u, 180u, "r32uint")],
            wgslSource);

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.WebGpu,
                    0,
                    [
                        new ModernKernelParentSpec(
                            "CSMain",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("CGlobals", "", 0x00010000, -1, -1, 0)],
                                    [], [], [],
                                    [new ResourceSpec("_OutStorageTex", "", unchecked((int)0xC2200003), -1, 2, 0)],
                                    gwcsBlob,
                                    [0u, 0u, 0u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [new CbSpec("CGlobals", 16, [new ParamSpec("ElementCount", 5, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 5, 10, 1], "WebGpuSample");
        Assert.True(report.Success);
        Assert.Equal(0L, report.TrailingBytes);

        var uv = report.Variants[0].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.WgslGwcs, uv.BytecodeFormat);
        Assert.Equal(8u, uv.ThreadGroupSizeX);
        Assert.Equal(8u, uv.ThreadGroupSizeY);
        Assert.Equal(1u, uv.ThreadGroupSizeZ);
        Assert.Equal("CSMain", uv.BytecodeReflection.EntryPoint);
        Assert.Equal("Packages/com.unity.render-pipelines.core/Runtime/Test/Sample.compute", uv.BytecodeReflection.SourcePathComment);
        var fmtEntry = Assert.Single(uv.BytecodeReflection.WebGpuStorageFormats);
        Assert.Equal(3, fmtEntry.BindingSlot);
        Assert.Equal("r32uint", fmtEntry.FormatName);
        Assert.Equal(ComputeShaderResourceKind.RWTexture, uv.OutBuffers[0].InferredKind);
        Assert.Equal("r32uint", uv.OutBuffers[0].StorageFormat);
        Assert.Equal(3, uv.OutBuffers[0].Slot);

        var disasm = ComputeShaderInspector.DisassembleKernel(uv);
        Assert.True(disasm.Success);
        Assert.Contains("r32uint", disasm.Text);
        Assert.Contains("@workgroup_size(8u, 8u, 1u)", disasm.Text);

        // Exporter uses RWTexture2D<uint> because GWCS storage format is r32uint!
        string hlsl = ComputeShaderExporter.ReconstructComputeShader(report);
        Assert.Contains("RWTexture2D<uint> _OutStorageTex;", hlsl);
        Assert.Contains("uint ElementCount;", hlsl);
    }

    [Fact]
    public void SpirVAndSmolVAndDxilAndMetalAndGlsl_ReflectAndDisassembleCleanly()
    {
        byte[] rawSpirv = BuildMinimalComputeSpirV(16, 4, 2, "CSVulkan");
        byte[] dxil = BuildSyntheticDxilContainer();
        byte[] glsl = Encoding.UTF8.GetBytes("#version 430\nlayout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;\nlayout(std430, binding = 0) buffer _OutBuf { uint data[]; };\nvoid main() {}\n");
        byte[] metalMsl = BuildMetalBlob(withOffsetHeader: true, "CSMetal", "// numthreads(4, 4, 1)\nkernel void CSMetal(uint3 id [[thread_position_in_grid]]) {}\n");
        byte[] metalLib = [0x4D, 0x54, 0x4C, 0x42, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(ComputeShaderRenderer.Vulkan, 50,
                    [new ModernKernelParentSpec("CSVulkan", [new ModernKernelVariantSpec("", [], [], [], [], [], [], rawSpirv, [0u, 0u, 0u], 0L)], [("", 0u)], [], [], [])], [], true),
                new ModernVariantSpec(ComputeShaderRenderer.Direct3D12, 60,
                    [new ModernKernelParentSpec("CSDxil", [new ModernKernelVariantSpec("", [], [], [], [], [], [], dxil, [8u, 8u, 1u], 0L)], [("", 0u)], [], [], [])], [], true),
                new ModernVariantSpec(ComputeShaderRenderer.OpenGLCore, 43,
                    [new ModernKernelParentSpec("CSGlsl", [new ModernKernelVariantSpec("", [], [], [], [], [], [], glsl, [0u, 0u, 0u], 0L)], [("", 0u)], [], [], [])], [], true),
                new ModernVariantSpec(ComputeShaderRenderer.Metal, 50,
                    [new ModernKernelParentSpec("CSMetal", [new ModernKernelVariantSpec("", [], [], [], [], [], [], metalMsl, [0u, 0u, 0u], 0L)], [("", 0u)], [], [], [])], [], true),
                new ModernVariantSpec(ComputeShaderRenderer.Metal, 50,
                    [new ModernKernelParentSpec("CSMetalAir", [new ModernKernelVariantSpec("", [], [], [], [], [], [], metalLib, [8u, 1u, 1u], 0L)], [("", 0u)], [], [], [])], [], true),
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 1, 1], "MultiApiCompute");
        Assert.True(report.Success);
        Assert.Equal(5, report.Variants.Count);

        // SPIR-V reflection + disassembly
        var vkUv = report.Variants[0].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.SpirV, vkUv.BytecodeFormat);
        Assert.Equal("CSVulkan", vkUv.BytecodeReflection.EntryPoint);
        Assert.Equal(16u, vkUv.ThreadGroupSizeX);
        Assert.Equal(4u, vkUv.ThreadGroupSizeY);
        Assert.Equal(2u, vkUv.ThreadGroupSizeZ);
        var vkDisasm = ComputeShaderInspector.DisassembleKernel(vkUv);
        Assert.True(vkDisasm.Success, vkDisasm.Diagnostic);
        Assert.Contains("; SPIR-V", vkDisasm.Text);
        Assert.Contains("OpEntryPoint GLCompute", vkDisasm.Text);
        Assert.Contains("\"CSVulkan\"", vkDisasm.Text);
        Assert.Contains("OpExecutionMode", vkDisasm.Text);
        Assert.Contains("LocalSize", vkDisasm.Text);

        // DXIL container reflection + DXC note
        var dxilUv = report.Variants[1].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.Dxil, dxilUv.BytecodeFormat);
        Assert.Contains("DXIL", dxilUv.BytecodeReflection.ContainerChunks);
        var dxilDisasm = ComputeShaderInspector.DisassembleKernel(dxilUv);
        Assert.False(dxilDisasm.Success);
        Assert.Contains("DXC", dxilDisasm.Text);

        // GLSL
        var glUv = report.Variants[2].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.Glsl, glUv.BytecodeFormat);
        Assert.Equal(8u, glUv.ThreadGroupSizeX);
        var glDisasm = ComputeShaderInspector.DisassembleKernel(glUv);
        Assert.True(glDisasm.Success);
        Assert.Contains("#version 430", glDisasm.Text);

        // Metal MSL with 0xF00DCAFE offset header stripped cleanly
        var mtlUv = report.Variants[3].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.MetalMsl, mtlUv.BytecodeFormat);
        Assert.Equal("CSMetal", mtlUv.BytecodeReflection.EntryPoint);
        var mtlDisasm = ComputeShaderInspector.DisassembleKernel(mtlUv);
        Assert.True(mtlDisasm.Success);
        Assert.Contains("kernel void CSMetal", mtlDisasm.Text);
        Assert.DoesNotContain("\0", mtlDisasm.Text, StringComparison.Ordinal);

        // MetalLib explicit clean diagnostic
        var airUv = report.Variants[4].KernelParents[0].UniqueVariants[0];
        Assert.Equal(ComputeShaderBytecodeFormat.MetalLib, airUv.BytecodeFormat);
        var airDisasm = ComputeShaderInspector.DisassembleKernel(airUv);
        Assert.False(airDisasm.Success);
        Assert.Contains("MetalLib", airDisasm.Text);
    }

    // =========================================================================
    // 5. Structural .compute Reconstruction & Canonical .compute.meta YAML
    // =========================================================================

    [Fact]
    public void ComputeShaderExporter_EmitsCompilableHlslWithCleanPragmaLinesAndCanonicalMetaYaml()
    {
        byte[] glslWithCommentEnd = Encoding.UTF8.GetBytes("#version 430\n/* nested */ layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;\nvoid main() {}\n");
        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.OpenGLCore,
                    43,
                    [
                        new ModernKernelParentSpec(
                            "CSBlurHorizontal",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u, 1u],
                                    [
                                        new ResourceSpec("$Globals", "", 0, -1, -1, 0),
                                        new ResourceSpec("BlurParams", "", 1, -1, -1, 0)
                                    ],
                                    [
                                        new ResourceSpec("_SourceTex", "", 0, 0, 2, 0),
                                        new ResourceSpec("_VolumeTex", "", 1, -1, 3, 0)
                                    ],
                                    [(0x55u, 0)],
                                    [new ResourceSpec("_InputData", "", 2, -1, -1, 0)],
                                    [new ResourceSpec("_OutputTex", "", 0, -1, 2, 0)],
                                    glslWithCommentEnd,
                                    [8u, 8u, 1u],
                                    0x4001L | (1L << 22)) // waveops
                            ],
                            [("", 0u), ("USE_HALF_RES", 0u)],
                            ["USE_HALF_RES"],
                            ["LOCAL_BLUR_TAP9"],
                            ["DYNAMIC_CLAMP"])
                    ],
                    [
                        new CbSpec("$Globals", 80, [
                            new ParamSpec("_InvProj", 0, 0, 0, 4, 4),
                            new ParamSpec("_TapWeights", 0, 64, 4, 1, 1)
                        ]),
                        new CbSpec("BlurParams", 16, [
                            new ParamSpec("_Radius", 0, 0, 0, 1, 1),
                            new ParamSpec("_StepCount", 5, 4, 0, 1, 1)
                        ])
                    ],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 18, 1], "GaussianBlur");
        Assert.True(report.Success);

        string reconstructed = ComputeShaderExporter.ReconstructComputeShader(
            report,
            new ComputeShaderExportOptions
            {
                IncludeDisassemblyComments = true,
                EmitOnlyRenderersPragma = true
            });

        // Provenance header
        Assert.Contains("// AssetStudio Reconstructed ComputeShader (Structural + Metadata)", reconstructed);

        // #pragma kernel line MUST NEVER contain inline // comments!
        var pragmaKernelLines = reconstructed
            .Split('\n')
            .Where(static l => l.TrimStart().StartsWith("#pragma kernel ", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(pragmaKernelLines);
        Assert.Equal("#pragma kernel CSBlurHorizontal", pragmaKernelLines[0].Trim());
        Assert.DoesNotContain("//", pragmaKernelLines[0]);

        // Pragmas, CBs, resources, stubs
        Assert.Contains("#pragma multi_compile _ USE_HALF_RES", reconstructed);
        Assert.Contains("#pragma multi_compile_local _ LOCAL_BLUR_TAP9", reconstructed);
        Assert.Contains("#pragma dynamic_branch _ DYNAMIC_CLAMP", reconstructed);
        Assert.Contains("#pragma only_renderers glcore", reconstructed);
        Assert.Contains("#pragma require waveops", reconstructed);
        Assert.Contains("float4x4 _InvProj;", reconstructed);
        Assert.Contains("float _TapWeights[4];", reconstructed);
        Assert.Contains("cbuffer BlurParams", reconstructed);
        Assert.Contains("uint _StepCount;", reconstructed);
        Assert.Contains("Texture2D<float4> _SourceTex;", reconstructed);
        Assert.Contains("SamplerState sampler_SourceTex;", reconstructed);
        Assert.Contains("Texture3D<float4> _VolumeTex;", reconstructed);
        Assert.Contains("SamplerState sampler_LinearClamp;", reconstructed);
        Assert.Contains("StructuredBuffer<uint> _InputData;", reconstructed);
        Assert.Contains("RWTexture2D<float4> _OutputTex;", reconstructed);
        Assert.Contains("[numthreads(8, 8, 1)]", reconstructed);
        Assert.Contains("void CSBlurHorizontal(uint3 id : SV_DispatchThreadID)", reconstructed);
        Assert.Contains("(void)id;", reconstructed);

        // Embedded disassembly block comment must safely escape nested "*/"
        Assert.Contains("/* nested * /", reconstructed);

        // Standalone disassembly writer
        using var disasmWriter = new StringWriter();
        ComputeShaderExporter.WriteDisassembly(disasmWriter, report);
        Assert.Contains("Kernel 'CSBlurHorizontal'", disasmWriter.ToString());

        // Canonical .compute.meta YAML
        string meta = ComputeShaderExporter.BuildComputeShaderMeta("6BB382F7DE370AF41B775F54182E491D", report);
        string expectedMeta =
            "fileFormatVersion: 2\n" +
            "guid: 6bb382f7de370af41b775f54182e491d\n" +
            "ComputeShaderImporter:\n" +
            "  externalObjects: {}\n" +
            "  preprocessorOverride: 0\n" +
            "  userData: \n" +
            "  assetBundleName: \n" +
            "  assetBundleVariant: \n";
        Assert.Equal(expectedMeta, meta);
    }

    [Fact]
    public void LargeVariantCount_StreamsWithoutArtificialLimitsAndHonorsCancellation()
    {
        const int kernelVariantCount = 128;
        byte[] dxbc = BuildValidDxbcComputeShader(64, 1, 1);

        var variantsList = new ModernKernelVariantSpec[kernelVariantCount];
        var aliases = new (string, uint)[kernelVariantCount];
        for (int i = 0; i < kernelVariantCount; i++)
        {
            string kw = $"KW_{i:D3}";
            variantsList[i] = new ModernKernelVariantSpec(
                string.Empty,
                [0u],
                [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                [], [], [], [],
                dxbc,
                [64u, 1u, 1u],
                0x4001L);
            aliases[i] = (kw, (uint)i);
        }

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSHighVariantCount",
                            variantsList,
                            aliases,
                            aliases.Select(static a => a.Item1).ToArray(),
                            [],
                            [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Index", 5, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectMemory(payload, [6000, 3, 1, 1], "HighVariantCompute");
        Assert.True(report.Success);
        Assert.Equal(0L, report.TrailingBytes);
        Assert.Equal(kernelVariantCount, report.TotalUniqueVariantCount);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            ComputeShaderExporter.ReconstructComputeShader(report, cancellationToken: cts.Token));
    }

    [Fact]
    public void DuplicateKernelParentNames_MergeCleanlyInPreviewAndDeduplicateInExporter()
    {
        byte[] dxbc = BuildValidDxbcComputeShader(8, 8, 1);
        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSPass",
                            [new ModernKernelVariantSpec("", [0u], [new ResourceSpec("$Globals", "", 0, -1, -1, 0)], [], [], [], [], dxbc, [8u, 8u, 1u], 0x4001L)],
                            [("PASS_A", 0u)],
                            ["PASS_A"], [], []),
                        new ModernKernelParentSpec(
                            "CSPass",
                            [new ModernKernelVariantSpec("", [0u], [new ResourceSpec("$Globals", "", 0, -1, -1, 0)], [], [], [], [], dxbc, [8u, 8u, 1u], 0x4001L)],
                            [("PASS_B", 0u)],
                            ["PASS_B"], [], [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Factor", 0, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 14, 1], "DuplicateKernelCompute");
        Assert.True(report.Success);
        Assert.Equal(2, report.Variants[0].KernelParents.Count);

        var preview = SerializedComputeShaderPreview.ReadFromPayload("DuplicateKernelCompute", [6000, 3, 14, 1], payload);
        var k = preview.GetKernel("CSPass", TargetGraphicsBackend.Direct3D11, new HashSet<string>(["PASS_B"]));
        Assert.Equal("CSPass", k.Name);

        string hlsl = ComputeShaderExporter.ReconstructComputeShader(report);
        int pragmaCount = hlsl.Split('\n').Count(static l => l.Trim() == "#pragma kernel CSPass");
        Assert.Equal(1, pragmaCount);
    }

    // =========================================================================
    // Synthetic Helpers (Zero External Dependencies, Authentic Unity Layouts)
    // =========================================================================

    private sealed record ResourceSpec(string Name, string GeneratedName, int BindPoint, int Secondary, int TexDim, int ResType);
    private sealed record ParamSpec(string Name, int Type, uint Offset, uint ArraySize, uint Rows, uint Cols);
    private sealed record CbSpec(string Name, int ByteSize, ParamSpec[] Params);
    private sealed record ModernKernelVariantSpec(
        string CacheKey,
        uint[] CbVariantIndices,
        ResourceSpec[] Cbs,
        ResourceSpec[] Textures,
        (uint Sampler, int BindPoint)[] BuiltinSamplers,
        ResourceSpec[] InBuffers,
        ResourceSpec[] OutBuffers,
        byte[] Code,
        uint[] Threads,
        long Requirements);
    private sealed record ModernKernelParentSpec(
        string Name,
        ModernKernelVariantSpec[] UniqueVariants,
        (string Key, uint Index)[] VariantAliases,
        string[] GlobalKeywords,
        string[] LocalKeywords,
        string[] DynamicKeywords);
    private sealed record ModernVariantSpec(
        ComputeShaderRenderer Renderer,
        int TargetLevel,
        ModernKernelParentSpec[] KernelParents,
        CbSpec[] ConstantBuffers,
        bool ResourcesResolved);

    private static (ComputeShader Shader, SerializedFile File) CreateInMemoryComputeShaderObject(
        string name,
        int[] unityVersion,
        byte[] variantsPayload,
        TypeTree? embeddedTypeTree = null)
    {
        byte[] objectBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, name);
            bw.Write(variantsPayload);
            objectBytes = ms.ToArray();
        }

        var backingStream = new MemoryStream(objectBytes, writable: false);
        var fileReader = new FileReader("memory.assets", backingStream)
        {
            Endian = EndianType.LittleEndian
        };
        var serializedFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        serializedFile.reader = fileReader;
        serializedFile.version = unityVersion;
        serializedFile.unityVersion = string.Join(".", unityVersion);
        serializedFile.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        serializedFile.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        serializedFile.ObjectInfoDic = new Dictionary<long, ObjectInfo>();

        SerializedType? serializedType = embeddedTypeTree != null
            ? new SerializedType { classID = (int)ClassIDType.ComputeShader, m_Type = embeddedTypeTree }
            : null;

        var objInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)objectBytes.Length,
            classID = (int)ClassIDType.ComputeShader,
            m_PathID = 1001L,
            serializedType = serializedType
        };
        serializedFile.ObjectInfoDic[objInfo.m_PathID] = objInfo;

        var objReader = new ObjectReader(fileReader, serializedFile, objInfo);
        var cs = new ComputeShader(objReader);
        return (cs, serializedFile);
    }

    private static byte[] SerializeLegacyVariant(
        int resourceLayoutMode,
        bool hasBuiltinSamplers,
        bool hasThreadGroupSize,
        bool hasResourcesResolved,
        byte[] code,
        int textureRawBindPoint = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(1); // variantCount
        bw.Write((int)ComputeShaderRenderer.Direct3D11);
        bw.Write(0); // targetLevel
        bw.Write(1); // kernelCount
        WriteAlignedString(bw, "KEyeHistogram");

        // cbs (1)
        bw.Write(1);
        WriteLegacyResource(bw, resourceLayoutMode, "Params", "<noninit>", 0, -1, -1);
        // textures (1)
        bw.Write(1);
        WriteLegacyResource(bw, resourceLayoutMode, "_Source", "<noninit>", textureRawBindPoint, -1, 2);
        // builtinSamplers
        if (hasBuiltinSamplers)
        {
            bw.Write(0);
        }
        // inBuffers (0)
        bw.Write(0);
        // outBuffers (1)
        bw.Write(1);
        WriteLegacyResource(bw, resourceLayoutMode, "_Histogram", "<noninit>", 0, -1, -1);

        // code
        bw.Write(code.Length);
        bw.Write(code);
        Align4(bw);

        // threadGroupSize
        if (hasThreadGroupSize)
        {
            bw.Write(3);
            bw.Write(16u);
            bw.Write(8u);
            bw.Write(1u);
        }

        // constantBuffers (1)
        bw.Write(1);
        WriteAlignedString(bw, "Params");
        bw.Write(16);
        bw.Write(1);
        WriteAlignedString(bw, "_ScaleOffsetRes");
        bw.Write(0); // float
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(1u);
        bw.Write(4u);

        if (hasResourcesResolved)
        {
            bw.Write(true);
            Align4(bw);
        }

        return ms.ToArray();
    }

    private static void WriteLegacyResource(BinaryWriter bw, int mode, string name, string genName, int bindPoint, int secondary, int third)
    {
        WriteAlignedString(bw, name);
        if (mode == 0) // 5.0
        {
            bw.Write(bindPoint);
            return;
        }
        WriteAlignedString(bw, genName);
        bw.Write(bindPoint);
        if (mode == 1) // 5.1-5.2
        {
            bw.Write(secondary);
        }
        else if (mode == 2) // 5.3-2017.4 (counter.bindpoint, counter.offset)
        {
            bw.Write(secondary);
            bw.Write(-1);
        }
        else if (mode == 3) // 2018.1 (bindPoint only)
        {
        }
        else // 2018.2+
        {
            bw.Write(secondary);
            bw.Write(third);
        }
    }

    private static byte[] Serialize2020To2021(bool hasRequirements, byte[] code)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(1); // variantCount
        bw.Write((int)ComputeShaderRenderer.Direct3D11);
        bw.Write(0);
        bw.Write(1); // kernelParentCount
        WriteAlignedString(bw, "CSMain");
        bw.Write(2); // 2 unique variants

        string[] cacheKeys = [string.Empty, "USE_HDR"];
        for (int u = 0; u < 2; u++)
        {
            WriteAlignedString(bw, cacheKeys[u]); // cacheKey
            bw.Write(1); bw.Write(0u); // cbVariantIndices
            bw.Write(1); WriteLegacyResource(bw, 4, "$Globals", "", 0, -1, -1); // cbs
            bw.Write(0); // textures
            bw.Write(0); // builtinSamplers
            bw.Write(0); // inBuffers
            bw.Write(0); // outBuffers
            bw.Write(code.Length); bw.Write(code); Align4(bw);
            bw.Write(3); bw.Write(8u); bw.Write(8u); bw.Write(1u);
            if (hasRequirements)
            {
                bw.Write(0x4001L);
            }
        }

        // validKeywords
        bw.Write(1); WriteAlignedString(bw, "USE_HDR");
        // invalidKeywords
        bw.Write(1); WriteAlignedString(bw, "LEGACY_PATH");

        // constantBuffers
        bw.Write(1);
        WriteAlignedString(bw, "$Globals");
        bw.Write(16);
        bw.Write(1);
        WriteAlignedString(bw, "_Exposure");
        bw.Write(0); bw.Write(0u); bw.Write(0u); bw.Write(1u); bw.Write(1u);

        bw.Write(true); Align4(bw);
        return ms.ToArray();
    }

    private static byte[] SerializeModern2022Plus(bool is6000_3OrUp, ModernVariantSpec[] variants)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(variants.Length);
        foreach (var v in variants)
        {
            bw.Write((int)v.Renderer);
            bw.Write(v.TargetLevel);
            bw.Write(v.KernelParents.Length);
            foreach (var p in v.KernelParents)
            {
                WriteAlignedString(bw, p.Name);
                bw.Write(p.UniqueVariants.Length);
                foreach (var uv in p.UniqueVariants)
                {
                    bw.Write(uv.CbVariantIndices.Length);
                    foreach (uint idx in uv.CbVariantIndices) bw.Write(idx);

                    WriteModernResources(bw, uv.Cbs, is6000_3OrUp);
                    WriteModernResources(bw, uv.Textures, is6000_3OrUp);

                    bw.Write(uv.BuiltinSamplers.Length);
                    foreach (var (smp, bp) in uv.BuiltinSamplers)
                    {
                        bw.Write(smp);
                        bw.Write(bp);
                    }

                    WriteModernResources(bw, uv.InBuffers, is6000_3OrUp);
                    WriteModernResources(bw, uv.OutBuffers, is6000_3OrUp);

                    bw.Write(uv.Code.Length);
                    bw.Write(uv.Code);
                    Align4(bw);

                    bw.Write(uv.Threads.Length);
                    foreach (uint t in uv.Threads) bw.Write(t);

                    bw.Write(uv.Requirements);
                }

                bw.Write(p.VariantAliases.Length);
                foreach (var (key, idx) in p.VariantAliases)
                {
                    WriteAlignedString(bw, key);
                    bw.Write(idx);
                }

                bw.Write(p.GlobalKeywords.Length);
                foreach (var kw in p.GlobalKeywords) WriteAlignedString(bw, kw);

                bw.Write(p.LocalKeywords.Length);
                foreach (var kw in p.LocalKeywords) WriteAlignedString(bw, kw);

                bw.Write(p.DynamicKeywords.Length);
                foreach (var kw in p.DynamicKeywords) WriteAlignedString(bw, kw);
            }

            bw.Write(v.ConstantBuffers.Length);
            foreach (var cb in v.ConstantBuffers)
            {
                WriteAlignedString(bw, cb.Name);
                bw.Write(cb.ByteSize);
                bw.Write(cb.Params.Length);
                foreach (var prm in cb.Params)
                {
                    WriteAlignedString(bw, prm.Name);
                    bw.Write(prm.Type);
                    bw.Write(prm.Offset);
                    bw.Write(prm.ArraySize);
                    bw.Write(prm.Rows);
                    bw.Write(prm.Cols);
                }
            }

            bw.Write(v.ResourcesResolved);
            Align4(bw);
        }

        return ms.ToArray();
    }

    private static void WriteModernResources(BinaryWriter bw, ResourceSpec[] items, bool is6000_3OrUp)
    {
        bw.Write(items.Length);
        foreach (var r in items)
        {
            WriteAlignedString(bw, r.Name);
            WriteAlignedString(bw, r.GeneratedName);
            bw.Write(r.BindPoint);
            bw.Write(r.Secondary);
            bw.Write(r.TexDim);
            if (is6000_3OrUp)
            {
                bw.Write(r.ResType);
            }
        }
    }

    private static byte[] BuildValidDxbcComputeShader(uint tx, uint ty, uint tz)
    {
        // Minimal valid SM5.0 cs_5_0 SHEX chunk: dcl_globalFlags refactoringAllowed; dcl_thread_group tx, ty, tz; ret;
        uint[] shexWords =
        [
            0x00050050u, // cs_5_0
            8u,          // total dword length
            (1u << 24) | (1u << 11) | 106u, // dcl_globalFlags refactoringAllowed
            (4u << 24) | 155u, // dcl_thread_group (4 dwords)
            tx,
            ty,
            tz,
            (1u << 24) | 62u   // ret (1 dword)
        ];
        byte[] shex = WordsToBytes(shexWords);
        return BuildDxbcContainer([("SHEX", shex)]);
    }

    private static byte[] BuildDxbcWithRdefAndShex()
    {
        // Valid SM5.0 cs_5_0 SHEX: dcl_globalFlags, dcl_thread_group(8,8,1), dcl_uav_structured_with_counter u0, dcl_uav_raw u1, dcl_resource_raw t2, dcl_resource_structured t1, ret
        const uint UavOperandToken = (1u << 20) | (30u << 12);     // 1D immediate UAV (u#)
        const uint ResourceOperandToken = (1u << 20) | (7u << 12); // 1D immediate Resource (t#)
        uint[] shexWords =
        [
            0x00050050u, // cs_5_0
            21u,         // total dwords
            (1u << 24) | (1u << 11) | 106u, // dcl_globalFlags refactoringAllowed
            (4u << 24) | 155u, 8u, 8u, 1u, // dcl_thread_group 8,8,1
            // dcl_uav_structured_with_counter (opcode 165, bit 23 = HasOrderPreservingCounter, 4 words: op, uav operand, slot 0, stride 16)
            (4u << 24) | (1u << 23) | 165u, UavOperandToken, 0u, 16u,
            // dcl_uav_raw (opcode 163, 3 words)
            (3u << 24) | 163u, UavOperandToken, 1u,
            // dcl_resource_raw (opcode 161, 3 words)
            (3u << 24) | 161u, ResourceOperandToken, 2u,
            // dcl_resource_structured (opcode 162, 4 words)
            (4u << 24) | 162u, ResourceOperandToken, 1u, 16u,
            (1u << 24) | 62u // ret
        ];
        byte[] shex = WordsToBytes(shexWords);

        // Build RDEF chunk with 5 resource bindings
        var bindings = new (string Name, uint Type, uint Dim, uint Stride, uint BindPoint)[]
        {
            ("_StructuredIn", 5u, 11u, 16u, 1u), // STRUCTURED
            ("_RawIn", 7u, 11u, 0u, 2u),         // BYTEADDRESS
            ("_AppendOut", 9u, 11u, 16u, 0u),    // UAV_APPEND_STRUCTURED
            ("_RawOut", 8u, 11u, 0u, 1u),        // UAV_RWBYTEADDRESS
            ("_RwTexOut", 4u, 4u, 0u, 2u)        // UAV_RWTYPED Texture2D
        };

        byte[] rdef;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            uint rbOffset = 28u;
            uint stringsStart = rbOffset + (uint)bindings.Length * 32u;
            var nameOffsets = new uint[bindings.Length];
            var stringStream = new MemoryStream();
            for (int i = 0; i < bindings.Length; i++)
            {
                nameOffsets[i] = stringsStart + (uint)stringStream.Position;
                var nb = Encoding.ASCII.GetBytes(bindings[i].Name);
                stringStream.Write(nb);
                stringStream.WriteByte(0);
            }
            uint creatorOffset = stringsStart + (uint)stringStream.Position;
            stringStream.Write("AssetStudioTest\0"u8);

            bw.Write(0u); // cbCount
            bw.Write(0u); // cbOffset
            bw.Write((uint)bindings.Length);
            bw.Write(rbOffset);
            bw.Write((byte)0); // minor
            bw.Write((byte)5); // major
            bw.Write((ushort)0x4353); // CS
            bw.Write(0u); // flags
            bw.Write(creatorOffset);

            for (int i = 0; i < bindings.Length; i++)
            {
                bw.Write(nameOffsets[i]);
                bw.Write(bindings[i].Type);
                bw.Write(0u); // returnType
                bw.Write(bindings[i].Dim);
                bw.Write(bindings[i].Stride);
                bw.Write(bindings[i].BindPoint);
                bw.Write(1u); // bindCount
                bw.Write(0u); // flags
            }
            bw.Write(stringStream.ToArray());
            rdef = ms.ToArray();
        }

        return BuildDxbcContainer([("RDEF", rdef), ("SHEX", shex)]);
    }

    private static byte[] BuildDxbcContainer((string FourCc, byte[] Body)[] chunks)
    {
        int headerSize = 32 + chunks.Length * 4;
        int totalSize = headerSize;
        var offsets = new uint[chunks.Length];
        for (int i = 0; i < chunks.Length; i++)
        {
            offsets[i] = (uint)totalSize;
            totalSize += 8 + chunks[i].Body.Length;
        }

        var buffer = new byte[totalSize];
        "DXBC"u8.CopyTo(buffer);
        // 16-byte hash at 4..20 left zeroed (valid for parser & D3DDisassemble)
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(28), (uint)chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32 + i * 4), offsets[i]);
            int pos = (int)offsets[i];
            Encoding.ASCII.GetBytes(chunks[i].FourCc, buffer.AsSpan(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(pos + 4), (uint)chunks[i].Body.Length);
            chunks[i].Body.CopyTo(buffer, pos + 8);
        }
        return buffer;
    }

    private static byte[] BuildSyntheticDxilContainer()
    {
        byte[] dxilBody = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(dxilBody, 0x00050060u); // cs_6_0
        return BuildDxbcContainer([("DXIL", dxilBody)]);
    }

    private static byte[] BuildGwcsContainer((uint EncodedBind, uint WgslOffset, string Format)[] entries, string wgslSource)
    {
        byte[] wgslBytes = Encoding.UTF8.GetBytes(wgslSource);
        byte[] result = new byte[6 + entries.Length * 40 + wgslBytes.Length];
        "GWCS"u8.CopyTo(result);
        result[4] = 1; // version
        result[5] = (byte)entries.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            int off = 6 + i * 40;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off), entries[i].EncodedBind);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 4), entries[i].WgslOffset);
            Encoding.ASCII.GetBytes(entries[i].Format).CopyTo(result, off + 8);
        }
        wgslBytes.CopyTo(result, 6 + entries.Length * 40);
        return result;
    }

    private static byte[] BuildMinimalComputeSpirV(uint lx, uint ly, uint lz, string entryName)
    {
        var words = new List<uint>
        {
            0x07230203u, // SPIR-V magic
            0x00010300u, // SPIR-V 1.3
            0u,          // generator
            5u,          // bound
            0u,          // schema
            // OpCapability Shader (17, 1)
            (2u << 16) | 17u, 1u,
            // OpMemoryModel Logical GLSL450 (14, 0, 1)
            (3u << 16) | 14u, 0u, 1u
        };

        // OpEntryPoint GLCompute %4 entryName
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName + "\0");
        int nameWords = (nameBytes.Length + 3) / 4;
        words.Add(((uint)(3 + nameWords) << 16) | 15u);
        words.Add(5u); // GLCompute
        words.Add(4u); // entry point id
        for (int i = 0; i < nameWords; i++)
        {
            uint w = 0;
            for (int b = 0; b < 4; b++)
            {
                int idx = i * 4 + b;
                if (idx < nameBytes.Length)
                {
                    w |= (uint)nameBytes[idx] << (b * 8);
                }
            }
            words.Add(w);
        }

        // OpExecutionMode %4 LocalSize lx ly lz
        words.Add((6u << 16) | 16u);
        words.Add(4u);
        words.Add(17u);
        words.Add(lx);
        words.Add(ly);
        words.Add(lz);

        // OpTypeVoid %1
        words.Add((2u << 16) | 19u); words.Add(1u);
        // OpTypeFunction %2 %1
        words.Add((3u << 16) | 33u); words.Add(2u); words.Add(1u);
        // OpFunction %1 %4 None %2
        words.Add((5u << 16) | 54u); words.Add(1u); words.Add(4u); words.Add(0u); words.Add(2u);
        // OpLabel %3
        words.Add((2u << 16) | 248u); words.Add(3u);
        // OpReturn
        words.Add((1u << 16) | 253u);
        // OpFunctionEnd
        words.Add((1u << 16) | 56u);

        return WordsToBytes(words.ToArray());
    }

    private static byte[] BuildMetalBlob(bool withOffsetHeader, string entryName, string msl)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0xF00DCAFEu);
        if (withOffsetHeader)
        {
            bw.Write(8); // offset right after fourcc + offset
            bw.Write(Encoding.ASCII.GetBytes(entryName));
            bw.Write((byte)0);
        }
        bw.Write(Encoding.UTF8.GetBytes(msl));
        return ms.ToArray();
    }

    private static TypeTree BuildCustomForkTypeTree2021()
    {
        var nodes = new List<TypeTreeNode>();
        void Add(int level, string type, string name, int byteSize = -1, int metaFlag = 0) =>
            nodes.Add(new TypeTreeNode { m_Level = level, m_Type = type, m_Name = name, m_ByteSize = byteSize, m_MetaFlag = metaFlag });

        void AddString(int level, string name)
        {
            Add(level, "string", name, -1, 0x4000);
            Add(level + 1, "Array", "Array", -1, 0x4000);
            Add(level + 2, "int", "size", 4);
            Add(level + 2, "char", "data", 1);
        }

        void AddResourceVector(int level, string name)
        {
            Add(level, "vector", name);
            Add(level + 1, "Array", "Array");
            Add(level + 2, "int", "size", 4);
            Add(level + 2, "ComputeShaderResource", "data");
            AddString(level + 3, "name");
            AddString(level + 3, "generatedName");
            Add(level + 3, "int", "bindPoint", 4);
            Add(level + 3, "int", "samplerBindPoint", 4);
            Add(level + 3, "int", "texDimension", 4);
        }

        Add(0, "ComputeShader", "Base");
        AddString(1, "m_Name");
        Add(1, "vector", "variants");
        Add(2, "Array", "Array");
        Add(3, "int", "size", 4);
        Add(3, "ComputeShaderVariant", "data");
        Add(4, "int", "targetRenderer", 4);
        Add(4, "int", "targetLevel", 4);
        Add(4, "vector", "kernels");
        Add(5, "Array", "Array");
        Add(6, "int", "size", 4);
        Add(6, "ComputeShaderKernelParent", "data");
        AddString(7, "name");
        Add(7, "vector", "uniqueVariants");
        Add(8, "Array", "Array");
        Add(9, "int", "size", 4);
        Add(9, "ComputeShaderKernel", "data");
        AddString(10, "cacheKey");
        Add(10, "vector", "cbVariantIndices");
        Add(11, "Array", "Array");
        Add(12, "int", "size", 4);
        Add(12, "unsigned int", "data", 4);
        AddResourceVector(10, "cbs");
        AddResourceVector(10, "textures");
        Add(10, "vector", "builtinSamplers");
        Add(11, "Array", "Array");
        Add(12, "int", "size", 4);
        Add(12, "ComputeShaderBuiltinSampler", "data");
        Add(13, "unsigned int", "sampler", 4);
        Add(13, "int", "bindPoint", 4);
        AddResourceVector(10, "inBuffers");
        AddResourceVector(10, "outBuffers");
        Add(10, "int", "customForkExtraField", 4);
        Add(10, "vector", "code", -1, 0x4000);
        Add(11, "Array", "Array", -1, 0x4000);
        Add(12, "int", "size", 4);
        Add(12, "UInt8", "data", 1);
        Add(10, "vector", "threadGroupSize");
        Add(11, "Array", "Array");
        Add(12, "int", "size", 4);
        Add(12, "unsigned int", "data", 4);
        Add(10, "SInt64", "requirements", 8);
        Add(7, "vector", "validKeywords");
        Add(8, "Array", "Array");
        Add(9, "int", "size", 4);
        AddString(9, "data");
        Add(7, "vector", "invalidKeywords");
        Add(8, "Array", "Array");
        Add(9, "int", "size", 4);
        AddString(9, "data");
        Add(4, "vector", "constantBuffers");
        Add(5, "Array", "Array");
        Add(6, "int", "size", 4);
        Add(6, "ComputeShaderCB", "data");
        AddString(7, "name");
        Add(7, "int", "byteSize", 4);
        Add(7, "vector", "params");
        Add(8, "Array", "Array");
        Add(9, "int", "size", 4);
        Add(9, "ComputeShaderParam", "data");
        AddString(10, "name");
        Add(10, "int", "type", 4);
        Add(10, "unsigned int", "offset", 4);
        Add(10, "unsigned int", "arraySize", 4);
        Add(10, "unsigned int", "rowCount", 4);
        Add(10, "unsigned int", "colCount", 4);
        Add(4, "bool", "resourcesResolved", 1, 0x4000);

        return new TypeTree { m_Nodes = nodes };
    }

    private static byte[] WordsToBytes(uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static void WriteAlignedString(BinaryWriter bw, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        long rem = bw.BaseStream.Position & 3L;
        if (rem != 0)
        {
            for (long i = 0; i < 4 - rem; i++)
            {
                bw.Write((byte)0);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint GetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSizeDelegate(nint blob);

    private static byte[] CompileHlslComputeShaderForTest(string hlsl, string entryPoint, string target)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(src, (nuint)src.Length, null, 0, 0, entryPoint, target, 0, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string errText = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)).TrimEnd('\0') : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile failed: {errText}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (codeBlob != 0) Marshal.Release(codeBlob);
            if (errBlob != 0) Marshal.Release(errBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * nint.Size));
        nint ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        var bytes = new byte[len];
        if (len > 0)
        {
            Marshal.Copy(ptr, bytes, 0, len);
        }
        return bytes;
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        [In] byte[] srcData,
        nuint srcDataSize,
        string? sourceName,
        nint defines,
        nint include,
        string entryPoint,
        string target,
        uint flags1,
        uint flags2,
        out nint code,
        out nint errorMsgs);
}
