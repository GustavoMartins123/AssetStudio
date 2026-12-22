using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public enum CriAwbSourceKind
    {
        None = 0,
        Embedded = 1,
        ExternalCompanion = 2
    }

    public sealed class CriAcbCue
    {
        public uint CueId { get; init; }
        public int CueIndex { get; init; }
        public string Name { get; init; } = string.Empty;
        public byte ReferenceType { get; init; }
        public ushort ReferenceIndex { get; init; }
        public int LengthMs { get; init; }
        public string? UserData { get; init; }
        public IReadOnlyList<int> WaveformIndices { get; init; } = Array.Empty<int>();
    }

    public sealed class CriAcbWaveform
    {
        public int WaveformIndex { get; init; }
        public ushort MemoryAwbId { get; init; }
        public ushort StreamAwbId { get; init; }
        public ushort StreamAwbPortNo { get; init; }
        public byte EncodeType { get; init; }
        public string CodecName { get; init; } = "Unknown";
        public byte StreamingMode { get; init; }
        public bool IsStreaming => StreamingMode != 0;
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public long SampleCount { get; init; }
        public double DurationSeconds => SampleRate > 0 ? (double)SampleCount / SampleRate : 0d;
        public bool HasLoop { get; init; }
        public uint? LoopStartSample { get; init; }
        public uint? LoopEndSample { get; init; }
        public bool IsEncrypted { get; init; }
        public bool IsDecodable { get; init; }
        public string? Diagnostic { get; init; }
        public CriAwbSourceKind AwbSource { get; init; }
        public int AwbEntryIndex { get; init; } = -1;
        public ushort AwbSubkey { get; init; }
        public long PayloadOffset { get; init; }
        public long PayloadSize { get; init; }
        public string? CueName { get; set; }
        public uint? CueId { get; set; }
    }

    public sealed class CriAcbDocument
    {
        public string Name { get; init; } = string.Empty;
        public uint Version { get; init; }
        public IReadOnlyList<CriAcbCue> Cues { get; init; } = Array.Empty<CriAcbCue>();
        public IReadOnlyList<CriAcbWaveform> Waveforms { get; init; } = Array.Empty<CriAcbWaveform>();
        public CriAwbArchive? EmbeddedAwb { get; init; }
        public byte[]? EmbeddedAwbBytes { get; init; }
        public long EmbeddedAwbFileOffset { get; init; } = -1;
        public long EmbeddedAwbFileSize { get; init; }
        public string? CompanionAwbPath { get; init; }
        public CriAwbArchive? ExternalAwb { get; init; }
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
    }

    public static class CriAcbParser
    {
        private static readonly HashSet<string> SkippedStreamBlobColumns = new(StringComparer.OrdinalIgnoreCase)
        {
            "AwbFile"
        };
        public static bool IsAcbSchema(CriUtfTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            for (int i = 0; i < table.Columns.Count; i++)
            {
                string colName = table.Columns[i].Name;
                if (colName.Equals("CueTable", StringComparison.OrdinalIgnoreCase)
                    || colName.Equals("WaveformTable", StringComparison.OrdinalIgnoreCase)
                    || colName.Equals("CueNameTable", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string MapEncodeTypeName(byte encodeType) => encodeType switch
        {
            0 => "ADX",
            1 => "PCM",
            2 => "HCA",
            3 => "VAG",
            4 => "ATRAC3",
            5 => "BCWAV",
            6 => "HCA-MX",
            7 => "NintendoDSP",
            8 => "ATRAC9",
            9 => "DSP",
            10 => "Vorbis",
            11 => "HCA-MX",
            13 => "DSP",
            19 => "Opus",
            _ => $"CRI_Codec_{encodeType}"
        };

        public static CriAcbDocument Parse(
            ReadOnlySpan<byte> acbBytes,
            string? acbFilePath = null,
            ExternalResourceLimits? limits = null)
        {
            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            var diagnostics = new List<string>();

            var rootTable = CriUtfTableReader.Read(acbBytes, effectiveLimits, currentDepth: 0);
            if (!IsAcbSchema(rootTable))
            {
                throw new InvalidDataException("CRIWARE '@UTF' table does not contain an ACB schema (CueTable/WaveformTable).");
            }

            if (rootTable.Rows.Count == 0)
            {
                throw new InvalidDataException("CRIWARE ACB header table has no rows.");
            }

            var headerRow = rootTable.Rows[0];
            headerRow.TryGetString("Name", out string bankName);
            if (string.IsNullOrWhiteSpace(bankName) && !string.IsNullOrWhiteSpace(acbFilePath))
            {
                bankName = Path.GetFileNameWithoutExtension(acbFilePath);
            }

            headerRow.TryGetUInt32("Version", out uint version);

            CriUtfTable? cueTable = TryReadSubTable(headerRow, "CueTable", effectiveLimits, diagnostics);
            CriUtfTable? cueNameTable = TryReadSubTable(headerRow, "CueNameTable", effectiveLimits, diagnostics);
            CriUtfTable? waveformTable = TryReadSubTable(headerRow, "WaveformTable", effectiveLimits, diagnostics);
            CriUtfTable? synthTable = TryReadSubTable(headerRow, "SynthTable", effectiveLimits, diagnostics);
            CriUtfTable? sequenceTable = TryReadSubTable(headerRow, "SequenceTable", effectiveLimits, diagnostics);
            CriUtfTable? trackTable = TryReadSubTable(headerRow, "TrackTable", effectiveLimits, diagnostics);

            byte[]? embeddedAwbBytes = null;
            CriAwbArchive? embeddedAwb = null;
            long embeddedAwbFileOffset = -1;
            long embeddedAwbFileSize = 0;
            if (CriUtfTableReader.TryGetBlobRange(acbBytes, "AwbFile", 0, out long embOffset, out long embLength) && embLength > 0)
            {
                embeddedAwbFileOffset = embOffset;
                embeddedAwbFileSize = embLength;
            }

            if (headerRow.TryGetBytes("AwbFile", out var awbBlob) && awbBlob.Length >= CriAwbReader.MinimumHeaderSize)
            {
                if (CriAwbReader.IsAfs2Archive(awbBlob))
                {
                    embeddedAwbBytes = awbBlob;
                    embeddedAwb = CriAwbReader.Read(awbBlob, effectiveLimits);
                }
                else
                {
                    diagnostics.Add("Embedded AwbFile payload does not have an AFS2 signature.");
                }
            }

            headerRow.TryGetBytes("StreamAwbHash", out byte[] streamAwbHash);
            headerRow.TryGetBytes("StreamAwbAfs2Header", out byte[] streamAwbHeader);

            string? companionAwbPath = null;
            CriAwbArchive? externalAwb = null;
            FileStream? externalAwbStream = null;
            MemoryStream? embeddedAwbStream = embeddedAwbBytes != null
                ? new MemoryStream(embeddedAwbBytes, writable: false)
                : null;

            try
            {
                if (!string.IsNullOrWhiteSpace(acbFilePath))
                {
                    companionAwbPath = FindCompanionAwbPath(acbFilePath, bankName, streamAwbHash, streamAwbHeader, effectiveLimits.MaxContainerSizeBytes);
                    if (companionAwbPath != null)
                    {
                        try
                        {
                            var fileInfo = new FileInfo(companionAwbPath);
                            effectiveLimits.EnsureWithinSizeLimit(fileInfo.Length, $"Companion AWB '{Path.GetFileName(companionAwbPath)}'");
                            var fs = new FileStream(companionAwbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
                            Span<byte> sig = stackalloc byte[4];
                            int sigRead = fs.Read(sig);
                            if (sigRead == 4 && CriAwbReader.IsAfs2Archive(sig))
                            {
                                fs.Seek(0, SeekOrigin.Begin);
                                externalAwb = CriAwbReader.Read(fs, effectiveLimits);
                                externalAwbStream = fs;
                            }
                            else
                            {
                                fs.Dispose();
                            }
                        }
                        catch (ExternalResourceLimitException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                        {
                            diagnostics.Add($"Failed to read companion AWB '{Path.GetFileName(companionAwbPath)}': {ex.Message}");
                        }
                    }
                }

                var cueNamesByIndex = ReadCueNameMap(cueNameTable);
                var waveforms = ParseWaveformsFromStreams(
                    waveformTable,
                    embeddedAwb,
                    embeddedAwbStream,
                    externalAwb,
                    externalAwbStream,
                    diagnostics,
                    CancellationToken.None);

                var cues = ParseCues(
                    cueTable,
                    cueNamesByIndex,
                    synthTable,
                    sequenceTable,
                    trackTable,
                    waveforms.Count);

                LinkCuesToWaveforms(cues, waveforms);

                return new CriAcbDocument
                {
                    Name = bankName,
                    Version = version,
                    Cues = cues,
                    Waveforms = waveforms,
                    EmbeddedAwb = embeddedAwb,
                    EmbeddedAwbBytes = embeddedAwbBytes,
                    EmbeddedAwbFileOffset = embeddedAwbFileOffset,
                    EmbeddedAwbFileSize = embeddedAwbFileSize,
                    CompanionAwbPath = companionAwbPath,
                    ExternalAwb = externalAwb,
                    Diagnostics = diagnostics
                };
            }
            finally
            {
                externalAwbStream?.Dispose();
                embeddedAwbStream?.Dispose();
            }
        }

        public static CriAcbDocument Parse(
            Stream acbStream,
            string? acbFilePath = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(acbStream);
            if (!acbStream.CanSeek)
            {
                throw new ArgumentException("CRIWARE ACB streaming parser requires a seekable stream.", nameof(acbStream));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            var diagnostics = new List<string>();
            var capturedBlobRanges = new Dictionary<string, (long FileOffset, long Length)>(StringComparer.OrdinalIgnoreCase);

            var rootTable = CriUtfTableReader.Read(
                acbStream,
                effectiveLimits,
                SkippedStreamBlobColumns,
                capturedBlobRanges,
                currentDepth: 0);

            if (!IsAcbSchema(rootTable))
            {
                throw new InvalidDataException("CRIWARE '@UTF' table does not contain an ACB schema (CueTable/WaveformTable).");
            }

            if (rootTable.Rows.Count == 0)
            {
                throw new InvalidDataException("CRIWARE ACB header table has no rows.");
            }

            var headerRow = rootTable.Rows[0];
            headerRow.TryGetString("Name", out string bankName);
            if (string.IsNullOrWhiteSpace(bankName) && !string.IsNullOrWhiteSpace(acbFilePath))
            {
                bankName = Path.GetFileNameWithoutExtension(acbFilePath);
            }

            headerRow.TryGetUInt32("Version", out uint version);

            CriUtfTable? cueTable = TryReadSubTable(headerRow, "CueTable", effectiveLimits, diagnostics);
            CriUtfTable? cueNameTable = TryReadSubTable(headerRow, "CueNameTable", effectiveLimits, diagnostics);
            CriUtfTable? waveformTable = TryReadSubTable(headerRow, "WaveformTable", effectiveLimits, diagnostics);
            CriUtfTable? synthTable = TryReadSubTable(headerRow, "SynthTable", effectiveLimits, diagnostics);
            CriUtfTable? sequenceTable = TryReadSubTable(headerRow, "SequenceTable", effectiveLimits, diagnostics);
            CriUtfTable? trackTable = TryReadSubTable(headerRow, "TrackTable", effectiveLimits, diagnostics);

            CriAwbArchive? embeddedAwb = null;
            SubStream? embeddedAwbStream = null;
            long embeddedAwbFileOffset = -1;
            long embeddedAwbFileSize = 0;

            if (capturedBlobRanges.TryGetValue("AwbFile", out var embeddedRange)
                && embeddedRange.Length >= CriAwbReader.MinimumHeaderSize)
            {
                embeddedAwbFileOffset = embeddedRange.FileOffset;
                embeddedAwbFileSize = embeddedRange.Length;

                Span<byte> sig = stackalloc byte[4];
                acbStream.Seek(embeddedRange.FileOffset, SeekOrigin.Begin);
                if (acbStream.Read(sig) == 4 && CriAwbReader.IsAfs2Archive(sig))
                {
                    embeddedAwbStream = new SubStream(acbStream, embeddedRange.FileOffset, embeddedRange.Length, leaveOpen: true);
                    embeddedAwb = CriAwbReader.Read(embeddedAwbStream, effectiveLimits, cancellationToken);
                }
                else
                {
                    diagnostics.Add("Embedded AwbFile payload does not have an AFS2 signature.");
                }
            }

            headerRow.TryGetBytes("StreamAwbHash", out byte[] streamAwbHash);
            headerRow.TryGetBytes("StreamAwbAfs2Header", out byte[] streamAwbHeader);

            string? companionAwbPath = null;
            CriAwbArchive? externalAwb = null;
            FileStream? externalAwbStream = null;

            try
            {
                if (!string.IsNullOrWhiteSpace(acbFilePath))
                {
                    companionAwbPath = FindCompanionAwbPath(acbFilePath, bankName, streamAwbHash, streamAwbHeader, effectiveLimits.MaxContainerSizeBytes);
                    if (companionAwbPath != null)
                    {
                        try
                        {
                            var fileInfo = new FileInfo(companionAwbPath);
                            effectiveLimits.EnsureWithinSizeLimit(fileInfo.Length, $"Companion AWB '{Path.GetFileName(companionAwbPath)}'");
                            var fs = new FileStream(companionAwbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
                            Span<byte> sig = stackalloc byte[4];
                            int sigRead = fs.Read(sig);
                            if (sigRead == 4 && CriAwbReader.IsAfs2Archive(sig))
                            {
                                fs.Seek(0, SeekOrigin.Begin);
                                externalAwb = CriAwbReader.Read(fs, effectiveLimits, cancellationToken);
                                externalAwbStream = fs;
                            }
                            else
                            {
                                fs.Dispose();
                            }
                        }
                        catch (ExternalResourceLimitException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                        {
                            diagnostics.Add($"Failed to read companion AWB '{Path.GetFileName(companionAwbPath)}': {ex.Message}");
                        }
                    }
                }

                var cueNamesByIndex = ReadCueNameMap(cueNameTable);
                var waveforms = ParseWaveformsFromStreams(
                    waveformTable,
                    embeddedAwb,
                    embeddedAwbStream,
                    externalAwb,
                    externalAwbStream,
                    diagnostics,
                    cancellationToken);

                var cues = ParseCues(
                    cueTable,
                    cueNamesByIndex,
                    synthTable,
                    sequenceTable,
                    trackTable,
                    waveforms.Count);

                LinkCuesToWaveforms(cues, waveforms);

                return new CriAcbDocument
                {
                    Name = bankName,
                    Version = version,
                    Cues = cues,
                    Waveforms = waveforms,
                    EmbeddedAwb = embeddedAwb,
                    EmbeddedAwbBytes = null,
                    EmbeddedAwbFileOffset = embeddedAwbFileOffset,
                    EmbeddedAwbFileSize = embeddedAwbFileSize,
                    CompanionAwbPath = companionAwbPath,
                    ExternalAwb = externalAwb,
                    Diagnostics = diagnostics
                };
            }
            finally
            {
                externalAwbStream?.Dispose();
                embeddedAwbStream?.Dispose();
            }
        }

        private static Dictionary<int, string> ReadCueNameMap(CriUtfTable? cueNameTable)
        {
            var cueNamesByIndex = new Dictionary<int, string>();
            if (cueNameTable != null)
            {
                for (int i = 0; i < cueNameTable.Rows.Count; i++)
                {
                    var row = cueNameTable.Rows[i];
                    if (row.TryGetUInt16("CueIndex", out ushort cueIndex) && row.TryGetString("CueName", out string cueName))
                    {
                        cueNamesByIndex[cueIndex] = cueName;
                    }
                }
            }

            return cueNamesByIndex;
        }

        private static void LinkCuesToWaveforms(List<CriAcbCue> cues, List<CriAcbWaveform> waveforms)
        {
            for (int i = 0; i < cues.Count; i++)
            {
                var cue = cues[i];
                for (int w = 0; w < cue.WaveformIndices.Count; w++)
                {
                    int wfIdx = cue.WaveformIndices[w];
                    if (wfIdx >= 0 && wfIdx < waveforms.Count && string.IsNullOrEmpty(waveforms[wfIdx].CueName))
                    {
                        waveforms[wfIdx].CueName = cue.Name;
                        waveforms[wfIdx].CueId = cue.CueId;
                    }
                }
            }
        }

        private static CriUtfTable? TryReadSubTable(
            CriUtfRow headerRow,
            string columnName,
            ExternalResourceLimits limits,
            List<string> diagnostics)
        {
            if (!headerRow.TryGetBytes(columnName, out byte[] blob) || blob.Length == 0)
            {
                return null;
            }

            if (!CriUtfTableReader.IsUtfTable(blob))
            {
                diagnostics.Add($"ACB sub-table '{columnName}' is not a plain '@UTF' table.");
                return null;
            }

            return CriUtfTableReader.Read(blob, limits, currentDepth: 1);
        }

        private static List<CriAcbWaveform> ParseWaveformsFromStreams(
            CriUtfTable? waveformTable,
            CriAwbArchive? embeddedAwb,
            Stream? embeddedAwbStream,
            CriAwbArchive? externalAwb,
            Stream? externalAwbStream,
            List<string> diagnostics,
            CancellationToken cancellationToken)
        {
            var result = new List<CriAcbWaveform>();
            if (waveformTable == null)
            {
                return result;
            }

            var embeddedById = BuildAwbIdMap(embeddedAwb);
            var externalById = BuildAwbIdMap(externalAwb);
            Span<byte> probe = stackalloc byte[32];

            for (int i = 0; i < waveformTable.Rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = waveformTable.Rows[i];

                ushort memoryAwbId = 0xFFFF;
                if (row.TryGetUInt16("MemoryAwbId", out ushort memId))
                {
                    memoryAwbId = memId;
                }
                else if (row.TryGetUInt16("Id", out ushort legacyId))
                {
                    memoryAwbId = legacyId;
                }

                ushort streamAwbId = 0xFFFF;
                if (row.TryGetUInt16("StreamAwbId", out ushort stId))
                {
                    streamAwbId = stId;
                }
                else if (row.TryGetUInt16("Id", out ushort legacyStreamId))
                {
                    streamAwbId = legacyStreamId;
                }

                row.TryGetUInt16("StreamAwbPortNo", out ushort portNo);
                row.TryGetByte("EncodeType", out byte encodeType);
                row.TryGetByte("Streaming", out byte streamingMode);
                row.TryGetByte("LoopFlag", out byte loopFlag);
                row.TryGetByte("NumChannels", out byte numChannels);
                row.TryGetUInt32("SamplingRate", out uint sampleRate);
                row.TryGetUInt32("NumSamples", out uint numSamples);

                string codecName = MapEncodeTypeName(encodeType);
                int channels = numChannels;
                int rate = (int)sampleRate;
                long sampleCount = numSamples;
                bool hasLoop = loopFlag != 0;
                uint? loopStart = null;
                uint? loopEnd = null;
                bool isEncrypted = false;
                bool isDecodable = false;
                string? diag = null;
                var sourceKind = CriAwbSourceKind.None;
                int awbEntryIndex = -1;
                long payloadOffset = 0;
                long payloadSize = 0;

                CriAwbEntry? matchedEntry = null;
                Stream? matchedStream = null;
                ushort matchedSubkey = 0;

                if (streamingMode == 0 && embeddedAwb != null && embeddedAwbStream != null)
                {
                    if (embeddedById.TryGetValue(memoryAwbId, out var entry))
                    {
                        matchedEntry = entry;
                        matchedStream = embeddedAwbStream;
                        matchedSubkey = embeddedAwb.Subkey;
                        sourceKind = CriAwbSourceKind.Embedded;
                    }
                }
                else if (streamingMode != 0 && externalAwb != null && externalAwbStream != null)
                {
                    if (externalById.TryGetValue(streamAwbId, out var entry))
                    {
                        matchedEntry = entry;
                        matchedStream = externalAwbStream;
                        matchedSubkey = externalAwb.Subkey;
                        sourceKind = CriAwbSourceKind.ExternalCompanion;
                    }
                }

                if (matchedEntry != null && matchedStream != null)
                {
                    awbEntryIndex = matchedEntry.Index;
                    payloadOffset = matchedEntry.Offset;
                    payloadSize = matchedEntry.Size;

                    if (matchedSubkey != 0)
                    {
                        isEncrypted = true;
                        diag = $"AWB container declares encryption subkey (0x{matchedSubkey:X4}); content protection is respected.";
                    }

                    using var entrySub = new SubStream(matchedStream, matchedEntry.Offset, matchedEntry.Size, leaveOpen: true);
                    int probeRead = entrySub.Read(probe);
                    ReadOnlySpan<byte> probeSpan = probe.Slice(0, probeRead);
                    entrySub.Seek(0, SeekOrigin.Begin);

                    if (CriAdxDecoder.IsAdxStream(probeSpan) && CriAdxDecoder.TryParseHeader(entrySub, out var adxHeader, out _) && adxHeader != null)
                    {
                        codecName = "ADX";
                        channels = adxHeader.ChannelCount;
                        rate = adxHeader.SampleRate;
                        sampleCount = adxHeader.TotalSamples;
                        if (adxHeader.HasLoop)
                        {
                            hasLoop = true;
                            loopStart = adxHeader.LoopStartSample;
                            loopEnd = adxHeader.LoopEndSample;
                        }

                        if (adxHeader.IsEncrypted)
                        {
                            isEncrypted = true;
                            isDecodable = false;
                            diag = $"CRI ADX stream is encrypted (flags=0x{adxHeader.Flags:X2}); decoding is skipped to respect content protection.";
                        }
                        else if (adxHeader.EncodingType == 3 || adxHeader.EncodingType == 4)
                        {
                            isDecodable = !isEncrypted;
                        }
                        else
                        {
                            diag = $"CRI ADX encoding type {adxHeader.EncodingType} is not supported for PCM decoding.";
                        }
                    }
                    else if (CriHcaInspector.IsHcaStream(probeSpan) && CriHcaInspector.TryInspect(entrySub, matchedSubkey, out var hcaHeader, out _) && hcaHeader != null)
                    {
                        codecName = encodeType == 6 || encodeType == 11 ? "HCA-MX" : "HCA";
                        channels = hcaHeader.Channels;
                        rate = hcaHeader.SampleRate;
                        sampleCount = hcaHeader.SampleCount;
                        if (hcaHeader.HasLoop)
                        {
                            hasLoop = true;
                            loopStart = hcaHeader.LoopStartSample;
                            loopEnd = hcaHeader.LoopEndSample;
                        }

                        isEncrypted = hcaHeader.IsEncrypted;
                        if (isEncrypted)
                        {
                            isDecodable = false;
                            diag = $"CRI HCA stream is encrypted (cipher={hcaHeader.CipherType}, subkey=0x{matchedSubkey:X4}, masked={hcaHeader.HasMaskedHeader}); decoding is skipped without bypassing protection.";
                        }
                        else
                        {
                            entrySub.Seek(0, SeekOrigin.Begin);
                            if (CriHcaDecoder.CanDecode(hcaHeader, entrySub, out string? hcaCanDiag))
                            {
                                isDecodable = true;
                                diag = null;
                            }
                            else
                            {
                                isDecodable = false;
                                diag = hcaCanDiag ?? "CRI HCA header metadata extracted; stream payload cannot be decoded.";
                            }
                        }
                    }
                    else if (matchedEntry.DetectedCodec == CriInnerCodec.Wav)
                    {
                        codecName = "WAV";
                        isDecodable = !isEncrypted;
                    }
                    else
                    {
                        diag ??= $"Codec '{codecName}' payload inspected ({payloadSize} bytes); PCM decoding is not supported for this codec.";
                    }
                }
                else if (streamingMode != 0)
                {
                    diag = "Streaming waveform references an external .awb companion file that was not found alongside the .acb file.";
                    diagnostics.Add($"Waveform {i} (StreamAwbId={streamAwbId}): {diag}");
                }

                result.Add(new CriAcbWaveform
                {
                    WaveformIndex = i,
                    MemoryAwbId = memoryAwbId,
                    StreamAwbId = streamAwbId,
                    StreamAwbPortNo = portNo,
                    EncodeType = encodeType,
                    CodecName = codecName,
                    StreamingMode = streamingMode,
                    Channels = channels,
                    SampleRate = rate,
                    SampleCount = sampleCount,
                    HasLoop = hasLoop,
                    LoopStartSample = loopStart,
                    LoopEndSample = loopEnd,
                    IsEncrypted = isEncrypted,
                    IsDecodable = isDecodable,
                    Diagnostic = diag,
                    AwbSource = sourceKind,
                    AwbEntryIndex = awbEntryIndex,
                    AwbSubkey = matchedSubkey,
                    PayloadOffset = payloadOffset,
                    PayloadSize = payloadSize
                });
            }

            return result;
        }

        private static List<CriAcbCue> ParseCues(
            CriUtfTable? cueTable,
            Dictionary<int, string> cueNamesByIndex,
            CriUtfTable? synthTable,
            CriUtfTable? sequenceTable,
            CriUtfTable? trackTable,
            int waveformCount)
        {
            var result = new List<CriAcbCue>();
            if (cueTable == null)
            {
                return result;
            }

            for (int i = 0; i < cueTable.Rows.Count; i++)
            {
                var row = cueTable.Rows[i];
                uint cueId = row.TryGetUInt32("CueId", out uint parsedCueId) ? parsedCueId : (uint)i;
                row.TryGetByte("ReferenceType", out byte refType);
                row.TryGetUInt16("ReferenceIndex", out ushort refIndex);
                row.TryGetInt32("Length", out int lengthMs);
                row.TryGetString("UserData", out string userData);

                string name = cueNamesByIndex.TryGetValue(i, out string? mappedName) && !string.IsNullOrWhiteSpace(mappedName)
                    ? mappedName
                    : $"Cue_{cueId}";

                var wfIndices = ResolveCueWaveforms(refType, refIndex, synthTable, sequenceTable, trackTable, waveformCount);

                result.Add(new CriAcbCue
                {
                    CueId = cueId,
                    CueIndex = i,
                    Name = name,
                    ReferenceType = refType,
                    ReferenceIndex = refIndex,
                    LengthMs = lengthMs,
                    UserData = string.IsNullOrEmpty(userData) ? null : userData,
                    WaveformIndices = wfIndices
                });
            }

            return result;
        }

        private static List<int> ResolveCueWaveforms(
            byte refType,
            ushort refIndex,
            CriUtfTable? synthTable,
            CriUtfTable? sequenceTable,
            CriUtfTable? trackTable,
            int waveformCount)
        {
            var results = new List<int>();
            var visited = new HashSet<int>();
            var visitedSynths = new Dictionary<int, int>();

            void AddWaveform(int index)
            {
                if (index >= 0 && index < waveformCount && visited.Add(index))
                {
                    results.Add(index);
                }
            }

            void ResolveSynth(int synthIndex, int depth)
            {
                if (depth > 4 || synthTable == null || synthIndex < 0 || synthIndex >= synthTable.Rows.Count)
                {
                    return;
                }

                // A synth reached again at the same or a deeper level (shared child, self-reference or cycle)
                // contributes nothing new; skipping it keeps resolution linear instead of exponential in the
                // fan-out of repeated references. Each synth is expanded at most once per depth level.
                if (visitedSynths.TryGetValue(synthIndex, out int previousDepth) && previousDepth <= depth)
                {
                    return;
                }

                visitedSynths[synthIndex] = depth;

                var row = synthTable.Rows[synthIndex];
                if (row.TryGetBytes("ReferenceItems", out byte[] items) && items.Length >= 4)
                {
                    for (int pos = 0; pos + 4 <= items.Length; pos += 4)
                    {
                        ushort itemType = BinaryPrimitives.ReadUInt16BigEndian(items.AsSpan(pos, 2));
                        ushort itemIndex = BinaryPrimitives.ReadUInt16BigEndian(items.AsSpan(pos + 2, 2));
                        if (itemType == 1)
                        {
                            AddWaveform(itemIndex);
                        }
                        else if (itemType == 2)
                        {
                            ResolveSynth(itemIndex, depth + 1);
                        }
                    }
                }
            }

            if (refType == 1)
            {
                AddWaveform(refIndex);
            }
            else if (refType == 2)
            {
                ResolveSynth(refIndex, 0);
            }
            else if (refType == 3 && sequenceTable != null && refIndex < sequenceTable.Rows.Count)
            {
                var seqRow = sequenceTable.Rows[refIndex];
                if (seqRow.TryGetBytes("TrackIndex", out byte[] trackBytes) && trackBytes.Length >= 2)
                {
                    for (int pos = 0; pos + 2 <= trackBytes.Length; pos += 2)
                    {
                        ushort trackIdx = BinaryPrimitives.ReadUInt16BigEndian(trackBytes.AsSpan(pos, 2));
                        if (trackTable != null && trackIdx < trackTable.Rows.Count)
                        {
                            if (trackTable.Rows[trackIdx].TryGetUInt16("EventIndex", out ushort evtIdx) && evtIdx < waveformCount)
                            {
                                AddWaveform(evtIdx);
                            }
                        }
                        else if (trackIdx < waveformCount)
                        {
                            AddWaveform(trackIdx);
                        }
                    }
                }
            }

            if (results.Count == 0 && refIndex < waveformCount)
            {
                AddWaveform(refIndex);
            }

            return results;
        }

        private static Dictionary<ushort, CriAwbEntry> BuildAwbIdMap(CriAwbArchive? archive)
        {
            var map = new Dictionary<ushort, CriAwbEntry>();
            if (archive == null)
            {
                return map;
            }

            for (int i = 0; i < archive.Entries.Count; i++)
            {
                var entry = archive.Entries[i];
                if (entry.Id <= ushort.MaxValue && !map.ContainsKey((ushort)entry.Id))
                {
                    map[(ushort)entry.Id] = entry;
                }
            }

            return map;
        }

        private static string? FindCompanionAwbPath(
            string acbFilePath,
            string bankName,
            byte[] streamAwbHash,
            byte[] streamAwbHeader,
            long maxFileBytes)
        {
            string? directory = Path.GetDirectoryName(acbFilePath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            string baseName = Path.GetFileNameWithoutExtension(acbFilePath);
            string directCandidate = Path.Combine(directory, baseName + ".awb");
            if (File.Exists(directCandidate))
            {
                return directCandidate;
            }

            string streamCandidate = Path.Combine(directory, baseName + "_streamfiles.awb");
            if (File.Exists(streamCandidate))
            {
                return streamCandidate;
            }

            if (!string.IsNullOrWhiteSpace(bankName))
            {
                string bankCandidate = Path.Combine(directory, bankName + ".awb");
                if (File.Exists(bankCandidate))
                {
                    return bankCandidate;
                }
            }

            if (streamAwbHeader.Length >= 16 || streamAwbHash.Length == 16)
            {
                Span<byte> stackPrefix = stackalloc byte[256];
                byte[]? rentedPrefix = null;
                try
                {
                    Span<byte> prefixBuffer = streamAwbHeader.Length <= stackPrefix.Length
                        ? stackPrefix
                        : (rentedPrefix = ArrayPool<byte>.Shared.Rent(streamAwbHeader.Length));

                    foreach (string candidate in Directory.EnumerateFiles(directory, "*.awb", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var fi = new FileInfo(candidate);
                            if (fi.Length < 16 || fi.Length > maxFileBytes)
                            {
                                continue;
                            }

                            using var fs = new FileStream(candidate, new FileStreamOptions
                            {
                                Mode = FileMode.Open,
                                Access = FileAccess.Read,
                                Share = FileShare.ReadWrite | FileShare.Delete,
                                BufferSize = 65536,
                                Options = FileOptions.SequentialScan
                            });

                            if (streamAwbHeader.Length >= 16 && fi.Length >= streamAwbHeader.Length)
                            {
                                var prefixSlice = prefixBuffer.Slice(0, streamAwbHeader.Length);
                                int read = fs.ReadAtLeast(prefixSlice, prefixSlice.Length, throwOnEndOfStream: false);
                                if (read == prefixSlice.Length && prefixSlice.SequenceEqual(streamAwbHeader))
                                {
                                    return candidate;
                                }
                            }

                            if (streamAwbHash.Length == 16)
                            {
                                if (fs.Position != 0)
                                {
                                    fs.Position = 0;
                                }

                                byte[] md5 = MD5.HashData(fs);
                                if (md5.AsSpan().SequenceEqual(streamAwbHash))
                                {
                                    return candidate;
                                }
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
                finally
                {
                    if (rentedPrefix != null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedPrefix);
                    }
                }
            }

            return null;
        }
    }
}
