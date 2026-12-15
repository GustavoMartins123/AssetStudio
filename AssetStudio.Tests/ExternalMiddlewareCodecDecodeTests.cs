#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalMiddlewareCodecDecodeTests
    {
        [Fact]
        public void WwiseVorbis_EmbeddedFmt42_AoTuV603_ModifiedPackets_ReconstructsValidOggWithLoopAndGranules()
        {
            byte[] wem = BuildValidWwiseVorbisEmbeddedFmt42(
                sampleRate: 48000,
                channels: 2,
                sampleCount: 1536,
                loopStart: 256,
                loopEnd: 1024,
                packetModes: new[] { 0, 1, 1, 0 });

            var parsed = WwiseWemParser.Parse(wem);
            Assert.True(parsed.IsValid, parsed.Diagnostic);
            Assert.Equal(WwiseWemCodec.Vorbis, parsed.Codec);
            Assert.Equal("WWISE_VORBIS", parsed.CodecName);
            Assert.True(parsed.IsDecodable, parsed.Diagnostic);
            Assert.True(parsed.HasLoop);
            Assert.Equal(256u, parsed.LoopStartSample);
            Assert.Equal(1024u, parsed.LoopEndSample);

            var inspect = WwiseVorbisDecoder.Inspect(wem);
            Assert.True(inspect.IsDecodable, inspect.Diagnostic);
            Assert.True(inspect.ModifiedPackets);
            Assert.Equal(WwiseVorbisPacketHeaderType.TwoByte, inspect.PacketHeaderType);
            Assert.Equal(WwiseVorbisSetupMode.ExternalAoTuV603, inspect.SetupMode);

            var decoded = WwiseVorbisDecoder.ReconstructOgg(wem);
            Assert.True(decoded.Success, decoded.Diagnostic);
            Assert.False(decoded.IsTruncated);
            Assert.Equal(WwiseVorbisSetupMode.ExternalAoTuV603, decoded.SetupMode);

            var pages = ParseAndValidateOggPages(decoded.OggBytes);
            Assert.True(pages.Count >= 3, $"Expected at least 3 Ogg pages, got {pages.Count}");

            // Page 0: BOS with Identification packet only
            Assert.True((pages[0].HeaderType & 0x02) != 0, "Page 0 must have BOS flag");
            Assert.Equal(0L, pages[0].GranulePosition);
            Assert.Equal(30, pages[0].Body.Length);
            Assert.Equal((byte)1, pages[0].Body[0]);
            Assert.Equal("vorbis", Encoding.ASCII.GetString(pages[0].Body, 1, 6));
            Assert.Equal((byte)2, pages[0].Body[11]);
            Assert.Equal(48000, BinaryPrimitives.ReadInt32LittleEndian(pages[0].Body.AsSpan(12, 4)));
            Assert.Equal((byte)0xB8, pages[0].Body[28]); // bs0=8 (256), bs1=11 (2048)
            Assert.Equal((byte)1, pages[0].Body[29]);

            // Comment + Setup headers contain loop tags and reconstructed "BCV" codebook header
            string headerAscii = Encoding.Latin1.GetString(decoded.OggBytes);
            Assert.Contains("LOOPSTART=256", headerAscii, StringComparison.Ordinal);
            Assert.Contains("LOOPEND=1025", headerAscii, StringComparison.Ordinal);
            Assert.Contains("BCV", headerAscii, StringComparison.Ordinal);

            // Final page has EOS flag and positive granule position clamped to sampleCount
            var lastPage = pages[^1];
            Assert.True((lastPage.HeaderType & 0x04) != 0, "Final page must have EOS flag");
            Assert.Equal(1536L, lastPage.GranulePosition);

            // Verify modified packets were expanded to standard Vorbis audio packets (bit 0 == 0)
            var audioPackets = ExtractOggPackets(pages).Skip(3).ToList();
            Assert.Equal(4, audioPackets.Count);
            foreach (var pkt in audioPackets)
            {
                Assert.True(pkt.Length > 0);
                Assert.Equal(0, pkt[0] & 1); // Vorbis audio packet type = 0
            }

            // Bounded preview truncation
            var preview = WwiseVorbisDecoder.ReconstructOgg(wem, maxDurationSeconds: 0.015);
            Assert.True(preview.Success, preview.Diagnostic);
            Assert.True(preview.IsTruncated);
            var previewPages = ParseAndValidateOggPages(preview.OggBytes);
            Assert.True((previewPages[^1].HeaderType & 0x04) != 0);
            Assert.True(preview.OggBytes.Length <= decoded.OggBytes.Length);
        }

        [Fact]
        public void WwiseVorbis_SeparateVorb32_StandardCodebooks_HeaderTriad_AndRifx_ReconstructCleanly()
        {
            // 1) Separate vorb (0x32), 6-byte packet headers, standard external codebooks, standard Vorbis packets
            byte[] wem32 = BuildValidWwiseVorbisSeparateVorb32(sampleRate: 44100, channels: 1, sampleCount: 1024, bigEndian: false);
            var res32 = WwiseVorbisDecoder.ReconstructOgg(wem32);
            Assert.True(res32.Success, res32.Diagnostic);
            Assert.Equal(WwiseVorbisSetupMode.ExternalStandard, res32.SetupMode);
            var pages32 = ParseAndValidateOggPages(res32.OggBytes);
            Assert.True((pages32[0].HeaderType & 0x02) != 0);
            Assert.True((pages32[^1].HeaderType & 0x04) != 0);

            // 2) Big-endian RIFX variant with separate vorb (0x32)
            byte[] rifx32 = BuildValidWwiseVorbisSeparateVorb32(sampleRate: 44100, channels: 1, sampleCount: 1024, bigEndian: true);
            var resRifx = WwiseVorbisDecoder.ReconstructOgg(rifx32);
            Assert.True(resRifx.Success, resRifx.Diagnostic);
            ParseAndValidateOggPages(resRifx.OggBytes);

            // 3) Separate vorb (0x28), 8-byte packet headers, full Vorbis header triad
            byte[] wemTriad = BuildValidWwiseVorbisHeaderTriad(sampleRate: 48000, channels: 2, sampleCount: 2048);
            var resTriad = WwiseVorbisDecoder.ReconstructOgg(wemTriad);
            Assert.True(resTriad.Success, resTriad.Diagnostic);
            Assert.Equal(WwiseVorbisSetupMode.HeaderTriad, resTriad.SetupMode);
            var pagesTriad = ParseAndValidateOggPages(resTriad.OggBytes);
            Assert.True((pagesTriad[^1].HeaderType & 0x04) != 0);
        }

        [Fact]
        public void WwiseVorbis_InsideSoundBank_InspectPreviewAndExportWritesOggExtension()
        {
            byte[] wem = BuildValidWwiseVorbisEmbeddedFmt42(48000, 2, 1536, 0, 0, new[] { 0, 1, 0 });
            byte[] bnk = BuildMinimalWwiseBank(bankId: 42u, mediaId: 9001u, wemBytes: wem);

            string tempDir = CreateTempDir();
            try
            {
                string bnkPath = Path.Combine(tempDir, "TestVorbis.bnk");
                string exportDir = Path.Combine(tempDir, "out");
                File.WriteAllBytes(bnkPath, bnk);

                var module = new WwiseAudioModule();
                Assert.True(module.CanDecodeCodec("WWISE_VORBIS"));

                var input = ExternalDiscoveryInput.FromFile(bnkPath, tempDir);
                var read = module.ReadContainer(input, ExternalResourceLimits.Default);
                Assert.True(read.Success, read.ErrorMessage);
                var stream = Assert.Single(read.Resource!.Streams);
                Assert.Equal("WWISE_VORBIS", stream.Codec);
                Assert.True(stream.IsDecodable, stream.UnsupportedReason);

                var preview = module.Previewer!.CreatePreview(input, stream, new ExternalPreviewOptions { MaxDurationSeconds = 5.0 });
                Assert.True(preview.Success, preview.ErrorMessage);
                Assert.NotNull(preview.WavBytes);
                Assert.Equal("OggS", Encoding.ASCII.GetString(preview.WavBytes!, 0, 4));

                var export = module.Exporter!.Export(input, read.Resource, exportDir);
                Assert.True(export.Success, export.ErrorMessage);
                var exported = Assert.Single(export.Streams);
                Assert.True(exported.Exported, exported.SkippedReason);
                Assert.NotNull(exported.OutputPath);
                Assert.EndsWith(".ogg", exported.OutputPath!, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(exported.OutputPath!));

                byte[] exportedOgg = File.ReadAllBytes(exported.OutputPath!);
                ParseAndValidateOggPages(exportedOgg);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwiseVorbis_CorruptOrInvalidStreams_FailClosedWithDiagnostics()
        {
            byte[] valid = BuildValidWwiseVorbisEmbeddedFmt42(48000, 2, 1536, 0, 0, new[] { 0, 1, 0 });

            // 1) Truncated WEM
            var truncRes = WwiseVorbisDecoder.ReconstructOgg(valid.AsSpan(0, valid.Length / 2));
            Assert.False(truncRes.Success);
            Assert.Contains("WWISE_VORBIS", truncRes.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 2) Corrupt setup codebook ID (set codebook ID bits to 1023 which does not exist in library)
            byte[] badCb = (byte[])valid.Clone();
            var info = WwiseVorbisDecoder.Inspect(valid);
            int setupStart = info.DataOffset + (int)info.SetupPacketOffset + 2;
            badCb[setupStart + 1] = 0xFF;
            badCb[setupStart + 2] = 0xFF;
            var badCbRes = WwiseVorbisDecoder.ReconstructOgg(badCb);
            Assert.False(badCbRes.Success);
            Assert.Contains("WWISE_VORBIS", badCbRes.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 3) Invalid blocksize exponents (bs0 > bs1)
            byte[] badBs = (byte[])valid.Clone();
            int fmtPayload = 20; // 12 + 8
            badBs[fmtPayload + 0x18 + 0x28] = 12;
            badBs[fmtPayload + 0x18 + 0x29] = 8;
            var badBsInspect = WwiseVorbisDecoder.Inspect(badBs);
            Assert.False(badBsInspect.IsDecodable);
            Assert.Contains("blocksize", badBsInspect.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CriHca_UnencryptedV20AndV30_MonoStereoIntensityHfrAnd12Ch_DecodesToValidPcm16Wav()
        {
            // 1) HCA v2.0 stereo with intensity stereo, HFR bands, ATH curve, and loop points
            byte[] hcaV2 = BuildValidSyntheticHca(
                version: 0x0200,
                channels: 2,
                sampleRate: 48000,
                frameCount: 6,
                encoderDelay: 128,
                encoderPadding: 64,
                minResolution: 1,
                maxResolution: 15,
                totalBands: 128,
                baseBands: 64,
                stereoBands: 32,
                bandsPerHfrGroup: 8,
                useDecChunk: false,
                useAth: true,
                hasLoop: true,
                loopStartFrame: 1,
                loopEndFrame: 4,
                cipherType: 0,
                maskedHeader: false);

            var v2Decode = CriHcaDecoder.DecodeToWav(hcaV2);
            Assert.True(v2Decode.Success, v2Decode.Diagnostic);
            Assert.False(v2Decode.IsProtectedOrEncrypted);
            Assert.True(v2Decode.SmplChunkWritten);
            Assert.Equal(6L * 1024L - 128L - 64L, v2Decode.DecodedSamplesPerChannel);
            Assert.True(AudioMetadataExporter.TryInspectWav(v2Decode.WavBytes, out var v2Wav));
            Assert.Equal(48000, v2Wav.SampleRate);
            Assert.Equal(2, v2Wav.Channels);
            Assert.Equal(16, v2Wav.BitsPerSample);
            Assert.True(v2Wav.HasSmplChunk);
            Assert.True(ComputeWavPcm16Rms(v2Decode.WavBytes) > 50.0, "Decoded HCA v2.0 waveform should have non-zero energy");

            // 2) HCA v1.3 with 'dec\0' chunk (mono)
            byte[] hcaV13 = BuildValidSyntheticHca(
                version: 0x0103,
                channels: 1,
                sampleRate: 44100,
                frameCount: 4,
                encoderDelay: 0,
                encoderPadding: 0,
                minResolution: 1,
                maxResolution: 15,
                totalBands: 96,
                baseBands: 96,
                stereoBands: 0,
                bandsPerHfrGroup: 0,
                useDecChunk: true,
                useAth: false,
                hasLoop: false,
                loopStartFrame: 0,
                loopEndFrame: 0,
                cipherType: 0,
                maskedHeader: false);

            var v13Decode = CriHcaDecoder.DecodeToWav(hcaV13);
            Assert.True(v13Decode.Success, v13Decode.Diagnostic);
            Assert.True(AudioMetadataExporter.TryInspectWav(v13Decode.WavBytes, out var v13Wav));
            Assert.Equal(44100, v13Wav.SampleRate);
            Assert.Equal(1, v13Wav.Channels);
            Assert.Equal(4096L, v13Wav.SampleCount);
            Assert.True(ComputeWavPcm16Rms(v13Decode.WavBytes) > 50.0);

            // 3) HCA v3.0 with minResolution=0 (noise reconstruction) and 12 channels
            byte[] hcaV3_12ch = BuildValidSyntheticHca(
                version: 0x0300,
                channels: 12,
                sampleRate: 48000,
                frameCount: 3,
                encoderDelay: 256,
                encoderPadding: 0,
                minResolution: 0,
                maxResolution: 15,
                totalBands: 128,
                baseBands: 128,
                stereoBands: 0,
                bandsPerHfrGroup: 0,
                useDecChunk: false,
                useAth: false,
                hasLoop: false,
                loopStartFrame: 0,
                loopEndFrame: 0,
                cipherType: 0,
                maskedHeader: false);

            var v3Decode = CriHcaDecoder.DecodeToWav(hcaV3_12ch);
            Assert.True(v3Decode.Success, v3Decode.Diagnostic);
            Assert.True(AudioMetadataExporter.TryInspectWav(v3Decode.WavBytes, out var v3Wav));
            Assert.Equal(12, v3Wav.Channels);
            Assert.Equal(3L * 1024L - 256L, v3Wav.SampleCount);
            Assert.True(ComputeWavPcm16Rms(v3Decode.WavBytes) > 20.0);

            // 4) Bounded preview truncation
            var truncDecode = CriHcaDecoder.DecodeToWav(hcaV2, maxDurationSeconds: 0.025);
            Assert.True(truncDecode.Success, truncDecode.Diagnostic);
            Assert.True(truncDecode.DecodedSamplesPerChannel <= 1200);
            Assert.True(truncDecode.WavBytes.Length < v2Decode.WavBytes.Length);
        }

        [Fact]
        public void CriHca_StandaloneHcaAndAwb_InspectPreviewAndExport()
        {
            byte[] plainHca = BuildValidSyntheticHca(
                version: 0x0300,
                channels: 2,
                sampleRate: 48000,
                frameCount: 4,
                encoderDelay: 128,
                encoderPadding: 0,
                minResolution: 0,
                maxResolution: 15,
                totalBands: 128,
                baseBands: 96,
                stereoBands: 32,
                bandsPerHfrGroup: 0,
                useDecChunk: false,
                useAth: false,
                hasLoop: true,
                loopStartFrame: 1,
                loopEndFrame: 3,
                cipherType: 0,
                maskedHeader: false);

            byte[] encryptedHca = BuildValidSyntheticHca(
                version: 0x0200,
                channels: 2,
                sampleRate: 48000,
                frameCount: 3,
                encoderDelay: 0,
                encoderPadding: 0,
                minResolution: 1,
                maxResolution: 15,
                totalBands: 128,
                baseBands: 128,
                stereoBands: 0,
                bandsPerHfrGroup: 0,
                useDecChunk: false,
                useAth: false,
                hasLoop: false,
                loopStartFrame: 0,
                loopEndFrame: 0,
                cipherType: 56,
                maskedHeader: true);

            string tempDir = CreateTempDir();
            try
            {
                var module = new CriwareAudioModule();
                Assert.True(module.AudioDecoder.CanDecodeCodec("HCA"));

                // Standalone .hca
                string hcaPath = Path.Combine(tempDir, "theme.hca");
                File.WriteAllBytes(hcaPath, plainHca);
                var hcaInput = ExternalDiscoveryInput.FromFile(hcaPath, tempDir);

                var det = module.Detector.Detect(hcaInput);
                Assert.True(det.IsMatch);
                Assert.Equal(CriwareAudioModule.HcaFormatId, det.FormatId);

                var readHca = module.ContainerReader.ReadContainer(hcaInput, ExternalResourceLimits.Default);
                Assert.True(readHca.Success, readHca.ErrorMessage);
                var hcaStream = Assert.Single(readHca.Resource!.Streams);
                Assert.True(hcaStream.IsDecodable, hcaStream.UnsupportedReason);
                Assert.False(hcaStream.IsEncrypted);

                var preview = module.Previewer.CreatePreview(hcaInput, hcaStream, new ExternalPreviewOptions { MaxDurationSeconds = 2.0 });
                Assert.True(preview.Success, preview.ErrorMessage);
                Assert.True(AudioMetadataExporter.TryInspectWav(preview.WavBytes!, out _));

                string hcaOutDir = Path.Combine(tempDir, "hca_out");
                var exportHca = module.Exporter.Export(hcaInput, readHca.Resource, hcaOutDir);
                Assert.True(exportHca.Success, exportHca.ErrorMessage);
                var exportedEntry = Assert.Single(exportHca.Streams);
                Assert.True(exportedEntry.Exported, exportedEntry.SkippedReason);
                Assert.EndsWith(".wav", exportedEntry.OutputPath!, StringComparison.OrdinalIgnoreCase);

                // Mixed AWB with one unencrypted HCA and one encrypted HCA
                byte[] awbBytes = BuildAfs2Archive(subkey: 0, entries: new[] { (0u, plainHca), (1u, encryptedHca) });
                string awbPath = Path.Combine(tempDir, "mixed.awb");
                File.WriteAllBytes(awbPath, awbBytes);
                var awbInput = ExternalDiscoveryInput.FromFile(awbPath, tempDir);

                var readAwb = module.ContainerReader.ReadContainer(awbInput, ExternalResourceLimits.Default);
                Assert.True(readAwb.Success, readAwb.ErrorMessage);
                Assert.Equal(2, readAwb.Resource!.Streams.Count);
                Assert.True(readAwb.Resource.Streams[0].IsDecodable);
                Assert.False(readAwb.Resource.Streams[0].IsEncrypted);
                Assert.False(readAwb.Resource.Streams[1].IsDecodable);
                Assert.True(readAwb.Resource.Streams[1].IsEncrypted);

                string awbOutDir = Path.Combine(tempDir, "awb_out");
                var exportAwb = module.Exporter.Export(awbInput, readAwb.Resource, awbOutDir);
                Assert.True(exportAwb.Success, exportAwb.ErrorMessage);
                Assert.True(exportAwb.Streams[0].Exported);
                Assert.False(exportAwb.Streams[1].Exported);
                Assert.Contains("Protected", exportAwb.Streams[1].SkippedReason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CriHca_EncryptedStreams_StrictlyFailClosed()
        {
            byte[] plain = BuildValidSyntheticHca(0x0200, 2, 48000, 3, 0, 0, 1, 15, 128, 128, 0, 0, false, false, false, 0, 0, cipherType: 0, maskedHeader: false);
            byte[] ciph1 = BuildValidSyntheticHca(0x0200, 2, 48000, 3, 0, 0, 1, 15, 128, 128, 0, 0, false, false, false, 0, 0, cipherType: 1, maskedHeader: false);
            byte[] ciph56 = BuildValidSyntheticHca(0x0200, 2, 48000, 3, 0, 0, 1, 15, 128, 128, 0, 0, false, false, false, 0, 0, cipherType: 56, maskedHeader: false);
            byte[] masked = BuildValidSyntheticHca(0x0200, 2, 48000, 3, 0, 0, 1, 15, 128, 128, 0, 0, false, false, false, 0, 0, cipherType: 0, maskedHeader: true);

            // 1) Cipher type 1 -> strictly refused
            var r1 = CriHcaDecoder.DecodeToWav(ciph1);
            Assert.False(r1.Success);
            Assert.True(r1.IsProtectedOrEncrypted);
            Assert.Empty(r1.WavBytes);

            // 2) Cipher type 56 -> strictly refused
            var r56 = CriHcaDecoder.DecodeToWav(ciph56);
            Assert.False(r56.Success);
            Assert.True(r56.IsProtectedOrEncrypted);
            Assert.Empty(r56.WavBytes);

            // 3) Masked header bit (0x80) -> strictly refused
            var rMasked = CriHcaDecoder.DecodeToWav(masked);
            Assert.False(rMasked.Success);
            Assert.True(rMasked.IsProtectedOrEncrypted);
            Assert.Empty(rMasked.WavBytes);

            // 4) Non-zero AWB subkey -> strictly refused even if HCA ciph == 0
            var rSubkey = CriHcaDecoder.DecodeToWav(plain, awbSubkey: 0x3AC5);
            Assert.False(rSubkey.Success);
            Assert.True(rSubkey.IsProtectedOrEncrypted);
            Assert.Empty(rSubkey.WavBytes);
        }

        [Fact]
        public void CriHca_CorruptCrcOrSyncOrTruncated_FailsClosedWithDiagnostics()
        {
            byte[] valid = BuildValidSyntheticHca(0x0200, 2, 48000, 3, 0, 0, 1, 15, 128, 128, 0, 0, false, false, false, 0, 0, cipherType: 0, maskedHeader: false);
            Assert.True(CriHcaInspector.TryInspect(valid, 0, out var hdr, out _) && hdr != null);

            // 1) Corrupt header CRC16
            byte[] badHdrCrc = (byte[])valid.Clone();
            badHdrCrc[hdr.HeaderSize - 1] ^= 0xFF;
            var rHdr = CriHcaDecoder.DecodeToWav(badHdrCrc);
            Assert.False(rHdr.Success);
            Assert.Contains("CRC16", rHdr.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 2) Corrupt frame sync word
            byte[] badSync = (byte[])valid.Clone();
            badSync[hdr.HeaderSize] = 0xAA;
            var rSync = CriHcaDecoder.DecodeToWav(badSync);
            Assert.False(rSync.Success);
            Assert.Contains("sync", rSync.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 3) Corrupt frame CRC16 on frame 1 (valid frame 0, corrupt frame 1)
            byte[] badFrame1 = (byte[])valid.Clone();
            badFrame1[hdr.HeaderSize + hdr.FrameSize * 2 - 1] ^= 0x55;
            var rF1 = CriHcaDecoder.DecodeToWav(badFrame1);
            Assert.False(rF1.Success);
            Assert.Contains("CRC16", rF1.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 4) Truncated before first frame completes
            var rTrunc = CriHcaDecoder.DecodeToWav(valid.AsSpan(0, hdr.HeaderSize + 10));
            Assert.False(rTrunc.Success);
            Assert.Contains("truncated", rTrunc.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // ---- Synthetic Wwise Vorbis builders ----

        private static byte[] BuildMinimalValidStrippedSetupPayload(int channels, int codebookId0, int codebookId1)
        {
            var bw = new TestLsbBitWriter();
            // codebook_count_less1 = 1 (2 codebooks)
            bw.WriteBits(1u, 8);
            bw.WriteBits((uint)codebookId0, 10);
            bw.WriteBits((uint)codebookId1, 10);

            // floor_count_less1 = 0 (1 floor)
            bw.WriteBits(0u, 6);
            bw.WriteBits(1u, 5); // floor1_partitions = 1
            bw.WriteBits(0u, 4); // partition_class[0] = 0 (maxClass = 0)
            bw.WriteBits(0u, 3); // class_dimensions_less1 = 0 (1 dim)
            bw.WriteBits(0u, 2); // class_subclasses = 0 (1 subclass entry, no masterbook)
            bw.WriteBits(1u, 8); // subclass_book_plus1 = 1 -> book 0
            bw.WriteBits(0u, 2); // multiplier_less1 = 0
            bw.WriteBits(4u, 4); // rangebits = 4
            bw.WriteBits(5u, 4); // X[0]

            // residue_count_less1 = 0 (1 residue)
            bw.WriteBits(0u, 6);
            bw.WriteBits(0u, 2); // residue_type = 0
            bw.WriteBits(0u, 24); // begin
            bw.WriteBits(64u, 24); // end
            bw.WriteBits(15u, 24); // partition_size_less1
            bw.WriteBits(0u, 6); // classifications_less1 = 0 (1 class)
            bw.WriteBits(0u, 8); // classbook = 0
            bw.WriteBits(1u, 3); // low_bits = 1 (bit 0 set)
            bw.WriteBits(0u, 1); // high_bits flag = 0
            bw.WriteBits(1u, 8); // residue_book for cascade bit 0 = 1

            // mapping_count_less1 = 0 (1 mapping)
            bw.WriteBits(0u, 6);
            bw.WriteBits(0u, 1); // submaps_flag = 0 (1 submap)
            if (channels > 1)
            {
                bw.WriteBits(1u, 1); // coupling_flag = 1
                bw.WriteBits(0u, 8); // coupling_steps_less1 = 0 (1 step)
                int chBits = ILog(channels - 1);
                bw.WriteBits(0u, chBits); // magnitude = 0
                bw.WriteBits(1u, chBits); // angle = 1
            }
            else
            {
                bw.WriteBits(0u, 1); // coupling_flag = 0
            }
            bw.WriteBits(0u, 2); // reserved = 0
            bw.WriteBits(0u, 8); // time_config
            bw.WriteBits(0u, 8); // floor_number = 0
            bw.WriteBits(0u, 8); // residue_number = 0

            // mode_count_less1 = 1 (2 modes: mode 0 short, mode 1 long)
            bw.WriteBits(1u, 6);
            bw.WriteBits(0u, 1); // mode 0: block_flag = 0 (short)
            bw.WriteBits(0u, 8); // mapping = 0
            bw.WriteBits(1u, 1); // mode 1: block_flag = 1 (long)
            bw.WriteBits(0u, 8); // mapping = 0

            return bw.ToArray();
        }

        private static byte[] BuildValidWwiseVorbisEmbeddedFmt42(
            int sampleRate,
            int channels,
            uint sampleCount,
            uint loopStart,
            uint loopEnd,
            int[] packetModes)
        {
            byte[] setupPayload = BuildMinimalValidStrippedSetupPayload(channels, codebookId0: 0, codebookId1: 1);

            using var dataMs = new MemoryStream();
            // 2-byte setup packet header
            WriteU16(dataMs, (ushort)setupPayload.Length, true);
            dataMs.Write(setupPayload);
            uint firstAudioOffset = (uint)dataMs.Position;

            for (int i = 0; i < packetModes.Length; i++)
            {
                byte[] pkt = new byte[12];
                // Modified packet: low modeBits (1 bit) = mode number, rest arbitrary payload
                pkt[0] = (byte)((packetModes[i] & 1) | ((i + 1) << 1));
                for (int b = 1; b < pkt.Length; b++) pkt[b] = (byte)(0x10 + i + b);
                WriteU16(dataMs, (ushort)pkt.Length, true);
                dataMs.Write(pkt);
            }
            byte[] dataChunkPayload = dataMs.ToArray();

            // fmt chunk size 0x42 (66 bytes) embedding vorb(0x2A) at offset 0x18
            byte[] fmt = new byte[0x42];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), 0); // blockAlign
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 0); // bitsPerSample
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 0x30); // cbSize = 0x42 - 0x12

            // Embedded vorb at fmt + 0x18
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x00, 4), sampleCount);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x04, 4), 0x000000D9u); // mod_signal -> modPackets=true
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x10, 4), 0u); // setupPacketOffset
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x14, 4), firstAudioOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0x18 + 0x24, 4), 0xEC69CB18u); // uid
            fmt[0x18 + 0x28] = 8;  // blockSize0Pow = 256
            fmt[0x18 + 0x29] = 11; // blockSize1Pow = 2048

            using var bodyMs = new MemoryStream();
            WriteRiffChunk(bodyMs, "fmt ", fmt, true);
            WriteRiffChunk(bodyMs, "data", dataChunkPayload, true);

            byte[] wem = WrapRiffWave(bodyMs.ToArray(), true);
            if (loopEnd > loopStart)
            {
                wem = AudioMetadataExporter.InjectWavSmplChunk(wem, loopStart, loopEnd, sampleRate);
            }
            return wem;
        }

        private static byte[] BuildValidWwiseVorbisSeparateVorb32(int sampleRate, int channels, uint sampleCount, bool bigEndian)
        {
            bool le = !bigEndian;
            byte[] setupPayload = BuildMinimalValidStrippedSetupPayload(channels, codebookId0: 0, codebookId1: 1);

            using var dataMs = new MemoryStream();
            // 6-byte setup packet header (size u16, granule u32 = 0)
            WriteU16(dataMs, (ushort)setupPayload.Length, le);
            WriteU32(dataMs, 0u, le);
            dataMs.Write(setupPayload);
            uint firstAudioOffset = (uint)dataMs.Position;

            for (int i = 0; i < 3; i++)
            {
                byte[] pkt = new byte[10];
                pkt[0] = (byte)((i & 1) << 1); // standard Vorbis packet: bit 0 = 0, bit 1 = mode
                for (int b = 1; b < pkt.Length; b++) pkt[b] = (byte)(0x20 + b);
                WriteU16(dataMs, (ushort)pkt.Length, le);
                WriteU32(dataMs, (uint)(i * 256), le);
                dataMs.Write(pkt);
            }
            byte[] dataChunkPayload = dataMs.ToArray();

            byte[] fmt = new byte[0x18];
            WriteU16Span(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis, le);
            WriteU16Span(fmt.AsSpan(2, 2), (ushort)channels, le);
            WriteU32Span(fmt.AsSpan(4, 4), (uint)sampleRate, le);
            WriteU32Span(fmt.AsSpan(8, 4), 12000u, le);
            WriteU16Span(fmt.AsSpan(12, 2), 0, le);
            WriteU16Span(fmt.AsSpan(14, 2), 0, le);
            WriteU16Span(fmt.AsSpan(16, 2), 6, le);

            byte[] vorb = new byte[0x32];
            WriteU32Span(vorb.AsSpan(0x00, 4), sampleCount, le);
            WriteU32Span(vorb.AsSpan(0x18, 4), 0u, le);
            WriteU32Span(vorb.AsSpan(0x1C, 4), firstAudioOffset, le);
            WriteU32Span(vorb.AsSpan(0x2C, 4), 0x12345678u, le);
            vorb[0x30] = 8;
            vorb[0x31] = 11;

            using var bodyMs = new MemoryStream();
            WriteRiffChunk(bodyMs, "fmt ", fmt, le);
            WriteRiffChunk(bodyMs, "vorb", vorb, le);
            WriteRiffChunk(bodyMs, "data", dataChunkPayload, le);
            return WrapRiffWave(bodyMs.ToArray(), le);
        }

        private static byte[] BuildValidWwiseVorbisHeaderTriad(int sampleRate, int channels, uint sampleCount)
        {
            // Ident packet (30 bytes)
            byte[] ident = new byte[30];
            ident[0] = 1;
            Encoding.ASCII.GetBytes("vorbis").CopyTo(ident, 1);
            ident[11] = (byte)channels;
            BinaryPrimitives.WriteInt32LittleEndian(ident.AsSpan(12, 4), sampleRate);
            ident[28] = 0xB8;
            ident[29] = 1;

            // Comment packet
            byte[] comment = new byte[16];
            comment[0] = 3;
            Encoding.ASCII.GetBytes("vorbis").CopyTo(comment, 1);
            comment[15] = 1;

            // Minimal valid setup packet with 1 full codebook ("BCV", 1 dim, 1 entry, non-ordered non-sparse len=1, lookup=0)
            var sbw = new TestLsbBitWriter();
            sbw.WriteBits(5u, 8);
            foreach (byte b in Encoding.ASCII.GetBytes("vorbis")) sbw.WriteBits(b, 8);
            sbw.WriteBits(0u, 8); // codebook_count_less1 = 0
            sbw.WriteBits(0x564342u, 24); // "BCV"
            sbw.WriteBits(1u, 16); // dimensions = 1
            sbw.WriteBits(1u, 24); // entries = 1
            sbw.WriteBits(0u, 1); // ordered = 0
            sbw.WriteBits(0u, 1); // sparse = 0
            sbw.WriteBits(0u, 5); // codeword_length_less1 = 0 (len 1)
            sbw.WriteBits(0u, 4); // lookup_type = 0
            sbw.WriteBits(0u, 6); // time_count_less1
            sbw.WriteBits(0u, 16); // dummy time
            sbw.WriteBits(1u, 1); // framing
            byte[] setup = sbw.ToArray();

            using var dataMs = new MemoryStream();
            WriteU32(dataMs, (uint)ident.Length, true); WriteU32(dataMs, 0u, true); dataMs.Write(ident);
            WriteU32(dataMs, (uint)comment.Length, true); WriteU32(dataMs, 0u, true); dataMs.Write(comment);
            WriteU32(dataMs, (uint)setup.Length, true); WriteU32(dataMs, 0u, true); dataMs.Write(setup);
            uint firstAudioOffset = (uint)dataMs.Position;

            byte[] audioPkt = new byte[] { 0x00, 0x11, 0x22, 0x33, 0x44 };
            WriteU32(dataMs, (uint)audioPkt.Length, true); WriteU32(dataMs, 1024u, true); dataMs.Write(audioPkt);
            WriteU32(dataMs, (uint)audioPkt.Length, true); WriteU32(dataMs, sampleCount, true); dataMs.Write(audioPkt);
            byte[] dataPayload = dataMs.ToArray();

            byte[] fmt = new byte[0x12];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)WwiseWemCodec.Vorbis);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);

            byte[] vorb = new byte[0x28];
            BinaryPrimitives.WriteUInt32LittleEndian(vorb.AsSpan(0x00, 4), sampleCount);
            BinaryPrimitives.WriteUInt32LittleEndian(vorb.AsSpan(0x18, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(vorb.AsSpan(0x1C, 4), firstAudioOffset);

            using var bodyMs = new MemoryStream();
            WriteRiffChunk(bodyMs, "fmt ", fmt, true);
            WriteRiffChunk(bodyMs, "vorb", vorb, true);
            WriteRiffChunk(bodyMs, "data", dataPayload, true);
            return WrapRiffWave(bodyMs.ToArray(), true);
        }

        private static byte[] BuildMinimalWwiseBank(uint bankId, uint mediaId, byte[] wemBytes)
        {
            using var ms = new MemoryStream();
            byte[] bkhd = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);
            WriteRiffChunk(ms, "BKHD", bkhd, true);

            byte[] didx = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), mediaId);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)wemBytes.Length);
            WriteRiffChunk(ms, "DIDX", didx, true);
            WriteRiffChunk(ms, "DATA", wemBytes, true);
            return ms.ToArray();
        }

        // ---- Synthetic valid CRIWARE HCA builder ----

        private static byte[] BuildValidSyntheticHca(
            ushort version,
            int channels,
            int sampleRate,
            uint frameCount,
            ushort encoderDelay,
            ushort encoderPadding,
            byte minResolution,
            byte maxResolution,
            int totalBands,
            int baseBands,
            int stereoBands,
            byte bandsPerHfrGroup,
            bool useDecChunk,
            bool useAth,
            bool hasLoop,
            uint loopStartFrame,
            uint loopEndFrame,
            ushort cipherType,
            bool maskedHeader)
        {
            int frameSize = Math.Max(256, channels * 256);
            byte maskBit = maskedHeader ? (byte)0x80 : (byte)0x00;

            using var hdrMs = new MemoryStream();
            WriteTag(hdrMs, "HCA\0", maskBit);
            WriteU16(hdrMs, version, false);
            WriteU16(hdrMs, 0, false); // placeholder headerSize

            // fmt\0
            WriteTag(hdrMs, "fmt\0", maskBit);
            hdrMs.WriteByte((byte)channels);
            hdrMs.WriteByte((byte)((sampleRate >> 16) & 0xFF));
            hdrMs.WriteByte((byte)((sampleRate >> 8) & 0xFF));
            hdrMs.WriteByte((byte)(sampleRate & 0xFF));
            WriteU32(hdrMs, frameCount, false);
            WriteU16(hdrMs, encoderDelay, false);
            WriteU16(hdrMs, encoderPadding, false);

            if (useDecChunk)
            {
                WriteTag(hdrMs, "dec\0", maskBit);
                WriteU16(hdrMs, (ushort)frameSize, false);
                hdrMs.WriteByte(minResolution);
                hdrMs.WriteByte(maxResolution);
                hdrMs.WriteByte((byte)(totalBands - 1));
                hdrMs.WriteByte((byte)(baseBands - 1));
                hdrMs.WriteByte((byte)((1 << 4) | 0)); // trackCount=1, channelConfig=0
                hdrMs.WriteByte(stereoBands > 0 ? (byte)1 : (byte)0);
            }
            else
            {
                WriteTag(hdrMs, "comp", maskBit);
                WriteU16(hdrMs, (ushort)frameSize, false);
                hdrMs.WriteByte(minResolution);
                hdrMs.WriteByte(maxResolution);
                hdrMs.WriteByte(1); // trackCount
                hdrMs.WriteByte(0); // channelConfig
                hdrMs.WriteByte((byte)totalBands);
                hdrMs.WriteByte((byte)baseBands);
                hdrMs.WriteByte((byte)stereoBands);
                hdrMs.WriteByte(bandsPerHfrGroup);
                hdrMs.WriteByte(0); // msStereo
                hdrMs.WriteByte(0); // reserved
            }

            if (useAth)
            {
                WriteTag(hdrMs, "ath\0", maskBit);
                WriteU16(hdrMs, 1, false);
            }

            if (hasLoop)
            {
                WriteTag(hdrMs, "loop", maskBit);
                WriteU32(hdrMs, loopStartFrame, false);
                WriteU32(hdrMs, loopEndFrame, false);
                WriteU16(hdrMs, 128, false); // preLoopSamples
                WriteU16(hdrMs, 64, false);  // postLoopSamples
            }

            WriteTag(hdrMs, "ciph", maskBit);
            WriteU16(hdrMs, cipherType, false);

            WriteTag(hdrMs, "rva\0", maskBit);
            Span<byte> rvaBuf = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(rvaBuf, 1.0f);
            hdrMs.Write(rvaBuf);

            WriteU16(hdrMs, 0, false); // placeholder CRC16

            byte[] headerBytes = hdrMs.ToArray();
            ushort headerSize = (ushort)headerBytes.Length;
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(6, 2), headerSize);
            ushort headerCrc = CriHcaDecoder.ComputeCrc16(headerBytes.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(headerBytes.AsSpan(headerSize - 2, 2), headerCrc);

            int hfrBands = Math.Max(0, totalBands - baseBands - stereoBands);
            int hfrGroups = bandsPerHfrGroup > 0 && hfrBands > 0
                ? (hfrBands + bandsPerHfrGroup - 1) / bandsPerHfrGroup
                : 0;

            using var outMs = new MemoryStream(headerSize + (int)frameCount * frameSize);
            outMs.Write(headerBytes);

            for (uint f = 0; f < frameCount; f++)
            {
                byte[] frame = BuildValidSyntheticHcaFrame(
                    version,
                    channels,
                    frameSize,
                    minResolution,
                    maxResolution,
                    baseBands,
                    stereoBands,
                    hfrGroups,
                    useAth,
                    sampleRate,
                    (int)f);
                outMs.Write(frame);
            }

            return outMs.ToArray();
        }

        private static byte[] BuildValidSyntheticHcaFrame(
            ushort version,
            int channels,
            int frameSize,
            byte minResolution,
            byte maxResolution,
            int baseBands,
            int stereoBands,
            int hfrGroups,
            bool useAth,
            int sampleRate,
            int frameIndex)
        {
            byte[] frame = new byte[frameSize];
            var bw = new TestMsbBitWriter(frame);

            // Sync 0xFFFF, acceptableNoiseLevel, evaluationBoundary
            int anl = 120;
            int evalBoundary = 16;
            bw.WriteBits(0xFFFF, 16);
            bw.WriteBits(anl, 9);
            bw.WriteBits(evalBoundary, 7);

            byte[] athCurve = new byte[128];
            if (useAth)
            {
                int acc = 0;
                for (int i = 0; i < 128; i++)
                {
                    acc += sampleRate;
                    int idx = acc >> 13;
                    athCurve[i] = idx < CriHcaTables.AthCurve.Length ? CriHcaTables.AthCurve[idx] : (byte)0xFF;
                }
            }

            int packedNoise = (anl << 8) - evalBoundary;
            var resolutions = new int[channels][];
            var codedCounts = new int[channels];

            for (int c = 0; c < channels; c++)
            {
                bool isStereoSecondary = stereoBands > 0 && channels == 2 && c == 1;
                int codedCount = isStereoSecondary ? baseBands : baseBands + stereoBands;
                codedCounts[c] = codedCount;

                int hsCount = (!isStereoSecondary && hfrGroups > 0 && version > 0x0200) ? hfrGroups : 0;
                int sfCount = codedCount + hsCount;

                // Fixed 6-bit scale factors (delta_bits = 6) for deterministic exact construction
                bw.WriteBits(6, 3);
                int[] sfs = new int[sfCount];
                for (int i = 0; i < codedCount; i++)
                {
                    // Put strong energy in low-frequency tonal bands 2..5 and lower scale in upper bands
                    if (i is >= 2 and <= 5)
                    {
                        sfs[i] = 56;
                    }
                    else if (i is >= 6 and <= 12 && minResolution == 0)
                    {
                        // Low scale factor with minResolution=0 triggers v3.0 noise reconstruction
                        sfs[i] = 10;
                    }
                    else
                    {
                        sfs[i] = 0;
                    }
                    bw.WriteBits(sfs[i], 6);
                }

                for (int g = 0; g < hsCount; g++)
                {
                    sfs[codedCount + g] = 35;
                    bw.WriteBits(35, 6);
                }

                // Intensity stereo or v2.0 HFR scales
                if (isStereoSecondary)
                {
                    if (version <= 0x0200)
                    {
                        for (int sf = 0; sf < 8; sf++)
                        {
                            bw.WriteBits(6, 4); // slight stereo tilt
                        }
                    }
                    else
                    {
                        bw.WriteBits(6, 4); // initial intensity
                        bw.WriteBits(3, 2); // delta_bits = 3 (fixed 4-bit)
                        for (int sf = 1; sf < 8; sf++)
                        {
                            bw.WriteBits(6, 4);
                        }
                    }
                }
                else if (version <= 0x0200 && hfrGroups > 0)
                {
                    for (int g = 0; g < hfrGroups; g++)
                    {
                        bw.WriteBits(35, 6);
                    }
                }

                resolutions[c] = new int[codedCount];
                for (int i = 0; i < codedCount; i++)
                {
                    int sf = sfs[i];
                    int res = 0;
                    if (sf > 0)
                    {
                        int nl = athCurve[i] + ((packedNoise + i) >> 8);
                        int curvePos = nl + 1 - ((5 * sf) >> 1);
                        if (curvePos < 0) res = 15;
                        else if (curvePos < CriHcaTables.ScaleToResolutionCurve.Length) res = CriHcaTables.ScaleToResolutionCurve[curvePos];
                        else res = 0;
                        res = Math.Clamp(res, minResolution, maxResolution);
                    }
                    resolutions[c][i] = res;
                }
            }

            // Write 8 subframes of quantized spectral coefficients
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
                        int qVal = (i == 3)
                            ? (((sf + frameIndex + c) & 1) == 0 ? amp : -amp)
                            : 0;

                        if (res < 8)
                        {
                            int bits = CriHcaTables.QuantizeSpectrumBits[res][qVal + 8];
                            int code = CriHcaTables.QuantizeSpectrumValue[res][qVal + 8];
                            bw.WriteBits(code, bits);
                        }
                        else
                        {
                            int magBits = CriHcaTables.QuantizedSpectrumMaxBits[res] - 1;
                            bw.WriteBits(Math.Abs(qVal), magBits);
                            if (qVal != 0)
                            {
                                bw.WriteBits(qVal < 0 ? 1 : 0, 1);
                            }
                        }
                    }
                }
            }

            Assert.True(bw.Position <= (frameSize - 2) * 8, $"Synthetic HCA frame overflowed ({bw.Position} bits > {(frameSize - 2) * 8})");

            ushort crc = CriHcaDecoder.ComputeCrc16(frame.AsSpan(0, frameSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frameSize - 2, 2), crc);
            return frame;
        }

        private static byte[] BuildAfs2Archive(ushort subkey, (uint Id, byte[] Payload)[] entries)
        {
            const ushort alignment = 32;
            int headerLen = 16 + entries.Length * 2 + (entries.Length + 1) * 4;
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
            result[4] = 2; // version
            result[5] = 4; // offsetFieldSize
            result[6] = 2; // idFieldSize
            result[7] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8, 4), entries.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14, 2), subkey);

            int pos = 16;
            for (int i = 0; i < entries.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos, 2), (ushort)entries[i].Id);
                pos += 2;
            }
            for (int i = 0; i <= entries.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(pos, 4), offsets[i]);
                pos += 4;
            }
            for (int i = 0; i < entries.Length; i++)
            {
                Buffer.BlockCopy(entries[i].Payload, 0, result, offsets[i], entries[i].Payload.Length);
            }
            return result;
        }

        // ---- Ogg & WAV validation helpers ----

        private readonly record struct OggPageInfo(byte HeaderType, long GranulePosition, uint Sequence, byte[] SegmentTable, byte[] Body);

        private static List<OggPageInfo> ParseAndValidateOggPages(byte[] ogg)
        {
            var pages = new List<OggPageInfo>();
            int pos = 0;
            uint expectedSeq = 0;

            while (pos < ogg.Length)
            {
                Assert.True(pos + 27 <= ogg.Length, $"Truncated Ogg page header at offset {pos}");
                Assert.Equal("OggS", Encoding.ASCII.GetString(ogg, pos, 4));
                Assert.Equal((byte)0, ogg[pos + 4]);

                byte headerType = ogg[pos + 5];
                long granule = BinaryPrimitives.ReadInt64LittleEndian(ogg.AsSpan(pos + 6, 8));
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(ogg.AsSpan(pos + 18, 4));
                uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(ogg.AsSpan(pos + 22, 4));
                int segCount = ogg[pos + 26];

                Assert.Equal(expectedSeq++, seq);
                Assert.True(pos + 27 + segCount <= ogg.Length);

                byte[] segTable = ogg.AsSpan(pos + 27, segCount).ToArray();
                int bodyLen = 0;
                for (int i = 0; i < segCount; i++) bodyLen += segTable[i];

                int pageLen = 27 + segCount + bodyLen;
                Assert.True(pos + pageLen <= ogg.Length);

                byte[] pageCopy = ogg.AsSpan(pos, pageLen).ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(pageCopy.AsSpan(22, 4), 0u);
                uint computedCrc = Fsb5VorbisReconstructor.ComputeOggCrc32(pageCopy);
                Assert.Equal(storedCrc, computedCrc);

                byte[] body = ogg.AsSpan(pos + 27 + segCount, bodyLen).ToArray();
                pages.Add(new OggPageInfo(headerType, granule, seq, segTable, body));
                pos += pageLen;
            }

            Assert.Equal(ogg.Length, pos);
            Assert.NotEmpty(pages);
            return pages;
        }

        private static List<byte[]> ExtractOggPackets(List<OggPageInfo> pages)
        {
            var packets = new List<byte[]>();
            using var current = new MemoryStream();
            foreach (var page in pages)
            {
                int bodyPos = 0;
                foreach (byte lace in page.SegmentTable)
                {
                    if (lace > 0)
                    {
                        current.Write(page.Body, bodyPos, lace);
                        bodyPos += lace;
                    }
                    if (lace < 255)
                    {
                        packets.Add(current.ToArray());
                        current.SetLength(0);
                    }
                }
            }
            return packets;
        }

        private static double ComputeWavPcm16Rms(byte[] wav)
        {
            int pos = 12;
            while (pos + 8 <= wav.Length)
            {
                string id = Encoding.ASCII.GetString(wav, pos, 4);
                int sz = (int)BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 4, 4));
                if (id == "data")
                {
                    int start = pos + 8;
                    int count = Math.Min(sz, wav.Length - start) / 2;
                    if (count <= 0) return 0.0;
                    double sumSq = 0.0;
                    for (int i = 0; i < count; i++)
                    {
                        short s = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start + i * 2, 2));
                        sumSq += (double)s * s;
                    }
                    return Math.Sqrt(sumSq / count);
                }
                pos += 8 + sz + (sz & 1);
            }
            return 0.0;
        }

        // ---- Small bit/byte helpers ----

        private static int ILog(int v)
        {
            int b = 0;
            while (v > 0) { b++; v >>= 1; }
            return b;
        }

        private static int AlignUp(int value, int alignment) =>
            alignment <= 1 ? value : ((value + alignment - 1) / alignment) * alignment;

        private static void WriteTag(Stream s, string ascii4, byte maskBit)
        {
            for (int i = 0; i < 4; i++)
            {
                byte b = (byte)ascii4[i];
                s.WriteByte(b == 0 ? (byte)0 : (byte)(b | maskBit));
            }
        }

        private static void WriteU16(Stream s, ushort val, bool le)
        {
            Span<byte> buf = stackalloc byte[2];
            WriteU16Span(buf, val, le);
            s.Write(buf);
        }

        private static void WriteU32(Stream s, uint val, bool le)
        {
            Span<byte> buf = stackalloc byte[4];
            WriteU32Span(buf, val, le);
            s.Write(buf);
        }

        private static void WriteU16Span(Span<byte> buf, ushort val, bool le)
        {
            if (le) BinaryPrimitives.WriteUInt16LittleEndian(buf, val);
            else BinaryPrimitives.WriteUInt16BigEndian(buf, val);
        }

        private static void WriteU32Span(Span<byte> buf, uint val, bool le)
        {
            if (le) BinaryPrimitives.WriteUInt32LittleEndian(buf, val);
            else BinaryPrimitives.WriteUInt32BigEndian(buf, val);
        }

        private static void WriteRiffChunk(Stream s, string tag, byte[] payload, bool le)
        {
            s.Write(Encoding.ASCII.GetBytes(tag));
            WriteU32(s, (uint)payload.Length, le);
            s.Write(payload);
        }

        private static byte[] WrapRiffWave(byte[] body, bool le)
        {
            byte[] res = new byte[12 + body.Length];
            Encoding.ASCII.GetBytes(le ? "RIFF" : "RIFX").CopyTo(res, 0);
            WriteU32Span(res.AsSpan(4, 4), (uint)(4 + body.Length), le);
            Encoding.ASCII.GetBytes("WAVE").CopyTo(res, 8);
            Buffer.BlockCopy(body, 0, res, 12, body.Length);
            return res;
        }

        private sealed class TestLsbBitWriter
        {
            private readonly List<byte> _bytes = new();
            private byte _acc;
            private int _bits;

            public void WriteBits(uint value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    if (((value >> i) & 1u) != 0)
                    {
                        _acc |= (byte)(1 << _bits);
                    }
                    _bits++;
                    if (_bits == 8)
                    {
                        _bytes.Add(_acc);
                        _acc = 0;
                        _bits = 0;
                    }
                }
            }

            public byte[] ToArray()
            {
                if (_bits > 0)
                {
                    _bytes.Add(_acc);
                    _acc = 0;
                    _bits = 0;
                }
                return _bytes.ToArray();
            }
        }

        private sealed class TestMsbBitWriter
        {
            private readonly byte[] _buf;
            public int Position { get; private set; }

            public TestMsbBitWriter(byte[] buf) => _buf = buf;

            public void WriteBits(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    int bit = (value >> i) & 1;
                    if (bit != 0)
                    {
                        _buf[Position >> 3] |= (byte)(1 << (7 - (Position & 7)));
                    }
                    Position++;
                }
            }
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_CodecTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }
    }
}
