#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio;

/// <summary>Physical ranges needed while the caller owns the original, seekable container stream.</summary>
internal sealed class UnityFsEditLayout
{
    private readonly Stream _source;
    private readonly long _dataEnd;
    private readonly long _paddingStart;
    private (long Offset, long Length)[]? _gaps;

    internal string Signature { get; }
    internal bool IsLegacyWebOrRawV6 { get; }
    internal byte? TrailingHeaderByte { get; }
    internal byte[] HeaderBytes { get; }
    internal int SizeFieldOffset { get; }
    internal byte[] DirectoryTrailer { get; set; } = [];
    internal byte[] DataPadding { get; private set; } = [];
    internal bool ExplicitOffsets { get; }

    internal UnityFsEditLayout(Stream source, BundleFile.Header header, long sizePosition, int? sizeLimit)
    {
        if (header.size != source.Length || header.uncompressedBlocksInfoSize > sizeLimit
            || (header.flags & ArchiveFlags.BlocksAndDirectoryInfoCombined) == 0
            || (header.flags & ~TuanjieDetector.KnownStandardArchiveFlagsMask) != 0)
            throw new NotSupportedException("Unsupported UnityFS flags, metadata size or multi-bundle input.");

        _source = source;
        Signature = header.signature;
        IsLegacyWebOrRawV6 = header.signature is "UnityWeb" or "UnityRaw" or "TuanjieWeb" && header.version == 6;
        ExplicitOffsets = header.version == 9;
        SizeFieldOffset = checked((int)sizePosition);
        long headerLength = source.Position;
        if (header.version >= 7)
            headerLength += Padding16(headerLength);
        HeaderBytes = new byte[checked((int)headerLength)];
        long saved = source.Position;
        source.Position = 0;
        source.ReadExactly(HeaderBytes);
        source.Position = saved;
        if (IsLegacyWebOrRawV6)
        {
            if (HeaderBytes.Length != SizeFieldOffset + 21)
                throw new InvalidDataException($"Unexpected {header.signature} v6 header length {HeaderBytes.Length}.");
            TrailingHeaderByte = HeaderBytes[SizeFieldOffset + 20];
        }
        bool atEnd = (header.flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
        _paddingStart = headerLength + (atEnd ? 0 : header.compressedBlocksInfoSize);
        _dataEnd = header.size - (atEnd ? header.compressedBlocksInfoSize : 0);
    }

    internal static int Padding16(long position) => (int)((-position) & 15);

    internal static string ReadDirectoryPath(EndianBinaryReader reader)
    {
        long start = reader.Position;
        string path = reader.ReadStringToNull(checked((int)(reader.BaseStream.Length - start)));
        if (reader.Position - start != 1L + Encoding.UTF8.GetByteCount(path) || path.Contains('\uFFFD'))
            throw new InvalidDataException("Invalid or unterminated UnityFS directory path.");
        return path;
    }

    internal void ValidateBlocks(BundleFile.StorageBlock[] blocks, long dataStart, int? sizeLimit)
    {
        if (dataStart < _paddingStart || dataStart > _dataEnd || blocks.Length == 0)
            throw new InvalidDataException("Invalid UnityFS storage area.");
        DataPadding = new byte[checked((int)(dataStart - _paddingStart))];
        _source.Position = _paddingStart;
        _source.ReadExactly(DataPadding);

        long cursor = dataStart;
        if (ExplicitOffsets)
        {
            // Physical and logical order need not match. Index gaps in physical order so pre-block,
            // inter-block, and trailing opaque regions preserve their physical sequence on repack.
            var physicalOrder = new (long Offset, int Index)[blocks.Length];
            for (int i = 0; i < blocks.Length; i++)
            {
                long relative = blocks[i].compressedOffset ?? throw new InvalidDataException("Missing UnityFS v9 block offset.");
                physicalOrder[i] = (relative, i);
            }
            Array.Sort(physicalOrder, static (a, b) =>
            {
                int cmp = a.Offset.CompareTo(b.Offset);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            _gaps = new (long, long)[blocks.Length + 1];
            for (int physicalSlot = 0; physicalSlot < physicalOrder.Length; physicalSlot++)
            {
                var (relative, index) = physicalOrder[physicalSlot];
                var block = blocks[index];
                if (relative < cursor - dataStart || relative > _dataEnd - dataStart - block.compressedSize)
                    throw new InvalidDataException("Overlapping or out-of-range UnityFS v9 storage blocks.");
                long start = checked(dataStart + relative);
                _gaps[physicalSlot] = (cursor, start - cursor);
                cursor = checked(start + block.compressedSize);
            }
            _gaps[^1] = (cursor, _dataEnd - cursor);
        }

        foreach (var block in blocks)
        {
            if (block.compressedSize > sizeLimit
                || (block.flags & ~TuanjieDetector.KnownStandardBlockFlagsMask) != 0
                || ((block.flags & StorageBlockFlags.CompressionTypeMask) == 0 && block.compressedSize != block.uncompressedSize))
                throw new NotSupportedException("Unsupported UnityFS storage block flags or size.");
            if (!ExplicitOffsets)
                cursor = checked(cursor + block.compressedSize);
        }
        if (!ExplicitOffsets && cursor != _dataEnd)
            throw new InvalidDataException("Unexpected data outside UnityFS storage blocks.");
    }

    // Alignment zeros are recomputed after compression. Other gap data is opaque and must be copied verbatim.
    internal void CopyGap(int index, Stream destination, CancellationToken cancellationToken)
    {
        if (_gaps == null)
            return;
        var (offset, length) = _gaps[index];
        if (length == 0)
            return;

        _source.Position = offset;
        if (length < 16)
        {
            Span<byte> bytes = stackalloc byte[(int)length];
            _source.ReadExactly(bytes);
            if (bytes.ContainsAnyExcept((byte)0))
                destination.Write(bytes);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(length, buffer.Length);
                _source.ReadExactly(buffer.AsSpan(0, count));
                destination.Write(buffer, 0, count);
                length -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
