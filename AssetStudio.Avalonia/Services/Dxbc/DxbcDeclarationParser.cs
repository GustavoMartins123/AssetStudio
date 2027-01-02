using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal sealed class DxbcDeclarationState
{
    internal int TempCount;
    internal List<DxbcIndexableTempDecl> IndexableTemps { get; } = [];
    internal List<DxbcConstantBufferDecl> ConstantBuffers { get; } = [];
    internal List<DxbcResourceDecl> Resources { get; } = [];
    internal List<DxbcSamplerDecl> Samplers { get; } = [];
    internal List<DxbcUavDecl> Uavs { get; } = [];
    internal List<DxbcTgsmDecl> Tgsms { get; } = [];
    internal List<DxbcInputDecl> InputDecls { get; } = [];
    internal List<DxbcOutputDecl> OutputDecls { get; } = [];
    internal uint ThreadsX = 1;
    internal uint ThreadsY = 1;
    internal uint ThreadsZ = 1;
    internal uint InputControlPoints;
    internal uint OutputControlPoints;
    internal DxbcTessellatorDomain TessDomain = DxbcTessellatorDomain.Undefined;
    internal DxbcTessellatorPartitioning TessPartitioning = DxbcTessellatorPartitioning.Undefined;
    internal DxbcTessellatorOutputPrimitive TessOutputPrimitive = DxbcTessellatorOutputPrimitive.Undefined;
    internal DxbcPrimitiveTopologyType GsInputPrimitive = DxbcPrimitiveTopologyType.Undefined;
    internal DxbcOutputTopology GsOutputTopology = DxbcOutputTopology.Undefined;
    internal uint GsMaxOutputVertices;
    internal List<uint> HsForkPhaseInstanceCounts { get; } = [];
    internal List<uint> HsJoinPhaseInstanceCounts { get; } = [];
}

internal static class DxbcDeclarationParser
{
    private const uint MaxTempRegisters = 4096;
    private const uint MaxIndexableTempRegisters = 4096;
    private const uint MaxConstantBufferVec4s = 4096;
    private const uint MaxTgsmBytes = 32768;
    private const uint MaxThreadGroupThreads = 1024;
    private const uint MaxThreadGroupZ = 64;

    internal static void ParseDeclaration(
        uint opcode,
        uint controls,
        uint[] words,
        int cursor,
        int instEnd,
        DxbcDeclarationState state,
        int majorVersion = 5,
        int minorVersion = 0)
    {
        bool isSm51 = majorVersion > 5 || (majorVersion == 5 && minorVersion >= 1);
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
                    state.TempCount = Math.Max(state.TempCount, (int)declared);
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
                    state.IndexableTemps.Add(new DxbcIndexableTempDecl((int)index, regCount, compCount));
                }
                break;

            case DxbcOpcode.DclGlobalFlags:
                break;

