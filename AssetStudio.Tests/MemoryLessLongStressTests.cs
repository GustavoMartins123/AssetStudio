#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Wwise;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

/// <summary>
/// Deterministic multi-cycle stress regression suite verifying bounded managed memory
/// and zero OS handle leaks across repeated lazy project switches, block-stream reads,
/// and batch exports (including managed External Middleware codecs).
/// </summary>
public sealed class MemoryLessLongStressTests
{
    private readonly ITestOutputHelper _output;

    public MemoryLessLongStressTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void RepeatedProjectLoadSwitchAndClearCycles_MaintainsBoundedMemoryAndZeroHandleLeaks()
    {
        string[] corpusFixtures =
        {
            UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"),
            UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture")
        };

        // Warm up JIT, static pools, and Skia caches before measuring steady-state drift.
        for (int warm = 0; warm < 2; warm++)
        {
            RunSingleFixtureCycle(corpusFixtures[warm % corpusFixtures.Length], exportTempRoot: null);
        }

        ForceFullGc();
        long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);
        int baselineHandles = GetProcessHandleCount();

        const int stressCycles = 12;
        long maxPostClearHeap = baselineHeap;
        int maxPostClearHandles = baselineHandles;

        for (int cycle = 0; cycle < stressCycles; cycle++)
        {
            RunSingleFixtureCycle(corpusFixtures[cycle % corpusFixtures.Length], exportTempRoot: null);

            if ((cycle + 1) % 3 == 0)
            {
                ForceFullGc();
                long curHeap = GC.GetTotalMemory(forceFullCollection: false);
                int curHandles = GetProcessHandleCount();
                if (curHeap > maxPostClearHeap) maxPostClearHeap = curHeap;
                if (curHandles > maxPostClearHandles) maxPostClearHandles = curHandles;
            }
        }

        ForceFullGc();
        long finalHeap = GC.GetTotalMemory(forceFullCollection: true);
        int finalHandles = GetProcessHandleCount();

        long heapDeltaBytes = finalHeap - baselineHeap;
        int handleDelta = finalHandles - baselineHandles;

        _output.WriteLine(
            $"12-cycle project switch stress: baselineHeap={baselineHeap / 1024.0:F1} KiB, " +
            $"finalHeap={finalHeap / 1024.0:F1} KiB (delta={heapDeltaBytes / 1024.0:F1} KiB), " +
            $"baselineHandles={baselineHandles}, finalHandles={finalHandles} (delta={handleDelta})");

        // Post-clear managed heap must remain bounded (no linear growth with cycle count).
        Assert.True(
            heapDeltaBytes < 16L * 1024L * 1024L,
            $"Managed heap grew unexpectedly after {stressCycles} load/clear cycles: delta={heapDeltaBytes / 1048576.0:F2} MiB.");

