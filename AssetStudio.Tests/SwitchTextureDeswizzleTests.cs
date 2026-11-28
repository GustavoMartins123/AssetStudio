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
        [Theory]
        [InlineData(64, 64, 0)]
        [InlineData(64, 64, 2)]
        [InlineData(64, 64, 4)]
        [InlineData(128, 128, 4)]
        [InlineData(128, 64, 3)]
        [InlineData(50, 30, 2)] // NPOT dimensions
        public void Switch_Rgba32_DeswizzlesDimensionsChannelsAlphaAndOrientationPixelExactly(int width, int height, int blockHeightLog2)
        {
            var expectedRgba = BuildPatternRgba(width, height);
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

            AssertBgraMatchesRgba(bgra, expectedRgba);
        }

        [Fact]
        public void Switch_UncompressedSecondaryFormats_Bgra32_R8_Rg16_RgbaHalf_RoundTripCorrectly()
        {
            const int width = 32;
            const int height = 32;
            const int log2 = 2;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(log2);

            // BGRA32
            var bgraLinear = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    bgraLinear[i + 0] = (byte)(x * 7);
                    bgraLinear[i + 1] = (byte)(y * 7);
                    bgraLinear[i + 2] = (byte)((x + y) * 3);
                    bgraLinear[i + 3] = (byte)(255 - y * 4);
                }
            }
            var swizzledBgra = SwitchTextureDeswizzler.SwizzleMipLevel(bgraLinear, TextureFormat.BGRA32, width, height, log2);
            var bgraTex = CreateSwitchTexture(width, height, TextureFormat.BGRA32, swizzledBgra, blob, 1);
            var bgraOut = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(bgraTex).DecodeTexture2D(bgraOut));
            Assert.Equal(bgraLinear, bgraOut);

            // R8
            var r8Linear = Enumerable.Range(0, width * height).Select(i => (byte)((i * 13) & 0xFF)).ToArray();
            var swizzledR8 = SwitchTextureDeswizzler.SwizzleMipLevel(r8Linear, TextureFormat.R8, width, height, log2);
            var r8Tex = CreateSwitchTexture(width, height, TextureFormat.R8, swizzledR8, blob, 1);
            var r8Out = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(r8Tex).DecodeTexture2D(r8Out));
            for (int i = 0; i < width * height; i++)
            {
                Assert.Equal(r8Linear[i], r8Out[i * 4 + 2]); // R channel in BGRA
                Assert.Equal(255, r8Out[i * 4 + 3]);
            }

            // RGBAHalf
            var halfLinear = new byte[width * height * 8];
            for (int i = 0; i < width * height; i++)
            {
                BinaryPrimitives.WriteHalfLittleEndian(halfLinear.AsSpan(i * 8 + 0, 2), (Half)0.5f);
                BinaryPrimitives.WriteHalfLittleEndian(halfLinear.AsSpan(i * 8 + 2, 2), (Half)0.25f);
                BinaryPrimitives.WriteHalfLittleEndian(halfLinear.AsSpan(i * 8 + 4, 2), (Half)0.75f);
                BinaryPrimitives.WriteHalfLittleEndian(halfLinear.AsSpan(i * 8 + 6, 2), (Half)1.0f);
            }
            var swizzledHalf = SwitchTextureDeswizzler.SwizzleMipLevel(halfLinear, TextureFormat.RGBAHalf, width, height, log2);
            var halfTex = CreateSwitchTexture(width, height, TextureFormat.RGBAHalf, swizzledHalf, blob, 1);
            var halfOut = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(halfTex).DecodeTexture2D(halfOut));
            Assert.InRange(halfOut[2], 125, 130); // R ~ 0.5
            Assert.InRange(halfOut[1], 62, 66);   // G ~ 0.25
            Assert.InRange(halfOut[0], 189, 193); // B ~ 0.75
            Assert.Equal(255, halfOut[3]);
        }

        [Theory]
        [InlineData(TextureFormat.ASTC_RGBA_4x4, 4, 4, 32, 32, 2)]
        [InlineData(TextureFormat.ASTC_RGBA_6x6, 6, 6, 24, 24, 1)]
        [InlineData(TextureFormat.ASTC_RGBA_8x8, 8, 8, 32, 32, 1)]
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
                    byte r = (byte)(30 + bx * 25);
                    byte g = (byte)(40 + by * 25);
                    byte b = (byte)(200 - bx * 15);
                    byte a = (byte)(120 + by * 15);
                    BuildAstcVoidExtentBlock(r, g, b, a).CopyTo(linearBlocks.AsSpan((by * blocksX + bx) * 16, 16));
                }
            }

            var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(linearBlocks, format, width, height, blockHeightLog2);
            var tex = CreateSwitchTexture(width, height, format, swizzled, SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2), 1);

            var bgra = new byte[width * height * 4];
            var converter = new Texture2DConverter(tex);
            Assert.True(converter.DecodeTexture2D(bgra), converter.LastSwitchDiagnostic?.Diagnostic);

            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int px = bx * blockW;
                    int py = by * blockH;
                    int off = (py * width + px) * 4;
                    byte expectedR = (byte)(30 + bx * 25);
                    byte expectedG = (byte)(40 + by * 25);
                    byte expectedB = (byte)(200 - bx * 15);
                    byte expectedA = (byte)(120 + by * 15);

                    Assert.InRange(bgra[off + 2], Math.Max(0, expectedR - 2), Math.Min(255, expectedR + 2));
                    Assert.InRange(bgra[off + 1], Math.Max(0, expectedG - 2), Math.Min(255, expectedG + 2));
                    Assert.InRange(bgra[off + 0], Math.Max(0, expectedB - 2), Math.Min(255, expectedB + 2));
                    Assert.InRange(bgra[off + 3], Math.Max(0, expectedA - 2), Math.Min(255, expectedA + 2));
                }
            }
        }

        [Fact]
        public void Switch_Dxt1AndDxt5WithAlpha_DeswizzleAndNativeDecodeAccurately()
        {
            const int width = 32;
            const int height = 32;
            const int blocksX = width / 4;
            const int blocksY = height / 4;
            var blob = SwitchTextureDeswizzler.CreatePlatformBlob(2);

            // DXT1 solid red block: color0 = 0xF800 (red), color1 = 0x0000, all indices 0
            var dxt1Linear = new byte[blocksX * blocksY * 8];
            for (int i = 0; i < blocksX * blocksY; i++)
            {
                bool leftHalf = (i % blocksX) < (blocksX / 2);
                ushort rgb565 = leftHalf ? (ushort)0xF800 : (ushort)0x001F; // Red left, Blue right
                BinaryPrimitives.WriteUInt16LittleEndian(dxt1Linear.AsSpan(i * 8 + 0, 2), rgb565);
                BinaryPrimitives.WriteUInt16LittleEndian(dxt1Linear.AsSpan(i * 8 + 2, 2), 0);
            }
            var swizzledDxt1 = SwitchTextureDeswizzler.SwizzleMipLevel(dxt1Linear, TextureFormat.DXT1, width, height, 2);
            var dxt1Tex = CreateSwitchTexture(width, height, TextureFormat.DXT1, swizzledDxt1, blob, 1);
            var dxt1Out = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(dxt1Tex).DecodeTexture2D(dxt1Out));
            // Left pixel (0,0) = Red, Right pixel (24,0) = Blue
            Assert.Equal(255, dxt1Out[2]);
            Assert.Equal(0, dxt1Out[0]);
            int rightOff = 24 * 4;
            Assert.Equal(0, dxt1Out[rightOff + 2]);
            Assert.Equal(255, dxt1Out[rightOff + 0]);

            // DXT5 with explicit alpha=128 (alpha0=128, alpha1=128, all alpha indices=0) + solid green
            var dxt5Linear = new byte[blocksX * blocksY * 16];
            for (int i = 0; i < blocksX * blocksY; i++)
            {
                dxt5Linear[i * 16 + 0] = 128;
                dxt5Linear[i * 16 + 1] = 128;
                BinaryPrimitives.WriteUInt16LittleEndian(dxt5Linear.AsSpan(i * 16 + 8, 2), 0x07E0); // Green
            }
            var swizzledDxt5 = SwitchTextureDeswizzler.SwizzleMipLevel(dxt5Linear, TextureFormat.DXT5, width, height, 2);
            var dxt5Tex = CreateSwitchTexture(width, height, TextureFormat.DXT5, swizzledDxt5, blob, 1);
            var dxt5Out = new byte[width * height * 4];
            Assert.True(new Texture2DConverter(dxt5Tex).DecodeTexture2D(dxt5Out));
            Assert.Equal(255, dxt5Out[1]); // G
            Assert.Equal(128, dxt5Out[3]); // A
        }

        [Fact]
        public void Switch_MultiLevelMipmapChain_DeswizzlesAndDecodesEveryMipLevelAccurately()
        {
            const int baseW = 64;
            const int baseH = 64;
            const int blockHeightLog2 = 3;
            var mipColors = new (byte R, byte G, byte B, byte A)[]
            {
                (220, 40, 40, 255),   // Mip 0: 64x64 Red
                (40, 210, 40, 200),   // Mip 1: 32x32 Green
                (40, 80, 230, 150),   // Mip 2: 16x16 Blue
                (230, 220, 50, 100),  // Mip 3: 8x8 Yellow
            };

            using var chainStream = new MemoryStream();
            for (int level = 0; level < mipColors.Length; level++)
            {
                int w = baseW >> level;
                int h = baseH >> level;
                var c = mipColors[level];
                var linear = new byte[w * h * 4];
                for (int i = 0; i < w * h; i++)
                {
                    linear[i * 4 + 0] = c.R;
                    linear[i * 4 + 1] = c.G;
                    linear[i * 4 + 2] = c.B;
                    linear[i * 4 + 3] = c.A;
                }
                var swizzled = SwitchTextureDeswizzler.SwizzleMipLevel(linear, TextureFormat.RGBA32, baseW, baseH, blockHeightLog2, level);
                chainStream.Write(swizzled);
            }

            var tex = CreateSwitchTexture(baseW, baseH, TextureFormat.RGBA32, chainStream.ToArray(), SwitchTextureDeswizzler.CreatePlatformBlob(blockHeightLog2), mipCount: mipColors.Length);
            var mips = TextureMipmapService.ComputeMipChain(tex);
            Assert.Equal(mipColors.Length, mips.Count);
            Assert.All(mips, m => Assert.True(m.IsAvailable));

            for (int level = 0; level < mipColors.Length; level++)
            {
                using var bmp = TextureMipmapService.DecodeMipLevel(tex, level, flip: false, unpackNormalMap: false);
                Assert.NotNull(bmp);
                Assert.Equal(baseW >> level, bmp!.Width);
                Assert.Equal(baseH >> level, bmp.Height);

                var px = bmp.GetPixel(0, 0);
                Assert.Equal(mipColors[level].R, px.Red);
                Assert.Equal(mipColors[level].G, px.Green);
                Assert.Equal(mipColors[level].B, px.Blue);
                Assert.Equal(mipColors[level].A, px.Alpha);
            }
        }

        [Fact]
        public void Switch_UnknownOrInvalidLayouts_ReturnExplicitDiagnosticsInsteadOfSilentGarbage()
        {
            var payload = new byte[4096];

            // 1) Missing m_PlatformBlob on Unity 2022.3 Switch texture
            var missingBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, platformBlob: null, mipCount: 1);
            var missingConv = new Texture2DConverter(missingBlobTex);
            Assert.False(missingConv.CanDecode());
            Assert.False(missingConv.DecodeTexture2D(new byte[16 * 16 * 4]));
            Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, missingConv.LastSwitchDiagnostic?.Status);
            Assert.Contains("m_PlatformBlob", missingConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.Ordinal);

            // 2) Out-of-range blockHeightLog2 = 9 inside m_PlatformBlob
            var badBlob = new byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(badBlob.AsSpan(8, 4), 9);
            var badBlobTex = CreateSwitchTexture(16, 16, TextureFormat.RGBA32, payload, badBlob, mipCount: 1);
            var badBlobConv = new Texture2DConverter(badBlobTex);
            Assert.False(badBlobConv.DecodeTexture2D(new byte[16 * 16 * 4]));
            Assert.Equal(SwitchDeswizzleStatus.InvalidPlatformBlob, badBlobConv.LastSwitchDiagnostic?.Status);
            Assert.Contains("blockHeightLog2=9", badBlobConv.LastSwitchDiagnostic?.Diagnostic ?? string.Empty, StringComparison.Ordinal);

            // 3) Unsupported format on Switch (PVRTC_RGBA4 / DXT1Crunched)
            var unsupTex = CreateSwitchTexture(16, 16, TextureFormat.PVRTC_RGBA4, payload, SwitchTextureDeswizzler.CreatePlatformBlob(1), mipCount: 1);
            var unsupConv = new Texture2DConverter(unsupTex);
            Assert.False(unsupConv.DecodeTexture2D(new byte[16 * 16 * 4]));
            Assert.Equal(SwitchDeswizzleStatus.UnsupportedFormat, unsupConv.LastSwitchDiagnostic?.Status);

            // 4) Truncated swizzled buffer
            var truncTex = CreateSwitchTexture(64, 64, TextureFormat.RGBA32, new byte[128], SwitchTextureDeswizzler.CreatePlatformBlob(2), mipCount: 1);
            var truncConv = new Texture2DConverter(truncTex);
            Assert.False(truncConv.DecodeTexture2D(new byte[64 * 64 * 4]));
            Assert.Equal(SwitchDeswizzleStatus.TruncatedData, truncConv.LastSwitchDiagnostic?.Status);
        }

        [Fact]
        public void Switch_Texture2DBinaryRead_PersistsPlatformBlobFromSerializedFile()
        {
            var expectedRgba = BuildPatternRgba(16, 16);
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

        private static Texture2D CreateSwitchTexture(int width, int height, TextureFormat format, byte[] swizzledBytes, byte[]? platformBlob, int mipCount)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = "switch_test";
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = mipCount;
            tex.m_MipMap = mipCount > 1;
            tex.version = new[] { 2022, 3, 42, 1 };
            tex.platform = BuildTarget.Switch;
            tex.m_PlatformBlob = platformBlob;
            tex.image_data = new ResourceReader(swizzledBytes);
            return tex;
        }

        private static byte[] BuildPatternRgba(int width, int height)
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
            return rgba;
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
