using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcParser
{
    private const uint CustomDataImmediateConstantBuffer = 3;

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

        uint totalSize = DxbcSignatureParser.ReadUInt(bytecode, 24);
        if (totalSize != bytecode.Length)
        {
            throw new InvalidDataException($"DXBC container size mismatch: header={totalSize}, actual={bytecode.Length}.");
        }

        uint chunkCount = DxbcSignatureParser.ReadUInt(bytecode, 28);
        if (chunkCount == 0 || chunkCount > 64 || 32 + chunkCount * 4 > bytecode.Length)
        {
            throw new InvalidDataException($"Invalid DXBC chunk count {chunkCount}.");
        }

        ReadOnlySpan<byte> shaderChunk = default;
        List<DxbcSignatureElement> inputs = [];
        List<DxbcSignatureElement> outputs = [];
        List<DxbcSignatureElement> patchConstants = [];
        DxbcRdefInfo? rdef = null;

        for (int i = 0; i < chunkCount; i++)
        {
            uint offset = DxbcSignatureParser.ReadUInt(bytecode, 32 + i * 4);
            if (offset < 32 + chunkCount * 4 || offset > bytecode.Length - 8)
            {
                throw new InvalidDataException($"Invalid DXBC chunk offset {offset}.");
            }

            uint length = DxbcSignatureParser.ReadUInt(bytecode, (int)offset + 4);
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
                inputs = DxbcSignatureParser.ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("ISG1"u8))
            {
                inputs = DxbcSignatureParser.ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSGN"u8))
            {
                outputs = DxbcSignatureParser.ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("OSG5"u8))
            {
                outputs = DxbcSignatureParser.ParseSignature(payload, entrySize: 28, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSG1"u8))
            {
                outputs = DxbcSignatureParser.ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("PCSG"u8))
            {
                patchConstants = DxbcSignatureParser.ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("PSG1"u8))
            {
                patchConstants = DxbcSignatureParser.ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("RDEF"u8))
            {
                rdef = DxbcRdefParser.TryParse(payload);
            }
        }

        if (shaderChunk.IsEmpty || shaderChunk.Length < 8 || shaderChunk.Length % 4 != 0)
        {
            throw new InvalidDataException("DXBC container does not contain a valid SHDR/SHEX chunk.");
        }

        uint versionToken = DxbcSignatureParser.ReadUInt(shaderChunk, 0);
        uint declaredWords = DxbcSignatureParser.ReadUInt(shaderChunk, 4);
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
            words[i] = DxbcSignatureParser.ReadUInt(shaderChunk, i * 4);
        }

        var declState = new DxbcDeclarationState();
        uint[] immediateCb = [];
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
                if (extType == 1)
                {
                    texOffsetU = SignExtend4((extToken >> 9) & 0xFu);
                    texOffsetV = SignExtend4((extToken >> 13) & 0xFu);
                    texOffsetW = SignExtend4((extToken >> 17) & 0xFu);
                    hasTexOffset = true;
                }
                else if (extType == 2)
                {
                    extResDim = (DxbcResourceDimension)((extToken >> 6) & 0x1Fu);
                }
                else if (extType == 3)
                {
                    extReturnTypes = (extToken >> 6) & 0xFFFFu;
                }

                extended = (extToken & 0x80000000u) != 0;
            }

            uint controls = (token >> 11) & 0x1FFFu;

            if (DxbcOpcode.IsDeclaration(opcode))
            {
                DxbcDeclarationParser.ParseDeclaration(opcode, controls, words, cursor, instEnd, declState, major, minor);
                pos = instEnd;
                continue;
            }

            if (opcode == DxbcOpcode.HsForkPhase)
            {
                declState.HsForkPhaseInstanceCounts.Add(1u);
            }
            else if (opcode == DxbcOpcode.HsJoinPhase)
            {
                declState.HsJoinPhaseInstanceCounts.Add(1u);
            }

            var operands = new List<DxbcOperand>();
            while (cursor < instEnd)
            {
                operands.Add(DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd));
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
            declState.TempCount,
            declState.IndexableTemps,
            declState.ConstantBuffers,
            declState.Resources,
            declState.Samplers,
            declState.Uavs,
            declState.Tgsms,
            declState.InputDecls,
            declState.OutputDecls,
            immediateCb,
            declState.ThreadsX,
            declState.ThreadsY,
            declState.ThreadsZ,
            declState.InputControlPoints,
            declState.OutputControlPoints,
            declState.TessDomain,
            declState.TessPartitioning,
            declState.TessOutputPrimitive,
            declState.GsInputPrimitive,
            declState.GsOutputTopology,
            declState.GsMaxOutputVertices,
            instructions)
        {
            Rdef = rdef,
            HsForkPhaseInstanceCounts = declState.HsForkPhaseInstanceCounts.Count > 0 ? declState.HsForkPhaseInstanceCounts : null,
            HsJoinPhaseInstanceCounts = declState.HsJoinPhaseInstanceCounts.Count > 0 ? declState.HsJoinPhaseInstanceCounts : null
        };
    }

    private static int SignExtend4(uint value) => (value & 8u) != 0 ? (int)(value | 0xFFFFFFF0u) : (int)value;
}
