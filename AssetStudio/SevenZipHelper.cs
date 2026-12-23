#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Threading;
using SevenZip.Compression.LZMA;


namespace AssetStudio
{
    public static class SevenZipHelper
    {
        public const int DefaultDictionarySize = 1 << 21;
        private const int MinDictionarySize = 1 << 12;
        private const int MaxDictionarySize = 1 << 27;

        private static readonly int MaxPooledDecoders = Math.Max(4, Environment.ProcessorCount * 2);
        private static readonly ConcurrentBag<Decoder> DecoderPool = new();
        private static int s_pooledDecoderCount;

        internal static void TrimDecoderPool()
        {
            while (DecoderPool.TryTake(out var decoder))
            {
                Interlocked.Decrement(ref s_pooledDecoderCount);
                try
                {
                    decoder.Dispose();
                }
                catch
                {
                }
            }
        }

        private static Decoder RentDecoder()
        {
            if (DecoderPool.TryTake(out var decoder))
            {
                Interlocked.Decrement(ref s_pooledDecoderCount);
                return decoder;
            }

            return new Decoder(BigArrayPool<byte>.Shared);
        }

        private static void ReturnDecoder(Decoder decoder)
        {
            if (Interlocked.Increment(ref s_pooledDecoderCount) <= MaxPooledDecoders)
            {
                try
                {
                    decoder.ResetForPool();
                    DecoderPool.Add(decoder);
                    return;
                }
                catch
                {
                    Interlocked.Decrement(ref s_pooledDecoderCount);
                    decoder.Dispose();
                    return;
                }
            }

            Interlocked.Decrement(ref s_pooledDecoderCount);
            decoder.Dispose();
        }

        internal static void DecompressBlock(
            byte[] compressedBuffer,
            int compressedOffset,
            int compressedSize,
            byte[] destinationBuffer,
            int destinationOffset,
            int decompressedSize)
        {
            ArgumentNullException.ThrowIfNull(compressedBuffer);
            ArgumentNullException.ThrowIfNull(destinationBuffer);
            if ((uint)compressedOffset > (uint)compressedBuffer.Length || compressedSize < 0 || compressedSize > compressedBuffer.Length - compressedOffset)
            {
                throw new ArgumentOutOfRangeException(nameof(compressedSize));
            }
            if ((uint)destinationOffset > (uint)destinationBuffer.Length || decompressedSize < 0 || decompressedSize > destinationBuffer.Length - destinationOffset)
            {
                throw new ArgumentOutOfRangeException(nameof(decompressedSize));
            }
            if (compressedSize < 5)
            {
                throw new InvalidDataException($"Invalid LZMA block sizes (compressed {compressedSize}, uncompressed {decompressedSize}).");
            }

            var decoder = RentDecoder();
            try
            {
                try
                {
                    decoder.SetDecoderProperties(compressedBuffer.AsSpan(compressedOffset, 5));
                }
                catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
                {
                    throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
                }

                int written;
                try
                {
                    written = decoder.Code(
                        compressedBuffer,
                        compressedOffset + 5,
                        compressedSize - 5,
                        destinationBuffer,
                        destinationOffset,
                        decompressedSize);
                }
                catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
                {
                    throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
                }

                if (written != decompressedSize)
                {
                    throw new InvalidDataException($"LZMA decompression wrote {written} bytes, expected {decompressedSize} bytes.");
                }
            }
            finally
            {
                ReturnDecoder(decoder);
            }
        }

        public static long StreamCompress(
            Stream inStream,
            Stream outStream,
            long inSize = -1,
            int dictionarySize = DefaultDictionarySize,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(inStream);
            ArgumentNullException.ThrowIfNull(outStream);
            if (inSize < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(inSize), "Input size must be -1 (unknown) or non-negative.");
            }
            if (dictionarySize < MinDictionarySize || dictionarySize > MaxDictionarySize)
            {
                throw new ArgumentOutOfRangeException(nameof(dictionarySize), $"Dictionary size must be between {MinDictionarySize} and {MaxDictionarySize} bytes.");
            }
            cancellationToken.ThrowIfCancellationRequested();

            long sizeHint = inSize >= 0
                ? inSize
                : (inStream.CanSeek ? Math.Max(0L, inStream.Length - inStream.Position) : -1L);
            int effectiveDictionarySize = ResolveEffectiveDictionarySize(dictionarySize, sizeHint);
            bool writeEndMarker = inSize < 0;

            using var encoder = new Encoder(BigArrayPool<uint>.Shared);
            encoder.Configure(
                dictionarySize: effectiveDictionarySize,
                lc: 3,
                lp: 0,
                pb: 2,
                numFastBytes: 32,
                writeEndMarker: writeEndMarker);

            encoder.WriteCoderProperties(outStream);

            if (inSize >= 0)
            {
                using var boundedInput = new BoundedReadStream(inStream, inSize);
                encoder.Code(boundedInput, outStream, inSize, -1, null, cancellationToken);
                if (encoder.ProcessedInSize != inSize)
                {
                    throw new EndOfStreamException($"Unexpected end of input stream while compressing LZMA: read {encoder.ProcessedInSize} bytes, expected {inSize} bytes.");
                }
            }
            else
            {
                encoder.Code(inStream, outStream, -1, -1, null, cancellationToken);
            }

