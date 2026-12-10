#nullable enable
using K4os.Compression.LZ4;
using System;
using System.IO;

namespace AssetStudio
{
    public static class UnityFsRangeProbe
    {
        private const int MaxStoredBlocksInfoScanBytes = 128 * 1024 * 1024;
        private const int MaxLz4BlocksInfoMemoryBytes = 144 * 1024 * 1024;
        private const int MaxProbeBlockCompressed = 4 * 1024 * 1024;
        private const int MaxProbeBlockUncompressed = 16 * 1024 * 1024;
        private const int MaxPaddingBytes = 16 * 1024 * 1024;
        private const int MaxBlockCount = 1_000_000;
        private const int MaxNodeCount = 100_000;
        private static readonly long[] RangeCandidates = { 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576 };

        private readonly record struct Layout(
            long BlocksInfoOffset,
            int CompressedBlocksInfoSize,
            int UncompressedBlocksInfoSize,
            CompressionType Compression,
            long DataStart,
            long DataEnd);

        private readonly record struct BlockSample(long Offset, uint Compressed, uint Uncompressed, uint Flags);

        private sealed class Lz4BlocksInfoBuffers
        {
            public byte[]? Encoded { get; set; }
            public byte[]? Decoded { get; set; }
        }

        public readonly struct Result
        {
            public Result(bool valid, long firstPassing, long lastPassing, bool whole)
            {
                Valid = valid;
                FirstPassing = firstPassing;
                LastPassing = lastPassing;
                Whole = whole;
            }

            public bool Valid { get; }
            public long FirstPassing { get; }
            public long LastPassing { get; }
            public bool Whole { get; }
        }

        public static bool ValidateRange(Stream stream, ReadOnlySpan<byte> header, byte[] key, long range)
            => TryParseLayout(header, stream.Length, out Layout layout) && Validate(stream, layout, key, range, new Lz4BlocksInfoBuffers());

        public static Result Detect(Stream stream, ReadOnlySpan<byte> header, byte[] key)
        {
            if (!TryParseLayout(header, stream.Length, out Layout layout))
            {
                return new Result(false, 0, 0, false);
            }

            long firstPassing = 0;
            long lastPassing = 0;
            var buffers = new Lz4BlocksInfoBuffers();
            foreach (long range in RangeCandidates)
            {
                if (range >= stream.Length)
                {
                    break;
                }

                if (Validate(stream, layout, key, range, buffers))
                {
                    if (firstPassing == 0)
                    {
                        firstPassing = range;
                    }

                    lastPassing = range;
                }
            }

            bool whole = Validate(stream, layout, key, -1, buffers);
            return new Result(firstPassing != 0 || whole, firstPassing, lastPassing, whole);
        }

