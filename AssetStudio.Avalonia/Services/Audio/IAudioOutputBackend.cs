using System;
using AssetStudio.Multimedia;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Audio
{
    internal readonly record struct AudioPlaybackStateSnapshot(
        bool IsPlaying,
        bool IsPaused,
        bool IsCompleted,
        long PositionMs,
        long DurationMs);

    public enum AudioPlatformKind
    {
        Windows,
        Linux,
        MacOS,
        Other
    }

    /// <summary>
    /// Platform-agnostic seekable PCM wave preview player (used by AudioPlaybackService).
    /// Implementations include WinMM (Windows), OpenAL (Linux/macOS/Windows),
    /// PulseAudio/ALSA (Linux), and CoreAudio AudioQueue (macOS).
    /// </summary>
    public interface IPcmAudioPlayer : IDisposable
    {
        string BackendName { get; }

        long DurationMs { get; }

        bool IsPlaying { get; }

        bool IsPaused { get; }

        bool IsCompleted { get; }

        bool Load(string path);

        bool Load(PcmWaveData waveData);

        void Play(long positionMs = 0);

        void Pause();

        void Resume();

        void Stop();

        void Seek(long positionMs);

        long GetPositionMs();

        /// <summary>Sets playback volume on the 0..100 scale.</summary>
        void SetVolume(int volume);
    }

    internal interface IStreamingPcmAudioPlayer : IPcmAudioPlayer
    {
        bool LoadStream(IAudioPcmStream pcmStream);

        void ReleaseMedia();

        AudioPlaybackStateSnapshot GetStateSnapshot();

        bool TryPlay(long positionMs, out string? error)
        {
            Play(positionMs);
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Low-level OS-native PCM output sink (e.g. PulseAudio Simple, ALSA PCM, CoreAudio AudioQueue).
    /// Shared by both <see cref="BufferedPcmAudioPlayer"/> (WAV preview) and <see cref="SinkStreamingAudioPlayer"/> (FFmpeg).
    /// </summary>
    public interface IPcmStreamSink : IDisposable
    {
        string SinkName { get; }

        PcmWaveFormat Format { get; }

        /// <summary>
        /// True when the native sink applies volume itself via <see cref="SetVolume"/>;
        /// false when callers should scale PCM samples in software before <see cref="Write"/>.
        /// </summary>
        bool SupportsNativeVolume { get; }

        /// <summary>
        /// True when <see cref="Pause"/> pauses the native audio queue in place without discarding buffered audio;
        /// false when <see cref="Pause"/> flushes buffered audio (e.g. PulseAudio Simple, ALSA) so callers must
        /// rewind to the pre-flush playback position on resume.
        /// </summary>
        bool SupportsNativePause { get; }

        /// <summary>Sets native volume [0.0..1.0] when <see cref="SupportsNativeVolume"/> is true.</summary>
        void SetVolume(float volume);

        /// <summary>Writes interleaved PCM bytes to the audio device. Returns false if the sink failed or is closed.</summary>
        bool Write(ReadOnlySpan<byte> pcmBytes);

        /// <summary>Pauses playback if supported natively.</summary>
        void Pause();

        /// <summary>Resumes playback if supported natively.</summary>
        void Resume();

        /// <summary>Immediately discards queued audio buffers (used on Stop and Seek).</summary>
        void Flush();

        /// <summary>Waits for already-written audio buffers to finish playing at natural end-of-stream.</summary>
        void Drain();

        /// <summary>Returns estimated buffered audio latency in milliseconds for accurate position reporting.</summary>
        long GetLatencyMs();
    }

    /// <summary>
    /// Platform factory creating native PCM WAV players and FFmpeg streaming <see cref="IAudioPlayer"/> instances.
    /// </summary>
    public interface IAudioBackendFactory
    {
        AudioPlatformKind Platform { get; }

        string PreferredPcmBackendName { get; }

        /// <summary>Creates a native seekable PCM player, or null if no native audio output is available.</summary>
        IPcmAudioPlayer? TryCreatePcmPlayer(Action<string>? log = null);

        /// <summary>Creates a native streaming audio player for FFmpeg/VideoPlayerControl, or null if unavailable.</summary>
        IAudioPlayer? TryCreateStreamingPlayer(int sampleRate, int channels, Action<string>? log = null);
    }
}
