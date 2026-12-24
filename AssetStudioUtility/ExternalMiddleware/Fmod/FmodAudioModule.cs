#nullable enable
using System;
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

namespace AssetStudio.ExternalMiddleware.Fmod
{
    public sealed class FmodAudioModule :
        IExternalMiddlewareModule,
        IExternalResourceDetector,
        IExternalContainerReader,
        IExternalAudioDecoder,
        IExternalStreamingAudioDecoder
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

        private readonly FmodResourcePreviewer _previewer;
        private readonly FmodResourceExporter _exporter;

        public FmodAudioModule()
        {
            _previewer = new FmodResourcePreviewer(this);
            _exporter = new FmodResourceExporter(this);
        }

        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; set; }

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
            string matchPath = diskPath ?? (!string.IsNullOrWhiteSpace(input.FilePath) ? input.FilePath : (!string.IsNullOrWhiteSpace(input.RelativePath) ? input.RelativePath : input.FileName));

            var parsed = FmodBankParser.Parse(stream, limits, matchPath, explicitCompanions, KeyProfiles, cancellationToken);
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

                if (sub.WasDecryptedWithKey)
                {
                    streamMeta["fsbDecrypted"] = "true";
                    streamMeta["fsbCipherMode"] = sub.DecryptedCipherMode.ToString();
                    if (!string.IsNullOrEmpty(sub.DecryptedKeyProfileName))
                    {
                        streamMeta["fsbKeyProfile"] = sub.DecryptedKeyProfileName;
                    }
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
            bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
            bool hasKeySource = HasFmodKeySource(input, options?.FsbDecryptionKey, options?.KeyProfiles, options?.FsbCipherMode);

            if (isProtected && !hasKeySource)
            {
                errorMessage = $"FMOD stream '{stream.Name}' is encrypted; supply a matching FMOD key profile to decrypt.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("FMOD_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                };
                return false;
            }

            if (!isProtected && !CanDecodeCodec(stream.Codec))
            {
                errorMessage = $"FMOD codec '{stream.Codec}' is not decodable by the managed decoder.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("FMOD_DECODE_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, errorMessage, stream.Id)
                };
                return false;
            }

            Stream? containerStream = OpenInputStream(input, limits, out _, out string? loadError);
            if (containerStream == null)
            {
                errorMessage = loadError ?? "Unable to load FMOD container for streaming decode.";
                return false;
            }

            bool transferredOwnership = false;
            try
            {
                var effectiveProfiles = ResolveEffectiveKeyProfiles(options?.FsbDecryptionKey, options?.KeyProfiles, options?.FsbCipherMode);
                FmodSubsoundInfo? subsound = isProtected ? null : TryBuildSubsoundFromMetadata(stream);
                if (subsound == null)
                {
                    string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
                    var parsed = FmodBankParser.Parse(containerStream, limits, matchPath, explicitCompanionPaths: null, effectiveProfiles, cancellationToken);
                    for (int i = 0; i < parsed.Subsounds.Count; i++)
                    {
                        if (string.Equals(parsed.Subsounds[i].Id, stream.Id, StringComparison.Ordinal))
                        {
                            subsound = parsed.Subsounds[i];
                            break;
                        }
                    }

                    if (subsound == null && isProtected && parsed.Subsounds.Count > 0 && !parsed.Subsounds[0].IsEncrypted)
                    {
                        subsound = parsed.Subsounds[0];
                    }
                }

                if (subsound == null)
                {
                    errorMessage = isProtected
                        ? $"FMOD FSB5 decryption failed for stream '{stream.Name}' with supplied key profile."
                        : $"FMOD stream '{stream.Id}' was not found in container.";
                    return false;
                }

                if (subsound.IsEncrypted)
                {
                    errorMessage = subsound.Diagnostic ?? $"FMOD FSB5 decryption failed for stream '{stream.Name}' with supplied key profile.";
                    diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                    };
                    return false;
                }

                if (!TryResolveDecryptionKeyForSubsound(
                    input,
                    containerStream,
                    subsound,
                    options?.FsbDecryptionKey,
                    options?.KeyProfiles,
                    out byte[]? keyBytes,
                    out var cipherMode,
                    out string? keyErr,
                    options?.FsbCipherMode))
                {
                    errorMessage = keyErr ?? "FMOD FSB5 decryption key resolution failed.";
                    diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                    };
                    return false;
                }

                transferredOwnership = true;
                if (!FmodSubsoundPcmStream.TryOpen(
                    containerStream,
                    subsound,
                    leaveOpen: false,
                    out pcmStream,
                    out string? openErr,
                    fsbDecryptionKey: keyBytes,
                    cipherMode: cipherMode,
                    maxDurationSeconds: options?.MaxDurationSeconds,
                    downmixToStereo: false,
                    cancellationToken: cancellationToken))
                {
                    errorMessage = openErr ?? $"Failed to open FMOD stream '{stream.Name}'.";
                    diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_FAILED", ExternalDiagnosticSeverity.Warning, errorMessage, stream.Id)
                    };
                    return false;
                }

                return true;
            }
            finally
            {
                if (!transferredOwnership)
                {
                    containerStream.Dispose();
                }
            }
        }

        internal ExternalMiddlewareKeyProfileSet? ResolveEffectiveKeyProfiles(
            string? explicitFsbKey,
            ExternalMiddlewareKeyProfileSet? optionsProfiles,
            FmodFsbCipherMode? explicitCipherMode = null)
        {
            ExternalMiddlewareKeyProfileSet? combined = null;
            if (!string.IsNullOrEmpty(explicitFsbKey))
            {
                combined = ExternalMiddlewareKeyProfileSet.Empty.WithFmodFsbKey(new FmodFsbKeyProfile
                {
                    Name = "explicit",
                    Pattern = "*",
                    FsbKey = explicitFsbKey,
                    CipherMode = explicitCipherMode ?? FmodFsbCipherMode.Auto
                });
            }

            if (optionsProfiles != null && optionsProfiles.HasAnyKeys)
            {
                combined = combined != null ? combined.Merge(optionsProfiles) : optionsProfiles;
            }

            if (KeyProfiles != null && KeyProfiles.HasAnyKeys)
            {
                combined = combined != null ? combined.Merge(KeyProfiles) : KeyProfiles;
            }

            if (combined != null
                && string.IsNullOrEmpty(explicitFsbKey)
                && explicitCipherMode.HasValue
                && explicitCipherMode.Value != FmodFsbCipherMode.Auto
                && combined.FmodFsbKeys.Count > 0)
            {
                var overridden = new List<FmodFsbKeyProfile>(combined.FmodFsbKeys.Count);
                for (int i = 0; i < combined.FmodFsbKeys.Count; i++)
                {
                    var p = combined.FmodFsbKeys[i];
                    overridden.Add(new FmodFsbKeyProfile
                    {
                        Name = p.Name,
                        Pattern = p.Pattern,
                        FsbKey = p.FsbKey,
                        RawKeyBytes = p.RawKeyBytes,
                        CipherMode = explicitCipherMode.Value
                    });
                }

                combined = new ExternalMiddlewareKeyProfileSet(combined.CriwareHcaKeys, overridden);
            }

            return combined;
        }

        internal bool HasFmodKeySource(
            ExternalDiscoveryInput input,
            string? explicitFsbKey,
            ExternalMiddlewareKeyProfileSet? optionsProfiles,
            FmodFsbCipherMode? explicitCipherMode = null)
        {
            var effective = ResolveEffectiveKeyProfiles(explicitFsbKey, optionsProfiles, explicitCipherMode);
            if (effective == null)
            {
                return false;
            }

            string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
            return effective.ResolveFmodFsbKeys(matchPath).Count > 0;
        }

        internal bool TryResolveDecryptionKeyForSubsound(
            ExternalDiscoveryInput input,
            Stream containerStream,
            FmodSubsoundInfo subsound,
            string? explicitFsbKey,
            ExternalMiddlewareKeyProfileSet? optionsProfiles,
            out byte[]? keyBytes,
            out FmodFsbCipherMode cipherMode,
            out string? error,
            FmodFsbCipherMode? explicitCipherMode = null)
        {
            keyBytes = null;
            cipherMode = subsound.DecryptedCipherMode;
            error = null;

            if (!subsound.WasDecryptedWithKey)
            {
                return true;
            }

            var effective = ResolveEffectiveKeyProfiles(explicitFsbKey, optionsProfiles, explicitCipherMode);
            string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
            var candidates = effective?.ResolveFmodFsbKeys(matchPath);
            if (candidates == null || candidates.Count == 0)
            {
                error = $"FMOD stream '{subsound.Name}' belongs to an encrypted FSB5 block; supply matching FMOD decryption key profile.";
                return false;
            }

            long fsbOffset = subsound.FsbOffsetInContainerLong;
            long fsbLength = subsound.FsbLengthLong;
            if (fsbOffset < 0 || fsbLength < 60 || fsbOffset + fsbLength > containerStream.Length)
            {
                error = $"FMOD stream '{subsound.Name}' has invalid FSB5 bounds.";
                return false;
            }

            Span<byte> prefix = stackalloc byte[64];
            containerStream.Position = fsbOffset;
            int got = 0;
            int target = (int)Math.Min(64L, fsbLength);
            while (got < target)
            {
                int n = containerStream.Read(prefix.Slice(got, target - got));
                if (n <= 0)
                {
                    break;
                }

                got += n;
            }

            if (FmodFsb5Cipher.TryMatchKey(prefix.Slice(0, got), fsbLength, candidates, out _, out byte[]? matchedKey, out var resolvedMode, out string? matchErr))
            {
                keyBytes = matchedKey;
                cipherMode = resolvedMode;
                return true;
            }

            error = matchErr ?? "Supplied FMOD key profile did not match encrypted FSB5 block.";
            return false;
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
            bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
            bool hasKeySource = HasFmodKeySource(input, options?.FsbDecryptionKey, options?.KeyProfiles, options?.FsbCipherMode);

            if (isProtected && !hasKeySource)
            {
                string msg = $"FMOD stream '{stream.Name}' is encrypted; supply a matching FMOD key profile to decrypt.";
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

            if (!isProtected && !CanDecodeCodec(stream.Codec))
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

            var effectiveProfiles = ResolveEffectiveKeyProfiles(options?.FsbDecryptionKey, options?.KeyProfiles, options?.FsbCipherMode);
            FmodSubsoundInfo? subsound = isProtected ? null : TryBuildSubsoundFromMetadata(stream);
            if (subsound == null)
            {
                string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
                var parsed = FmodBankParser.Parse(containerStream, limits, matchPath, explicitCompanionPaths: null, effectiveProfiles, cancellationToken);
                for (int i = 0; i < parsed.Subsounds.Count; i++)
                {
                    if (string.Equals(parsed.Subsounds[i].Id, stream.Id, StringComparison.Ordinal))
                    {
                        subsound = parsed.Subsounds[i];
                        break;
                    }
                }

                if (subsound == null && isProtected && parsed.Subsounds.Count > 0 && !parsed.Subsounds[0].IsEncrypted)
                {
                    subsound = parsed.Subsounds[0];
                }
            }

            if (subsound == null)
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = isProtected,
                    ErrorMessage = isProtected
                        ? $"FMOD FSB5 decryption failed for stream '{stream.Name}' with supplied key profile."
                        : $"FMOD stream '{stream.Id}' was not found in container."
                };
            }

            if (subsound.IsEncrypted)
            {
                string msg = subsound.Diagnostic ?? $"FMOD FSB5 decryption failed for stream '{stream.Name}' with supplied key profile.";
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

            if (!TryResolveDecryptionKeyForSubsound(
                input,
                containerStream,
                subsound,
                options?.FsbDecryptionKey,
                options?.KeyProfiles,
                out byte[]? keyBytes,
                out var cipherMode,
                out string? keyErr,
                options?.FsbCipherMode))
            {
                return new ExternalDecodeResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = keyErr ?? "FMOD FSB5 decryption key resolution failed.",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("FMOD_DECODE_PROTECTED", ExternalDiagnosticSeverity.Warning, keyErr ?? "FMOD key mismatch.", stream.Id)
                    }
                };
            }

            using var outMs = new MemoryStream();
            var output = FmodBankParser.DecodeSubsoundToStream(
                containerStream,
                subsound,
                outMs,
                fsbDecryptionKey: keyBytes,
                cipherMode: cipherMode,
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

            bool wasDecrypted = stream.Metadata.TryGetValue("fsbDecrypted", out var decFlag)
                && string.Equals(decFlag, "true", StringComparison.OrdinalIgnoreCase);
            FmodFsbCipherMode cipherMode = FmodFsbCipherMode.Auto;
            if (stream.Metadata.TryGetValue("fsbCipherMode", out var modeStr)
                && Enum.TryParse<FmodFsbCipherMode>(modeStr, ignoreCase: true, out var parsedMode))
            {
                cipherMode = parsedMode;
            }

            stream.Metadata.TryGetValue("fsbKeyProfile", out var profileName);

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
                WasDecryptedWithKey = wasDecrypted,
                DecryptedCipherMode = cipherMode,
                DecryptedKeyProfileName = profileName,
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
                return new ReadOnlyMemoryStream(input.HeaderSignatureBytes);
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

    internal sealed class FmodResourcePreviewer : IExternalResourcePreviewer
    {
        private readonly FmodAudioModule _module;

        public FmodResourcePreviewer(FmodAudioModule module)
        {
            _module = module;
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
            bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
            bool hasKeySource = _module.HasFmodKeySource(input, options.FsbDecryptionKey, options.KeyProfiles, options.FsbCipherMode);

            if (isProtected && !hasKeySource)
            {
                string msg = $"Cannot preview protected FMOD stream '{stream.Name}' ({stream.ProtectionStatus}); supply matching FMOD key profile.";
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

            var decoded = _module.DecodeStream(
                input,
                stream,
                new ExternalDecodeOptions
                {
                    Limits = options.Limits,
                    MaxDurationSeconds = decodeMaxDur,
                    FsbDecryptionKey = options.FsbDecryptionKey,
                    FsbCipherMode = options.FsbCipherMode,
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
                    ErrorMessage = decoded.ErrorMessage ?? "Failed to decode FMOD stream for preview."
                };
            }

            byte[] previewWav = decoded.WavBytes;
            bool truncated = decoded.IsTruncated;
            double previewDuration = decoded.DurationSeconds;
            int maxBytes = options.MaxPreviewBytes > 44
                ? options.MaxPreviewBytes
                : ExternalPreviewOptions.DefaultMaxPreviewBytes;

            if (previewWav.Length > maxBytes
                && previewWav.Length >= 44
                && previewWav[0] == (byte)'R'
                && previewWav[1] == (byte)'I'
                && previewWav[2] == (byte)'F'
                && previewWav[3] == (byte)'F'
                && decoded.Channels > 0
                && decoded.BitsPerSample > 0
                && decoded.SampleRate > 0)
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
            var effectiveProfiles = _module.ResolveEffectiveKeyProfiles(options.FsbDecryptionKey, options.KeyProfiles, options.FsbCipherMode);
            bool hasKeySource = _module.HasFmodKeySource(input, options.FsbDecryptionKey, options.KeyProfiles, options.FsbCipherMode);

            // If descriptor contained only opaque encrypted placeholders but the user now provided a matching key profile,
            // decrypt and expand all real subsounds seamlessly.
            IReadOnlyList<ExternalStreamDescriptor> exportStreams = descriptor.Streams;
            if (hasKeySource && descriptor.Streams.Count > 0)
            {
                bool hasOpaquePlaceholder = false;
                for (int s = 0; s < descriptor.Streams.Count; s++)
                {
                    if (descriptor.Streams[s].IsEncrypted && descriptor.Streams[s].Codec.Equals("Encrypted/Opaque", StringComparison.OrdinalIgnoreCase))
                    {
                        hasOpaquePlaceholder = true;
                        break;
                    }
                }

                if (hasOpaquePlaceholder)
                {
                    string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
                    fallbackParsed = FmodBankParser.Parse(containerStream, limits, matchPath, explicitCompanionPaths: null, effectiveProfiles, cancellationToken);
                    if (fallbackParsed.IsValid && fallbackParsed.Subsounds.Count > 0 && !fallbackParsed.Subsounds[0].IsEncrypted)
                    {
                        var expanded = new List<ExternalStreamDescriptor>(fallbackParsed.Subsounds.Count);
                        for (int s = 0; s < fallbackParsed.Subsounds.Count; s++)
                        {
                            var sub = fallbackParsed.Subsounds[s];
                            var sm = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["fsbIndex"] = sub.FsbIndex.ToString(CultureInfo.InvariantCulture),
                                ["subsoundIndex"] = sub.SubsoundIndex.ToString(CultureInfo.InvariantCulture),
                                ["fsbOffset"] = sub.FsbOffsetInContainerLong.ToString(CultureInfo.InvariantCulture),
                                ["fsbLength"] = sub.FsbLengthLong.ToString(CultureInfo.InvariantCulture),
                                ["sampleDataOffset"] = sub.SampleDataOffsetInContainer.ToString(CultureInfo.InvariantCulture),
                                ["codecId"] = ((uint)sub.Codec).ToString(CultureInfo.InvariantCulture)
                            };
                            if (sub.WasDecryptedWithKey)
                            {
                                sm["fsbDecrypted"] = "true";
                                sm["fsbCipherMode"] = sub.DecryptedCipherMode.ToString();
                                if (!string.IsNullOrEmpty(sub.DecryptedKeyProfileName))
                                {
                                    sm["fsbKeyProfile"] = sub.DecryptedKeyProfileName;
                                }
                            }
                            if (sub.VorbisSetupCrc.HasValue)
                            {
                                sm["vorbisSetupCrc"] = sub.VorbisSetupCrc.Value.ToString(CultureInfo.InvariantCulture);
                            }

                            expanded.Add(new ExternalStreamDescriptor
                            {
                                Id = sub.Id,
                                Name = sub.Name,
                                Codec = sub.CodecName,
                                Channels = sub.Channels,
                                SampleRate = sub.SampleRate,
                                BitsPerSample = 16,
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
                                Metadata = sm
                            });
                        }

                        exportStreams = expanded;
                    }
                }
            }

            for (int i = 0; i < exportStreams.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stream = exportStreams[i];

                if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
                {
                    string reason = hasKeySource
                        ? (stream.UnsupportedReason ?? "FMOD FSB5 decryption failed with supplied key profile.")
                        : $"Protected stream ({stream.ProtectionStatus}) was not decoded or exported.";
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_EXPORT_PROTECTED",
                        hasKeySource ? ExternalDiagnosticSeverity.Error : ExternalDiagnosticSeverity.Warning,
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
                    string? matchPath = input.FilePath ?? input.RelativePath ?? input.FileName;
                    fallbackParsed ??= FmodBankParser.Parse(containerStream, limits, matchPath, explicitCompanionPaths: null, effectiveProfiles, cancellationToken);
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

                if (!_module.TryResolveDecryptionKeyForSubsound(
                    input,
                    containerStream,
                    subsound,
                    options.FsbDecryptionKey,
                    options.KeyProfiles,
                    out byte[]? keyBytes,
                    out var cipherMode,
                    out string? keyErr,
                    options.FsbCipherMode))
                {
                    string reason = keyErr ?? $"FMOD FSB5 decryption key mismatch for '{stream.Name}'.";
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
                        fsbDecryptionKey: keyBytes,
                        cipherMode: cipherMode,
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
