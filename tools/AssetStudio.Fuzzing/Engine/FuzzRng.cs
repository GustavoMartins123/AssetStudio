using System;

namespace AssetStudio.Fuzzing.Engine
{
    /// <summary>
    /// Deterministic xorshift64* PRNG. Identical seeds always reproduce identical mutation sequences,
    /// which is what makes campaign seeds and artifact metadata replayable.
    /// </summary>
    public sealed class FuzzRng
    {
        private ulong state;

        public FuzzRng(ulong seed)
        {
            state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
            // Warm up so nearby seeds diverge quickly.
            for (int i = 0; i < 4; i++)
            {
                NextUInt64();
            }
        }

        public ulong NextUInt64()
        {
            ulong x = state;
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            state = x;
            return x * 0x2545F4914F6CDD1DUL;
        }

        public uint NextUInt32() => (uint)(NextUInt64() >> 32);

        /// <summary>Uniform integer in [0, maxExclusive).</summary>
        public int Next(int maxExclusive) => maxExclusive <= 1 ? 0 : (int)(NextUInt64() % (ulong)maxExclusive);

        /// <summary>Uniform integer in [minInclusive, maxExclusive).</summary>
        public int Next(int minInclusive, int maxExclusive) =>
            maxExclusive <= minInclusive ? minInclusive : minInclusive + (int)(NextUInt64() % (ulong)(maxExclusive - minInclusive));

        public bool Chance(int percent) => Next(100) < percent;

        public bool NextBool() => (NextUInt64() & 1UL) != 0;

        public void NextBytes(Span<byte> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = (byte)(NextUInt64() >> 56);
            }
        }

        public T Pick<T>(T[] items) => items[Next(items.Length)];

        /// <summary>Derives an independent child seed (used for per-iteration replay seeds).</summary>
        public ulong Fork() => NextUInt64() ^ 0xA5A5_5A5A_C3C3_3C3CUL;
    }
}
