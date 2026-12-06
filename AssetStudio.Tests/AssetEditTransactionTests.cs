#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AssetEditTransactionTests
{
    private const string Fixture60005Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60005TextAssetPathId = 6536223139857824099L;

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture20223PlayerAssets =>
        UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets");

    private static string Fixture20223PlayerResS =>
        UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets.resS");

    private static readonly JsonSerializerOptions JournalWriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task SingleFileAndMultiFileCommit_WithIndependentUnityVerification_UpdatesTargetsAndLeavesVerifiedBackups()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-commit-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            string stagingWorkDir = Path.Combine(temp.FullName, "work");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(stagingWorkDir);

            // 1. Single-file commit on real Unity 6000.5 LZ4 bundle with VerifyStagedUnityContainer
            string liveBundle = Path.Combine(rootDir, "fixture_6000_5.bundle");
            File.Copy(Fixture60005Bundle, liveBundle);
            FileFingerprint origBundleFp = AssetEditTransaction.CaptureFileFingerprint(liveBundle);

            string stagedBundlePayload = Path.Combine(stagingWorkDir, "repacked_single.bundle");
            byte[] singleTextBytes = Encoding.UTF8.GetBytes("Transactional single-file UnityFS payload " + new string('S', 512));
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                singleTextBytes,
                stagedBundlePayload,
                UnityFsCompressionMode.Lz4);

            var singleOptions = new AssetEditTransactionOptions
            {
                JournalDirectory = journalDir,
                BackupDirectory = backupDir,
                RootDirectory = rootDir,
                BackupPolicy = TransactionBackupPolicy.Default,
                StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
            };

            TransactionResult singleResult = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromStagedFile(
                        liveBundle,
                        stagedBundlePayload,
                        expectedOriginalSha256: origBundleFp.Sha256,
                        label: "Unity 6000.5 TextAsset update")
                },
                singleOptions);

            Assert.Equal(TransactionStatus.Committed, singleResult.Status);
            Assert.True(singleResult.IsSuccess);
            Assert.NotNull(singleResult.JournalPath);
            Assert.True(File.Exists(singleResult.JournalPath));
            Assert.NotNull(singleResult.BackupTransactionDirectory);
            Assert.True(Directory.Exists(singleResult.BackupTransactionDirectory));

            // Confirm persisted journal state and verifiable backup integrity
            AssetEditTransactionJournal singleJournal = AssetEditTransaction.ReadJournal(singleResult.JournalPath!);
            Assert.Equal(AssetEditTransaction.CurrentJournalSchemaVersion, singleJournal.SchemaVersion);
            Assert.Equal(TransactionJournalState.Committed, singleJournal.State);
            var singleEntry = Assert.Single(singleJournal.Entries);
            Assert.Equal(TransactionFileStepState.Replaced, singleEntry.StepState);
            Assert.Equal(origBundleFp.Sha256, singleEntry.OriginalSha256);
            Assert.NotNull(singleEntry.BackupPath);
            Assert.True(File.Exists(singleEntry.BackupPath));
            Assert.Equal(origBundleFp.Sha256, ComputeSha256(singleEntry.BackupPath!));
            Assert.False(File.Exists(singleEntry.TempStagedPath));

            // Confirm live bundle opens independently with new TextAsset payload and all 43 objects preserved
            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(liveBundle);
                var sf = Assert.Single(checkAm.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);
                var ta = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextAssetPathId);
                Assert.Equal(singleTextBytes, ta.m_Script);
            }

            // 2. Multi-file commit across 6000.5 LZ4 bundle + 2022.3 player-mono .assets + .resS + brand-new sidecar file
            string playerDir = Path.Combine(rootDir, "player2022");
            Directory.CreateDirectory(playerDir);
            string liveAssets = Path.Combine(playerDir, "sharedassets0.assets");
            string liveResS = Path.Combine(playerDir, "sharedassets0.assets.resS");
            string newNotePath = Path.Combine(playerDir, "nested", "manifest-note.txt");
            File.Copy(Fixture20223PlayerAssets, liveAssets);
            File.Copy(Fixture20223PlayerResS, liveResS);

            FileFingerprint bundlePreMulti = AssetEditTransaction.CaptureFileFingerprint(liveBundle);
            FileFingerprint assetsPreMulti = AssetEditTransaction.CaptureFileFingerprint(liveAssets);
            FileFingerprint resSPreMulti = AssetEditTransaction.CaptureFileFingerprint(liveResS);

            // Prepare second TextAsset edit on 6000.5 bundle
            string stagedBundleMulti = Path.Combine(stagingWorkDir, "repacked_multi.bundle");
            byte[] multiTextBytes = Encoding.UTF8.GetBytes("Multi-file transaction UnityFS payload " + new string('M', 600));
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                multiTextBytes,
                stagedBundleMulti,
                UnityFsCompressionMode.Lz4HC);

            // Prepare streamed Texture2D edit on 2022.3 player-mono sharedassets0.assets + sharedassets0.assets.resS
            long targetTexPathId = FindFirstTexture2DPathId(liveAssets);
            byte[] rgba8x8 = CreateSolidRgba(8, 8, 42, 199, 111, 255);
            var texSpec = Texture2DReplacementSpec.FromRgba32(8, 8, rgba8x8, generateMipmaps: true, writeToStreamedResS: true);
            string texEditOutDir = Path.Combine(stagingWorkDir, "player2022_edited");
            Directory.CreateDirectory(texEditOutDir);
            string stagedAssetsPath = Path.Combine(texEditOutDir, "sharedassets0.assets");
            var texEditResult = Texture2DEditor.WriteStandaloneEditedCopy(liveAssets, targetTexPathId, texSpec, stagedAssetsPath);
            Assert.True(texEditResult.IsStreamed);
            Assert.NotNull(texEditResult.SidecarResSPath);
            string stagedResSPath = texEditResult.SidecarResSPath!;
            Assert.True(File.Exists(stagedResSPath));

            byte[] newNoteBytes = Encoding.UTF8.GetBytes("multi-file transaction sidecar created atomically\n");
            byte[] stagedAssetsBytes = File.ReadAllBytes(stagedAssetsPath);
            byte[] stagedResSBytes = File.ReadAllBytes(stagedResSPath);

            var multiOptions = new AssetEditTransactionOptions
            {
                JournalDirectory = journalDir,
                BackupDirectory = backupDir,
                RootDirectory = rootDir,
                BackupPolicy = TransactionBackupPolicy.Default,
                StagedFileVerifier = async (ctx, ct) =>
                {
                    if (ctx.TargetPath.EndsWith("manifest-note.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        return ctx.StagedByteLength > 0
                            ? StagedFileVerificationResult.Passed()
                            : StagedFileVerificationResult.Failed("Note is empty.");
                    }

                    return await AssetEditTransaction.VerifyStagedUnityContainer(ctx, ct);
                }
            };

            TransactionResult multiResult = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromStagedFile(liveBundle, stagedBundleMulti, expectedOriginalSha256: bundlePreMulti.Sha256, label: "6000.5 bundle"),
                    FileEditOperation.FromBytes(liveAssets, stagedAssetsBytes, expectedOriginalSha256: assetsPreMulti.Sha256, label: "2022.3 sharedassets0.assets"),
                    FileEditOperation.FromStreamFactory(
                        liveResS,
                        _ => Task.FromResult<Stream>(new MemoryStream(stagedResSBytes, writable: false)),
                        expectedOriginalSha256: resSPreMulti.Sha256,
                        label: "2022.3 sharedassets0.assets.resS"),
                    FileEditOperation.FromBytes(newNotePath, newNoteBytes, allowCreateNew: true, label: "New sidecar note")
                },
                multiOptions);

            Assert.Equal(TransactionStatus.Committed, multiResult.Status);
            Assert.NotNull(multiResult.JournalPath);
            AssetEditTransactionJournal multiJournal = AssetEditTransaction.ReadJournal(multiResult.JournalPath!);
            Assert.Equal(TransactionJournalState.Committed, multiJournal.State);
            Assert.Equal(4, multiJournal.Entries.Count);
            Assert.All(multiJournal.Entries, e =>
            {
                Assert.Equal(TransactionFileStepState.Replaced, e.StepState);
                Assert.False(File.Exists(e.TempStagedPath));
            });

            // Verify backups match exact pre-multi-file originals for all 3 pre-existing files
            Assert.Equal(bundlePreMulti.Sha256, ComputeSha256(multiJournal.Entries[0].BackupPath!));
            Assert.Equal(assetsPreMulti.Sha256, ComputeSha256(multiJournal.Entries[1].BackupPath!));
            Assert.Equal(resSPreMulti.Sha256, ComputeSha256(multiJournal.Entries[2].BackupPath!));
            Assert.Null(multiJournal.Entries[3].BackupPath);
            Assert.False(multiJournal.Entries[3].ExistedBefore);

            // Independent AssetsManager read-back on committed 2022.3 .assets + .resS and 6000.5 bundle
            using (var am2022 = new AssetsManager())
            {
                am2022.LoadFiles(liveAssets);
                var sf = Assert.Single(am2022.assetsFileList);
                var editedTex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == targetTexPathId);
                Assert.Equal(8, editedTex.m_Width);
                Assert.Equal(8, editedTex.m_Height);
                Assert.Equal(texSpec.ImageData, editedTex.image_data.GetData());
            }

            using (var am60005 = new AssetsManager())
            {
                am60005.LoadFiles(liveBundle);
                var sf = Assert.Single(am60005.assetsFileList);
                var ta = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextAssetPathId);
                Assert.Equal(multiTextBytes, ta.m_Script);
            }

            Assert.Equal(newNoteBytes, File.ReadAllBytes(newNotePath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OptimisticConcurrencyCheck_BlocksBeforeModifyingAnyFile_BothBeforeStagingAndAfterStaging()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-concurrency-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file1 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file2 = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture60005Bundle, file1);
            File.Copy(Fixture20223PlayerAssets, file2);

            FileFingerprint fp1 = AssetEditTransaction.CaptureFileFingerprint(file1);
            FileFingerprint fp2 = AssetEditTransaction.CaptureFileFingerprint(file2);

            byte[] newPayload1 = BuildRepackedBundleBytes(file1, "payload-1", temp.FullName);
            byte[] newPayload2 = File.ReadAllBytes(file2);
            newPayload2[^1] ^= 0x01;

            // Case A: File #2 is modified on disk AFTER staging its fingerprint and BEFORE ExecuteAsync
            byte[] externalMutationA = File.ReadAllBytes(file2);
            externalMutationA[0] ^= 0xFF;
            File.WriteAllBytes(file2, externalMutationA);
            string mutatedShaA = ComputeSha256(file2);

            TransactionResult blockedPreStage = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file1, newPayload1, expectedOriginalSha256: fp1.Sha256),
                    FileEditOperation.FromBytes(file2, newPayload2, expectedOriginalSha256: fp2.Sha256)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });

            Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, blockedPreStage.Status);
            var conflictA = Assert.Single(blockedPreStage.ConcurrencyConflicts);
            Assert.Equal(Path.GetFullPath(file2), conflictA.TargetPath);
            Assert.Equal(fp2.Sha256, conflictA.ExpectedOriginalSha256);
            Assert.Equal(mutatedShaA, conflictA.ActualSha256);
            Assert.Equal(fp1.Sha256, ComputeSha256(file1));
            Assert.Equal(mutatedShaA, ComputeSha256(file2));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));

            // Case B: File #2 matches initially, but is modified concurrently AFTER temp staging (inside verifier callback!)
            File.Copy(Fixture20223PlayerAssets, file2, overwrite: true);
            FileFingerprint fp2Clean = AssetEditTransaction.CaptureFileFingerprint(file2);
            string? midFlightMutatedSha = null;

            TransactionResult blockedAfterStage = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file1, newPayload1, expectedOriginalSha256: fp1.Sha256),
                    FileEditOperation.FromBytes(file2, newPayload2, expectedOriginalSha256: fp2Clean.Sha256)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    StagedFileVerifier = (ctx, _) =>
                    {
                        if (ctx.OperationIndex == 1)
                        {
                            // Simulate external writer modifying file #2 after temp files are already staged!
                            byte[] concurrent = File.ReadAllBytes(file2);
                            concurrent[16] ^= 0x5A;
                            File.WriteAllBytes(file2, concurrent);
                            midFlightMutatedSha = ComputeSha256(file2);
                        }

                        return Task.FromResult(StagedFileVerificationResult.Passed());
                    }
                });

            Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, blockedAfterStage.Status);
            Assert.NotNull(midFlightMutatedSha);
            var conflictB = Assert.Single(blockedAfterStage.ConcurrencyConflicts);
            Assert.Equal(Path.GetFullPath(file2), conflictB.TargetPath);
            Assert.Equal(fp2Clean.Sha256, conflictB.ExpectedOriginalSha256);
            Assert.Equal(midFlightMutatedSha, conflictB.ActualSha256);

            // File #1 was NEVER touched; File #2 retained the external writer's bytes; all temp files cleaned up
            Assert.Equal(fp1.Sha256, ComputeSha256(file1));
            Assert.Equal(midFlightMutatedSha, ComputeSha256(file2));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task IndependentVerificationFailure_OnSecondFile_AbortsCleanlyWithOriginalsBitForBitIdentical()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-verify-fail-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file1 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file2 = Path.Combine(rootDir, "sharedassets0.assets");
            string file2ResS = Path.Combine(rootDir, "sharedassets0.assets.resS");
            File.Copy(Fixture60005Bundle, file1);
            File.Copy(Fixture20223PlayerAssets, file2);
            File.Copy(Fixture20223PlayerResS, file2ResS);

            byte[] origBytes1 = File.ReadAllBytes(file1);
            byte[] origBytes2 = File.ReadAllBytes(file2);
            byte[] origBytesResS = File.ReadAllBytes(file2ResS);

            // File 1 is valid repacked UnityFS bundle; File 2 is corrupted garbage bytes
            byte[] validBundleBytes = BuildRepackedBundleBytes(file1, "valid-file-1", temp.FullName);
            byte[] corruptAssetsBytes = Encoding.UTF8.GetBytes("NOT_A_VALID_UNITY_SERIALIZED_FILE_PAYLOAD");

            TransactionResult result = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file1, validBundleBytes, label: "Valid bundle"),
                    FileEditOperation.FromBytes(file2, corruptAssetsBytes, label: "Corrupted assets")
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
                });

            Assert.Equal(TransactionStatus.VerificationFailed, result.Status);
            var failure = Assert.Single(result.VerificationFailures);
            Assert.Equal(1, failure.OperationIndex);
            Assert.Equal(Path.GetFullPath(file2), failure.TargetPath);

            // Both original files remain 100% bit-for-bit identical and zero temp files remain
            Assert.Equal(origBytes1, File.ReadAllBytes(file1));
            Assert.Equal(origBytes2, File.ReadAllBytes(file2));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));
            Assert.NotNull(result.JournalPath);
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(result.JournalPath!).State);

            // Also verify truncated companion .resS fails VerifyStagedUnityContainer against valid paired .assets
            byte[] truncatedResS = new byte[4];
            TransactionResult resSFail = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file2, origBytes2, label: "Valid 2022.3 assets"),
                    FileEditOperation.FromBytes(file2ResS, truncatedResS, label: "Truncated companion resS")
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
                });

            Assert.Equal(TransactionStatus.VerificationFailed, resSFail.Status);
            Assert.Equal(origBytes2, File.ReadAllBytes(file2));
            Assert.Equal(origBytesResS, File.ReadAllBytes(file2ResS));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(TransactionFaultStage.BeforeStageWrite, 0)]
    [InlineData(TransactionFaultStage.BeforeStageWrite, 1)]
    [InlineData(TransactionFaultStage.AfterStageWrite, 0)]
    [InlineData(TransactionFaultStage.AfterStageWrite, 1)]
    [InlineData(TransactionFaultStage.AfterVerification, -1)]
    [InlineData(TransactionFaultStage.AfterBackupCreated, 0)]
    [InlineData(TransactionFaultStage.AfterBackupCreated, 1)]
    [InlineData(TransactionFaultStage.BeforeReplaceFile, 0)]
    [InlineData(TransactionFaultStage.BeforeReplaceFile, 1)]
    [InlineData(TransactionFaultStage.AfterReplaceFile, 0)]
    [InlineData(TransactionFaultStage.AfterReplaceFile, 1)]
    [InlineData(TransactionFaultStage.BeforeJournalCommitWrite, -1)]
    public async Task FaultInjection_AtEveryStage_AutomaticallyRollsBackAllFilesToExactOriginalSha256(
        TransactionFaultStage faultStage,
        int targetOpIndex)
    {
        var temp = Directory.CreateTempSubdirectory($"as-tx-fault-{faultStage}-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            string file2New = Path.Combine(rootDir, "created_subdir", "new_sidecar.bin");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            string origSha0 = ComputeSha256(file0);
            string origSha1 = ComputeSha256(file1);

            byte[] newBytes0 = BuildRepackedBundleBytes(file0, $"fault-{faultStage}-{targetOpIndex}", temp.FullName);
            byte[] newBytes1 = File.ReadAllBytes(file1);
            newBytes1[^1] ^= 0x3C;
            byte[] newBytes2 = Encoding.UTF8.GetBytes($"new-file-content-{faultStage}");

            bool faultTriggered = false;
            var injector = new DelegateTransactionFaultInjector(ctx =>
            {
                if (ctx.Stage == faultStage && ctx.OperationIndex == targetOpIndex)
                {
                    faultTriggered = true;
                    throw new IOException($"Injected deterministic fault at {faultStage}[{targetOpIndex}].");
                }
            });

            TransactionResult result = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1),
                    FileEditOperation.FromBytes(file2New, newBytes2, allowCreateNew: true)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = TransactionBackupPolicy.Default,
                    FaultInjector = injector
                });

            Assert.True(faultTriggered, $"Expected fault at {faultStage}[{targetOpIndex}] to fire.");
            Assert.Equal(TransactionStatus.RolledBack, result.Status);
            Assert.NotNull(result.JournalPath);

            // ALL existing files restored bit-for-bit to exact OriginalSha256; newly created file removed
            Assert.Equal(origSha0, ComputeSha256(file0));
            Assert.Equal(origSha1, ComputeSha256(file1));
            Assert.False(File.Exists(file2New));
            Assert.False(Directory.Exists(Path.GetDirectoryName(file2New)!));

            // Zero leftover temp files anywhere under rootDir
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.RestoreTempMarker + "*", SearchOption.AllDirectories));

            // Persisted journal explicitly recorded RolledBack
            AssetEditTransactionJournal persisted = AssetEditTransaction.ReadJournal(result.JournalPath!);
            Assert.Equal(TransactionJournalState.RolledBack, persisted.State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BackupModeDisabled_StillCreatesTransientRollbackSnapshotDuringApply_AndDeletesItAfterCommit()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-disabled-bak-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            string origSha0 = ComputeSha256(file0);
            string origSha1 = ComputeSha256(file1);
            byte[] newBytes0 = BuildRepackedBundleBytes(file0, "disabled-mode-0", temp.FullName);
            byte[] newBytes1 = File.ReadAllBytes(file1);
            newBytes1[^1] ^= 0x22;

            // 1. Mid-apply fault in Disabled mode STILL restores file0 cleanly from transient rollback snapshot!
            TransactionResult failedTx = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = TransactionBackupPolicy.DisabledTransientOnly,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 1)
                        {
                            throw new IOException("Simulated failure on file 1 in Disabled backup mode.");
                        }
                    })
                });

            Assert.Equal(TransactionStatus.RolledBack, failedTx.Status);
            Assert.Equal(origSha0, ComputeSha256(file0));
            Assert.Equal(origSha1, ComputeSha256(file1));

            // 2. Successful commit in Disabled mode cleans up transient backup folder after Committed is flushed
            TransactionResult committedTx = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = TransactionBackupPolicy.DisabledTransientOnly
                });

            Assert.Equal(TransactionStatus.Committed, committedTx.Status);
            Assert.Null(committedTx.BackupTransactionDirectory);
            Assert.False(Directory.Exists(Path.Combine(backupDir, committedTx.TransactionId)));
            Assert.True(AssetEditTransaction.ReadJournal(committedTx.JournalPath!).BackupsPruned);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DuringRollbackFault_TransitionsToRecoveryRequired_PreservesBackup_AndSubsequentRecoverySucceeds()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-rollback-fault-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            string origSha0 = ComputeSha256(file0);
            string origSha1 = ComputeSha256(file1);
            byte[] newBytes0 = BuildRepackedBundleBytes(file0, "during-rollback-fault", temp.FullName);
            byte[] newBytes1 = File.ReadAllBytes(file1);
            newBytes1[^1] ^= 0x77;

            TransactionResult failedRollback = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 1)
                        {
                            throw new IOException("Primary failure on file 1.");
                        }

                        if (ctx.Stage == TransactionFaultStage.DuringRollback && ctx.OperationIndex == 0)
                        {
                            throw new IOException("Transient lock error while restoring file 0.");
                        }
                    })
                });

            Assert.Equal(TransactionStatus.RecoveryRequired, failedRollback.Status);
            Assert.NotEmpty(failedRollback.ManualRecoveryInstructions);
            Assert.NotNull(failedRollback.BackupTransactionDirectory);
            Assert.True(Directory.Exists(failedRollback.BackupTransactionDirectory));
            Assert.Equal(TransactionJournalState.RecoveryRequired, AssetEditTransaction.ReadJournal(failedRollback.JournalPath!).State);

            // Once transient lock clears, RecoverIncompleteTransactions restores file 0 cleanly from preserved backup
            TransactionRecoveryReport recovery = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir);
            Assert.Equal(1, recovery.RecoveredCount);
            Assert.Equal(0, recovery.RecoveryRequiredCount);
            Assert.False(recovery.HasManualRecoveryRequired);
            Assert.Equal(origSha0, ComputeSha256(file0));
            Assert.Equal(origSha1, ComputeSha256(file1));
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(failedRollback.JournalPath!).State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SimulatedHardCrashMidApply_RecoverIncompleteTransactionsRestoresFile0CleansTempsAndMarksRolledBack()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-crash-recover-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            string file2New = Path.Combine(rootDir, "added_mid_crash.bin");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            FileFingerprint origFp0 = AssetEditTransaction.CaptureFileFingerprint(file0);
            FileFingerprint origFp1 = AssetEditTransaction.CaptureFileFingerprint(file1);

            const string crashedTxId = "20261206T120000000Z-crash0000001";
            string txBackupDir = Path.Combine(backupDir, crashedTxId);
            Directory.CreateDirectory(txBackupDir);

            string backup0 = Path.Combine(txBackupDir, "0000_fixture_6000_5.bundle.bak");
            string backup1 = Path.Combine(txBackupDir, "0001_sharedassets0.assets.bak");
            File.Copy(file0, backup0);
            File.Copy(file1, backup1);

            // Simulate mid-apply crash state on disk:
            // - file0 was ALREADY replaced with new bytes (temp0 gone)
            // - file1 is still at original bytes with leftover temp1 sitting beside it
            // - file2New was already written (ExistedBefore == false)
            // - an orphan .txjournal.json.tmp.* file exists in journalDir
            byte[] replacedBytes0 = BuildRepackedBundleBytes(file0, "mid-crash-file0", temp.FullName);
            File.WriteAllBytes(file0, replacedBytes0);
            string newSha0 = ComputeSha256(file0);
            Assert.NotEqual(origFp0.Sha256, newSha0);

            string temp0 = $"{file0}{AssetEditTransaction.StagedTempMarker}{crashedTxId}";
            string temp1 = $"{file1}{AssetEditTransaction.StagedTempMarker}{crashedTxId}";
            byte[] stagedBytes1 = Encoding.UTF8.GetBytes("leftover-staged-file1");
            File.WriteAllBytes(temp1, stagedBytes1);
            string stagedSha1 = ComputeSha256(temp1);

            byte[] addedBytes2 = Encoding.UTF8.GetBytes("newly-created-before-crash");
            File.WriteAllBytes(file2New, addedBytes2);
            string addedSha2 = ComputeSha256(file2New);
            string temp2 = $"{file2New}{AssetEditTransaction.StagedTempMarker}{crashedTxId}";

            string journalPath = Path.Combine(journalDir, crashedTxId + AssetEditTransaction.JournalFileSuffix);
            string orphanJournalTmp = journalPath + ".tmp.deadbeef1234";
            File.WriteAllText(orphanJournalTmp, "{ partial journal write", Encoding.UTF8);

            var crashedJournal = new AssetEditTransactionJournal
            {
                SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
                TransactionId = crashedTxId,
                State = TransactionJournalState.Applying,
                CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                RootDirectory = rootDir,
                JournalFilePath = journalPath,
                BackupDirectory = backupDir,
                BackupMode = TransactionBackupMode.Required,
                Entries = new[]
                {
                    new TransactionFileJournalEntry
                    {
                        Index = 0,
                        OriginalPath = file0,
                        TempStagedPath = temp0,
                        BackupPath = backup0,
                        ExistedBefore = true,
                        OriginalSha256 = origFp0.Sha256,
                        OriginalLength = origFp0.Length,
                        OriginalLastWriteTimeUtc = origFp0.LastWriteTimeUtc,
                        ExpectedNewSha256 = newSha0,
                        ExpectedNewLength = replacedBytes0.Length,
                        StepState = TransactionFileStepState.Replaced
                    },
                    new TransactionFileJournalEntry
                    {
                        Index = 1,
                        OriginalPath = file1,
                        TempStagedPath = temp1,
                        BackupPath = backup1,
                        ExistedBefore = true,
                        OriginalSha256 = origFp1.Sha256,
                        OriginalLength = origFp1.Length,
                        OriginalLastWriteTimeUtc = origFp1.LastWriteTimeUtc,
                        ExpectedNewSha256 = stagedSha1,
                        ExpectedNewLength = stagedBytes1.Length,
                        StepState = TransactionFileStepState.BackedUp
                    },
                    new TransactionFileJournalEntry
                    {
                        Index = 2,
                        OriginalPath = file2New,
                        TempStagedPath = temp2,
                        BackupPath = null,
                        ExistedBefore = false,
                        OriginalSha256 = null,
                        OriginalLength = 0,
                        ExpectedNewSha256 = addedSha2,
                        ExpectedNewLength = addedBytes2.Length,
                        StepState = TransactionFileStepState.Replaced
                    }
                }
            };

            File.WriteAllText(journalPath, JsonSerializer.Serialize(crashedJournal, JournalWriteOptions), new UTF8Encoding(false));

            TransactionRecoveryReport report = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir);

            Assert.Equal(1, report.ScannedJournalCount);
            Assert.Equal(0, report.SkippedTerminalCount);
            Assert.Equal(1, report.RecoveredCount);
            Assert.Equal(0, report.RecoveryRequiredCount);
            Assert.Equal(1, report.CleanedOrphanJournalTempFileCount);
            Assert.False(report.HasManualRecoveryRequired);

            TransactionRecoveryEntry entry = Assert.Single(report.Entries);
            Assert.Equal(crashedTxId, entry.TransactionId);
            Assert.Equal(TransactionJournalState.Applying, entry.InitialState);
            Assert.Equal(TransactionJournalState.RolledBack, entry.FinalState);
            Assert.Equal(1, entry.RestoredFileCount);
            Assert.Equal(1, entry.DeletedNewFileCount);
            Assert.Equal(1, entry.CleanedTempFileCount);
            Assert.False(entry.RequiresManualRecovery);

            // File 0 restored bit-for-bit; File 1 intact; temp1 & orphan journal tmp & added file removed
            Assert.Equal(origFp0.Sha256, ComputeSha256(file0));
            Assert.Equal(origFp1.Sha256, ComputeSha256(file1));
            Assert.False(File.Exists(temp1));
            Assert.False(File.Exists(file2New));
            Assert.False(File.Exists(orphanJournalTmp));
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(journalPath).State);

            // Idempotent second run skips terminal journal
            TransactionRecoveryReport secondRun = AssetEditTransaction.RecoverIncompleteTransactions(journalDir);
            Assert.Equal(1, secondRun.ScannedJournalCount);
            Assert.Equal(1, secondRun.SkippedTerminalCount);
            Assert.Equal(0, secondRun.RecoveredCount);
            Assert.Empty(secondRun.Entries);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MissingOrCorruptedBackupDuringRecovery_TransitionsHonestlyToRecoveryRequiredWithManualInstructions()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-recovery-required-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);

            // Case 1: Missing backup for replaced file
            string fileMissingBak = Path.Combine(rootDir, "missing_bak_bundle.bundle");
            File.Copy(Fixture60005Bundle, fileMissingBak);
            FileFingerprint origFpA = AssetEditTransaction.CaptureFileFingerprint(fileMissingBak);
            byte[] replacedA = BuildRepackedBundleBytes(fileMissingBak, "missing-bak-case", temp.FullName);
            File.WriteAllBytes(fileMissingBak, replacedA);
            string replacedShaA = ComputeSha256(fileMissingBak);

            const string txMissingId = "20261206T121000000Z-missingbak01";
            string missingBackupPath = Path.Combine(backupDir, txMissingId, "0000_missing_bak_bundle.bundle.bak");
            string journalMissingPath = Path.Combine(journalDir, txMissingId + AssetEditTransaction.JournalFileSuffix);
            WriteSyntheticApplyingJournal(journalMissingPath, txMissingId, rootDir, backupDir, fileMissingBak, missingBackupPath, origFpA, replacedShaA, replacedA.Length);

            // Case 2: Corrupted backup (1 byte flipped -> SHA-256 mismatch) for replaced file
            string fileCorruptBak = Path.Combine(rootDir, "corrupt_bak_assets.assets");
            File.Copy(Fixture20223PlayerAssets, fileCorruptBak);
            FileFingerprint origFpB = AssetEditTransaction.CaptureFileFingerprint(fileCorruptBak);

            const string txCorruptId = "20261206T121100000Z-corruptbak02";
            string corruptBackupDir = Path.Combine(backupDir, txCorruptId);
            Directory.CreateDirectory(corruptBackupDir);
            string corruptBackupPath = Path.Combine(corruptBackupDir, "0000_corrupt_bak_assets.assets.bak");
            byte[] corruptedBackupBytes = File.ReadAllBytes(fileCorruptBak);
            corruptedBackupBytes[8] ^= 0xFF;
            File.WriteAllBytes(corruptBackupPath, corruptedBackupBytes);
            string corruptedBackupSha = ComputeSha256(corruptBackupPath);

            byte[] replacedB = File.ReadAllBytes(fileCorruptBak);
            replacedB[^1] ^= 0x44;
            File.WriteAllBytes(fileCorruptBak, replacedB);
            string replacedShaB = ComputeSha256(fileCorruptBak);

            string journalCorruptPath = Path.Combine(journalDir, txCorruptId + AssetEditTransaction.JournalFileSuffix);
            WriteSyntheticApplyingJournal(journalCorruptPath, txCorruptId, rootDir, backupDir, fileCorruptBak, corruptBackupPath, origFpB, replacedShaB, replacedB.Length);

            TransactionRecoveryReport report = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir);

            Assert.Equal(2, report.ScannedJournalCount);
            Assert.Equal(0, report.RecoveredCount);
            Assert.Equal(2, report.RecoveryRequiredCount);
            Assert.True(report.HasManualRecoveryRequired);

            TransactionRecoveryEntry missingEntry = report.Entries.Single(e => e.TransactionId == txMissingId);
            Assert.Equal(TransactionJournalState.RecoveryRequired, missingEntry.FinalState);
            Assert.True(missingEntry.RequiresManualRecovery);
            string missingInstruction = Assert.Single(missingEntry.ManualRecoveryInstructions);
            Assert.Contains(fileMissingBak, missingInstruction, StringComparison.Ordinal);
            Assert.Contains(missingBackupPath, missingInstruction, StringComparison.Ordinal);
            Assert.Contains(origFpA.Sha256!, missingInstruction, StringComparison.Ordinal);
            Assert.Contains("MISSING", missingInstruction, StringComparison.OrdinalIgnoreCase);

            TransactionRecoveryEntry corruptEntry = report.Entries.Single(e => e.TransactionId == txCorruptId);
            Assert.Equal(TransactionJournalState.RecoveryRequired, corruptEntry.FinalState);
            Assert.True(corruptEntry.RequiresManualRecovery);
            string corruptInstruction = Assert.Single(corruptEntry.ManualRecoveryInstructions);
            Assert.Contains(fileCorruptBak, corruptInstruction, StringComparison.Ordinal);
            Assert.Contains(corruptBackupPath, corruptInstruction, StringComparison.Ordinal);
            Assert.Contains(origFpB.Sha256!, corruptInstruction, StringComparison.Ordinal);
            Assert.Contains(corruptedBackupSha, corruptInstruction, StringComparison.Ordinal);
            Assert.Contains("CORRUPTED", corruptInstruction, StringComparison.OrdinalIgnoreCase);

            // Live file must NOT have been overwritten with the corrupted backup, and corrupted backup stays preserved!
            Assert.Equal(replacedShaB, ComputeSha256(fileCorruptBak));
            Assert.True(File.Exists(corruptBackupPath));
            Assert.Equal(TransactionJournalState.RecoveryRequired, AssetEditTransaction.ReadJournal(journalMissingPath).State);
            Assert.Equal(TransactionJournalState.RecoveryRequired, AssetEditTransaction.ReadJournal(journalCorruptPath).State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BackupRetentionPolicy_PrunesOldCommittedBackupsByAgeCountAndBytes_WhileStrictlyProtectingIncompleteJournals()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-prune-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);

            string targetFile = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture20223PlayerAssets, targetFile);
            long singleBackupSize = new FileInfo(targetFile).Length;

            DateTimeOffset baseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

            // Commit 4 transactions at deterministic timestamps (t0, t0+10h, t0+20h, t0+30h)
            var committedTxIds = new List<string>();
            for (int step = 0; step < 4; step++)
            {
                DateTimeOffset txTime = baseTime.AddHours(step * 10);
                byte[] mutated = File.ReadAllBytes(targetFile);
                mutated[^1] = (byte)(mutated[^1] ^ (step + 1));

                TransactionResult tx = await AssetEditTransaction.ExecuteAsync(
                    new[] { FileEditOperation.FromBytes(targetFile, mutated) },
                    new AssetEditTransactionOptions
                    {
                        JournalDirectory = journalDir,
                        BackupDirectory = backupDir,
                        RootDirectory = rootDir,
                        BackupPolicy = TransactionBackupPolicy.Default,
                        Clock = () => txTime
                    });

                Assert.Equal(TransactionStatus.Committed, tx.Status);
                committedTxIds.Add(tx.TransactionId);
            }

            // Plant an OLD incomplete journal (in Applying state, 30 days older than everything!) with its own backup folder
            const string incompleteTxId = "20260501T000000000Z-incomplete01";
            string incompleteBackupDir = Path.Combine(backupDir, incompleteTxId);
            Directory.CreateDirectory(incompleteBackupDir);
            string incompleteBackupFile = Path.Combine(incompleteBackupDir, "0000_sharedassets0.assets.bak");
            File.Copy(Fixture20223PlayerAssets, incompleteBackupFile);

            string incompleteJournalPath = Path.Combine(journalDir, incompleteTxId + AssetEditTransaction.JournalFileSuffix);
            var incompleteJournal = new AssetEditTransactionJournal
            {
                SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
                TransactionId = incompleteTxId,
                State = TransactionJournalState.Applying,
                CreatedUtc = baseTime.AddDays(-30),
                UpdatedUtc = baseTime.AddDays(-30),
                RootDirectory = rootDir,
                JournalFilePath = incompleteJournalPath,
                BackupDirectory = backupDir,
                BackupMode = TransactionBackupMode.Required,
                Entries = new[]
                {
                    new TransactionFileJournalEntry
                    {
                        Index = 0,
                        OriginalPath = targetFile,
                        TempStagedPath = $"{targetFile}{AssetEditTransaction.StagedTempMarker}{incompleteTxId}",
                        BackupPath = incompleteBackupFile,
                        ExistedBefore = true,
                        OriginalSha256 = ComputeSha256(incompleteBackupFile),
                        OriginalLength = singleBackupSize,
                        StepState = TransactionFileStepState.BackedUp
                    }
                }
            };
            File.WriteAllText(incompleteJournalPath, JsonSerializer.Serialize(incompleteJournal, JournalWriteOptions), new UTF8Encoding(false));

            DateTimeOffset now = baseTime.AddHours(35); // tx0 age=35h, tx1 age=25h, tx2 age=15h, tx3 age=5h

            // 1. MaxBackupAge = 30h -> prunes tx0 ONLY; protects 30-day-old incomplete journal!
            BackupPruneReport ageReport = AssetEditTransaction.PruneBackups(
                journalDir,
                backupDir,
                new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxBackupAge = TimeSpan.FromHours(30) },
                utcNow: now);

            Assert.Equal(new[] { committedTxIds[0] }, ageReport.PrunedTransactionIds);
            Assert.Equal(3, ageReport.RetainedTransactionCount);
            Assert.Contains(incompleteTxId, ageReport.ProtectedTransactionIds);
            Assert.False(Directory.Exists(Path.Combine(backupDir, committedTxIds[0])));
            Assert.True(Directory.Exists(incompleteBackupDir));
            Assert.True(File.Exists(incompleteBackupFile));

            // 2. MaxBackupTransactions = 2 -> prunes tx1 (oldest remaining committed); retains tx2, tx3; protects incomplete!
            BackupPruneReport countReport = AssetEditTransaction.PruneBackups(
                journalDir,
                backupDir,
                new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxBackupTransactions = 2 },
                utcNow: now);

            Assert.Equal(new[] { committedTxIds[1] }, countReport.PrunedTransactionIds);
            Assert.Equal(new[] { committedTxIds[2], committedTxIds[3] }, countReport.RetainedTransactionIds);
            Assert.Contains(incompleteTxId, countReport.ProtectedTransactionIds);
            Assert.False(Directory.Exists(Path.Combine(backupDir, committedTxIds[1])));
            Assert.True(Directory.Exists(incompleteBackupDir));

            // 3. MaxTotalBackupBytes smaller than 2 backups (and even smaller than the protected backup alone!)
            //    -> prunes tx2 and tx3, yet NEVER deletes the protected incomplete journal's backup!
            BackupPruneReport bytesReport = AssetEditTransaction.PruneBackups(
                journalDir,
                backupDir,
                new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxTotalBackupBytes = singleBackupSize / 2 },
                utcNow: now);

            Assert.Equal(2, bytesReport.PrunedTransactionCount);
            Assert.Equal(0, bytesReport.RetainedTransactionCount);
            Assert.Equal(1, bytesReport.ProtectedTransactionCount);
            Assert.Equal(singleBackupSize * 2, bytesReport.ReclaimedBytes);
            Assert.Equal(singleBackupSize, bytesReport.ProtectedBytes);
            Assert.Contains(incompleteTxId, bytesReport.ProtectedTransactionIds);
            Assert.False(Directory.Exists(Path.Combine(backupDir, committedTxIds[2])));
            Assert.False(Directory.Exists(Path.Combine(backupDir, committedTxIds[3])));
            Assert.True(Directory.Exists(incompleteBackupDir));
            Assert.True(File.Exists(incompleteBackupFile));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SecurityPathValidation_BlocksTraversalSiblingTrapDeviceNamesAndSymlinkEscapesBeforeAnyDiskWrite()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-security-");
        var createdLinks = new List<string>();
        try
        {
            string rootDir = Path.Combine(temp.FullName, "authorized_root");
            string siblingDir = Path.Combine(temp.FullName, "authorized_root2");
            string outsideDir = Path.Combine(temp.FullName, "outside_secret");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(siblingDir);
            Directory.CreateDirectory(outsideDir);

            string outsideExisting = Path.Combine(outsideDir, "secret.assets");
            byte[] secretOriginal = Encoding.UTF8.GetBytes("DO_NOT_OVERWRITE_SECRET");
            File.WriteAllBytes(outsideExisting, secretOriginal);

            byte[] attackerPayload = Encoding.UTF8.GetBytes("ATTACKER_PAYLOAD");

            // 1. Lexical traversal escaping RootDirectory
            string traversalTarget = Path.Combine(rootDir, "..", "outside_secret", "secret.assets");
            TransactionResult traversalRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(traversalTarget, attackerPayload, allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });
            Assert.Equal(TransactionStatus.ValidationFailed, traversalRes.Status);
            Assert.NotEmpty(traversalRes.ValidationErrors);

            // 2. Sibling prefix trap (authorized_root vs authorized_root2)
            string siblingTarget = Path.Combine(siblingDir, "escape.assets");
            TransactionResult siblingRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(siblingTarget, attackerPayload, allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });
            Assert.Equal(TransactionStatus.ValidationFailed, siblingRes.Status);

            // 3. Reserved Windows device name
            string deviceTarget = Path.Combine(rootDir, "CON.assets");
            TransactionResult deviceRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(deviceTarget, attackerPayload, allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });
            Assert.Equal(TransactionStatus.ValidationFailed, deviceRes.Status);

            // 4. Deterministic mocked symlink escape via SymlinkProbe
            string mockedLinkDir = Path.Combine(rootDir, "mocked_escape");
            string mockedTarget = Path.Combine(mockedLinkDir, "secret.assets");
            TransactionResult mockedLinkRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(mockedTarget, attackerPayload, allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    SymlinkProbe = path =>
                        string.Equals(path, mockedLinkDir, SafePathValidator.PathComparison)
                            ? new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: outsideDir)
                            : new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null)
                });
            Assert.Equal(TransactionStatus.ValidationFailed, mockedLinkRes.Status);

            // 5. Real OS directory symlink / NTFS junction escape pointing outside RootDirectory
            string realLinkDir = Path.Combine(rootDir, "real_escape_link");
            Assert.True(TryCreateDirectoryLinkOrJunction(realLinkDir, outsideDir), "Expected host OS directory link or junction creation to succeed.");
            createdLinks.Add(realLinkDir);

            string realEscapeTarget = Path.Combine(realLinkDir, "secret.assets");
            TransactionResult realLinkRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(realEscapeTarget, attackerPayload, allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });
            Assert.Equal(TransactionStatus.ValidationFailed, realLinkRes.Status);

            // Confirm ZERO disk mutations occurred anywhere (secret untouched, no journals/backups/temps created!)
            Assert.Equal(secretOriginal, File.ReadAllBytes(outsideExisting));
            Assert.False(File.Exists(siblingTarget));
            Assert.False(Directory.Exists(journalDir));
            Assert.False(Directory.Exists(backupDir));
        }
        finally
        {
            foreach (string link in createdLinks)
            {
                try
                {
                    if (Directory.Exists(link))
                    {
                        Directory.Delete(link, recursive: false);
                    }
                }
                catch
                {
                }
            }

            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PostCommitHousekeepingFailure_NeverRollsBackOrCorruptsCommittedTransaction()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-postcommit-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            // Sub-case A: BackupMode.Disabled post-commit BackupsPruned journal update throws after txBackupDir was deleted
            string fileA = Path.Combine(rootDir, "fixture_a.bundle");
            File.Copy(Fixture60005Bundle, fileA);
            byte[] newBytesA = BuildRepackedBundleBytes(fileA, "post-commit-disabled", temp.FullName);
            string expectedNewShaA = Convert.ToHexStringLower(SHA256.HashData(newBytesA));

            bool hitBeforeCommitA = false;
            int postCommitClockCallsA = 0;
            bool threwPostCommitA = false;

            TransactionResult resA = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(fileA, newBytesA) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = TransactionBackupPolicy.DisabledTransientOnly,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
                        {
                            hitBeforeCommitA = true;
                        }
                    }),
                    Clock = () =>
                    {
                        if (hitBeforeCommitA)
                        {
                            postCommitClockCallsA++;
                            // 1st call builds State=Committed UpdatedUtc; 2nd call builds post-commit BackupsPruned UpdatedUtc.
                            if (postCommitClockCallsA >= 2)
                            {
                                threwPostCommitA = true;
                                throw new IOException("Simulated post-commit housekeeping failure after Committed was flushed.");
                            }
                        }

                        return DateTimeOffset.UtcNow;
                    }
                });

            Assert.True(threwPostCommitA, "Expected post-commit housekeeping fault to fire.");
            Assert.Equal(TransactionStatus.Committed, resA.Status);
            Assert.Equal(expectedNewShaA, ComputeSha256(fileA));
            Assert.NotNull(resA.JournalPath);
            Assert.Equal(TransactionJournalState.Committed, AssetEditTransaction.ReadJournal(resA.JournalPath!).State);

            // Sub-case B: AutoPruneBackupsOnCommit throws after State=Committed is persisted
            string fileB = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture20223PlayerAssets, fileB);
            byte[] newBytesB = File.ReadAllBytes(fileB);
            newBytesB[^1] ^= 0x55;
            string expectedNewShaB = Convert.ToHexStringLower(SHA256.HashData(newBytesB));

            bool hitBeforeCommitB = false;
            int postCommitClockCallsB = 0;
            bool threwPostCommitB = false;

            TransactionResult resB = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(fileB, newBytesB) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxBackupTransactions = 1 },
                    AutoPruneBackupsOnCommit = true,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        if (ctx.Stage == TransactionFaultStage.BeforeJournalCommitWrite)
                        {
                            hitBeforeCommitB = true;
                        }
                    }),
                    Clock = () =>
                    {
                        if (hitBeforeCommitB)
                        {
                            postCommitClockCallsB++;
                            if (postCommitClockCallsB >= 2)
                            {
                                threwPostCommitB = true;
                                throw new IOException("Simulated post-commit auto-prune failure.");
                            }
                        }

                        return DateTimeOffset.UtcNow;
                    }
                });

            Assert.True(threwPostCommitB, "Expected post-commit auto-prune fault to fire.");
            Assert.Equal(TransactionStatus.Committed, resB.Status);
            Assert.Equal(expectedNewShaB, ComputeSha256(fileB));
            Assert.NotNull(resB.JournalPath);
            Assert.Equal(TransactionJournalState.Committed, AssetEditTransaction.ReadJournal(resB.JournalPath!).State);
            Assert.NotNull(resB.BackupTransactionDirectory);
            Assert.True(Directory.Exists(resB.BackupTransactionDirectory));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RollbackJournalPersistenceFailure_ReturnsRecoveryRequiredPreservesBackupsAndDoesNotAbortRecoveryScan()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-rollback-persist-fail-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            string origSha0 = ComputeSha256(file0);
            string origSha1 = ComputeSha256(file1);
            byte[] newBytes0 = BuildRepackedBundleBytes(file0, "rollback-persist-fail", temp.FullName);
            byte[] newBytes1 = File.ReadAllBytes(file1);
            newBytes1[^1] ^= 0x19;

            // Inject fault at BeforeReplaceFile[1] AND block final journal persistence once rollback enters file 0
            bool blockJournalWrites = false;
            string? capturedTxId = null;

            TransactionResult result = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        capturedTxId = ctx.TransactionId;
                        if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 1)
                        {
                            throw new IOException("Primary mid-apply failure on file 1.");
                        }

                        if (ctx.Stage == TransactionFaultStage.DuringRollback && ctx.OperationIndex == 0)
                        {
                            blockJournalWrites = true;
                        }
                    }),
                    SymlinkProbe = path =>
                    {
                        if (blockJournalWrites && path.Contains(AssetEditTransaction.JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "Simulated journal write block");
                        }

                        return new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null);
                    }
                });

            // Must return RecoveryRequired cleanly (never throw unhandled!), targets restored, backup preserved
            Assert.Equal(TransactionStatus.RecoveryRequired, result.Status);
            Assert.NotEmpty(result.ManualRecoveryInstructions);
            Assert.Equal(origSha0, ComputeSha256(file0));
            Assert.Equal(origSha1, ComputeSha256(file1));
            Assert.NotNull(capturedTxId);
            string preservedBackupDir = Path.Combine(backupDir, capturedTxId!);
            Assert.True(Directory.Exists(preservedBackupDir), "Backup folder must be preserved when RolledBack journal persistence fails.");

            // Now add a second recoverable journal in the same journal directory and block ONLY the first journal during recovery
            string file2 = Path.Combine(rootDir, "second_recoverable.assets");
            File.Copy(Fixture20223PlayerAssets, file2);
            FileFingerprint origFp2 = AssetEditTransaction.CaptureFileFingerprint(file2);
            const string secondTxId = "20261206T235900000Z-secondok0002";
            string secondBackupDir = Path.Combine(backupDir, secondTxId);
            Directory.CreateDirectory(secondBackupDir);
            string secondBackupPath = Path.Combine(secondBackupDir, "0000_second_recoverable.assets.bak");
            File.Copy(file2, secondBackupPath);
            byte[] replaced2 = File.ReadAllBytes(file2);
            replaced2[^1] ^= 0x66;
            File.WriteAllBytes(file2, replaced2);
            string secondJournalPath = Path.Combine(journalDir, secondTxId + AssetEditTransaction.JournalFileSuffix);
            WriteSyntheticApplyingJournal(secondJournalPath, secondTxId, rootDir, backupDir, file2, secondBackupPath, origFp2, ComputeSha256(file2), replaced2.Length);

            TransactionRecoveryReport report = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(
                journalDir,
                new TransactionRecoveryOptions
                {
                    SymlinkProbe = path =>
                    {
                        if (path.Contains(capturedTxId!, StringComparison.OrdinalIgnoreCase)
                            && path.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
                        {
                            return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "Blocked journal persistence for tx1");
                        }

                        return new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null);
                    }
                });

            Assert.Equal(2, report.ScannedJournalCount);
            Assert.Equal(1, report.RecoveryRequiredCount);
            Assert.Equal(1, report.RecoveredCount);
            Assert.True(Directory.Exists(preservedBackupDir));
            Assert.Equal(origFp2.Sha256, ComputeSha256(file2));
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(secondJournalPath).State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MidApplyingConcurrentModification_OnSecondFile_BlocksCommitRollsBackFirstFileAndPreservesExternalEdit()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-midapply-race-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);

            string file0 = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string file1 = Path.Combine(rootDir, "sharedassets0.assets");
            File.Copy(Fixture60005Bundle, file0);
            File.Copy(Fixture20223PlayerAssets, file1);

            string origSha0 = ComputeSha256(file0);
            string origSha1 = ComputeSha256(file1);

            byte[] newBytes0 = BuildRepackedBundleBytes(file0, "mid-apply-race-0", temp.FullName);
            byte[] newBytes1 = File.ReadAllBytes(file1);
            newBytes1[^1] ^= 0x33;

            string? externalSha1 = null;
            byte[]? externalBytes1 = null;

            TransactionResult result = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(file0, newBytes0, expectedOriginalSha256: origSha0),
                    FileEditOperation.FromBytes(file1, newBytes1, expectedOriginalSha256: origSha1)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        // Externally mutate file 1 AFTER file 0 has already been replaced atomically!
                        if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 1)
                        {
                            externalBytes1 = File.ReadAllBytes(file1);
                            externalBytes1[4] ^= 0xAA;
                            File.WriteAllBytes(file1, externalBytes1);
                            externalSha1 = ComputeSha256(file1);
                        }
                    })
                });

            Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, result.Status);
            Assert.NotNull(externalSha1);
            var conflict = Assert.Single(result.ConcurrencyConflicts);
            Assert.Equal(Path.GetFullPath(file1), conflict.TargetPath);
            Assert.Equal(origSha1, conflict.ExpectedOriginalSha256);
            Assert.Equal(externalSha1, conflict.ActualSha256);

            // File 0 was rolled back bit-for-bit to OriginalSha256; File 1 preserved the external edit untouched!
            Assert.Equal(origSha0, ComputeSha256(file0));
            Assert.Equal(externalSha1, ComputeSha256(file1));
            Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));
            Assert.NotNull(result.JournalPath);
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(result.JournalPath!).State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CrashRecovery_HandlesMalformedJournalsWithoutCrashing_AndEscalatesAmbiguousNewFileToRecoveryRequired()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-malformed-recovery-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);

            // 1. Malformed journal: "entries": null
            string nullEntriesPath = Path.Combine(journalDir, "20261206T010000000Z-nullent00001" + AssetEditTransaction.JournalFileSuffix);
            File.WriteAllText(
                nullEntriesPath,
                """{"schemaVersion":1,"transactionId":"20261206T010000000Z-nullent00001","state":"Applying","entries":null}""",
                new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => AssetEditTransaction.ReadJournal(nullEntriesPath));

            // 2. Malformed journal: path-traversal TransactionId
            string traversalTxPath = Path.Combine(journalDir, "20261206T010100000Z-badtx0000002" + AssetEditTransaction.JournalFileSuffix);
            File.WriteAllText(
                traversalTxPath,
                """{"schemaVersion":1,"transactionId":"../escape","state":"Applying","entries":[]}""",
                new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => AssetEditTransaction.ReadJournal(traversalTxPath));

            // 3. Malformed journal: "createdDirectories": null
            string nullCreatedDirsPath = Path.Combine(journalDir, "20261206T010200000Z-nulldir00003" + AssetEditTransaction.JournalFileSuffix);
            File.WriteAllText(
                nullCreatedDirsPath,
                """{"schemaVersion":1,"transactionId":"20261206T010200000Z-nulldir00003","state":"Applying","createdDirectories":null,"entries":[]}""",
                new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => AssetEditTransaction.ReadJournal(nullCreatedDirsPath));

            // 4. Ambiguous ExistedBefore == false mid-apply crash: StepState still BackedUp, temp file gone,
            //    live target exists with unexpected hash != ExpectedNewSha256 -> must escalate to RecoveryRequired!
            string ambiguousNewFile = Path.Combine(rootDir, "ambiguous_new.bin");
            byte[] externalContent = Encoding.UTF8.GetBytes("UNEXPECTED_MODIFIED_CONTENT_AT_NEW_PATH");
            File.WriteAllBytes(ambiguousNewFile, externalContent);
            string externalSha = ComputeSha256(ambiguousNewFile);

            const string ambiguousTxId = "20261206T010300000Z-newambig0004";
            string ambiguousJournalPath = Path.Combine(journalDir, ambiguousTxId + AssetEditTransaction.JournalFileSuffix);
            var ambiguousJournal = new AssetEditTransactionJournal
            {
                SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
                TransactionId = ambiguousTxId,
                State = TransactionJournalState.Applying,
                CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-3),
                UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-3),
                RootDirectory = rootDir,
                JournalFilePath = ambiguousJournalPath,
                BackupDirectory = backupDir,
                BackupMode = TransactionBackupMode.Required,
                Entries = new[]
                {
                    new TransactionFileJournalEntry
                    {
                        Index = 0,
                        OriginalPath = ambiguousNewFile,
                        TempStagedPath = $"{ambiguousNewFile}{AssetEditTransaction.StagedTempMarker}{ambiguousTxId}",
                        BackupPath = null,
                        ExistedBefore = false,
                        OriginalSha256 = null,
                        OriginalLength = 0,
                        ExpectedNewSha256 = new string('a', 64),
                        ExpectedNewLength = 128,
                        StepState = TransactionFileStepState.BackedUp
                    }
                }
            };
            File.WriteAllText(ambiguousJournalPath, JsonSerializer.Serialize(ambiguousJournal, JournalWriteOptions), new UTF8Encoding(false));

            // 5. Valid recoverable Applying journal alongside the malformed/ambiguous ones
            string validTarget = Path.Combine(rootDir, "valid_recover.assets");
            File.Copy(Fixture20223PlayerAssets, validTarget);
            FileFingerprint validOrigFp = AssetEditTransaction.CaptureFileFingerprint(validTarget);
            const string validTxId = "20261206T010400000Z-validrec0005";
            string validBackupDir = Path.Combine(backupDir, validTxId);
            Directory.CreateDirectory(validBackupDir);
            string validBackupPath = Path.Combine(validBackupDir, "0000_valid_recover.assets.bak");
            File.Copy(validTarget, validBackupPath);
            byte[] validReplaced = File.ReadAllBytes(validTarget);
            validReplaced[^1] ^= 0x88;
            File.WriteAllBytes(validTarget, validReplaced);
            string validJournalPath = Path.Combine(journalDir, validTxId + AssetEditTransaction.JournalFileSuffix);
            WriteSyntheticApplyingJournal(validJournalPath, validTxId, rootDir, backupDir, validTarget, validBackupPath, validOrigFp, ComputeSha256(validTarget), validReplaced.Length);

            TransactionRecoveryReport report = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir);

            Assert.Equal(5, report.ScannedJournalCount);
            Assert.Equal(1, report.RecoveredCount);
            Assert.Equal(4, report.RecoveryRequiredCount);
            Assert.True(report.HasManualRecoveryRequired);

            // Ambiguous new file escalated to RecoveryRequired and was NOT silently deleted
            TransactionRecoveryEntry ambigEntry = report.Entries.Single(e => e.TransactionId == ambiguousTxId);
            Assert.Equal(TransactionJournalState.RecoveryRequired, ambigEntry.FinalState);
            Assert.True(ambigEntry.RequiresManualRecovery);
            Assert.NotEmpty(ambigEntry.ManualRecoveryInstructions);
            Assert.True(File.Exists(ambiguousNewFile));
            Assert.Equal(externalSha, ComputeSha256(ambiguousNewFile));
            Assert.Equal(TransactionJournalState.RecoveryRequired, AssetEditTransaction.ReadJournal(ambiguousJournalPath).State);

            // Valid journal still recovered completely despite malformed siblings
            Assert.Equal(validOrigFp.Sha256, ComputeSha256(validTarget));
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(validJournalPath).State);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StagingFailureDirectoryCleanup_PruneBackupsCasingAndReparseSafety_AndInRootLeafSymlinkProbe()
    {
        var temp = Directory.CreateTempSubdirectory("as-tx-edge-hardening-");
        var createdLinks = new List<string>();
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            string outsideDir = Path.Combine(temp.FullName, "outside_large");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(outsideDir);

            // 1. Staging stream failure after EnsureParentDirectoriesTracked must clean up newly created empty directories
            string nestedNewDir = Path.Combine(rootDir, "fresh_a", "fresh_b");
            string nestedNewFile = Path.Combine(nestedNewDir, "payload.bin");
            TransactionResult stageFail = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromStreamFactory(
                        nestedNewFile,
                        _ => throw new IOException("Simulated stream factory failure mid-staging."),
                        allowCreateNew: true)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir
                });

            Assert.Equal(TransactionStatus.RolledBack, stageFail.Status);
            Assert.False(File.Exists(nestedNewFile));
            Assert.False(Directory.Exists(nestedNewDir));
            Assert.False(Directory.Exists(Path.Combine(rootDir, "fresh_a")));

            // 2. In-root leaf symlink mocked via SymlinkProbe MUST be rejected consistently even when RootDirectory != null
            string realFile = Path.Combine(rootDir, "real_target.assets");
            File.WriteAllBytes(realFile, Encoding.UTF8.GetBytes("real"));
            string inRootLeafLink = Path.Combine(rootDir, "in_root_leaf_link.assets");

            TransactionResult leafLinkRes = await AssetEditTransaction.ExecuteAsync(
                new[] { FileEditOperation.FromBytes(inRootLeafLink, Encoding.UTF8.GetBytes("overwrite"), allowCreateNew: true) },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    SymlinkProbe = path =>
                        string.Equals(path, Path.GetFullPath(inRootLeafLink), SafePathValidator.PathComparison)
                            ? new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: realFile)
                            : new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null)
                });
            Assert.Equal(TransactionStatus.ValidationFailed, leafLinkRes.Status);
            Assert.NotEmpty(leafLinkRes.ValidationErrors);

            // 3. PruneBackups: reparse-point / symlink inside backup dir must NOT be traversed for byte accounting,
            //    and case-mismatched folder name on Windows must remain protected for incomplete journals
            string outsideLargeFile = Path.Combine(outsideDir, "huge.bin");
            File.WriteAllBytes(outsideLargeFile, new byte[256 * 1024]);

            string pruneJournalDir = Path.Combine(temp.FullName, "prune_journals");
            string pruneBackupDir = Path.Combine(temp.FullName, "prune_backups");
            Directory.CreateDirectory(pruneJournalDir);
            Directory.CreateDirectory(pruneBackupDir);

            // Committed transaction backup with a small 16-byte real file plus a symlink/junction pointing to 256 KB outsideDir
            const string committedTxId = "20260601T000000000Z-comm00000001";
            string committedBakFolder = Path.Combine(pruneBackupDir, committedTxId);
            Directory.CreateDirectory(committedBakFolder);
            File.WriteAllBytes(Path.Combine(committedBakFolder, "0000_small.bak"), new byte[16]);
            string innerLink = Path.Combine(committedBakFolder, "linked_outside");
            Assert.True(TryCreateDirectoryLinkOrJunction(innerLink, outsideDir));
            createdLinks.Add(innerLink);

            string committedJournalPath = Path.Combine(pruneJournalDir, committedTxId + AssetEditTransaction.JournalFileSuffix);
            var committedJournal = new AssetEditTransactionJournal
            {
                SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
                TransactionId = committedTxId,
                State = TransactionJournalState.Committed,
                CreatedUtc = DateTimeOffset.UtcNow.AddHours(-1),
                UpdatedUtc = DateTimeOffset.UtcNow.AddHours(-1),
                JournalFilePath = committedJournalPath,
                BackupDirectory = pruneBackupDir,
                Entries = Array.Empty<TransactionFileJournalEntry>()
            };
            File.WriteAllText(committedJournalPath, JsonSerializer.Serialize(committedJournal, JournalWriteOptions), new UTF8Encoding(false));

            // Incomplete journal with lowercase ID vs uppercase backup directory on case-insensitive OS (same case on Linux)
            const string incompleteIdLower = "20260501T000000000Z-incase000002";
            string incompleteFolderName = OperatingSystem.IsWindows() ? incompleteIdLower.ToUpperInvariant() : incompleteIdLower;
            string incompleteBakFolder = Path.Combine(pruneBackupDir, incompleteFolderName);
            Directory.CreateDirectory(incompleteBakFolder);
            File.WriteAllBytes(Path.Combine(incompleteBakFolder, "0000_keep.bak"), new byte[32]);

            string incompleteJournalPath = Path.Combine(pruneJournalDir, incompleteIdLower + AssetEditTransaction.JournalFileSuffix);
            var incompleteJournal = new AssetEditTransactionJournal
            {
                SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
                TransactionId = incompleteIdLower,
                State = TransactionJournalState.Applying,
                CreatedUtc = DateTimeOffset.UtcNow.AddDays(-10),
                UpdatedUtc = DateTimeOffset.UtcNow.AddDays(-10),
                JournalFilePath = incompleteJournalPath,
                BackupDirectory = pruneBackupDir,
                Entries = Array.Empty<TransactionFileJournalEntry>()
            };
            File.WriteAllText(incompleteJournalPath, JsonSerializer.Serialize(incompleteJournal, JournalWriteOptions), new UTF8Encoding(false));

            // Cap = 1024 bytes: if ComputeDirectoryTotalBytes followed innerLink (256 KB), committedTxId would be pruned;
            // skipping reparse points keeps committedTxId at 16 bytes (+ 32 bytes protected = 48 <= 1024) -> retained!
            BackupPruneReport report = AssetEditTransaction.PruneBackups(
                pruneJournalDir,
                pruneBackupDir,
                new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxTotalBackupBytes = 1024 });

            Assert.Equal(0, report.PrunedTransactionCount);
            Assert.Equal(1, report.RetainedTransactionCount);
            Assert.Equal(16, report.RetainedBytes);
            Assert.Equal(1, report.ProtectedTransactionCount);
            Assert.Equal(32, report.ProtectedBytes);
            Assert.True(File.Exists(outsideLargeFile));

            // Now force pruning with MaxTotalBackupBytes = 0: incomplete folder (even with different casing on Windows) stays protected!
            // Remove innerLink before deleting committedBakFolder so we also verify safe deletion on all OSes.
            Directory.Delete(innerLink, recursive: false);
            createdLinks.Remove(innerLink);

            BackupPruneReport zeroCapReport = AssetEditTransaction.PruneBackups(
                pruneJournalDir,
                pruneBackupDir,
                new TransactionBackupPolicy { Mode = TransactionBackupMode.Required, MaxTotalBackupBytes = 0 });

            Assert.Equal(1, zeroCapReport.PrunedTransactionCount);
            Assert.Equal(1, zeroCapReport.ProtectedTransactionCount);
            Assert.False(Directory.Exists(committedBakFolder));
            Assert.True(Directory.Exists(incompleteBakFolder));
        }
        finally
        {
            foreach (string link in createdLinks)
            {
                try
                {
                    if (Directory.Exists(link))
                    {
                        Directory.Delete(link, recursive: false);
                    }
                }
                catch
                {
                }
            }

            temp.Delete(recursive: true);
        }
    }

    private static void WriteSyntheticApplyingJournal(
        string journalPath,
        string txId,
        string rootDir,
        string backupDir,
        string targetPath,
        string backupPath,
        FileFingerprint origFp,
        string newSha,
        long newLen)
    {
        var journal = new AssetEditTransactionJournal
        {
            SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
            TransactionId = txId,
            State = TransactionJournalState.Applying,
            CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            RootDirectory = rootDir,
            JournalFilePath = journalPath,
            BackupDirectory = backupDir,
            BackupMode = TransactionBackupMode.Required,
            Entries = new[]
            {
                new TransactionFileJournalEntry
                {
                    Index = 0,
                    OriginalPath = targetPath,
                    TempStagedPath = $"{targetPath}{AssetEditTransaction.StagedTempMarker}{txId}",
                    BackupPath = backupPath,
                    ExistedBefore = true,
                    OriginalSha256 = origFp.Sha256,
                    OriginalLength = origFp.Length,
                    OriginalLastWriteTimeUtc = origFp.LastWriteTimeUtc,
                    ExpectedNewSha256 = newSha,
                    ExpectedNewLength = newLen,
                    StepState = TransactionFileStepState.Replaced
                }
            }
        };

        File.WriteAllText(journalPath, JsonSerializer.Serialize(journal, JournalWriteOptions), new UTF8Encoding(false));
    }

    private static byte[] BuildRepackedBundleBytes(string sourceBundlePath, string tag, string tempRoot)
    {
        string outPath = Path.Combine(tempRoot, $"repack-{tag}-{Guid.NewGuid():N}.bundle");
        try
        {
            byte[] textBytes = Encoding.UTF8.GetBytes($"Transaction test payload [{tag}] " + new string('X', 256));
            BundleTextAssetEditor.WriteRepackedCopy(
                sourceBundlePath,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                textBytes,
                outPath,
                UnityFsCompressionMode.Lz4);
            return File.ReadAllBytes(outPath);
        }
        finally
        {
            if (File.Exists(outPath))
            {
                File.Delete(outPath);
            }
        }
    }

    private static long FindFirstTexture2DPathId(string assetsPath)
    {
        using var am = new AssetsManager();
        am.LoadFiles(assetsPath);
        var sf = Assert.Single(am.assetsFileList);
        Texture2D tex = sf.Objects.OfType<Texture2D>().First();
        return tex.m_PathID;
    }

    private static byte[] CreateSolidRgba(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i + 0] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }

        return data;
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static bool TryCreateDirectoryLinkOrJunction(string linkPath, string targetDir)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
            return true;
        }
        catch
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (proc == null)
            {
                return false;
            }

            proc.WaitForExit(10_000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
