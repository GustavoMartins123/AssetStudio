#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AudioAndAnimationEditorTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005RawBundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture");

    private static string Fixture60003Bundle =>
        UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005PlayerAssets =>
        UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    [Theory]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void AudioClipEditor_ReplacesStreamedAudioInUnity60005Bundle_DecodesToExactWavAndPreservesSiblingClips(
        UnityFsCompressionMode compression)
    {
        var temp = Directory.CreateTempSubdirectory("as-audio-bundle-streamed-");
        try
        {
            long sinePcmPathId;
            long stereoPcmPathId;
            byte[] originalStereoWav;
            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);
                var sine = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm");
                var stereo = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "stereo_pcm");
                sinePcmPathId = sine.m_PathID;
                stereoPcmPathId = stereo.m_PathID;
                originalStereoWav = AssetExportHelper.PrepareAudioExport(stereo, stereo.m_AudioData.GetData(), Fsb5ExportMode.Wav).Data;
            }

            // Build a 48 kHz stereo 16-bit PCM WAV (0.25s = 12000 frames)
            short[] stereoSamples = GenerateTestPcm16(sampleRate: 48000, channels: 2, frameCount: 12000, freqHz: 660.0);
            byte[] wavBytes = BuildPcm16Wav(stereoSamples, sampleRate: 48000, channels: 2);
            string wavPath = Path.Combine(temp.FullName, "replacement_stereo_48k.wav");
            File.WriteAllBytes(wavPath, wavBytes);

            var spec = AudioClipReplacementSpec.FromWavFile(wavPath, writeToStreamedResource: true);
            Assert.Equal(2, spec.Channels);
            Assert.Equal(48000, spec.Frequency);
            Assert.Equal(16, spec.BitsPerSample);
            Assert.Equal(0.25f, spec.LengthSeconds, precision: 4);
            Assert.Equal(AudioCompressionFormat.PCM, spec.CompressionFormat);
            Assert.True(spec.PayloadBytes.AsSpan().StartsWith("FSB5"u8));

            byte[] sourceBefore = File.ReadAllBytes(Fixture60005Bundle);
            string outBundle = Path.Combine(temp.FullName, $"edited_audio_{compression}.bundle");

            var result = AudioClipEditor.WriteBundleEditedCopy(
                Fixture60005Bundle,
                FixtureEntry,
                sinePcmPathId,
                spec,
                outBundle,
                compression);

            Assert.Equal(outBundle, result.OutputFilePath);
            Assert.Equal(sinePcmPathId, result.PathId);
            Assert.Equal(2, result.Channels);
            Assert.Equal(48000, result.Frequency);
            Assert.Equal(16, result.BitsPerSample);
            Assert.Equal(0.25f, result.LengthSeconds, precision: 4);
            Assert.Equal(AudioCompressionFormat.PCM, result.CompressionFormat);
            Assert.True(result.IsStreamed);
            Assert.NotNull(result.SidecarResourcePath);
            Assert.NotNull(result.BundleRepackResult);
            Assert.Equal(compression, result.BundleRepackResult!.CompressionMode);
            Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60005Bundle));

            using var verifyAm = new AssetsManager();
            verifyAm.LoadFiles(outBundle);
            var verifySf = Assert.Single(verifyAm.assetsFileList);

            // Verify replaced sine_pcm clip metadata, FSB5 decode via PrepareAudioExport & AudioClipConverter, and exact PCM roundtrip
            var editedSine = verifySf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == sinePcmPathId);
            Assert.Equal("sine_pcm", editedSine.m_Name);
            Assert.Equal(2, editedSine.m_Channels);
            Assert.Equal(48000, editedSine.m_Frequency);
            Assert.Equal(16, editedSine.m_BitsPerSample);
            Assert.Equal(0.25f, editedSine.m_Length, precision: 4);
            Assert.Equal(AudioCompressionFormat.PCM, editedSine.m_CompressionFormat);
            Assert.StartsWith("archive:/", editedSine.m_Source, StringComparison.OrdinalIgnoreCase);

            byte[] fsbData = editedSine.m_AudioData.GetData();
            Assert.Equal(spec.PayloadBytes, fsbData);

            var (ext, exportedWav) = AssetExportHelper.PrepareAudioExport(editedSine, fsbData, Fsb5ExportMode.Wav);
            Assert.Equal(".wav", ext);
            Assert.Equal(wavBytes, exportedWav);

            byte[]? converterWav = new AudioClipConverter(editedSine).ConvertToWav();
            Assert.NotNull(converterWav);
            Assert.Equal(wavBytes, converterWav);

            // Verify sibling stereo_pcm in the SAME .resource sidecar decodes byte-for-byte identically
            var untouchedStereo = verifySf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == stereoPcmPathId);
            var (_, siblingWav) = AssetExportHelper.PrepareAudioExport(
                untouchedStereo,
                untouchedStereo.m_AudioData.GetData(),
                Fsb5ExportMode.Wav);
            Assert.Equal(originalStereoWav, siblingWav);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")), siblingWav);

            // Verify TypeTree consumes 100% of object bytes
            var info = verifySf.ObjectInfoDic[sinePcmPathId];
            var objReader = new ObjectReader(verifySf.reader, verifySf, info);
            objReader.Reset();
            var dict = TypeTreeHelper.ReadType(info.serializedType!.m_Type!, objReader);
            Assert.Equal(info.byteSize, objReader.Position - info.byteStart);
            Assert.Equal("sine_pcm", dict["m_Name"]);
            Assert.Equal(false, dict["m_Ambisonic"]);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AudioClipEditor_ReplacesInlineAudioInUnity60005And60003Bundles_AndPreservesStreamedSiblings()
    {
        var temp = Directory.CreateTempSubdirectory("as-audio-bundle-inline-");
        try
        {
            short[] monoSamples = GenerateTestPcm16(sampleRate: 22050, channels: 1, frameCount: 4410, freqHz: 880.0);
            byte[] monoWav = BuildPcm16Wav(monoSamples, sampleRate: 22050, channels: 1);
            var inlineSpec = AudioClipReplacementSpec.FromWavBytes(monoWav, writeToStreamedResource: false);

            foreach (var bundlePath in new[] { Fixture60005Bundle, Fixture60003Bundle })
            {
                long stereoPathId;
                long sinePathId;
                using (var origAm = new AssetsManager())
                {
                    origAm.LoadFiles(bundlePath);
                    var origSf = Assert.Single(origAm.assetsFileList);
                    stereoPathId = origSf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "stereo_pcm").m_PathID;
                    sinePathId = origSf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm").m_PathID;
                }

                string outBundle = Path.Combine(temp.FullName, $"inline_{stereoPathId}.bundle");
                var res = AudioClipEditor.WriteBundleEditedCopy(
                    bundlePath,
                    FixtureEntry,
                    stereoPathId,
                    inlineSpec,
                    outBundle,
                    UnityFsCompressionMode.Lz4HC);

                Assert.False(res.IsStreamed);
                Assert.Null(res.SidecarResourcePath);
                Assert.Equal(1, res.Channels);
                Assert.Equal(22050, res.Frequency);
                Assert.Equal(0.2f, res.LengthSeconds, precision: 4);

                using var verifyAm = new AssetsManager();
                verifyAm.LoadFiles(outBundle);
                var sf = Assert.Single(verifyAm.assetsFileList);

                var edited = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == stereoPathId);
                Assert.Equal(string.Empty, edited.m_Source);
                Assert.Equal(0L, edited.m_Offset);
                Assert.Equal(inlineSpec.PayloadBytes.Length, edited.m_Size);

                var (ext, decodedWav) = AssetExportHelper.PrepareAudioExport(edited, edited.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(".wav", ext);
                Assert.Equal(monoWav, decodedWav);

                // Sibling sine_pcm in .resource remains 100% intact
                var sibling = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == sinePathId);
                var (_, siblingWav) = AssetExportHelper.PrepareAudioExport(sibling, sibling.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")), siblingWav);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AudioClipEditor_ReplacesStandalonePlayerAudio_StreamedAndInline_AndStrippedBundle()
    {
        var temp = Directory.CreateTempSubdirectory("as-audio-standalone-");
        try
        {
            short[] monoSamples = GenerateTestPcm16(sampleRate: 44100, channels: 1, frameCount: 8820, freqHz: 523.25);
            byte[] wavBytes = BuildPcm16Wav(monoSamples, sampleRate: 44100, channels: 1);

            // 1) Standalone streamed (.assets + .resource sidecar)
            var streamedSpec = AudioClipReplacementSpec.FromWavBytes(wavBytes, writeToStreamedResource: true);
            string streamedDir = Path.Combine(temp.FullName, "streamed");
            Directory.CreateDirectory(streamedDir);
            string streamedOut = Path.Combine(streamedDir, "sharedassets0.assets");

            var streamedRes = AudioClipEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 13L, streamedSpec, streamedOut);
            Assert.True(streamedRes.IsStreamed);
            Assert.NotNull(streamedRes.SidecarResourcePath);
            Assert.True(File.Exists(streamedRes.SidecarResourcePath!));

            using (var am = new AssetsManager())
            {
                am.LoadFiles(streamedOut);
                var clip = am.assetsFileList[0].Objects.OfType<AudioClip>().Single(a => a.m_PathID == 13L);
                var (ext, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(".wav", ext);
                Assert.Equal(wavBytes, decodedWav);
            }

            // 2) Standalone inline (no sidecar written)
            var inlineSpec = AudioClipReplacementSpec.FromWavBytes(wavBytes, writeToStreamedResource: false);
            string inlineOut = Path.Combine(temp.FullName, "sharedassets0_inline.assets");
            var inlineRes = AudioClipEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 13L, inlineSpec, inlineOut);
            Assert.False(inlineRes.IsStreamed);
            Assert.Null(inlineRes.SidecarResourcePath);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(inlineOut);
                var clip = am.assetsFileList[0].Objects.OfType<AudioClip>().Single(a => a.m_PathID == 13L);
                var (ext, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(".wav", ext);
                Assert.Equal(wavBytes, decodedWav);
            }

            // 3) Stripped no-TypeTree Unity 6000.5 bundle
            long rawAudioId;
            string rawEntry;
            using (var rawAm = new AssetsManager())
            {
                rawAm.LoadFiles(Fixture60005RawBundle);
                var sf = Assert.Single(rawAm.assetsFileList);
                Assert.DoesNotContain(sf.m_Types, t => t.m_Type?.m_Nodes.Count > 0);
                rawEntry = sf.fileName;
                rawAudioId = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm").m_PathID;
            }

            string rawOut = Path.Combine(temp.FullName, "raw_audio_edited.bundle");
            var rawRes = AudioClipEditor.WriteBundleEditedCopy(Fixture60005RawBundle, rawEntry, rawAudioId, streamedSpec, rawOut);
            Assert.True(rawRes.IsStreamed);

            using (var checkRaw = new AssetsManager())
            {
                checkRaw.LoadFiles(rawOut);
                var clip = checkRaw.assetsFileList[0].Objects.OfType<AudioClip>().Single(a => a.m_PathID == rawAudioId);
                var (_, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(wavBytes, decodedWav);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AudioClipReplacementSpec_SupportsAllWavBitDepthsCustomRatesAndFsb5Import()
    {
        // 1) 8-bit unsigned PCM WAV -> PCM16 FSB5
        {
            byte[] u8 = { 128, 255, 0, 192, 64, 128 };
            byte[] wav = BuildCustomWav(formatTag: 1, channels: 1, sampleRate: 16000, bitsPerSample: 8, sampleBytes: u8);
            var spec = AudioClipReplacementSpec.FromWavBytes(wav);
            Assert.Equal(1, spec.Channels);
            Assert.Equal(16000, spec.Frequency);
            Assert.Equal(16, spec.BitsPerSample);
            byte[]? decodedWav = UnityAudioDecoder.ConvertToWav(spec.PayloadBytes);
            Assert.NotNull(decodedWav);
            Assert.Equal(44 + u8.Length * 2, decodedWav!.Length);
            Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(44, 2)));
            Assert.Equal((short)(127 * 256), BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(46, 2)));
            Assert.Equal((short)(-128 * 256), BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(48, 2)));
        }

        // 2) 24-bit signed PCM WAV -> PCM16 FSB5
        {
            short[] expected = { 0, 12345, -23456, 32767 };
            byte[] pcm24 = new byte[expected.Length * 3];
            for (int i = 0; i < expected.Length; i++)
            {
                pcm24[i * 3 + 0] = 0x55;
                pcm24[i * 3 + 1] = (byte)(expected[i] & 0xFF);
                pcm24[i * 3 + 2] = (byte)((expected[i] >> 8) & 0xFF);
            }
            byte[] wav = BuildCustomWav(formatTag: 1, channels: 2, sampleRate: 44100, bitsPerSample: 24, sampleBytes: pcm24);
            var spec = AudioClipReplacementSpec.FromWavBytes(wav);
            byte[]? decodedWav = UnityAudioDecoder.ConvertToWav(spec.PayloadBytes);
            Assert.NotNull(decodedWav);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], BinaryPrimitives.ReadInt16LittleEndian(decodedWav!.AsSpan(44 + i * 2, 2)));
            }
        }

        // 3) 32-bit signed PCM WAV -> PCM16 FSB5
        {
            short[] expected = { 0, 10000, -20000, -32768 };
            byte[] pcm32 = new byte[expected.Length * 4];
            for (int i = 0; i < expected.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(pcm32.AsSpan(i * 4, 4), expected[i] << 16);
            }
            byte[] wav = BuildCustomWav(formatTag: 1, channels: 1, sampleRate: 48000, bitsPerSample: 32, sampleBytes: pcm32);
            var spec = AudioClipReplacementSpec.FromWavBytes(wav);
            byte[]? decodedWav = UnityAudioDecoder.ConvertToWav(spec.PayloadBytes);
            Assert.NotNull(decodedWav);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], BinaryPrimitives.ReadInt16LittleEndian(decodedWav!.AsSpan(44 + i * 2, 2)));
            }
        }

        // 4) 32-bit IEEE float WAV + non-standard frequency (22000 Hz) and 4 channels (verifies FSB5 FREQUENCY & CHANNELS chunks)
        {
            float[] floats = { 0f, 1f, -1f, 0.5f, -0.5f, 0.25f, -0.25f, float.NaN };
            byte[] f32Bytes = new byte[floats.Length * 4];
            for (int i = 0; i < floats.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(f32Bytes.AsSpan(i * 4, 4), floats[i]);
            }
            byte[] wav = BuildCustomWav(formatTag: 3, channels: 4, sampleRate: 22000, bitsPerSample: 32, sampleBytes: f32Bytes);
            var spec = AudioClipReplacementSpec.FromWavBytes(wav);
            Assert.Equal(4, spec.Channels);
            Assert.Equal(22000, spec.Frequency);
            byte[]? decodedWav = UnityAudioDecoder.ConvertToWav(spec.PayloadBytes);
            Assert.NotNull(decodedWav);
            Assert.Equal(4, BinaryPrimitives.ReadUInt16LittleEndian(decodedWav!.AsSpan(22, 2)));
            Assert.Equal(22000u, BinaryPrimitives.ReadUInt32LittleEndian(decodedWav.AsSpan(24, 4)));
            Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(44, 2)));
            Assert.Equal((short)32767, BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(46, 2)));
            Assert.Equal((short)-32768, BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(48, 2)));
            Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(decodedWav.AsSpan(44 + 7 * 2, 2))); // NaN -> 0
        }

        // 5) FromFsb5Bytes parses real FSB5 payloads (PCM, ADPCM, Vorbis) from the Unity 6000.5 fixture
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            var clips = am.assetsFileList[0].Objects.OfType<AudioClip>().ToDictionary(c => c.m_Name, StringComparer.Ordinal);

            var pcmSpec = AudioClipReplacementSpec.FromFsb5Bytes(clips["sine_pcm"].m_AudioData.GetData());
            Assert.Equal(1, pcmSpec.Channels);
            Assert.Equal(44100, pcmSpec.Frequency);
            Assert.Equal(AudioCompressionFormat.PCM, pcmSpec.CompressionFormat);
            Assert.Equal(0.5f, pcmSpec.LengthSeconds, precision: 3);

            var adpcmSpec = AudioClipReplacementSpec.FromFsb5Bytes(clips["sine_adpcm"].m_AudioData.GetData());
            Assert.Equal(1, adpcmSpec.Channels);
            Assert.Equal(44100, adpcmSpec.Frequency);
            Assert.Equal(AudioCompressionFormat.ADPCM, adpcmSpec.CompressionFormat);

            var vorbisSpec = AudioClipReplacementSpec.FromFsb5Bytes(clips["sine_vorbis"].m_AudioData.GetData());
            Assert.Equal(1, vorbisSpec.Channels);
            Assert.Equal(44100, vorbisSpec.Frequency);
            Assert.Equal(AudioCompressionFormat.Vorbis, vorbisSpec.CompressionFormat);
        }

        // 6) Validation / error guards
        Assert.Throws<InvalidDataException>(() => AudioClipReplacementSpec.FromWavBytes("NOT_A_WAV_FILE_AT_ALL_01234567890123456789012345"u8));
        Assert.Throws<InvalidDataException>(() => AudioClipReplacementSpec.FromFsb5Bytes("NOT_FSB5"u8));
    }

    [Fact]
    public void AudioClipEditor_CreatesNewResourceSidecarOnInlineToStreamedTransition_SupportsFsb5ReplacementAndRejectsInvalidInputs()
    {
        var temp = Directory.CreateTempSubdirectory("as-audio-edge-");
        try
        {
            long sineId;
            long textId;
            byte[] vorbisFsbBytes;
            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);
                sineId = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm").m_PathID;
                textId = sf.Objects.OfType<TextAsset>().First().m_PathID;
                vorbisFsbBytes = sf.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_vorbis").m_AudioData.GetData();
            }

            // 1) Inline first, then re-edit inline -> newly created custom .resource sidecar inside bundle
            short[] toneA = GenerateTestPcm16(sampleRate: 24000, channels: 1, frameCount: 2400, freqHz: 440.0);
            byte[] wavA = BuildPcm16Wav(toneA, sampleRate: 24000, channels: 1);
            string step1Bundle = Path.Combine(temp.FullName, "step1_inline.bundle");
            AudioClipEditor.WriteBundleEditedCopy(
                Fixture60005Bundle,
                FixtureEntry,
                sineId,
                AudioClipReplacementSpec.FromWavBytes(wavA, writeToStreamedResource: false),
                step1Bundle);

            short[] toneB = GenerateTestPcm16(sampleRate: 32000, channels: 2, frameCount: 3200, freqHz: 330.0);
            byte[] wavB = BuildPcm16Wav(toneB, sampleRate: 32000, channels: 2);
            string step2Bundle = Path.Combine(temp.FullName, "step2_new_resource.bundle");
            var step2Res = AudioClipEditor.WriteBundleEditedCopy(
                step1Bundle,
                FixtureEntry,
                sineId,
                AudioClipReplacementSpec.FromWavBytes(wavB, writeToStreamedResource: true, resourceFileName: "custom_audio.resource"),
                step2Bundle);

            Assert.True(step2Res.IsStreamed);
            Assert.Equal("custom_audio.resource", step2Res.SidecarResourcePath);

            using (var verifyAm = new AssetsManager())
            {
                verifyAm.LoadFiles(step2Bundle);
                var clip = verifyAm.assetsFileList[0].Objects.OfType<AudioClip>().Single(a => a.m_PathID == sineId);
                Assert.EndsWith("custom_audio.resource", clip.m_Source, StringComparison.OrdinalIgnoreCase);
                var (ext, decodedWav) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Wav);
                Assert.Equal(".wav", ext);
                Assert.Equal(wavB, decodedWav);
            }

            // 2) Replace PCM clip directly using FromFsb5Bytes (Vorbis FSB5 -> Ogg export)
            var vorbisSpec = AudioClipReplacementSpec.FromFsb5Bytes(vorbisFsbBytes, writeToStreamedResource: true);
            string vorbisBundle = Path.Combine(temp.FullName, "vorbis_replaced.bundle");
            var vorbisRes = AudioClipEditor.WriteBundleEditedCopy(Fixture60005Bundle, FixtureEntry, sineId, vorbisSpec, vorbisBundle);
            Assert.Equal(AudioCompressionFormat.Vorbis, vorbisRes.CompressionFormat);

            using (var verifyVorbis = new AssetsManager())
            {
                verifyVorbis.LoadFiles(vorbisBundle);
                var clip = verifyVorbis.assetsFileList[0].Objects.OfType<AudioClip>().Single(a => a.m_PathID == sineId);
                Assert.Equal(AudioCompressionFormat.Vorbis, clip.m_CompressionFormat);
                var (ext, oggBytes) = AssetExportHelper.PrepareAudioExport(clip, clip.m_AudioData.GetData(), Fsb5ExportMode.Decode);
                Assert.Equal(".ogg", ext);
                Assert.True(oggBytes.AsSpan().StartsWith("OggS"u8));
            }

            // 3) Safety guards: wrong classID rejected and existing output rejected
            Assert.Throws<InvalidDataException>(() =>
                AudioClipEditor.WriteBundleEditedCopy(Fixture60005Bundle, FixtureEntry, textId, vorbisSpec, Path.Combine(temp.FullName, "bad.bundle")));
            Assert.Throws<IOException>(() =>
                AudioClipEditor.WriteBundleEditedCopy(Fixture60005Bundle, FixtureEntry, sineId, vorbisSpec, vorbisBundle));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnimationClipReplacementSpec_ParsesSerializedVersion2CurvesQuotedPathsAndSteppedSlopes()
    {
        const string yaml = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!74 &7400000
            AnimationClip:
              m_Name: "renamed:clip"
              m_Legacy: 1
              m_RotationCurves:
              - serializedVersion: 2
                curve:
                  serializedVersion: 2
                  m_Curve:
                  - serializedVersion: 3
                    time: 0
                    value: {x: 0, y: 0, z: 0, w: 1}
                    inSlope: {x: 0, y: 0, z: 0, w: 0}
                    outSlope: {x: 0, y: 0, z: 0, w: 0}
                  - serializedVersion: 3
                    time: 0.5
                    value: {x: 0, y: 1, z: 0, w: 0}
                    inSlope: {x: 0, y: 0.5, z: 0, w: -0.5}
                    outSlope: {x: 0, y: 0.5, z: 0, w: -0.5}
                path: "rig/arm:left"
              m_FloatCurves:
              - serializedVersion: 2
                curve:
                  serializedVersion: 2
                  m_Curve:
                  - serializedVersion: 3
                    time: 0
                    value: 1
                    inSlope: Infinity
                    outSlope: Infinity
                  - serializedVersion: 3
                    time: 1
                    value: 0
                    inSlope: Infinity
                    outSlope: Infinity
                attribute: m_IsActive
                path: "rig/prop"
                classID: 1
                script: {fileID: 0}
                flags: 0
              m_SampleRate: 45
              m_WrapMode: 2
              m_AnimationClipSettings:
                m_LoopTime: 1
            """;

        var spec = AnimationClipReplacementSpec.FromUnityAnimYaml(yaml);
        Assert.Equal("renamed:clip", spec.ClipName);
        Assert.Equal(true, spec.Legacy);
        Assert.Equal(45f, spec.SampleRate);
        Assert.Equal(2, spec.WrapMode);
        Assert.Equal(true, spec.LoopTime);
        Assert.Equal(2, spec.TotalCurveCount);

        var rot = Assert.Single(spec.RotationCurves);
        Assert.Equal("rig/arm:left", rot.Path);
        Assert.Equal(2, rot.Keyframes.Count);
        Assert.Equal(new Quaternion(0f, 1f, 0f, 0f), rot.Keyframes[1].Value);
        Assert.Equal(0.5f, rot.Keyframes[1].OutSlope.Y);

        var flt = Assert.Single(spec.FloatCurves);
        Assert.Equal("rig/prop", flt.Path);
        Assert.Equal("m_IsActive", flt.Attribute);
        Assert.Equal(ClassIDType.GameObject, flt.ClassId);
        Assert.True(float.IsPositiveInfinity(flt.Keyframes[0].InSlope));
    }

    [Theory]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void AnimationClipEditor_FullYamlExportEditReimportRoundtripInUnity60005Bundle_PreservesAllOtherAssetsByteIdentical(
        UnityFsCompressionMode compression)
    {
        var temp = Directory.CreateTempSubdirectory("as-anim-roundtrip-");
        try
        {
            long clipPathId;
            string exportedAnimPath = Path.Combine(temp.FullName, "fixture_move_original.anim");
            Dictionary<long, byte[]> originalOtherObjectBytes;

            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60005Bundle);
                var sf = Assert.Single(origAm.assetsFileList);
                var clip = sf.Objects.OfType<AnimationClip>().Single(c => c.m_Name == "fixture_move");
                clipPathId = clip.m_PathID;

                var boneHashes = AssetExportHelper.BuildBonePathHash(origAm.assetsFileList);
                var morphNames = AssetExportHelper.BuildMorphChannelNames(origAm.assetsFileList);
                Assert.True(AssetExportHelper.ExportAnimationClipToFile(clip, exportedAnimPath, boneHashes, morphNames));

                originalOtherObjectBytes = SnapshotObjectBytes(sf, excludePathId: clipPathId);
            }

            // 1) Parse the exported original .anim YAML and confirm exact curves extracted
            var parsedOriginal = AnimationClipReplacementSpec.FromUnityAnimFile(exportedAnimPath);
            Assert.Equal("fixture_move", parsedOriginal.ClipName);
            Assert.Equal(60f, parsedOriginal.SampleRate);
            Assert.Equal(0, parsedOriginal.WrapMode);
            Assert.Equal(false, parsedOriginal.Legacy);
            Assert.Equal(false, parsedOriginal.LoopTime);
            Assert.Single(parsedOriginal.PositionCurves);
            Assert.Equal(string.Empty, parsedOriginal.PositionCurves[0].Path);
            Assert.Equal(3, parsedOriginal.PositionCurves[0].Keyframes.Count);
            Assert.Equal(new Vector3(2.5f, 2f, 0f), parsedOriginal.PositionCurves[0].Keyframes[1].Value);
            Assert.Single(parsedOriginal.EulerCurves);
            Assert.Equal("child", parsedOriginal.EulerCurves[0].Path);
            Assert.Equal(2, parsedOriginal.EulerCurves[0].Keyframes.Count);
            Assert.Equal(new Vector3(0f, 0f, 90f), parsedOriginal.EulerCurves[0].Keyframes[1].Value);

            // 2) Modify exported .anim YAML: update sample rate, loop time, keyframes, and add scale + float curves
            string modifiedYaml = File.ReadAllText(exportedAnimPath, Encoding.UTF8)
                .Replace("m_SampleRate: 60", "m_SampleRate: 30", StringComparison.Ordinal)
                .Replace("m_LoopTime: 0", "m_LoopTime: 1", StringComparison.Ordinal)
                .Replace("value: {x: 2.5, y: 2, z: 0}", "value: {x: 7.5, y: 4.25, z: -1.5}", StringComparison.Ordinal)
                .Replace("value: {x: 0, y: 0, z: 90}", "value: {x: 15, y: 45, z: 180}", StringComparison.Ordinal)
                .Replace("  m_ScaleCurves: []",
                    "  m_ScaleCurves:\n" +
                    "  - curve:\n" +
                    "      serializedVersion: 2\n" +
                    "      m_Curve:\n" +
                    "      - serializedVersion: 3\n" +
                    "        time: 0\n" +
                    "        value: {x: 1, y: 1, z: 1}\n" +
                    "        inSlope: {x: 0, y: 0, z: 0}\n" +
                    "        outSlope: {x: 0, y: 0, z: 0}\n" +
                    "        tangentMode: 0\n" +
                    "        weightedMode: 0\n" +
                    "        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}\n" +
                    "        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}\n" +
                    "      - serializedVersion: 3\n" +
                    "        time: 1.5\n" +
                    "        value: {x: 2, y: 2.5, z: 0.5}\n" +
                    "        inSlope: {x: 0, y: 0, z: 0}\n" +
                    "        outSlope: {x: 0, y: 0, z: 0}\n" +
                    "        tangentMode: 0\n" +
                    "        weightedMode: 0\n" +
                    "        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}\n" +
                    "        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}\n" +
                    "      m_PreInfinity: 2\n" +
                    "      m_PostInfinity: 2\n" +
                    "      m_RotationOrder: 4\n" +
                    "    path: child",
                    StringComparison.Ordinal)
                .Replace("  m_FloatCurves: []",
                    "  m_FloatCurves:\n" +
                    "  - curve:\n" +
                    "      serializedVersion: 2\n" +
                    "      m_Curve:\n" +
                    "      - serializedVersion: 3\n" +
                    "        time: 0\n" +
                    "        value: 0\n" +
                    "        inSlope: 0\n" +
                    "        outSlope: 0\n" +
                    "        tangentMode: 0\n" +
                    "        weightedMode: 0\n" +
                    "        inWeight: 0.33333334\n" +
                    "        outWeight: 0.33333334\n" +
                    "      - serializedVersion: 3\n" +
                    "        time: 1.5\n" +
                    "        value: 100\n" +
                    "        inSlope: 0\n" +
                    "        outSlope: 0\n" +
                    "        tangentMode: 0\n" +
                    "        weightedMode: 0\n" +
                    "        inWeight: 0.33333334\n" +
                    "        outWeight: 0.33333334\n" +
                    "      m_PreInfinity: 2\n" +
                    "      m_PostInfinity: 2\n" +
                    "      m_RotationOrder: 4\n" +
                    "    attribute: blendShape.Blink\n" +
                    "    path: child/mesh\n" +
                    "    classID: 137\n" +
                    "    script: {fileID: 0}",
                    StringComparison.Ordinal);

            string modifiedAnimPath = Path.Combine(temp.FullName, "fixture_move_modified.anim");
            File.WriteAllText(modifiedAnimPath, modifiedYaml, Encoding.UTF8);

            var modifiedSpec = AnimationClipReplacementSpec.FromUnityAnimFile(modifiedAnimPath);
            Assert.Equal(4, modifiedSpec.TotalCurveCount);

            byte[] sourceBefore = File.ReadAllBytes(Fixture60005Bundle);
            string outBundle = Path.Combine(temp.FullName, $"edited_anim_{compression}.bundle");

            var editResult = AnimationClipEditor.WriteBundleEditedCopy(
                Fixture60005Bundle,
                FixtureEntry,
                clipPathId,
                modifiedSpec,
                outBundle,
                compression);

            Assert.Equal(outBundle, editResult.OutputFilePath);
            Assert.Equal(clipPathId, editResult.PathId);
            Assert.Equal("fixture_move", editResult.ClipName);
            Assert.Equal(30f, editResult.SampleRate);
            Assert.Equal(1.5f, editResult.DurationSeconds, precision: 4);
            Assert.Equal(4, editResult.CurveCount);
            Assert.NotNull(editResult.BundleRepackResult);
            Assert.Equal(compression, editResult.BundleRepackResult!.CompressionMode);
            Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60005Bundle));

            // 3) Re-open repacked bundle, verify TypeTree exact byte consumption, re-export .anim, and check all other objects byte-identical
            using var verifyAm = new AssetsManager();
            verifyAm.LoadFiles(outBundle);
            var verifySf = Assert.Single(verifyAm.assetsFileList);
            var editedClip = verifySf.Objects.OfType<AnimationClip>().Single(c => c.m_PathID == clipPathId);

            Assert.Equal(30f, editedClip.m_SampleRate);
            Assert.NotNull(editedClip.m_MuscleClip);
            Assert.True(editedClip.m_MuscleClip!.m_LoopTime);
            Assert.Equal(1.5f, editedClip.m_MuscleClip.m_StopTime, precision: 4);
            Assert.Equal(0u, editedClip.m_MuscleClip.m_Clip.m_StreamedClip.curveCount);
            Assert.Equal(0u, editedClip.m_MuscleClip.m_Clip.m_DenseClip.m_CurveCount);

            // TypeTree exact byte consumption check
            var clipInfo = verifySf.ObjectInfoDic[clipPathId];
            var objReader = new ObjectReader(verifySf.reader, verifySf, clipInfo);
            objReader.Reset();
            TypeTreeHelper.ReadType(clipInfo.serializedType!.m_Type!, objReader);
            Assert.Equal(clipInfo.byteSize, objReader.Position - clipInfo.byteStart);

            // Re-export .anim and verify roundtrip (no duplicate curves, exact updated values)
            string reexportedAnimPath = Path.Combine(temp.FullName, "fixture_move_reexported.anim");
            var verifyBones = AssetExportHelper.BuildBonePathHash(verifyAm.assetsFileList);
            var verifyMorphs = AssetExportHelper.BuildMorphChannelNames(verifyAm.assetsFileList);
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(editedClip, reexportedAnimPath, verifyBones, verifyMorphs));

            var reparsed = AnimationClipReplacementSpec.FromUnityAnimFile(reexportedAnimPath);
            Assert.Equal("fixture_move", reparsed.ClipName);
            Assert.Equal(30f, reparsed.SampleRate);
            Assert.Equal(true, reparsed.LoopTime);
            Assert.Equal(4, reparsed.TotalCurveCount);

            var posCurve = Assert.Single(reparsed.PositionCurves);
            Assert.Equal(string.Empty, posCurve.Path);
            Assert.Equal(3, posCurve.Keyframes.Count);
            Assert.Equal(new Vector3(7.5f, 4.25f, -1.5f), posCurve.Keyframes[1].Value);

            var eulerCurve = Assert.Single(reparsed.EulerCurves);
            Assert.Equal("child", eulerCurve.Path);
            Assert.Equal(new Vector3(15f, 45f, 180f), eulerCurve.Keyframes[1].Value);

            var scaleCurve = Assert.Single(reparsed.ScaleCurves);
            Assert.Equal("child", scaleCurve.Path);
            Assert.Equal(1.5f, scaleCurve.Keyframes[1].Time);
            Assert.Equal(new Vector3(2f, 2.5f, 0.5f), scaleCurve.Keyframes[1].Value);

            var floatCurve = Assert.Single(reparsed.FloatCurves);
            Assert.Equal("child/mesh", floatCurve.Path);
            Assert.Equal("blendShape.Blink", floatCurve.Attribute);
            Assert.Equal(ClassIDType.SkinnedMeshRenderer, floatCurve.ClassId);
            Assert.Equal(100f, floatCurve.Keyframes[1].Value);

            // Every other object in the bundle must remain 100% byte-identical
            var verifyOtherBytes = SnapshotObjectBytes(verifySf, excludePathId: clipPathId);
            Assert.Equal(originalOtherObjectBytes.Count, verifyOtherBytes.Count);
            foreach (var (otherId, beforeBytes) in originalOtherObjectBytes)
            {
                Assert.True(verifyOtherBytes.TryGetValue(otherId, out var afterBytes), $"Missing object PathID {otherId}.");
                Assert.Equal(beforeBytes, afterBytes);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnimationClipEditor_SupportsUnity60003Stripped60005AndStandalonePlayerFilesWithAllCurveTypes()
    {
        var temp = Directory.CreateTempSubdirectory("as-anim-variants-");
        try
        {
            var spec = new AnimationClipReplacementSpec(
                clipName: null, // preserve existing m_Name
                sampleRate: 24f,
                wrapMode: 2,
                legacy: false,
                loopTime: true,
                positionCurves: new[]
                {
                    new AnimationVector3Curve("root/hips", new[]
                    {
                        new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 1f, 0f)),
                        new AnimationKeyframe<Vector3>(2f, new Vector3(3f, 2f, -4f), new Vector3(1f, 0.5f, -2f), new Vector3(1f, 0.5f, -2f))
                    })
                },
                rotationCurves: new[]
                {
                    new AnimationQuaternionCurve("root/hips", new[]
                    {
                        new AnimationKeyframe<Quaternion>(0f, new Quaternion(0f, 0f, 0f, 1f)),
                        new AnimationKeyframe<Quaternion>(2f, new Quaternion(0f, 0.70710677f, 0f, 0.70710677f))
                    })
                },
                eulerCurves: new[]
                {
                    new AnimationVector3Curve("root/head", new[]
                    {
                        new AnimationKeyframe<Vector3>(0f, Vector3.Zero),
                        new AnimationKeyframe<Vector3>(1f, new Vector3(0f, 30f, 0f))
                    })
                },
                scaleCurves: new[]
                {
                    new AnimationVector3Curve("root/head", new[]
                    {
                        new AnimationKeyframe<Vector3>(0f, Vector3.One),
                        new AnimationKeyframe<Vector3>(2f, new Vector3(1.25f, 1.25f, 1.25f))
                    })
                },
                floatCurves: new[]
                {
                    new AnimationFloatCurve("root/face", "blendShape.Smile", ClassIDType.SkinnedMeshRenderer, new[]
                    {
                        new AnimationKeyframe<float>(0f, 0f),
                        new AnimationKeyframe<float>(2f, 75f)
                    })
                });

            // 1) Unity 6000.3 bundle (TypeTree without 6000.5 GenericBinding.metaData)
            long id60003;
            using (var am = new AssetsManager())
            {
                am.LoadFiles(Fixture60003Bundle);
                id60003 = am.assetsFileList[0].Objects.OfType<AnimationClip>().Single(c => c.m_Name == "fixture_move").m_PathID;
            }
            string out60003 = Path.Combine(temp.FullName, "anim_60003.bundle");
            var res60003 = AnimationClipEditor.WriteBundleEditedCopy(Fixture60003Bundle, FixtureEntry, id60003, spec, out60003);
            Assert.Equal("fixture_move", res60003.ClipName);
            Assert.Equal(24f, res60003.SampleRate);
            Assert.Equal(2f, res60003.DurationSeconds, precision: 4);
            Assert.Equal(5, res60003.CurveCount);

            // 2) Unity 6000.5 stripped no-TypeTree bundle (binary rewriter)
            long idRaw;
            string rawEntry;
            using (var am = new AssetsManager())
            {
                am.LoadFiles(Fixture60005RawBundle);
                var sf = Assert.Single(am.assetsFileList);
                rawEntry = sf.fileName;
                idRaw = sf.Objects.OfType<AnimationClip>().Single(c => c.m_Name == "fixture_move").m_PathID;
            }
            string outRaw = Path.Combine(temp.FullName, "anim_raw60005.bundle");
            var resRaw = AnimationClipEditor.WriteBundleEditedCopy(Fixture60005RawBundle, rawEntry, idRaw, spec, outRaw);
            Assert.Equal(5, resRaw.CurveCount);

            // 3) Standalone format-23 player-mono sharedassets0.assets (PathID 12 = fixture_move)
            string outStandalone = Path.Combine(temp.FullName, "sharedassets0_anim.assets");
            var resStandalone = AnimationClipEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 12L, spec, outStandalone);
            Assert.Equal("fixture_move", resStandalone.ClipName);
            Assert.Equal(24f, resStandalone.SampleRate);
            Assert.Equal(2f, resStandalone.DurationSeconds, precision: 4);
            Assert.Equal(5, resStandalone.CurveCount);
            Assert.Null(resStandalone.BundleRepackResult);

            using (var checkStandalone = new AssetsManager())
            {
                checkStandalone.LoadFiles(outStandalone);
                var clip = checkStandalone.assetsFileList[0].Objects.OfType<AnimationClip>().Single(c => c.m_PathID == 12L);
                Assert.Equal(24f, clip.m_SampleRate);
                Assert.Equal(2, clip.m_WrapMode);
                Assert.Single(clip.m_PositionCurves);
                Assert.Single(clip.m_RotationCurves);
                Assert.Single(clip.m_EulerCurves);
                Assert.Single(clip.m_ScaleCurves);
                Assert.Single(clip.m_FloatCurves);
                Assert.Equal("root/hips", clip.m_RotationCurves[0].path);
                Assert.Equal(0.70710677f, clip.m_RotationCurves[0].curve.m_Curve[1].value.Y, precision: 5);
            }

            // 4) Safety guards: wrong classID rejected, existing output rejected, invalid YAML rejected
            Assert.Throws<InvalidDataException>(() =>
                AnimationClipEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 13L, spec, Path.Combine(temp.FullName, "wrong_class.assets")));
            Assert.Throws<IOException>(() =>
                AnimationClipEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 12L, spec, outStandalone));
            Assert.Throws<InvalidDataException>(() =>
                AnimationClipReplacementSpec.FromUnityAnimYaml("not an animation clip yaml"));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Dictionary<long, byte[]> SnapshotObjectBytes(SerializedFile sf, long excludePathId)
    {
        var map = new Dictionary<long, byte[]>(sf.m_Objects.Count);
        foreach (var info in sf.m_Objects)
        {
            if (info.m_PathID == excludePathId) continue;
            sf.reader.Position = info.byteStart;
            map[info.m_PathID] = sf.reader.ReadBytes(checked((int)info.byteSize));
        }
        return map;
    }

    private static short[] GenerateTestPcm16(int sampleRate, int channels, int frameCount, double freqHz)
    {
        var samples = new short[checked(frameCount * channels)];
        for (int f = 0; f < frameCount; f++)
        {
            double t = (double)f / sampleRate;
            for (int c = 0; c < channels; c++)
            {
                double phase = 2.0 * Math.PI * (freqHz * (c + 1)) * t;
                samples[f * channels + c] = (short)Math.Round(Math.Sin(phase) * 16000.0);
            }
        }
        return samples;
    }

    private static byte[] BuildPcm16Wav(short[] samples, int sampleRate, int channels)
    {
        byte[] pcmBytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.AsSpan(i * 2, 2), samples[i]);
        }
        return BuildCustomWav(formatTag: 1, channels: (ushort)channels, sampleRate: (uint)sampleRate, bitsPerSample: 16, sampleBytes: pcmBytes);
    }

    private static byte[] BuildCustomWav(ushort formatTag, ushort channels, uint sampleRate, ushort bitsPerSample, byte[] sampleBytes)
    {
        int blockAlign = checked(channels * (bitsPerSample / 8));
        int byteRate = checked((int)sampleRate * blockAlign);
        int dataLen = sampleBytes.Length;
        byte[] wav = new byte[44 + dataLen];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(36 + dataLen)));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), checked((uint)byteRate));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), checked((ushort)blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), checked((uint)dataLen));
        sampleBytes.CopyTo(wav.AsSpan(44));
        return wav;
    }
}