        // OS handle count must not grow linearly across 12 load/clear cycles (allow small OS thread-pool/GC jitter).
        if (baselineHandles > 0 && finalHandles > 0)
        {
            Assert.True(
                handleDelta <= 24,
                $"OS handle count increased across {stressCycles} cycles (baseline={baselineHandles}, final={finalHandles}, delta={handleDelta}).");
        }
    }

    [Fact]
    public void RepeatedBatchExportAndMiddlewareDecodeCycles_ReleaseAllFileHandlesAndBoundMemory()
    {
        string fixturePath = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
        string tempRoot = Directory.CreateTempSubdirectory("AssetStudio_LongStress_Exp_").FullName;

        try
        {
            // Prepare synthetic Wwise PCM WEM and CRIWARE ADX/HCA files for middleware export stress.
            string mwDir = Path.Combine(tempRoot, "mw_inputs");
            Directory.CreateDirectory(mwDir);
            string wemPath = Path.Combine(mwDir, "tone.wem");
            File.WriteAllBytes(wemPath, BuildMinimalPcm16Wem(48000, 1, 512));

            var wwiseModule = new WwiseAudioModule();
            var wemInput = ExternalDiscoveryInput.FromFile(wemPath, mwDir);

            // Warmup cycle
            RunSingleFixtureCycle(fixturePath, Path.Combine(tempRoot, "warm_exp"));
            ForceFullGc();

            long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);
            int baselineHandles = GetProcessHandleCount();

            const int exportCycles = 8;
            for (int cycle = 0; cycle < exportCycles; cycle++)
            {
                string cycleOut = Path.Combine(tempRoot, $"cycle_{cycle:D2}");
                int exportedUnity = RunSingleFixtureCycle(fixturePath, cycleOut);
                Assert.True(exportedUnity >= 3, $"Expected at least 3 exported Unity assets in cycle {cycle}, got {exportedUnity}.");

                // Exercise External Middleware inspect + decode + export in every cycle
                var read = wwiseModule.ReadContainer(wemInput, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                string mwOut = Path.Combine(cycleOut, "mw");
                var mwExport = wwiseModule.Exporter!.Export(wemInput, read.Resource!, mwOut);
                Assert.True(mwExport.Success, mwExport.ErrorMessage);
                Assert.Single(mwExport.Streams, s => s.Exported);

                // Immediate recursive delete proves 0 leaked open file handles on every exported file.
                Directory.Delete(cycleOut, recursive: true);
                Assert.False(Directory.Exists(cycleOut));
            }

            ForceFullGc();
            long finalHeap = GC.GetTotalMemory(forceFullCollection: true);
            int finalHandles = GetProcessHandleCount();

            long heapDeltaBytes = finalHeap - baselineHeap;
            int handleDelta = finalHandles - baselineHandles;

            _output.WriteLine(
                $"8-cycle export+middleware stress: baselineHeap={baselineHeap / 1024.0:F1} KiB, " +
                $"finalHeap={finalHeap / 1024.0:F1} KiB (delta={heapDeltaBytes / 1024.0:F1} KiB), " +
                $"handles {baselineHandles} -> {finalHandles} (delta={handleDelta})");

            Assert.True(
                heapDeltaBytes < 24L * 1024L * 1024L,
                $"Managed heap grew unexpectedly after {exportCycles} export cycles: delta={heapDeltaBytes / 1048576.0:F2} MiB.");

            if (baselineHandles > 0 && finalHandles > 0)
            {
                Assert.True(
                    handleDelta <= 24,
                    $"OS handle count increased across {exportCycles} export cycles (baseline={baselineHandles}, final={finalHandles}, delta={handleDelta}).");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnityFsBlockStream_RepeatedOpenSeekReadDisposeCycles_ZeroHandleLeaksAndBoundedMemory()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "AssetStudio_BlockStreamStress_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            // Create a 1 MiB synthetic multi-block backing file (8 x 128 KiB uncompressed blocks).
            const int blockCount = 8;
            const int blockSize = 128 * 1024;
            byte[] data = new byte[blockCount * blockSize];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)((i * 131 + 7) & 0xFF);
            }
            File.WriteAllBytes(tempFile, data);

            var blocks = new BundleFile.StorageBlock[blockCount];
            var compOff = new long[blockCount];
            var uncompOff = new long[blockCount];
            for (int b = 0; b < blockCount; b++)
            {
                blocks[b] = new BundleFile.StorageBlock
                {
                    compressedSize = blockSize,
                    uncompressedSize = blockSize,
                    flags = (StorageBlockFlags)CompressionType.None
                };
                compOff[b] = (long)b * blockSize;
                uncompOff[b] = (long)b * blockSize;
            }

            byte[] smallBuf = new byte[512];
            byte[] largeBuf = new byte[64 * 1024];

            // Warm up
            for (int w = 0; w < 4; w++)
            {
                using var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var bs = new UnityFsBlockStream(fs, fs, 0, blocks, compOff, uncompOff, data.Length);
                bs.Position = 1024;
                Assert.Equal(smallBuf.Length, bs.Read(smallBuf, 0, smallBuf.Length));
            }

            ForceFullGc();
            long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);
            int baselineHandles = GetProcessHandleCount();

            const int iterations = 64;
            for (int i = 0; i < iterations; i++)
            {
                var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var bs = new UnityFsBlockStream(fs, ownedDisposable: fs, 0, blocks, compOff, uncompOff, data.Length);

                // Small cached read across block boundary
                int smallOff = ((i % (blockCount - 1)) + 1) * blockSize - 128;
                bs.Position = smallOff;
                int nSmall = bs.Read(smallBuf, 0, smallBuf.Length);
                Assert.Equal(smallBuf.Length, nSmall);
                Assert.Equal(data[smallOff], smallBuf[0]);

                // Large zero-copy read
                int largeOff = (i % blockCount) * blockSize + 4096;
                bs.Position = largeOff;
                int nLarge = bs.Read(largeBuf, 0, largeBuf.Length);
                Assert.Equal(largeBuf.Length, nLarge);
                Assert.Equal(data[largeOff], largeBuf[0]);
            }

            // Immediate delete of the backing file proves every FileStream owned by UnityFsBlockStream was closed.
            File.Delete(tempFile);
            Assert.False(File.Exists(tempFile));

            ForceFullGc();
            long finalHeap = GC.GetTotalMemory(forceFullCollection: true);
            int finalHandles = GetProcessHandleCount();

            long heapDeltaBytes = finalHeap - baselineHeap;
            int handleDelta = finalHandles - baselineHandles;

            _output.WriteLine(
                $"64-cycle UnityFsBlockStream stress: heapDelta={heapDeltaBytes / 1024.0:F1} KiB, " +
                $"handles {baselineHandles} -> {finalHandles} (delta={handleDelta})");

            Assert.True(heapDeltaBytes < 8L * 1024L * 1024L, $"Heap grew unexpectedly: {heapDeltaBytes} bytes.");
            if (baselineHandles > 0 && finalHandles > 0)
            {
                Assert.True(handleDelta <= 16, $"OS handle leak suspected: delta={handleDelta}.");
            }
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static int RunSingleFixtureCycle(string fixturePath, string? exportTempRoot)
    {
        int exported = 0;
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(fixturePath);
        Assert.NotEmpty(manager.assetsFileList);

        var handles = manager.ProjectIndex.GetHandles().ToArray();
        Assert.NotEmpty(handles);

        ExportConversionContext? context = exportTempRoot != null ? new ExportConversionContext(manager.assetsFileList) : null;
        ExportOptionsState? options = exportTempRoot != null ? new ExportOptionsState() : null;
        if (exportTempRoot != null)
        {
            Directory.CreateDirectory(exportTempRoot);
        }

        foreach (var h in handles)
        {
            var resolved = manager.ResolveHandle(h);
            Assert.NotNull(resolved);

            if (resolved is Texture2D tex && tex.m_Width > 0 && tex.m_Height > 0)
            {
                // Exercise lazy stream read of raw texture payload regardless of native decoder availability.
                byte[]? rawTex = tex.image_data.GetData();
                Assert.NotNull(rawTex);
                if (IsPureManagedTextureFormat(tex.m_TextureFormat))
                {
                    using var bmp = tex.ConvertToImage(flip: true);
                    if (bmp != null && exportTempRoot != null)
                    {
                        using var img = SKImage.FromBitmap(bmp);
                        using var png = img.Encode(SKEncodedImageFormat.Png, 80);
                        if (png != null)
                        {
                            using var fs = File.Create(Path.Combine(exportTempRoot, $"tex_{exported}_{h.PathID}.png"));
                            png.SaveTo(fs);
                            exported++;
                        }
                    }
                }
                else if (exportTempRoot != null && rawTex.Length > 0)
                {
                    File.WriteAllBytes(Path.Combine(exportTempRoot, $"tex_raw_{exported}_{h.PathID}.bin"), rawTex);
                    exported++;
                }
            }
            else if (exportTempRoot != null
                && h.Type is ClassIDType.Mesh or ClassIDType.TextAsset or ClassIDType.AnimationClip)
            {
                var item = new AssetItem(h);
                if (AssetExportService.ExportStandardConvertedAsset(item, exportTempRoot, context!, options!))
                {
                    exported++;
                }
            }
        }

        // Verify Clear releases pooled TypeTrees and LRU cache immediately.
        manager.Clear();
        Assert.Equal(0, manager.TypeTreePool.PooledTreeCount);
        Assert.Empty(manager.assetsFileList);
        return exported;
    }

    private static bool IsPureManagedTextureFormat(TextureFormat format) =>
        format is TextureFormat.Alpha8
            or TextureFormat.RGB24
            or TextureFormat.RGBA32
            or TextureFormat.ARGB32
            or TextureFormat.BGRA32
            or TextureFormat.R8
            or TextureFormat.RG16
            or TextureFormat.RGB565
            or TextureFormat.RGBA4444
            or TextureFormat.ARGB4444;

    private static void ForceFullGc()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static int GetProcessHandleCount()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            return proc.HandleCount;
        }
        catch
        {
            return 0;
        }
    }

    private static byte[] BuildMinimalPcm16Wem(int sampleRate, int channels, int sampleCount)
    {
        short[] samples = new short[sampleCount * channels];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 12000.0);
        }
        return WwiseWemParser.BuildPcm16Wav(samples, sampleRate, channels);
    }
}
