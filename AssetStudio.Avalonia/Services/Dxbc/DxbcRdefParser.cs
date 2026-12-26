using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal sealed record DxbcRdefConstantBufferField(
    string Name,
    int ByteOffset,
    int ByteSize,
    int Rows,
    int Columns,
    bool IsMatrix,
    bool IsRowMajor,
    int ElementCount,
    int ParameterType,
    uint VariableType);

internal sealed record DxbcRdefConstantBuffer(
    string Name,
    int ByteSize,
    IReadOnlyList<DxbcRdefConstantBufferField> Fields);

internal sealed record DxbcRdefResourceBinding(
    string Name,
    uint ShaderInputType,
    uint ReturnType,
    uint Dimension,
    uint NumSamples,
    uint BindPoint,
    uint BindCount,
    uint Flags,
    uint Space,
    uint RangeId,
    uint StructuredStride);

internal sealed record DxbcRdefInfo(
    int MajorVersion,
    int MinorVersion,
    string Creator,
    IReadOnlyList<DxbcRdefConstantBuffer> ConstantBuffers,
    IReadOnlyList<DxbcRdefResourceBinding> ResourceBindings);

/// <summary>
/// Bounds-checked parser for DXBC <c>RDEF</c> and SM 5.1 <c>RD11</c> resource definition chunks.
/// </summary>
internal static class DxbcRdefParser
{
    private const uint SitStructured = 5u;
    private const uint SitUavRwStructured = 6u;
    private const uint SitUavAppendStructured = 9u;
    private const uint SitUavConsumeStructured = 10u;
    private const uint SitUavRwStructuredWithCounter = 11u;

    internal static DxbcRdefInfo? TryParse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 28)
        {
            return null;
        }

        uint cbCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..]);
        uint cbOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
        uint rbCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]);
        uint rbOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]);
        uint targetVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload[16..]);
        int major = (int)((targetVersion >> 8) & 0xFFu);
        int minor = (int)(targetVersion & 0xFFu);
        uint creatorOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[24..]);
        string creator = TryReadNullTerminatedAscii(payload, creatorOffset) ?? string.Empty;

        bool isRd11 = payload.Length >= 60 && payload.Slice(28, 4).SequenceEqual("RD11"u8);
        int varEntrySize = isRd11 ? 40 : 24;
        int rbEntrySize = isRd11 ? 40 : 32;

        var cbs = new List<DxbcRdefConstantBuffer>();
        if ((ulong)cbOffset + (ulong)cbCount * 24UL <= (ulong)payload.Length)
        {
            for (uint i = 0; i < cbCount; i++)
            {
                int entry = (int)(cbOffset + i * 24u);
                string name = TryReadNullTerminatedAscii(payload, BinaryPrimitives.ReadUInt32LittleEndian(payload[entry..])) ?? $"cb{i}";
                uint varCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(entry + 4)..]);
                uint varOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[(entry + 8)..]);
                uint rawCbSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[(entry + 12)..]);
                if (rawCbSize > int.MaxValue)
                {
                    throw new InvalidDataException($"Invalid DXBC RDEF constant buffer size {rawCbSize}.");
                }
                int cbSize = (int)rawCbSize;
                var fields = new List<DxbcRdefConstantBufferField>();
                if ((ulong)varOffset + (ulong)varCount * (uint)varEntrySize <= (ulong)payload.Length)
                {
                    for (uint v = 0; v < varCount; v++)
                    {
                        int vPos = (int)(varOffset + v * (uint)varEntrySize);
                        string varName = TryReadNullTerminatedAscii(payload, BinaryPrimitives.ReadUInt32LittleEndian(payload[vPos..])) ?? $"var_{v}";
                        uint rawStartOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[(vPos + 4)..]);
                        uint rawVarSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[(vPos + 8)..]);
                        if (rawStartOffset > int.MaxValue || rawVarSize > int.MaxValue)
                        {
                            throw new InvalidDataException($"Invalid DXBC RDEF variable range (offset={rawStartOffset}, size={rawVarSize}).");
                        }
                        uint typeOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[(vPos + 16)..]);
                        int rows = 1, cols = 4, elementCount = 1, paramType = 0;
                        uint varType = 0;
                        bool isMatrix = false;
                        bool isRowMajor = false;
                        if ((ulong)typeOffset + 16UL <= (ulong)payload.Length)
                        {
                            int tPos = (int)typeOffset;
                            ushort varClass = BinaryPrimitives.ReadUInt16LittleEndian(payload[tPos..]);
                            varType = BinaryPrimitives.ReadUInt16LittleEndian(payload[(tPos + 2)..]);
                            rows = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(payload[(tPos + 4)..]));
                            cols = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(payload[(tPos + 6)..]));
                            int elements = BinaryPrimitives.ReadUInt16LittleEndian(payload[(tPos + 8)..]);
                            elementCount = elements > 0 ? elements : 1;
                            isMatrix = varClass is 2 or 3;
                            isRowMajor = varClass == 2;
                            paramType = varType switch
                            {
                                1 => 2,
                                2 => 2,
                                19 => 2,
                                _ => 0
                            };
                        }
                        fields.Add(new DxbcRdefConstantBufferField(
                            varName,
                            (int)rawStartOffset,
                            (int)rawVarSize,
                            rows,
                            cols,
                            isMatrix,
                            isRowMajor,
                            elementCount,
                            paramType,
                            varType));
                    }
                }
                cbs.Add(new DxbcRdefConstantBuffer(name, cbSize, fields));
            }
        }

        var bindings = new List<DxbcRdefResourceBinding>();
        if ((ulong)rbOffset + (ulong)rbCount * (uint)rbEntrySize <= (ulong)payload.Length)
        {
            for (uint i = 0; i < rbCount; i++)
            {
                int pos = (int)(rbOffset + i * (uint)rbEntrySize);
                string name = TryReadNullTerminatedAscii(payload, BinaryPrimitives.ReadUInt32LittleEndian(payload[pos..])) ?? string.Empty;
                uint inputType = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 4)..]);
                uint retType = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 8)..]);
                uint dim = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 12)..]);
                uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 16)..]);
                uint bindPoint = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 20)..]);
                uint bindCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 24)..]);
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 28)..]);
                uint space = isRd11 ? BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 32)..]) : 0u;
                uint rangeId = isRd11 ? BinaryPrimitives.ReadUInt32LittleEndian(payload[(pos + 36)..]) : i;
                bool isStructured = inputType is SitStructured
                    or SitUavRwStructured
                    or SitUavAppendStructured
                    or SitUavConsumeStructured
                    or SitUavRwStructuredWithCounter;
                uint structuredStride = isStructured ? numSamples : 0u;
                bindings.Add(new DxbcRdefResourceBinding(
                    name,
                    inputType,
                    retType,
                    dim,
                    isStructured ? 0u : numSamples,
                    bindPoint,
                    bindCount,
                    flags,
                    space,
                    rangeId,
                    structuredStride));
            }
        }

        return new DxbcRdefInfo(major, minor, creator, cbs, bindings);
    }

    private static string? TryReadNullTerminatedAscii(ReadOnlySpan<byte> data, uint offset)
    {
        if (offset >= (uint)data.Length)
        {
            return null;
        }
        ReadOnlySpan<byte> slice = data[(int)offset..];
        int end = slice.IndexOf((byte)0);
        if (end < 0)
        {
            return null;
        }
        return Encoding.ASCII.GetString(slice[..end]);
    }
}
