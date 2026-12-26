using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Shaders.Reflection;

internal readonly record struct DxbcConstantRegisterTarget(
    uint Slot,
    uint Register,
    bool IsPerFrameBoilerplate);

/// <summary>
/// Zero-allocation DXBC SM4/5 container and instruction stream inspector shared across
/// constant-buffer activity analysis and structured-buffer stride extraction.
/// </summary>
internal static class DxbcBytecodeInspector
{
    private const uint OpcodeCustomData = 53u;
    private const uint OpcodeDclResourceStructured = 162u;

    internal static bool TryGetProgramChunk(ReadOnlySpan<byte> bytecode, out ReadOnlySpan<byte> program)
    {
        program = default;
        if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8))
        {
            return false;
        }

        uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[24..]);
        if (totalSize != (uint)bytecode.Length)
        {
            return false;
        }

        uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[28..]);
        if ((ulong)chunkCount * 4UL > (ulong)(bytecode.Length - 32))
        {
            return false;
        }

        ulong minChunkOffset = 32UL + (ulong)chunkCount * 4UL;
        for (uint i = 0; i < chunkCount; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[(int)(32 + i * 4)..]);
            if (offset < minChunkOffset || offset > (uint)(bytecode.Length - 8))
            {
                return false;
            }

            ReadOnlySpan<byte> chunk = bytecode[(int)offset..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (length > (uint)(chunk.Length - 8))
            {
                return false;
            }

            if (chunk[..4].SequenceEqual("SHEX"u8) || chunk[..4].SequenceEqual("SHDR"u8))
            {
                if (length < 8 || (length & 3) != 0)
                {
                    return false;
                }

                program = chunk.Slice(8, (int)length);
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadStructuredBufferStride(ReadOnlySpan<byte> bytecode, int targetSlot, out int stride)
    {
        stride = 0;
        if (targetSlot < 0 || !TryGetProgramChunk(bytecode, out ReadOnlySpan<byte> program))
        {
            return false;
        }

        int pos = 8;
        while (pos + 4 <= program.Length)
        {
            uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
            uint opcode = token & 0x7FFu;
            uint words = opcode == OpcodeCustomData
                ? (pos + 8 <= program.Length ? BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]) : 0u)
                : (token >> 24) & 0x7Fu;
            if (words == 0 || words > (uint)((program.Length - pos) / 4))
            {
                break;
            }

            if (opcode == OpcodeDclResourceStructured)
            {
                int instEnd = pos + (int)words * 4;
                int cursor = pos + 4;
                uint prev = token;
                while ((prev & 0x80000000u) != 0)
                {
                    if (cursor + 4 > instEnd)
                    {
                        break;
                    }
                    prev = BinaryPrimitives.ReadUInt32LittleEndian(program[cursor..]);
                    cursor += 4;
                }

                if (cursor + 4 <= instEnd)
                {
                    uint operand = BinaryPrimitives.ReadUInt32LittleEndian(program[cursor..]);
                    cursor += 4;
                    bool opExtended = (operand & 0x80000000u) != 0;
                    while (opExtended && cursor + 4 <= instEnd)
                    {
                        uint ext = BinaryPrimitives.ReadUInt32LittleEndian(program[cursor..]);
                        cursor += 4;
                        opExtended = (ext & 0x80000000u) != 0;
                    }

                    uint indexDim = (operand >> 20) & 3u;
                    bool valid = !opExtended && indexDim is 1u or 3u;
                    uint slot = 0u;
                    for (uint d = 0; valid && d < indexDim; d++)
                    {
                        uint repr = (operand >> (22 + (int)d * 3)) & 7u;
                        if (repr != 0u || cursor + 4 > instEnd)
                        {
                            valid = false;
                            break;
                        }
                        uint val = BinaryPrimitives.ReadUInt32LittleEndian(program[cursor..]);
                        cursor += 4;
                        if ((indexDim == 1u && d == 0) || (indexDim == 3u && d == 1))
                        {
                            slot = val;
                        }
                    }

                    if (valid && cursor + 4 <= instEnd)
                    {
                        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(program[cursor..]);
                        if ((int)slot == targetSlot && declared >= 4u && declared <= int.MaxValue && (declared & 3u) == 0)
                        {
                            stride = (int)declared;
                            return true;
                        }
                    }
                }
            }

            pos += (int)words * 4;
        }

        return false;
    }

    internal static bool TryCheckReadsAnyConstantRegister(
        ReadOnlySpan<byte> bytecode,
        ReadOnlySpan<DxbcConstantRegisterTarget> targets,
        out bool readsTarget)
    {
        readsTarget = false;
        if (!TryGetProgramChunk(bytecode, out ReadOnlySpan<byte> program))
        {
            return false;
        }

        return TryCheckProgramReadsAnyConstantRegister(program, targets, out readsTarget);
    }

    internal static bool TryCheckProgramReadsAnyConstantRegister(
        ReadOnlySpan<byte> program,
        ReadOnlySpan<DxbcConstantRegisterTarget> targets,
        out bool readsTarget)
    {
        readsTarget = false;
        int wordCount = program.Length / 4;
        if (wordCount < 2 || BinaryPrimitives.ReadUInt32LittleEndian(program[4..]) != (uint)wordCount)
        {
            return false;
        }

        int pos = 2;
        while (pos < wordCount)
        {
            uint token = ReadWord(program, pos);
            uint opcode = token & 0x7FFu;
            if (opcode == OpcodeCustomData)
            {
                if (pos + 1 >= wordCount)
                {
                    return false;
                }
                uint customLen = ReadWord(program, pos + 1);
                if (customLen < 2 || customLen > (uint)(wordCount - pos))
                {
                    return false;
                }
                pos += (int)customLen;
                continue;
            }

            uint instLen = (token >> 24) & 0x7Fu;
            if (instLen == 0 || instLen > (uint)(wordCount - pos))
            {
                return false;
            }

            int instEnd = pos + (int)instLen;
            bool isDeclaration = opcode is (>= 88u and <= 116u) or (>= 147u and <= 168u) or 60u or 62u;
            if (!isDeclaration)
            {
                int idx = pos + 1;
                uint prev = token;
                while ((prev & 0x80000000u) != 0)
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    prev = ReadWord(program, idx++);
                }

                while (idx < instEnd)
                {
                    if (!TryParseOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    if (readsTarget)
                    {
                        return true;
                    }
                }
            }

            pos = instEnd;
        }

        return true;
    }

    internal static bool HasAnimatedOperations(IReadOnlyList<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw)
            {
                continue;
            }
            if (draw.Billboard.HasValue)
            {
                return true;
            }
            foreach (var stage in draw.Pass.Stages)
            {
                if (HasActiveTimeUniform(stage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool HasActiveTimeUniform(ShaderPreviewStage stage)
    {
        Span<DxbcConstantRegisterTarget> inlineTargets = stackalloc DxbcConstantRegisterTarget[16];
        int count = 0;
        List<DxbcConstantRegisterTarget>? overflow = null;

        foreach (var buffer in stage.Buffers)
        {
            bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
            foreach (var parameter in buffer.Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                {
                    if (parameter.Offset < 0)
                    {
                        continue;
                    }
                    bool isBoilerplate = perFrameBoilerplate && parameter.Name is "_TimeParameters" or "unity_DeltaTime";
                    var target = new DxbcConstantRegisterTarget((uint)buffer.Slot, (uint)(parameter.Offset / 16), isBoilerplate);
                    if (overflow != null)
                    {
                        overflow.Add(target);
                    }
                    else if (count < inlineTargets.Length)
                    {
                        inlineTargets[count++] = target;
                    }
                    else
                    {
                        overflow = new List<DxbcConstantRegisterTarget>(inlineTargets.Length * 2);
                        for (int i = 0; i < count; i++)
                        {
                            overflow.Add(inlineTargets[i]);
                        }
                        overflow.Add(target);
                    }
                }
            }
        }

        if (count == 0 && overflow == null)
        {
            return false;
        }

        ReadOnlySpan<DxbcConstantRegisterTarget> targets = overflow != null
            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(overflow)
            : inlineTargets[..count];

        // Verify against the actual DXBC SM4/5 instruction stream when available:
        // Unity 6 URP declares UnityPerFrame._TimeParameters in almost every static Lit/SimpleLit CB,
        // even though FXC eliminates all unused reads. Only mark animated when an executable instruction reads it.
        if (TryCheckReadsAnyConstantRegister(stage.Bytecode, targets, out bool readsTime))
        {
            return readsTime;
        }

        // Non-DXBC / minimal stub fallback: ignore standard UnityPerFrame/UnityPerCamera boilerplate declarations.
        for (int i = 0; i < targets.Length; i++)
        {
            if (!targets[i].IsPerFrameBoilerplate)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryParseOperand(
        ReadOnlySpan<byte> program,
        ref int idx,
        int instEnd,
        ReadOnlySpan<DxbcConstantRegisterTarget> targets,
        ref bool readsTarget)
    {
        if (idx >= instEnd)
        {
            return false;
        }

        uint op = ReadWord(program, idx++);
        uint numComps = op & 3u;
        uint opType = (op >> 12) & 0xFFu;
        uint indexDim = (op >> 20) & 3u;

        bool extended = (op & 0x80000000u) != 0;
        while (extended)
        {
            if (idx >= instEnd)
            {
                return false;
            }
            uint ext = ReadWord(program, idx++);
            extended = (ext & 0x80000000u) != 0;
        }

        if (opType == 4u) // IMMEDIATE32
        {
            int immWords = numComps == 2u ? 4 : numComps == 1u ? 1 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }
        if (opType == 5u) // IMMEDIATE64
        {
            int immWords = numComps == 2u ? 8 : numComps == 1u ? 2 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }

        bool hasDim0Imm = false;
        bool hasDim1Imm = false;
        bool dim1Relative = false;
        uint dim0Val = 0;
        uint dim1Val = 0;

        for (int d = 0; d < (int)indexDim; d++)
        {
            uint repr = (op >> (22 + d * 3)) & 0x7u;
            switch (repr)
            {
                case 0u: // IMMEDIATE32
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0)
                    {
                        hasDim0Imm = true;
                        dim0Val = v;
                    }
                    else if (d == 1)
                    {
                        hasDim1Imm = true;
                        dim1Val = v;
                    }
                    break;
                }
                case 1u: // IMMEDIATE64
                {
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    break;
                }
                case 2u: // RELATIVE
                {
                    if (d == 1)
                    {
                        dim1Relative = true;
                    }
                    if (!TryParseOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 3u: // IMMEDIATE32_PLUS_RELATIVE
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0)
                    {
                        hasDim0Imm = true;
                        dim0Val = v;
                    }
                    else if (d == 1)
                    {
                        hasDim1Imm = true;
                        dim1Relative = true;
                        dim1Val = v;
                    }
                    if (!TryParseOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 4u: // IMMEDIATE64_PLUS_RELATIVE
                {
                    if (d == 1)
                    {
                        dim1Relative = true;
                    }
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    if (!TryParseOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                default:
                    return false;
            }
        }

        if (opType == 8u && indexDim == 2u && hasDim0Imm) // CONSTANT_BUFFER
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i].Slot == dim0Val && (dim1Relative || (hasDim1Imm && targets[i].Register == dim1Val)))
                {
                    readsTarget = true;
                    break;
                }
            }
        }

        return true;
    }

    private static uint ReadWord(ReadOnlySpan<byte> span, int wordIndex) =>
        BinaryPrimitives.ReadUInt32LittleEndian(span[(wordIndex * 4)..]);
}
