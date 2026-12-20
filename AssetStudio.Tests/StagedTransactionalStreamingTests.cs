#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Editing;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

public sealed class StagedTransactionalStreamingTests
{
    private const string Fixture60005Bundle = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60007Bundle = "6000.7/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture7000Bundle = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005PlayerAssets = "6000.5/player-mono/sharedassets0.assets";
    private const string Fixture60005PlayerResS = "6000.5/player-mono/sharedassets0.assets.resS";
    private const string Fixture60005SineWav = "6000.5/fixture/Truth/sine_mono.wav";

    [Fact]
    public void StagedContainerPatch_BuildPatchedContainerToFile_VerifiesSha256AndCleansUpTempFilesOnDispose()
    {
        using var temp = new TempTestDir("as-staged-patch-");
        string sourceBundle = CopyFixture(Fixture60005Bundle, temp.Root, "source.bundle");

        AssetEditCommand cmd;
        string entryName;
        long pathId;
        byte[] replacement = Encoding.UTF8.GetBytes("Staged streaming patch verification payload " + new string('Z', 2048));
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            TextAsset text = sf.Objects.OfType<TextAsset>().First();
            pathId = text.m_PathID;
            cmd = AssetEditCommand.CreateReplaceTextAsset(text, replacement, containerFilePath: sourceBundle);
        }

        string stagedPath;
        string stagedDir;
        using (StagedContainerPatch patch = EditRoundTripVerifier.BuildPatchedContainerToFile(
            sourceBundle,
            new[] { cmd },
            UnityFsCompressionMode.Lz4))
        {
            stagedPath = patch.ContainerFilePath;
            stagedDir = Path.GetDirectoryName(stagedPath)!;

            Assert.False(patch.IsDisposed);
            Assert.True(File.Exists(stagedPath));
            Assert.Equal(new FileInfo(stagedPath).Length, patch.ContainerLength);
            Assert.Equal(AssetEditTransaction.CaptureFileFingerprint(stagedPath).Sha256, patch.ContainerSha256);
            Assert.Equal(1, patch.AppliedCommandCount);
            Assert.Equal(UnityFsCompressionMode.Lz4, patch.AppliedBundleCompression);
            Assert.Empty(patch.StagedSidecarFiles);

            EditRoundTripVerificationReport report = EditRoundTripVerifier.VerifyRoundTrip(
                sourceBundle,
                stagedPath,
                new[]
                {
                    new EditedObjectExpectation
                    {
                        SerializedFileName = entryName,
                        PathId = pathId,
                        ExpectedClassId = ClassIDType.TextAsset,
                        AssertEditedObject = (obj, _) => Assert.Equal(replacement, Assert.IsType<TextAsset>(obj).m_Script)
                    }
                });
            Assert.True(report.Passed, report.ToSummaryString());

            ContainerPatchResult inMemory = patch.ToInMemoryResult();
            Assert.Equal(patch.ContainerLength, inMemory.ContainerBytes.LongLength);
            Assert.Equal(patch.ContainerSha256, AssetEditTarget.ComputeSha256Hex(inMemory.ContainerBytes));

            patch.Dispose();
            patch.Dispose(); // Idempotent double-dispose
            Assert.True(patch.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => patch.ToInMemoryResult());
        }

