using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcOpcode
{
    public const uint Add = 0;
    public const uint And = 1;
    public const uint Break = 2;
    public const uint BreakC = 3;
    public const uint Call = 4;
    public const uint CallC = 5;
    public const uint Case = 6;
    public const uint Continue = 7;
    public const uint ContinueC = 8;
    public const uint Cut = 9;
    public const uint Default = 10;
    public const uint DerivRtx = 11;
    public const uint DerivRty = 12;
    public const uint Discard = 13;
    public const uint Div = 14;
    public const uint Dp2 = 15;
    public const uint Dp3 = 16;
    public const uint Dp4 = 17;
    public const uint Else = 18;
    public const uint Emit = 19;
    public const uint EmitThenCut = 20;
    public const uint EndIf = 21;
    public const uint EndLoop = 22;
    public const uint EndSwitch = 23;
    public const uint Eq = 24;
    public const uint Exp = 25;
    public const uint Frc = 26;
    public const uint FtoI = 27;
    public const uint FtoU = 28;
    public const uint Ge = 29;
    public const uint IAdd = 30;
    public const uint If = 31;
    public const uint IEq = 32;
    public const uint IGe = 33;
    public const uint ILt = 34;
    public const uint IMad = 35;
    public const uint IMax = 36;
    public const uint IMin = 37;
    public const uint IMul = 38;
    public const uint INe = 39;
    public const uint INeg = 40;
    public const uint IShl = 41;
    public const uint IShr = 42;
    public const uint ItoF = 43;
    public const uint Label = 44;
    public const uint Ld = 45;
    public const uint LdMs = 46;
    public const uint Log = 47;
    public const uint Loop = 48;
    public const uint Lt = 49;
    public const uint Mad = 50;
    public const uint Min = 51;
    public const uint Max = 52;
    public const uint CustomData = 53;
    public const uint Mov = 54;
    public const uint MovC = 55;
    public const uint Mul = 56;
    public const uint Ne = 57;
    public const uint Nop = 58;
    public const uint Not = 59;
    public const uint Or = 60;
    public const uint ResInfo = 61;
    public const uint Ret = 62;
    public const uint RetC = 63;
    public const uint RoundNe = 64;
    public const uint RoundNi = 65;
    public const uint RoundPi = 66;
    public const uint RoundZ = 67;
    public const uint Rsq = 68;
    public const uint Sample = 69;
    public const uint SampleC = 70;
    public const uint SampleCLz = 71;
    public const uint SampleL = 72;
    public const uint SampleD = 73;
    public const uint SampleB = 74;
    public const uint Sqrt = 75;
    public const uint Switch = 76;
    public const uint SinCos = 77;
    public const uint UDiv = 78;
    public const uint ULt = 79;
    public const uint UGe = 80;
    public const uint UMul = 81;
    public const uint UMad = 82;
    public const uint UMax = 83;
    public const uint UMin = 84;
    public const uint UShr = 85;
    public const uint UtoF = 86;
    public const uint Xor = 87;

    public const uint DclResource = 88;
    public const uint DclConstantBuffer = 89;
    public const uint DclSampler = 90;
    public const uint DclIndexRange = 91;
    public const uint DclGsOutputPrimitiveTopology = 92;
    public const uint DclGsInputPrimitive = 93;
    public const uint DclMaxOutputVertexCount = 94;
    public const uint DclInput = 95;
    public const uint DclInputSgv = 96;
    public const uint DclInputSiv = 97;
    public const uint DclInputPs = 98;
    public const uint DclInputPsSgv = 99;
    public const uint DclInputPsSiv = 100;
    public const uint DclOutput = 101;
    public const uint DclOutputSgv = 102;
    public const uint DclOutputSiv = 103;
    public const uint DclTemps = 104;
    public const uint DclIndexableTemp = 105;
    public const uint DclGlobalFlags = 106;

    public const uint Lod = 108;
    public const uint Gather4 = 109;
    public const uint SamplePos = 110;
    public const uint SampleInfo = 111;

    public const uint HsDecls = 113;
    public const uint HsControlPointPhase = 114;
    public const uint HsForkPhase = 115;
    public const uint HsJoinPhase = 116;
    public const uint EmitStream = 117;
    public const uint CutStream = 118;
    public const uint EmitThenCutStream = 119;
    public const uint InterfaceCall = 120;
    public const uint BufInfo = 121;
    public const uint DerivRtxCoarse = 122;
    public const uint DerivRtxFine = 123;
    public const uint DerivRtyCoarse = 124;
    public const uint DerivRtyFine = 125;
    public const uint Gather4C = 126;
    public const uint Gather4Po = 127;
    public const uint Gather4PoC = 128;
    public const uint Rcp = 129;
    public const uint F32toF16 = 130;
    public const uint F16toF32 = 131;
    public const uint UAddC = 132;
    public const uint USubB = 133;
    public const uint CountBits = 134;
    public const uint FirstBitHi = 135;
    public const uint FirstBitLo = 136;
    public const uint FirstBitSHi = 137;
    public const uint UBfe = 138;
    public const uint IBfe = 139;
    public const uint Bfi = 140;
    public const uint BfRev = 141;
    public const uint SwapC = 142;

    public const uint DclStream = 143;
    public const uint DclFunctionBody = 144;
    public const uint DclFunctionTable = 145;
    public const uint DclInterface = 146;
    public const uint DclInputControlPointCount = 147;
    public const uint DclOutputControlPointCount = 148;
    public const uint DclTessDomain = 149;
    public const uint DclTessPartitioning = 150;
    public const uint DclTessOutputPrimitive = 151;
    public const uint DclHsMaxTessFactor = 152;
    public const uint DclHsForkPhaseInstanceCount = 153;
    public const uint DclHsJoinPhaseInstanceCount = 154;
    public const uint DclThreadGroup = 155;
    public const uint DclUavTyped = 156;
    public const uint DclUavRaw = 157;
    public const uint DclUavStructured = 158;
    public const uint DclTgsmRaw = 159;
    public const uint DclTgsmStructured = 160;
    public const uint DclResourceRaw = 161;
    public const uint DclResourceStructured = 162;

    public const uint LdUavTyped = 163;
    public const uint StoreUavTyped = 164;
    public const uint LdRaw = 165;
    public const uint StoreRaw = 166;
    public const uint LdStructured = 167;
    public const uint StoreStructured = 168;
    public const uint AtomicAnd = 169;
    public const uint AtomicOr = 170;
    public const uint AtomicXor = 171;
    public const uint AtomicCmpStore = 172;
    public const uint AtomicIAdd = 173;
    public const uint AtomicIMax = 174;
    public const uint AtomicIMin = 175;
    public const uint AtomicUMax = 176;
    public const uint AtomicUMin = 177;
    public const uint ImmAtomicAlloc = 178;
    public const uint ImmAtomicConsume = 179;
    public const uint ImmAtomicIAdd = 180;
    public const uint ImmAtomicAnd = 181;
    public const uint ImmAtomicOr = 182;
    public const uint ImmAtomicXor = 183;
    public const uint ImmAtomicExch = 184;
    public const uint ImmAtomicCmpExch = 185;
    public const uint ImmAtomicIMax = 186;
    public const uint ImmAtomicIMin = 187;
    public const uint ImmAtomicUMax = 188;
    public const uint ImmAtomicUMin = 189;
    public const uint Sync = 190;

    public const uint DAdd = 191;
    public const uint DMax = 192;
    public const uint DMin = 193;
    public const uint DMul = 194;
    public const uint DEq = 195;
    public const uint DGe = 196;
    public const uint DLt = 197;
    public const uint DNe = 198;
    public const uint DMov = 199;
    public const uint DMovC = 200;
    public const uint DtoF = 201;
    public const uint FtoD = 202;
    public const uint EvalSnapped = 203;
    public const uint EvalSampleIndex = 204;
    public const uint EvalCentroid = 205;
    public const uint DclGsInstanceCount = 206;

    public static bool IsDeclaration(uint opcode) =>
        opcode is (>= DclResource and <= DclGlobalFlags)
            or (>= DclStream and <= DclResourceStructured)
            or DclGsInstanceCount;
}

