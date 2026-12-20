#nullable enable
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AssetStudio
{
    /// <summary>
    /// Per-block in-place byte transform applied to compressed bundle storage blocks
    /// immediately before codec decompression. Implementations must be thread-safe
    /// and stateless with respect to concurrent block reads.
    /// </summary>
    public interface IBlockTransform
    {
        void TransformInPlace(Span<byte> blockData, int blockIndex);
    }

    /// <summary>
    /// Thread-safe, zero-allocation block cipher for scattered Output-Feedback (OFB) XOR
    /// transforms backed by a 10-round custom-S-Box AES-128 keystream generator.
    /// Because the OFB feedback depends only on the key, IV, S-Box, and feedback mask
    /// (never on ciphertext), the 256-byte keystream is precomputed once per profile and
    /// applied via lock-free SIMD / scatter-XOR with zero per-block heap allocations.
    /// </summary>
    public sealed class ScatterOfbBlockCipher : IBlockTransform
    {
        public const int KeystreamLength = 256;
        public const int DefaultStride = 16;
        private const int AesBlockSize = 16;
        private const int AesRounds = 10;

        private static ReadOnlySpan<byte> RoundConstants => new byte[]
        {
            0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36
        };

        private readonly byte[] _keystream;
        private readonly int _stride;

        public int Stride => _stride;
        public ReadOnlySpan<byte> Keystream => _keystream;

        /// <summary>
        /// Constructs a cipher by precomputing the static 256-byte OFB keystream from
        /// profile-supplied custom S-Box, 16-byte key, 16-byte IV, and 64-bit feedback mask.
        /// </summary>
        public ScatterOfbBlockCipher(
            ReadOnlySpan<byte> sBox256,
            ReadOnlySpan<byte> key16,
            ReadOnlySpan<byte> iv16,
            ulong feedbackXor64,
            int stride = DefaultStride)
        {
            ValidateParameters(sBox256, key16, iv16, stride);
            _stride = stride;
            _keystream = new byte[KeystreamLength];
            ComputeKeystream(sBox256, key16, iv16, feedbackXor64, _keystream);
        }

        /// <summary>
        /// Constructs a cipher directly from a precomputed 256-byte keystream.
        /// </summary>
        public ScatterOfbBlockCipher(ReadOnlySpan<byte> precomputedKeystream256, int stride = DefaultStride)
        {
            if (precomputedKeystream256.Length != KeystreamLength)
            {
                throw new ArgumentException($"Precomputed keystream must be exactly {KeystreamLength} bytes (got {precomputedKeystream256.Length}).", nameof(precomputedKeystream256));
            }
            if (stride <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stride), stride, "Scatter stride must be positive.");
            }

            _stride = stride;
            _keystream = new byte[KeystreamLength];
            precomputedKeystream256.CopyTo(_keystream);
        }

        /// <summary>
        /// Generates the static 256-byte custom-S-Box AES-128 OFB keystream into <paramref name="destination256"/>
        /// without heap allocations.
        /// </summary>
        public static void ComputeKeystream(
            ReadOnlySpan<byte> sBox256,
            ReadOnlySpan<byte> key16,
            ReadOnlySpan<byte> iv16,
            ulong feedbackXor64,
            Span<byte> destination256)
        {
            if (sBox256.Length != 256)
            {
                throw new ArgumentException($"S-Box must be exactly 256 bytes (got {sBox256.Length}).", nameof(sBox256));
            }
            if (key16.Length != AesBlockSize)
            {
                throw new ArgumentException($"Key must be exactly {AesBlockSize} bytes (got {key16.Length}).", nameof(key16));
            }
            if (iv16.Length != AesBlockSize)
            {
                throw new ArgumentException($"IV must be exactly {AesBlockSize} bytes (got {iv16.Length}).", nameof(iv16));
            }
            if (destination256.Length < KeystreamLength)
            {
                throw new ArgumentException($"Destination span must be at least {KeystreamLength} bytes.", nameof(destination256));
            }

            Span<byte> roundKeys = stackalloc byte[(AesRounds + 1) * AesBlockSize];
            ExpandKey128(key16, sBox256, roundKeys);

            Span<byte> feedbackState = stackalloc byte[AesBlockSize];
            Span<byte> outputBlock = stackalloc byte[AesBlockSize];
            iv16.CopyTo(feedbackState);

            for (int block = 0; block < KeystreamLength / AesBlockSize; block++)
            {
                EncryptBlock128(feedbackState, roundKeys, sBox256, outputBlock);
                outputBlock.CopyTo(destination256.Slice(block * AesBlockSize, AesBlockSize));

                for (int j = 0; j < AesBlockSize; j++)
                {
                    byte maskByte = (byte)(feedbackXor64 >> ((j & 7) << 3));
                    byte mixed = (byte)(outputBlock[j] ^ (byte)(31 * j) ^ maskByte);
                    byte rotated = (byte)((mixed << 3) | (mixed >> 5));
                    feedbackState[j] = sBox256[rotated];
                }
            }
        }

        /// <summary>
        /// Applies the symmetric scatter-OFB XOR transform to <paramref name="buffer"/> in place.
        /// Buffers of length &lt;= 256 bytes are XORed contiguously using SIMD vectors; larger buffers
        /// scatter the 256 keystream bytes evenly across up to 256 stride-aligned chunks.
        /// </summary>
        public void TransformInPlace(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            ReadOnlySpan<byte> ks = _keystream;
            if (buffer.Length <= KeystreamLength)
            {
                XorContiguous(buffer, ks.Slice(0, buffer.Length));
                return;
            }

            int stride = _stride;
            int totalStrides = buffer.Length / stride;
            if (totalStrides <= 0)
            {
                return;
            }

            int strideCount = totalStrides < KeystreamLength ? totalStrides : KeystreamLength;
            int takePerStride = totalStrides > KeystreamLength ? 1 : KeystreamLength / totalStrides;
            if (takePerStride > stride)
            {
                takePerStride = stride;
            }

            if (takePerStride == 1)
            {
                ref byte dstRef = ref MemoryMarshal.GetReference(buffer);
                ref byte ksRef = ref MemoryMarshal.GetReference(ks);
                int offset = 0;
                for (int i = 0; i < strideCount; i++)
                {
                    Unsafe.Add(ref dstRef, offset) ^= Unsafe.Add(ref ksRef, i);
                    offset += stride;
                }
                return;
            }

            if (takePerStride == 16)
            {
                int dstOffset = 0;
                int ksOffset = 0;
                for (int i = 0; i < strideCount; i++)
                {
                    XorContiguous16(buffer.Slice(dstOffset, 16), ks.Slice(ksOffset, 16));
                    dstOffset += stride;
                    ksOffset += 16;
                }
                return;
            }

            int chunkDst = 0;
            int chunkKs = 0;
            for (int i = 0; i < strideCount; i++)
            {
                XorContiguous(buffer.Slice(chunkDst, takePerStride), ks.Slice(chunkKs, takePerStride));
                chunkDst += stride;
                chunkKs += takePerStride;
            }
        }

        void IBlockTransform.TransformInPlace(Span<byte> blockData, int blockIndex)
            => TransformInPlace(blockData);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void XorContiguous16(Span<byte> dst, ReadOnlySpan<byte> ks)
        {
            if (Vector128.IsHardwareAccelerated)
            {
                var vDst = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(dst));
                var vKs = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(ks));
                (vDst ^ vKs).StoreUnsafe(ref MemoryMarshal.GetReference(dst));
                return;
            }

            ref ulong dstU64 = ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(dst));
            ref ulong ksU64 = ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(ks));
            dstU64 ^= ksU64;
            Unsafe.Add(ref dstU64, 1) ^= Unsafe.Add(ref ksU64, 1);
        }

        private static void XorContiguous(Span<byte> dst, ReadOnlySpan<byte> ks)
        {
            int length = dst.Length;
            int i = 0;
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            ref byte ksRef = ref MemoryMarshal.GetReference(ks);

            if (Vector256.IsHardwareAccelerated && length >= Vector256<byte>.Count)
            {
                int limit = length - Vector256<byte>.Count;
                for (; i <= limit; i += Vector256<byte>.Count)
                {
                    var vDst = Vector256.LoadUnsafe(ref Unsafe.Add(ref dstRef, i));
                    var vKs = Vector256.LoadUnsafe(ref Unsafe.Add(ref ksRef, i));
                    (vDst ^ vKs).StoreUnsafe(ref Unsafe.Add(ref dstRef, i));
                }
            }

            if (Vector128.IsHardwareAccelerated && length - i >= Vector128<byte>.Count)
            {
                int limit = length - Vector128<byte>.Count;
                for (; i <= limit; i += Vector128<byte>.Count)
                {
                    var vDst = Vector128.LoadUnsafe(ref Unsafe.Add(ref dstRef, i));
                    var vKs = Vector128.LoadUnsafe(ref Unsafe.Add(ref ksRef, i));
                    (vDst ^ vKs).StoreUnsafe(ref Unsafe.Add(ref dstRef, i));
                }
            }

            while (length - i >= sizeof(ulong))
            {
                Unsafe.As<byte, ulong>(ref Unsafe.Add(ref dstRef, i)) ^=
                    Unsafe.As<byte, ulong>(ref Unsafe.Add(ref ksRef, i));
                i += sizeof(ulong);
            }

            for (; i < length; i++)
            {
                Unsafe.Add(ref dstRef, i) ^= Unsafe.Add(ref ksRef, i);
            }
        }

        private static void ValidateParameters(
            ReadOnlySpan<byte> sBox256,
            ReadOnlySpan<byte> key16,
            ReadOnlySpan<byte> iv16,
            int stride)
        {
            if (sBox256.Length != 256)
            {
                throw new ArgumentException($"S-Box must be exactly 256 bytes (got {sBox256.Length}).", nameof(sBox256));
            }
            if (key16.Length != AesBlockSize)
            {
                throw new ArgumentException($"Key must be exactly {AesBlockSize} bytes (got {key16.Length}).", nameof(key16));
            }
            if (iv16.Length != AesBlockSize)
            {
                throw new ArgumentException($"IV must be exactly {AesBlockSize} bytes (got {iv16.Length}).", nameof(iv16));
            }
            if (stride <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stride), stride, "Scatter stride must be positive.");
            }
        }

        private static void ExpandKey128(ReadOnlySpan<byte> key16, ReadOnlySpan<byte> sBox, Span<byte> roundKeys)
        {
            key16.CopyTo(roundKeys.Slice(0, AesBlockSize));
            ReadOnlySpan<byte> rcon = RoundConstants;

            for (int round = 1; round <= AesRounds; round++)
            {
                int prevWord = round * AesBlockSize - 4;
                int prevKey = (round - 1) * AesBlockSize;
                int dst = round * AesBlockSize;

                // RotWord + SubWord + Rcon on the previous 4-byte word.
                byte t0 = (byte)(sBox[roundKeys[prevWord + 1]] ^ rcon[round - 1]);
                byte t1 = sBox[roundKeys[prevWord + 2]];
                byte t2 = sBox[roundKeys[prevWord + 3]];
                byte t3 = sBox[roundKeys[prevWord]];

                roundKeys[dst + 0] = (byte)(roundKeys[prevKey + 0] ^ t0);
                roundKeys[dst + 1] = (byte)(roundKeys[prevKey + 1] ^ t1);
                roundKeys[dst + 2] = (byte)(roundKeys[prevKey + 2] ^ t2);
                roundKeys[dst + 3] = (byte)(roundKeys[prevKey + 3] ^ t3);

                for (int w = 4; w < AesBlockSize; w++)
                {
                    roundKeys[dst + w] = (byte)(roundKeys[prevKey + w] ^ roundKeys[dst + w - 4]);
                }
            }
        }

        private static void EncryptBlock128(
            ReadOnlySpan<byte> input16,
            ReadOnlySpan<byte> roundKeys,
            ReadOnlySpan<byte> sBox,
            Span<byte> output16)
        {
            Span<byte> s = stackalloc byte[AesBlockSize];
            for (int i = 0; i < AesBlockSize; i++)
            {
                s[i] = (byte)(input16[i] ^ roundKeys[i]);
            }

            for (int round = 1; round < AesRounds; round++)
            {
                for (int i = 0; i < AesBlockSize; i++)
                {
                    s[i] = sBox[s[i]];
                }

                ShiftRows(s);
                MixColumns(s);

                int rkBase = round * AesBlockSize;
                for (int i = 0; i < AesBlockSize; i++)
                {
                    s[i] ^= roundKeys[rkBase + i];
                }
            }

            for (int i = 0; i < AesBlockSize; i++)
            {
                s[i] = sBox[s[i]];
            }

            ShiftRows(s);

            int finalBase = AesRounds * AesBlockSize;
            for (int i = 0; i < AesBlockSize; i++)
            {
                output16[i] = (byte)(s[i] ^ roundKeys[finalBase + i]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ShiftRows(Span<byte> s)
        {
            // Column-major 4x4 state: byte index = col * 4 + row.
            byte t = s[1];
            s[1] = s[5];
            s[5] = s[9];
            s[9] = s[13];
            s[13] = t;

            byte t0 = s[2];
            byte t1 = s[6];
            s[2] = s[10];
            s[6] = s[14];
            s[10] = t0;
            s[14] = t1;

            t = s[15];
            s[15] = s[11];
            s[11] = s[7];
            s[7] = s[3];
            s[3] = t;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MixColumns(Span<byte> s)
        {
            for (int col = 0; col < 16; col += 4)
            {
                byte a0 = s[col];
                byte a1 = s[col + 1];
                byte a2 = s[col + 2];
                byte a3 = s[col + 3];
                byte parity = (byte)(a0 ^ a1 ^ a2 ^ a3);

                s[col] = (byte)(a0 ^ parity ^ XTime((byte)(a0 ^ a1)));
                s[col + 1] = (byte)(a1 ^ parity ^ XTime((byte)(a1 ^ a2)));
                s[col + 2] = (byte)(a2 ^ parity ^ XTime((byte)(a2 ^ a3)));
                s[col + 3] = (byte)(a3 ^ parity ^ XTime((byte)(a3 ^ a0)));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte XTime(byte value)
        {
            int shifted = value << 1;
            return (byte)((value & 0x80) != 0 ? (shifted ^ 0x1B) : shifted);
        }
    }
}