            case DxbcOpcode.DclConstantBuffer:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint rawVec4Count = hasRange
                    ? (cursor < instEnd ? words[cursor++] : 1u)
                    : (op.Indices.Length > 1 ? op.Indices[1].Immediate : 1u);
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                if (rawVec4Count > MaxConstantBufferVec4s)
                {
                    throw new InvalidDataException($"DXBC constant buffer size {rawVec4Count} exceeds D3D11 limit ({MaxConstantBufferVec4s}).");
                }
                int vec4Count = (int)rawVec4Count;
                bool dynamicIndexed = (controls & 1u) != 0;
                state.ConstantBuffers.Add(new DxbcConstantBufferDecl(slot, vec4Count, dynamicIndexed)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclResource:
            {
                var dim = (DxbcResourceDimension)(controls & 0x1Fu);
                uint sampleCount = (controls >> 5) & 0x7Fu;
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint retToken = cursor < instEnd ? words[cursor++] : 0x5555u;
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                var retType = (DxbcReturnType)(retToken & 0xFu);
                state.Resources.Add(new DxbcResourceDecl(slot, dim, retType, sampleCount, Stride: 0)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclResourceRaw:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                state.Resources.Add(new DxbcResourceDecl(slot, DxbcResourceDimension.RawBuffer, DxbcReturnType.UInt, 0, Stride: 4)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclResourceStructured:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint stride = cursor < instEnd ? words[cursor++] : 4;
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                state.Resources.Add(new DxbcResourceDecl(slot, DxbcResourceDimension.StructuredBuffer, DxbcReturnType.Mixed, 0, stride)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclSampler:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                uint mode = controls & 0xFu;
                state.Samplers.Add(new DxbcSamplerDecl(slot, IsComparison: mode == 1)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclUavTyped:
            {
                var dim = (DxbcResourceDimension)(controls & 0x1Fu);
                bool coherent = ((controls >> 5) & 1u) != 0;
                bool hasCounter = ((controls >> 12) & 1u) != 0;
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint retToken = cursor < instEnd ? words[cursor++] : 0x5555u;
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                var retType = (DxbcReturnType)(retToken & 0xFu);
                state.Uavs.Add(new DxbcUavDecl(slot, dim, retType, Stride: 0, coherent, hasCounter)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclUavRaw:
            {
                bool coherent = ((controls >> 5) & 1u) != 0;
                bool hasCounter = ((controls >> 12) & 1u) != 0;
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                state.Uavs.Add(new DxbcUavDecl(slot, DxbcResourceDimension.RawBuffer, DxbcReturnType.UInt, Stride: 4, coherent, hasCounter)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclUavStructured:
            {
                bool coherent = ((controls >> 5) & 1u) != 0;
                bool hasCounter = ((controls >> 12) & 1u) != 0;
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                bool hasRange = isSm51 && op.Indices.Length >= 3;
                uint rangeId = hasRange ? op.Indices[0].Immediate : 0u;
                int slot = hasRange
                    ? unchecked((int)op.Indices[1].Immediate)
                    : (op.Indices.Length > 0 ? unchecked((int)op.Indices[0].Immediate) : 0);
                uint upperBound = hasRange ? op.Indices[2].Immediate : unchecked((uint)slot);
                uint stride = cursor < instEnd ? words[cursor++] : 4;
                uint space = isSm51 && cursor < instEnd ? words[cursor] : 0u;
                state.Uavs.Add(new DxbcUavDecl(slot, DxbcResourceDimension.StructuredBuffer, DxbcReturnType.Mixed, stride, coherent, hasCounter)
                {
                    Space = space,
                    UpperBound = upperBound,
                    RangeId = rangeId
                });
                break;
            }

            case DxbcOpcode.DclTgsmRaw:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint byteCount = cursor < instEnd ? words[cursor] : 0;
                if (byteCount == 0 || byteCount > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"DXBC raw TGSM size {byteCount} bytes exceeds D3D11 limit ({MaxTgsmBytes}).");
                }
                ulong existingBytes = SumTgsmBytes(state.Tgsms);
                if (existingBytes + byteCount > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"Cumulative DXBC TGSM size exceeds D3D11 limit ({MaxTgsmBytes} bytes).");
                }
                state.Tgsms.Add(new DxbcTgsmDecl(slot, Stride: 4, Count: (byteCount + 3) / 4, IsStructured: false));
                break;
            }

            case DxbcOpcode.DclTgsmStructured:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
                int slot = op.Indices.Length > 0 ? (int)op.Indices[0].Immediate : 0;
                uint stride = cursor < instEnd ? words[cursor++] : 4;
                uint count = cursor < instEnd ? words[cursor] : 0;
                if (stride == 0 || (stride & 3u) != 0 || count == 0 || (ulong)stride * count > MaxTgsmBytes)
                {
                    throw new InvalidDataException(
                        $"Invalid DXBC structured TGSM declaration (stride={stride}, count={count}, max={MaxTgsmBytes} bytes).");
                }
                ulong existingBytes = SumTgsmBytes(state.Tgsms);
                if (existingBytes + (ulong)stride * count > MaxTgsmBytes)
                {
                    throw new InvalidDataException($"Cumulative DXBC TGSM size exceeds D3D11 limit ({MaxTgsmBytes} bytes).");
                }
                state.Tgsms.Add(new DxbcTgsmDecl(slot, stride, count, IsStructured: true));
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
                    state.ThreadsX = tx;
                    state.ThreadsY = ty;
                    state.ThreadsZ = tz;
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
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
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
                    state.InputDecls.Add(new DxbcInputDecl(reg, op.WriteMask, interp, sv, op.Indices.Length >= 2, arrayLen));
                }
                break;
            }

            case DxbcOpcode.DclOutput:
            case DxbcOpcode.DclOutputSgv:
            case DxbcOpcode.DclOutputSiv:
            {
                var op = DxbcOperandDecoder.ReadOperand(words, ref cursor, instEnd);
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
                    state.OutputDecls.Add(new DxbcOutputDecl(reg, op.WriteMask, sv));
                }
                break;
            }

            case DxbcOpcode.DclGsInputPrimitive:
                state.GsInputPrimitive = (DxbcPrimitiveTopologyType)(controls & 0x3Fu);
                break;

            case DxbcOpcode.DclGsOutputPrimitiveTopology:
                state.GsOutputTopology = (DxbcOutputTopology)(controls & 0x3Fu);
                break;

            case DxbcOpcode.DclMaxOutputVertexCount:
                if (cursor < instEnd)
                {
                    state.GsMaxOutputVertices = words[cursor];
                }
                break;

            case DxbcOpcode.DclInputControlPointCount:
                state.InputControlPoints = controls & 0x3Fu;
                break;

            case DxbcOpcode.DclOutputControlPointCount:
                state.OutputControlPoints = controls & 0x3Fu;
                break;

            case DxbcOpcode.DclTessDomain:
                state.TessDomain = (DxbcTessellatorDomain)(controls & 0x3u);
                break;

            case DxbcOpcode.DclTessPartitioning:
                state.TessPartitioning = (DxbcTessellatorPartitioning)(controls & 0x7u);
                break;

            case DxbcOpcode.DclTessOutputPrimitive:
                state.TessOutputPrimitive = (DxbcTessellatorOutputPrimitive)(controls & 0x7u);
                break;

            case DxbcOpcode.DclHsForkPhaseInstanceCount:
                if (cursor < instEnd && state.HsForkPhaseInstanceCounts.Count > 0)
                {
                    state.HsForkPhaseInstanceCounts[^1] = Math.Max(1u, words[cursor]);
                }
                break;

            case DxbcOpcode.DclHsJoinPhaseInstanceCount:
                if (cursor < instEnd && state.HsJoinPhaseInstanceCounts.Count > 0)
                {
                    state.HsJoinPhaseInstanceCounts[^1] = Math.Max(1u, words[cursor]);
                }
                break;

            case DxbcOpcode.DclIndexRange:
            case DxbcOpcode.DclStream:
            case DxbcOpcode.DclFunctionBody:
            case DxbcOpcode.DclFunctionTable:
            case DxbcOpcode.DclInterface:
            case DxbcOpcode.DclHsMaxTessFactor:
            case DxbcOpcode.DclGsInstanceCount:
                break;
        }
    }

    private static ulong SumTgsmBytes(List<DxbcTgsmDecl> tgsms)
    {
        ulong existingBytes = 0;
        for (int i = 0; i < tgsms.Count; i++)
        {
            existingBytes += (ulong)tgsms[i].Stride * tgsms[i].Count;
        }
        return existingBytes;
    }
}