            return checked(5L + encoder.EncodedBytesWritten);
        }

        public static long StreamCompressAlone(
            Stream inStream,
            Stream outStream,
            long inSize,
            int dictionarySize = DefaultDictionarySize,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(inStream);
            ArgumentNullException.ThrowIfNull(outStream);
            if (inSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(inSize), "LZMA-alone format requires a non-negative uncompressed size.");
            }
            if (dictionarySize < MinDictionarySize || dictionarySize > MaxDictionarySize)
            {
                throw new ArgumentOutOfRangeException(nameof(dictionarySize), $"Dictionary size must be between {MinDictionarySize} and {MaxDictionarySize} bytes.");
            }
            cancellationToken.ThrowIfCancellationRequested();

            int effectiveDictionarySize = ResolveEffectiveDictionarySize(dictionarySize, inSize);

            using var encoder = new Encoder(BigArrayPool<uint>.Shared);
            encoder.Configure(
                dictionarySize: effectiveDictionarySize,
                lc: 3,
                lp: 0,
                pb: 2,
                numFastBytes: 32,
                writeEndMarker: false);

            encoder.WriteCoderProperties(outStream);

            Span<byte> sizeHeader = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(sizeHeader, inSize);
            outStream.Write(sizeHeader);

            using var boundedInput = new BoundedReadStream(inStream, inSize);
            encoder.Code(boundedInput, outStream, inSize, -1, null, cancellationToken);
            if (encoder.ProcessedInSize != inSize)
            {
                throw new EndOfStreamException($"Unexpected end of input stream while compressing LZMA-alone: read {encoder.ProcessedInSize} bytes, expected {inSize} bytes.");
            }

