#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Adapters;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public class GuiFeatureBridgeTests
    {
        [Fact]
        public void ExportLive2DModels_BridgeWritesReportAndHandlesEmptyInputCleanly()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "as-gui-live2d-" + Guid.NewGuid().ToString("N"));
            try
            {
                var summary = Live2DExportUseCases.ExportModels(Array.Empty<SerializedFile>(), tempDir);
                Assert.Equal(0, summary.ModelCount);
                Assert.Contains("No Live2D Cubism", summary.StatusMessage);
                Assert.True(Directory.Exists(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void CreateVerifiedTextAssetEditedCopy_RepacksRealUnityFsBundleAndCreatesExactBackup()
        {
            var repoRoot = LocateRepoRoot();
            var bundleFixture = Path.Combine(repoRoot, "AssetStudio.Tests", "Fixtures", "Unity", "6000.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
            Assert.True(File.Exists(bundleFixture), $"Missing Unity fixture: {bundleFixture}");

            string entryName;
            long textPathId;
            using (var am = new AssetsManager())
            {
                am.LoadFiles(bundleFixture);
                var sf = am.assetsFileList.First(f => f.Objects.OfType<TextAsset>().Any());
                entryName = sf.fileName;
                textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "as-gui-textedit-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                var replacementFile = Path.Combine(tempDir, "replacement.txt");
                const string expectedText = "Verified GUI TextAsset copy edit payload!";
                File.WriteAllText(replacementFile, expectedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                var outRoot = Path.Combine(tempDir, "out");
                var result = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                    bundleFixture,
                    entryName,
                    textPathId,
                    replacementFile,
                    outRoot);

                Assert.True(result.IsUnityFsBundle);
                Assert.Equal(entryName, result.SerializedEntryName);
                Assert.Equal(textPathId, result.PathId);
                Assert.True(File.Exists(result.EditedFilePath));
                Assert.True(File.Exists(result.BackupFilePath));
                Assert.Equal(File.ReadAllBytes(bundleFixture), File.ReadAllBytes(result.BackupFilePath));

                using var checkManager = new AssetsManager();
                checkManager.LoadFiles(result.EditedFilePath);
                var editedText = checkManager.assetsFileList
                    .SelectMany(f => f.Objects.OfType<TextAsset>())
                    .Single(t => t.m_PathID == textPathId);
                Assert.Equal(expectedText, Encoding.UTF8.GetString(editedText.m_Script));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void DecryptionKeyDialogViewModel_ExposesAndAppliesModularVariantAdapterSelection()
        {
            string adapterId = "test-gui-variant-" + Guid.NewGuid().ToString("N")[..8];
            var adapter = new CustomMagicEnvelopeAdapter(
                id: adapterId,
                displayName: "Synthetic Envelope Adapter",
                magic: new byte[] { 0x53, 0x59, 0x4E, 0x54 },
                payloadOffset: 16,
                adapterVersion: "1.2.0",
                supportedVersions: new AdapterVersionRange("2020.3", "6000.5"),
                priority: 120);

            string? previousSelection = DecryptionHelper.SelectedVariantAdapterId;
            try
            {
                DecryptionHelper.SelectedVariantAdapterId = null;
                DecryptionHelper.RegisterVariantAdapter(adapter);

                var ctx = new DecryptionDialogContext(
                    IsInitialLoadPrompt: false,
                    ProjectRoot: null,
                    ReadableAssetFileCount: 1,
                    EncryptedFileCount: 0,
                    CoveragePercent: 100.0,
                    DetectedBarriers: Array.Empty<StreamEncryptionBarrier>());

                var vm = new DecryptionKeyDialogViewModel(ctx);
                Assert.True(vm.HasRegisteredVariantAdapters);
                Assert.Contains(vm.VariantAdapterOptions, o => o.AdapterId == null);
                var registeredOption = Assert.Single(vm.VariantAdapterOptions, o => string.Equals(o.AdapterId, adapterId, StringComparison.Ordinal));
                Assert.Contains("Synthetic Envelope Adapter", registeredOption.DisplayLabel);
                Assert.Contains("2020.3..6000.5", registeredOption.DetailText);

                vm.SelectedVariantAdapter = registeredOption;
                Assert.Equal(adapterId, DecryptionHelper.SelectedVariantAdapterId);

                // Reset back to Auto
                vm.SelectedVariantAdapter = vm.VariantAdapterOptions[0];
                Assert.Null(DecryptionHelper.SelectedVariantAdapterId);
            }
            finally
            {
                DecryptionHelper.UnregisterVariantAdapter(adapterId);
                DecryptionHelper.SelectedVariantAdapterId = previousSelection;
            }
        }

        [Fact]
        public async Task MainWindowViewModel_HeadlessLive2DAndTextAssetEditCommands_InvokeHandlersCleanly()
        {
            using var vm = new MainWindowViewModel();
            int live2dCalls = 0;
            int editCalls = 0;
            vm.CommandHandlers.ExportLive2DModelsAsync = () =>
            {
                live2dCalls++;
                return Task.CompletedTask;
            };
            vm.CommandHandlers.EditSelectedTextAssetCopyAsync = () =>
            {
                editCalls++;
                return Task.CompletedTask;
            };

            await vm.ExportLive2DModelsCommand.ExecuteAsync();
            await vm.EditSelectedTextAssetCopyCommand.ExecuteAsync();

            Assert.Equal(1, live2dCalls);
            Assert.Equal(1, editCalls);
        }

        private static string LocateRepoRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current != null)
            {
                if (File.Exists(Path.Combine(current.FullName, "AssetStudio.sln"))
                    || File.Exists(Path.Combine(current.FullName, "AssetStudio.Tests", "AssetStudio.Tests.csproj")))
                {
                    return current.FullName;
                }
                current = current.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate repository root.");
        }
    }
}
