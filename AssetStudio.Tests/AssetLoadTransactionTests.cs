using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AssetLoadTransactionTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("asset-transactions-");

    public void Dispose() => root.Delete(recursive: true);

    private string MakeFile(string name, int objects)
    {
        var path = Path.Combine(root.FullName, name);
        var entries = Enumerable.Range(1, objects).Select(i =>
            ((long)i, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary($"item-{i}", $"value-{i}"), true)).ToArray();
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1", entries));
        return path;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancelDuringDecodingPreservesPriorFileAndCompleteIndexOnRetry(bool lazy, bool structured)
    {
        string prior = MakeFile("prior.assets", 3);
        string incoming = MakeFile("incoming.assets", 130);
        using var manager = new AssetsManager { LazyLoading = lazy, AutoLoadCatalogDependencies = false };
        manager.LoadFiles(prior);
        var first = Assert.Single(manager.SnapshotAssetsFiles());
        var initialKeys = manager.ProjectIndex.GetHandles().Select(h => h.UniqueID).ToArray();
        manager.ProjectIndex.DrainPendingIndices();
        using var cts = new CancellationTokenSource();
        int stage = 0;
        manager.InstanceProgress = new SynchronousProgress(value =>
        {
            if (value == 0)
                stage++;
            if (stage == 2 && value >= 25)
                cts.Cancel();
        });

        if (structured)
        {
            var result = await manager.LoadFilesWithResultAsync([incoming], cts.Token);
            Assert.Equal(AssetOperationStatus.Canceled, result.Status);
            Assert.Equal(0, result.Value);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.LoadFilesAsync([incoming], cts.Token));
        }

        Assert.True(cts.IsCancellationRequested);
        Assert.Same(first, Assert.Single(manager.SnapshotAssetsFiles()));
        Assert.True(first.reader.BaseStream.CanRead);
        Assert.False(manager.WaitForAssetsFileLoaded("incoming.assets", 0));
        Assert.False(manager.WaitForAssetsFileLoaded(incoming, 0));
        Assert.Equal(initialKeys, manager.ProjectIndex.GetHandles().Select(h => h.UniqueID));
        Assert.Empty(manager.ProjectIndex.DrainPendingIndices());
        Assert.Single(manager.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
        using (File.Open(incoming, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        manager.InstanceProgress = null;
        Assert.Equal(1, manager.LoadFilesWithResult([incoming]).Value);
        var loaded = manager.SnapshotAssetsFiles().Single(f => f.fileName == "incoming.assets");
        if (lazy)
        {
            Assert.Equal(133, manager.ProjectIndex.Count);
            Assert.Equal(130, manager.ProjectIndex.DrainPendingIndices().Length);
            var last = manager.ProjectIndex.GetHandlesForFile(loaded.fileName).Single(h => h.PathID == 130);
            Assert.Equal("item-130", Assert.IsType<TextAsset>(manager.ResolveHandle(last)).m_Name);
        }
        else
        {
            Assert.Equal(130, loaded.SnapshotObjects().Length);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowingLoadRollsBackOnlyThisAttemptWhileStructuredPartialKeepsGoodFiles(bool lazy)
    {
        var prior = MakeFile("pinned.assets", 2);
        var good = MakeFile("valid.assets", 4);
        var missing = Path.Combine(root.FullName, "absent.assets");
        using var manager = new AssetsManager { ReportInputFailures = true, LazyLoading = lazy, AutoLoadCatalogDependencies = false };
        manager.LoadFiles(prior);
        var pinned = Assert.Single(manager.SnapshotAssetsFiles());
        Assert.Throws<InvalidDataException>(() => manager.LoadFiles(good, missing));
        Assert.Same(pinned, Assert.Single(manager.SnapshotAssetsFiles()));
        Assert.False(manager.WaitForAssetsFileLoaded(good, 0));
        using (File.Open(good, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        var partial = manager.LoadFilesWithResult([good, missing]);
        Assert.Equal(AssetOperationStatus.Partial, partial.Status);
        Assert.Equal(1, partial.Value);
        Assert.Contains(partial.Diagnostics, d => d.FilePath == missing && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Equal(2, manager.SnapshotAssetsFiles().Length);
        Assert.Equal(lazy ? 6 : 0, manager.ProjectIndex.Count);
        Assert.Equal(0, manager.LoadFilesWithResult([good]).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersedingWithoutClearReleasesReservationsAndOldReaders(bool lazy)
    {
        string path = MakeFile("same.assets", 4);
        using var manager = new AssetsManager { LazyLoading = lazy, AutoLoadCatalogDependencies = false };
        manager.InstanceProgress = new SynchronousProgress(value =>
        {
            if (value == 100)
                manager.AdvanceSessionGeneration();
        });
        var result = await manager.LoadFilesWithResultAsync([path]);
        Assert.Equal(AssetOperationStatus.Canceled, result.Status);
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.Empty(manager.Diagnostics);
        manager.InstanceProgress = null;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(1, manager.LoadFilesWithResult([path]).Value);
        Assert.True(manager.WaitForAssetsFileLoaded(path, 0));
    }

    [Fact]
    public void LateRollbackDoesNotRemoveAReaderRegisteredByTheNextSession()
    {
        using var manager = new AssetsManager();
        var prior = new BinaryReader(new MemoryStream([1]));
        var first = new BinaryReader(new MemoryStream([2]));
        var active = new BinaryReader(new MemoryStream([3]));
        manager.RegisterResourceFileReader(prior, "payload.resS");
        var old = new LoadContext(1, sessionGeneration: manager.SessionGeneration);
        manager.RegisterResourceFileReader(first, old, "game.bundle", "payload.resS");
        manager.AdvanceSessionGeneration();
        var next = new LoadContext(1, sessionGeneration: manager.SessionGeneration);
        manager.RegisterResourceFileReader(active, next, "game.bundle", "payload.resS");
        manager.Files.Rollback(old);
        Assert.False(first.BaseStream.CanRead);
        Assert.Same(active, manager.resourceFileReaders["payload.resS"]);
        Assert.True(manager.TryGetBundleScopedResourceReader("game.bundle", "payload.resS", "payload.resS", out var scoped));
        Assert.Same(active, scoped);
        Assert.Equal(3, active.ReadByte());
        manager.Files.Rollback(next);
        Assert.Same(prior, manager.resourceFileReaders["payload.resS"]);
        Assert.Equal(1, prior.ReadByte());
        Assert.Empty(manager.bundleResourceFileReaders);
    }

    [Fact]
    public void RollbackDoesNotUndoAnotherFilesCommittedReaderOrIndex()
    {
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        var stable = MakeFile("stable.assets", 9);
        manager.LoadFiles(stable);
        var file = Assert.Single(manager.SnapshotAssetsFiles());
        var handle = manager.ProjectIndex.GetHandles().Last();
        var real = manager.ResolveHandle(handle);
        Assert.NotNull(real);
        var failed = MakeFile("uncommitted.assets", 42);
        int stages = 0;
        manager.InstanceProgress = new SynchronousProgress(value =>
        {
            if (value == 0) stages++;
            if (stages == 2 && value >= 20)
                throw new InvalidOperationException("Consumer failed");
        });
        Assert.Throws<InvalidOperationException>(() => manager.LoadFiles(failed));
        Assert.Same(file, Assert.Single(manager.SnapshotAssetsFiles()));
        Assert.Equal(9, manager.ProjectIndex.Count);
        Assert.Same(real, manager.ResolveHandle(handle));
        using var exclusive = File.Open(failed, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private sealed class SynchronousProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
