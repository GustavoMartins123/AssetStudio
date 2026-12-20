#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using K4os.Compression.LZ4;

namespace AssetStudio.Editing;

public static partial class UnityFsBundleRepacker
{
    private static byte[] BuildBlocksAndDirectoryTable(
        BundleFile source, byte[] hash, List<WrittenBlock> blocks, List<PlannedNode> nodes,
        CancellationToken cancellationToken)
    {
        var layout = source.EditLayout!;
        int length = checked(24 + blocks.Count * BundleFile.StorageBlockEntrySize(source.m_Header.version)
            + layout.DirectoryTrailer.Length);
        foreach (var node in nodes)
            length = checked(length + 21 + Encoding.UTF8.GetByteCount(node.Path));

        byte[] table = GC.AllocateUninitializedArray<byte>(length);
        using var stream = new WritableMemoryStream(table);
        stream.Write(hash);
        WriteInt32BE(stream, blocks.Count);
        foreach (var block in blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteUInt32BE(stream, block.UncompressedSize);
            WriteUInt32BE(stream, block.CompressedSize);
            WriteUInt16BE(stream, block.Flags);
            if (layout.ExplicitOffsets)
                WriteInt64BE(stream, block.Offset);
        }

        WriteInt32BE(stream, nodes.Count);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteInt64BE(stream, node.Offset);
            WriteInt64BE(stream, node.Size);
            WriteUInt32BE(stream, node.Flags);
            WriteNullTerminatedUtf8(stream, node.Path);
        }
        stream.Write(layout.DirectoryTrailer);
        if (stream.Position != length)
            throw new InvalidDataException("Inconsistent UnityFS block and directory table length.");
        return table;
    }

    private static UnityFsCompressionMode GetBlocksInfoCompressionMode(UnityFsCompressionMode storageCompression) =>
        storageCompression == UnityFsCompressionMode.Lzma
            ? UnityFsCompressionMode.Lz4HC
            : storageCompression;

    private static uint WriteContainer(
        string containerPath, string blocksPath, ArchiveFlags sourceFlags, UnityFsEditLayout layout,
        byte[] table, UnityFsCompressionMode compression, long blocksLength, CancellationToken cancellationToken,
        out long totalLength)
    {
        byte[]? encoded = null;
        try
        {
            UnityFsCompressionMode tableCompression = GetBlocksInfoCompressionMode(compression);
            int tableSize = table.Length;
            if (tableCompression != UnityFsCompressionMode.None)
            {
                encoded = ArrayPool<byte>.Shared.Rent(GetMaxCompressedBlockSize(table.Length, tableCompression));
                tableSize = EncodeBlock(table, encoded, tableCompression, zstdEncoder: null);
            }

            ArchiveFlags flags = (sourceFlags & ~ArchiveFlags.CompressionTypeMask) | (ArchiveFlags)tableCompression;
            bool atEnd = (flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
            byte[] header = (byte[])layout.HeaderBytes.Clone();
            int paddingSize = (flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0
                ? UnityFsEditLayout.Padding16(header.LongLength + (atEnd ? 0 : tableSize))
                : 0;
            byte[] padding = new byte[paddingSize];
            int retained = Math.Min(layout.DataPadding.Length, padding.Length);
            layout.DataPadding.AsSpan(0, retained).CopyTo(padding);
            if (layout.DataPadding.AsSpan(retained).ContainsAnyExcept((byte)0))
                throw new InvalidDataException("Resizing the UnityFS table would discard nonzero alignment data.");

            totalLength = checked(header.LongLength + tableSize + paddingSize + blocksLength);
            Span<byte> fields = header.AsSpan(layout.SizeFieldOffset, 20);
            BinaryPrimitives.WriteInt64BigEndian(fields, totalLength);
            BinaryPrimitives.WriteInt32BigEndian(fields[8..], tableSize);
            BinaryPrimitives.WriteInt32BigEndian(fields[12..], table.Length);
            BinaryPrimitives.WriteUInt32BigEndian(fields[16..], (uint)flags);

            using var output = new FileStream(containerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                DefaultChunkSize, FileOptions.SequentialScan);
            var crc = new SevenZip.CRC();
            void Write(ReadOnlySpan<byte> bytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(bytes);
                crc.Update(bytes);
            }

            Write(header);
            if (!atEnd)
                Write((encoded ?? table).AsSpan(0, tableSize));
            Write(padding);

            using var input = new FileStream(blocksPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                DefaultChunkSize, FileOptions.SequentialScan);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
            try
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                    Write(buffer.AsSpan(0, read));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            if (atEnd)
                Write((encoded ?? table).AsSpan(0, tableSize));

            output.Flush(flushToDisk: true);
            return crc.GetDigest();
        }
        finally
        {
            if (encoded != null)
                ArrayPool<byte>.Shared.Return(encoded);
        }
    }

    private static void VerifyLayout(
        BundleFile source, BundleFile reopened, List<WrittenBlock> expectedBlocks,
        UnityFsCompressionMode compression, byte[]? expectedHash)
    {
        var before = source.EditLayout!;
        var after = reopened.EditLayout!;
        int offset = before.SizeFieldOffset;
        UnityFsCompressionMode tableCompression = GetBlocksInfoCompressionMode(compression);
        var expectedFlags = (source.m_Header.flags & ~ArchiveFlags.CompressionTypeMask) | (ArchiveFlags)tableCompression;
        if (reopened.m_Header.flags != expectedFlags || after.SizeFieldOffset != offset
            || !string.Equals(reopened.m_Header.signature, source.m_Header.signature, StringComparison.Ordinal)
            || reopened.m_Header.version != source.m_Header.version
            || after.TrailingHeaderByte != before.TrailingHeaderByte
            || !after.HeaderBytes.AsSpan(0, offset).SequenceEqual(before.HeaderBytes.AsSpan(0, offset))
            || !after.HeaderBytes.AsSpan(offset + 20).SequenceEqual(before.HeaderBytes.AsSpan(offset + 20))
            || !after.DirectoryTrailer.AsSpan().SequenceEqual(before.DirectoryTrailer)
            || !reopened.UncompressedDataHash.AsSpan().SequenceEqual(expectedHash ?? source.UncompressedDataHash)
            || reopened.StorageBlocks.Count != expectedBlocks.Count)
            throw new InvalidDataException("UnityFS header, hash or block table failed read-back verification.");

        for (int i = 0; i < expectedBlocks.Count; i++)
        {
            var actual = reopened.StorageBlocks[i];
            var expected = expectedBlocks[i];
            if (actual.compressedSize != expected.CompressedSize || actual.uncompressedSize != expected.UncompressedSize
                || (ushort)actual.flags != expected.Flags || (before.ExplicitOffsets && actual.compressedOffset != expected.Offset))
                throw new InvalidDataException($"UnityFS storage block {i} failed read-back verification.");
        }
    }
}
