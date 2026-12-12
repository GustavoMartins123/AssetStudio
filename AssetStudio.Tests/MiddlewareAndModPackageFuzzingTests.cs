#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests
{
    /// <summary>
    /// Deterministic seeded mutation and truncation fuzzing of the external middleware parsers, plus targeted
    /// regression tests for allocation amplification, exponential resolution and large-directory scanning.
    /// Every mutated input must either parse or fail with a controlled exception, and must never allocate
    /// far beyond what its own size can justify.
    /// </summary>
    public sealed partial class MiddlewareAndModPackageFuzzingTests
    {
        private const int MwMutationsPerSeed = 140;
        private const int MwMaxTruncationsPerSeed = 48;

        // ------------------------------------------------------------------------------------------------
        // Seeded fuzzing sweeps
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void FmodBankAndFsb5_SeededMutationAndTruncationSweep_NeverCrashesOrOverAllocates()
        {
            var seeds = new List<(string, byte[])>
            {
                ("riff-fev-bank", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticFmodBank", new object?[] { null })),
                ("fsb5-pcm16-loop", MwInvokeFixture<FmodAndWwiseAudioTests>(
                    "BuildSingleSampleFsb5",
                    UnityAudioCodec.Pcm16, 8u, 0u, 64u, MwPattern(128, 3), "tone", (uint?)4u, (uint?)60u, false)),
                ("fsb5-ima-stereo", MwInvokeFixture<FmodAndWwiseAudioTests>(
                    "BuildSingleSampleFsb5",
                    UnityAudioCodec.ImaAdpcm, 9u, 1u, 128u, MwPattern(288, 7), "ima", (uint?)null, (uint?)null, false)),
                ("fsb5-encrypted", MwInvokeFixture<FmodAndWwiseAudioTests>(
                    "BuildSingleSampleFsb5",
                    UnityAudioCodec.Pcm16, 8u, 0u, 32u, MwPattern(64, 11), "enc", (uint?)null, (uint?)null, true))
            };

            foreach (var (label, seed) in seeds)
            {
                var parsed = FmodBankParser.Parse(seed);
                Assert.True(parsed.IsValid, $"Seed '{label}' must parse cleanly before mutation.");
            }

            MwFuzz("fmod", seeds, data =>
            {
                FmodBankParseResult? result = null;
                MwGuard(() => result = FmodBankParser.Parse(data));
                if (result == null)
                {
                    return;
                }

                foreach (var subsound in result.Subsounds.Take(4))
                {
                    MwGuard(() => FmodBankParser.DecodeSubsound(data, subsound));
                }
            }, rngSeed: 0xF0D5_0001UL);
        }

        [Fact]
        public void WwiseBankAndWem_SeededMutationAndTruncationSweep_IncludingPcmAndAdpcmDecode_NeverCrashes()
        {
            var seeds = new List<(string, byte[])>
            {
                ("bnk", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticWwiseBank")),
                ("wem-pcm16-loop", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticPcm16Wem", 8000, 2, 64, (uint?)4u, (uint?)60u)),
                ("wem-float", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticFloatWem", 8000, 1, 48)),
                ("wem-wwise-ima", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticWwiseImaWem", 8000, 2, 3)),
                ("wem-vorbis-meta", MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticWwiseVorbisWem", 48000, 2, 96000u, 100u, 90000u))
            };

            MwFuzz("wwise", seeds, data =>
            {
                if (WwiseBankParser.HasBkhdSignature(data))
                {
                    WwiseBankParseResult? bank = null;
                    MwGuard(() => bank = WwiseBankParser.Parse(data));
                    if (bank == null)
                    {
                        return;
                    }

                    foreach (var media in bank.EmbeddedMedia.Take(4))
                    {
                        if (media.WemInfo is { IsValid: true } info
                            && media.DataSize > 0
                            && (long)media.DataOffsetInContainer + media.DataSize <= data.Length)
                        {
                            byte[] wem = data.AsSpan(media.DataOffsetInContainer, media.DataSize).ToArray();
                            MwGuard(() => WwiseWemParser.DecodeToWav(wem, info));
                        }
                    }

                    return;
                }

                WwiseWemInfo? wemInfo = null;
                MwGuard(() => wemInfo = WwiseWemParser.Parse(data));
                if (wemInfo is { IsValid: true })
                {
                    MwGuard(() => WwiseWemParser.DecodeToWav(data, wemInfo));
                }
            }, rngSeed: 0x3_15E0_0002UL);
        }

        [Fact]
        public void CriwareAcbAwbUtfAdxHca_SeededMutationAndTruncationSweep_NeverCrashesOrOverAllocates()
        {
            byte[] adx = MwInvokeFixture<CriwareAudioTests>("BuildAdxStream", (byte)3, (byte)2, 24000u, 96u, true, 8u, 80u, false);
            byte[] adxV4 = MwInvokeFixture<CriwareAudioTests>("BuildAdxStream", (byte)4, (byte)1, 44100u, 64u, false, 0u, 0u, false);
            byte[] hca = MwInvokeFixture<CriwareAudioTests>("BuildHcaStream", (byte)2, 48000, 4u, true, 1u, 3u, (ushort)0, false, "fuzz");
            byte[] awbV2 = MwInvokeFixture<CriwareAudioTests>(
                "BuildAfs2Archive",
                (byte)2, (byte)4, (byte)2, (ushort)32, (ushort)0,
                new (uint, byte[])[] { (0u, adx), (1u, hca), (7u, MwPattern(40, 5)) });
            byte[] awbV1 = MwInvokeFixture<CriwareAudioTests>(
                "BuildAfs2Archive",
                (byte)1, (byte)2, (byte)4, (ushort)1, (ushort)0x1234,
                new (uint, byte[])[] { (3u, adxV4) });
            byte[] acb = MwInvokeFixture<CriwareAudioTests>("BuildAcbFixture", "FuzzBank", awbV2);

            var seeds = new List<(string, byte[])>
            {
                ("acb-embedded-awb", acb),
                ("awb-v2-aligned", awbV2),
                ("awb-v1-subkey", awbV1),
                ("adx-v3-loop", adx),
                ("adx-v4", adxV4),
                ("hca", hca),
                ("utf-mixed-storage", MwBuildMixedUtfSeed())
            };

            var sanity = CriAcbParser.Parse(acb);
            Assert.NotEmpty(sanity.Waveforms);

            MwFuzz("criware", seeds, data =>
            {
                MwGuard(() =>
                {
                    var table = CriUtfTableReader.Read(data);
                    foreach (var row in table.Rows.Take(8))
                    {
                        _ = row.Values.Count;
                    }
                });
                MwGuard(() => CriAcbParser.Parse(data));
                MwGuard(() =>
                {
                    var archive = CriAwbReader.Read(data);
                    foreach (var entry in archive.Entries.Take(8))
                    {
                        var slice = CriAwbReader.SliceEntry(data, entry);
                        _ = CriAwbReader.DetectInnerCodec(slice.Slice(0, Math.Min(64, slice.Length)));
                    }
                });
                MwGuard(() =>
                {
                    if (CriAdxDecoder.TryParseHeader(data, out _, out _))
                    {
                        CriAdxDecoder.DecodeToWav(data);
                    }
                });
                MwGuard(() => CriHcaInspector.TryInspect(data, 0, out _, out _));
            }, rngSeed: 0xC21_0003UL);
        }

        [Fact]
        public void VideoContainers_UsmMp4WebmOgv_SeededMutationAndTruncationSweep_NeverCrashesOrWritesOutsideSandbox()
        {
            var seeds = new List<(string, byte[])>
            {
                ("usm", MwInvokeFixture<ExternalVideoContainerTests>(
                    "BuildSampleUsm", MwPattern(48, 1), MwPattern(32, 2), MwPattern(24, 3), Encoding.UTF8.GetBytes("subtitle"), false)),
                ("mp4", MwInvokeFixture<ExternalVideoContainerTests>("BuildSampleMp4", 640, 360, 1000u, 4000u, 120u)),
                ("webm", MwInvokeFixture<ExternalVideoContainerTests>("BuildSampleWebm", 320, 240, 2500.0, 48000.0, 2)),
                ("ogv", MwInvokeFixture<ExternalVideoContainerTests>("BuildSampleOgv", 320, 240, 30u, 1u, 6, 90L, 44100u, (byte)2, 132300L))
            };

            string sandboxParent = MwCreateTempDirectory("mw_video_fuzz");
            string sandbox = Path.Combine(sandboxParent, "out");
            Directory.CreateDirectory(sandbox);
            var before = MwSnapshot(sandboxParent);
            int iteration = 0;
            try
            {
                MwFuzz("video", seeds, data =>
                {
                    MwGuard(() =>
                    {
                        using var ms = new MemoryStream(data, writable: false);
                        CriUsmParser.Inspect(ms, "fuzz.usm");
                    });
                    MwGuard(() =>
                    {
                        using var ms = new MemoryStream(data, writable: false);
                        StandardVideoInspector.InspectIsoBmff(ms, "fuzz.mp4");
                    });
                    MwGuard(() =>
                    {
                        using var ms = new MemoryStream(data, writable: false);
                        StandardVideoInspector.InspectEbml(ms, "fuzz.webm");
                    });
                    MwGuard(() =>
                    {
                        using var ms = new MemoryStream(data, writable: false);
                        StandardVideoInspector.InspectOgg(ms, "fuzz.ogv");
                    });

                    if (CriUsmParser.IsUsmHeader(data) && iteration++ % 4 == 0)
                    {
                        string iterationDir = Path.Combine(sandbox, "i" + iteration.ToString("D4"));
                        MwGuard(() =>
                        {
                            using var ms = new MemoryStream(data, writable: false);
                            CriUsmParser.DemuxStreams(ms, "../../escape.usm", iterationDir, new VideoStreamExtractionOptions { WriteMetadataSidecar = true });
                        });
                    }
                }, rngSeed: 0x51DE_0004UL, mutationsPerSeed: 110);

                MwAssertNoWritesOutside(sandboxParent, sandbox, before);
            }
            finally
            {
                MwDeleteDirectory(sandboxParent);
            }
        }

        [Fact]
        public void AuxiliaryFormats_Moc3SkelPoMoCsvJson_SeededMutationAndTruncationSweep_NeverCrashes()
        {
            byte[] mo = MwInvokeFixture<ExternalAuxiliaryFormatsTests>(
                "BuildGettextMoFixture",
                false,
                (IReadOnlyList<(string Key, string Value)>)new List<(string Key, string Value)>
                {
                    ("", "Language: pt_BR\nContent-Type: text/plain; charset=UTF-8\n"),
                    ("menu.start", "Iniciar"),
                    ("ctx\u0004menu.quit", "Sair"),
                    ("plural", "um\0varios")
                });
            byte[] spine = MwInvokeFixture<ExternalAuxiliaryFormatsTests>("BuildSpineBinaryFixture", true, "4.1.24", -50f, 0f, 200f, 400f);

            byte[] moc3 = new byte[96];
            Encoding.ASCII.GetBytes("MOC3").CopyTo(moc3, 0);
            moc3[4] = 3;
            MwPattern(88, 9).CopyTo(moc3, 8);

            var seeds = new List<(string, byte[])>
            {
                ("strings.mo", mo),
                ("hero.skel", spine),
                ("model.moc3", moc3),
                ("strings.po", Encoding.UTF8.GetBytes(
                    "msgid \"\"\nmsgstr \"Language: de\\n\"\n\n#: ui.cs:10\nmsgctxt \"menu\"\nmsgid \"start\"\nmsgstr \"Start\"\n\nmsgid \"line\\nbreak\"\nmsgid_plural \"lines\"\nmsgstr[0] \"Zeile\"\nmsgstr[1] \"Zeilen\"\n")),
                ("table.csv", Encoding.UTF8.GetBytes("key,en,ja\nhello,\"Hello, world\",\"こんにちは\"\nquote,\"He said \"\"hi\"\"\",x\n")),
                ("table.tsv", Encoding.UTF8.GetBytes("key\ten\tfr\nyes\tYes\tOui\n")),
                ("locale.json", Encoding.UTF8.GetBytes("{\"locale\":\"en\",\"strings\":{\"a\":\"b\",\"nested\":{\"c\":\"d\"},\"arr\":[1,2,{\"e\":null}]}}")),
                ("app_en.arb", Encoding.UTF8.GetBytes("{\"@@locale\":\"en\",\"title\":\"Hi\",\"@title\":{\"description\":\"t\"}}")),
                ("hero.json", Encoding.UTF8.GetBytes("{\"skeleton\":{\"spine\":\"4.1.24\",\"x\":-1,\"y\":2,\"width\":10,\"height\":20,\"images\":\"./img/\"},\"bones\":[{\"name\":\"root\"}],\"skins\":[]}")),
                ("hero.model3.json", Encoding.UTF8.GetBytes("{\"Version\":3,\"FileReferences\":{\"Moc\":\"hero.moc3\",\"Textures\":[\"t0.png\",\"../t1.png\"]}}"))
            };

            MwFuzz("auxiliary", seeds, (label, data) =>
            {
                MwGuard(() => AuxiliaryDataModule.InspectBytes(data, label));
                MwGuard(() => LocalizationTableParser.TryParseGettextMo(data, null, label, out _, out _));
                MwGuard(() => LocalizationTableParser.TryParseGettextPo(data, null, label, out _, out _));
                MwGuard(() => LocalizationTableParser.TryParseDelimitedTable(data, ',', null, label, out _, out _));
                MwGuard(() => LocalizationTableParser.TryParseJsonOrArb(data, label.EndsWith(".arb", StringComparison.Ordinal), null, label, out _, out _));
                MwGuard(() => Format2DInspector.TryInspectSpineBinary(data, label, null, out _, out _));
                MwGuard(() => Format2DInspector.TryInspectLive2DMoc3(data, label, null, out _, out _));
                MwGuard(() => Format2DInspector.TryInspectJson2D(data, label, null, out _, out _));
            }, rngSeed: 0xA0C5_0005UL, mutationsPerSeed: 100);
        }

        // ------------------------------------------------------------------------------------------------
        // Targeted regression tests for the defects fixed in the parsers
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void CriUtfTable_ManyRowsTimesManyNonPerRowColumns_SharesColumnValuesInsteadOfMultiplyingMemory()
        {
            const int zeroColumns = 2000;
            const int rowCount = 60_000;

            var names = new MemoryStream();
            names.WriteByte(0); // empty table name at offset 0
            var columns = new List<(byte Flags, uint NameOffset)>();
            for (int i = 0; i < zeroColumns; i++)
            {
                columns.Add(((byte)(0x10 | (byte)CriUtfColumnType.UInt32), (uint)names.Position));
                names.Write(Encoding.ASCII.GetBytes("c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
            }

            columns.Add(((byte)(0x50 | (byte)CriUtfColumnType.Byte), (uint)names.Position));
            names.Write(Encoding.ASCII.GetBytes("cell\0"));

            byte[] rows = new byte[rowCount];
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i] = (byte)(i % 251);
            }

            byte[] utf = MwBuildRawUtf(columns, rowLength: 1, rowCount: rowCount, rows, names.ToArray(), Array.Empty<byte>());

            CriUtfTable? table = null;
            long allocated = MwMeasureAllocations(() => table = CriUtfTableReader.Read(utf));

            Assert.NotNull(table);
            Assert.Equal(rowCount, table!.Rows.Count);
            Assert.True(allocated < 48L * 1024 * 1024, $"Reading a {utf.Length}-byte table allocated {allocated} bytes.");
            Assert.True(table.Rows[12345].TryGetByte("cell", out byte cell));
            Assert.Equal((byte)(12345 % 251), cell);
            Assert.True(table.Rows[rowCount - 1].TryGetUInt32("c1999", out uint zero));
            Assert.Equal(0u, zero);
            Assert.Equal(zeroColumns + 1, table.Rows[7].Values.Count);
        }

        [Fact]
        public void CriUtfTable_RowsReferencingTheSameBlob_ShareOneCopy()
        {
            const int rowCount = 4000;
            const int blobSize = 256 * 1024;

            byte[] names = Encoding.ASCII.GetBytes("\0blob\0");
            var columns = new List<(byte Flags, uint NameOffset)> { ((byte)(0x50 | (byte)CriUtfColumnType.Data), 1u) };
            byte[] rows = new byte[rowCount * 8];
            for (int r = 0; r < rowCount; r++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(r * 8, 4), 0u);
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(r * 8 + 4, 4), blobSize);
            }

            byte[] utf = MwBuildRawUtf(columns, rowLength: 8, rowCount: rowCount, rows, names, MwPattern(blobSize, 13));

            CriUtfTable? table = null;
            long allocated = MwMeasureAllocations(() => table = CriUtfTableReader.Read(utf));

            Assert.True(allocated < 16L * 1024 * 1024, $"{rowCount} rows referencing one {blobSize}-byte blob allocated {allocated} bytes.");
            Assert.True(table!.Rows[0].TryGetBytes("blob", out byte[] first));
            Assert.True(table.Rows[rowCount - 1].TryGetBytes("blob", out byte[] last));
            Assert.Equal(blobSize, first.Length);
            Assert.Same(first, last);
            Assert.Equal(MwPattern(blobSize, 13), first);
        }

        [Fact]
        public void CriUtfTable_OverlappingUnterminatedStringReferences_FailControlledWithoutQuadraticDecoding()
        {
            const int rowCount = 16_000;
            const int runLength = 65_536;

            var pool = new MemoryStream();
            pool.WriteByte(0); // table name
            pool.Write(Enumerable.Repeat((byte)'A', runLength).ToArray());
            pool.WriteByte(0);
            uint nameOffset = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("text\0"));

            var columns = new List<(byte Flags, uint NameOffset)> { ((byte)(0x50 | (byte)CriUtfColumnType.String), nameOffset) };
            byte[] rows = new byte[rowCount * 4];
            for (int r = 0; r < rowCount; r++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(r * 4, 4), (uint)(1 + r));
            }

            byte[] utf = MwBuildRawUtf(columns, rowLength: 4, rowCount: rowCount, rows, pool.ToArray(), Array.Empty<byte>());

            long allocated = MwMeasureAllocations(() =>
                Assert.Throws<InvalidDataException>(() => CriUtfTableReader.Read(utf)));

            Assert.True(allocated < 64L * 1024 * 1024, $"Overlapping string references allocated {allocated} bytes before failing.");
        }

        [Fact]
        public void CriUtfTable_LegitimateDistinctStringsAndRepeatedReferences_StillParse()
        {
            const int rowCount = 5000;
            var pool = new MemoryStream();
            pool.WriteByte(0);
            uint nameOffset = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("cue\0"));
            var offsets = new uint[50];
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = (uint)pool.Position;
                pool.Write(Encoding.UTF8.GetBytes($"voice_line_{i:D3}_ação\0"));
            }

            var columns = new List<(byte Flags, uint NameOffset)> { ((byte)(0x50 | (byte)CriUtfColumnType.String), nameOffset) };
            byte[] rows = new byte[rowCount * 4];
            for (int r = 0; r < rowCount; r++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(r * 4, 4), offsets[r % offsets.Length]);
            }

            var table = CriUtfTableReader.Read(MwBuildRawUtf(columns, 4, rowCount, rows, pool.ToArray(), Array.Empty<byte>()));
            Assert.Equal(rowCount, table.Rows.Count);
            Assert.True(table.Rows[4999].TryGetString("cue", out string value));
            Assert.Equal("voice_line_049_ação", value);
        }

        [Fact]
        public async Task CriAcbSynthResolution_SelfAndMutualReferenceFanOut_CompletesWithoutExponentialBlowUp()
        {
            var selfItems = new List<byte>();
            var mutualItems = new List<byte>();
            for (int i = 0; i < 2000; i++)
            {
                selfItems.AddRange(new byte[] { 0x00, 0x02, 0x00, 0x01 }); // synth 0 -> synth 1
                mutualItems.AddRange(new byte[] { 0x00, 0x02, 0x00, 0x00 }); // synth 1 -> synth 0
            }

            mutualItems.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x03 }); // synth 1 -> waveform 3

            var synthTable = new CriUtfTable
            {
                TableName = "SynthTable",
                Rows = new[]
                {
                    new CriUtfRow(new Dictionary<string, object?> { ["ReferenceItems"] = selfItems.ToArray() }),
                    new CriUtfRow(new Dictionary<string, object?> { ["ReferenceItems"] = mutualItems.ToArray() })
                }
            };

            MethodInfo resolve = typeof(CriAcbParser).GetMethod("ResolveCueWaveforms", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("ResolveCueWaveforms not found.");

            List<int> result = await Task.Run(() =>
                (List<int>)resolve.Invoke(null, new object?[] { (byte)2, (ushort)0, synthTable, null, null, 8 })!)
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains(3, result);
        }

        [Fact]
        public void CriAdxDecode_HugeDeclaredSampleCountInTinyStream_AllocatesOnlyForPresentFrames()
        {
            byte[] adx = new byte[0x20 + 36];
            adx[0] = 0x80;
            BinaryPrimitives.WriteUInt16BigEndian(adx.AsSpan(2, 2), 0x1C);
            adx[4] = 3;   // standard ADX encoding
            adx[5] = 18;  // block size
            adx[6] = 4;   // bit depth
            adx[7] = 1;   // mono
            BinaryPrimitives.WriteUInt32BigEndian(adx.AsSpan(8, 4), 44100u);
            BinaryPrimitives.WriteUInt32BigEndian(adx.AsSpan(12, 4), 400_000_000u);
            BinaryPrimitives.WriteUInt16BigEndian(adx.AsSpan(16, 2), 500);
            adx[18] = 3;
            MwPattern(36, 21).CopyTo(adx, 0x20);
            BinaryPrimitives.WriteUInt16BigEndian(adx.AsSpan(0x20, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(adx.AsSpan(0x32, 2), 1);

            CriAdxDecodeResult? result = null;
            long allocated = MwMeasureAllocations(() => result = CriAdxDecoder.DecodeToWav(adx));

            Assert.True(result!.Success, result.Diagnostic);
            Assert.Equal(64, result.DecodedSamplesPerChannel);
            Assert.Equal(44 + 64 * 2, result.WavBytes.Length);
            Assert.True(allocated < 4L * 1024 * 1024, $"A {adx.Length}-byte ADX stream allocated {allocated} bytes.");
        }

        [Fact]
        public void Fsb5_ImpossibleSubsoundCountWithUnlimitedEntryLimit_ClampsToHeaderSection()
        {
            byte[] fsb = new byte[60 + 8];
            Encoding.ASCII.GetBytes("FSB5").CopyTo(fsb, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(8, 4), 0x7FFF_FFF0u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(12, 4), 8u);
            BinaryPrimitives.WriteUInt32LittleEndian(fsb.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);

            FmodBankParseResult? parsed = null;
            long allocated = MwMeasureAllocations(() =>
                parsed = FmodBankParser.Parse(fsb, new ExternalResourceLimits { MaxEntryCount = 0 }));

            Assert.True(parsed!.Subsounds.Count <= 1);
            Assert.Contains(parsed.Diagnostics, d => d.Contains("can hold at most", StringComparison.Ordinal));
            Assert.True(allocated < 4L * 1024 * 1024, $"Impossible FSB5 subsound count allocated {allocated} bytes.");
        }

        [Fact]
        public void GettextMo_OverlappingDescriptorsInSmallFile_FailControlledWithoutGigabyteDecoding()
        {
            const int count = 20_000;
            const int stringLength = 200_000;
            int origTable = 28;
            int transTable = origTable + count * 8;
            int stringOffset = transTable + count * 8;
            byte[] mo = new byte[stringOffset + stringLength];
            BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(0, 4), 0x950412DEu);
            BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(8, 4), count);
            BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(12, 4), (uint)origTable);
            BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(16, 4), (uint)transTable);
            for (int i = 0; i < count; i++)
            {
                foreach (int table in new[] { origTable, transTable })
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(table + i * 8, 4), stringLength);
                    BinaryPrimitives.WriteUInt32LittleEndian(mo.AsSpan(table + i * 8 + 4, 4), (uint)stringOffset);
                }
            }

            mo.AsSpan(stringOffset).Fill((byte)'x');

            bool ok = true;
            string? error = null;
            long allocated = MwMeasureAllocations(() =>
                ok = LocalizationTableParser.TryParseGettextMo(mo, null, "overlap.mo", out _, out error));

            Assert.False(ok);
            Assert.Contains("overlapping", error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(allocated < 128L * 1024 * 1024, $"Overlapping .mo descriptors allocated {allocated} bytes.");
        }

        [Fact]
        public void CriAwb_EmptySlotWithUnalignedOffset_IsReadAsZeroLengthEntry()
        {
            byte[] awb = new byte[80];
            Encoding.ASCII.GetBytes("AFS2").CopyTo(awb, 0);
            awb[4] = 2;
            awb[5] = 4;
            awb[6] = 2;
            BinaryPrimitives.WriteUInt32LittleEndian(awb.AsSpan(8, 4), 2u);
            BinaryPrimitives.WriteUInt16LittleEndian(awb.AsSpan(12, 2), 32);
            BinaryPrimitives.WriteUInt16LittleEndian(awb.AsSpan(16, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(awb.AsSpan(18, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(awb.AsSpan(20, 4), 33u);
            BinaryPrimitives.WriteUInt32LittleEndian(awb.AsSpan(24, 4), 33u);
            BinaryPrimitives.WriteUInt32LittleEndian(awb.AsSpan(28, 4), 80u);

            var archive = CriAwbReader.Read(awb);

            Assert.Equal(2, archive.Entries.Count);
            Assert.Equal(0, archive.Entries[0].Size);
            Assert.Equal(64, archive.Entries[1].Offset);
            Assert.Equal(16, archive.Entries[1].Size);
        }

        [Fact]
        public void CriUsm_LongMovieWithManyStreamChunks_IsNotRejectedByChunkCount()
        {
            byte[] usm = MwInvokeFixture<ExternalVideoContainerTests>(
                "BuildSampleUsm", MwPattern(48, 1), MwPattern(32, 2), MwPattern(24, 3), Array.Empty<byte>(), false);

            byte[] expanded = MwDuplicateFirstUsmStreamChunk(usm, copies: 400);
            var limits = new ExternalResourceLimits { MaxEntryCount = 32 };

            using var ms = new MemoryStream(expanded, writable: false);
            var doc = CriUsmParser.Inspect(ms, "long.usm", limits);

            Assert.True(doc.TotalChunkCount > 400);
            Assert.Contains(doc.Tracks, t => t.ChunkCount > 400);
        }

        [Fact]
        public void CriUsm_NonSeekableTruncatedStreamWithLargeDeclaredTable_DoesNotOverAllocate()
        {
            // 32-byte CRID header claiming a 15 MiB @UTF header table, but EOF arrives immediately after header.
            byte[] data = new byte[32];
            Encoding.ASCII.GetBytes("CRID").CopyTo(data, 0);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), 24u + (15u * 1024u * 1024u));
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8, 2), 24);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10, 2), 0);
            data[15] = (byte)CriUsmDataType.Header;

            CriUsmDocument? doc = null;
            long allocated = MwMeasureAllocations(() =>
            {
                using var stream = new MwNonSeekableStream(data);
                doc = CriUsmParser.Inspect(stream, "truncated_nonseek.usm");
            });

            Assert.NotNull(doc);
            Assert.Contains(doc!.Diagnostics, d => d.Code == "CRI_USM_TRUNCATED_PAYLOAD");
            Assert.True(allocated < 2L * 1024 * 1024, $"Truncated non-seekable USM allocated {allocated} bytes.");
        }

        [Fact]
        public void StandardVideoInspector_IsoBmff64BitBoxSizeNearLongMax_ClampsWithoutOverflow()
        {
            // ftyp (16 bytes) + moov with 64-bit size = long.MaxValue containing a valid mvhd box
            using var ms = new MemoryStream();
            Span<byte> hdr = stackalloc byte[16];

            // ftyp box
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(0, 4), 16u);
            Encoding.ASCII.GetBytes("ftyp").CopyTo(hdr.Slice(4, 4));
            Encoding.ASCII.GetBytes("isom").CopyTo(hdr.Slice(8, 4));
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(12, 4), 0u);
            ms.Write(hdr);

            // moov box with size32 == 1 and size64 == long.MaxValue
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(0, 4), 1u);
            Encoding.ASCII.GetBytes("moov").CopyTo(hdr.Slice(4, 4));
            BinaryPrimitives.WriteUInt64BigEndian(hdr.Slice(8, 8), (ulong)long.MaxValue);
            ms.Write(hdr);

            // Nested mvhd box (32 bytes total: 8 header + 24 payload, version 0, timescale=1000, duration=5000)
            byte[] mvhd = new byte[32];
            BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(0, 4), 32u);
            Encoding.ASCII.GetBytes("mvhd").CopyTo(mvhd.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(8 + 12, 4), 1000u);
            BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(8 + 16, 4), 5000u);
            ms.Write(mvhd);

            ms.Position = 0;
            var meta = StandardVideoInspector.InspectIsoBmff(ms, "huge64_box.mp4");

            Assert.Equal("isom", meta.Metadata["majorBrand"]);
            Assert.Equal(5.0, meta.DurationSeconds, precision: 3);
        }

        [Fact]
        public void StandardVideoInspector_OggDuplicateBosSerial_DoesNotDuplicateTracks()
        {
            byte[] ogv = MwInvokeFixture<ExternalVideoContainerTests>(
                "BuildSampleOgv", 320, 240, 30u, 1u, 6, 90L, 44100u, (byte)2, 132300L);

            // Duplicate the first BOS page right at the start of the stream (same serial number).
            int firstPageSegments = ogv[26];
            int firstPagePayload = 0;
            for (int i = 0; i < firstPageSegments; i++)
            {
                firstPagePayload += ogv[27 + i];
            }

            int firstPageLen = 27 + firstPageSegments + firstPagePayload;
            byte[] dupOgv = new byte[firstPageLen + ogv.Length];
            Buffer.BlockCopy(ogv, 0, dupOgv, 0, firstPageLen);
            Buffer.BlockCopy(ogv, 0, dupOgv, firstPageLen, ogv.Length);

            using var ms = new MemoryStream(dupOgv, writable: false);
            var meta = StandardVideoInspector.InspectOgg(ms, "dup_serial.ogv");

            Assert.Equal(meta.Tracks.Select(t => t.TrackId).Distinct(StringComparer.Ordinal).Count(), meta.Tracks.Count);
        }

        [Fact]
        public void LegitimateLargeMediaDefaults_AreNotArtificiallyCapped()
        {
            Assert.Equal(long.MaxValue, ExternalResourceLimits.DefaultMaxContainerSizeBytes);
            ExternalResourceLimits.Default.EnsureWithinSizeLimit(5L * 1024 * 1024 * 1024, "5 GiB movie archive");
            ExternalResourceLimits.Default.EnsureWithinSizeLimit(64L * 1024 * 1024 * 1024, "64 GiB streaming bank");

            var maxDecoded = typeof(WwiseWemParser).GetField("MaxDecodedSamples", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(maxDecoded);
            long value = Convert.ToInt64(maxDecoded!.GetValue(null), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(value >= 1_000_000_000L, $"WEM decode ceiling ({value} samples) must only reflect the managed array limit.");
        }

        // ------------------------------------------------------------------------------------------------
        // Directory scanning
        // ------------------------------------------------------------------------------------------------

        [Fact]
        public void ScanDirectory_HugeFolderOfUnrelatedFiles_StillReachesMiddlewareBeyondEntryLimit()
        {
            string root = MwCreateTempDirectory("mw_scan_large");
            try
            {
                var registry = ExternalMiddlewareRegistry.CreateDefault();
                var registered = registry.GetCapabilityAndLicenseMatrix()
                    .SelectMany(m => m.SupportedExtensions)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(".assets", registered);
                Assert.DoesNotContain(".resS", registered);

                const int unrelatedFiles = 480;
                for (int d = 0; d < 4; d++)
                {
                    string dir = Path.Combine(root, "Data", "chunk" + d);
                    Directory.CreateDirectory(dir);
                    for (int f = 0; f < unrelatedFiles / 4; f++)
                    {
                        File.WriteAllBytes(Path.Combine(dir, $"level{f:D4}." + (f % 2 == 0 ? "assets" : "resS")), new byte[] { (byte)f });
                    }
                }

                string audioDir = Path.Combine(root, "Data", "chunk3", "StreamingAssets", "Audio");
                Directory.CreateDirectory(audioDir);
                File.WriteAllBytes(Path.Combine(audioDir, "Master.bank"), MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticFmodBank", new object?[] { null }));
                File.WriteAllBytes(Path.Combine(audioDir, "voice.wem"), MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticPcm16Wem", 8000, 1, 32, (uint?)null, (uint?)null));

                var options = new ExternalScanOptions
                {
                    Limits = new ExternalResourceLimits { MaxEntryCount = 64 },
                    Recursive = true,
                    InspectMatchedContainers = true
                };

                var report = registry.ScanDirectory(root, options);
                MwAssertLargeScan(report, unrelatedFiles);

                var useCaseResult = new ExternalMiddlewareUseCases(registry).ScanDirectory(root, options);
                MwAssertLargeScan(useCaseResult.DiscoveryReport, unrelatedFiles);
            }
            finally
            {
                MwDeleteDirectory(root);
            }
        }

        [Fact]
        public void ScanDirectory_EntryLimitStillAppliesToProbedMiddlewareFiles()
        {
            string root = MwCreateTempDirectory("mw_scan_limit");
            try
            {
                byte[] wem = MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticPcm16Wem", 8000, 1, 16, (uint?)null, (uint?)null);
                for (int i = 0; i < 5; i++)
                {
                    File.WriteAllBytes(Path.Combine(root, $"v{i}.wem"), wem);
                }

                var registry = ExternalMiddlewareRegistry.CreateDefault();
                var options = new ExternalScanOptions { Limits = new ExternalResourceLimits { MaxEntryCount = 2 } };

                var report = registry.ScanDirectory(root, options);
                Assert.Equal(2, report.ScannedFileCount);
                Assert.Contains(report.Diagnostics, d => d.Code == "EXT_LIMIT_EXCEEDED");

                var viaUseCases = new ExternalMiddlewareUseCases(registry).ScanDirectory(root, options).DiscoveryReport;
                Assert.Equal(2, viaUseCases.ScannedFileCount);
                Assert.Contains(viaUseCases.Diagnostics, d => d.Code == "EXT_LIMIT_EXCEEDED");
            }
            finally
            {
                MwDeleteDirectory(root);
            }
        }

        [Fact]
        public void ScanDirectory_InRootDirectoryLinkCycle_IsVisitedOnceAndTerminates()
        {
            string root = MwCreateTempDirectory("mw_scan_cycle");
            try
            {
                string a = Path.Combine(root, "a");
                Directory.CreateDirectory(a);
                File.WriteAllBytes(Path.Combine(a, "x.wem"), MwInvokeFixture<FmodAndWwiseAudioTests>("BuildSyntheticPcm16Wem", 8000, 1, 16, (uint?)null, (uint?)null));

                string loop = Path.Combine(a, "loop");
                if (!MwTryCreateDirectoryLink(loop, a))
                {
                    return; // Directory links are unavailable for this account/filesystem.
                }

                var registry = ExternalMiddlewareRegistry.CreateDefault();
                var options = new ExternalScanOptions { InspectMatchedContainers = false };

                var report = registry.ScanDirectory(root, options);
                Assert.Single(report.Detections);
                Assert.Contains(report.Diagnostics, d => d.Code == ExternalScanTraversal.RevisitDiagnosticCode);

                var viaUseCases = new ExternalMiddlewareUseCases(registry).ScanDirectory(root, options).DiscoveryReport;
                Assert.Single(viaUseCases.Detections);
            }
            finally
            {
                try
                {
                    string loop = Path.Combine(root, "a", "loop");
                    if (Directory.Exists(loop))
                    {
                        Directory.Delete(loop);
                    }
                }
                catch (IOException)
                {
                }

                MwDeleteDirectory(root);
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Harness
        // ------------------------------------------------------------------------------------------------

        private static void MwAssertLargeScan(ExternalDiscoveryReport report, int unrelatedFiles)
        {
            Assert.DoesNotContain(report.Diagnostics, d => d.Code == "EXT_LIMIT_EXCEEDED");
            Assert.True(report.SkippedFileCount >= unrelatedFiles, $"Skipped {report.SkippedFileCount} files.");
            Assert.Equal(2, report.ScannedFileCount);
            Assert.Contains(report.Detections, d => d.ModuleId.Contains("fmod", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(report.Detections, d => d.ModuleId.Contains("wwise", StringComparison.OrdinalIgnoreCase));
        }

        private static void MwFuzz(
            string family,
            IReadOnlyList<(string Label, byte[] Seed)> seeds,
            Action<byte[]> exercise,
            ulong rngSeed,
            int mutationsPerSeed = MwMutationsPerSeed)
        {
            MwFuzz(family, seeds, (_, data) => exercise(data), rngSeed, mutationsPerSeed);
        }

        private static void MwFuzz(
            string family,
            IReadOnlyList<(string Label, byte[] Seed)> seeds,
            Action<string, byte[]> exercise,
            ulong rngSeed,
            int mutationsPerSeed = MwMutationsPerSeed)
        {
            var failures = new List<string>();
            var rng = new MwRng(rngSeed);
            int executed = 0;

            foreach (var (label, seed) in seeds)
            {
                MwRunOne(failures, $"{family}/{label}/seed", label, seed, exercise);
                executed++;

                int step = Math.Max(1, seed.Length / MwMaxTruncationsPerSeed);
                for (int cut = 0; cut < seed.Length; cut += step)
                {
                    MwRunOne(failures, $"{family}/{label}/trunc{cut}", label, seed.AsSpan(0, cut).ToArray(), exercise);
                    executed++;
                }

                for (int m = 0; m < mutationsPerSeed; m++)
                {
                    MwRunOne(failures, $"{family}/{label}/mut{m}", label, MwMutate(seed, rng), exercise);
                    executed++;
                }
            }

            Assert.True(executed > seeds.Count * mutationsPerSeed);
            Assert.True(
                failures.Count == 0,
                $"{failures.Count} uncontrolled failure(s) in {executed} '{family}' fuzz cases:{Environment.NewLine}"
                + string.Join(Environment.NewLine, failures.Take(25)));
        }

        private static void MwRunOne(List<string> failures, string caseLabel, string seedLabel, byte[] input, Action<string, byte[]> exercise)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                exercise(seedLabel, input);
            }
            catch (Exception ex)
            {
                failures.Add($"{caseLabel} (len={input.Length}): {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
                return;
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            long budget = 48L * 1024 * 1024 + 512L * input.Length;
            if (allocated > budget)
            {
                failures.Add($"{caseLabel} (len={input.Length}): allocated {allocated} bytes (budget {budget}).");
            }
        }

        /// <summary>
        /// Runs <paramref name="action"/> and swallows only controlled parse failures; anything else
        /// (index/argument/overflow/null/cast/out-of-memory) propagates to the harness as a defect.
        /// </summary>
        private static void MwGuard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (MwIsControlledFailure(ex))
            {
            }
        }

        private static bool MwIsControlledFailure(Exception ex)
        {
            if (ex is TargetInvocationException { InnerException: { } inner })
            {
                return MwIsControlledFailure(inner);
            }

            return ex is InvalidDataException
                or IOException
                or FormatException
                or NotSupportedException
                or JsonException
                or UnauthorizedAccessException;
        }

        private static long MwMeasureAllocations(Action action)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        private static byte[] MwMutate(byte[] seed, MwRng rng)
        {
            var data = new List<byte>(seed);
            if (data.Count == 0)
            {
                data.Add((byte)rng.Next(256));
                return data.ToArray();
            }

            uint[] interesting32 =
            {
                0u, 1u, 0x7Fu, 0x80u, 0xFFu, 0xFFFFu, 0x10000u, 0x7FFF_FFFFu, 0x8000_0000u, 0xFFFF_FFFFu,
                (uint)seed.Length, (uint)seed.Length + 1u, (uint)seed.Length * 2u, 0x0FFF_FFFFu
            };

            int ops = 1 + rng.Next(4);
            for (int op = 0; op < ops && data.Count > 0; op++)
            {
                int pos = rng.Next(data.Count);
                switch (rng.Next(8))
                {
                    case 0:
                        data[pos] ^= (byte)(1 << rng.Next(8));
                        break;
                    case 1:
                        data[pos] = (byte)rng.Next(256);
                        break;
                    case 2:
                        data[pos] = new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF }[rng.Next(5)];
                        break;
                    case 3:
                    case 4:
                    {
                        if (pos + 4 > data.Count)
                        {
                            pos = Math.Max(0, data.Count - 4);
                        }

                        uint value = interesting32[rng.Next(interesting32.Length)];
                        bool bigEndian = rng.Next(2) == 0;
                        for (int b = 0; b < 4 && pos + b < data.Count; b++)
                        {
                            int shift = bigEndian ? (3 - b) * 8 : b * 8;
                            data[pos + b] = (byte)(value >> shift);
                        }

                        break;
                    }
                    case 5:
                    {
                        int len = 1 + rng.Next(Math.Min(32, data.Count));
                        int src = rng.Next(Math.Max(1, data.Count - len));
                        for (int b = 0; b < len && pos + b < data.Count && src + b < data.Count; b++)
                        {
                            data[pos + b] = data[src + b];
                        }

                        break;
                    }
                    case 6:
                        data.RemoveRange(pos, data.Count - pos);
                        break;
                    default:
                    {
                        int extra = 1 + rng.Next(48);
                        for (int b = 0; b < extra; b++)
                        {
                            data.Insert(Math.Min(pos, data.Count), (byte)rng.Next(256));
                        }

                        break;
                    }
                }
            }

            return data.ToArray();
        }

        private static byte[] MwInvokeFixture<TOwner>(string methodName, params object?[] args)
        {
            MethodInfo[] candidates = typeof(TOwner)
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length)
                .ToArray();
            Assert.True(candidates.Length == 1, $"Expected exactly one fixture builder '{typeof(TOwner).Name}.{methodName}' with {args.Length} parameter(s).");
            return (byte[])candidates[0].Invoke(null, args)!;
        }

        private static byte[] MwPattern(int length, int seed)
        {
            var bytes = new byte[length];
            uint state = (uint)(seed * 2654435761u + 1u);
            for (int i = 0; i < bytes.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                bytes[i] = (byte)state;
            }

            return bytes;
        }

        private static byte[] MwBuildMixedUtfSeed()
        {
            var pool = new MemoryStream();
            pool.Write(Encoding.ASCII.GetBytes("Mixed\0"));
            uint nameA = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("Id\0"));
            uint nameB = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("Label\0"));
            uint nameC = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("Blob\0"));
            uint nameD = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("Zero\0"));
            uint labelOffset = (uint)pool.Position;
            pool.Write(Encoding.ASCII.GetBytes("hello\0"));

            var columns = new List<(byte Flags, uint NameOffset)>
            {
                ((byte)(0x50 | (byte)CriUtfColumnType.UInt16), nameA),
                ((byte)(0x50 | (byte)CriUtfColumnType.String), nameB),
                ((byte)(0x50 | (byte)CriUtfColumnType.Data), nameC),
                ((byte)(0x10 | (byte)CriUtfColumnType.Double), nameD)
            };

            const int rowCount = 6;
            const int rowLength = 2 + 4 + 8;
            byte[] rows = new byte[rowCount * rowLength];
            for (int r = 0; r < rowCount; r++)
            {
                int b = r * rowLength;
                BinaryPrimitives.WriteUInt16BigEndian(rows.AsSpan(b, 2), (ushort)(r * 7));
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(b + 2, 4), labelOffset);
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(b + 6, 4), (uint)(r * 4));
                BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(b + 10, 4), 4u);
            }

            return MwBuildRawUtf(columns, rowLength, rowCount, rows, pool.ToArray(), MwPattern(32, 17));
        }

        private static byte[] MwBuildRawUtf(
            IReadOnlyList<(byte Flags, uint NameOffset)> columns,
            ushort rowLength,
            uint rowCount,
            byte[] rows,
            byte[] stringPool,
            byte[] dataPool)
        {
            int schemaLength = columns.Sum(c => 1 + ((c.Flags & 0x10) != 0 ? 4 : 0));
            int rowsOffset = 24 + schemaLength;
            Assert.True(rowsOffset <= ushort.MaxValue);
            int stringsOffset = rowsOffset + rows.Length;
            int dataOffset = stringsOffset + stringPool.Length;
            int payloadLength = dataOffset + dataPool.Length;

            byte[] result = new byte[8 + payloadLength];
            Encoding.ASCII.GetBytes("@UTF").CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), (uint)payloadLength);
            Span<byte> payload = result.AsSpan(8);
            BinaryPrimitives.WriteUInt16BigEndian(payload.Slice(0, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(payload.Slice(2, 2), (ushort)rowsOffset);
            BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(4, 4), (uint)stringsOffset);
            BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(8, 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(12, 4), 0u);
            BinaryPrimitives.WriteUInt16BigEndian(payload.Slice(16, 2), (ushort)columns.Count);
            BinaryPrimitives.WriteUInt16BigEndian(payload.Slice(18, 2), rowLength);
            BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(20, 4), rowCount);

            int cursor = 24;
            foreach (var (flags, nameOffset) in columns)
            {
                payload[cursor++] = flags;
                if ((flags & 0x10) != 0)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(cursor, 4), nameOffset);
                    cursor += 4;
                }
            }

            rows.CopyTo(payload.Slice(rowsOffset));
            stringPool.CopyTo(payload.Slice(stringsOffset));
            dataPool.CopyTo(payload.Slice(dataOffset));
            return result;
        }

        private static byte[] MwDuplicateFirstUsmStreamChunk(byte[] usm, int copies)
        {
            long offset = 0;
            while (offset + CriUsmParser.ChunkHeaderSize <= usm.Length)
            {
                Assert.True(CriUsmParser.TryParseChunkHeader(
                    usm.AsSpan((int)offset, CriUsmParser.ChunkHeaderSize), offset, usm.Length, out var chunk, out string? error), error);
                long chunkLength = 8L + chunk.ChunkSize;
                if (chunk.DataType == CriUsmDataType.StreamData && chunk.FourCCValue == CriUsmParser.FourCC_SFV)
                {
                    byte[] chunkBytes = usm.AsSpan((int)offset, (int)chunkLength).ToArray();
                    using var ms = new MemoryStream();
                    ms.Write(usm, 0, (int)(offset + chunkLength));
                    for (int i = 0; i < copies; i++)
                    {
                        ms.Write(chunkBytes);
                    }

                    ms.Write(usm, (int)(offset + chunkLength), usm.Length - (int)(offset + chunkLength));
                    return ms.ToArray();
                }

                offset += chunkLength;
            }

            throw new InvalidOperationException("Sample USM has no video stream-data chunk.");
        }

        private static bool MwTryCreateDirectoryLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var process = Process.Start(psi);
                if (process == null || !process.WaitForExit(15000))
                {
                    return false;
                }

                return process.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }

        private static string MwCreateTempDirectory(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void MwDeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static HashSet<string> MwSnapshot(string directory)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(directory))!;
            return Directory.EnumerateFileSystemEntries(parent, "*", SearchOption.TopDirectoryOnly)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static void MwAssertNoWritesOutside(string sandboxParent, string sandbox, HashSet<string> parentEntriesBefore)
        {
            string fullSandboxParent = Path.GetFullPath(sandboxParent);
            string fullSandbox = Path.GetFullPath(sandbox) + Path.DirectorySeparatorChar;
            foreach (string entry in Directory.EnumerateFileSystemEntries(fullSandboxParent, "*", SearchOption.AllDirectories))
            {
                string full = Path.GetFullPath(entry);
                bool inside = full.StartsWith(fullSandbox, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full + Path.DirectorySeparatorChar, fullSandbox, StringComparison.OrdinalIgnoreCase);
                Assert.True(inside, $"Fuzzed demux wrote outside the sandbox: '{Path.GetFileName(full)}'.");
            }

            string tempParent = Path.GetDirectoryName(fullSandboxParent)!;
            var newEntries = Directory.EnumerateFileSystemEntries(tempParent, "escape*", SearchOption.TopDirectoryOnly)
                .Where(e => !parentEntriesBefore.Contains(e))
                .ToArray();
            Assert.Empty(newEntries);
        }

        private sealed class MwNonSeekableStream : Stream
        {
            private readonly byte[] _data;
            private int _position;

            public MwNonSeekableStream(byte[] data)
            {
                _data = data;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => _position;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int available = Math.Min(count, _data.Length - _position);
                if (available <= 0)
                {
                    return 0;
                }

                Buffer.BlockCopy(_data, _position, buffer, offset, available);
                _position += available;
                return available;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class MwRng
        {
            private ulong _state;

            public MwRng(ulong seed)
            {
                _state = seed == 0 ? 0x9E37_79B9_7F4A_7C15UL : seed;
            }

            public int Next(int maxExclusive)
            {
                if (maxExclusive <= 1)
                {
                    return 0;
                }

                _state ^= _state >> 12;
                _state ^= _state << 25;
                _state ^= _state >> 27;
                ulong value = _state * 0x2545_F491_4F6C_DD1DUL;
                return (int)(value % (ulong)maxExclusive);
            }
        }
    }
}
