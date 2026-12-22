using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Selects and constructs the appropriate native audio backend for the active OS:
    /// Windows (WinMM -> OpenAL), Linux (OpenAL -> PulseAudio Simple -> ALSA),
    /// macOS (CoreAudio AudioQueue -> OpenAL), with graceful null fallback in headless environments.
    /// </summary>
    public sealed class PlatformAudioBackendFactory : IAudioBackendFactory
    {
        public delegate bool TryCreatePcmBackendDelegate(out IPcmAudioPlayer? player, out string? error);

        public delegate bool TryCreateStreamingBackendDelegate(int sampleRate, int channels, out IAudioPlayer? player, out string? error);

        private readonly Func<IReadOnlyList<(string Name, TryCreatePcmBackendDelegate Create)>> _pcmCandidatesProvider;
        private readonly Func<IReadOnlyList<(string Name, TryCreateStreamingBackendDelegate Create)>> _streamingCandidatesProvider;

        public static PlatformAudioBackendFactory Default { get; } = new();

        public PlatformAudioBackendFactory(
            AudioPlatformKind? platformOverride = null,
            Func<AudioPlatformKind, IReadOnlyList<(string Name, TryCreatePcmBackendDelegate Create)>>? pcmCandidatesFactory = null,
            Func<AudioPlatformKind, IReadOnlyList<(string Name, TryCreateStreamingBackendDelegate Create)>>? streamingCandidatesFactory = null)
        {
            Platform = platformOverride ?? DetectCurrentPlatform();
            _pcmCandidatesProvider = () => (pcmCandidatesFactory ?? GetDefaultPcmCandidates)(Platform);
            _streamingCandidatesProvider = () => (streamingCandidatesFactory ?? GetDefaultStreamingCandidates)(Platform);
        }

        public AudioPlatformKind Platform { get; }

        public string PreferredPcmBackendName => Platform switch
        {
            AudioPlatformKind.Windows => "WinMM PCM",
            AudioPlatformKind.MacOS => "CoreAudio PCM",
            AudioPlatformKind.Linux => "Native PCM",
            _ => "Native PCM"
        };

        public static AudioPlatformKind DetectCurrentPlatform()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return AudioPlatformKind.Windows;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return AudioPlatformKind.Linux;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return AudioPlatformKind.MacOS;
            }

            return AudioPlatformKind.Other;
        }

        public IPcmAudioPlayer? TryCreatePcmPlayer(Action<string>? log = null)
        {
            var candidates = _pcmCandidatesProvider();
            List<string>? errors = null;

            foreach (var (name, create) in candidates)
            {
                try
                {
                    if (create(out var player, out var error) && player != null)
                    {
                        return player;
                    }

                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        errors ??= new List<string>();
                        errors.Add($"{name}: {error}");
                    }
                }
                catch (Exception ex)
                {
                    errors ??= new List<string>();
                    errors.Add($"{name}: {ex.Message}");
                }
            }

            if (errors != null && errors.Count > 0)
            {
                log?.Invoke($"No native PCM audio backend available ({string.Join("; ", errors)}).");
            }

            return null;
        }

        public IAudioPlayer? TryCreateStreamingPlayer(int sampleRate, int channels, Action<string>? log = null)
        {
            if (sampleRate <= 0 || channels <= 0)
            {
                log?.Invoke($"Invalid streaming audio parameters: {sampleRate} Hz, {channels} ch.");
                return null;
            }

            var candidates = _streamingCandidatesProvider();
            List<string>? errors = null;

            foreach (var (name, create) in candidates)
            {
                try
                {
                    if (create(sampleRate, channels, out var player, out var error) && player != null)
                    {
                        return player;
                    }

                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        errors ??= new List<string>();
                        errors.Add($"{name}: {error}");
                    }
                }
                catch (Exception ex)
                {
                    errors ??= new List<string>();
                    errors.Add($"{name}: {ex.Message}");
                }
            }

            if (errors != null && errors.Count > 0)
            {
                log?.Invoke($"No native streaming audio backend available ({string.Join("; ", errors)}).");
            }

            return null;
        }

        private static IReadOnlyList<(string Name, TryCreatePcmBackendDelegate Create)> GetDefaultPcmCandidates(AudioPlatformKind platform)
        {
            return platform switch
            {
                AudioPlatformKind.Windows => new (string, TryCreatePcmBackendDelegate)[]
                {
                    ("WinMM PCM", TryCreateWinMmPcm),
                    ("OpenAL PCM", TryCreateOpenAlPcm)
                },
                AudioPlatformKind.Linux => new (string, TryCreatePcmBackendDelegate)[]
                {
                    ("OpenAL PCM", TryCreateOpenAlPcm),
                    ("PulseAudio PCM", TryCreatePulseAudioPcm),
                    ("ALSA PCM", TryCreateAlsaPcm)
                },
                AudioPlatformKind.MacOS => new (string, TryCreatePcmBackendDelegate)[]
                {
                    ("CoreAudio PCM", TryCreateCoreAudioPcm),
                    ("OpenAL PCM", TryCreateOpenAlPcm)
                },
                _ => new (string, TryCreatePcmBackendDelegate)[]
                {
                    ("OpenAL PCM", TryCreateOpenAlPcm)
                }
            };
        }

        private static IReadOnlyList<(string Name, TryCreateStreamingBackendDelegate Create)> GetDefaultStreamingCandidates(AudioPlatformKind platform)
        {
            return platform switch
            {
                AudioPlatformKind.Windows => new (string, TryCreateStreamingBackendDelegate)[]
                {
                    ("WinMM", TryCreateWinMmStreaming),
                    ("OpenAL", TryCreateOpenAlStreaming)
                },
                AudioPlatformKind.Linux => new (string, TryCreateStreamingBackendDelegate)[]
                {
                    ("OpenAL", TryCreateOpenAlStreaming),
                    ("PulseAudio", TryCreatePulseAudioStreaming),
                    ("ALSA", TryCreateAlsaStreaming)
                },
                AudioPlatformKind.MacOS => new (string, TryCreateStreamingBackendDelegate)[]
                {
                    ("CoreAudio", TryCreateCoreAudioStreaming),
                    ("OpenAL", TryCreateOpenAlStreaming)
                },
                _ => new (string, TryCreateStreamingBackendDelegate)[]
                {
                    ("OpenAL", TryCreateOpenAlStreaming)
                }
            };
        }

        private static bool TryCreateWinMmPcm(out IPcmAudioPlayer? player, out string? error)
        {
            if (!OperatingSystem.IsWindows())
            {
                player = null;
                error = "WinMM is only supported on Windows.";
                return false;
            }

            player = new WinMmAudioPlayer();
            error = null;
            return true;
        }

        private static bool TryCreateWinMmStreaming(int sampleRate, int channels, out IAudioPlayer? player, out string? error)
        {
            if (!OperatingSystem.IsWindows())
            {
                player = null;
                error = "WinMM is only supported on Windows.";
                return false;
            }

            var winMm = new WinMmAudioPlayer(sampleRate, channels);
            if (!winMm.IsStreamingDeviceOpen)
            {
                winMm.Dispose();
                player = null;
                error = "WinMM waveOutOpen failed to open default audio device.";
                return false;
            }

            player = winMm;
            error = null;
            return true;
        }

        private static bool TryCreateOpenAlPcm(out IPcmAudioPlayer? player, out string? error)
        {
            if (OpenAlPcmAudioPlayer.TryCreate(out var alPlayer, out error) && alPlayer != null)
            {
                player = alPlayer;
                return true;
            }

            player = null;
            return false;
        }

        private static bool TryCreateOpenAlStreaming(int sampleRate, int channels, out IAudioPlayer? player, out string? error)
        {
            if (OpenAlStreamingAudioPlayer.TryCreate(sampleRate, channels, out var alPlayer, out error) && alPlayer != null)
            {
                player = alPlayer;
                return true;
            }

            player = null;
            return false;
        }

        private static bool TryCreatePulseAudioPcm(out IPcmAudioPlayer? player, out string? error)
        {
            if (!PulseAudioPcmSink.IsAvailable(out error))
            {
                player = null;
                return false;
            }

            player = new BufferedPcmAudioPlayer(
                "PulseAudio PCM",
                static fmt => PulseAudioPcmSink.TryOpen(fmt, out var sink, out _) ? sink : null);
            error = null;
            return true;
        }

        private static bool TryCreatePulseAudioStreaming(int sampleRate, int channels, out IAudioPlayer? player, out string? error)
        {
            var outputChannels = channels == 1 ? 1 : 2;
            var format = new PcmWaveFormat(sampleRate, outputChannels, 16);
            if (!PulseAudioPcmSink.TryOpen(format, out var sink, out error) || sink == null)
            {
                player = null;
                return false;
            }

            try
            {
                player = new SinkStreamingAudioPlayer(sampleRate, channels, sink);
            }
            catch
            {
                sink.Dispose();
                throw;
            }
            error = null;
            return true;
        }

        private static bool TryCreateAlsaPcm(out IPcmAudioPlayer? player, out string? error)
        {
            if (!AlsaPcmSink.IsAvailable(out error))
            {
                player = null;
                return false;
            }

            player = new BufferedPcmAudioPlayer(
                "ALSA PCM",
                static fmt => AlsaPcmSink.TryOpen(fmt, out var sink, out _) ? sink : null);
            error = null;
            return true;
        }

        private static bool TryCreateAlsaStreaming(int sampleRate, int channels, out IAudioPlayer? player, out string? error)
        {
            var outputChannels = channels == 1 ? 1 : 2;
            var format = new PcmWaveFormat(sampleRate, outputChannels, 16);
            if (!AlsaPcmSink.TryOpen(format, out var sink, out error) || sink == null)
            {
                player = null;
                return false;
            }

            try
            {
                player = new SinkStreamingAudioPlayer(sampleRate, channels, sink);
            }
            catch
            {
                sink.Dispose();
                throw;
            }
            error = null;
            return true;
        }

        private static bool TryCreateCoreAudioPcm(out IPcmAudioPlayer? player, out string? error)
        {
            if (!CoreAudioPcmSink.IsAvailable(out error))
            {
                player = null;
                return false;
            }

            player = new BufferedPcmAudioPlayer(
                "CoreAudio PCM",
                static fmt => CoreAudioPcmSink.TryOpen(fmt, out var sink, out _) ? sink : null);
            error = null;
            return true;
        }

        private static bool TryCreateCoreAudioStreaming(int sampleRate, int channels, out IAudioPlayer? player, out string? error)
        {
            var outputChannels = channels == 1 ? 1 : 2;
            var format = new PcmWaveFormat(sampleRate, outputChannels, 16);
            if (!CoreAudioPcmSink.TryOpen(format, out var sink, out error) || sink == null)
            {
                player = null;
                return false;
            }

            try
            {
                player = new SinkStreamingAudioPlayer(sampleRate, channels, sink);
            }
            catch
            {
                sink.Dispose();
                throw;
            }
            error = null;
            return true;
        }
    }
}
