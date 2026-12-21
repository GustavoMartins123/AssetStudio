using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LazyReaderLifetimeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("lazy-readers-");

    public void Dispose() => root.Delete(recursive: true);

    [Theory]
    [InlineData("5.6", "lz4", false)]
    [InlineData("5.6", "lzma", true)]
    [InlineData("2022.3", "lz4", false)]
    [InlineData("2022.3", "lz4", true)]
    [InlineData("6000.5", "lzma", false)]
    [InlineData("6000.5", "lzma", true)]
    public async Task BundleReaderIsValidThroughoutNotification(string version, string encoding, bool pin)
    {
        var path = Path.Combine(root.FullName, "test.bundle");
        File.Copy(UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/{encoding}/fixture"), path);
        using var manager = new AssetsManager { LazyLoading = true, ShouldKeepFileCallback = _ => pin };
        int calls = 0;
        Exception? error = null;
        manager.OnLazySerializedFileIndexed = (file, bundle, _, _) =>
        {
            calls++;
            // The worker isolates exceptions from observers. Capture assertions for the test thread.
            error = Record.Exception(() =>
            {
                Assert.NotNull(bundle);
                Assert.Same(file, bundle.assetsFile);
                Assert.Equal(file.m_Objects.Count, manager.ProjectIndex.Count);
                CheckReader(bundle);
            });
        };
        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Equal(1, calls);
        Assert.Null(error);
        Assert.Equal(pin ? 1 : 0, manager.SnapshotAssetsFiles().Length);
        manager.Clear(false);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BuildSettingsReaderIsReleasedEvenWhenTheObserverThrowsOrChangesSession(
        bool observerThrows, bool supersede)
    {
        var path = Path.Combine(root.FullName, "globalgamemanagers");
        byte[] payload = new byte[8]; // Empty arrays for scenes and preloaded plugins.
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1",
            [(11L, (int)ClassIDType.BuildSettings, payload, true),
             (12L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary("next", "next"), true)]));
        using var manager = new AssetsManager { LazyLoading = true };
        Exception? error = null;
        Stream? borrowed = null;
        manager.OnLazySerializedFileIndexed = (file, _, settings, _) =>
        {
            error = Record.Exception(() =>
            {
                Assert.NotNull(settings);
                borrowed = settings.reader.BaseStream;
                Assert.NotSame(file.reader.BaseStream, borrowed);
                Assert.False(settings.IsTruncated);
                Assert.Equal(11, settings.m_PathID);
                CheckReader(settings);
            });
            if (supersede)
                manager.AdvanceSessionGeneration();
            if (observerThrows)
                throw new InvalidOperationException("observer failure");
        };
        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Null(error);
        Assert.NotNull(borrowed);
        Assert.False(borrowed.CanRead);
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.False(manager.WaitForAssetsFileLoaded(path, 0));
        Assert.False(manager.WaitForAssetsFileLoaded(Path.GetFileName(path), 0));
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static void CheckReader(AssetStudio.Object obj)
    {
        byte[] bytes = obj.GetRawData();
        Assert.NotEmpty(bytes);
        Assert.Equal((long)obj.byteSize, bytes.LongLength);
        obj.reader.Reset();
        Assert.Equal(obj.reader.byteStart, obj.reader.Position);
        Assert.Equal(bytes, obj.reader.ReadBytes(bytes.Length));
        obj.reader.Reset();
        Assert.Equal(bytes[0], obj.reader.ReadByte());
    }

    [Fact]
    public void ReusableIndexRowPreservesInlineAndLegacyMetadataAndPublicSnapshots()
    {
        var type = new SerializedType { classID = (int)ClassIDType.TextAsset };
        var types = new List<SerializedType> { type };
        var store = new CompactObjectInfoStore(2, types);
        var objects = new CompactObjectInfoList(store);
        var extended = new ObjectInfo
        {
            m_PathID = -21, byteStart = (1L << 32) + 40, byteSize = 47, classID = -8,
            typeID = -4, isDestroyed = 2, stripped = 3, serializedType = null
        };
        var inline = new ObjectInfo
        {
            m_PathID = 14, byteStart = 1024, byteSize = 136, classID = type.classID,
            typeID = 0, isDestroyed = 0, stripped = 7, serializedType = type
        };
        objects.Add(extended);
        objects.Add(inline);
        var snapshot = objects[0];
        var scratch = new ObjectInfo();
        Assert.Same(scratch, objects.ReadForIndex(0, scratch));
        Assert.Equal(extended, scratch);
        Assert.Same(scratch, objects.ReadForIndex(1, scratch));
        Assert.Equal(inline, scratch);
        Assert.Equal(extended, snapshot);
        Assert.NotSame(snapshot, objects[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => objects.ReadForIndex(2, scratch));
        CompactObjectInfoList external = new List<ObjectInfo> { extended, inline };
        Assert.Same(extended, external.ReadForIndex(0, scratch));
        Assert.Same(inline, external.ReadForIndex(1, scratch));

        // Check the hot path after both descriptor types have been exercised.
        long before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (int i = 0; i < 20_000; i++)
            sum += objects.ReadForIndex(i & 1, scratch).m_PathID;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(-70_000L, sum);
        Assert.Equal(0L, allocated);
    }
}
