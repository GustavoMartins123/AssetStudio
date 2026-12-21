using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AssetDiscoveryParityTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("asset-inputs-");

    public void Dispose() => root.Delete(recursive: true);

    private static byte[] Content(string name) =>
        FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1",
            [(1L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary(name, "data"), true)]);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SplitFileInNestedDirectoryHasSameContentThroughCliAndCore(bool lazy, bool folder)
    {
        var nested = root.CreateSubdirectory("Data");
        string path = Path.Combine(nested.FullName, "input.assets");
        var original = Content("same object");
        void WriteParts()
        {
            File.WriteAllBytes(path + ".split0", original[..37]);
            File.WriteAllBytes(path + ".split1", original[37..]);
        }
        WriteParts();
        var input = folder ? root.FullName : path + ".split0";
        using (var cli = CliRunner.CreateHeadlessAssetsManager(false, input, TextWriter.Null, lazy))
        {
            CliRunner.LoadPath(cli, input, CancellationToken.None);
            AssertContent(cli, lazy);
        }
        File.Delete(path);
        WriteParts();
        using var manager = new AssetsManager { LazyLoading = lazy };
        if (folder)
            await manager.LoadFolderAsync(input);
        else
            await manager.LoadFilesAsync(input);
        AssertContent(manager, lazy);

        static void AssertContent(AssetsManager manager, bool lazy)
        {
            var file = Assert.Single(manager.SnapshotAssetsFiles());
            Assert.Equal("input.assets", file.fileName);
            var obj = lazy ? manager.ResolveHandle(Assert.Single(manager.ProjectIndex.GetHandles())) : Assert.Single(file.SnapshotObjects());
            var asset = Assert.IsType<TextAsset>(obj);
            Assert.Equal("same object", asset.m_Name);
            Assert.Equal("data"u8.ToArray(), asset.m_Script);
            Assert.Empty(manager.Diagnostics);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatalogCycleBeyondSixtyFourDependenciesIsCompleteUnlessCallerOptsIntoABudget(bool cli)
    {
        const int count = 71;
        var aa = root.CreateSubdirectory("Game_Data/StreamingAssets/aa");
        var dir = aa.CreateSubdirectory("StandaloneWindows64");
        var names = Enumerable.Range(0, count).Select(i => $"part-{i}.bundle").ToArray();
        var ids = names.Select(name => "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/" + name)
            .Append("Assets/all.prefab").Append("Assets/cycle.prefab").ToArray();
        var entries = Enumerable.Range(0, count).Select(i => (i, 0, -1, (string?)i.ToString("x32")))
            .Append((count, 1, 0, (string?)null)).Append((count + 1, 1, 1, (string?)null)).ToArray();
        File.WriteAllText(Path.Combine(aa.FullName, "catalog.json"),
            AddressablesCatalogDependencyResolverTests.BuildAddressablesV1CatalogJson(ids, [],
                [Enumerable.Range(0, count).ToArray(), [count - 1, 0]], entries));
        for (int i = 0; i < count; i++)
            File.WriteAllBytes(Path.Combine(dir.FullName, names[i]),
                RuntimeGameCaptureTests.BuildLz4Bundle($"CAB-{i:x32}", Content($"item-{i}")));

        var input = Path.Combine(dir.FullName, names[0]);
        Assert.Equal(5, AddressablesCatalogDependencyResolver.ResolveDependencies([input], maxDependencies: 5).Count);
        using var manager = cli
            ? CliRunner.CreateHeadlessAssetsManager(false, input, TextWriter.Null, lazyLoading: true)
            : new AssetsManager();
        if (cli)
            CliRunner.LoadPath(manager, input, CancellationToken.None);
        else
            manager.LoadFiles(input);
        Assert.Equal(count, manager.SnapshotAssetsFiles().Select(f => f.fileName).Distinct().Count());
        if (cli)
            Assert.Equal(count, manager.ProjectIndex.Count);
        Assert.Empty(manager.Diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedWorkerDetachesOnlyUnpinnedSourcesAndRebindsWarmCache(bool keep)
    {
        string path = Path.Combine(root.FullName, "data.bundle");
        File.WriteAllBytes(path, RuntimeGameCaptureTests.BuildLz4Bundle("CAB-data", Content("binding")));
        int callbacks = 0;
        using var manager = new AssetsManager
        {
            LazyLoading = true, ShouldKeepFileCallback = _ => keep,
            OnLazySerializedFileIndexed = (_, _, _, _) => callbacks++
        };
        await manager.IndexSingleFileInWorkerAsync(path);
        Assert.Equal(1, callbacks);
        Assert.Equal(keep ? 1 : 0, manager.SnapshotAssetsFiles().Length);
        Assert.Equal(keep, Assert.Single(manager.ProjectIndex.GetHandles()).SourceFile != null);
        manager.ShouldKeepFileCallback = null;
        manager.ClearLoadedFilesKeepIndex();
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.Single(manager.ProjectIndex.DrainPendingIndices());
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        manager.LoadFilesForPreview(path, lazyBlockDecompression: true);
        var handle = Assert.Single(manager.ProjectIndex.GetHandles());
        Assert.Empty(manager.ProjectIndex.DrainPendingIndices());
        Assert.Equal("binding", Assert.IsType<TextAsset>(manager.ResolveHandle(handle)).m_Name);
        Assert.Same(Assert.Single(manager.SnapshotAssetsFiles()), handle.SourceFile);
    }

    [Fact]
    public void WindowAndHeadlessIndexersShareTheSameColdScanIncludingInjectedSplitDiscovery()
    {
        string path = Path.Combine(root.FullName, "first.assets");
        string other = Path.Combine(root.FullName, "second.assets");
        File.WriteAllBytes(path, Content("first"));
        File.WriteAllBytes(other, Content("second"));
        int merges = 0;
        string[] Enumerate(string _) => [other, path + ".split0", path + ".split1", other];
        var gui = Avalonia.Services.Lifecycle.ProjectLoadingCoordinator.ResolveColdIndexFiles(
            root.FullName, null, _ => merges++, Enumerate);
        var headless = Modding.ProjectLoadingService.ResolveColdIndexFiles(root.FullName, null, _ => merges++, Enumerate);
        Assert.Equal(2, merges);
        Assert.Equal(new[] { other, path }, gui);
        Assert.Equal(gui, headless);
    }

    [Fact]
    public void SplitDiscoverySkipsVirtualEntriesAndEnumeratesEachPhysicalFolderOnce()
    {
        var first = Path.Combine(root.FullName, "first.split0");
        var second = Path.Combine(root.FullName, "second.split0");
        var archive = Path.Combine(root.FullName, "nested", "game.apk") + "!assets/item.split0";
        string[] inputs = [first, second, archive, Path.Combine(root.FullName, "other", "data.bundle")];
        Assert.Equal(root.FullName, Assert.Single(AssetInputDiscovery.SplitDirectories(inputs, onlySplitFiles: true)));
        Assert.Equal(2, AssetInputDiscovery.SplitDirectories(inputs, onlySplitFiles: false).Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("root\0name")]
    public void InvalidPhysicalRootFailsBeforeMergingInBothEntryPoints(string? path)
    {
        int merges = 0;
        var gui = Assert.ThrowsAny<ArgumentException>(() =>
            Avalonia.Services.Lifecycle.ProjectLoadingCoordinator.ResolveColdIndexFiles(path!, null, _ => merges++));
        var core = Assert.ThrowsAny<ArgumentException>(() =>
            Modding.ProjectLoadingService.ResolveColdIndexFiles(path!, null, _ => merges++));
        Assert.Equal(core.GetType(), gui.GetType());
        Assert.Equal("folderPath", core.ParamName);
        Assert.Equal(0, merges);
    }

    [Fact]
    public void EmptyFolderIsAValidEmptyScan()
    {
        Assert.Empty(Modding.ProjectLoadingService.ResolveColdIndexFiles(root.FullName, null));
        Assert.Empty(Avalonia.Services.Lifecycle.ProjectLoadingCoordinator.ResolveColdIndexFiles(root.FullName, null));
    }
}
