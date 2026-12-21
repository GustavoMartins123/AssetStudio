using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class PartialLazyIndexTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("asset-partial-index-");

    public void Dispose() => root.Delete(recursive: true);

    private string CreateFile(int count)
    {
        string path = Path.Combine(root.FullName, "partial.assets");
        var objects = Enumerable.Range(1, count).Select(i =>
            ((long)i, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary($"item-{i}", $"value-{i}"), true)).ToArray();
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1", objects));
        return path;
    }

    private static void StopAndDetach(AssetsManager manager, string path, int percent)
    {
        manager.InstanceProgress = new DecodeProgress(percent, () => manager.InstanceShouldStopLoading = true);
        manager.LoadFiles(path);
        Assert.True(manager.InstanceShouldStopLoading);
        manager.InstanceProgress = null;
        manager.InstanceShouldStopLoading = false;
        manager.ClearLoadedFilesKeepIndex();
        Assert.Empty(manager.SnapshotAssetsFiles());
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(25, 128)]
    [InlineData(50, 17)]
    [InlineData(99, 0)]
    public void ReopenPublishesEveryObjectOnceAndPreservesExistingBindings(int percent, int drained)
    {
        const int count = 512;
        string path = CreateFile(count);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        var index = manager.ProjectIndex;
        StopAndDetach(manager, path, percent);
        int prefix = (count * percent + 99) / 100;
        Assert.Equal(prefix, index.Count);
        Assert.Equal(Enumerable.Range(0, drained), index.DrainPendingIndices(drained));
        var first = index.MaterializeHandle(0);
        var tag = new object();
        first.Tag = tag;
        first.Container = "assets/kept.txt";
        Assert.Null(first.SourceFile);

        Assert.Equal(1, manager.LoadFilesWithResult([path]).Value);
        Assert.Equal(count, index.Count);
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), index.GetHandles().Select(h => h.PathID));
        Assert.Equal(Enumerable.Range(drained, count - drained), index.DrainPendingIndices());
        Assert.Equal("assets/kept.txt", first.Container);
        Assert.Same(tag, first.Tag);
        var file = Assert.Single(manager.SnapshotAssetsFiles());
        Assert.Same(file, first.SourceFile);
        Assert.All(index.GetHandles(), h => Assert.Same(file, h.SourceFile));
        Assert.Equal("item-1", Assert.IsType<TextAsset>(manager.ResolveHandle(first)).m_Name);
        Assert.Equal("item-512", Assert.IsType<TextAsset>(manager.ResolveHandle(index.MaterializeHandle(count - 1))).m_Name);

        manager.ClearLoadedFilesKeepIndex();
        manager.LoadFilesForPreview(path, lazyBlockDecompression: true);
        Assert.Same(Assert.Single(manager.SnapshotAssetsFiles()), first.SourceFile);
        Assert.Empty(index.DrainPendingIndices());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedWorkerCompletesRepeatedStopsAndReusesCompleteCache(bool keep)
    {
        string path = CreateFile(100);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        var index = manager.ProjectIndex;
        StopAndDetach(manager, path, 25);
        Assert.Equal(Enumerable.Range(0, 25), index.DrainPendingIndices());
        StopAndDetach(manager, path, 60);
        Assert.Equal(Enumerable.Range(25, 35), index.DrainPendingIndices());
        StopAndDetach(manager, path, 10);
        Assert.Equal(60, index.Count);
        Assert.Empty(index.DrainPendingIndices());

        int callbacks = 0;
        manager.OnLazySerializedFileIndexed = (_, _, _, _) => callbacks++;
        manager.ShouldKeepFileCallback = _ => keep;
        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Equal(1, callbacks);
        Assert.Equal(100, index.Count);
        Assert.Equal(Enumerable.Range(60, 40), index.DrainPendingIndices());
        Assert.All(index.GetHandles(), h => Assert.Equal(keep, h.SourceFile != null));
        manager.ShouldKeepFileCallback = null;
        manager.ClearLoadedFilesKeepIndex();
        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Equal(1, callbacks);
        Assert.Empty(index.DrainPendingIndices());
        Assert.Empty(manager.SnapshotAssetsFiles());
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task CancelWhileCompletingTheIndexLeavesTheDetachedPrefixIntactForRetry()
    {
        string path = CreateFile(100);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        var index = manager.ProjectIndex;
        StopAndDetach(manager, path, 25);
        var initial = index.GetHandles().Select(h => h.UniqueID).ToArray();
        Assert.Equal(25, initial.Length);
        Assert.Equal(25, index.DrainPendingIndices().Length);
        using var cancel = new CancellationTokenSource();
        manager.InstanceProgress = new DecodeProgress(75, cancel.Cancel);
        var result = await manager.LoadFilesWithResultAsync([path], cancel.Token);
        Assert.Equal(AssetOperationStatus.Canceled, result.Status);
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.Equal(initial, index.GetHandles().Select(h => h.UniqueID));
        Assert.All(index.GetHandles(), h => Assert.Null(h.SourceFile));
        Assert.Empty(index.DrainPendingIndices());
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        manager.InstanceProgress = null;
        manager.LoadFiles(path);
        Assert.Equal(100, index.Count);
        Assert.Equal(Enumerable.Range(25, 75), index.DrainPendingIndices());
    }

    [Fact]
    public void SparseCachedRowsAreNotMistakenForAContiguousPrefix()
    {
        string path = CreateFile(8);
        using var reference = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        reference.LoadFiles(path);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        var index = manager.ProjectIndex;
        foreach (var h in reference.ProjectIndex.GetHandles().Where(h => h.PathID % 2 == 0))
        {
            index.AddRecord(h.SerializedFileName, h.OriginalPath, h.PathID, h.Name, h.Type,
                byteStart: h.ByteStart, byteSize: h.ByteSize, unityVersion: h.UnityVersion);
        }
        Assert.Equal(4, index.DrainPendingIndices().Length);
        manager.LoadFilesForPreview(path, lazyBlockDecompression: true);
        Assert.Equal(8, index.Count);
        Assert.Equal(new long[] { 1, 3, 5, 7 }, index.DrainPendingHandles().Select(h => h.PathID));
        Assert.Equal(reference.ProjectIndex.GetHandles().Select(h => h.UniqueID).Order(),
            index.GetHandles().Select(h => h.UniqueID).Order());
    }

    private sealed class DecodeProgress(int percent, Action stop) : IProgress<int>
    {
        private int stage;

        public void Report(int value)
        {
            if (value == 0)
                stage++;
            if (stage == 2 && value >= percent)
                stop();
        }
    }
}
