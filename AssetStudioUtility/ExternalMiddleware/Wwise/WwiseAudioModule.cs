#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public sealed class WwiseAudioModule :
        IExternalMiddlewareModule,
        IExternalResourceDetector,
        IExternalContainerReader,
        IExternalAudioDecoder
    {
        public const string DefaultModuleId = "wwise-audio";
        public const string BnkFormatId = "wwise-bnk";
        public const string WemFormatId = "wwise-wem";

        private static readonly string[] Extensions = { ".bnk", ".wem" };

        private static readonly HashSet<string> DecodableCodecs = new(StringComparer.OrdinalIgnoreCase)
        {
            "PCM",
            "IEEE_FLOAT",
            "IMA_ADPCM",
            "WWISE_IMA_ADPCM",
            "Wwise/MS-ADPCM",
            "WWISE_VORBIS"
        };

        private readonly DefaultExternalResourcePreviewer _previewer;
        private readonly DefaultExternalResourceExporter _exporter;

        public WwiseAudioModule()
        {
            _previewer = new DefaultExternalResourcePreviewer(this);
            _exporter = new DefaultExternalResourceExporter(this);
        }

        public string ModuleId => DefaultModuleId;
        public string DisplayName => "Wwise Audio (.bnk / .wem)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "Wwise Audio Module",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed Wwise SoundBank (.bnk) and WEM (.wem) parser with PCM/IEEE-Float/IMA-ADPCM WAV decoding and unencrypted Wwise Vorbis (0xFFFF) Ogg Vorbis reconstruction (BSD-3-Clause codebook tables); metadata-only inspection for Opus/XMA without proprietary Wwise SDK or native libraries.",
            UsesNativeCode: false);

        public ExternalModuleCapability Capabilities =>
            ExternalModuleCapability.Detection
            | ExternalModuleCapability.ContainerInspection
            | ExternalModuleCapability.AudioDecoding
            | ExternalModuleCapability.AudioPreview
            | ExternalModuleCapability.AudioExport
            | ExternalModuleCapability.MetadataExport;

        public IExternalResourceDetector? Detector => this;
        public IExternalContainerReader? ContainerReader => this;
        public IExternalAudioDecoder? AudioDecoder => this;
        public IExternalResourcePreviewer? Previewer => _previewer;
        public IExternalResourceExporter? Exporter => _exporter;

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            string ext = ExternalDiscoveryInput.NormalizeExtension(
                string.IsNullOrEmpty(input.Extension) ? input.FilePath : input.Extension);
            var header = input.HeaderSignatureBytes.Span;

            bool hasBkhd = WwiseBankParser.HasBkhdSignature(header);
            bool hasRiffWave = WwiseWemParser.HasRiffWaveSignature(header);
            bool hasBnkExt = ext == ".bnk";
            bool hasWemExt = ext == ".wem";

            if (hasBkhd || hasBnkExt)
            {
                var evidence = new List<string>(2);
                if (hasBkhd) evidence.Add("signature:BKHD");
                if (hasBnkExt) evidence.Add("extension:.bnk");

                double confidence = (hasBkhd, hasBnkExt) switch
                {
                    (true, true) => 1.0,
                    (true, false) => 0.94,
                    (false, true) => 0.65,
                    _ => 0.0
                };

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ModuleId,
                    FormatId = BnkFormatId,
                    DisplayName = "Wwise SoundBank (.bnk)",
                    Kind = ExternalResourceKind.AudioBank,
                    Confidence = confidence,
                    MatchedBySignature = hasBkhd,
                    MatchedByExtension = hasBnkExt,
                    Evidence = evidence
                };
            }

            // For RIFF/WAVE, require .wem extension so plain .wav files are not misclassified as Wwise WEM.
            if (hasWemExt)
            {
                var evidence = new List<string>(2);
                if (hasRiffWave) evidence.Add("signature:RIFF/WAVE");
                evidence.Add("extension:.wem");

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ModuleId,
                    FormatId = WemFormatId,
                    DisplayName = "Wwise Encoded Media (.wem)",
                    Kind = ExternalResourceKind.AudioStream,
                    Confidence = hasRiffWave ? 0.98 : 0.65,
                    MatchedBySignature = hasRiffWave,
                    MatchedByExtension = true,
                    Evidence = evidence
                };
            }

            return ExternalDetectionResult.NoMatch(ModuleId);
        }

        public ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            limits ??= ExternalResourceLimits.Default;
            cancellationToken.ThrowIfCancellationRequested();

            byte[]? rawData = LoadInputBytes(input, limits, out string? loadError);
            if (rawData == null)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = loadError ?? "Unable to read Wwise container input."
                };
            }

            if (WwiseBankParser.HasBkhdSignature(rawData))
            {
                return ReadBnkContainer(input, rawData, limits, cancellationToken);
            }

            if (WwiseWemParser.HasRiffWaveSignature(rawData))
            {
                return ReadWemContainer(input, rawData, limits);
            }

            return new ExternalContainerReadResult
            {
                Success = false,
                ErrorMessage = "Input does not start with a Wwise 'BKHD' (.bnk) or 'RIFF/WAVE' (.wem) header."
            };
        }

        public bool CanDecodeCodec(string codec)
        {
            return !string.IsNullOrWhiteSpace(codec) && DecodableCodecs.Contains(codec.Trim());
        }

        public ExternalDecodeResult DecodeStream(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(stream);
            cancellationToken.ThrowIfCancellationRequested();

            var limits = options?.Limits ?? ExternalResourceLimits.Default;

            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                string msg = $"Wwise stream '{stream.Name}' is protected ({stream.ProtectionStatus}); protection bypass is not performed.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("WWISE_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            if (!CanDecodeCodec(stream.Codec))
            {
                string msg = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Wwise codec '{stream.Codec}' is not decodable by the managed PCM/ADPCM decoder.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("WWISE_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, msg, stream.Id)
                    }
                };
            }

            byte[]? rawData = LoadInputBytes(input, limits, out string? loadError);
            if (rawData == null)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = loadError ?? "Unable to load Wwise container for decoding."
                };
            }

            int wemOffset = 0;
            int wemLength = rawData.Length;
            if (stream.Metadata != null
                && stream.Metadata.TryGetValue("wemOffset", out var offStr)
                && stream.Metadata.TryGetValue("wemLength", out var lenStr)
                && int.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOff)
                && int.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLen))
            {
                wemOffset = parsedOff;
                wemLength = parsedLen;
            }

            if (wemOffset < 0 || wemLength <= 0 || (long)wemOffset + wemLength > rawData.Length)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"Wwise stream '{stream.Id}' has invalid payload bounds."
                };
            }

            var wemSpan = rawData.AsSpan(wemOffset, wemLength);
            var wemInfo = WwiseWemParser.Parse(wemSpan, limits);
            double maxDuration = options?.MaxDurationSeconds ?? 0.0;
            var decodeOut = WwiseWemParser.Decode(wemSpan, wemInfo, maxDuration);

            if (!decodeOut.Success)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = wemInfo.IsEncrypted,
                    ErrorMessage = decodeOut.Diagnostic ?? $"Failed to decode Wwise stream '{stream.Name}'.",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            wemInfo.IsEncrypted ? "WWISE_DECODE_PROTECTED" : "WWISE_DECODE_FAILED",
                            ExternalDiagnosticSeverity.Warning,
                            decodeOut.Diagnostic ?? "Decode failed.",
                            stream.Id)
                    }
                };
            }

            limits.EnsureWithinDecompressedSizeLimit(decodeOut.Data.Length, wemLength, $"Wwise stream {stream.Id}");

            int sampleRate = wemInfo.SampleRate;
            int channels = wemInfo.Channels;
            int bitsPerSample = 16;
            double duration = decodeOut.DurationSeconds > 0 ? decodeOut.DurationSeconds : wemInfo.DurationSeconds;

            if (decodeOut.OutputFormat == "WAV" && AudioMetadataExporter.TryInspectWav(decodeOut.Data, out var wavInfo))
            {
                sampleRate = wavInfo.SampleRate;
                channels = wavInfo.Channels;
                bitsPerSample = wavInfo.BitsPerSample;
                duration = wavInfo.DurationSeconds;
            }

            return new ExternalDecodeResult
            {
                Success = true,
                StreamId = stream.Id,
                WavBytes = decodeOut.Data,
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bitsPerSample,
                DurationSeconds = duration,
                IsTruncated = decodeOut.IsTruncated
            };
        }

        private ExternalContainerReadResult ReadBnkContainer(
            ExternalDiscoveryInput input,
            byte[] rawData,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var parsed = WwiseBankParser.Parse(rawData, limits);
            var diagnostics = new List<ExternalDiagnostic>(parsed.Diagnostics.Count);
            for (int i = 0; i < parsed.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "WWISE_BNK_PARSE_INFO",
                    ExternalDiagnosticSeverity.Warning,
                    parsed.Diagnostics[i],
                    input.FileName));
            }

            if (!parsed.IsValid)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = "Input is not a valid Wwise SoundBank (.bnk)."
                };
            }

            var streams = new List<ExternalStreamDescriptor>(parsed.EmbeddedMedia.Count);
            var mediaIdToStreamId = new Dictionary<uint, string>(parsed.EmbeddedMedia.Count);
            bool anyEncrypted = false;

            for (int i = 0; i < parsed.EmbeddedMedia.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var media = parsed.EmbeddedMedia[i];
                var wem = media.WemInfo;
                string streamId = $"wem-{media.MediaId}";
                mediaIdToStreamId[media.MediaId] = streamId;

                bool isEnc = wem?.IsEncrypted ?? false;
                if (isEnc)
                {
                    anyEncrypted = true;
                }

                var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceKind"] = "bnk",
                    ["mediaId"] = media.MediaId.ToString(CultureInfo.InvariantCulture),
                    ["wemOffset"] = media.DataOffsetInContainer.ToString(CultureInfo.InvariantCulture),
                    ["wemLength"] = media.DataSize.ToString(CultureInfo.InvariantCulture)
                };

                if (wem != null)
                {
                    streamMeta["formatTag"] = $"0x{wem.FormatTag:X4}";
                    if (wem.HasVorbChunk) streamMeta["hasVorbChunk"] = "true";
                    if (wem.HasAkdChunk) streamMeta["hasAkdChunk"] = "true";
                }

                streams.Add(new ExternalStreamDescriptor
                {
                    Id = streamId,
                    Name = $"{media.MediaId}",
                    Codec = wem?.CodecName ?? "Unknown",
                    Channels = wem?.Channels ?? 0,
                    SampleRate = wem?.SampleRate ?? 0,
                    BitsPerSample = wem?.BitsPerSample ?? 0,
                    DurationSeconds = wem?.DurationSeconds ?? 0.0,
                    SampleCount = wem?.SampleCount ?? 0L,
                    LoopStart = wem?.LoopStartSample,
                    LoopEnd = wem?.LoopEndSample,
                    IsLooping = wem?.HasLoop ?? false,
                    IsEncrypted = isEnc,
                    IsDecodable = wem?.IsDecodable ?? false,
                    ProtectionStatus = isEnc ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = media.DataSize,
                    OffsetBytes = media.DataOffsetInContainer,
                    UnsupportedReason = media.Diagnostic,
                    Metadata = streamMeta
                });

                if (!string.IsNullOrEmpty(media.Diagnostic))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        isEnc ? "WWISE_STREAM_ENCRYPTED" : "WWISE_STREAM_UNSUPPORTED_CODEC",
                        isEnc ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Loss,
                        media.Diagnostic,
                        streamId));
                }
            }

            var events = new List<ExternalEventDescriptor>(parsed.Events.Count);
            for (int i = 0; i < parsed.Events.Count; i++)
            {
                var evt = parsed.Events[i];
                var linkedStreamIds = new List<string>(evt.LinkedMediaIds.Count);
                for (int m = 0; m < evt.LinkedMediaIds.Count; m++)
                {
                    uint mid = evt.LinkedMediaIds[m];
                    linkedStreamIds.Add(mediaIdToStreamId.TryGetValue(mid, out var sid) ? sid : $"wem-{mid}");
                }

                var evtMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["objectId"] = evt.ObjectId.ToString(CultureInfo.InvariantCulture),
                    ["actionCount"] = evt.ActionIds.Count.ToString(CultureInfo.InvariantCulture)
                };

                events.Add(new ExternalEventDescriptor
                {
                    Id = $"wwise-event-{evt.ObjectId}",
                    Name = $"Event_{evt.ObjectId}",
                    StreamIds = linkedStreamIds,
                    Metadata = evtMeta
                });
            }

            string displayName = parsed.BankNames.TryGetValue(parsed.BankId, out var bankName) && !string.IsNullOrWhiteSpace(bankName)
                ? bankName
                : (!string.IsNullOrWhiteSpace(input.FileName) ? Path.GetFileNameWithoutExtension(input.FileName) : $"Bank_{parsed.BankId}");

            var detection = Detect(input);
            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"wwise-bnk:{(input.RelativePath ?? input.FilePath)}",
                ModuleId = ModuleId,
                FormatId = BnkFormatId,
                DisplayName = displayName,
                Kind = ExternalResourceKind.AudioBank,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = rawData.Length,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.94,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = streams,
                Events = events,
                Metadata = parsed.Metadata,
                Diagnostics = diagnostics
            };

            return new ExternalContainerReadResult
            {
                Success = true,
                Resource = descriptor,
                Diagnostics = diagnostics
            };
        }

        private ExternalContainerReadResult ReadWemContainer(
            ExternalDiscoveryInput input,
            byte[] rawData,
            ExternalResourceLimits limits)
        {
            var wem = WwiseWemParser.Parse(rawData, limits);
            var diagnostics = new List<ExternalDiagnostic>();
            if (!wem.IsValid)
            {
                if (!string.IsNullOrEmpty(wem.Diagnostic))
                {
                    diagnostics.Add(new ExternalDiagnostic("WWISE_WEM_INVALID", ExternalDiagnosticSeverity.Error, wem.Diagnostic, input.FileName));
                }

                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = wem.Diagnostic ?? "Invalid Wwise WEM file."
                };
            }

            if (!string.IsNullOrEmpty(wem.Diagnostic))
            {
                diagnostics.Add(new ExternalDiagnostic(
                    wem.IsEncrypted ? "WWISE_STREAM_ENCRYPTED" : "WWISE_STREAM_UNSUPPORTED_CODEC",
                    wem.IsEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Loss,
                    wem.Diagnostic,
                    input.FileName));
            }

            string stem = !string.IsNullOrWhiteSpace(input.FileName)
                ? Path.GetFileNameWithoutExtension(input.FileName)
                : "wwise_stream";

            var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sourceKind"] = "wem",
                ["wemOffset"] = "0",
                ["wemLength"] = rawData.Length.ToString(CultureInfo.InvariantCulture),
                ["formatTag"] = $"0x{wem.FormatTag:X4}",
                ["blockAlign"] = wem.BlockAlign.ToString(CultureInfo.InvariantCulture)
            };
            if (wem.HasVorbChunk) streamMeta["hasVorbChunk"] = "true";
            if (wem.HasJunkChunk) streamMeta["hasJunkChunk"] = "true";
            if (wem.HasAkdChunk) streamMeta["hasAkdChunk"] = "true";

            var streamDesc = new ExternalStreamDescriptor
            {
                Id = $"wem-{stem}",
                Name = stem,
                Codec = wem.CodecName,
                Channels = wem.Channels,
                SampleRate = wem.SampleRate,
                BitsPerSample = wem.BitsPerSample,
                DurationSeconds = wem.DurationSeconds,
                SampleCount = wem.SampleCount,
                LoopStart = wem.LoopStartSample,
                LoopEnd = wem.LoopEndSample,
                IsLooping = wem.HasLoop,
                IsEncrypted = wem.IsEncrypted,
                IsDecodable = wem.IsDecodable,
                ProtectionStatus = wem.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                SizeBytes = wem.DataLength,
                OffsetBytes = wem.DataOffset,
                UnsupportedReason = wem.Diagnostic,
                Metadata = streamMeta
            };

            var resMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["containerKind"] = "WwiseWEM",
                ["formatTag"] = $"0x{wem.FormatTag:X4}",
                ["codec"] = wem.CodecName
            };

            var detection = Detect(input);
            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"wwise-wem:{(input.RelativePath ?? input.FilePath)}",
                ModuleId = ModuleId,
                FormatId = WemFormatId,
                DisplayName = stem,
                Kind = ExternalResourceKind.AudioStream,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = rawData.Length,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.9,
                IsEncrypted = wem.IsEncrypted,
                ProtectionStatus = wem.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = new[] { streamDesc },
                Metadata = resMeta,
                Diagnostics = diagnostics
            };

            return new ExternalContainerReadResult
            {
                Success = true,
                Resource = descriptor,
                Diagnostics = diagnostics
            };
        }

        private static byte[]? LoadInputBytes(ExternalDiscoveryInput input, ExternalResourceLimits limits, out string? error)
        {
            error = null;
            if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
            {
                var info = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(info.Length, input.FileName);
                return File.ReadAllBytes(input.FilePath);
            }

            if (input.HeaderSignatureBytes.Length > 0)
            {
                limits.EnsureWithinSizeLimit(input.HeaderSignatureBytes.Length, input.FileName);
                return input.HeaderSignatureBytes.ToArray();
            }

            error = $"Wwise input file not found: '{input.FilePath}'.";
            return null;
        }
    }
}
