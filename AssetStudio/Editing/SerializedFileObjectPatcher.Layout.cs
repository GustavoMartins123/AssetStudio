using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.Editing;

public static partial class SerializedFileObjectPatcher
{
    private const int MinHeaderSize = 16;
    private const int MaxHeaderSize = 48;

    private readonly record struct Splice(long Tail, long NewTail, long FileSize, int Padding)
    {
        public long Shift => NewTail - Tail;
    }

    private static void ValidateHeader(ReadOnlySpan<byte> fileBytes, long length, bool allowBigEndian)
    {
        if (fileBytes.Length < MinHeaderSize || !UnityHeaderProbe.IsSerializedFileHeader(fileBytes, length))
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");

        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(fileBytes[8..]);
        if (!EditFormatCapabilities.SupportsSerializedFile(format))
            throw new NotSupportedException($"Unsupported serialized file format {(uint)format} for editing.");

        byte endianness;
        if (format >= SerializedFileFormatVersion.Unknown_9)
        {
            endianness = fileBytes[16];
        }
        else
        {
            uint metadataSize = BinaryPrimitives.ReadUInt32BigEndian(fileBytes[0..]);
            long fileSize = BinaryPrimitives.ReadUInt32BigEndian(fileBytes[4..]);
            long metadataStart = fileSize - metadataSize;
            if (metadataStart < MinHeaderSize || metadataStart >= fileBytes.Length)
                throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
            endianness = fileBytes[(int)metadataStart];
        }

        if (endianness > 1 || (!allowBigEndian && endianness != 0))
            throw new NotSupportedException($"Unsupported serialized file endianness {endianness} for this editor.");
    }

    private static void ValidateStreamHeader(Stream stream, bool allowBigEndian)
    {
        if (stream.Length < MinHeaderSize)
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");

        int probeLen = (int)Math.Min(MaxHeaderSize, stream.Length);
        Span<byte> header = stackalloc byte[probeLen];
        stream.Position = 0;
        stream.ReadExactly(header);

        if (!UnityHeaderProbe.IsSerializedFileHeader(header, stream.Length))
        {
            stream.Position = 0;
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
        }

        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        if (!EditFormatCapabilities.SupportsSerializedFile(format))
        {
            stream.Position = 0;
            throw new NotSupportedException($"Unsupported serialized file format {(uint)format} for editing.");
        }

        byte endianness;
        if (format >= SerializedFileFormatVersion.Unknown_9)
        {
            endianness = header[16];
        }
        else
        {
            uint metadataSize = BinaryPrimitives.ReadUInt32BigEndian(header[0..]);
            long fileSize = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            long metadataStart = fileSize - metadataSize;
            if (metadataStart < MinHeaderSize || metadataStart >= stream.Length)
            {
                stream.Position = 0;
                throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
            }
            stream.Position = metadataStart;
            int rawEndian = stream.ReadByte();
            if (rawEndian < 0)
            {
                stream.Position = 0;
                throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
            }
            endianness = (byte)rawEndian;
        }

        stream.Position = 0;
        if (endianness > 1 || (!allowBigEndian && endianness != 0))
            throw new NotSupportedException($"Unsupported serialized file endianness {endianness} for this editor.");
    }

    private static int ResolveObjectAlignment(UnityFormatProfile profile, long dataOffset, IReadOnlyList<ObjectInfo> objects)
    {
        if (profile.Uses64BitObjectOffsets)
            return 8;

        bool all8 = (dataOffset & 7) == 0;
        bool all4 = (dataOffset & 3) == 0;
        for (int i = 0; i < objects.Count; i++)
        {
            long start = objects[i].byteStart;
            if ((start & 7) != 0) all8 = false;
            if ((start & 3) != 0) all4 = false;
            if (!all4) break;
        }

        if (all8) return 8;
        if (all4) return 4;
        return 1;
    }

