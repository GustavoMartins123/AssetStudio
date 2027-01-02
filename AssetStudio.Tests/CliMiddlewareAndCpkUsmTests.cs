#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class CliMiddlewareAndCpkUsmTests
    {
        // Minimal valid RFC 6716 Opus payload bytes (440 Hz mono/stereo synthetic fixture encoded at 48 kHz, preSkip=312).
        private const string SyntheticOpus440HzMonoBase64 =
            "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";

        [Fact]
        public void Cli_HelpAndKeyOptionValidation_AreAccurateAndFailClosed()
        {
            foreach (string cmd in new[] { "middleware-inspect", "middleware-export", "middleware-demux", "middleware-scan" })
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                int code = CliRunner.Run(new[] { cmd, "--help" }, stdout, stderr);
                Assert.Equal(CliRunner.ExitSuccess, code);
                string help = stdout.ToString();
                Assert.Contains("--key-profile", help, StringComparison.Ordinal);
                Assert.Contains("--hca-subkey", help, StringComparison.Ordinal);
                Assert.Contains("--fmod-key", help, StringComparison.Ordinal);
                Assert.Contains("--fmod-xor-mode", help, StringComparison.Ordinal);
                if (cmd == "middleware-export")
                {
                    Assert.Contains("0x3039/0x3040/0x3041", help, StringComparison.Ordinal);
                    Assert.Contains("0x0165/0x0166", help, StringComparison.Ordinal);
                    Assert.Contains(".cpk", help, StringComparison.Ordinal);
                }
            }

            string tempDir = CreateTempDir("cli_key_validation");
            try
            {
                string dummy = Path.Combine(tempDir, "dummy.hca");
                File.WriteAllBytes(dummy, new byte[64]);
                string badProfile = Path.Combine(tempDir, "bad.json");
                File.WriteAllText(badProfile, "{ not valid json");
                string outDir = Path.Combine(tempDir, "out");

                Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("middleware-export", dummy, "-o", outDir, "--hca-subkey", "0x1FFFF"));
                Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("middleware-export", dummy, "-o", outDir, "--fmod-xor-mode", "bogus"));
                Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("middleware-export", dummy, "-o", outDir, "--hca-subkey", "0x1234"));
                Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("middleware-export", dummy, "-o", outDir, "--key-profile", badProfile));
                Assert.Equal(CliRunner.ExitRuntimeError, RunCli("middleware-export", dummy, "-o", outDir, "--key-profile", Path.Combine(tempDir, "missing.json")));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Cli_FmodKeyAndXorMode_AndKeyProfileJson_UnlockEncryptedBankAndFailClosed()
        {
            string tempDir = CreateTempDir("cli_fmod_xor");
            try
            {
                const string fmodKey = "SyntheticXorKey!";
                byte[] keyBytes = Encoding.ASCII.GetBytes(fmodKey);

                string plainBankPath = Path.Combine(tempDir, "plain_xor.bank");
                WriteEncryptedFmodBank(plainBankPath, 8192, keyBytes, FmodFsbCipherMode.PlainXor);

                string bitRevBankPath = Path.Combine(tempDir, "bitrev_xor.bank");
                WriteEncryptedFmodBank(bitRevBankPath, 8192, keyBytes, FmodFsbCipherMode.BitReversedKeyXor);

                // Wrong xor mode must fail closed (non-zero exit, no WAV exported)
                string wrongOut = Path.Combine(tempDir, "wrong_out");
                int wrongCode = RunCli("middleware-export", plainBankPath, "-o", wrongOut, "--fmod-key", fmodKey, "--fmod-xor-mode", "bitreverse", "--no-metadata");
                Assert.NotEqual(CliRunner.ExitSuccess, wrongCode);
                Assert.Empty(Directory.Exists(wrongOut) ? Directory.GetFiles(wrongOut, "*.wav") : Array.Empty<string>());

                // Correct plain XOR mode succeeds
                string plainOut = Path.Combine(tempDir, "plain_out");
                var plainStdout = new StringWriter();
                var plainStderr = new StringWriter();
                int plainCode = CliRunner.Run(new[] { "middleware-export", plainBankPath, "-o", plainOut, "--fmod-key", fmodKey, "--fmod-xor-mode", "plain", "--format", "json" }, plainStdout, plainStderr);
                Assert.Equal(CliRunner.ExitSuccess, plainCode);
                Assert.Single(Directory.GetFiles(plainOut, "*.wav"));

                // Bit-reverse XOR mode via inspect + export succeeds
                var inspectStdout = new StringWriter();
                var inspectStderr = new StringWriter();
                int inspectCode = CliRunner.Run(new[] { "middleware-inspect", bitRevBankPath, "--fmod-key", fmodKey, "--fmod-xor-mode", "bitreverse", "--format", "json" }, inspectStdout, inspectStderr);
                Assert.Equal(CliRunner.ExitSuccess, inspectCode);
                using (var doc = JsonDocument.Parse(inspectStdout.ToString()))
                {
                    Assert.False(doc.RootElement.GetProperty("resource").GetProperty("isEncrypted").GetBoolean());
                }

                // JSON key profile unlocks both banks
                string profilePath = Path.Combine(tempDir, "keys.json");
                string profileJson = JsonSerializer.Serialize(new
                {
                    fmodFsbKeys = new object[]
                    {
                        new { name = "plain_p", pattern = "plain_*.bank", fsbKey = fmodKey, cipherMode = "plainXor" },
                        new { name = "bitrev_p", pattern = "bitrev_*.bank", fsbKey = fmodKey, cipherMode = "bitReversedKeyXor" }
                    }
                });
                File.WriteAllText(profilePath, profileJson);

                string profileOut = Path.Combine(tempDir, "profile_out");
                int profCode = RunCli("middleware-export", bitRevBankPath, "-o", profileOut, "--key-profile", profilePath, "--no-metadata");
                Assert.Equal(CliRunner.ExitSuccess, profCode);
                Assert.Single(Directory.GetFiles(profileOut, "*.wav"));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Cli_CriwareHcaType56WithSubkey_ExportsBitExactWavAndFailsClosedOnWrongSubkey()
        {
            string tempDir = CreateTempDir("cli_hca_subkey");
            try
            {
                const ulong key = 0x0123456789ABCDEFUL;
                const ushort subKey = 0x4A2B;
                byte[] plainHca = BuildValidSyntheticHca(channels: 1, sampleRate: 48000, frameCount: 6, cipherType: 0);
                var refDecode = CriHcaDecoder.DecodeToWav(plainHca);
                Assert.True(refDecode.Success, refDecode.Diagnostic);

                byte[] encHca = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, key, subKey);
                string hcaPath = Path.Combine(tempDir, "voice_enc.hca");
                File.WriteAllBytes(hcaPath, encHca);

                string okOut = Path.Combine(tempDir, "ok_out");
                var okStdout = new StringWriter();
                var okStderr = new StringWriter();
                int okCode = CliRunner.Run(new[]
                {
                    "middleware-export", hcaPath, "-o", okOut,
                    "--key", $"0x{key:X}",
                    "--hca-subkey", $"0x{subKey:X4}",
                    "--no-metadata",
                    "--format", "json"
                }, okStdout, okStderr);
                Assert.Equal(CliRunner.ExitSuccess, okCode);
                string[] okWavs = Directory.GetFiles(okOut, "*.wav");
                Assert.Single(okWavs);
                Assert.Equal(refDecode.WavBytes, File.ReadAllBytes(okWavs[0]));

                string badOut = Path.Combine(tempDir, "bad_out");
                int badCode = RunCli("middleware-export", hcaPath, "-o", badOut, "--key", $"0x{key:X}", "--hca-subkey", "0x1111", "--no-metadata");
                Assert.NotEqual(CliRunner.ExitSuccess, badCode);
                Assert.Empty(Directory.Exists(badOut) ? Directory.GetFiles(badOut, "*.wav") : Array.Empty<string>());
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Cli_WwiseOpusAndXma2_DecodeAudioToPcm16Wav_AndFailClosedOnCorruptPackets()
        {
            Assert.True(WwiseOpusPcmDecoder.IsDecoderAvailable);
            var (preSkip, packets) = UnpackOpusFixture(SyntheticOpus440HzMonoBase64);

            string tempDir = CreateTempDir("cli_wwise_pcm");
            try
            {
                var opusTags = new[]
                {
                    ("opus_3039.wem", WwiseOpusExtractor.FormatTagOpusWem),
                    ("opus_3040.wem", WwiseOpusExtractor.FormatTagOpusNx),
                    ("opus_3041.wem", WwiseOpusExtractor.FormatTagOpus)
                };

                foreach (var (name, tag) in opusTags)
                {
                    string path = Path.Combine(tempDir, name);
                    File.WriteAllBytes(path, BuildWwiseOpusWem(tag, 1, 48000, preSkip, packets));
                    string outDir = Path.Combine(tempDir, "out_" + tag.ToString("X4"));
                    var stdout = new StringWriter();
                    var stderr = new StringWriter();
                    int code = CliRunner.Run(new[] { "middleware-export", path, "-o", outDir, "--decode-audio", "--no-metadata", "--format", "json" }, stdout, stderr);
                    Assert.Equal(CliRunner.ExitSuccess, code);
                    string[] wavs = Directory.GetFiles(outDir, "*.wav");
                    Assert.Single(wavs);
                    byte[] wavBytes = File.ReadAllBytes(wavs[0]);
                    AssertValidPcm16Wav(wavBytes, expectedChannels: 1, expectedSampleRate: 48000, requireNonSilent: true);
                }

                // Wwise XMA2 (0x0166) and XMA1 (0x0165 with XMA2 chunk)
                byte[] xmaPacket = BuildValidNonSilentXma2Packet(4);
                var xmaCases = new[]
                {
                    ("xma_0166.wem", BuildXma2Wem0166(1, 48000, new[] { xmaPacket })),
                    ("xma_0165.wem", BuildXma1WithXma2ChunkRifx(1, 48000, new[] { xmaPacket }))
                };

                foreach (var (name, bytes) in xmaCases)
                {
                    string path = Path.Combine(tempDir, name);
                    File.WriteAllBytes(path, bytes);
                    string outDir = Path.Combine(tempDir, "out_" + name);
                    var stdout = new StringWriter();
                    var stderr = new StringWriter();
                    int code = CliRunner.Run(new[] { "middleware-export", path, "-o", outDir, "--decode-audio", "--no-metadata", "--format", "json" }, stdout, stderr);
                    Assert.Equal(CliRunner.ExitSuccess, code);
                    string[] wavs = Directory.GetFiles(outDir, "*.wav");
                    Assert.Single(wavs);
                    AssertValidPcm16Wav(File.ReadAllBytes(wavs[0]), expectedChannels: 1, expectedSampleRate: 48000, requireNonSilent: true);
                }

                // Corrupt Opus packet must fail closed (non-zero exit, zero WAV files)
                byte[] corruptOpusPkt = new byte[] { 0xFF, 0xFE, 0xFD, 0xFC, 0x00, 0x01, 0x02 };
                string badOpusPath = Path.Combine(tempDir, "bad_opus.wem");
                File.WriteAllBytes(badOpusPath, BuildWwiseOpusWem(WwiseOpusExtractor.FormatTagOpusWem, 1, 48000, 312, new List<byte[]> { corruptOpusPkt }));
                string badOpusOut = Path.Combine(tempDir, "out_bad_opus");
                Assert.NotEqual(CliRunner.ExitSuccess, RunCli("middleware-export", badOpusPath, "-o", badOpusOut, "--decode-audio", "--no-metadata"));
                Assert.Empty(Directory.Exists(badOpusOut) ? Directory.GetFiles(badOpusOut, "*.wav") : Array.Empty<string>());

                // Corrupt XMA2 packet must fail closed (non-zero exit, zero WAV files)
                byte[] badXmaPkt = new byte[WwiseXma2Extractor.PacketSizeBytes];
                Array.Fill(badXmaPkt, (byte)0xFF);
                string badXmaPath = Path.Combine(tempDir, "bad_xma.wem");
                File.WriteAllBytes(badXmaPath, BuildXma2Wem0166(1, 48000, new[] { badXmaPkt }));
                string badXmaOut = Path.Combine(tempDir, "out_bad_xma");
                Assert.NotEqual(CliRunner.ExitSuccess, RunCli("middleware-export", badXmaPath, "-o", badXmaOut, "--decode-audio", "--no-metadata"));
                Assert.Empty(Directory.Exists(badXmaOut) ? Directory.GetFiles(badXmaOut, "*.wav") : Array.Empty<string>());
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Cpk_CrilaylaEncryptedUtf_CliInspectExport_AndSecurityRejection()
        {
            string tempDir = CreateTempDir("cpk_security");
            try
            {
                // 1) Bit-exact CRILAYLA roundtrip (repeating + random across > 64 KiB)
                byte[] rawPayload = new byte[128 * 1024];
                var rng = new Random(1337);
                for (int i = 0; i < rawPayload.Length; i += 2048)
                {
                    if ((i / 2048) % 2 == 0)
                    {
                        Array.Fill(rawPayload, (byte)((i / 2048) + 1), i, 2048);
                    }
                    else
                    {
                        rng.NextBytes(rawPayload.AsSpan(i, 2048));
                    }
                }

                byte[] crilayla = CriLaylaDecompressor.Compress(rawPayload);
                byte[] roundtrip = CriLaylaDecompressor.Decompress(crilayla);
                Assert.Equal(rawPayload, roundtrip);

                // Corrupt CRILAYLA: truncated bitstream fails closed
                byte[] truncated = new byte[CriLaylaDecompressor.HeaderSize + CriLaylaDecompressor.RawPrefixSize + 1];
                "CRILAYLA"u8.CopyTo(truncated.AsSpan(0, 8));
                BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(8, 4), 256u);
                BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(12, 4), 1u);
                Assert.Throws<InvalidDataException>(() => CriLaylaDecompressor.Decompress(truncated));

                // 2) Encrypted @UTF CPK inspect & export (both plain and content-XOR entry)
                byte[] plainEntry = Encoding.UTF8.GetBytes("CRIWARE_CPK_RAW_PAYLOAD_VERIFICATION_DATA_0123456789");
                byte[] cpkBytes = BuildSyntheticCpk(new[]
                {
                    ("audio/bgm", "song.bin", crilayla, (uint)rawPayload.Length),
                    ("data", "info.txt", plainEntry, (uint)plainEntry.Length)
                }, xorUtf: true);
                string cpkPath = Path.Combine(tempDir, "bundle.cpk");
                File.WriteAllBytes(cpkPath, cpkBytes);

                using (var fs = File.OpenRead(cpkPath))
                {
                    var info = CriwareCpkArchiveReader.Read(fs);
                    Assert.True(info.HeaderWasXorEncrypted);
                    Assert.True(info.TocWasXorEncrypted);
                    Assert.Equal(2, info.Entries.Count);
                    Assert.True(info.Entries[0].IsCompressed);
                }

                // CLI inspect JSON & text
                var insJson = new StringWriter();
                Assert.Equal(CliRunner.ExitSuccess, CliRunner.Run(new[] { "middleware-inspect", cpkPath, "--format", "json" }, insJson, new StringWriter()));
                using (var doc = JsonDocument.Parse(insJson.ToString()))
                {
                    var streams = doc.RootElement.GetProperty("resource").GetProperty("streams");
                    Assert.Equal(2, streams.GetArrayLength());
                }

                var insText = new StringWriter();
                Assert.Equal(CliRunner.ExitSuccess, CliRunner.Run(new[] { "middleware-inspect", cpkPath, "--format", "text" }, insText, new StringWriter()));
                Assert.Contains("audio/bgm/song.bin", insText.ToString(), StringComparison.Ordinal);

                // CLI export (decompressed)
                string cpkOut = Path.Combine(tempDir, "cpk_out");
                var expJson = new StringWriter();
                Assert.Equal(CliRunner.ExitSuccess, CliRunner.Run(new[] { "middleware-export", cpkPath, "-o", cpkOut, "--no-metadata", "--format", "json" }, expJson, new StringWriter()));
                Assert.Equal(rawPayload, File.ReadAllBytes(Path.Combine(cpkOut, "audio", "bgm", "song.bin")));
                Assert.Equal(plainEntry, File.ReadAllBytes(Path.Combine(cpkOut, "data", "info.txt")));

                // CLI raw export (nested subdirectories created safely; CRILAYLA payload stays compressed)
                string cpkRawOut = Path.Combine(tempDir, "cpk_raw_out");
                var rawExpJson = new StringWriter();
                Assert.Equal(CliRunner.ExitSuccess, CliRunner.Run(new[] { "middleware-export", cpkPath, "-o", cpkRawOut, "--raw", "--no-metadata", "--format", "json" }, rawExpJson, new StringWriter()));
                Assert.Equal(crilayla, File.ReadAllBytes(Path.Combine(cpkRawOut, "audio", "bgm", "song.bin")));
                Assert.Equal(plainEntry, File.ReadAllBytes(Path.Combine(cpkRawOut, "data", "info.txt")));

                // Optional content XOR key support
                const ulong contentKey = 0x1122334455667788UL;
                byte[] keyBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(keyBytes, contentKey);
                byte[] xoredEntry = (byte[])plainEntry.Clone();
                for (int i = 0; i < xoredEntry.Length; i++) xoredEntry[i] ^= keyBytes[i & 7];
                byte[] xorCpk = BuildSyntheticCpk(new[] { ("data", "secret.txt", xoredEntry, (uint)xoredEntry.Length) }, xorUtf: true);
                string xorCpkPath = Path.Combine(tempDir, "xor_content.cpk");
                File.WriteAllBytes(xorCpkPath, xorCpk);
                string xorOut = Path.Combine(tempDir, "xor_out");
                Assert.Equal(CliRunner.ExitSuccess, RunCli("middleware-export", xorCpkPath, "-o", xorOut, "--key", $"0x{contentKey:X}", "--no-metadata"));
                Assert.Equal(plainEntry, File.ReadAllBytes(Path.Combine(xorOut, "data", "secret.txt")));

                // 3) Corrupted @UTF header (starts with XOR signature 1F 9E F3 F5 but does not decrypt to @UTF)
                byte[] badUtfCpk = (byte[])cpkBytes.Clone();
                badUtfCpk[20] ^= 0xFF;
                using (var badMs = new MemoryStream(badUtfCpk, writable: false))
                {
                    Assert.Throws<InvalidDataException>(() => CriwareCpkArchiveReader.Read(badMs));
                }

                // 4) Strict path traversal / zip-slip / rooted / drive / UNC / null-byte / reserved device name rejection
                string[] maliciousPaths =
                {
                    "../escape.bin",
                    "sub/../../escape.bin",
                    "/etc/passwd",
                    "C:\\Windows\\win.ini",
                    "\\\\server\\share\\evil.bin",
                    "dir\0name/file.bin",
                    "CON.txt"
                };

                foreach (string badPath in maliciousPaths)
                {
                    var badEntry = new CriCpkEntry { Index = 0, Id = 0, Directory = string.Empty, FileName = badPath, FullPath = badPath, Offset = 0, FileSize = 4 };
                    Assert.Throws<InvalidDataException>(() => CriwareCpkArchiveReader.ValidateEntryPath(badEntry));
                    using var dst = new MemoryStream();
                    using var src = new MemoryStream(new byte[16]);
                    Assert.Throws<InvalidDataException>(() => CriwareCpkArchiveReader.ExtractEntryToStream(src, badEntry, dst));
                }

                // Malicious CPK archive via CLI middleware-export must fail closed and write zero files
                byte[] evilCpk = BuildSyntheticCpk(new[] { ("../../outside", "pwn.bin", plainEntry, (uint)plainEntry.Length) }, xorUtf: true);
                string evilPath = Path.Combine(tempDir, "evil.cpk");
                File.WriteAllBytes(evilPath, evilCpk);
                string evilOut = Path.Combine(tempDir, "evil_sandbox");
                Directory.CreateDirectory(evilOut);
                int evilCode = RunCli("middleware-export", evilPath, "-o", evilOut, "--no-metadata");
                Assert.NotEqual(CliRunner.ExitSuccess, evilCode);
                Assert.Empty(Directory.GetFiles(evilOut, "*", SearchOption.AllDirectories));
                Assert.False(File.Exists(Path.Combine(tempDir, "pwn.bin")));

                // Symlink escape guard verification via deterministic linkProbe
                string rootDir = Path.Combine(tempDir, "link_root");
                string targetPath = Path.Combine(rootDir, "linked_sub", "out.bin");
                bool linkSafe = SafePathValidator.TryValidateTargetWithinRoot(
                    rootDir,
                    targetPath,
                    out string? linkError,
                    candidate => string.Equals(Path.GetFileName(candidate), "linked_sub", StringComparison.OrdinalIgnoreCase)
                        ? new SymlinkProbeResult(true, true, Path.Combine(tempDir, "outside_dir"))
                        : new SymlinkProbeResult(false, false, null));
                Assert.False(linkSafe);
                Assert.NotNull(linkError);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void Usm_EncryptedHcaType1AndType56AndUsmXor_DemuxDecodeAndFailClosed()
        {
            string tempDir = CreateTempDir("usm_enc_hca");
            try
            {
                byte[] plainHca = BuildValidSyntheticHca(channels: 1, sampleRate: 48000, frameCount: 6, cipherType: 0);
                var refDecode = CriHcaDecoder.DecodeToWav(plainHca);
                Assert.True(refDecode.Success, refDecode.Diagnostic);

                // 1) Unencrypted USM regression (PCM WAV @SFA)
                byte[] pcmWav = refDecode.WavBytes!;
                byte[] plainUsm = BuildUsmWithAudio(pcmWav, usmXorKey: null, encFlag: false, audioCodec: 0);
                string plainUsmPath = Path.Combine(tempDir, "plain.usm");
                File.WriteAllBytes(plainUsmPath, plainUsm);
                string plainOut = Path.Combine(tempDir, "plain_out");
                Assert.Equal(CliRunner.ExitSuccess, RunCli("middleware-demux", plainUsmPath, "-o", plainOut, "--decode-audio", "--no-metadata"));
                Assert.Single(Directory.GetFiles(plainOut, "*.wav"));

                // 2) USM with encrypted HCA Type 1 (@SFA elementary layer only)
                byte[] encType1 = EncryptHca(plainHca, CriHcaCipher.CipherTypeDefault, keyCode: 0UL, subKey: 0);
                byte[] usmType1 = BuildUsmWithAudio(encType1, usmXorKey: null, encFlag: false, audioCodec: 2);
                string usmType1Path = Path.Combine(tempDir, "type1.usm");
                File.WriteAllBytes(usmType1Path, usmType1);

                string t1NoKeyOut = Path.Combine(tempDir, "t1_nokey");
                var t1NoKeyRes = CriUsmParser.DemuxStreams(new MemoryStream(usmType1), "type1.usm", t1NoKeyOut, new VideoStreamExtractionOptions { DecodeAudioToWav = true, WriteMetadataSidecar = false });
                Assert.False(t1NoKeyRes.Tracks.Single(t => t.Kind == VideoTrackKind.Audio).Extracted);

                string t1ProfilePath = Path.Combine(tempDir, "type1_profile.json");
                File.WriteAllText(t1ProfilePath, JsonSerializer.Serialize(new
                {
                    criwareHcaKeys = new[] { new { name = "t1", pattern = "type1.usm", keyCode = "0", cipherType = 1 } }
                }));
                string t1OkOut = Path.Combine(tempDir, "t1_ok");
                Assert.Equal(CliRunner.ExitSuccess, RunCli("middleware-demux", usmType1Path, "-o", t1OkOut, "--decode-audio", "--key-profile", t1ProfilePath, "--no-metadata"));
                Assert.Equal(refDecode.WavBytes, File.ReadAllBytes(Directory.GetFiles(t1OkOut, "*.wav").Single()));

                // 3) USM with encrypted HCA Type 56 + subKey (@SFA elementary layer only)
                const ulong hcaKey = 0x0F1E2D3C4B5A6978UL;
                const ushort hcaSubKey = 0x3377;
                byte[] encType56 = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, hcaKey, hcaSubKey);
                byte[] usmType56 = BuildUsmWithAudio(encType56, usmXorKey: null, encFlag: false, audioCodec: 2);
                string usmType56Path = Path.Combine(tempDir, "type56.usm");
                File.WriteAllBytes(usmType56Path, usmType56);

                string t56ProfilePath = Path.Combine(tempDir, "type56_profile.json");
                File.WriteAllText(t56ProfilePath, JsonSerializer.Serialize(new
                {
                    criwareHcaKeys = new[] { new { name = "t56", pattern = "type56.usm", keyCode = $"0x{hcaKey:X}", subKey = $"0x{hcaSubKey:X4}" } }
                }));

                string t56OkOut = Path.Combine(tempDir, "t56_ok");
                Assert.Equal(CliRunner.ExitSuccess, RunCli("middleware-demux", usmType56Path, "-o", t56OkOut, "--decode-audio", "--key-profile", t56ProfilePath, "--no-metadata"));
                Assert.Equal(refDecode.WavBytes, File.ReadAllBytes(Directory.GetFiles(t56OkOut, "*.wav").Single()));

                string t56WrongOut = Path.Combine(tempDir, "t56_wrong");
                int t56WrongCode = RunCli("middleware-demux", usmType56Path, "-o", t56WrongOut, "--decode-audio", "--key", "0x9999999999999999", "--hca-subkey", $"0x{hcaSubKey:X4}", "--no-metadata");
                Assert.NotEqual(CliRunner.ExitSuccess, t56WrongCode);
                Assert.Empty(Directory.Exists(t56WrongOut) ? Directory.GetFiles(t56WrongOut, "*.wav") : Array.Empty<string>());

                // 4) Dual-layer USM: USM payload XOR + encrypted HCA Type 56 + subKey
                byte[] usmDual = BuildUsmWithAudio(encType56, usmXorKey: hcaKey, encFlag: true, audioCodec: 2);
                string usmDualPath = Path.Combine(tempDir, "dual.usm");
                File.WriteAllBytes(usmDualPath, usmDual);

                string dualOkOut = Path.Combine(tempDir, "dual_ok");
                Assert.Equal(CliRunner.ExitSuccess, RunCli("middleware-demux", usmDualPath, "-o", dualOkOut, "--decode-audio", "--key", $"0x{hcaKey:X}", "--hca-subkey", $"0x{hcaSubKey:X4}", "--no-metadata"));
                Assert.Equal(refDecode.WavBytes, File.ReadAllBytes(Directory.GetFiles(dualOkOut, "*.wav").Single()));

                string dualWrongOut = Path.Combine(tempDir, "dual_wrong");
                Assert.NotEqual(CliRunner.ExitSuccess, RunCli("middleware-demux", usmDualPath, "-o", dualWrongOut, "--decode-audio", "--key", "0x1111222233334444", "--hca-subkey", $"0x{hcaSubKey:X4}", "--no-metadata"));
                Assert.Empty(Directory.Exists(dualWrongOut) ? Directory.GetFiles(dualWrongOut, "*.wav") : Array.Empty<string>());
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void ProjectAssociationService_LinksFmodWwiseCriware_AndCliInspectExposesAssociations()
        {
            const string eventGuid = "12345678-1234-5678-9abc-def012345678";
            var resources = new[]
            {
                new ExternalResourceDescriptor
                {
                    ResourceId = "fmod:Master.bank",
                    ModuleId = "fmod",
                    FormatId = FmodAudioModule.BankFormatId,
                    DisplayName = "Master",
                    Kind = ExternalResourceKind.AudioBank,
                    FilePath = "StreamingAssets/Audio/Master.bank",
                    RelativePath = "StreamingAssets/Audio/Master.bank",
                    Events = new[]
                    {
                        new ExternalEventDescriptor
                        {
                            Id = "evt_1",
                            Name = "MainThemeCue",
                            Path = "event:/BGM/MainTheme",
                            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["guid"] = "{" + eventGuid + "}" }
                        }
                    }
                },
                new ExternalResourceDescriptor
                {
                    ResourceId = "wwise:Battle.bnk",
                    ModuleId = "wwise",
                    FormatId = WwiseAudioModule.BnkFormatId,
                    DisplayName = "Battle",
                    Kind = ExternalResourceKind.AudioBank,
                    FilePath = "StreamingAssets/Wwise/Battle.bnk",
                    RelativePath = "StreamingAssets/Wwise/Battle.bnk",
                    Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["bankId"] = "987654321" },
                    Streams = new[]
                    {
                        new ExternalStreamDescriptor
                        {
                            Id = "wem_111",
                            Name = "HitSound",
                            Codec = "PCM",
                            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["mediaId"] = "44556677" }
                        }
                    }
                },
                new ExternalResourceDescriptor
                {
                    ResourceId = "criware:Sound.cpk",
                    ModuleId = "criware",
                    FormatId = CriwareAudioModule.CpkFormatId,
                    DisplayName = "Sound",
                    Kind = ExternalResourceKind.AudioArchive,
                    FilePath = "StreamingAssets/Cri/Sound.cpk",
                    RelativePath = "StreamingAssets/Cri/Sound.cpk",
                    Events = new[]
                    {
                        new ExternalEventDescriptor
                        {
                            Id = "cue_1",
                            Name = "BossIntroCue",
                            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["cueId"] = "70707" }
                        }
                    },
                    Streams = new[]
                    {
                        new ExternalStreamDescriptor
                        {
                            Id = "cpk_0000_0",
                            Name = "audio/bgm/boss.acb",
                            Codec = "ACB",
                            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["cpkFullPath"] = "audio/bgm/boss.acb" }
                        }
                    }
                }
            };

            var unityAssets = new[]
            {
                new ExternalUnityAssetReference
                {
                    AssetPath = "SceneRoot/AudioMgr/FmodEmitter",
                    AssetName = "FmodEmitter",
                    AssetType = nameof(MonoBehaviour),
                    PathId = 10,
                    GameObjectName = "AudioMgr",
                    ComponentPath = "SceneRoot/AudioMgr",
                    ReferencedStrings = new[] { eventGuid }
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "SceneRoot/MusicNode",
                    AssetName = "MainThemeCue",
                    AssetType = nameof(GameObject),
                    PathId = 11,
                    GameObjectName = "MainThemeCue",
                    ComponentPath = "SceneRoot/MusicNode",
                    ReferencedStrings = new[] { "MainThemeCue" }
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "SceneRoot/CombatAudio/WwiseTrigger",
                    AssetName = "WwiseTrigger",
                    AssetType = nameof(MonoBehaviour),
                    PathId = 20,
                    ReferencedIds = new[] { "44556677" }
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "SceneRoot/CriPlayer/AtomSource",
                    AssetName = "AtomSource",
                    AssetType = nameof(MonoBehaviour),
                    PathId = 30,
                    ReferencedStrings = new[] { "audio/bgm/boss.acb" },
                    ReferencedIds = new[] { "70707" }
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "SceneRoot/Unrelated",
                    AssetName = "UI",
                    AssetType = nameof(GameObject),
                    PathId = 99,
                    ReferencedStrings = new[] { "SomethingElse" }
                }
            };

            var service = new ExternalProjectAssociationService();
            var associations = service.Associate(resources, unityAssets);

            var fmodExact = associations.Single(a => a.ExternalResourcePath.EndsWith("Master.bank", StringComparison.OrdinalIgnoreCase) && a.UnityPathId == 10);
            Assert.True(fmodExact.IsExactMatch);
            Assert.Equal("exact-guid", fmodExact.MatchTier);

            var fmodHeuristic = associations.Single(a => a.ExternalResourcePath.EndsWith("Master.bank", StringComparison.OrdinalIgnoreCase) && a.UnityPathId == 11);
            Assert.False(fmodHeuristic.IsExactMatch);
            Assert.Equal("name-heuristic", fmodHeuristic.MatchTier);

            var wwiseExact = associations.Single(a => a.ExternalResourcePath.EndsWith("Battle.bnk", StringComparison.OrdinalIgnoreCase) && a.UnityPathId == 20);
            Assert.True(wwiseExact.IsExactMatch);
            Assert.Equal("exact-id", wwiseExact.MatchTier);

            var criExact = associations.Single(a => a.ExternalResourcePath.EndsWith("Sound.cpk", StringComparison.OrdinalIgnoreCase) && a.UnityPathId == 30);
            Assert.True(criExact.IsExactMatch);
            Assert.Equal("exact-path", criExact.MatchTier);
            Assert.DoesNotContain(associations, a => a.UnityPathId == 99);

            // Verify CLI middleware-inspect prints associations cleanly in both text and JSON
            string tempDir = CreateTempDir("cli_inspect_assoc");
            try
            {
                byte[] plainEntry = Encoding.UTF8.GetBytes("data");
                string cpkPath = Path.Combine(tempDir, "Sound.cpk");
                File.WriteAllBytes(cpkPath, BuildSyntheticCpk(new[] { ("audio/bgm", "boss.acb", plainEntry, (uint)plainEntry.Length) }, xorUtf: false));

                var customRegistry = ExternalMiddlewareRegistry.CreateEmpty();
                customRegistry.Register(new StubAssociatingCriwareModule(new[] { fmodExact, criExact }));
                var useCases = new ExternalMiddlewareUseCases(customRegistry);

                var stdoutText = new StringWriter();
                var stderrText = new StringWriter();
                Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { cpkPath, "--format", "text" }, stdoutText, stderrText, useCases, default, out int textCode));
                Assert.Equal(CliRunner.ExitSuccess, textCode);
                string textOut = stdoutText.ToString();
                Assert.Contains("Associations (2):", textOut, StringComparison.Ordinal);
                Assert.Contains("[exact:exact-guid]", textOut, StringComparison.Ordinal);
                Assert.Contains("[exact:exact-path]", textOut, StringComparison.Ordinal);

                var stdoutJson = new StringWriter();
                var stderrJson = new StringWriter();
                Assert.True(CliExternalMiddlewareCommands.TryDispatch("middleware-inspect", new[] { cpkPath, "--format", "json" }, stdoutJson, stderrJson, useCases, default, out int jsonCode));
                Assert.Equal(CliRunner.ExitSuccess, jsonCode);
                using var doc = JsonDocument.Parse(stdoutJson.ToString());
                var assocArr = doc.RootElement.GetProperty("resource").GetProperty("associations");
                Assert.Equal(2, assocArr.GetArrayLength());
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        private sealed class StubAssociatingCriwareModule : IExternalMiddlewareModule, IExternalResourceDetector, IExternalContainerReader
        {
            private readonly IReadOnlyList<ExternalProjectAssociation> _associations;
            public StubAssociatingCriwareModule(IReadOnlyList<ExternalProjectAssociation> associations) => _associations = associations;

            public string ModuleId => "criware";
            public string DisplayName => "Stub";
            public ExternalModuleCapability Capabilities => ExternalModuleCapability.Detection | ExternalModuleCapability.ContainerInspection;
            public IReadOnlyCollection<string> SupportedExtensions => new[] { ".cpk" };
            public ExternalModuleLicenseInfo LicenseInfo => new("Stub", "MIT", true, false, "test");
            public IExternalResourceDetector? Detector => this;
            public IExternalContainerReader? ContainerReader => this;
            public IExternalAudioDecoder? AudioDecoder => null;
            public IExternalResourcePreviewer? Previewer => null;
            public IExternalResourceExporter? Exporter => null;

            public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
            {
                if (!input.Extension.Equals(".cpk", StringComparison.OrdinalIgnoreCase))
                {
                    return ExternalDetectionResult.NoMatch("criware");
                }

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = "criware",
                    FormatId = CriwareAudioModule.CpkFormatId,
                    DisplayName = "Sound",
                    Kind = ExternalResourceKind.AudioArchive,
                    Confidence = 1.0,
                    MatchedByExtension = true
                };
            }

            public bool CanRead(ExternalDiscoveryInput input) => input.Extension.Equals(".cpk", StringComparison.OrdinalIgnoreCase);

            public ExternalContainerReadResult ReadContainer(ExternalDiscoveryInput input, ExternalResourceLimits? limits = null, System.Threading.CancellationToken cancellationToken = default)
            {
                return new ExternalContainerReadResult
                {
                    Success = true,
                    Resource = new ExternalResourceDescriptor
                    {
                        ResourceId = "criware:Sound.cpk",
                        ModuleId = "criware",
                        FormatId = CriwareAudioModule.CpkFormatId,
                        DisplayName = "Sound",
                        Kind = ExternalResourceKind.AudioArchive,
                        FilePath = input.FilePath,
                        FileSizeBytes = input.FileSizeBytes,
                        DetectionConfidence = 1.0,
                        Associations = _associations
                    }
                };
            }
        }

        private static int RunCli(params string[] args)
        {
            return CliRunner.Run(args, new StringWriter(), new StringWriter());
        }

        private static void AssertValidPcm16Wav(byte[] wavBytes, int expectedChannels, int expectedSampleRate, bool requireNonSilent)
        {
            Assert.True(wavBytes.Length > 44);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wavBytes, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wavBytes, 8, 4));

            int pos = 12;
            ushort format = 0;
            ushort channels = 0;
            uint sampleRate = 0;
            ushort bits = 0;
            int dataOffset = -1;
            int dataSize = 0;
            while (pos + 8 <= wavBytes.Length)
            {
                string id = Encoding.ASCII.GetString(wavBytes, pos, 4);
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
                pos += 8;
                if (id == "fmt " && size >= 16)
                {
                    format = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos, 2));
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos + 2, 2));
                    sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
                    bits = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos + 14, 2));
                }
                else if (id == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(size, wavBytes.Length - pos);
                }
                pos += size + (size & 1);
            }

            Assert.Equal(1, format);
            Assert.Equal(expectedChannels, channels);
            Assert.Equal((uint)expectedSampleRate, sampleRate);
            Assert.Equal(16, bits);
            Assert.True(dataOffset > 0 && dataSize >= 2);

            if (requireNonSilent)
            {
                bool nonZero = false;
                for (int i = dataOffset; i + 1 < dataOffset + dataSize; i += 2)
                {
                    if (BinaryPrimitives.ReadInt16LittleEndian(wavBytes.AsSpan(i, 2)) != 0)
                    {
                        nonZero = true;
                        break;
                    }
                }
                Assert.True(nonZero, "Expected non-silent PCM16 WAV samples.");
            }
        }

        private static byte[] BuildSyntheticCpk((string Dir, string File, byte[] Data, uint ExtractSize)[] entries, bool xorUtf)
        {
            const uint contentOffset = 0x800;
            long cur = 0;
            var tocRows = new List<object[]>(entries.Length);
            var payloadMs = new MemoryStream();
            for (int i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                tocRows.Add(new object[] { e.Dir, e.File, (uint)i, (ulong)cur, (uint)e.Data.Length, e.ExtractSize });
                payloadMs.Write(e.Data);
                long pad = (0x800 - (payloadMs.Length % 0x800)) % 0x800;
                if (pad > 0) payloadMs.Write(new byte[pad]);
                cur = payloadMs.Length;
            }

            byte[] content = payloadMs.ToArray();
            ulong tocOffset = (ulong)(contentOffset + content.Length);
            byte[] tocUtf = BuildUtfTable("CpkTocInfo", new (string, byte)[]
            {
                ("DirName", 0x5A), ("FileName", 0x5A), ("ID", 0x54), ("FileOffset", 0x56), ("FileSize", 0x54), ("ExtractSize", 0x54)
            }, tocRows);
            if (xorUtf) CriwareCpkArchiveReader.TransformUtfXorInPlace(tocUtf);
            byte[] tocChunk = WrapCpkChunk("TOC ", tocUtf);

            byte[] hdrUtf = BuildUtfTable("CpkHeader", new (string, byte)[]
            {
                ("TocOffset", 0x56), ("TocSize", 0x56), ("ContentOffset", 0x56), ("ContentSize", 0x56), ("Files", 0x54), ("Align", 0x52), ("CpkMode", 0x54)
            }, new[] { new object[] { tocOffset, (ulong)tocChunk.Length, (ulong)contentOffset, (ulong)content.Length, (uint)entries.Length, (ushort)2048, 1u } });
            if (xorUtf) CriwareCpkArchiveReader.TransformUtfXorInPlace(hdrUtf);
            byte[] hdrChunk = WrapCpkChunk("CPK ", hdrUtf);

            using var ms = new MemoryStream();
            ms.Write(hdrChunk);
            if (ms.Length < contentOffset) ms.Write(new byte[contentOffset - ms.Length]);
            ms.Write(content);
            ms.Write(tocChunk);
            return ms.ToArray();
        }

        private static byte[] WrapCpkChunk(string fourCc, byte[] payload)
        {
            byte[] buf = new byte[16 + payload.Length];
            Encoding.ASCII.GetBytes(fourCc, buf.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0xFFu);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), (ulong)payload.Length);
            payload.CopyTo(buf, 16);
            return buf;
        }

        private static byte[] BuildUsmWithAudio(byte[] audioPayload, ulong? usmXorKey, bool encFlag, uint audioCodec)
        {
            using var ms = new MemoryStream();
            byte[] dirUtf = BuildUtfTable("CRIUSF_DIR_STREAM", new (string, byte)[]
            {
                ("stmid", 0x54), ("filename", 0x5A), ("filesize", 0x54), ("fmtver", 0x54)
            }, new[] { new object[] { 0x40534641u, "audio.hca", (uint)audioPayload.Length, 1u } });
            WriteUsmChunk(ms, "CRID", 0, 1, dirUtf);

            var audioCols = encFlag
                ? new (string, byte)[] { ("audio_codec", 0x54), ("sampling_rate", 0x54), ("num_channels", 0x54), ("enc_type", 0x50) }
                : new (string, byte)[] { ("audio_codec", 0x54), ("sampling_rate", 0x54), ("num_channels", 0x54) };
            object[] audioRow = encFlag
                ? new object[] { audioCodec, 48000u, 1u, (byte)1 }
                : new object[] { audioCodec, 48000u, 1u };
            WriteUsmChunk(ms, "@SFA", 0, 1, BuildUtfTable("AUDIO_HDRINFO", audioCols, new[] { audioRow }));

            byte[] chunkData = (byte[])audioPayload.Clone();
            if (usmXorKey.HasValue)
            {
                CriUsmCipher.TransformAudioPayloadInPlace(chunkData, usmXorKey.Value);
            }

            WriteUsmChunk(ms, "@SFA", 0, 0, chunkData);
            return ms.ToArray();
        }

        private static void WriteUsmChunk(Stream s, string fourCc, byte chNo, byte dataType, byte[] payload)
        {
            Span<byte> hdr = stackalloc byte[32];
            hdr.Clear();
            Encoding.ASCII.GetBytes(fourCc, hdr.Slice(0, 4));
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(4, 4), (uint)(24 + payload.Length));
            hdr[9] = 0x18;
            hdr[12] = chNo;
            hdr[15] = dataType;
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(20, 4), 1000);
            s.Write(hdr);
            s.Write(payload);
        }

        private static byte[] BuildUtfTable(string tableName, (string Name, byte Type)[] cols, IReadOnlyList<object[]> rows)
        {
            var strBuf = new MemoryStream();
            var strOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint Intern(string s)
            {
                if (strOffsets.TryGetValue(s, out uint off)) return off;
                off = (uint)strBuf.Length;
                strOffsets[s] = off;
                byte[] b = Encoding.UTF8.GetBytes(s);
                strBuf.Write(b);
                strBuf.WriteByte(0);
                return off;
            }

            Intern("<NULL>");
            uint tableNameOff = Intern(tableName);
            uint[] colNameOffs = cols.Select(c => Intern(c.Name)).ToArray();

            var rowMs = new MemoryStream();
            Span<byte> tmp = stackalloc byte[8];
            foreach (var row in rows)
            {
                for (int c = 0; c < cols.Length; c++)
                {
                    byte t = (byte)(cols[c].Type & 0x0F);
                    object v = row[c];
                    switch (t)
                    {
                        case 0: rowMs.WriteByte((byte)v); break;
                        case 2: BinaryPrimitives.WriteUInt16BigEndian(tmp, (ushort)v); rowMs.Write(tmp.Slice(0, 2)); break;
                        case 4: BinaryPrimitives.WriteUInt32BigEndian(tmp, (uint)v); rowMs.Write(tmp.Slice(0, 4)); break;
                        case 6: BinaryPrimitives.WriteUInt64BigEndian(tmp, (ulong)v); rowMs.Write(tmp); break;
                        case 0xA: BinaryPrimitives.WriteUInt32BigEndian(tmp, Intern((string)v)); rowMs.Write(tmp.Slice(0, 4)); break;
                    }
                }
            }

            var schemaMs = new MemoryStream();
            Span<byte> offBuf = stackalloc byte[4];
            for (int c = 0; c < cols.Length; c++)
            {
                schemaMs.WriteByte(cols[c].Type);
                BinaryPrimitives.WriteUInt32BigEndian(offBuf, colNameOffs[c]);
                schemaMs.Write(offBuf);
            }

            byte[] schemaBytes = schemaMs.ToArray();
            byte[] rowBytes = rowMs.ToArray();
            byte[] strBytes = strBuf.ToArray();
            ushort rowLen = rows.Count > 0 ? (ushort)(rowBytes.Length / rows.Count) : (ushort)0;

            uint rowsOffset = 24u + (uint)schemaBytes.Length;
            uint strOffset = rowsOffset + (uint)rowBytes.Length;
            uint dataOffset = strOffset + (uint)strBytes.Length;

            byte[] result = new byte[8 + dataOffset];
            "@UTF"u8.CopyTo(result);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), rowsOffset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12, 4), strOffset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16, 4), dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20, 4), tableNameOff);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(24, 2), (ushort)cols.Length);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(26, 2), rowLen);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(28, 4), (uint)rows.Count);
            schemaBytes.CopyTo(result, 32);
            rowBytes.CopyTo(result, 8 + (int)rowsOffset);
            strBytes.CopyTo(result, 8 + (int)strOffset);
            return result;
        }

        private static (ushort PreSkip, List<byte[]> Packets) UnpackOpusFixture(string base64)
        {
            byte[] blob = Convert.FromBase64String(base64);
            ushort preSkip = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(0, 2));
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(2, 2));
            int pos = 4;
            var list = new List<byte[]>(count);
            for (int i = 0; i < count; i++)
            {
                ushort len = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(pos, 2));
                pos += 2;
                byte[] pkt = new byte[len];
                Buffer.BlockCopy(blob, pos, pkt, 0, len);
                pos += len;
                list.Add(pkt);
            }

            return (preSkip, list);
        }

        private static byte[] BuildWwiseOpusWem(ushort formatTag, int channels, int sampleRate, ushort preSkip, List<byte[]> packets)
        {
            using var dataMs = new MemoryStream();
            using var seekMs = new MemoryStream();
            long rawSamples = 0;
            Span<byte> u16 = stackalloc byte[2];
            Span<byte> u32 = stackalloc byte[4];

            foreach (var pkt in packets)
            {
                rawSamples += WwiseOpusExtractor.GetOpusPacketSamples48k(pkt);
                if (formatTag == WwiseOpusExtractor.FormatTagOpusWem)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)pkt.Length);
                    seekMs.Write(u16);
                    dataMs.Write(pkt);
                }
                else if (formatTag == WwiseOpusExtractor.FormatTagOpusNx)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)pkt.Length);
                    dataMs.Write(u32);
                    BinaryPrimitives.WriteUInt32BigEndian(u32, 0u);
                    dataMs.Write(u32);
                    dataMs.Write(pkt);
                }
                else
                {
                    BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)pkt.Length);
                    dataMs.Write(u16);
                    dataMs.Write(pkt);
                }
            }

            uint audible = (uint)Math.Max(0L, rawSamples - preSkip);
            byte[] fmt = new byte[40];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), formatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), preSkip);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), audible);

            var chunks = new List<(string Tag, byte[] Payload)> { ("fmt ", fmt) };
            if (seekMs.Length > 0) chunks.Add(("seek", seekMs.ToArray()));
            chunks.Add(("data", dataMs.ToArray()));
            return AssembleRiffWave(littleEndian: true, chunks);
        }

        private static byte[] BuildValidNonSilentXma2Packet(int frameCount)
        {
            uint prefix20 = ((1u << 22) | (1u << 19) | (88u << 12) | (1u << 11)) >> 3;
            var sb = new StringBuilder(1024);
            sb.Append('1');
            sb.Append("1011000");
            while (sb.Length < 1000) sb.Append("1110");
            string frameTail = sb.ToString(0, 973) + "1";

            byte[] pkt = new byte[WwiseXma2Extractor.PacketSizeBytes];
            var bw = new MsbBitWriter(pkt);
            bw.WriteBits((uint)frameCount, 6);
            bw.WriteBits(0u, 15);
            bw.WriteBits(1u, 3);
            bw.WriteBits(0u, 8);
            for (int f = 0; f < frameCount; f++)
            {
                int frameStart = bw.BitPos;
                bw.WriteBits(0u, 15);
                bw.WriteBits(prefix20, 20);
                for (int i = 0; i < frameTail.Length; i++) bw.WriteBits(frameTail[i] == '1' ? 1u : 0u, 1);
                bw.PatchBits(frameStart, (uint)(bw.BitPos - frameStart), 15);
            }

            bw.WriteBits(0x7FFFu, 15);
            return pkt;
        }

        private static byte[] BuildXma2Wem0166(int channels, int sampleRate, byte[][] packets)
        {
            byte[] data = new byte[packets.Length * WwiseXma2Extractor.PacketSizeBytes];
            for (int i = 0; i < packets.Length; i++)
            {
                Buffer.BlockCopy(packets[i], 0, data, i * WwiseXma2Extractor.PacketSizeBytes, WwiseXma2Extractor.PacketSizeBytes);
            }

            uint samplesEncoded = (uint)(packets.Length * 4 * 512);
            byte[] fmt = new byte[52];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), WwiseXma2Extractor.FormatTagXma2);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 34);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), (ushort)((channels + 1) / 2));
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(20, 4), channels == 1 ? 4u : 3u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), samplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(28, 4), 2048u);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(36, 4), samplesEncoded);
            fmt[49] = 4;
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(50, 2), (ushort)packets.Length);

            return AssembleRiffWave(littleEndian: true, new List<(string, byte[])> { ("fmt ", fmt), ("data", data) });
        }

        private static byte[] BuildXma1WithXma2ChunkRifx(int channels, int sampleRate, byte[][] packets)
        {
            byte[] data = new byte[packets.Length * WwiseXma2Extractor.PacketSizeBytes];
            for (int i = 0; i < packets.Length; i++)
            {
                Buffer.BlockCopy(packets[i], 0, data, i * WwiseXma2Extractor.PacketSizeBytes, WwiseXma2Extractor.PacketSizeBytes);
            }

            uint playLen = (uint)(packets.Length * 4 * 512);
            byte[] fmt = new byte[18];
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(0, 2), WwiseXma2Extractor.FormatTagXma1);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(fmt.AsSpan(8, 4), 16000u);
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(12, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16BigEndian(fmt.AsSpan(14, 2), 16);

            byte[] xma2 = new byte[34];
            xma2[0] = 4;
            xma2[1] = (byte)((channels + 1) / 2);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(12, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(16, 4), 2048u);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(24, 4), playLen);
            BinaryPrimitives.WriteUInt32BigEndian(xma2.AsSpan(28, 4), (uint)packets.Length);
            BinaryPrimitives.WriteUInt16BigEndian(xma2.AsSpan(32, 2), channels == 1 ? (ushort)4 : (ushort)3);

            return AssembleRiffWave(littleEndian: false, new List<(string, byte[])> { ("fmt ", fmt), ("XMA2", xma2), ("data", data) });
        }

        private static byte[] AssembleRiffWave(bool littleEndian, List<(string Tag, byte[] Payload)> chunks)
        {
            using var body = new MemoryStream();
            body.Write("WAVE"u8);
            foreach (var (tag, payload) in chunks)
            {
                body.Write(Encoding.ASCII.GetBytes(tag));
                WriteU32(body, (uint)payload.Length, littleEndian);
                body.Write(payload);
                if ((payload.Length & 1) != 0) body.WriteByte(0);
            }

            byte[] bodyBytes = body.ToArray();
            using var outMs = new MemoryStream(8 + bodyBytes.Length);
            outMs.Write(littleEndian ? "RIFF"u8 : "RIFX"u8);
            WriteU32(outMs, (uint)bodyBytes.Length, littleEndian);
            outMs.Write(bodyBytes);
            return outMs.ToArray();
        }

        private static byte[] BuildValidSyntheticHca(int channels, int sampleRate, uint frameCount, ushort cipherType)
        {
            int frameSize = Math.Max(256, channels * 256);
            using var hdrMs = new MemoryStream();
            hdrMs.Write("HCA\0"u8);
            WriteU16Be(hdrMs, 0x0200);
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
            ushort headerCrc = CriHcaCipher.ComputeCrc16(headerBytes.AsSpan(0, headerSize - 2));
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
                    bw.WriteBits((uint)sfs[i], 6);
                }
                if (isStereoSecondary) { for (int sf = 0; sf < 8; sf++) bw.WriteBits(6, 4); }
                else if (hfrGroups > 0) { for (int g = 0; g < hfrGroups; g++) bw.WriteBits(35, 6); }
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
                    for (int i = 0; i < codedCounts[c]; i++)
                    {
                        int res = resolutions[c][i];
                        if (res == 0) continue;
                        int amp = res < 8 ? 1 : Math.Max(1, 1 << Math.Max(0, res - 6));
                        int qVal = i == 3 ? (((sf + frameIndex + c) & 1) == 0 ? amp : -amp) : 0;
                        if (res < 8)
                        {
                            bw.WriteBits((uint)CriHcaTables.QuantizeSpectrumValue[res][qVal + 8], CriHcaTables.QuantizeSpectrumBits[res][qVal + 8]);
                        }
                        else
                        {
                            int magBits = CriHcaTables.QuantizedSpectrumMaxBits[res] - 1;
                            bw.WriteBits((uint)Math.Abs(qVal), magBits);
                            if (qVal != 0) bw.WriteBits(qVal < 0 ? 1u : 0u, 1);
                        }
                    }
                }
            }

            ushort crc = CriHcaCipher.ComputeCrc16(frame.AsSpan(0, frameSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frameSize - 2, 2), crc);
            return frame;
        }

        private static byte[] EncryptHca(byte[] plainHca, ushort cipherType, ulong keyCode, ushort subKey)
        {
            Assert.True(CriHcaInspector.TryInspect(plainHca, 0, out var hdr, out _) && hdr != null);
            byte[] encrypted = (byte[])plainHca.Clone();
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
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(ciphPos + 4, 2), cipherType);
            ushort newHdrCrc = CriHcaCipher.ComputeCrc16(encrypted.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(headerSize - 2, 2), newHdrCrc);

            byte[] encTable = CriHcaCipher.BuildEncryptionTable(cipherType, keyCode, subKey);
            for (uint f = 0; f < hdr.FrameCount; f++)
            {
                CriHcaCipher.EncryptFrameInPlace(encrypted.AsSpan(headerSize + (int)f * hdr.FrameSize, hdr.FrameSize), encTable);
            }

            return encrypted;
        }

        private static void WriteEncryptedFmodBank(string path, int pcmByteLength, byte[] keyBytes, FmodFsbCipherMode mode)
        {
            uint sampleCount = (uint)(pcmByteLength / 2);
            byte[] nameBytes = Encoding.UTF8.GetBytes("enc_cli_pcm\0");
            int nameTableSize = 4 + nameBytes.Length;
            int sampleHeaderSize = 8;

            byte[] fsbHeader = new byte[60 + sampleHeaderSize + nameTableSize];
            "FSB5"u8.CopyTo(fsbHeader);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(12, 4), (uint)sampleHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(16, 4), (uint)nameTableSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(20, 4), (uint)pcmByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);
            ulong packed = (8UL << 1) | ((ulong)sampleCount << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(fsbHeader.AsSpan(60, 8), packed);
            BinaryPrimitives.WriteUInt32LittleEndian(fsbHeader.AsSpan(68, 4), 4u);
            nameBytes.CopyTo(fsbHeader, 72);

            uint sndSize = (uint)(fsbHeader.Length + pcmByteLength);
            uint riffSize = 4u + 8u + sndSize;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            Span<byte> hdr = stackalloc byte[20];
            "RIFF"u8.CopyTo(hdr.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), riffSize);
            "FEV "u8.CopyTo(hdr.Slice(8, 4));
            "SND "u8.CopyTo(hdr.Slice(12, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), sndSize);
            fs.Write(hdr);

            long fsbPos = 0;
            FmodFsb5Cipher.EncryptInPlace(fsbHeader, keyBytes, mode, baseOffset: fsbPos);
            fs.Write(fsbHeader);
            fsbPos += fsbHeader.Length;

            byte[] pcm = new byte[pcmByteLength];
            for (int i = 0; i < pcmByteLength / 2; i++)
            {
                short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 16000.0);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
            }
            FmodFsb5Cipher.EncryptInPlace(pcm, keyBytes, mode, baseOffset: fsbPos);
            fs.Write(pcm);
        }

        private static void WriteU16Be(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteU32Be(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteU32(Stream s, uint v, bool littleEndian)
        {
            Span<byte> b = stackalloc byte[4];
            if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            else BinaryPrimitives.WriteUInt32BigEndian(b, v);
            s.Write(b);
        }

        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }

        private sealed class MsbBitWriter
        {
            private readonly byte[] _buf;
            public int BitPos { get; private set; }
            public MsbBitWriter(byte[] buf) => _buf = buf;

            public void WriteBits(uint value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (((value >> i) & 1u) != 0)
                    {
                        _buf[BitPos >> 3] |= (byte)(1 << (7 - (BitPos & 7)));
                    }
                    BitPos++;
                }
            }

            public void PatchBits(int startBit, uint value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    int bp = startBit + i;
                    byte mask = (byte)(1 << (7 - (bp & 7)));
                    if (((value >> (count - 1 - i)) & 1u) != 0) _buf[bp >> 3] |= mask;
                    else _buf[bp >> 3] &= (byte)~mask;
                }
            }
        }
    }
}
