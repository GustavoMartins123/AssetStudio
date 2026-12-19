#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Video
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VideoTrackKind
    {
        Unknown = 0,
        Video = 1,
        Audio = 2,
        Subtitle = 3,
        Alpha = 4
    }

    public sealed class VideoTrackDescriptor
    {
        public string TrackId { get; init; } = string.Empty;
        public VideoTrackKind Kind { get; init; } = VideoTrackKind.Unknown;
        public string Codec { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int ChannelNumber { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public double FrameRate { get; init; }
        public double DurationSeconds { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public long BitRate { get; init; }
        public string? Language { get; init; }
        public long TotalFrames { get; init; }
        public long PayloadSizeBytes { get; init; }
        public int ChunkCount { get; init; }
        public bool IsEncrypted { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
    }

    public sealed class VideoContainerMetadata
    {
        public string FormatId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string FilePath { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsEncrypted { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public IReadOnlyList<VideoTrackDescriptor> Tracks { get; init; } = Array.Empty<VideoTrackDescriptor>();
        public IReadOnlyList<ExternalEventDescriptor> Events { get; init; } = Array.Empty<ExternalEventDescriptor>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class VideoStreamExtractionOptions
    {
        public ExternalResourceLimits? Limits { get; init; }
        public bool OverwriteExisting { get; init; }
        public IReadOnlyCollection<string>? TrackIds { get; init; }
        public bool WriteMetadataSidecar { get; init; } = true;
        public bool DecodeAudioToWav { get; init; } = false;
        public ulong? DecryptionKey { get; init; }
        public ushort? DecryptionSubkey { get; init; }
        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; init; }
    }

    public sealed class VideoExtractedTrackEntry
    {
        public string TrackId { get; init; } = string.Empty;
        public VideoTrackKind Kind { get; init; } = VideoTrackKind.Unknown;
        public string Codec { get; init; } = string.Empty;
        public bool Extracted { get; init; }
        public string? OutputPath { get; init; }
        public long OutputSizeBytes { get; init; }
        public string? DecodedAudioOutputPath { get; init; }
        public long DecodedAudioSizeBytes { get; init; }
        public int ChunkCount { get; init; }
        public string? SkippedReason { get; init; }
    }

    public sealed class VideoStreamExtractionResult
    {
        public bool Success { get; init; }
        public string OutputDirectory { get; init; } = string.Empty;
        public string? MetadataSidecarPath { get; init; }
        public IReadOnlyList<VideoExtractedTrackEntry> Tracks { get; init; } = Array.Empty<VideoExtractedTrackEntry>();
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string? ErrorMessage { get; init; }
    }

    /// <summary>
    /// Extracts raw elementary streams from supported video containers without decoding frames
    /// and without bypassing encryption or content protection.
    /// </summary>
    public interface IExternalVideoStreamExtractor
    {
        bool CanExtractFormat(string formatId);

        VideoStreamExtractionResult ExtractStreams(
            Stream sourceStream,
            string sourceFileName,
            string outputDirectory,
            VideoStreamExtractionOptions? options = null,
            CancellationToken cancellationToken = default);

        VideoStreamExtractionResult ExtractStreams(
            string inputFilePath,
            string outputDirectory,
            VideoStreamExtractionOptions? options = null,
            CancellationToken cancellationToken = default);
    }

    public sealed record VideoDecodeCapability(
        string Codec,
        bool CanDecode,
        bool UsesNativeCode,
        string Reason);

    public sealed class VideoDecodeOptions
    {
        public ExternalResourceLimits? Limits { get; init; }
        public double? MaxDurationSeconds { get; init; }
    }

    public sealed class VideoDecodeResult
    {
        public bool Success { get; init; }
        public string TrackId { get; init; } = string.Empty;
        public string Codec { get; init; } = string.Empty;
        public bool IsProtectedOrEncrypted { get; init; }
        public bool NoManagedDecoderAvailable { get; init; }
        public string? ErrorMessage { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    /// <summary>
    /// Video frame decoding/conversion contract, intentionally separated from container inspection
    /// and elementary stream extraction so missing managed video decoders are reported explicitly.
    /// </summary>
    public interface IExternalVideoDecoder
    {
        VideoDecodeCapability GetDecodeCapability(string codec, bool isEncrypted = false);

        VideoDecodeResult DecodeTrack(
            ExternalDiscoveryInput input,
            VideoTrackDescriptor track,
            VideoDecodeOptions? options = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Honest pure-managed fallback decoder that explicitly reports that no managed video codec
    /// decoder is bundled and never attempts to decrypt protected streams.
    /// </summary>
    public sealed class NoManagedVideoDecoder : IExternalVideoDecoder
    {
        public static NoManagedVideoDecoder Instance { get; } = new();

        public VideoDecodeCapability GetDecodeCapability(string codec, bool isEncrypted = false)
        {
            string normalizedCodec = string.IsNullOrWhiteSpace(codec) ? "unknown" : codec.Trim();
            if (isEncrypted)
            {
                return new VideoDecodeCapability(
                    Codec: normalizedCodec,
                    CanDecode: false,
                    UsesNativeCode: false,
                    Reason: $"Video track codec '{normalizedCodec}' is encrypted or obfuscated; content protection is respected and decoding is not attempted.");
            }

            return new VideoDecodeCapability(
                Codec: normalizedCodec,
                CanDecode: false,
                UsesNativeCode: false,
                Reason: $"No pure-managed video decoder is available for codec '{normalizedCodec}'; container metadata inspection and elementary stream extraction are supported instead.");
        }

        public VideoDecodeResult DecodeTrack(
            ExternalDiscoveryInput input,
            VideoTrackDescriptor track,
            VideoDecodeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(track);
            cancellationToken.ThrowIfCancellationRequested();

            bool isProtected = track.IsEncrypted || track.ProtectionStatus != ExternalProtectionStatus.None;
            var capability = GetDecodeCapability(track.Codec, isProtected);

            string diagCode = isProtected ? "VID_DECODE_PROTECTED" : "VID_DECODE_NO_MANAGED_DECODER";
            ExternalDiagnosticSeverity severity = isProtected
                ? ExternalDiagnosticSeverity.Warning
                : ExternalDiagnosticSeverity.Loss;

            return new VideoDecodeResult
            {
                Success = false,
                TrackId = track.TrackId,
                Codec = track.Codec,
                IsProtectedOrEncrypted = isProtected,
                NoManagedDecoderAvailable = !isProtected,
                ErrorMessage = capability.Reason,
                Diagnostics = new[]
                {
                    new ExternalDiagnostic(diagCode, severity, capability.Reason, track.TrackId)
                }
            };
        }
    }
}
