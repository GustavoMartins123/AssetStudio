#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using AssetStudio.Scripting;
using K4os.Compression.LZ4;
using SevenZip.Compression.LZ;
using Smolv;
using Xunit;

namespace AssetStudio.Tests
{
    /// <summary>
    /// Regression tests for every robustness/security bug found by the continuous fuzzing harness
    /// (tools/AssetStudio.Fuzzing), plus a fast deterministic replay of the committed seed corpus and reproducers
    /// and a fixed-seed mutation smoke over the same four targets (containers, serialized-file, typetrees, assets).
    /// Malformed input must only ever surface as a controlled exception, never as a crash, hang or huge allocation.
    /// </summary>
    public sealed class ContinuousFuzzingRegressionTests
    {
        private const long StrictAllocationBudget = 64L * 1024 * 1024;

        // =========================================================================================
        // Fixed bugs (one test per root cause)
        // =========================================================================================

        [Fact]
        public void EndianBinaryReader_ReadBytesWithCorruptHugeCount_ClampsAllocationToRemainingStream()
        {
            var data = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            using var reader = new EndianBinaryReader(new MemoryStream(data, writable: false), EndianType.LittleEndian);
            reader.Position = 8;

            long before = GC.GetAllocatedBytesForCurrentThread();
            var bytes = reader.ReadBytes(int.MaxValue);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Same contract as BinaryReader.ReadBytes (short read at EOF) but without the 2 GiB up-front allocation.
            Assert.Equal(data.AsSpan(8).ToArray(), bytes);
            Assert.True(allocated < 1024 * 1024, $"ReadBytes(int.MaxValue) allocated {allocated:N0} bytes.");
            Assert.Empty(reader.ReadBytes(16));
            Assert.Equal(4, new EndianBinaryReader(new MemoryStream(data), EndianType.LittleEndian).ReadBytes(4).Length);
        }

        [Fact]
        public void ImportHelper_DecompressBrotli_CorruptStream_ThrowsInvalidDataExceptionNotInvalidOperation()
        {
            // BrotliStream reports corrupt input as InvalidOperationException; it must be normalized.
            var corrupt = Encoding.UTF8.GetBytes("{\"m_LocatorId\":\"AddressablesMainContentCatalog\",\"m_InternalIds\":[]}");
            using var ms = new MemoryStream(corrupt, writable: false);
            var reader = new FileReader("corrupt.br", ms);
            var ex = Assert.Throws<InvalidDataException>(() => ImportHelper.DecompressBrotli(reader));
            Assert.IsType<InvalidOperationException>(ex.InnerException);

            // A valid brotli payload still round-trips.
            var payload = Encoding.ASCII.GetBytes(new string('z', 4096));
            using var compressed = new MemoryStream();
            using (var br = new BrotliStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) br.Write(payload);
            using var ok = new MemoryStream(compressed.ToArray(), writable: false);
            using var decompressed = ImportHelper.DecompressBrotli(new FileReader("ok.br", ok));
            Assert.Equal(payload.Length, decompressed.BaseStream.Length);
        }

        [Fact]
        public void SmolvDecoder_HeaderDeclaredAllocationBomb_IsRejectedWithoutAllocating()
        {
            foreach (int declared in new[] { int.MaxValue, 0x4000_0000, 1_000_000 })
            {
                var smolv = BuildSmolvHeader(declared, bodyLength: 8);
                long before = GC.GetAllocatedBytesForCurrentThread();
                Assert.Null(SmolvDecoder.Decode(smolv));
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(allocated < 1024 * 1024, $"SMOL-V declaring {declared} bytes allocated {allocated:N0} bytes.");
            }

            // Valid SMOL-V decodes identically via growable MemoryStream with no artificial ratio cap.
            // Encode a valid module containing OpCapability(len=2, Shader=1) + OpMemoryModel(len=3, Logical=0, GLSL450=1)
            // + compact VectorShuffle swizzle instruction expanding 1 byte to 4 words.
            var validSmolv = BuildValidMinimalSmolv();
            byte[]? decoded = SmolvDecoder.Decode(validSmolv);
            Assert.NotNull(decoded);
            Assert.Equal(SmolvDecoder.GetDecodedBufferSize(validSmolv), decoded!.Length);
            Assert.Equal(SmolvDecoder.SpirVHeaderMagic, BinaryPrimitives.ReadUInt32LittleEndian(decoded));

            // Multi-snippet stream boundary: trailing bytes past inputSize must not leak into Decode.
            var padded = validSmolv.Concat(Enumerable.Repeat((byte)0xFF, 32)).ToArray();
            using var inMs = new MemoryStream(padded, writable: false);
            using var outMs = new MemoryStream();
            Assert.True(SmolvDecoder.Decode(inMs, validSmolv.Length, outMs));
            Assert.Equal(decoded, outMs.ToArray());
        }

        [Fact]
        public void SpirVShaderConverter_MalformedProgramCode_ThrowsInvalidDataExceptionNotSystemException()
        {
            // 1) Snippet pointing at bytes that are not a SMOL-V header (was: throw new Exception(...)).
            var notSmolv = BuildSpirVProgram(snippetPayload: Enumerable.Repeat((byte)0xAB, 40).ToArray());
            Assert.Throws<InvalidDataException>(() => SpirVShaderConverter.Convert(notSmolv));

            // 2) Negative / out-of-range snippet offsets (was: ArgumentOutOfRangeException from Stream.Position).
            var negative = new byte[4 + 8];
            BinaryPrimitives.WriteInt32LittleEndian(negative.AsSpan(4), -64);
            BinaryPrimitives.WriteInt32LittleEndian(negative.AsSpan(8), 16);
            Assert.Throws<InvalidDataException>(() => SpirVShaderConverter.Convert(negative));

            // 3) Valid SMOL-V header declaring a 2 GiB decoded size (was: 2 GiB allocation / OverflowException).
            var bomb = BuildSpirVProgram(BuildSmolvHeader(int.MaxValue, bodyLength: 8));
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<InvalidDataException>(() => SpirVShaderConverter.Convert(bomb));
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < StrictAllocationBudget);
        }

