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
using AssetStudio.ExternalMiddleware.Criware;

namespace AssetStudio.ExternalMiddleware.Video
{
    public enum CriUsmDataType : byte
    {
        StreamData = 0,
        Header = 1,
        SectionEnd = 2,
        Metadata = 3
    }

    public readonly record struct CriUsmChunkHeader(
        string FourCC,
        uint FourCCValue,
        uint ChunkSize,
        ushort DataOffset,
        ushort PaddingSize,
        byte ChannelNumber,
        CriUsmDataType DataType,
        uint FrameTime,
        uint FrameRate,
        long ChunkOffset,
        long PayloadOffset,
        long PayloadLength);

    public sealed class CriUsmDocument
    {
        public string SourceName { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public int TotalChunkCount { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsEncrypted { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public IReadOnlyList<VideoTrackDescriptor> Tracks { get; init; } = Array.Empty<VideoTrackDescriptor>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    /// <summary>
    /// Pure-C# CRIWARE Sofdec (.usm / CRID) container parser and elementary stream demuxer.
    /// Reuses <see cref="CriUtfTableReader"/> read-only and streams directly from <see cref="Stream"/>
    /// under O(1) <see cref="ExternalResourceLimits"/> without full-file copies or decryption bypass.
    /// </summary>
    public static class CriUsmParser
    {
        public const int ChunkHeaderSize = 32;
        public const int MinimumDataOffset = 24;
        private const int MaxUtfChunkPayloadBytes = 16 * 1024 * 1024;
        private const int CopyBufferSize = 64 * 1024;

        public const uint FourCC_CRID = 0x43524944; // "CRID"
        public const uint FourCC_SFV = 0x40534656;  // "@SFV"
        public const uint FourCC_SFA = 0x40534641;  // "@SFA"
        public const uint FourCC_SBT = 0x40534254;  // "@SBT"
        public const uint FourCC_ALP = 0x40414C50;  // "@ALP"
        public const uint FourCC_CUE = 0x40435545;  // "@CUE"
        public const uint FourCC_SFSH = 0x53465348; // "SFSH"

        public static bool IsUsmHeader(ReadOnlySpan<byte> header)
        {
            if (header.Length < 4)
            {
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
            return magic == FourCC_CRID;
        }

        public static bool TryParseChunkHeader(
            ReadOnlySpan<byte> headerBytes,
            long chunkOffset,
            long streamLength,
            out CriUsmChunkHeader header,
            out string? error)
        {
            header = default;
            error = null;

            if (headerBytes.Length < ChunkHeaderSize)
            {
                error = $"Truncated CRI USM chunk header at offset {chunkOffset}.";
                return false;
            }

            uint fourCcVal = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(0, 4));
            string fourCc = DecodeFourCC(fourCcVal);
            uint chunkSize = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(4, 4));
            ushort dataOffset = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(8, 2));
            ushort paddingSize = BinaryPrimitives.ReadUInt16BigEndian(headerBytes.Slice(10, 2));
            byte channelNumber = headerBytes[12];
            var dataType = (CriUsmDataType)(headerBytes[15] & 0x03);
            uint frameTime = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(16, 4));
            uint frameRate = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(20, 4));

            if (chunkSize < MinimumDataOffset)
            {
                error = $"CRI USM chunk '{fourCc}' at offset {chunkOffset} has invalid chunkSize ({chunkSize} < {MinimumDataOffset}).";
                return false;
            }

            if (dataOffset < MinimumDataOffset || dataOffset > chunkSize)
            {
                error = $"CRI USM chunk '{fourCc}' at offset {chunkOffset} has invalid dataOffset ({dataOffset}) for chunkSize ({chunkSize}).";
                return false;
            }

            long payloadLength = (long)chunkSize - dataOffset - paddingSize;
            if (payloadLength < 0)
            {
                error = $"CRI USM chunk '{fourCc}' at offset {chunkOffset} has negative payload length (chunkSize={chunkSize}, dataOffset={dataOffset}, padding={paddingSize}).";
                return false;
            }

            if (chunkOffset < 0 || chunkOffset > long.MaxValue - 8L - chunkSize)
            {
                error = $"CRI USM chunk '{fourCc}' at offset {chunkOffset} overflows stream offset bounds.";
                return false;
            }

            long chunkEnd = chunkOffset + 8L + chunkSize;
            if (streamLength >= 0 && chunkEnd > streamLength)
            {
                error = $"CRI USM chunk '{fourCc}' at offset {chunkOffset} extends beyond stream length ({chunkEnd} > {streamLength}).";
                return false;
            }

            long payloadOffset = chunkOffset + 8L + dataOffset;
            header = new CriUsmChunkHeader(
                FourCC: fourCc,
                FourCCValue: fourCcVal,
                ChunkSize: chunkSize,
                DataOffset: dataOffset,
                PaddingSize: paddingSize,
                ChannelNumber: channelNumber,
                DataType: dataType,
                FrameTime: frameTime,
                FrameRate: frameRate,
                ChunkOffset: chunkOffset,
                PayloadOffset: payloadOffset,
                PayloadLength: payloadLength);
            return true;
        }

