#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class SwitchTextureDeswizzleTests
    {
        [Fact]
        public void Switch_GobAddressing_MatchesFirstPrinciplesTegraX1BitInterleavingForAll512Bytes()
        {
            var seenOffsets = new bool[SwitchTextureDeswizzler.GobSizeBytes];

            for (int y = 0; y < SwitchTextureDeswizzler.GobHeightRows; y++)
            {
                for (int x = 0; x < SwitchTextureDeswizzler.GobWidthBytes; x++)
                {
                    // Tegra X1 TRM 9-bit GOB offset: [x5][y2][y1][x4][y0][x3][x2][x1][x0]
                    int expected =
                        (((x >> 5) & 1) << 8)
                        | (((y >> 2) & 1) << 7)
                        | (((y >> 1) & 1) << 6)
                        | (((x >> 4) & 1) << 5)
                        | (((y >> 0) & 1) << 4)
                        | (((x >> 3) & 1) << 3)
                        | (((x >> 2) & 1) << 2)
                        | (((x >> 1) & 1) << 1)
                        | (((x >> 0) & 1) << 0);

                    int actual = SwitchTextureDeswizzler.ComputeGobByteOffset(x, y);
                    Assert.Equal(expected, actual);
                    Assert.False(seenOffsets[actual], $"Duplicate GOB offset {actual} at ({x}, {y}).");
                    seenOffsets[actual] = true;
                }
            }

            Assert.All(seenOffsets, seen => Assert.True(seen));
        }

        [Theory]
        [InlineData(TextureFormat.R8, 37, 23, 0)]
        [InlineData(TextureFormat.RG16, 37, 23, 1)]
        [InlineData(TextureFormat.RGB24, 37, 23, 2)]   // 3 Bpp: crosses 16B, 32B, and 64B GOB boundaries!
        [InlineData(TextureFormat.RGBA32, 300, 170, 3)]
        [InlineData(TextureFormat.RGB48, 45, 19, 2)]   // 6 Bpp: non-power-of-two stride
        [InlineData(TextureFormat.RGBAHalf, 100, 50, 4)]
        [InlineData(TextureFormat.RGBFloat, 27, 17, 2)] // 12 Bpp: crosses 16B & 64B GOB boundaries!
        [InlineData(TextureFormat.DXT1, 37, 23, 2)]
        [InlineData(TextureFormat.BC7, 300, 170, 5)]
        [InlineData(TextureFormat.ASTC_RGBA_6x6, 300, 170, 4)]
        public void Switch_SwizzleAndDeswizzle_MatchIndependentTegraX1ReferenceByteForByte(
            TextureFormat format, int width, int height, int blockHeightLog2)
        {
            Assert.True(SwitchTextureDeswizzler.TryGetFormatInfo(format, out var info));
            int blocksX = (width + info.BlockWidth - 1) / info.BlockWidth;
            int blocksY = (height + info.BlockHeight - 1) / info.BlockHeight;
            int linearRowBytes = blocksX * info.BytesPerBlock;
            var linear = new byte[linearRowBytes * blocksY];
            for (int i = 0; i < linear.Length; i++)
            {
                linear[i] = (byte)((i * 73 + 19) & 0xFF);
            }

            int mipGobs = SwitchTextureDeswizzler.ComputeMipGobsPerBlock(1 << blockHeightLog2, blocksY);
            byte[] referenceSwizzled = ReferenceTegraX1SwizzleByteByByte(linear, linearRowBytes, blocksY, mipGobs);
            byte[] actualSwizzled = SwitchTextureDeswizzler.Swizzle(linear, format, width, height, blockHeightLog2, mipLevel: 0);

            Assert.Equal(referenceSwizzled.Length, actualSwizzled.Length);
            Assert.Equal(referenceSwizzled, actualSwizzled);

            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);
            Assert.True(SwitchTextureDeswizzler.TryDeswizzle(
                referenceSwizzled,
                format,
                width,
                height,
                new[] { 2022, 3, 42, 1 },
                blob,
                out var deswizzled,
                out var diagnostic,
                mipLevel: 0));
            Assert.Null(diagnostic);
            Assert.Equal(linear, deswizzled);
        }

        [Theory]
        [InlineData(64, 64, 0)]
        [InlineData(64, 64, 1)]
        [InlineData(64, 64, 2)]
        [InlineData(64, 64, 3)]
        [InlineData(64, 64, 4)]
        [InlineData(64, 64, 5)]
        [InlineData(128, 128, 4)]
        [InlineData(128, 64, 3)]
        [InlineData(50, 30, 2)]    // NPOT dimensions
        [InlineData(37, 23, 3)]    // Prime NPOT dimensions
        [InlineData(100, 50, 4)]   // NPOT dimensions
        [InlineData(300, 170, 4)]  // NPOT dimensions
        [InlineData(1920, 1080, 4)] // Full HD NPOT height
        public void Switch_Rgba32_DeswizzlesDimensionsChannelsAlphaAndOrientationPixelExactly(int width, int height, int blockHeightLog2)
        {
            var expectedRgba = BuildAsymmetricCornerPatternRgba(width, height);
            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(expectedRgba, TextureFormat.RGBA32, width, height, blockHeightLog2, mipLevel: 0);
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);

            var tex = CreateSwitchTexture(width, height, TextureFormat.RGBA32, swizzled, blob, mipCount: 1);
            var converter = new Texture2DConverter(tex);
            Assert.True(converter.CanDecode());

            var bgra = new byte[width * height * 4];
            Assert.True(converter.DecodeTexture2D(bgra));
            Assert.NotNull(converter.LastSwitchDiagnostic);
            Assert.Equal(SwitchDeswizzleStatus.Success, converter.LastSwitchDiagnostic!.Status);
            Assert.Equal(SwitchTextureDeswizzler.ComputeMipGobsPerBlock(1 << blockHeightLog2, height), converter.LastSwitchDiagnostic.GobsPerBlock);
            Assert.Equal(swizzled.Length, converter.LastSwitchDiagnostic.RequiredSwizzledBytes);

            AssertBgraMatchesRgba(bgra, expectedRgba);
            AssertAsymmetricCornersInBgra(bgra, width, height);
        }

        [Fact]
        public void Switch_UncompressedFormatMatrix_AllFormatsRoundTripChannelsAlphaAndOrientation()
        {
            const int width = 37;
            const int height = 23;
            const int log2 = 3;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(log2);

            // 1) BGRA32 (4 Bpp)
            var bgraLinear = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    bgraLinear[i + 0] = (byte)(x * 6);
                    bgraLinear[i + 1] = (byte)(y * 9);
                    bgraLinear[i + 2] = (byte)((x + y * 3) & 0xFF);
                    bgraLinear[i + 3] = (byte)(255 - y * 5);
                }
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.BGRA32, width, height, log2, bgraLinear, blob);

            // 2) ARGB32 (4 Bpp)
            var argbLinear = new byte[width * height * 4];
            for (int i = 0; i < width * height; i++)
            {
                argbLinear[i * 4 + 0] = (byte)(60 + (i % 180)); // A
                argbLinear[i * 4 + 1] = (byte)((i * 7) & 0xFF); // R
                argbLinear[i * 4 + 2] = (byte)((i * 11) & 0xFF); // G
                argbLinear[i * 4 + 3] = (byte)((i * 17) & 0xFF); // B
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.ARGB32, width, height, log2, argbLinear, blob);

            // 3) RGB24 (3 Bpp — exercises 16B/32B/64B GOB boundary crossing!)
            var rgb24Linear = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 3;
                    rgb24Linear[i + 0] = (byte)(x * 6);
                    rgb24Linear[i + 1] = (byte)(y * 10);
                    rgb24Linear[i + 2] = (byte)((x * 3 + y * 7) & 0xFF);
                }
            }
            var rgb24Out = AssertSwitchMatchesLinearDecode(TextureFormat.RGB24, width, height, log2, rgb24Linear, blob);
            // Verify boundary-straddling pixel (x=21, y=0) has exact RGB + opaque alpha
            int px21 = 21 * 4;
            Assert.Equal((byte)((21 * 3) & 0xFF), rgb24Out[px21 + 0]); // B
            Assert.Equal((byte)0, rgb24Out[px21 + 1]);                 // G
            Assert.Equal((byte)(21 * 6), rgb24Out[px21 + 2]);          // R
            Assert.Equal((byte)255, rgb24Out[px21 + 3]);               // A

            // 4) Alpha8 (1 Bpp)
            var alpha8Linear = Enumerable.Range(0, width * height).Select(i => (byte)((i * 29 + 5) & 0xFF)).ToArray();
            var alpha8Out = AssertSwitchMatchesLinearDecode(TextureFormat.Alpha8, width, height, log2, alpha8Linear, blob);
            Assert.Equal(alpha8Linear[width * 5 + 13], alpha8Out[(width * 5 + 13) * 4 + 3]);

            // 5) R8 (1 Bpp)
            var r8Linear = Enumerable.Range(0, width * height).Select(i => (byte)((i * 13 + 7) & 0xFF)).ToArray();
            var r8Out = AssertSwitchMatchesLinearDecode(TextureFormat.R8, width, height, log2, r8Linear, blob);
            for (int i = 0; i < width * height; i++)
            {
                Assert.Equal(r8Linear[i], r8Out[i * 4 + 2]);
                Assert.Equal(255, r8Out[i * 4 + 3]);
            }

            // 6) R16 (2 Bpp)
            var r16Linear = new byte[width * height * 2];
            for (int i = 0; i < width * height; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(r16Linear.AsSpan(i * 2, 2), (ushort)((i * 97) & 0xFFFF));
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.R16, width, height, log2, r16Linear, blob);

            // 7) RG16 (2 Bpp)
            var rg16Linear = new byte[width * height * 2];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 2;
                    rg16Linear[i + 0] = (byte)(x * 6);
                    rg16Linear[i + 1] = (byte)(y * 10);
                }
            }
            var rg16Out = AssertSwitchMatchesLinearDecode(TextureFormat.RG16, width, height, log2, rg16Linear, blob);
            int rgCheck = (11 * width + 19) * 4;
            Assert.Equal((byte)(19 * 6), rg16Out[rgCheck + 2]); // R
            Assert.Equal((byte)(11 * 10), rg16Out[rgCheck + 1]); // G
            Assert.Equal((byte)0, rg16Out[rgCheck + 0]);        // B
            Assert.Equal((byte)255, rg16Out[rgCheck + 3]);      // A

            // 8) RGB565 (2 Bpp)
            var rgb565Linear = new byte[width * height * 2];
            for (int i = 0; i < width * height; i++)
            {
                ushort p = (ushort)(((i & 0x1F) << 11) | (((i >> 2) & 0x3F) << 5) | ((i >> 4) & 0x1F));
                BinaryPrimitives.WriteUInt16LittleEndian(rgb565Linear.AsSpan(i * 2, 2), p);
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.RGB565, width, height, log2, rgb565Linear, blob);

            // 9) RGBA4444 (2 Bpp)
            var rgba4444Linear = new byte[width * height * 2];
            for (int i = 0; i < width * height; i++)
            {
                ushort p = (ushort)(((i & 0xF) << 12) | (((i + 3) & 0xF) << 8) | (((i + 7) & 0xF) << 4) | ((i + 11) & 0xF));
                BinaryPrimitives.WriteUInt16LittleEndian(rgba4444Linear.AsSpan(i * 2, 2), p);
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.RGBA4444, width, height, log2, rgba4444Linear, blob);

            // 10) RHalf (2 Bpp), RGHalf (4 Bpp), RGBAHalf (8 Bpp)
            var rHalfLinear = new byte[width * height * 2];
            var rgHalfLinear = new byte[width * height * 4];
            var rgbaHalfLinear = new byte[width * height * 8];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = y * width + x;
                    Half r = (Half)(x / (float)Math.Max(1, width - 1));
                    Half g = (Half)(y / (float)Math.Max(1, height - 1));
                    Half b = (Half)(((x + y) % 16) / 15f);
                    Half a = (Half)(0.25f + 0.75f * (y / (float)Math.Max(1, height - 1)));
                    BinaryPrimitives.WriteHalfLittleEndian(rHalfLinear.AsSpan(idx * 2, 2), r);
                    BinaryPrimitives.WriteHalfLittleEndian(rgHalfLinear.AsSpan(idx * 4 + 0, 2), r);
                    BinaryPrimitives.WriteHalfLittleEndian(rgHalfLinear.AsSpan(idx * 4 + 2, 2), g);
                    BinaryPrimitives.WriteHalfLittleEndian(rgbaHalfLinear.AsSpan(idx * 8 + 0, 2), r);
                    BinaryPrimitives.WriteHalfLittleEndian(rgbaHalfLinear.AsSpan(idx * 8 + 2, 2), g);
                    BinaryPrimitives.WriteHalfLittleEndian(rgbaHalfLinear.AsSpan(idx * 8 + 4, 2), b);
                    BinaryPrimitives.WriteHalfLittleEndian(rgbaHalfLinear.AsSpan(idx * 8 + 6, 2), a);
                }
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.RHalf, width, height, log2, rHalfLinear, blob);
            AssertSwitchMatchesLinearDecode(TextureFormat.RGHalf, width, height, log2, rgHalfLinear, blob);
            var halfOut = AssertSwitchMatchesLinearDecode(TextureFormat.RGBAHalf, width, height, log2, rgbaHalfLinear, blob);
            // Bottom-right corner (width-1, height-1) => R~255, G~255, A~255
            int brOff = ((height - 1) * width + (width - 1)) * 4;
            Assert.Equal((byte)255, halfOut[brOff + 2]);
            Assert.Equal((byte)255, halfOut[brOff + 1]);
            Assert.Equal((byte)255, halfOut[brOff + 3]);

            // 11) RFloat (4 Bpp), RGFloat (8 Bpp), RGBAFloat (16 Bpp)
            var rFloatLinear = new byte[width * height * 4];
            var rgFloatLinear = new byte[width * height * 8];
            var rgbaFloatLinear = new byte[width * height * 16];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = y * width + x;
                    float r = x / (float)Math.Max(1, width - 1);
                    float g = y / (float)Math.Max(1, height - 1);
                    float b = 1f - r;
                    float a = 0.5f + 0.5f * g;
                    BinaryPrimitives.WriteSingleLittleEndian(rFloatLinear.AsSpan(idx * 4, 4), r);
                    BinaryPrimitives.WriteSingleLittleEndian(rgFloatLinear.AsSpan(idx * 8 + 0, 4), r);
                    BinaryPrimitives.WriteSingleLittleEndian(rgFloatLinear.AsSpan(idx * 8 + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(rgbaFloatLinear.AsSpan(idx * 16 + 0, 4), r);
                    BinaryPrimitives.WriteSingleLittleEndian(rgbaFloatLinear.AsSpan(idx * 16 + 4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(rgbaFloatLinear.AsSpan(idx * 16 + 8, 4), b);
                    BinaryPrimitives.WriteSingleLittleEndian(rgbaFloatLinear.AsSpan(idx * 16 + 12, 4), a);
                }
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.RFloat, width, height, log2, rFloatLinear, blob);
            AssertSwitchMatchesLinearDecode(TextureFormat.RGFloat, width, height, log2, rgFloatLinear, blob);
            AssertSwitchMatchesLinearDecode(TextureFormat.RGBAFloat, width, height, log2, rgbaFloatLinear, blob);
        }

        [Theory]
        [InlineData(TextureFormat.ASTC_RGBA_4x4, 4, 4, 32, 32, 2)]
        [InlineData(TextureFormat.ASTC_RGB_5x5, 5, 5, 37, 23, 2)]
        [InlineData(TextureFormat.ASTC_RGBA_6x6, 6, 6, 300, 170, 4)]
        [InlineData(TextureFormat.ASTC_RGBA_8x8, 8, 8, 37, 23, 1)]
        [InlineData(TextureFormat.ASTC_RGBA_10x10, 10, 10, 100, 50, 2)]
        [InlineData(TextureFormat.ASTC_HDR_12x12, 12, 12, 48, 36, 1)]
        public void Switch_AstcCompressedFormats_DeswizzleAndNativeDecodeToExactExpectedRgba(
            TextureFormat format, int blockW, int blockH, int width, int height, int blockHeightLog2)
        {
            int blocksX = (width + blockW - 1) / blockW;
            int blocksY = (height + blockH - 1) / blockH;
            var linearBlocks = new byte[blocksX * blocksY * 16];

            // Fill each ASTC block with a distinct void-extent solid color (R, G, B, A) per block coordinate
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    byte r = (byte)((30 + bx * 23) & 0xFF);
                    byte g = (byte)((40 + by * 29) & 0xFF);
                    byte b = (byte)((220 - bx * 11) & 0xFF);
                    byte a = (byte)((100 + by * 13) & 0xFF);
                    BuildAstcVoidExtentBlock(r, g, b, a).CopyTo(linearBlocks.AsSpan((by * blocksX + bx) * 16, 16));
                }
            }

            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);
            var bgra = AssertSwitchMatchesLinearDecode(format, width, height, blockHeightLog2, linearBlocks, blob);

            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int px = bx * blockW;
                    int py = by * blockH;
                    int off = (py * width + px) * 4;
                    byte expectedR = (byte)((30 + bx * 23) & 0xFF);
                    byte expectedG = (byte)((40 + by * 29) & 0xFF);
                    byte expectedB = (byte)((220 - bx * 11) & 0xFF);
                    byte expectedA = (byte)((100 + by * 13) & 0xFF);

                    Assert.InRange(bgra[off + 2], Math.Max(0, expectedR - 2), Math.Min(255, expectedR + 2));
                    Assert.InRange(bgra[off + 1], Math.Max(0, expectedG - 2), Math.Min(255, expectedG + 2));
                    Assert.InRange(bgra[off + 0], Math.Max(0, expectedB - 2), Math.Min(255, expectedB + 2));
                    Assert.InRange(bgra[off + 3], Math.Max(0, expectedA - 2), Math.Min(255, expectedA + 2));
                }
            }
        }

        [Theory]
        [InlineData(32, 32, 2)]
        [InlineData(37, 23, 3)]
        [InlineData(300, 170, 4)]
        public void Switch_BcnFormatMatrix_Dxt1_Dxt5_Bc4_Bc5_Bc6h_Bc7_DeswizzleAndDecodeAccurately(int width, int height, int blockHeightLog2)
        {
            int blocksX = (width + 3) / 4;
            int blocksY = (height + 3) / 4;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);

            // 1) DXT1 / BC1: distinct color per block (top-left Red, top-right Blue, bottom-left Green, bottom-right Yellow)
            var dxt1Linear = new byte[blocksX * blocksY * 8];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int idx = by * blocksX + bx;
                    ushort rgb565 = (by < blocksY / 2, bx < blocksX / 2) switch
                    {
                        (true, true) => 0xF800,   // Red
                        (true, false) => 0x001F,  // Blue
                        (false, true) => 0x07E0,  // Green
                        (false, false) => 0xFFE0  // Yellow
                    };
                    BinaryPrimitives.WriteUInt16LittleEndian(dxt1Linear.AsSpan(idx * 8 + 0, 2), rgb565);
                    BinaryPrimitives.WriteUInt16LittleEndian(dxt1Linear.AsSpan(idx * 8 + 2, 2), 0);
                }
            }
            var dxt1Out = AssertSwitchMatchesLinearDecode(TextureFormat.DXT1, width, height, blockHeightLog2, dxt1Linear, blob);
            // Verify 4 corners match exact quadrants
            AssertBgraPixel(dxt1Out, width, 0, 0, r: 255, g: 0, b: 0, a: 255);
            AssertBgraPixel(dxt1Out, width, width - 1, 0, r: 0, g: 0, b: 255, a: 255);
            AssertBgraPixel(dxt1Out, width, 0, height - 1, r: 0, g: 255, b: 0, a: 255);
            AssertBgraPixel(dxt1Out, width, width - 1, height - 1, r: 255, g: 255, b: 0, a: 255);

            // 2) DXT5 / BC3: per-block alpha ramp + solid green
            var dxt5Linear = new byte[blocksX * blocksY * 16];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int idx = by * blocksX + bx;
                    byte alpha = (byte)(64 + ((bx * 17 + by * 23) & 0x7F));
                    dxt5Linear[idx * 16 + 0] = alpha;
                    dxt5Linear[idx * 16 + 1] = alpha;
                    BinaryPrimitives.WriteUInt16LittleEndian(dxt5Linear.AsSpan(idx * 16 + 8, 2), 0x07E0); // Green
                }
            }
            var dxt5Out = AssertSwitchMatchesLinearDecode(TextureFormat.DXT5, width, height, blockHeightLog2, dxt5Linear, blob);
            AssertBgraPixel(dxt5Out, width, 0, 0, r: 0, g: 255, b: 0, a: 64);

            // 3) BC4: distinct red value per block
            var bc4Linear = new byte[blocksX * blocksY * 8];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int idx = by * blocksX + bx;
                    byte rVal = (byte)((bx * 21 + by * 37 + 15) & 0xFF);
                    bc4Linear[idx * 8 + 0] = rVal;
                    bc4Linear[idx * 8 + 1] = rVal;
                }
            }
            var bc4Out = AssertSwitchMatchesLinearDecode(TextureFormat.BC4, width, height, blockHeightLog2, bc4Linear, blob);
            Assert.Equal((byte)15, bc4Out[2]); // R at (0,0)

            // 4) BC5: distinct R & G per block
            var bc5Linear = new byte[blocksX * blocksY * 16];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int idx = by * blocksX + bx;
                    byte rVal = (byte)((bx * 19 + 20) & 0xFF);
                    byte gVal = (byte)((by * 29 + 30) & 0xFF);
                    bc5Linear[idx * 16 + 0] = rVal;
                    bc5Linear[idx * 16 + 1] = rVal;
                    bc5Linear[idx * 16 + 8] = gVal;
                    bc5Linear[idx * 16 + 9] = gVal;
                }
            }
            var bc5Out = AssertSwitchMatchesLinearDecode(TextureFormat.BC5, width, height, blockHeightLog2, bc5Linear, blob);
            Assert.Equal((byte)20, bc5Out[2]); // R at (0,0)
            Assert.Equal((byte)30, bc5Out[1]); // G at (0,0)

            // 5) BC6H: distinct HDR blocks verified byte-identical to linear native decode
            var bc6hLinear = new byte[blocksX * blocksY * 16];
            for (int idx = 0; idx < blocksX * blocksY; idx++)
            {
                // Valid BC6H Mode 11 (10-bit endpoints, 1 subset): mode bits 0..4 = 0b00011 (0x03)
                bc6hLinear[idx * 16 + 0] = 0x03;
                bc6hLinear[idx * 16 + 1] = (byte)((idx * 13) & 0xFF);
                bc6hLinear[idx * 16 + 2] = (byte)((idx * 29 + 4) & 0xFF);
                bc6hLinear[idx * 16 + 3] = (byte)((idx * 7 + 8) & 0xFF);
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.BC6H, width, height, blockHeightLog2, bc6hLinear, blob);

            // 6) BC7 Mode 6: exact per-block RGBA (even channels with P0=0 decode with zero quantization loss!)
            var bc7Linear = new byte[blocksX * blocksY * 16];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    byte r = (byte)(((20 + bx * 22) & 0xFE));
                    byte g = (byte)(((40 + by * 26) & 0xFE));
                    byte b = (byte)(((230 - bx * 12) & 0xFE));
                    byte a = (byte)(((120 + by * 14) & 0xFE));
                    BuildBc7Mode6SolidBlock(r, g, b, a).CopyTo(bc7Linear.AsSpan((by * blocksX + bx) * 16, 16));
                }
            }
            var bc7Out = AssertSwitchMatchesLinearDecode(TextureFormat.BC7, width, height, blockHeightLog2, bc7Linear, blob);
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    byte r = (byte)(((20 + bx * 22) & 0xFE));
                    byte g = (byte)(((40 + by * 26) & 0xFE));
                    byte b = (byte)(((230 - bx * 12) & 0xFE));
                    byte a = (byte)(((120 + by * 14) & 0xFE));
                    AssertBgraPixel(bc7Out, width, bx * 4, by * 4, r, g, b, a);
                }
            }
        }

        [Fact]
        public void Switch_Etc2AndEacFormats_DeswizzleAndDecodeIdenticallyToLinear()
        {
            const int width = 37;
            const int height = 23;
            const int log2 = 2;
            int blocksX = (width + 3) / 4;
            int blocksY = (height + 3) / 4;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(log2);

            // ETC2_RGB (8 B/block)
            var etc2Rgb = new byte[blocksX * blocksY * 8];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    BuildEtc2SolidRgbBlock((byte)(bx * 24 + 16), (byte)(by * 32 + 16), (byte)(200 - bx * 16))
                        .CopyTo(etc2Rgb.AsSpan((by * blocksX + bx) * 8, 8));
                }
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.ETC2_RGB, width, height, log2, etc2Rgb, blob);

            // ETC2_RGBA1 (8 B/block)
            AssertSwitchMatchesLinearDecode(TextureFormat.ETC2_RGBA1, width, height, log2, etc2Rgb, blob);

            // ETC2_RGBA8 (16 B/block = 8B EAC alpha + 8B ETC2 RGB)
            var etc2Rgba8 = new byte[blocksX * blocksY * 16];
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int off = (by * blocksX + bx) * 16;
                    etc2Rgba8[off] = (byte)(80 + by * 20); // EAC alpha base_codeword, multiplier=0 => exact alpha
                    BuildEtc2SolidRgbBlock((byte)(bx * 24 + 16), (byte)(by * 32 + 16), (byte)(200 - bx * 16))
                        .CopyTo(etc2Rgba8.AsSpan(off + 8, 8));
                }
            }
            var etc2Rgba8Out = AssertSwitchMatchesLinearDecode(TextureFormat.ETC2_RGBA8, width, height, log2, etc2Rgba8, blob);
            Assert.Equal((byte)80, etc2Rgba8Out[3]); // A at (0,0)

            // EAC_R (8 B/block)
            var eacR = new byte[blocksX * blocksY * 8];
            for (int i = 0; i < blocksX * blocksY; i++)
            {
                eacR[i * 8] = (byte)((i * 19 + 33) & 0xFF);
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.EAC_R, width, height, log2, eacR, blob);

            // EAC_RG (16 B/block)
            var eacRg = new byte[blocksX * blocksY * 16];
            for (int i = 0; i < blocksX * blocksY; i++)
            {
                eacRg[i * 16] = (byte)((i * 19 + 33) & 0xFF);
                eacRg[i * 16 + 8] = (byte)((i * 23 + 44) & 0xFF);
            }
            AssertSwitchMatchesLinearDecode(TextureFormat.EAC_RG, width, height, log2, eacRg, blob);
        }

        [Fact]
        public void Switch_FullHd1920x1080_Bc7AndDxt1_DeswizzleAndDecodeCornerAndCenterBlocks()
        {
            const int width = 1920;
            const int height = 1080;
            const int log2 = 4; // 16 GOBs/block (128 block-rows) -> 270 blocksY aligns to 384 block-rows!
            int blocksX = width / 4;  // 480
            int blocksY = height / 4; // 270
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(log2);

            var bc7Linear = new byte[blocksX * blocksY * 16];
            BuildBc7Mode6SolidBlock(240, 20, 40, 250).CopyTo(bc7Linear.AsSpan(0, 16));                                                      // Top-left (0,0)
            BuildBc7Mode6SolidBlock(20, 240, 60, 200).CopyTo(bc7Linear.AsSpan((blocksX - 1) * 16, 16));                                     // Top-right
            BuildBc7Mode6SolidBlock(40, 60, 240, 150).CopyTo(bc7Linear.AsSpan(((blocksY - 1) * blocksX) * 16, 16));                         // Bottom-left
            BuildBc7Mode6SolidBlock(220, 200, 30, 100).CopyTo(bc7Linear.AsSpan(((blocksY - 1) * blocksX + (blocksX - 1)) * 16, 16));        // Bottom-right
            BuildBc7Mode6SolidBlock(128, 64, 192, 220).CopyTo(bc7Linear.AsSpan(((blocksY / 2) * blocksX + (blocksX / 2)) * 16, 16));        // Center

            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(bc7Linear, TextureFormat.BC7, width, height, log2);
            Assert.Equal(480 * 16 * 384, swizzled.Length); // 7680 * alignUp(270, 128) = 2,949,120 bytes

            var tex = CreateSwitchTexture(width, height, TextureFormat.BC7, swizzled, blob, mipCount: 1);
            var converter = new Texture2DConverter(tex);
            var bgra = new byte[width * height * 4];
            Assert.True(converter.DecodeTexture2D(bgra), converter.LastSwitchDiagnostic?.Diagnostic);
            Assert.Equal(16, converter.LastSwitchDiagnostic!.GobsPerBlock);

            AssertBgraPixel(bgra, width, 0, 0, 240, 20, 40, 250);
            AssertBgraPixel(bgra, width, width - 1, 0, 20, 240, 60, 200);
            AssertBgraPixel(bgra, width, 0, height - 1, 40, 60, 240, 150);
            AssertBgraPixel(bgra, width, width - 1, height - 1, 220, 200, 30, 100);
            AssertBgraPixel(bgra, width, width / 2, height / 2, 128, 64, 192, 220);
        }

        [Fact]
        public void Switch_MultiLevelMipmapChain_DeswizzlesAndDecodesEveryMipLevelWithShrinkingBlockHeight()
        {
            const int baseW = 128;
            const int baseH = 128;
            const int blockHeightLog2 = 4; // base = 16 GOBs -> mip0=16, mip1(64)=8, mip2(32)=4, mip3(16)=2, mip4(8)=1, mip5(4)=1
            int[] expectedGobs = { 16, 8, 4, 2, 1, 1 };
            var mipColors = new (byte R, byte G, byte B, byte A)[]
            {
                (220, 40, 40, 255),   // Mip 0: 128x128
                (40, 210, 40, 220),   // Mip 1: 64x64
                (40, 80, 230, 180),   // Mip 2: 32x32
                (230, 220, 50, 140),  // Mip 3: 16x16
                (210, 50, 210, 100),  // Mip 4: 8x8
                (50, 220, 220, 80),   // Mip 5: 4x4
            };

            var linearMips = new List<byte[]>(mipColors.Length);
            for (int level = 0; level < mipColors.Length; level++)
            {
                int w = baseW >> level;
                int h = baseH >> level;
                var c = mipColors[level];
                var linear = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int off = (y * w + x) * 4;
                        linear[off + 0] = (x == w - 1 && y == h - 1) ? (byte)(c.R ^ 0x20) : c.R;
                        linear[off + 1] = c.G;
                        linear[off + 2] = c.B;
                        linear[off + 3] = c.A;
                    }
                }
                linearMips.Add(linear);
            }

            byte[] chainBytes = SwitchTextureDeswizzler.SwizzleMipChain(linearMips, TextureFormat.RGBA32, baseW, baseH, blockHeightLog2, alignToSliceStride: false);
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);
            var tex = CreateSwitchTexture(baseW, baseH, TextureFormat.RGBA32, chainBytes, blob, mipCount: mipColors.Length);

            var mips = TextureMipmapService.ComputeMipChain(tex);
            Assert.Equal(mipColors.Length, mips.Count);
            Assert.All(mips, m => Assert.True(m.IsAvailable));

            for (int level = 0; level < mipColors.Length; level++)
            {
                int w = baseW >> level;
                int h = baseH >> level;

                // 1) Verify via TextureMipmapService.DecodeMipLevel
                using var bmp = TextureMipmapService.DecodeMipLevel(tex, level, flip: false, unpackNormalMap: false);
                Assert.NotNull(bmp);
                Assert.Equal(w, bmp!.Width);
                Assert.Equal(h, bmp.Height);
                var px = bmp.GetPixel(0, 0);
                Assert.Equal(mipColors[level].R, px.Red);
                Assert.Equal(mipColors[level].G, px.Green);
                Assert.Equal(mipColors[level].B, px.Blue);
                Assert.Equal(mipColors[level].A, px.Alpha);

                // 2) Verify via Texture2DConverter.CreateForMipLevel (direct offset read from full buffer)
                var mipConverter = Texture2DConverter.CreateForMipLevel(tex, level);
                Assert.True(mipConverter.CanDecode(), mipConverter.LastSwitchDiagnostic?.Diagnostic);
                var bgra = new byte[w * h * 4];
                Assert.True(mipConverter.DecodeTexture2D(bgra), mipConverter.LastSwitchDiagnostic?.Diagnostic);
                Assert.Equal(expectedGobs[level], mipConverter.LastSwitchDiagnostic!.GobsPerBlock);
                Assert.Equal(mips[level].ByteOffset, mipConverter.LastSwitchDiagnostic.ByteOffset);
                AssertBgraMatchesRgba(bgra, linearMips[level]);
            }
        }

        [Fact]
        public void Switch_MultiSliceCubemap_AlignsSliceStrideToMip0BlockSizeAndDecodesAllFacesAndMips()
        {
            // 64x64 RGBA32, blockHeightLog2=3 (8 GOBs = 4096 B blockSize), 4 mips (64, 32, 16, 8):
            // Mip 0: 16384 B, Mip 1: 4096 B, Mip 2: 1024 B, Mip 3: 512 B => rawSlice = 22016 B!
            // alignUp(22016, 4096) = 24576 B (2560 B alignment padding per face!).
            const int size = 64;
            const int faceCount = 6;
            const int mipCount = 4;
            const int blockHeightLog2 = 3;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2);
            var unity2022 = new[] { 2022, 3, 42, 1 };

            Assert.True(SwitchTextureDeswizzler.TryComputeSliceLayout(
                TextureFormat.RGBA32, size, size, faceCount, mipCount, unity2022, blob,
                out var layout, out var layoutDiag));
            Assert.NotNull(layout);
            Assert.Equal(SwitchDeswizzleStatus.Success, layoutDiag.Status);
            Assert.Equal(8, layout!.Mip0GobsPerBlock);
            Assert.Equal(22016L, layout.RawSliceByteSize);
            Assert.Equal(4096L, layout.SliceAlignmentBytes);
            Assert.Equal(24576L, layout.SliceStrideBytes);
            Assert.Equal(24576L * faceCount, layout.TotalAlignedByteSize);

            var slicesAndMips = new List<IReadOnlyList<byte[]>>(faceCount);
            for (int face = 0; face < faceCount; face++)
            {
                var mips = new List<byte[]>(mipCount);
                for (int mip = 0; mip < mipCount; mip++)
                {
                    int dim = size >> mip;
                    var linear = new byte[dim * dim * 4];
                    for (int y = 0; y < dim; y++)
                    {
                        for (int x = 0; x < dim; x++)
                        {
                            int off = (y * dim + x) * 4;
                            linear[off + 0] = (byte)(face * 35 + x);
                            linear[off + 1] = (byte)(mip * 50 + y);
                            linear[off + 2] = (byte)(200 - face * 20 - mip * 15);
                            linear[off + 3] = (byte)(120 + face * 20);
                        }
                    }
                    mips.Add(linear);
                }
                slicesAndMips.Add(mips);
            }

            byte[] swizzledCubemapBytes = SwitchTextureDeswizzler.SwizzleSliceArray(
                slicesAndMips, TextureFormat.RGBA32, size, size, blockHeightLog2);
            Assert.Equal(layout.TotalAlignedByteSize, swizzledCubemapBytes.Length);

            var faceImage = CreateSwitchTexture(size, size, TextureFormat.RGBA32, swizzledCubemapBytes, blob, mipCount, imageCount: faceCount);
            var cubemap = CreateSwitchCubemap(faceImage);

            for (int face = 0; face < faceCount; face++)
            {
                var faceChain = SwitchTextureDeswizzler.ComputeSwitchMipChain(faceImage, face, out var chainDiag);
                Assert.Equal(SwitchDeswizzleStatus.Success, chainDiag?.Status);
                Assert.Equal(mipCount, faceChain.Count);
                Assert.Equal(face * 24576L, faceChain[0].ByteOffset);

                for (int mip = 0; mip < mipCount; mip++)
                {
                    int dim = size >> mip;
                    var converter = Texture2DConverter.CreateForCubemapFace(cubemap, face, mip);
                    Assert.True(converter.CanDecode(), converter.LastSwitchDiagnostic?.Diagnostic);
                    var bgra = new byte[dim * dim * 4];
                    Assert.True(converter.DecodeTexture2D(bgra), converter.LastSwitchDiagnostic?.Diagnostic);

                    Assert.Equal(face, converter.LastSwitchDiagnostic!.SliceIndex);
                    Assert.Equal(mip, converter.LastSwitchDiagnostic.MipLevel);
                    Assert.Equal(face * 24576L + layout.MipLevels[mip].ByteOffset, converter.LastSwitchDiagnostic.ByteOffset);
                    Assert.Equal(24576L, converter.LastSwitchDiagnostic.SliceStrideBytes);
                    Assert.Equal(4096L, converter.LastSwitchDiagnostic.SliceAlignmentBytes);

                    AssertBgraMatchesRgba(bgra, slicesAndMips[face][mip]);
                }
            }

            // Out-of-range face index emits explicit InvalidSlice diagnostic
            var badFaceConverter = Texture2DConverter.CreateForCubemapFace(cubemap, faceIndex: 6, mipLevel: 0);
            Assert.False(badFaceConverter.CanDecode());
            Assert.Equal(SwitchDeswizzleStatus.InvalidSlice, badFaceConverter.LastSwitchDiagnostic?.Status);
            Assert.False(string.IsNullOrWhiteSpace(badFaceConverter.LastSwitchDiagnostic?.Diagnostic));
        }

        [Fact]
        public void Switch_Texture2DArray_AlignsSliceStrideAndDecodesAllSlicesWithExplicitAndDefaultLayout()
        {
            // 32x32 ASTC_RGBA_4x4 (8x8 blocks => mip0 = 1 GOB = 512 B, mip1 16x16 = 512 B, mip2 8x8 = 512 B)
            // With 48x48 RGBA32 (blocksY=48 -> default baseGobs=8, alignment=4096 B) and 3 mips:
            // Mip 0 (48x48): rowBytes=192 -> 192 (3 GOBs), rows=48 -> 64 (8 GOBs) => 12288 B
            // Mip 1 (24x24): rowBytes=96 -> 128 (2 GOBs), rows=24 -> 32 (4 GOBs) => 4096 B
            // Mip 2 (12x12): rowBytes=48 -> 64 (1 GOB), rows=12 -> 16 (2 GOBs) => 1024 B
            // rawSlice = 17408 B; alignUp(17408, 4096) = 20480 B (3072 B alignment padding!).
            const int width = 48;
            const int height = 48;
            const int sliceCount = 4;
            const int mipCount = 3;
            const int defaultLog2 = 3; // ComputeDefaultBaseGobsPerBlock(48) = 8 = 1 << 3

            var slicesAndMips = new List<IReadOnlyList<byte[]>>(sliceCount);
            for (int slice = 0; slice < sliceCount; slice++)
            {
                var mips = new List<byte[]>(mipCount);
                for (int mip = 0; mip < mipCount; mip++)
                {
                    int w = width >> mip;
                    int h = height >> mip;
                    var linear = new byte[w * h * 4];
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int off = (y * w + x) * 4;
                            linear[off + 0] = (byte)(slice * 55 + x * 2);
                            linear[off + 1] = (byte)(mip * 70 + y * 2);
                            linear[off + 2] = (byte)(240 - slice * 40);
                            linear[off + 3] = (byte)(150 + slice * 25);
                        }
                    }
                    mips.Add(linear);
                }
                slicesAndMips.Add(mips);
            }

            byte[] swizzledArrayBytes = SwitchTextureDeswizzler.SwizzleSliceArray(
                slicesAndMips, TextureFormat.RGBA32, width, height, defaultLog2);
            Assert.Equal(20480 * sliceCount, swizzledArrayBytes.Length);

            var texArray = CreateSwitchTexture2DArray(width, height, sliceCount, mipCount, TextureFormat.RGBA32, swizzledArrayBytes);

            for (int slice = 0; slice < sliceCount; slice++)
            {
                for (int mip = 0; mip < mipCount; mip++)
                {
                    int w = width >> mip;
                    int h = height >> mip;

                    // 1) Default Tegra layout (no m_PlatformBlob on Texture2DArray)
                    var defaultConv = Texture2DConverter.CreateForTexture2DArraySlice(texArray, slice, mip);
                    Assert.True(defaultConv.CanDecode(), defaultConv.LastSwitchDiagnostic?.Diagnostic);
                    var bgraDefault = new byte[w * h * 4];
                    Assert.True(defaultConv.DecodeTexture2D(bgraDefault), defaultConv.LastSwitchDiagnostic?.Diagnostic);
                    Assert.Equal(20480L, defaultConv.LastSwitchDiagnostic!.SliceStrideBytes);
                    Assert.Equal(4096L, defaultConv.LastSwitchDiagnostic.SliceAlignmentBytes);
                    AssertBgraMatchesRgba(bgraDefault, slicesAndMips[slice][mip]);

                    // 2) Explicit blockHeightLog2 override
                    var explicitConv = Texture2DConverter.CreateForTexture2DArraySlice(texArray, slice, mip, explicitBlockHeightLog2: defaultLog2);
                    var bgraExplicit = new byte[w * h * 4];
                    Assert.True(explicitConv.DecodeTexture2D(bgraExplicit), explicitConv.LastSwitchDiagnostic?.Diagnostic);
                    AssertBgraMatchesRgba(bgraExplicit, slicesAndMips[slice][mip]);
                }
            }

            // Invalid explicit blockHeightLog2 produces explicit InvalidPlatformBlob diagnostic instead of throwing
            var badLog2Conv = Texture2DConverter.CreateForTexture2DArraySlice(texArray, 0, 0, explicitBlockHeightLog2: 7);
            Assert.False(badLog2Conv.CanDecode());
            Assert.False(badLog2Conv.DecodeTexture2D(new byte[width * height * 4]));
            Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, badLog2Conv.LastSwitchDiagnostic?.Status);
            Assert.Contains("blockHeightLog2=7", badLog2Conv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public void Switch_LegacyUnityPre2020_2_WithoutPlatformBlob_DerivesDefaultBlockHeightAndNormalizesNonPowerOfTwo()
        {
            const int width = 37;
            const int height = 23;
            int expectedGobs = SwitchTextureDeswizzler.ComputeDefaultBaseGobsPerBlock(height); // 4 GOBs (32 rows)
            Assert.Equal(4, expectedGobs);
            Assert.Equal(4, SwitchTextureDeswizzler.ComputeMipGobsPerBlock(6, 40)); // 6 normalizes to power-of-two 4

            var expectedRgba = BuildAsymmetricCornerPatternRgba(width, height);
            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(expectedRgba, TextureFormat.RGBA32, width, height, blockHeightLog2: 2);

            var tex = CreateSwitchTexture(width, height, TextureFormat.RGBA32, swizzled, platformBlob: null, mipCount: 1, unityVersion: new[] { 2019, 4, 40, 1 });
            var conv = new Texture2DConverter(tex);
            Assert.True(conv.CanDecode());
            var bgra = new byte[width * height * 4];
            Assert.True(conv.DecodeTexture2D(bgra));
            AssertBgraMatchesRgba(bgra, expectedRgba);
        }

        [Fact]
        public void Switch_UnknownOrInvalidLayouts_ReturnExplicitDiagnosticsAndLogWarningsInsteadOfSilentGarbage()
        {
            var payload = new byte[4096];
            var warnings = new List<string>();
            var previousLogger = Logger.Default;
            Logger.Default = new CapturingLogger(warnings);
            try
            {
                // 1) Missing m_PlatformBlob on Unity 2022.3 Switch texture
                var missingBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, platformBlob: null, mipCount: 1);
                var missingConv = new Texture2DConverter(missingBlobTex);
                Assert.False(missingConv.CanDecode());
                Assert.False(missingConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, missingConv.LastSwitchDiagnostic?.Status);
                Assert.Contains("m_PlatformBlob", missingConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.Ordinal);

                // 2) Short m_PlatformBlob (4 bytes)
                var shortBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, new byte[4], mipCount: 1);
                var shortConv = new Texture2DConverter(shortBlobTex);
                Assert.False(shortConv.CanDecode());
                Assert.False(shortConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, shortConv.LastSwitchDiagnostic?.Status);
                Assert.Contains("too short", shortConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // 3) Oversized m_PlatformBlob (> 4096 bytes)
                var oversizedBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, new byte[5000], mipCount: 1);
                var oversizedConv = new Texture2DConverter(oversizedBlobTex);
                Assert.False(oversizedConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, oversizedConv.LastSwitchDiagnostic?.Status);
                Assert.Contains("unexpectedly large", oversizedConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // 4) Out-of-range blockHeightLog2 = 9 and -1 inside m_PlatformBlob
                var badBlob = new byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(badBlob.AsSpan(8, 4), 9);
                var badBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, badBlob, mipCount: 1);
                var badBlobConv = new Texture2DConverter(badBlobTex);
                Assert.False(badBlobConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, badBlobConv.LastSwitchDiagnostic?.Status);
                Assert.Contains("blockHeightLog2=9", badBlobConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.Ordinal);

                var negBlob = new byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(negBlob.AsSpan(8, 4), -1);
                Assert.False(SwitchTextureDeswizzler.TryDeswizzle(payload, TextureFormat.RGBA32, 16, 16, new[] { 2022, 3, 1, 1 }, negBlob, out var negLinear, out var negDiag));
                Assert.Null(negLinear);
                Assert.Contains("blockHeightLog2=-1", negDiag ?? string.Empty, StringComparison.Ordinal);

                // 5) Unsupported formats on Switch (PVRTC_RGBA4, DXT1Crunched, unknown enum value)
                foreach (var unsupFmt in new[] { TextureFormat.PVRTC_RGBA4, TextureFormat.DXT1Crunched, TextureFormat.ATC_RGBA8, (TextureFormat)9999 })
                {
                    var unsupTex = CreateSwitchTexture(16, 16, unsupFmt, payload, SwitchTextureDeswizzler.CreatePlatformBlob(1), mipCount: 1);
                    var unsupConv = new Texture2DConverter(unsupTex);
                    Assert.False(unsupConv.CanDecode());
                    Assert.Equal(SwitchDeswizzleStatus.UnsupportedFormat, unsupConv.LastSwitchDiagnostic?.Status);
                    Assert.False(unsupConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                    Assert.Equal(SwitchDeswizzleStatus.UnsupportedFormat, unsupConv.LastSwitchDiagnostic?.Status);
                    Assert.False(string.IsNullOrWhiteSpace(unsupConv.LastSwitchDiagnostic?.Diagnostic));
                }

                // 6) Truncated & empty swizzled buffers
                var truncTex = CreateSwitchTexture(64, 64, TextureFormat.RGBA32, new byte[128], SwitchTextureDeswizzler.CreatePlatformBlob(2), mipCount: 1);
                var truncConv = new Texture2DConverter(truncTex);
                Assert.False(truncConv.CanDecode());
                Assert.False(truncConv.DecodeTexture2D(new byte[64 * 64 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.TruncatedData, truncConv.LastSwitchDiagnostic?.Status);
                Assert.Contains("truncated", truncConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                var emptyTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, Array.Empty<byte>(), SwitchTextureDeswizzler.CreatePlatformBlob(1), mipCount: 1);
                var emptyConv = new Texture2DConverter(emptyTex);
                Assert.False(emptyConv.CanDecode());
                Assert.Equal(SwitchDeswizzleStatus.TruncatedData, emptyConv.LastSwitchDiagnostic?.Status);
                Assert.False(emptyConv.DecodeTexture2D(new byte[16 * 16 * 4]));
                Assert.Equal(SwitchDeswizzleStatus.TruncatedData, emptyConv.LastSwitchDiagnostic?.Status);

                // 7) Invalid dimensions
                var invalidDimTex = CreateSwitchTexture(0, 16, TextureFormat.RGBA32, payload, SwitchTextureDeswizzler.CreatePlatformBlob(1), mipCount: 1);
                var invalidDimConv = new Texture2DConverter(invalidDimTex);
                Assert.False(invalidDimConv.CanDecode());
                Assert.Equal(SwitchDeswizzleStatus.InvalidDimensions, invalidDimConv.LastSwitchDiagnostic?.Status);

                // Ensure structured warning logs were emitted for every failed decode
                Assert.True(warnings.Count >= 8, $"Expected at least 8 diagnostic warnings logged, got {warnings.Count}.");
            }
            finally
            {
                Logger.Default = previousLogger;
            }
        }

        [Fact]
        public void Switch_Texture2DBinaryRead_PersistsPlatformBlobFromSerializedFile()
        {
            var expectedRgba = BuildAsymmetricCornerPatternRgba(16, 16);
            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(expectedRgba, TextureFormat.RGBA32, 16, 16, blockHeightLog2: 1);
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(1);

            var sfBytes = BuildSerializedSwitchTexture2DFile("switch_logo", 16, 16, TextureFormat.RGBA32, swizzled, blob);
            using var ms = new MemoryStream(sfBytes);
            using var reader = new FileReader("switch_tex.assets", ms);
            var sf = new SerializedFile(reader, new AssetsManager());
            var tex = Assert.IsType<Texture2D>(AssetsManager.CreateObjectFromReader(new ObjectReader(sf.reader, sf, sf.m_Objects[0])));

            Assert.Equal(BuildTarget.Switch, tex.platform);
            Assert.Equal(blob, tex.m_PlatformBlob);

            var bgra = new byte[16 * 16 * 4];
            Assert.True(new Texture2DConverter(tex).DecodeTexture2D(bgra));
            AssertBgraMatchesRgba(bgra, expectedRgba);
        }

        private static byte[] AssertSwitchMatchesLinearDecode(
            TextureFormat format,
            int width,
            int height,
            int blockHeightLog2,
            byte[] linearData,
            byte[] platformBlob)
        {
            var pcTex = CreateTexture(width, height, format, linearData, BuildTarget.StandaloneWindows64, platformBlob: null, mipCount: 1);
            var expectedBgra = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(pcTex).DecodeTexture2D(expectedBgra), $"Linear baseline decode failed for {format} {width}x{height}.");

            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(linearData, format, width, height, blockHeightLog2);
            var switchTex = CreateSwitchTexture(width, height, format, swizzled, platformBlob, mipCount: 1);
            var switchConv = new Texture2DConverter(switchTex);
            Assert.True(switchConv.CanDecode(), switchConv.LastSwitchDiagnostic?.Diagnostic);

            var actualBgra = new byte[width * height * 4];
            Assert.True(switchConv.DecodeTexture2D(actualBgra), switchConv.LastSwitchDiagnostic?.Diagnostic);
            Assert.Equal(SwitchDeswizzleStatus.Success, switchConv.LastSwitchDiagnostic?.Status);
            Assert.Equal(expectedBgra, actualBgra);
            return actualBgra;
        }

        private static byte[] ReferenceTegraX1SwizzleByteByByte(byte[] linear, int linearRowBytes, int rows, int mipGobsPerBlock)
        {
            int widthInGobs = (linearRowBytes + 63) / 64;
            int blockHeightRows = mipGobsPerBlock * 8;
            int alignedRows = ((rows + blockHeightRows - 1) / blockHeightRows) * blockHeightRows;
            var swizzled = new byte[widthInGobs * 64 * alignedRows];

            for (int y = 0; y < rows; y++)
            {
                int gobY = y / blockHeightRows;
                int gobInBlock = (y % blockHeightRows) / 8;
                int yInGob = y % 8;

                for (int bx = 0; bx < linearRowBytes; bx++)
                {
                    int gobX = bx / 64;
                    int xInGob = bx % 64;
                    int gobOffset =
                        (((xInGob >> 5) & 1) << 8)
                        | (((yInGob >> 2) & 1) << 7)
                        | (((yInGob >> 1) & 1) << 6)
                        | (((xInGob >> 4) & 1) << 5)
                        | (((yInGob >> 0) & 1) << 4)
                        | (xInGob & 0xF);
                    int dst = ((gobY * widthInGobs + gobX) * mipGobsPerBlock + gobInBlock) * 512 + gobOffset;
                    swizzled[dst] = linear[y * linearRowBytes + bx];
                }
            }

            return swizzled;
        }

        private static Texture2D CreateSwitchTexture(
            int width,
            int height,
            TextureFormat format,
            byte[] swizzledBytes,
            byte[]? platformBlob,
            int mipCount,
            int[]? unityVersion = null,
            int imageCount = 1)
        {
            return CreateTexture(width, height, format, swizzledBytes, BuildTarget.Switch, platformBlob, mipCount, unityVersion, imageCount);
        }

        private static Texture2D CreateTexture(
            int width,
            int height,
            TextureFormat format,
            byte[] rawBytes,
            BuildTarget platform,
            byte[]? platformBlob,
            int mipCount,
            int[]? unityVersion = null,
            int imageCount = 1)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = "switch_test";
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = mipCount;
            tex.m_MipMap = mipCount > 1;
            tex.m_ImageCount = imageCount;
            tex.version = unityVersion ?? new[] { 2022, 3, 42, 1 };
            tex.platform = platform;
            tex.m_PlatformBlob = platformBlob;
            tex.image_data = new ResourceReader(rawBytes);
            return tex;
        }

        private static Cubemap CreateSwitchCubemap(Texture2D faceImage)
        {
            var cubemap = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
            cubemap.m_Name = "switch_cubemap";
            cubemap.version = faceImage.version;
            cubemap.platform = faceImage.platform;
            typeof(Cubemap)
                .GetField("<Image>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(cubemap, faceImage);
            return cubemap;
        }

        private static Texture2DArray CreateSwitchTexture2DArray(
            int width,
            int height,
            int depth,
            int mipCount,
            TextureFormat format,
            byte[] swizzledBytes,
            int[]? unityVersion = null)
        {
            var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
            arr.m_Name = "switch_tex2darray";
            arr.m_Width = width;
            arr.m_Height = height;
            arr.m_Depth = depth;
            arr.m_MipCount = mipCount;
            arr.m_TextureFormat = format;
            arr.m_DataSize = (uint)swizzledBytes.Length;
            arr.version = unityVersion ?? new[] { 2022, 3, 42, 1 };
            arr.platform = BuildTarget.Switch;
            arr.image_data = new ResourceReader(swizzledBytes);
            return arr;
        }

        private static byte[] BuildAsymmetricCornerPatternRgba(int width, int height)
        {
            var rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int off = (y * width + x) * 4;
                    rgba[off + 0] = (byte)((x * 255) / Math.Max(1, width - 1));
                    rgba[off + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                    rgba[off + 2] = (byte)(((x ^ y) * 5) & 0xFF);
                    rgba[off + 3] = (byte)(64 + ((x + y) & 0x7F));
                }
            }

            // Stamp unique asymmetric markers on all 4 corners to catch any orientation/transposition bug
            SetRgbaPixel(rgba, width, 0, 0, 250, 10, 20, 240);
            SetRgbaPixel(rgba, width, width - 1, 0, 15, 245, 30, 210);
            SetRgbaPixel(rgba, width, 0, height - 1, 25, 35, 240, 180);
            SetRgbaPixel(rgba, width, width - 1, height - 1, 235, 225, 40, 120);
            return rgba;
        }

        private static void SetRgbaPixel(byte[] rgba, int width, int x, int y, byte r, byte g, byte b, byte a)
        {
            int off = (y * width + x) * 4;
            rgba[off + 0] = r;
            rgba[off + 1] = g;
            rgba[off + 2] = b;
            rgba[off + 3] = a;
        }

        private static void AssertAsymmetricCornersInBgra(byte[] bgra, int width, int height)
        {
            AssertBgraPixel(bgra, width, 0, 0, 250, 10, 20, 240);
            AssertBgraPixel(bgra, width, width - 1, 0, 15, 245, 30, 210);
            AssertBgraPixel(bgra, width, 0, height - 1, 25, 35, 240, 180);
            AssertBgraPixel(bgra, width, width - 1, height - 1, 235, 225, 40, 120);
        }

        private static void AssertBgraPixel(byte[] bgra, int width, int x, int y, byte r, byte g, byte b, byte a)
        {
            int off = (y * width + x) * 4;
            Assert.Equal(b, bgra[off + 0]);
            Assert.Equal(g, bgra[off + 1]);
            Assert.Equal(r, bgra[off + 2]);
            Assert.Equal(a, bgra[off + 3]);
        }

        private static byte[] BuildAstcVoidExtentBlock(byte r, byte g, byte b, byte a)
        {
            var block = new byte[16];
            // ASTC 2D void-extent header: bits 0..8 = 0b111111100 (0xFC, 0xFD), coords = all 1s (0xFF)
            block[0] = 0xFC;
            block[1] = 0xFD;
            for (int i = 2; i < 8; i++) block[i] = 0xFF;
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8, 2), (ushort)((r << 8) | r));
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(10, 2), (ushort)((g << 8) | g));
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(12, 2), (ushort)((b << 8) | b));
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(14, 2), (ushort)((a << 8) | a));
            return block;
        }

        private static byte[] BuildBc7Mode6SolidBlock(byte r, byte g, byte b, byte a)
        {
            // BC7 Mode 6 (1 subset, 7-bit RGBA endpoints + 1 p-bit each, all indices = 0 => endpoint 0).
            // With P0=0 and even 8-bit values, endpoint 0 decodes to exact (r & 0xFE, g & 0xFE, b & 0xFE, a & 0xFE).
            ulong lo = 0x40UL; // bits 0..6 = mode 6 (0b1000000)
            ulong r0 = (ulong)(r >> 1);
            ulong g0 = (ulong)(g >> 1);
            ulong b0 = (ulong)(b >> 1);
            ulong a0 = (ulong)(a >> 1);

            lo |= r0 << 7;
            lo |= r0 << 14;
            lo |= g0 << 21;
            lo |= g0 << 28;
            lo |= b0 << 35;
            lo |= b0 << 42;
            lo |= a0 << 49;
            lo |= a0 << 56;
            // bit 63 = P0 = 0; hi = 0 (P1 = 0, all 4-bit indices = 0)

            var block = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0, 8), lo);
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8, 8), 0UL);
            return block;
        }

        private static byte[] BuildEtc2SolidRgbBlock(byte r, byte g, byte b)
        {
            // ETC2 differential mode (diff=1, flip=0, dR=dG=dB=0, modifier table 0, all pixel indices=0)
            var block = new byte[8];
            block[0] = (byte)(r & 0xF8);
            block[1] = (byte)(g & 0xF8);
            block[2] = (byte)(b & 0xF8);
            block[3] = 0x02; // diff = 1, flip = 0, table1 = 0, table2 = 0
            return block;
        }

        private static void AssertBgraMatchesRgba(byte[] bgra, byte[] expectedRgba)
        {
            Assert.Equal(expectedRgba.Length, bgra.Length);
            for (int i = 0; i < expectedRgba.Length; i += 4)
            {
                Assert.Equal(expectedRgba[i + 2], bgra[i + 0]); // B
                Assert.Equal(expectedRgba[i + 1], bgra[i + 1]); // G
                Assert.Equal(expectedRgba[i + 0], bgra[i + 2]); // R
                Assert.Equal(expectedRgba[i + 3], bgra[i + 3]); // A
            }
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly List<string> _warnings;
            public CapturingLogger(List<string> warnings) => _warnings = warnings;
            public void Log(LoggerEvent loggerEvent, string message)
            {
                if (loggerEvent == LoggerEvent.Warning)
                {
                    _warnings.Add(message);
                }
            }
        }

        private static byte[] BuildSerializedSwitchTexture2DFile(
            string name,
            int width,
            int height,
            TextureFormat format,
            byte[] swizzledImageBytes,
            byte[] platformBlob)
        {
            byte[] objPayload;
            using (var objMs = new MemoryStream())
            using (var bw = new BinaryWriter(objMs, Encoding.UTF8))
            {
                WriteAlignedString(bw, objMs, name);
                bw.Write(0); // m_ForcedFallbackFormat
                bw.Write(false); // m_DownscaleFallback
                bw.Write(false); // m_IsAlphaChannelOptional
                Align(bw, objMs, 4);
                bw.Write(width);
                bw.Write(height);
                bw.Write(swizzledImageBytes.Length); // m_CompleteImageSize
                bw.Write(0); // m_MipsStripped
                bw.Write((int)format);
                bw.Write(1); // m_MipCount
                bw.Write(true); // m_IsReadable
                bw.Write(false); // m_IsPreProcessed
                bw.Write(false); // m_IgnoreMipmapLimit (2022.2+)
                Align(bw, objMs, 4);
                WriteAlignedString(bw, objMs, string.Empty); // m_MipmapLimitGroupName
                bw.Write(false); // m_StreamingMipmaps
                Align(bw, objMs, 4);
                bw.Write(0); // m_StreamingMipmapsPriority
                bw.Write(1); // m_ImageCount
                bw.Write(2); // m_TextureDimension
                // GLTextureSettings (2017+)
                bw.Write(1); // filter
                bw.Write(1); // aniso
                bw.Write(0f); // mipBias
                bw.Write(0); // wrapU
                bw.Write(0); // wrapV
                bw.Write(0); // wrapW
                bw.Write(0); // m_LightmapFormat
                bw.Write(1); // m_ColorSpace
                // m_PlatformBlob (2020.2+)
                bw.Write(platformBlob.Length);
                bw.Write(platformBlob);
                Align(bw, objMs, 4);
                // image data
                bw.Write(swizzledImageBytes.Length);
                bw.Write(swizzledImageBytes);
                Align(bw, objMs, 4);
                // m_StreamData (2020+: int64 offset, uint32 size, aligned string path)
                bw.Write(0L);
                bw.Write(0u);
                WriteAlignedString(bw, objMs, string.Empty);
                bw.Flush();
                objPayload = objMs.ToArray();
            }

            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(new byte[headerSize]);
            w.Write(Encoding.ASCII.GetBytes("2022.3.42f1\0"));
            w.Write((int)BuildTarget.Switch);
            w.Write(false); // no TypeTree
            w.Write(1); // type count
            w.Write((int)ClassIDType.Texture2D);
            w.Write(false);
            w.Write((short)-1);
            w.Write(new byte[16]);
            w.Write(1); // object count
            Align(w, ms, 4);
            w.Write(100L); // PathID
            w.Write(0L);   // byteStart
            w.Write((uint)objPayload.Length);
            w.Write(0);    // typeIndex
            w.Write(0);    // scriptTypes
            w.Write(0);    // externals
            w.Write(0);    // refTypes
            w.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            Align(w, ms, 16);
            long dataOffset = ms.Position;
            w.Write(objPayload);
            w.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string s)
        {
            var data = Encoding.UTF8.GetBytes(s);
            bw.Write(data.Length);
            bw.Write(data);
            Align(bw, ms, 4);
        }

        private static void Align(BinaryWriter bw, MemoryStream ms, int alignment)
        {
            while (ms.Position % alignment != 0) bw.Write((byte)0);
        }
    }
}
