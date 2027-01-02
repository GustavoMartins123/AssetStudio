using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class UnityFsV9EditRoundTripTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("as-unityfs9-");

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("6000.7", ContainerCompressionKind.None, -1)]
    [InlineData("6000.7", ContainerCompressionKind.Lz4, 0)]
    [InlineData("6000.7", ContainerCompressionKind.Lz4HC, 1)]
    [InlineData("7000.0.0a22", ContainerCompressionKind.None, -1)]
    [InlineData("7000.0.0a22", ContainerCompressionKind.Lz4, 0)]
    [InlineData("7000.0.0a22", ContainerCompressionKind.Lz4HC, 1)]
    public void EditText_RealEditorBundle_OnlyRequestedObjectChanges(
        string version, ContainerCompressionKind compression, int sizeChange)
    {
        var source = CopyFixture(version);
        byte[] content = sizeChange switch
        {
            -1 => "é"u8.ToArray(),
            0 => Encoding.UTF8.GetBytes(new string('x', source.TextLength)),
            1 => Encoding.UTF8.GetBytes("Ação — 日本語 🧪\n" + new string('ø', 100_003)),
            _ => throw new ArgumentOutOfRangeException(nameof(sizeChange))
        };
        Assert.Equal(sizeChange, content.Length.CompareTo(source.TextLength));
        string replacement = Path.Combine(_root.FullName, "notes.txt");
        File.WriteAllBytes(replacement, content);
        string output = Path.Combine(_root.FullName, "output");
        RunCli("edit-text", source.Path, source.Notes.ToString(CultureInfo.InvariantCulture),
            replacement, output, "--entry", source.Entry, "--compression", compression.ToString().ToLowerInvariant());

        string written = Path.Combine(output, "fixture");
        Assert.Equal(source.Sha256, Hash(source.Path));
        Assert.Equal(source.Sha256, Hash(written + ".bak"));
        var probe = TransactionalEditUseCases.ProbeContainer(written);
        Assert.True(probe.IsWritableContainer, probe.DiagnosticReason);
        Assert.True(probe.CanNoOpRepack);
        Assert.Equal(9u, probe.BundleFormatVersion);
        Assert.Equal(compression, probe.CompressionKind);
        var file = Assert.Single(probe.SerializedFiles);
        Assert.Equal(source.Format, file.FormatVersion);
        Assert.Equal(source.Entry, file.FileName);
        Assert.Equal(source.Count, file.ObjectCount);
        Assert.True(file.HasTypeTrees);
        Assert.Equal(EditSupportLevel.Supported, file.TextAssetSupport);
        Assert.Equal(EditSupportLevel.Supported, file.GenericFieldSupport);
        Assert.Equal(EditSupportLevel.Supported, file.MonoBehaviourSupport);
        VerifyContents(source, written, (source.Notes, content));

        // Only compare the live files. The CLI output directory also contains the original .bak.
        string target = _root.CreateSubdirectory("target").FullName;
        string targetBundle = Path.Combine(target, "fixture");
        File.Copy(written, targetBundle);
        string baseline = Path.GetDirectoryName(source.Path)!;
        var semantic = AssetSemanticDiffService.CompareBuilds(baseline, target);
        var changed = Assert.Single(semantic.AssetDiffs, a => a.IsSemanticallyModified);
        Assert.Equal(source.Notes, changed.TargetPathId);
        Assert.True(changed.TextualDiff?.HasChanges);
        Assert.Equal(1, semantic.SemanticallyModifiedCount);
        Assert.Equal(source.Count - 1, semantic.RepackagedIdenticalCount + semantic.UnchangedCount);
        Assert.False(semantic.ReferenceGraphDiff?.HasChanges);
        var snapshot = Assert.IsType<SnapshotBuildComparisonReport>(semantic.SnapshotComparison);
        Assert.Equal(source.Count, snapshot.ContentVerifiedAssetsCount);
        Assert.Equal(1, snapshot.ModifiedCount);
        Assert.Equal(0, snapshot.AddedCount);
        Assert.Equal(0, snapshot.RemovedCount);
        if (compression == ContainerCompressionKind.None)
        {
            Assert.Equal(source.Count - 1, snapshot.RepackagedCount);
            Assert.Equal(snapshot.RepackagedCount, semantic.RepackagedIdenticalCount);
        }

        if (sizeChange == 0)
        {
            var full = BuildDiffService.CompareAssetSnapshots(
                baseline, ReadSnapshots(source.Path), target, ReadSnapshots(targetBundle),
                null, null, BuildDiffContentCheck.FullContent, CancellationToken.None);
            var modified = Assert.Single(full.AssetEntries, e => e.ChangeKind == BuildDiffChangeKind.Modified);
            Assert.Equal(source.Notes, modified.PathId);
            Assert.Equal(source.Count, full.ContentVerifiedAssets);
            Assert.Equal(source.Count - 1, full.UnchangedAssets);
        }
    }

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public async Task BatchThenInPlaceEdit_RealEditorBundle_PreservesBothChangesAndBothBackups(string version)
    {
        var source = CopyFixture(version);
        byte[] first = "primeira alteração"u8.ToArray();
        byte[] binary = [0, 255, 1, 128, 0, 19];
        var batch = AssetEditUseCases.EditBatch(new EditedCopyTarget
        {
            SourceFilePath = source.Path,
            ExactOutputDirectory = Path.Combine(_root.FullName, "batch"),
            TreatAsBundle = true,
            Compression = UnityFsCompressionMode.Lz4
        },
        [
            new BatchTextAssetEdit(source.Entry, source.Blob, binary),
            new BatchTextAssetEdit(source.Entry, source.Notes, first)
        ]);
        Assert.Equal(2, batch.Batch.AppliedOperationCount);
        Assert.Equal(1, batch.Batch.ModifiedEntryCount);
        Assert.Equal(source.Sha256, Hash(batch.BackupFilePath));
        VerifyContents(source, batch.EditedFilePath, (source.Notes, first), (source.Blob, binary));

        string batchHash = Hash(batch.EditedFilePath);
        byte[] second = Encoding.UTF8.GetBytes("Segunda edição\n" + new string('ç', 999));
        using var preview = TransactionalEditUseCases.StageAndPreviewEdits(batch.EditedFilePath,
            [TransactionalEditOperation.ReplaceTextAsset(source.Notes, second, requireValidUtf8: true)],
            UnityFsCompressionMode.Lz4HC);
        var result = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(preview, JournalDirectory);
        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.True(result.VerificationReport?.Passed);
        var journal = AssetEditTransaction.ReadJournal(result.JournalPath!);
        Assert.Equal(TransactionJournalState.Committed, journal.State);
        Assert.Equal(batchHash, Hash(Assert.Single(journal.Entries).BackupPath!));
        Assert.Equal(source.Sha256, Hash(source.Path));
        VerifyContents(source, batch.EditedFilePath, (source.Notes, second), (source.Blob, binary));
    }

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public async Task CancelDuringStagedWrite_RealEditorBundle_DiscardsPartialOutput(string version)
    {
        var source = CopyFixture(version);
        using var preview = StageEdit(source);
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAfterFirstChunk(preview.PatchedBytes, cancellation);
        var result = await AssetEditTransaction.ExecuteAsync(
            [FileEditOperation.FromStream(source.Path, stream, expectedOriginalSha256: source.Sha256)],
            new AssetEditTransactionOptions { JournalDirectory = JournalDirectory, RootDirectory = _root.FullName },
            cancellation.Token);
        Assert.InRange(stream.Position, 1L, stream.Length - 1);
        Assert.Equal(TransactionStatus.Canceled, result.Status);
        AssertRolledBack(source, result.JournalPath!);
    }

    [Theory]
    [InlineData("6000.7", false)]
    [InlineData("6000.7", true)]
    [InlineData("7000.0.0a22", false)]
    [InlineData("7000.0.0a22", true)]
    public async Task FailureAfterReplace_RealEditorBundle_RestoresOriginalFromVerifiedBackup(
        string version, bool interruptRollback)
    {
        var source = CopyFixture(version);
        using var preview = StageEdit(source);
        bool reachedCommit = false;
        var faults = new DelegateTransactionFaultInjector(ctx =>
        {
            if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
            {
                reachedCommit = true;
                throw new IOException("Injected failure after independent verification.");
            }
            if (interruptRollback && ctx.Stage == TransactionFaultStage.DuringRollback)
                throw new IOException("Injected interruption during rollback.");
        });
        var result = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            preview, JournalDirectory, TransactionBackupMode.Required, faults);
        Assert.True(reachedCommit, result.FailureReason);
        Assert.False(result.IsSuccess);
        Assert.Equal(interruptRollback ? TransactionStatus.RecoveryRequired : TransactionStatus.RolledBack,
            result.TransactionResult?.Status);
        if (interruptRollback)
        {
            var journal = AssetEditTransaction.ReadJournal(result.JournalPath!);
            Assert.Equal(TransactionJournalState.RecoveryRequired, journal.State);
            Assert.Equal(source.Sha256, Hash(Assert.Single(journal.Entries).BackupPath!));
            Assert.Equal(preview.PatchedSha256, Hash(source.Path));
            RunCli("tx-recover", "--journal-dir", JournalDirectory, "--apply");
        }
        AssertRolledBack(source, result.JournalPath!);
    }

    private string JournalDirectory => Path.Combine(_root.FullName, "journals");

    private static TransactionalEditPreview StageEdit(Fixture source) =>
        TransactionalEditUseCases.StageAndPreviewEdits(source.Path,
            [TransactionalEditOperation.ReplaceTextAsset(source.Notes, "change before rollback")],
            UnityFsCompressionMode.Lz4);

    private static void AssertRolledBack(Fixture source, string journalPath)
    {
        var journal = AssetEditTransaction.ReadJournal(journalPath);
        Assert.Equal(TransactionJournalState.RolledBack, journal.State);
        Assert.False(File.Exists(Assert.Single(journal.Entries).TempStagedPath));
        Assert.Equal(source.Sha256, Hash(source.Path));
    }

    private static void VerifyContents(Fixture source, string path, params (long Id, byte[] Bytes)[] edits)
    {
        var report = EditRoundTripVerifier.VerifyRoundTrip(source.Path, path,
            edits.Select(e => new EditedObjectExpectation
            {
                SerializedFileName = source.Entry,
                PathId = e.Id,
                ExpectedClassId = ClassIDType.TextAsset,
                AssertEditedObject = (obj, _) => Assert.Equal(e.Bytes, Assert.IsType<TextAsset>(obj).m_Script)
            }).ToArray());
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(source.Count, report.TotalObjectsVerified);
        Assert.Equal(edits.Length, report.EditedObjectsVerified);
        Assert.Equal(source.Count - edits.Length, report.UntouchedObjectsVerified);
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);
        Assert.Equal(3, report.BundleDirectoryNodesVerified);
        Assert.Equal(2, report.UntouchedNonSerializedEntriesVerified);
    }

    private static BuildDiffAssetSnapshot[] ReadSnapshots(string path)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(path);
        var file = Assert.Single(manager.assetsFileList);
        return file.Objects.Select(obj =>
        {
            var info = file.ObjectInfoDic[obj.m_PathID];
            return new BuildDiffAssetSnapshot($"{file.fileName}#{obj.m_PathID}", file.fileName, path,
                obj.m_PathID, obj is NamedObject named ? named.m_Name : string.Empty, obj.type,
                string.Empty, info.byteStart, info.byteSize);
        }).ToArray();
    }

    private Fixture CopyFixture(string version)
    {
        string path = Path.Combine(_root.CreateSubdirectory("baseline").FullName, "fixture");
        File.Copy(UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture"), path);
        using var manager = new AssetsManager();
        manager.LoadFiles(path);
        var file = Assert.Single(manager.assetsFileList);
        var expected = version switch
        {
            "6000.7" => (Format: 26u, Objects: 43),
            "7000.0.0a22" => (Format: 28u, Objects: 42),
            _ => throw new ArgumentOutOfRangeException(nameof(version))
        };
        Assert.Equal(expected.Format, (uint)file.header.m_Version);
        Assert.Equal(expected.Objects, file.m_Objects.Count);
        var notes = Assert.Single(file.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
        var blob = Assert.Single(file.Objects.OfType<TextAsset>(), t => t.m_Name == "blob");
        return new Fixture(path, Hash(path), file.fileName, (uint)file.header.m_Version, file.m_Objects.Count,
            notes.m_PathID, notes.m_Script.Length, blob.m_PathID);
    }

    private static string Hash(string path) =>
        AssetEditTransaction.CaptureFileFingerprint(path).Sha256 ?? throw new FileNotFoundException(null, path);

    private static void RunCli(params string[] args)
    {
        using var error = new StringWriter();
        Assert.True(CliRunner.Run(args, TextWriter.Null, error) == CliRunner.ExitSuccess, error.ToString());
    }

    private sealed record Fixture(string Path, string Sha256, string Entry, uint Format, int Count,
        long Notes, int TextLength, long Blob);

    private sealed class CancelAfterFirstChunk(byte[] payload, CancellationTokenSource source)
        : MemoryStream(payload, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != 0)
                source.Cancel();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, (int)(Length / 2))], cancellationToken);
        }
    }
}