        public static CriUsmDocument Inspect(
            Stream stream,
            string sourceName,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead)
            {
                throw new ArgumentException("Input stream must be readable.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            long streamLength = stream.CanSeek ? stream.Length : -1L;
            if (streamLength >= 0)
            {
                effectiveLimits.EnsureWithinSizeLimit(streamLength, sourceName);
            }

            if (stream.CanSeek && stream.Position != 0)
            {
                stream.Position = 0;
            }

            var diagnostics = new List<ExternalDiagnostic>();
            var containerMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var tracksByKey = new Dictionary<(uint StmId, int ChNo), MutableTrackState>();
            var trackOrder = new List<(uint StmId, int ChNo)>();

            byte[] headerBuf = new byte[ChunkHeaderSize];
            long position = 0;
            int chunkCount = 0;
            int headerChunkCount = 0;
            bool sawCrid = false;
            bool containerEncrypted = false;
            ExternalProtectionStatus containerProtection = ExternalProtectionStatus.None;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int headerRead = ReadExactOrEof(stream, headerBuf, 0, ChunkHeaderSize);
                if (headerRead == 0)
                {
                    break;
                }

                if (headerRead < ChunkHeaderSize)
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_TRUNCATED_HEADER",
                        ExternalDiagnosticSeverity.Warning,
                        $"Trailing truncated CRI USM chunk header ({headerRead} bytes) at offset {position}.",
                        sourceName));
                    break;
                }

                chunkCount++;

