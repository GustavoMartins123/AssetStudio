#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalMiddlewareUiViewModelTests
    {
        [Fact]
        public async Task ScanDirectory_DiscoversFmodWwiseCriwareVideoAndAuxiliary_AndFiltersByModuleKindAndSearch()
        {
            string root = CreateTempDirectory();
            try
            {
                string audioDir = Path.Combine(root, "StreamingAssets", "Audio");
                string videoDir = Path.Combine(root, "StreamingAssets", "Movies");
                string locDir = Path.Combine(root, "StreamingAssets", "Localization");
                Directory.CreateDirectory(audioDir);
                Directory.CreateDirectory(videoDir);
                Directory.CreateDirectory(locDir);

                File.WriteAllBytes(Path.Combine(audioDir, "Master.bank"), BuildSyntheticFmodBank());
                File.WriteAllBytes(Path.Combine(audioDir, "Combat.bnk"), BuildSyntheticWwiseBank());
                File.WriteAllBytes(Path.Combine(audioDir, "VoiceLine.wem"), BuildSyntheticPcm16Wem(48000, 1, 256, null, null));
                File.WriteAllBytes(Path.Combine(audioDir, "AtomBank.awb"), BuildSyntheticAwbArchive());
                File.WriteAllBytes(Path.Combine(videoDir, "Intro.usm"), BuildSampleUsm(
                    new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x10, 0x20, 0x30, 0x40 },
                    new byte[] { 0x50, 0x60, 0x70, 0x80 },
                    new byte[] { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 },
                    Encoding.UTF8.GetBytes("Subtitle line\n"),
                    encryptedFlag: false));
                File.WriteAllBytes(Path.Combine(videoDir, "Logo.mp4"), BuildSampleMp4(1280, 720, 1000, 2000, 60));
                File.WriteAllText(Path.Combine(locDir, "strings.csv"), "key,en\nhello,Hello World\n", Encoding.UTF8);

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root);
                Assert.NotEmpty(vm.ModuleMatrix);

                var report = await vm.ScanAsync();
                Assert.NotNull(report);
                Assert.Equal(7, vm.FilteredResources.Count);
                Assert.NotNull(vm.SelectedResource);
                Assert.False(vm.IsScanning);

                // Module filter: FMOD
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterFmod;
                Assert.Single(vm.FilteredResources);
                Assert.Equal(FmodAudioModule.DefaultModuleId, vm.FilteredResources[0].ModuleId);
                Assert.Equal(3, vm.FilteredResources[0].StreamCount);
                Assert.True(vm.FilteredResources[0].IsProtected);
                Assert.Equal("Encrypted", vm.FilteredResources[0].ProtectionBadge);
                Assert.NotEmpty(vm.SelectedResourceEvents);

                // Module filter: Wwise
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterWwise;
                Assert.Equal(2, vm.FilteredResources.Count);
                Assert.All(vm.FilteredResources, r => Assert.Equal(WwiseAudioModule.DefaultModuleId, r.ModuleId));

                // Kind filter combined with Wwise: only AudioStream (.wem)
                vm.SelectedKindFilter = nameof(ExternalResourceKind.AudioStream);
                Assert.Single(vm.FilteredResources);
                Assert.Equal("VoiceLine", vm.FilteredResources[0].DisplayName);

                // Clear filters restores full list
                vm.ClearFiltersCommand.Execute(null);
                Assert.Equal(7, vm.FilteredResources.Count);

                // Module filter: CRIWARE Audio
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterCriwareAudio;
                Assert.Single(vm.FilteredResources);
                Assert.Equal(CriwareAudioModule.DefaultModuleId, vm.FilteredResources[0].ModuleId);

                // Module filter: External Video
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterExternalVideo;
                Assert.Equal(2, vm.FilteredResources.Count);

                // Module filter: Auxiliary
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterAuxiliary;
                Assert.Single(vm.FilteredResources);

                // Search by FMOD event path
                vm.SelectedModuleFilter = ExternalMiddlewareViewModel.FilterAll;
                vm.SearchText = "hero_jump";
                Assert.Single(vm.FilteredResources);
                Assert.Equal("Master", vm.FilteredResources[0].DisplayName);

                // Non-recursive scan at root finds nothing when files are only in subdirectories
                vm.SearchText = string.Empty;
                vm.RecursiveScan = false;
                await vm.ScanAsync();
                Assert.Empty(vm.FilteredResources);
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task AudioPreview_GeneratesValidWavForDecodableStreams_AndRejectsEncryptedOrUnsupportedStreams()
        {
            string root = CreateTempDirectory();
            try
            {
                File.WriteAllBytes(Path.Combine(root, "Master.bank"), BuildSyntheticFmodBank());
                File.WriteAllBytes(Path.Combine(root, "VoiceVorbis.wem"), BuildSyntheticWwiseVorbisWem(48000, 2, 48000, 0, 0));
                File.WriteAllBytes(Path.Combine(root, "AtomBank.awb"), BuildSyntheticAwbArchive());

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root);
                await vm.ScanAsync();

                // 1. FMOD decodable PCM16 stream -> valid WAV bytes
                var fmodItem = vm.FilteredResources.Single(r => r.ModuleId == FmodAudioModule.DefaultModuleId);
                vm.SelectedResource = fmodItem;
                var pcmStream = vm.SelectedResourceStreams.Single(s => s.Name == "hero_jump");
                vm.SelectedStream = pcmStream;

                Assert.True(pcmStream.CanAudioPreview);
                Assert.True(vm.CanPlaySelectedStream);
                Assert.Equal("100..400", pcmStream.LoopText);

                var pcmPreview = await vm.PrepareAudioPreviewAsync();
                Assert.True(pcmPreview.Success, pcmPreview.ErrorMessage);
                Assert.NotNull(pcmPreview.WavBytes);
                Assert.Equal(".wav", pcmPreview.SuggestedExtension);
                Assert.True(AudioMetadataExporter.TryInspectWav(pcmPreview.WavBytes!, out var wavInfo));
                Assert.Equal(44100, wavInfo.SampleRate);
                Assert.Equal(1, wavInfo.Channels);
                Assert.True(vm.AudioDurationSeconds > 0d);

                // 2. FMOD encrypted stream -> rejected cleanly with diagnostic
                var encStream = vm.SelectedResourceStreams.Single(s => s.Name == "secret_track");
                vm.SelectedStream = encStream;
                Assert.False(encStream.CanAudioPreview);
                Assert.False(vm.CanPlaySelectedStream);
                Assert.Equal(ExternalProtectionStatus.Encrypted, encStream.ProtectionStatus);

                var encPreview = await vm.PrepareAudioPreviewAsync();
                Assert.False(encPreview.Success);
                Assert.Null(encPreview.WavBytes);
                Assert.Contains(encPreview.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

                // 3. Wwise Vorbis WEM (unsupported for managed PCM decode) -> explicit failure
                var wwiseItem = vm.FilteredResources.Single(r => r.ModuleId == WwiseAudioModule.DefaultModuleId);
                vm.SelectedResource = wwiseItem;
                var vorbisStream = Assert.Single(vm.SelectedResourceStreams);
                Assert.False(vorbisStream.IsDecodable);
                Assert.False(vorbisStream.CanAudioPreview);

                var vorbisPreview = await vm.PrepareAudioPreviewAsync();
                Assert.False(vorbisPreview.Success);
                Assert.NotEmpty(vorbisPreview.ErrorMessage ?? string.Empty);

                // 4. CRIWARE AWB ADX stream -> valid WAV bytes; HCA stream -> rejected
                var criItem = vm.FilteredResources.Single(r => r.ModuleId == CriwareAudioModule.DefaultModuleId);
                vm.SelectedResource = criItem;
                var adxStream = vm.SelectedResourceStreams.Single(s => s.Codec == "ADX");
                vm.SelectedStream = adxStream;
                Assert.True(vm.CanPlaySelectedStream);

                var adxPreview = await vm.PrepareAudioPreviewAsync();
                Assert.True(adxPreview.Success, adxPreview.ErrorMessage);
                Assert.NotNull(adxPreview.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(adxPreview.WavBytes!, out var adxWav));
                Assert.Equal(24000, adxWav.SampleRate);
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task VideoPreview_ReturnsDirectMp4Path_DemuxesUsmWithCleanup_AndRejectsEncryptedUsm()
        {
            string root = CreateTempDirectory();
            string tempPreviewDir = CreateTempDirectory();
            try
            {
                byte[] expectedVideoChunk1 = { 0x00, 0x00, 0x01, 0xB3, 0x11, 0x22, 0x33, 0x44 };
                byte[] expectedVideoChunk2 = { 0x55, 0x66, 0x77, 0x88, 0x99 };
                byte[] expectedVideoPayload = Concat(expectedVideoChunk1, expectedVideoChunk2);

                string mp4Path = Path.Combine(root, "Trailer.mp4");
                string usmPath = Path.Combine(root, "Cutscene.usm");
                string encUsmPath = Path.Combine(root, "Protected.usm");

                File.WriteAllBytes(mp4Path, BuildSampleMp4(1920, 1080, 1000, 3000, 90));
                File.WriteAllBytes(usmPath, BuildSampleUsm(
                    expectedVideoChunk1,
                    expectedVideoChunk2,
                    new byte[] { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 },
                    Encoding.UTF8.GetBytes("Caption text\n"),
                    encryptedFlag: false));
                File.WriteAllBytes(encUsmPath, BuildSampleUsm(
                    new byte[] { 0xAA, 0xBB, 0xCC, 0xDD },
                    Array.Empty<byte>(),
                    new byte[] { 0xC8, 0xC3, 0xC1, 0x00 },
                    Array.Empty<byte>(),
                    encryptedFlag: true));

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root);
                await vm.ScanAsync();
                Assert.Equal(3, vm.FilteredResources.Count);

                // 1. Standard MP4 returns source path directly
                var mp4Res = vm.FilteredResources.Single(r => r.DisplayName == "Trailer");
                vm.SelectedResource = mp4Res;
                Assert.True(vm.CanPreviewVideo);

                var mp4Prep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                Assert.True(mp4Prep.Success, mp4Prep.ErrorMessage);
                Assert.False(mp4Prep.IsTemporaryFile);
                Assert.Equal(Path.GetFullPath(mp4Path), Path.GetFullPath(mp4Prep.PreviewFilePath!));
                Assert.Equal(mp4Prep.PreviewFilePath, vm.ActiveVideoPreviewPath);

                // 2. Unencrypted USM demuxes selected video track into tempDir
                var usmRes = vm.FilteredResources.Single(r => r.DisplayName == "Cutscene");
                vm.SelectedResource = usmRes;
                var videoTrack = vm.SelectedResourceStreams.Single(s => s.StreamId == "video_00");
                vm.SelectedStream = videoTrack;
                Assert.True(videoTrack.CanVideoPreview);
                Assert.True(vm.CanPreviewVideo);

                var usmPrep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                Assert.True(usmPrep.Success, usmPrep.ErrorMessage);
                Assert.True(usmPrep.IsTemporaryFile);
                Assert.NotNull(usmPrep.PreviewFilePath);
                Assert.True(File.Exists(usmPrep.PreviewFilePath!));
                Assert.Equal(expectedVideoPayload, File.ReadAllBytes(usmPrep.PreviewFilePath!));
                Assert.Equal(usmPrep.PreviewFilePath, vm.ActiveVideoPreviewPath);

                string demuxedPath = usmPrep.PreviewFilePath!;
                string? demuxedSubDir = usmPrep.TempDirectory;

                // Subtitle track selection reports explicit unsupported track diagnostic
                var subtitleTrack = vm.SelectedResourceStreams.Single(s => s.StreamId == "subtitle_00");
                vm.SelectedStream = subtitleTrack;
                Assert.False(subtitleTrack.CanVideoPreview);
                var subPrep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                Assert.False(subPrep.Success);
                Assert.Contains(subPrep.Diagnostics, d => d.Code == "EXT_VIDEO_PREVIEW_UNSUPPORTED_TRACK");

                // Cleanup removes demuxed temporary files/directories
                vm.CleanupTempVideoPreviews();
                Assert.False(File.Exists(demuxedPath));
                if (!string.IsNullOrWhiteSpace(demuxedSubDir))
                {
                    Assert.False(Directory.Exists(demuxedSubDir));
                }

                // 3. Encrypted USM reports explicit protection diagnostic and never demuxes
                var encRes = vm.FilteredResources.Single(r => r.DisplayName == "Protected");
                vm.SelectedResource = encRes;
                Assert.False(vm.CanPreviewVideo);

                var encPrep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                Assert.False(encPrep.Success);
                Assert.Null(encPrep.PreviewFilePath);
                Assert.Null(vm.ActiveVideoPreviewPath);
                Assert.Contains(encPrep.Diagnostics, d => d.Code == "EXT_VIDEO_PREVIEW_PROTECTED");
            }
            finally
            {
                TryDeleteDirectory(root);
                TryDeleteDirectory(tempPreviewDir);
            }
        }

        [Fact]
        public async Task ExportSingleResourceAndStream_WritesDecodedAudioWithLoopRawCopyAndMetadata()
        {
            string root = CreateTempDirectory();
            string exportSingleDir = CreateTempDirectory();
            string exportStreamDir = CreateTempDirectory();
            try
            {
                File.WriteAllBytes(Path.Combine(root, "Master.bank"), BuildSyntheticFmodBank());
                File.WriteAllBytes(Path.Combine(root, "Cutscene.usm"), BuildSampleUsm(
                    new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x01, 0x02 },
                    Array.Empty<byte>(),
                    new byte[] { 0x80, 0x00, 0x00, 0x20 },
                    Array.Empty<byte>(),
                    encryptedFlag: false));

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root);
                await vm.ScanAsync();

                // Export full FMOD bank with raw copy + metadata JSON
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "Master");
                var bankSummary = await vm.ExportSelectedResourceAsync(exportSingleDir, exportRaw: true, exportMetadata: true);

                Assert.True(bankSummary.Success, bankSummary.ErrorMessage);
                Assert.Equal(1, bankSummary.SucceededResourceCount);
                Assert.Equal(0, bankSummary.FailedResourceCount);
                // 2 decodable WAVs + 1 metadata JSON + 1 raw .bank copy = 4 files; 1 encrypted stream skipped
                Assert.Equal(4, bankSummary.ExportedFileCount);
                Assert.Equal(1, bankSummary.SkippedStreamCount);
                Assert.Contains(bankSummary.ExportedFilePaths, p => p.EndsWith(".metadata.json", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(bankSummary.ExportedFilePaths, p => p.EndsWith(".bank", StringComparison.OrdinalIgnoreCase));

                // Export single looped PCM16 stream and verify WAV smpl loop chunk
                var pcmStream = vm.SelectedResourceStreams.Single(s => s.Name == "hero_jump");
                vm.SelectedStream = pcmStream;
                var streamResult = await vm.ExportSelectedStreamAsync(exportStreamDir);
                Assert.True(streamResult.Success, streamResult.ErrorMessage);
                Assert.NotNull(streamResult.OutputPath);
                Assert.True(File.Exists(streamResult.OutputPath!));
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(streamResult.OutputPath!), out var info));
                Assert.True(info.HasSmplChunk);
                Assert.Equal(100u, info.LoopStartSample);
                Assert.Equal(400u, info.LoopEndSample);

                // Encrypted stream single export must refuse cleanly
                vm.SelectedStream = vm.SelectedResourceStreams.Single(s => s.Name == "secret_track");
                var encStreamExport = await vm.ExportSelectedStreamAsync(exportStreamDir);
                Assert.False(encStreamExport.Success);
                Assert.Contains(encStreamExport.Diagnostics, d => d.Code == "EXT_EXPORT_PROTECTED");

                // Single USM stream export extracts elementary track
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "Cutscene");
                vm.SelectedStream = vm.SelectedResourceStreams.Single(s => s.StreamId == "video_00");
                var usmStreamExport = await vm.ExportSelectedStreamAsync(exportStreamDir);
                Assert.True(usmStreamExport.Success, usmStreamExport.ErrorMessage);
                Assert.NotNull(usmStreamExport.OutputPath);
                Assert.True(File.Exists(usmStreamExport.OutputPath!));
            }
            finally
            {
                TryDeleteDirectory(root);
                TryDeleteDirectory(exportSingleDir);
                TryDeleteDirectory(exportStreamDir);
            }
        }

        [Fact]
        public async Task ExportAllFiltered_IsolatesPerResourceFailuresWithoutHaltingBatch()
        {
            string root = CreateTempDirectory();
            string exportBatchDir = CreateTempDirectory();
            try
            {
                string fmodPath = Path.Combine(root, "Master.bank");
                string wwisePath = Path.Combine(root, "Combat.bnk");
                string failingPath = Path.Combine(root, "Broken.custom");

                File.WriteAllBytes(fmodPath, BuildSyntheticFmodBank());
                File.WriteAllBytes(wwisePath, BuildSyntheticWwiseBank());
                File.WriteAllBytes(failingPath, Encoding.ASCII.GetBytes("CUST0001"));

                var registry = ExternalMiddlewareRegistry.CreateDefault(new IExternalMiddlewareModule[]
                {
                    new FaultyTestMiddlewareModule()
                });

                using var vm = new ExternalMiddlewareViewModel(registry: registry, initialRootDirectory: root);
                Assert.Contains(vm.ModuleFilterOptions, m => m == "Faulty Test Plugin");
                Assert.Contains(vm.ModuleMatrix, m => m.ModuleId == "test-faulty-plugin");

                await vm.ScanAsync();
                Assert.Equal(3, vm.FilteredResources.Count);

                // Delete one valid file between scan and export to test missing-file fault isolation too
                File.Delete(wwisePath);

                var batchSummary = await vm.ExportAllFilteredAsync(exportBatchDir, exportRaw: false, exportMetadata: true);

                Assert.False(batchSummary.Success);
                Assert.Equal(3, batchSummary.ProcessedResourceCount);
                Assert.Equal(1, batchSummary.SucceededResourceCount);
                Assert.Equal(2, batchSummary.FailedResourceCount);
                Assert.Equal(2, batchSummary.Failures.Count);
                // FMOD bank still exported cleanly (2 WAVs + 1 metadata JSON = 3 files) despite both failures
                Assert.Equal(3, batchSummary.ExportedFileCount);
                Assert.All(batchSummary.ExportedFilePaths, p => Assert.True(File.Exists(p)));
            }
            finally
            {
                TryDeleteDirectory(root);
                TryDeleteDirectory(exportBatchDir);
            }
        }

        [Fact]
        public async Task ScanDirectory_ProbeUnknownExtensions_DiscoversSignatureMatchedContainer()
        {
            string root = CreateTempDirectory();
            try
            {
                File.WriteAllBytes(Path.Combine(root, "renamed_audio_blob.dat"), BuildSyntheticFmodBank());

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root);
                Assert.False(vm.ProbeUnknownExtensions);
                await vm.ScanAsync();
                Assert.Empty(vm.FilteredResources);

                vm.ProbeUnknownExtensions = true;
                await vm.ScanAsync();
                var discovered = Assert.Single(vm.FilteredResources);
                Assert.Equal(FmodAudioModule.DefaultModuleId, discovered.ModuleId);
                Assert.Equal(3, discovered.StreamCount);
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        }

        [Fact]
        public async Task VideoPreview_DisposeCleansUpUsmTempDirectory_AndRejectsNonVideoResource()
        {
            string root = CreateTempDirectory();
            string tempPreviewDir = CreateTempDirectory();
            try
            {
                File.WriteAllBytes(Path.Combine(root, "Master.bank"), BuildSyntheticFmodBank());
                File.WriteAllBytes(Path.Combine(root, "Cutscene.usm"), BuildSampleUsm(
                    new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x11, 0x22 },
                    Array.Empty<byte>(),
                    new byte[] { 0x80, 0x00, 0x00, 0x20 },
                    Array.Empty<byte>(),
                    encryptedFlag: false));

                string? demuxedPath;
                string? demuxedDir;
                using (var vm = new ExternalMiddlewareViewModel(initialRootDirectory: root))
                {
                    await vm.ScanAsync();

                    vm.SelectedResource = vm.FilteredResources.Single(r => r.ModuleId == FmodAudioModule.DefaultModuleId);
                    Assert.False(vm.CanPreviewVideo);
                    var nonVideoPrep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                    Assert.False(nonVideoPrep.Success);
                    Assert.Contains(nonVideoPrep.Diagnostics, d => d.Code == "EXT_VIDEO_PREVIEW_UNSUPPORTED");

                    vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "Cutscene");
                    vm.SelectedStream = vm.SelectedResourceStreams.Single(s => s.StreamId == "video_00");
                    var usmPrep = await vm.PrepareVideoPreviewAsync(tempPreviewDir);
                    Assert.True(usmPrep.Success, usmPrep.ErrorMessage);
                    demuxedPath = usmPrep.PreviewFilePath;
                    demuxedDir = usmPrep.TempDirectory;
                    Assert.True(File.Exists(demuxedPath!));
                }

                Assert.False(File.Exists(demuxedPath!));
                Assert.False(Directory.Exists(demuxedDir!));
            }
            finally
            {
                TryDeleteDirectory(root);
                TryDeleteDirectory(tempPreviewDir);
            }
        }

        // =====================================================================
        // Synthetic Middleware Module & Binary Fixture Builders
        // =====================================================================

        private sealed class FaultyTestMiddlewareModule :
            IExternalMiddlewareModule,
            IExternalResourceDetector,
            IExternalContainerReader,
            IExternalResourceExporter
        {
            public string ModuleId => "test-faulty-plugin";
            public string DisplayName => "Faulty Test Plugin";
            public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
                "Faulty Test Plugin",
                "MIT",
                Redistributable: true,
                RequiresExternalSdk: false,
                Notes: "Test-only module that throws during export to verify batch fault isolation.");
            public ExternalModuleCapability Capabilities =>
                ExternalModuleCapability.Detection
                | ExternalModuleCapability.ContainerInspection
                | ExternalModuleCapability.MetadataExport;
            public IExternalResourceDetector Detector => this;
            public IExternalContainerReader ContainerReader => this;
            public IExternalAudioDecoder? AudioDecoder => null;
            public IExternalResourcePreviewer? Previewer => null;
            public IExternalResourceExporter Exporter => this;
            public IReadOnlyCollection<string> SupportedExtensions { get; } = new[] { ".custom" };

            public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
            {
                if (string.Equals(ExternalDiscoveryInput.NormalizeExtension(input.FilePath), ".custom", StringComparison.OrdinalIgnoreCase))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = ModuleId,
                        FormatId = "test.custom",
                        DisplayName = "Custom Test Format",
                        Kind = ExternalResourceKind.Other,
                        Confidence = 0.99,
                        MatchedByExtension = true
                    };
                }

                return ExternalDetectionResult.NoMatch(ModuleId);
            }

            public ExternalContainerReadResult ReadContainer(
                ExternalDiscoveryInput input,
                ExternalResourceLimits limits,
                CancellationToken cancellationToken = default)
            {
                return new ExternalContainerReadResult
                {
                    Success = true,
                    Resource = new ExternalResourceDescriptor
                    {
                        ResourceId = "custom:" + input.FileName,
                        ModuleId = ModuleId,
                        FormatId = "test.custom",
                        DisplayName = Path.GetFileNameWithoutExtension(input.FileName),
                        Kind = ExternalResourceKind.Other,
                        FilePath = input.FilePath,
                        RelativePath = input.RelativePath,
                        FileSizeBytes = input.FileSizeBytes,
                        DetectionConfidence = 0.99
                    }
                };
            }

            public ExternalExportResult Export(
                ExternalDiscoveryInput input,
                ExternalResourceDescriptor descriptor,
                string outputDirectory,
                ExternalExportOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                throw new InvalidOperationException("Simulated plugin exporter failure.");
            }
        }

        private static byte[] BuildSyntheticFmodBank()
        {
            var bankGuid = new Guid("12345678-9abc-def0-1234-56789abcdef0");
            byte[] fmtPayload = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(0, 4), 144u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), 140u);

            byte[] guidPayload = bankGuid.ToByteArray();
            byte[] strPayload = Encoding.ASCII.GetBytes("event:/sfx/hero_jump\0event:/music/main_theme\0");
            byte[] listPayload = Concat(Encoding.ASCII.GetBytes("STBL"), MakeRiffChunk("STR ", strPayload));

            short[] pcmSamples = new short[512];
            for (int i = 0; i < pcmSamples.Length; i++)
            {
                pcmSamples[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 12000.0);
            }

            byte[] pcmData = new byte[pcmSamples.Length * 2];
            for (int i = 0; i < pcmSamples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcmData.AsSpan(i * 2, 2), pcmSamples[i]);
            }

            byte[] fsbPcm = BuildSingleSampleFsb5(
                UnityAudioCodec.Pcm16,
                sampleRateFreqId: 8,
                channelsBits: 0,
                sampleCount: 512,
                sampleData: pcmData,
                sampleName: "hero_jump",
                loopStart: 100,
                loopEnd: 400,
                encryptedFlag: false);

            byte[] imaBlock = new byte[36];
            BinaryPrimitives.WriteInt16LittleEndian(imaBlock.AsSpan(0, 2), 1000);
            imaBlock[2] = 10;
            byte[] fsbIma = BuildSingleSampleFsb5(
                UnityAudioCodec.ImaAdpcm,
                sampleRateFreqId: 8,
                channelsBits: 0,
                sampleCount: 65,
                sampleData: imaBlock,
                sampleName: "main_theme",
                loopStart: null,
                loopEnd: null,
                encryptedFlag: false);

            byte[] fsbEncrypted = BuildSingleSampleFsb5(
                UnityAudioCodec.Pcm16,
                sampleRateFreqId: 8,
                channelsBits: 0,
                sampleCount: 64,
                sampleData: new byte[128],
                sampleName: "secret_track",
                loopStart: null,
                loopEnd: null,
                encryptedFlag: true);

            int pad1 = (32 - (fsbPcm.Length % 32)) % 32;
            byte[] snd1Payload = Concat(fsbPcm, new byte[pad1], fsbIma);

            byte[] body = Concat(
                MakeRiffChunk("FMT ", fmtPayload),
                MakeRiffChunk("GUID", guidPayload),
                MakeRiffChunk("LIST", listPayload),
                MakeRiffChunk("SND ", snd1Payload),
                MakeRiffChunk("SND ", fsbEncrypted));

            return MakeRiffContainer("FEV ", body);
        }

        private static byte[] BuildSingleSampleFsb5(
            UnityAudioCodec codec,
            uint sampleRateFreqId,
            uint channelsBits,
            uint sampleCount,
            byte[] sampleData,
            string sampleName,
            uint? loopStart,
            uint? loopEnd,
            bool encryptedFlag)
        {
            bool hasLoop = loopStart.HasValue && loopEnd.HasValue;
            using var shMs = new MemoryStream();
            using var shWriter = new BinaryWriter(shMs);
            ulong packed = (hasLoop ? 1UL : 0UL)
                | ((ulong)(sampleRateFreqId & 0xFu) << 1)
                | ((ulong)(channelsBits & 0x3u) << 5)
                | (0UL << 7)
                | ((ulong)(sampleCount & 0x3FFFFFFFu) << 34);
            shWriter.Write(packed);
            if (hasLoop)
            {
                uint rawChunk = (3u << 25) | (8u << 1) | 0u;
                shWriter.Write(rawChunk);
                shWriter.Write(loopStart!.Value);
                shWriter.Write(loopEnd!.Value);
            }

            byte[] sampleHeaders = shMs.ToArray();
            byte[] nameBytes = Encoding.UTF8.GetBytes(sampleName + "\0");
            byte[] nameTable = new byte[4 + nameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(nameTable.AsSpan(0, 4), 4u);
            Buffer.BlockCopy(nameBytes, 0, nameTable, 4, nameBytes.Length);

            byte[] header = new byte[60];
            header[0] = (byte)'F';
            header[1] = (byte)'S';
            header[2] = (byte)'B';
            header[3] = (byte)'5';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)sampleHeaders.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), (uint)nameTable.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), (uint)sampleData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)codec);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32, 4), encryptedFlag ? 1u : 0u);

            return Concat(header, sampleHeaders, nameTable, sampleData);
        }

        private static byte[] BuildSyntheticWwiseBank()
        {
            const uint bankId = 0x11223344u;
            byte[] bkhd = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(16, 4), 777u);

            byte[] wem1 = BuildSyntheticPcm16Wem(48000, 2, 256, loopStart: 32, loopEnd: 200);
            byte[] didx = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), 1001u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)wem1.Length);

            byte[] nameUtf8 = Encoding.UTF8.GetBytes("CombatBank");
            using var stidMs = new MemoryStream();
            using var sw = new BinaryWriter(stidMs);
            sw.Write(1u);
            sw.Write(1u);
            sw.Write(bankId);
            sw.Write((byte)nameUtf8.Length);
            sw.Write(nameUtf8);

            return Concat(
                MakeWwiseChunk("BKHD", bkhd),
                MakeWwiseChunk("DIDX", didx),
                MakeWwiseChunk("DATA", wem1),
                MakeWwiseChunk("STID", stidMs.ToArray()));
        }

        private static byte[] BuildSyntheticPcm16Wem(int sampleRate, int channels, int frames, uint? loopStart, uint? loopEnd)
        {
            short[] samples = new short[frames * channels];
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = (short)((i % 32) * 512);
            }

            byte[] wav = WwiseWemParser.BuildPcm16Wav(samples, sampleRate, channels);
            if (loopStart.HasValue && loopEnd.HasValue)
            {
                wav = AudioMetadataExporter.InjectWavSmplChunk(wav, loopStart.Value, loopEnd.Value, sampleRate);
            }

            return wav;
        }

        private static byte[] BuildSyntheticWwiseVorbisWem(int sampleRate, int channels, uint sampleCount, uint loopStart, uint loopEnd)
        {
            byte[] fmt = new byte[18];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);

            byte[] vorb = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(vorb.AsSpan(0, 4), sampleCount);

            byte[] body = Concat(
                MakeRiffChunk("fmt ", fmt),
                MakeRiffChunk("vorb", vorb),
                MakeRiffChunk("data", new byte[64]));

            byte[] wem = MakeRiffContainer("WAVE", body);
            if (loopEnd > loopStart)
            {
                wem = AudioMetadataExporter.InjectWavSmplChunk(wem, loopStart, loopEnd, sampleRate);
            }

            return wem;
        }

        private static byte[] BuildSyntheticAwbArchive()
        {
            byte[] adxEntry = BuildAdxStream(version: 3, channels: 1, sampleRate: 24000, totalSamples: 128, encrypted: false);
            byte[] hcaEntry = BuildHcaStream(channels: 2, sampleRate: 48000, frameCount: 4, cipherType: 1);
            return BuildAfs2Archive(
                version: 1,
                offsetFieldSize: 4,
                idFieldSize: 2,
                alignment: 32,
                subkey: 0,
                entries: new[] { (10u, adxEntry), (20u, hcaEntry) });
        }

        private static byte[] BuildAfs2Archive(
            byte version,
            byte offsetFieldSize,
            byte idFieldSize,
            ushort alignment,
            ushort subkey,
            (uint id, byte[] payload)[] entries)
        {
            int headerAndTables = 16 + entries.Length * idFieldSize + (entries.Length + 1) * offsetFieldSize;
            int[] starts = new int[entries.Length];
            int[] ends = new int[entries.Length + 1];

            int cursor = headerAndTables;
            for (int i = 0; i < entries.Length; i++)
            {
                int aligned = alignment > 1 ? ((cursor + alignment - 1) / alignment) * alignment : cursor;
                starts[i] = aligned;
                ends[i] = i == 0 ? headerAndTables : ends[i];
                cursor = aligned + entries[i].payload.Length;
                ends[i + 1] = cursor;
            }

            byte[] result = new byte[cursor];
            result[0] = (byte)'A';
            result[1] = (byte)'F';
            result[2] = (byte)'S';
            result[3] = (byte)'2';
            result[4] = version;
            result[5] = offsetFieldSize;
            result[6] = idFieldSize;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)entries.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14, 2), subkey);

            int pos = 16;
            for (int i = 0; i < entries.Length; i++)
            {
                if (idFieldSize == 2)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)entries[i].id);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(pos, 4), entries[i].id);
                }

                pos += idFieldSize;
            }

            for (int i = 0; i <= entries.Length; i++)
            {
                uint offsetVal = i == 0 ? (uint)headerAndTables : (uint)ends[i];
                if (offsetFieldSize == 2)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)offsetVal);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(pos, 4), offsetVal);
                }

                pos += offsetFieldSize;
            }

            for (int i = 0; i < entries.Length; i++)
            {
                Buffer.BlockCopy(entries[i].payload, 0, result, starts[i], entries[i].payload.Length);
            }

            return result;
        }

        private static byte[] BuildAdxStream(byte version, byte channels, uint sampleRate, uint totalSamples, bool encrypted)
        {
            const byte blockSize = 18;
            int samplesPerBlock = (blockSize - 2) * 2;
            int blockCount = (int)((totalSamples + samplesPerBlock - 1) / samplesPerBlock);
            ushort copyrightOffset = version == 4 ? (ushort)0x3C : (ushort)0x30;
            int dataOffset = copyrightOffset + 4;
            int totalLength = dataOffset + blockCount * channels * blockSize;

            byte[] data = new byte[totalLength];
            data[0] = 0x80;
            data[1] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2, 2), copyrightOffset);
            data[4] = 3;
            data[5] = blockSize;
            data[6] = 4;
            data[7] = channels;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), totalSamples);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16, 2), 500);
            data[18] = version;
            data[19] = encrypted ? (byte)0x08 : (byte)0x00;
            Encoding.ASCII.GetBytes("(c)CRI").CopyTo(data, copyrightOffset - 2);

            int cursor = dataOffset;
            for (int blk = 0; blk < blockCount; blk++)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(cursor, 2), 100);
                    for (int i = 2; i < blockSize; i++)
                    {
                        data[cursor + i] = (byte)((i & 1) == 0 ? 0x2F : 0xE3);
                    }

                    cursor += blockSize;
                }
            }

            return data;
        }

        private static byte[] BuildHcaStream(byte channels, int sampleRate, uint frameCount, ushort cipherType)
        {
            using var ms = new MemoryStream();
            void WriteTag(string tag)
            {
                for (int i = 0; i < 4; i++)
                {
                    ms.WriteByte((byte)tag[i]);
                }
            }

            WriteTag("HCA\0");
            WriteBE16(ms, 0x0200);
            WriteBE16(ms, 0);

            WriteTag("fmt ");
            ms.WriteByte(channels);
            ms.WriteByte((byte)((sampleRate >> 16) & 0xFF));
            ms.WriteByte((byte)((sampleRate >> 8) & 0xFF));
            ms.WriteByte((byte)(sampleRate & 0xFF));
            WriteBE32(ms, frameCount);
            WriteBE16(ms, 128);
            WriteBE16(ms, 0);

            WriteTag("comp");
            WriteBE16(ms, 64);
            ms.Write(new byte[10]);

            WriteTag("ciph");
            WriteBE16(ms, cipherType);

            WriteBE16(ms, 0xBEEF);
            ushort headerSize = (ushort)ms.Position;
            ms.Write(new byte[32]);

            byte[] bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6, 2), headerSize);
            return bytes;
        }

        private static byte[] BuildSampleUsm(
            byte[] videoChunk1,
            byte[] videoChunk2,
            byte[] audioChunk1,
            byte[] subtitleChunk1,
            bool encryptedFlag)
        {
            using var ms = new MemoryStream();

            byte[] cridUtf = BuildUtfTable("CRIUSF_DIR_STREAM", new[]
            {
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["stmid"] = (CriUtfColumnType.UInt32, CriUsmParser.FourCC_CRID),
                    ["chno"] = (CriUtfColumnType.Int16, (short)-1),
                    ["filename"] = (CriUtfColumnType.String, "sample_cutscene.usm"),
                    ["filesize"] = (CriUtfColumnType.UInt32, 4096u),
                    ["avbps"] = (CriUtfColumnType.UInt32, 1_500_000u),
                    ["enc_type"] = (CriUtfColumnType.Byte, (byte)(encryptedFlag ? 1 : 0))
                },
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["stmid"] = (CriUtfColumnType.UInt32, CriUsmParser.FourCC_SFV),
                    ["chno"] = (CriUtfColumnType.Int16, (short)0),
                    ["filename"] = (CriUtfColumnType.String, "video.h264"),
                    ["filesize"] = (CriUtfColumnType.UInt32, (uint)(videoChunk1.Length + videoChunk2.Length)),
                    ["avbps"] = (CriUtfColumnType.UInt32, 1_200_000u),
                    ["enc_type"] = (CriUtfColumnType.Byte, (byte)(encryptedFlag ? 1 : 0))
                },
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["stmid"] = (CriUtfColumnType.UInt32, CriUsmParser.FourCC_SFA),
                    ["chno"] = (CriUtfColumnType.Int16, (short)0),
                    ["filename"] = (CriUtfColumnType.String, "audio.adx"),
                    ["filesize"] = (CriUtfColumnType.UInt32, (uint)audioChunk1.Length),
                    ["avbps"] = (CriUtfColumnType.UInt32, 192_000u),
                    ["enc_type"] = (CriUtfColumnType.Byte, (byte)(encryptedFlag ? 1 : 0))
                },
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["stmid"] = (CriUtfColumnType.UInt32, CriUsmParser.FourCC_SBT),
                    ["chno"] = (CriUtfColumnType.Int16, (short)0),
                    ["filename"] = (CriUtfColumnType.String, "sub_en.sbt"),
                    ["filesize"] = (CriUtfColumnType.UInt32, (uint)subtitleChunk1.Length),
                    ["avbps"] = (CriUtfColumnType.UInt32, 1000u),
                    ["enc_type"] = (CriUtfColumnType.Byte, (byte)(encryptedFlag ? 1 : 0))
                }
            });
            WriteUsmChunk(ms, "CRID", 0, CriUsmDataType.Header, cridUtf);

            byte[] sfvUtf = BuildUtfTable("VIDEO_HDRINFO", new[]
            {
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["width"] = (CriUtfColumnType.UInt32, 1280u),
                    ["height"] = (CriUtfColumnType.UInt32, 720u),
                    ["mat_width"] = (CriUtfColumnType.UInt32, 1280u),
                    ["mat_height"] = (CriUtfColumnType.UInt32, 720u),
                    ["framerate_n"] = (CriUtfColumnType.UInt32, 30000u),
                    ["framerate_d"] = (CriUtfColumnType.UInt32, 1000u),
                    ["total_frames"] = (CriUtfColumnType.UInt32, 90u),
                    ["mpeg_codec"] = (CriUtfColumnType.Byte, (byte)5)
                }
            });
            WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.Header, sfvUtf);

            byte[] sfaUtf = BuildUtfTable("AUDIO_HDRINFO", new[]
            {
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["audio_codec"] = (CriUtfColumnType.Byte, (byte)2),
                    ["sampling_rate"] = (CriUtfColumnType.UInt32, 48000u),
                    ["num_channels"] = (CriUtfColumnType.Byte, (byte)2),
                    ["total_samples"] = (CriUtfColumnType.UInt32, 144000u)
                }
            });
            WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.Header, sfaUtf);

            byte[] sbtUtf = BuildUtfTable("SUBTITLE_HDRINFO", new[]
            {
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["language"] = (CriUtfColumnType.String, "en")
                }
            });
            WriteUsmChunk(ms, "@SBT", 0, CriUsmDataType.Header, sbtUtf);

            if (videoChunk1.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk1, padding: 3);
            if (audioChunk1.Length > 0) WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.StreamData, audioChunk1, padding: 2);
            if (videoChunk2.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk2);
            if (subtitleChunk1.Length > 0) WriteUsmChunk(ms, "@SBT", 0, CriUsmDataType.StreamData, subtitleChunk1);

            WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   \0"));
            WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   \0"));
            return ms.ToArray();
        }

        private static void WriteUsmChunk(
            Stream output,
            string fourCc,
            byte channel,
            CriUsmDataType dataType,
            byte[] payload,
            ushort padding = 0)
        {
            byte[] header = new byte[32];
            Encoding.ASCII.GetBytes(fourCc, 0, 4, header, 0);
            uint chunkSize = (uint)(24 + payload.Length + padding);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), chunkSize);
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8, 2), 24);
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10, 2), padding);
            header[12] = channel;
            header[15] = (byte)dataType;

            output.Write(header, 0, header.Length);
            if (payload.Length > 0) output.Write(payload, 0, payload.Length);
            if (padding > 0) output.Write(new byte[padding], 0, padding);
        }

        private static byte[] BuildUtfTable(
            string tableName,
            IReadOnlyList<Dictionary<string, (CriUtfColumnType Type, object Value)>> rows)
        {
            var colDefs = rows[0].Select(kv => (Name: kv.Key, kv.Value.Type)).ToList();
            using var stringPool = new MemoryStream();
            var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);

            uint AddString(string s)
            {
                if (stringOffsets.TryGetValue(s, out uint existing))
                {
                    return existing;
                }

                uint pos = (uint)stringPool.Position;
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                stringPool.Write(utf8, 0, utf8.Length);
                stringPool.WriteByte(0);
                stringOffsets[s] = pos;
                return pos;
            }

            AddString("<NULL>");
            uint tableNameOffset = AddString(tableName);

            using var schemaMs = new MemoryStream();
            int rowLength = 0;
            foreach (var (name, type) in colDefs)
            {
                byte flags = (byte)((byte)type | (byte)CriUtfColumnStorage.HasName | (byte)CriUtfColumnStorage.PerRow);
                schemaMs.WriteByte(flags);
                WriteBE32(schemaMs, AddString(name));
                rowLength += type switch
                {
                    CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
                    CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
                    CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
                    _ => 8
                };
            }

            using var rowsMs = new MemoryStream();
            foreach (var row in rows)
            {
                foreach (var (name, type) in colDefs)
                {
                    object val = row[name].Value;
                    switch (type)
                    {
                        case CriUtfColumnType.Byte:
                            rowsMs.WriteByte((byte)val);
                            break;
                        case CriUtfColumnType.Int16:
                            WriteBE16(rowsMs, unchecked((ushort)(short)val));
                            break;
                        case CriUtfColumnType.UInt32:
                            WriteBE32(rowsMs, (uint)val);
                            break;
                        case CriUtfColumnType.String:
                            WriteBE32(rowsMs, AddString((string)val));
                            break;
                        default:
                            throw new NotSupportedException($"Unsupported UTF column type: {type}");
                    }
                }
            }

            byte[] schemaBytes = schemaMs.ToArray();
            byte[] rowsBytes = rowsMs.ToArray();
            byte[] strBytes = stringPool.ToArray();

            ushort rowsOffset = (ushort)(24 + schemaBytes.Length);
            uint stringsOffset = (uint)(rowsOffset + rowsBytes.Length);
            uint dataOffset = (uint)(stringsOffset + strBytes.Length);

            using var payload = new MemoryStream();
            WriteBE16(payload, 0);
            WriteBE16(payload, rowsOffset);
            WriteBE32(payload, stringsOffset);
            WriteBE32(payload, dataOffset);
            WriteBE32(payload, tableNameOffset);
            WriteBE16(payload, (ushort)colDefs.Count);
            WriteBE16(payload, (ushort)rowLength);
            WriteBE32(payload, (uint)rows.Count);
            payload.Write(schemaBytes);
            payload.Write(rowsBytes);
            payload.Write(strBytes);

            byte[] payloadBytes = payload.ToArray();
            using var final = new MemoryStream();
            final.Write(Encoding.ASCII.GetBytes("@UTF"));
            WriteBE32(final, (uint)payloadBytes.Length);
            final.Write(payloadBytes);
            return final.ToArray();
        }

        private static byte[] BuildSampleMp4(int width, int height, uint timescale, uint durationTicks, uint frameCount)
        {
            byte[] ftyp = WrapIsoBox("ftyp", Concat(
                Encoding.ASCII.GetBytes("isom"),
                BE32(0x00000200),
                Encoding.ASCII.GetBytes("isomiso2avc1mp41")));

            byte[] mvhdPayload = new byte[96];
            BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(12, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(16, 4), durationTicks);
            byte[] mvhd = WrapIsoBox("mvhd", mvhdPayload);

            byte[] videoTkhdPayload = new byte[84];
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(12, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(20, 4), durationTicks);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(76, 4), (uint)width << 16);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(80, 4), (uint)height << 16);
            byte[] videoTkhd = WrapIsoBox("tkhd", videoTkhdPayload);

            byte[] videoMdhdPayload = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(videoMdhdPayload.AsSpan(12, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(videoMdhdPayload.AsSpan(16, 4), durationTicks);
            byte[] videoMdhd = WrapIsoBox("mdhd", videoMdhdPayload);

            byte[] videoHdlrPayload = Concat(new byte[8], Encoding.ASCII.GetBytes("vide"), new byte[12], Encoding.ASCII.GetBytes("VideoHandler\0"));
            byte[] videoHdlr = WrapIsoBox("hdlr", videoHdlrPayload);

            byte[] avcEntryPayload = new byte[78];
            BinaryPrimitives.WriteUInt16BigEndian(avcEntryPayload.AsSpan(24, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(avcEntryPayload.AsSpan(26, 2), (ushort)height);
            byte[] avcEntry = WrapIsoBox("avc1", avcEntryPayload);
            byte[] videoStsd = WrapIsoBox("stsd", Concat(new byte[4], BE32(1), avcEntry));
            byte[] videoStts = WrapIsoBox("stts", Concat(new byte[4], BE32(1), BE32(frameCount), BE32(timescale / 30)));
            byte[] videoTrak = WrapIsoBox("trak", Concat(
                videoTkhd,
                WrapIsoBox("mdia", Concat(
                    videoMdhd,
                    videoHdlr,
                    WrapIsoBox("minf", WrapIsoBox("stbl", Concat(videoStsd, videoStts)))))));

            byte[] moov = WrapIsoBox("moov", Concat(mvhd, videoTrak));
            return Concat(ftyp, moov);
        }

        private static byte[] WrapIsoBox(string fourCc, byte[] payload)
        {
            byte[] box = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
            Encoding.ASCII.GetBytes(fourCc, 0, 4, box, 4);
            Buffer.BlockCopy(payload, 0, box, 8, payload.Length);
            return box;
        }

        private static byte[] MakeRiffContainer(string formType, byte[] body)
        {
            byte[] result = new byte[12 + body.Length];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(4 + body.Length));
            Encoding.ASCII.GetBytes(formType).CopyTo(result, 8);
            Buffer.BlockCopy(body, 0, result, 12, body.Length);
            return result;
        }

        private static byte[] MakeRiffChunk(string fourCc, byte[] payload)
        {
            int pad = payload.Length & 1;
            byte[] result = new byte[8 + payload.Length + pad];
            Encoding.ASCII.GetBytes(fourCc).CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)payload.Length);
            Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
            return result;
        }

        private static byte[] MakeWwiseChunk(string fourCc, byte[] payload)
        {
            byte[] result = new byte[8 + payload.Length];
            Encoding.ASCII.GetBytes(fourCc).CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)payload.Length);
            Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
            return result;
        }

        private static byte[] BE16(ushort v)
        {
            byte[] b = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            return b;
        }

        private static byte[] BE32(uint v)
        {
            byte[] b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            return b;
        }

        private static void WriteBE16(Stream s, ushort v) => s.Write(BE16(v));
        private static void WriteBE32(Stream s, uint v) => s.Write(BE32(v));

        private static byte[] Concat(params byte[][] arrays)
        {
            int total = 0;
            for (int i = 0; i < arrays.Length; i++) total += arrays[i].Length;
            byte[] result = new byte[total];
            int offset = 0;
            for (int i = 0; i < arrays.Length; i++)
            {
                Buffer.BlockCopy(arrays[i], 0, result, offset, arrays[i].Length);
                offset += arrays[i].Length;
            }

            return result;
        }

        private static string CreateTempDirectory()
        {
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_ExtUiTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
