#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class CriwareAudioTests
    {
        [Fact]
        public void UtfTableReader_ParsesAllStorageFlagsAndDataTypes()
        {
            byte[] blob = { 0xDE, 0xAD, 0xBE, 0xEF };
            byte[] utfBytes = BuildUtfTable(
                tableName: "TestSchema",
                columns: new[]
                {
                    new UtfColSpec("ColConstByte", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, (byte)42),
                    new UtfColSpec("ColZeroU32", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName, null),
                    new UtfColSpec("ColSByte", CriUtfColumnType.SByte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColU16", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColI16", CriUtfColumnType.Int16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColU32", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColI32", CriUtfColumnType.Int32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColU64", CriUtfColumnType.UInt64, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColI64", CriUtfColumnType.Int64, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColF32", CriUtfColumnType.Single, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColF64", CriUtfColumnType.Double, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColStr", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ColData", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                rows: new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["ColSByte"] = (sbyte)-7,
                        ["ColU16"] = (ushort)512,
                        ["ColI16"] = (short)-1024,
                        ["ColU32"] = 0x12345678u,
                        ["ColI32"] = -987654,
                        ["ColU64"] = 0x1122334455667788ul,
                        ["ColI64"] = -1234567890123L,
                        ["ColF32"] = 3.5f,
                        ["ColF64"] = 6.25d,
                        ["ColStr"] = "alpha_cue",
                        ["ColData"] = blob
                    }
                });

            Assert.True(CriUtfTableReader.IsUtfTable(utfBytes));
            var table = CriUtfTableReader.Read(utfBytes);

            Assert.Equal("TestSchema", table.TableName);
            Assert.Single(table.Rows);
            var row = table.Rows[0];

            Assert.True(row.TryGetByte("ColConstByte", out byte cb));
            Assert.Equal(42, cb);
            Assert.True(row.TryGetUInt32("ColZeroU32", out uint zu));
            Assert.Equal(0u, zu);
            Assert.Equal((sbyte)-7, row.Values["ColSByte"]);
            Assert.True(row.TryGetUInt16("ColU16", out ushort u16));
            Assert.Equal(512, u16);
            Assert.Equal((short)-1024, row.Values["ColI16"]);
            Assert.True(row.TryGetUInt32("ColU32", out uint u32));
            Assert.Equal(0x12345678u, u32);
            Assert.True(row.TryGetInt32("ColI32", out int i32));
            Assert.Equal(-987654, i32);
            Assert.True(row.TryGetUInt64("ColU64", out ulong u64));
            Assert.Equal(0x1122334455667788ul, u64);
            Assert.True(row.TryGetInt64("ColI64", out long i64));
            Assert.Equal(-1234567890123L, i64);
            Assert.True(row.TryGetSingle("ColF32", out float f32));
            Assert.Equal(3.5f, f32);
            Assert.True(row.TryGetDouble("ColF64", out double f64));
            Assert.Equal(6.25d, f64);
            Assert.True(row.TryGetString("ColStr", out string str));
            Assert.Equal("alpha_cue", str);
            Assert.True(row.TryGetBytes("ColData", out byte[] parsedBlob));
            Assert.Equal(blob, parsedBlob);
        }

        [Fact]
        public void UtfTableReader_EnforcesSafetyLimits()
        {
            byte[] utfBytes = BuildUtfTable(
                tableName: "Limited",
                columns: new[]
                {
                    new UtfColSpec("Id", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                rows: new[]
                {
                    new Dictionary<string, object?> { ["Id"] = 1u },
                    new Dictionary<string, object?> { ["Id"] = 2u },
                    new Dictionary<string, object?> { ["Id"] = 3u }
                });

            var rowLimit = new ExternalResourceLimits { MaxEntryCount = 2 };
            var exRow = Assert.Throws<ExternalResourceLimitException>(() => CriUtfTableReader.Read(utfBytes, rowLimit));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, exRow.LimitKind);

            var sizeLimit = new ExternalResourceLimits { MaxContainerSizeBytes = 16 };
            var exSize = Assert.Throws<ExternalResourceLimitException>(() => CriUtfTableReader.Read(utfBytes, sizeLimit));
            Assert.Equal(ExternalResourceLimitKind.ContainerSizeBytes, exSize.LimitKind);

            var depthLimit = new ExternalResourceLimits { MaxNestingDepth = 1 };
            var exDepth = Assert.Throws<ExternalResourceLimitException>(() => CriUtfTableReader.Read(utfBytes, depthLimit, currentDepth: 2));
            Assert.Equal(ExternalResourceLimitKind.NestingDepth, exDepth.LimitKind);
        }

        [Fact]
        public void AwbReader_ParsesAfs2V1AndV2WithAlignmentAndSubkeyDetection()
        {
            byte[] adxEntry = BuildAdxStream(version: 3, channels: 1, sampleRate: 24000, totalSamples: 64, hasLoop: false, loopStart: 0, loopEnd: 0, encrypted: false);
            byte[] hcaEntry = BuildHcaStream(channels: 2, sampleRate: 48000, frameCount: 4, hasLoop: true, loopStartFrame: 1, loopEndFrame: 3, cipherType: 0, maskedHeader: false);

            byte[] afs2V1 = BuildAfs2Archive(
                version: 1,
                offsetFieldSize: 2,
                idFieldSize: 2,
                alignment: 32,
                subkey: 0,
                entries: new[] { (10u, adxEntry), (20u, hcaEntry) });

            var parsedV1 = CriAwbReader.Read(afs2V1);
            Assert.Equal((byte)1, parsedV1.Version);
            Assert.False(parsedV1.HasSubkey);
            Assert.Equal(2, parsedV1.Entries.Count);
            Assert.Equal(10u, parsedV1.Entries[0].Id);
            Assert.Equal(CriInnerCodec.Adx, parsedV1.Entries[0].DetectedCodec);
            Assert.Equal(0, parsedV1.Entries[0].Offset % 32);
            Assert.Equal(adxEntry.Length, parsedV1.Entries[0].Size);
            Assert.Equal(20u, parsedV1.Entries[1].Id);
            Assert.Equal(CriInnerCodec.Hca, parsedV1.Entries[1].DetectedCodec);
            Assert.Equal(0, parsedV1.Entries[1].Offset % 32);

            byte[] afs2V2Encrypted = BuildAfs2Archive(
                version: 2,
                offsetFieldSize: 4,
                idFieldSize: 4,
                alignment: 16,
                subkey: 0x1234,
                entries: new[] { (100u, hcaEntry) });

            var parsedV2 = CriAwbReader.Read(afs2V2Encrypted);
            Assert.Equal((byte)2, parsedV2.Version);
            Assert.True(parsedV2.HasSubkey);
            Assert.Equal((ushort)0x1234, parsedV2.Subkey);
            Assert.Single(parsedV2.Entries);
            Assert.Equal(100u, parsedV2.Entries[0].Id);

            var entryLimit = new ExternalResourceLimits { MaxEntryCount = 1 };
            Assert.Throws<ExternalResourceLimitException>(() => CriAwbReader.Read(afs2V1, entryLimit));
        }

        [Fact]
        public void AdxDecoder_DecodesV3AndV4ToWavWithSmplLoopChunk_AndRefusesEncrypted()
        {
            byte[] adxV3 = BuildAdxStream(
                version: 3,
                channels: 2,
                sampleRate: 44100,
                totalSamples: 128,
                hasLoop: true,
                loopStart: 32,
                loopEnd: 96,
                encrypted: false);

            var decodedV3 = CriAdxDecoder.DecodeToWav(adxV3);
            Assert.True(decodedV3.Success, decodedV3.Diagnostic);
            Assert.True(decodedV3.SmplChunkWritten);
            Assert.True(AudioMetadataExporter.TryInspectWav(decodedV3.WavBytes, out var wavInfo));
            Assert.Equal(2, wavInfo.Channels);
            Assert.Equal(44100, wavInfo.SampleRate);
            Assert.Equal(16, wavInfo.BitsPerSample);
            Assert.Equal(128, wavInfo.SampleCount);
            Assert.True(wavInfo.HasSmplChunk);
            Assert.Equal(32u, wavInfo.LoopStartSample);
            Assert.Equal(96u, wavInfo.LoopEndSample);

            // Verify non-zero decoded PCM samples
            bool hasNonZeroSample = false;
            for (int i = 44; i + 1 < 44 + 128 * 2 * 2; i += 2)
            {
                if (BinaryPrimitives.ReadInt16LittleEndian(decodedV3.WavBytes.AsSpan(i, 2)) != 0)
                {
                    hasNonZeroSample = true;
                    break;
                }
            }
            Assert.True(hasNonZeroSample);

            byte[] adxV4 = BuildAdxStream(
                version: 4,
                channels: 1,
                sampleRate: 32000,
                totalSamples: 96,
                hasLoop: true,
                loopStart: 16,
                loopEnd: 80,
                encrypted: false);

            var decodedV4 = CriAdxDecoder.DecodeToWav(adxV4);
            Assert.True(decodedV4.Success, decodedV4.Diagnostic);
            Assert.True(AudioMetadataExporter.TryInspectWav(decodedV4.WavBytes, out var wavInfoV4));
            Assert.Equal(1, wavInfoV4.Channels);
            Assert.Equal(32000, wavInfoV4.SampleRate);
            Assert.True(wavInfoV4.HasSmplChunk);
            Assert.Equal(16u, wavInfoV4.LoopStartSample);
            Assert.Equal(80u, wavInfoV4.LoopEndSample);

            byte[] encryptedAdx = BuildAdxStream(
                version: 3,
                channels: 1,
                sampleRate: 44100,
                totalSamples: 64,
                hasLoop: false,
                loopStart: 0,
                loopEnd: 0,
                encrypted: true);

            var encryptedResult = CriAdxDecoder.DecodeToWav(encryptedAdx);
            Assert.False(encryptedResult.Success);
            Assert.NotNull(encryptedResult.Header);
            Assert.True(encryptedResult.Header!.IsEncrypted);
            Assert.Contains("encrypted", encryptedResult.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void HcaInspector_ExtractsMetadataLoopsAndEncryptionStatus()
        {
            byte[] plainHca = BuildHcaStream(
                channels: 2,
                sampleRate: 48000,
                frameCount: 10,
                hasLoop: true,
                loopStartFrame: 2,
                loopEndFrame: 8,
                cipherType: 0,
                maskedHeader: false,
                comment: "test_track");

            Assert.True(CriHcaInspector.TryInspect(plainHca, awbSubkey: 0, out var plainHeader, out string? diag));
            Assert.Null(diag);
            Assert.NotNull(plainHeader);
            Assert.Equal(2, plainHeader!.Channels);
            Assert.Equal(48000, plainHeader.SampleRate);
            Assert.Equal(10u, plainHeader.FrameCount);
            Assert.False(plainHeader.IsEncrypted);
            Assert.True(plainHeader.HasLoop);
            Assert.True(plainHeader.LoopEndSample > plainHeader.LoopStartSample);
            Assert.Equal("test_track", plainHeader.Comment);

            byte[] encryptedHca = BuildHcaStream(
                channels: 2,
                sampleRate: 44100,
                frameCount: 8,
                hasLoop: false,
                loopStartFrame: 0,
                loopEndFrame: 0,
                cipherType: 56,
                maskedHeader: true);

            Assert.True(CriHcaInspector.TryInspect(encryptedHca, awbSubkey: 0x0042, out var encHeader, out _));
            Assert.NotNull(encHeader);
            Assert.True(encHeader!.IsEncrypted);
            Assert.True(encHeader.HasMaskedHeader);
            Assert.True(encHeader.HasAwbSubkey);
            Assert.Equal((ushort)56, encHeader.CipherType);
            Assert.Equal(2, encHeader.Channels);
            Assert.Equal(44100, encHeader.SampleRate);
        }

        [Fact]
        public void CriwareAudioModule_EndToEndAcbWithEmbeddedAdxAndCompanionAwbHca()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_CriwareTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                byte[] embeddedAdx = BuildAdxStream(
                    version: 3,
                    channels: 2,
                    sampleRate: 44100,
                    totalSamples: 128,
                    hasLoop: true,
                    loopStart: 32,
                    loopEnd: 112,
                    encrypted: false);

                byte[] embeddedAwb = BuildAfs2Archive(
                    version: 2,
                    offsetFieldSize: 4,
                    idFieldSize: 2,
                    alignment: 32,
                    subkey: 0,
                    entries: new[] { (0u, embeddedAdx) });

                byte[] plainHca = BuildHcaStream(
                    channels: 2,
                    sampleRate: 48000,
                    frameCount: 12,
                    hasLoop: true,
                    loopStartFrame: 1,
                    loopEndFrame: 10,
                    cipherType: 0,
                    maskedHeader: false);

                byte[] encryptedHca = BuildHcaStream(
                    channels: 2,
                    sampleRate: 48000,
                    frameCount: 8,
                    hasLoop: false,
                    loopStartFrame: 0,
                    loopEndFrame: 0,
                    cipherType: 56,
                    maskedHeader: true);

                byte[] externalAwb = BuildAfs2Archive(
                    version: 2,
                    offsetFieldSize: 4,
                    idFieldSize: 2,
                    alignment: 32,
                    subkey: 0,
                    entries: new[] { (0u, plainHca), (1u, encryptedHca) });

                byte[] acbBytes = BuildAcbFixture("DemoBank", embeddedAwb);

                string acbPath = Path.Combine(tempDir, "DemoBank.acb");
                string awbPath = Path.Combine(tempDir, "DemoBank.awb");
                File.WriteAllBytes(acbPath, acbBytes);
                File.WriteAllBytes(awbPath, externalAwb);

                var module = new CriwareAudioModule();
                Assert.Equal("MIT", module.LicenseInfo.LicenseSpdx);
                Assert.True(module.LicenseInfo.Redistributable);
                Assert.False(module.LicenseInfo.RequiresExternalSdk);
                Assert.False(module.LicenseInfo.UsesNativeCode);

                // Detection checks
                var acbInput = ExternalDiscoveryInput.FromFile(acbPath, tempDir);
                var acbDetect = module.Detector.Detect(acbInput);
                Assert.True(acbDetect.IsMatch);
                Assert.Equal(CriwareAudioModule.AcbFormatId, acbDetect.FormatId);
                Assert.True(acbDetect.MatchedBySignature);
                Assert.True(acbDetect.MatchedByExtension);

                var awbInput = ExternalDiscoveryInput.FromFile(awbPath, tempDir);
                var awbDetect = module.Detector.Detect(awbInput);
                Assert.True(awbDetect.IsMatch);
                Assert.Equal(CriwareAudioModule.AwbFormatId, awbDetect.FormatId);
                Assert.True(awbDetect.MatchedBySignature);

                // Container inspection (ACB + embedded AWB + paired external AWB)
                var readResult = module.ContainerReader.ReadContainer(acbInput, ExternalResourceLimits.Default);
                Assert.True(readResult.Success, readResult.ErrorMessage);
                Assert.NotNull(readResult.Resource);
                var res = readResult.Resource!;

                Assert.Equal("DemoBank", res.DisplayName);
                Assert.Contains(awbPath, res.CompanionPaths);
                Assert.Equal(3, res.Events.Count);
                Assert.Equal(3, res.Streams.Count);
                Assert.True(res.IsEncrypted);

                var adxStream = res.Streams.Single(s => s.Name == "bgm_loop_adx");
                Assert.Equal("ADX", adxStream.Codec);
                Assert.Equal(2, adxStream.Channels);
                Assert.Equal(44100, adxStream.SampleRate);
                Assert.True(adxStream.IsLooping);
                Assert.Equal(32, adxStream.LoopStart);
                Assert.Equal(112, adxStream.LoopEnd);
                Assert.True(adxStream.IsDecodable);
                Assert.False(adxStream.IsEncrypted);

                var hcaStream = res.Streams.Single(s => s.Name == "sfx_stream_hca");
                Assert.Equal("HCA", hcaStream.Codec);
                Assert.Equal(2, hcaStream.Channels);
                Assert.Equal(48000, hcaStream.SampleRate);
                Assert.True(hcaStream.IsLooping);
                Assert.False(hcaStream.IsEncrypted);
                Assert.False(hcaStream.IsDecodable);

                var encHcaStream = res.Streams.Single(s => s.Name == "voice_protected_hca");
                Assert.Equal("HCA", encHcaStream.Codec);
                Assert.True(encHcaStream.IsEncrypted);
                Assert.Equal(ExternalProtectionStatus.Encrypted, encHcaStream.ProtectionStatus);
                Assert.False(encHcaStream.IsDecodable);

                // Decode ADX -> WAV with smpl loop chunk
                var decodeAdx = module.AudioDecoder.DecodeStream(acbInput, adxStream);
                Assert.True(decodeAdx.Success, decodeAdx.ErrorMessage);
                Assert.NotNull(decodeAdx.WavBytes);
                Assert.True(AudioMetadataExporter.TryInspectWav(decodeAdx.WavBytes!, out var decodedWav));
                Assert.True(decodedWav.HasSmplChunk);
                Assert.Equal(32u, decodedWav.LoopStartSample);
                Assert.Equal(112u, decodedWav.LoopEndSample);

                // Refuse encrypted HCA gracefully without bypassing protection
                var decodeEnc = module.AudioDecoder.DecodeStream(acbInput, encHcaStream);
                Assert.False(decodeEnc.Success);
                Assert.True(decodeEnc.IsProtectedOrEncrypted);
                Assert.NotEmpty(decodeEnc.Diagnostics);

                // Bounded preview
                var previewAdx = module.Previewer.CreatePreview(acbInput, adxStream, new ExternalPreviewOptions { MaxDurationSeconds = 0.002 });
                Assert.True(previewAdx.Success, previewAdx.ErrorMessage);
                Assert.NotNull(previewAdx.WavBytes);

                var previewEnc = module.Previewer.CreatePreview(acbInput, encHcaStream);
                Assert.False(previewEnc.Success);

                // Export: exports decodable ADX WAV + sidecar, skips protected/HCA streams cleanly
                string exportDir = Path.Combine(tempDir, "export");
                var exportResult = module.Exporter.Export(acbInput, res, exportDir);
                Assert.True(exportResult.Success, exportResult.ErrorMessage);
                Assert.NotNull(exportResult.MetadataSidecarPath);
                Assert.True(File.Exists(exportResult.MetadataSidecarPath!));

                var exportedAdx = exportResult.Streams.Single(e => e.StreamId == adxStream.Id);
                Assert.True(exportedAdx.Exported);
                Assert.NotNull(exportedAdx.OutputPath);
                Assert.True(File.Exists(exportedAdx.OutputPath!));
                Assert.True(AudioMetadataExporter.TryInspectWav(File.ReadAllBytes(exportedAdx.OutputPath!), out var exportedWavInfo));
                Assert.True(exportedWavInfo.HasSmplChunk);
                Assert.Equal(32u, exportedWavInfo.LoopStartSample);
                Assert.Equal(112u, exportedWavInfo.LoopEndSample);

                var skippedEnc = exportResult.Streams.Single(e => e.StreamId == encHcaStream.Id);
                Assert.False(skippedEnc.Exported);
                Assert.Contains("Protected", skippedEnc.SkippedReason, StringComparison.OrdinalIgnoreCase);

                using var sidecarDoc = JsonDocument.Parse(File.ReadAllText(exportResult.MetadataSidecarPath!));
                Assert.Equal("DemoBank", sidecarDoc.RootElement.GetProperty("resource").GetProperty("displayName").GetString());
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        // ---- Binary fixture builders ----

        private sealed record UtfColSpec(string Name, CriUtfColumnType Type, CriUtfColumnStorage Storage, object? ConstantValue);

        private static byte[] BuildAcbFixture(string bankName, byte[] embeddedAwb)
        {
            byte[] cueTable = BuildUtfTable(
                tableName: "CueTable",
                columns: new[]
                {
                    new UtfColSpec("CueId", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("ReferenceType", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, (byte)1),
                    new UtfColSpec("ReferenceIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("Length", CriUtfColumnType.Int32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                rows: new[]
                {
                    new Dictionary<string, object?> { ["CueId"] = 100u, ["ReferenceIndex"] = (ushort)0, ["Length"] = 3 },
                    new Dictionary<string, object?> { ["CueId"] = 101u, ["ReferenceIndex"] = (ushort)1, ["Length"] = 256 },
                    new Dictionary<string, object?> { ["CueId"] = 102u, ["ReferenceIndex"] = (ushort)2, ["Length"] = 170 }
                });

            byte[] cueNameTable = BuildUtfTable(
                tableName: "CueNameTable",
                columns: new[]
                {
                    new UtfColSpec("CueName", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("CueIndex", CriUtfColumnType.UInt16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                rows: new[]
                {
                    new Dictionary<string, object?> { ["CueName"] = "bgm_loop_adx", ["CueIndex"] = (ushort)0 },
                    new Dictionary<string, object?> { ["CueName"] = "sfx_stream_hca", ["CueIndex"] = (ushort)1 },
                    new Dictionary<string, object?> { ["CueName"] = "voice_protected_hca", ["CueIndex"] = (ushort)2 }
                });

            byte[] waveformTable = BuildUtfTable(
                tableName: "WaveformTable",
                columns: new[]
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
                rows: new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["MemoryAwbId"] = (ushort)0,
                        ["StreamAwbId"] = (ushort)0xFFFF,
                        ["EncodeType"] = (byte)0,
                        ["Streaming"] = (byte)0,
                        ["LoopFlag"] = (byte)1,
                        ["SamplingRate"] = 44100u,
                        ["NumSamples"] = 128u
                    },
                    new Dictionary<string, object?>
                    {
                        ["MemoryAwbId"] = (ushort)0xFFFF,
                        ["StreamAwbId"] = (ushort)0,
                        ["EncodeType"] = (byte)2,
                        ["Streaming"] = (byte)1,
                        ["LoopFlag"] = (byte)1,
                        ["SamplingRate"] = 48000u,
                        ["NumSamples"] = 12288u
                    },
                    new Dictionary<string, object?>
                    {
                        ["MemoryAwbId"] = (ushort)0xFFFF,
                        ["StreamAwbId"] = (ushort)1,
                        ["EncodeType"] = (byte)2,
                        ["Streaming"] = (byte)1,
                        ["LoopFlag"] = (byte)0,
                        ["SamplingRate"] = 48000u,
                        ["NumSamples"] = 8192u
                    }
                });

            return BuildUtfTable(
                tableName: "Header",
                columns: new[]
                {
                    new UtfColSpec("Name", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("Version", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.Constant, 0x01320000u),
                    new UtfColSpec("CueTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("CueNameTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("WaveformTable", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfColSpec("AwbFile", CriUtfColumnType.Data, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                rows: new[]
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
                if (stringOffsets.TryGetValue(s, out uint existing))
                {
                    return existing;
                }

                uint offset = (uint)stringPool.Position;
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                stringPool.Write(utf8, 0, utf8.Length);
                stringPool.WriteByte(0);
                stringOffsets[s] = offset;
                return offset;
            }

            (uint offset, uint size) InternData(byte[]? data)
            {
                if (data == null || data.Length == 0)
                {
                    return (0u, 0u);
                }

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
                byte flags = (byte)((byte)col.Storage | (byte)col.Type);
                schema.WriteByte(flags);
                if ((col.Storage & CriUtfColumnStorage.HasName) != 0)
                {
                    WriteU32BE(schema, InternString(col.Name));
                }

                if ((col.Storage & CriUtfColumnStorage.Constant) != 0)
                {
                    WriteUtfValue(schema, col.Type, col.ConstantValue, InternString, InternData);
                }

                if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    rowLength += GetUtfWireSize(col.Type);
                }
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
            WriteU32BE(output, tableSize);
            WriteU16BE(output, 1); // encoding version (UTF-8)
            WriteU16BE(output, rowsOffset);
            WriteU32BE(output, stringsOffset);
            WriteU32BE(output, dataOffset);
            WriteU32BE(output, tableNameOffset);
            WriteU16BE(output, (ushort)columns.Length);
            WriteU16BE(output, (ushort)rowLength);
            WriteU32BE(output, (uint)rows.Length);
            output.Write(schemaBytes);
            output.Write(rowsBytes);
            output.Write(strBytes);
            output.Write(dataBytes);
            return output.ToArray();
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
            result[0] = (byte)'A';
            result[1] = (byte)'F';
            result[2] = (byte)'S';
            result[3] = (byte)'2';
            result[4] = version;
            result[5] = offsetFieldSize;
            result[6] = idFieldSize;
            result[7] = 0;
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

        private static byte[] BuildAdxStream(
            byte version,
            byte channels,
            uint sampleRate,
            uint totalSamples,
            bool hasLoop,
            uint loopStart,
            uint loopEnd,
            bool encrypted)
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
            data[4] = 3; // standard ADX
            data[5] = blockSize;
            data[6] = 4; // 4-bit ADPCM
            data[7] = channels;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), totalSamples);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16, 2), 500); // highpass Hz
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
                    for (int i = 2; i < blockSize; i++)
                    {
                        data[cursor + i] = (byte)((i & 1) == 0 ? 0x2F : 0xE3);
                    }
                    cursor += blockSize;
                }
            }

            return data;
        }

        private static byte[] BuildHcaStream(
            byte channels,
            int sampleRate,
            uint frameCount,
            bool hasLoop,
            uint loopStartFrame,
            uint loopEndFrame,
            ushort cipherType,
            bool maskedHeader,
            string? comment = null)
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
            WriteU16BE(ms, 0x0200);
            WriteU16BE(ms, 0); // placeholder for headerSize

            // fmt chunk (16 bytes)
            WriteChunkId("fmt ");
            ms.WriteByte(channels);
            ms.WriteByte((byte)((sampleRate >> 16) & 0xFF));
            ms.WriteByte((byte)((sampleRate >> 8) & 0xFF));
            ms.WriteByte((byte)(sampleRate & 0xFF));
            WriteU32BE(ms, frameCount);
            WriteU16BE(ms, 128); // encoderDelay
            WriteU16BE(ms, 0);   // encoderPadding

            // comp chunk (16 bytes)
            WriteChunkId("comp");
            WriteU16BE(ms, 64); // frameSize
            ms.Write(new byte[10]);

            if (hasLoop)
            {
                WriteChunkId("loop");
                WriteU32BE(ms, loopStartFrame);
                WriteU32BE(ms, loopEndFrame);
                WriteU16BE(ms, 0);
                WriteU16BE(ms, 0);
            }

            WriteChunkId("ciph");
            WriteU16BE(ms, cipherType);

            if (!string.IsNullOrEmpty(comment))
            {
                byte[] commentBytes = Encoding.UTF8.GetBytes(comment);
                WriteChunkId("comm");
                ms.WriteByte((byte)commentBytes.Length);
                ms.Write(commentBytes);
            }

            WriteU16BE(ms, 0xBEEF); // CRC16 placeholder
            ushort headerSize = (ushort)ms.Position;

            // Dummy audio frame payload
            ms.Write(new byte[32]);

            byte[] bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6, 2), headerSize);
            return bytes;
        }

        private static int GetUtfWireSize(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
            CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
            CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
            CriUtfColumnType.UInt64 or CriUtfColumnType.Int64 or CriUtfColumnType.Double or CriUtfColumnType.Data => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        private static void WriteUtfValue(
            Stream s,
            CriUtfColumnType type,
            object? value,
            Func<string, uint> internString,
            Func<byte[]?, (uint offset, uint size)> internData)
        {
            switch (type)
            {
                case CriUtfColumnType.Byte:
                    s.WriteByte(value is byte b ? b : (byte)0);
                    break;
                case CriUtfColumnType.SByte:
                    s.WriteByte(value is sbyte sb ? unchecked((byte)sb) : (byte)0);
                    break;
                case CriUtfColumnType.UInt16:
                    WriteU16BE(s, value is ushort u16 ? u16 : (ushort)0);
                    break;
                case CriUtfColumnType.Int16:
                    WriteU16BE(s, value is short i16 ? unchecked((ushort)i16) : (ushort)0);
                    break;
                case CriUtfColumnType.UInt32:
                    WriteU32BE(s, value is uint u32 ? u32 : 0u);
                    break;
                case CriUtfColumnType.Int32:
                    WriteU32BE(s, value is int i32 ? unchecked((uint)i32) : 0u);
                    break;
                case CriUtfColumnType.UInt64:
                    WriteU64BE(s, value is ulong u64 ? u64 : 0ul);
                    break;
                case CriUtfColumnType.Int64:
                    WriteU64BE(s, value is long i64 ? unchecked((ulong)i64) : 0ul);
                    break;
                case CriUtfColumnType.Single:
                    Span<byte> f32 = stackalloc byte[4];
                    BinaryPrimitives.WriteSingleBigEndian(f32, value is float f ? f : 0f);
                    s.Write(f32);
                    break;
                case CriUtfColumnType.Double:
                    Span<byte> f64 = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(f64, value is double d ? d : 0d);
                    s.Write(f64);
                    break;
                case CriUtfColumnType.String:
                    WriteU32BE(s, internString(value as string ?? string.Empty));
                    break;
                case CriUtfColumnType.Data:
                    var (offset, size) = internData(value as byte[]);
                    WriteU32BE(s, offset);
                    WriteU32BE(s, size);
                    break;
            }
        }

        private static void WriteU16BE(Stream s, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteU32BE(Stream s, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteU64BE(Stream s, ulong value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(buf, value);
            s.Write(buf);
        }
    }
}
