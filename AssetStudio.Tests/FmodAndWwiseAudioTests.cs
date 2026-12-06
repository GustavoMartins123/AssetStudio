#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class FmodAndWwiseAudioTests
    {
        [Fact]
        public void FmodModule_DetectsRiffFevBank_AndDeclaresManagedLicense()
        {
            var module = new FmodAudioModule();
            byte[] bankBytes = BuildSyntheticFmodBank(out _);

            var input = new ExternalDiscoveryInput
            {
                FilePath = Path.Combine("StreamingAssets", "Audio", "Master.bank"),
                Extension = ".bank",
                FileSizeBytes = bankBytes.Length,
                HeaderSignatureBytes = bankBytes.AsMemory(0, Math.Min(64, bankBytes.Length))
            };

            var detection = module.Detector!.Detect(input);
            Assert.True(detection.IsMatch);
            Assert.Equal(FmodAudioModule.DefaultModuleId, detection.ModuleId);
            Assert.Equal(FmodAudioModule.BankFormatId, detection.FormatId);
            Assert.Equal(ExternalResourceKind.AudioBank, detection.Kind);
            Assert.True(detection.MatchedBySignature);
            Assert.True(detection.MatchedByExtension);
            Assert.Equal(1.0, detection.Confidence, 3);

            // Signature-only detection without .bank extension
            var sigOnly = module.Detector.Detect(new ExternalDiscoveryInput
            {
                FilePath = "unknown_blob.bin",
                Extension = ".bin",
                HeaderSignatureBytes = bankBytes.AsMemory(0, 16)
            });
            Assert.True(sigOnly.IsMatch);
            Assert.True(sigOnly.MatchedBySignature);
            Assert.False(sigOnly.MatchedByExtension);

            // Honest managed license info
            Assert.True(module.LicenseInfo.Redistributable);
            Assert.False(module.LicenseInfo.RequiresExternalSdk);
            Assert.False(module.LicenseInfo.UsesNativeCode);
            Assert.False(string.IsNullOrWhiteSpace(module.LicenseInfo.LicenseSpdx));
        }

        [Fact]
        public void FmodModule_ParsesBankMetadata_DecodesPcm16AndImaAdpcmWithSmplLoop_AndProtectsEncryptedStream()
        {
            var module = new FmodAudioModule();
            byte[] bankBytes = BuildSyntheticFmodBank(out Guid expectedGuid);

            string tempDir = CreateTempDir();
            try
            {
                string bankPath = Path.Combine(tempDir, "TestMaster.bank");
                File.WriteAllBytes(bankPath, bankBytes);

                var input = ExternalDiscoveryInput.FromFile(bankPath, tempDir);
                var readResult = module.ContainerReader!.ReadContainer(input, ExternalResourceLimits.Default);

                Assert.True(readResult.Success);
                Assert.NotNull(readResult.Resource);
                var res = readResult.Resource!;
                Assert.Equal(expectedGuid.ToString("D"), res.Metadata["bankGuid"]);
                Assert.Equal("144", res.Metadata["formatVersion"]);
                Assert.True(res.IsEncrypted); // Because one embedded FSB5 has the encrypted flag set
                Assert.Equal(ExternalProtectionStatus.Encrypted, res.ProtectionStatus);

                // Events extracted from LIST/STR chunk and linked to subsounds
                Assert.Contains(res.Events, e => e.Path == "event:/sfx/hero_jump");
                Assert.Contains(res.Events, e => e.Path == "event:/music/main_theme");
                var jumpEvent = res.Events.First(e => e.Path == "event:/sfx/hero_jump");
                Assert.NotEmpty(jumpEvent.StreamIds);

                // Subsounds: 1) PCM16 with loop, 2) IMAADPCM, 3) Encrypted PCM16
                Assert.Equal(3, res.Streams.Count);

                var pcmStream = res.Streams.First(s => s.Name == "hero_jump");
                Assert.Equal("PCM16", pcmStream.Codec);
                Assert.Equal(1, pcmStream.Channels);
                Assert.Equal(44100, pcmStream.SampleRate);
                Assert.True(pcmStream.IsLooping);
                Assert.Equal(100L, pcmStream.LoopStart);
                Assert.Equal(400L, pcmStream.LoopEnd);
                Assert.False(pcmStream.IsEncrypted);
                Assert.True(pcmStream.IsDecodable);

                var imaStream = res.Streams.First(s => s.Name == "main_theme");
                Assert.Equal("IMAADPCM", imaStream.Codec);
                Assert.Equal(1, imaStream.Channels);
                Assert.Equal(44100, imaStream.SampleRate);
                Assert.False(imaStream.IsEncrypted);
                Assert.True(imaStream.IsDecodable);

                var encStream = res.Streams.First(s => s.Name == "secret_track");
                Assert.True(encStream.IsEncrypted);
                Assert.False(encStream.IsDecodable);
                Assert.Equal(ExternalProtectionStatus.Encrypted, encStream.ProtectionStatus);

                // Decode PCM16 stream -> WAV with smpl loop round-trip
                var pcmDecode = module.AudioDecoder!.DecodeStream(input, pcmStream);
                Assert.True(pcmDecode.Success);
                Assert.NotNull(pcmDecode.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(pcmDecode.WavBytes!, out var pcmWav));
                Assert.Equal(1, pcmWav.Channels);
                Assert.Equal(44100, pcmWav.SampleRate);
                Assert.Equal(16, pcmWav.BitsPerSample);
                Assert.True(pcmWav.HasSmplChunk);
                Assert.Equal(100u, pcmWav.LoopStartSample);
                Assert.Equal(400u, pcmWav.LoopEndSample);

                // Decode IMA-ADPCM stream -> WAV
                var imaDecode = module.AudioDecoder.DecodeStream(input, imaStream);
                Assert.True(imaDecode.Success);
                Assert.NotNull(imaDecode.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(imaDecode.WavBytes!, out var imaWav));
                Assert.Equal(1, imaWav.Channels);
                Assert.Equal(44100, imaWav.SampleRate);
                Assert.True(imaWav.SampleCount > 0);

                // Encrypted stream MUST NOT be decoded and must emit clear diagnostic
                var encDecode = module.AudioDecoder.DecodeStream(input, encStream);
                Assert.False(encDecode.Success);
                Assert.True(encDecode.IsProtectedOrEncrypted);
                Assert.Contains("encrypted", encDecode.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.NotEmpty(encDecode.Diagnostics);

                // Bounded preview truncation test
                var preview = module.Previewer!.CreatePreview(input, pcmStream, new ExternalPreviewOptions
                {
                    MaxDurationSeconds = 0.005, // ~220 samples out of 512
                    MaxPreviewBytes = 1024
                });
                Assert.True(preview.Success);
                Assert.NotNull(preview.WavBytes);
                Assert.True(preview.IsTruncated);
                Assert.True(preview.WavBytes!.Length <= 1024);
                Assert.True(preview.PreviewDurationSeconds < preview.OriginalDurationSeconds);

                // Deterministic export test (decodable exported, encrypted skipped, metadata JSON written)
                string exportDir = Path.Combine(tempDir, "export");
                var exportResult = module.Exporter!.Export(input, res, exportDir, new ExternalExportOptions
                {
                    WriteMetadataSidecar = true,
                    InjectWavSmplLoopChunk = true
                });
                Assert.True(exportResult.Success);
                Assert.NotNull(exportResult.MetadataSidecarPath);
                Assert.True(File.Exists(exportResult.MetadataSidecarPath!));
                Assert.Equal(2, exportResult.Streams.Count(s => s.Exported));
                Assert.Equal(1, exportResult.Streams.Count(s => !s.Exported));

                var exportedPcm = exportResult.Streams.First(s => s.StreamName == "hero_jump");
                Assert.True(exportedPcm.Exported);
                Assert.True(File.Exists(exportedPcm.OutputPath!));
                byte[] diskWav = File.ReadAllBytes(exportedPcm.OutputPath!);
                Assert.True(AudioMetadataExporter.TryInspectWav(diskWav, out var diskInfo));
                Assert.True(diskInfo.HasSmplChunk);
                Assert.Equal(100u, diskInfo.LoopStartSample);
                Assert.Equal(400u, diskInfo.LoopEndSample);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void FmodParser_EnforcesSafetyLimits_SizeNestingEntriesAndDuration()
        {
            byte[] bankBytes = BuildSyntheticFmodBank(out _);

            // Size limit
            var sizeEx = Assert.Throws<ExternalResourceLimitException>(() =>
                FmodBankParser.Parse(bankBytes, new ExternalResourceLimits { MaxContainerSizeBytes = 32 }));
            Assert.Equal(ExternalResourceLimitKind.ContainerSizeBytes, sizeEx.LimitKind);

            // Entry limit
            var entryEx = Assert.Throws<ExternalResourceLimitException>(() =>
                FmodBankParser.Parse(bankBytes, new ExternalResourceLimits { MaxEntryCount = 1 }));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, entryEx.LimitKind);

            // Duration limit
            var durEx = Assert.Throws<ExternalResourceLimitException>(() =>
                FmodBankParser.Parse(bankBytes, new ExternalResourceLimits { MaxMediaDurationSeconds = 0.0001 }));
            Assert.Equal(ExternalResourceLimitKind.MediaDurationSeconds, durEx.LimitKind);

            // Nesting depth limit with nested LIST chunks
            byte[] deepNested = BuildNestedListRiffFev(depth: 5);
            var nestEx = Assert.Throws<ExternalResourceLimitException>(() =>
                FmodBankParser.Parse(deepNested, new ExternalResourceLimits { MaxNestingDepth = 2 }));
            Assert.Equal(ExternalResourceLimitKind.NestingDepth, nestEx.LimitKind);
        }

        [Fact]
        public void WwiseModule_DetectsBnkAndWem_DoesNotMisclassifyPlainWav()
        {
            var module = new WwiseAudioModule();
            byte[] bnkBytes = BuildSyntheticWwiseBank();
            byte[] wemBytes = BuildSyntheticPcm16Wem(48000, 1, 256, loopStart: 10, loopEnd: 200);

            var bnkDet = module.Detector!.Detect(new ExternalDiscoveryInput
            {
                FilePath = "SFX_Common.bnk",
                Extension = ".bnk",
                HeaderSignatureBytes = bnkBytes.AsMemory(0, 16)
            });
            Assert.True(bnkDet.IsMatch);
            Assert.Equal(WwiseAudioModule.BnkFormatId, bnkDet.FormatId);
            Assert.Equal(ExternalResourceKind.AudioBank, bnkDet.Kind);
            Assert.Equal(1.0, bnkDet.Confidence, 3);

            var wemDet = module.Detector.Detect(new ExternalDiscoveryInput
            {
                FilePath = "123456.wem",
                Extension = ".wem",
                HeaderSignatureBytes = wemBytes.AsMemory(0, 16)
            });
            Assert.True(wemDet.IsMatch);
            Assert.Equal(WwiseAudioModule.WemFormatId, wemDet.FormatId);
            Assert.Equal(ExternalResourceKind.AudioStream, wemDet.Kind);
            Assert.True(wemDet.MatchedBySignature);

            // Plain .wav should NOT be misclassified as Wwise WEM
            var wavDet = module.Detector.Detect(new ExternalDiscoveryInput
            {
                FilePath = "normal_sound.wav",
                Extension = ".wav",
                HeaderSignatureBytes = wemBytes.AsMemory(0, 16)
            });
            Assert.False(wavDet.IsMatch);

            // Honest managed license info
            Assert.True(module.LicenseInfo.Redistributable);
            Assert.False(module.LicenseInfo.RequiresExternalSdk);
            Assert.False(module.LicenseInfo.UsesNativeCode);
        }

        [Fact]
        public void WwiseModule_ParsesBnkWithBkhdDidxDataHircStid_DecodesEmbeddedPcmAndImaAdpcmWithSmplLoop()
        {
            var module = new WwiseAudioModule();
            byte[] bnkBytes = BuildSyntheticWwiseBank();

            string tempDir = CreateTempDir();
            try
            {
                string bnkPath = Path.Combine(tempDir, "CombatBank.bnk");
                File.WriteAllBytes(bnkPath, bnkBytes);

                var input = ExternalDiscoveryInput.FromFile(bnkPath, tempDir);
                var readResult = module.ContainerReader!.ReadContainer(input, ExternalResourceLimits.Default);

                Assert.True(readResult.Success);
                Assert.NotNull(readResult.Resource);
                var res = readResult.Resource!;
                Assert.Equal("CombatBank", res.DisplayName); // Resolved from STID
                Assert.Equal("140", res.Metadata["bankVersion"]);
                Assert.Equal("2", res.Metadata["embeddedMediaCount"]);

                // HIRC Event -> Action -> Sound -> SourceMediaId resolution
                Assert.Single(res.Events);
                var evt = res.Events[0];
                Assert.Equal("wwise-event-9001", evt.Id);
                Assert.Contains("wem-1001", evt.StreamIds);

                // Two embedded WEM streams: 1001 (PCM16 + smpl loop), 1002 (Wwise IMA ADPCM 0x8311)
                Assert.Equal(2, res.Streams.Count);

                var pcmStream = res.Streams.First(s => s.Id == "wem-1001");
                Assert.Equal("PCM", pcmStream.Codec);
                Assert.Equal(48000, pcmStream.SampleRate);
                Assert.Equal(2, pcmStream.Channels);
                Assert.True(pcmStream.IsLooping);
                Assert.Equal(32L, pcmStream.LoopStart);
                Assert.Equal(200L, pcmStream.LoopEnd);
                Assert.True(pcmStream.IsDecodable);

                var adpcmStream = res.Streams.First(s => s.Id == "wem-1002");
                Assert.Equal("WWISE_IMA_ADPCM", adpcmStream.Codec);
                Assert.Equal(44100, adpcmStream.SampleRate);
                Assert.Equal(1, adpcmStream.Channels);
                Assert.True(adpcmStream.IsDecodable);

                // Decode PCM16 embedded WEM -> WAV preserving smpl loop chunk
                var pcmDecode = module.AudioDecoder!.DecodeStream(input, pcmStream);
                Assert.True(pcmDecode.Success);
                Assert.NotNull(pcmDecode.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(pcmDecode.WavBytes!, out var pcmWav));
                Assert.Equal(2, pcmWav.Channels);
                Assert.Equal(48000, pcmWav.SampleRate);
                Assert.True(pcmWav.HasSmplChunk);
                Assert.Equal(32u, pcmWav.LoopStartSample);
                Assert.Equal(200u, pcmWav.LoopEndSample);

                // Decode Wwise IMA ADPCM (0x8311) embedded WEM -> WAV
                var adpcmDecode = module.AudioDecoder.DecodeStream(input, adpcmStream);
                Assert.True(adpcmDecode.Success);
                Assert.NotNull(adpcmDecode.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(adpcmDecode.WavBytes!, out var adpcmWav));
                Assert.Equal(1, adpcmWav.Channels);
                Assert.Equal(44100, adpcmWav.SampleRate);
                Assert.Equal(128, adpcmWav.SampleCount); // 2 blocks * 64 samples

                // Export bank deterministically
                string exportDir = Path.Combine(tempDir, "wwise-export");
                var exportResult = module.Exporter!.Export(input, res, exportDir, new ExternalExportOptions
                {
                    WriteMetadataSidecar = true,
                    InjectWavSmplLoopChunk = true
                });
                Assert.True(exportResult.Success);
                Assert.Equal(2, exportResult.Streams.Count(s => s.Exported));
                Assert.True(File.Exists(exportResult.MetadataSidecarPath!));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwiseModule_StandaloneWem_DecodesFloat_AndInspectsVorbisMetadataGracefully()
        {
            var module = new WwiseAudioModule();

            // 1) IEEE Float standalone WEM -> WAV
            byte[] floatWem = BuildSyntheticFloatWem(44100, 1, 128);
            var floatInput = new ExternalDiscoveryInput
            {
                FilePath = "synth_float.wem",
                Extension = ".wem",
                FileSizeBytes = floatWem.Length,
                HeaderSignatureBytes = floatWem
            };
            var floatRead = module.ContainerReader!.ReadContainer(floatInput, ExternalResourceLimits.Default);
            Assert.True(floatRead.Success);
            var floatStream = Assert.Single(floatRead.Resource!.Streams);
            Assert.Equal("IEEE_FLOAT", floatStream.Codec);
            Assert.True(floatStream.IsDecodable);

            var floatDecode = module.AudioDecoder!.DecodeStream(floatInput, floatStream);
            Assert.True(floatDecode.Success);
            Assert.True(AudioMetadataExporter.TryInspectWav(floatDecode.WavBytes!, out var decodedFloatWav));
            Assert.Equal(16, decodedFloatWav.BitsPerSample);
            Assert.Equal(128, decodedFloatWav.SampleCount);

            // 2) Wwise Vorbis (0xFFFF) standalone WEM with vorb + JUNK + akd + smpl chunks
            byte[] vorbisWem = BuildSyntheticWwiseVorbisWem(48000, 2, 96000, loopStart: 4800, loopEnd: 91200);
            var vorbisInput = new ExternalDiscoveryInput
            {
                FilePath = "music_loop.wem",
                Extension = ".wem",
                FileSizeBytes = vorbisWem.Length,
                HeaderSignatureBytes = vorbisWem
            };

            var vorbisRead = module.ContainerReader.ReadContainer(vorbisInput, ExternalResourceLimits.Default);
            Assert.True(vorbisRead.Success);
            var vorbisStream = Assert.Single(vorbisRead.Resource!.Streams);
            Assert.Equal("WWISE_VORBIS", vorbisStream.Codec);
            Assert.Equal(48000, vorbisStream.SampleRate);
            Assert.Equal(2, vorbisStream.Channels);
            Assert.Equal(96000L, vorbisStream.SampleCount);
            Assert.Equal(2.0, vorbisStream.DurationSeconds, 3);
            Assert.True(vorbisStream.IsLooping);
            Assert.Equal(4800L, vorbisStream.LoopStart);
            Assert.Equal(91200L, vorbisStream.LoopEnd);
            Assert.False(vorbisStream.IsDecodable);
            Assert.Equal("true", vorbisStream.Metadata["hasVorbChunk"]);
            Assert.Equal("true", vorbisStream.Metadata["hasJunkChunk"]);
            Assert.Equal("true", vorbisStream.Metadata["hasAkdChunk"]);

            // Attempting decode returns graceful non-crashing diagnostic
            var vorbisDecode = module.AudioDecoder.DecodeStream(vorbisInput, vorbisStream);
            Assert.False(vorbisDecode.Success);
            Assert.NotEmpty(vorbisDecode.Diagnostics);
            Assert.Contains("WWISE_VORBIS", vorbisDecode.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void WwiseParser_EnforcesSafetyLimits()
        {
            byte[] bnkBytes = BuildSyntheticWwiseBank();

            var sizeEx = Assert.Throws<ExternalResourceLimitException>(() =>
                WwiseBankParser.Parse(bnkBytes, new ExternalResourceLimits { MaxContainerSizeBytes = 16 }));
            Assert.Equal(ExternalResourceLimitKind.ContainerSizeBytes, sizeEx.LimitKind);

            var entryEx = Assert.Throws<ExternalResourceLimitException>(() =>
                WwiseBankParser.Parse(bnkBytes, new ExternalResourceLimits { MaxEntryCount = 1 }));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, entryEx.LimitKind);

            byte[] vorbisWem = BuildSyntheticWwiseVorbisWem(48000, 2, 480000, loopStart: 0, loopEnd: 0); // 10s
            var durEx = Assert.Throws<ExternalResourceLimitException>(() =>
                WwiseWemParser.Parse(vorbisWem, new ExternalResourceLimits { MaxMediaDurationSeconds = 1.0 }));
            Assert.Equal(ExternalResourceLimitKind.MediaDurationSeconds, durEx.LimitKind);
        }

        // ---- Binary fixture builders ----

        private static byte[] BuildSyntheticFmodBank(out Guid bankGuid)
        {
            bankGuid = new Guid("12345678-9abc-def0-1234-56789abcdef0");

            // FMT chunk (version 144, compat 140)
            byte[] fmtPayload = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(0, 4), 144u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), 140u);

            // GUID chunk
            byte[] guidPayload = bankGuid.ToByteArray();

            // STR chunk inside LIST(STBL)
            byte[] strPayload = Encoding.ASCII.GetBytes("event:/sfx/hero_jump\0event:/music/main_theme\0");
            byte[] listPayload = Concat(Encoding.ASCII.GetBytes("STBL"), MakeRiffChunk("STR ", strPayload));

            // FSB5 #1: PCM16 (512 mono samples @ 44100 Hz, loop 100..400) + name "hero_jump"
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
                sampleRateFreqId: 8, // 44100
                channelsBits: 0,     // mono
                sampleCount: 512,
                sampleData: pcmData,
                sampleName: "hero_jump",
                loopStart: 100,
                loopEnd: 400,
                encryptedFlag: false);

            // FSB5 #2: IMAADPCM (65 mono samples @ 44100 Hz, one 36-byte block) + name "main_theme"
            byte[] imaBlock = new byte[36];
            BinaryPrimitives.WriteInt16LittleEndian(imaBlock.AsSpan(0, 2), 1000);
            imaBlock[2] = 10; // step index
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

            // FSB5 #3: Simulated encrypted PCM16 + name "secret_track"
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

            // Pad FSB5 #1 to 32-byte boundary before FSB5 #2 in the same SND chunk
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

            // Sample header (8 bytes) + optional LOOP chunk (4 + 8 = 12 bytes)
            using var shMs = new MemoryStream();
            using var shWriter = new BinaryWriter(shMs);
            ulong packed = (hasLoop ? 1UL : 0UL)
                | ((ulong)(sampleRateFreqId & 0xFu) << 1)
                | ((ulong)(channelsBits & 0x3u) << 5)
                | (0UL << 7) // dataOffset = 0
                | ((ulong)(sampleCount & 0x3FFFFFFFu) << 34);
            shWriter.Write(packed);
            if (hasLoop)
            {
                // chunkType = 3 (LOOP), chunkSize = 8, moreChunks = 0
                uint rawChunk = (3u << 25) | (8u << 1) | 0u;
                shWriter.Write(rawChunk);
                shWriter.Write(loopStart!.Value);
                shWriter.Write(loopEnd!.Value);
            }
            byte[] sampleHeaders = shMs.ToArray();

            // Name table: uint32 offset (= 4) + UTF-8 null-terminated string
            byte[] nameBytes = Encoding.UTF8.GetBytes(sampleName + "\0");
            byte[] nameTable = new byte[4 + nameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(nameTable.AsSpan(0, 4), 4u);
            Buffer.BlockCopy(nameBytes, 0, nameTable, 4, nameBytes.Length);

            // 60-byte FSB5 v1 header
            byte[] header = new byte[60];
            header[0] = (byte)'F';
            header[1] = (byte)'S';
            header[2] = (byte)'B';
            header[3] = (byte)'5';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 1u); // version 1
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 1u); // numSamples = 1
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)sampleHeaders.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), (uint)nameTable.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), (uint)sampleData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)codec);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32, 4), encryptedFlag ? 1u : 0u);

            return Concat(header, sampleHeaders, nameTable, sampleData);
        }

        private static byte[] BuildNestedListRiffFev(int depth)
        {
            byte[] inner = MakeRiffChunk("FMT ", new byte[4]);
            for (int i = 0; i < depth; i++)
            {
                inner = MakeRiffChunk("LIST", Concat(Encoding.ASCII.GetBytes("NEST"), inner));
            }
            return MakeRiffContainer("FEV ", inner);
        }

        private static byte[] BuildSyntheticWwiseBank()
        {
            const uint bankId = 0x11223344u;

            // BKHD chunk
            byte[] bkhd = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u); // version
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(8, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(12, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(16, 4), 777u);

            // Two embedded WEMs
            byte[] wem1 = BuildSyntheticPcm16Wem(48000, 2, 256, loopStart: 32, loopEnd: 200);
            byte[] wem2 = BuildSyntheticWwiseImaWem(44100, 1, numBlocks: 2);

            // DIDX chunk (2 entries * 12 bytes)
            byte[] didx = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), 1001u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)wem1.Length);

            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(12, 4), 1002u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(16, 4), (uint)wem1.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(20, 4), (uint)wem2.Length);

            // DATA chunk
            byte[] dataChunkPayload = Concat(wem1, wem2);

            // HIRC chunk: Sound(5001 -> media 1001), Action(7001 -> Sound 5001), Event(9001 -> Action 7001)
            using var hircMs = new MemoryStream();
            using var hw = new BinaryWriter(hircMs);
            hw.Write(3u); // numObjects

            // Sound object (type 2): objectId(4) + pluginId(4) + streamType(1) + sourceMediaId(4) + inMemorySize(4) = 17 bytes
            hw.Write((byte)WwiseHircObjectType.Sound);
            hw.Write(17u);
            hw.Write(5001u);
            hw.Write(0x00010001u);
            hw.Write((byte)0);
            hw.Write(1001u);
            hw.Write((uint)wem1.Length);

            // Action object (type 3): objectId(4) + scope(1) + actionType(1) + referencedObjectId(4) = 10 bytes
            hw.Write((byte)WwiseHircObjectType.EventAction);
            hw.Write(10u);
            hw.Write(7001u);
            hw.Write((byte)3);
            hw.Write((byte)4); // Play
            hw.Write(5001u);

            // Event object (type 4): objectId(4) + actionCount(1) + actionId(4) = 9 bytes
            hw.Write((byte)WwiseHircObjectType.Event);
            hw.Write(9u);
            hw.Write(9001u);
            hw.Write((byte)1);
            hw.Write(7001u);

            byte[] hirc = hircMs.ToArray();

            // STID chunk: stringType(4) + numEntries(4) + bankId(4) + nameLen(1) + "CombatBank"
            byte[] nameUtf8 = Encoding.UTF8.GetBytes("CombatBank");
            using var stidMs = new MemoryStream();
            using var sw = new BinaryWriter(stidMs);
            sw.Write(1u);
            sw.Write(1u);
            sw.Write(bankId);
            sw.Write((byte)nameUtf8.Length);
            sw.Write(nameUtf8);
            byte[] stid = stidMs.ToArray();

            return Concat(
                MakeWwiseChunk("BKHD", bkhd),
                MakeWwiseChunk("DIDX", didx),
                MakeWwiseChunk("DATA", dataChunkPayload),
                MakeWwiseChunk("HIRC", hirc),
                MakeWwiseChunk("STID", stid));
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

        private static byte[] BuildSyntheticFloatWem(int sampleRate, int channels, int frames)
        {
            byte[] fmt = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.IeeeFloat);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * channels * 4));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)(channels * 4));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 32);

            byte[] data = new byte[frames * channels * 4];
            for (int i = 0; i < frames * channels; i++)
            {
                float v = MathF.Sin(2f * MathF.PI * 440f * i / sampleRate) * 0.5f;
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4, 4), BitConverter.SingleToInt32Bits(v));
            }

            return MakeRiffContainer("WAVE", Concat(MakeRiffChunk("fmt ", fmt), MakeRiffChunk("data", data)));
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
                for (int i = 4; i < blockAlign; i++)
                {
                    data[off + i] = 0x21;
                }
            }

            return MakeRiffContainer("WAVE", Concat(MakeRiffChunk("fmt ", fmt), MakeRiffChunk("data", data)));
        }

        private static byte[] BuildSyntheticWwiseVorbisWem(int sampleRate, int channels, uint sampleCount, uint loopStart, uint loopEnd)
        {
            byte[] fmt = new byte[18];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 0);

            byte[] vorb = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(vorb.AsSpan(0, 4), sampleCount);

            byte[] junk = new byte[8];
            byte[] akd = new byte[16];
            byte[] data = new byte[64];

            byte[] body = Concat(
                MakeRiffChunk("fmt ", fmt),
                MakeRiffChunk("JUNK", junk),
                MakeRiffChunk("akd ", akd),
                MakeRiffChunk("vorb", vorb),
                MakeRiffChunk("data", data));

            byte[] wem = MakeRiffContainer("WAVE", body);
            if (loopEnd > loopStart)
            {
                wem = AudioMetadataExporter.InjectWavSmplChunk(wem, loopStart, loopEnd, sampleRate);
            }
            return wem;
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

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_FW_" + Guid.NewGuid().ToString("N"));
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
                // Ignore temp cleanup races
            }
        }
    }
}
