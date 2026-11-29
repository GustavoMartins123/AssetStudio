#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class EncryptedRepackAndHistoryTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60003TextAssetPathId = 2639920777864570373L;

    private static readonly byte[] UnityFsPrefix = "UnityFS\0"u8.ToArray();

    private static string FixtureBundlePath => UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");

    [Fact]
    public void EncryptedBundleRepack_Aes256CbcPkcs7FixedIv_RoundTripsVerified()
    {
        var profile = new DecryptionProfile
        {
            Id = "test-aes256-cbc-fixed-iv",
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "00112233445566778899AABBCCDDEEFF0102030405060708090A0B0C0D0E0F10",
            IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: ReadOnlySpan<byte>.Empty,
            compression: UnityFsCompressionMode.Lz4HC,
            replacementText: "Encrypted AES-256-CBC fixed IV verified payload " + new string('A', 512));
    }

    [Fact]
    public void EncryptedBundleRepack_Aes256CbcIvFromStreamPrefix_PreservesPrefixIvAndRoundTrips()
    {
        var profile = new DecryptionProfile
        {
            Id = "test-aes256-cbc-prefix-iv",
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "102030405060708090A0B0C0D0E0F001112131415161718191A1B1C1D1E1F102",
            IvFromStreamPrefix = true,
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        byte[] fixedPrefixIv = Convert.FromHexString("11223344556677889900AABBCCDDEEFF");
        byte[] outputBytes = AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: fixedPrefixIv,
            compression: UnityFsCompressionMode.Lz4,
            replacementText: "Encrypted AES-256-CBC stream-prefix IV payload " + new string('B', 384));

        Assert.Equal(fixedPrefixIv, outputBytes.AsSpan(0, 16).ToArray());
    }

    [Fact]
    public void EncryptedBundleRepack_Aes128CtrPrefixIvCounterStart1LittleEndian_RoundTrips()
    {
        var profile = new DecryptionProfile
        {
            Id = "test-aes128-ctr-prefix-le",
            Enabled = true,
            Algorithm = "aes-ctr",
            KeyHex = "0F1E2D3C4B5A69788796A5B4C3D2E1F0",
            IvFromStreamPrefix = true,
            CounterStart = 1,
            CounterLittleEndian = true,
            ValidateUnityHeader = true
        };

        byte[] prefixNonce = Convert.FromHexString("CAFEBABE0102030405060708090A0B0C");
        byte[] outputBytes = AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: prefixNonce,
            compression: UnityFsCompressionMode.Lz4HC,
            replacementText: "Encrypted AES-128-CTR little-endian payload " + new string('C', 700));

        Assert.Equal(prefixNonce, outputBytes.AsSpan(0, 16).ToArray());
    }

    [Fact]
    public void EncryptedBundleRepack_ChaCha20PrefixNonce12_RoundTrips()
    {
        var profile = new DecryptionProfile
        {
            Id = "test-chacha20-prefix-nonce",
            Enabled = true,
            Algorithm = "chacha20",
            KeyHex = "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F",
            IvFromStreamPrefix = true,
            CounterStart = 1,
            ValidateUnityHeader = true
        };

        byte[] prefixNonce12 = Convert.FromHexString("000000090000004A01020304");
        byte[] outputBytes = AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: prefixNonce12,
            compression: UnityFsCompressionMode.None,
            replacementText: "Encrypted ChaCha20 12-byte prefix nonce payload " + new string('D', 333));

        Assert.Equal(prefixNonce12, outputBytes.AsSpan(0, 12).ToArray());
    }

    [Fact]
    public void EncryptedBundleRepack_XorSkipBytes16WithRawHeaderMask_PreservesSkipPrefixAndRoundTrips()
    {
        byte[] rawMask = Enumerable.Range(0, 32).Select(i => (byte)((i * 29 + 0x5A) & 0xFF)).ToArray();
        byte[] customSkipHeader = Convert.FromHexString("4D414749435052450102030405060708");

        var profile = new DecryptionProfile
        {
            Id = "test-xor-skip16-rawmask",
            Enabled = true,
            Algorithm = "xor",
            XorKeyHex = "5A3C96F123456789",
            SkipBytes = 16,
            MagicHex = "4D41474943505245",
            MagicOffset = 0,
            HeaderMask = new HeaderMaskProfile
            {
                Type = "raw",
                Length = rawMask.Length,
                DataBase64 = Convert.ToBase64String(rawMask)
            },
            ValidateUnityHeader = true
        };

        byte[] outputBytes = AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: customSkipHeader,
            compression: UnityFsCompressionMode.Lz4HC,
            replacementText: "Encrypted XOR + SkipBytes(16) + Raw HeaderMask payload " + new string('E', 450));

        Assert.Equal(customSkipHeader, outputBytes.AsSpan(0, 16).ToArray());
    }

    [Fact]
    public void EncryptedBundleRepack_Rijndael256CbcPkcs7_RoundTrips()
    {
        var profile = new DecryptionProfile
        {
            Id = "test-rijndael256-cbc-pkcs7",
            Enabled = true,
            Algorithm = "rijndael-cbc",
            BlockSizeBits = 256,
            KeyHex = "00112233445566778899AABBCCDDEEFF102132435465768798A9BACBDCEDFE0F",
            IvHex = "F0E1D2C3B4A5968778695A4B3C2D1E0F0F1E2D3C4B5A69788796A5B4C3D2E1F0",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        AssertEncryptedBundleRoundTrip(
            profile,
            originalPrefix: ReadOnlySpan<byte>.Empty,
            compression: UnityFsCompressionMode.Lz4,
            replacementText: "Encrypted Rijndael-256-CBC PKCS7 payload " + new string('R', 600));
    }

    [Fact]
    public void EncryptedBundleRepack_Block512AndAesEcbNoPadding_RoundTrip()
    {
        byte[] block512Header = new byte[26];
        DecryptionHelper.EncryptionMagicBytes.CopyTo(block512Header);
        for (int i = 10; i < 26; i++)
        {
            block512Header[i] = (byte)(0xC0 + i);
        }

        var block512Profile = new DecryptionProfile
        {
            Id = "test-block512-direct",
            Enabled = true,
            Algorithm = "chacha-512b-xor",
            Block512Token = "sample_bundle_hash1234-98765",
            ValidateUnityHeader = true
        };

        byte[] block512Out = AssertEncryptedBundleRoundTrip(
            block512Profile,
            originalPrefix: block512Header,
            compression: UnityFsCompressionMode.Lz4,
            replacementText: "Encrypted Block512 verified payload " + new string('K', 256));
        Assert.Equal(block512Header, block512Out.AsSpan(0, 26).ToArray());

        var ecbProfile = new DecryptionProfile
        {
            Id = "test-aes128-ecb-nopad",
            Enabled = true,
            Algorithm = "aes-ecb",
            KeyHex = "AABBCCDDEEFF00112233445566778899",
            Padding = "none",
            ValidateUnityHeader = true
        };

        AssertEncryptedBundleRoundTrip(
            ecbProfile,
            originalPrefix: ReadOnlySpan<byte>.Empty,
            compression: UnityFsCompressionMode.Lz4,
            replacementText: "Encrypted AES-128-ECB no-padding tail bytes payload " + new string('P', 123));
    }

    [Fact]
    public void EncryptedBundleRepack_UnconfiguredOrReadOnlyProvider_ThrowsNotSupportedException()
    {
        var temp = Directory.CreateTempSubdirectory("as-enc-repack-fail-");
        try
        {
            byte[] plainBytes = File.ReadAllBytes(FixtureBundlePath);
            var unregisteredProfile = new DecryptionProfile
            {
                Id = "test-unregistered-aes",
                Enabled = true,
                Algorithm = "aes-cbc",
                KeyHex = "11223344556677889900AABBCCDDEEFF11223344556677889900AABBCCDDEEFF",
                IvHex = "0102030405060708090A0B0C0D0E0F10",
                Padding = "pkcs7",
                ValidateUnityHeader = true
            };

            Assert.True(SymmetricBundleEncryptor.TryEncrypt(
                plainBytes,
                unregisteredProfile,
                "unregistered.bundle",
                ReadOnlySpan<byte>.Empty,
                out byte[] encryptedBytes,
                out string? encErr), encErr);

            string encryptedPath = Path.Combine(temp.FullName, "unregistered.bundle");
            string outputPath = Path.Combine(temp.FullName, "unregistered_out.bundle");
            File.WriteAllBytes(encryptedPath, encryptedBytes);

            Assert.False(DecryptionHelper.TryFindMatchingProfile(encryptedPath, out var matched, out var providerId));
            Assert.Null(matched);
            Assert.Null(providerId);

            Assert.Throws<NotSupportedException>(() =>
                BundleTextAssetEditor.WriteRepackedCopy(
                    encryptedPath,
                    Fixture60003Entry,
                    Fixture60003TextAssetPathId,
                    "blocked edit"u8,
                    outputPath));
            Assert.False(File.Exists(outputPath));

            // Now test a bundle decrypted only by a non-declarative read-only provider (OffsetHeaderSkip)
            byte[] offsetPrefixed = new byte[32 + plainBytes.Length];
            Encoding.ASCII.GetBytes("CUSTOM_RO_HEADER").CopyTo(offsetPrefixed, 0);
            Buffer.BlockCopy(plainBytes, 0, offsetPrefixed, 32, plainBytes.Length);
            string offsetPath = Path.Combine(temp.FullName, "offset_readonly.bundle");
            string offsetOut = Path.Combine(temp.FullName, "offset_readonly_out.bundle");
            File.WriteAllBytes(offsetPath, offsetPrefixed);

            Assert.False(DecryptionHelper.TryFindMatchingProfile(offsetPath, out var roProfile, out var roProviderId));
            Assert.Null(roProfile);
            Assert.Equal("OffsetHeaderSkip", roProviderId);

            var roEx = Assert.Throws<NotSupportedException>(() =>
                BundleTextAssetEditor.WriteRepackedCopy(
                    offsetPath,
                    Fixture60003Entry,
                    Fixture60003TextAssetPathId,
                    "blocked readonly edit"u8,
                    offsetOut));
            Assert.Contains("OffsetHeaderSkip", roEx.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(offsetOut));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ModHistoryStore_RecordsPersistsOrdersRecoversAndRemovesLedgerEntries()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-history-basic-");
        try
        {
            Assert.StartsWith(
                Path.GetFullPath(DecryptionHelper.GetUserDataDirectory()),
                Path.GetFullPath(ModHistoryStore.DefaultStorePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            string ledgerPath = Path.Combine(temp.FullName, "nested", "mod-history.json");
            var store = new ModHistoryStore(ledgerPath);

            var initial = store.LoadSnapshot();
            Assert.Equal(ModHistoryDocument.CurrentSchemaVersion, initial.SchemaVersion);
            Assert.Empty(initial.AssetEdits);
            Assert.Empty(initial.ModInstalls);

            var olderTime = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
            var newerTime = new DateTimeOffset(2026, 2, 15, 18, 30, 0, TimeSpan.Zero);

            var first = store.RecordAssetEdit(new ModAssetEditHistoryEntry
            {
                TimestampUtc = olderTime,
                ProjectRoot = "/games/sample",
                AssetType = "TextAsset",
                AssetName = "config_a",
                PathId = 101,
                SourceFilePath = "/games/sample/a.bundle",
                OutputFilePath = "/staging/a.bundle",
                BackupFilePath = "/backups/a.bundle.bak",
                OutputDirectory = "/staging",
                CatalogUpdated = false,
                ReEncryptedProfileId = null,
                Summary = "Updated config_a"
            });

            var second = store.RecordAssetEdit(new ModAssetEditHistoryEntry
            {
                TimestampUtc = newerTime,
                ProjectRoot = "/games/sample",
                AssetType = "Texture2D",
                AssetName = "hero_diffuse",
                PathId = 202,
                SourceFilePath = "/games/sample/b.bundle",
                OutputFilePath = "/staging/b.bundle",
                OutputDirectory = "/staging",
                CatalogUpdated = true,
                ReEncryptedProfileId = "aes-profile-1",
                Summary = "Replaced hero_diffuse and re-encrypted bundle"
            });

            Assert.False(string.IsNullOrWhiteSpace(first.Id));
            Assert.False(string.IsNullOrWhiteSpace(second.Id));

            // Re-open with a fresh ModHistoryStore instance to verify disk persistence and newest-first ordering
            var reloadedStore = new ModHistoryStore(ledgerPath);
            var snapshot = reloadedStore.LoadSnapshot();
            Assert.Equal(2, snapshot.AssetEdits.Count);
            Assert.Equal(second.Id, snapshot.AssetEdits[0].Id);
            Assert.Equal("aes-profile-1", snapshot.AssetEdits[0].ReEncryptedProfileId);
            Assert.True(snapshot.AssetEdits[0].CatalogUpdated);
            Assert.Equal(first.Id, snapshot.AssetEdits[1].Id);

            Assert.True(reloadedStore.RemoveAssetEdit(second.Id));
            Assert.False(reloadedStore.RemoveAssetEdit(second.Id));
            Assert.Single(reloadedStore.LoadSnapshot().AssetEdits);

            reloadedStore.ClearHistory();
            Assert.Empty(reloadedStore.LoadSnapshot().AssetEdits);

            // Corrupt JSON recovery should never throw
            File.WriteAllText(ledgerPath, "{ invalid json ::: ", Encoding.UTF8);
            var recovered = reloadedStore.LoadSnapshot();
            Assert.NotNull(recovered);
            Assert.Empty(recovered.AssetEdits);
            Assert.Empty(recovered.ModInstalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ModHistoryStore_FullModPatchLifecycle_VerifyAppliedModifiedRestoredAndImportBackups()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-history-lifecycle-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "GameRoot");
            string bundleDir = Path.Combine(gameRoot, "Data", "Bundles");
            Directory.CreateDirectory(bundleDir);

            string targetBundlePath = Path.Combine(bundleDir, "fixture.bundle");
            File.Copy(FixtureBundlePath, targetBundlePath);
            string originalBundleSha256 = ComputeSha256(targetBundlePath);

            // Stage a real UnityFS TextAsset edit + an added sidecar file
            string stagingDir = Path.Combine(temp.FullName, "staging");
            Directory.CreateDirectory(stagingDir);
            string stagedBundlePath = Path.Combine(stagingDir, "fixture.bundle");
            string stagedAddedPath = Path.Combine(stagingDir, "readme.txt");

            byte[] moddedText = Encoding.UTF8.GetBytes("History lifecycle mod payload v1");
            BundleTextAssetEditor.WriteRepackedCopy(
                targetBundlePath,
                Fixture60003Entry,
                Fixture60003TextAssetPathId,
                moddedText,
                stagedBundlePath,
                UnityFsCompressionMode.Lz4HC);
            File.WriteAllText(stagedAddedPath, "Added by test mod\n", new UTF8Encoding(false));

            string packagePath = Path.Combine(temp.FullName, "sample-mod.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/Bundles/fixture.bundle", stagedBundlePath, "Edited TextAsset"),
                    new ModPatchStagedFile("Mods/Sample/readme.txt", stagedAddedPath, "Added readme")
                },
                new ModPatchMetadata("sample.history.mod", "Sample History Mod", "1.2.3", Author: "ModAuthor"),
                packagePath,
                asZipArchive: true);

            string backupRoot = Path.Combine(temp.FullName, "backups");
            ModApplyResult applyResult = ModPatchManager.Apply(packagePath, gameRoot, backupRoot);

            string ledgerPath = Path.Combine(temp.FullName, "mod-history.json");
            var store = new ModHistoryStore(ledgerPath);

            ModInstallHistoryEntry recorded = store.RecordModInstall(applyResult, packagePath);
            Assert.Equal(applyResult.Manifest.InstallId, recorded.InstallId);
            Assert.Equal("sample.history.mod", recorded.ModId);
            Assert.Equal("ModAuthor", recorded.Author);
            Assert.Equal(ModHistoryStore.StatusApplied, recorded.Status);
            Assert.Equal(2, recorded.Files.Count);

            // Deduplicate if recorded again for the same install
            ModInstallHistoryEntry recordedAgain = store.RecordModInstall(applyResult, packagePath);
            Assert.Equal(recorded.Id, recordedAgain.Id);
            Assert.Single(store.LoadSnapshot().ModInstalls);

            // 1. Live verification right after Apply => Applied + CanRestoreOneClick == true
            ModInstallLiveVerification appliedVerify = store.VerifyInstallOnDisk(recorded);
            Assert.Equal(ModHistoryStore.StatusApplied, appliedVerify.LiveStatus);
            Assert.True(appliedVerify.CanRestoreOneClick);
            Assert.Equal(2, appliedVerify.MatchingPatchedFiles);
            Assert.Equal(0, appliedVerify.MatchingOriginalFiles);
            Assert.Equal(0, appliedVerify.ExternallyModifiedFiles);
            Assert.Equal(0, appliedVerify.MissingFiles);

            // 2. Modify an overridden target file externally => ModifiedExternally
            File.WriteAllBytes(targetBundlePath, Encoding.UTF8.GetBytes("external-tamper"));
            ModInstallLiveVerification modifiedVerify = store.VerifyInstallOnDisk(recorded);
            Assert.Equal(ModHistoryStore.LiveStatusModifiedExternally, modifiedVerify.LiveStatus);
            Assert.Equal(1, modifiedVerify.ExternallyModifiedFiles);
            Assert.Equal(1, modifiedVerify.MatchingPatchedFiles);
            Assert.True(modifiedVerify.CanRestoreOneClick);

            // 3. Restore original via ModPatchManager.Restore + MarkModRestored => Restored + original SHA-256
            ModRestoreResult restoreResult = ModPatchManager.Restore(applyResult.RestoreManifestPath, gameRoot, deleteBackupAfterRestore: false);
            Assert.Equal(1, restoreResult.RestoredFileCount);
            Assert.Equal(1, restoreResult.RemovedAddedFileCount);
            Assert.Equal(originalBundleSha256, ComputeSha256(targetBundlePath));

            Assert.True(store.MarkModRestored(applyResult.RestoreManifestPath));
            var restoredEntry = Assert.Single(store.LoadSnapshot().ModInstalls);
            Assert.Equal(ModHistoryStore.StatusRestored, restoredEntry.Status);
            Assert.NotNull(restoredEntry.RestoredUtc);

            ModInstallLiveVerification restoredVerify = store.VerifyInstallOnDisk(restoredEntry);
            Assert.Equal(ModHistoryStore.StatusRestored, restoredVerify.LiveStatus);
            Assert.Equal(2, restoredVerify.MatchingOriginalFiles);
            Assert.Equal(0, restoredVerify.MatchingPatchedFiles);
            Assert.False(restoredVerify.CanRestoreOneClick);

            // 4. Test ImportBackupsFromDirectory into a fresh untracked ledger + idempotency
            string importedLedgerPath = Path.Combine(temp.FullName, "imported-history.json");
            var importStore = new ModHistoryStore(importedLedgerPath);
            int firstImport = importStore.ImportBackupsFromDirectory(backupRoot);
            Assert.Equal(1, firstImport);
            int secondImport = importStore.ImportBackupsFromDirectory(backupRoot);
            Assert.Equal(0, secondImport);

            var importedEntry = Assert.Single(importStore.LoadSnapshot().ModInstalls);
            Assert.Equal(applyResult.Manifest.InstallId, importedEntry.InstallId);
            Assert.Equal(2, importedEntry.Files.Count);
            Assert.Equal(ModHistoryStore.StatusRestored, importedEntry.Status);

            // 5. Re-apply and verify MissingBackup detection when backup folder is removed while applied
            string backupRoot2 = Path.Combine(temp.FullName, "backups-missing-check");
            ModApplyResult apply2 = ModPatchManager.Apply(packagePath, gameRoot, backupRoot2);
            var recorded2 = store.RecordModInstall(apply2, packagePath);
            Directory.Delete(apply2.BackupDirectory, recursive: true);

            ModInstallLiveVerification missingBackupVerify = store.VerifyInstallOnDisk(recorded2);
            Assert.Equal(ModHistoryStore.LiveStatusMissingBackup, missingBackupVerify.LiveStatus);
            Assert.False(missingBackupVerify.CanRestoreOneClick);
            Assert.Equal(2, missingBackupVerify.MatchingPatchedFiles);

            // Ledger-only removal leaves files on disk intact
            Assert.True(store.RemoveModInstall(recorded2.Id));
            Assert.True(File.Exists(targetBundlePath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] AssertEncryptedBundleRoundTrip(
        DecryptionProfile profile,
        ReadOnlySpan<byte> originalPrefix,
        UnityFsCompressionMode compression,
        string replacementText)
    {
        var temp = Directory.CreateTempSubdirectory("as-enc-repack-");
        try
        {
            byte[] plainFixtureBytes = File.ReadAllBytes(FixtureBundlePath);
            string encryptedSourcePath = Path.Combine(temp.FullName, "source_encrypted.bundle");
            string encryptedOutputPath = Path.Combine(temp.FullName, "edited_encrypted.bundle");

            Assert.True(SymmetricBundleEncryptor.CanEncrypt(profile, out string? canErr), canErr);
            Assert.True(
                SymmetricBundleEncryptor.TryEncrypt(
                    plainFixtureBytes,
                    profile,
                    encryptedSourcePath,
                    originalPrefix,
                    out byte[] encryptedSourceBytes,
                    out string? encErr),
                encErr);

            Assert.False(encryptedSourceBytes.AsSpan(0, Math.Min(UnityFsPrefix.Length, encryptedSourceBytes.Length)).SequenceEqual(UnityFsPrefix));
            File.WriteAllBytes(encryptedSourcePath, encryptedSourceBytes);

            DecryptionHelper.RegisterProfile(profile);
            try
            {
                Assert.True(DecryptionHelper.TryFindMatchingProfile(encryptedSourcePath, out var matchedProfile, out var appliedProviderId));
                Assert.NotNull(matchedProfile);
                Assert.Equal(profile.Id, matchedProfile!.Id);
                Assert.Equal("DeclarativeProfile", appliedProviderId);

                uint sourceCrc = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(encryptedSourcePath);
                Assert.NotEqual(0u, sourceCrc);

                byte[] replacementBytes = Encoding.UTF8.GetBytes(replacementText);
                UnityFsRepackResult repackResult = BundleTextAssetEditor.WriteRepackedCopy(
                    encryptedSourcePath,
                    Fixture60003Entry,
                    Fixture60003TextAssetPathId,
                    replacementBytes,
                    encryptedOutputPath,
                    compression);

                Assert.Equal(profile.Id, repackResult.ReEncryptedProfileId);
                Assert.True(File.Exists(encryptedOutputPath));

                byte[] outputBytes = File.ReadAllBytes(encryptedOutputPath);
                Assert.False(outputBytes.AsSpan(0, Math.Min(UnityFsPrefix.Length, outputBytes.Length)).SequenceEqual(UnityFsPrefix));
                Assert.Equal(repackResult.UncompressedPayloadCrc32, UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(encryptedOutputPath));

                using var assetsManager = new AssetsManager();
                assetsManager.LoadFiles(encryptedOutputPath);
                var sf = Assert.Single(assetsManager.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);

                var editedTextAsset = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60003TextAssetPathId);
                Assert.Equal(replacementBytes, editedTextAsset.m_Script);

                return outputBytes;
            }
            finally
            {
                DecryptionHelper.RemoveProfile(profile.Id);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }
}
