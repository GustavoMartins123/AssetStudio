#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ComputeShaderFmt26To28AndDxilSm6Tests
{
    // Real DXC-compiled SM 6.0 / SM 6.6 DXIL binaries (GZip + Base64) for deterministic,
    // dependency-free verification on Windows and Linux.
    private const string Vs60SampleLevelGzipBase64 =
        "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";

    private const string Ps60AllSampleOpsDerivDiscardGzipBase64 =
        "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";

    private const string Cs60BuffersAtomicsGzipBase64 =
        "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";

    private const string Ps66BindlessGzipBase64 =
        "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";

    private const string Cs66BindlessGzipBase64 =
        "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";

    private static VulkanShaderTargetProfile CreateFullSm66Profile() => new(
        TargetApiVersion: 0x00402000u,
        MaxSpirVVersion: 0x00010500u,
        SupportsBindlessTextures: true,
        SupportsClipControlZeroToOne: true,
        SupportsGeometryShader: false,
        SupportsTessellationShader: false,
        SupportsFragmentStoresAndAtomics: true,
        SupportsImageCubeArray: true,
        SupportsShaderOutputLayer: true);

    private static byte[] DecodeGzipBase64(string gzBase64)
    {
        byte[] compressed = Convert.FromBase64String(gzBase64);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static List<(uint Opcode, uint[] Words)> DecodeSpirVInstructions(byte[] spirvBytes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirvBytes.AsSpan());
        var list = new List<(uint Opcode, uint[] Words)>();
        int cursor = 5;
        while (cursor < words.Length)
        {
            uint hdr = words[cursor];
            int len = (int)(hdr >> 16);
            uint op = hdr & 0xFFFFu;
            list.Add((op, words.Slice(cursor, len).ToArray()));
            cursor += len;
        }
        return list;
    }

    // 1. ComputeShaderInspector exact binary schemas: 6000.5 (4B), 6000.7 fmt 26 (8B), 7000.0 fmt 28 (12B)

    [Fact]
    public void ComputeShaderInspector_ParsesUnity6000_5_6000_7_Fmt26_And_7000_0_Fmt28_WithZeroTrailingBytes()
    {
        byte[] dxilCompute = DecodeGzipBase64(Cs60BuffersAtomicsGzipBase64);
        byte[] guid7000 = Convert.FromHexString("dcdd44d6727a9345a2db15882e067b21");
        const long localId7000 = 7200000L;

        // Unity 6000.5 (format 23, 4-byte bindPoint + 4-byte samplerBindPoint + texDimension + resType, 8-byte SamplerParameter)
        byte[] payload6000_5 = BuildModernComputePayload(
            bindingBytes: 4,
            hasResType: true,
            includeAssetGuidTrailer: false,
            dxilCompute);
        var rep6000_5 = ComputeShaderInspector.InspectBytes(payload6000_5, [6000, 5, 10, 1], "CS_Fmt23");
        Assert.True(rep6000_5.Success, FormatDiagnostics(rep6000_5));
        Assert.Equal(0L, rep6000_5.TrailingBytes);
        Assert.Equal(payload6000_5.LongLength, rep6000_5.BytesConsumed);
        Assert.False(rep6000_5.ParsedWithTypeTreeFallback);
        AssertStandardKernelMetadata(rep6000_5, expectedEncodedTex: 0u, expectedExtraTex: 0u, expectedResType: 1);

        // Unity 6000.7 (format 26, 8-byte Binding{m_EncodedData, m_Slot} + texDimension + resType, 12-byte SamplerParameter)
        byte[] payload6000_7 = BuildModernComputePayload(
            bindingBytes: 8,
            hasResType: true,
            includeAssetGuidTrailer: false,
            dxilCompute);
        var rep6000_7 = ComputeShaderInspector.InspectBytes(payload6000_7, [6000, 7, 1, 1], "CS_Fmt26");
        Assert.True(rep6000_7.Success, FormatDiagnostics(rep6000_7));
        Assert.Equal(0L, rep6000_7.TrailingBytes);
        Assert.Equal(payload6000_7.LongLength, rep6000_7.BytesConsumed);
        Assert.False(rep6000_7.ParsedWithTypeTreeFallback);
        Assert.Null(rep6000_7.AssetGuid);
        AssertStandardKernelMetadata(rep6000_7, expectedEncodedTex: 0x00010002u, expectedExtraTex: 0u, expectedResType: 1);

        // Unity 7000.0 (format 28, 12-byte Binding{m_EncodedData, m_Slot, m_ExtraData} + texDimension without resType, 16-byte SamplerParameter, 24-byte GUID trailer)
        byte[] payload7000_0 = BuildModernComputePayload(
            bindingBytes: 12,
            hasResType: false,
            includeAssetGuidTrailer: true,
            dxilCompute,
            guidBytes: guid7000,
            localFileId: localId7000);
        var rep7000_0 = ComputeShaderInspector.InspectBytes(payload7000_0, [7000, 0, 0, 22], "CS_Fmt28");
        Assert.True(rep7000_0.Success, FormatDiagnostics(rep7000_0));
        Assert.Equal(0L, rep7000_0.TrailingBytes);
        Assert.Equal(payload7000_0.LongLength, rep7000_0.BytesConsumed);
        Assert.False(rep7000_0.ParsedWithTypeTreeFallback);
        Assert.Equal("dcdd44d6727a9345a2db15882e067b21", rep7000_0.AssetGuid);
        Assert.Equal(localId7000, rep7000_0.AssetLocalIdentifierInFile);
        AssertStandardKernelMetadata(rep7000_0, expectedEncodedTex: 0x30012000u, expectedExtraTex: 0x000000A5u, expectedResType: 0);

        // Verify .compute HLSL reconstruction and SerializedComputeShaderPreview on all 3 formats
        foreach (var (rep, ver, rawPayload) in new[]
        {
            (rep6000_5, new[] { 6000, 5, 10, 1 }, payload6000_5),
            (rep6000_7, new[] { 6000, 7, 1, 1 }, payload6000_7),
            (rep7000_0, new[] { 7000, 0, 0, 22 }, payload7000_0)
        })
        {
            string reconstructed = ComputeShaderExporter.ReconstructComputeShader(rep);
            Assert.Contains("#pragma kernel CSMain", reconstructed, StringComparison.Ordinal);
            Assert.Contains("[numthreads(8, 8, 1)]", reconstructed, StringComparison.Ordinal);
            Assert.Contains("_SourceTex", reconstructed, StringComparison.Ordinal);
            Assert.Contains("_RawOut", reconstructed, StringComparison.Ordinal);
            Assert.Contains("sampler_LinearClamp", reconstructed, StringComparison.Ordinal);

            var preview = SerializedComputeShaderPreview.ReadFromPayload(rep.Name, ver, rawPayload);
            Assert.Contains("CSMain", preview.GetKernelNames());
            var kernel = preview.GetKernel("CSMain");
            Assert.Equal(8u, kernel.ThreadsX);
            Assert.Equal(8u, kernel.ThreadsY);
            Assert.Equal(1u, kernel.ThreadsZ);
            Assert.Equal(ShaderIrFormat.Dxil, kernel.IrFormat);
        }
    }

    [Fact]
    public void ComputeShaderInspector_FormatVersion26And28Objects_ResolveViaSerializedFileHeaderAndFailClosedOnCorruption()
    {
        byte[] dxilCompute = DecodeGzipBase64(Cs60BuffersAtomicsGzipBase64);

        byte[] payloadFmt26 = BuildModernComputePayload(bindingBytes: 8, hasResType: true, includeAssetGuidTrailer: false, dxilCompute);
        var (cs26, sf26) = CreateInMemoryComputeShader("CS_ObjFmt26", [6000, 7, 1, 1], (SerializedFileFormatVersion)26, payloadFmt26);
        using (sf26.reader)
        {
            var rep26 = ComputeShaderInspector.TryInspect(cs26);
            Assert.True(rep26.Success, FormatDiagnostics(rep26));
            Assert.Equal(0L, rep26.TrailingBytes);
            Assert.False(rep26.ParsedWithTypeTreeFallback);
            Assert.Equal(1, rep26.TotalKernelParentCount);
            Assert.Equal(1, rep26.TotalUniqueVariantCount);
        }

        byte[] payloadFmt28 = BuildModernComputePayload(bindingBytes: 12, hasResType: false, includeAssetGuidTrailer: true, dxilCompute);
        var (cs28, sf28) = CreateInMemoryComputeShader("CS_ObjFmt28", [7000, 0, 0, 22], SerializedFileFormatVersion.SharedTypeTrees, payloadFmt28);
        using (sf28.reader)
        {
            var rep28 = ComputeShaderInspector.TryInspect(cs28);
            Assert.True(rep28.Success, FormatDiagnostics(rep28));
            Assert.Equal(0L, rep28.TrailingBytes);
            Assert.False(rep28.ParsedWithTypeTreeFallback);
            Assert.NotNull(rep28.AssetGuid);
            Assert.Equal(7200000L, rep28.AssetLocalIdentifierInFile);
        }

        // Cross-version mismatch (format 26 payload fed as 6000.5) must fail cleanly.
        var wrongVer = ComputeShaderInspector.InspectBytes(payloadFmt26, [6000, 5, 10, 1], "WrongVer");
        Assert.False(wrongVer.Success);
        Assert.Contains(wrongVer.Diagnostics, d => d.Severity == ComputeShaderDiagnosticSeverity.Error);

        // Unexpected trailing bytes (12 bytes instead of 0 or 24) on 7000.0 must fail closed.
        byte[] badTrail = payloadFmt28.Concat(new byte[12]).ToArray();
        var badRep = ComputeShaderInspector.InspectBytes(badTrail, [7000, 0, 0, 22], "BadTrail7000");
        Assert.False(badRep.Success);
        Assert.Equal(12L, badRep.TrailingBytes);
        Assert.Contains(badRep.Diagnostics, d => d.Code == "ComputeShaderTrailingBytes" && d.Severity == ComputeShaderDiagnosticSeverity.Error);
    }

    // 2. DXIL SM 6.x Graphics Stages (vs_6_0 / ps_6_0), Sampling, Derivatives, Discard

    [Fact]
    public void DxilToSpirV_Vertex60_And_Pixel60_LowerInputsOutputsAllSampleOpsDerivativesAndDiscard()
    {
        // Vertex SM 6.0: ExecutionModel Vertex (0), loadInput, storeOutput, SV_VertexID, sampleLevel
        byte[] vsDxil = DecodeGzipBase64(Vs60SampleLevelGzipBase64);
        var vsProg = DxilProgramParser.Parse(vsDxil);
        Assert.Equal(DxilShaderKind.Vertex, vsProg.Reflection.ShaderKind);
        Assert.Equal(6, vsProg.Reflection.ShaderModelMajor);

        byte[] vsSpv = DxilToSpirVTranslator.Translate(vsProg, VulkanShaderTargetProfile.DefaultVulkan11);
        var vsSummary = DxilToSpirVTranslator.ValidateSpirVWords(vsSpv);
        Assert.Contains(0u, vsSummary.ExecutionModels); // Vertex
        Assert.True(vsSummary.FunctionCount == 1 && vsSummary.BasicBlockCount >= 1);

        var vsOps = DecodeSpirVInstructions(vsSpv);
        Assert.Contains(vsOps, i => i.Opcode == 88u); // OpImageSampleExplicitLod (SampleLevel)
        Assert.Contains(vsOps, i => i.Opcode == 71u && i.Words.Length >= 4 && i.Words[2] == 11u && i.Words[3] == 42u); // BuiltIn VertexIndex
        using (var ms = new MemoryStream(vsSpv))
        {
            var spvMod = SpirV.Module.ReadFrom(ms);
            Assert.True(spvMod.Instructions.Count > 20);
        }

        // Pixel SM 6.0: ExecutionModel Fragment (4), all 6 sample variants, coarse/fine derivatives, discard, GetDimensions
        byte[] psDxil = DecodeGzipBase64(Ps60AllSampleOpsDerivDiscardGzipBase64);
        var psProg = DxilProgramParser.Parse(psDxil);
        Assert.Equal(DxilShaderKind.Pixel, psProg.Reflection.ShaderKind);

        byte[] psSpv = DxilToSpirVTranslator.Translate(psProg, VulkanShaderTargetProfile.DefaultVulkan11);
        var psSummary = DxilToSpirVTranslator.ValidateSpirVWords(psSpv);
        Assert.Contains(4u, psSummary.ExecutionModels); // Fragment
        Assert.Contains(7u, psSummary.ExecutionModes);  // OriginUpperLeft
        Assert.Contains(50u, psSummary.Capabilities);   // ImageQuery
        Assert.Contains(51u, psSummary.Capabilities);   // DerivativeControl

        var psOps = DecodeSpirVInstructions(psSpv);
        Assert.Contains(psOps, i => i.Opcode == 87u);  // OpImageSampleImplicitLod (Sample / SampleBias)
        Assert.Contains(psOps, i => i.Opcode == 88u);  // OpImageSampleExplicitLod (SampleLevel / SampleGrad)
        Assert.Contains(psOps, i => i.Opcode == 89u);  // OpImageSampleDrefImplicitLod (SampleCmp)
        Assert.Contains(psOps, i => i.Opcode == 90u);  // OpImageSampleDrefExplicitLod (SampleCmpLevelZero)
        Assert.Contains(psOps, i => i.Opcode == 103u); // OpImageQuerySizeLod (GetDimensions)
        Assert.Contains(psOps, i => i.Opcode == 105u); // OpImageQueryLevels
        Assert.Contains(psOps, i => i.Opcode == 210u); // OpDPdxFine
        Assert.Contains(psOps, i => i.Opcode == 211u); // OpDPdyFine
        Assert.Contains(psOps, i => i.Opcode == 213u); // OpDPdxCoarse
        Assert.Contains(psOps, i => i.Opcode == 214u); // OpDPdyCoarse
        Assert.Contains(psOps, i => i.Opcode == 252u); // OpKill (discard)

        using (var ms = new MemoryStream(psSpv))
        {
            var spvMod = SpirV.Module.ReadFrom(ms);
            Assert.True(spvMod.Instructions.Count > 40);
        }
    }

    // 3. DXIL SM 6.x Typed Buffers, Raw/Structured Buffers, UAV GetDimensions, and Atomics

    [Fact]
    public void DxilToSpirV_TypedRawStructuredBuffers_UavGetDimensions_AndAllAtomics_LowerAndValidate()
    {
        byte[] csDxil = DecodeGzipBase64(Cs60BuffersAtomicsGzipBase64);
        var csProg = DxilProgramParser.Parse(csDxil);
        Assert.Equal(DxilShaderKind.Compute, csProg.Reflection.ShaderKind);

        // Default Vulkan 1.1 profile (typed buffers disabled) fails closed honestly
        var defaultEx = Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(csProg, VulkanShaderTargetProfile.DefaultVulkan11));
        Assert.Contains("typed buffer", defaultEx.Message, StringComparison.OrdinalIgnoreCase);

        // Full SM 6.x profile lowers TypedBuffer, RawBuffer, StructuredBuffer, UAV GetDimensions, and all atomics
        byte[] csSpv = DxilToSpirVTranslator.Translate(csProg, CreateFullSm66Profile());
        var summary = DxilToSpirVTranslator.ValidateSpirVWords(csSpv);
        Assert.Contains(5u, summary.ExecutionModels); // GLCompute
        Assert.Contains(17u, summary.ExecutionModes); // LocalSize
        Assert.Contains(46u, summary.Capabilities);   // SampledBuffer
        Assert.Contains(47u, summary.Capabilities);   // ImageBuffer
        Assert.Contains(50u, summary.Capabilities);   // ImageQuery
        Assert.Contains(56u, summary.Capabilities);   // StorageImageWriteWithoutFormat

        var ops = DecodeSpirVInstructions(csSpv);
        Assert.Contains(ops, i => i.Opcode == 95u);  // OpImageFetch (Buffer<float4>)
        Assert.Contains(ops, i => i.Opcode == 99u);  // OpImageWrite (RWBuffer<float4> & RWTexture2D)
        Assert.Contains(ops, i => i.Opcode == 103u); // OpImageQuerySizeLod (SRV Texture2D)
        Assert.Contains(ops, i => i.Opcode == 104u); // OpImageQuerySize (UAV Texture2D & TypedBuffer)
        Assert.Contains(ops, i => i.Opcode == 68u);  // OpArrayLength (RawBuffer & StructuredBuffer)
        Assert.Contains(ops, i => i.Opcode == 234u); // OpAtomicIAdd
        Assert.Contains(ops, i => i.Opcode == 240u); // OpAtomicAnd
        Assert.Contains(ops, i => i.Opcode == 241u); // OpAtomicOr
        Assert.Contains(ops, i => i.Opcode == 242u); // OpAtomicXor
        Assert.Contains(ops, i => i.Opcode == 237u); // OpAtomicUMin
        Assert.Contains(ops, i => i.Opcode == 239u); // OpAtomicUMax
        Assert.Contains(ops, i => i.Opcode == 229u); // OpAtomicExchange
        Assert.Contains(ops, i => i.Opcode == 230u); // OpAtomicCompareExchange

        using var ms = new MemoryStream(csSpv);
        var spvMod = SpirV.Module.ReadFrom(ms);
        Assert.True(spvMod.Instructions.Count > 80);
    }

    // 4. DXIL SM 6.6 Dynamic Descriptor Heaps (CreateHandleFromHeap + AnnotateHandle + NonUniformEXT)

    [Fact]
    public void DxilToSpirV_Sm66DynamicDescriptorHeap_PixelAndCompute_LowerToDescriptorIndexingAndFailClosedWhenDisabled()
    {
        byte[] ps66Dxil = DecodeGzipBase64(Ps66BindlessGzipBase64);
        var ps66Prog = DxilProgramParser.Parse(ps66Dxil);
        Assert.Equal(DxilShaderKind.Pixel, ps66Prog.Reflection.ShaderKind);
        Assert.Equal(6, ps66Prog.Reflection.ShaderModelMinor);
        Assert.True(ps66Prog.Reflection.UsesDynamicDescriptorHeaps);
        Assert.True(ps66Prog.Reflection.DynamicHeapAccesses.Count >= 3);
        Assert.Contains(ps66Prog.Reflection.DynamicHeapAccesses, a => !a.IsSamplerHeap && a.IsNonUniform);
        Assert.Contains(ps66Prog.Reflection.DynamicHeapAccesses, a => a.IsSamplerHeap && a.IsNonUniform);

        // Fail-closed on DefaultVulkan11 (bindless disabled)
        var psFail = Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(ps66Prog, VulkanShaderTargetProfile.DefaultVulkan11));
        Assert.Contains("CreateHandleFromHeap", psFail.Message, StringComparison.Ordinal);
        Assert.Contains("UsesDynamicDescriptorHeaps", psFail.Message, StringComparison.Ordinal);

        // Lower cleanly when descriptor indexing is enabled
        byte[] ps66Spv = DxilToSpirVTranslator.Translate(ps66Prog, CreateFullSm66Profile());
        var psSummary = DxilToSpirVTranslator.ValidateSpirVWords(ps66Spv);
        Assert.Contains("SPV_EXT_descriptor_indexing", psSummary.Extensions);
        Assert.Contains(4u, psSummary.ExecutionModels);     // Fragment
        Assert.Contains(5301u, psSummary.Capabilities);     // ShaderNonUniform
        Assert.Contains(5302u, psSummary.Capabilities);     // RuntimeDescriptorArray
        Assert.Contains(5306u, psSummary.Capabilities);     // UniformBufferArrayNonUniformIndexing
        Assert.Contains(5307u, psSummary.Capabilities);     // SampledImageArrayNonUniformIndexing

        var psOps = DecodeSpirVInstructions(ps66Spv);
        Assert.Contains(psOps, i => i.Opcode == 29u); // OpTypeRuntimeArray
        Assert.Contains(psOps, i => i.Opcode == 71u && i.Words.Length >= 3 && i.Words[2] == 5300u); // OpDecorate NonUniform
        Assert.Contains(psOps, i => i.Opcode == 87u); // OpImageSampleImplicitLod
        using (var ms = new MemoryStream(ps66Spv))
        {
            var spvMod = SpirV.Module.ReadFrom(ms);
            Assert.True(spvMod.Instructions.Count > 30);
        }

        // Compute SM 6.6 with ResourceDescriptorHeap (Texture2D + RWStructuredBuffer + RWTexture2D) + SamplerDescriptorHeap + InterlockedAdd
        byte[] cs66Dxil = DecodeGzipBase64(Cs66BindlessGzipBase64);
        var cs66Prog = DxilProgramParser.Parse(cs66Dxil);
        Assert.Equal(DxilShaderKind.Compute, cs66Prog.Reflection.ShaderKind);
        Assert.True(cs66Prog.Reflection.UsesDynamicDescriptorHeaps);

        var csFail = Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(cs66Prog, VulkanShaderTargetProfile.DefaultVulkan11));
        Assert.Contains("CreateHandleFromHeap", csFail.Message, StringComparison.Ordinal);

        byte[] cs66Spv = DxilToSpirVTranslator.Translate(cs66Prog, CreateFullSm66Profile());
        var csSummary = DxilToSpirVTranslator.ValidateSpirVWords(cs66Spv);
        Assert.Contains("SPV_EXT_descriptor_indexing", csSummary.Extensions);
        Assert.Contains(5u, csSummary.ExecutionModels);     // GLCompute
        Assert.Contains(5301u, csSummary.Capabilities);     // ShaderNonUniform
        Assert.Contains(5302u, csSummary.Capabilities);     // RuntimeDescriptorArray
        Assert.Contains(5307u, csSummary.Capabilities);     // SampledImageArrayNonUniformIndexing
        Assert.Contains(5308u, csSummary.Capabilities);     // StorageBufferArrayNonUniformIndexing
        Assert.Contains(5309u, csSummary.Capabilities);     // StorageImageArrayNonUniformIndexing

        var csOps = DecodeSpirVInstructions(cs66Spv);
        Assert.Contains(csOps, i => i.Opcode == 29u);  // OpTypeRuntimeArray
        Assert.Contains(csOps, i => i.Opcode == 88u);  // OpImageSampleExplicitLod
        Assert.Contains(csOps, i => i.Opcode == 99u);  // OpImageWrite
        Assert.Contains(csOps, i => i.Opcode == 234u); // OpAtomicIAdd
        Assert.Contains(csOps, i => i.Opcode == 71u && i.Words.Length >= 3 && i.Words[2] == 5300u); // OpDecorate NonUniform
        using (var ms = new MemoryStream(cs66Spv))
        {
            var spvMod = SpirV.Module.ReadFrom(ms);
            Assert.True(spvMod.Instructions.Count > 30);
        }
    }

    // 5. Fail-Closed Unknown DXIL Opcode & Strict SPIR-V Structural Validator Negative Tests

    [Fact]
    public void DxilToSpirV_UnknownOpcodeFailsClosed_AndSpirVValidatorRejectsMalformedModules()
    {
        // Build a minimal synthetic DXIL program invoking unknown opcode 9999
        var mod = new LlvmModule();
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = 0, MemberTypeIds = [] });
        mod.Types.Add(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = 0, MemberTypeIds = [1] });

        var fn = new LlvmFunction { Id = 0, TypeId = 2, Name = "main", IsDeclaration = false };
        var intrinsicDecl = new LlvmFunction { Id = 1, TypeId = 3, Name = "dx.op.unknownIntrinsic", IsDeclaration = true };
        mod.Functions.Add(fn);
        mod.Functions.Add(intrinsicDecl);

        fn.LocalValues.Add(fn); // 0
        fn.LocalValues.Add(intrinsicDecl); // 1
        fn.LocalValues.Add(new LlvmConstantInt { Id = 2, TypeId = 1, SignedValue = 9999 }); // 2

        var bb = new LlvmBasicBlock { Index = 0 };
        bb.Instructions.Add(new LlvmInstruction
        {
            Id = -1,
            TypeId = 0,
            InstKind = LlvmInstKind.Call,
            CalleeValueId = 1,
            OperandValueIds = [2]
        });
        bb.Instructions.Add(new LlvmInstruction
        {
            Id = -1,
            TypeId = 0,
            InstKind = LlvmInstKind.Ret
        });
        fn.BasicBlocks.Add(bb);

        var header = new DxilProgramHeader(DxilShaderKind.Compute, 6, 6, 1, 1, 6, 16, 4);
        var container = new DxilContainer(header, [], [], [], [], null, null, null, 0, null);
        var refl = new DxilReflectionInfo(
            DxilShaderKind.Compute, DxbcShaderStage.Compute, 6, 6, 1, 6, "main", 1, 1, 1, 0,
            [], [], [], [], [], [], []);
        var prog = new DxilProgram(container, mod, fn, refl);

        var unknownEx = Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(prog, CreateFullSm66Profile()));
        Assert.Contains("9999", unknownEx.Message, StringComparison.Ordinal);

        // Negative SPIR-V structural validator checks
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(new byte[16], out _, out _)); // too short
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(new byte[21], out _, out _)); // unaligned

        byte[] validSpv = DxilToSpirVTranslator.Translate(
            DxilProgramParser.Parse(DecodeGzipBase64(Vs60SampleLevelGzipBase64)),
            VulkanShaderTargetProfile.DefaultVulkan11);
        Assert.True(DxilToSpirVTranslator.TryValidateSpirVWords(validSpv, out _, out _));

        // Corrupt magic
        byte[] badMagic = validSpv.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badMagic.AsSpan(0, 4), 0xDEADBEEFu);
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(badMagic, out string? errMagic, out _));
        Assert.Contains("magic", errMagic!, StringComparison.OrdinalIgnoreCase);

        // Corrupt bound so result IDs exceed bound
        byte[] badBound = validSpv.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badBound.AsSpan(12, 4), 2u);
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(badBound, out string? errBound, out _));
        Assert.Contains("bound", errBound!, StringComparison.OrdinalIgnoreCase);

        // Truncate OpFunctionEnd
        byte[] missingFnEnd = validSpv[..^4];
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(missingFnEnd, out string? errFnEnd, out _));
        Assert.Contains("OpFunctionEnd", errFnEnd!, StringComparison.Ordinal);

        // Duplicate result ID
        uint[] dupWords =
        [
            0x07230203u, 0x00010000u, 0u, 10u, 0u,
            (2u << 16) | 17u, 1u,          // OpCapability Shader
            (3u << 16) | 14u, 0u, 1u,      // OpMemoryModel Logical GLSL450
            (2u << 16) | 19u, 1u,          // OpTypeVoid %1
            (2u << 16) | 20u, 1u           // OpTypeBool %1 (duplicate ID!)
        ];
        byte[] dupBytes = MemoryMarshal.AsBytes(dupWords.AsSpan()).ToArray();
        Assert.False(DxilToSpirVTranslator.TryValidateSpirVWords(dupBytes, out string? errDup, out _));
        Assert.Contains("Duplicate", errDup!, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertStandardKernelMetadata(
        ComputeShaderInspectionReport rep,
        uint expectedEncodedTex,
        uint expectedExtraTex,
        int expectedResType)
    {
        Assert.Single(rep.Variants);
        var variant = rep.Variants[0];
        Assert.Equal(ComputeShaderRenderer.Direct3D12, variant.TargetRenderer);
        Assert.True(variant.ResourcesResolved);
        Assert.Single(variant.KernelParents);

        var parent = variant.KernelParents[0];
        Assert.Equal("CSMain", parent.Name);
        Assert.Equal(["USE_FAST_PATH"], parent.LocalKeywords);
        Assert.Single(parent.UniqueVariants);

        var kv = parent.UniqueVariants[0];
        Assert.Equal(8u, kv.ThreadGroupSizeX);
        Assert.Equal(8u, kv.ThreadGroupSizeY);
        Assert.Equal(1u, kv.ThreadGroupSizeZ);
        Assert.Equal(ComputeShaderBytecodeFormat.Dxil, kv.BytecodeFormat);

        Assert.Single(kv.ConstantBuffers);
        Assert.Equal("$Globals", kv.ConstantBuffers[0].Name);
        Assert.Equal(0, kv.ConstantBuffers[0].Slot);
        Assert.NotNull(kv.ConstantBuffers[0].ConstantBufferLayout);

        Assert.Single(kv.Textures);
        Assert.Equal("_SourceTex", kv.Textures[0].Name);
        Assert.Equal(0, kv.Textures[0].Slot);
        Assert.Equal(3, kv.Textures[0].SecondaryBindPoint);
        Assert.Equal(2, kv.Textures[0].TextureDimension);
        Assert.Equal(expectedResType, kv.Textures[0].ResourceType);
        Assert.Equal(expectedEncodedTex, kv.Textures[0].BindingEncodedData);
        Assert.Equal(expectedExtraTex, kv.Textures[0].BindingExtraData);

        Assert.Single(kv.BuiltinSamplers);
        Assert.Equal(0, kv.BuiltinSamplers[0].Slot);
        Assert.Equal("sampler_LinearClamp", kv.BuiltinSamplers[0].HlslSamplerName);

        Assert.Single(kv.InBuffers);
        Assert.Equal("_RawIn", kv.InBuffers[0].Name);
        Assert.Equal(2, kv.InBuffers[0].Slot);

        Assert.Single(kv.OutBuffers);
        Assert.Equal("_RawOut", kv.OutBuffers[0].Name);
        Assert.Equal(1, kv.OutBuffers[0].Slot);
    }

    private static string FormatDiagnostics(ComputeShaderInspectionReport rep) =>
        string.Join("; ", rep.Diagnostics.Select(static d => $"{d.Code}@{d.StreamOffset}:{d.Message}"));

    private static byte[] BuildModernComputePayload(
        int bindingBytes,
        bool hasResType,
        bool includeAssetGuidTrailer,
        byte[] kernelCode,
        byte[]? guidBytes = null,
        long localFileId = 7200000L)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        void WriteAlignedStr(string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            int pad = (4 - (utf8.Length & 3)) & 3;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
        }

        void WriteBinding(uint enc, int slot, uint extra)
        {
            if (bindingBytes == 4)
            {
                bw.Write(slot);
            }
            else if (bindingBytes == 8)
            {
                bw.Write(enc);
                bw.Write(slot);
            }
            else
            {
                bw.Write(enc);
                bw.Write(slot);
                bw.Write(extra);
            }
        }

        void WriteResource(string name, string gen, uint enc, int slot, uint extra, uint smpEnc, int smpSlot, int texDim, int resType)
        {
            WriteAlignedStr(name);
            WriteAlignedStr(gen);
            WriteBinding(enc, slot, extra);
            WriteBinding(smpEnc, smpSlot, 0u);
            bw.Write(texDim);
            if (hasResType) bw.Write(resType);
        }

        uint texEnc = bindingBytes == 12 ? 0x30012000u : (bindingBytes == 8 ? 0x00010002u : 0u);
        uint texExtra = bindingBytes == 12 ? 0x000000A5u : 0u;
        uint bufInEnc = bindingBytes == 12 ? 0x10012000u : 0u;
        uint bufOutEnc = bindingBytes == 12 ? 0x10032000u : 0u;
        uint smpEnc = bindingBytes == 12 ? 0x50012000u : 0u;

        // variants count = 1
        bw.Write(1);
        bw.Write((int)ComputeShaderRenderer.Direct3D12);
        bw.Write(2); // targetLevel

        // kernels (ComputeShaderKernelParent) count = 1
        bw.Write(1);
        WriteAlignedStr("CSMain");
        bw.Write(1); // uniqueVariants count

        // uniqueVariant[0]
        bw.Write(1); bw.Write(0u); // cbVariantIndices
        bw.Write(1); WriteResource("$Globals", "", 0u, 0, 0u, 0u, -1, -1, 0); // cbs
        bw.Write(1); WriteResource("_SourceTex", "", texEnc, 0, texExtra, smpEnc, 3, 2, 1); // textures
        bw.Write(1); bw.Write(0x55u); WriteBinding(smpEnc, 0, 0u); // builtinSamplers (LinearClamp)
        bw.Write(1); WriteResource("_RawIn", "", bufInEnc, 2, 0u, 0u, -1, -1, 1); // inBuffers
        bw.Write(1); WriteResource("_RawOut", "", bufOutEnc, 1, 0u, 0u, -1, -1, 1); // outBuffers

        // code
        bw.Write(kernelCode.Length);
        bw.Write(kernelCode);
        int codePad = (4 - (kernelCode.Length & 3)) & 3;
        for (int i = 0; i < codePad; i++) bw.Write((byte)0);

        // threadGroupSize = [8, 8, 1]
        bw.Write(3); bw.Write(8u); bw.Write(8u); bw.Write(1u);
        bw.Write(0x4001L); // requirements

        // variantIndices map
        bw.Write(1);
        WriteAlignedStr("");
        bw.Write(0u);

        // globalKeywords, localKeywords, dynamicKeywords
        bw.Write(0);
        bw.Write(1); WriteAlignedStr("USE_FAST_PATH");
        bw.Write(0);

        // constantBuffers
        bw.Write(1);
        WriteAlignedStr("$Globals");
        bw.Write(16);
        bw.Write(1);
        WriteAlignedStr("_Scale");
        bw.Write(0); // Float
        bw.Write(0u); bw.Write(0u); bw.Write(1u); bw.Write(1u);

        // resourcesResolved = true + align
        bw.Write((byte)1);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);

        if (includeAssetGuidTrailer)
        {
            byte[] g = guidBytes ?? Enumerable.Range(1, 16).Select(static x => (byte)x).ToArray();
            bw.Write(g, 0, 16);
            bw.Write(localFileId);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static (ComputeShader Asset, SerializedFile File) CreateInMemoryComputeShader(
        string name,
        int[] unityVersion,
        SerializedFileFormatVersion formatVersion,
        byte[] variantsPayload)
    {
        using var objMs = new MemoryStream();
        using (var bw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            bw.Write(nameBytes.Length);
            bw.Write(nameBytes);
            int pad = (4 - (nameBytes.Length & 3)) & 3;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
            bw.Write(variantsPayload);
        }
        byte[] objectBytes = objMs.ToArray();

        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.header = new SerializedFileHeader { m_Version = formatVersion };
        sf.version = unityVersion;
        sf.unityVersion = string.Join(".", unityVersion);
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.reader = new FileReader($"{name}.assets", new MemoryStream(objectBytes))
        {
            Endian = EndianType.LittleEndian
        };

        var info = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)objectBytes.Length,
            m_PathID = 1001,
            classID = (int)ClassIDType.ComputeShader
        };
        sf.ObjectInfoDic[info.m_PathID] = info;

        var objReader = new ObjectReader(sf.reader, sf, info);
        var cs = new ComputeShader(objReader);
        return (cs, sf);
    }
}
