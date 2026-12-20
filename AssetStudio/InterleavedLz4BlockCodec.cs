#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    /// <summary>
    /// Token and match-offset bit layouts for raw LZ4 block variants.
    /// </summary>
    public enum Lz4VariantTokenLayout
    {
        /// <summary>Standard LZ4: high nibble = literals, low nibble = match, little-endian u16 offset.</summary>
        Standard = 0,

        /// <summary>
        /// Interleaved-nibble big-endian-offset LZ4: literal nibble collapses bits (5,4,1,0) from <c>token &amp; 0x33</c>,
        /// match nibble collapses bits (7,6,3,2) from <c>(token &amp; 0xCC) &gt;&gt; 2</c>, match distance is big-endian u16.
        /// </summary>
        InterleavedBigEndian = 1,

        /// <summary>
        /// Swapped-nibble big-endian-offset LZ4: low nibble = literals, high nibble = match, big-endian u16 offset.
        /// </summary>
        SwappedNibbleBigEndian = 2
    }

    /// <summary>
    /// Clean-room, zero-cap raw LZ4 variant block codec supporting interleaved-nibble and
    /// swapped-nibble big-endian-offset LZ4 streams. Provides both a zero-allocation
    /// <see cref="ReadOnlySpan{T}"/> to <see cref="Span{T}"/> fast path and a growable
    /// streaming path that resists corrupt headers claiming excessive uncompressed sizes.
    /// </summary>
    public sealed class InterleavedLz4BlockCodec : IStreamingBlockCompressionProvider
    {
        public const int DefaultCodecId = 5;
        private const int MinInitialCapacity = 4 * 1024;
        private const int MaxInitialCapacity = 1024 * 1024;

        public static InterleavedLz4BlockCodec Instance { get; } = new(DefaultCodecId, Lz4VariantTokenLayout.InterleavedBigEndian);

        public static InterleavedLz4BlockCodec SwappedNibbleInstance { get; } = new(DefaultCodecId, Lz4VariantTokenLayout.SwappedNibbleBigEndian);

        private readonly int _codecId;
        private readonly Lz4VariantTokenLayout _layout;

        public InterleavedLz4BlockCodec(
            int codecId = DefaultCodecId,
            Lz4VariantTokenLayout layout = Lz4VariantTokenLayout.InterleavedBigEndian)
        {
            if (codecId < 0 || codecId > (int)StorageBlockFlags.CompressionTypeMask)
            {
                throw new ArgumentOutOfRangeException(nameof(codecId), codecId, "Codec ID must fit within the 6-bit block compression mask (0..63).");
            }

            _codecId = codecId;
            _layout = layout;
        }

        public int CodecId => _codecId;
        public Lz4VariantTokenLayout Layout => _layout;

        public string Name => _layout switch
        {
            Lz4VariantTokenLayout.InterleavedBigEndian => "Interleaved-LZ4",
            Lz4VariantTokenLayout.SwappedNibbleBigEndian => "SwappedNibble-BE-LZ4",
            _ => "Standard-LZ4"
        };

        public bool IsAvailable => true;
        public string? UnavailableDiagnostic => null;

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
            => codecId == _codecId;

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            if (codecId != _codecId)
            {
                throw new IOException($"{Name} codec cannot handle codec id {codecId} (expected {_codecId}).");
            }

            if (!TryDecodeInto(compressed, destination, _layout, out int written))
            {
                throw new IOException($"{Name} decompression error: malformed block or length mismatch (expected {destination.Length} bytes, wrote {written}).");
            }

            return written;
        }

        public void DecompressToStream(ReadOnlySpan<byte> compressed, Stream destination, long expectedUncompressedSize, int codecId)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (codecId != _codecId)
            {
                throw new IOException($"{Name} codec cannot handle codec id {codecId} (expected {_codecId}).");
            }

            if (expectedUncompressedSize < 0)
            {
                throw new IOException($"Invalid expected {Name} uncompressed size {expectedUncompressedSize}.");
            }

            if (expectedUncompressedSize == 0)
            {
                if (!compressed.IsEmpty && !(compressed.Length == 1 && compressed[0] == 0))
                {
                    throw new IOException($"Invalid non-empty {Name} payload for zero-length block.");
                }
                return;
            }

            if (!TryDecodeExact(compressed, expectedUncompressedSize, _layout, out byte[] decoded))
            {
                throw new IOException($"{Name} decompression error: malformed block or output size did not match expected {expectedUncompressedSize} bytes.");
            }

            destination.Write(decoded, 0, decoded.Length);
        }

        /// <summary>
        /// Zero-allocation fast-path decoder writing directly into a caller-provided destination span.
        /// Returns <c>true</c> only when the entire stream decodes cleanly without out-of-bounds access.
        /// </summary>
        public static bool TryDecodeInto(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            Lz4VariantTokenLayout layout,
            out int bytesWritten)
        {
            bytesWritten = 0;
            if (source.IsEmpty)
            {
                return destination.IsEmpty;
            }

            if (destination.IsEmpty)
            {
                return source.Length == 1 && source[0] == 0;
            }

            int srcPos = 0;
            int srcEnd = source.Length;
            int outPos = 0;
            int dstEnd = destination.Length;

            while (srcPos < srcEnd)
            {
                DecodeToken(source[srcPos++], layout, out int literalLength, out int matchToken);

                if (literalLength == 15)
                {
                    if (!ReadExtendedLength(source, ref srcPos, srcEnd, dstEnd - outPos, ref literalLength))
                    {
                        bytesWritten = outPos;
                        return false;
                    }
                }

                if (literalLength > srcEnd - srcPos || literalLength > dstEnd - outPos)
                {
                    bytesWritten = outPos;
                    return false;
                }

                if (literalLength > 0)
                {
                    source.Slice(srcPos, literalLength).CopyTo(destination.Slice(outPos, literalLength));
                    srcPos += literalLength;
                    outPos += literalLength;
                }

                if (srcPos >= srcEnd)
                {
                    break;
                }

                if (srcEnd - srcPos < 2)
                {
                    bytesWritten = outPos;
                    return false;
                }

                int matchOffset = ReadMatchOffset(source, ref srcPos, layout);
                if (matchOffset == 0 || matchOffset > outPos)
                {
                    bytesWritten = outPos;
                    return false;
                }

                int matchLength = matchToken;
                if (matchLength == 15)
                {
                    if (!ReadExtendedLength(source, ref srcPos, srcEnd, dstEnd - outPos - 4, ref matchLength))
                    {
                        bytesWritten = outPos;
                        return false;
                    }
                }

                if (matchLength > int.MaxValue - 4)
                {
                    bytesWritten = outPos;
                    return false;
                }

                matchLength += 4;
                if (matchLength > dstEnd - outPos)
                {
                    bytesWritten = outPos;
                    return false;
                }

                CopyMatch(destination, outPos, matchOffset, matchLength);
                outPos += matchLength;
            }

            bytesWritten = outPos;
            return outPos == dstEnd;
        }

        /// <summary>
        /// Growable, zero-cap decoder modeled on <see cref="Lz4BlockDecoder"/>.
        /// Allocates a bounded initial buffer and grows lazily as valid sequences emit bytes,
        /// so malformed headers declaring huge uncompressed sizes fail closed without OOM.
        /// </summary>
        public static bool TryDecodeExact(
            ReadOnlySpan<byte> source,
            long expectedDecompressedSize,
            Lz4VariantTokenLayout layout,
            out byte[] decompressed)
        {
            decompressed = Array.Empty<byte>();
            if (expectedDecompressedSize < 0)
            {
                return false;
            }

            if (source.IsEmpty)
            {
                return expectedDecompressedSize == 0;
            }

            if (expectedDecompressedSize == 0)
            {
                return source.Length == 1 && source[0] == 0;
            }

            long initialHint = Math.Max((long)source.Length * 4L, MinInitialCapacity);
            if (initialHint > MaxInitialCapacity)
            {
                initialHint = MaxInitialCapacity;
            }
            if (initialHint > expectedDecompressedSize)
            {
                initialHint = expectedDecompressedSize;
            }
            if (initialHint > Array.MaxLength)
            {
                initialHint = Array.MaxLength;
            }

            var output = new byte[(int)initialHint];
            int srcPos = 0;
            int srcEnd = source.Length;
            int outPos = 0;

            while (srcPos < srcEnd)
            {
                DecodeToken(source[srcPos++], layout, out int litNibble, out int matchNibble);

                long literalLength = litNibble;
                if (litNibble == 15)
                {
                    while (true)
                    {
                        if (srcPos >= srcEnd)
                        {
                            return false;
                        }
                        byte extra = source[srcPos++];
                        literalLength += extra;
                        if (extra != 255)
                        {
                            break;
                        }
                        if (literalLength > srcEnd - srcPos)
                        {
                            return false;
                        }
                    }
                }

                if (literalLength > srcEnd - srcPos || literalLength > expectedDecompressedSize - outPos)
                {
                    return false;
                }

                if (literalLength > 0)
                {
                    long nextOutPos = outPos + literalLength;
                    if (!EnsureCapacity(ref output, outPos, nextOutPos, expectedDecompressedSize))
                    {
                        return false;
                    }
                    source.Slice(srcPos, (int)literalLength).CopyTo(output.AsSpan(outPos, (int)literalLength));
                    srcPos += (int)literalLength;
                    outPos = (int)nextOutPos;
                }

                if (srcPos >= srcEnd)
                {
                    break;
                }

                if (srcEnd - srcPos < 2)
                {
                    return false;
                }

                int matchOffset = ReadMatchOffset(source, ref srcPos, layout);
                if (matchOffset == 0 || matchOffset > outPos)
                {
                    return false;
                }

                long matchLength = matchNibble + 4L;
                if (matchNibble == 15)
                {
                    while (true)
                    {
                        if (srcPos >= srcEnd)
                        {
                            return false;
                        }
                        byte extra = source[srcPos++];
                        matchLength += extra;
                        if (extra != 255)
                        {
                            break;
                        }
                        if (matchLength > expectedDecompressedSize - outPos)
                        {
                            return false;
                        }
                    }
                }

                if (matchLength > expectedDecompressedSize - outPos)
                {
                    return false;
                }

                long matchEnd = outPos + matchLength;
                if (!EnsureCapacity(ref output, outPos, matchEnd, expectedDecompressedSize))
                {
                    return false;
                }

                CopyMatch(output, outPos, matchOffset, (int)matchLength);
                outPos = (int)matchEnd;
            }

            if (outPos != expectedDecompressedSize)
            {
                return false;
            }

            if (output.Length == outPos)
            {
                decompressed = output;
            }
            else
            {
                var exact = new byte[outPos];
                Buffer.BlockCopy(output, 0, exact, 0, outPos);
                decompressed = exact;
            }

            return true;
        }

        /// <summary>
        /// Clean-room LZ4 variant encoder used for deterministic round-trip compression and testing.
        /// Encodes literals, back-references (including overlapping periodic matches), and standard
        /// +255 extended lengths using the requested token and offset layout.
        /// </summary>
        public static byte[] Compress(ReadOnlySpan<byte> input, Lz4VariantTokenLayout layout)
        {
            if (input.IsEmpty)
            {
                return Array.Empty<byte>();
            }

            const int HashBits = 12;
            const int HashSize = 1 << HashBits;
            const int MinMatch = 4;
            const int MaxDistance = 65535;
            const int LastLiterals = 5;

            int[] hashTable = new int[HashSize];
            Array.Fill(hashTable, -1);

            using var ms = new MemoryStream(Math.Max(16, input.Length));
            int anchor = 0;
            int pos = 0;
            int limit = input.Length - LastLiterals;

            while (pos < limit)
            {
                uint seq = (uint)(input[pos]
                    | (input[pos + 1] << 8)
                    | (input[pos + 2] << 16)
                    | (input[pos + 3] << 24));
                int h = (int)((seq * 2654435761u) >> (32 - HashBits));
                int candidate = hashTable[h];
                hashTable[h] = pos;

                if (candidate >= 0
                    && pos - candidate <= MaxDistance
                    && input[candidate] == input[pos]
                    && input[candidate + 1] == input[pos + 1]
                    && input[candidate + 2] == input[pos + 2]
                    && input[candidate + 3] == input[pos + 3])
                {
                    int matchLen = MinMatch;
                    int maxMatch = input.Length - pos;
                    while (matchLen < maxMatch && input[candidate + matchLen] == input[pos + matchLen])
                    {
                        matchLen++;
                    }

                    int litLen = pos - anchor;
                    int matchExtra = matchLen - MinMatch;
                    int litNibble = Math.Min(litLen, 15);
                    int matchNibble = Math.Min(matchExtra, 15);

                    ms.WriteByte(EncodeToken(litNibble, matchNibble, layout));
                    WriteExtendedLength(ms, litLen - 15);
                    if (litLen > 0)
                    {
                        ms.Write(input.Slice(anchor, litLen));
                    }

                    int distance = pos - candidate;
                    WriteMatchOffset(ms, distance, layout);
                    WriteExtendedLength(ms, matchExtra - 15);

                    pos += matchLen;
                    anchor = pos;
                }
                else
                {
                    pos++;
                }
            }

            int tailLit = input.Length - anchor;
            if (tailLit > 0 || ms.Length == 0)
            {
                int litNibble = Math.Min(tailLit, 15);
                ms.WriteByte(EncodeToken(litNibble, 0, layout));
                WriteExtendedLength(ms, tailLit - 15);
                if (tailLit > 0)
                {
                    ms.Write(input.Slice(anchor, tailLit));
                }
            }

            return ms.ToArray();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void DecodeToken(byte token, Lz4VariantTokenLayout layout, out int literalLength, out int matchLength)
        {
            switch (layout)
            {
                case Lz4VariantTokenLayout.InterleavedBigEndian:
                    {
                        int litRaw = token & 0x33;
                        int matchRaw = (token & 0xCC) >> 2;
                        literalLength = (litRaw & 3) | (litRaw >> 2);
                        matchLength = (matchRaw & 3) | (matchRaw >> 2);
                        break;
                    }
                case Lz4VariantTokenLayout.SwappedNibbleBigEndian:
                    literalLength = token & 0x0F;
                    matchLength = (token >> 4) & 0x0F;
                    break;
                default:
                    literalLength = (token >> 4) & 0x0F;
                    matchLength = token & 0x0F;
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static byte EncodeToken(int literalNibble, int matchNibble, Lz4VariantTokenLayout layout)
        {
            int lit = literalNibble & 0x0F;
            int match = matchNibble & 0x0F;
            return layout switch
            {
                Lz4VariantTokenLayout.InterleavedBigEndian => (byte)(((match & 0x0C) << 4) | ((lit & 0x0C) << 2) | ((match & 0x03) << 2) | (lit & 0x03)),
                Lz4VariantTokenLayout.SwappedNibbleBigEndian => (byte)((match << 4) | lit),
                _ => (byte)((lit << 4) | match)
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadMatchOffset(ReadOnlySpan<byte> source, ref int srcPos, Lz4VariantTokenLayout layout)
        {
            int offset = layout == Lz4VariantTokenLayout.Standard
                ? source[srcPos] | (source[srcPos + 1] << 8)
                : (source[srcPos] << 8) | source[srcPos + 1];
            srcPos += 2;
            return offset;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteMatchOffset(Stream destination, int distance, Lz4VariantTokenLayout layout)
        {
            if (layout == Lz4VariantTokenLayout.Standard)
            {
                destination.WriteByte((byte)(distance & 0xFF));
                destination.WriteByte((byte)((distance >> 8) & 0xFF));
            }
            else
            {
                destination.WriteByte((byte)((distance >> 8) & 0xFF));
                destination.WriteByte((byte)(distance & 0xFF));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteExtendedLength(Stream destination, int remainder)
        {
            if (remainder < 0)
            {
                return;
            }

            while (remainder >= 255)
            {
                destination.WriteByte(255);
                remainder -= 255;
            }

            destination.WriteByte((byte)remainder);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadExtendedLength(
            ReadOnlySpan<byte> source,
            ref int srcPos,
            int srcEnd,
            int maxRemaining,
            ref int length)
        {
            if (maxRemaining < 0)
            {
                return false;
            }

            while (true)
            {
                if (srcPos >= srcEnd)
                {
                    return false;
                }

                byte extra = source[srcPos++];
                if (extra > maxRemaining - length)
                {
                    return false;
                }

                length += extra;
                if (extra != 255)
                {
                    return true;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyMatch(Span<byte> destination, int outPos, int matchOffset, int matchLength)
        {
            int matchSrc = outPos - matchOffset;
            if (matchOffset >= matchLength)
            {
                destination.Slice(matchSrc, matchLength).CopyTo(destination.Slice(outPos, matchLength));
            }
            else if (matchOffset == 1)
            {
                destination.Slice(outPos, matchLength).Fill(destination[matchSrc]);
            }
            else
            {
                destination.Slice(matchSrc, matchOffset).CopyTo(destination.Slice(outPos, matchOffset));
                int copied = matchOffset;
                while (copied < matchLength)
                {
                    int chunk = Math.Min(copied, matchLength - copied);
                    destination.Slice(outPos, chunk).CopyTo(destination.Slice(outPos + copied, chunk));
                    copied += chunk;
                }
            }
        }

        private static bool EnsureCapacity(ref byte[] buffer, int validLength, long requiredLength, long maxExpectedLength)
        {
            if (requiredLength <= buffer.Length)
            {
                return true;
            }
            if (requiredLength > Array.MaxLength)
            {
                return false;
            }

            long maxCap = Math.Min(maxExpectedLength, Array.MaxLength);
            long newSize = buffer.Length == 0 ? MinInitialCapacity : (long)buffer.Length * 2L;
            if (newSize < requiredLength)
            {
                newSize = requiredLength;
            }
            if (newSize > maxCap)
            {
                newSize = maxCap;
            }
            if (newSize < requiredLength)
            {
                return false;
            }

            var grown = new byte[(int)newSize];
            if (validLength > 0)
            {
                Buffer.BlockCopy(buffer, 0, grown, 0, validLength);
            }
            buffer = grown;
            return true;
        }
    }
}
