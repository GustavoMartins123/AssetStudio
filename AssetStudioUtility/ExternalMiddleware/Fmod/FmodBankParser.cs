#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Fmod
{
    public sealed class FmodBankParseResult
    {
        public bool IsValid { get; init; }
        public bool IsRiffFev { get; init; }
        public uint FormatVersion { get; init; }
        public Guid? BankGuid { get; init; }
        public IReadOnlyList<string> ChunkIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<FmodSubsoundInfo> Subsounds { get; init; } = Array.Empty<FmodSubsoundInfo>();
        public IReadOnlyList<FmodEventInfo> Events { get; init; } = Array.Empty<FmodEventInfo>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public sealed class FmodSubsoundInfo
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int FsbIndex { get; init; }
        public int SubsoundIndex { get; init; }
        public int FsbOffsetInContainer { get; init; }
        public int FsbLength { get; init; }
        public UnityAudioCodec Codec { get; init; }
        public string CodecName { get; init; } = string.Empty;
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public uint SampleCount { get; init; }
        public double DurationSeconds { get; init; }
        public bool HasLoop { get; init; }
        public uint? LoopStartSample { get; init; }
        public uint? LoopEndSample { get; init; }
        public bool IsEncrypted { get; init; }
        public bool IsDecodable { get; init; }
        public long PayloadSizeBytes { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class FmodEventInfo
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public IReadOnlyList<string> LinkedStreamIds { get; init; } = Array.Empty<string>();
    }

    public sealed class FmodDecodeOutput
    {
        public bool Success { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
        public string OutputExtension { get; init; } = string.Empty;
        public string OutputFormat { get; init; } = string.Empty;
        public bool SmplChunkWritten { get; init; }
        public string? Diagnostic { get; init; }
    }

    public static class FmodBankParser
    {
        private const uint Fsb5ChunkChannels = 1u;
        private const uint Fsb5ChunkFrequency = 2u;
        private const uint Fsb5ChunkLoop = 3u;
        private const uint Fsb5ChunkVorbisData = 11u;
        private const uint Fsb5FlagEncrypted = 0x00000001u;

        private static readonly int[] Fsb5Frequencies =
        {
            4000, 8000, 11000, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 96000
        };

        public static bool HasRiffFevSignature(ReadOnlySpan<byte> header)
        {
            return header.Length >= 12
                && header[0] == (byte)'R'
                && header[1] == (byte)'I'
                && header[2] == (byte)'F'
                && header[3] == (byte)'F'
                && header[8] == (byte)'F'
                && header[9] == (byte)'E'
                && header[10] == (byte)'V'
                && header[11] == (byte)' ';
        }

        public static bool HasFsb5Signature(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'F'
                && header[1] == (byte)'S'
                && header[2] == (byte)'B'
                && header[3] == (byte)'5';
        }

        public static FmodBankParseResult Parse(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits = null)
        {
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, "FMOD bank");

            var diagnostics = new List<string>();
            var chunkIds = new List<string>();
            var subsounds = new List<FmodSubsoundInfo>();
            var events = new List<FmodEventInfo>();
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            var seenEventPaths = new HashSet<string>(StringComparer.Ordinal);

            if (HasFsb5Signature(data))
            {
                int fsbIndex = 0;
                ParseFsb5Block(
                    data,
                    containerOffset: 0,
                    ref fsbIndex,
                    subsounds,
                    diagnostics,
                    limits);

                metadata["containerKind"] = "FSB5";
                metadata["subsoundCount"] = subsounds.Count.ToString();
                return new FmodBankParseResult
                {
                    IsValid = subsounds.Count > 0 || diagnostics.Count == 0,
                    IsRiffFev = false,
                    ChunkIds = chunkIds,
                    Subsounds = subsounds,
                    Events = events,
                    Diagnostics = diagnostics,
                    Metadata = metadata
                };
            }

            if (!HasRiffFevSignature(data))
            {
                diagnostics.Add("Input does not start with a RIFF/FEV or FSB5 header.");
                return new FmodBankParseResult
                {
                    IsValid = false,
                    IsRiffFev = false,
                    Diagnostics = diagnostics,
                    Metadata = metadata
                };
            }

            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            int riffEnd = (int)Math.Min((long)data.Length, 8L + riffSize);
            if (riffEnd < 12)
            {
                riffEnd = data.Length;
            }

            uint formatVersion = 0;
            Guid? bankGuid = null;
            int fsbCounter = 0;
            int visitedChunks = 0;

            ParseRiffChunks(
                data,
                startOffset: 12,
                endOffset: riffEnd,
                depth: 0,
                ref formatVersion,
                ref bankGuid,
                ref fsbCounter,
                ref visitedChunks,
                chunkIds,
                subsounds,
                events,
                seenEventPaths,
                diagnostics,
                metadata,
                limits);

            if (events.Count > 0 && subsounds.Count > 0)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    var evt = events[i];
                    var linked = new List<string>();
                    string evtBase = ExtractLeafName(evt.Path);
                    for (int s = 0; s < subsounds.Count; s++)
                    {
                        var sub = subsounds[s];
                        if (!string.IsNullOrEmpty(sub.Name)
                            && (string.Equals(sub.Name, evtBase, StringComparison.OrdinalIgnoreCase)
                                || evtBase.Contains(sub.Name, StringComparison.OrdinalIgnoreCase)
                                || sub.Name.Contains(evtBase, StringComparison.OrdinalIgnoreCase)))
                        {
                            linked.Add(sub.Id);
                        }
                    }

                    if (linked.Count > 0)
                    {
                        events[i] = new FmodEventInfo
                        {
                            Id = evt.Id,
                            Name = evt.Name,
                            Path = evt.Path,
                            LinkedStreamIds = linked
                        };
                    }
                }
            }

            metadata["containerKind"] = "RIFF/FEV";
            metadata["formatVersion"] = formatVersion.ToString();
            metadata["chunkCount"] = chunkIds.Count.ToString();
            metadata["subsoundCount"] = subsounds.Count.ToString();
            metadata["eventCount"] = events.Count.ToString();
            if (bankGuid.HasValue)
            {
                metadata["bankGuid"] = bankGuid.Value.ToString("D");
            }

            return new FmodBankParseResult
            {
                IsValid = true,
                IsRiffFev = true,
                FormatVersion = formatVersion,
                BankGuid = bankGuid,
                ChunkIds = chunkIds,
                Subsounds = subsounds,
                Events = events,
                Diagnostics = diagnostics,
                Metadata = metadata
            };
        }

        public static FmodDecodeOutput DecodeSubsound(byte[] containerData, FmodSubsoundInfo subsound)
        {
            ArgumentNullException.ThrowIfNull(containerData);
            ArgumentNullException.ThrowIfNull(subsound);

            if (subsound.IsEncrypted)
            {
                return new FmodDecodeOutput
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' is encrypted; decryption/protection bypass is not performed."
                };
            }

            if (subsound.FsbOffsetInContainer < 0
                || subsound.FsbLength < 60
                || (long)subsound.FsbOffsetInContainer + subsound.FsbLength > containerData.Length)
            {
                return new FmodDecodeOutput
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' has invalid embedded FSB5 bounds."
                };
            }

            byte[] fsbSlice;
            if (subsound.FsbOffsetInContainer == 0 && subsound.FsbLength == containerData.Length)
            {
                fsbSlice = containerData;
            }
            else
            {
                fsbSlice = new byte[subsound.FsbLength];
                Buffer.BlockCopy(containerData, subsound.FsbOffsetInContainer, fsbSlice, 0, subsound.FsbLength);
            }

            if (subsound.Codec == UnityAudioCodec.Vorbis)
            {
                byte[]? oggBytes = UnityAudioDecoder.ConvertToOgg(fsbSlice, subsound.SubsoundIndex);
                if (oggBytes == null || oggBytes.Length == 0)
                {
                    return new FmodDecodeOutput
                    {
                        Success = false,
                        Diagnostic = $"FMOD Vorbis subsound '{subsound.Name}' could not be reconstructed to Ogg Vorbis (missing/unknown setup codebook or malformed packets)."
                    };
                }

                return new FmodDecodeOutput
                {
                    Success = true,
                    Data = oggBytes,
                    OutputExtension = ".ogg",
                    OutputFormat = "OGG",
                    SmplChunkWritten = false,
                    Diagnostic = subsound.HasLoop
                        ? "FSB5 Vorbis reconstructed to Ogg Vorbis with LOOPSTART/LOOPEND Vorbis comments."
                        : null
                };
            }

            if (!IsWavDecodableCodec(subsound.Codec))
            {
                return new FmodDecodeOutput
                {
                    Success = false,
                    Diagnostic = $"FMOD codec '{subsound.CodecName}' is not decodable by the managed decoder."
                };
            }

            byte[]? wavBytes = UnityAudioDecoder.ConvertToWav(fsbSlice, subsound.SubsoundIndex);
            if (wavBytes == null || wavBytes.Length == 0)
            {
                return new FmodDecodeOutput
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' ({subsound.CodecName}) failed to decode to WAV."
                };
            }

            bool smplWritten = false;
            if (subsound.HasLoop && subsound.LoopStartSample.HasValue && subsound.LoopEndSample.HasValue)
            {
                wavBytes = AudioMetadataExporter.InjectWavSmplChunk(
                    wavBytes,
                    subsound.LoopStartSample.Value,
                    subsound.LoopEndSample.Value,
                    subsound.SampleRate > 0 ? subsound.SampleRate : 44100);
                smplWritten = true;
            }

            return new FmodDecodeOutput
            {
                Success = true,
                Data = wavBytes,
                OutputExtension = ".wav",
                OutputFormat = "WAV",
                SmplChunkWritten = smplWritten
            };
        }

        private static void ParseRiffChunks(
            ReadOnlySpan<byte> data,
            int startOffset,
            int endOffset,
            int depth,
            ref uint formatVersion,
            ref Guid? bankGuid,
            ref int fsbCounter,
            ref int visitedChunks,
            List<string> chunkIds,
            List<FmodSubsoundInfo> subsounds,
            List<FmodEventInfo> events,
            HashSet<string> seenEventPaths,
            List<string> diagnostics,
            Dictionary<string, string> metadata,
            ExternalResourceLimits limits)
        {
            limits.EnsureWithinNestingLimit(depth, "FMOD RIFF/LIST");

            int pos = startOffset;
            while (pos + 8 <= endOffset)
            {
                visitedChunks++;
                limits.EnsureWithinEntryLimit(visitedChunks, "FMOD RIFF chunks");

                string fourCc = Encoding.ASCII.GetString(data.Slice(pos, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
                int payloadStart = pos + 8;
                if (chunkSize > (uint)(endOffset - payloadStart))
                {
                    diagnostics.Add($"Truncated RIFF chunk '{fourCc}' at offset {pos} (declared {chunkSize} bytes).");
                    break;
                }

                int payloadLen = (int)chunkSize;
                chunkIds.Add(fourCc);
                var payload = data.Slice(payloadStart, payloadLen);

                if (fourCc == "LIST")
                {
                    if (payloadLen >= 4)
                    {
                        string listType = Encoding.ASCII.GetString(payload.Slice(0, 4));
                        chunkIds.Add($"LIST:{listType}");
                        ParseRiffChunks(
                            data,
                            payloadStart + 4,
                            payloadStart + payloadLen,
                            depth + 1,
                            ref formatVersion,
                            ref bankGuid,
                            ref fsbCounter,
                            ref visitedChunks,
                            chunkIds,
                            subsounds,
                            events,
                            seenEventPaths,
                            diagnostics,
                            metadata,
                            limits);
                    }
                }
                else if (fourCc == "FMT ")
                {
                    if (payloadLen >= 4)
                    {
                        formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                    }
                    if (payloadLen >= 8)
                    {
                        uint compatVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        metadata["compatVersion"] = compatVersion.ToString();
                    }
                }
                else if (fourCc == "GUID" || fourCc == "META")
                {
                    if (payloadLen >= 16 && !bankGuid.HasValue)
                    {
                        bankGuid = new Guid(payload.Slice(0, 16));
                    }
                    if (fourCc == "META")
                    {
                        metadata["hasMetaChunk"] = "true";
                        metadata["metaChunkSize"] = payloadLen.ToString();
                    }
                }
                else if (fourCc == "STR " || fourCc == "STBL" || fourCc == "STRT")
                {
                    ExtractStringsAndEvents(payload, events, seenEventPaths, limits);
                }
                else if (fourCc == "SND " || fourCc == "SNDA" || fourCc == "SNDH")
                {
                    ExtractFsb5FromSoundChunk(
                        data,
                        payloadStart,
                        payloadLen,
                        ref fsbCounter,
                        subsounds,
                        diagnostics,
                        limits);
                }

                long nextPos = (long)payloadStart + payloadLen + (payloadLen & 1);
                if (nextPos > endOffset || nextPos <= pos)
                {
                    break;
                }
                pos = (int)nextPos;
            }
        }

        private static void ExtractStringsAndEvents(
            ReadOnlySpan<byte> payload,
            List<FmodEventInfo> events,
            HashSet<string> seenEventPaths,
            ExternalResourceLimits limits)
        {
            int start = 0;
            while (start < payload.Length)
            {
                while (start < payload.Length && (payload[start] < 0x20 || payload[start] > 0x7E))
                {
                    start++;
                }

                if (start >= payload.Length)
                {
                    break;
                }

                int end = start;
                while (end < payload.Length && payload[end] >= 0x20 && payload[end] <= 0x7E)
                {
                    end++;
                }

                int len = end - start;
                if (len >= 4)
                {
                    string text = Encoding.ASCII.GetString(payload.Slice(start, len));
                    if (IsEventLikeString(text) && seenEventPaths.Add(text))
                    {
                        limits.EnsureWithinEntryLimit(events.Count + 1, "FMOD events");
                        events.Add(new FmodEventInfo
                        {
                            Id = $"fmod-event-{events.Count}",
                            Name = ExtractLeafName(text),
                            Path = text
                        });
                    }
                }

                start = end + 1;
            }
        }

        private static bool IsEventLikeString(string text)
        {
            return text.StartsWith("event:/", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("snapshot:/", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("bus:/", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("vca:/", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("bank:/", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractLeafName(string path)
        {
            int idx = path.LastIndexOf('/');
            return idx >= 0 && idx + 1 < path.Length ? path[(idx + 1)..] : path;
        }

        private static void ExtractFsb5FromSoundChunk(
            ReadOnlySpan<byte> fullData,
            int chunkPayloadStart,
            int chunkPayloadLen,
            ref int fsbCounter,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits)
        {
            if (chunkPayloadLen < 60)
            {
                return;
            }

            int chunkEnd = chunkPayloadStart + chunkPayloadLen;
            int searchPos = chunkPayloadStart;
            bool foundAnyFsb = false;

            while (searchPos + 60 <= chunkEnd)
            {
                int fsbPos = FindNextFsb5(fullData, searchPos, chunkEnd);
                if (fsbPos < 0)
                {
                    break;
                }

                foundAnyFsb = true;
                int consumed = ParseFsb5Block(
                    fullData.Slice(fsbPos, chunkEnd - fsbPos),
                    fsbPos,
                    ref fsbCounter,
                    subsounds,
                    diagnostics,
                    limits);

                if (consumed <= 0)
                {
                    break;
                }

                searchPos = fsbPos + consumed;
            }

            if (!foundAnyFsb)
            {
                limits.EnsureWithinEntryLimit(subsounds.Count + 1, "FMOD subsounds");
                int idx = fsbCounter++;
                subsounds.Add(new FmodSubsoundInfo
                {
                    Id = $"fmod-snd-opaque-{idx}",
                    Name = $"encrypted_sound_chunk_{idx}",
                    FsbIndex = idx,
                    SubsoundIndex = 0,
                    FsbOffsetInContainer = chunkPayloadStart,
                    FsbLength = chunkPayloadLen,
                    Codec = UnityAudioCodec.None,
                    CodecName = "Encrypted/Opaque",
                    IsEncrypted = true,
                    IsDecodable = false,
                    PayloadSizeBytes = chunkPayloadLen,
                    Diagnostic = "SND chunk does not contain an unencrypted FSB5 header; encryption is not bypassed."
                });
                diagnostics.Add("Encountered SND chunk without plaintext FSB5 header (likely encrypted bank).");
            }
        }

        private static int FindNextFsb5(ReadOnlySpan<byte> data, int start, int end)
        {
            for (int i = start; i + 4 <= end; i++)
            {
                if (data[i] == (byte)'F'
                    && data[i + 1] == (byte)'S'
                    && data[i + 2] == (byte)'B'
                    && data[i + 3] == (byte)'5')
                {
                    return i;
                }
            }
            return -1;
        }

        private readonly record struct ParsedSampleHeader(
            int Channels,
            int SampleRate,
            uint SampleCount,
            uint DataOffset,
            bool HasLoop,
            uint LoopStart,
            uint LoopEnd,
            bool HasVorbisSetup);

        private static int ParseFsb5Block(
            ReadOnlySpan<byte> fsbSpan,
            int containerOffset,
            ref int fsbCounter,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits)
        {
            if (fsbSpan.Length < 60 || !HasFsb5Signature(fsbSpan))
            {
                return 0;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(8, 4));
            uint sampleHeadersSize = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(12, 4));
            uint nameTableSize = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(16, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(20, 4));
            var codec = (UnityAudioCodec)BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(24, 4));

            uint headerSize = version == 0 ? 64u : 60u;
            if (fsbSpan.Length < headerSize)
            {
                diagnostics.Add($"Truncated FSB5 header at offset {containerOffset}.");
                return 0;
            }

            uint zeroOrFlagsA = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(28, 4));
            uint flagsB = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(32, 4));
            bool isEncrypted = ((zeroOrFlagsA & Fsb5FlagEncrypted) != 0) || ((flagsB & Fsb5FlagEncrypted) != 0);

            int currentFsbIndex = fsbCounter++;
            long totalDeclaredLength = (long)headerSize + sampleHeadersSize + nameTableSize + dataSize;
            int actualFsbLength = (int)Math.Min(fsbSpan.Length, totalDeclaredLength);

            if (numSamples == 0)
            {
                diagnostics.Add($"FSB5 block #{currentFsbIndex} declares 0 subsounds.");
                return actualFsbLength;
            }

            long sampleHeadersEnd = (long)headerSize + sampleHeadersSize;
            long nameTableStart = sampleHeadersEnd;
            long audioDataStart = nameTableStart + nameTableSize;
            if (sampleHeadersEnd > fsbSpan.Length || audioDataStart > fsbSpan.Length)
            {
                limits.EnsureWithinEntryLimit(subsounds.Count + (long)numSamples, "FSB5 subsounds");
                diagnostics.Add($"FSB5 block #{currentFsbIndex} header/table sizes exceed available buffer.");
                return actualFsbLength;
            }

            // Every sample header occupies at least 8 bytes, so a count larger than the header section can
            // hold is physically impossible; clamp before allocating per-sample tables.
            uint maxRepresentableSamples = sampleHeadersSize / 8u;
            if (numSamples > maxRepresentableSamples)
            {
                diagnostics.Add($"FSB5 block #{currentFsbIndex} declares {numSamples} subsounds but its {sampleHeadersSize}-byte sample header section can hold at most {maxRepresentableSamples}.");
                numSamples = maxRepresentableSamples;
                if (numSamples == 0)
                {
                    return actualFsbLength;
                }
            }

            limits.EnsureWithinEntryLimit(subsounds.Count + (long)numSamples, "FSB5 subsounds");

            string[] names = ParseFsb5NameTable(fsbSpan.Slice((int)nameTableStart, (int)nameTableSize), (int)numSamples);

            // Zero-copy span-based sample header parsing
            var parsedHeaders = new List<ParsedSampleHeader>((int)numSamples);
            int pos = (int)headerSize;
            int headersEnd = (int)sampleHeadersEnd;
            for (int i = 0; i < numSamples; i++)
            {
                if (pos + 8 > headersEnd)
                {
                    diagnostics.Add($"FSB5 block #{currentFsbIndex} truncated at sample header {i}.");
                    break;
                }

                ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(fsbSpan.Slice(pos, 8));
                pos += 8;

                bool hasAnyChunks = (raw & 1UL) == 1UL;
                uint freqId = (uint)((raw >> 1) & 0xFUL);
                int chBits = (int)((raw >> 5) & 0x3UL);
                int channels = chBits switch
                {
                    0 => 1,
                    1 => 2,
                    2 => 6,
                    3 => 8,
                    _ => 1
                };
                int sampleRate = freqId < (uint)Fsb5Frequencies.Length ? Fsb5Frequencies[freqId] : (int)freqId;
                uint dataOffset = (uint)(((raw >> 7) & 0x7FFFFFFUL) * 32UL);
                uint sampleCount = (uint)((raw >> 34) & 0x3FFFFFFFUL);

                bool hasLoop = false;
                uint loopStart = 0;
                uint loopEnd = 0;
                bool hasVorbisSetup = false;

                if (hasAnyChunks)
                {
                    bool moreChunks = true;
                    while (moreChunks)
                    {
                        if (pos + 4 > headersEnd)
                        {
                            diagnostics.Add($"FSB5 block #{currentFsbIndex} truncated in chunk header for sample {i}.");
                            break;
                        }

                        uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(fsbSpan.Slice(pos, 4));
                        pos += 4;
                        moreChunks = (rawChunk & 1u) == 1u;
                        uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                        uint chunkType = (rawChunk >> 25) & 0x7Fu;
                        if (chunkSize > (uint)(headersEnd - pos))
                        {
                            diagnostics.Add($"FSB5 block #{currentFsbIndex} chunk {chunkType} exceeds sample headers section.");
                            break;
                        }

                        var chunkSpan = fsbSpan.Slice(pos, (int)chunkSize);
                        pos += (int)chunkSize;

                        if (chunkType == Fsb5ChunkChannels && chunkSpan.Length >= 1)
                        {
                            channels = chunkSpan[0];
                        }
                        else if (chunkType == Fsb5ChunkFrequency && chunkSpan.Length >= 4)
                        {
                            sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(0, 4));
                        }
                        else if (chunkType == Fsb5ChunkLoop && chunkSpan.Length >= 8)
                        {
                            hasLoop = true;
                            loopStart = BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(0, 4));
                            loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(4, 4));
                        }
                        else if (chunkType == Fsb5ChunkVorbisData && chunkSpan.Length >= 4)
                        {
                            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(0, 4));
                            hasVorbisSetup = Fsb5VorbisCodebookTable.TryGetSetupHeader(crc, out _);
                        }
                    }
                }

                parsedHeaders.Add(new ParsedSampleHeader(
                    channels,
                    sampleRate,
                    sampleCount,
                    dataOffset,
                    hasLoop,
                    loopStart,
                    loopEnd,
                    hasVorbisSetup));
            }

            long audioDataEnd = Math.Min(fsbSpan.Length, audioDataStart + dataSize);
            for (int i = 0; i < parsedHeaders.Count; i++)
            {
                var entry = parsedHeaders[i];
                long sampleStart = audioDataStart + entry.DataOffset;
                long nextSampleStart = (i + 1 < parsedHeaders.Count)
                    ? audioDataStart + parsedHeaders[i + 1].DataOffset
                    : audioDataEnd;

                long payloadSize = nextSampleStart > sampleStart && sampleStart <= audioDataEnd
                    ? Math.Min(nextSampleStart, audioDataEnd) - sampleStart
                    : 0L;

                double duration = entry.SampleRate > 0
                    ? (double)entry.SampleCount / entry.SampleRate
                    : 0.0;

                limits.EnsureWithinDurationLimit(duration, $"FSB5 subsound {i}");

                bool decodable = !isEncrypted
                    && (IsWavDecodableCodec(codec)
                        || (codec == UnityAudioCodec.Vorbis && entry.HasVorbisSetup));

                string? subDiag = null;
                if (isEncrypted)
                {
                    subDiag = "FSB5 stream is flagged as encrypted; protection bypass is not performed.";
                }
                else if (!decodable)
                {
                    subDiag = codec == UnityAudioCodec.Vorbis
                        ? "FSB5 Vorbis stream has no matching setup codebook in table; metadata extracted only."
                        : $"FSB5 codec '{FormatCodecName(codec)}' is not decodable without external decoders.";
                }

                string sampleName = !string.IsNullOrEmpty(names[i])
                    ? names[i]
                    : $"fsb{currentFsbIndex}_subsound_{i}";

                subsounds.Add(new FmodSubsoundInfo
                {
                    Id = $"fsb-{currentFsbIndex}-sub-{i}",
                    Name = sampleName,
                    FsbIndex = currentFsbIndex,
                    SubsoundIndex = i,
                    FsbOffsetInContainer = containerOffset,
                    FsbLength = actualFsbLength,
                    Codec = codec,
                    CodecName = FormatCodecName(codec),
                    Channels = entry.Channels,
                    SampleRate = entry.SampleRate,
                    SampleCount = entry.SampleCount,
                    DurationSeconds = Math.Round(duration, 6),
                    HasLoop = entry.HasLoop,
                    LoopStartSample = entry.HasLoop ? entry.LoopStart : null,
                    LoopEndSample = entry.HasLoop ? entry.LoopEnd : null,
                    IsEncrypted = isEncrypted,
                    IsDecodable = decodable,
                    PayloadSizeBytes = payloadSize,
                    Diagnostic = subDiag
                });
            }

            return actualFsbLength;
        }

        private static string[] ParseFsb5NameTable(ReadOnlySpan<byte> nameTable, int numSamples)
        {
            var result = new string[numSamples];
            if (nameTable.Length < (long)numSamples * 4)
            {
                return result;
            }

            for (int i = 0; i < numSamples; i++)
            {
                uint relOffset = BinaryPrimitives.ReadUInt32LittleEndian(nameTable.Slice(i * 4, 4));
                if (relOffset >= (uint)nameTable.Length)
                {
                    result[i] = string.Empty;
                    continue;
                }

                int start = (int)relOffset;
                int end = start;
                while (end < nameTable.Length && nameTable[end] != 0)
                {
                    end++;
                }

                result[i] = end > start
                    ? Encoding.UTF8.GetString(nameTable.Slice(start, end - start))
                    : string.Empty;
            }

            return result;
        }

        internal static bool IsWavDecodableCodec(UnityAudioCodec codec)
        {
            return codec == UnityAudioCodec.Pcm8
                || codec == UnityAudioCodec.Pcm16
                || codec == UnityAudioCodec.Pcm24
                || codec == UnityAudioCodec.Pcm32
                || codec == UnityAudioCodec.PcmFloat
                || codec == UnityAudioCodec.ImaAdpcm
                || codec == UnityAudioCodec.Fadpcm
                || codec == UnityAudioCodec.Gcadpcm;
        }

        internal static string FormatCodecName(UnityAudioCodec codec)
        {
            return codec switch
            {
                UnityAudioCodec.Pcm8 => "PCM8",
                UnityAudioCodec.Pcm16 => "PCM16",
                UnityAudioCodec.Pcm24 => "PCM24",
                UnityAudioCodec.Pcm32 => "PCM32",
                UnityAudioCodec.PcmFloat => "PCMFLOAT",
                UnityAudioCodec.Gcadpcm => "GCADPCM",
                UnityAudioCodec.ImaAdpcm => "IMAADPCM",
                UnityAudioCodec.Vag => "VAG",
                UnityAudioCodec.Hevag => "HEVAG",
                UnityAudioCodec.Xma => "XMA",
                UnityAudioCodec.Mpeg => "MPEG",
                UnityAudioCodec.Celt => "CELT",
                UnityAudioCodec.At9 => "AT9",
                UnityAudioCodec.Xwma => "XWMA",
                UnityAudioCodec.Vorbis => "VORBIS",
                UnityAudioCodec.Fadpcm => "FADPCM",
                UnityAudioCodec.Opus => "OPUS",
                _ => $"Unknown({(uint)codec})"
            };
        }
    }
}
