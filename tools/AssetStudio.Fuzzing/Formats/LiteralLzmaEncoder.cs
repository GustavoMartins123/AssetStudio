using System;
using System.Buffers.Binary;
using System.IO;

namespace AssetStudio.Fuzzing.Formats
{
    /// <summary>
    /// Tiny LZMA ("alone"/raw-properties) encoder emitting only literals. Output is a valid LZMA stream that the
    /// bundled SevenZip decoder accepts, which is all the seed builders need for UnityWeb and LZMA UnityFS blocks.
    /// </summary>
    public sealed class LiteralLzmaEncoder
    {
        private readonly Stream output;
        private readonly ushort[] isMatch = NewProbs(12 << 4);
        private readonly ushort[] literals = NewProbs(0x300 << 3);
        private ulong low;
        private uint range = 0xFFFFFFFF;
        private long cacheSize = 1;
        private byte cache;
        private int state;
        private byte prevByte;
        private long position;

        private LiteralLzmaEncoder(Stream output)
        {
            this.output = output;
        }

        /// <summary>5-byte properties + raw range-coded data (UnityFS LZMA block layout).</summary>
        public static byte[] CompressRaw(ReadOnlySpan<byte> input, int dictionarySize = 1 << 16)
        {
            using var ms = new MemoryStream();
            WriteProperties(ms, dictionarySize);
            var encoder = new LiteralLzmaEncoder(ms);
            encoder.Encode(input);
            return ms.ToArray();
        }

        /// <summary>5-byte properties + int64 uncompressed size + data (.lzma alone layout used by UnityWeb).</summary>
        public static byte[] CompressAlone(ReadOnlySpan<byte> input, int dictionarySize = 1 << 16)
        {
            using var ms = new MemoryStream();
            WriteProperties(ms, dictionarySize);
            Span<byte> size = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(size, input.Length);
            ms.Write(size);
            var encoder = new LiteralLzmaEncoder(ms);
            encoder.Encode(input);
            return ms.ToArray();
        }

        private static void WriteProperties(Stream s, int dictionarySize)
        {
            s.WriteByte((2 * 5 + 0) * 9 + 3); // lc=3, lp=0, pb=2
            Span<byte> dict = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(dict, dictionarySize);
            s.Write(dict);
        }

        private void Encode(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                EncodeLiteral(data[i]);
            }
            for (int i = 0; i < 5; i++)
            {
                ShiftLow();
            }
        }

        private void EncodeLiteral(byte value)
        {
            int posState = (int)(position & 3);
            EncodeBit(isMatch, (state << 4) + posState, 0);
            int baseIndex = 0x300 * (prevByte >> 5);
            int context = 1;
            for (int i = 7; i >= 0; i--)
            {
                int bit = (value >> i) & 1;
                EncodeBit(literals, baseIndex + context, bit);
                context = (context << 1) | bit;
            }
            state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
            prevByte = value;
            position++;
        }

        private void EncodeBit(ushort[] probs, int index, int bit)
        {
            uint prob = probs[index];
            uint bound = (range >> 11) * prob;
            if (bit == 0)
            {
                range = bound;
                probs[index] = (ushort)(prob + ((2048 - prob) >> 5));
            }
            else
            {
                low += bound;
                range -= bound;
                probs[index] = (ushort)(prob - (prob >> 5));
            }
            while (range < (1u << 24))
            {
                range <<= 8;
                ShiftLow();
            }
        }

        private void ShiftLow()
        {
            if ((uint)low < 0xFF000000u || (uint)(low >> 32) == 1)
            {
                byte carry = (byte)(low >> 32);
                byte pending = cache;
                do
                {
                    output.WriteByte((byte)(pending + carry));
                    pending = 0xFF;
                }
                while (--cacheSize != 0);
                cache = (byte)((uint)low >> 24);
            }
            cacheSize++;
            low = (uint)low << 8;
        }

        private static ushort[] NewProbs(int count)
        {
            var p = new ushort[count];
            Array.Fill(p, (ushort)1024);
            return p;
        }
    }
}
