#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class MultimediaStreamingOptimizationTests
    {
        private const uint KnownTwoModeVorbisCrc32 = 0x2084A5D9u;

        [Fact]
        public void PcmRingBuffer_MultiWrapCircularReadWrite_PreservesOrderAndZeroDrops()
        {
            int computedCapacity = PcmRingBuffer.ComputeCapacityBytes(48000, 2, sizeof(short), 250);
            Assert.True(computedCapacity >= 48000 * 4 / 4);
            Assert.Equal(0, computedCapacity % 4);

            using var ring = new PcmRingBuffer(4096);
            Assert.Equal(4096, ring.CapacityBytes);
            Assert.Equal(0, ring.AvailableBytes);
            Assert.Equal(4096, ring.FreeBytes);
            Assert.Equal(0L, ring.DroppedPackets);

            byte[] source = new byte[4096 * 12 + 373];
            for (int i = 0; i < source.Length; i++)
            {
                source[i] = (byte)((i * 31 + 17) & 0xFF);
            }

            byte[] output = new byte[source.Length];
            int writePos = 0;
            int readPos = 0;
            byte[] readChunk = new byte[509];

            while (readPos < source.Length)
            {
                if (writePos < source.Length)
                {
                    int writeCount = Math.Min(733, source.Length - writePos);
                    int written = ring.TryWrite(source.AsSpan(writePos, writeCount));
                    writePos += written;
                }

                int read = ring.Read(readChunk);
                if (read > 0)
                {
                    readChunk.AsSpan(0, read).CopyTo(output.AsSpan(readPos, read));
                    readPos += read;
                }
            }

            Assert.Equal(source, output);
            Assert.Equal(0, ring.AvailableBytes);
            Assert.Equal(4096, ring.FreeBytes);
            Assert.Equal(0L, ring.DroppedPackets);
        }

        [Fact]
        public async Task PcmRingBuffer_ConcurrentProducerConsumerBackpressure_TransfersAllBytes()
        {
            using var ring = new PcmRingBuffer(4096);
            byte[] expected = new byte[256 * 1024 + 193];
            for (int i = 0; i < expected.Length; i++)
            {
                expected[i] = (byte)((i * 73 + 13) & 0xFF);
            }

            byte[] actual = new byte[expected.Length];
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CancellationToken ct = timeoutCts.Token;

            var producer = Task.Run(() =>
            {
                int offset = 0;
                while (offset < expected.Length)
                {
                    int count = Math.Min(1021, expected.Length - offset);
                    int written = ring.WriteBlocking(expected.AsSpan(offset, count), ct);
                    Assert.Equal(count, written);
                    offset += written;
                }

                ring.CompleteWriting();
            }, ct);

            var consumer = Task.Run(() =>
            {
                int offset = 0;
                byte[] scratch = new byte[613];
                while (true)
                {
                    int read = ring.ReadBlocking(scratch, ct);
                    if (read == 0)
                    {
                        break;
                    }

                    scratch.AsSpan(0, read).CopyTo(actual.AsSpan(offset, read));
                    offset += read;
                }

                return offset;
            }, ct);

            await Task.WhenAll(producer, consumer);
            Assert.Equal(expected.Length, await consumer);
            Assert.Equal(expected, actual);
            Assert.True(ring.IsWriteCompleted);
            Assert.Equal(0L, ring.DroppedPackets);
        }

        [Fact]
        public async Task PcmRingBuffer_ClearCancelAndIdempotentDispose_UnblocksWaiters()
        {
            using (var ring = new PcmRingBuffer(4096))
            {
                byte[] fullBlock = new byte[4096];
                Assert.Equal(4096, ring.TryWrite(fullBlock));
                Assert.Equal(0, ring.TryWrite(new byte[16]));

                using (var cancelWriteCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        Task.Run(() => ring.WriteBlocking(new byte[64], cancelWriteCts.Token)));
                }

                ring.CompleteWriting();
                Assert.True(ring.IsWriteCompleted);
                ring.Clear();
                Assert.False(ring.IsWriteCompleted);
                Assert.Equal(0, ring.AvailableBytes);
                Assert.Equal(4096, ring.FreeBytes);

                using (var cancelReadCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        Task.Run(() => ring.ReadBlocking(new byte[64], cancelReadCts.Token)));
                }

                var readerTask = Task.Run(() => ring.ReadBlocking(new byte[64]));
                ring.CompleteWriting();
                Assert.Equal(0, await readerTask);

                ring.Clear();
                Assert.Equal(4096, ring.TryWrite(fullBlock));
                var blockedWriter = Task.Run(() => ring.WriteBlocking(new byte[128]));
                await Task.Delay(40);
                Assert.False(blockedWriter.IsCompleted);

                ring.Dispose();
                ring.Dispose();
                Assert.Equal(0, await blockedWriter.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(0, ring.FreeBytes);
            }
        }

        [Fact]
        public void WavPcmStream_FormatsDownmixLoopPointsSeekAndLazyRead_MatchExpectedSamples()
        {
            const int frames = 4096;

            byte[] pcm8 = new byte[frames];
            short[] expected8 = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                pcm8[i] = (byte)(i % 256);
                expected8[i] = (short)((pcm8[i] - 128) << 8);
            }
            AssertWavStreamFormatAndSeek(BuildRawWavBytes(22050, 1, 8, 1, pcm8), 22050, 1, expected8);

            short[] expected16 = new short[frames * 2];
            byte[] pcm16 = new byte[expected16.Length * 2];
            for (int i = 0; i < frames; i++)
            {
                short l = (short)(Math.Sin(2.0 * Math.PI * 330.0 * i / 48000.0) * 18000.0);
                short r = (short)(Math.Cos(2.0 * Math.PI * 550.0 * i / 48000.0) * 14000.0);
                expected16[i * 2] = l;
                expected16[i * 2 + 1] = r;
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 4, 2), l);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 4 + 2, 2), r);
            }
            byte[] wav16WithLoop = BuildRawWavBytes(48000, 2, 16, 1, pcm16, loopStart: 512, loopEnd: 3000);
            AssertWavStreamFormatAndSeek(wav16WithLoop, 48000, 2, expected16, expectedLoopStart: 512, expectedLoopEnd: 3000);

            using (var ms = new MemoryStream(wav16WithLoop, writable: false))
            {
                Assert.True(WavPcmStream.TryOpen(ms, leaveOpen: true, out var loopStream, out string? loopErr), loopErr);
                Assert.NotNull(loopStream);
                using (var activeLoopStream = loopStream)
                using (var exported = new MemoryStream())
                {
                    long writtenFrames = activeLoopStream.WriteToWavStream(exported, new AudioSmplLoopInfo(512, 3000));
                    Assert.Equal(frames, writtenFrames);
                    Assert.True(AudioMetadataExporter.TryInspectWav(exported.ToArray(), out var info));
                    Assert.True(info.HasSmplChunk);
                    Assert.Equal((uint?)512u, info.LoopStartSample);
                    Assert.Equal((uint?)3000u, info.LoopEndSample);
                }
            }

            byte[] pcm24 = new byte[frames * 3];
            short[] expected24 = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                int v = (int)(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 5_000_000.0);
                pcm24[i * 3] = (byte)(v & 0xFF);
                pcm24[i * 3 + 1] = (byte)((v >> 8) & 0xFF);
                pcm24[i * 3 + 2] = (byte)((v >> 16) & 0xFF);
                expected24[i] = (short)(pcm24[i * 3 + 1] | (pcm24[i * 3 + 2] << 8));
            }
            AssertWavStreamFormatAndSeek(BuildRawWavBytes(44100, 1, 24, 1, pcm24), 44100, 1, expected24);

            byte[] pcm32 = new byte[frames * 4];
            short[] expected32 = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                int v = (int)(Math.Sin(2.0 * Math.PI * 220.0 * i / 48000.0) * 1_200_000_000.0);
                BinaryPrimitives.WriteInt32LittleEndian(pcm32.AsSpan(i * 4, 4), v);
                expected32[i] = (short)(v >> 16);
            }
            AssertWavStreamFormatAndSeek(BuildRawWavBytes(48000, 1, 32, 1, pcm32), 48000, 1, expected32);

            byte[] pcmFloat = new byte[frames * 4];
            short[] expectedFloat = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                float f = (float)(Math.Sin(2.0 * Math.PI * 660.0 * i / 48000.0) * 0.75);
                BinaryPrimitives.WriteSingleLittleEndian(pcmFloat.AsSpan(i * 4, 4), f);
                float scaled = f < 0f ? f * 32768f : f * 32767f;
                expectedFloat[i] = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
            }
            AssertWavStreamFormatAndSeek(BuildRawWavBytes(48000, 1, 32, 3, pcmFloat), 48000, 1, expectedFloat);

            const int quadFrames = 256;
            byte[] quadPayload = new byte[quadFrames * 4 * 2];
            for (int f = 0; f < quadFrames; f++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(quadPayload.AsSpan(f * 8, 2), 1000);
                BinaryPrimitives.WriteInt16LittleEndian(quadPayload.AsSpan(f * 8 + 2, 2), -1000);
                BinaryPrimitives.WriteInt16LittleEndian(quadPayload.AsSpan(f * 8 + 4, 2), 3000);
                BinaryPrimitives.WriteInt16LittleEndian(quadPayload.AsSpan(f * 8 + 6, 2), -3000);
            }
            byte[] quadWav = BuildRawWavBytes(48000, 4, 16, 1, quadPayload);
            using (var quadMs = new MemoryStream(quadWav, writable: false))
            {
                Assert.True(WavPcmStream.TryOpen(quadMs, leaveOpen: true, out var downmixStream, out string? dmErr, downmixToStereo: true), dmErr);
                Assert.NotNull(downmixStream);
                using (var activeDownmix = downmixStream)
                {
                    Assert.Equal(2, activeDownmix.Channels);
                    short[] stereo = new short[quadFrames * 2];
                    Assert.Equal(quadFrames, activeDownmix.ReadFrames(stereo));
                    float norm = 1f / (1f + 0.70710677f);
                    short expectedLeft = (short)Math.Clamp((int)MathF.Round((1000f / 32768f + 3000f / 32768f * 0.70710677f) * norm * 32767f), short.MinValue, short.MaxValue);
                    short expectedRight = (short)Math.Clamp((int)MathF.Round((-1000f / 32768f + -3000f / 32768f * 0.70710677f) * norm * 32768f), short.MinValue, short.MaxValue);
                    Assert.Equal(expectedLeft, stereo[0]);
                    Assert.Equal(expectedRight, stereo[1]);
                }
            }

            const int largeFrames = 48000 * 10;
            byte[] largePcm = new byte[largeFrames * 4];
            byte[] largeWav = BuildRawWavBytes(48000, 2, 16, 1, largePcm);
            using (var baseMs = new MemoryStream(largeWav, writable: false))
            using (var counting = new CountingSeekableStream(baseMs))
            {
                Assert.True(WavPcmStream.TryOpen(counting, leaveOpen: true, out var lazyStream, out string? lazyErr), lazyErr);
                Assert.NotNull(lazyStream);
                using (var activeLazy = lazyStream)
                {
                    short[] firstChunk = new short[1024 * 2];
                    Assert.Equal(1024, activeLazy.ReadFrames(firstChunk));
                    Assert.True(counting.TotalBytesRead < largeWav.Length / 10,
                        $"Expected lazy read under 10% of stream size, got {counting.TotalBytesRead} / {largeWav.Length}.");
                }
            }
        }

        [Fact]
        public void UnityAudioDecoder_TryOpenPcmStream_Fsb5CodecsSeekAndParity()
        {
            using var tempDir = new TempDirScope("unity_audio_stream");

            byte[] pcm16Data = BuildSinePcm16(2048, 48000, 2);
            byte[] fsbPcm16 = BuildFsb5Single(UnityAudioCodec.Pcm16, 9u, 1u, 2048u, pcm16Data, "pcm16_sub", loopStart: 128u, loopEnd: 1800u, encrypted: false);

            byte[] imaData = Concat(
                BuildImaAdpcmBlock(channels: 2, predictor: 600, stepIndex: 10),
                BuildImaAdpcmBlock(channels: 2, predictor: -400, stepIndex: 14),
                BuildImaAdpcmBlock(channels: 2, predictor: 900, stepIndex: 16),
                BuildImaAdpcmBlock(channels: 2, predictor: -1200, stepIndex: 18));
            byte[] fsbIma = BuildFsb5Single(UnityAudioCodec.ImaAdpcm, 9u, 1u, 256u, imaData, "ima_sub", loopStart: null, loopEnd: null, encrypted: false);

            byte[] fadData = Concat(BuildFadpcmBlock(channels: 2), BuildFadpcmBlock(channels: 2));
            byte[] fsbFad = BuildFsb5Single(UnityAudioCodec.Fadpcm, 9u, 1u, 512u, fadData, "fad_sub", loopStart: null, loopEnd: null, encrypted: false);

            const int gcBlocks = 12;
            byte[] gcData = BuildGcadpcmBlocks(channels: 1, blockCount: gcBlocks);
            byte[] dspCoeff = BuildDspCoeffChunk(channels: 1);
            byte[] fsbGc = BuildFsb5SingleWithChunk(
                UnityAudioCodec.Gcadpcm,
                freqId: 8u,
                chBits: 0u,
                sampleCount: (uint)(gcBlocks * 14),
                sampleData: gcData,
                sampleName: "gc_sub",
                chunkType: 7u,
                chunkPayload: dspCoeff);

            AssertUnityClipStreamMatchesFullDecode(tempDir.Path, "clip_pcm16", fsbPcm16, AudioCompressionFormat.PCM, channels: 2, freq: 48000, seekForward: 1000, seekBackward: 150);
            AssertUnityClipStreamMatchesFullDecode(tempDir.Path, "clip_ima", fsbIma, AudioCompressionFormat.ADPCM, channels: 2, freq: 48000, seekForward: 130, seekBackward: 20);
            AssertUnityClipStreamMatchesFullDecode(tempDir.Path, "clip_fad", fsbFad, AudioCompressionFormat.ADPCM, channels: 2, freq: 48000, seekForward: 300, seekBackward: 40);
            AssertUnityClipStreamMatchesFullDecode(tempDir.Path, "clip_gc", fsbGc, AudioCompressionFormat.GCADPCM, channels: 1, freq: 44100, seekForward: 120, seekBackward: 18);

            byte[] vorbisChunk = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(vorbisChunk.AsSpan(0, 4), KnownTwoModeVorbisCrc32);
            byte[] dummyVorbisPayload = new byte[20];
            BinaryPrimitives.WriteUInt16LittleEndian(dummyVorbisPayload.AsSpan(0, 2), 3);
            dummyVorbisPayload[2] = 0x00;
            dummyVorbisPayload[3] = 0xAA;
            dummyVorbisPayload[4] = 0xBB;
            byte[] fsbVorbis = BuildFsb5SingleWithChunk(
                UnityAudioCodec.Vorbis,
                freqId: 8u,
                chBits: 1u,
                sampleCount: 576u,
                sampleData: dummyVorbisPayload,
                sampleName: "vorbis_sub",
                chunkType: Fsb5VorbisReconstructor.ChunkTypeVorbisData,
                chunkPayload: vorbisChunk);

            var vorbisClip = LoadSingleAudioClip(tempDir.Path, "clip_vorbis_invalid", fsbVorbis, AudioCompressionFormat.Vorbis, channels: 2, frequency: 44100, out var manager);
            using (manager)
            {
                bool opened = UnityAudioDecoder.TryOpenPcmStream(vorbisClip, out var vorbisStream, out string? vorbisError);
                Assert.False(opened);
                Assert.Null(vorbisStream);
                Assert.False(string.IsNullOrWhiteSpace(vorbisError));
            }
        }

        [Fact]
        public void FmodAudioModule_StreamingPlainXorDownmixDisposedAndShortReadPadding()
        {
            using var tempDir = new TempDirScope("fmod_streaming");

            byte[] pcm16Stereo = BuildSinePcm16(512, 48000, 2);
            byte[] plainFsb = BuildFsb5Single(UnityAudioCodec.Pcm16, 9u, 1u, 512u, pcm16Stereo, "hero_hit", loopStart: 64u, loopEnd: 400u, encrypted: false);
            string plainPath = Path.Combine(tempDir.Path, "plain.fsb");
            File.WriteAllBytes(plainPath, plainFsb);

            var module = new FmodAudioModule();
            IExternalStreamingAudioDecoder streamer = module;
            var plainInput = ExternalDiscoveryInput.FromFile(plainPath, tempDir.Path);
            var plainRead = module.ReadContainer(plainInput, ExternalResourceLimits.Default);
            Assert.True(plainRead.Success, plainRead.ErrorMessage);
            var plainSubDesc = Assert.Single(plainRead.Resource!.Streams);

            byte[] expectedPlainWav;
            var plainParsed = FmodBankParser.Parse(plainFsb);
            Assert.True(plainParsed.IsValid);
            var plainSubInfo = Assert.Single(plainParsed.Subsounds);
            using (var ms = new MemoryStream(plainFsb, writable: false))
            using (var outMs = new MemoryStream())
            {
                var dec = FmodBankParser.DecodeSubsoundToStream(ms, plainSubInfo, outMs, injectSmplLoopChunk: false);
                Assert.True(dec.Success, dec.Diagnostic);
                expectedPlainWav = outMs.ToArray();
            }

            Assert.True(streamer.TryOpenPcmStream(plainInput, plainSubDesc, new ExternalDecodeOptions(), out var plainPcm, out _, out string? plainErr), plainErr);
            Assert.NotNull(plainPcm);
            using (var activePlainPcm = plainPcm)
            using (var actualWav = new MemoryStream())
            {
                Assert.True(activePlainPcm.HasLoop);
                Assert.Equal(64L, activePlainPcm.LoopStartFrame);
                Assert.Equal(400L, activePlainPcm.LoopEndFrame);
                activePlainPcm.WriteToWavStream(actualWav);
                Assert.Equal(expectedPlainWav, actualWav.ToArray());
            }

            const string xorKeyText = "SyntheticFmodKey_99";
            byte[] xorKeyBytes = Encoding.UTF8.GetBytes(xorKeyText);
            byte[] encryptedFsb = FmodFsb5Cipher.EncryptBytes(plainFsb, xorKeyBytes, FmodFsbCipherMode.BitReversedKeyXor);
            string encPath = Path.Combine(tempDir.Path, "encrypted.fsb");
            File.WriteAllBytes(encPath, encryptedFsb);

            var profiles = ExternalMiddlewareKeyProfileSet.Empty.WithFmodFsbKey(new FmodFsbKeyProfile
            {
                Name = "fmod_test_profile",
                Pattern = "*.fsb",
                FsbKey = xorKeyText,
                CipherMode = FmodFsbCipherMode.BitReversedKeyXor
            });

            var encModule = new FmodAudioModule { KeyProfiles = profiles };
            var encInput = ExternalDiscoveryInput.FromFile(encPath, tempDir.Path);
            var encRead = encModule.ReadContainer(encInput, ExternalResourceLimits.Default);
            Assert.True(encRead.Success, encRead.ErrorMessage);
            var encSubDesc = Assert.Single(encRead.Resource!.Streams);

            Assert.True(((IExternalStreamingAudioDecoder)encModule).TryOpenPcmStream(
                encInput,
                encSubDesc,
                new ExternalDecodeOptions
                {
                    FsbDecryptionKey = xorKeyText,
                    FsbCipherMode = FmodFsbCipherMode.BitReversedKeyXor,
                    KeyProfiles = profiles
                },
                out var encPcm,
                out _,
                out string? encErr), encErr);
            Assert.NotNull(encPcm);
            using (var activeEncPcm = encPcm)
            using (var actualEncWav = new MemoryStream())
            {
                activeEncPcm.WriteToWavStream(actualEncWav);
                Assert.Equal(expectedPlainWav, actualEncWav.ToArray());
            }

            byte[] pcm4Ch = new byte[128 * 4 * 2];
            for (int f = 0; f < 128; f++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm4Ch.AsSpan(f * 8, 2), 4000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm4Ch.AsSpan(f * 8 + 2, 2), -4000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm4Ch.AsSpan(f * 8 + 4, 2), 8000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm4Ch.AsSpan(f * 8 + 6, 2), -8000);
            }
            byte[] fsb4Ch = BuildFsb5SingleWithChunk(
                UnityAudioCodec.Pcm16,
                freqId: 9u,
                chBits: 2u,
                sampleCount: 128u,
                sampleData: pcm4Ch,
                sampleName: "quad_sub",
                chunkType: 1u,
                chunkPayload: new byte[] { 4 });
            var parsed4Ch = FmodBankParser.Parse(fsb4Ch);
            var sub4Ch = Assert.Single(parsed4Ch.Subsounds);
            Assert.Equal(4, sub4Ch.Channels);
            using (var ms4 = new MemoryStream(fsb4Ch, writable: false))
            {
                Assert.True(FmodSubsoundPcmStream.TryOpen(ms4, sub4Ch, leaveOpen: true, out var dmStream, out string? dmErr, downmixToStereo: true), dmErr);
                Assert.NotNull(dmStream);
                using (var activeDm = dmStream)
                {
                    Assert.Equal(2, activeDm.Channels);
                    short[] buf = new short[128 * 2];
                    Assert.Equal(128, activeDm.ReadFrames(buf));
                    Assert.True(buf[0] > 0);
                    Assert.True(buf[1] < 0);
                }
            }

            using (var backing = new MemoryStream(encryptedFsb, writable: false))
            {
                var xorStream = new FmodXorDecryptingStream(backing, 0L, encryptedFsb.Length, xorKeyBytes, FmodFsbCipherMode.BitReversedKeyXor, leaveOpen: true);
                byte[] magic = new byte[4];
                Assert.Equal(4, xorStream.Read(magic, 0, 4));
                Assert.Equal("FSB5", Encoding.ASCII.GetString(magic));
                Assert.Equal(0L, xorStream.Seek(0L, SeekOrigin.Begin));

                xorStream.Dispose();
                Assert.Throws<ObjectDisposedException>(() => xorStream.Read(magic, 0, 4));
                Assert.Throws<ObjectDisposedException>(() => xorStream.Seek(0L, SeekOrigin.Begin));
                Assert.Throws<ObjectDisposedException>(() => xorStream.Position = 0L);
            }

            long truncateAt = plainSubInfo.SampleDataOffsetInContainer + (256 * 2 * 2);
            using (var backing = new MemoryStream(plainFsb, writable: false))
            using (var shortStream = new ShortReadStream(backing, truncateAt))
            using (var paddedOut = new MemoryStream())
            {
                var res = FmodBankParser.DecodeSubsoundToStream(shortStream, plainSubInfo, paddedOut, injectSmplLoopChunk: false);
                Assert.True(res.Success, res.Diagnostic);
                byte[] paddedWav = paddedOut.ToArray();
                Assert.Equal(44 + 512 * 2 * 2, paddedWav.Length);
                Assert.Equal(
                    expectedPlainWav.AsSpan(44, 256 * 4).ToArray(),
                    paddedWav.AsSpan(44, 256 * 4).ToArray());
                Assert.All(paddedWav.AsSpan(44 + 256 * 4).ToArray(), b => Assert.Equal((byte)0, b));
            }
        }

        [Fact]
        public void WwiseAudioModule_TryOpenPcmStream_Pcm16AndImaAdpcmSeekAndWavParity()
        {
            using var tempDir = new TempDirScope("wwise_streaming");

            byte[] pcmWem = BuildWemPcm16(48000, 2, 1024, loopStart: 128u, loopEnd: 896u);
            byte[] imaWem = BuildWemIma(WwiseWemCodec.ImaAdpcm, 44100, 2, blockAlign: 72, blocks: 8);

            AssertWwiseStreamingRoundtrip(tempDir.Path, "tone_pcm.wem", pcmWem, expectedLoopStart: 128L, expectedLoopEnd: 896L, seekForward: 512, seekBackward: 100);
            AssertWwiseStreamingRoundtrip(tempDir.Path, "tone_ima.wem", imaWem, expectedLoopStart: null, expectedLoopEnd: null, seekForward: 256, seekBackward: 40);
        }

        [Fact]
        public void CriwareAudioModule_TryOpenPcmStream_HcaCipherKeysAndAdxWarmupAndSmpl()
        {
            using var tempDir = new TempDirScope("criware_streaming");
            const ulong keyCode = 0x1122334455667788UL;
            const ushort subKey = 0x2B4D;

            byte[] plainHca = BuildValidSyntheticHca(version: 0x0200, channels: 2, sampleRate: 48000, frameCount: 8, hasLoop: true, loopStartFrame: 1, loopEndFrame: 6, cipherType: 0);
            byte[] encType1 = EncryptHca(plainHca, CriHcaCipher.CipherTypeDefault, keyCode: 0UL, subKey: 0);
            byte[] encType56 = EncryptHca(plainHca, CriHcaCipher.CipherTypeKeyed, keyCode, subKey);

            byte[] refHcaWav;
            short[] refHcaSamples;
            using (var hcaMs = new MemoryStream(plainHca, writable: false))
            using (var outMs = new MemoryStream())
            {
                var dec = CriHcaDecoder.DecodeToStream(hcaMs, outMs, embedSmplLoopChunk: false);
                Assert.True(dec.Success, dec.Diagnostic);
                refHcaWav = outMs.ToArray();
                refHcaSamples = ReadPcm16SamplesFromWav(refHcaWav);
            }

            var criModule = new CriwareAudioModule();
            IExternalStreamingAudioDecoder criStreamer = new CriwareAudioDecoder(criModule);

            string plainHcaPath = Path.Combine(tempDir.Path, "plain.hca");
            File.WriteAllBytes(plainHcaPath, plainHca);
            var plainInput = ExternalDiscoveryInput.FromFile(plainHcaPath, tempDir.Path);
            var plainRead = criModule.ContainerReader.ReadContainer(plainInput, ExternalResourceLimits.Default);
            Assert.True(plainRead.Success, plainRead.ErrorMessage);
            var plainStreamDesc = Assert.Single(plainRead.Resource!.Streams);

            Assert.True(criStreamer.TryOpenPcmStream(plainInput, plainStreamDesc, new ExternalDecodeOptions(), out var plainPcm, out _, out string? plainErr), plainErr);
            Assert.NotNull(plainPcm);
            using (var activePlainPcm = plainPcm)
            {
                using var actualWav = new MemoryStream();
                activePlainPcm.WriteToWavStream(actualWav);
                Assert.Equal(refHcaWav, actualWav.ToArray());

                AssertSeekParity(activePlainPcm, refHcaSamples, seekFrame: 3500, readFrames: 1800);
                AssertSeekParity(activePlainPcm, refHcaSamples, seekFrame: 1100, readFrames: 1500);
            }

            string enc1Path = Path.Combine(tempDir.Path, "enc1.hca");
            File.WriteAllBytes(enc1Path, encType1);
            var enc1Input = ExternalDiscoveryInput.FromFile(enc1Path, tempDir.Path);
            var enc1Read = criModule.ContainerReader.ReadContainer(enc1Input, ExternalResourceLimits.Default);
            Assert.True(enc1Read.Success, enc1Read.ErrorMessage);
            var enc1StreamDesc = Assert.Single(enc1Read.Resource!.Streams);

            Assert.False(criStreamer.TryOpenPcmStream(enc1Input, enc1StreamDesc, new ExternalDecodeOptions(), out _, out var enc1RefuseDiags, out _));
            Assert.Contains(enc1RefuseDiags, d => d.Code == "CRI_DECODE_PROTECTED");

            Assert.True(criStreamer.TryOpenPcmStream(
                enc1Input,
                enc1StreamDesc,
                new ExternalDecodeOptions { DecryptionKey = 0UL },
                out var enc1Pcm,
                out _,
                out string? enc1Err), enc1Err);
            Assert.NotNull(enc1Pcm);
            using (var activeEnc1Pcm = enc1Pcm)
            using (var wav1 = new MemoryStream())
            {
                activeEnc1Pcm.WriteToWavStream(wav1);
                Assert.Equal(refHcaWav, wav1.ToArray());
            }

            string enc56Path = Path.Combine(tempDir.Path, "enc56.hca");
            File.WriteAllBytes(enc56Path, encType56);
            var profiles = ExternalMiddlewareKeyProfileSet.Empty.WithCriwareHcaKey(new CriwareHcaKeyProfile
            {
                Name = "cri_type56_test",
                Pattern = "*.hca",
                KeyCode = keyCode,
                SubKey = subKey
            });
            var enc56Module = new CriwareAudioModule { KeyProfiles = profiles };
            var enc56Input = ExternalDiscoveryInput.FromFile(enc56Path, tempDir.Path);
            var enc56Read = enc56Module.ContainerReader.ReadContainer(enc56Input, ExternalResourceLimits.Default);
            Assert.True(enc56Read.Success, enc56Read.ErrorMessage);
            var enc56StreamDesc = Assert.Single(enc56Read.Resource!.Streams);

            Assert.True(new CriwareAudioDecoder(enc56Module).TryOpenPcmStream(
                enc56Input,
                enc56StreamDesc,
                new ExternalDecodeOptions { DecryptionKey = keyCode, DecryptionSubkey = subKey, KeyProfiles = profiles },
                out var enc56Pcm,
                out _,
                out string? enc56Err), enc56Err);
            Assert.NotNull(enc56Pcm);
            using (var activeEnc56Pcm = enc56Pcm)
            {
                using var wav56 = new MemoryStream();
                activeEnc56Pcm.WriteToWavStream(wav56);
                Assert.Equal(refHcaWav, wav56.ToArray());
                AssertSeekParity(activeEnc56Pcm, refHcaSamples, seekFrame: 2200, readFrames: 1200);
            }

            byte[] adxBytes = BuildAdxStream(version: 3, channels: 2, sampleRate: 24000, totalSamples: 512, hasLoop: true, loopStart: 64, loopEnd: 448, encrypted: false);
            byte[] refAdxWavNoLoop;
            using (var adxMs = new MemoryStream(adxBytes, writable: false))
            using (var loopOut = new MemoryStream())
            using (var rawOut = new MemoryStream())
            {
                var loopRes = CriAdxDecoder.DecodeToStream(adxMs, loopOut, embedSmplLoopChunk: true);
                Assert.True(loopRes.Success, loopRes.Diagnostic);
                Assert.True(loopRes.SmplChunkWritten);

                adxMs.Position = 0;
                var rawRes = CriAdxDecoder.DecodeToStream(adxMs, rawOut, embedSmplLoopChunk: false);
                Assert.True(rawRes.Success, rawRes.Diagnostic);
                refAdxWavNoLoop = rawOut.ToArray();
            }

            short[] refAdxSamples = ReadPcm16SamplesFromWav(refAdxWavNoLoop);
            using (var adxStreamIn = new MemoryStream(adxBytes, writable: false))
            {
                Assert.True(CriAdxPcmStream.TryOpen(adxStreamIn, leaveOpen: true, out var adxPcm, out string? adxErr), adxErr);
                Assert.NotNull(adxPcm);
                using (var activeAdxPcm = adxPcm)
                {
                    Assert.True(activeAdxPcm.HasLoop);
                    Assert.Equal(64L, activeAdxPcm.LoopStartFrame);
                    Assert.Equal(448L, activeAdxPcm.LoopEndFrame);
                    using var adxActual = new MemoryStream();
                    activeAdxPcm.WriteToWavStream(adxActual);
                    Assert.Equal(refAdxWavNoLoop, adxActual.ToArray());

                    AssertSeekParity(activeAdxPcm, refAdxSamples, seekFrame: 256, readFrames: 192);
                    AssertSeekParity(activeAdxPcm, refAdxSamples, seekFrame: 96, readFrames: 128);
                }
            }
        }

        [Fact]
        public void CriUsmParser_TryOpenAudioPcmStreamAndBoundedCreateAudioPreview()
        {
            byte[] adxAudio = BuildAdxStream(version: 3, channels: 2, sampleRate: 44100, totalSamples: 4800, hasLoop: false, loopStart: 0, loopEnd: 0, encrypted: false);
            byte[] refAdxWav;
            using (var refIn = new MemoryStream(adxAudio, writable: false))
            using (var refOut = new MemoryStream())
            {
                var dec = CriAdxDecoder.DecodeToStream(refIn, refOut, embedSmplLoopChunk: false);
                Assert.True(dec.Success, dec.Diagnostic);
                refAdxWav = refOut.ToArray();
            }

            byte[] usmBytes = BuildMinimalUsmWithAdx(adxAudio, sampleRate: 44100, channels: 2, totalSamples: 4800);
            using (var usmMs = new MemoryStream(usmBytes, writable: false))
            {
                Assert.True(CriUsmParser.TryOpenAudioPcmStream(
                    usmMs,
                    "cutscene.usm",
                    out var pcmStream,
                    out var track,
                    out _,
                    out string? error), error);

                Assert.NotNull(track);
                Assert.NotNull(pcmStream);
                using (var activePcm = pcmStream)
                using (var actualWav = new MemoryStream())
                {
                    activePcm.WriteToWavStream(actualWav);
                    Assert.Equal(refAdxWav, actualWav.ToArray());
                }
            }

            using (var usmMs = new MemoryStream(usmBytes, writable: false))
            {
                var preview = CriUsmParser.CreateAudioPreview(
                    usmMs,
                    "cutscene.usm",
                    options: new ExternalPreviewOptions
                    {
                        MaxDurationSeconds = 0.04,
                        MaxPreviewBytes = 4096
                    });
                Assert.True(preview.Success, preview.ErrorMessage);
                Assert.NotNull(preview.WavBytes);
                Assert.True(preview.IsTruncated);
                Assert.True(preview.WavBytes!.Length <= 4096);
                Assert.True(AudioMetadataExporter.TryInspectWav(preview.WavBytes, out var previewInfo));
                Assert.True(previewInfo.DurationSeconds <= 0.045);
            }
        }

        [Fact]
        public void FFmpegAudioTranscoder_TryOpenPcmStream_MatchesTranscodeAndSupportsSeek()
        {
            using var tempDir = new TempDirScope("ffmpeg_audio_stream");
            string fixtureWav = ResolveFixturePath("sine_stereo.wav");
            string transcodedPath = Path.Combine(tempDir.Path, "reference.wav");

            var transcodeResult = FFmpegAudioTranscoder.TryTranscodeToPcmWav(fixtureWav, transcodedPath, CancellationToken.None);
            Assert.True(transcodeResult.Success, transcodeResult.Error);

            short[] referenceSamples;
            int refSampleRate;
            int refChannels;
            Assert.True(WavPcmStream.TryOpenFile(transcodedPath, out var refStream, out string? refErr), refErr);
            Assert.NotNull(refStream);
            using (var activeRefStream = refStream)
            {
                refSampleRate = activeRefStream.SampleRate;
                refChannels = activeRefStream.Channels;
                referenceSamples = ReadAllSamples(activeRefStream);
            }

            Assert.True(FFmpegAudioTranscoder.TryOpenPcmStream(fixtureWav, out var ffStream, out string? ffErr), ffErr);
            Assert.NotNull(ffStream);
            using (var activeFfStream = ffStream)
            {
                Assert.Equal(refSampleRate, activeFfStream.SampleRate);
                Assert.Equal(refChannels, activeFfStream.Channels);
                short[] streamedSamples = ReadAllSamples(activeFfStream);
                Assert.Equal(referenceSamples, streamedSamples);

                long totalFrames = referenceSamples.Length / refChannels;
                if (totalFrames > 64)
                {
                    AssertSeekParity(activeFfStream, referenceSamples, totalFrames / 2, (int)Math.Min(256, totalFrames - totalFrames / 2));
                    AssertSeekParity(activeFfStream, referenceSamples, totalFrames / 6, (int)Math.Min(256, totalFrames - totalFrames / 6));
                }
            }

            using (var fs = new FileStream(fixtureWav, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(FFmpegAudioTranscoder.TryOpenPcmStream(fs, leaveOpen: true, out var bridgeStream, out string? bridgeErr), bridgeErr);
                Assert.NotNull(bridgeStream);
                using (var activeBridge = bridgeStream)
                {
                    short[] bridgeSamples = ReadAllSamples(activeBridge);
                    Assert.Equal(referenceSamples, bridgeSamples);
                }
                Assert.True(fs.CanRead);
            }
        }

        [Fact]
        public void MultiresolutionWaveform_TenMinuteSyntheticStream_BuildsPyramidAndZoomsCompactly()
        {
            const int sampleRate = 48000;
            const long totalFrames = sampleRate * 60L * 10L;
            const long burstStart = sampleRate * 60L * 7L;
            const long burstEnd = burstStart + sampleRate * 2L;

            using var stream = new SyntheticPiecewisePcmStream(sampleRate, totalFrames, burstStart, burstEnd);
            int progressCalls = 0;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memBefore = GC.GetTotalMemory(forceFullCollection: true);

            var waveform = MultiresolutionWaveformBuilder.BuildFromPcmStream(
                stream,
                baseFramesPerBucket: 1024,
                onProgress: _ => Interlocked.Increment(ref progressCalls));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memAfter = GC.GetTotalMemory(forceFullCollection: true);

            Assert.True(progressCalls > 1);
            Assert.Equal(totalFrames, stream.TotalFramesRead);
            Assert.Equal(totalFrames, waveform.TotalFrames);
            Assert.Equal(sampleRate, waveform.SampleRate);
            Assert.Equal(1, waveform.Channels);
            Assert.True(waveform.LevelCount > 2);

            long rawPcmBytes = totalFrames * sizeof(short);
            Assert.True(memAfter - memBefore < rawPcmBytes / 10,
                $"Expected waveform memory far below raw PCM ({rawPcmBytes} bytes), retained delta was {memAfter - memBefore} bytes.");

            var fullBuckets = new WaveformBucket[256];
            waveform.QueryRange(0.0, 1.0, fullBuckets.Length, fullBuckets);
            Assert.True(fullBuckets.Max(b => Math.Max(Math.Abs(b.Min), Math.Abs(b.Max))) > 0.85f);

            var burstBuckets = new WaveformBucket[64];
            waveform.QueryRange((double)burstStart / totalFrames, (double)burstEnd / totalFrames, burstBuckets.Length, burstBuckets);
            Assert.All(burstBuckets, b => Assert.True(b.Rms > 0.5f));

            var quietBuckets = new WaveformBucket[64];
            waveform.QueryRange(0.05, 0.20, quietBuckets.Length, quietBuckets);
            Assert.All(quietBuckets, b => Assert.True(Math.Max(Math.Abs(b.Min), Math.Abs(b.Max)) < 0.05f));

            float[] peaks = waveform.ExtractPeakEnvelope(128);
            Assert.Equal(128, peaks.Length);
            Assert.InRange(peaks.Max(), 0.999f, 1.001f);
        }

        [Fact]
        public void VideoFrameBufferPool_RentReturnReusesBuffersAndDisposesDeterministically()
        {
            using var pool = new VideoFrameBufferPool(maxCachedBytes: 4L * 1024L * 1024L);
            PooledVideoFrame frame1 = pool.Rent(64, 64, 64 * 4, 0.0);
            Assert.Equal(1L, pool.Rents);
            Assert.Equal(1L, pool.ActiveCount);
            Assert.Equal(0L, pool.PoolHits);

            byte[] backing1 = frame1.DangerousGetBuffer();
            frame1.WritableSpan.Fill(0x5A);
            frame1.Dispose();
            frame1.Dispose();

            Assert.True(frame1.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => _ = frame1.Span.Length);
            Assert.Equal(1L, pool.Returns);
            Assert.Equal(0L, pool.ActiveCount);
            Assert.True(pool.CachedBytes >= frame1.ByteLength);

            using (PooledVideoFrame frame2 = pool.Rent(64, 64, 64 * 4, 0.5))
            {
                Assert.Equal(2L, pool.Rents);
                Assert.Equal(1L, pool.PoolHits);
                Assert.Equal(1L, pool.ActiveCount);
                Assert.Same(backing1, frame2.DangerousGetBuffer());
            }

            pool.Dispose();
            pool.Dispose();
            Assert.Equal(0L, pool.CachedBytes);
            Assert.Throws<ObjectDisposedException>(() => pool.Rent(64, 64, 64 * 4, 1.0));
        }

        [Fact]
        public void FFmpegHardwareAccelProbe_GetCapabilities_ReturnsConsistentSnapshot()
        {
            FFmpegHardwareAccelCapabilities caps1 = FFmpegHardwareAccelProbe.GetCapabilities();
            FFmpegHardwareAccelCapabilities caps2 = FFmpegHardwareAccelProbe.GetCapabilities();

            Assert.NotNull(caps1);
            Assert.NotNull(caps1.AvailableDeviceTypes);
            Assert.Equal(caps1.AvailableDeviceTypes.Count > 0, caps1.IsAvailable);
            Assert.Equal(caps1.IsAvailable ? caps1.AvailableDeviceTypes[0] : null, caps1.PreferredDeviceType);
            Assert.Equal(caps1.IsAvailable, caps2.IsAvailable);
            Assert.Equal(caps1.PreferredDeviceType, caps2.PreferredDeviceType);
        }

        [Fact]
        public void FFmpegVideoStreamDecoder_ThumbnailAndFrameReader_ReuseBuffersSeekAndMatchSoftware()
        {
            string videoPath = ResolveFixturePath("fixture_video.webm");
            using var pool = new VideoFrameBufferPool();

            Assert.True(FFmpegVideoStreamDecoder.TryExtractThumbnail(
                videoPath,
                TimeSpan.Zero,
                maxWidth: 320,
                maxHeight: 240,
                pool,
                out var thumbFrame,
                out var thumbMeta,
                out string? thumbErr,
                allowHardwareDecode: true), thumbErr);

            Assert.NotNull(thumbMeta);
            Assert.NotNull(thumbFrame);
            byte[] thumbBytes;
            using (var activeThumbFrame = thumbFrame)
            {
                Assert.True(activeThumbFrame.Width > 0);
                Assert.True(activeThumbFrame.Height > 0);
                Assert.Equal(activeThumbFrame.Width * 4, activeThumbFrame.Stride);
                Assert.Equal(activeThumbFrame.Width, thumbMeta.Width);
                Assert.Equal(activeThumbFrame.Height, thumbMeta.Height);
                Assert.False(string.IsNullOrWhiteSpace(thumbMeta.CodecName));
                thumbBytes = activeThumbFrame.Span.ToArray();
            }

            byte[] swFirstFrame;
            int swFramesRead = 0;
            Assert.True(FFmpegVideoFrameReader.TryOpen(videoPath, out var swReader, out string? swErr, allowHardwareDecode: false), swErr);
            Assert.NotNull(swReader);
            using (var activeSwReader = swReader)
            {
                Assert.False(activeSwReader.UsedHardwareDecode);
                double lastTs = -1.0;
                swFirstFrame = Array.Empty<byte>();
                while (activeSwReader.TryReadNextFrame(pool, out var frame))
                {
                    Assert.NotNull(frame);
                    using (var activeFrame = frame)
                    {
                        Assert.True(activeFrame.TimestampSeconds >= lastTs - 1e-4);
                        lastTs = activeFrame.TimestampSeconds;
                        if (swFramesRead == 0)
                        {
                            swFirstFrame = activeFrame.Span.ToArray();
                        }

                        swFramesRead++;
                    }
                }

                Assert.True(swFramesRead >= 1);
                Assert.True(pool.PoolHits > 0 || swFramesRead == 1);

                Assert.True(activeSwReader.TrySeek(TimeSpan.Zero));
                Assert.True(activeSwReader.TryReadNextFrame(pool, out var rewoundFrame));
                Assert.NotNull(rewoundFrame);
                using (var activeRewoundFrame = rewoundFrame)
                {
                    Assert.Equal(swFirstFrame, activeRewoundFrame.Span.ToArray());
                }
            }

            Assert.True(FFmpegVideoFrameReader.TryOpen(videoPath, out var autoReader, out string? autoErr, allowHardwareDecode: true), autoErr);
            Assert.NotNull(autoReader);
            using (var activeAutoReader = autoReader)
            {
                Assert.True(activeAutoReader.TryReadNextFrame(pool, out var autoFirst));
                Assert.NotNull(autoFirst);
                using (var activeAutoFirst = autoFirst)
                {
                    Assert.Equal(swFirstFrame.Length, activeAutoFirst.ByteLength);
                    Assert.Equal(swFirstFrame, activeAutoFirst.Span.ToArray());
                }
            }

            Assert.NotEmpty(thumbBytes);
        }

        [Fact]
        public void BufferedPcmAudioPlayer_TenMinuteStream_StartsAfterTinyPrefix()
        {
            const int sampleRate = 48000;
            const long totalFrames = sampleRate * 60L * 10L;
            var stream = new SyntheticCountingPcmStream(sampleRate, channels: 1, totalFrames);

            using var firstWrite = new ManualResetEventSlim(false);
            FakePcmStreamSink? createdSink = null;
            using var player = new BufferedPcmAudioPlayer("MockNative", format =>
            {
                createdSink = new FakePcmStreamSink(format, supportsNativeVolume: true, supportsNativePause: true, onFirstWrite: () => firstWrite.Set());
                return createdSink;
            });

            Assert.True(player.LoadStream(stream));
            Assert.Equal(0L, stream.TotalFramesRead);
            Assert.Equal(600_000L, player.DurationMs);

            player.Play(0);
            Assert.True(firstWrite.Wait(TimeSpan.FromSeconds(5)));

            long readAtStart = stream.TotalFramesRead;
            Assert.True(readAtStart > 0);
            Assert.True(readAtStart < totalFrames / 20, $"Expected startup read < 5% of total frames, got {readAtStart} / {totalFrames}.");

            player.ReleaseMedia();
            Assert.True(stream.IsDisposed);
            Assert.NotNull(createdSink);
            Assert.True(createdSink!.Disposed);
        }

        [Fact]
        public void BufferedPcmAudioPlayer_SeekPauseResumeLoopAndLiveVolumeRamp_WorkDeterministically()
        {
            const int sampleRate = 48000;
            const int frames = sampleRate * 2;
            var streamNative = new SyntheticRampPcmStream(sampleRate, frames);
            using var startedNative = new ManualResetEventSlim(false);
            using var secondPlayStarted = new ManualResetEventSlim(false);
            int sinkOrdinal = 0;
            FakePcmStreamSink? firstNativeSink = null;
            FakePcmStreamSink? secondNativeSink = null;
            using (var player = new BufferedPcmAudioPlayer("NativePauseVol", format =>
            {
                int ordinal = Interlocked.Increment(ref sinkOrdinal);
                var created = new FakePcmStreamSink(
                    format,
                    supportsNativeVolume: true,
                    supportsNativePause: true,
                    writeDelayMs: 5,
                    onFirstWrite: () =>
                    {
                        if (ordinal == 1)
                        {
                            startedNative.Set();
                        }
                        else if (ordinal == 2)
                        {
                            secondPlayStarted.Set();
                        }
                    });
                if (ordinal == 1)
                {
                    firstNativeSink = created;
                }
                else if (ordinal == 2)
                {
                    secondNativeSink = created;
                }

                return created;
            }))
            {
                Assert.True(player.LoadStream(streamNative));
                player.SetVolume(65);
                player.Play(0);
                Assert.True(startedNative.Wait(TimeSpan.FromSeconds(5)));

                player.Seek(500);
                player.Seek(1200);
                player.Seek(1900);
                Assert.True(SpinWait.SpinUntil(() => player.IsCompleted, TimeSpan.FromSeconds(5)));
                Assert.NotNull(firstNativeSink);
                Assert.True(firstNativeSink!.FlushedCount >= 1);
                Assert.Equal(0.65, firstNativeSink.LastNativeVolume, 3);

                player.Play(0);
                Assert.True(secondPlayStarted.Wait(TimeSpan.FromSeconds(5)));
                player.Pause();
                Assert.True(player.IsPaused);
                player.Resume();
                Assert.False(player.IsPaused);
                Assert.True(SpinWait.SpinUntil(() => player.IsCompleted, TimeSpan.FromSeconds(5)));
                Assert.NotNull(secondNativeSink);
                Assert.True(secondNativeSink!.PausedCount >= 1);
                Assert.True(secondNativeSink.ResumedCount >= 1);
            }

            var streamSoft = new SyntheticRampPcmStream(sampleRate, sampleRate * 3);
            using var rapidPauseDone = new ManualResetEventSlim(false);
            int triggerOnce = 0;
            FakePcmStreamSink? softSink = null;
            BufferedPcmAudioPlayer? softPlayer = null;
            softPlayer = new BufferedPcmAudioPlayer("SoftPauseVol", format =>
            {
                softSink = new FakePcmStreamSink(
                    format,
                    supportsNativeVolume: false,
                    supportsNativePause: false,
                    writeDelayMs: 2,
                    onBeforeWriteNumber: writeNum =>
                    {
                        if (writeNum == 3 && Interlocked.Exchange(ref triggerOnce, 1) == 0)
                        {
                            softPlayer!.Pause();
                            softPlayer.Resume();
                            rapidPauseDone.Set();
                        }
                    });
                return softSink;
            });

            using (softPlayer)
            {
                Assert.True(softPlayer.LoadStream(streamSoft));
                softPlayer.SetVolume(100);
                softPlayer.Play(0);
                Assert.True(rapidPauseDone.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(SpinWait.SpinUntil(() => streamSoft.SeekCalls >= 1, TimeSpan.FromSeconds(5)));
                softPlayer.ReleaseMedia();
                Assert.True(streamSoft.IsDisposed);
                Assert.NotNull(softSink);
                Assert.True(softSink!.PausedCount >= 1);
                Assert.True(softSink.ResumedCount >= 1);
                Assert.True(softSink.FlushedCount >= 1);
            }

            var pcmFormat = new PcmWaveFormat(48000, 1, 16);
            byte[] constantSource = new byte[480 * 2];
            for (int i = 0; i < 480; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(constantSource.AsSpan(i * 2, 2), 10000);
            }

            byte[] rampOut = new byte[constantSource.Length];
            float currentGain = 1.0f;
            float targetGain = 1.0f;
            int remaining = 0;
            BufferedPcmAudioPlayer.ApplyVolumeWithSmoothRamp(constantSource, rampOut, pcmFormat, 0.5f, 144, ref currentGain, ref targetGain, ref remaining);
            short firstSample = BinaryPrimitives.ReadInt16LittleEndian(rampOut.AsSpan(0, 2));
            short lastSample = BinaryPrimitives.ReadInt16LittleEndian(rampOut.AsSpan(rampOut.Length - 2, 2));
            Assert.True(firstSample > 5000 && firstSample <= 10000);
            Assert.Equal(5000, lastSample);

            byte[] steadyOut = new byte[constantSource.Length];
            BufferedPcmAudioPlayer.ApplyVolumeWithSmoothRamp(constantSource, steadyOut, pcmFormat, 0.5f, 144, ref currentGain, ref targetGain, ref remaining);
            Assert.Equal(5000, BinaryPrimitives.ReadInt16LittleEndian(steadyOut.AsSpan(0, 2)));
        }

        [Fact]
        public void BufferedPcmAudioPlayer_ShortClipPauseResumeAndIdleQuietWindow()
        {
            const int sampleRate = 48000;
            var stream = new SyntheticCountingPcmStream(sampleRate, channels: 1, totalFrames: sampleRate);
            using var wroteEnough = new ManualResetEventSlim(false);
            using var player = new BufferedPcmAudioPlayer("ShortClipMock", format =>
                new FakePcmStreamSink(
                    format,
                    supportsNativeVolume: true,
                    supportsNativePause: true,
                    writeDelayMs: 6,
                    onBeforeWriteNumber: n =>
                    {
                        if (n >= 5)
                        {
                            wroteEnough.Set();
                        }
                    }));

            Assert.True(player.LoadStream(stream));
            player.Play(0);
            Assert.True(wroteEnough.Wait(TimeSpan.FromSeconds(5)));

            player.Pause();
            Thread.Sleep(40);
            long pausedPositionMs = player.GetPositionMs();
            long readsAtPause = stream.TotalFramesRead;
            Assert.InRange(pausedPositionMs, 0L, 1000L);

            Thread.Sleep(250);
            Assert.Equal(readsAtPause, stream.TotalFramesRead);
            Assert.Equal(pausedPositionMs, player.GetPositionMs());

            player.Resume();
            Assert.True(SpinWait.SpinUntil(() => player.IsCompleted, TimeSpan.FromSeconds(5)));
            Assert.Equal(player.DurationMs, player.GetPositionMs());

            player.ReleaseMedia();
            Assert.True(stream.IsDisposed);
            long readsAfterRelease = stream.TotalFramesRead;
            Thread.Sleep(250);
            Assert.Equal(readsAfterRelease, stream.TotalFramesRead);

            player.Dispose();
            player.Dispose();
        }

        [Fact]
        public async Task PcmWaveAudioPreviewBackend_SharedPlayerOwnershipRace_StaleDisposeNeverStopsNewerClip()
        {
            var sharedPlayer = new FakeStreamingPcmPlayer("SharedMock");
            using var loadGate = new SemaphoreSlim(1, 1);

            var backendA = new PcmWaveAudioPreviewBackend(sharedPlayer, loadGate);
            var backendB = new PcmWaveAudioPreviewBackend(sharedPlayer, loadGate);
            var backendCancelled = new PcmWaveAudioPreviewBackend(sharedPlayer, loadGate);

            var streamA = new SyntheticCountingPcmStream(48000, 1, 48000);
            var streamB = new SyntheticCountingPcmStream(48000, 1, 96000);
            var streamCancelled = new SyntheticCountingPcmStream(48000, 1, 48000);

            var mediaA = new AudioPreviewMedia(string.Empty, ".wav", 1000, "clipA") { OpenPcmStream = () => streamA, PreferStreaming = true };
            var mediaB = new AudioPreviewMedia(string.Empty, ".wav", 2000, "clipB") { OpenPcmStream = () => streamB, PreferStreaming = true };

            Assert.True(await backendA.LoadAsync(mediaA, CancellationToken.None));
            Assert.True(await backendA.PlayFromStartAsync(CancellationToken.None));
            Assert.True(sharedPlayer.IsPlaying);

            Assert.True(await backendB.LoadAsync(mediaB, CancellationToken.None));
            Assert.True(await backendB.PlayFromStartAsync(CancellationToken.None));
            int releasesBeforeStaleDispose = sharedPlayer.ReleaseMediaCount;
            int stopsBeforeStaleDispose = sharedPlayer.StopCount;

            backendA.Dispose();
            Assert.Equal(releasesBeforeStaleDispose, sharedPlayer.ReleaseMediaCount);
            Assert.Equal(stopsBeforeStaleDispose, sharedPlayer.StopCount);
            Assert.True(sharedPlayer.IsPlaying);
            Assert.Same(streamB, sharedPlayer.CurrentStream);

            using (var cts = new CancellationTokenSource())
            {
                var mediaCancelAfterOpen = new AudioPreviewMedia(string.Empty, ".wav", 1000, "clipC")
                {
                    OpenPcmStream = () =>
                    {
                        cts.Cancel();
                        return streamCancelled;
                    },
                    PreferStreaming = true
                };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backendCancelled.LoadAsync(mediaCancelAfterOpen, cts.Token));
            }
            Assert.True(streamCancelled.IsDisposed);
            Assert.Equal(releasesBeforeStaleDispose, sharedPlayer.ReleaseMediaCount);
            Assert.Same(streamB, sharedPlayer.CurrentStream);

            backendB.Dispose();
            Assert.Equal(releasesBeforeStaleDispose + 1, sharedPlayer.ReleaseMediaCount);
            Assert.True(streamB.IsDisposed);

            using var service = new AudioPlaybackService(new[]
            {
                new DelegateAudioPreviewBackendFactory(
                    "SharedMock",
                    "Failed to load mock audio.",
                    media => media.IsWave || media.IsStreaming,
                    () => new PcmWaveAudioPreviewBackend(sharedPlayer, loadGate))
            });
            var streamService = new SyntheticCountingPcmStream(48000, 1, 48000);
            var loadResult = await service.LoadAsync("asset_1", _ => new AudioPreviewSource(Array.Empty<byte>(), ".wav", 1000, "mock")
            {
                OpenPcmStream = () => streamService,
                PreferStreaming = true
            });
            Assert.True(loadResult.IsSuccess, loadResult.Message);
            service.SetVolume(55);
            Assert.Equal(55, sharedPlayer.LastVolume);
            service.Dispose();
            Assert.True(streamService.IsDisposed);
        }

        [Fact]
        public void AudioPreviewPayload_Dispose_DropsReferencesAndDeletesOwnedTempFile()
        {
            using var tempDir = new TempDirScope("audio_payload");
            string ownedFile = MediaTempFiles.CreateUniquePath(tempDir.Path, "owned_audio_", ".wav");
            File.WriteAllBytes(ownedFile, new byte[] { 1, 2, 3, 4 });

            var waveform = new MultiresolutionWaveformBuilder(48000, 1, 64).BuildSnapshot();
            var payload = new AudioPreviewPayload
            {
                DecodedSource = new AudioPreviewSource(Array.Empty<byte>(), ".wav", 100, "temp")
                {
                    ExistingFilePath = ownedFile,
                    OwnsExistingFilePath = true
                },
                WaveformPeaks = new[] { 0.25f, 0.75f },
                MultiresolutionWaveform = waveform
            };

            payload.Dispose();
            payload.Dispose();

            Assert.Null(payload.DecodedSource);
            Assert.Empty(payload.WaveformPeaks);
            Assert.Null(payload.MultiresolutionWaveform);
            Assert.False(File.Exists(ownedFile));
        }

        [Fact]
        public async Task VideoPreviewService_ThumbnailCacheHitEvictionClearAndMediaTempFiles()
        {
            using var tempDir = new TempDirScope("video_cache_temp");
            string videoPath = ResolveFixturePath("fixture_video.webm");

            VideoPreviewService.ClearThumbnailCache();
            using var pool = new VideoFrameBufferPool();

            Assert.True(VideoPreviewService.TryExtractFastThumbnail(videoPath, TimeSpan.Zero, 160, 120, pool, out var firstFrame, out var firstMeta, out string? err1), err1);
            Assert.NotNull(firstFrame);
            byte[] firstBytes;
            using (var activeFirstFrame = firstFrame)
            {
                firstBytes = activeFirstFrame.Span.ToArray();
            }

            Assert.True(VideoPreviewService.TryExtractFastThumbnail(videoPath, TimeSpan.Zero, 160, 120, pool, out var cachedFrame, out var cachedMeta, out string? err2), err2);
            Assert.NotNull(cachedFrame);
            using (var activeCachedFrame = cachedFrame)
            {
                Assert.Equal(firstBytes, activeCachedFrame.Span.ToArray());
                Assert.Equal(firstMeta, cachedMeta);
            }

            using (var coordinator = new VideoPreviewSessionCoordinator(tempDir.Path, maxCachedTempFiles: 2))
            {
                string f1 = MediaTempFiles.CreateUniquePath(tempDir.Path, "lru_1_", ".webm");
                string f2 = MediaTempFiles.CreateUniquePath(tempDir.Path, "lru_2_", ".webm");
                string f3 = MediaTempFiles.CreateUniquePath(tempDir.Path, "lru_3_", ".webm");
                File.WriteAllBytes(f1, new byte[] { 10, 20, 30 });
                File.WriteAllBytes(f2, new byte[] { 10, 20, 30, 40 });
                File.WriteAllBytes(f3, new byte[] { 10, 20, 30, 40, 50 });

                long s1 = coordinator.BeginSession("v1");
                Assert.NotNull(await coordinator.PrepareOrReuseFileAsync("v1", s1, _ => new VideoPreviewPreparedFile("v1", f1, 3, true)));
                long s2 = coordinator.BeginSession("v2");
                Assert.NotNull(await coordinator.PrepareOrReuseFileAsync("v2", s2, _ => new VideoPreviewPreparedFile("v2", f2, 4, true)));
                long s3 = coordinator.BeginSession("v3");
                Assert.NotNull(await coordinator.PrepareOrReuseFileAsync("v3", s3, _ => new VideoPreviewPreparedFile("v3", f3, 5, true)));

                Assert.Equal(2, coordinator.CachedTempFileCount);
                Assert.False(File.Exists(f1));

                coordinator.ResetAndClearCache();
                Assert.Equal(0, coordinator.CachedTempFileCount);
                Assert.False(File.Exists(f2));
                Assert.False(File.Exists(f3));
            }

            VerifyThumbnailCacheLruEviction(pool, firstMeta!);

            string immediatePath = MediaTempFiles.CreateUniquePath(tempDir.Path, "tmp_now_", ".bin");
            File.WriteAllBytes(immediatePath, new byte[] { 1, 2, 3 });
            MediaTempFiles.TryDeleteNow(immediatePath);
            Assert.False(File.Exists(immediatePath));

            string trackedExternal = Path.Combine(tempDir.Path, "external_tracked.bin");
            File.WriteAllBytes(trackedExternal, new byte[] { 4, 5, 6 });
            MediaTempFiles.TrackTempPath(trackedExternal);
            Assert.True(MediaTempFiles.TryDeleteImmediatelyOrSchedule(trackedExternal));
            Assert.False(File.Exists(trackedExternal));
        }

        private static void VerifyThumbnailCacheLruEviction(VideoFrameBufferPool pool, VideoThumbnailMetadata sampleMeta)
        {
            Type? cacheType = typeof(VideoPreviewService).GetNestedType("VideoThumbnailCache", BindingFlags.NonPublic);
            Type? keyType = typeof(VideoPreviewService).GetNestedType("ThumbnailCacheKey", BindingFlags.NonPublic);
            Assert.NotNull(cacheType);
            Assert.NotNull(keyType);

            using var frameA = pool.Rent(4, 4, 16, 0.0);
            frameA.WritableSpan.Fill(0x11);
            using var frameB = pool.Rent(4, 4, 16, 1.0);
            frameB.WritableSpan.Fill(0x22);
            using var frameC = pool.Rent(4, 4, 16, 2.0);
            frameC.WritableSpan.Fill(0x33);

            object cache = Activator.CreateInstance(cacheType!, new object[] { (long)(frameA.ByteLength * 2) })!;
            try
            {
                object keyA = Activator.CreateInstance(keyType!, new object[] { "a.webm", 10L, 1L, 0L, 4, 4 })!;
                object keyB = Activator.CreateInstance(keyType!, new object[] { "b.webm", 10L, 1L, 0L, 4, 4 })!;
                object keyC = Activator.CreateInstance(keyType!, new object[] { "c.webm", 10L, 1L, 0L, 4, 4 })!;

                MethodInfo storeMethod = cacheType!.GetMethod("Store", BindingFlags.Public | BindingFlags.Instance)!;
                MethodInfo tryGetMethod = cacheType.GetMethod("TryGet", BindingFlags.Public | BindingFlags.Instance)!;
                MethodInfo clearMethod = cacheType.GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance)!;

                storeMethod.Invoke(cache, new object[] { keyA, frameA, sampleMeta });
                storeMethod.Invoke(cache, new object[] { keyB, frameB, sampleMeta });

                Assert.True(InvokeCacheTryGet(tryGetMethod, cache, keyA, pool, out var hitA));
                hitA?.Dispose();

                storeMethod.Invoke(cache, new object[] { keyC, frameC, sampleMeta });

                Assert.True(InvokeCacheTryGet(tryGetMethod, cache, keyA, pool, out var hitAAgain));
                hitAAgain?.Dispose();
                Assert.False(InvokeCacheTryGet(tryGetMethod, cache, keyB, pool, out var missB));
                missB?.Dispose();
                Assert.True(InvokeCacheTryGet(tryGetMethod, cache, keyC, pool, out var hitC));
                hitC?.Dispose();

                clearMethod.Invoke(cache, null);
                Assert.False(InvokeCacheTryGet(tryGetMethod, cache, keyA, pool, out var missA));
                missA?.Dispose();
                Assert.False(InvokeCacheTryGet(tryGetMethod, cache, keyC, pool, out var missC));
                missC?.Dispose();
            }
            finally
            {
                (cache as IDisposable)?.Dispose();
            }
        }

        [Fact]
        public void WinMmAudioPlayer_NativeInteropStructSizesMatchWin32Contracts()
        {
            Type? mmTimeType = typeof(WinMmAudioPlayer).GetNestedType("MmTime", BindingFlags.NonPublic);
            Type? waveFormatType = typeof(WinMmAudioPlayer).GetNestedType("WaveFormatEx", BindingFlags.NonPublic);
            Type? waveHeaderType = typeof(WinMmAudioPlayer).GetNestedType("WaveHeader", BindingFlags.NonPublic);

            Assert.NotNull(mmTimeType);
            Assert.NotNull(waveFormatType);
            Assert.NotNull(waveHeaderType);

            Assert.Equal(12, Marshal.SizeOf(mmTimeType!));
            Assert.Equal(18, Marshal.SizeOf(waveFormatType!));
            Assert.Equal(IntPtr.Size == 8 ? 48 : 32, Marshal.SizeOf(waveHeaderType!));
        }

        [Fact]
        public void AudioPreviewPreparer_SourceDescriptionOmitsInternalStreamingJargon()
        {
            using var temp = new TempDirScope("audio_desc");
            byte[] pcm = BuildSinePcm16(2048, 44100, 2);
            byte[] fsb = BuildFsb5Single(UnityAudioCodec.Pcm16, 8u, 1u, 2048u, pcm, "sfx_short", loopStart: null, loopEnd: null, encrypted: false);
            AudioClip clip = LoadSingleAudioClip(temp.Path, "sfx_short", fsb, AudioCompressionFormat.Vorbis, 2, 44100, out var manager);
            using (manager)
            {
                string desc = AudioPreviewPreparer.FormatStreamSourceDescription(clip);
                Assert.False(string.IsNullOrWhiteSpace(desc));
                Assert.DoesNotContain("(Stream)", desc, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task PcmWaveAudioPreviewBackend_ShortClipDoesNotPrematurelyEndAtZeroAndCompletesAtEof()
        {
            const long shortDurationMs = 1443;
            using var gate = new SemaphoreSlim(1, 1);
            using var fakePlayer = new ControlledShortClipPcmPlayer(shortDurationMs);
            using var backend = new PcmWaveAudioPreviewBackend(fakePlayer, gate);
            var media = new AudioPreviewMedia(string.Empty, ".wav", shortDurationMs, "FSB -> PCM")
            {
                OpenPcmStream = () => new SyntheticPiecewisePcmStream(sampleRate: 44100, totalFrames: 63638, burstStart: 0, burstEnd: 4096),
                PreferStreaming = true
            };

            Assert.True(await backend.LoadAsync(media, CancellationToken.None));
            Assert.True(await backend.PlayFromStartAsync(CancellationToken.None));

            var serviceTimeline = new MediaTimelineTracker();
            serviceTimeline.Reset(shortDurationMs);
            serviceTimeline.OnMediaOpened(shortDurationMs);

            // Clear _startPending by polling once while actively playing.
            var whilePlaying = backend.PollSnapshot(serviceTimeline, shortDurationMs, Environment.TickCount64);
            Assert.True(whilePlaying.IsPlaying);
            Assert.False(whilePlaying.IsEnded);

            // Even if playback stops at position 0 without reaching EOF, a short clip (< PrematureEndToleranceMs) must not falsely report ended.
            fakePlayer.SetState(isPlaying: false, isPaused: false, isCompleted: false, positionMs: 0);
            var atZero = backend.PollSnapshot(serviceTimeline, shortDurationMs, Environment.TickCount64);
            Assert.False(atZero.IsPlaying);
            Assert.False(atZero.IsEnded);
            Assert.False(backend.IsEnded);

            // Once playback genuinely completes, IsEnded must flip to true cleanly.
            fakePlayer.SetState(isPlaying: false, isPaused: false, isCompleted: true, positionMs: shortDurationMs);
            var atEnd = backend.PollSnapshot(serviceTimeline, shortDurationMs, Environment.TickCount64);
            Assert.True(atEnd.IsEnded);
            Assert.True(backend.IsEnded);
        }

        private sealed class ControlledShortClipPcmPlayer : IStreamingPcmAudioPlayer
        {
            private readonly long _durationMs;
            private IAudioPcmStream? _stream;
            private bool _isPlaying;
            private bool _isPaused;
            private bool _isCompleted;
            private long _positionMs;

            public ControlledShortClipPcmPlayer(long durationMs)
            {
                _durationMs = durationMs;
            }

            public string BackendName => "Controlled Test PCM";
            public long DurationMs => _durationMs;
            public bool IsPlaying => _isPlaying;
            public bool IsPaused => _isPaused;
            public bool IsCompleted => _isCompleted;

            public void SetState(bool isPlaying, bool isPaused, bool isCompleted, long positionMs)
            {
                _isPlaying = isPlaying;
                _isPaused = isPaused;
                _isCompleted = isCompleted;
                _positionMs = positionMs;
            }

            public bool Load(string path) => false;
            public bool Load(PcmWaveData waveData) => false;
            public bool LoadStream(IAudioPcmStream pcmStream)
            {
                _stream?.Dispose();
                _stream = pcmStream;
                return true;
            }

            public void ReleaseMedia()
            {
                _stream?.Dispose();
                _stream = null;
            }

            public AudioPlaybackStateSnapshot GetStateSnapshot() =>
                new(_isPlaying, _isPaused, _isCompleted, _positionMs, _durationMs);

            public bool TryPlay(long positionMs, out string? error)
            {
                Play(positionMs);
                error = null;
                return true;
            }

            public void Play(long positionMs = 0)
            {
                _positionMs = positionMs;
                _isPlaying = true;
                _isPaused = false;
                _isCompleted = false;
            }

            public void Pause()
            {
                _isPlaying = false;
                _isPaused = true;
            }

            public void Resume()
            {
                _isPaused = false;
                _isPlaying = true;
            }

            public void Stop()
            {
                _isPlaying = false;
                _isPaused = false;
                _isCompleted = false;
                _positionMs = 0;
            }

            public void Seek(long positionMs) => _positionMs = positionMs;
            public long GetPositionMs() => _positionMs;
            public void SetVolume(int volume) { }
            public void Dispose() => ReleaseMedia();
        }

        private static bool InvokeCacheTryGet(MethodInfo tryGetMethod, object cache, object key, VideoFrameBufferPool pool, out PooledVideoFrame? frame)
        {
            object?[] args = { key, pool, null, null };
            bool found = (bool)tryGetMethod.Invoke(cache, args)!;
            frame = args[2] as PooledVideoFrame;
            return found;
        }

        private static void AssertWavStreamFormatAndSeek(
            byte[] wavBytes,
            int expectedSampleRate,
            int expectedChannels,
            short[] expectedSamples,
            long? expectedLoopStart = null,
            long? expectedLoopEnd = null)
        {
            using var ms = new MemoryStream(wavBytes, writable: false);
            Assert.True(WavPcmStream.TryOpen(ms, leaveOpen: true, out var stream, out string? error), error);
            Assert.NotNull(stream);
            using (var activeStream = stream)
            {
                Assert.Equal(expectedSampleRate, activeStream.SampleRate);
                Assert.Equal(expectedChannels, activeStream.Channels);
                Assert.True(activeStream.CanSeek);
                Assert.Equal(expectedLoopStart.HasValue, activeStream.HasLoop);
                if (expectedLoopStart.HasValue && expectedLoopEnd.HasValue)
                {
                    Assert.Equal(expectedLoopStart.Value, activeStream.LoopStartFrame);
                    Assert.Equal(expectedLoopEnd.Value, activeStream.LoopEndFrame);
                }

                short[] actual = ReadAllSamples(activeStream);
                Assert.Equal(expectedSamples, actual);

                long totalFrames = expectedSamples.Length / expectedChannels;
                AssertSeekParity(activeStream, expectedSamples, totalFrames * 3 / 4, 256);
                AssertSeekParity(activeStream, expectedSamples, totalFrames / 8, 256);
            }
        }

        private static void AssertUnityClipStreamMatchesFullDecode(
            string tempDir,
            string clipName,
            byte[] fsbBytes,
            AudioCompressionFormat compression,
            int channels,
            int freq,
            long seekForward,
            long seekBackward)
        {
            byte[]? referenceWav = UnityAudioDecoder.ConvertToWav(fsbBytes);
            Assert.NotNull(referenceWav);
            short[] referenceSamples = ReadPcm16SamplesFromWav(referenceWav!);

            AudioClip clip = LoadSingleAudioClip(tempDir, clipName, fsbBytes, compression, channels, freq, out var manager);
            using (manager)
            {
                Assert.True(UnityAudioDecoder.TryOpenPcmStream(clip, out var stream, out string? error), error);
                Assert.NotNull(stream);
                using (var activeStream = stream)
                {
                    Assert.Equal(channels, activeStream.Channels);
                    Assert.Equal(freq, activeStream.SampleRate);
                    short[] streamed = ReadAllSamples(activeStream);
                    Assert.Equal(referenceSamples, streamed);

                    AssertSeekParity(activeStream, referenceSamples, seekForward, Math.Min(64, (int)(activeStream.TotalFrames - seekForward)));
                    AssertSeekParity(activeStream, referenceSamples, seekBackward, Math.Min(64, (int)(activeStream.TotalFrames - seekBackward)));
                }
            }
        }

        private static void AssertWwiseStreamingRoundtrip(
            string tempDir,
            string fileName,
            byte[] wemBytes,
            long? expectedLoopStart,
            long? expectedLoopEnd,
            long seekForward,
            long seekBackward)
        {
            string wemPath = Path.Combine(tempDir, fileName);
            File.WriteAllBytes(wemPath, wemBytes);

            byte[] refWav;
            using (var ms = new MemoryStream(wemBytes, writable: false))
            using (var outMs = new MemoryStream())
            {
                var dec = WwiseWemParser.DecodeToPcmWavStream(ms, outMs, injectSmplLoopChunk: false);
                Assert.True(dec.Success, dec.Diagnostic);
                refWav = outMs.ToArray();
            }

            short[] refSamples = ReadPcm16SamplesFromWav(refWav);
            var module = new WwiseAudioModule();
            var input = ExternalDiscoveryInput.FromFile(wemPath, tempDir);
            var read = module.ReadContainer(input, ExternalResourceLimits.Default);
            Assert.True(read.Success, read.ErrorMessage);
            var streamDesc = Assert.Single(read.Resource!.Streams);

            Assert.True(((IExternalStreamingAudioDecoder)module).TryOpenPcmStream(
                input,
                streamDesc,
                new ExternalDecodeOptions(),
                out var pcmStream,
                out _,
                out string? error), error);
            Assert.NotNull(pcmStream);
            using (var activePcmStream = pcmStream)
            {
                Assert.Equal(expectedLoopStart.HasValue, activePcmStream.HasLoop);
                if (expectedLoopStart.HasValue && expectedLoopEnd.HasValue)
                {
                    Assert.Equal(expectedLoopStart.Value, activePcmStream.LoopStartFrame);
                    Assert.Equal(expectedLoopEnd.Value, activePcmStream.LoopEndFrame);
                }

                using var actualWav = new MemoryStream();
                activePcmStream.WriteToWavStream(actualWav);
                Assert.Equal(refWav, actualWav.ToArray());

                AssertSeekParity(activePcmStream, refSamples, seekForward, 128);
                AssertSeekParity(activePcmStream, refSamples, seekBackward, 128);
            }
        }

        private static void AssertSeekParity(IAudioPcmStream stream, short[] referenceSamples, long seekFrame, int readFrames)
        {
            Assert.True(stream.TrySeekFrame(seekFrame));
            Assert.Equal(seekFrame, stream.PositionFrames);
            short[] actual = new short[readFrames * stream.Channels];
            int got = stream.ReadFrames(actual);
            Assert.Equal(readFrames, got);
            short[] expected = referenceSamples.AsSpan((int)seekFrame * stream.Channels, readFrames * stream.Channels).ToArray();
            Assert.Equal(expected, actual);
        }

        private static short[] ReadAllSamples(IAudioPcmStream stream)
        {
            var collected = new List<short>();
            short[] scratch = new short[512 * stream.Channels];
            while (true)
            {
                int frames = stream.ReadFrames(scratch);
                if (frames <= 0)
                {
                    break;
                }

                int samples = frames * stream.Channels;
                for (int i = 0; i < samples; i++)
                {
                    collected.Add(scratch[i]);
                }
            }

            return collected.ToArray();
        }

        private static short[] ReadPcm16SamplesFromWav(byte[] wavBytes)
        {
            using var ms = new MemoryStream(wavBytes, writable: false);
            Assert.True(WavPcmStream.TryOpen(ms, leaveOpen: true, out var stream, out string? error), error);
            Assert.NotNull(stream);
            using (var activeStream = stream)
            {
                return ReadAllSamples(activeStream);
            }
        }

        private static AudioClip LoadSingleAudioClip(
            string tempDir,
            string clipName,
            byte[] payload,
            AudioCompressionFormat compression,
            int channels,
            int frequency,
            out AssetsManager manager)
        {
            byte[] objBytes = BuildInlineAudioClipBinary(clipName, channels, frequency, 16, 1.0f, payload, compression);
            byte[] serialized = SyntheticSerializedFile.BuildStrippedNativeObjects(
                (int)ClassIDType.AudioClip,
                new byte[16],
                new[] { (1L, objBytes) },
                out _);

            string assetPath = Path.Combine(tempDir, $"{clipName}.assets");
            File.WriteAllBytes(assetPath, serialized);

            manager = new AssetsManager();
            manager.LoadFiles(assetPath);
            var file = Assert.Single(manager.assetsFileList);
            return file.Objects.OfType<AudioClip>().Single();
        }

        private static byte[] BuildInlineAudioClipBinary(
            string name,
            int channels,
            int frequency,
            int bitsPerSample,
            float lengthSeconds,
            byte[] inlinePayload,
            AudioCompressionFormat compressionFormat)
        {
            using var ms = new MemoryStream();
            WriteAlignedString(ms, name);
            WriteI32Le(ms, 0);
            WriteI32Le(ms, channels);
            WriteI32Le(ms, frequency);
            WriteI32Le(ms, bitsPerSample);
            Span<byte> lenBytes = stackalloc byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(lenBytes, lengthSeconds);
            ms.Write(lenBytes);
            ms.Write(new byte[4]);
            WriteI32Le(ms, 0);
            ms.Write(new byte[] { 1, 0, 0, 0 });
            WriteAlignedString(ms, string.Empty);
            WriteU64Le(ms, 0UL);
            WriteU64Le(ms, (ulong)inlinePayload.Length);
            WriteI32Le(ms, (int)compressionFormat);
            ms.Write(inlinePayload);
            return ms.ToArray();
        }

        private static string ResolveFixturePath(string fileName)
        {
            string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            string path = Path.Combine(repoRoot, "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "fixture", "Truth", fileName);
            Assert.True(File.Exists(path), $"Expected fixture file not found: {path}");
            return path;
        }

        private static byte[] BuildRawWavBytes(
            int sampleRate,
            int channels,
            int bitsPerSample,
            ushort formatTag,
            byte[] payload,
            uint? loopStart = null,
            uint? loopEnd = null)
        {
            using var body = new MemoryStream();
            int blockAlign = channels * (bitsPerSample / 8);
            byte[] fmt = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), formatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)(sampleRate * blockAlign));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), (ushort)bitsPerSample);
            WriteRiffChunk(body, "fmt ", fmt);
            WriteRiffChunk(body, "data", payload);
            if (loopStart.HasValue && loopEnd.HasValue)
            {
                byte[] smpl = new byte[60];
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28, 4), 1u);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(44, 4), loopStart.Value);
                BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(48, 4), loopEnd.Value);
                WriteRiffChunk(body, "smpl", smpl);
            }

            return WrapRiff("WAVE", body.ToArray());
        }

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
                uint rawChunk = (3u << 25) | (8u << 1);
                WriteU32Le(shMs, rawChunk);
                WriteU32Le(shMs, loopStart!.Value);
                WriteU32Le(shMs, loopEnd!.Value);
            }

            return FinalizeFsb5(codec, shMs.ToArray(), sampleData, sampleName, encrypted);
        }

        private static byte[] BuildFsb5SingleWithChunk(
            UnityAudioCodec codec,
            uint freqId,
            uint chBits,
            uint sampleCount,
            byte[] sampleData,
            string sampleName,
            uint chunkType,
            byte[] chunkPayload)
        {
            using var shMs = new MemoryStream();
            ulong packed = 1UL
                | ((ulong)(freqId & 0xFu) << 1)
                | ((ulong)(chBits & 0x3u) << 5)
                | (0UL << 7)
                | ((ulong)(sampleCount & 0x3FFFFFFFu) << 34);
            WriteU64Le(shMs, packed);
            uint rawChunk = ((chunkType & 0x7Fu) << 25) | (((uint)chunkPayload.Length & 0xFFFFFFu) << 1);
            WriteU32Le(shMs, rawChunk);
            shMs.Write(chunkPayload);
            return FinalizeFsb5(codec, shMs.ToArray(), sampleData, sampleName, encrypted: false);
        }

        private static byte[] FinalizeFsb5(UnityAudioCodec codec, byte[] sampleHeaders, byte[] sampleData, string sampleName, bool encrypted)
        {
            byte[] nameUtf8 = Encoding.UTF8.GetBytes(sampleName + "\0");
            using var ntMs = new MemoryStream();
            WriteU32Le(ntMs, 4u);
            ntMs.Write(nameUtf8);
            byte[] nameTable = ntMs.ToArray();

            using var ms = new MemoryStream();
            ms.Write("FSB5"u8);
            WriteU32Le(ms, 1u);
            WriteU32Le(ms, 1u);
            WriteU32Le(ms, (uint)sampleHeaders.Length);
            WriteU32Le(ms, (uint)nameTable.Length);
            WriteU32Le(ms, (uint)sampleData.Length);
            WriteU32Le(ms, (uint)codec);
            WriteU32Le(ms, 0u);
            WriteU32Le(ms, encrypted ? 1u : 0u);
            ms.Write(new byte[24]);
            ms.Write(sampleHeaders);
            ms.Write(nameTable);
            ms.Write(sampleData);
            return ms.ToArray();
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

        private static byte[] BuildDspCoeffChunk(int channels)
        {
            byte[] chunk = new byte[channels * 46];
            for (int c = 0; c < channels; c++)
            {
                int baseOff = c * 46;
                BinaryPrimitives.WriteInt16BigEndian(chunk.AsSpan(baseOff, 2), 1024);
                BinaryPrimitives.WriteInt16BigEndian(chunk.AsSpan(baseOff + 2, 2), -256);
                BinaryPrimitives.WriteInt16BigEndian(chunk.AsSpan(baseOff + 4, 2), 768);
                BinaryPrimitives.WriteInt16BigEndian(chunk.AsSpan(baseOff + 6, 2), 128);
            }

            return chunk;
        }

        private static byte[] BuildGcadpcmBlocks(int channels, int blockCount)
        {
            byte[] data = new byte[channels * blockCount * 8];
            for (int b = 0; b < blockCount; b++)
            {
                for (int c = 0; c < channels; c++)
                {
                    int off = (b * channels + c) * 8;
                    data[off] = (byte)((b % 2) << 4 | 2);
                    for (int k = 1; k < 8; k++)
                    {
                        data[off + k] = (byte)(((b * 13 + k * 29 + c) & 0xFF));
                    }
                }
            }

            return data;
        }

        private static byte[] BuildWemPcm16(int sampleRate, int channels, int frames, uint? loopStart, uint? loopEnd)
        {
            return BuildRawWavBytes(sampleRate, channels, 16, 1, BuildSinePcm16(frames, sampleRate, channels), loopStart, loopEnd);
        }

        private static byte[] BuildWemIma(WwiseWemCodec codec, int sampleRate, int channels, int blockAlign, int blocks)
        {
            byte[] payload = new byte[blockAlign * blocks];
            for (int b = 0; b < blocks; b++)
            {
                byte[] blk = BuildImaAdpcmBlock(channels, (short)(450 * (b + 1)), 10);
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
            WriteRiffChunk(body, "fmt ", fmt);
            WriteRiffChunk(body, "data", payload);
            return WrapRiff("WAVE", body.ToArray());
        }

        private static byte[] BuildAdxStream(byte version, byte channels, uint sampleRate, uint totalSamples, bool hasLoop, uint loopStart, uint loopEnd, bool encrypted)
        {
            int copyrightOffset = hasLoop ? 0x3C : 0x20;
            int dataOffset = copyrightOffset + 4;
            int blocksPerCh = (int)((totalSamples + 31) / 32);
            byte[] buf = new byte[dataOffset + blocksPerCh * channels * 18];

            buf[0] = 0x80;
            buf[1] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)copyrightOffset);
            buf[4] = 3;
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
            ushort newHdrCrc = CriHcaDecoder.ComputeCrc16(encrypted.AsSpan(0, headerSize - 2));
            BinaryPrimitives.WriteUInt16BigEndian(encrypted.AsSpan(headerSize - 2, 2), newHdrCrc);

            byte[] encTable = CriHcaCipher.BuildEncryptionTable(cipherType, keyCode, subKey);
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

        private static byte[] BuildMinimalUsmWithAdx(byte[] adxAudio, uint sampleRate, uint channels, uint totalSamples)
        {
            var cridRows = new List<Dictionary<string, object?>>
            {
                new() { ["stmid"] = CriUsmParser.FourCC_CRID, ["chno"] = (short)-1, ["filename"] = "cutscene.usm", ["enc_type"] = (byte)0 },
                new() { ["stmid"] = CriUsmParser.FourCC_SFA, ["chno"] = (short)0, ["filename"] = "audio_adx.adx", ["enc_type"] = (byte)0 }
            };

            byte[] cridTable = BuildUtfTable("CRIUSF_DIR_STREAM",
                new[]
                {
                    new UtfCol("stmid", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("chno", CriUtfColumnType.Int16, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("filename", CriUtfColumnType.String, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("enc_type", CriUtfColumnType.Byte, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                cridRows);

            byte[] sfaHdr = BuildUtfTable("AUDIO_HDRINFO",
                new[]
                {
                    new UtfCol("audio_codec", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("sampling_rate", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("num_channels", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null),
                    new UtfCol("total_samples", CriUtfColumnType.UInt32, CriUtfColumnStorage.HasName | CriUtfColumnStorage.PerRow, null)
                },
                new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["audio_codec"] = 2u,
                        ["sampling_rate"] = sampleRate,
                        ["num_channels"] = channels,
                        ["total_samples"] = totalSamples
                    }
                });

            using var ms = new MemoryStream();
            WriteUsmChunk(ms, CriUsmParser.FourCC_CRID, 0, CriUsmDataType.Header, cridTable);
            WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.Header, sfaHdr);
            WriteUsmChunk(ms, CriUsmParser.FourCC_SFA, 0, CriUsmDataType.StreamData, adxAudio);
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
            BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(20, 4), 1000u);
            s.Write(hdr);
            s.Write(payload);
        }

        private readonly record struct UtfCol(string Name, CriUtfColumnType Type, CriUtfColumnStorage Storage, object? ConstVal);

        private static byte[] BuildUtfTable(string tableName, IReadOnlyList<UtfCol> columns, IReadOnlyList<Dictionary<string, object?>> rows)
        {
            using var strPool = new MemoryStream();
            using var dataPool = new MemoryStream();
            var strCache = new Dictionary<string, uint>(StringComparer.Ordinal);

            uint AddStr(string sVal)
            {
                if (strCache.TryGetValue(sVal, out uint existing)) return existing;
                uint off = (uint)strPool.Position;
                byte[] utf8 = Encoding.UTF8.GetBytes(sVal);
                strPool.Write(utf8);
                strPool.WriteByte(0);
                strCache[sVal] = off;
                return off;
            }

            (uint Offset, uint Length) AddBlob(byte[] blob)
            {
                uint off = (uint)dataPool.Position;
                dataPool.Write(blob);
                return (off, (uint)blob.Length);
            }

            uint tableNameOff = AddStr(tableName);
            using var schemaMs = new MemoryStream();
            ushort rowWidth = 0;

            foreach (var col in columns)
            {
                byte flags = (byte)(((byte)col.Storage << 4) | (byte)col.Type);
                schemaMs.WriteByte(flags);
                if ((col.Storage & CriUtfColumnStorage.HasName) != 0)
                {
                    WriteU32Be(schemaMs, AddStr(col.Name));
                }

                if ((col.Storage & CriUtfColumnStorage.Constant) != 0)
                {
                    WriteUtfCell(schemaMs, col.Type, col.ConstVal, AddStr, AddBlob);
                }
                else if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    rowWidth += (ushort)UtfWireSize(col.Type);
                }
            }

            using var rowsMs = new MemoryStream();
            foreach (var row in rows)
            {
                foreach (var col in columns)
                {
                    if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                    {
                        WriteUtfCell(rowsMs, col.Type, row[col.Name], AddStr, AddBlob);
                    }
                }
            }

            byte[] schemaBytes = schemaMs.ToArray();
            byte[] rowsBytes = rowsMs.ToArray();
            byte[] strBytes = strPool.ToArray();
            byte[] dataBytes = dataPool.ToArray();

            uint rowsOffset = 24u + (uint)schemaBytes.Length;
            uint stringOffset = rowsOffset + (uint)rowsBytes.Length;
            uint dataOffset = stringOffset + (uint)strBytes.Length;
            uint tableSize = dataOffset + (uint)dataBytes.Length;

            using var outMs = new MemoryStream();
            outMs.Write("@UTF"u8);
            WriteU32Be(outMs, tableSize);
            WriteU16Be(outMs, 0);
            WriteU16Be(outMs, (ushort)rowsOffset);
            WriteU32Be(outMs, stringOffset);
            WriteU32Be(outMs, dataOffset);
            WriteU32Be(outMs, tableNameOff);
            WriteU16Be(outMs, (ushort)columns.Count);
            WriteU16Be(outMs, rowWidth);
            WriteU32Be(outMs, (uint)rows.Count);
            outMs.Write(schemaBytes);
            outMs.Write(rowsBytes);
            outMs.Write(strBytes);
            outMs.Write(dataBytes);
            return outMs.ToArray();
        }

        private static void WriteUtfCell(Stream s, CriUtfColumnType type, object? val, Func<string, uint> addStr, Func<byte[], (uint, uint)> addBlob)
        {
            switch (type)
            {
                case CriUtfColumnType.Byte: s.WriteByte((byte)val!); break;
                case CriUtfColumnType.SByte: s.WriteByte(unchecked((byte)(sbyte)val!)); break;
                case CriUtfColumnType.UInt16: WriteU16Be(s, (ushort)val!); break;
                case CriUtfColumnType.Int16: WriteU16Be(s, unchecked((ushort)(short)val!)); break;
                case CriUtfColumnType.UInt32: WriteU32Be(s, (uint)val!); break;
                case CriUtfColumnType.Int32: WriteU32Be(s, unchecked((uint)(int)val!)); break;
                case CriUtfColumnType.UInt64: WriteU64Be(s, (ulong)val!); break;
                case CriUtfColumnType.Int64: WriteU64Be(s, unchecked((ulong)(long)val!)); break;
                case CriUtfColumnType.Single:
                    Span<byte> fb = stackalloc byte[4];
                    BinaryPrimitives.WriteSingleBigEndian(fb, (float)val!);
                    s.Write(fb);
                    break;
                case CriUtfColumnType.Double:
                    Span<byte> db = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(db, (double)val!);
                    s.Write(db);
                    break;
                case CriUtfColumnType.String: WriteU32Be(s, addStr((string)val!)); break;
                case CriUtfColumnType.Data:
                    var (off, len) = addBlob((byte[])val!);
                    WriteU32Be(s, off);
                    WriteU32Be(s, len);
                    break;
                default: throw new NotSupportedException($"Unsupported @UTF column type: {type}");
            }
        }

        private static int UtfWireSize(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
            CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
            CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
            CriUtfColumnType.UInt64 or CriUtfColumnType.Int64 or CriUtfColumnType.Double or CriUtfColumnType.Data => 8,
            _ => throw new NotSupportedException($"Unsupported @UTF column type: {type}")
        };

        private static byte[] WrapRiff(string formType, byte[] body)
        {
            using var ms = new MemoryStream(12 + body.Length);
            ms.Write("RIFF"u8);
            WriteU32Le(ms, (uint)(4 + body.Length));
            ms.Write(Encoding.ASCII.GetBytes(formType));
            ms.Write(body);
            return ms.ToArray();
        }

        private static void WriteRiffChunk(Stream s, string fourCc, byte[] payload)
        {
            s.Write(Encoding.ASCII.GetBytes(fourCc));
            WriteU32Le(s, (uint)payload.Length);
            s.Write(payload);
            if ((payload.Length & 1) != 0)
            {
                s.WriteByte(0);
            }
        }

        private static byte[] Concat(params byte[][] parts)
        {
            int total = 0;
            foreach (byte[] part in parts)
            {
                total += part.Length;
            }

            byte[] result = new byte[total];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, result, offset, part.Length);
                offset += part.Length;
            }

            return result;
        }

        private static void WriteAlignedString(Stream s, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            WriteI32Le(s, utf8.Length);
            s.Write(utf8);
            while ((s.Position & 3) != 0)
            {
                s.WriteByte(0);
            }
        }

        private static void WriteI32Le(Stream s, int v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteU32Le(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteU64Le(Stream s, ulong v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteU16Be(Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            s.Write(b);
        }

        private static void WriteU32Be(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            s.Write(b);
        }

        private static void WriteU64Be(Stream s, ulong v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            s.Write(b);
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
                    if (((value >> i) & 1) != 0)
                    {
                        _buf[_pos >> 3] |= (byte)(1 << (7 - (_pos & 7)));
                    }

                    _pos++;
                }
            }
        }

        private sealed class TempDirScope : IDisposable
        {
            public TempDirScope(string prefix)
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
                Directory.CreateDirectory(Path);
            }

            public string Path { get; }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        private sealed class CountingSeekableStream : Stream
        {
            private readonly Stream _inner;

            public CountingSeekableStream(Stream inner) => _inner = inner;

            public long TotalBytesRead { get; private set; }
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = _inner.Read(buffer, offset, count);
                TotalBytesRead += read;
                return read;
            }

            public override int Read(Span<byte> buffer)
            {
                int read = _inner.Read(buffer);
                TotalBytesRead += read;
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class ShortReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _eofOffset;

            public ShortReadStream(Stream inner, long eofOffset)
            {
                _inner = inner;
                _eofOffset = eofOffset;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_inner.Position >= _eofOffset)
                {
                    return 0;
                }

                int allowed = (int)Math.Min(count, _eofOffset - _inner.Position);
                return _inner.Read(buffer, offset, allowed);
            }

            public override int Read(Span<byte> buffer)
            {
                if (_inner.Position >= _eofOffset)
                {
                    return 0;
                }

                int allowed = (int)Math.Min(buffer.Length, _eofOffset - _inner.Position);
                return _inner.Read(buffer.Slice(0, allowed));
            }

            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class SyntheticPiecewisePcmStream : IAudioPcmStream
        {
            private readonly long _burstStart;
            private readonly long _burstEnd;
            private long _position;
            private long _framesRead;

            public SyntheticPiecewisePcmStream(int sampleRate, long totalFrames, long burstStart, long burstEnd)
            {
                SampleRate = sampleRate;
                TotalFrames = totalFrames;
                _burstStart = burstStart;
                _burstEnd = burstEnd;
            }

            public int SampleRate { get; }
            public int Channels => 1;
            public long TotalFrames { get; }
            public long PositionFrames => _position;
            public long TotalFramesRead => _framesRead;
            public bool CanSeek => true;
            public bool HasLoop => false;
            public long LoopStartFrame => 0;
            public long LoopEndFrame => 0;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                int count = (int)Math.Min(interleavedPcm16.Length, TotalFrames - _position);
                if (count <= 0)
                {
                    return 0;
                }

                for (int i = 0; i < count; i++)
                {
                    long frame = _position + i;
                    short amp = frame >= _burstStart && frame < _burstEnd
                        ? ((frame & 1) == 0 ? (short)30000 : (short)-30000)
                        : (short)0;
                    interleavedPcm16[i] = amp;
                }

                _position += count;
                _framesRead += count;
                return count;
            }

            public bool TrySeekFrame(long frameIndex)
            {
                if (frameIndex < 0 || frameIndex > TotalFrames)
                {
                    return false;
                }

                _position = frameIndex;
                return true;
            }

            public void Dispose()
            {
            }
        }

        private sealed class SyntheticCountingPcmStream : IAudioPcmStream
        {
            private long _position;
            private long _framesRead;
            private int _disposed;

            public SyntheticCountingPcmStream(int sampleRate, int channels, long totalFrames)
            {
                SampleRate = sampleRate;
                Channels = channels;
                TotalFrames = totalFrames;
            }

            public int SampleRate { get; }
            public int Channels { get; }
            public long TotalFrames { get; }
            public long PositionFrames => Interlocked.Read(ref _position);
            public long TotalFramesRead => Interlocked.Read(ref _framesRead);
            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
            public bool CanSeek => true;
            public bool HasLoop => false;
            public long LoopStartFrame => 0;
            public long LoopEndFrame => 0;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                int maxFrames = interleavedPcm16.Length / Channels;
                long current = Interlocked.Read(ref _position);
                int count = (int)Math.Min(maxFrames, TotalFrames - current);
                if (count <= 0)
                {
                    return 0;
                }

                interleavedPcm16.Slice(0, count * Channels).Clear();
                Interlocked.Add(ref _position, count);
                Interlocked.Add(ref _framesRead, count);
                return count;
            }

            public bool TrySeekFrame(long frameIndex)
            {
                if (IsDisposed || frameIndex < 0 || frameIndex > TotalFrames)
                {
                    return false;
                }

                Interlocked.Exchange(ref _position, frameIndex);
                return true;
            }

            public void Dispose()
            {
                Volatile.Write(ref _disposed, 1);
            }
        }

        private sealed class SyntheticRampPcmStream : IAudioPcmStream
        {
            private long _position;
            private int _seekCalls;
            private int _disposed;

            public SyntheticRampPcmStream(int sampleRate, long totalFrames)
            {
                SampleRate = sampleRate;
                TotalFrames = totalFrames;
            }

            public int SampleRate { get; }
            public int Channels => 1;
            public long TotalFrames { get; }
            public long PositionFrames => Interlocked.Read(ref _position);
            public int SeekCalls => Volatile.Read(ref _seekCalls);
            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
            public bool CanSeek => true;
            public bool HasLoop => false;
            public long LoopStartFrame => 0;
            public long LoopEndFrame => 0;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                long current = Interlocked.Read(ref _position);
                int count = (int)Math.Min(interleavedPcm16.Length, TotalFrames - current);
                if (count <= 0)
                {
                    return 0;
                }

                for (int i = 0; i < count; i++)
                {
                    interleavedPcm16[i] = (short)((current + i) & 0x3FFF);
                }

                Interlocked.Add(ref _position, count);
                return count;
            }

            public bool TrySeekFrame(long frameIndex)
            {
                if (IsDisposed || frameIndex < 0 || frameIndex > TotalFrames)
                {
                    return false;
                }

                Interlocked.Increment(ref _seekCalls);
                Interlocked.Exchange(ref _position, frameIndex);
                return true;
            }

            public void Dispose()
            {
                Volatile.Write(ref _disposed, 1);
            }
        }

        private sealed class FakePcmStreamSink : IPcmStreamSink
        {
            private readonly object _lock = new();
            private readonly int _writeDelayMs;
            private readonly Action? _onFirstWrite;
            private readonly Action<int>? _onBeforeWriteNumber;
            private readonly List<byte> _written = new();
            private int _firstWriteSignaled;
            private int _writeCount;

            public FakePcmStreamSink(
                PcmWaveFormat format,
                bool supportsNativeVolume,
                bool supportsNativePause,
                int writeDelayMs = 0,
                Action? onFirstWrite = null,
                Action<int>? onBeforeWriteNumber = null)
            {
                Format = format;
                SupportsNativeVolume = supportsNativeVolume;
                SupportsNativePause = supportsNativePause;
                _writeDelayMs = writeDelayMs;
                _onFirstWrite = onFirstWrite;
                _onBeforeWriteNumber = onBeforeWriteNumber;
            }

            public string SinkName => "FakeStreamSink";
            public PcmWaveFormat Format { get; }
            public bool SupportsNativeVolume { get; }
            public bool SupportsNativePause { get; }
            public float LastNativeVolume { get; private set; } = 1.0f;
            public int PausedCount { get; private set; }
            public int ResumedCount { get; private set; }
            public int FlushedCount { get; private set; }
            public bool Disposed { get; private set; }

            public int GetWrittenByteCount()
            {
                lock (_lock)
                {
                    return _written.Count;
                }
            }

            public void SetVolume(float volume)
            {
                lock (_lock)
                {
                    LastNativeVolume = volume;
                }
            }

            public bool Write(ReadOnlySpan<byte> pcmBytes)
            {
                if (Disposed)
                {
                    return false;
                }

                int writeNumber = Interlocked.Increment(ref _writeCount);
                _onBeforeWriteNumber?.Invoke(writeNumber);
                if (_writeDelayMs > 0)
                {
                    Thread.Sleep(_writeDelayMs);
                }

                lock (_lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    for (int i = 0; i < pcmBytes.Length; i++)
                    {
                        _written.Add(pcmBytes[i]);
                    }
                }

                if (_onFirstWrite != null && Interlocked.Exchange(ref _firstWriteSignaled, 1) == 0)
                {
                    _onFirstWrite();
                }

                return !Disposed;
            }

            public void Pause()
            {
                lock (_lock)
                {
                    PausedCount++;
                    if (!SupportsNativePause)
                    {
                        FlushedCount++;
                    }
                }
            }

            public void Resume()
            {
                lock (_lock)
                {
                    ResumedCount++;
                }
            }

            public void Flush()
            {
                lock (_lock)
                {
                    FlushedCount++;
                }
            }

            public void Drain()
            {
            }

            public long GetLatencyMs() => 0L;

            public void Dispose()
            {
                lock (_lock)
                {
                    Disposed = true;
                }
            }
        }

        private sealed class FakeStreamingPcmPlayer : IStreamingPcmAudioPlayer
        {
            private readonly object _lock = new();
            private IAudioPcmStream? _currentStream;
            private long _durationMs;
            private long _positionMs;
            private bool _isPlaying;
            private bool _isPaused;
            private bool _isCompleted;
            private int _releaseMediaCount;
            private int _stopCount;
            private int _lastVolume = 80;

            public FakeStreamingPcmPlayer(string backendName) => BackendName = backendName;

            public string BackendName { get; }
            public long DurationMs { get { lock (_lock) { return _durationMs; } } }
            public bool IsPlaying { get { lock (_lock) { return _isPlaying; } } }
            public bool IsPaused { get { lock (_lock) { return _isPaused; } } }
            public bool IsCompleted { get { lock (_lock) { return _isCompleted; } } }
            public int ReleaseMediaCount => Volatile.Read(ref _releaseMediaCount);
            public int StopCount => Volatile.Read(ref _stopCount);
            public int LastVolume => Volatile.Read(ref _lastVolume);
            public IAudioPcmStream? CurrentStream { get { lock (_lock) { return _currentStream; } } }

            public bool Load(string path) => false;
            public bool Load(PcmWaveData waveData) => false;

            public bool LoadStream(IAudioPcmStream pcmStream)
            {
                IAudioPcmStream? previous;
                lock (_lock)
                {
                    previous = _currentStream;
                    _currentStream = pcmStream;
                    _durationMs = PcmWaveFormat.FramesToMilliseconds(pcmStream.TotalFrames, pcmStream.SampleRate);
                    _positionMs = 0L;
                    _isPlaying = false;
                    _isPaused = false;
                    _isCompleted = false;
                }

                previous?.Dispose();
                return true;
            }

            public void ReleaseMedia()
            {
                Interlocked.Increment(ref _releaseMediaCount);
                IAudioPcmStream? toDispose;
                lock (_lock)
                {
                    toDispose = _currentStream;
                    _currentStream = null;
                    _durationMs = 0L;
                    _positionMs = 0L;
                    _isPlaying = false;
                    _isPaused = false;
                    _isCompleted = false;
                }

                toDispose?.Dispose();
            }

            public AudioPlaybackStateSnapshot GetStateSnapshot()
            {
                lock (_lock)
                {
                    return new AudioPlaybackStateSnapshot(_isPlaying, _isPaused, _isCompleted, _positionMs, _durationMs);
                }
            }

            public void Play(long positionMs = 0)
            {
                lock (_lock)
                {
                    _positionMs = Math.Clamp(positionMs, 0L, _durationMs);
                    _isPlaying = true;
                    _isPaused = false;
                    _isCompleted = false;
                }
            }

            public void Pause()
            {
                lock (_lock)
                {
                    if (_isPlaying)
                    {
                        _isPlaying = false;
                        _isPaused = true;
                    }
                }
            }

            public void Resume()
            {
                lock (_lock)
                {
                    if (_isPaused)
                    {
                        _isPaused = false;
                        _isPlaying = true;
                    }
                }
            }

            public void Stop()
            {
                Interlocked.Increment(ref _stopCount);
                lock (_lock)
                {
                    _isPlaying = false;
                    _isPaused = false;
                    _isCompleted = false;
                    _positionMs = 0L;
                }
            }

            public void Seek(long positionMs)
            {
                lock (_lock)
                {
                    _positionMs = Math.Clamp(positionMs, 0L, _durationMs);
                }
            }

            public long GetPositionMs()
            {
                lock (_lock)
                {
                    return _positionMs;
                }
            }

            public void SetVolume(int volume) => Volatile.Write(ref _lastVolume, Math.Clamp(volume, 0, 100));

            public void Dispose() => ReleaseMedia();
        }
    }
}
