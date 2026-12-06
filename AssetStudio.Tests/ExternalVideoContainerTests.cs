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
using AssetStudio.ExternalMiddleware.Video;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalVideoContainerTests
    {
        [Fact]
        public void RegistryCreateDefault_AutoDiscoversExternalVideoModule_WithHonestLicenseAndCapabilities()
        {
            var registry = ExternalMiddlewareRegistry.CreateDefault();
            var module = registry.GetModule(ExternalVideoModule.DefaultModuleId);

            Assert.NotNull(module);
            Assert.IsType<ExternalVideoModule>(module);
            Assert.Equal("MIT", module!.LicenseInfo.LicenseSpdx);
            Assert.True(module.LicenseInfo.Redistributable);
            Assert.False(module.LicenseInfo.RequiresExternalSdk);
            Assert.False(module.LicenseInfo.UsesNativeCode);
            Assert.True(module.Capabilities.HasFlag(ExternalModuleCapability.Detection));
            Assert.True(module.Capabilities.HasFlag(ExternalModuleCapability.ContainerInspection));
            Assert.True(module.Capabilities.HasFlag(ExternalModuleCapability.MetadataExport));
            Assert.Null(module.AudioDecoder);
            Assert.Null(module.Previewer);
            Assert.NotNull(module.Exporter);

            var matrixEntry = registry.GetCapabilityAndLicenseMatrix()
                .Single(e => e.ModuleId == ExternalVideoModule.DefaultModuleId);
            Assert.Contains(".usm", matrixEntry.SupportedExtensions);
            Assert.Contains(".mp4", matrixEntry.SupportedExtensions);
            Assert.Contains(".m4v", matrixEntry.SupportedExtensions);
            Assert.Contains(".mov", matrixEntry.SupportedExtensions);
            Assert.Contains(".webm", matrixEntry.SupportedExtensions);
            Assert.Contains(".mkv", matrixEntry.SupportedExtensions);
            Assert.Contains(".ogv", matrixEntry.SupportedExtensions);
        }

        [Fact]
        public void CriUsm_InspectAndDemux_ParsesUtfHeadersAndExtractsElementaryStreams()
        {
            byte[] videoChunk1 = { 0x00, 0x00, 0x01, 0xB3, 0x11, 0x22, 0x33, 0x44 };
            byte[] videoChunk2 = { 0x55, 0x66, 0x77, 0x88, 0x99 };
            byte[] audioChunk1 = { 0x80, 0x00, 0x00, 0x20, 0x03, 0x12, 0x04, 0x02, 0x00, 0x00, 0xBB, 0x80, 0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x03, 0x00 };
            byte[] subtitleChunk1 = Encoding.UTF8.GetBytes("Hello Sofdec Subtitle\n");

            byte[] usmBytes = BuildSampleUsm(
                videoChunk1,
                videoChunk2,
                audioChunk1,
                subtitleChunk1,
                encryptedFlag: false);

            using var ms = new MemoryStream(usmBytes, writable: false);
            var doc = CriUsmParser.Inspect(ms, "sample_cutscene.usm", ExternalResourceLimits.Default);

            Assert.False(doc.IsEncrypted);
            Assert.Equal(ExternalProtectionStatus.None, doc.ProtectionStatus);
            Assert.Equal(3, doc.Tracks.Count);
            Assert.Equal("sample_cutscene.usm", doc.Metadata["filename"]);

            var videoTrack = doc.Tracks.Single(t => t.Kind == VideoTrackKind.Video);
            Assert.Equal("video_00", videoTrack.TrackId);
            Assert.Equal("H.264/AVC", videoTrack.Codec);
            Assert.Equal(1280, videoTrack.Width);
            Assert.Equal(720, videoTrack.Height);
            Assert.Equal("1280", videoTrack.Metadata["matWidth"]);
            Assert.Equal("720", videoTrack.Metadata["matHeight"]);
            Assert.Equal(30.0, videoTrack.FrameRate, precision: 3);
            Assert.Equal(90, videoTrack.TotalFrames);
            Assert.Equal(3.0, videoTrack.DurationSeconds, precision: 3);
            Assert.Equal(videoChunk1.Length + videoChunk2.Length, videoTrack.PayloadSizeBytes);
            Assert.Equal(2, videoTrack.ChunkCount);

            var audioTrack = doc.Tracks.Single(t => t.Kind == VideoTrackKind.Audio);
            Assert.Equal("audio_00", audioTrack.TrackId);
            Assert.Equal("ADX", audioTrack.Codec);
            Assert.Equal(48000, audioTrack.SampleRate);
            Assert.Equal(2, audioTrack.Channels);
            Assert.Equal(audioChunk1.Length, audioTrack.PayloadSizeBytes);

            var subTrack = doc.Tracks.Single(t => t.Kind == VideoTrackKind.Subtitle);
            Assert.Equal("subtitle_00", subTrack.TrackId);
            Assert.Equal("en", subTrack.Language);
            Assert.Equal(subtitleChunk1.Length, subTrack.PayloadSizeBytes);

            string tempDir = CreateTempDirectory();
            try
            {
                var module = new ExternalVideoModule();
                Assert.True(module.StreamExtractor.CanExtractFormat(ExternalVideoModule.CriUsmFormatId));

                ms.Position = 0;
                var extractResult = module.StreamExtractor.ExtractStreams(
                    ms,
                    "sample_cutscene.usm",
                    tempDir,
                    new VideoStreamExtractionOptions { WriteMetadataSidecar = true });

                Assert.True(extractResult.Success);
                Assert.NotNull(extractResult.MetadataSidecarPath);
                Assert.True(File.Exists(extractResult.MetadataSidecarPath));
                Assert.Equal(3, extractResult.Tracks.Count);

                var extractedVideo = extractResult.Tracks.Single(t => t.TrackId == "video_00");
                Assert.True(extractedVideo.Extracted);
                Assert.NotNull(extractedVideo.OutputPath);
                Assert.Equal(videoChunk1.Concat(videoChunk2).ToArray(), File.ReadAllBytes(extractedVideo.OutputPath!));

                var extractedAudio = extractResult.Tracks.Single(t => t.TrackId == "audio_00");
                Assert.True(extractedAudio.Extracted);
                Assert.Equal(audioChunk1, File.ReadAllBytes(extractedAudio.OutputPath!));

                var extractedSub = extractResult.Tracks.Single(t => t.TrackId == "subtitle_00");
                Assert.True(extractedSub.Extracted);
                Assert.Equal(subtitleChunk1, File.ReadAllBytes(extractedSub.OutputPath!));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void CriUsm_EncryptedFlagAndObfuscatedHeader_AreDetectedAndNeverDecrypted()
        {
            byte[] usmBytes = BuildSampleUsm(
                new byte[] { 0xAA, 0xBB, 0xCC, 0xDD },
                Array.Empty<byte>(),
                new byte[] { 0xC8, 0xC3, 0xC1, 0x00, 0x01, 0x02, 0x03, 0x04 },
                Array.Empty<byte>(),
                encryptedFlag: true);

            using var ms = new MemoryStream(usmBytes, writable: false);
            var doc = CriUsmParser.Inspect(ms, "protected.usm", ExternalResourceLimits.Default);

            Assert.True(doc.IsEncrypted);
            Assert.Equal(ExternalProtectionStatus.Encrypted, doc.ProtectionStatus);
            Assert.All(doc.Tracks, t => Assert.True(t.IsEncrypted));

            string tempDir = CreateTempDirectory();
            try
            {
                ms.Position = 0;
                var extractResult = CriUsmParser.DemuxStreams(ms, "protected.usm", tempDir);
                Assert.True(extractResult.Success);
                Assert.All(extractResult.Tracks, t =>
                {
                    Assert.False(t.Extracted);
                    Assert.Null(t.OutputPath);
                    Assert.Contains("encrypted", t.SkippedReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                });
                Assert.Contains(extractResult.Diagnostics, d => d.Code == "VID_EXTRACT_PROTECTED");
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }

            // Also verify obfuscated non-@UTF header chunk detection
            using var obfStream = new MemoryStream();
            WriteUsmChunk(obfStream, "CRID", channel: 0, CriUsmDataType.Header, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 });
            obfStream.Position = 0;
            var obfDoc = CriUsmParser.Inspect(obfStream, "obfuscated.usm", ExternalResourceLimits.Default);
            Assert.True(obfDoc.IsEncrypted);
            Assert.Equal(ExternalProtectionStatus.Obfuscated, obfDoc.ProtectionStatus);
            Assert.Contains(obfDoc.Diagnostics, d => d.Code == "CRI_USM_OBFUSCATED_TABLE");
        }

        [Fact]
        public void StandardVideoInspector_IsoBmffMp4_ExtractsMovieDurationTracksCodecsAndDimensions()
        {
            byte[] mp4Bytes = BuildSampleMp4(width: 1920, height: 1080, timescale: 1000, durationTicks: 5000, frameCount: 150);

            Assert.True(StandardVideoInspector.IsIsoBmff(mp4Bytes));

            using var ms = new MemoryStream(mp4Bytes, writable: false);
            var meta = StandardVideoInspector.InspectIsoBmff(ms, "clip.mp4", ExternalResourceLimits.Default);

            Assert.Equal(ExternalVideoModule.IsoBmffMp4FormatId, meta.FormatId);
            Assert.False(meta.IsEncrypted);
            Assert.Equal(5.0, meta.DurationSeconds, precision: 3);
            Assert.Equal("isom", meta.Metadata["majorBrand"]);
            Assert.Equal(2, meta.Tracks.Count);

            var video = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Video);
            Assert.Equal("H.264 (avc1)", video.Codec);
            Assert.Equal(1920, video.Width);
            Assert.Equal(1080, video.Height);
            Assert.Equal(30.0, video.FrameRate, precision: 3);
            Assert.Equal("eng", video.Language);

            var audio = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Audio);
            Assert.Equal("AAC (mp4a)", audio.Codec);
            Assert.Equal(2, audio.Channels);
            Assert.Equal(48000, audio.SampleRate);
        }

        [Fact]
        public void StandardVideoInspector_EbmlWebm_ExtractsInfoAndTracks()
        {
            byte[] webmBytes = BuildSampleWebm(width: 1280, height: 720, durationMs: 4250.0, sampleRate: 48000.0, channels: 2);

            Assert.True(StandardVideoInspector.IsEbml(webmBytes));

            using var ms = new MemoryStream(webmBytes, writable: false);
            var meta = StandardVideoInspector.InspectEbml(ms, "clip.webm", ExternalResourceLimits.Default);

            Assert.Equal(ExternalVideoModule.WebmFormatId, meta.FormatId);
            Assert.False(meta.IsEncrypted);
            Assert.Equal(4.25, meta.DurationSeconds, precision: 3);
            Assert.Equal("webm", meta.Metadata["docType"]);
            Assert.Equal(2, meta.Tracks.Count);

            var video = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Video);
            Assert.Equal("V_VP9", video.Codec);
            Assert.Equal(1280, video.Width);
            Assert.Equal(720, video.Height);
            Assert.Equal(60.0, video.FrameRate, precision: 2);

            var audio = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Audio);
            Assert.Equal("A_OPUS", audio.Codec);
            Assert.Equal(48000, audio.SampleRate);
            Assert.Equal(2, audio.Channels);
        }

        [Fact]
        public void StandardVideoInspector_OggOgv_ExtractsTheoraVorbisAndGranuleDuration()
        {
            byte[] ogvBytes = BuildSampleOgv(
                width: 640,
                height: 360,
                fpsNum: 25,
                fpsDen: 1,
                kfgShift: 6,
                theoraFrames: 100,
                vorbisSampleRate: 44100,
                vorbisChannels: 2,
                vorbisSamples: 176400);

            Assert.True(StandardVideoInspector.IsOgg(ogvBytes));

            using var ms = new MemoryStream(ogvBytes, writable: false);
            var meta = StandardVideoInspector.InspectOgg(ms, "clip.ogv", ExternalResourceLimits.Default);

            Assert.Equal(ExternalVideoModule.OggVideoFormatId, meta.FormatId);
            Assert.Equal(4.0, meta.DurationSeconds, precision: 3);
            Assert.Equal(2, meta.Tracks.Count);

            var video = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Video);
            Assert.Equal("Theora", video.Codec);
            Assert.Equal(640, video.Width);
            Assert.Equal(360, video.Height);
            Assert.Equal(25.0, video.FrameRate, precision: 3);
            Assert.Equal(4.0, video.DurationSeconds, precision: 3);

            var audio = meta.Tracks.Single(t => t.Kind == VideoTrackKind.Audio);
            Assert.Equal("Vorbis", audio.Codec);
            Assert.Equal(44100, audio.SampleRate);
            Assert.Equal(2, audio.Channels);
            Assert.Equal(4.0, audio.DurationSeconds, precision: 3);
        }

        [Fact]
        public void ResourceLimits_AreEnforcedInO1_AcrossVideoParsers()
        {
            byte[] usmBytes = BuildSampleUsm(new byte[] { 1, 2, 3, 4 }, Array.Empty<byte>(), Array.Empty<byte>(), Array.Empty<byte>(), false);
            byte[] mp4Bytes = BuildSampleMp4(640, 480, 1000, 10000, 300);
            byte[] webmBytes = BuildSampleWebm(640, 480, 10000.0, 48000.0, 2);

            // 1. Container size limit
            var tinySizeLimit = new ExternalResourceLimits { MaxContainerSizeBytes = 16 };
            Assert.Throws<ExternalResourceLimitException>(() =>
            {
                using var ms = new MemoryStream(usmBytes);
                CriUsmParser.Inspect(ms, "too_big.usm", tinySizeLimit);
            });

            // 2. Entry/chunk count limit
            var tinyEntryLimit = new ExternalResourceLimits { MaxEntryCount = 2 };
            Assert.Throws<ExternalResourceLimitException>(() =>
            {
                using var ms = new MemoryStream(usmBytes);
                CriUsmParser.Inspect(ms, "many_chunks.usm", tinyEntryLimit);
            });

            // 3. Box nesting depth limit on ISO BMFF (moov -> trak -> mdia -> minf -> stbl = depth 5)
            var tinyDepthLimit = new ExternalResourceLimits { MaxNestingDepth = 2 };
            Assert.Throws<ExternalResourceLimitException>(() =>
            {
                using var ms = new MemoryStream(mp4Bytes);
                StandardVideoInspector.InspectIsoBmff(ms, "deep.mp4", tinyDepthLimit);
            });

            // 4. Duration limit on EBML
            var tinyDurationLimit = new ExternalResourceLimits { MaxMediaDurationSeconds = 5.0 };
            Assert.Throws<ExternalResourceLimitException>(() =>
            {
                using var ms = new MemoryStream(webmBytes);
                StandardVideoInspector.InspectEbml(ms, "long.webm", tinyDurationLimit);
            });
        }

        [Fact]
        public void RegistryInspectAndExport_ProducesDeterministicJsonAndExplicitNoDecoderDiagnostics()
        {
            string tempDir = CreateTempDirectory();
            try
            {
                string mp4Path = Path.Combine(tempDir, "cutscene.mp4");
                File.WriteAllBytes(mp4Path, BuildSampleMp4(1280, 720, 1000, 2000, 60));

                var registry = ExternalMiddlewareRegistry.CreateDefault();
                var inspectResult = registry.InspectFile(mp4Path);

                Assert.True(inspectResult.Success);
                Assert.NotNull(inspectResult.Resource);
                Assert.Equal(ExternalVideoModule.DefaultModuleId, inspectResult.Resource!.ModuleId);
                Assert.Equal(ExternalVideoModule.IsoBmffMp4FormatId, inspectResult.Resource.FormatId);
                Assert.Contains(inspectResult.Diagnostics, d => d.Code == "VID_NO_MANAGED_DECODER");
                Assert.All(inspectResult.Resource.Streams, s => Assert.False(s.IsDecodable));

                // Verify NoManagedVideoDecoder contract explicitly
                var videoModule = (ExternalVideoModule)registry.GetModule(ExternalVideoModule.DefaultModuleId)!;
                var cap = videoModule.VideoDecoder.GetDecodeCapability("H.264 (avc1)", isEncrypted: false);
                Assert.False(cap.CanDecode);
                Assert.False(cap.UsesNativeCode);

                var decodeAttempt = videoModule.VideoDecoder.DecodeTrack(
                    ExternalDiscoveryInput.FromFile(mp4Path),
                    new VideoTrackDescriptor { TrackId = "track_1", Codec = "H.264 (avc1)", Kind = VideoTrackKind.Video });
                Assert.False(decodeAttempt.Success);
                Assert.True(decodeAttempt.NoManagedDecoderAvailable);
                Assert.False(decodeAttempt.IsProtectedOrEncrypted);

                // Deterministic JSON metadata export across two independent runs
                string out1 = Path.Combine(tempDir, "export1");
                string out2 = Path.Combine(tempDir, "export2");
                var export1 = registry.ExportResource(inspectResult.Resource, out1);
                var export2 = registry.ExportResource(inspectResult.Resource, out2);

                Assert.True(export1.Success);
                Assert.True(export2.Success);
                Assert.NotNull(export1.MetadataSidecarPath);
                Assert.NotNull(export2.MetadataSidecarPath);

                string json1 = File.ReadAllText(export1.MetadataSidecarPath!);
                string json2 = File.ReadAllText(export2.MetadataSidecarPath!);
                Assert.Equal(json1, json2);
                Assert.DoesNotContain("\r", json1);

                using var parsed = JsonDocument.Parse(json1);
                Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(
                    ExternalVideoModule.IsoBmffMp4FormatId,
                    parsed.RootElement.GetProperty("resource").GetProperty("formatId").GetString());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =====================================================================
        // Binary Fixture Builders
        // =====================================================================

        private static byte[] BuildSampleUsm(
            byte[] videoChunk1,
            byte[] videoChunk2,
            byte[] audioChunk1,
            byte[] subtitleChunk1,
            bool encryptedFlag)
        {
            using var ms = new MemoryStream();

            // 1. CRID @UTF header table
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

            // 2. @SFV @UTF header table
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

            // 3. @SFA @UTF header table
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

            // 4. @SBT @UTF header table
            byte[] sbtUtf = BuildUtfTable("SUBTITLE_HDRINFO", new[]
            {
                new Dictionary<string, (CriUtfColumnType, object)>
                {
                    ["language"] = (CriUtfColumnType.String, "en")
                }
            });
            WriteUsmChunk(ms, "@SBT", 0, CriUsmDataType.Header, sbtUtf);

            // 5. Elementary stream data chunks
            if (videoChunk1.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk1, padding: 3);
            if (audioChunk1.Length > 0) WriteUsmChunk(ms, "@SFA", 0, CriUsmDataType.StreamData, audioChunk1, padding: 2);
            if (videoChunk2.Length > 0) WriteUsmChunk(ms, "@SFV", 0, CriUsmDataType.StreamData, videoChunk2);
            if (subtitleChunk1.Length > 0) WriteUsmChunk(ms, "@SBT", 0, CriUsmDataType.StreamData, subtitleChunk1);

            // 6. Section end markers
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
                            throw new NotSupportedException($"Test fixture builder does not support {type}.");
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
            WriteBE16(payload, 0); // encodingVersion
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

            // mvhd v0
            byte[] mvhdPayload = new byte[96];
            BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(12, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(16, 4), durationTicks);
            byte[] mvhd = WrapIsoBox("mvhd", mvhdPayload);

            // Video track
            byte[] videoTkhdPayload = new byte[84];
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(12, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(20, 4), durationTicks);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(76, 4), (uint)width << 16);
            BinaryPrimitives.WriteUInt32BigEndian(videoTkhdPayload.AsSpan(80, 4), (uint)height << 16);
            byte[] videoTkhd = WrapIsoBox("tkhd", videoTkhdPayload);

            byte[] videoMdhdPayload = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(videoMdhdPayload.AsSpan(12, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(videoMdhdPayload.AsSpan(16, 4), durationTicks);
            // "eng" = (5 << 10) | (14 << 5) | 7
            ushort engLang = (ushort)((('e' - 0x60) << 10) | (('n' - 0x60) << 5) | ('g' - 0x60));
            BinaryPrimitives.WriteUInt16BigEndian(videoMdhdPayload.AsSpan(20, 2), engLang);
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

            // Audio track
            byte[] audioTkhdPayload = new byte[84];
            BinaryPrimitives.WriteUInt32BigEndian(audioTkhdPayload.AsSpan(12, 4), 2u);
            BinaryPrimitives.WriteUInt32BigEndian(audioTkhdPayload.AsSpan(20, 4), durationTicks);
            byte[] audioTkhd = WrapIsoBox("tkhd", audioTkhdPayload);

            byte[] audioMdhdPayload = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(audioMdhdPayload.AsSpan(12, 4), 48000u);
            BinaryPrimitives.WriteUInt32BigEndian(audioMdhdPayload.AsSpan(16, 4), 48000u * (durationTicks / timescale));
            byte[] audioMdhd = WrapIsoBox("mdhd", audioMdhdPayload);

            byte[] audioHdlrPayload = Concat(new byte[8], Encoding.ASCII.GetBytes("soun"), new byte[12], Encoding.ASCII.GetBytes("SoundHandler\0"));
            byte[] audioHdlr = WrapIsoBox("hdlr", audioHdlrPayload);

            byte[] mp4aEntryPayload = new byte[28];
            BinaryPrimitives.WriteUInt16BigEndian(mp4aEntryPayload.AsSpan(16, 2), 2);
            BinaryPrimitives.WriteUInt16BigEndian(mp4aEntryPayload.AsSpan(18, 2), 16);
            BinaryPrimitives.WriteUInt32BigEndian(mp4aEntryPayload.AsSpan(24, 4), 48000u << 16);
            byte[] mp4aEntry = WrapIsoBox("mp4a", mp4aEntryPayload);
            byte[] audioStsd = WrapIsoBox("stsd", Concat(new byte[4], BE32(1), mp4aEntry));
            byte[] audioTrak = WrapIsoBox("trak", Concat(
                audioTkhd,
                WrapIsoBox("mdia", Concat(
                    audioMdhd,
                    audioHdlr,
                    WrapIsoBox("minf", WrapIsoBox("stbl", audioStsd))))));

            byte[] moov = WrapIsoBox("moov", Concat(mvhd, videoTrak, audioTrak));
            return Concat(ftyp, moov);
        }

        private static byte[] BuildSampleWebm(int width, int height, double durationMs, double sampleRate, int channels)
        {
            byte[] ebmlHeader = WrapEbml(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 },
                WrapEbml(new byte[] { 0x42, 0x82 }, Encoding.ASCII.GetBytes("webm")));

            byte[] durBytes = new byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(durBytes, durationMs);
            byte[] info = WrapEbml(new byte[] { 0x15, 0x49, 0xA9, 0x66 }, Concat(
                WrapEbml(new byte[] { 0x2A, 0xD7, 0xB1 }, new byte[] { 0x0F, 0x42, 0x40 }), // 1,000,000 ns
                WrapEbml(new byte[] { 0x44, 0x89 }, durBytes)));

            byte[] videoSettings = WrapEbml(new byte[] { 0xE0 }, Concat(
                WrapEbml(new byte[] { 0xB0 }, BE16((ushort)width)),
                WrapEbml(new byte[] { 0xBA }, BE16((ushort)height))));

            byte[] defaultDur = BE32(16_666_667u); // ~60 fps in ns
            byte[] videoTrack = WrapEbml(new byte[] { 0xAE }, Concat(
                WrapEbml(new byte[] { 0xD7 }, new byte[] { 1 }),
                WrapEbml(new byte[] { 0x83 }, new byte[] { 1 }),
                WrapEbml(new byte[] { 0x86 }, Encoding.ASCII.GetBytes("V_VP9")),
                WrapEbml(new byte[] { 0x23, 0xE3, 0x83 }, defaultDur),
                videoSettings));

            byte[] srBytes = new byte[4];
            BinaryPrimitives.WriteSingleBigEndian(srBytes, (float)sampleRate);
            byte[] audioSettings = WrapEbml(new byte[] { 0xE1 }, Concat(
                WrapEbml(new byte[] { 0xB5 }, srBytes),
                WrapEbml(new byte[] { 0x9F }, new byte[] { (byte)channels })));

            byte[] audioTrack = WrapEbml(new byte[] { 0xAE }, Concat(
                WrapEbml(new byte[] { 0xD7 }, new byte[] { 2 }),
                WrapEbml(new byte[] { 0x83 }, new byte[] { 2 }),
                WrapEbml(new byte[] { 0x86 }, Encoding.ASCII.GetBytes("A_OPUS")),
                audioSettings));

            byte[] tracks = WrapEbml(new byte[] { 0x16, 0x54, 0xAE, 0x6B }, Concat(videoTrack, audioTrack));
            byte[] segment = WrapEbml(new byte[] { 0x18, 0x53, 0x80, 0x67 }, Concat(info, tracks));
            return Concat(ebmlHeader, segment);
        }

        private static byte[] BuildSampleOgv(
            int width,
            int height,
            uint fpsNum,
            uint fpsDen,
            int kfgShift,
            long theoraFrames,
            uint vorbisSampleRate,
            byte vorbisChannels,
            long vorbisSamples)
        {
            // Theora BOS packet (42 bytes)
            byte[] theoraBos = new byte[42];
            theoraBos[0] = 0x80;
            Encoding.ASCII.GetBytes("theora", 0, 6, theoraBos, 1);
            BinaryPrimitives.WriteUInt16BigEndian(theoraBos.AsSpan(10, 2), (ushort)((width + 15) / 16));
            BinaryPrimitives.WriteUInt16BigEndian(theoraBos.AsSpan(12, 2), (ushort)((height + 15) / 16));
            theoraBos[14] = (byte)((width >> 16) & 0xFF);
            theoraBos[15] = (byte)((width >> 8) & 0xFF);
            theoraBos[16] = (byte)(width & 0xFF);
            theoraBos[17] = (byte)((height >> 16) & 0xFF);
            theoraBos[18] = (byte)((height >> 8) & 0xFF);
            theoraBos[19] = (byte)(height & 0xFF);
            BinaryPrimitives.WriteUInt32BigEndian(theoraBos.AsSpan(22, 4), fpsNum);
            BinaryPrimitives.WriteUInt32BigEndian(theoraBos.AsSpan(26, 4), fpsDen);
            theoraBos[40] = (byte)((kfgShift >> 3) & 0x03);
            theoraBos[41] = (byte)((kfgShift & 0x07) << 5);

            // Vorbis BOS packet (30 bytes)
            byte[] vorbisBos = new byte[30];
            vorbisBos[0] = 0x01;
            Encoding.ASCII.GetBytes("vorbis", 0, 6, vorbisBos, 1);
            vorbisBos[11] = vorbisChannels;
            BinaryPrimitives.WriteUInt32LittleEndian(vorbisBos.AsSpan(12, 4), vorbisSampleRate);

            long theoraGranule = theoraFrames << kfgShift;

            return Concat(
                WrapOggPage(headerType: 0x02, granule: 0, serial: 0x11111111, seq: 0, payload: theoraBos),
                WrapOggPage(headerType: 0x02, granule: 0, serial: 0x22222222, seq: 0, payload: vorbisBos),
                WrapOggPage(headerType: 0x04, granule: theoraGranule, serial: 0x11111111, seq: 1, payload: new byte[] { 0x01, 0x02 }),
                WrapOggPage(headerType: 0x04, granule: vorbisSamples, serial: 0x22222222, seq: 1, payload: new byte[] { 0x03, 0x04 }));
        }

        private static byte[] WrapOggPage(byte headerType, long granule, uint serial, uint seq, byte[] payload)
        {
            byte[] page = new byte[27 + 1 + payload.Length];
            Encoding.ASCII.GetBytes("OggS", 0, 4, page, 0);
            page[4] = 0;
            page[5] = headerType;
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6, 8), granule);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14, 4), serial);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18, 4), seq);
            page[26] = 1;
            page[27] = (byte)payload.Length;
            Buffer.BlockCopy(payload, 0, page, 28, payload.Length);
            return page;
        }

        private static byte[] WrapIsoBox(string fourCc, byte[] payload)
        {
            byte[] box = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
            Encoding.ASCII.GetBytes(fourCc, 0, 4, box, 4);
            Buffer.BlockCopy(payload, 0, box, 8, payload.Length);
            return box;
        }

        private static byte[] WrapEbml(byte[] idBytes, byte[] payload)
        {
            byte[] sizeVint = EncodeEbmlSize(payload.Length);
            return Concat(idBytes, sizeVint, payload);
        }

        private static byte[] EncodeEbmlSize(int size)
        {
            if (size < 0x7F)
            {
                return new[] { (byte)(0x80 | size) };
            }

            if (size < 0x3FFF)
            {
                return new[] { (byte)(0x40 | (size >> 8)), (byte)(size & 0xFF) };
            }

            return new[]
            {
                (byte)(0x20 | ((size >> 16) & 0x1F)),
                (byte)((size >> 8) & 0xFF),
                (byte)(size & 0xFF)
            };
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
            int len = arrays.Sum(a => a.Length);
            byte[] result = new byte[len];
            int offset = 0;
            foreach (var a in arrays)
            {
                Buffer.BlockCopy(a, 0, result, offset, a.Length);
                offset += a.Length;
            }

            return result;
        }

        private static string CreateTempDirectory()
        {
            string dir = Path.Combine(Path.GetTempPath(), "as_ext_vid_" + Guid.NewGuid().ToString("N"));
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
                // Best-effort cleanup
            }
        }
    }
}
