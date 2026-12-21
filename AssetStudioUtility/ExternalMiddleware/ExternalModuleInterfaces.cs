#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware
{
    public interface IExternalResourceDetector
    {
        IReadOnlyCollection<string> SupportedExtensions { get; }
        ExternalDetectionResult Detect(ExternalDiscoveryInput input);
    }

    public interface IExternalContainerReader
    {
        ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default);
    }

    public interface IExternalAudioDecoder
    {
        bool CanDecodeCodec(string codec);
        ExternalDecodeResult DecodeStream(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options = null,
            CancellationToken cancellationToken = default);
    }

    public interface IExternalResourcePreviewer
    {
        ExternalPreviewResult CreatePreview(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default);
    }

    public interface IExternalResourceExporter
    {
        ExternalExportResult Export(
            ExternalDiscoveryInput input,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default);
    }

    public interface IExternalMiddlewareModule
    {
        string ModuleId { get; }
        string DisplayName { get; }
        ExternalModuleLicenseInfo LicenseInfo { get; }
        ExternalModuleCapability Capabilities { get; }
        IExternalResourceDetector? Detector { get; }
        IExternalContainerReader? ContainerReader { get; }
        IExternalAudioDecoder? AudioDecoder { get; }
        IExternalResourcePreviewer? Previewer { get; }
        IExternalResourceExporter? Exporter { get; }
    }

    /// <summary>
    /// Shared bounded-duration and bounded-memory previewer backed by any <see cref="IExternalAudioDecoder"/>.
    /// Never bypasses encryption or protection; returns explicit diagnostics for non-decodable streams.
    /// </summary>
    public sealed class DefaultExternalResourcePreviewer : IExternalResourcePreviewer
    {
        private readonly IExternalAudioDecoder _decoder;

        public DefaultExternalResourcePreviewer(IExternalAudioDecoder decoder)
        {
            _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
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
            var limits = options.Limits ?? ExternalResourceLimits.Default;

            bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
            if (isProtected && !options.DecryptionKey.HasValue)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    ErrorMessage = $"Stream '{stream.Name}' is protected ({stream.ProtectionStatus}) and cannot be previewed.",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            "EXT_PREVIEW_PROTECTED",
                            ExternalDiagnosticSeverity.Warning,
                            $"Skipped preview for protected stream '{stream.Name}' ({stream.ProtectionStatus}).",
                            stream.Id)
                    }
                };
            }

            if ((!stream.IsDecodable && !options.DecryptionKey.HasValue) || !_decoder.CanDecodeCodec(stream.Codec))
            {
                string reason = string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? $"Codec '{stream.Codec}' is not decodable by this module."
                    : stream.UnsupportedReason;
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            "EXT_PREVIEW_UNSUPPORTED_CODEC",
                            ExternalDiagnosticSeverity.Loss,
                            reason,
                            stream.Id)
                    }
                };
            }

            double maxDuration = options.MaxDurationSeconds > 0
                ? Math.Min(options.MaxDurationSeconds, limits.MaxMediaDurationSeconds > 0 ? limits.MaxMediaDurationSeconds : options.MaxDurationSeconds)
                : ExternalPreviewOptions.DefaultMaxPreviewDurationSeconds;
            double? decodeMaxDuration = double.IsFinite(maxDuration) && maxDuration < double.MaxValue
                ? maxDuration
                : null;

            var decodeResult = _decoder.DecodeStream(
                input,
                stream,
                new ExternalDecodeOptions
                {
                    Limits = limits,
                    MaxDurationSeconds = decodeMaxDuration,
                    DecryptionKey = options.DecryptionKey
                },
                cancellationToken);

            if (!decodeResult.Success || decodeResult.WavBytes == null || decodeResult.WavBytes.Length == 0)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    Diagnostics = decodeResult.Diagnostics,
                    ErrorMessage = decodeResult.ErrorMessage ?? $"Failed to decode stream '{stream.Name}' for preview."
                };
            }

            int maxBytes = options.MaxPreviewBytes > 0
                ? options.MaxPreviewBytes
                : ExternalPreviewOptions.DefaultMaxPreviewBytes;

            byte[] wav = decodeResult.WavBytes;
            bool truncated = decodeResult.IsTruncated;
            double previewDuration = decodeResult.DurationSeconds > 0 ? decodeResult.DurationSeconds : stream.DurationSeconds;

            if (TryTrimPcmWav(wav, maxDuration, maxBytes, out byte[] trimmedWav, out double trimmedDuration, out bool wasTrimmed))
            {
                wav = trimmedWav;
                previewDuration = trimmedDuration;
                truncated |= wasTrimmed;
            }
            else if (wav.Length > maxBytes && TryTrimOggStream(wav, maxBytes, decodeResult.SampleRate > 0 ? decodeResult.SampleRate : stream.SampleRate, out byte[] trimmedOgg, out double trimmedOggDuration))
            {
                wav = trimmedOgg;
                if (trimmedOggDuration > 0)
                {
                    previewDuration = trimmedOggDuration;
                }
                truncated = true;
            }
            else if (wav.Length > maxBytes)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    OriginalDurationSeconds = stream.DurationSeconds,
                    ErrorMessage = $"Decoded preview ({wav.Length} bytes) exceeds maximum preview budget ({maxBytes} bytes).",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            "EXT_PREVIEW_BUDGET_EXCEEDED",
                            ExternalDiagnosticSeverity.Warning,
                            $"Decoded preview ({wav.Length} bytes) exceeds maximum preview budget ({maxBytes} bytes).",
                            stream.Id)
                    }
                };
            }

            return new ExternalPreviewResult
            {
                Success = true,
                StreamId = stream.Id,
                WavBytes = wav,
                SampleRate = decodeResult.SampleRate > 0 ? decodeResult.SampleRate : stream.SampleRate,
                Channels = decodeResult.Channels > 0 ? decodeResult.Channels : stream.Channels,
                BitsPerSample = decodeResult.BitsPerSample > 0 ? decodeResult.BitsPerSample : stream.BitsPerSample,
                PreviewDurationSeconds = previewDuration,
                OriginalDurationSeconds = stream.DurationSeconds > 0 ? stream.DurationSeconds : previewDuration,
                IsTruncated = truncated,
                Diagnostics = decodeResult.Diagnostics
            };
        }

        internal static bool TryTrimPcmWav(
            byte[] wavBytes,
            double maxDurationSeconds,
            int maxBytes,
            out byte[] resultWav,
            out double resultingDuration,
            out bool wasTrimmed)
        {
            resultWav = wavBytes;
            resultingDuration = 0;
            wasTrimmed = false;

            if (!AudioMetadataExporter.TryInspectWav(wavBytes, out var info))
            {
                return false;
            }

            // Locate the PCM 'data' chunk in standard RIFF/WAVE
            if (!TryLocateWavDataChunk(wavBytes, out int dataHeaderOffset, out int dataOffset, out int dataLength))
            {
                return false;
            }

            int frameBytes = Math.Max(1, info.Channels * Math.Max(1, info.BitsPerSample / 8));
            int headerOverhead = 44;
            int maxDataBytesByMemory = Math.Max(0, maxBytes - headerOverhead);
            int maxDataBytesByDuration = dataLength;
            if (info.SampleRate > 0 && maxDurationSeconds > 0 && double.IsFinite(maxDurationSeconds) && maxDurationSeconds < double.MaxValue)
            {
                double rawBytes = Math.Floor(maxDurationSeconds * info.SampleRate) * frameBytes;
                if (double.IsFinite(rawBytes) && rawBytes < dataLength)
                {
                    maxDataBytesByDuration = (int)Math.Max(0.0, Math.Min(int.MaxValue, rawBytes));
                }
            }

            int allowedDataBytes = Math.Min(dataLength, Math.Min(maxDataBytesByMemory, maxDataBytesByDuration));
            allowedDataBytes -= allowedDataBytes % frameBytes;

            if (allowedDataBytes >= dataLength && wavBytes.Length <= maxBytes)
            {
                resultingDuration = info.DurationSeconds;
                wasTrimmed = false;
                return true;
            }

            if (allowedDataBytes <= 0)
            {
                return false;
            }

            // Rebuild a clean minimal RIFF/WAVE PCM buffer with trimmed data
            byte[] trimmed = new byte[44 + allowedDataBytes];
            var span = trimmed.AsSpan();
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(trimmed.Length - 8));
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';
            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), info.AudioFormat);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)info.Channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)info.SampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(info.SampleRate * frameBytes));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)frameBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), (ushort)info.BitsPerSample);
            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)allowedDataBytes);
            Buffer.BlockCopy(wavBytes, dataOffset, trimmed, 44, allowedDataBytes);

            resultWav = trimmed;
            resultingDuration = info.SampleRate > 0 ? (double)(allowedDataBytes / frameBytes) / info.SampleRate : 0;
            wasTrimmed = true;
            _ = dataHeaderOffset;
            return true;
        }

        private static bool TryLocateWavDataChunk(byte[] wavBytes, out int chunkHeaderOffset, out int dataOffset, out int dataLength)
        {
            chunkHeaderOffset = 0;
            dataOffset = 0;
            dataLength = 0;
            if (wavBytes.Length < 44)
            {
                return false;
            }

            int pos = 12;
            while (pos + 8 <= wavBytes.Length)
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
                int payloadStart = pos + 8;
                if (wavBytes[pos] == (byte)'d'
                    && wavBytes[pos + 1] == (byte)'a'
                    && wavBytes[pos + 2] == (byte)'t'
                    && wavBytes[pos + 3] == (byte)'a')
                {
                    int available = Math.Max(0, wavBytes.Length - payloadStart);
                    chunkHeaderOffset = pos;
                    dataOffset = payloadStart;
                    dataLength = (int)Math.Min(chunkSize, (uint)available);
                    return true;
                }

                long nextPos = (long)payloadStart + chunkSize + (chunkSize & 1u);
                if (nextPos > wavBytes.Length || nextPos <= pos)
                {
                    break;
                }
                pos = (int)nextPos;
            }

            return false;
        }

        internal static bool TryTrimOggStream(
            byte[] oggBytes,
            int maxBytes,
            int sampleRate,
            out byte[] trimmedOgg,
            out double resultingDuration)
        {
            trimmedOgg = oggBytes;
            resultingDuration = 0;

            if (oggBytes.Length < 27
                || maxBytes < 64
                || oggBytes[0] != (byte)'O'
                || oggBytes[1] != (byte)'g'
                || oggBytes[2] != (byte)'g'
                || oggBytes[3] != (byte)'S')
            {
                return false;
            }

            int pos = 0;
            int lastKeptPageStart = -1;
            int lastKeptPageEnd = 0;
            long lastGranule = 0;
            int pageIndex = 0;

            while (pos + 27 <= oggBytes.Length)
            {
                if (oggBytes[pos] != (byte)'O'
                    || oggBytes[pos + 1] != (byte)'g'
                    || oggBytes[pos + 2] != (byte)'g'
                    || oggBytes[pos + 3] != (byte)'S')
                {
                    break;
                }

                int segCount = oggBytes[pos + 26];
                int segTableEnd = pos + 27 + segCount;
                if (segTableEnd > oggBytes.Length)
                {
                    break;
                }

                int bodySize = 0;
                for (int i = 0; i < segCount; i++)
                {
                    bodySize += oggBytes[pos + 27 + i];
                }

                int pageEnd = segTableEnd + bodySize;
                if (pageEnd > oggBytes.Length || pageEnd > maxBytes)
                {
                    break;
                }

                long granule = BinaryPrimitives.ReadInt64LittleEndian(oggBytes.AsSpan(pos + 6, 8));
                lastKeptPageStart = pos;
                lastKeptPageEnd = pageEnd;
                if (granule >= 0)
                {
                    lastGranule = granule;
                }

                pos = pageEnd;
                pageIndex++;
            }

            // Need at least BOS + header page + 1 audio page (or 2 header pages) to form a valid Ogg stream.
            if (lastKeptPageStart < 0 || lastKeptPageEnd <= 0 || pageIndex < 2)
            {
                return false;
            }

            byte[] result = new byte[lastKeptPageEnd];
            Buffer.BlockCopy(oggBytes, 0, result, 0, lastKeptPageEnd);

            // Set EOS flag on the final kept page and recompute its Ogg CRC32.
            var lastPage = result.AsSpan(lastKeptPageStart, lastKeptPageEnd - lastKeptPageStart);
            lastPage[5] |= 0x04;
            BinaryPrimitives.WriteUInt32LittleEndian(lastPage.Slice(22, 4), 0u);
            uint crc = Fsb5VorbisReconstructor.ComputeOggCrc32(lastPage);
            BinaryPrimitives.WriteUInt32LittleEndian(lastPage.Slice(22, 4), crc);

            trimmedOgg = result;
            resultingDuration = sampleRate > 0 && lastGranule > 0 ? (double)lastGranule / sampleRate : 0.0;
            return true;
        }
    }

    /// <summary>
    /// Shared deterministic exporter backed by an optional <see cref="IExternalAudioDecoder"/>.
    /// Exports decodable non-encrypted streams to WAV (preserving loop points via WAV 'smpl' chunk when available)
    /// and writes a deterministic JSON metadata sidecar. Uses <see cref="SafePathValidator"/> for all output paths.
    /// </summary>
    public sealed class DefaultExternalResourceExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly IExternalAudioDecoder? _decoder;

        public DefaultExternalResourceExporter(IExternalAudioDecoder? decoder)
        {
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

            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            var exportedEntries = new List<ExternalExportedStreamEntry>(descriptor.Streams.Count);
            var diagnostics = new List<ExternalDiagnostic>();

            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stream = descriptor.Streams[i];

                bool isProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
                if (isProtected && !options.DecryptionKey.HasValue)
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

                if ((!stream.IsDecodable && !options.DecryptionKey.HasValue) || _decoder == null || !_decoder.CanDecodeCodec(stream.Codec))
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

                var decoded = _decoder.DecodeStream(
                    input,
                    stream,
                    new ExternalDecodeOptions
                    {
                        Limits = limits,
                        DecryptionKey = options.DecryptionKey
                    },
                    cancellationToken);

                if (decoded.Diagnostics.Count > 0)
                {
                    diagnostics.AddRange(decoded.Diagnostics);
                }

                if (!decoded.Success || decoded.WavBytes == null || decoded.WavBytes.Length == 0)
                {
                    string reason = decoded.ErrorMessage ?? $"Decode failed for stream '{stream.Name}'.";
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

                byte[] finalBytes = decoded.WavBytes;
                bool loopWritten = false;
                if (options.InjectWavSmplLoopChunk
                    && stream.IsLooping
                    && stream.LoopStart.HasValue
                    && stream.LoopEnd.HasValue
                    && stream.LoopStart.Value >= 0
                    && stream.LoopEnd.Value >= stream.LoopStart.Value
                    && stream.LoopEnd.Value <= uint.MaxValue
                    && AudioMetadataExporter.TryInspectWav(finalBytes, out var wavInfo)
                    && !wavInfo.HasSmplChunk)
                {
                    int rate = wavInfo.SampleRate > 0 ? wavInfo.SampleRate : stream.SampleRate;
                    finalBytes = AudioMetadataExporter.InjectWavSmplChunk(
                        finalBytes,
                        (uint)stream.LoopStart.Value,
                        (uint)stream.LoopEnd.Value,
                        rate);
                    loopWritten = true;
                }

                string rawStem = !string.IsNullOrWhiteSpace(stream.Name)
                    ? stream.Name
                    : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"stream_{i:D4}");
                string ext = IsOggPayload(finalBytes) ? ".ogg" : ".wav";
                string safeFileName = SanitizeFileNameSegment(rawStem) + ext;
                string targetPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, safeFileName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, safeFileName, reservedPaths, checkExistingOnDisk: true);

                File.WriteAllBytes(targetPath, finalBytes);
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = stream.Id,
                    StreamName = stream.Name,
                    Codec = stream.Codec,
                    Exported = true,
                    OutputPath = targetPath,
                    LoopChunkWritten = loopWritten,
                    OutputSizeBytes = finalBytes.Length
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

                string sidecarFileName = SanitizeFileNameSegment(baseName) + ".metadata.json";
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

        private static bool IsOggPayload(byte[] data)
        {
            return data.Length >= 4
                && data[0] == (byte)'O'
                && data[1] == (byte)'g'
                && data[2] == (byte)'g'
                && data[3] == (byte)'S';
        }

        public static string SanitizeFileNameSegment(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            var sb = new StringBuilder(name.Length);
            foreach (char ch in name.Trim())
            {
                if (ch < 0x20 || ch == 0x7F || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            string cleaned = sb.ToString().Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return "unnamed";
            }

            if (SafePathValidator.IsWindowsReservedDeviceName(cleaned))
            {
                cleaned = "_" + cleaned;
            }

            return cleaned;
        }
    }
}