            return checked(13L + encoder.EncodedBytesWritten);
        }

        internal static long StreamDecompressAlone(
            Stream compressedStream,
            Stream decompressedStream,
            long compressedSize,
            long maxDecompressedBytes,
            long expectedUncompressedSize = -1,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(compressedStream);
            ArgumentNullException.ThrowIfNull(decompressedStream);
            if (compressedSize < 13)
            {
                throw new InvalidDataException($"Invalid LZMA-alone block size {compressedSize}.");
            }
            cancellationToken.ThrowIfCancellationRequested();

            long basePosition = compressedStream.CanSeek ? compressedStream.Position : 0;
            if (compressedStream.CanSeek)
            {
                long available = Math.Max(0L, compressedStream.Length - basePosition);
                if (compressedSize > available)
                {
                    throw new EndOfStreamException($"Unexpected end of LZMA-alone stream: expected {compressedSize} bytes, only {available} bytes remain.");
                }
            }

            Span<byte> properties = stackalloc byte[5];
            if (compressedStream.ReadAtLeast(properties, 5, throwOnEndOfStream: false) != 5)
            {
                throw new EndOfStreamException("Input LZMA-alone stream is too short for properties header.");
            }

            Span<byte> sizeBytes = stackalloc byte[8];
            if (compressedStream.ReadAtLeast(sizeBytes, 8, throwOnEndOfStream: false) != 8)
            {
                throw new EndOfStreamException("Input LZMA-alone stream is too short for uncompressed length header.");
            }

            long outSize = BinaryPrimitives.ReadInt64LittleEndian(sizeBytes);
            if (outSize < 0)
            {
                throw new InvalidDataException($"Invalid LZMA-alone uncompressed size {outSize}.");
            }
            if (outSize > maxDecompressedBytes)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Legacy bundle decompressed block size {outSize} exceeds configured limit of {maxDecompressedBytes} bytes.");
            }
            if (expectedUncompressedSize >= 0 && outSize != expectedUncompressedSize)
            {
                throw new InvalidDataException($"LZMA-alone uncompressed size {outSize} does not match expected size {expectedUncompressedSize}.");
            }

            var decoder = RentDecoder();
            try
            {
                try
                {
                    decoder.SetDecoderProperties(properties);
                }
                catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
                {
                    throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
                }

                long outStart = decompressedStream.CanSeek ? decompressedStream.Position : 0;
                try
                {
                    decoder.Code(compressedStream, decompressedStream, compressedSize - 13, outSize, null);
                }
                catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
                {
                    throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
                }

                if (decompressedStream.CanSeek && decompressedStream.Position - outStart != outSize)
                {
                    throw new InvalidDataException($"LZMA decompression wrote {decompressedStream.Position - outStart} bytes, expected {outSize} bytes.");
                }
            }
            finally
            {
                ReturnDecoder(decoder);
            }

            if (compressedStream.CanSeek)
            {
                compressedStream.Position = basePosition + compressedSize;
            }

            return outSize;
        }

        private static int ResolveEffectiveDictionarySize(int requestedDictionarySize, long sizeHint)
        {
            if (sizeHint < 0)
            {
                return requestedDictionarySize;
            }
            if (sizeHint <= MinDictionarySize)
            {
                return MinDictionarySize;
            }
            if (sizeHint >= requestedDictionarySize)
            {
                return requestedDictionarySize;
            }
            ulong rounded = BitOperations.RoundUpToPowerOf2((ulong)sizeHint);
            return (int)Math.Clamp(rounded, (ulong)MinDictionarySize, (ulong)requestedDictionarySize);
        }

        public static MemoryStream StreamDecompress(MemoryStream inStream)
        {
            inStream.Seek(0, SeekOrigin.Begin);

            Span<byte> properties = stackalloc byte[5];
            if (inStream.ReadAtLeast(properties, 5, throwOnEndOfStream: false) != 5)
                throw new EndOfStreamException("Input LZMA stream is too short for properties header.");
            long outSize = 0;
            for (var i = 0; i < 8; i++)
            {
                var v = inStream.ReadByte();
                if (v < 0)
                    throw new EndOfStreamException("Input LZMA stream is too short for uncompressed length header.");
                outSize |= ((long)(byte)v) << (8 * i);
            }
            if (outSize < 0 || outSize > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid LZMA uncompressed size {outSize}.");
            }
            var compressedSize = inStream.Length - inStream.Position;

            var decoder = RentDecoder();
            MemoryStream? newOutStream = null;
            try
            {
                try
                {
                    decoder.SetDecoderProperties(properties);
                }
                catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
                {
                    throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
                }

                // Do not trust the header blindly for the up-front allocation; both OutWindow and MemoryStream grow lazily on demand.
                var initialCapacity = (int)Math.Min(outSize, Math.Min(Math.Max(compressedSize * 4L, 4096L), 1L << 20));
                newOutStream = new MemoryStream(initialCapacity);
                try
                {
                    if (inStream.TryGetBuffer(out var seg) && seg.Array != null)
                    {
                        int inOffset = seg.Offset + (int)inStream.Position;
                        decoder.Code(seg.Array, inOffset, (int)compressedSize, newOutStream, outSize, null);
                        inStream.Position = inStream.Length;
                    }
                    else
                    {
                        decoder.Code(inStream, newOutStream, compressedSize, outSize, null);
                        inStream.Position = inStream.Length;
                    }
                }
                catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
                {
                    throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
                }

                if (newOutStream.Length != outSize)
                {
                    long actualLength = newOutStream.Length;
                    throw new InvalidDataException($"LZMA decompression wrote {actualLength} bytes, expected {outSize} bytes.");
                }

                newOutStream.Position = 0;
                var result = newOutStream;
                newOutStream = null;
                return result;
            }
            finally
            {
                newOutStream?.Dispose();
                ReturnDecoder(decoder);
            }
        }

        public static void StreamDecompress(Stream compressedStream, Stream decompressedStream, long compressedSize, long decompressedSize)
        {
            if (compressedSize < 5 || decompressedSize < 0)
            {
                throw new InvalidDataException($"Invalid LZMA block sizes (compressed {compressedSize}, uncompressed {decompressedSize}).");
            }
            var basePosition = compressedStream.CanSeek ? compressedStream.Position : 0;
            if (compressedStream.CanSeek)
            {
                long available = Math.Max(0L, compressedStream.Length - basePosition);
                if (compressedSize > available)
                {
                    throw new EndOfStreamException($"Unexpected end of LZMA block stream: expected {compressedSize} bytes, only {available} bytes remain.");
                }
            }
            Span<byte> properties = stackalloc byte[5];
            if (compressedStream.ReadAtLeast(properties, 5, throwOnEndOfStream: false) != 5)
                throw new EndOfStreamException("input .lzma is too short");

            var decoder = RentDecoder();
            try
            {
                try
                {
                    decoder.SetDecoderProperties(properties);
                }
                catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
                {
                    throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
                }
                long outStart = decompressedStream.CanSeek ? decompressedStream.Position : 0;
                try
                {
                    decoder.Code(compressedStream, decompressedStream, compressedSize - 5, decompressedSize, null);
                }
                catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
                {
                    throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
                }
                if (decompressedStream.CanSeek && decompressedStream.Position - outStart != decompressedSize)
                {
                    throw new InvalidDataException($"LZMA decompression wrote {decompressedStream.Position - outStart} bytes, expected {decompressedSize} bytes.");
                }
            }
            finally
            {
                ReturnDecoder(decoder);
            }
            if (compressedStream.CanSeek)
            {
                compressedStream.Position = basePosition + compressedSize;
            }
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream inner;
            private long remaining;

            public BoundedReadStream(Stream inner, long maxBytes)
            {
                this.inner = inner;
                remaining = Math.Max(0L, maxBytes);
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

            public override int ReadByte()
            {
                if (remaining <= 0)
                {
                    return -1;
                }
                int b = inner.ReadByte();
                if (b >= 0)
                {
                    remaining--;
                }
                return b;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (remaining <= 0 || count <= 0)
                {
                    return 0;
                }
                int toRead = (int)Math.Min(count, remaining);
                int read = inner.Read(buffer, offset, toRead);
                remaining -= read;
                return read;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
