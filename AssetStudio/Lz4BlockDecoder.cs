using System;

namespace AssetStudio
{
    /// <summary>
    /// Growable, zero-cap raw LZ4 block decoder. Allocates a small initial output buffer and grows
    /// lazily only as LZ4 tokens actually emit literals and matches, so a corrupt header claiming
    /// gigabytes of decompressed output never triggers an up-front multi-gigabyte allocation while
    /// valid LZ4 blocks of any size and expansion ratio decode byte-identically to standard LZ4.
    /// </summary>
    public static class Lz4BlockDecoder
    {
        private const int MinInitialCapacity = 4 * 1024;
        private const int MaxInitialCapacity = 1024 * 1024;

        public static bool TryDecodeExact(
            byte[] source,
            int sourceOffset,
            int sourceLength,
            long expectedDecompressedSize,
            out byte[] decompressed)
        {
            if (source == null
                || sourceOffset < 0
                || sourceLength < 0
                || sourceOffset > source.Length - sourceLength)
            {
                decompressed = Array.Empty<byte>();
                return false;
            }

            return TryDecodeExact(source.AsSpan(sourceOffset, sourceLength), expectedDecompressedSize, out decompressed);
        }

        public static bool TryDecodeExact(
            ReadOnlySpan<byte> source,
            long expectedDecompressedSize,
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
                byte token = source[srcPos++];

                // 1. Literal length
                long literalLength = token >> 4;
                if (literalLength == 15)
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

                // 2. Copy literals
                if (literalLength > srcEnd - srcPos)
                {
                    return false;
                }
                if (literalLength > expectedDecompressedSize - outPos)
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

                // Final sequence contains literals only (no offset/match).
                if (srcPos >= srcEnd)
                {
                    break;
                }

                // 3. Match offset (2-byte little-endian)
                if (srcEnd - srcPos < 2)
                {
                    return false;
                }
                int matchOffset = source[srcPos] | (source[srcPos + 1] << 8);
                srcPos += 2;
                if (matchOffset == 0 || matchOffset > outPos)
                {
                    return false;
                }

                // 4. Match length (4 + nibble + optional extension bytes)
                long matchLength = (token & 0x0F) + 4L;
                if ((token & 0x0F) == 15)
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

                int matchLen = (int)matchLength;
                int matchSrc = outPos - matchOffset;
                if (matchOffset >= matchLen)
                {
                    output.AsSpan(matchSrc, matchLen).CopyTo(output.AsSpan(outPos, matchLen));
                }
                else if (matchOffset == 1)
                {
                    output.AsSpan(outPos, matchLen).Fill(output[matchSrc]);
                }
                else
                {
                    // Overlapping periodic match (1 < matchOffset < matchLen): seed one period, then double.
                    output.AsSpan(matchSrc, matchOffset).CopyTo(output.AsSpan(outPos, matchOffset));
                    int copied = matchOffset;
                    while (copied < matchLen)
                    {
                        int chunk = Math.Min(copied, matchLen - copied);
                        output.AsSpan(outPos, chunk).CopyTo(output.AsSpan(outPos + copied, chunk));
                        copied += chunk;
                    }
                }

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
