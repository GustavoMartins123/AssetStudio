#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ModPatchPackageTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60003TextAssetPathId = 2639920777864570373L;

    [Fact]
    public void EndToEnd_RealUnityFsBundleAndAddressablesCatalog_PackValidateApplyVerifyAndRestore()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-e2e-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "SampleGame");
            string aaDir = Path.Combine(gameRoot, "SampleGame_Data", "StreamingAssets", "aa");
            string bundleDir = Path.Combine(aaDir, "StandaloneWindows64");
            Directory.CreateDirectory(bundleDir);

            string origFixtureSource = UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");
            string gameBundlePath = Path.Combine(bundleDir, "fixture");
            File.Copy(origFixtureSource, gameBundlePath);

            uint origBundleCrc = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(gameBundlePath);
            long origBundleSize = new FileInfo(gameBundlePath).Length;
            byte[] originalTextBytes = ReadTextAssetBytes(gameBundlePath, Fixture60003TextAssetPathId);
            Assert.NotEmpty(originalTextBytes);

            string gameCatalogPath = Path.Combine(aaDir, "catalog.json");
            File.WriteAllText(
                gameCatalogPath,
                BuildCatalogJson(
                    ("fixture", "cab_fixture", origBundleCrc, origBundleSize),
                    ("sibling.bundle", "cab_sibling", 424242u, 1024L)),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // Capture complete pre-mod snapshot of the game directory
            Dictionary<string, string> preModSnapshot = SnapshotDirectorySha256(gameRoot);

            // Stage real UnityFS TextAsset edit + Addressables catalog CRC/size update + added file
            string stagingDir = Path.Combine(temp.FullName, "staging");
            Directory.CreateDirectory(stagingDir);
            string stagedBundlePath = Path.Combine(stagingDir, "fixture");
            string stagedCatalogPath = Path.Combine(stagingDir, "catalog.json");
            string stagedAddedFilePath = Path.Combine(stagingDir, "mod-notes.txt");

            byte[] moddedTextBytes = Encoding.UTF8.GetBytes("Non-destructive UnityFS mod patch payload v1.0 " + new string('M', 256));
            var repackResult = BundleTextAssetEditor.WriteRepackedCopy(
                gameBundlePath,
                Fixture60003Entry,
                Fixture60003TextAssetPathId,
                moddedTextBytes,
                stagedBundlePath,
                UnityFsCompressionMode.Lz4HC);
            Assert.NotEqual(origBundleCrc, repackResult.UncompressedPayloadCrc32);

            var catalogUpdate = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                gameCatalogPath,
                stagedBundlePath,
                stagedCatalogPath);
            Assert.Equal(1, catalogUpdate.UpdatedEntryCount);
            Assert.Equal(repackResult.UncompressedPayloadCrc32, catalogUpdate.NewCrc32);

            File.WriteAllText(stagedAddedFilePath, "Added sidecar note for end-to-end test.\n", new UTF8Encoding(false));

            // 1. Pack into self-contained .asmod ZIP archive and verify original game folder is untouched
            string packagePath = Path.Combine(temp.FullName, "text-overhaul.asmod");
            var metadata = new ModPatchMetadata(
                Id: "sample.text-overhaul",
                Name: "Sample Text Overhaul",
                Version: "1.0.0",
                Author: "TestAuthor",
                Description: "Updates TextAsset inside UnityFS bundle and refreshes Addressables catalog.");

            var stagedFiles = new[]
            {
                new ModPatchStagedFile(
                    RelativePath: "SampleGame_Data/StreamingAssets/aa/StandaloneWindows64/fixture",
                    PatchedSourceFilePath: stagedBundlePath,
                    AssetSummary: $"TextAsset PathID={Fixture60003TextAssetPathId}",
                    IsCatalogUpdate: false),
                new ModPatchStagedFile(
                    RelativePath: "SampleGame_Data/StreamingAssets/aa/catalog.json",
                    PatchedSourceFilePath: stagedCatalogPath,
                    AssetSummary: "Addressables catalog CRC32/size update",
                    IsCatalogUpdate: true),
                new ModPatchStagedFile(
                    RelativePath: "Mods/text-overhaul/notes.txt",
                    PatchedSourceFilePath: stagedAddedFilePath,
                    AssetSummary: "Added readme",
                    IsCatalogUpdate: false)
            };

            ModPatchManifest createdManifest = ModPatchPackage.CreatePackage(gameRoot, stagedFiles, metadata, packagePath, asZipArchive: true);
            Assert.True(File.Exists(packagePath));
            Assert.Equal(ModPatchPackage.CurrentSchemaVersion, createdManifest.SchemaVersion);
            Assert.Equal("SampleGame", createdManifest.TargetRootName);
            Assert.Equal(3, createdManifest.Entries.Count);

            // Original game folder must remain byte-for-byte untouched after CreatePackage
            Assert.Equal(preModSnapshot, SnapshotDirectorySha256(gameRoot));

            // Refuses to overwrite an existing output package
            Assert.Throws<IOException>(() => ModPatchPackage.CreatePackage(gameRoot, stagedFiles, metadata, packagePath, asZipArchive: true));

            // ReadManifest round-trip verification
            ModPatchManifest readBack = ModPatchPackage.ReadManifest(packagePath);
            Assert.Equal(createdManifest.Id, readBack.Id);
            Assert.Equal(createdManifest.Entries.Count, readBack.Entries.Count);
            var catalogEntry = readBack.Entries.Single(e => e.IsCatalogUpdate);
            Assert.Equal(ModPatchFileOperation.Override, catalogEntry.Operation);
            Assert.NotNull(catalogEntry.OriginalSha256);
            var addedEntry = readBack.Entries.Single(e => e.Operation == ModPatchFileOperation.Add);
            Assert.Null(addedEntry.OriginalSha256);
            Assert.Null(addedEntry.OriginalSize);

            // 2. ValidateCompatibility reports IsCompatible == true and all Match
            ModCompatibilityReport preReport = ModPatchManager.ValidateCompatibility(packagePath, gameRoot);
            Assert.True(preReport.IsCompatible);
            Assert.False(preReport.IsAlreadyApplied);
            Assert.Equal(3, preReport.FileStatuses.Count);
            Assert.All(preReport.FileStatuses, s => Assert.Equal(ModFileCompatibilityState.Match, s.Status));

            // 3. Apply installs mod + writes restore-manifest.json + exact SHA-256 verified backups
            string backupRoot = Path.Combine(temp.FullName, "backups");
            ModApplyResult applyResult = ModPatchManager.Apply(packagePath, gameRoot, backupRoot);
            Assert.True(File.Exists(applyResult.RestoreManifestPath));
            Assert.True(Directory.Exists(applyResult.BackupDirectory));
            Assert.Equal(ModPatchManager.CurrentRestoreSchemaVersion, applyResult.Manifest.SchemaVersion);
            Assert.Equal("text-overhaul.asmod", applyResult.Manifest.PackageFileName);
            Assert.Equal(3, applyResult.Manifest.Entries.Count);

            // Verify AssetsManager reads the modified TextAsset directly from the modded game folder
            byte[] appliedTextBytes = ReadTextAssetBytes(gameBundlePath, Fixture60003TextAssetPathId);
            Assert.Equal(moddedTextBytes, appliedTextBytes);

            // Verify Addressables catalog in the modded game folder carries the updated CRC32
            Assert.True(AddressablesCatalogDependencyResolver.TryParseJsonCatalog(gameCatalogPath, out var parsedCatalog));
            Assert.NotNull(parsedCatalog);
            Assert.Equal(
                repackResult.UncompressedPayloadCrc32.ToString(CultureInfo.InvariantCulture),
                parsedCatalog!.Bundles.Single(b => b.BundleFileName == "fixture").Crc);

            // Verify added file exists
            string appliedAddedFile = Path.Combine(gameRoot, "Mods", "text-overhaul", "notes.txt");
            Assert.True(File.Exists(appliedAddedFile));

            // Verify backup copies match exact pre-mod SHA-256
            foreach (var overrideEntry in applyResult.Manifest.Entries.Where(e => e.Operation == ModPatchFileOperation.Override))
            {
                string backupFile = Path.Combine(applyResult.BackupDirectory, overrideEntry.BackupRelativePath!.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(backupFile));
                Assert.Equal(preModSnapshot[overrideEntry.RelativePath], ComputeSha256(backupFile));
            }

            // 4. ValidateCompatibility now reports IsAlreadyApplied == true
            ModCompatibilityReport postReport = ModPatchManager.ValidateCompatibility(packagePath, gameRoot);
            Assert.True(postReport.IsAlreadyApplied);
            Assert.False(postReport.IsCompatible);
            Assert.All(postReport.FileStatuses, s => Assert.Equal(ModFileCompatibilityState.AlreadyApplied, s.Status));

            // Re-applying an already-applied mod is rejected without mutating backups or target
            Assert.Throws<InvalidOperationException>(() => ModPatchManager.Apply(packagePath, gameRoot, backupRoot));

            // ListInstalledRestoreManifests finds our install
            var installed = ModPatchManager.ListInstalledRestoreManifests(backupRoot);
            var listed = Assert.Single(installed);
            Assert.Equal(applyResult.Manifest.InstallId, listed.InstallId);
            Assert.Equal("sample.text-overhaul", listed.ModId);

            // 5. Restore restores exact original bytes and deletes added files + empty directories
            ModRestoreResult restoreResult = ModPatchManager.Restore(applyResult.RestoreManifestPath, gameRoot, deleteBackupAfterRestore: true);
            Assert.Equal(2, restoreResult.RestoredFileCount);
            Assert.Equal(1, restoreResult.RemovedAddedFileCount);
            Assert.False(File.Exists(appliedAddedFile));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "Mods")));
            Assert.True(Directory.Exists(gameRoot));

            // Every single file in gameRoot matches pre-mod SHA-256 snapshot byte-for-byte
            Assert.Equal(preModSnapshot, SnapshotDirectorySha256(gameRoot));

            // AssetsManager reads back the exact original TextAsset bytes
            Assert.Equal(originalTextBytes, ReadTextAssetBytes(gameBundlePath, Fixture60003TextAssetPathId));

            // Backup folder was removed when deleteBackupAfterRestore == true
            Assert.False(Directory.Exists(applyResult.BackupDirectory));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnpackedDirectoryPackage_AndListInstalledNewestFirst_RoundTripCleanly()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-dir-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string fileA = Path.Combine(gameRoot, "Data", "alpha.bin");
            string fileB = Path.Combine(gameRoot, "Data", "beta.bin");
            File.WriteAllBytes(fileA, "original-alpha"u8.ToArray());
            File.WriteAllBytes(fileB, "original-beta"u8.ToArray());

            Dictionary<string, string> originalSnapshot = SnapshotDirectorySha256(gameRoot);

            string stagedA = Path.Combine(temp.FullName, "alpha_mod.bin");
            string stagedB = Path.Combine(temp.FullName, "beta_mod.bin");
            string stagedAdded = Path.Combine(temp.FullName, "added.txt");
            File.WriteAllBytes(stagedA, "patched-alpha-payload"u8.ToArray());
            File.WriteAllBytes(stagedB, "patched-beta-payload"u8.ToArray());
            File.WriteAllBytes(stagedAdded, "extra-sidecar"u8.ToArray());

            string unpackedPkg1 = Path.Combine(temp.FullName, "mod1_unpacked");
            string unpackedPkg2 = Path.Combine(temp.FullName, "mod2_unpacked");

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/alpha.bin", stagedA, "Alpha override"),
                    new ModPatchStagedFile("Extra/Sub/added.txt", stagedAdded, "Added file")
                },
                new ModPatchMetadata("mod.one", "Mod One", "1.0"),
                unpackedPkg1,
                asZipArchive: false);

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/beta.bin", stagedB, "Beta override") },
                new ModPatchMetadata("mod.two", "Mod Two", "2.0"),
                unpackedPkg2,
                asZipArchive: false);

            Assert.True(Directory.Exists(unpackedPkg1));
            Assert.True(File.Exists(Path.Combine(unpackedPkg1, ModPatchPackage.ManifestFileName)));
            Assert.True(File.Exists(Path.Combine(unpackedPkg1, ModPatchPackage.FilesDirectoryName, "Data", "alpha.bin")));
            Assert.Throws<IOException>(() => ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/alpha.bin", stagedA) },
                new ModPatchMetadata("mod.one", "Mod One", "1.0"),
                unpackedPkg1,
                asZipArchive: false));

            ModPatchManifest manifest1 = ModPatchPackage.ReadManifest(unpackedPkg1);
            Assert.Equal(2, manifest1.Entries.Count);

            string backupRoot = Path.Combine(temp.FullName, "backups");
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            ModApplyResult res1 = ModPatchManager.Apply(unpackedPkg1, gameRoot, backupRoot);
            Thread.Sleep(25);
            ModApplyResult res2 = ModPatchManager.Apply(unpackedPkg2, gameRoot, backupRoot);

            var listed = ModPatchManager.ListInstalledRestoreManifests(backupRoot);
            Assert.Equal(2, listed.Count);
            Assert.Equal("mod.two", listed[0].ModId);
            Assert.Equal("mod.one", listed[1].ModId);
            Assert.True(listed[0].AppliedUtc >= listed[1].AppliedUtc);

            // Corrupting a backup file must fail Restore pre-flight WITHOUT touching gameRoot
            string corruptedBackup = Path.Combine(res2.BackupDirectory, res2.Manifest.Entries[0].BackupRelativePath!.Replace('/', Path.DirectorySeparatorChar));
            byte[] savedBackupBytes = File.ReadAllBytes(corruptedBackup);
            File.WriteAllBytes(corruptedBackup, "corrupted-backup"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Restore(res2.RestoreManifestPath, gameRoot));
            Assert.Equal("patched-beta-payload"u8.ToArray(), File.ReadAllBytes(fileB));

            // Restore intact backup and verify both mods restore cleanly
            File.WriteAllBytes(corruptedBackup, savedBackupBytes);
            ModRestoreResult restore2 = ModPatchManager.Restore(res2.RestoreManifestPath, gameRoot);
            Assert.Equal(1, restore2.RestoredFileCount);
            Assert.Equal(0, restore2.RemovedAddedFileCount);

            ModRestoreResult restore1 = ModPatchManager.Restore(res1.RestoreManifestPath, gameRoot);
            Assert.Equal(1, restore1.RestoredFileCount);
            Assert.Equal(1, restore1.RemovedAddedFileCount);

            Assert.Equal(originalSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "Extra")));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CreatePackageFromDirectoryDiff_DetectsOnlyChangedAndAddedFilesAndRejectsNoDiff()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-diff-");
        try
        {
            string origDir = Path.Combine(temp.FullName, "original");
            string modDir = Path.Combine(temp.FullName, "modified");
            Directory.CreateDirectory(Path.Combine(origDir, "Assets", "Bundles"));
            Directory.CreateDirectory(Path.Combine(modDir, "Assets", "Bundles"));
            Directory.CreateDirectory(Path.Combine(modDir, "Assets", "NewFolder"));

            // Unchanged file
            File.WriteAllBytes(Path.Combine(origDir, "Assets", "unchanged.dat"), "identical-bytes"u8.ToArray());
            File.WriteAllBytes(Path.Combine(modDir, "Assets", "unchanged.dat"), "identical-bytes"u8.ToArray());

            // Same-length modified file (forces SHA-256 comparison)
            File.WriteAllBytes(Path.Combine(origDir, "Assets", "Bundles", "same_len.bundle"), "AAAA1111"u8.ToArray());
            File.WriteAllBytes(Path.Combine(modDir, "Assets", "Bundles", "same_len.bundle"), "BBBB2222"u8.ToArray());

            // Different-length modified catalog file
            File.WriteAllText(Path.Combine(origDir, "Assets", "catalog.json"), "{\"v\":1}");
            File.WriteAllText(Path.Combine(modDir, "Assets", "catalog.json"), "{\"v\":2,\"extra\":true}");

            // Deleted in modified (only exists in original -> must NOT be packaged)
            File.WriteAllBytes(Path.Combine(origDir, "Assets", "only_in_original.dat"), "keep-untouched"u8.ToArray());

            // Newly added file
            File.WriteAllBytes(Path.Combine(modDir, "Assets", "NewFolder", "bonus.bin"), "brand-new-data"u8.ToArray());

            string diffZip = Path.Combine(temp.FullName, "diff.asmod");
            ModPatchManifest manifest = ModPatchPackage.CreatePackageFromDirectoryDiff(
                origDir,
                modDir,
                new ModPatchMetadata("diff.mod", "Diff Mod", "0.9.0"),
                diffZip,
                asZipArchive: true);

            Assert.Equal(3, manifest.Entries.Count);
            Assert.DoesNotContain(manifest.Entries, e => e.RelativePath.Contains("unchanged.dat", StringComparison.Ordinal));
            Assert.DoesNotContain(manifest.Entries, e => e.RelativePath.Contains("only_in_original.dat", StringComparison.Ordinal));

            var sameLen = manifest.Entries.Single(e => e.RelativePath == "Assets/Bundles/same_len.bundle");
            Assert.Equal(ModPatchFileOperation.Override, sameLen.Operation);
            Assert.Equal(8, sameLen.OriginalSize);
            Assert.Equal(8, sameLen.PatchedSize);
            Assert.NotEqual(sameLen.OriginalSha256, sameLen.PatchedSha256);

            var catalog = manifest.Entries.Single(e => e.RelativePath == "Assets/catalog.json");
            Assert.Equal(ModPatchFileOperation.Override, catalog.Operation);
            Assert.True(catalog.IsCatalogUpdate);

            var added = manifest.Entries.Single(e => e.RelativePath == "Assets/NewFolder/bonus.bin");
            Assert.Equal(ModPatchFileOperation.Add, added.Operation);
            Assert.Null(added.OriginalSha256);

            // Identical directories must throw because no changes exist
            string noChangeZip = Path.Combine(temp.FullName, "no-change.asmod");
            Assert.Throws<InvalidOperationException>(() => ModPatchPackage.CreatePackageFromDirectoryDiff(
                origDir,
                origDir,
                new ModPatchMetadata("empty.mod", "Empty Mod", "1.0.0"),
                noChangeZip));
            Assert.False(File.Exists(noChangeZip));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void DetectPackageConflicts_FindsOverlappingEntriesAcrossModsAndIgnoresDisjointMods()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-conflicts-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            File.WriteAllBytes(Path.Combine(gameRoot, "Data", "shared.bundle"), "orig-shared"u8.ToArray());
            File.WriteAllBytes(Path.Combine(gameRoot, "Data", "modA_only.bundle"), "orig-a"u8.ToArray());
            File.WriteAllBytes(Path.Combine(gameRoot, "Data", "modB_only.bundle"), "orig-b"u8.ToArray());
            File.WriteAllBytes(Path.Combine(gameRoot, "Data", "modC_only.bundle"), "orig-c"u8.ToArray());

            string sSharedA = Path.Combine(temp.FullName, "sharedA.bin");
            string sSharedB = Path.Combine(temp.FullName, "sharedB.bin");
            string sA = Path.Combine(temp.FullName, "a.bin");
            string sB = Path.Combine(temp.FullName, "b.bin");
            string sC = Path.Combine(temp.FullName, "c.bin");
            File.WriteAllBytes(sSharedA, "shared-from-A"u8.ToArray());
            File.WriteAllBytes(sSharedB, "shared-from-B"u8.ToArray());
            File.WriteAllBytes(sA, "only-A"u8.ToArray());
            File.WriteAllBytes(sB, "only-B"u8.ToArray());
            File.WriteAllBytes(sC, "only-C"u8.ToArray());

            string pkgA = Path.Combine(temp.FullName, "modA.asmod");
            string pkgB = Path.Combine(temp.FullName, "modB.asmod");
            string pkgC = Path.Combine(temp.FullName, "modC_unpacked");

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/shared.bundle", sSharedA),
                    new ModPatchStagedFile("Data/modA_only.bundle", sA)
                },
                new ModPatchMetadata("mod.a", "Mod A", "1.0"),
                pkgA,
                asZipArchive: true);

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/shared.bundle", sSharedB),
                    new ModPatchStagedFile("Data/modB_only.bundle", sB)
                },
                new ModPatchMetadata("mod.b", "Mod B", "1.1"),
                pkgB,
                asZipArchive: true);

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/modC_only.bundle", sC) },
                new ModPatchMetadata("mod.c", "Mod C", "1.2"),
                pkgC,
                asZipArchive: false);

            var conflicts = ModPatchManager.DetectPackageConflicts(new[] { pkgA, pkgB, pkgC });
            var conflict = Assert.Single(conflicts);
            Assert.Equal("Data/shared.bundle", conflict.RelativePath);
            Assert.Equal(2, conflict.Packages.Count);
            Assert.Contains(conflict.Packages, p => p.ModId == "mod.a" && p.Operation == ModPatchFileOperation.Override);
            Assert.Contains(conflict.Packages, p => p.ModId == "mod.b" && p.Operation == ModPatchFileOperation.Override);

            // Disjoint packages report zero conflicts
            Assert.Empty(ModPatchManager.DetectPackageConflicts(new[] { pkgA, pkgC }));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CompatibilityAndApply_RejectsUpstreamHashMismatchUnlessExplicitOverrideFlagIsSet()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-mismatch-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string targetFile = Path.Combine(gameRoot, "Data", "gameplay.bundle");
            File.WriteAllBytes(targetFile, "game-v1.0-original"u8.ToArray());

            string stagedModFile = Path.Combine(temp.FullName, "modded.bundle");
            File.WriteAllBytes(stagedModFile, "mod-v1.0-patched"u8.ToArray());

            string pkgPath = Path.Combine(temp.FullName, "mod.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/gameplay.bundle", stagedModFile) },
                new ModPatchMetadata("mod.gameplay", "Gameplay Mod", "1.0"),
                pkgPath);

            // Simulate upstream game update modifying target file
            byte[] upstreamUpdatedBytes = "game-v1.1-upstream-update"u8.ToArray();
            File.WriteAllBytes(targetFile, upstreamUpdatedBytes);
            string upstreamSha = ComputeSha256(targetFile);

            ModCompatibilityReport mismatchReport = ModPatchManager.ValidateCompatibility(pkgPath, gameRoot);
            Assert.False(mismatchReport.IsCompatible);
            Assert.False(mismatchReport.IsAlreadyApplied);
            var status = Assert.Single(mismatchReport.FileStatuses);
            Assert.Equal(ModFileCompatibilityState.OriginalHashMismatch, status.Status);
            Assert.Equal(upstreamSha, status.ActualSha256);

            // Default Apply rejects hash mismatch without touching target or leaving backups
            string backupRoot = Path.Combine(temp.FullName, "backups");
            Assert.Throws<InvalidOperationException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot, allowOriginalHashMismatch: false));
            Assert.Equal(upstreamUpdatedBytes, File.ReadAllBytes(targetFile));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            // Explicit allowOriginalHashMismatch == true applies and backs up the actual v1.1 bytes
            ModApplyResult forcedResult = ModPatchManager.Apply(pkgPath, gameRoot, backupRoot, allowOriginalHashMismatch: true);
            Assert.Equal("mod-v1.0-patched"u8.ToArray(), File.ReadAllBytes(targetFile));
            Assert.Equal(upstreamSha, forcedResult.Manifest.Entries[0].OriginalSha256);

            // Restore brings back the exact upstream v1.1 file
            ModPatchManager.Restore(forcedResult.RestoreManifestPath, gameRoot, deleteBackupAfterRestore: true);
            Assert.Equal(upstreamUpdatedBytes, File.ReadAllBytes(targetFile));

            // Missing target is NEVER bypassed by allowOriginalHashMismatch
            File.Delete(targetFile);
            ModCompatibilityReport missingReport = ModPatchManager.ValidateCompatibility(pkgPath, gameRoot);
            Assert.Equal(ModFileCompatibilityState.MissingTarget, Assert.Single(missingReport.FileStatuses).Status);
            Assert.Throws<InvalidOperationException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot, allowOriginalHashMismatch: true));

            // Unexpected existing file on Add is NEVER bypassed by allowOriginalHashMismatch
            string addSource = Path.Combine(temp.FullName, "add_src.txt");
            File.WriteAllBytes(addSource, "expected-added-bytes"u8.ToArray());
            string addPkg = Path.Combine(temp.FullName, "add_mod.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/extra.txt", addSource) },
                new ModPatchMetadata("mod.add", "Add Mod", "1.0"),
                addPkg);
            File.WriteAllBytes(Path.Combine(gameRoot, "Data", "extra.txt"), "conflicting-preexisting-file"u8.ToArray());

            ModCompatibilityReport addConflictReport = ModPatchManager.ValidateCompatibility(addPkg, gameRoot);
            Assert.Equal(ModFileCompatibilityState.UnexpectedExistingFileOnAdd, Assert.Single(addConflictReport.FileStatuses).Status);
            Assert.Throws<InvalidOperationException>(() => ModPatchManager.Apply(addPkg, gameRoot, backupRoot, allowOriginalHashMismatch: true));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void PathTraversalAndInvalidManifests_AreStrictlyRejectedAcrossPackReadValidateAndApply()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-traversal-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(gameRoot);
            string dummySource = Path.Combine(temp.FullName, "payload.bin");
            File.WriteAllBytes(dummySource, "payload-bytes"u8.ToArray());
            string payloadSha = ComputeSha256(dummySource);

            string[] unsafePaths =
            {
                "../escape.txt",
                "sub/../../escape.txt",
                "..\\escape.txt",
                "/absolute/path.txt",
                "\\rooted\\path.txt",
                "C:/Windows/win.ini",
                "C:relative.txt",
                "dir//empty_segment.txt",
                "dir/./dot.txt",
                "trailing_slash/"
            };

            foreach (string badPath in unsafePaths)
            {
                string outPkg = Path.Combine(temp.FullName, $"bad_{Guid.NewGuid():N}.asmod");
                Assert.Throws<InvalidDataException>(() => ModPatchPackage.CreatePackage(
                    gameRoot,
                    new[] { new ModPatchStagedFile(badPath, dummySource) },
                    new ModPatchMetadata("bad.mod", "Bad Mod", "1.0"),
                    outPkg));
                Assert.False(File.Exists(outPkg));
            }

            // Hand-crafted malicious .asmod ZIP containing "../escape.txt" in mod-manifest.json
            string maliciousZip = Path.Combine(temp.FullName, "malicious_traversal.asmod");
            WriteRawZip(maliciousZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    id = "evil.mod",
                    name = "Evil Mod",
                    version = "1.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "../escape.txt",
                            operation = "Add",
                            patchedSha256 = payloadSha,
                            patchedSize = new FileInfo(dummySource).Length
                        }
                    }
                })),
                ["files/../escape.txt"] = File.ReadAllBytes(dummySource)
            });

            // ReadManifest strictly rejects traversal
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(maliciousZip));

            // ValidateCompatibility reports InvalidPath and IsCompatible == false
            ModCompatibilityReport report = ModPatchManager.ValidateCompatibility(maliciousZip, gameRoot);
            Assert.False(report.IsCompatible);
            Assert.Equal(ModFileCompatibilityState.InvalidPath, Assert.Single(report.FileStatuses).Status);

            // Apply strictly rejects traversal even when allowOriginalHashMismatch == true
            string backupRoot = Path.Combine(temp.FullName, "backups");
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(maliciousZip, gameRoot, backupRoot, allowOriginalHashMismatch: true));
            Assert.False(File.Exists(Path.Combine(temp.FullName, "escape.txt")));

            // Unsupported schema version and missing archive payload entry are also rejected
            string badSchemaZip = Path.Combine(temp.FullName, "bad_schema.asmod");
            WriteRawZip(badSchemaZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    schemaVersion = 99,
                    id = "future.mod",
                    name = "Future Mod",
                    version = "1.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "Data/file.bin",
                            operation = "Add",
                            patchedSha256 = payloadSha,
                            patchedSize = new FileInfo(dummySource).Length
                        }
                    }
                })),
                ["files/Data/file.bin"] = File.ReadAllBytes(dummySource)
            });
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(badSchemaZip));

            string missingPayloadZip = Path.Combine(temp.FullName, "missing_payload.asmod");
            WriteRawZip(missingPayloadZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    id = "incomplete.mod",
                    name = "Incomplete Mod",
                    version = "1.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "Data/missing.bin",
                            operation = "Add",
                            patchedSha256 = payloadSha,
                            patchedSize = new FileInfo(dummySource).Length
                        }
                    }
                }))
            });
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(missingPayloadZip));

            // Same-size tampered payload inside an otherwise valid .asmod must fail Apply without touching gameRoot
            string tamperedZip = Path.Combine(temp.FullName, "tampered_payload.asmod");
            byte[] originalPayload = File.ReadAllBytes(dummySource);
            byte[] tamperedPayload = (byte[])originalPayload.Clone();
            tamperedPayload[0] ^= 0xFF;
            WriteRawZip(tamperedZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    id = "tampered.mod",
                    name = "Tampered Mod",
                    version = "1.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "Data/tampered.bin",
                            operation = "Add",
                            patchedSha256 = payloadSha,
                            patchedSize = originalPayload.Length
                        }
                    }
                })),
                ["files/Data/tampered.bin"] = tamperedPayload
            });
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(tamperedZip, gameRoot, backupRoot));
            Assert.False(File.Exists(Path.Combine(gameRoot, "Data", "tampered.bin")));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            // Hand-crafted unpacked directory with traversal path in mod-manifest.json
            string maliciousDir = Path.Combine(temp.FullName, "malicious_dir_mod");
            Directory.CreateDirectory(Path.Combine(maliciousDir, ModPatchPackage.FilesDirectoryName));
            File.WriteAllText(
                Path.Combine(maliciousDir, ModPatchPackage.ManifestFileName),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    id = "evil.dir.mod",
                    name = "Evil Dir Mod",
                    version = "1.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "../escape_dir.txt",
                            operation = "Add",
                            patchedSha256 = payloadSha,
                            patchedSize = originalPayload.Length
                        }
                    }
                }));
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(maliciousDir));
            ModCompatibilityReport dirBadReport = ModPatchManager.ValidateCompatibility(maliciousDir, gameRoot);
            Assert.False(dirBadReport.IsCompatible);
            Assert.Equal(ModFileCompatibilityState.InvalidPath, Assert.Single(dirBadReport.FileStatuses).Status);
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(maliciousDir, gameRoot, backupRoot, allowOriginalHashMismatch: true));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Apply_RollsBackAllOverriddenAndAddedFilesByteForByteOnMidApplyFailure()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-rollback-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string firstOverride = Path.Combine(gameRoot, "Data", "01_first.bundle");
            string thirdOverride = Path.Combine(gameRoot, "Data", "03_third.bundle");
            File.WriteAllBytes(firstOverride, "original-first-file-bytes"u8.ToArray());
            File.WriteAllBytes(thirdOverride, "original-third-file-bytes"u8.ToArray());

            Dictionary<string, string> preModSnapshot = SnapshotDirectorySha256(gameRoot);

            string staged1 = Path.Combine(temp.FullName, "s1.bin");
            string staged2 = Path.Combine(temp.FullName, "s2.bin");
            string staged3 = Path.Combine(temp.FullName, "s3.bin");
            File.WriteAllBytes(staged1, "modified-first-file-bytes-longer"u8.ToArray());
            File.WriteAllBytes(staged2, "newly-added-second-file"u8.ToArray());
            File.WriteAllBytes(staged3, "modified-third-file-bytes"u8.ToArray());

            // Entries sort alphabetically:
            // 1. Data/01_first.bundle (Override)
            // 2. Data/02_added/nested.txt (Add)
            // 3. Data/03_third.bundle (Override)
            string pkgPath = Path.Combine(temp.FullName, "rollback_test.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/01_first.bundle", staged1),
                    new ModPatchStagedFile("Data/02_added/nested.txt", staged2),
                    new ModPatchStagedFile("Data/03_third.bundle", staged3)
                },
                new ModPatchMetadata("mod.rollback", "Rollback Test Mod", "1.0"),
                pkgPath);

            string backupRoot = Path.Combine(temp.FullName, "backups");
            var seenWrites = new List<string>();
            try
            {
                // Fail right before writing the 3rd file (after 1st Override AND 2nd Add succeeded!)
                ModPatchManager.OnBeforeWriteTargetForTesting = relativePath =>
                {
                    seenWrites.Add(relativePath);
                    if (relativePath == "Data/03_third.bundle")
                    {
                        throw new IOException("Simulated disk write failure mid-apply.");
                    }
                };

                var ex = Assert.Throws<IOException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot));
                Assert.Contains("Simulated disk write failure", ex.Message);
            }
            finally
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = null;
            }

            // Confirm the first two files genuinely reached the apply loop before failure
            Assert.Equal(
                new[] { "Data/01_first.bundle", "Data/02_added/nested.txt", "Data/03_third.bundle" },
                seenWrites);

            // Target game root must be byte-for-byte identical to pre-mod state with no stray added dirs or temp files
            Assert.Equal(preModSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "Data", "02_added")));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            // Compatibility check still reports clean Match after rollback
            ModCompatibilityReport afterRollback = ModPatchManager.ValidateCompatibility(pkgPath, gameRoot);
            Assert.True(afterRollback.IsCompatible);
            Assert.False(afterRollback.IsAlreadyApplied);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] ReadTextAssetBytes(string bundlePath, long pathId)
    {
        using var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var sf = Assert.Single(am.assetsFileList);
        var textAsset = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathId);
        return textAsset.m_Script.ToArray();
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static Dictionary<string, string> SnapshotDirectorySha256(string rootDir)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
            map[rel] = ComputeSha256(filePath);
        }
        return map;
    }

    private static void WriteRawZip(string zipPath, Dictionary<string, byte[]> entries)
    {
        using var fs = File.Create(zipPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
        foreach (var kvp in entries)
        {
            var e = archive.CreateEntry(kvp.Key, CompressionLevel.NoCompression);
            using var es = e.Open();
            es.Write(kvp.Value);
        }
    }

    private static string BuildCatalogJson(params (string fileName, string bundleName, uint crc, long size)[] bundles)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(bundles.Length);
            for (int i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                int dataIdx = (int)extraMs.Position;
                string optionsJson = JsonSerializer.Serialize(new
                {
                    m_Hash = "0123456789abcdef0123456789abcdef",
                    m_Crc = b.crc,
                    m_Timeout = 0,
                    m_ChunkedTransfer = false,
                    m_RedirectLimit = -1,
                    m_RetryCount = 0,
                    m_BundleName = b.bundleName,
                    m_AssetLoadMode = 0,
                    m_BundleSize = b.size,
                    m_UseCrcForCachedBundles = true,
                    m_UseUWRForLocalBundles = false,
                    m_ClearOtherCachedVersionsWhenLoaded = false
                });
                xbw.Write((byte)7);
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();

                ebw.Write(i);
                ebw.Write(0);
                ebw.Write(-1);
                ebw.Write(0);
                ebw.Write(dataIdx);
                ebw.Write(0);
                ebw.Write(0);
            }
        }

        var root = new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = bundles.Select(b => $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}").ToArray(),
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        };
        return JsonSerializer.Serialize(root);
    }
}
