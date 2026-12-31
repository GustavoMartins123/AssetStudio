#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Editing;
using SkiaSharp;
using Texture2DDecoder;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed partial class PerformanceBaselineProfilingTests
{
    private enum GpuMatrixBackendKind
    {
        Direct3D11,
        Direct3D11Warp,
        VulkanHardware,
        OpenGlHardware,
        OpenGlSoftware,
        VulkanSoftware,
        SkiaCpu
    }

    private static void MeasureThroughputBenchmarks(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        int ioBytes = config.IsFull ? 64 * 1024 * 1024 : 8 * 1024 * 1024;
        string ioFile = Path.Combine(workRoot, "seq_io_payload.bin");
        byte[] chunk = new byte[128 * 1024];
        FillCompressibleDeterministicBlock(chunk, seed: 7);

        try
        {
            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "disk_io_sequential_write",
                category: "DiskIO",
                operation: "Sequential write (buffered OS cache)",
                codecOrFormat: "FileStream(128KiB)",
                mode: "SequentialBuffered",
                payloadBytes: ioBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    using var fs = new FileStream(ioFile, FileMode.Create, FileAccess.Write, FileShare.None, chunk.Length, FileOptions.SequentialScan);
                    int rem = ioBytes;
                    while (rem > 0)
                    {
                        int n = Math.Min(chunk.Length, rem);
                        fs.Write(chunk, 0, n);
                        rem -= n;
                    }
                    fs.Flush(flushToDisk: false);
                    return (new FileInfo(ioFile).Length == ioBytes, $"wrote={ioBytes}, flushToDisk=false");
                }));

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "disk_io_sequential_write_through",
                category: "DiskIO",
                operation: "Sequential write (WriteThrough + flush)",
                codecOrFormat: "FileStream(128KiB)",
                mode: "WriteThroughFlush",
                payloadBytes: ioBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    using var fs = new FileStream(ioFile, FileMode.Create, FileAccess.Write, FileShare.None, chunk.Length, FileOptions.WriteThrough | FileOptions.SequentialScan);
                    int rem = ioBytes;
                    while (rem > 0)
                    {
                        int n = Math.Min(chunk.Length, rem);
                        fs.Write(chunk, 0, n);
                        rem -= n;
                    }
                    fs.Flush(flushToDisk: true);
                    return (new FileInfo(ioFile).Length == ioBytes, $"wrote={ioBytes}, writeThrough=true, flushToDisk=true");
                }));

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "disk_io_sequential_read",
                category: "DiskIO",
                operation: "Sequential read (OS-cached scan)",
                codecOrFormat: "FileStream(128KiB)",
                mode: "SequentialScan",
                payloadBytes: ioBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    using var fs = new FileStream(ioFile, FileMode.Open, FileAccess.Read, FileShare.Read, chunk.Length, FileOptions.SequentialScan);
                    byte[] readBuf = new byte[chunk.Length];
                    long total = 0;
                    int read;
                    while ((read = fs.Read(readBuf, 0, readBuf.Length)) > 0)
                    {
                        total += read;
                    }
                    return (total == ioBytes, $"read={total}, osCached=true");
                }));

            const int readerOps = 200;
            const int sliceBytes = 64 * 1024;
            long readerPayload = readerOps * sliceBytes;
            using var resReaderBase = new FileReader(ioFile);
            var readers = new ResourceReader[readerOps];
            for (int i = 0; i < readerOps; i++)
            {
                long offset = ((long)i * sliceBytes) % Math.Max(sliceBytes, ioBytes - sliceBytes);
                readers[i] = new ResourceReader(resReaderBase, offset, sliceBytes);
            }

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "resource_reader_pooled",
                category: "DiskIO",
                operation: "GetDataPooled (200 x 64 KiB)",
                codecOrFormat: "PooledByteBuffer",
                mode: "Pooled",
                payloadBytes: readerPayload,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    long readSum = 0;
                    for (int i = 0; i < readers.Length; i++)
                    {
                        using var buf = readers[i].GetDataPooled();
                        readSum += buf.Length;
                    }
                    return (readSum == readerPayload, $"bytes={readSum}");
                }));

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "resource_reader_unpooled",
                category: "DiskIO",
                operation: "GetData (200 x 64 KiB)",
                codecOrFormat: "byte[]",
                mode: "Unpooled",
                payloadBytes: readerPayload,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    long readSum = 0;
                    for (int i = 0; i < readers.Length; i++)
                    {
                        byte[] arr = readers[i].GetData();
                        readSum += arr.Length;
                    }
                    return (readSum == readerPayload, $"bytes={readSum}");
                }));
        }
        finally
        {
            TryDeleteFile(ioFile);
        }

        MeasureDecompressionMatrix(report, workRoot, config);
        MeasureCrossBundleLruAndHandlePool(report, workRoot, config);

        int texDim = config.IsFull ? 2048 : 512;
        RunNativeTextureDecodeSuite(texDim, config.Warmup, config.Iterations, report.Throughputs, out bool texOk, out string texNote);
        if (!texOk)
        {
            report.Throughputs.Add(new ThroughputBaselineRecord
            {
                BenchmarkId = "texture_decode_suite_error",
                Category = "TextureDecode",
                Operation = "Native Texture2DDecoder suite",
                CodecOrFormat = "All",
                Mode = "Native",
                PayloadBytes = 0,
                Iterations = 0,
                PrimarySource = MeasurementSource.RuntimeMeasured,
                IntegrityPassed = false,
                Notes = texNote
            });
        }
    }

    private static void MeasureDecompressionMatrix(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        int bundlePayloadBytes = config.IsFull ? 64 * 1024 * 1024 : 8 * 1024 * 1024;
        const int blockSize = 128 * 1024;
        var codecs = new[]
        {
            UnityFsCompressionMode.None,
            UnityFsCompressionMode.Lz4,
            UnityFsCompressionMode.Lz4HC,
            UnityFsCompressionMode.Zstd,
            UnityFsCompressionMode.Lzma
        };

        foreach (var codec in codecs)
        {
            string bundlePath = Path.Combine(workRoot, $"decomp_{codec}.bundle");
            string expectedSha = WriteSyntheticMultiBlockUnityFs(bundlePath, bundlePayloadBytes, blockSize, codec, "CAB-payload");
            string codecLabel = codec.ToString();
            try
            {
                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: $"decomp_{codecLabel.ToLowerInvariant()}_eager_parallel",
                    category: "Decompression",
                    operation: "UnityFS multi-block decode",
                    codecOrFormat: codecLabel,
                    mode: "EagerParallel",
                    payloadBytes: bundlePayloadBytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        using var fr = new FileReader(bundlePath);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: true, lazyBlockDecompression: false);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        return (sha == expectedSha, $"parallel={bundle.UsedParallelDecompression}, blocks={bundle.StorageBlocks.Count}");
                    }));

                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: $"decomp_{codecLabel.ToLowerInvariant()}_eager_seq",
                    category: "Decompression",
                    operation: "UnityFS multi-block decode",
                    codecOrFormat: codecLabel,
                    mode: "EagerSequential",
                    payloadBytes: bundlePayloadBytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        using var fr = new FileReader(bundlePath);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: false);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        return (sha == expectedSha, $"parallel={bundle.UsedParallelDecompression}, blocks={bundle.StorageBlocks.Count}");
                    }));

                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: $"decomp_{codecLabel.ToLowerInvariant()}_lazy_stream",
                    category: "Decompression",
                    operation: "UnityFsBlockStream sequential read",
                    codecOrFormat: codecLabel,
                    mode: "LazyStream",
                    payloadBytes: bundlePayloadBytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        using var fr = new FileReader(bundlePath);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        return (sha == expectedSha, $"lazy={bundle.UsedLazyBlockDecompression}, blocks={bundle.StorageBlocks.Count}");
                    }));
            }
            finally
            {
                TryDeleteFile(bundlePath);
            }
        }
    }

    private static void MeasureCrossBundleLruAndHandlePool(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        int thrashBundles = config.IsFull ? 24 : 8;
        int thrashBytesEach = config.IsFull ? 4 * 1024 * 1024 : 1 * 1024 * 1024;
        long thrashTotal = (long)thrashBundles * thrashBytesEach;
        string thrashDir = Path.Combine(workRoot, "lru_thrash");
        Directory.CreateDirectory(thrashDir);
        var thrashPaths = new string[thrashBundles];

        try
        {
            for (int i = 0; i < thrashBundles; i++)
            {
                thrashPaths[i] = Path.Combine(thrashDir, $"thrash_{i:D2}.bundle");
                WriteSyntheticMultiBlockUnityFs(thrashPaths[i], thrashBytesEach, 128 * 1024, UnityFsCompressionMode.Lz4, $"CAB-thrash-{i:D2}");
            }

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "decomp_cross_bundle_lru_thrash",
                category: "Decompression",
                operation: $"Cross-bundle lazy read ({thrashBundles}x{thrashBytesEach / (1024 * 1024)}MiB)",
                codecOrFormat: "LZ4",
                mode: "CrossBundleLru",
                payloadBytes: thrashTotal,
                pixelCount: null,
                warmup: 0,
                iterations: 1,
                run: () =>
                {
                    var opened = new BundleFile[thrashBundles];
                    var readers = new FileReader[thrashBundles];
                    try
                    {
                        byte[] scratch = new byte[128 * 1024];
                        long totalRead = 0;
                        long maxGlobalCached = 0;
                        for (int i = 0; i < thrashBundles; i++)
                        {
                            readers[i] = new FileReader(thrashPaths[i]);
                            opened[i] = new BundleFile(readers[i], null, allowParallelDecompression: false, lazyBlockDecompression: true);
                        }

                        for (int i = 0; i < thrashBundles; i++)
                        {
                            var stream = opened[i].fileList[0].stream;
                            stream.Position = 0;
                            int read;
                            while ((read = stream.Read(scratch, 0, scratch.Length)) > 0)
                            {
                                totalRead += read;
                            }
                            maxGlobalCached = Math.Max(maxGlobalCached, UnityFsBlockStream.GlobalCachedBytes);
                        }

                        return (totalRead == thrashTotal, $"read={totalRead}, maxGlobalCached={maxGlobalCached}, cap={UnityFsBlockStream.GlobalMaxCachedBytes}");
                    }
                    finally
                    {
                        for (int i = 0; i < thrashBundles; i++)
                        {
                            opened[i]?.Dispose();
                            readers[i]?.Dispose();
                        }
                    }
                }));
        }
        finally
        {
            TryDeleteDirectory(thrashDir);
        }

        int fanOutCount = config.IsFull ? 300 : 40;
        string fanOutDir = Path.Combine(workRoot, "handle_fanout");
        Directory.CreateDirectory(fanOutDir);
        var fanPaths = new string[fanOutCount];
        try
        {
            for (int i = 0; i < fanOutCount; i++)
            {
                fanPaths[i] = Path.Combine(fanOutDir, $"fan_{i:D3}.bundle");
                WriteSyntheticMultiBlockUnityFs(fanPaths[i], 64 * 1024, 64 * 1024, UnityFsCompressionMode.Lz4, $"CAB-fan-{i:D3}");
            }

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "handle_pool_fanout_lazy",
                category: "Decompression",
                operation: $"Lazy handle-pool fan-out ({fanOutCount} bundles)",
                codecOrFormat: "LZ4",
                mode: "HandlePool",
                payloadBytes: fanOutCount * 4096L,
                pixelCount: null,
                warmup: 0,
                iterations: 1,
                run: () =>
                {
                    var opened = new BundleFile[fanOutCount];
                    var readers = new FileReader[fanOutCount];
                    try
                    {
                        byte[] probe = new byte[4096];
                        int maxOpenHandles = 0;
                        long readSum = 0;
                        for (int i = 0; i < fanOutCount; i++)
                        {
                            readers[i] = new FileReader(fanPaths[i]);
                            opened[i] = new BundleFile(readers[i], null, allowParallelDecompression: false, lazyBlockDecompression: true);
                        }
                        for (int i = 0; i < fanOutCount; i++)
                        {
                            var stream = opened[i].fileList[0].stream;
                            stream.Position = 0;
                            readSum += stream.Read(probe, 0, probe.Length);
                            maxOpenHandles = Math.Max(maxOpenHandles, BundleFile.ActivePooledFileHandleCount);
                        }
                        return (readSum == fanOutCount * 4096L, $"maxOpenHandles={maxOpenHandles}, cap={BundleFile.MaxPooledLazyFileHandles}");
                    }
                    finally
                    {
                        for (int i = 0; i < fanOutCount; i++)
                        {
                            opened[i]?.Dispose();
                            readers[i]?.Dispose();
                        }
                    }
                }));
        }
        finally
        {
            TryDeleteDirectory(fanOutDir);
        }
    }

    private static void RunNativeTextureDecodeSuite(
        int dim,
        int warmup,
        int iterations,
        List<ThroughputBaselineRecord>? throughputs,
        out bool allPassed,
        out string failureDetails)
    {
        allPassed = true;
        failureDetails = string.Empty;
        long pixels = (long)dim * dim;
        int rgbaBytes = checked((int)(pixels * 4L));
        byte[] output = new byte[rgbaBytes];

        var specs = new (string Id, string Format, bool RequireVariedOutput, Func<byte[]> BuildInput, Func<byte[], int, int, byte[], bool> Decode)[]
        {
            ("tex_bc1", "BC1", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 8, [0x1F, 0xF8, 0xE0, 0x07, 0x55, 0xAA, 0x55, 0xAA]), TextureDecoder.DecodeDXT1),
            ("tex_bc3", "BC3", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 16, [0xFF, 0x80, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x1F, 0xF8, 0xE0, 0x07, 0x55, 0xAA, 0x55, 0xAA]), TextureDecoder.DecodeDXT5),
            ("tex_bc5", "BC5", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 16, [0xF0, 0x40, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0xE0, 0x20, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC]), TextureDecoder.DecodeBC5),
            ("tex_bc6h", "BC6H", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 16, [0x03, 0x7C, 0x3E, 0x1F, 0xE0, 0x07, 0x55, 0xAA, 0x33, 0xCC, 0x66, 0x99, 0x11, 0xEE, 0x22, 0xDD]), TextureDecoder.DecodeBC6),
            ("tex_bc7", "BC7", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 16, [0x40, 0xFF, 0x80, 0x40, 0xFF, 0xC0, 0x60, 0x20, 0xFF, 0x55, 0xAA, 0x55, 0xAA, 0x33, 0xCC, 0x33]), TextureDecoder.DecodeBC7),
            ("tex_etc2a8", "ETC2A8", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 16, [0xC8, 0xF3, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x88, 0x44, 0xCC, 0x02, 0xFF, 0x00, 0xAA, 0x55]), TextureDecoder.DecodeETC2A8),
            ("tex_astc_4x4", "ASTC_4x4", true, () => BuildNonVoidAstcBlocks(dim, dim, 4, 4, seed: 11), (d, w, h, o) => TextureDecoder.DecodeASTC(d, w, h, 4, 4, o)),
            ("tex_astc_6x6", "ASTC_6x6", true, () => BuildNonVoidAstcBlocks(dim, dim, 6, 6, seed: 23), (d, w, h, o) => TextureDecoder.DecodeASTC(d, w, h, 6, 6, o)),
            ("tex_astc_8x8", "ASTC_8x8", true, () => BuildNonVoidAstcBlocks(dim, dim, 8, 8, seed: 37), (d, w, h, o) => TextureDecoder.DecodeASTC(d, w, h, 8, 8, o)),
            ("tex_pvrtc_4bpp", "PVRTC_4bpp", false, () => BuildRepeatedPattern(((dim + 3) / 4) * ((dim + 3) / 4) * 8, [0xAA, 0x55, 0xAA, 0x55, 0xFE, 0x7F, 0xFF, 0xFF]), (d, w, h, o) => TextureDecoder.DecodePVRTC(d, w, h, o, is2bpp: false))
        };

        foreach (var spec in specs)
        {
            byte[] encoded = spec.BuildInput();
            Array.Clear(output, 0, output.Length);
            var record = MeasureThroughput(
                benchmarkId: spec.Id,
                category: "TextureDecode",
                operation: $"Texture2DDecoder {dim}x{dim}",
                codecOrFormat: spec.Format,
                mode: "Native",
                payloadBytes: rgbaBytes,
                pixelCount: pixels,
                warmup: warmup,
                iterations: iterations,
                run: () =>
                {
                    bool ok = spec.Decode(encoded, dim, dim, output);
                    bool nonZero = output.AsSpan().IndexOfAnyExcept((byte)0) >= 0;
                    if (!spec.RequireVariedOutput)
                    {
                        return (ok && nonZero, $"ok={ok}, nonZero={nonZero}");
                    }

                    int distinct = CountDistinctBytesSampled(output, maxDistinctNeeded: 4);
                    bool isErrorMagenta = IsAllConstantRgba(output, 255, 0, 255, 255) || IsAllConstantRgba(output, 255, 0, 255, 255, bgraOrder: true);
                    bool varied = distinct > 1 && !isErrorMagenta;
                    return (ok && nonZero && varied, $"ok={ok}, nonZero={nonZero}, distinctBytes>={distinct}, errorMagenta={isErrorMagenta}, nonVoidExtentAstc=true");
                });

            if (!record.IntegrityPassed)
            {
                allPassed = false;
                failureDetails = $"{spec.Format}: {record.Notes}";
            }

            throughputs?.Add(record);
        }
    }

    private static byte[] BuildRepeatedPattern(int length, byte[] pattern)
    {
        byte[] encoded = new byte[length];
        for (int i = 0; i < encoded.Length; i++)
        {
            encoded[i] = pattern[i % pattern.Length];
        }
        return encoded;
    }

    private static int CountDistinctBytesSampled(byte[] data, int maxDistinctNeeded)
    {
        Span<bool> seen = stackalloc bool[256];
        int distinct = 0;
        for (int i = 0; i < data.Length; i++)
        {
            byte v = data[i];
            if (!seen[v])
            {
                seen[v] = true;
                distinct++;
                if (distinct >= maxDistinctNeeded)
                {
                    return distinct;
                }
            }
        }
        return distinct;
    }

    private static bool IsAllConstantRgba(byte[] data, byte r, byte g, byte b, byte a, bool bgraOrder = false)
    {
        byte c0 = bgraOrder ? b : r;
        byte c1 = g;
        byte c2 = bgraOrder ? r : b;
        byte c3 = a;
        for (int i = 0; i + 3 < data.Length; i += 4)
        {
            if (data[i] != c0 || data[i + 1] != c1 || data[i + 2] != c2 || data[i + 3] != c3)
            {
                return false;
            }
        }
        return data.Length >= 4;
    }

    // Generates valid non-void-extent 2-partition ASTC LDR RGB direct blocks with a 4x4 weight grid
    // (2-bit integer weights = 32 bits, 2 partitions with cem_base=0 and CEM=8 LDR RGB direct = 12 values x 5 bits).
    // On 6x6 and 8x8 footprints this also exercises bilinear weight-grid interpolation.
    private static byte[] BuildNonVoidAstcBlocks(int width, int height, int bw, int bh, int seed)
    {
        int blocksX = (width + bw - 1) / bw;
        int blocksY = (height + bh - 1) / bh;
        int totalBlocks = blocksX * blocksY;
        byte[] data = new byte[totalBlocks * 16];
        var rng = new Random(seed ^ (bw * 97) ^ (bh * 31));
        Span<byte> block = stackalloc byte[16];

        for (int b = 0; b < totalBlocks; b++)
        {
            block.Clear();
            // buf[0..1] low 11 bits: block mode = 4x4 weight grid, weight_range=4 (2-bit), dual_plane=0.
            // (buf[0] & 3)=2, (buf[0] & 0x0C)=0, bit4=0, (buf[0]>>5 & 3)=2 (h=4), bit7=0, buf[1] bit0=0 (w=4).
            block[0] = 0x42;
            // buf[1] bits 3..4 = 01 (part_num=2), bits 5..7 = low 3 bits of 10-bit partition seed.
            int partitionSeed = rng.Next(0, 1024);
            block[1] = (byte)(0x08 | ((partitionSeed & 0x7) << 5));
            // buf[2] bits 0..6 = upper 7 bits of partition seed; bit 7 = low bit of cem_base (0).
            block[2] = (byte)((partitionSeed >> 3) & 0x7F);
            // buf[3] bit 0 = high bit of cem_base (0); bits 1..4 = CEM 8 (LDR RGB direct); bits 5..7 = endpoint bits.
            block[3] = (byte)((8 << 1) | ((rng.Next(0, 8) & 0x7) << 5));
            // Remaining endpoint bits (bits 32..95) and 32-bit weight grid (bits 96..127, reversed from MSB).
            for (int byteIdx = 4; byteIdx < 16; byteIdx++)
            {
                block[byteIdx] = (byte)rng.Next(0, 256);
            }
            // Guarantee non-uniform weights across the 4x4 weight grid so pixels interpolate distinctly.
            block[12] = (byte)(0x1B ^ (b & 0x3C));
            block[13] = (byte)(0xE4 ^ ((b * 7) & 0xFF));
            block[14] = (byte)(0x39 ^ ((b * 13) & 0xFF));
            block[15] = (byte)(0xC6 ^ ((b * 29) & 0xFF));

            block.CopyTo(data.AsSpan(b * 16, 16));
        }
        return data;
    }

    private static ThroughputBaselineRecord MeasureThroughput(
        string benchmarkId,
        string category,
        string operation,
        string codecOrFormat,
        string mode,
        long payloadBytes,
        long? pixelCount,
        int warmup,
        int iterations,
        Func<(bool Ok, string Notes)> run)
    {
        var wallSamples = new List<double>(iterations);
        var cpuSamples = new List<double>(iterations);
        var allocSamples = new List<long>(iterations);
        bool allOk = true;
        string lastNotes = string.Empty;

        RuntimeGcAndCpuSnapshot before = PerformanceBaselineTelemetry.EmptySnapshot;
        using var proc = Process.GetCurrentProcess();

        for (int round = 0; round < warmup + iterations; round++)
        {
            if (round == warmup)
            {
                before = PerformanceBaselineTelemetry.CaptureSnapshot();
            }

            proc.Refresh();
            double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
            long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var (ok, notes) = run();
            sw.Stop();
            long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            proc.Refresh();
            double cpu1 = proc.TotalProcessorTime.TotalMilliseconds;

            if (!ok) allOk = false;
            lastNotes = notes;

            if (round >= warmup)
            {
                wallSamples.Add(sw.Elapsed.TotalMilliseconds);
                cpuSamples.Add(Math.Max(0.0, cpu1 - cpu0));
                allocSamples.Add(Math.Max(0L, alloc1 - alloc0));
            }
        }

        var after = PerformanceBaselineTelemetry.CaptureSnapshot();
        var wallSummary = StatisticalSummary.Compute(wallSamples, "ms", MeasurementSource.RuntimeMeasured);
        var cpuSummary = StatisticalSummary.Compute(cpuSamples, "ms", MeasurementSource.RuntimeMeasured);
        var allocSummary = StatisticalSummary.Compute(allocSamples.Select(static x => (double)x).ToArray(), "bytes", MeasurementSource.RuntimeMeasured);

        int genDelta = Math.Max(0, after.Gen0Collections - before.Gen0Collections)
            + Math.Max(0, after.Gen1Collections - before.Gen1Collections)
            + Math.Max(0, after.Gen2Collections - before.Gen2Collections);
        string gcNote = genDelta == 0
            ? "lohPoh=stale(no GC occurred during measured window)"
            : $"lohPoh=updated(gcDelta={genDelta})";
        string combinedNotes = string.IsNullOrEmpty(lastNotes) ? gcNote : $"{lastNotes}; {gcNote}";

        double medianSec = wallSummary.Median / 1000.0;
        double mbPerSec = medianSec > 0.000001 ? (payloadBytes / (1024.0 * 1024.0)) / medianSec : 0.0;
        double? mpixPerSec = pixelCount.HasValue && medianSec > 0.000001
            ? (pixelCount.Value / 1_000_000.0) / medianSec
            : null;

        return new ThroughputBaselineRecord
        {
            BenchmarkId = benchmarkId,
            Category = category,
            Operation = operation,
            CodecOrFormat = codecOrFormat,
            Mode = mode,
            PayloadBytes = payloadBytes,
            Iterations = iterations,
            WallTimeMs = wallSummary,
            ProcessCpuTimeMs = cpuSummary,
            AllocatedBytesPerOp = allocSummary,
            ThroughputMegabytesPerSecond = Math.Round(mbPerSec, 3),
            ThroughputMegapixelsPerSecond = mpixPerSec.HasValue ? Math.Round(mpixPerSec.Value, 3) : null,
            LockContentionDelta = Math.Max(0L, after.LockContentionCount - before.LockContentionCount),
            LohDeltaBytes = genDelta > 0 ? after.LohSizeBytes - before.LohSizeBytes : 0L,
            PohDeltaBytes = genDelta > 0 ? after.PohSizeBytes - before.PohSizeBytes : 0L,
            PrimarySource = MeasurementSource.RuntimeMeasured,
            IntegrityPassed = allOk,
            Notes = combinedNotes
        };
    }

    private static void MeasureGpuBackendsMatrix(ComprehensivePerformanceBaselineReport report, BaselineRunConfig config)
    {
        int width = config.IsFull ? 1280 : 256;
        int height = config.IsFull ? 720 : 256;
        int goCount = config.IsFull ? 1000 : 120;
        int rendererCount = config.IsFull ? 320 : 40;
        int uniqueMeshes = config.IsFull ? 16 : 4;
        int subdivisions = config.IsFull ? 24 : 12;
        int steadyFrames = config.IsFull ? 60 : 10;
        int warmupFrames = config.IsFull ? 5 : 2;
        long trisPerMesh = 2L * subdivisions * subdivisions;
        long submittedTris = rendererCount * trisPerMesh;

        using var sceneMgr = new AssetsManager { LazyLoading = true };
        var (_, roots) = BuildSyntheticScene3D(sceneMgr, "gpu-matrix.assets", goCount, rendererCount, uniqueMeshes, subdivisions);
        var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "GpuMatrixScene");

        var pipelineShaders = TryExtractUnityPipelineBenchmarkShaders();
        var sceneTextures = BuildDeterministicSceneTextures();

        GpuMatrixBackendKind[] backendOrder = GraphicsTestProfile.Software
            ? OperatingSystem.IsWindows()
                ? [GpuMatrixBackendKind.Direct3D11Warp, GpuMatrixBackendKind.VulkanSoftware,
                   GpuMatrixBackendKind.OpenGlSoftware, GpuMatrixBackendKind.SkiaCpu]
                : [GpuMatrixBackendKind.VulkanSoftware, GpuMatrixBackendKind.OpenGlSoftware, GpuMatrixBackendKind.SkiaCpu]
            : [GpuMatrixBackendKind.Direct3D11, GpuMatrixBackendKind.VulkanHardware,
               GpuMatrixBackendKind.OpenGlHardware, GpuMatrixBackendKind.VulkanSoftware, GpuMatrixBackendKind.SkiaCpu];

        foreach (var kind in backendOrder)
        {
            int backendSteadyFrames = IsSoftwareGpu(kind)
                ? Math.Min(steadyFrames, 10)
                : steadyFrames;
            int backendWarmupFrames = IsSoftwareGpu(kind)
                ? Math.Min(warmupFrames, 2)
                : warmupFrames;
            int firstFrameRounds = config.IsFull ? 3 : 1;

            report.GpuBackends.Add(MeasureSingleGpuBackend(
                kind,
                snapshot,
                sceneTextures,
                pipelineShaders,
                width,
                height,
                goCount,
                rendererCount,
                submittedTris,
                backendWarmupFrames,
                backendSteadyFrames,
                firstFrameRounds));
        }
    }

    private static (ShaderPreviewTexture Albedo, ShaderPreviewTexture Normal) BuildDeterministicSceneTextures()
    {
        const int dim = 256;
        byte[] albedoBytes = new byte[dim * dim * 4];
        byte[] normalBytes = new byte[dim * dim * 4];
        for (int y = 0; y < dim; y++)
        {
            for (int x = 0; x < dim; x++)
            {
                int off = (y * dim + x) * 4;
                bool checker = (((x >> 4) + (y >> 4)) & 1) == 0;
                albedoBytes[off + 0] = (byte)(checker ? 190 + (x & 31) : 64 + (y & 31));
                albedoBytes[off + 1] = (byte)(checker ? 150 + (y & 31) : 110 + (x & 31));
                albedoBytes[off + 2] = (byte)(checker ? 120 + ((x + y) & 31) : 175 + ((x ^ y) & 31));
                albedoBytes[off + 3] = 255;

                normalBytes[off + 0] = (byte)(128 + (int)(MathF.Sin(x * 0.25f) * 24f));
                normalBytes[off + 1] = (byte)(128 + (int)(MathF.Cos(y * 0.25f) * 24f));
                normalBytes[off + 2] = 250;
                normalBytes[off + 3] = 255;
            }
        }

        var albedo = new ShaderPreviewTexture(
            dim, dim, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4, BlockCompressed: false,
            Pixels: albedoBytes, Filter: 2, Wrap: 0, Anisotropy: 8, MipBias: 0f, Srgb: true);
        var normal = new ShaderPreviewTexture(
            dim, dim, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4, BlockCompressed: false,
            Pixels: normalBytes, Filter: 2, Wrap: 0, Anisotropy: 8, MipBias: 0f, Srgb: false);
        return (albedo, normal);
    }

    private static GpuBackendBaselineRecord MeasureSingleGpuBackend(
        GpuMatrixBackendKind kind,
        Scene3DPreviewSnapshot snapshot,
        (ShaderPreviewTexture Albedo, ShaderPreviewTexture Normal) sceneTextures,
        (byte[] VsDxbc, byte[] PsDxbc, string ShaderName)? pipelineShaders,
        int width,
        int height,
        int goCount,
        int rendererCount,
        long submittedTris,
        int warmupFrames,
        int steadyFrames,
        int firstFrameRounds)
    {
        string displayBackend = kind switch
        {
            GpuMatrixBackendKind.Direct3D11 => "Direct3D 11",
            GpuMatrixBackendKind.Direct3D11Warp => "Direct3D 11 WARP",
            GpuMatrixBackendKind.OpenGlSoftware => "OpenGL Software",
            GpuMatrixBackendKind.VulkanHardware => "Vulkan",
            GpuMatrixBackendKind.OpenGlHardware => "OpenGL",
            GpuMatrixBackendKind.VulkanSoftware => "Vulkan Software",
            GpuMatrixBackendKind.SkiaCpu => "SkiaCpu",
            _ => kind.ToString()
        };

        bool isSkiaCpu = kind == GpuMatrixBackendKind.SkiaCpu;
        long reportedTris = isSkiaCpu ? 0L : submittedTris;

        if (!TryCheckBackendAvailability(kind, out bool isHardware, out string deviceName, out string unavailableReason))
        {
            return new GpuBackendBaselineRecord
            {
                BackendName = displayBackend,
                DeviceName = "Unavailable",
                IsHardwareGpu = false,
                Resolution = $"{width}x{height}",
                SceneGameObjects = goCount,
                SceneRenderers = rendererCount,
                SubmittedTrianglesPerFrame = reportedTris,
                IntegrityPassed = !GraphicsTestProfile.Software,
                Notes = $"Unavailable: {unavailableReason}",
                MetricSources = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["backend"] = nameof(MeasurementSource.Unavailable)
                }
            };
        }

        var vramBefore = PerformanceBaselineTelemetry.CaptureGpuMemory();
        var record = new GpuBackendBaselineRecord
        {
            BackendName = displayBackend,
            DeviceName = deviceName,
            IsHardwareGpu = isHardware,
            Resolution = $"{width}x{height}",
            SceneGameObjects = goCount,
            SceneRenderers = rendererCount,
            SubmittedTrianglesPerFrame = reportedTris,
            HardwareGpuMemoryBefore = vramBefore,
            IntegrityPassed = true
        };
        record.MetricSources["steadyFrameCount"] = steadyFrames.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var noteParts = new List<string>();
        if (isSkiaCpu)
        {
            noteParts.Add("software marker/fallback preview (projects 6x6 bounding-center rects, not a triangle rasterizer)");
        }
        else if (IsSoftwareGpu(kind))
        {
            noteParts.Add($"full shading/geometry fidelity; {steadyFrames} steady frames (reduced for software rasterizer)");
        }
        else
        {
            noteParts.Add($"full shading/geometry fidelity; {steadyFrames} steady frames");
        }

        try
        {
            if (!isSkiaCpu && pipelineShaders.HasValue)
            {
                MeasurePipelineCompileColdWarm(
                    kind,
                    pipelineShaders.Value.VsDxbc,
                    pipelineShaders.Value.PsDxbc,
                    pipelineShaders.Value.ShaderName,
                    record,
                    noteParts);
            }
            else if (!isSkiaCpu)
            {
                record.MetricSources["pipelineCompile"] = nameof(MeasurementSource.Unavailable);
            }

            var coldFrameSamples = new List<double>(firstFrameRounds);
            for (int r = 0; r < firstFrameRounds; r++)
            {
                var swCold = Stopwatch.StartNew();
                using (var coldSession = CreateScene3DSession(kind, snapshot, sceneTextures, width, height))
                {
                    int coldBytes = coldSession.RenderFrame(r * 0.1f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);
                    swCold.Stop();
                    if (coldBytes != width * height * 4)
                    {
                        record.IntegrityPassed = false;
                        noteParts.Add($"unexpected cold pixel byte count: {coldBytes}");
                    }
                    else
                    {
                        coldFrameSamples.Add(swCold.Elapsed.TotalMilliseconds);
                    }
                }
            }
            if (coldFrameSamples.Count > 0)
            {
                record.FirstFrameColdMs = StatisticalSummary.Compute(coldFrameSamples, "ms", MeasurementSource.RuntimeMeasured);
            }

            var wallSamples = new List<double>(steadyFrames);
            var cpuSamples = new List<double>(steadyFrames);
            var gpuTotalSamples = new List<double>(steadyFrames);
            var gpuMetricsList = new List<GpuFrameMetrics>(steadyFrames);
            var jitterSamples = new List<double>(Math.Max(0, steadyFrames - 1));
            var allocSamples = new List<long>(steadyFrames);

            long drawCallsSum = 0;
            long instancedDrawSum = 0;
            long mdiCallsSum = 0;
            long computeDispatchSum = 0;
            bool hasMdiCounts = false;
            bool hasComputeCounts = false;
            int droppedOver16 = 0;
            int droppedOver33 = 0;
            bool useGpuTimers = !isSkiaCpu;

            using (var session = CreateScene3DSession(kind, snapshot, sceneTextures, width, height))
            {
                // Prime the initialized device and uploaded scene before measuring warm first frames.
                session.RenderFrame(0.02f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);

                var warmFrameSamples = new List<double>(firstFrameRounds);
                for (int r = 0; r < firstFrameRounds; r++)
                {
                    var swWarm = Stopwatch.StartNew();
                    int warmBytes = session.RenderFrame(0.08f + r * 0.15f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);
                    swWarm.Stop();
                    if (warmBytes != width * height * 4)
                    {
                        record.IntegrityPassed = false;
                        noteParts.Add($"unexpected warm pixel byte count: {warmBytes}");
                    }
                    else
                    {
                        warmFrameSamples.Add(swWarm.Elapsed.TotalMilliseconds);
                    }
                }
                if (warmFrameSamples.Count > 0)
                {
                    record.FirstFrameWarmMs = StatisticalSummary.Compute(warmFrameSamples, "ms", MeasurementSource.RuntimeMeasured);
                }

                for (int w = 0; w < warmupFrames; w++)
                {
                    session.RenderFrame(0.1f + w * 0.04f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);
                }

                var steadyBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                double procCpuStartMs = proc.TotalProcessorTime.TotalMilliseconds;

                double? prevFrameMs = null;
                for (int f = 0; f < steadyFrames; f++)
                {
                    session.ResetDeviceCounters();
                    long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                    var swFrame = Stopwatch.StartNew();
                    int bytes;
                    GpuFrameMetrics? gpuMetrics = null;
                    try
                    {
                        bytes = session.RenderFrame(0.3f + f * 0.03f, measureGpuTime: useGpuTimers, requireReadback: true, useSharedPresent: false, out gpuMetrics);
                    }
                    catch (NotSupportedException) when (useGpuTimers)
                    {
                        useGpuTimers = false;
                        record.MetricSources["gpuTimers"] = nameof(MeasurementSource.Unavailable);
                        bytes = session.RenderFrame(0.3f + f * 0.03f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out gpuMetrics);
                    }
                    swFrame.Stop();
                    long alloc1 = GC.GetTotalAllocatedBytes(precise: true);

                    if (bytes != width * height * 4)
                    {
                        record.IntegrityPassed = false;
                        noteParts.Add($"frame {f} returned {bytes} bytes");
                    }

                    double wallMs = swFrame.Elapsed.TotalMilliseconds;
                    wallSamples.Add(wallMs);
                    cpuSamples.Add(session.LastFrameCpuMs);
                    allocSamples.Add(Math.Max(0L, alloc1 - alloc0));
                    if (wallMs > 16.67) droppedOver16++;
                    if (wallMs > 33.33) droppedOver33++;
                    if (prevFrameMs.HasValue)
                    {
                        jitterSamples.Add(Math.Abs(wallMs - prevFrameMs.Value));
                    }
                    prevFrameMs = wallMs;

                    if (gpuMetrics.HasValue)
                    {
                        var gm = gpuMetrics.Value;
                        gpuMetricsList.Add(gm);
                        gpuTotalSamples.Add(gm.DrawMilliseconds + gm.PostProcessingMilliseconds + gm.OutputMilliseconds + gm.TransferMilliseconds);
                    }

                    drawCallsSum += session.LastDrawCalls;
                    instancedDrawSum += session.LastInstancedDrawCalls;
                    if (session.LastMdiCalls.HasValue)
                    {
                        mdiCallsSum += session.LastMdiCalls.Value;
                        hasMdiCounts = true;
                    }
                    if (session.LastComputeDispatches.HasValue)
                    {
                        computeDispatchSum += session.LastComputeDispatches.Value;
                        hasComputeCounts = true;
                    }
                }

                proc.Refresh();
                double procCpuDeltaMs = Math.Max(0.0, proc.TotalProcessorTime.TotalMilliseconds - procCpuStartMs);
                var steadyAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
                int gc0 = Math.Max(0, steadyAfter.Gen0Collections - steadyBefore.Gen0Collections);
                int gc1 = Math.Max(0, steadyAfter.Gen1Collections - steadyBefore.Gen1Collections);
                int gc2 = Math.Max(0, steadyAfter.Gen2Collections - steadyBefore.Gen2Collections);
                long lockCont = Math.Max(0L, steadyAfter.LockContentionCount - steadyBefore.LockContentionCount);

                record.SteadyFrameWallMs = StatisticalSummary.Compute(wallSamples, "ms", MeasurementSource.RuntimeMeasured);
                record.SteadyFrameCpuMs = StatisticalSummary.Compute(cpuSamples, "ms", MeasurementSource.RuntimeMeasured);
                record.FramePacingJitterMs = jitterSamples.Count > 0
                    ? StatisticalSummary.Compute(jitterSamples, "ms", MeasurementSource.RuntimeMeasured)
                    : null;
                record.DroppedFramesOver16Ms = droppedOver16;
                record.DroppedFramesOver33Ms = droppedOver33;
                record.AllocatedBytesPerFrame = allocSamples.Count > 0 ? (long)Math.Round(allocSamples.Average()) : null;
                record.DrawCallsPerFrame = steadyFrames > 0 ? drawCallsSum / steadyFrames : null;
                record.InstancedDrawCallsPerFrame = steadyFrames > 0 ? instancedDrawSum / steadyFrames : null;
                record.MdiCallsPerFrame = hasMdiCounts && steadyFrames > 0 ? mdiCallsSum / steadyFrames : null;
                record.ComputeDispatchesPerFrame = hasComputeCounts && steadyFrames > 0 ? computeDispatchSum / steadyFrames : null;

                var gpuSource = isHardware ? MeasurementSource.HardwareMeasured : MeasurementSource.RuntimeMeasured;
                if (gpuMetricsList.Count > 0)
                {
                    record.SteadyFrameGpuMs = StatisticalSummary.Compute(gpuTotalSamples, "ms", gpuSource);
                    record.ApplyGpuFrameMetrics(gpuMetricsList, gpuSource);
                }

                record.AppAccountedGpuMemory = session.CaptureAppMemory();
                session.PopulateBackendResourceCounts(record, noteParts);

                int presentFrames = Math.Min(steadyFrames, 10);
                var rbSamples = new List<double>(presentFrames);
                for (int p = 0; p < presentFrames; p++)
                {
                    var swRb = Stopwatch.StartNew();
                    session.RenderFrame(1.5f + p * 0.03f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);
                    swRb.Stop();
                    rbSamples.Add(swRb.Elapsed.TotalMilliseconds);
                }
                record.ReadbackPresentWallMs = StatisticalSummary.Compute(rbSamples, "ms", MeasurementSource.RuntimeMeasured).Median;

                try
                {
                    bool sharedPresent = kind is GpuMatrixBackendKind.Direct3D11 or GpuMatrixBackendKind.OpenGlHardware;
                    var noRbSamples = new List<double>(presentFrames);
                    for (int p = 0; p < presentFrames; p++)
                    {
                        var swNoRb = Stopwatch.StartNew();
                        session.RenderFrame(1.5f + p * 0.03f, measureGpuTime: false, requireReadback: false, useSharedPresent: sharedPresent, out _);
                        swNoRb.Stop();
                        noRbSamples.Add(swNoRb.Elapsed.TotalMilliseconds);
                    }
                    record.ZeroCopyPresentWallMs = StatisticalSummary.Compute(noRbSamples, "ms", MeasurementSource.RuntimeMeasured).Median;
                    record.MetricSources["presentComparison"] = $"{presentFrames} matched frames, measureGpuTime=false";
                }
                catch (NotSupportedException)
                {
                    record.ZeroCopyPresentWallMs = null;
                    record.MetricSources["presentComparison"] = nameof(MeasurementSource.Unavailable);
                }

                string rgNote = session.DescribeRenderGraphMetrics();
                noteParts.Add($"cpuPrep={session.LastPrepMs:0.00}ms, cpuDraw={session.LastDrawMs:0.00}ms, cpuPost={session.LastPostMs:0.00}ms, cpuCopy={session.LastFinalCopyMs:0.00}ms");
                noteParts.Add($"procCpuDelta={procCpuDeltaMs:0.00}ms, gc={gc0}/{gc1}/{gc2}, lockCont={lockCont}");
                if (!string.IsNullOrEmpty(rgNote))
                {
                    noteParts.Add(rgNote);
                }
                record.MetricSources["processCpuDeltaMs"] = procCpuDeltaMs.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                record.MetricSources["gcDeltas"] = $"{gc0}/{gc1}/{gc2}";
                record.MetricSources["lockContentionDelta"] = lockCont.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex)
        {
            record.IntegrityPassed = false;
            noteParts.Add($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            record.Notes = string.Join("; ", noteParts);
            record.HardwareGpuMemoryAfter = PerformanceBaselineTelemetry.CaptureGpuMemory();
            record.MetricSources.TryAdd("wallAndCpu", nameof(MeasurementSource.RuntimeMeasured));
            record.MetricSources.TryAdd("hardwareVram", record.HardwareGpuMemoryAfter.Source);
            record.MetricSources.TryAdd("appGpuMemory", record.AppAccountedGpuMemory.HasValue ? nameof(MeasurementSource.AppAccounted) : nameof(MeasurementSource.Unavailable));
            record.MetricSources.TryAdd("bufferCount", record.BufferCount.HasValue ? nameof(MeasurementSource.AppAccounted) : nameof(MeasurementSource.Unavailable));
            record.MetricSources.TryAdd("textureCount", record.TextureCount.HasValue ? nameof(MeasurementSource.AppAccounted) : nameof(MeasurementSource.Unavailable));
        }

        return record;
    }

    private static void MeasurePipelineCompileColdWarm(
        GpuMatrixBackendKind kind,
        byte[] vsDxbc,
        byte[] psDxbc,
        string shaderName,
        GpuBackendBaselineRecord record,
        List<string> noteParts)
    {
        try
        {
            var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsDxbc, usesSecondaryUv: false, uiElements: false);
            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(vsDxbc, [], []),
                Fragment: new ShaderPreviewStage(psDxbc, [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always },
                VertexAttributes: attrs,
                VertexStride: ShaderPreviewRenderer.VertexStride);

            double coldMs;
            using (var coldDevice = CreateRawPreviewDevice(kind))
            {
                using (coldDevice.EnterContextScope())
                {
                    var swCold = Stopwatch.StartNew();
                    var coldHandle = coldDevice.CreateGraphicsPipeline(desc);
                    swCold.Stop();
                    coldMs = swCold.Elapsed.TotalMilliseconds;
                    coldDevice.DestroyGraphicsPipeline(coldHandle);
                }
            }

            double warmMs;
            using (var warmDevice = CreateRawPreviewDevice(kind))
            {
                using (warmDevice.EnterContextScope())
                {
                    var primerHandle = warmDevice.CreateGraphicsPipeline(desc);
                    warmDevice.DestroyGraphicsPipeline(primerHandle);

                    var swWarm = Stopwatch.StartNew();
                    var warmHandle = warmDevice.CreateGraphicsPipeline(desc);
                    swWarm.Stop();
                    warmMs = swWarm.Elapsed.TotalMilliseconds;
                    warmDevice.DestroyGraphicsPipeline(warmHandle);
                }
            }

            string cacheBehavior = kind switch
            {
                GpuMatrixBackendKind.Direct3D11 or GpuMatrixBackendKind.Direct3D11Warp => "caches compiled shaders + input layouts only (no pipeline object cache)",
                GpuMatrixBackendKind.VulkanHardware or GpuMatrixBackendKind.VulkanSoftware => "caches SPIR-V modules + VkPipelineCache",
                GpuMatrixBackendKind.OpenGlHardware or GpuMatrixBackendKind.OpenGlSoftware => "recompiles/relinks GLSL every call (no pipeline cache)",
                _ => "unknown cache behavior"
            };

            record.PipelineCompileColdMs = StatisticalSummary.Compute([coldMs], "ms", MeasurementSource.RuntimeMeasured);
            record.PipelineCompileWarmMs = StatisticalSummary.Compute([warmMs], "ms", MeasurementSource.RuntimeMeasured);
            record.MetricSources["pipelineCompile"] = nameof(MeasurementSource.RuntimeMeasured);
            record.MetricSources["pipelineCompileShader"] = shaderName;
            record.MetricSources["pipelineCompileCacheBehavior"] = cacheBehavior;
            noteParts.Add($"pipeShader={shaderName} ({cacheBehavior})");
        }
        catch (Exception ex)
        {
            record.MetricSources["pipelineCompile"] = $"{nameof(MeasurementSource.Unavailable)} ({ex.GetType().Name}: {ex.Message})";
            noteParts.Add($"pipeCompileUnavailable={ex.GetType().Name}");
        }
    }

    private static bool IsSoftwareGpu(GpuMatrixBackendKind kind) =>
        kind is GpuMatrixBackendKind.VulkanSoftware or GpuMatrixBackendKind.Direct3D11Warp or GpuMatrixBackendKind.OpenGlSoftware;

    private static bool TryCheckBackendAvailability(
        GpuMatrixBackendKind kind,
        out bool isHardware,
        out string deviceName,
        out string reason)
    {
        isHardware = false;
        deviceName = string.Empty;
        reason = string.Empty;

        if (GraphicsTestProfile.Software && IsSoftwareGpu(kind))
        {
            using var device = CreateRawPreviewDevice(kind);
            deviceName = device switch
            {
                D3D11PreviewDevice warp => TryGetDxgiAdapterNameByLuid(warp.AdapterLuid) ?? warp.BackendName,
                VulkanPreviewDevice lavapipe => lavapipe.AdapterName ?? lavapipe.BackendName,
                OpenGlPreviewDevice mesa => mesa.ContextCapabilities.Renderer,
                _ => throw new InvalidOperationException($"Unexpected software device for {kind}.")
            };
            return true;
        }

        switch (kind)
        {
            case GpuMatrixBackendKind.SkiaCpu:
                deviceName = "Skia CPU Rasterizer";
                return true;

            case GpuMatrixBackendKind.Direct3D11:
                if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
                {
                    reason = "D3D11 unsupported on this host.";
                    return false;
                }
                try
                {
                    using var d3d = new D3D11PreviewDevice();
                    deviceName = TryGetDxgiAdapterNameByLuid(d3d.AdapterLuid) ?? d3d.BackendName;
                    isHardware = !d3d.Capabilities.IsSoftwareRenderer;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return false;
                }

            case GpuMatrixBackendKind.VulkanHardware:
                if (!VulkanPreviewDevice.IsAvailable(out string? vkReason, forceSoftware: false))
                {
                    reason = vkReason ?? "Vulkan hardware unavailable.";
                    return false;
                }
                try
                {
                    using var vk = new VulkanPreviewDevice(forceSoftware: false);
                    if (vk.Capabilities.IsSoftwareRenderer)
                    {
                        reason = "Only software Vulkan ICD available.";
                        return false;
                    }
                    deviceName = string.IsNullOrWhiteSpace(vk.AdapterName) ? vk.BackendName : vk.AdapterName;
                    isHardware = true;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return false;
                }

            case GpuMatrixBackendKind.VulkanSoftware:
                if (!VulkanPreviewDevice.IsAvailable(out string? vkSwReason, forceSoftware: true))
                {
                    reason = vkSwReason ?? "Vulkan software unavailable.";
                    return false;
                }
                try
                {
                    using var vkSw = new VulkanPreviewDevice(forceSoftware: true);
                    deviceName = string.IsNullOrWhiteSpace(vkSw.AdapterName) ? vkSw.BackendName : vkSw.AdapterName;
                    isHardware = false;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return false;
                }

            case GpuMatrixBackendKind.OpenGlHardware:
                if (!OpenGlOffscreenContext.IsAvailable(out string? glReason))
                {
                    reason = glReason ?? "OpenGL context unavailable.";
                    return false;
                }
                try
                {
                    using var gl = new OpenGlPreviewDevice(forceSoftware: null);
                    if (gl.Capabilities.IsSoftwareRenderer)
                    {
                        reason = "Only software OpenGL renderer available.";
                        return false;
                    }
                    deviceName = string.IsNullOrWhiteSpace(gl.ContextCapabilities.Renderer) ? gl.BackendName : gl.ContextCapabilities.Renderer;
                    isHardware = true;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return false;
                }

            default:
                reason = "Unknown backend.";
                return false;
        }
    }

    private static (GpuMatrixBackendKind Kind, string Name) ProbePrimaryGpuBackend()
    {
        if (GraphicsTestProfile.Software)
        {
            using var software = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan);
            return (GpuMatrixBackendKind.VulkanSoftware, software.BackendName);
        }
        if (TryCheckBackendAvailability(GpuMatrixBackendKind.Direct3D11, out _, out var d3dName, out _))
            return (GpuMatrixBackendKind.Direct3D11, d3dName);
        if (TryCheckBackendAvailability(GpuMatrixBackendKind.VulkanHardware, out _, out var vkName, out _))
            return (GpuMatrixBackendKind.VulkanHardware, vkName);
        if (TryCheckBackendAvailability(GpuMatrixBackendKind.OpenGlHardware, out _, out var glName, out _))
            return (GpuMatrixBackendKind.OpenGlHardware, glName);
        if (TryCheckBackendAvailability(GpuMatrixBackendKind.VulkanSoftware, out _, out var swName, out _))
            return (GpuMatrixBackendKind.VulkanSoftware, swName);
        return (GpuMatrixBackendKind.SkiaCpu, "SkiaCpu");
    }

    private static IShaderPreviewDevice CreateRawPreviewDevice(GpuMatrixBackendKind kind) => kind switch
    {
        GpuMatrixBackendKind.Direct3D11Warp => GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11),
        GpuMatrixBackendKind.OpenGlSoftware => GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL),
        GpuMatrixBackendKind.VulkanSoftware when GraphicsTestProfile.Software => GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan),
        GpuMatrixBackendKind.Direct3D11 => new D3D11PreviewDevice(),
        GpuMatrixBackendKind.VulkanHardware => new VulkanPreviewDevice(forceSoftware: false),
        GpuMatrixBackendKind.OpenGlHardware => new OpenGlPreviewDevice(forceSoftware: null),
        GpuMatrixBackendKind.VulkanSoftware => new VulkanPreviewDevice(forceSoftware: true),
        _ => throw new NotSupportedException($"No shader preview device for {kind}.")
    };

    private static IGpuBenchmarkSession CreateScene3DSession(
        GpuMatrixBackendKind kind,
        Scene3DPreviewSnapshot snapshot,
        (ShaderPreviewTexture Albedo, ShaderPreviewTexture Normal)? sceneTextures,
        int width,
        int height)
    {
        if (kind == GpuMatrixBackendKind.SkiaCpu)
        {
            return new SkiaCpuSceneSession(snapshot, width, height);
        }

        return new NativeSceneRendererSession(CreateRawPreviewDevice(kind), snapshot, sceneTextures ?? BuildDeterministicSceneTextures(), width, height);
    }

    private interface IGpuBenchmarkSession : IDisposable
    {
        double LastFrameCpuMs { get; }
        double LastPrepMs { get; }
        double LastDrawMs { get; }
        double LastPostMs { get; }
        double LastFinalCopyMs { get; }
        long LastDrawCalls { get; }
        long LastInstancedDrawCalls { get; }
        long? LastMdiCalls { get; }
        long? LastComputeDispatches { get; }
        void ResetDeviceCounters();
        int RenderFrame(float yawRadians, bool measureGpuTime, bool requireReadback, bool useSharedPresent, out GpuFrameMetrics? gpuMetrics);
        PreviewMemoryMetrics? CaptureAppMemory();
        void PopulateBackendResourceCounts(GpuBackendBaselineRecord record, List<string> noteParts);
        string DescribeRenderGraphMetrics();
    }

    private sealed class NativeSceneRendererSession : IGpuBenchmarkSession
    {
        private readonly IShaderPreviewDevice _device;
        private readonly ShaderPreviewRenderer.SceneRenderer _renderer;
        private readonly List<Scene3DShaderDraw> _draws;
        private readonly NumericsMatrix4x4 _projection;
        private readonly NumericsVector3 _target;
        private readonly float _orbitRadius;
        private readonly float _orbitHeight;
        private readonly int _width;
        private readonly int _height;
        private readonly int _meshCount;

        public NativeSceneRendererSession(
            IShaderPreviewDevice device,
            Scene3DPreviewSnapshot snapshot,
            (ShaderPreviewTexture Albedo, ShaderPreviewTexture Normal) sceneTextures,
            int width,
            int height)
        {
            _device = device;
            _width = width;
            _height = height;
            ShaderPreviewRenderer.SceneRenderer? renderer = null;
            try
            {
                renderer = new ShaderPreviewRenderer.SceneRenderer(device);
                _renderer = renderer;

                for (int i = 0; i < snapshot.UniqueMeshes.Count; i++)
                {
                    var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(snapshot.UniqueMeshes[i]);
                    if (payload.InterleavedPosNormUv.Length >= Scene3DMeshGeometryPayload.VertexFloatStride && payload.Indices.Length >= 3)
                    {
                        _renderer.AddMesh(i + 1, payload.InterleavedPosNormUv, payload.Indices);
                        _meshCount++;
                    }
                }

                _renderer.UploadFallbackSceneTexture(0, sceneTextures.Albedo, srgb: true);
                _renderer.UploadFallbackSceneTexture(1, sceneTextures.Normal, srgb: false);
                _renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                    BaseColorLinear: new NumericsVector4(0.85f, 0.88f, 0.92f, 1f),
                    EmissionColorLinear: NumericsVector4.Zero,
                    UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                    Metallic: 0.15f,
                    Smoothness: 0.45f,
                    BaseMapTextureIndex: 0,
                    NormalMapTextureIndex: 1));

                _draws = new List<Scene3DShaderDraw>(snapshot.Items.Count);
                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    if (item.MeshIndex < 0 || item.MeshIndex >= _meshCount) continue;
                    _draws.Add(new Scene3DShaderDraw(i, 1, item.MeshIndex + 1, item.WorldMatrix, i, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1));
                }

                _target = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
                var extent = NumericsVector3.Max(snapshot.FocusBoundsMax - snapshot.FocusBoundsMin, new NumericsVector3(2f));
                _orbitRadius = Math.Max(8f, extent.Length() * 0.9f);
                _orbitHeight = Math.Max(4f, extent.Y * 0.75f);
                _projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, (float)width / height, 0.1f, 500f);
            }
            catch
            {
                if (renderer != null) renderer.Dispose();
                else device.Dispose();
                throw;
            }
        }

        public double LastFrameCpuMs => _renderer.LastFrameCpuMilliseconds;
        public double LastPrepMs => _renderer.LastFramePreparationMilliseconds;
        public double LastDrawMs => _renderer.LastFrameDrawMilliseconds;
        public double LastPostMs => _renderer.LastFramePostProcessingMilliseconds;
        public double LastFinalCopyMs => _renderer.LastFrameFinalCopyMilliseconds;
        public long LastDrawCalls => _device is VulkanPreviewDevice vk ? vk.Stats.DrawCalls : _renderer.LastFrameDrawCallCount;
        public long LastInstancedDrawCalls => _renderer.LastFrameInstancedDrawCallCount;
        public long? LastMdiCalls => _device is VulkanPreviewDevice vk ? vk.Stats.MultiDrawIndirectCalls : _renderer.LastIndirectDrawCount;
        public long? LastComputeDispatches => _device is VulkanPreviewDevice vk ? vk.Stats.ComputeDispatches : null;

        public void ResetDeviceCounters()
        {
            if (_device is VulkanPreviewDevice vk)
            {
                vk.ResetStats();
            }
        }

        public int RenderFrame(float yawRadians, bool measureGpuTime, bool requireReadback, bool useSharedPresent, out GpuFrameMetrics? gpuMetrics)
        {
            var eye = _target + new NumericsVector3(MathF.Sin(yawRadians) * _orbitRadius, _orbitHeight, MathF.Cos(yawRadians) * _orbitRadius);
            var view = NumericsMatrix4x4.CreateLookAt(eye, _target, NumericsVector3.UnitY);
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                RequireCpuReadback = requireReadback,
                UseSharedPresent = useSharedPresent,
                MeasureGpuTime = measureGpuTime
            };

            var frame = _renderer.Render(_draws, view, _projection, eye, _width, _height, yawRadians, CancellationToken.None, options, null, 0.1f, 500f);
            gpuMetrics = _renderer.LastFrameGpuMetrics;
            return frame.RgbaPixels.Length;
        }

        public PreviewMemoryMetrics? CaptureAppMemory() => _renderer.CaptureMemoryMetrics();

        public void PopulateBackendResourceCounts(GpuBackendBaselineRecord record, List<string> noteParts)
        {
            noteParts.Add(
                $"sceneRes(meshes={_renderer.MeshCount}, cachedTex={_renderer.CachedTextureCount}, fallbackTex={_renderer.FallbackSceneTextureCount}, cachedPipes={_renderer.CachedPipelineCount}, sharedCbs={_renderer.SharedPerFrameBufferCount + _renderer.SharedPerDrawBaseCount})");
            record.MetricSources["sceneRendererResourceCounts"] = nameof(MeasurementSource.AppAccounted);

            if (_device is VulkanPreviewDevice vk)
            {
                var stats = vk.Stats;
                record.DescriptorSetCount = stats.DescriptorSetsAllocated;
                record.DescriptorSetReuseCount = stats.DescriptorSetsReused;
                record.FramebufferCount = stats.FramebuffersCreated;
                record.PipelineCount = stats.PipelinesCreatedDuringDraw;
                record.MetricSources["vulkanStats"] = nameof(MeasurementSource.AppAccounted);
            }
            else if (_device is D3D11PreviewDevice dx)
            {
                record.PipelineCount = null;
                record.MetricSources["d3d11CachedShaders"] = dx.CachedShaderCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                record.MetricSources["d3d11CachedInputLayouts"] = dx.CachedInputLayoutCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                noteParts.Add($"d3d11CachedShaders={dx.CachedShaderCount}, d3d11CachedInputLayouts={dx.CachedInputLayoutCount}");
                record.MetricSources["computeDispatches"] = nameof(MeasurementSource.Unavailable);
            }
            else
            {
                record.MetricSources["computeDispatches"] = nameof(MeasurementSource.Unavailable);
            }
        }

        public string DescribeRenderGraphMetrics()
        {
            var m = _renderer.SceneRenderGraph.LastFrameMetrics;
            return $"rgPasses={m.PassCount}, rgSavedVram={m.SavedVramBytes}, rgElimCopies={m.EliminatedCopyCount}, rgBarriers={m.EmittedBarrierCount}";
        }

        public void Dispose() => _renderer.Dispose();
    }

    private sealed class SkiaCpuSceneSession : IGpuBenchmarkSession
    {
        private readonly Scene3DPreviewSnapshot _snapshot;
        private readonly int _width;
        private readonly int _height;
        private readonly NumericsMatrix4x4 _projection;
        private readonly NumericsVector3 _target;
        private readonly float _orbitRadius;
        private readonly float _orbitHeight;
        private readonly SKSurface _surface;
        private readonly byte[] _pixels;

        public SkiaCpuSceneSession(Scene3DPreviewSnapshot snapshot, int width, int height)
        {
            _snapshot = snapshot;
            _width = width;
            _height = height;
            _target = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
            var extent = NumericsVector3.Max(snapshot.FocusBoundsMax - snapshot.FocusBoundsMin, new NumericsVector3(2f));
            _orbitRadius = Math.Max(8f, extent.Length() * 0.9f);
            _orbitHeight = Math.Max(4f, extent.Y * 0.75f);
            _projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, (float)width / height, 0.1f, 500f);
            _surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Failed to create Skia CPU surface.");
            _pixels = new byte[width * height * 4];
        }

        public double LastFrameCpuMs { get; private set; }
        public double LastPrepMs => 0;
        public double LastDrawMs => LastFrameCpuMs;
        public double LastPostMs => 0;
        public double LastFinalCopyMs => 0;
        public long LastDrawCalls { get; private set; }
        public long LastInstancedDrawCalls => 0;
        public long? LastMdiCalls => null;
        public long? LastComputeDispatches => null;

        public void ResetDeviceCounters() => LastDrawCalls = 0;

        public int RenderFrame(float yawRadians, bool measureGpuTime, bool requireReadback, bool useSharedPresent, out GpuFrameMetrics? gpuMetrics)
        {
            gpuMetrics = null;
            var sw = Stopwatch.StartNew();
            var eye = _target + new NumericsVector3(MathF.Sin(yawRadians) * _orbitRadius, _orbitHeight, MathF.Cos(yawRadians) * _orbitRadius);
            var view = NumericsMatrix4x4.CreateLookAt(eye, _target, NumericsVector3.UnitY);
            var vp = view * _projection;

            var canvas = _surface.Canvas;
            canvas.Clear(new SKColor(28, 32, 40, 255));
            using var paint = new SKPaint { Color = new SKColor(145, 175, 220, 255), Style = SKPaintStyle.Fill, IsAntialias = false };
            int draws = 0;
            for (int i = 0; i < _snapshot.Items.Count; i++)
            {
                var item = _snapshot.Items[i];
                var c = (item.WorldMin + item.WorldMax) * 0.5f;
                var clip = NumericsVector4.Transform(new NumericsVector4(c, 1f), vp);
                if (clip.W <= 0.001f) continue;
                float sx = ((clip.X / clip.W) * 0.5f + 0.5f) * _width;
                float sy = (1f - ((clip.Y / clip.W) * 0.5f + 0.5f)) * _height;
                canvas.DrawRect(sx - 3f, sy - 3f, 6f, 6f, paint);
                draws++;
            }

            if (requireReadback)
            {
                using var img = _surface.Snapshot();
                var handle = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
                try
                {
                    img.ReadPixels(new SKImageInfo(_width, _height, SKColorType.Rgba8888, SKAlphaType.Premul), handle.AddrOfPinnedObject(), _width * 4, 0, 0);
                }
                finally
                {
                    handle.Free();
                }
            }

            sw.Stop();
            LastFrameCpuMs = sw.Elapsed.TotalMilliseconds;
            LastDrawCalls = draws;
            return _pixels.Length;
        }

        public PreviewMemoryMetrics? CaptureAppMemory() => null;
        public void PopulateBackendResourceCounts(GpuBackendBaselineRecord record, List<string> noteParts)
        {
            record.MetricSources["computeDispatches"] = nameof(MeasurementSource.Unavailable);
            record.MetricSources["mdiCalls"] = nameof(MeasurementSource.Unavailable);
        }
        public string DescribeRenderGraphMetrics() => string.Empty;
        public void Dispose() => _surface.Dispose();
    }

    private static (byte[] VsDxbc, byte[] PsDxbc, string ShaderName)? TryExtractUnityPipelineBenchmarkShaders()
    {
        try
        {
            using var am = new AssetsManager { LazyLoading = true };
            am.LoadFiles(UnityFixtureCorpus.File(Fixture70000Lz4));
            var (shaders, matByShader) = ExtractShadersAndMaterials(am);
            var cache = new ShaderPreviewSceneCache();
            try
            {
                foreach (var shader in shaders)
                {
                    matByShader.TryGetValue(shader, out var mat);
                    var scene = ShaderPreviewService.Prepare(
                        shader,
                        mat,
                        static (_, _) => throw new InvalidDataException("Unexpected external shader dependency."),
                        am.ResolveHandle,
                        CancellationToken.None,
                        cache: cache);
                    foreach (var draw in scene.Operations.OfType<ShaderPreviewDraw>())
                    {
                        if (draw.Pass.Vertex?.Bytecode is { Length: > 0 } vsBytes
                            && draw.Pass.Fragment?.Bytecode is { Length: > 0 } psBytes
                            && ShaderPreviewService.DetectStageIrFormat(vsBytes) == PreviewShaderIrFormat.Dxbc
                            && ShaderPreviewService.DetectStageIrFormat(psBytes) == PreviewShaderIrFormat.Dxbc)
                        {
                            return (vsBytes, psBytes, string.IsNullOrWhiteSpace(shader.m_Name) ? "UnnamedUnityShader" : shader.m_Name);
                        }
                    }
                }
            }
            finally
            {
                cache.Clear();
            }
        }
        catch
        {
        }

        return null;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(nint thisPtr, uint adapterIndex, out nint ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDesc1Delegate(nint thisPtr, nint pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseComDelegate(nint thisPtr);

    private static string? TryGetDxgiAdapterNameByLuid(long targetLuid)
    {
        if (!OperatingSystem.IsWindows() || targetLuid == 0)
        {
            return null;
        }

        Guid factoryIid = new("770aae78-f26f-4dba-a829-253c83d1b387");
        nint factory = 0;
        nint descBuffer = 0;
        try
        {
            if (CreateDXGIFactory1(ref factoryIid, out factory) < 0 || factory == 0)
            {
                return null;
            }

            const int dxgiErrorNotFound = unchecked((int)0x887A0002);
            const int descBufferSize = 512;
            descBuffer = Marshal.AllocHGlobal(descBufferSize);
            byte[] zeros = new byte[descBufferSize];
            var enumAdapters1 = GetComVtableDelegate<EnumAdapters1Delegate>(factory, 12);
            int luidOffset = 256 + 16 + (3 * nint.Size);

            for (uint index = 0; ; index++)
            {
                nint adapter = 0;
                int hr = enumAdapters1(factory, index, out adapter);
                if (hr == dxgiErrorNotFound || hr < 0 || adapter == 0)
                {
                    ReleaseComObject(adapter);
                    break;
                }

                try
                {
                    Marshal.Copy(zeros, 0, descBuffer, descBufferSize);
                    var getDesc1 = GetComVtableDelegate<GetAdapterDesc1Delegate>(adapter, 10);
                    if (getDesc1(adapter, descBuffer) >= 0)
                    {
                        uint low = unchecked((uint)Marshal.ReadInt32(descBuffer, luidOffset));
                        int high = Marshal.ReadInt32(descBuffer, luidOffset + 4);
                        long luid = ((long)high << 32) | low;
                        if (luid == targetLuid)
                        {
                            string? name = Marshal.PtrToStringUni(descBuffer, 128)?.TrimEnd('\0');
                            return string.IsNullOrWhiteSpace(name) ? null : name;
                        }
                    }
                }
                finally
                {
                    ReleaseComObject(adapter);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (descBuffer != 0) Marshal.FreeHGlobal(descBuffer);
            ReleaseComObject(factory);
        }

        return null;
    }

    private static T GetComVtableDelegate<T>(nint comPtr, int slotIndex) where T : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        nint fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * nint.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void ReleaseComObject(nint comPtr)
    {
        if (comPtr != 0)
        {
            GetComVtableDelegate<ReleaseComDelegate>(comPtr, 2)(comPtr);
        }
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);
}
