#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using K4os.Compression.LZ4;

namespace AssetStudio.Editing;

public static partial class UnityFsBundleRepacker
{
    private readonly record struct PlannedChunk(int SourceIndex, int Size, StorageBlockFlags Flags);
    private readonly record struct WrittenBlock(uint UncompressedSize, uint CompressedSize, ushort Flags, long Offset);

    // Project the original block boundaries through the directory mutations. A resized entry changes
    // its last block, not the chunking or Streamed flags of the following resource files.
    private static IEnumerable<PlannedChunk> PlanChunks(
        IReadOnlyList<BundleFile.StorageBlock> original, List<PayloadSegment> segments, int chunkSize)
    {
        int segmentIndex = 0;
        long segmentStart = 0;
        long originalBoundary = 0;
        long written = 0;
        for (int i = 0; i <= original.Count; i++)
        {
            bool added = i == original.Count;
            StorageBlockFlags flags = 0;
            if (!added)
            {
                originalBoundary = checked(originalBoundary + original[i].uncompressedSize);
                flags = original[i].flags & StorageBlockFlags.Streamed;
            }

            long end = segmentStart;
            while (segmentIndex < segments.Count)
            {
                var segment = segments[segmentIndex];
                long segmentEnd = checked(segment.SourceOffset + segment.OriginalLength);
                if (!added && segment.OriginalLength > 0 && originalBoundary <= segmentEnd)
                {
                    long inside = originalBoundary == segmentEnd
                        ? segment.Length
                        : Math.Clamp(originalBoundary - segment.SourceOffset, 0, segment.Length);
                    end = checked(segmentStart + inside);
                    break;
                }
                segmentStart = checked(segmentStart + segment.Length);
                end = segmentStart;
                segmentIndex++;
            }

            while (written < end)
            {
                int length = (int)Math.Min(chunkSize, end - written);
                yield return new PlannedChunk(i, length, flags);
                written += length;
            }
        }
    }

    private const long MaxLzmaBlockSize = 256L * 1024 * 1024;

    private static void StreamPayloadToCompressedBlocks(
        BundleFile bundle, List<PayloadSegment> segments, Stream destination, UnityFsCompressionMode compression,
        int chunkSize, List<WrittenBlock> blocks, SevenZip.CRC uncompressedCrc, IncrementalHash uncompressedMd5,
        Dictionary<string, string> expectedNodeSha256, CancellationToken cancellationToken)
    {
        if (compression == UnityFsCompressionMode.Lzma)
        {
            StreamPayloadToLzmaBlocks(
                bundle,
                segments,
                destination,
                blocks,
                uncompressedCrc,
                uncompressedMd5,
                expectedNodeSha256,
                cancellationToken);
            return;
        }

        var layout = bundle.EditLayout!;
        var sourcePayload = bundle.BlocksStream!;
        var original = bundle.StorageBlocks;
        using var chunks = PlanChunks(original, segments, chunkSize).GetEnumerator();
        using var zstdEncoder = compression == UnityFsCompressionMode.Zstd
            ? new ZstandardEncoder(quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2)
            : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        byte[]? encoded = null;
        int buffered = 0;
        int nextGap = 0;

        try
        {
            if (compression != UnityFsCompressionMode.None)
                encoded = ArrayPool<byte>.Shared.Rent(GetMaxCompressedBlockSize(chunkSize, compression));

            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var hasher = segment.NodePath == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var mutation = segment.Mutation?.OpenReadStream();
                if (segment.Kind == PayloadSegmentKind.SourceRange)
                    sourcePayload.Position = segment.SourceOffset;

                long remaining = segment.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (buffered == 0 && !chunks.MoveNext())
                        throw new InvalidDataException("The UnityFS block plan ended before its payload.");
                    var chunk = chunks.Current;
                    int count = (int)Math.Min(chunk.Size - buffered, remaining);
                    if (segment.Kind == PayloadSegmentKind.ZeroPad)
                        buffer.AsSpan(buffered, count).Clear();
                    else
                    {
                        Stream input = segment.Kind == PayloadSegmentKind.Mutation ? mutation! : sourcePayload;
                        count = input.Read(buffer, buffered, count);
                        if (count <= 0)
                            throw new EndOfStreamException($"Unexpected end of UnityFS payload ({remaining} bytes remaining).");
                    }

                    hasher?.AppendData(buffer, buffered, count);
                    buffered += count;
                    remaining -= count;
                    if (buffered == chunk.Size)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        uncompressedCrc.Update(buffer.AsSpan(0, buffered));
                        uncompressedMd5.AppendData(buffer, 0, buffered);
                        if (layout.ExplicitOffsets)
                        {
                            while (nextGap <= chunk.SourceIndex && nextGap < original.Count)
                                layout.CopyGap(nextGap++, destination, cancellationToken);
                            AlignStorage(destination);
                        }

                        long offset = destination.Position;
                        ReadOnlySpan<byte> bytes = buffer.AsSpan(0, buffered);
                        if (encoded != null)
                            bytes = encoded.AsSpan(0, EncodeBlock(bytes, encoded, compression, zstdEncoder));
                        destination.Write(bytes);
                        blocks.Add(new WrittenBlock((uint)buffered, (uint)bytes.Length,
                            (ushort)((ushort)compression | (ushort)chunk.Flags), offset));
                        buffered = 0;
                    }
                }

