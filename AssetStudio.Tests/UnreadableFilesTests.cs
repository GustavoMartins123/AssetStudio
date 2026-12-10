using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class UnreadableFilesTests : IDisposable
    {
        private readonly string _workDirectory = Path.Combine(Path.GetTempPath(), "AssetStudio_UnreadableFiles_" + Guid.NewGuid().ToString("N"));

        public UnreadableFilesTests()
        {
            Directory.CreateDirectory(_workDirectory);
        }

        public void Dispose()
        {
            try { Directory.Delete(_workDirectory, recursive: true); } catch { }
        }

        [Fact]
        public async Task Loader_ReportsEveryFileItGivesUpOn_WhenOpeningFilesOrFoldersAndWhenIndexing()
        {
            var source = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var bytes = File.ReadAllBytes(source);
            var good = Path.Combine(_workDirectory, "good.bundle");
            var cut = Path.Combine(_workDirectory, "cut.bundle");
            var nested = Path.Combine(_workDirectory, "sub", "cut_too.bundle");
            Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
            File.WriteAllBytes(good, bytes);
            File.WriteAllBytes(cut, bytes.AsSpan(0, bytes.Length * 3 / 5).ToArray());
            File.WriteAllBytes(nested, bytes.AsSpan(0, bytes.Length / 2).ToArray());
            var expected = new[] { cut, nested }.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();

            static string[] FailedPaths(ConcurrentBag<AssetDiagnostic> failures) => failures
                .Select(static d => d.FilePath!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            using (var manager = new AssetsManager { LazyLoading = false })
            {
                var failures = new ConcurrentBag<AssetDiagnostic>();
                manager.FileReadFailed += failures.Add;
                manager.LoadFiles(good, cut, nested);
                Assert.Equal(expected, FailedPaths(failures));
                Assert.All(failures, static d => Assert.Equal(AssetDiagnosticSeverity.Error, d.Severity));
                Assert.NotEmpty(manager.assetsFileList);
            }

            using (var manager = new AssetsManager { LazyLoading = false })
            {
                var failures = new ConcurrentBag<AssetDiagnostic>();
                manager.FileReadFailed += failures.Add;
                await manager.LoadFolderAsync(_workDirectory);
                Assert.Equal(expected, FailedPaths(failures));
            }

            using (var manager = new AssetsManager { LazyLoading = true })
            {
                var failures = new ConcurrentBag<AssetDiagnostic>();
                int indexedFiles = 0;
                manager.FileReadFailed += failures.Add;
                manager.OnLazySerializedFileIndexed = (_, _, _, _) => indexedFiles++;
                foreach (var path in new[] { good, cut, nested })
                {
                    await manager.IndexSingleFileInWorkerAsync(path);
                }

                Assert.Equal(expected, FailedPaths(failures));
                Assert.True(indexedFiles > 0);
            }
        }

        [Fact]
        public void UnreadableFilesList_ShowsEachFileOnceWithItsReason_OnlyAfterTheLoadFinishes()
        {
            var root = Path.Combine(_workDirectory, "game");
            var list = new UnreadableFilesViewModel();
            list.BeginLoad(root);

            Parallel.For(0, 200, i =>
            {
                list.Record(new AssetDiagnostic(
                    AssetDiagnosticCode.ReadTruncated,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Error,
                    $"truncated {i}",
                    FilePath: Path.Combine(root, "data", $"b_{i % 3}.bundle")));
            });
            list.Record(new AssetDiagnostic(
                AssetDiagnosticCode.NestedVolumeExceeded,
                AssetOperationStage.Decompression,
                AssetDiagnosticSeverity.Error,
                "bomb",
                FilePath: Path.Combine(root, "a.apk")));
            list.Record(new AssetDiagnostic(
                AssetDiagnosticCode.OperationCanceled,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Info,
                "canceled",
                FilePath: Path.Combine(root, "canceled.bundle")));
            list.Record(new AssetDiagnostic(
                AssetDiagnosticCode.DiskSpaceInsufficient,
                AssetOperationStage.Decompression,
                AssetDiagnosticSeverity.Error,
                "disk",
                FilePath: Path.Combine(_workDirectory, "elsewhere.bundle")));

            Assert.False(list.HasFiles);
            Assert.False(list.ShowCommand.CanExecute(null));

            list.Publish();
            Assert.True(list.HasFiles);
            Assert.True(list.ShowCommand.CanExecute(null));
            Assert.Equal("5 files could not be read", list.StatusText);
            Assert.Equal(
                new[]
                {
                    "a.apk",
                    Path.Combine("data", "b_0.bundle"),
                    Path.Combine("data", "b_1.bundle"),
                    Path.Combine("data", "b_2.bundle"),
                    Path.Combine(_workDirectory, "elsewhere.bundle")
                }.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase),
                list.Entries.Select(static e => e.DisplayPath));
            var bomb = Assert.Single(list.Entries, static e => e.DisplayPath == "a.apk");
            Assert.Equal("Unpacks to far more than its own size, like a zip bomb", bomb.Reason);
            Assert.Equal("bomb", bomb.Details);
            Assert.All(list.Entries.Where(static e => e.DisplayPath.Contains("b_")), static e => Assert.Equal("Damaged or incomplete", e.Reason));
            Assert.Equal("Not enough free disk space to unpack it", Assert.Single(list.Entries, static e => e.Details == "disk").Reason);
            Assert.Contains("a.apk\tUnpacks to far more than its own size, like a zip bomb\tbomb", list.BuildListText());

            list.BeginLoad(root);
            Assert.False(list.HasFiles);
            list.Record(new AssetDiagnostic(
                AssetDiagnosticCode.FormatUnsupported,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                "unsupported",
                FilePath: Path.Combine(root, "one.bundle")));
            list.Publish();
            Assert.Equal("1 file could not be read", list.StatusText);
            Assert.Equal("Unsupported format or version", Assert.Single(list.Entries).Reason);
        }

        [Fact]
        public void SavedUnreadableFiles_ComeBackOnReopen_OnlyWhileTheFileIsUnchangedAndNotReadAgain()
        {
            var game = Path.Combine(_workDirectory, "saved");
            Directory.CreateDirectory(game);
            var bundle = Path.Combine(game, "a.bundle");
            var apk = Path.Combine(game, "b.apk");
            File.WriteAllBytes(bundle, new byte[300]);
            File.WriteAllBytes(apk, new byte[500]);
            var dbPath = Path.Combine(_workDirectory, "cache", "project.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            var failures = new[]
            {
                new AssetDiagnostic(AssetDiagnosticCode.ReadTruncated, AssetOperationStage.Read, AssetDiagnosticSeverity.Error, "cut", FilePath: bundle),
                new AssetDiagnostic(AssetDiagnosticCode.DecompressCorrupt, AssetOperationStage.Decompression, AssetDiagnosticSeverity.Error, "broken entry", FilePath: Path.Combine(apk, "assets", "x.bundle")),
                new AssetDiagnostic(AssetDiagnosticCode.ReadFailed, AssetOperationStage.Read, AssetDiagnosticSeverity.Error, "gone", FilePath: Path.Combine(game, "not-scanned.bundle"))
            };

            var scan = ProjectScanner.ScanFolder(game);
            var records = UnreadableFilesHistory.ToRecords(failures, scan);
            Assert.Equal(new[] { bundle, apk }, records.Select(static r => r.SourcePath));
            UnreadableFilesSidecar.Save(dbPath, records);
            Assert.True(File.Exists(UnreadableFilesSidecar.GetPath(dbPath)));
            Assert.Equal(records, UnreadableFilesSidecar.Load(dbPath));

            static string[] Describe(System.Collections.Generic.IEnumerable<AssetDiagnostic> diagnostics) => diagnostics
                .Select(static d => $"{d.FilePath}|{d.Code}|{d.Message}")
                .ToArray();

            Assert.Equal(
                Describe(failures.Take(2)),
                Describe(UnreadableFilesHistory.StillUnreadable(UnreadableFilesSidecar.Load(dbPath), scan, filesReadAgain: null)));
            Assert.Equal(
                Describe(failures.Take(1)),
                Describe(UnreadableFilesHistory.StillUnreadable(UnreadableFilesSidecar.Load(dbPath), scan, filesReadAgain: new[] { apk })));

            File.WriteAllBytes(bundle, new byte[301]);
            var changed = ProjectScanner.ScanFolder(game);
            Assert.Equal(
                Describe(failures.Skip(1).Take(1)),
                Describe(UnreadableFilesHistory.StillUnreadable(UnreadableFilesSidecar.Load(dbPath), changed, filesReadAgain: null)));

            File.Delete(apk);
            var deleted = ProjectScanner.ScanFolder(game);
            Assert.Empty(UnreadableFilesHistory.StillUnreadable(UnreadableFilesSidecar.Load(dbPath), deleted, filesReadAgain: null));

            MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);
            Assert.False(File.Exists(UnreadableFilesSidecar.GetPath(dbPath)));
            Assert.Empty(UnreadableFilesSidecar.Load(dbPath));

            UnreadableFilesSidecar.Save(dbPath, records);
            UnreadableFilesSidecar.Save(dbPath, Array.Empty<UnreadableFileRecord>());
            Assert.False(File.Exists(UnreadableFilesSidecar.GetPath(dbPath)));

            File.WriteAllText(UnreadableFilesSidecar.GetPath(dbPath), "{ not json");
            Assert.Throws<JsonException>(() => UnreadableFilesSidecar.Load(dbPath));
        }

        [Fact]
        public void ConcurrentHistoryReadsSeeCompleteSnapshotsAndEachSavePublishesItsUpdate()
        {
            var dbPath = Path.Combine(_workDirectory, "project.db");
            var previous = Enumerable.Range(0, 128).Select(i => HistoryRecord($"prior-{i}.bundle")).ToArray();
            var current = Enumerable.Range(0, 128).Select(i => HistoryRecord($"current-{i}.bundle")).ToArray();
            UnreadableFilesSidecar.Save(dbPath, previous);

            Parallel.Invoke(
                () =>
                {
                    for (var i = 0; i < 32; i++)
                    {
                        var snapshot = UnreadableFilesSidecar.Load(dbPath);
                        Assert.True(previous.SequenceEqual(snapshot) || current.SequenceEqual(snapshot));
                    }
                },
                () =>
                {
                    for (var i = 0; i < 8; i++)
                    {
                        UnreadableFilesSidecar.Save(dbPath, previous);
                        Assert.Equal(previous, UnreadableFilesSidecar.Load(dbPath));
                        UnreadableFilesSidecar.Save(dbPath, current);
                        Assert.Equal(current, UnreadableFilesSidecar.Load(dbPath));
                    }
                });
        }

        [Fact]
        public void WindowsHistoryLockReportsFailedReplaceAndDeleteUntilItIsReleased()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var dbPath = Path.Combine(_workDirectory, "project.db");
            var previous = new[] { HistoryRecord("prior.bundle") };
            var current = new[] { HistoryRecord("current.bundle") };
            UnreadableFilesSidecar.Save(dbPath, previous);

            using (var reader = new FileStream(UnreadableFilesSidecar.GetPath(dbPath), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var replaceError = Record.Exception(() => UnreadableFilesSidecar.Save(dbPath, current));
                Assert.True(replaceError is IOException or UnauthorizedAccessException, replaceError?.ToString());

                var deleteError = Record.Exception(() => UnreadableFilesSidecar.Save(dbPath, Array.Empty<UnreadableFileRecord>()));
                Assert.True(deleteError is IOException or UnauthorizedAccessException, deleteError?.ToString());

                Assert.Equal(previous, UnreadableFilesSidecar.Load(dbPath));
                Assert.Empty(Directory.EnumerateFiles(_workDirectory, "*.tmp"));
            }

            UnreadableFilesSidecar.Save(dbPath, current);
            Assert.Equal(current, UnreadableFilesSidecar.Load(dbPath));
        }

        private static UnreadableFileRecord HistoryRecord(string name) =>
            new(name, AssetDiagnosticCode.ReadFailed, "read failed", name, 42, 1);

        [Fact]
        public void ClearingTheProjectCache_AlsoRemovesTheSavedUnreadableFiles()
        {
            var game = Path.Combine(_workDirectory, "cleared");
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "a.bundle"), new byte[64]);
            var indexDir = Path.Combine(_workDirectory, "index");
            Directory.CreateDirectory(indexDir);

            using var cache = new SQLiteProjectIndexCache(indexDir);
            var dbPath = cache.GetDbPath(game);
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            var scan = ProjectScanner.ScanFolder(game);
            UnreadableFilesSidecar.Save(dbPath, UnreadableFilesHistory.ToRecords(
                new[] { new AssetDiagnostic(AssetDiagnosticCode.ReadTruncated, AssetOperationStage.Read, AssetDiagnosticSeverity.Error, "cut", FilePath: Path.Combine(game, "a.bundle")) },
                scan));
            Assert.True(File.Exists(UnreadableFilesSidecar.GetPath(dbPath)));

            var observability = new CacheObservabilityService(indexDir, Path.Combine(_workDirectory, "preview"), Path.Combine(_workDirectory, "decompressed"));
            var before = observability.InspectDiskUsageAndHealth(cache);
            observability.SafeClearProjectCache(cache, game);
            Assert.False(File.Exists(UnreadableFilesSidecar.GetPath(dbPath)));
            Assert.Equal(1, before.MmapSidecarUsage.FileCount);
        }
    }
}
