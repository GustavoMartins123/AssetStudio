using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using FFmpegVideoPlayer.Core;
using OpenTK.Audio.OpenAL;
using Xunit;

namespace AssetStudio.Tests
{
    public class CrossPlatformAudioBackendTests
    {
        #region Wave Parsing & Sample Conversion Tests

        [Fact]
        public void PcmWaveReader_Standard8BitAnd16BitWav_ParsesLosslesslyWithAccurateDuration()
        {
            var wav16 = BuildWav(sampleRate: 44100, channels: 2, bitsPerSample: 16, formatTag: 1, durationMs: 250);
            Assert.True(PcmWaveReader.TryRead(wav16, out var parsed16));
            Assert.NotNull(parsed16);
            Assert.Equal(44100, parsed16!.Format.SampleRate);
            Assert.Equal(2, parsed16.Format.Channels);
            Assert.Equal(16, parsed16.Format.BitsPerSample);
            Assert.Equal(4, parsed16.Format.BlockAlign);
            Assert.Equal(250, parsed16.DurationMs);

            var wav8 = BuildWav(sampleRate: 22050, channels: 1, bitsPerSample: 8, formatTag: 1, durationMs: 200);
            Assert.True(PcmWaveReader.TryRead(wav8, out var parsed8));
            Assert.NotNull(parsed8);
            Assert.Equal(22050, parsed8!.Format.SampleRate);
            Assert.Equal(1, parsed8.Format.Channels);
            Assert.Equal(8, parsed8.Format.BitsPerSample);
            Assert.Equal(1, parsed8.Format.BlockAlign);
            Assert.Equal(200, parsed8.DurationMs);
        }

        [Fact]
        public void PcmWaveReader_HigherBitDepthFloatAndMultichannelWav_NormalizesTo16BitPcm()
        {
            // 32-bit IEEE float stereo WAV with known sample values (+0.5, -0.5)
            var floatData = new byte[8 * 4]; // 4 stereo frames
            for (var f = 0; f < 4; f++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(f * 8, 4), 0.5f);
                BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(f * 8 + 4, 4), -0.5f);
            }

            var floatWav = BuildRawWav(sampleRate: 48000, channels: 2, bitsPerSample: 32, formatTag: 3, pcmPayload: floatData, includeOddJunkChunk: true);
            Assert.True(PcmWaveReader.TryRead(floatWav, out var parsedFloat));
            Assert.NotNull(parsedFloat);
            Assert.Equal(16, parsedFloat!.Format.BitsPerSample);
            Assert.Equal(2, parsedFloat.Format.Channels);
            Assert.Equal(16, parsedFloat.PcmBytes.Length);
            var leftSample = BinaryPrimitives.ReadInt16LittleEndian(parsedFloat.PcmBytes.AsSpan(0, 2));
            var rightSample = BinaryPrimitives.ReadInt16LittleEndian(parsedFloat.PcmBytes.AsSpan(2, 2));
            Assert.InRange(leftSample, 16380, 16386);
            Assert.InRange(rightSample, -16386, -16380);

            // 24-bit mono PCM WAV
            var pcm24 = new byte[] { 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0 }; // +16384, -16384 in top 16 bits
            var wav24 = BuildRawWav(sampleRate: 16000, channels: 1, bitsPerSample: 24, formatTag: 1, pcmPayload: pcm24);
            Assert.True(PcmWaveReader.TryRead(wav24, out var parsed24));
            Assert.NotNull(parsed24);
            Assert.Equal(16, parsed24!.Format.BitsPerSample);
            Assert.Equal(1, parsed24.Format.Channels);
            Assert.Equal(16384, BinaryPrimitives.ReadInt16LittleEndian(parsed24.PcmBytes.AsSpan(0, 2)));
            Assert.Equal(-16384, BinaryPrimitives.ReadInt16LittleEndian(parsed24.PcmBytes.AsSpan(2, 2)));