        [Fact]
        public void SevenZipHelper_LzmaAloneWithHugeDeclaredDictionaryAndSize_DoesNotAllocateTheWindow()
        {
            // 13-byte reproducer: props (lc=3,lp=0,pb=2) + 2 GiB dictionary + 2 GiB declared output, no payload.
            var input = new byte[13];
            input[0] = 0x5D;
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1), 0x7FFF_FFFF);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(5), int.MaxValue);

            long before = GC.GetAllocatedBytesForCurrentThread();
            var ex = Record.Exception(() =>
            {
                using var ms = new MemoryStream(input);
                using var output = SevenZipHelper.StreamDecompress(ms);
            });
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(ex == null || ex is InvalidDataException or EndOfStreamException, ex?.ToString());
            Assert.True(allocated < StrictAllocationBudget, $"LZMA window bomb allocated {allocated:N0} bytes.");

            // Truncated 10-byte LZMA payload whose RangeCoderBit EOF previously synthesized infinite 0xFF bytes,
            // looping rep0 CopyBlock(0, 273) until hitting 2 GiB OOM on both StreamDecompress overloads.
            byte[] truncatedBlock = { 0x5D, 0x00, 0x00, 0x00, 0x40, 0x00, 0x7F, 0xFF, 0xFB, 0xFF };
            byte[] truncatedAlone = new byte[5 + 8 + 5];
            truncatedBlock.AsSpan(0, 5).CopyTo(truncatedAlone);
            BinaryPrimitives.WriteInt64LittleEndian(truncatedAlone.AsSpan(5, 8), int.MaxValue);
            truncatedBlock.AsSpan(5, 5).CopyTo(truncatedAlone.AsSpan(13));

            long beforeAlone = GC.GetAllocatedBytesForCurrentThread();
            using (var aloneMs = new MemoryStream(truncatedAlone, writable: false))
            {
                Assert.Throws<EndOfStreamException>(() => SevenZipHelper.StreamDecompress(aloneMs));
            }
            long allocAlone = GC.GetAllocatedBytesForCurrentThread() - beforeAlone;
            Assert.True(allocAlone < 1024 * 1024, $"Truncated LZMA-alone EOF bomb allocated {allocAlone:N0} bytes.");

            long beforeBlock = GC.GetAllocatedBytesForCurrentThread();
            using (var blockIn = new MemoryStream(truncatedBlock, writable: false))
            using (var blockOut = new MemoryStream())
            {
                Assert.Throws<EndOfStreamException>(() =>
                    SevenZipHelper.StreamDecompress(blockIn, blockOut, truncatedBlock.Length, int.MaxValue));
            }
            long allocBlock = GC.GetAllocatedBytesForCurrentThread() - beforeBlock;
            Assert.True(allocBlock < 1024 * 1024, $"Truncated LZMA block EOF bomb allocated {allocBlock:N0} bytes.");
        }

        [Fact]
        public void LzOutWindow_LazyGrowthAndCircularWrapAround_PreservesExactSemantics()
        {
            // 1) Huge logical dictionary (2 GiB) with modest writes grows lazily and never allocates 2 GiB.
            long before = GC.GetAllocatedBytesForCurrentThread();
            var hugeWindow = new OutWindow();
            hugeWindow.Create(0x7FFF_FFFFu);
            using (var outMs = new MemoryStream())
            {
                hugeWindow.Init(outMs, solid: false);
                for (int i = 0; i < 40_000; i++)
                {
                    hugeWindow.PutByte((byte)(i * 31 + 7));
                }
                hugeWindow.CopyBlock(distance: 99, len: 500);
                hugeWindow.Flush();
                hugeWindow.ReleaseStream();
                Assert.Equal(40_500, outMs.Length);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 2L * 1024 * 1024, $"Lazy 2 GiB OutWindow allocated {allocated:N0} bytes for 40.5 KB output.");

            // 2) Circular wrap-around parity: compare OutWindow(windowSize=8192) against reference byte log across
            // multiple wraps, overlapping RLE matches (distance < len), and matches spanning the wrap boundary.
            const uint windowSize = 8192;
            var reference = new List<byte>(40_000);
            var win = new OutWindow();
            win.Create(windowSize);
            using var actualMs = new MemoryStream();
            win.Init(actualMs, solid: false);

            var rng = new XorShift(0xCAFE_BABE_1234_5678UL);
            // Seed initial bytes
            for (int i = 0; i < 64; i++)
            {
                byte b = (byte)rng.Next(256);
                win.PutByte(b);
                reference.Add(b);
            }

            while (reference.Count < 35_000)
            {
                int op = rng.Next(4);
                if (op == 0)
                {
                    byte b = (byte)rng.Next(256);
                    win.PutByte(b);
                    reference.Add(b);
                }
                else
                {
                    uint maxDist = (uint)Math.Min(reference.Count, (int)windowSize);
                    uint dist = op == 1
                        ? (uint)rng.Next(Math.Min(8, (int)maxDist))   // overlapping RLE distance
                        : (uint)rng.Next((int)maxDist);
                    uint len = op == 2
                        ? (uint)(1 + rng.Next(300))                   // typical LZMA match length
                        : (uint)(1 + rng.Next(9000));                 // multi-wrap match > windowSize

                    Assert.Equal(reference[reference.Count - 1 - (int)dist], win.GetByte(dist));
                    win.CopyBlock(dist, len);
                    for (uint k = 0; k < len; k++)
                    {
                        reference.Add(reference[reference.Count - 1 - (int)dist]);
                    }
                }
            }

            win.Flush();
            win.ReleaseStream();
            Assert.Equal(reference.ToArray(), actualMs.ToArray());
        }

        [Fact]
        public void SevenZipHelper_HighRatioAndHugeDictionaryLzma_DecodesWithoutCaps()
        {
            // Real LZMA stream with a 1 GiB dictionary (0x40000000) compressing 2 MiB of 0x42 bytes into 385 bytes (~5,447x ratio).
            byte[] lzma =
            {
                0x5D, 0x00, 0x00, 0x00, 0x40,
                0x00, 0x00, 0x20, 0x00, 0x00, 0x00, 0x00, 0x00, // 2 MiB uncompressed size (little-endian)
                0x00, 0x21, 0x6F, 0xFB, 0xBF, 0xFE, 0xA3, 0xB1, 0x5E, 0xE5, 0xF8, 0x3F, 0xB2, 0xAA, 0x26, 0x55,
                0xF8, 0x68, 0x70, 0x41, 0x70, 0x15, 0x0F, 0x8D, 0xFD, 0x1E, 0x4C, 0x1B, 0x8A, 0x42, 0xB7, 0x19,
                0xF4, 0x69, 0x18, 0x71, 0xAE, 0x66, 0x23, 0x8A, 0x8A, 0x4D, 0x2F, 0xA3, 0x0D, 0xD9, 0x7F, 0xA6,
                0xE3, 0x8C, 0x23, 0x11, 0x53, 0xE0, 0x59, 0x18, 0xC5, 0x75, 0x8A, 0xE2, 0x77, 0xF8, 0xB6, 0x94,
                0x7F, 0x0C, 0x6A, 0xC0, 0xDE, 0x74, 0x49, 0x64, 0xE2, 0xE9, 0x5C, 0x53, 0xB2, 0x04, 0xD8, 0xF7,
                0x44, 0x0C, 0xAB, 0x5F, 0x0D, 0x6D, 0x46, 0xE9, 0xE5, 0xC3, 0x76, 0x88, 0xB7, 0x96, 0x57, 0xAC,
                0xB6, 0x4D, 0xE1, 0x69, 0x1D, 0x6F, 0xFB, 0x4B, 0x88, 0x10, 0x6C, 0x42, 0xCB, 0x88, 0x3F, 0x5C,
                0x00, 0x8F, 0xD0, 0x4E, 0xAF, 0x26, 0x28, 0x94, 0x71, 0x1F, 0x3D, 0x8F, 0x24, 0xE1, 0x70, 0x9E,
                0xA7, 0x23, 0x5F, 0xEC, 0x28, 0xCB, 0x85, 0xD1, 0x95, 0x98, 0x8A, 0x7E, 0x2A, 0x91, 0xF2, 0x27,
                0x75, 0xF7, 0x19, 0xC0, 0x06, 0x98, 0x4D, 0x98, 0xFD, 0xD8, 0xAF, 0xD5, 0x90, 0x0F, 0xC4, 0x25,
                0x53, 0xF8, 0xF5, 0x91, 0x36, 0x31, 0x05, 0xA5, 0xB0, 0xEE, 0x6F, 0xC1, 0x70, 0x4D, 0x47, 0x0C,
                0xD1, 0x91, 0x11, 0xAA, 0xAD, 0x60, 0x1D, 0xBA, 0xCE, 0xB1, 0x27, 0x18, 0x5C, 0x59, 0x86, 0xE9,
                0x66, 0x52, 0x58, 0xBE, 0xE9, 0x76, 0xAC, 0x59, 0xE4, 0xE5, 0x5B, 0x05, 0x08, 0xF9, 0xC7, 0xDA,
                0xAD, 0xFC, 0xFB, 0x52, 0x2B, 0x74, 0xCD, 0x1E, 0x5B, 0x20, 0x42, 0xF9, 0xDD, 0x53, 0x3D, 0xF8,
                0x29, 0x64, 0x09, 0x3B, 0x80, 0xCB, 0x2A, 0x6C, 0xDF, 0xB5, 0x3B, 0xF0, 0xC4, 0xBD, 0x2E, 0x5F,
                0xAA, 0x0F, 0x3E, 0x4B, 0x66, 0x42, 0x90, 0x13, 0x0E, 0xFF, 0x10, 0x93, 0xF8, 0x71, 0x78, 0x59,
                0xF8, 0x0B, 0xCD, 0xFF, 0x95, 0x28, 0x46, 0x0F, 0xA9, 0xFC, 0x7C, 0xDE, 0xFB, 0x9A, 0x30, 0x2E,
                0x56, 0xC0, 0x8F, 0x85, 0xF3, 0x83, 0x81, 0xC0, 0x65, 0xC4, 0x25, 0x53, 0xF8, 0xF5, 0x91, 0x36,
                0x31, 0x05, 0xA5, 0xB0, 0xEE, 0x6F, 0xC1, 0x70, 0x4D, 0x47, 0x0C, 0xD1, 0x91, 0x11, 0xAA, 0xAD,
                0x60, 0x1D, 0xBA, 0xCE, 0xB1, 0x27, 0x18, 0x5C, 0x59, 0x86, 0xE9, 0x66, 0x52, 0x58, 0xBE, 0xE9,
                0x76, 0xAC, 0x59, 0xE4, 0xE5, 0x5B, 0x05, 0x08, 0xF9, 0xC7, 0xDA, 0xAD, 0xFC, 0xFB, 0x52, 0x2B,
                0x74, 0xCD, 0x1E, 0x5B, 0x20, 0x42, 0xF9, 0xDD, 0x53, 0x3D, 0xF8, 0x29, 0x64, 0x09, 0x3B, 0x80,
                0xCB, 0x2A, 0x6C, 0xDF, 0xB5, 0x3B, 0xF0, 0xC4, 0xBC, 0x64, 0x0D, 0x25, 0xD2, 0x58, 0xFF, 0xFF,
                0x9A, 0x08, 0x00, 0x00
            };

            long before = GC.GetAllocatedBytesForCurrentThread();
            using var inMs = new MemoryStream(lzma);
            using var outMs = SevenZipHelper.StreamDecompress(inMs);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(2 * 1024 * 1024, outMs.Length);
            var bytes = outMs.ToArray();
            Assert.All(bytes, b => Assert.Equal((byte)0x42, b));
            // Lazily allocated only what was actually decoded (~2-4 MiB window + ~2-4 MiB output), never 1 GiB.
            Assert.True(allocated < 32L * 1024 * 1024, $"1 GiB dictionary 2 MiB decode allocated {allocated:N0} bytes.");
        }

        [Fact]
        public void Lz4BlockDecoder_MatchesK4osByteIdentically_AndRejectsCorruptBombsWithoutAllocating()
        {
            // 1) Byte-identical roundtrip across normal, random, overlapping RLE (period 1, 2, 3, 7, 13), and high-ratio (~250x) blocks.
            var rng = new XorShift(0x1234_5678_9ABC_DEF0UL);
            var payloads = new List<byte[]>
            {
                Array.Empty<byte>(),
                new byte[] { 0x5A },
                new byte[] { 1, 2, 3, 4, 5 },
                Enumerable.Repeat((byte)0xAA, 256 * 1024).ToArray(),                       // ~250x RLE (matchOffset == 1)
                Enumerable.Range(0, 65_537).Select(i => (byte)((i % 3) * 71 + 11)).ToArray(), // overlapping period 3
                Enumerable.Range(0, 65_537).Select(i => (byte)((i % 7) * 29 + 5)).ToArray(),  // overlapping period 7
                Enumerable.Range(0, 100_000).Select(_ => (byte)rng.Next(256)).ToArray(),      // incompressible random
                Enumerable.Range(0, 128 * 1024).Select(i => (byte)(i % 257)).ToArray(),       // non-overlapping matches
            };

            foreach (var original in payloads)
            {
                foreach (var level in new[] { LZ4Level.L00_FAST, LZ4Level.L09_HC })
                {
                    var compressed = new byte[LZ4Codec.MaximumOutputSize(original.Length)];
                    int compLen = LZ4Codec.Encode(original, 0, original.Length, compressed, 0, compressed.Length, level);
                    Assert.True(compLen >= 0);

                    Assert.True(Lz4BlockDecoder.TryDecodeExact(compressed, 0, compLen, original.Length, out var decoded));
                    Assert.Equal(original, decoded);

                    // Mismatched declared size must fail cleanly without allocating gigabytes.
                    if (original.Length > 0)
                    {
                        Assert.False(Lz4BlockDecoder.TryDecodeExact(compressed, 0, compLen, original.Length + 1, out _));
                        Assert.False(Lz4BlockDecoder.TryDecodeExact(compressed, 0, compLen, original.Length - 1, out _));
                    }
                }
            }

            // 2) Corrupt tiny input claiming 2 GiB / 4 GiB fails cleanly with tiny allocation.
            byte[] tinyCorrupt = { 0x10, 0x41 }; // valid 1-byte literal block, but declared size is 2 GiB / 4 GiB
            foreach (long declared in new[] { (long)int.MaxValue, 0xFFFF_FFFFL })
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Assert.False(Lz4BlockDecoder.TryDecodeExact(tinyCorrupt, 0, tinyCorrupt.Length, declared, out _));
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(allocated < 128 * 1024, $"Corrupt LZ4 declaring {declared} bytes allocated {allocated:N0} bytes.");
            }

            // 3) Large 10 MiB corrupt input claiming 2 GiB (which a 255x ratio cap would NOT block!) allocates <= initial hint.
            var largeCorrupt = new byte[10 * 1024 * 1024];
            largeCorrupt[0] = 0x10;
            largeCorrupt[1] = 0x41;
            largeCorrupt[2] = 0x00; // invalid matchOffset == 0
            largeCorrupt[3] = 0x00;
            long beforeLarge = GC.GetAllocatedBytesForCurrentThread();
            Assert.False(Lz4BlockDecoder.TryDecodeExact(largeCorrupt, 0, largeCorrupt.Length, int.MaxValue, out _));
            long allocatedLarge = GC.GetAllocatedBytesForCurrentThread() - beforeLarge;
            Assert.True(allocatedLarge < 4L * 1024 * 1024, $"10 MiB corrupt LZ4 declaring 2 GiB allocated {allocatedLarge:N0} bytes.");
        }

        [Fact]
        public void Font_CorruptCharacterRectAndKerningCounts_FailFastWithoutSpinningOrSeekingPast2GiB()
        {
            foreach (int count in new[] { int.MaxValue, 0x0FFF_FFFF, -3 })
            {
                var w = new TestWriter();
                w.AlignedString("FuzzFont");
                w.F32(1f).I32(0).I64(0).F32(12f).I32(0).I64(0); // line spacing, default material, size, texture
                w.I32(32).F32(0).I32(0).I32(0).I32(0);           // ascii start, tracking, spacing, padding, convert case
                w.I32(count);                                     // m_CharacterRects size (corrupt)
                w.I32(0).F32(1f).I32(0);

                var sw = Stopwatch.StartNew();
                var ex = Record.Exception(() => CreateObject(ClassIDType.Font, "2022.3.20f1", w.ToArray()));
                sw.Stop();
                Assert.NotNull(ex);
                AssertControlled(ex!, $"font count {count}");
                Assert.True(sw.ElapsedMilliseconds < 2000, $"Font count {count} took {sw.ElapsedMilliseconds} ms.");
            }
        }

        [Fact]
        public void SpriteAtlas_CorruptRenderDataMapCountAndTruncatedGuid_RejectedBeforeAllocation()
        {
            foreach (int count in new[] { 0x7FFF_FFF0, 0x0100_0000, -5, 1 })
            {
                var w = new TestWriter();
                w.AlignedString("Atlas");
                w.I32(0);           // packed sprites
                w.I32(0);           // packed sprite names
                w.I32(count);       // render data map (corrupt)
                w.Bytes(new byte[8]); // only half a GUID left

                long before = GC.GetAllocatedBytesForCurrentThread();
                var ex = Record.Exception(() => CreateObject(ClassIDType.SpriteAtlas, "2022.3.20f1", w.ToArray()));
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.NotNull(ex);
                AssertControlled(ex!, $"sprite atlas count {count}");
                Assert.True(allocated < StrictAllocationBudget, $"SpriteAtlas count {count} allocated {allocated:N0} bytes.");
            }
        }

        [Fact]
        public void BinaryReaderExtensions_ReadGuid_TruncatedInputThrowsEndOfStream()
        {
            var guid = Guid.NewGuid();
            using var full = new BinaryReader(new MemoryStream(guid.ToByteArray()));
            Assert.Equal(guid, full.ReadGuid());
            using var truncated = new BinaryReader(new MemoryStream(new byte[9]));
            Assert.Throws<EndOfStreamException>(() => truncated.ReadGuid());
        }

        [Fact]
        public void ResourceReader_ResourcePathWithNulCharacter_IsMissingResourceNotArgumentException()
        {
            var sf = LoadSerializedFile(BuildSingleObjectSerializedFile((int)ClassIDType.TextAsset, "2022.3.20f1", 19, SyntheticTextAsset()));
            var resource = new ResourceReader("archive:/CAB-x/CAB-x.res\0S", sf, 0, 64);
            Assert.False(resource.TryValidateAvailableRange());
            Assert.Throws<FileNotFoundException>(() => resource.GetData());
        }

        [Fact]
        public void LegacyShaderSubProgramBlob_HugeDecompressedSize_ThrowsInvalidDataNotOverflow()
        {
            string file = RegressionFile("serialized-file", "crash-OverflowException-4d981b149c14.bin");
            var ex = Record.Exception(() => Dispatch("serialized-file", File.ReadAllBytes(file)));
            if (ex != null)
            {
                AssertControlled(ex, file);
            }
        }

        [Fact]
        public void ShaderProgram_CorruptSubProgramEntryCount_ThrowsEndOfStreamWithoutAllocating()
        {
            var blob = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(0), 0x2000_0000); // 536M entries in a 16-byte stream
            using var reader = new BinaryReader(new MemoryStream(blob, writable: false));

            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<EndOfStreamException>(() => new ShaderProgram(reader, new[] { 2022, 3, 20, 1 }));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 1024 * 1024, $"ShaderProgram corrupt count allocated {allocated:N0} bytes.");
        }

        [Fact]
        public void ShaderConverter_UnknownPropertyTypeAndOversizedLz4Segment_DoNotCrashOrOom()
        {
            foreach (var (target, name) in new[]
            {
                ("assets", "crash-ArgumentOutOfRangeException-00d6734f39ed.bin"),
                ("assets", "outofmemory-OutOfMemoryException-5c794bc6537a.bin"),
                ("assets", "outofmemory-OutOfMemoryException-dcc8cebe8e25.bin"),
                ("serialized-file", "crash-ArgumentOutOfRangeException-2ff9bf21da19.bin"),
            })
            {
                string file = RegressionFile(target, name);
                ReplayOne(target, File.ReadAllBytes(file), file);
            }
        }

        [Fact]
        public void WebFile_OverlappingEntries_ZeroCopySlicesLoadWithoutAmplifyingMemory()
        {
            // Build a ~40 KB UnityWebData1.0 file with 2,000 overlapping/deduplicated entries all pointing at the same
            // 16 KB body slice (~32 MB logical total, ~800x overlap). Zero artificial cap: MUST succeed with O(1) payload RAM!
            const int entryCount = 2000;
            const int payloadSize = 16 * 1024;
            var payload = Enumerable.Range(0, payloadSize).Select(i => (byte)((i * 37 + 13) & 0xFF)).ToArray();
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(Encoding.ASCII.GetBytes("UnityWebData1.0\0"));
            long headLenPos = ms.Position;
            bw.Write(0); // patched below
            int headLength = (int)ms.Position + entryCount * (12 + 1);
            for (int i = 0; i < entryCount; i++)
            {
                bw.Write(headLength);
                bw.Write(payloadSize);
                bw.Write(1);
                bw.Write((byte)'a');
            }
            bw.Write(payload);
            bw.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)headLenPos), headLength);

            // 1) Exposable MemoryStream: direct zero-copy slices survive parent reader disposal.
            WebFile webExposable;
            long beforeExposable = GC.GetAllocatedBytesForCurrentThread();
            using (var reader = new EndianBinaryReader(new MemoryStream(bytes), EndianType.LittleEndian))
            {
                webExposable = new WebFile(reader);
            }
            long allocExposable = GC.GetAllocatedBytesForCurrentThread() - beforeExposable;
            Assert.Equal(entryCount, webExposable.fileList.Length);
            Assert.True(allocExposable < 2L * 1024 * 1024, $"Zero-copy WebFile allocated {allocExposable:N0} bytes for 32 MB overlapping entries.");
            // Independent positions & exact content after parent reader was disposed.
            webExposable.fileList[0].stream.Position = 100;
            Assert.Equal(0, webExposable.fileList[1].stream.Position);
            Assert.Equal(payload[100], webExposable.fileList[0].stream.ReadByte());
            var checkBuf = new byte[payloadSize];
            webExposable.fileList[entryCount - 1].stream.ReadExactly(checkBuf);
            Assert.Equal(payload, checkBuf);
            foreach (var f in webExposable.fileList) f.stream.Dispose();

            // 2) Non-exposable MemoryStream (writable: false): single shared payload buffer, O(1) memory, survives disposal.
            WebFile webNonExposable;
            long beforeNonExposable = GC.GetAllocatedBytesForCurrentThread();
            using (var reader = new EndianBinaryReader(new MemoryStream(bytes, writable: false), EndianType.LittleEndian))
            {
                webNonExposable = new WebFile(reader);
            }
            long allocNonExposable = GC.GetAllocatedBytesForCurrentThread() - beforeNonExposable;
            Assert.Equal(entryCount, webNonExposable.fileList.Length);
            Assert.True(allocNonExposable < 2L * 1024 * 1024, $"Non-exposable WebFile allocated {allocNonExposable:N0} bytes.");
            webNonExposable.fileList[42].stream.ReadExactly(checkBuf);
            Assert.Equal(payload, checkBuf);
            foreach (var f in webNonExposable.fileList) f.stream.Dispose();

            // 3) On-disk FileStream: ref-counted SubStream slices survive FileReader disposal and close OS handle cleanly.
            string tempPath = Path.Combine(Path.GetTempPath(), "as-webfile-overlap-" + Guid.NewGuid().ToString("N") + ".data");
            File.WriteAllBytes(tempPath, bytes);
            try
            {
                WebFile webFileDisk;
                long beforeDisk = GC.GetAllocatedBytesForCurrentThread();
                using (var fs = File.OpenRead(tempPath))
                using (var reader = new FileReader(tempPath, fs))
                {
                    webFileDisk = new WebFile(reader);
                }
                long allocDisk = GC.GetAllocatedBytesForCurrentThread() - beforeDisk;
                Assert.Equal(entryCount, webFileDisk.fileList.Length);
                Assert.True(allocDisk < 2L * 1024 * 1024, $"Disk-backed WebFile allocated {allocDisk:N0} bytes.");
                try
                {
                    webFileDisk.fileList[0].stream.Position = 50;
                    Assert.Equal(0, webFileDisk.fileList[1].stream.Position);
                    Assert.Equal(payload[50], webFileDisk.fileList[0].stream.ReadByte());
                    webFileDisk.fileList[entryCount - 1].stream.ReadExactly(checkBuf);
                    Assert.Equal(payload, checkBuf);
                }
                finally
                {
                    foreach (var f in webFileDisk.fileList) f.stream.Dispose();
                }
            }
            finally
            {
                File.Delete(tempPath);
            }

            // Also verify backslash path normalization on a valid WebFile.
            using var okMs = new MemoryStream();
            using (var okBw = new BinaryWriter(okMs, Encoding.UTF8, leaveOpen: true))
            {
                byte[] name = Encoding.UTF8.GetBytes("dir\\sub\\data.bin");
                okBw.Write(Encoding.ASCII.GetBytes("UnityWebData1.0\0"));
                int okHead = (int)okMs.Position + 4 + 12 + name.Length;
                okBw.Write(okHead);
                okBw.Write(okHead);
                okBw.Write(4);
                okBw.Write(name.Length);
                okBw.Write(name);
                okBw.Write(new byte[] { 1, 2, 3, 4 });
            }
            using var okReader = new EndianBinaryReader(new MemoryStream(okMs.ToArray(), writable: false), EndianType.LittleEndian);
            var web = new WebFile(okReader);
            Assert.Single(web.fileList);
            Assert.Equal("data.bin", web.fileList[0].fileName);
        }

        // =========================================================================================
        // Corpus / reproducer replay and deterministic mutation smoke
        // =========================================================================================

        [Fact]
        public void CommittedRegressionReproducers_ReplayAcrossAllTargets_OnlyControlledOutcomes()
        {
            var files = EnumerateTargetFiles("Regressions").ToList();
            Assert.True(files.Count >= 12, $"Expected the committed fuzz regression reproducers, found {files.Count}.");
            foreach (var (target, path) in files)
            {
                ReplayOne(target, File.ReadAllBytes(path), path);
            }
        }

        [Fact]
        public void SeedCorpus_ReplayAcrossAllTargets_OnlyControlledOutcomes()
        {
            var files = EnumerateTargetFiles("Corpus").ToList();
            Assert.True(files.Count >= 80, $"Expected the committed seed corpus, found {files.Count}.");
            foreach (var target in new[] { "containers", "serialized-file", "typetrees", "assets" })
            {
                Assert.Contains(files, f => f.Target == target);
            }
            int parsed = 0;
            foreach (var (target, path) in files)
            {
                if (ReplayOne(target, File.ReadAllBytes(path), path)) parsed++;
            }
            // Seeds are valid inputs: the overwhelming majority must parse without any exception.
            Assert.True(parsed >= files.Count * 9 / 10, $"Only {parsed}/{files.Count} seeds parsed cleanly.");
        }

        [Theory]
        [InlineData("containers", 0xF022_0001UL)]
        [InlineData("serialized-file", 0xF022_0002UL)]
        [InlineData("typetrees", 0xF022_0003UL)]
        [InlineData("assets", 0xF022_0004UL)]
        public void DeterministicMutationSmoke_FixedSeed_NeverCrashesHangsOrOverAllocates(string target, ulong seed)
        {
            var seeds = EnumerateTargetFiles("Corpus").Where(f => f.Target == target)
                .Select(f => File.ReadAllBytes(f.Path)).Where(b => b.Length <= 64 * 1024).ToList();
            Assert.NotEmpty(seeds);
            var rng = new XorShift(seed);
            var budget = Stopwatch.StartNew();
            int iterations = 0;
            while (iterations < 600 && budget.Elapsed < TimeSpan.FromSeconds(25))
            {
                var parent = seeds[rng.Next(seeds.Count)];
                var mutated = Mutate(parent, rng, protectedPrefix: target is "containers" or "assets" ? 8 : 0);
                ReplayOne(target, mutated, $"{target}#mut{iterations}(seed=0x{seed:X})");
                iterations++;
            }
            Assert.True(iterations >= 100, $"Mutation smoke for {target} only ran {iterations} iterations.");
        }

        // =========================================================================================
        // Dispatcher mirroring tools/AssetStudio.Fuzzing targets
        // =========================================================================================

        private static bool ReplayOne(string target, byte[] data, string label)
        {
            // Per-thread accounting: xUnit runs other test classes in parallel (the dispatcher is single-threaded).
            long before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            Exception? ex = Record.Exception(() => Dispatch(target, data));
            sw.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (ex != null)
            {
                AssertControlled(ex, label);
            }
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"'{label}' took {sw.Elapsed.TotalMilliseconds:N0} ms.");
            long allocationBudget = Math.Max(768L * 1024 * 1024, (long)data.Length * 4096);
            Assert.True(allocated < allocationBudget, $"'{label}' allocated {allocated:N0} bytes for {data.Length:N0} input bytes.");
            return ex == null;
        }

        private static readonly AssetReaderLimits Limits = new()
        {
            MaxBlockDecompressedBytes = 64L * 1024 * 1024,
            MaxBundleTotalDecompressedBytes = 128L * 1024 * 1024,
            MaxCollectionElements = 4_000_000,
            MaxObjectCount = 1_000_000
        };

        private static void Dispatch(string target, byte[] data)
        {
            switch (target)
            {
                case "containers":
                    {
                        using var ms = new MemoryStream(data, writable: false);
                        using var reader = new FileReader("fuzz.bundle", ms);
                        ProcessContainer(reader, data, 0);
                        break;
                    }
                case "serialized-file":
                    WalkSerializedFile(LoadSerializedFile(data), 24);
                    break;
                case "typetrees":
                    DispatchTypeTrees(data);
                    break;
                case "assets":
                    DispatchAssets(data);
                    break;
                default:
                    throw new ArgumentException(target);
            }
        }

        private static void ProcessContainer(FileReader reader, byte[] raw, int depth)
        {
            switch (reader.FileType)
            {
                case FileType.BundleFile:
                    {
                        reader.Position = 0;
                        using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lowMemoryThresholdOverride: null,
                            serializedFilesOnly: false, lazyBlockDecompression: false, limits: Limits);
                        foreach (var file in bundle.fileList.Take(6))
                        {
                            ProcessChild(file.stream, depth + 1);
                        }
                        break;
                    }
                case FileType.WebFile:
                    {
                        reader.Position = 0;
                        var web = new WebFile(reader);
                        foreach (var file in web.fileList.Take(6))
                        {
                            ProcessChild(file.stream, depth + 1);
                        }
                        break;
                    }
                case FileType.GZipFile:
                    using (var inner = ImportHelper.DecompressGZip(reader))
                    {
                        if (depth < 2) ProcessContainer(inner, Array.Empty<byte>(), depth + 1);
                    }
                    break;
                case FileType.BrotliFile:
                    using (var inner = ImportHelper.DecompressBrotli(reader))
                    {
                        if (depth < 2) ProcessContainer(inner, Array.Empty<byte>(), depth + 1);
                    }
                    break;
                case FileType.ZipFile:
                    {
                        string dir = Path.Combine(Path.GetTempPath(), "asfuzz-reg-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(dir);
                        try
                        {
                            string path = Path.Combine(dir, "pkg.asmod");
                            File.WriteAllBytes(path, raw);
                            Controlled(() => ModPatchPackage.InspectPackageSafety(path));
                            Controlled(() => ModPatchPackage.ReadManifest(path));
                        }
                        finally
                        {
                            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
                        }
                        break;
                    }
                case FileType.AssetsFile:
                    {
                        reader.Position = 0;
                        WalkSerializedFile(new SerializedFile(reader, new AssetsManager { LazyLoading = true }), 4);
                        break;
                    }
                default:
                    if (depth == 0 && raw.Length > 0)
                    {
                        Controlled(() =>
                        {
                            using var ms = new MemoryStream(raw, writable: false);
                            using var inner = ImportHelper.DecompressBrotli(new FileReader("fuzz.br", ms));
                        });
                        if (raw.Length >= 13)
                        {
                            Controlled(() =>
                            {
                                using var ms = new MemoryStream(raw, writable: false);
                                using var output = SevenZipHelper.StreamDecompress(ms);
                            });
                        }
                    }
                    break;
            }
        }

        private static void ProcessChild(Stream stream, int depth)
        {
            if (depth > 2) return;
            stream.Position = 0;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            if (bytes.Length == 0) return;
            Controlled(() =>
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var child = new FileReader("child.bin", ms);
                ProcessContainer(child, bytes, depth);
            });
        }

        private static void DispatchTypeTrees(byte[] data)
        {
            if (TpkTypeTreeLoader.HasTpkMagic(data))
            {
                var package = TpkTypeTreeLoader.Load(data, "fuzz.tpk");
                foreach (var info in package.ClassInformation.Take(8))
                {
                    foreach (var version in package.Versions.Take(3))
                    {
                        int[] ver = { version.Major, version.Minor, version.Build, version.TypeNumber };
                        Controlled(() => package.TryBuildTypeTree(info.Id, ver, out _, preferEditor: false));
                    }
                }
                return;
            }
            int first = 0;
            while (first < data.Length && first < 16 && data[first] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or 0xEF or 0xBB or 0xBF) first++;
            if (first < data.Length && data[first] is (byte)'{' or (byte)'[')
            {
                foreach (var entry in JsonTypeTreeSchemaLoader.LoadJson(Encoding.UTF8.GetString(data), "fuzz.json").Take(8))
                {
                    Controlled(() => entry.GetTypeTree());
                }
                return;
            }
            WalkSerializedFile(LoadSerializedFile(data), 16);
        }

        private static void DispatchAssets(byte[] data)
        {
            if (data.Length < 8 || !data.AsSpan(0, 4).SequenceEqual("ASF1"u8))
            {
                Controlled(() => UnityAudioDecoder.TryDecode(data, 0, out _, out _));
                Controlled(() => SmolvDecoder.Decode(data));
                return;
            }
            ushort classId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            int[] platforms = { 19, 13, 9, 38, 31, 20, 33, 2 };
            int platform = platforms[data[6] % platforms.Length];
            int versionLength = Math.Min(data[7], data.Length - 8);
            string unityVersion = Encoding.ASCII.GetString(data, 8, versionLength);
            var payload = data.AsSpan(8 + versionLength).ToArray();
            switch (classId)
            {
                case 0xFF01:
                    Controlled(() => UnityAudioDecoder.DetectFsb5Codec(payload));
                    Controlled(() => UnityAudioDecoder.TryDecode(payload, 0, out _, out _));
                    return;
                case 0xFF02:
                    Controlled(() => SmolvDecoder.Decode(payload));
                    return;
                case 0xFF03:
                    {
                        string path = Path.Combine(Path.GetTempPath(), "asfuzz-meta-" + Guid.NewGuid().ToString("N") + ".dat");
                        File.WriteAllBytes(path, payload);
                        try { Controlled(() => new Il2CppMetadataReader().InspectMetadata(path)); }
                        finally { File.Delete(path); }
                        return;
                    }
                case 0xFF04:
                    Controlled(() => SpirVShaderConverter.Convert(payload));
                    return;
                case 0xFF05:
                    Controlled(() => TextAssetBinaryFormatDetector.Detect(payload, "fuzz.bytes", null, inspectArchiveEntries: true));
                    return;
                case >= 0xFF00:
                    return;
            }
            var sf = LoadSerializedFile(BuildSingleObjectSerializedFile(classId, unityVersion, platform, payload));
            foreach (var info in sf.m_Objects)
            {
                var objectReader = new ObjectReader(sf.reader, sf, info);
                objectReader.Reset();
                DeepProcess(AssetsManager.CreateObjectFromReader(objectReader));
            }
        }

        private static void WalkSerializedFile(SerializedFile sf, int maxObjects)
        {
            Controlled(() => sf.GetCapabilityReport());
            foreach (var info in sf.m_Objects.Take(maxObjects))
            {
                var objectReader = new ObjectReader(sf.reader, sf, info);
                Object? obj = null;
                Controlled(() =>
                {
                    objectReader.Reset();
                    obj = AssetsManager.CreateObjectFromReader(objectReader);
                });
                if (obj != null)
                {
                    DeepProcess(obj);
                }
                var tree = info.serializedType?.m_Type;
                if (tree?.m_Nodes is { Count: > 0 })
                {
                    Controlled(() => { objectReader.Reset(); TypeTreeHelper.ReadType(tree, objectReader, Limits); });
                    Controlled(() => { objectReader.Reset(); TypeTreeHelper.ReadTypeString(tree, objectReader, Limits); });
                    Controlled(() => TypeTreeSchemaDiff.Flatten(tree));
                }
            }
        }

        private static void DeepProcess(Object obj)
        {
            switch (obj)
            {
                case Texture2D texture when texture.m_Width > 0 && texture.m_Height > 0 && (long)texture.m_Width * texture.m_Height <= 2048L * 2048:
                    Controlled(() => new Texture2DConverter(texture).DecodeTexture2D(new byte[(long)texture.m_Width * texture.m_Height * 4]));
                    break;
                case Mesh mesh:
                    Controlled(() => mesh.EnsureProcessed());
                    break;
                case AudioClip clip when clip.m_AudioData != null:
                    Controlled(() =>
                    {
                        if (!clip.m_AudioData.TryValidateAvailableRange()) return;
                        var bytes = clip.m_AudioData.GetData();
                        if (bytes.Length is > 0 and <= 8 * 1024 * 1024) UnityAudioDecoder.TryDecode(bytes, 0, out _, out _);
                    });
                    break;
                case Shader shader:
                    Controlled(() => shader.ConvertPreview(64 * 1024));
                    break;
            }
        }

        /// <summary>Same controlled-exception policy as the harness (tools/AssetStudio.Fuzzing/Engine/Outcome.cs).</summary>
        private static bool IsControlled(Exception ex)
        {
            while (ex is AggregateException { InnerExceptions.Count: 1 } agg) ex = agg.InnerExceptions[0];
            return ex switch
            {
                InvalidDataException or IOException or FormatException or NotSupportedException => true,
                JsonException or MemoryPressureException or OperationCanceledException => true,
                OverflowException oe => oe.TargetSite?.DeclaringType?.FullName is "AssetStudio.BinaryReaderExtensions" or "AssetStudio.EndianSpanReader"
                                        && oe.Message.StartsWith("Invalid array length", StringComparison.Ordinal),
                _ => false
            };
        }

        private static void Controlled(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (IsControlled(ex))
            {
            }
        }

        private static void AssertControlled(Exception ex, string context) =>
            Assert.True(IsControlled(ex), $"Uncontrolled exception for '{context}': {ex}");

        // =========================================================================================
        // Helpers
        // =========================================================================================

        private static string FuzzingRoot() =>
            Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "tools", "AssetStudio.Fuzzing");

        private static string RegressionFile(string target, string name)
        {
            string path = Path.Combine(FuzzingRoot(), "Regressions", target, name);
            Assert.True(File.Exists(path), $"Missing committed reproducer {path}");
            return path;
        }

        private static IEnumerable<(string Target, string Path)> EnumerateTargetFiles(string folder)
        {
            string root = Path.Combine(FuzzingRoot(), folder);
            foreach (var target in new[] { "containers", "serialized-file", "typetrees", "assets" })
            {
                string dir = Path.Combine(root, target);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.bin").OrderBy(f => f, StringComparer.Ordinal))
                {
                    yield return (target, file);
                }
            }
        }

        private static SerializedFile LoadSerializedFile(byte[] data)
        {
            var ms = new MemoryStream(data, writable: false);
            var reader = new FileReader("fuzz.assets", ms);
            reader.Position = 0;
            return new SerializedFile(reader, new AssetsManager { LazyLoading = true });
        }

        private static Object CreateObject(ClassIDType classId, string unityVersion, byte[] payload)
        {
            var sf = LoadSerializedFile(BuildSingleObjectSerializedFile((int)classId, unityVersion, 19, payload));
            var objectReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
            objectReader.Reset();
            return AssetsManager.CreateObjectFromReader(objectReader);
        }

        private static byte[] SyntheticTextAsset()
        {
            var w = new TestWriter();
            w.AlignedString("Doc").AlignedString("text");
            return w.ToArray();
        }

        /// <summary>Format 22 SerializedFile without TypeTrees holding one object of the given class.</summary>
        private static byte[] BuildSingleObjectSerializedFile(int classId, string unityVersion, int platform, byte[] payload)
        {
            const int headerSize = 48;
            var ms = new MemoryStream();
            var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write(platform);
            bw.Write(false);            // no TypeTrees
            bw.Write(1);                // type count
            bw.Write(classId);
            bw.Write(false);            // stripped
            bw.Write((short)-1);        // script type index
            if (classId == 114) bw.Write(new byte[16]);
            bw.Write(new byte[16]);     // old type hash
            bw.Write(1);                // object count
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            bw.Write(1L);               // path id
            bw.Write(0L);               // byte start
            bw.Write((uint)payload.Length);
            bw.Write(0);                // type index
            bw.Write(0);                // script types
            bw.Write(0);                // externals
            bw.Write(0);                // ref types
            bw.Write((byte)0);          // user information
            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;
            bw.Write(payload);
            bw.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static byte[] BuildSmolvHeader(int declaredDecodedSize, int bodyLength)
        {
            var bytes = new byte[24 + bodyLength];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, SmolvDecoder.SmolHeaderMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0x0001_0300);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 16);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), declaredDecodedSize);
            return bytes;
        }

        private static byte[] BuildValidMinimalSmolv()
        {
            // Valid SMOL-V module:
            //   1) OpCapability (op=17, len=2 -> encLen=1, packed = (1<<4) | ((17&0xFFF0)<<4) | (17&0xF) = 0x111) + varint 1 (Shader)
            //   2) OpMemoryModel (remapped with TypePointer: encoded op=32 -> RemapOp? No: OpMemoryModel=14 <-> TypePointer=32,
            //      len=3 -> encLen=2, packed = (2<<4) | ((32&0xFFF0)<<4) | (32&0xF) = 0x220) + varint 0 (Logical) + varint 1 (GLSL450)
            //   3) OpVectorShuffleCompact (op=13, len=9 -> DecodeLen adds 1+4=5 so encLen=4, packed = (4<<4) | 13 = 0x4D):
            //      type=varint(2), result=zigzag(3)=6, rel1=varint(1), rel2=varint(1), compact swizzle byte 0x1B (0,1,2,3 -> 4 words!)
            // Total decoded SPIR-V size = 20 (header) + 2*4 + 3*4 + 9*4 = 76 bytes.
            static void WriteVarint(MemoryStream s, uint v)
            {
                while (v >= 128)
                {
                    s.WriteByte((byte)((v & 127) | 128));
                    v >>= 7;
                }
                s.WriteByte((byte)v);
            }

            using var body = new MemoryStream();
            // OpCapability (17), len=2 (OpVarRest=true): 2 words
            WriteVarint(body, ((1u & 0xF) << 4) | ((17u & 0xFFF0u) << 4) | (17u & 0xFu));
            WriteVarint(body, 1u);
            // OpMemoryModel (14 -> remapped to 32), len=3 (OpVarRest=true): 3 words
            WriteVarint(body, ((2u & 0xF) << 4) | ((32u & 0xFFF0u) << 4) | (32u & 0xFu));
            WriteVarint(body, 0u);
            WriteVarint(body, 1u);
            // VectorShuffleCompact (13), len=9 (DecodeLen: len+1+4=9 -> encLen=4): 9 words
            WriteVarint(body, ((4u & 0xF) << 4) | 13u);
            WriteVarint(body, 2u);  // type id
            WriteVarint(body, 6u);  // result delta (+3 zigzag)
            WriteVarint(body, 1u);  // vec1 relative to result
            WriteVarint(body, 1u);  // vec2 relative to result
            body.WriteByte(0x1B);   // 4 swizzle indices packed into 1 byte -> 16 output bytes

            byte[] bodyBytes = body.ToArray();
            byte[] full = BuildSmolvHeader(declaredDecodedSize: 20 + (2 + 3 + 9) * 4, bodyLength: bodyBytes.Length);
            bodyBytes.CopyTo(full, 24);
            return full;
        }

        /// <summary>Unity SPIR-V program blob: requirements + 5 (offset, size) snippet entries + snippet data.</summary>
        private static byte[] BuildSpirVProgram(byte[] snippetPayload)
        {
            int dataOffset = 4 + 5 * 8;
            var bytes = new byte[dataOffset + snippetPayload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), dataOffset);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), snippetPayload.Length);
            snippetPayload.CopyTo(bytes, dataOffset);
            return bytes;
        }

        private static byte[] Mutate(byte[] seed, XorShift rng, int protectedPrefix)
        {
            var b = new List<byte>(seed);
            int ops = 1 + rng.Next(4);
            for (int op = 0; op < ops && b.Count > 0; op++)
            {
                int lo = b.Count > protectedPrefix + 1 && rng.Next(10) < 8 ? protectedPrefix : 0;
                int pos = lo + rng.Next(Math.Max(1, b.Count - lo));
                switch (rng.Next(7))
                {
                    case 0: b[pos] ^= (byte)(1 << rng.Next(8)); break;
                    case 1: b[pos] = (byte)rng.Next(256); break;
                    case 2:
                        if (pos + 4 <= b.Count)
                        {
                            int[] interesting = { -1, 0, 1, 0x7FFF_FFFF, int.MinValue, 0x4000_0000, 0xFFFF, 255 };
                            int v = interesting[rng.Next(interesting.Length)];
                            bool be = rng.Next(2) == 0;
                            for (int i = 0; i < 4; i++) b[pos + i] = (byte)(be ? v >> (24 - 8 * i) : v >> (8 * i));
                        }
                        break;
                    case 3: b.RemoveRange(pos, Math.Min(b.Count - pos, 1 + rng.Next(16))); break;
                    case 4: b.InsertRange(pos, b.GetRange(pos, Math.Min(b.Count - pos, 1 + rng.Next(32)))); break;
                    case 5: if (pos + 4 <= b.Count) b.Reverse(pos - pos % 4 < lo ? pos : pos - pos % 4, 4); break;
                    default: b.RemoveRange(Math.Max(lo, pos), b.Count - Math.Max(lo, pos)); break;
                }
            }
            return b.ToArray();
        }

        private sealed class XorShift
        {
            private ulong state;
            public XorShift(ulong seed) => state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
            public int Next(int max)
            {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                return max <= 1 ? 0 : (int)(state % (ulong)max);
            }
        }

        private sealed class TestWriter
        {
            private readonly MemoryStream ms = new();
            private readonly BinaryWriter bw;
            public TestWriter() => bw = new BinaryWriter(ms);
            public TestWriter I32(int v) { bw.Write(v); return this; }
            public TestWriter I64(long v) { bw.Write(v); return this; }
            public TestWriter F32(float v) { bw.Write(v); return this; }
            public TestWriter Bytes(byte[] v) { bw.Write(v); return this; }
            public TestWriter AlignedString(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                bw.Write(bytes.Length);
                bw.Write(bytes);
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                return this;
            }
            public byte[] ToArray() { bw.Flush(); return ms.ToArray(); }
        }
    }
}
