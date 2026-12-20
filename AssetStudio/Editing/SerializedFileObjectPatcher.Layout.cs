using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.Editing;

public static partial class SerializedFileObjectPatcher
{
    private const int ExtendedHeaderSize = 48;
    private const int FileSizeField = 24;

    private readonly record struct Splice(long Tail, long NewTail, long FileSize, int Padding)
    {
        public long Shift => NewTail - Tail;
    }

    private static void ValidateHeader(ReadOnlySpan<byte> header, long length, bool allowBigEndian)
    {
        if (header.Length < ExtendedHeaderSize || !UnityHeaderProbe.IsSerializedFileHeader(header, length))
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");

        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        if (!EditFormatCapabilities.SupportsSerializedFile(format))
            throw new NotSupportedException($"Unsupported serialized file format {(uint)format} for editing.");
        if (header[16] > 1 || (!allowBigEndian && header[16] != 0))
            throw new NotSupportedException($"Unsupported serialized file endianness {header[16]} for this editor.");
    }

    private static Splice PlanSplice(Stream original, ObjectInfo target, uint replacementLength)
    {
        long end = checked(target.byteStart + target.byteSize);
        long newEnd = checked(target.byteStart + replacementLength);
        if (end == original.Length)
            return new Splice(end, newEnd, newEnd, 0);

        long tail = Align64(end, 8);
        long newTail = Align64(newEnd, 8);
        Span<byte> gap = stackalloc byte[(int)Math.Min(tail - end, original.Length - end)];
        original.Position = end;
        original.ReadExactly(gap);
        if (tail > original.Length || gap.ContainsAnyExcept((byte)0))
        {
            // An opaque gap or trailer is not disposable zero padding. Keep it intact
            // and move it by a whole number of alignment units with the remaining data.
            tail = end;
            newTail = checked(newEnd + ((end - newEnd) & 7));
        }

        return new Splice(tail, newTail, checked(original.Length + (newTail - tail)), (int)(newTail - newEnd));
    }

    private static void PatchMetadata(
        Stream output, IReadOnlyList<ObjectInfo> objects, Dictionary<long, long> offsetFields,
        ObjectInfo target, uint replacementLength, long dataOffset, bool bigEndian, Splice splice,
        CancellationToken cancellationToken = default)
    {
        // Keep the original metadata image, including tthm blocks, shared definitions,
        // script/external references and any unrecognized metadata trailer.
        Span<byte> field = stackalloc byte[sizeof(long)];
        output.Position = FileSizeField;
        BinaryPrimitives.WriteInt64BigEndian(field, splice.FileSize);
        output.Write(field);
        output.Position = offsetFields[target.m_PathID] + sizeof(long);
        if (bigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(field, replacementLength);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(field, replacementLength);
        output.Write(field[..sizeof(uint)]);

        if (splice.Shift == 0)
            return;

        foreach (var info in objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.byteStart < splice.Tail)
                continue;
            long offset = checked(info.byteStart - dataOffset + splice.Shift);
            output.Position = offsetFields[info.m_PathID];
            if (bigEndian)
                BinaryPrimitives.WriteInt64BigEndian(field, offset);
            else
                BinaryPrimitives.WriteInt64LittleEndian(field, offset);
            output.Write(field);
        }
    }
}
