#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ModBatchQueueAndHubTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private static readonly byte[] UnityFsPrefix = "UnityFS\0"u8.ToArray();

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    [Fact]
    public void BatchQueueServiceAndViewModels_HaveZeroAvaloniaImports()
    {
        string repoRoot = FindRepoRoot();
        string[] filesToAudit =
        {
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "ModBatchQueueService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "ModdingHubViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "MaterialEditorViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "MonoBehaviourEditorViewModel.cs")
        };

        foreach (string file in filesToAudit)
        {
            Assert.True(File.Exists(file), $"Expected source file not found: {file}");
            string source = File.ReadAllText(file);
            Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ModBatchQueueService_SingleBundleMultiAssetEdits_RepacksOnceRecordsHistoryAndVerifiesReload()
    {
        using var temp = new TempDir("as-batch-queue-single-");
        string sourceBundle = Path.Combine(temp.Path, "sample_bundle.bundle");
        File.Copy(Fixture60005Bundle, sourceBundle);
        byte[] sourceBytesBefore = File.ReadAllBytes(sourceBundle);

        long textPathId;
        long matPathId;
        long mbPathId;
        long texPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(sourceBundle);
            var sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
            mbPathId = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 2257676177298787208L).m_PathID;
            texPathId = sf.Objects.OfType<Texture2D>().First().m_PathID;
        }

        byte[] newTextBytes = Encoding.UTF8.GetBytes("Queued multi-asset single-pass text payload");
        var matSpec = new MaterialEditSpec
        {
            Colors = new Dictionary<string, UnityColor> { ["_Color"] = new UnityColor(0.25f, 0.5f, 0.75f, 1f) },
            Floats = new Dictionary<string, float> { ["_Metallic"] = 0.85f },
            CustomRenderQueue = 2650
        };
        var mbPatches = new MonoBehaviourFieldPatch[]
        {
            new("intValue", "5150"),
            new("text", "queued_mb_value")
        };
        var texSpec = Texture2DReplacementSpec.FromRgba32(
            4,
            4,
            CreateSolidRgbaPixels(4, 4, 200, 60, 40, 255),
            generateMipmaps: false,
            writeToStreamedResS: true);

        var queue = new ModBatchQueueService();
        int queueChangedEvents = 0;
        queue.QueueChanged += () => queueChangedEvents++;

        queue.Enqueue(ModBatchQueuedItem.Create(
            sourceBundle, FixtureEntry, "TextAsset", "sample_text", textPathId,
            "43 byte(s)", new BatchTextAssetEdit(FixtureEntry, textPathId, newTextBytes), temp.Path));
        queue.Enqueue(ModBatchQueuedItem.Create(
            sourceBundle, FixtureEntry, "Material", "fixture_standard", matPathId,
            "3 property/state change(s)", new BatchMaterialEdit(FixtureEntry, matPathId, matSpec), temp.Path));
        queue.Enqueue(ModBatchQueuedItem.Create(
            sourceBundle, FixtureEntry, "MonoBehaviour", "sample_mb", mbPathId,
            "2 field patch(es)", new BatchMonoBehaviourEdit(FixtureEntry, mbPathId, mbPatches), temp.Path));
        queue.Enqueue(ModBatchQueuedItem.Create(
            sourceBundle, FixtureEntry, "Texture2D", "sample_tex", texPathId,
            "4x4 RGBA32", new BatchTexture2DEdit(FixtureEntry, texPathId, texSpec), temp.Path));

        Assert.Equal(4, queue.Count);
        Assert.Equal(4, queueChangedEvents);
        Assert.Single(queue.GroupBySourceFile());

        var store = new ModHistoryStore(Path.Combine(temp.Path, "history", "mod-history.json"));
        string outputRoot = Path.Combine(temp.Path, "batch_out");

        var result = queue.ExecuteQueue(
            outputRoot,
            compression: UnityFsCompressionMode.Lz4HC,
            clearQueueOnSuccess: true,
            alsoBuildModPackage: false,
            historyStore: store);

        Assert.Equal(0, queue.Count);
        Assert.Equal(5, queueChangedEvents);
        Assert.Equal(1, result.TotalFilesRepacked);
        Assert.Equal(4, result.TotalOperationsApplied);
        Assert.Null(result.CreatedModPackagePath);

        var fileResult = Assert.Single(result.Files);
        Assert.True(fileResult.IsUnityFsBundle);
        Assert.Equal(4, fileResult.OperationCount);
        Assert.Null(fileResult.ReEncryptedProfileId);
        Assert.True(File.Exists(fileResult.EditedFilePath));
        Assert.True(File.Exists(fileResult.BackupFilePath));
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceBundle));
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(fileResult.BackupFilePath));

        var history = store.LoadSnapshot();
        Assert.Equal(4, history.AssetEdits.Count);
        Assert.Contains(history.AssetEdits, e => e.AssetType == "TextAsset" && e.PathId == textPathId);
        Assert.Contains(history.AssetEdits, e => e.AssetType == "Material" && e.PathId == matPathId);
        Assert.Contains(history.AssetEdits, e => e.AssetType == "MonoBehaviour" && e.PathId == mbPathId);
        Assert.Contains(history.AssetEdits, e => e.AssetType == "Texture2D" && e.PathId == texPathId);

        using var verifyAm = new AssetsManager();
        verifyAm.LoadFiles(fileResult.EditedFilePath);
        var sfAfter = Assert.Single(verifyAm.assetsFileList);

        Assert.Equal(newTextBytes, sfAfter.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
        var matAfter = sfAfter.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
        Assert.Equal(2650, matAfter.m_CustomRenderQueue);
        Assert.Equal(0.85f, matAfter.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
        var mbTree = sfAfter.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId).ToType()!;
        Assert.Equal(5150, Convert.ToInt32(mbTree["intValue"], CultureInfo.InvariantCulture));
        Assert.Equal("queued_mb_value", mbTree["text"]);
        var texAfter = sfAfter.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId);
        Assert.Equal(texSpec.ImageData, texAfter.image_data.GetData());
    }

    [Fact]
    public void ModBatchQueueService_EncryptedAes256CbcBundle_SinglePassDecryptEditReEncryptAndRecordsProfile()
    {
        using var temp = new TempDir("as-batch-queue-enc-");
        var profile = new DecryptionProfile
        {
            Id = "test-queue-aes256-cbc-" + Guid.NewGuid().ToString("N")[..8],
            Enabled = true,
            Algorithm = "aes-cbc",
            KeyHex = "0123456789ABCDEF0123456789ABCDEF1032547698BADCFE1032547698BADCFE",
            IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF",
            Padding = "pkcs7",
            ValidateUnityHeader = true
        };

        long textPathId;
        long matPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            var sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
        }

        byte[] plainBytes = File.ReadAllBytes(Fixture60005Bundle);
        string encryptedSource = Path.Combine(temp.Path, "encrypted_bundle.bundle");
        Assert.True(
            SymmetricBundleEncryptor.TryEncrypt(
                plainBytes,
                profile,
                encryptedSource,
                ReadOnlySpan<byte>.Empty,
                out byte[] encryptedBytes,
                out string? encErr),
            encErr);
        Assert.False(encryptedBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));
        File.WriteAllBytes(encryptedSource, encryptedBytes);

        byte[] newText = Encoding.UTF8.GetBytes("Encrypted batch queue payload!");
        var matSpec = new MaterialEditSpec { Floats = new Dictionary<string, float> { ["_Metallic"] = 0.65f } };

        var queue = new ModBatchQueueService();
        queue.Enqueue(ModBatchQueuedItem.Create(
            encryptedSource, FixtureEntry, "TextAsset", "enc_text", textPathId,
            "encrypted text edit", new BatchTextAssetEdit(FixtureEntry, textPathId, newText)));
        queue.Enqueue(ModBatchQueuedItem.Create(
            encryptedSource, FixtureEntry, "Material", "fixture_standard", matPathId,
            "1 property change", new BatchMaterialEdit(FixtureEntry, matPathId, matSpec)));

        var store = new ModHistoryStore(Path.Combine(temp.Path, "history", "enc-history.json"));

        DecryptionHelper.RegisterProfile(profile);
        try
        {
            var result = queue.ExecuteQueue(
                Path.Combine(temp.Path, "out"),
                compression: UnityFsCompressionMode.Lz4HC,
                clearQueueOnSuccess: true,
                historyStore: store);

            Assert.Equal(1, result.TotalFilesRepacked);
            Assert.Equal(2, result.TotalOperationsApplied);
            var fileResult = Assert.Single(result.Files);
            Assert.Equal(profile.Id, fileResult.ReEncryptedProfileId);

            byte[] outBytes = File.ReadAllBytes(fileResult.EditedFilePath);
            Assert.False(outBytes.AsSpan(0, UnityFsPrefix.Length).SequenceEqual(UnityFsPrefix));

            var history = store.LoadSnapshot();
            Assert.Equal(2, history.AssetEdits.Count);
            Assert.All(history.AssetEdits, e => Assert.Equal(profile.Id, e.ReEncryptedProfileId));

            using var verifyAm = new AssetsManager();
            verifyAm.LoadFiles(fileResult.EditedFilePath);
            var sfAfter = Assert.Single(verifyAm.assetsFileList);
            Assert.Equal(newText, sfAfter.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
            var matAfter = sfAfter.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
            Assert.Equal(0.65f, matAfter.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
        }
        finally
        {
            DecryptionHelper.RemoveProfile(profile.Id);
        }
    }

    [Fact]
    public void ModBatchQueueService_BuildModPackageFromQueue_AppliesAndRestoresByteExact_AndRejectsOutsideRoot()
    {
        using var temp = new TempDir("as-batch-queue-asmod-");
        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "SampleGame")).FullName;
        string bundlePath = Path.Combine(gameRoot, "Data", "Bundles", "fixture.bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(bundlePath)!);
        File.Copy(Fixture60005Bundle, bundlePath);
        string originalSha256 = ComputeSha256(bundlePath);

        long textPathId;
        long matPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(bundlePath);
            var sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
        }

        byte[] newText = Encoding.UTF8.GetBytes("Direct .asmod from Batch Queue payload");
        var matSpec = new MaterialEditSpec { CustomRenderQueue = 2777 };

        var queue = new ModBatchQueueService();
        queue.Enqueue(ModBatchQueuedItem.Create(
            bundlePath, FixtureEntry, "TextAsset", "sample_text", textPathId,
            "replace text", new BatchTextAssetEdit(FixtureEntry, textPathId, newText), gameRoot));
        queue.Enqueue(ModBatchQueuedItem.Create(
            bundlePath, FixtureEntry, "Material", "fixture_standard", matPathId,
            "render queue 2777", new BatchMaterialEdit(FixtureEntry, matPathId, matSpec), gameRoot));

        // Reject when selected game root does not contain the queued bundle
        string wrongRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "WrongGame")).FullName;
        Assert.Throws<InvalidDataException>(() => queue.ExecuteQueue(
            Path.Combine(temp.Path, "wrong_out"),
            alsoBuildModPackage: true,
            gameRootForModPackage: wrongRoot));
        Assert.Equal(2, queue.Count); // queue must remain intact on validation failure

        string outputRoot = Path.Combine(temp.Path, "pack_out");
        string packagePath = Path.Combine(outputRoot, "queued_pack.asmod");
        var metadata = new ModPatchMetadata("sample.batch.mod", "Sample Batch Mod", "1.0.0", Author: "Tester");
        var store = new ModHistoryStore(Path.Combine(temp.Path, "history", "pack-history.json"));

        var result = queue.ExecuteQueue(
            outputRoot,
            compression: UnityFsCompressionMode.Lz4HC,
            clearQueueOnSuccess: true,
            alsoBuildModPackage: true,
            gameRootForModPackage: gameRoot,
            modPackageMetadata: metadata,
            modPackageOutputPath: packagePath,
            historyStore: store);

        Assert.Equal(0, queue.Count);
        Assert.Equal(Path.GetFullPath(packagePath), result.CreatedModPackagePath);
        Assert.True(File.Exists(packagePath));
        Assert.Equal(originalSha256, ComputeSha256(bundlePath)); // original game untouched

        var compat = ModPatchManager.ValidateCompatibility(packagePath, gameRoot);
        Assert.True(compat.IsCompatible);
        Assert.Single(compat.FileStatuses);

        string backupRoot = Path.Combine(temp.Path, "backups");
        var apply = ModPatchManager.Apply(packagePath, gameRoot, backupRoot);
        Assert.NotEqual(originalSha256, ComputeSha256(bundlePath));

        using (var am = new AssetsManager())
        {
            am.LoadFiles(bundlePath);
            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(newText, sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
            Assert.Equal(2777, sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId).m_CustomRenderQueue);
        }

        var restore = ModPatchManager.Restore(apply.RestoreManifestPath, gameRoot);
        Assert.Equal(1, restore.RestoredFileCount);
        Assert.Equal(originalSha256, ComputeSha256(bundlePath));
    }

    [Fact]
    public void VisualEditors_QueueCommandAndOutcomes_WorkCleanly()
    {
        // MaterialEditorViewModel
        var matSnapshot = new MaterialEditorSnapshot(
            MaterialName: "SampleMat",
            PathId: 1001,
            Colors: new[] { new KeyValuePair<string, UnityColor>("_Color", new UnityColor(1f, 1f, 1f, 1f)) },
            Floats: new[] { new KeyValuePair<string, float>("_Metallic", 0.2f) },
            Ints: Array.Empty<KeyValuePair<string, int>>(),
            Textures: Array.Empty<MaterialEditorTextureSnapshot>(),
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: 2000,
            EnableInstancingVariants: false,
            DoubleSidedGI: false);

        var matVm = new MaterialEditorViewModel(matSnapshot);
        bool? matClosed = null;
        matVm.RequestClose += confirmed => matClosed = confirmed;

        Assert.Equal(MaterialEditorDialogOutcome.Cancelled, matVm.Outcome);
        Assert.False(matVm.QueueCommand.CanExecute(null));
        Assert.False(matVm.SaveCommand.CanExecute(null));

        matVm.Scalars.Single(s => s.PropertyName == "_Metallic").ValueText = "0.75";
        Assert.True(matVm.QueueCommand.CanExecute(null));
        Assert.True(matVm.SaveCommand.CanExecute(null));

        matVm.QueueCommand.Execute(null);
        Assert.True(matClosed);
        Assert.Equal(MaterialEditorDialogOutcome.AddToBatchQueue, matVm.Outcome);
        Assert.NotNull(matVm.ConfirmedSpec);
        Assert.Equal(0.75f, matVm.ConfirmedSpec!.Floats!["_Metallic"]);

        matVm.SaveCommand.Execute(null);
        Assert.Equal(MaterialEditorDialogOutcome.SaveImmediate, matVm.Outcome);
        Assert.NotNull(matVm.ConfirmedSpec);

        matVm.CancelCommand.Execute(null);
        Assert.False(matClosed);
        Assert.Equal(MaterialEditorDialogOutcome.Cancelled, matVm.Outcome);
        Assert.Null(matVm.ConfirmedSpec);

        // MonoBehaviourEditorViewModel
        var extraction = new MonoBehaviourFieldExtractionResult(
            new[]
            {
                new MonoBehaviourExtractedField("health", "int", "100", IsBool: false),
                new MonoBehaviourExtractedField("enabled", "bool", "true", IsBool: true)
            },
            SkippedUnsupportedCount: 0,
            WasTruncated: false);

        var mbVm = new MonoBehaviourEditorViewModel("PlayerConfig", "PlayerConfigBehaviour", 2002, extraction);
        bool? mbClosed = null;
        mbVm.RequestClose += confirmed => mbClosed = confirmed;

        Assert.Equal(MonoBehaviourEditorDialogOutcome.Cancelled, mbVm.Outcome);
        Assert.False(mbVm.QueueCommand.CanExecute(null));

        mbVm.Fields.Single(f => f.FieldPath == "health").CurrentValueText = "250";
        Assert.True(mbVm.QueueCommand.CanExecute(null));

        mbVm.QueueCommand.Execute(null);
        Assert.True(mbClosed);
        Assert.Equal(MonoBehaviourEditorDialogOutcome.AddToBatchQueue, mbVm.Outcome);
        Assert.NotNull(mbVm.ConfirmedPatches);
        Assert.Single(mbVm.ConfirmedPatches!);
        Assert.Equal("health", mbVm.ConfirmedPatches![0].FieldPath);
        Assert.Equal("250", mbVm.ConfirmedPatches[0].ValueText);

        mbVm.SaveCommand.Execute(null);
        Assert.Equal(MonoBehaviourEditorDialogOutcome.SaveImmediate, mbVm.Outcome);

        mbVm.CancelCommand.Execute(null);
        Assert.False(mbClosed);
        Assert.Equal(MonoBehaviourEditorDialogOutcome.Cancelled, mbVm.Outcome);
        Assert.Null(mbVm.ConfirmedPatches);
    }

    [Fact]
    public async Task ModdingHubViewModel_BatchQueueTab_LiveUpdatesFilterRemoveExecuteAndPackMod()
    {
        using var temp = new TempDir("as-modhub-batch-tab-");
        string gameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "SampleGame")).FullName;
        string otherRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "OtherGame")).FullName;
        string bundle1 = Path.Combine(gameRoot, "Data", "bundle_a.bundle");
        string bundle2 = Path.Combine(otherRoot, "Data", "bundle_b.bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bundle2)!);
        File.Copy(Fixture60005Bundle, bundle1);
        File.Copy(Fixture60005Bundle, bundle2);

        long textPathId;
        long matPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(bundle1);
            var sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            matPathId = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard").m_PathID;
        }

        var store = new ModHistoryStore(Path.Combine(temp.Path, "history", "hub-batch-history.json"));
        var queue = new ModBatchQueueService();

        using var vm = new ModdingHubViewModel(
            historyStore: store,
            currentProjectRoot: gameRoot,
            defaultBackupDirectory: Path.Combine(temp.Path, "backups"),
            batchQueue: queue);

        Assert.Equal(0, vm.BatchQueueCount);
        Assert.Equal("Batch Queue", vm.BatchQueueTabHeader);
        Assert.Equal("0 active mod(s) · 0 restored · 0 verified asset edit(s)", vm.SummaryBadgeText);
        Assert.False(vm.ExecuteBatchQueueCommand.CanExecute(null));
        Assert.False(vm.ExecuteBatchAndPackModCommand.CanExecute(null));
        Assert.False(vm.ClearBatchQueueCommand.CanExecute(null));

        // Tab index 2 selects Batch Queue tab
        vm.SelectedTabIndex = 2;
        Assert.True(vm.IsBatchQueueTab);
        Assert.False(vm.IsInstalledModsTab);
        Assert.False(vm.IsAssetEditsTab);

        // Compression selector mapping
        Assert.Equal(UnityFsCompressionMode.Lz4HC, vm.SelectedCompressionMode);
        vm.SelectedCompressionModeIndex = 1;
        Assert.Equal(UnityFsCompressionMode.Lz4, vm.SelectedCompressionMode);
        vm.SelectedCompressionModeIndex = 2;
        Assert.Equal(UnityFsCompressionMode.None, vm.SelectedCompressionMode);
        vm.SelectedCompressionModeIndex = 0;
        Assert.Equal(UnityFsCompressionMode.Lz4HC, vm.SelectedCompressionMode);

        // Live enqueue updates count, header, badge, and grouped summary
        var item1 = queue.Enqueue(ModBatchQueuedItem.Create(
            bundle1, FixtureEntry, "TextAsset", "dialogue_alpha", textPathId,
            "updated dialogue", new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("Hub batch text 1")), gameRoot));
        var item2 = queue.Enqueue(ModBatchQueuedItem.Create(
            bundle1, FixtureEntry, "Material", "fixture_standard", matPathId,
            "1 property change", new BatchMaterialEdit(FixtureEntry, matPathId, new MaterialEditSpec { CustomRenderQueue = 2610 }), gameRoot));
        var item3 = queue.Enqueue(ModBatchQueuedItem.Create(
            bundle2, FixtureEntry, "TextAsset", "other_dialogue", textPathId,
            "other project edit", new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("Other bundle text")), otherRoot));

        Assert.Equal(3, vm.BatchQueueCount);
        Assert.Equal(2, vm.BatchQueueFileCount);
        Assert.Equal(3, vm.FilteredBatchQueueItems.Count);
        Assert.Equal("Batch Queue (3)", vm.BatchQueueTabHeader);
        Assert.Contains("3 queued edit(s) across 2", vm.BatchQueueGroupSummaryText);
        Assert.Equal("0 active mod(s) · 0 restored · 0 edit(s) · 3 queued", vm.SummaryBadgeText);
        Assert.True(vm.ExecuteBatchQueueCommand.CanExecute(null));
        Assert.True(vm.ExecuteBatchAndPackModCommand.CanExecute(null));

        // Search and project filter
        vm.FilterToCurrentProject = true;
        Assert.Equal(2, vm.FilteredBatchQueueItems.Count);
        vm.SearchText = "fixture_standard";
        Assert.Single(vm.FilteredBatchQueueItems);
        Assert.Equal(item2.Id, vm.FilteredBatchQueueItems[0].Id);

        vm.SearchText = string.Empty;
        vm.FilterToCurrentProject = false;
        Assert.Equal(3, vm.FilteredBatchQueueItems.Count);

        // Per-item remove command removes bundle2 item
        var row3 = vm.FilteredBatchQueueItems.Single(r => r.Id == item3.Id);
        row3.RemoveCommand.Execute(null);
        Assert.Equal(2, vm.BatchQueueCount);
        Assert.Equal(1, vm.BatchQueueFileCount);
        Assert.Equal("Batch Queue (2)", vm.BatchQueueTabHeader);

        // ExecuteBatchQueueCommand headlessly
        string batchOut1 = Path.Combine(temp.Path, "hub_batch_out_1");
        string? lastMessage = null;
        vm.PickFolderAsync = (_, _) => Task.FromResult<string?>(batchOut1);
        vm.ShowMessageAsync = (_, msg) =>
        {
            lastMessage = msg;
            return Task.CompletedTask;
        };

        await vm.ExecuteBatchQueueCommand.ExecuteAsync();

        Assert.Equal(0, vm.BatchQueueCount);
        Assert.Empty(vm.FilteredBatchQueueItems);
        Assert.Equal(2, vm.FilteredAssetEdits.Count);
        Assert.NotNull(lastMessage);
        Assert.Contains("Total edits applied: 2", lastMessage);
        Assert.Contains("Files repacked (single pass per file): 1", lastMessage);

        // Re-enqueue and execute ExecuteBatchAndPackModCommand headlessly
        queue.Enqueue(ModBatchQueuedItem.Create(
            bundle1, FixtureEntry, "TextAsset", "dialogue_alpha", textPathId,
            "pack payload", new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("Hub pack .asmod payload")), gameRoot));
        Assert.Equal(1, vm.BatchQueueCount);

        string batchOut2 = Path.Combine(temp.Path, "hub_batch_out_2");
        int folderPickStep = 0;
        vm.PickFolderAsync = (_, _) =>
        {
            folderPickStep++;
            return Task.FromResult<string?>(folderPickStep == 1 ? gameRoot : batchOut2);
        };

        await vm.ExecuteBatchAndPackModCommand.ExecuteAsync();

        Assert.Equal(0, vm.BatchQueueCount);
        Assert.Equal(3, vm.FilteredAssetEdits.Count);
        var createdAsmods = Directory.GetFiles(batchOut2, "*.asmod");
        var createdAsmod = Assert.Single(createdAsmods);
        Assert.True(ModPatchManager.ValidateCompatibility(createdAsmod, gameRoot).IsCompatible);

        // ClearBatchQueueCommand with confirmation
        queue.Enqueue(ModBatchQueuedItem.Create(
            bundle1, FixtureEntry, "TextAsset", "temp_item", textPathId,
            "temporary", new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("tmp")), gameRoot));
        Assert.Equal(1, vm.BatchQueueCount);

        vm.ConfirmActionAsync = (_, _) => Task.FromResult(false);
        await vm.ClearBatchQueueCommand.ExecuteAsync();
        Assert.Equal(1, vm.BatchQueueCount);

        vm.ConfirmActionAsync = (_, _) => Task.FromResult(true);
        await vm.ClearBatchQueueCommand.ExecuteAsync();
        Assert.Equal(0, vm.BatchQueueCount);

        // Dispose unsubscribes cleanly
        vm.Dispose();
        queue.Enqueue(ModBatchQueuedItem.Create(
            bundle1, FixtureEntry, "TextAsset", "after_dispose", textPathId,
            "after dispose", new BatchTextAssetEdit(FixtureEntry, textPathId, Encoding.UTF8.GetBytes("x")), gameRoot));
        Assert.Equal(0, vm.BatchQueueCount);
    }

    private static byte[] CreateSolidRgbaPixels(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }
        return data;
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "AssetStudio.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing AssetStudio.sln.");
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix)
        {
            Path = Directory.CreateTempSubdirectory(prefix).FullName;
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
