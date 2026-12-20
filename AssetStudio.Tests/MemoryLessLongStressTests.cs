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

    // Objective 21: Legacy streaming edit/repack stress cycles (heap, temp files, handle leaks)

    [Fact]
    public void RepeatedLegacyStreamingEditAndRepackCycles_MaintainsBoundedMemoryZeroTempAndHandleLeaks()
    {
        string fixture56Lz4 = UnityFixtureCorpus.File("5.6/fixture/StandaloneWindows64/lz4/fixture");
        string fixture56Lzma = UnityFixtureCorpus.File("5.6/fixture/StandaloneWindows64/lzma/fixture");
        string fixture20194 = UnityFixtureCorpus.File("2019.4/fixture/StandaloneWindows64/lz4/fixture");

        (string entry56Lz4, long pathId56Lz4) = DiscoverFirstTextAsset(fixture56Lz4);
        (string entry56Lzma, long pathId56Lzma) = DiscoverFirstTextAsset(fixture56Lzma);
        (string entry20194, long pathId20194) = DiscoverFirstTextAsset(fixture20194);

        byte[] syntheticFmt17Sf = BuildStressLegacyFormat17SerializedFile();
        byte[] syntheticRawV3 = BuildStressLegacyBundleV3("UnityRaw", "CAB-stress-raw", syntheticFmt17Sf);
        byte[] syntheticWebV3 = BuildStressLegacyBundleV3("UnityWeb", "CAB-stress-web", syntheticFmt17Sf);
        byte[] syntheticFmt8MetaAtEnd = BuildStressFormat8MetaAtEndSerializedFile();

        string tempRoot = Directory.CreateTempSubdirectory("AssetStudio_LegacyStress_").FullName;
        try
        {
            // Warm up JIT, ArrayPool buffers, and LZMA encoder tables before measuring steady-state drift.
            RunSingleLegacyEditRepackCycle(
                Path.Combine(tempRoot, "warm"),
                cycleIndex: -1,
                fixture56Lz4, entry56Lz4, pathId56Lz4,
                fixture56Lzma, entry56Lzma, pathId56Lzma,
                fixture20194, entry20194, pathId20194,
                syntheticRawV3, syntheticWebV3, syntheticFmt8MetaAtEnd);

            ForceFullGc();
            long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);
            int baselineHandles = GetProcessHandleCount();

            const int stressCycles = 6;
            for (int cycle = 0; cycle < stressCycles; cycle++)
            {
                string cycleDir = Path.Combine(tempRoot, $"cycle_{cycle:D2}");
                RunSingleLegacyEditRepackCycle(
                    cycleDir,
                    cycle,
                    fixture56Lz4, entry56Lz4, pathId56Lz4,
                    fixture56Lzma, entry56Lzma, pathId56Lzma,
                    fixture20194, entry20194, pathId20194,
                    syntheticRawV3, syntheticWebV3, syntheticFmt8MetaAtEnd);

                // Immediate recursive delete proves zero open OS file handles on both sources and outputs.
                Assert.False(Directory.Exists(cycleDir));
            }

            ForceFullGc();
            long finalHeap = GC.GetTotalMemory(forceFullCollection: true);
            int finalHandles = GetProcessHandleCount();

            long heapDeltaBytes = finalHeap - baselineHeap;
            int handleDelta = finalHandles - baselineHandles;

            _output.WriteLine(
                $"6-cycle legacy streaming edit/repack stress (36 edits across 5.6 LZ4HC, 5.6 LZMA, 2019.4, UnityRaw v3, UnityWeb v3, fmt 8): " +
                $"baselineHeap={baselineHeap / 1024.0:F1} KiB, finalHeap={finalHeap / 1024.0:F1} KiB (delta={heapDeltaBytes / 1024.0:F1} KiB), " +
                $"handles {baselineHandles} -> {finalHandles} (delta={handleDelta})");

            Assert.True(
                heapDeltaBytes < 24L * 1024L * 1024L,
                $"Managed heap grew unexpectedly across {stressCycles} legacy edit/repack cycles: delta={heapDeltaBytes / 1048576.0:F2} MiB.");

            if (baselineHandles > 0 && finalHandles > 0)
            {
                Assert.True(
                    handleDelta <= 24,
                    $"OS handle count increased across {stressCycles} legacy edit/repack cycles (baseline={baselineHandles}, final={finalHandles}, delta={handleDelta}).");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void RunSingleLegacyEditRepackCycle(
        string cycleDir,
        int cycleIndex,
        string fixture56Lz4, string entry56Lz4, long pathId56Lz4,
        string fixture56Lzma, string entry56Lzma, long pathId56Lzma,
        string fixture20194, string entry20194, long pathId20194,
        byte[] syntheticRawV3,
        byte[] syntheticWebV3,
        byte[] syntheticFmt8MetaAtEnd)
    {
        Directory.CreateDirectory(cycleDir);

        string src56Lz4 = Path.Combine(cycleDir, "src_56_lz4.bundle");
        string out56Lz4 = Path.Combine(cycleDir, "out_56_lz4.bundle");
        string src56Lzma = Path.Combine(cycleDir, "src_56_lzma.bundle");
        string out56Lzma = Path.Combine(cycleDir, "out_56_lzma.bundle");
        string src20194 = Path.Combine(cycleDir, "src_2019_4.bundle");
        string out20194 = Path.Combine(cycleDir, "out_2019_4.bundle");
        string srcRawV3 = Path.Combine(cycleDir, "src_raw_v3.bundle");
        string outRawV3 = Path.Combine(cycleDir, "out_raw_v3.bundle");
        string srcWebV3 = Path.Combine(cycleDir, "src_web_v3.bundle");
        string outWebV3 = Path.Combine(cycleDir, "out_web_v3.bundle");
        string srcFmt8 = Path.Combine(cycleDir, "src_fmt8.assets");
        string outFmt8 = Path.Combine(cycleDir, "out_fmt8.assets");

        File.Copy(fixture56Lz4, src56Lz4);
        File.Copy(fixture56Lzma, src56Lzma);
        File.Copy(fixture20194, src20194);
        File.WriteAllBytes(srcRawV3, syntheticRawV3);
        File.WriteAllBytes(srcWebV3, syntheticWebV3);
        File.WriteAllBytes(srcFmt8, syntheticFmt8MetaAtEnd);

        string payloadText = $"legacy-stress-cycle-{cycleIndex}-" + new string((char)('A' + ((cycleIndex + 1) % 26)), 96);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadText);

        // 1. Real Unity 5.6 LZ4HC
        AssetStudio.Editing.BundleTextAssetEditor.WriteRepackedCopy(
            src56Lz4, entry56Lz4, pathId56Lz4, payloadBytes, out56Lz4, AssetStudio.Editing.UnityFsCompressionMode.Lz4HC);
        VerifyTextAssetPayload(out56Lz4, pathId56Lz4, payloadText, siblingPathId: null, expectedSiblingText: null);

        // 2. Real Unity 5.6 LZMA
        AssetStudio.Editing.BundleTextAssetEditor.WriteRepackedCopy(
            src56Lzma, entry56Lzma, pathId56Lzma, payloadBytes, out56Lzma, AssetStudio.Editing.UnityFsCompressionMode.Lzma);
        VerifyTextAssetPayload(out56Lzma, pathId56Lzma, payloadText, siblingPathId: null, expectedSiblingText: null);

        // 3. Real Unity 2019.4
        AssetStudio.Editing.BundleTextAssetEditor.WriteRepackedCopy(
            src20194, entry20194, pathId20194, payloadBytes, out20194, AssetStudio.Editing.UnityFsCompressionMode.Lz4);
        VerifyTextAssetPayload(out20194, pathId20194, payloadText, siblingPathId: null, expectedSiblingText: null);

        // 4. Synthetic UnityRaw v3
        AssetStudio.Editing.BundleTextAssetEditor.WriteRepackedCopy(
            srcRawV3, "CAB-stress-raw", 101L, payloadBytes, outRawV3, AssetStudio.Editing.UnityFsCompressionMode.None);
        VerifyTextAssetPayload(outRawV3, 101L, payloadText, siblingPathId: 102L, expectedSiblingText: "sibling-untouched-17");

        // 5. Synthetic UnityWeb v3 (LZMA-alone)
        AssetStudio.Editing.BundleTextAssetEditor.WriteRepackedCopy(
            srcWebV3, "CAB-stress-web", 101L, payloadBytes, outWebV3, AssetStudio.Editing.UnityFsCompressionMode.Lzma);
        VerifyTextAssetPayload(outWebV3, 101L, payloadText, siblingPathId: 102L, expectedSiblingText: "sibling-untouched-17");

        // 6. Synthetic < 9 (Format 8) metadata-at-end SerializedFile
        AssetStudio.Editing.TextAssetEditor.WriteEditedCopy(srcFmt8, 1L, payloadBytes, outFmt8);
        VerifyTextAssetPayload(outFmt8, 1L, payloadText, siblingPathId: 2L, expectedSiblingText: "sibling-untouched-8");

        // Zero temp/staging file leaks inside cycle directory
        Assert.Empty(Directory.EnumerateFiles(cycleDir, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(12, Directory.EnumerateFiles(cycleDir, "*", SearchOption.AllDirectories).Count());

        // Immediate delete of every source and output file proves zero open OS handle leaks
        Directory.Delete(cycleDir, recursive: true);
    }

    private static (string EntryName, long PathId) DiscoverFirstTextAsset(string bundlePath)
    {
        using var mgr = new AssetsManager { LazyLoading = false, AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false };
        mgr.LoadFiles(bundlePath);
        SerializedFile sf = Assert.Single(mgr.assetsFileList);
        TextAsset ta = sf.Objects.OfType<TextAsset>().First();
        return (sf.fileName, ta.m_PathID);
    }

    private static void VerifyTextAssetPayload(
        string containerPath,
        long editedPathId,
        string expectedText,
        long? siblingPathId,
        string? expectedSiblingText)
    {
        using var mgr = new AssetsManager { LazyLoading = false, AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false };
        mgr.LoadFiles(containerPath);
        SerializedFile sf = Assert.Single(mgr.assetsFileList);
        TextAsset edited = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_PathID == editedPathId);
        Assert.Equal(expectedText, Encoding.UTF8.GetString(edited.m_Script));

        if (siblingPathId.HasValue && expectedSiblingText != null)
        {
            TextAsset sibling = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_PathID == siblingPathId.Value);
            Assert.Equal(expectedSiblingText, Encoding.UTF8.GetString(sibling.m_Script));
        }

        mgr.Clear();
    }

    private static byte[] EncodeLegacyStressTextAsset(string name, string script, string pathName)
    {
        using var ms = new MemoryStream();
        WriteStressAlignedStringLE(ms, name);
        WriteStressAlignedStringLE(ms, script);
        WriteStressAlignedStringLE(ms, pathName);
        return ms.ToArray();
    }

    private static byte[] BuildStressLegacyFormat17SerializedFile()
    {
        const int headerSize = 20;
        byte[] obj1 = EncodeLegacyStressTextAsset("StressPrimary", "initial-17", "assets/p.txt");
        byte[] obj2 = EncodeLegacyStressTextAsset("StressSibling", "sibling-untouched-17", "assets/s.txt");
        uint obj2RelOffset = (uint)((obj1.Length + 7) & ~7);

        using var ms = new MemoryStream();
        ms.Write(new byte[headerSize]);
        WriteStressNullUtf8(ms, "5.6.7f1");
        WriteStressInt32LE(ms, (int)BuildTarget.StandaloneWindows64);
        ms.WriteByte(0); // no TypeTrees
        WriteStressInt32LE(ms, 1); // typeCount
        WriteStressInt32LE(ms, (int)ClassIDType.TextAsset);
        ms.WriteByte(0); // stripped
        WriteStressInt16LE(ms, -1); // scriptTypeIndex
        ms.Write(new byte[16]); // oldTypeHash

        WriteStressInt32LE(ms, 2); // objectCount
        while (ms.Position % 4 != 0) ms.WriteByte(0);
        WriteStressInt64LE(ms, 101L);
        WriteStressUInt32LE(ms, 0u);
        WriteStressUInt32LE(ms, (uint)obj1.Length);
        WriteStressInt32LE(ms, 0);

        while (ms.Position % 4 != 0) ms.WriteByte(0);
        WriteStressInt64LE(ms, 102L);
        WriteStressUInt32LE(ms, obj2RelOffset);
        WriteStressUInt32LE(ms, (uint)obj2.Length);
        WriteStressInt32LE(ms, 0);

        WriteStressInt32LE(ms, 0); // scriptTypes
        WriteStressInt32LE(ms, 0); // externals
        ms.WriteByte(0);           // userInformation

        uint metaSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0) ms.WriteByte(0);
        uint dataOffset = (uint)ms.Position;
        ms.Write(obj1);
        while ((ms.Position - dataOffset) % 8 != 0) ms.WriteByte(0);
        ms.Write(obj2);

        byte[] bytes = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), metaSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), (uint)bytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 17u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12, 4), dataOffset);
        bytes[16] = 0;
        return bytes;
    }

    private static byte[] BuildStressLegacyBundleV3(string signature, string entryPath, byte[] entryPayload)
    {
        int dirLen = 4 + Encoding.UTF8.GetByteCount(entryPath) + 1 + 8;
        int firstOffset = (dirLen + 3) & ~3;

        using var payloadMs = new MemoryStream();
        WriteStressInt32BE(payloadMs, 1);
        WriteStressNullUtf8(payloadMs, entryPath);
        WriteStressUInt32BE(payloadMs, (uint)firstOffset);
        WriteStressUInt32BE(payloadMs, (uint)entryPayload.Length);
        while (payloadMs.Position < firstOffset) payloadMs.WriteByte(0);
        payloadMs.Write(entryPayload);
        byte[] uncompressed = payloadMs.ToArray();

        byte[] stored;
        if (string.Equals(signature, "UnityWeb", StringComparison.Ordinal))
        {
            using var inMs = new MemoryStream(uncompressed, writable: false);
            using var outMs = new MemoryStream();
            SevenZipHelper.StreamCompressAlone(inMs, outMs, uncompressed.Length);
            stored = outMs.ToArray();
        }
        else
        {
            stored = uncompressed;
        }

        using var ms = new MemoryStream();
        WriteStressNullUtf8(ms, signature);
        WriteStressUInt32BE(ms, 3u);
        WriteStressNullUtf8(ms, "3.x.x");
        WriteStressNullUtf8(ms, "5.6.7f1");
        long minPos = ms.Position;
        WriteStressUInt32BE(ms, 0u);
        long hdrPos = ms.Position;
        WriteStressUInt32BE(ms, 0u);
        WriteStressUInt32BE(ms, 1u);
        WriteStressInt32BE(ms, 1);
        WriteStressUInt32BE(ms, (uint)stored.Length);
        WriteStressUInt32BE(ms, (uint)uncompressed.Length);
        long completePos = ms.Position;
        WriteStressUInt32BE(ms, 0u);
        WriteStressUInt32BE(ms, (uint)firstOffset);
        uint headerSize = (uint)ms.Position;
        ms.Write(stored);

        byte[] bytes = ms.ToArray();
        uint completeSize = (uint)bytes.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)minPos, 4), completeSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)hdrPos, 4), headerSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)completePos, 4), completeSize);
        return bytes;
    }

    private static byte[] BuildStressFormat8MetaAtEndSerializedFile()
    {
        const uint dataOffset = 16u;
        byte[] obj1 = EncodeLegacyStressTextAsset("Fmt8Primary", "initial-8", "assets/fmt8_a.txt");
        byte[] obj2 = EncodeLegacyStressTextAsset("Fmt8Sibling", "sibling-untouched-8", "assets/fmt8_b.txt");

        using var dataMs = new MemoryStream();
        dataMs.Write(obj1);
        while (dataMs.Position % 4 != 0) dataMs.WriteByte(0);
        uint obj2RelOffset = (uint)dataMs.Position;
        dataMs.Write(obj2);
        while (dataMs.Position % 4 != 0) dataMs.WriteByte(0);
        byte[] dataRegion = dataMs.ToArray();

        using var metaMs = new MemoryStream();
        metaMs.WriteByte(0); // LE
        WriteStressNullUtf8(metaMs, "3.5.7f6");
        WriteStressInt32LE(metaMs, (int)BuildTarget.StandaloneWindows64);
        WriteStressInt32LE(metaMs, 0); // typeCount = 0 (legacy without embedded TypeTree entries)
        WriteStressInt32LE(metaMs, 0); // bigIDEnabled
        WriteStressInt32LE(metaMs, 2); // objectCount
        // Object 1
        WriteStressInt32LE(metaMs, 1);
        WriteStressUInt32LE(metaMs, 0u);
        WriteStressUInt32LE(metaMs, (uint)obj1.Length);
        WriteStressInt32LE(metaMs, (int)ClassIDType.TextAsset);
        WriteStressUInt16LE(metaMs, (ushort)ClassIDType.TextAsset);
        WriteStressUInt16LE(metaMs, 0);
        // Object 2
        WriteStressInt32LE(metaMs, 2);
        WriteStressUInt32LE(metaMs, obj2RelOffset);
        WriteStressUInt32LE(metaMs, (uint)obj2.Length);
        WriteStressInt32LE(metaMs, (int)ClassIDType.TextAsset);
        WriteStressUInt16LE(metaMs, (ushort)ClassIDType.TextAsset);
        WriteStressUInt16LE(metaMs, 0);

        WriteStressInt32LE(metaMs, 0); // externals
        metaMs.WriteByte(0);           // userInformation
        byte[] metaRegion = metaMs.ToArray();

        uint totalSize = dataOffset + (uint)dataRegion.Length + (uint)metaRegion.Length;
        using var fileMs = new MemoryStream(checked((int)totalSize));
        WriteStressUInt32BE(fileMs, (uint)metaRegion.Length);
        WriteStressUInt32BE(fileMs, totalSize);
        WriteStressUInt32BE(fileMs, 8u);
        WriteStressUInt32BE(fileMs, dataOffset);
        fileMs.Write(dataRegion);
        fileMs.Write(metaRegion);
        return fileMs.ToArray();
    }

    private static void WriteStressNullUtf8(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        s.Write(bytes);
        s.WriteByte(0);
    }

    private static void WriteStressAlignedStringLE(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteStressInt32LE(s, bytes.Length);
        s.Write(bytes);
        while (s.Position % 4 != 0) s.WriteByte(0);
    }

    private static void WriteStressInt16LE(Stream s, short v) { Span<byte> b = stackalloc byte[2]; System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(b, v); s.Write(b); }
    private static void WriteStressUInt16LE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
    private static void WriteStressInt32LE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v); s.Write(b); }
    private static void WriteStressUInt32LE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    private static void WriteStressInt64LE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v); s.Write(b); }
    private static void WriteStressInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteStressUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
}
