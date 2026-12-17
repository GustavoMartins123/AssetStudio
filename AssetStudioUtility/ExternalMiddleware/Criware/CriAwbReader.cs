#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public enum CriInnerCodec
    {
        Unknown = 0,
        Adx = 1,
        Hca = 2,
        Wav = 3,
        OggVorbis = 4,
        Bcwav = 5,
        Atrac9 = 6
    }

    public sealed class CriAwbEntry
    {
        public uint Id { get; init; }
        public int Index { get; init; }
        public long Offset { get; init; }
        public long Size { get; init; }
        public CriInnerCodec DetectedCodec { get; init; }
        public bool HasEncryptedHeaderSignature { get; init; }
    }

    public sealed class CriAwbArchive
    {
        public byte Version { get; init; }
        public byte OffsetFieldSize { get; init; }
        public byte IdFieldSize { get; init; }
        public ushort Alignment { get; init; }
        public ushort Subkey { get; init; }
        public bool HasSubkey => Subkey != 0;
        public IReadOnlyList<CriAwbEntry> Entries { get; init; } = Array.Empty<CriAwbEntry>();
    }

    public static class CriAwbReader
    {
        public const int MinimumHeaderSize = 16;

        public static bool IsAfs2Archive(ReadOnlySpan<byte> data)
        {
            return data.Length >= 4
                && data[0] == (byte)'A'
                && data[1] == (byte)'F'
                && data[2] == (byte)'S'
                && data[3] == (byte)'2';
        }

        /// <summary>
        /// Reads an AFS2 (.awb) archive table directly from a seekable <see cref="Stream"/> without
        /// buffering audio payloads into memory. Only the header, ID/offset tables, and up to 64 header
        /// probe bytes per entry are read.
        /// </summary>
        public static CriAwbArchive Read(
            Stream stream,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("CRIWARE AFS2 streaming reader requires a readable and seekable stream.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            long archiveLength = stream.Length;
            effectiveLimits.EnsureWithinSizeLimit(archiveLength, "CRIWARE AFS2 archive");

            stream.Position = 0;
            Span<byte> header = stackalloc byte[MinimumHeaderSize];
            int headerRead = ReadExactOrEof(stream, header);
            if (headerRead < 4 || !IsAfs2Archive(header.Slice(0, headerRead)))
            {
                throw new InvalidDataException("Input data does not start with a valid CRIWARE 'AFS2' signature.");
            }

            if (headerRead < MinimumHeaderSize)
            {
                throw new InvalidDataException("CRIWARE 'AFS2' header is truncated.");
            }

            byte version = header[4];
            byte offsetFieldSize = header[5];
            byte idFieldSize = header[6];

            ValidateHeaderFields(version, offsetFieldSize, idFieldSize);

            uint fileCount = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
            effectiveLimits.EnsureWithinEntryLimit(fileCount, "CRIWARE AFS2 entries");

            ushort alignment = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(12, 2));
            if (alignment == 0)
            {
                alignment = 1;
            }

            ushort subkey = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(14, 2));

            long idsBytes = (long)fileCount * idFieldSize;
            long offsetsBytes = (long)(fileCount + 1) * offsetFieldSize;
            long tableEnd = MinimumHeaderSize + idsBytes + offsetsBytes;
            if (tableEnd > archiveLength || idsBytes + offsetsBytes > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"CRIWARE 'AFS2' entry table ({tableEnd} bytes) exceeds archive length ({archiveLength}).");
            }

            int totalTableBytes = (int)(idsBytes + offsetsBytes);
            byte[] tableBuf = ArrayPool<byte>.Shared.Rent(Math.Max(1, totalTableBytes));
            try
            {
                if (ReadExactOrEof(stream, tableBuf.AsSpan(0, totalTableBytes)) < totalTableBytes)
                {
                    throw new InvalidDataException("CRIWARE 'AFS2' entry table is truncated.");
                }

                ReadOnlySpan<byte> idsSpan = tableBuf.AsSpan(0, (int)idsBytes);
                ReadOnlySpan<byte> offsetsSpan = tableBuf.AsSpan((int)idsBytes, (int)offsetsBytes);

                var ids = new uint[fileCount];
                for (int i = 0; i < fileCount; i++)
                {
                    int pos = i * idFieldSize;
                    ids[i] = idFieldSize == 2
                        ? BinaryPrimitives.ReadUInt16LittleEndian(idsSpan.Slice(pos, 2))
                        : BinaryPrimitives.ReadUInt32LittleEndian(idsSpan.Slice(pos, 4));
                }

                var offsets = new long[fileCount + 1];
                for (int i = 0; i <= fileCount; i++)
                {
                    int pos = i * offsetFieldSize;
                    offsets[i] = offsetFieldSize == 2
                        ? BinaryPrimitives.ReadUInt16LittleEndian(offsetsSpan.Slice(pos, 2))
                        : BinaryPrimitives.ReadUInt32LittleEndian(offsetsSpan.Slice(pos, 4));
                }

                Span<byte> entryProbe = stackalloc byte[64];
                var entries = new List<CriAwbEntry>((int)fileCount);
                for (int i = 0; i < fileCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long start = AlignUp(offsets[i], alignment);
                    long end = offsets[i + 1];
                    if (end >= offsets[i] && end < start && end <= archiveLength)
                    {
                        start = end;
                    }

                    if (end < start || end > archiveLength)
                    {
                        throw new InvalidDataException(
                            $"CRIWARE 'AFS2' entry {i} range ({start}..{end}) is invalid for archive length ({archiveLength}).");
                    }

                    long size = end - start;
                    CriInnerCodec codec = CriInnerCodec.Unknown;
                    bool encryptedSig = false;
                    if (size > 0)
                    {
                        int probeLen = (int)Math.Min(size, 64L);
                        stream.Position = start;
                        int got = ReadExactOrEof(stream, entryProbe.Slice(0, probeLen));
                        (codec, encryptedSig) = DetectInnerCodec(entryProbe.Slice(0, got));
                    }

                    entries.Add(new CriAwbEntry
                    {
                        Id = ids[i],
                        Index = i,
                        Offset = start,
                        Size = size,
                        DetectedCodec = codec,
                        HasEncryptedHeaderSignature = encryptedSig
                    });
                }

                return new CriAwbArchive
                {
                    Version = version,
                    OffsetFieldSize = offsetFieldSize,
                    IdFieldSize = idFieldSize,
                    Alignment = alignment,
                    Subkey = subkey,
                    Entries = entries
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tableBuf);
            }
        }

        public static CriAwbArchive Read(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits = null)
        {
            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            effectiveLimits.EnsureWithinSizeLimit(data.Length, "CRIWARE AFS2 archive");

            if (!IsAfs2Archive(data))
            {
                throw new InvalidDataException("Input data does not start with a valid CRIWARE 'AFS2' signature.");
            }

            if (data.Length < MinimumHeaderSize)
            {
                throw new InvalidDataException("CRIWARE 'AFS2' header is truncated.");
            }

            byte version = data[4];
            byte offsetFieldSize = data[5];
            byte idFieldSize = data[6];

            ValidateHeaderFields(version, offsetFieldSize, idFieldSize);

            uint fileCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            effectiveLimits.EnsureWithinEntryLimit(fileCount, "CRIWARE AFS2 entries");

            ushort alignment = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12, 2));
            if (alignment == 0)
            {
                alignment = 1;
            }

            ushort subkey = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2));

            long idsOffset = MinimumHeaderSize;
            long offsetsOffset = idsOffset + (long)fileCount * idFieldSize;
            long tableEnd = offsetsOffset + (long)(fileCount + 1) * offsetFieldSize;
            if (tableEnd > data.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE 'AFS2' entry table ({tableEnd} bytes) exceeds archive length ({data.Length}).");
            }

            var ids = new uint[fileCount];
            for (int i = 0; i < fileCount; i++)
            {
                int pos = (int)(idsOffset + (long)i * idFieldSize);
                ids[i] = idFieldSize == 2
                    ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            }

            var offsets = new long[fileCount + 1];
            for (int i = 0; i <= fileCount; i++)
            {
                int pos = (int)(offsetsOffset + (long)i * offsetFieldSize);
                offsets[i] = offsetFieldSize == 2
                    ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            }

            var entries = new List<CriAwbEntry>((int)fileCount);
            for (int i = 0; i < fileCount; i++)
            {
                long start = AlignUp(offsets[i], alignment);
                long end = offsets[i + 1];
                if (end >= offsets[i] && end < start && end <= data.Length)
                {
                    start = end;
                }

                if (end < start || end > data.Length)
                {
                    throw new InvalidDataException(
                        $"CRIWARE 'AFS2' entry {i} range ({start}..{end}) is invalid for archive length ({data.Length}).");
                }

                long size = end - start;
                ReadOnlySpan<byte> entrySlice = size > 0 && start <= int.MaxValue && size <= int.MaxValue
                    ? data.Slice((int)start, (int)Math.Min(size, 64))
                    : ReadOnlySpan<byte>.Empty;

                var (codec, encryptedSig) = DetectInnerCodec(entrySlice);
                entries.Add(new CriAwbEntry
                {
                    Id = ids[i],
                    Index = i,
                    Offset = start,
                    Size = size,
                    DetectedCodec = codec,
                    HasEncryptedHeaderSignature = encryptedSig
                });
            }

            return new CriAwbArchive
            {
                Version = version,
                OffsetFieldSize = offsetFieldSize,
                IdFieldSize = idFieldSize,
                Alignment = alignment,
                Subkey = subkey,
                Entries = entries
            };
        }

        public static ReadOnlySpan<byte> SliceEntry(ReadOnlySpan<byte> archiveData, CriAwbEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.Offset < 0 || entry.Size < 0 || entry.Offset + entry.Size > archiveData.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE 'AFS2' entry {entry.Index} ({entry.Offset}..{entry.Offset + entry.Size}) is out of range.");
            }

            return archiveData.Slice((int)entry.Offset, (int)entry.Size);
        }

        public static (CriInnerCodec Codec, bool HasEncryptedHeaderSignature) DetectInnerCodec(ReadOnlySpan<byte> header)
        {
            if (header.Length >= 2 && header[0] == 0x80 && header[1] == 0x00)
            {
                bool encryptedAdx = header.Length >= 20 && (header[19] == 0x08 || header[19] == 0x09);
                return (CriInnerCodec.Adx, encryptedAdx);
            }

            if (header.Length >= 4
                && (header[0] & 0x7F) == (byte)'H'
                && (header[1] & 0x7F) == (byte)'C'
                && (header[2] & 0x7F) == (byte)'A'
                && (header[3] & 0x7F) == 0)
            {
                bool maskedHeader = ((header[0] | header[1] | header[2] | header[3]) & 0x80) != 0;
                return (CriInnerCodec.Hca, maskedHeader);
            }

            if (header.Length >= 12
                && header[0] == (byte)'R'
                && header[1] == (byte)'I'
                && header[2] == (byte)'F'
                && header[3] == (byte)'F'
                && header[8] == (byte)'W'
                && header[9] == (byte)'A'
                && header[10] == (byte)'V'
                && header[11] == (byte)'E')
            {
                return (CriInnerCodec.Wav, false);
            }

            if (header.Length >= 4
                && header[0] == (byte)'O'
                && header[1] == (byte)'g'
                && header[2] == (byte)'g'
                && header[3] == (byte)'S')
            {
                return (CriInnerCodec.OggVorbis, false);
            }

            if (header.Length >= 4
                && header[0] == (byte)'C'
                && header[1] == (byte)'W'
                && header[2] == (byte)'A'
                && header[3] == (byte)'V')
            {
                return (CriInnerCodec.Bcwav, false);
            }

            return (CriInnerCodec.Unknown, false);
        }

        private static void ValidateHeaderFields(byte version, byte offsetFieldSize, byte idFieldSize)
        {
            if (version != 1 && version != 2)
            {
                throw new InvalidDataException($"Unsupported CRIWARE 'AFS2' version {version}.");
            }

            if (offsetFieldSize != 2 && offsetFieldSize != 4)
            {
                throw new InvalidDataException($"Unsupported CRIWARE 'AFS2' offset field size {offsetFieldSize}.");
            }

            if (idFieldSize != 2 && idFieldSize != 4)
            {
                throw new InvalidDataException($"Unsupported CRIWARE 'AFS2' ID field size {idFieldSize}.");
            }
        }

        private static int ReadExactOrEof(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    break;
                }
                total += n;
            }
            return total;
        }

        private static long AlignUp(long value, ushort alignment)
        {
            if (alignment <= 1)
            {
                return value;
            }

            long rem = value % alignment;
            return rem == 0 ? value : value + (alignment - rem);
        }
    }
}
