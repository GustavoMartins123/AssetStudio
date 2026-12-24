using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Caching;
using AssetStudio.Multimedia;
using AssetStudio.Processes;
using AssetStudio.Storage;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services
{
    /// <summary>Decoded/prepared audio bytes produced off the UI thread (PCM WAV, transcoded WAV or raw container).</summary>
    public sealed class AudioPreviewSource
    {
        public AudioPreviewSource(byte[] data, string extension, long durationMs, string sourceDescription)
        {
            Data = data ?? Array.Empty<byte>();
            Extension = AudioPreviewMedia.NormalizeExtension(extension);
            DurationMs = Math.Max(0, durationMs);
            SourceDescription = sourceDescription ?? string.Empty;
        }

        public byte[] Data { get; }
        public string? ExistingFilePath { get; init; }
        internal bool OwnsExistingFilePath { get; init; }
        public Func<IAudioPcmStream?>? OpenPcmStream { get; init; }
        public bool PreferStreaming { get; init; }
        public string Extension { get; }
        public long DurationMs { get; }
        public string SourceDescription { get; }
    }

    /// <summary>A prepared audio preview materialised as a uniquely named temp file owned by <see cref="AudioPlaybackService"/>.</summary>
    public sealed class AudioPreviewMedia
    {
        public AudioPreviewMedia(string filePath, string extension, long durationMs, string sourceDescription)
        {
            FilePath = filePath;
            Extension = NormalizeExtension(extension);
            DurationMs = Math.Max(0, durationMs);
            SourceDescription = sourceDescription ?? string.Empty;
        }

        public string FilePath { get; }
        public Func<IAudioPcmStream?>? OpenPcmStream { get; init; }
        public bool PreferStreaming { get; init; }
        internal bool IsStreaming => OpenPcmStream != null && PreferStreaming;
        public string Extension { get; }
        public long DurationMs { get; }
        public string SourceDescription { get; }

        public bool IsWave => Extension == ".wav";

        /// <summary>
        /// Raw FMOD sample bank that neither <c>UnityAudioDecoder</c> nor the FFmpeg transcoder could turn into PCM.
        /// Such data is never handed to a streaming player (raw FSB5 playback in FFmpeg is unreliable).
        /// </summary>
        public bool IsRawFsb => Extension == ".fsb";

        public static string NormalizeExtension(string? extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return ".wav";
            }

            var normalized = extension.Trim().ToLowerInvariant();
            if (!normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = "." + normalized;
            }

            return normalized switch
            {
                ".aiff" => ".aif",
                ".mpeg" => ".mp3",
                _ => normalized
            };
        }
    }

    /// <summary>One concrete audio output strategy (WinMM PCM, FFmpeg stream, system player process, ...).</summary>
    public interface IAudioPreviewBackend : IDisposable
    {
        string BackendName { get; }

        /// <summary>Message reported when <see cref="PlayFromStartAsync"/> fails.</summary>
        string PlaybackFailureMessage { get; }

        bool CanSeek { get; }

        bool IsPlaying { get; }

        /// <summary>Playback reached (or is within the premature-end tolerance of) the end of the media.</summary>
        bool IsEnded { get; }

        double PositionSeconds { get; }

        double DurationSeconds { get; }

        /// <summary>Raised (possibly on a player thread) when the backend reports end of media.</summary>
        event EventHandler? EndReached;

        /// <summary>Opens the prepared media; heavy work must run off the calling (UI) thread.</summary>
        Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken);

        /// <summary>Rewinds and starts playback from zero (may reopen the media off the UI thread).</summary>
        Task<bool> PlayFromStartAsync(CancellationToken cancellationToken);

        /// <summary>Starts / resumes from the current position.</summary>
        void Play();

        void Pause();

        /// <summary>Stops and rewinds to zero.</summary>
        void Stop();

        /// <summary>Synchronous rewind-and-play used for looping.</summary>
        void Restart();

        void Seek(double seconds);

        /// <summary>Volume on the 0..100 scale.</summary>
        void SetVolume(int volume);
    }

    /// <summary>Creates backends and decides which media they can handle (strategy selection lives here, not in MainWindow).</summary>
    public interface IAudioPreviewBackendFactory
    {
        string Name { get; }

        /// <summary>Message reported when this backend cannot open the media.</summary>
        string FailureMessage { get; }

        bool CanHandle(AudioPreviewMedia media);

        IAudioPreviewBackend Create();
    }

    public sealed class DelegateAudioPreviewBackendFactory : IAudioPreviewBackendFactory
    {
        private readonly Func<AudioPreviewMedia, bool> _canHandle;
        private readonly Func<IAudioPreviewBackend> _create;

        public DelegateAudioPreviewBackendFactory(
            string name,
            string failureMessage,
            Func<AudioPreviewMedia, bool> canHandle,
            Func<IAudioPreviewBackend> create)
        {
            Name = name;
            FailureMessage = failureMessage;
            _canHandle = canHandle;
            _create = create;
        }

        public string Name { get; }
        public string FailureMessage { get; }

        public bool CanHandle(AudioPreviewMedia media) => _canHandle(media);

        public IAudioPreviewBackend Create() => _create();
    }

    public enum AudioPreviewResultStatus
    {
        Ready,
        Started,
        Missing,
        Unsupported,
        Failed,
        Cancelled
    }

    public readonly record struct AudioPreviewResult(AudioPreviewResultStatus Status, string Message)
    {
        public bool IsSuccess => Status is AudioPreviewResultStatus.Ready or AudioPreviewResultStatus.Started;

        public static AudioPreviewResult Cancelled { get; } = new(AudioPreviewResultStatus.Cancelled, string.Empty);
    }

    public readonly record struct AudioPlaybackSnapshot(bool HasBackend, long PositionMs, long DurationMs, bool IsPlaying, bool IsEnded);

    /// <summary>Result of analysing raw audio bytes (decoding FSB5 when supported, or detecting container format).</summary>
    public readonly record struct AudioPreviewAnalysisResult(byte[]? RebuiltData, string Extension, long DurationMs, bool DecodedFromFsb);

    /// <summary>
    /// Stateless, off-UI-thread audio preview preparation: FSB5 PCM/ADPCM decoding via <see cref="UnityAudioDecoder"/>,
    /// container sniffing, FFmpeg PCM WAV transcoding with unique temp files, and WAV header duration inspection.
    /// </summary>
    public static class AudioPreviewPreparer
    {
        public static bool IsFsb5Header(byte[]? data)
        {
            return AudioExportTranscoding.IsFsb5Header(data);
        }

        public static string FormatAudioClipCompressionInfo(AudioClip audioClip)
        {
            var infoText = "Compression format: ";
            if (audioClip.version[0] < 5)
            {
                return infoText + audioClip.m_Type switch
                {
                    FMODSoundType.ACC => "Acc",
                    FMODSoundType.AIFF => "AIFF",
                    FMODSoundType.IT => "Impulse tracker",
                    FMODSoundType.MOD => "Protracker / Fasttracker MOD",
                    FMODSoundType.MPEG => "MP2/MP3 MPEG",
                    FMODSoundType.OGGVORBIS => "Ogg vorbis",
                    FMODSoundType.S3M => "ScreamTracker 3",
                    FMODSoundType.WAV => "Microsoft WAV",
                    FMODSoundType.XM => "FastTracker 2 XM",
                    FMODSoundType.XMA => "Xbox360 XMA",
                    FMODSoundType.VAG => "PlayStation Portable ADPCM",
                    FMODSoundType.AUDIOQUEUE => "iPhone",
                    _ => "Unknown"
                };
            }

            return infoText + audioClip.m_CompressionFormat switch
            {
                AudioCompressionFormat.PCM => "PCM",
                AudioCompressionFormat.Vorbis => "Vorbis",
                AudioCompressionFormat.ADPCM => "ADPCM",
                AudioCompressionFormat.MP3 => "MP3",
                AudioCompressionFormat.PSMVAG => "PlayStation Portable ADPCM",
                AudioCompressionFormat.HEVAG => "PSVita ADPCM",
                AudioCompressionFormat.XMA => "Xbox360 XMA",
                AudioCompressionFormat.AAC => "AAC",
                AudioCompressionFormat.GCADPCM => "Nintendo 3DS/Wii DSP",
                AudioCompressionFormat.ATRAC9 => "PSVita ATRAC9",
                _ => "Unknown"
            };
        }

        public static AudioPreviewSource? PrepareAudioClip(
            AudioClip audioClip,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory = null,
            AudioTranscodeToWav? transcoder = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var audioData = audioClip.m_AudioData.GetData();
            cancellationToken.ThrowIfCancellationRequested();
            if (audioData == null || audioData.Length == 0)
            {
                return null;
            }

            var converter = new AudioClipConverter(audioClip);
            var fallbackExtension = AudioPreviewMedia.NormalizeExtension(converter.GetExtensionName());
            var metadataDurationMs = audioClip.m_Length > 0 ? (long)(audioClip.m_Length * 1000.0) : 0L;

            return PrepareRawAudioData(
                audioData,
                fallbackExtension,
                metadataDurationMs,
                isLinux,
                preferTranscode,
                cancellationToken,
                tempDirectory,
                transcoder,
                audioClip.m_SubsoundIndex);
        }

        internal static AudioPreviewSource? PrepareAudioClipForPlayback(
            AudioClip audioClip,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory = null,
            AudioTranscodeToWav? transcoder = null) =>
            PrepareAudioClipForPlayback(
                audioClip,
                isLinux,
                preferTranscode,
                cancellationToken,
                tempDirectory,
                transcoder,
                allowStreaming: true);

        internal static AudioPreviewSource? PrepareAudioClipForPlayback(
            AudioClip audioClip,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory,
            AudioTranscodeToWav? transcoder,
            bool allowStreaming)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (allowStreaming && !preferTranscode && HasAudioClipData(audioClip))
            {
                var streamDurationMs = audioClip.m_Length > 0 ? (long)(audioClip.m_Length * 1000.0) : 0L;
                var sourceDescription = FormatStreamSourceDescription(audioClip);
                return new AudioPreviewSource(Array.Empty<byte>(), ".wav", streamDurationMs, sourceDescription)
                {
                    OpenPcmStream = () =>
                    {
                        if (UnityAudioDecoder.TryOpenPcmStream(audioClip, out var pcmStream, out var streamError, downmixToStereo: false))
                        {
                            return pcmStream;
                        }

                        if (!string.IsNullOrWhiteSpace(streamError))
                        {
                            Logger.Debug($"Direct PCM decode unavailable for '{audioClip.m_Name}': {streamError}");
                        }

                        return null;
                    },
                    PreferStreaming = true
                };
            }

            var audioData = audioClip.m_AudioData.GetData();
            cancellationToken.ThrowIfCancellationRequested();
            if (audioData == null || audioData.Length == 0)
            {
                return null;
            }

            var converter = new AudioClipConverter(audioClip);
            var fallbackExtension = AudioPreviewMedia.NormalizeExtension(converter.GetExtensionName());
            var metadataDurationMs = audioClip.m_Length > 0 ? (long)(audioClip.m_Length * 1000.0) : 0L;

            return PrepareRawAudioDataCore(
                audioData,
                fallbackExtension,
                metadataDurationMs,
                isLinux,
                preferTranscode,
                cancellationToken,
                tempDirectory,
                transcoder,
                audioClip.m_SubsoundIndex,
                retainTranscodedOutputFile: true);
        }

        private static bool HasAudioClipData(AudioClip audioClip)
        {
            return audioClip.m_AudioData != null && (audioClip.m_AudioData.LongSize > 0 || audioClip.m_Size > 0);
        }

        internal static string FormatStreamSourceDescription(AudioClip audioClip)
        {
            var converter = new AudioClipConverter(audioClip);
            var ext = AudioPreviewMedia.NormalizeExtension(converter.GetExtensionName()).ToUpperInvariant().TrimStart('.');
            return string.IsNullOrEmpty(ext) ? "PCM" : $"{ext} -> PCM";
        }

        public static AudioPreviewSource? PrepareRawAudioData(
            byte[] audioData,
            string fallbackExtension,
            long metadataDurationMs,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory = null,
            AudioTranscodeToWav? transcoder = null,
            int subsoundIndex = 0) =>
            PrepareRawAudioDataCore(
                audioData,
                fallbackExtension,
                metadataDurationMs,
                isLinux,
                preferTranscode,
                cancellationToken,
                tempDirectory,
                transcoder,
                subsoundIndex,
                retainTranscodedOutputFile: false);

        internal static AudioPreviewSource? PrepareRawAudioDataForPlayback(
            byte[] audioData,
            string fallbackExtension,
            long metadataDurationMs,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory = null,
            AudioTranscodeToWav? transcoder = null,
            int subsoundIndex = 0) =>
            PrepareRawAudioDataCore(
                audioData,
                fallbackExtension,
                metadataDurationMs,
                isLinux,
                preferTranscode,
                cancellationToken,
                tempDirectory,
                transcoder,
                subsoundIndex,
                retainTranscodedOutputFile: true);

        private static AudioPreviewSource? PrepareRawAudioDataCore(
            byte[] audioData,
            string fallbackExtension,
            long metadataDurationMs,
            bool isLinux,
            bool preferTranscode,
            CancellationToken cancellationToken,
            string? tempDirectory,
            AudioTranscodeToWav? transcoder,
            int subsoundIndex,
            bool retainTranscodedOutputFile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (audioData == null || audioData.Length == 0)
            {
                return null;
            }

            var normalizedFallback = AudioPreviewMedia.NormalizeExtension(fallbackExtension);
            var analysis = AnalyzeAudioData(audioData, normalizedFallback, metadataDurationMs, subsoundIndex);
            cancellationToken.ThrowIfCancellationRequested();

            var sampleData = analysis.RebuiltData ?? audioData;
            var formatExtension = analysis.Extension;
            var durationMs = analysis.DurationMs > 0 ? analysis.DurationMs : Math.Max(0, metadataDurationMs);
            var sourceDescription = analysis.DecodedFromFsb
                ? (string.Equals(formatExtension, ".ogg", StringComparison.OrdinalIgnoreCase)
                    ? "FSB5 -> OGG (Vorbis)"
                    : "FSB5 -> WAV (PCM)")
                : formatExtension.ToUpperInvariant().TrimStart('.');

            if (ShouldTranscodeAudioForPreview(formatExtension, preferTranscode))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long estimatedBytes = sampleData.LongLength * 4L;
                string workDir;
                if (string.IsNullOrEmpty(tempDirectory))
                {
                    workDir = TempStorageRouter.Default.ResolveTempDirectory(requiredBytes: estimatedBytes, subFolder: "Audio");
                }
                else
                {
                    TempStorageRouter.Default.EnsureSpaceOrSpillover(tempDirectory, estimatedBytes, "Audio", out workDir, out _);
                }

                var inputPath = MediaTempFiles.CreateUniquePath(workDir, "assetstudio_audio_in_", formatExtension);
                var outputPath = MediaTempFiles.CreateUniquePath(workDir, "assetstudio_audio_out_", ".wav");
                var outputOwnershipTransferred = false;
                long stagedInputBytes = 0L;
                long stagedOutputBytes = 0L;
                CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Audio);
                try
                {
                    File.WriteAllBytes(inputPath, sampleData);
                    stagedInputBytes = sampleData.LongLength;
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Audio, deltaBytes: stagedInputBytes);
                    var succeeded = transcoder != null
                        ? transcoder(inputPath, outputPath, cancellationToken)
                        : FFmpegAudioTranscoder.TryTranscodeToPcmWav(inputPath, outputPath, cancellationToken).Success;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (succeeded && File.Exists(outputPath))
                    {
                        var fileInfo = new FileInfo(outputPath);
                        if (fileInfo.Length > 0)
                        {
                            formatExtension = ".wav";
                            sourceDescription += " -> WAV (Transcoded)";
                            if (retainTranscodedOutputFile)
                            {
                                var waveDurationMs = TryGetWaveDurationMsFromFile(outputPath);
                                if (waveDurationMs > 0)
                                {
                                    durationMs = waveDurationMs;
                                }
                                var result = new AudioPreviewSource(Array.Empty<byte>(), formatExtension, durationMs, sourceDescription)
                                {
                                    ExistingFilePath = outputPath,
                                    OwnsExistingFilePath = true,
                                    PreferStreaming = true
                                };
                                outputOwnershipTransferred = true;
                                return result;
                            }

                            stagedOutputBytes = fileInfo.Length;
                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Audio, deltaBytes: stagedOutputBytes);
                            sampleData = File.ReadAllBytes(outputPath);
                        }
                    }
                }
                finally
                {
                    MediaTempFiles.TryDeleteNow(inputPath);
                    if (stagedInputBytes > 0L && !File.Exists(inputPath))
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Audio, deltaBytes: -stagedInputBytes);
                        CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Audio, bytes: stagedInputBytes);
                    }
                    if (!outputOwnershipTransferred)
                    {
                        MediaTempFiles.TryDeleteNow(outputPath);
                        if (stagedOutputBytes > 0L && !File.Exists(outputPath))
                        {
                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Audio, deltaBytes: -stagedOutputBytes);
                            CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Audio, bytes: stagedOutputBytes);
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (formatExtension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                var waveDurationMs = TryGetWaveDurationMs(sampleData);
                if (waveDurationMs > 0)
                {
                    durationMs = waveDurationMs;
                }
            }

            return new AudioPreviewSource(sampleData, formatExtension, durationMs, sourceDescription);
        }

        public static AudioPreviewAnalysisResult AnalyzeAudioData(byte[] audioData, string fallbackExtension, long metadataDurationMs = 0, int subsoundIndex = 0)
        {
            byte[]? rebuiltData = null;
            var rebuiltExtension = AudioPreviewMedia.NormalizeExtension(fallbackExtension);
            var decodedFromFsb = false;

            if (IsFsb5Header(audioData))
            {
                try
                {
                    rebuiltData = UnityAudioDecoder.ConvertToWav(audioData, subsoundIndex);
                    if (rebuiltData != null && rebuiltData.Length > 0)
                    {
                        rebuiltExtension = ".wav";
                        decodedFromFsb = true;
                    }
                    else
                    {
                        rebuiltData = UnityAudioDecoder.ConvertToOgg(audioData, subsoundIndex);
                        if (rebuiltData != null && rebuiltData.Length > 0)
                        {
                            rebuiltExtension = ".ogg";
                            decodedFromFsb = true;
                        }
                        else
                        {
                            rebuiltData = null;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Audio preview FSB decode failed (subsound {subsoundIndex}), falling back to raw header detection: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    rebuiltData = null;
                }
            }

            if (rebuiltData == null)
            {
                rebuiltExtension = DetectAudioExtension(audioData, rebuiltExtension);
            }

            return new AudioPreviewAnalysisResult(rebuiltData, rebuiltExtension, Math.Max(0, metadataDurationMs), decodedFromFsb);
        }

        public static bool ShouldTranscodeAudioForPreview(string extension, bool preferTranscode)
        {
            if (preferTranscode)
            {
                return true;
            }

            return AudioPreviewMedia.NormalizeExtension(extension) switch
            {
                ".wav" => false,
                ".aac" or ".aif" or ".aiff" or ".flac" or ".fsb" or ".m4a" or ".mp3" or ".ogg"
                    or ".it" or ".mod" or ".s3m" or ".xm" => true,
                _ => false
            };
        }

        public static string DetectAudioExtension(byte[] data, string fallback)
        {
            if (data == null || data.Length < 4)
            {
                return fallback;
            }

            if (IsFsb5Header(data))
            {
                return ".fsb";
            }

            // MP3 ID3 header
            if (data[0] == 0x49 && data[1] == 0x44 && data[2] == 0x33)
            {
                return ".mp3";
            }

            // MP3 frame sync (11 bits set)
            if (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0)
            {
                return ".mp3";
            }

            // Ogg container
            if (data[0] == 0x4F && data[1] == 0x67 && data[2] == 0x67 && data[3] == 0x53)
            {
                return ".ogg";
            }

            // RIFF WAVE
            if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46)
            {
                return ".wav";
            }

            // FLAC
            if (data[0] == 0x66 && data[1] == 0x4C && data[2] == 0x61 && data[3] == 0x43)
            {
                return ".flac";
            }

            return fallback;
        }

        public static long TryGetWaveDurationMs(byte[] data)
        {
            try
            {
                if (data == null
                    || data.Length < 44
                    || data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F'
                    || data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E')
                {
                    return 0;
                }

                var chunkOffset = 12;
                var byteRate = 0;
                var dataSize = 0;

                while (chunkOffset + 8 <= data.Length)
                {
                    var chunkId = data.AsSpan(chunkOffset, 4);
                    var chunkSize = BitConverter.ToInt32(data, chunkOffset + 4);
                    if (chunkSize < 0)
                    {
                        return 0;
                    }

                    if (IsWaveChunkIdIgnoreCase(chunkId, "fmt "u8))
                    {
                        if (chunkSize >= 16 && chunkOffset + 8 + 16 <= data.Length)
                        {
                            byteRate = BitConverter.ToInt32(data, chunkOffset + 8 + 8);
                        }
                    }
                    else if (IsWaveChunkIdIgnoreCase(chunkId, "data"u8))
                    {
                        dataSize = chunkSize;
                        break;
                    }

                    var paddedSize = chunkSize + (chunkSize & 1);
                    if (paddedSize > data.Length - chunkOffset - 8)
                    {
                        break;
                    }

                    chunkOffset += 8 + paddedSize;
                }

                if (byteRate > 0 && dataSize > 0)
                {
                    return (long)((double)dataSize / byteRate * 1000.0);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to parse WAV duration metadata for audio preview: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return 0;
        }

        private static bool IsWaveChunkIdIgnoreCase(ReadOnlySpan<byte> chunkId, ReadOnlySpan<byte> lowerAsciiLiteral)
        {
            if (chunkId.Length != 4 || lowerAsciiLiteral.Length != 4)
            {
                return false;
            }
            for (int i = 0; i < 4; i++)
            {
                byte expected = lowerAsciiLiteral[i];
                byte actual = chunkId[i];
                if (expected is >= (byte)'a' and <= (byte)'z')
                {
                    if ((actual | 0x20) != expected) return false;
                }
                else if (actual != expected)
                {
                    return false;
                }
            }
            return true;
        }

        private static long TryGetWaveDurationMsFromFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 44)
                {
                    return 0;
                }

                Span<byte> header = stackalloc byte[12];
                if (stream.ReadAtLeast(header, 12, throwOnEndOfStream: false) != 12
                    || !header[..4].SequenceEqual("RIFF"u8)
                    || !header.Slice(8, 4).SequenceEqual("WAVE"u8))
                {
                    return 0;
                }

                Span<byte> chunkHeader = stackalloc byte[8];
                Span<byte> fmtPayload = stackalloc byte[16];
                var byteRate = 0;
                var dataSize = 0;
                long position = 12;

                while (position + 8 <= stream.Length)
                {
                    stream.Position = position;
                    if (stream.ReadAtLeast(chunkHeader, 8, throwOnEndOfStream: false) != 8)
                    {
                        break;
                    }

                    var chunkSize = BitConverter.ToInt32(chunkHeader.Slice(4, 4));
                    if (chunkSize < 0)
                    {
                        return 0;
                    }

                    var chunkId = chunkHeader[..4];
                    if (IsWaveChunkIdIgnoreCase(chunkId, "fmt "u8))
                    {
                        if (chunkSize >= 16 && position + 8 + 16 <= stream.Length && stream.ReadAtLeast(fmtPayload, 16, throwOnEndOfStream: false) == 16)
                        {
                            byteRate = BitConverter.ToInt32(fmtPayload.Slice(8, 4));
                        }
                    }
                    else if (IsWaveChunkIdIgnoreCase(chunkId, "data"u8))
                    {
                        dataSize = chunkSize;
                        break;
                    }

                    long paddedSize = (long)chunkSize + (chunkSize & 1);
                    if (paddedSize > stream.Length - position - 8)
                    {
                        break;
                    }

                    position += 8 + paddedSize;
                }

                if (byteRate > 0 && dataSize > 0)
                {
                    return (long)((double)dataSize / byteRate * 1000.0);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to parse WAV duration metadata for audio preview file: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return 0;
        }
    }

    /// <summary>
    /// Owns the audio preview session: off-UI-thread decode + unique temp file, ordered backend fallback,
    /// stale-load cancellation on rapid clip switching, end-of-media marshalling and background temp cleanup.
    /// </summary>
    public sealed class AudioPlaybackService : IDisposable
    {
        public const long PrematureEndToleranceMs = 1500;
        public const string TempFilePrefix = "assetstudio_audio_";

        internal static long ComputeEndToleranceMs(long durationMs)
        {
            if (durationMs <= 0)
            {
                return PrematureEndToleranceMs;
            }

            return Math.Min(PrematureEndToleranceMs, Math.Max(150L, durationMs / 4L));
        }
        private const int TempDeleteAttempts = 6;
        private const int TempDeleteRetryDelayMs = 40;

        private readonly object _gate = new();
        private readonly IReadOnlyList<IAudioPreviewBackendFactory> _factories;
        private readonly Action<Action> _dispatchToUi;
        private readonly Action<string>? _log;
        private readonly string _tempDirectory;
        private readonly Func<long> _nowTickMsProvider;
        private readonly MediaTimelineTracker _timeline = new();

        private long _sessionId;
        private CancellationTokenSource? _loadCts;
        private CancellationTokenSource? _playCts;
        private IAudioPreviewBackend? _backend;
        private AudioPreviewMedia? _media;
        private string? _tempPath;
        private bool _ownsTempPath;
        private string? _assetId;
        private int _volume = 80;
        private volatile bool _disposed;

        public AudioPlaybackService(
            IEnumerable<IAudioPreviewBackendFactory> factories,
            Action<Action>? dispatchToUi = null,
            string? tempDirectory = null,
            Action<string>? log = null,
            Func<long>? nowTickMsProvider = null)
        {
            _factories = (factories ?? throw new ArgumentNullException(nameof(factories))).ToArray();
            _dispatchToUi = dispatchToUi ?? (static action => action());
            _tempDirectory = string.IsNullOrEmpty(tempDirectory) ? ResolveDefaultAudioTempDirectory() : tempDirectory;
            _log = log;
            _nowTickMsProvider = nowTickMsProvider ?? (static () => Environment.TickCount64);
        }

        private static string ResolveDefaultAudioTempDirectory()
        {
            try
            {
                return TempStorageRouter.Default.ResolveTempDirectory(subFolder: "Audio", requireFreeSpace: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Path.Combine(Path.GetTempPath(), "AssetStudio", "Temp", "Audio");
            }
        }

        /// <summary>
        /// Builds the platform-appropriate ordered backend strategy:
        /// Windows prefers WinMM PCM for WAV with FFmpeg fallback; Linux prefers native PCM (OpenAL/PulseAudio/ALSA)
        /// for WAV, then FFmpeg (with native streaming sink), then bundled/system player process fallback;
        /// macOS and other OSes prefer native PCM (CoreAudio/OpenAL) for WAV with FFmpeg fallback.
        /// Raw undecoded FSB5 is never passed to FFmpeg.
        /// </summary>
        public static IReadOnlyList<IAudioPreviewBackendFactory> CreateDefaultFactories(
            Func<IPcmAudioPlayer?> getOrCreatePcmPlayer,
            SemaphoreSlim pcmLoadGate,
            Func<FFmpegMediaPlayer?> createFFmpegPlayer,
            Action<string>? log = null,
            bool? isWindowsOverride = null,
            bool? isLinuxOverride = null)
        {
            var isWindows = isWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var isLinux = isLinuxOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

            var pcmName = isWindows ? "WinMM PCM" : "Native PCM";
            var factories = new List<IAudioPreviewBackendFactory>
            {
                new DelegateAudioPreviewBackendFactory(
                    pcmName,
                    "Failed to initialize native PCM wave audio preview player.",
                    static media => media.IsWave || media.IsStreaming,
                    () =>
                    {
                        var player = getOrCreatePcmPlayer();
                        if (player == null)
                        {
                            throw new InvalidOperationException("No native PCM audio output device is available.");
                        }

                        return new PcmWaveAudioPreviewBackend(player, pcmLoadGate);
                    }),
                new DelegateAudioPreviewBackendFactory(
                    "FFmpeg",
                    "FFmpeg media player could not open the audio format.",
                    static media => !media.IsRawFsb,
                    () => new FFmpegAudioPreviewBackend(createFFmpegPlayer))
            };

            if (isLinux)
            {
                factories.Add(new DelegateAudioPreviewBackendFactory(
                    "System audio player",
                    "Linux audio preview could not start a bundled or system audio player.",
                    static media => !media.IsRawFsb,
                    () => new ProcessAudioPreviewBackend(log)));
            }

            return factories;
        }

        /// <summary>Raised on the UI dispatcher when the active backend genuinely reached the end of the media.</summary>
        public event EventHandler? PlaybackEnded;

        public long SessionId => Interlocked.Read(ref _sessionId);

        public IAudioPreviewBackend? ActiveBackend
        {
            get { lock (_gate) { return _backend; } }
        }

        public bool HasActiveBackend => ActiveBackend != null;

        public string BackendName => ActiveBackend?.BackendName ?? string.Empty;

        public bool CanSeek => ActiveBackend?.CanSeek == true;

        public bool IsPlaying => ActiveBackend?.IsPlaying == true;

        public AudioPreviewMedia? CurrentMedia
        {
            get { lock (_gate) { return _media; } }
        }

        public string? CurrentAssetId
        {
            get { lock (_gate) { return _assetId; } }
        }

        public string? CurrentTempPath
        {
            get { lock (_gate) { return _tempPath; } }
        }

        public long DurationMs => CurrentMedia?.DurationMs ?? 0;

        public string SourceDescription => CurrentMedia?.SourceDescription ?? string.Empty;

        public int Volume => Volatile.Read(ref _volume);

        public bool HasPendingSeek => _timeline.HasPendingSeek;

        /// <summary>
        /// Begins a user scrub/drag seek barrier on the unified timeline tracker so polling ticks
        /// cannot snap the slider or timestamp readout backward before <see cref="Seek"/> commits.
        /// </summary>
        public long BeginUserSeek(long targetMs)
        {
            var durationMs = DurationMs;
            var clamped = durationMs > 0 ? Math.Clamp(targetMs, 0L, durationMs) : Math.Max(0L, targetMs);
            return _timeline.BeginSeek(clamped);
        }

        public void CancelUserSeek(long seekGeneration)
        {
            _timeline.CancelSeek(seekGeneration);
        }

        /// <summary>The asset is prepared, its temp file still exists and a backend has it open.</summary>
        public bool IsLoaded(string assetId)
        {
            lock (_gate)
            {
                return _backend != null
                    && string.Equals(_assetId, assetId, StringComparison.Ordinal)
                    && ((_media?.IsStreaming == true)
                        || (!string.IsNullOrEmpty(_tempPath) && File.Exists(_tempPath)));
            }
        }

        /// <summary>
        /// Cancels any in-flight load/play, disposes the active backend and deletes the temp file in the background.
        /// </summary>
        public void Reset()
        {
            CancellationTokenSource? loadCts;
            CancellationTokenSource? playCts;
            IAudioPreviewBackend? backend;
            string? tempPath;
            bool ownsTempPath;
            lock (_gate)
            {
                Interlocked.Increment(ref _sessionId);
                loadCts = _loadCts;
                playCts = _playCts;
                backend = _backend;
                tempPath = _tempPath;
                ownsTempPath = _ownsTempPath;
                _loadCts = null;
                _playCts = null;
                _backend = null;
                _media = null;
                _tempPath = null;
                _ownsTempPath = false;
                _assetId = null;
            }

            _timeline.Reset(0L);
            TryCancel(loadCts);
            TryCancel(playCts);
            Action? onTeardownCompleted = ownsTempPath && !string.IsNullOrEmpty(tempPath)
                ? () => MediaTempFiles.DeleteInBackground(tempPath, TempDeleteAttempts, TempDeleteRetryDelayMs)
                : null;
            DisposeBackend(backend, onTeardownCompleted);
        }

        /// <summary>
        /// Prepares <paramref name="assetId"/> via <paramref name="prepareSource"/> on the thread pool, writes a unique temp
        /// file and opens it with the first backend that can handle it, falling back down the ordered factory list.
        /// A newer <see cref="LoadAsync"/> or <see cref="Reset"/> cancels this one; stale results are disposed and deleted.
        /// </summary>
        public Task<AudioPreviewResult> LoadAsync(string assetId, Func<CancellationToken, AudioPreviewSource?> prepareSource)
            => LoadAsync(
                assetId,
                prepareSource,
                ExecutionContextToken.Empty,
                readCurrentContext: null,
                externalCancellationToken: default);

        public async Task<AudioPreviewResult> LoadAsync(
            string assetId,
            Func<CancellationToken, AudioPreviewSource?> prepareSource,
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext = null,
            CancellationToken externalCancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(prepareSource);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }

            if (!IsExecutionContextCurrent(executionContext, readCurrentContext, externalCancellationToken))
            {
                return AudioPreviewResult.Cancelled;
            }

            Reset();

            var loadCts = externalCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken)
                : new CancellationTokenSource();
            long session;
            lock (_gate)
            {
                if (_disposed)
                {
                    loadCts.Dispose();
                    throw new ObjectDisposedException(nameof(AudioPlaybackService));
                }

                session = Interlocked.Increment(ref _sessionId);
                _loadCts = loadCts;
                _assetId = assetId;
            }

            var token = loadCts.Token;
            var tempDirectory = _tempDirectory;
            string? orphanTempPath = null;
            string? deferredOrphanTempPath = null;
            int pendingOrphanCleanups = 1;
            void ReleaseOrphanCleanup()
            {
                if (Interlocked.Decrement(ref pendingOrphanCleanups) == 0)
                {
                    var pathToDelete = Volatile.Read(ref deferredOrphanTempPath);
                    if (!string.IsNullOrEmpty(pathToDelete))
                    {
                        MediaTempFiles.DeleteInBackground(pathToDelete, TempDeleteAttempts, TempDeleteRetryDelayMs);
                    }
                }
            }

            IAudioPreviewBackend? candidate = null;
            try
            {
                var prepared = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                    {
                        return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                    }

                    var source = prepareSource(token);
                    if (source == null)
                    {
                        return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                    }

                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                        {
                            if (source.OwnsExistingFilePath && !string.IsNullOrWhiteSpace(source.ExistingFilePath))
                            {
                                MediaTempFiles.TryDeleteNow(source.ExistingFilePath);
                            }
                            return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                        }

                        bool hasExistingFile = !string.IsNullOrWhiteSpace(source.ExistingFilePath) && File.Exists(source.ExistingFilePath);
                        if (source.OpenPcmStream != null && source.PreferStreaming)
                        {
                            lock (_gate)
                            {
                                if (source.OwnsExistingFilePath && hasExistingFile && (_disposed || session != Interlocked.Read(ref _sessionId)))
                                {
                                    MediaTempFiles.TryDeleteNow(source.ExistingFilePath);
                                    return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                                }
                            }

                            return (
                                Media: new AudioPreviewMedia(
                                    hasExistingFile ? source.ExistingFilePath! : string.Empty,
                                    source.Extension,
                                    source.DurationMs,
                                    source.SourceDescription)
                                {
                                    OpenPcmStream = source.OpenPcmStream,
                                    PreferStreaming = true
                                },
                                OwnsTempFile: hasExistingFile && source.OwnsExistingFilePath,
                                FallbackData: source.Data);
                        }

                        if (hasExistingFile)
                        {
                            lock (_gate)
                            {
                                if (source.OwnsExistingFilePath && (_disposed || session != Interlocked.Read(ref _sessionId)))
                                {
                                    MediaTempFiles.TryDeleteNow(source.ExistingFilePath);
                                    return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                                }
                            }
                            return (
                                Media: new AudioPreviewMedia(source.ExistingFilePath!, source.Extension, source.DurationMs, source.SourceDescription)
                                {
                                    OpenPcmStream = source.OpenPcmStream,
                                    PreferStreaming = source.PreferStreaming
                                },
                                OwnsTempFile: source.OwnsExistingFilePath,
                                FallbackData: Array.Empty<byte>());
                        }
                    }
                    catch
                    {
                        if (source.OwnsExistingFilePath && !string.IsNullOrWhiteSpace(source.ExistingFilePath))
                        {
                            MediaTempFiles.TryDeleteNow(source.ExistingFilePath);
                        }
                        throw;
                    }

                    if (source.Data.Length == 0)
                    {
                        return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                    }

                    lock (_gate)
                    {
                        if (_disposed || session != Interlocked.Read(ref _sessionId))
                        {
                            return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                        }
                    }

                    var path = MediaTempFiles.CreateUniquePath(tempDirectory, TempFilePrefix, source.Extension);
                    try
                    {
                        File.WriteAllBytes(path, source.Data);
                    }
                    catch
                    {
                        MediaTempFiles.TryDeleteNow(path);
                        throw;
                    }

                    if (_disposed
                        || token.IsCancellationRequested
                        || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                    {
                        MediaTempFiles.TryDeleteNow(path);
                        token.ThrowIfCancellationRequested();
                        return (Media: (AudioPreviewMedia?)null, OwnsTempFile: false, FallbackData: Array.Empty<byte>());
                    }

                    return (
                        Media: new AudioPreviewMedia(path, source.Extension, source.DurationMs, source.SourceDescription)
                        {
                            OpenPcmStream = source.OpenPcmStream,
                            PreferStreaming = source.PreferStreaming
                        },
                        OwnsTempFile: true,
                        FallbackData: Array.Empty<byte>());
                }, token);

                var media = prepared.Media;
                var ownsTempFile = prepared.OwnsTempFile;
                var fallbackData = prepared.FallbackData;
                var materializedFallback = false;
                orphanTempPath = ownsTempFile ? media?.FilePath : null;
                if (!IsCurrent(session, token) || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                {
                    return AudioPreviewResult.Cancelled;
                }

                if (media == null)
                {
                    return new AudioPreviewResult(AudioPreviewResultStatus.Missing, "AudioClip has no binary data.");
                }

                lock (_gate)
                {
                    if (_disposed
                        || session != Interlocked.Read(ref _sessionId)
                        || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                    {
                        return AudioPreviewResult.Cancelled;
                    }

                    _media = media;
                    _tempPath = string.IsNullOrEmpty(media.FilePath) ? null : media.FilePath;
                    _ownsTempPath = ownsTempFile;
                }

                orphanTempPath = null;

                var failureMessage = media.IsRawFsb
                    ? "Raw FSB audio could not be decoded to PCM WAV for preview."
                    : "No audio preview backend is available for this format.";
                foreach (var factory in _factories)
                {
                    if (!factory.CanHandle(media))
                    {
                        continue;
                    }

                    failureMessage = factory.FailureMessage;
                    try
                    {
                        candidate = factory.Create();
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"Audio preview backend '{factory.Name}' could not be created: {ex.Message}");
                        continue;
                    }

                    if (candidate is not PcmWaveAudioPreviewBackend
                        && media.IsStreaming
                        && string.IsNullOrEmpty(media.FilePath)
                        && !materializedFallback)
                    {
                        materializedFallback = true;
                        var fallbackPath = await Task.Run(
                            () => TryMaterializeFallbackAudioFile(media, fallbackData, tempDirectory, token),
                            token);
                        if (!IsCurrent(session, token) || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                        {
                            if (!string.IsNullOrEmpty(fallbackPath))
                            {
                                MediaTempFiles.TryDeleteNow(fallbackPath);
                            }
                            return AudioPreviewResult.Cancelled;
                        }

                        if (!string.IsNullOrEmpty(fallbackPath))
                        {
                            var fallbackExtension = fallbackData.Length > 0 ? media.Extension : ".wav";
                            var fallbackMedia = new AudioPreviewMedia(
                                fallbackPath,
                                fallbackExtension,
                                media.DurationMs,
                                media.SourceDescription)
                            {
                                OpenPcmStream = media.OpenPcmStream,
                                PreferStreaming = media.PreferStreaming
                            };
                            lock (_gate)
                            {
                                if (_disposed
                                    || session != Interlocked.Read(ref _sessionId)
                                    || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                                {
                                    orphanTempPath = fallbackPath;
                                    return AudioPreviewResult.Cancelled;
                                }

                                media = fallbackMedia;
                                _media = fallbackMedia;
                                _tempPath = fallbackPath;
                                _ownsTempPath = true;
                            }
                        }
                        else
                        {
                            DisposeBackend(candidate);
                            candidate = null;
                            continue;
                        }
                    }

                    bool loaded;
                    try
                    {
                        candidate.SetVolume(Volume);
                        loaded = await candidate.LoadAsync(media, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"Audio preview backend '{factory.Name}' failed to open media: {ex.Message}");
                        loaded = false;
                    }

                    if (!IsCurrent(session, token) || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                    {
                        return AudioPreviewResult.Cancelled;
                    }

                    if (!loaded)
                    {
                        var failedCandidate = candidate;
                        candidate = null;
                        if (failedCandidate is FFmpegAudioPreviewBackend)
                        {
                            Interlocked.Increment(ref pendingOrphanCleanups);
                            DisposeBackend(failedCandidate, ReleaseOrphanCleanup);
                        }
                        else
                        {
                            DisposeBackend(failedCandidate);
                        }
                        continue;
                    }

                    var resolvedDurationMs = media.DurationMs > 0
                        ? media.DurationMs
                        : (candidate.DurationSeconds > 0 ? (long)Math.Round(candidate.DurationSeconds * 1000.0) : 0L);
                    if (resolvedDurationMs > 0 && resolvedDurationMs != media.DurationMs)
                    {
                        media = new AudioPreviewMedia(media.FilePath, media.Extension, resolvedDurationMs, media.SourceDescription)
                        {
                            OpenPcmStream = media.OpenPcmStream,
                            PreferStreaming = media.PreferStreaming
                        };
                    }

                    var adopted = candidate;
                    lock (_gate)
                    {
                        if (_disposed
                            || session != Interlocked.Read(ref _sessionId)
                            || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                        {
                            return AudioPreviewResult.Cancelled;
                        }

                        adopted.EndReached += OnBackendEndReached;
                        _backend = adopted;
                        _media = media;
                    }

                    candidate = null;
                    orphanTempPath = null;
                    adopted.SetVolume(Volume);
                    _timeline.Reset(resolvedDurationMs);
                    _timeline.OnMediaOpened(resolvedDurationMs);
                    return new AudioPreviewResult(AudioPreviewResultStatus.Ready, string.Empty);
                }

                // No backend could open the file; release the temp file immediately so nothing leaks.
                lock (_gate)
                {
                    if (session == Interlocked.Read(ref _sessionId))
                    {
                        orphanTempPath = _ownsTempPath ? _tempPath : null;
                        _tempPath = null;
                        _ownsTempPath = false;
                        _media = null;
                    }
                }

                return new AudioPreviewResult(AudioPreviewResultStatus.Unsupported, failureMessage);
            }
            catch (OperationCanceledException)
            {
                return AudioPreviewResult.Cancelled;
            }
            catch (Exception ex)
            {
                return IsCurrent(session, token)
                    ? new AudioPreviewResult(AudioPreviewResultStatus.Failed, $"Failed to prepare audio preview: {ex.Message}")
                    : AudioPreviewResult.Cancelled;
            }
            finally
            {
                if (orphanTempPath == null)
                {
                    lock (_gate)
                    {
                        if (session == Interlocked.Read(ref _sessionId)
                            && _backend == null
                            && _ownsTempPath
                            && !string.IsNullOrEmpty(_tempPath))
                        {
                            orphanTempPath = _tempPath;
                            _tempPath = null;
                            _ownsTempPath = false;
                            _media = null;
                        }
                    }
                }

                Volatile.Write(ref deferredOrphanTempPath, orphanTempPath);
                var remainingCandidate = candidate;
                candidate = null;
                if (remainingCandidate != null)
                {
                    DisposeBackend(remainingCandidate, ReleaseOrphanCleanup);
                }
                else
                {
                    ReleaseOrphanCleanup();
                }

                lock (_gate)
                {
                    if (ReferenceEquals(_loadCts, loadCts))
                    {
                        _loadCts = null;
                    }
                }

                loadCts.Dispose();
            }
        }

        /// <summary>Rewinds and starts the active backend. Superseded calls report <see cref="AudioPreviewResultStatus.Cancelled"/>.</summary>
        public Task<AudioPreviewResult> PlayFromStartAsync()
            => PlayFromStartAsync(
                ExecutionContextToken.Empty,
                readCurrentContext: null,
                externalCancellationToken: default);

        public async Task<AudioPreviewResult> PlayFromStartAsync(
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext = null,
            CancellationToken externalCancellationToken = default)
        {
            if (!IsExecutionContextCurrent(executionContext, readCurrentContext, externalCancellationToken))
            {
                return AudioPreviewResult.Cancelled;
            }

            IAudioPreviewBackend? backend;
            long session;
            var playCts = externalCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken)
                : new CancellationTokenSource();
            CancellationTokenSource? previous;
            lock (_gate)
            {
                if (_disposed)
                {
                    playCts.Dispose();
                    return AudioPreviewResult.Cancelled;
                }

                backend = _backend;
                session = Interlocked.Read(ref _sessionId);
                previous = _playCts;
                _playCts = backend != null ? playCts : null;
            }

            TryCancel(previous);
            if (backend == null)
            {
                playCts.Dispose();
                return new AudioPreviewResult(AudioPreviewResultStatus.Unsupported, "Audio preview player is unavailable.");
            }

            var token = playCts.Token;
            try
            {
                backend.SetVolume(Volume);
                bool started;
                try
                {
                    started = await backend.PlayFromStartAsync(token);
                }
                catch (OperationCanceledException)
                {
                    return AudioPreviewResult.Cancelled;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Audio preview backend '{backend.BackendName}' failed to start: {ex.Message}");
                    started = false;
                }

                if (token.IsCancellationRequested
                    || !IsCurrentBackend(session, backend)
                    || !IsExecutionContextCurrent(executionContext, readCurrentContext, token))
                {
                    return AudioPreviewResult.Cancelled;
                }

                if (started)
                {
                    _timeline.OnMediaOpened(DurationMs);
                    return new AudioPreviewResult(AudioPreviewResultStatus.Started, string.Empty);
                }

                return new AudioPreviewResult(AudioPreviewResultStatus.Failed, backend.PlaybackFailureMessage);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_playCts, playCts))
                    {
                        _playCts = null;
                    }
                }

                playCts.Dispose();
            }
        }

        public void Pause()
        {
            var backend = ActiveBackend;
            if (backend == null)
            {
                return;
            }

            backend.Pause();
            _timeline.TryCommitReachedSeek(backend.PositionSeconds * 1000.0);
        }

        public void Resume()
        {
            var backend = ActiveBackend;
            if (backend == null)
            {
                return;
            }

            backend.SetVolume(Volume);
            backend.Play();
            _timeline.TryCommitReachedSeek(backend.PositionSeconds * 1000.0);
        }

        public void Stop()
        {
            ActiveBackend?.Stop();
            _timeline.StopClock();
        }

        public void RestartForLoop()
        {
            var backend = ActiveBackend;
            if (backend == null)
            {
                return;
            }

            backend.SetVolume(Volume);
            backend.Restart();
            _timeline.OnMediaOpened(DurationMs);
        }

        /// <summary>Seeks the active backend (clamped to the media duration) through a seek barrier; ignored for non-seekable backends.</summary>
        public void Seek(long positionMs)
        {
            var backend = ActiveBackend;
            var durationMs = DurationMs;
            if (backend == null || !backend.CanSeek || durationMs <= 0)
            {
                return;
            }

            var targetMs = Math.Clamp(positionMs, 0L, durationMs);
            var seekGeneration = _timeline.BeginSeek(targetMs);
            try
            {
                backend.Seek(targetMs / 1000.0);
            }
            finally
            {
                _timeline.MarkSeekBarrierReached(seekGeneration, _nowTickMsProvider());
                _timeline.TryCommitReachedSeek(backend.PositionSeconds * 1000.0);
            }
        }

        /// <summary>Stores the 0..100 volume (applied to future backends too) and forwards it to the active backend.</summary>
        public void SetVolume(int volume)
        {
            var clamped = Math.Clamp(volume, 0, 100);
            Volatile.Write(ref _volume, clamped);
            ActiveBackend?.SetVolume(clamped);
        }

        public AudioPlaybackSnapshot Poll()
        {
            var backend = ActiveBackend;
            if (backend == null)
            {
                return default;
            }

            var durationMs = DurationMs;
            var nowTickMs = _nowTickMsProvider();
            if (backend is PcmWaveAudioPreviewBackend pcmBackend)
            {
                return pcmBackend.PollSnapshot(_timeline, durationMs, nowTickMs);
            }

            if (durationMs > 0L && _timeline.DurationMs != durationMs)
            {
                _timeline.SetDurationMs(durationMs);
            }

            var effectivePosMs = _timeline.ResolvePolledPositionMs(
                backend.PositionSeconds * 1000.0,
                nowTickMs);

            return new AudioPlaybackSnapshot(
                true,
                effectivePosMs,
                durationMs,
                backend.IsPlaying,
                !_timeline.HasPendingSeek && backend.IsEnded);
        }

        private static string? TryMaterializeFallbackAudioFile(
            AudioPreviewMedia media,
            byte[] fallbackData,
            string tempDirectory,
            CancellationToken cancellationToken)
        {
            if (fallbackData.Length > 0)
            {
                var path = MediaTempFiles.CreateUniquePath(tempDirectory, TempFilePrefix, media.Extension);
                try
                {
                    File.WriteAllBytes(path, fallbackData);
                    return path;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Logger.Debug($"Failed to materialize fallback audio file: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    MediaTempFiles.TryDeleteNow(path);
                    return null;
                }
            }

            if (media.OpenPcmStream == null)
            {
                return null;
            }

            using var pcmStream = media.OpenPcmStream();
            if (pcmStream == null)
            {
                return null;
            }

            var wavPath = MediaTempFiles.CreateUniquePath(tempDirectory, TempFilePrefix, ".wav");
            try
            {
                bool hasData;
                using (var fs = new FileStream(wavPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536))
                {
                    pcmStream.WriteToWavStream(fs, loopInfo: null, cancellationToken);
                    hasData = fs.Length > 0;
                }

                if (hasData)
                {
                    return wavPath;
                }

                MediaTempFiles.TryDeleteNow(wavPath);
                return null;
            }
            catch (OperationCanceledException)
            {
                MediaTempFiles.TryDeleteNow(wavPath);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MediaTempFiles.TryDeleteNow(wavPath);
                return null;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            Reset();
        }

        private void OnBackendEndReached(object? sender, EventArgs e)
        {
            _dispatchToUi(() =>
            {
                var backend = ActiveBackend;
                if (backend == null || !ReferenceEquals(sender, backend))
                {
                    return;
                }

                var durationMs = DurationMs;
                if (durationMs > 0)
                {
                    var currentMs = (long)Math.Max(0, backend.PositionSeconds * 1000.0);
                    var toleranceMs = ComputeEndToleranceMs(durationMs);
                    if (currentMs + toleranceMs < durationMs)
                    {
                        _log?.Invoke($"Ignored premature audio end event at {currentMs} ms of {durationMs} ms.");
                        return;
                    }
                }

                PlaybackEnded?.Invoke(this, EventArgs.Empty);
            });
        }

        private bool IsCurrent(long session, CancellationToken token)
        {
            return !_disposed && !token.IsCancellationRequested && session == Interlocked.Read(ref _sessionId);
        }

        private static bool IsExecutionContextCurrent(
            ExecutionContextToken executionContext,
            Func<ExecutionContextToken>? readCurrentContext,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (readCurrentContext == null || executionContext.IsEmpty)
            {
                return true;
            }

            return executionContext.HasTab
                ? ExecutionContextValidator.IsTabCurrent(executionContext, readCurrentContext, cancellationToken)
                : ExecutionContextValidator.IsSessionCurrent(executionContext, readCurrentContext, cancellationToken);
        }

        private bool IsCurrentBackend(long session, IAudioPreviewBackend backend)
        {
            lock (_gate)
            {
                return session == Interlocked.Read(ref _sessionId) && ReferenceEquals(_backend, backend);
            }
        }

        private void DisposeBackend(IAudioPreviewBackend? backend, Action? onTeardownCompleted = null)
        {
            if (backend == null)
            {
                onTeardownCompleted?.Invoke();
                return;
            }

            backend.EndReached -= OnBackendEndReached;
            try
            {
                if (backend is FFmpegAudioPreviewBackend ffmpegBackend)
                {
                    ffmpegBackend.DisposeWithCleanup(onTeardownCompleted);
                }
                else
                {
                    backend.Dispose();
                    onTeardownCompleted?.Invoke();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Audio preview backend '{backend.BackendName}' failed to dispose: {ex.Message}");
                onTeardownCompleted?.Invoke();
            }
        }

        private static void TryCancel(CancellationTokenSource? cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Thread-safe, monotonic Stopwatch-based playback clock backed by <see cref="MediaTimelineTracker"/>
    /// for audio backends whose players do not push per-frame timestamps.
    /// </summary>
    internal sealed class AudioPreviewClock
    {
        private readonly MediaTimelineTracker _tracker;

        public AudioPreviewClock(Func<long>? tickProvider = null, long tickFrequency = 0)
        {
            _tracker = new MediaTimelineTracker(tickProvider, tickFrequency);
        }

        public bool IsRunning => _tracker.IsClockRunning;

        public long DurationMs => _tracker.DurationMs;

        public bool HasPendingSeek => _tracker.HasPendingSeek;

        public long PositionMs => _tracker.GetClockPositionMs();

        public void SetDuration(long durationMs)
        {
            if (durationMs > 0L)
            {
                _tracker.SetDurationMs(durationMs);
            }
            else
            {
                _tracker.Reset(0L);
            }
        }

        public void Reset()
        {
            _tracker.StopClock();
        }

        public void Start(long baseMs = -1)
        {
            if (baseMs >= 0L)
            {
                _tracker.StartClock(baseMs);
            }
            else
            {
                _tracker.ResumeClock();
            }
        }

        public void Pause()
        {
            _tracker.PauseClock();
        }

        public void SetPosition(long positionMs)
        {
            _tracker.SeekClock(positionMs);
        }

        public long BeginSeek(long targetMs) => _tracker.BeginSeek(targetMs);

        public void MarkSeekBarrierReached(long seekGeneration, long nowTickMs) =>
            _tracker.MarkSeekBarrierReached(seekGeneration, nowTickMs);
    }

    /// <summary>
    /// Cross-platform native PCM WAV player (WinMM on Windows, OpenAL/PulseAudio/ALSA on Linux,
    /// CoreAudio/OpenAL on macOS). The underlying player is shared and reused across clips, so loads are
    /// serialised through <c>loadGate</c> to keep a stale load from clobbering a newer one.
    /// Uses <see cref="MediaTimelineTracker"/> for monotonic clamping and seek-barrier stability across restarts.
    /// </summary>
    internal sealed class PcmWaveAudioPreviewBackend : IAudioPreviewBackend
    {
        private sealed class SharedPlayerOwnership
        {
            public long OwnerToken;
        }

        private static readonly ConditionalWeakTable<IPcmAudioPlayer, SharedPlayerOwnership> SharedPlayerOwners = new();
        private static long _nextOwnerToken;

        private readonly IPcmAudioPlayer _player;
        private readonly SemaphoreSlim _loadGate;
        private readonly SharedPlayerOwnership _ownerSlot;
        private readonly long _ownerToken;
        private readonly MediaTimelineTracker _timeline = new();
        private long _durationMs;
        private volatile int _volume = 80;
        private volatile bool _hasStarted;
        private volatile bool _startPending;
        private volatile bool _ownsPlayer;
        private volatile bool _disposed;
        private volatile string? _lastPlaybackFailureMessage;

        public PcmWaveAudioPreviewBackend(IPcmAudioPlayer player, SemaphoreSlim loadGate)
        {
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _loadGate = loadGate ?? throw new ArgumentNullException(nameof(loadGate));
            _ownerSlot = SharedPlayerOwners.GetValue(_player, static _ => new SharedPlayerOwnership());
            _ownerToken = Interlocked.Increment(ref _nextOwnerToken);
        }

        public string BackendName => string.IsNullOrEmpty(_player.BackendName) ? "Native PCM" : _player.BackendName;
        public string PlaybackFailureMessage =>
            !string.IsNullOrWhiteSpace(_lastPlaybackFailureMessage)
                ? _lastPlaybackFailureMessage!
                : "Failed to start PCM wave audio preview playback.";
        public bool CanSeek => true;

        public bool IsPlaying
        {
            get
            {
                var snapshot = GetStateSnapshot();
                if (snapshot.IsPlaying)
                {
                    _startPending = false;
                    return true;
                }

                return _startPending && !snapshot.IsPaused && !snapshot.IsCompleted;
            }
        }

        public bool IsEnded
        {
            get
            {
                if (!_hasStarted || _timeline.HasPendingSeek)
                {
                    return false;
                }

                var snapshot = GetStateSnapshot();
                if (snapshot.IsPaused)
                {
                    return false;
                }

                var isPlaying = ResolveIsPlaying(snapshot);
                if (isPlaying)
                {
                    return false;
                }

                var durationMs = _durationMs > 0 ? _durationMs : snapshot.DurationMs;
                return snapshot.IsCompleted
                    || (durationMs > 0
                        && snapshot.PositionMs > 0
                        && snapshot.PositionMs + AudioPlaybackService.ComputeEndToleranceMs(durationMs) >= durationMs);
            }
        }

        public double PositionSeconds =>
            _timeline.ResolvePolledPositionMs(GetStateSnapshot().PositionMs, Environment.TickCount64) / 1000.0;

        public double DurationSeconds => _durationMs / 1000.0;

        internal AudioPlaybackSnapshot PollSnapshot(MediaTimelineTracker serviceTimeline, long fallbackDurationMs, long nowTickMs)
        {
            var snapshot = GetStateSnapshot();
            var durationMs = fallbackDurationMs > 0
                ? fallbackDurationMs
                : (_durationMs > 0 ? _durationMs : snapshot.DurationMs);
            if (durationMs > 0L && serviceTimeline.DurationMs != durationMs)
            {
                serviceTimeline.SetDurationMs(durationMs);
            }

            var effectivePosMs = _timeline.ResolvePolledPositionMs(snapshot.PositionMs, nowTickMs);
            effectivePosMs = serviceTimeline.ResolvePolledPositionMs(effectivePosMs, nowTickMs);
            var isPlaying = ResolveIsPlaying(snapshot);
            var isEnded = _hasStarted
                && !_timeline.HasPendingSeek
                && !serviceTimeline.HasPendingSeek
                && !snapshot.IsPaused
                && !isPlaying
                && (snapshot.IsCompleted
                    || (durationMs > 0
                        && snapshot.PositionMs > 0
                        && snapshot.PositionMs + AudioPlaybackService.ComputeEndToleranceMs(durationMs) >= durationMs));

            return new AudioPlaybackSnapshot(true, effectivePosMs, durationMs, isPlaying, isEnded);
        }

        private AudioPlaybackStateSnapshot GetStateSnapshot()
        {
            if (_player is IStreamingPcmAudioPlayer streamingPlayer)
            {
                return streamingPlayer.GetStateSnapshot();
            }

            return new AudioPlaybackStateSnapshot(
                _player.IsPlaying,
                _player.IsPaused,
                _player.IsCompleted,
                _player.GetPositionMs(),
                _player.DurationMs);
        }

        private bool ResolveIsPlaying(AudioPlaybackStateSnapshot snapshot)
        {
            if (snapshot.IsPlaying)
            {
                _startPending = false;
                return true;
            }

            return _startPending && !snapshot.IsPaused && !snapshot.IsCompleted;
        }

        public event EventHandler? EndReached
        {
            add { }
            remove { }
        }

        public async Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken)
        {
            var path = media.FilePath;
            var openPcmStream = media.OpenPcmStream;
            var player = _player;
            var gate = _loadGate;
            var loaded = await Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        return false;
                    }

                    if (openPcmStream != null && player is IStreamingPcmAudioPlayer streamingPlayer)
                    {
                        var pcmStream = openPcmStream();
                        if (pcmStream != null)
                        {
                            if (cancellationToken.IsCancellationRequested || _disposed)
                            {
                                pcmStream.Dispose();
                                cancellationToken.ThrowIfCancellationRequested();
                                return false;
                            }

                            var streamLoaded = false;
                            lock (_ownerSlot)
                            {
                                if (_disposed)
                                {
                                    pcmStream.Dispose();
                                    return false;
                                }

                                _ownerSlot.OwnerToken = _ownerToken;
                                _ownsPlayer = true;
                                try
                                {
                                    streamLoaded = streamingPlayer.LoadStream(pcmStream);
                                }
                                catch
                                {
                                    if (_ownerSlot.OwnerToken == _ownerToken)
                                    {
                                        _ownerSlot.OwnerToken = 0;
                                    }
                                    _ownsPlayer = false;
                                    DisposeStreamQuietly(pcmStream);
                                    throw;
                                }

                                if (!streamLoaded)
                                {
                                    if (_ownerSlot.OwnerToken == _ownerToken)
                                    {
                                        _ownerSlot.OwnerToken = 0;
                                    }
                                    _ownsPlayer = false;
                                }
                            }

                            if (streamLoaded)
                            {
                                return true;
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    {
                        return false;
                    }

                    lock (_ownerSlot)
                    {
                        if (_disposed)
                        {
                            return false;
                        }

                        _ownerSlot.OwnerToken = _ownerToken;
                        _ownsPlayer = true;
                        var fileLoaded = false;
                        try
                        {
                            fileLoaded = player.Load(path);
                        }
                        catch
                        {
                            if (_ownerSlot.OwnerToken == _ownerToken)
                            {
                                _ownerSlot.OwnerToken = 0;
                            }
                            _ownsPlayer = false;
                            throw;
                        }

                        if (!fileLoaded)
                        {
                            if (_ownerSlot.OwnerToken == _ownerToken)
                            {
                                _ownerSlot.OwnerToken = 0;
                            }
                            _ownsPlayer = false;
                        }

                        return fileLoaded;
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken);

            if (!loaded)
            {
                return false;
            }

            _durationMs = media.DurationMs > 0 ? media.DurationMs : _player.DurationMs;
            _timeline.Reset(_durationMs);
            _timeline.OnMediaOpened(_durationMs);
            _hasStarted = false;
            _startPending = false;
            _player.SetVolume(_volume);
            return true;
        }

        public Task<bool> PlayFromStartAsync(CancellationToken cancellationToken)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(false);
            }

            if (_player is IStreamingPcmAudioPlayer streamingPlayer)
            {
                return Task.Run(() =>
                {
                    if (_disposed || cancellationToken.IsCancellationRequested)
                    {
                        return false;
                    }

                    _lastPlaybackFailureMessage = null;
                    _player.SetVolume(_volume);
                    _timeline.OnMediaOpened(_durationMs);
                    _startPending = true;
                    _hasStarted = true;
                    if (streamingPlayer.TryPlay(0, out var startError))
                    {
                        return true;
                    }

                    _hasStarted = false;
                    _startPending = false;
                    _lastPlaybackFailureMessage = startError;
                    return false;
                }, cancellationToken);
            }

            Restart();
            return Task.FromResult(true);
        }

        public void Play()
        {
            _hasStarted = true;
            _player.SetVolume(_volume);
            _player.Resume();
            _timeline.TryCommitReachedSeek(_player.GetPositionMs());
        }

        public void Pause()
        {
            _startPending = false;
            _player.Pause();
            _timeline.TryCommitReachedSeek(_player.GetPositionMs());
        }

        public void Stop()
        {
            _hasStarted = false;
            _startPending = false;
            _player.Stop();
            _timeline.StopClock();
        }

        public void Restart()
        {
            _hasStarted = true;
            _player.SetVolume(_volume);
            _timeline.OnMediaOpened(_durationMs);
            _player.Play(0);
            _startPending = true;
        }

        public void Seek(double seconds)
        {
            var rawMs = double.IsFinite(seconds) && seconds > 0.0 ? (long)Math.Round(seconds * 1000.0) : 0L;
            var targetMs = _durationMs > 0L ? Math.Clamp(rawMs, 0L, _durationMs) : Math.Max(0L, rawMs);
            var snapshot = GetStateSnapshot();
            var wasPlaying = snapshot.IsPlaying || _startPending;

            var seekGen = _timeline.BeginSeek(targetMs);
            try
            {
                if (wasPlaying)
                {
                    _startPending = true;
                }

                _player.Seek(targetMs);
            }
            finally
            {
                _timeline.MarkSeekBarrierReached(seekGen, Environment.TickCount64);
                _timeline.TryCommitReachedSeek(_player.GetPositionMs());
            }
        }

        public void SetVolume(int volume)
        {
            _volume = Math.Clamp(volume, 0, 100);
            _player.SetVolume(_volume);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hasStarted = false;
            _startPending = false;
            _timeline.Reset(0L);
            try
            {
                lock (_ownerSlot)
                {
                    if (!_ownsPlayer || _ownerSlot.OwnerToken != _ownerToken)
                    {
                        _ownsPlayer = false;
                        return;
                    }

                    _ownerSlot.OwnerToken = 0;
                    _ownsPlayer = false;
                    if (_player is IStreamingPcmAudioPlayer streamingPlayer)
                    {
                        streamingPlayer.ReleaseMedia();
                    }
                    else
                    {
                        _player.Stop();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Audio player stop faulted: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private static void DisposeStreamQuietly(IAudioPcmStream pcmStream)
        {
            try
            {
                pcmStream.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Debug($"Failed to dispose audio PCM stream: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    /// <summary>
    /// FFmpeg streaming player (WinMM / OpenAL audio sinks). Opens happen on the thread pool; players are torn down on
    /// the thread pool (and deferred until an in-flight <c>Open</c> finishes) so clip switching never blocks or races.
    /// Uses <see cref="MediaTimelineTracker"/> via <see cref="AudioPreviewClock"/>, disables FFmpeg disk logging,
    /// and guards seeks with <see cref="VideoPreviewService.SafeSeekPlayer"/>.
    /// </summary>
    internal sealed class FFmpegAudioPreviewBackend : IAudioPreviewBackend
    {
        private sealed class PlayerHandle
        {
            // 0 = opening, 1 = open, 2 = release requested / disposed
            public int State;
            public int ReleaseClaimed;
            public readonly FFmpegMediaPlayer Player;
            private Action? _onCleanup;

            public PlayerHandle(FFmpegMediaPlayer player)
            {
                Player = player;
            }

            public void AttachCleanup(Action onCleanup)
            {
                Volatile.Write(ref _onCleanup, onCleanup);
            }

            public void CompleteCleanup()
            {
                Interlocked.Exchange(ref _onCleanup, null)?.Invoke();
            }
        }

        private readonly Func<FFmpegMediaPlayer?> _createPlayer;
        private readonly AudioPreviewClock _clock = new();
        private readonly object _cleanupGate = new();
        private readonly object _syncLock = new();
        private volatile PlayerHandle? _handle;
        private string? _path;
        private long _durationMs;
        private volatile int _volume = 80;
        private int _pendingReleases;
        private Action? _finalCleanup;
        private volatile bool _hasStarted;
        private volatile bool _startPending;
        private volatile bool _isPaused;
        private double _seekBaseMs;
        private double _audioOriginSeconds;
        private bool _hasAudioOrigin;
        private volatile bool _disposed;

        public FFmpegAudioPreviewBackend(Func<FFmpegMediaPlayer?> createPlayer)
        {
            _createPlayer = createPlayer;
        }

        public string BackendName => "FFmpeg";
        public string PlaybackFailureMessage => "Audio preview could not reopen this AudioClip.";
        public bool CanSeek => true;

        public bool IsPlaying
        {
            get
            {
                var player = _handle?.Player;
                if (player == null || _isPaused)
                {
                    return false;
                }

                if (player.IsPlaying)
                {
                    _startPending = false;
                    return true;
                }

                return _clock.IsRunning || _startPending;
            }
        }

        public bool IsEnded
        {
            get
            {
                if (_isPaused || !_hasStarted || _clock.HasPendingSeek)
                {
                    return false;
                }

                var player = _handle?.Player;
                if (player == null)
                {
                    return false;
                }

                if (player.IsPlaying)
                {
                    _startPending = false;
                    return false;
                }

                var durationMs = Interlocked.Read(ref _durationMs);
                var positionMs = GetCurrentPositionMs();
                if (_startPending && positionMs <= 0)
                {
                    return false;
                }

                return durationMs > 0
                    && positionMs > 0
                    && positionMs + AudioPlaybackService.ComputeEndToleranceMs(durationMs) >= durationMs;
            }
        }

        public double PositionSeconds => GetCurrentPositionMs() / 1000.0;

        public double DurationSeconds => Interlocked.Read(ref _durationMs) / 1000.0;

        public event EventHandler? EndReached;

        public Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken)
        {
            _path = media.FilePath;
            Interlocked.Exchange(ref _durationMs, media.DurationMs);
            _clock.SetDuration(media.DurationMs);
            lock (_syncLock)
            {
                _hasStarted = false;
                _startPending = false;
                _isPaused = false;
                _seekBaseMs = 0.0;
                _audioOriginSeconds = 0.0;
                _hasAudioOrigin = false;
            }
            return OpenNewPlayerAsync(cancellationToken);
        }

        public async Task<bool> PlayFromStartAsync(CancellationToken cancellationToken)
        {
            if (!await OpenNewPlayerAsync(cancellationToken))
            {
                return false;
            }

            var player = _handle?.Player;
            if (player == null || _disposed || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            lock (_syncLock)
            {
                _hasStarted = true;
                _startPending = true;
                _isPaused = false;
                _seekBaseMs = 0.0;
                _audioOriginSeconds = 0.0;
                _hasAudioOrigin = true;
            }
            _clock.Start(0);
            player.Play();
            return true;
        }

        public void Play()
        {
            var player = _handle?.Player;
            if (player == null)
            {
                return;
            }

            var hasAudioTime = TryGetAudioPlaybackSeconds(player, out var resumeAudioSeconds);
            lock (_syncLock)
            {
                _hasStarted = true;
                _isPaused = false;
                _audioOriginSeconds = hasAudioTime ? resumeAudioSeconds : 0.0;
                _hasAudioOrigin = hasAudioTime;
            }
            TrySetVolume(player, _volume);
            _clock.Start();
            player.Play();
        }

        public void Pause()
        {
            var player = _handle?.Player;
            if (player == null)
            {
                return;
            }

            var syncedMs = GetCurrentPositionMs();
            var hasAudioTime = TryGetAudioPlaybackSeconds(player, out var pauseAudioSeconds);
            lock (_syncLock)
            {
                _isPaused = true;
                _seekBaseMs = syncedMs;
                _audioOriginSeconds = hasAudioTime ? pauseAudioSeconds : 0.0;
                _hasAudioOrigin = hasAudioTime;
            }
            player.Pause();
            _clock.SetPosition(syncedMs);
            _clock.Pause();
        }

        public void Stop()
        {
            lock (_syncLock)
            {
                _hasStarted = false;
                _isPaused = false;
                _seekBaseMs = 0.0;
                _audioOriginSeconds = 0.0;
                _hasAudioOrigin = false;
            }
            VideoPreviewService.SafeStopPlayer(_handle?.Player);
            _clock.Reset();
        }

        public void Restart()
        {
            var player = _handle?.Player;
            if (player == null)
            {
                return;
            }

            VideoPreviewService.SafeStopPlayer(player);
            try
            {
                VideoPreviewService.SafeSeekPlayer(player, 0f);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Audio player seek-to-start faulted: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            TrySetVolume(player, _volume);
            lock (_syncLock)
            {
                _hasStarted = true;
                _isPaused = false;
                _seekBaseMs = 0.0;
                _audioOriginSeconds = 0.0;
                _hasAudioOrigin = true;
            }
            _clock.Start(0);
            player.Play();
        }

        public void Seek(double seconds)
        {
            var player = _handle?.Player;
            var durationMs = Interlocked.Read(ref _durationMs);
            if (player == null || durationMs <= 0)
            {
                return;
            }

            var rawMs = double.IsFinite(seconds) && seconds > 0.0 ? seconds * 1000.0 : 0.0;
            var clampedMs = Math.Clamp(rawMs, 0.0, durationMs);
            var positionMs = (long)Math.Round(clampedMs);
            var seekRatio = Math.Clamp(clampedMs / durationMs, 0.0, 1.0);
            var seekGen = _clock.BeginSeek(positionMs);
            try
            {
                lock (_syncLock)
                {
                    _seekBaseMs = clampedMs;
                }
                _clock.SetPosition(positionMs);
                VideoPreviewService.SafeSeekPlayer(player, (float)seekRatio);
                var hasOrigin = TryGetAudioPlaybackSeconds(player, out var originSec);
                lock (_syncLock)
                {
                    _audioOriginSeconds = hasOrigin ? originSec : 0.0;
                    _hasAudioOrigin = hasOrigin;
                }
            }
            finally
            {
                _clock.MarkSeekBarrierReached(seekGen, Environment.TickCount64);
            }
        }

        private long GetCurrentPositionMs()
        {
            if (_isPaused || !_hasStarted || _clock.HasPendingSeek)
            {
                return _clock.PositionMs;
            }

            var player = _handle?.Player;
            var durationMs = Interlocked.Read(ref _durationMs);
            if (player != null && TryGetAudioPlaybackSeconds(player, out var audioSeconds) && audioSeconds > 0.0)
            {
                double seekBaseMs;
                double elapsedMs;
                lock (_syncLock)
                {
                    if (!_hasAudioOrigin || audioSeconds < _audioOriginSeconds)
                    {
                        _audioOriginSeconds = 0.0;
                        _hasAudioOrigin = true;
                    }

                    seekBaseMs = _seekBaseMs;
                    elapsedMs = (audioSeconds - _audioOriginSeconds) * 1000.0;
                }

                if (double.IsFinite(elapsedMs) && elapsedMs >= 0.0)
                {
                    var syncedMs = seekBaseMs + elapsedMs;
                    var rounded = (long)Math.Round(durationMs > 0 ? Math.Clamp(syncedMs, 0.0, durationMs) : Math.Max(0.0, syncedMs));
                    return rounded;
                }
            }

            return _clock.PositionMs;
        }

        private static bool TryGetAudioPlaybackSeconds(FFmpegMediaPlayer player, out double seconds)
        {
            seconds = 0.0;
            var audioPlayer = player.AudioPlayer;
            if (audioPlayer == null)
            {
                return false;
            }

            try
            {
                var value = audioPlayer.GetPlaybackTime();
                if (double.IsFinite(value) && value >= 0.0)
                {
                    seconds = value;
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Debug($"Audio player playback time query failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return false;
        }

        public void SetVolume(int volume)
        {
            _volume = Math.Clamp(volume, 0, 100);
            var player = _handle?.Player;
            if (player != null)
            {
                TrySetVolume(player, _volume);
            }
        }

        public void Dispose()
        {
            DisposeWithCleanup(onTeardownCompleted: null);
        }

        internal void DisposeWithCleanup(Action? onTeardownCompleted)
        {
            lock (_cleanupGate)
            {
                if (onTeardownCompleted != null)
                {
                    _finalCleanup += onTeardownCompleted;
                }

                if (!_disposed)
                {
                    _disposed = true;
                    _hasStarted = false;
                    _clock.Reset();
                }
            }

            var handle = Interlocked.Exchange(ref _handle, null);
            ReleaseHandle(handle);

            Action? immediateCallback = null;
            lock (_cleanupGate)
            {
                if (_pendingReleases == 0 && _finalCleanup != null)
                {
                    immediateCallback = _finalCleanup;
                    _finalCleanup = null;
                }
            }

            immediateCallback?.Invoke();
        }

        private async Task<bool> OpenNewPlayerAsync(CancellationToken cancellationToken)
        {
            var path = _path;
            if (_disposed || string.IsNullOrEmpty(path))
            {
                return false;
            }

            var previous = Interlocked.Exchange(ref _handle, null);
            ReleaseHandle(previous);
            _clock.Reset();
            _hasStarted = false;

            var player = _createPlayer();
            if (player == null)
            {
                return false;
            }

            VideoPreviewService.DisablePlayerDiskLogger(player);

            var handle = new PlayerHandle(player);
            player.EndReached += OnPlayerEndReached;
            _handle = handle;
            if (_disposed)
            {
                Interlocked.CompareExchange(ref _handle, null, handle);
                if (Interlocked.CompareExchange(ref handle.State, 1, 0) == 0)
                {
                    ReleaseHandle(handle);
                }
                else
                {
                    player.EndReached -= OnPlayerEndReached;
                    _ = DisposePlayerInBackground(player, handle.CompleteCleanup);
                }

                return false;
            }

            var volume = _volume;
            var opened = await Task.Run(() =>
            {
                var ok = false;
                try
                {
                    if (Volatile.Read(ref handle.State) == 0 && !cancellationToken.IsCancellationRequested)
                    {
                        TrySetVolume(player, volume);
                        ok = player.Open(path) && player.AudioPlayer != null;
                    }
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref handle.State) == 0 && !cancellationToken.IsCancellationRequested)
                    {
                        Logger.Debug($"FFmpeg audio backend failed to open '{path}': {ex.Message}");
                    }
                    ok = false;
                }

                // Transition 0 -> 1 if not cancelled/released; if ReleaseHandle already set State=2, dispose now safely.
                if (Interlocked.CompareExchange(ref handle.State, 1, 0) != 0)
                {
                    player.EndReached -= OnPlayerEndReached;
                    try
                    {
                        DisposePlayerQuietly(player);
                    }
                    finally
                    {
                        handle.CompleteCleanup();
                    }
                    return false;
                }

                return ok;
            }, CancellationToken.None);

            if (!opened || _disposed || cancellationToken.IsCancellationRequested || !ReferenceEquals(_handle, handle))
            {
                Interlocked.CompareExchange(ref _handle, null, handle);
                ReleaseHandle(handle);
                return false;
            }

            if (_durationMs <= 0 && player.Length > 0)
            {
                _durationMs = player.Length;
                _clock.SetDuration(_durationMs);
            }

            return true;
        }

        private void OnPlayerEndReached(object? sender, EventArgs e)
        {
            if (!_disposed && ReferenceEquals(sender, _handle?.Player))
            {
                EndReached?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ReleaseHandle(PlayerHandle? handle)
        {
            if (handle == null || Interlocked.Exchange(ref handle.ReleaseClaimed, 1) != 0)
            {
                return;
            }

            handle.Player.EndReached -= OnPlayerEndReached;
            lock (_cleanupGate)
            {
                _pendingReleases++;
            }

            handle.AttachCleanup(OnSingleHandleReleased);
            var previousState = Interlocked.Exchange(ref handle.State, 2);
            if (previousState == 1)
            {
                _ = DisposePlayerInBackground(handle.Player, handle.CompleteCleanup);
            }
            else if (previousState == 2)
            {
                handle.CompleteCleanup();
            }
        }

        private void OnSingleHandleReleased()
        {
            Action? callback = null;
            lock (_cleanupGate)
            {
                _pendingReleases--;
                if (_disposed && _pendingReleases == 0 && _finalCleanup != null)
                {
                    callback = _finalCleanup;
                    _finalCleanup = null;
                }
            }

            callback?.Invoke();
        }

        internal static void DisposePlayerInBackground(FFmpegMediaPlayer? player)
        {
            _ = DisposePlayerInBackground(player, onCompleted: null);
        }

        internal static Task DisposePlayerInBackground(FFmpegMediaPlayer? player, Action? onCompleted)
        {
            if (player == null)
            {
                onCompleted?.Invoke();
                return Task.CompletedTask;
            }

            return Controls.VideoPlayerControl.SharedTeardownQueue.EnqueueTeardownAsync(
                () => DisposePlayerQuietly(player),
                onCompleted);
        }

        private static void DisposePlayerQuietly(FFmpegMediaPlayer player)
        {
            VideoPreviewService.SafeDisposePlayer(player);
        }

        private static void TrySetVolume(FFmpegMediaPlayer player, int volume)
        {
            try
            {
                player.Volume = volume;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to apply audio player volume: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    /// <summary>
    /// Linux system player process (bundled ffplay, pw-play, paplay or aplay). Pause/resume use SIGSTOP/SIGCONT;
    /// position comes from a monotonic playback clock; seeking is not supported.
    /// </summary>
    internal sealed class ProcessAudioPreviewBackend : IAudioPreviewBackend
    {
        private readonly AudioPreviewClock _clock = new();
        private readonly Action<string>? _log;
        private Process? _process;
        private IDisposable? _processRegistryLease;
        private bool _isPaused;
        private string? _path;
        private long _durationMs;
        private bool _disposed;

        public ProcessAudioPreviewBackend(Action<string>? log = null)
        {
            _log = log;
        }

        public string BackendName => "System audio player";
        public string PlaybackFailureMessage => "Linux audio preview could not start a bundled or system audio player.";
        public bool CanSeek => false;
        public bool IsPlaying => _clock.IsRunning && !_isPaused && _process != null && !HasExited(_process);
        public bool IsEnded => _process != null && HasExited(_process);
        public double PositionSeconds => _clock.PositionMs / 1000.0;
        public double DurationSeconds => _durationMs / 1000.0;

        public event EventHandler? EndReached
        {
            add { }
            remove { }
        }

        public Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _path = media.FilePath;
            _durationMs = media.DurationMs;
            _clock.SetDuration(_durationMs);
            return Task.FromResult(File.Exists(media.FilePath));
        }

        public Task<bool> PlayFromStartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!StartProcess())
            {
                return Task.FromResult(false);
            }

            _clock.Start(0);
            return Task.FromResult(true);
        }

        public void Play()
        {
            if (_process == null || HasExited(_process))
            {
                return;
            }

            if (_isPaused && SendSignal(_process, "CONT"))
            {
                _isPaused = false;
            }

            _clock.Start();
        }

        public void Pause()
        {
            if (_process == null || HasExited(_process) || _isPaused)
            {
                return;
            }

            if (SendSignal(_process, "STOP"))
            {
                _isPaused = true;
            }

            _clock.Pause();
        }

        public void Stop()
        {
            KillProcess();
            _clock.Reset();
        }

        public void Restart()
        {
            if (StartProcess())
            {
                _clock.Start(0);
            }
            else
            {
                _clock.Reset();
            }
        }

        public void Seek(double seconds)
        {
        }

        public void SetVolume(int volume)
        {
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            KillProcess();
            _path = null;
            _durationMs = 0;
            _clock.Reset();
        }

        internal static string? FindPlayerCommand()
        {
            var baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "x64", "ffmpeg", "ffplay"),
                Path.Combine(baseDir, "ffmpeg", "ffplay"),
                Path.Combine(baseDir, "ffplay"),
                "/usr/bin/pw-play",
                "/usr/bin/paplay",
                "/usr/bin/aplay",
                "/bin/aplay"
            };
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private bool StartProcess()
        {
            KillProcess();
            var path = _path;
            if (_disposed || string.IsNullOrEmpty(path))
            {
                return false;
            }

            try
            {
                var playerCmd = FindPlayerCommand();
                if (playerCmd == null)
                {
                    Logger.Warning("No system audio player (pw-play, paplay, aplay) found on Linux.");
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = playerCmd,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };

                var isFfplay = string.Equals(Path.GetFileName(playerCmd), "ffplay", StringComparison.OrdinalIgnoreCase);
                if (isFfplay)
                {
                    startInfo.ArgumentList.Add("-nodisp");
                    startInfo.ArgumentList.Add("-autoexit");
                    startInfo.ArgumentList.Add("-loglevel");
                    startInfo.ArgumentList.Add("error");
                }

                startInfo.ArgumentList.Add(path);

                if (isFfplay)
                {
                    var ffmpegDir = Path.GetDirectoryName(playerCmd);
                    if (!string.IsNullOrEmpty(ffmpegDir))
                    {
                        var existing = startInfo.Environment.TryGetValue("LD_LIBRARY_PATH", out var value) ? value : null;
                        startInfo.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existing)
                            ? ffmpegDir
                            : ffmpegDir + Path.PathSeparator + existing;
                    }
                }

                _process = Process.Start(startInfo);
                if (_process != null)
                {
                    _processRegistryLease = ManagedChildProcessRegistry.Register(_process);
                }
                _isPaused = false;
                return _process != null;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Linux fallback audio play failed: {ex.Message}");
                Logger.Error($"Linux fallback audio play failed: {ex.Message}");
                return false;
            }
        }

        private void KillProcess()
        {
            var process = _process;
            _process = null;
            var registryLease = Interlocked.Exchange(ref _processRegistryLease, null);
            _isPaused = false;
            if (process == null)
            {
                registryLease?.Dispose();
                return;
            }

            try
            {
                if (!HasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(500);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to stop audio helper process: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            try
            {
                process.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to dispose audio helper process: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            finally
            {
                registryLease?.Dispose();
            }
        }

        private static bool HasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch
            {
                return true;
            }
        }

        private static bool SendSignal(Process process, string signal)
        {
            try
            {
                if (HasExited(process))
                {
                    return false;
                }

                using var kill = Process.Start(new ProcessStartInfo
                {
                    FileName = "kill",
                    Arguments = $"-{signal} {process.Id}",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                if (kill == null)
                {
                    return false;
                }

                if (!kill.WaitForExit(500))
                {
                    try
                    {
                        kill.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }

                    return false;
                }

                return kill.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
