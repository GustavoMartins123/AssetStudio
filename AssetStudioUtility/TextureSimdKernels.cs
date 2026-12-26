using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace AssetStudio
{
    internal static class TextureSimdKernels
    {
        private const int SrgbLutIntervals = 4096;
        private const float SrgbLinearThreshold = 0.0031308f;
        private const float SrgbInvRangeScaled = SrgbLutIntervals / (1f - SrgbLinearThreshold);
        private const float RoundMagicFloat = 12582912.0f;
        private const int RoundMagicBits = 0x4B400000;

        private static readonly Lazy<byte[]> s_halfToLinearU8Lut = new(BuildHalfToLinearU8Lut);
        private static readonly Lazy<byte[]> s_halfToReinhardSrgbU8Lut = new(BuildHalfToReinhardSrgbU8Lut);
        private static readonly Lazy<byte[]> s_unpremulLut = new(BuildUnpremulLut);
        private static readonly Lazy<float[]> s_linearToSrgbFloatLut = new(BuildLinearToSrgbFloatLut);
        private static readonly Lazy<float[]> s_rgb9e5ExpTable = new(BuildRgb9e5ExpTable);

        private static readonly Vector128<byte> s_rgb24Mask128 = Vector128.Create(
            (byte)2, 1, 0, 0x80,
            5, 4, 3, 0x80,
            8, 7, 6, 0x80,
            11, 10, 9, 0x80);
        private static readonly Vector256<byte> s_rgb24Mask256 = Vector256.Create(s_rgb24Mask128, s_rgb24Mask128);
        private static readonly Vector512<byte> s_rgb24Mask512 = Vector512.Create(s_rgb24Mask256, s_rgb24Mask256);

        private static readonly Vector128<byte> s_bgr24Mask128 = Vector128.Create(
            (byte)0, 1, 2, 0x80,
            3, 4, 5, 0x80,
            6, 7, 8, 0x80,
            9, 10, 11, 0x80);
        private static readonly Vector256<byte> s_bgr24Mask256 = Vector256.Create(s_bgr24Mask128, s_bgr24Mask128);
        private static readonly Vector512<byte> s_bgr24Mask512 = Vector512.Create(s_bgr24Mask256, s_bgr24Mask256);

        private static readonly Vector128<byte> s_rgbaToBgraMask128 = Vector128.Create(
            (byte)2, 1, 0, 3,
            6, 5, 4, 7,
            10, 9, 8, 11,
            14, 13, 12, 15);
        private static readonly Vector256<byte> s_rgbaToBgraMask256 = Vector256.Create(s_rgbaToBgraMask128, s_rgbaToBgraMask128);
        private static readonly Vector512<byte> s_rgbaToBgraMask512 = Vector512.Create(s_rgbaToBgraMask256, s_rgbaToBgraMask256);
        private static readonly Vector512<long> s_packOrder512 = Vector512.Create(0L, 2L, 4L, 6L, 1L, 3L, 5L, 7L);

        private static readonly Vector128<byte> s_opaqueAlphaBytes128 = Vector128.Create(0xFF000000u).AsByte();
        private static readonly Vector256<byte> s_opaqueAlphaBytes256 = Vector256.Create(0xFF000000u).AsByte();
        private static readonly Vector512<byte> s_opaqueAlphaBytes512 = Vector512.Create(0xFF000000u).AsByte();

        private static readonly Vector128<byte> s_swap16Mask128 = Vector128.Create(
            (byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14);
        private static readonly Vector256<byte> s_swap16Mask256 = Vector256.Create(s_swap16Mask128, s_swap16Mask128);
        private static readonly Vector512<byte> s_swap16Mask512 = Vector512.Create(s_swap16Mask256, s_swap16Mask256);

        private static readonly Vector128<byte> s_alphaBroadcast128 = Vector128.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        private static readonly Vector256<byte> s_alphaBroadcast256 = Vector256.Create(s_alphaBroadcast128, s_alphaBroadcast128);
        private static readonly Vector512<byte> s_alphaBroadcast512 = Vector512.Create(s_alphaBroadcast256, s_alphaBroadcast256);

        private static readonly Vector128<byte> s_redGrayMask128 = Vector128.Create(
            (byte)2, 2, 2, 3, 6, 6, 6, 7, 10, 10, 10, 11, 14, 14, 14, 15);
        private static readonly Vector256<byte> s_redGrayMask256 = Vector256.Create(s_redGrayMask128, s_redGrayMask128);
        private static readonly Vector512<byte> s_redGrayMask512 = Vector512.Create(s_redGrayMask256, s_redGrayMask256);

        private static readonly Vector128<byte> s_splatB128 = Vector128.Create(
            (byte)0, 0, 0, 0x80, 4, 4, 4, 0x80, 8, 8, 8, 0x80, 12, 12, 12, 0x80);
        private static readonly Vector128<byte> s_splatG128 = Vector128.Create(
            (byte)1, 1, 1, 0x80, 5, 5, 5, 0x80, 9, 9, 9, 0x80, 13, 13, 13, 0x80);
        private static readonly Vector128<byte> s_splatR128 = Vector128.Create(
            (byte)2, 2, 2, 0x80, 6, 6, 6, 0x80, 10, 10, 10, 0x80, 14, 14, 14, 0x80);
        private static readonly Vector128<byte> s_splatA128 = Vector128.Create(
            (byte)3, 3, 3, 0x80, 7, 7, 7, 0x80, 11, 11, 11, 0x80, 15, 15, 15, 0x80);

        private static readonly Vector256<int> s_rgbaToBgraPermute256 = Vector256.Create(2, 1, 0, 3, 6, 5, 4, 7);
        private static readonly Vector256<int> s_argbToBgraPermute256 = Vector256.Create(3, 2, 1, 0, 7, 6, 5, 4);
        private static readonly Vector256<int> s_rgbaAlphaLaneMask256 = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1);
        private static readonly Vector256<int> s_argbAlphaLaneMask256 = Vector256.Create(-1, 0, 0, 0, -1, 0, 0, 0);
        private static readonly Vector256<uint> s_evenLanesPermute256 = Vector256.Create(0u, 2u, 4u, 6u, 1u, 3u, 5u, 7u);
        private static readonly Vector128<uint> s_reverse4Mask128 = Vector128.Create(3u, 2u, 1u, 0u);
        private static readonly Vector256<uint> s_reverse8Mask256 = Vector256.Create(7u, 6u, 5u, 4u, 3u, 2u, 1u, 0u);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static byte FloatToByte(float value)
        {
            if (float.IsNaN(value) || value <= 0f)
                return 0;
            if (value >= 1f)
                return 255;
            return (byte)Math.Round(value * 255f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static byte LinearToSrgbByte(float linear)
        {
            if (float.IsNaN(linear) || linear <= 0f)
                return 0;
            if (float.IsPositiveInfinity(linear) || linear >= 1f)
                return 255;
            float srgb = linear <= SrgbLinearThreshold
                ? linear * 12.92f
                : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
            return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static byte ToneMapHdrToSrgbByte(float value)
        {
            if (float.IsNaN(value) || value <= 0f)
                return 0;
            if (float.IsPositiveInfinity(value))
                return 255;
            float mapped = value / (1f + value);
            return LinearToSrgbByte(mapped);
        }

        public static void DecodeAlpha8(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
            => Expand8BitToBgra(src, dst, channelShift: 24, baseMask: 0x00FFFFFFu, forceScalar);

        public static void DecodeR8(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
            => Expand8BitToBgra(src, dst, channelShift: 16, baseMask: 0xFF000000u, forceScalar);

        private static void Expand8BitToBgra(ReadOnlySpan<byte> src, Span<byte> dst, int channelShift, uint baseMask, bool forceScalar)
        {
            int pixelCount = Math.Min(src.Length, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var mask512 = Vector512.Create(baseMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var bytes16 = Vector128.LoadUnsafe(ref srcRef, i);
                        var wide = Avx512F.ConvertToVector512Int32(bytes16).AsUInt32();
                        ((wide << channelShift) | mask512).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Avx2.IsSupported && count >= 16)
                {
                    var mask256 = Vector256.Create(baseMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var bytes16 = Vector128.LoadUnsafe(ref srcRef, i);
                        var lo = Avx2.ConvertToVector256Int32(bytes16).AsUInt32();
                        var hi = Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(bytes16, 8)).AsUInt32();
                        ((lo << channelShift) | mask256).StoreUnsafe(ref dstU32, i);
                        ((hi << channelShift) | mask256).StoreUnsafe(ref dstU32, i + 8);
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count >= 32)
                {
                    var mask256 = Vector256.Create(baseMask);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var bytes32 = Vector256.LoadUnsafe(ref srcRef, i);
                        var (lo16, hi16) = Vector256.Widen(bytes32);
                        var (w0, w1) = Vector256.Widen(lo16);
                        var (w2, w3) = Vector256.Widen(hi16);
                        ((w0 << channelShift) | mask256).StoreUnsafe(ref dstU32, i);
                        ((w1 << channelShift) | mask256).StoreUnsafe(ref dstU32, i + 8);
                        ((w2 << channelShift) | mask256).StoreUnsafe(ref dstU32, i + 16);
                        ((w3 << channelShift) | mask256).StoreUnsafe(ref dstU32, i + 24);
                    }
                }

                if (Sse41.IsSupported && count - i >= 16)
                {
                    var mask128 = Vector128.Create(baseMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var bytes16 = Vector128.LoadUnsafe(ref srcRef, i);
                        (Sse41.ConvertToVector128Int32(bytes16).AsUInt32() << channelShift | mask128).StoreUnsafe(ref dstU32, i);
                        (Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(bytes16, 4)).AsUInt32() << channelShift | mask128).StoreUnsafe(ref dstU32, i + 4);
                        (Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(bytes16, 8)).AsUInt32() << channelShift | mask128).StoreUnsafe(ref dstU32, i + 8);
                        (Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(bytes16, 12)).AsUInt32() << channelShift | mask128).StoreUnsafe(ref dstU32, i + 12);
                    }
                }
                else if (Sse2.IsSupported && count - i >= 16)
                {
                    var mask128 = Vector128.Create(baseMask);
                    var zero = Vector128<byte>.Zero;
                    var zero16 = Vector128<ushort>.Zero;
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var bytes16 = Vector128.LoadUnsafe(ref srcRef, i);
                        var lo16 = Sse2.UnpackLow(bytes16, zero).AsUInt16();
                        var hi16 = Sse2.UnpackHigh(bytes16, zero).AsUInt16();
                        ((Sse2.UnpackLow(lo16, zero16).AsUInt32() << channelShift) | mask128).StoreUnsafe(ref dstU32, i);
                        ((Sse2.UnpackHigh(lo16, zero16).AsUInt32() << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 4);
                        ((Sse2.UnpackLow(hi16, zero16).AsUInt32() << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 8);
                        ((Sse2.UnpackHigh(hi16, zero16).AsUInt32() << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 12);
                    }
                }
                else if ((AdvSimd.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 16)
                {
                    var mask128 = Vector128.Create(baseMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var bytes16 = Vector128.LoadUnsafe(ref srcRef, i);
                        var (lo16, hi16) = Vector128.Widen(bytes16);
                        var (w0, w1) = Vector128.Widen(lo16);
                        var (w2, w3) = Vector128.Widen(hi16);
                        ((w0 << channelShift) | mask128).StoreUnsafe(ref dstU32, i);
                        ((w1 << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 4);
                        ((w2 << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 8);
                        ((w3 << channelShift) | mask128).StoreUnsafe(ref dstU32, i + 12);
                    }
                }
            }

            if (channelShift == 24)
            {
                for (int idx = (int)i; idx < pixelCount; idx++)
                {
                    int o = idx * 4;
                    dst[o] = 0xFF;
                    dst[o + 1] = 0xFF;
                    dst[o + 2] = 0xFF;
                    dst[o + 3] = src[idx];
                }
            }
            else
            {
                for (int idx = (int)i; idx < pixelCount; idx++)
                {
                    int o = idx * 4;
                    dst[o] = 0;
                    dst[o + 1] = 0;
                    dst[o + 2] = src[idx];
                    dst[o + 3] = 0xFF;
                }
            }
        }

        public static void DecodeRG16(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 2, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var mask00FF = Vector512.Create(0x00FFu);
                    var maskFF00 = Vector512.Create(0xFF00u);
                    var alphaMask = Vector512.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var packed = Vector256.LoadUnsafe(ref srcU16, i);
                        var wide = Avx512F.ConvertToVector512Int32(packed).AsUInt32();
                        (((wide & mask00FF) << 16) | (wide & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Avx2.IsSupported && count >= 8)
                {
                    var mask00FF = Vector256.Create(0x00FFu);
                    var maskFF00 = Vector256.Create(0xFF00u);
                    var alphaMask = Vector256.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var packed = Vector128.LoadUnsafe(ref srcU16, i);
                        var wide = Avx2.ConvertToVector256Int32(packed).AsUInt32();
                        (((wide & mask00FF) << 16) | (wide & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count >= 16)
                {
                    var mask00FF = Vector256.Create(0x00FFu);
                    var maskFF00 = Vector256.Create(0xFF00u);
                    var alphaMask = Vector256.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var packed = Vector256.LoadUnsafe(ref srcU16, i);
                        var (lo, hi) = Vector256.Widen(packed);
                        (((lo & mask00FF) << 16) | (lo & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i);
                        (((hi & mask00FF) << 16) | (hi & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i + 8);
                    }
                }

                if ((AdvSimd.IsSupported || Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 8)
                {
                    var mask00FF = Vector128.Create(0x00FFu);
                    var maskFF00 = Vector128.Create(0xFF00u);
                    var alphaMask = Vector128.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var packed = Vector128.LoadUnsafe(ref srcU16, i);
                        var (lo, hi) = Vector128.Widen(packed);
                        (((lo & mask00FF) << 16) | (lo & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i);
                        (((hi & mask00FF) << 16) | (hi & maskFF00) | alphaMask).StoreUnsafe(ref dstU32, i + 4);
                    }
                }
            }

            for (int idx = (int)i; idx < pixelCount; idx++)
            {
                int s = idx * 2;
                int o = idx * 4;
                dst[o] = 0;
                dst[o + 1] = src[s + 1];
                dst[o + 2] = src[s];
                dst[o + 3] = 0xFF;
            }
        }

        public static void DecodeRGB24(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
            => Decode24Bit(src, dst, isRgb: true, forceScalar);

        public static void DecodeBGR24(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
            => Decode24Bit(src, dst, isRgb: false, forceScalar);

        private static void Decode24Bit(ReadOnlySpan<byte> src, Span<byte> dst, bool isRgb, bool forceScalar)
        {
            int pixelCount = Math.Min(src.Length / 3, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar)
            {
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                nuint srcLen = (nuint)src.Length;

                var mask128 = isRgb ? s_rgb24Mask128 : s_bgr24Mask128;
                var mask256 = isRgb ? s_rgb24Mask256 : s_bgr24Mask256;
                var mask512 = isRgb ? s_rgb24Mask512 : s_bgr24Mask512;

                if (Avx512BW.IsSupported && Avx512F.IsSupported && pixelCount >= 16)
                {
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var c0 = Vector128.LoadUnsafe(ref srcRef, sOff);
                        var c1 = Vector128.LoadUnsafe(ref srcRef, sOff + 16);
                        var c2 = Vector128.LoadUnsafe(ref srcRef, sOff + 32);
                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        var packed = Vector512.Create(Vector256.Create(c0, p1), Vector256.Create(p2, p3));
                        (Avx512BW.Shuffle(packed, mask512) | s_opaqueAlphaBytes512).StoreUnsafe(ref dstRef, dOff);
                    }
                }
                else if (Avx2.IsSupported && pixelCount >= 16)
                {
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var c0 = Vector128.LoadUnsafe(ref srcRef, sOff);
                        var c1 = Vector128.LoadUnsafe(ref srcRef, sOff + 16);
                        var c2 = Vector128.LoadUnsafe(ref srcRef, sOff + 32);
                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        (Avx2.Shuffle(Vector256.Create(c0, p1), mask256) | s_opaqueAlphaBytes256).StoreUnsafe(ref dstRef, dOff);
                        (Avx2.Shuffle(Vector256.Create(p2, p3), mask256) | s_opaqueAlphaBytes256).StoreUnsafe(ref dstRef, dOff + 32);
                    }
                }
                else if (Ssse3.IsSupported && pixelCount >= 16)
                {
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var c0 = Vector128.LoadUnsafe(ref srcRef, sOff);
                        var c1 = Vector128.LoadUnsafe(ref srcRef, sOff + 16);
                        var c2 = Vector128.LoadUnsafe(ref srcRef, sOff + 32);
                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        (Ssse3.Shuffle(c0, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff);
                        (Ssse3.Shuffle(p1, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 16);
                        (Ssse3.Shuffle(p2, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 32);
                        (Ssse3.Shuffle(p3, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 48);
                    }
                }
                else if (AdvSimd.Arm64.IsSupported && pixelCount >= 16)
                {
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var c0 = Vector128.LoadUnsafe(ref srcRef, sOff);
                        var c1 = Vector128.LoadUnsafe(ref srcRef, sOff + 16);
                        var c2 = Vector128.LoadUnsafe(ref srcRef, sOff + 32);
                        var p1 = AdvSimd.ExtractVector128(c0, c1, 12);
                        var p2 = AdvSimd.ExtractVector128(c1, c2, 8);
                        var p3 = AdvSimd.ExtractVector128(c2, c2, 4);
                        (AdvSimd.Arm64.VectorTableLookup(c0, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff);
                        (AdvSimd.Arm64.VectorTableLookup(p1, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 16);
                        (AdvSimd.Arm64.VectorTableLookup(p2, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 32);
                        (AdvSimd.Arm64.VectorTableLookup(p3, mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 48);
                    }
                }

                if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported || Vector128.IsHardwareAccelerated)
                {
                    int limit = pixelCount - 4;
                    while (i <= limit)
                    {
                        nuint sOff = (nuint)i * 3;
                        if (sOff + 16 > srcLen)
                        {
                            break;
                        }

                        var chunk = Vector128.LoadUnsafe(ref srcRef, sOff);
                        var shuffled = Ssse3.IsSupported
                            ? Ssse3.Shuffle(chunk, mask128)
                            : (AdvSimd.Arm64.IsSupported
                                ? AdvSimd.Arm64.VectorTableLookup(chunk, mask128)
                                : Vector128.Shuffle(chunk, mask128));
                        (shuffled | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, (nuint)i * 4);
                        i += 4;
                    }
                }
            }

            if (isRgb)
            {
                for (; i < pixelCount; i++)
                {
                    int s = i * 3;
                    int d = i * 4;
                    dst[d] = src[s + 2];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s];
                    dst[d + 3] = 0xFF;
                }
            }
            else
            {
                for (; i < pixelCount; i++)
                {
                    int s = i * 3;
                    int d = i * 4;
                    dst[d] = src[s];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s + 2];
                    dst[d + 3] = 0xFF;
                }
            }
        }

        public static void DecodeRGB565(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 2, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var mB0 = Vector512.Create(0x000000F8u);
                    var mB1 = Vector512.Create(0x00000007u);
                    var mG0 = Vector512.Create(0x0000FC00u);
                    var mG1 = Vector512.Create(0x00000300u);
                    var mR0 = Vector512.Create(0x00F80000u);
                    var mR1 = Vector512.Create(0x00070000u);
                    var alpha = Vector512.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var p = Avx512F.ConvertToVector512Int32(Vector256.LoadUnsafe(ref srcU16, i)).AsUInt32();
                        var b = ((p << 3) & mB0) | ((p >> 2) & mB1);
                        var g = ((p << 5) & mG0) | ((p >> 1) & mG1);
                        var r = ((p << 8) & mR0) | ((p << 3) & mR1);
                        (b | g | r | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Avx2.IsSupported && count >= 8)
                {
                    var mB0 = Vector256.Create(0x000000F8u);
                    var mB1 = Vector256.Create(0x00000007u);
                    var mG0 = Vector256.Create(0x0000FC00u);
                    var mG1 = Vector256.Create(0x00000300u);
                    var mR0 = Vector256.Create(0x00F80000u);
                    var mR1 = Vector256.Create(0x00070000u);
                    var alpha = Vector256.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var p = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcU16, i)).AsUInt32();
                        var b = ((p << 3) & mB0) | ((p >> 2) & mB1);
                        var g = ((p << 5) & mG0) | ((p >> 1) & mG1);
                        var r = ((p << 8) & mR0) | ((p << 3) & mR1);
                        (b | g | r | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count >= 16)
                {
                    var mB0 = Vector256.Create(0x000000F8u);
                    var mB1 = Vector256.Create(0x00000007u);
                    var mG0 = Vector256.Create(0x0000FC00u);
                    var mG1 = Vector256.Create(0x00000300u);
                    var mR0 = Vector256.Create(0x00F80000u);
                    var mR1 = Vector256.Create(0x00070000u);
                    var alpha = Vector256.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcU16, i));
                        ExpandRgb565Vector256(lo, mB0, mB1, mG0, mG1, mR0, mR1, alpha).StoreUnsafe(ref dstU32, i);
                        ExpandRgb565Vector256(hi, mB0, mB1, mG0, mG1, mR0, mR1, alpha).StoreUnsafe(ref dstU32, i + 8);
                    }
                }

                if ((AdvSimd.IsSupported || Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 8)
                {
                    var mB0 = Vector128.Create(0x000000F8u);
                    var mB1 = Vector128.Create(0x00000007u);
                    var mG0 = Vector128.Create(0x0000FC00u);
                    var mG1 = Vector128.Create(0x00000300u);
                    var mR0 = Vector128.Create(0x00F80000u);
                    var mR1 = Vector128.Create(0x00070000u);
                    var alpha = Vector128.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var (lo, hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcU16, i));
                        ExpandRgb565Vector128(lo, mB0, mB1, mG0, mG1, mR0, mR1, alpha).StoreUnsafe(ref dstU32, i);
                        ExpandRgb565Vector128(hi, mB0, mB1, mG0, mG1, mR0, mR1, alpha).StoreUnsafe(ref dstU32, i + 4);
                    }
                }
            }

            for (int idx = (int)i; idx < pixelCount; idx++)
            {
                var p = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(idx * 2, 2));
                int o = idx * 4;
                dst[o] = (byte)((p << 3) | ((p >> 2) & 7));
                dst[o + 1] = (byte)(((p >> 3) & 0xFC) | ((p >> 9) & 3));
                dst[o + 2] = (byte)(((p >> 8) & 0xF8) | (p >> 13));
                dst[o + 3] = 0xFF;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<uint> ExpandRgb565Vector256(
            Vector256<uint> p,
            Vector256<uint> mB0, Vector256<uint> mB1,
            Vector256<uint> mG0, Vector256<uint> mG1,
            Vector256<uint> mR0, Vector256<uint> mR1,
            Vector256<uint> alpha)
        {
            var b = ((p << 3) & mB0) | ((p >> 2) & mB1);
            var g = ((p << 5) & mG0) | ((p >> 1) & mG1);
            var r = ((p << 8) & mR0) | ((p << 3) & mR1);
            return b | g | r | alpha;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> ExpandRgb565Vector128(
            Vector128<uint> p,
            Vector128<uint> mB0, Vector128<uint> mB1,
            Vector128<uint> mG0, Vector128<uint> mG1,
            Vector128<uint> mR0, Vector128<uint> mR1,
            Vector128<uint> alpha)
        {
            var b = ((p << 3) & mB0) | ((p >> 2) & mB1);
            var g = ((p << 5) & mG0) | ((p >> 1) & mG1);
            var r = ((p << 8) & mR0) | ((p << 3) & mR1);
            return b | g | r | alpha;
        }

        public static void Decode4444(ReadOnlySpan<byte> src, Span<byte> dst, bool isArgb, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 2, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var mask000F = Vector512.Create(0x000Fu);
                    var mask00F0 = Vector512.Create(0x00F0u);
                    var mask0F00 = Vector512.Create(0x0F00u);
                    var maskF000 = Vector512.Create(0xF000u);
                    nuint limit = count - 16;
                    if (isArgb)
                    {
                        for (; i <= limit; i += 16)
                        {
                            var v = Avx512F.ConvertToVector512Int32(Vector256.LoadUnsafe(ref srcU16, i)).AsUInt32();
                            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
                            (expanded | (expanded << 4)).StoreUnsafe(ref dstU32, i);
                        }
                    }
                    else
                    {
                        for (; i <= limit; i += 16)
                        {
                            var v = Avx512F.ConvertToVector512Int32(Vector256.LoadUnsafe(ref srcU16, i)).AsUInt32();
                            v = (v >> 4) | ((v & mask000F) << 12);
                            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
                            (expanded | (expanded << 4)).StoreUnsafe(ref dstU32, i);
                        }
                    }
                }
                else if (Avx2.IsSupported && count >= 8)
                {
                    var mask000F = Vector256.Create(0x000Fu);
                    var mask00F0 = Vector256.Create(0x00F0u);
                    var mask0F00 = Vector256.Create(0x0F00u);
                    var maskF000 = Vector256.Create(0xF000u);
                    nuint limit = count - 8;
                    if (isArgb)
                    {
                        for (; i <= limit; i += 8)
                        {
                            var v = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcU16, i)).AsUInt32();
                            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
                            (expanded | (expanded << 4)).StoreUnsafe(ref dstU32, i);
                        }
                    }
                    else
                    {
                        for (; i <= limit; i += 8)
                        {
                            var v = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcU16, i)).AsUInt32();
                            v = (v >> 4) | ((v & mask000F) << 12);
                            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
                            (expanded | (expanded << 4)).StoreUnsafe(ref dstU32, i);
                        }
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count >= 16)
                {
                    var mask000F = Vector256.Create(0x000Fu);
                    var mask00F0 = Vector256.Create(0x00F0u);
                    var mask0F00 = Vector256.Create(0x0F00u);
                    var maskF000 = Vector256.Create(0xF000u);
                    nuint limit = count - 16;
                    if (isArgb)
                    {
                        for (; i <= limit; i += 16)
                        {
                            var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcU16, i));
                            Expand4444ArgbVector256(lo, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i);
                            Expand4444ArgbVector256(hi, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i + 8);
                        }
                    }
                    else
                    {
                        for (; i <= limit; i += 16)
                        {
                            var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcU16, i));
                            Expand4444RgbaVector256(lo, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i);
                            Expand4444RgbaVector256(hi, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i + 8);
                        }
                    }
                }

                if ((AdvSimd.IsSupported || Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 8)
                {
                    var mask000F = Vector128.Create(0x000Fu);
                    var mask00F0 = Vector128.Create(0x00F0u);
                    var mask0F00 = Vector128.Create(0x0F00u);
                    var maskF000 = Vector128.Create(0xF000u);
                    nuint limit = count - 8;
                    if (isArgb)
                    {
                        for (; i <= limit; i += 8)
                        {
                            var (lo, hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcU16, i));
                            Expand4444ArgbVector128(lo, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i);
                            Expand4444ArgbVector128(hi, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i + 4);
                        }
                    }
                    else
                    {
                        for (; i <= limit; i += 8)
                        {
                            var (lo, hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcU16, i));
                            Expand4444RgbaVector128(lo, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i);
                            Expand4444RgbaVector128(hi, mask000F, mask00F0, mask0F00, maskF000).StoreUnsafe(ref dstU32, i + 4);
                        }
                    }
                }
            }

            if (isArgb)
            {
                for (int idx = (int)i; idx < pixelCount; idx++)
                {
                    uint r = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(idx * 2, 2));
                    uint expanded = (r & 0x000Fu)
                                  | ((r & 0x00F0u) << 4)
                                  | ((r & 0x0F00u) << 8)
                                  | ((r & 0xF000u) << 12);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(idx * 4, 4), expanded | (expanded << 4));
                }
            }
            else
            {
                for (int idx = (int)i; idx < pixelCount; idx++)
                {
                    uint p = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(idx * 2, 2));
                    uint r = (p >> 4) | ((p & 0x000Fu) << 12);
                    uint expanded = (r & 0x000Fu)
                                  | ((r & 0x00F0u) << 4)
                                  | ((r & 0x0F00u) << 8)
                                  | ((r & 0xF000u) << 12);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(idx * 4, 4), expanded | (expanded << 4));
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<uint> Expand4444ArgbVector256(
            Vector256<uint> v,
            Vector256<uint> mask000F,
            Vector256<uint> mask00F0,
            Vector256<uint> mask0F00,
            Vector256<uint> maskF000)
        {
            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
            return expanded | (expanded << 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<uint> Expand4444RgbaVector256(
            Vector256<uint> v,
            Vector256<uint> mask000F,
            Vector256<uint> mask00F0,
            Vector256<uint> mask0F00,
            Vector256<uint> maskF000)
        {
            v = (v >> 4) | ((v & mask000F) << 12);
            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
            return expanded | (expanded << 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> Expand4444ArgbVector128(
            Vector128<uint> v,
            Vector128<uint> mask000F,
            Vector128<uint> mask00F0,
            Vector128<uint> mask0F00,
            Vector128<uint> maskF000)
        {
            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
            return expanded | (expanded << 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> Expand4444RgbaVector128(
            Vector128<uint> v,
            Vector128<uint> mask000F,
            Vector128<uint> mask00F0,
            Vector128<uint> mask0F00,
            Vector128<uint> maskF000)
        {
            v = (v >> 4) | ((v & mask000F) << 12);
            var expanded = (v & mask000F) | ((v & mask00F0) << 4) | ((v & mask0F00) << 8) | ((v & maskF000) << 12);
            return expanded | (expanded << 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte DownScale16To8(ushort component)
            => (byte)(((component * 255) + 32895) >> 16);

        public static void DecodeR16(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 2, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var bias = Vector512.Create(32895u);
                    var alpha = Vector512.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Avx512F.ConvertToVector512Int32(Vector256.LoadUnsafe(ref srcU16, i)).AsUInt32();
                        var r = (((v << 8) - v) + bias) >> 16;
                        ((r << 16) | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Avx2.IsSupported && count >= 8)
                {
                    var bias = Vector256.Create(32895u);
                    var alpha = Vector256.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var v = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcU16, i)).AsUInt32();
                        var r = (((v << 8) - v) + bias) >> 16;
                        ((r << 16) | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count >= 16)
                {
                    var bias = Vector256.Create(32895u);
                    var alpha = Vector256.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcU16, i));
                        ((((((lo << 8) - lo) + bias) >> 16) << 16) | alpha).StoreUnsafe(ref dstU32, i);
                        ((((((hi << 8) - hi) + bias) >> 16) << 16) | alpha).StoreUnsafe(ref dstU32, i + 8);
                    }
                }

                if ((AdvSimd.IsSupported || Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 8)
                {
                    var bias = Vector128.Create(32895u);
                    var alpha = Vector128.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var (lo, hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcU16, i));
                        ((((((lo << 8) - lo) + bias) >> 16) << 16) | alpha).StoreUnsafe(ref dstU32, i);
                        ((((((hi << 8) - hi) + bias) >> 16) << 16) | alpha).StoreUnsafe(ref dstU32, i + 4);
                    }
                }
            }

            for (int idx = (int)i; idx < pixelCount; idx++)
            {
                int o = idx * 4;
                dst[o] = 0;
                dst[o + 1] = 0;
                dst[o + 2] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(idx * 2, 2)));
                dst[o + 3] = 0xFF;
            }
        }

        public static void DecodeRG32(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 4, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)pixelCount;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx512BW.IsSupported && Avx512F.IsSupported && count >= 16)
                {
                    var maskLo = Vector512.Create(0xFFFFu);
                    var bias = Vector512.Create(32895u);
                    var alpha = Vector512.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var p = Vector512.LoadUnsafe(ref srcU32, i);
                        var r = p & maskLo;
                        var g = p >> 16;
                        var dr = (((r << 8) - r) + bias) >> 16;
                        var dg = (((g << 8) - g) + bias) >> 16;
                        ((dr << 16) | (dg << 8) | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
                else if ((Avx2.IsSupported || Vector256.IsHardwareAccelerated) && count >= 8)
                {
                    var maskLo = Vector256.Create(0xFFFFu);
                    var bias = Vector256.Create(32895u);
                    var alpha = Vector256.Create(0xFF000000u);
                    nuint limit = count - 8;
                    for (; i <= limit; i += 8)
                    {
                        var p = Vector256.LoadUnsafe(ref srcU32, i);
                        var r = p & maskLo;
                        var g = p >> 16;
                        var dr = (((r << 8) - r) + bias) >> 16;
                        var dg = (((g << 8) - g) + bias) >> 16;
                        ((dr << 16) | (dg << 8) | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }

                if ((AdvSimd.IsSupported || Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 4)
                {
                    var maskLo = Vector128.Create(0xFFFFu);
                    var bias = Vector128.Create(32895u);
                    var alpha = Vector128.Create(0xFF000000u);
                    nuint limit = count - 4;
                    for (; i <= limit; i += 4)
                    {
                        var p = Vector128.LoadUnsafe(ref srcU32, i);
                        var r = p & maskLo;
                        var g = p >> 16;
                        var dr = (((r << 8) - r) + bias) >> 16;
                        var dg = (((g << 8) - g) + bias) >> 16;
                        ((dr << 16) | (dg << 8) | alpha).StoreUnsafe(ref dstU32, i);
                    }
                }
            }

            for (int idx = (int)i; idx < pixelCount; idx++)
            {
                int o = idx * 4;
                dst[o] = 0;
                dst[o + 1] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(o + 2, 2)));
                dst[o + 2] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(o, 2)));
                dst[o + 3] = 0xFF;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<ushort> Downscale16To8_512(
            Vector512<ushort> v,
            Vector512<ushort> c255,
            Vector512<ushort> c32894,
            Vector512<ushort> cFFFF)
        {
            var hi = Avx512BW.MultiplyHigh(v, c255);
            var lo = Avx512BW.MultiplyLow(v, c255);
            var carry = Vector512.Equals(Avx512BW.AddSaturate(lo, c32894), cFFFF);
            return Avx512BW.Subtract(hi, carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> Downscale16To8_256(
            Vector256<ushort> v,
            Vector256<ushort> c255,
            Vector256<ushort> c32894,
            Vector256<ushort> cFFFF)
        {
            var hi = Avx2.MultiplyHigh(v, c255);
            var lo = Avx2.MultiplyLow(v, c255);
            var carry = Avx2.CompareEqual(Avx2.AddSaturate(lo, c32894), cFFFF);
            return Avx2.Subtract(hi, carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Downscale16To8_128(
            Vector128<ushort> v,
            Vector128<ushort> c255,
            Vector128<ushort> c32894,
            Vector128<ushort> cFFFF)
        {
            var hi = Sse2.MultiplyHigh(v, c255);
            var lo = Sse2.MultiplyLow(v, c255);
            var carry = Sse2.CompareEqual(Sse2.AddSaturate(lo, c32894), cFFFF);
            return Sse2.Subtract(hi, carry);
        }

        public static void DecodeRGB48(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 6, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);

                if (Avx512BW.IsSupported && Avx512F.IsSupported && pixelCount >= 32)
                {
                    var c255 = Vector512.Create((ushort)255);
                    var c32894 = Vector512.Create((ushort)32894);
                    var cFFFF = Vector512.Create((ushort)0xFFFF);
                    int limit = pixelCount - 32;
                    for (; i <= limit; i += 32)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var d0 = Downscale16To8_512(Vector512.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                        var d1 = Downscale16To8_512(Vector512.LoadUnsafe(ref srcU16, sOff + 32), c255, c32894, cFFFF);
                        var d2 = Downscale16To8_512(Vector512.LoadUnsafe(ref srcU16, sOff + 64), c255, c32894, cFFFF);

                        var p01 = Avx512F.PermuteVar8x64(
                            Avx512BW.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16()).AsInt64(),
                            s_packOrder512).AsByte();
                        var p2Tail = Avx512F.PermuteVar8x64(
                            Avx512BW.PackUnsignedSaturate(d2.AsInt16(), d2.AsInt16()).AsInt64(),
                            s_packOrder512).AsByte().GetLower();

                        var c0 = p01.GetLower().GetLower();
                        var c1 = p01.GetLower().GetUpper();
                        var c2 = p01.GetUpper().GetLower();
                        var c3 = p01.GetUpper().GetUpper();
                        var c4 = p2Tail.GetLower();
                        var c5 = p2Tail.GetUpper();

                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        var packed0 = Vector512.Create(Vector256.Create(c0, p1), Vector256.Create(p2, p3));
                        (Avx512BW.Shuffle(packed0, s_rgb24Mask512) | s_opaqueAlphaBytes512).StoreUnsafe(ref dstRef, dOff);

                        var q1 = Sse2.ShiftRightLogical128BitLane(c3, 12) | Sse2.ShiftLeftLogical128BitLane(c4, 4);
                        var q2 = Sse2.ShiftRightLogical128BitLane(c4, 8) | Sse2.ShiftLeftLogical128BitLane(c5, 8);
                        var q3 = Sse2.ShiftRightLogical128BitLane(c5, 4);
                        var packed1 = Vector512.Create(Vector256.Create(c3, q1), Vector256.Create(q2, q3));
                        (Avx512BW.Shuffle(packed1, s_rgb24Mask512) | s_opaqueAlphaBytes512).StoreUnsafe(ref dstRef, dOff + 64);
                    }
                }

                if (Avx2.IsSupported && pixelCount - i >= 16)
                {
                    var c255 = Vector256.Create((ushort)255);
                    var c32894 = Vector256.Create((ushort)32894);
                    var cFFFF = Vector256.Create((ushort)0xFFFF);
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var d0 = Downscale16To8_256(Vector256.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                        var d1 = Downscale16To8_256(Vector256.LoadUnsafe(ref srcU16, sOff + 16), c255, c32894, cFFFF);
                        var d2 = Downscale16To8_256(Vector256.LoadUnsafe(ref srcU16, sOff + 32), c255, c32894, cFFFF);

                        var p01 = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16()).AsInt64(),
                            0xD8).AsByte();
                        var c2 = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(d2.AsInt16(), d2.AsInt16()).AsInt64(),
                            0xD8).AsByte().GetLower();

                        var c0 = p01.GetLower();
                        var c1 = p01.GetUpper();
                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        (Avx2.Shuffle(Vector256.Create(c0, p1), s_rgb24Mask256) | s_opaqueAlphaBytes256).StoreUnsafe(ref dstRef, dOff);
                        (Avx2.Shuffle(Vector256.Create(p2, p3), s_rgb24Mask256) | s_opaqueAlphaBytes256).StoreUnsafe(ref dstRef, dOff + 32);
                    }
                }

                if (Ssse3.IsSupported && pixelCount - i >= 16)
                {
                    var c255 = Vector128.Create((ushort)255);
                    var c32894 = Vector128.Create((ushort)32894);
                    var cFFFF = Vector128.Create((ushort)0xFFFF);
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var d0 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                        var d1 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 8), c255, c32894, cFFFF);
                        var d2 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 16), c255, c32894, cFFFF);
                        var d3 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 24), c255, c32894, cFFFF);
                        var d4 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 32), c255, c32894, cFFFF);
                        var d5 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 40), c255, c32894, cFFFF);

                        var c0 = Sse2.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16());
                        var c1 = Sse2.PackUnsignedSaturate(d2.AsInt16(), d3.AsInt16());
                        var c2 = Sse2.PackUnsignedSaturate(d4.AsInt16(), d5.AsInt16());
                        var p1 = Sse2.ShiftRightLogical128BitLane(c0, 12) | Sse2.ShiftLeftLogical128BitLane(c1, 4);
                        var p2 = Sse2.ShiftRightLogical128BitLane(c1, 8) | Sse2.ShiftLeftLogical128BitLane(c2, 8);
                        var p3 = Sse2.ShiftRightLogical128BitLane(c2, 4);
                        (Ssse3.Shuffle(c0, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff);
                        (Ssse3.Shuffle(p1, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 16);
                        (Ssse3.Shuffle(p2, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 32);
                        (Ssse3.Shuffle(p3, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 48);
                    }
                }
                else if (AdvSimd.Arm64.IsSupported && pixelCount - i >= 16)
                {
                    var bias = Vector128.Create(32895u);
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 3;
                        nuint dOff = (nuint)i * 4;
                        var c0 = Downscale16UshortsToBytes128(
                            Vector128.LoadUnsafe(ref srcU16, sOff),
                            Vector128.LoadUnsafe(ref srcU16, sOff + 8),
                            bias);
                        var c1 = Downscale16UshortsToBytes128(
                            Vector128.LoadUnsafe(ref srcU16, sOff + 16),
                            Vector128.LoadUnsafe(ref srcU16, sOff + 24),
                            bias);
                        var c2 = Downscale16UshortsToBytes128(
                            Vector128.LoadUnsafe(ref srcU16, sOff + 32),
                            Vector128.LoadUnsafe(ref srcU16, sOff + 40),
                            bias);
                        var p1 = AdvSimd.ExtractVector128(c0, c1, 12);
                        var p2 = AdvSimd.ExtractVector128(c1, c2, 8);
                        var p3 = AdvSimd.ExtractVector128(c2, c2, 4);
                        (AdvSimd.Arm64.VectorTableLookup(c0, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff);
                        (AdvSimd.Arm64.VectorTableLookup(p1, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 16);
                        (AdvSimd.Arm64.VectorTableLookup(p2, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 32);
                        (AdvSimd.Arm64.VectorTableLookup(p3, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, dOff + 48);
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int s = i * 6;
                int o = i * 4;
                dst[o] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 4, 2)));
                dst[o + 1] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 2, 2)));
                dst[o + 2] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2)));
                dst[o + 3] = 0xFF;
            }
        }

        public static void DecodeRGBA64(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 8, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);

                if (Avx512BW.IsSupported && Avx512F.IsSupported && pixelCount >= 16)
                {
                    var c255 = Vector512.Create((ushort)255);
                    var c32894 = Vector512.Create((ushort)32894);
                    var cFFFF = Vector512.Create((ushort)0xFFFF);
                    int limit = pixelCount - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint sOff = (nuint)i * 4;
                        nuint dOff = (nuint)i * 4;
                        var d0 = Downscale16To8_512(Vector512.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                        var d1 = Downscale16To8_512(Vector512.LoadUnsafe(ref srcU16, sOff + 32), c255, c32894, cFFFF);
                        var packed = Avx512F.PermuteVar8x64(
                            Avx512BW.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16()).AsInt64(),
                            s_packOrder512).AsByte();
                        Avx512BW.Shuffle(packed, s_rgbaToBgraMask512).StoreUnsafe(ref dstRef, dOff);
                    }
                }

                if (Avx2.IsSupported && pixelCount - i >= 8)
                {
                    var c255 = Vector256.Create((ushort)255);
                    var c32894 = Vector256.Create((ushort)32894);
                    var cFFFF = Vector256.Create((ushort)0xFFFF);
                    int limit = pixelCount - 8;
                    for (; i <= limit; i += 8)
                    {
                        nuint sOff = (nuint)i * 4;
                        nuint dOff = (nuint)i * 4;
                        var d0 = Downscale16To8_256(Vector256.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                        var d1 = Downscale16To8_256(Vector256.LoadUnsafe(ref srcU16, sOff + 16), c255, c32894, cFFFF);
                        var packed = Avx2.Permute4x64(
                            Avx2.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16()).AsInt64(),
                            0xD8).AsByte();
                        Avx2.Shuffle(packed, s_rgbaToBgraMask256).StoreUnsafe(ref dstRef, dOff);
                    }
                }

                if (Sse2.IsSupported && pixelCount - i >= 4)
                {
                    var c255 = Vector128.Create((ushort)255);
                    var c32894 = Vector128.Create((ushort)32894);
                    var cFFFF = Vector128.Create((ushort)0xFFFF);
                    int limit = pixelCount - 4;
                    if (Ssse3.IsSupported)
                    {
                        for (; i <= limit; i += 4)
                        {
                            nuint sOff = (nuint)i * 4;
                            nuint dOff = (nuint)i * 4;
                            var d0 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                            var d1 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 8), c255, c32894, cFFFF);
                            var packed = Sse2.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16());
                            Ssse3.Shuffle(packed, s_rgbaToBgraMask128).StoreUnsafe(ref dstRef, dOff);
                        }
                    }
                    else
                    {
                        for (; i <= limit; i += 4)
                        {
                            nuint sOff = (nuint)i * 4;
                            nuint dOff = (nuint)i * 4;
                            var d0 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff), c255, c32894, cFFFF);
                            var d1 = Downscale16To8_128(Vector128.LoadUnsafe(ref srcU16, sOff + 8), c255, c32894, cFFFF);
                            var packed = Sse2.PackUnsignedSaturate(d0.AsInt16(), d1.AsInt16());
                            Vector128.Shuffle(packed, s_rgbaToBgraMask128).StoreUnsafe(ref dstRef, dOff);
                        }
                    }
                }
                else if (AdvSimd.Arm64.IsSupported && pixelCount - i >= 4)
                {
                    var bias = Vector128.Create(32895u);
                    int limit = pixelCount - 4;
                    for (; i <= limit; i += 4)
                    {
                        nuint sOff = (nuint)i * 4;
                        nuint dOff = (nuint)i * 4;
                        var packed = Downscale16UshortsToBytes128(
                            Vector128.LoadUnsafe(ref srcU16, sOff),
                            Vector128.LoadUnsafe(ref srcU16, sOff + 8),
                            bias);
                        AdvSimd.Arm64.VectorTableLookup(packed, s_rgbaToBgraMask128).StoreUnsafe(ref dstRef, dOff);
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int s = i * 8;
                int o = i * 4;
                dst[o] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 4, 2)));
                dst[o + 1] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 2, 2)));
                dst[o + 2] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2)));
                dst[o + 3] = DownScale16To8(BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 6, 2)));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Downscale16UshortsToBytes128(Vector128<ushort> v0, Vector128<ushort> v1, Vector128<uint> bias)
        {
            var (lo0, hi0) = Vector128.Widen(v0);
            var (lo1, hi1) = Vector128.Widen(v1);
            var r0 = (((lo0 << 8) - lo0) + bias) >> 16;
            var r1 = (((hi0 << 8) - hi0) + bias) >> 16;
            var r2 = (((lo1 << 8) - lo1) + bias) >> 16;
            var r3 = (((hi1 << 8) - hi1) + bias) >> 16;
            var n0 = Vector128.Narrow(r0, r1);
            var n1 = Vector128.Narrow(r2, r3);
            return Vector128.Narrow(n0, n1);
        }

        public static void SwapBytes16InPlace(Span<byte> data, bool forceScalar = false)
        {
            int byteCount = data.Length & ~1;
            if (byteCount <= 0)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)byteCount;

            if (!forceScalar)
            {
                ref byte dataRef = ref MemoryMarshal.GetReference(data);

                if (Avx512BW.IsSupported && count >= 64)
                {
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var v = Vector512.LoadUnsafe(ref dataRef, i);
                        Avx512BW.Shuffle(v, s_swap16Mask512).StoreUnsafe(ref dataRef, i);
                    }
                }

                if (Avx2.IsSupported && count - i >= 32)
                {
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var v = Vector256.LoadUnsafe(ref dataRef, i);
                        Avx2.Shuffle(v, s_swap16Mask256).StoreUnsafe(ref dataRef, i);
                    }
                }
                else if (Vector256.IsHardwareAccelerated && count - i >= 32)
                {
                    ref ushort wordRef = ref Unsafe.As<byte, ushort>(ref dataRef);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        nuint wi = i >> 1;
                        var v = Vector256.LoadUnsafe(ref wordRef, wi);
                        ((v >> 8) | (v << 8)).StoreUnsafe(ref wordRef, wi);
                    }
                }

                if (Ssse3.IsSupported && count - i >= 16)
                {
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref dataRef, i);
                        Ssse3.Shuffle(v, s_swap16Mask128).StoreUnsafe(ref dataRef, i);
                    }
                }
                else if (AdvSimd.IsSupported && count - i >= 16)
                {
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref dataRef, i);
                        AdvSimd.ReverseElement8(v.AsUInt16()).AsByte().StoreUnsafe(ref dataRef, i);
                    }
                }
                else if ((Sse2.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 16)
                {
                    ref ushort wordRef = ref Unsafe.As<byte, ushort>(ref dataRef);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        nuint wi = i >> 1;
                        var v = Vector128.LoadUnsafe(ref wordRef, wi);
                        ((v >> 8) | (v << 8)).StoreUnsafe(ref wordRef, wi);
                    }
                }
            }

            var words = MemoryMarshal.Cast<byte, ushort>(data.Slice((int)i, byteCount - (int)i));
            for (int w = 0; w < words.Length; w++)
            {
                words[w] = BinaryPrimitives.ReverseEndianness(words[w]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte ClampByte(int x)
            => (byte)(x > 255 ? 255 : (x < 0 ? 0 : x));

        public static bool DecodeYUY2(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, bool forceScalar = false)
        {
            if (width <= 0 || height <= 0)
            {
                return true;
            }

            int halfWidth = width / 2;
            bool hasTrailingOddPixel = (width & 1) != 0;
            int srcRowStride = halfWidth * 4 + (hasTrailingOddPixel ? 2 : 0);
            int dstRowStride = width * 4;
            if ((long)srcRowStride * height > src.Length || (long)dstRowStride * height > dst.Length)
            {
                return false;
            }

            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            bool useSimd = !forceScalar && BitConverter.IsLittleEndian;

            for (int j = 0; j < height; j++)
            {
                int rowSrcStart = j * srcRowStride;
                int rowDstStart = j * dstRowStride;
                int pairIdx = 0;

                if (useSimd)
                {
                    ref uint srcU32 = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref srcRef, rowSrcStart));
                    ref int dstI32 = ref Unsafe.As<byte, int>(ref Unsafe.Add(ref dstRef, rowDstStart));

                    if (Avx2.IsSupported && halfWidth >= 8)
                    {
                        var maskFF = Vector256.Create(0xFFu);
                        var v16 = Vector256.Create(16);
                        var v128 = Vector256.Create(128);
                        var v298 = Vector256.Create(298);
                        var v516 = Vector256.Create(516);
                        var v100 = Vector256.Create(100);
                        var v208 = Vector256.Create(208);
                        var v409 = Vector256.Create(409);
                        var zero = Vector256<int>.Zero;
                        var v255 = Vector256.Create(255);
                        var alpha = Vector256.Create(unchecked((int)0xFF000000));

                        int limit = halfWidth - 8;
                        for (; pairIdx <= limit; pairIdx += 8)
                        {
                            var p = Vector256.LoadUnsafe(ref srcU32, (nuint)pairIdx);
                            var y0 = (p & maskFF).AsInt32() - v16;
                            var d = ((p >> 8) & maskFF).AsInt32() - v128;
                            var y1 = ((p >> 16) & maskFF).AsInt32() - v16;
                            var e = (p >> 24).AsInt32() - v128;

                            var c0 = v298 * y0 + v128;
                            var c1 = v298 * y1 + v128;
                            var dB = v516 * d;
                            var deG = v100 * d + v208 * e;
                            var eR = v409 * e;

                            var b0 = Vector256.Min(Vector256.Max((c0 + dB) >> 8, zero), v255);
                            var g0 = Vector256.Min(Vector256.Max((c0 - deG) >> 8, zero), v255);
                            var r0 = Vector256.Min(Vector256.Max((c0 + eR) >> 8, zero), v255);
                            var px0 = b0 | (g0 << 8) | (r0 << 16) | alpha;

                            var b1 = Vector256.Min(Vector256.Max((c1 + dB) >> 8, zero), v255);
                            var g1 = Vector256.Min(Vector256.Max((c1 - deG) >> 8, zero), v255);
                            var r1 = Vector256.Min(Vector256.Max((c1 + eR) >> 8, zero), v255);
                            var px1 = b1 | (g1 << 8) | (r1 << 16) | alpha;

                            var lo = Avx2.UnpackLow(px0, px1);
                            var hi = Avx2.UnpackHigh(px0, px1);
                            Avx2.Permute2x128(lo, hi, 0x20).StoreUnsafe(ref dstI32, (nuint)(pairIdx * 2));
                            Avx2.Permute2x128(lo, hi, 0x31).StoreUnsafe(ref dstI32, (nuint)(pairIdx * 2 + 8));
                        }
                    }

                    if ((Sse2.IsSupported || AdvSimd.Arm64.IsSupported) && halfWidth - pairIdx >= 4)
                    {
                        var maskFF = Vector128.Create(0xFFu);
                        var v16 = Vector128.Create(16);
                        var v128 = Vector128.Create(128);
                        var v298 = Vector128.Create(298);
                        var v516 = Vector128.Create(516);
                        var v100 = Vector128.Create(100);
                        var v208 = Vector128.Create(208);
                        var v409 = Vector128.Create(409);
                        var zero = Vector128<int>.Zero;
                        var v255 = Vector128.Create(255);
                        var alpha = Vector128.Create(unchecked((int)0xFF000000));

                        int limit = halfWidth - 4;
                        for (; pairIdx <= limit; pairIdx += 4)
                        {
                            var p = Vector128.LoadUnsafe(ref srcU32, (nuint)pairIdx);
                            var y0 = (p & maskFF).AsInt32() - v16;
                            var d = ((p >> 8) & maskFF).AsInt32() - v128;
                            var y1 = ((p >> 16) & maskFF).AsInt32() - v16;
                            var e = (p >> 24).AsInt32() - v128;

                            var c0 = v298 * y0 + v128;
                            var c1 = v298 * y1 + v128;
                            var dB = v516 * d;
                            var deG = v100 * d + v208 * e;
                            var eR = v409 * e;

                            var b0 = Vector128.Min(Vector128.Max((c0 + dB) >> 8, zero), v255);
                            var g0 = Vector128.Min(Vector128.Max((c0 - deG) >> 8, zero), v255);
                            var r0 = Vector128.Min(Vector128.Max((c0 + eR) >> 8, zero), v255);
                            var px0 = b0 | (g0 << 8) | (r0 << 16) | alpha;

                            var b1 = Vector128.Min(Vector128.Max((c1 + dB) >> 8, zero), v255);
                            var g1 = Vector128.Min(Vector128.Max((c1 - deG) >> 8, zero), v255);
                            var r1 = Vector128.Min(Vector128.Max((c1 + eR) >> 8, zero), v255);
                            var px1 = b1 | (g1 << 8) | (r1 << 16) | alpha;

                            var lo = Sse2.IsSupported ? Sse2.UnpackLow(px0, px1) : AdvSimd.Arm64.ZipLow(px0, px1);
                            var hi = Sse2.IsSupported ? Sse2.UnpackHigh(px0, px1) : AdvSimd.Arm64.ZipHigh(px0, px1);
                            lo.StoreUnsafe(ref dstI32, (nuint)(pairIdx * 2));
                            hi.StoreUnsafe(ref dstI32, (nuint)(pairIdx * 2 + 4));
                        }
                    }
                }

                int pOff = rowSrcStart + pairIdx * 4;
                int oOff = rowDstStart + pairIdx * 8;
                int lastD = 0;
                int lastE = 0;
                if (pairIdx > 0 && hasTrailingOddPixel)
                {
                    lastD = src[rowSrcStart + (pairIdx - 1) * 4 + 1] - 128;
                    lastE = src[rowSrcStart + (pairIdx - 1) * 4 + 3] - 128;
                }

                for (; pairIdx < halfWidth; pairIdx++)
                {
                    int y0 = src[pOff++];
                    int u0 = src[pOff++];
                    int y1 = src[pOff++];
                    int v0 = src[pOff++];
                    int c = y0 - 16;
                    int d = u0 - 128;
                    int e = v0 - 128;
                    lastD = d;
                    lastE = e;
                    dst[oOff++] = ClampByte((298 * c + 516 * d + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c - 100 * d - 208 * e + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c + 409 * e + 128) >> 8);
                    dst[oOff++] = 255;
                    c = y1 - 16;
                    dst[oOff++] = ClampByte((298 * c + 516 * d + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c - 100 * d - 208 * e + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c + 409 * e + 128) >> 8);
                    dst[oOff++] = 255;
                }

                if (hasTrailingOddPixel)
                {
                    int y0 = src[pOff];
                    int c = y0 - 16;
                    dst[oOff++] = ClampByte((298 * c + 516 * lastD + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c - 100 * lastD - 208 * lastE + 128) >> 8);
                    dst[oOff++] = ClampByte((298 * c + 409 * lastE + 128) >> 8);
                    dst[oOff] = 255;
                }
            }

            return true;
        }

        public static void DecodeRHalf(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 2, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            byte[] lut = applyHdrToneMapping ? s_halfToReinhardSrgbU8Lut.Value : s_halfToLinearU8Lut.Value;
            int i = 0;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));
                ref byte lutRef = ref MemoryMarshal.GetReference(lut.AsSpan());

                int limit = pixelCount - 4;
                for (; i <= limit; i += 4)
                {
                    Unsafe.Add(ref dstU32, i) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, i)) << 16);
                    Unsafe.Add(ref dstU32, i + 1) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, i + 1)) << 16);
                    Unsafe.Add(ref dstU32, i + 2) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, i + 2)) << 16);
                    Unsafe.Add(ref dstU32, i + 3) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, i + 3)) << 16);
                }
            }

            for (; i < pixelCount; i++)
            {
                ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2));
                int o = i * 4;
                dst[o] = 0;
                dst[o + 1] = 0;
                dst[o + 2] = lut[bits];
                dst[o + 3] = 255;
            }
        }

        public static void DecodeRGHalf(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 4, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            byte[] lut = applyHdrToneMapping ? s_halfToReinhardSrgbU8Lut.Value : s_halfToLinearU8Lut.Value;
            int i = 0;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));
                ref byte lutRef = ref MemoryMarshal.GetReference(lut.AsSpan());

                int limit = pixelCount - 4;
                for (; i <= limit; i += 4)
                {
                    int s = i * 2;
                    Unsafe.Add(ref dstU32, i) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s)) << 16) | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 1)) << 8);
                    Unsafe.Add(ref dstU32, i + 1) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 2)) << 16) | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 3)) << 8);
                    Unsafe.Add(ref dstU32, i + 2) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 4)) << 16) | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 5)) << 8);
                    Unsafe.Add(ref dstU32, i + 3) = 0xFF000000u | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 6)) << 16) | ((uint)Unsafe.Add(ref lutRef, Unsafe.Add(ref srcU16, s + 7)) << 8);
                }
            }

            for (; i < pixelCount; i++)
            {
                int o = i * 4;
                ushort r = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(o, 2));
                ushort g = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(o + 2, 2));
                dst[o] = 0;
                dst[o + 1] = lut[g];
                dst[o + 2] = lut[r];
                dst[o + 3] = 255;
            }
        }

        public static void DecodeRGBAHalf(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 8, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            byte[] linearLut = s_halfToLinearU8Lut.Value;
            byte[] rgbLut = applyHdrToneMapping ? s_halfToReinhardSrgbU8Lut.Value : linearLut;
            int i = 0;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref ushort srcU16 = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));
                ref byte rgbRef = ref MemoryMarshal.GetReference(rgbLut.AsSpan());
                ref byte alphaRef = ref MemoryMarshal.GetReference(linearLut.AsSpan());

                int limit = pixelCount - 4;
                for (; i <= limit; i += 4)
                {
                    int s = i * 4;
                    Unsafe.Add(ref dstU32, i) =
                        (uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 2))
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 1)) << 8)
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s)) << 16)
                        | ((uint)Unsafe.Add(ref alphaRef, Unsafe.Add(ref srcU16, s + 3)) << 24);
                    Unsafe.Add(ref dstU32, i + 1) =
                        (uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 6))
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 5)) << 8)
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 4)) << 16)
                        | ((uint)Unsafe.Add(ref alphaRef, Unsafe.Add(ref srcU16, s + 7)) << 24);
                    Unsafe.Add(ref dstU32, i + 2) =
                        (uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 10))
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 9)) << 8)
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 8)) << 16)
                        | ((uint)Unsafe.Add(ref alphaRef, Unsafe.Add(ref srcU16, s + 11)) << 24);
                    Unsafe.Add(ref dstU32, i + 3) =
                        (uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 14))
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 13)) << 8)
                        | ((uint)Unsafe.Add(ref rgbRef, Unsafe.Add(ref srcU16, s + 12)) << 16)
                        | ((uint)Unsafe.Add(ref alphaRef, Unsafe.Add(ref srcU16, s + 15)) << 24);
                }
            }

            for (; i < pixelCount; i++)
            {
                int s = i * 8;
                int o = i * 4;
                ushort r = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2));
                ushort g = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 2, 2));
                ushort b = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 4, 2));
                ushort a = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s + 6, 2));
                dst[o] = rgbLut[b];
                dst[o + 1] = rgbLut[g];
                dst[o + 2] = rgbLut[r];
                dst[o + 3] = linearLut[a];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> FloatToByte256(Vector256<float> v)
        {
            var zero = Vector256<float>.Zero;
            var one = Vector256.Create(1f);
            var scale = Vector256.Create(255f);
            var magic = Vector256.Create(RoundMagicFloat);
            var magicBits = Vector256.Create(RoundMagicBits);

            var clamped = Vector256.ConditionalSelect(Vector256.GreaterThan(v, zero), v, zero);
            clamped = Vector256.Min(clamped, one);
            var rounded = (clamped * scale + magic).AsInt32() - magicBits;
            return rounded;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> FloatToByte128(Vector128<float> v)
        {
            var zero = Vector128<float>.Zero;
            var one = Vector128.Create(1f);
            var scale = Vector128.Create(255f);
            var magic = Vector128.Create(RoundMagicFloat);
            var magicBits = Vector128.Create(RoundMagicBits);

            var clamped = Vector128.ConditionalSelect(Vector128.GreaterThan(v, zero), v, zero);
            clamped = Vector128.Min(clamped, one);
            var rounded = (clamped * scale + magic).AsInt32() - magicBits;
            return rounded;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector256<int> ToneMapHdrToSrgbByte256(Vector256<float> v, float* pLut)
        {
            var zero = Vector256<float>.Zero;
            var one = Vector256.Create(1f);
            var posInf = Vector256.Create(float.PositiveInfinity);
            var threshold = Vector256.Create(SrgbLinearThreshold);
            var linearSlope = Vector256.Create(12.92f);
            var invRangeScaled = Vector256.Create(SrgbInvRangeScaled);
            var max4096 = Vector256.Create((float)SrgbLutIntervals);
            var maxIdx = Vector256.Create(SrgbLutIntervals - 1);
            var intOne = Vector256.Create(1);

            var safe = Vector256.ConditionalSelect(Vector256.GreaterThan(v, zero), v, zero);
            var mapped = safe / (one + safe);
            mapped = Vector256.ConditionalSelect(Vector256.Equals(safe, posInf), one, mapped);

            var linearSrgb = mapped * linearSlope;
            var u = (mapped - threshold) * invRangeScaled;
            u = Vector256.Min(Vector256.Max(u, zero), max4096);
            var idx = Vector256.Min(Avx.ConvertToVector256Int32WithTruncation(u), maxIdx);
            var frac = u - Vector256.ConvertToSingle(idx);

            var lo = Avx2.GatherVector256(pLut, idx, 4);
            var hi = Avx2.GatherVector256(pLut, idx + intOne, 4);
            var lutSrgb = lo + (hi - lo) * frac;

            var srgb = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(mapped, threshold), linearSrgb, lutSrgb);
            return FloatToByte256(srgb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> ToneMapHdrToSrgbByte128(Vector128<float> v, ReadOnlySpan<float> lut)
        {
            var zero = Vector128<float>.Zero;
            var one = Vector128.Create(1f);
            var posInf = Vector128.Create(float.PositiveInfinity);
            var threshold = Vector128.Create(SrgbLinearThreshold);
            var linearSlope = Vector128.Create(12.92f);
            var invRangeScaled = Vector128.Create(SrgbInvRangeScaled);
            var max4096 = Vector128.Create((float)SrgbLutIntervals);

            var safe = Vector128.ConditionalSelect(Vector128.GreaterThan(v, zero), v, zero);
            var mapped = safe / (one + safe);
            mapped = Vector128.ConditionalSelect(Vector128.Equals(safe, posInf), one, mapped);

            var linearSrgb = mapped * linearSlope;
            var u = Vector128.Min(Vector128.Max((mapped - threshold) * invRangeScaled, zero), max4096);

            ref float lutRef = ref MemoryMarshal.GetReference(lut);
            float u0 = u.GetElement(0);
            float u1 = u.GetElement(1);
            float u2 = u.GetElement(2);
            float u3 = u.GetElement(3);

            int i0 = Math.Min((int)u0, SrgbLutIntervals - 1);
            int i1 = Math.Min((int)u1, SrgbLutIntervals - 1);
            int i2 = Math.Min((int)u2, SrgbLutIntervals - 1);
            int i3 = Math.Min((int)u3, SrgbLutIntervals - 1);

            float lo0 = Unsafe.Add(ref lutRef, i0);
            float lo1 = Unsafe.Add(ref lutRef, i1);
            float lo2 = Unsafe.Add(ref lutRef, i2);
            float lo3 = Unsafe.Add(ref lutRef, i3);

            var lo = Vector128.Create(lo0, lo1, lo2, lo3);
            var hi = Vector128.Create(
                Unsafe.Add(ref lutRef, i0 + 1),
                Unsafe.Add(ref lutRef, i1 + 1),
                Unsafe.Add(ref lutRef, i2 + 1),
                Unsafe.Add(ref lutRef, i3 + 1));
            var frac = u - Vector128.Create((float)i0, (float)i1, (float)i2, (float)i3);
            var lutSrgb = lo + (hi - lo) * frac;

            var srgb = Vector128.ConditionalSelect(Vector128.LessThanOrEqual(mapped, threshold), linearSrgb, lutSrgb);
            return FloatToByte128(srgb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PackBytes8FromVector256Int32(Vector256<int> values)
        {
            var p16 = Sse2.PackSignedSaturate(values.GetLower(), values.GetUpper());
            var p8 = Sse2.PackUnsignedSaturate(p16, p16);
            return p8.AsUInt64().ToScalar();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint PackBytes4FromVector128Int32(Vector128<int> values)
        {
            if (Sse2.IsSupported)
            {
                var p16 = Sse2.PackSignedSaturate(values, values);
                var p8 = Sse2.PackUnsignedSaturate(p16, p16);
                return p8.AsUInt32().ToScalar();
            }

            return (uint)(values.GetElement(0) & 0xFF)
                 | ((uint)(values.GetElement(1) & 0xFF) << 8)
                 | ((uint)(values.GetElement(2) & 0xFF) << 16)
                 | ((uint)(values.GetElement(3) & 0xFF) << 24);
        }

        public static unsafe void DecodeRFloat(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 4, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ReadOnlySpan<float> srcF = MemoryMarshal.Cast<byte, float>(src.Slice(0, pixelCount * 4));
                ref float srcRef = ref MemoryMarshal.GetReference(srcF);
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx2.IsSupported && pixelCount >= 8)
                {
                    var alpha = Vector256.Create(0xFF000000u);
                    fixed (float* pLut = s_linearToSrgbFloatLut.Value)
                    {
                        int limit = pixelCount - 8;
                        for (; i <= limit; i += 8)
                        {
                            var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                            var r = (applyHdrToneMapping ? ToneMapHdrToSrgbByte256(v, pLut) : FloatToByte256(v)).AsUInt32();
                            ((r << 16) | alpha).StoreUnsafe(ref dstU32, (nuint)i);
                        }
                    }
                }

                if (Vector128.IsHardwareAccelerated && pixelCount - i >= 4)
                {
                    var alpha = Vector128.Create(0xFF000000u);
                    ReadOnlySpan<float> lutSpan = s_linearToSrgbFloatLut.Value;
                    int limit = pixelCount - 4;
                    for (; i <= limit; i += 4)
                    {
                        var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                        var r = (applyHdrToneMapping ? ToneMapHdrToSrgbByte128(v, lutSpan) : FloatToByte128(v)).AsUInt32();
                        ((r << 16) | alpha).StoreUnsafe(ref dstU32, (nuint)i);
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int o = i * 4;
                float r = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(o, 4));
                dst[o] = 0;
                dst[o + 1] = 0;
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = 255;
            }
        }

        public static unsafe void DecodeRGFloat(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 8, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ReadOnlySpan<float> srcF = MemoryMarshal.Cast<byte, float>(src.Slice(0, pixelCount * 8));
                ref float srcRef = ref MemoryMarshal.GetReference(srcF);
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));

                if (Avx2.IsSupported && pixelCount >= 4)
                {
                    var alpha = Vector256.Create(0xFF000000u);
                    fixed (float* pLut = s_linearToSrgbFloatLut.Value)
                    {
                        int limit = pixelCount - 4;
                        for (; i <= limit; i += 4)
                        {
                            var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i * 2);
                            var c = (applyHdrToneMapping ? ToneMapHdrToSrgbByte256(v, pLut) : FloatToByte256(v)).AsUInt32();
                            var g = Avx2.ShiftRightLogical128BitLane(c.AsByte(), 4).AsUInt32() << 8;
                            var combined = (c << 16) | g | alpha;
                            Avx2.PermuteVar8x32(combined.AsInt32(), s_evenLanesPermute256.AsInt32()).AsUInt32().GetLower().StoreUnsafe(ref dstU32, (nuint)i);
                        }
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int s = i * 8;
                int o = i * 4;
                float r = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s, 4));
                float g = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 4, 4));
                dst[o] = 0;
                dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = 255;
            }
        }

        public static unsafe void DecodeRGBFloat(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 12, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
            {
                ReadOnlySpan<float> srcF = MemoryMarshal.Cast<byte, float>(src.Slice(0, pixelCount * 12));
                ref float srcRef = ref MemoryMarshal.GetReference(srcF);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                Span<byte> rgb24 = stackalloc byte[24];
                ref byte rgb24Ref = ref MemoryMarshal.GetReference(rgb24);

                fixed (float* pLut = s_linearToSrgbFloatLut.Value)
                {
                    int limit = pixelCount - 8;
                    for (; i <= limit; i += 8)
                    {
                        nuint fOff = (nuint)i * 3;
                        var v0 = Vector256.LoadUnsafe(ref srcRef, fOff);
                        var v1 = Vector256.LoadUnsafe(ref srcRef, fOff + 8);
                        var v2 = Vector256.LoadUnsafe(ref srcRef, fOff + 16);

                        var c0 = applyHdrToneMapping ? ToneMapHdrToSrgbByte256(v0, pLut) : FloatToByte256(v0);
                        var c1 = applyHdrToneMapping ? ToneMapHdrToSrgbByte256(v1, pLut) : FloatToByte256(v1);
                        var c2 = applyHdrToneMapping ? ToneMapHdrToSrgbByte256(v2, pLut) : FloatToByte256(v2);

                        Unsafe.WriteUnaligned(ref rgb24Ref, PackBytes8FromVector256Int32(c0));
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref rgb24Ref, 8), PackBytes8FromVector256Int32(c1));
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref rgb24Ref, 16), PackBytes8FromVector256Int32(c2));

                        var b0 = Vector128.LoadUnsafe(ref rgb24Ref, 0);
                        var b1 = Vector128.Create(
                            Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rgb24Ref, 12)),
                            (ulong)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rgb24Ref, 20))).AsByte();
                        (Ssse3.Shuffle(b0, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, (nuint)i * 4);
                        (Ssse3.Shuffle(b1, s_rgb24Mask128) | s_opaqueAlphaBytes128).StoreUnsafe(ref dstRef, (nuint)i * 4 + 16);
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int s = i * 12;
                int o = i * 4;
                float r = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s, 4));
                float g = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 4, 4));
                float b = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 8, 4));
                dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = 255;
            }
        }

        public static void DecodeRGBAFloat(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 16, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            if (BitConverter.IsLittleEndian)
            {
                Decode4ChannelFloatCore(MemoryMarshal.Cast<byte, float>(src.Slice(0, pixelCount * 16)), dst, isArgb: false, applyHdrToneMapping, forceScalar);
                return;
            }

            for (int i = 0; i < pixelCount; i++)
            {
                int s = i * 16;
                int o = i * 4;
                float r = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s, 4));
                float g = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 4, 4));
                float b = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 8, 4));
                float a = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 12, 4));
                dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = FloatToByte(a);
            }
        }

        public static void DecodeARGBFloat(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 16, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            if (BitConverter.IsLittleEndian)
            {
                Decode4ChannelFloatCore(MemoryMarshal.Cast<byte, float>(src.Slice(0, pixelCount * 16)), dst, isArgb: true, applyHdrToneMapping, forceScalar);
                return;
            }

            for (int i = 0; i < pixelCount; i++)
            {
                int s = i * 16;
                int o = i * 4;
                float a = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s, 4));
                float r = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 4, 4));
                float g = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 8, 4));
                float b = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(s + 12, 4));
                dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = FloatToByte(a);
            }
        }

        public static void ConvertRgbaFloatToBgraToneMapped(ReadOnlySpan<float> rgbaFloats, Span<byte> bgraDst, bool forceScalar = false)
        {
            if (BitConverter.IsLittleEndian)
            {
                Decode4ChannelFloatCore(rgbaFloats, bgraDst, isArgb: false, applyHdrToneMapping: true, forceScalar);
                return;
            }

            int pixelCount = Math.Min(rgbaFloats.Length / 4, bgraDst.Length / 4);
            for (int i = 0; i < pixelCount; i++)
            {
                int s = i * 4;
                int o = i * 4;
                bgraDst[o] = ToneMapHdrToSrgbByte(rgbaFloats[s + 2]);
                bgraDst[o + 1] = ToneMapHdrToSrgbByte(rgbaFloats[s + 1]);
                bgraDst[o + 2] = ToneMapHdrToSrgbByte(rgbaFloats[s]);
                bgraDst[o + 3] = FloatToByte(rgbaFloats[s + 3]);
            }
        }

        private static unsafe void Decode4ChannelFloatCore(ReadOnlySpan<float> srcF, Span<byte> dst, bool isArgb, bool applyHdrToneMapping, bool forceScalar)
        {
            int pixelCount = Math.Min(srcF.Length / 4, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            int i = 0;
            if (!forceScalar)
            {
                ref float srcRef = ref MemoryMarshal.GetReference(srcF);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);

                if (Avx2.IsSupported && pixelCount >= 2)
                {
                    var permute = isArgb ? s_argbToBgraPermute256 : s_rgbaToBgraPermute256;
                    var alphaLaneMask = isArgb ? s_argbAlphaLaneMask256 : s_rgbaAlphaLaneMask256;
                    fixed (float* pLut = s_linearToSrgbFloatLut.Value)
                    {
                        int limit = pixelCount - 2;
                        for (; i <= limit; i += 2)
                        {
                            var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i * 4);
                            var lin = FloatToByte256(v);
                            var res = applyHdrToneMapping
                                ? Vector256.ConditionalSelect(alphaLaneMask, lin, ToneMapHdrToSrgbByte256(v, pLut))
                                : lin;
                            var swizzled = Avx2.PermuteVar8x32(res, permute);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nuint)i * 4), PackBytes8FromVector256Int32(swizzled));
                        }
                    }
                }

                if (Vector128.IsHardwareAccelerated && i < pixelCount)
                {
                    ReadOnlySpan<float> lutSpan = s_linearToSrgbFloatLut.Value;
                    var alphaLaneMask = isArgb
                        ? Vector128.Create(-1, 0, 0, 0)
                        : Vector128.Create(0, 0, 0, -1);
                    var shuffleMask = isArgb
                        ? Vector128.Create(3, 2, 1, 0)
                        : Vector128.Create(2, 1, 0, 3);

                    for (; i < pixelCount; i++)
                    {
                        var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i * 4);
                        var lin = FloatToByte128(v);
                        var res = applyHdrToneMapping
                            ? Vector128.ConditionalSelect(alphaLaneMask, lin, ToneMapHdrToSrgbByte128(v, lutSpan))
                            : lin;
                        var swizzled = Vector128.Shuffle(res, shuffleMask);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nuint)i * 4), PackBytes4FromVector128Int32(swizzled));
                    }
                    return;
                }
            }

            if (isArgb)
            {
                for (; i < pixelCount; i++)
                {
                    int s = i * 4;
                    int o = i * 4;
                    float a = srcF[s];
                    float r = srcF[s + 1];
                    float g = srcF[s + 2];
                    float b = srcF[s + 3];
                    dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                    dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                    dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                    dst[o + 3] = FloatToByte(a);
                }
            }
            else
            {
                for (; i < pixelCount; i++)
                {
                    int s = i * 4;
                    int o = i * 4;
                    float r = srcF[s];
                    float g = srcF[s + 1];
                    float b = srcF[s + 2];
                    float a = srcF[s + 3];
                    dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                    dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                    dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                    dst[o + 3] = FloatToByte(a);
                }
            }
        }

        public static unsafe void DecodeRGB9e5Float(ReadOnlySpan<byte> src, Span<byte> dst, bool applyHdrToneMapping, bool forceScalar = false)
        {
            int pixelCount = Math.Min(src.Length / 4, dst.Length / 4);
            if (pixelCount <= 0)
            {
                return;
            }

            ref float expRef = ref MemoryMarshal.GetReference(s_rgb9e5ExpTable.Value.AsSpan());
            int i = 0;

            if (!forceScalar && BitConverter.IsLittleEndian && Avx2.IsSupported && pixelCount >= 8)
            {
                ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));
                var mask9 = Vector256.Create(0x1FFu);
                var mask5 = Vector256.Create(0x1Fu);
                var alpha = Vector256.Create(0xFF000000u);

                fixed (float* pExp = s_rgb9e5ExpTable.Value)
                fixed (float* pLut = s_linearToSrgbFloatLut.Value)
                {
                    int limit = pixelCount - 8;
                    for (; i <= limit; i += 8)
                    {
                        var n = Vector256.LoadUnsafe(ref srcU32, (nuint)i);
                        var expIdx = ((n >> 27) & mask5).AsInt32();
                        var scale = Avx2.GatherVector256(pExp, expIdx, 4);
                        var r = Vector256.ConvertToSingle((n & mask9).AsInt32()) * scale;
                        var g = Vector256.ConvertToSingle(((n >> 9) & mask9).AsInt32()) * scale;
                        var b = Vector256.ConvertToSingle(((n >> 18) & mask9).AsInt32()) * scale;

                        Vector256<uint> rb, gb, bb;
                        if (applyHdrToneMapping)
                        {
                            bb = ToneMapHdrToSrgbByte256(b, pLut).AsUInt32();
                            gb = ToneMapHdrToSrgbByte256(g, pLut).AsUInt32();
                            rb = ToneMapHdrToSrgbByte256(r, pLut).AsUInt32();
                        }
                        else
                        {
                            bb = FloatToByte256(b).AsUInt32();
                            gb = FloatToByte256(g).AsUInt32();
                            rb = FloatToByte256(r).AsUInt32();
                        }

                        (bb | (gb << 8) | (rb << 16) | alpha).StoreUnsafe(ref dstU32, (nuint)i);
                    }
                }
            }

            for (; i < pixelCount; i++)
            {
                int o = i * 4;
                uint n = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(o, 4));
                float scalef = Unsafe.Add(ref expRef, (int)((n >> 27) & 0x1Fu));
                float b = ((n >> 18) & 0x1FFu) * scalef;
                float g = ((n >> 9) & 0x1FFu) * scalef;
                float r = (n & 0x1FFu) * scalef;
                dst[o] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(b) : FloatToByte(b);
                dst[o + 1] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(g) : FloatToByte(g);
                dst[o + 2] = applyHdrToneMapping ? ToneMapHdrToSrgbByte(r) : FloatToByte(r);
                dst[o + 3] = 255;
            }
        }

        public static bool UnpackNormalMapBgra32(Span<byte> bgra, TextureFormat format, bool forceUnpack = false, bool forceScalar = false)
            => UnpackNormalMapBgra32Core(
                bgra,
                format,
                isNormalMap: false,
                forceUnpack: forceUnpack,
                normalScale: 1f,
                flipGreen: false,
                explicitEncoding: null,
                forceScalar: forceScalar);

        public static bool UnpackNormalMapBgra32(
            Span<byte> bgra,
            TextureFormat format,
            bool isNormalMap,
            bool forceUnpack,
            float normalScale = 1f,
            bool flipGreen = false,
            NormalMapEncoding? explicitEncoding = null,
            bool forceScalar = false)
            => UnpackNormalMapBgra32Core(
                bgra,
                format,
                isNormalMap: isNormalMap,
                forceUnpack: forceUnpack,
                normalScale: normalScale,
                flipGreen: flipGreen,
                explicitEncoding: explicitEncoding,
                forceScalar: forceScalar,
                verifyEncodingFromPixels: false);

        internal static bool UnpackNormalMapBgra32(
            Span<byte> bgra,
            TextureFormat format,
            bool isNormalMap,
            bool forceUnpack,
            float normalScale,
            bool flipGreen,
            NormalMapEncoding? explicitEncoding,
            bool forceScalar,
            bool verifyEncodingFromPixels)
            => UnpackNormalMapBgra32Core(
                bgra,
                format,
                isNormalMap: isNormalMap,
                forceUnpack: forceUnpack,
                normalScale: normalScale,
                flipGreen: flipGreen,
                explicitEncoding: explicitEncoding,
                forceScalar: forceScalar,
                verifyEncodingFromPixels: verifyEncodingFromPixels);

        private static bool UnpackNormalMapBgra32Core(
            Span<byte> bgra,
            TextureFormat format,
            bool isNormalMap,
            bool forceUnpack,
            float normalScale,
            bool flipGreen,
            NormalMapEncoding? explicitEncoding,
            bool forceScalar,
            bool verifyEncodingFromPixels = false)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0)
            {
                return false;
            }

            float safeScale = float.IsFinite(normalScale) ? normalScale : 1f;
            bool modifyScaleOrFlip = MathF.Abs(safeScale - 1f) > 1e-6f || flipGreen;
            var slice = bgra.Slice(0, byteCount);

            NormalMapEncoding encoding = ResolveEffectiveNormalEncoding(slice, format, isNormalMap, forceUnpack, explicitEncoding, verifyEncodingFromPixels);
            if (encoding == NormalMapEncoding.Unknown)
            {
                return false;
            }

            bool reconstructZ = encoding is NormalMapEncoding.Dxt5nm
                or NormalMapEncoding.Bc5UnsignedRg
                or NormalMapEncoding.Bc5SignedRg
                or NormalMapEncoding.EacRg
                or NormalMapEncoding.EacSignedRg
                or NormalMapEncoding.AstcAg;

            if (!reconstructZ && !modifyScaleOrFlip)
            {
                return false;
            }

            const float inv127_5 = 2f / 255f;
            const float inv127 = 1f / 127f;
            int pixelCount = byteCount / 4;
            int i = 0;

            bool isAgPacked = encoding is NormalMapEncoding.Dxt5nm or NormalMapEncoding.AstcAg;
            bool isUnsignedRgPacked = encoding is NormalMapEncoding.Bc5UnsignedRg or NormalMapEncoding.EacRg or NormalMapEncoding.EacSignedRg;
            bool isSignedBc5 = encoding == NormalMapEncoding.Bc5SignedRg;

            if (reconstructZ && !isSignedBc5 && !modifyScaleOrFlip)
            {
                int xShift = isAgPacked ? 24 : 16;
                if (!forceScalar && BitConverter.IsLittleEndian)
                {
                    ref uint pxRef = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(slice));

                    if (Vector256.IsHardwareAccelerated && pixelCount >= 8)
                    {
                        var maskFF = Vector256.Create(0xFFu);
                        var midMask = Vector256.Create(0x00FFFF00u);
                        var alpha = Vector256.Create(0xFF000000u);
                        var scaleVec = Vector256.Create(inv127_5);
                        var one = Vector256.Create(1f);
                        var half = Vector256.Create(0.5f);
                        var zero = Vector256<float>.Zero;

                        int limit = pixelCount - 8;
                        for (; i <= limit; i += 8)
                        {
                            var p = Vector256.LoadUnsafe(ref pxRef, (nuint)i);
                            var g = (p >> 8) & maskFF;
                            var xCh = (p >> xShift) & maskFF;

                            var nx = Vector256.ConvertToSingle(xCh.AsInt32()) * scaleVec - one;
                            var ny = Vector256.ConvertToSingle(g.AsInt32()) * scaleVec - one;
                            var nzSq = Vector256.Max(one - nx * nx - ny * ny, zero);
                            var nz = Vector256.Sqrt(nzSq);
                            var bz = FloatToByte256(nz * half + half).AsUInt32();

                            var outPx = isAgPacked
                                ? (bz | (g << 8) | (xCh << 16) | alpha)
                                : ((p & midMask) | bz | alpha);
                            outPx.StoreUnsafe(ref pxRef, (nuint)i);
                        }
                    }

                    if (Vector128.IsHardwareAccelerated && pixelCount - i >= 4)
                    {
                        var maskFF = Vector128.Create(0xFFu);
                        var midMask = Vector128.Create(0x00FFFF00u);
                        var alpha = Vector128.Create(0xFF000000u);
                        var scaleVec = Vector128.Create(inv127_5);
                        var one = Vector128.Create(1f);
                        var half = Vector128.Create(0.5f);
                        var zero = Vector128<float>.Zero;

                        int limit = pixelCount - 4;
                        for (; i <= limit; i += 4)
                        {
                            var p = Vector128.LoadUnsafe(ref pxRef, (nuint)i);
                            var g = (p >> 8) & maskFF;
                            var xCh = (p >> xShift) & maskFF;

                            var nx = Vector128.ConvertToSingle(xCh.AsInt32()) * scaleVec - one;
                            var ny = Vector128.ConvertToSingle(g.AsInt32()) * scaleVec - one;
                            var nzSq = Vector128.Max(one - nx * nx - ny * ny, zero);
                            var nz = Vector128.Sqrt(nzSq);
                            var bz = FloatToByte128(nz * half + half).AsUInt32();

                            var outPx = isAgPacked
                                ? (bz | (g << 8) | (xCh << 16) | alpha)
                                : ((p & midMask) | bz | alpha);
                            outPx.StoreUnsafe(ref pxRef, (nuint)i);
                        }
                    }
                }

                if (isAgPacked)
                {
                    for (; i < pixelCount; i++)
                    {
                        int o = i * 4;
                        byte g = slice[o + 1];
                        byte a = slice[o + 3];
                        float nx = a * inv127_5 - 1f;
                        float ny = g * inv127_5 - 1f;
                        float nzSq = 1f - nx * nx - ny * ny;
                        float nz = nzSq > 0f ? MathF.Sqrt(nzSq) : 0f;
                        slice[o] = FloatToByte(nz * 0.5f + 0.5f);
                        slice[o + 1] = g;
                        slice[o + 2] = a;
                        slice[o + 3] = 255;
                    }
                }
                else
                {
                    for (; i < pixelCount; i++)
                    {
                        int o = i * 4;
                        byte g = slice[o + 1];
                        byte r = slice[o + 2];
                        float nx = r * inv127_5 - 1f;
                        float ny = g * inv127_5 - 1f;
                        float nzSq = 1f - nx * nx - ny * ny;
                        float nz = nzSq > 0f ? MathF.Sqrt(nzSq) : 0f;
                        slice[o] = FloatToByte(nz * 0.5f + 0.5f);
                        slice[o + 3] = 255;
                    }
                }

                return true;
            }

            if (reconstructZ && !isSignedBc5 && modifyScaleOrFlip)
            {
                int xShift = isAgPacked ? 24 : 16;
                float ySign = flipGreen ? -1f : 1f;

                if (!forceScalar && BitConverter.IsLittleEndian)
                {
                    ref uint pxRef = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(slice));

                    if (Vector256.IsHardwareAccelerated && pixelCount >= 8)
                    {
                        var maskFF = Vector256.Create(0xFFu);
                        var alpha = Vector256.Create(0xFF000000u);
                        var scale255 = Vector256.Create(inv127_5);
                        var one = Vector256.Create(1f);
                        var half = Vector256.Create(0.5f);
                        var zero = Vector256<float>.Zero;
                        var nScale = Vector256.Create(safeScale);
                        var nySign = Vector256.Create(ySign);
                        var eps = Vector256.Create(1e-12f);
                        var posInf = Vector256.Create(float.PositiveInfinity);

                        int limit = pixelCount - 8;
                        for (; i <= limit; i += 8)
                        {
                            var p = Vector256.LoadUnsafe(ref pxRef, (nuint)i);
                            var g = (p >> 8) & maskFF;
                            var xCh = (p >> xShift) & maskFF;

                            var rawX = Vector256.ConvertToSingle(xCh.AsInt32()) * scale255 - one;
                            var rawY = Vector256.ConvertToSingle(g.AsInt32()) * scale255 - one;
                            var baseZ = Vector256.Sqrt(Vector256.Max(one - rawX * rawX - rawY * rawY, zero));

                            var nx = rawX * nScale;
                            var ny = rawY * nScale * nySign;
                            var lenSq = nx * nx + ny * ny + baseZ * baseZ;
                            var validLen = Vector256.BitwiseAnd(Vector256.GreaterThan(lenSq, eps), Vector256.LessThan(lenSq, posInf));
                            var invLen = Vector256.ConditionalSelect(validLen, one / Vector256.Sqrt(lenSq), zero);
                            nx *= invLen;
                            ny *= invLen;
                            var nz = Vector256.ConditionalSelect(validLen, baseZ * invLen, one);

                            var bx = FloatToByte256(nx * half + half).AsUInt32();
                            var by = FloatToByte256(ny * half + half).AsUInt32();
                            var bz = FloatToByte256(nz * half + half).AsUInt32();

                            var outPx = bz | (by << 8) | (bx << 16) | alpha;
                            outPx.StoreUnsafe(ref pxRef, (nuint)i);
                        }
                    }

                    if (Vector128.IsHardwareAccelerated && pixelCount - i >= 4)
                    {
                        var maskFF = Vector128.Create(0xFFu);
                        var alpha = Vector128.Create(0xFF000000u);
                        var scale255 = Vector128.Create(inv127_5);
                        var one = Vector128.Create(1f);
                        var half = Vector128.Create(0.5f);
                        var zero = Vector128<float>.Zero;
                        var nScale = Vector128.Create(safeScale);
                        var nySign = Vector128.Create(ySign);
                        var eps = Vector128.Create(1e-12f);
                        var posInf = Vector128.Create(float.PositiveInfinity);

                        int limit = pixelCount - 4;
                        for (; i <= limit; i += 4)
                        {
                            var p = Vector128.LoadUnsafe(ref pxRef, (nuint)i);
                            var g = (p >> 8) & maskFF;
                            var xCh = (p >> xShift) & maskFF;

                            var rawX = Vector128.ConvertToSingle(xCh.AsInt32()) * scale255 - one;
                            var rawY = Vector128.ConvertToSingle(g.AsInt32()) * scale255 - one;
                            var baseZ = Vector128.Sqrt(Vector128.Max(one - rawX * rawX - rawY * rawY, zero));

                            var nx = rawX * nScale;
                            var ny = rawY * nScale * nySign;
                            var lenSq = nx * nx + ny * ny + baseZ * baseZ;
                            var validLen = Vector128.BitwiseAnd(Vector128.GreaterThan(lenSq, eps), Vector128.LessThan(lenSq, posInf));
                            var invLen = Vector128.ConditionalSelect(validLen, one / Vector128.Sqrt(lenSq), zero);
                            nx *= invLen;
                            ny *= invLen;
                            var nz = Vector128.ConditionalSelect(validLen, baseZ * invLen, one);

                            var bx = FloatToByte128(nx * half + half).AsUInt32();
                            var by = FloatToByte128(ny * half + half).AsUInt32();
                            var bz = FloatToByte128(nz * half + half).AsUInt32();

                            var outPx = bz | (by << 8) | (bx << 16) | alpha;
                            outPx.StoreUnsafe(ref pxRef, (nuint)i);
                        }
                    }
                }

                for (; i < pixelCount; i++)
                {
                    int o = i * 4;
                    byte xByte = isAgPacked ? slice[o + 3] : slice[o + 2];
                    byte yByte = slice[o + 1];
                    float rawX = xByte * inv127_5 - 1f;
                    float rawY = yByte * inv127_5 - 1f;
                    float baseZSq = 1f - rawX * rawX - rawY * rawY;
                    float baseZ = baseZSq > 0f ? MathF.Sqrt(baseZSq) : 0f;
                    WriteNormalizedNormal(slice, o, rawX * safeScale, rawY * safeScale * ySign, baseZ);
                }

                return true;
            }

            if (isSignedBc5)
            {
                float ySign = flipGreen ? -1f : 1f;
                for (; i < pixelCount; i++)
                {
                    int o = i * 4;
                    float rawX = Math.Clamp((sbyte)slice[o + 2] * inv127, -1f, 1f);
                    float rawY = Math.Clamp((sbyte)slice[o + 1] * inv127, -1f, 1f);
                    float baseZSq = 1f - rawX * rawX - rawY * rawY;
                    float baseZ = baseZSq > 0f ? MathF.Sqrt(baseZSq) : 0f;
                    if (modifyScaleOrFlip)
                    {
                        WriteNormalizedNormal(slice, o, rawX * safeScale, rawY * safeScale * ySign, baseZ);
                    }
                    else
                    {
                        slice[o] = FloatToByte(baseZ * 0.5f + 0.5f);
                        slice[o + 1] = FloatToByte(rawY * 0.5f + 0.5f);
                        slice[o + 2] = FloatToByte(rawX * 0.5f + 0.5f);
                        slice[o + 3] = 255;
                    }
                }
                return true;
            }

            if (isUnsignedRgPacked)
            {
                return false;
            }

            // TangentRgb / ObjectSpaceRgb with explicit normalScale or flipGreen.
            float rgbYSign = flipGreen ? -1f : 1f;
            bool isObjectSpace = encoding == NormalMapEncoding.ObjectSpaceRgb;
            for (; i < pixelCount; i++)
            {
                int o = i * 4;
                float rawX = slice[o + 2] * inv127_5 - 1f;
                float rawY = slice[o + 1] * inv127_5 - 1f;
                float rawZ = slice[o] * inv127_5 - 1f;
                float nx = isObjectSpace ? rawX : rawX * safeScale;
                float ny = (isObjectSpace ? rawY : rawY * safeScale) * rgbYSign;
                WriteNormalizedNormal(slice, o, nx, ny, rawZ);
            }

            return true;
        }

        private static NormalMapEncoding ResolveEffectiveNormalEncoding(
            ReadOnlySpan<byte> bgra,
            TextureFormat format,
            bool isNormalMap,
            bool forceUnpack,
            NormalMapEncoding? explicitEncoding,
            bool verifyEncodingFromPixels = false)
        {
            if (explicitEncoding.HasValue && explicitEncoding.Value != NormalMapEncoding.Unknown)
            {
                if (verifyEncodingFromPixels)
                {
                    if (explicitEncoding.Value == NormalMapEncoding.Dxt5nm && !Texture2DConverter.IsLikelyDxt5NormalMap(bgra))
                    {
                        return NormalMapEncoding.TangentRgb;
                    }
                    if (explicitEncoding.Value == NormalMapEncoding.AstcAg && !NormalMapReconstruction.IsLikelyAstcAgNormalMap(bgra))
                    {
                        return NormalMapEncoding.TangentRgb;
                    }
                }
                return explicitEncoding.Value;
            }

            if (format is TextureFormat.DXT5 or TextureFormat.DXT5Crunched)
            {
                if (forceUnpack || Texture2DConverter.IsLikelyDxt5NormalMap(bgra))
                {
                    return NormalMapEncoding.Dxt5nm;
                }
                return NormalMapEncoding.Unknown;
            }

            if (format == TextureFormat.BC5)
            {
                return (isNormalMap || forceUnpack) ? NormalMapEncoding.Bc5UnsignedRg : NormalMapEncoding.Unknown;
            }

            if (format == TextureFormat.EAC_RG)
            {
                return (isNormalMap || forceUnpack) ? NormalMapEncoding.EacRg : NormalMapEncoding.Unknown;
            }

            if (format == TextureFormat.EAC_RG_SIGNED)
            {
                return (isNormalMap || forceUnpack) ? NormalMapEncoding.EacSignedRg : NormalMapEncoding.Unknown;
            }

            if (NormalMapReconstruction.IsAstcFormat(format))
            {
                if (!isNormalMap && !forceUnpack)
                {
                    return NormalMapEncoding.Unknown;
                }

                if (forceUnpack || NormalMapReconstruction.IsLikelyAstcAgNormalMap(bgra))
                {
                    return NormalMapEncoding.AstcAg;
                }

                return NormalMapEncoding.TangentRgb;
            }

            return isNormalMap ? NormalMapEncoding.TangentRgb : NormalMapEncoding.Unknown;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteNormalizedNormal(Span<byte> bgra, int offset, float nx, float ny, float nz)
        {
            float lenSq = nx * nx + ny * ny + nz * nz;
            if (lenSq > 1e-12f && float.IsFinite(lenSq))
            {
                float invLen = 1f / MathF.Sqrt(lenSq);
                nx *= invLen;
                ny *= invLen;
                nz *= invLen;
            }
            else
            {
                nx = 0f;
                ny = 0f;
                nz = 1f;
            }

            bgra[offset] = FloatToByte(nz * 0.5f + 0.5f);
            bgra[offset + 1] = FloatToByte(ny * 0.5f + 0.5f);
            bgra[offset + 2] = FloatToByte(nx * 0.5f + 0.5f);
            bgra[offset + 3] = 255;
        }

        public static bool HasNonOpaqueAlpha(ReadOnlySpan<byte> bgra, bool forceScalar = false)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0)
            {
                return false;
            }

            nuint i = 0;
            nuint count = (nuint)byteCount;
            ref byte baseRef = ref MemoryMarshal.GetReference(bgra);

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                const uint AlphaMask = 0xFF000000u;

                if (Vector512.IsHardwareAccelerated && count >= 128)
                {
                    var mask = Vector512.Create(AlphaMask);
                    nuint limit = count - 128;
                    for (; i <= limit; i += 128)
                    {
                        var v0 = Vector512.LoadUnsafe(ref baseRef, i).AsUInt32();
                        var v1 = Vector512.LoadUnsafe(ref baseRef, i + 64).AsUInt32();
                        if (!Vector512.EqualsAll(v0 & v1 & mask, mask))
                        {
                            return true;
                        }
                    }
                }

                if (Vector512.IsHardwareAccelerated && count - i >= 64)
                {
                    var mask = Vector512.Create(AlphaMask);
                    var v = Vector512.LoadUnsafe(ref baseRef, i).AsUInt32();
                    if (!Vector512.EqualsAll(v & mask, mask))
                    {
                        return true;
                    }
                    i += 64;
                }

                if (Vector256.IsHardwareAccelerated && count - i >= 32)
                {
                    var mask = Vector256.Create(AlphaMask);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var v = Vector256.LoadUnsafe(ref baseRef, i).AsUInt32();
                        if (!Vector256.EqualsAll(v & mask, mask))
                        {
                            return true;
                        }
                    }
                }

                if (Vector128.IsHardwareAccelerated && count - i >= 16)
                {
                    var mask = Vector128.Create(AlphaMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref baseRef, i).AsUInt32();
                        if (!Vector128.EqualsAll(v & mask, mask))
                        {
                            return true;
                        }
                    }
                }
            }

            for (nuint o = i + 3; o < count; o += 4)
            {
                if (Unsafe.Add(ref baseRef, o) != 255)
                {
                    return true;
                }
            }

            return false;
        }

        public static void PremultiplyBgra(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int byteCount = Math.Min(src.Length, dst.Length) & ~3;
            if (byteCount == 0)
            {
                return;
            }

            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            if (!Unsafe.AreSame(ref srcRef, ref dstRef) && src.Slice(0, byteCount).Overlaps(dst.Slice(0, byteCount)))
            {
                byte[] temp = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    Span<byte> tempSpan = temp.AsSpan(0, byteCount);
                    PremultiplyBgraCore(src.Slice(0, byteCount), tempSpan, forceScalar);
                    tempSpan.CopyTo(dst);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(temp);
                }
                return;
            }

            PremultiplyBgraCore(src.Slice(0, byteCount), dst.Slice(0, byteCount), forceScalar);
        }

        private static void PremultiplyBgraCore(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar)
        {
            nuint i = 0;
            nuint count = (nuint)src.Length;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);

                if (Avx512BW.IsSupported && count >= 64)
                {
                    var bias = Vector512.Create((ushort)128);
                    var rgbMask = Vector512.Create(0x00FFFFFFu);
                    var alphaMask = Vector512.Create(0xFF000000u);
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var px = Vector512.LoadUnsafe(ref srcRef, i);
                        var aBytes = Avx512BW.Shuffle(px, s_alphaBroadcast512);
                        var (cLo, cHi) = Vector512.Widen(px);
                        var (aLo, aHi) = Vector512.Widen(aBytes);
                        var tLo = cLo * aLo + bias;
                        var tHi = cHi * aHi + bias;
                        var rLo = (tLo + (tLo >> 8)) >> 8;
                        var rHi = (tHi + (tHi >> 8)) >> 8;
                        var res = Vector512.Narrow(rLo, rHi);
                        ((res.AsUInt32() & rgbMask) | (px.AsUInt32() & alphaMask)).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }

                if (Avx2.IsSupported && count - i >= 32)
                {
                    var bias = Vector256.Create((ushort)128);
                    var rgbMask = Vector256.Create(0x00FFFFFFu);
                    var alphaMask = Vector256.Create(0xFF000000u);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var px = Vector256.LoadUnsafe(ref srcRef, i);
                        var aBytes = Avx2.Shuffle(px, s_alphaBroadcast256);
                        var (cLo, cHi) = Vector256.Widen(px);
                        var (aLo, aHi) = Vector256.Widen(aBytes);
                        var tLo = cLo * aLo + bias;
                        var tHi = cHi * aHi + bias;
                        var rLo = (tLo + (tLo >> 8)) >> 8;
                        var rHi = (tHi + (tHi >> 8)) >> 8;
                        var res = Vector256.Narrow(rLo, rHi);
                        ((res.AsUInt32() & rgbMask) | (px.AsUInt32() & alphaMask)).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }

                if ((Ssse3.IsSupported || AdvSimd.Arm64.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 16)
                {
                    var bias = Vector128.Create((ushort)128);
                    var rgbMask = Vector128.Create(0x00FFFFFFu);
                    var alphaMask = Vector128.Create(0xFF000000u);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var px = Vector128.LoadUnsafe(ref srcRef, i);
                        var aBytes = Ssse3.IsSupported
                            ? Ssse3.Shuffle(px, s_alphaBroadcast128)
                            : (AdvSimd.Arm64.IsSupported
                                ? AdvSimd.Arm64.VectorTableLookup(px, s_alphaBroadcast128)
                                : Vector128.Shuffle(px, s_alphaBroadcast128));
                        var (cLo, cHi) = Vector128.Widen(px);
                        var (aLo, aHi) = Vector128.Widen(aBytes);
                        var tLo = cLo * aLo + bias;
                        var tHi = cHi * aHi + bias;
                        var rLo = (tLo + (tLo >> 8)) >> 8;
                        var rHi = (tHi + (tHi >> 8)) >> 8;
                        var res = Vector128.Narrow(rLo, rHi);
                        ((res.AsUInt32() & rgbMask) | (px.AsUInt32() & alphaMask)).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }
            }

            for (int idx = (int)i; idx < src.Length; idx += 4)
            {
                int a = src[idx + 3];
                if (a == 255)
                {
                    dst[idx] = src[idx];
                    dst[idx + 1] = src[idx + 1];
                    dst[idx + 2] = src[idx + 2];
                    dst[idx + 3] = 255;
                }
                else if (a == 0)
                {
                    dst[idx] = 0;
                    dst[idx + 1] = 0;
                    dst[idx + 2] = 0;
                    dst[idx + 3] = 0;
                }
                else
                {
                    dst[idx] = (byte)((src[idx] * a + 127) / 255);
                    dst[idx + 1] = (byte)((src[idx + 1] * a + 127) / 255);
                    dst[idx + 2] = (byte)((src[idx + 2] * a + 127) / 255);
                    dst[idx + 3] = (byte)a;
                }
            }
        }

        public static void UnpremultiplyBgra(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar = false)
        {
            int byteCount = Math.Min(src.Length, dst.Length) & ~3;
            if (byteCount == 0)
            {
                return;
            }

            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            if (!Unsafe.AreSame(ref srcRef, ref dstRef) && src.Slice(0, byteCount).Overlaps(dst.Slice(0, byteCount)))
            {
                byte[] temp = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    Span<byte> tempSpan = temp.AsSpan(0, byteCount);
                    UnpremultiplyBgraCore(src.Slice(0, byteCount), tempSpan, forceScalar);
                    tempSpan.CopyTo(dst);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(temp);
                }
                return;
            }

            UnpremultiplyBgraCore(src.Slice(0, byteCount), dst.Slice(0, byteCount), forceScalar);
        }

        private static void UnpremultiplyBgraCore(ReadOnlySpan<byte> src, Span<byte> dst, bool forceScalar)
        {
            int i = 0;
            int byteCount = src.Length;

            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                byte[] lut = s_unpremulLut.Value;
                ref byte lutRef = ref MemoryMarshal.GetReference(lut.AsSpan());
                ref uint srcU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(src));
                ref uint dstU32 = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dst));
                int pixelCount = byteCount / 4;
                int p = 0;

                if (Vector256.IsHardwareAccelerated && pixelCount >= 8)
                {
                    var alphaMask = Vector256.Create(0xFF000000u);
                    int limit = pixelCount - 8;
                    for (; p <= limit; p += 8)
                    {
                        var v = Vector256.LoadUnsafe(ref srcU32, (nuint)p);
                        var masked = v & alphaMask;
                        if (Vector256.EqualsAll(masked, alphaMask))
                        {
                            v.StoreUnsafe(ref dstU32, (nuint)p);
                            continue;
                        }
                        if (Vector256.EqualsAll(masked, Vector256<uint>.Zero))
                        {
                            Vector256<uint>.Zero.StoreUnsafe(ref dstU32, (nuint)p);
                            continue;
                        }

                        for (int k = 0; k < 8; k++)
                        {
                            uint px = Unsafe.Add(ref srcU32, p + k);
                            uint a = px >> 24;
                            if (a == 255u)
                            {
                                Unsafe.Add(ref dstU32, p + k) = px;
                            }
                            else if (a == 0u)
                            {
                                Unsafe.Add(ref dstU32, p + k) = 0u;
                            }
                            else
                            {
                                int row = (int)(a << 8);
                                uint b = Unsafe.Add(ref lutRef, row | (int)(px & 0xFFu));
                                uint g = Unsafe.Add(ref lutRef, row | (int)((px >> 8) & 0xFFu));
                                uint r = Unsafe.Add(ref lutRef, row | (int)((px >> 16) & 0xFFu));
                                Unsafe.Add(ref dstU32, p + k) = b | (g << 8) | (r << 16) | (a << 24);
                            }
                        }
                    }
                }

                for (; p < pixelCount; p++)
                {
                    uint px = Unsafe.Add(ref srcU32, p);
                    uint a = px >> 24;
                    if (a == 255u)
                    {
                        Unsafe.Add(ref dstU32, p) = px;
                    }
                    else if (a == 0u)
                    {
                        Unsafe.Add(ref dstU32, p) = 0u;
                    }
                    else
                    {
                        int row = (int)(a << 8);
                        uint b = Unsafe.Add(ref lutRef, row | (int)(px & 0xFFu));
                        uint g = Unsafe.Add(ref lutRef, row | (int)((px >> 8) & 0xFFu));
                        uint r = Unsafe.Add(ref lutRef, row | (int)((px >> 16) & 0xFFu));
                        Unsafe.Add(ref dstU32, p) = b | (g << 8) | (r << 16) | (a << 24);
                    }
                }
                return;
            }

            for (; i < byteCount; i += 4)
            {
                int a = src[i + 3];
                if (a == 255)
                {
                    dst[i] = src[i];
                    dst[i + 1] = src[i + 1];
                    dst[i + 2] = src[i + 2];
                    dst[i + 3] = 255;
                }
                else if (a == 0)
                {
                    dst[i] = 0;
                    dst[i + 1] = 0;
                    dst[i + 2] = 0;
                    dst[i + 3] = 0;
                }
                else
                {
                    int half = a >> 1;
                    dst[i] = (byte)Math.Min(255, (src[i] * 255 + half) / a);
                    dst[i + 1] = (byte)Math.Min(255, (src[i + 1] * 255 + half) / a);
                    dst[i + 2] = (byte)Math.Min(255, (src[i + 2] * 255 + half) / a);
                    dst[i + 3] = (byte)a;
                }
            }
        }

        public static void ApplyLinearToSrgbLut(Span<byte> bgra, ReadOnlySpan<byte> lut256, bool forceScalar = false)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0 || lut256.Length < 256)
            {
                return;
            }

            int i = 0;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                ref uint pxRef = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(bgra));
                ref byte lutRef = ref MemoryMarshal.GetReference(lut256);
                int pixelCount = byteCount / 4;
                int p = 0;
                int limit = pixelCount - 4;
                for (; p <= limit; p += 4)
                {
                    uint p0 = Unsafe.Add(ref pxRef, p);
                    uint p1 = Unsafe.Add(ref pxRef, p + 1);
                    uint p2 = Unsafe.Add(ref pxRef, p + 2);
                    uint p3 = Unsafe.Add(ref pxRef, p + 3);
                    Unsafe.Add(ref pxRef, p) = (uint)Unsafe.Add(ref lutRef, p0 & 0xFFu) | ((uint)Unsafe.Add(ref lutRef, (p0 >> 8) & 0xFFu) << 8) | ((uint)Unsafe.Add(ref lutRef, (p0 >> 16) & 0xFFu) << 16) | (p0 & 0xFF000000u);
                    Unsafe.Add(ref pxRef, p + 1) = (uint)Unsafe.Add(ref lutRef, p1 & 0xFFu) | ((uint)Unsafe.Add(ref lutRef, (p1 >> 8) & 0xFFu) << 8) | ((uint)Unsafe.Add(ref lutRef, (p1 >> 16) & 0xFFu) << 16) | (p1 & 0xFF000000u);
                    Unsafe.Add(ref pxRef, p + 2) = (uint)Unsafe.Add(ref lutRef, p2 & 0xFFu) | ((uint)Unsafe.Add(ref lutRef, (p2 >> 8) & 0xFFu) << 8) | ((uint)Unsafe.Add(ref lutRef, (p2 >> 16) & 0xFFu) << 16) | (p2 & 0xFF000000u);
                    Unsafe.Add(ref pxRef, p + 3) = (uint)Unsafe.Add(ref lutRef, p3 & 0xFFu) | ((uint)Unsafe.Add(ref lutRef, (p3 >> 8) & 0xFFu) << 8) | ((uint)Unsafe.Add(ref lutRef, (p3 >> 16) & 0xFFu) << 16) | (p3 & 0xFF000000u);
                }
                i = p * 4;
            }

            for (; i < byteCount; i += 4)
            {
                bgra[i] = lut256[bgra[i]];
                bgra[i + 1] = lut256[bgra[i + 1]];
                bgra[i + 2] = lut256[bgra[i + 2]];
            }
        }

        public static void ApplySingleChannelGrayscale(Span<byte> bgra, bool isAlpha8, bool forceScalar = false)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0)
            {
                return;
            }

            if (isAlpha8)
            {
                SplatChannelToOpaqueGray(bgra.Slice(0, byteCount), channelIndex: 3, forceScalar);
                return;
            }

            nuint i = 0;
            nuint count = (nuint)byteCount;
            if (!forceScalar)
            {
                ref byte baseRef = ref MemoryMarshal.GetReference(bgra);
                if (Avx512BW.IsSupported && count >= 64)
                {
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var v = Vector512.LoadUnsafe(ref baseRef, i);
                        Avx512BW.Shuffle(v, s_redGrayMask512).StoreUnsafe(ref baseRef, i);
                    }
                }
                if (Avx2.IsSupported && count - i >= 32)
                {
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var v = Vector256.LoadUnsafe(ref baseRef, i);
                        Avx2.Shuffle(v, s_redGrayMask256).StoreUnsafe(ref baseRef, i);
                    }
                }
                if ((Ssse3.IsSupported || AdvSimd.Arm64.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 16)
                {
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref baseRef, i);
                        var res = Ssse3.IsSupported
                            ? Ssse3.Shuffle(v, s_redGrayMask128)
                            : (AdvSimd.Arm64.IsSupported
                                ? AdvSimd.Arm64.VectorTableLookup(v, s_redGrayMask128)
                                : Vector128.Shuffle(v, s_redGrayMask128));
                        res.StoreUnsafe(ref baseRef, i);
                    }
                }
            }

            for (int idx = (int)i; idx < byteCount; idx += 4)
            {
                byte r = bgra[idx + 2];
                bgra[idx] = r;
                bgra[idx + 1] = r;
            }
        }

        public static void ApplyChannelMask(Span<byte> bgra, byte channelMask, bool forceScalar = false)
        {
            int byteCount = bgra.Length & ~3;
            byte mask = (byte)(channelMask & 0x0F);
            if (byteCount == 0 || mask == 0x0F)
            {
                return;
            }

            switch (mask)
            {
                case 0x01:
                    SplatChannelToOpaqueGray(bgra.Slice(0, byteCount), channelIndex: 2, forceScalar);
                    return;
                case 0x02:
                    SplatChannelToOpaqueGray(bgra.Slice(0, byteCount), channelIndex: 1, forceScalar);
                    return;
                case 0x04:
                    SplatChannelToOpaqueGray(bgra.Slice(0, byteCount), channelIndex: 0, forceScalar);
                    return;
                case 0x08:
                    SplatChannelToOpaqueGray(bgra.Slice(0, byteCount), channelIndex: 3, forceScalar);
                    return;
            }

            nuint i = 0;
            nuint count = (nuint)byteCount;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                uint keep = ((mask & 0x04) != 0 ? 0x000000FFu : 0u)
                          | ((mask & 0x02) != 0 ? 0x0000FF00u : 0u)
                          | ((mask & 0x01) != 0 ? 0x00FF0000u : 0u)
                          | ((mask & 0x08) != 0 ? 0xFF000000u : 0u);
                uint alphaOr = (mask & 0x08) == 0 ? 0xFF000000u : 0u;
                ref byte baseRef = ref MemoryMarshal.GetReference(bgra);

                if (Vector512.IsHardwareAccelerated && count >= 64)
                {
                    var keepV = Vector512.Create(keep);
                    var orV = Vector512.Create(alphaOr);
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var v = Vector512.LoadUnsafe(ref baseRef, i).AsUInt32();
                        ((v & keepV) | orV).AsByte().StoreUnsafe(ref baseRef, i);
                    }
                }
                if (Vector256.IsHardwareAccelerated && count - i >= 32)
                {
                    var keepV = Vector256.Create(keep);
                    var orV = Vector256.Create(alphaOr);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var v = Vector256.LoadUnsafe(ref baseRef, i).AsUInt32();
                        ((v & keepV) | orV).AsByte().StoreUnsafe(ref baseRef, i);
                    }
                }
                if (Vector128.IsHardwareAccelerated && count - i >= 16)
                {
                    var keepV = Vector128.Create(keep);
                    var orV = Vector128.Create(alphaOr);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref baseRef, i).AsUInt32();
                        ((v & keepV) | orV).AsByte().StoreUnsafe(ref baseRef, i);
                    }
                }
            }

            bool keepR = (mask & 0x01) != 0;
            bool keepG = (mask & 0x02) != 0;
            bool keepB = (mask & 0x04) != 0;
            bool keepA = (mask & 0x08) != 0;
            for (int idx = (int)i; idx < byteCount; idx += 4)
            {
                if (!keepB) bgra[idx] = 0;
                if (!keepG) bgra[idx + 1] = 0;
                if (!keepR) bgra[idx + 2] = 0;
                if (!keepA) bgra[idx + 3] = 255;
            }
        }

        private static void SplatChannelToOpaqueGray(Span<byte> bgra, int channelIndex, bool forceScalar)
        {
            nuint i = 0;
            nuint count = (nuint)bgra.Length;

            if (!forceScalar)
            {
                Vector128<byte> mask128 = channelIndex switch
                {
                    0 => s_splatB128,
                    1 => s_splatG128,
                    2 => s_splatR128,
                    _ => s_splatA128
                };
                ref byte baseRef = ref MemoryMarshal.GetReference(bgra);

                if (Avx512BW.IsSupported && count >= 64)
                {
                    var mask512 = Vector512.Create(Vector256.Create(mask128, mask128), Vector256.Create(mask128, mask128));
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var v = Vector512.LoadUnsafe(ref baseRef, i);
                        (Avx512BW.Shuffle(v, mask512) | s_opaqueAlphaBytes512).StoreUnsafe(ref baseRef, i);
                    }
                }
                if (Avx2.IsSupported && count - i >= 32)
                {
                    var mask256 = Vector256.Create(mask128, mask128);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var v = Vector256.LoadUnsafe(ref baseRef, i);
                        (Avx2.Shuffle(v, mask256) | s_opaqueAlphaBytes256).StoreUnsafe(ref baseRef, i);
                    }
                }
                if ((Ssse3.IsSupported || AdvSimd.Arm64.IsSupported || Vector128.IsHardwareAccelerated) && count - i >= 16)
                {
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref baseRef, i);
                        var res = Ssse3.IsSupported
                            ? Ssse3.Shuffle(v, mask128)
                            : (AdvSimd.Arm64.IsSupported
                                ? AdvSimd.Arm64.VectorTableLookup(v, mask128)
                                : Vector128.Shuffle(v, mask128));
                        (res | s_opaqueAlphaBytes128).StoreUnsafe(ref baseRef, i);
                    }
                }
            }

            for (int idx = (int)i; idx < bgra.Length; idx += 4)
            {
                byte v = bgra[idx + channelIndex];
                bgra[idx] = v;
                bgra[idx + 1] = v;
                bgra[idx + 2] = v;
                bgra[idx + 3] = 255;
            }
        }

        public static void ApplyAlphaChannelFromBgra(ReadOnlySpan<byte> alphaBgra, Span<byte> dstBgra, int alphaChannelIndex, bool forceScalar = false)
        {
            int byteCount = Math.Min(alphaBgra.Length, dstBgra.Length) & ~3;
            if (byteCount == 0 || (uint)alphaChannelIndex > 3u)
            {
                return;
            }

            nuint i = 0;
            nuint count = (nuint)byteCount;
            if (!forceScalar && BitConverter.IsLittleEndian)
            {
                uint srcMask = 0xFFu << (alphaChannelIndex * 8);
                int shiftLeft = (3 - alphaChannelIndex) * 8;
                const uint RgbMask = 0x00FFFFFFu;
                ref byte srcRef = ref MemoryMarshal.GetReference(alphaBgra);
                ref byte dstRef = ref MemoryMarshal.GetReference(dstBgra);

                if (Vector512.IsHardwareAccelerated && count >= 64)
                {
                    var sMask = Vector512.Create(srcMask);
                    var rMask = Vector512.Create(RgbMask);
                    nuint limit = count - 64;
                    for (; i <= limit; i += 64)
                    {
                        var a = (Vector512.LoadUnsafe(ref srcRef, i).AsUInt32() & sMask) << shiftLeft;
                        var d = Vector512.LoadUnsafe(ref dstRef, i).AsUInt32() & rMask;
                        (d | a).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }
                if (Vector256.IsHardwareAccelerated && count - i >= 32)
                {
                    var sMask = Vector256.Create(srcMask);
                    var rMask = Vector256.Create(RgbMask);
                    nuint limit = count - 32;
                    for (; i <= limit; i += 32)
                    {
                        var a = (Vector256.LoadUnsafe(ref srcRef, i).AsUInt32() & sMask) << shiftLeft;
                        var d = Vector256.LoadUnsafe(ref dstRef, i).AsUInt32() & rMask;
                        (d | a).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }
                if (Vector128.IsHardwareAccelerated && count - i >= 16)
                {
                    var sMask = Vector128.Create(srcMask);
                    var rMask = Vector128.Create(RgbMask);
                    nuint limit = count - 16;
                    for (; i <= limit; i += 16)
                    {
                        var a = (Vector128.LoadUnsafe(ref srcRef, i).AsUInt32() & sMask) << shiftLeft;
                        var d = Vector128.LoadUnsafe(ref dstRef, i).AsUInt32() & rMask;
                        (d | a).AsByte().StoreUnsafe(ref dstRef, i);
                    }
                }
            }

            for (int idx = (int)i; idx < byteCount; idx += 4)
            {
                dstBgra[idx + 3] = alphaBgra[idx + alphaChannelIndex];
            }
        }

        public static void FlipHorizontalBgra32InPlace(Span<byte> pixels, int rowBytes, int width, int height, bool forceScalar = false)
        {
            if (width <= 1 || height <= 0 || rowBytes < width * 4)
            {
                return;
            }

            long requiredLength = (long)(height - 1) * rowBytes + (long)width * 4L;
            if (pixels.Length < requiredLength)
            {
                throw new ArgumentException($"Pixel span length ({pixels.Length}) is smaller than required ({requiredLength}).", nameof(pixels));
            }

            int halfWidth = width / 2;
            bool useSimd = !forceScalar;
            ref byte baseRef = ref MemoryMarshal.GetReference(pixels);

            for (int y = 0; y < height; y++)
            {
                ref uint row = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref baseRef, (nint)y * rowBytes));
                int x = 0;

                if (useSimd)
                {
                    if (Avx2.IsSupported && halfWidth >= 8)
                    {
                        while (x + 8 <= halfWidth)
                        {
                            int rx = width - x - 8;
                            var left = Vector256.LoadUnsafe(ref row, (nuint)x);
                            var right = Vector256.LoadUnsafe(ref row, (nuint)rx);
                            Avx2.PermuteVar8x32(right.AsInt32(), s_reverse8Mask256.AsInt32()).AsUInt32().StoreUnsafe(ref row, (nuint)x);
                            Avx2.PermuteVar8x32(left.AsInt32(), s_reverse8Mask256.AsInt32()).AsUInt32().StoreUnsafe(ref row, (nuint)rx);
                            x += 8;
                        }
                    }

                    if (Vector128.IsHardwareAccelerated && halfWidth - x >= 4)
                    {
                        while (x + 4 <= halfWidth)
                        {
                            int rx = width - x - 4;
                            var left = Vector128.LoadUnsafe(ref row, (nuint)x);
                            var right = Vector128.LoadUnsafe(ref row, (nuint)rx);
                            Vector128.Shuffle(right, s_reverse4Mask128).StoreUnsafe(ref row, (nuint)x);
                            Vector128.Shuffle(left, s_reverse4Mask128).StoreUnsafe(ref row, (nuint)rx);
                            x += 4;
                        }
                    }

                    while (x + 2 <= halfWidth)
                    {
                        int rx = width - x - 2;
                        uint l0 = Unsafe.Add(ref row, x);
                        uint l1 = Unsafe.Add(ref row, x + 1);
                        uint r0 = Unsafe.Add(ref row, rx);
                        uint r1 = Unsafe.Add(ref row, rx + 1);
                        Unsafe.Add(ref row, x) = r1;
                        Unsafe.Add(ref row, x + 1) = r0;
                        Unsafe.Add(ref row, rx) = l1;
                        Unsafe.Add(ref row, rx + 1) = l0;
                        x += 2;
                    }
                }

                for (; x < halfWidth; x++)
                {
                    int mirrorX = width - 1 - x;
                    uint tmp = Unsafe.Add(ref row, x);
                    Unsafe.Add(ref row, x) = Unsafe.Add(ref row, mirrorX);
                    Unsafe.Add(ref row, mirrorX) = tmp;
                }
            }
        }

        private static byte[] BuildHalfToLinearU8Lut()
        {
            var lut = new byte[65536];
            for (int i = 0; i < lut.Length; i++)
            {
                lut[i] = FloatToByte((float)BitConverter.UInt16BitsToHalf((ushort)i));
            }
            return lut;
        }

        private static byte[] BuildHalfToReinhardSrgbU8Lut()
        {
            var lut = new byte[65536];
            for (int i = 0; i < lut.Length; i++)
            {
                lut[i] = ToneMapHdrToSrgbByte((float)BitConverter.UInt16BitsToHalf((ushort)i));
            }
            return lut;
        }

        private static byte[] BuildUnpremulLut()
        {
            var lut = new byte[256 * 256];
            for (int a = 1; a < 255; a++)
            {
                int row = a << 8;
                int half = a >> 1;
                for (int c = 0; c < 256; c++)
                {
                    lut[row | c] = (byte)Math.Min(255, (c * 255 + half) / a);
                }
            }
            int opaqueRow = 255 << 8;
            for (int c = 0; c < 256; c++)
            {
                lut[opaqueRow | c] = (byte)c;
            }
            return lut;
        }

        private static float[] BuildLinearToSrgbFloatLut()
        {
            var lut = new float[SrgbLutIntervals + 1];
            float span = 1f - SrgbLinearThreshold;
            for (int i = 0; i < SrgbLutIntervals; i++)
            {
                float t = SrgbLinearThreshold + span * (i / (float)SrgbLutIntervals);
                lut[i] = 1.055f * MathF.Pow(t, 1f / 2.4f) - 0.055f;
            }
            lut[SrgbLutIntervals] = 1f;
            return lut;
        }

        private static float[] BuildRgb9e5ExpTable()
        {
            var table = new float[32];
            for (int i = 0; i < table.Length; i++)
            {
                table[i] = MathF.ScaleB(1f, i - 24);
            }
            return table;
        }
    }
}