            // 4-channel 16-bit PCM WAV folds down to stereo
            var quadBytes = new byte[8]; // 1 frame of 4ch: ch0=1000, ch1=-1000, ch2=3000, ch3=-3000
            BinaryPrimitives.WriteInt16LittleEndian(quadBytes.AsSpan(0, 2), 1000);
            BinaryPrimitives.WriteInt16LittleEndian(quadBytes.AsSpan(2, 2), -1000);
            BinaryPrimitives.WriteInt16LittleEndian(quadBytes.AsSpan(4, 2), 3000);
            BinaryPrimitives.WriteInt16LittleEndian(quadBytes.AsSpan(6, 2), -3000);
            var quadWav = BuildRawWav(sampleRate: 44100, channels: 4, bitsPerSample: 16, formatTag: 1, pcmPayload: quadBytes);
            Assert.True(PcmWaveReader.TryRead(quadWav, out var parsedQuad));
            Assert.NotNull(parsedQuad);
            Assert.Equal(2, parsedQuad!.Format.Channels);
            Assert.Equal(2000, BinaryPrimitives.ReadInt16LittleEndian(parsedQuad.PcmBytes.AsSpan(0, 2)));
            Assert.Equal(-2000, BinaryPrimitives.ReadInt16LittleEndian(parsedQuad.PcmBytes.AsSpan(2, 2)));
        }

        [Fact]
        public void PcmWaveReader_MalformedOrUnsupportedWav_ReturnsFalseSafely()
        {
            Assert.False(PcmWaveReader.TryRead(ReadOnlySpan<byte>.Empty, out _));
            Assert.False(PcmWaveReader.TryRead(Encoding.ASCII.GetBytes("NOT_A_RIFF_FILE_012345678901234567890123456789"), out _));
            Assert.False(PcmWaveReader.IsSupportedWave(""));
            Assert.False(PcmWaveReader.IsSupportedWave(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.wav")));

            // Unsupported ADPCM format tag (2)
            var badTag = BuildRawWav(44100, 2, 16, formatTag: 2, new byte[64]);
            Assert.False(PcmWaveReader.TryRead(badTag, out _));
        }

        [Fact]
        public void PcmSampleConverter_FloatConversionGainAndDownmix_HandleBoundaryValues()
        {
            var floatBytes = PcmSampleConverter.FloatSamplesToS16Bytes(new[] { 0f, 1f, -1f, 2.5f, -3.5f, float.NaN, float.PositiveInfinity });
            Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(0, 2)));
            Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(2, 2)));
            Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(4, 2)));
            Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(6, 2)));
            Assert.Equal(-32768, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(8, 2)));
            Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(10, 2)));
            Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(floatBytes.AsSpan(12, 2)));

            // 16-bit software gain scaling
            var src16 = new byte[4];
            BinaryPrimitives.WriteInt16LittleEndian(src16.AsSpan(0, 2), 20000);
            BinaryPrimitives.WriteInt16LittleEndian(src16.AsSpan(2, 2), -10000);
            var dst16 = new byte[4];
            PcmSampleConverter.ApplyGain(src16, dst16, 16, 0.5f);
            Assert.Equal(10000, BinaryPrimitives.ReadInt16LittleEndian(dst16.AsSpan(0, 2)));
            Assert.Equal(-5000, BinaryPrimitives.ReadInt16LittleEndian(dst16.AsSpan(2, 2)));

            PcmSampleConverter.ApplyGain(src16, dst16, 16, 0f);
            Assert.All(dst16, b => Assert.Equal(0, b));

            // 8-bit unsigned software gain scaling (silence = 128)
            var src8 = new byte[] { 228, 28 }; // +100, -100 relative to 128
            var dst8 = new byte[2];
            PcmSampleConverter.ApplyGain(src8, dst8, 8, 0.5f);
            Assert.Equal(178, dst8[0]);
            Assert.Equal(78, dst8[1]);

            PcmSampleConverter.ApplyGain(src8, dst8, 8, 0f);
            Assert.Equal(new byte[] { 128, 128 }, dst8);
        }

        #endregion

        #region Platform Factory & OS Guard Tests

        [Fact]
        public void PlatformAudioBackendFactory_SelectionAndFallbackChain_WorksAcrossAllPlatforms()
        {
            Assert.Equal("WinMM PCM", new PlatformAudioBackendFactory(AudioPlatformKind.Windows).PreferredPcmBackendName);
            Assert.Equal("Native PCM", new PlatformAudioBackendFactory(AudioPlatformKind.Linux).PreferredPcmBackendName);
            Assert.Equal("CoreAudio PCM", new PlatformAudioBackendFactory(AudioPlatformKind.MacOS).PreferredPcmBackendName);

            // Simulate primary throwing, secondary failing cleanly, tertiary succeeding.
            var attempts = new List<string>();
            var fallbackPlayer = new FakePcmPlayer("Tertiary PCM");
            var pcmFactory = new PlatformAudioBackendFactory(
                AudioPlatformKind.Linux,
                pcmCandidatesFactory: _ => new (string, PlatformAudioBackendFactory.TryCreatePcmBackendDelegate)[]
                {
                    ("OpenAL PCM", (out IPcmAudioPlayer? p, out string? err) =>
                    {
                        attempts.Add("OpenAL");
                        throw new DllNotFoundException("libopenal.so.1 missing");
                    }),
                    ("PulseAudio PCM", (out IPcmAudioPlayer? p, out string? err) =>
                    {
                        attempts.Add("PulseAudio");
                        p = null;
                        err = "No pulse daemon";
                        return false;
                    }),
                    ("ALSA PCM", (out IPcmAudioPlayer? p, out string? err) =>
                    {
                        attempts.Add("ALSA");
                        p = fallbackPlayer;
                        err = null;
                        return true;
                    })
                });

            var logs = new List<string>();
            var created = pcmFactory.TryCreatePcmPlayer(logs.Add);
            Assert.Same(fallbackPlayer, created);
            Assert.Equal(new[] { "OpenAL", "PulseAudio", "ALSA" }, attempts);
            Assert.Empty(logs);

            // When all backends fail (headless CI), factory returns null and logs aggregated diagnostics.
            var headlessFactory = new PlatformAudioBackendFactory(
                AudioPlatformKind.MacOS,
                pcmCandidatesFactory: _ => new (string, PlatformAudioBackendFactory.TryCreatePcmBackendDelegate)[]
                {
                    ("CoreAudio PCM", (out IPcmAudioPlayer? p, out string? err) => { p = null; err = "No output device"; return false; }),
                    ("OpenAL PCM", (out IPcmAudioPlayer? p, out string? err) => { p = null; err = "OpenAL unavailable"; return false; })
                },
                streamingCandidatesFactory: _ => new (string, PlatformAudioBackendFactory.TryCreateStreamingBackendDelegate)[]
                {
                    ("CoreAudio", (int sr, int ch, out IAudioPlayer? p, out string? err) => { p = null; err = "No output device"; return false; })
                });

            Assert.Null(headlessFactory.TryCreatePcmPlayer(logs.Add));
            Assert.Single(logs);
            Assert.Contains("CoreAudio PCM", logs[0], StringComparison.Ordinal);
            Assert.Contains("OpenAL PCM", logs[0], StringComparison.Ordinal);

            logs.Clear();
            Assert.Null(headlessFactory.TryCreateStreamingPlayer(48000, 2, logs.Add));
            Assert.Single(logs);
            Assert.Contains("CoreAudio", logs[0], StringComparison.Ordinal);

            // Invalid streaming parameters fail cleanly without probing native libs.
            logs.Clear();
            Assert.Null(headlessFactory.TryCreateStreamingPlayer(0, 2, logs.Add));
            Assert.Single(logs);
        }

        [Fact]
        public void WinMmAudioPlayer_OnNonWindows_GuardsNativeCallsCleanlyWithoutDllNotFound()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.Throws<PlatformNotSupportedException>(() => new WinMmAudioPlayer(44100, 2));

            using var player = new WinMmAudioPlayer();
            Assert.Equal("WinMM PCM", player.BackendName);
            var wav = BuildWav(22050, 1, 16, 1, durationMs: 100);
            Assert.True(PcmWaveReader.TryRead(wav, out var waveData));
            Assert.True(player.Load(waveData!));
            Assert.Equal(100, player.DurationMs);

            // Calling Play on non-Windows throws PlatformNotSupportedException instead of DllNotFoundException.
            Assert.Throws<PlatformNotSupportedException>(() => player.Play(0));

            // CoreAudioPcmSink cleanly reports unavailable on non-macOS without DllNotFoundException.
            if (!OperatingSystem.IsMacOS())
            {
                Assert.False(CoreAudioPcmSink.TryOpen(new PcmWaveFormat(44100, 2, 16), out var coreSink, out var coreError));
                Assert.Null(coreSink);
                Assert.False(string.IsNullOrWhiteSpace(coreError));
            }

            // Control methods are safe no-ops on non-Windows.
            player.PauseWav();
            player.ResumeWav();
            player.SetVolume(50);
            player.Seek(40);
            Assert.Equal(40, player.GetPositionMs());
            player.StopWav();
        }

        [Fact]
        public void AudioAbstraction_PureServicesAndZeroWinMmCoupling_AreEnforced()
        {
            var repoRoot = FindRepoRoot();
            var audioDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Audio");
            Assert.True(Directory.Exists(audioDir));

            foreach (var file in Directory.GetFiles(audioDir, "*.cs"))
            {
                var content = File.ReadAllText(file);
                Assert.DoesNotContain("using Avalonia", content, StringComparison.Ordinal);
            }

            var serviceFiles = new[]
            {
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "AudioPlaybackService.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Audio.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Controls", "VideoPlayerControl.cs")
            };

            foreach (var file in serviceFiles)
            {
                var content = File.ReadAllText(file);
                Assert.DoesNotContain("WinMmAudioPlayer", content, StringComparison.Ordinal);
            }
        }

        [Fact]
        public async Task AudioPlaybackService_WithGenericIPcmAudioPlayer_SupportsFullControlsAndNullFallback()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"as_audio_abstract_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                using var fakePcm = new FakePcmPlayer("Mock Native PCM");
                using var gate = new SemaphoreSlim(1, 1);

                var factories = AudioPlaybackService.CreateDefaultFactories(
                    getOrCreatePcmPlayer: () => fakePcm,
                    pcmLoadGate: gate,
                    createFFmpegPlayer: () => null,
                    isWindowsOverride: false,
                    isLinuxOverride: true);

                using var service = new AudioPlaybackService(factories, tempDirectory: tempDir);
                var wav = BuildWav(16000, 1, 16, 1, durationMs: 2000);
                var load = await service.LoadAsync("clip-pcm", _ => new AudioPreviewSource(wav, ".wav", 2000, "WAV"));

                Assert.Equal(AudioPreviewResultStatus.Ready, load.Status);
                Assert.Equal("Mock Native PCM", service.BackendName);
                Assert.True(service.CanSeek);

                var play = await service.PlayFromStartAsync();
                Assert.Equal(AudioPreviewResultStatus.Started, play.Status);
                Assert.True(service.IsPlaying);

                service.SetVolume(42);
                Assert.Equal(42, fakePcm.LastVolume);

                service.Seek(1200);
                Assert.Equal(1200, fakePcm.PositionMs);

                service.Pause();
                Assert.False(service.IsPlaying);
                Assert.True(fakePcm.IsPaused);

                service.Resume();
                Assert.True(service.IsPlaying);
                Assert.False(fakePcm.IsPaused);

                service.Stop();
                Assert.False(service.IsPlaying);

                // Verify Linux WAV duration is computed even when isLinux: true.
                var preparedLinux = AudioPreviewPreparer.PrepareRawAudioData(
                    wav,
                    fallbackExtension: ".wav",
                    metadataDurationMs: 0,
                    isLinux: true,
                    preferTranscode: false,
                    cancellationToken: CancellationToken.None,
                    tempDirectory: tempDir);
                Assert.NotNull(preparedLinux);
                Assert.Equal(2000, preparedLinux!.DurationMs);

                // Verify graceful fallback when native PCM player is unavailable (returns null in headless CI).
                var fallbackLogs = new List<string>();
                var headlessFactories = AudioPlaybackService.CreateDefaultFactories(
                    getOrCreatePcmPlayer: () => null,
                    pcmLoadGate: gate,
                    createFFmpegPlayer: () => null,
                    log: fallbackLogs.Add,
                    isWindowsOverride: false,
                    isLinuxOverride: false);

                using var headlessService = new AudioPlaybackService(headlessFactories, tempDirectory: tempDir, log: fallbackLogs.Add);
                var headlessResult = await headlessService.LoadAsync("clip-headless", _ => new AudioPreviewSource(wav, ".wav", 2000, "WAV"));
                Assert.Equal(AudioPreviewResultStatus.Unsupported, headlessResult.Status);
                Assert.Contains(fallbackLogs, l => l.Contains("Native PCM", StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        #endregion

        #region BufferedPcmAudioPlayer & SinkStreamingAudioPlayer Deterministic Tests

        [Fact]
        public async Task BufferedPcmAudioPlayer_PlaySoftwareGainPauseResumeSeekAndCompletion_WorkDeterministically()
        {
            var createdSinks = new ConcurrentQueue<FakePcmStreamSink>();
            using var player = new BufferedPcmAudioPlayer(
                "Fake Native PCM",
                fmt =>
                {
                    var sink = new FakePcmStreamSink(fmt, supportsNativeVolume: false, writeDelayMs: 5);
                    createdSinks.Enqueue(sink);
                    return sink;
                });

            // Create 200 ms of constant +20000 S16 mono PCM at 8000 Hz (3200 bytes)
            var payload = new byte[3200];
            for (var i = 0; i < payload.Length; i += 2)
            {
                BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(i, 2), 20000);
            }

            var waveData = new PcmWaveData(new PcmWaveFormat(8000, 1, 16), payload);
            Assert.True(player.Load(waveData));
            Assert.Equal(200, player.DurationMs);
            Assert.False(player.IsPlaying);

            // Set volume to 50% and play to natural completion
            player.SetVolume(50);
            player.Play(0);
            Assert.True(await WaitUntilAsync(() => player.IsCompleted, TimeSpan.FromSeconds(3)));
            Assert.False(player.IsPlaying);
            Assert.Equal(200, player.GetPositionMs());

            Assert.True(createdSinks.TryDequeue(out var firstSink));
            Assert.True(firstSink!.Drained);
            Assert.True(firstSink.Disposed);
            Assert.Equal(payload.Length, firstSink.WrittenBytes.Count);
            // Every written sample should be scaled to 10000 (+/- 1)
            for (var i = 0; i < firstSink.WrittenBytes.Count; i += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(new[] { firstSink.WrittenBytes[i], firstSink.WrittenBytes[i + 1] });
                Assert.InRange(sample, 9999, 10001);
            }

            // Seek while stopped sets anchor position without starting playback
            player.Stop();
            player.Seek(100);
            Assert.False(player.IsPlaying);
            Assert.Equal(100, player.GetPositionMs());

            // Play, pause, verify frozen state, resume, and complete
            var pauseBarrier = new ManualResetEventSlim(false);
            using var pausePlayer = new BufferedPcmAudioPlayer(
                "Pause Test PCM",
                fmt => new FakePcmStreamSink(fmt, supportsNativeVolume: true, supportsNativePause: true, writeDelayMs: 8, onFirstWrite: () => pauseBarrier.Set()));
            Assert.True(pausePlayer.Load(waveData));
            pausePlayer.SetVolume(75);
            pausePlayer.Play(0);
            Assert.True(pauseBarrier.Wait(TimeSpan.FromSeconds(2)));

            pausePlayer.Pause();
            Assert.True(pausePlayer.IsPaused);
            Assert.False(pausePlayer.IsPlaying);
            var pausedPos = pausePlayer.GetPositionMs();
            await Task.Delay(30);
            Assert.Equal(pausedPos, pausePlayer.GetPositionMs());

            pausePlayer.Resume();
            Assert.False(pausePlayer.IsPaused);
            Assert.True(await WaitUntilAsync(() => pausePlayer.IsCompleted, TimeSpan.FromSeconds(3)));
            Assert.Equal(200, pausePlayer.GetPositionMs());
        }

        [Fact]
        public async Task BufferedPcmAudioPlayer_NonNativePauseSink_RewindsToPreFlushLatencyPositionWithoutSkippingSamples()
        {
            // 200 ms mono 16-bit PCM at 8000 Hz => 16000 B/s => 3200 bytes (20ms chunks = 320 bytes each).
            // Encode sample index into each Int16 sample so we can verify exact resume offset!
            var sampleCount = 1600;
            var payload = new byte[sampleCount * 2];
            for (short s = 0; s < sampleCount; s++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(s * 2, 2), s);
            }

            var waveData = new PcmWaveData(new PcmWaveFormat(8000, 1, 16), payload);

            // Simulate PulseAudio/ALSA sink: SupportsNativePause=false, 60ms buffered latency (960 bytes = 480 samples),
            // and Pause() flushes queued audio and resets latency to 0 immediately.
            var beforeChunk5Gate = new ManualResetEventSlim(false);
            var releaseChunk5Gate = new ManualResetEventSlim(false);
            FakePcmStreamSink? activeSink = null;

            using var player = new BufferedPcmAudioPlayer(
                "NonNativePause PCM",
                fmt =>
                {
                    activeSink = new FakePcmStreamSink(
                        fmt,
                        supportsNativeVolume: false,
                        supportsNativePause: false,
                        writeDelayMs: 0,
                        onBeforeWriteNumber: writeNum =>
                        {
                            // Chunks 1..4 (4 * 320 = 1280 bytes = 80ms) have already returned and updated _writtenBytes.
                            // Park at the start of chunk 5 so Pause() runs deterministically with 1280 bytes written.
                            if (writeNum == 5)
                            {
                                beforeChunk5Gate.Set();
                                releaseChunk5Gate.Wait(TimeSpan.FromSeconds(2));
                            }
                        })
                    {
                        SimulatedLatencyMs = 60 // 60ms = 960 bytes still buffered -> effective played position = 1280 - 960 = 320 bytes (sample 160)
                    };
                    return activeSink;
                });

            Assert.True(player.Load(waveData));
            player.SetVolume(100);
            player.Play(0);

            Assert.True(beforeChunk5Gate.Wait(TimeSpan.FromSeconds(2)));
            Assert.NotNull(activeSink);

            // Pause while sink reports 60ms latency; Pause() captures pre-flush position (20ms = byte 320 = sample 160)
            // and then calls sink.Pause() which resets SimulatedLatencyMs to 0.
            player.Pause();
            Assert.True(player.IsPaused);
            Assert.Equal(0, activeSink!.GetLatencyMs()); // flushed by Pause()
            Assert.Equal(20, player.GetPositionMs());    // 320 bytes / 16 B/ms = 20ms

            // Release chunk 5 so PlaybackLoop enters the pause branch, rewinds offset to pre-flush _pausedByte (320),
            // and parks on _pauseGate.
            releaseChunk5Gate.Set();
            Assert.True(await WaitUntilAsync(() => activeSink.GetWrittenByteCount() >= 5 * 320, TimeSpan.FromSeconds(2)));
            await Task.Delay(30);

            var bytesBeforeResume = activeSink.GetWrittenByteCount();
            player.Resume();
            Assert.True(await WaitUntilAsync(() => player.IsCompleted, TimeSpan.FromSeconds(3)));

            var allWritten = activeSink.GetWrittenBytesSnapshot();
            Assert.True(allWritten.Length > bytesBeforeResume);

            // The very first sample written after Resume MUST be sample 160 (byte 320), NOT sample 640 (byte 1280)!
            var firstResumedSample = BinaryPrimitives.ReadInt16LittleEndian(allWritten.AsSpan(bytesBeforeResume, 2));
            Assert.Equal(160, firstResumedSample);

            // And the final written sample must be the last sample of the clip (1599).
            var lastWrittenSample = BinaryPrimitives.ReadInt16LittleEndian(allWritten.AsSpan(allWritten.Length - 2, 2));
            Assert.Equal(1599, lastWrittenSample);
        }

        [Fact]
        public void BufferedPcmAudioPlayer_RapidPlaySeekStopStress_CompletesWithoutLeaksOrExceptions()
        {
            var sinks = new ConcurrentBag<FakePcmStreamSink>();
            var waveData = new PcmWaveData(new PcmWaveFormat(16000, 2, 16), new byte[16000 * 4]); // 1s stereo

            using (var player = new BufferedPcmAudioPlayer(
                "Stress PCM",
                fmt =>
                {
                    var sink = new FakePcmStreamSink(fmt, supportsNativeVolume: false, writeDelayMs: 2);
                    sinks.Add(sink);
                    return sink;
                }))
            {
                Assert.True(player.Load(waveData));
                for (var i = 0; i < 25; i++)
                {
                    player.SetVolume((i * 17) % 101);
                    player.Play((i * 37) % 900);
                    player.Seek((i * 53) % 900);
                    if ((i & 1) == 0)
                    {
                        player.Pause();
                        player.Resume();
                    }
                    _ = player.GetPositionMs();
                    player.Stop();
                }
            }

            // Allow detached short-lived worker threads to complete disposal
            Assert.True(SpinWait.SpinUntil(() => sinks.All(s => s.Disposed), TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public async Task SinkStreamingAudioPlayer_QueuesS16FloatDownmixesTracksPlaybackTimeAndHandlesTransport()
        {
            var sink = new FakePcmStreamSink(new PcmWaveFormat(1000, 2, 16), supportsNativeVolume: false, writeDelayMs: 1)
            {
                SimulatedLatencyMs = 20
            };

            using var player = new SinkStreamingAudioPlayer(sampleRate: 1000, channels: 6, sink: sink);
            player.SetVolume(0.5f);

            // Queue 100 frames of 6-channel S16 (600 shorts -> downmixed to 200 stereo shorts = 400 bytes)
            var sixCh = new short[600];
            for (var f = 0; f < 100; f++)
            {
                sixCh[f * 6 + 0] = 10000;
                sixCh[f * 6 + 1] = -10000;
                sixCh[f * 6 + 2] = 10000;
                sixCh[f * 6 + 3] = -10000;
                sixCh[f * 6 + 4] = 10000;
                sixCh[f * 6 + 5] = -10000;
            }

            PcmSampleConverter.QueueSamplesS16Span(player, sixCh);
            Assert.True(await WaitUntilAsync(() => sink.GetWrittenByteCount() >= 400 && player.GetPlaybackTime() > 0.0, TimeSpan.FromSeconds(3)));

            // 100 frames at 1000 Hz = 0.100s minus 0.020s latency = 0.080s
            Assert.InRange(player.GetPlaybackTime(), 0.075, 0.085);

            // First downmixed stereo sample scaled by 0.5 volume => +5000, -5000
            var written = sink.GetWrittenBytesSnapshot();
            Assert.Equal(5000, BinaryPrimitives.ReadInt16LittleEndian(written.AsSpan(0, 2)));
            Assert.Equal(-5000, BinaryPrimitives.ReadInt16LittleEndian(written.AsSpan(2, 2)));

            // Pause blocks further writes until resumed
            player.Pause();
            Assert.True(sink.PausedCount >= 1);
            var countBeforePauseQueue = sink.GetWrittenByteCount();
            player.QueueSamples(Enumerable.Repeat(0.25f, 120).ToArray()); // 20 6ch frames -> 80 stereo bytes
            await Task.Delay(60);
            Assert.Equal(countBeforePauseQueue, sink.GetWrittenByteCount());

            player.Resume();
            Assert.True(await WaitUntilAsync(() => sink.GetWrittenByteCount() >= countBeforePauseQueue + 80, TimeSpan.FromSeconds(3)));

            // Stop flushes sink and resets playback time
            player.Stop();
            Assert.True(sink.FlushedCount >= 1);
            Assert.Equal(0.0, player.GetPlaybackTime(), precision: 4);

            player.Dispose();
            Assert.True(sink.Disposed);
        }

        #endregion

        #region Live Linux Native Backend Smoke Tests (Silent PCM)

        [Fact]
        public async Task LinuxNative_OpenAlPcmAndStreamingBackends_SmokeTestLive()
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            if (!OpenAlPcmAudioPlayer.TryCreate(out var pcmPlayer, out var pcmError) || pcmPlayer == null)
            {
                // Graceful pass in strictly headless environments without OpenAL/sink
                Assert.False(string.IsNullOrWhiteSpace(pcmError));
                return;
            }

            using (pcmPlayer)
            {
                Assert.Equal("OpenAL PCM", pcmPlayer.BackendName);

                // Load 300ms silent stereo 16-bit WAV
                var wav300 = BuildWav(44100, 2, 16, 1, durationMs: 300);
                Assert.True(PcmWaveReader.TryRead(wav300, out var wave300));
                Assert.True(pcmPlayer.Load(wave300!));
                Assert.Equal(300, pcmPlayer.DurationMs);

                pcmPlayer.SetVolume(50);
                pcmPlayer.Play(0);
                Assert.True(pcmPlayer.IsPlaying);

                // Seek to 120ms while playing
                pcmPlayer.Seek(120);
                Assert.True(pcmPlayer.IsPlaying);
                var afterSeekMs = pcmPlayer.GetPositionMs();
                Assert.InRange(afterSeekMs, 90, 300);

                // Pause & verify position stays steady
                pcmPlayer.Pause();
                Assert.True(pcmPlayer.IsPaused);
                Assert.False(pcmPlayer.IsPlaying);
                var pausedMs = pcmPlayer.GetPositionMs();
                await Task.Delay(40);
                Assert.Equal(pausedMs, pcmPlayer.GetPositionMs());

                // Resume & stop
                pcmPlayer.Resume();
                Assert.False(pcmPlayer.IsPaused);
                pcmPlayer.Stop();
                Assert.False(pcmPlayer.IsPlaying);
                Assert.Equal(0, pcmPlayer.GetPositionMs());

                // Simultaneous OpenAL streaming player shares context cleanly & disposes with zero OpenAL errors
                Assert.True(OpenAlStreamingAudioPlayer.TryCreate(44100, 2, out var streamingPlayer, out var streamError));
                Assert.Null(streamError);
                Assert.NotNull(streamingPlayer);
                using (streamingPlayer!)
                {
                    streamingPlayer.SetVolume(0.5f);
                    var silentS16 = new short[4410 * 2]; // 100ms stereo silence
                    PcmSampleConverter.QueueSamplesS16Span(streamingPlayer, silentS16);
                    streamingPlayer.QueueSamples(new float[4410 * 2]); // 100ms stereo silence
                    Assert.True(await WaitUntilAsync(() => streamingPlayer.GetPlaybackTime() > 0.01, TimeSpan.FromSeconds(2)));

                    streamingPlayer.Pause();
                    streamingPlayer.Resume();
                    // Queue additional live buffers right before Dispose() (without Stop()) to exercise queued-buffer teardown
                    PcmSampleConverter.QueueSamplesS16Span(streamingPlayer, silentS16);
                    streamingPlayer.QueueSamples(new float[2205 * 2]);
                }

                Assert.Equal(ALError.NoError, streamingPlayer!.LastDisposeError);
                Assert.Equal(ALError.NoError, OpenAlContextManager.Execute(AL.GetError, ALError.NoError));

                // Short 60ms clip plays to natural completion
                var wav60 = BuildWav(44100, 2, 16, 1, durationMs: 60);
                Assert.True(PcmWaveReader.TryRead(wav60, out var wave60));
                Assert.True(pcmPlayer.Load(wave60!));
                pcmPlayer.Play(0);
                Assert.True(await WaitUntilAsync(() => pcmPlayer.IsCompleted, TimeSpan.FromSeconds(3)));
                Assert.Equal(60, pcmPlayer.GetPositionMs());
            }
        }

        [Fact]
        public async Task LinuxNative_PulseAudioAndAlsaSinks_SmokeTestLive()
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            var format = new PcmWaveFormat(44100, 2, 16);
            var silentChunk = new byte[format.AlignByteCount(format.ByteRate / 25)]; // 40ms silence

            // PulseAudio Simple (PipeWire / PulseAudio)
            if (PulseAudioPcmSink.TryOpen(format, out var pulseSink, out _) && pulseSink != null)
            {
                using (pulseSink)
                {
                    Assert.Equal("PulseAudio PCM", pulseSink.SinkName);
                    Assert.True(pulseSink.Write(silentChunk));
                    Assert.True(pulseSink.GetLatencyMs() >= 0);
                    pulseSink.Flush();
                }

                // End-to-end BufferedPcmAudioPlayer over PulseAudio with 60ms silent clip
                using var pulsePlayer = new BufferedPcmAudioPlayer(
                    "PulseAudio PCM",
                    static fmt => PulseAudioPcmSink.TryOpen(fmt, out var s, out _) ? s : null);
                var wav60 = BuildWav(44100, 2, 16, 1, durationMs: 60);
                Assert.True(PcmWaveReader.TryRead(wav60, out var wave60));
                Assert.True(pulsePlayer.Load(wave60!));
                pulsePlayer.SetVolume(25);
                pulsePlayer.Play(0);
                Assert.True(await WaitUntilAsync(() => pulsePlayer.IsCompleted, TimeSpan.FromSeconds(3)));

                // End-to-end SinkStreamingAudioPlayer over PulseAudio with silent PCM
                if (PulseAudioPcmSink.TryOpen(format, out var streamPulseSink, out _) && streamPulseSink != null)
                {
                    using var pulseStreaming = new SinkStreamingAudioPlayer(44100, 2, streamPulseSink);
                    pulseStreaming.SetVolume(0.5f);
                    PcmSampleConverter.QueueSamplesS16Span(pulseStreaming, new short[4410 * 2]); // 100ms stereo silence
                    Assert.True(await WaitUntilAsync(() => pulseStreaming.GetPlaybackTime() >= 0.0, TimeSpan.FromSeconds(2)));
                    pulseStreaming.Pause();
                    pulseStreaming.Resume();
                    pulseStreaming.Stop();
                    Assert.Equal(0.0, pulseStreaming.GetPlaybackTime(), precision: 4);
                }
            }

            // ALSA PCM ("default")
            if (AlsaPcmSink.TryOpen(format, out var alsaSink, out _) && alsaSink != null)
            {
                using (alsaSink)
                {
                    Assert.Equal("ALSA PCM", alsaSink.SinkName);
                    Assert.True(alsaSink.Write(silentChunk));
                    Assert.True(alsaSink.GetLatencyMs() >= 0);
                    alsaSink.Flush();
                }
            }
        }

        [Fact]
        public async Task LinuxNative_DefaultFactoryWithAudioPlaybackService_PlaysSeeksAndCleansUpLive()
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            var tempDir = Path.Combine(Path.GetTempPath(), $"as_linux_audio_live_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var logs = new List<string>();
                using var pcmPlayer = PlatformAudioBackendFactory.Default.TryCreatePcmPlayer(logs.Add);
                if (pcmPlayer == null)
                {
                    // Headless runner without audio sink: factory returned null cleanly.
                    return;
                }

                using var streamingPlayer = PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(44100, 2, logs.Add);
                Assert.NotNull(streamingPlayer);

                using var gate = new SemaphoreSlim(1, 1);
                var factories = AudioPlaybackService.CreateDefaultFactories(
                    getOrCreatePcmPlayer: () => pcmPlayer,
                    pcmLoadGate: gate,
                    createFFmpegPlayer: () => null,
                    log: logs.Add);

                using var service = new AudioPlaybackService(factories, tempDirectory: tempDir, log: logs.Add);
                var wav = BuildWav(44100, 2, 16, 1, durationMs: 250);
                var loadResult = await service.LoadAsync("linux-live-wav", _ => new AudioPreviewSource(wav, ".wav", 250, "WAV"));

                Assert.Equal(AudioPreviewResultStatus.Ready, loadResult.Status);
                Assert.True(service.CanSeek);
                Assert.Contains("PCM", service.BackendName, StringComparison.Ordinal);

                var playResult = await service.PlayFromStartAsync();
                Assert.Equal(AudioPreviewResultStatus.Started, playResult.Status);
                service.SetVolume(30);
                service.Seek(100);
                service.Pause();
                service.Resume();
                var snap = service.Poll();
                Assert.True(snap.HasBackend);
                Assert.Equal(250, snap.DurationMs);
                service.Stop();
                service.Dispose();

                Assert.True(await WaitUntilAsync(() => Directory.GetFiles(tempDir).Length == 0, TimeSpan.FromSeconds(3)));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        [Trait("Category", "MacOsRuntime")]
        public async Task MacOsNative_CoreAudioAndOpenAlBackends_SmokeTestLive()
        {
            if (!OperatingSystem.IsMacOS())
            {
                return;
            }

            // 1. CoreAudio AudioQueue (gracefully skip only when genuinely headless with zero audio output devices)
            var coreProbe = CoreAudioPcmSink.ProbeDefaultOutputDevice();
            Assert.True(coreProbe.FrameworkLoaded, coreProbe.Error ?? "CoreAudio framework failed to load.");
            if (coreProbe.HasOutputDevice)
            {
                var format = new PcmWaveFormat(44100, 2, 16);
                var silentChunk = new byte[format.AlignByteCount(format.ByteRate / 25)]; // 40ms silence

                Assert.True(CoreAudioPcmSink.TryOpen(format, out var coreSink, out var coreErr), coreErr);
                Assert.NotNull(coreSink);
                using (coreSink!)
                {
                    Assert.Equal("CoreAudio PCM", coreSink.SinkName);
                    coreSink.SetVolume(0.25f);
                    Assert.True(coreSink.Write(silentChunk), coreSink.LastError);
                    coreSink.Pause();
                    coreSink.Resume();
                    Assert.True(coreSink.GetLatencyMs() >= 0);
                    coreSink.Flush();
                    Assert.True(coreSink.Write(silentChunk), coreSink.LastError);
                    coreSink.Drain();
                    Assert.Null(coreSink.LastError);
                }

                using var corePlayer = new BufferedPcmAudioPlayer(
                    "CoreAudio PCM",
                    static fmt => CoreAudioPcmSink.TryOpen(fmt, out var s, out _) ? s : null);
                var wav80 = BuildWav(44100, 2, 16, 1, durationMs: 80);
                Assert.True(PcmWaveReader.TryRead(wav80, out var wave80));
                Assert.True(corePlayer.Load(wave80!));
                corePlayer.SetVolume(25);
                corePlayer.Play(0);
                Assert.True(await WaitUntilAsync(() => corePlayer.IsCompleted, TimeSpan.FromSeconds(3)));
            }

            // 2. OpenAL (Apple OpenAL.framework or Homebrew/bundled OpenAL-Soft)
            if (!OpenAlPcmAudioPlayer.TryCreate(out var openAlPcm, out var openAlError) || openAlPcm == null)
            {
                Assert.True(
                    OpenAlContextManager.LastFailureWasNoAudioDevice,
                    $"OpenAL failed on macOS for a non-headless reason: {openAlError}");
                return;
            }

            using (openAlPcm)
            {
                var wav120 = BuildWav(44100, 2, 16, 1, durationMs: 120);
                Assert.True(PcmWaveReader.TryRead(wav120, out var wave120));
                Assert.True(openAlPcm.Load(wave120!));
                openAlPcm.SetVolume(35);
                openAlPcm.Play(0);
                openAlPcm.Seek(40);
                openAlPcm.Pause();
                Assert.True(openAlPcm.IsPaused);
                openAlPcm.Resume();
                openAlPcm.Stop();
                Assert.Equal(0, openAlPcm.GetPositionMs());

                Assert.True(OpenAlStreamingAudioPlayer.TryCreate(44100, 2, out var openAlStream, out var streamErr), streamErr);
                Assert.NotNull(openAlStream);
                using (openAlStream!)
                {
                    openAlStream.SetVolume(0.4f);
                    PcmSampleConverter.QueueSamplesS16Span(openAlStream, new short[2205 * 2]);
                    openAlStream.Pause();
                    openAlStream.Resume();
                    PcmSampleConverter.QueueSamplesS16Span(openAlStream, new short[2205 * 2]);
                }

                Assert.Equal(ALError.NoError, openAlStream!.LastDisposeError);
            }
        }

        #endregion

        #region Helpers & Fakes

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate AssetStudio repository root.");
        }

        private static byte[] BuildWav(int sampleRate, int channels, int bitsPerSample, ushort formatTag, int durationMs)
        {
            var blockAlign = channels * (bitsPerSample / 8);
            var frameCount = (int)(sampleRate * (durationMs / 1000.0));
            var pcm = new byte[frameCount * blockAlign];
            if (bitsPerSample == 8)
            {
                Array.Fill(pcm, (byte)128); // 8-bit unsigned silence
            }

            return BuildRawWav(sampleRate, channels, bitsPerSample, formatTag, pcm);
        }

        private static byte[] BuildRawWav(
            int sampleRate,
            int channels,
            int bitsPerSample,
            ushort formatTag,
            byte[] pcmPayload,
            bool includeOddJunkChunk = false)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            var blockAlign = (short)(channels * (bitsPerSample / 8));
            var byteRate = sampleRate * blockAlign;
            var junkTotal = includeOddJunkChunk ? 8 + 3 + 1 : 0; // "JUNK" + len(3) + 3 bytes + 1 pad
            var riffSize = 4 + (8 + 16) + junkTotal + (8 + pcmPayload.Length);

            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(riffSize);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));

            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write(formatTag);
            bw.Write((short)channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write((short)bitsPerSample);

            if (includeOddJunkChunk)
            {
                bw.Write(Encoding.ASCII.GetBytes("JUNK"));
                bw.Write(3);
                bw.Write(new byte[] { 1, 2, 3, 0 }); // 3 bytes + 1 padding byte
            }

            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(pcmPayload.Length);
            bw.Write(pcmPayload);
            bw.Flush();
            return ms.ToArray();
        }

        private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return true;
                }

                await Task.Delay(10);
            }

            return predicate();
        }

        private sealed class FakePcmPlayer : IPcmAudioPlayer
        {
            public FakePcmPlayer(string backendName)
            {
                BackendName = backendName;
            }

            public string BackendName { get; }
            public long DurationMs { get; private set; }
            public bool IsPlaying { get; private set; }
            public bool IsPaused { get; private set; }
            public bool IsCompleted { get; private set; }
            public long PositionMs { get; private set; }
            public int LastVolume { get; private set; } = 80;
            public bool Disposed { get; private set; }

            public bool Load(string path)
            {
                return PcmWaveReader.TryRead(path, out var wave) && wave != null && Load(wave);
            }

            public bool Load(PcmWaveData waveData)
            {
                DurationMs = waveData.DurationMs;
                PositionMs = 0;
                IsPlaying = false;
                IsPaused = false;
                IsCompleted = false;
                return true;
            }

            public void Play(long positionMs = 0)
            {
                PositionMs = Math.Clamp(positionMs, 0, DurationMs);
                IsPlaying = true;
                IsPaused = false;
                IsCompleted = false;
            }

            public void Pause()
            {
                if (IsPlaying)
                {
                    IsPlaying = false;
                    IsPaused = true;
                }
            }

            public void Resume()
            {
                if (IsPaused)
                {
                    IsPaused = false;
                    IsPlaying = true;
                }
            }

            public void Stop()
            {
                IsPlaying = false;
                IsPaused = false;
                IsCompleted = false;
                PositionMs = 0;
            }

            public void Seek(long positionMs)
            {
                PositionMs = Math.Clamp(positionMs, 0, DurationMs);
                if (IsPaused)
                {
                    IsPaused = false;
                    IsPlaying = true;
                }
            }

            public long GetPositionMs() => PositionMs;

            public void SetVolume(int volume) => LastVolume = Math.Clamp(volume, 0, 100);

            public void Dispose() => Disposed = true;
        }

        private sealed class FakePcmStreamSink : IPcmStreamSink
        {
            private readonly object _lock = new();
            private readonly int _writeDelayMs;
            private readonly Action? _onFirstWrite;
            private readonly Action<int>? _onBeforeWriteNumber;
            private int _firstWriteSignaled;
            private int _writeCount;

            public FakePcmStreamSink(
                PcmWaveFormat format,
                bool supportsNativeVolume,
                int writeDelayMs = 0,
                Action? onFirstWrite = null,
                bool? supportsNativePause = null,
                Action<int>? onBeforeWriteNumber = null)
            {
                Format = format;
                SupportsNativeVolume = supportsNativeVolume;
                SupportsNativePause = supportsNativePause ?? supportsNativeVolume;
                _writeDelayMs = writeDelayMs;
                _onFirstWrite = onFirstWrite;
                _onBeforeWriteNumber = onBeforeWriteNumber;
            }

            public string SinkName => "FakeSink";
            public PcmWaveFormat Format { get; }
            public bool SupportsNativeVolume { get; }
            public bool SupportsNativePause { get; }
            public List<byte> WrittenBytes { get; } = new();
            public float LastNativeVolume { get; private set; } = 1f;
            public int PausedCount { get; private set; }
            public int ResumedCount { get; private set; }
            public int FlushedCount { get; private set; }
            public bool Drained { get; private set; }
            public bool Disposed { get; private set; }
            public long SimulatedLatencyMs { get; set; }

            public void SetVolume(float volume)
            {
                lock (_lock)
                {
                    LastNativeVolume = volume;
                }
            }

            public int GetWrittenByteCount()
            {
                lock (_lock)
                {
                    return WrittenBytes.Count;
                }
            }

            public byte[] GetWrittenBytesSnapshot()
            {
                lock (_lock)
                {
                    return WrittenBytes.ToArray();
                }
            }

            public bool Write(ReadOnlySpan<byte> pcmBytes)
            {
                if (Disposed)
                {
                    return false;
                }

                var writeNum = Interlocked.Increment(ref _writeCount);
                _onBeforeWriteNumber?.Invoke(writeNum);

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

                    for (var i = 0; i < pcmBytes.Length; i++)
                    {
                        WrittenBytes.Add(pcmBytes[i]);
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
                        SimulatedLatencyMs = 0;
                    }
                }
            }

            public void Resume()
            {
                lock (_lock) { ResumedCount++; }
            }

            public void Flush()
            {
                lock (_lock)
                {
                    FlushedCount++;
                    SimulatedLatencyMs = 0;
                }
            }

            public void Drain()
            {
                lock (_lock) { Drained = true; }
            }

            public long GetLatencyMs() => SimulatedLatencyMs;

            public void Dispose()
            {
                lock (_lock) { Disposed = true; }
            }
        }

        #endregion
    }
}
