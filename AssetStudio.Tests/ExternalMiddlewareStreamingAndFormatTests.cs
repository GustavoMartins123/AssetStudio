#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using AssetStudio.UseCases;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class ExternalMiddlewareStreamingAndFormatTests
    {
        private readonly ITestOutputHelper _output;

        public ExternalMiddlewareStreamingAndFormatTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void ExternalResourceLimits_DefaultHasNoArtificialCaps_WhileExplicitOptInLimitsStillEnforce()
        {
            var defaults = ExternalResourceLimits.Default;
            Assert.Equal(long.MaxValue, defaults.MaxContainerSizeBytes);
            Assert.Equal(long.MaxValue, defaults.MaxDecompressedBytes);
            Assert.Equal(0.0, defaults.MaxDecompressionRatio);
            Assert.Equal(int.MaxValue, defaults.MaxEntryCount);
            Assert.Equal(double.MaxValue, defaults.MaxMediaDurationSeconds);

            defaults.EnsureWithinSizeLimit(100L * 1024 * 1024 * 1024, "large-bank");
            defaults.EnsureWithinEntryLimit(5_000_000, "large-entry-table");
            defaults.EnsureWithinDurationLimit(360_000.0, "long-audio");
            defaults.EnsureWithinDecompressedSizeLimit(10L * 1024 * 1024 * 1024, 1024, "large-pcm");

            var strict = new ExternalResourceLimits
            {
                MaxContainerSizeBytes = 1024,
                MaxEntryCount = 10,
                MaxMediaDurationSeconds = 5.0,
                MaxDecompressedBytes = 2048
            };

            Assert.Throws<ExternalResourceLimitException>(() => strict.EnsureWithinSizeLimit(2048, "strict-size"));
            Assert.Throws<ExternalResourceLimitException>(() => strict.EnsureWithinEntryLimit(11, "strict-entry"));
            Assert.Throws<ExternalResourceLimitException>(() => strict.EnsureWithinDurationLimit(6.0, "strict-dur"));
            Assert.Throws<ExternalResourceLimitException>(() => strict.EnsureWithinDecompressedSizeLimit(4096, 100, "strict-decomp"));
        }

        [Fact]
        public void FmodBank_StreamingMultiCodecAndCompanionStringsAndGuids_InspectsPreviewsAndExportsBitExact()
        {
            string tempDir = CreateTempDir("fmod_e2e");
            try
            {
                var bankGuid = new Guid("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
                var jumpGuid = new Guid("11111111-2222-3333-4444-555555555555");
                var themeGuid = new Guid("66666666-7777-8888-9999-aaaaaaaaaaaa");
                var busGuid = new Guid("bbbbbbbb-cccc-dddd-eeee-ffffffffffff");

                // Build PCM8, PCM16 (with loop), PCM24, PCM32, Float, IMA ADPCM (mono + stereo), FADPCM, and unsupported Opus
                byte[] pcm8 = BuildSinePcm8(256, 44100);
                byte[] pcm16 = BuildSinePcm16(512, 44100, channels: 1);
                byte[] pcm24 = BuildSinePcm24(256, 48000);
                byte[] pcm32 = BuildSinePcm32(256, 48000);
                byte[] pcmFloat = BuildSineFloat(256, 48000);
                byte[] imaMono = BuildImaAdpcmBlock(channels: 1, predictor: 800, stepIndex: 12);
                byte[] imaStereo = BuildImaAdpcmBlock(channels: 2, predictor: -600, stepIndex: 14);
                byte[] fadpcm = BuildFadpcmBlock(channels: 1);
                byte[] opusDummy = new byte[64];

                byte[] fsbPcm8 = BuildFsb5Single(UnityAudioCodec.Pcm8, 8, 0, 256, pcm8, "fx_pcm8", null, null, false);
                byte[] fsbPcm16 = BuildFsb5Single(UnityAudioCodec.Pcm16, 8, 0, 512, pcm16, "hero_jump", 64, 448, false);
                byte[] fsbPcm24 = BuildFsb5Single(UnityAudioCodec.Pcm24, 9, 0, 256, pcm24, "fx_pcm24", null, null, false);
                byte[] fsbPcm32 = BuildFsb5Single(UnityAudioCodec.Pcm32, 9, 0, 256, pcm32, "fx_pcm32", null, null, false);
                byte[] fsbFloat = BuildFsb5Single(UnityAudioCodec.PcmFloat, 9, 0, 256, pcmFloat, "fx_float", null, null, false);
                byte[] fsbImaMono = BuildFsb5Single(UnityAudioCodec.ImaAdpcm, 8, 0, 65, imaMono, "ima_mono", null, null, false);
                byte[] fsbImaStereo = BuildFsb5Single(UnityAudioCodec.ImaAdpcm, 9, 1, 65, imaStereo, "ima_stereo", null, null, false);
                byte[] fsbFadpcm = BuildFsb5Single(UnityAudioCodec.Fadpcm, 9, 0, 256, fadpcm, "fx_fadpcm", null, null, false);
                byte[] fsbOpus = BuildFsb5Single(UnityAudioCodec.Opus, 9, 1, 960, opusDummy, "voice_opus", null, null, false);

                byte[] sndPayload = ConcatAligned32(fsbPcm8, fsbPcm16, fsbPcm24, fsbPcm32, fsbFloat, fsbImaMono, fsbImaStereo, fsbFadpcm, fsbOpus);

                byte[] fmtPayload = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(0, 4), 148u);
                BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), 144u);

                byte[] bankBytes = WrapRiff("FEV ", Concat(
                    MakeRiffChunk("FMT ", fmtPayload),
                    MakeRiffChunk("GUID", bankGuid.ToByteArray()),
                    MakeRiffChunk("SND ", sndPayload)));

                string bankPath = Path.Combine(tempDir, "Combat.bank");
                File.WriteAllBytes(bankPath, bankBytes);

                // Write companion GUIDs.txt
                string guidsPath = Path.Combine(tempDir, "GUIDs.txt");
                File.WriteAllText(guidsPath,
                    $"{{{bankGuid:D}}} bank:/Combat\n" +
                    $"{{{jumpGuid:D}}} event:/sfx/hero_jump\n" +
                    $"{{{busGuid:D}}} bus:/SFX\n");

                // Write companion Master.strings.bank containing STBL with event:/music/main_theme
                byte[] stringsPayload = Encoding.UTF8.GetBytes("event:/music/main_theme\0snapshot:/combat_duck\0");
                byte[] stblList = Concat(Encoding.ASCII.GetBytes("STBL"), MakeRiffChunk("STR ", stringsPayload));
                byte[] stringsBank = WrapRiff("FEV ", Concat(
                    MakeRiffChunk("FMT ", fmtPayload),
                    MakeRiffChunk("LIST", stblList)));
                string stringsBankPath = Path.Combine(tempDir, "Master.strings.bank");
                File.WriteAllBytes(stringsBankPath, stringsBank);

                var module = new FmodAudioModule();
                var input = ExternalDiscoveryInput.FromFile(bankPath, tempDir);
                var read = module.ContainerReader!.ReadContainer(input, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                var resource = read.Resource!;

                Assert.Equal(9, resource.Streams.Count);
                Assert.Contains(resource.CompanionPaths, p => p.EndsWith("GUIDs.txt", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(resource.CompanionPaths, p => p.EndsWith("Master.strings.bank", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(resource.Events, e => e.Path == "event:/sfx/hero_jump");
                Assert.Contains(resource.Events, e => e.Path == "event:/music/main_theme");
                Assert.Contains(resource.Events, e => e.Path == "bus:/SFX");

                // Verify all 8 managed codecs are decodable and Opus reports an explicit diagnostic
                string[] expectedDecodable = { "fx_pcm8", "hero_jump", "fx_pcm24", "fx_pcm32", "fx_float", "ima_mono", "ima_stereo", "fx_fadpcm" };
                foreach (string name in expectedDecodable)
                {
                    var st = resource.Streams.Single(s => s.Name == name);
                    Assert.True(st.IsDecodable, $"Expected '{name}' ({st.Codec}) to be decodable: {st.UnsupportedReason}");

                    var preview = module.Previewer!.CreatePreview(input, st, new ExternalPreviewOptions { MaxDurationSeconds = 5.0 });
                    Assert.True(preview.Success, $"Preview failed for '{name}': {preview.ErrorMessage}");
                    Assert.True(AudioMetadataExporter.TryInspectWav(preview.WavBytes!, out var wavInfo));
                    Assert.Equal(16, wavInfo.BitsPerSample);
                    Assert.True(wavInfo.SampleCount > 0);
                }

                var opusStream = resource.Streams.Single(s => s.Name == "voice_opus");
                Assert.False(opusStream.IsDecodable);
                Assert.Contains("Opus", opusStream.UnsupportedReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // Export via streaming FmodResourceExporter and verify WAV + smpl loop chunk
                string exportDir = Path.Combine(tempDir, "export");
                var exportResult = module.Exporter!.Export(input, resource, exportDir);
                Assert.True(exportResult.Success, exportResult.ErrorMessage);
                Assert.Equal(8, exportResult.Streams.Count(s => s.Exported));
                Assert.Equal(1, exportResult.Streams.Count(s => !s.Exported));

                var jumpExport = exportResult.Streams.Single(s => s.StreamName == "hero_jump");
                Assert.True(jumpExport.Exported);
                Assert.True(jumpExport.LoopChunkWritten);
                byte[] exportedJumpWav = File.ReadAllBytes(jumpExport.OutputPath!);
                Assert.True(AudioMetadataExporter.TryInspectWav(exportedJumpWav, out var jumpWavInfo));
                Assert.True(jumpWavInfo.HasSmplChunk);
                Assert.Equal(64u, jumpWavInfo.LoopStartSample);
                Assert.Equal(448u, jumpWavInfo.LoopEndSample);

                // Verify streaming parse vs span parse parity
                var spanParsed = FmodBankParser.Parse(bankBytes);
                using var fs = File.OpenRead(bankPath);
                var streamParsed = FmodBankParser.Parse(fs);
                Assert.Equal(spanParsed.Subsounds.Count, streamParsed.Subsounds.Count);
                for (int i = 0; i < spanParsed.Subsounds.Count; i++)
                {
                    Assert.Equal(spanParsed.Subsounds[i].Name, streamParsed.Subsounds[i].Name);
                    Assert.Equal(spanParsed.Subsounds[i].Codec, streamParsed.Subsounds[i].Codec);
                    Assert.Equal(spanParsed.Subsounds[i].SampleRate, streamParsed.Subsounds[i].SampleRate);
                    Assert.Equal(spanParsed.Subsounds[i].SampleCount, streamParsed.Subsounds[i].SampleCount);
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwiseBankAndWem_StreamingHierarchyContainersExternalWemAndAllCodecs_InspectsPreviewsAndExports()
        {
            string tempDir = CreateTempDir("wwise_e2e");
            try
            {
                // Build WEMs for PCM16 (with loop), IEEE Float, Standard IMA (0x0011), Wwise IMA (0x8311), Xbox IMA (0x0069), MS-ADPCM/IMA (0x0002), and Wwise Vorbis (0xFFFF)
                byte[] wemPcm16 = BuildWemPcm16(48000, 2, 256, loopStart: 32, loopEnd: 224);
                byte[] wemFloat = BuildWemFloat(44100, 1, 128);
                byte[] wemStdIma = BuildWemIma(WwiseWemCodec.ImaAdpcm, 24000, 1, blockAlign: 36, blocks: 2);
                byte[] wemWwiseIma = BuildWemIma(WwiseWemCodec.WwiseImaAdpcm, 48000, 2, blockAlign: 72, blocks: 2);
                byte[] wemXboxIma = BuildWemIma(WwiseWemCodec.XboxImaAdpcm, 48000, 2, blockAlign: 72, blocks: 2);
                byte[] wemMsIma = BuildWemIma(WwiseWemCodec.MsAdpcm, 32000, 1, blockAlign: 36, blocks: 2);
                byte[] wemVorbis = BuildWwiseVorbisEmbeddedFmt42(48000, 2, 1536, loopStart: 128, loopEnd: 1024);

                // External companion .wem for streamed sound ID 7777
                uint externalMediaId = 7777u;
                string externalWemPath = Path.Combine(tempDir, $"{externalMediaId}.wem");
                File.WriteAllBytes(externalWemPath, wemFloat);

                // Build .bnk with BKHD + DIDX + DATA + HIRC (Event -> Action -> RandomSequenceContainer -> SwitchContainer -> Embedded Sound 1001 + External Sound 7777) + STID
                byte[] bnkBytes = BuildRichWwiseBank(
                    bankId: 500u,
                    bankName: "GameplayBank",
                    embeddedMedia: new[]
                    {
                        (1001u, wemPcm16),
                        (1002u, wemXboxIma),
                        (1003u, wemVorbis)
                    },
                    externalMediaId: externalMediaId);

                string bnkPath = Path.Combine(tempDir, "GameplayBank.bnk");
                File.WriteAllBytes(bnkPath, bnkBytes);

                var module = new WwiseAudioModule();
                var bnkInput = ExternalDiscoveryInput.FromFile(bnkPath, tempDir);
                var read = module.ContainerReader!.ReadContainer(bnkInput, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                var resource = read.Resource!;

                Assert.Equal("GameplayBank", resource.DisplayName);
                Assert.Equal(4, resource.Streams.Count); // 3 embedded + 1 external companion
                Assert.Contains(resource.CompanionPaths, p => p.EndsWith("7777.wem", StringComparison.OrdinalIgnoreCase));

                // Verify Event -> Action -> RandomSequenceContainer -> SwitchContainer -> Sound -> MediaId linking
                var evt = Assert.Single(resource.Events);
                Assert.Contains("wem-1001", evt.StreamIds);
                Assert.Contains("wem-7777", evt.StreamIds);

                // Preview & streaming export for all 4 streams (3 WAVs + 1 OGG)
                foreach (var st in resource.Streams)
                {
                    Assert.True(st.IsDecodable, $"Stream {st.Id} ({st.Codec}) expected decodable: {st.UnsupportedReason}");
                    var preview = module.Previewer!.CreatePreview(bnkInput, st);
                    Assert.True(preview.Success, $"Preview failed for {st.Id}: {preview.ErrorMessage}");
                    Assert.NotNull(preview.WavBytes);
                    if (st.Codec == "WWISE_VORBIS")
                    {
                        Assert.Equal("OggS", Encoding.ASCII.GetString(preview.WavBytes!, 0, 4));
                    }
                    else
                    {
                        Assert.True(AudioMetadataExporter.TryInspectWav(preview.WavBytes!, out _));
                    }
                }

                string exportDir = Path.Combine(tempDir, "bnk_export");
                var exportResult = module.Exporter!.Export(bnkInput, resource, exportDir);
                Assert.True(exportResult.Success, exportResult.ErrorMessage);
                Assert.Equal(4, exportResult.Streams.Count(s => s.Exported));
                var pcmExport = exportResult.Streams.Single(s => s.StreamId == "wem-1001");
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(pcmExport.OutputPath!), out var pcmWav));
                Assert.True(pcmWav.HasSmplChunk);
                Assert.Equal(32u, pcmWav.LoopStartSample);
                Assert.Equal(224u, pcmWav.LoopEndSample);

                var vorbisExport = exportResult.Streams.Single(s => s.StreamId == "wem-1003");
                Assert.EndsWith(".ogg", vorbisExport.OutputPath!, StringComparison.OrdinalIgnoreCase);

                // Lossless raw .wem preservation export via UseCases
                string rawDir = Path.Combine(tempDir, "bnk_raw");
                var useCases = new ExternalMiddlewareUseCases();
                var rawExport = useCases.ExportResource(resource, rawDir, new ExternalExportOptions { WriteMetadataSidecar = false }, streamIdFilter: "wem-1001", exportRaw: true);
                Assert.True(rawExport.Success, rawExport.ErrorMessage);
                var rawEntry = Assert.Single(rawExport.Streams);
                Assert.True(rawEntry.Exported);
                Assert.EndsWith(".wem", rawEntry.OutputPath!, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(wemPcm16, File.ReadAllBytes(rawEntry.OutputPath!));

                // Standalone .wem codec coverage (Standard IMA 0x0011, Wwise IMA 0x8311, Xbox IMA 0x0069, MS IMA 0x0002)
                var standaloneWems = new (string Name, byte[] Data, string ExpectedCodec)[]
                {
                    ("std_ima.wem", wemStdIma, "IMA_ADPCM"),
                    ("wwise_ima.wem", wemWwiseIma, "WWISE_IMA_ADPCM"),
                    ("xbox_ima.wem", wemXboxIma, "WWISE_XBOX_IMA_ADPCM"),
                    ("ms_ima.wem", wemMsIma, "Wwise/MS-ADPCM")
                };

                foreach (var (name, data, expectedCodec) in standaloneWems)
                {
                    string path = Path.Combine(tempDir, name);
                    File.WriteAllBytes(path, data);
                    var wemInput = ExternalDiscoveryInput.FromFile(path, tempDir);
                    var wemRead = module.ContainerReader.ReadContainer(wemInput, ExternalResourceLimits.Default);
                    Assert.True(wemRead.Success, wemRead.ErrorMessage);
                    var st = Assert.Single(wemRead.Resource!.Streams);
                    Assert.Equal(expectedCodec, st.Codec);
                    Assert.True(st.IsDecodable, st.UnsupportedReason);

                    var dec = module.AudioDecoder!.DecodeStream(wemInput, st);
                    Assert.True(dec.Success, $"Standalone WEM '{name}' decode failed: {dec.ErrorMessage}");
                    Assert.True(AudioMetadataExporter.TryInspectWav(dec.WavBytes!, out var wavInfo));
                    Assert.True(wavInfo.SampleCount > 0);
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CriwareAcbAwbHca_StreamingEmbeddedAndExternalAwbAdxAndOptInEncryptedHca_EndToEnd()
        {
            string tempDir = CreateTempDir("criware_e2e");
            try
            {
                const ulong userHcaKey = 0x0123456789ABCDEFUL;
                const ushort externalSubkey = 0x4A2B;

                byte[] adxV3Loop = BuildAdxStream(version: 3, channels: 2, sampleRate: 44100, totalSamples: 128, hasLoop: true, loopStart: 32, loopEnd: 96, encrypted: false);
                byte[] adxV4Loop = BuildAdxStream(version: 4, channels: 1, sampleRate: 32000, totalSamples: 96, hasLoop: true, loopStart: 16, loopEnd: 80, encrypted: false);
                byte[] plainHca = BuildValidSyntheticHca(version: 0x0200, channels: 2, sampleRate: 48000, frameCount: 6, hasLoop: true, loopStartFrame: 1, loopEndFrame: 4, cipherType: 0);
                byte[] encryptedHca = EncryptHcaType56(plainHca, userHcaKey, externalSubkey);

                // Reference unencrypted WAV for bit-exact decryption check
                var refDecode = CriHcaDecoder.DecodeToWav(plainHca);
                Assert.True(refDecode.Success, refDecode.Diagnostic);

                // Embedded AFS2 v1 (16-bit offsets/IDs, no subkey) inside .acb
                byte[] embeddedAwb = BuildAfs2Archive(version: 1, offsetFieldSize: 2, idFieldSize: 2, alignment: 32, subkey: 0, entries: new[]
                {
                    (0u, adxV3Loop),
                    (1u, plainHca)
                });

                // External companion AFS2 v2 (32-bit offsets, 16-bit IDs, subkey=0x4A2B) with encrypted HCA
                byte[] externalAwb = BuildAfs2Archive(version: 2, offsetFieldSize: 4, idFieldSize: 2, alignment: 32, subkey: externalSubkey, entries: new[]
                {
                    (0u, encryptedHca)
                });

                // Also test standalone AFS2 v2 with ADX v4
                byte[] standaloneAwb = BuildAfs2Archive(version: 2, offsetFieldSize: 4, idFieldSize: 4, alignment: 32, subkey: 0, entries: new[]
                {
                    (10u, adxV4Loop),
                    (20u, plainHca)
                });

                byte[] acbBytes = BuildAcbWithEmbeddedAndStreamingWaveforms("SoundBank", embeddedAwb);

                string acbPath = Path.Combine(tempDir, "SoundBank.acb");
                string extAwbPath = Path.Combine(tempDir, "SoundBank.awb");
                string standaloneAwbPath = Path.Combine(tempDir, "Standalone.awb");
                File.WriteAllBytes(acbPath, acbBytes);
                File.WriteAllBytes(extAwbPath, externalAwb);
                File.WriteAllBytes(standaloneAwbPath, standaloneAwb);

                // 1) Verify streaming CriAcbParser.Parse(Stream) skips buffering EmbeddedAwbBytes
                using (var acbFs = File.OpenRead(acbPath))
                {
                    var streamedDoc = CriAcbParser.Parse(acbFs, acbPath, ExternalResourceLimits.Default);
                    Assert.Null(streamedDoc.EmbeddedAwbBytes);
                    Assert.True(streamedDoc.EmbeddedAwbFileOffset > 0);
                    Assert.Equal(embeddedAwb.Length, streamedDoc.EmbeddedAwbFileSize);
                    Assert.Equal(3, streamedDoc.Waveforms.Count);
                    Assert.Equal(extAwbPath, streamedDoc.CompanionAwbPath);
                    Assert.Equal(externalSubkey, streamedDoc.Waveforms[2].AwbSubkey);
                }

                // 2) Full module inspect -> preview -> export
                var module = new CriwareAudioModule();
                var acbInput = ExternalDiscoveryInput.FromFile(acbPath, tempDir);
                var read = module.ContainerReader!.ReadContainer(acbInput, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                var resource = read.Resource!;
                Assert.Equal(3, resource.Streams.Count);
                Assert.Equal(3, resource.Events.Count);

                var adxStream = resource.Streams[0];
                var plainHcaStream = resource.Streams[1];
                var encHcaStream = resource.Streams[2];

                Assert.Equal("ADX", adxStream.Codec);
                Assert.True(adxStream.IsDecodable);
                Assert.True(adxStream.IsLooping);
                Assert.Equal(32L, adxStream.LoopStart);
                Assert.Equal(96L, adxStream.LoopEnd);

                Assert.Equal("HCA", plainHcaStream.Codec);
                Assert.True(plainHcaStream.IsDecodable);
                Assert.True(plainHcaStream.IsLooping);

                Assert.Equal("HCA", encHcaStream.Codec);
                Assert.True(encHcaStream.IsEncrypted);
                Assert.False(encHcaStream.IsDecodable);

                // Encrypted HCA MUST be refused when no user key is supplied
                var refusedPreview = module.Previewer!.CreatePreview(acbInput, encHcaStream);
                Assert.False(refusedPreview.Success);
                Assert.Contains(refusedPreview.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

                string exportNoKeyDir = Path.Combine(tempDir, "export_no_key");
                var exportNoKey = module.Exporter!.Export(acbInput, resource, exportNoKeyDir);
                Assert.True(exportNoKey.Success);
                Assert.Equal(2, exportNoKey.Streams.Count(s => s.Exported));
                Assert.False(exportNoKey.Streams[2].Exported);
                Assert.Contains(exportNoKey.Diagnostics, d => d.Code == "EXT_EXPORT_PROTECTED");

                // Encrypted HCA succeeds bit-exactly when explicit user key is provided!
                var keyPreview = module.Previewer.CreatePreview(acbInput, encHcaStream, new ExternalPreviewOptions { DecryptionKey = userHcaKey });
                Assert.True(keyPreview.Success, keyPreview.ErrorMessage);
                Assert.Equal(refDecode.WavBytes, keyPreview.WavBytes);

                string exportWithKeyDir = Path.Combine(tempDir, "export_with_key");
                var exportWithKey = module.Exporter.Export(acbInput, resource, exportWithKeyDir, new ExternalExportOptions { DecryptionKey = userHcaKey });
                Assert.True(exportWithKey.Success);
                Assert.Equal(3, exportWithKey.Streams.Count(s => s.Exported));
                byte[] decryptedExportWav = File.ReadAllBytes(exportWithKey.Streams[2].OutputPath!);
                Assert.Equal(refDecode.WavBytes, decryptedExportWav);

                // Wrong key must not match reference audio (fails or corrupts frame validation)
                var wrongKeyDecode = CriHcaDecoder.DecodeToWav(encryptedHca, externalSubkey, decryptionKey: 0xDEADBEEFCAFEBABEUL);
                if (wrongKeyDecode.Success)
                {
                    Assert.NotEqual(refDecode.WavBytes, wrongKeyDecode.WavBytes);
                }

                // Standalone AFS2 v2 streaming inspect & export (ADX v4 + HCA)
                var standaloneInput = ExternalDiscoveryInput.FromFile(standaloneAwbPath, tempDir);
                var standaloneRead = module.ContainerReader.ReadContainer(standaloneInput, ExternalResourceLimits.Default);
                Assert.True(standaloneRead.Success, standaloneRead.ErrorMessage);
                Assert.Equal(2, standaloneRead.Resource!.Streams.Count);
                string standaloneOut = Path.Combine(tempDir, "standalone_out");
                var standaloneExport = module.Exporter.Export(standaloneInput, standaloneRead.Resource, standaloneOut);
                Assert.True(standaloneExport.Success);
                Assert.Equal(2, standaloneExport.Streams.Count(s => s.Exported));
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(standaloneExport.Streams[0].OutputPath!), out var adxV4Wav));
                Assert.Equal(32000, adxV4Wav.SampleRate);
                Assert.True(adxV4Wav.HasSmplChunk);
                Assert.Equal(16u, adxV4Wav.LoopStartSample);
                Assert.Equal(80u, adxV4Wav.LoopEndSample);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CriwareUsm_StreamingDemuxCueEventsAudioDecodePreviewAndOptInXorCipher_EndToEnd()
        {
            string tempDir = CreateTempDir("usm_e2e");
            try
            {
                byte[] h264Payload = BuildPatternPayload(1280, seed: 0x31);
                byte[] adxAudio = BuildAdxStream(version: 3, channels: 2, sampleRate: 44100, totalSamples: 192, hasLoop: true, loopStart: 32, loopEnd: 160, encrypted: false);
                byte[] hcaAudio = BuildValidSyntheticHca(version: 0x0200, channels: 2, sampleRate: 48000, frameCount: 4, hasLoop: false, loopStartFrame: 0, loopEndFrame: 0, cipherType: 0);
                byte[] rawPcmAudio = BuildSinePcm16(256, 22050, channels: 1);
                byte[] subtitlePayload = Encoding.UTF8.GetBytes("00:00:01 Hello Sofdec");
                byte[] alphaPayload = BuildPatternPayload(512, seed: 0x77);

                // 1) Plain USM with @SFV (H.264), @SFA ch0 (ADX), @SFA ch1 (HCA), @SFA ch2 (PCM), @SBT, @ALP, @CUE
                byte[] plainUsm = BuildRichUsm(
                    h264Payload,
                    adxAudio,
                    hcaAudio,
                    rawPcmAudio,
                    subtitlePayload,
                    alphaPayload,
                    encrypted: false,
                    encryptionKey: null);

                string plainUsmPath = Path.Combine(tempDir, "cutscene.usm");
                File.WriteAllBytes(plainUsmPath, plainUsm);

                var videoModule = new ExternalVideoModule();
                Assert.Null(videoModule.AudioDecoder);
                Assert.Null(videoModule.Previewer);

                var input = ExternalDiscoveryInput.FromFile(plainUsmPath, tempDir);
                var read = videoModule.ContainerReader!.ReadContainer(input, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                var resource = read.Resource!;

                Assert.Equal(6, resource.Streams.Count); // video + 3 audio + subtitle + alpha
                Assert.Equal(2, resource.Events.Count);  // 2 @CUE entries
                Assert.Contains(resource.Events, e => e.Name == "chapter_intro");
                Assert.Contains(resource.Events, e => e.Name == "chapter_climax");

                var videoStream = resource.Streams.Single(s => s.Id == "video_00");
                Assert.Equal("H.264/AVC", videoStream.Codec);
                Assert.Equal("1920", videoStream.Metadata["width"]);
                Assert.Equal("1080", videoStream.Metadata["height"]);

                var adxTrack = resource.Streams.Single(s => s.Id == "audio_00");
                var hcaTrack = resource.Streams.Single(s => s.Id == "audio_01");
                var pcmTrack = resource.Streams.Single(s => s.Id == "audio_02");
                Assert.Equal("ADX", adxTrack.Codec);
                Assert.Equal("HCA", hcaTrack.Codec);
                Assert.Equal("PCM", pcmTrack.Codec);
                Assert.True(ExternalVideoModule.SupportsUsmAudioPreview(resource, adxTrack));
                Assert.True(ExternalVideoModule.SupportsUsmAudioPreview(resource, hcaTrack));
                Assert.True(ExternalVideoModule.SupportsUsmAudioPreview(resource, pcmTrack));

                // Streaming single-track demux to Stream
                using (var usmFs = File.OpenRead(plainUsmPath))
                using (var demuxOut = new MemoryStream())
                {
                    var singleDemux = CriUsmParser.DemuxTrackToStream(usmFs, "cutscene.usm", "video_00", demuxOut);
                    Assert.True(singleDemux.Success, singleDemux.ErrorMessage);
                    Assert.Equal(h264Payload, demuxOut.ToArray());
                }

                // Streaming audio preview of @SFA tracks (ADX + HCA + PCM) via UseCases
                var useCases = new ExternalMiddlewareUseCases();
                var adxPreview = useCases.CreateAudioPreview(resource, adxTrack);
                Assert.True(adxPreview.Success, adxPreview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(adxPreview.WavBytes!, out var adxWavInfo));
                Assert.Equal(44100, adxWavInfo.SampleRate);
                Assert.Equal(2, adxWavInfo.Channels);

                var hcaPreview = useCases.CreateAudioPreview(resource, hcaTrack);
                Assert.True(hcaPreview.Success, hcaPreview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(hcaPreview.WavBytes!, out var hcaWavInfo));
                Assert.Equal(48000, hcaWavInfo.SampleRate);
                Assert.Equal(2, hcaWavInfo.Channels);

                var pcmPreview = useCases.CreateAudioPreview(resource, pcmTrack);
                Assert.True(pcmPreview.Success, pcmPreview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(pcmPreview.WavBytes!, out var pcmWavInfo));
                Assert.Equal(22050, pcmWavInfo.SampleRate);
                Assert.Equal(1, pcmWavInfo.Channels);

                // Full demux export WITH DecodeAudioToWav = true
                string demuxDir = Path.Combine(tempDir, "demux_with_wav");
                var demuxResult = useCases.DemuxVideoResource(resource, demuxDir, new VideoStreamExtractionOptions
                {
                    DecodeAudioToWav = true,
                    WriteMetadataSidecar = true
                });
                Assert.True(demuxResult.Success, demuxResult.ErrorMessage);
                Assert.Equal(6, demuxResult.Tracks.Count(t => t.Extracted));

                var extractedVideo = demuxResult.Tracks.Single(t => t.TrackId == "video_00");
                Assert.EndsWith(".h264", extractedVideo.OutputPath!, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(h264Payload, File.ReadAllBytes(extractedVideo.OutputPath!));

                var extractedAdx = demuxResult.Tracks.Single(t => t.TrackId == "audio_00");
                Assert.Equal(adxAudio, File.ReadAllBytes(extractedAdx.OutputPath!));
                Assert.NotNull(extractedAdx.DecodedAudioOutputPath);
                Assert.True(File.Exists(extractedAdx.DecodedAudioOutputPath!));
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(extractedAdx.DecodedAudioOutputPath!), out var demuxAdxWav));
                Assert.Equal(44100, demuxAdxWav.SampleRate);
                Assert.True(demuxAdxWav.HasSmplChunk);

                var extractedHca = demuxResult.Tracks.Single(t => t.TrackId == "audio_01");
                Assert.NotNull(extractedHca.DecodedAudioOutputPath);
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(extractedHca.DecodedAudioOutputPath!), out var demuxHcaWav));
                Assert.Equal(48000, demuxHcaWav.SampleRate);

                var extractedPcm = demuxResult.Tracks.Single(t => t.TrackId == "audio_02");
                Assert.NotNull(extractedPcm.DecodedAudioOutputPath);
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(extractedPcm.DecodedAudioOutputPath!), out var demuxPcmWav));
                Assert.Equal(22050, demuxPcmWav.SampleRate);

                // 2) Encrypted USM with CRI XOR key (> 0x240 B video chunk and > 0x140 B audio chunk)
                const ulong usmXorKey = 0x13579BDF2468ACE0UL;
                byte[] largeAdx = BuildAdxStream(version: 3, channels: 2, sampleRate: 44100, totalSamples: 1024, hasLoop: false, loopStart: 0, loopEnd: 0, encrypted: false);
                Assert.True(largeAdx.Length > 0x140);
                byte[] encryptedUsm = BuildRichUsm(
                    h264Payload,
                    largeAdx,
                    hcaAudio: null,
                    rawPcmAudio: null,
                    subtitlePayload: null,
                    alphaPayload: null,
                    encrypted: true,
                    encryptionKey: usmXorKey);

                string encUsmPath = Path.Combine(tempDir, "protected.usm");
                File.WriteAllBytes(encUsmPath, encryptedUsm);

                var encInspect = useCases.InspectFile(encUsmPath, tempDir);
                Assert.True(encInspect.Success, encInspect.ErrorMessage);
                Assert.True(encInspect.Resource!.IsEncrypted);

                // Without user key: strictly refused!
                string encNoKeyOut = Path.Combine(tempDir, "enc_no_key");
                var encRefused = useCases.DemuxVideoResource(encInspect.Resource, encNoKeyOut);
                Assert.True(encRefused.Success);
                Assert.All(encRefused.Tracks, t => Assert.False(t.Extracted));
                Assert.Contains(encRefused.Diagnostics, d => d.Code == "VID_EXTRACT_PROTECTED");

                var encPreviewRefused = useCases.CreateAudioPreview(encInspect.Resource, encInspect.Resource.Streams.Single(s => s.Id == "audio_00"));
                Assert.False(encPreviewRefused.Success);
                Assert.Contains(encPreviewRefused.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

                // With explicit user-supplied XOR key: bit-exact decryption + WAV decode + audio preview!
                string encWithKeyOut = Path.Combine(tempDir, "enc_with_key");
                var encSuccess = useCases.DemuxVideoResource(encInspect.Resource, encWithKeyOut, new VideoStreamExtractionOptions
                {
                    DecryptionKey = usmXorKey,
                    DecodeAudioToWav = true
                });
                Assert.True(encSuccess.Success, encSuccess.ErrorMessage);
                var decVideo = encSuccess.Tracks.Single(t => t.TrackId == "video_00");
                var decAudio = encSuccess.Tracks.Single(t => t.TrackId == "audio_00");
                Assert.True(decVideo.Extracted);
                Assert.True(decAudio.Extracted);
                Assert.Equal(h264Payload, File.ReadAllBytes(decVideo.OutputPath!));
                Assert.Equal(largeAdx, File.ReadAllBytes(decAudio.OutputPath!));
                Assert.NotNull(decAudio.DecodedAudioOutputPath);
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(decAudio.DecodedAudioOutputPath!), out var decAudioWav));
                Assert.Equal(44100, decAudioWav.SampleRate);

                var encPreviewOk = useCases.CreateAudioPreview(
                    encInspect.Resource,
                    encInspect.Resource.Streams.Single(s => s.Id == "audio_00"),
                    new ExternalPreviewOptions { DecryptionKey = usmXorKey });
                Assert.True(encPreviewOk.Success, encPreviewOk.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(encPreviewOk.WavBytes!, out _));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public async Task CliUseCasesAndPureMvvmViewModel_AllFourMiddlewareFamilies_EndToEnd()
        {
            string tempDir = CreateTempDir("cli_vm_e2e");
            try
            {
                string mediaRoot = Path.Combine(tempDir, "media");
                Directory.CreateDirectory(mediaRoot);

                // 1) FMOD .bank
                byte[] pcm16 = BuildSinePcm16(256, 44100, channels: 1);
                byte[] fsb = BuildFsb5Single(UnityAudioCodec.Pcm16, 8, 0, 256, pcm16, "ui_click", 16, 200, false);
                File.WriteAllBytes(Path.Combine(mediaRoot, "Ui.bank"), WrapRiff("FEV ", MakeRiffChunk("SND ", fsb)));

                // 2) Wwise .bnk + .wem
                byte[] wem = BuildWemPcm16(48000, 1, 256, null, null);
                File.WriteAllBytes(Path.Combine(mediaRoot, "Voice.bnk"), BuildRichWwiseBank(10u, "Voice", new[] { (2001u, wem) }, externalMediaId: null));
                File.WriteAllBytes(Path.Combine(mediaRoot, "Standalone.wem"), wem);

                // 3) CRIWARE .acb + .awb
                byte[] adx = BuildAdxStream(3, 1, 24000, 128, false, 0, 0, false);
                byte[] embAwb = BuildAfs2Archive(2, 4, 2, 32, 0, new[] { (0u, adx) });
                File.WriteAllBytes(Path.Combine(mediaRoot, "Effects.acb"), BuildAcbSingleEmbedded("Effects", embAwb));

                // 4) CRIWARE .usm (plain + encrypted)
                byte[] usmVideo = BuildPatternPayload(1024, seed: 0x55);
                byte[] usmAdx = BuildAdxStream(3, 2, 44100, 512, false, 0, 0, false);
                string usmPath = Path.Combine(mediaRoot, "Intro.usm");
                File.WriteAllBytes(usmPath, BuildRichUsm(usmVideo, usmAdx, null, null, null, null, encrypted: false, encryptionKey: null));

                const ulong encKey = 0xAABBCCDD11223344UL;
                string encUsmPath = Path.Combine(mediaRoot, "Secret.usm");
                File.WriteAllBytes(encUsmPath, BuildRichUsm(usmVideo, usmAdx, null, null, null, null, encrypted: true, encryptionKey: encKey));

                // CLI: middleware-scan --format ndjson
                using (var sw = new StringWriter())
                using (var err = new StringWriter())
                {
                    bool handled = CliExternalMiddlewareCommands.TryDispatch(
                        CliExternalMiddlewareCommands.ScanCommand,
                        new[] { mediaRoot, "--format", "ndjson" },
                        sw,
                        err,
                        default,
                        out int code);
                    Assert.True(handled);
                    Assert.Equal(CliRunner.ExitSuccess, code);
                    string[] lines = sw.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    Assert.Equal(6, lines.Length); // Ui.bank, Voice.bnk, Standalone.wem, Effects.acb, Intro.usm, Secret.usm
                    foreach (string line in lines)
                    {
                        using var doc = JsonDocument.Parse(line);
                        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
                    }
                }

                // CLI: middleware-demux --decode-audio --format ndjson (plain USM)
                string cliDemuxOut = Path.Combine(tempDir, "cli_demux");
                using (var sw = new StringWriter())
                using (var err = new StringWriter())
                {
                    bool handled = CliExternalMiddlewareCommands.TryDispatch(
                        CliExternalMiddlewareCommands.DemuxCommand,
                        new[] { usmPath, "-o", cliDemuxOut, "--decode-audio", "--format", "ndjson" },
                        sw,
                        err,
                        default,
                        out int code);
                    Assert.True(handled);
                    Assert.Equal(CliRunner.ExitSuccess, code);
                    string[] lines = sw.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    Assert.Equal(2, lines.Length);
                    using var audioDoc = JsonDocument.Parse(lines.Single(l => l.Contains("audio_00", StringComparison.Ordinal)));
                    string? wavPath = audioDoc.RootElement.GetProperty("decodedAudioOutputPath").GetString();
                    Assert.False(string.IsNullOrWhiteSpace(wavPath));
                    Assert.True(File.Exists(wavPath!));
                }

                // CLI: middleware-demux with explicit --key 0x... --decode-audio (encrypted USM)
                string cliEncOut = Path.Combine(tempDir, "cli_demux_key");
                using (var sw = new StringWriter())
                using (var err = new StringWriter())
                {
                    bool handled = CliExternalMiddlewareCommands.TryDispatch(
                        CliExternalMiddlewareCommands.DemuxCommand,
                        new[] { encUsmPath, "-o", cliEncOut, "--decode-audio", "--key", $"0x{encKey:X16}", "--format", "json" },
                        sw,
                        err,
                        default,
                        out int code);
                    Assert.True(handled);
                    Assert.Equal(CliRunner.ExitSuccess, code);
                    using var doc = JsonDocument.Parse(sw.ToString());
                    Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                    var tracks = doc.RootElement.GetProperty("tracks").EnumerateArray().ToArray();
                    Assert.All(tracks, t => Assert.True(t.GetProperty("extracted").GetBoolean()));
                }

                // Pure-MVVM ExternalMiddlewareViewModel covering all 4 families + USM audio preview + opt-in key
                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: mediaRoot);
                var report = await vm.ScanAsync();
                Assert.NotNull(report);
                Assert.Equal(6, vm.FilteredResources.Count);

                // Select plain USM -> audio_00 track -> audio preview succeeds!
                var introUsm = vm.FilteredResources.Single(r => r.DisplayName == "Intro");
                vm.SelectedResource = introUsm;
                var usmAudioItem = vm.SelectedResourceStreams.Single(s => s.StreamId == "audio_00");
                Assert.True(usmAudioItem.CanAudioPreview);
                vm.SelectedStream = usmAudioItem;
                var vmAudioPreview = await vm.PrepareAudioPreviewAsync();
                Assert.True(vmAudioPreview.Success, vmAudioPreview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(vmAudioPreview.WavBytes!, out _));

                // Export USM with DecodeVideoAudioToWav = true
                vm.DecodeVideoAudioToWav = true;
                string vmExportDir = Path.Combine(tempDir, "vm_usm_export");
                var vmExport = await vm.ExportSelectedResourceAsync(vmExportDir, exportRaw: false, exportMetadata: false);
                Assert.True(vmExport.Success, vmExport.ErrorMessage);
                Assert.Contains(vmExport.ExportedFilePaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(vmExport.ExportedFilePaths, p => p.EndsWith(".h264", StringComparison.OrdinalIgnoreCase));

                // Select encrypted USM: refused with blank key, succeeds with explicit UserDecryptionKeyText
                var secretUsm = vm.FilteredResources.Single(r => r.DisplayName == "Secret");
                vm.SelectedResource = secretUsm;
                vm.SelectedStream = vm.SelectedResourceStreams.Single(s => s.StreamId == "audio_00");
                var refusedVmPreview = await vm.PrepareAudioPreviewAsync();
                Assert.False(refusedVmPreview.Success);

                vm.UserDecryptionKeyText = $"0x{encKey:X16}";
                vm.SelectedStream = vm.SelectedResourceStreams.Single(s => s.StreamId == "audio_00");
                var unlockedVmPreview = await vm.PrepareAudioPreviewAsync();
                Assert.True(unlockedVmPreview.Success, unlockedVmPreview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(unlockedVmPreview.WavBytes!, out _));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void StreamingVsWholeFileBuffering_MultiMiBBenchmarks_VerifyBitExactParityAndWriteJson()
        {
            string tempDir = CreateTempDir("mw_bench");
            try
            {
                const int payloadMiB = 16;
                const int payloadBytes = payloadMiB * 1024 * 1024;

                // 1) 16 MiB synthetic CRIWARE Sofdec .usm (256 x 64 KiB @SFV video chunks + @SFA ADX audio chunks)
                string usmPath = Path.Combine(tempDir, "movie_16mib.usm");
                WriteLargeSyntheticUsm(usmPath, videoChunkCount: 256, videoChunkBytes: 64 * 1024);

                // 2) 16 MiB synthetic FMOD .bank (RIFF/FEV + FSB5 PCM16 subsound)
                string fmodPath = Path.Combine(tempDir, "music_16mib.bank");
                WriteLargeSyntheticFmodBank(fmodPath, pcmByteLength: payloadBytes);

                // 3) 16 MiB synthetic CRIWARE .awb (AFS2 v2 archive with large WAV entry)
                string awbPath = Path.Combine(tempDir, "streams_16mib.awb");
                WriteLargeSyntheticAwb(awbPath, pcmByteLength: payloadBytes);

                // 4) 16 MiB synthetic Wwise .bnk (BKHD + DIDX + DATA + HIRC with large PCM16 .wem)
                string bnkPath = Path.Combine(tempDir, "soundbank_16mib.bnk");
                WriteLargeSyntheticWwiseBank(bnkPath, pcmByteLength: payloadBytes);

                var results = new List<object>();

                // ---- Benchmark 1: CRIWARE USM (16 MiB) Inspect + Demux ----
                {
                    long fileSize = new FileInfo(usmPath).Length;
                    string beforeOut = Path.Combine(tempDir, "usm_before");
                    string afterOut = Path.Combine(tempDir, "usm_after");

                    // Warmup
                    using (var wfs = File.OpenRead(usmPath))
                    {
                        _ = CriUsmParser.Inspect(wfs, "movie_16mib.usm");
                    }

                    // BEFORE: whole-file File.ReadAllBytes + MemoryStream inspect & demux
                    var before = Measure(() =>
                    {
                        byte[] allBytes = File.ReadAllBytes(usmPath);
                        using var ms = new MemoryStream(allBytes, writable: false);
                        var doc = CriUsmParser.Inspect(ms, "movie_16mib.usm");
                        Assert.NotEmpty(doc.Tracks);
                        ms.Position = 0;
                        var demux = CriUsmParser.DemuxStreams(ms, "movie_16mib.usm", beforeOut, new VideoStreamExtractionOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                        Assert.True(demux.Success);
                    });

                    // AFTER: streaming FileStream inspect & ArrayPool demux
                    var after = Measure(() =>
                    {
                        using var fs = new FileStream(usmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                        var doc = CriUsmParser.Inspect(fs, "movie_16mib.usm");
                        Assert.NotEmpty(doc.Tracks);
                        fs.Position = 0;
                        var demux = CriUsmParser.DemuxStreams(fs, "movie_16mib.usm", afterOut, new VideoStreamExtractionOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                        Assert.True(demux.Success);
                    });

                    AssertDirectoryFilesBitExact(beforeOut, afterOut);
                    double reductionRatio = after.AllocatedBytes > 0 ? (double)before.AllocatedBytes / after.AllocatedBytes : 0.0;
                    Assert.True(after.AllocatedBytes < before.AllocatedBytes / 4,
                        $"USM streaming should allocate far less than whole-file buffering (before={before.AllocatedBytes:N0} B, after={after.AllocatedBytes:N0} B).");

                    _output.WriteLine($"[USM 16 MiB] BEFORE={before.AllocatedBytes:N0} B ({before.ElapsedMs:F1} ms) | AFTER={after.AllocatedBytes:N0} B ({after.ElapsedMs:F1} ms) | Reduction={reductionRatio:F1}x");
                    results.Add(new
                    {
                        format = "criware.usm",
                        operation = "inspect_and_demux",
                        fileSizeBytes = fileSize,
                        beforeAllocatedBytes = before.AllocatedBytes,
                        afterAllocatedBytes = after.AllocatedBytes,
                        allocationReductionFactor = Math.Round(reductionRatio, 2),
                        beforeElapsedMs = Math.Round(before.ElapsedMs, 2),
                        afterElapsedMs = Math.Round(after.ElapsedMs, 2),
                        bitExactParity = true
                    });
                }

                // ---- Benchmark 2: FMOD .bank (16 MiB) Inspect + Export WAV ----
                {
                    long fileSize = new FileInfo(fmodPath).Length;
                    string beforeOut = Path.Combine(tempDir, "fmod_before");
                    string afterOut = Path.Combine(tempDir, "fmod_after");
                    Directory.CreateDirectory(beforeOut);

                    var fmodModule = new FmodAudioModule();
                    var fmodInput = ExternalDiscoveryInput.FromFile(fmodPath, tempDir);

                    // Warmup
                    _ = fmodModule.ContainerReader!.ReadContainer(fmodInput, ExternalResourceLimits.Default);

                    // BEFORE: File.ReadAllBytes + FmodBankParser.Parse(byte[]) + DecodeSubsound(byte[]) -> File.WriteAllBytes
                    var before = Measure(() =>
                    {
                        byte[] allBytes = File.ReadAllBytes(fmodPath);
                        var parsed = FmodBankParser.Parse(allBytes);
                        var dec = FmodBankParser.DecodeSubsound(allBytes, parsed.Subsounds[0]);
                        Assert.True(dec.Success);
                        File.WriteAllBytes(Path.Combine(beforeOut, "big_pcm.wav"), dec.Data);
                    });

                    // AFTER: Streaming ReadContainer + Streaming FmodResourceExporter
                    var after = Measure(() =>
                    {
                        var read = fmodModule.ContainerReader.ReadContainer(fmodInput, ExternalResourceLimits.Default);
                        Assert.True(read.Success);
                        var exp = fmodModule.Exporter!.Export(fmodInput, read.Resource!, afterOut, new ExternalExportOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                        Assert.True(exp.Success);
                    });

                    AssertFilesBitExact(Path.Combine(beforeOut, "big_pcm.wav"), Path.Combine(afterOut, "big_pcm.wav"));
                    double reductionRatio = after.AllocatedBytes > 0 ? (double)before.AllocatedBytes / after.AllocatedBytes : 0.0;
                    Assert.True(after.AllocatedBytes < before.AllocatedBytes / 10,
                        $"FMOD streaming should allocate >10x less than whole-file buffering (before={before.AllocatedBytes:N0} B, after={after.AllocatedBytes:N0} B).");

                    _output.WriteLine($"[FMOD 16 MiB] BEFORE={before.AllocatedBytes:N0} B ({before.ElapsedMs:F1} ms) | AFTER={after.AllocatedBytes:N0} B ({after.ElapsedMs:F1} ms) | Reduction={reductionRatio:F1}x");
                    results.Add(new
                    {
                        format = "fmod.bank",
                        operation = "inspect_and_export_wav",
                        fileSizeBytes = fileSize,
                        beforeAllocatedBytes = before.AllocatedBytes,
                        afterAllocatedBytes = after.AllocatedBytes,
                        allocationReductionFactor = Math.Round(reductionRatio, 2),
                        beforeElapsedMs = Math.Round(before.ElapsedMs, 2),
                        afterElapsedMs = Math.Round(after.ElapsedMs, 2),
                        bitExactParity = true
                    });
                }

                // ---- Benchmark 3: CRIWARE .awb (16 MiB) Inspect + Export WAV ----
                {
                    long fileSize = new FileInfo(awbPath).Length;
                    string beforeOut = Path.Combine(tempDir, "awb_before");
                    string afterOut = Path.Combine(tempDir, "awb_after");
                    Directory.CreateDirectory(beforeOut);

                    var criModule = new CriwareAudioModule();
                    var awbInput = ExternalDiscoveryInput.FromFile(awbPath, tempDir);

                    // Warmup
                    _ = criModule.ContainerReader!.ReadContainer(awbInput, ExternalResourceLimits.Default);

                    // BEFORE: File.ReadAllBytes + CriAwbReader.Read(byte[]) + slice copy -> File.WriteAllBytes
                    var before = Measure(() =>
                    {
                        byte[] allBytes = File.ReadAllBytes(awbPath);
                        var archive = CriAwbReader.Read(allBytes);
                        byte[] payload = CriAwbReader.SliceEntry(allBytes, archive.Entries[0]).ToArray();
                        File.WriteAllBytes(Path.Combine(beforeOut, "streams_16mib_0000.wav"), payload);
                    });

                    // AFTER: Streaming ReadContainer + Streaming CriwareResourceExporter
                    var after = Measure(() =>
                    {
                        var read = criModule.ContainerReader.ReadContainer(awbInput, ExternalResourceLimits.Default);
                        Assert.True(read.Success);
                        var exp = criModule.Exporter!.Export(awbInput, read.Resource!, afterOut, new ExternalExportOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                        Assert.True(exp.Success);
                    });

                    AssertFilesBitExact(Path.Combine(beforeOut, "streams_16mib_0000.wav"), Path.Combine(afterOut, "streams_16mib_0000.wav"));
                    double reductionRatio = after.AllocatedBytes > 0 ? (double)before.AllocatedBytes / after.AllocatedBytes : 0.0;
                    Assert.True(after.AllocatedBytes < before.AllocatedBytes / 10,
                        $"AWB streaming should allocate >10x less than whole-file buffering (before={before.AllocatedBytes:N0} B, after={after.AllocatedBytes:N0} B).");

                    _output.WriteLine($"[AWB 16 MiB] BEFORE={before.AllocatedBytes:N0} B ({before.ElapsedMs:F1} ms) | AFTER={after.AllocatedBytes:N0} B ({after.ElapsedMs:F1} ms) | Reduction={reductionRatio:F1}x");
                    results.Add(new
                    {
                        format = "criware.awb",
                        operation = "inspect_and_export_wav",
                        fileSizeBytes = fileSize,
                        beforeAllocatedBytes = before.AllocatedBytes,
                        afterAllocatedBytes = after.AllocatedBytes,
                        allocationReductionFactor = Math.Round(reductionRatio, 2),
                        beforeElapsedMs = Math.Round(before.ElapsedMs, 2),
                        afterElapsedMs = Math.Round(after.ElapsedMs, 2),
                        bitExactParity = true
                    });
                }

                // ---- Benchmark 4: Wwise .bnk (16 MiB) Inspect + Export WAV ----
                {
                    long fileSize = new FileInfo(bnkPath).Length;
                    string beforeOut = Path.Combine(tempDir, "bnk_before");
                    string afterOut = Path.Combine(tempDir, "bnk_after");
                    Directory.CreateDirectory(beforeOut);

                    var wwiseModule = new WwiseAudioModule();
                    var bnkInput = ExternalDiscoveryInput.FromFile(bnkPath, tempDir);

                    // Warmup
                    _ = wwiseModule.ContainerReader!.ReadContainer(bnkInput, ExternalResourceLimits.Default);

                    // BEFORE: File.ReadAllBytes + WwiseBankParser.Parse(byte[]) + WwiseWemParser.DecodeToWav(byte[]) -> File.WriteAllBytes
                    var before = Measure(() =>
                    {
                        byte[] allBytes = File.ReadAllBytes(bnkPath);
                        var bank = WwiseBankParser.Parse(allBytes);
                        var media = bank.EmbeddedMedia[0];
                        byte[] wemSlice = allBytes.AsSpan(media.DataOffsetInContainer, media.DataSize).ToArray();
                        var dec = WwiseWemParser.DecodeToWav(wemSlice, media.WemInfo);
                        Assert.True(dec.Success);
                        File.WriteAllBytes(Path.Combine(beforeOut, "soundbank_16mib_wem_9001.wav"), dec.Data);
                    });

                    // AFTER: Streaming ReadContainer + Streaming WwiseResourceExporter
                    var after = Measure(() =>
                    {
                        var read = wwiseModule.ContainerReader.ReadContainer(bnkInput, ExternalResourceLimits.Default);
                        Assert.True(read.Success);
                        var exp = wwiseModule.Exporter!.Export(bnkInput, read.Resource!, afterOut, new ExternalExportOptions { WriteMetadataSidecar = false, OverwriteExisting = true });
                        Assert.True(exp.Success);
                    });

                    string afterWavPath = Directory.EnumerateFiles(afterOut, "*.wav").Single();
                    AssertFilesBitExact(Path.Combine(beforeOut, "soundbank_16mib_wem_9001.wav"), afterWavPath);
                    double reductionRatio = after.AllocatedBytes > 0 ? (double)before.AllocatedBytes / after.AllocatedBytes : 0.0;
                    Assert.True(after.AllocatedBytes < before.AllocatedBytes / 10,
                        $"Wwise BNK streaming should allocate >10x less than whole-file buffering (before={before.AllocatedBytes:N0} B, after={after.AllocatedBytes:N0} B).");

                    _output.WriteLine($"[BNK 16 MiB] BEFORE={before.AllocatedBytes:N0} B ({before.ElapsedMs:F1} ms) | AFTER={after.AllocatedBytes:N0} B ({after.ElapsedMs:F1} ms) | Reduction={reductionRatio:F1}x");
                    results.Add(new
                    {
                        format = "wwise.bnk",
                        operation = "inspect_and_export_wav",
                        fileSizeBytes = fileSize,
                        beforeAllocatedBytes = before.AllocatedBytes,
                        afterAllocatedBytes = after.AllocatedBytes,
                        allocationReductionFactor = Math.Round(reductionRatio, 2),
                        beforeElapsedMs = Math.Round(before.ElapsedMs, 2),
                        afterElapsedMs = Math.Round(after.ElapsedMs, 2),
                        bitExactParity = true
                    });
                }

                // Write structured benchmark report under gitignored scratch/benchmarks/external-middleware/benchmarks.json
                string? worktreeRoot = TryFindWorktreeRoot();
                if (!string.IsNullOrWhiteSpace(worktreeRoot))
                {
                    string benchDir = Path.Combine(worktreeRoot, "scratch", "benchmarks", "external-middleware");
                    Directory.CreateDirectory(benchDir);
                    string benchPath = Path.Combine(benchDir, "benchmarks.json");
                    var envelope = new
                    {
                        schemaVersion = 1,
                        generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        payloadMiB,
                        runtime = Environment.Version.ToString(),
                        benchmarks = results
                    };
                    string json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(benchPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ---- Measurement & Parity Helpers ----

        private readonly record struct BenchmarkSample(long AllocatedBytes, double ElapsedMs);

        private static BenchmarkSample Measure(Action action)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            return new BenchmarkSample(Math.Max(0L, allocAfter - allocBefore), sw.Elapsed.TotalMilliseconds);
        }

        private static void AssertDirectoryFilesBitExact(string dirA, string dirB)
        {
            var filesA = Directory.GetFiles(dirA).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
            var filesB = Directory.GetFiles(dirB).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(filesA.Length, filesB.Length);
            Assert.NotEmpty(filesA);
            for (int i = 0; i < filesA.Length; i++)
            {
                Assert.Equal(Path.GetFileName(filesA[i]), Path.GetFileName(filesB[i]));
                AssertFilesBitExact(filesA[i], filesB[i]);
            }
        }

        private static void AssertFilesBitExact(string pathA, string pathB)
        {
            Assert.Equal(new FileInfo(pathA).Length, new FileInfo(pathB).Length);
            byte[] hashA;
            byte[] hashB;
            using (var fsA = File.OpenRead(pathA)) hashA = SHA256.HashData(fsA);
            using (var fsB = File.OpenRead(pathB)) hashB = SHA256.HashData(fsB);
            Assert.Equal(hashA, hashB);
        }

        private static string? TryFindWorktreeRoot()
        {
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 12 && !string.IsNullOrWhiteSpace(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "AssetStudio.sln")))
                {
                    return dir;
                }

                dir = Directory.GetParent(dir)?.FullName;
            }

            return null;
        }

        // ---- Large Benchmark Fixture Writers ----

        private static void WriteLargeSyntheticUsm(string path, int videoChunkCount, int videoChunkBytes)
        {
            byte[] adx = BuildAdxStream(3, 2, 44100, 1024, false, 0, 0, false);
            byte[] videoChunkPayload = BuildPatternPayload(videoChunkBytes, seed: 0x42);

            byte[] cridTable = BuildUtfTable("CRIUSF_DIR_STREAM",
                new[]
                {
                    new UtfCol("stmid", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("chno", CriUtfColumnType.Int16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("filename", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_CRID, ["chno"] = (short)-1, ["filename"] = "movie_16mib.usm" },
                    new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_SFV, ["chno"] = (short)0, ["filename"] = "video.h264" },
                    new Dictionary<string, object?> { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)0, ["filename"] = "audio.adx" }
                });

            byte[] sfvHeader = BuildUtfTable("VIDEO_HDRINFO",
                new[]
                {
                    new UtfCol("width", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("height", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("framerate_n", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("framerate_d", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("total_frames", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("mpeg_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["width"] = 1920u, ["height"] = 1080u, ["framerate_n"] = 60u, ["framerate_d"] = 1u, ["total_frames"] = (uint)videoChunkCount, ["mpeg_codec"] = 5u }
                });

            byte[] sfaHeader = BuildUtfTable("AUDIO_HDRINFO",
                new[]
                {
                    new UtfCol("audio_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("num_channels", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("total_samples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["audio_codec"] = 2u, ["sampling_rate"] = 44100u, ["num_channels"] = 2u, ["total_samples"] = 1024u }
                });

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            WriteUsmChunk(fs, CriUsmParser.FourCC_CRID, 0, CriUsmDataType.Header, cridTable);
            WriteUsmChunk(fs, CriUsmParser.FourCC_SFV, 0, CriUsmDataType.Header, sfvHeader);
            WriteUsmChunk(fs, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.Header, sfaHeader);
            WriteUsmChunk(fs, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.StreamData, adx);
            for (int i = 0; i < videoChunkCount; i++)
            {
                WriteUsmChunk(fs, CriUsmParser.FourCC_SFV, 0, CriUsmDataType.StreamData, videoChunkPayload);
            }
            WriteUsmChunk(fs, CriUsmParser.FourCC_SFV, 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   ===============\0"));
            WriteUsmChunk(fs, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.SectionEnd, Encoding.ASCII.GetBytes("#CONTENTS END   ===============\0"));
        }

        private static void WriteLargeSyntheticFmodBank(string path, int pcmByteLength)
        {
            uint sampleCount = (uint)(pcmByteLength / 2);
            byte[] nameBytes = Encoding.UTF8.GetBytes("big_pcm\0");
            int nameTableSize = 4 + nameBytes.Length;
            int sampleHeaderSize = 8;

            byte[] fsbHeader = new byte[60 + sampleHeaderSize + nameTableSize];
            Encoding.ASCII.GetBytes("FSB5").CopyTo(fsbHeader, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(12, 4), (uint)sampleHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(16, 4), (uint)nameTableSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(20, 4), (uint)pcmByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);

            ulong packed = (8UL << 1) | (0UL << 5) | (0UL << 7) | ((ulong)sampleCount << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(fsbHeader.AsSpan(60, 8), packed);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(68, 4), 4u);
            nameBytes.CopyTo(fsbHeader, 72);

            uint sndSize = (uint)(fsbHeader.Length + pcmByteLength);
            uint riffSize = 4u + 8u + sndSize;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            Span<byte> hdr = stackalloc byte[20];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(hdr.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), riffSize);
            Encoding.ASCII.GetBytes("FEV ").CopyTo(hdr.Slice(8, 4));
            Encoding.ASCII.GetBytes("SND ").CopyTo(hdr.Slice(12, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), sndSize);
            fs.Write(hdr);
            fs.Write(fsbHeader);

            byte[] chunk = BuildSinePcm16(32 * 1024, 44100, channels: 1);
            int remaining = pcmByteLength;
            while (remaining > 0)
            {
                int toWrite = Math.Min(remaining, chunk.Length);
                fs.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }
        }

        private static void WriteLargeSyntheticAwb(string path, int pcmByteLength)
        {
            uint wavTotal = (uint)(44 + pcmByteLength);
            const ushort alignment = 32;
            int headerLen = 16 + 2 + 8;
            int entryOffset = AlignUp(headerLen, alignment);
            int endOffset = AlignUp(entryOffset + (int)wavTotal, alignment);

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            byte[] afsHdr = new byte[entryOffset];
            Encoding.ASCII.GetBytes("AFS2").CopyTo(afsHdr, 0);
            afsHdr[4] = 2;
            afsHdr[5] = 4;
            afsHdr[6] = 2;
            BinaryPrimitives.WriteUInt32LittleEndian(afsHdr.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt16LittleEndian(afsHdr.AsSpan(12, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(afsHdr.AsSpan(14, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(afsHdr.AsSpan(16, 2), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(afsHdr.AsSpan(18, 4), (uint)entryOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(afsHdr.AsSpan(22, 4), (uint)(entryOffset + wavTotal));
            fs.Write(afsHdr);

            Span<byte> wavHdr = stackalloc byte[44];
            WriteStandardPcmWavHeader(wavHdr, sampleRate: 44100, channels: 1, bitsPerSample: 16, dataBytes: (uint)pcmByteLength);
            fs.Write(wavHdr);

            byte[] chunk = BuildSinePcm16(32 * 1024, 44100, channels: 1);
            int remaining = pcmByteLength;
            while (remaining > 0)
            {
                int toWrite = Math.Min(remaining, chunk.Length);
                fs.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }

            int trailingPad = endOffset - (entryOffset + (int)wavTotal);
            if (trailingPad > 0)
            {
                fs.Write(new byte[trailingPad]);
            }
        }

        private static void WriteLargeSyntheticWwiseBank(string path, int pcmByteLength)
        {
            uint wemSize = (uint)(44 + pcmByteLength);
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);

            byte[] bkhd = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), 99u);
            WriteChunk(fs, "BKHD", bkhd);

            byte[] didx = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), 9001u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), wemSize);
            WriteChunk(fs, "DIDX", didx);

            Span<byte> dataHdr = stackalloc byte[8];
            Encoding.ASCII.GetBytes("DATA").CopyTo(dataHdr.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(dataHdr.Slice(4, 4), wemSize);
            fs.Write(dataHdr);

            Span<byte> wavHdr = stackalloc byte[44];
            WriteStandardPcmWavHeader(wavHdr, sampleRate: 48000, channels: 2, bitsPerSample: 16, dataBytes: (uint)pcmByteLength);
            fs.Write(wavHdr);

            byte[] chunk = BuildSinePcm16(32 * 1024, 48000, channels: 2);
            int remaining = pcmByteLength;
            while (remaining > 0)
            {
                int toWrite = Math.Min(remaining, chunk.Length);
                fs.Write(chunk, 0, toWrite);
                remaining -= toWrite;
            }
        }

        // ---- FMOD Builders ----

        private static byte[] BuildFsb5Single(
            UnityAudioCodec codec,
            uint freqId,
            uint chBits,
            uint sampleCount,
            byte[] sampleData,
            string sampleName,
            uint? loopStart,
            uint? loopEnd,
            bool encrypted)
        {
            bool hasLoop = loopStart.HasValue && loopEnd.HasValue;
            using var shMs = new MemoryStream();
            ulong packed = (hasLoop ? 1UL : 0UL)
                | ((ulong)(freqId & 0xFu) << 1)
                | ((ulong)(chBits & 0x3u) << 5)
                | (0UL << 7)
                | ((ulong)(sampleCount & 0x3FFFFFFFu) << 34);
            WriteU64Le(shMs, packed);
            if (hasLoop)
            {
                uint rawChunk = (3u << 25) | (8u << 1) | 0u;
                WriteU32Le(shMs, rawChunk);
                WriteU32Le(shMs, loopStart!.Value);
                WriteU32Le(shMs, loopEnd!.Value);
            }
            byte[] sampleHeaders = shMs.ToArray();

            byte[] nameUtf8 = Encoding.UTF8.GetBytes(sampleName + "\0");
            using var ntMs = new MemoryStream();
            WriteU32Le(ntMs, 4u);
            ntMs.Write(nameUtf8);
            byte[] nameTable = ntMs.ToArray();

            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes("FSB5"));
            WriteU32Le(ms, 1u);
            WriteU32Le(ms, 1u);
            WriteU32Le(ms, (uint)sampleHeaders.Length);
            WriteU32Le(ms, (uint)nameTable.Length);
            WriteU32Le(ms, (uint)sampleData.Length);
            WriteU32Le(ms, (uint)codec);
            WriteU32Le(ms, 0u);
            WriteU32Le(ms, encrypted ? 0x00000001u : 0u);
            ms.Write(new byte[24]);
            ms.Write(sampleHeaders);
            ms.Write(nameTable);
            ms.Write(sampleData);
            return ms.ToArray();
        }

        private static byte[] BuildSinePcm8(int samples, int rate)
        {
            byte[] data = new byte[samples];
            for (int i = 0; i < samples; i++)
            {
                double v = Math.Sin(2.0 * Math.PI * 440.0 * i / rate);
                data[i] = (byte)Math.Clamp((int)Math.Round(v * 100.0 + 128.0), 0, 255);
            }
            return data;
        }

        private static byte[] BuildSinePcm16(int frames, int rate, int channels)
        {
            byte[] data = new byte[frames * channels * 2];
            for (int i = 0; i < frames; i++)
            {
                short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / rate) * 12000.0);
                for (int c = 0; c < channels; c++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan((i * channels + c) * 2, 2), s);
                }
            }
            return data;
        }

        private static byte[] BuildSinePcm24(int samples, int rate)
        {
            byte[] data = new byte[samples * 3];
            for (int i = 0; i < samples; i++)
            {
                int val = (int)(Math.Sin(2.0 * Math.PI * 440.0 * i / rate) * 4_000_000.0);
                data[i * 3] = (byte)(val & 0xFF);
                data[i * 3 + 1] = (byte)((val >> 8) & 0xFF);
                data[i * 3 + 2] = (byte)((val >> 16) & 0xFF);
            }
            return data;
        }

        private static byte[] BuildSinePcm32(int samples, int rate)
        {
            byte[] data = new byte[samples * 4];
            for (int i = 0; i < samples; i++)
            {
                int val = (int)(Math.Sin(2.0 * Math.PI * 440.0 * i / rate) * 1_000_000_000.0);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4, 4), val);
            }
            return data;
        }

        private static byte[] BuildSineFloat(int samples, int rate)
        {
            byte[] data = new byte[samples * 4];
            for (int i = 0; i < samples; i++)
            {
                float val = (float)(Math.Sin(2.0 * Math.PI * 440.0 * i / rate) * 0.5);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4, 4), val);
            }
            return data;
        }

        private static byte[] BuildImaAdpcmBlock(int channels, short predictor, byte stepIndex)
        {
            byte[] block = new byte[36 * channels];
            for (int c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(c * 4, 2), predictor);
                block[c * 4 + 2] = stepIndex;
                block[c * 4 + 3] = 0;
            }
            for (int i = 4 * channels; i < block.Length; i++)
            {
                block[i] = (byte)((i * 37 + 11) & 0xFF);
            }
            return block;
        }

        private static byte[] BuildFadpcmBlock(int channels)
        {
            byte[] block = new byte[140 * channels];
            for (int c = 0; c < channels; c++)
            {
                int baseOff = c * 140;
                BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(baseOff, 4), 0x11111111u);
                BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(baseOff + 4, 4), 0x22222222u);
                BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(baseOff + 8, 2), 1200);
                BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(baseOff + 10, 2), 900);
                for (int i = 12; i < 140; i++)
                {
                    block[baseOff + i] = (byte)((i * 19 + 5) & 0xFF);
                }
            }
            return block;
        }

        // ---- Wwise Builders ----

        private static byte[] BuildWemPcm16(int sampleRate, int channels, int frames, uint? loopStart, uint? loopEnd)
        {
            byte[] pcm = BuildSinePcm16(frames, sampleRate, channels);
            using var body = new MemoryStream();
            byte[] fmt = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 16);
            WriteChunk(body, "fmt ", fmt);
            WriteChunk(body, "data", pcm);
            if (loopStart.HasValue && loopEnd.HasValue)
            {
                byte[] smpl = new byte[60];
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(44, 4), loopStart.Value);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(48, 4), loopEnd.Value);
                WriteChunk(body, "smpl", smpl);
            }
            return WrapRiff("WAVE", body.ToArray());
        }

        private static byte[] BuildWemFloat(int sampleRate, int channels, int frames)
        {
            byte[] floats = BuildSineFloat(frames * channels, sampleRate);
            using var body = new MemoryStream();
            byte[] fmt = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * channels * 4));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)(channels * 4));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 32);
            WriteChunk(body, "fmt ", fmt);
            WriteChunk(body, "data", floats);
            return WrapRiff("WAVE", body.ToArray());
        }

        private static byte[] BuildWemIma(WwiseWemCodec codec, int sampleRate, int channels, int blockAlign, int blocks)
        {
            byte[] payload = new byte[blockAlign * blocks];
            for (int b = 0; b < blocks; b++)
            {
                byte[] blk = BuildImaAdpcmBlock(channels, (short)(500 * (b + 1)), 10);
                Buffer.BlockCopy(blk, 0, payload, b * blockAlign, Math.Min(blk.Length, blockAlign));
            }

            using var body = new MemoryStream();
            byte[] fmt = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)codec);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * blockAlign / 64));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 4);
            WriteChunk(body, "fmt ", fmt);
            WriteChunk(body, "data", payload);
            return WrapRiff("WAVE", body.ToArray());
        }

        private static byte[] BuildWwiseVorbisEmbeddedFmt42(int sampleRate, int channels, uint sampleCount, uint loopStart, uint loopEnd)
        {
            var bw = new LsbBitWriter();
            bw.WriteBits(1u, 8);  // 2 codebooks
            bw.WriteBits(0u, 10); // codebookId0 = 0
            bw.WriteBits(1u, 10); // codebookId1 = 1

            bw.WriteBits(0u, 6);  // 1 floor
            bw.WriteBits(1u, 5);  // floor1_partitions = 1
            bw.WriteBits(0u, 4);  // partition_class[0] = 0
            bw.WriteBits(0u, 3);  // class_dimensions_less1 = 0
            bw.WriteBits(0u, 2);  // class_subclasses = 0
            bw.WriteBits(1u, 8);  // subclass_book_plus1 = 1 -> book 0
            bw.WriteBits(0u, 2);  // multiplier_less1 = 0
            bw.WriteBits(4u, 4);  // rangebits = 4
            bw.WriteBits(5u, 4);  // X[0]

            bw.WriteBits(0u, 6);  // 1 residue
            bw.WriteBits(0u, 2);  // residue_type = 0
            bw.WriteBits(0u, 24); // begin
            bw.WriteBits(64u, 24);// end
            bw.WriteBits(15u, 24);// partition_size_less1
            bw.WriteBits(0u, 6);  // classifications_less1 = 0
            bw.WriteBits(0u, 8);  // classbook = 0
            bw.WriteBits(1u, 3);  // low_bits = 1
            bw.WriteBits(0u, 1);  // high_bits = 0
            bw.WriteBits(1u, 8);  // residue_book = 1

            bw.WriteBits(0u, 6);  // 1 mapping
            bw.WriteBits(0u, 1);  // submaps_flag = 0
            if (channels > 1)
            {
                bw.WriteBits(1u, 1);
                bw.WriteBits(0u, 8);
                int chBits = 0;
                for (int v = channels - 1; v > 0; v >>= 1) chBits++;
                bw.WriteBits(0u, chBits);
                bw.WriteBits(1u, chBits);
            }
            else
            {
                bw.WriteBits(0u, 1);
            }
            bw.WriteBits(0u, 2);
            bw.WriteBits(0u, 8);
            bw.WriteBits(0u, 8);
            bw.WriteBits(0u, 8);

            bw.WriteBits(1u, 6);  // 2 modes
            bw.WriteBits(0u, 1);
            bw.WriteBits(0u, 8);
            bw.WriteBits(1u, 1);
            bw.WriteBits(0u, 8);
            byte[] setupPacket = bw.ToArray();

            using var dataMs = new MemoryStream();
            WriteU16Le(dataMs, (ushort)setupPacket.Length);
            dataMs.Write(setupPacket);
            uint firstAudioOffset = (uint)dataMs.Position;

            int[] modes = { 0, 1, 1, 0 };
            for (int i = 0; i < modes.Length; i++)
            {
                byte[] pkt = new byte[12];
                pkt[0] = (byte)((modes[i] & 1) | ((i + 1) << 1));
                for (int b = 1; b < pkt.Length; b++) pkt[b] = (byte)(0x10 + i + b);
                WriteU16Le(dataMs, (ushort)pkt.Length);
                dataMs.Write(pkt);
            }
            byte[] dataPayload = dataMs.ToArray();

            byte[] fmt = new byte[0x42];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 0x30); // cbSize = 0x42 - 0x12

            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x00, 4), sampleCount);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x04, 4), 0x000000D9u); // mod_signal -> modPackets=true
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x10, 4), 0u); // setupPacketOffset
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x14, 4), firstAudioOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x24, 4), 0xEC69CB18u); // uid
            fmt[0x18 + 0x28] = 8;  // bs0 = 256
            fmt[0x18 + 0x29] = 11; // bs1 = 2048

            using var body = new MemoryStream();
            WriteChunk(body, "fmt ", fmt);
            WriteChunk(body, "data", dataPayload);
            byte[] wem = WrapRiff("WAVE", body.ToArray());
            if (loopEnd > loopStart)
            {
                wem = AudioMetadataExporter.InjectWavSmplChunk(wem, loopStart, loopEnd, sampleRate);
            }
            return wem;
        }

        private static byte[] BuildRichWwiseBank(
            uint bankId,
            string bankName,
            (uint MediaId, byte[] WemBytes)[] embeddedMedia,
            uint? externalMediaId)
        {
            using var bnkMs = new MemoryStream();

            // BKHD
            byte[] bkhd = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);
            WriteChunk(bnkMs, "BKHD", bkhd);

            // DIDX + DATA
            using var didxMs = new MemoryStream();
            using var dataMs = new MemoryStream();
            foreach (var (mediaId, wem) in embeddedMedia)
            {
                WriteU32Le(didxMs, mediaId);
                WriteU32Le(didxMs, (uint)dataMs.Position);
                WriteU32Le(didxMs, (uint)wem.Length);
                dataMs.Write(wem);
            }
            WriteChunk(bnkMs, "DIDX", didxMs.ToArray());
            WriteChunk(bnkMs, "DATA", dataMs.ToArray());

            // HIRC: Sound 1 (embeddedMedia[0]), optional Sound 2 (externalMediaId), SwitchContainer -> RandomSequenceContainer -> Action -> Event
            using var hircMs = new MemoryStream();
            var hircItems = new List<(byte Type, byte[] Body)>();

            // Sound 1 (objectId = 200, embedded)
            {
                using var s = new MemoryStream();
                WriteU32Le(s, 200u); // objId
                WriteU32Le(s, 0x00010001u); // pluginId
                s.WriteByte(0); // streamType = embedded
                WriteU32Le(s, embeddedMedia[0].MediaId);
                WriteU32Le(s, (uint)embeddedMedia[0].WemBytes.Length);
                hircItems.Add((2, s.ToArray()));
            }

            uint switchChildrenSecondId = 200u;
            if (externalMediaId.HasValue)
            {
                using var s = new MemoryStream();
                WriteU32Le(s, 201u); // objId
                WriteU32Le(s, 0x00010001u);
                s.WriteByte(2); // streamType = streaming external
                WriteU32Le(s, externalMediaId.Value);
                WriteU32Le(s, 0u);
                hircItems.Add((2, s.ToArray()));
                switchChildrenSecondId = 201u;
            }

            // SwitchContainer (type 6, objId = 300) containing [200, 201]
            {
                using var c = new MemoryStream();
                WriteU32Le(c, 300u);
                WriteU32Le(c, externalMediaId.HasValue ? 2u : 1u);
                WriteU32Le(c, 200u);
                if (externalMediaId.HasValue)
                {
                    WriteU32Le(c, switchChildrenSecondId);
                }
                hircItems.Add((6, c.ToArray()));
            }

            // RandomSequenceContainer (type 5, objId = 310) containing [300]
            {
                using var c = new MemoryStream();
                WriteU32Le(c, 310u);
                WriteU32Le(c, 1u);
                WriteU32Le(c, 300u);
                hircItems.Add((5, c.ToArray()));
            }

            // EventAction (type 3, objId = 400) -> Play (0x04) -> target 310 (RandomSequenceContainer)
            {
                using var a = new MemoryStream();
                WriteU32Le(a, 400u);
                a.WriteByte(0x02); // scope
                a.WriteByte(0x04); // Play
                WriteU32Le(a, 310u);
                hircItems.Add((3, a.ToArray()));
            }

            // Event (type 4, objId = 5000) -> [400]
            {
                using var e = new MemoryStream();
                WriteU32Le(e, 5000u);
                e.WriteByte(1); // count = 1
                WriteU32Le(e, 400u);
                hircItems.Add((4, e.ToArray()));
            }

            WriteU32Le(hircMs, (uint)hircItems.Count);
            foreach (var (type, body) in hircItems)
            {
                hircMs.WriteByte(type);
                WriteU32Le(hircMs, (uint)body.Length);
                hircMs.Write(body);
            }
            WriteChunk(bnkMs, "HIRC", hircMs.ToArray());

            // STID
            using var stidMs = new MemoryStream();
            WriteU32Le(stidMs, 1u);
            WriteU32Le(stidMs, 1u);
            WriteU32Le(stidMs, bankId);
            byte[] nameBytes = Encoding.UTF8.GetBytes(bankName);
            stidMs.WriteByte((byte)nameBytes.Length);
            stidMs.Write(nameBytes);
            WriteChunk(bnkMs, "STID", stidMs.ToArray());

            return bnkMs.ToArray();
        }

        // ---- CRIWARE Builders ----

        private static byte[] BuildAdxStream(byte version, byte channels, uint sampleRate, uint totalSamples, bool hasLoop, uint loopStart, uint loopEnd, bool encrypted)
        {
            int copyrightOffset = hasLoop ? 0x3C : 0x20;
            int dataOffset = copyrightOffset + 4;
            int blocksPerCh = (int)((totalSamples + 31) / 32);
            byte[] buf = new byte[dataOffset + blocksPerCh * channels * 18];

            buf[0] = 0x80;
            buf[1] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)copyrightOffset);
            buf[4] = 3; // ADX
            buf[5] = 18;
            buf[6] = 4;
            buf[7] = channels;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), totalSamples);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 500);
            buf[18] = version;
            buf[19] = encrypted ? (byte)0x08 : (byte)0x00;

            if (hasLoop)
            {
                int loopOff = version == 4 ? 0x24 : 0x18;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(loopOff, 4), 1u);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(loopOff + 4, 4), loopStart);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(loopOff + 12, 4), loopEnd);
            }

            Encoding.ASCII.GetBytes("(c)CRI").CopyTo(buf, copyrightOffset - 2);

            int pos = dataOffset;
            for (int b = 0; b < blocksPerCh; b++)
            {
                for (int c = 0; c < channels; c++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), 300);
                    for (int k = 2; k < 18; k++)
                    {
                        buf[pos + k] = (byte)(((b + c + k) * 29) & 0xFF);
                    }
                    pos += 18;
                }
            }

            return buf;
        }

        private static byte[] BuildValidSyntheticHca(
            ushort version,
            int channels,
            int sampleRate,
            uint frameCount,
            bool hasLoop,
            uint loopStartFrame,
            uint loopEndFrame,
            ushort cipherType)
        {
            int frameSize = Math.Max(256, channels * 256);
            using var hdrMs = new MemoryStream();
            hdrMs.Write("HCA\0"u8);
            WriteU16Be(hdrMs, version);
            WriteU16Be(hdrMs, 0);

            hdrMs.Write("fmt\0"u8);
            hdrMs.WriteByte((byte)channels);
            hdrMs.WriteByte((byte)((sampleRate >> 16) & 0xFF));
            hdrMs.WriteByte((byte)((sampleRate >> 8) & 0xFF));
            hdrMs.WriteByte((byte)(sampleRate & 0xFF));
            WriteU32Be(hdrMs, frameCount);
            WriteU16Be(hdrMs, 128);
            WriteU16Be(hdrMs, 64);

            hdrMs.Write("comp"u8);
            WriteU16Be(hdrMs, (ushort)frameSize);
            hdrMs.WriteByte(1);
            hdrMs.WriteByte(15);
            hdrMs.WriteByte(1);
            hdrMs.WriteByte(0);
            hdrMs.WriteByte(128);
            hdrMs.WriteByte(64);
            hdrMs.WriteByte(channels == 2 ? (byte)32 : (byte)0);
            hdrMs.WriteByte(8);
            hdrMs.WriteByte(0);
            hdrMs.WriteByte(0);

            if (hasLoop)
            {
                hdrMs.Write("loop"u8);
                WriteU32Be(hdrMs, loopStartFrame);
                WriteU32Be(hdrMs, loopEndFrame);
                WriteU16Be(hdrMs, 128);
                WriteU16Be(hdrMs, 64);
            }

            hdrMs.Write("ciph"u8);
            WriteU16Be(hdrMs, cipherType);

            hdrMs.Write("rva\0"u8);
            Span<byte> rva = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(rva, 1.0f);
            hdrMs.Write(rva);
            WriteU16Be(hdrMs, 0);

            byte[] headerBytes = hdrMs.ToArray();
            ushort headerSize = (ushort)headerBytes.Length;
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(6, 2), headerSize);
            ushort headerCrc = CriHcaDecoder.ComputeCrc16(headerBytes.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(headerSize - 2, 2), headerCrc);

            int baseBands = 64;
            int stereoBands = channels == 2 ? 32 : 0;
            int hfrBands = Math.Max(0, 128 - baseBands - stereoBands);
            int hfrGroups = (hfrBands + 7) / 8;

            using var outMs = new MemoryStream(headerSize + (int)frameCount * frameSize);
            outMs.Write(headerBytes);
            for (int f = 0; f < frameCount; f++)
            {
                outMs.Write(BuildValidHcaFrame(channels, frameSize, baseBands, stereoBands, hfrGroups, f));
            }
            return outMs.ToArray();
        }

        private static byte[] BuildValidHcaFrame(int channels, int frameSize, int baseBands, int stereoBands, int hfrGroups, int frameIndex)
        {
            byte[] frame = new byte[frameSize];
            var bw = new MsbBitWriter(frame);
            const int anl = 120;
            const int evalBoundary = 16;
            bw.WriteBits(0xFFFF, 16);
            bw.WriteBits(anl, 9);
            bw.WriteBits(evalBoundary, 7);

            int packedNoise = (anl << 8) - evalBoundary;
            var resolutions = new int[channels][];
            var codedCounts = new int[channels];

            for (int c = 0; c < channels; c++)
            {
                bool isStereoSecondary = stereoBands > 0 && channels == 2 && c == 1;
                int codedCount = isStereoSecondary ? baseBands : baseBands + stereoBands;
                codedCounts[c] = codedCount;

                bw.WriteBits(6, 3);
                int[] sfs = new int[codedCount];
                for (int i = 0; i < codedCount; i++)
                {
                    sfs[i] = i is >= 2 and <= 5 ? 56 : 0;
                    bw.WriteBits(sfs[i], 6);
                }

                if (isStereoSecondary)
                {
                    for (int sf = 0; sf < 8; sf++) bw.WriteBits(6, 4);
                }
                else if (hfrGroups > 0)
                {
                    for (int g = 0; g < hfrGroups; g++) bw.WriteBits(35, 6);
                }

                resolutions[c] = new int[codedCount];
                for (int i = 0; i < codedCount; i++)
                {
                    int sf = sfs[i];
                    int res = 0;
                    if (sf > 0)
                    {
                        int nl = (packedNoise + i) >> 8;
                        int pos = nl + 1 - ((5 * sf) >> 1);
                        if (pos < 0) res = 15;
                        else if (pos < CriHcaTables.ScaleToResolutionCurve.Length) res = CriHcaTables.ScaleToResolutionCurve[pos];
                        res = Math.Clamp(res, 1, 15);
                    }
                    resolutions[c][i] = res;
                }
            }

            for (int sf = 0; sf < 8; sf++)
            {
                for (int c = 0; c < channels; c++)
                {
                    int codedCount = codedCounts[c];
                    for (int i = 0; i < codedCount; i++)
                    {
                        int res = resolutions[c][i];
                        if (res == 0) continue;
                        int amp = res < 8 ? 1 : Math.Max(1, 1 << Math.Max(0, res - 6));
                        int qVal = i == 3 ? (((sf + frameIndex + c) & 1) == 0 ? amp : -amp) : 0;
                        if (res < 8)
                        {
                            bw.WriteBits(CriHcaTables.QuantizeSpectrumValue[res][qVal + 8], CriHcaTables.QuantizeSpectrumBits[res][qVal + 8]);
                        }
                        else
                        {
                            int magBits = CriHcaTables.QuantizedSpectrumMaxBits[res] - 1;
                            bw.WriteBits(Math.Abs(qVal), magBits);
                            if (qVal != 0) bw.WriteBits(qVal < 0 ? 1 : 0, 1);
                        }
                    }
                }
            }

            ushort crc = CriHcaDecoder.ComputeCrc16(frame.AsSpan(0, frameSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frameSize - 2, 2), crc);
            return frame;
        }

        private static byte[] EncryptHcaType56(byte[] plainHca, ulong key, ushort subkey)
        {
            Assert.True(CriHcaInspector.TryInspect(plainHca, 0, out var hdr, out _) && hdr != null);
            byte[] encrypted = (byte[])plainHca.Clone();

            // Locate 'ciph' tag in header and set cipherType = 56
            int headerSize = hdr!.HeaderSize;
            int ciphPos = -1;
            for (int i = 8; i + 6 <= headerSize - 2; i++)
            {
                if (encrypted[i] == (byte)'c' && encrypted[i + 1] == (byte)'i' && encrypted[i + 2] == (byte)'p' && encrypted[i + 3] == (byte)'h')
                {
                    ciphPos = i;
                    break;
                }
            }
            Assert.True(ciphPos >= 8);
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(ciphPos + 4, 2), 56);
            ushort newHdrCrc = CriHcaDecoder.ComputeCrc16(encrypted.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(headerSize - 2, 2), newHdrCrc);

            byte[] decTable = CriHcaCipher.BuildType56Table(key, subkey);
            byte[] encTable = CriHcaCipher.InvertTable(decTable);
            int frameSize = hdr.FrameSize;
            for (uint f = 0; f < hdr.FrameCount; f++)
            {
                int off = headerSize + (int)f * frameSize;
                CriHcaCipher.ApplyTable(encrypted.AsSpan(off, frameSize - 2), encTable);
                ushort frameCrc = CriHcaDecoder.ComputeCrc16(encrypted.AsSpan(off, frameSize - 2));
                BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(off + frameSize - 2, 2), frameCrc);
            }

            return encrypted;
        }

        private static byte[] BuildAfs2Archive(byte version, byte offsetFieldSize, byte idFieldSize, ushort alignment, ushort subkey, (uint Id, byte[] Payload)[] entries)
        {
            int headerLen = 16 + entries.Length * idFieldSize + (entries.Length + 1) * offsetFieldSize;
            int firstOffset = AlignUp(headerLen, alignment);
            var offsets = new int[entries.Length + 1];
            int cursor = firstOffset;
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = cursor;
                cursor = AlignUp(cursor + entries[i].Payload.Length, alignment);
            }
            offsets[entries.Length] = cursor;

            byte[] result = new byte[cursor];
            Encoding.ASCII.GetBytes("AFS2").CopyTo(result, 0);
            result[4] = version;
            result[5] = offsetFieldSize;
            result[6] = idFieldSize;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8, 4), entries.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14, 2), subkey);

            int pos = 16;
            for (int i = 0; i < entries.Length; i++)
            {
                if (idFieldSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)entries[i].Id);
                else BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(pos, 4), entries[i].Id);
                pos += idFieldSize;
            }
            for (int i = 0; i <= entries.Length; i++)
            {
                if (offsetFieldSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)offsets[i]);
                else BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(pos, 4), offsets[i]);
                pos += offsetFieldSize;
            }
            for (int i = 0; i < entries.Length; i++)
            {
                Buffer.BlockCopy(entries[i].Payload, 0, result, offsets[i], entries[i].Payload.Length);
            }
            return result;
        }

        private static byte[] BuildAcbWithEmbeddedAndStreamingWaveforms(string bankName, byte[] embeddedAwb)
        {
            byte[] cueTable = BuildUtfTable("CueTable",
                new[]
                {
                    new UtfCol("CueId", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("ReferenceType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("ReferenceIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["CueId"] = 0u, ["ReferenceType"] = (byte)1, ["ReferenceIndex"] = (ushort)0 },
                    new Dictionary<string, object?> { ["CueId"] = 1u, ["ReferenceType"] = (byte)1, ["ReferenceIndex"] = (ushort)1 },
                    new Dictionary<string, object?> { ["CueId"] = 2u, ["ReferenceType"] = (byte)1, ["ReferenceIndex"] = (ushort)2 }
                });

            byte[] cueNameTable = BuildUtfTable("CueNameTable",
                new[]
                {
                    new UtfCol("CueName", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["CueName"] = "sfx_adx_loop", ["CueIndex"] = (ushort)0 },
                    new Dictionary<string, object?> { ["CueName"] = "bgm_hca_plain", ["CueIndex"] = (ushort)1 },
                    new Dictionary<string, object?> { ["CueName"] = "bgm_hca_protected", ["CueIndex"] = (ushort)2 }
                });

            byte[] waveformTable = BuildUtfTable("WaveformTable",
                new[]
                {
                    new UtfCol("MemoryAwbId", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("StreamAwbId", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("EncodeType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("Streaming", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0, ["StreamAwbId"] = (ushort)0xFFFF, ["EncodeType"] = (byte)0, ["Streaming"] = (byte)0 },
                    new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)1, ["StreamAwbId"] = (ushort)0xFFFF, ["EncodeType"] = (byte)2, ["Streaming"] = (byte)0 },
                    new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0xFFFF, ["StreamAwbId"] = (ushort)0, ["EncodeType"] = (byte)2, ["Streaming"] = (byte)1 }
                });

            return BuildUtfTable("Header",
                new[]
                {
                    new UtfCol("Name", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("Version", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueNameTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("WaveformTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("AwbFile", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["Name"] = bankName,
                        ["Version"] = 0x01320000u,
                        ["CueTable"] = cueTable,
                        ["CueNameTable"] = cueNameTable,
                        ["WaveformTable"] = waveformTable,
                        ["AwbFile"] = embeddedAwb
                    }
                });
        }

        private static byte[] BuildAcbSingleEmbedded(string bankName, byte[] embeddedAwb)
        {
            byte[] cueTable = BuildUtfTable("CueTable",
                new[]
                {
                    new UtfCol("CueId", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("ReferenceType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("ReferenceIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[] { new Dictionary<string, object?> { ["CueId"] = 0u, ["ReferenceType"] = (byte)1, ["ReferenceIndex"] = (ushort)0 } });

            byte[] cueNameTable = BuildUtfTable("CueNameTable",
                new[]
                {
                    new UtfCol("CueName", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[] { new Dictionary<string, object?> { ["CueName"] = "click_adx", ["CueIndex"] = (ushort)0 } });

            byte[] waveformTable = BuildUtfTable("WaveformTable",
                new[]
                {
                    new UtfCol("MemoryAwbId", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("EncodeType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("Streaming", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[] { new Dictionary<string, object?> { ["MemoryAwbId"] = (ushort)0, ["EncodeType"] = (byte)0, ["Streaming"] = (byte)0 } });

            return BuildUtfTable("Header",
                new[]
                {
                    new UtfCol("Name", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("CueNameTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("WaveformTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("AwbFile", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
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

        // ---- USM Builder ----

        private static byte[] BuildRichUsm(
            byte[] h264Video,
            byte[] adxAudio,
            byte[]? hcaAudio,
            byte[]? rawPcmAudio,
            byte[]? subtitlePayload,
            byte[]? alphaPayload,
            bool encrypted,
            ulong? encryptionKey)
        {
            var cridRows = new List<Dictionary<string, object?>>
            {
                new() { ["stmid"] = CriUsmParser.FourCC_CRID, ["chno"] = (short)-1, ["filename"] = "cutscene.usm", ["enc_type"] = encrypted ? (byte)1 : (byte)0 },
                new() { ["stmid"] = CriUsmParser.FourCC_SFV, ["chno"] = (short)0, ["filename"] = "video.h264", ["enc_type"] = encrypted ? (byte)1 : (byte)0 },
                new() { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)0, ["filename"] = "audio_adx.adx", ["enc_type"] = encrypted ? (byte)1 : (byte)0 }
            };
            if (hcaAudio != null) cridRows.Add(new() { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)1, ["filename"] = "audio_hca.hca", ["enc_type"] = (byte)0 });
            if (rawPcmAudio != null) cridRows.Add(new() { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)2, ["filename"] = "audio_pcm.pcm", ["enc_type"] = (byte)0 });
            if (subtitlePayload != null) cridRows.Add(new() { ["stmid"] = CriUsmParser.FourCC_SBT, ["chno"] = (short)0, ["filename"] = "sub_en.sbt", ["enc_type"] = (byte)0 });
            if (alphaPayload != null) cridRows.Add(new() { ["stmid"] = CriUsmParser.FourCC_ALP, ["chno"] = (short)0, ["filename"] = "alpha.alp", ["enc_type"] = (byte)0 });

            byte[] cridTable = BuildUtfTable("CRIUSF_DIR_STREAM",
                new[]
                {
                    new UtfCol("stmid", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("chno", CriUtfColumnType.Int16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("filename", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("enc_type", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                cridRows);

            byte[] sfvHdr = BuildUtfTable("VIDEO_HDRINFO",
                new[]
                {
                    new UtfCol("width", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("height", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("framerate_n", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("framerate_d", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("total_frames", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("mpeg_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[] { new Dictionary<string, object?> { ["width"] = 1920u, ["height"] = 1080u, ["framerate_n"] = 30u, ["framerate_d"] = 1u, ["total_frames"] = 90u, ["mpeg_codec"] = 5u } });

            byte[] sfaAdxHdr = BuildUtfTable("AUDIO_HDRINFO",
                new[]
                {
                    new UtfCol("audio_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("num_channels", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("total_samples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[] { new Dictionary<string, object?> { ["audio_codec"] = 2u, ["sampling_rate"] = 44100u, ["num_channels"] = 2u, ["total_samples"] = 192u } });

            byte[] cueTable = BuildUtfTable("CUE_INFO",
                new[]
                {
                    new UtfCol("cue_id", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("cue_name", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("time_ms", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("frame_index", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?> { ["cue_id"] = 1u, ["cue_name"] = "chapter_intro", ["time_ms"] = 0u, ["frame_index"] = 0u },
                    new Dictionary<string, object?> { ["cue_id"] = 2u, ["cue_name"] = "chapter_climax", ["time_ms"] = 1500u, ["frame_index"] = 45u }
                });

            byte[] vidToWrite = (byte[])h264Video.Clone();
            byte[] adxToWrite = (byte[])adxAudio.Clone();
            if (encrypted && encryptionKey.HasValue)
            {
                CriUsmCipher.EncryptVideoPayloadInPlace(vidToWrite, encryptionKey.Value);
                CriUsmCipher.TransformAudioPayloadInPlace(adxToWrite, encryptionKey.Value);
            }

            using var ms = new MemoryStream();
            WriteUsmChunk(ms, CriUsmParser.FourCC_CRID, 0, CriUsmDataType.Header, cridTable);
            WriteUsmChunk(ms, CriUsmParser.FourCC_SFV, 0, CriUsmDataType.Header, sfvHdr);
            WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.Header, sfaAdxHdr);
            WriteUsmChunk(ms, CriUsmParser.FourCC_CUE, 0, CriUsmDataType.Metadata, cueTable);

            if (hcaAudio != null)
            {
                byte[] sfaHcaHdr = BuildUtfTable("AUDIO_HDRINFO",
                    new[]
                    {
                        new UtfCol("audio_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                        new UtfCol("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                        new UtfCol("num_channels", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                    },
                    new[] { new Dictionary<string, object?> { ["audio_codec"] = 4u, ["sampling_rate"] = 48000u, ["num_channels"] = 2u } });
                WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 1, CriUsmDataType.Header, sfaHcaHdr);
            }

            if (rawPcmAudio != null)
            {
                byte[] sfaPcmHdr = BuildUtfTable("AUDIO_HDRINFO",
                    new[]
                    {
                        new UtfCol("audio_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                        new UtfCol("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                        new UtfCol("num_channels", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                        new UtfCol("total_samples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                    },
                    new[] { new Dictionary<string, object?> { ["audio_codec"] = 1u, ["sampling_rate"] = 22050u, ["num_channels"] = 1u, ["total_samples"] = (uint)(rawPcmAudio.Length / 2) } });
                WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 2, CriUsmDataType.Header, sfaPcmHdr);
            }

            if (subtitlePayload != null)
            {
                byte[] sbtHdr = BuildUtfTable("SBT_HDRINFO",
                    new[] { new UtfCol("language", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null) },
                    new[] { new Dictionary<string, object?> { ["language"] = "en" } });
                WriteUsmChunk(ms, CriUsmParser.FourCC_SBT, 0, CriUsmDataType.Header, sbtHdr);
            }

            WriteUsmChunk(ms, CriUsmParser.FourCC_SFV, 0, CriUsmDataType.StreamData, vidToWrite);
            WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.StreamData, adxToWrite);
            if (hcaAudio != null) WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 1, CriUsmDataType.StreamData, hcaAudio);
            if (rawPcmAudio != null) WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 2, CriUsmDataType.StreamData, rawPcmAudio);
            if (subtitlePayload != null) WriteUsmChunk(ms, CriUsmParser.FourCC_SBT, 0, CriUsmDataType.StreamData, subtitlePayload);
            if (alphaPayload != null) WriteUsmChunk(ms, CriUsmParser.FourCC_ALP, 0, CriUsmDataType.StreamData, alphaPayload);

            return ms.ToArray();
        }

        private static void WriteUsmChunk(Stream s, uint fourCc, byte channel, CriUsmDataType dataType, byte[] payload)
        {
            Span<byte> hdr = stackalloc byte[32];
            hdr.Clear();
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(0, 4), fourCc);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(4, 4), (uint)(24 + payload.Length));
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(8, 2), 24);
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(10, 2), 0);
            hdr[12] = channel;
            hdr[15] = (byte)dataType;
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(20, 4), 3000u);
            s.Write(hdr);
            s.Write(payload);
        }

        // ---- Minimal @UTF Table Serializer ----

        private readonly record struct UtfCol(string Name, CriUtfColumnType Type, CriUtfColumnStorage Storage, object? ConstVal);

        private static byte[] BuildUtfTable(string tableName, IReadOnlyList<UtfCol> columns, IReadOnlyList<Dictionary<string, object?>> rows)
        {
            using var strPool = new MemoryStream();
            using var dataPool = new MemoryStream();

            uint AddStr(string text)
            {
                uint off = (uint)strPool.Position;
                byte[] b = Encoding.UTF8.GetBytes(text);
                strPool.Write(b);
                strPool.WriteByte(0);
                return off;
            }

            (uint Off, uint Len) AddBlob(byte[] blob)
            {
                uint off = (uint)dataPool.Position;
                dataPool.Write(blob);
                return (off, (uint)blob.Length);
            }

            uint tableNameOff = AddStr(tableName);

            using var schemaMs = new MemoryStream();
            int rowLength = 0;
            foreach (var col in columns)
            {
                schemaMs.WriteByte((byte)((byte)col.Storage | (byte)col.Type));
                if ((col.Storage & CriUtfColumnStorage.HasName) != 0)
                {
                    WriteU32Be(schemaMs, AddStr(col.Name));
                }
                if ((col.Storage & CriUtfColumnStorage.Constant) != 0)
                {
                    WriteUtfCell(schemaMs, col.Type, col.ConstVal, AddStr, AddBlob);
                }
                if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    rowLength += UtfWireSize(col.Type);
                }
            }

            using var rowsMs = new MemoryStream();
            foreach (var row in rows)
            {
                foreach (var col in columns)
                {
                    if ((col.Storage & CriUtfColumnStorage.PerRow) == 0) continue;
                    row.TryGetValue(col.Name, out object? val);
                    WriteUtfCell(rowsMs, col.Type, val, AddStr, AddBlob);
                }
            }

            byte[] schemaBytes = schemaMs.ToArray();
            byte[] rowBytes = rowsMs.ToArray();
            byte[] strBytes = strPool.ToArray();
            byte[] blobBytes = dataPool.ToArray();

            ushort rowsOffset = (ushort)(24 + schemaBytes.Length);
            uint stringsOffset = (uint)(rowsOffset + rowBytes.Length);
            uint dataOffset = stringsOffset + (uint)strBytes.Length;
            uint tableSize = dataOffset + (uint)blobBytes.Length;

            using var finalMs = new MemoryStream((int)tableSize + 8);
            finalMs.Write("@UTF"u8);
            WriteU32Be(finalMs, tableSize);
            WriteU16Be(finalMs, 0); // encodingVersion
            WriteU16Be(finalMs, rowsOffset);
            WriteU32Be(finalMs, stringsOffset);
            WriteU32Be(finalMs, dataOffset);
            WriteU32Be(finalMs, tableNameOff);
            WriteU16Be(finalMs, (ushort)columns.Count);
            WriteU16Be(finalMs, (ushort)rowLength);
            WriteU32Be(finalMs, (uint)rows.Count);
            finalMs.Write(schemaBytes);
            finalMs.Write(rowBytes);
            finalMs.Write(strBytes);
            finalMs.Write(blobBytes);
            return finalMs.ToArray();
        }

        private static void WriteUtfCell(Stream s, CriUtfColumnType type, object? val, Func<string, uint> addStr, Func<byte[], (uint, uint)> addBlob)
        {
            switch (type)
            {
                case CriUtfColumnType.Byte: s.WriteByte(Convert.ToByte(val ?? 0, CultureInfo.InvariantCulture)); break;
                case CriUtfColumnType.SByte: s.WriteByte(unchecked((byte)Convert.ToSByte(val ?? 0, CultureInfo.InvariantCulture))); break;
                case CriUtfColumnType.UInt16: WriteU16Be(s, Convert.ToUInt16(val ?? 0, CultureInfo.InvariantCulture)); break;
                case CriUtfColumnType.Int16: WriteU16Be(s, unchecked((ushort)Convert.ToInt16(val ?? 0, CultureInfo.InvariantCulture))); break;
                case CriUtfColumnType.UInt32: WriteU32Be(s, Convert.ToUInt32(val ?? 0, CultureInfo.InvariantCulture)); break;
                case CriUtfColumnType.Int32: WriteU32Be(s, unchecked((uint)Convert.ToInt32(val ?? 0, CultureInfo.InvariantCulture))); break;
                case CriUtfColumnType.UInt64: WriteU64Be(s, Convert.ToUInt64(val ?? 0, CultureInfo.InvariantCulture)); break;
                case CriUtfColumnType.Int64: WriteU64Be(s, unchecked((ulong)Convert.ToInt64(val ?? 0, CultureInfo.InvariantCulture))); break;
                case CriUtfColumnType.String: WriteU32Be(s, addStr(val as string ?? string.Empty)); break;
                case CriUtfColumnType.Data:
                    var (off, len) = addBlob(val as byte[] ?? Array.Empty<byte>());
                    WriteU32Be(s, off);
                    WriteU32Be(s, len);
                    break;
                default: throw new NotSupportedException($"Unsupported test UTF column type {type}.");
            }
        }

        private static int UtfWireSize(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
            CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
            CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
            _ => 8
        };

        // ---- Generic Byte/RIFF Helpers ----

        private static byte[] BuildPatternPayload(int length, byte seed)
        {
            byte[] buf = new byte[length];
            for (int i = 0; i < length; i++)
            {
                buf[i] = (byte)((i * 31 + seed) & 0xFF);
            }
            return buf;
        }

        private static byte[] MakeRiffChunk(string fourCc, byte[] payload)
        {
            int pad = payload.Length & 1;
            byte[] buf = new byte[8 + payload.Length + pad];
            Encoding.ASCII.GetBytes(fourCc).CopyTo(buf, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)payload.Length);
            Buffer.BlockCopy(payload, 0, buf, 8, payload.Length);
            return buf;
        }

        private static void WriteChunk(Stream s, string fourCc, byte[] payload)
        {
            s.Write(Encoding.ASCII.GetBytes(fourCc));
            WriteU32Le(s, (uint)payload.Length);
            s.Write(payload);
            if ((payload.Length & 1) != 0) s.WriteByte(0);
        }

        private static byte[] WrapRiff(string formType, byte[] body)
        {
            byte[] buf = new byte[12 + body.Length];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)(4 + body.Length));
            Encoding.ASCII.GetBytes(formType).CopyTo(buf, 8);
            Buffer.BlockCopy(body, 0, buf, 12, body.Length);
            return buf;
        }

        private static void WriteStandardPcmWavHeader(Span<byte> hdr, int sampleRate, int channels, int bitsPerSample, uint dataBytes)
        {
            int blockAlign = channels * (bitsPerSample / 8);
            hdr[0] = (byte)'R'; hdr[1] = (byte)'I'; hdr[2] = (byte)'F'; hdr[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), 36u + dataBytes);
            hdr[8] = (byte)'W'; hdr[9] = (byte)'A'; hdr[10] = (byte)'V'; hdr[11] = (byte)'E';
            hdr[12] = (byte)'f'; hdr[13] = (byte)'m'; hdr[14] = (byte)'t'; hdr[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), (uint)(sampleRate * blockAlign));
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(32, 2), (ushort)blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(34, 2), (ushort)bitsPerSample);
            hdr[36] = (byte)'d'; hdr[37] = (byte)'a'; hdr[38] = (byte)'t'; hdr[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(40, 4), dataBytes);
        }

        private static byte[] Concat(params byte[][] parts)
        {
            int total = parts.Sum(p => p.Length);
            byte[] res = new byte[total];
            int pos = 0;
            foreach (var p in parts)
            {
                Buffer.BlockCopy(p, 0, res, pos, p.Length);
                pos += p.Length;
            }
            return res;
        }

        private static byte[] ConcatAligned32(params byte[][] parts)
        {
            using var ms = new MemoryStream();
            for (int i = 0; i < parts.Length; i++)
            {
                ms.Write(parts[i]);
                if (i + 1 < parts.Length)
                {
                    int pad = (32 - (int)(ms.Position % 32)) % 32;
                    if (pad > 0) ms.Write(new byte[pad]);
                }
            }
            return ms.ToArray();
        }

        private static int AlignUp(int value, int alignment) =>
            alignment <= 1 ? value : ((value + alignment - 1) / alignment) * alignment;

        private static void WriteU16Le(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
        private static void WriteU32Le(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        private static void WriteU64Le(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); s.Write(b); }
        private static void WriteU16Be(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteU32Be(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteU64Be(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); s.Write(b); }

        private sealed class LsbBitWriter
        {
            private readonly List<byte> _bytes = new();
            private byte _acc;
            private int _bits;

            public void WriteBits(uint value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    if (((value >> i) & 1u) != 0) _acc |= (byte)(1 << _bits);
                    _bits++;
                    if (_bits == 8) { _bytes.Add(_acc); _acc = 0; _bits = 0; }
                }
            }

            public byte[] ToArray()
            {
                if (_bits > 0) { _bytes.Add(_acc); _acc = 0; _bits = 0; }
                return _bytes.ToArray();
            }
        }

        private sealed class MsbBitWriter
        {
            private readonly byte[] _buf;
            private int _pos;
            public MsbBitWriter(byte[] buf) => _buf = buf;

            public void WriteBits(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (((value >> i) & 1) != 0) _buf[_pos >> 3] |= (byte)(1 << (7 - (_pos & 7)));
                    _pos++;
                }
            }
        }

        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }
    }
}