        Assert.False(File.Exists(stagedPath));
        Assert.False(Directory.Exists(stagedDir));
    }

    [Fact]
    public void BuildNoOpRepackedContainerToFile_StandaloneAndBundle_StreamsAndCleansUp()
    {
        using var temp = new TempTestDir("as-staged-noop-");
        string sourceBundle = CopyFixture(Fixture60005Bundle, temp.Root, "noop.bundle");
        string standaloneDir = Path.Combine(temp.Root, "standalone");
        Directory.CreateDirectory(standaloneDir);
        string sourceStandalone = CopyFixture(Fixture60005PlayerAssets, standaloneDir, "sharedassets0.assets");
        CopyFixture(Fixture60005PlayerResS, standaloneDir, "sharedassets0.assets.resS");

        string bundleStagedPath;
        using (StagedContainerPatch bundlePatch = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(
            sourceBundle,
            UnityFsCompressionMode.Lz4HC))
        {
            bundleStagedPath = bundlePatch.ContainerFilePath;
            Assert.True(File.Exists(bundleStagedPath));
            Assert.Equal(0, bundlePatch.AppliedCommandCount);
            Assert.Equal(UnityFsCompressionMode.Lz4HC, bundlePatch.AppliedBundleCompression);
            Assert.Equal(AssetEditTransaction.CaptureFileFingerprint(bundleStagedPath).Sha256, bundlePatch.ContainerSha256);

            EditRoundTripVerificationReport report = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceBundle, bundleStagedPath);
            Assert.True(report.Passed, report.ToSummaryString());
        }
        Assert.False(File.Exists(bundleStagedPath));

        string standaloneStagedPath;
        using (StagedContainerPatch standalonePatch = EditRoundTripVerifier.BuildNoOpRepackedContainerToFile(sourceStandalone))
        {
            standaloneStagedPath = standalonePatch.ContainerFilePath;
            Assert.True(File.Exists(standaloneStagedPath));
            Assert.Equal(0, standalonePatch.AppliedCommandCount);
            Assert.Null(standalonePatch.AppliedBundleCompression);
            Assert.Equal(
                AssetEditTransaction.CaptureFileFingerprint(sourceStandalone).Sha256,
                standalonePatch.ContainerSha256);

            EditRoundTripVerificationReport report = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceStandalone, standaloneStagedPath);
            Assert.True(report.Passed, report.ToSummaryString());
        }
        Assert.False(File.Exists(standaloneStagedPath));
    }

    [Theory]
    [InlineData(Fixture60005Bundle)]
    [InlineData(Fixture60007Bundle)]
    [InlineData(Fixture7000Bundle)]
    public void WritePatchedContainerCopy_UnityFsV8AndV9_StreamsWithoutCorruptingSiblings(string relativeFixture)
    {
        using var temp = new TempTestDir("as-copy-v8v9-");
        string sourceBundle = CopyFixture(relativeFixture, temp.Root, "fixture");
        string outputBundle = Path.Combine(temp.Root, "edited_fixture");

        AssetEditCommand cmd;
        string entryName;
        long pathId;
        byte[] replacement = Encoding.UTF8.GetBytes("Streamed WritePatchedContainerCopy payload " + relativeFixture);
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            TextAsset text = sf.Objects.OfType<TextAsset>().First();
            pathId = text.m_PathID;
            cmd = AssetEditCommand.CreateReplaceTextAsset(text, replacement, containerFilePath: sourceBundle);
        }

        ContainerPatchResult result = EditRoundTripVerifier.WritePatchedContainerCopy(
            sourceBundle,
            outputBundle,
            new[] { cmd },
            UnityFsCompressionMode.Lz4);

        Assert.Equal(1, result.AppliedCommandCount);
        Assert.True(File.Exists(outputBundle));

        EditRoundTripVerificationReport report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceBundle,
            outputBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = pathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) => Assert.Equal(replacement, Assert.IsType<TextAsset>(obj).m_Script)
                }
            });
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 1, report.UntouchedObjectsVerified);
    }

    [Fact]
    public void WritePatchedContainerCopy_StandaloneWithSidecarAndSplitArchive_StreamsCleanly()
    {
        using var temp = new TempTestDir("as-copy-standalone-split-");

        // 1. Standalone .assets + .resS sidecar
        string standaloneSrcDir = Path.Combine(temp.Root, "src_standalone");
        string standaloneOutDir = Path.Combine(temp.Root, "out_standalone");
        Directory.CreateDirectory(standaloneSrcDir);
        string standaloneSrc = CopyFixture(Fixture60005PlayerAssets, standaloneSrcDir, "sharedassets0.assets");
        CopyFixture(Fixture60005PlayerResS, standaloneSrcDir, "sharedassets0.assets.resS");
        string standaloneOut = Path.Combine(standaloneOutDir, "sharedassets0.assets");

        byte[] newPixels = Enumerable.Repeat((byte)0x55, 4 * 4 * 4).ToArray();
        Texture2DReplacementSpec texSpec = Texture2DReplacementSpec.FromRgba32(4, 4, newPixels, generateMipmaps: false, writeToStreamedResS: true);
        AssetEditCommand texCmd;
        byte[] origSiblingPixels;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(standaloneSrc);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            Texture2D target = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
            origSiblingPixels = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 5L).image_data.GetData();
            texCmd = AssetEditCommand.CreateReplaceTexture2D(target, texSpec, containerFilePath: standaloneSrc);
        }

        ContainerPatchResult standaloneResult = EditRoundTripVerifier.WritePatchedContainerCopy(
            standaloneSrc,
            standaloneOut,
            new[] { texCmd });
        Assert.Equal(1, standaloneResult.AppliedCommandCount);
        Assert.True(File.Exists(Path.Combine(standaloneOutDir, "sharedassets0.assets.resS")));
        Assert.Single(standaloneResult.UpdatedSidecarFiles);

        EditRoundTripVerificationReport standaloneReport = EditRoundTripVerifier.VerifyRoundTrip(
            standaloneSrc,
            standaloneOut,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = "sharedassets0.assets",
                    PathId = 6L,
                    ExpectedClassId = ClassIDType.Texture2D,
                    AssertEditedObject = (obj, sf) =>
                    {
                        var edited = Assert.IsType<Texture2D>(obj);
                        Assert.Equal(texSpec.ImageData, edited.image_data.GetData());
                        Assert.Equal(origSiblingPixels, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 5L).image_data.GetData());
                    }
                }
            });
        Assert.True(standaloneReport.Passed, standaloneReport.ToSummaryString());

        // 2. Split archive (.split0..splitN)
        byte[] origBundleBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005Bundle));
        string splitStem = Path.Combine(temp.Root, "split_source.bundle");
        int chunkLen = (origBundleBytes.Length + 7) / 8;
        int partIndex = 0;
        foreach (byte[] chunk in origBundleBytes.Chunk(chunkLen))
        {
            File.WriteAllBytes(splitStem + ".split" + partIndex++, chunk);
        }

        string splitFirst = splitStem + ".split0";
        string splitOutFirst = Path.Combine(temp.Root, "split_edited.bundle.split0");
        string splitMessage = "Split archive streamed copy payload " + new string('S', 1500);
        AssetEditCommand splitCmd;
        using (var archive = UnitySplitArchive.Open(splitFirst))
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(archive.LogicalPath);
            TextAsset text = Assert.Single(am.assetsFileList).Objects.OfType<TextAsset>().First();
            splitCmd = AssetEditCommand.CreateReplaceTextAsset(text, splitMessage, containerFilePath: splitFirst);
        }

        ContainerPatchResult splitResult = EditRoundTripVerifier.WritePatchedContainerCopy(
            splitFirst,
            splitOutFirst,
            new[] { splitCmd });
        Assert.Equal(1, splitResult.AppliedCommandCount);
        Assert.True(File.Exists(splitOutFirst));

        using (var reopened = UnitySplitArchive.Open(splitOutFirst))
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(reopened.LogicalPath);
            TextAsset editedText = Assert.Single(am.assetsFileList).Objects.OfType<TextAsset>()
                .Single(t => t.m_PathID == splitCmd.Target.PathId);
            Assert.Equal(splitMessage, Encoding.UTF8.GetString(editedText.m_Script));
            Assert.Equal(splitResult.ContainerBytes, File.ReadAllBytes(reopened.LogicalPath));
        }
    }

    [Fact]
    public async Task TransactionalEditUseCases_CommitsViaStagedFileAndCleansUpTempFilesAfterDispose()
    {
        using var temp = new TempTestDir("as-tx-staged-");

        // Part A: UnityFS v9 bundle staged commit (verified copy + transactional in-place)
        string liveBundle = CopyFixture(Fixture60007Bundle, temp.Root, "v9_live.bundle");
        string copyOut = Path.Combine(temp.Root, "v9_copy.bundle");
        string journalDir = Path.Combine(temp.Root, "journals_bundle");

        long textPathId;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(liveBundle);
            textPathId = Assert.Single(am.assetsFileList).Objects.OfType<TextAsset>().First().m_PathID;
        }

        string newText = "Transactional staged file commit payload v9";
        string bundleStagedPath;
        string bundleStagedDir;
        using (TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
            liveBundle,
            new[] { TransactionalEditOperation.ReplaceTextAsset(textPathId, newText) },
            UnityFsCompressionMode.Lz4))
        {
            Assert.NotNull(preview.StagedContainerFilePath);
            bundleStagedPath = preview.StagedContainerFilePath!;
            bundleStagedDir = Path.GetDirectoryName(bundleStagedPath)!;
            Assert.True(File.Exists(bundleStagedPath));
            Assert.Equal(new FileInfo(bundleStagedPath).Length, preview.PatchedByteLength);
            Assert.Equal(AssetEditTransaction.CaptureFileFingerprint(bundleStagedPath).Sha256, preview.PatchedSha256);

            TransactionalEditCommitResult copyResult = TransactionalEditUseCases.CommitVerifiedCopy(preview, copyOut);
            Assert.True(copyResult.IsSuccess, copyResult.FailureReason);
            Assert.Equal(preview.PatchedSha256, copyResult.TargetSha256);

            TransactionalEditCommitResult inPlaceResult = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
                preview,
                journalDir,
                TransactionBackupMode.Required);
            Assert.True(inPlaceResult.IsSuccess, inPlaceResult.FailureReason);
            Assert.NotNull(inPlaceResult.VerificationReport);
            Assert.True(inPlaceResult.VerificationReport!.Passed, inPlaceResult.VerificationReport.ToSummaryString());
            Assert.Equal(preview.PatchedSha256, AssetEditTransaction.CaptureFileFingerprint(liveBundle).Sha256);

            preview.Dispose();
            Assert.True(preview.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => TransactionalEditUseCases.CommitVerifiedCopy(preview, Path.Combine(temp.Root, "after_dispose.bundle")));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => TransactionalEditUseCases.CommitTransactionalInPlaceAsync(preview, journalDir));
        }

        Assert.False(File.Exists(bundleStagedPath));
        Assert.False(Directory.Exists(bundleStagedDir));

        // Part B: Standalone .assets + staged sidecar .resS commit via FromStagedFile + cleanup
        string playerDir = Path.Combine(temp.Root, "player");
        Directory.CreateDirectory(playerDir);
        string liveAssets = CopyFixture(Fixture60005PlayerAssets, playerDir, "sharedassets0.assets");
        string liveResS = CopyFixture(Fixture60005PlayerResS, playerDir, "sharedassets0.assets.resS");
        string sidecarJournalDir = Path.Combine(temp.Root, "journals_sidecar");

        string origResSSha = AssetEditTransaction.CaptureFileFingerprint(liveResS).Sha256!;
        byte[] pixels = Enumerable.Repeat((byte)0xA4, 4 * 4 * 4).ToArray();
        Texture2DReplacementSpec texSpec = Texture2DReplacementSpec.FromRgba32(4, 4, pixels, generateMipmaps: false, writeToStreamedResS: true);

        string stagedMainPath;
        string stagedSidecarPath;
        using (TransactionalEditPreview sidecarPreview = TransactionalEditUseCases.StageAndPreviewEdits(
            liveAssets,
            new[] { TransactionalEditOperation.ReplaceTexture2D(6L, texSpec) }))
        {
            Assert.NotNull(sidecarPreview.StagedContainerFilePath);
            stagedMainPath = sidecarPreview.StagedContainerFilePath!;
            stagedSidecarPath = Assert.Single(sidecarPreview.StagedSidecarFiles).Value;
            Assert.True(File.Exists(stagedMainPath));
            Assert.True(File.Exists(stagedSidecarPath));

            TransactionalEditCommitResult commitResult = await TransactionalEditUseCases.CommitTransactionalInPlaceAsync(
                sidecarPreview,
                sidecarJournalDir,
                TransactionBackupMode.Required);
            Assert.True(commitResult.IsSuccess, commitResult.FailureReason);
            Assert.Single(commitResult.WrittenSidecarPaths);
            Assert.NotEqual(origResSSha, AssetEditTransaction.CaptureFileFingerprint(liveResS).Sha256);
        }

        Assert.False(File.Exists(stagedMainPath));
        Assert.False(File.Exists(stagedSidecarPath));
    }

    [Fact]
    public void UnitySplitArchive_PartitionLong_HandlesOverTwoGiBWithoutOverflowAndWritesFromFile()
    {
        // 1. Growing past 2 GiB and 4 GiB across 1 GiB fragments
        IReadOnlyList<(long Offset, long Length)> fiveGb = UnitySplitArchive.Partition(
            5_000_000_000L,
            new[] { 1_000_000_000L, 1_000_000_000L });
        Assert.Equal(5, fiveGb.Count);
        long expectedOffset = 0;
        for (int i = 0; i < fiveGb.Count; i++)
        {
            Assert.Equal(expectedOffset, fiveGb[i].Offset);
            Assert.Equal(1_000_000_000L, fiveGb[i].Length);
            expectedOffset += fiveGb[i].Length;
        }
        Assert.Equal(5_000_000_000L, expectedOffset);

        // 2. Existing fragments individually larger than int.MaxValue (> 2 GiB)
        IReadOnlyList<(long Offset, long Length)> hugeParts = UnitySplitArchive.Partition(
            5_500_000_000L,
            new[] { 3_000_000_000L, 2_000_000_000L });
        Assert.True(hugeParts.Count >= 2);
        long cursor = 0;
        foreach (var (offset, length) in hugeParts)
        {
            Assert.Equal(cursor, offset);
            Assert.True(length > 0);
            cursor += length;
        }
        Assert.Equal(5_500_000_000L, cursor);

        // 3. Shrinking below first > 2 GiB fragment collapses to 1 part
        IReadOnlyList<(long Offset, long Length)> shrunk = UnitySplitArchive.Partition(
            2_500_000_000L,
            new[] { 3_000_000_000L, 3_000_000_000L });
        var only = Assert.Single(shrunk);
        Assert.Equal(0L, only.Offset);
        Assert.Equal(2_500_000_000L, only.Length);

        // 4. WriteSplitPartsFromFile slices via SubStream + CopyExactPooled and reassembles bit-identically
        using var temp = new TempTestDir("as-split-stream-write-");
        string stagedSource = Path.Combine(temp.Root, "payload.bin");
        byte[] synthetic = new byte[300 * 1024 + 17];
        new Random(42).NextBytes(synthetic);
        File.WriteAllBytes(stagedSource, synthetic);

        string outFirst = Path.Combine(temp.Root, "out.bin.split0");
        IReadOnlyList<string> writtenParts = UnitySplitArchive.WriteSplitPartsFromFile(
            stagedSource,
            outFirst,
            new long[] { 100 * 1024, 100 * 1024 });
        Assert.Equal(4, writtenParts.Count);

        using var reopened = UnitySplitArchive.Open(outFirst);
        Assert.Equal(synthetic.LongLength, reopened.Length);
        Assert.Equal(synthetic, File.ReadAllBytes(reopened.LogicalPath));
    }

    [Fact]
    public void UnityFsEditEntries_StreamingHelpers_MatchInMemoryRead()
    {
        using var temp = new TempTestDir("as-entry-stream-");
        string bundlePath = UnityFixtureCorpus.File(Fixture60005Bundle);

        using var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = FileReader.OpenPlain(bundlePath, fs);
        using var bundle = UnityFsBundleRepacker.OpenStreamingBundle(reader, fs.Length);

        BundleFile.Node serialized = bundle.DirectoryNodes.First(static n => (n.flags & 4) != 0);
        byte[] expectedBytes = UnityFsEditEntries.Read(bundle, serialized);

        using (Stream entryStream = UnityFsEditEntries.OpenEntryStream(bundle, serialized.path))
        using (var copied = new MemoryStream())
        {
            entryStream.CopyTo(copied);
            Assert.Equal(expectedBytes, copied.ToArray());
        }

        using (var ms = new MemoryStream())
        {
            UnityFsEditEntries.CopyEntryToStream(bundle, serialized.path, ms);
            Assert.Equal(expectedBytes, ms.ToArray());
        }

        string extractedPath = UnityFsEditEntries.ExtractEntryToTempFile(bundle, serialized.path, temp.Root);
        Assert.True(File.Exists(extractedPath));
        Assert.Equal(expectedBytes, File.ReadAllBytes(extractedPath));
    }

    [Fact]
    public void BatchAssetEditor_StreamingMultiOperationBundleEdit_WithFileBackedTextAndFsb5Audio()
    {
        using var temp = new TempTestDir("as-batch-stream-");
        string sourceBundle = CopyFixture(Fixture60005Bundle, temp.Root, "source.bundle");
        string outputBundle = Path.Combine(temp.Root, "edited_batch.bundle");

        string entryName;
        long textPathId;
        long matPathId;
        long texPathId;
        long audioPathId;
        string fsb5FilePath = Path.Combine(temp.Root, "replacement.fsb");

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceBundle);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
            texPathId = sf.Objects.OfType<Texture2D>().First().m_PathID;
            AudioClip clip = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm");
            audioPathId = clip.m_PathID;
            File.WriteAllBytes(fsb5FilePath, clip.m_AudioData.GetData());
        }

        string textFilePath = Path.Combine(temp.Root, "replacement_text.txt");
        byte[] expectedText = Encoding.UTF8.GetBytes("File-backed BatchTextAssetEdit payload " + new string('B', 4096));
        File.WriteAllBytes(textFilePath, expectedText);

        byte[] texPixels = Enumerable.Repeat((byte)0x77, 4 * 4 * 4).ToArray();
        Texture2DReplacementSpec texSpec = Texture2DReplacementSpec.FromRgba32(4, 4, texPixels, generateMipmaps: false, writeToStreamedResS: true);
        AudioClipReplacementSpec fsb5Spec = AudioClipReplacementSpec.FromFsb5File(fsb5FilePath, writeToStreamedResource: true);
        Assert.Equal(Path.GetFullPath(fsb5FilePath), fsb5Spec.PayloadFilePath);
        Assert.Equal(new FileInfo(fsb5FilePath).Length, fsb5Spec.PayloadLength);

        var matSpec = new MaterialEditSpec
        {
            CustomRenderQueue = 2550
        };

        var operations = new BatchEditOperation[]
        {
            BatchTextAssetEdit.FromFile(null, textPathId, textFilePath),
            new BatchMaterialEdit(null, matPathId, matSpec),
            new BatchTexture2DEdit(null, texPathId, texSpec),
            new BatchAudioClipEdit(null, audioPathId, fsb5Spec)
        };

        BatchEditResult result = BatchAssetEditor.WriteBundleBatchEditedCopy(
            sourceBundle,
            operations,
            outputBundle,
            UnityFsCompressionMode.Lz4);

        Assert.Equal(4, result.AppliedOperationCount);
        Assert.Equal(3, result.ModifiedEntryCount);
        Assert.Equal(2, result.SidecarPaths.Count);
        Assert.NotNull(result.BundleRepackResult);

        using (var verifyAm = CreateIsolatedManager())
        {
            verifyAm.LoadFiles(outputBundle);
            SerializedFile sf = Assert.Single(verifyAm.assetsFileList);
            Assert.Equal(expectedText, sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
            Assert.Equal(2550, sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId).m_CustomRenderQueue);
            Assert.Equal(texSpec.ImageData, sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId).image_data.GetData());
            Assert.Equal(File.ReadAllBytes(fsb5FilePath), sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == audioPathId).m_AudioData.GetData());
        }

        // Verify AssetEditUseCases.EditAudioClip routes FSB5 and WAV through file-backed specs cleanly
        string fsbOutDir = Path.Combine(temp.Root, "audio_fsb_out");
        AudioClipEditCopyResult fsbCopy = AssetEditUseCases.EditAudioClip(
            new EditedCopyTarget
            {
                SourceFilePath = sourceBundle,
                SerializedEntryName = entryName,
                ExactOutputDirectory = fsbOutDir,
                TreatAsBundle = true,
                PathId = audioPathId,
                Compression = UnityFsCompressionMode.Lz4
            },
            fsb5FilePath,
            writeToStreamedResource: true);
        Assert.True(File.Exists(fsbCopy.EditedFilePath));

        string wavOutDir = Path.Combine(temp.Root, "audio_wav_out");
        AudioClipEditCopyResult wavCopy = AssetEditUseCases.EditAudioClip(
            new EditedCopyTarget
            {
                SourceFilePath = sourceBundle,
                SerializedEntryName = entryName,
                ExactOutputDirectory = wavOutDir,
                TreatAsBundle = true,
                PathId = audioPathId,
                Compression = UnityFsCompressionMode.Lz4
            },
            UnityFixtureCorpus.File(Fixture60005SineWav),
            writeToStreamedResource: true);
        Assert.True(File.Exists(wavCopy.EditedFilePath));

        // Verify BatchEditOperation leaf hierarchy is sealed
        Type[] leafTypes =
        {
            typeof(BatchTextAssetEdit),
            typeof(BatchMaterialEdit),
            typeof(BatchMonoBehaviourEdit),
            typeof(BatchTexture2DEdit),
            typeof(BatchMeshEdit),
            typeof(BatchAudioClipEdit),
            typeof(BatchAnimationClipEdit),
            typeof(BatchTransformEdit),
            typeof(BatchGameObjectEdit)
        };
        foreach (Type leaf in leafTypes)
        {
            Assert.True(leaf.IsSealed, $"{leaf.Name} should be sealed.");
            Assert.True(typeof(BatchEditOperation).IsAssignableFrom(leaf));
        }
    }

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static string CopyFixture(string relativeFixturePath, string destDir, string destFileName)
    {
        string dest = Path.Combine(destDir, destFileName);
        File.Copy(UnityFixtureCorpus.File(relativeFixturePath), dest, overwrite: true);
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
