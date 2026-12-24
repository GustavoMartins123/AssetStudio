#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public sealed class WwiseAudioModule :
        IExternalMiddlewareModule,
        IExternalResourceDetector,
        IExternalContainerReader,
        IExternalAudioDecoder,
        IExternalStreamingAudioDecoder
    {
        public const string DefaultModuleId = "wwise-audio";
        public const string BnkFormatId = "wwise-bnk";
        public const string WemFormatId = "wwise-wem";
        public const string PckFormatId = "wwise-pck";

        private static readonly string[] Extensions = { ".bnk", ".wem", ".pck" };

        private static readonly HashSet<string> DecodableCodecs = new(StringComparer.OrdinalIgnoreCase)
        {
            "PCM",
            "IEEE_FLOAT",
            "IMA_ADPCM",
            "WWISE_IMA_ADPCM",
            "WWISE_XBOX_IMA_ADPCM",
            "Wwise/MS-ADPCM",
            "WWISE_VORBIS",
            "WWISE_OPUS_WEM",
            "WWISE_OPUS_NX",
            "WWISE_OPUS",
            "XMA",
            "XMA2"
        };

        private readonly DefaultExternalResourcePreviewer _previewer;
        private readonly WwiseResourceExporter _exporter;

        public WwiseAudioModule()
        {
            _previewer = new DefaultExternalResourcePreviewer(this);
            _exporter = new WwiseResourceExporter(this);
        }

        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; set; }

        public string ModuleId => DefaultModuleId;
        public string DisplayName => "Wwise Audio (.bnk / .wem / .pck)";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "Wwise Audio Module",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# managed streaming Wwise SoundBank (.bnk), SoundBank Package (.pck / AKPK with optional user-supplied seeded-XOR key profiles), and WEM (.wem) parser with PCM/IEEE-Float/IMA-ADPCM WAV decoding, Wwise Vorbis (0xFFFF) Ogg Vorbis reconstruction, Wwise Opus (0x3039/0x3040/0x3041) lossless RFC 7845 OggOpus (.opus) repacking, and Wwise XMA/XMA2 (0x0165/0x0166) 2048-byte packet parsing and lossless RIFF-XMA2 (.xma) container extraction without proprietary SDKs or native libraries.",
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
            bool hasAkpk = WwisePackageReader.HasAkpkSignature(header);
            bool hasBnkExt = ext == ".bnk";
            bool hasWemExt = ext == ".wem";
            bool hasPckExt = ext == ".pck";
            string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;
            bool hasConfiguredPckMagic = !hasAkpk && WwisePackageReader.MatchesAnyConfiguredMagic(header, matchPath, KeyProfiles);

            if (hasAkpk || hasConfiguredPckMagic || hasPckExt)
            {
                var evidence = new List<string>(2);
                if (hasAkpk) evidence.Add("signature:AKPK");
                else if (hasConfiguredPckMagic) evidence.Add("signature:configured-pck-magic");
                if (hasPckExt) evidence.Add("extension:.pck");

                bool matchedSig = hasAkpk || hasConfiguredPckMagic;
                double confidence = (matchedSig, hasPckExt) switch
                {
                    (true, true) => 1.0,
                    (true, false) => 0.94,
                    (false, true) => 0.68,
                    _ => 0.0
                };

                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = ModuleId,
                    FormatId = PckFormatId,
                    DisplayName = "Wwise SoundBank Package (.pck)",
                    Kind = ExternalResourceKind.AudioArchive,
                    Confidence = confidence,
                    MatchedBySignature = matchedSig,
                    MatchedByExtension = hasPckExt,
                    Evidence = evidence
                };
            }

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

            using Stream? stream = OpenInputStream(input, limits, out long sourceSize, out string? loadError);
            if (stream == null)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = loadError ?? "Unable to read Wwise container input."
                };
            }

            return ReadContainerFromStream(input, stream, sourceSize, limits, KeyProfiles, cancellationToken);
        }

        /// <summary>
        /// Inspects a Wwise <c>.bnk</c>, <c>.wem</c>, or <c>.pck</c> container directly from any seekable
        /// <see cref="Stream"/> (for example a virtual archive stream) without writing temporary files or
        /// buffering full archive payloads into RAM.
        /// </summary>
        public ExternalContainerReadResult ReadContainer(
            Stream stream,
            string virtualPath,
            ExternalResourceLimits? limits = null,
            ExternalMiddlewareKeyProfileSet? keyProfiles = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise streaming container reader requires a readable and seekable stream.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            cancellationToken.ThrowIfCancellationRequested();
            limits.EnsureWithinSizeLimit(stream.Length, string.IsNullOrWhiteSpace(virtualPath) ? "wwise-stream" : Path.GetFileName(virtualPath));

            int probeLen = (int)Math.Min(stream.Length, ExternalDiscoveryInput.DefaultHeaderProbeBytes);
            byte[] headerBytes = probeLen > 0 ? new byte[probeLen] : Array.Empty<byte>();
            stream.Position = 0;
            if (probeLen > 0)
            {
                int read = ReadExactOrEof(stream, headerBytes);
                if (read < probeLen)
                {
                    Array.Resize(ref headerBytes, read);
                }
            }

            stream.Position = 0;
            string safePath = string.IsNullOrWhiteSpace(virtualPath) ? "virtual.pck" : virtualPath;
            var input = new ExternalDiscoveryInput
            {
                FilePath = safePath,
                RelativePath = safePath,
                Extension = ExternalDiscoveryInput.NormalizeExtension(safePath),
                FileSizeBytes = stream.Length,
                HeaderSignatureBytes = headerBytes
            };

            return ReadContainerFromStream(input, stream, stream.Length, limits, keyProfiles ?? KeyProfiles, cancellationToken);
        }

        private ExternalContainerReadResult ReadContainerFromStream(
            ExternalDiscoveryInput input,
            Stream stream,
            long sourceSize,
            ExternalResourceLimits limits,
            ExternalMiddlewareKeyProfileSet? activeKeyProfiles,
            CancellationToken cancellationToken)
        {
            stream.Position = 0;
            Span<byte> probe = stackalloc byte[12];
            int probeRead = ReadExactOrEof(stream, probe);
            stream.Position = 0;
            ReadOnlySpan<byte> header = probe.Slice(0, probeRead);

            if (WwiseBankParser.HasBkhdSignature(header))
            {
                return ReadBnkContainer(input, stream, sourceSize, limits, cancellationToken);
            }

            if (WwiseWemParser.HasRiffWaveSignature(header))
            {
                return ReadWemContainer(input, stream, sourceSize, limits, cancellationToken);
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(
                string.IsNullOrEmpty(input.Extension) ? input.FilePath : input.Extension);
            string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;

            if (WwisePackageReader.HasAkpkSignature(header)
                || ext == ".pck"
                || WwisePackageReader.MatchesAnyConfiguredMagic(header, matchPath, activeKeyProfiles))
            {
                return ReadPckContainer(input, stream, sourceSize, limits, activeKeyProfiles, cancellationToken);
            }

            return new ExternalContainerReadResult
            {
                Success = false,
                ErrorMessage = "Input does not start with a Wwise 'BKHD' (.bnk), 'RIFF/WAVE' (.wem), or 'AKPK' (.pck) header."
            };
        }

        public bool CanDecodeCodec(string codec)
        {
            return !string.IsNullOrWhiteSpace(codec) && DecodableCodecs.Contains(codec.Trim());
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

            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                errorMessage = $"Wwise stream '{stream.Name}' is protected ({stream.ProtectionStatus}); protection bypass is not performed.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("WWISE_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                };
                return false;
            }

            if (!CanDecodeCodec(stream.Codec))
            {
                errorMessage = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Wwise codec '{stream.Codec}' is not decodable by the managed PCM/ADPCM decoder.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("WWISE_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, errorMessage, stream.Id)
                };
                return false;
            }

            Stream? containerStream = null;
            long containerLen = 0;
            string? loadError = null;
            string? compWemPath = null;
            bool isCompanionWem = stream.Metadata != null
                && stream.Metadata.TryGetValue("companionWemPath", out compWemPath)
                && !string.IsNullOrWhiteSpace(compWemPath);

            if (isCompanionWem && File.Exists(compWemPath!))
            {
                var fi = new FileInfo(compWemPath!);
                limits.EnsureWithinSizeLimit(fi.Length, Path.GetFileName(compWemPath!));
                containerStream = new FileStream(compWemPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.RandomAccess);
                containerLen = containerStream.Length;
            }
            else
            {
                containerStream = OpenInputStream(input, limits, out containerLen, out loadError);
            }

            if (containerStream == null)
            {
                errorMessage = loadError ?? "Unable to load Wwise container for streaming decode.";
                return false;
            }

            bool transferredContainer = false;
            try
            {
                string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;
                if (!TryOpenWemSliceStream(
                        containerStream,
                        containerLen,
                        matchPath,
                        stream,
                        options?.KeyProfiles,
                        KeyProfiles,
                        out Stream? wemSubStream,
                        out _,
                        out string? sliceError,
                        out bool sliceProtected)
                    || wemSubStream == null)
                {
                    errorMessage = sliceError ?? $"Wwise stream '{stream.Id}' has invalid payload bounds.";
                    if (sliceProtected)
                    {
                        diagnostics = new[]
                        {
                            new ExternalDiagnostic(
                                "WWISE_DECODE_PROTECTED",
                                ExternalDiagnosticSeverity.Warning,
                                errorMessage,
                                stream.Id)
                        };
                    }
                    return false;
                }

                WwiseWemInfo wemInfo;
                try
                {
                    wemInfo = WwiseWemParser.Parse(wemSubStream, limits, cancellationToken);
                }
                catch
                {
                    wemSubStream.Dispose();
                    throw;
                }

                bool opened = WwiseWemPcmStream.TryOpen(
                    wemSubStream,
                    leaveOpen: false,
                    out IAudioPcmStream? innerStream,
                    out string? openError,
                    wemInfo,
                    options?.MaxDurationSeconds,
                    downmixToStereo: false,
                    cancellationToken);

                if (!opened || innerStream == null)
                {
                    errorMessage = openError ?? $"Failed to open Wwise stream '{stream.Name}'.";
                    diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            wemInfo.IsEncrypted ? "WWISE_DECODE_PROTECTED" : "WWISE_DECODE_FAILED",
                            ExternalDiagnosticSeverity.Warning,
                            errorMessage,
                            stream.Id)
                    };
                    return false;
                }

                if (innerStream is WwiseTempFilePcmStream)
                {
                    pcmStream = innerStream;
                }
                else
                {
                    pcmStream = new WwiseOwnedPcmStream(innerStream, containerStream);
                    transferredContainer = true;
                }

                return true;
            }
            finally
            {
                if (!transferredContainer)
                {
                    containerStream.Dispose();
                }
            }
        }

        private sealed class WwiseOwnedPcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private IDisposable? _owner;
            private bool _disposed;

            public WwiseOwnedPcmStream(IAudioPcmStream inner, IDisposable owner)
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

            Stream? containerStream = null;
            long containerLen = 0;
            string? loadError = null;
            string? compWemPath = null;
            bool isCompanionWem = stream.Metadata != null
                && stream.Metadata.TryGetValue("companionWemPath", out compWemPath)
                && !string.IsNullOrWhiteSpace(compWemPath);

            if (isCompanionWem && File.Exists(compWemPath!))
            {
                var fi = new FileInfo(compWemPath!);
                limits.EnsureWithinSizeLimit(fi.Length, Path.GetFileName(compWemPath!));
                containerStream = new FileStream(compWemPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.RandomAccess);
                containerLen = containerStream.Length;
            }
            else
            {
                containerStream = OpenInputStream(input, limits, out containerLen, out loadError);
            }

            using (containerStream)
            {
                if (containerStream == null)
                {
                    return new ExternalDecodeResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        ErrorMessage = loadError ?? "Unable to load Wwise container for decoding."
                    };
                }

                string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;
                return DecodeStreamFromContainer(
                    containerStream,
                    containerLen,
                    matchPath,
                    stream,
                    options,
                    limits,
                    cancellationToken);
            }
        }

        /// <summary>
        /// Decodes an inspected Wwise stream directly from a seekable container <see cref="Stream"/>
        /// (<c>.bnk</c>, <c>.wem</c>, or <c>.pck</c>) without touching the filesystem or buffering the container.
        /// </summary>
        public ExternalDecodeResult DecodeStream(
            Stream containerStream,
            string virtualPath,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(containerStream);
            ArgumentNullException.ThrowIfNull(stream);
            if (!containerStream.CanRead || !containerStream.CanSeek)
            {
                throw new ArgumentException("Wwise streaming audio decoder requires a readable and seekable stream.", nameof(containerStream));
            }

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

            return DecodeStreamFromContainer(
                containerStream,
                containerStream.Length,
                virtualPath ?? string.Empty,
                stream,
                options,
                limits,
                cancellationToken);
        }

        /// <summary>
        /// Exports streams from an already-opened seekable Wwise container <see cref="Stream"/>
        /// (<c>.bnk</c>, <c>.wem</c>, or <c>.pck</c>) directly into <paramref name="outputDirectory"/>.
        /// </summary>
        public ExternalExportResult ExportFromStream(
            Stream containerStream,
            string virtualPath,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return _exporter.ExportFromStream(
                containerStream,
                virtualPath,
                descriptor,
                outputDirectory,
                options,
                cancellationToken);
        }

        private ExternalDecodeResult DecodeStreamFromContainer(
            Stream containerStream,
            long containerLen,
            string matchPath,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            if (!TryOpenWemSliceStream(
                    containerStream,
                    containerLen,
                    matchPath,
                    stream,
                    options?.KeyProfiles,
                    KeyProfiles,
                    out Stream? wemSubStream,
                    out long wemLength,
                    out string? sliceError,
                    out bool sliceProtected)
                || wemSubStream == null)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = sliceProtected,
                    ErrorMessage = sliceError ?? $"Wwise stream '{stream.Id}' has invalid payload bounds.",
                    Diagnostics = sliceProtected
                        ? new[]
                        {
                            new ExternalDiagnostic(
                                "WWISE_DECODE_PROTECTED",
                                ExternalDiagnosticSeverity.Warning,
                                sliceError ?? "Protected Wwise PCK entry requires matching key profile.",
                                stream.Id)
                        }
                        : Array.Empty<ExternalDiagnostic>()
                };
            }

            using (wemSubStream)
            {
                var wemInfo = WwiseWemParser.Parse(wemSubStream, limits, cancellationToken);
                double maxDuration = options?.MaxDurationSeconds ?? 0.0;

                using var outMs = new MemoryStream();
                var decodeOut = WwiseWemParser.DecodeToPcmWavStream(
                    wemSubStream,
                    outMs,
                    wemInfo,
                    maxDurationSeconds: maxDuration,
                    maxOutputBytes: limits.MaxDecompressedBytes > 0 && limits.MaxDecompressedBytes < long.MaxValue ? limits.MaxDecompressedBytes : null,
                    injectSmplLoopChunk: true,
                    cancellationToken: cancellationToken);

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

                byte[] outBytes = outMs.ToArray();
                limits.EnsureWithinDecompressedSizeLimit(outBytes.Length, wemLength, $"Wwise stream {stream.Id}");

                int sampleRate = wemInfo.SampleRate;
                int channels = wemInfo.Channels;
                int bitsPerSample = 16;
                double duration = decodeOut.DurationSeconds > 0 ? decodeOut.DurationSeconds : wemInfo.DurationSeconds;

                if (decodeOut.OutputFormat == "WAV" && AudioMetadataExporter.TryInspectWav(outBytes, out var wavInfo))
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
                    IsTruncated = decodeOut.IsTruncated
                };
            }
        }

        private ExternalContainerReadResult ReadPckContainer(
            ExternalDiscoveryInput input,
            Stream stream,
            long sourceSize,
            ExternalResourceLimits limits,
            ExternalMiddlewareKeyProfileSet? activeKeyProfiles,
            CancellationToken cancellationToken)
        {
            string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;
            var parsed = WwisePackageReader.Parse(stream, limits, matchPath, activeKeyProfiles, cancellationToken);
            var diagnostics = new List<ExternalDiagnostic>(parsed.Diagnostics.Count);
            for (int i = 0; i < parsed.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    parsed.IsProtectedOrEncrypted ? "WWISE_PCK_PROTECTED" : "WWISE_PCK_PARSE_INFO",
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
                        : (parsed.IsProtectedOrEncrypted
                            ? "Wwise package (.pck) is protected or obfuscated; supply a matching SeededFnvXorProfile."
                            : "Input is not a valid Wwise SoundBank Package (.pck).")
                };
            }

            var streams = new List<ExternalStreamDescriptor>();
            var events = new List<ExternalEventDescriptor>();
            var usedStreamIds = new HashSet<string>(StringComparer.Ordinal);
            var streamedWemIdToStreamId = new Dictionary<ulong, string>();
            bool anyEncrypted = false;
            int bankCount = 0;
            int streamedCount = 0;
            int externalCount = 0;

            // Index streamed/external WEM IDs first so SoundBank HIRC events can link to package-level streamed WEMs.
            for (int i = 0; i < parsed.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = parsed.Entries[i];
                if (entry.Kind == WwisePackageEntryKind.SoundBank)
                {
                    continue;
                }

                if (entry.Kind == WwisePackageEntryKind.StreamedWem) streamedCount++;
                else externalCount++;

                string kindPrefix = entry.Kind == WwisePackageEntryKind.ExternalSource ? "ext" : "wem";
                string baseId = string.IsNullOrWhiteSpace(entry.LanguageName)
                    ? $"pck-{kindPrefix}-{entry.Id}"
                    : $"pck-{entry.LanguageName}-{kindPrefix}-{entry.Id}";
                string streamId = MakeUniqueId(baseId, usedStreamIds);
                streamedWemIdToStreamId.TryAdd(entry.Id, streamId);

                string streamName = string.IsNullOrWhiteSpace(entry.LanguageName)
                    ? (entry.Kind == WwisePackageEntryKind.ExternalSource ? $"ext_{entry.Id}" : entry.Id.ToString(CultureInfo.InvariantCulture))
                    : (entry.Kind == WwisePackageEntryKind.ExternalSource ? $"{entry.LanguageName}_ext_{entry.Id}" : $"{entry.LanguageName}_{entry.Id}");

                WwiseWemInfo? wem = null;
                string? parseErr = null;
                try
                {
                    using Stream entryStream = WwisePackageReader.OpenEntryStream(stream, entry, parsed.AppliedProfile, leavePackageOpen: true);
                    wem = WwiseWemParser.Parse(entryStream, limits, cancellationToken);
                    if (!wem.IsValid)
                    {
                        parseErr = wem.Diagnostic ?? "Invalid WEM stream inside Wwise PCK.";
                    }
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    parseErr = ex.Message;
                }

                bool isEnc = wem?.IsEncrypted ?? false;
                if (isEnc)
                {
                    anyEncrypted = true;
                }

                var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceKind"] = entry.Kind == WwisePackageEntryKind.ExternalSource ? "pck-external" : "pck-wem",
                    ["pckEntryKind"] = entry.Kind.ToString(),
                    ["pckEntryId"] = entry.Id.ToString(CultureInfo.InvariantCulture),
                    ["pckEntrySeed"] = entry.IdLow.ToString(CultureInfo.InvariantCulture),
                    ["pckEntryOffset"] = entry.Offset.ToString(CultureInfo.InvariantCulture),
                    ["pckEntryLength"] = entry.Length.ToString(CultureInfo.InvariantCulture),
                    ["wemOffset"] = "0",
                    ["wemLength"] = entry.Length.ToString(CultureInfo.InvariantCulture)
                };
                if (!string.IsNullOrWhiteSpace(entry.LanguageName)) streamMeta["pckLanguage"] = entry.LanguageName;
                if (entry.LanguageId != 0) streamMeta["pckLanguageId"] = entry.LanguageId.ToString(CultureInfo.InvariantCulture);
                if (parsed.IsObfuscated) streamMeta["pckObfuscated"] = "true";
                if (parsed.AppliedProfile != null && !string.IsNullOrWhiteSpace(parsed.AppliedProfile.Name))
                {
                    streamMeta["pckProfileName"] = parsed.AppliedProfile.Name;
                }

                AppendWemMetadata(streamMeta, wem);

                string? unsupportedReason = parseErr ?? wem?.Diagnostic;
                streams.Add(new ExternalStreamDescriptor
                {
                    Id = streamId,
                    Name = streamName,
                    Codec = wem?.IsValid == true ? wem.CodecName : "Unknown",
                    Channels = wem?.Channels ?? 0,
                    SampleRate = wem?.SampleRate ?? 0,
                    BitsPerSample = wem?.BitsPerSample ?? 0,
                    DurationSeconds = wem?.DurationSeconds ?? 0.0,
                    SampleCount = wem?.SampleCount ?? 0L,
                    LoopStart = wem?.LoopStartSample,
                    LoopEnd = wem?.LoopEndSample,
                    IsLooping = wem?.HasLoop ?? false,
                    IsEncrypted = isEnc,
                    IsDecodable = wem?.IsValid == true && wem.IsDecodable,
                    ProtectionStatus = isEnc ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    SizeBytes = entry.Length,
                    OffsetBytes = entry.Offset,
                    UnsupportedReason = unsupportedReason,
                    Metadata = streamMeta
                });

                if (!string.IsNullOrEmpty(unsupportedReason))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        isEnc ? "WWISE_STREAM_ENCRYPTED" : "WWISE_STREAM_UNSUPPORTED_CODEC",
                        isEnc ? ExternalDiagnosticSeverity.Warning : ExternalDiagnosticSeverity.Loss,
                        unsupportedReason,
                        streamId));
                }
            }

            // Now lazily inspect embedded SoundBanks without buffering bank payloads.
            for (int i = 0; i < parsed.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = parsed.Entries[i];
                if (entry.Kind != WwisePackageEntryKind.SoundBank)
                {
                    continue;
                }

                bankCount++;
                WwiseBankParseResult bank;
                try
                {
                    using Stream bankStream = WwisePackageReader.OpenEntryStream(stream, entry, parsed.AppliedProfile, leavePackageOpen: true);
                    bank = WwiseBankParser.Parse(bankStream, limits, cancellationToken);
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "WWISE_PCK_BANK_PARSE_ERROR",
                        ExternalDiagnosticSeverity.Warning,
                        $"Failed to inspect SoundBank {entry.Id} in PCK: {ex.Message}",
                        $"bank-{entry.Id}"));
                    continue;
                }

                for (int d = 0; d < bank.Diagnostics.Count; d++)
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "WWISE_BNK_PARSE_INFO",
                        ExternalDiagnosticSeverity.Warning,
                        bank.Diagnostics[d],
                        $"bank-{entry.Id}"));
                }

                if (!bank.IsValid)
                {
                    continue;
                }

                string bankLabel = bank.BankNames.TryGetValue(bank.BankId, out var resolvedBankName) && !string.IsNullOrWhiteSpace(resolvedBankName)
                    ? resolvedBankName
                    : $"bank_{entry.Id}";

                var mediaIdToStreamId = new Dictionary<uint, string>(bank.EmbeddedMedia.Count);
                for (int m = 0; m < bank.EmbeddedMedia.Count; m++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var media = bank.EmbeddedMedia[m];
                    var wem = media.WemInfo;
                    string baseId = string.IsNullOrWhiteSpace(entry.LanguageName)
                        ? $"pck-bnk-{entry.Id}-wem-{media.MediaId}"
                        : $"pck-{entry.LanguageName}-bnk-{entry.Id}-wem-{media.MediaId}";
                    string streamId = MakeUniqueId(baseId, usedStreamIds);
                    mediaIdToStreamId[media.MediaId] = streamId;

                    bool isEnc = wem?.IsEncrypted ?? false;
                    if (isEnc)
                    {
                        anyEncrypted = true;
                    }

                    long mediaOffset = media.DataOffsetInContainerLong > 0 || media.DataOffsetInContainer == 0
                        ? media.DataOffsetInContainerLong
                        : media.DataOffsetInContainer;
                    long mediaSize = media.DataSizeLong > 0 ? media.DataSizeLong : media.DataSize;

                    var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sourceKind"] = "pck-bnk-wem",
                        ["pckEntryKind"] = "SoundBank",
                        ["pckBankId"] = entry.Id.ToString(CultureInfo.InvariantCulture),
                        ["pckEntrySeed"] = entry.IdLow.ToString(CultureInfo.InvariantCulture),
                        ["pckEntryOffset"] = entry.Offset.ToString(CultureInfo.InvariantCulture),
                        ["pckEntryLength"] = entry.Length.ToString(CultureInfo.InvariantCulture),
                        ["mediaId"] = media.MediaId.ToString(CultureInfo.InvariantCulture),
                        ["wemOffset"] = mediaOffset.ToString(CultureInfo.InvariantCulture),
                        ["wemLength"] = mediaSize.ToString(CultureInfo.InvariantCulture)
                    };
                    if (!string.IsNullOrWhiteSpace(entry.LanguageName)) streamMeta["pckLanguage"] = entry.LanguageName;
                    if (entry.LanguageId != 0) streamMeta["pckLanguageId"] = entry.LanguageId.ToString(CultureInfo.InvariantCulture);
                    if (parsed.IsObfuscated) streamMeta["pckObfuscated"] = "true";
                    if (parsed.AppliedProfile != null && !string.IsNullOrWhiteSpace(parsed.AppliedProfile.Name))
                    {
                        streamMeta["pckProfileName"] = parsed.AppliedProfile.Name;
                    }

                    AppendWemMetadata(streamMeta, wem);

                    string streamName = string.IsNullOrWhiteSpace(entry.LanguageName)
                        ? $"{bankLabel}_{media.MediaId}"
                        : $"{entry.LanguageName}_{bankLabel}_{media.MediaId}";

                    streams.Add(new ExternalStreamDescriptor
                    {
                        Id = streamId,
                        Name = streamName,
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
                        SizeBytes = mediaSize,
                        OffsetBytes = entry.Offset + mediaOffset,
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

                for (int e = 0; e < bank.Events.Count; e++)
                {
                    var evt = bank.Events[e];
                    var linkedStreamIds = new List<string>(evt.LinkedMediaIds.Count);
                    for (int m = 0; m < evt.LinkedMediaIds.Count; m++)
                    {
                        uint mid = evt.LinkedMediaIds[m];
                        if (mediaIdToStreamId.TryGetValue(mid, out var sid))
                        {
                            linkedStreamIds.Add(sid);
                        }
                        else if (streamedWemIdToStreamId.TryGetValue(mid, out var pkgSid))
                        {
                            linkedStreamIds.Add(pkgSid);
                        }
                        else
                        {
                            linkedStreamIds.Add($"wem-{mid}");
                        }
                    }

                    var evtMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["pckBankId"] = entry.Id.ToString(CultureInfo.InvariantCulture),
                        ["objectId"] = evt.ObjectId.ToString(CultureInfo.InvariantCulture),
                        ["actionCount"] = evt.ActionIds.Count.ToString(CultureInfo.InvariantCulture)
                    };
                    if (!string.IsNullOrWhiteSpace(entry.LanguageName)) evtMeta["pckLanguage"] = entry.LanguageName;

                    events.Add(new ExternalEventDescriptor
                    {
                        Id = $"wwise-pck-bnk-{entry.Id}-event-{evt.ObjectId}",
                        Name = $"Event_{evt.ObjectId}",
                        StreamIds = linkedStreamIds,
                        Metadata = evtMeta
                    });
                }
            }

            var resMeta = new Dictionary<string, string>(parsed.Metadata, StringComparer.Ordinal)
            {
                ["bankEntryCount"] = bankCount.ToString(CultureInfo.InvariantCulture),
                ["streamedWemCount"] = streamedCount.ToString(CultureInfo.InvariantCulture),
                ["externalSourceCount"] = externalCount.ToString(CultureInfo.InvariantCulture),
                ["discoveredStreamCount"] = streams.Count.ToString(CultureInfo.InvariantCulture)
            };

            string displayName = !string.IsNullOrWhiteSpace(input.FileName)
                ? Path.GetFileNameWithoutExtension(input.FileName)
                : "wwise_package";

            var detection = Detect(input);
            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = $"wwise-pck:{(input.RelativePath ?? input.FilePath)}",
                ModuleId = ModuleId,
                FormatId = PckFormatId,
                DisplayName = displayName,
                Kind = ExternalResourceKind.AudioArchive,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = sourceSize,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.94,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Streams = streams,
                Events = events,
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

        private static void AppendWemMetadata(Dictionary<string, string> streamMeta, WwiseWemInfo? wem)
        {
            if (wem == null)
            {
                return;
            }

            streamMeta["formatTag"] = $"0x{wem.FormatTag:X4}";
            if (wem.HasVorbChunk) streamMeta["hasVorbChunk"] = "true";
            if (wem.HasJunkChunk) streamMeta["hasJunkChunk"] = "true";
            if (wem.HasAkdChunk) streamMeta["hasAkdChunk"] = "true";
            if (wem.HasSeekChunk) streamMeta["hasSeekChunk"] = "true";
            if (wem.HasXma2Chunk) streamMeta["hasXma2Chunk"] = "true";
            if (WwiseOpusExtractor.IsOpusFormatTag(wem.FormatTag))
            {
                streamMeta["opusFraming"] = wem.OpusFraming.ToString();
                streamMeta["opusPreSkip"] = wem.OpusPreSkip.ToString(CultureInfo.InvariantCulture);
                streamMeta["opusPacketCount"] = wem.OpusPacketCount.ToString(CultureInfo.InvariantCulture);
            }
            else if (WwiseXma2Extractor.IsXmaFormatTag(wem.FormatTag) || wem.HasXma2Chunk)
            {
                streamMeta["xma2NumStreams"] = wem.Xma2NumStreams.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2BytesPerBlock"] = wem.Xma2BytesPerBlock.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2BlockCount"] = wem.Xma2BlockCount.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2PacketCount"] = wem.Xma2PacketCount.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2EncoderVersion"] = wem.Xma2EncoderVersion.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2ContainerExtractable"] = "true";
            }
        }

        private static string MakeUniqueId(string baseId, HashSet<string> usedIds)
        {
            if (usedIds.Add(baseId))
            {
                return baseId;
            }

            int suffix = 2;
            while (true)
            {
                string candidate = $"{baseId}#{suffix.ToString(CultureInfo.InvariantCulture)}";
                if (usedIds.Add(candidate))
                {
                    return candidate;
                }

                suffix++;
            }
        }

        internal static bool TryOpenWemSliceStream(
            Stream containerStream,
            long containerLength,
            string matchPath,
            ExternalStreamDescriptor stream,
            ExternalMiddlewareKeyProfileSet? primaryProfiles,
            ExternalMiddlewareKeyProfileSet? fallbackProfiles,
            out Stream? wemStream,
            out long wemLength,
            out string? error,
            out bool isProtected)
        {
            wemStream = null;
            wemLength = 0;
            error = null;
            isProtected = false;

            string? sourceKind = null;
            stream.Metadata?.TryGetValue("sourceKind", out sourceKind);

            if (sourceKind is "pck-wem" or "pck-external" or "pck-bnk-wem")
            {
                if (stream.Metadata == null
                    || !stream.Metadata.TryGetValue("pckEntryOffset", out var entryOffStr)
                    || !stream.Metadata.TryGetValue("pckEntryLength", out var entryLenStr)
                    || !long.TryParse(entryOffStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long entryOffset)
                    || !long.TryParse(entryLenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long entryLength)
                    || entryOffset < 0
                    || entryLength <= 0
                    || entryOffset > containerLength - entryLength)
                {
                    error = $"Wwise PCK stream '{stream.Id}' has invalid package entry bounds.";
                    return false;
                }

                uint entrySeed = 0;
                if (stream.Metadata.TryGetValue("pckEntrySeed", out var seedStr))
                {
                    uint.TryParse(seedStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out entrySeed);
                }

                bool isObfuscated = stream.Metadata.TryGetValue("pckObfuscated", out var obfStr)
                    && obfStr.Equals("true", StringComparison.OrdinalIgnoreCase);
                stream.Metadata.TryGetValue("pckProfileName", out var profileName);

                WwisePackageEntryKind entryKind = sourceKind switch
                {
                    "pck-bnk-wem" => WwisePackageEntryKind.SoundBank,
                    "pck-external" => WwisePackageEntryKind.ExternalSource,
                    _ => WwisePackageEntryKind.StreamedWem
                };

                SeededFnvXorProfile? profile = null;
                if (isObfuscated)
                {
                    profile = ResolveSeededFnvXorProfileForEntry(
                        containerStream,
                        entryOffset,
                        entryLength,
                        entryKind,
                        entrySeed,
                        matchPath,
                        profileName,
                        primaryProfiles,
                        fallbackProfiles);

                    if (profile == null)
                    {
                        isProtected = true;
                        error = $"Wwise PCK stream '{stream.Id}' requires a matching SeededFnvXorProfile.";
                        return false;
                    }
                }

                Stream entrySlice = WwisePackageReader.OpenEntrySlice(
                    containerStream,
                    entryOffset,
                    entryLength,
                    entryKind,
                    entrySeed,
                    profile,
                    leavePackageOpen: true);

                if (sourceKind == "pck-bnk-wem")
                {
                    if (!TryResolveWemSlice(stream, entryLength, out long innerWemOffset, out long innerWemLength))
                    {
                        entrySlice.Dispose();
                        error = $"Wwise PCK SoundBank stream '{stream.Id}' has invalid embedded WEM bounds.";
                        return false;
                    }

                    wemStream = new SubStream(entrySlice, innerWemOffset, innerWemLength, leaveOpen: false);
                    wemLength = innerWemLength;
                    return true;
                }

                wemStream = entrySlice;
                wemLength = entryLength;
                return true;
            }

            if (!TryResolveWemSlice(stream, containerLength, out long wemOffset, out long resolvedWemLength))
            {
                error = $"Wwise stream '{stream.Id}' has invalid payload bounds.";
                return false;
            }

            wemStream = new SubStream(containerStream, wemOffset, resolvedWemLength, leaveOpen: true);
            wemLength = resolvedWemLength;
            return true;
        }

        private static SeededFnvXorProfile? ResolveSeededFnvXorProfileForEntry(
            Stream containerStream,
            long entryOffset,
            long entryLength,
            WwisePackageEntryKind entryKind,
            uint entrySeed,
            string matchPath,
            string? profileName,
            ExternalMiddlewareKeyProfileSet? primaryProfiles,
            ExternalMiddlewareKeyProfileSet? fallbackProfiles)
        {
            var candidates = new List<SeededFnvXorProfile>();
            CollectCandidateProfiles(primaryProfiles, matchPath, profileName, candidates);
            CollectCandidateProfiles(fallbackProfiles, matchPath, profileName, candidates);

            if (candidates.Count == 0)
            {
                return null;
            }

            if (candidates.Count == 1 || entryLength < 4)
            {
                return candidates[0];
            }

            Span<byte> head4 = stackalloc byte[4];
            containerStream.Position = entryOffset;
            if (ReadExactOrEof(containerStream, head4) == 4)
            {
                Span<byte> test = stackalloc byte[4];
                for (int i = 0; i < candidates.Count; i++)
                {
                    var p = candidates[i];
                    head4.CopyTo(test);
                    SeededFnvXorTransform.TransformInPlace(test, entrySeed, 0, p.Multiplier, p.XorConstant);
                    bool validSig = entryKind == WwisePackageEntryKind.SoundBank
                        ? (test[0] == (byte)'B' && test[1] == (byte)'K' && test[2] == (byte)'H' && test[3] == (byte)'D')
                        : (test[0] == (byte)'R' && test[1] == (byte)'I' && test[2] == (byte)'F' && (test[3] == (byte)'F' || test[3] == (byte)'X'));
                    if (validSig)
                    {
                        return p;
                    }
                }
            }

            return candidates[0];
        }

        private static void CollectCandidateProfiles(
            ExternalMiddlewareKeyProfileSet? set,
            string matchPath,
            string? preferredName,
            List<SeededFnvXorProfile> destination)
        {
            if (set == null || set.SeededFnvXorProfiles.Count == 0)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                for (int i = 0; i < set.SeededFnvXorProfiles.Count; i++)
                {
                    var p = set.SeededFnvXorProfiles[i];
                    if (p.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase) && !destination.Contains(p))
                    {
                        destination.Add(p);
                    }
                }
            }

            var resolved = set.ResolveSeededFnvXorProfiles(matchPath);
            for (int i = 0; i < resolved.Count; i++)
            {
                if (!destination.Contains(resolved[i]))
                {
                    destination.Add(resolved[i]);
                }
            }
        }

        private ExternalContainerReadResult ReadBnkContainer(
            ExternalDiscoveryInput input,
            Stream stream,
            long sourceSize,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var parsed = WwiseBankParser.Parse(stream, limits, cancellationToken);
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

                long mediaOffset = media.DataOffsetInContainerLong > 0 || media.DataOffsetInContainer == 0
                    ? media.DataOffsetInContainerLong
                    : media.DataOffsetInContainer;
                long mediaSize = media.DataSizeLong > 0 ? media.DataSizeLong : media.DataSize;

                var streamMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceKind"] = "bnk",
                    ["mediaId"] = media.MediaId.ToString(CultureInfo.InvariantCulture),
                    ["wemOffset"] = mediaOffset.ToString(CultureInfo.InvariantCulture),
                    ["wemLength"] = mediaSize.ToString(CultureInfo.InvariantCulture)
                };

                if (wem != null)
                {
                    streamMeta["formatTag"] = $"0x{wem.FormatTag:X4}";
                    if (wem.HasVorbChunk) streamMeta["hasVorbChunk"] = "true";
                    if (wem.HasAkdChunk) streamMeta["hasAkdChunk"] = "true";
                    if (wem.HasSeekChunk) streamMeta["hasSeekChunk"] = "true";
                    if (wem.HasXma2Chunk) streamMeta["hasXma2Chunk"] = "true";
                    if (WwiseOpusExtractor.IsOpusFormatTag(wem.FormatTag))
                    {
                        streamMeta["opusFraming"] = wem.OpusFraming.ToString();
                        streamMeta["opusPreSkip"] = wem.OpusPreSkip.ToString(CultureInfo.InvariantCulture);
                        streamMeta["opusPacketCount"] = wem.OpusPacketCount.ToString(CultureInfo.InvariantCulture);
                    }
                    else if (WwiseXma2Extractor.IsXmaFormatTag(wem.FormatTag) || wem.HasXma2Chunk)
                    {
                        streamMeta["xma2NumStreams"] = wem.Xma2NumStreams.ToString(CultureInfo.InvariantCulture);
                        streamMeta["xma2BytesPerBlock"] = wem.Xma2BytesPerBlock.ToString(CultureInfo.InvariantCulture);
                        streamMeta["xma2BlockCount"] = wem.Xma2BlockCount.ToString(CultureInfo.InvariantCulture);
                        streamMeta["xma2PacketCount"] = wem.Xma2PacketCount.ToString(CultureInfo.InvariantCulture);
                        streamMeta["xma2EncoderVersion"] = wem.Xma2EncoderVersion.ToString(CultureInfo.InvariantCulture);
                        streamMeta["xma2ContainerExtractable"] = "true";
                    }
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
                    SizeBytes = mediaSize,
                    OffsetBytes = mediaOffset,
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

            var companions = DiscoverAndInspectCompanionExternalWems(
                input.FilePath,
                parsed.Sounds,
                mediaIdToStreamId,
                streams,
                diagnostics,
                limits,
                ref anyEncrypted,
                cancellationToken);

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
                FileSizeBytes = sourceSize,
                DetectionConfidence = detection.IsMatch ? detection.Confidence : 0.94,
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                CompanionPaths = companions,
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
            Stream stream,
            long sourceSize,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var wem = WwiseWemParser.Parse(stream, limits, cancellationToken);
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
                ["wemLength"] = sourceSize.ToString(CultureInfo.InvariantCulture),
                ["formatTag"] = $"0x{wem.FormatTag:X4}",
                ["blockAlign"] = wem.BlockAlign.ToString(CultureInfo.InvariantCulture)
            };
            if (wem.HasVorbChunk) streamMeta["hasVorbChunk"] = "true";
            if (wem.HasJunkChunk) streamMeta["hasJunkChunk"] = "true";
            if (wem.HasAkdChunk) streamMeta["hasAkdChunk"] = "true";
            if (wem.HasSeekChunk) streamMeta["hasSeekChunk"] = "true";
            if (wem.HasXma2Chunk) streamMeta["hasXma2Chunk"] = "true";
            if (WwiseOpusExtractor.IsOpusFormatTag(wem.FormatTag))
            {
                streamMeta["opusFraming"] = wem.OpusFraming.ToString();
                streamMeta["opusPreSkip"] = wem.OpusPreSkip.ToString(CultureInfo.InvariantCulture);
                streamMeta["opusPacketCount"] = wem.OpusPacketCount.ToString(CultureInfo.InvariantCulture);
            }
            else if (WwiseXma2Extractor.IsXmaFormatTag(wem.FormatTag) || wem.HasXma2Chunk)
            {
                streamMeta["xma2NumStreams"] = wem.Xma2NumStreams.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2BytesPerBlock"] = wem.Xma2BytesPerBlock.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2BlockCount"] = wem.Xma2BlockCount.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2PacketCount"] = wem.Xma2PacketCount.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2EncoderVersion"] = wem.Xma2EncoderVersion.ToString(CultureInfo.InvariantCulture);
                streamMeta["xma2ContainerExtractable"] = "true";
            }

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
                SizeBytes = wem.DataLengthLong > 0 ? wem.DataLengthLong : wem.DataLength,
                OffsetBytes = wem.DataOffsetLong > 0 || wem.DataOffset == 0 ? wem.DataOffsetLong : wem.DataOffset,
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
                FileSizeBytes = sourceSize,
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

        private static IReadOnlyList<string> DiscoverAndInspectCompanionExternalWems(
            string? bankFilePath,
            IReadOnlyList<WwiseHircSoundEntry> sounds,
            Dictionary<uint, string> mediaIdToStreamId,
            List<ExternalStreamDescriptor> streams,
            List<ExternalDiagnostic> diagnostics,
            ExternalResourceLimits limits,
            ref bool anyEncrypted,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(bankFilePath) || sounds.Count == 0)
            {
                return Array.Empty<string>();
            }

            string? dir = Path.GetDirectoryName(bankFilePath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                return Array.Empty<string>();
            }

            var list = new List<string>();
            var seen = new HashSet<uint>();
            for (int i = 0; i < sounds.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint mid = sounds[i].SourceMediaId;
                if (mid == 0 || mediaIdToStreamId.ContainsKey(mid) || !seen.Add(mid))
                {
                    continue;
                }

                string candidate = Path.Combine(dir, $"{mid.ToString(CultureInfo.InvariantCulture)}.wem");
                if (!File.Exists(candidate))
                {
                    continue;
                }

                string fullCandidate = Path.GetFullPath(candidate);
                list.Add(fullCandidate);

                try
                {
                    var fi = new FileInfo(fullCandidate);
                    limits.EnsureWithinSizeLimit(fi.Length, Path.GetFileName(fullCandidate));
                    using var wemFs = new FileStream(fullCandidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.RandomAccess);
                    var wem = WwiseWemParser.Parse(wemFs, limits, cancellationToken);
                    if (!wem.IsValid)
                    {
                        continue;
                    }

                    string streamId = $"wem-{mid}";
                    mediaIdToStreamId[mid] = streamId;
                    if (wem.IsEncrypted)
                    {
                        anyEncrypted = true;
                    }

                    var meta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sourceKind"] = "externalWem",
                        ["mediaId"] = mid.ToString(CultureInfo.InvariantCulture),
                        ["companionWemPath"] = fullCandidate,
                        ["wemOffset"] = "0",
                        ["wemLength"] = wemFs.Length.ToString(CultureInfo.InvariantCulture),
                        ["formatTag"] = $"0x{wem.FormatTag:X4}"
                    };
                    if (wem.HasVorbChunk) meta["hasVorbChunk"] = "true";
                    if (wem.HasAkdChunk) meta["hasAkdChunk"] = "true";

                    streams.Add(new ExternalStreamDescriptor
                    {
                        Id = streamId,
                        Name = $"{mid}",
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
                        SizeBytes = wemFs.Length,
                        OffsetBytes = 0,
                        UnsupportedReason = wem.Diagnostic,
                        Metadata = meta
                    });
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "WWISE_COMPANION_WEM_ERROR",
                        ExternalDiagnosticSeverity.Warning,
                        $"Failed to inspect companion external WEM '{Path.GetFileName(fullCandidate)}': {ex.Message}",
                        $"wem-{mid}"));
                }
            }

            return list;
        }

        internal static bool TryResolveWemSlice(
            ExternalStreamDescriptor stream,
            long containerLength,
            out long wemOffset,
            out long wemLength)
        {
            wemOffset = 0;
            wemLength = containerLength;

            if (stream.Metadata != null
                && stream.Metadata.TryGetValue("wemOffset", out var offStr)
                && stream.Metadata.TryGetValue("wemLength", out var lenStr)
                && long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedOff)
                && long.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLen))
            {
                wemOffset = parsedOff;
                wemLength = parsedLen;
            }

            return wemOffset >= 0 && wemLength > 0 && wemOffset + wemLength <= containerLength;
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
                return new ReadOnlyMemoryStream(input.HeaderSignatureBytes);
            }

            error = $"Wwise input file not found: '{input.FilePath}'.";
            return null;
        }

        private static int ReadExactOrEof(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    break;
                }
                total += n;
            }
            return total;
        }
    }

    internal sealed class WwiseResourceExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly WwiseAudioModule _module;

        public WwiseResourceExporter(WwiseAudioModule module)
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

            using Stream? containerStream = WwiseAudioModule.OpenInputStream(input, limits, out _, out string? loadError);
            if (containerStream == null)
            {
                return new ExternalExportResult
                {
                    Success = false,
                    OutputDirectory = fullRoot,
                    ErrorMessage = loadError ?? $"Wwise source file not found: '{input.FilePath}'."
                };
            }

            string matchPath = !string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FilePath;
            return ExportFromStream(containerStream, matchPath, descriptor, fullRoot, options, cancellationToken);
        }

        internal ExternalExportResult ExportFromStream(
            Stream containerStream,
            string matchPath,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(containerStream);
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!containerStream.CanRead || !containerStream.CanSeek)
            {
                throw new ArgumentException("Wwise streaming exporter requires a readable and seekable container stream.", nameof(containerStream));
            }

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
            long containerLen = containerStream.Length;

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

                bool isXmaContainerExtractable = (stream.Codec.Equals("XMA", StringComparison.OrdinalIgnoreCase)
                    || stream.Codec.Equals("XMA2", StringComparison.OrdinalIgnoreCase))
                    && stream.Metadata != null
                    && stream.Metadata.TryGetValue("xma2ContainerExtractable", out string? xmaFlag)
                    && xmaFlag.Equals("true", StringComparison.OrdinalIgnoreCase);
                bool decodeToPcmWav = options.DecodeAudioToWav || options.DecodeVideoAudioToWav;
                bool isOpusStream = stream.Codec.Contains("Opus", StringComparison.OrdinalIgnoreCase)
                    || (stream.Metadata != null
                        && stream.Metadata.TryGetValue("formatTag", out string? opusTagRaw)
                        && TryParseFormatTag(opusTagRaw, out ushort opusTag)
                        && WwiseOpusExtractor.IsOpusFormatTag(opusTag));
                bool isXmaStream = isXmaContainerExtractable
                    || stream.Codec.Equals("XMA", StringComparison.OrdinalIgnoreCase)
                    || stream.Codec.Equals("XMA2", StringComparison.OrdinalIgnoreCase)
                    || (stream.Metadata != null
                        && stream.Metadata.TryGetValue("formatTag", out string? xmaTagRaw)
                        && TryParseFormatTag(xmaTagRaw, out ushort xmaTag)
                        && WwiseXma2Extractor.IsXmaFormatTag(xmaTag));
                bool allowWwisePcmDecode = decodeToPcmWav && (isOpusStream || isXmaStream);

                if (!isXmaContainerExtractable && !allowWwisePcmDecode && (!stream.IsDecodable || !_module.CanDecodeCodec(stream.Codec)))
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

                Stream activeSourceStream = containerStream;
                long activeSourceLen = containerLen;
                FileStream? companionFs = null;

                try
                {
                    if (stream.Metadata != null
                        && stream.Metadata.TryGetValue("companionWemPath", out string? compPath)
                        && !string.IsNullOrWhiteSpace(compPath))
                    {
                        if (!File.Exists(compPath))
                        {
                            string reason = $"Companion external WEM file not found: '{compPath}'.";
                            diagnostics.Add(new ExternalDiagnostic("WWISE_COMPANION_WEM_MISSING", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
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

                        var compFi = new FileInfo(compPath);
                        limits.EnsureWithinSizeLimit(compFi.Length, Path.GetFileName(compPath));
                        companionFs = new FileStream(compPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.RandomAccess);
                        activeSourceStream = companionFs;
                        activeSourceLen = companionFs.Length;
                    }

                    if (!WwiseAudioModule.TryOpenWemSliceStream(
                            activeSourceStream,
                            activeSourceLen,
                            matchPath,
                            stream,
                            options.KeyProfiles,
                            _module.KeyProfiles,
                            out Stream? wemSubStream,
                            out long wemLength,
                            out string? sliceError,
                            out bool sliceProtected)
                        || wemSubStream == null)
                    {
                        string reason = sliceError ?? $"Wwise stream '{stream.Id}' has invalid payload bounds.";
                        diagnostics.Add(new ExternalDiagnostic(
                            sliceProtected ? "EXT_EXPORT_PROTECTED" : "WWISE_DECODE_FAILED",
                            ExternalDiagnosticSeverity.Warning,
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

                    using (wemSubStream)
                    {
                    var wemInfo = WwiseWemParser.Parse(wemSubStream, limits, cancellationToken);
                    bool isXmaCodec = WwiseXma2Extractor.IsXmaFormatTag(wemInfo.FormatTag) || wemInfo.HasXma2Chunk;
                    bool isOpusCodec = WwiseOpusExtractor.IsOpusFormatTag(wemInfo.FormatTag);
                    bool useDirectPcmWav = decodeToPcmWav && (isOpusCodec || isXmaCodec);
                    bool isXmaContainerOnlyExport = isXmaCodec && !wemInfo.IsDecodable && !useDirectPcmWav;
                    string ext = useDirectPcmWav
                        ? ".wav"
                        : (isXmaContainerOnlyExport
                            ? ".xma"
                            : (isOpusCodec
                                ? ".opus"
                                : (wemInfo.Codec == WwiseWemCodec.Vorbis ? ".ogg" : ".wav")));
                    string rawStem = !string.IsNullOrWhiteSpace(stream.Name)
                        ? stream.Name
                        : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"stream_{i:D4}");
                    string safeFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + ext;
                    string targetPath = options.OverwriteExisting
                        ? SafePathValidator.ResolveSafeOutputPath(fullRoot, safeFileName)
                        : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, safeFileName, reservedPaths, checkExistingOnDisk: true);

                    WwiseStreamDecodeResult decodeRes;
                    try
                    {
                        using var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
                        if (useDirectPcmWav)
                        {
                            long? maxOutBytes = limits.MaxDecompressedBytes > 0 && limits.MaxDecompressedBytes < long.MaxValue
                                ? limits.MaxDecompressedBytes
                                : null;
                            decodeRes = WwiseWemParser.DecodeToPcmWavStream(
                                wemSubStream,
                                outFs,
                                wemInfo,
                                maxDurationSeconds: 0.0,
                                maxOutputBytes: maxOutBytes,
                                injectSmplLoopChunk: options.InjectWavSmplLoopChunk,
                                cancellationToken: cancellationToken);
                        }
                        else if (isXmaContainerOnlyExport)
                        {
                            var xmaOut = WwiseXma2Extractor.ExtractToRiffXma2Stream(wemSubStream, outFs, cancellationToken);
                            decodeRes = new WwiseStreamDecodeResult
                            {
                                Success = xmaOut.Success,
                                OutputExtension = ".xma",
                                OutputFormat = "XMA2",
                                BytesWritten = xmaOut.BytesWritten,
                                DurationSeconds = xmaOut.DurationSeconds,
                                Diagnostic = xmaOut.Diagnostic
                            };
                            if (xmaOut.Success)
                            {
                                diagnostics.Add(new ExternalDiagnostic(
                                    "WWISE_XMA2_CONTAINER_ONLY",
                                    ExternalDiagnosticSeverity.Info,
                                    xmaOut.Diagnostic ?? "Extracted lossless canonical RIFF-XMA2 container without managed PCM decode.",
                                    stream.Id));
                            }
                        }
                        else
                        {
                            decodeRes = WwiseWemParser.DecodeToStream(
                                wemSubStream,
                                outFs,
                                wemInfo,
                                maxDurationSeconds: 0.0,
                                injectSmplLoopChunk: options.InjectWavSmplLoopChunk,
                                cancellationToken: cancellationToken);
                        }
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
                        ExternalDiagnosticSeverity failSeverity = useDirectPcmWav
                            ? ExternalDiagnosticSeverity.Error
                            : ExternalDiagnosticSeverity.Warning;
                        diagnostics.Add(new ExternalDiagnostic("WWISE_DECODE_FAILED", failSeverity, reason, stream.Id));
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

                    limits.EnsureWithinDecompressedSizeLimit(decodeRes.BytesWritten, wemLength, $"Wwise stream {stream.Id}");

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
                }
                finally
                {
                    companionFs?.Dispose();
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

            string? firstError = null;
            for (int i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Severity == ExternalDiagnosticSeverity.Error)
                {
                    firstError = diagnostics[i].Message;
                    break;
                }
            }

            bool exportOk = firstError == null || anyExported;

            return new ExternalExportResult
            {
                Success = exportOk,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = metadataSidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics,
                ErrorMessage = exportOk ? null : firstError
            };
        }

        private static bool TryParseFormatTag(string? raw, out ushort tag)
        {
            tag = 0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ushort.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out tag);
            }

            return ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out tag);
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
