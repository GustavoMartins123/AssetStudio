#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services;

/// <summary>Resolves structured input slots and element strides for the selected stage.</summary>
internal static class SceneStructuredBufferReflection
{
    internal static (int Slot, int Stride)[] ExtractStructuredBufferStrides(ShaderPreviewStage stage, ShaderPreviewProgramKind kind)
    {
        if (!PreviewSpirv.IsModule(stage.Bytecode))
            return ExtractStructuredBufferStrides(stage.Bytecode);
        if (stage.StructuredBuffers.Length == 0)
            return [];
        return ExtractStructuredBufferStrides(PreviewSpirv.Resolve(stage, kind).Interface);
    }

    internal static (int Slot, int Stride)[] ExtractStructuredBufferStrides(ShaderInterface shader)
    {
        List<(int, int)>? strides = null;
        foreach (var resource in shader.Resources)
        {
            if (resource.Usage == ShaderUsage.Declared || resource.Kind != ResourceKind.StorageBuffer ||
                resource.Access != ShaderAccess.Read)
                continue;
            if (resource.Layout is not { Fields: [{ Offset: 0, ArrayStride: ulong stride }] } || stride is 0 or > int.MaxValue ||
                resource.Count != 1 || resource.Set is not uint set || set > short.MaxValue ||
                resource.Binding is not uint binding || binding > ushort.MaxValue)
                throw new NotSupportedException($"Storage buffer %{resource.Id} has no single structured input layout.");
            (strides ??= []).Add(((int)((set << 16) | binding), (int)stride));
        }
        return strides?.ToArray() ?? [];
    }

    internal static void ValidateUpload(ShaderPreviewStage stage, int stride, ShaderPreviewStructuredBufferData data)
    {
        if (stride > 0 && PreviewSpirv.IsModule(stage.Bytecode) &&
            (data.Stride != stride || data.Data.Length == 0 || data.Data.Length % stride != 0))
            throw new InvalidDataException($"SPIR-V requires complete structured elements with stride {stride}, received {data.Data.Length} bytes with stride {data.Stride}.");
    }

    internal static (int Slot, int Stride)[] ExtractStructuredBufferStrides(byte[] bytecode)
    {
        ReadOnlySpan<byte> span = bytecode;
        if (span.Length < 32 || !span[..4].SequenceEqual("DXBC"u8))
        {
            return [];
        }

        uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
        if (totalSize != (uint)span.Length)
        {
            return [];
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(span[28..]);
        if (count > 64 || count * 4 > (uint)(span.Length - 32))
        {
            return [];
        }

        ReadOnlySpan<byte> program = default;
        for (uint i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(int)(32 + i * 4)..]);
            if (offset < 32 + count * 4 || offset > (uint)(span.Length - 8))
            {
                return [];
            }
            var chunk = span[(int)offset..];
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (len > (uint)(chunk.Length - 8))
            {
                return [];
            }
            if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
            {
                program = chunk.Slice(8, (int)len);
                break;
            }
        }

        if (program.Length < 8 || (program.Length & 3) != 0)
        {
            return [];
        }

        List<(int Slot, int Stride)>? decls = null;
        int pos = 8;
        while (pos + 4 <= program.Length)
        {
            uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
            uint opcode = token & 0x7FFu;
            uint words = opcode == 53u
                ? (pos + 8 <= program.Length ? BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]) : 0u)
                : (token >> 24) & 0x7Fu;
            if (words == 0 || words > (uint)((program.Length - pos) / 4))
            {
                break;
            }

            if (opcode == 162u && words == 4u && (token & 0x80000000u) == 0)
            {
                uint operand = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]);
                if (((operand >> 20) & 3u) == 1u && (operand & 0x9FC00000u) == 0)
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 12)..]);
                    if (slot < 128u && stride is >= 4u and <= 4096u && (stride & 3u) == 0)
                    {
                        decls ??= [];
                        decls.Add(((int)slot, (int)stride));
                    }
                }
            }

            pos += (int)words * 4;
        }

        return decls is { Count: > 0 } ? decls.ToArray() : [];
    }

    internal static int FindStructuredStride((int Slot, int Stride)[] decls, int slot)
    {
        for (int i = 0; i < decls.Length; i++)
        {
            if (decls[i].Slot == slot)
            {
                return decls[i].Stride;
            }
        }
        return 0;
    }
}
