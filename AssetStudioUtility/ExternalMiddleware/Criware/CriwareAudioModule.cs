#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public sealed class CriwareAudioModule : IExternalMiddlewareModule
    {
        public const string DefaultModuleId = "criware-audio";
        public const string AcbFormatId = "criware.acb";
        public const string AwbFormatId = "criware.awb";
        public const string HcaFormatId = "criware.hca";
        public const string CpkFormatId = "criware.cpk";

        public CriwareAudioModule()
        {
            var detector = new CriwareResourceDetector();
            var reader = new CriwareContainerReader(this);
            var decoder = new CriwareAudioDecoder(this);

            Detector = detector;
            ContainerReader = reader;
            AudioDecoder = decoder;
            Previewer = new CriwareResourcePreviewer(this, decoder);
            Exporter = new CriwareResourceExporter(this, decoder);
        }

        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; set; }

        public string ModuleId => DefaultModuleId;

        public string DisplayName => "CRIWARE Atom Audio & Archives (ACB/AWB/HCA/CPK)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "CRIWARE Atom Audio & Archives (ACB/AWB/HCA/CPK)",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# streaming @UTF table parser, CPK archive reader with XOR @UTF and streaming CRILAYLA decompression, AFS2 (.awb) archive reader, ACB cue/waveform inspector, ADX v3/v4 ADPCM decoder, and HCA (v1.x/v2.0/v3.0) PCM decoder with opt-in user-supplied decryption key support. No CRIWARE proprietary SDK required; encrypted streams are strictly refused unless the user explicitly provides a decryption key.",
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
        private static readonly string[] Extensions = { ".acb", ".awb", ".hca", ".cpk" };

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            string ext = string.IsNullOrEmpty(input.Extension)
                ? ExternalDiscoveryInput.NormalizeExtension(input.FilePath)
                : ExternalDiscoveryInput.NormalizeExtension(input.Extension);
            ReadOnlySpan<byte> header = input.HeaderSignatureBytes.Span;

            bool isCpkSig = CriwareCpkArchiveReader.IsCpkArchive(header);
            bool isAfs2Sig = CriAwbReader.IsAfs2Archive(header);
            bool isUtfSig = CriUtfTableReader.IsUtfTable(header);
            bool isHcaSig = CriHcaInspector.IsHcaStream(header);
            bool isCpkExt = ext.Equals(".cpk", StringComparison.OrdinalIgnoreCase);
            bool isAwbExt = ext.Equals(".awb", StringComparison.OrdinalIgnoreCase);
            bool isAcbExt = ext.Equals(".acb", StringComparison.OrdinalIgnoreCase);
            bool isHcaExt = ext.Equals(".hca", StringComparison.OrdinalIgnoreCase);

            if (isCpkSig || isCpkExt)
            {
                var cpkEvidence = new List<string>(2);
                if (isCpkSig) cpkEvidence.Add("Signature: CPK ");
                if (isCpkExt) cpkEvidence.Add("Extension: .cpk");

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = CriwareAudioModule.DefaultModuleId,
                    FormatId = CriwareAudioModule.CpkFormatId,
                    DisplayName = "CRIWARE Packed File Archive (CPK)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = (isCpkSig, isCpkExt) switch
                    {
                        (true, true) => 0.99,
                        (true, false) => 0.94,
                        (false, true) => 0.55,
                        _ => 0.0
                    },
                    MatchedBySignature = isCpkSig,
                    MatchedByExtension = isCpkExt,
                    Evidence = cpkEvidence,
                    Diagnostic = !isCpkSig && header.Length >= 4
                        ? "File has .cpk extension without 'CPK ' signature."
                        : null
                };
            }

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
        private readonly CriwareAudioModule _module;

        public CriwareContainerReader(CriwareAudioModule module)
        {
            _module = module;
        }

        public ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(limits);

            Stream? stream = null;
            long fileSize = 0;

            try
            {
                if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
                {
                    var fileInfo = new FileInfo(input.FilePath);
                    limits.EnsureWithinSizeLimit(fileInfo.Length, input.FileName);
                    cancellationToken.ThrowIfCancellationRequested();
                    stream = new FileStream(
                        input.FilePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: 65536,
                        FileOptions.RandomAccess);
                    fileSize = stream.Length;
                }
                else if (input.HeaderSignatureBytes.Length > 0)
                {
                    limits.EnsureWithinSizeLimit(input.HeaderSignatureBytes.Length, input.FileName);
                    cancellationToken.ThrowIfCancellationRequested();
                    stream = new ReadOnlyMemoryStream(input.HeaderSignatureBytes);
                    fileSize = stream.Length;
                }
                else
                {
                    return new ExternalContainerReadResult
                    {
                        Success = false,
                        ErrorMessage = $"CRIWARE resource file does not exist: '{input.FilePath}'."
                    };
                }

                Span<byte> probe = stackalloc byte[16];
                int probeRead = stream.Read(probe);
                ReadOnlySpan<byte> probeSpan = probe.Slice(0, probeRead);
                stream.Seek(0, SeekOrigin.Begin);

                if (CriwareCpkArchiveReader.IsCpkArchive(probeSpan))
                {
                    return ReadCpkContainer(input, stream, fileSize, limits, cancellationToken);
                }

                if (CriAwbReader.IsAfs2Archive(probeSpan))
                {
                    return ReadAwbContainer(input, stream, fileSize, limits, _module.KeyProfiles, cancellationToken);
                }

                if (CriUtfTableReader.IsUtfTable(probeSpan))
                {
                    return ReadAcbContainer(input, stream, fileSize, limits, _module.KeyProfiles, cancellationToken);
                }

                if (CriHcaInspector.IsHcaStream(probeSpan))
                {
                    return ReadHcaContainer(input, stream, fileSize, limits, _module.KeyProfiles, cancellationToken);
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
                    ErrorMessage = $"File '{input.FileName}' is not a supported CRIWARE ACB ('@UTF'), AWB ('AFS2'), HCA, or CPK ('CPK ') container."
                };
            }
            finally
            {
                stream?.Dispose();
            }
        }

        private static ExternalContainerReadResult ReadCpkContainer(
            ExternalDiscoveryInput input,
            Stream stream,
            long fileSize,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archive = CriwareCpkArchiveReader.Read(stream, limits, cancellationToken);

            var diagnostics = new List<ExternalDiagnostic>(archive.Diagnostics.Count);
            for (int i = 0; i < archive.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_CPK_NOTICE",
                    ExternalDiagnosticSeverity.Warning,
                    archive.Diagnostics[i],
                    input.FileName));
            }

            var entries = new List<ExternalStreamDescriptor>(archive.Entries.Count);
            for (int i = 0; i < archive.Entries.Count; i++)
            {
                var e = archive.Entries[i];
                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["cpkEntryIndex"] = e.Index.ToString(CultureInfo.InvariantCulture),
                    ["cpkEntryId"] = e.Id.ToString(CultureInfo.InvariantCulture),
                    ["cpkFullPath"] = e.FullPath,
                    ["cpkDirectory"] = e.Directory,
                    ["cpkFileName"] = e.FileName,
                    ["cpkFileSize"] = e.FileSize.ToString(CultureInfo.InvariantCulture),
                    ["cpkExtractSize"] = e.ExtractSize.ToString(CultureInfo.InvariantCulture),
                    ["cpkIsCompressed"] = e.IsCompressed ? "true" : "false",
                    ["cpkNestedKind"] = e.NestedKind.ToString()
                };
                if (!string.IsNullOrEmpty(e.UserString)) meta["cpkUserString"] = e.UserString;
                if (!string.IsNullOrEmpty(e.LocalDir)) meta["cpkLocalDir"] = e.LocalDir;

                string codecLabel = e.IsCompressed
                    ? (e.NestedKind != CriCpkNestedKind.None ? $"CRILAYLA/{e.NestedKind}" : "CRILAYLA")
                    : (e.NestedKind != CriCpkNestedKind.None ? e.NestedKind.ToString().ToUpperInvariant() : "RAW");

                entries.Add(new ExternalStreamDescriptor
                {
                    Id = $"cpk_{e.Index:D4}_{e.Id}",
                    Name = e.FullPath,
                    Codec = codecLabel,
                    IsEncrypted = false,
                    IsDecodable = true,
                    ProtectionStatus = ExternalProtectionStatus.None,
                    SizeBytes = e.FileSize,
                    OffsetBytes = e.Offset,
                    Metadata = meta
                });
            }

            var containerMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["cpkEntryCount"] = archive.Entries.Count.ToString(CultureInfo.InvariantCulture),
                ["cpkAlign"] = archive.Align.ToString(CultureInfo.InvariantCulture),
                ["cpkMode"] = archive.CpkMode.ToString(CultureInfo.InvariantCulture),
                ["cpkContentOffset"] = archive.ContentOffset.ToString(CultureInfo.InvariantCulture),
                ["cpkTocOffset"] = archive.TocOffset.ToString(CultureInfo.InvariantCulture),
                ["cpkItocOffset"] = archive.ItocOffset.ToString(CultureInfo.InvariantCulture),
                ["cpkHeaderXorEncrypted"] = archive.HeaderWasXorEncrypted ? "true" : "false",
                ["cpkTocXorEncrypted"] = archive.TocWasXorEncrypted ? "true" : "false",
                ["cpkItocXorEncrypted"] = archive.ItocWasXorEncrypted ? "true" : "false"
            };
            if (archive.GroupCount > 0)
            {
                containerMeta["cpkGroupCount"] = archive.GroupCount.ToString(CultureInfo.InvariantCulture);
            }

            string displayName = !string.IsNullOrWhiteSpace(input.FileName)
                ? Path.GetFileNameWithoutExtension(input.FileName)
                : "CriwareArchive";

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"criware.cpk:{input.RelativePath ?? input.FilePath}",
                ModuleId = CriwareAudioModule.DefaultModuleId,
                FormatId = CriwareAudioModule.CpkFormatId,
                DisplayName = displayName,
                Kind = ExternalResourceKind.Container,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = fileSize,
                DetectionConfidence = 0.99,
                IsEncrypted = false,
                ProtectionStatus = ExternalProtectionStatus.None,
                Streams = entries,
                Metadata = containerMeta,
                Diagnostics = diagnostics
            };

            return new ExternalContainerReadResult
            {
                Success = true,
                Resource = descriptor,
                Diagnostics = diagnostics
            };
        }

        private static ExternalContainerReadResult ReadAcbContainer(
            ExternalDiscoveryInput input,
            Stream stream,
            long fileSize,
            ExternalResourceLimits limits,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var doc = CriAcbParser.Parse(stream, input.FilePath, limits, cancellationToken);
            var hcaCandidates = keyProfiles?.ResolveCriwareHcaKeys(!string.IsNullOrWhiteSpace(input.FilePath) ? input.FilePath : (!string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FileName));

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

                if (wf.AwbSubkey != 0)
                {
                    meta["awbSubkey"] = wf.AwbSubkey.ToString(CultureInfo.InvariantCulture);
                }

                if (wf.AwbSource == CriAwbSourceKind.Embedded && doc.EmbeddedAwbFileOffset >= 0)
                {
                    meta["embeddedAwbFileOffset"] = doc.EmbeddedAwbFileOffset.ToString(CultureInfo.InvariantCulture);
                    meta["embeddedAwbFileSize"] = doc.EmbeddedAwbFileSize.ToString(CultureInfo.InvariantCulture);
                }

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

                bool isStreamEncrypted = wf.IsEncrypted;
                bool isStreamDecodable = wf.IsDecodable;
                string? streamDiag = wf.Diagnostic;

                bool isHcaWaveform = wf.CodecName.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                    || wf.CodecName.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);

                if (isStreamEncrypted && isHcaWaveform && hcaCandidates != null && hcaCandidates.Count > 0)
                {
                    var probeDescriptor = new ExternalStreamDescriptor
                    {
                        Id = streamId,
                        Name = streamName,
                        Codec = wf.CodecName,
                        OffsetBytes = wf.PayloadOffset,
                        SizeBytes = wf.PayloadSize,
                        Metadata = meta
                    };

                    if (CriwareStreamHelpers.TryOpenStreamSlice(input, probeDescriptor, limits, out Stream? hcaSlice, out IDisposable? sliceOwner, out _)
                        && hcaSlice != null)
                    {
                        using (sliceOwner)
                        using (hcaSlice)
                        {
                            if (CriHcaInspector.TryInspect(hcaSlice, wf.AwbSubkey, out var wfHcaHeader, out _)
                                && wfHcaHeader != null
                                && CriHcaDecoder.TryResolveMatchingKeyProfile(
                                    wfHcaHeader,
                                    hcaSlice,
                                    wf.AwbSubkey,
                                    hcaCandidates,
                                    out var matchedProfile,
                                    out _,
                                    out ushort matchedSubkey,
                                    out _))
                            {
                                isStreamEncrypted = false;
                                isStreamDecodable = true;
                                streamDiag = null;
                                meta["hcaDecryptedWithProfile"] = matchedProfile?.Name ?? "profile";
                                if (matchedSubkey != 0)
                                {
                                    meta["awbSubkey"] = matchedSubkey.ToString(CultureInfo.InvariantCulture);
                                }
                            }
                        }
                    }
                }

                if (isStreamEncrypted)
                {
                    anyEncrypted = true;
                }

                if (!string.IsNullOrWhiteSpace(streamDiag))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        isStreamEncrypted ? "CRI_STREAM_ENCRYPTED" : "CRI_STREAM_INFO",
                        isStreamEncrypted ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Info,
                        streamDiag,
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
                    IsEncrypted = isStreamEncrypted,
                    IsDecodable = isStreamDecodable,
                    ProtectionStatus = isStreamEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = wf.PayloadSize,
                    OffsetBytes = wf.PayloadOffset,
                    UnsupportedReason = isStreamDecodable ? null : streamDiag,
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

            if (doc.EmbeddedAwbFileOffset >= 0)
            {
                resourceMeta["embeddedAwbFileOffset"] = doc.EmbeddedAwbFileOffset.ToString(CultureInfo.InvariantCulture);
            }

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
                FileSizeBytes = fileSize,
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
            Stream stream,
            long fileSize,
            ExternalResourceLimits limits,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archive = CriAwbReader.Read(stream, limits, cancellationToken);
            var hcaCandidates = keyProfiles?.ResolveCriwareHcaKeys(!string.IsNullOrWhiteSpace(input.FilePath) ? input.FilePath : (!string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FileName));

            string bankName = Path.GetFileNameWithoutExtension(input.FilePath);
            var streams = new List<ExternalStreamDescriptor>(archive.Entries.Count);
            var diagnostics = new List<ExternalDiagnostic>();
            bool anyEncrypted = false;

            if (archive.HasSubkey && (hcaCandidates == null || hcaCandidates.Count == 0))
            {
                anyEncrypted = true;
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_AWB_SUBKEY_ENCRYPTED",
                    ExternalDiagnosticSeverity.Warning,
                    $"AFS2 archive declares encryption subkey 0x{archive.Subkey:X4}; supply a matching 64-bit CRIWARE HCA key profile to decrypt.",
                    bankName));
            }

            for (int i = 0; i < archive.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.Entries[i];
                using var entrySub = new SubStream(stream, entry.Offset, entry.Size, leaveOpen: true);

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
                    && CriAdxDecoder.TryParseHeader(entrySub, out var adxHeader, out _)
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
                    && CriHcaInspector.TryInspect(entrySub, archive.Subkey, out var hcaHeader, out _)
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
                        entrySub.Seek(0, SeekOrigin.Begin);
                        if (hcaCandidates != null && hcaCandidates.Count > 0
                            && CriHcaDecoder.TryResolveMatchingKeyProfile(
                                hcaHeader,
                                entrySub,
                                archive.Subkey,
                                hcaCandidates,
                                out _,
                                out _,
                                out _,
                                out string? keyErr))
                        {
                            isEncrypted = false;
                            isDecodable = true;
                            unsupportedReason = null;
                        }
                        else
                        {
                            isDecodable = false;
                            unsupportedReason = hcaCandidates != null && hcaCandidates.Count > 0
                                ? $"Encrypted HCA requires matching 64-bit key profile (cipher={hcaHeader.CipherType}, subkey=0x{archive.Subkey:X4})."
                                : $"Encrypted HCA requires matching 64-bit key profile (cipher={hcaHeader.CipherType}, subkey=0x{archive.Subkey:X4}, masked={hcaHeader.HasMaskedHeader}).";
                        }
                    }
                    else
                    {
                        entrySub.Seek(0, SeekOrigin.Begin);
                        if (CriHcaDecoder.CanDecode(hcaHeader, entrySub, out string? hcaCanDiag))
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
                }
                else if (entry.DetectedCodec == CriInnerCodec.Wav
                    && CriwareStreamHelpers.TryInspectWavHeader(
                        entrySub,
                        out int wavRate,
                        out int wavCh,
                        out int wavBits,
                        out long wavSamples,
                        out double wavDuration,
                        out bool wavHasSmpl,
                        out long? wavLoopStart,
                        out long? wavLoopEnd))
                {
                    codec = "WAV";
                    channels = wavCh;
                    sampleRate = wavRate;
                    bitsPerSample = wavBits;
                    sampleCount = wavSamples;
                    duration = wavDuration;
                    isLooping = wavHasSmpl && wavLoopStart.HasValue && wavLoopEnd.HasValue;
                    loopStart = wavLoopStart;
                    loopEnd = wavLoopEnd;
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

                if (archive.Subkey != 0)
                {
                    entryMeta["awbSubkey"] = archive.Subkey.ToString(CultureInfo.InvariantCulture);
                }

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
                FileSizeBytes = fileSize,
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
            Stream stream,
            long fileSize,
            ExternalResourceLimits limits,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!CriHcaInspector.TryInspect(stream, awbSubkey: 0, out var hcaHeader, out string? inspectDiag) || hcaHeader == null)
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

            var hcaCandidates = keyProfiles?.ResolveCriwareHcaKeys(!string.IsNullOrWhiteSpace(input.FilePath) ? input.FilePath : (!string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FileName));
            string? matchedProfileName = null;
            ushort matchedSubkey = 0;

            bool isEncrypted = hcaHeader.IsEncrypted;
            bool isDecodable = false;
            string? unsupportedReason = null;
            if (isEncrypted)
            {
                stream.Seek(0, SeekOrigin.Begin);
                if (hcaCandidates != null && hcaCandidates.Count > 0
                    && CriHcaDecoder.TryResolveMatchingKeyProfile(
                        hcaHeader,
                        stream,
                        containerSubkey: 0,
                        hcaCandidates,
                        out var matchedProfile,
                        out _,
                        out matchedSubkey,
                        out string? profileDiag))
                {
                    isEncrypted = false;
                    isDecodable = true;
                    matchedProfileName = matchedProfile?.Name;
                }
                else
                {
                    unsupportedReason = $"Encrypted HCA requires matching 64-bit key profile (cipher={hcaHeader.CipherType}, masked={hcaHeader.HasMaskedHeader}).";
                }
            }
            else
            {
                stream.Seek(0, SeekOrigin.Begin);
                if (CriHcaDecoder.CanDecode(hcaHeader, stream, out string? canDiag))
                {
                    isDecodable = true;
                }
                else
                {
                    unsupportedReason = canDiag ?? "CRI HCA header metadata extracted; stream payload cannot be decoded.";
                }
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

            if (!string.IsNullOrEmpty(matchedProfileName))
            {
                streamMeta["hcaDecryptedWithProfile"] = matchedProfileName;
            }

            if (matchedSubkey != 0)
            {
                streamMeta["awbSubkey"] = matchedSubkey.ToString(CultureInfo.InvariantCulture);
            }

            var streamDescriptor = new ExternalStreamDescriptor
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
                SizeBytes = fileSize,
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
                FileSizeBytes = fileSize,
                DetectionConfidence = 0.99,
                IsEncrypted = isEncrypted,
                ProtectionStatus = isEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = new[] { streamDescriptor },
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

    internal sealed class CriwareAudioDecoder : IExternalAudioDecoder, IExternalStreamingAudioDecoder
    {
        private readonly CriwareAudioModule _module;

        public CriwareAudioDecoder(CriwareAudioModule module)
        {
            _module = module;
        }

        public bool CanDecodeCodec(string codec)
        {
            return codec.Equals("ADX", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase)
                || codec.Equals("WAV", StringComparison.OrdinalIgnoreCase);
        }

        public bool TryOpenPcmStream(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options,
            out IAudioPcmStream? pcmStream,
            out IReadOnlyList<ExternalDiagnostic> diagnostics,
            out string? errorMessage,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(stream);
            cancellationToken.ThrowIfCancellationRequested();

            pcmStream = null;
            diagnostics = Array.Empty<ExternalDiagnostic>();
            errorMessage = null;

            var limits = options?.Limits ?? ExternalResourceLimits.Default;
            bool isHcaCodec = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
            bool hasHcaKeySource = isHcaCodec && HasKeySourceForHca(input, options?.DecryptionKey, options?.KeyProfiles);

            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasHcaKeySource)
            {
                errorMessage = $"CRIWARE stream '{stream.Name}' is encrypted/protected ({stream.ProtectionStatus}); Encrypted HCA requires matching 64-bit key profile.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("CRI_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                };
                return false;
            }

            if (!CanDecodeCodec(stream.Codec))
            {
                errorMessage = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"CRIWARE codec '{stream.Codec}' is not decodable by the pure-managed CRIWARE module.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("CRI_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, errorMessage, stream.Id)
                };
                return false;
            }

            if (!CriwareStreamHelpers.TryOpenStreamSlice(input, stream, limits, out Stream? sliceStream, out IDisposable? owner, out string? loadError)
                || sliceStream == null)
            {
                errorMessage = loadError ?? $"Failed to locate audio payload for stream '{stream.Name}'.";
                return false;
            }

            double? maxDuration = options?.MaxDurationSeconds;
            if (limits.MaxMediaDurationSeconds > 0d && limits.MaxMediaDurationSeconds < double.MaxValue)
            {
                maxDuration = maxDuration.HasValue
                    ? Math.Min(maxDuration.Value, limits.MaxMediaDurationSeconds)
                    : limits.MaxMediaDurationSeconds;
            }

            bool transferredSlice = false;
            bool transferredOwner = false;
            try
            {
                IAudioPcmStream? innerStream = null;
                if (stream.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase))
                {
                    transferredSlice = true;
                    if (!CriAdxPcmStream.TryOpen(sliceStream, leaveOpen: false, out CriAdxPcmStream? adxStream, out string? adxErr, maxDuration, downmixToStereo: false)
                        || adxStream == null)
                    {
                        errorMessage = adxErr ?? "CRI ADX streaming open failed.";
                        bool isProtected = errorMessage.Contains("encrypted", StringComparison.OrdinalIgnoreCase);
                        diagnostics = new[]
                        {
                            new ExternalDiagnostic(
                                isProtected ? "CRI_DECODE_PROTECTED" : "CRI_ADX_DECODE_ERROR",
                                isProtected ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Error,
                                errorMessage,
                                stream.Id)
                        };
                        return false;
                    }

                    innerStream = adxStream;
                }
                else if (isHcaCodec)
                {
                    ushort awbSubkey = CriwareStreamHelpers.ParseAwbSubkey(stream);
                    ResolveHcaKeyForStream(
                        input,
                        sliceStream,
                        awbSubkey,
                        options?.DecryptionKey,
                        options?.DecryptionSubkey,
                        options?.KeyProfiles,
                        out ulong? resolvedKey,
                        out ushort resolvedSubkey);

                    transferredSlice = true;
                    if (!CriHcaPcmStream.TryOpen(
                        sliceStream,
                        leaveOpen: false,
                        out CriHcaPcmStream? hcaStream,
                        out bool isProtected,
                        out string? hcaErr,
                        awbSubkey: resolvedSubkey,
                        decryptionKey: resolvedKey,
                        maxDurationSeconds: maxDuration,
                        downmixToStereo: false)
                        || hcaStream == null)
                    {
                        errorMessage = hcaErr ?? "CRI HCA streaming open failed.";
                        diagnostics = new[]
                        {
                            new ExternalDiagnostic(
                                isProtected ? "CRI_DECODE_PROTECTED" : "CRI_HCA_DECODE_ERROR",
                                isProtected ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Error,
                                errorMessage,
                                stream.Id)
                        };
                        return false;
                    }

                    innerStream = hcaStream;
                }
                else if (stream.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase))
                {
                    transferredSlice = true;
                    if (!WavPcmStream.TryOpen(sliceStream, leaveOpen: false, out WavPcmStream? wavStream, out string? wavErr, downmixToStereo: false)
                        || wavStream == null)
                    {
                        errorMessage = wavErr ?? $"Payload for stream '{stream.Name}' could not be opened as WAV.";
                        return false;
                    }

                    innerStream = wavStream;
                }
                else
                {
                    errorMessage = $"Payload for stream '{stream.Name}' could not be decoded as '{stream.Codec}'.";
                    return false;
                }

                if (owner != null)
                {
                    pcmStream = new CriwareOwnedPcmStream(innerStream, owner);
                    transferredOwner = true;
                }
                else
                {
                    pcmStream = innerStream;
                }

                return true;
            }
            finally
            {
                if (!transferredSlice)
                {
                    sliceStream.Dispose();
                }

                if (!transferredOwner)
                {
                    owner?.Dispose();
                }
            }
        }

        private sealed class CriwareOwnedPcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private IDisposable? _owner;
            private bool _disposed;

            public CriwareOwnedPcmStream(IAudioPcmStream inner, IDisposable owner)
            {
                _inner = inner;
                _owner = owner;
            }

            public int SampleRate => _inner?.SampleRate ?? 0;
            public int Channels => _inner?.Channels ?? 0;
            public long TotalFrames => _inner?.TotalFrames ?? 0;
            public long PositionFrames => _inner?.PositionFrames ?? 0;
            public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
            public bool HasLoop => _inner?.HasLoop ?? false;
            public long LoopStartFrame => _inner?.LoopStartFrame ?? 0;
            public long LoopEndFrame => _inner?.LoopEndFrame ?? 0;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _inner!.ReadFrames(interleavedPcm16);
            }

            public bool TrySeekFrame(long frameIndex) => !_disposed && _inner!.TrySeekFrame(frameIndex);

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                var inner = _inner;
                _inner = null;
                var owner = _owner;
                _owner = null;
                try
                {
                    inner?.Dispose();
                }
                finally
                {
                    owner?.Dispose();
                }
            }
        }

        internal bool HasKeySourceForHca(ExternalDiscoveryInput input, ulong? explicitKey, ExternalMiddlewareKeyProfileSet? optionsProfiles)
        {
            if (explicitKey.HasValue)
            {
                return true;
            }

            string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
            var optMatches = optionsProfiles?.ResolveCriwareHcaKeys(matchPath);
            if (optMatches != null && optMatches.Count > 0)
            {
                return true;
            }

            var modMatches = _module.KeyProfiles?.ResolveCriwareHcaKeys(matchPath);
            return modMatches != null && modMatches.Count > 0;
        }

        internal void ResolveHcaKeyForStream(
            ExternalDiscoveryInput input,
            Stream hcaSlice,
            ushort containerSubkey,
            ulong? explicitKey,
            ushort? explicitSubkey,
            ExternalMiddlewareKeyProfileSet? optionsProfiles,
            out ulong? resolvedKey,
            out ushort resolvedSubkey)
        {
            resolvedSubkey = explicitSubkey ?? containerSubkey;
            if (explicitKey.HasValue)
            {
                resolvedKey = explicitKey.Value;
                return;
            }

            resolvedKey = null;
            hcaSlice.Seek(0, SeekOrigin.Begin);
            if (!CriHcaInspector.TryInspect(hcaSlice, resolvedSubkey, out var hdr, out _) || hdr == null || !hdr.IsEncrypted)
            {
                hcaSlice.Seek(0, SeekOrigin.Begin);
                return;
            }

            string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
            var combined = (optionsProfiles != null && _module.KeyProfiles != null)
                ? optionsProfiles.Merge(_module.KeyProfiles)
                : (optionsProfiles ?? _module.KeyProfiles);
            var candidates = combined?.ResolveCriwareHcaKeys(matchPath);
            if (candidates != null && candidates.Count > 0)
            {
                hcaSlice.Seek(0, SeekOrigin.Begin);
                if (CriHcaDecoder.TryResolveMatchingKeyProfile(
                    hdr,
                    hcaSlice,
                    resolvedSubkey,
                    candidates,
                    out _,
                    out ulong matchedKey,
                    out ushort matchedSubkey,
                    out _))
                {
                    resolvedKey = matchedKey;
                    resolvedSubkey = matchedSubkey;
                }
                else
                {
                    // Pass first candidate so CriHcaDecoder produces a deterministic key-mismatch diagnostic.
                    resolvedKey = candidates[0].KeyCode;
                    if (resolvedSubkey == 0 && candidates[0].SubKey is ushort fallbackSubkey)
                    {
                        resolvedSubkey = fallbackSubkey;
                    }
                }
            }

            hcaSlice.Seek(0, SeekOrigin.Begin);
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
            bool isHcaCodec = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
            bool hasHcaKeySource = isHcaCodec && HasKeySourceForHca(input, options?.DecryptionKey, options?.KeyProfiles);

            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasHcaKeySource)
            {
                string message = $"CRIWARE stream '{stream.Name}' is encrypted/protected ({stream.ProtectionStatus}); Encrypted HCA requires matching 64-bit key profile.";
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

            if (!CriwareStreamHelpers.TryOpenStreamSlice(input, stream, limits, out Stream? sliceStream, out IDisposable? owner, out string? loadError)
                || sliceStream == null)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = loadError ?? $"Failed to locate audio payload for stream '{stream.Name}'."
                };
            }

            using (owner)
            using (sliceStream)
            {
                double? maxDuration = options?.MaxDurationSeconds;
                if (limits.MaxMediaDurationSeconds > 0d && limits.MaxMediaDurationSeconds < double.MaxValue)
                {
                    maxDuration = maxDuration.HasValue
                        ? Math.Min(maxDuration.Value, limits.MaxMediaDurationSeconds)
                        : limits.MaxMediaDurationSeconds;
                }

                long? maxOutputBytes = limits.MaxDecompressedBytes > 0 && limits.MaxDecompressedBytes < long.MaxValue
                    ? limits.MaxDecompressedBytes
                    : null;

                if (stream.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase))
                {
                    using var wavOut = new MemoryStream();
                    var decoded = CriAdxDecoder.DecodeToStream(
                        sliceStream,
                        wavOut,
                        maxDurationSeconds: maxDuration,
                        maxOutputBytes: maxOutputBytes,
                        embedSmplLoopChunk: true,
                        cancellationToken: cancellationToken);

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

                    byte[] wavBytes = wavOut.ToArray();
                    limits.EnsureWithinDecompressedSizeLimit(wavBytes.Length, stream.SizeBytes, stream.Name);
                    double decodedDuration = decoded.Header.SampleRate > 0
                        ? (double)decoded.DecodedSamplesPerChannel / decoded.Header.SampleRate
                        : 0d;

                    return new ExternalDecodeResult
                    {
                        Success = true,
                        StreamId = stream.Id,
                        WavBytes = wavBytes,
                        SampleRate = decoded.Header.SampleRate,
                        Channels = decoded.Header.ChannelCount,
                        BitsPerSample = 16,
                        DurationSeconds = Math.Round(decodedDuration, 6),
                        IsTruncated = decoded.DecodedSamplesPerChannel < decoded.Header.TotalSamples
                    };
                }

                if (isHcaCodec)
                {
                    ushort awbSubkey = CriwareStreamHelpers.ParseAwbSubkey(stream);
                    ResolveHcaKeyForStream(
                        input,
                        sliceStream,
                        awbSubkey,
                        options?.DecryptionKey,
                        options?.DecryptionSubkey,
                        options?.KeyProfiles,
                        out ulong? resolvedKey,
                        out ushort resolvedSubkey);

                    using var wavOut = new MemoryStream();
                    var decoded = CriHcaDecoder.DecodeToStream(
                        sliceStream,
                        wavOut,
                        awbSubkey: resolvedSubkey,
                        decryptionKey: resolvedKey,
                        maxDurationSeconds: maxDuration,
                        maxOutputBytes: maxOutputBytes,
                        embedSmplLoopChunk: true,
                        cancellationToken: cancellationToken);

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

                    byte[] wavBytes = wavOut.ToArray();
                    limits.EnsureWithinDecompressedSizeLimit(wavBytes.Length, stream.SizeBytes, stream.Name);
                    double decodedDuration = decoded.Header.SampleRate > 0
                        ? (double)decoded.DecodedSamplesPerChannel / decoded.Header.SampleRate
                        : 0d;

                    return new ExternalDecodeResult
                    {
                        Success = true,
                        StreamId = stream.Id,
                        WavBytes = wavBytes,
                        SampleRate = decoded.Header.SampleRate,
                        Channels = decoded.Header.Channels,
                        BitsPerSample = 16,
                        DurationSeconds = Math.Round(decodedDuration, 6),
                        IsTruncated = decoded.DecodedSamplesPerChannel < decoded.Header.SampleCount
                    };
                }

                if (stream.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase))
                {
                    using var wavOut = new MemoryStream((int)Math.Min(sliceStream.Length, 16 * 1024 * 1024));
                    CriwareStreamHelpers.CopyStreamPooled(sliceStream, wavOut, cancellationToken);
                    byte[] payload = wavOut.ToArray();
                    if (AudioMetadataExporter.TryInspectWav(payload, out var wavInfo))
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
                }

                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"Payload for stream '{stream.Name}' could not be decoded as '{stream.Codec}'."
                };
            }
        }
    }

    internal sealed class CriwareResourcePreviewer : IExternalResourcePreviewer
    {
        private readonly CriwareAudioModule _module;
        private readonly CriwareAudioDecoder _decoder;

        public CriwareResourcePreviewer(CriwareAudioModule module, CriwareAudioDecoder decoder)
        {
            _module = module;
            _decoder = decoder;
        }

        public ExternalPreviewResult CreatePreview(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(stream);

            options ??= new ExternalPreviewOptions();
            bool isHcaCodec = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
            bool hasKeySource = isHcaCodec && _decoder.HasKeySourceForHca(input, options.DecryptionKey, options.KeyProfiles);
            bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;

            if (isProtected && !hasKeySource)
            {
                string msg = $"Cannot preview protected CRIWARE stream '{stream.Name}' ({stream.ProtectionStatus}); Encrypted HCA requires matching 64-bit key profile.";
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            if (!stream.IsDecodable && !hasKeySource)
            {
                string msg = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Stream '{stream.Name}' ({stream.Codec}) is not decodable.";
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_PREVIEW_UNSUPPORTED", ExternalDiagnosticSeverity.Loss, msg, stream.Id)
                    }
                };
            }

            double maxDur = options.MaxDurationSeconds > 0d
                ? options.MaxDurationSeconds
                : ExternalPreviewOptions.DefaultMaxPreviewDurationSeconds;
            double? decodeMaxDur = double.IsFinite(maxDur) && maxDur < double.MaxValue
                ? maxDur
                : null;

            var decoded = _decoder.DecodeStream(
                input,
                stream,
                new ExternalDecodeOptions
                {
                    Limits = options.Limits,
                    MaxDurationSeconds = decodeMaxDur,
                    DecryptionKey = options.DecryptionKey,
                    DecryptionSubkey = options.DecryptionSubkey,
                    KeyProfiles = options.KeyProfiles ?? _module.KeyProfiles
                },
                cancellationToken);

            if (!decoded.Success || decoded.WavBytes == null || decoded.WavBytes.Length == 0)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    Diagnostics = decoded.Diagnostics,
                    ErrorMessage = decoded.ErrorMessage ?? "Failed to decode CRIWARE stream for preview."
                };
            }

            byte[] previewWav = decoded.WavBytes;
            bool truncated = decoded.IsTruncated;
            double previewDuration = decoded.DurationSeconds;
            int maxBytes = options.MaxPreviewBytes > 44
                ? options.MaxPreviewBytes
                : ExternalPreviewOptions.DefaultMaxPreviewBytes;

            if (previewWav.Length > maxBytes && decoded.Channels > 0 && decoded.BitsPerSample > 0 && decoded.SampleRate > 0)
            {
                int blockAlign = Math.Max(1, decoded.Channels * Math.Max(1, decoded.BitsPerSample / 8));
                int maxPcmBytes = ((maxBytes - 44) / blockAlign) * blockAlign;
                if (maxPcmBytes > 0 && previewWav.Length > 44 + maxPcmBytes)
                {
                    byte[] trimmed = new byte[44 + maxPcmBytes];
                    Buffer.BlockCopy(previewWav, 0, trimmed, 0, 44 + maxPcmBytes);
                    BinaryPrimitives.WriteUInt32LittleEndian(trimmed.AsSpan(4, 4), (uint)(36 + maxPcmBytes));
                    BinaryPrimitives.WriteUInt32LittleEndian(trimmed.AsSpan(40, 4), (uint)maxPcmBytes);
                    previewWav = trimmed;
                    truncated = true;
                    previewDuration = (double)(maxPcmBytes / blockAlign) / decoded.SampleRate;
                }
            }

            return new ExternalPreviewResult
            {
                Success = true,
                StreamId = stream.Id,
                WavBytes = previewWav,
                SampleRate = decoded.SampleRate,
                Channels = decoded.Channels,
                BitsPerSample = decoded.BitsPerSample,
                PreviewDurationSeconds = Math.Round(previewDuration, 6),
                OriginalDurationSeconds = stream.DurationSeconds > 0d ? stream.DurationSeconds : Math.Round(previewDuration, 6),
                IsTruncated = truncated,
                Diagnostics = decoded.Diagnostics
            };
        }
    }

    internal sealed class CriwareResourceExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly CriwareAudioModule _module;
        private readonly CriwareAudioDecoder _decoder;

        public CriwareResourceExporter(CriwareAudioModule module, CriwareAudioDecoder decoder)
        {
            _module = module;
            _decoder = decoder;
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

            if (string.Equals(descriptor.FormatId, CriwareAudioModule.CpkFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return ExportCpkArchive(input, descriptor, fullRoot, options, limits, cancellationToken);
            }

            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            var exportedEntries = new List<ExternalExportedStreamEntry>(descriptor.Streams.Count);
            var diagnostics = new List<ExternalDiagnostic>();
            var openSourceFiles = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);

            try
            {
                for (int i = 0; i < descriptor.Streams.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var stream = descriptor.Streams[i];

                    bool isHcaCodec = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                        || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
                    bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
                    bool canAttemptWithUserKey = isHcaCodec && _decoder.HasKeySourceForHca(input, options.DecryptionKey, options.KeyProfiles);

                    if (isProtected && !canAttemptWithUserKey)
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

                    if ((!stream.IsDecodable && !canAttemptWithUserKey) || !_decoder.CanDecodeCodec(stream.Codec))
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

                    if (!CriwareStreamHelpers.TryResolveStreamSource(
                            input,
                            stream,
                            limits,
                            openSourceFiles,
                            out Stream? sliceStream,
                            out IDisposable? ownedTemp,
                            out string? loadError)
                        || sliceStream == null)
                    {
                        string reason = loadError ?? $"Failed to open stream '{stream.Name}'.";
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

                    string rawStem = !string.IsNullOrWhiteSpace(stream.Name)
                        ? stream.Name
                        : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"stream_{i:D4}");
                    string safeFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + ".wav";
                    string targetPath = options.OverwriteExisting
                        ? SafePathValidator.ResolveSafeOutputPath(fullRoot, safeFileName)
                        : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, safeFileName, reservedPaths, checkExistingOnDisk: true);

                    bool wroteFile = false;
                    bool loopWritten = false;
                    long outputBytes = 0;
                    string? failureMessage = null;
                    bool failureProtected = false;
                    bool explicitKeyFailed = false;

                    using (ownedTemp)
                    using (sliceStream)
                    {
                        long? maxOutputBytes = limits.MaxDecompressedBytes > 0 && limits.MaxDecompressedBytes < long.MaxValue
                            ? limits.MaxDecompressedBytes
                            : null;
                        double? maxDuration = limits.MaxMediaDurationSeconds > 0d && limits.MaxMediaDurationSeconds < double.MaxValue
                            ? limits.MaxMediaDurationSeconds
                            : null;

                        using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536))
                        {
                            if (stream.Codec.Equals("ADX", StringComparison.OrdinalIgnoreCase))
                            {
                                var dec = CriAdxDecoder.DecodeToStream(
                                    sliceStream,
                                    outFs,
                                    maxDurationSeconds: maxDuration,
                                    maxOutputBytes: maxOutputBytes,
                                    embedSmplLoopChunk: options.InjectWavSmplLoopChunk,
                                    cancellationToken: cancellationToken);
                                if (dec.Success)
                                {
                                    wroteFile = true;
                                    outputBytes = dec.BytesWritten;
                                    loopWritten = dec.SmplChunkWritten;
                                }
                                else
                                {
                                    failureProtected = dec.Header?.IsEncrypted == true;
                                    failureMessage = dec.Diagnostic ?? "CRI ADX decode failed.";
                                }
                            }
                            else if (isHcaCodec)
                            {
                                ushort awbSubkey = CriwareStreamHelpers.ParseAwbSubkey(stream);
                                _decoder.ResolveHcaKeyForStream(
                                    input,
                                    sliceStream,
                                    awbSubkey,
                                    options.DecryptionKey,
                                    options.DecryptionSubkey,
                                    options.KeyProfiles ?? _module.KeyProfiles,
                                    out ulong? resolvedKey,
                                    out ushort resolvedSubkey);

                                var dec = CriHcaDecoder.DecodeToStream(
                                    sliceStream,
                                    outFs,
                                    awbSubkey: resolvedSubkey,
                                    decryptionKey: resolvedKey,
                                    maxDurationSeconds: maxDuration,
                                    maxOutputBytes: maxOutputBytes,
                                    embedSmplLoopChunk: options.InjectWavSmplLoopChunk,
                                    cancellationToken: cancellationToken);
                                if (dec.Success)
                                {
                                    wroteFile = true;
                                    outputBytes = dec.BytesWritten;
                                    loopWritten = dec.SmplChunkWritten;
                                }
                                else
                                {
                                    failureProtected = dec.IsProtectedOrEncrypted || dec.Header?.IsEncrypted == true;
                                    explicitKeyFailed = failureProtected && (options.DecryptionKey.HasValue || options.DecryptionSubkey.HasValue || resolvedKey.HasValue);
                                    failureMessage = dec.Diagnostic ?? "CRI HCA decode failed.";
                                }
                            }
                            else if (stream.Codec.Equals("WAV", StringComparison.OrdinalIgnoreCase))
                            {
                                bool wavHasSmpl = CriwareStreamHelpers.TryInspectWavHeader(
                                    sliceStream,
                                    out int wavRate,
                                    out _,
                                    out _,
                                    out _,
                                    out _,
                                    out bool hasSmplChunk,
                                    out _,
                                    out _);
                                sliceStream.Seek(0, SeekOrigin.Begin);
                                CriwareStreamHelpers.CopyStreamPooled(sliceStream, outFs, cancellationToken);

                                if (options.InjectWavSmplLoopChunk
                                    && wavHasSmpl
                                    && !hasSmplChunk
                                    && stream.IsLooping
                                    && stream.LoopStart.HasValue
                                    && stream.LoopEnd.HasValue
                                    && stream.LoopStart.Value >= 0
                                    && stream.LoopEnd.Value >= stream.LoopStart.Value
                                    && stream.LoopEnd.Value <= uint.MaxValue)
                                {
                                    CriwareStreamHelpers.AppendSmplChunkInPlace(
                                        outFs,
                                        wavRate > 0 ? wavRate : stream.SampleRate,
                                        (uint)stream.LoopStart.Value,
                                        (uint)stream.LoopEnd.Value);
                                    loopWritten = true;
                                }

                                wroteFile = true;
                                outputBytes = outFs.Length;
                            }
                        }

                        if (!wroteFile)
                        {
                            TryDeleteQuietly(targetPath);
                        }
                    }

                    if (!wroteFile)
                    {
                        string reason = failureMessage ?? $"Decode failed for stream '{stream.Name}'.";
                        bool isWarningOnly = failureProtected && !explicitKeyFailed;
                        diagnostics.Add(new ExternalDiagnostic(
                            failureProtected ? "CRI_DECODE_PROTECTED" : "CRI_EXPORT_DECODE_ERROR",
                            isWarningOnly ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Error,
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
                        continue;
                    }

                    limits.EnsureWithinDecompressedSizeLimit(outputBytes, stream.SizeBytes, stream.Name);
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = true,
                        OutputPath = targetPath,
                        LoopChunkWritten = loopWritten,
                        OutputSizeBytes = outputBytes
                    });
                }
            }
            finally
            {
                foreach (var fs in openSourceFiles.Values)
                {
                    fs.Dispose();
                }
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

            bool anyExported = false;
            for (int i = 0; i < exportedEntries.Count; i++)
            {
                if (exportedEntries[i].Exported)
                {
                    anyExported = true;
                    break;
                }
            }

            ExternalDiagnostic? firstError = null;
            for (int i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Severity == ExternalDiagnosticSeverity.Error)
                {
                    firstError = diagnostics[i];
                    break;
                }
            }

            bool exportSucceeded = firstError == null || anyExported;
            return new ExternalExportResult
            {
                Success = exportSucceeded,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = metadataSidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics,
                ErrorMessage = exportSucceeded ? null : firstError?.Message
            };
        }

        private static ExternalExportResult ExportCpkArchive(
            ExternalDiscoveryInput input,
            ExternalResourceDescriptor descriptor,
            string fullRoot,
            ExternalExportOptions options,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            var exportedEntries = new List<ExternalExportedStreamEntry>(descriptor.Streams.Count);
            var diagnostics = new List<ExternalDiagnostic>();

            Stream? cpkStream = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
                {
                    var fi = new FileInfo(input.FilePath);
                    limits.EnsureWithinSizeLimit(fi.Length, input.FileName);
                    cpkStream = new FileStream(input.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
                }
                else if (input.HeaderSignatureBytes.Length > 0)
                {
                    limits.EnsureWithinSizeLimit(input.HeaderSignatureBytes.Length, input.FileName);
                    cpkStream = new ReadOnlyMemoryStream(input.HeaderSignatureBytes);
                }
                else
                {
                    return new ExternalExportResult
                    {
                        Success = false,
                        OutputDirectory = fullRoot,
                        ErrorMessage = $"CPK archive file does not exist: '{input.FilePath}'."
                    };
                }

                var archive = CriwareCpkArchiveReader.Read(cpkStream, limits, options.KeyProfiles, options.DecryptionKey, cancellationToken);
                HashSet<string>? selectedStreamIds = null;
                if (descriptor.Streams.Count > 0 && descriptor.Streams.Count < archive.Entries.Count)
                {
                    selectedStreamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int s = 0; s < descriptor.Streams.Count; s++)
                    {
                        selectedStreamIds.Add(descriptor.Streams[s].Id);
                    }
                }

                for (int i = 0; i < archive.Entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.Entries[i];
                    string streamId = $"cpk_{entry.Index:D4}_{entry.Id}";
                    if (selectedStreamIds != null && !selectedStreamIds.Contains(streamId))
                    {
                        continue;
                    }

                    string targetPath;
                    try
                    {
                        string validatedPosix = CriwareCpkArchiveReader.ValidateEntryPath(entry);
                        string relPath = validatedPosix.Replace('/', Path.DirectorySeparatorChar);
                        targetPath = options.OverwriteExisting
                            ? SafePathValidator.ResolveSafeOutputPath(fullRoot, relPath, validateNoSymlinkEscape: true)
                            : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, relPath, reservedPaths, checkExistingOnDisk: true);
                    }
                    catch (InvalidDataException ex)
                    {
                        string reason = $"Blocked unsafe CPK entry path '{entry.FullPath}': {ex.Message}";
                        diagnostics.Add(new ExternalDiagnostic("CRI_CPK_UNSAFE_PATH", ExternalDiagnosticSeverity.Error, reason, streamId));
                        exportedEntries.Add(new ExternalExportedStreamEntry
                        {
                            StreamId = streamId,
                            StreamName = entry.FullPath,
                            Codec = entry.IsCompressed ? "CRILAYLA" : "RAW",
                            Exported = false,
                            SkippedReason = reason
                        });
                        continue;
                    }

                    string? parentDir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        SafePathValidator.ValidateTargetWithinRoot(fullRoot, parentDir, allowEqualToRoot: true);
                        Directory.CreateDirectory(parentDir);
                        SafePathValidator.ValidateTargetWithinRoot(fullRoot, targetPath, allowEqualToRoot: false);
                    }

                    long written;
                    try
                    {
                        using var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536);
                        written = CriwareCpkArchiveReader.ExtractEntryToStream(
                            cpkStream,
                            entry,
                            outFs,
                            decompressCrilayla: true,
                            contentXorKey: options.DecryptionKey,
                            cancellationToken: cancellationToken);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException)
                    {
                        TryDeleteQuietly(targetPath);
                        string reason = $"Failed to extract CPK entry '{entry.FullPath}': {ex.Message}";
                        diagnostics.Add(new ExternalDiagnostic("CRI_CPK_EXTRACT_ERROR", ExternalDiagnosticSeverity.Error, reason, streamId));
                        exportedEntries.Add(new ExternalExportedStreamEntry
                        {
                            StreamId = streamId,
                            StreamName = entry.FullPath,
                            Codec = entry.IsCompressed ? "CRILAYLA" : "RAW",
                            Exported = false,
                            SkippedReason = reason
                        });
                        continue;
                    }

                    limits.EnsureWithinDecompressedSizeLimit(written, entry.FileSize, entry.FullPath);
                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = streamId,
                        StreamName = entry.FullPath,
                        Codec = entry.IsCompressed ? "CRILAYLA" : (entry.NestedKind != CriCpkNestedKind.None ? entry.NestedKind.ToString().ToUpperInvariant() : "RAW"),
                        Exported = true,
                        OutputPath = targetPath,
                        OutputSizeBytes = written
                    });
                }
            }
            finally
            {
                cpkStream?.Dispose();
            }

            string? metadataSidecarPath = null;
            if (options.WriteMetadataSidecar)
            {
                string baseName = !string.IsNullOrWhiteSpace(descriptor.DisplayName)
                    ? descriptor.DisplayName
                    : Path.GetFileNameWithoutExtension(descriptor.FilePath);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "cpk_archive";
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

            bool anyUnsafeOrFatal = false;
            bool anyExported = false;
            string? firstError = null;
            for (int i = 0; i < exportedEntries.Count; i++)
            {
                if (exportedEntries[i].Exported) anyExported = true;
            }
            for (int i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Severity == ExternalDiagnosticSeverity.Error)
                {
                    firstError ??= diagnostics[i].Message;
                    if (diagnostics[i].Code == "CRI_CPK_UNSAFE_PATH")
                    {
                        anyUnsafeOrFatal = true;
                    }
                }
            }

            bool ok = !anyUnsafeOrFatal && (firstError == null || anyExported);

            return new ExternalExportResult
            {
                Success = ok,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = metadataSidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics,
                ErrorMessage = ok ? null : firstError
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
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal static class CriwareStreamHelpers
    {
        public static ushort ParseAwbSubkey(ExternalStreamDescriptor stream)
        {
            if (stream.Metadata.TryGetValue("awbSubkey", out string? raw) && !string.IsNullOrWhiteSpace(raw))
            {
                raw = raw.Trim();
                if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    && ushort.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hexKey))
                {
                    return hexKey;
                }

                if (ushort.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort decKey))
                {
                    return decKey;
                }
            }

            return 0;
        }

        public static bool TryOpenStreamSlice(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalResourceLimits limits,
            out Stream? sliceStream,
            out IDisposable? owner,
            out string? error)
        {
            var singleUse = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            bool ok = TryResolveStreamSource(input, stream, limits, singleUse, out sliceStream, out IDisposable? tempOwner, out error);
            if (!ok)
            {
                foreach (var fs in singleUse.Values)
                {
                    fs.Dispose();
                }

                owner = null;
                return false;
            }

            if (singleUse.Count > 0)
            {
                owner = new CompositeDisposable(singleUse.Values, tempOwner);
            }
            else
            {
                owner = tempOwner;
            }

            return true;
        }

        public static bool TryResolveStreamSource(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalResourceLimits limits,
            Dictionary<string, FileStream> openSourceFiles,
            out Stream? sliceStream,
            out IDisposable? tempOwner,
            out string? error)
        {
            sliceStream = null;
            tempOwner = null;
            error = null;

            if (stream.SizeBytes <= 0 || stream.OffsetBytes < 0)
            {
                error = $"Stream '{stream.Name}' has no valid payload slice (offset={stream.OffsetBytes}, size={stream.SizeBytes}).";
                return false;
            }

            limits.EnsureWithinSizeLimit(stream.SizeBytes, stream.Name);
            stream.Metadata.TryGetValue("awbSource", out string? awbSource);

            if (string.Equals(awbSource, nameof(CriAwbSourceKind.Embedded), StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(input.FilePath) || !File.Exists(input.FilePath))
                {
                    error = $"ACB source file not found: '{input.FilePath}'.";
                    return false;
                }

                var fs = GetOrOpenFile(openSourceFiles, input.FilePath, limits);

                long embeddedBaseOffset = -1;
                long embeddedBaseSize = -1;
                if (stream.Metadata.TryGetValue("embeddedAwbFileOffset", out string? embOffRaw)
                    && long.TryParse(embOffRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedOff)
                    && parsedOff >= 0)
                {
                    embeddedBaseOffset = parsedOff;
                    if (stream.Metadata.TryGetValue("embeddedAwbFileSize", out string? embSizeRaw)
                        && long.TryParse(embSizeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize)
                        && parsedSize > 0)
                    {
                        embeddedBaseSize = parsedSize;
                    }
                }
                else
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    var captured = new Dictionary<string, (long FileOffset, long Length)>(StringComparer.OrdinalIgnoreCase);
                    HashSet<string> skip = [with(StringComparer.OrdinalIgnoreCase), "AwbFile"];
                    CriUtfTableReader.Read(fs, limits, skip, captured, currentDepth: 0);
                    if (captured.TryGetValue("AwbFile", out var range) && range.Length > 0)
                    {
                        embeddedBaseOffset = range.FileOffset;
                        embeddedBaseSize = range.Length;
                    }
                }

                if (embeddedBaseOffset < 0)
                {
                    error = "ACB file does not contain an embedded AwbFile payload.";
                    return false;
                }

                if (embeddedBaseSize > 0 && stream.OffsetBytes + stream.SizeBytes > embeddedBaseSize)
                {
                    error = "Embedded AWB payload slice is out of bounds.";
                    return false;
                }

                long absoluteOffset = embeddedBaseOffset + stream.OffsetBytes;
                if (absoluteOffset + stream.SizeBytes > fs.Length)
                {
                    error = $"Embedded AWB payload slice ({absoluteOffset}..{absoluteOffset + stream.SizeBytes}) exceeds file length ({fs.Length}).";
                    return false;
                }

                sliceStream = new SubStream(fs, absoluteOffset, stream.SizeBytes, leaveOpen: true);
                return true;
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
                    var mem = new ReadOnlyMemoryStream(input.HeaderSignatureBytes.Slice((int)stream.OffsetBytes, (int)stream.SizeBytes));
                    sliceStream = mem;
                    tempOwner = null;
                    return true;
                }

                error = $"AWB source file not found: '{targetFile}'.";
                return false;
            }

            var targetFs = GetOrOpenFile(openSourceFiles, targetFile, limits);
            if (stream.OffsetBytes + stream.SizeBytes > targetFs.Length)
            {
                error = $"Stream slice ({stream.OffsetBytes}..{stream.OffsetBytes + stream.SizeBytes}) exceeds file length ({targetFs.Length}).";
                return false;
            }

            sliceStream = new SubStream(targetFs, stream.OffsetBytes, stream.SizeBytes, leaveOpen: true);
            return true;
        }

        private static FileStream GetOrOpenFile(
            Dictionary<string, FileStream> cache,
            string path,
            ExternalResourceLimits limits)
        {
            if (cache.TryGetValue(path, out var existing))
            {
                return existing;
            }

            var fi = new FileInfo(path);
            limits.EnsureWithinSizeLimit(fi.Length, Path.GetFileName(path));
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, FileOptions.RandomAccess);
            cache[path] = fs;
            return fs;
        }

        public static void CopyStreamPooled(Stream source, Stream destination, CancellationToken cancellationToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    destination.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static bool TryInspectWavHeader(
            Stream stream,
            out int sampleRate,
            out int channels,
            out int bitsPerSample,
            out long sampleCount,
            out double durationSeconds,
            out bool hasSmplChunk,
            out long? loopStart,
            out long? loopEnd)
        {
            sampleRate = 0;
            channels = 0;
            bitsPerSample = 0;
            sampleCount = 0;
            durationSeconds = 0d;
            hasSmplChunk = false;
            loopStart = null;
            loopEnd = null;

            long basePos = stream.Position;
            long len = stream.Length - basePos;
            if (len < 44)
            {
                return false;
            }

            Span<byte> riff = stackalloc byte[12];
            if (!TryReadExact(stream, riff)
                || riff[0] != (byte)'R' || riff[1] != (byte)'I' || riff[2] != (byte)'F' || riff[3] != (byte)'F'
                || riff[8] != (byte)'W' || riff[9] != (byte)'A' || riff[10] != (byte)'V' || riff[11] != (byte)'E')
            {
                return false;
            }

            bool foundFmt = false;
            long dataBytes = 0;
            int blockAlign = 0;
            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> fmtBuf = stackalloc byte[16];
            Span<byte> smplBuf = stackalloc byte[60];

            while (stream.Position + 8 <= stream.Length)
            {
                if (!TryReadExact(stream, chunkHdr))
                {
                    break;
                }

                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(4, 4));
                long payloadStart = stream.Position;
                long paddedNext = payloadStart + chunkSize + (chunkSize & 1u);

                if (chunkHdr[0] == (byte)'f' && chunkHdr[1] == (byte)'m' && chunkHdr[2] == (byte)'t' && chunkHdr[3] == (byte)' ' && chunkSize >= 16)
                {
                    if (TryReadExact(stream, fmtBuf))
                    {
                        channels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(2, 2));
                        sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf.Slice(4, 4));
                        blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(12, 2));
                        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(14, 2));
                        foundFmt = true;
                    }
                }
                else if (chunkHdr[0] == (byte)'d' && chunkHdr[1] == (byte)'a' && chunkHdr[2] == (byte)'t' && chunkHdr[3] == (byte)'a')
                {
                    dataBytes = Math.Min(chunkSize, stream.Length - payloadStart);
                }
                else if (chunkHdr[0] == (byte)'s' && chunkHdr[1] == (byte)'m' && chunkHdr[2] == (byte)'p' && chunkHdr[3] == (byte)'l')
                {
                    hasSmplChunk = true;
                    if (chunkSize >= 60 && TryReadExact(stream, smplBuf))
                    {
                        uint loopCount = BinaryPrimitives.ReadUInt32LittleEndian(smplBuf.Slice(28, 4));
                        if (loopCount > 0)
                        {
                            loopStart = BinaryPrimitives.ReadUInt32LittleEndian(smplBuf.Slice(44, 4));
                            loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(smplBuf.Slice(48, 4));
                        }
                    }
                }

                if (paddedNext > stream.Length)
                {
                    break;
                }

                stream.Seek(paddedNext, SeekOrigin.Begin);
            }

            if (!foundFmt || channels <= 0 || sampleRate <= 0)
            {
                return false;
            }

            int frameBytes = blockAlign > 0 ? blockAlign : Math.Max(1, channels * Math.Max(1, bitsPerSample / 8));
            sampleCount = dataBytes > 0 ? dataBytes / frameBytes : 0;
            durationSeconds = sampleRate > 0 ? (double)sampleCount / sampleRate : 0d;
            return true;
        }

        public static void AppendSmplChunkInPlace(Stream wavStream, int sampleRate, uint loopStartSample, uint loopEndSample)
        {
            wavStream.Seek(0, SeekOrigin.End);
            if ((wavStream.Length & 1L) != 0)
            {
                wavStream.WriteByte(0);
            }

            Span<byte> smpl = stackalloc byte[68];
            smpl.Clear();
            smpl[0] = (byte)'s';
            smpl[1] = (byte)'m';
            smpl[2] = (byte)'p';
            smpl[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(4, 4), 60u);
            uint samplePeriodNs = sampleRate > 0 ? (uint)Math.Round(1_000_000_000.0 / sampleRate) : 0u;
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.Slice(56, 4), loopEndSample);
            wavStream.Write(smpl);

            long riffPayload = wavStream.Length - 8;
            if (riffPayload <= uint.MaxValue)
            {
                Span<byte> sizeBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, (uint)riffPayload);
                wavStream.Seek(4, SeekOrigin.Begin);
                wavStream.Write(sizeBytes);
            }
        }

        private static bool TryReadExact(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination.Slice(offset));
                if (read <= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly List<IDisposable> _items = new();

            public CompositeDisposable(IEnumerable<FileStream> files, IDisposable? extra)
            {
                foreach (var f in files)
                {
                    _items.Add(f);
                }

                if (extra != null)
                {
                    _items.Add(extra);
                }
            }

            public void Dispose()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    _items[i].Dispose();
                }
            }
        }
    }
}