        private static bool TryParseLayout(ReadOnlySpan<byte> header, long totalLength, out Layout layout)
        {
            layout = default;
            if (header.Length < 12 || !header.StartsWith("UnityFS\0"u8))
            {
                return false;
            }

            uint version = UnityHeaderProbe.ReadUInt32BigEndian(header, 8);
            if (version is < 6 or > 8)
            {
                return false;
            }

            int pos = 12;
            for (int token = 0; token < 2; token++)
            {
                int end = header[pos..].IndexOf((byte)0);
                if (end < 0)
                {
                    return false;
                }

                pos += end + 1;
            }

            if (header.Length - pos < 20)
            {
                return false;
            }

            long size = UnityHeaderProbe.ReadInt64BigEndian(header, pos);
            uint compressed = UnityHeaderProbe.ReadUInt32BigEndian(header, pos + 8);
            uint uncompressed = UnityHeaderProbe.ReadUInt32BigEndian(header, pos + 12);
            var flags = (ArchiveFlags)UnityHeaderProbe.ReadUInt32BigEndian(header, pos + 16);
            var compression = (CompressionType)(flags & ArchiveFlags.CompressionTypeMask);
            long headerEnd = (long)pos + 20;
            if (version >= 7)
            {
                headerEnd = (headerEnd + 15) & ~15L;
            }

            if (size != totalLength || size < headerEnd || compressed == 0 || compressed > size - headerEnd
                || uncompressed < 24 || TuanjieDetector.HasUnityCnEncryptionFlags(flags))
            {
                return false;
            }

            if (compression == CompressionType.None)
            {
                if (compressed != uncompressed || uncompressed > MaxStoredBlocksInfoScanBytes)
                {
                    return false;
                }
            }
            else if (compression is not (CompressionType.Lz4 or CompressionType.Lz4HC)
                || (long)compressed + uncompressed > MaxLz4BlocksInfoMemoryBytes
                || uncompressed > (long)compressed * 256 + 64 || compressed > LZ4Codec.MaximumOutputSize((int)uncompressed))
            {
                return false;
            }

            bool atEnd = (flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
            long blocksInfoOffset = atEnd ? size - compressed : headerEnd;
            long dataStart = atEnd ? headerEnd : headerEnd + compressed;
            long dataEnd = atEnd ? blocksInfoOffset : size;
            if ((flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
            {
                long padding = -dataStart & 15;
                if (padding > dataEnd - dataStart)
                {
                    return false;
                }
                dataStart += padding;
            }

            if (dataStart > dataEnd)
            {
                return false;
            }

            layout = new Layout(blocksInfoOffset, (int)compressed, (int)uncompressed, compression, dataStart, dataEnd);
            return true;
        }

        private static bool Validate(Stream stream, Layout layout, byte[] key, long range, Lz4BlocksInfoBuffers buffers)
        {
            using var decoded = new CipherTransformStream(stream, StreamCipherAlgorithm.AesCtr, key,
                rangeLength: range, counterStart: 1, counterLittleEndian: true) { LeaveBaseStreamOpen = true };
            Span<byte> signature = stackalloc byte[8];
            if (decoded.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) != signature.Length
                || !signature.SequenceEqual("UnityFS\0"u8))
            {
                return false;
            }

            try
            {
                using Stream? info = OpenBlocksInfo(decoded, layout, buffers);
                return info != null && ValidateBlocksAndDirectory(decoded, info, layout, range);
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        private static Stream? OpenBlocksInfo(Stream decoded, Layout layout, Lz4BlocksInfoBuffers buffers)
        {
            if (layout.Compression == CompressionType.None)
            {
                return new SubStream(decoded, layout.BlocksInfoOffset, layout.CompressedBlocksInfoSize);
            }

            var compressed = buffers.Encoded ??= GC.AllocateUninitializedArray<byte>(layout.CompressedBlocksInfoSize);
            decoded.Position = layout.BlocksInfoOffset;
            EndianBinaryReader.ReadStreamExactly(decoded, compressed);
            if (!Lz4BlockValidator.IsValid(compressed, layout.UncompressedBlocksInfoSize))
            {
                return null;
            }

            var info = buffers.Decoded ??= GC.AllocateUninitializedArray<byte>(layout.UncompressedBlocksInfoSize);
            return LZ4Codec.Decode(compressed, info) == info.Length ? new MemoryStream(info, writable: false) : null;
        }

        private static bool ValidateBlocksAndDirectory(Stream decoded, Stream info, Layout layout, long range)
        {
            using var reader = new EndianBinaryReader(info);
            reader.Position = 16;
            int blockCount = reader.ReadInt32();
            if (blockCount <= 0 || blockCount > MaxBlockCount || (long)blockCount * 10 + 4 > info.Length - reader.Position)
            {
                return false;
            }

            long cursor = layout.DataStart;
            long uncompressedSize = 0;
            BlockSample first = default, last = default;
            BlockSample? straddling = null;
            for (int i = 0; i < blockCount; i++)
            {
                uint uncompressed = reader.ReadUInt32();
                uint compressed = reader.ReadUInt32();
                uint flags = reader.ReadUInt16();
                var type = (CompressionType)(flags & (uint)StorageBlockFlags.CompressionTypeMask);
                if (compressed == 0 || uncompressed == 0 || compressed > layout.DataEnd - cursor
                    || (type == CompressionType.None && compressed != uncompressed)
                    || TuanjieDetector.HasUnityCnBlockEncryptionFlag((StorageBlockFlags)flags))
                {
                    return false;
                }

                last = new BlockSample(cursor, compressed, uncompressed, flags);
                if (i == 0)
                {
                    first = last;
                }
                if (cursor < range && range < cursor + compressed)
                {
                    straddling = last;
                }

                cursor += compressed;
                uncompressedSize += uncompressed;
            }

            int nodeCount = reader.ReadInt32();
            if (nodeCount <= 0 || nodeCount > MaxNodeCount || (long)nodeCount * 21 > info.Length - reader.Position)
            {
                return false;
            }

            long serializedHeaderSize = 0;
            Span<byte> pathBuffer = stackalloc byte[256];
            for (int i = 0; i < nodeCount; i++)
            {
                long offset = reader.ReadInt64();
                long size = reader.ReadInt64();
                uint flags = reader.ReadUInt32();
                if (offset < 0 || size < 0 || offset > uncompressedSize - size || !SkipPath(info, pathBuffer))
                {
                    return false;
                }
                if (i == 0 && offset == 0 && (flags & 4u) != 0)
                {
                    serializedHeaderSize = size;
                }
            }

            if (layout.DataEnd - cursor > MaxPaddingBytes || !IsZeroPadding(decoded, cursor, layout.DataEnd))
            {
                return false;
            }

            if (!ValidateBlock(decoded, first, decode: true, out byte[]? firstDecoded)
                || (serializedHeaderSize >= 48
                    && (firstDecoded == null || firstDecoded.Length < 48 || !UnityHeaderProbe.IsSerializedFileHeader(firstDecoded, serializedHeaderSize))))
            {
                return false;
            }

            if (straddling is { } boundary && boundary != first && boundary != last
                && !ValidateBlock(decoded, boundary, decode: false, out _))
            {
                return false;
            }

            return last == first || ValidateBlock(decoded, last, decode: false, out _);
        }

        private static bool SkipPath(Stream info, Span<byte> buffer)
        {
            int remaining = 32767; // Same path length limit as ReadStringToNull.
            while (remaining > 0)
            {
                int count = info.Read(buffer[..Math.Min(remaining, buffer.Length)]);
                if (count == 0)
                {
                    return false;
                }

                int terminator = buffer[..count].IndexOf((byte)0);
                if (terminator >= 0)
                {
                    info.Position -= count - terminator - 1;
                    return true;
                }
                remaining -= count;
            }
            return false;
        }

        private static bool IsZeroPadding(Stream stream, long offset, long end)
        {
            stream.Position = offset;
            Span<byte> buffer = stackalloc byte[4096];
            while (offset < end)
            {
                int count = (int)Math.Min(buffer.Length, end - offset);
                var chunk = buffer[..count];
                if (stream.ReadAtLeast(chunk, count, throwOnEndOfStream: false) != count || chunk.ContainsAnyExcept((byte)0))
                {
                    return false;
                }
                offset += count;
            }
            return true;
        }

        private static bool ValidateBlock(Stream stream, BlockSample block, bool decode, out byte[]? decoded)
        {
            decoded = null;
            var type = (CompressionType)(block.Flags & (uint)StorageBlockFlags.CompressionTypeMask);
            stream.Position = block.Offset;
            if (type == CompressionType.None)
            {
                var prefix = new byte[(int)Math.Min(block.Compressed, 128u)];
                if (stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) != prefix.Length)
                {
                    return false;
                }
                decoded = prefix;
                return true;
            }

            if (type is not (CompressionType.Lz4 or CompressionType.Lz4HC)
                || block.Compressed > MaxProbeBlockCompressed || block.Uncompressed > MaxProbeBlockUncompressed)
            {
                return false;
            }

            var compressed = new byte[block.Compressed];
            if (stream.ReadAtLeast(compressed, compressed.Length, throwOnEndOfStream: false) != compressed.Length
                || !Lz4BlockValidator.IsValid(compressed, (int)block.Uncompressed))
            {
                return false;
            }

            if (!decode)
            {
                return true;
            }

            var uncompressed = new byte[block.Uncompressed];
            if (LZ4Codec.Decode(compressed, uncompressed) != uncompressed.Length)
            {
                return false;
            }
            decoded = uncompressed;
            return true;
        }
    }

    internal static class Lz4BlockValidator
    {
        public static bool IsValid(ReadOnlySpan<byte> source, int decodedLength)
        {
            int input = 0;
            int output = 0;
            while (input < source.Length)
            {
                byte token = source[input++];
                int literals = token >> 4;
                if (literals == 15)
                {
                    byte extra;
                    do
                    {
                        if (input >= source.Length)
                        {
                            return false;
                        }

                        extra = source[input++];
                        literals += extra;
                        if (literals > decodedLength - output)
                        {
                            return false;
                        }
                    } while (extra == 255);
                }

                if (literals > decodedLength - output || literals > source.Length - input)
                {
                    return false;
                }

                input += literals;
                output += literals;
                if (input == source.Length)
                {
                    break;
                }

                if (input + 2 > source.Length)
                {
                    return false;
                }

                int offset = source[input] | source[input + 1] << 8;
                input += 2;
                if (offset == 0 || offset > output)
                {
                    return false;
                }

                int match = token & 15;
                if (match == 15)
                {
                    byte extra;
                    do
                    {
                        if (input >= source.Length)
                        {
                            return false;
                        }

                        extra = source[input++];
                        match += extra;
                        if (match + 4 > decodedLength - output)
                        {
                            return false;
                        }
                    } while (extra == 255);
                }

                match += 4;
                if (match > decodedLength - output)
                {
                    return false;
                }

                output += match;
            }

            return output == decodedLength;
        }
    }
}
