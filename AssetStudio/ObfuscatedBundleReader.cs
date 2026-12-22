#nullable enable
using K4os.Compression.LZ4;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace AssetStudio
{
    /// <summary>
    /// Parsed metadata from an obfuscated bundle header, blocks table, and directory table,
    /// ready to stream lazily through <see cref="BundleFile"/> and <see cref="RegisteredCodecBlockStream"/>.
    /// </summary>
    public sealed class ObfuscatedBundleMetadata
    {
        public required ObfuscatedBundleProfile Profile { get; init; }
        public required BundleFile.Header Header { get; init; }
        public required BundleFile.StorageBlock[] BlocksInfo { get; init; }
        public required BundleFile.Node[] DirectoryInfo { get; init; }
        public required uint EncFlags { get; init; }
        public required long DataBlocksOffset { get; init; }
        public IBlockTransform? BlockTransform { get; init; }
        public IBlockCompressionProvider? BlockCodecOverride { get; init; }
    }

    /// <summary>
    /// Clean-room parser for obfuscated UnityFS-style bundle headers, storage block tables,
    /// and directory tables governed by an external <see cref="ObfuscatedBundleProfile"/>.
    /// Uses full 64-bit size arithmetic (supporting &gt;4 GiB bundles and BlocksInfoAtTheEnd)
    /// and unbounded null-terminated node path decoding without artificial length caps.
    /// </summary>
    public static class ObfuscatedBundleReader
    {
        public const int PreambleLength = 8;
        public const int MinHeaderBytes = 40;

        /// <summary>
        /// Returns <c>true</c> if the leading bytes match any standard plaintext Unity bundle signature.
        /// </summary>
        public static bool StartsWithPlaintextBundleSignature(ReadOnlySpan<byte> header)
        {
            return header.StartsWith("UnityFS\0"u8)
                || header.StartsWith("UnityRaw\0"u8)
                || header.StartsWith("UnityWeb\0"u8)
                || header.StartsWith("UnityArchive\0"u8)
                || header.StartsWith("TuanjieWeb\0"u8);
        }

        /// <summary>
        /// Validates the 8-byte algebraic checksum preamble against <paramref name="profile"/>.
        /// </summary>
        public static bool ValidatePreamble(ReadOnlySpan<byte> header8, ObfuscatedBundleProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (header8.Length < PreambleLength)
            {
                return false;
            }

            uint w0 = BinaryPrimitives.ReadUInt32BigEndian(header8.Slice(0, 4));
            uint w1 = BinaryPrimitives.ReadUInt32BigEndian(header8.Slice(4, 4));
            uint expected = ComputeExpectedPreambleWord1(w0, profile);
            return w1 == expected;
        }

        /// <summary>
        /// Computes the expected second big-endian 32-bit preamble word for a given <paramref name="word0"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ComputeExpectedPreambleWord1(uint word0, ObfuscatedBundleProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            return profile.PreambleFormula switch
            {
                ObfuscatedPreambleFormula.ShiftLeftRotateRight =>
                    ComputeShiftLeftRotateRightPreamble(word0, profile),
                ObfuscatedPreambleFormula.RotateRightShiftLeft16 =>
                    ComputeRotateRightShiftLeft16Preamble(word0, profile),
                _ => throw new NotSupportedException($"Unsupported obfuscated preamble formula {profile.PreambleFormula}.")
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ComputeShiftLeftRotateRightPreamble(uint w0, ObfuscatedBundleProfile profile)
        {
            uint x = w0 ^ profile.PreambleXor0;
            uint hi = (x << profile.PreambleShiftLeft) & 0xFFFF0000u;
            uint rot = BitOperations.RotateRight(x, profile.PreambleRotateBits);
            return hi ^ rot ^ profile.PreambleXor1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ComputeRotateRightShiftLeft16Preamble(uint w0, ObfuscatedBundleProfile profile)
        {
            uint rot = BitOperations.RotateRight(w0 ^ profile.PreambleXor0, profile.PreambleRotateBits);
            return rot ^ ((rot << 16) ^ profile.PreambleXor1);
        }

        /// <summary>
        /// Parses and sanity-checks an obfuscated bundle header from <paramref name="headerBytes"/>
        /// using <paramref name="profile"/> without allocating intermediate streams.
        /// Uses true 64-bit left rotation for bundle size so bundles &gt; 4 GiB and
        /// <see cref="ArchiveFlags.BlocksInfoAtTheEnd"/> compute exact offsets.
        /// </summary>
        public static bool TryParseHeader(
            ReadOnlySpan<byte> headerBytes,
            long totalStreamLength,
            ObfuscatedBundleProfile profile,
            bool requireExactSizeMatch,
            [NotNullWhen(true)] out BundleFile.Header? header,
            out uint encFlags,
            out long blocksInfoOffset,
            out long dataBlocksOffset)
        {
            header = null;
            encFlags = 0;
            blocksInfoOffset = 0;
            dataBlocksOffset = 0;

            if (profile == null || headerBytes.Length < MinHeaderBytes)
            {
                return false;
            }

            if (StartsWithPlaintextBundleSignature(headerBytes))
            {
                return false;
            }

            if (!ValidatePreamble(headerBytes, profile))
            {
                return false;
            }

            ushort num, num2, num3, num4;
            uint num5, num6, num7, num8, num9;

            if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
            {
                // Offsets 8..40 (32 bytes big-endian):
                // u16 num2, u32 num6, u32 num7, u32 num9, u32 num5, u16 num3, u32 pad, u16 num4, u32 num8, u16 num
                num2 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(8, 2));
                num6 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(10, 4));
                num7 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(14, 4));
                num9 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(18, 4));
                num5 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(22, 4));
                num3 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(26, 2));
                // 28..32 unused/reserved u32
                num4 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(32, 2));
                num8 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(34, 4));
                num = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(38, 2));
            }
            else if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutB)
            {
                // Offsets 8..40 (32 bytes big-endian):
                // u32 num5, u16 num3, u16 num, u32 pad, u16 num4, u32 num7, u32 num8, u16 num2, u32 num6, u32 num9
                num5 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(8, 4));
                num3 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(12, 2));
                num = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(14, 2));
                // 16..20 unused/reserved u32
                num4 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(20, 2));
                num7 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(22, 4));
                num8 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(26, 4));
                num2 = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(30, 2));
                num6 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(32, 4));
                num9 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(36, 4));
            }
            else
            {
                return false;
            }

            int rot = profile.RotateLeftBits;
            uint compressedBlocksInfoSize = DecodeSplitUInt32(num, num2, profile.Size32HalfXor, rot, profile.Size32Xor);
            uint uncompressedBlocksInfoSize = DecodeSplitUInt32(num3, num4, profile.Size32HalfXor, rot, profile.Size32Xor);
            ulong decodedSizeU64 = DecodeSplitUInt64(num8, num9, profile.Size64HalfXor, rot, profile.Size64Xor);
            uint decodedEncFlags = num7 ^ num6;
            uint decodedFlags = num5 ^ num6 ^ profile.FlagsXor;

            if (decodedSizeU64 > long.MaxValue)
            {
                return false;
            }

            long declaredSize = (long)decodedSizeU64;
            int headerLength = decodedEncFlags < profile.ExtendedHeaderEncFlagThreshold
                ? profile.CompactHeaderSize
                : profile.ExtendedHeaderSize;

            if (headerLength < MinHeaderBytes
                || compressedBlocksInfoSize == 0
                || uncompressedBlocksInfoSize == 0
                || declaredSize < headerLength + (long)compressedBlocksInfoSize)
            {
                return false;
            }

            if (totalStreamLength > 0)
            {
                if (headerLength > totalStreamLength)
                {
                    return false;
                }

                if (requireExactSizeMatch && declaredSize != totalStreamLength)
                {
                    return false;
                }

                if (declaredSize > totalStreamLength)
                {
                    return false;
                }
            }

            var archiveFlags = (ArchiveFlags)decodedFlags;
            // Reject implausible high flag bits outside standard UnityFS ArchiveFlags (0x000..0x3FF).
            if ((decodedFlags & ~0x3FFu) != 0)
            {
                return false;
            }

            bool blocksInfoAtEnd = (archiveFlags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
            long biOffset = blocksInfoAtEnd
                ? declaredSize - compressedBlocksInfoSize
                : headerLength;

            if (biOffset < headerLength || biOffset > declaredSize - compressedBlocksInfoSize)
            {
                return false;
            }

            long dataStart = blocksInfoAtEnd
                ? headerLength
                : headerLength + compressedBlocksInfoSize;
            if ((archiveFlags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
            {
                dataStart = (dataStart + 15L) & ~15L;
            }

            if (dataStart > declaredSize || (blocksInfoAtEnd && dataStart > biOffset))
            {
                return false;
            }

            header = new BundleFile.Header
            {
                signature = "UnityFS",
                version = 6u,
                unityVersion = profile.DefaultUnityVersion,
                unityRevision = profile.DefaultUnityRevision,
                size = declaredSize,
                compressedBlocksInfoSize = compressedBlocksInfoSize,
                uncompressedBlocksInfoSize = uncompressedBlocksInfoSize,
                flags = archiveFlags
            };
            encFlags = decodedEncFlags;
            blocksInfoOffset = biOffset;
            dataBlocksOffset = dataStart;
            return true;
        }

        /// <summary>
        /// Attempts to detect and parse an obfuscated bundle starting at <paramref name="reader"/>'s
        /// current position using registered profiles in <see cref="ObfuscatedBundleRegistry"/>.
        /// If the stream is a standard plaintext Unity bundle or matches no registered profile,
        /// restores <paramref name="reader"/>'s original position and endianness and returns <c>false</c>.
        /// </summary>
        public static bool TryReadMetadata(
            FileReader reader,
            AssetReaderLimits limits,
            MemoryBudgetTracker? memoryBudget,
            [NotNullWhen(true)] out ObfuscatedBundleMetadata? metadata)
        {
            metadata = null;
            if (!ObfuscatedBundleRegistry.HasProfiles || !reader.BaseStream.CanSeek)
            {
                return false;
            }

            long baseOffset = reader.Position;
            long remaining = reader.BaseStream.Length - baseOffset;
            if (remaining < MinHeaderBytes)
            {
                return false;
            }

            var originalEndian = reader.Endian;
            Span<byte> headerBuf = stackalloc byte[MinHeaderBytes];
            int read = reader.BaseStream.ReadAtLeast(headerBuf, MinHeaderBytes, throwOnEndOfStream: false);
            reader.Position = baseOffset;

            if (read < MinHeaderBytes || StartsWithPlaintextBundleSignature(headerBuf))
            {
                reader.Endian = originalEndian;
                return false;
            }

            if (!ObfuscatedBundleRegistry.TryMatchHeader(headerBuf, remaining, out var profile, out _))
            {
                reader.Endian = originalEndian;
                return false;
            }

            metadata = ReadMetadata(reader, baseOffset, remaining, profile, limits, memoryBudget);
            return true;
        }

        /// <summary>
        /// Parses header, blocks info, and directory info for an obfuscated bundle using an explicit profile.
        /// Leaves <paramref name="reader"/> positioned at the start of the storage block payload.
        /// </summary>
        public static ObfuscatedBundleMetadata ReadMetadata(
            FileReader reader,
            long baseOffset,
            long availableLength,
            ObfuscatedBundleProfile profile,
            AssetReaderLimits limits,
            MemoryBudgetTracker? memoryBudget)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(limits);

            Span<byte> headerBuf = stackalloc byte[MinHeaderBytes];
            reader.Position = baseOffset;
            int read = reader.BaseStream.ReadAtLeast(headerBuf, MinHeaderBytes, throwOnEndOfStream: false);
            if (read < MinHeaderBytes
                || !TryParseHeader(
                    headerBuf,
                    availableLength,
                    profile,
                    requireExactSizeMatch: false,
                    out var header,
                    out uint encFlags,
                    out long blocksInfoRelOffset,
                    out long dataBlocksRelOffset))
            {
                throw new InvalidDataException($"Stream '{reader.FileName}' does not match obfuscated bundle profile '{profile.Id}'.");
            }

            long metadataBudget = memoryBudget != null
                ? memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression)
                : MemoryBudgetPolicy.Default.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);
            long maxBlocksInfoSize = Math.Min(limits.MaxBlockDecompressedBytes, Math.Min(Array.MaxLength, metadataBudget));

            if (header.compressedBlocksInfoSize > Array.MaxLength || header.compressedBlocksInfoSize > availableLength)
            {
                throw new InvalidDataException($"Invalid obfuscated bundle compressed blocks info size {header.compressedBlocksInfoSize}.");
            }

            if (header.uncompressedBlocksInfoSize > maxBlocksInfoSize)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Obfuscated bundle uncompressed blocks info size {header.uncompressedBlocksInfoSize} exceeds safety limit of {maxBlocksInfoSize} bytes.",
                    reader.FullPath,
                    baseOffset + blocksInfoRelOffset);
            }

            int compSize = (int)header.compressedBlocksInfoSize;
            int uncompSize = (int)header.uncompressedBlocksInfoSize;
            var blocksInfoCompression = (CompressionType)(header.flags & ArchiveFlags.CompressionTypeMask);

            if (blocksInfoCompression == CompressionType.None && compSize != uncompSize)
            {
                throw new InvalidDataException($"Uncompressed obfuscated bundle blocks info size mismatch (compressed={compSize}, uncompressed={uncompSize}).");
            }

            ScatterOfbBlockCipher? cipher = profile.GetOrCreateBlockCipher();
            IBlockCompressionProvider? codecOverride = profile.GetOrCreateBlockCodec();

            if (blocksInfoCompression is CompressionType.Lz4 or CompressionType.Lz4HC
                || (codecOverride is InterleavedLz4BlockCodec && codecOverride.CanHandle((int)blocksInfoCompression, ReadOnlySpan<byte>.Empty)))
            {
                BundleFile.ValidateLz4BlockBounds(header.compressedBlocksInfoSize, header.uncompressedBlocksInfoSize);
            }

            byte[] compRented = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compSize));
            byte[]? uncompRented = null;
            try
            {
                reader.Position = baseOffset + blocksInfoRelOffset;
                ReadExact(reader.BaseStream, compRented.AsSpan(0, compSize));

                ReadOnlySpan<byte> tableSpan;
                if (blocksInfoCompression != CompressionType.None)
                {
                    Span<byte> compSpan = compRented.AsSpan(0, compSize);
                    cipher?.TransformInPlace(compSpan);

                    uncompRented = BigArrayPool<byte>.Shared.Rent(Math.Max(1, uncompSize));
                    Span<byte> uncompSpan = uncompRented.AsSpan(0, uncompSize);
                    int codecId = (int)blocksInfoCompression;

                    if (blocksInfoCompression is CompressionType.Lz4 or CompressionType.Lz4HC)
                    {
                        int written = LZ4Codec.Decode(compSpan, uncompSpan);
                        if (written != uncompSize)
                        {
                            throw new IOException($"Obfuscated bundle blocks info LZ4 decompression error: wrote {written} bytes, expected {uncompSize} bytes.");
                        }
                    }
                    else if (codecOverride != null && codecOverride.CanHandle(codecId, compSpan))
                    {
                        int written = codecOverride.Decompress(compSpan, uncompSpan, codecId);
                        if (written != uncompSize)
                        {
                            throw new IOException($"Obfuscated bundle blocks info codec '{codecOverride.Name}' decompression error: wrote {written} bytes, expected {uncompSize} bytes.");
                        }
                    }
                    else if (blocksInfoCompression == CompressionType.Lzma)
                    {
                        using var lzmaIn = new ReadOnlyMemoryStream(compRented.AsMemory(0, compSize));
                        using var lzmaOut = new WritableMemoryStream(uncompRented.AsMemory(0, uncompSize));
                        SevenZipHelper.StreamDecompress(lzmaIn, lzmaOut, compSize, uncompSize);
                        if (lzmaOut.Position != uncompSize)
                        {
                            throw new IOException($"Obfuscated bundle blocks info LZMA decompression error: wrote {lzmaOut.Position} bytes, expected {uncompSize} bytes.");
                        }
                    }
                    else
                    {
                        BlockCompressionRegistry.DecompressBlock(codecId, compSpan, uncompSpan);
                    }

                    tableSpan = uncompSpan;
                }
                else
                {
                    Span<byte> rawSpan = compRented.AsSpan(0, compSize);
                    if (profile.EncryptUncompressedBlocks)
                    {
                        cipher?.TransformInPlace(rawSpan);
                    }
                    tableSpan = rawSpan;
                }

                ParseBlocksAndDirectoryTables(
                    tableSpan,
                    profile,
                    limits,
                    out var blocksInfo,
                    out var directoryInfo);

                long absoluteDataStart = baseOffset + dataBlocksRelOffset;
                reader.Position = absoluteDataStart;
                reader.Endian = EndianType.BigEndian;

                return new ObfuscatedBundleMetadata
                {
                    Profile = profile,
                    Header = header,
                    BlocksInfo = blocksInfo,
                    DirectoryInfo = directoryInfo,
                    EncFlags = encFlags,
                    DataBlocksOffset = absoluteDataStart,
                    BlockTransform = cipher,
                    BlockCodecOverride = codecOverride
                };
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(compRented);
                if (uncompRented != null)
                {
                    BigArrayPool<byte>.Shared.Return(uncompRented);
                }
            }
        }

        /// <summary>
        /// Decodes the obfuscated storage block table and directory node table from a decompressed
        /// metadata buffer with zero artificial path-length caps.
        /// </summary>
        public static void ParseBlocksAndDirectoryTables(
            ReadOnlySpan<byte> table,
            ObfuscatedBundleProfile profile,
            AssetReaderLimits limits,
            out BundleFile.StorageBlock[] blocksInfo,
            out BundleFile.Node[] directoryInfo)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(limits);

            int pos = 0;
            int rot = profile.RotateLeftBits;

            uint blockCountU32 = ReadObfuscatedCount(table, ref pos, profile.CountLittleEndianXor, profile.BlockCountRawXor, rot, profile.BlockCountXor);
            if (blockCountU32 > int.MaxValue || (int)blockCountU32 > limits.MaxCollectionElements || (long)blockCountU32 * 10L > table.Length - pos)
            {
                throw new InvalidDataException($"Invalid obfuscated bundle block count {blockCountU32}.");
            }

            int blockCount = (int)blockCountU32;
            blocksInfo = new BundleFile.StorageBlock[blockCount];
            for (int i = 0; i < blockCount; i++)
            {
                if (table.Length - pos < 10)
                {
                    throw new EndOfStreamException($"Truncated obfuscated storage block entry at index {i}.");
                }

                ushort flags;
                uint uncompressedSize;
                uint compressedSize;

                if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
                {
                    ushort u0 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
                    ushort u1 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 2, 2));
                    ushort u2 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
                    ushort flagsRaw = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 6, 2));
                    ushort u4 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 8, 2));
                    pos += 10;

                    flags = DecodeSplitUInt16Flags(flagsRaw, u2, profile.BlockFlagsRawXor, rot, profile.BlockFlagsXor);
                    uncompressedSize = DecodeSplitUInt32(u0, u2, profile.Size32HalfXor, rot, profile.Size32Xor);
                    compressedSize = DecodeSplitUInt32(u1, u4, profile.Size32HalfXor, rot, profile.Size32Xor);
                }
                else
                {
                    ushort flagsRaw = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
                    ushort u0 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 2, 2));
                    ushort u1 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
                    ushort u2 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 6, 2));
                    ushort u3 = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 8, 2));
                    pos += 10;

                    flags = DecodeSplitUInt16Flags(flagsRaw, u1, profile.BlockFlagsRawXor, rot, profile.BlockFlagsXor);
                    uncompressedSize = DecodeSplitUInt32(u2, u1, profile.Size32HalfXor, rot, profile.Size32Xor);
                    compressedSize = DecodeSplitUInt32(u3, u0, profile.Size32HalfXor, rot, profile.Size32Xor);
                }

                blocksInfo[i] = new BundleFile.StorageBlock
                {
                    uncompressedSize = uncompressedSize,
                    compressedSize = compressedSize,
                    flags = (StorageBlockFlags)flags
                };
            }

            uint nodeCountU32 = ReadObfuscatedCount(table, ref pos, profile.CountLittleEndianXor, profile.NodeCountRawXor, rot, profile.NodeCountXor);
            if (nodeCountU32 > int.MaxValue || (int)nodeCountU32 > limits.MaxCollectionElements || (long)nodeCountU32 * 21L > table.Length - pos)
            {
                throw new InvalidDataException($"Invalid obfuscated bundle directory node count {nodeCountU32}.");
            }

            int nodeCount = (int)nodeCountU32;
            directoryInfo = new BundleFile.Node[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                uint x5, x6, x7, x8, x9;
                string nodePath;

                if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
                {
                    if (table.Length - pos < 16)
                    {
                        throw new EndOfStreamException($"Truncated obfuscated directory node prefix at index {i}.");
                    }

                    x5 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4)) ^ profile.NodeFlagsRawXor;
                    x6 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 4, 4));
                    x7 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 8, 4));
                    x8 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 12, 4));
                    pos += 16;

                    nodePath = ReadUnboundedMaskedNullTerminatedPath(table, ref pos, profile.PathMaskMode, profile.PathXorMask);

                    if (table.Length - pos < 4)
                    {
                        throw new EndOfStreamException($"Truncated obfuscated directory node suffix at index {i}.");
                    }
                    x9 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4));
                    pos += 4;

                    uint nodeFlags = DecodeSplitUInt32CountWord(x5, rot, profile.NodeFlagsXor) ^ x6;
                    ulong offsetU64 = DecodeSplitUInt64(x8, x7, profile.Size64HalfXor, rot, profile.Size64Xor);
                    ulong sizeU64 = DecodeSplitUInt64(x6, x9, profile.Size64HalfXor, rot, profile.Size64Xor);

                    if (offsetU64 > long.MaxValue || sizeU64 > long.MaxValue)
                    {
                        throw new InvalidDataException($"Obfuscated bundle node '{nodePath}' range overflows 64-bit signed bounds.");
                    }

                    directoryInfo[i] = new BundleFile.Node
                    {
                        path = nodePath,
                        flags = nodeFlags,
                        offset = (long)offsetU64,
                        size = (long)sizeU64
                    };
                }
                else
                {
                    if (table.Length - pos < 12)
                    {
                        throw new EndOfStreamException($"Truncated obfuscated directory node prefix at index {i}.");
                    }

                    x5 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4));
                    x6 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 4, 4));
                    x7 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 8, 4));
                    pos += 12;

                    nodePath = ReadUnboundedMaskedNullTerminatedPath(table, ref pos, profile.PathMaskMode, profile.PathXorMask);

                    if (table.Length - pos < 8)
                    {
                        throw new EndOfStreamException($"Truncated obfuscated directory node suffix at index {i}.");
                    }
                    x8 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4)) ^ profile.NodeFlagsRawXor;
                    x9 = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos + 4, 4));
                    pos += 8;

                    uint nodeFlags = DecodeSplitUInt32CountWord(x8, rot, profile.NodeFlagsXor) ^ x6;
                    ulong offsetU64 = DecodeSplitUInt64(x7, x5, profile.Size64HalfXor, rot, profile.Size64Xor);
                    ulong sizeU64 = DecodeSplitUInt64(x9, x6, profile.Size64HalfXor, rot, profile.Size64Xor);

                    if (offsetU64 > long.MaxValue || sizeU64 > long.MaxValue)
                    {
                        throw new InvalidDataException($"Obfuscated bundle node '{nodePath}' range overflows 64-bit signed bounds.");
                    }

                    directoryInfo[i] = new BundleFile.Node
                    {
                        path = nodePath,
                        flags = nodeFlags,
                        offset = (long)offsetU64,
                        size = (long)sizeU64
                    };
                }
            }
        }

        private static string ReadUnboundedMaskedNullTerminatedPath(
            ReadOnlySpan<byte> table,
            ref int pos,
            ObfuscatedPathMaskMode maskMode,
            byte xorMask)
        {
            int start = pos;
            int nullRelative = table.Slice(start).IndexOf((byte)0);
            if (nullRelative < 0)
            {
                throw new EndOfStreamException("Unterminated node path in obfuscated bundle directory table.");
            }

            pos = start + nullRelative + 1;
            if (nullRelative == 0)
            {
                return string.Empty;
            }

            ReadOnlySpan<byte> encoded = table.Slice(start, nullRelative);
            if (maskMode == ObfuscatedPathMaskMode.None)
            {
                return Encoding.UTF8.GetString(encoded);
            }

            byte[]? rented = null;
            Span<byte> decoded = nullRelative <= 256
                ? stackalloc byte[nullRelative]
                : (rented = ArrayPool<byte>.Shared.Rent(nullRelative)).AsSpan(0, nullRelative);
            try
            {
                if (maskMode == ObfuscatedPathMaskMode.IndexXorMask)
                {
                    for (int i = 0; i < nullRelative; i++)
                    {
                        decoded[i] = (byte)(encoded[i] ^ ((i ^ xorMask) & 0xFF));
                    }
                }
                else
                {
                    for (int i = 0; i < nullRelative; i++)
                    {
                        decoded[i] = (byte)(encoded[i] ^ xorMask);
                    }
                }

                return Encoding.UTF8.GetString(decoded);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadObfuscatedCount(
            ReadOnlySpan<byte> table,
            ref int pos,
            bool littleEndianXor,
            uint rawXor,
            int rotLeftBits,
            uint finalXor)
        {
            if (table.Length - pos < 4)
            {
                throw new EndOfStreamException("Truncated obfuscated table count.");
            }

            uint word = littleEndianXor
                ? BinaryPrimitives.ReverseEndianness(BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(pos, 4)) ^ rawXor)
                : BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4)) ^ rawXor;
            pos += 4;
            return DecodeSplitUInt32CountWord(word, rotLeftBits, finalXor);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint DecodeSplitUInt32(ushort hiField, ushort loField, ushort halfXor, int rotLeftBits, uint finalXor)
        {
            ushort hi = (ushort)(hiField ^ loField ^ halfXor);
            uint combined = ((uint)hi << 16) | loField;
            return BitOperations.RotateLeft(combined, rotLeftBits) ^ finalXor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong DecodeSplitUInt64(uint hiField, uint loField, uint halfXor, int rotLeftBits, ulong finalXor)
        {
            uint hi = hiField ^ loField ^ halfXor;
            ulong combined = ((ulong)hi << 32) | loField;
            return BitOperations.RotateLeft(combined, rotLeftBits) ^ finalXor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint DecodeSplitUInt32CountWord(uint word, int rotLeftBits, uint finalXor)
        {
            ushort lo = (ushort)word;
            ushort hi = (ushort)(word >> 16);
            uint combined = ((uint)(ushort)(lo ^ hi) << 16) | lo;
            return BitOperations.RotateLeft(combined, rotLeftBits) ^ finalXor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ushort DecodeSplitUInt16Flags(ushort rawField, ushort saltLo, ushort rawXor, int rotLeftBits, ushort finalXor)
        {
            ushort unmasked = (ushort)(rawField ^ rawXor);
            byte lo = (byte)unmasked;
            byte hi = (byte)(unmasked >> 8);
            ushort combined = (ushort)(((byte)(lo ^ hi) << 8) | lo);
            ushort rotated = RotateLeft16(combined, rotLeftBits);
            return (ushort)(saltLo ^ rotated ^ finalXor);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ushort RotateLeft16(ushort value, int count)
        {
            int shift = count & 15;
            return shift == 0 ? value : (ushort)((value << shift) | (value >> (16 - shift)));
        }

        private static void ReadExact(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = stream.Read(destination.Slice(total));
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of obfuscated bundle stream: expected {destination.Length} bytes, read {total} bytes.");
                }
                total += read;
            }
        }
    }
}
