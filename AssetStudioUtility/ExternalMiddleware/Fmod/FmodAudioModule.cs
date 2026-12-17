#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        private readonly FmodResourceExporter _exporter;

        public FmodAudioModule()
        {
            _previewer = new DefaultExternalResourcePreviewer(this);
            _exporter = new FmodResourceExporter(this);
        }

        public string ModuleId => DefaultModuleId;
        public string DisplayName => "FMOD Studio Audio (.bank)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "FMOD Studio Audio Module",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed streaming RIFF/FEV (.bank) and FSB5 parser with companion .strings.bank/GUIDs.txt resolution, streaming PCM/IMA-ADPCM/FADPCM/GCADPCM WAV decoding, and Vorbis Ogg reconstruction; no proprietary FMOD SDK or native libraries required.",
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

            using Stream? stream = OpenInputStream(input, limits, out long sourceSize, out string? loadError);
            if (stream == null)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = loadError ?? "Unable to read FMOD container input."
                };
            }

            IReadOnlyList<string>? explicitCompanions = ExtractExplicitCompanions(input);
            string? diskPath = !string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath)
                ? input.FilePath
                : null;

            var parsed = FmodBankParser.Parse(stream, limits, diskPath, explicitCompanions, cancellationToken);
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
                    ["fsbOffset"] = sub.FsbOffsetInContainerLong.ToString(CultureInfo.InvariantCulture),
                    ["fsbLength"] = sub.FsbLengthLong.ToString(CultureInfo.InvariantCulture),
                    ["sampleDataOffset"] = sub.SampleDataOffsetInContainer.ToString(CultureInfo.InvariantCulture),
                    ["codecId"] = ((uint)sub.Codec).ToString(CultureInfo.InvariantCulture)
                };

                if (sub.VorbisSetupCrc.HasValue)
                {
                    streamMeta["vorbisSetupCrc"] = sub.VorbisSetupCrc.Value.ToString(CultureInfo.InvariantCulture);
                }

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
                    OffsetBytes = sub.SampleDataOffsetInContainer >= 0 ? sub.SampleDataOffsetInContainer : sub.FsbOffsetInContainerLong,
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
                var evtMeta = new Dictionary<string, string>(StringComparer.Ordinal);
                if (evt.EventGuid.HasValue)
                {
                    evtMeta["guid"] = evt.EventGuid.Value.ToString("D");
                }
                if (!string.IsNullOrWhiteSpace(evt.Source))
                {
                    evtMeta["source"] = evt.Source;
                }

                events.Add(new ExternalEventDescriptor
                {
                    Id = evt.Id,
                    Name = evt.Name,
                    Path = evt.Path,
                    StreamIds = evt.LinkedStreamIds,
                    Metadata = evtMeta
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
                FileSizeBytes = sourceSize,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.9,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                CompanionPaths = parsed.CompanionPaths,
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

            using Stream? containerStream = OpenInputStream(input, limits, out _, out string? loadError);
            if (containerStream == null)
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
                var parsed = FmodBankParser.Parse(containerStream, limits, bankFilePath: null, explicitCompanionPaths: null, cancellationToken);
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

            using var outMs = new MemoryStream();
            var output = FmodBankParser.DecodeSubsoundToStream(
                containerStream,
                subsound,
                outMs,
                maxDurationSeconds: options?.MaxDurationSeconds,
                injectSmplLoopChunk: true,
                cancellationToken: cancellationToken);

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

            byte[] outBytes = outMs.ToArray();
            limits.EnsureWithinDecompressedSizeLimit(outBytes.Length, subsound.PayloadSizeBytes, $"FMOD stream {stream.Id}");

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
            int bitsPerSample = output.OutputFormat == "WAV" ? 16 : (stream.BitsPerSample > 0 ? stream.BitsPerSample : 16);
            double duration = output.DurationSeconds > 0 ? output.DurationSeconds : stream.DurationSeconds;

            if (output.OutputFormat == "WAV" && AudioMetadataExporter.TryInspectWav(outBytes, out var wavInfo))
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
                WavBytes = outBytes,
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bitsPerSample,
                DurationSeconds = duration,
                IsTruncated = output.IsTruncated,
                Diagnostics = decodeDiagnostics
            };
        }

        internal static FmodSubsoundInfo? TryBuildSubsoundFromMetadata(ExternalStreamDescriptor stream)
        {
            if (stream.Metadata == null
                || !stream.Metadata.TryGetValue("fsbOffset", out var offStr)
                || !stream.Metadata.TryGetValue("fsbLength", out var lenStr)
                || !stream.Metadata.TryGetValue("subsoundIndex", out var subStr)
                || !stream.Metadata.TryGetValue("codecId", out var codecStr))
            {
                return null;
            }

            if (!long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fsbOffset)
                || !long.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fsbLength)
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

            long sampleDataOffset = -1;
            if (stream.Metadata.TryGetValue("sampleDataOffset", out var sampleOffStr))
            {
                long.TryParse(sampleOffStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out sampleDataOffset);
            }

            uint? vorbisCrc = null;
            if (stream.Metadata.TryGetValue("vorbisSetupCrc", out var crcStr)
                && uint.TryParse(crcStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsedCrc))
            {
                vorbisCrc = parsedCrc;
            }

            return new FmodSubsoundInfo
            {
                Id = stream.Id,
                Name = stream.Name,
                FsbIndex = fsbIdx,
                SubsoundIndex = subIdx,
                FsbOffsetInContainer = (int)Math.Min(fsbOffset, int.MaxValue),
                FsbLength = (int)Math.Min(fsbLength, int.MaxValue),
                FsbOffsetInContainerLong = fsbOffset,
                FsbLengthLong = fsbLength,
                SampleDataOffsetInContainer = sampleDataOffset,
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
                PayloadSizeBytes = stream.SizeBytes,
                VorbisSetupCrc = vorbisCrc
            };
        }

        internal static Stream? OpenInputStream(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            out long length,
            out string? error)
        {
            error = null;
            length = 0;

            if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
            {
                var info = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(info.Length, input.FileName);
                length = info.Length;
                return new FileStream(input.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            }

            if (input.HeaderSignatureBytes.Length > 0)
            {
                limits.EnsureWithinSizeLimit(input.HeaderSignatureBytes.Length, input.FileName);
                length = input.HeaderSignatureBytes.Length;
                return new MemoryStream(input.HeaderSignatureBytes.ToArray(), writable: false);
            }

            error = $"FMOD input file not found: '{input.FilePath}'.";
            return null;
        }

        private static IReadOnlyList<string>? ExtractExplicitCompanions(ExternalDiscoveryInput input)
        {
            if (input.Metadata == null || input.Metadata.Count == 0)
            {
                return null;
            }

            List<string>? list = null;
            if (input.Metadata.TryGetValue("fmod.stringsBankPath", out var sb) && !string.IsNullOrWhiteSpace(sb))
            {
                (list ??= new List<string>(2)).Add(sb);
            }
            if (input.Metadata.TryGetValue("fmod.guidsTxtPath", out var gt) && !string.IsNullOrWhiteSpace(gt))
            {
                (list ??= new List<string>(2)).Add(gt);
            }
            return list;
        }
    }

    internal sealed class FmodResourceExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly FmodAudioModule _module;

        public FmodResourceExporter(FmodAudioModule module)
        {
            _module = module;
        }

        public ExternalExportResult Export(
            ExternalDiscoveryInput input,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(descriptor);

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new ExternalExportResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new ExternalExportOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;
            string fullRoot = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullRoot);

            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            var exportedEntries = new List<ExternalExportedStreamEntry>(descriptor.Streams.Count);
            var diagnostics = new List<ExternalDiagnostic>();

            using Stream? containerStream = FmodAudioModule.OpenInputStream(input, limits, out _, out string? loadError);
            if (containerStream == null)
            {
                return new ExternalExportResult
                {
                    Success = false,
                    OutputDirectory = fullRoot,
                    ErrorMessage = loadError ?? $"FMOD source file not found: '{input.FilePath}'."
                };
            }

            FmodBankParseResult? fallbackParsed = null;

            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stream = descriptor.Streams[i];

                if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
                {
                    string reason = $"Protected stream ({stream.ProtectionStatus}) was not decoded or exported.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = false,
                        SkippedReason = reason
                    });
                    continue;
                }

                if (!stream.IsDecodable || !_module.CanDecodeCodec(stream.Codec))
                {
                    string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                        ? stream.UnsupportedReason
                        : $"Codec '{stream.Codec}' is not decodable.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, reason, stream.Id));
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = false,
                        SkippedReason = reason
                    });
                    continue;
                }

                FmodSubsoundInfo? subsound = FmodAudioModule.TryBuildSubsoundFromMetadata(stream);
                if (subsound == null)
                {
                    fallbackParsed ??= FmodBankParser.Parse(containerStream, limits, bankFilePath: null, explicitCompanionPaths: null, cancellationToken);
                    for (int s = 0; s < fallbackParsed.Subsounds.Count; s++)
                    {
                        if (string.Equals(fallbackParsed.Subsounds[s].Id, stream.Id, StringComparison.Ordinal))
                        {
                            subsound = fallbackParsed.Subsounds[s];
                            break;
                        }
                    }
                }

                if (subsound == null)
                {
                    string reason = $"FMOD stream '{stream.Id}' was not found in container.";
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = false,
                        SkippedReason = reason
                    });
                    continue;
                }

                string ext = subsound.Codec == UnityAudioCodec.Vorbis ? ".ogg" : ".wav";
                string rawStem = !string.IsNullOrWhiteSpace(stream.Name)
                    ? stream.Name
                    : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"stream_{i:D4}");
                string safeFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + ext;
                string targetPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, safeFileName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, safeFileName, reservedPaths, checkExistingOnDisk: true);

                FmodStreamDecodeResult decodeRes;
                try
                {
                    using var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                    decodeRes = FmodBankParser.DecodeSubsoundToStream(
                        containerStream,
                        subsound,
                        outFs,
                        maxDurationSeconds: null,
                        injectSmplLoopChunk: options.InjectWavSmplLoopChunk,
                        cancellationToken: cancellationToken);
                }
                catch
                {
                    TryDeleteQuietly(targetPath);
                    throw;
                }

                if (!decodeRes.Success || decodeRes.BytesWritten <= 0)
                {
                    TryDeleteQuietly(targetPath);
                    string reason = decodeRes.Diagnostic ?? $"Decode failed for stream '{stream.Name}'.";
                    diagnostics.Add(new ExternalDiagnostic("FMOD_DECODE_FAILED", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = false,
                        SkippedReason = reason
                    });
                    continue;
                }

                limits.EnsureWithinDecompressedSizeLimit(decodeRes.BytesWritten, subsound.PayloadSizeBytes, $"FMOD stream {stream.Id}");

                if (!string.IsNullOrWhiteSpace(decodeRes.Diagnostic))
                {
                    diagnostics.Add(new ExternalDiagnostic("FMOD_DECODE_NOTE", ExternalDiagnosticSeverity.Info, decodeRes.Diagnostic, stream.Id));
                }

                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = stream.Id,
                    StreamName = stream.Name,
                    Codec = stream.Codec,
                    Exported = true,
                    OutputPath = targetPath,
                    LoopChunkWritten = decodeRes.SmplChunkWritten,
                    OutputSizeBytes = decodeRes.BytesWritten
                });
            }

            string? metadataSidecarPath = null;
            if (options.WriteMetadataSidecar)
            {
                string baseName = !string.IsNullOrWhiteSpace(descriptor.DisplayName)
                    ? descriptor.DisplayName
                    : Path.GetFileNameWithoutExtension(descriptor.FilePath);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "external_resource";
                }

                string sidecarFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(baseName) + ".metadata.json";
                metadataSidecarPath = options.OverwriteExisting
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
                File.WriteAllText(metadataSidecarPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return new ExternalExportResult
            {
                Success = true,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = metadataSidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics
            };
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
