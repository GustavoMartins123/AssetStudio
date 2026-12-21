using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcSignatureParser
{
    internal static List<DxbcSignatureElement> ParseSignature(ReadOnlySpan<byte> payload, int entrySize, bool hasStream)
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

    internal static uint ReadUInt(ReadOnlySpan<byte> data, int offset) =>
        offset <= data.Length - 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..])
            : throw new EndOfStreamException("Truncated DXBC data.");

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
}