    private static Splice PlanSplice(
        Stream original,
        UnityFormatProfile profile,
        SerializedFile file,
        ObjectInfo target,
        uint replacementLength)
    {
        long dataRegionEnd = profile.MetadataAtEnd ? file.OriginalMetadataStartOffset : original.Length;
        int alignment = ResolveObjectAlignment(profile, file.header.m_DataOffset, file.m_Objects);

        long end = checked(target.byteStart + target.byteSize);
        long newEnd = checked(target.byteStart + replacementLength);
        if (end == dataRegionEnd || alignment <= 1)
        {
            long shift = checked(newEnd - end);
            return new Splice(end, newEnd, checked(original.Length + shift), 0);
        }

        long tail = Align64(end, alignment);
        long newTail = Align64(newEnd, alignment);
        int gapLen = (int)Math.Min(tail - end, dataRegionEnd - end);
        Span<byte> gap = stackalloc byte[gapLen];
        original.Position = end;
        original.ReadExactly(gap);
        if (tail > dataRegionEnd || gap.ContainsAnyExcept((byte)0))
        {
            // An opaque gap or trailer is not disposable zero padding. Keep it intact
            // and move it by a whole number of alignment units with the remaining data.
            tail = end;
            long mask = alignment - 1L;
            newTail = checked(newEnd + ((end - newEnd) & mask));
        }

        return new Splice(tail, newTail, checked(original.Length + (newTail - tail)), checked((int)(newTail - newEnd)));
    }

    private static void ValidateSpliceBounds(
        UnityFormatProfile profile,
        IReadOnlyList<ObjectInfo> objects,
        ObjectInfo target,
        long dataOffset,
        Splice splice)
    {
        if (splice.FileSize < 0 || splice.FileSize > profile.MaxRepresentableFileSize)
        {
            throw new OverflowException(
                $"Patched serialized file size ({splice.FileSize} bytes) exceeds maximum representable m_FileSize ({profile.MaxRepresentableFileSize} bytes) for format {(uint)profile.Format}.");
        }

        long targetOffset = checked(target.byteStart - dataOffset);
        if (targetOffset < 0 || targetOffset > profile.MaxRepresentableObjectOffset)
        {
            throw new OverflowException(
                $"Target object offset ({targetOffset}) for PathID {target.m_PathID} exceeds maximum representable byteStart ({profile.MaxRepresentableObjectOffset}) for format {(uint)profile.Format}.");
        }

        if (splice.Shift == 0)
            return;

        for (int i = 0; i < objects.Count; i++)
        {
            var info = objects[i];
            if (info.byteStart < splice.Tail)
                continue;

            long offset = checked(info.byteStart - dataOffset + splice.Shift);
            if (offset < 0 || offset > profile.MaxRepresentableObjectOffset)
            {
                throw new OverflowException(
                    $"Shifted object offset ({offset}) for PathID {info.m_PathID} exceeds maximum representable byteStart ({profile.MaxRepresentableObjectOffset}) for format {(uint)profile.Format}.");
            }
        }
    }

    private static void PatchMetadata(
        Stream output,
        UnityFormatProfile profile,
        IReadOnlyList<ObjectInfo> objects,
        Dictionary<long, long> offsetFields,
        ObjectInfo target,
        uint replacementLength,
        long dataOffset,
        Splice splice,
        CancellationToken cancellationToken = default)
    {
        // Keep the original metadata image, including legacy recursive/blob TypeTrees, tthm blocks,
        // shared definitions, script/external/ref tables, and any unrecognized metadata trailer.
        Span<byte> field = stackalloc byte[sizeof(long)];
        output.Position = profile.FileSizeHeaderOffset;
        if (profile.Uses64BitHeaderSizes)
        {
            BinaryPrimitives.WriteInt64BigEndian(field, splice.FileSize);
            output.Write(field);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(field, checked((uint)splice.FileSize));
            output.Write(field[..sizeof(uint)]);
        }

        long metadataFieldShift = profile.MetadataAtEnd ? splice.Shift : 0L;
        bool bigEndian = profile.IsBigEndian;

        output.Position = checked(offsetFields[target.m_PathID] + metadataFieldShift + profile.ObjectOffsetFieldSize);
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
            output.Position = checked(offsetFields[info.m_PathID] + metadataFieldShift);
            if (profile.Uses64BitObjectOffsets)
            {
                if (bigEndian)
                    BinaryPrimitives.WriteInt64BigEndian(field, offset);
                else
                    BinaryPrimitives.WriteInt64LittleEndian(field, offset);
                output.Write(field);
            }
            else
            {
                uint offset32 = checked((uint)offset);
                if (bigEndian)
                    BinaryPrimitives.WriteUInt32BigEndian(field, offset32);
                else
                    BinaryPrimitives.WriteUInt32LittleEndian(field, offset32);
                output.Write(field[..sizeof(uint)]);
            }
        }
    }
}
