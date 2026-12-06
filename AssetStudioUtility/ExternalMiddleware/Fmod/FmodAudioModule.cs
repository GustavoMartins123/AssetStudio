#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Fmod
{
    public sealed class FmodAudioModule :
        IExternalMiddlewareModule,
        IExternalResourceDetector,
        IExternalContainerReader,
        IExternalAudioDecoder
    {
        public const string DefaultModuleId = "fmod-audio";
        public const string BankFormatId = "fmod-bank";
        public const string Fsb5FormatId = "fmod-fsb5";

        private static readonly string[] Extensions = { ".bank", ".fsb" };

        private static readonly HashSet<string> DecodableCodecs = new(StringComparer.OrdinalIgnoreCase)
        {
            "PCM8",
            "PCM16",
            "PCM24",
            "PCM32",
            "PCMFLOAT",
            "IMAADPCM",
            "FADPCM",
            "GCADPCM",
            "VORBIS"
        };

        private readonly DefaultExternalResourcePreviewer _previewer;
        private readonly DefaultExternalResourceExporter _exporter;

        public FmodAudioModule()
        {
            _previewer = new DefaultExternalResourcePreviewer(this);
            _exporter = new DefaultExternalResourceExporter(this);
        }

        public string ModuleId => DefaultModuleId;
        public string DisplayName => "FMOD Studio Audio (.bank)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "FMOD Studio Audio Module",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed RIFF/FEV (.bank) and FSB5 parser with PCM/IMA-ADPCM/FADPCM/GCADPCM WAV decoding and Vorbis Ogg reconstruction; no proprietary FMOD SDK or native libraries required.",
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

            bool hasRiffFev = FmodBankParser.HasRiffFevSignature(header);
            bool hasFsb5 = FmodBankParser.HasFsb5Signature(header);
            bool hasBankExt = ext == ".bank";
            bool hasFsbExt = ext == ".fsb";

            if (!hasRiffFev && !hasFsb5 && !hasBankExt && !hasFsbExt)
            {
                return ExternalDetectionResult.NoMatch(ModuleId);
            }

            var evidence = new List<string>(3);
            if (hasRiffFev) evidence.Add("signature:RIFF/FEV");
            if (hasFsb5) evidence.Add("signature:FSB5");
            if (hasBankExt) evidence.Add("extension:.bank");
            if (hasFsbExt) evidence.Add("extension:.fsb");

            bool matchedBySig = hasRiffFev || hasFsb5;
            bool matchedByExt = hasBankExt || hasFsbExt;
            double confidence = (matchedBySig, matchedByExt) switch
            {
                (true, true) => 1.0,
                (true, false) => 0.92,
                (false, true) => 0.65,
                _ => 0.0
            };

            string formatId = hasFsb5 || (!hasRiffFev && hasFsbExt) ? Fsb5FormatId : BankFormatId;
            return new ExternalDetectionResult
            {
                IsMatch = true,
                ModuleId = ModuleId,
                FormatId = formatId,
                DisplayName = formatId == Fsb5FormatId ? "FMOD Sound Bank (FSB5)" : "FMOD Studio Bank (.bank)",
                Kind = ExternalResourceKind.AudioBank,
                Confidence = confidence,
                MatchedBySignature = matchedBySig,
                MatchedByExtension = matchedByExt,
                Evidence = evidence
            };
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
                    ErrorMessage = loadError ?? "Unable to read FMOD container input."
                };
            }

            var parsed = FmodBankParser.Parse(rawData, limits);
            var diagnostics = new List<ExternalDiagnostic>(parsed.Diagnostics.Count);
            for (int i = 0; i < parsed.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "FMOD_PARSE_INFO",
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
                    ErrorMessage = parsed.Diagnostics.Count > 0
                        ? parsed.Diagnostics[0]
                        : "Input is not a valid FMOD bank or FSB5 container."
                };
            }

            bool anyEncrypted = false;
            var streams = new List<ExternalStreamDescriptor>(parsed.Subsounds.Count);
            for (int i = 0; i < parsed.Subsounds.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sub = parsed.Subsounds[i];
                if (sub.IsEncrypted)
                {
                    anyEncrypted = true;
                }

                var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["fsbIndex"] = sub.FsbIndex.ToString(CultureInfo.InvariantCulture),
                    ["subsoundIndex"] = sub.SubsoundIndex.ToString(CultureInfo.InvariantCulture),
                    ["fsbOffset"] = sub.FsbOffsetInContainer.ToString(CultureInfo.InvariantCulture),
                    ["fsbLength"] = sub.FsbLength.ToString(CultureInfo.InvariantCulture),
                    ["codecId"] = ((uint)sub.Codec).ToString(CultureInfo.InvariantCulture)
                };

                streams.Add(new ExternalStreamDescriptor
                {
                    Id = sub.Id,
                    Name = sub.Name,
                    Codec = sub.CodecName,
                    Channels = sub.Channels,
                    SampleRate = sub.SampleRate,
                    BitsPerSample = sub.Codec switch
                    {
                        UnityAudioCodec.Pcm8 => 8,
                        UnityAudioCodec.Pcm24 => 24,
                        UnityAudioCodec.Pcm32 or UnityAudioCodec.PcmFloat => 32,
                        _ => 16
                    },
                    DurationSeconds = sub.DurationSeconds,
                    SampleCount = sub.SampleCount,
                    LoopStart = sub.LoopStartSample,
                    LoopEnd = sub.LoopEndSample,
                    IsLooping = sub.HasLoop,
                    IsEncrypted = sub.IsEncrypted,
                    IsDecodable = sub.IsDecodable,
                    ProtectionStatus = sub.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = sub.PayloadSizeBytes,
                    OffsetBytes = sub.FsbOffsetInContainer,
                    UnsupportedReason = sub.Diagnostic,
                    Metadata = streamMeta
                });

                if (!string.IsNullOrEmpty(sub.Diagnostic))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        sub.IsEncrypted ? "FMOD_STREAM_ENCRYPTED" : "FMOD_STREAM_UNSUPPORTED_CODEC",
                        sub.IsEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Loss,
                        sub.Diagnostic,
                        sub.Id));
                }
            }

            var events = new List<ExternalEventDescriptor>(parsed.Events.Count);
            for (int i = 0; i < parsed.Events.Count; i++)
            {
                var evt = parsed.Events[i];
                events.Add(new ExternalEventDescriptor
                {
                    Id = evt.Id,
                    Name = evt.Name,
                    Path = evt.Path,
                    StreamIds = evt.LinkedStreamIds
                });
            }

            var detection = Detect(input);
            string displayName = !string.IsNullOrWhiteSpace(input.FileName)
                ? Path.GetFileNameWithoutExtension(input.FileName)
                : "fmod_bank";

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"fmod:{(input.RelativePath ?? input.FilePath)}",
                ModuleId = ModuleId,
                FormatId = parsed.IsRiffFev ? BankFormatId : Fsb5FormatId,
                DisplayName = displayName,
                Kind = ExternalResourceKind.AudioBank,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = rawData.Length,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.9,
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
                string msg = $"FMOD stream '{stream.Name}' is encrypted; decryption/protection bypass is not performed.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            if (!CanDecodeCodec(stream.Codec))
            {
                string msg = $"FMOD codec '{stream.Codec}' is not decodable by the managed decoder.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, msg, stream.Id)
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
                    ErrorMessage = loadError ?? "Unable to load FMOD container for decoding."
                };
            }

            FmodSubsoundInfo? subsound = TryBuildSubsoundFromMetadata(stream);
            if (subsound == null)
            {
                var parsed = FmodBankParser.Parse(rawData, limits);
                for (int i = 0; i < parsed.Subsounds.Count; i++)
                {
                    if (string.Equals(parsed.Subsounds[i].Id, stream.Id, StringComparison.Ordinal))
                    {
                        subsound = parsed.Subsounds[i];
                        break;
                    }
                }
            }

            if (subsound == null)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"FMOD stream '{stream.Id}' was not found in container."
                };
            }

            var output = FmodBankParser.DecodeSubsound(rawData, subsound);
            if (!output.Success)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = subsound.IsEncrypted,
                    ErrorMessage = output.Diagnostic ?? $"Failed to decode FMOD stream '{stream.Name}'.",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            subsound.IsEncrypted ? "FMOD_DECODE_PROTECTED" : "FMOD_DECODE_FAILED",
                            ExternalDiagnosticSeverity.Warning,
                            output.Diagnostic ?? "Decode failed.",
                            stream.Id)
                    }
                };
            }

            limits.EnsureWithinDecompressedSizeLimit(output.Data.Length, subsound.PayloadSizeBytes, $"FMOD stream {stream.Id}");

            var decodeDiagnostics = new List<ExternalDiagnostic>();
            if (!string.IsNullOrEmpty(output.Diagnostic))
            {
                decodeDiagnostics.Add(new ExternalDiagnostic(
                    "FMOD_DECODE_NOTE",
                    ExternalDiagnosticSeverity.Info,
                    output.Diagnostic,
                    stream.Id));
            }

            int sampleRate = stream.SampleRate;
            int channels = stream.Channels;
            int bitsPerSample = stream.BitsPerSample > 0 ? stream.BitsPerSample : 16;
            double duration = stream.DurationSeconds;

            if (output.OutputFormat == "WAV" && AudioMetadataExporter.TryInspectWav(output.Data, out var wavInfo))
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
                WavBytes = output.Data,
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bitsPerSample,
                DurationSeconds = duration,
                Diagnostics = decodeDiagnostics
            };
        }

        private static FmodSubsoundInfo? TryBuildSubsoundFromMetadata(ExternalStreamDescriptor stream)
        {
            if (stream.Metadata == null
                || !stream.Metadata.TryGetValue("fsbOffset", out var offStr)
                || !stream.Metadata.TryGetValue("fsbLength", out var lenStr)
                || !stream.Metadata.TryGetValue("subsoundIndex", out var subStr)
                || !stream.Metadata.TryGetValue("codecId", out var codecStr))
            {
                return null;
            }

            if (!int.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fsbOffset)
                || !int.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fsbLength)
                || !int.TryParse(subStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int subIdx)
                || !uint.TryParse(codecStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint codecId))
            {
                return null;
            }

            int fsbIdx = 0;
            if (stream.Metadata.TryGetValue("fsbIndex", out var fsbIdxStr))
            {
                int.TryParse(fsbIdxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out fsbIdx);
            }

            return new FmodSubsoundInfo
            {
                Id = stream.Id,
                Name = stream.Name,
                FsbIndex = fsbIdx,
                SubsoundIndex = subIdx,
                FsbOffsetInContainer = fsbOffset,
                FsbLength = fsbLength,
                Codec = (UnityAudioCodec)codecId,
                CodecName = stream.Codec,
                Channels = stream.Channels,
                SampleRate = stream.SampleRate,
                SampleCount = stream.SampleCount > 0 && stream.SampleCount <= uint.MaxValue ? (uint)stream.SampleCount : 0u,
                DurationSeconds = stream.DurationSeconds,
                HasLoop = stream.IsLooping && stream.LoopStart.HasValue && stream.LoopEnd.HasValue,
                LoopStartSample = stream.LoopStart.HasValue && stream.LoopStart.Value >= 0 ? (uint)stream.LoopStart.Value : null,
                LoopEndSample = stream.LoopEnd.HasValue && stream.LoopEnd.Value >= 0 ? (uint)stream.LoopEnd.Value : null,
                IsEncrypted = stream.IsEncrypted,
                IsDecodable = stream.IsDecodable,
                PayloadSizeBytes = stream.SizeBytes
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

            error = $"FMOD input file not found: '{input.FilePath}'.";
            return null;
        }
    }
}
