#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Modding;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class LegacySemanticDiffAndCapabilityTests
{
    private const string Fixture56Lz4 = "5.6/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture56Lzma = "5.6/fixture/StandaloneWindows64/lzma/fixture";
    private const string Fixture56RawNoTypeTree = "5.6/fixture/StandaloneWindows64/raw-notypetree/fixture";
    private const string Fixture20194Lz4 = "2019.4/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture20194PlayerAssets = "2019.4/player-mono/sharedassets0.assets";
    private const string Fixture60007Lz4 = "6000.7/fixture/StandaloneWindows64/lz4/fixture";

    // Objective 20 Test 1: Modified vs Relocated (ByteStart shift on untouched sibling in real 5.6 bundle)

    [Fact]
    public void SemanticDiff_ByteStartShiftOnUntouchedSibling_ClassifiesEditedAsModifiedAndShiftedSiblingAsRelocated()
    {
        using var temp = new ScopedTempDir("as-sem-reloc-");
        string baselineDir = temp.CreateSubDir("baseline");
        string targetDir = temp.CreateSubDir("target");

        string baselineBundle = Path.Combine(baselineDir, "fixture.bundle");
        string targetBundle = Path.Combine(targetDir, "fixture.bundle");
        File.Copy(UnityFixtureCorpus.File(Fixture56Lz4), baselineBundle);

        string serializedFileName;
        long editedPathId;
        List<long> expectedShiftedSiblingIds;

        using (var probeMgr = CreateIsolatedManager(lazyLoading: false))
        {
            probeMgr.LoadFiles(baselineBundle);
            SerializedFile sf = Assert.Single(probeMgr.assetsFileList);
            serializedFileName = sf.fileName;

            var candidate = sf.Objects
                .OfType<TextAsset>()
                .Select(t => (Asset: t, Info: sf.ObjectInfoDic[t.m_PathID]))
                .OrderBy(static x => x.Info.byteStart)
                .First(x => sf.m_Objects.Any(o => o.m_PathID != x.Asset.m_PathID && o.byteStart > x.Info.byteStart));

            editedPathId = candidate.Asset.m_PathID;
            expectedShiftedSiblingIds = sf.m_Objects
                .Where(o => o.m_PathID != editedPathId && o.byteStart > candidate.Info.byteStart)
                .Select(static o => o.m_PathID)
                .ToList();
        }

        Assert.NotEmpty(expectedShiftedSiblingIds);

        string expandedPayload = new string('R', 512) + "\nrelocation-shift-test";
        BundleTextAssetEditor.WriteRepackedCopy(
            baselineBundle,
            serializedFileName,
            editedPathId,
            Encoding.UTF8.GetBytes(expandedPayload),
            targetBundle,
            compression: null);

        var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };
        PortableBuildSnapshot baseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir, snapOptions);
        PortableBuildSnapshot targetSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, snapOptions);

        // 1. SnapshotBuildComparator
        SnapshotBuildComparisonReport snapReport = SnapshotBuildComparator.Compare(baseSnap, targetSnap);
        Assert.Equal(1, snapReport.ModifiedCount);
        Assert.True(snapReport.RelocatedCount >= expectedShiftedSiblingIds.Count);

        SnapshotAssetDiffEntry editedDiff = Assert.Single(
            snapReport.AssetDiffs,
            d => (d.TargetAsset ?? d.BaselineAsset)!.PathId == editedPathId);
        Assert.Equal(SnapshotAssetChangeKind.Modified, editedDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.Modified, editedDiff.SemanticChangeKind);
        Assert.True(editedDiff.ContentVerified);

        foreach (long siblingId in expectedShiftedSiblingIds)
        {
            SnapshotAssetDiffEntry siblingDiff = Assert.Single(
                snapReport.AssetDiffs,
                d => (d.TargetAsset ?? d.BaselineAsset)!.PathId == siblingId);
            Assert.Equal(SnapshotSemanticChangeKind.Relocated, siblingDiff.SemanticChangeKind);
            Assert.True(siblingDiff.ContentVerified);
            Assert.NotNull(siblingDiff.BaselineAsset);
            Assert.NotNull(siblingDiff.TargetAsset);
            Assert.NotEqual(siblingDiff.BaselineAsset!.ByteStart, siblingDiff.TargetAsset!.ByteStart);
            Assert.Equal(siblingDiff.BaselineAsset.ContentHash, siblingDiff.TargetAsset.ContentHash);
        }

        // 2. AssetSemanticDiffService
        SemanticBuildDiffReport semanticReport = AssetSemanticDiffService.CompareBuilds(baselineDir, targetDir);
        Assert.Equal(1, semanticReport.SemanticallyModifiedCount);
        Assert.True(semanticReport.RelocatedCount >= expectedShiftedSiblingIds.Count);

        AssetPairSemanticDiff editedSemantic = Assert.Single(semanticReport.AssetDiffs, d => d.TargetPathId == editedPathId);
        Assert.Equal(SnapshotSemanticChangeKind.Modified, editedSemantic.SemanticChangeKind);
        Assert.True(editedSemantic.IsSemanticallyModified);

        long sampleSiblingId = expectedShiftedSiblingIds[0];
        AssetPairSemanticDiff siblingSemantic = Assert.Single(semanticReport.AssetDiffs, d => d.TargetPathId == sampleSiblingId);
        Assert.Equal(SnapshotSemanticChangeKind.Relocated, siblingSemantic.SemanticChangeKind);
        Assert.False(siblingSemantic.IsSemanticallyModified);

        // 3. BuildDiffService (full content verification)
        List<BuildDiffAssetSnapshot> baseIndexSnaps;
        List<BuildDiffAssetSnapshot> targetIndexSnaps;
        using (var baseMgr = CreateIsolatedManager(lazyLoading: true))
        {
            baseMgr.LoadFiles(baselineBundle);
            baseIndexSnaps = BuildDiffService.ExtractSnapshotsFromProjectIndex(baseMgr.ProjectIndex);
        }
        using (var targetMgr = CreateIsolatedManager(lazyLoading: true))
        {
            targetMgr.LoadFiles(targetBundle);
            targetIndexSnaps = BuildDiffService.ExtractSnapshotsFromProjectIndex(targetMgr.ProjectIndex);
        }

        BuildDiffReport buildDiff = BuildDiffService.CompareAssetSnapshots(
            baselineDir,
            baseIndexSnaps,
            targetDir,
            targetIndexSnaps,
            baselineFiles: null,
            targetFiles: null,
            BuildDiffContentCheck.FullContent,
            CancellationToken.None);

        Assert.Equal(1, buildDiff.ModifiedAssets);
        Assert.True(buildDiff.RelocatedAssets >= expectedShiftedSiblingIds.Count);

        BuildDiffAssetEntry buildDiffEdited = Assert.Single(buildDiff.AssetEntries, e => e.PathId == editedPathId);
        Assert.Equal(BuildDiffChangeKind.Modified, buildDiffEdited.ChangeKind);

        BuildDiffAssetEntry buildDiffSibling = Assert.Single(buildDiff.AssetEntries, e => e.PathId == sampleSiblingId);
        Assert.Equal(BuildDiffChangeKind.Relocated, buildDiffSibling.ChangeKind);
        Assert.True(buildDiffSibling.IsRelocated);
        Assert.True(buildDiffSibling.ContentVerified);
        Assert.NotEqual(buildDiffSibling.BaselineByteStart, buildDiffSibling.TargetByteStart);
    }

    // Objective 20 Test 2: External .resS Relocated via SemanticPayloadHash

    [Fact]
    public void SemanticDiff_ExternalResSRelocated_UsesSemanticPayloadHashToClassifyAsRelocatedNotModified()
    {
        using var temp = new ScopedTempDir("as-sem-ress-");
        string baselineDir = temp.CreateSubDir("baseline");
        string targetDir = temp.CreateSubDir("target");

        string baselineAssets = CopyStandaloneWithSidecars(Fixture20194PlayerAssets, baselineDir);
        string resourceSidecar = Path.Combine(baselineDir, "sharedassets0.resource");
        if (File.Exists(resourceSidecar))
        {
            File.Copy(resourceSidecar, Path.Combine(targetDir, "sharedassets0.resource"));
        }

        long relocatedTexPathId;
        int width;
        int height;
        TextureFormat format;
        int mipCount;
        byte[] exactPixels;
        long originalResOffset;

        using (var am = CreateIsolatedManager(lazyLoading: false))
        {
            am.LoadFiles(baselineAssets);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            Texture2D streamedTex = sf.Objects
                .OfType<Texture2D>()
                .First(t => t.m_StreamData is { size: > 0 } && !string.IsNullOrEmpty(t.m_StreamData.path));

            relocatedTexPathId = streamedTex.m_PathID;
            width = streamedTex.m_Width;
            height = streamedTex.m_Height;
            format = streamedTex.m_TextureFormat;
            mipCount = streamedTex.m_MipCount;
            originalResOffset = streamedTex.m_StreamData!.offset;
            exactPixels = streamedTex.image_data.GetData();
            Assert.Equal((int)streamedTex.m_StreamData.size, exactPixels.Length);
        }

        string targetAssets = Path.Combine(targetDir, "sharedassets0.assets");
        var identicalPixelsSpec = new Texture2DReplacementSpec(
            width,
            height,
            format,
            exactPixels,
            mipCount,
            writeToStreamedResS: true);
        Texture2DEditResult texEdit = Texture2DEditor.WriteStandaloneEditedCopy(
            baselineAssets,
            relocatedTexPathId,
            identicalPixelsSpec,
            targetAssets);
        Assert.True(texEdit.IsStreamed);
        Assert.NotNull(texEdit.SidecarResSPath);

        var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };
        PortableBuildSnapshot baseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir, snapOptions);
        PortableBuildSnapshot targetSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, snapOptions);

        PortableSnapshotAssetEntry baseEntry = Assert.Single(baseSnap.Assets, a => a.PathId == relocatedTexPathId);
        PortableSnapshotAssetEntry targetEntry = Assert.Single(targetSnap.Assets, a => a.PathId == relocatedTexPathId);
        Assert.Equal(originalResOffset, baseEntry.ExternalStreamOffset);
        Assert.NotNull(targetEntry.ExternalStreamOffset);
        Assert.True(targetEntry.ExternalStreamOffset > originalResOffset);
        Assert.NotEqual(baseEntry.ContentHash, targetEntry.ContentHash);
        Assert.False(string.IsNullOrEmpty(baseEntry.SemanticPayloadHash));
        Assert.Equal(baseEntry.SemanticPayloadHash, targetEntry.SemanticPayloadHash);

        SnapshotBuildComparisonReport report = SnapshotBuildComparator.Compare(baseSnap, targetSnap);
        Assert.Equal(0, report.ModifiedCount);
        Assert.True(report.RelocatedCount >= 1);

        SnapshotAssetDiffEntry texDiff = Assert.Single(
            report.AssetDiffs,
            d => (d.TargetAsset ?? d.BaselineAsset)!.PathId == relocatedTexPathId);
        Assert.Equal(SnapshotAssetChangeKind.Relocated, texDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.Relocated, texDiff.SemanticChangeKind);
        Assert.NotEqual(SnapshotAssetChangeKind.Modified, texDiff.ChangeKind);
        Assert.Equal(SnapshotMatchConfidence.ProvenContentHash, texDiff.Confidence);
        Assert.True(texDiff.ContentVerified);
        Assert.Contains("semantic payload hash", texDiff.Reason, StringComparison.OrdinalIgnoreCase);

        SemanticBuildDiffReport semReport = AssetSemanticDiffService.CompareBuilds(baselineDir, targetDir);
        Assert.Equal(0, semReport.SemanticallyModifiedCount);
        Assert.True(semReport.RelocatedCount >= 1);
        AssetPairSemanticDiff semTex = Assert.Single(semReport.AssetDiffs, d => d.TargetPathId == relocatedTexPathId);
        Assert.Equal(SnapshotSemanticChangeKind.Relocated, semTex.SemanticChangeKind);
        Assert.False(semTex.IsSemanticallyModified);
    }

    // Objective 20 Test 3: Repacked (same-codec no-op repack) vs Unchanged (byte-identical)

    [Fact]
    public void SemanticDiff_SameCodecNoOpRepackVsByteIdentical_DistinguishesRepackedFromUnchanged()
    {
        using var temp = new ScopedTempDir("as-sem-repack-");
        string baselineDir = temp.CreateSubDir("baseline");
        string identicalDir = temp.CreateSubDir("identical");
        string repackedDir = temp.CreateSubDir("repacked");

        string baseBundle = Path.Combine(baselineDir, "fixture.bundle");
        string identicalBundle = Path.Combine(identicalDir, "fixture.bundle");
        string repackedBundle = Path.Combine(repackedDir, "fixture.bundle");

        File.Copy(UnityFixtureCorpus.File(Fixture56Lz4), baseBundle);
        File.Copy(baseBundle, identicalBundle);
        RepackSameCodecWithDifferentChunkSize(baseBundle, repackedBundle, chunkSize: 64 * 1024);

        var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };
        PortableBuildSnapshot baseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir, snapOptions);
        PortableBuildSnapshot identicalSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(identicalDir, snapOptions);
        PortableBuildSnapshot repackedSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(repackedDir, snapOptions);

        // Byte-identical -> Unchanged
        SnapshotBuildComparisonReport identicalReport = SnapshotBuildComparator.Compare(baseSnap, identicalSnap);
        Assert.Equal(1, identicalReport.UnchangedFilesCount);
        Assert.Equal(0, identicalReport.RepackedFilesCount);
        Assert.Equal(0, identicalReport.ModifiedFilesCount);
        Assert.Equal(SnapshotSemanticChangeKind.Unchanged, Assert.Single(identicalReport.FileDiffs).SemanticChangeKind);
        Assert.Equal(baseSnap.Assets.Count, identicalReport.UnchangedContentVerifiedCount);
        Assert.Equal(0, identicalReport.RepackedCount);
        Assert.All(identicalReport.AssetDiffs, d =>
        {
            Assert.Equal(SnapshotAssetChangeKind.UnchangedContentVerified, d.ChangeKind);
            Assert.Equal(SnapshotSemanticChangeKind.Unchanged, d.SemanticChangeKind);
        });

        // Same-codec repack with changed container FileSha256 & untouched payloads/offsets -> Repacked
        Assert.NotEqual(Assert.Single(baseSnap.Files).FileSha256, Assert.Single(repackedSnap.Files).FileSha256);
        Assert.Equal(Assert.Single(baseSnap.Files).CompressionKind, Assert.Single(repackedSnap.Files).CompressionKind);

        SnapshotBuildComparisonReport repackedReport = SnapshotBuildComparator.Compare(baseSnap, repackedSnap);
        Assert.Equal(1, repackedReport.RepackedFilesCount);
        Assert.Equal(0, repackedReport.ModifiedFilesCount);
        Assert.Equal(0, repackedReport.CompressionOnlyFilesCount);
        Assert.Equal(0, repackedReport.MetadataOnlyFilesCount);

        SnapshotFileDiffEntry repackedFile = Assert.Single(repackedReport.FileDiffs);
        Assert.Equal(SnapshotFileChangeKind.Repacked, repackedFile.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.Repacked, repackedFile.SemanticChangeKind);

        Assert.Equal(baseSnap.Assets.Count, repackedReport.RepackedCount);
        Assert.Equal(0, repackedReport.ModifiedCount);
        Assert.All(repackedReport.AssetDiffs, d =>
        {
            Assert.Equal(SnapshotSemanticChangeKind.Repacked, d.SemanticChangeKind);
            Assert.True(d.ContentVerified);
        });

        SemanticBuildDiffReport semRepacked = AssetSemanticDiffService.CompareBuilds(baselineDir, repackedDir);
        Assert.Equal(0, semRepacked.SemanticallyModifiedCount);
        Assert.Equal(baseSnap.Assets.Count, semRepacked.RepackedCount);
        Assert.All(semRepacked.AssetDiffs, d =>
        {
            Assert.Equal(SnapshotSemanticChangeKind.Repacked, d.SemanticChangeKind);
            Assert.False(d.IsSemanticallyModified);
        });
    }

    // Objective 20 Test 4: CompressionOnly (UnityFS v6 LZ4HC -> LZMA and -> None)

    [Fact]
    public void SemanticDiff_CompressionOnlyRepack_UnityFsV6Lz4HcToLzmaAndNone_ClassifiesAsCompressionOnly()
    {
        using var temp = new ScopedTempDir("as-sem-comp-");
        string baselineDir = temp.CreateSubDir("baseline");
        string lzmaDir = temp.CreateSubDir("lzma");
        string noneDir = temp.CreateSubDir("none");

        string baseBundle = Path.Combine(baselineDir, "fixture.bundle");
        string lzmaBundle = Path.Combine(lzmaDir, "fixture.bundle");
        string noneBundle = Path.Combine(noneDir, "fixture.bundle");

        File.Copy(UnityFixtureCorpus.File(Fixture56Lz4), baseBundle);
        File.WriteAllBytes(lzmaBundle, EditRoundTripVerifier.BuildNoOpRepackedContainerBytes(baseBundle, UnityFsCompressionMode.Lzma));
        File.WriteAllBytes(noneBundle, EditRoundTripVerifier.BuildNoOpRepackedContainerBytes(baseBundle, UnityFsCompressionMode.None));

        var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };
        PortableBuildSnapshot baseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir, snapOptions);
        PortableBuildSnapshot lzmaSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(lzmaDir, snapOptions);
        PortableBuildSnapshot noneSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(noneDir, snapOptions);

        Assert.Equal("LZ4HC", Assert.Single(baseSnap.Files).CompressionKind);
        Assert.Equal("LZMA", Assert.Single(lzmaSnap.Files).CompressionKind);
        Assert.Equal("None", Assert.Single(noneSnap.Files).CompressionKind);

        foreach (var (targetDir, targetSnap) in new[] { (lzmaDir, lzmaSnap), (noneDir, noneSnap) })
        {
            SnapshotBuildComparisonReport report = SnapshotBuildComparator.Compare(baseSnap, targetSnap);
            Assert.Equal(1, report.CompressionOnlyFilesCount);
            Assert.Equal(0, report.ModifiedFilesCount);
            Assert.Equal(0, report.RepackedFilesCount);

            SnapshotFileDiffEntry fileDiff = Assert.Single(report.FileDiffs);
            Assert.Equal(SnapshotFileChangeKind.CompressionOnly, fileDiff.ChangeKind);
            Assert.Equal(SnapshotSemanticChangeKind.CompressionOnly, fileDiff.SemanticChangeKind);
            Assert.Contains("CompressionKind", fileDiff.ChangedFields);

            Assert.Equal(baseSnap.Assets.Count, report.CompressionOnlyCount);
            Assert.Equal(0, report.ModifiedCount);
            Assert.All(report.AssetDiffs, d =>
            {
                Assert.Equal(SnapshotSemanticChangeKind.CompressionOnly, d.SemanticChangeKind);
                Assert.True(d.ContentVerified);
            });

            SemanticBuildDiffReport semReport = AssetSemanticDiffService.CompareBuilds(baselineDir, targetDir);
            Assert.Equal(0, semReport.SemanticallyModifiedCount);
            Assert.Equal(baseSnap.Assets.Count, semReport.CompressionOnlyCount);
            Assert.All(semReport.AssetDiffs, d =>
            {
                Assert.Equal(SnapshotSemanticChangeKind.CompressionOnly, d.SemanticChangeKind);
                Assert.False(d.IsSemanticallyModified);
            });
        }
    }

    // Objective 20 Test 5: MetadataOnly (UnityVersion / BundleFormatVersion / TypeTree metadata only)

    [Fact]
    public void SemanticDiff_MetadataOnlyChanges_HeaderUnityVersionBundleFormatAndTypeTrees_ClassifiesAsMetadataOnly()
    {
        using var temp = new ScopedTempDir("as-sem-meta-");
        var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };

        // 5a: Standalone SerializedFile with only UnityVersion changed
        string sfBaseDir = temp.CreateSubDir("sf_base");
        string sfTargetDir = temp.CreateSubDir("sf_target");

        byte[] payloadBytes = EncodeTextAsset("MetaDoc", "identical semantic payload", bigEndian: false, includeLegacyPathName: false);
        File.WriteAllBytes(
            Path.Combine(sfBaseDir, "meta.assets"),
            BuildSerializedFileV22WithTextAssets("2022.3.10f1", includeTypeTrees: false, (101L, payloadBytes)));
        File.WriteAllBytes(
            Path.Combine(sfTargetDir, "meta.assets"),
            BuildSerializedFileV22WithTextAssets("2022.3.20f1", includeTypeTrees: false, (101L, payloadBytes)));

        PortableBuildSnapshot sfBaseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(sfBaseDir, snapOptions);
        PortableBuildSnapshot sfTargetSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(sfTargetDir, snapOptions);
        SnapshotBuildComparisonReport sfReport = SnapshotBuildComparator.Compare(sfBaseSnap, sfTargetSnap);

        Assert.Equal(1, sfReport.MetadataOnlyFilesCount);
        Assert.Equal(0, sfReport.ModifiedFilesCount);
        SnapshotFileDiffEntry sfFileDiff = Assert.Single(sfReport.FileDiffs);
        Assert.Equal(SnapshotFileChangeKind.MetadataOnly, sfFileDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.MetadataOnly, sfFileDiff.SemanticChangeKind);
        Assert.Contains("UnityVersion", sfFileDiff.ChangedFields);

        Assert.Equal(1, sfReport.MetadataOnlyCount);
        Assert.Equal(0, sfReport.ModifiedCount);
        SnapshotAssetDiffEntry sfAssetDiff = Assert.Single(sfReport.AssetDiffs);
        Assert.Equal(SnapshotAssetChangeKind.MetadataOnly, sfAssetDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.MetadataOnly, sfAssetDiff.SemanticChangeKind);
        Assert.True(sfAssetDiff.ContentVerified);

        // 5b: UnityFS v6 (no TypeTrees, 2022.3.10f1) -> UnityFS v7 (with TypeTrees, 2022.3.20f1), same None codec & identical payload
        string bundleBaseDir = temp.CreateSubDir("bundle_base");
        string bundleTargetDir = temp.CreateSubDir("bundle_target");

        byte[] sfNoTt = BuildSerializedFileV22WithTextAssets("2022.3.10f1", includeTypeTrees: false, (202L, payloadBytes));
        byte[] sfWithTt = BuildSerializedFileV22WithTextAssets("2022.3.20f1", includeTypeTrees: true, (202L, payloadBytes));
        File.WriteAllBytes(
            Path.Combine(bundleBaseDir, "meta.bundle"),
            BuildUncompressedUnityFsBundle(bundleVersion: 6u, unityRevision: "2022.3.10f1", entryPath: "CAB-meta01", sfNoTt));
        File.WriteAllBytes(
            Path.Combine(bundleTargetDir, "meta.bundle"),
            BuildUncompressedUnityFsBundle(bundleVersion: 7u, unityRevision: "2022.3.20f1", entryPath: "CAB-meta01", sfWithTt));

        PortableBuildSnapshot bundleBaseSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(bundleBaseDir, snapOptions);
        PortableBuildSnapshot bundleTargetSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(bundleTargetDir, snapOptions);
        SnapshotBuildComparisonReport bundleReport = SnapshotBuildComparator.Compare(bundleBaseSnap, bundleTargetSnap);

        Assert.Equal(1, bundleReport.MetadataOnlyFilesCount);
        SnapshotFileDiffEntry bundleFileDiff = Assert.Single(bundleReport.FileDiffs);
        Assert.Equal(SnapshotFileChangeKind.MetadataOnly, bundleFileDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.MetadataOnly, bundleFileDiff.SemanticChangeKind);
        Assert.Contains("BundleFormatVersion", bundleFileDiff.ChangedFields);
        Assert.Contains("HasTypeTrees", bundleFileDiff.ChangedFields);
        Assert.Contains("UnityVersion", bundleFileDiff.ChangedFields);

        SnapshotAssetDiffEntry bundleAssetDiff = Assert.Single(bundleReport.AssetDiffs);
        Assert.Equal(SnapshotAssetChangeKind.MetadataOnly, bundleAssetDiff.ChangeKind);
        Assert.Equal(SnapshotSemanticChangeKind.MetadataOnly, bundleAssetDiff.SemanticChangeKind);

        SemanticBuildDiffReport semMeta = AssetSemanticDiffService.CompareBuilds(bundleBaseDir, bundleTargetDir);
        Assert.Equal(0, semMeta.SemanticallyModifiedCount);
        Assert.Equal(1, semMeta.MetadataOnlyCount);
        AssetPairSemanticDiff semMetaEntry = Assert.Single(semMeta.AssetDiffs);
        Assert.Equal(SnapshotSemanticChangeKind.MetadataOnly, semMetaEntry.SemanticChangeKind);
        Assert.False(semMetaEntry.IsSemanticallyModified);
    }

    // Objective 20 Test 6: CLI compare --change-kind (all 6) + BuildDiffDialogViewModel semantic filters & counters

    [Fact]
    public async Task SemanticDiff_CliCompareChangeKindAndBuildDiffDialogViewModel_FilterAllSixSemanticClassifications()
    {
        using var temp = new ScopedTempDir("as-sem-cli-vm-");
        string baselineDir = temp.CreateSubDir("baseline");
        string targetDir = temp.CreateSubDir("target");

        string fixture56 = UnityFixtureCorpus.File(Fixture56Lz4);

        // 1) Unchanged
        File.Copy(fixture56, Path.Combine(baselineDir, "unchanged.bundle"));
        File.Copy(fixture56, Path.Combine(targetDir, "unchanged.bundle"));

        // 2) Repacked (same codec, different chunk size)
        string repackedSrc = Path.Combine(baselineDir, "repacked.bundle");
        File.Copy(fixture56, repackedSrc);
        RepackSameCodecWithDifferentChunkSize(repackedSrc, Path.Combine(targetDir, "repacked.bundle"), chunkSize: 64 * 1024);

        // 3) CompressionOnly (LZ4HC -> LZMA)
        string compSrc = Path.Combine(baselineDir, "compressed.bundle");
        File.Copy(fixture56, compSrc);
        File.WriteAllBytes(
            Path.Combine(targetDir, "compressed.bundle"),
            EditRoundTripVerifier.BuildNoOpRepackedContainerBytes(compSrc, UnityFsCompressionMode.Lzma));

        // 4) MetadataOnly (UnityVersion change only)
        byte[] metaText = EncodeTextAsset("MetaAsset", "unchanged body", bigEndian: false, includeLegacyPathName: false);
        File.WriteAllBytes(
            Path.Combine(baselineDir, "metadata.assets"),
            BuildSerializedFileV22WithTextAssets("2022.3.10f1", includeTypeTrees: false, (501L, metaText)));
        File.WriteAllBytes(
            Path.Combine(targetDir, "metadata.assets"),
            BuildSerializedFileV22WithTextAssets("2022.3.20f1", includeTypeTrees: false, (501L, metaText)));

        // 5) Modified + Relocated (edit earliest TextAsset to shift siblings)
        string editedSrc = Path.Combine(baselineDir, "edited.bundle");
        File.Copy(fixture56, editedSrc);
        string editEntryName;
        long editPathId;
        using (var mgr = CreateIsolatedManager(lazyLoading: false))
        {
            mgr.LoadFiles(editedSrc);
            SerializedFile sf = Assert.Single(mgr.assetsFileList);
            editEntryName = sf.fileName;
            editPathId = sf.Objects
                .OfType<TextAsset>()
                .Select(t => (Asset: t, Info: sf.ObjectInfoDic[t.m_PathID]))
                .OrderBy(static x => x.Info.byteStart)
                .First(x => sf.m_Objects.Any(o => o.m_PathID != x.Asset.m_PathID && o.byteStart > x.Info.byteStart))
                .Asset.m_PathID;
        }
        BundleTextAssetEditor.WriteRepackedCopy(
            editedSrc,
            editEntryName,
            editPathId,
            Encoding.UTF8.GetBytes(new string('M', 512)),
            Path.Combine(targetDir, "edited.bundle"),
            compression: null);

        // CLI compare --change-kind across all 6 semantic classifications
        var cliFilters = new (string CliValue, string ExpectedSemanticEnum)[]
        {
            ("modified", "Modified"),
            ("relocated", "Relocated"),
            ("repacked", "Repacked"),
            ("compression-only", "CompressionOnly"),
            ("metadata-only", "MetadataOnly"),
            ("unchanged", "Unchanged")
        };

        foreach (var (cliValue, expectedEnum) in cliFilters)
        {
            var cli = RunCli(
                "compare",
                "--baseline", baselineDir,
                "--target", targetDir,
                "--content-hashes",
                "--change-kind", cliValue,
                "--format", "json");

            Assert.Equal(CliRunner.ExitSuccess, cli.ExitCode);
            Assert.Equal(string.Empty, cli.Stderr.Trim());

            using JsonDocument doc = JsonDocument.Parse(cli.Stdout);
            JsonElement root = doc.RootElement;
            Assert.Equal("compare", root.GetProperty("command").GetString());

            JsonElement summary = root.GetProperty("summary");
            Assert.True(summary.GetProperty("modifiedCount").GetInt32() >= 1);
            Assert.True(summary.GetProperty("relocatedCount").GetInt32() >= 1);
            Assert.True(summary.GetProperty("repackedCount").GetInt32() >= 1);
            Assert.True(summary.GetProperty("compressionOnlyCount").GetInt32() >= 1);
            Assert.True(summary.GetProperty("metadataOnlyCount").GetInt32() >= 1);
            Assert.True(summary.GetProperty("unchangedCount").GetInt32() >= 1);

            JsonElement countsBySemantic = root.GetProperty("countsBySemanticChangeKind");
            Assert.True(countsBySemantic.GetProperty(expectedEnum).GetInt32() >= 1);

            JsonElement assetDiffs = root.GetProperty("assetDiffs");
            Assert.True(assetDiffs.GetArrayLength() >= 1, $"Expected >= 1 emitted assetDiff for --change-kind {cliValue}.");
            foreach (JsonElement diff in assetDiffs.EnumerateArray())
            {
                Assert.Equal(expectedEnum, diff.GetProperty("semanticChangeKind").GetString());
            }
        }

        // BuildDiffDialogViewModel semantic counters and filters
        using var vm = new BuildDiffDialogViewModel(baselineDir, targetDir);
        vm.VerifyContent = true;
        await vm.RunDiffCommand.ExecuteAsync();

        Assert.True(vm.HasReport);
        Assert.True(vm.HasSemanticBreakdown);
        Assert.True(vm.ModifiedCount >= 1);
        Assert.True(vm.RelocatedCount >= 1);
        Assert.True(vm.RepackedCount >= 1);
        Assert.True(vm.CompressionOnlyCount >= 1);
        Assert.True(vm.MetadataOnlyCount >= 1);
        Assert.True(vm.UnchangedCount >= 1);
        Assert.Contains("Relocated", vm.SemanticBreakdownText, StringComparison.Ordinal);
        Assert.Contains("CompressionOnly", vm.SemanticBreakdownText, StringComparison.Ordinal);
        Assert.Contains("MetadataOnly", vm.SemanticBreakdownText, StringComparison.Ordinal);

        var vmFilters = new (string FilterValue, int ExpectedCount, string ExpectedBadgeSubstring)[]
        {
            ("Modified", vm.ModifiedCount, "Modified"),
            ("Relocated", vm.RelocatedCount, "Relocated"),
            ("Repacked", vm.RepackedCount, "Repacked"),
            ("compression-only", vm.CompressionOnlyCount, "CompressionOnly"),
            ("metadata-only", vm.MetadataOnlyCount, "MetadataOnly"),
            ("Unchanged", vm.UnchangedCount, "Verified")
        };

        foreach (var (filterValue, expectedCount, expectedBadge) in vmFilters)
        {
            vm.SelectedChangeFilter = filterValue;
            Assert.Equal(expectedCount, vm.FilteredResults.Count);
            Assert.NotEmpty(vm.FilteredResults);
            Assert.All(vm.FilteredResults, row => Assert.Contains(expectedBadge, row.ChangeBadge, StringComparison.Ordinal));
        }

        // Files view also supports semantic file filters
        vm.ViewMode = BuildDiffViewMode.Files;
        vm.SelectedChangeFilter = "CompressionOnly";
        Assert.Single(vm.FilteredResults);
        Assert.Equal("compressed.bundle", vm.FilteredResults[0].NameOrPath);

        vm.SelectedChangeFilter = "MetadataOnly";
        Assert.Single(vm.FilteredResults);
        Assert.Equal("metadata.assets", vm.FilteredResults[0].NameOrPath);

        vm.SelectedChangeFilter = "Repacked";
        Assert.Single(vm.FilteredResults);
        Assert.Equal("repacked.bundle", vm.FilteredResults[0].NameOrPath);
    }

    // Objective 15: 11-Dimension Capability Matrix across real and synthetic containers

    [Fact]
    public void CapabilityMatrix_BuildContainerMatrix_EvaluatesAllElevenDimensionsAcrossRealAndSyntheticContainers()
    {
        using var temp = new ScopedTempDir("as-cap-matrix-");
        var reg = AssetEditCapabilityRegistry.Default;

        // 1. Real Unity 5.6 LZ4HC (UnityFS v6, fmt 17)
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(UnityFixtureCorpus.File(Fixture56Lz4), reg);
            Assert.Equal("5.6.7f1", m.UnityVersion);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, m.FormatVersion);
            Assert.Equal(ContainerStorageKind.UnityFsBundle, m.StorageKind);
            Assert.Equal("UnityFS", m.BundleSignature);
            Assert.Equal(6u, m.BundleFormatVersion);
            Assert.Equal(BuildTarget.StandaloneWindows64, m.TargetPlatform);
            Assert.True(m.IsLittleEndian);
            Assert.True(m.HasEmbeddedTypeTrees);
            Assert.Equal(ContainerCompressionKind.Lz4HC, m.SourceCompression);
            Assert.True(m.CanRepackContainer);
            Assert.False(m.IsLegacyContainer);
            Assert.Equal(5, m.SupportedOutputCompressions.Count);
            Assert.Contains(UnityFsCompressionMode.Lzma, m.SupportedOutputCompressions);
            Assert.Contains(UnityFsCompressionMode.Zstd, m.SupportedOutputCompressions);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c => Assert.True(c.CanWrite, $"{c.DisplayName}: {c.Reason}"));
        }

        // 2. Real Unity 5.6 LZMA (UnityFS v6, fmt 17)
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(UnityFixtureCorpus.File(Fixture56Lzma), reg);
            Assert.Equal("5.6.7f1", m.UnityVersion);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, m.FormatVersion);
            Assert.Equal(6u, m.BundleFormatVersion);
            Assert.Equal(ContainerCompressionKind.Lzma, m.SourceCompression);
            Assert.True(m.CanRepackContainer);
            Assert.Contains(UnityFsCompressionMode.Lzma, m.SupportedOutputCompressions);
            Assert.Contains(UnityFsCompressionMode.Lz4HC, m.SupportedOutputCompressions);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c => Assert.True(c.CanWrite, $"{c.DisplayName}: {c.Reason}"));
        }

        // 3. Real Unity 5.6 raw-notypetree (UnityFS v6, fmt 17, HasEmbeddedTypeTrees=false)
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(UnityFixtureCorpus.File(Fixture56RawNoTypeTree), reg);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, m.FormatVersion);
            Assert.Equal(ContainerCompressionKind.None, m.SourceCompression);
            Assert.False(m.HasEmbeddedTypeTrees);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(11, m.ClassCapabilities.Count);

            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("TextAsset")!.SupportLevel);
            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("Texture2D")!.SupportLevel);
            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("Transform")!.SupportLevel);

            AssetClassCapabilityEntry monoCap = m.GetCapabilityByDisplayName("MonoBehaviour")!;
            Assert.Equal(EditSupportLevel.ReadOnly, monoCap.SupportLevel);
            Assert.True(monoCap.RequiresTypeTree);
            Assert.False(monoCap.HasRequiredSchema);
            Assert.Contains("TypeTree", monoCap.Reason, StringComparison.OrdinalIgnoreCase);

            AssetClassCapabilityEntry genericCap = m.GetCapabilityByDisplayName("Generic TypeTree")!;
            Assert.Equal(EditSupportLevel.ReadOnly, genericCap.SupportLevel);
            Assert.False(genericCap.HasRequiredSchema);
        }

        // 4. Real Unity 2019.4 (UnityFS v7, fmt 21)
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(UnityFixtureCorpus.File(Fixture20194Lz4), reg);
            Assert.Equal("2019.4.41f2", m.UnityVersion);
            Assert.Equal(SerializedFileFormatVersion.StoresTypeDependencies, m.FormatVersion);
            Assert.Equal(7u, m.BundleFormatVersion);
            Assert.True(m.HasEmbeddedTypeTrees);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c => Assert.True(c.CanWrite, $"{c.DisplayName}: {c.Reason}"));
        }

        // 5. Real Unity 6000.7 (UnityFS v9, fmt 26)
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(UnityFixtureCorpus.File(Fixture60007Lz4), reg);
            Assert.Equal("6000.7.1f1", m.UnityVersion);
            Assert.Equal(SerializedFileFormatVersion.SharedTypeTreesFormat26, m.FormatVersion);
            Assert.Equal(9u, m.BundleFormatVersion);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.True(m.HasAnyWritableClass);
        }

        // 6. Synthetic UnityWeb v3 (LZMA-alone only)
        byte[] legacySf = BuildSerializedFileV17WithTextAsset(
            "5.6.7f1",
            BuildTarget.StandaloneWindows64,
            bigEndian: false,
            includeTypeTrees: true,
            pathId: 11L,
            name: "WebDoc",
            script: "legacy web payload");

        string unityWebPath = Path.Combine(temp.Root, "legacy_web_v3.unity3d");
        File.WriteAllBytes(unityWebPath, BuildLegacyBundleV3("UnityWeb", "CAB-web01", legacySf));
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(unityWebPath, reg);
            Assert.Equal(ContainerStorageKind.LegacyUnityWebOrRaw, m.StorageKind);
            Assert.True(m.IsLegacyContainer);
            Assert.Equal("UnityWeb", m.BundleSignature);
            Assert.Equal(3u, m.BundleFormatVersion);
            Assert.Equal(ContainerCompressionKind.Lzma, m.SourceCompression);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(new[] { UnityFsCompressionMode.Lzma }, m.SupportedOutputCompressions);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c => Assert.True(c.CanWrite, $"{c.DisplayName}: {c.Reason}"));
        }

        // 7. Synthetic UnityRaw v3 (None only)
        string unityRawPath = Path.Combine(temp.Root, "legacy_raw_v3.unity3d");
        File.WriteAllBytes(unityRawPath, BuildLegacyBundleV3("UnityRaw", "CAB-raw01", legacySf));
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(unityRawPath, reg);
            Assert.Equal(ContainerStorageKind.LegacyUnityWebOrRaw, m.StorageKind);
            Assert.True(m.IsLegacyContainer);
            Assert.Equal("UnityRaw", m.BundleSignature);
            Assert.Equal(3u, m.BundleFormatVersion);
            Assert.Equal(ContainerCompressionKind.None, m.SourceCompression);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(new[] { UnityFsCompressionMode.None }, m.SupportedOutputCompressions);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c => Assert.True(c.CanWrite, $"{c.DisplayName}: {c.Reason}"));
        }

        // 8. Synthetic Big-Endian legacy format 17 standalone SerializedFile
        string beLegacyPath = Path.Combine(temp.Root, "legacy_be_fmt17.assets");
        File.WriteAllBytes(
            beLegacyPath,
            BuildSerializedFileV17WithTextAsset(
                "5.6.7f1",
                BuildTarget.PS3,
                bigEndian: true,
                includeTypeTrees: true,
                pathId: 22L,
                name: "BeDoc",
                script: "big endian legacy"));
        {
            ContainerEditCapabilityMatrix m = LoadAndBuildMatrix(beLegacyPath, reg);
            Assert.Equal(ContainerStorageKind.StandaloneSerializedFile, m.StorageKind);
            Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, m.FormatVersion);
            Assert.Equal(BuildTarget.PS3, m.TargetPlatform);
            Assert.False(m.IsLittleEndian);
            Assert.True(m.HasEmbeddedTypeTrees);
            Assert.True(m.CanRepackContainer);
            Assert.Equal(new[] { UnityFsCompressionMode.None }, m.SupportedOutputCompressions);
            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("TextAsset")!.SupportLevel);
            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("Transform")!.SupportLevel);
            Assert.Equal(EditSupportLevel.Supported, m.GetCapabilityByDisplayName("MonoBehaviour")!.SupportLevel);
        }

        // 9. Synthetic LZHAM UnityFS v6 bundle -> ReadOnly with exact justification
        string lzhamPath = Path.Combine(temp.Root, "lzham_v6.bundle");
        File.WriteAllBytes(lzhamPath, BuildSyntheticLzhamUnityFsV6Bundle());
        {
            ContainerCapabilityProbeResult lzhamProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(lzhamPath);
            Assert.Equal(ContainerStorageKind.UnityFsBundle, lzhamProbe.StorageKind);
            Assert.Equal(ContainerCompressionKind.Lzham, lzhamProbe.CompressionKind);
            Assert.False(lzhamProbe.CanRepack);
            Assert.Contains("Lzham", lzhamProbe.DiagnosticReason, StringComparison.OrdinalIgnoreCase);

            ContainerEditCapabilityMatrix m = reg.BuildContainerMatrix(
                lzhamProbe,
                unityVersion: "5.6.7f1",
                formatVersion: SerializedFileFormatVersion.RefactorTypeData,
                targetPlatform: BuildTarget.StandaloneWindows64,
                isLittleEndian: true,
                hasEmbeddedTypeTrees: true);
            Assert.False(m.CanRepackContainer);
            Assert.Equal(ContainerCompressionKind.Lzham, m.SourceCompression);
            Assert.Equal(11, m.ClassCapabilities.Count);
            Assert.All(m.ClassCapabilities, c =>
            {
                Assert.Equal(EditSupportLevel.ReadOnly, c.SupportLevel);
                Assert.False(c.CanWrite);
                Assert.Contains("Lzham", c.Reason, StringComparison.OrdinalIgnoreCase);
            });
        }
    }

    // Objectives 15 & 16: CLI tx-probe (json/text) and CLI inspect

    [Fact]
    public void CliTxProbeAndInspect_EmitLegacyCapabilityMatrixCompressionsFormatVersionAndEndianness()
    {
        using var temp = new ScopedTempDir("as-cli-probe-inspect-");

        byte[] legacySf = BuildSerializedFileV17WithTextAsset(
            "5.6.7f1",
            BuildTarget.StandaloneWindows64,
            bigEndian: false,
            includeTypeTrees: true,
            pathId: 41L,
            name: "LegacyText",
            script: "probe-and-inspect");

        string unityWebPath = Path.Combine(temp.Root, "legacy_web_v3.unity3d");
        File.WriteAllBytes(unityWebPath, BuildLegacyBundleV3("UnityWeb", "CAB-cliweb", legacySf));

        string lzhamPath = Path.Combine(temp.Root, "readonly_lzham.bundle");
        File.WriteAllBytes(lzhamPath, BuildSyntheticLzhamUnityFsV6Bundle());

        string noTargetPath = Path.Combine(temp.Root, "readonly_notarget.assets");
        File.WriteAllBytes(
            noTargetPath,
            BuildSerializedFileV17WithTextAsset(
                "5.6.7f1",
                BuildTarget.NoTarget,
                bigEndian: false,
                includeTypeTrees: false,
                pathId: 51L,
                name: "EditorOnlyText",
                script: "readonly editor target"));

        string beLegacyPath = Path.Combine(temp.Root, "be_fmt17.assets");
        File.WriteAllBytes(
            beLegacyPath,
            BuildSerializedFileV17WithTextAsset(
                "5.6.7f1",
                BuildTarget.PS3,
                bigEndian: true,
                includeTypeTrees: false,
                pathId: 61L,
                name: "BeText",
                script: "big-endian inspect"));

        // 1. Direct use-case probe + tx-probe JSON on writable legacy UnityWeb v3
        ContainerCapabilityProbe directWebProbe = TransactionalEditUseCases.ProbeContainer(unityWebPath);
        Assert.True(directWebProbe.IsLegacyContainer);
        Assert.True(directWebProbe.IsWritableContainer);
        Assert.Equal(new[] { UnityFsCompressionMode.Lzma }, directWebProbe.SupportedOutputCompressions);
        Assert.Single(directWebProbe.CapabilityMatrices);

        var webJsonRun = RunCli("tx-probe", unityWebPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, webJsonRun.ExitCode);
        Assert.Equal(string.Empty, webJsonRun.Stderr.Trim());
        using (JsonDocument doc = JsonDocument.Parse(webJsonRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("tx-probe", root.GetProperty("command").GetString());
            Assert.True(root.GetProperty("isLegacyContainer").GetBoolean());
            Assert.True(root.GetProperty("isWritableContainer").GetBoolean());
            Assert.Equal("UnityWeb", root.GetProperty("bundleSignature").GetString());
            Assert.Equal(3u, root.GetProperty("bundleFormatVersion").GetUInt32());

            string[] outCompressions = root.GetProperty("supportedOutputCompressions")
                .EnumerateArray()
                .Select(static e => e.GetString()!)
                .ToArray();
            Assert.Equal(new[] { "Lzma" }, outCompressions);

            JsonElement sfEl = Assert.Single(root.GetProperty("serializedFiles").EnumerateArray());
            Assert.Equal("LittleEndian", sfEl.GetProperty("endianness").GetString());
            Assert.Equal(17u, sfEl.GetProperty("formatVersion").GetUInt32());
            JsonElement classCaps = sfEl.GetProperty("classCapabilities");
            Assert.Equal(11, classCaps.GetArrayLength());
            foreach (JsonElement cap in classCaps.EnumerateArray())
            {
                Assert.False(string.IsNullOrWhiteSpace(cap.GetProperty("className").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(cap.GetProperty("reason").GetString()));
            }
        }

        // 2. tx-probe text on writable legacy UnityWeb v3
        var webTextRun = RunCli("tx-probe", unityWebPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, webTextRun.ExitCode);
        Assert.Contains("UnityWeb", webTextRun.Stdout, StringComparison.Ordinal);
        Assert.Contains("Lzma", webTextRun.Stdout, StringComparison.Ordinal);

        // 3. tx-probe JSON & text on ReadOnly LZHAM container
        var lzhamJsonRun = RunCli("tx-probe", lzhamPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, lzhamJsonRun.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(lzhamJsonRun.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.False(root.GetProperty("isWritableContainer").GetBoolean());
            Assert.False(root.GetProperty("canNoOpRepack").GetBoolean());
            Assert.Equal("Lzham", root.GetProperty("compressionKind").GetString());
            Assert.Contains("Lzham", root.GetProperty("diagnosticReason").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        var lzhamTextRun = RunCli("tx-probe", lzhamPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, lzhamTextRun.ExitCode);
        Assert.Contains("Lzham", lzhamTextRun.Stdout, StringComparison.OrdinalIgnoreCase);

        // 4. tx-probe JSON on ReadOnly NoTarget SerializedFile (every classCapabilities[] entry is ReadOnly with technical reason)
        var noTargetJsonRun = RunCli("tx-probe", noTargetPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, noTargetJsonRun.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(noTargetJsonRun.Stdout))
        {
            JsonElement sfEl = Assert.Single(doc.RootElement.GetProperty("serializedFiles").EnumerateArray());
            JsonElement classCaps = sfEl.GetProperty("classCapabilities");
            Assert.Equal(11, classCaps.GetArrayLength());
            foreach (JsonElement cap in classCaps.EnumerateArray())
            {
                Assert.Equal("ReadOnly", cap.GetProperty("supportLevel").GetString());
                Assert.Contains("NoTarget", cap.GetProperty("reason").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 5. CLI inspect JSON & text on real Unity 5.6 bundle + synthetic BE legacy fmt 17
        string real56Path = UnityFixtureCorpus.File(Fixture56Lz4);
        long real56TextPathId;
        using (var mgr = CreateIsolatedManager(lazyLoading: false))
        {
            mgr.LoadFiles(real56Path);
            real56TextPathId = Assert.Single(mgr.assetsFileList).Objects.OfType<TextAsset>().First().m_PathID;
        }

        var inspect56Json = RunCli("inspect", real56Path, "--path-id", real56TextPathId.ToString(CultureInfo.InvariantCulture), "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, inspect56Json.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(inspect56Json.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal(17u, root.GetProperty("serializedFormatVersion").GetUInt32());
            Assert.Equal("LittleEndian", root.GetProperty("endianness").GetString());
            JsonElement editCap = root.GetProperty("editCapability");
            Assert.Equal("Supported", editCap.GetProperty("supportLevel").GetString());
            Assert.True(editCap.GetProperty("canWrite").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(editCap.GetProperty("reason").GetString()));
        }

        var inspectBeJson = RunCli("inspect", beLegacyPath, "--path-id", "61", "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, inspectBeJson.ExitCode);
        using (JsonDocument doc = JsonDocument.Parse(inspectBeJson.Stdout))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal(17u, root.GetProperty("serializedFormatVersion").GetUInt32());
            Assert.Equal("BigEndian", root.GetProperty("endianness").GetString());
            JsonElement editCap = root.GetProperty("editCapability");
            Assert.Equal("Supported", editCap.GetProperty("supportLevel").GetString());
            Assert.True(editCap.GetProperty("canWrite").GetBoolean());
        }

        var inspectBeText = RunCli("inspect", beLegacyPath, "--path-id", "61", "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, inspectBeText.ExitCode);
        Assert.Contains("FormatVer:    17", inspectBeText.Stdout, StringComparison.Ordinal);
        Assert.Contains("Endianness:   BigEndian", inspectBeText.Stdout, StringComparison.Ordinal);
        Assert.Contains("EditSupport:  Supported", inspectBeText.Stdout, StringComparison.Ordinal);
    }

    // Objective 16: Workbench, ModdingHub, and StructuredInspectorService integration

    [Fact]
    public void WorkbenchModdingHubAndStructuredInspector_ExposeCapabilityMatrixCompressionGuardAndJsonExport()
    {
        using var temp = new ScopedTempDir("as-ui-cap-");
        string journalDir = temp.CreateSubDir("journals");

        string real56Copy = Path.Combine(temp.Root, "fixture_56.bundle");
        File.Copy(UnityFixtureCorpus.File(Fixture56Lz4), real56Copy);

        byte[] legacySf = BuildSerializedFileV17WithTextAsset(
            "5.6.7f1",
            BuildTarget.StandaloneWindows64,
            bigEndian: false,
            includeTypeTrees: true,
            pathId: 71L,
            name: "WebUiDoc",
            script: "workbench legacy web");
        string unityWebPath = Path.Combine(temp.Root, "legacy_web_v3.unity3d");
        File.WriteAllBytes(unityWebPath, BuildLegacyBundleV3("UnityWeb", "CAB-uiweb", legacySf));

        string lzhamPath = Path.Combine(temp.Root, "readonly_lzham.bundle");
        File.WriteAllBytes(lzhamPath, BuildSyntheticLzhamUnityFsV6Bundle());

        // 1. StructuredEditWorkbenchViewModel: UnityFS 5.6, Legacy UnityWeb v3, and ReadOnly LZHAM
        using (var wb = new StructuredEditWorkbenchViewModel(initialContainerFilePath: real56Copy, journalDirectoryPath: journalDir))
        {
            Assert.True(wb.ProbeContainer());
            Assert.True(wb.IsEditable);
            Assert.True(wb.ExecuteNoOpRepackCommand.CanExecute());
            Assert.Single(wb.CapabilityMatrices);
            Assert.True(wb.CapabilityMatrices[0].CanRepackContainer);
            Assert.Equal(11, wb.ClassCapabilities.Count);
            Assert.All(wb.ClassCapabilities, row => Assert.IsType<CapabilityMatrixRowViewModel>(row));
            Assert.Equal(6, wb.CompressionOptions.Count);

            wb.SelectedCompression = BundleRepackCompressionChoice.Lzma;
            Assert.True(wb.IsSelectedCompressionSupported);
            Assert.False(wb.HasCompressionWarning);

            wb.SelectedCompression = BundleRepackCompressionChoice.Zstd;
            Assert.True(wb.IsSelectedCompressionSupported);
            Assert.False(wb.HasCompressionWarning);
        }

        using (var wbLegacy = new StructuredEditWorkbenchViewModel(initialContainerFilePath: unityWebPath, journalDirectoryPath: journalDir))
        {
            Assert.True(wbLegacy.ProbeContainer());
            Assert.True(wbLegacy.IsEditable);
            Assert.True(wbLegacy.ExecuteNoOpRepackCommand.CanExecute());
            Assert.Equal(new[] { UnityFsCompressionMode.Lzma }, wbLegacy.SupportedOutputCompressions);
            Assert.Equal(11, wbLegacy.ClassCapabilities.Count);

            wbLegacy.SelectedCompression = BundleRepackCompressionChoice.Lzma;
            Assert.True(wbLegacy.IsSelectedCompressionSupported);
            Assert.False(wbLegacy.HasCompressionWarning);

            wbLegacy.SelectedCompression = BundleRepackCompressionChoice.Zstd;
            Assert.False(wbLegacy.IsSelectedCompressionSupported);
            Assert.True(wbLegacy.HasCompressionWarning);
            Assert.Contains("Zstd", wbLegacy.CompressionCompatibilityMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Lzma", wbLegacy.CompressionCompatibilityMessage, StringComparison.OrdinalIgnoreCase);
        }

        using (var wbLzham = new StructuredEditWorkbenchViewModel(initialContainerFilePath: lzhamPath, journalDirectoryPath: journalDir))
        {
            wbLzham.ProbeContainer();
            Assert.False(wbLzham.IsEditable);
            Assert.False(wbLzham.ExecuteNoOpRepackCommand.CanExecute());
            Assert.Equal(11, wbLzham.ClassCapabilities.Count);
            Assert.All(wbLzham.ClassCapabilities, row => Assert.False(row.CanWrite));
        }

        // 2. ModdingHubViewModel: compression indices 0..2 backward compatibility, LZMA/Zstd/Preserve options, and PrecheckBatchQueueCapabilities
        var historyStore = new ModHistoryStore(Path.Combine(temp.Root, "mod_history.json"));
        var batchQueue = new ModBatchQueueService();
        using (var hub = new ModdingHubViewModel(historyStore, currentProjectRoot: temp.Root, defaultBackupDirectory: temp.CreateSubDir("backups"), batchQueue: batchQueue))
        {
            Assert.Equal(6, hub.CompressionModeOptions.Count);
            Assert.Contains("LZMA", hub.CompressionModeOptions[3], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Zstd", hub.CompressionModeOptions[4], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Preserve", hub.CompressionModeOptions[5], StringComparison.OrdinalIgnoreCase);

            // Backward-compatible indices 0..2
            hub.SelectedCompressionModeIndex = 0;
            Assert.Equal(UnityFsCompressionMode.Lz4HC, hub.SelectedCompressionMode);
            Assert.Equal(UnityFsCompressionMode.Lz4HC, hub.SelectedCompressionOverride);

            hub.SelectedCompressionModeIndex = 1;
            Assert.Equal(UnityFsCompressionMode.Lz4, hub.SelectedCompressionMode);
            Assert.Equal(UnityFsCompressionMode.Lz4, hub.SelectedCompressionOverride);

            hub.SelectedCompressionModeIndex = 2;
            Assert.Equal(UnityFsCompressionMode.None, hub.SelectedCompressionMode);
            Assert.Equal(UnityFsCompressionMode.None, hub.SelectedCompressionOverride);

            // New indices 3..5
            hub.SelectedCompressionModeIndex = 3;
            Assert.Equal(UnityFsCompressionMode.Lzma, hub.SelectedCompressionMode);
            Assert.Equal(UnityFsCompressionMode.Lzma, hub.SelectedCompressionOverride);

            hub.SelectedCompressionModeIndex = 4;
            Assert.Equal(UnityFsCompressionMode.Zstd, hub.SelectedCompressionMode);
            Assert.Equal(UnityFsCompressionMode.Zstd, hub.SelectedCompressionOverride);

            hub.SelectedCompressionModeIndex = 5;
            Assert.Null(hub.SelectedCompressionOverride);

            // PrecheckBatchQueueCapabilities on UnityWeb v3
            batchQueue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: unityWebPath,
                serializedEntryName: "CAB-uiweb",
                assetType: "TextAsset",
                assetName: "WebUiDoc",
                pathId: 71L,
                summary: "Replace legacy web text",
                operation: new BatchTextAssetEdit("CAB-uiweb", 71L, Encoding.UTF8.GetBytes("updated"))));

            IReadOnlyList<string> lz4hcIssues = hub.PrecheckBatchQueueCapabilities(UnityFsCompressionMode.Lz4HC);
            Assert.Single(lz4hcIssues);
            Assert.Contains("Lz4HC", lz4hcIssues[0], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Lzma", lz4hcIssues[0], StringComparison.OrdinalIgnoreCase);

            Assert.Empty(hub.PrecheckBatchQueueCapabilities(UnityFsCompressionMode.Lzma));
            Assert.Empty(hub.PrecheckBatchQueueCapabilities(null));

            // PrecheckBatchQueueCapabilities on ReadOnly LZHAM bundle
            batchQueue.Clear();
            batchQueue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: lzhamPath,
                serializedEntryName: "CAB-lzham",
                assetType: "TextAsset",
                assetName: "Blocked",
                pathId: 1L,
                summary: "Should fail precheck",
                operation: new BatchTextAssetEdit("CAB-lzham", 1L, Encoding.UTF8.GetBytes("blocked"))));

            IReadOnlyList<string> lzhamIssues = hub.PrecheckBatchQueueCapabilities(null);
            Assert.Single(lzhamIssues);
            Assert.Contains("ReadOnly", lzhamIssues[0], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Lzham", lzhamIssues[0], StringComparison.OrdinalIgnoreCase);
        }

        // 3. StructuredInspectorService: CapabilityMatrix + JSON export
        using (var am = CreateIsolatedManager(lazyLoading: false))
        {
            am.LoadFiles(unityWebPath);
            SerializedFile sf = Assert.Single(am.assetsFileList);
            TextAsset ta = Assert.Single(sf.Objects.OfType<TextAsset>());

            StructuredInspectorDocument inspectorDoc = StructuredInspectorService.Build(ta);
            Assert.NotNull(inspectorDoc.CapabilityMatrix);
            Assert.Equal(EditSupportLevel.Supported, inspectorDoc.EditSupportLevel);
            Assert.Equal("UnityWeb", inspectorDoc.ContainerSignature);
            Assert.Equal(ContainerStorageKind.LegacyUnityWebOrRaw, inspectorDoc.ContainerStorageKind);
            Assert.Equal(new[] { UnityFsCompressionMode.Lzma }, inspectorDoc.SupportedOutputCompressions);
            Assert.Equal(11, inspectorDoc.ClassCapabilities.Count);
            Assert.False(string.IsNullOrWhiteSpace(inspectorDoc.EditCapabilitiesOverview));

            string json = StructuredInspectorService.ExportJson(inspectorDoc);
            using JsonDocument parsed = JsonDocument.Parse(json);
            JsonElement root = parsed.RootElement;
            Assert.Equal("Supported", root.GetProperty("editSupportLevel").GetString());
            Assert.Equal("UnityWeb", root.GetProperty("containerSignature").GetString());
            Assert.Equal("LegacyUnityWebOrRaw", root.GetProperty("containerStorageKind").GetString());

            string[] jsonCompressions = root.GetProperty("supportedOutputCompressions")
                .EnumerateArray()
                .Select(static e => e.GetString()!)
                .ToArray();
            Assert.Equal(new[] { "Lzma" }, jsonCompressions);

            JsonElement jsonCaps = root.GetProperty("classCapabilities");
            Assert.Equal(11, jsonCaps.GetArrayLength());
            foreach (JsonElement cap in jsonCaps.EnumerateArray())
            {
                Assert.False(string.IsNullOrWhiteSpace(cap.GetProperty("className").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(cap.GetProperty("supportLevel").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(cap.GetProperty("reason").GetString()));
            }
        }
    }

    // Shared helpers

    private static AssetsManager CreateIsolatedManager(bool lazyLoading) => new()
    {
        LazyLoading = lazyLoading,
        AutoLoadCatalogDependencies = false,
        AutoLoadExternalDependencies = false
    };

    private static ContainerEditCapabilityMatrix LoadAndBuildMatrix(string filePath, AssetEditCapabilityRegistry registry)
    {
        using var am = CreateIsolatedManager(lazyLoading: true);
        am.LoadFiles(filePath);
        SerializedFile sf = Assert.Single(am.assetsFileList);
        ContainerCapabilityProbeResult probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(filePath);
        return registry.BuildContainerMatrix(sf, probe);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode = CliRunner.Run(args, stdout, stderr, CancellationToken.None);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string CopyStandaloneWithSidecars(string relativeAssetsPath, string destDir)
    {
        string sourceAssets = UnityFixtureCorpus.File(relativeAssetsPath);
        string sourceDir = Path.GetDirectoryName(sourceAssets)!;
        string baseName = Path.GetFileName(sourceAssets);
        string destAssets = Path.Combine(destDir, baseName);
        File.Copy(sourceAssets, destAssets);

        string resS = Path.Combine(sourceDir, baseName + ".resS");
        if (File.Exists(resS))
        {
            File.Copy(resS, Path.Combine(destDir, baseName + ".resS"));
        }

        string resourceName = Path.GetFileNameWithoutExtension(baseName) + ".resource";
        string resourcePath = Path.Combine(sourceDir, resourceName);
        if (File.Exists(resourcePath))
        {
            File.Copy(resourcePath, Path.Combine(destDir, resourceName));
        }

        return destAssets;
    }

    private static void RepackSameCodecWithDifferentChunkSize(string sourceBundlePath, string outputBundlePath, int chunkSize)
    {
        UnityFsCompressionMode sourceCompression;
        using (var fr = new FileReader(sourceBundlePath))
        using (var probeBundle = new BundleFile(fr))
        {
            sourceCompression = BundleRepackDispatcher.ResolveDefaultCompression(probeBundle);
        }

        UnityFsBundleRepacker.RepackBundleStreaming(
            sourceBundlePath,
            outputBundlePath,
            bundle =>
            {
                BundleFile.Node node = bundle.DirectoryNodes[0];
                byte[] copy = new byte[checked((int)node.size)];
                bundle.BlocksStream!.Position = node.offset;
                bundle.BlocksStream.ReadExactly(copy);
                return new[] { UnityFsStreamEntryMutation.FromBytes(node.path, copy) };
            },
            compression: sourceCompression,
            chunkSize: chunkSize);
    }

    private static byte[] EncodeTextAsset(string name, string script, bool bigEndian, bool includeLegacyPathName)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name, bigEndian);
        WriteAlignedString(ms, script, bigEndian);
        if (includeLegacyPathName)
        {
            WriteAlignedString(ms, string.Empty, bigEndian);
        }
        return ms.ToArray();
    }

    private static byte[] BuildSerializedFileV22WithTextAssets(
        string unityVersion,
        bool includeTypeTrees,
        params (long PathId, byte[] Data)[] objects)
    {
        const int headerSize = 48;
        using var ms = new MemoryStream();
        ms.Write(new byte[headerSize]);
        WriteNullTerminatedAscii(ms, unityVersion);
        WriteInt32(ms, (int)BuildTarget.StandaloneWindows64, bigEndian: false);
        ms.WriteByte(includeTypeTrees ? (byte)1 : (byte)0);
        WriteInt32(ms, 1, bigEndian: false);
        WriteInt32(ms, (int)ClassIDType.TextAsset, bigEndian: false);
        ms.WriteByte(0); // m_IsStrippedType
        WriteInt16(ms, -1, bigEndian: false); // m_ScriptTypeIndex
        ms.Write(new byte[16]); // m_OldTypeHash
        if (includeTypeTrees)
        {
            WriteTextAssetTypeTreeBlob(ms, includeRefTypeHash: true, bigEndian: false, includePathName: false);
            WriteInt32(ms, 0, bigEndian: false); // m_TypeDependencies
        }

        WriteInt32(ms, objects.Length, bigEndian: false);
        long relOffset = 0;
        foreach (var (pathId, data) in objects)
        {
            Align4(ms);
            WriteInt64(ms, pathId, bigEndian: false);
            WriteInt64(ms, relOffset, bigEndian: false);
            WriteUInt32(ms, (uint)data.Length, bigEndian: false);
            WriteInt32(ms, 0, bigEndian: false);
            relOffset += (data.Length + 7) & ~7;
        }

        WriteInt32(ms, 0, bigEndian: false); // scriptTypes
        WriteInt32(ms, 0, bigEndian: false); // externals
        WriteInt32(ms, 0, bigEndian: false); // refTypes
        ms.WriteByte(0); // userInformation

        uint metadataSize = (uint)(ms.Position - headerSize);
        Align16(ms);
        long dataOffset = ms.Position;
        foreach (var (_, data) in objects)
        {
            ms.Write(data);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                ms.WriteByte(0);
            }
        }

        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20, 4), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(24, 8), result.Length);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(32, 8), dataOffset);
        return result;
    }

    private static byte[] BuildSerializedFileV17WithTextAsset(
        string unityVersion,
        BuildTarget platform,
        bool bigEndian,
        bool includeTypeTrees,
        long pathId,
        string name,
        string script)
    {
        const int headerSize = 20;
        byte[] rawText = EncodeTextAsset(name, script, bigEndian, includeLegacyPathName: true);
        byte[] objData;
        if (platform == BuildTarget.NoTarget)
        {
            objData = new byte[28 + rawText.Length];
            Buffer.BlockCopy(rawText, 0, objData, 28, rawText.Length);
        }
        else
        {
            objData = rawText;
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[headerSize]);
        WriteNullTerminatedAscii(ms, unityVersion);
        WriteInt32(ms, (int)platform, bigEndian);
        ms.WriteByte(includeTypeTrees ? (byte)1 : (byte)0);
        WriteInt32(ms, 1, bigEndian);
        WriteInt32(ms, (int)ClassIDType.TextAsset, bigEndian);
        ms.WriteByte(0); // m_IsStrippedType
        WriteInt16(ms, -1, bigEndian); // m_ScriptTypeIndex
        ms.Write(new byte[16]); // m_OldTypeHash
        if (includeTypeTrees)
        {
            WriteTextAssetTypeTreeBlob(ms, includeRefTypeHash: false, bigEndian, includePathName: true);
        }

        WriteInt32(ms, 1, bigEndian); // objectCount
        Align4(ms);
        WriteInt64(ms, pathId, bigEndian);
        WriteUInt32(ms, 0u, bigEndian);
        WriteUInt32(ms, (uint)objData.Length, bigEndian);
        WriteInt32(ms, 0, bigEndian); // type index

        WriteInt32(ms, 0, bigEndian); // scriptTypes
        WriteInt32(ms, 0, bigEndian); // externals
        ms.WriteByte(0); // userInformation

        uint metadataSize = (uint)(ms.Position - headerSize);
        Align16(ms);
        uint dataOffset = (uint)ms.Position;
        ms.Write(objData);

        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), metadataSize);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), (uint)result.Length);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), 17u);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12, 4), dataOffset);
        result[16] = bigEndian ? (byte)1 : (byte)0;
        return result;
    }

    private static void WriteTextAssetTypeTreeBlob(Stream s, bool includeRefTypeHash, bool bigEndian, bool includePathName)
    {
        var strings = new List<string>();
        var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint OffsetOf(string text)
        {
            if (!offsets.TryGetValue(text, out uint offset))
            {
                offset = (uint)strings.Sum(static item => item.Length + 1);
                offsets[text] = offset;
                strings.Add(text);
            }
            return offset;
        }

        var nodes = new List<(int Level, string Type, string Name, int Size, byte Flags, int Meta)>
        {
            (0, "TextAsset", "Base", -1, 0, 0x8000),
            (1, "string", "m_Name", -1, 0, 0x8000),
            (2, "Array", "Array", -1, 1, 0x4000),
            (3, "int", "size", 4, 0, 0),
            (3, "char", "data", 1, 0, 0),
            (1, "string", "m_Script", -1, 0, 0x8000),
            (2, "Array", "Array", -1, 1, 0x4000),
            (3, "int", "size", 4, 0, 0),
            (3, "char", "data", 1, 0, 0)
        };
        if (includePathName)
        {
            nodes.Add((1, "string", "m_PathName", -1, 0, 0x8000));
            nodes.Add((2, "Array", "Array", -1, 1, 0x4000));
            nodes.Add((3, "int", "size", 4, 0, 0));
            nodes.Add((3, "char", "data", 1, 0, 0));
        }

        using var nodeMs = new MemoryStream();
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            WriteUInt16(nodeMs, 1, bigEndian);
            nodeMs.WriteByte((byte)n.Level);
            nodeMs.WriteByte(n.Flags);
            WriteUInt32(nodeMs, OffsetOf(n.Type), bigEndian);
            WriteUInt32(nodeMs, OffsetOf(n.Name), bigEndian);
            WriteInt32(nodeMs, n.Size, bigEndian);
            WriteInt32(nodeMs, i, bigEndian);
            WriteInt32(nodeMs, n.Meta, bigEndian);
            if (includeRefTypeHash)
            {
                WriteInt64(nodeMs, 0L, bigEndian);
            }
        }

        byte[] stringBuf = Encoding.ASCII.GetBytes(string.Concat(strings.Select(static x => x + "\0")));
        WriteInt32(s, nodes.Count, bigEndian);
        WriteInt32(s, stringBuf.Length, bigEndian);
        s.Write(nodeMs.ToArray());
        s.Write(stringBuf);
    }

    private static byte[] BuildUncompressedUnityFsBundle(uint bundleVersion, string unityRevision, string entryPath, byte[] entryPayload)
    {
        using var biMs = new MemoryStream();
        biMs.Write(new byte[16]); // UncompressedDataHash
        WriteInt32(biMs, 1, bigEndian: true); // block count
        WriteUInt32(biMs, (uint)entryPayload.Length, bigEndian: true);
        WriteUInt32(biMs, (uint)entryPayload.Length, bigEndian: true);
        WriteUInt16(biMs, (ushort)CompressionType.None, bigEndian: true);
        WriteInt32(biMs, 1, bigEndian: true); // directory count
        WriteInt64(biMs, 0L, bigEndian: true);
        WriteInt64(biMs, entryPayload.Length, bigEndian: true);
        WriteUInt32(biMs, 4u, bigEndian: true);
        WriteNullTerminatedAscii(biMs, entryPath);
        byte[] blocksInfo = biMs.ToArray();

        using var ms = new MemoryStream();
        WriteNullTerminatedAscii(ms, "UnityFS");
        WriteUInt32(ms, bundleVersion, bigEndian: true);
        WriteNullTerminatedAscii(ms, "5.x.x");
        WriteNullTerminatedAscii(ms, unityRevision);
        long sizePos = ms.Position;
        WriteInt64(ms, 0L, bigEndian: true);
        WriteUInt32(ms, (uint)blocksInfo.Length, bigEndian: true);
        WriteUInt32(ms, (uint)blocksInfo.Length, bigEndian: true);
        ArchiveFlags flags = ArchiveFlags.BlocksAndDirectoryInfoCombined;
        if (bundleVersion >= 7)
        {
            flags |= ArchiveFlags.BlockInfoNeedPaddingAtStart;
        }
        WriteUInt32(ms, (uint)flags, bigEndian: true);
        if (bundleVersion >= 7)
        {
            Align16(ms);
        }
        ms.Write(blocksInfo);
        if (bundleVersion >= 7)
        {
            Align16(ms);
        }
        ms.Write(entryPayload);

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan((int)sizePos, 8), bytes.Length);
        return bytes;
    }

    private static byte[] BuildLegacyBundleV3(string signature, string entryPath, byte[] entryPayload)
    {
        int dirTableLen = 4 + Encoding.UTF8.GetByteCount(entryPath) + 1 + 8;
        int firstEntryOffset = (dirTableLen + 3) & ~3;

        using var payloadMs = new MemoryStream();
        WriteInt32(payloadMs, 1, bigEndian: true);
        WriteNullTerminatedAscii(payloadMs, entryPath);
        WriteUInt32(payloadMs, (uint)firstEntryOffset, bigEndian: true);
        WriteUInt32(payloadMs, (uint)entryPayload.Length, bigEndian: true);
        while (payloadMs.Position < firstEntryOffset)
        {
            payloadMs.WriteByte(0);
        }
        payloadMs.Write(entryPayload);
        byte[] uncompressedPayload = payloadMs.ToArray();

        byte[] storedPayload;
        if (string.Equals(signature, "UnityWeb", StringComparison.Ordinal))
        {
            using var inMs = new MemoryStream(uncompressedPayload, writable: false);
            using var outMs = new MemoryStream();
            SevenZipHelper.StreamCompressAlone(inMs, outMs, uncompressedPayload.Length);
            storedPayload = outMs.ToArray();
        }
        else
        {
            storedPayload = uncompressedPayload;
        }

        using var ms = new MemoryStream();
        WriteNullTerminatedAscii(ms, signature);
        WriteUInt32(ms, 3u, bigEndian: true);
        WriteNullTerminatedAscii(ms, "3.x.x");
        WriteNullTerminatedAscii(ms, "5.6.7f1");
        long minStreamedPos = ms.Position;
        WriteUInt32(ms, 0u, bigEndian: true); // minimumStreamedBytes
        long headerSizePos = ms.Position;
        WriteUInt32(ms, 0u, bigEndian: true); // headerSize
        WriteUInt32(ms, 1u, bigEndian: true); // numberOfLevelsToDownloadBeforeStreaming
        WriteInt32(ms, 1, bigEndian: true);   // levelCount
        WriteUInt32(ms, (uint)storedPayload.Length, bigEndian: true);
        WriteUInt32(ms, (uint)uncompressedPayload.Length, bigEndian: true);
        long completeSizePos = ms.Position;
        WriteUInt32(ms, 0u, bigEndian: true); // completeFileSize
        WriteUInt32(ms, (uint)firstEntryOffset, bigEndian: true); // fileInfoHeaderSize
        uint headerSize = (uint)ms.Position;
        ms.Write(storedPayload);

        byte[] bytes = ms.ToArray();
        uint completeSize = (uint)bytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)minStreamedPos, 4), completeSize);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)headerSizePos, 4), headerSize);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)completeSizePos, 4), completeSize);
        return bytes;
    }

    private static byte[] BuildSyntheticLzhamUnityFsV6Bundle()
    {
        byte[] dummyBody = new byte[32];
        for (int i = 0; i < dummyBody.Length; i++)
        {
            dummyBody[i] = (byte)(0xA0 + (i & 0x0F));
        }

        using var ms = new MemoryStream();
        WriteNullTerminatedAscii(ms, "UnityFS");
        WriteUInt32(ms, 6u, bigEndian: true);
        WriteNullTerminatedAscii(ms, "5.x.x");
        WriteNullTerminatedAscii(ms, "5.6.7f1");
        long sizePos = ms.Position;
        WriteInt64(ms, 0L, bigEndian: true);
        WriteUInt32(ms, (uint)dummyBody.Length, bigEndian: true);
        WriteUInt32(ms, 64u, bigEndian: true);
        WriteUInt32(ms, (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lzham), bigEndian: true);
        ms.Write(dummyBody);

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan((int)sizePos, 8), bytes.Length);
        return bytes;
    }

    private static void WriteNullTerminatedAscii(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        s.Write(bytes);
        s.WriteByte(0);
    }

    private static void WriteAlignedString(Stream s, string value, bool bigEndian)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(s, bytes.Length, bigEndian);
        s.Write(bytes);
        Align4(s);
    }

    private static void WriteInt16(Stream s, short value, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(b, value);
        else BinaryPrimitives.WriteInt16LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteUInt16(Stream s, ushort value, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[2];
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, value);
        else BinaryPrimitives.WriteUInt16LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteInt32(Stream s, int value, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(b, value);
        else BinaryPrimitives.WriteInt32LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteUInt32(Stream s, uint value, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, value);
        else BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteInt64(Stream s, long value, bool bigEndian)
    {
        Span<byte> b = stackalloc byte[8];
        if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(b, value);
        else BinaryPrimitives.WriteInt64LittleEndian(b, value);
        s.Write(b);
    }

    private static void Align4(Stream s)
    {
        while (s.Position % 4 != 0)
        {
            s.WriteByte(0);
        }
    }

    private static void Align16(Stream s)
    {
        while (s.Position % 16 != 0)
        {
            s.WriteByte(0);
        }
    }

    private sealed class ScopedTempDir : IDisposable
    {
        public ScopedTempDir(string prefix)
        {
            Root = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public string Root { get; }

        public string CreateSubDir(string name)
        {
            string path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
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
