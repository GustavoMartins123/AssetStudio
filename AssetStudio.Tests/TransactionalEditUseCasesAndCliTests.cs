#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

public sealed class TransactionalEditUseCasesAndCliTests
{
    private const string Fixture60005Lz4Relative = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005RawNoTypeTreeRelative = "6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture";
    private const string Fixture20223PlayerAssetsRelative = "2022.3/player-mono/sharedassets0.assets";

    [Fact]
    public void TxProbe_TextAndJson_ReportsCapabilitiesForBundleStandaloneAndStrippedTypeTree()
    {
        using var temp = new TempTestDir("as-tx-probe-");
        string bundlePath = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "fixture_6000_5.bundle");
        string rawPath = CopyFixtureToTemp(Fixture60005RawNoTypeTreeRelative, temp.Root, "stripped_raw.bundle");
        string standalonePath = CopyFixtureToTemp(Fixture20223PlayerAssetsRelative, temp.Root, "sharedassets0.assets");

        // 1. Direct use-case probe checks
        ContainerCapabilityProbe bundleProbe = TransactionalEditUseCases.ProbeContainer(bundlePath);
        Assert.True(bundleProbe.Exists);
        Assert.Equal(ContainerStorageKind.UnityFsBundle, bundleProbe.StorageKind);
        Assert.Equal(ContainerCompressionKind.Lz4HC, bundleProbe.CompressionKind);
        Assert.True(bundleProbe.IsWritableContainer);
        Assert.True(bundleProbe.CanNoOpRepack);
        Assert.NotNull(bundleProbe.FileSha256);
        SerializedFileCapabilitySummary sfSummary = Assert.Single(bundleProbe.SerializedFiles);
        Assert.True(sfSummary.HasTypeTrees);
        Assert.Equal(EditSupportLevel.Supported, sfSummary.TransformSupport);
        Assert.Equal(EditSupportLevel.Supported, sfSummary.GenericFieldSupport);
        Assert.Equal(EditSupportLevel.Supported, sfSummary.MonoBehaviourSupport);

        ContainerCapabilityProbe rawProbe = TransactionalEditUseCases.ProbeContainer(rawPath);
        Assert.True(rawProbe.IsWritableContainer);
        SerializedFileCapabilitySummary rawSf = Assert.Single(rawProbe.SerializedFiles);
        Assert.False(rawSf.HasTypeTrees);
        Assert.Equal(EditSupportLevel.Supported, rawSf.TransformSupport);
        Assert.Equal(EditSupportLevel.ReadOnly, rawSf.GenericFieldSupport);
        Assert.Equal(EditSupportLevel.ReadOnly, rawSf.MonoBehaviourSupport);

        ContainerCapabilityProbe standaloneProbe = TransactionalEditUseCases.ProbeContainer(standalonePath);
        Assert.Equal(ContainerStorageKind.StandaloneSerializedFile, standaloneProbe.StorageKind);
        Assert.Equal(ContainerCompressionKind.None, standaloneProbe.CompressionKind);
        Assert.True(standaloneProbe.IsWritableContainer);

        // 2. CLI tx-probe text output
        var textRun = Dispatch("tx-probe", bundlePath, "--format", "text");
        Assert.True(textRun.Handled);
        Assert.Equal(CliRunner.ExitSuccess, textRun.ExitCode);
        Assert.Contains("UnityFsBundle", textRun.Stdout, StringComparison.Ordinal);
        Assert.Contains("Lz4HC", textRun.Stdout, StringComparison.Ordinal);
        Assert.Contains("SerializedFiles (1):", textRun.Stdout, StringComparison.Ordinal);
        Assert.Equal(string.Empty, textRun.Stderr);

