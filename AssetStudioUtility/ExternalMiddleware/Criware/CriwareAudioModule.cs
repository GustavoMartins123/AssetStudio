#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public sealed class CriwareAudioModule : IExternalMiddlewareModule
    {
        public const string DefaultModuleId = "criware-audio";
        public const string AcbFormatId = "criware.acb";
        public const string AwbFormatId = "criware.awb";
        public const string HcaFormatId = "criware.hca";

        public CriwareAudioModule()
        {
            var detector = new CriwareResourceDetector();
            var reader = new CriwareContainerReader();
            var decoder = new CriwareAudioDecoder();

            Detector = detector;
            ContainerReader = reader;
            AudioDecoder = decoder;
            Previewer = new DefaultExternalResourcePreviewer(decoder);
            Exporter = new DefaultExternalResourceExporter(decoder);
        }

        public string ModuleId => DefaultModuleId;

        public string DisplayName => "CRIWARE Atom Audio (ACB/AWB/HCA)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "CRIWARE Atom Audio (ACB/AWB/HCA)",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed @UTF table parser, AFS2 (.awb) archive reader, ACB cue/waveform inspector, ADX v3/v4 ADPCM decoder, and unencrypted HCA (v1.x/v2.0/v3.0, ciph=0) PCM decoder. No CRIWARE proprietary SDK required; encrypted streams are strictly refused and never decrypted.",
            UsesNativeCode: false);

        public ExternalModuleCapability Capabilities =>
            ExternalModuleCapability.Detection
            | ExternalModuleCapability.ContainerInspection
            | ExternalModuleCapability.AudioDecoding
            | ExternalModuleCapability.AudioPreview
            | ExternalModuleCapability.AudioExport
            | ExternalModuleCapability.MetadataExport;

        public IExternalResourceDetector Detector { get; }
        public IExternalContainerReader ContainerReader { get; }
        public IExternalAudioDecoder AudioDecoder { get; }
        public IExternalResourcePreviewer Previewer { get; }
        public IExternalResourceExporter Exporter { get; }
    }

    internal sealed class CriwareResourceDetector : IExternalResourceDetector
    {
        private static readonly string[] Extensions = { ".acb", ".awb", ".hca" };

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            string ext = string.IsNullOrEmpty(input.Extension)
                ? ExternalDiscoveryInput.NormalizeExtension(input.FilePath)
                : ExternalDiscoveryInput.NormalizeExtension(input.Extension);
            ReadOnlySpan<byte> header = input.HeaderSignatureBytes.Span;

            bool isAfs2Sig = CriAwbReader.IsAfs2Archive(header);
            bool isUtfSig = CriUtfTableReader.IsUtfTable(header);
            bool isHcaSig = CriHcaInspector.IsHcaStream(header);
            bool isAwbExt = ext.Equals(".awb", StringComparison.OrdinalIgnoreCase);
            bool isAcbExt = ext.Equals(".acb", StringComparison.OrdinalIgnoreCase);
            bool isHcaExt = ext.Equals(".hca", StringComparison.OrdinalIgnoreCase);

            if (isAfs2Sig)
            {
                var evidence = new List<string> { "Signature: AFS2" };
                if (isAwbExt)
                {
                    evidence.Add("Extension: .awb");
                }

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.AwbFormatId,
                    DisplayName = "CRIWARE Atom Wave Bank (AWB/AFS2)",
                    Kind = ExternalResourceKind.AudioArchive,
                    Confidence = isAwbExt ? 0.99 : 0.92,
                    MatchedBySignature = true,
                    MatchedByExtension = isAwbExt,
                    Evidence = evidence
                };
            }

            if (isUtfSig && isAcbExt)
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.AcbFormatId,
                    DisplayName = "CRIWARE Atom Cue Sheet (ACB)",
                    Kind = ExternalResourceKind.AudioCueSheet,
                    Confidence = 0.97,
                    MatchedBySignature = true,
                    MatchedByExtension = true,
                    Evidence = new[] { "Signature: @UTF", "Extension: .acb" }
                };
            }

            if (isAcbExt)
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.AcbFormatId,
                    DisplayName = "CRIWARE Atom Cue Sheet (ACB)",
                    Kind = ExternalResourceKind.AudioCueSheet,
                    Confidence = 0.55,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { "Extension: .acb" },
                    Diagnostic = header.Length >= 4
                        ? "File has .acb extension without plain '@UTF' signature (may be encrypted/obfuscated or non-ACB)."
                        : null
                };
            }

            if (isHcaSig || isHcaExt)
            {
                var hcaEvidence = new List<string>(2);
                if (isHcaSig) hcaEvidence.Add("Signature: HCA");
                if (isHcaExt) hcaEvidence.Add("Extension: .hca");

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.HcaFormatId,
                    DisplayName = "CRIWARE High Compression Audio (HCA)",
                    Kind = ExternalResourceKind.AudioStream,
                    Confidence = (isHcaSig, isHcaExt) switch
                    {
                        (true, true) => 0.99,
                        (true, false) => 0.92,
                        (false, true) => 0.55,
                        _ => 0.0
                    },
                    MatchedBySignature = isHcaSig,
                    MatchedByExtension = isHcaExt,
                    Evidence = hcaEvidence,
                    Diagnostic = !isHcaSig && header.Length >= 8
                        ? "File has .hca extension without 'HCA\\0' signature."
                        : null
                };
            }

            if (isAwbExt)
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.AwbFormatId,
                    DisplayName = "CRIWARE Atom Wave Bank (AWB)",
                    Kind = ExternalResourceKind.AudioArchive,
                    Confidence = 0.50,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { "Extension: .awb" },
                    Diagnostic = header.Length >= 4
                        ? "File has .awb extension without 'AFS2' signature."
                        : null
                };
            }

            return ExternalDetectionResult.NoMatch(CriwareAudioModule.DefaultModuleId);
        }
    }

    internal sealed class CriwareContainerReader : IExternalContainerReader
    {
        public ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(limits);

            byte[] fileBytes;
            if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
            {
                var fileInfo = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(fileInfo.Length, input.FileName);
                cancellationToken.ThrowIfCancellationRequested();
                fileBytes = File.ReadAllBytes(input.FilePath);
            }
            else if (input.HeaderSignatureBytes.Length > 0)
            {
                limits.EnsureWithinSizeLimit(input.HeaderSignatureBytes.Length, input.FileName);
                cancellationToken.ThrowIfCancellationRequested();
                fileBytes = input.HeaderSignatureBytes.ToArray();
            }
            else
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = $"CRIWARE resource file does not exist: '{input.FilePath}'."
                };
            }

            if (CriAwbReader.IsAfs2Archive(fileBytes))
            {
                return ReadAwbContainer(input, fileBytes, limits, cancellationToken);
            }

            if (CriUtfTableReader.IsUtfTable(fileBytes))
            {
                return ReadAcbContainer(input, fileBytes, limits, cancellationToken);
            }

            if (CriHcaInspector.IsHcaStream(fileBytes))
            {
                return ReadHcaContainer(input, fileBytes, limits, cancellationToken);
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(input.FilePath);
            if (ext.Equals(".acb", StringComparison.OrdinalIgnoreCase))
            {
                var diag = new ExternalDiagnostic(
                    "CRI_ENCRYPTED_OR_INVALID_UTF",
                    ExternalDiagnosticSeverity.Warning,
                    "ACB file does not begin with a plain '@UTF' signature; it may be encrypted or obfuscated and is not decrypted.",
                    input.FileName);

                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = diag.Message,
                    Diagnostics = new[] { diag }
                };
            }

            return new ExternalContainerReadResult
            {
                Success = false,
                ErrorMessage = $"File '{input.FileName}' is not a supported CRIWARE ACB ('@UTF') or AWB ('AFS2') container."
            };
        }

        private static ExternalContainerReadResult ReadAcbContainer(
            ExternalDiscoveryInput input,
            byte[] fileBytes,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var doc = CriAcbParser.Parse(fileBytes, input.FilePath, limits);

            var diagnostics = new List<ExternalDiagnostic>();
            for (int i = 0; i < doc.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_ACB_NOTICE",
                    ExternalDiagnosticSeverity.Warning,
                    doc.Diagnostics[i],
                    doc.Name));
            }

            var streams = new List<ExternalStreamDescriptor>(doc.Waveforms.Count);
            bool anyEncrypted = false;

            for (int i = 0; i < doc.Waveforms.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wf = doc.Waveforms[i];
                if (wf.DurationSeconds > 0d)
                {
                    limits.EnsureWithinDurationLimit(wf.DurationSeconds, $"CRIWARE waveform #{wf.WaveformIndex}");
                }

                if (wf.IsEncrypted)
                {
                    anyEncrypted = true;
                }

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["waveformIndex"] = wf.WaveformIndex.ToString(),
                    ["encodeType"] = wf.EncodeType.ToString(),
                    ["streamingMode"] = wf.StreamingMode.ToString(),
                    ["memoryAwbId"] = wf.MemoryAwbId.ToString(),
                    ["streamAwbId"] = wf.StreamAwbId.ToString(),
                    ["awbSource"] = wf.AwbSource.ToString(),
                    ["awbEntryIndex"] = wf.AwbEntryIndex.ToString()
                };

                if (!string.IsNullOrEmpty(doc.CompanionAwbPath) && wf.AwbSource == CriAwbSourceKind.ExternalCompanion)
                {
                    meta["companionAwbPath"] = doc.CompanionAwbPath;
                }

                if (wf.CueId.HasValue)
                {
                    meta["cueId"] = wf.CueId.Value.ToString();
                }

                string streamId = $"wf_{wf.WaveformIndex:D4}";
                string streamName = !string.IsNullOrWhiteSpace(wf.CueName)
                    ? wf.CueName
                    : $"{doc.Name}_wf_{wf.WaveformIndex:D4}";

                if (!string.IsNullOrWhiteSpace(wf.Diagnostic))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        wf.IsEncrypted ? "CRI_STREAM_ENCRYPTED" : "CRI_STREAM_INFO",
                        wf.IsEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Info,
                        wf.Diagnostic,
                        streamId));
                }

                streams.Add(new ExternalStreamDescriptor
                {
                    Id = streamId,
                    Name = streamName,
                    Codec = wf.CodecName,
                    Channels = wf.Channels,
                    SampleRate = wf.SampleRate,
                    BitsPerSample = wf.CodecName.Equals("ADX", StringComparison.OrdinalIgnoreCase)
                        || wf.CodecName.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                        || wf.CodecName.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase)
                        ? 16
                        : 0,
                    DurationSeconds = Math.Round(wf.DurationSeconds, 6),
                    SampleCount = wf.SampleCount,
                    IsLooping = wf.HasLoop,
                    LoopStart = wf.LoopStartSample,
                    LoopEnd = wf.LoopEndSample,
                    IsEncrypted = wf.IsEncrypted,
                    IsDecodable = wf.IsDecodable,
                    ProtectionStatus = wf.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = wf.PayloadSize,
                    OffsetBytes = wf.PayloadOffset,
                    UnsupportedReason = wf.IsDecodable ? null : wf.Diagnostic,
                    Metadata = meta
                });
            }

            var events = new List<ExternalEventDescriptor>(doc.Cues.Count);
            for (int i = 0; i < doc.Cues.Count; i++)
            {
                var cue = doc.Cues[i];
                var streamIds = new List<string>(cue.WaveformIndices.Count);
                for (int w = 0; w < cue.WaveformIndices.Count; w++)
                {
                    streamIds.Add($"wf_{cue.WaveformIndices[w]:D4}");
                }

                var cueMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["cueId"] = cue.CueId.ToString(),
                    ["referenceType"] = cue.ReferenceType.ToString(),
                    ["referenceIndex"] = cue.ReferenceIndex.ToString()
                };

                if (cue.LengthMs > 0)
                {
                    cueMeta["lengthMs"] = cue.LengthMs.ToString();
                }

                if (!string.IsNullOrWhiteSpace(cue.UserData))
                {
                    cueMeta["userData"] = cue.UserData;
                }

                events.Add(new ExternalEventDescriptor
                {
                    Id = $"cue_{cue.CueId}",
                    Name = cue.Name,
                    Path = $"{doc.Name}/{cue.Name}",
                    StreamIds = streamIds,
                    Metadata = cueMeta
                });
            }

            var companions = doc.CompanionAwbPath != null
                ? new[] { doc.CompanionAwbPath }
                : Array.Empty<string>();

            var resourceMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["bankName"] = doc.Name,
                ["acbVersion"] = $"0x{doc.Version:X8}",
                ["cueCount"] = doc.Cues.Count.ToString(),
                ["waveformCount"] = doc.Waveforms.Count.ToString(),
                ["hasEmbeddedAwb"] = (doc.EmbeddedAwb != null).ToString(),
                ["hasExternalAwb"] = (doc.ExternalAwb != null).ToString()
            };

            if (doc.EmbeddedAwb != null)
            {
                resourceMeta["embeddedAwbEntries"] = doc.EmbeddedAwb.Entries.Count.ToString();
                if (doc.EmbeddedAwb.HasSubkey)
                {
                    resourceMeta["embeddedAwbSubkey"] = $"0x{doc.EmbeddedAwb.Subkey:X4}";
                }
            }

            if (doc.ExternalAwb != null)
            {
                resourceMeta["externalAwbEntries"] = doc.ExternalAwb.Entries.Count.ToString();
                if (doc.ExternalAwb.HasSubkey)
                {
                    resourceMeta["externalAwbSubkey"] = $"0x{doc.ExternalAwb.Subkey:X4}";
                }
            }

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"criware:acb:{doc.Name}",
                ModuleId = CriwareAudioModule.DefaultModuleId,
                FormatId = CriwareAudioModule.AcbFormatId,
                DisplayName = doc.Name,
                Kind = ExternalResourceKind.AudioCueSheet,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = fileBytes.Length,
                DetectionConfidence = 0.97,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                CompanionPaths = companions,
                Streams = streams,
                Events = events,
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

        private static ExternalContainerReadResult ReadAwbContainer(
            ExternalDiscoveryInput input,
            byte[] fileBytes,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archive = CriAwbReader.Read(fileBytes, limits);

            string bankName = Path.GetFileNameWithoutExtension(input.FilePath);
            var streams = new List<ExternalStreamDescriptor>(archive.Entries.Count);
            var diagnostics = new List<ExternalDiagnostic>();
            bool anyEncrypted = archive.HasSubkey;

            if (archive.HasSubkey)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_AWB_SUBKEY_ENCRYPTED",
                    ExternalDiagnosticSeverity.Warning,
                    $"AFS2 archive declares encryption subkey 0x{archive.Subkey:X4}; encrypted streams will not be decrypted.",
                    bankName));
            }

            for (int i = 0; i < archive.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.Entries[i];
                ReadOnlySpan<byte> payload = CriAwbReader.SliceEntry(fileBytes, entry);

                string codec = entry.DetectedCodec.ToString().ToUpperInvariant();
                int channels = 0;
                int sampleRate = 0;
                int bitsPerSample = 0;
                long sampleCount = 0;
                double duration = 0d;
                bool isLooping = false;
                long? loopStart = null;
                long? loopEnd = null;
                bool isEncrypted = archive.HasSubkey || entry.HasEncryptedHeaderSignature;
                bool isDecodable = false;
                string? unsupportedReason = null;

                if (entry.DetectedCodec == CriInnerCodec.Adx
                    && CriAdxDecoder.TryParseHeader(payload, out var adxHeader, out _)
                    && adxHeader != null)
                {
                    codec = "ADX";
                    channels = adxHeader.ChannelCount;
                    sampleRate = adxHeader.SampleRate;
                    bitsPerSample = 16;
                    sampleCount = adxHeader.TotalSamples;
                    duration = adxHeader.DurationSeconds;
                    isLooping = adxHeader.HasLoop;
                    if (adxHeader.HasLoop)
                    {
                        loopStart = adxHeader.LoopStartSample;
                        loopEnd = adxHeader.LoopEndSample;
                    }

                    isEncrypted |= adxHeader.IsEncrypted;
                    if (isEncrypted)
                    {
                        unsupportedReason = $"CRI ADX stream is encrypted (flags=0x{adxHeader.Flags:X2}, subkey=0x{archive.Subkey:X4}); content protection is respected.";
                    }
                    else if (adxHeader.EncodingType == 3 || adxHeader.EncodingType == 4)
                    {
                        isDecodable = true;
                    }
                    else
                    {
                        unsupportedReason = $"CRI ADX encoding type {adxHeader.EncodingType} is not supported for PCM decoding.";
                    }
                }
                else if (entry.DetectedCodec == CriInnerCodec.Hca
                    && CriHcaInspector.TryInspect(payload, archive.Subkey, out var hcaHeader, out _)
                    && hcaHeader != null)
                {
                    codec = "HCA";
                    channels = hcaHeader.Channels;
                    sampleRate = hcaHeader.SampleRate;
                    bitsPerSample = 16;
                    sampleCount = hcaHeader.SampleCount;
                    duration = hcaHeader.DurationSeconds;
                    isLooping = hcaHeader.HasLoop;
                    if (hcaHeader.HasLoop)
                    {
                        loopStart = hcaHeader.LoopStartSample;
                        loopEnd = hcaHeader.LoopEndSample;
                    }

                    isEncrypted = hcaHeader.IsEncrypted;
                    if (isEncrypted)
                    {
                        isDecodable = false;
                        unsupportedReason = $"CRI HCA stream is encrypted (cipher={hcaHeader.CipherType}, subkey=0x{archive.Subkey:X4}, masked={hcaHeader.HasMaskedHeader}); decoding is skipped without bypassing protection.";
                    }
                    else if (CriHcaDecoder.CanDecode(hcaHeader, payload, out string? hcaCanDiag))
                    {
                        isDecodable = true;
                        unsupportedReason = null;
                    }
                    else
                    {
                        isDecodable = false;
                        unsupportedReason = hcaCanDiag ?? "CRI HCA header metadata extracted; stream payload cannot be decoded.";
                    }
                }
                else if (entry.DetectedCodec == CriInnerCodec.Wav
                    && AudioMetadataExporter.TryInspectWav(payload, out var wavInfo))
                {
                    codec = "WAV";
                    channels = wavInfo.Channels;
                    sampleRate = wavInfo.SampleRate;
                    bitsPerSample = wavInfo.BitsPerSample;
                    sampleCount = wavInfo.SampleCount;
                    duration = wavInfo.DurationSeconds;
                    isLooping = wavInfo.HasSmplChunk && wavInfo.LoopStartSample.HasValue && wavInfo.LoopEndSample.HasValue;
                    loopStart = wavInfo.LoopStartSample;
                    loopEnd = wavInfo.LoopEndSample;
                    isDecodable = !isEncrypted;
                }
                else
                {
                    unsupportedReason = $"AFS2 sub-file codec '{codec}' is not decodable to PCM.";
                }

                if (duration > 0d)
                {
                    limits.EnsureWithinDurationLimit(duration, $"CRIWARE AWB entry #{entry.Index}");
                }

                if (isEncrypted)
                {
                    anyEncrypted = true;
                }

                string streamId = $"awb_{entry.Id:D4}";
                if (!string.IsNullOrWhiteSpace(unsupportedReason))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        isEncrypted ? "CRI_STREAM_ENCRYPTED" : "CRI_STREAM_INFO",
                        isEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Info,
                        unsupportedReason,
                        streamId));
                }

                var entryMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["awbEntryId"] = entry.Id.ToString(),
                    ["awbEntryIndex"] = entry.Index.ToString(),
                    ["awbSource"] = "StandaloneAwb"
                };

                streams.Add(new ExternalStreamDescriptor
                {
                    Id = streamId,
                    Name = $"{bankName}_{entry.Id:D4}",
                    Codec = codec,
                    Channels = channels,
                    SampleRate = sampleRate,
                    BitsPerSample = bitsPerSample,
                    DurationSeconds = Math.Round(duration, 6),
                    SampleCount = sampleCount,
                    IsLooping = isLooping,
                    LoopStart = loopStart,
                    LoopEnd = loopEnd,
                    IsEncrypted = isEncrypted,
                    IsDecodable = isDecodable,
                    ProtectionStatus = isEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = entry.Size,
                    OffsetBytes = entry.Offset,
                    UnsupportedReason = unsupportedReason,
                    Metadata = entryMeta
                });
            }

            var resourceMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["afs2Version"] = archive.Version.ToString(),
                ["offsetFieldSize"] = archive.OffsetFieldSize.ToString(),
                ["idFieldSize"] = archive.IdFieldSize.ToString(),
                ["alignment"] = archive.Alignment.ToString(),
                ["subkey"] = $"0x{archive.Subkey:X4}",
                ["entryCount"] = archive.Entries.Count.ToString()
            };

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"criware:awb:{bankName}",
                ModuleId = CriwareAudioModule.DefaultModuleId,
                FormatId = CriwareAudioModule.AwbFormatId,
                DisplayName = bankName,
                Kind = ExternalResourceKind.AudioArchive,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = fileBytes.Length,
                DetectionConfidence = 0.99,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = streams,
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

        private static ExternalContainerReadResult ReadHcaContainer(
            ExternalDiscoveryInput input,
            byte[] fileBytes,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!CriHcaInspector.TryInspect(fileBytes, awbSubkey: 0, out var hcaHeader, out string? inspectDiag) || hcaHeader == null)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = inspectDiag ?? "Input is not a valid CRIWARE HCA stream."
                };
            }

            if (hcaHeader.DurationSeconds > 0d)
            {
                limits.EnsureWithinDurationLimit(hcaHeader.DurationSeconds, input.FileName);
            }

            string stem = !string.IsNullOrWhiteSpace(input.FileName)
                ? Path.GetFileNameWithoutExtension(input.FileName)
                : "criware_hca";

            bool isEncrypted = hcaHeader.IsEncrypted;
            bool isDecodable = false;
            string? unsupportedReason = null;
            if (isEncrypted)
            {
                unsupportedReason = $"CRI HCA stream is encrypted (cipher={hcaHeader.CipherType}, masked={hcaHeader.HasMaskedHeader}); decoding is skipped without bypassing protection.";
            }
            else if (CriHcaDecoder.CanDecode(hcaHeader, fileBytes, out string? canDiag))
            {
                isDecodable = true;
            }
            else
            {
                unsupportedReason = canDiag ?? "CRI HCA header metadata extracted; stream payload cannot be decoded.";
            }

            var diagnostics = new List<ExternalDiagnostic>();
            if (!string.IsNullOrWhiteSpace(unsupportedReason))
            {
                diagnostics.Add(new ExternalDiagnostic(
                    isEncrypted ? "CRI_STREAM_ENCRYPTED" : "CRI_STREAM_INFO",
                    isEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Info,
                    unsupportedReason,
                    $"hca_{stem}"));
            }

            var streamMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["awbSource"] = "StandaloneHca",
                ["hcaVersion"] = $"{hcaHeader.VersionMajor}.{hcaHeader.VersionMinor:D2}",
                ["cipherType"] = hcaHeader.CipherType.ToString(),
                ["frameSize"] = hcaHeader.FrameSize.ToString(),
                ["frameCount"] = hcaHeader.FrameCount.ToString()
            };

            var stream = new ExternalStreamDescriptor
            {
                Id = $"hca_{stem}",
                Name = stem,
                Codec = "HCA",
                Channels = hcaHeader.Channels,
                SampleRate = hcaHeader.SampleRate,
                BitsPerSample = 16,
                DurationSeconds = Math.Round(hcaHeader.DurationSeconds, 6),
                SampleCount = hcaHeader.SampleCount,
                IsLooping = hcaHeader.HasLoop,
                LoopStart = hcaHeader.HasLoop ? hcaHeader.LoopStartSample : null,
                LoopEnd = hcaHeader.HasLoop ? hcaHeader.LoopEndSample : null,
                IsEncrypted = isEncrypted,
                IsDecodable = isDecodable,
                ProtectionStatus = isEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                SizeBytes = fileBytes.Length,
                OffsetBytes = 0,
                UnsupportedReason = unsupportedReason,
                Metadata = streamMeta
            };

            var resMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["containerKind"] = "CriHca",
                ["hcaVersion"] = $"{hcaHeader.VersionMajor}.{hcaHeader.VersionMinor:D2}",
                ["cipherType"] = hcaHeader.CipherType.ToString(),
                ["frameSize"] = hcaHeader.FrameSize.ToString()
            };

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"criware:hca:{stem}",
                ModuleId = CriwareAudioModule.DefaultModuleId,
                FormatId = CriwareAudioModule.HcaFormatId,
                DisplayName = stem,
                Kind = ExternalResourceKind.AudioStream,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = fileBytes.Length,
                DetectionConfidence = 0.99,
                IsEncrypted = isEncrypted,
                ProtectionStatus = isEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = new[] { stream },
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
    }

    internal sealed class CriwareAudioDecoder : IExternalAudioDecoder
    {
        public bool CanDecodeCodec(string codec)
        {
            return codec.Equals("ADX", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("WAV", StringComparison.OrdinalIgnoreCase);
        }

        public ExternalDecodeResult DecodeStream(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(stream);

            var limits = options?.Limits ?? ExternalResourceLimits.Default;

            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                string message = $"CRIWARE stream '{stream.Name}' is encrypted/protected ({stream.ProtectionStatus}); decoding is skipped without bypassing protection.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = message,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("CRI_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, message, stream.Id)
                    }
                };
            }

            if (!CanDecodeCodec(stream.Codec))
            {
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"CRIWARE codec '{stream.Codec}' is not decodable by the pure-managed CRIWARE module.";
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("CRI_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, reason, stream.Id)
                    }
                };
            }

            cancellationToken.ThrowIfCancellationRequested();

            byte[]? payload = LoadStreamPayload(input, stream, limits, out string? loadError);
            if (payload == null || payload.Length == 0)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = loadError ?? $"Failed to locate audio payload for stream '{stream.Name}'."
                };
            }

            if (stream.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase))
            {
                double? maxDuration = options?.MaxDurationSeconds;
                if (limits.MaxMediaDurationSeconds > 0d)
                {
                    maxDuration = maxDuration.HasValue
                        ? Math.Min(maxDuration.Value, limits.MaxMediaDurationSeconds)
                        : limits.MaxMediaDurationSeconds;
                }

                var decoded = CriAdxDecoder.DecodeToWav(
                    payload,
                    maxDurationSeconds: maxDuration,
                    maxOutputBytes: limits.MaxDecompressedBytes > 0 ? limits.MaxDecompressedBytes : null,
                    embedSmplLoopChunk: true);

                if (!decoded.Success || decoded.Header == null)
                {
                    bool encrypted = decoded.Header?.IsEncrypted == true;
                    return new ExternalDecodeResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        IsProtectedOrEncrypted = encrypted,
                        ErrorMessage = decoded.Diagnostic ?? "CRI ADX decode failed.",
                        Diagnostics = new[]
                        {
                            new ExternalDiagnostic(
                                encrypted ? "CRI_DECODE_PROTECTED" : "CRI_ADX_DECODE_ERROR",
                                encrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Error,
                                decoded.Diagnostic ?? "CRI ADX decode failed.",
                                stream.Id)
                        }
                    };
                }

                limits.EnsureWithinDecompressedSizeLimit(decoded.WavBytes.Length, payload.Length, stream.Name);
                double decodedDuration = decoded.Header.SampleRate > 0
                    ? (double)decoded.DecodedSamplesPerChannel / decoded.Header.SampleRate
                    : 0d;

                return new ExternalDecodeResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    WavBytes = decoded.WavBytes,
                    SampleRate = decoded.Header.SampleRate,
                    Channels = decoded.Header.ChannelCount,
                    BitsPerSample = 16,
                    DurationSeconds = Math.Round(decodedDuration, 6),
                    IsTruncated = decoded.DecodedSamplesPerChannel < decoded.Header.TotalSamples
                };
            }

            if (stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase))
            {
                double? maxDuration = options?.MaxDurationSeconds;
                if (limits.MaxMediaDurationSeconds > 0d)
                {
                    maxDuration = maxDuration.HasValue
                        ? Math.Min(maxDuration.Value, limits.MaxMediaDurationSeconds)
                        : limits.MaxMediaDurationSeconds;
                }

                var decoded = CriHcaDecoder.DecodeToWav(
                    payload,
                    awbSubkey: 0,
                    maxDurationSeconds: maxDuration,
                    maxOutputBytes: limits.MaxDecompressedBytes > 0 ? limits.MaxDecompressedBytes : null,
                    embedSmplLoopChunk: true);

                if (!decoded.Success || decoded.Header == null)
                {
                    bool encrypted = decoded.IsProtectedOrEncrypted || decoded.Header?.IsEncrypted == true;
                    return new ExternalDecodeResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        IsProtectedOrEncrypted = encrypted,
                        ErrorMessage = decoded.Diagnostic ?? "CRI HCA decode failed.",
                        Diagnostics = new[]
                        {
                            new ExternalDiagnostic(
                                encrypted ? "CRI_DECODE_PROTECTED" : "CRI_HCA_DECODE_ERROR",
                                encrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Error,
                                decoded.Diagnostic ?? "CRI HCA decode failed.",
                                stream.Id)
                        }
                    };
                }

                limits.EnsureWithinDecompressedSizeLimit(decoded.WavBytes.Length, payload.Length, stream.Name);
                double decodedDuration = decoded.Header.SampleRate > 0
                    ? (double)decoded.DecodedSamplesPerChannel / decoded.Header.SampleRate
                    : 0d;

                return new ExternalDecodeResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    WavBytes = decoded.WavBytes,
                    SampleRate = decoded.Header.SampleRate,
                    Channels = decoded.Header.Channels,
                    BitsPerSample = 16,
                    DurationSeconds = Math.Round(decodedDuration, 6),
                    IsTruncated = decoded.DecodedSamplesPerChannel < decoded.Header.SampleCount
                };
            }

            if (stream.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase)
                && AudioMetadataExporter.TryInspectWav(payload, out var wavInfo))
            {
                return new ExternalDecodeResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    WavBytes = payload,
                    SampleRate = wavInfo.SampleRate,
                    Channels = wavInfo.Channels,
                    BitsPerSample = wavInfo.BitsPerSample,
                    DurationSeconds = wavInfo.DurationSeconds
                };
            }

            return new ExternalDecodeResult
            {
                Success = false,
                StreamId = stream.Id,
                ErrorMessage = $"Payload for stream '{stream.Name}' could not be decoded as '{stream.Codec}'."
            };
        }

        private static byte[]? LoadStreamPayload(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalResourceLimits limits,
            out string? error)
        {
            error = null;
            if (stream.SizeBytes <= 0 || stream.OffsetBytes < 0)
            {
                error = $"Stream '{stream.Name}' has no valid payload slice (offset={stream.OffsetBytes}, size={stream.SizeBytes}).";
                return null;
            }

            limits.EnsureWithinSizeLimit(stream.SizeBytes, stream.Name);

            stream.Metadata.TryGetValue("awbSource", out string? awbSource);

            if (string.Equals(awbSource, nameof(CriAwbSourceKind.Embedded), StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(input.FilePath) || !File.Exists(input.FilePath))
                {
                    error = $"ACB source file not found: '{input.FilePath}'.";
                    return null;
                }

                var fileInfo = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(fileInfo.Length, input.FileName);
                byte[] acbBytes = File.ReadAllBytes(input.FilePath);
                var rootTable = CriUtfTableReader.Read(acbBytes, limits, currentDepth: 0);
                if (rootTable.Rows.Count == 0 || !rootTable.Rows[0].TryGetBytes("AwbFile", out byte[] embeddedAwb))
                {
                    error = "ACB file does not contain an embedded AwbFile payload.";
                    return null;
                }

                if (stream.OffsetBytes + stream.SizeBytes > embeddedAwb.Length)
                {
                    error = "Embedded AWB payload slice is out of bounds.";
                    return null;
                }

                byte[] slice = new byte[(int)stream.SizeBytes];
                Buffer.BlockCopy(embeddedAwb, (int)stream.OffsetBytes, slice, 0, slice.Length);
                return slice;
            }

            string targetFile = input.FilePath;
            if (string.Equals(awbSource, nameof(CriAwbSourceKind.ExternalCompanion), StringComparison.OrdinalIgnoreCase)
                && stream.Metadata.TryGetValue("companionAwbPath", out string? companionPath)
                && !string.IsNullOrWhiteSpace(companionPath))
            {
                targetFile = companionPath;
            }

            if (string.IsNullOrWhiteSpace(targetFile) || !File.Exists(targetFile))
            {
                if (input.HeaderSignatureBytes.Length > 0
                    && stream.OffsetBytes >= 0
                    && stream.OffsetBytes + stream.SizeBytes <= input.HeaderSignatureBytes.Length)
                {
                    return input.HeaderSignatureBytes.Slice((int)stream.OffsetBytes, (int)stream.SizeBytes).ToArray();
                }

                error = $"AWB source file not found: '{targetFile}'.";
                return null;
            }

            var targetInfo = new FileInfo(targetFile);
            limits.EnsureWithinSizeLimit(targetInfo.Length, Path.GetFileName(targetFile));
            if (stream.OffsetBytes + stream.SizeBytes > targetInfo.Length)
            {
                error = $"Stream slice ({stream.OffsetBytes}..{stream.OffsetBytes + stream.SizeBytes}) exceeds file length ({targetInfo.Length}).";
                return null;
            }

            byte[] buffer = new byte[(int)stream.SizeBytes];
            using var fs = new FileStream(targetFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(stream.OffsetBytes, SeekOrigin.Begin);
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int n = fs.Read(buffer, totalRead, buffer.Length - totalRead);
                if (n <= 0)
                {
                    break;
                }

                totalRead += n;
            }

            if (totalRead < buffer.Length)
            {
                error = $"Unexpected end of file while reading stream '{stream.Name}'.";
                return null;
            }

            return buffer;
        }
    }
}