                if (!TryParseChunkHeader(headerBuf, position, streamLength, out var chunk, out string? parseError))
                {
                    if (!sawCrid && chunkCount == 1)
                    {
                        throw new InvalidDataException(parseError ?? "Invalid CRI USM header.");
                    }

                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_INVALID_CHUNK",
                        ExternalDiagnosticSeverity.Warning,
                        parseError ?? $"Invalid CRI USM chunk at offset {position}.",
                        sourceName));
                    break;
                }

                if (chunkCount == 1 && chunk.FourCCValue != FourCC_CRID)
                {
                    throw new InvalidDataException(
                        $"CRI USM file '{sourceName}' does not start with a 'CRID' chunk (found '{chunk.FourCC}').");
                }

                if (chunk.FourCCValue == FourCC_CRID)
                {
                    sawCrid = true;
                }

                long extraHeaderBytes = chunk.DataOffset - MinimumDataOffset;
                if (extraHeaderBytes > 0)
                {
                    SkipBytes(stream, extraHeaderBytes);
                }

                long nextChunkOffset = position + 8L + chunk.ChunkSize;
                if (streamLength < 0)
                {
                    effectiveLimits.EnsureWithinSizeLimit(nextChunkOffset, sourceName);
                }

                bool isTrackChunk = IsMediaStreamFourCC(chunk.FourCCValue);
                MutableTrackState? track = null;
                if (isTrackChunk)
                {
                    track = GetOrCreateTrack(tracksByKey, trackOrder, chunk.FourCCValue, chunk.ChannelNumber);
                }

                if (chunk.DataType == CriUsmDataType.Header || chunk.DataType == CriUsmDataType.Metadata)
                {
                    // Only header/metadata chunks are buffered and parsed as @UTF tables, so only they count
                    // against the entry limit. Stream-data chunks are skipped in O(1) memory; long, multi-GB
                    // movies legitimately contain hundreds of thousands of them.
                    headerChunkCount++;
                    effectiveLimits.EnsureWithinEntryLimit(headerChunkCount, $"CRI USM header chunks ({sourceName})");

                    if (chunk.PayloadLength > 0)
                    {
                        if (chunk.PayloadLength > MaxUtfChunkPayloadBytes)
                        {
                            effectiveLimits.EnsureWithinSizeLimit(chunk.PayloadLength, $"CRI USM {chunk.FourCC} table");
                            diagnostics.Add(new ExternalDiagnostic(
                                "CRI_USM_OVERSIZED_TABLE",
                                ExternalDiagnosticSeverity.Warning,
                                $"Skipped oversized {chunk.FourCC} {chunk.DataType} payload ({chunk.PayloadLength} bytes).",
                                sourceName));
                            SkipBytes(stream, chunk.PayloadLength);
                        }
                        else
                        {
                            byte[]? payload = ReadPayloadIfComplete(stream, (int)chunk.PayloadLength, streamLength >= 0);
                            if (payload == null)
                            {
                                diagnostics.Add(new ExternalDiagnostic(
                                    "CRI_USM_TRUNCATED_PAYLOAD",
                                    ExternalDiagnosticSeverity.Warning,
                                    $"Truncated {chunk.FourCC} {chunk.DataType} payload at offset {chunk.PayloadOffset}.",
                                    sourceName));
                            }
                            else if (CriUtfTableReader.IsUtfTable(payload))
                            {
                                TryProcessUtfChunk(
                                    chunk,
                                    payload,
                                    tracksByKey,
                                    trackOrder,
                                    containerMeta,
                                    diagnostics,
                                    effectiveLimits,
                                    ref containerEncrypted,
                                    ref containerProtection);
                            }
                            else
                            {
                                // Non-@UTF payload in a header/metadata chunk indicates obfuscated/encrypted @UTF table.
                                if (track != null)
                                {
                                    track.IsEncrypted = true;
                                    track.ProtectionStatus = ExternalProtectionStatus.Obfuscated;
                                }
                                else
                                {
                                    containerEncrypted = true;
                                    containerProtection = ExternalProtectionStatus.Obfuscated;
                                }

                                diagnostics.Add(new ExternalDiagnostic(
                                    "CRI_USM_OBFUSCATED_TABLE",
                                    ExternalDiagnosticSeverity.Warning,
                                    $"CRI USM {chunk.FourCC} {chunk.DataType} payload does not start with '@UTF'; header appears encrypted or obfuscated and is not decrypted.",
                                    chunk.FourCC));
                            }
                        }
                    }
                }
                else if (chunk.DataType == CriUsmDataType.StreamData)
                {
                    if (track != null)
                    {
                        track.PayloadSizeBytes += chunk.PayloadLength;
                        track.ChunkCount++;

                        // Probe the first few bytes of the first audio/video stream chunk for masked/encrypted headers
                        // without reading the whole chunk into memory.
                        if (track.ChunkCount == 1 && chunk.PayloadLength >= 4)
                        {
                            int probeLen = (int)Math.Min(chunk.PayloadLength, 20L);
                            byte[] probe = new byte[probeLen];
                            int got = ReadExactOrEof(stream, probe, 0, probeLen);
                            if (got == probeLen)
                            {
                                DetectElementaryStreamEncryption(track, probe, diagnostics);
                            }

                            long remaining = chunk.PayloadLength - got;
                            if (remaining > 0)
                            {
                                SkipBytes(stream, remaining);
                            }
                        }
                        else if (chunk.PayloadLength > 0)
                        {
                            SkipBytes(stream, chunk.PayloadLength);
                        }
                    }
                    else if (chunk.PayloadLength > 0)
                    {
                        SkipBytes(stream, chunk.PayloadLength);
                    }
                }
                else
                {
                    // SectionEnd or other control chunk
                    if (chunk.PayloadLength > 0)
                    {
                        SkipBytes(stream, chunk.PayloadLength);
                    }
                }

                if (chunk.PaddingSize > 0)
                {
                    SkipBytes(stream, chunk.PaddingSize);
                }

                position = nextChunkOffset;
            }

            if (!sawCrid)
            {
                throw new InvalidDataException($"Input '{sourceName}' does not contain a valid CRIWARE Sofdec 'CRID' header.");
            }

            long finalFileSize = streamLength >= 0 ? streamLength : position;
            var builtTracks = new List<VideoTrackDescriptor>(trackOrder.Count);
            double maxDuration = 0d;

            for (int i = 0; i < trackOrder.Count; i++)
            {
                var state = tracksByKey[trackOrder[i]];
                if (containerEncrypted && !state.IsEncrypted)
                {
                    state.IsEncrypted = true;
                    state.ProtectionStatus = containerProtection != ExternalProtectionStatus.None
                        ? containerProtection
                        : ExternalProtectionStatus.Encrypted;
                }

                double duration = state.ComputeDurationSeconds();
                if (duration > 0d)
                {
                    effectiveLimits.EnsureWithinDurationLimit(duration, $"CRI USM track {state.TrackId}");
                    if (duration > maxDuration)
                    {
                        maxDuration = duration;
                    }
                }

                if (state.IsEncrypted)
                {
                    containerEncrypted = true;
                    if (containerProtection == ExternalProtectionStatus.None)
                    {
                        containerProtection = state.ProtectionStatus != ExternalProtectionStatus.None
                            ? state.ProtectionStatus
                            : ExternalProtectionStatus.Encrypted;
                    }
                }

                builtTracks.Add(state.ToDescriptor(duration));
            }

            containerMeta["totalChunks"] = chunkCount.ToString(CultureInfo.InvariantCulture);
            containerMeta["trackCount"] = builtTracks.Count.ToString(CultureInfo.InvariantCulture);

            return new CriUsmDocument
            {
                SourceName = sourceName,
                FileSizeBytes = finalFileSize,
                TotalChunkCount = chunkCount,
                DurationSeconds = Math.Round(maxDuration, 6),
                IsEncrypted = containerEncrypted,
                ProtectionStatus = containerEncrypted
                    ? (containerProtection != ExternalProtectionStatus.None ? containerProtection : ExternalProtectionStatus.Encrypted)
                    : ExternalProtectionStatus.None,
                Tracks = builtTracks,
                Metadata = containerMeta,
                Diagnostics = diagnostics
            };
        }

        public static VideoStreamExtractionResult DemuxStreams(
            Stream sourceStream,
            string sourceFileName,
            string outputDirectory,
            VideoStreamExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sourceStream);
            if (!sourceStream.CanSeek)
            {
                return new VideoStreamExtractionResult
                {
                    Success = false,
                    OutputDirectory = outputDirectory ?? string.Empty,
                    ErrorMessage = "CRI USM stream demuxing requires a seekable source stream."
                };
            }

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new VideoStreamExtractionResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new VideoStreamExtractionOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;
            string fullRoot = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullRoot);

            CriUsmDocument doc;
            try
            {
                sourceStream.Position = 0;
                doc = Inspect(sourceStream, sourceFileName, limits, cancellationToken);
            }
            catch (ExternalResourceLimitException ex)
            {
                return new VideoStreamExtractionResult
                {
                    Success = false,
                    OutputDirectory = fullRoot,
                    ErrorMessage = ex.Message,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_LIMIT_EXCEEDED", ExternalDiagnosticSeverity.Error, ex.Message, sourceFileName)
                    }
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new VideoStreamExtractionResult
                {
                    Success = false,
                    OutputDirectory = fullRoot,
                    ErrorMessage = ex.Message,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("CRI_USM_DEMUX_ERROR", ExternalDiagnosticSeverity.Error, ex.Message, sourceFileName)
                    }
                };
            }

            var diagnostics = new List<ExternalDiagnostic>(doc.Diagnostics);
            var filter = options.TrackIds != null && options.TrackIds.Count > 0
                ? new HashSet<string>(options.TrackIds, StringComparer.OrdinalIgnoreCase)
                : null;

            string baseStem = DefaultExternalResourceExporter.SanitizeFileNameSegment(
                Path.GetFileNameWithoutExtension(sourceFileName));
            var reservedPaths = SafePathValidator.CreateReservedPathSet();

            var writers = new Dictionary<(uint StmId, int ChNo), StreamWriterState>();
            var entries = new List<VideoExtractedTrackEntry>(doc.Tracks.Count);
            var entryIndexByKey = new Dictionary<(uint StmId, int ChNo), int>();

            try
            {
                for (int i = 0; i < doc.Tracks.Count; i++)
                {
                    var track = doc.Tracks[i];
                    if (filter != null && !filter.Contains(track.TrackId))
                    {
                        continue;
                    }

                    if (track.IsEncrypted || track.ProtectionStatus != ExternalProtectionStatus.None)
                    {
                        string reason = $"CRI USM track '{track.TrackId}' is encrypted or obfuscated ({track.ProtectionStatus}); elementary stream extraction is skipped without bypassing protection.";
                        diagnostics.Add(new ExternalDiagnostic("VID_EXTRACT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, track.TrackId));
                        entries.Add(new VideoExtractedTrackEntry
                        {
                            TrackId = track.TrackId,
                            Kind = track.Kind,
                            Codec = track.Codec,
                            Extracted = false,
                            SkippedReason = reason
                        });
                        continue;
                    }

                    if (track.PayloadSizeBytes <= 0)
                    {
                        string reason = $"CRI USM track '{track.TrackId}' contains no elementary stream data chunks.";
                        entries.Add(new VideoExtractedTrackEntry
                        {
                            TrackId = track.TrackId,
                            Kind = track.Kind,
                            Codec = track.Codec,
                            Extracted = false,
                            SkippedReason = reason
                        });
                        continue;
                    }

                    uint stmId = ResolveFourCCFromTrack(track);
                    var key = (stmId, track.ChannelNumber);
                    string ext = GetElementaryExtension(track.Kind, track.Codec);
                    string fileName = $"{baseStem}_{DefaultExternalResourceExporter.SanitizeFileNameSegment(track.TrackId)}{ext}";
                    string outPath = options.OverwriteExisting
                        ? SafePathValidator.ResolveSafeOutputPath(fullRoot, fileName)
                        : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, fileName, reservedPaths, checkExistingOnDisk: true);

                    var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize);
                    writers[key] = new StreamWriterState(track, outPath, fs);
                    entryIndexByKey[key] = entries.Count;
                    entries.Add(new VideoExtractedTrackEntry
                    {
                        TrackId = track.TrackId,
                        Kind = track.Kind,
                        Codec = track.Codec,
                        Extracted = true,
                        OutputPath = outPath
                    });
                }

                if (writers.Count > 0)
                {
                    sourceStream.Position = 0;
                    long streamLength = sourceStream.Length;
                    byte[] headerBuf = new byte[ChunkHeaderSize];
                    byte[] copyBuf = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                    long totalWritten = 0;
                    long position = 0;
                    int chunkCount = 0;

                    try
                    {
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            int headerRead = ReadExactOrEof(sourceStream, headerBuf, 0, ChunkHeaderSize);
                            if (headerRead < ChunkHeaderSize)
                            {
                                break;
                            }

                            chunkCount++;

                            if (!TryParseChunkHeader(headerBuf, position, streamLength, out var chunk, out _))
                            {
                                break;
                            }

                            long extraHeaderBytes = chunk.DataOffset - MinimumDataOffset;
                            if (extraHeaderBytes > 0)
                            {
                                SkipBytes(sourceStream, extraHeaderBytes);
                            }

                            if (chunk.DataType == CriUsmDataType.StreamData
                                && chunk.PayloadLength > 0
                                && writers.TryGetValue((chunk.FourCCValue, chunk.ChannelNumber), out var writerState))
                            {
                                long remaining = chunk.PayloadLength;
                                while (remaining > 0)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    int toRead = (int)Math.Min(remaining, CopyBufferSize);
                                    int n = sourceStream.Read(copyBuf, 0, toRead);
                                    if (n <= 0)
                                    {
                                        throw new EndOfStreamException($"Unexpected EOF while demuxing CRI USM track '{writerState.Track.TrackId}'.");
                                    }

                                    // Demuxing is a 1:1 copy of payload bytes already present in the source file,
                                    // so the output is physically bounded by the input size; no decompression
                                    // limit applies to long, multi-GB movies.
                                    totalWritten += n;
                                    writerState.Stream.Write(copyBuf, 0, n);
                                    writerState.BytesWritten += n;
                                    remaining -= n;
                                }

                                writerState.ChunkCount++;
                            }
                            else if (chunk.PayloadLength > 0)
                            {
                                SkipBytes(sourceStream, chunk.PayloadLength);
                            }

                            if (chunk.PaddingSize > 0)
                            {
                                SkipBytes(sourceStream, chunk.PaddingSize);
                            }

                            position += 8L + chunk.ChunkSize;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(copyBuf);
                    }

                    foreach (var kvp in writers)
                    {
                        int idx = entryIndexByKey[kvp.Key];
                        var st = kvp.Value;
                        entries[idx] = new VideoExtractedTrackEntry
                        {
                            TrackId = st.Track.TrackId,
                            Kind = st.Track.Kind,
                            Codec = st.Track.Codec,
                            Extracted = st.BytesWritten > 0,
                            OutputPath = st.OutputPath,
                            OutputSizeBytes = st.BytesWritten,
                            ChunkCount = st.ChunkCount
                        };
                    }
                }
            }
            finally
            {
                foreach (var writer in writers.Values)
                {
                    writer.Stream.Dispose();
                }
            }

            string? sidecarPath = null;
            if (options.WriteMetadataSidecar)
            {
                string sidecarFileName = $"{baseStem}.video.metadata.json";
                sidecarPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, sidecarFileName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, sidecarFileName, reservedPaths, checkExistingOnDisk: true);

                var payload = new
                {
                    schemaVersion = 1,
                    formatId = ExternalVideoModule.CriUsmFormatId,
                    source = doc.SourceName,
                    fileSizeBytes = doc.FileSizeBytes,
                    durationSeconds = doc.DurationSeconds,
                    isEncrypted = doc.IsEncrypted,
                    protectionStatus = doc.ProtectionStatus,
                    tracks = doc.Tracks,
                    extractedTracks = entries,
                    metadata = doc.Metadata,
                    diagnostics
                };

                string json = JsonSerializer.Serialize(payload, JsonOptions)
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n");
                File.WriteAllText(sidecarPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return new VideoStreamExtractionResult
            {
                Success = true,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = sidecarPath,
                Tracks = entries,
                Diagnostics = diagnostics
            };
        }

        private static void TryProcessUtfChunk(
            CriUsmChunkHeader chunk,
            byte[] payload,
            Dictionary<(uint StmId, int ChNo), MutableTrackState> tracksByKey,
            List<(uint StmId, int ChNo)> trackOrder,
            Dictionary<string, string> containerMeta,
            List<ExternalDiagnostic> diagnostics,
            ExternalResourceLimits limits,
            ref bool containerEncrypted,
            ref ExternalProtectionStatus containerProtection)
        {
            CriUtfTable table;
            try
            {
                table = CriUtfTableReader.Read(payload, limits, currentDepth: 1);
            }
            catch (ExternalResourceLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_USM_UTF_PARSE_ERROR",
                    ExternalDiagnosticSeverity.Warning,
                    $"Failed to parse '@UTF' table in {chunk.FourCC} {chunk.DataType} chunk: {ex.Message}",
                    chunk.FourCC));
                return;
            }

            if (chunk.FourCCValue == FourCC_CRID)
            {
                ProcessCridTable(
                    table,
                    tracksByKey,
                    trackOrder,
                    containerMeta,
                    diagnostics,
                    ref containerEncrypted,
                    ref containerProtection);
                return;
            }

            if (IsMediaStreamFourCC(chunk.FourCCValue))
            {
                var track = GetOrCreateTrack(tracksByKey, trackOrder, chunk.FourCCValue, chunk.ChannelNumber);
                ProcessTrackUtfTable(track, chunk.DataType, table, diagnostics);
            }
        }

        private static void ProcessCridTable(
            CriUtfTable table,
            Dictionary<(uint StmId, int ChNo), MutableTrackState> tracksByKey,
            List<(uint StmId, int ChNo)> trackOrder,
            Dictionary<string, string> containerMeta,
            List<ExternalDiagnostic> diagnostics,
            ref bool containerEncrypted,
            ref ExternalProtectionStatus containerProtection)
        {
            for (int r = 0; r < table.Rows.Count; r++)
            {
                var row = table.Rows[r];
                bool rowEncrypted = HasEncryptionFlag(row, out string? encReason);

                uint stmId = FourCC_CRID;
                if (row.TryGetUInt32("stmid", out uint rawStmId))
                {
                    stmId = rawStmId;
                }

                int chNo = -1;
                if (row.TryGetInt32("chno", out int parsedChNo))
                {
                    chNo = parsedChNo;
                }

                if (stmId == FourCC_CRID || chNo < 0)
                {
                    if (row.TryGetString("filename", out string fn) && !string.IsNullOrEmpty(fn))
                    {
                        containerMeta["filename"] = fn;
                    }

                    if (row.TryGetUInt64("filesize", out ulong fs))
                    {
                        containerMeta["declaredFileSize"] = fs.ToString(CultureInfo.InvariantCulture);
                    }

                    if (row.TryGetUInt32("fmtver", out uint fmtver))
                    {
                        containerMeta["fmtver"] = $"0x{fmtver:X8}";
                    }

                    if (row.TryGetUInt32("avbps", out uint avbps) && avbps > 0)
                    {
                        containerMeta["averageBitRate"] = avbps.ToString(CultureInfo.InvariantCulture);
                    }

                    if (rowEncrypted)
                    {
                        containerEncrypted = true;
                        containerProtection = ExternalProtectionStatus.Encrypted;
                        diagnostics.Add(new ExternalDiagnostic(
                            "CRI_USM_ENCRYPTED",
                            ExternalDiagnosticSeverity.Warning,
                            $"CRI USM container header indicates encryption ({encReason}); protected streams will not be decrypted or extracted.",
                            "CRID"));
                    }

                    continue;
                }

                if (!IsMediaStreamFourCC(stmId))
                {
                    continue;
                }

                var track = GetOrCreateTrack(tracksByKey, trackOrder, stmId, chNo);
                if (row.TryGetString("filename", out string trackFn) && !string.IsNullOrEmpty(trackFn))
                {
                    track.Name = trackFn;
                    track.Metadata["filename"] = trackFn;
                }

                if (row.TryGetUInt64("filesize", out ulong trackFs) && trackFs > 0)
                {
                    track.Metadata["declaredFileSize"] = trackFs.ToString(CultureInfo.InvariantCulture);
                }

                if (row.TryGetUInt32("avbps", out uint trackBps) && trackBps > 0)
                {
                    track.BitRate = trackBps;
                }

                if (rowEncrypted)
                {
                    track.IsEncrypted = true;
                    track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_TRACK_ENCRYPTED",
                        ExternalDiagnosticSeverity.Warning,
                        $"CRI USM track '{track.TrackId}' header indicates encryption ({encReason}); protected stream will not be decrypted.",
                        track.TrackId));
                }
            }
        }

        private static void ProcessTrackUtfTable(
            MutableTrackState track,
            CriUsmDataType dataType,
            CriUtfTable table,
            List<ExternalDiagnostic> diagnostics)
        {
            if (table.Rows.Count == 0)
            {
                return;
            }

            var row = table.Rows[0];

            if (HasEncryptionFlag(row, out string? encReason))
            {
                track.IsEncrypted = true;
                track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                diagnostics.Add(new ExternalDiagnostic(
                    "CRI_USM_TRACK_ENCRYPTED",
                    ExternalDiagnosticSeverity.Warning,
                    $"CRI USM track '{track.TrackId}' {dataType} table indicates encryption ({encReason}); protected stream will not be decrypted.",
                    track.TrackId));
            }

            if (track.Kind == VideoTrackKind.Video || track.Kind == VideoTrackKind.Alpha)
            {
                if (row.TryGetInt32("width", out int w) && w > 0)
                {
                    track.Width = w;
                }

                if (row.TryGetInt32("height", out int h) && h > 0)
                {
                    track.Height = h;
                }

                if (row.TryGetInt32("mat_width", out int mw) && mw > 0)
                {
                    track.Metadata["matWidth"] = mw.ToString(CultureInfo.InvariantCulture);
                    if (track.Width <= 0)
                    {
                        track.Width = mw;
                    }
                }

                if (row.TryGetInt32("mat_height", out int mh) && mh > 0)
                {
                    track.Metadata["matHeight"] = mh.ToString(CultureInfo.InvariantCulture);
                    if (track.Height <= 0)
                    {
                        track.Height = mh;
                    }
                }

                if (row.TryGetUInt32("framerate_n", out uint frn) && frn > 0)
                {
                    uint frd = row.TryGetUInt32("framerate_d", out uint rawFrd) && rawFrd > 0 ? rawFrd : 1u;
                    track.FrameRate = (double)frn / frd;
                    track.Metadata["frameRateNumerator"] = frn.ToString(CultureInfo.InvariantCulture);
                    track.Metadata["frameRateDenominator"] = frd.ToString(CultureInfo.InvariantCulture);
                }

                if (row.TryGetUInt64("total_frames", out ulong tf) && tf > 0)
                {
                    track.TotalFrames = (long)Math.Min(tf, long.MaxValue);
                }

                if (row.TryGetUInt32("mpeg_codec", out uint mpegCodec))
                {
                    track.Codec = MapCriVideoCodec(mpegCodec);
                    track.Metadata["mpegCodecId"] = mpegCodec.ToString(CultureInfo.InvariantCulture);
                }
            }
            else if (track.Kind == VideoTrackKind.Audio)
            {
                if (row.TryGetUInt32("audio_codec", out uint audioCodec))
                {
                    track.Codec = MapCriAudioCodec(audioCodec);
                    track.Metadata["audioCodecId"] = audioCodec.ToString(CultureInfo.InvariantCulture);
                }

                if (row.TryGetInt32("sampling_rate", out int sr) && sr > 0)
                {
                    track.SampleRate = sr;
                }

                if (row.TryGetInt32("num_channels", out int ch) && ch > 0)
                {
                    track.Channels = ch;
                }

                if (row.TryGetUInt64("total_samples", out ulong totalSamples) && totalSamples > 0)
                {
                    track.TotalSamples = (long)Math.Min(totalSamples, long.MaxValue);
                }
                else if (row.TryGetUInt64("num_samples", out ulong numSamples) && numSamples > 0)
                {
                    track.TotalSamples = (long)Math.Min(numSamples, long.MaxValue);
                }
            }
            else if (track.Kind == VideoTrackKind.Subtitle)
            {
                if (row.TryGetString("language", out string lang) && !string.IsNullOrWhiteSpace(lang))
                {
                    track.Language = lang;
                }
                else if (row.TryGetString("lang", out string langShort) && !string.IsNullOrWhiteSpace(langShort))
                {
                    track.Language = langShort;
                }

                if (row.TryGetString("codec", out string subCodec) && !string.IsNullOrWhiteSpace(subCodec))
                {
                    track.Codec = subCodec;
                }
                else if (string.IsNullOrEmpty(track.Codec))
                {
                    track.Codec = "CRI-Subtitle";
                }
            }

            if (row.TryGetString("filename", out string fn) && !string.IsNullOrWhiteSpace(fn))
            {
                track.Name = fn;
                track.Metadata["filename"] = fn;
            }

            if (row.TryGetUInt64("filesize", out ulong fs) && fs > 0)
            {
                track.Metadata["declaredFileSize"] = fs.ToString(CultureInfo.InvariantCulture);
            }

            if (dataType == CriUsmDataType.Metadata && table.Rows.Count > 0)
            {
                track.Metadata["seekEntries"] = table.Rows.Count.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static void DetectElementaryStreamEncryption(
            MutableTrackState track,
            ReadOnlySpan<byte> probe,
            List<ExternalDiagnostic> diagnostics)
        {
            if (track.IsEncrypted || probe.Length < 4)
            {
                return;
            }

            if (track.Kind == VideoTrackKind.Audio)
            {
                // Masked HCA header: 'H'|0x80, 'C'|0x80, 'A'|0x80, 0x00
                if (probe[0] == 0xC8 && probe[1] == 0xC3 && probe[2] == 0xC1 && probe[3] == 0x00)
                {
                    track.IsEncrypted = true;
                    track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_AUDIO_ENCRYPTED",
                        ExternalDiagnosticSeverity.Warning,
                        $"CRI USM audio track '{track.TrackId}' contains a masked HCA stream header; protected audio will not be decrypted.",
                        track.TrackId));
                }
                // Encrypted ADX header: 0x80 0x00 with encryption flag bit (0x08) at byte 19
                else if (probe.Length >= 20 && probe[0] == 0x80 && probe[1] == 0x00 && (probe[19] & 0x08) != 0)
                {
                    track.IsEncrypted = true;
                    track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_AUDIO_ENCRYPTED",
                        ExternalDiagnosticSeverity.Warning,
                        $"CRI USM audio track '{track.TrackId}' contains an encrypted ADX stream; protected audio will not be decrypted.",
                        track.TrackId));
                }
            }
        }

        private static bool HasEncryptionFlag(CriUtfRow row, out string? reason)
        {
            string[] flagColumns = { "enc_type", "encrypted", "encrypt", "crypt", "scramble", "ciph_type" };
            for (int i = 0; i < flagColumns.Length; i++)
            {
                string col = flagColumns[i];
                if (row.TryGetUInt64(col, out ulong val) && val != 0)
                {
                    reason = $"{col}={val}";
                    return true;
                }
            }

            reason = null;
            return false;
        }

        private static bool IsMediaStreamFourCC(uint fourCc)
        {
            return fourCc == FourCC_SFV
                || fourCc == FourCC_SFA
                || fourCc == FourCC_SBT
                || fourCc == FourCC_ALP;
        }

        private static VideoTrackKind MapFourCCToKind(uint fourCc) => fourCc switch
        {
            FourCC_SFV => VideoTrackKind.Video,
            FourCC_SFA => VideoTrackKind.Audio,
            FourCC_SBT => VideoTrackKind.Subtitle,
            FourCC_ALP => VideoTrackKind.Alpha,
            _ => VideoTrackKind.Unknown
        };

        private static string MapCriVideoCodec(uint codecId) => codecId switch
        {
            1 => "MPEG-1",
            2 => "MPEG-2",
            5 => "H.264/AVC",
            9 => "VP9",
            10 => "H.265/HEVC",
            11 => "AV1",
            _ => $"CRI-Video-{codecId}"
        };

        private static string MapCriAudioCodec(uint codecId) => codecId switch
        {
            0 => "ADX",
            2 => "ADX",
            4 => "HCA",
            5 => "HCA-MX",
            6 => "Vorbis",
            7 => "Opus",
            _ => $"CRI-Audio-{codecId}"
        };

        private static string GetElementaryExtension(VideoTrackKind kind, string codec)
        {
            if (kind == VideoTrackKind.Video)
            {
                if (codec.Contains("H.264", StringComparison.OrdinalIgnoreCase)) return ".h264";
                if (codec.Contains("H.265", StringComparison.OrdinalIgnoreCase) || codec.Contains("HEVC", StringComparison.OrdinalIgnoreCase)) return ".h265";
                if (codec.Contains("VP9", StringComparison.OrdinalIgnoreCase)) return ".ivf";
                if (codec.Contains("AV1", StringComparison.OrdinalIgnoreCase)) return ".av1";
                if (codec.Contains("MPEG-1", StringComparison.OrdinalIgnoreCase)) return ".m1v";
                return ".m2v";
            }

            if (kind == VideoTrackKind.Audio)
            {
                if (codec.Contains("HCA", StringComparison.OrdinalIgnoreCase)) return ".hca";
                if (codec.Contains("ADX", StringComparison.OrdinalIgnoreCase)) return ".adx";
                if (codec.Contains("Opus", StringComparison.OrdinalIgnoreCase)) return ".opus";
                if (codec.Contains("Vorbis", StringComparison.OrdinalIgnoreCase)) return ".ogg";
                return ".sfa";
            }

            if (kind == VideoTrackKind.Subtitle)
            {
                return ".sbt";
            }

            if (kind == VideoTrackKind.Alpha)
            {
                return ".alp";
            }

            return ".bin";
        }

        private static uint ResolveFourCCFromTrack(VideoTrackDescriptor track) => track.Kind switch
        {
            VideoTrackKind.Video => FourCC_SFV,
            VideoTrackKind.Audio => FourCC_SFA,
            VideoTrackKind.Subtitle => FourCC_SBT,
            VideoTrackKind.Alpha => FourCC_ALP,
            _ => FourCC_SFV
        };

        private static MutableTrackState GetOrCreateTrack(
            Dictionary<(uint StmId, int ChNo), MutableTrackState> tracksByKey,
            List<(uint StmId, int ChNo)> trackOrder,
            uint stmId,
            int chNo)
        {
            var key = (stmId, chNo);
            if (!tracksByKey.TryGetValue(key, out var state))
            {
                var kind = MapFourCCToKind(stmId);
                string prefix = kind switch
                {
                    VideoTrackKind.Video => "video",
                    VideoTrackKind.Audio => "audio",
                    VideoTrackKind.Subtitle => "subtitle",
                    VideoTrackKind.Alpha => "alpha",
                    _ => "stream"
                };

                state = new MutableTrackState
                {
                    StmId = stmId,
                    ChannelNumber = chNo,
                    Kind = kind,
                    TrackId = $"{prefix}_{chNo:D2}",
                    Name = $"{prefix}_{chNo:D2}",
                    Codec = kind switch
                    {
                        VideoTrackKind.Video => "CRI-Sofdec-Video",
                        VideoTrackKind.Audio => "CRI-Sofdec-Audio",
                        VideoTrackKind.Subtitle => "CRI-Subtitle",
                        VideoTrackKind.Alpha => "CRI-Alpha",
                        _ => "Unknown"
                    }
                };
                state.Metadata["stmid"] = DecodeFourCC(stmId);
                state.Metadata["chno"] = chNo.ToString(CultureInfo.InvariantCulture);

                tracksByKey[key] = state;
                trackOrder.Add(key);
            }

            return state;
        }

        private static string DecodeFourCC(uint value)
        {
            Span<char> chars = stackalloc char[4];
            chars[0] = ToPrintableAscii((byte)(value >> 24));
            chars[1] = ToPrintableAscii((byte)(value >> 16));
            chars[2] = ToPrintableAscii((byte)(value >> 8));
            chars[3] = ToPrintableAscii((byte)value);
            return new string(chars);
        }

        private static char ToPrintableAscii(byte b) => b >= 0x20 && b <= 0x7E ? (char)b : '.';

        /// <summary>
        /// Reads <paramref name="expectedLength"/> bytes from <paramref name="stream"/>. When the stream length is
        /// unknown (non-seekable), reads incrementally in bounded chunks so a truncated stream whose header claims
        /// a large table does not allocate the full declared size upfront.
        /// </summary>
        private static byte[]? ReadPayloadIfComplete(Stream stream, int expectedLength, bool hasKnownLength)
        {
            if (hasKnownLength || expectedLength <= CopyBufferSize)
            {
                byte[] buffer = new byte[expectedLength];
                return ReadExactOrEof(stream, buffer, 0, expectedLength) == expectedLength ? buffer : null;
            }

            using var ms = new MemoryStream(CopyBufferSize);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                int remaining = expectedLength;
                while (remaining > 0)
                {
                    int toRead = Math.Min(remaining, scratch.Length);
                    int n = stream.Read(scratch, 0, toRead);
                    if (n <= 0)
                    {
                        return null;
                    }

                    ms.Write(scratch, 0, n);
                    remaining -= n;
                }

                return ms.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        private static int ReadExactOrEof(Stream stream, byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, offset + total, count - total);
                if (n <= 0)
                {
                    break;
                }

                total += n;
            }

            return total;
        }

        private static void SkipBytes(Stream stream, long count)
        {
            if (count <= 0)
            {
                return;
            }

            if (stream.CanSeek)
            {
                stream.Seek(count, SeekOrigin.Current);
                return;
            }

            byte[] scratch = ArrayPool<byte>.Shared.Rent((int)Math.Min(count, 8192));
            try
            {
                long remaining = count;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(remaining, scratch.Length);
                    int n = stream.Read(scratch, 0, toRead);
                    if (n <= 0)
                    {
                        break;
                    }

                    remaining -= n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private sealed class StreamWriterState
        {
            public StreamWriterState(VideoTrackDescriptor track, string outputPath, FileStream stream)
            {
                Track = track;
                OutputPath = outputPath;
                Stream = stream;
            }

            public VideoTrackDescriptor Track { get; }
            public string OutputPath { get; }
            public FileStream Stream { get; }
            public long BytesWritten { get; set; }
            public int ChunkCount { get; set; }
        }

        private sealed class MutableTrackState
        {
            public uint StmId { get; init; }
            public int ChannelNumber { get; init; }
            public VideoTrackKind Kind { get; init; }
            public string TrackId { get; init; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Codec { get; set; } = string.Empty;
            public int Width { get; set; }
            public int Height { get; set; }
            public double FrameRate { get; set; }
            public long TotalFrames { get; set; }
            public int SampleRate { get; set; }
            public int Channels { get; set; }
            public long TotalSamples { get; set; }
            public long BitRate { get; set; }
            public string? Language { get; set; }
            public long PayloadSizeBytes { get; set; }
            public int ChunkCount { get; set; }
            public bool IsEncrypted { get; set; }
            public ExternalProtectionStatus ProtectionStatus { get; set; } = ExternalProtectionStatus.None;
            public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);

            public double ComputeDurationSeconds()
            {
                if ((Kind == VideoTrackKind.Video || Kind == VideoTrackKind.Alpha) && TotalFrames > 0 && FrameRate > 0d)
                {
                    return TotalFrames / FrameRate;
                }

                if (Kind == VideoTrackKind.Audio && TotalSamples > 0 && SampleRate > 0)
                {
                    return (double)TotalSamples / SampleRate;
                }

                return 0d;
            }

            public VideoTrackDescriptor ToDescriptor(double durationSeconds) => new()
            {
                TrackId = TrackId,
                Kind = Kind,
                Codec = Codec,
                Name = Name,
                ChannelNumber = ChannelNumber,
                Width = Width,
                Height = Height,
                FrameRate = Math.Round(FrameRate, 6),
                DurationSeconds = Math.Round(durationSeconds, 6),
                SampleRate = SampleRate,
                Channels = Channels,
                BitRate = BitRate,
                Language = Language,
                TotalFrames = TotalFrames,
                PayloadSizeBytes = PayloadSizeBytes,
                ChunkCount = ChunkCount,
                IsEncrypted = IsEncrypted,
                ProtectionStatus = IsEncrypted
                    ? (ProtectionStatus != ExternalProtectionStatus.None ? ProtectionStatus : ExternalProtectionStatus.Encrypted)
                    : ExternalProtectionStatus.None,
                Metadata = Metadata
            };
        }
    }
}
