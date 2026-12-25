#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using AssetStudio.Avalonia.Services.Vulkan;
using SkiaSharp;
using Texture2DDecoder;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class TextureDecodingAndNativeSimdTests
{
    private static readonly (int Width, int Height)[] ManagedTestDimensions =
    [
        (1, 1),
        (3, 5),
        (17, 13),
        (65, 33),
        (128, 64)
    ];

    private static readonly (int Width, int Height)[] NativeBlockDimensions =
    [
        (64, 64),
        (19, 17),
        (5, 3),
        (1, 1)
    ];

    private static readonly int[] ValidBc6hModes =
    [
        0, 1, 2, 3, 6, 7, 10, 11, 14, 15, 18, 22, 26, 30
    ];

    private static readonly PropertyInfo Texture2DArrayIsFormatSupportedProperty =
        typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsFormatSupported))
        ?? throw new InvalidOperationException("Texture2DArray.IsFormatSupported property not found.");

    private static readonly PropertyInfo Texture2DArrayIsTruncatedProperty =
        typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsTruncated))
        ?? throw new InvalidOperationException("Texture2DArray.IsTruncated property not found.");

    private static readonly FieldInfo CubemapImageBackingField =
        typeof(Cubemap).GetField("<Image>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Cubemap Image backing field not found.");

    private static readonly MethodInfo ShaderConvertArgb32ToRgba32Method =
        typeof(ShaderTextureDecoder).GetMethod("ConvertArgb32ToRgba32", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ShaderTextureDecoder.ConvertArgb32ToRgba32 method not found.");

    [Theory]
    [InlineData(TextureFormat.RGBA32)]
    [InlineData(TextureFormat.BGRA32)]
    [InlineData(TextureFormat.ARGB32)]
    [InlineData(TextureFormat.RGB24)]
    [InlineData(TextureFormat.BGR24)]
    [InlineData(TextureFormat.Alpha8)]
    [InlineData(TextureFormat.R8)]
    [InlineData(TextureFormat.RG16)]
    [InlineData(TextureFormat.RGB565)]
    [InlineData(TextureFormat.RGBA4444)]
    [InlineData(TextureFormat.ARGB4444)]
    [InlineData(TextureFormat.R16)]
    [InlineData(TextureFormat.RG32)]
    [InlineData(TextureFormat.RGB48)]
    [InlineData(TextureFormat.RGBA64)]
    public void ManagedSimdMatchesScalarExactlyForIntegerFormats(TextureFormat format)
    {
        foreach (var (width, height) in ManagedTestDimensions)
        {
            int dataSize = checked((int)Texture2DConverter.GetMinimumDataSize(format, width, height));
            byte[] input = BuildDeterministicBytes(dataSize, seed: (int)format * 31 + width * 7 + height);
            AssertManagedDecodeParity(format, width, height, input, applyHdrToneMapping: false, maxAllowedDiff: 0);

            if (format is TextureFormat.RGBA32 or TextureFormat.BGRA32 or TextureFormat.ARGB32)
            {
                byte[] expected = BuildReference32BitBgra(format, input);
                byte[] scalar = DecodeWithScalarFlag(format, width, height, input, applyHdrToneMapping: false, forceScalar: true);
                byte[] simd = DecodeWithScalarFlag(format, width, height, input, applyHdrToneMapping: false, forceScalar: false);
                Assert.Equal(expected, scalar);
                Assert.Equal(expected, simd);
            }
        }
    }

    [Fact]
    public void DecodeRgb48AndRgba64ExhaustiveAllUInt16ValuesMatchReferenceAndScalar()
    {
        static byte ReferenceDownscale16To8(ushort value) => (byte)(((value * 255) + 32895) >> 16);

        const int rgba64Pixels = 16384;
        byte[] rgba64Src = new byte[rgba64Pixels * 8];
        byte[] rgba64Expected = new byte[rgba64Pixels * 4];
        for (int p = 0; p < rgba64Pixels; p++)
        {
            ushort r = (ushort)(p * 4);
            ushort g = (ushort)(p * 4 + 1);
            ushort b = (ushort)(p * 4 + 2);
            ushort a = (ushort)(p * 4 + 3);
            int s = p * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(rgba64Src.AsSpan(s, 2), r);
            BinaryPrimitives.WriteUInt16LittleEndian(rgba64Src.AsSpan(s + 2, 2), g);
            BinaryPrimitives.WriteUInt16LittleEndian(rgba64Src.AsSpan(s + 4, 2), b);
            BinaryPrimitives.WriteUInt16LittleEndian(rgba64Src.AsSpan(s + 6, 2), a);

            int d = p * 4;
            rgba64Expected[d] = ReferenceDownscale16To8(b);
            rgba64Expected[d + 1] = ReferenceDownscale16To8(g);
            rgba64Expected[d + 2] = ReferenceDownscale16To8(r);
            rgba64Expected[d + 3] = ReferenceDownscale16To8(a);
        }

        byte[] rgba64Scalar = new byte[rgba64Pixels * 4];
        byte[] rgba64Simd = new byte[rgba64Pixels * 4];
        TextureSimdKernels.DecodeRGBA64(rgba64Src, rgba64Scalar, forceScalar: true);
        TextureSimdKernels.DecodeRGBA64(rgba64Src, rgba64Simd, forceScalar: false);
        Assert.Equal(rgba64Expected, rgba64Scalar);
        Assert.Equal(rgba64Expected, rgba64Simd);
        Assert.Equal(rgba64Scalar, rgba64Simd);

        const int rgb48Pixels = 21846;
        byte[] rgb48Src = new byte[rgb48Pixels * 6];
        byte[] rgb48Expected = new byte[rgb48Pixels * 4];
        for (int p = 0; p < rgb48Pixels; p++)
        {
            int baseIdx = p * 3;
            ushort r = baseIdx < 65536 ? (ushort)baseIdx : (ushort)65406;
            ushort g = baseIdx + 1 < 65536 ? (ushort)(baseIdx + 1) : (ushort)65406;
            ushort b = baseIdx + 2 < 65536 ? (ushort)(baseIdx + 2) : (ushort)65407;
            int s = p * 6;
            BinaryPrimitives.WriteUInt16LittleEndian(rgb48Src.AsSpan(s, 2), r);
            BinaryPrimitives.WriteUInt16LittleEndian(rgb48Src.AsSpan(s + 2, 2), g);
            BinaryPrimitives.WriteUInt16LittleEndian(rgb48Src.AsSpan(s + 4, 2), b);

            int d = p * 4;
            rgb48Expected[d] = ReferenceDownscale16To8(b);
            rgb48Expected[d + 1] = ReferenceDownscale16To8(g);
            rgb48Expected[d + 2] = ReferenceDownscale16To8(r);
            rgb48Expected[d + 3] = 0xFF;
        }

        byte[] rgb48Scalar = new byte[rgb48Pixels * 4];
        byte[] rgb48Simd = new byte[rgb48Pixels * 4];
        TextureSimdKernels.DecodeRGB48(rgb48Src, rgb48Scalar, forceScalar: true);
        TextureSimdKernels.DecodeRGB48(rgb48Src, rgb48Simd, forceScalar: false);
        Assert.Equal(rgb48Expected, rgb48Scalar);
        Assert.Equal(rgb48Expected, rgb48Simd);
        Assert.Equal(rgb48Scalar, rgb48Simd);
    }

    [Fact]
    public void ManagedSimdMatchesScalarExactlyForYuy2IncludingOddWidths()
    {
        (int Width, int Height)[] dimensions =
        [
            (1, 1),
            (1, 4),
            (3, 5),
            (5, 4),
            (17, 13),
            (65, 33),
            (128, 64)
        ];

        foreach (var (width, height) in dimensions)
        {
            byte[] input = BuildSyntheticYuy2(width, height, seed: width * 17 + height * 5);
            AssertManagedDecodeParity(TextureFormat.YUY2, width, height, input, applyHdrToneMapping: false, maxAllowedDiff: 0);

            byte[] output = DecodeWithScalarFlag(TextureFormat.YUY2, width, height, input, applyHdrToneMapping: false, forceScalar: false);
            for (int i = 3; i < output.Length; i += 4)
            {
                Assert.Equal(255, output[i]);
            }
        }
    }

    [Theory]
    [InlineData(TextureFormat.RGB565)]
    [InlineData(TextureFormat.ARGB4444)]
    [InlineData(TextureFormat.DXT1)]
    public void SwapBytesForXboxMatchesScalarAndLittleEndianReference(TextureFormat format)
    {
        foreach (var (width, height) in new[] { (1, 1), (3, 5), (17, 13), (65, 33), (128, 64) })
        {
            int dataSize = checked((int)Texture2DConverter.GetMinimumDataSize(format, width, height));
            byte[] littleEndianInput = BuildDeterministicBytes(dataSize, seed: 500 + (int)format * 13 + width + height);
            byte[] xboxInput = (byte[])littleEndianInput.Clone();
            for (int i = 0; i + 1 < xboxInput.Length; i += 2)
            {
                (xboxInput[i], xboxInput[i + 1]) = (xboxInput[i + 1], xboxInput[i]);
            }

            byte[] reference = DecodeWithPlatform(format, width, height, littleEndianInput, BuildTarget.StandaloneWindows64, forceScalar: true);
            byte[] xboxScalar = DecodeWithPlatform(format, width, height, xboxInput, BuildTarget.XBOX360, forceScalar: true);
            byte[] xboxSimd = DecodeWithPlatform(format, width, height, xboxInput, BuildTarget.XBOX360, forceScalar: false);

            AssertMaxChannelDiff(xboxScalar, xboxSimd, maxAllowedDiff: 0, $"{format} xbox {width}x{height}");
            AssertMaxChannelDiff(reference, xboxSimd, maxAllowedDiff: 0, $"{format} xbox-vs-le {width}x{height}");
        }

        foreach (int byteLen in new[] { 0, 2, 14, 16, 30, 32, 62, 64, 130 })
        {
            byte[] simdBuf = BuildDeterministicBytes(byteLen, seed: 900 + byteLen);
            byte[] scalarBuf = (byte[])simdBuf.Clone();

            TextureSimdKernels.SwapBytes16InPlace(scalarBuf, forceScalar: true);
            TextureSimdKernels.SwapBytes16InPlace(simdBuf, forceScalar: false);

            Assert.Equal(scalarBuf, simdBuf);
        }
    }

    [Theory]
    [InlineData(TextureFormat.RHalf, 1, false)]
    [InlineData(TextureFormat.RHalf, 1, true)]
    [InlineData(TextureFormat.RGHalf, 2, false)]
    [InlineData(TextureFormat.RGHalf, 2, true)]
    [InlineData(TextureFormat.RGBAHalf, 4, false)]
    [InlineData(TextureFormat.RGBAHalf, 4, true)]
    public void ManagedSimdMatchesScalarExactlyForHalfFormats(TextureFormat format, int channels, bool applyHdrToneMapping)
    {
        ushort[] specialHalfBits =
        [
            0x0000,
            0x8000,
            0x0001,
            0x0400,
            0x3400,
            0x3C00,
            0x4000,
            0x4400,
            0x7BFF,
            0x7C00,
            0xFC00,
            0x7E00,
            0xBC00
        ];

        foreach (var (width, height) in ManagedTestDimensions)
        {
            int pixelCount = width * height;
            var input = new byte[pixelCount * channels * 2];
            var rng = new Random(1200 + (int)format * 17 + width * 3 + height);
            for (int i = 0; i < pixelCount * channels; i++)
            {
                ushort bits = i < specialHalfBits.Length
                    ? specialHalfBits[i]
                    : BitConverter.HalfToUInt16Bits((Half)((rng.NextDouble() * 10.0) - 2.0));
                BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(i * 2, 2), bits);
            }

            AssertManagedDecodeParity(format, width, height, input, applyHdrToneMapping, maxAllowedDiff: 0);
        }
    }

    [Theory]
    [InlineData(TextureFormat.RFloat, 1, false, 0)]
    [InlineData(TextureFormat.RFloat, 1, true, 1)]
    [InlineData(TextureFormat.RGFloat, 2, false, 0)]
    [InlineData(TextureFormat.RGFloat, 2, true, 1)]
    [InlineData(TextureFormat.RGBFloat, 3, false, 0)]
    [InlineData(TextureFormat.RGBFloat, 3, true, 1)]
    [InlineData(TextureFormat.RGBAFloat, 4, false, 0)]
    [InlineData(TextureFormat.RGBAFloat, 4, true, 1)]
    [InlineData(TextureFormat.ARGBFloat, 4, false, 0)]
    [InlineData(TextureFormat.ARGBFloat, 4, true, 1)]
    public void ManagedSimdMatchesScalarForFloatFormatsIncludingSpecialValues(
        TextureFormat format,
        int channels,
        bool applyHdrToneMapping,
        int maxAllowedDiff)
    {
        float[] specialFloats =
        [
            float.NaN,
            float.PositiveInfinity,
            float.NegativeInfinity,
            -0.0f,
            -2.5f,
            -0.001f,
            0.0f,
            0.001f,
            0.0031308f,
            0.0031309f,
            0.05f,
            0.18f,
            0.5f,
            1.0f,
            1.5f,
            4.0f,
            100.0f,
            65504.0f
        ];

        foreach (var (width, height) in ManagedTestDimensions)
        {
            int totalComponents = width * height * channels;
            var input = new byte[totalComponents * 4];
            var rng = new Random(2200 + (int)format * 29 + width * 11 + height);
            for (int i = 0; i < totalComponents; i++)
            {
                float value = i < specialFloats.Length
                    ? specialFloats[i]
                    : (float)((rng.NextDouble() * 12.0) - 2.0);
                BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(i * 4, 4), value);
            }

            AssertManagedDecodeParity(format, width, height, input, applyHdrToneMapping, maxAllowedDiff);

            if (format == TextureFormat.RGBAFloat && applyHdrToneMapping)
            {
                var floatSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(input);
                var scalarTone = new byte[width * height * 4];
                var simdTone = new byte[width * height * 4];

                TextureSimdKernels.ConvertRgbaFloatToBgraToneMapped(floatSpan, scalarTone, forceScalar: true);
                TextureSimdKernels.ConvertRgbaFloatToBgraToneMapped(floatSpan, simdTone, forceScalar: false);

                AssertMaxChannelDiff(scalarTone, simdTone, maxAllowedDiff: 1, $"ConvertRgbaFloatToBgraToneMapped {width}x{height}");
            }
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void ManagedSimdMatchesScalarForRgb9e5Float(bool applyHdrToneMapping, int maxAllowedDiff)
    {
        foreach (var (width, height) in ManagedTestDimensions)
        {
            int pixelCount = width * height;
            var input = new byte[pixelCount * 4];
            var rng = new Random(3300 + width * 19 + height);
            for (int i = 0; i < pixelCount; i++)
            {
                uint r = (uint)(rng.Next(512));
                uint g = (uint)(rng.Next(512));
                uint b = (uint)(rng.Next(512));
                uint exp = i == 0 ? 0u : i == 1 ? 15u : i == 2 ? 24u : i == 3 ? 31u : (uint)rng.Next(32);
                uint packed = r | (g << 9) | (b << 18) | (exp << 27);
                BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(i * 4, 4), packed);
            }

            AssertManagedDecodeParity(TextureFormat.RGB9e5Float, width, height, input, applyHdrToneMapping, maxAllowedDiff);
        }
    }

    [Fact]
    public void ManagedSimdMatchesScalarForPostProcessingKernels()
    {
        int[] pixelCounts = [1, 3, 4, 7, 8, 15, 16, 31, 32, 33, 65, 128];

        foreach (int count in pixelCounts)
        {
            byte[] source = BuildDeterministicBytes(count * 4, seed: 4000 + count);

            byte[] bc5Scalar = (byte[])source.Clone();
            byte[] bc5Simd = (byte[])source.Clone();
            Assert.True(Texture2DConverter.UnpackNormalMapBgra32(bc5Scalar, TextureFormat.BC5, forceUnpack: true, forceScalar: true));
            Assert.True(Texture2DConverter.UnpackNormalMapBgra32(bc5Simd, TextureFormat.BC5, forceUnpack: true, forceScalar: false));
            Assert.Equal(bc5Scalar, bc5Simd);

            byte[] dxt5nmSource = BuildDxt5NormalMapBgra(count);
            byte[] dxt5Scalar = (byte[])dxt5nmSource.Clone();
            byte[] dxt5Simd = (byte[])dxt5nmSource.Clone();
            Assert.True(TextureSimdKernels.UnpackNormalMapBgra32(dxt5Scalar, TextureFormat.DXT5, forceUnpack: false, forceScalar: true));
            Assert.True(TextureSimdKernels.UnpackNormalMapBgra32(dxt5Simd, TextureFormat.DXT5, forceUnpack: false, forceScalar: false));
            Assert.Equal(dxt5Scalar, dxt5Simd);

            byte[] opaque = BuildDeterministicBytes(count * 4, seed: 4200 + count);
            for (int i = 3; i < opaque.Length; i += 4)
            {
                opaque[i] = 255;
            }
            AssertHasNonOpaqueParity(opaque, expected: false);

            foreach (int targetPixel in new[] { 0, count / 2, count - 1 })
            {
                byte[] withAlpha = (byte[])opaque.Clone();
                withAlpha[targetPixel * 4 + 3] = 254;
                AssertHasNonOpaqueParity(withAlpha, expected: true);

                withAlpha[targetPixel * 4 + 3] = 0;
                AssertHasNonOpaqueParity(withAlpha, expected: true);
            }

            byte[] premulScalar = new byte[count * 4];
            byte[] premulSimd = new byte[count * 4];
            TextureSimdKernels.PremultiplyBgra(source, premulScalar, forceScalar: true);
            TextureSimdKernels.PremultiplyBgra(source, premulSimd, forceScalar: false);
            Assert.Equal(premulScalar, premulSimd);

            byte[] unpremulScalar = new byte[count * 4];
            byte[] unpremulSimd = new byte[count * 4];
            TextureSimdKernels.UnpremultiplyBgra(premulScalar, unpremulScalar, forceScalar: true);
            TextureSimdKernels.UnpremultiplyBgra(premulScalar, unpremulSimd, forceScalar: false);
            Assert.Equal(unpremulScalar, unpremulSimd);

            for (int channelIdx = 0; channelIdx < 4; channelIdx++)
            {
                byte[] dstAlphaScalar = (byte[])opaque.Clone();
                byte[] dstAlphaSimd = (byte[])opaque.Clone();
                TextureSimdKernels.ApplyAlphaChannelFromBgra(source, dstAlphaScalar, channelIdx, forceScalar: true);
                TextureSimdKernels.ApplyAlphaChannelFromBgra(source, dstAlphaSimd, channelIdx, forceScalar: false);
                Assert.Equal(dstAlphaScalar, dstAlphaSimd);
            }

            byte[] linearLut = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                linearLut[i] = Texture2DConverter.LinearToSrgbByte(i / 255f);
            }

            byte[] srgbScalar = (byte[])source.Clone();
            byte[] srgbSimd = (byte[])source.Clone();
            TextureSimdKernels.ApplyLinearToSrgbLut(srgbScalar, linearLut, forceScalar: true);
            TextureSimdKernels.ApplyLinearToSrgbLut(srgbSimd, linearLut, forceScalar: false);
            Assert.Equal(srgbScalar, srgbSimd);

            foreach (bool isAlpha8 in new[] { false, true })
            {
                byte[] grayScalar = (byte[])source.Clone();
                byte[] graySimd = (byte[])source.Clone();
                TextureSimdKernels.ApplySingleChannelGrayscale(grayScalar, isAlpha8, forceScalar: true);
                TextureSimdKernels.ApplySingleChannelGrayscale(graySimd, isAlpha8, forceScalar: false);
                Assert.Equal(grayScalar, graySimd);
            }

            for (byte mask = 0; mask <= 0x0F; mask++)
            {
                byte[] maskScalar = (byte[])source.Clone();
                byte[] maskSimd = (byte[])source.Clone();
                TextureSimdKernels.ApplyChannelMask(maskScalar, mask, forceScalar: true);
                TextureSimdKernels.ApplyChannelMask(maskSimd, mask, forceScalar: false);
                Assert.Equal(maskScalar, maskSimd);

                byte[] extMaskScalar = (byte[])source.Clone();
                byte[] extMaskSimd = (byte[])source.Clone();
                Texture2DExtensions.ApplyChannelMaskToSpan(extMaskScalar, mask, forceScalar: true);
                Texture2DExtensions.ApplyChannelMaskToSpan(extMaskSimd, mask, forceScalar: false);
                Assert.Equal(extMaskScalar, extMaskSimd);
            }
        }

        foreach (var (format, width, height) in new[]
        {
            (TextureFormat.RGBA32, 65, 17),
            (TextureFormat.Alpha8, 33, 5),
            (TextureFormat.R8, 19, 13)
        })
        {
            int rawLen = checked((int)Texture2DConverter.GetMinimumDataSize(format, width, height));
            byte[] rawData = BuildDeterministicBytes(rawLen, seed: 4700 + (int)format + width);
            byte[] baseBgra = DecodeWithScalarFlag(format, width, height, rawData, applyHdrToneMapping: false, forceScalar: false);

            foreach (bool convertSrgb in new[] { false, true })
            {
                foreach (bool expandGray in new[] { false, true })
                {
                    for (byte mask = 0; mask <= 0x0F; mask++)
                    {
                        var options = new TextureThumbnailColorOptions(
                            UnpackNormalMap: false,
                            ForceNormalMapUnpack: false,
                            ApplyHdrToneMapping: false,
                            ConvertLinearToSrgb: convertSrgb,
                            ExpandSingleChannelGrayscale: expandGray,
                            ChannelMask: mask);

                        byte[] scalarSpan = (byte[])baseBgra.Clone();
                        byte[] simdSpan = (byte[])baseBgra.Clone();
                        Texture2DExtensions.ApplyColorOptionsToSpan(scalarSpan, format, options, alreadyHdrToneMapped: false, normalUnpacked: false, forceScalar: true);
                        Texture2DExtensions.ApplyColorOptionsToSpan(simdSpan, format, options, alreadyHdrToneMapped: false, normalUnpacked: false, forceScalar: false);
                        Assert.Equal(scalarSpan, simdSpan);
                    }
                }
            }
        }

        byte[] allWhite = new byte[64 * 4];
        Array.Fill(allWhite, (byte)255);
        Assert.False(TextureSimdKernels.UnpackNormalMapBgra32(allWhite, TextureFormat.DXT5, forceUnpack: false, forceScalar: false));

        byte[] exhaustiveSrc = new byte[256 * 256 * 4];
        int ep = 0;
        for (int a = 0; a < 256; a++)
        {
            for (int c = 0; c < 256; c++)
            {
                exhaustiveSrc[ep++] = (byte)c;
                exhaustiveSrc[ep++] = (byte)(255 - c);
                exhaustiveSrc[ep++] = (byte)((c * 3) & 0xFF);
                exhaustiveSrc[ep++] = (byte)a;
            }
        }

        byte[] exPremulScalar = new byte[exhaustiveSrc.Length];
        byte[] exPremulSimd = new byte[exhaustiveSrc.Length];
        TextureSimdKernels.PremultiplyBgra(exhaustiveSrc, exPremulScalar, forceScalar: true);
        TextureSimdKernels.PremultiplyBgra(exhaustiveSrc, exPremulSimd, forceScalar: false);
        Assert.Equal(exPremulScalar, exPremulSimd);

        byte[] exUnpremulScalar = new byte[exhaustiveSrc.Length];
        byte[] exUnpremulSimd = new byte[exhaustiveSrc.Length];
        TextureSimdKernels.UnpremultiplyBgra(exPremulScalar, exUnpremulScalar, forceScalar: true);
        TextureSimdKernels.UnpremultiplyBgra(exPremulScalar, exUnpremulSimd, forceScalar: false);
        Assert.Equal(exUnpremulScalar, exUnpremulSimd);

        byte[] overlapBufScalar = BuildDeterministicBytes(64 * 4, seed: 4888);
        byte[] overlapBufSimd = (byte[])overlapBufScalar.Clone();
        TextureSimdKernels.PremultiplyBgra(overlapBufScalar.AsSpan(0, 48 * 4), overlapBufScalar.AsSpan(8 * 4, 48 * 4), forceScalar: true);
        TextureSimdKernels.PremultiplyBgra(overlapBufSimd.AsSpan(0, 48 * 4), overlapBufSimd.AsSpan(8 * 4, 48 * 4), forceScalar: false);
        Assert.Equal(overlapBufScalar, overlapBufSimd);

        byte[] resizeSrc = BuildDeterministicBytes(33 * 19 * 4, seed: 4913);
        using var resizeBmp = ImageExtensions.CreateBgraUnpremulBitmap(resizeSrc, 33, 19, flipVertical: false);
        Assert.Equal(
            Texture2DExtensions.HasNonOpaqueAlpha(resizeBmp, forceScalar: true),
            Texture2DExtensions.HasNonOpaqueAlpha(resizeBmp, forceScalar: false));

        var premulInfo = new SKImageInfo(33, 19, SKColorType.Bgra8888, SKAlphaType.Premul);
        var unpremulInfo = new SKImageInfo(33, 19, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var premulBmpScalar = new SKBitmap(premulInfo);
        using var premulBmpSimd = new SKBitmap(premulInfo);
        Assert.True(Texture2DExtensions.CopyPremultipliedBgra(resizeBmp, premulBmpScalar, forceScalar: true));
        Assert.True(Texture2DExtensions.CopyPremultipliedBgra(resizeBmp, premulBmpSimd, forceScalar: false));
        Assert.Equal(ReadTightBgraPixels(premulBmpScalar), ReadTightBgraPixels(premulBmpSimd));

        using var unpremulBmpScalar = new SKBitmap(unpremulInfo);
        using var unpremulBmpSimd = new SKBitmap(unpremulInfo);
        Texture2DExtensions.CopyUnpremultipliedBgra(premulBmpScalar, unpremulBmpScalar, forceScalar: true);
        Texture2DExtensions.CopyUnpremultipliedBgra(premulBmpSimd, unpremulBmpSimd, forceScalar: false);
        Assert.Equal(ReadTightBgraPixels(unpremulBmpScalar), ReadTightBgraPixels(unpremulBmpSimd));

        using var resized = Texture2DExtensions.ResizeBitmapHighQuality(resizeBmp, 17, 11, hasAlpha: true);
        Assert.NotNull(resized);
        Assert.Equal(17, resized!.Width);
        Assert.Equal(11, resized.Height);
    }

    [Fact]
    public void FlipHorizontalAndSpriteRotationsAndAlphaTextureMatchScalarExactly()
    {
        SpriteHelper.ClearAtlasCache();
        try
        {
            int[] widths = [1, 2, 3, 5, 7, 15, 16, 17, 33, 65, 128];
            foreach (int w in widths)
            {
                const int h = 5;
                int rowBytes = w * 4 + 12;
                byte[] scalarBuf = BuildDeterministicBytes(rowBytes * h, seed: 5100 + w);
                byte[] simdBuf = (byte[])scalarBuf.Clone();

                TextureSimdKernels.FlipHorizontalBgra32InPlace(scalarBuf, rowBytes, w, h, forceScalar: true);
                TextureSimdKernels.FlipHorizontalBgra32InPlace(simdBuf, rowBytes, w, h, forceScalar: false);

                Assert.Equal(scalarBuf, simdBuf);
            }

            Assert.Throws<ArgumentException>(() =>
            {
                byte[] tooSmall = new byte[12];
                TextureSimdKernels.FlipHorizontalBgra32InPlace(tooSmall, rowBytes: 16, width: 4, height: 2);
            });

            const int sprW = 19;
            const int sprH = 13;
            byte[] atlasRgba = new byte[sprW * sprH * 4];
            for (int y = 0; y < sprH; y++)
            {
                for (int x = 0; x < sprW; x++)
                {
                    int o = (y * sprW + x) * 4;
                    atlasRgba[o] = (byte)(x * 13);
                    atlasRgba[o + 1] = (byte)(y * 19);
                    atlasRgba[o + 2] = (byte)((x * 7 + y * 11) & 0xFF);
                    atlasRgba[o + 3] = (x + y) % 5 == 0 ? (byte)0 : (byte)(100 + ((x + y) * 7) % 156);
                }
            }

            SpritePackingRotation[] rotations =
            [
                SpritePackingRotation.None,
                SpritePackingRotation.FlipHorizontal,
                SpritePackingRotation.FlipVertical,
                SpritePackingRotation.Rotate180,
                SpritePackingRotation.Rotate90
            ];

            foreach (var rotation in rotations)
            {
                SpriteHelper.ClearAtlasCache();
                var file = CreateMinimalSerializedFile($"rot_{rotation}.assets");
                var tex = CreateSyntheticTexture(sprW, sprH, TextureFormat.RGBA32, new ResourceReader(atlasRgba), pathId: 5200 + (int)rotation, assetsFile: file);
                file.AddObject(tex);
                var sprite = CreateLinkedSprite(file, tex.m_PathID, 0, 0, sprW, sprH, packingMode: SpritePackingMode.Rectangle, packingRotation: rotation, packed: 1);

                using var rotatedBmp = sprite.GetImage();
                Assert.NotNull(rotatedBmp);
                int expectedW = rotation == SpritePackingRotation.Rotate90 ? sprH : sprW;
                int expectedH = rotation == SpritePackingRotation.Rotate90 ? sprW : sprH;
                Assert.Equal(expectedW, rotatedBmp!.Width);
                Assert.Equal(expectedH, rotatedBmp.Height);

                byte[] rotatedPx = ReadTightBgraPixels(rotatedBmp);

                for (int sy = 0; sy < sprH; sy++)
                {
                    for (int sx = 0; sx < sprW; sx++)
                    {
                        int srcOff = (sy * sprW + sx) * 4;
                        byte r = atlasRgba[srcOff];
                        byte g = atlasRgba[srcOff + 1];
                        byte b = atlasRgba[srcOff + 2];
                        byte a = atlasRgba[srcOff + 3];

                        int dstX;
                        int dstY;
                        switch (rotation)
                        {
                            case SpritePackingRotation.None:
                                dstX = sx;
                                dstY = sprH - 1 - sy;
                                break;
                            case SpritePackingRotation.FlipHorizontal:
                                dstX = sprW - 1 - sx;
                                dstY = sprH - 1 - sy;
                                break;
                            case SpritePackingRotation.FlipVertical:
                                dstX = sx;
                                dstY = sy;
                                break;
                            case SpritePackingRotation.Rotate180:
                                dstX = sprW - 1 - sx;
                                dstY = sy;
                                break;
                            case SpritePackingRotation.Rotate90:
                                dstX = sy;
                                dstY = sx;
                                break;
                            default:
                                throw new ArgumentOutOfRangeException();
                        }

                        int dstOff = (dstY * rotatedBmp.Width + dstX) * 4;
                        Assert.Equal(b, rotatedPx[dstOff]);
                        Assert.Equal(g, rotatedPx[dstOff + 1]);
                        Assert.Equal(r, rotatedPx[dstOff + 2]);
                        Assert.Equal(a, rotatedPx[dstOff + 3]);
                    }
                }
            }

            foreach (var alphaFormat in new[] { TextureFormat.Alpha8, TextureFormat.R8 })
            {
                SpriteHelper.ClearAtlasCache();
                const int aw = 65;
                const int ah = 17;
                byte[] rgbData = BuildDeterministicBytes(aw * ah * 4, seed: 5500 + (int)alphaFormat);
                byte[] alphaData = BuildDeterministicBytes(aw * ah, seed: 5600 + (int)alphaFormat);
                var file = CreateMinimalSerializedFile($"alpha_{alphaFormat}.assets");
                var colorTex = CreateSyntheticTexture(aw, ah, TextureFormat.RGBA32, new ResourceReader(rgbData), pathId: 5501, assetsFile: file);
                var alphaTex = CreateSyntheticTexture(aw, ah, alphaFormat, new ResourceReader(alphaData), pathId: 5502, assetsFile: file);
                file.AddObject(colorTex);
                file.AddObject(alphaTex);
                var sprite = CreateLinkedSprite(file, colorTex.m_PathID, 0, 0, aw, ah, alphaTexturePathId: alphaTex.m_PathID);

                using var alphaBmp = sprite.GetImage();
                Assert.NotNull(alphaBmp);
                byte[] alphaPx = ReadTightBgraPixels(alphaBmp!);

                for (int y = 0; y < ah; y++)
                {
                    int srcY = ah - 1 - y;
                    for (int x = 0; x < aw; x++)
                    {
                        int p = y * aw + x;
                        int s = srcY * aw + x;
                        Assert.Equal(rgbData[s * 4 + 2], alphaPx[p * 4]);
                        Assert.Equal(rgbData[s * 4 + 1], alphaPx[p * 4 + 1]);
                        Assert.Equal(rgbData[s * 4], alphaPx[p * 4 + 2]);
                        Assert.Equal(alphaData[s], alphaPx[p * 4 + 3]);
                    }
                }
            }
        }
        finally
        {
            SpriteHelper.ClearAtlasCache();
        }
    }

    [Fact]
    public void MeshPreviewControlTransparentScanAndPayloadFromSkBitmapAreExact()
    {
        Assert.False(MeshPreviewControl.HasTransparentPixels(null));
        Assert.False(MeshPreviewControl.HasTransparentPixels(Array.Empty<byte>()));
        Assert.Null(MaterialPbrTexturePayload.FromSkBitmap(null));

        int[] pixelCounts = [1, 3, 4, 7, 8, 9, 15, 16, 33, 65];
        foreach (int count in pixelCounts)
        {
            var rgba = new byte[count * 4];
            for (int i = 0; i < count; i++)
            {
                rgba[i * 4] = 100;
                rgba[i * 4 + 1] = 150;
                rgba[i * 4 + 2] = 200;
                rgba[i * 4 + 3] = i % 2 == 0 ? (byte)255 : (byte)250;
            }
            Assert.False(MeshPreviewControl.HasTransparentPixels(rgba));

            foreach (int targetIdx in new[] { 0, count / 2, count - 1 })
            {
                byte[] transparent = (byte[])rgba.Clone();
                transparent[targetIdx * 4 + 3] = 249;
                Assert.True(MeshPreviewControl.HasTransparentPixels(transparent));
            }
        }

        foreach (var (w, h) in new[] { (1, 1), (3, 5), (17, 13), (65, 1) })
        {
            byte[] bgra = BuildDeterministicBytes(w * h * 4, seed: 5800 + w * 7 + h);
            bgra[3] = 0;
            bgra[0] = 50;
            bgra[1] = 140;
            bgra[2] = 220;

            using var bmp = ImageExtensions.CreateBgraUnpremulBitmap(bgra, w, h, flipVertical: false);
            var payload = MaterialPbrTexturePayload.FromSkBitmap(bmp);
            Assert.NotNull(payload);
            Assert.Equal(w, payload!.Width);
            Assert.Equal(h, payload.Height);
            Assert.Equal(bgra.Length, payload.RgbaBytes.Length);

            for (int i = 0; i < bgra.Length; i += 4)
            {
                Assert.Equal(bgra[i + 2], payload.RgbaBytes[i]);
                Assert.Equal(bgra[i + 1], payload.RgbaBytes[i + 1]);
                Assert.Equal(bgra[i], payload.RgbaBytes[i + 2]);
                Assert.Equal(bgra[i + 3], payload.RgbaBytes[i + 3]);
            }
        }
    }

    [Fact]
    public void NativeSimdTiersMatchScalarBitForBitAcrossCompressedFormats()
    {
        TextureDecoder.TextureSimdLevel hwLevel = TextureDecoder.GetActiveSimdLevel();
        Assert.True(Enum.IsDefined(hwLevel), $"Unexpected native SIMD level: {hwLevel}");
        var tiers = GetSupportedNativeSimdLevels(hwLevel);
        if (Sse2.IsSupported || AdvSimd.IsSupported)
        {
            Assert.NotEmpty(tiers);
        }

        try
        {
            SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel.Scalar);

            (string Name, int BytesPerBlock, Func<ReadOnlySpan<byte>, int, int, Span<byte>, bool> Decoder, Func<int, int, int, byte[]> DataFactory)[] block4Formats =
            [
                ("DXT1", 8, static (s, w, h, d) => TextureDecoder.DecodeDXT1(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 8, seed)),
                ("DXT3", 16, static (s, w, h, d) => TextureDecoder.DecodeDXT3(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed)),
                ("DXT5", 16, static (s, w, h, d) => TextureDecoder.DecodeDXT5(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed)),
                ("BC4", 8, static (s, w, h, d) => TextureDecoder.DecodeBC4(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 8, seed)),
                ("BC5", 16, static (s, w, h, d) => TextureDecoder.DecodeBC5(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed)),
                ("BC6H", 16, static (s, w, h, d) => TextureDecoder.DecodeBC6(s, w, h, d), BuildMultiModeBc6hData),
                ("BC7", 16, static (s, w, h, d) => TextureDecoder.DecodeBC7(s, w, h, d), BuildAllModesBc7Data),
                ("ETC1", 8, static (s, w, h, d) => TextureDecoder.DecodeETC1(s, w, h, d), BuildDiverseEtcData8),
                ("ETC2_RGB", 8, static (s, w, h, d) => TextureDecoder.DecodeETC2(s, w, h, d), BuildDiverseEtcData8),
                ("ETC2_RGBA1", 8, static (s, w, h, d) => TextureDecoder.DecodeETC2A1(s, w, h, d), BuildDiverseEtcData8),
                ("ETC2_RGBA8", 16, static (s, w, h, d) => TextureDecoder.DecodeETC2A8(s, w, h, d), BuildDiverseEtc2A8Data),
                ("EAC_R", 8, static (s, w, h, d) => TextureDecoder.DecodeEACR(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 8, seed)),
                ("EAC_R_SIGNED", 8, static (s, w, h, d) => TextureDecoder.DecodeEACRSigned(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 8, seed)),
                ("EAC_RG", 16, static (s, w, h, d) => TextureDecoder.DecodeEACRG(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed)),
                ("EAC_RG_SIGNED", 16, static (s, w, h, d) => TextureDecoder.DecodeEACRGSigned(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed)),
                ("ATC_RGB4", 8, static (s, w, h, d) => TextureDecoder.DecodeATCRGB4(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 8, seed)),
                ("ATC_RGBA8", 16, static (s, w, h, d) => TextureDecoder.DecodeATCRGBA8(s, w, h, d), static (bx, by, seed) => BuildDeterministicBytes(bx * by * 16, seed))
            ];

            for (int f = 0; f < block4Formats.Length; f++)
            {
                var (name, _, decoder, dataFactory) = block4Formats[f];
                foreach (var (w, h) in NativeBlockDimensions)
                {
                    int bx = (w + 3) / 4;
                    int by = (h + 3) / 4;
                    byte[] data = dataFactory(bx, by, 6000 + f * 37 + w * 7 + h);
                    byte[] scalar = new byte[w * h * 4];

                    SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel.Scalar);
                    Assert.True(decoder(data, w, h, scalar), $"Scalar decode failed for {name} {w}x{h}.");

                    foreach (var tier in tiers)
                    {
                        byte[] simd = new byte[w * h * 4];
                        SetAndVerifyNativeSimdLevel(tier);
                        Assert.True(decoder(data, w, h, simd), $"{tier} decode failed for {name} {w}x{h}.");
                        AssertMaxChannelDiff(scalar, simd, maxAllowedDiff: 0, $"{name} {w}x{h} {tier}");
                    }
                }
            }

            foreach (bool isSigned in new[] { false, true })
            {
                foreach (var (w, h) in NativeBlockDimensions)
                {
                    int bx = (w + 3) / 4;
                    int by = (h + 3) / 4;
                    byte[] data = BuildMultiModeBc6hData(bx, by, isSigned ? 6800 + w * 5 + h : 6700 + w * 5 + h);
                    float[] scalarFloats = new float[w * h * 4];

                    SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel.Scalar);
                    Assert.True(TextureDecoder.DecodeBC6Float(data, w, h, scalarFloats, isSigned));

                    foreach (var tier in tiers)
                    {
                        float[] simdFloats = new float[w * h * 4];
                        SetAndVerifyNativeSimdLevel(tier);
                        Assert.True(TextureDecoder.DecodeBC6Float(data, w, h, simdFloats, isSigned));

                        for (int i = 0; i < scalarFloats.Length; i++)
                        {
                            Assert.True(
                                BitConverter.SingleToUInt32Bits(scalarFloats[i]) == BitConverter.SingleToUInt32Bits(simdFloats[i]),
                                $"BC6Float(signed={isSigned}) {w}x{h} {tier} mismatch at float index {i}: scalar={scalarFloats[i]} simd={simdFloats[i]}");
                        }
                    }
                }
            }

            int[] astcSizes = [4, 5, 6, 8, 10, 12];
            foreach (int blockSize in astcSizes)
            {
                foreach (var (w, h) in NativeBlockDimensions)
                {
                    int bx = (w + blockSize - 1) / blockSize;
                    int by = (h + blockSize - 1) / blockSize;
                    byte[] data = BuildDiverseAstcData(bx, by, 7000 + blockSize * 41 + w * 3 + h);
                    byte[] scalar = new byte[w * h * 4];

                    SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel.Scalar);
                    Assert.True(TextureDecoder.DecodeASTC(data, w, h, blockSize, blockSize, scalar));

                    foreach (var tier in tiers)
                    {
                        byte[] simd = new byte[w * h * 4];
                        SetAndVerifyNativeSimdLevel(tier);
                        Assert.True(TextureDecoder.DecodeASTC(data, w, h, blockSize, blockSize, simd));
                        AssertMaxChannelDiff(scalar, simd, maxAllowedDiff: 0, $"ASTC {blockSize}x{blockSize} {w}x{h} {tier}");
                    }
                }
            }

            (bool Is2Bpp, int Width, int Height)[] pvrtcCases =
            [
                (false, 64, 64),
                (false, 32, 16),
                (false, 16, 32),
                (false, 8, 8),
                (false, 4, 4),
                (false, 3, 3),
                (false, 1, 1),
                (true, 64, 64),
                (true, 64, 32),
                (true, 32, 16),
                (true, 16, 8),
                (true, 8, 4),
                (true, 5, 3),
                (true, 1, 1)
            ];

            foreach (var (is2Bpp, w, h) in pvrtcCases)
            {
                int bx = is2Bpp ? (w + 7) / 8 : (w + 3) / 4;
                int by = (h + 3) / 4;
                byte[] data = BuildDeterministicBytes(bx * by * 8, seed: 7500 + (is2Bpp ? 100 : 0) + w * 7 + h);
                byte[] scalar = new byte[w * h * 4];

                SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel.Scalar);
                Assert.True(TextureDecoder.DecodePVRTC(data, w, h, scalar, is2Bpp));

                foreach (var tier in tiers)
                {
                    byte[] simd = new byte[w * h * 4];
                    SetAndVerifyNativeSimdLevel(tier);
                    Assert.True(TextureDecoder.DecodePVRTC(data, w, h, simd, is2Bpp));
                    AssertMaxChannelDiff(scalar, simd, maxAllowedDiff: 0, $"PVRTC {(is2Bpp ? "2bpp" : "4bpp")} {w}x{h} {tier}");
                }
            }
        }
        finally
        {
            TextureDecoder.SetSimdLevelOverride(-1);
        }

        Assert.Equal(hwLevel, TextureDecoder.GetActiveSimdLevel());
    }

    [Fact]
    public void Bc6hFloatPreservesHdrRangeAndNegativeSignedValuesAndMatchesReference()
    {
        ushort epR = 500;
        ushort epG = 505;
        ushort epB = 384;
        byte[] uf16Block = BuildBc6hMode3Block(epR, epG, epB, epR, epG, epB);

        float expectedR = Bc6hUf16EndpointToFloat(epR);
        float expectedG = Bc6hUf16EndpointToFloat(epG);
        float expectedB = Bc6hUf16EndpointToFloat(epB);
        Assert.True(expectedR > 1.0f);
        Assert.True(expectedG > 1.0f);

        float[] nativeFloats = new float[4 * 4 * 4];
        Assert.True(TextureDecoder.DecodeBC6Float(uf16Block, 4, 4, nativeFloats, isSigned: false));
        for (int p = 0; p < 16; p++)
        {
            int o = p * 4;
            Assert.True(MathF.Abs(nativeFloats[o] - expectedR) <= 1e-3f);
            Assert.True(MathF.Abs(nativeFloats[o + 1] - expectedG) <= 1e-3f);
            Assert.True(MathF.Abs(nativeFloats[o + 2] - expectedB) <= 1e-3f);
            Assert.Equal(1.0f, nativeFloats[o + 3]);
        }

        var bc6Tex = CreateSyntheticTexture(4, 4, TextureFormat.BC6H, new ResourceReader(uf16Block), pathId: 8001);
        Assert.True(HdrTextureExporter.TryDecodeLinearRgbaFloat(bc6Tex, out float[] exportedFloats, out int ew, out int eh, out var metadata, flipVertical: false));
        Assert.Equal(4, ew);
        Assert.Equal(4, eh);
        Assert.NotNull(metadata);
        Assert.True(metadata!.PreservedTrueFloatRange);
        Assert.True(metadata.MaxValue > 1.0f);
        Assert.Equal(nativeFloats, exportedFloats);

        const ushort signedNegR = unchecked((ushort)((-256) & 0x3FF));
        ushort signedPosG = 256;
        ushort signedPosB = 100;
        byte[] sf16Block = BuildBc6hMode3Block(signedNegR, signedPosG, signedPosB, signedNegR, signedPosG, signedPosB);
        float[] signedFloats = new float[4 * 4 * 4];
        Assert.True(TextureDecoder.DecodeBC6Float(sf16Block, 4, 4, signedFloats, isSigned: true));
        for (int p = 0; p < 16; p++)
        {
            int o = p * 4;
            Assert.True(signedFloats[o] < -1.0f, $"Expected negative HDR red, got {signedFloats[o]}.");
            Assert.True(signedFloats[o + 1] > 1.0f, $"Expected positive HDR green, got {signedFloats[o + 1]}.");
            Assert.True(signedFloats[o + 2] > 0.0f);
            Assert.Equal(1.0f, signedFloats[o + 3]);
        }
    }

    [Fact]
    public void CrunchZeroCopyApisValidateHeadersAndTableCrc16MatchesBitSerialReference()
    {
        Span<byte> dest = stackalloc byte[32];

        Assert.False(TextureDecoder.TryGetCrunchLevelSize(ReadOnlySpan<byte>.Empty, 0, out int req));
        Assert.Equal(0, req);
        Assert.False(TextureDecoder.TryUnpackCrunchLevelInto(ReadOnlySpan<byte>.Empty, 0, dest, out int written));
        Assert.Equal(0, written);
        Assert.False(TextureDecoder.TryGetUnityCrunchLevelSize(ReadOnlySpan<byte>.Empty, 0, out req));
        Assert.Equal(0, req);
        Assert.False(TextureDecoder.TryUnpackUnityCrunchLevelInto(ReadOnlySpan<byte>.Empty, 0, dest, out written));
        Assert.Equal(0, written);

        byte[] truncated = new byte[73];
        Assert.False(TextureDecoder.TryGetCrunchLevelSize(truncated, 0, out _));
        Assert.False(TextureDecoder.TryGetUnityCrunchLevelSize(truncated, 0, out _));

        byte[] validLegacyDxt1 = BuildSyntheticCrunchHeader(width: 4, height: 4, format: 0, includeAlphaPalettes: false);
        Assert.True(TextureDecoder.TryGetCrunchLevelSize(validLegacyDxt1, 0, out int legacySize));
        Assert.Equal(8, legacySize);
        Assert.False(TextureDecoder.TryGetCrunchLevelSize(validLegacyDxt1, -1, out _));
        Assert.False(TextureDecoder.TryGetCrunchLevelSize(validLegacyDxt1, (int)TextureDecoder.MaxCrunchMipLevels, out _));
        Assert.False(TextureDecoder.TryUnpackCrunchLevelInto(validLegacyDxt1, 0, Span<byte>.Empty, out _));

        byte[] badHeaderCrc = (byte[])validLegacyDxt1.Clone();
        badHeaderCrc[4] ^= 0x01;
        Assert.False(TextureDecoder.TryGetCrunchLevelSize(badHeaderCrc, 0, out _));

        byte[] badDataCrc = (byte[])validLegacyDxt1.Clone();
        badDataCrc[10] ^= 0x01;
        Assert.False(TextureDecoder.TryGetCrunchLevelSize(badDataCrc, 0, out _));

        (byte Format, bool NeedsAlpha, int ExpectedBytesPerBlock)[] unityCases =
        [
            (0, false, 8),
            (10, false, 8),
            (11, false, 8),
            (12, true, 16)
        ];

        foreach (var (format, needsAlpha, expectedBytes) in unityCases)
        {
            byte[] unityCrn = BuildSyntheticCrunchHeader(width: 4, height: 4, format: format, includeAlphaPalettes: needsAlpha);
            Assert.True(TextureDecoder.TryGetUnityCrunchLevelSize(unityCrn, 0, out int unitySize), $"Format {format} should report level size.");
            Assert.Equal(expectedBytes, unitySize);

            byte[] corruptUnity = (byte[])unityCrn.Clone();
            corruptUnity[11] ^= 0x80;
            Assert.False(TextureDecoder.TryGetUnityCrunchLevelSize(corruptUnity, 0, out _));
        }
    }

    [Fact]
    public void TransparentPixelsPreserveRgbAcrossFormatsTransformsAndImageEncoders()
    {
        const byte r = 220;
        const byte g = 140;
        const byte b = 50;

        byte[] rgba32 = [r, g, b, 0];
        AssertDecodedSinglePixel(TextureFormat.RGBA32, rgba32, b, g, r, 0);

        byte[] argb32 = [0, r, g, b];
        AssertDecodedSinglePixel(TextureFormat.ARGB32, argb32, b, g, r, 0);

        byte[] bgra32 = [b, g, r, 0];
        AssertDecodedSinglePixel(TextureFormat.BGRA32, bgra32, b, g, r, 0);

        byte[] rgba4444 = [0x30, 0xD8];
        AssertDecodedSinglePixel(TextureFormat.RGBA4444, rgba4444, 0x33, 0x88, 0xDD, 0);

        byte[] argb4444 = [0x83, 0x0D];
        AssertDecodedSinglePixel(TextureFormat.ARGB4444, argb4444, 0x33, 0x88, 0xDD, 0);

        byte[] rgba64 = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rgba64.AsSpan(0, 2), (ushort)(r * 257));
        BinaryPrimitives.WriteUInt16LittleEndian(rgba64.AsSpan(2, 2), (ushort)(g * 257));
        BinaryPrimitives.WriteUInt16LittleEndian(rgba64.AsSpan(4, 2), (ushort)(b * 257));
        BinaryPrimitives.WriteUInt16LittleEndian(rgba64.AsSpan(6, 2), 0);
        AssertDecodedSinglePixel(TextureFormat.RGBA64, rgba64, b, g, r, 0);

        byte[] rgbaHalf = new byte[8];
        BinaryPrimitives.WriteHalfLittleEndian(rgbaHalf.AsSpan(0, 2), (Half)(r / 255f));
        BinaryPrimitives.WriteHalfLittleEndian(rgbaHalf.AsSpan(2, 2), (Half)(g / 255f));
        BinaryPrimitives.WriteHalfLittleEndian(rgbaHalf.AsSpan(4, 2), (Half)(b / 255f));
        BinaryPrimitives.WriteHalfLittleEndian(rgbaHalf.AsSpan(6, 2), (Half)0f);
        AssertDecodedSinglePixel(TextureFormat.RGBAHalf, rgbaHalf, b, g, r, 0);

        byte[] rgbaFloat = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(rgbaFloat.AsSpan(0, 4), r / 255f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbaFloat.AsSpan(4, 4), g / 255f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbaFloat.AsSpan(8, 4), b / 255f);
        BinaryPrimitives.WriteSingleLittleEndian(rgbaFloat.AsSpan(12, 4), 0f);
        AssertDecodedSinglePixel(TextureFormat.RGBAFloat, rgbaFloat, b, g, r, 0);

        const ushort rgb565Color = (27 << 11) | (35 << 5) | 6;
        byte[] dxt3 = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(dxt3.AsSpan(8, 2), rgb565Color);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt3.AsSpan(10, 2), rgb565Color);
        AssertAllPixelsEqual(DecodeBlock4x4(TextureFormat.DXT3, dxt3), 49, 142, 222, 0);

        byte[] dxt5 = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5.AsSpan(8, 2), rgb565Color);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5.AsSpan(10, 2), rgb565Color);
        AssertAllPixelsEqual(DecodeBlock4x4(TextureFormat.DXT5, dxt5), 49, 142, 222, 0);

        byte[] bc7Mode6 = BuildBc7Mode6SolidBlock(r7: 110, g7: 70, b7: 25, a7: 0);
        AssertAllPixelsEqual(DecodeBlock4x4(TextureFormat.BC7, bc7Mode6), b, g, r, 0);

        byte[] atcRgba8 = new byte[16];
        const ushort rgb555Color = (27 << 10) | (17 << 5) | 6;
        BinaryPrimitives.WriteUInt16LittleEndian(atcRgba8.AsSpan(8, 2), rgb555Color);
        BinaryPrimitives.WriteUInt16LittleEndian(atcRgba8.AsSpan(10, 2), 0xFFFF);
        AssertAllPixelsEqual(DecodeBlock4x4(TextureFormat.ATC_RGBA8, atcRgba8), 49, 140, 222, 0);

        const int tw = 17;
        const int th = 13;
        byte[] bgraImage = new byte[tw * th * 4];
        for (int i = 0; i < bgraImage.Length; i += 4)
        {
            bgraImage[i] = b;
            bgraImage[i + 1] = g;
            bgraImage[i + 2] = r;
            bgraImage[i + 3] = 0;
        }

        byte[] vFlipped = (byte[])bgraImage.Clone();
        ImageExtensions.FlipVerticalInPlace(vFlipped, tw * 4, tw * 4, th);
        AssertAllPixelsEqual(vFlipped, b, g, r, 0);

        byte[] hFlipped = (byte[])bgraImage.Clone();
        TextureSimdKernels.FlipHorizontalBgra32InPlace(hFlipped, tw * 4, tw, th, forceScalar: false);
        AssertAllPixelsEqual(hFlipped, b, g, r, 0);

        using var bitmap = ImageExtensions.CreateBgraUnpremulBitmap(bgraImage, tw, th, flipVertical: false);

        using (var bmpStream = new MemoryStream())
        {
            bitmap.WriteToStream(bmpStream, ImageFormat.Bmp);
            byte[] bmpBytes = bmpStream.ToArray();
            int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(bmpBytes.AsSpan(10, 4));
            AssertAllPixelsEqual(bmpBytes.AsSpan(pixelOffset, tw * th * 4), b, g, r, 0);
        }

        using (var tgaStream = new MemoryStream())
        {
            bitmap.WriteToStream(tgaStream, ImageFormat.Tga);
            byte[] tgaBytes = tgaStream.ToArray();
            Assert.Equal(32, tgaBytes[16]);
            Assert.Equal(0x28, tgaBytes[17]);
            AssertAllPixelsEqual(tgaBytes.AsSpan(18, tw * th * 4), b, g, r, 0);
        }

        byte[]? pngBytes = bitmap.EncodeFastPng();
        Assert.NotNull(pngBytes);
        using (var pngDecoded = ImageExtensions.DecodeBgraUnpremul(pngBytes))
        {
            Assert.NotNull(pngDecoded);
            AssertAllPixelsEqual(ReadTightBgraPixels(pngDecoded!), b, g, r, 0);
        }

        using (var jpegStream = new MemoryStream())
        {
            bitmap.WriteToStream(jpegStream, ImageFormat.Jpeg);
            using var jpegDecoded = ImageExtensions.DecodeBgraUnpremul(jpegStream.ToArray());
            Assert.NotNull(jpegDecoded);
            byte[] jpegPx = ReadTightBgraPixels(jpegDecoded!);
            for (int i = 0; i < jpegPx.Length; i += 4)
            {
                Assert.True(Math.Abs(jpegPx[i] - b) <= 3, $"JPEG B drift: {jpegPx[i]} vs {b}");
                Assert.True(Math.Abs(jpegPx[i + 1] - g) <= 3, $"JPEG G drift: {jpegPx[i + 1]} vs {g}");
                Assert.True(Math.Abs(jpegPx[i + 2] - r) <= 3, $"JPEG R drift: {jpegPx[i + 2]} vs {r}");
            }
        }
    }

    [Fact]
    public void Texture2DArrayConverterSelectsExactReducedMipPerSlice()
    {
        const int baseSize = 1024;
        const int mipCount = 11;
        const int sliceCount = 4;
        const int targetMip = 4;

        long perSliceBytes = ComputeRgba32MipChainBytes(baseSize, baseSize, mipCount);
        var raw = new byte[checked((int)(perSliceBytes * sliceCount))];
        var expectedColors = new (byte R, byte G, byte B, byte A)[sliceCount, mipCount];

        long cursor = 0;
        for (int s = 0; s < sliceCount; s++)
        {
            for (int m = 0; m < mipCount; m++)
            {
                int mw = Math.Max(1, baseSize >> m);
                int mh = Math.Max(1, baseSize >> m);
                byte r = (byte)((s * 55 + m * 17 + 20) & 0xFF);
                byte g = (byte)((s * 41 + m * 29 + 70) & 0xFF);
                byte b = (byte)((s * 67 + m * 13 + 110) & 0xFF);
                expectedColors[s, m] = (r, g, b, 255);

                int levelBytes = mw * mh * 4;
                FillRgba(raw.AsSpan((int)cursor, levelBytes), r, g, b, 255);
                cursor += levelBytes;
            }
        }

        var array = CreateSyntheticTexture2DArray(baseSize, baseSize, sliceCount, mipCount, TextureFormat.RGBA32, raw, (uint)raw.Length);
        var converter = new Texture2DArrayConverter(array);

        for (int s = 0; s < sliceCount; s++)
        {
            using var bitmap = converter.ConvertSliceToImage(s, maxSide: 64, flip: true);
            Assert.NotNull(bitmap);
            Assert.Equal(64, bitmap!.Width);
            Assert.Equal(64, bitmap.Height);

            var expected = expectedColors[s, targetMip];
            var mip0 = expectedColors[s, 0];
            Assert.NotEqual(mip0, expected);

            var px = bitmap.GetPixel(32, 32);
            Assert.Equal(expected.R, px.Red);
            Assert.Equal(expected.G, px.Green);
            Assert.Equal(expected.B, px.Blue);
            Assert.Equal(expected.A, px.Alpha);
        }
    }

    [Fact]
    public void TextureMipmapServiceComputesExactSliceAndCubemapFaceOffsets()
    {
        long t2dSliceStride = ComputeRgba32MipChainBytes(16, 16, 5);
        var t2d = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(new byte[checked((int)(t2dSliceStride * 2))]), pathId: 9101, mipCount: 5, mipMap: true);
        t2d.m_ImageCount = 2;

        var t2dSlice0 = TextureMipmapService.ComputeMipChain(t2d, 0);
        var t2dSlice1 = TextureMipmapService.ComputeMipChain(t2d, 1);
        Assert.Equal(5, t2dSlice0.Count);
        Assert.Equal(5, t2dSlice1.Count);
        Assert.Equal(0L, t2dSlice0[0].ByteOffset);
        Assert.Equal(t2dSliceStride, t2dSlice1[0].ByteOffset);
        Assert.Equal(t2dSliceStride + 16 * 16 * 4L, t2dSlice1[1].ByteOffset);
        Assert.Empty(TextureMipmapService.ComputeMipChain(t2d, -1));
        Assert.Empty(TextureMipmapService.ComputeMipChain(t2d, 2));

        long arrSliceStride = ComputeRgba32MipChainBytes(32, 32, 6);
        long paddedArrStride = arrSliceStride + 128L;
        var arrData = new byte[checked((int)(paddedArrStride * 4))];
        var arr = CreateSyntheticTexture2DArray(32, 32, depth: 4, mipCount: 6, TextureFormat.RGBA32, arrData, (uint)arrData.Length);
        for (int s = 0; s < 4; s++)
        {
            var chain = TextureMipmapService.ComputeMipChain(arr, s);
            Assert.Equal(6, chain.Count);
            Assert.Equal(s * paddedArrStride, chain[0].ByteOffset);
            Assert.Equal(s * paddedArrStride + 32 * 32 * 4L, chain[1].ByteOffset);
            Assert.All(chain, level => Assert.True(level.IsAvailable));
        }
        Assert.Empty(TextureMipmapService.ComputeMipChain(arr, -1));
        Assert.Empty(TextureMipmapService.ComputeMipChain(arr, 4));

        long cubeFaceStride = ComputeRgba32MipChainBytes(16, 16, 5);
        var cubeImage = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(new byte[checked((int)(cubeFaceStride * 6))]), pathId: 9102, mipCount: 5, mipMap: true);
        cubeImage.m_ImageCount = 0;
        var cubemap = CreateSyntheticCubemap(cubeImage);

        for (int face = 0; face < 6; face++)
        {
            var chain = TextureMipmapService.ComputeMipChain(cubemap, face);
            Assert.Equal(5, chain.Count);
            Assert.Equal(face * cubeFaceStride, chain[0].ByteOffset);
            Assert.All(chain, level => Assert.True(level.IsAvailable));
        }
        Assert.Empty(TextureMipmapService.ComputeMipChain(cubemap, -1));
        Assert.Empty(TextureMipmapService.ComputeMipChain(cubemap, 6));
    }

    [Fact]
    public void SwitchBgra32DirectAndHdrFloatRoundTripMatchLinearGroundTruthBitForBit()
    {
        const int blockHeightLog2 = 2;
        byte[] platformBlob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);
        int[] unityVersion = [2022, 3, 0, 1];

        foreach (var (w, h) in new[] { (64, 32), (19, 17) })
        {
            byte[] linearBgra = BuildDeterministicBytes(w * h * 4, seed: 9200 + w * 13 + h);
            linearBgra[0] = 50;
            linearBgra[1] = 140;
            linearBgra[2] = 220;
            linearBgra[3] = 0;
            byte[] swizzledBgra = SwitchTextureDeswizzler.SwizzleMipLevel(linearBgra, TextureFormat.BGRA32, w, h, blockHeightLog2);

            var switchBgraTex = CreateSyntheticTexture(w, h, TextureFormat.BGRA32, new ResourceReader(swizzledBgra), pathId: 9201);
            switchBgraTex.platform = BuildTarget.Switch;
            switchBgraTex.version = unityVersion;
            switchBgraTex.m_PlatformBlob = platformBlob;

            var converter = new Texture2DConverter(switchBgraTex);
            Assert.True(converter.CanDecode());

            byte[] arrayOut = new byte[w * h * 4];
            Assert.True(converter.DecodeTexture2D(arrayOut));
            Assert.Equal(linearBgra, arrayOut);

            byte[] spanOut = new byte[w * h * 4];
            Assert.True(converter.DecodeTexture2D(spanOut.AsSpan()));
            Assert.Equal(linearBgra, spanOut);
        }

        const int hdrW = 32;
        const int hdrH = 16;

        byte[] linearHalf = new byte[hdrW * hdrH * 8];
        float[] expectedHalfFloats = new float[hdrW * hdrH * 4];
        for (int i = 0; i < hdrW * hdrH * 4; i++)
        {
            Half hVal = (Half)((i % 4 == 3) ? (i % 8 == 3 ? 0.0f : 0.25f) : ((i % 19) * 0.35f - 1.0f));
            BinaryPrimitives.WriteHalfLittleEndian(linearHalf.AsSpan(i * 2, 2), hVal);
            expectedHalfFloats[i] = (float)hVal;
        }
        byte[] swizzledHalf = SwitchTextureDeswizzler.SwizzleMipLevel(linearHalf, TextureFormat.RGBAHalf, hdrW, hdrH, blockHeightLog2);
        var switchHalfTex = CreateSyntheticTexture(hdrW, hdrH, TextureFormat.RGBAHalf, new ResourceReader(swizzledHalf), pathId: 9202);
        switchHalfTex.platform = BuildTarget.Switch;
        switchHalfTex.version = unityVersion;
        switchHalfTex.m_PlatformBlob = platformBlob;

        Assert.True(HdrTextureExporter.TryDecodeLinearRgbaFloat(switchHalfTex, out float[] decodedHalfFloats, out int hw, out int hh, flipVertical: false));
        Assert.Equal(hdrW, hw);
        Assert.Equal(hdrH, hh);
        for (int i = 0; i < expectedHalfFloats.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToUInt32Bits(expectedHalfFloats[i]), BitConverter.SingleToUInt32Bits(decodedHalfFloats[i]));
        }

        byte[] linearFloat = new byte[hdrW * hdrH * 16];
        float[] expectedFloats = new float[hdrW * hdrH * 4];
        for (int i = 0; i < hdrW * hdrH * 4; i++)
        {
            float fVal = (i % 4 == 3) ? (i % 8 == 3 ? 0.0f : 0.75f) : ((i % 23) * 0.41f - 2.0f);
            BinaryPrimitives.WriteSingleLittleEndian(linearFloat.AsSpan(i * 4, 4), fVal);
            expectedFloats[i] = fVal;
        }
        byte[] swizzledFloat = SwitchTextureDeswizzler.SwizzleMipLevel(linearFloat, TextureFormat.RGBAFloat, hdrW, hdrH, blockHeightLog2);
        var switchFloatTex = CreateSyntheticTexture(hdrW, hdrH, TextureFormat.RGBAFloat, new ResourceReader(swizzledFloat), pathId: 9203);
        switchFloatTex.platform = BuildTarget.Switch;
        switchFloatTex.version = unityVersion;
        switchFloatTex.m_PlatformBlob = platformBlob;

        Assert.True(HdrTextureExporter.TryDecodeLinearRgbaFloat(switchFloatTex, out float[] decodedFloats, out int fw, out int fh, flipVertical: false));
        Assert.Equal(hdrW, fw);
        Assert.Equal(hdrH, fh);
        for (int i = 0; i < expectedFloats.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToUInt32Bits(expectedFloats[i]), BitConverter.SingleToUInt32Bits(decodedFloats[i]));
        }
    }

    [Fact]
    public void SpriteHelperTightPackingUsesMipFastPathAndMasksExteriorPixels()
    {
        SpriteHelper.ClearAtlasCache();
        try
        {
            const int atlasSize = 1024;
            const int mipCount = 11;
            const int targetMip = 2;

            var atlasBytes = new byte[checked((int)ComputeRgba32MipChainBytes(atlasSize, atlasSize, mipCount))];
            int offset = 0;
            for (int level = 0; level < mipCount; level++)
            {
                int mw = Math.Max(1, atlasSize >> level);
                int mh = Math.Max(1, atlasSize >> level);
                int levelBytes = mw * mh * 4;
                if (level == 0)
                {
                    FillRgba(atlasBytes.AsSpan(offset, levelBytes), 255, 0, 255, 255);
                }
                else if (level == targetMip)
                {
                    FillRgba(atlasBytes.AsSpan(offset, levelBytes), 40, 190, 80, 255);
                }
                else
                {
                    FillRgba(atlasBytes.AsSpan(offset, levelBytes), 15, 15, 15, 255);
                }
                offset += levelBytes;
            }

            var file = CreateMinimalSerializedFile("tight_mip_atlas.assets");
            var atlasTex = CreateSyntheticTexture(atlasSize, atlasSize, TextureFormat.RGBA32, new ResourceReader(atlasBytes), pathId: 9301, assetsFile: file, mipCount: mipCount, mipMap: true);
            file.AddObject(atlasTex);

            var sprite = CreateLinkedSprite(file, atlasTex.m_PathID, 256, 256, 256, 256, packingMode: SpritePackingMode.Tight, packingRotation: SpritePackingRotation.None, packed: 1);
            sprite.m_Pivot = new Vector2(0.5f, 0.5f);
            sprite.m_PixelsToUnits = 1f;
            sprite.m_RD.vertices =
            [
                CreateSpriteVertex(-80f, -80f),
                CreateSpriteVertex(80f, -80f),
                CreateSpriteVertex(-80f, 80f)
            ];
            sprite.m_RD.indices = [0, 1, 2];

            using var thumb = sprite.GetThumbnailImage(maxSide: 64, TextureThumbnailColorOptions.Default, out var decodeInfo);
            Assert.NotNull(thumb);
            Assert.True(decodeInfo.UsedMipFastPath);
            Assert.Equal(targetMip, decodeInfo.SelectedMipLevel);
            Assert.Equal(64, thumb!.Width);
            Assert.Equal(64, thumb.Height);

            var interior = thumb.GetPixel(16, 47);
            Assert.Equal(40, interior.Red);
            Assert.Equal(190, interior.Green);
            Assert.Equal(80, interior.Blue);
            Assert.Equal(255, interior.Alpha);

            var exteriorA = thumb.GetPixel(56, 7);
            Assert.Equal(0, exteriorA.Alpha);
            Assert.Equal(0, exteriorA.Red);
            Assert.Equal(0, exteriorA.Green);
            Assert.Equal(0, exteriorA.Blue);

            var exteriorB = thumb.GetPixel(5, 58);
            Assert.Equal(0, exteriorB.Alpha);
        }
        finally
        {
            SpriteHelper.ClearAtlasCache();
        }
    }

    [Fact]
    public void PreviewTextureFormatInfoComputesExactBlockSizesAcrossCompressedFormats()
    {
        (PreviewTextureFormat Format, int BlockDim, int BytesPerBlock)[] specs =
        [
            (PreviewTextureFormat.Bc1Unorm, 4, 8),
            (PreviewTextureFormat.Bc2Unorm, 4, 16),
            (PreviewTextureFormat.Bc3Unorm, 4, 16),
            (PreviewTextureFormat.Bc4Unorm, 4, 8),
            (PreviewTextureFormat.Bc5Unorm, 4, 16),
            (PreviewTextureFormat.Bc6hUf16, 4, 16),
            (PreviewTextureFormat.Bc7Unorm, 4, 16),
            (PreviewTextureFormat.Etc2Rgb8Unorm, 4, 8),
            (PreviewTextureFormat.Etc2Rgb8A1Unorm, 4, 8),
            (PreviewTextureFormat.Etc2Rgba8Unorm, 4, 16),
            (PreviewTextureFormat.EacR11Unorm, 4, 8),
            (PreviewTextureFormat.EacR11Snorm, 4, 8),
            (PreviewTextureFormat.EacRg11Unorm, 4, 16),
            (PreviewTextureFormat.EacRg11Snorm, 4, 16),
            (PreviewTextureFormat.Astc4x4Unorm, 4, 16),
            (PreviewTextureFormat.Astc5x5Unorm, 5, 16),
            (PreviewTextureFormat.Astc6x6Unorm, 6, 16),
            (PreviewTextureFormat.Astc8x8Unorm, 8, 16),
            (PreviewTextureFormat.Astc10x10Unorm, 10, 16),
            (PreviewTextureFormat.Astc12x12Unorm, 12, 16)
        ];

        foreach (var (format, blockDim, bytesPerBlock) in specs)
        {
            Assert.Equal(blockDim, PreviewTextureFormatInfo.GetBlockWidth(format));
            Assert.Equal(blockDim, PreviewTextureFormatInfo.GetBlockHeight(format));
            Assert.Equal(bytesPerBlock, PreviewTextureFormatInfo.GetBytesPerBlock(format));

            foreach (var (w, h) in new[] { (64, 64), (17, 13), (1, 1) })
            {
                int expectedCols = (w + blockDim - 1) / blockDim;
                int expectedRows = (h + blockDim - 1) / blockDim;
                Assert.Equal(
                    expectedCols * expectedRows * bytesPerBlock,
                    PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, w, h));
            }
        }
    }

    [Fact]
    public void VulkanAndOpenGlResolveCompressedFormatsAndFallbacksAndSrgbMipsCorrectly()
    {
        var vkFull = new VulkanTextureFormats(CreateVulkanCaps(bc: true, etc2: true, astc: true));
        var vkNone = new VulkanTextureFormats(CreateVulkanCaps(bc: false, etc2: false, astc: false));

        var vkBc2Direct = vkFull.ResolveTextureFormat(PreviewTextureFormat.Bc2Unorm, srgb: true);
        Assert.Equal(VulkanApi.VK_FORMAT_BC2_SRGB_BLOCK, vkBc2Direct.VkFormat);
        Assert.True(vkBc2Direct.IsCompressed);
        Assert.Equal(CpuUploadTransform.None, vkBc2Direct.UploadTransform);

        var vkBc2Fallback = vkNone.ResolveTextureFormat(PreviewTextureFormat.Bc2Unorm, srgb: false);
        Assert.Equal(VulkanApi.VK_FORMAT_B8G8R8A8_UNORM, vkBc2Fallback.VkFormat);
        Assert.False(vkBc2Fallback.IsCompressed);
        Assert.Equal(CpuUploadTransform.DecodeBcToBgra8, vkBc2Fallback.UploadTransform);

        byte[] dxt3Block = BuildDeterministicBytes(16, seed: 9401);
        byte[] expectedDxt3 = new byte[4 * 4 * 4];
        Assert.True(TextureDecoder.DecodeDXT3(dxt3Block, 4, 4, expectedDxt3));
        byte[] vkPrepared = VulkanTextureFormats.PrepareUploadBytes2D(PreviewTextureFormat.Bc2Unorm, vkBc2Fallback, dxt3Block, 4, 4);
        Assert.Equal(expectedDxt3, vkPrepared);

        (PreviewTextureFormat Format, uint VkUnorm, uint VkSrgb, uint GlUnorm, uint GlSrgb, bool IsEac)[] mobileFormats =
        [
            (PreviewTextureFormat.Etc2Rgb8Unorm, VulkanApi.VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK, VulkanApi.VK_FORMAT_ETC2_R8G8B8_SRGB_BLOCK, GlDispatchTable.GL_COMPRESSED_RGB8_ETC2, GlDispatchTable.GL_COMPRESSED_SRGB8_ETC2, false),
            (PreviewTextureFormat.Etc2Rgba8Unorm, VulkanApi.VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK, VulkanApi.VK_FORMAT_ETC2_R8G8B8A8_SRGB_BLOCK, GlDispatchTable.GL_COMPRESSED_RGBA8_ETC2_EAC, GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ETC2_EAC, false),
            (PreviewTextureFormat.EacRg11Unorm, VulkanApi.VK_FORMAT_EAC_R11G11_UNORM_BLOCK, VulkanApi.VK_FORMAT_EAC_R11G11_UNORM_BLOCK, GlDispatchTable.GL_COMPRESSED_RG11_EAC, GlDispatchTable.GL_COMPRESSED_RG11_EAC, true),
            (PreviewTextureFormat.Astc6x6Unorm, VulkanApi.VK_FORMAT_ASTC_6x6_UNORM_BLOCK, VulkanApi.VK_FORMAT_ASTC_6x6_SRGB_BLOCK, GlDispatchTable.GL_COMPRESSED_RGBA_ASTC_6x6_KHR, GlDispatchTable.GL_COMPRESSED_SRGB8_ALPHA8_ASTC_6x6_KHR, false)
        ];

        var glFull = new OpenGlTextureUploader(null!, null!, CreateOpenGlCaps(s3tc: true, rgtc: true, bptc: true, etc2: true, astc: true), null!);
        var glNone = new OpenGlTextureUploader(null!, null!, CreateOpenGlCaps(s3tc: false, rgtc: false, bptc: false, etc2: false, astc: false), null!);

        var glBc2Direct = glFull.ResolveTextureFormat(PreviewTextureFormat.Bc2Unorm, srgb: true, out bool glBc2DirectCpu);
        Assert.Equal(GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT3_EXT, glBc2Direct.InternalFormat);
        Assert.True(glBc2Direct.IsCompressed);
        Assert.False(glBc2DirectCpu);

        var glBc2Fallback = glNone.ResolveTextureFormat(PreviewTextureFormat.Bc2Unorm, srgb: false, out bool glBc2FallbackCpu);
        Assert.Equal(GlDispatchTable.GL_RGBA8, glBc2Fallback.InternalFormat);
        Assert.False(glBc2Fallback.IsCompressed);
        Assert.True(glBc2FallbackCpu);

        foreach (var (format, vkUnorm, vkSrgb, glUnorm, glSrgb, isEac) in mobileFormats)
        {
            var vk2d = vkFull.ResolveTextureFormat(format, srgb: true, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(vkSrgb, vk2d.VkFormat);
            Assert.True(vk2d.IsCompressed);
            Assert.Equal(CpuUploadTransform.None, vk2d.UploadTransform);

            var vk2dLinear = vkFull.ResolveTextureFormat(format, srgb: false, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(vkUnorm, vk2dLinear.VkFormat);

            var vk2dNoSupport = vkNone.ResolveTextureFormat(format, srgb: true, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(isEac ? VulkanApi.VK_FORMAT_R16G16_SFLOAT : VulkanApi.VK_FORMAT_B8G8R8A8_SRGB, vk2dNoSupport.VkFormat);
            Assert.False(vk2dNoSupport.IsCompressed);
            Assert.Equal(isEac ? CpuUploadTransform.DecodeEacRg11ToRg16Float : CpuUploadTransform.DecodeBcToBgra8, vk2dNoSupport.UploadTransform);

            var vk3d = vkFull.ResolveTextureFormat(format, srgb: true, ShaderPreviewTextureDimension.Texture3D);
            Assert.Equal(isEac ? VulkanApi.VK_FORMAT_R16G16_SFLOAT : VulkanApi.VK_FORMAT_B8G8R8A8_SRGB, vk3d.VkFormat);
            Assert.False(vk3d.IsCompressed);
            Assert.Equal(isEac ? CpuUploadTransform.DecodeEacRg11ToRg16Float : CpuUploadTransform.DecodeBcToBgra8, vk3d.UploadTransform);

            var gl2d = glFull.ResolveTextureFormat(format, srgb: true, out bool gl2dCpu, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(glSrgb, gl2d.InternalFormat);
            Assert.True(gl2d.IsCompressed);
            Assert.False(gl2dCpu);

            var gl2dLinear = glFull.ResolveTextureFormat(format, srgb: false, out bool gl2dLinCpu, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(glUnorm, gl2dLinear.InternalFormat);
            Assert.False(gl2dLinCpu);

            var gl2dNoSupport = glNone.ResolveTextureFormat(format, srgb: true, out bool gl2dNoSupCpu, ShaderPreviewTextureDimension.Texture2D);
            Assert.Equal(isEac ? GlDispatchTable.GL_RG16F : GlDispatchTable.GL_SRGB8_ALPHA8, gl2dNoSupport.InternalFormat);
            Assert.False(gl2dNoSupport.IsCompressed);
            Assert.True(gl2dNoSupCpu);

            var gl3d = glFull.ResolveTextureFormat(format, srgb: true, out bool gl3dCpu, ShaderPreviewTextureDimension.Texture3D);
            Assert.Equal(isEac ? GlDispatchTable.GL_RG16F : GlDispatchTable.GL_SRGB8_ALPHA8, gl3d.InternalFormat);
            Assert.False(gl3d.IsCompressed);
            Assert.True(gl3dCpu);
        }

        const int mipSrcSize = 32;
        byte[] prev = new byte[mipSrcSize * mipSrcSize * 4];
        for (int i = 0; i < prev.Length; i++)
        {
            prev[i] = (byte)((i * 19 + 7) & 0xFF);
        }

        byte[] srgbNext = new byte[(mipSrcSize / 2) * (mipSrcSize / 2) * 4];
        VulkanTextureFormats.GenerateRgba8MipLevel(prev, mipSrcSize, mipSrcSize, srgbNext, mipSrcSize / 2, mipSrcSize / 2, srgb: true);

        byte[] linearNext = new byte[(mipSrcSize / 2) * (mipSrcSize / 2) * 4];
        VulkanTextureFormats.GenerateRgba8MipLevel(prev, mipSrcSize, mipSrcSize, linearNext, mipSrcSize / 2, mipSrcSize / 2, srgb: false);

        for (int y = 0; y < mipSrcSize / 2; y++)
        {
            for (int x = 0; x < mipSrcSize / 2; x++)
            {
                int i00 = ((y * 2) * mipSrcSize + (x * 2)) * 4;
                int i10 = ((y * 2) * mipSrcSize + (x * 2 + 1)) * 4;
                int i01 = ((y * 2 + 1) * mipSrcSize + (x * 2)) * 4;
                int i11 = ((y * 2 + 1) * mipSrcSize + (x * 2 + 1)) * 4;
                int dst = (y * (mipSrcSize / 2) + x) * 4;

                for (int c = 0; c < 3; c++)
                {
                    float avgLinear = 0.25f * (
                        SrgbToLinearRef(prev[i00 + c]) +
                        SrgbToLinearRef(prev[i10 + c]) +
                        SrgbToLinearRef(prev[i01 + c]) +
                        SrgbToLinearRef(prev[i11 + c]));
                    byte refSrgb = Texture2DConverter.LinearToSrgbByte(avgLinear);
                    Assert.True(Math.Abs(srgbNext[dst + c] - refSrgb) <= 1, $"sRGB mip LUT diff at ({x},{y},{c}): {srgbNext[dst + c]} vs {refSrgb}");

                    byte refLinear = (byte)((prev[i00 + c] + prev[i10 + c] + prev[i01 + c] + prev[i11 + c] + 2) >> 2);
                    Assert.Equal(refLinear, linearNext[dst + c]);
                }

                byte refAlpha = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                Assert.Equal(refAlpha, srgbNext[dst + 3]);
                Assert.Equal(refAlpha, linearNext[dst + 3]);
            }
        }
    }

    [Fact]
    public void ShaderTextureDecoderMapsCompressed2DExcludesCompressed3DAndLeavesArgbInputUnchanged()
    {
        (TextureFormat UnityFormat, PreviewTextureFormat ExpectedFormat, bool ExpectedSrgb, int BytesPerBlock, int BlockDim)[] direct2DCases =
        [
            (TextureFormat.DXT3, PreviewTextureFormat.Bc2Unorm, true, 16, 4),
            (TextureFormat.ETC2_RGBA8, PreviewTextureFormat.Etc2Rgba8Unorm, true, 16, 4),
            (TextureFormat.EAC_RG, PreviewTextureFormat.EacRg11Unorm, false, 16, 4),
            (TextureFormat.ASTC_RGBA_6x6, PreviewTextureFormat.Astc6x6Unorm, true, 16, 6)
        ];

        foreach (var (unityFormat, expectedFormat, expectedSrgb, bytesPerBlock, blockDim) in direct2DCases)
        {
            const int size = 12;
            int blocks = (size + blockDim - 1) / blockDim;
            byte[] raw = BuildDeterministicBytes(blocks * blocks * bytesPerBlock, seed: 9600 + (int)unityFormat);
            var tex2d = CreateSyntheticTexture(size, size, unityFormat, new ResourceReader(raw), pathId: 9600 + (int)unityFormat, mipCount: 1, mipMap: false);
            tex2d.m_TextureSettings = new GLTextureSettings();

            var decoded2d = ShaderTextureDecoder.ReadTextureUncached(tex2d, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true, assetCacheKey: null);
            Assert.True(decoded2d.BlockCompressed);
            Assert.Equal(expectedFormat, decoded2d.Format);
            Assert.Equal(expectedSrgb, decoded2d.Srgb);
            Assert.Equal(raw, decoded2d.Pixels);
        }

        (TextureFormat UnityFormat, bool ExpectedSrgb, int BytesPerBlock, int BlockDim)[] volume3DCases =
        [
            (TextureFormat.ETC2_RGBA8, true, 16, 4),
            (TextureFormat.EAC_RG, false, 16, 4),
            (TextureFormat.ASTC_RGBA_6x6, true, 16, 6)
        ];

        foreach (var (unityFormat, expectedSrgb, bytesPerBlock, blockDim) in volume3DCases)
        {
            const int size = 12;
            const int depth = 2;
            int blocks = (size + blockDim - 1) / blockDim;
            byte[] raw = BuildDeterministicBytes(blocks * blocks * bytesPerBlock * depth, seed: 9700 + (int)unityFormat);
            var tex3d = CreateSyntheticTexture3D(size, size, depth, unityFormat, raw);

            var decoded3d = ShaderTextureDecoder.ReadTextureUncached(tex3d, ShaderPreviewTextureDimension.Texture3D, linearColorSpace: true, assetCacheKey: null);
            Assert.False(decoded3d.BlockCompressed);
            var expectedFormat = unityFormat == TextureFormat.EAC_RG
                ? PreviewTextureFormat.Rg16Float
                : PreviewTextureFormat.Rgba8Unorm;
            Assert.Equal(expectedFormat, decoded3d.Format);
            Assert.Equal(expectedSrgb, decoded3d.Srgb);
            Assert.Equal(size * size * depth * 4, decoded3d.Pixels.Length);

            int sliceCompressedBytes = blocks * blocks * bytesPerBlock;
            int sliceOutBytes = size * size * 4;
            byte[] expected3d = new byte[sliceOutBytes * depth];
            for (int z = 0; z < depth; z++)
            {
                ReadOnlySpan<byte> sliceSrc = raw.AsSpan(z * sliceCompressedBytes, sliceCompressedBytes);
                Span<byte> sliceDst = expected3d.AsSpan(z * sliceOutBytes, sliceOutBytes);
                if (unityFormat == TextureFormat.EAC_RG)
                {
                    ShaderTextureFallbackDecoder.DecodeEacRg11ToRg16Float(sliceSrc, size, size, sliceDst);
                    continue;
                }
                bool ok = unityFormat switch
                {
                    TextureFormat.ETC2_RGBA8 => TextureDecoder.DecodeETC2A8(sliceSrc, size, size, sliceDst),
                    TextureFormat.ASTC_RGBA_6x6 => TextureDecoder.DecodeASTC(sliceSrc, size, size, 6, 6, sliceDst),
                    _ => false
                };
                Assert.True(ok);
            }
            if (unityFormat != TextureFormat.EAC_RG)
            {
                Texture2DConverter.SwizzleRgbaBgra(expected3d, expected3d);
            }
            Assert.Equal(expected3d, decoded3d.Pixels);
        }

        byte[] argbInput = BuildDeterministicBytes(51 * 4, seed: 9801);
        argbInput[0] = 0;
        argbInput[1] = 220;
        argbInput[2] = 140;
        argbInput[3] = 50;
        byte[] originalSnapshot = (byte[])argbInput.Clone();

        byte[] converted = (byte[])ShaderConvertArgb32ToRgba32Method.Invoke(null, [argbInput, "argb_immutability"])!;
        Assert.Equal(originalSnapshot, argbInput);
        Assert.Equal(originalSnapshot.Length, converted.Length);
        for (int i = 0; i < originalSnapshot.Length; i += 4)
        {
            Assert.Equal(originalSnapshot[i + 1], converted[i]);
            Assert.Equal(originalSnapshot[i + 2], converted[i + 1]);
            Assert.Equal(originalSnapshot[i + 3], converted[i + 2]);
            Assert.Equal(originalSnapshot[i], converted[i + 3]);
        }
    }

    private static List<TextureDecoder.TextureSimdLevel> GetSupportedNativeSimdLevels(TextureDecoder.TextureSimdLevel hwLevel)
    {
        if (hwLevel == TextureDecoder.TextureSimdLevel.Neon)
        {
            return [TextureDecoder.TextureSimdLevel.Neon];
        }

        var levels = new List<TextureDecoder.TextureSimdLevel>();
        int maxLevel = Math.Min((int)hwLevel, (int)TextureDecoder.TextureSimdLevel.Avx512);
        for (int level = (int)TextureDecoder.TextureSimdLevel.Sse2; level <= maxLevel; level++)
        {
            levels.Add((TextureDecoder.TextureSimdLevel)level);
        }
        return levels;
    }

    private static void AssertManagedDecodeParity(
        TextureFormat format,
        int width,
        int height,
        byte[] input,
        bool applyHdrToneMapping,
        int maxAllowedDiff)
    {
        byte[] scalar = DecodeWithScalarFlag(format, width, height, input, applyHdrToneMapping, forceScalar: true);
        byte[] simd = DecodeWithScalarFlag(format, width, height, input, applyHdrToneMapping, forceScalar: false);
        AssertMaxChannelDiff(scalar, simd, maxAllowedDiff, $"{format} {width}x{height} hdr={applyHdrToneMapping}");
    }

    private static void SetAndVerifyNativeSimdLevel(TextureDecoder.TextureSimdLevel level)
    {
        TextureDecoder.SetSimdLevelOverride((int)level);
        Assert.Equal(level, TextureDecoder.GetActiveSimdLevel());
    }

    private static byte[] BuildReference32BitBgra(TextureFormat format, ReadOnlySpan<byte> input)
    {
        byte[] output = new byte[input.Length];
        for (int i = 0; i < input.Length; i += 4)
        {
            switch (format)
            {
                case TextureFormat.RGBA32:
                    output[i] = input[i + 2];
                    output[i + 1] = input[i + 1];
                    output[i + 2] = input[i];
                    output[i + 3] = input[i + 3];
                    break;
                case TextureFormat.ARGB32:
                    output[i] = input[i + 3];
                    output[i + 1] = input[i + 2];
                    output[i + 2] = input[i + 1];
                    output[i + 3] = input[i];
                    break;
                case TextureFormat.BGRA32:
                    output[i] = input[i];
                    output[i + 1] = input[i + 1];
                    output[i + 2] = input[i + 2];
                    output[i + 3] = input[i + 3];
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format), format, null);
            }
        }
        return output;
    }

    private static byte[] DecodeWithScalarFlag(
        TextureFormat format,
        int width,
        int height,
        byte[] input,
        bool applyHdrToneMapping,
        bool forceScalar)
    {
        var tex = CreateSyntheticTexture(width, height, format, new ResourceReader(input), pathId: 1);
        var converter = new Texture2DConverter(tex);
        Assert.True(converter.CanDecode(), $"Converter should support {format} {width}x{height}.");
        byte[] output = new byte[width * height * 4];
        Assert.True(converter.DecodeTexture2D(output.AsSpan(), applyHdrToneMapping, forceScalar), $"Decode failed for {format} {width}x{height}.");
        return output;
    }

    private static byte[] DecodeWithPlatform(
        TextureFormat format,
        int width,
        int height,
        byte[] input,
        BuildTarget platform,
        bool forceScalar)
    {
        var tex = CreateSyntheticTexture(width, height, format, new ResourceReader(input), pathId: 1);
        tex.platform = platform;
        var converter = new Texture2DConverter(tex);
        Assert.True(converter.CanDecode());
        byte[] output = new byte[width * height * 4];
        Assert.True(converter.DecodeTexture2D(output.AsSpan(), applyHdrToneMapping: false, forceScalar));
        return output;
    }

    private static void AssertHasNonOpaqueParity(byte[] bgra, bool expected)
    {
        bool scalar = TextureSimdKernels.HasNonOpaqueAlpha(bgra, forceScalar: true);
        bool simd = TextureSimdKernels.HasNonOpaqueAlpha(bgra, forceScalar: false);
        Assert.Equal(expected, scalar);
        Assert.Equal(scalar, simd);
    }

    private static void AssertDecodedSinglePixel(TextureFormat format, byte[] rawInput, byte expectedB, byte expectedG, byte expectedR, byte expectedA)
    {
        var tex = CreateSyntheticTexture(1, 1, format, new ResourceReader(rawInput), pathId: 8500 + (int)format);
        var converter = new Texture2DConverter(tex);
        Assert.True(converter.CanDecode());
        byte[] outBgra = new byte[4];
        Assert.True(converter.DecodeTexture2D(outBgra));
        Assert.Equal(expectedB, outBgra[0]);
        Assert.Equal(expectedG, outBgra[1]);
        Assert.Equal(expectedR, outBgra[2]);
        Assert.Equal(expectedA, outBgra[3]);
    }

    private static byte[] DecodeBlock4x4(TextureFormat format, byte[] block)
    {
        var tex = CreateSyntheticTexture(4, 4, format, new ResourceReader(block), pathId: 8600 + (int)format);
        var converter = new Texture2DConverter(tex);
        Assert.True(converter.CanDecode());
        byte[] outBgra = new byte[4 * 4 * 4];
        Assert.True(converter.DecodeTexture2D(outBgra));
        return outBgra;
    }

    private static void AssertAllPixelsEqual(ReadOnlySpan<byte> bgra, byte expectedB, byte expectedG, byte expectedR, byte expectedA)
    {
        Assert.True(bgra.Length >= 4 && bgra.Length % 4 == 0);
        for (int i = 0; i < bgra.Length; i += 4)
        {
            Assert.Equal(expectedB, bgra[i]);
            Assert.Equal(expectedG, bgra[i + 1]);
            Assert.Equal(expectedR, bgra[i + 2]);
            Assert.Equal(expectedA, bgra[i + 3]);
        }
    }

    private static void AssertMaxChannelDiff(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, int maxAllowedDiff, string context)
    {
        Assert.Equal(expected.Length, actual.Length);
        int maxDiff = 0;
        int worstIndex = -1;
        for (int i = 0; i < expected.Length; i++)
        {
            int diff = Math.Abs(expected[i] - actual[i]);
            if (diff > maxDiff)
            {
                maxDiff = diff;
                worstIndex = i;
            }
        }
        Assert.True(
            maxDiff <= maxAllowedDiff,
            $"{context}: max channel diff {maxDiff} exceeded {maxAllowedDiff} at byte {worstIndex} (scalar={expected[Math.Max(0, worstIndex)]}, simd={actual[Math.Max(0, worstIndex)]}).");
    }

    private static byte[] BuildDeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        var rng = new Random(seed);
        rng.NextBytes(data);
        return data;
    }

    private static byte[] BuildSyntheticYuy2(int width, int height, int seed)
    {
        int halfWidth = width / 2;
        bool hasOdd = (width & 1) != 0;
        int rowStride = halfWidth * 4 + (hasOdd ? 2 : 0);
        byte[] data = BuildDeterministicBytes(rowStride * height, seed);
        return data;
    }

    private static byte[] BuildDxt5NormalMapBgra(int pixelCount)
    {
        var bgra = new byte[pixelCount * 4];
        for (int i = 0; i < pixelCount; i++)
        {
            float angle = i * 0.37f;
            float radius = 0.25f + (i % 7) * 0.08f;
            byte nx = (byte)Math.Clamp((int)MathF.Round((MathF.Cos(angle) * radius * 0.5f + 0.5f) * 255f), 20, 235);
            byte ny = (byte)Math.Clamp((int)MathF.Round((MathF.Sin(angle) * radius * 0.5f + 0.5f) * 255f), 20, 235);
            int o = i * 4;
            bgra[o] = 0;
            bgra[o + 1] = ny;
            bgra[o + 2] = 255;
            bgra[o + 3] = nx;
        }
        return bgra;
    }

    private static byte[] BuildAllModesBc7Data(int blocksX, int blocksY, int seed)
    {
        int blockCount = blocksX * blocksY;
        byte[] data = BuildDeterministicBytes(blockCount * 16, seed);
        for (int i = 0; i < blockCount; i++)
        {
            int mode = i % 9;
            int offset = i * 16;
            if (mode < 8)
            {
                byte mask = (byte)((1 << (mode + 1)) - 1);
                data[offset] = (byte)((data[offset] & ~mask) | (1 << mode));
            }
            else
            {
                data[offset] = 0;
            }
        }
        return data;
    }

    private static byte[] BuildMultiModeBc6hData(int blocksX, int blocksY, int seed)
    {
        int blockCount = blocksX * blocksY;
        byte[] data = BuildDeterministicBytes(blockCount * 16, seed);
        for (int i = 0; i < blockCount; i++)
        {
            int mode = ValidBc6hModes[i % ValidBc6hModes.Length];
            int offset = i * 16;
            if (mode <= 1)
            {
                data[offset] = (byte)((data[offset] & ~0x03) | mode);
            }
            else
            {
                data[offset] = (byte)((data[offset] & ~0x1F) | mode);
            }
        }
        return data;
    }

    private static byte[] BuildDiverseEtcData8(int blocksX, int blocksY, int seed)
    {
        int blockCount = blocksX * blocksY;
        byte[] data = BuildDeterministicBytes(blockCount * 8, seed);
        for (int i = 0; i < blockCount; i++)
        {
            int offset = i * 8;
            switch (i % 5)
            {
                case 0:
                    data[offset + 3] &= 0xFD;
                    break;
                case 1:
                    data[offset + 3] |= 0x02;
                    data[offset] = 0x80;
                    data[offset + 1] = 0x80;
                    data[offset + 2] = 0x80;
                    break;
                case 2:
                    data[offset + 3] |= 0x02;
                    data[offset] = 0xF9;
                    break;
                case 3:
                    data[offset + 3] |= 0x02;
                    data[offset] = 0x80;
                    data[offset + 1] = 0xF9;
                    break;
                case 4:
                    data[offset + 3] |= 0x02;
                    data[offset] = 0x80;
                    data[offset + 1] = 0x80;
                    data[offset + 2] = 0xF9;
                    break;
            }
        }
        return data;
    }

    private static byte[] BuildDiverseEtc2A8Data(int blocksX, int blocksY, int seed)
    {
        int blockCount = blocksX * blocksY;
        byte[] rgb = BuildDiverseEtcData8(blocksX, blocksY, seed + 19);
        byte[] alpha = BuildDeterministicBytes(blockCount * 8, seed);
        byte[] combined = new byte[blockCount * 16];
        for (int i = 0; i < blockCount; i++)
        {
            Buffer.BlockCopy(alpha, i * 8, combined, i * 16, 8);
            Buffer.BlockCopy(rgb, i * 8, combined, i * 16 + 8, 8);
        }
        return combined;
    }

    private static byte[] BuildDiverseAstcData(int blocksX, int blocksY, int seed)
    {
        int blockCount = blocksX * blocksY;
        byte[] data = BuildDeterministicBytes(blockCount * 16, seed);
        for (int i = 0; i < blockCount; i++)
        {
            if (i % 4 == 0)
            {
                int o = i * 16;
                data[o] = 0xFC;
                data[o + 1] = 0xFD;
                data[o + 2] = 0xFF;
                data[o + 3] = 0xFF;
                data[o + 4] = 0xFF;
                data[o + 5] = 0xFF;
                data[o + 6] = 0xFF;
                data[o + 7] = 0xFF;
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(o + 8, 2), (ushort)((i * 2113) & 0xFFFF));
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(o + 10, 2), (ushort)((i * 4057 + 12345) & 0xFFFF));
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(o + 12, 2), (ushort)((i * 7919 + 54321) & 0xFFFF));
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(o + 14, 2), (ushort)((i * 1543 + 32768) & 0xFFFF));
            }
        }
        return data;
    }

    private static byte[] BuildBc6hMode3Block(ushort r0, ushort g0, ushort b0, ushort r1, ushort g1, ushort b1)
    {
        var block = new byte[16];
        int bitPos = 0;
        WriteBitsLe(block, ref bitPos, 3u, 5);
        WriteBitsLe(block, ref bitPos, r0, 10);
        WriteBitsLe(block, ref bitPos, g0, 10);
        WriteBitsLe(block, ref bitPos, b0, 10);
        WriteBitsLe(block, ref bitPos, r1, 10);
        WriteBitsLe(block, ref bitPos, g1, 10);
        WriteBitsLe(block, ref bitPos, b1, 10);
        return block;
    }

    private static byte[] BuildBc7Mode6SolidBlock(byte r7, byte g7, byte b7, byte a7)
    {
        var block = new byte[16];
        int bitPos = 0;
        WriteBitsLe(block, ref bitPos, 0x40u, 7);
        WriteBitsLe(block, ref bitPos, r7, 7);
        WriteBitsLe(block, ref bitPos, r7, 7);
        WriteBitsLe(block, ref bitPos, g7, 7);
        WriteBitsLe(block, ref bitPos, g7, 7);
        WriteBitsLe(block, ref bitPos, b7, 7);
        WriteBitsLe(block, ref bitPos, b7, 7);
        WriteBitsLe(block, ref bitPos, a7, 7);
        WriteBitsLe(block, ref bitPos, a7, 7);
        return block;
    }

    private static void WriteBitsLe(byte[] dst, ref int bitPos, uint value, int bitCount)
    {
        for (int i = 0; i < bitCount; i++)
        {
            if (((value >> i) & 1u) != 0)
            {
                dst[bitPos >> 3] |= (byte)(1 << (bitPos & 7));
            }
            bitPos++;
        }
    }

    private static float Bc6hUf16EndpointToFloat(ushort value)
    {
        int unq = ((value << 16) + 0x8000) >> 10;
        ushort halfBits = (ushort)((unq * 31) >> 6);
        return (float)BitConverter.UInt16BitsToHalf(halfBits);
    }

    private static byte[] BuildSyntheticCrunchHeader(ushort width, ushort height, byte format, bool includeAlphaPalettes)
    {
        const int headerSize = 74;
        int payloadSize = includeAlphaPalettes ? 10 : 6;
        int totalSize = headerSize + payloadSize;
        var data = new byte[totalSize];

        data[0] = (byte)'H';
        data[1] = (byte)'x';
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2, 2), headerSize);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(6, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(12, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(14, 2), height);
        data[16] = 1;
        data[17] = 1;
        data[18] = format;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(19, 2), 0);

        WriteCrunchPalette(data.AsSpan(33, 8), ofs: 74, size: 2, count: 1);
        WriteCrunchPalette(data.AsSpan(41, 8), ofs: 76, size: 2, count: 1);
        if (includeAlphaPalettes)
        {
            WriteCrunchPalette(data.AsSpan(49, 8), ofs: 78, size: 2, count: 1);
            WriteCrunchPalette(data.AsSpan(57, 8), ofs: 80, size: 2, count: 1);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(65, 2), 2);
            WriteUInt24BigEndian(data.AsSpan(67, 3), 82);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(65, 2), 2);
            WriteUInt24BigEndian(data.AsSpan(67, 3), 78);
        }

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(70, 4), 74);

        for (int i = headerSize; i < totalSize; i++)
        {
            data[i] = (byte)(i * 13 + 5);
        }

        ushort dataCrc = ComputeBitSerialCrunchCrc16(data.AsSpan(headerSize, totalSize - headerSize));
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10, 2), dataCrc);
        ushort headerCrc = ComputeBitSerialCrunchCrc16(data.AsSpan(6, headerSize - 6));
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4, 2), headerCrc);
        return data;
    }

    private static void WriteCrunchPalette(Span<byte> dst, uint ofs, uint size, ushort count)
    {
        WriteUInt24BigEndian(dst.Slice(0, 3), ofs);
        WriteUInt24BigEndian(dst.Slice(3, 3), size);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(6, 2), count);
    }

    private static void WriteUInt24BigEndian(Span<byte> dst, uint value)
    {
        dst[0] = (byte)(value >> 16);
        dst[1] = (byte)(value >> 8);
        dst[2] = (byte)value;
    }

    private static ushort ComputeBitSerialCrunchCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            ushort q = (ushort)(data[i] ^ (crc >> 8));
            crc = (ushort)(crc << 8);
            ushort r = (ushort)((q >> 4) ^ q);
            crc ^= r;
            r = (ushort)(r << 5);
            crc ^= r;
            r = (ushort)(r << 7);
            crc ^= r;
        }
        return (ushort)~crc;
    }

    private static float SrgbToLinearRef(byte value)
    {
        float s = value / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    }

    private static long ComputeRgba32MipChainBytes(int width, int height, int mipCount)
    {
        long total = 0;
        for (int m = 0; m < mipCount; m++)
        {
            int mw = Math.Max(1, width >> m);
            int mh = Math.Max(1, height >> m);
            total += (long)mw * mh * 4L;
        }
        return total;
    }

    private static void FillRgba(Span<byte> dst, byte r, byte g, byte b, byte a)
    {
        for (int i = 0; i < dst.Length; i += 4)
        {
            dst[i] = r;
            dst[i + 1] = g;
            dst[i + 2] = b;
            dst[i + 3] = a;
        }
    }

    private static byte[] ReadTightBgraPixels(SKBitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        var output = new byte[checked(width * height * 4)];
        bitmap.CopyBgraPixelsTo(output);
        return output;
    }

    private static VulkanContextCapabilities CreateVulkanCaps(bool bc, bool etc2, bool astc) =>
        new(
            ApiMajor: 1,
            ApiMinor: 2,
            ApiPatch: 0,
            DeviceName: "TestVulkan",
            VendorId: 0,
            DeviceId: 0,
            DeviceType: VulkanApi.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU,
            IsSoftwareRenderer: false,
            SupportsCompute: true,
            SupportsGeometryShader: true,
            SupportsTessellationShader: true,
            SupportsDepthClamp: true,
            SupportsAnisotropy: true,
            MaxAnisotropy: 16f,
            SupportsTextureCompressionBc: bc,
            DrawIndirectCount: false,
            AsyncCompute: false,
            BindlessTextures: false,
            MultiDrawIndirect: false,
            DrawIndirectFirstInstance: false,
            SupportsIndependentBlend: true,
            SupportsFragmentStoresAndAtomics: true,
            SupportsMirrorClampToEdge: true,
            MaxColorAttachments: 8,
            MaxMsaaSamples: 4,
            SupportsD24UnormS8Uint: true,
            SupportsD32SfloatS8Uint: true,
            SupportsD32Sfloat: true,
            SupportsR5G6B5: true,
            SupportsB4G4R4A4: true,
            SupportsR4G4B4A4: true,
            SupportsTextureCompressionEtc2: etc2,
            SupportsTextureCompressionAstcLdr: astc);

    private static OpenGlContextCapabilities CreateOpenGlCaps(bool s3tc, bool rgtc, bool bptc, bool etc2, bool astc) =>
        new(
            MajorVersion: 4,
            MinorVersion: 5,
            Vendor: "TestVendor",
            Renderer: "TestRenderer",
            VersionString: "4.5 Core",
            ContextApi: "Test",
            IsSoftwareRenderer: false,
            SupportsClipControl: true,
            SupportsVertexLayerSelect: true,
            SupportsCompute: true,
            SupportsImageLoadStore: true,
            SupportsShaderStorageBuffer: true,
            SupportsTessellation: true,
            SupportsCopyImage: true,
            SupportsClearTexture: true,
            SupportsS3tc: s3tc,
            SupportsRgtc: rgtc,
            SupportsBptc: bptc,
            SupportsAnisotropy: true,
            SupportsMirrorClampToEdge: true,
            MaxMsaaSamples: 4,
            MaxAnisotropy: 16f,
            MaxFragmentShaderStorageBlocks: 8)
        {
            SupportsEtc2 = etc2,
            SupportsAstcLdr = astc
        };

    private static Texture2D CreateSyntheticTexture(
        int width,
        int height,
        TextureFormat format,
        ResourceReader imageData,
        long pathId,
        SerializedFile? assetsFile = null,
        int mipCount = 1,
        bool mipMap = false)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = $"Tex_{format}_{pathId}";
        tex.m_PathID = pathId;
        tex.assetsFile = assetsFile;
        tex.version = [2022, 3, 0, 1];
        tex.platform = BuildTarget.StandaloneWindows64;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = format;
        tex.m_MipCount = mipCount;
        tex.m_MipMap = mipMap;
        tex.m_ImageCount = 1;
        tex.m_ColorSpace = 1;
        tex.m_TextureSettings = new GLTextureSettings();
        tex.image_data = imageData;
        return tex;
    }

    private static Texture2DArray CreateSyntheticTexture2DArray(
        int width,
        int height,
        int depth,
        int mipCount,
        TextureFormat format,
        byte[] data,
        uint dataSize)
    {
        var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
        arr.m_Name = $"TexArray_{format}";
        arr.m_PathID = 9901;
        arr.version = [2022, 3, 0, 1];
        arr.platform = BuildTarget.StandaloneWindows64;
        arr.m_Width = width;
        arr.m_Height = height;
        arr.m_Depth = depth;
        arr.m_MipCount = mipCount;
        arr.m_DataSize = dataSize;
        arr.m_TextureFormat = format;
        arr.m_ColorSpace = 1;
        arr.m_TextureSettings = new GLTextureSettings();
        arr.image_data = new ResourceReader(data);
        Texture2DArrayIsFormatSupportedProperty.SetValue(arr, true);
        Texture2DArrayIsTruncatedProperty.SetValue(arr, false);
        return arr;
    }

    private static Texture3D CreateSyntheticTexture3D(
        int width,
        int height,
        int depth,
        TextureFormat format,
        byte[] data)
    {
        var tex3d = (Texture3D)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D));
        tex3d.m_Name = $"Tex3D_{format}";
        tex3d.m_PathID = 9902;
        tex3d.version = [2022, 3, 0, 1];
        tex3d.platform = BuildTarget.StandaloneWindows64;
        tex3d.m_Width = width;
        tex3d.m_Height = height;
        tex3d.m_Depth = depth;
        tex3d.m_MipCount = 1;
        tex3d.m_DataSize = (uint)data.Length;
        tex3d.m_TextureFormat = format;
        tex3d.m_ColorSpace = 1;
        tex3d.m_TextureSettings = new GLTextureSettings();
        tex3d.image_data = new ResourceReader(data);
        return tex3d;
    }

    private static Cubemap CreateSyntheticCubemap(Texture2D backingImage)
    {
        var cubemap = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
        cubemap.m_Name = "SyntheticCubemap";
        cubemap.m_PathID = 9903;
        cubemap.version = backingImage.version;
        cubemap.platform = backingImage.platform;
        CubemapImageBackingField.SetValue(cubemap, backingImage);
        return cubemap;
    }

    private static Sprite CreateLinkedSprite(
        SerializedFile assetsFile,
        long texturePathId,
        float x,
        float y,
        float w,
        float h,
        SpritePackingMode packingMode = SpritePackingMode.Rectangle,
        SpritePackingRotation packingRotation = SpritePackingRotation.None,
        uint packed = 0,
        long alphaTexturePathId = 0)
    {
        var sprite = (Sprite)RuntimeHelpers.GetUninitializedObject(typeof(Sprite));
        sprite.m_Name = $"Sprite_{texturePathId}_{x}_{y}";
        sprite.assetsFile = assetsFile;
        sprite.m_Rect = CreateRectf(0, 0, w, h);
        sprite.m_PixelsToUnits = 1f;
        sprite.m_Pivot = new Vector2(0f, 0f);
        sprite.m_SpriteAtlas = null;

        var rd = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
        rd.texture = new PPtr<Texture2D>(0, texturePathId, assetsFile);
        rd.alphaTexture = alphaTexturePathId != 0 ? new PPtr<Texture2D>(0, alphaTexturePathId, assetsFile) : null;
        rd.textureRect = CreateRectf(x, y, w, h);
        rd.textureRectOffset = Vector2.Zero;
        rd.downscaleMultiplier = 1f;
        rd.settingsRaw = CreateSpriteSettings(packed, packingMode, packingRotation);
        sprite.m_RD = rd;
        return sprite;
    }

    private static SpriteVertex CreateSpriteVertex(float x, float y)
    {
        var vertex = (SpriteVertex)RuntimeHelpers.GetUninitializedObject(typeof(SpriteVertex));
        vertex.pos = new Vector3(x, y, 0f);
        return vertex;
    }

    private static Rectf CreateRectf(float x, float y, float w, float h)
    {
        var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
        rect.x = x;
        rect.y = y;
        rect.width = w;
        rect.height = h;
        return rect;
    }

    private static SpriteSettings CreateSpriteSettings(uint packed, SpritePackingMode mode, SpritePackingRotation rotation)
    {
        var settings = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
        settings.packed = packed;
        settings.packingMode = mode;
        settings.packingRotation = rotation;
        return settings;
    }

    private static SerializedFile CreateMinimalSerializedFile(string fileName)
    {
        byte[] metadata;
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            metaBw.Write(Encoding.UTF8.GetBytes("2021.3.16f1"));
            metaBw.Write((byte)0);
            metaBw.Write((int)BuildTarget.StandaloneWindows64);
            metaBw.Write(false);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write((byte)0);
            metaBw.Flush();
            metadata = metaMs.ToArray();
        }

        const int headerSize = 20;
        uint totalSize = (uint)(headerSize + metadata.Length);
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
        fullBytes[16] = 0;
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);

        var ms = new MemoryStream(fullBytes);
        var fileReader = new FileReader(fileName, ms);
        return new SerializedFile(fileReader, new AssetsManager());
    }
}
