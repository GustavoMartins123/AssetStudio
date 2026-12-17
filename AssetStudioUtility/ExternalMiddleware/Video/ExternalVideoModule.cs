#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Video
{
    public sealed class ExternalVideoModule : IExternalMiddlewareModule
    {
        public const string DefaultModuleId = "external-video";
        public const string CriUsmFormatId = "criware.usm";
        public const string IsoBmffMp4FormatId = "video.mp4";
        public const string IsoBmffMovFormatId = "video.mov";
        public const string WebmFormatId = "video.webm";
        public const string MatroskaFormatId = "video.mkv";
        public const string OggVideoFormatId = "video.ogv";

        public ExternalVideoModule()
        {
            Detector = new ExternalVideoResourceDetector();
            ContainerReader = new ExternalVideoContainerReader();
            Exporter = new ExternalVideoMetadataExporter();
            StreamExtractor = new CriUsmVideoStreamExtractor();
            VideoDecoder = NoManagedVideoDecoder.Instance;
        }

        public string ModuleId => DefaultModuleId;

        public string DisplayName => "External Video Containers (CRIWARE USM / MP4 / WebM / MKV / OGV)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "External Video Containers (CRIWARE USM / MP4 / WebM / MKV / OGV)",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed CRIWARE Sofdec (.usm/CRID) container parser and elementary stream demuxer, plus ISO BMFF (.mp4/.m4v/.mov), EBML/Matroska (.webm/.mkv), and Ogg Video (.ogv) metadata inspectors. Zero native, GPL, or proprietary SDK dependencies; no managed video frame decoder is bundled and encrypted streams are never decrypted.",
            UsesNativeCode: false);

        public ExternalModuleCapability Capabilities =>
            ExternalModuleCapability.Detection
            | ExternalModuleCapability.ContainerInspection
            | ExternalModuleCapability.MetadataExport;

        public IExternalResourceDetector Detector { get; }
        public IExternalContainerReader ContainerReader { get; }
        public IExternalAudioDecoder? AudioDecoder => null;
        public IExternalResourcePreviewer? Previewer => null;
        public IExternalResourceExporter Exporter { get; }

        public IExternalVideoStreamExtractor StreamExtractor { get; }
        public IExternalVideoDecoder VideoDecoder { get; }

        public static bool SupportsUsmAudioPreview(ExternalResourceDescriptor resource, ExternalStreamDescriptor stream)
        {
            if (resource == null || stream == null)
            {
                return false;
            }

            if (!string.Equals(resource.FormatId, CriUsmFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!stream.Metadata.TryGetValue("trackKind", out string? trackKind)
                || !string.Equals(trackKind, nameof(VideoTrackKind.Audio), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return stream.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase);
        }

        public ExternalPreviewResult CreateUsmAudioPreview(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor? stream = null,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            return CriUsmParser.CreateAudioPreview(input.FilePath, stream?.Id, options, cancellationToken);
        }
    }

    internal sealed class ExternalVideoResourceDetector : IExternalResourceDetector
    {
        private static readonly string[] Extensions = { ".usm", ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".ogv" };

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            string ext = string.IsNullOrEmpty(input.Extension)
                ? ExternalDiscoveryInput.NormalizeExtension(input.FilePath)
                : ExternalDiscoveryInput.NormalizeExtension(input.Extension);
            ReadOnlySpan<byte> header = input.HeaderSignatureBytes.Span;

            // 1. CRIWARE Sofdec (.usm / CRID)
            bool isUsmSig = CriUsmParser.IsUsmHeader(header);
            bool isUsmExt = ext.Equals(".usm", StringComparison.OrdinalIgnoreCase);
            if (isUsmSig)
            {
                var evidence = new List<string> { "Signature: CRID" };
                if (isUsmExt) evidence.Add("Extension: .usm");
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ExternalVideoModule.DefaultModuleId,
                    FormatId = ExternalVideoModule.CriUsmFormatId,
                    DisplayName = "CRIWARE Sofdec Video (USM/CRID)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = isUsmExt ? 0.99 : 0.94,
                    MatchedBySignature = true,
                    MatchedByExtension = isUsmExt,
                    Evidence = evidence
                };
            }

            // 2. ISO BMFF (.mp4, .m4v, .mov)
            bool isIsoSig = StandardVideoInspector.IsIsoBmff(header);
            bool isMp4Ext = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase);
            bool isMovExt = ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);
            if (isIsoSig)
            {
                bool isQtBrand = header.Length >= 12
                    && header[8] == (byte)'q'
                    && header[9] == (byte)'t'
                    && header[10] == (byte)' '
                    && header[11] == (byte)' ';
                bool mov = isMovExt || isQtBrand;
                var evidence = new List<string> { "Signature: ftyp (ISO BMFF)" };
                if (isMp4Ext || isMovExt) evidence.Add($"Extension: {ext}");
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ExternalVideoModule.DefaultModuleId,
                    FormatId = mov ? ExternalVideoModule.IsoBmffMovFormatId : ExternalVideoModule.IsoBmffMp4FormatId,
                    DisplayName = mov ? "QuickTime Movie (MOV / ISO BMFF)" : "MPEG-4 Video (MP4 / ISO BMFF)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = (isMp4Ext || isMovExt) ? 0.98 : 0.90,
                    MatchedBySignature = true,
                    MatchedByExtension = isMp4Ext || isMovExt,
                    Evidence = evidence
                };
            }

            // 3. EBML / Matroska (.webm, .mkv)
            bool isEbmlSig = StandardVideoInspector.IsEbml(header);
            bool isWebmExt = ext.Equals(".webm", StringComparison.OrdinalIgnoreCase);
            bool isMkvExt = ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
            if (isEbmlSig)
            {
                bool webm = isWebmExt || (!isMkvExt && ContainsAscii(header, "webm"));
                var evidence = new List<string> { "Signature: EBML (0x1A45DFA3)" };
                if (isWebmExt || isMkvExt) evidence.Add($"Extension: {ext}");
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ExternalVideoModule.DefaultModuleId,
                    FormatId = webm ? ExternalVideoModule.WebmFormatId : ExternalVideoModule.MatroskaFormatId,
                    DisplayName = webm ? "WebM Video (EBML)" : "Matroska Video (MKV / EBML)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = (isWebmExt || isMkvExt) ? 0.98 : 0.90,
                    MatchedBySignature = true,
                    MatchedByExtension = isWebmExt || isMkvExt,
                    Evidence = evidence
                };
            }

            // 4. Ogg Video (.ogv)
            bool isOggSig = StandardVideoInspector.IsOgg(header);
            bool isOgvExt = ext.Equals(".ogv", StringComparison.OrdinalIgnoreCase);
            if (isOggSig && (isOgvExt || ContainsAscii(header, "theora")))
            {
                var evidence = new List<string> { "Signature: OggS" };
                if (isOgvExt) evidence.Add("Extension: .ogv");
                if (ContainsAscii(header, "theora")) evidence.Add("Codec: Theora");
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ExternalVideoModule.DefaultModuleId,
                    FormatId = ExternalVideoModule.OggVideoFormatId,
                    DisplayName = "Ogg Video (OGV / Theora)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = isOgvExt ? 0.97 : 0.91,
                    MatchedBySignature = true,
                    MatchedByExtension = isOgvExt,
                    Evidence = evidence
                };
            }

            // Extension-only fallbacks with lower confidence
            if (isUsmExt)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.CriUsmFormatId, "CRIWARE Sofdec Video (USM)", ext,
                    header.Length >= 4 ? "File has .usm extension without 'CRID' signature." : null);
            }

            if (isMp4Ext)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.IsoBmffMp4FormatId, "MPEG-4 Video (MP4)", ext,
                    header.Length >= 8 ? $"File has {ext} extension without 'ftyp' signature." : null);
            }

            if (isMovExt)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.IsoBmffMovFormatId, "QuickTime Movie (MOV)", ext,
                    header.Length >= 8 ? "File has .mov extension without 'ftyp' signature." : null);
            }

            if (isWebmExt)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.WebmFormatId, "WebM Video (EBML)", ext,
                    header.Length >= 4 ? "File has .webm extension without EBML signature." : null);
            }

            if (isMkvExt)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.MatroskaFormatId, "Matroska Video (MKV)", ext,
                    header.Length >= 4 ? "File has .mkv extension without EBML signature." : null);
            }

            if (isOgvExt)
            {
                return ExtensionOnlyMatch(ExternalVideoModule.OggVideoFormatId, "Ogg Video (OGV)", ext,
                    header.Length >= 4 ? "File has .ogv extension without 'OggS' signature." : null);
            }

            return ExternalDetectionResult.NoMatch(ExternalVideoModule.DefaultModuleId);
        }

        private static ExternalDetectionResult ExtensionOnlyMatch(string formatId, string displayName, string ext, string? diag) => new()
        {
            IsMatch = true,
            ModuleId = ExternalVideoModule.DefaultModuleId,
            FormatId = formatId,
            DisplayName = displayName,
            Kind = ExternalResourceKind.Container,
            Confidence = 0.50,
            MatchedBySignature = false,
            MatchedByExtension = true,
            Evidence = new[] { $"Extension: {ext}" },
            Diagnostic = diag
        };

        private static bool ContainsAscii(ReadOnlySpan<byte> haystack, string needle)
        {
            if (haystack.Length < needle.Length)
            {
                return false;
            }

            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != (byte)needle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal sealed class ExternalVideoContainerReader : IExternalContainerReader
    {
        public ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(limits);

            if (string.IsNullOrWhiteSpace(input.FilePath) || !File.Exists(input.FilePath))
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = $"Video container file does not exist: '{input.FilePath}'."
                };
            }

            var fileInfo = new FileInfo(input.FilePath);
            limits.EnsureWithinSizeLimit(fileInfo.Length, input.FileName);
            cancellationToken.ThrowIfCancellationRequested();

            using var fs = new FileStream(input.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] probe = new byte[(int)Math.Min(64, fs.Length)];
            int probeRead = fs.Read(probe, 0, probe.Length);
            fs.Position = 0;

            ReadOnlySpan<byte> header = probe.AsSpan(0, probeRead);
            VideoContainerMetadata videoMeta;
            double confidence;

            if (CriUsmParser.IsUsmHeader(header))
            {
                var doc = CriUsmParser.Inspect(fs, input.FilePath, limits, cancellationToken);
                var cueEvents = new List<ExternalEventDescriptor>(doc.Cues.Count);
                for (int i = 0; i < doc.Cues.Count; i++)
                {
                    var cue = doc.Cues[i];
                    cueEvents.Add(new ExternalEventDescriptor
                    {
                        Id = $"usm_cue_{cue.CueId}",
                        Name = cue.Name,
                        Path = $"usm/{Path.GetFileNameWithoutExtension(input.FilePath)}/{cue.Name}",
                        Metadata = cue.Metadata
                    });
                }

                videoMeta = new VideoContainerMetadata
                {
                    FormatId = ExternalVideoModule.CriUsmFormatId,
                    DisplayName = Path.GetFileNameWithoutExtension(input.FilePath),
                    FilePath = input.FilePath,
                    FileSizeBytes = doc.FileSizeBytes,
                    DurationSeconds = doc.DurationSeconds,
                    IsEncrypted = doc.IsEncrypted,
                    ProtectionStatus = doc.ProtectionStatus,
                    Tracks = doc.Tracks,
                    Events = cueEvents,
                    Metadata = doc.Metadata,
                    Diagnostics = doc.Diagnostics
                };
                confidence = 0.99;
            }
            else if (StandardVideoInspector.IsIsoBmff(header))
            {
                videoMeta = StandardVideoInspector.InspectIsoBmff(fs, input.FilePath, limits, cancellationToken);
                confidence = 0.98;
            }
            else if (StandardVideoInspector.IsEbml(header))
            {
                videoMeta = StandardVideoInspector.InspectEbml(fs, input.FilePath, limits, cancellationToken);
                confidence = 0.98;
            }
            else if (StandardVideoInspector.IsOgg(header))
            {
                videoMeta = StandardVideoInspector.InspectOgg(fs, input.FilePath, limits, cancellationToken);
                confidence = 0.97;
            }
            else
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = $"File '{input.FileName}' does not have a recognized USM, ISO BMFF, EBML, or Ogg video header."
                };
            }

            return BuildReadResult(input, videoMeta, confidence);
        }

        private static ExternalContainerReadResult BuildReadResult(
            ExternalDiscoveryInput input,
            VideoContainerMetadata meta,
            double confidence)
        {
            var diagnostics = new List<ExternalDiagnostic>(meta.Diagnostics);
            var streams = new List<ExternalStreamDescriptor>(meta.Tracks.Count);

            for (int i = 0; i < meta.Tracks.Count; i++)
            {
                var trk = meta.Tracks[i];
                var capability = NoManagedVideoDecoder.Instance.GetDecodeCapability(trk.Codec, trk.IsEncrypted);

                var streamMeta = new Dictionary<string, string>(trk.Metadata, StringComparer.OrdinalIgnoreCase)
                {
                    ["trackKind"] = trk.Kind.ToString(),
                    ["channelNumber"] = trk.ChannelNumber.ToString(CultureInfo.InvariantCulture)
                };

                if (trk.Width > 0) streamMeta["width"] = trk.Width.ToString(CultureInfo.InvariantCulture);
                if (trk.Height > 0) streamMeta["height"] = trk.Height.ToString(CultureInfo.InvariantCulture);
                if (trk.FrameRate > 0d) streamMeta["frameRate"] = trk.FrameRate.ToString("0.###", CultureInfo.InvariantCulture);
                if (trk.BitRate > 0) streamMeta["bitRate"] = trk.BitRate.ToString(CultureInfo.InvariantCulture);
                if (trk.TotalFrames > 0) streamMeta["totalFrames"] = trk.TotalFrames.ToString(CultureInfo.InvariantCulture);
                if (trk.ChunkCount > 0) streamMeta["chunkCount"] = trk.ChunkCount.ToString(CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(trk.Language)) streamMeta["language"] = trk.Language;
                if (string.Equals(meta.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase)
                    && trk.Kind == VideoTrackKind.Audio
                    && (trk.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase)
                        || trk.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                        || trk.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase)
                        || trk.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase)
                        || trk.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase)))
                {
                    streamMeta["audioPreviewSupported"] = "true";
                }

                streams.Add(new ExternalStreamDescriptor
                {
                    Id = trk.TrackId,
                    Name = trk.Name,
                    Codec = trk.Codec,
                    Channels = trk.Channels,
                    SampleRate = trk.SampleRate,
                    DurationSeconds = trk.DurationSeconds,
                    IsEncrypted = trk.IsEncrypted,
                    IsDecodable = false,
                    ProtectionStatus = trk.ProtectionStatus,
                    SizeBytes = trk.PayloadSizeBytes,
                    UnsupportedReason = capability.Reason,
                    Metadata = streamMeta
                });
            }

            diagnostics.Add(new ExternalDiagnostic(
                "VID_NO_MANAGED_DECODER",
                ExternalDiagnosticSeverity.Info,
                "Pure-managed video container inspection completed; no managed video frame decoder is bundled (metadata inspection and CRI USM elementary stream extraction are available).",
                meta.FormatId));

            var resourceMeta = new Dictionary<string, string>(meta.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["durationSeconds"] = meta.DurationSeconds.ToString("0.######", CultureInfo.InvariantCulture),
                ["managedVideoDecoderAvailable"] = "false",
                ["elementaryStreamExtractionSupported"] = string.Equals(meta.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase)
                    ? "true"
                    : "false"
            };

            string baseName = Path.GetFileNameWithoutExtension(input.FilePath);
            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"video:{meta.FormatId}:{baseName}",
                ModuleId = ExternalVideoModule.DefaultModuleId,
                FormatId = meta.FormatId,
                DisplayName = string.IsNullOrWhiteSpace(baseName) ? meta.DisplayName : baseName,
                Kind = ExternalResourceKind.Container,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = meta.FileSizeBytes,
                DetectionConfidence = confidence,
                IsEncrypted = meta.IsEncrypted,
                ProtectionStatus = meta.ProtectionStatus,
                Streams = streams,
                Events = meta.Events,
                Metadata = resourceMeta,
                Diagnostics = diagnostics
            };

            return new ExternalContainerReadResult
            {
                Success = true,
                Resource = descriptor,
                Diagnostics = diagnostics
            };
        }
    }

    internal sealed class CriUsmVideoStreamExtractor : IExternalVideoStreamExtractor
    {
        public bool CanExtractFormat(string formatId)
        {
            return string.Equals(formatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase);
        }

        public VideoStreamExtractionResult ExtractStreams(
            Stream sourceStream,
            string sourceFileName,
            string outputDirectory,
            VideoStreamExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return CriUsmParser.DemuxStreams(sourceStream, sourceFileName, outputDirectory, options, cancellationToken);
        }

        public VideoStreamExtractionResult ExtractStreams(
            string inputFilePath,
            string outputDirectory,
            VideoStreamExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(inputFilePath) || !File.Exists(inputFilePath))
            {
                return new VideoStreamExtractionResult
                {
                    Success = false,
                    OutputDirectory = outputDirectory ?? string.Empty,
                    ErrorMessage = $"Video container file not found: '{inputFilePath}'."
                };
            }

            using var fs = new FileStream(inputFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return CriUsmParser.DemuxStreams(fs, Path.GetFileName(inputFilePath), outputDirectory, options, cancellationToken);
        }
    }

    internal sealed class ExternalVideoMetadataExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public ExternalExportResult Export(
            ExternalDiscoveryInput input,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(descriptor);
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new ExternalExportResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new ExternalExportOptions();
            string fullRoot = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullRoot);

            var diagnostics = new List<ExternalDiagnostic>();
            var exportedEntries = new List<ExternalExportedStreamEntry>(descriptor.Streams.Count);

            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                var stream = descriptor.Streams[i];
                bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : (isProtected
                        ? $"Protected video stream ({stream.ProtectionStatus}) was not decoded or exported."
                        : $"No pure-managed video decoder is available for codec '{stream.Codec}'.");

                diagnostics.Add(new ExternalDiagnostic(
                    isProtected ? "VID_EXPORT_PROTECTED" : "VID_NO_MANAGED_DECODER",
                    isProtected ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Loss,
                    reason,
                    stream.Id));

                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = stream.Id,
                    StreamName = stream.Name,
                    Codec = stream.Codec,
                    Exported = false,
                    SkippedReason = reason
                });
            }

            string? sidecarPath = null;
            if (options.WriteMetadataSidecar)
            {
                string baseName = !string.IsNullOrWhiteSpace(descriptor.DisplayName)
                    ? descriptor.DisplayName
                    : Path.GetFileNameWithoutExtension(descriptor.FilePath);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "external_video";
                }

                var reservedPaths = SafePathValidator.CreateReservedPathSet();
                string sidecarFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(baseName) + ".metadata.json";
                sidecarPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, sidecarFileName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, sidecarFileName, reservedPaths, checkExistingOnDisk: true);

                var payload = new
                {
                    schemaVersion = 1,
                    resource = descriptor,
                    exportedStreams = exportedEntries,
                    diagnostics
                };

                string json = JsonSerializer.Serialize(payload, JsonOptions)
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n");
                File.WriteAllText(sidecarPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return new ExternalExportResult
            {
                Success = true,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = sidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics
            };
        }
    }
}
