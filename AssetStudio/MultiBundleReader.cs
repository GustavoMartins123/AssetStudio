#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio
{
    public readonly record struct MultiBundleSlice(
        int Index,
        long Offset,
        long Size,
        string Signature,
        uint Version);

    /// <summary>
    /// Streaming zero-copy detector and reader for files containing multiple concatenated or embedded
    /// Unity bundles (UnityFS, UnityRaw, UnityWeb, TuanjieWeb, UnityArchive). Reads only bundle headers and exposes
    /// each embedded bundle as a zero-copy SubStream/SharedFileHandle (or MemoryStream) slice with
    /// virtual path identity (<c>file.bundle#bundle[N]</c>) and no artificial cap on bundle count.
    /// </summary>
    public static class MultiBundleReader
    {
        public const int DefaultMaxGapBytes = 64 * 1024;

        private static readonly byte[] UnityFsMagic = "UnityFS\0"u8.ToArray();
        private static readonly byte[] UnityRawMagic = "UnityRaw\0"u8.ToArray();
        private static readonly byte[] UnityWebMagic = "UnityWeb\0"u8.ToArray();
        private static readonly byte[] TuanjieWebMagic = "TuanjieWeb\0"u8.ToArray();
        private static readonly byte[] UnityArchiveMagic = "UnityArchive\0"u8.ToArray();

        private static readonly (byte[] Magic, string Signature)[] BundleMagics =
        {
            (UnityFsMagic, "UnityFS"),
            (UnityRawMagic, "UnityRaw"),
            (UnityWebMagic, "UnityWeb"),
            (TuanjieWebMagic, "TuanjieWeb"),
            (UnityArchiveMagic, "UnityArchive")
        };

        private const int MaxSignatureLength = 13; // "UnityArchive\0"

        public static string FormatVirtualPath(string parentPath, int segmentIndex)
        {
            if (string.IsNullOrEmpty(parentPath))
            {
                return $"#bundle[{segmentIndex}]";
            }

            return $"{parentPath}#bundle[{segmentIndex}]";
        }

        public static bool TrySplitVirtualPath(string? path, out string containerPath, out int bundleIndex)
        {
            containerPath = string.Empty;
            bundleIndex = -1;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            int marker = path.LastIndexOf("#bundle[", StringComparison.Ordinal);
            if (marker < 0 || !path.EndsWith(']'))
            {
                return false;
            }

            int digitsStart = marker + "#bundle[".Length;
            int digitsLen = path.Length - 1 - digitsStart;
            if (digitsLen <= 0 || !int.TryParse(path.AsSpan(digitsStart, digitsLen), out int parsed) || parsed < 0)
            {
                return false;
            }

            containerPath = path.Substring(0, marker);
            bundleIndex = parsed;
            return true;
        }

        public static IReadOnlyList<MultiBundleSlice> FindAllSegments(
            Stream source,
            long startOffset = 0,
            int maxGapBytes = DefaultMaxGapBytes,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            var segments = new List<MultiBundleSlice>();
            foreach (var slice in EnumerateSegments(source, startOffset, firstIndex: 0, maxGapBytes, cancellationToken))
            {
                segments.Add(slice);
            }

            return segments;
        }

        public static IReadOnlyList<MultiBundleSlice> FindAllSegments(
            string filePath,
            int maxGapBytes = DefaultMaxGapBytes,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FindAllSegments(fs, 0, maxGapBytes, cancellationToken);
        }

        public static IReadOnlyList<MultiBundleSlice> FindFollowingSegments(
            Stream source,
            BundleFile firstBundle,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(firstBundle);
            cancellationToken.ThrowIfCancellationRequested();

            if (!source.CanSeek)
            {
                return Array.Empty<MultiBundleSlice>();
            }

            long firstEnd = firstBundle.GetDeclaredContainerByteLength();
            if (firstEnd <= 0 || firstEnd > source.Length - UnityFsMagic.Length)
            {
                return Array.Empty<MultiBundleSlice>();
            }

            var segments = new List<MultiBundleSlice>();
            foreach (var slice in EnumerateSegments(source, firstEnd, firstIndex: 1, DefaultMaxGapBytes, cancellationToken))
            {
                segments.Add(slice);
            }

            return segments;
        }

        public static IEnumerable<MultiBundleSlice> EnumerateSegments(
            Stream source,
            long startOffset = 0,
            int firstIndex = 0,
            int maxGapBytes = DefaultMaxGapBytes,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!source.CanSeek || !source.CanRead)
            {
                yield break;
            }

            long length = source.Length;
            long cursor = Math.Max(0L, startOffset);
            int nextIndex = Math.Max(0, firstIndex);
            int gapBudget = Math.Max(0, maxGapBytes);
            long originalPosition = source.Position;

            try
            {
                while (cursor <= length - UnityFsMagic.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long searchEnd = Math.Min(length, cursor + Math.Max(gapBudget, MaxSignatureLength));

                    bool foundValid = false;
                    long searchCursor = cursor;

                    while (searchCursor <= searchEnd - UnityFsMagic.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!TryFindNextBundleMagic(source, searchCursor, searchEnd, cancellationToken, out long magicOffset, out string signature, out int magicLength))
                        {
                            break;
                        }

                        if (TryReadBundleHeaderSize(source, magicOffset, signature, magicLength, length, out uint version, out long bundleSize))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var slice = new MultiBundleSlice(nextIndex++, magicOffset, bundleSize, signature, version);
                            cursor = checked(magicOffset + bundleSize);
                            foundValid = true;
                            yield return slice;
                            break;
                        }

                        searchCursor = magicOffset + 1;
                    }

                    if (!foundValid)
                    {
                        break;
                    }
                }
            }
            finally
            {
                source.Position = originalPosition;
            }
        }

        /// <summary>
        /// Creates a zero-copy stream slice over <paramref name="source"/> for an embedded bundle segment.
        /// Prefers <see cref="SharedFileHandle"/>-backed <see cref="SubStream"/> for file sources and
        /// zero-copy <see cref="MemoryStream"/> views for in-memory buffers.
        /// </summary>
        public static Stream CreateSliceStream(
            Stream source,
            long offset,
            long size,
            SharedFileHandle? sharedHandle = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));

            if (sharedHandle != null)
            {
                return new SubStream(sharedHandle, offset, size);
            }

            if (source is FileStream fileStream && !string.IsNullOrEmpty(fileStream.Name))
            {
                return new SubStream(fileStream.Name, offset, size);
            }

            if (source is SubStream { SharedHandle: { } parentHandle } parentView)
            {
                return new SubStream(parentHandle, checked(parentView.Offset + offset), size);
            }

            if (source is MemoryStream memStream
                && memStream.TryGetBuffer(out ArraySegment<byte> seg)
                && seg.Array != null
                && offset <= int.MaxValue
                && size <= int.MaxValue
                && offset + size <= seg.Count)
            {
                return new MemoryStream(seg.Array, seg.Offset + (int)offset, (int)size, writable: false, publiclyVisible: true);
            }

            return new SubStream(source, offset, size, syncRoot: source, leaveOpen: true);
        }

        public static FileReader OpenSegmentReader(
            FileReader parent,
            MultiBundleSlice slice,
            SharedFileHandle? sharedHandle = null)
        {
            ArgumentNullException.ThrowIfNull(parent);
            Stream view = CreateSliceStream(parent.BaseStream, slice.Offset, slice.Size, sharedHandle);
            string virtualPath = FormatVirtualPath(parent.FullPath, slice.Index);
            return new FileReader(virtualPath, view);
        }

        public static IReadOnlyList<FileReader> OpenAllSegmentReaders(
            string filePath,
            int maxGapBytes = DefaultMaxGapBytes,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            string fullPath = Path.GetFullPath(filePath);
            IReadOnlyList<MultiBundleSlice> segments = FindAllSegments(fullPath, maxGapBytes, cancellationToken);
            if (segments.Count == 0)
            {
                return Array.Empty<FileReader>();
            }

            var readers = new List<FileReader>(segments.Count);
            using var sharedHandleLease = SharedFileHandle.AcquireLease(fullPath);
            try
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    var seg = segments[i];
                    var subStream = new SubStream(sharedHandleLease.Handle, seg.Offset, seg.Size);
                    readers.Add(new FileReader(FormatVirtualPath(fullPath, seg.Index), subStream));
                }

                return readers;
            }
            catch
            {
                for (int i = 0; i < readers.Count; i++)
                {
                    readers[i].Dispose();
                }
                throw;
            }
        }

        private static bool TryFindNextBundleMagic(
            Stream source,
            long start,
            long end,
            CancellationToken cancellationToken,
            out long matchOffset,
            out string signature,
            out int magicLength)
        {
            matchOffset = -1;
            signature = string.Empty;
            magicLength = 0;

            Span<byte> buffer = stackalloc byte[512];
            source.Position = start;
            int overlap = 0;

            while (source.Position < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length - overlap, end - source.Position);
                if (toRead <= 0)
                {
                    break;
                }

                int read = source.Read(buffer.Slice(overlap, toRead));
                if (read <= 0)
                {
                    break;
                }

                int buffered = overlap + read;
                ReadOnlySpan<byte> window = buffer[..buffered];

                int bestIdx = int.MaxValue;
                string bestSig = string.Empty;
                int bestLen = 0;

                for (int i = 0; i < BundleMagics.Length; i++)
                {
                    var (magic, sig) = BundleMagics[i];
                    int idx = window.IndexOf(magic);
                    if (idx >= 0 && idx < bestIdx)
                    {
                        bestIdx = idx;
                        bestSig = sig;
                        bestLen = magic.Length;
                    }
                }

                if (bestIdx != int.MaxValue)
                {
                    matchOffset = source.Position - buffered + bestIdx;
                    signature = bestSig;
                    magicLength = bestLen;
                    return true;
                }

                overlap = Math.Min(MaxSignatureLength - 1, buffered);
                buffer.Slice(buffered - overlap, overlap).CopyTo(buffer);
            }

            return false;
        }

        private static bool TryReadBundleHeaderSize(
            Stream source,
            long offset,
            string signature,
            int magicLength,
            long streamLength,
            out uint version,
            out long size)
        {
            version = 0;
            size = 0;

            source.Position = offset + magicLength;
            if (signature == "UnityArchive")
            {
                return TryReadUnityArchiveHeaderSize(source, offset, streamLength, out version, out size);
            }

            Span<byte> versionBytes = stackalloc byte[sizeof(uint)];
            if (source.ReadAtLeast(versionBytes, versionBytes.Length, throwOnEndOfStream: false) != versionBytes.Length)
            {
                return false;
            }

            version = BinaryPrimitives.ReadUInt32BigEndian(versionBytes);
            if (!SkipNullTerminatedString(source) || !SkipNullTerminatedString(source))
            {
                return false;
            }

            if (signature == "UnityFS" || version == 6)
            {
                return TryReadUnityFsHeaderSize(source, offset, signature, version, streamLength, out size);
            }

            return TryReadLegacyBundleHeaderSize(source, offset, version, streamLength, out size);
        }

        private static bool TryReadUnityArchiveHeaderSize(
            Stream source,
            long offset,
            long streamLength,
            out uint version,
            out long size)
        {
            version = 0;
            size = 0;

            long availableLength = streamLength - offset;
            Span<byte> u32Bytes = stackalloc byte[sizeof(uint)];
            if (source.ReadAtLeast(u32Bytes, u32Bytes.Length, throwOnEndOfStream: false) != u32Bytes.Length)
            {
                return false;
            }

            uint firstU32 = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            if (BundleFile.IsUnityArchiveV6PlusLayout(source, offset, availableLength, firstU32))
            {
                version = firstU32;
                if (!SkipNullTerminatedString(source) || !SkipNullTerminatedString(source))
                {
                    return false;
                }

                return TryReadUnityFsHeaderSize(source, offset, "UnityArchive", version, streamLength, out size);
            }

            long headerOffset;
            if (firstU32 == 0)
            {
                if (source.ReadAtLeast(u32Bytes, u32Bytes.Length, throwOnEndOfStream: false) != u32Bytes.Length)
                {
                    return false;
                }
                headerOffset = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            }
            else if (firstU32 <= int.MaxValue && availableLength > ((long)firstU32 << 32))
            {
                if (source.ReadAtLeast(u32Bytes, u32Bytes.Length, throwOnEndOfStream: false) != u32Bytes.Length)
                {
                    return false;
                }
                headerOffset = ((long)firstU32 << 32) | BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            }
            else
            {
                return false;
            }

            if (headerOffset < 21 || headerOffset > availableLength - 4)
            {
                return false;
            }

            source.Position = offset + headerOffset;
            if (source.ReadAtLeast(u32Bytes, u32Bytes.Length, throwOnEndOfStream: false) != u32Bytes.Length)
            {
                return false;
            }

            uint formatVersion = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            if (formatVersion != 5)
            {
                return false;
            }

            if (!SkipNullTerminatedString(source) || !SkipNullTerminatedString(source))
            {
                return false;
            }

            // 16-byte GUID + reserved1 + reserved2 + storageInfoOffset
            if (streamLength - source.Position < 28)
            {
                return false;
            }
            source.Position += 24;
            if (source.ReadAtLeast(u32Bytes, u32Bytes.Length, throwOnEndOfStream: false) != u32Bytes.Length)
            {
                return false;
            }

            uint storageInfoOffset = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            if (headerOffset > long.MaxValue - storageInfoOffset)
            {
                return false;
            }

            long storageInfoPos = headerOffset + storageInfoOffset;
            if (storageInfoPos < source.Position - offset || storageInfoPos > availableLength - 8)
            {
                return false;
            }

            source.Position = offset + storageInfoPos;
            Span<byte> u64Bytes = stackalloc byte[sizeof(ulong)];
            if (source.ReadAtLeast(u32Bytes, 4, throwOnEndOfStream: false) != 4)
            {
                return false;
            }
            uint dataOffset = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            if (dataOffset > availableLength)
            {
                return false;
            }

            if (source.ReadAtLeast(u32Bytes, 4, throwOnEndOfStream: false) != 4)
            {
                return false;
            }
            uint numNodes = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            if ((long)numNodes * 21L > streamLength - source.Position)
            {
                return false;
            }

            for (uint i = 0; i < numNodes; i++)
            {
                if (streamLength - source.Position < 21)
                {
                    return false;
                }
                source.Position += 20;
                if (!SkipNullTerminatedString(source))
                {
                    return false;
                }
            }

            if (source.ReadAtLeast(u32Bytes, 4, throwOnEndOfStream: false) != 4)
            {
                return false;
            }
            uint numBlocks = BinaryPrimitives.ReadUInt32BigEndian(u32Bytes);
            long remainingAfterBlockCount = streamLength - source.Position;
            if (remainingAfterBlockCount < 24L || (ulong)numBlocks > (ulong)(remainingAfterBlockCount - 24L) / 24UL)
            {
                return false;
            }

            if (source.ReadAtLeast(u64Bytes, 8, throwOnEndOfStream: false) != 8)
            {
                return false;
            }
            ulong prevUncompressedOffset = BinaryPrimitives.ReadUInt64BigEndian(u64Bytes);
            if (prevUncompressedOffset > long.MaxValue)
            {
                return false;
            }

            for (uint i = 0; i < numBlocks; i++)
            {
                if (source.ReadAtLeast(u64Bytes, 8, throwOnEndOfStream: false) != 8)
                {
                    return false;
                }
                ulong nextOffset = BinaryPrimitives.ReadUInt64BigEndian(u64Bytes);
                if (nextOffset < prevUncompressedOffset || nextOffset - prevUncompressedOffset > uint.MaxValue)
                {
                    return false;
                }
                prevUncompressedOffset = nextOffset;
            }

            ulong prevFileOffset = 0;
            ulong lastFileOffset = 0;
            Span<byte> blockEntry = stackalloc byte[16];
            for (ulong j = 0; j <= numBlocks; j++)
            {
                if (source.ReadAtLeast(blockEntry, 16, throwOnEndOfStream: false) != 16)
                {
                    return false;
                }
                ulong fileOffset = BinaryPrimitives.ReadUInt64BigEndian(blockEntry[..8]);
                uint compressionType = BinaryPrimitives.ReadUInt32BigEndian(blockEntry.Slice(8, 4));
                if (fileOffset > (ulong)long.MaxValue)
                {
                    return false;
                }
                if (j > 0 && (fileOffset < prevFileOffset || fileOffset - prevFileOffset > uint.MaxValue))
                {
                    return false;
                }
                if (j < numBlocks && compressionType > 0x3Fu)
                {
                    return false;
                }
                prevFileOffset = fileOffset;
                lastFileOffset = fileOffset;
            }

            long dataEnd = dataOffset;
            if (numBlocks > 0)
            {
                if (lastFileOffset > (ulong)long.MaxValue || (long)lastFileOffset > availableLength - dataOffset)
                {
                    return false;
                }
                dataEnd = (long)dataOffset + (long)lastFileOffset;
            }

            long metadataEnd = source.Position - offset;
            long totalSize = Math.Max(dataEnd, metadataEnd);
            if (totalSize < 21 || totalSize > availableLength)
            {
                return false;
            }

            version = 5u;
            size = totalSize;
            return true;
        }

        private static bool TryReadUnityFsHeaderSize(
            Stream source,
            long offset,
            string signature,
            uint version,
            long streamLength,
            out long size)
        {
            size = 0;
            if (version is < 6 or > 16)
            {
                return false;
            }

            Span<byte> fields = stackalloc byte[sizeof(long) + 3 * sizeof(uint)];
            if (source.ReadAtLeast(fields, fields.Length, throwOnEndOfStream: false) != fields.Length)
            {
                return false;
            }

            if (signature is not ("UnityFS" or "UnityArchive"))
            {
                int extraByte = source.ReadByte();
                if (extraByte < 0)
                {
                    return false;
                }
            }

            size = BinaryPrimitives.ReadInt64BigEndian(fields);
            uint compressedSize = BinaryPrimitives.ReadUInt32BigEndian(fields[8..]);
            uint uncompressedSize = BinaryPrimitives.ReadUInt32BigEndian(fields[12..]);
            var flags = (ArchiveFlags)BinaryPrimitives.ReadUInt32BigEndian(fields[16..]);
            long headerEnd = source.Position - offset;
            if (version >= 7)
            {
                headerEnd = (headerEnd + 15) & ~15L;
            }

            if (size < headerEnd
                || size > streamLength - offset
                || compressedSize == 0
                || uncompressedSize == 0
                || compressedSize > size - headerEnd)
            {
                return false;
            }

            bool blocksInfoAtEnd = (flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
            long dataStart = blocksInfoAtEnd ? headerEnd : headerEnd + compressedSize;
            long dataEnd = blocksInfoAtEnd ? size - compressedSize : size;
            if ((flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
            {
                dataStart = (dataStart + 15) & ~15L;
            }

            return dataStart <= dataEnd;
        }

        private static bool TryReadLegacyBundleHeaderSize(
            Stream source,
            long offset,
            uint version,
            long streamLength,
            out long size)
        {
            size = 0;
            if (version is < 1 or > 5)
            {
                return false;
            }

            if (version >= 4)
            {
                if (source.Position + 20 > streamLength)
                {
                    return false;
                }
                source.Position += 20; // 16-byte hash + 4-byte crc
            }

            Span<byte> headerFields = stackalloc byte[16];
            if (source.ReadAtLeast(headerFields, headerFields.Length, throwOnEndOfStream: false) != headerFields.Length)
            {
                return false;
            }

            uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(headerFields[4..]);
            int levelCount = BinaryPrimitives.ReadInt32BigEndian(headerFields[12..]);
            if (levelCount <= 0 || (long)levelCount * 8 > streamLength - source.Position)
            {
                return false;
            }

            uint lastCompressedSize = 0;
            Span<byte> levelPair = stackalloc byte[8];
            for (int i = 0; i < levelCount; i++)
            {
                if (source.ReadAtLeast(levelPair, levelPair.Length, throwOnEndOfStream: false) != levelPair.Length)
                {
                    return false;
                }
                if (i == levelCount - 1)
                {
                    lastCompressedSize = BinaryPrimitives.ReadUInt32BigEndian(levelPair);
                }
            }

            uint completeFileSize = 0;
            if (version >= 2)
            {
                Span<byte> completeBytes = stackalloc byte[4];
                if (source.ReadAtLeast(completeBytes, 4, throwOnEndOfStream: false) != 4)
                {
                    return false;
                }
                completeFileSize = BinaryPrimitives.ReadUInt32BigEndian(completeBytes);
            }

            if (version >= 3)
            {
                Span<byte> fileInfoBytes = stackalloc byte[4];
                if (source.ReadAtLeast(fileInfoBytes, 4, throwOnEndOfStream: false) != 4)
                {
                    return false;
                }
            }

            long minHeaderEnd = source.Position - offset;
            if (headerSize < minHeaderEnd || headerSize > streamLength - offset)
            {
                return false;
            }

            long declaredSize = version >= 2 && completeFileSize >= headerSize
                ? completeFileSize
                : (long)headerSize + lastCompressedSize;

            if (declaredSize < headerSize || declaredSize > streamLength - offset)
            {
                return false;
            }

            size = declaredSize;
            return true;
        }

        private static bool SkipNullTerminatedString(Stream source)
        {
            Span<byte> buffer = stackalloc byte[256];
            int remaining = 32767;
            while (remaining > 0)
            {
                int read = source.Read(buffer[..Math.Min(remaining, buffer.Length)]);
                if (read == 0)
                {
                    break;
                }

                int terminator = buffer[..read].IndexOf((byte)0);
                if (terminator >= 0)
                {
                    source.Position -= read - terminator - 1;
                    return true;
                }

                remaining -= read;
            }

            return false;
        }
    }
}
