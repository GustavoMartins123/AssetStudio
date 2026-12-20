#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class WwisePackageAndAuxiliaryTests
    {
        // Strictly synthetic dummy constants for unit testing seeded-XOR and XXTEA code paths.
        private const uint SyntheticFnvMultiplier = 0x05A7C31Du;
        private const uint SyntheticFnvXor = 0x2468ACE1u;
        private const string SyntheticCustomMagicAscii = "ZPCK";
        private const string SyntheticCustomMagicHex = "5A50434B";
        private const string SyntheticXxteaKeyUtf8 = "TestKey_01234567";
        private const string SyntheticXxteaKeyHex = "hex:00112233445566778899AABBCCDDEEFF";

        [Fact]
        public void WwisePackage_PlaintextAkpk_LittleEndian_ParsesListsDecodesAndExportsFromFileAndStream()
        {
            byte[] embeddedWem = BuildSyntheticPcm16Wem(sampleRate: 24000, channels: 1, frames: 960, loopStart: 120, loopEnd: 720);
            byte[] bankBytes = BuildSyntheticWwiseBank(bankId: 4001u, bankName: "AmbientBank", embeddedMediaId: 1001u, embeddedWem: embeddedWem);
            byte[] streamedWem = BuildSyntheticWwiseImaWem(sampleRate: 22050, channels: 1, numBlocks: 6);
            byte[] externalWem = BuildSyntheticPcm16Wem(sampleRate: 16000, channels: 2, frames: 480, loopStart: null, loopEnd: null);

            const ulong externalId64 = 0x0000_0002_0000_7777UL;
            byte[] pckBytes = BuildSyntheticAkpkPackage(
                isBigEndian: false,
                utf8Languages: false,
                languages: new[] { (0u, "SFX"), (1u, "English(US)") },
                banks: new[] { (4001u, 0u, bankBytes) },
                sounds: new[] { (2002u, 1u, streamedWem) },
                externals: new[] { (externalId64, 1u, externalWem) },
                useAltSoundStride: false);

            var module = new WwiseAudioModule();
            Assert.Contains(".pck", module.SupportedExtensions);

            // Signature + extension detection
            var detection = module.Detector!.Detect(new ExternalDiscoveryInput
            {
                FilePath = Path.Combine("Audio", "init_test.pck"),
                Extension = ".pck",
                FileSizeBytes = pckBytes.Length,
                HeaderSignatureBytes = pckBytes.AsMemory(0, Math.Min(64, pckBytes.Length))
            });
            Assert.True(detection.IsMatch);
            Assert.Equal(WwiseAudioModule.PckFormatId, detection.FormatId);
            Assert.Equal(ExternalResourceKind.AudioArchive, detection.Kind);
            Assert.True(detection.MatchedBySignature);
            Assert.True(detection.MatchedByExtension);
            Assert.Equal(1.0, detection.Confidence, 3);

            // Signature-only detection
            var sigOnly = module.Detector.Detect(new ExternalDiscoveryInput
            {
                FilePath = "archive_blob.bin",
                Extension = ".bin",
                HeaderSignatureBytes = pckBytes.AsMemory(0, 16)
            });
            Assert.True(sigOnly.IsMatch);
            Assert.Equal(WwiseAudioModule.PckFormatId, sigOnly.FormatId);
            Assert.True(sigOnly.MatchedBySignature);
            Assert.False(sigOnly.MatchedByExtension);

            // Direct streaming inspection from MemoryStream (no physical file)
            using (var ms = new MemoryStream(pckBytes, writable: false))
            {
                var parsed = WwisePackageReader.Parse(ms);
                Assert.True(parsed.IsValid);
                Assert.False(parsed.IsBigEndian);
                Assert.False(parsed.IsObfuscated);
                Assert.Equal(2, parsed.Languages.Count);
                Assert.Equal("SFX", parsed.Languages[0u]);
                Assert.Equal("English(US)", parsed.Languages[1u]);
                Assert.Equal(3, parsed.Entries.Count);
                Assert.Contains(parsed.Entries, e => e.Kind == WwisePackageEntryKind.SoundBank && e.Id == 4001u);
                Assert.Contains(parsed.Entries, e => e.Kind == WwisePackageEntryKind.StreamedWem && e.Id == 2002u);
                Assert.Contains(parsed.Entries, e => e.Kind == WwisePackageEntryKind.ExternalSource && e.Id == externalId64 && e.Is64BitId);

                var streamRead = module.ReadContainer(ms, "Virtual/Audio/init_test.pck");
                Assert.True(streamRead.Success);
                Assert.NotNull(streamRead.Resource);
                Assert.Equal(3, streamRead.Resource!.Streams.Count);
                Assert.Single(streamRead.Resource.Events);

                foreach (var streamDesc in streamRead.Resource.Streams)
                {
                    Assert.True(streamDesc.IsDecodable);
                    var decoded = module.DecodeStream(ms, "Virtual/Audio/init_test.pck", streamDesc);
                    Assert.True(decoded.Success, decoded.ErrorMessage);
                    Assert.NotNull(decoded.WavBytes);
                    Assert.True(AudioMetadataExporter.TryInspectWav(decoded.WavBytes!, out var wavInfo));
                    Assert.True(wavInfo.SampleRate > 0);
                    Assert.True(wavInfo.Channels > 0);
                }

                string streamExportDir = CreateTempDir();
                try
                {
                    var streamExport = module.ExportFromStream(
                        ms,
                        "Virtual/Audio/init_test.pck",
                        streamRead.Resource,
                        streamExportDir,
                        new ExternalExportOptions { WriteMetadataSidecar = true });
                    Assert.True(streamExport.Success, streamExport.ErrorMessage);
                    Assert.Equal(3, streamExport.Streams.Count(s => s.Exported));
                    Assert.NotNull(streamExport.MetadataSidecarPath);
                    Assert.True(File.Exists(streamExport.MetadataSidecarPath!));
                    foreach (var exp in streamExport.Streams)
                    {
                        Assert.True(exp.Exported);
                        Assert.True(File.Exists(exp.OutputPath!));
                    }
                }
                finally
                {
                    TryDeleteDir(streamExportDir);
                }
            }

            // Physical file read, preview, and export
            string tempDir = CreateTempDir();
            try
            {
                string pckPath = Path.Combine(tempDir, "init_test.pck");
                File.WriteAllBytes(pckPath, pckBytes);

                var input = ExternalDiscoveryInput.FromFile(pckPath, tempDir);
                var readResult = module.ContainerReader!.ReadContainer(input, ExternalResourceLimits.Default);
                Assert.True(readResult.Success, readResult.ErrorMessage);
                Assert.NotNull(readResult.Resource);
                Assert.Equal(3, readResult.Resource!.Streams.Count);

                var preview = module.Previewer!.CreatePreview(input, readResult.Resource.Streams[0]);
                Assert.True(preview.Success, preview.ErrorMessage);
                Assert.NotNull(preview.WavBytes);
                Assert.True(preview.WavBytes!.Length > 44);

                string outDir = Path.Combine(tempDir, "out");
                var export = module.Exporter!.Export(input, readResult.Resource, outDir);
                Assert.True(export.Success, export.ErrorMessage);
                Assert.Equal(3, export.Streams.Count(s => s.Exported));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void WwisePackage_PlaintextAkpk_BigEndianAndUtf8Languages_ParsesAndDecodes()
        {
            byte[] streamedWem = BuildSyntheticPcm16Wem(sampleRate: 32000, channels: 1, frames: 320, loopStart: null, loopEnd: null);
            byte[] pckBytes = BuildSyntheticAkpkPackage(
                isBigEndian: true,
                utf8Languages: true,
                languages: new[] { (7u, "Japanese") },
                banks: Array.Empty<(uint, uint, byte[])>(),
                sounds: new[] { (9090u, 7u, streamedWem) },
                externals: Array.Empty<(ulong, uint, byte[])>(),
                useAltSoundStride: true);

            using var ms = new MemoryStream(pckBytes, writable: false);
            var parsed = WwisePackageReader.Parse(ms);
            Assert.True(parsed.IsValid);
            Assert.True(parsed.IsBigEndian);
            Assert.Equal("Japanese", parsed.Languages[7u]);
            var entry = Assert.Single(parsed.Entries);
            Assert.Equal(WwisePackageEntryKind.StreamedWem, entry.Kind);
            Assert.Equal(9090UL, entry.Id);
            Assert.Equal("Japanese", entry.LanguageName);

            var module = new WwiseAudioModule();
            var read = module.ReadContainer(ms, "voice_jp.pck");
            Assert.True(read.Success, read.ErrorMessage);
            var desc = Assert.Single(read.Resource!.Streams);
            var decoded = module.DecodeStream(ms, "voice_jp.pck", desc);
            Assert.True(decoded.Success, decoded.ErrorMessage);
            Assert.Equal(32000, decoded.SampleRate);
            Assert.Equal(1, decoded.Channels);
        }

        [Fact]
        public void WwisePackage_ObfuscatedSeededFnvXor_FailsClosedWithoutProfile_AndStreamsWithExternalProfile()
        {
            byte[] bankWem = BuildSyntheticPcm16Wem(sampleRate: 44100, channels: 1, frames: 640, loopStart: 64, loopEnd: 512);
            byte[] bankBytes = BuildSyntheticWwiseBank(bankId: 777u, bankName: "SynthBank", embeddedMediaId: 555u, embeddedWem: bankWem);
            byte[] streamedWem = BuildSyntheticPcm16Wem(sampleRate: 22050, channels: 2, frames: 400, loopStart: null, loopEnd: null);

            byte[] plainPck = BuildSyntheticAkpkPackage(
                isBigEndian: false,
                utf8Languages: true,
                languages: new[] { (0u, "SFX") },
                banks: new[] { (777u, 0u, bankBytes) },
                sounds: new[] { (888u, 0u, streamedWem) },
                externals: Array.Empty<(ulong, uint, byte[])>(),
                useAltSoundStride: false);

            byte[] obfPck = ObfuscateSyntheticAkpkPackage(
                plainPck,
                SyntheticCustomMagicAscii,
                SyntheticFnvMultiplier,
                SyntheticFnvXor);

            // 1. Without any key profile: fails closed cleanly
            using (var ms = new MemoryStream(obfPck, writable: false))
            {
                var noKey = WwisePackageReader.Parse(ms);
                Assert.False(noKey.IsValid);
                Assert.True(noKey.IsProtectedOrEncrypted);

                var modNoKey = new WwiseAudioModule();
                var readNoKey = modNoKey.ReadContainer(ms, "Audio/obf_test.pck");
                Assert.False(readNoKey.Success);
            }

            // 2. Wrong multiplier/xor constants: fails closed cleanly
            var wrongProfiles = ExternalMiddlewareKeyProfileSet.Empty.WithSeededFnvXorProfile(
                new SeededFnvXorProfile
                {
                    Name = "wrong",
                    Pattern = "*.pck",
                    Multiplier = SyntheticFnvMultiplier ^ 0x1111u,
                    XorConstant = SyntheticFnvXor ^ 0x2222u,
                    MagicHex = SyntheticCustomMagicHex
                });
            using (var ms = new MemoryStream(obfPck, writable: false))
            {
                var wrongRes = WwisePackageReader.Parse(ms, pathOrName: "Audio/obf_test.pck", keyProfiles: wrongProfiles);
                Assert.False(wrongRes.IsValid);
                Assert.True(wrongRes.IsProtectedOrEncrypted);
            }

            // 3. Correct external profile round-tripped through JSON config
            var originalProfiles = ExternalMiddlewareKeyProfileSet.Empty.WithSeededFnvXorProfile(
                new SeededFnvXorProfile
                {
                    Name = "synthetic-pck-xor",
                    Pattern = "*.pck",
                    Multiplier = SyntheticFnvMultiplier,
                    XorConstant = SyntheticFnvXor,
                    MagicHex = SyntheticCustomMagicHex
                });

            string json = originalProfiles.ToJson();
            Assert.True(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(json, out var reloadedProfiles, out string? loadErr), loadErr);
            Assert.NotNull(reloadedProfiles);
            Assert.Single(reloadedProfiles!.SeededFnvXorProfiles);
            Assert.Equal(SyntheticFnvMultiplier, reloadedProfiles.SeededFnvXorProfiles[0].Multiplier);
            Assert.Equal(SyntheticFnvXor, reloadedProfiles.SeededFnvXorProfiles[0].XorConstant);

            var module = new WwiseAudioModule { KeyProfiles = reloadedProfiles };

            // Detection by configured custom magic (even with non-.pck extension)
            var magicDetect = module.Detector!.Detect(new ExternalDiscoveryInput
            {
                FilePath = "custom_audio.pck",
                Extension = ".bin",
                HeaderSignatureBytes = obfPck.AsMemory(0, 16)
            });
            Assert.True(magicDetect.IsMatch);
            Assert.Equal(WwiseAudioModule.PckFormatId, magicDetect.FormatId);
            Assert.True(magicDetect.MatchedBySignature);

            using (var ms = new MemoryStream(obfPck, writable: false))
            {
                var parsed = WwisePackageReader.Parse(ms, pathOrName: "Audio/obf_test.pck", keyProfiles: reloadedProfiles);
                Assert.True(parsed.IsValid);
                Assert.True(parsed.IsObfuscated);
                Assert.Equal("synthetic-pck-xor", parsed.AppliedProfile?.Name);
                Assert.Equal(2, parsed.Entries.Count);

                // Verify SeededFnvXorStream random-access seeking at unaligned offsets
                var bankEntry = parsed.Entries.Single(e => e.Kind == WwisePackageEntryKind.SoundBank);
                using (Stream decryptedBank = WwisePackageReader.OpenEntryStream(ms, bankEntry, parsed.AppliedProfile, leavePackageOpen: true))
                {
                    byte[] seqRead = new byte[bankBytes.Length];
                    int total = 0;
                    while (total < seqRead.Length)
                    {
                        int n = decryptedBank.Read(seqRead, total, Math.Min(13, seqRead.Length - total));
                        if (n <= 0) break;
                        total += n;
                    }
                    Assert.Equal(bankBytes, seqRead);

                    // Unaligned random seeks
                    int[] probeOffsets = { 1, 3, 5, 7, 17, bankBytes.Length - 9, 0 };
                    byte[] slice = new byte[9];
                    foreach (int off in probeOffsets)
                    {
                        decryptedBank.Position = off;
                        int got = decryptedBank.Read(slice, 0, slice.Length);
                        Assert.Equal(slice.Length, got);
                        Assert.Equal(bankBytes.AsSpan(off, slice.Length).ToArray(), slice);
                    }
                }

                // Full module read + decode + export directly from stream
                var readRes = module.ReadContainer(ms, "Audio/obf_test.pck", keyProfiles: reloadedProfiles);
                Assert.True(readRes.Success, readRes.ErrorMessage);
                Assert.Equal(2, readRes.Resource!.Streams.Count);

                var bankStreamDesc = readRes.Resource.Streams.Single(s => s.Metadata["sourceKind"] == "pck-bnk-wem");
                var wemStreamDesc = readRes.Resource.Streams.Single(s => s.Metadata["sourceKind"] == "pck-wem");

                var bankDecoded = module.DecodeStream(ms, "Audio/obf_test.pck", bankStreamDesc);
                Assert.True(bankDecoded.Success, bankDecoded.ErrorMessage);
                Assert.Equal(44100, bankDecoded.SampleRate);
                Assert.Equal(1, bankDecoded.Channels);

                var wemDecoded = module.DecodeStream(ms, "Audio/obf_test.pck", wemStreamDesc);
                Assert.True(wemDecoded.Success, wemDecoded.ErrorMessage);
                Assert.Equal(22050, wemDecoded.SampleRate);
                Assert.Equal(2, wemDecoded.Channels);

                // Decoding an obfuscated PCK stream without key profiles fails closed cleanly
                var moduleWithoutKeys = new WwiseAudioModule();
                var denied = moduleWithoutKeys.DecodeStream(ms, "Audio/obf_test.pck", bankStreamDesc);
                Assert.False(denied.Success);
                Assert.True(denied.IsProtectedOrEncrypted);

                string outDir = CreateTempDir();
                try
                {
                    var exp = module.ExportFromStream(ms, "Audio/obf_test.pck", readRes.Resource, outDir);
                    Assert.True(exp.Success, exp.ErrorMessage);
                    Assert.Equal(2, exp.Streams.Count(s => s.Exported));
                }
                finally
                {
                    TryDeleteDir(outDir);
                }
            }
        }

        [Fact]
        public void WwisePackage_CorruptAndTruncatedInputs_FailClosedWithoutThrowing()
        {
            byte[][] malformed =
            {
                Array.Empty<byte>(),
                Encoding.ASCII.GetBytes("AKPK"),
                new byte[24],
                BuildBadAkpkEndianFlag(),
                BuildOversizedAkpkHeader(),
                BuildOutOfBoundsEntryAkpk()
            };

            foreach (byte[] payload in malformed)
            {
                using var ms = new MemoryStream(payload, writable: false);
                var parsed = WwisePackageReader.Parse(ms);
                if (payload == malformed[5])
                {
                    // Plaintext AKPK skips out-of-bounds entries with diagnostic rather than crashing
                    Assert.True(parsed.Diagnostics.Count > 0);
                    Assert.Empty(parsed.Entries);
                }
                else
                {
                    Assert.False(parsed.IsValid);
                }
            }
        }

        [Fact]
        public void SelfDescribingSchemaBuffer_BeanRootWithEnumsNestedBeansArraysMapsAndPrimitives_StreamsExactJson()
        {
            byte[] blob = BuildSyntheticComplexBeanSchemaBuffer();

            Assert.True(SelfDescribingSchemaBufferDecoder.CanDecode(blob));

            // Decode with enum names resolved in both beans and maps
            var opts = new SchemaBufferDecodeOptions
            {
                Indented = true,
                ResolveEnumNamesInBeans = true,
                ResolveEnumNamesInMaps = true
            };

            Assert.True(
                SelfDescribingSchemaBufferDecoder.TryDecodeToJsonString(blob, out string? json, out var summary, out string? err, opts),
                err);
            Assert.NotNull(json);
            Assert.NotNull(summary);
            Assert.Equal("ConfigItem", summary!.RootName);
            Assert.Equal(SchemaBufferValueKind.Bean, summary.RootKind);
            Assert.Equal(2, summary.BeanTypeCount);
            Assert.Equal(1, summary.EnumTypeCount);

            using (var doc = JsonDocument.Parse(json!))
            {
                var root = doc.RootElement;
                Assert.Equal(42, root.GetProperty("id").GetInt32());
                Assert.Equal("AlphaItem", root.GetProperty("name").GetString());
                Assert.Equal("Epic", root.GetProperty("rarity").GetString());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("optionalStats").ValueKind);

                var primary = root.GetProperty("primaryStats");
                Assert.True(primary.GetProperty("active").GetBoolean());
                Assert.False(primary.GetProperty("critical").GetBoolean());
                Assert.Equal(5, primary.GetProperty("tier").GetInt32());
                Assert.Equal(9001, primary.GetProperty("power").GetInt32());
                Assert.Equal(1_700_000_123_456L, primary.GetProperty("timestamp").GetInt64());
                Assert.Equal(1.25f, primary.GetProperty("rate").GetSingle(), 4);
                Assert.Equal(3.1415926535, primary.GetProperty("ratio").GetDouble(), 8);
                Assert.Equal("Primary", primary.GetProperty("label").GetString());

                var scores = root.GetProperty("scores");
                Assert.Equal(3, scores.GetArrayLength());
                Assert.Equal(10, scores[0].GetInt32());
                Assert.Equal(20, scores[1].GetInt32());
                Assert.Equal(30, scores[2].GetInt32());

                var tags = root.GetProperty("tags");
                Assert.Equal(2, tags.GetArrayLength());
                Assert.Equal("fast", tags[0].GetString());
                Assert.Equal("clean", tags[1].GetString());

                var bonusMap = root.GetProperty("bonusMap");
                Assert.Equal("Common", bonusMap.GetProperty("base").GetString());
                Assert.Equal("Rare", bonusMap.GetProperty("bonus").GetString());

                var thresholds = root.GetProperty("thresholds");
                Assert.Equal(100_000_000_001L, thresholds.GetProperty("1").GetInt64());
                Assert.Equal(200_000_000_002L, thresholds.GetProperty("2").GetInt64());
            }

            // Verify numeric enum mode in beans (default) AND non-seekable stream input
            using var nonSeekable = new NonSeekableReadStream(new MemoryStream(blob, writable: false));
            using var outStream = new MemoryStream();
            Assert.True(
                SelfDescribingSchemaBufferDecoder.TryDecodeStreamToJson(
                    nonSeekable,
                    outStream,
                    out var streamSummary,
                    out string? streamErr),
                streamErr);
            Assert.Equal("ConfigItem", streamSummary!.RootName);
            using var doc2 = JsonDocument.Parse(outStream.ToArray());
            Assert.Equal(2, doc2.RootElement.GetProperty("rarity").GetInt32());
            Assert.Equal("Rare", doc2.RootElement.GetProperty("bonusMap").GetProperty("bonus").GetString());
        }

        [Fact]
        public void SelfDescribingSchemaBuffer_MapRootAndArrayRoot_DecodeAccurately()
        {
            byte[] mapBlob = BuildSyntheticMapRootSchemaBuffer();
            Assert.True(SelfDescribingSchemaBufferDecoder.CanDecode(mapBlob));
            Assert.True(
                SelfDescribingSchemaBufferDecoder.TryDecodeToJsonString(mapBlob, out string? mapJson, out var mapSummary, out string? mapErr),
                mapErr);
            Assert.Equal(SchemaBufferValueKind.Map, mapSummary!.RootKind);
            using (var doc = JsonDocument.Parse(mapJson!))
            {
                Assert.Equal(11, doc.RootElement.GetProperty("first").GetProperty("value").GetInt32());
                Assert.Equal(22, doc.RootElement.GetProperty("second").GetProperty("value").GetInt32());
            }

            byte[] arrBlob = BuildSyntheticArrayRootSchemaBuffer();
            Assert.True(SelfDescribingSchemaBufferDecoder.CanDecode(arrBlob));
            Assert.True(
                SelfDescribingSchemaBufferDecoder.TryDecodeToJsonString(arrBlob, out string? arrJson, out var arrSummary, out string? arrErr),
                arrErr);
            Assert.Equal(SchemaBufferValueKind.Array, arrSummary!.RootKind);
            using (var doc = JsonDocument.Parse(arrJson!))
            {
                Assert.Equal(2, doc.RootElement.GetArrayLength());
                Assert.Equal(7, doc.RootElement[0].GetProperty("value").GetInt32());
                Assert.Equal(9, doc.RootElement[1].GetProperty("value").GetInt32());
            }
        }

        [Fact]
        public void SelfDescribingSchemaBuffer_CorruptTruncatedCyclicAndNonSchemaInputs_FailClosed()
        {
            byte[] validBlob = BuildSyntheticComplexBeanSchemaBuffer();
            byte[] cyclicBlob = BuildCyclicSelfPointerSchemaBuffer();

            byte[][] invalidPayloads =
            {
                Array.Empty<byte>(),
                new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0 }, // PNG magic
                Encoding.UTF8.GetBytes("{\"plain\":\"json_text_not_binary_schema\"}"),
                validBlob.AsSpan(0, validBlob.Length / 2).ToArray(),
                cyclicBlob
            };

            foreach (byte[] payload in invalidPayloads)
            {
                using var outMs = new MemoryStream();
                bool ok = SelfDescribingSchemaBufferDecoder.TryDecodeToJson(payload, outMs, out var summary, out string? err);
                Assert.False(ok);
                Assert.Null(summary);
                Assert.False(string.IsNullOrWhiteSpace(err));
                Assert.Equal(0, outMs.Length);
            }

            // Strict entry limit guard
            var tinyLimits = new ExternalResourceLimits { MaxEntryCount = 1 };
            using var limitedOut = new MemoryStream();
            Assert.False(SelfDescribingSchemaBufferDecoder.TryDecodeToJson(validBlob, limitedOut, out _, out string? limitErr, limits: tinyLimits));
            Assert.Contains("limit", limitErr!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, limitedOut.Length);
        }

        [Fact]
        public void Base64XxteaTextDecoder_RoundTripProfilesStreamingAndFailureCases()
        {
            byte[] keyUtf8 = Encoding.UTF8.GetBytes(SyntheticXxteaKeyUtf8);
            string sampleText = "local config = {\r\n  name = \"synth_script\",\r\n  ratio = 0.75,\r\n  unicode = \"ok_✓\"\r\n}\r\nreturn config";

            // Base64 round-trip with UTF-8 BOM + embedded newlines + CRLF normalization
            string b64 = Base64XxteaTextDecoder.EncryptToBase64(sampleText, keyUtf8);
            byte[] bomWrappedB64 = Concat(
                new byte[] { 0xEF, 0xBB, 0xBF },
                Encoding.UTF8.GetBytes(b64.Substring(0, 12) + "\r\n  " + b64.Substring(12) + "\n"));

            Assert.True(
                Base64XxteaTextDecoder.TryDecode(
                    bomWrappedB64,
                    keyUtf8,
                    out string? decodedNormalized,
                    out string? decErr,
                    expectBase64: true,
                    requireValidUtf8: true,
                    normalizeLineEndings: true),
                decErr);
            Assert.Equal(sampleText.Replace("\r\n", "\n"), decodedNormalized);

            // Raw (non-Base64) mode round-trip
            byte[] rawCipher = Base64XxteaTextDecoder.EncryptBytes(Encoding.UTF8.GetBytes("raw_payload_12345"), keyUtf8);
            Assert.True(
                Base64XxteaTextDecoder.TryDecode(rawCipher, keyUtf8, out string? decodedRaw, out string? rawErr, expectBase64: false),
                rawErr);
            Assert.Equal("raw_payload_12345", decodedRaw);

            // External profile set JSON round-trip (UTF-8 key & hex: key)
            var profileSet = ExternalMiddlewareKeyProfileSet.Empty
                .WithXxteaTextProfile(new XxteaTextProfile
                {
                    Name = "lua-b64",
                    Pattern = "*.lua",
                    Key = SyntheticXxteaKeyUtf8,
                    ExpectBase64 = true
                })
                .WithXxteaTextProfile(new XxteaTextProfile
                {
                    Name = "raw-hex",
                    Pattern = "*.bin",
                    Key = SyntheticXxteaKeyHex,
                    ExpectBase64 = false
                });

            string json = profileSet.ToJson();
            Assert.True(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(json, out var reloaded, out string? jsonErr), jsonErr);
            Assert.NotNull(reloaded);
            Assert.Equal(2, reloaded!.XxteaTextProfiles.Count);

            Assert.True(
                Base64XxteaTextDecoder.TryDecodeWithProfiles(
                    bomWrappedB64,
                    "Scripts/test.lua",
                    reloaded,
                    out string? profDecoded,
                    out var matchedProf,
                    out string? profErr),
                profErr);
            Assert.Equal("lua-b64", matchedProf!.Name);
            Assert.Equal(sampleText, profDecoded);

            // Stream decoding (seekable and non-seekable)
            using (var seekIn = new MemoryStream(bomWrappedB64, writable: false))
            using (var seekOut = new MemoryStream())
            {
                Assert.True(Base64XxteaTextDecoder.TryDecodeStream(seekIn, seekOut, keyUtf8, out string? sErr), sErr);
                Assert.Equal(sampleText, Encoding.UTF8.GetString(seekOut.ToArray()));
            }

            using (var nonSeekIn = new NonSeekableReadStream(new MemoryStream(bomWrappedB64, writable: false)))
            using (var nonSeekOut = new MemoryStream())
            {
                Assert.True(
                    Base64XxteaTextDecoder.TryDecodeStreamWithProfiles(
                        nonSeekIn,
                        nonSeekOut,
                        "Scripts/test.lua",
                        reloaded,
                        out var streamProf,
                        out string? nsErr),
                    nsErr);
                Assert.Equal("lua-b64", streamProf!.Name);
                Assert.Equal(sampleText, Encoding.UTF8.GetString(nonSeekOut.ToArray()));
            }

            // Failure cases: wrong key, invalid Base64, truncated ciphertext, non-UTF-8 decrypted bytes, oversized key
            byte[] wrongKey = Encoding.UTF8.GetBytes("WrongKey_7654321");
            Assert.False(Base64XxteaTextDecoder.TryDecode(bomWrappedB64, wrongKey, out _, out string? wrongKeyErr));
            Assert.False(string.IsNullOrWhiteSpace(wrongKeyErr));

            Assert.False(Base64XxteaTextDecoder.TryDecode(Encoding.UTF8.GetBytes("@@@not-base64!!!"), keyUtf8, out _, out string? badB64Err));
            Assert.Contains("Base64", badB64Err!, StringComparison.OrdinalIgnoreCase);

            Assert.False(Base64XxteaTextDecoder.TryDecode(new byte[] { 1, 2, 3, 4 }, keyUtf8, out _, out _, expectBase64: false));

            byte[] invalidUtf8Plain = new byte[] { 0xFF, 0xFE, 0x00, 0x80, 0xC0, 0xAF };
            string badUtf8B64 = Convert.ToBase64String(Base64XxteaTextDecoder.EncryptBytes(invalidUtf8Plain, keyUtf8));
            Assert.False(Base64XxteaTextDecoder.TryDecode(Encoding.UTF8.GetBytes(badUtf8B64), keyUtf8, out _, out string? utf8Err, requireValidUtf8: true));
            Assert.Contains("UTF-8", utf8Err!, StringComparison.OrdinalIgnoreCase);

            var badProfile = new XxteaTextProfile { Name = "too-long", Key = "0123456789ABCDEF_EXTRA" };
            Assert.False(badProfile.TryResolveKeyBytes(out _, out string? keyLenErr));
            Assert.Contains("16", keyLenErr!, StringComparison.Ordinal);
        }

        private static byte[] BuildSyntheticAkpkPackage(
            bool isBigEndian,
            bool utf8Languages,
            IReadOnlyList<(uint Id, string Name)> languages,
            IReadOnlyList<(uint Id, uint LangId, byte[] Data)> banks,
            IReadOnlyList<(uint Id, uint LangId, byte[] Data)> sounds,
            IReadOnlyList<(ulong Id, uint LangId, byte[] Data)> externals,
            bool useAltSoundStride)
        {
            byte[] langSection = BuildLanguageSection(languages, isBigEndian, utf8Languages);

            int bankStride = 20;
            int soundStride = useAltSoundStride ? 24 : 20;
            int extStride = 24;

            int banksSecLen = 4 + banks.Count * bankStride;
            int soundsSecLen = 4 + sounds.Count * soundStride;
            int externalsSecLen = externals.Count > 0 ? 4 + externals.Count * extStride : 0;

            bool hasExternalsField = externals.Count > 0;
            int dirPrefixLen = hasExternalsField ? 16 : 12; // langsSize, banksSize, soundsSize [, externalsSize]
            uint headerSize = (uint)(4 + dirPrefixLen + langSection.Length + banksSecLen + soundsSecLen + externalsSecLen);
            int headerTotalBytes = 8 + (int)headerSize;

            // Compute aligned payload offsets (blockSize = 16 for realism)
            const uint blockSize = 16u;
            int cursor = AlignUp(headerTotalBytes, (int)blockSize);
            var bankOffsets = new int[banks.Count];
            for (int i = 0; i < banks.Count; i++)
            {
                bankOffsets[i] = cursor;
                cursor = AlignUp(cursor + banks[i].Data.Length, (int)blockSize);
            }

            var soundOffsets = new int[sounds.Count];
            for (int i = 0; i < sounds.Count; i++)
            {
                soundOffsets[i] = cursor;
                cursor = AlignUp(cursor + sounds[i].Data.Length, (int)blockSize);
            }

            var extOffsets = new int[externals.Count];
            for (int i = 0; i < externals.Count; i++)
            {
                extOffsets[i] = cursor;
                cursor = AlignUp(cursor + externals[i].Data.Length, (int)blockSize);
            }

            byte[] output = new byte[cursor];
            Encoding.ASCII.GetBytes("AKPK").CopyTo(output, 0);
            WriteUInt32(output.AsSpan(4, 4), headerSize, isBigEndian);
            WriteUInt32(output.AsSpan(8, 4), 1u, isBigEndian);

            int pos = 12;
            WriteUInt32(output.AsSpan(pos, 4), (uint)langSection.Length, isBigEndian); pos += 4;
            WriteUInt32(output.AsSpan(pos, 4), (uint)banksSecLen, isBigEndian); pos += 4;
            WriteUInt32(output.AsSpan(pos, 4), (uint)soundsSecLen, isBigEndian); pos += 4;
            if (hasExternalsField)
            {
                WriteUInt32(output.AsSpan(pos, 4), (uint)externalsSecLen, isBigEndian); pos += 4;
            }

            Buffer.BlockCopy(langSection, 0, output, pos, langSection.Length);
            pos += langSection.Length;

            // Banks table
            WriteUInt32(output.AsSpan(pos, 4), (uint)banks.Count, isBigEndian); pos += 4;
            for (int i = 0; i < banks.Count; i++)
            {
                WriteUInt32(output.AsSpan(pos, 4), banks[i].Id, isBigEndian);
                WriteUInt32(output.AsSpan(pos + 4, 4), blockSize, isBigEndian);
                WriteUInt32(output.AsSpan(pos + 8, 4), (uint)banks[i].Data.Length, isBigEndian);
                WriteUInt32(output.AsSpan(pos + 12, 4), (uint)(bankOffsets[i] / (int)blockSize), isBigEndian);
                WriteUInt32(output.AsSpan(pos + 16, 4), banks[i].LangId, isBigEndian);
                pos += bankStride;
                Buffer.BlockCopy(banks[i].Data, 0, output, bankOffsets[i], banks[i].Data.Length);
            }

            // Sounds table
            WriteUInt32(output.AsSpan(pos, 4), (uint)sounds.Count, isBigEndian); pos += 4;
            for (int i = 0; i < sounds.Count; i++)
            {
                WriteUInt32(output.AsSpan(pos, 4), sounds[i].Id, isBigEndian);
                WriteUInt32(output.AsSpan(pos + 4, 4), blockSize, isBigEndian);
                if (useAltSoundStride)
                {
                    WriteUInt64(output.AsSpan(pos + 8, 8), (ulong)sounds[i].Data.Length, isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 16, 4), (uint)(soundOffsets[i] / (int)blockSize), isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 20, 4), sounds[i].LangId, isBigEndian);
                }
                else
                {
                    WriteUInt32(output.AsSpan(pos + 8, 4), (uint)sounds[i].Data.Length, isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 12, 4), (uint)(soundOffsets[i] / (int)blockSize), isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 16, 4), sounds[i].LangId, isBigEndian);
                }

                pos += soundStride;
                Buffer.BlockCopy(sounds[i].Data, 0, output, soundOffsets[i], sounds[i].Data.Length);
            }

            // External sources table (64-bit ID, 24-byte stride)
            if (hasExternalsField)
            {
                WriteUInt32(output.AsSpan(pos, 4), (uint)externals.Count, isBigEndian); pos += 4;
                for (int i = 0; i < externals.Count; i++)
                {
                    WriteUInt32(output.AsSpan(pos, 4), unchecked((uint)externals[i].Id), isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 4, 4), unchecked((uint)(externals[i].Id >> 32)), isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 8, 4), blockSize, isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 12, 4), (uint)externals[i].Data.Length, isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 16, 4), (uint)(extOffsets[i] / (int)blockSize), isBigEndian);
                    WriteUInt32(output.AsSpan(pos + 20, 4), externals[i].LangId, isBigEndian);
                    pos += extStride;
                    Buffer.BlockCopy(externals[i].Data, 0, output, extOffsets[i], externals[i].Data.Length);
                }
            }

            return output;
        }

        private static byte[] ObfuscateSyntheticAkpkPackage(
            byte[] plainAkpk,
            string customMagic4,
            uint multiplier,
            uint xorConstant)
        {
            using var parseMs = new MemoryStream(plainAkpk, writable: false);
            var parsed = WwisePackageReader.Parse(parseMs);
            Assert.True(parsed.IsValid);

            byte[] output = (byte[])plainAkpk.Clone();
            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4));

            // Encrypt each entry payload with seed = entry.IdLow
            foreach (var entry in parsed.Entries)
            {
                SeededFnvXorTransform.TransformInPlace(
                    output.AsSpan((int)entry.Offset, (int)entry.Length),
                    entry.IdLow,
                    0,
                    multiplier,
                    xorConstant);
            }

            // Encrypt header body [12 .. 8 + headerSize) with seed = headerSize
            SeededFnvXorTransform.TransformInPlace(
                output.AsSpan(12, (int)(headerSize - 4u)),
                headerSize,
                0,
                multiplier,
                xorConstant);

            // Replace magic and obfuscate endianness word
            Encoding.ASCII.GetBytes(customMagic4).CopyTo(output, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), 0xDEADBEEFu);
            return output;
        }

        private static byte[] BuildLanguageSection(
            IReadOnlyList<(uint Id, string Name)> languages,
            bool isBigEndian,
            bool utf8)
        {
            Encoding enc = utf8 ? Encoding.UTF8 : (isBigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode);
            int nulSize = utf8 ? 1 : 2;
            int tableSize = 4 + languages.Count * 8;

            var encodedNames = new byte[languages.Count][];
            var offsets = new int[languages.Count];
            int cursor = tableSize;
            for (int i = 0; i < languages.Count; i++)
            {
                offsets[i] = cursor;
                encodedNames[i] = enc.GetBytes(languages[i].Name);
                cursor += encodedNames[i].Length + nulSize;
            }

            cursor = AlignUp(cursor, 4);
            byte[] buf = new byte[cursor];
            WriteUInt32(buf.AsSpan(0, 4), (uint)languages.Count, isBigEndian);
            for (int i = 0; i < languages.Count; i++)
            {
                int p = 4 + i * 8;
                WriteUInt32(buf.AsSpan(p, 4), (uint)offsets[i], isBigEndian);
                WriteUInt32(buf.AsSpan(p + 4, 4), languages[i].Id, isBigEndian);
                Buffer.BlockCopy(encodedNames[i], 0, buf, offsets[i], encodedNames[i].Length);
            }

            return buf;
        }

        private static byte[] BuildSyntheticWwiseBank(uint bankId, string bankName, uint embeddedMediaId, byte[] embeddedWem)
        {
            byte[] bkhd = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(0, 4), 140u);
            BinaryPrimitives.WriteUInt32LittleEndian(bkhd.AsSpan(4, 4), bankId);

            byte[] didx = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(0, 4), embeddedMediaId);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(didx.AsSpan(8, 4), (uint)embeddedWem.Length);

            using var hircMs = new MemoryStream();
            using var hw = new BinaryWriter(hircMs);
            hw.Write(3u);
            hw.Write((byte)WwiseHircObjectType.Sound);
            hw.Write(17u);
            hw.Write(5001u);
            hw.Write(0x00010001u);
            hw.Write((byte)0);
            hw.Write(embeddedMediaId);
            hw.Write((uint)embeddedWem.Length);

            hw.Write((byte)WwiseHircObjectType.EventAction);
            hw.Write(10u);
            hw.Write(7001u);
            hw.Write((byte)3);
            hw.Write((byte)4);
            hw.Write(5001u);

            hw.Write((byte)WwiseHircObjectType.Event);
            hw.Write(9u);
            hw.Write(9001u);
            hw.Write((byte)1);
            hw.Write(7001u);

            byte[] nameBytes = Encoding.UTF8.GetBytes(bankName);
            using var stidMs = new MemoryStream();
            using var sw = new BinaryWriter(stidMs);
            sw.Write(1u);
            sw.Write(1u);
            sw.Write(bankId);
            sw.Write((byte)nameBytes.Length);
            sw.Write(nameBytes);

            return Concat(
                MakeWwiseChunk("BKHD", bkhd),
                MakeWwiseChunk("DIDX", didx),
                MakeWwiseChunk("DATA", embeddedWem),
                MakeWwiseChunk("HIRC", hircMs.ToArray()),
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
                for (int i = 4; i < blockAlign; i++)
                {
                    data[off + i] = 0x21;
                }
            }

            byte[] body = Concat(MakeRiffChunk("fmt ", fmt), MakeRiffChunk("data", data));
            byte[] riff = new byte[12 + body.Length];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(riff, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(4, 4), (uint)(4 + body.Length));
            Encoding.ASCII.GetBytes("WAVE").CopyTo(riff, 8);
            Buffer.BlockCopy(body, 0, riff, 12, body.Length);
            return riff;
        }

        private static byte[] BuildBadAkpkEndianFlag()
        {
            byte[] b = new byte[32];
            Encoding.ASCII.GetBytes("AKPK").CopyTo(b, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), 20u);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 0x12345678u);
            return b;
        }

        private static byte[] BuildOversizedAkpkHeader()
        {
            byte[] b = new byte[32];
            Encoding.ASCII.GetBytes("AKPK").CopyTo(b, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), 99999u);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 1u);
            return b;
        }

        private static byte[] BuildOutOfBoundsEntryAkpk()
        {
            byte[] b = new byte[64];
            Encoding.ASCII.GetBytes("AKPK").CopyTo(b, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), 48u); // header body = 44 bytes (12 + 4 + 4 + 24)
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12, 4), 4u);  // langsSize (count=0)
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), 4u);  // banksSize (count=0)
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20, 4), 24u); // soundsSize (count=1, 20B entry)
            // langs count = 0 at 24, banks count = 0 at 28
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(32, 4), 1u);  // sounds count = 1
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(36, 4), 123u); // id
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40, 4), 1u);   // blockSize
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44, 4), 5000u); // size out of bounds
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48, 4), 56u);   // offset
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52, 4), 0u);    // langId
            return b;
        }

        private static byte[] BuildSyntheticComplexBeanSchemaBuffer()
        {
            const int rarityHash = 0x1001;
            const int statBlockHash = 0x2001;
            const int configItemHash = 0x3001;

            var buf = new SchemaBufferWriter();
            int typeDefPatch = buf.ReserveInt32();
            int rootDefPatch = buf.ReserveInt32();
            int dataPatch = buf.ReserveInt32();

            // Type definitions
            buf.PatchInt32(typeDefPatch, buf.Position);
            buf.WriteInt32(3); // 1 Enum + 2 Beans

            // Enum Rarity
            buf.WriteByte((byte)SchemaBufferValueKind.Enum);
            buf.Align(4);
            buf.WriteInt32(rarityHash);
            buf.WriteCString("Rarity");
            buf.Align(4);
            buf.WriteInt32(3);
            buf.WriteCString("Common"); buf.Align(4); buf.WriteInt32(0);
            buf.WriteCString("Rare"); buf.Align(4); buf.WriteInt32(1);
            buf.WriteCString("Epic"); buf.Align(4); buf.WriteInt32(2);

            // Bean StatBlock
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(statBlockHash);
            buf.WriteCString("StatBlock");
            buf.Align(4);
            buf.WriteInt32(8);
            buf.WriteCString("active"); buf.WriteByte((byte)SchemaBufferValueKind.Bool);
            buf.WriteCString("critical"); buf.WriteByte((byte)SchemaBufferValueKind.Bool);
            buf.WriteCString("tier"); buf.WriteByte((byte)SchemaBufferValueKind.Byte);
            buf.WriteCString("power"); buf.WriteByte((byte)SchemaBufferValueKind.Int32);
            buf.WriteCString("timestamp"); buf.WriteByte((byte)SchemaBufferValueKind.Int64);
            buf.WriteCString("rate"); buf.WriteByte((byte)SchemaBufferValueKind.Float32);
            buf.WriteCString("ratio"); buf.WriteByte((byte)SchemaBufferValueKind.Float64);
            buf.WriteCString("label"); buf.WriteByte((byte)SchemaBufferValueKind.String);

            // Bean ConfigItem
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(configItemHash);
            buf.WriteCString("ConfigItem");
            buf.Align(4);
            buf.WriteInt32(9);
            buf.WriteCString("id"); buf.WriteByte((byte)SchemaBufferValueKind.Int32);
            buf.WriteCString("name"); buf.WriteByte((byte)SchemaBufferValueKind.String);
            buf.WriteCString("rarity"); buf.WriteByte((byte)SchemaBufferValueKind.Enum); buf.Align(4); buf.WriteInt32(rarityHash);
            buf.WriteCString("primaryStats"); buf.WriteByte((byte)SchemaBufferValueKind.Bean); buf.Align(4); buf.WriteInt32(statBlockHash);
            buf.WriteCString("optionalStats"); buf.WriteByte((byte)SchemaBufferValueKind.Bean); buf.Align(4); buf.WriteInt32(statBlockHash);
            buf.WriteCString("scores"); buf.WriteByte((byte)SchemaBufferValueKind.Array); buf.WriteByte((byte)SchemaBufferValueKind.Int32);
            buf.WriteCString("tags"); buf.WriteByte((byte)SchemaBufferValueKind.Array); buf.WriteByte((byte)SchemaBufferValueKind.String);
            buf.WriteCString("bonusMap"); buf.WriteByte((byte)SchemaBufferValueKind.Map); buf.WriteByte((byte)SchemaBufferValueKind.String); buf.WriteByte((byte)SchemaBufferValueKind.Enum); buf.Align(4); buf.WriteInt32(rarityHash);
            buf.WriteCString("thresholds"); buf.WriteByte((byte)SchemaBufferValueKind.Map); buf.WriteByte((byte)SchemaBufferValueKind.Int32); buf.WriteByte((byte)SchemaBufferValueKind.Int64);

            // Root definition: Bean ConfigItem
            buf.Align(4);
            buf.PatchInt32(rootDefPatch, buf.Position);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.WriteCString("ConfigItem");
            buf.Align(4);
            buf.WriteInt32(configItemHash);

            // Data section
            buf.Align(8);
            buf.PatchInt32(dataPatch, buf.Position);

            // Root ConfigItem inline
            buf.WriteInt32(42);
            int nameOffPatch = buf.ReserveInt32();
            buf.WriteInt32(2); // Epic
            int primaryStatsPatch = buf.ReserveInt32();
            buf.WriteInt32(-1); // optionalStats = null
            int scoresPatch = buf.ReserveInt32();
            int tagsPatch = buf.ReserveInt32();
            int bonusMapPatch = buf.ReserveInt32();
            int thresholdsPatch = buf.ReserveInt32();

            // Primary StatBlock payload
            buf.Align(8);
            buf.PatchInt32(primaryStatsPatch, buf.Position);
            buf.WriteByte(1); // active
            buf.WriteByte(0); // critical
            buf.Align(4);     // Bool followed by Byte aligns to 4
            buf.WriteByte(5); // tier
            buf.Align(4);     // Byte followed by Int32 aligns to 4
            buf.WriteInt32(9001);
            buf.Align(8);
            buf.WriteInt64(1_700_000_123_456L);
            buf.WriteSingle(1.25f);
            buf.Align(8);
            buf.WriteDouble(3.1415926535);
            int labelPatch = buf.ReserveInt32();

            // Scores array
            buf.Align(4);
            buf.PatchInt32(scoresPatch, buf.Position);
            buf.WriteInt32(3);
            buf.WriteInt32(10);
            buf.WriteInt32(20);
            buf.WriteInt32(30);

            // Tags array
            buf.Align(4);
            buf.PatchInt32(tagsPatch, buf.Position);
            buf.WriteInt32(2);
            int tag0Patch = buf.ReserveInt32();
            int tag1Patch = buf.ReserveInt32();

            // BonusMap: Map<String, Enum>
            buf.Align(4);
            buf.PatchInt32(bonusMapPatch, buf.Position);
            buf.WriteInt32(2);
            buf.WriteZeroBytes(2 * 8); // hash lookup table
            int keyBasePatch = buf.ReserveInt32();
            buf.WriteInt32(0); // Common
            int keyBonusPatch = buf.ReserveInt32();
            buf.WriteInt32(1); // Rare

            // Thresholds: Map<Int32, Int64>
            buf.Align(8);
            buf.PatchInt32(thresholdsPatch, buf.Position);
            buf.WriteInt32(2);
            buf.WriteZeroBytes(2 * 8); // hash lookup table
            buf.WriteInt32(1);
            buf.Align(8);
            buf.WriteInt64(100_000_000_001L);
            buf.WriteInt32(2);
            buf.Align(8);
            buf.WriteInt64(200_000_000_002L);

            // String pool
            buf.PatchInt32(nameOffPatch, buf.Position); buf.WriteCString("AlphaItem");
            buf.PatchInt32(labelPatch, buf.Position); buf.WriteCString("Primary");
            buf.PatchInt32(tag0Patch, buf.Position); buf.WriteCString("fast");
            buf.PatchInt32(tag1Patch, buf.Position); buf.WriteCString("clean");
            buf.PatchInt32(keyBasePatch, buf.Position); buf.WriteCString("base");
            buf.PatchInt32(keyBonusPatch, buf.Position); buf.WriteCString("bonus");

            return buf.ToArray();
        }

        private static byte[] BuildSyntheticMapRootSchemaBuffer()
        {
            const int nodeHash = 0x4001;
            var buf = new SchemaBufferWriter();
            int typeDefPatch = buf.ReserveInt32();
            int rootDefPatch = buf.ReserveInt32();
            int dataPatch = buf.ReserveInt32();

            buf.PatchInt32(typeDefPatch, buf.Position);
            buf.WriteInt32(1);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(nodeHash);
            buf.WriteCString("Node");
            buf.Align(4);
            buf.WriteInt32(1);
            buf.WriteCString("value"); buf.WriteByte((byte)SchemaBufferValueKind.Int32);

            buf.Align(4);
            buf.PatchInt32(rootDefPatch, buf.Position);
            buf.WriteByte((byte)SchemaBufferValueKind.Map);
            buf.WriteCString("NodeMap");
            buf.WriteByte((byte)SchemaBufferValueKind.String);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(nodeHash);

            buf.Align(4);
            buf.PatchInt32(dataPatch, buf.Position);
            buf.WriteInt32(2);
            buf.WriteZeroBytes(2 * 8);
            int k1 = buf.ReserveInt32();
            int v1 = buf.ReserveInt32();
            int k2 = buf.ReserveInt32();
            int v2 = buf.ReserveInt32();

            buf.PatchInt32(v1, buf.Position); buf.WriteInt32(11);
            buf.PatchInt32(v2, buf.Position); buf.WriteInt32(22);
            buf.PatchInt32(k1, buf.Position); buf.WriteCString("first");
            buf.PatchInt32(k2, buf.Position); buf.WriteCString("second");
            return buf.ToArray();
        }

        private static byte[] BuildSyntheticArrayRootSchemaBuffer()
        {
            const int nodeHash = 0x4002;
            var buf = new SchemaBufferWriter();
            int typeDefPatch = buf.ReserveInt32();
            int rootDefPatch = buf.ReserveInt32();
            int dataPatch = buf.ReserveInt32();

            buf.PatchInt32(typeDefPatch, buf.Position);
            buf.WriteInt32(1);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(nodeHash);
            buf.WriteCString("Node");
            buf.Align(4);
            buf.WriteInt32(1);
            buf.WriteCString("value"); buf.WriteByte((byte)SchemaBufferValueKind.Int32);

            buf.Align(4);
            buf.PatchInt32(rootDefPatch, buf.Position);
            buf.WriteByte((byte)SchemaBufferValueKind.Array);
            buf.WriteCString("NodeList");
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(nodeHash);

            buf.Align(4);
            buf.PatchInt32(dataPatch, buf.Position);
            buf.WriteInt32(2);
            int n0 = buf.ReserveInt32();
            int n1 = buf.ReserveInt32();
            buf.PatchInt32(n0, buf.Position); buf.WriteInt32(7);
            buf.PatchInt32(n1, buf.Position); buf.WriteInt32(9);
            return buf.ToArray();
        }

        private static byte[] BuildCyclicSelfPointerSchemaBuffer()
        {
            const int selfHash = 0x5001;
            var buf = new SchemaBufferWriter();
            int typeDefPatch = buf.ReserveInt32();
            int rootDefPatch = buf.ReserveInt32();
            int dataPatch = buf.ReserveInt32();

            buf.PatchInt32(typeDefPatch, buf.Position);
            buf.WriteInt32(1);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(selfHash);
            buf.WriteCString("CycleNode");
            buf.Align(4);
            buf.WriteInt32(1);
            buf.WriteCString("next");
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.Align(4);
            buf.WriteInt32(selfHash);

            buf.Align(4);
            buf.PatchInt32(rootDefPatch, buf.Position);
            buf.WriteByte((byte)SchemaBufferValueKind.Bean);
            buf.WriteCString("CycleNode");
            buf.Align(4);
            buf.WriteInt32(selfHash);

            buf.Align(4);
            int cycleTarget = buf.Position;
            buf.PatchInt32(dataPatch, cycleTarget);
            buf.WriteInt32(cycleTarget); // points straight back to itself
            return buf.ToArray();
        }

        private sealed class SchemaBufferWriter
        {
            private readonly MemoryStream _ms = new();

            public int Position => (int)_ms.Length;

            public void Align(int alignment)
            {
                int mask = alignment - 1;
                int target = (Position + mask) & ~mask;
                while (Position < target)
                {
                    _ms.WriteByte(0);
                }
            }

            public void WriteByte(byte v) => _ms.WriteByte(v);

            public void WriteZeroBytes(int count)
            {
                for (int i = 0; i < count; i++) _ms.WriteByte(0);
            }

            public int ReserveInt32()
            {
                int pos = Position;
                WriteInt32(0);
                return pos;
            }

            public void PatchInt32(int offset, int value)
            {
                long saved = _ms.Position;
                _ms.Position = offset;
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, value);
                _ms.Write(b);
                _ms.Position = saved;
            }

            public void WriteInt32(int value)
            {
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, value);
                _ms.Write(b);
            }

            public void WriteInt64(long value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, value);
                _ms.Write(b);
            }

            public void WriteSingle(float value)
            {
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(b, value);
                _ms.Write(b);
            }

            public void WriteDouble(double value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(b, value);
                _ms.Write(b);
            }

            public void WriteCString(string value)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(value);
                _ms.Write(utf8, 0, utf8.Length);
                _ms.WriteByte(0);
            }

            public byte[] ToArray() => _ms.ToArray();
        }

        private sealed class NonSeekableReadStream : Stream
        {
            private readonly Stream _inner;

            public NonSeekableReadStream(Stream inner) => _inner = inner;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private static int AlignUp(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

        private static void WriteUInt32(Span<byte> dest, uint value, bool bigEndian)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(dest, value);
            else BinaryPrimitives.WriteUInt32LittleEndian(dest, value);
        }

        private static void WriteUInt64(Span<byte> dest, ulong value, bool bigEndian)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(dest, value);
            else BinaryPrimitives.WriteUInt64LittleEndian(dest, value);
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
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_WwiseAux_" + Guid.NewGuid().ToString("N"));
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
}