                if (segment.NodePath != null)
                    expectedNodeSha256[segment.NodePath] = Convert.ToHexStringLower(hasher!.GetHashAndReset());
            }

            if (buffered != 0 || chunks.MoveNext())
                throw new InvalidDataException("The UnityFS payload ended before its block plan.");
            if (layout.ExplicitOffsets)
            {
                while (nextGap <= original.Count)
                    layout.CopyGap(nextGap++, destination, cancellationToken);
                AlignStorage(destination);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (encoded != null)
                ArrayPool<byte>.Shared.Return(encoded);
        }
    }

    private static void AlignStorage(Stream destination)
    {
        int count = UnityFsEditLayout.Padding16(destination.Position);
        if (count == 0)
            return;
        Span<byte> padding = stackalloc byte[count];
        padding.Clear();
        destination.Write(padding);
    }

    private static int GetMaxCompressedBlockSize(int uncompressedSize, UnityFsCompressionMode mode) => mode switch
    {
        UnityFsCompressionMode.Lz4 or UnityFsCompressionMode.Lz4HC => LZ4Codec.MaximumOutputSize(uncompressedSize),
        UnityFsCompressionMode.Zstd => checked((int)ZstandardEncoder.GetMaxCompressedLength(uncompressedSize)),
        _ => uncompressedSize
    };

    private static int EncodeBlock(ReadOnlySpan<byte> source, Span<byte> destination, UnityFsCompressionMode mode, ZstandardEncoder? zstdEncoder) =>
        mode == UnityFsCompressionMode.Zstd
            ? EncodeZstd(source, destination, zstdEncoder)
            : EncodeLz4(source, destination, mode);

    private static int EncodeLz4(ReadOnlySpan<byte> source, Span<byte> destination, UnityFsCompressionMode mode)
    {
        var level = mode == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
        int count = LZ4Codec.Encode(source, destination, level);
        if (count <= 0)
            throw new InvalidDataException($"Failed to encode a UnityFS {mode} block of {source.Length} bytes.");
        return count;
    }

    private static int EncodeZstd(ReadOnlySpan<byte> source, Span<byte> destination, ZstandardEncoder? encoder)
    {
        if (encoder != null)
        {
            encoder.Reset();
            encoder.SetSourceLength(source.Length);
            OperationStatus status = encoder.Compress(source, destination, out int consumed, out int written, isFinalBlock: true);
            if (status != OperationStatus.Done || consumed != source.Length || written <= 0)
                throw new InvalidDataException($"Failed to encode a UnityFS Zstd block of {source.Length} bytes (status={status}).");
            return written;
        }

        if (!ZstandardEncoder.TryCompress(source, destination, out int compressedLength, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2)
            || compressedLength <= 0)
            throw new InvalidDataException($"Failed to encode a UnityFS Zstd block of {source.Length} bytes.");
        return compressedLength;
    }

    private static void StreamPayloadToLzmaBlocks(
        BundleFile bundle,
        List<PayloadSegment> segments,
        Stream destination,
        List<WrittenBlock> blocks,
        SevenZip.CRC uncompressedCrc,
        IncrementalHash uncompressedMd5,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
    {
        var layout = bundle.EditLayout!;
        var sourcePayload = bundle.BlocksStream!;
        var original = bundle.StorageBlocks;

        long totalPayloadSize = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            totalPayloadSize = checked(totalPayloadSize + segments[i].Length);
        }

        int nextGap = 0;
        using var payloadStream = new SegmentPayloadReadStream(
            sourcePayload,
            segments,
            uncompressedCrc,
            uncompressedMd5,
            expectedNodeSha256,
            cancellationToken);

        long remaining = totalPayloadSize;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long blockUncompressed = Math.Min(remaining, MaxLzmaBlockSize);
            if (layout.ExplicitOffsets)
            {
                if (blocks.Count == 0 && nextGap < original.Count)
                {
                    layout.CopyGap(nextGap++, destination, cancellationToken);
                }
                AlignStorage(destination);
            }

            long blockOffset = destination.Position;
            long compressedBytes = SevenZipHelper.StreamCompress(
                payloadStream,
                destination,
                inSize: blockUncompressed,
                dictionarySize: SevenZipHelper.DefaultDictionarySize,
                cancellationToken: cancellationToken);

            if (compressedBytes <= 0 || compressedBytes > uint.MaxValue)
            {
                throw new OverflowException($"Compressed UnityFS LZMA storage block size {compressedBytes} exceeds 32-bit block table limits.");
            }

            blocks.Add(new WrittenBlock(
                checked((uint)blockUncompressed),
                checked((uint)compressedBytes),
                (ushort)((ushort)UnityFsCompressionMode.Lzma | (ushort)StorageBlockFlags.Streamed),
                blockOffset));

            remaining -= blockUncompressed;
        }

        payloadStream.FinishAndVerify();

        if (layout.ExplicitOffsets)
        {
            while (nextGap <= original.Count)
            {
                layout.CopyGap(nextGap++, destination, cancellationToken);
            }
            AlignStorage(destination);
        }
    }

    private sealed class SegmentPayloadReadStream : Stream
    {
        private readonly Stream _sourcePayload;
        private readonly List<PayloadSegment> _segments;
        private readonly SevenZip.CRC _uncompressedCrc;
        private readonly IncrementalHash _uncompressedMd5;
        private readonly Dictionary<string, string> _expectedNodeSha256;
        private readonly CancellationToken _cancellationToken;

        private int _segmentIndex;
        private long _segmentRemaining;
        private long _sourceCursor;
        private Stream? _activeMutationStream;
        private IncrementalHash? _activeSegmentHasher;
        private string? _activeNodePath;

        public SegmentPayloadReadStream(
            Stream sourcePayload,
            List<PayloadSegment> segments,
            SevenZip.CRC uncompressedCrc,
            IncrementalHash uncompressedMd5,
            Dictionary<string, string> expectedNodeSha256,
            CancellationToken cancellationToken)
        {
            _sourcePayload = sourcePayload;
            _segments = segments;
            _uncompressedCrc = uncompressedCrc;
            _uncompressedMd5 = uncompressedMd5;
            _expectedNodeSha256 = expectedNodeSha256;
            _cancellationToken = cancellationToken;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
            {
                return 0;
            }

            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();

                if (_segmentRemaining == 0)
                {
                    FinalizeActiveSegment();
                    if (!TryAdvanceToNextSegment())
                    {
                        return 0;
                    }
                }

                var segment = _segments[_segmentIndex - 1];
                int toRead = (int)Math.Min(count, _segmentRemaining);
                int read;
                if (segment.Kind == PayloadSegmentKind.ZeroPad)
                {
                    buffer.AsSpan(offset, toRead).Clear();
                    read = toRead;
                }
                else if (segment.Kind == PayloadSegmentKind.Mutation)
                {
                    read = _activeMutationStream!.Read(buffer, offset, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS mutation payload ({_segmentRemaining} bytes remaining).");
                    }
                }
                else
                {
                    if (_sourcePayload.Position != _sourceCursor)
                    {
                        _sourcePayload.Position = _sourceCursor;
                    }
                    read = _sourcePayload.Read(buffer, offset, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS source payload ({_segmentRemaining} bytes remaining).");
                    }
                    _sourceCursor += read;
                }

                _activeSegmentHasher?.AppendData(buffer, offset, read);
                _uncompressedCrc.Update(buffer.AsSpan(offset, read));
                _uncompressedMd5.AppendData(buffer, offset, read);
                _segmentRemaining -= read;

                if (_segmentRemaining == 0)
                {
                    FinalizeActiveSegment();
                }

                return read;
            }
        }

        private bool TryAdvanceToNextSegment()
        {
            while (_segmentIndex < _segments.Count)
            {
                var seg = _segments[_segmentIndex++];
                if (seg.Length == 0)
                {
                    if (seg.NodePath != null)
                    {
                        _expectedNodeSha256[seg.NodePath] = Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty));
                    }
                    continue;
                }

                _segmentRemaining = seg.Length;
                _activeNodePath = seg.NodePath;
                _activeSegmentHasher = seg.NodePath == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                if (seg.Kind == PayloadSegmentKind.Mutation)
                {
                    _activeMutationStream = seg.Mutation!.OpenReadStream();
                }
                else if (seg.Kind == PayloadSegmentKind.SourceRange)
                {
                    _sourceCursor = seg.SourceOffset;
                    _sourcePayload.Position = _sourceCursor;
                }
                return true;
            }

            return false;
        }

        private void FinalizeActiveSegment()
        {
            if (_activeSegmentHasher != null)
            {
                _expectedNodeSha256[_activeNodePath!] = Convert.ToHexStringLower(_activeSegmentHasher.GetHashAndReset());
                _activeSegmentHasher.Dispose();
                _activeSegmentHasher = null;
            }
            _activeNodePath = null;
            if (_activeMutationStream != null)
            {
                _activeMutationStream.Dispose();
                _activeMutationStream = null;
            }
        }

        public void FinishAndVerify()
        {
            FinalizeActiveSegment();
            if (TryAdvanceToNextSegment())
            {
                throw new InvalidDataException("UnityFS LZMA compression did not consume all payload segments.");
            }
            if (_segmentRemaining != 0)
            {
                throw new InvalidDataException("UnityFS LZMA compression left unread payload bytes.");
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _activeSegmentHasher?.Dispose();
                _activeSegmentHasher = null;
                _activeMutationStream?.Dispose();
                _activeMutationStream = null;
            }
            base.Dispose(disposing);
        }
    }
}
