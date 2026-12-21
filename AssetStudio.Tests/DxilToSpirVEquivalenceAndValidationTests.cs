#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class DxilToSpirVEquivalenceAndValidationTests
{
    private static VulkanShaderTargetProfile CreateSm66Profile() => new(
        TargetApiVersion: VulkanApi.VK_API_VERSION_1_2,
        MaxSpirVVersion: SpirVConstants.Version15,
        SupportsBindlessTextures: true,
        SupportsClipControlZeroToOne: true,
        SupportsGeometryShader: false,
        SupportsTessellationShader: false,
        SupportsFragmentStoresAndAtomics: true,
        SupportsImageCubeArray: true,
        SupportsShaderOutputLayer: true);

    [Fact]
    public void RealDxilCorpusAndDxcBinaries_AreDeterministicValidReflectableAndCrossChecked()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string corpusDir = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Corpus", "dxil-sm6");
        string[] validCorpusFiles =
        [
            "vs_6_0_sample_level.bin",
            "ps_6_0_samples_deriv_discard.bin",
            "cs_6_0_buffers_atomics.bin",
            "ps_6_6_bindless_heap.bin",
            "cs_6_6_bindless_heap.bin"
        ];

        var reflector = CreatePermissiveReflector();
        var profiles = new (string Name, VulkanShaderTargetProfile Profile)[]
        {
            ("DefaultVulkan11", VulkanShaderTargetProfile.DefaultVulkan11),
            ("Sm66Enabled", CreateSm66Profile())
        };

        var allBinaries = new List<(string Label, byte[] Bytes)>();
        foreach (string file in validCorpusFiles)
        {
            allBinaries.Add(($"Corpus/{file}", File.ReadAllBytes(Path.Combine(corpusDir, file))));
        }

        // Also validate all real DXC SM 6.0-6.6 GZip+Base64 binaries embedded in DxilSm6AndUnity7000ShaderTests
        // and ComputeShaderFmt26To28AndDxilSm6Tests.
        foreach (var (name, bytes) in ExtractEmbeddedGzipBase64Constants(typeof(DxilSm6AndUnity7000ShaderTests)))
        {
            allBinaries.Add(($"DxilSm6Tests/{name}", bytes));
        }
        foreach (var (name, bytes) in ExtractEmbeddedGzipBase64Constants(typeof(ComputeShaderFmt26To28AndDxilSm6Tests)))
        {
            allBinaries.Add(($"ComputeFmtTests/{name}", bytes));
        }

        int succeededCount = 0;
        int failClosedCount = 0;

        foreach (var (label, bytes) in allBinaries)
        {
            DxilProgram prog;
            try
            {
                prog = DxilProgramParser.Parse(bytes);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                failClosedCount++;
                continue;
            }

            foreach (var (profName, profile) in profiles)
            {
                byte[] spv1;
                try
                {
                    spv1 = DxilToSpirVTranslator.Translate(prog, profile);
                }
                catch (NotSupportedException)
                {
                    failClosedCount++;
                    continue;
                }

                byte[] spv2 = DxilToSpirVTranslator.Translate(prog, profile);
                Assert.True(spv1.AsSpan().SequenceEqual(spv2), $"Non-deterministic DXIL->SPIR-V output for {label} ({profName}).");

                ValidateDxilSpirVEndToEnd(spv1, prog.Reflection.Stage, profile.MaxSpirVVersion, reflector, $"{label}/{profName}");
                succeededCount++;
            }
        }

        Assert.True(succeededCount >= 29, $"Expected at least 29 successful DXIL translations across profiles, got {succeededCount}.");
        Assert.True(failClosedCount >= 12, $"Expected fail-closed negative DXIL cases, got {failClosedCount}.");
    }

    [Fact]
    public void SyntheticDxil_AllBinOpsCastsComparesAggregatesAtomicsAndMathIntrinsics_LowerAndValidate()
    {
        var reflector = CreatePermissiveReflector();
        var profile = CreateSm66Profile();

        // All BinOps (float incl. FRem, i1 bool, i32/i16 int incl. SDiv/SRem/AShr + sub-32 masking),
        //    all 10 Cast ops, all 16 FCmp (incl. ORD/UNO) & 10 ICmp, InsertValue/ExtractValue/ExtractElement/InsertElement,
        //    Fence, all 10 AtomicRmw ops, CmpXchg, and dx.op math/bitfield/dot/FP16.
        var builder = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int tVoid = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Void });
        int tI1 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int tI16 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 16 });
        int tI32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int tF16 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Half });
        int tF32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int tVec4I32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Vector, ElementTypeId = tI32, ElementCount = 4 });
        int tStruct2I32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tI32, tI32] });
        int tPtrWgI32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = tI32, AddressSpace = 3 });
        int tArrWg4I32 = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Array, ElementTypeId = tI32, ElementCount = 4 });
        int tPtrWgArr = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = tArrWg4I32, AddressSpace = 3 });

        int wgGlobalId = builder.AddWorkgroupGlobal("gsData", tPtrWgArr, tArrWg4I32);
        var bb = builder.AddBlock("entry");

        int c0 = builder.AddConstInt(tI32, 0);
        int c1 = builder.AddConstInt(tI32, 1);
        int c2 = builder.AddConstInt(tI32, 2);
        int c3 = builder.AddConstInt(tI32, 3);
        int c4 = builder.AddConstInt(tI32, 4);
        int cNeg7 = builder.AddConstInt(tI32, -7);
        int cI16A = builder.AddConstInt(tI16, 0x1234);
        int cI16B = builder.AddConstInt(tI16, 0x00FF);
        int cTrue = builder.AddConstInt(tI1, 1);
        int cFalse = builder.AddConstInt(tI1, 0);
        int cF1 = builder.AddConstFloat(tF32, 1.5f);
        int cF2 = builder.AddConstFloat(tF32, -2.25f);
        int cH1 = builder.AddConstFloat(tF16, 0.5f);

        // Float BinOps: FAdd(0), FSub(1), FMul(2), FDiv(4), FRem(6)
        foreach (uint subOp in new uint[] { 0, 1, 2, 4, 6 })
        {
            builder.Emit(bb, LlvmInstKind.BinOp, tF32, subOp, operands: [cF1, cF2]);
        }

        // Bool i1 BinOps: And(10), Or(11), Xor(12)
        foreach (uint subOp in new uint[] { 10, 11, 12 })
        {
            builder.Emit(bb, LlvmInstKind.BinOp, tI1, subOp, operands: [cTrue, cFalse]);
        }

        // Int32 & sub-32-bit i16 BinOps: 0..12
        foreach (uint subOp in new uint[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })
        {
            builder.Emit(bb, LlvmInstKind.BinOp, tI32, subOp, operands: [cNeg7, c3]);
            builder.Emit(bb, LlvmInstKind.BinOp, tI16, subOp, operands: [cI16A, cI16B]);
        }

        // All 10 Cast ops: TRUNC(0) i32->i1 & i32->i16, ZEXT(1), SEXT(2), FPTOUI(3), FPTOSI(4), UITOFP(5), SITOFP(6), FPTRUNC(7), FPEXT(8), BITCAST(11)
        int truncI1 = builder.Emit(bb, LlvmInstKind.Cast, tI1, 0, operands: [c1]);
        int truncI16 = builder.Emit(bb, LlvmInstKind.Cast, tI16, 0, operands: [cNeg7]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 1, operands: [truncI1]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 1, operands: [truncI16]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 2, operands: [truncI1]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 2, operands: [truncI16]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 3, operands: [cF1]);
        builder.Emit(bb, LlvmInstKind.Cast, tI32, 4, operands: [cF2]);
        builder.Emit(bb, LlvmInstKind.Cast, tF32, 5, operands: [c3]);
        builder.Emit(bb, LlvmInstKind.Cast, tF32, 6, operands: [cNeg7]);
        int f16Val = builder.Emit(bb, LlvmInstKind.Cast, tF16, 7, operands: [cF1]);
        builder.Emit(bb, LlvmInstKind.Cast, tF32, 8, operands: [f16Val]);
        builder.Emit(bb, LlvmInstKind.Cast, tF32, 8, operands: [cH1]);
        int bits = builder.Emit(bb, LlvmInstKind.Cast, tI32, 11, operands: [cF1]);
        builder.Emit(bb, LlvmInstKind.Cast, tF32, 11, operands: [bits]);

        // All 16 FCmp predicates (0..15 including ORD=7 and UNO=8) & all 10 ICmp predicates (32..41)
        for (uint p = 0; p <= 15; p++)
        {
            builder.Emit(bb, LlvmInstKind.Cmp, tI1, p, operands: [cF1, cF2]);
        }
        for (uint p = 32; p <= 41; p++)
        {
            builder.Emit(bb, LlvmInstKind.Cmp, tI1, p, operands: [cNeg7, c3]);
        }

        // InsertValue, ExtractValue, InsertElement, ExtractElement
        int undefStruct = builder.AddUndef(tStruct2I32);
        int insStruct0 = builder.Emit(bb, LlvmInstKind.InsertValue, tStruct2I32, 0, operands: [undefStruct, c1], indices: [0]);
        int insStruct1 = builder.Emit(bb, LlvmInstKind.InsertValue, tStruct2I32, 0, operands: [insStruct0, c2], indices: [1]);
        builder.Emit(bb, LlvmInstKind.ExtractValue, tI32, 0, operands: [insStruct1], indices: [1]);

        int undefVec = builder.AddUndef(tVec4I32);
        int insVec = builder.Emit(bb, LlvmInstKind.InsertElement, tVec4I32, 0, operands: [undefVec, c3, c2]);
        builder.Emit(bb, LlvmInstKind.ExtractElement, tI32, 0, operands: [insVec, c2]);

        // Fence, GEP on groupshared array, all 10 AtomicRmw ops, CmpXchg
        builder.Emit(bb, LlvmInstKind.Fence, tVoid, 0);
        int elemPtr = builder.Emit(bb, LlvmInstKind.Gep, tPtrWgI32, 0, operands: [wgGlobalId, c0, c1]);
        foreach (uint rmwOp in new uint[] { 0, 1, 2, 3, 5, 6, 7, 8, 9, 10 })
        {
            builder.Emit(bb, LlvmInstKind.AtomicRmw, tI32, rmwOp, operands: [elemPtr, c1]);
        }
        int cmpXchgRes = builder.Emit(bb, LlvmInstKind.CmpXchg, tStruct2I32, 0, operands: [elemPtr, c1, c2]);
        builder.Emit(bb, LlvmInstKind.ExtractValue, tI32, 0, operands: [cmpXchgRes], indices: [0]);

        // dx.op math, bitfield, dot, FP16 (incl. FirstbitHi/SHi on 0 & nonzero, Ibfe/Ubfe/Bfi, IsNormal)
        builder.EmitDxOp(bb, "dx.op.unary.f32", tF32, 6, cF2);          // FAbs
        builder.EmitDxOp(bb, "dx.op.unary.f32", tF32, 7, cF1);          // Saturate
        builder.EmitDxOp(bb, "dx.op.isSpecialFloat.f32", tI1, 8, cF1);  // IsNaN
        builder.EmitDxOp(bb, "dx.op.isSpecialFloat.f32", tI1, 9, cF1);  // IsInf
        builder.EmitDxOp(bb, "dx.op.isSpecialFloat.f32", tI1, 10, cF1); // IsFinite
        builder.EmitDxOp(bb, "dx.op.isSpecialFloat.f32", tI1, 11, cF1); // IsNormal
        for (int op = 12; op <= 29; op++)
        {
            builder.EmitDxOp(bb, "dx.op.unary.f32", tF32, op, cF1);
        }
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 30, c3);      // Bfrev
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 31, c3);      // Countbits
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 32, c3);      // FirstbitLo
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 33, c0);      // FirstbitHi(0)
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 33, c3);      // FirstbitHi(nonzero)
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 34, c0);      // FirstbitSHi(0)
        builder.EmitDxOp(bb, "dx.op.unaryBits.i32", tI32, 34, cNeg7);   // FirstbitSHi(nonzero)
        builder.EmitDxOp(bb, "dx.op.binary.f32", tF32, 35, cF1, cF2);   // FMax
        builder.EmitDxOp(bb, "dx.op.binary.f32", tF32, 36, cF1, cF2);   // FMin
        builder.EmitDxOp(bb, "dx.op.binary.i32", tI32, 37, cNeg7, c3);  // IMax
        builder.EmitDxOp(bb, "dx.op.binary.i32", tI32, 38, cNeg7, c3);  // IMin
        builder.EmitDxOp(bb, "dx.op.binary.i32", tI32, 39, c1, c3);     // UMax
        builder.EmitDxOp(bb, "dx.op.binary.i32", tI32, 40, c1, c3);     // UMin
        builder.EmitDxOp(bb, "dx.op.tertiary.f32", tF32, 46, cF1, cF2, cF1); // FMad
        builder.EmitDxOp(bb, "dx.op.tertiary.f32", tF32, 47, cF1, cF2, cF1); // Fma
        builder.EmitDxOp(bb, "dx.op.tertiary.i32", tI32, 48, c1, c2, c3);    // IMad
        builder.EmitDxOp(bb, "dx.op.tertiary.i32", tI32, 49, c1, c2, c3);    // UMad
        builder.EmitDxOp(bb, "dx.op.tertiary.i32", tI32, 51, c4, c1, cNeg7); // Ibfe
        builder.EmitDxOp(bb, "dx.op.tertiary.i32", tI32, 52, c4, c1, c3);    // Ubfe
        builder.EmitDxOp(bb, "dx.op.quaternary.i32", tI32, 53, c4, c1, c2, c3); // Bfi
        builder.EmitDxOp(bb, "dx.op.dot2.f32", tF32, 54, cF1, cF2, cF1, cF2);
        builder.EmitDxOp(bb, "dx.op.dot3.f32", tF32, 55, cF1, cF2, cF1, cF2, cF1, cF2);
        builder.EmitDxOp(bb, "dx.op.dot4.f32", tF32, 56, cF1, cF2, cF1, cF2, cF1, cF2, cF1, cF2);
        int fp16Bits = builder.EmitDxOp(bb, "dx.op.legacyF32ToF16", tI32, 130, cF1);
        builder.EmitDxOp(bb, "dx.op.legacyF16ToF32", tF32, 131, fp16Bits);

        // WaveActiveAllEqual (115), WaveActiveBallot (116), QuadReadLaneAt (122), QuadOp (123)
        int tBallotStruct = builder.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tI32, tI32, tI32, tI32] });
        builder.EmitDxOp(bb, "dx.op.waveActiveAllEqual.i32", tI1, 115, c3);
        int ballot = builder.EmitDxOp(bb, "dx.op.waveActiveBallot", tBallotStruct, 116, cTrue);
        builder.Emit(bb, LlvmInstKind.ExtractValue, tI32, 0, operands: [ballot], indices: [0]);
        builder.EmitDxOp(bb, "dx.op.quadReadLaneAt.i32", tI32, 122, c3, c1);
        builder.EmitDxOp(bb, "dx.op.quadOp.i32", tI32, 123, c3, c0);

        builder.EmitRet(bb);

        byte[] spv = DxilToSpirVTranslator.Translate(builder.Build(), profile);
        var summary = ValidateDxilSpirVEndToEnd(spv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "SyntheticDxilAluAndWave");
        Assert.Contains(SpirVCapability.GroupNonUniformVote, summary.Capabilities);
        Assert.Contains(SpirVCapability.GroupNonUniformBallot, summary.Capabilities);
        Assert.Contains(SpirVCapability.GroupNonUniformQuad, summary.Capabilities);

        var ops = DecodeSpirVInstructions(spv);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.FRem);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.SDiv);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.SRem);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.ShiftRightArithmetic);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.BitFieldSExtract);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.BitFieldUExtract);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.BitFieldInsert);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicCompareExchange);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.GroupNonUniformAllEqual);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.GroupNonUniformBallot);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.GroupNonUniformQuadBroadcast);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.GroupNonUniformQuadSwap);
    }

    [Fact]
    public void SyntheticDxil_TextureGatherCmpTexture2DmsCBufferLoadLayerViewportInterpolationAndHeaps_ValidateAndFailClosed()
    {
        var reflector = CreatePermissiveReflector();
        var profileV11 = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = true };
        var profileSm66 = CreateSm66Profile();

        // Pixel shader: TextureGatherCmp (74), Texture2DMS TextureLoad (66) + GetDimensions (72), CBufferLoad (58), all 8 interpolation modes.
        var ps = new SyntheticDxilBuilder(DxilShaderKind.Pixel);
        int tI32 = ps.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int tF32 = ps.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int tHandle = ps.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int tResRetF = ps.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tF32, tF32, tF32, tF32, tI32] });
        int tDimRet = ps.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tI32, tI32, tI32, tI32] });

        ps.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 0, "Tex2D", 0, 0, 1, DxilResourceKind.Texture2D, 0, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        ps.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 1, "Tex2DMS", 0, 1, 1, DxilResourceKind.Texture2DMS, 4, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        ps.Samplers.Add(new DxilResourceDecl(DxilResourceClass.Sampler, 0, "CmpSmp", 0, 0, 1, DxilResourceKind.Sampler, 0, DxilComponentType.Invalid, false, false, false, 0, 0, DxilSamplerKind.Comparison, []));
        ps.Cbvs.Add(new DxilResourceDecl(DxilResourceClass.CBuffer, 0, "Cb0", 0, 0, 1, DxilResourceKind.CBuffer, 0, DxilComponentType.Invalid, false, false, false, 0, 64, DxilSamplerKind.Invalid, []));

        DxilInterpolationMode[] allInterpModes =
        [
            DxilInterpolationMode.Undefined,
            DxilInterpolationMode.Constant,
            DxilInterpolationMode.Linear,
            DxilInterpolationMode.LinearCentroid,
            DxilInterpolationMode.LinearNoperspective,
            DxilInterpolationMode.LinearNoperspectiveCentroid,
            DxilInterpolationMode.LinearSample,
            DxilInterpolationMode.LinearNoperspectiveSample
        ];
        for (int i = 0; i < allInterpModes.Length; i++)
        {
            ps.InputSig.Add(new DxilSignatureElement(i, "TEXCOORD", DxilComponentType.F32, DxilSemanticKind.Arbitrary, [i], allInterpModes[i], 1, 4, i, 0));
        }
        ps.OutputSig.Add(new DxilSignatureElement(0, "SV_Target", DxilComponentType.F32, DxilSemanticKind.Target, [0], DxilInterpolationMode.Undefined, 1, 4, 0, 0));

        var psBb = ps.AddBlock("entry");
        int c0 = ps.AddConstInt(tI32, 0);
        int c1 = ps.AddConstInt(tI32, 1);
        int c2 = ps.AddConstInt(tI32, 2);
        int c3 = ps.AddConstInt(tI32, 3);
        int c16 = ps.AddConstInt(tI32, 16);
        int cUndefI = ps.AddUndef(tI32);
        int cUndefF = ps.AddUndef(tF32);
        int cFHalf = ps.AddConstFloat(tF32, 0.5f);

        int hTex2D = ps.EmitDxOp(psBb, "dx.op.createHandle", tHandle, 57, c0, c0, c0, c0);
        int hTexMs = ps.EmitDxOp(psBb, "dx.op.createHandle", tHandle, 57, c0, c1, c1, c0);
        int hSmp = ps.EmitDxOp(psBb, "dx.op.createHandle", tHandle, 57, c3, c0, c0, c0);
        int hCb = ps.EmitDxOp(psBb, "dx.op.createHandle", tHandle, 57, c2, c0, c0, c0);

        int cbVal = ps.EmitDxOp(psBb, "dx.op.cbufferLoad.f32", tF32, 58, hCb, c16);
        int gather = ps.EmitDxOp(psBb, "dx.op.textureGather.f32", tResRetF, 73, hTex2D, hSmp, cFHalf, cFHalf, cUndefF, cUndefF, c0, c0, c2);
        int gt0 = ps.Emit(psBb, LlvmInstKind.ExtractValue, tF32, 0, operands: [gather], indices: [0]);
        int gatherCmp = ps.EmitDxOp(psBb, "dx.op.textureGatherCmp.f32", tResRetF, 74, hTex2D, hSmp, cFHalf, cFHalf, cUndefF, cUndefF, c0, c0, c0, cFHalf);
        int g0 = ps.Emit(psBb, LlvmInstKind.ExtractValue, tF32, 0, operands: [gatherCmp], indices: [0]);
        int msLoad = ps.EmitDxOp(psBb, "dx.op.textureLoad.f32", tResRetF, 66, hTexMs, c0, c0, c0, cUndefI, cUndefI, cUndefI, cUndefI);
        int ms0 = ps.Emit(psBb, LlvmInstKind.ExtractValue, tF32, 0, operands: [msLoad], indices: [0]);
        ps.EmitDxOp(psBb, "dx.op.getDimensions", tDimRet, 72, hTex2D, c0);
        ps.EmitDxOp(psBb, "dx.op.getDimensions", tDimRet, 72, hTexMs, cUndefI);

        int sum = ps.Emit(psBb, LlvmInstKind.BinOp, tF32, 0, operands: [cbVal, g0]);
        sum = ps.Emit(psBb, LlvmInstKind.BinOp, tF32, 0, operands: [sum, gt0]);
        sum = ps.Emit(psBb, LlvmInstKind.BinOp, tF32, 0, operands: [sum, ms0]);
        ps.EmitDxOp(psBb, "dx.op.storeOutput.f32", ps.VoidTypeId, 5, c0, c0, c0, sum);
        ps.EmitRet(psBb);

        byte[] psSpv = DxilToSpirVTranslator.Translate(ps.Build(), profileSm66);
        var psSummary = ValidateDxilSpirVEndToEnd(psSpv, DxbcShaderStage.Pixel, profileSm66.MaxSpirVVersion, reflector, "SyntheticDxilGatherCmpMsCb");
        Assert.Contains(SpirVCapability.SampleRateShading, psSummary.Capabilities);
        Assert.Contains(SpirVCapability.ImageQuery, psSummary.Capabilities);
        Assert.DoesNotContain(SpirVCapability.ImageGatherExtended, psSummary.Capabilities);
        var psOps = DecodeSpirVInstructions(psSpv);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.ImageGather);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.ImageDrefGather);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.ImageFetch);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.ImageQueryLevels);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.ImageQuerySamples);
        Assert.DoesNotContain(psOps, static i => i.Opcode == SpirVOp.ImageQueryLod);

        // Exact OpImageGather constant Component operand (direct OpConstant, not runtime OpBitcast).
        var constantIds = new HashSet<uint>(psOps.Where(static i => i.Opcode == SpirVOp.Constant).Select(static i => i.Words[2]));
        var gatherInst = Assert.Single(psOps, static i => i.Opcode == SpirVOp.ImageGather);
        Assert.Contains(gatherInst.Words[5], constantIds);

        // Vertex shader: SV_RenderTargetArrayIndex & SV_ViewportArrayIndex on SPIR-V 1.3 (EXT) vs SPIR-V 1.5 (core) + global resources for SPIR-V 1.4+ OpEntryPoint interface.
        var vs = new SyntheticDxilBuilder(DxilShaderKind.Vertex);
        int vsI32 = vs.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int vsF32 = vs.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int vsHandle = vs.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int vsResRet = vs.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [vsF32, vsF32, vsF32, vsF32, vsI32] });
        vs.Cbvs.Add(new DxilResourceDecl(DxilResourceClass.CBuffer, 0, "VsCb0", 0, 0, 1, DxilResourceKind.CBuffer, 0, DxilComponentType.Invalid, false, false, false, 0, 64, DxilSamplerKind.Invalid, []));
        vs.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 0, "VsTex", 0, 0, 1, DxilResourceKind.Texture2D, 0, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        vs.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 1, "VsBuf", 0, 1, 1, DxilResourceKind.StructuredBuffer, 0, DxilComponentType.Invalid, false, false, false, 16, 0, DxilSamplerKind.Invalid, []));
        vs.Samplers.Add(new DxilResourceDecl(DxilResourceClass.Sampler, 0, "VsSmp", 0, 0, 1, DxilResourceKind.Sampler, 0, DxilComponentType.Invalid, false, false, false, 0, 0, DxilSamplerKind.Default, []));
        vs.InputSig.Add(new DxilSignatureElement(0, "SV_InstanceID", DxilComponentType.U32, DxilSemanticKind.InstanceID, [0], DxilInterpolationMode.Undefined, 1, 1, 0, 0));
        vs.OutputSig.Add(new DxilSignatureElement(0, "SV_Position", DxilComponentType.F32, DxilSemanticKind.Position, [0], DxilInterpolationMode.Undefined, 1, 4, 0, 0));
        vs.OutputSig.Add(new DxilSignatureElement(1, "SV_RenderTargetArrayIndex", DxilComponentType.U32, DxilSemanticKind.RenderTargetArrayIndex, [0], DxilInterpolationMode.Undefined, 1, 1, 1, 0));
        vs.OutputSig.Add(new DxilSignatureElement(2, "SV_ViewportArrayIndex", DxilComponentType.U32, DxilSemanticKind.ViewportArrayIndex, [0], DxilInterpolationMode.Undefined, 1, 1, 2, 0));

        var vsBb = vs.AddBlock("entry");
        int vc0 = vs.AddConstInt(vsI32, 0);
        int vc1 = vs.AddConstInt(vsI32, 1);
        int vc2 = vs.AddConstInt(vsI32, 2);
        int vc3 = vs.AddConstInt(vsI32, 3);
        int vUndefI = vs.AddUndef(vsI32);
        int vUndefF = vs.AddUndef(vsF32);
        int vf0 = vs.AddConstFloat(vsF32, 0.0f);
        int instId = vs.EmitDxOp(vsBb, "dx.op.loadInput.i32", vsI32, 4, vc0, vc0, vc0, vc0);
        int vhCb = vs.EmitDxOp(vsBb, "dx.op.createHandle", vsHandle, 57, vc2, vc0, vc0, vc0);
        int vhTex = vs.EmitDxOp(vsBb, "dx.op.createHandle", vsHandle, 57, vc0, vc0, vc0, vc0);
        int vhBuf = vs.EmitDxOp(vsBb, "dx.op.createHandle", vsHandle, 57, vc0, vc1, vc1, vc0);
        int vhSmp = vs.EmitDxOp(vsBb, "dx.op.createHandle", vsHandle, 57, vc3, vc0, vc0, vc0);
        int vCbF = vs.EmitDxOp(vsBb, "dx.op.cbufferLoad.f32", vsF32, 58, vhCb, vc0);
        int vTexSample = vs.EmitDxOp(vsBb, "dx.op.sampleLevel.f32", vsResRet, 62, vhTex, vhSmp, vf0, vf0, vUndefF, vUndefF, vUndefI, vUndefI, vUndefI, vf0);
        int vTexX = vs.Emit(vsBb, LlvmInstKind.ExtractValue, vsF32, 0, operands: [vTexSample], indices: [0]);
        int vBufLoad = vs.EmitDxOp(vsBb, "dx.op.bufferLoad.f32", vsResRet, 68, vhBuf, vc0, vc0);
        int vBufX = vs.Emit(vsBb, LlvmInstKind.ExtractValue, vsF32, 0, operands: [vBufLoad], indices: [0]);
        int vPosX = vs.Emit(vsBb, LlvmInstKind.BinOp, vsF32, 0, operands: [vCbF, vTexX]);
        vPosX = vs.Emit(vsBb, LlvmInstKind.BinOp, vsF32, 0, operands: [vPosX, vBufX]);
        vs.EmitDxOp(vsBb, "dx.op.storeOutput.f32", vs.VoidTypeId, 5, vc0, vc0, vc0, vPosX);
        vs.EmitDxOp(vsBb, "dx.op.storeOutput.i32", vs.VoidTypeId, 5, vc1, vc0, vc0, instId);
        vs.EmitDxOp(vsBb, "dx.op.storeOutput.i32", vs.VoidTypeId, 5, vc2, vc0, vc0, instId);
        vs.EmitRet(vsBb);

        var vsProg = vs.Build();
        byte[] vsSpv13 = DxilToSpirVTranslator.Translate(vsProg, profileV11);
        var vsSum13 = ValidateDxilSpirVEndToEnd(vsSpv13, DxbcShaderStage.Vertex, profileV11.MaxSpirVVersion, reflector, "SyntheticDxilLayerV13");
        Assert.Contains(SpirVConstants.ExtShaderViewportIndexLayer, vsSum13.Extensions);
        Assert.Contains(SpirVCapability.ShaderViewportIndexLayerEXT, vsSum13.Capabilities);

        byte[] vsSpv15 = DxilToSpirVTranslator.Translate(vsProg, profileSm66);
        var vsSum15 = ValidateDxilSpirVEndToEnd(vsSpv15, DxbcShaderStage.Vertex, profileSm66.MaxSpirVVersion, reflector, "SyntheticDxilLayerV15");
        Assert.Equal(SpirVConstants.Version15, vsSum15.Version);
        Assert.Contains(SpirVCapability.ShaderLayer, vsSum15.Capabilities);
        Assert.Contains(SpirVCapability.ShaderViewportIndex, vsSum15.Capabilities);

        // Verify SPIR-V 1.5 OpEntryPoint includes all non-Function global variables (Input, Output, Uniform, UniformConstant).
        var vs15Ops = DecodeSpirVInstructions(vsSpv15);
        var ep15 = Assert.Single(vs15Ops, static i => i.Opcode == SpirVOp.EntryPoint);
        var globalVarIds15 = vs15Ops
            .Where(static i => i.Opcode == SpirVOp.Variable && i.Words.Length >= 4 && i.Words[3] != SpirVStorageClass.Function)
            .Select(static i => i.Words[2])
            .ToHashSet();
        var epInterfaces15 = ep15.Words.Skip(5).ToHashSet();
        Assert.True(globalVarIds15.IsSubsetOf(epInterfaces15), "SPIR-V 1.5 OpEntryPoint must include all non-Function global variables.");

        // SM 6.6 ResourceDescriptorHeap / SamplerDescriptorHeap + fail-closed toggles (EnableDynamicDescriptorIndexing=false, EnableTypedBuffers=false, pixel UAV when !SupportsFragmentStoresAndAtomics).
        var heapPs = new SyntheticDxilBuilder(DxilShaderKind.Pixel);
        int hI32 = heapPs.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int hF32 = heapPs.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int hTy = heapPs.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int hPropsTy = heapPs.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [hI32, hI32] });
        int hResRet = heapPs.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [hF32, hF32, hF32, hF32, hI32] });
        heapPs.OutputSig.Add(new DxilSignatureElement(0, "SV_Target", DxilComponentType.F32, DxilSemanticKind.Target, [0], DxilInterpolationMode.Undefined, 1, 4, 0, 0));

        var hBb = heapPs.AddBlock("entry");
        int hc0 = heapPs.AddConstInt(hI32, 0);
        int hc1 = heapPs.AddConstInt(hI32, 1);
        int hc2 = heapPs.AddConstInt(hI32, 2);
        int hf0 = heapPs.AddConstFloat(hF32, 0.25f);
        int hUndefI = heapPs.AddUndef(hI32);
        int hUndefF = heapPs.AddUndef(hF32);
        int propTex2D = heapPs.AddConstStruct(hPropsTy, (uint)DxilResourceKind.Texture2D, (uint)DxilComponentType.F32);
        int propSampler = heapPs.AddConstStruct(hPropsTy, (uint)DxilResourceKind.Sampler, 0u);
        int propUavTex2D = heapPs.AddConstStruct(hPropsTy, (uint)DxilResourceKind.Texture2D | 0x1000u, (uint)DxilComponentType.F32);

        int rawTexH = heapPs.EmitDxOp(hBb, "dx.op.createHandleFromHeap", hTy, 218, hc1, hc0, hc1);
        int rawSmpH = heapPs.EmitDxOp(hBb, "dx.op.createHandleFromHeap", hTy, 218, hc2, hc1, hc1);
        int rawUavH = heapPs.EmitDxOp(hBb, "dx.op.createHandleFromHeap", hTy, 218, hc0, hc0, hc0);
        int annTexH = heapPs.EmitDxOp(hBb, "dx.op.annotateHandle", hTy, 216, rawTexH, propTex2D);
        int annSmpH = heapPs.EmitDxOp(hBb, "dx.op.annotateHandle", hTy, 216, rawSmpH, propSampler);
        int annUavH = heapPs.EmitDxOp(hBb, "dx.op.annotateHandle", hTy, 216, rawUavH, propUavTex2D);

        int sampled = heapPs.EmitDxOp(hBb, "dx.op.sampleLevel.f32", hResRet, 62, annTexH, annSmpH, hf0, hf0, hUndefF, hUndefF, hUndefI, hUndefI, hUndefI, hf0);
        int s0 = heapPs.Emit(hBb, LlvmInstKind.ExtractValue, hF32, 0, operands: [sampled], indices: [0]);
        heapPs.EmitDxOp(hBb, "dx.op.textureStore.f32", heapPs.VoidTypeId, 67, annUavH, hc0, hc0, hUndefI, s0, s0, s0, s0, hc1);
        heapPs.EmitDxOp(hBb, "dx.op.storeOutput.f32", heapPs.VoidTypeId, 5, hc0, hc0, hc0, s0);
        heapPs.EmitRet(hBb);

        var heapProg = heapPs.Build();
        byte[] heapSpv = DxilToSpirVTranslator.Translate(heapProg, profileSm66);
        var heapSum = ValidateDxilSpirVEndToEnd(heapSpv, DxbcShaderStage.Pixel, profileSm66.MaxSpirVVersion, reflector, "SyntheticDxilSm66HeapPs");
        Assert.Contains(SpirVConstants.ExtDescriptorIndexing, heapSum.Extensions);

        // Fail-closed: EnableDynamicDescriptorIndexing = false
        Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(heapProg, profileSm66, new DxilSpirVTranslationOptions(EnableDynamicDescriptorIndexing: false, EnableTypedBuffers: true)));

        // Fail-closed: pixel UAV when !SupportsFragmentStoresAndAtomics
        Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(heapProg, profileSm66 with { SupportsFragmentStoresAndAtomics = false }));

        // Fail-closed: EnableTypedBuffers = false on TypedBuffer SRV
        var tbCs = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int tbI32 = tbCs.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int tbF32 = tbCs.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int tbH = tbCs.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int tbRet = tbCs.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tbF32, tbF32, tbF32, tbF32, tbI32] });
        tbCs.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 0, "TypedBuf", 0, 0, 1, DxilResourceKind.TypedBuffer, 0, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        var tbBb = tbCs.AddBlock("entry");
        int tbc0 = tbCs.AddConstInt(tbI32, 0);
        int tbHandle = tbCs.EmitDxOp(tbBb, "dx.op.createHandle", tbH, 57, tbc0, tbc0, tbc0, tbc0);
        tbCs.EmitDxOp(tbBb, "dx.op.bufferLoad.f32", tbRet, 68, tbHandle, tbc0, tbCs.AddUndef(tbI32));
        tbCs.EmitRet(tbBb);
        var tbProg = tbCs.Build();

        byte[] tbSpv = DxilToSpirVTranslator.Translate(tbProg, profileSm66, new DxilSpirVTranslationOptions(EnableDynamicDescriptorIndexing: true, EnableTypedBuffers: true));
        ValidateDxilSpirVEndToEnd(tbSpv, DxbcShaderStage.Compute, profileSm66.MaxSpirVVersion, reflector, "SyntheticDxilTypedBufferEnabled");
        Assert.Throws<NotSupportedException>(() =>
            DxilToSpirVTranslator.Translate(tbProg, profileSm66, new DxilSpirVTranslationOptions(EnableDynamicDescriptorIndexing: true, EnableTypedBuffers: false)));
    }

    [Fact]
    public void SyntheticDxil_StructuredCfgSwitchIrreducibleLoopCyclicPhiSwapCrossBlockGepAndDynamicHandle_ValidateCleanly()
    {
        var reflector = CreatePermissiveReflector();
        var profile = CreateSm66Profile();

        // Structured CFG: natural loop with cyclic simultaneous PHI swap (%a <-> %b), cross-block GEP, and dynamic handle IndexValueId across blocks.
        var cfg = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int tI1 = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int tI32 = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int tF32 = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int tHandle = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int tResRet = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [tF32, tF32, tF32, tF32, tI32] });
        int tArr4 = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Array, ElementTypeId = tI32, ElementCount = 4 });
        int tPtrArr = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = tArr4, AddressSpace = 3 });
        int tPtrI32 = cfg.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = tI32, AddressSpace = 3 });
        cfg.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 0, "DynBufs", 0, 0, 8, DxilResourceKind.RawBuffer, 0, DxilComponentType.Invalid, false, false, false, 4, 0, DxilSamplerKind.Invalid, []));

        int wgArr = cfg.AddWorkgroupGlobal("gsLoop", tPtrArr, tArr4);
        var bb0 = cfg.AddBlock("entry");
        var bb1 = cfg.AddBlock("loop_header");
        var bb2 = cfg.AddBlock("loop_body");
        var bb3 = cfg.AddBlock("exit");

        int c0 = cfg.AddConstInt(tI32, 0);
        int c1 = cfg.AddConstInt(tI32, 1);
        int c2 = cfg.AddConstInt(tI32, 2);
        int c4 = cfg.AddConstInt(tI32, 4);
        int c15 = cfg.AddConstInt(tI32, 15);
        int tid = cfg.EmitDxOp(bb0, "dx.op.threadId", tI32, 93, c0);
        int crossBlockPtr = cfg.Emit(bb0, LlvmInstKind.Gep, tPtrI32, 0, operands: [wgArr, c0, c1]);
        int dynHandle = cfg.EmitDxOp(bb0, "dx.op.createHandle", tHandle, 57, c0, c0, tid, c1);
        cfg.EmitBr(bb0, bb1.Index);

        // bb1: cyclic PHI swap %a <-> %b and loop counter %i
        int phiI = cfg.ReservePhi(bb1, tI32);
        int phiA = cfg.ReservePhi(bb1, tI32);
        int phiB = cfg.ReservePhi(bb1, tI32);
        int cond = cfg.Emit(bb1, LlvmInstKind.Cmp, tI1, 36, operands: [phiI, c4]); // ULt
        cfg.EmitCondBr(bb1, cond, bb2.Index, bb3.Index);

        // bb2: uses crossBlockPtr + dynHandle from bb0 and increments counter
        cfg.Emit(bb2, LlvmInstKind.Store, cfg.VoidTypeId, 0, operands: [phiA, crossBlockPtr]);
        cfg.EmitDxOp(bb2, "dx.op.rawBufferLoad.f32", tResRet, 139, dynHandle, c0, c0, c15, c4);
        int nextI = cfg.Emit(bb2, LlvmInstKind.BinOp, tI32, 0, operands: [phiI, c1]);
        cfg.EmitBr(bb2, bb1.Index);

        cfg.SetPhiIncoming(phiI, (c0, bb0.Index), (nextI, bb2.Index));
        cfg.SetPhiIncoming(phiA, (c1, bb0.Index), (phiB, bb2.Index)); // cyclic swap!
        cfg.SetPhiIncoming(phiB, (c2, bb0.Index), (phiA, bb2.Index)); // cyclic swap!

        cfg.Emit(bb3, LlvmInstKind.Store, cfg.VoidTypeId, 0, operands: [phiB, crossBlockPtr]);
        cfg.EmitRet(bb3);

        byte[] structuredSpv = DxilToSpirVTranslator.Translate(cfg.Build(), profile);
        ValidateDxilSpirVEndToEnd(structuredSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "SyntheticDxilStructuredCyclicPhi");
        Assert.Contains(DecodeSpirVInstructions(structuredSpv), static i => i.Opcode == SpirVOp.LoopMerge);

        // State-machine Switch dispatcher.
        var sw = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int swI32 = sw.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var s0 = sw.AddBlock("entry");
        var s1 = sw.AddBlock("case1");
        var s2 = sw.AddBlock("case2");
        var sMerge = sw.AddBlock("merge");

        int swC0 = sw.AddConstInt(swI32, 0);
        int swC1 = sw.AddConstInt(swI32, 10);
        int swC2 = sw.AddConstInt(swI32, 20);
        int swTid = sw.EmitDxOp(s0, "dx.op.threadId", swI32, 93, swC0);
        sw.EmitSwitch(s0, swTid, sMerge.Index, (1L, s1.Index), (2L, s2.Index));
        sw.EmitBr(s1, sMerge.Index);
        sw.EmitBr(s2, sMerge.Index);
        int swPhi = sw.ReservePhi(sMerge, swI32);
        sw.SetPhiIncoming(swPhi, (swC0, s0.Index), (swC1, s1.Index), (swC2, s2.Index));
        sw.EmitRet(sMerge);

        byte[] switchSpv = DxilToSpirVTranslator.Translate(sw.Build(), profile);
        ValidateDxilSpirVEndToEnd(switchSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "SyntheticDxilStateMachineSwitch");
        Assert.Contains(DecodeSpirVInstructions(switchSpv), static i => i.Opcode == SpirVOp.Switch);

        // Irreducible 2-entry loop (bb0 -> bb1 or bb2; bb1 <-> bb2 -> bb3) triggers state-machine fallback cleanly.
        var irr = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int irrI1 = irr.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int irrI32 = irr.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var i0 = irr.AddBlock("entry");
        var i1 = irr.AddBlock("loop_a");
        var i2 = irr.AddBlock("loop_b");
        var i3 = irr.AddBlock("exit");

        int ic0 = irr.AddConstInt(irrI32, 0);
        int ic1 = irr.AddConstInt(irrI32, 1);
        int iTid = irr.EmitDxOp(i0, "dx.op.threadId", irrI32, 93, ic0);
        int entryPred = irr.Emit(i0, LlvmInstKind.Cmp, irrI1, 32, operands: [iTid, ic0]);
        irr.EmitCondBr(i0, entryPred, i1.Index, i2.Index);

        int aPred = irr.Emit(i1, LlvmInstKind.Cmp, irrI1, 32, operands: [iTid, ic1]);
        irr.EmitCondBr(i1, aPred, i2.Index, i3.Index);

        int bPred = irr.Emit(i2, LlvmInstKind.Cmp, irrI1, 32, operands: [iTid, ic0]);
        irr.EmitCondBr(i2, bPred, i1.Index, i3.Index);

        irr.EmitRet(i3);

        byte[] irrSpv = DxilToSpirVTranslator.Translate(irr.Build(), profile);
        ValidateDxilSpirVEndToEnd(irrSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "SyntheticDxilIrreducibleLoop");
        Assert.Contains(DecodeSpirVInstructions(irrSpv), static i => i.Opcode == SpirVOp.Switch);
    }

    [Fact]
    public void SyntheticDxil_CfgBounceLoopMergeDominanceStorageMsaaAndFailClosedRegressions_ValidateWithSpirVVal()
    {
        var reflector = CreatePermissiveReflector();
        var profile = CreateSm66Profile();

        // 1. Nested if/if sharing merge block + loop inside if sharing outer if merge block + if inside loop sharing loop exit.
        var nestedIf = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int ni1 = nestedIf.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int ni32 = nestedIf.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var n0 = nestedIf.AddBlock("entry");
        var n1 = nestedIf.AddBlock("inner_if");
        var n2 = nestedIf.AddBlock("inner_then");
        var n3 = nestedIf.AddBlock("shared_merge");
        int nc0 = nestedIf.AddConstInt(ni32, 0);
        int nc1 = nestedIf.AddConstInt(ni32, 1);
        int nc2 = nestedIf.AddConstInt(ni32, 2);
        int nTid = nestedIf.EmitDxOp(n0, "dx.op.threadId", ni32, 93, nc0);
        int nCondOuter = nestedIf.Emit(n0, LlvmInstKind.Cmp, ni1, 34, operands: [nTid, nc0]);
        nestedIf.EmitCondBr(n0, nCondOuter, n1.Index, n3.Index);
        int nCondInner = nestedIf.Emit(n1, LlvmInstKind.Cmp, ni1, 34, operands: [nTid, nc1]);
        nestedIf.EmitCondBr(n1, nCondInner, n2.Index, n3.Index);
        int nWork = nestedIf.Emit(n2, LlvmInstKind.BinOp, ni32, 0, operands: [nTid, nc2]);
        nestedIf.EmitBr(n2, n3.Index);
        int nPhi = nestedIf.ReservePhi(n3, ni32);
        nestedIf.SetPhiIncoming(nPhi, (nc0, n0.Index), (nc1, n1.Index), (nWork, n2.Index));
        nestedIf.EmitRet(n3);

        byte[] nestedIfSpv = DxilToSpirVTranslator.Translate(nestedIf.Build(), profile);
        ValidateDxilSpirVEndToEnd(nestedIfSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionNestedIfSharedMerge");
        Assert.Equal(2, DecodeSpirVInstructions(nestedIfSpv).Count(static i => i.Opcode == SpirVOp.SelectionMerge));

        // 2. Loop inside an if sharing the outer if's merge block, with an inner if inside the loop also sharing the loop exit.
        var loopInIf = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int li1 = loopInIf.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int li32 = loopInIf.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var l0 = loopInIf.AddBlock("entry");
        var l1 = loopInIf.AddBlock("loop_hdr");
        var l2 = loopInIf.AddBlock("loop_body");
        var l3 = loopInIf.AddBlock("loop_break_arm");
        var l4 = loopInIf.AddBlock("loop_cont_arm");
        var l5 = loopInIf.AddBlock("shared_exit");
        int lc0 = loopInIf.AddConstInt(li32, 0);
        int lc1 = loopInIf.AddConstInt(li32, 1);
        int lc8 = loopInIf.AddConstInt(li32, 8);
        int lTid = loopInIf.EmitDxOp(l0, "dx.op.threadId", li32, 93, lc0);
        int lOuterCond = loopInIf.Emit(l0, LlvmInstKind.Cmp, li1, 34, operands: [lTid, lc0]);
        loopInIf.EmitCondBr(l0, lOuterCond, l1.Index, l5.Index);
        int lPhiI = loopInIf.ReservePhi(l1, li32);
        int lLoopCond = loopInIf.Emit(l1, LlvmInstKind.Cmp, li1, 36, operands: [lPhiI, lc8]);
        loopInIf.EmitCondBr(l1, lLoopCond, l2.Index, l5.Index);
        int lInnerCond = loopInIf.Emit(l2, LlvmInstKind.Cmp, li1, 32, operands: [lPhiI, lTid]);
        loopInIf.EmitCondBr(l2, lInnerCond, l3.Index, l4.Index);
        int lBreakVal = loopInIf.Emit(l3, LlvmInstKind.BinOp, li32, 0, operands: [lPhiI, lc1]);
        loopInIf.EmitBr(l3, l5.Index);
        int lNextI = loopInIf.Emit(l4, LlvmInstKind.BinOp, li32, 0, operands: [lPhiI, lc1]);
        loopInIf.EmitBr(l4, l1.Index);
        loopInIf.SetPhiIncoming(lPhiI, (lc0, l0.Index), (lNextI, l4.Index));
        int lOutPhi = loopInIf.ReservePhi(l5, li32);
        loopInIf.SetPhiIncoming(lOutPhi, (lc0, l0.Index), (lPhiI, l1.Index), (lBreakVal, l3.Index));
        loopInIf.EmitRet(l5);

        byte[] loopInIfSpv = DxilToSpirVTranslator.Translate(loopInIf.Build(), profile);
        ValidateDxilSpirVEndToEnd(loopInIfSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionLoopInIfSharedExit");
        var loopInIfOps = DecodeSpirVInstructions(loopInIfSpv);
        Assert.Contains(loopInIfOps, static i => i.Opcode == SpirVOp.LoopMerge);
        Assert.True(loopInIfOps.Count(static i => i.Opcode == SpirVOp.SelectionMerge) >= 3);

        // 3. Unconditional loop header with PHI edge copies into loop body (verifies OpLoopMerge immediately precedes OpBranch).
        var uncondLoop = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int ui1 = uncondLoop.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int ui32 = uncondLoop.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var u0 = uncondLoop.AddBlock("entry");
        var u1 = uncondLoop.AddBlock("hdr");
        var u2 = uncondLoop.AddBlock("body");
        var u3 = uncondLoop.AddBlock("exit");
        int uc0 = uncondLoop.AddConstInt(ui32, 0);
        int uc1 = uncondLoop.AddConstInt(ui32, 1);
        int uc4 = uncondLoop.AddConstInt(ui32, 4);
        int uTid = uncondLoop.EmitDxOp(u0, "dx.op.threadId", ui32, 93, uc0);
        uncondLoop.EmitBr(u0, u1.Index);
        int uHdrPhi = uncondLoop.ReservePhi(u1, ui32);
        uncondLoop.EmitBr(u1, u2.Index);
        int uBodyPhi = uncondLoop.ReservePhi(u2, ui32);
        int uNext = uncondLoop.Emit(u2, LlvmInstKind.BinOp, ui32, 0, operands: [uBodyPhi, uc1]);
        int uCond = uncondLoop.Emit(u2, LlvmInstKind.Cmp, ui1, 36, operands: [uNext, uc4]);
        uncondLoop.EmitCondBr(u2, uCond, u1.Index, u3.Index);
        uncondLoop.SetPhiIncoming(uHdrPhi, (uTid, u0.Index), (uNext, u2.Index));
        uncondLoop.SetPhiIncoming(uBodyPhi, (uHdrPhi, u1.Index));
        uncondLoop.EmitRet(u3);

        byte[] uncondLoopSpv = DxilToSpirVTranslator.Translate(uncondLoop.Build(), profile);
        ValidateDxilSpirVEndToEnd(uncondLoopSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionUncondLoopHeaderPhi");

        // 4. State-machine sibling SSA dominance across Switch arms and Branch arms loading the same cross-block promoted variable.
        var smDom = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int smI1 = smDom.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int smI32 = smDom.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var sm0 = smDom.AddBlock("entry");
        var sm1 = smDom.AddBlock("switch_blk");
        var sm2 = smDom.AddBlock("branch_blk");
        var sm3 = smDom.AddBlock("target_a");
        var sm4 = smDom.AddBlock("target_b");
        var sm5 = smDom.AddBlock("exit");
        int smC0 = smDom.AddConstInt(smI32, 0);
        int smC1 = smDom.AddConstInt(smI32, 1);
        int smTid = smDom.EmitDxOp(sm0, "dx.op.threadId", smI32, 93, smC0);
        int smSharedPromoted = smDom.Emit(sm0, LlvmInstKind.BinOp, smI32, 0, operands: [smTid, smC1]);
        int smCond = smDom.Emit(sm0, LlvmInstKind.Cmp, smI1, 32, operands: [smTid, smC0]);
        smDom.EmitBr(sm0, sm1.Index);
        // sm1 never evaluates smSharedPromoted before switch; default + case 1 + case 2 all copy smSharedPromoted into target PHIs.
        smDom.EmitSwitch(sm1, smTid, sm2.Index, (1L, sm3.Index), (2L, sm4.Index));
        // sm2 never evaluates smSharedPromoted before conditional branch; both lTrue & lFalse copy smSharedPromoted into target PHIs.
        smDom.EmitCondBr(sm2, smCond, sm3.Index, sm4.Index);
        int smPhiA = smDom.ReservePhi(sm3, smI32);
        smDom.SetPhiIncoming(smPhiA, (smSharedPromoted, sm1.Index), (smSharedPromoted, sm2.Index));
        smDom.EmitBr(sm3, sm5.Index);
        int smPhiB = smDom.ReservePhi(sm4, smI32);
        smDom.SetPhiIncoming(smPhiB, (smSharedPromoted, sm1.Index), (smSharedPromoted, sm2.Index));
        smDom.EmitBr(sm4, sm5.Index);
        int smOut = smDom.ReservePhi(sm5, smI32);
        smDom.SetPhiIncoming(smOut, (smPhiA, sm3.Index), (smPhiB, sm4.Index));
        smDom.EmitRet(sm5);

        byte[] smDomSpv = DxilToSpirVTranslator.Translate(smDom.Build(), profile);
        ValidateDxilSpirVEndToEnd(smDomSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionStateMachineSiblingDominance");

        // 5. Post-terminator instructions in a basic block are ignored cleanly (no post-terminator SPIR-V emission).
        var postTerm = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int ptI32 = postTerm.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var ptBb = postTerm.AddBlock("entry");
        int ptC1 = postTerm.AddConstInt(ptI32, 1);
        postTerm.EmitRet(ptBb);
        postTerm.Emit(ptBb, LlvmInstKind.BinOp, ptI32, 0, operands: [ptC1, ptC1]); // trailing dead instruction after Ret
        byte[] postTermSpv = DxilToSpirVTranslator.Translate(postTerm.Build(), profile);
        ValidateDxilSpirVEndToEnd(postTermSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionPostTerminatorBreak");

        // 6. Single-block Switch fails closed with InvalidDataException (never produces invalid SPIR-V or crashes with InvalidOperationException).
        var sbSwitch = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int sbI32 = sbSwitch.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        var sbBb = sbSwitch.AddBlock("entry");
        int sbC0 = sbSwitch.AddConstInt(sbI32, 0);
        sbSwitch.EmitSwitch(sbBb, sbC0, sbBb.Index, (1L, sbBb.Index));
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(sbSwitch.Build(), profile));

        // 7. Storage Texture2DMS and Texture2DMSArray emit StorageImageMultisample (27) and validate with real spirv-val.
        var msUav = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        int mI32 = msUav.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int mF32 = msUav.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        int mHandle = msUav.AddType(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = "dx.types.Handle" });
        int mRet = msUav.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [mF32, mF32, mF32, mF32, mI32] });
        msUav.Uavs.Add(new DxilResourceDecl(DxilResourceClass.Uav, 0, "RwMs2D", 0, 0, 1, DxilResourceKind.Texture2DMS, 4, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        msUav.Uavs.Add(new DxilResourceDecl(DxilResourceClass.Uav, 1, "RwMs2DArr", 0, 1, 1, DxilResourceKind.Texture2DMSArray, 4, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        var mBb = msUav.AddBlock("entry");
        int mc0 = msUav.AddConstInt(mI32, 0);
        int mc1 = msUav.AddConstInt(mI32, 1);
        int mUndefI = msUav.AddUndef(mI32);
        int mh0 = msUav.EmitDxOp(mBb, "dx.op.createHandle", mHandle, 57, mc1, mc0, mc0, mc0);
        int mh1 = msUav.EmitDxOp(mBb, "dx.op.createHandle", mHandle, 57, mc1, mc1, mc1, mc0);
        int mRead = msUav.EmitDxOp(mBb, "dx.op.textureLoad.f32", mRet, 66, mh0, mc0, mc0, mc0, mUndefI, mUndefI, mUndefI, mUndefI);
        int mVal = msUav.Emit(mBb, LlvmInstKind.ExtractValue, mF32, 0, operands: [mRead], indices: [0]);
        msUav.EmitDxOp(mBb, "dx.op.textureStore.f32", msUav.VoidTypeId, 67, mh1, mc0, mc0, mc0, mVal, mVal, mVal, mVal, mc1);
        msUav.EmitRet(mBb);

        byte[] msUavSpv = DxilToSpirVTranslator.Translate(msUav.Build(), profile);
        var msUavSum = ValidateDxilSpirVEndToEnd(msUavSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "RegressionStorageImageMultisample");
        Assert.Contains(SpirVCapability.StorageImageMultisample, msUavSum.Capabilities);
        Assert.Contains(SpirVCapability.ImageMSArray, msUavSum.Capabilities);

        // 8. Resource range uint32 wraparound overflow (LowerBound + RangeSize wraps around 2^32) fails closed immediately.
        var overflowRes = new SyntheticDxilBuilder(DxilShaderKind.Compute);
        overflowRes.Srvs.Add(new DxilResourceDecl(DxilResourceClass.Srv, 0, "WrapSrv", 0, 10u, uint.MaxValue - 9u, DxilResourceKind.Texture2D, 0, DxilComponentType.F32, false, false, false, 0, 0, DxilSamplerKind.Invalid, []));
        var ovBb = overflowRes.AddBlock("entry");
        overflowRes.EmitRet(ovBb);
        Assert.Throws<NotSupportedException>(() => DxilToSpirVTranslator.Translate(overflowRes.Build(), profile));

        // 9. Out-of-range GEP struct field index fails closed with InvalidDataException (both >= Count and negative).
        foreach (int badFieldIdx in new[] { 2, -1 })
        {
            var badGep = new SyntheticDxilBuilder(DxilShaderKind.Compute);
            int gI32 = badGep.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
            int gStruct = badGep.AddType(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = [gI32, gI32] });
            int gPtrStruct = badGep.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = gStruct, AddressSpace = 3 });
            int gPtrI32 = badGep.AddType(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = gI32, AddressSpace = 3 });
            int gVar = badGep.AddWorkgroupGlobal("gsBadStruct", gPtrStruct, gStruct);
            var gBb = badGep.AddBlock("entry");
            int gc0 = badGep.AddConstInt(gI32, 0);
            int gcBad = badGep.AddConstInt(gI32, badFieldIdx);
            badGep.Emit(gBb, LlvmInstKind.Gep, gPtrI32, 0, operands: [gVar, gc0, gcBad]);
            badGep.EmitRet(gBb);
            Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(badGep.Build(), profile));
        }

        // 10. SupportsShaderOutputLayer = false fails closed with NotSupportedException for SV_RenderTargetArrayIndex and SV_ViewportArrayIndex.
        foreach (var (semName, semKind) in new[]
        {
            ("SV_RenderTargetArrayIndex", DxilSemanticKind.RenderTargetArrayIndex),
            ("SV_ViewportArrayIndex", DxilSemanticKind.ViewportArrayIndex)
        })
        {
            var vsLayer = new SyntheticDxilBuilder(DxilShaderKind.Vertex);
            int vlI32 = vsLayer.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
            int vlF32 = vsLayer.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
            vsLayer.OutputSig.Add(new DxilSignatureElement(0, "SV_Position", DxilComponentType.F32, DxilSemanticKind.Position, [0], DxilInterpolationMode.Undefined, 1, 4, 0, 0));
            vsLayer.OutputSig.Add(new DxilSignatureElement(1, semName, DxilComponentType.U32, semKind, [0], DxilInterpolationMode.Undefined, 1, 1, 1, 0));
            var vlBb = vsLayer.AddBlock("entry");
            int vlc0 = vsLayer.AddConstInt(vlI32, 0);
            int vlc1 = vsLayer.AddConstInt(vlI32, 1);
            int vlf1 = vsLayer.AddConstFloat(vlF32, 1.0f);
            vsLayer.EmitDxOp(vlBb, "dx.op.storeOutput.f32", vsLayer.VoidTypeId, 5, vlc0, vlc0, vlc0, vlf1);
            vsLayer.EmitDxOp(vlBb, "dx.op.storeOutput.i32", vsLayer.VoidTypeId, 5, vlc1, vlc0, vlc0, vlc0);
            vsLayer.EmitRet(vlBb);

            var noLayerProfile = profile with { SupportsShaderOutputLayer = false };
            Assert.Throws<NotSupportedException>(() => DxilToSpirVTranslator.Translate(vsLayer.Build(), noLayerProfile));
            var noLayerV11 = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = false };
            Assert.Throws<NotSupportedException>(() => DxilToSpirVTranslator.Translate(vsLayer.Build(), noLayerV11));
        }

        // 11. Fragment BuiltIn integer inputs (SV_SampleIndex, SV_PrimitiveID) include Flat decoration and validate with spirv-val.
        var psBuiltIns = new SyntheticDxilBuilder(DxilShaderKind.Pixel);
        int pbI1 = psBuiltIns.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 1 });
        int pbI32 = psBuiltIns.AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        int pbF32 = psBuiltIns.AddType(new LlvmType { Kind = LlvmTypeKind.Float });
        psBuiltIns.InputSig.Add(new DxilSignatureElement(0, "SV_SampleIndex", DxilComponentType.U32, DxilSemanticKind.SampleIndex, [0], DxilInterpolationMode.Undefined, 1, 1, 0, 0));
        psBuiltIns.InputSig.Add(new DxilSignatureElement(1, "SV_PrimitiveID", DxilComponentType.U32, DxilSemanticKind.PrimitiveID, [0], DxilInterpolationMode.Undefined, 1, 1, 1, 0));
        psBuiltIns.InputSig.Add(new DxilSignatureElement(2, "SV_IsFrontFace", DxilComponentType.U32, DxilSemanticKind.IsFrontFace, [0], DxilInterpolationMode.Undefined, 1, 1, 2, 0));
        psBuiltIns.OutputSig.Add(new DxilSignatureElement(0, "SV_Target", DxilComponentType.F32, DxilSemanticKind.Target, [0], DxilInterpolationMode.Undefined, 1, 4, 0, 0));
        psBuiltIns.OutputSig.Add(new DxilSignatureElement(1, "SV_Depth", DxilComponentType.F32, DxilSemanticKind.Depth, [0], DxilInterpolationMode.Undefined, 1, 1, 1, 0));
        var pbBb = psBuiltIns.AddBlock("entry");
        int pbc0 = psBuiltIns.AddConstInt(pbI32, 0);
        int pbc1 = psBuiltIns.AddConstInt(pbI32, 1);
        int pbc2 = psBuiltIns.AddConstInt(pbI32, 2);
        int sIdx = psBuiltIns.EmitDxOp(pbBb, "dx.op.loadInput.i32", pbI32, 4, pbc0, pbc0, pbc0, pbc0);
        int primId = psBuiltIns.EmitDxOp(pbBb, "dx.op.loadInput.i32", pbI32, 4, pbc1, pbc0, pbc0, pbc0);
        int frontFace = psBuiltIns.EmitDxOp(pbBb, "dx.op.loadInput.i1", pbI1, 4, pbc2, pbc0, pbc0, pbc0);
        int combined = psBuiltIns.Emit(pbBb, LlvmInstKind.BinOp, pbI32, 0, operands: [sIdx, primId]);
        int asFloat = psBuiltIns.Emit(pbBb, LlvmInstKind.Cast, pbF32, 5, operands: [combined]);
        int ffFloat = psBuiltIns.Emit(pbBb, LlvmInstKind.Select, pbF32, 0, operands: [frontFace, asFloat, psBuiltIns.AddConstFloat(pbF32, 0.5f)]);
        psBuiltIns.EmitDxOp(pbBb, "dx.op.storeOutput.f32", psBuiltIns.VoidTypeId, 5, pbc0, pbc0, pbc0, ffFloat);
        psBuiltIns.EmitDxOp(pbBb, "dx.op.storeOutput.f32", psBuiltIns.VoidTypeId, 5, pbc1, pbc0, pbc0, ffFloat);
        psBuiltIns.EmitRet(pbBb);

        byte[] psBuiltInSpv = DxilToSpirVTranslator.Translate(psBuiltIns.Build(), profile);
        ValidateDxilSpirVEndToEnd(psBuiltInSpv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "RegressionFragmentBuiltInFlat");
    }

    [Fact]
    public void UnifiedSpirVBinaryValidator_ExhaustivePositiveAndNegativeMatrix()
    {
        // Build a minimal valid SPIR-V compute module as baseline.
        byte[] valid = BuildMinimalValidSpirV();
        var ok = SpirVBinaryValidator.Validate(
            valid,
            new SpirVValidationOptions(
                MaxSpirVVersion: SpirVConstants.Version15,
                ExpectedExecutionModel: SpirVExecutionModel.GLCompute,
                ExpectedEntryPoint: "main"));
        Assert.Equal(1, ok.FunctionCount);
        Assert.Equal(1, ok.BasicBlockCount);
        Assert.Contains(SpirVExecutionModel.GLCompute, ok.ExecutionModels);

        // Negative 1: truncated (<20 bytes)
        AssertRejected(new byte[16], SpirVValidationOptions.Default, "length");

        // Negative 2: misaligned (% 4 != 0)
        AssertRejected(new byte[22], SpirVValidationOptions.Default, "length");

        // Negative 3: bad magic
        byte[] badMagic = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badMagic.AsSpan(0, 4), 0xBAD0BEEFu);
        AssertRejected(badMagic, SpirVValidationOptions.Default, "magic");

        // Negative 4: unsupported version (2.0 and 1.7)
        byte[] badVer20 = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badVer20.AsSpan(4, 4), 0x00020000u);
        AssertRejected(badVer20, SpirVValidationOptions.Default, "version");

        byte[] badVer17 = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badVer17.AsSpan(4, 4), 0x00010700u);
        AssertRejected(badVer17, SpirVValidationOptions.Default, "version");

        // Negative 5: exceeds MaxSpirVVersion
        byte[] ver15 = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(ver15.AsSpan(4, 4), SpirVConstants.Version15);
        AssertRejected(ver15, new SpirVValidationOptions(MaxSpirVVersion: SpirVConstants.Version13), "exceeds maximum");

        // Negative 6: bound <= 1
        byte[] badBound = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badBound.AsSpan(12, 4), 1u);
        AssertRejected(badBound, SpirVValidationOptions.Default, "bound");

        // Negative 7: non-zero schema
        byte[] badSchema = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badSchema.AsSpan(16, 4), 1u);
        AssertRejected(badSchema, SpirVValidationOptions.Default, "schema");

        // Negative 8: bad instruction word count (0 and exceeding stream length)
        AssertRejected(WordsToBytes([SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 8u, 0u, 0u]), SpirVValidationOptions.Default, "word count");
        AssertRejected(WordsToBytes([SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 8u, 0u, (99u << 16) | SpirVOp.Capability, 1u]), SpirVValidationOptions.Default, "word count");

        // Negative 9: duplicate result ID
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (2u << 16) | SpirVOp.TypeBool, 1u
        ]), SpirVValidationOptions.Default, "Duplicate");

        // Negative 10: out-of-bounds result ID (>= bound and == 0)
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 4u, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 4u
        ]), SpirVValidationOptions.Default, "outside valid range");
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 4u, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 0u
        ]), SpirVValidationOptions.Default, "outside valid range");

        // Negative 11: missing OpMemoryModel
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (2u << 16) | SpirVOp.Label, 4u,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.FunctionEnd
        ]), SpirVValidationOptions.Default, "OpMemoryModel");

        // Negative 12: missing OpEntryPoint
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u
        ]), SpirVValidationOptions.Default, "OpEntryPoint");

        // Negative 13: nested OpFunction
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (5u << 16) | SpirVOp.Function, 1u, 4u, 0u, 2u
        ]), SpirVValidationOptions.Default, "OpFunction");

        // Negative 14: unterminated OpFunction (missing OpFunctionEnd)
        AssertRejected(valid[..^4], SpirVValidationOptions.Default, "OpFunctionEnd");

        // Negative 15: instruction outside active basic block (after OpReturn before OpFunctionEnd)
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (2u << 16) | SpirVOp.Label, 4u,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.Nop,
            (1u << 16) | SpirVOp.FunctionEnd
        ]), SpirVValidationOptions.Default, "outside an active");

        // Negative 16: ScFunction OpVariable outside entry block (in block 2)
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 16u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (3u << 16) | SpirVOp.TypeFloat, 5u, 32u,
            (4u << 16) | SpirVOp.TypePointer, 6u, SpirVStorageClass.Function, 5u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (2u << 16) | SpirVOp.Label, 4u,
            (2u << 16) | SpirVOp.Branch, 7u,
            (2u << 16) | SpirVOp.Label, 7u,
            (4u << 16) | SpirVOp.Variable, 6u, 8u, SpirVStorageClass.Function,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.FunctionEnd
        ]), SpirVValidationOptions.Default, "entry block");

        // Negative 17: mismatched stage execution model & mismatched entry point name
        AssertRejected(valid, new SpirVValidationOptions(ExpectedExecutionModel: SpirVExecutionModel.Vertex, ExpectedEntryPoint: "main"), "execution model");
        AssertRejected(valid, new SpirVValidationOptions(ExpectedExecutionModel: SpirVExecutionModel.GLCompute, ExpectedEntryPoint: "OtherEntry"), "not found");

        // Negative 18: unterminated string in OpName
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (3u << 16) | SpirVOp.Name, 1u, 0x41414141u // "AAAA" with no NUL terminator!
        ]), SpirVValidationOptions.Default, "Unterminated");

        // Negative 19: undefined OpEntryPoint target OpFunction ID (0-function module)
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u
        ]), SpirVValidationOptions.Default, "undefined OpFunction");

        // Negative 20: undefined OpEntryPoint interface ID
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (6u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u, 9u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (2u << 16) | SpirVOp.Label, 4u,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.FunctionEnd
        ]), SpirVValidationOptions.Default, "undefined interface");

        // Negative 21: duplicate OpMemoryModel
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 10u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u
        ]), SpirVValidationOptions.Default, "Duplicate");

        // Negative 22: module-scope opcodes inside a function (OpCapability, OpExtension, OpMemoryModel, OpEntryPoint, OpType*, OpConstant*, OpDecorate, OpMemberDecorate)
        uint[][] illegalModuleScopeOps =
        [
            [(2u << 16) | SpirVOp.Capability, SpirVCapability.Shader],
            [(2u << 16) | SpirVOp.Extension, 0x00414243u],
            [(3u << 16) | SpirVOp.MemoryModel, 0u, 1u],
            [(5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u],
            [(2u << 16) | SpirVOp.TypeBool, 7u],
            [(4u << 16) | SpirVOp.Constant, 5u, 7u, 0u],
            [(3u << 16) | SpirVOp.Decorate, 3u, SpirVDecoration.NoContraction],
            [(4u << 16) | SpirVOp.MemberDecorate, 1u, 0u, SpirVDecoration.Offset]
        ];
        foreach (uint[] illegalOp in illegalModuleScopeOps)
        {
            var words = new List<uint>
            {
                SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
                (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
                (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
                (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
                (2u << 16) | SpirVOp.TypeVoid, 1u,
                (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
                (3u << 16) | SpirVOp.TypeFloat, 5u, 32u,
                (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
                (2u << 16) | SpirVOp.Label, 4u
            };
            words.AddRange(illegalOp);
            words.Add((1u << 16) | SpirVOp.Return);
            words.Add((1u << 16) | SpirVOp.FunctionEnd);
            AssertRejected(WordsToBytes(words.ToArray()), SpirVValidationOptions.Default, "inside a function");
        }

        // Negative 23: non-debug executable opcode outside a function (module scope)
        AssertRejected(WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFloat, 5u, 32u,
            (4u << 16) | SpirVOp.Constant, 5u, 6u, 0u,
            (5u << 16) | SpirVOp.FAdd, 5u, 7u, 6u, 6u
        ]), SpirVValidationOptions.Default, "outside a function");

        // Negative 24: malformed block terminator word counts and out-of-bounds target label IDs
        uint[][] malformedTerminators =
        [
            [(3u << 16) | SpirVOp.Branch, 4u, 4u],                          // OpBranch len != 2
            [(2u << 16) | SpirVOp.Branch, 0u],                              // OpBranch target == 0
            [(2u << 16) | SpirVOp.Branch, 12u],                             // OpBranch target >= bound
            [(3u << 16) | SpirVOp.BranchConditional, 6u, 4u],               // OpBranchConditional len < 4
            [(4u << 16) | SpirVOp.BranchConditional, 6u, 12u, 4u],          // OpBranchConditional true target >= bound
            [(4u << 16) | SpirVOp.BranchConditional, 6u, 4u, 0u],           // OpBranchConditional false target == 0
            [(2u << 16) | SpirVOp.Switch, 6u],                              // OpSwitch len < 3
            [(4u << 16) | SpirVOp.Switch, 6u, 4u, 0u],                      // OpSwitch even word count
            [(5u << 16) | SpirVOp.Switch, 6u, 4u, 1u, 12u],                 // OpSwitch case target >= bound
            [(2u << 16) | SpirVOp.Return, 0u],                              // OpReturn len != 1
            [(1u << 16) | SpirVOp.ReturnValue],                             // OpReturnValue len != 2
            [(2u << 16) | SpirVOp.Kill, 0u],                                // OpKill len != 1
            [(2u << 16) | SpirVOp.Unreachable, 0u],                         // OpUnreachable len != 1
            [(2u << 16) | SpirVOp.TerminateInvocation, 0u]                  // OpTerminateInvocation len != 1
        ];
        foreach (uint[] badTerm in malformedTerminators)
        {
            var words = new List<uint>
            {
                SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
                (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
                (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
                (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
                (2u << 16) | SpirVOp.TypeVoid, 1u,
                (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
                (2u << 16) | SpirVOp.TypeBool, 5u,
                (3u << 16) | SpirVOp.ConstantTrue, 5u, 6u,
                (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
                (2u << 16) | SpirVOp.Label, 4u
            };
            words.AddRange(badTerm);
            words.Add((1u << 16) | SpirVOp.FunctionEnd);
            AssertRejected(WordsToBytes(words.ToArray()), SpirVValidationOptions.Default, "word");
        }

        // Positive: OpLine / OpNoLine between OpFunction and OpLabel plus module-scope debug/annotation instructions
        byte[] withDebugAndLine = WordsToBytes([
            SpirVConstants.MagicNumber, SpirVConstants.Version10, 0u, 12u, 0u,
            (2u << 16) | SpirVOp.Capability, SpirVCapability.Shader,
            (3u << 16) | SpirVOp.MemoryModel, 0u, 1u,
            (5u << 16) | SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, 3u, 0x6E69616Du, 0u,
            (3u << 16) | SpirVOp.String, 7u, 0x00632E61u,
            (4u << 16) | SpirVOp.Source, 2u, 450u, 7u,
            (2u << 16) | SpirVOp.ModuleProcessed, 0x00006B6Fu,
            (1u << 16) | SpirVOp.Nop,
            (2u << 16) | SpirVOp.DecorationGroup, 8u,
            (3u << 16) | SpirVOp.GroupDecorate, 8u, 3u,
            (2u << 16) | SpirVOp.TypeVoid, 1u,
            (3u << 16) | SpirVOp.TypeFunction, 2u, 1u,
            (5u << 16) | SpirVOp.Function, 1u, 3u, 0u, 2u,
            (4u << 16) | SpirVOp.Line, 7u, 10u, 1u,
            (1u << 16) | SpirVOp.NoLine,
            (2u << 16) | SpirVOp.Label, 4u,
            (1u << 16) | SpirVOp.Return,
            (1u << 16) | SpirVOp.FunctionEnd
        ]);
        var debugOk = SpirVBinaryValidator.Validate(withDebugAndLine);
        Assert.Equal(1, debugOk.FunctionCount);
        Assert.Equal(1, debugOk.BasicBlockCount);

        // SpirVModuleBuilder guards against 16-bit instruction word-count overflow and keeps BuildBytes idempotent.
        var overflowBuilder = new SpirVModuleBuilder();
        uint[] oversizedOperands = new uint[0x10000];
        Assert.Throws<InvalidOperationException>(() => SpirVModuleBuilder.Emit(overflowBuilder.FunctionBody, SpirVOp.CompositeConstruct, oversizedOperands));
        Assert.Throws<InvalidOperationException>(() => SpirVModuleBuilder.EmitPrefixed(overflowBuilder.FunctionBody, SpirVOp.CompositeConstruct, 1u, oversizedOperands));
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.Decorate(1u, SpirVDecoration.Offset, oversizedOperands));
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.MemberDecorate(1u, 0u, SpirVDecoration.Offset, oversizedOperands));
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.EmitEntryPoint(SpirVExecutionModel.GLCompute, 1u, "main", oversizedOperands));
        string oversizedName = new('a', 0x40000);
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.EmitName(1u, oversizedName));
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.AddExtension(oversizedName));
        Assert.Throws<InvalidOperationException>(() => overflowBuilder.EmitExtInstImport(1u, oversizedName));

        var idempotentBuilder = new SpirVModuleBuilder();
        idempotentBuilder.AddCapability(SpirVCapability.Shader);
        idempotentBuilder.EmitMemoryModel();
        uint iVoid = idempotentBuilder.GetVoidType();
        uint iFnTy = idempotentBuilder.AllocId();
        uint iMain = idempotentBuilder.AllocId();
        SpirVModuleBuilder.Emit(idempotentBuilder.Types, SpirVOp.TypeFunction, iFnTy, iVoid);
        idempotentBuilder.EmitEntryPoint(SpirVExecutionModel.GLCompute, iMain, "main", ReadOnlySpan<uint>.Empty);
        SpirVModuleBuilder.Emit(idempotentBuilder.FunctionBody, SpirVOp.Return);
        byte[] firstBuild = idempotentBuilder.BuildBytes(iVoid, iMain, iFnTy);
        byte[] secondBuild = idempotentBuilder.BuildBytes(iVoid, iMain, iFnTy);
        Assert.True(firstBuild.AsSpan().SequenceEqual(secondBuild));
        SpirVBinaryValidator.Validate(firstBuild);
    }

    [Fact]
    public void CrossComponent_ShaderPreviewServiceDxilVulkanRoundTrip_And_AllFuzzCorpusAndCrashReproducersFailClosed()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string corpusDir = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Corpus", "dxil-sm6");
        string regDir = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Regressions", "dxil-sm6");

        byte[] vsDxil = File.ReadAllBytes(Path.Combine(corpusDir, "vs_6_0_sample_level.bin"));
        byte[] psDxil = File.ReadAllBytes(Path.Combine(corpusDir, "ps_6_0_samples_deriv_discard.bin"));
        byte[] csDxil = File.ReadAllBytes(Path.Combine(corpusDir, "cs_6_0_buffers_atomics.bin"));

        // Cross-component ShaderPreviewService <-> DxilProgramParser <-> VulkanShaderTranslator <-> DxilToSpirVTranslator <-> SpirVBinaryValidator round-trip.
        Assert.True(ShaderPreviewService.IsDxilBytecode(vsDxil));
        Assert.Equal(PreviewShaderIrFormat.Dxil, ShaderPreviewService.DetectStageIrFormat(vsDxil));
        var vsRefl = ShaderPreviewService.ReflectDxilStage(vsDxil);
        Assert.Equal(DxilShaderKind.Vertex, vsRefl.ShaderKind);

        var vsStage = ShaderPreviewService.BuildDxilPreviewStage(vsDxil);
        Assert.Equal(vsDxil.Length, vsStage.Bytecode.Length);

        var gfxPass = ShaderPreviewService.PrepareDxilGraphicsPass("DxilPass", vsDxil, psDxil);
        Assert.Equal("DxilPass", gfxPass.PassName);
        Assert.NotNull(gfxPass.Vertex);
        Assert.NotNull(gfxPass.Fragment);

        var computeKernel = ShaderPreviewService.PrepareDxilComputeKernel("DxilCompute", "CSMain", csDxil);
        Assert.Equal("CSMain", computeKernel.Name);

        var vkProfile = CreateSm66Profile();
        var vkTranslator = new VulkanShaderTranslator(vkProfile);
        var vsResolved = vkTranslator.ResolveStage(gfxPass.Vertex.Bytecode, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Vertex, "main");
        var psResolved = vkTranslator.ResolveStage(gfxPass.Fragment.Bytecode, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Pixel, "main");
        var csResolved = vkTranslator.ResolveStage(computeKernel.Stage.Bytecode, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Compute, "main");

        Assert.True(vsResolved.WasTranslated && !vsResolved.FromCache);
        Assert.True(psResolved.WasTranslated && !psResolved.FromCache);
        Assert.True(csResolved.WasTranslated && !csResolved.FromCache);

        var reflector = CreatePermissiveReflector();
        ValidateDxilSpirVEndToEnd(vsResolved.SpirV, DxbcShaderStage.Vertex, vkProfile.MaxSpirVVersion, reflector, "CrossComponent/VS");
        ValidateDxilSpirVEndToEnd(psResolved.SpirV, DxbcShaderStage.Pixel, vkProfile.MaxSpirVVersion, reflector, "CrossComponent/PS");
        ValidateDxilSpirVEndToEnd(csResolved.SpirV, DxbcShaderStage.Compute, vkProfile.MaxSpirVVersion, reflector, "CrossComponent/CS");

        // Second resolve hits translator cache cleanly.
        var vsCached = vkTranslator.ResolveStage(gfxPass.Vertex.Bytecode, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Vertex, "main");
        Assert.True(vsCached.FromCache);
        Assert.Same(vsResolved.SpirV, vsCached.SpirV);

        // All 10 fuzz corpus seeds + all 3 crash regression reproducers: valid seeds validate, malformed/crash seeds fail closed with controlled exceptions only.
        string[] corpusFiles = Directory.GetFiles(corpusDir, "*.bin").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
        string[] regressionFiles = Directory.GetFiles(regDir, "*.bin").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(10, corpusFiles.Length);
        Assert.Equal(3, regressionFiles.Length);

        foreach (string file in corpusFiles.Concat(regressionFiles))
        {
            byte[] data = File.ReadAllBytes(file);
            try
            {
                var parsed = DxilProgramParser.Parse(data);
                byte[] translated = DxilToSpirVTranslator.Translate(parsed, vkProfile);
                var valRes = SpirVBinaryValidator.Validate(translated);
                string env = valRes.Version >= SpirVConstants.Version14 ? "vulkan1.2" : "vulkan1.1";
                bool extOk = SpirVExternalValidator.TryValidateWithSpirVVal(translated, env, out string? diag, out bool toolAvailable);
                Assert.True(toolAvailable, "spirv-val must be installed and available on PATH.");
                Assert.True(extOk, $"spirv-val failed for fuzz/regression seed {Path.GetFileName(file)}: {diag}");
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or EndOfStreamException)
            {
                // Expected controlled fail-closed exception on malformed or unsupported seeds/regressions.
            }
        }
    }

    private static SpirVValidationResult ValidateDxilSpirVEndToEnd(
        byte[] spirv,
        DxbcShaderStage stage,
        uint maxSpirVVersion,
        VulkanSpirVReflector reflector,
        string label)
    {
        uint execModel = stage switch
        {
            DxbcShaderStage.Vertex => SpirVExecutionModel.Vertex,
            DxbcShaderStage.Pixel => SpirVExecutionModel.Fragment,
            DxbcShaderStage.Compute => SpirVExecutionModel.GLCompute,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        var result = SpirVBinaryValidator.Validate(
            spirv,
            new SpirVValidationOptions(
                MaxSpirVVersion: maxSpirVVersion,
                ExpectedExecutionModel: execModel,
                ExpectedEntryPoint: "main",
                RequireStrictStringTermination: true));

        var dxilSummary = DxilToSpirVTranslator.ValidateSpirVWords(spirv);
        Assert.Equal(result.Version, dxilSummary.Version);
        Assert.Equal(result.Bound, dxilSummary.Bound);
        Assert.Equal(result.InstructionCount, dxilSummary.InstructionCount);
        Assert.Equal(result.FunctionCount, dxilSummary.FunctionCount);
        Assert.Equal(result.BasicBlockCount, dxilSummary.BasicBlockCount);

        if (result.Version == SpirVConstants.Version10)
        {
            using var ms = new MemoryStream(spirv, writable: false);
            var parsedModule = SpirV.Module.ReadFrom(ms);
            Assert.True(parsedModule.Instructions.Count > 5, $"{label}: SpirV.Module.ReadFrom returned too few instructions.");
        }

        // VulkanSpirVReflector enforces the Vulkan renderer's descriptor indexing capability policy:
        // allowing sampled-image bindless (5301/5302/5307) and failing closed on UBO/SSBO/StorageImage/Sampler
        // runtime descriptor arrays or non-uniform heap capabilities.
        bool usesNonSampledHeapIndexing = result.Capabilities.Any(static c => c is 5306u or 5308u or 5309u or 5310u or 5311u or 5312u)
            || (result.Capabilities.Contains(SpirVCapability.RuntimeDescriptorArray)
                && (result.Capabilities.Contains(SpirVCapability.StorageImageWriteWithoutFormat)
                    || result.Capabilities.Contains(SpirVCapability.StorageImageReadWithoutFormat)
                    || label.Contains("Heap", StringComparison.OrdinalIgnoreCase)));
        if (usesNonSampledHeapIndexing)
        {
            Assert.Throws<NotSupportedException>(() => reflector.ReflectSpirV(spirv, (ShaderPreviewProgramKind)stage, runtimeTextureCount: 1024));
        }
        else
        {
            var reflected = reflector.ReflectSpirV(spirv, (ShaderPreviewProgramKind)stage, runtimeTextureCount: 1024);
            Assert.Contains(reflected.EntryPoints, ep => ep.Name == "main" && ep.ExecutionModel == execModel);
        }

        // Verify structural invariants and validate EVERY translated DXIL shader against real Khronos spirv-val.
        var emittedOps = DecodeSpirVInstructions(spirv);
        var mergeTargets = new HashSet<uint>();
        for (int i = 0; i < emittedOps.Count; i++)
        {
            var (op, words) = emittedOps[i];
            Assert.True(
                op != SpirVOp.ImageQueryLod,
                $"{label}: DXIL shader unexpectedly emitted OpImageQueryLod (105).");
            if (op == SpirVOp.LoopMerge)
            {
                Assert.True(
                    i + 1 < emittedOps.Count
                    && emittedOps[i + 1].Opcode is SpirVOp.Branch or SpirVOp.BranchConditional,
                    $"{label}: DXIL shader emitted instruction {emittedOps[i + 1].Opcode} between OpLoopMerge and branch terminator.");
                Assert.True(mergeTargets.Add(words[1]), $"{label}: DXIL shader reused merge block %{words[1]}.");
            }
            else if (op == SpirVOp.SelectionMerge)
            {
                Assert.True(mergeTargets.Add(words[1]), $"{label}: DXIL shader reused merge block %{words[1]}.");
            }
        }

        string targetEnv = result.Version >= SpirVConstants.Version14 ? "vulkan1.2" : "vulkan1.1";
        bool extOk = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diag, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available on PATH.");
        Assert.True(extOk, $"spirv-val ({targetEnv}) failed for {label}: {diag}");

        return result;
    }

    private static void AssertRejected(byte[] bytes, SpirVValidationOptions options, string expectedSubstring)
    {
        bool ok = SpirVBinaryValidator.TryValidate(bytes, options, out string? err, out _);
        Assert.False(ok, $"Expected SpirVBinaryValidator to reject payload ({expectedSubstring}).");
        Assert.NotNull(err);
        Assert.Contains(expectedSubstring, err!, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => SpirVBinaryValidator.Validate(bytes, options));
    }

    private static byte[] BuildMinimalValidSpirV()
    {
        var builder = new SpirVModuleBuilder();
        builder.AddCapability(SpirVCapability.Shader);
        builder.EmitMemoryModel();
        uint tVoid = builder.AllocId();
        uint tFn = builder.AllocId();
        uint mainFn = builder.AllocId();
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeVoid, tVoid);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeFunction, tFn, tVoid);
        builder.EmitEntryPoint(SpirVExecutionModel.GLCompute, mainFn, "main", ReadOnlySpan<uint>.Empty);
        builder.EmitExecutionMode(mainFn, SpirVExecutionMode.LocalSize, 1u, 1u, 1u);
        SpirVModuleBuilder.Emit(builder.FunctionBody, SpirVOp.Return);
        return builder.BuildBytes(tVoid, mainFn, tFn);
    }

    private static byte[] WordsToBytes(uint[] words) =>
        MemoryMarshal.AsBytes(words.AsSpan()).ToArray();

    private static List<(uint Opcode, uint[] Words)> DecodeSpirVInstructions(byte[] spirvBytes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirvBytes.AsSpan());
        var list = new List<(uint Opcode, uint[] Words)>();
        int cursor = SpirVConstants.HeaderWordCount;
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

    private static List<(string Name, byte[] Bytes)> ExtractEmbeddedGzipBase64Constants(Type testType)
    {
        var fields = testType
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("GzipBase64", StringComparison.Ordinal))
            .OrderBy(static f => f.Name, StringComparer.Ordinal)
            .ToArray();
        var list = new List<(string, byte[])>(fields.Length);
        foreach (var f in fields)
        {
            string gzB64 = (string)f.GetRawConstantValue()!;
            byte[] compressed = Convert.FromBase64String(gzB64);
            using var input = new MemoryStream(compressed, writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gz.CopyTo(output);
            list.Add((f.Name, output.ToArray()));
        }
        return list;
    }

    private static VulkanSpirVReflector CreatePermissiveReflector()
    {
        var limits = new VulkanApi.VkPhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 1_000_000u,
            MaxPerStageDescriptorSamplers = 1_000_000u,
            MaxPerStageResources = 1_000_000u
        };
        var caps = new PreviewDeviceCapabilities(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 8,
            IsSoftwareRenderer: false,
            SupportsNativeSpirV: true,
            SupportsSeparateSamplers: true,
            MaxBindlessTextures: 16384,
            SupportsPartiallyBoundDescriptors: true,
            SupportsUpdateAfterBindDescriptors: true,
            SupportsVariableDescriptorCount: true);
        return new VulkanSpirVReflector(SpirVConstants.Version15, limits, updateAfterBind: true, caps);
    }

    private sealed class SyntheticDxilBuilder
    {
        private readonly DxilShaderKind _kind;
        private readonly LlvmModule _mod = new();
        private readonly LlvmFunction _fn;
        private readonly int _i32TypeId;
        private readonly Dictionary<string, int> _callees = new(StringComparer.Ordinal);
        private readonly Dictionary<int, int> _constI32Cache = new();

        public int VoidTypeId { get; }
        public List<DxilSignatureElement> InputSig { get; } = [];
        public List<DxilSignatureElement> OutputSig { get; } = [];
        public List<DxilResourceDecl> Srvs { get; } = [];
        public List<DxilResourceDecl> Uavs { get; } = [];
        public List<DxilResourceDecl> Cbvs { get; } = [];
        public List<DxilResourceDecl> Samplers { get; } = [];

        public SyntheticDxilBuilder(DxilShaderKind kind)
        {
            _kind = kind;
            VoidTypeId = AddType(new LlvmType { Kind = LlvmTypeKind.Void });
            _i32TypeId = AddType(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
            int fnTy = AddType(new LlvmType { Kind = LlvmTypeKind.Function, ReturnTypeId = VoidTypeId });
            _fn = new LlvmFunction { Id = 0, TypeId = fnTy, FunctionTypeId = fnTy, Name = "main", IsDeclaration = false };
            _mod.Functions.Add(_fn);
        }

        public int AddType(LlvmType type)
        {
            int id = _mod.Types.Count;
            _mod.Types.Add(type);
            return id;
        }

        public int AddWorkgroupGlobal(string name, int ptrTypeId, int pointeeTypeId)
        {
            var gv = new LlvmGlobalVar
            {
                Kind = LlvmValueKind.GlobalVar,
                Name = name,
                TypeId = ptrTypeId,
                PointeeTypeId = pointeeTypeId,
                AddressSpace = 3
            };
            int id = AddVal(gv);
            _mod.Globals.Add(gv);
            return id;
        }

        public LlvmBasicBlock AddBlock(string name)
        {
            var bb = new LlvmBasicBlock { Index = _fn.BasicBlocks.Count, Name = name };
            _fn.BasicBlocks.Add(bb);
            return bb;
        }

        public int AddConstInt(int typeId, long value) =>
            AddVal(new LlvmConstantInt { Kind = LlvmValueKind.ConstantInt, TypeId = typeId, SignedValue = value });

        public int AddConstFloat(int typeId, float value) =>
            AddVal(new LlvmConstantFloat { Kind = LlvmValueKind.ConstantFloat, TypeId = typeId, RawBits = BitConverter.SingleToUInt32Bits(value) });

        public int AddUndef(int typeId) =>
            AddVal(new LlvmValue { Kind = LlvmValueKind.ConstantUndef, TypeId = typeId });

        public int AddConstStruct(int structTypeId, uint field0, uint field1)
        {
            int f0 = AddConstInt(_i32TypeId, field0);
            int f1 = AddConstInt(_i32TypeId, field1);
            return AddVal(new LlvmConstantAggregate
            {
                Kind = LlvmValueKind.ConstantAggregate,
                TypeId = structTypeId,
                ElementValueIds = [f0, f1]
            });
        }

        public int Emit(LlvmBasicBlock bb, LlvmInstKind kind, int typeId, uint subOpcode, int[]? operands = null, int[]? indices = null)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = kind,
                TypeId = typeId,
                SubOpcode = subOpcode,
                OperandValueIds = operands ?? [],
                Indices = indices ?? []
            };
            int id = AddVal(inst);
            bb.Instructions.Add(inst);
            return id;
        }

        public int EmitDxOp(LlvmBasicBlock bb, string calleeName, int returnTypeId, int dxOp, params int[] extraOperands)
        {
            if (!_callees.TryGetValue(calleeName, out int calleeId))
            {
                calleeId = AddVal(new LlvmValue { Kind = LlvmValueKind.Function, Name = calleeName });
                _callees[calleeName] = calleeId;
            }
            if (!_constI32Cache.TryGetValue(dxOp, out int opConstId))
            {
                opConstId = AddConstInt(_i32TypeId, dxOp);
                _constI32Cache[dxOp] = opConstId;
            }
            int[] ops = new int[1 + extraOperands.Length];
            ops[0] = opConstId;
            Array.Copy(extraOperands, 0, ops, 1, extraOperands.Length);
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Call,
                TypeId = returnTypeId,
                CalleeValueId = calleeId,
                OperandValueIds = ops
            };
            int id = AddVal(inst);
            bb.Instructions.Add(inst);
            return id;
        }

        public int ReservePhi(LlvmBasicBlock bb, int typeId)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Phi,
                TypeId = typeId
            };
            int id = AddVal(inst);
            bb.Instructions.Add(inst);
            return id;
        }

        public void SetPhiIncoming(int phiValueId, params (int ValueId, int BlockIndex)[] incoming)
        {
            var orig = (LlvmInstruction)_fn.LocalValues[phiValueId];
            var updated = new LlvmInstruction
            {
                Id = orig.Id,
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Phi,
                TypeId = orig.TypeId,
                PhiIncoming = incoming
            };
            _fn.LocalValues[phiValueId] = updated;
            foreach (var bb in _fn.BasicBlocks)
            {
                int idx = bb.Instructions.IndexOf(orig);
                if (idx >= 0)
                {
                    bb.Instructions[idx] = updated;
                    break;
                }
            }
        }

        public void EmitBr(LlvmBasicBlock bb, int targetBlock)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Br,
                TypeId = VoidTypeId,
                IsConditional = false,
                TargetBlocks = [targetBlock]
            };
            AddVal(inst);
            bb.Instructions.Add(inst);
        }

        public void EmitCondBr(LlvmBasicBlock bb, int condValueId, int trueBlock, int falseBlock)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Br,
                TypeId = VoidTypeId,
                IsConditional = true,
                OperandValueIds = [condValueId],
                TargetBlocks = [trueBlock, falseBlock]
            };
            AddVal(inst);
            bb.Instructions.Add(inst);
        }

        public void EmitSwitch(LlvmBasicBlock bb, int selectorId, int defaultBlock, params (long CaseValue, int BlockIndex)[] cases)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Switch,
                TypeId = VoidTypeId,
                OperandValueIds = [selectorId],
                TargetBlocks = [defaultBlock],
                SwitchCases = cases
            };
            AddVal(inst);
            bb.Instructions.Add(inst);
        }

        public void EmitRet(LlvmBasicBlock bb)
        {
            var inst = new LlvmInstruction
            {
                Kind = LlvmValueKind.Instruction,
                InstKind = LlvmInstKind.Ret,
                TypeId = VoidTypeId
            };
            AddVal(inst);
            bb.Instructions.Add(inst);
        }

        public DxilProgram Build()
        {
            var stage = _kind.ToDxbcStage();
            var header = new DxilProgramHeader(_kind, 6, 6, 16, 1, 6, 16, 4);
            var container = new DxilContainer(header, [], [], [], [], null, null, null, 0, null);
            var refl = new DxilReflectionInfo(
                _kind, stage, 6, 6, 1, 6, "main",
                stage == DxbcShaderStage.Compute ? 8u : 0u,
                stage == DxbcShaderStage.Compute ? 1u : 0u,
                stage == DxbcShaderStage.Compute ? 1u : 0u,
                0, InputSig, OutputSig, [], Cbvs, Srvs, Uavs, Samplers);
            return new DxilProgram(container, _mod, _fn, refl);
        }

        private int AddVal(LlvmValue v)
        {
            v.Id = _fn.LocalValues.Count;
            _fn.LocalValues.Add(v);
            return v.Id;
        }
    }
}
