#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.CLI;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ExternalMiddlewareCliAndUseCaseTests
{
    [Fact]
    public void UseCases_ListModules_ReturnsBuiltInModulesDeterministically()
    {
        var useCases = new ExternalMiddlewareUseCases();
        Assert.Empty(useCases.StartupDiagnostics);

        var modules = useCases.ListModules();
        Assert.True(modules.Count >= 5);

        string[] ids = modules.Select(m => m.ModuleId).ToArray();
        string[] sortedIds = ids.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ThenBy(id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(sortedIds, ids);

        Assert.Contains(modules, m => m.ModuleId == FmodAudioModule.DefaultModuleId && m.HasAudioDecoder && m.HasPreviewer);
        Assert.Contains(modules, m => m.ModuleId == WwiseAudioModule.DefaultModuleId && m.HasAudioDecoder && m.HasPreviewer);
        Assert.Contains(modules, m => m.ModuleId == CriwareAudioModule.DefaultModuleId && m.HasAudioDecoder && m.HasPreviewer);
        Assert.Contains(modules, m => m.ModuleId == ExternalVideoModule.DefaultModuleId && m.HasContainerReader && m.HasExporter);
    }

    [Fact]
    public void UseCases_ScanDirectory_DiscoversAllMiddlewareFormatsWithSummaryAndAssociations()
    {
        string tempDir = CreateTempDir();
        try
        {
            string streamingAudioDir = Path.Combine(tempDir, "StreamingAssets", "Audio");
            string videoDir = Path.Combine(tempDir, "Movies");
            Directory.CreateDirectory(streamingAudioDir);
            Directory.CreateDirectory(videoDir);

            File.WriteAllBytes(Path.Combine(streamingAudioDir, "Master.bank"), BuildSyntheticFmodBank());
            File.WriteAllBytes(Path.Combine(streamingAudioDir, "Combat.bnk"), BuildSyntheticWwiseBank());
            File.WriteAllBytes(Path.Combine(streamingAudioDir, "Standalone.wem"), BuildSyntheticPcm16Wem(48000, 1, 256, 16, 200));
            WriteSyntheticCriwareAcbAndAwb(streamingAudioDir, "DemoBank");
            File.WriteAllBytes(Path.Combine(videoDir, "Intro.usm"), BuildSampleUsm(new byte[] { 0x00, 0x00, 0x01, 0xB3, 0xAA, 0xBB }, new byte[] { 0xCC, 0xDD }, new byte[] { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 }, encryptedFlag: false));
            File.WriteAllBytes(Path.Combine(videoDir, "Trailer.mp4"), BuildSampleMp4(1280, 720, 1000, 3000, 90));
            File.WriteAllBytes(Path.Combine(tempDir, "TopLevel.wem"), BuildSyntheticPcm16Wem(44100, 1, 128, null, null));
            File.WriteAllBytes(Path.Combine(tempDir, "HiddenBank.dat"), BuildSyntheticFmodBank());

            using var assetsManager = CreateAssetsManagerWithTextAsset(
                "AudioManifest",
                "{ \"banks\": [ \"StreamingAssets/Audio/Master.bank\", \"StreamingAssets/Audio/DemoBank.acb\" ] }");

            var useCases = new ExternalMiddlewareUseCases();

            var fullScan = useCases.ScanDirectory(tempDir, new ExternalScanOptions { Recursive = true, ProbeUnknownExtensions = false }, assetsManager);

            Assert.Equal(8, fullScan.ResourceCount); // bank, bnk, 2 wem, acb, awb, usm, mp4
            Assert.Equal(0, fullScan.FailedInspectionCount);
            Assert.True(fullScan.TotalStreamCount >= 10);
            Assert.True(fullScan.DecodableStreamCount >= 6);
            Assert.True(fullScan.EncryptedResourceCount >= 2); // FMOD bank + CRIWARE ACB have encrypted streams
            Assert.Equal(1, fullScan.ResourceCountsByModule[FmodAudioModule.DefaultModuleId]);
            Assert.Equal(3, fullScan.ResourceCountsByModule[WwiseAudioModule.DefaultModuleId]);
            Assert.Equal(2, fullScan.ResourceCountsByModule[CriwareAudioModule.DefaultModuleId]);
            Assert.Equal(2, fullScan.ResourceCountsByModule[ExternalVideoModule.DefaultModuleId]);

            Assert.NotNull(fullScan.AssociationReport);
            Assert.Equal(1, fullScan.AssociationReport!.InspectedUnityAssetCount);
            Assert.True(fullScan.AssociationReport.TotalAssociations >= 2);
            Assert.True(fullScan.AssociationReport.AssociatedResourceCount >= 2);

            var masterBank = fullScan.Resources.Single(r => string.Equals(r.RelativePath, "StreamingAssets/Audio/Master.bank", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(masterBank.Associations);

            var topOnlyScan = useCases.ScanDirectory(tempDir, new ExternalScanOptions { Recursive = false, ProbeUnknownExtensions = false });
            Assert.Null(topOnlyScan.AssociationReport);
            Assert.Single(topOnlyScan.Resources);
            Assert.Equal("TopLevel", topOnlyScan.Resources[0].DisplayName);

            var probeScan = useCases.ScanDirectory(tempDir, new ExternalScanOptions { Recursive = false, ProbeUnknownExtensions = true });
            Assert.Equal(2, probeScan.ResourceCount);
            Assert.Contains(probeScan.Resources, r => r.RelativePath == "HiddenBank.dat" && r.ModuleId == FmodAudioModule.DefaultModuleId);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void UseCases_CreateAudioPreview_DecodesFmodWwiseAndCriware_AndProtectsEncrypted()
    {
        string tempDir = CreateTempDir();
        try
        {
            string fmodPath = Path.Combine(tempDir, "Master.bank");
            string wemPath = Path.Combine(tempDir, "Voice.wem");
            File.WriteAllBytes(fmodPath, BuildSyntheticFmodBank());
            File.WriteAllBytes(wemPath, BuildSyntheticPcm16Wem(48000, 2, 480, 10, 400));
            string acbPath = WriteSyntheticCriwareAcbAndAwb(tempDir, "CueBank");

            var useCases = new ExternalMiddlewareUseCases();

            var fmodInspect = useCases.InspectFile(fmodPath, tempDir);
            Assert.True(fmodInspect.Success);
            var fmodPcm = fmodInspect.Resource!.Streams.Single(s => s.Name == "hero_jump");
            var fmodEncrypted = fmodInspect.Resource.Streams.Single(s => s.Name == "secret_track");

            var fmodPreview = useCases.CreateAudioPreview(fmodInspect.Resource, fmodPcm, new ExternalPreviewOptions { MaxDurationSeconds = 0.005, MaxPreviewBytes = 4096 });
            Assert.True(fmodPreview.Success, fmodPreview.ErrorMessage);
            Assert.NotNull(fmodPreview.WavBytes);
            Assert.True(fmodPreview.IsTruncated);
            Assert.True(AudioMetadataExporter.TryInspectWav(fmodPreview.WavBytes!, out var fmodWav));
            Assert.Equal(44100, fmodWav.SampleRate);

            var encPreview = useCases.CreateAudioPreview(fmodInspect.Resource, fmodEncrypted);
            Assert.False(encPreview.Success);
            Assert.Contains(encPreview.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

            var wemInspect = useCases.InspectFile(wemPath, tempDir);
            Assert.True(wemInspect.Success);
            var wemPreview = useCases.CreateAudioPreview(wemInspect.Resource!, wemInspect.Resource!.Streams[0]);
            Assert.True(wemPreview.Success, wemPreview.ErrorMessage);
            Assert.True(AudioMetadataExporter.TryInspectWav(wemPreview.WavBytes!, out var wemWav));
            Assert.Equal(48000, wemWav.SampleRate);
            Assert.Equal(2, wemWav.Channels);

            var acbInspect = useCases.InspectFile(acbPath, tempDir);
            Assert.True(acbInspect.Success);
            var adxStream = acbInspect.Resource!.Streams.Single(s => s.Codec == "ADX");
            var adxPreview = useCases.CreateAudioPreview(acbInspect.Resource, adxStream);
            Assert.True(adxPreview.Success, adxPreview.ErrorMessage);
            Assert.True(AudioMetadataExporter.TryInspectWav(adxPreview.WavBytes!, out var adxWav));
            Assert.Equal(44100, adxWav.SampleRate);
            Assert.Equal(2, adxWav.Channels);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void UseCases_PrepareVideoPreviewFile_HandlesMp4Direct_UsmDemux_AndEncryptedUsmRefusal()
    {
        string tempDir = CreateTempDir();
        try
        {
            string mp4Path = Path.Combine(tempDir, "Cutscene.mp4");
            string usmPath = Path.Combine(tempDir, "Opening.usm");
            string encryptedUsmPath = Path.Combine(tempDir, "Protected.usm");
            string wemPath = Path.Combine(tempDir, "NotVideo.wem");
            string previewTempDir = Path.Combine(tempDir, "preview_tmp");
            Directory.CreateDirectory(previewTempDir);

            byte[] videoChunk1 = { 0x00, 0x00, 0x01, 0xB3, 0x11, 0x22, 0x33, 0x44 };
            byte[] videoChunk2 = { 0x55, 0x66, 0x77, 0x88, 0x99 };
            byte[] audioChunk = { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02, 0x00, 0x00, 0xBB, 0x80, 0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x03, 0x00 };

            File.WriteAllBytes(mp4Path, BuildSampleMp4(1920, 1080, 1000, 4000, 120));
            File.WriteAllBytes(usmPath, BuildSampleUsm(videoChunk1, videoChunk2, audioChunk, encryptedFlag: false));
            File.WriteAllBytes(encryptedUsmPath, BuildSampleUsm(videoChunk1, Array.Empty<byte>(), audioChunk, encryptedFlag: true));
            File.WriteAllBytes(wemPath, BuildSyntheticPcm16Wem(44100, 1, 64, null, null));

            var useCases = new ExternalMiddlewareUseCases();

            // 1. Standard MP4 returns original file path directly without copying.
            var mp4Desc = useCases.InspectFile(mp4Path, tempDir).Resource!;
            var mp4Preview = useCases.PrepareVideoPreviewFile(mp4Desc, stream: null, previewTempDir);
            Assert.True(mp4Preview.Success, mp4Preview.ErrorMessage);
            Assert.False(mp4Preview.IsTemporaryFile);
            Assert.Equal(Path.GetFullPath(mp4Path), mp4Preview.PreviewFilePath);
            Assert.Empty(Directory.GetFiles(previewTempDir));

            // 2. CRIWARE USM demuxes default video elementary stream into temp directory.
            var usmDesc = useCases.InspectFile(usmPath, tempDir).Resource!;
            var usmVideoPreview = useCases.PrepareVideoPreviewFile(usmDesc, stream: null, previewTempDir);
            Assert.True(usmVideoPreview.Success, usmVideoPreview.ErrorMessage);
            Assert.True(usmVideoPreview.IsTemporaryFile);
            Assert.Equal("video_00", usmVideoPreview.TrackId);
            Assert.NotNull(usmVideoPreview.PreviewFilePath);
            Assert.True(File.Exists(usmVideoPreview.PreviewFilePath!));
            Assert.Equal(Concat(videoChunk1, videoChunk2), File.ReadAllBytes(usmVideoPreview.PreviewFilePath!));

            // 3. CRIWARE USM with explicit audio track demuxes that audio track.
            var usmAudioTrack = usmDesc.Streams.Single(s => s.Id == "audio_00");
            var usmAudioPreview = useCases.PrepareVideoPreviewFile(usmDesc, usmAudioTrack, previewTempDir);
            Assert.True(usmAudioPreview.Success, usmAudioPreview.ErrorMessage);
            Assert.True(usmAudioPreview.IsTemporaryFile);
            Assert.Equal("audio_00", usmAudioPreview.TrackId);
            Assert.Equal(audioChunk, File.ReadAllBytes(usmAudioPreview.PreviewFilePath!));

            // 4. Encrypted CRIWARE USM refuses extraction without bypassing encryption.
            string encTempDir = Path.Combine(tempDir, "enc_tmp");
            Directory.CreateDirectory(encTempDir);
            var encUsmDesc = useCases.InspectFile(encryptedUsmPath, tempDir).Resource!;
            var encPreview = useCases.PrepareVideoPreviewFile(encUsmDesc, stream: null, encTempDir);
            Assert.False(encPreview.Success);
            Assert.True(encPreview.IsProtectedOrEncrypted);
            Assert.NotEmpty(encPreview.Diagnostics);
            Assert.Empty(Directory.GetFiles(encTempDir));

            // 5. Audio resource returns clear unsupported diagnostic.
            var wemDesc = useCases.InspectFile(wemPath, tempDir).Resource!;
            var wemVideoPreview = useCases.PrepareVideoPreviewFile(wemDesc, stream: null, previewTempDir);
            Assert.False(wemVideoPreview.Success);
            Assert.Contains(wemVideoPreview.Diagnostics, d => d.Code == "EXT_VIDEO_PREVIEW_UNSUPPORTED");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void UseCases_ExportBatch_IsolatesFailures_ReportsProgress_AndWritesDeterministicManifest()
    {
        string tempDir = CreateTempDir();
        try
        {
            string inputDir = Path.Combine(tempDir, "in");
            Directory.CreateDirectory(inputDir);

            string fmodPath = Path.Combine(inputDir, "Master.bank");
            string wemPath = Path.Combine(inputDir, "Sound.wem");
            string usmPath = Path.Combine(inputDir, "Clip.usm");
            File.WriteAllBytes(fmodPath, BuildSyntheticFmodBank());
            File.WriteAllBytes(wemPath, BuildSyntheticPcm16Wem(48000, 1, 128, null, null));
            File.WriteAllBytes(usmPath, BuildSampleUsm(new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x01, 0x02 }, Array.Empty<byte>(), new byte[] { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 }, encryptedFlag: false));

            var useCases = new ExternalMiddlewareUseCases();
            var fmodDesc = useCases.InspectFile(fmodPath, inputDir).Resource!;
            var wemDesc = useCases.InspectFile(wemPath, inputDir).Resource!;
            var usmDesc = useCases.InspectFile(usmPath, inputDir).Resource!;
            var missingDesc = new ExternalResourceDescriptor
            {
                ResourceId = "missing.bank",
                ModuleId = FmodAudioModule.DefaultModuleId,
                FormatId = FmodAudioModule.BankFormatId,
                DisplayName = "MissingBank",
                Kind = ExternalResourceKind.AudioBank,
                FilePath = Path.Combine(inputDir, "DoesNotExist.bank"),
                RelativePath = "DoesNotExist.bank"
            };

            var batchInput = new[] { fmodDesc, missingDesc, wemDesc, usmDesc };
            var progressEvents = new List<ExternalBatchExportProgress>();
            var progress = new ImmediateProgress<ExternalBatchExportProgress>(p => progressEvents.Add(p));

            string out1 = Path.Combine(tempDir, "out1");
            string out2 = Path.Combine(tempDir, "out2");

            var result1 = useCases.ExportBatch(batchInput, out1, new ExternalExportOptions { WriteMetadataSidecar = true }, progress);
            var result2 = useCases.ExportBatch(batchInput, out2, new ExternalExportOptions { WriteMetadataSidecar = true });

            Assert.False(result1.Success);
            Assert.Equal(3, result1.SucceededCount);
            Assert.Equal(1, result1.FailedCount);
            Assert.True(result1.TotalFilesExported >= 7);
            Assert.Equal(4, result1.PerResourceResults.Count);
            Assert.Equal(4, progressEvents.Count);
            Assert.Equal(new[] { 1, 2, 3, 4 }, progressEvents.Select(p => p.CompletedCount).ToArray());
            Assert.False(progressEvents[1].LastResourceSucceeded);
            Assert.True(progressEvents[2].LastResourceSucceeded);
            Assert.True(progressEvents[3].LastResourceSucceeded);

            Assert.NotNull(result1.ManifestPath);
            Assert.NotNull(result2.ManifestPath);
            Assert.True(File.Exists(result1.ManifestPath!));
            Assert.True(File.Exists(result2.ManifestPath!));

            string manifest1 = File.ReadAllText(result1.ManifestPath!);
            string manifest2 = File.ReadAllText(result2.ManifestPath!);
            Assert.DoesNotContain("\r", manifest1);
            Assert.Equal(manifest1, manifest2);

            using var doc = JsonDocument.Parse(manifest1);
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("succeededCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
            Assert.Equal(4, doc.RootElement.GetProperty("resources").GetArrayLength());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Cli_MiddlewareModules_TextJsonHelpAndInvalidArgs()
    {
        var helpOut = new StringWriter();
        Assert.True(CliExternalMiddlewareCommands.TryPrintCommandHelp("middleware-modules", helpOut));
        Assert.Contains("middleware-modules", helpOut.ToString(), StringComparison.Ordinal);
        Assert.True(CliExternalMiddlewareCommands.TryPrintCommandHelp("middleware-scan", new StringWriter()));
        Assert.True(CliExternalMiddlewareCommands.TryPrintCommandHelp("middleware-inspect", new StringWriter()));
        Assert.True(CliExternalMiddlewareCommands.TryPrintCommandHelp("middleware-export", new StringWriter()));
        Assert.False(CliExternalMiddlewareCommands.TryPrintCommandHelp("unknown-command", new StringWriter()));

        Assert.False(CliExternalMiddlewareCommands.TryDispatch("not-a-middleware-cmd", Array.Empty<string>(), new StringWriter(), new StringWriter(), CancellationToken.None, out _));

        // --help via TryDispatch
        var dispatchHelpOut = new StringWriter();
        Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-modules", new[] { "--help" }, dispatchHelpOut, new StringWriter(), CancellationToken.None, out int helpExit));
        Assert.Equal(CliRunner.ExitSuccess, helpExit);
        Assert.Contains("--format", dispatchHelpOut.ToString(), StringComparison.Ordinal);

        // Text output
        var textOut = new StringWriter();
        var textErr = new StringWriter();
        Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-modules", Array.Empty<string>(), textOut, textErr, CancellationToken.None, out int textExit));
        Assert.Equal(CliRunner.ExitSuccess, textExit);
        Assert.Empty(textErr.ToString());
        Assert.Contains(FmodAudioModule.DefaultModuleId, textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains(WwiseAudioModule.DefaultModuleId, textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains(CriwareAudioModule.DefaultModuleId, textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains(ExternalVideoModule.DefaultModuleId, textOut.ToString(), StringComparison.Ordinal);

        // JSON output
        var jsonOut = new StringWriter();
        var jsonErr = new StringWriter();
        Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-modules", new[] { "--format", "json" }, jsonOut, jsonErr, CancellationToken.None, out int jsonExit));
        Assert.Equal(CliRunner.ExitSuccess, jsonExit);
        Assert.Empty(jsonErr.ToString());
        using var parsed = JsonDocument.Parse(jsonOut.ToString());
        Assert.True(parsed.RootElement.GetProperty("moduleCount").GetInt32() >= 5);
        var modIds = parsed.RootElement.GetProperty("modules").EnumerateArray().Select(e => e.GetProperty("moduleId").GetString()).ToArray();
        Assert.Contains(FmodAudioModule.DefaultModuleId, modIds);
        Assert.Contains(WwiseAudioModule.DefaultModuleId, modIds);
        Assert.Contains(CriwareAudioModule.DefaultModuleId, modIds);
        Assert.Contains(ExternalVideoModule.DefaultModuleId, modIds);

        // Invalid option
        var badErr = new StringWriter();
        Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-modules", new[] { "--bogus" }, new StringWriter(), badErr, CancellationToken.None, out int badExit));
        Assert.Equal(CliRunner.ExitInvalidArguments, badExit);
        Assert.Contains("Unknown option", badErr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_MiddlewareScan_SupportsTextJsonJsonl_NoRecursive_AndProbeUnknown()
    {
        string tempDir = CreateTempDir();
        try
        {
            string subDir = Path.Combine(tempDir, "Nested");
            Directory.CreateDirectory(subDir);

            File.WriteAllBytes(Path.Combine(tempDir, "Top.bank"), BuildSyntheticFmodBank());
            File.WriteAllBytes(Path.Combine(tempDir, "Hidden.dat"), BuildSyntheticWwiseBank());
            File.WriteAllBytes(Path.Combine(subDir, "Voice.wem"), BuildSyntheticPcm16Wem(48000, 1, 128, null, null));
            WriteSyntheticCriwareAcbAndAwb(subDir, "NestedCri");
            File.WriteAllBytes(Path.Combine(subDir, "Movie.usm"), BuildSampleUsm(new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x10 }, Array.Empty<byte>(), Array.Empty<byte>(), encryptedFlag: false));
            File.WriteAllBytes(Path.Combine(subDir, "Clip.mp4"), BuildSampleMp4(640, 360, 1000, 2000, 60));

            // 1. Text scan (recursive)
            var textOut = new StringWriter();
            var textErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir }, textOut, textErr, CancellationToken.None, out int textExit));
            Assert.Equal(CliRunner.ExitSuccess, textExit);
            Assert.Empty(textErr.ToString());
            string text = textOut.ToString();
            Assert.Contains("Resources: 6", text, StringComparison.Ordinal);
            Assert.Contains("Top.bank", text, StringComparison.Ordinal);
            Assert.Contains("Nested/Clip.mp4", text, StringComparison.Ordinal);

            // 2. JSON scan (recursive)
            var jsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir, "--format", "json" }, jsonOut, new StringWriter(), CancellationToken.None, out int jsonExit));
            Assert.Equal(CliRunner.ExitSuccess, jsonExit);
            using (var doc = JsonDocument.Parse(jsonOut.ToString()))
            {
                Assert.Equal(6, doc.RootElement.GetProperty("resourceCount").GetInt32());
                Assert.Equal(6, doc.RootElement.GetProperty("resources").GetArrayLength());
            }

            // 3. JSONL scan
            var jsonlOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir, "--format", "jsonl" }, jsonlOut, new StringWriter(), CancellationToken.None, out int jsonlExit));
            Assert.Equal(CliRunner.ExitSuccess, jsonlExit);
            string[] lines = jsonlOut.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(6, lines.Length);
            foreach (string line in lines)
            {
                using var rowDoc = JsonDocument.Parse(line);
                Assert.Equal("ok", rowDoc.RootElement.GetProperty("status").GetString());
                Assert.False(string.IsNullOrWhiteSpace(rowDoc.RootElement.GetProperty("moduleId").GetString()));
            }

            // 4. --no-recursive excludes nested subfolder
            var nonRecOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir, "--no-recursive", "--format", "json" }, nonRecOut, new StringWriter(), CancellationToken.None, out int nonRecExit));
            Assert.Equal(CliRunner.ExitSuccess, nonRecExit);
            using (var doc = JsonDocument.Parse(nonRecOut.ToString()))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("resourceCount").GetInt32());
            }

            // 5. --no-recursive --probe-unknown detects Hidden.dat (BKHD signature)
            var probeOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir, "--no-recursive", "--probe-unknown", "--format", "json" }, probeOut, new StringWriter(), CancellationToken.None, out int probeExit));
            Assert.Equal(CliRunner.ExitSuccess, probeExit);
            using (var doc = JsonDocument.Parse(probeOut.ToString()))
            {
                Assert.Equal(2, doc.RootElement.GetProperty("resourceCount").GetInt32());
                var formats = doc.RootElement.GetProperty("resources").EnumerateArray().Select(r => r.GetProperty("formatId").GetString()).ToArray();
                Assert.Contains(WwiseAudioModule.BnkFormatId, formats);
            }

            // 6. Missing directory -> exit 1
            var missingErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { Path.Combine(tempDir, "missing_folder") }, new StringWriter(), missingErr, CancellationToken.None, out int missingExit));
            Assert.Equal(CliRunner.ExitRuntimeError, missingExit);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Cli_MiddlewareInspect_HandlesFmodWwiseCriwareUsmMp4AndCorruptFile()
    {
        string tempDir = CreateTempDir();
        try
        {
            string fmodPath = Path.Combine(tempDir, "Master.bank");
            string bnkPath = Path.Combine(tempDir, "Combat.bnk");
            string usmPath = Path.Combine(tempDir, "Movie.usm");
            string mp4Path = Path.Combine(tempDir, "Clip.mp4");
            string badPath = Path.Combine(tempDir, "Broken.bank");

            File.WriteAllBytes(fmodPath, BuildSyntheticFmodBank());
            File.WriteAllBytes(bnkPath, BuildSyntheticWwiseBank());
            string acbPath = WriteSyntheticCriwareAcbAndAwb(tempDir, "DemoCri");
            File.WriteAllBytes(usmPath, BuildSampleUsm(new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x55 }, Array.Empty<byte>(), new byte[] { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 }, encryptedFlag: false));
            File.WriteAllBytes(mp4Path, BuildSampleMp4(1280, 720, 1000, 2000, 60));
            File.WriteAllBytes(badPath, Encoding.ASCII.GetBytes("NOT_A_VALID_BANK_HEADER"));

            // FMOD text + json
            var fmodTextOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { fmodPath }, fmodTextOut, new StringWriter(), CancellationToken.None, out int fmodTextExit));
            Assert.Equal(CliRunner.ExitSuccess, fmodTextExit);
            Assert.Contains("hero_jump", fmodTextOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("event:/sfx/hero_jump", fmodTextOut.ToString(), StringComparison.Ordinal);

            var fmodJsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { fmodPath, "--format", "json" }, fmodJsonOut, new StringWriter(), CancellationToken.None, out int fmodJsonExit));
            Assert.Equal(CliRunner.ExitSuccess, fmodJsonExit);
            using (var doc = JsonDocument.Parse(fmodJsonOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.Equal(FmodAudioModule.BankFormatId, doc.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
                Assert.Equal(3, doc.RootElement.GetProperty("resource").GetProperty("streams").GetArrayLength());
            }

            // Wwise BNK json
            var bnkJsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { bnkPath, "--format", "json" }, bnkJsonOut, new StringWriter(), CancellationToken.None, out int bnkExit));
            Assert.Equal(CliRunner.ExitSuccess, bnkExit);
            using (var doc = JsonDocument.Parse(bnkJsonOut.ToString()))
            {
                Assert.Equal(WwiseAudioModule.BnkFormatId, doc.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("resource").GetProperty("streams").GetArrayLength());
            }

            // CRIWARE ACB json
            var acbJsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { acbPath, "--format", "json" }, acbJsonOut, new StringWriter(), CancellationToken.None, out int acbExit));
            Assert.Equal(CliRunner.ExitSuccess, acbExit);
            using (var doc = JsonDocument.Parse(acbJsonOut.ToString()))
            {
                Assert.Equal(CriwareAudioModule.AcbFormatId, doc.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
                Assert.Equal(3, doc.RootElement.GetProperty("resource").GetProperty("streams").GetArrayLength());
            }

            // CRIWARE USM json
            var usmJsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { usmPath, "--format", "json" }, usmJsonOut, new StringWriter(), CancellationToken.None, out int usmExit));
            Assert.Equal(CliRunner.ExitSuccess, usmExit);
            using (var doc = JsonDocument.Parse(usmJsonOut.ToString()))
            {
                Assert.Equal(ExternalVideoModule.CriUsmFormatId, doc.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("resource").GetProperty("streams").GetArrayLength());
            }

            // Standard MP4 json
            var mp4JsonOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { mp4Path, "--format", "json" }, mp4JsonOut, new StringWriter(), CancellationToken.None, out int mp4Exit));
            Assert.Equal(CliRunner.ExitSuccess, mp4Exit);
            using (var doc = JsonDocument.Parse(mp4JsonOut.ToString()))
            {
                Assert.Equal(ExternalVideoModule.IsoBmffMp4FormatId, doc.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
            }

            // Corrupt bank fails with exit 1
            var badErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { badPath }, new StringWriter(), badErr, CancellationToken.None, out int badExit));
            Assert.Equal(CliRunner.ExitRuntimeError, badExit);
            Assert.False(string.IsNullOrWhiteSpace(badErr.ToString()));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Cli_MiddlewareExport_SingleFile_DecodedStreamFilterRawAndNoMetadata()
    {
        string tempDir = CreateTempDir();
        try
        {
            string fmodPath = Path.Combine(tempDir, "Master.bank");
            string bnkPath = Path.Combine(tempDir, "Combat.bnk");
            string usmPath = Path.Combine(tempDir, "Intro.usm");
            byte[] videoChunk = { 0x00, 0x00, 0x01, 0xB3, 0xDE, 0xAD, 0xBE, 0xEF };
            byte[] audioChunk = { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02 };

            File.WriteAllBytes(fmodPath, BuildSyntheticFmodBank());
            File.WriteAllBytes(bnkPath, BuildSyntheticWwiseBank());
            string acbPath = WriteSyntheticCriwareAcbAndAwb(tempDir, "CueSet");
            File.WriteAllBytes(usmPath, BuildSampleUsm(videoChunk, Array.Empty<byte>(), audioChunk, encryptedFlag: false));

            // 1. Single FMOD bank: --stream + --no-metadata -> exports ONLY hero_jump.wav, no sidecar
            string fmodStreamOut = Path.Combine(tempDir, "out_fmod_stream");
            var fmodOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { fmodPath, "-o", fmodStreamOut, "--stream", "hero_jump", "--no-metadata", "--format", "json" },
                fmodOut,
                new StringWriter(),
                CancellationToken.None,
                out int fmodExit));
            Assert.Equal(CliRunner.ExitSuccess, fmodExit);
            using (var doc = JsonDocument.Parse(fmodOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.Equal(1, doc.RootElement.GetProperty("exportedStreamCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("exportedFileCount").GetInt32());
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("metadataSidecarPath").ValueKind);
            }
            string[] fmodFiles = Directory.GetFiles(fmodStreamOut);
            Assert.Single(fmodFiles);
            Assert.EndsWith("hero_jump.wav", fmodFiles[0], StringComparison.OrdinalIgnoreCase);
            Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(fmodFiles[0]), out var wavInfo));
            Assert.True(wavInfo.HasSmplChunk);

            // 2. Single Wwise BNK with --raw -> extracts raw .wem payloads without WAV re-encoding
            string wwiseRawOut = Path.Combine(tempDir, "out_wwise_raw");
            var wwiseOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { bnkPath, "--output", wwiseRawOut, "--raw", "--format", "json" },
                wwiseOut,
                new StringWriter(),
                CancellationToken.None,
                out int wwiseExit));
            Assert.Equal(CliRunner.ExitSuccess, wwiseExit);
            string[] rawWems = Directory.GetFiles(wwiseRawOut, "*.wem");
            Assert.Equal(2, rawWems.Length);
            Assert.All(rawWems, p => Assert.True(WwiseWemParser.HasRiffWaveSignature(File.ReadAllBytes(p))));
            Assert.Single(Directory.GetFiles(wwiseRawOut, "*.metadata.json"));

            // 3. Single CRIWARE ACB with --raw --no-metadata -> exports raw .adx and unencrypted .hca, skips encrypted HCA
            string criRawOut = Path.Combine(tempDir, "out_cri_raw");
            var criOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { acbPath, "-o", criRawOut, "--raw", "--no-metadata", "--format", "json" },
                criOut,
                new StringWriter(),
                CancellationToken.None,
                out int criExit));
            Assert.Equal(CliRunner.ExitSuccess, criExit);
            Assert.Single(Directory.GetFiles(criRawOut, "*.adx"));
            Assert.Single(Directory.GetFiles(criRawOut, "*.hca"));
            Assert.Empty(Directory.GetFiles(criRawOut, "*.metadata.json"));

            // 4. Single CRIWARE USM with --stream video_00 -> extracts only video elementary stream
            string usmOutDir = Path.Combine(tempDir, "out_usm");
            var usmTextOut = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { usmPath, "-o", usmOutDir, "--stream", "video_00", "--no-metadata" },
                usmTextOut,
                new StringWriter(),
                CancellationToken.None,
                out int usmExit));
            Assert.Equal(CliRunner.ExitSuccess, usmExit);
            string[] usmFiles = Directory.GetFiles(usmOutDir);
            Assert.Single(usmFiles);
            Assert.Equal(videoChunk, File.ReadAllBytes(usmFiles[0]));

            // 5. Missing stream filter -> exit 1
            var badStreamErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { fmodPath, "-o", Path.Combine(tempDir, "out_bad_stream"), "--stream", "nonexistent_stream" },
                new StringWriter(),
                badStreamErr,
                CancellationToken.None,
                out int badStreamExit));
            Assert.Equal(CliRunner.ExitRuntimeError, badStreamExit);

            // 6. Missing -o|--output -> exit 2
            var missingOutErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { fmodPath },
                new StringWriter(),
                missingOutErr,
                CancellationToken.None,
                out int missingOutExit));
            Assert.Equal(CliRunner.ExitInvalidArguments, missingOutExit);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Cli_MiddlewareExport_DirectoryBatch_ReturnsPartialFailureExitCode3WhenOneFileIsCorrupt()
    {
        string tempDir = CreateTempDir();
        try
        {
            string mixedDir = Path.Combine(tempDir, "mixed_project");
            string nestedDir = Path.Combine(mixedDir, "Nested");
            Directory.CreateDirectory(nestedDir);

            File.WriteAllBytes(Path.Combine(mixedDir, "Good.wem"), BuildSyntheticPcm16Wem(48000, 1, 256, null, null));
            File.WriteAllBytes(Path.Combine(mixedDir, "Corrupt.bank"), Encoding.ASCII.GetBytes("GARBAGE_NOT_AN_FMOD_BANK"));
            File.WriteAllBytes(Path.Combine(nestedDir, "Cutscene.usm"), BuildSampleUsm(new byte[] { 0x00, 0x00, 0x01, 0xB3, 0x42, 0x43 }, Array.Empty<byte>(), Array.Empty<byte>(), encryptedFlag: false));

            string outMixed = Path.Combine(tempDir, "out_mixed");
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { mixedDir, "-o", outMixed, "--format", "json" },
                stdout,
                stderr,
                CancellationToken.None,
                out int exitCode));

            Assert.Equal(CliRunner.ExitPartialFailure, exitCode);
            Assert.Contains("Corrupt.bank", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("partialFailure").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("succeededCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
            Assert.True(doc.RootElement.GetProperty("totalFilesExported").GetInt32() >= 3);

            string? manifestPath = doc.RootElement.GetProperty("manifestPath").GetString();
            Assert.False(string.IsNullOrWhiteSpace(manifestPath));
            Assert.True(File.Exists(manifestPath!));

            // Verify Good.wem was decoded to WAV and Cutscene.usm elementary stream was extracted.
            Assert.NotEmpty(Directory.GetFiles(outMixed, "*.wav", SearchOption.AllDirectories));
            Assert.NotEmpty(Directory.GetFiles(outMixed, "*.h264", SearchOption.AllDirectories));

            // Directory with ONLY corrupt file -> exit 1 (full failure, not partial).
            string allBadDir = Path.Combine(tempDir, "all_bad");
            Directory.CreateDirectory(allBadDir);
            File.WriteAllBytes(Path.Combine(allBadDir, "Broken.bank"), Encoding.ASCII.GetBytes("INVALID_BANK"));

            string outAllBad = Path.Combine(tempDir, "out_all_bad");
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { allBadDir, "-o", outAllBad },
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None,
                out int allBadExit));
            Assert.Equal(CliRunner.ExitRuntimeError, allBadExit);

            // Clean directory batch with --no-recursive succeeds with exit 0.
            string cleanDir = Path.Combine(tempDir, "clean_dir");
            string cleanSub = Path.Combine(cleanDir, "Sub");
            Directory.CreateDirectory(cleanSub);
            File.WriteAllBytes(Path.Combine(cleanDir, "RootSound.wem"), BuildSyntheticPcm16Wem(44100, 1, 128, null, null));
            File.WriteAllBytes(Path.Combine(cleanSub, "SubSound.wem"), BuildSyntheticPcm16Wem(44100, 1, 128, null, null));

            string outNonRec = Path.Combine(tempDir, "out_nonrec");
            var nonRecJson = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch(
                "middleware-export",
                new[] { cleanDir, "-o", outNonRec, "--no-recursive", "--format", "json" },
                nonRecJson,
                new StringWriter(),
                CancellationToken.None,
                out int nonRecExit));
            Assert.Equal(CliRunner.ExitSuccess, nonRecExit);
            using var nonRecDoc = JsonDocument.Parse(nonRecJson.ToString());
            Assert.Equal(1, nonRecDoc.RootElement.GetProperty("succeededCount").GetInt32());
            Assert.Equal(0, nonRecDoc.RootElement.GetProperty("failedCount").GetInt32());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Cli_MiddlewareCommands_CancellationReturnsExitCancelled130()
    {
        string tempDir = CreateTempDir();
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var scanErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-scan", new[] { tempDir }, new StringWriter(), scanErr, cts.Token, out int scanExit));
            Assert.Equal(CliRunner.ExitCancelled, scanExit);

            var exportErr = new StringWriter();
            Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-export", new[] { tempDir, "-o", Path.Combine(tempDir, "out") }, new StringWriter(), exportErr, cts.Token, out int exportExit));
            Assert.Equal(CliRunner.ExitCancelled, exportExit);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    // =========================================================================
    // Synthetic Binary Fixture Builders
    // =========================================================================

    private sealed class ImmediateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;
        public ImmediateProgress(Action<T> callback) => _callback = callback;
        public void Report(T value) => _callback(value);
    }

    private static AssetsManager CreateAssetsManagerWithTextAsset(string assetName, string utf8Content)
    {
        var manager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "sharedassets0.assets";
        sf.fullName = "sharedassets0.assets";
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();

        var textAsset = (TextAsset)RuntimeHelpers.GetUninitializedObject(typeof(TextAsset));
        textAsset.m_Name = assetName;
        textAsset.m_PathName = $"Assets/Config/{assetName}.json";
        textAsset.m_Script = Encoding.UTF8.GetBytes(utf8Content);
        textAsset.assetsFile = sf;
        textAsset.m_PathID = 1001;

        sf.Objects.Add(textAsset);
        sf.ObjectsDic[textAsset.m_PathID] = textAsset;
        manager.assetsFileList.Add(sf);
        return manager;
    }

    private static byte[] BuildSyntheticFmodBank()
    {
        var bankGuid = new Guid("12345678-9abc-def0-1234-56789abcdef0");

        byte[] fmtPayload = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(0, 4), 144u);
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), 140u);

        byte[] strPayload = Encoding.ASCII.GetBytes("event:/sfx/hero_jump\0event:/music/main_theme\0");
        byte[] listPayload = Concat(Encoding.ASCII.GetBytes("STBL"), MakeRiffChunk("STR ", strPayload));

        byte[] pcmData = new byte[512 * 2];
        for (int i = 0; i < 512; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 12000.0);
            BinaryPrimitives.WriteInt16LittleEndian(pcmData.AsSpan(i * 2, 2), sample);
        }

        byte[] fsbPcm = BuildSingleSampleFsb5(UnityAudioCodec.Pcm16, 8, 0, 512, pcmData, "hero_jump", 100, 400, false);

        byte[] imaBlock = new byte[36];
        BinaryPrimitives.WriteInt16LittleEndian(imaBlock.AsSpan(0, 2), 1000);
        imaBlock[2] = 10;
        byte[] fsbIma = BuildSingleSampleFsb5(UnityAudioCodec.ImaAdpcm, 8, 0, 65, imaBlock, "main_theme", null, null, false);

        byte[] fsbEnc = BuildSingleSampleFsb5(UnityAudioCodec.Pcm16, 8, 0, 64, new byte[128], "secret_track", null, null, true);

        int pad1 = (32 - (fsbPcm.Length % 32)) % 32;
        byte[] snd1Payload = Concat(fsbPcm, new byte[pad1], fsbIma);

        byte[] body = Concat(
            MakeRiffChunk("FMT ", fmtPayload),
            MakeRiffChunk("GUID", bankGuid.ToByteArray()),
            MakeRiffChunk("LIST", listPayload),
            MakeRiffChunk("SND ", snd1Payload),
            MakeRiffChunk("SND ", fsbEnc));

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
        Encoding.ASCII.GetBytes("FSB5", 0, 4, header, 0);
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

        byte[] wem1 = BuildSyntheticPcm16Wem(48000, 2, 256, 32, 200);
        byte[] wem2 = BuildSyntheticWwiseImaWem(44100, 1, 2);

        byte[] didx = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), 1001u);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)wem1.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(12, 4), 1002u);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(16, 4), (uint)wem1.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(20, 4), (uint)wem2.Length);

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
            MakeWwiseChunk("DATA", Concat(wem1, wem2)),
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

    private static byte[] BuildSyntheticWwiseImaWem(int sampleRate, int channels, int numBlocks)
    {
        ushort blockAlign = (ushort)(36 * channels);
        byte[] fmt = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.WwiseImaAdpcm);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * blockAlign / 64));
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 4);

        byte[] data = new byte[numBlocks * blockAlign];
        for (int b = 0; b < numBlocks; b++)
        {
            int off = b * blockAlign;
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(off, 2), 512);
            data[off + 2] = 8;
            for (int i = 4; i < blockAlign; i++) data[off + i] = 0x21;
        }

        return MakeRiffContainer("WAVE", Concat(MakeRiffChunk("fmt ", fmt), MakeRiffChunk("data", data)));
    }

    private static string WriteSyntheticCriwareAcbAndAwb(string directory, string bankName)
    {
        byte[] adx = BuildAdxStream(3, 2, 44100, 128, true, 32, 112, encrypted: false);
        byte[] embeddedAwb = BuildAfs2Archive(2, 4, 2, 32, 0, new[] { (0u, adx) });
        byte[] plainHca = BuildHcaStream(2, 48000, 8, cipherType: 0, maskedHeader: false);
        byte[] encHca = BuildHcaStream(2, 48000, 8, cipherType: 56, maskedHeader: true);
        byte[] externalAwb = BuildAfs2Archive(2, 4, 2, 32, 0, new[] { (0u, plainHca), (1u, encHca) });
        byte[] acbBytes = BuildAcbFixture(bankName, embeddedAwb);

        string acbPath = Path.Combine(directory, bankName + ".acb");
        string awbPath = Path.Combine(directory, bankName + ".awb");
        File.WriteAllBytes(acbPath, acbBytes);
        File.WriteAllBytes(awbPath, externalAwb);
        return acbPath;
    }

    private sealed record UtfColSpec(string Name, CriUtfColumnType Type, CriUtfColumnStorage Storage, object? ConstantValue);

    private static byte[] BuildAcbFixture(string bankName, byte[] embeddedAwb)
    {
        byte[] cueTable = BuildUtfTable(
            "CueTable",
            new[]
            {
                new UtfColSpec("CueId", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("ReferenceType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, (byte)1),
                new UtfColSpec("ReferenceIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("Length", CriUtfColumnType.Int32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["CueId"] = 100u, ["ReferenceIndex"] = (ushort)0, ["Length"] = 3 },
                new Dictionary<string, object?> { ["CueId"] = 101u, ["ReferenceIndex"] = (ushort)1, ["Length"] = 256 },
                new Dictionary<string, object?> { ["CueId"] = 102u, ["ReferenceIndex"] = (ushort)2, ["Length"] = 170 }
            });

        byte[] cueNameTable = BuildUtfTable(
            "CueNameTable",
            new[]
            {
                new UtfColSpec("CueName", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("CueIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["CueName"] = "bgm_loop_adx", ["CueIndex"] = (ushort)0 },
                new Dictionary<string, object?> { ["CueName"] = "sfx_stream_hca", ["CueIndex"] = (ushort)1 },
                new Dictionary<string, object?> { ["CueName"] = "voice_protected_hca", ["CueIndex"] = (ushort)2 }
            });

        byte[] waveformTable = BuildUtfTable(
            "WaveformTable",
            new[]
            {
                new UtfColSpec("MemoryAwbId", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("StreamAwbId", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("EncodeType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("Streaming", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("LoopFlag", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("NumChannels", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, (byte)2),
                new UtfColSpec("SamplingRate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("NumSamples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0, ["StreamAwbId"] = (ushort)0xFFFF, ["EncodeType"] = (byte)0, ["Streaming"] = (byte)0, ["LoopFlag"] = (byte)1, ["SamplingRate"] = 44100u, ["NumSamples"] = 128u },
                new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0xFFFF, ["StreamAwbId"] = (ushort)0, ["EncodeType"] = (byte)2, ["Streaming"] = (byte)1, ["LoopFlag"] = (byte)0, ["SamplingRate"] = 48000u, ["NumSamples"] = 8192u },
                new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0xFFFF, ["StreamAwbId"] = (ushort)1, ["EncodeType"] = (byte)2, ["Streaming"] = (byte)1, ["LoopFlag"] = (byte)0, ["SamplingRate"] = 48000u, ["NumSamples"] = 8192u }
            });

        return BuildUtfTable(
            "Header",
            new[]
            {
                new UtfColSpec("Name", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("Version", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, 0x01320000u),
                new UtfColSpec("CueTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("CueNameTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("WaveformTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("AwbFile", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?>
                {
                    ["Name"] = bankName,
                    ["CueTable"] = cueTable,
                    ["CueNameTable"] = cueNameTable,
                    ["WaveformTable"] = waveformTable,
                    ["AwbFile"] = embeddedAwb
                }
            });
    }

    private static byte[] BuildUtfTable(string tableName, UtfColSpec[] columns, Dictionary<string, object?>[] rows)
    {
        var stringPool = new MemoryStream();
        var dataPool = new MemoryStream();
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);

        uint InternString(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint existing)) return existing;
            uint offset = (uint)stringPool.Position;
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            stringPool.Write(utf8, 0, utf8.Length);
            stringPool.WriteByte(0);
            stringOffsets[s] = offset;
            return offset;
        }

        (uint offset, uint size) InternData(byte[]? data)
        {
            if (data == null || data.Length == 0) return (0u, 0u);
            uint offset = (uint)dataPool.Position;
            dataPool.Write(data, 0, data.Length);
            return (offset, (uint)data.Length);
        }

        InternString("<NULL>");
        uint tableNameOffset = InternString(tableName);

        var schema = new MemoryStream();
        int rowLength = 0;

        foreach (var col in columns)
        {
            schema.WriteByte((byte)((byte)col.Storage | (byte)col.Type));
            if ((col.Storage & CriUtfColumnStorage.HasName) != 0) WriteBE32(schema, InternString(col.Name));
            if ((col.Storage & CriUtfColumnStorage.Constant) != 0) WriteUtfValue(schema, col.Type, col.ConstantValue, InternString, InternData);
            if ((col.Storage & CriUtfColumnStorage.PerRow) != 0) rowLength += GetUtfWireSize(col.Type);
        }

        var rowsStream = new MemoryStream();
        foreach (var row in rows)
        {
            foreach (var col in columns)
            {
                if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    row.TryGetValue(col.Name, out object? val);
                    WriteUtfValue(rowsStream, col.Type, val, InternString, InternData);
                }
            }
        }

        byte[] schemaBytes = schema.ToArray();
        byte[] rowsBytes = rowsStream.ToArray();
        byte[] strBytes = stringPool.ToArray();
        byte[] dataBytes = dataPool.ToArray();

        ushort rowsOffset = (ushort)(24 + schemaBytes.Length);
        uint stringsOffset = (uint)(rowsOffset + rowsBytes.Length);
        uint dataOffset = stringsOffset + (uint)strBytes.Length;
        uint tableSize = dataOffset + (uint)dataBytes.Length;

        using var output = new MemoryStream((int)(8 + tableSize));
        output.Write(Encoding.ASCII.GetBytes("@UTF"));
        WriteBE32(output, tableSize);
        WriteBE16(output, 1);
        WriteBE16(output, rowsOffset);
        WriteBE32(output, stringsOffset);
        WriteBE32(output, dataOffset);
        WriteBE32(output, tableNameOffset);
        WriteBE16(output, (ushort)columns.Length);
        WriteBE16(output, (ushort)rowLength);
        WriteBE32(output, (uint)rows.Length);
        output.Write(schemaBytes);
        output.Write(rowsBytes);
        output.Write(strBytes);
        output.Write(dataBytes);
        return output.ToArray();
    }

    private static int GetUtfWireSize(CriUtfColumnType type) => type switch
    {
        CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
        CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
        CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
        _ => 8
    };

    private static void WriteUtfValue(
        Stream s,
        CriUtfColumnType type,
        object? value,
        Func<string, uint> internStr,
        Func<byte[]?, (uint offset, uint size)> internData)
    {
        switch (type)
        {
            case CriUtfColumnType.Byte:
                s.WriteByte(value is byte b ? b : (byte)0);
                break;
            case CriUtfColumnType.UInt16:
                WriteBE16(s, value is ushort u16 ? u16 : (ushort)0);
                break;
            case CriUtfColumnType.Int16:
                WriteBE16(s, value is short i16 ? unchecked((ushort)i16) : (ushort)0);
                break;
            case CriUtfColumnType.UInt32:
                WriteBE32(s, value is uint u32 ? u32 : 0u);
                break;
            case CriUtfColumnType.Int32:
                WriteBE32(s, value is int i32 ? unchecked((uint)i32) : 0u);
                break;
            case CriUtfColumnType.String:
                WriteBE32(s, internStr(value as string ?? string.Empty));
                break;
            case CriUtfColumnType.Data:
                var (off, len) = internData(value as byte[]);
                WriteBE32(s, off);
                WriteBE32(s, len);
                break;
            default:
                throw new NotSupportedException($"Unsupported UTF test column type: {type}");
        }
    }

    private static byte[] BuildAfs2Archive(byte version, byte offsetFieldSize, byte idFieldSize, ushort alignment, ushort subkey, (uint id, byte[] payload)[] entries)
    {
        int headerAndTables = 16 + entries.Length * idFieldSize + (entries.Length + 1) * offsetFieldSize;
        var starts = new int[entries.Length];
        var ends = new int[entries.Length + 1];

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
        Encoding.ASCII.GetBytes("AFS2", 0, 4, result, 0);
        result[4] = version;
        result[5] = offsetFieldSize;
        result[6] = idFieldSize;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)entries.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12, 2), alignment);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14, 2), subkey);

        int pos = 16;
        for (int i = 0; i < entries.Length; i++)
        {
            if (idFieldSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)entries[i].id);
            else BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(pos, 4), entries[i].id);
            pos += idFieldSize;
        }

        for (int i = 0; i <= entries.Length; i++)
        {
            uint offsetVal = i == 0 ? (uint)headerAndTables : (uint)ends[i];
            if (offsetFieldSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)offsetVal);
            else BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(pos, 4), offsetVal);
            pos += offsetFieldSize;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            Buffer.BlockCopy(entries[i].payload, 0, result, starts[i], entries[i].payload.Length);
        }

        return result;
    }

    private static byte[] BuildAdxStream(byte version, byte channels, uint sampleRate, uint totalSamples, bool hasLoop, uint loopStart, uint loopEnd, bool encrypted)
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

        if (hasLoop)
        {
            int loopBase = version == 4 ? 0x24 : 0x18;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(loopBase, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(loopBase + 4, 4), loopStart);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(loopBase + 8, 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(loopBase + 12, 4), loopEnd);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(loopBase + 16, 4), (uint)totalLength);
        }

        Encoding.ASCII.GetBytes("(c)CRI").CopyTo(data, copyrightOffset - 2);

        int cursor = dataOffset;
        for (int blk = 0; blk < blockCount; blk++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(cursor, 2), 100);
                for (int i = 2; i < blockSize; i++) data[cursor + i] = (byte)((i & 1) == 0 ? 0x2F : 0xE3);
                cursor += blockSize;
            }
        }

        return data;
    }

    private static byte[] BuildHcaStream(byte channels, int sampleRate, uint frameCount, ushort cipherType, bool maskedHeader)
    {
        using var ms = new MemoryStream();
        byte mask = maskedHeader ? (byte)0x80 : (byte)0x00;

        void WriteChunkId(string id)
        {
            for (int i = 0; i < 4; i++)
            {
                byte b = (byte)id[i];
                ms.WriteByte(b == 0 ? (byte)0 : (byte)(b | mask));
            }
        }

        WriteChunkId("HCA\0");
        WriteBE16(ms, 0x0200);
        WriteBE16(ms, 0); // headerSize placeholder

        WriteChunkId("fmt ");
        ms.WriteByte(channels);
        ms.WriteByte((byte)((sampleRate >> 16) & 0xFF));
        ms.WriteByte((byte)((sampleRate >> 8) & 0xFF));
        ms.WriteByte((byte)(sampleRate & 0xFF));
        WriteBE32(ms, frameCount);
        WriteBE16(ms, 128);
        WriteBE16(ms, 0);

        WriteChunkId("comp");
        WriteBE16(ms, 64);
        ms.Write(new byte[10]);

        WriteChunkId("ciph");
        WriteBE16(ms, cipherType);

        WriteBE16(ms, 0xBEEF);
        ushort headerSize = (ushort)ms.Position;
        ms.Write(new byte[32]);

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6, 2), headerSize);
        return bytes;
    }

    private static byte[] BuildSampleUsm(byte[] videoChunk1, byte[] videoChunk2, byte[] audioChunk1, bool encryptedFlag)
    {
        using var ms = new MemoryStream();

        byte[] cridUtf = BuildUtfTable(
            "CRIUSF_DIR_STREAM",
            new[]
            {
                new UtfColSpec("stmid", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("chno", CriUtfColumnType.Int16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("filename", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("filesize", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("enc_type", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_CRID, ["chno"] = (short)-1, ["filename"] = "sample.usm", ["filesize"] = 2048u, ["enc_type"] = (byte)(encryptedFlag ? 1 : 0) },
                new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_SFV, ["chno"] = (short)0, ["filename"] = "video.h264", ["filesize"] = (uint)(videoChunk1.Length + videoChunk2.Length), ["enc_type"] = (byte)(encryptedFlag ? 1 : 0) },
                new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)0, ["filename"] = "audio.adx", ["filesize"] = (uint)audioChunk1.Length, ["enc_type"] = (byte)(encryptedFlag ? 1 : 0) }
            });
        WriteUsmChunk(ms, "CRID", 0, CriUsmDataType.Header, cridUtf);

        byte[] sfvUtf = BuildUtfTable(
            "VIDEO_HDRINFO",
            new[]
            {
                new UtfColSpec("width", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("height", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("framerate_n", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("framerate_d", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("total_frames", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("mpeg_codec", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["width"] = 1280u, ["height"] = 720u, ["framerate_n"] = 30000u, ["framerate_d"] = 1000u, ["total_frames"] = 90u, ["mpeg_codec"] = (byte)5 }
            });
        WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.Header, sfvUtf);

        byte[] sfaUtf = BuildUtfTable(
            "AUDIO_HDRINFO",
            new[]
            {
                new UtfColSpec("audio_codec", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("num_channels", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                new UtfColSpec("total_samples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
            },
            new[]
            {
                new Dictionary<string, object?> { ["audio_codec"] = (byte)2, ["sampling_rate"] = 48000u, ["num_channels"] = (byte)2, ["total_samples"] = 144000u }
            });
        WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.Header, sfaUtf);

        if (videoChunk1.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk1, padding: 2);
        if (audioChunk1.Length > 0) WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.StreamData, audioChunk1);
        if (videoChunk2.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk2);

        WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   \0"));
        WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   \0"));
        return ms.ToArray();
    }

    private static void WriteUsmChunk(Stream output, string fourCc, byte channel, CriUsmDataType dataType, byte[] payload, ushort padding = 0)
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

    private static byte[] BuildSampleMp4(int width, int height, uint timescale, uint durationTicks, uint frameCount)
    {
        byte[] ftyp = WrapIsoBox("ftyp", Concat(Encoding.ASCII.GetBytes("isom"), BE32(0x00000200), Encoding.ASCII.GetBytes("isomiso2avc1mp41")));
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

        byte[] videoHdlr = WrapIsoBox("hdlr", Concat(new byte[8], Encoding.ASCII.GetBytes("vide"), new byte[12], Encoding.ASCII.GetBytes("VideoHandler\0")));
        byte[] avcPayload = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(avcPayload.AsSpan(24, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(avcPayload.AsSpan(26, 2), (ushort)height);
        byte[] videoStsd = WrapIsoBox("stsd", Concat(new byte[4], BE32(1), WrapIsoBox("avc1", avcPayload)));
        byte[] videoStts = WrapIsoBox("stts", Concat(new byte[4], BE32(1), BE32(frameCount), BE32(timescale / 30)));
        byte[] videoTrak = WrapIsoBox("trak", Concat(videoTkhd, WrapIsoBox("mdia", Concat(videoMdhd, videoHdlr, WrapIsoBox("minf", WrapIsoBox("stbl", Concat(videoStsd, videoStts)))))));

        return Concat(ftyp, WrapIsoBox("moov", Concat(mvhd, videoTrak)));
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
        Encoding.ASCII.GetBytes("RIFF", 0, 4, result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(4 + body.Length));
        Encoding.ASCII.GetBytes(formType, 0, 4, result, 8);
        Buffer.BlockCopy(body, 0, result, 12, body.Length);
        return result;
    }

    private static byte[] MakeRiffChunk(string fourCc, byte[] payload)
    {
        int pad = payload.Length & 1;
        byte[] result = new byte[8 + payload.Length + pad];
        Encoding.ASCII.GetBytes(fourCc, 0, 4, result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
        return result;
    }

    private static byte[] MakeWwiseChunk(string fourCc, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length];
        Encoding.ASCII.GetBytes(fourCc, 0, 4, result, 0);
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
        int total = arrays.Sum(a => a.Length);
        byte[] result = new byte[total];
        int offset = 0;
        for (int i = 0; i < arrays.Length; i++)
        {
            Buffer.BlockCopy(arrays[i], 0, result, offset, arrays[i].Length);
            offset += arrays[i].Length;
        }
        return result;
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_ExtMwCli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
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
