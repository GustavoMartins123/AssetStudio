using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LazyPublicationTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("lazy-publication-");

    public void Dispose() => root.Delete(recursive: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WaitingForArena_RechecksCancellationAndGenerationBeforePublishing(
        bool supersede, bool structured)
    {
        string prior = WriteFile("prior.assets", 2);
        string incoming = WriteFile("incoming.assets", 129);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        await manager.LoadFilesAsync(prior);
        var pinned = Assert.Single(manager.SnapshotAssetsFiles());
        var original = manager.ProjectIndex.GetHandles().ToArray();
        var materialized = Assert.IsType<TextAsset>(manager.ResolveHandle(original[0]));

        using var gate = new PublicationGate();
        using var cancellation = new CancellationTokenSource();
        manager.InstanceProgress = gate;

        async Task LoadAsync()
        {
            if (structured)
            {
                var result = await manager.LoadFilesWithResultAsync([incoming], cancellation.Token);
                Assert.Equal(AssetOperationStatus.Canceled, result.Status);
                Assert.Equal(0, result.Value);
                var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
                Assert.Equal(AssetOperationStage.Decoding, diagnostic.Stage);
            }
            else if (supersede)
            {
                // A generation change aborts the old session without canceling the caller's token.
                await manager.LoadFilesAsync([incoming], cancellation.Token);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => manager.LoadFilesAsync([incoming], cancellation.Token));
            }
        }

        await gate.InterruptAtPublicationAsync(manager, LoadAsync, () =>
        {
            if (supersede)
                manager.AdvanceSessionGeneration();
            else
                cancellation.Cancel();
        });
        manager.InstanceProgress = null;

        if (supersede)
            Assert.Empty(manager.Diagnostics);
        else
            Assert.Single(manager.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
        Assert.Same(pinned, Assert.Single(manager.SnapshotAssetsFiles()));
        Assert.Same(materialized, manager.ResolveHandle(original[0]));
        Assert.Equal(original.Select(h => h.UniqueID), manager.ProjectIndex.GetHandles().Select(h => h.UniqueID));
        // Leave the original pending queue populated throughout the canceled attempt.
        Assert.Equal(original.Select(h => h.UniqueID), manager.ProjectIndex.DrainPendingHandles().Select(h => h.UniqueID));
        AssertReleased(manager, incoming);

        var retry = await manager.LoadFilesWithResultAsync([incoming]);
        Assert.Equal(AssetOperationStatus.Succeeded, retry.Status);
        Assert.Equal(1, retry.Value);
        Assert.Equal(131, manager.ProjectIndex.Count);
        var added = manager.ProjectIndex.DrainPendingHandles().ToArray();
        Assert.Equal(Enumerable.Range(1, 129).Select(i => (long)i), added.Select(h => h.PathID));
        Assert.All(added, h => Assert.Equal("incoming.assets", h.SerializedFileName));
        Assert.Equal("item-129", Assert.IsType<TextAsset>(manager.ResolveHandle(added[^1])).m_Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedWorkerSupersededWhileWaitingForArena_ReleasesFileAndDoesNotNotify(bool pinFile)
    {
        string path = WriteFile("worker.assets", 12);
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        using var gate = new PublicationGate();
        int callbacks = 0;
        manager.OnLazySerializedFileIndexed = (_, _, _, _) => callbacks++;
        // The isolated worker has no progress event. Its first object yield follows the cache lookup.
        bool scanStarted = false;
        manager.ShouldKeepFileCallback = _ =>
        {
            scanStarted = true;
            return pinFile;
        };
        manager.InstanceShouldYieldForUserInteraction = () =>
        {
            if (scanStarted)
                gate.PauseScan();
            return false;
        };

        await gate.InterruptAtPublicationAsync(manager, () => manager.IndexSingleFileInWorkerAsync(path),
            () => manager.AdvanceSessionGeneration());
        manager.InstanceShouldYieldForUserInteraction = null;

        Assert.Equal(0, callbacks);
        Assert.Empty(manager.Diagnostics);
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.Empty(manager.ProjectIndex.GetHandles());
        Assert.Empty(manager.ProjectIndex.DrainPendingIndices());
        AssertReleased(manager, path);

        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Equal(1, callbacks);
        Assert.Equal(12, manager.ProjectIndex.Count);
        Assert.Equal(12, manager.ProjectIndex.DrainPendingIndices().Length);
        Assert.Equal(pinFile ? 1 : 0, manager.SnapshotAssetsFiles().Length);
        Assert.All(manager.ProjectIndex.GetHandles(), h => Assert.Equal(pinFile, h.SourceFile != null));
    }

    private static void AssertReleased(AssetsManager manager, string path)
    {
        Assert.False(manager.WaitForAssetsFileLoaded(path, 0));
        Assert.False(manager.WaitForAssetsFileLoaded(Path.GetFileName(path), 0));
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private string WriteFile(string name, int count)
    {
        string path = Path.Combine(root.FullName, name);
        var entries = Enumerable.Range(1, count).Select(i =>
            ((long)i, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary($"item-{i}", $"data-{i}"), true)).ToArray();
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1", entries));
        return path;
    }

    private sealed class PublicationGate : IProgress<int>, IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
        private readonly TaskCompletionSource<Thread> scanning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim resume = new();
        private int stage;

        public void Report(int value)
        {
            if (value == 0)
                stage++;
            if (stage == 2 && value == 100)
                PauseScan();
        }

        internal void PauseScan()
        {
            if (scanning.TrySetResult(Thread.CurrentThread) && !resume.Wait(Timeout))
                throw new TimeoutException("The test did not acquire the arena.");
        }

        internal async Task InterruptAtPublicationAsync(AssetsManager manager, Func<Task> load, Action interrupt)
        {
            var operation = Task.Run(load);
            try
            {
                if (await Task.WhenAny(operation, scanning.Task).WaitAsync(Timeout) == operation)
                {
                    await operation;
                    Assert.Fail("The loader finished before reaching the scan barrier.");
                }
                var publisher = await scanning.Task;
                manager.ProjectIndex.Arena.PublishBatch(() =>
                {
                    resume.Set();
                    // Only the final publish takes loadLock after this point. Wait until the producer
                    // is actually blocked on the arena, after its check under loadLock.
                    Assert.True(SpinWait.SpinUntil(() =>
                    {
                        if (Monitor.TryEnter(manager.loadLock))
                        {
                            Monitor.Exit(manager.loadLock);
                            return false;
                        }
                        return (publisher.ThreadState & ThreadState.WaitSleepJoin) != 0;
                    }, Timeout), "The publisher did not block on the arena.");
                    interrupt();
                });
            }
            finally
            {
                resume.Set();
            }
            await operation.WaitAsync(Timeout);
        }

        public void Dispose() => resume.Dispose();
    }
}
