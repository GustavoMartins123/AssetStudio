using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AssetContainerLoadingTests
{
    [Theory]
    [InlineData("scene.apk", "assets/bin/Data/")]
    [InlineData("scene.aab", "base/assets/bin/Data/")]
    [InlineData("scene.obb", "assets/bin/Data/")]
    [InlineData("scene.zip", "module/assets/bin/Data/")]
    public void AndroidPackages_ResolveSiblingResourcesAndIgnoreNonAssetMembers(string fileName, string prefix)
    {
        byte[] data = SerializedText("Phone", "Android");
        byte[] resource = "resource from the mobile package"u8.ToArray();
        byte[] zip = Archive(CompressionLevel.Optimal,
            (prefix + "level0", data), ("META-INF/not-in-project.assets", data),
            (prefix + "shared.resS", resource), ("outside.resource", resource));

        using var manager = new AssetsManager();
        var context = Read(manager, fileName, zip);
        Assert.Empty(context.Diagnostics);
        var file = Assert.Single(manager.SnapshotAssetsFiles());
        Assert.Equal("level0", file.fileName);
        Assert.Equal(Path.GetFullPath(fileName) + "!" + prefix.TrimEnd('/'), file.originalPath);
        Assert.True(manager.TryGetBundleScopedResourceReader(file.originalPath, "shared.resS", "shared.resS", out var reader));
        Assert.Equal(resource, reader.ReadBytes(resource.Length));
        Assert.False(context.ImportFilesHash.ContainsKey("outside.resource"));
        Assert.False(context.ImportFilesHash.ContainsKey("not-in-project.assets"));
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression, true)]
    [InlineData(CompressionLevel.Optimal, false)]
    public void NestedXapk_StoredSlicesAndInflatedEntriesRemainReadableUntilClear(CompressionLevel compression, bool zeroCopy)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xapk");
        var resource = new byte[100_000];
        new Random(47).NextBytes(resource);
        byte[] apk = Archive(compression, ("assets/bin/Data/audio.resource", resource));
        byte[] package = Archive(compression, ("game.apk", apk));
        try
        {
            File.WriteAllBytes(path, package);
            using var manager = new AssetsManager();
            var context = new LoadContext(1, sessionGeneration: manager.SessionGeneration);
            AssetContainerLoader.LoadFile(manager, path, context);
            Assert.Empty(context.Diagnostics);
            Assert.True(manager.TryGetBundleScopedResourceReader(
                path + "!game.apk!assets/bin/Data", "audio.resource", "audio.resource", out var reader));
            var stream = reader.BaseStream;
            Assert.Equal(zeroCopy, stream is SubStream { SharedHandle: not null });
            Assert.Equal(resource, reader.ReadBytes(resource.Length));
            Assert.Equal((long)apk.Length + resource.Length, context.NestedExtractedBytes);
            Assert.Equal(zeroCopy ? 0L : context.NestedExtractedBytes, context.InMemoryExtractedBytes);
            manager.Clear(resetSharedState: false);
            Assert.False(stream.CanRead);
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WebDataDirectory_IsPreservedWhenTheLastEntryIsAlsoAValidBundle()
    {
        byte[] bundle = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-web", SerializedText("Web", "content"));
        byte[] archive = WebData("data.unity3d", bundle);
        using var reader = AssetInputReader.OpenOwned("game.data", new MemoryStream(archive));
        Assert.Equal(FileType.WebFile, reader.FileType);
        Assert.Equal(archive.Length, reader.BaseStream.Length);
        var web = new WebFile(reader);
        var entry = Assert.Single(web.fileList);
        using var data = entry.stream;
        Assert.Equal("data.unity3d", entry.path);
        Assert.Equal(bundle.Length, data.Length);
        byte[] actual = new byte[bundle.Length];
        data.ReadExactly(actual);
        Assert.Equal(bundle, actual);
    }

    [Fact]
    public void PrefixedBundle_StillOpensAtTheEmbeddedHeaderWithoutAWebDataDirectory()
    {
        byte[] bundle = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-prefix", SerializedText("Prefixed", "content"));
        byte[] bytes = [.. "custom-prefix"u8, .. bundle];
        using var reader = AssetInputReader.OpenOwned("prefixed.bundle", new MemoryStream(bytes));
        Assert.Equal(FileType.BundleFile, reader.FileType);
        Assert.Equal(bundle, reader.ReadBytes(bundle.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GzipWebData_MultibundleLoadsBothSerializedFilesAfterParentsClose(bool lazy)
    {
        byte[] first = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-first", SerializedText("One", "first payload"));
        byte[] second = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-second", SerializedText("Two", "second payload"));
        byte[] web = WebData("data.unity3d", [.. first, .. second]);
        var directory = Directory.CreateTempSubdirectory("asset-web-");
        string path = Path.Combine(directory.FullName, "game.data.gz");
        try
        {
            File.WriteAllBytes(path, Compress(web, brotli: false));
            using var manager = new AssetsManager { LazyLoading = lazy };
            var result = manager.LoadFilesWithResult([path]);
            Assert.True(result.IsSuccess, string.Join(Environment.NewLine, result.Diagnostics));
            var files = manager.SnapshotAssetsFiles().OrderBy(file => file.fileName).ToArray();
            Assert.Equal(new[] { "CAB-first", "CAB-second" }, files.Select(file => file.fileName));
            Assert.All(files, file => Assert.Equal(path, file.originalPath));
            if (lazy)
            {
                Assert.Equal(2, manager.ProjectIndex.Count);
                Assert.All(files, file => Assert.Empty(file.Objects));
            }
            else
            {
                var texts = files.Select(file => Assert.IsType<TextAsset>(Assert.Single(file.Objects))).ToArray();
                Assert.Equal(new[] { "One", "Two" }, texts.Select(text => text.m_Name));
                Assert.Equal(new[] { "first payload", "second payload" }, texts.Select(text => Encoding.UTF8.GetString(text.m_Script)));
            }
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public void ReverseOrderedSplits_PreserveDirectoryAndNumericPartOrder()
    {
        var data = SerializedText("Reverse", string.Concat(Enumerable.Repeat("asset", 100)));
        const int count = 13;
        var parts = Enumerable.Range(0, count)
            .Reverse()
            .Select(index => ($"content/main.assets.split{index}",
                data[(data.Length * index / count)..(data.Length * (index + 1) / count)]))
            .ToArray();
        using var manager = new AssetsManager();
        var context = Read(manager, "parts.zip", Archive(CompressionLevel.Optimal, parts));
        Assert.Empty(context.Diagnostics);
        var file = Assert.Single(manager.SnapshotAssetsFiles());
        Assert.Equal("main.assets", file.fileName);
        Assert.Equal(Path.GetFullPath("parts.zip") + "!content", file.originalPath);
        Assert.Equal((long)data.Length, context.NestedExtractedBytes);
        file.reader.Position = 0;
        Assert.Equal(data, file.reader.ReadBytes(data.Length));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void CorruptSplit_DoesNotRegisterPartialReaderOrDiscardOtherFiles(int secondIndex)
    {
        byte[] zip = Archive(CompressionLevel.Optimal,
            ("bad.resource.split0", "bad"u8.ToArray()), ("bad.resource.split" + secondIndex, "part"u8.ToArray()),
            ("ok.assets", SerializedText("Good", "fine")));

        using var manager = new AssetsManager();
        var context = Read(manager, "incomplete.zip", zip);
        Assert.Equal("ok.assets", Assert.Single(manager.SnapshotAssetsFiles()).fileName);
        Assert.False(manager.resourceFileReaders.ContainsKey("bad.resource"));
        var diagnostic = Assert.Single(context.Diagnostics);
        Assert.Contains("missing or duplicate parts", diagnostic.Message);
    }

    [Theory]
    [InlineData("sound.resource.split0", true, 0)]
    [InlineData("abc.split12345", true, 12345)]
    [InlineData(".split0", false, 0)]
    [InlineData("abc.split00", false, 0)]
    [InlineData("abc.split-1", false, 0)]
    [InlineData("abc.Split1", false, 0)]
    [InlineData("abc.split1.txt", false, 0)]
    public void SplitRecognition_UsesCanonicalSuffix(string name, bool expected, int expectedPart)
    {
        Assert.Equal(expected, ZipEntryPlan.TryParseZipSplitPart(name, out int start, out int part));
        if (expected)
        {
            Assert.Equal(expectedPart, part);
            Assert.Equal(".split" + expectedPart, name[start..]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decompress_GzipAndBrotliReadExactlyTheConfiguredVolumeAndCloseInput(bool brotli)
    {
        byte[] original = SerializedText("test", "payload");
        byte[] compressed = Compress(original, brotli);
        using var source = new MemoryStream(compressed);
        using var output = ContainerStreamExtraction.DecompressContainerStream(
            new FileReader("compressed", source), brotli, original.Length);
        Assert.False(source.CanRead);
        Assert.Equal(FileType.AssetsFile, output.FileType);
        Assert.Equal(original, output.ReadBytes(original.Length));

        using var shortSource = new MemoryStream(compressed);
        var error = Assert.Throws<InvalidDataException>(() => ContainerStreamExtraction.DecompressContainerStream(
            new FileReader("short", shortSource), brotli, original.Length - 1));
        Assert.False(shortSource.CanRead);
        Assert.True(AssetLimitViolation.TryExtract(error, out var code, out var stage, out _, out _));
        Assert.Equal(AssetDiagnosticCode.NestedVolumeExceeded, code);
        Assert.Equal(AssetOperationStage.Decompression, stage);
    }

    [Fact]
    public void Extraction_WhenRamBudgetIsReachedMidRead_SpillsWithoutTruncatingTheInput()
    {
        byte[] payload = new byte[700_123];
        new Random(17).NextBytes(payload);
        var context = new LoadContext(1);
        using var source = new MemoryStream(payload);
        string temporaryPath;
        using (var result = ContainerStreamExtraction.CopyContainerEntryWithLimits(source, "entry.resource",
            "zipentry", 0, null, 150_000, context, null))
        {
            temporaryPath = Assert.IsType<FileStream>(result).Name;
            Assert.Equal(0, result.Position);
            var actual = new byte[payload.Length];
            result.ReadExactly(actual);
            Assert.Equal(payload, actual);
            Assert.Equal(-1, result.ReadByte());
        }
        Assert.False(File.Exists(temporaryPath));
        Assert.Equal((long)payload.Length, context.NestedExtractedBytes);
        Assert.Equal(0, context.InMemoryExtractedBytes);
    }

    [Fact]
    public void CopyCancellation_StopsBeforeAccountingOrRetainingTheCanceledChunk()
    {
        using var source = new MemoryStream(new byte[1_000_000]);
        var context = new LoadContext(1);
        int checks = 0;
        Assert.Throws<OperationCanceledException>(() =>
            ContainerStreamExtraction.CopyContainerEntryWithLimits(source, "cancel", "zipentry",
                0, null, long.MaxValue, context, () =>
                {
                    if (++checks == 2)
                    {
                        throw new OperationCanceledException();
                    }
                }));
        Assert.Equal(2, checks);
        Assert.InRange(context.NestedExtractedBytes, 1L, source.Position - 1);
        Assert.Equal(0, context.InMemoryExtractedBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CanceledOrSupersededInput_DoesNotRegisterResourcesOrLeaveTheReaderOpen(bool superseded)
    {
        using var manager = new AssetsManager();
        using var cancel = new CancellationTokenSource();
        var context = new LoadContext(1, cancellationToken: cancel.Token, sessionGeneration: manager.SessionGeneration);
        using var source = new MemoryStream(Archive(CompressionLevel.Optimal, ("orphan.resS", "data"u8.ToArray())));
        var reader = new FileReader("stop.zip", source);
        if (superseded)
        {
            manager.AdvanceSessionGeneration();
        }
        else
        {
            cancel.Cancel();
        }
        Assert.Throws<OperationCanceledException>(() => AssetContainerLoader.LoadFile(manager, reader, context));
        Assert.False(source.CanRead);
        Assert.Empty(manager.resourceFileReaders);
        Assert.Empty(context.TrackedResourceReaders);
        Assert.Empty(context.Diagnostics);
    }

    [Fact]
    public void HeaderReadFailure_ClosesTheTransferredInput()
    {
        using var source = new InvalidHeaderStream();
        Assert.Throws<IOException>(() => AssetInputReader.OpenOwned("broken.dat", source, plain: true));
        Assert.False(source.CanRead);
    }

    [Fact]
    public void CorruptPath_CancelDuringDirectoryValidation_DoesNotPublishEarlierMembers()
    {
        using var manager = new AssetsManager();
        using var cancel = new CancellationTokenSource();
        var context = new LoadContext(1, onDiagnostic: _ => cancel.Cancel(),
            cancellationToken: cancel.Token, sessionGeneration: manager.SessionGeneration);
        byte[] archive = Archive(CompressionLevel.Optimal,
            ("would-have-loaded.resS", "data"u8.ToArray()), ("../unsafe.resS", "data"u8.ToArray()));
        using var source = new MemoryStream(archive);

        Assert.Throws<OperationCanceledException>(() => AssetContainerLoader.LoadFile(
            manager, new FileReader("unsafe.zip", source), context));
        Assert.Single(context.Diagnostics);
        Assert.False(source.CanRead);
        Assert.Empty(manager.resourceFileReaders);
        Assert.Equal(0, context.NestedExtractedBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedZip_RollsBackReplacedResourceAndEarlierSerializedFileThenAllowsRetry(bool cancel)
    {
        var directory = Directory.CreateTempSubdirectory("asset-incomplete-");
        string path = Path.Combine(directory.FullName, "project.zip");
        const string resource = "shared.resS";
        const string bundle = "content/part.bundle";
        byte[] serialized = SerializedText("Survivor", "recovered");
        byte[] valid = RuntimeGameCaptureTests.BuildLz4Bundle("CAB-second", SerializedText("Second", "also loaded"));
        byte[] Package(byte[] bytes) => Archive(CompressionLevel.NoCompression,
            ("content/level0", serialized), (bundle, bytes), ("content/" + resource, "replacement"u8.ToArray()));

        try
        {
            File.WriteAllBytes(path, Package(cancel ? valid : "UnityFS\0"u8.ToArray()));
            using var manager = new AssetsManager { ReportInputFailures = true };
            using var cancellation = new CancellationTokenSource();
            using var previous = new BinaryReader(new MemoryStream("original"u8.ToArray()));
            manager.RegisterResourceFileReader(previous, resource);
            Stream? replacement = null;
            Stream? loadedFile = null;
            manager.InstanceLogger = new LoadObserver(message =>
            {
                if (message.EndsWith("!" + bundle, StringComparison.Ordinal))
                {
                    replacement = manager.resourceFileReaders[resource].BaseStream;
                    loadedFile = manager.SnapshotAssetsFiles().Single().reader.BaseStream;
                    if (cancel)
                        cancellation.Cancel();
                }
            });

            if (cancel)
            {
                var result = manager.LoadFilesWithResult([path], cancellation.Token);
                Assert.True(result.IsCanceled);
                Assert.Equal(0, result.Value);
                Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == AssetDiagnosticCode.OperationCanceled);
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => manager.LoadFiles(path));
            }

            Assert.NotNull(replacement);
            Assert.NotNull(loadedFile);
            Assert.False(replacement.CanRead);
            Assert.False(loadedFile.CanRead);
            Assert.Same(previous, manager.resourceFileReaders[resource]);
            Assert.Equal("original"u8.ToArray(), previous.ReadBytes(8));
            Assert.Empty(manager.bundleResourceFileReaders);
            Assert.Empty(manager.SnapshotAssetsFiles());
            Assert.Equal(0, manager.ProjectIndex.Count);

            manager.InstanceLogger = null;
            using (var exclusive = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
                exclusive.Write(Package(valid));
            var retried = manager.LoadFilesWithResult([path]);
            Assert.True(retried.IsSuccess, string.Join(Environment.NewLine, retried.Diagnostics));
            Assert.Equal(2, retried.Value);
            Assert.Equal("replacement"u8.ToArray(), manager.resourceFileReaders[resource].ReadBytes(11));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public void NestedPackages_RespectPerLoadPolicyAndKeepRootAccountingIndependent()
    {
        const int depth = 7;
        byte[] payload = SerializedText("Deep", "accepted by the configured reader");
        long expectedBytes = 0;
        for (int i = 0; i < depth; i++)
        {
            expectedBytes += payload.Length;
            payload = Archive(CompressionLevel.Optimal, (i == 0 ? "leaf.assets" : $"layer{i}.zip", payload));
        }

        using var manager = new AssetsManager();
        var shallow = new LoadContext(1, sessionGeneration: manager.SessionGeneration,
            limits: new AssetReaderLimits(maxContainerNestingDepth: depth - 1));
        AssetContainerLoader.LoadFile(manager, new FileReader("root.zip", new MemoryStream(payload)), shallow);
        Assert.Equal(AssetDiagnosticCode.NestingDepthExceeded, Assert.Single(shallow.Diagnostics).Code);
        Assert.Empty(manager.SnapshotAssetsFiles());

        var deep = new LoadContext(1, sessionGeneration: manager.SessionGeneration,
            limits: new AssetReaderLimits(maxContainerNestingDepth: depth, maxNestedContainerExtractedBytes: expectedBytes));
        AssetContainerLoader.LoadFile(manager, new FileReader("root.zip", new MemoryStream(payload)), deep);
        Assert.Empty(deep.Diagnostics);
        Assert.Equal(expectedBytes, deep.NestedExtractedBytes);
        Assert.Equal("leaf.assets", Assert.Single(manager.SnapshotAssetsFiles()).fileName);
    }

    [Fact]
    public void LoadFilesForPreview_LazyMode_DoesNotEmitInfoStatusMessages()
    {
        var directory = Directory.CreateTempSubdirectory("assetstudio-preview-log-");
        var path = Path.Combine(directory.FullName, "sample.assets");
        try
        {
            File.WriteAllBytes(path, SerializedText("PreviewItem", "payload"));
            var infoMessages = new System.Collections.Generic.List<string>();
            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new LoadObserver(infoMessages.Add)
            };

            manager.LoadFilesForPreview(path);

            Assert.Single(manager.SnapshotAssetsFiles());
            Assert.Empty(infoMessages);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void LoadFiles_LazyMode_ClosesReadAssetsInfoStatusWithReady()
    {
        var directory = Directory.CreateTempSubdirectory("assetstudio-lazy-log-");
        var path = Path.Combine(directory.FullName, "sample.assets");
        try
        {
            File.WriteAllBytes(path, SerializedText("LazyItem", "payload"));
            var infoMessages = new System.Collections.Generic.List<string>();
            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new LoadObserver(infoMessages.Add)
            };

            manager.LoadFiles(path);

            Assert.Single(manager.SnapshotAssetsFiles());
            Assert.Contains("Read assets...", infoMessages);
            Assert.Equal("Ready", infoMessages[^1]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task LoadFilesForConnectionsAsync_DoesNotEmitInfoStatusMessages()
    {
        var directory = Directory.CreateTempSubdirectory("assetstudio-conn-log-");
        var path = Path.Combine(directory.FullName, "sample.assets");
        try
        {
            File.WriteAllBytes(path, SerializedText("ConnItem", "payload"));
            var infoMessages = new System.Collections.Generic.List<string>();
            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new LoadObserver(infoMessages.Add)
            };

            await manager.LoadFilesForConnectionsAsync(path);

            Assert.Single(manager.SnapshotAssetsFiles());
            Assert.Empty(infoMessages);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void LoadFilesForPreview_WithCancellationToken_SuppressesInfoLogsAndRespectsCancellation()
    {
        var directory = Directory.CreateTempSubdirectory("assetstudio-preview-log-");
        var path = Path.Combine(directory.FullName, "sample.assets");
        try
        {
            File.WriteAllBytes(path, SerializedText("PreviewItem", "payload"));
            var infoMessages = new System.Collections.Generic.List<string>();
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();

            using var canceledManager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new LoadObserver(infoMessages.Add)
            };
            Assert.Throws<OperationCanceledException>(() =>
                canceledManager.LoadFilesForPreview(new[] { path }, canceledCts.Token, lazyBlockDecompression: true));
            Assert.Empty(canceledManager.SnapshotAssetsFiles());
            Assert.Empty(infoMessages);

            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new LoadObserver(infoMessages.Add)
            };
            manager.LoadFilesForPreview(new[] { path }, CancellationToken.None, lazyBlockDecompression: true);

            Assert.Single(manager.SnapshotAssetsFiles());
            Assert.Empty(infoMessages);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class LoadObserver(Action<string> observe) : ILogger
    {
        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent == LoggerEvent.Info)
                observe(message);
        }
    }

    private sealed class InvalidHeaderStream : MemoryStream
    {
        public override long Length => throw new IOException("Read failure during format identification");
    }

    private static LoadContext Read(AssetsManager manager, string path, byte[] archive)
    {
        var context = new LoadContext(1, sessionGeneration: manager.SessionGeneration);
        using var stream = new MemoryStream(archive);
        AssetContainerLoader.LoadFile(manager, new FileReader(path, stream), context);
        Assert.False(stream.CanRead);
        return context;
    }

    private static byte[] SerializedText(string name, string text) =>
        FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1",
            [(30L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary(name, text), true)]);

    private static byte[] Archive(CompressionLevel compression, params (string Name, byte[] Payload)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, payload) in entries)
            {
                using var entry = archive.CreateEntry(name, compression).Open();
                entry.Write(payload);
            }
        }
        return stream.ToArray();
    }

    private static byte[] WebData(string path, byte[] data)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        byte[] name = Encoding.UTF8.GetBytes(path);
        writer.Write("UnityWebData1.0\0"u8);
        int offset = checked((int)stream.Position + 4 * sizeof(int) + name.Length);
        writer.Write(offset);
        writer.Write(offset);
        writer.Write(data.Length);
        writer.Write(name.Length);
        writer.Write(name);
        writer.Write(data);
        return stream.ToArray();
    }

    private static byte[] Compress(byte[] input, bool brotli)
    {
        using var output = new MemoryStream();
        using (Stream codec = brotli
            ? new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true)
            : new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            codec.Write(input);
        }
        return output.ToArray();
    }
}
