using System;
using System.IO;
using SevenZip.Compression.LZMA;


namespace AssetStudio
{
    public static class SevenZipHelper
    {
        /// <summary>
        /// Upper bound on how many bytes an LZMA stream can decode to per compressed byte. The cheapest possible symbol
        /// (a saturated rep0 match of 273 bytes, ~14 binary decisions at the minimum probability cost) yields roughly
        /// 7.3k output bytes per input byte, so 16384 is a safe ceiling that no valid stream can exceed.
        /// </summary>
        private const long MaxLzmaExpansionRatio = 16384;

        private static byte[] PrepareEffectiveProperties(byte[] properties, long decompressedSize, long compressedSize)
        {
            var dictionarySize = BitConverter.ToUInt32(properties, 1);
            // The decoder allocates its whole window up front. Never size it beyond what this stream can actually
            // produce: neither the declared output size nor what the compressed payload could possibly expand to
            // (otherwise a 100-byte input declaring a 2 GiB dictionary and output allocates 2 GiB).
            long producible = Math.Min(decompressedSize, Math.Max(0L, compressedSize) * MaxLzmaExpansionRatio);
            uint cappedDict = (uint)Math.Min(dictionarySize, Math.Max(producible, 4096L));
            if (cappedDict < dictionarySize)
            {
                var effective = (byte[])properties.Clone();
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(effective.AsSpan(1, 4), cappedDict);
                return effective;
            }

            return properties;
        }

        public static MemoryStream StreamDecompress(MemoryStream inStream)
        {
            var decoder = new Decoder();

            inStream.Seek(0, SeekOrigin.Begin);
            
            var properties = new byte[5];
            if (inStream.Read(properties, 0, 5) != 5)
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
            var effectiveProperties = PrepareEffectiveProperties(properties, outSize, compressedSize);
            try
            {
                decoder.SetDecoderProperties(effectiveProperties);
            }
            catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
            {
                throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
            }

            // Do not trust the header blindly for the up-front allocation; the stream grows if needed.
            var initialCapacity = (int)Math.Min(outSize, Math.Max(compressedSize * 8, 1L << 20));
            var newOutStream = new MemoryStream(initialCapacity);
            try
            {
                decoder.Code(inStream, newOutStream, compressedSize, outSize, null);
            }
            catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
            {
                newOutStream.Dispose();
                throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
            }

            newOutStream.Position = 0;
            return newOutStream;
        }

        public static void StreamDecompress(Stream compressedStream, Stream decompressedStream, long compressedSize, long decompressedSize)
        {
            if (compressedSize < 5 || decompressedSize < 0)
            {
                throw new InvalidDataException($"Invalid LZMA block sizes (compressed {compressedSize}, uncompressed {decompressedSize}).");
            }
            var basePosition = compressedStream.Position;
            if (compressedStream.CanSeek)
            {
                long available = Math.Max(0L, compressedStream.Length - basePosition);
                if (compressedSize > available)
                {
                    throw new EndOfStreamException($"Unexpected end of LZMA block stream: expected {compressedSize} bytes, only {available} bytes remain.");
                }
            }
            var decoder = new Decoder();
            var properties = new byte[5];
            if (compressedStream.Read(properties, 0, 5) != 5)
                throw new EndOfStreamException("input .lzma is too short");
            var effectiveProperties = PrepareEffectiveProperties(properties, decompressedSize, compressedSize - 5);
            try
            {
                decoder.SetDecoderProperties(effectiveProperties);
            }
            catch (Exception ex) when (ex is SevenZip.InvalidParamException or SevenZip.DataErrorException)
            {
                throw new InvalidDataException($"Invalid LZMA decoder properties: {ex.Message}", ex);
            }
            long outStart = decompressedStream.CanSeek ? decompressedStream.Position : 0;
            using (var boundedInput = new BoundedReadStream(compressedStream, compressedSize - 5))
            {
                try
                {
                    decoder.Code(boundedInput, decompressedStream, compressedSize - 5, decompressedSize, null);
                }
                catch (Exception ex) when (ex is SevenZip.DataErrorException or SevenZip.InvalidParamException)
                {
                    throw new InvalidDataException($"LZMA decompression failed: {ex.Message}", ex);
                }
            }
            if (decompressedStream.CanSeek && decompressedStream.Position - outStart != decompressedSize)
            {
                throw new InvalidDataException($"LZMA decompression wrote {decompressedStream.Position - outStart} bytes, expected {decompressedSize} bytes.");
            }
            compressedStream.Position = basePosition + compressedSize;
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
