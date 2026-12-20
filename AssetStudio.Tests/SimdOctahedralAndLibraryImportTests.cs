using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Texture2DDecoder;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class SimdOctahedralAndLibraryImportTests
    {
        private const float Tolerance = 1e-6f;

        private static void DecodeScalarReference(int bits, out float nx, out float ny, out float nz)
        {
            const float InvScale = 1.0f / 511.0f;
            int sx = (bits << 22) >> 22;
            int sy = (bits << 12) >> 22;
            float ox = Math.Clamp(sx * InvScale, -1.0f, 1.0f);
            float oy = Math.Clamp(sy * InvScale, -1.0f, 1.0f);
            float oz = 1.0f - MathF.Abs(ox) - MathF.Abs(oy);
            nx = ox;
            ny = oy;
            if (oz < 0.0f)
            {
                nx = (1.0f - MathF.Abs(oy)) * (sx >= 0 ? 1.0f : -1.0f);
                ny = (1.0f - MathF.Abs(ox)) * (sy >= 0 ? 1.0f : -1.0f);
            }

            float lenSq = nx * nx + ny * ny + oz * oz;
            if (lenSq > 1e-12f)
            {
                float invLen = 1.0f / MathF.Sqrt(lenSq);
                nx *= invLen;
                ny *= invLen;
                nz = oz * invLen;
            }
            else
            {
                nx = 0.0f;
                ny = 0.0f;
                nz = 1.0f;
            }
        }

        private static int Pack10_10_10_2(int sx, int sy, int highBits12 = 0)
        {
            int x10 = sx & 0x3FF;
            int y10 = sy & 0x3FF;
            return x10 | (y10 << 10) | ((highBits12 & 0xFFF) << 20);
        }

        private static int[] BuildDeterministicPackedSamples(int count)
        {
            var packed = new int[count];
            ReadOnlySpan<(int Sx, int Sy, int High)> edgeCases =
            [
                (0, 0, 0),
                (511, 0, 0x123),
                (-511, 0, 0x456),
                (-512, 0, 0x789),
                (0, 511, 0xABC),
                (0, -511, 0xDEF),
                (0, -512, 0xFFF),
                (511, 511, 0x001),
                (-511, 511, 0x3FF),
                (511, -511, 0x800),
                (-511, -511, 0xAAA),
                (-512, -512, 0x555),
                (-512, 511, 0xC00),
                (511, -512, 0x300),
                (300, 300, 0),
                (-300, 300, 0),
                (300, -300, 0),
                (-300, -300, 0),
                (128, -64, 0),
                (-64, 128, 0),
            ];

            int seed = 0x5F3759DF;
            for (int i = 0; i < count; i++)
            {
                if (i < edgeCases.Length)
                {
                    var e = edgeCases[i];
                    packed[i] = Pack10_10_10_2(e.Sx, e.Sy, e.High);
                }
                else
                {
                    seed ^= seed << 13;
                    seed ^= (int)((uint)seed >> 17);
                    seed ^= seed << 5;
                    packed[i] = seed;
                }
            }

            return packed;
        }

        private static byte[] BuildVertexBuffer(ReadOnlySpan<int> packed, int baseOffset, int stride, bool bigEndian)
        {
            if (packed.Length == 0)
            {
                return new byte[baseOffset];
            }

            int totalLength = baseOffset + (packed.Length - 1) * stride + 4 + 7;
            var buffer = new byte[totalLength];
            Array.Fill(buffer, (byte)0xA5);

            for (int i = 0; i < packed.Length; i++)
            {
                int off = baseOffset + i * stride;
                if (bigEndian)
                {
                    BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(off, 4), packed[i]);
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(off, 4), packed[i]);
                }
            }

            return buffer;
        }

        private static void AssertMatchesScalar(ReadOnlySpan<int> packed, ReadOnlySpan<float> actual)
        {
            Assert.Equal(packed.Length * 3, actual.Length);
            for (int i = 0; i < packed.Length; i++)
            {
                DecodeScalarReference(packed[i], out float ex, out float ey, out float ez);
                float ax = actual[i * 3];
                float ay = actual[i * 3 + 1];
                float az = actual[i * 3 + 2];

                Assert.True(float.IsFinite(ax) && float.IsFinite(ay) && float.IsFinite(az),
                    $"Non-finite normal at index {i} for bits 0x{packed[i]:X8}.");
                Assert.True(MathF.Abs(ax - ex) < Tolerance,
                    $"X mismatch at index {i} (bits=0x{packed[i]:X8}): expected {ex:R}, actual {ax:R}.");
                Assert.True(MathF.Abs(ay - ey) < Tolerance,
                    $"Y mismatch at index {i} (bits=0x{packed[i]:X8}): expected {ey:R}, actual {ay:R}.");
                Assert.True(MathF.Abs(az - ez) < Tolerance,
                    $"Z mismatch at index {i} (bits=0x{packed[i]:X8}): expected {ez:R}, actual {az:R}.");

                float lenSq = ax * ax + ay * ay + az * az;
                Assert.InRange(lenSq, 1.0f - 1e-4f, 1.0f + 1e-4f);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(7)]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(15)]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(1025)]
        public void DecodePackedOctahedralNormals10_10_10_2_MatchesScalarAcrossCounts(int count)
        {
            int[] packed = BuildDeterministicPackedSamples(count);
            var destination = new float[count * 3 + 5];
            Array.Fill(destination, -999.0f);

            MeshHelper.DecodePackedOctahedralNormals10_10_10_2(packed, destination);

            AssertMatchesScalar(packed, destination.AsSpan(0, count * 3));
            for (int i = count * 3; i < destination.Length; i++)
            {
                Assert.Equal(-999.0f, destination[i]);
            }
        }

        [Fact]
        public void DecodePackedOctahedralNormals10_10_10_2_UndersizedDestination_Throws()
        {
            int[] packed = [0, 1, 2, 3];
            var tooSmall = new float[11];

            Assert.Throws<ArgumentException>(() =>
                MeshHelper.DecodePackedOctahedralNormals10_10_10_2(packed, tooSmall));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(7)]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(15)]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(1025)]
        public void ReadStridedPackedOctahedralNormals10_10_10_2_MatchesScalarAcrossLayoutsAndEndianness(int count)
        {
            int[] packed = BuildDeterministicPackedSamples(count);
            (int BaseOffset, int Stride)[] layouts =
            [
                (0, 4),
                (3, 4),
                (4, 12),
                (12, 32),
            ];

            foreach (var (baseOffset, stride) in layouts)
            {
                foreach (bool bigEndian in new[] { false, true })
                {
                    byte[] buffer = BuildVertexBuffer(packed, baseOffset, stride, bigEndian);
                    float[] actual = MeshHelper.ReadStridedPackedOctahedralNormals10_10_10_2(
                        buffer,
                        count,
                        baseOffset,
                        stride,
                        bigEndian);

                    AssertMatchesScalar(packed, actual);
                }
            }
        }

        [Fact]
        public void ReadStridedPackedOctahedralNormals10_10_10_2_SingleVertexZeroStride_MatchesScalar()
        {
            int[] packed = [Pack10_10_10_2(-512, 511, 0xFFF)];
            foreach (bool bigEndian in new[] { false, true })
            {
                byte[] buffer = BuildVertexBuffer(packed, baseOffset: 8, stride: 4, bigEndian);
                float[] actual = MeshHelper.ReadStridedPackedOctahedralNormals10_10_10_2(
                    buffer,
                    vertexCount: 1,
                    baseOffset: 8,
                    streamStride: 0,
                    bigEndian);

                AssertMatchesScalar(packed, actual);
            }
        }

        [Fact]
        public void DecodePackedOctahedralNormals10_10_10_2_AllOctantsZeroAxesAndBoundaryValues_MatchScalar()
        {
            int[] coords = [-512, -511, -510, -256, -1, 0, 1, 256, 510, 511];
            int[] highPatterns = [0x000, 0x3FF, 0xFFF];
            var packed = new int[coords.Length * coords.Length * highPatterns.Length];
            int idx = 0;
            bool sawPositiveOz = false;
            bool sawNegativeOz = false;

            foreach (int high in highPatterns)
            {
                foreach (int sx in coords)
                {
                    foreach (int sy in coords)
                    {
                        int word = Pack10_10_10_2(sx, sy, high);
                        packed[idx++] = word;

                        float ox = Math.Clamp(sx * (1.0f / 511.0f), -1.0f, 1.0f);
                        float oy = Math.Clamp(sy * (1.0f / 511.0f), -1.0f, 1.0f);
                        float oz = 1.0f - MathF.Abs(ox) - MathF.Abs(oy);
                        if (oz >= 0.0f) sawPositiveOz = true;
                        if (oz < 0.0f) sawNegativeOz = true;
                    }
                }
            }

            Assert.True(sawPositiveOz);
            Assert.True(sawNegativeOz);

            var directOut = new float[packed.Length * 3];
            MeshHelper.DecodePackedOctahedralNormals10_10_10_2(packed, directOut);
            AssertMatchesScalar(packed, directOut);

            foreach (bool bigEndian in new[] { false, true })
            {
                byte[] tightBuf = BuildVertexBuffer(packed, baseOffset: 0, stride: 4, bigEndian);
                AssertMatchesScalar(packed, MeshHelper.ReadStridedPackedOctahedralNormals10_10_10_2(tightBuf, packed.Length, 0, 4, bigEndian));

                byte[] stridedBuf = BuildVertexBuffer(packed, baseOffset: 12, stride: 32, bigEndian);
                AssertMatchesScalar(packed, MeshHelper.ReadStridedPackedOctahedralNormals10_10_10_2(stridedBuf, packed.Length, 12, 32, bigEndian));
            }
        }

        private static bool IsNativeDecoderAvailable()
        {
            OSPlatform platform;
            if (OperatingSystem.IsWindows()) platform = OSPlatform.Windows;
            else if (OperatingSystem.IsLinux()) platform = OSPlatform.Linux;
            else if (OperatingSystem.IsMacOS()) platform = OSPlatform.OSX;
            else return false;

            foreach (string candidate in TextureDecoderNativeLoader.GetCandidatePaths(
                AppContext.BaseDirectory,
                platform,
                RuntimeInformation.ProcessArchitecture))
            {
                if (File.Exists(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        [Fact]
        public void LibraryImport_TextureDecoder_RealNativeRoundtrip_SucceedsAcrossFormats()
        {
            if (!IsNativeDecoderAvailable())
            {
                return;
            }

            // DXT1 solid green 4x4 block: c0 = 0x07E0 (G=255), c1 = 0x0000, all selectors 0 -> BGRA (0, 255, 0, 255)
            byte[] dxt1SolidGreen = [0xE0, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
            var dxt1Output = new byte[4 * 4 * 4];
            Assert.True(TextureDecoder.DecodeDXT1(dxt1SolidGreen, 4, 4, dxt1Output));
            Assert.False(string.IsNullOrWhiteSpace(TextureDecoder.LoadedNativeLibraryPath));
            for (int i = 0; i < 16; i++)
            {
                AssertPixelBgra(dxt1Output, i, b: 0, g: 255, r: 0, a: 255);
            }

            // ETC2 individual-mode solid red 4x4 block: R=255, G=0, B=0, modifier=+2 -> BGRA (2, 2, 255, 255)
            byte[] etc2SolidRed = [0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
            var etc2Output = new byte[4 * 4 * 4];
            Assert.True(TextureDecoder.DecodeETC2(etc2SolidRed, 4, 4, etc2Output));
            for (int i = 0; i < 16; i++)
            {
                AssertPixelBgra(etc2Output, i, b: 2, g: 2, r: 255, a: 255);
            }

            // BC7 mode-6 solid white 4x4 block: endpoints=127 + p-bits=1 -> BGRA (255, 255, 255, 255)
            byte[] bc7SolidWhite =
            [
                0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
            ];
            var bc7Output = new byte[4 * 4 * 4];
            Assert.True(TextureDecoder.DecodeBC7(bc7SolidWhite, 4, 4, bc7Output));
            for (int i = 0; i < 16; i++)
            {
                AssertPixelBgra(bc7Output, i, b: 255, g: 255, r: 255, a: 255);
            }

            // PVRTC 4bpp and 2bpp verify [MarshalAs(UnmanagedType.Bool)] bool is2bpp marshalling via [LibraryImport]
            var pvrtc4Output = new byte[8 * 8 * 4];
            Assert.True(TextureDecoder.DecodePVRTC(new byte[32], 8, 8, pvrtc4Output, is2bpp: false));
            var pvrtc2Output = new byte[16 * 8 * 4];
            Assert.True(TextureDecoder.DecodePVRTC(new byte[32], 16, 8, pvrtc2Output, is2bpp: true));

            // ASTC 4x4 void-extent constant color -> BGRA (0x33, 0x22, 0x11, 0xEE)
            var astcBlock = new byte[16];
            astcBlock[0] = 0xFC;
            astcBlock[1] = 0xFD;
            astcBlock[9] = 0x11;
            astcBlock[11] = 0x22;
            astcBlock[13] = 0x33;
            astcBlock[15] = 0xEE;
            var astcOutput = new byte[4 * 4 * 4];
            Assert.True(TextureDecoder.DecodeASTC(astcBlock, 4, 4, 4, 4, astcOutput));
            for (int i = 0; i < 16; i++)
            {
                AssertPixelBgra(astcOutput, i, b: 0x33, g: 0x22, r: 0x11, a: 0xEE);
            }

            // Invalid Crunch payloads fail validation cleanly without native errors
            Assert.Null(TextureDecoder.UnpackCrunch(new byte[64]));
            Assert.Null(TextureDecoder.UnpackUnityCrunch(new byte[64]));
        }

        [Fact]
        public void ClosedHierarchiesAndSealedLeafModels_ExhaustiveSwitchAndMetadataVerified()
        {
            Assert.True(typeof(Texture).IsAbstract);
            Assert.True(typeof(RuntimeAnimatorController).IsAbstract);

            Assert.Equal("Texture2D", ClassifyClosedTexture((Texture)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D))));
            Assert.Equal("Texture3D", ClassifyClosedTexture((Texture)RuntimeHelpers.GetUninitializedObject(typeof(Texture3D))));
            Assert.Equal("Texture2DArray", ClassifyClosedTexture((Texture)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray))));
            Assert.Equal("Cubemap", ClassifyClosedTexture((Texture)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap))));
            Assert.Equal("MovieTexture", ClassifyClosedTexture((Texture)RuntimeHelpers.GetUninitializedObject(typeof(MovieTexture))));

            Assert.Equal("AnimatorController", ClassifyClosedController((RuntimeAnimatorController)RuntimeHelpers.GetUninitializedObject(typeof(AnimatorController))));
            Assert.Equal("AnimatorOverrideController", ClassifyClosedController((RuntimeAnimatorController)RuntimeHelpers.GetUninitializedObject(typeof(AnimatorOverrideController))));

            Type[] sealedLeaves =
            [
                typeof(ResourceManager),
                typeof(Shader),
                typeof(MinMaxAABB),
                typeof(VertexData),
                typeof(SubMesh),
                typeof(SerializedShader),
                typeof(StreamedClip),
                typeof(ControllerConstant),
                typeof(AnimationClipOverride),
                typeof(AvatarConstant),
                typeof(UnityPropertySheet),
                typeof(StaticBatchInfo),
                typeof(SpriteRenderData),
                typeof(SpriteAtlasData),
                typeof(StreamingInfo),
                typeof(StreamedResource),
            ];
            foreach (Type leaf in sealedLeaves)
            {
                Assert.True(leaf.IsSealed, $"{leaf.FullName} should be sealed.");
            }
        }

        private static string ClassifyClosedTexture(Texture texture) => texture switch
        {
            Texture2D => "Texture2D",
            Texture3D => "Texture3D",
            Texture2DArray => "Texture2DArray",
            Cubemap => "Cubemap",
            MovieTexture => "MovieTexture",
        };

        private static string ClassifyClosedController(RuntimeAnimatorController controller) => controller switch
        {
            AnimatorController => "AnimatorController",
            AnimatorOverrideController => "AnimatorOverrideController",
        };

        private static void AssertPixelBgra(byte[] bgra, int pixelIndex, byte b, byte g, byte r, byte a)
        {
            int offset = pixelIndex * 4;
            Assert.Equal(b, bgra[offset]);
            Assert.Equal(g, bgra[offset + 1]);
            Assert.Equal(r, bgra[offset + 2]);
            Assert.Equal(a, bgra[offset + 3]);
        }
    }
}
