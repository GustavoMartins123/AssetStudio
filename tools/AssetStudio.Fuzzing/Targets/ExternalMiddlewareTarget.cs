#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Fuzzing.Engine;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Fuzzes external audio, video, and archive middleware parsers and bounded decoders:
    /// CRI HCA (cipher + decoder), CRI CPK (+ CRILAYLA + XOR UTF), FMOD Bank/FSB5 (plain + XOR encrypted),
    /// Wwise WEM, Wwise Opus (extractor + packet framing validator + bounded PCM decoder),
    /// Wwise XMA2 (extractor + packet bitstream validator + bounded PCM decoder), and CRI USM (inspect + cipher + demux).
    /// </summary>
    public sealed class ExternalMiddlewareTarget : IFuzzTarget
    {
        private const int MaxInputSize = 256 * 1024;
        private const long MaxDecodedOutputBytes = 256 * 1024;
        private const double MaxDecodeDurationSeconds = 0.5;
        private const ulong FuzzHcaKey = 0x0123456789ABCDEFUL;
        private const ulong FuzzUsmKey = 0x1122334455667788UL;
        private static readonly byte[] FuzzFmodXorKey = "FuzzSecretKey123"u8.ToArray();

        private static readonly ExternalResourceLimits FuzzLimits = new()
        {
            MaxNestingDepth = 8,
            MaxDecompressedBytes = 2 * 1024 * 1024,
            MaxDecompressionRatio = 100.0,
            MaxContainerSizeBytes = MaxInputSize,
            MaxEntryCount = 256,
            MaxMediaDurationSeconds = 5.0
        };

        private static readonly ExternalMiddlewareKeyProfileSet FuzzKeyProfiles = new(
            criwareHcaKeys: new[]
            {
                new CriwareHcaKeyProfile { Name = "fuzz_hca_56", KeyCode = FuzzHcaKey, SubKey = 0x1234, CipherType = 56 },
                new CriwareHcaKeyProfile { Name = "fuzz_hca_1", KeyCode = 0, CipherType = 1 }
            },
            fmodFsbKeys: new[]
            {
                new FmodFsbKeyProfile { Name = "fuzz_fmod_xor", RawKeyBytes = FuzzFmodXorKey, CipherMode = FmodFsbCipherMode.Auto },
                new FmodFsbKeyProfile { Name = "fuzz_fmod_plain", RawKeyBytes = FuzzFmodXorKey, CipherMode = FmodFsbCipherMode.PlainXor }
            });

        public string Name => "external-middleware";
        public string Description => "CRI HCA/CPK/USM, FMOD FSB5/FEV (+XOR), Wwise WEM/Opus/XMA2 parsers and bounded decoders";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 4,
            PreferBigEndian = false,
            MaxInputBytes = MaxInputSize,
            Dictionary = Dictionaries.ExternalMiddleware
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            yield return new NamedSeed("cri_hca_plain", BuildHcaSeed(cipherType: 0));
            yield return new NamedSeed("cri_hca_type1_encrypted", BuildHcaSeed(cipherType: 1));
            yield return new NamedSeed("cri_hca_type56_encrypted", BuildHcaSeed(cipherType: 56));
            yield return new NamedSeed("cri_cpk_minimal", BuildCpkSeed());
            yield return new NamedSeed("cri_crilayla_compressed", BuildCrilaylaSeed());
            yield return new NamedSeed("fmod_fsb5_pcm16", BuildFsb5Seed(xorEncrypted: false));
            yield return new NamedSeed("fmod_fsb5_xor_encrypted", BuildFsb5Seed(xorEncrypted: true));
            yield return new NamedSeed("fmod_riff_fev", BuildRiffFevSeed());
            yield return new NamedSeed("wwise_wem_pcm16", BuildWemPcmSeed());
            yield return new NamedSeed("wwise_wem_opus_0x3039", BuildWemOpusSeed(0x3039));
            yield return new NamedSeed("wwise_wem_opus_0x3040", BuildWemOpusSeed(0x3040));
            yield return new NamedSeed("wwise_wem_opus_0x3041", BuildWemOpusSeed(0x3041));
            yield return new NamedSeed("wwise_wem_xma2_0x0166", BuildWemXma2Seed());
            yield return new NamedSeed("cri_usm_plain", BuildUsmSeed(encrypted: false));
            yield return new NamedSeed("cri_usm_encrypted", BuildUsmSeed(encrypted: true));
        }

        public byte[] Generate(FuzzRng rng)
        {
            byte[] seed = rng.Next(10) switch
            {
                0 => BuildHcaSeed((ushort)rng.Pick(new[] { 0, 1, 56 })),
                1 => BuildCpkSeed(),
                2 => BuildCrilaylaSeed(),
                3 => BuildFsb5Seed(rng.NextBool()),
                4 => BuildRiffFevSeed(),
                5 => BuildWemPcmSeed(),
                6 => BuildWemOpusSeed((ushort)rng.Pick(new[] { 0x3039, 0x3040, 0x3041 })),
                7 => BuildWemXma2Seed(),
                8 => BuildUsmSeed(rng.NextBool()),
                _ => RandomMiddlewareBlob(rng)
            };

            if (seed.Length > 8 && rng.Chance(50))
            {
                int flips = rng.Next(1, 5);
                for (int i = 0; i < flips; i++)
                {
                    int pos = rng.Next(4, seed.Length);
                    seed[pos] ^= (byte)rng.Next(1, 256);
                }
            }
            return seed;
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            if (data.Length == 0)
            {
                return "empty";
            }

            if (data.Length > MaxInputSize)
            {
                throw new InvalidDataException($"ExternalMiddleware fuzz input exceeds {MaxInputSize} bytes.");
            }

            bool dispatchedByMagic = false;

            if (IsHcaMagic(data))
            {
                dispatchedByMagic = true;
                FuzzCriHca(data, fb);
            }

            if (CriwareCpkArchiveReader.IsCpkArchive(data)
                || CriLaylaDecompressor.IsCrilayla(data)
                || CriwareCpkArchiveReader.IsXorEncryptedUtf(data))
            {
                dispatchedByMagic = true;
                FuzzCriCpkAndCrilayla(data, fb);
            }

            if (FmodBankParser.HasFsb5Signature(data) || FmodBankParser.HasRiffFevSignature(data))
            {
                dispatchedByMagic = true;
                FuzzFmod(data, fb);
            }

            if (WwiseWemParser.HasRiffWaveSignature(data))
            {
                dispatchedByMagic = true;
                FuzzWwiseAll(data, fb);
            }

            if (CriUsmParser.IsUsmHeader(data) || HasUsmChunkMagic(data))
            {
                dispatchedByMagic = true;
                FuzzCriUsm(data, fb);
            }

            if (!dispatchedByMagic)
            {
                // Always probe encrypted FMOD XOR key matching and deterministic bucket dispatch so
                // encrypted or arbitrarily mutated payloads reach every middleware parser.
                switch (data[0] % 7)
                {
                    case 0: FuzzCriHca(data, fb); break;
                    case 1: FuzzCriCpkAndCrilayla(data, fb); break;
                    case 2: FuzzFmod(data, fb); break;
                    case 3: FuzzWwiseAll(data, fb); break;
                    case 4: FuzzOpusPacketsDirectly(data, fb); break;
                    case 5: FuzzXma2PacketsDirectly(data, fb); break;
                    default: FuzzCriUsm(data, fb); break;
                }
            }

            return fb.ToString();
        }

        private static void FuzzCriHca(byte[] data, Feedback fb)
        {
            _ = CriHcaCipher.ComputeCrc16(data);

            ushort cipherType = data.Length > 0 ? (ushort)(data[0] % 3 == 0 ? 56 : (data[0] % 3 == 1 ? 1 : 0)) : (ushort)0;
            byte[] decTable = CriHcaCipher.BuildDecryptionTable(cipherType, FuzzHcaKey, 0x1234);
            if (data.Length >= 8)
            {
                byte[] frameCopy = data.Length <= 512 ? (byte[])data.Clone() : data[..512];
                _ = CriHcaCipher.TryDecryptFrameInPlace(frameCopy, decTable, out _);
            }

            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                bool ok = CriHcaInspector.TryInspect(ms, awbSubkey: 0x1234, out var header, out _);
                fb.Add("hca:insp=" + ok);
                if (ok && header != null)
                {
                    _ = CriHcaDecoder.CanDecode(header, data, out _);
                    ms.Position = 0;
                    _ = CriHcaDecoder.TryResolveMatchingKeyProfile(
                        header,
                        ms,
                        containerSubkey: 0x1234,
                        FuzzKeyProfiles.CriwareHcaKeys,
                        out _,
                        out _,
                        out _,
                        out _);

                    ms.Position = 0;
                    using var plainOut = new MemoryStream();
                    _ = CriHcaCipher.TryDecryptHcaToStream(ms, plainOut, FuzzHcaKey, 0x1234, out _);

                    ms.Position = 0;
                    using var wavOut = new MemoryStream();
                    ulong? key = header.IsEncrypted ? FuzzHcaKey : null;
                    var dec = CriHcaDecoder.DecodeToStream(
                        ms,
                        wavOut,
                        awbSubkey: 0x1234,
                        decryptionKey: key,
                        maxDurationSeconds: MaxDecodeDurationSeconds,
                        maxOutputBytes: MaxDecodedOutputBytes);
                    fb.Add("hca:dec=" + dec.Success);
                }
            }, fb, "hca");
        }

        private static void FuzzCriCpkAndCrilayla(byte[] data, Feedback fb)
        {
            if (CriLaylaDecompressor.IsCrilayla(data))
            {
                if (CriLaylaDecompressor.TryReadHeader(data, out uint uncompSize, out uint compSize, out long totalUncompSize))
                {
                    fb.Add($"layla:{Fz.Bucket(uncompSize)}:{Fz.Bucket(compSize)}");
                    if (totalUncompSize is >= 0 and <= 1024 * 1024)
                    {
                        Fz.Controlled(() =>
                        {
                            byte[] outBytes = CriLaylaDecompressor.Decompress(data);
                            fb.Add("layla:ok=" + Fz.Bucket(outBytes.Length));
                        }, fb, "layla");
                    }
                }
            }

            if (CriwareCpkArchiveReader.IsXorEncryptedUtf(data))
            {
                byte[] copy = (byte[])data.Clone();
                CriwareCpkArchiveReader.TransformUtfXorInPlace(copy);
                fb.Add("utfxor");
            }

            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                var archive = CriwareCpkArchiveReader.Read(ms, FuzzLimits);
                fb.Add("cpk:entries=" + Fz.Bucket(archive.Entries.Count));
            }, fb, "cpk");
        }

        private static void FuzzFmod(byte[] data, Feedback fb)
        {
            if (data.Length >= 60)
            {
                _ = FmodFsb5Cipher.TryValidateDecryptedFsb5Header(data, data.Length, out _);
                _ = FmodFsb5Cipher.TryMatchKey(
                    data,
                    data.Length,
                    FuzzKeyProfiles.FmodFsbKeys,
                    out _,
                    out _,
                    out _,
                    out _);
            }

            Fz.Controlled(() =>
            {
                var parsed = FmodBankParser.Parse(data, FuzzLimits, FuzzKeyProfiles, "fuzz.bank");
                fb.Add($"fmod:ok={parsed.IsValid}:sub={Fz.Bucket(parsed.Subsounds.Count)}");

                if (parsed.Subsounds.Count > 0)
                {
                    using var ms = new MemoryStream(data, writable: false);
                    for (int i = 0; i < Math.Min(2, parsed.Subsounds.Count); i++)
                    {
                        var sub = parsed.Subsounds[i];
                        using var outMs = new MemoryStream();
                        ms.Position = 0;
                        var res = FmodBankParser.DecodeSubsoundToStream(
                            ms,
                            sub,
                            outMs,
                            fsbDecryptionKey: FuzzFmodXorKey,
                            cipherMode: FmodFsbCipherMode.Auto,
                            maxDurationSeconds: MaxDecodeDurationSeconds);
                        fb.Add("fmod:dec=" + res.Success);
                    }
                }
            }, fb, "fmod");
        }

        private static void FuzzWwiseAll(byte[] data, Feedback fb)
        {
            // 1. WwiseWemParser (PCM/ADPCM/Vorbis/etc.)
            Fz.Controlled(() =>
            {
                var wem = WwiseWemParser.Parse(data);
                fb.Add($"wem:ok={wem.IsValid}:tag=0x{wem.FormatTag:X4}");
                if (wem.IsValid && wem.DataLengthLong <= MaxDecodedOutputBytes)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var dst = new MemoryStream();
                    var dec = WwiseWemParser.DecodeToPcmWavStream(
                        src,
                        dst,
                        wem,
                        maxDurationSeconds: MaxDecodeDurationSeconds);
                    fb.Add("wem:dec=" + dec.Success);
                }
            }, fb, "wem");

            // 2. WwiseOpusExtractor + WwiseOpusPcmDecoder
            Fz.Controlled(() =>
            {
                var opusInfo = WwiseOpusExtractor.Inspect(data);
                fb.Add($"opus:ok={opusInfo.IsValid}:fr={opusInfo.Framing}");
                if (opusInfo.IsValid && opusInfo.PacketDataLength is > 0 and <= MaxInputSize)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var oggOut = new MemoryStream();
                    var repack = WwiseOpusExtractor.RepackToOggOpusStream(src, oggOut, writeLoopComments: true);
                    fb.Add("opus:ogg=" + repack.Success);

                    src.Position = 0;
                    using var wavOut = new MemoryStream();
                    var pcm = WwiseOpusPcmDecoder.DecodeToWavStream(
                        src,
                        wavOut,
                        maxDurationSeconds: MaxDecodeDurationSeconds,
                        maxOutputBytes: MaxDecodedOutputBytes);
                    fb.Add("opus:pcm=" + pcm.Success);
                }
            }, fb, "opus");

            // 3. WwiseXma2Extractor + WwiseXma2PcmDecoder
            Fz.Controlled(() =>
            {
                var xmaInfo = WwiseXma2Extractor.Inspect(data);
                fb.Add($"xma2:ok={xmaInfo.IsValid}:pkts={Fz.Bucket(xmaInfo.TotalPackets)}");
                if (xmaInfo.IsValid && xmaInfo.DataLength is > 0 and <= MaxInputSize)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var riffOut = new MemoryStream();
                    var ext = WwiseXma2Extractor.ExtractToRiffXma2Stream(src, riffOut);
                    fb.Add("xma2:ext=" + ext.Success);

                    src.Position = 0;
                    _ = WwiseXma2PcmDecoder.HasDecodableFrameBitstream(src, xmaInfo, out _);

                    src.Position = 0;
                    using var wavOut = new MemoryStream();
                    var pcm = WwiseXma2PcmDecoder.DecodeToWavStream(
                        src,
                        wavOut,
                        maxDurationSeconds: MaxDecodeDurationSeconds,
                        maxOutputBytes: MaxDecodedOutputBytes);
                    fb.Add("xma2:pcm=" + pcm.Success);
                }
            }, fb, "xma2");
        }

        private static void FuzzOpusPacketsDirectly(byte[] data, Feedback fb)
        {
            bool valid = WwiseOpusPcmDecoder.ValidateOpusPacketFraming(data, out int frames, out int spf, out _);
            int samples = WwiseOpusExtractor.GetOpusPacketSamples48k(data);
            fb.Add($"opuspkt:{valid}:{frames}:{spf}:{samples}");
        }

        private static void FuzzXma2PacketsDirectly(byte[] data, Feedback fb)
        {
            if (data.Length >= 4)
            {
                var hdr = WwiseXma2Extractor.ParsePacketHeader(data.AsSpan(0, 4), 0, 0L);
                fb.Add($"xmahdr:{hdr.HasValidHeader}:{hdr.FrameCount}");
            }

            if (data.Length >= WwiseXma2Extractor.PacketSizeBytes)
            {
                bool ok = WwiseXma2PcmDecoder.ValidatePacketFrameBitstream(
                    data.AsSpan(0, WwiseXma2Extractor.PacketSizeBytes),
                    0,
                    WwiseXma2Extractor.PacketPayloadBits,
                    out int bits,
                    out _);
                fb.Add($"xmapkt:{ok}:{Fz.Bucket(bits)}");
            }
            else
            {
                byte[] padded = new byte[WwiseXma2Extractor.PacketSizeBytes];
                Buffer.BlockCopy(data, 0, padded, 0, data.Length);
                bool ok = WwiseXma2PcmDecoder.ValidatePacketFrameBitstream(
                    padded,
                    0,
                    WwiseXma2Extractor.PacketPayloadBits,
                    out _,
                    out _);
                fb.Add($"xmapad:{ok}");
            }
        }

        private static void FuzzCriUsm(byte[] data, Feedback fb)
        {
            if (data.Length >= 32)
            {
                _ = CriUsmParser.TryParseChunkHeader(data.AsSpan(0, 32), 0L, data.Length, out _, out _);
            }

            if (data.Length >= 64)
            {
                int sliceLen = Math.Min(data.Length, 512);
                byte[] vidCopy = data[..sliceLen];
                CriUsmCipher.DecryptVideoPayloadInPlace(vidCopy, FuzzUsmKey);
                byte[] audCopy = data[..sliceLen];
                CriUsmCipher.TransformAudioPayloadInPlace(audCopy, FuzzUsmKey);
            }

            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                var doc = CriUsmParser.Inspect(ms, "fuzz.usm", FuzzLimits);
                fb.Add($"usm:tracks={Fz.Bucket(doc.Tracks.Count)}");

                for (int i = 0; i < Math.Min(2, doc.Tracks.Count); i++)
                {
                    ms.Position = 0;
                    using var outMs = new MemoryStream();
                    var demux = CriUsmParser.DemuxTrackToStream(
                        ms,
                        "fuzz.usm",
                        doc.Tracks[i].TrackId,
                        outMs,
                        decryptionKey: FuzzUsmKey,
                        limits: FuzzLimits);
                    fb.Add("usm:dmx=" + demux.Success);
                }
            }, fb, "usm");
        }

        private static bool IsHcaMagic(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4) return false;
            return (data[0] & 0x7F) == (byte)'H'
                && (data[1] & 0x7F) == (byte)'C'
                && (data[2] & 0x7F) == (byte)'A'
                && (data[3] & 0x7F) == 0;
        }

        private static bool HasUsmChunkMagic(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4) return false;
            return data[..4].SequenceEqual("CRID"u8)
                || data[..4].SequenceEqual("@SFV"u8)
                || data[..4].SequenceEqual("@SFA"u8);
        }

        private static byte[] BuildHcaSeed(ushort cipherType)
        {
            // Construct a compact structurally valid CRI HCA v2.0 header + 1 silent frame with CRC16.
            const ushort frameSize = 128;
            using var hdr = new MemoryStream();
            void WriteFourCc(string s)
            {
                for (int i = 0; i < 4; i++)
                {
                    byte b = (byte)s[i];
                    if (cipherType != 0 && b != 0) b |= 0x80;
                    hdr.WriteByte(b);
                }
            }
            void WriteU16BE(ushort v) { hdr.WriteByte((byte)(v >> 8)); hdr.WriteByte((byte)v); }
            void WriteU32BE(uint v)
            {
                hdr.WriteByte((byte)(v >> 24));
                hdr.WriteByte((byte)(v >> 16));
                hdr.WriteByte((byte)(v >> 8));
                hdr.WriteByte((byte)v);
            }

            WriteFourCc("HCA\0");
            WriteU16BE(0x0200);
            WriteU16BE(0); // placeholder headerSize

            WriteFourCc("fmt\0");
            hdr.WriteByte(1); // channels
            hdr.WriteByte(0); hdr.WriteByte(0xBB); hdr.WriteByte(0x80); // 48000 Hz
            WriteU32BE(1); // frameCount = 1
            WriteU16BE(0); // encoderDelay
            WriteU16BE(0); // encoderPadding

            WriteFourCc("comp");
            WriteU16BE(frameSize);
            hdr.WriteByte(1);  // minResolution
            hdr.WriteByte(15); // maxResolution
            hdr.WriteByte(1);  // trackCount
            hdr.WriteByte(1);  // channelConfig
            hdr.WriteByte(8);  // totalBandCount
            hdr.WriteByte(8);  // baseBandCount
            hdr.WriteByte(0);  // stereoBandCount
            hdr.WriteByte(1);  // bandsPerHfrGroup
            WriteU16BE(0);

            WriteFourCc("ciph");
            WriteU16BE(cipherType);

            WriteFourCc("pad\0");
            byte[] headerBytes = hdr.ToArray();
            ushort totalHeaderSize = (ushort)(headerBytes.Length + 2);
            headerBytes[6] = (byte)(totalHeaderSize >> 8);
            headerBytes[7] = (byte)totalHeaderSize;

            byte[] full = new byte[totalHeaderSize + frameSize];
            Buffer.BlockCopy(headerBytes, 0, full, 0, headerBytes.Length);
            ushort hdrCrc = CriHcaCipher.ComputeCrc16(full.AsSpan(0, totalHeaderSize - 2));
            full[totalHeaderSize - 2] = (byte)(hdrCrc >> 8);
            full[totalHeaderSize - 1] = (byte)hdrCrc;

            // Valid sync-word frame + CRC16 (encrypted if cipherType != 0)
            Span<byte> frame = full.AsSpan(totalHeaderSize, frameSize);
            frame[0] = 0xFF;
            frame[1] = 0xFF;
            ushort frameCrc = CriHcaCipher.ComputeCrc16(frame[..^2]);
            frame[^2] = (byte)(frameCrc >> 8);
            frame[^1] = (byte)frameCrc;
            if (cipherType != 0)
            {
                byte[] encTable = CriHcaCipher.BuildEncryptionTable(cipherType, FuzzHcaKey, 0x1234);
                CriHcaCipher.EncryptFrameInPlace(frame, encTable);
            }

            return full;
        }

        private static byte[] BuildCrilaylaSeed()
        {
            byte[] payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("AssetStudioCRILAYLA_", 24)));
            return CriLaylaDecompressor.Compress(payload);
        }

        private static byte[] BuildCpkSeed()
        {
            // Minimal CPK header chunk with an empty @UTF table (exercises CPK parser header/UTF paths).
            byte[] utf = BuildMinimalUtfTable("CpkHeader");
            byte[] buf = new byte[16 + utf.Length];
            "CPK "u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0xFFu);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), (ulong)utf.Length);
            Buffer.BlockCopy(utf, 0, buf, 16, utf.Length);
            return buf;
        }

        private static byte[] BuildMinimalUtfTable(string tableName)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(tableName + "\0");
            using var ms = new MemoryStream();
            void WriteU16BE(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
            void WriteU32BE(uint v)
            {
                ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16));
                ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v);
            }

            ms.Write("@UTF"u8);
            uint tableSize = (uint)(24 + nameBytes.Length);
            WriteU32BE(tableSize);
            WriteU32BE(24); // rowsOffset (after 24B UTF header)
            WriteU32BE(24); // stringsOffset
            WriteU32BE(tableSize); // dataOffset
            WriteU32BE(0);  // tableNameOffset -> 0
            WriteU16BE(0);  // columnCount = 0
            WriteU16BE(0);  // rowLength = 0
            WriteU32BE(1);  // rowCount = 1
            ms.Write(nameBytes);
            return ms.ToArray();
        }

        private static byte[] BuildFsb5Seed(bool xorEncrypted)
        {
            // Minimal FSB5 v1 with 1 PCM16 mono 44100 Hz subsound (16 samples = 32 bytes).
            const int headerSize = 60;
            const int sampleHeaderSize = 8;
            const int pcmBytes = 32;
            byte[] fsb = new byte[headerSize + sampleHeaderSize + pcmBytes];
            "FSB5"u8.CopyTo(fsb);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(4, 4), 1u); // version 1
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(8, 4), 1u); // numSamples
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(12, 4), sampleHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(16, 4), 0u); // nameTableSize
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(20, 4), pcmBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(24, 4), 2u); // mode = PCM16

            // Sample header: freqIndex=8 (44100), channels=0 (mono), dataOffset=0, samples=16
            ulong packed = (8UL << 1) | (16UL << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(fsb.AsSpan(headerSize, 8), packed);

            if (xorEncrypted)
            {
                return FmodFsb5Cipher.EncryptBytes(fsb, FuzzFmodXorKey, FmodFsbCipherMode.BitReversedKeyXor);
            }

            return fsb;
        }

        private static byte[] BuildRiffFevSeed()
        {
            byte[] fsb = BuildFsb5Seed(xorEncrypted: false);
            int riffPayload = 4 + 8 + fsb.Length;
            byte[] buf = new byte[8 + riffPayload];
            "RIFF"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)riffPayload);
            "FEV "u8.CopyTo(buf.AsSpan(8));
            "SND "u8.CopyTo(buf.AsSpan(12));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)fsb.Length);
            Buffer.BlockCopy(fsb, 0, buf, 20, fsb.Length);
            return buf;
        }

        private static byte[] BuildWemPcmSeed()
        {
            short[] samples = { 0, 1024, 2048, -1024, 0, 512, -512, 0 };
            return WwiseWemParser.BuildPcm16Wav(samples, 44100, 1);
        }

        private static byte[] BuildWemOpusSeed(ushort formatTag)
        {
            // Minimal RIFF WAVE WEM with Wwise Opus format tag (0x3039/0x3040/0x3041) and 1 RFC 6716 frame.
            byte[] fmt = new byte[40];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), formatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), 1);     // channels
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), 48000); // sampleRate
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 6000);  // avgBytesPerSec
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 22);   // cbSize
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), 960);  // totalSamples

            // Valid 1-frame Opus packet (TOC 0xF8 = CELT FB 20ms mono code 0 + 3 payload bytes).
            byte[] pkt = { 0xF8, 0xFF, 0xFE, 0x00 };
            byte[] dataChunk;
            byte[]? seekChunk = null;
            if (formatTag == 0x3040)
            {
                // Seek-table framed Opus: 2-byte seek entry with packet length.
                seekChunk = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(seekChunk, (ushort)pkt.Length);
                dataChunk = pkt;
            }
            else
            {
                // Length-prefixed packet (0x3039 / 0x3041): 2-byte length prefix + packet.
                dataChunk = new byte[2 + pkt.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(dataChunk, (ushort)pkt.Length);
                Buffer.BlockCopy(pkt, 0, dataChunk, 2, pkt.Length);
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write("RIFF"u8);
            bw.Write(0u); // patched below
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write((uint)fmt.Length);
            bw.Write(fmt);
            if (seekChunk != null)
            {
                bw.Write("seek"u8);
                bw.Write((uint)seekChunk.Length);
                bw.Write(seekChunk);
            }
            bw.Write("data"u8);
            bw.Write((uint)dataChunk.Length);
            bw.Write(dataChunk);
            bw.Flush();
            byte[] res = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(4, 4), (uint)(res.Length - 8));
            return res;
        }

        private static byte[] BuildWemXma2Seed()
        {
            // Minimal RIFF WAVE WEM with XMA2 (0x0166) fmt (52 bytes) + 1 valid 2048-byte packet.
            byte[] fmt = new byte[52];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), 0x0166);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), 2);     // channels
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), 48000); // sampleRate
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), 12000);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16, 2), 34);   // cbSize
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18, 2), 1);    // numStreams
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(20, 4), 3);    // channelMask
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24, 4), 512);  // samplesEncoded
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(28, 4), 2048); // bytesPerBlock
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(36, 4), 512);  // playLength

            byte[] packet = new byte[WwiseXma2Extractor.PacketSizeBytes];
            // Packet header (big-endian): frameCount=1 (6 bits), frameOffset=0 (15 bits), meta=0 (3 bits), skip=0 (8 bits)
            uint pktHdr = 1u << 26;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), pktHdr);
            // First 15-bit frame length at bit 32 = 256 bits (0x0100 << 1 = 0x0200 in top 16 bits)
            packet[4] = 0x02;
            packet[5] = 0x00;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write("RIFF"u8);
            bw.Write(0u);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write((uint)fmt.Length);
            bw.Write(fmt);
            bw.Write("data"u8);
            bw.Write((uint)packet.Length);
            bw.Write(packet);
            bw.Flush();
            byte[] res = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(4, 4), (uint)(res.Length - 8));
            return res;
        }

        private static byte[] BuildUsmSeed(bool encrypted)
        {
            using var ms = new MemoryStream();
            void WriteChunk(string fourCc, byte payloadType, byte[] payload)
            {
                int chunkSize = 24 + payload.Length; // 32B chunk header - 8B (magic+size) = 24
                ms.Write(Encoding.ASCII.GetBytes(fourCc));
                WriteU32BE(ms, (uint)chunkSize);
                ms.WriteByte(0); ms.WriteByte(0x18); // payload offset = 24
                ms.WriteByte(0); ms.WriteByte(0);    // padding = 0
                ms.WriteByte(0);                     // chno = 0
                ms.WriteByte(0);                     // reserved
                ms.WriteByte(0);                     // reserved
                ms.WriteByte(payloadType);           // 0 = stream, 1 = header
                WriteU32BE(ms, 0);                   // frameTime
                WriteU32BE(ms, 3000);                // frameRate
                WriteU32BE(ms, 0);
                WriteU32BE(ms, 0);
                ms.Write(payload);
            }

            WriteChunk("CRID", 1, BuildMinimalUtfTable("CRIUSF_DIR_STREAM"));
            byte[] vidPayload = new byte[64];
            for (int i = 0; i < vidPayload.Length; i++) vidPayload[i] = (byte)(i * 7 + 1);
            if (encrypted) CriUsmCipher.EncryptVideoPayloadInPlace(vidPayload, FuzzUsmKey);
            WriteChunk("@SFV", 0, vidPayload);

            byte[] audPayload = new byte[64];
            for (int i = 0; i < audPayload.Length; i++) audPayload[i] = (byte)(i * 11 + 3);
            if (encrypted) CriUsmCipher.TransformAudioPayloadInPlace(audPayload, FuzzUsmKey);
            WriteChunk("@SFA", 0, audPayload);

            return ms.ToArray();
        }

        private static void WriteU32BE(Stream s, uint v)
        {
            s.WriteByte((byte)(v >> 24));
            s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)v);
        }

        private static byte[] RandomMiddlewareBlob(FuzzRng rng)
        {
            int len = rng.Next(16, 1024);
            byte[] buf = new byte[len];
            rng.NextBytes(buf);
            return buf;
        }
    }
}