internal static class DxbcParser
{
    private const uint CustomDataImmediateConstantBuffer = 3;
    private const uint MaxTempRegisters = 4096;
    private const uint MaxIndexableTempRegisters = 4096;
    private const uint MaxConstantBufferVec4s = 4096;
    private const uint MaxTgsmBytes = 32768;
    private const uint MaxThreadGroupThreads = 1024;
    private const uint MaxThreadGroupZ = 64;

    internal static DxbcProgram Parse(byte[] bytecode)
    {
        ArgumentNullException.ThrowIfNull(bytecode);
        return Parse(bytecode.AsSpan());
    }

    internal static DxbcProgram Parse(ReadOnlySpan<byte> bytecode)
    {
        if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8))
        {
            throw new InvalidDataException("Invalid DXBC magic header.");
        }

        uint totalSize = ReadUInt(bytecode, 24);
        if (totalSize != bytecode.Length)
        {
            throw new InvalidDataException($"DXBC container size mismatch: header={totalSize}, actual={bytecode.Length}.");
        }

        uint chunkCount = ReadUInt(bytecode, 28);
        if (chunkCount == 0 || chunkCount > 64 || 32 + chunkCount * 4 > bytecode.Length)
        {
            throw new InvalidDataException($"Invalid DXBC chunk count {chunkCount}.");
        }

        ReadOnlySpan<byte> shaderChunk = default;
        List<DxbcSignatureElement> inputs = [];
        List<DxbcSignatureElement> outputs = [];
        List<DxbcSignatureElement> patchConstants = [];

        for (int i = 0; i < chunkCount; i++)
        {
            uint offset = ReadUInt(bytecode, 32 + i * 4);
            if (offset < 32 + chunkCount * 4 || offset > bytecode.Length - 8)
            {
                throw new InvalidDataException($"Invalid DXBC chunk offset {offset}.");
            }

            uint length = ReadUInt(bytecode, (int)offset + 4);
            if (length > bytecode.Length - offset - 8)
            {
                throw new InvalidDataException($"Invalid DXBC chunk length {length}.");
            }

            var fourCc = bytecode.Slice((int)offset, 4);
            var payload = bytecode.Slice((int)offset + 8, (int)length);

            if (fourCc.SequenceEqual("SHDR"u8) || fourCc.SequenceEqual("SHEX"u8))
            {
                shaderChunk = payload;
            }
            else if (fourCc.SequenceEqual("ISGN"u8))
            {
                inputs = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("ISG1"u8))
            {
                inputs = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSGN"u8))
            {
                outputs = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("OSG5"u8))
            {
                outputs = ParseSignature(payload, entrySize: 28, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSG1"u8))
            {
                outputs = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("PCSG"u8))
            {
                patchConstants = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("PSG1"u8))
            {
                patchConstants = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
        }

        if (shaderChunk.IsEmpty || shaderChunk.Length < 8 || shaderChunk.Length % 4 != 0)
        {
            throw new InvalidDataException("DXBC container does not contain a valid SHDR/SHEX chunk.");
        }

        uint versionToken = ReadUInt(shaderChunk, 0);
        uint declaredWords = ReadUInt(shaderChunk, 4);
        if (declaredWords != shaderChunk.Length / 4)
        {
            throw new InvalidDataException($"DXBC shader token length mismatch: header={declaredWords}, actual={shaderChunk.Length / 4}.");
        }

        uint stageRaw = versionToken >> 16;
        if (stageRaw > (uint)DxbcShaderStage.Compute)
        {
            throw new NotSupportedException($"Unsupported DXBC shader stage {stageRaw}.");
        }

        var stage = (DxbcShaderStage)stageRaw;
        int major = (int)((versionToken >> 4) & 0xF);
        int minor = (int)(versionToken & 0xF);
        if (major is not (4 or 5))
        {
            throw new NotSupportedException($"Unsupported DXBC shader model {major}.{minor}.");
        }

        int wordCount = (int)declaredWords;
        var words = new uint[wordCount];
        for (int i = 0; i < wordCount; i++)
        {
            words[i] = ReadUInt(shaderChunk, i * 4);
        }

        int tempCount = 0;
        var indexableTemps = new List<DxbcIndexableTempDecl>();
        var constantBuffers = new List<DxbcConstantBufferDecl>();
        var resources = new List<DxbcResourceDecl>();
        var samplers = new List<DxbcSamplerDecl>();
        var uavs = new List<DxbcUavDecl>();
        var tgsms = new List<DxbcTgsmDecl>();
        var inputDecls = new List<DxbcInputDecl>();
        var outputDecls = new List<DxbcOutputDecl>();
        uint[] immediateCb = [];
        uint threadsX = 1, threadsY = 1, threadsZ = 1;
        uint inputControlPoints = 0, outputControlPoints = 0;
        var tessDomain = DxbcTessellatorDomain.Undefined;
        var tessPartitioning = DxbcTessellatorPartitioning.Undefined;
        var tessOutputPrimitive = DxbcTessellatorOutputPrimitive.Undefined;
        var gsInputPrimitive = DxbcPrimitiveTopologyType.Undefined;
        var gsOutputTopology = DxbcOutputTopology.Undefined;
        uint gsMaxOutputVertices = 0;

        var instructions = new List<DxbcInstruction>();

        int pos = 2;
        while (pos < wordCount)
        {
            uint token = words[pos];
            uint opcode = token & 0x7FFu;

            if (opcode == DxbcOpcode.CustomData)
            {
                if (pos + 2 > wordCount)
                {
                    throw new InvalidDataException("Truncated DXBC customdata instruction.");
                }

                uint customClass = (token >> 11) & 0x1FFFFFu;
                uint customLength = words[pos + 1];
                if (customLength < 2 || pos + customLength > wordCount)
                {
                    throw new InvalidDataException($"Invalid DXBC customdata length {customLength}.");
                }

                if (customClass == CustomDataImmediateConstantBuffer)
                {
                    int dataCount = (int)customLength - 2;
                    immediateCb = new uint[dataCount];
                    Array.Copy(words, pos + 2, immediateCb, 0, dataCount);
                }

                pos += (int)customLength;
                continue;
            }

            int instLength = (int)((token >> 24) & 0x7Fu);
            if (instLength == 0 || pos + instLength > wordCount)
            {
                throw new InvalidDataException($"Invalid DXBC instruction length {instLength} at word {pos} for opcode {opcode}.");
            }

            int instEnd = pos + instLength;
            int cursor = pos + 1;

            int texOffsetU = 0, texOffsetV = 0, texOffsetW = 0;
            bool hasTexOffset = false;
            var extResDim = DxbcResourceDimension.Unknown;
            uint extReturnTypes = 0;

            bool extended = (token & 0x80000000u) != 0;
            while (extended)
            {
                if (cursor >= instEnd)
                {
                    throw new InvalidDataException("Truncated DXBC extended opcode token.");
                }

                uint extToken = words[cursor++];
                uint extType = extToken & 0x3Fu;
                if (extType == 1) // D3D10_SB_EXTENDED_OPCODE_SAMPLE_CONTROLS
                {
                    texOffsetU = SignExtend4((extToken >> 9) & 0xFu);
                    texOffsetV = SignExtend4((extToken >> 13) & 0xFu);
                    texOffsetW = SignExtend4((extToken >> 17) & 0xFu);
                    hasTexOffset = true;
                }
                else if (extType == 2) // D3D11_SB_EXTENDED_OPCODE_RESOURCE_DIM
                {
                    extResDim = (DxbcResourceDimension)((extToken >> 6) & 0x1Fu);
                }
                else if (extType == 3) // D3D11_SB_EXTENDED_OPCODE_RESOURCE_RETURN_TYPE
                {
                    extReturnTypes = (extToken >> 6) & 0xFFFFu;
                }

                extended = (extToken & 0x80000000u) != 0;
            }

            uint controls = (token >> 11) & 0x1FFFu;

            if (DxbcOpcode.IsDeclaration(opcode))
            {
                ParseDeclaration(
                    opcode,
                    token,
                    controls,
                    words,
                    cursor,
                    instEnd,
                    ref tempCount,
                    indexableTemps,
                    constantBuffers,
                    resources,
                    samplers,
                    uavs,
                    tgsms,
                    inputDecls,
                    outputDecls,
                    ref threadsX,
                    ref threadsY,
                    ref threadsZ,
                    ref inputControlPoints,
                    ref outputControlPoints,
                    ref tessDomain,
                    ref tessPartitioning,
                    ref tessOutputPrimitive,
                    ref gsInputPrimitive,
                    ref gsOutputTopology,
                    ref gsMaxOutputVertices);

                pos = instEnd;
                continue;
            }

            // Hull shader phase markers have no operands, but we keep them in the instruction stream
            // so the translator can split HS phases cleanly.
            var operands = new List<DxbcOperand>();
            while (cursor < instEnd)
            {
                operands.Add(ReadOperand(words, ref cursor, instEnd));
            }

            bool saturate = (token & (1u << 13)) != 0;
            bool testNonZero = (token & (1u << 18)) != 0;
            uint preciseMask = (token >> 19) & 0xFu;

            instructions.Add(new DxbcInstruction(
                opcode,
                token,
                saturate,
                testNonZero,
                preciseMask,
                controls,
                texOffsetU,
                texOffsetV,
                texOffsetW,
                hasTexOffset,
                extResDim,
                extReturnTypes,
                operands.ToArray(),
                []));

            pos = instEnd;
        }

        return new DxbcProgram(
            stage,
            major,
            minor,
            inputs,
            outputs,
            patchConstants,
            tempCount,
            indexableTemps,
            constantBuffers,
            resources,
            samplers,
            uavs,
            tgsms,
            inputDecls,
            outputDecls,
            immediateCb,
            threadsX,
            threadsY,
            threadsZ,
            inputControlPoints,
            outputControlPoints,
            tessDomain,
            tessPartitioning,
            tessOutputPrimitive,
            gsInputPrimitive,
            gsOutputTopology,
            gsMaxOutputVertices,
            instructions);
    }

    private static void ParseDeclaration(
        uint opcode,
        uint token,
        uint controls,
        uint[] words,
        int cursor,
        int instEnd,
        ref int tempCount,
        List<DxbcIndexableTempDecl> indexableTemps,
        List<DxbcConstantBufferDecl> constantBuffers,
        List<DxbcResourceDecl> resources,
        List<DxbcSamplerDecl> samplers,
        List<DxbcUavDecl> uavs,
        List<DxbcTgsmDecl> tgsms,
        List<DxbcInputDecl> inputDecls,
        List<DxbcOutputDecl> outputDecls,
        ref uint threadsX,
        ref uint threadsY,
        ref uint threadsZ,
        ref uint inputControlPoints,
        ref uint outputControlPoints,
        ref DxbcTessellatorDomain tessDomain,
        ref DxbcTessellatorPartitioning tessPartitioning,
        ref DxbcTessellatorOutputPrimitive tessOutputPrimitive,
        ref DxbcPrimitiveTopologyType gsInputPrimitive,
        ref DxbcOutputTopology gsOutputTopology,
        ref uint gsMaxOutputVertices)
    {
        switch (opcode)
        {
            case DxbcOpcode.DclTemps:
                if (cursor < instEnd)
                {
                    uint declared = words[cursor];
                    if (declared > MaxTempRegisters)
                    {
                        throw new InvalidDataException($"DXBC temp register count {declared} exceeds D3D11 limit ({MaxTempRegisters}).");
                    }
                    tempCount = Math.Max(tempCount, (int)declared);
                }
                break;

            case DxbcOpcode.DclIndexableTemp:
                if (cursor + 3 <= instEnd)
                {
                    uint index = words[cursor];
                    uint regCount = words[cursor + 1];
                    uint compCount = words[cursor + 2];
                    if (index > MaxIndexableTempRegisters || regCount == 0 || regCount > MaxIndexableTempRegisters || compCount == 0 || compCount > 4)
                    {
                        throw new InvalidDataException(
                            $"Invalid DXBC indexable temp declaration x{index}[{regCount}].{compCount}.");
                    }
                    indexableTemps.Add(new DxbcIndexableTempDecl(
                        (int)index,
                        regCount,
                        compCount));
                }
                break;

            case DxbcOpcode.DclGlobalFlags:
                break;

            case DxbcOpcode.DclConstantBuffer:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint rawVec4Count = op.Indices.Length > 1 ? op.Indices[1].Immediate : 1u;
                if (rawVec4Count > MaxConstantBufferVec4s)
                {
                    throw new InvalidDataException($"DXBC constant buffer size {rawVec4Count} exceeds D3D11 limit ({MaxConstantBufferVec4s}).");
                }
                int vec4Count = (int)rawVec4Count;
                bool dynamicIndexed = (controls & 1u) != 0;
                constantBuffers.Add(new DxbcConstantBufferDecl(slot, vec4Count, dynamicIndexed));
                break;
            }

            case DxbcOpcode.DclResource:
            {
                var dim = (DxbcResourceDimension)(controls & 0x1Fu);
                uint sampleCount = (controls >> 5) & 0x7Fu;
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint retToken = cursor < instEnd ? words[cursor] : 0x5555u;
                var retType = (DxbcReturnType)(retToken & 0xFu);
                resources.Add(new DxbcResourceDecl(slot, dim, retType, sampleCount, Stride: 0));
                break;
            }

            case DxbcOpcode.DclResourceRaw:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                resources.Add(new DxbcResourceDecl(slot, DxbcResourceDimension.RawBuffer, DxbcReturnType.UInt, 0, Stride: 4));
                break;
            }

            case DxbcOpcode.DclResourceStructured:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint stride = cursor < instEnd ? words[cursor] : 4;
                resources.Add(new DxbcResourceDecl(slot, DxbcResourceDimension.StructuredBuffer, DxbcReturnType.Mixed, 0, stride));
                break;
            }

            case DxbcOpcode.DclSampler:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint mode = controls & 0xFu;
                samplers.Add(new DxbcSamplerDecl(slot, IsComparison: mode == 1));
                break;
            }

            case DxbcOpcode.DclUavTyped:
            {
                var dim = (DxbcResourceDimension)(controls & 0x1Fu);
                bool coherent = ((controls >> 5) & 1u) != 0;
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint retToken = cursor < instEnd ? words[cursor] : 0x5555u;
                var retType = (DxbcReturnType)(retToken & 0xFu);
                uavs.Add(new DxbcUavDecl(slot, dim, retType, Stride: 0, coherent, HasCounter: false));
                break;
            }

            case DxbcOpcode.DclUavRaw:
            {
                bool coherent = ((controls >> 5) & 1u) != 0;
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uavs.Add(new DxbcUavDecl(slot, DxbcResourceDimension.RawBuffer, DxbcReturnType.UInt, Stride: 4, coherent, HasCounter: false));
                break;
            }

            case DxbcOpcode.DclUavStructured:
            {
                bool coherent = ((controls >> 5) & 1u) != 0;
                bool hasCounter = ((controls >> 6) & 1u) != 0;
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint stride = cursor < instEnd ? words[cursor] : 4;
                uavs.Add(new DxbcUavDecl(slot, DxbcResourceDimension.StructuredBuffer, DxbcReturnType.Mixed, stride, coherent, hasCounter));
                break;
            }

            case DxbcOpcode.DclTgsmRaw:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint byteCount = cursor < instEnd ? words[cursor] : 0;
                if (byteCount == 0 || byteCount > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"DXBC raw TGSM size {byteCount} bytes exceeds D3D11 limit ({MaxTgsmBytes}).");
                }
                ulong existingBytes = 0;
                foreach (var existing in tgsms) existingBytes += (ulong)existing.Stride * existing.Count;
                if (existingBytes + byteCount > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"Cumulative DXBC TGSM size exceeds D3D11 limit ({MaxTgsmBytes} bytes).");
                }
                tgsms.Add(new DxbcTgsmDecl(slot, Stride: 4, Count: (byteCount + 3) / 4, IsStructured: false));
                break;
            }

            case DxbcOpcode.DclTgsmStructured:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint stride = cursor < instEnd ? words[cursor++] : 4;
                uint count = cursor < instEnd ? words[cursor] : 0;
                if (stride == 0 || (stride & 3u) != 0 || count == 0 || (ulong)stride * count > MaxTgsmBytes)
                {
                    throw new InvalidDataException(
                        $"Invalid DXBC structured TGSM declaration (stride={stride}, count={count}, max={MaxTgsmBytes} bytes).");
                }
                ulong existingBytes = 0;
                foreach (var existing in tgsms) existingBytes += (ulong)existing.Stride * existing.Count;
                if (existingBytes + (ulong)stride * count > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"Cumulative DXBC TGSM size exceeds D3D11 limit ({MaxTgsmBytes} bytes).");
                }
                tgsms.Add(new DxbcTgsmDecl(slot, stride, count, IsStructured: true));
                break;
            }

            case DxbcOpcode.DclThreadGroup:
                if (cursor + 3 <= instEnd)
                {
                    uint tx = words[cursor];
                    uint ty = words[cursor + 1];
                    uint tz = words[cursor + 2];
                    if (tx == 0 || ty == 0 || tz == 0 || tx > MaxThreadGroupThreads || ty > MaxThreadGroupThreads || tz > MaxThreadGroupZ
                        || (ulong)tx * ty * tz > MaxThreadGroupThreads)
                    {
                        throw new InvalidDataException(
                            $"Invalid DXBC thread group dimensions ({tx}, {ty}, {tz}); max {MaxThreadGroupThreads} threads.");
                    }
                    threadsX = tx;
                    threadsY = ty;
                    threadsZ = tz;
                }
                break;

            case DxbcOpcode.DclInput:
            case DxbcOpcode.DclInputSgv:
            case DxbcOpcode.DclInputSiv:
            case DxbcOpcode.DclInputPs:
            case DxbcOpcode.DclInputPsSgv:
            case DxbcOpcode.DclInputPsSiv:
            {
                var interp = opcode is DxbcOpcode.DclInputPs or DxbcOpcode.DclInputPsSgv or DxbcOpcode.DclInputPsSiv
                    ? (DxbcInterpolationMode)(controls & 0xFu)
                    : DxbcInterpolationMode.Undefined;
                var op = ReadOperand(words, ref cursor, instEnd);
                var sv = DxbcSystemValue.Undefined;
                if (opcode is DxbcOpcode.DclInputSgv or DxbcOpcode.DclInputSiv or DxbcOpcode.DclInputPsSgv or DxbcOpcode.DclInputPsSiv
                    && cursor < instEnd)
                {
                    sv = (DxbcSystemValue)words[cursor];
                }

                if (op.Type is DxbcOperandType.Input or DxbcOperandType.InputControlPoint or DxbcOperandType.InputPatchConstant)
                {
                    uint reg = op.Indices.Length switch
                    {
                        1 => op.Indices[0].Immediate,
                        >= 2 => op.Indices[1].Immediate,
                        _ => 0
                    };
                    uint arrayLen = op.Indices.Length >= 2 ? op.Indices[0].Immediate : 0;
                    inputDecls.Add(new DxbcInputDecl(reg, op.WriteMask, interp, sv, op.Indices.Length >= 2, arrayLen));
                }
                break;
            }

            case DxbcOpcode.DclOutput:
            case DxbcOpcode.DclOutputSgv:
            case DxbcOpcode.DclOutputSiv:
            {
                var op = ReadOperand(words, ref cursor, instEnd);
                var sv = DxbcSystemValue.Undefined;
                if (opcode is DxbcOpcode.DclOutputSgv or DxbcOpcode.DclOutputSiv && cursor < instEnd)
                {
                    sv = (DxbcSystemValue)words[cursor];
                }

                if (op.Type is DxbcOperandType.Output or DxbcOperandType.OutputControlPoint)
                {
                    uint reg = op.Indices.Length switch
                    {
                        1 => op.Indices[0].Immediate,
                        >= 2 => op.Indices[1].Immediate,
                        _ => 0
                    };
                    outputDecls.Add(new DxbcOutputDecl(reg, op.WriteMask, sv));
                }
                break;
            }

            case DxbcOpcode.DclGsInputPrimitive:
                gsInputPrimitive = (DxbcPrimitiveTopologyType)(controls & 0x3Fu);
                break;

            case DxbcOpcode.DclGsOutputPrimitiveTopology:
                gsOutputTopology = (DxbcOutputTopology)(controls & 0x3Fu);
                break;

            case DxbcOpcode.DclMaxOutputVertexCount:
                if (cursor < instEnd)
                {
                    gsMaxOutputVertices = words[cursor];
                }
                break;

            case DxbcOpcode.DclInputControlPointCount:
                inputControlPoints = controls & 0x3Fu;
                break;

            case DxbcOpcode.DclOutputControlPointCount:
                outputControlPoints = controls & 0x3Fu;
                break;

            case DxbcOpcode.DclTessDomain:
                tessDomain = (DxbcTessellatorDomain)(controls & 0x3u);
                break;

            case DxbcOpcode.DclTessPartitioning:
                tessPartitioning = (DxbcTessellatorPartitioning)(controls & 0x7u);
                break;

            case DxbcOpcode.DclTessOutputPrimitive:
                tessOutputPrimitive = (DxbcTessellatorOutputPrimitive)(controls & 0x7u);
                break;

            case DxbcOpcode.DclIndexRange:
            case DxbcOpcode.DclStream:
            case DxbcOpcode.DclFunctionBody:
            case DxbcOpcode.DclFunctionTable:
            case DxbcOpcode.DclInterface:
            case DxbcOpcode.DclHsMaxTessFactor:
            case DxbcOpcode.DclHsForkPhaseInstanceCount:
            case DxbcOpcode.DclHsJoinPhaseInstanceCount:
            case DxbcOpcode.DclGsInstanceCount:
                break;
        }
    }

    private static DxbcOperand ReadOperand(uint[] words, ref int cursor, int limit)
    {
        if (cursor >= limit)
        {
            throw new InvalidDataException("Truncated DXBC operand.");
        }

        uint token = words[cursor++];
        uint numCompCode = token & 0x3u;
        int compCount = numCompCode switch
        {
            0 => 0,
            1 => 1,
            2 => 4,
            _ => throw new InvalidDataException($"Unsupported DXBC operand component count code {numCompCode}.")
        };

        var selMode = DxbcOperandSelectionMode.Mask;
        byte writeMask = 0xF;
        byte swX = 0, swY = 1, swZ = 2, swW = 3;

        if (compCount == 4)
        {
            selMode = (DxbcOperandSelectionMode)((token >> 2) & 0x3u);
            switch (selMode)
            {
                case DxbcOperandSelectionMode.Mask:
                    writeMask = (byte)((token >> 4) & 0xFu);
                    break;
                case DxbcOperandSelectionMode.Swizzle:
                    swX = (byte)((token >> 4) & 0x3u);
                    swY = (byte)((token >> 6) & 0x3u);
                    swZ = (byte)((token >> 8) & 0x3u);
                    swW = (byte)((token >> 10) & 0x3u);
                    break;
                case DxbcOperandSelectionMode.Select1:
                    swX = swY = swZ = swW = (byte)((token >> 4) & 0x3u);
                    writeMask = (byte)(1 << swX);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported DXBC operand selection mode {selMode}.");
            }
        }
        else if (compCount == 1)
        {
            writeMask = 1;
            swX = swY = swZ = swW = 0;
        }

        var opType = (DxbcOperandType)((token >> 12) & 0xFFu);
        int indexDim = (int)((token >> 20) & 0x3u);

        bool negate = false;
        bool abs = false;
        bool extended = (token & 0x80000000u) != 0;
        while (extended)
        {
            if (cursor >= limit)
            {
                throw new InvalidDataException("Truncated DXBC extended operand token.");
            }

            uint ext = words[cursor++];
            uint extType = ext & 0x3Fu;
            if (extType == 1) // D3D10_SB_EXTENDED_OPERAND_MODIFIER
            {
                uint mod = (ext >> 6) & 0xFFu;
                negate = (mod & 1u) != 0;
                abs = (mod & 2u) != 0;
            }
            extended = (ext & 0x80000000u) != 0;
        }

        uint[] immValues = [];
        if (opType == DxbcOperandType.Immediate32)
        {
            int count = compCount == 4 ? 4 : 1;
            if (cursor + count > limit)
            {
                throw new InvalidDataException("Truncated DXBC immediate32 operand.");
            }

            immValues = new uint[count];
            for (int i = 0; i < count; i++)
            {
                immValues[i] = words[cursor++];
            }
        }
        else if (opType == DxbcOperandType.Immediate64)
        {
            int count = compCount == 4 ? 4 : 2;
            if (cursor + count > limit)
            {
                throw new InvalidDataException("Truncated DXBC immediate64 operand.");
            }

            immValues = new uint[count];
            for (int i = 0; i < count; i++)
            {
                immValues[i] = words[cursor++];
            }
        }

        var indices = indexDim == 0 ? Array.Empty<DxbcOperandIndex>() : new DxbcOperandIndex[indexDim];
        for (int dim = 0; dim < indexDim; dim++)
        {
            uint rep = (token >> (22 + dim * 3)) & 0x7u;
            switch (rep)
            {
                case 0: // Immediate32
                    if (cursor >= limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate operand index.");
                    }
                    indices[dim] = new DxbcOperandIndex(words[cursor++], null, IsRelative: false);
                    break;
                case 1: // Immediate64
                    if (cursor + 2 > limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate64 operand index.");
                    }
                    indices[dim] = new DxbcOperandIndex(words[cursor], null, IsRelative: false);
                    cursor += 2;
                    break;
                case 2: // Relative
                {
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(0, rel, IsRelative: true);
                    break;
                }
                case 3: // Immediate32 + Relative
                {
                    if (cursor >= limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate+relative operand index.");
                    }
                    uint imm = words[cursor++];
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(imm, rel, IsRelative: true);
                    break;
                }
                case 4: // Immediate64 + Relative
                {
                    if (cursor + 2 > limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate64+relative operand index.");
                    }
                    uint imm = words[cursor];
                    cursor += 2;
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(imm, rel, IsRelative: true);
                    break;
                }
                default:
                    throw new InvalidDataException($"Unsupported DXBC operand index representation {rep}.");
            }
        }

        return new DxbcOperand(
            opType,
            compCount,
            selMode,
            writeMask,
            swX,
            swY,
            swZ,
            swW,
            indices,
            immValues,
            negate,
            abs);
    }

    private static List<DxbcSignatureElement> ParseSignature(ReadOnlySpan<byte> payload, int entrySize, bool hasStream)
    {
        if (payload.Length < 8)
        {
            throw new InvalidDataException("Truncated DXBC signature chunk.");
        }

        uint count = ReadUInt(payload, 0);
        if (count > 64 || 8 + count * (uint)entrySize > payload.Length)
        {
            throw new InvalidDataException($"Invalid DXBC signature count {count}.");
        }

        var result = new List<DxbcSignatureElement>((int)count);
        int fieldShift = hasStream ? 4 : 0;
        for (int i = 0; i < count; i++)
        {
            int start = 8 + i * entrySize;
            uint stream = hasStream ? ReadUInt(payload, start) : 0;
            uint nameOffset = ReadUInt(payload, start + fieldShift);
            uint semanticIndex = ReadUInt(payload, start + fieldShift + 4);
            var systemValue = (DxbcSystemValue)ReadUInt(payload, start + fieldShift + 8);
            var compType = (DxbcComponentType)ReadUInt(payload, start + fieldShift + 12);
            uint register = ReadUInt(payload, start + fieldShift + 16);
            byte mask = payload[start + fieldShift + 20];
            byte rwMask = payload[start + fieldShift + 21];

            string semantic = ReadNullTerminatedAscii(payload, (int)nameOffset);
            result.Add(new DxbcSignatureElement(semantic, semanticIndex, systemValue, compType, register, mask, rwMask, stream));
        }

        return result;
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, int offset)
    {
        if ((uint)offset >= (uint)data.Length)
        {
            throw new InvalidDataException($"Invalid DXBC string offset {offset}.");
        }

        var slice = data[offset..];
        int end = slice.IndexOf((byte)0);
        if (end <= 0 || end > 128)
        {
            throw new InvalidDataException("Invalid DXBC semantic name string.");
        }

        return Encoding.ASCII.GetString(slice[..end]);
    }

    private static int SignExtend4(uint value) => (value & 8u) != 0 ? (int)(value | 0xFFFFFFF0u) : (int)value;

    private static uint ReadUInt(ReadOnlySpan<byte> data, int offset) =>
        offset <= data.Length - 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..])
            : throw new EndOfStreamException("Truncated DXBC data.");
}
