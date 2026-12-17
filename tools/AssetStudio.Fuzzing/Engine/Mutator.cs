using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace AssetStudio.Fuzzing.Engine
{
    /// <summary>Per-target hints that make the generic mutator structure-aware.</summary>
    public sealed class MutationHints
    {
        /// <summary>Bytes at the start of the input (magic + selector header) that header-preserving mutations avoid.</summary>
        public int ProtectedPrefix { get; init; }
        /// <summary>Integer fields of the format are mostly big-endian (UnityFS headers, SerializedFile headers).</summary>
        public bool PreferBigEndian { get; init; }
        /// <summary>Upper bound on generated input size.</summary>
        public int MaxInputBytes { get; init; } = 1 << 20;
        /// <summary>Format tokens (magics, type names, keys) used by dictionary mutations.</summary>
        public IReadOnlyList<byte[]> Dictionary { get; init; } = Array.Empty<byte[]>();
    }

    /// <summary>
    /// Structure-aware byte mutator: bit/byte/arith/interesting-value mutations, length/count boundary flips,
    /// endianness flips, chunk delete/insert/duplicate/overwrite, nested depth bombs, dictionary tokens,
    /// splicing between corpus entries and stacked havoc rounds. Every decision comes from <see cref="FuzzRng"/>
    /// so a (seed, input) pair always reproduces the same mutant.
    /// </summary>
    public sealed class Mutator
    {
        private static readonly int[] Interesting32 =
        {
            0, 1, -1, 2, 4, 8, 16, 32, 64, 127, 128, 255, 256, 512, 1000, 1024, 4096, 32767, 32768, 65535, 65536,
            100_000, 0x00FF_FFFF, 0x0100_0000, 0x1000_0000, 0x4000_0000, 0x7FFF_0000, 0x7FFF_FFF0, int.MaxValue - 1,
            int.MaxValue, int.MinValue, unchecked((int)0x8000_0001u), unchecked((int)0xFFFF_FFF0u), -2, -128, -129, -32768
        };

        private static readonly long[] Interesting64 =
        {
            0, 1, -1, 0x7FFF_FFFFL, 0x8000_0000L, 0xFFFF_FFFFL, 0x1_0000_0000L, long.MaxValue, long.MinValue,
            0x7FFF_FFFF_0000_0000L, unchecked((long)0xFFFF_FFFF_FFFF_FFF0UL)
        };

        private static readonly byte[] Interesting8 = { 0, 1, 2, 0x10, 0x20, 0x3F, 0x40, 0x7E, 0x7F, 0x80, 0x81, 0xC0, 0xFE, 0xFF };

        private readonly FuzzRng rng;

        public Mutator(FuzzRng rng)
        {
            this.rng = rng;
        }

        public delegate byte[] SpliceProvider();

        public byte[] Mutate(byte[] input, MutationHints hints, SpliceProvider? splice, out string description)
        {
            var buffer = new List<byte>(input);
            if (buffer.Count == 0)
            {
                buffer.AddRange(new byte[rng.Next(1, 64)]);
            }

            bool headerPreserving = hints.ProtectedPrefix > 0 && buffer.Count > hints.ProtectedPrefix && rng.Chance(85);
            int floor = headerPreserving ? hints.ProtectedPrefix : 0;
            int rounds = rng.Chance(30) ? rng.Next(2, 12) : 1; // havoc stacking
            var applied = new List<string>(rounds);

            for (int r = 0; r < rounds; r++)
            {
                applied.Add(ApplyOne(buffer, hints, floor, splice));
                if (buffer.Count == 0)
                {
                    buffer.Add(0);
                }
                if (buffer.Count > hints.MaxInputBytes)
                {
                    buffer.RemoveRange(hints.MaxInputBytes, buffer.Count - hints.MaxInputBytes);
                }
            }

            description = string.Join("+", applied);
            return buffer.ToArray();
        }

        private string ApplyOne(List<byte> b, MutationHints hints, int floor, SpliceProvider? splice)
        {
            int strategy = rng.Next(20);
            int count = b.Count;
            int lo = Math.Min(floor, Math.Max(0, count - 1));
            switch (strategy)
            {
                case 0:
                case 1:
                    {
                        int pos = rng.Next(lo, count);
                        b[pos] ^= (byte)(1 << rng.Next(8));
                        return "bitflip";
                    }
                case 2:
                    {
                        int pos = rng.Next(lo, count);
                        b[pos] = (byte)rng.Next(256);
                        return "byte";
                    }
                case 3:
                    {
                        int pos = rng.Next(lo, count);
                        b[pos] = rng.Pick(Interesting8);
                        return "int8";
                    }
                case 4:
                    {
                        if (count - lo < 2) goto case 2;
                        int pos = rng.Next(lo, count - 1);
                        short v = (short)rng.Pick(Interesting32);
                        Span<byte> tmp = stackalloc byte[2];
                        if (BigEndian(hints)) BinaryPrimitives.WriteInt16BigEndian(tmp, v); else BinaryPrimitives.WriteInt16LittleEndian(tmp, v);
                        b[pos] = tmp[0];
                        b[pos + 1] = tmp[1];
                        return "int16";
                    }
                case 5:
                case 6:
                    {
                        if (count - lo < 4) goto case 2;
                        int pos = rng.Next(lo, count - 3);
                        WriteInt32(b, pos, rng.Pick(Interesting32), BigEndian(hints));
                        return "int32";
                    }
                case 7:
                    {
                        if (count - lo < 8) goto case 5;
                        int pos = rng.Next(lo, count - 7);
                        long v = rng.Pick(Interesting64);
                        Span<byte> tmp = stackalloc byte[8];
                        if (BigEndian(hints)) BinaryPrimitives.WriteInt64BigEndian(tmp, v); else BinaryPrimitives.WriteInt64LittleEndian(tmp, v);
                        for (int i = 0; i < 8; i++) b[pos + i] = tmp[i];
                        return "int64";
                    }
                case 8:
                    {
                        if (count - lo < 4) goto case 2;
                        int pos = rng.Next(lo, count - 3);
                        bool be = BigEndian(hints);
                        int v = ReadInt32(b, pos, be);
                        int delta = rng.Next(1, 36) * (rng.NextBool() ? 1 : -1);
                        WriteInt32(b, pos, unchecked(v + delta), be);
                        return "arith32";
                    }
                case 9:
                    return LengthBoundaryFlip(b, lo, hints) ? "lenflip" : ApplyOne(b, hints, floor, splice);
                case 10:
                    {
                        // Endianness flip: byte-swap an aligned 2/4/8 byte word.
                        int width = rng.Pick(new[] { 2, 4, 4, 8 });
                        if (count - lo < width) goto case 2;
                        int pos = rng.Next(lo, count - width + 1);
                        pos -= pos % width;
                        if (pos < lo) pos = lo;
                        if (pos + width > count) goto case 2;
                        b.Reverse(pos, width);
                        return "endianflip" + width;
                    }
                case 11:
                    {
                        if (count - lo < 2) goto case 2;
                        int pos = rng.Next(lo, count);
                        int len = Math.Min(count - pos, ChunkLength(count));
                        b.RemoveRange(pos, Math.Max(1, len));
                        return "delete";
                    }
                case 12:
                    {
                        int pos = rng.Next(lo, count + 1);
                        int len = ChunkLength(count);
                        var chunk = new byte[len];
                        if (rng.NextBool()) rng.NextBytes(chunk); else Array.Fill(chunk, rng.Pick(Interesting8));
                        b.InsertRange(pos, chunk);
                        return "insert";
                    }
                case 13:
                    {
                        // Duplicate a chunk to another position (structure repetition).
                        int src = rng.Next(lo, count);
                        int len = Math.Min(count - src, ChunkLength(count));
                        var chunk = b.GetRange(src, Math.Max(1, len));
                        b.InsertRange(rng.Next(lo, b.Count + 1), chunk);
                        return "duplicate";
                    }
                case 14:
                    {
                        // Overwrite a chunk with bytes copied from elsewhere in the same input.
                        int src = rng.Next(0, count);
                        int dst = rng.Next(lo, count);
                        int len = Math.Min(Math.Min(count - src, count - dst), ChunkLength(count));
                        var chunk = b.GetRange(src, Math.Max(0, len));
                        for (int i = 0; i < chunk.Count; i++) b[dst + i] = chunk[i];
                        return "overwrite";
                    }
                case 15:
                    {
                        // Nested depth bomb: replicate one region many times in place (deep trees, nested arrays, recursive containers).
                        int src = rng.Next(lo, count);
                        int len = Math.Min(count - src, rng.Next(1, 48));
                        var chunk = b.GetRange(src, Math.Max(1, len));
                        int copies = rng.Pick(new[] { 2, 4, 16, 64, 256 });
                        long budget = Math.Max(0, hints.MaxInputBytes - count);
                        copies = (int)Math.Min(copies, budget / Math.Max(1, chunk.Count));
                        var bomb = new List<byte>(chunk.Count * Math.Max(copies, 1));
                        for (int i = 0; i < copies; i++) bomb.AddRange(chunk);
                        b.InsertRange(src, bomb);
                        return "depthbomb";
                    }
                case 16:
                    {
                        if (hints.Dictionary.Count == 0) goto case 2;
                        var token = hints.Dictionary[rng.Next(hints.Dictionary.Count)];
                        int pos = rng.Next(lo, count + 1);
                        if (rng.NextBool() && pos + token.Length <= count)
                        {
                            for (int i = 0; i < token.Length; i++) b[pos + i] = token[i];
                            return "dict-overwrite";
                        }
                        b.InsertRange(pos, token);
                        return "dict-insert";
                    }
                case 17:
                    {
                        var other = splice?.Invoke();
                        if (other == null || other.Length == 0) goto case 13;
                        int cut = rng.Next(lo, count);
                        int otherCut = rng.Next(0, other.Length);
                        b.RemoveRange(cut, count - cut);
                        for (int i = otherCut; i < other.Length && b.Count < hints.MaxInputBytes; i++) b.Add(other[i]);
                        return "splice";
                    }
                case 18:
                    {
                        if (count - lo < 2) goto case 2;
                        int newLen = rng.Next(Math.Max(lo, 1), count);
                        b.RemoveRange(newLen, count - newLen);
                        return "truncate";
                    }
                default:
                    {
                        // Zero / 0xFF burst.
                        int pos = rng.Next(lo, count);
                        int len = Math.Min(count - pos, rng.Next(1, 32));
                        byte fill = rng.NextBool() ? (byte)0 : (byte)0xFF;
                        for (int i = 0; i < len; i++) b[pos + i] = fill;
                        return "burst";
                    }
            }
        }

        private bool BigEndian(MutationHints hints) => hints.PreferBigEndian ? !rng.Chance(25) : rng.Chance(25);

        private int ChunkLength(int count) => rng.Chance(70) ? rng.Next(1, 17) : rng.Next(1, Math.Max(2, count / 4 + 1));

        /// <summary>
        /// Finds 32-bit words that look like lengths/counts/offsets (small positive values bounded by the input size,
        /// in either endianness) and replaces one with an off-by-one or boundary value.
        /// </summary>
        private bool LengthBoundaryFlip(List<byte> b, int lo, MutationHints hints)
        {
            int count = b.Count;
            if (count - lo < 4)
            {
                return false;
            }

            Span<int> candidates = stackalloc int[64];
            int found = 0;
            int start = rng.Next(lo, count - 3);
            for (int step = 0; step < count - lo - 3 && found < candidates.Length; step++)
            {
                int pos = lo + (start - lo + step) % (count - lo - 3);
                int le = ReadInt32(b, pos, bigEndian: false);
                int be = ReadInt32(b, pos, bigEndian: true);
                if ((le > 0 && le <= count * 4) || (be > 0 && be <= count * 4))
                {
                    candidates[found++] = pos;
                }
            }

            if (found == 0)
            {
                return false;
            }

            int target = candidates[rng.Next(found)];
            bool useBe = ReadInt32(b, target, true) is > 0 and var bev && bev <= count * 4 && (hints.PreferBigEndian || ReadInt32(b, target, false) <= 0 || ReadInt32(b, target, false) > count * 4);
            int value = ReadInt32(b, target, useBe);
            int replacement = rng.Next(12) switch
            {
                0 => 0,
                1 => -1,
                2 => value - 1,
                3 => value + 1,
                4 => unchecked(value * 2),
                5 => count,
                6 => count + 1,
                7 => int.MaxValue,
                8 => int.MinValue,
                9 => unchecked((int)0xFFFF_FFF0u),
                10 => 0x4000_0000,
                _ => unchecked(value + (1 << rng.Next(31)))
            };
            WriteInt32(b, target, replacement, useBe);
            return true;
        }

        private static int ReadInt32(List<byte> b, int pos, bool bigEndian)
        {
            return bigEndian
                ? (b[pos] << 24) | (b[pos + 1] << 16) | (b[pos + 2] << 8) | b[pos + 3]
                : b[pos] | (b[pos + 1] << 8) | (b[pos + 2] << 16) | (b[pos + 3] << 24);
        }

        private static void WriteInt32(List<byte> b, int pos, int value, bool bigEndian)
        {
            if (bigEndian)
            {
                b[pos] = (byte)(value >> 24);
                b[pos + 1] = (byte)(value >> 16);
                b[pos + 2] = (byte)(value >> 8);
                b[pos + 3] = (byte)value;
            }
            else
            {
                b[pos] = (byte)value;
                b[pos + 1] = (byte)(value >> 8);
                b[pos + 2] = (byte)(value >> 16);
                b[pos + 3] = (byte)(value >> 24);
            }
        }
    }
}
