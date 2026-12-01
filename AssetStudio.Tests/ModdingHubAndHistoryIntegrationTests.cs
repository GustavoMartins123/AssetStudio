#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ModdingHubAndHistoryIntegrationTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60003TextAssetPathId = 2639920777864570373L;
    private static readonly byte[] UnityFsPrefix = "UnityFS\0"u8.ToArray();

    private static string FixtureBundlePath =>
        UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");

    [Fact]
    public async Task ModdingHubViewModel_EndToEndVerifyRestoreFilterImportAndRemove()
    {
        using var temp = new TempDir("as-modhub-vm-");
        string ledgerPath = Path.Combine(temp.Path, "history", "mod-history.json");
        var store = new ModHistoryStore(ledgerPath);

        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "SampleGame")).FullName;
        string otherGameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "OtherGame")).FullName;
        string targetBundle = Path.Combine(gameRoot, "Data", "fixture.bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(targetBundle)!);
        File.Copy(FixtureBundlePath, targetBundle);
        string originalSha256 = ComputeSha256(targetBundle);

        // 1. Create a verified asset edit recorded in the isolated store
        string replacementFile = Path.Combine(temp.Path, "replacement.txt");
        File.WriteAllText(replacementFile, "Hub VM verified payload v1", new UTF8Encoding(false));
        string editOutputRoot = Path.Combine(temp.Path, "edit_out");
        var editCopy = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
            targetBundle,
            Fixture60003Entry,
            Fixture60003TextAssetPathId,
            replacementFile,
            editOutputRoot,
            compression: UnityFsCompressionMode.Lz4HC,
            historyStore: store,
            projectRoot: gameRoot,
            assetName: "dialogue_text");

        // Record an unrelated edit in another project to validate project filtering
        store.RecordAssetEdit(new ModAssetEditHistoryEntry
        {
            ProjectRoot = otherGameRoot,
            AssetType = "Material",
            AssetName = "other_mat",
            PathId = 9999,
            SourceFilePath = Path.Combine(otherGameRoot, "other.bundle"),
            OutputFilePath = Path.Combine(temp.Path, "other_out", "other.bundle"),
            OutputDirectory = Path.Combine(temp.Path, "other_out"),
            Summary = "2 property change(s)"
        });

        // 2. Build and apply a real .asmod package (1 override + 1 added file)
        string stagedAdded = Path.Combine(temp.Path, "added_note.txt");
        File.WriteAllText(stagedAdded, "Added mod file\n", new UTF8Encoding(false));
        string packagePath = Path.Combine(temp.Path, "sample-hub-mod.asmod");
        ModPatchPackage.CreatePackage(
            gameRoot,
            new[]
            {
                new ModPatchStagedFile("Data/fixture.bundle", editCopy.EditedFilePath, "Edited text asset"),
                new ModPatchStagedFile("Mods/sample_note.txt", stagedAdded, "Added note")
            },
            new ModPatchMetadata("sample.hub.mod", "Sample Hub Mod", "2.0.0", Author: "Tester"),
            packagePath,
            asZipArchive: true);

        string backupRoot = Path.Combine(temp.Path, "backups");
        var applyResult = ModPackageUseCases.ApplyModPatchPackage(
            packagePath,
            gameRoot,
            backupRoot,
            allowOriginalHashMismatch: false,
            historyStore: store);

        Assert.True(File.Exists(Path.Combine(gameRoot, "Mods", "sample_note.txt")));
        Assert.NotEqual(originalSha256, ComputeSha256(targetBundle));

        // 3. Open ModdingHubViewModel headlessly
        var vm = new ModdingHubViewModel(
            historyStore: store,
            currentProjectRoot: gameRoot,
            defaultBackupDirectory: backupRoot);

        Assert.Single(vm.FilteredModInstalls);
        Assert.Equal(2, vm.FilteredAssetEdits.Count);
        Assert.Equal("1 active mod(s) · 0 restored · 2 verified asset edit(s)", vm.SummaryBadgeText);

        var row = Assert.Single(vm.FilteredModInstalls);
        Assert.Same(row, vm.SelectedModInstall);
        Assert.Equal(2, vm.SelectedInstallFiles.Count);

        // Live verification right after apply => Applied + CanRestoreOneClick
        await vm.VerifyAllInstallsCommand.ExecuteAsync();
        Assert.Equal(ModHistoryStore.StatusApplied, row.LiveStatus);
        Assert.Equal("APPLIED", row.StatusBadgeText);
        Assert.True(row.CanRestoreOneClick);
        Assert.True(vm.RestoreSelectedModCommand.CanExecute(null));

        // 4. Externally modify target file => ModifiedExternally + still restorable
        File.WriteAllBytes(targetBundle, Encoding.UTF8.GetBytes("external-modification"));
        await vm.VerifyAllInstallsCommand.ExecuteAsync();
        Assert.Equal(ModHistoryStore.LiveStatusModifiedExternally, row.LiveStatus);
        Assert.Equal("MODIFIED", row.StatusBadgeText);
        Assert.True(row.CanRestoreOneClick);

        // 5. 1-click restore via RestoreSelectedModCommand
        int confirmCalls = 0;
        vm.ConfirmActionAsync = (_, _) =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        };
        await vm.RestoreSelectedModCommand.ExecuteAsync();

        Assert.Equal(1, confirmCalls);
        Assert.Equal(originalSha256, ComputeSha256(targetBundle));
        Assert.False(File.Exists(Path.Combine(gameRoot, "Mods", "sample_note.txt")));

        var restoredEntryInStore = Assert.Single(store.LoadSnapshot().ModInstalls);
        Assert.Equal(ModHistoryStore.StatusRestored, restoredEntryInStore.Status);
        Assert.NotNull(restoredEntryInStore.RestoredUtc);

        Assert.NotNull(vm.SelectedModInstall);
        Assert.Equal(ModHistoryStore.StatusRestored, vm.SelectedModInstall!.LiveStatus);
        Assert.Equal("RESTORED", vm.SelectedModInstall.StatusBadgeText);
        Assert.False(vm.SelectedModInstall.CanRestoreOneClick);
        Assert.False(vm.RestoreSelectedModCommand.CanExecute(null));
        Assert.Equal("0 active mod(s) · 1 restored · 2 verified asset edit(s)", vm.SummaryBadgeText);

        // 6. Search filtering & FilterToCurrentProject toggle
        vm.FilterToCurrentProject = true;
        Assert.Single(vm.FilteredModInstalls);
        Assert.Single(vm.FilteredAssetEdits);
        Assert.Equal("dialogue_text", vm.FilteredAssetEdits[0].AssetName);

        vm.FilterToCurrentProject = false;
        Assert.Equal(2, vm.FilteredAssetEdits.Count);

        vm.SearchText = "other_mat";
        Assert.Empty(vm.FilteredModInstalls);
        Assert.Single(vm.FilteredAssetEdits);
        Assert.Equal("other_mat", vm.FilteredAssetEdits[0].AssetName);

        vm.SearchText = "sample_note.txt";
        Assert.Single(vm.FilteredModInstalls);
        Assert.Empty(vm.FilteredAssetEdits);

        vm.SearchText = string.Empty;
        Assert.Single(vm.FilteredModInstalls);

        // 7. RemoveSelectedInstallFromHistoryCommand removes ledger row WITHOUT deleting game or backup files
        await vm.RemoveSelectedInstallFromHistoryCommand.ExecuteAsync();
        Assert.Empty(vm.FilteredModInstalls);
        Assert.Empty(store.LoadSnapshot().ModInstalls);
        Assert.True(File.Exists(targetBundle));
        Assert.True(File.Exists(applyResult.RestoreManifestPath));

        // 8. ImportBackupsCommand discovers the existing restore-manifest.json folder into a fresh store
        var freshStore = new ModHistoryStore(Path.Combine(temp.Path, "fresh-history.json"));
        var importVm = new ModdingHubViewModel(freshStore, currentProjectRoot: gameRoot, defaultBackupDirectory: backupRoot)
        {
            PickFolderAsync = (_, _) => Task.FromResult<string?>(backupRoot)
        };
        Assert.Empty(importVm.FilteredModInstalls);

        await importVm.ImportBackupsCommand.ExecuteAsync();
        var importedRow = Assert.Single(importVm.FilteredModInstalls);
        Assert.Equal(applyResult.Manifest.InstallId, importedRow.InstallId);
        Assert.Equal(ModHistoryStore.StatusRestored, importedRow.LiveStatus);
    }

    [Fact]
    public void GuiFeatureBridge_AutoRecordsEditsAndModLifecycle_AndDetectsConflicts()
    {
        using var temp = new TempDir("as-bridge-hist-");
        var store = new ModHistoryStore(Path.Combine(temp.Path, "bridge-history.json"));

        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "Game")).FullName;
        string bundlePath = Path.Combine(gameRoot, "fixture.bundle");
        File.Copy(FixtureBundlePath, bundlePath);

        string replacementPath = Path.Combine(temp.Path, "text.txt");
        File.WriteAllText(replacementPath, "Bridge history auto-record text", new UTF8Encoding(false));

        var editResult = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
            bundlePath,
            Fixture60003Entry,
            Fixture60003TextAssetPathId,
            replacementPath,
            Path.Combine(temp.Path, "edits"),
            compression: UnityFsCompressionMode.Lz4,
            historyStore: store,
            projectRoot: gameRoot,
            assetName: "bridge_text");

        var snapAfterEdit = ModPackageUseCases.LoadModHistory(store);
        var recordedEdit = Assert.Single(snapAfterEdit.AssetEdits);
        Assert.Equal("TextAsset", recordedEdit.AssetType);
        Assert.Equal("bridge_text", recordedEdit.AssetName);
        Assert.Equal(Fixture60003TextAssetPathId, recordedEdit.PathId);
        Assert.Equal(editResult.EditedFilePath, recordedEdit.OutputFilePath);
        Assert.Null(recordedEdit.ReEncryptedProfileId);

        // Create two overlapping packages to test DetectModPackageConflicts
        string pkg1 = Path.Combine(temp.Path, "mod1.asmod");
        string pkg2 = Path.Combine(temp.Path, "mod2.asmod");
        ModPatchPackage.CreatePackage(
            gameRoot,
            new[] { new ModPatchStagedFile("fixture.bundle", editResult.EditedFilePath) },
            new ModPatchMetadata("mod.one", "Mod One", "1.0.0"),
            pkg1,
            asZipArchive: true);
        ModPatchPackage.CreatePackage(
            gameRoot,
            new[] { new ModPatchStagedFile("fixture.bundle", editResult.EditedFilePath) },
            new ModPatchMetadata("mod.two", "Mod Two", "1.0.0"),
            pkg2,
            asZipArchive: true);

        var conflicts = ModPackageUseCases.DetectModPackageConflicts(new[] { pkg1, pkg2 });
        var conflict = Assert.Single(conflicts);
        Assert.Equal("fixture.bundle", conflict.RelativePath);
        Assert.Equal(2, conflict.Packages.Count);

        // Apply & verify auto-record
        string backupRoot = Path.Combine(temp.Path, "backups");
        var apply = ModPackageUseCases.ApplyModPatchPackage(pkg1, gameRoot, backupRoot, historyStore: store);
        var recordedInstall = Assert.Single(ModPackageUseCases.LoadModHistory(store).ModInstalls);
        Assert.Equal(ModHistoryStore.StatusApplied, recordedInstall.Status);

        var liveApplied = ModPackageUseCases.VerifyModInstallOnDisk(recordedInstall, store);
        Assert.Equal(ModHistoryStore.StatusApplied, liveApplied.LiveStatus);
        Assert.True(liveApplied.CanRestoreOneClick);

        // Restore & verify auto-marked Restored
        ModPackageUseCases.RestoreModPatchPackage(apply.RestoreManifestPath, gameRoot, historyStore: store);
        var afterRestore = Assert.Single(ModPackageUseCases.LoadModHistory(store).ModInstalls);
        Assert.Equal(ModHistoryStore.StatusRestored, afterRestore.Status);
    }

    [Fact]
    public void GuiFeatureBridge_EditsEncryptedUnityFsBundle_AndRecordsReEncryptedProfileInHistory()
    {
        using var temp = new TempDir("as-bridge-enc-");
        var store = new ModHistoryStore(Path.Combine(temp.Path, "enc-history.json"));

        var profile = new DecryptionProfile
        {
            Id = "test-bridge-aes256-cbc-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "00112233445566778899AABBCCDDEEFF0102030405060708090A0B0C0D0E0F10",
            IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        byte[] plainBundleBytes = File.ReadAllBytes(FixtureBundlePath);
        string encryptedSource = Path.Combine(temp.Path, "encrypted_fixture.bundle");
        Assert.True(
            SymmetricBundleEncryptor.TryEncrypt(
                plainBundleBytes,
                profile,
                encryptedSource,
                ReadOnlySpan<byte>.Empty,
                out byte[] encryptedBytes,
                out string? encErr),
            encErr);
        Assert.False(encryptedBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));
        File.WriteAllBytes(encryptedSource, encryptedBytes);

        string replacementPath = Path.Combine(temp.Path, "enc_replacement.txt");
        const string expectedPayload = "Verified encrypted GUI bridge payload!";
        File.WriteAllText(replacementPath, expectedPayload, new UTF8Encoding(false));

        DecryptionHelper.RegisterProfile(profile);
        try
        {
            var result = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                encryptedSource,
                Fixture60003Entry,
                Fixture60003TextAssetPathId,
                replacementPath,
                Path.Combine(temp.Path, "out"),
                compression: UnityFsCompressionMode.Lz4HC,
                historyStore: store,
                projectRoot: temp.Path,
                assetName: "encrypted_text");

            Assert.True(result.IsUnityFsBundle);
            Assert.Equal(profile.Id, result.ReEncryptedProfileId);
            Assert.True(File.Exists(result.EditedFilePath));

            // Output bundle must still be encrypted on disk
            byte[] outBytes = File.ReadAllBytes(result.EditedFilePath);
            Assert.False(outBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));

            // Loading with registered profile must read back the edited TextAsset
            using (var am = new AssetsManager())
            {
                am.LoadFiles(result.EditedFilePath);
                var sf = Assert.Single(am.assetsFileList);
                var editedText = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60003TextAssetPathId);
                Assert.Equal(expectedPayload, Encoding.UTF8.GetString(editedText.m_Script));
            }

            // History store must record ReEncryptedProfileId
            var recorded = Assert.Single(store.LoadSnapshot().AssetEdits);
            Assert.Equal(profile.Id, recorded.ReEncryptedProfileId);
            Assert.Equal("encrypted_text", recorded.AssetName);
        }
        finally
        {
            DecryptionHelper.RemoveProfile(profile.Id);
        }
    }

    [Fact]
    public void FileNamePatternEncryptedBundle_SucceedsInSingleAndBatchEdits()
    {
        using var temp = new TempDir("as-enc-pattern-");
        var store = new ModHistoryStore(Path.Combine(temp.Path, "pattern-history.json"));

        // Matches only *.bundle (must NOT match the staged .bak copy).
        var profile = new DecryptionProfile
        {
            Id = "test-pattern-aes256-cbc-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "102132435465768798A9BACBDCEDFE0F102132435465768798A9BACBDCEDFE0F",
            IvHex = "0102030405060708090A0B0C0D0E0F10",
            Padding = "pkcs7",
            FileNamePattern = "*.bundle",
            ValidateUnityHeader = true
        };

        byte[] plainBundleBytes = File.ReadAllBytes(FixtureBundlePath);
        string encryptedSource = Path.Combine(temp.Path, "pattern_fixture.bundle");
        Assert.True(
            SymmetricBundleEncryptor.TryEncrypt(
                plainBundleBytes,
                profile,
                encryptedSource,
                ReadOnlySpan<byte>.Empty,
                out byte[] encryptedBytes,
                out string? encErr),
            encErr);
        File.WriteAllBytes(encryptedSource, encryptedBytes);

        string replacementPath = Path.Combine(temp.Path, "pattern_replacement.txt");
        const string singlePayload = "Single edit matched original bundle name";
        const string batchPayload = "Batch edit matched original bundle name";
        File.WriteAllText(replacementPath, singlePayload, new UTF8Encoding(false));

        DecryptionHelper.RegisterProfile(profile);
        try
        {
            var singleResult = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                encryptedSource,
                Fixture60003Entry,
                Fixture60003TextAssetPathId,
                replacementPath,
                Path.Combine(temp.Path, "single_out"),
                compression: UnityFsCompressionMode.Lz4HC,
                historyStore: store,
                projectRoot: temp.Path,
                assetName: "pattern_single");

            Assert.Equal(profile.Id, singleResult.ReEncryptedProfileId);
            Assert.True(File.Exists(singleResult.EditedFilePath));

            var batchOut = Path.Combine(temp.Path, "batch_out");
            var batchResult = AssetEditUseCases.EditBatch(
                new EditedCopyTarget
                {
                    SourceFilePath = encryptedSource,
                    ExactOutputDirectory = batchOut,
                    TreatAsBundle = true,
                    Compression = UnityFsCompressionMode.Lz4HC,
                    HistoryStore = store,
                    ProjectRoot = temp.Path
                },
                new BatchEditOperation[]
                {
                    new BatchTextAssetEdit(Fixture60003Entry, Fixture60003TextAssetPathId, Encoding.UTF8.GetBytes(batchPayload))
                });

            Assert.Equal(profile.Id, batchResult.ReEncryptedProfileId);
            Assert.True(File.Exists(batchResult.EditedFilePath));

            using var am = new AssetsManager();
            am.LoadFiles(batchResult.EditedFilePath);
            var sf = Assert.Single(am.assetsFileList);
            var editedText = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60003TextAssetPathId);
            Assert.Equal(batchPayload, Encoding.UTF8.GetString(editedText.m_Script));
        }
        finally
        {
            DecryptionHelper.RemoveProfile(profile.Id);
        }
    }

    [Fact]
    public void Cli_ModHistoryVerifyJson_AndEncryptedEdit_TrackFullLifecycleWithIsolatedDataDir()
    {
        using var temp = new TempDir("as-cli-modhist-");
        string isolatedDataDir = Directory.CreateDirectory(Path.Combine(temp.Path, "data_dir")).FullName;
        string? previousDataDir = Environment.GetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable);

        var profile = new DecryptionProfile
        {
            Id = "test-cli-aes128-ctr-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-ctr",
            KeyHex = "0F1E2D3C4B5A69788796A5B4C3D2E1F0",
            IvFromStreamPrefix = true,
            CounterStart = 1,
            CounterLittleEndian = true,
            ValidateUnityHeader = true
        };

        try
        {
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, isolatedDataDir);

            // 1. Encrypted CLI edit-text -> verifies local profile support + Re-encrypted output + history logging
            byte[] plainBundle = File.ReadAllBytes(FixtureBundlePath);
            byte[] prefixNonce = Convert.FromHexString("CAFEBABE0102030405060708090A0B0C");
            string encryptedInput = Path.Combine(temp.Path, "cli_enc.bundle");
            Assert.True(
                SymmetricBundleEncryptor.TryEncrypt(
                    plainBundle,
                    profile,
                    encryptedInput,
                    prefixNonce,
                    out byte[] encBytes,
                    out string? encErr),
                encErr);
            File.WriteAllBytes(encryptedInput, encBytes);

            string replacementFile = Path.Combine(temp.Path, "cli_payload.txt");
            File.WriteAllText(replacementFile, "CLI encrypted history payload!", new UTF8Encoding(false));

            DecryptionHelper.RegisterProfile(profile);
            string encOutDir = Path.Combine(temp.Path, "cli_enc_out");
            var editRes = RunCli("edit-text", encryptedInput, Fixture60003TextAssetPathId.ToString(), replacementFile, encOutDir,
                "--entry", Fixture60003Entry, "--compression", "lz4hc");
            Assert.True(editRes.Exit == CliRunner.ExitSuccess, editRes.Stderr);
            Assert.Contains($"Re-encrypted with profile: {profile.Id}", editRes.Stdout, StringComparison.Ordinal);

            // 2. CLI mod-pack + mod-apply -> mod-history --verify --format json shows Applied
            string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "game_orig")).FullName;
            string modRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "game_mod")).FullName;
            File.Copy(FixtureBundlePath, Path.Combine(gameRoot, "fixture.bundle"));

            string plainEditOutDir = Path.Combine(temp.Path, "plain_edit_out");
            var plainEditRes = RunCli("edit-text", Path.Combine(gameRoot, "fixture.bundle"),
                Fixture60003TextAssetPathId.ToString(), replacementFile, plainEditOutDir,
                "--entry", Fixture60003Entry, "--compression", "lz4");
            Assert.True(plainEditRes.Exit == CliRunner.ExitSuccess, plainEditRes.Stderr);
            File.Copy(Path.Combine(plainEditOutDir, "fixture.bundle"), Path.Combine(modRoot, "fixture.bundle"));

            string packagePath = Path.Combine(temp.Path, "cli-hist.asmod");
            var packRes = RunCli("mod-pack", gameRoot, modRoot, packagePath,
                "--id", "cli.hist.mod", "--name", "CLI History Mod", "--version", "1.0.0");
            Assert.True(packRes.Exit == CliRunner.ExitSuccess, packRes.Stderr);

            string backupRoot = Path.Combine(temp.Path, "backups");
            var applyRes = RunCli("mod-apply", packagePath, gameRoot, "--backup-dir", backupRoot);
            Assert.True(applyRes.Exit == CliRunner.ExitSuccess, applyRes.Stderr);

            var histApplied = RunCli("mod-history", "--verify", "--format", "json");
            Assert.True(histApplied.Exit == CliRunner.ExitSuccess, histApplied.Stderr);
            using (var doc = JsonDocument.Parse(histApplied.Stdout))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("verified").GetBoolean());
                var installs = root.GetProperty("modInstalls");
                Assert.Equal(1, installs.GetArrayLength());
                var live = installs[0].GetProperty("liveVerification");
                Assert.Equal(ModHistoryStore.StatusApplied, live.GetProperty("liveStatus").GetString());
                Assert.True(live.GetProperty("canRestoreOneClick").GetBoolean());

                var edits = root.GetProperty("assetEdits");
                Assert.True(edits.GetArrayLength() >= 2);
                Assert.Contains(
                    edits.EnumerateArray().Select(e => e.TryGetProperty("reEncryptedProfileId", out var p) ? p.GetString() : null),
                    id => string.Equals(id, profile.Id, StringComparison.Ordinal));
            }

            // 3. CLI mod-restore -> mod-history --verify --format json shows Restored
            string restoreManifest = Assert.Single(Directory.GetFiles(backupRoot, ModPatchManager.RestoreManifestFileName, SearchOption.AllDirectories));
            var restoreRes = RunCli("mod-restore", restoreManifest, gameRoot);
            Assert.True(restoreRes.Exit == CliRunner.ExitSuccess, restoreRes.Stderr);

            var histRestored = RunCli("mod-history", "--verify", "--format", "json");
            Assert.True(histRestored.Exit == CliRunner.ExitSuccess, histRestored.Stderr);
            using (var doc = JsonDocument.Parse(histRestored.Stdout))
            {
                var installs = doc.RootElement.GetProperty("modInstalls");
                Assert.Equal(1, installs.GetArrayLength());
                Assert.Equal(ModHistoryStore.StatusRestored, installs[0].GetProperty("entry").GetProperty("status").GetString());
                var live = installs[0].GetProperty("liveVerification");
                Assert.Equal(ModHistoryStore.StatusRestored, live.GetProperty("liveStatus").GetString());
                Assert.False(live.GetProperty("canRestoreOneClick").GetBoolean());
            }

            // 4. Fresh data dir + mod-history --import-backups discovers the backup manifest
            string freshDataDir = Directory.CreateDirectory(Path.Combine(temp.Path, "data_dir_import")).FullName;
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, freshDataDir);
            var importRes = RunCli("mod-history", "--import-backups", backupRoot, "--verify", "--format", "text");
            Assert.True(importRes.Exit == CliRunner.ExitSuccess, importRes.Stderr);
            Assert.Contains("Imported backup manifests: 1", importRes.Stdout, StringComparison.Ordinal);
            Assert.Contains("[Restored]", importRes.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            DecryptionHelper.RemoveProfile(profile.Id);
            Environment.SetEnvironmentVariable(DecryptionHelper.UserDataDirectoryVariable, previousDataDir);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_ExposesOpenModdingHubCommand_AndInvokesHandler()
    {
        using var vm = new MainWindowViewModel();
        int invocations = 0;
        vm.CommandHandlers.OpenModdingHubAsync = () =>
        {
            invocations++;
            return Task.CompletedTask;
        };

        Assert.NotNull(vm.OpenModdingHubCommand);
        Assert.True(vm.OpenModdingHubCommand.CanExecute(null));

        await vm.OpenModdingHubCommand.ExecuteAsync();
        Assert.Equal(1, invocations);
    }

    private static (int Exit, string Stdout, string Stderr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = CliRunner.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