        // 3. CLI tx-probe JSON output
        var jsonRun = Dispatch("tx-probe", bundlePath, "--format", "json");
        Assert.True(jsonRun.Handled);
        Assert.Equal(CliRunner.ExitSuccess, jsonRun.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(jsonRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("tx-probe", root.GetProperty("command").GetString());
            Assert.Equal("UnityFsBundle", root.GetProperty("storageKind").GetString());
            Assert.Equal("Lz4HC", root.GetProperty("compressionKind").GetString());
            Assert.True(root.GetProperty("isWritableContainer").GetBoolean());
            Assert.True(root.GetProperty("canNoOpRepack").GetBoolean());
            Assert.Equal(bundleProbe.FileSha256, root.GetProperty("fileSha256").GetString());
            Assert.Equal(1, root.GetProperty("serializedFiles").GetArrayLength());
        }

        // 4. Non-existent file returns runtime error (1)
        var missingRun = Dispatch("tx-probe", Path.Combine(temp.Root, "does_not_exist.bundle"));
        Assert.True(missingRun.Handled);
        Assert.Equal(CliRunner.ExitRuntimeError, missingRun.ExitCode);
        Assert.Contains("does not exist", missingRun.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TxRepack_VerifiedCopyAndInPlaceWithConfirm_PassNoOpVerification_AndRejectInPlaceWithoutConfirm()
    {
        using var temp = new TempTestDir("as-tx-repack-");
        string sourceBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "source.bundle");
        string copyOutput = Path.Combine(temp.Root, "repacked_copy.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        FileFingerprint originalFp = AssetEditTransaction.CaptureFileFingerprint(sourceBundle);

        // 1. SAFETY RULE: --in-place without --confirm MUST be rejected with exit code 2!
        var rejectedNoConfirm = Dispatch("tx-repack", sourceBundle, "--in-place", "--compression", "lz4hc");
        Assert.True(rejectedNoConfirm.Handled);
        Assert.Equal(CliRunner.ExitInvalidArguments, rejectedNoConfirm.ExitCode);
        Assert.Contains("--confirm", rejectedNoConfirm.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalFp.Sha256, AssetEditTransaction.CaptureFileFingerprint(sourceBundle).Sha256);

        // 2. Mutual exclusion & missing target checks return exit code 2
        var rejectedBoth = Dispatch("tx-repack", sourceBundle, "--output", copyOutput, "--in-place", "--confirm");
        Assert.Equal(CliRunner.ExitInvalidArguments, rejectedBoth.ExitCode);

        var rejectedNeither = Dispatch("tx-repack", sourceBundle, "--compression", "lz4");
        Assert.Equal(CliRunner.ExitInvalidArguments, rejectedNeither.ExitCode);

        // 3. Verified copy repack (--output + JSON)
        var copyRun = Dispatch(
            "tx-repack",
            sourceBundle,
            "--output", copyOutput,
            "--compression", "lz4hc",
            "--format", "json");
        Assert.True(copyRun.Handled);
        Assert.Equal(CliRunner.ExitSuccess, copyRun.ExitCode);
        Assert.True(File.Exists(copyOutput));
        Assert.Equal(originalFp.Sha256, AssetEditTransaction.CaptureFileFingerprint(sourceBundle).Sha256);

        using (JsonDocument doc = JsonDocument.Parse(copyRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("isSuccess").GetBoolean());
            Assert.False(root.GetProperty("isInPlace").GetBoolean());
            Assert.Equal("Lz4HC", root.GetProperty("appliedCompression").GetString());
            Assert.Equal(0, root.GetProperty("appliedCommandCount").GetInt32());
            JsonElement verification = root.GetProperty("verification");
            Assert.True(verification.GetProperty("passed").GetBoolean());
            Assert.True(verification.GetProperty("isNoOpVerification").GetBoolean());
            Assert.True(verification.GetProperty("untouchedObjectsVerified").GetInt32() > 30);
        }

        EditRoundTripVerificationReport independentCopyReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceBundle, copyOutput);
        Assert.True(independentCopyReport.Passed, independentCopyReport.ToSummaryString());

        // 4. Transactional in-place repack (--in-place --confirm + journal + verified backup)
        var inPlaceRun = Dispatch(
            "tx-repack",
            sourceBundle,
            "--in-place",
            "--confirm",
            "--compression", "none",
            "--journal-dir", journalDir,
            "--backup", "required",
            "--format", "json");
        Assert.True(inPlaceRun.Handled);
        Assert.Equal(CliRunner.ExitSuccess, inPlaceRun.ExitCode);

        string journalPath;
        string backupDir;
        using (JsonDocument doc = JsonDocument.Parse(inPlaceRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("isSuccess").GetBoolean());
            Assert.True(root.GetProperty("isInPlace").GetBoolean());
            Assert.Equal("Committed", root.GetProperty("transactionStatus").GetString());
            Assert.Equal("None", root.GetProperty("appliedCompression").GetString());
            Assert.True(root.GetProperty("verification").GetProperty("passed").GetBoolean());
            journalPath = root.GetProperty("journalPath").GetString()!;
            backupDir = root.GetProperty("backupDirectory").GetString()!;
        }

        Assert.True(File.Exists(journalPath));
        Assert.True(Directory.Exists(backupDir));
        AssetEditTransactionJournal journal = AssetEditTransaction.ReadJournal(journalPath);
        Assert.Equal(TransactionJournalState.Committed, journal.State);
        TransactionFileJournalEntry entry = Assert.Single(journal.Entries);
        Assert.NotNull(entry.BackupPath);
        Assert.Equal(originalFp.Sha256, AssetEditTransaction.CaptureFileFingerprint(entry.BackupPath!).Sha256);

        // Verify live repacked bundle matches original backup object-for-object bit-identically
        EditRoundTripVerificationReport postInPlaceReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(entry.BackupPath!, sourceBundle);
        Assert.True(postInPlaceReport.Passed, postInPlaceReport.ToSummaryString());
    }

    [Fact]
    public void TxEditField_UpdatesTypeTreeFieldsAndIndependentRoundTripVerifiesUntouchedBitIdentical()
    {
        using var temp = new TempTestDir("as-tx-edit-field-");
        string sourceBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "field_source.bundle");
        string editedCopy = Path.Combine(temp.Root, "field_edited_copy.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        string serializedEntryName;
        long transformPathId;
        Vector3 origPosition;
        long monoPathId;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            serializedEntryName = sf.fileName;
            Transform tr = sf.Objects.OfType<Transform>().First();
            transformPathId = tr.m_PathID;
            origPosition = tr.m_LocalPosition;
            MonoBehaviour mb = FindRichMonoBehaviour(sf);
            monoPathId = mb.m_PathID;
        }

        // 1. SAFETY RULE: --in-place without --confirm rejected with exit code 2
        var missingConfirm = Dispatch(
            "tx-edit-field",
            sourceBundle,
            "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--field", "m_LocalPosition.x",
            "--value", "99.25",
            "--in-place");
        Assert.Equal(CliRunner.ExitInvalidArguments, missingConfirm.ExitCode);

        // 2. Edit Transform.m_LocalPosition.x with --type float into verified copy
        var editCopyRun = Dispatch(
            "tx-edit-field",
            sourceBundle,
            "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--field", "m_LocalPosition.x",
            "--value", "42.5",
            "--type", "float",
            "--file", serializedEntryName,
            "--output", editedCopy,
            "--compression", "lz4",
            "--format", "json");
        Assert.True(editCopyRun.Handled);
        Assert.Equal(CliRunner.ExitSuccess, editCopyRun.ExitCode);
        Assert.True(File.Exists(editedCopy));

        using (JsonDocument doc = JsonDocument.Parse(editCopyRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("isSuccess").GetBoolean());
            Assert.Equal(1, root.GetProperty("appliedCommandCount").GetInt32());
            JsonElement vr = root.GetProperty("verification");
            Assert.True(vr.GetProperty("passed").GetBoolean());
            Assert.Equal(1, vr.GetProperty("editedObjectsVerified").GetInt32());
            Assert.True(vr.GetProperty("untouchedObjectsVerified").GetInt32() >= 30);
        }

        // Independent EditRoundTripVerifier check verifying every untouched object bit-identical + edited field persisted
        EditRoundTripVerificationReport independentFieldReport = EditRoundTripVerifier.VerifyRoundTrip(
            sourceBundle,
            editedCopy,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = transformPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(42.5f, tr.m_LocalPosition.X, precision: 5);
                        Assert.Equal(origPosition.Y, tr.m_LocalPosition.Y, precision: 5);
                        Assert.Equal(origPosition.Z, tr.m_LocalPosition.Z, precision: 5);
                    }
                }
            });
        Assert.True(independentFieldReport.Passed, independentFieldReport.ToSummaryString());
        Assert.Equal(1, independentFieldReport.EditedObjectsVerified);
        Assert.Equal(independentFieldReport.TotalObjectsVerified - 1, independentFieldReport.UntouchedObjectsVerified);

        // 3. Edit MonoBehaviour string field in-place with --confirm and --journal-dir
        string origSnapshotCopy = Path.Combine(temp.Root, "pre_inplace_snapshot.bundle");
        File.Copy(sourceBundle, origSnapshotCopy);

        var editInPlaceRun = Dispatch(
            "tx-edit-field",
            sourceBundle,
            "--path-id", monoPathId.ToString(CultureInfo.InvariantCulture),
            "--field", "text",
            "--value", "transactional_cli_updated_text_value",
            "--type", "string",
            "--in-place",
            "--confirm",
            "--journal-dir", journalDir,
            "--backup", "required",
            "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, editInPlaceRun.ExitCode);
        Assert.Contains("SUCCEEDED", editInPlaceRun.Stdout, StringComparison.Ordinal);

        EditRoundTripVerificationReport monoRoundTrip = EditRoundTripVerifier.VerifyRoundTrip(
            origSnapshotCopy,
            sourceBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = monoPathId,
                    ExpectedClassId = ClassIDType.MonoBehaviour,
                    AssertEditedObject = (obj, _) =>
                    {
                        var mb = Assert.IsType<MonoBehaviour>(obj);
                        var tree = mb.ToType();
                        Assert.NotNull(tree);
                        Assert.Equal("transactional_cli_updated_text_value", tree!["text"]);
                    }
                }
            });
        Assert.True(monoRoundTrip.Passed, monoRoundTrip.ToSummaryString());

        // 4. Wrong --type assertion must be refused before writing any output
        string refusedOut = Path.Combine(temp.Root, "refused_wrong_type.bundle");
        var wrongTypeRun = Dispatch(
            "tx-edit-field",
            sourceBundle,
            "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--field", "m_LocalPosition.x",
            "--value", "42.5",
            "--type", "int",
            "--output", refusedOut);
        Assert.Equal(CliRunner.ExitRuntimeError, wrongTypeRun.ExitCode);
        Assert.False(File.Exists(refusedOut));
    }

    [Fact]
    public void TxEditTransform_UpdatesPositionRotationScaleAndVerifiesRoundTrip()
    {
        using var temp = new TempTestDir("as-tx-edit-transform-");
        string sourceBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "tr_source.bundle");
        string editedCopy = Path.Combine(temp.Root, "tr_edited_copy.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        string serializedEntryName;
        long transformPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            serializedEntryName = sf.fileName;
            transformPathId = sf.Objects.OfType<Transform>().First().m_PathID;
        }

        // 1. Invalid argument checks (exit code 2)
        Assert.Equal(
            CliRunner.ExitInvalidArguments,
            Dispatch("tx-edit-transform", sourceBundle, "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture), "--output", editedCopy).ExitCode);
        Assert.Equal(
            CliRunner.ExitInvalidArguments,
            Dispatch("tx-edit-transform", sourceBundle, "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture), "--pos", "NaN,0,0", "--output", editedCopy).ExitCode);
        Assert.Equal(
            CliRunner.ExitInvalidArguments,
            Dispatch("tx-edit-transform", sourceBundle, "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture), "--rot", "0,0,0,0", "--output", editedCopy).ExitCode);
        Assert.Equal(
            CliRunner.ExitInvalidArguments,
            Dispatch("tx-edit-transform", sourceBundle, "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture), "--pos", "1,2,3", "--in-place").ExitCode);

        // 2. Verified copy edit of pos + rot + scale
        var copyRun = Dispatch(
            "tx-edit-transform",
            sourceBundle,
            "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--pos", "-3.5,12.25,8.75",
            "--rot", "0,0,0,2",
            "--scale", "2.5,1.25,0.5",
            "--file", serializedEntryName,
            "--output", editedCopy,
            "--compression", "lz4hc",
            "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, copyRun.ExitCode);
        Assert.True(File.Exists(editedCopy));

        using (JsonDocument doc = JsonDocument.Parse(copyRun.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("verification").GetProperty("passed").GetBoolean());
        }

        EditRoundTripVerificationReport report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceBundle,
            editedCopy,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = transformPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(new Vector3(-3.5f, 12.25f, 8.75f), tr.m_LocalPosition);
                        Assert.Equal(new Quaternion(0f, 0f, 0f, 1f), tr.m_LocalRotation);
                        Assert.Equal(new Vector3(2.5f, 1.25f, 0.5f), tr.m_LocalScale);
                    }
                }
            });
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 1, report.UntouchedObjectsVerified);

        // 3. In-place edit with --confirm & optional backup
        string backupSnapshot = Path.Combine(temp.Root, "tr_orig_snapshot.bundle");
        File.Copy(sourceBundle, backupSnapshot);

        var inPlaceRun = Dispatch(
            "tx-edit-transform",
            sourceBundle,
            "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--pos", "10,20,30",
            "--scale", "3,3,3",
            "--in-place",
            "--confirm",
            "--journal-dir", journalDir,
            "--backup", "optional",
            "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, inPlaceRun.ExitCode);

        EditRoundTripVerificationReport inPlaceReport = EditRoundTripVerifier.VerifyRoundTrip(
            backupSnapshot,
            sourceBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = transformPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(new Vector3(10f, 20f, 30f), tr.m_LocalPosition);
                        Assert.Equal(new Vector3(3f, 3f, 3f), tr.m_LocalScale);
                    }
                }
            });
        Assert.True(inPlaceReport.Passed, inPlaceReport.ToSummaryString());
    }

    [Fact]
    public void TxVerify_PassesOnValidEditAndFailsWithDiagnosticsOnTamperedOutput_AndCommitVerifiedCopyDeletesCorruptOutput()
    {
        using var temp = new TempTestDir("as-tx-verify-");
        string sourceBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "verify_source.bundle");
        string validEdited = Path.Combine(temp.Root, "valid_edited.bundle");
        string validNoOp = Path.Combine(temp.Root, "valid_noop.bundle");
        string tamperedBundle = Path.Combine(temp.Root, "tampered.bundle");

        long transformPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            transformPathId = Assert.Single(am.assetsFileList).Objects.OfType<Transform>().First().m_PathID;
        }

        Assert.Equal(
            CliRunner.ExitSuccess,
            Dispatch("tx-repack", sourceBundle, "--output", validNoOp, "--compression", "lz4").ExitCode);
        Assert.Equal(
            CliRunner.ExitSuccess,
            Dispatch(
                "tx-edit-transform",
                sourceBundle,
                "--path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
                "--pos", "7,8,9",
                "--output", validEdited).ExitCode);

        // 1. tx-verify passes for valid no-op
        var noOpOk = Dispatch("tx-verify", sourceBundle, validNoOp, "--no-op", "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, noOpOk.ExitCode);
        Assert.Contains("PASSED", noOpOk.Stdout, StringComparison.Ordinal);

        // 2. tx-verify passes for valid edit with --expect-path-id
        var editOk = Dispatch(
            "tx-verify",
            sourceBundle,
            validEdited,
            "--expect-path-id", transformPathId.ToString(CultureInfo.InvariantCulture),
            "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, editOk.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(editOk.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("editedObjectsVerified").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("issues").GetArrayLength());
        }

        // 3. tx-verify fails when claiming edited bundle is a --no-op (pinpoints UNTOUCHED_BYTES_CHANGED)
        var undeclaredEdit = Dispatch("tx-verify", sourceBundle, validEdited, "--no-op", "--format", "json");
        Assert.Equal(CliRunner.ExitRuntimeError, undeclaredEdit.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(undeclaredEdit.Stdout))
        {
            Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
            JsonElement issues = doc.RootElement.GetProperty("issues");
            Assert.True(issues.GetArrayLength() > 0);
            bool sawDriftedPathId = false;
            foreach (JsonElement issue in issues.EnumerateArray())
            {
                if (issue.GetProperty("code").GetString() == "UNTOUCHED_BYTES_CHANGED"
                    && issue.GetProperty("pathId").GetInt64() == transformPathId)
                {
                    sawDriftedPathId = true;
                }
            }
            Assert.True(sawDriftedPathId, "Expected UNTOUCHED_BYTES_CHANGED diagnostic for edited PathID.");
        }

        // 4. tx-verify fails with clear diagnostics on tampered/corrupted output
        File.WriteAllBytes(tamperedBundle, Encoding.UTF8.GetBytes("CORRUPTED_NOT_A_UNITY_BUNDLE"));
        var corruptVerify = Dispatch("tx-verify", sourceBundle, tamperedBundle, "--no-op", "--format", "text");
        Assert.Equal(CliRunner.ExitRuntimeError, corruptVerify.ExitCode);
        Assert.Contains("FAILED", corruptVerify.Stdout, StringComparison.Ordinal);
        Assert.Contains("CONTAINER_TYPE_MISMATCH", corruptVerify.Stdout, StringComparison.Ordinal);

        // 5. --no-op combined with --expect-path-id returns exit code 2
        Assert.Equal(
            CliRunner.ExitInvalidArguments,
            Dispatch("tx-verify", sourceBundle, validEdited, "--no-op", "--expect-path-id", transformPathId.ToString(CultureInfo.InvariantCulture)).ExitCode);

        // 6. CommitVerifiedCopy deletes corrupt output file when post-write verification fails
        using TransactionalEditPreview validPreview = TransactionalEditUseCases.StageAndPreviewEdits(
            sourceBundle,
            Array.Empty<TransactionalEditOperation>(),
            UnityFsCompressionMode.Lz4);
        using var corruptPreview = new TransactionalEditPreview
        {
            SourceFilePath = validPreview.SourceFilePath,
            SourceFingerprint = validPreview.SourceFingerprint,
            ContainerProbe = validPreview.ContainerProbe,
            PatchedBytes = Encoding.UTF8.GetBytes("CORRUPT_OUTPUT_SHOULD_BE_DELETED"),
            PatchedSha256 = AssetEditTarget.ComputeSha256Hex("CORRUPT_OUTPUT_SHOULD_BE_DELETED"u8),
            AppliedCommandCount = 0,
            Expectations = Array.Empty<EditedObjectExpectation>()
        };

        string shouldBeDeletedOut = Path.Combine(temp.Root, "corrupt_copy_deleted.bundle");
        TransactionalEditCommitResult failedCopy = TransactionalEditUseCases.CommitVerifiedCopy(corruptPreview, shouldBeDeletedOut);
        Assert.False(failedCopy.IsSuccess);
        Assert.NotNull(failedCopy.VerificationReport);
        Assert.False(failedCopy.VerificationReport!.Passed);
        Assert.False(File.Exists(shouldBeDeletedOut));
    }

    [Fact]
    public async Task ConcurrentModification_Sha256ConflictBlocksInPlaceCommitWithoutTouchingTarget()
    {
        using var temp = new TempTestDir("as-tx-concurrent-");
        string liveBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "live.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        long transformPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(liveBundle);
            transformPathId = Assert.Single(am.assetsFileList).Objects.OfType<Transform>().First().m_PathID;
        }

        // Stage edit capturing original SHA-256 fingerprint
        using TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
            liveBundle,
            new[]
            {
                TransactionalEditOperation.ModifyTransform(
                    transformPathId,
                    new TransformEditSpec { LocalPosition = new Vector3(1f, 2f, 3f) })
            },
            UnityFsCompressionMode.Lz4);

        // External writer modifies liveBundle BEFORE commit!
        byte[] externalBytes = File.ReadAllBytes(liveBundle);
        externalBytes[^1] ^= 0x5A;
        File.WriteAllBytes(liveBundle, externalBytes);
        string externalSha = AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256!;
        Assert.NotEqual(preview.SourceFingerprint.Sha256, externalSha);

        // Transactional in-place commit MUST detect SHA-256 conflict and leave live target untouched
        TransactionalEditCommitResult result = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            preview,
            journalDir,
            TransactionBackupMode.Required);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.TransactionResult);
        Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, result.TransactionResult!.Status);
        ConcurrentModificationConflict conflict = Assert.Single(result.TransactionResult.ConcurrencyConflicts);
        Assert.Equal(Path.GetFullPath(liveBundle), conflict.TargetPath);
        Assert.Equal(preview.SourceFingerprint.Sha256, conflict.ExpectedOriginalSha256);
        Assert.Equal(externalSha, conflict.ActualSha256);

        // Live file retains exact external writer bytes and no staged temp files linger
        Assert.Equal(externalSha, AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256);
        Assert.Empty(Directory.EnumerateFiles(temp.Root, "*" + AssetEditTransaction.StagedTempMarker + "*"));
    }

    [Fact]
    public async Task FaultInjection_TriggersAutomaticRollbackAndCliRecoveryRestoresCleanState()
    {
        using var temp = new TempTestDir("as-tx-fault-recover-");
        string liveBundle = CopyFixtureToTemp(Fixture60005Lz4Relative, temp.Root, "fault_target.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        string originalSha = AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256!;
        long transformPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(liveBundle);
            transformPathId = Assert.Single(am.assetsFileList).Objects.OfType<Transform>().First().m_PathID;
        }

        // Part A: Fault during commit (BeforeJournalCommitWrite) triggers automatic rollback back to exact original SHA-256
        using TransactionalEditPreview previewA = TransactionalEditUseCases.StageAndPreviewEdits(
            liveBundle,
            new[]
            {
                TransactionalEditOperation.ModifyTransform(
                    transformPathId,
                    new TransformEditSpec { LocalPosition = new Vector3(100f, 200f, 300f) })
            },
            UnityFsCompressionMode.Lz4);

        var commitFaultInjector = new DelegateTransactionFaultInjector(ctx =>
        {
            if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
            {
                throw new IOException("Injected fault immediately before journal commit flush.");
            }
        });

        TransactionalEditCommitResult rolledBackResult = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            previewA,
            journalDir,
            TransactionBackupMode.Required,
            commitFaultInjector);

        Assert.False(rolledBackResult.IsSuccess);
        Assert.NotNull(rolledBackResult.TransactionResult);
        Assert.Equal(TransactionStatus.RolledBack, rolledBackResult.TransactionResult!.Status);
        Assert.Equal(originalSha, AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256);
        Assert.NotNull(rolledBackResult.JournalPath);
        Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(rolledBackResult.JournalPath!).State);

        // Part B: Fault during BOTH commit AND rollback leaves RecoveryRequired with preserved backup ->
        // CLI tx-recover --journal-dir <dir> inspects it, then --apply restores exact original SHA-256!
        using TransactionalEditPreview previewB = TransactionalEditUseCases.StageAndPreviewEdits(
            liveBundle,
            new[]
            {
                TransactionalEditOperation.ModifyTransform(
                    transformPathId,
                    new TransformEditSpec { LocalScale = new Vector3(4f, 5f, 6f) })
            },
            UnityFsCompressionMode.Lz4);

        var doubleFaultInjector = new DelegateTransactionFaultInjector(ctx =>
        {
            if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
            {
                throw new IOException("Injected commit fault.");
            }

            if (ctx.Stage == TransactionFaultStage.DuringRollback && ctx.OperationIndex == 0)
            {
                throw new IOException("Simulated transient file lock during automatic rollback.");
            }
        });

        TransactionalEditCommitResult recoveryNeededResult = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            previewB,
            journalDir,
            TransactionBackupMode.Required,
            doubleFaultInjector);

        Assert.False(recoveryNeededResult.IsSuccess);
        Assert.Equal(TransactionStatus.RecoveryRequired, recoveryNeededResult.TransactionResult!.Status);
        Assert.NotNull(recoveryNeededResult.BackupDirectory);
        Assert.True(Directory.Exists(recoveryNeededResult.BackupDirectory));
        Assert.NotEqual(originalSha, AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256);

        // Inspect-only (no --apply): reports 1 incomplete journal, does NOT alter target yet
        var inspectRun = Dispatch("tx-recover", "--journal-dir", journalDir, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, inspectRun.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(inspectRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.False(root.GetProperty("recoveryApplied").GetBoolean());
            Assert.Equal(2, root.GetProperty("totalJournalCount").GetInt32());
            Assert.Equal(1, root.GetProperty("terminalJournalCount").GetInt32());
            Assert.Equal(1, root.GetProperty("incompleteJournalCount").GetInt32());
        }

        // Apply recovery via CLI tx-recover --journal-dir <dir> --apply
        var recoverRun = Dispatch("tx-recover", "--journal-dir", journalDir, "--apply", "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, recoverRun.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(recoverRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("recoveryApplied").GetBoolean());
            Assert.Equal(0, root.GetProperty("incompleteJournalCount").GetInt32());
            JsonElement rep = root.GetProperty("recoveryReport");
            Assert.Equal(1, rep.GetProperty("recoveredCount").GetInt32());
            Assert.Equal(0, rep.GetProperty("recoveryRequiredCount").GetInt32());
            Assert.False(rep.GetProperty("hasManualRecoveryRequired").GetBoolean());
        }

        // Live target is restored bit-for-bit to exact original SHA-256 and journal is RolledBack
        Assert.Equal(originalSha, AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256);
        Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(recoveryNeededResult.JournalPath!).State);
    }

    [Fact]
    public void CliHelpAndUsageSummary_CoverAllTransactionalCommandsAndIgnoreUnknownCommands()
    {
        string[] commands =
        {
            CliTransactionalEditCommands.ProbeCommand,
            CliTransactionalEditCommands.RepackCommand,
            CliTransactionalEditCommands.EditFieldCommand,
            CliTransactionalEditCommands.EditTransformCommand,
            CliTransactionalEditCommands.VerifyCommand,
            CliTransactionalEditCommands.RecoverCommand
        };

        var usageWriter = new StringWriter();
        CliTransactionalEditCommands.WriteUsageSummary(usageWriter);
        string usageText = usageWriter.ToString();

        foreach (string cmd in commands)
        {
            Assert.Contains(cmd, usageText, StringComparison.Ordinal);

            var helpOut = new StringWriter();
            Assert.True(CliTransactionalEditCommands.TryPrintCommandHelp(cmd, helpOut));
            Assert.Contains(cmd, helpOut.ToString(), StringComparison.Ordinal);

            var dispatchHelp = Dispatch(cmd, "--help");
            Assert.True(dispatchHelp.Handled);
            Assert.Equal(CliRunner.ExitSuccess, dispatchHelp.ExitCode);
            Assert.Contains(cmd, dispatchHelp.Stdout, StringComparison.Ordinal);
        }

        var unknown = Dispatch("not-a-tx-command");
        Assert.False(unknown.Handled);
        Assert.False(CliTransactionalEditCommands.TryPrintCommandHelp("not-a-tx-command", new StringWriter()));
    }

    [Fact]
    public async Task StandaloneAssetsWithUpdatedSidecarResS_TransactionalInPlaceCommitAndVerify_PreservesUntouchedAssets()
    {
        using var temp = new TempTestDir("as-tx-standalone-sidecar-");
        string playerDir = Path.Combine(temp.Root, "player");
        Directory.CreateDirectory(playerDir);
        string liveAssets = CopyFixtureToTemp("6000.5/player-mono/sharedassets0.assets", playerDir, "sharedassets0.assets");
        string liveResS = CopyFixtureToTemp("6000.5/player-mono/sharedassets0.assets.resS", playerDir, "sharedassets0.assets.resS");
        string journalDir = Path.Combine(temp.Root, "journals");

        string origAssetsSha = AssetEditTransaction.CaptureFileFingerprint(liveAssets).Sha256!;
        string origResSSha = AssetEditTransaction.CaptureFileFingerprint(liveResS).Sha256!;

        byte[] solidPixels = Enumerable.Repeat((byte)0x88, 4 * 4 * 4).ToArray();
        var texSpec = Texture2DReplacementSpec.FromRgba32(4, 4, solidPixels, generateMipmaps: false, writeToStreamedResS: true);

        using TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
            liveAssets,
            new[] { TransactionalEditOperation.ReplaceTexture2D(6L, texSpec) });

        Assert.Single(preview.UpdatedSidecarFiles);

        TransactionalEditCommitResult result = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
            preview,
            journalDir,
            TransactionBackupMode.Required);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.NotNull(result.VerificationReport);
        Assert.True(result.VerificationReport!.Passed, result.VerificationReport.ToSummaryString());
        Assert.Equal(1, result.VerificationReport.EditedObjectsVerified);
        Assert.Single(result.WrittenSidecarPaths);
        Assert.NotEqual(origAssetsSha, AssetEditTransaction.CaptureFileFingerprint(liveAssets).Sha256);
        Assert.NotEqual(origResSSha, AssetEditTransaction.CaptureFileFingerprint(liveResS).Sha256);

        using var checkAm = CreateIsolatedManager();
        checkAm.LoadFiles(liveAssets);
        SerializedFile sf = Assert.Single(checkAm.assetsFileList);
        Texture2D editedTex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
        Assert.Equal(4, editedTex.m_Width);
        Assert.Equal(4, editedTex.m_Height);
        Assert.Equal(texSpec.ImageData, editedTex.image_data.GetData());
    }

    private static (bool Handled, int ExitCode, string Stdout, string Stderr) Dispatch(string command, params string[] subArgs)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        bool handled = CliTransactionalEditCommands.TryDispatch(
            command,
            subArgs,
            stdout,
            stderr,
            CancellationToken.None,
            out int exitCode);
        return (handled, exitCode, stdout.ToString(), stderr.ToString());
    }

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static MonoBehaviour FindRichMonoBehaviour(SerializedFile sf)
    {
        foreach (MonoBehaviour mb in sf.Objects.OfType<MonoBehaviour>())
        {
            var tree = mb.ToType();
            if (tree != null && tree.Contains("intValue") && tree.Contains("text"))
            {
                return mb;
            }
        }

        throw new InvalidDataException($"Could not locate rich TypeTree MonoBehaviour in '{sf.fileName}'.");
    }

    private static string CopyFixtureToTemp(string relativeFixturePath, string tempRoot, string destName)
    {
        string src = UnityFixtureCorpus.File(relativeFixturePath);
        string dest = Path.Combine(tempRoot, destName);
        File.Copy(src, dest, overwrite: true);
        return dest;
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
