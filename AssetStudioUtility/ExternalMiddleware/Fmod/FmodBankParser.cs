#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Fmod
{
    public sealed class FmodBankParseResult
    {
        public bool IsValid { get; init; }
        public bool IsRiffFev { get; init; }
        public uint FormatVersion { get; init; }
        public Guid? BankGuid { get; init; }
        public string? BankPath { get; init; }
        public IReadOnlyList<string> ChunkIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<FmodSubsoundInfo> Subsounds { get; init; } = Array.Empty<FmodSubsoundInfo>();
        public IReadOnlyList<FmodEventInfo> Events { get; init; } = Array.Empty<FmodEventInfo>();
        public IReadOnlyList<string> CompanionPaths { get; init; } = Array.Empty<string>();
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
        public long FsbOffsetInContainerLong { get; init; }
        public long FsbLengthLong { get; init; }
        public long SampleDataOffsetInContainer { get; init; } = -1;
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
        public bool WasDecryptedWithKey { get; init; }
        public FmodFsbCipherMode DecryptedCipherMode { get; init; } = FmodFsbCipherMode.Auto;
        public string? DecryptedKeyProfileName { get; init; }
        public long PayloadSizeBytes { get; init; }
        public uint? VorbisSetupCrc { get; init; }
        public byte[]? DspCoeffChunkData { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class FmodEventInfo
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public Guid? EventGuid { get; init; }
        public string? Source { get; init; }
        public IReadOnlyList<string> LinkedStreamIds { get; init; } = Array.Empty<string>();
    }

    public sealed class FmodCompanionEntry
    {
        public Guid? Guid { get; init; }
        public string Path { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty;
    }

    public sealed class FmodDecodeOutput
    {
        public bool Success { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
        public string OutputExtension { get; init; } = string.Empty;
        public string OutputFormat { get; init; } = string.Empty;
        public bool SmplChunkWritten { get; init; }
        public bool IsTruncated { get; init; }
        public double DurationSeconds { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class FmodStreamDecodeResult
    {
        public bool Success { get; init; }
        public string OutputExtension { get; init; } = string.Empty;
        public string OutputFormat { get; init; } = string.Empty;
        public long BytesWritten { get; init; }
        public long DecodedSamplesPerChannel { get; init; }
        public bool SmplChunkWritten { get; init; }
        public bool IsTruncated { get; init; }
        public double DurationSeconds { get; init; }
        public string? Diagnostic { get; init; }
    }

    public static class FmodBankParser
    {
        private const uint Fsb5ChunkChannels = 1u;
        private const uint Fsb5ChunkFrequency = 2u;
        private const uint Fsb5ChunkLoop = 3u;
        private const uint Fsb5ChunkDspCoeff = 7u;
        private const uint Fsb5ChunkVorbisData = 11u;
        private const uint Fsb5FlagEncrypted = 0x00000001u;
        private const int StreamBufferSize = 64 * 1024;

        private static readonly int[] Fsb5Frequencies =
        {
            4000, 8000, 11000, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 96000
        };

        private static class AdpcmTables
        {
            internal static readonly int[] ImaStepTable = new int[89]
            {
                7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
                19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
                50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
                130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
                337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
                876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
                2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
                5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
                15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
            };

            internal static readonly int[] ImaIndexTable = new int[16]
            {
                -1, -1, -1, -1, 2, 4, 6, 8,
                -1, -1, -1, -1, 2, 4, 6, 8
            };

            internal static readonly short[,] FadpcmCoefs = new short[8, 2]
            {
                { 0, 0 },
                { 60, 0 },
                { 122, 60 },
                { 115, 52 },
                { 98, 55 },
                { 0, 0 },
                { 0, 0 },
                { 0, 0 }
            };
        }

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

        public static FmodBankParseResult ParseFile(
            string filePath,
            ExternalResourceLimits? limits = null,
            IReadOnlyList<string>? explicitCompanionPaths = null,
            CancellationToken cancellationToken = default)
        {
            return ParseFile(filePath, limits, explicitCompanionPaths, keyProfiles: null, cancellationToken);
        }

        public static FmodBankParseResult ParseFile(
            string filePath,
            ExternalResourceLimits? limits,
            IReadOnlyList<string>? explicitCompanionPaths,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path cannot be null or empty.", nameof(filePath));
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamBufferSize);
            return Parse(fs, limits, filePath, explicitCompanionPaths, keyProfiles, cancellationToken);
        }

        public static FmodBankParseResult Parse(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            string? fileName = null,
            CancellationToken cancellationToken = default)
        {
            if (keyProfiles == null || !keyProfiles.HasAnyKeys)
            {
                return Parse(data, limits);
            }

            using var ms = new MemoryStream(data.ToArray(), writable: false);
            return Parse(ms, limits, bankFilePath: fileName, explicitCompanionPaths: null, keyProfiles: keyProfiles, cancellationToken: cancellationToken);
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
            var seenEventPaths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (HasFsb5Signature(data))
            {
                int fsbIndex = 0;
                ParseFsb5BlockFromSpan(
                    data,
                    containerOffset: 0,
                    ref fsbIndex,
                    subsounds,
                    diagnostics,
                    limits);

                metadata["containerKind"] = "FSB5";
                metadata["subsoundCount"] = subsounds.Count.ToString(CultureInfo.InvariantCulture);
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

            ParseRiffChunksFromSpan(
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

            string? bankPath = ResolveBankPathFromEvents(bankGuid, events);
            LinkEventsToSubsounds(events, subsounds);
            PopulateRiffMetadata(metadata, formatVersion, bankGuid, bankPath, chunkIds.Count, subsounds.Count, events.Count, companionCount: 0);

            return new FmodBankParseResult
            {
                IsValid = true,
                IsRiffFev = true,
                FormatVersion = formatVersion,
                BankGuid = bankGuid,
                BankPath = bankPath,
                ChunkIds = chunkIds,
                Subsounds = subsounds,
                Events = events,
                Diagnostics = diagnostics,
                Metadata = metadata
            };
        }

        /// <summary>
        /// Streams a RIFF/FEV (.bank) or FSB5 container directly from a seekable <see cref="Stream"/>
        /// without reading embedded audio payloads into memory. Optionally resolves companion
        /// <c>*.strings.bank</c> and <c>GUIDs.txt</c> files in the bank's directory.
        /// </summary>
        public static FmodBankParseResult Parse(
            Stream stream,
            ExternalResourceLimits? limits = null,
            string? bankFilePath = null,
            IReadOnlyList<string>? explicitCompanionPaths = null,
            CancellationToken cancellationToken = default)
        {
            return Parse(stream, limits, bankFilePath, explicitCompanionPaths, keyProfiles: null, cancellationToken);
        }

        public static FmodBankParseResult Parse(
            Stream stream,
            ExternalResourceLimits? limits,
            string? bankFilePath,
            IReadOnlyList<string>? explicitCompanionPaths,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("FMOD bank streaming parser requires a readable and seekable stream.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            long streamLength = stream.Length;
            limits.EnsureWithinSizeLimit(streamLength, "FMOD bank");

            var candidateKeys = keyProfiles?.ResolveFmodFsbKeys(bankFilePath);
            var diagnostics = new List<string>();
            var chunkIds = new List<string>();
            var subsounds = new List<FmodSubsoundInfo>();
            var events = new List<FmodEventInfo>();
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            var seenEventPaths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            stream.Position = 0;
            Span<byte> header = stackalloc byte[64];
            int headerRead = ReadExactOrEof(stream, header.Slice(0, (int)Math.Min(64L, streamLength)));
            ReadOnlySpan<byte> headerSlice = header.Slice(0, headerRead);

            if (HasFsb5Signature(headerSlice))
            {
                int fsbIndex = 0;
                ParseFsb5BlockFromStream(
                    stream,
                    fsbOffset: 0L,
                    maxEndOffset: streamLength,
                    containerFsbOffset: 0L,
                    ref fsbIndex,
                    subsounds,
                    diagnostics,
                    limits,
                    wasDecryptedWithKey: false,
                    decryptedCipherMode: FmodFsbCipherMode.Auto,
                    decryptedKeyProfileName: null,
                    cancellationToken);

                var companionPaths = new List<string>();
                MergeCompanionMetadata(
                    bankFilePath,
                    explicitCompanionPaths,
                    bankGuid: null,
                    events,
                    seenEventPaths,
                    companionPaths,
                    diagnostics,
                    limits,
                    cancellationToken);
                LinkEventsToSubsounds(events, subsounds);

                metadata["containerKind"] = "FSB5";
                metadata["subsoundCount"] = subsounds.Count.ToString(CultureInfo.InvariantCulture);
                if (events.Count > 0)
                {
                    metadata["eventCount"] = events.Count.ToString(CultureInfo.InvariantCulture);
                }
                if (companionPaths.Count > 0)
                {
                    metadata["companionCount"] = companionPaths.Count.ToString(CultureInfo.InvariantCulture);
                }

                return new FmodBankParseResult
                {
                    IsValid = subsounds.Count > 0 || diagnostics.Count == 0,
                    IsRiffFev = false,
                    ChunkIds = chunkIds,
                    Subsounds = subsounds,
                    Events = events,
                    CompanionPaths = companionPaths,
                    Diagnostics = diagnostics,
                    Metadata = metadata
                };
            }

            if (!HasRiffFevSignature(headerSlice))
            {
                if (candidateKeys != null && candidateKeys.Count > 0 && headerRead >= 60)
                {
                    if (FmodFsb5Cipher.TryMatchKey(
                        headerSlice,
                        streamLength,
                        candidateKeys,
                        out var matchedProfile,
                        out byte[]? matchedKeyBytes,
                        out var resolvedMode,
                        out _))
                    {
                        using var decStream = new FmodXorDecryptingStream(stream, 0L, streamLength, matchedKeyBytes!, resolvedMode);
                        int fsbIndex = 0;
                        ParseFsb5BlockFromStream(
                            decStream,
                            fsbOffset: 0L,
                            maxEndOffset: streamLength,
                            containerFsbOffset: 0L,
                            ref fsbIndex,
                            subsounds,
                            diagnostics,
                            limits,
                            wasDecryptedWithKey: true,
                            decryptedCipherMode: resolvedMode,
                            decryptedKeyProfileName: matchedProfile?.Name,
                            cancellationToken);

                        if (subsounds.Count > 0)
                        {
                            var companionPaths = new List<string>();
                            MergeCompanionMetadata(
                                bankFilePath,
                                explicitCompanionPaths,
                                bankGuid: null,
                                events,
                                seenEventPaths,
                                companionPaths,
                                diagnostics,
                                limits,
                                cancellationToken);
                            LinkEventsToSubsounds(events, subsounds);

                            metadata["containerKind"] = "FSB5";
                            metadata["subsoundCount"] = subsounds.Count.ToString(CultureInfo.InvariantCulture);
                            metadata["fsbDecrypted"] = "true";
                            metadata["fsbCipherMode"] = resolvedMode.ToString();
                            if (!string.IsNullOrEmpty(matchedProfile?.Name))
                            {
                                metadata["fsbKeyProfile"] = matchedProfile.Name;
                            }

                            return new FmodBankParseResult
                            {
                                IsValid = true,
                                IsRiffFev = false,
                                ChunkIds = chunkIds,
                                Subsounds = subsounds,
                                Events = events,
                                CompanionPaths = companionPaths,
                                Diagnostics = diagnostics,
                                Metadata = metadata
                            };
                        }
                    }

                    diagnostics.Add("FMOD FSB5 decryption failed: supplied key did not produce a valid FSB5 header.");
                    return new FmodBankParseResult
                    {
                        IsValid = false,
                        IsRiffFev = false,
                        Diagnostics = diagnostics,
                        Metadata = metadata
                    };
                }

                diagnostics.Add("Input does not start with a RIFF/FEV or FSB5 header.");
                return new FmodBankParseResult
                {
                    IsValid = false,
                    IsRiffFev = false,
                    Diagnostics = diagnostics,
                    Metadata = metadata
                };
            }

            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(headerSlice.Slice(4, 4));
            long riffEnd = Math.Min(streamLength, 8L + riffSize);
            if (riffEnd < 12)
            {
                riffEnd = streamLength;
            }

            uint formatVersion = 0;
            Guid? bankGuid = null;
            int fsbCounter = 0;
            int visitedChunks = 0;

            ParseRiffChunksFromStream(
                stream,
                startOffset: 12L,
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
                limits,
                candidateKeys,
                cancellationToken);

            var companions = new List<string>();
            MergeCompanionMetadata(
                bankFilePath,
                explicitCompanionPaths,
                bankGuid,
                events,
                seenEventPaths,
                companions,
                diagnostics,
                limits,
                cancellationToken);

            string? bankPath = ResolveBankPathFromEvents(bankGuid, events);
            LinkEventsToSubsounds(events, subsounds);
            PopulateRiffMetadata(metadata, formatVersion, bankGuid, bankPath, chunkIds.Count, subsounds.Count, events.Count, companions.Count);

            return new FmodBankParseResult
            {
                IsValid = true,
                IsRiffFev = true,
                FormatVersion = formatVersion,
                BankGuid = bankGuid,
                BankPath = bankPath,
                ChunkIds = chunkIds,
                Subsounds = subsounds,
                Events = events,
                CompanionPaths = companions,
                Diagnostics = diagnostics,
                Metadata = metadata
            };
        }

        public static IReadOnlyList<FmodCompanionEntry> ParseGuidsTxt(
            string filePath,
            ExternalResourceLimits? limits = null)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return Array.Empty<FmodCompanionEntry>();
            }

            using var reader = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return ParseGuidsTxt(reader, Path.GetFileName(filePath), limits);
        }

        public static IReadOnlyList<FmodCompanionEntry> ParseGuidsTxt(
            TextReader reader,
            string sourceName = "GUIDs.txt",
            ExternalResourceLimits? limits = null)
        {
            ArgumentNullException.ThrowIfNull(reader);
            limits ??= ExternalResourceLimits.Default;

            var entries = new List<FmodCompanionEntry>();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                ReadOnlySpan<char> trimmed = line.AsSpan().Trim();
                if (trimmed.IsEmpty || trimmed[0] == '#' || trimmed[0] == ';')
                {
                    continue;
                }

                int split = -1;
                for (int i = 0; i < trimmed.Length; i++)
                {
                    if (char.IsWhiteSpace(trimmed[i]))
                    {
                        split = i;
                        break;
                    }
                }

                if (split <= 0 || split + 1 >= trimmed.Length)
                {
                    continue;
                }

                ReadOnlySpan<char> guidSpan = trimmed.Slice(0, split);
                ReadOnlySpan<char> pathSpan = trimmed.Slice(split + 1).Trim();
                if (pathSpan.IsEmpty)
                {
                    continue;
                }

                Guid? parsedGuid = Guid.TryParse(guidSpan, out Guid g) ? g : null;
                string path = pathSpan.ToString();
                if (IsEventLikeString(path) || parsedGuid.HasValue)
                {
                    limits.EnsureWithinEntryLimit(entries.Count + 1, "FMOD GUIDs.txt entries");
                    entries.Add(new FmodCompanionEntry
                    {
                        Guid = parsedGuid,
                        Path = path,
                        Source = sourceName
                    });
                }
            }

            return entries;
        }

        public static IReadOnlyList<FmodCompanionEntry> ParseStringsBank(
            Stream stream,
            string sourceName = "strings.bank",
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Strings bank stream must be readable and seekable.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            long streamLength = stream.Length;
            limits.EnsureWithinSizeLimit(streamLength, sourceName);

            stream.Position = 0;
            Span<byte> header = stackalloc byte[12];
            if (ReadExactOrEof(stream, header) < 12 || !HasRiffFevSignature(header))
            {
                return Array.Empty<FmodCompanionEntry>();
            }

            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            long riffEnd = Math.Min(streamLength, 8L + riffSize);
            if (riffEnd < 12)
            {
                riffEnd = streamLength;
            }

            var entries = new List<FmodCompanionEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int visitedChunks = 0;
            ScanStringsBankChunks(stream, 12L, riffEnd, depth: 0, sourceName, ref visitedChunks, entries, seen, limits, cancellationToken);
            return entries;
        }

        public static FmodDecodeOutput DecodeSubsound(byte[] containerData, FmodSubsoundInfo subsound)
        {
            ArgumentNullException.ThrowIfNull(containerData);
            ArgumentNullException.ThrowIfNull(subsound);

            using var inputMs = new MemoryStream(containerData, writable: false);
            using var outputMs = new MemoryStream();
            var res = DecodeSubsoundToStream(inputMs, subsound, outputMs, maxDurationSeconds: null, injectSmplLoopChunk: true);
            if (!res.Success)
            {
                return new FmodDecodeOutput
                {
                    Success = false,
                    Diagnostic = res.Diagnostic
                };
            }

            return new FmodDecodeOutput
            {
                Success = true,
                Data = outputMs.ToArray(),
                OutputExtension = res.OutputExtension,
                OutputFormat = res.OutputFormat,
                SmplChunkWritten = res.SmplChunkWritten,
                IsTruncated = res.IsTruncated,
                DurationSeconds = res.DurationSeconds,
                Diagnostic = res.Diagnostic
            };
        }

        /// <summary>
        /// Decodes a single FMOD subsound directly from a seekable bank/FSB5 stream into
        /// <paramref name="outputStream"/> using pooled chunk buffers without loading the bank into memory.
        /// </summary>
        public static FmodStreamDecodeResult DecodeSubsoundToStream(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            Stream outputStream,
            double? maxDurationSeconds = null,
            bool injectSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            return DecodeSubsoundToStream(
                containerStream,
                subsound,
                outputStream,
                fsbDecryptionKey: null,
                cipherMode: subsound?.DecryptedCipherMode ?? FmodFsbCipherMode.Auto,
                maxDurationSeconds: maxDurationSeconds,
                injectSmplLoopChunk: injectSmplLoopChunk,
                cancellationToken: cancellationToken);
        }

        public static FmodStreamDecodeResult DecodeSubsoundToStream(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            Stream outputStream,
            byte[]? fsbDecryptionKey,
            FmodFsbCipherMode cipherMode = FmodFsbCipherMode.Auto,
            double? maxDurationSeconds = null,
            bool injectSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(containerStream);
            ArgumentNullException.ThrowIfNull(subsound);
            ArgumentNullException.ThrowIfNull(outputStream);

            if (!containerStream.CanRead || !containerStream.CanSeek)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "FMOD subsound streaming decode requires a readable and seekable input stream."
                };
            }

            if (subsound.IsEncrypted)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' is encrypted; decryption/protection bypass is not performed."
                };
            }

            long fsbOffset = subsound.FsbOffsetInContainerLong > 0 || subsound.FsbOffsetInContainer == 0
                ? subsound.FsbOffsetInContainerLong
                : subsound.FsbOffsetInContainer;
            long fsbLength = subsound.FsbLengthLong > 0
                ? subsound.FsbLengthLong
                : subsound.FsbLength;

            if (fsbOffset < 0 || fsbLength < 60 || fsbOffset + fsbLength > containerStream.Length)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' has invalid embedded FSB5 bounds."
                };
            }

            if (subsound.WasDecryptedWithKey)
            {
                if (fsbDecryptionKey == null || fsbDecryptionKey.Length == 0)
                {
                    return new FmodStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = $"FMOD subsound '{subsound.Name}' belongs to an encrypted FSB5 block; supply matching FMOD decryption key."
                    };
                }

                FmodFsbCipherMode activeMode = cipherMode != FmodFsbCipherMode.Auto
                    ? cipherMode
                    : (subsound.DecryptedCipherMode != FmodFsbCipherMode.Auto ? subsound.DecryptedCipherMode : FmodFsbCipherMode.BitReversedKeyXor);

                using var decryptedFsbStream = new FmodXorDecryptingStream(
                    containerStream,
                    fsbOffset,
                    fsbLength,
                    fsbDecryptionKey,
                    activeMode);

                Span<byte> checkHdr = stackalloc byte[64];
                int checkRead = ReadExactOrEof(decryptedFsbStream, checkHdr.Slice(0, (int)Math.Min(64L, fsbLength)));
                if (!FmodFsb5Cipher.TryValidateDecryptedFsb5Header(checkHdr.Slice(0, checkRead), fsbLength, out string? hdrErr))
                {
                    return new FmodStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = $"FMOD FSB5 decryption failed: {hdrErr}"
                    };
                }

                long relSampleOff = subsound.SampleDataOffsetInContainer >= fsbOffset
                    ? subsound.SampleDataOffsetInContainer - fsbOffset
                    : -1L;

                var decryptedSubsound = new FmodSubsoundInfo
                {
                    Id = subsound.Id,
                    Name = subsound.Name,
                    FsbIndex = subsound.FsbIndex,
                    SubsoundIndex = subsound.SubsoundIndex,
                    FsbOffsetInContainer = 0,
                    FsbLength = (int)Math.Min(fsbLength, int.MaxValue),
                    FsbOffsetInContainerLong = 0L,
                    FsbLengthLong = fsbLength,
                    SampleDataOffsetInContainer = relSampleOff,
                    Codec = subsound.Codec,
                    CodecName = subsound.CodecName,
                    Channels = subsound.Channels,
                    SampleRate = subsound.SampleRate,
                    SampleCount = subsound.SampleCount,
                    DurationSeconds = subsound.DurationSeconds,
                    HasLoop = subsound.HasLoop,
                    LoopStartSample = subsound.LoopStartSample,
                    LoopEndSample = subsound.LoopEndSample,
                    IsEncrypted = false,
                    IsDecodable = subsound.IsDecodable,
                    WasDecryptedWithKey = false,
                    PayloadSizeBytes = subsound.PayloadSizeBytes,
                    VorbisSetupCrc = subsound.VorbisSetupCrc,
                    DspCoeffChunkData = subsound.DspCoeffChunkData,
                    Diagnostic = subsound.Diagnostic
                };

                return DecodeSubsoundToStream(
                    decryptedFsbStream,
                    decryptedSubsound,
                    outputStream,
                    fsbDecryptionKey: null,
                    cipherMode: FmodFsbCipherMode.Auto,
                    maxDurationSeconds: maxDurationSeconds,
                    injectSmplLoopChunk: injectSmplLoopChunk,
                    cancellationToken: cancellationToken);
            }

            long sampleDataOffset = subsound.SampleDataOffsetInContainer;
            long payloadSize = subsound.PayloadSizeBytes;
            uint? vorbisSetupCrc = subsound.VorbisSetupCrc;
            byte[]? dspCoeffData = subsound.DspCoeffChunkData;

            if (sampleDataOffset < 0 || payloadSize <= 0 || (subsound.Codec == UnityAudioCodec.Vorbis && !vorbisSetupCrc.HasValue))
            {
                if (!TryResolveSubsoundBoundsFromFsbHeader(
                    containerStream,
                    fsbOffset,
                    fsbLength,
                    subsound.SubsoundIndex,
                    out sampleDataOffset,
                    out payloadSize,
                    out uint? resolvedVorbisCrc,
                    out byte[]? resolvedDspCoeff))
                {
                    return new FmodStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = $"FMOD subsound '{subsound.Name}' payload offset could not be resolved inside FSB5 block."
                    };
                }

                vorbisSetupCrc ??= resolvedVorbisCrc;
                dspCoeffData ??= resolvedDspCoeff;
            }

            if (sampleDataOffset < 0 || payloadSize <= 0 || sampleDataOffset + payloadSize > containerStream.Length)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' sample data bounds ({sampleDataOffset}+{payloadSize}) exceed container length ({containerStream.Length})."
                };
            }

            if (subsound.Codec == UnityAudioCodec.Vorbis)
            {
                return DecodeFsb5VorbisToStream(
                    containerStream,
                    subsound,
                    sampleDataOffset,
                    payloadSize,
                    vorbisSetupCrc,
                    outputStream,
                    maxDurationSeconds,
                    cancellationToken);
            }

            if (!IsWavDecodableCodec(subsound.Codec))
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD codec '{subsound.CodecName}' is not decodable by the managed decoder."
                };
            }

            if (subsound.Channels <= 0 || subsound.Channels > 16 || subsound.SampleRate <= 0)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD subsound '{subsound.Name}' has invalid audio format ({subsound.Channels} ch, {subsound.SampleRate} Hz)."
                };
            }

            if (subsound.Codec == UnityAudioCodec.Gcadpcm)
            {
                if (dspCoeffData == null || dspCoeffData.Length < 2)
                {
                    if (TryResolveSubsoundBoundsFromFsbHeader(
                        containerStream,
                        fsbOffset,
                        fsbLength,
                        subsound.SubsoundIndex,
                        out long resolvedOff,
                        out long resolvedSize,
                        out _,
                        out byte[]? resolvedDsp))
                    {
                        if (resolvedOff >= 0 && resolvedSize > 0)
                        {
                            sampleDataOffset = resolvedOff;
                            payloadSize = resolvedSize;
                        }

                        dspCoeffData = resolvedDsp;
                    }
                }

                return StreamDecodeGcadpcmToWav(
                    containerStream,
                    subsound,
                    sampleDataOffset,
                    payloadSize,
                    dspCoeffData,
                    outputStream,
                    maxDurationSeconds,
                    injectSmplLoopChunk,
                    cancellationToken);
            }

            return subsound.Codec switch
            {
                UnityAudioCodec.Pcm8 or UnityAudioCodec.Pcm16 or UnityAudioCodec.Pcm24 or UnityAudioCodec.Pcm32 or UnityAudioCodec.PcmFloat
                    => StreamDecodePcmToWav(containerStream, subsound, sampleDataOffset, payloadSize, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                UnityAudioCodec.ImaAdpcm
                    => StreamDecodeImaAdpcmToWav(containerStream, subsound, sampleDataOffset, payloadSize, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                UnityAudioCodec.Fadpcm
                    => StreamDecodeFadpcmToWav(containerStream, subsound, sampleDataOffset, payloadSize, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                _ => new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD codec '{subsound.CodecName}' is not decodable by the managed streaming decoder."
                }
            };
        }

        private static FmodStreamDecodeResult DecodeFsb5VorbisToStream(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            long sampleDataOffset,
            long payloadSize,
            uint? vorbisSetupCrc,
            Stream outputStream,
            double? maxDurationSeconds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!vorbisSetupCrc.HasValue || payloadSize > int.MaxValue)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD Vorbis subsound '{subsound.Name}' is missing setup codebook CRC or exceeds single-packet buffer size."
                };
            }

            var meta = new UnityAudioSampleMetadata
            {
                HasAnyChunks = true,
                FrequencyId = (uint)subsound.SampleRate,
                NumChannels = subsound.Channels,
                IsStereo = subsound.Channels == 2,
                SampleCount = subsound.SampleCount,
                DataOffset = 0u
            };
            byte[] crcBytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, vorbisSetupCrc.Value);
            meta.Chunks.Add(new UnityAudioChunk(Fsb5ChunkVorbisData, crcBytes));

            if (subsound.HasLoop && subsound.LoopStartSample.HasValue && subsound.LoopEndSample.HasValue)
            {
                byte[] loopBytes = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(loopBytes.AsSpan(0, 4), subsound.LoopStartSample.Value);
                BinaryPrimitives.WriteUInt32LittleEndian(loopBytes.AsSpan(4, 4), subsound.LoopEndSample.Value);
                meta.Chunks.Add(new UnityAudioChunk(Fsb5ChunkLoop, loopBytes));
            }

            double? effectiveMaxDuration = maxDurationSeconds.HasValue
                && double.IsFinite(maxDurationSeconds.Value)
                && maxDurationSeconds.Value > 0d
                && maxDurationSeconds.Value < double.MaxValue
                ? maxDurationSeconds.Value
                : null;

            byte[] payloadBuf = ArrayPool<byte>.Shared.Rent((int)payloadSize);
            try
            {
                containerStream.Position = sampleDataOffset;
                int got = ReadExactOrEof(containerStream, payloadBuf.AsSpan(0, (int)payloadSize));
                if (got < 4)
                {
                    return new FmodStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = $"FMOD Vorbis subsound '{subsound.Name}' payload is truncated."
                    };
                }

                long bytesWritten;
                bool ok;
                if (outputStream.CanSeek)
                {
                    long startPos = outputStream.Position;
                    ok = Fsb5VorbisReconstructor.ReconstructOggToStream(
                        meta,
                        payloadBuf.AsSpan(0, got),
                        outputStream,
                        effectiveMaxDuration,
                        cancellationToken);
                    bytesWritten = outputStream.Position - startPos;
                }
                else
                {
                    using var counting = new CountingWriteStream(outputStream);
                    ok = Fsb5VorbisReconstructor.ReconstructOggToStream(
                        meta,
                        payloadBuf.AsSpan(0, got),
                        counting,
                        effectiveMaxDuration,
                        cancellationToken);
                    bytesWritten = counting.BytesWritten;
                }

                if (!ok || bytesWritten <= 0)
                {
                    return new FmodStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = $"FMOD Vorbis subsound '{subsound.Name}' could not be reconstructed to Ogg Vorbis (missing/unknown setup codebook or malformed packets)."
                    };
                }

                bool truncated = effectiveMaxDuration.HasValue
                    && subsound.DurationSeconds > 0d
                    && effectiveMaxDuration.Value < subsound.DurationSeconds;
                double outDuration = truncated
                    ? Math.Min(subsound.DurationSeconds, effectiveMaxDuration!.Value)
                    : subsound.DurationSeconds;
                long outSamples = truncated && subsound.SampleRate > 0
                    ? Math.Min((long)subsound.SampleCount, (long)Math.Ceiling(effectiveMaxDuration!.Value * subsound.SampleRate))
                    : subsound.SampleCount;

                return new FmodStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".ogg",
                    OutputFormat = "OGG",
                    BytesWritten = bytesWritten,
                    DecodedSamplesPerChannel = outSamples,
                    SmplChunkWritten = false,
                    IsTruncated = truncated,
                    DurationSeconds = Math.Round(outDuration, 6),
                    Diagnostic = subsound.HasLoop
                        ? "FSB5 Vorbis reconstructed to Ogg Vorbis with LOOPSTART/LOOPEND Vorbis comments."
                        : null
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(payloadBuf);
            }
        }

        private static FmodStreamDecodeResult StreamDecodeGcadpcmToWav(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            long sampleDataOffset,
            long payloadSize,
            byte[]? dspCoeffData,
            Stream outputStream,
            double? maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            if (dspCoeffData == null || dspCoeffData.Length < 2)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD GCADPCM subsound '{subsound.Name}' is missing DSP coefficient data."
                };
            }

            int channels = subsound.Channels;
            int frameBytes = 8 * channels;
            long maxFramesByPayload = ((payloadSize + frameBytes - 1L) / frameBytes) * 14L;
            long declaredSamples = subsound.SampleCount > 0
                ? Math.Min((long)subsound.SampleCount, maxFramesByPayload)
                : (payloadSize / frameBytes) * 14L;
            if (declaredSamples <= 0)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD GCADPCM subsound '{subsound.Name}' contains zero samples."
                };
            }

            long targetSamples = declaredSamples;
            bool truncated = false;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
            {
                long capSamples = (long)Math.Floor(maxDurationSeconds.Value * subsound.SampleRate);
                if (capSamples > 0 && capSamples < targetSamples)
                {
                    targetSamples = capSamples;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetSamples * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk
                && !truncated
                && subsound.HasLoop
                && subsound.LoopStartSample.HasValue
                && subsound.LoopEndSample.HasValue
                && subsound.LoopEndSample.Value >= subsound.LoopStartSample.Value;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (pcmOutBytes + smplBytes + 36L > uint.MaxValue)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "Decoded GCADPCM WAV exceeds 4 GiB RIFF limit."
                };
            }

            short[] dspCoeffs = ParseDspCoefficientsFlat(dspCoeffData, channels);
            Span<byte> wavHeader = stackalloc byte[44];
            WriteWavHeader(wavHeader, channels, subsound.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHeader);

            int framesPerBatch = Math.Max(1, StreamBufferSize / Math.Max(frameBytes, 14 * channels * 2));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(framesPerBatch * frameBytes);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(framesPerBatch * 14 * channels * 2);
            Span<short> yn1 = stackalloc short[channels];
            Span<short> yn2 = stackalloc short[channels];
            yn1.Clear();
            yn2.Clear();

            try
            {
                containerStream.Position = sampleDataOffset;
                long remainingPayload = payloadSize;
                long decodedSamples = 0;

                while (decodedSamples < targetSamples && remainingPayload > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long framesRemaining = (targetSamples - decodedSamples + 13L) / 14L;
                    int batchFrames = (int)Math.Min(framesPerBatch, framesRemaining);
                    int toRead = (int)Math.Min((long)batchFrames * frameBytes, remainingPayload);
                    int read = ReadExactOrEof(containerStream, inBuf.AsSpan(0, toRead));
                    if (read <= 0)
                    {
                        break;
                    }

                    remainingPayload -= read;
                    int outBytePos = 0;

                    for (int f = 0; f < batchFrames && decodedSamples < targetSamples; f++)
                    {
                        int frameBase = f * frameBytes;
                        if (frameBase >= read)
                        {
                            break;
                        }

                        int samplesInFrame = (int)Math.Min(14L, targetSamples - decodedSamples);
                        int frameOutBase = outBytePos;
                        outBuf.AsSpan(frameOutBase, samplesInFrame * channels * 2).Clear();

                        for (int c = 0; c < channels; c++)
                        {
                            int blockStart = frameBase + c * 8;
                            if (blockStart >= read)
                            {
                                break;
                            }

                            byte header = inBuf[blockStart];
                            int scale = 1 << (header & 0xF);
                            int coefIndex = header >> 4;
                            int coeffBase = c * 16 + coefIndex * 2;
                            if (coeffBase + 1 >= dspCoeffs.Length)
                            {
                                continue;
                            }

                            short coef1 = dspCoeffs[coeffBase];
                            short coef2 = dspCoeffs[coeffBase + 1];

                            for (int s = 0; s < samplesInFrame; s++)
                            {
                                int byteOff = blockStart + 1 + s / 2;
                                if (byteOff >= read)
                                {
                                    break;
                                }

                                byte b = inBuf[byteOff];
                                int nibble = (s & 1) == 0 ? ((b >> 4) & 0xF) : (b & 0xF);
                                if (nibble >= 8) nibble -= 16;

                                int sampleVal = (nibble * scale) << 11;
                                int predicted = Math.Clamp((sampleVal + 1024 + coef1 * yn1[c] + coef2 * yn2[c]) >> 11, short.MinValue, short.MaxValue);
                                short finalSample = (short)predicted;
                                yn2[c] = yn1[c];
                                yn1[c] = finalSample;

                                BinaryPrimitives.WriteInt16LittleEndian(
                                    outBuf.AsSpan(frameOutBase + (s * channels + c) * 2, 2),
                                    finalSample);
                            }
                        }

                        outBytePos += samplesInFrame * channels * 2;
                        decodedSamples += samplesInFrame;
                    }

                    if (outBytePos > 0)
                    {
                        outputStream.Write(outBuf, 0, outBytePos);
                    }
                }

                if (decodedSamples < targetSamples)
                {
                    long missingBytes = (targetSamples - decodedSamples) * channels * 2L;
                    outBuf.AsSpan(0, Math.Min(outBuf.Length, (int)Math.Min(missingBytes, int.MaxValue))).Clear();
                    while (missingBytes > 0)
                    {
                        int chunk = (int)Math.Min(missingBytes, outBuf.Length);
                        outputStream.Write(outBuf, 0, chunk);
                        missingBytes -= chunk;
                    }
                    decodedSamples = targetSamples;
                }

                if (writeSmpl)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteWavSmplChunk(smplChunk, subsound.LoopStartSample!.Value, subsound.LoopEndSample!.Value, subsound.SampleRate);
                    outputStream.Write(smplChunk);
                }

                double duration = subsound.SampleRate > 0 ? (double)decodedSamples / subsound.SampleRate : 0d;
                return new FmodStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + pcmOutBytes + smplBytes,
                    DecodedSamplesPerChannel = decodedSamples,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = Math.Round(duration, 6)
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        internal static short[] ParseDspCoefficientsFlat(byte[] chunkData, int channels)
        {
            var coeffs = new short[channels * 16];
            int offset = 0;
            for (int c = 0; c < channels; c++)
            {
                for (int j = 0; j < 16; j++)
                {
                    if (offset + 2 <= chunkData.Length)
                    {
                        coeffs[c * 16 + j] = (short)((chunkData[offset] << 8) | chunkData[offset + 1]);
                        offset += 2;
                    }
                }

                offset += 14;
            }

            return coeffs;
        }

        internal static bool ResolveSubsoundBoundsInternal(
            Stream stream,
            long fsbOffset,
            long fsbLength,
            int targetSubsoundIndex,
            out long sampleDataOffset,
            out long payloadSize,
            out uint? vorbisSetupCrc,
            out byte[]? dspCoeffData) =>
            TryResolveSubsoundBoundsFromFsbHeader(
                stream,
                fsbOffset,
                fsbLength,
                targetSubsoundIndex,
                out sampleDataOffset,
                out payloadSize,
                out vorbisSetupCrc,
                out dspCoeffData);

        internal static int ReadExactOrEofInternal(Stream stream, Span<byte> destination) =>
            ReadExactOrEof(stream, destination);

        internal static int StepImaAdpcmInternal(int nibble, int hist, ref int stepIndex) =>
            StepImaAdpcm(nibble, hist, ref stepIndex);

        internal static short GetFadpcmCoef(int index, int slot) => AdpcmTables.FadpcmCoefs[index, slot];

        internal static uint ChunkTypeLoopId => Fsb5ChunkLoop;
        internal static uint ChunkTypeVorbisDataId => Fsb5ChunkVorbisData;

        private sealed class CountingWriteStream : Stream
        {
            private readonly Stream _inner;
            public long BytesWritten { get; private set; }

            public CountingWriteStream(Stream inner)
            {
                _inner = inner;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => BytesWritten;
            public override long Position
            {
                get => BytesWritten;
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                BytesWritten += count;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
                BytesWritten += buffer.Length;
            }
        }

        private static FmodStreamDecodeResult StreamDecodePcmToWav(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            long sampleDataOffset,
            long payloadSize,
            Stream outputStream,
            double? maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int bytesPerSample = subsound.Codec switch
            {
                UnityAudioCodec.Pcm8 => 1,
                UnityAudioCodec.Pcm16 => 2,
                UnityAudioCodec.Pcm24 => 3,
                UnityAudioCodec.Pcm32 => 4,
                UnityAudioCodec.PcmFloat => 4,
                _ => 0
            };

            if (bytesPerSample == 0)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = $"Unsupported PCM codec '{subsound.CodecName}'." };
            }

            int channels = subsound.Channels;
            int srcFrameBytes = channels * bytesPerSample;
            long physicalFrames = payloadSize / srcFrameBytes;
            long declaredFrames = subsound.SampleCount > 0 ? Math.Min((long)subsound.SampleCount, physicalFrames) : physicalFrames;
            if (declaredFrames <= 0)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = $"FMOD subsound '{subsound.Name}' contains zero PCM frames." };
            }

            long targetFrames = declaredFrames;
            bool truncated = false;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
            {
                long capFrames = (long)Math.Floor(maxDurationSeconds.Value * subsound.SampleRate);
                if (capFrames > 0 && capFrames < targetFrames)
                {
                    targetFrames = capFrames;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetFrames * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk
                && !truncated
                && subsound.HasLoop
                && subsound.LoopStartSample.HasValue
                && subsound.LoopEndSample.HasValue
                && subsound.LoopEndSample.Value >= subsound.LoopStartSample.Value;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (pcmOutBytes + smplBytes + 36L > uint.MaxValue)
            {
                return new FmodStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"FMOD PCM output ({pcmOutBytes} bytes) exceeds 4 GiB RIFF/WAVE size limit."
                };
            }

            Span<byte> wavHeader = stackalloc byte[44];
            WriteWavHeader(wavHeader, channels, subsound.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHeader);

            int framesPerChunk = Math.Max(1, StreamBufferSize / Math.Max(srcFrameBytes, channels * 2));
            int inChunkBytes = framesPerChunk * srcFrameBytes;
            int outChunkBytes = framesPerChunk * channels * 2;

            byte[] inBuf = ArrayPool<byte>.Shared.Rent(inChunkBytes);
            byte[]? outBuf = subsound.Codec == UnityAudioCodec.Pcm16 ? null : ArrayPool<byte>.Shared.Rent(outChunkBytes);
            try
            {
                containerStream.Position = sampleDataOffset;
                long remainingFrames = targetFrames;

                while (remainingFrames > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batchFrames = (int)Math.Min(remainingFrames, framesPerChunk);
                    int bytesToRead = batchFrames * srcFrameBytes;
                    int read = ReadExactOrEof(containerStream, inBuf.AsSpan(0, bytesToRead));
                    int actualFrames = read / srcFrameBytes;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    int sampleCount = actualFrames * channels;
                    if (subsound.Codec == UnityAudioCodec.Pcm16)
                    {
                        outputStream.Write(inBuf, 0, actualFrames * srcFrameBytes);
                    }
                    else
                    {
                        ConvertPcmChunkToPcm16(inBuf.AsSpan(0, actualFrames * srcFrameBytes), outBuf!.AsSpan(0, sampleCount * 2), subsound.Codec, sampleCount);
                        outputStream.Write(outBuf!, 0, sampleCount * 2);
                    }

                    remainingFrames -= actualFrames;
                    if (actualFrames < batchFrames)
                    {
                        break;
                    }
                }

                if (remainingFrames > 0)
                {
                    long missingBytes = remainingFrames * channels * 2L;
                    int zeroChunkMax = Math.Min(inBuf.Length, (int)Math.Min(missingBytes, int.MaxValue));
                    inBuf.AsSpan(0, zeroChunkMax).Clear();
                    while (missingBytes > 0)
                    {
                        int zeroChunk = (int)Math.Min(missingBytes, zeroChunkMax);
                        outputStream.Write(inBuf, 0, zeroChunk);
                        missingBytes -= zeroChunk;
                    }
                    remainingFrames = 0;
                }

                if (writeSmpl)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteWavSmplChunk(smplChunk, subsound.LoopStartSample!.Value, subsound.LoopEndSample!.Value, subsound.SampleRate);
                    outputStream.Write(smplChunk);
                }

                long decodedFrames = targetFrames;
                double duration = subsound.SampleRate > 0 ? (double)decodedFrames / subsound.SampleRate : 0d;
                return new FmodStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedFrames * channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedFrames,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = Math.Round(duration, 6)
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                if (outBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
            }
        }

        private static void ConvertPcmChunkToPcm16(ReadOnlySpan<byte> src, Span<byte> dst, UnityAudioCodec codec, int sampleCount)
        {
            if (codec == UnityAudioCodec.Pcm8)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    short val = (short)((src[i] - 128) * 256);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), val);
                }
            }
            else if (codec == UnityAudioCodec.Pcm24)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    int off = i * 3;
                    short val = (short)(src[off + 1] | (src[off + 2] << 8));
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), val);
                }
            }
            else if (codec == UnityAudioCodec.Pcm32)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    int val32 = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4));
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), (short)(val32 >> 16));
                }
            }
            else if (codec == UnityAudioCodec.PcmFloat)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    float f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)));
                    short pcm;
                    if (float.IsNaN(f))
                    {
                        pcm = 0;
                    }
                    else
                    {
                        float clamped = Math.Clamp(f, -1f, 1f);
                        float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                        pcm = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                    }
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), pcm);
                }
            }
        }

        private static FmodStreamDecodeResult StreamDecodeImaAdpcmToWav(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            long sampleDataOffset,
            long payloadSize,
            Stream outputStream,
            double? maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int channels = subsound.Channels;
            int blockStride = 36 * channels;
            long maxBlocksByPayload = (payloadSize + blockStride - 1L) / blockStride;
            long maxSamplesByPayload = maxBlocksByPayload * 64L;
            long declaredSamples = subsound.SampleCount > 0 ? Math.Min((long)subsound.SampleCount, maxSamplesByPayload) : (payloadSize / blockStride) * 64L;
            if (declaredSamples <= 0)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = $"FMOD IMA-ADPCM subsound '{subsound.Name}' contains zero samples." };
            }

            long targetSamples = declaredSamples;
            bool truncated = false;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
            {
                long capSamples = (long)Math.Floor(maxDurationSeconds.Value * subsound.SampleRate);
                if (capSamples > 0 && capSamples < targetSamples)
                {
                    targetSamples = capSamples;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetSamples * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk
                && !truncated
                && subsound.HasLoop
                && subsound.LoopStartSample.HasValue
                && subsound.LoopEndSample.HasValue
                && subsound.LoopEndSample.Value >= subsound.LoopStartSample.Value;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (pcmOutBytes + smplBytes + 36L > uint.MaxValue)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = "Decoded IMA-ADPCM WAV exceeds 4 GiB RIFF limit." };
            }

            Span<byte> wavHeader = stackalloc byte[44];
            WriteWavHeader(wavHeader, channels, subsound.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHeader);

            int blocksPerBatch = Math.Max(1, StreamBufferSize / Math.Max(blockStride, 64 * channels * 2));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * blockStride);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * 64 * channels * 2);
            Span<int> hist = stackalloc int[channels];
            Span<int> stepIndex = stackalloc int[channels];

            try
            {
                containerStream.Position = sampleDataOffset;
                long remainingPayload = payloadSize;
                long decodedSamples = 0;
                int headerBytes = 4 * channels;

                while (decodedSamples < targetSamples && remainingPayload > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long blocksRemaining = (targetSamples - decodedSamples + 63L) / 64L;
                    int batchBlocks = (int)Math.Min(blocksPerBatch, blocksRemaining);
                    int toRead = (int)Math.Min((long)batchBlocks * blockStride, remainingPayload);
                    int read = ReadExactOrEof(containerStream, inBuf.AsSpan(0, toRead));
                    if (read <= 0)
                    {
                        break;
                    }

                    remainingPayload -= read;
                    int outBytePos = 0;

                    for (int b = 0; b < batchBlocks && decodedSamples < targetSamples; b++)
                    {
                        int blockStart = b * blockStride;
                        if (blockStart >= read)
                        {
                            break;
                        }

                        int samplesInBlock = (int)Math.Min(64L, targetSamples - decodedSamples);
                        int blockOutBase = outBytePos;
                        outBuf.AsSpan(blockOutBase, samplesInBlock * channels * 2).Clear();

                        if (channels == 1)
                        {
                            if (blockStart + 2 >= read)
                            {
                                break;
                            }

                            int h = (short)(inBuf[blockStart] | (inBuf[blockStart + 1] << 8));
                            int si = Math.Clamp((int)inBuf[blockStart + 2], 0, 88);
                            BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase, 2), (short)h);

                            for (int k = 1; k < samplesInBlock; k++)
                            {
                                int byteOff = blockStart + 4 + (k - 1) / 2;
                                if (byteOff < read)
                                {
                                    byte packed = inBuf[byteOff];
                                    int nibble = ((k - 1) & 1) == 1 ? ((packed >> 4) & 0x0F) : (packed & 0x0F);
                                    h = StepImaAdpcm(nibble, h, ref si);
                                    BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + k * 2, 2), (short)h);
                                }
                            }
                        }
                        else
                        {
                            for (int ch = 0; ch < channels; ch++)
                            {
                                int hOff = blockStart + 4 * ch;
                                if (hOff + 2 < read)
                                {
                                    hist[ch] = (short)(inBuf[hOff] | (inBuf[hOff + 1] << 8));
                                    stepIndex[ch] = Math.Clamp((int)inBuf[hOff + 2], 0, 88);
                                }
                                else
                                {
                                    hist[ch] = 0;
                                    stepIndex[ch] = 0;
                                }

                                BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + ch * 2, 2), (short)hist[ch]);
                            }

                            for (int k = 1; k < samplesInBlock; k++)
                            {
                                int groupOffset = blockStart + headerBytes + headerBytes * ((k - 1) / 8);
                                int byteInWord = ((k - 1) % 8) / 2;
                                bool highNibble = ((k - 1) & 1) == 1;

                                for (int ch = 0; ch < channels; ch++)
                                {
                                    int byteOff = groupOffset + 4 * ch + byteInWord;
                                    if (byteOff < read)
                                    {
                                        byte packed = inBuf[byteOff];
                                        int nibble = highNibble ? ((packed >> 4) & 0x0F) : (packed & 0x0F);
                                        int si = stepIndex[ch];
                                        hist[ch] = StepImaAdpcm(nibble, hist[ch], ref si);
                                        stepIndex[ch] = si;
                                        BinaryPrimitives.WriteInt16LittleEndian(
                                            outBuf.AsSpan(blockOutBase + (k * channels + ch) * 2, 2),
                                            (short)hist[ch]);
                                    }
                                }
                            }
                        }

                        outBytePos += samplesInBlock * channels * 2;
                        decodedSamples += samplesInBlock;
                    }

                    if (outBytePos > 0)
                    {
                        outputStream.Write(outBuf, 0, outBytePos);
                    }
                }

                // Pad any remaining declared samples if final block was short (preserves exact RIFF data length)
                if (decodedSamples < targetSamples)
                {
                    long missingBytes = (targetSamples - decodedSamples) * channels * 2L;
                    outBuf.AsSpan(0, Math.Min(outBuf.Length, (int)Math.Min(missingBytes, int.MaxValue))).Clear();
                    while (missingBytes > 0)
                    {
                        int chunk = (int)Math.Min(missingBytes, outBuf.Length);
                        outputStream.Write(outBuf, 0, chunk);
                        missingBytes -= chunk;
                    }
                    decodedSamples = targetSamples;
                }

                if (writeSmpl)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteWavSmplChunk(smplChunk, subsound.LoopStartSample!.Value, subsound.LoopEndSample!.Value, subsound.SampleRate);
                    outputStream.Write(smplChunk);
                }

                double duration = subsound.SampleRate > 0 ? (double)decodedSamples / subsound.SampleRate : 0d;
                return new FmodStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + pcmOutBytes + smplBytes,
                    DecodedSamplesPerChannel = decodedSamples,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = Math.Round(duration, 6)
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        private static int StepImaAdpcm(int nibble, int hist, ref int stepIndex)
        {
            int step = AdpcmTables.ImaStepTable[stepIndex];
            int delta = step >> 3;
            if ((nibble & 1) != 0) delta += step >> 2;
            if ((nibble & 2) != 0) delta += step >> 1;
            if ((nibble & 4) != 0) delta += step;
            if ((nibble & 8) != 0) delta = -delta;

            int newHist = Math.Clamp(hist + delta, short.MinValue, short.MaxValue);
            stepIndex = Math.Clamp(stepIndex + AdpcmTables.ImaIndexTable[nibble & 0x0F], 0, 88);
            return newHist;
        }

        private static FmodStreamDecodeResult StreamDecodeFadpcmToWav(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            long sampleDataOffset,
            long payloadSize,
            Stream outputStream,
            double? maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int channels = subsound.Channels;
            int groupBytes = 140 * channels;
            long availableGroups = payloadSize / groupBytes;
            if (availableGroups <= 0)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = $"FMOD FADPCM subsound '{subsound.Name}' contains no complete frames." };
            }

            long physicalSamples = availableGroups * 256L;
            long targetSamples = subsound.SampleCount > 0 ? Math.Min((long)subsound.SampleCount, physicalSamples) : physicalSamples;
            bool truncated = false;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
            {
                long capSamples = (long)Math.Floor(maxDurationSeconds.Value * subsound.SampleRate);
                if (capSamples > 0 && capSamples < targetSamples)
                {
                    targetSamples = capSamples;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetSamples * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk
                && !truncated
                && subsound.HasLoop
                && subsound.LoopStartSample.HasValue
                && subsound.LoopEndSample.HasValue
                && subsound.LoopEndSample.Value >= subsound.LoopStartSample.Value;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (pcmOutBytes + smplBytes + 36L > uint.MaxValue)
            {
                return new FmodStreamDecodeResult { Success = false, Diagnostic = "Decoded FADPCM WAV exceeds 4 GiB RIFF limit." };
            }

            Span<byte> wavHeader = stackalloc byte[44];
            WriteWavHeader(wavHeader, channels, subsound.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHeader);

            int groupsPerBatch = Math.Max(1, StreamBufferSize / Math.Max(groupBytes, 256 * channels * 2));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(groupsPerBatch * groupBytes);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(groupsPerBatch * 256 * channels * 2);

            try
            {
                containerStream.Position = sampleDataOffset;
                long decodedSamples = 0;

                while (decodedSamples < targetSamples)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long groupsRemaining = (targetSamples - decodedSamples + 255L) / 256L;
                    int batchGroups = (int)Math.Min(groupsPerBatch, groupsRemaining);
                    int toRead = batchGroups * groupBytes;
                    int read = ReadExactOrEof(containerStream, inBuf.AsSpan(0, toRead));
                    int fullGroups = read / groupBytes;
                    if (fullGroups <= 0)
                    {
                        break;
                    }

                    int outBytePos = 0;
                    for (int g = 0; g < fullGroups && decodedSamples < targetSamples; g++)
                    {
                        int samplesInGroup = (int)Math.Min(256L, targetSamples - decodedSamples);
                        int groupOutBase = outBytePos;

                        for (int ch = 0; ch < channels; ch++)
                        {
                            int blockStart = (g * channels + ch) * 140;
                            uint num3 = BinaryPrimitives.ReadUInt32LittleEndian(inBuf.AsSpan(blockStart, 4));
                            uint num4 = BinaryPrimitives.ReadUInt32LittleEndian(inBuf.AsSpan(blockStart + 4, 4));
                            int prev1 = BinaryPrimitives.ReadInt16LittleEndian(inBuf.AsSpan(blockStart + 8, 2));
                            int prev2 = BinaryPrimitives.ReadInt16LittleEndian(inBuf.AsSpan(blockStart + 10, 2));

                            int sampleInCh = 0;
                            for (int j = 0; j < 8 && sampleInCh < samplesInGroup; j++)
                            {
                                int coefIndex = (int)((num3 >> (j * 4)) & 0xF) % 7;
                                int scale = (int)((num4 >> (j * 4)) & 0xF);
                                int coef1 = AdpcmTables.FadpcmCoefs[coefIndex, 0];
                                int coef2 = AdpcmTables.FadpcmCoefs[coefIndex, 1];
                                int shift = 22 - scale;

                                for (int k = 0; k < 4 && sampleInCh < samplesInGroup; k++)
                                {
                                    uint packedNibbles = BinaryPrimitives.ReadUInt32LittleEndian(inBuf.AsSpan(blockStart + 12 + 16 * j + 4 * k, 4));
                                    for (int l = 0; l < 8 && sampleInCh < samplesInGroup; l++)
                                    {
                                        int nibble = (int)((packedNibbles >> (l * 4)) & 0xF);
                                        int sampleVal = (nibble << 28) >> shift;
                                        int predicted = Math.Clamp((sampleVal - prev2 * coef2 + prev1 * coef1) >> 6, short.MinValue, short.MaxValue);
                                        short finalSample = (short)predicted;

                                        BinaryPrimitives.WriteInt16LittleEndian(
                                            outBuf.AsSpan(groupOutBase + (sampleInCh * channels + ch) * 2, 2),
                                            finalSample);

                                        prev2 = prev1;
                                        prev1 = finalSample;
                                        sampleInCh++;
                                    }
                                }
                            }
                        }

                        outBytePos += samplesInGroup * channels * 2;
                        decodedSamples += samplesInGroup;
                    }

                    if (outBytePos > 0)
                    {
                        outputStream.Write(outBuf, 0, outBytePos);
                    }
                }

                if (decodedSamples < targetSamples)
                {
                    long missingBytes = (targetSamples - decodedSamples) * channels * 2L;
                    int zeroChunkMax = Math.Min(outBuf.Length, (int)Math.Min(missingBytes, int.MaxValue));
                    outBuf.AsSpan(0, zeroChunkMax).Clear();
                    while (missingBytes > 0)
                    {
                        int zeroChunk = (int)Math.Min(missingBytes, zeroChunkMax);
                        outputStream.Write(outBuf, 0, zeroChunk);
                        missingBytes -= zeroChunk;
                    }
                    decodedSamples = targetSamples;
                }

                if (writeSmpl)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteWavSmplChunk(smplChunk, subsound.LoopStartSample!.Value, subsound.LoopEndSample!.Value, subsound.SampleRate);
                    outputStream.Write(smplChunk);
                }

                double duration = subsound.SampleRate > 0 ? (double)decodedSamples / subsound.SampleRate : 0d;
                return new FmodStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedSamples * channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedSamples,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = Math.Round(duration, 6)
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        private static bool TryResolveSubsoundBoundsFromFsbHeader(
            Stream stream,
            long fsbOffset,
            long fsbLength,
            int targetSubsoundIndex,
            out long sampleDataOffset,
            out long payloadSize,
            out uint? vorbisSetupCrc,
            out byte[]? dspCoeffData)
        {
            sampleDataOffset = -1;
            payloadSize = 0;
            vorbisSetupCrc = null;
            dspCoeffData = null;

            if (targetSubsoundIndex < 0 || fsbLength < 60)
            {
                return false;
            }

            stream.Position = fsbOffset;
            Span<byte> hdr = stackalloc byte[64];
            int hdrRead = ReadExactOrEof(stream, hdr.Slice(0, (int)Math.Min(64L, fsbLength)));
            if (hdrRead < 60 || !HasFsb5Signature(hdr))
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            uint sampleHeadersSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            uint nameTableSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
            uint headerSize = version == 0 ? 64u : 60u;

            if (targetSubsoundIndex >= numSamples
                || (long)headerSize + sampleHeadersSize + nameTableSize > fsbLength
                || sampleHeadersSize > int.MaxValue)
            {
                return false;
            }

            byte[] shBuf = ArrayPool<byte>.Shared.Rent((int)sampleHeadersSize);
            try
            {
                stream.Position = fsbOffset + headerSize;
                if (ReadExactOrEof(stream, shBuf.AsSpan(0, (int)sampleHeadersSize)) < sampleHeadersSize)
                {
                    return false;
                }

                var shSpan = shBuf.AsSpan(0, (int)sampleHeadersSize);
                int pos = 0;
                uint targetOffset = 0;
                uint nextOffset = dataSize;
                bool foundTarget = false;

                for (int i = 0; i < numSamples && pos + 8 <= shSpan.Length; i++)
                {
                    ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(shSpan.Slice(pos, 8));
                    pos += 8;
                    bool hasAnyChunks = (raw & 1UL) == 1UL;
                    uint dataOff = (uint)(((raw >> 7) & 0x7FFFFFFUL) * 32UL);

                    if (i == targetSubsoundIndex)
                    {
                        targetOffset = dataOff;
                        foundTarget = true;
                    }
                    else if (i == targetSubsoundIndex + 1)
                    {
                        nextOffset = dataOff;
                        break;
                    }

                    if (hasAnyChunks)
                    {
                        bool moreChunks = true;
                        while (moreChunks && pos + 4 <= shSpan.Length)
                        {
                            uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(shSpan.Slice(pos, 4));
                            pos += 4;
                            moreChunks = (rawChunk & 1u) == 1u;
                            uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                            uint chunkType = (rawChunk >> 25) & 0x7Fu;
                            if (chunkSize > (uint)(shSpan.Length - pos))
                            {
                                break;
                            }

                            if (i == targetSubsoundIndex)
                            {
                                var chunkSpan = shSpan.Slice(pos, (int)chunkSize);
                                if (chunkType == Fsb5ChunkVorbisData && chunkSpan.Length >= 4)
                                {
                                    vorbisSetupCrc = BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(0, 4));
                                }
                                else if (chunkType == Fsb5ChunkDspCoeff && chunkSpan.Length > 0)
                                {
                                    dspCoeffData = chunkSpan.ToArray();
                                }
                            }

                            pos += (int)chunkSize;
                        }
                    }
                }

                if (!foundTarget)
                {
                    return false;
                }

                long audioDataStart = fsbOffset + headerSize + sampleHeadersSize + nameTableSize;
                long audioDataEnd = Math.Min(fsbOffset + fsbLength, audioDataStart + dataSize);
                long start = audioDataStart + targetOffset;
                long end = Math.Min(audioDataEnd, audioDataStart + nextOffset);
                if (end <= start)
                {
                    return false;
                }

                sampleDataOffset = start;
                payloadSize = end - start;
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(shBuf);
            }
        }

        private static void ParseRiffChunksFromStream(
            Stream stream,
            long startOffset,
            long endOffset,
            int depth,
            ref uint formatVersion,
            ref Guid? bankGuid,
            ref int fsbCounter,
            ref int visitedChunks,
            List<string> chunkIds,
            List<FmodSubsoundInfo> subsounds,
            List<FmodEventInfo> events,
            Dictionary<string, int> seenEventPaths,
            List<string> diagnostics,
            Dictionary<string, string> metadata,
            ExternalResourceLimits limits,
            IReadOnlyList<FmodFsbKeyProfile>? candidateKeys,
            CancellationToken cancellationToken)
        {
            limits.EnsureWithinNestingLimit(depth, "FMOD RIFF/LIST");

            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> smallBuf = stackalloc byte[16];
            long pos = startOffset;

            while (pos + 8 <= endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visitedChunks++;
                limits.EnsureWithinEntryLimit(visitedChunks, "FMOD RIFF chunks");

                stream.Position = pos;
                if (ReadExactOrEof(stream, chunkHdr) < 8)
                {
                    break;
                }

                string fourCc = Encoding.ASCII.GetString(chunkHdr.Slice(0, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(4, 4));
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(endOffset - payloadStart))
                {
                    diagnostics.Add($"Truncated RIFF chunk '{fourCc}' at offset {pos} (declared {chunkSize} bytes).");
                    break;
                }

                long payloadLen = chunkSize;
                chunkIds.Add(fourCc);

                if (fourCc == "LIST")
                {
                    if (payloadLen >= 4)
                    {
                        Span<byte> listTypeBytes = smallBuf.Slice(0, 4);
                        if (ReadExactOrEof(stream, listTypeBytes) == 4)
                        {
                            string listType = Encoding.ASCII.GetString(listTypeBytes);
                            chunkIds.Add($"LIST:{listType}");
                            ParseRiffChunksFromStream(
                                stream,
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
                                limits,
                                candidateKeys,
                                cancellationToken);
                        }
                    }
                }
                else if (fourCc == "FMT ")
                {
                    int toRead = (int)Math.Min(payloadLen, 8L);
                    if (toRead > 0 && ReadExactOrEof(stream, smallBuf.Slice(0, toRead)) == toRead)
                    {
                        if (toRead >= 4)
                        {
                            formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(smallBuf.Slice(0, 4));
                        }
                        if (toRead >= 8)
                        {
                            uint compatVersion = BinaryPrimitives.ReadUInt32LittleEndian(smallBuf.Slice(4, 4));
                            metadata["compatVersion"] = compatVersion.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                }
                else if (fourCc == "GUID" || fourCc == "META")
                {
                    if (payloadLen >= 16 && !bankGuid.HasValue)
                    {
                        if (ReadExactOrEof(stream, smallBuf) == 16)
                        {
                            bankGuid = new Guid(smallBuf);
                        }
                    }
                    if (fourCc == "META")
                    {
                        metadata["hasMetaChunk"] = "true";
                        metadata["metaChunkSize"] = payloadLen.ToString(CultureInfo.InvariantCulture);
                    }
                }
                else if (fourCc == "STR " || fourCc == "STBL" || fourCc == "STRT")
                {
                    if (payloadLen > 0 && payloadLen <= int.MaxValue)
                    {
                        byte[] strBuf = ArrayPool<byte>.Shared.Rent((int)payloadLen);
                        try
                        {
                            int got = ReadExactOrEof(stream, strBuf.AsSpan(0, (int)payloadLen));
                            ExtractStringsAndEvents(strBuf.AsSpan(0, got), "inline", events, seenEventPaths, limits);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(strBuf);
                        }
                    }
                }
                else if (fourCc == "SND " || fourCc == "SNDA" || fourCc == "SNDH")
                {
                    ExtractFsb5FromSoundChunkStream(
                        stream,
                        payloadStart,
                        payloadLen,
                        ref fsbCounter,
                        subsounds,
                        diagnostics,
                        limits,
                        candidateKeys,
                        cancellationToken);
                }

                long nextPos = payloadStart + payloadLen + (payloadLen & 1L);
                if (nextPos > endOffset || nextPos <= pos)
                {
                    break;
                }
                pos = nextPos;
            }
        }

        private static void ExtractFsb5FromSoundChunkStream(
            Stream stream,
            long chunkPayloadStart,
            long chunkPayloadLen,
            ref int fsbCounter,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits,
            IReadOnlyList<FmodFsbKeyProfile>? candidateKeys,
            CancellationToken cancellationToken)
        {
            if (chunkPayloadLen < 60)
            {
                return;
            }

            long chunkEnd = chunkPayloadStart + chunkPayloadLen;
            long searchPos = chunkPayloadStart;
            bool foundAnyFsb = false;

            while (searchPos + 60 <= chunkEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long fsbPos = FindNextFsb5InStream(stream, searchPos, chunkEnd, cancellationToken);
                if (fsbPos < 0)
                {
                    break;
                }

                foundAnyFsb = true;
                long consumed = ParseFsb5BlockFromStream(
                    stream,
                    fsbPos,
                    chunkEnd,
                    containerFsbOffset: fsbPos,
                    ref fsbCounter,
                    subsounds,
                    diagnostics,
                    limits,
                    wasDecryptedWithKey: false,
                    decryptedCipherMode: FmodFsbCipherMode.Auto,
                    decryptedKeyProfileName: null,
                    cancellationToken);

                if (consumed <= 0)
                {
                    break;
                }

                searchPos = fsbPos + consumed;
            }

            if (!foundAnyFsb && candidateKeys != null && candidateKeys.Count > 0)
            {
                foundAnyFsb = TryExtractEncryptedFsb5FromSoundChunkStream(
                    stream,
                    chunkPayloadStart,
                    chunkEnd,
                    candidateKeys,
                    ref fsbCounter,
                    subsounds,
                    diagnostics,
                    limits,
                    cancellationToken);
            }

            if (!foundAnyFsb)
            {
                limits.EnsureWithinEntryLimit(subsounds.Count + 1, "FMOD subsounds");
                int idx = fsbCounter++;
                bool keysTried = candidateKeys != null && candidateKeys.Count > 0;
                string diagMsg = keysTried
                    ? "FMOD FSB5 decryption failed: supplied key profile did not produce a valid FSB5 header."
                    : "SND chunk does not contain an unencrypted FSB5 header; supply a matching FMOD key profile to decrypt.";
                subsounds.Add(new FmodSubsoundInfo
                {
                    Id = $"fmod-snd-opaque-{idx}",
                    Name = $"encrypted_sound_chunk_{idx}",
                    FsbIndex = idx,
                    SubsoundIndex = 0,
                    FsbOffsetInContainer = (int)Math.Min(chunkPayloadStart, int.MaxValue),
                    FsbLength = (int)Math.Min(chunkPayloadLen, int.MaxValue),
                    FsbOffsetInContainerLong = chunkPayloadStart,
                    FsbLengthLong = chunkPayloadLen,
                    SampleDataOffsetInContainer = chunkPayloadStart,
                    Codec = UnityAudioCodec.None,
                    CodecName = "Encrypted/Opaque",
                    IsEncrypted = true,
                    IsDecodable = false,
                    PayloadSizeBytes = chunkPayloadLen,
                    Diagnostic = diagMsg
                });
                diagnostics.Add(keysTried
                    ? "Encountered encrypted SND chunk; supplied FMOD key profile failed FSB5 header validation."
                    : "Encountered SND chunk without plaintext FSB5 header (likely encrypted bank).");
            }
        }

        private static bool TryExtractEncryptedFsb5FromSoundChunkStream(
            Stream stream,
            long chunkPayloadStart,
            long chunkEnd,
            IReadOnlyList<FmodFsbKeyProfile> candidateKeys,
            ref int fsbCounter,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            Span<byte> probeHdr = stackalloc byte[64];
            Span<byte> encMagic = stackalloc byte[4];
            bool foundAny = false;

            for (int k = 0; k < candidateKeys.Count && !foundAny; k++)
            {
                var profile = candidateKeys[k];
                if (!profile.TryResolveKeyBytes(out byte[] keyBytes, out _))
                {
                    continue;
                }

                ReadOnlySpan<FmodFsbCipherMode> modesToTry = profile.CipherMode == FmodFsbCipherMode.Auto
                    ? new[] { FmodFsbCipherMode.BitReversedKeyXor, FmodFsbCipherMode.BitReversedDataXor, FmodFsbCipherMode.PlainXor }
                    : new[] { profile.CipherMode };

                for (int m = 0; m < modesToTry.Length && !foundAny; m++)
                {
                    FmodFsbCipherMode mode = modesToTry[m];
                    encMagic[0] = (byte)'F';
                    encMagic[1] = (byte)'S';
                    encMagic[2] = (byte)'B';
                    encMagic[3] = (byte)'5';
                    FmodFsb5Cipher.EncryptInPlace(encMagic, keyBytes, mode, baseOffset: 0);

                    long searchPos = chunkPayloadStart;
                    while (searchPos + 60 <= chunkEnd)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        long candidatePos = FindNext4BytePatternInStream(stream, searchPos, chunkEnd, encMagic, cancellationToken);
                        if (candidatePos < 0 || candidatePos + 60 > chunkEnd)
                        {
                            break;
                        }

                        long available = chunkEnd - candidatePos;
                        stream.Position = candidatePos;
                        int got = ReadExactOrEof(stream, probeHdr.Slice(0, (int)Math.Min(64L, available)));
                        if (got < 60)
                        {
                            break;
                        }

                        FmodFsb5Cipher.DecryptInPlace(probeHdr.Slice(0, got), keyBytes, mode, baseOffset: 0);
                        if (!FmodFsb5Cipher.TryValidateDecryptedFsb5Header(probeHdr.Slice(0, got), available, out _))
                        {
                            searchPos = candidatePos + 1;
                            continue;
                        }

                        using var decStream = new FmodXorDecryptingStream(stream, candidatePos, available, keyBytes, mode);
                        int beforeCount = subsounds.Count;
                        long consumed = ParseFsb5BlockFromStream(
                            decStream,
                            fsbOffset: 0L,
                            maxEndOffset: available,
                            containerFsbOffset: candidatePos,
                            ref fsbCounter,
                            subsounds,
                            diagnostics,
                            limits,
                            wasDecryptedWithKey: true,
                            decryptedCipherMode: mode,
                            decryptedKeyProfileName: profile.Name,
                            cancellationToken);

                        if (consumed <= 0 || subsounds.Count == beforeCount)
                        {
                            searchPos = candidatePos + 1;
                            continue;
                        }

                        foundAny = true;
                        searchPos = candidatePos + consumed;
                    }
                }
            }

            return foundAny;
        }

        private static long FindNext4BytePatternInStream(
            Stream stream,
            long start,
            long end,
            ReadOnlySpan<byte> pattern,
            CancellationToken cancellationToken)
        {
            byte p0 = pattern[0];
            byte p1 = pattern[1];
            byte p2 = pattern[2];
            byte p3 = pattern[3];

            byte[] buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                long pos = start;
                while (pos + 4 <= end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Position = pos;
                    int toRead = (int)Math.Min(buf.Length, end - pos);
                    int got = ReadExactOrEof(stream, buf.AsSpan(0, toRead));
                    if (got < 4)
                    {
                        return -1;
                    }

                    for (int i = 0; i + 4 <= got; i++)
                    {
                        if (buf[i] == p0 && buf[i + 1] == p1 && buf[i + 2] == p2 && buf[i + 3] == p3)
                        {
                            return pos + i;
                        }
                    }

                    if (pos + got >= end)
                    {
                        return -1;
                    }

                    pos += got - 3;
                }

                return -1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static long FindNextFsb5InStream(Stream stream, long start, long end, CancellationToken cancellationToken)
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                long pos = start;
                while (pos + 4 <= end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Position = pos;
                    int toRead = (int)Math.Min(buf.Length, end - pos);
                    int got = ReadExactOrEof(stream, buf.AsSpan(0, toRead));
                    if (got < 4)
                    {
                        return -1;
                    }

                    for (int i = 0; i + 4 <= got; i++)
                    {
                        if (buf[i] == (byte)'F'
                            && buf[i + 1] == (byte)'S'
                            && buf[i + 2] == (byte)'B'
                            && buf[i + 3] == (byte)'5')
                        {
                            return pos + i;
                        }
                    }

                    if (pos + got >= end)
                    {
                        return -1;
                    }

                    pos += got - 3;
                }

                return -1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static long ParseFsb5BlockFromStream(
            Stream stream,
            long fsbOffset,
            long maxEndOffset,
            long containerFsbOffset,
            ref int fsbCounter,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits,
            bool wasDecryptedWithKey,
            FmodFsbCipherMode decryptedCipherMode,
            string? decryptedKeyProfileName,
            CancellationToken cancellationToken)
        {
            long available = maxEndOffset - fsbOffset;
            if (available < 60)
            {
                return 0;
            }

            stream.Position = fsbOffset;
            Span<byte> hdr = stackalloc byte[64];
            int hdrRead = ReadExactOrEof(stream, hdr.Slice(0, (int)Math.Min(64L, available)));
            if (hdrRead < 60 || !HasFsb5Signature(hdr))
            {
                return 0;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            uint sampleHeadersSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            uint nameTableSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
            var codec = (UnityAudioCodec)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));

            uint headerSize = version == 0 ? 64u : 60u;
            if (available < headerSize)
            {
                diagnostics.Add($"Truncated FSB5 header at offset {fsbOffset}.");
                return 0;
            }

            uint zeroOrFlagsA = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(28, 4));
            uint flagsB = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(32, 4));
            bool isEncrypted = ((zeroOrFlagsA & Fsb5FlagEncrypted) != 0) || ((flagsB & Fsb5FlagEncrypted) != 0);

            int currentFsbIndex = fsbCounter++;
            long totalDeclaredLength = (long)headerSize + sampleHeadersSize + nameTableSize + dataSize;
            long actualFsbLength = Math.Min(available, totalDeclaredLength);

            if (numSamples == 0)
            {
                diagnostics.Add($"FSB5 block #{currentFsbIndex} declares 0 subsounds.");
                return actualFsbLength;
            }

            long sampleHeadersEndRel = (long)headerSize + sampleHeadersSize;
            long audioDataStartRel = sampleHeadersEndRel + nameTableSize;
            if (sampleHeadersEndRel > available || audioDataStartRel > available)
            {
                limits.EnsureWithinEntryLimit(subsounds.Count + (long)numSamples, "FSB5 subsounds");
                diagnostics.Add($"FSB5 block #{currentFsbIndex} header/table sizes exceed available buffer.");
                return actualFsbLength;
            }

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

            // Read ONLY sample headers + name table (never the audio data section).
            int metadataTableBytes = checked((int)(sampleHeadersSize + nameTableSize));
            byte[] metaBuf = ArrayPool<byte>.Shared.Rent(Math.Max(1, metadataTableBytes));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Position = fsbOffset + headerSize;
                int readMeta = ReadExactOrEof(stream, metaBuf.AsSpan(0, metadataTableBytes));
                if (readMeta < metadataTableBytes)
                {
                    diagnostics.Add($"FSB5 block #{currentFsbIndex} metadata section is truncated.");
                    return actualFsbLength;
                }

                ReadOnlySpan<byte> sampleHeadersSpan = metaBuf.AsSpan(0, (int)sampleHeadersSize);
                ReadOnlySpan<byte> nameTableSpan = metaBuf.AsSpan((int)sampleHeadersSize, (int)nameTableSize);

                PopulateFsb5Subsounds(
                    sampleHeadersSpan,
                    nameTableSpan,
                    containerFsbOffset,
                    actualFsbLength,
                    audioDataStartRel,
                    dataSize,
                    currentFsbIndex,
                    numSamples,
                    codec,
                    isEncrypted && !wasDecryptedWithKey,
                    wasDecryptedWithKey,
                    decryptedCipherMode,
                    decryptedKeyProfileName,
                    subsounds,
                    diagnostics,
                    limits);

                return actualFsbLength;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(metaBuf);
            }
        }

        private static void ParseRiffChunksFromSpan(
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
            Dictionary<string, int> seenEventPaths,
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
                        ParseRiffChunksFromSpan(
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
                        metadata["compatVersion"] = compatVersion.ToString(CultureInfo.InvariantCulture);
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
                        metadata["metaChunkSize"] = payloadLen.ToString(CultureInfo.InvariantCulture);
                    }
                }
                else if (fourCc == "STR " || fourCc == "STBL" || fourCc == "STRT")
                {
                    ExtractStringsAndEvents(payload, "inline", events, seenEventPaths, limits);
                }
                else if (fourCc == "SND " || fourCc == "SNDA" || fourCc == "SNDH")
                {
                    ExtractFsb5FromSoundChunkSpan(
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

        private static void ScanStringsBankChunks(
            Stream stream,
            long startOffset,
            long endOffset,
            int depth,
            string sourceName,
            ref int visitedChunks,
            List<FmodCompanionEntry> entries,
            HashSet<string> seenPaths,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            limits.EnsureWithinNestingLimit(depth, "FMOD strings.bank RIFF/LIST");
            Span<byte> chunkHdr = stackalloc byte[8];
            long pos = startOffset;

            while (pos + 8 <= endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visitedChunks++;
                limits.EnsureWithinEntryLimit(visitedChunks, "FMOD strings.bank chunks");

                stream.Position = pos;
                if (ReadExactOrEof(stream, chunkHdr) < 8)
                {
                    break;
                }

                string fourCc = Encoding.ASCII.GetString(chunkHdr.Slice(0, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(4, 4));
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(endOffset - payloadStart))
                {
                    break;
                }

                long payloadLen = chunkSize;
                if (fourCc == "LIST" && payloadLen >= 4)
                {
                    ScanStringsBankChunks(
                        stream,
                        payloadStart + 4,
                        payloadStart + payloadLen,
                        depth + 1,
                        sourceName,
                        ref visitedChunks,
                        entries,
                        seenPaths,
                        limits,
                        cancellationToken);
                }
                else if ((fourCc == "STR " || fourCc == "STBL" || fourCc == "STRT") && payloadLen > 0 && payloadLen <= int.MaxValue)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent((int)payloadLen);
                    try
                    {
                        int got = ReadExactOrEof(stream, buf.AsSpan(0, (int)payloadLen));
                        ExtractCompanionEntriesFromStringChunk(buf.AsSpan(0, got), sourceName, entries, seenPaths, limits);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }

                long nextPos = payloadStart + payloadLen + (payloadLen & 1L);
                if (nextPos > endOffset || nextPos <= pos)
                {
                    break;
                }
                pos = nextPos;
            }
        }

        private static void ExtractCompanionEntriesFromStringChunk(
            ReadOnlySpan<byte> payload,
            string sourceName,
            List<FmodCompanionEntry> entries,
            HashSet<string> seenPaths,
            ExternalResourceLimits limits)
        {
            // 1. Try structured FMOD string table: [uint32 version][uint32 count][count * (16-byte GUID + uint32 stringOffset)][UTF-8 string pool]
            if (TryExtractStructuredGuidStringTable(payload, sourceName, entries, seenPaths, limits))
            {
                return;
            }

            // 2. Fallback: scan printable ASCII/UTF-8 event/bank/bus/snapshot/vca paths and check for an adjacent 16-byte GUID prefix.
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
                if (len >= 5)
                {
                    string text = Encoding.ASCII.GetString(payload.Slice(start, len));
                    if (IsEventLikeString(text) && seenPaths.Add(text))
                    {
                        limits.EnsureWithinEntryLimit(entries.Count + 1, "FMOD string table entries");
                        entries.Add(new FmodCompanionEntry
                        {
                            Guid = null,
                            Path = text,
                            Source = sourceName
                        });
                    }
                }

                start = end + 1;
            }
        }

        private static bool TryExtractStructuredGuidStringTable(
            ReadOnlySpan<byte> payload,
            string sourceName,
            List<FmodCompanionEntry> entries,
            HashSet<string> seenPaths,
            ExternalResourceLimits limits)
        {
            if (payload.Length < 28)
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
            if (version > 2u || count == 0 || count > (uint)((payload.Length - 8) / 20))
            {
                return false;
            }

            long tableBytes = 8L + (long)count * 20L;
            if (tableBytes >= payload.Length)
            {
                return false;
            }

            int stringPoolStart = (int)tableBytes;
            int stringPoolLen = payload.Length - stringPoolStart;
            int validCount = 0;

            for (uint i = 0; i < count; i++)
            {
                int rowPos = 8 + (int)i * 20;
                uint relOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(rowPos + 16, 4));
                string? text = ReadNullTerminatedFromPool(payload, stringPoolStart, stringPoolLen, relOffset);
                if (text != null && IsEventLikeString(text))
                {
                    validCount++;
                }
            }

            if (validCount == 0)
            {
                return false;
            }

            limits.EnsureWithinEntryLimit(entries.Count + (long)count, "FMOD string table entries");
            for (uint i = 0; i < count; i++)
            {
                int rowPos = 8 + (int)i * 20;
                var guid = new Guid(payload.Slice(rowPos, 16));
                uint relOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(rowPos + 16, 4));
                string? text = ReadNullTerminatedFromPool(payload, stringPoolStart, stringPoolLen, relOffset);
                if (!string.IsNullOrEmpty(text) && IsEventLikeString(text) && seenPaths.Add(text))
                {
                    entries.Add(new FmodCompanionEntry
                    {
                        Guid = guid,
                        Path = text,
                        Source = sourceName
                    });
                }
            }

            return true;
        }

        private static string? ReadNullTerminatedFromPool(ReadOnlySpan<byte> fullChunk, int poolStart, int poolLen, uint offset)
        {
            if (offset < (uint)poolLen)
            {
                var slice = fullChunk.Slice(poolStart + (int)offset);
                int nullIdx = slice.IndexOf((byte)0);
                if (nullIdx < 0) nullIdx = slice.Length;
                if (nullIdx > 0 && nullIdx <= 1024)
                {
                    return Encoding.UTF8.GetString(slice.Slice(0, nullIdx));
                }
            }

            if (offset >= (uint)poolStart && offset < (uint)fullChunk.Length)
            {
                var slice = fullChunk.Slice((int)offset);
                int nullIdx = slice.IndexOf((byte)0);
                if (nullIdx < 0) nullIdx = slice.Length;
                if (nullIdx > 0 && nullIdx <= 1024)
                {
                    return Encoding.UTF8.GetString(slice.Slice(0, nullIdx));
                }
            }

            return null;
        }

        private static void MergeCompanionMetadata(
            string? bankFilePath,
            IReadOnlyList<string>? explicitCompanionPaths,
            Guid? bankGuid,
            List<FmodEventInfo> events,
            Dictionary<string, int> seenEventPaths,
            List<string> discoveredCompanions,
            List<string> diagnostics,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var candidates = new List<string>();
            var seenFiles = new HashSet<string>(SafePathValidator.PathComparer);

            string? selfFullPath = !string.IsNullOrWhiteSpace(bankFilePath) ? Path.GetFullPath(bankFilePath) : null;
            if (selfFullPath != null)
            {
                seenFiles.Add(selfFullPath);
            }

            if (explicitCompanionPaths != null)
            {
                for (int i = 0; i < explicitCompanionPaths.Count; i++)
                {
                    string cp = explicitCompanionPaths[i];
                    if (!string.IsNullOrWhiteSpace(cp) && File.Exists(cp))
                    {
                        string full = Path.GetFullPath(cp);
                        if (seenFiles.Add(full))
                        {
                            candidates.Add(full);
                        }
                    }
                }
            }

            if (selfFullPath != null)
            {
                string? dir = Path.GetDirectoryName(selfFullPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    string stem = Path.GetFileNameWithoutExtension(selfFullPath);
                    string[] preferred =
                    {
                        Path.Combine(dir, stem + ".strings.bank"),
                        Path.Combine(dir, "Master.strings.bank"),
                        Path.Combine(dir, "Master Bank.strings.bank"),
                        Path.Combine(dir, "GUIDs.txt")
                    };

                    for (int i = 0; i < preferred.Length; i++)
                    {
                        if (File.Exists(preferred[i]))
                        {
                            string full = Path.GetFullPath(preferred[i]);
                            if (seenFiles.Add(full))
                            {
                                candidates.Add(full);
                            }
                        }
                    }

                    try
                    {
                        foreach (string stringsBank in Directory.EnumerateFiles(dir, "*.strings.bank", SearchOption.TopDirectoryOnly))
                        {
                            string full = Path.GetFullPath(stringsBank);
                            if (seenFiles.Add(full))
                            {
                                candidates.Add(full);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            for (int c = 0; c < candidates.Count; c++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = candidates[c];
                string fileName = Path.GetFileName(path);

                try
                {
                    IReadOnlyList<FmodCompanionEntry> parsedEntries;
                    if (fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedEntries = ParseGuidsTxt(path, limits);
                    }
                    else
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamBufferSize);
                        parsedEntries = ParseStringsBank(fs, fileName, limits, cancellationToken);
                    }

                    if (parsedEntries.Count > 0)
                    {
                        discoveredCompanions.Add(path);
                        for (int i = 0; i < parsedEntries.Count; i++)
                        {
                            var entry = parsedEntries[i];
                            if (!IsEventLikeString(entry.Path))
                            {
                                continue;
                            }

                            AddOrUpgradeEvent(entry.Path, entry.Guid, entry.Source, events, seenEventPaths, limits);
                        }
                    }
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    diagnostics.Add($"Failed to parse FMOD companion metadata '{fileName}': {ex.Message}");
                }
            }

            _ = bankGuid;
        }

        private static void AddOrUpgradeEvent(
            string path,
            Guid? eventGuid,
            string source,
            List<FmodEventInfo> events,
            Dictionary<string, int> seenEventPaths,
            ExternalResourceLimits limits)
        {
            if (seenEventPaths.TryGetValue(path, out int existingIdx))
            {
                if (eventGuid.HasValue && !events[existingIdx].EventGuid.HasValue)
                {
                    var prev = events[existingIdx];
                    events[existingIdx] = new FmodEventInfo
                    {
                        Id = prev.Id,
                        Name = prev.Name,
                        Path = prev.Path,
                        EventGuid = eventGuid,
                        Source = prev.Source ?? source,
                        LinkedStreamIds = prev.LinkedStreamIds
                    };
                }
                return;
            }

            limits.EnsureWithinEntryLimit(events.Count + 1, "FMOD events");
            seenEventPaths[path] = events.Count;
            events.Add(new FmodEventInfo
            {
                Id = eventGuid.HasValue ? $"fmod-event-{eventGuid.Value:N}" : $"fmod-event-{events.Count}",
                Name = ExtractLeafName(path),
                Path = path,
                EventGuid = eventGuid,
                Source = source
            });
        }

        private static void ExtractStringsAndEvents(
            ReadOnlySpan<byte> payload,
            string source,
            List<FmodEventInfo> events,
            Dictionary<string, int> seenEventPaths,
            ExternalResourceLimits limits)
        {
            var structured = new List<FmodCompanionEntry>();
            var structuredSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (TryExtractStructuredGuidStringTable(payload, source, structured, structuredSeen, limits))
            {
                for (int i = 0; i < structured.Count; i++)
                {
                    AddOrUpgradeEvent(structured[i].Path, structured[i].Guid, source, events, seenEventPaths, limits);
                }
                return;
            }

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
                    if (IsEventLikeString(text))
                    {
                        AddOrUpgradeEvent(text, null, source, events, seenEventPaths, limits);
                    }
                }

                start = end + 1;
            }
        }

        private static string? ResolveBankPathFromEvents(Guid? bankGuid, List<FmodEventInfo> events)
        {
            if (!bankGuid.HasValue)
            {
                return null;
            }

            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].EventGuid == bankGuid.Value
                    && events[i].Path.StartsWith("bank:/", StringComparison.OrdinalIgnoreCase))
                {
                    return events[i].Path;
                }
            }

            return null;
        }

        private static void LinkEventsToSubsounds(List<FmodEventInfo> events, List<FmodSubsoundInfo> subsounds)
        {
            if (events.Count == 0 || subsounds.Count == 0)
            {
                return;
            }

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
                        EventGuid = evt.EventGuid,
                        Source = evt.Source,
                        LinkedStreamIds = linked
                    };
                }
            }
        }

        private static void PopulateRiffMetadata(
            Dictionary<string, string> metadata,
            uint formatVersion,
            Guid? bankGuid,
            string? bankPath,
            int chunkCount,
            int subsoundCount,
            int eventCount,
            int companionCount)
        {
            metadata["containerKind"] = "RIFF/FEV";
            metadata["formatVersion"] = formatVersion.ToString(CultureInfo.InvariantCulture);
            metadata["chunkCount"] = chunkCount.ToString(CultureInfo.InvariantCulture);
            metadata["subsoundCount"] = subsoundCount.ToString(CultureInfo.InvariantCulture);
            metadata["eventCount"] = eventCount.ToString(CultureInfo.InvariantCulture);
            if (bankGuid.HasValue)
            {
                metadata["bankGuid"] = bankGuid.Value.ToString("D");
            }
            if (!string.IsNullOrWhiteSpace(bankPath))
            {
                metadata["bankPath"] = bankPath;
            }
            if (companionCount > 0)
            {
                metadata["companionCount"] = companionCount.ToString(CultureInfo.InvariantCulture);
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

        private static void ExtractFsb5FromSoundChunkSpan(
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
                int consumed = ParseFsb5BlockFromSpan(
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
                    FsbOffsetInContainerLong = chunkPayloadStart,
                    FsbLengthLong = chunkPayloadLen,
                    SampleDataOffsetInContainer = chunkPayloadStart,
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
            bool HasVorbisSetup,
            uint? VorbisSetupCrc,
            byte[]? DspCoeffChunkData);

        private static int ParseFsb5BlockFromSpan(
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

            PopulateFsb5Subsounds(
                fsbSpan.Slice((int)headerSize, (int)sampleHeadersSize),
                fsbSpan.Slice((int)nameTableStart, (int)nameTableSize),
                containerOffset,
                actualFsbLength,
                audioDataStart,
                dataSize,
                currentFsbIndex,
                numSamples,
                codec,
                isEncrypted,
                wasDecryptedWithKey: false,
                decryptedCipherMode: FmodFsbCipherMode.Auto,
                decryptedKeyProfileName: null,
                subsounds,
                diagnostics,
                limits);

            return actualFsbLength;
        }

        private static void PopulateFsb5Subsounds(
            ReadOnlySpan<byte> sampleHeadersSpan,
            ReadOnlySpan<byte> nameTableSpan,
            long fsbOffsetInContainer,
            long actualFsbLength,
            long audioDataStartRel,
            uint dataSize,
            int currentFsbIndex,
            uint numSamples,
            UnityAudioCodec codec,
            bool isEncrypted,
            bool wasDecryptedWithKey,
            FmodFsbCipherMode decryptedCipherMode,
            string? decryptedKeyProfileName,
            List<FmodSubsoundInfo> subsounds,
            List<string> diagnostics,
            ExternalResourceLimits limits)
        {
            string[] names = ParseFsb5NameTable(nameTableSpan, (int)numSamples);
            var parsedHeaders = new List<ParsedSampleHeader>((int)numSamples);
            int pos = 0;
            int headersEnd = sampleHeadersSpan.Length;

            for (int i = 0; i < numSamples; i++)
            {
                if (pos + 8 > headersEnd)
                {
                    diagnostics.Add($"FSB5 block #{currentFsbIndex} truncated at sample header {i}.");
                    break;
                }

                ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(sampleHeadersSpan.Slice(pos, 8));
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
                uint? vorbisSetupCrc = null;
                byte[]? dspCoeffChunk = null;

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

                        uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(sampleHeadersSpan.Slice(pos, 4));
                        pos += 4;
                        moreChunks = (rawChunk & 1u) == 1u;
                        uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                        uint chunkType = (rawChunk >> 25) & 0x7Fu;
                        if (chunkSize > (uint)(headersEnd - pos))
                        {
                            diagnostics.Add($"FSB5 block #{currentFsbIndex} chunk {chunkType} exceeds sample headers section.");
                            break;
                        }

                        var chunkSpan = sampleHeadersSpan.Slice(pos, (int)chunkSize);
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
                            vorbisSetupCrc = crc;
                            hasVorbisSetup = Fsb5VorbisCodebookTable.TryGetSetupHeader(crc, out _);
                        }
                        else if (chunkType == Fsb5ChunkDspCoeff && chunkSpan.Length > 0)
                        {
                            dspCoeffChunk = chunkSpan.ToArray();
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
                    hasVorbisSetup,
                    vorbisSetupCrc,
                    dspCoeffChunk));
            }

            long audioDataEndRel = Math.Min(actualFsbLength, audioDataStartRel + dataSize);
            for (int i = 0; i < parsedHeaders.Count; i++)
            {
                var entry = parsedHeaders[i];
                long sampleStartRel = audioDataStartRel + entry.DataOffset;
                long nextSampleStartRel = (i + 1 < parsedHeaders.Count)
                    ? audioDataStartRel + parsedHeaders[i + 1].DataOffset
                    : audioDataEndRel;

                long payloadSize = nextSampleStartRel > sampleStartRel && sampleStartRel <= audioDataEndRel
                    ? Math.Min(nextSampleStartRel, audioDataEndRel) - sampleStartRel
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
                        : $"FSB5 codec '{FormatCodecName(codec)}' requires an external codec decoder; raw extraction and metadata inspection are available.";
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
                    FsbOffsetInContainer = (int)Math.Min(fsbOffsetInContainer, int.MaxValue),
                    FsbLength = (int)Math.Min(actualFsbLength, int.MaxValue),
                    FsbOffsetInContainerLong = fsbOffsetInContainer,
                    FsbLengthLong = actualFsbLength,
                    SampleDataOffsetInContainer = fsbOffsetInContainer + sampleStartRel,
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
                    WasDecryptedWithKey = wasDecryptedWithKey,
                    DecryptedCipherMode = decryptedCipherMode,
                    DecryptedKeyProfileName = decryptedKeyProfileName,
                    PayloadSizeBytes = payloadSize,
                    VorbisSetupCrc = entry.VorbisSetupCrc,
                    DspCoeffChunkData = entry.DspCoeffChunkData,
                    Diagnostic = subDiag
                });
            }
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

        private static void WriteWavHeader(Span<byte> header, int channels, int sampleRate, uint dataSize, uint riffSize)
        {
            header[0] = (byte)'R';
            header[1] = (byte)'I';
            header[2] = (byte)'F';
            header[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), riffSize);
            header[8] = (byte)'W';
            header[9] = (byte)'A';
            header[10] = (byte)'V';
            header[11] = (byte)'E';

            header[12] = (byte)'f';
            header[13] = (byte)'m';
            header[14] = (byte)'t';
            header[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(34, 2), 16);

            header[36] = (byte)'d';
            header[37] = (byte)'a';
            header[38] = (byte)'t';
            header[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(40, 4), dataSize);
        }

        private static void WriteWavSmplChunk(Span<byte> span, uint loopStartSample, uint loopEndSample, int sampleRate)
        {
            span.Clear();
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 60u);
            uint samplePeriodNs = sampleRate > 0
                ? (uint)Math.Clamp((long)Math.Round(1_000_000_000.0 / sampleRate), 1L, uint.MaxValue)
                : 22676u;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);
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

    /// <summary>
    /// Standard FMOD Studio / FSB5 XOR decryption helper supporting bit-reversed key XOR
    /// (BitReverse8(key[i % keyLen])), bit-reversed data XOR, and plain XOR modes,
    /// with strict FSB5 header validation.
    /// </summary>
    public static class FmodFsb5Cipher
    {
        private static class BitReverseHolder
        {
            internal static readonly byte[] Table = BuildBitReverseTable();
        }

        public static byte BitReverse8(byte value) => BitReverseHolder.Table[value];

        public static void EncryptInPlace(
            Span<byte> data,
            ReadOnlySpan<byte> keyBytes,
            FmodFsbCipherMode mode = FmodFsbCipherMode.BitReversedKeyXor,
            long baseOffset = 0)
        {
            if (keyBytes.Length == 0)
            {
                throw new ArgumentException("FMOD FSB5 encryption key must not be empty.", nameof(keyBytes));
            }

            int keyLen = keyBytes.Length;
            long pos = baseOffset % keyLen;
            if (pos < 0)
            {
                pos += keyLen;
            }

            int keyIdx = (int)pos;
            var rev = BitReverseHolder.Table;

            if (mode == FmodFsbCipherMode.PlainXor)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= keyBytes[keyIdx];
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
            else if (mode == FmodFsbCipherMode.BitReversedDataXor)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] = rev[(byte)(data[i] ^ keyBytes[keyIdx])];
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= rev[keyBytes[keyIdx]];
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
        }

        public static void DecryptInPlace(
            Span<byte> data,
            ReadOnlySpan<byte> keyBytes,
            FmodFsbCipherMode mode = FmodFsbCipherMode.BitReversedKeyXor,
            long baseOffset = 0)
        {
            if (keyBytes.Length == 0)
            {
                throw new ArgumentException("FMOD FSB5 decryption key must not be empty.", nameof(keyBytes));
            }

            int keyLen = keyBytes.Length;
            long pos = baseOffset % keyLen;
            if (pos < 0)
            {
                pos += keyLen;
            }

            int keyIdx = (int)pos;
            var rev = BitReverseHolder.Table;

            if (mode == FmodFsbCipherMode.PlainXor)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= keyBytes[keyIdx];
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
            else if (mode == FmodFsbCipherMode.BitReversedDataXor)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] = (byte)(rev[data[i]] ^ keyBytes[keyIdx]);
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= rev[keyBytes[keyIdx]];
                    if (++keyIdx == keyLen)
                    {
                        keyIdx = 0;
                    }
                }
            }
        }

        public static byte[] EncryptBytes(
            ReadOnlySpan<byte> plainFsb5,
            ReadOnlySpan<byte> keyBytes,
            FmodFsbCipherMode mode = FmodFsbCipherMode.BitReversedKeyXor)
        {
            byte[] copy = plainFsb5.ToArray();
            EncryptInPlace(copy, keyBytes, mode, baseOffset: 0);
            return copy;
        }

        public static byte[] DecryptBytes(
            ReadOnlySpan<byte> encryptedFsb5,
            ReadOnlySpan<byte> keyBytes,
            FmodFsbCipherMode mode = FmodFsbCipherMode.BitReversedKeyXor)
        {
            byte[] copy = encryptedFsb5.ToArray();
            DecryptInPlace(copy, keyBytes, mode, baseOffset: 0);
            return copy;
        }

        public static bool TryValidateDecryptedFsb5Header(
            ReadOnlySpan<byte> decryptedHeader,
            long availableBlockLength,
            out string? error)
        {
            error = null;
            if (decryptedHeader.Length < 60 || !FmodBankParser.HasFsb5Signature(decryptedHeader))
            {
                error = "Decrypted bytes do not begin with 'FSB5' magic.";
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(4, 4));
            if (version > 1u)
            {
                error = $"Decrypted FSB5 version ({version}) is invalid.";
                return false;
            }

            uint headerSize = version == 0u ? 64u : 60u;
            if (availableBlockLength < headerSize)
            {
                error = "Available encrypted block is smaller than FSB5 header size.";
                return false;
            }

            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(8, 4));
            uint sampleHeadersSize = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(12, 4));
            uint nameTableSize = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(16, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(20, 4));
            uint mode = BinaryPrimitives.ReadUInt32LittleEndian(decryptedHeader.Slice(24, 4));

            if (numSamples == 0u || numSamples > 1_000_000u)
            {
                error = $"Decrypted FSB5 sample count ({numSamples}) is out of valid range.";
                return false;
            }

            if (sampleHeadersSize < (ulong)numSamples * 8UL)
            {
                error = $"Decrypted FSB5 sample headers size ({sampleHeadersSize}) is too small for {numSamples} samples.";
                return false;
            }

            if (mode < 1u || mode > 17u)
            {
                error = $"Decrypted FSB5 codec mode ({mode}) is not a valid FSB5 audio format.";
                return false;
            }

            long metadataEnd = (long)headerSize + sampleHeadersSize + nameTableSize;
            if (metadataEnd > availableBlockLength)
            {
                error = $"Decrypted FSB5 table sizes ({metadataEnd} bytes) exceed available block length ({availableBlockLength} bytes).";
                return false;
            }

            long totalDeclared = metadataEnd + dataSize;
            if (totalDeclared > availableBlockLength)
            {
                error = $"Decrypted FSB5 total length ({totalDeclared} bytes) exceeds available block length ({availableBlockLength} bytes).";
                return false;
            }

            return true;
        }

        public static bool TryMatchKey(
            ReadOnlySpan<byte> encryptedPrefix,
            long availableBlockLength,
            IReadOnlyList<FmodFsbKeyProfile> profiles,
            out FmodFsbKeyProfile? matchedProfile,
            out byte[]? matchedKeyBytes,
            out FmodFsbCipherMode resolvedMode,
            out string? error)
        {
            matchedProfile = null;
            matchedKeyBytes = null;
            resolvedMode = FmodFsbCipherMode.Auto;
            error = null;

            if (encryptedPrefix.Length < 60)
            {
                error = "Encrypted FSB5 block is shorter than the 60-byte FSB5 header.";
                return false;
            }

            Span<byte> trial = stackalloc byte[64];
            int probeLen = Math.Min(64, encryptedPrefix.Length);
            string? lastErr = null;

            for (int i = 0; i < profiles.Count; i++)
            {
                var profile = profiles[i];
                if (!profile.TryResolveKeyBytes(out byte[] keyBytes, out string? keyErr))
                {
                    lastErr = keyErr;
                    continue;
                }

                ReadOnlySpan<FmodFsbCipherMode> modes = profile.CipherMode == FmodFsbCipherMode.Auto
                    ? new[] { FmodFsbCipherMode.BitReversedKeyXor, FmodFsbCipherMode.BitReversedDataXor, FmodFsbCipherMode.PlainXor }
                    : new[] { profile.CipherMode };

                for (int m = 0; m < modes.Length; m++)
                {
                    encryptedPrefix.Slice(0, probeLen).CopyTo(trial);
                    DecryptInPlace(trial.Slice(0, probeLen), keyBytes, modes[m], baseOffset: 0);
                    if (TryValidateDecryptedFsb5Header(trial.Slice(0, probeLen), availableBlockLength, out string? valErr))
                    {
                        matchedProfile = profile;
                        matchedKeyBytes = keyBytes;
                        resolvedMode = modes[m];
                        return true;
                    }

                    lastErr = valErr;
                }
            }

            error = lastErr ?? "No FMOD key profile matched the encrypted FSB5 header.";
            return false;
        }

        private static byte[] BuildBitReverseTable()
        {
            var table = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                int b = i;
                int rev = 0;
                for (int bit = 0; bit < 8; bit++)
                {
                    rev = (rev << 1) | (b & 1);
                    b >>= 1;
                }

                table[i] = (byte)rev;
            }

            return table;
        }
    }

    public sealed class FmodSubsoundPcmStream : IAudioPcmStream
    {
        private const int PcmScratchBytes = 65520;

        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly UnityAudioCodec _codec;
        private readonly long _sampleDataOffset;
        private readonly long _payloadSize;
        private readonly int _sourceChannels;
        private readonly int _outputChannels;
        private readonly bool _downmixToStereo;
        private readonly int _sampleRate;
        private readonly long _totalFrames;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;
        private readonly int _bytesPerSample;
        private readonly int _framesPerBlock;
        private readonly int _encodedBlockBytes;
        private readonly short[]? _dspCoeffs;
        private readonly short[]? _gcYn1;
        private readonly short[]? _gcYn2;

        private byte[]? _inputScratch;
        private short[]? _blockPcm;
        private int _blockFrameOffset;
        private int _blockFrameCount;
        private long _nextBlockIndex;
        private long _positionFrames;
        private bool _disposed;

        private FmodSubsoundPcmStream(
            Stream stream,
            bool leaveOpen,
            UnityAudioCodec codec,
            long sampleDataOffset,
            long payloadSize,
            int sourceChannels,
            int outputChannels,
            bool downmixToStereo,
            int sampleRate,
            long totalFrames,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame,
            int bytesPerSample,
            int framesPerBlock,
            int encodedBlockBytes,
            short[]? dspCoeffs)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _codec = codec;
            _sampleDataOffset = sampleDataOffset;
            _payloadSize = payloadSize;
            _sourceChannels = sourceChannels;
            _outputChannels = outputChannels;
            _downmixToStereo = downmixToStereo;
            _sampleRate = sampleRate;
            _totalFrames = totalFrames;
            _hasLoop = hasLoop;
            _loopStartFrame = loopStartFrame;
            _loopEndFrame = loopEndFrame;
            _bytesPerSample = bytesPerSample;
            _framesPerBlock = framesPerBlock;
            _encodedBlockBytes = encodedBlockBytes;
            _dspCoeffs = dspCoeffs;

            if (codec == UnityAudioCodec.Gcadpcm)
            {
                _gcYn1 = new short[sourceChannels];
                _gcYn2 = new short[sourceChannels];
            }

            int inRent = framesPerBlock > 0 ? Math.Max(encodedBlockBytes, 64) : Math.Max(PcmScratchBytes, sourceChannels * Math.Max(1, bytesPerSample));
            _inputScratch = ArrayPool<byte>.Shared.Rent(inRent);
            if (framesPerBlock > 0)
            {
                _blockPcm = ArrayPool<short>.Shared.Rent(framesPerBlock * sourceChannels);
            }

            if (_stream.CanSeek)
            {
                _stream.Position = _sampleDataOffset;
            }
        }

        public int SampleRate => _sampleRate;
        public int Channels => _outputChannels;
        public long TotalFrames => _totalFrames;
        public long PositionFrames => _positionFrames;
        public bool CanSeek => !_disposed && _stream.CanSeek;
        public bool HasLoop => _hasLoop;
        public long LoopStartFrame => _loopStartFrame;
        public long LoopEndFrame => _loopEndFrame;

        public static bool TryOpen(
            Stream containerStream,
            FmodSubsoundInfo subsound,
            bool leaveOpen,
            out IAudioPcmStream? pcmStream,
            out string? error,
            byte[]? fsbDecryptionKey = null,
            FmodFsbCipherMode cipherMode = FmodFsbCipherMode.Auto,
            double? maxDurationSeconds = null,
            bool downmixToStereo = false,
            CancellationToken cancellationToken = default)
        {
            pcmStream = null;
            error = null;

            if (containerStream == null)
            {
                error = "FMOD container stream cannot be null.";
                return false;
            }

            if (subsound == null)
            {
                error = "FMOD subsound metadata cannot be null.";
                return FailOpen(containerStream, leaveOpen);
            }

            if (!containerStream.CanRead || !containerStream.CanSeek)
            {
                error = "FMOD subsound streaming requires a readable and seekable input stream.";
                return FailOpen(containerStream, leaveOpen);
            }

            if (subsound.IsEncrypted)
            {
                error = $"FMOD subsound '{subsound.Name}' is encrypted; decryption/protection bypass is not performed.";
                return FailOpen(containerStream, leaveOpen);
            }

            long fsbOffset = subsound.FsbOffsetInContainerLong > 0 || subsound.FsbOffsetInContainer == 0
                ? subsound.FsbOffsetInContainerLong
                : subsound.FsbOffsetInContainer;
            long fsbLength = subsound.FsbLengthLong > 0
                ? subsound.FsbLengthLong
                : subsound.FsbLength;

            if (fsbOffset < 0 || fsbLength < 60 || fsbOffset + fsbLength > containerStream.Length)
            {
                error = $"FMOD subsound '{subsound.Name}' has invalid embedded FSB5 bounds.";
                return FailOpen(containerStream, leaveOpen);
            }

            if (subsound.WasDecryptedWithKey)
            {
                if (fsbDecryptionKey == null || fsbDecryptionKey.Length == 0)
                {
                    error = $"FMOD subsound '{subsound.Name}' belongs to an encrypted FSB5 block; supply matching FMOD decryption key.";
                    return FailOpen(containerStream, leaveOpen);
                }

                FmodFsbCipherMode activeMode = cipherMode != FmodFsbCipherMode.Auto
                    ? cipherMode
                    : (subsound.DecryptedCipherMode != FmodFsbCipherMode.Auto ? subsound.DecryptedCipherMode : FmodFsbCipherMode.BitReversedKeyXor);

                var decryptedStream = new FmodXorDecryptingStream(
                    containerStream,
                    fsbOffset,
                    fsbLength,
                    fsbDecryptionKey,
                    activeMode,
                    leaveOpen);

                Span<byte> checkHdr = stackalloc byte[64];
                int checkRead = FmodBankParser.ReadExactOrEofInternal(decryptedStream, checkHdr.Slice(0, (int)Math.Min(64L, fsbLength)));
                if (!FmodFsb5Cipher.TryValidateDecryptedFsb5Header(checkHdr.Slice(0, checkRead), fsbLength, out string? hdrErr))
                {
                    decryptedStream.Dispose();
                    error = $"FMOD FSB5 decryption failed: {hdrErr}";
                    return false;
                }

                long relSampleOff = subsound.SampleDataOffsetInContainer >= fsbOffset
                    ? subsound.SampleDataOffsetInContainer - fsbOffset
                    : -1L;

                var decryptedSubsound = new FmodSubsoundInfo
                {
                    Id = subsound.Id,
                    Name = subsound.Name,
                    FsbIndex = subsound.FsbIndex,
                    SubsoundIndex = subsound.SubsoundIndex,
                    FsbOffsetInContainer = 0,
                    FsbLength = (int)Math.Min(fsbLength, int.MaxValue),
                    FsbOffsetInContainerLong = 0L,
                    FsbLengthLong = fsbLength,
                    SampleDataOffsetInContainer = relSampleOff,
                    Codec = subsound.Codec,
                    CodecName = subsound.CodecName,
                    Channels = subsound.Channels,
                    SampleRate = subsound.SampleRate,
                    SampleCount = subsound.SampleCount,
                    DurationSeconds = subsound.DurationSeconds,
                    HasLoop = subsound.HasLoop,
                    LoopStartSample = subsound.LoopStartSample,
                    LoopEndSample = subsound.LoopEndSample,
                    IsEncrypted = false,
                    IsDecodable = subsound.IsDecodable,
                    WasDecryptedWithKey = false,
                    PayloadSizeBytes = subsound.PayloadSizeBytes,
                    VorbisSetupCrc = subsound.VorbisSetupCrc,
                    DspCoeffChunkData = subsound.DspCoeffChunkData,
                    Diagnostic = subsound.Diagnostic
                };

                return TryOpen(
                    decryptedStream,
                    decryptedSubsound,
                    leaveOpen: false,
                    out pcmStream,
                    out error,
                    fsbDecryptionKey: null,
                    cipherMode: FmodFsbCipherMode.Auto,
                    maxDurationSeconds: maxDurationSeconds,
                    downmixToStereo: downmixToStereo,
                    cancellationToken: cancellationToken);
            }

            long sampleDataOffset = subsound.SampleDataOffsetInContainer;
            long payloadSize = subsound.PayloadSizeBytes;
            uint? vorbisSetupCrc = subsound.VorbisSetupCrc;
            byte[]? dspCoeffData = subsound.DspCoeffChunkData;

            if (sampleDataOffset < 0
                || payloadSize <= 0
                || (subsound.Codec == UnityAudioCodec.Vorbis && !vorbisSetupCrc.HasValue)
                || (subsound.Codec == UnityAudioCodec.Gcadpcm && (dspCoeffData == null || dspCoeffData.Length < 2)))
            {
                if (!FmodBankParser.ResolveSubsoundBoundsInternal(
                    containerStream,
                    fsbOffset,
                    fsbLength,
                    subsound.SubsoundIndex,
                    out sampleDataOffset,
                    out payloadSize,
                    out uint? resolvedVorbisCrc,
                    out byte[]? resolvedDspCoeff))
                {
                    error = $"FMOD subsound '{subsound.Name}' payload offset could not be resolved inside FSB5 block.";
                    return FailOpen(containerStream, leaveOpen);
                }

                vorbisSetupCrc ??= resolvedVorbisCrc;
                dspCoeffData ??= resolvedDspCoeff;
            }

            if (sampleDataOffset < 0 || payloadSize <= 0 || sampleDataOffset + payloadSize > containerStream.Length)
            {
                error = $"FMOD subsound '{subsound.Name}' sample data bounds exceed container length.";
                return FailOpen(containerStream, leaveOpen);
            }

            if (subsound.Channels <= 0 || subsound.Channels > 16 || subsound.SampleRate <= 0)
            {
                error = $"FMOD subsound '{subsound.Name}' has invalid audio format ({subsound.Channels} ch, {subsound.SampleRate} Hz).";
                return FailOpen(containerStream, leaveOpen);
            }

            if (subsound.Codec == UnityAudioCodec.Vorbis)
            {
                if (!vorbisSetupCrc.HasValue || payloadSize > int.MaxValue)
                {
                    error = $"FMOD Vorbis subsound '{subsound.Name}' is missing setup codebook CRC or exceeds buffer bounds.";
                    return FailOpen(containerStream, leaveOpen);
                }

                var meta = new UnityAudioSampleMetadata
                {
                    HasAnyChunks = true,
                    FrequencyId = (uint)subsound.SampleRate,
                    NumChannels = subsound.Channels,
                    IsStereo = subsound.Channels == 2,
                    SampleCount = subsound.SampleCount,
                    DataOffset = 0u
                };
                byte[] crcBytes = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, vorbisSetupCrc.Value);
                meta.Chunks.Add(new UnityAudioChunk(FmodBankParser.ChunkTypeVorbisDataId, crcBytes));

                if (subsound.HasLoop && subsound.LoopStartSample.HasValue && subsound.LoopEndSample.HasValue)
                {
                    byte[] loopBytes = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(loopBytes.AsSpan(0, 4), subsound.LoopStartSample.Value);
                    BinaryPrimitives.WriteUInt32LittleEndian(loopBytes.AsSpan(4, 4), subsound.LoopEndSample.Value);
                    meta.Chunks.Add(new UnityAudioChunk(FmodBankParser.ChunkTypeLoopId, loopBytes));
                }

                double? effectiveMaxDuration = maxDurationSeconds.HasValue
                    && double.IsFinite(maxDurationSeconds.Value)
                    && maxDurationSeconds.Value > 0d
                    && maxDurationSeconds.Value < double.MaxValue
                    ? maxDurationSeconds.Value
                    : null;

                string tempOggPath = MediaTempFiles.CreateUniquePath(
                    AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                    "assetstudio_fmodvorb_",
                    ".ogg");
                byte[] payloadBuf = ArrayPool<byte>.Shared.Rent((int)payloadSize);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    containerStream.Position = sampleDataOffset;
                    int got = FmodBankParser.ReadExactOrEofInternal(containerStream, payloadBuf.AsSpan(0, (int)payloadSize));
                    if (got < 4)
                    {
                        MediaTempFiles.TryDeleteNow(tempOggPath);
                        error = $"FMOD Vorbis subsound '{subsound.Name}' payload is truncated.";
                        return FailOpen(containerStream, leaveOpen);
                    }

                    bool ok;
                    using (var tempFs = new FileStream(tempOggPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                    {
                        ok = Fsb5VorbisReconstructor.ReconstructOggToStream(
                            meta,
                            payloadBuf.AsSpan(0, got),
                            tempFs,
                            effectiveMaxDuration,
                            cancellationToken);
                    }

                    if (!ok)
                    {
                        MediaTempFiles.TryDeleteNow(tempOggPath);
                        error = $"FMOD Vorbis subsound '{subsound.Name}' could not be reconstructed to Ogg Vorbis.";
                        return FailOpen(containerStream, leaveOpen);
                    }

                    if (!FFmpegAudioPcmStream.TryOpen(tempOggPath, out FFmpegAudioPcmStream? ffmpegStream, out string? ffError, downmixToStereo, audioStreamIndex: 0)
                        || ffmpegStream == null)
                    {
                        MediaTempFiles.TryDeleteNow(tempOggPath);
                        error = ffError ?? "Failed to open reconstructed FMOD Vorbis stream with FFmpeg.";
                        return FailOpen(containerStream, leaveOpen);
                    }

                    if (!leaveOpen)
                    {
                        containerStream.Dispose();
                    }

                    bool hasVorbisLoop = subsound.HasLoop && subsound.LoopStartSample.HasValue && subsound.LoopEndSample.HasValue;
                    pcmStream = new FmodTempFilePcmStream(
                        ffmpegStream,
                        tempOggPath,
                        hasVorbisLoop,
                        hasVorbisLoop ? subsound.LoopStartSample!.Value : 0L,
                        hasVorbisLoop ? subsound.LoopEndSample!.Value : 0L);
                    return true;
                }
                catch
                {
                    MediaTempFiles.TryDeleteNow(tempOggPath);
                    if (!leaveOpen)
                    {
                        containerStream.Dispose();
                    }
                    throw;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(payloadBuf);
                }
            }

            if (!FmodBankParser.IsWavDecodableCodec(subsound.Codec))
            {
                error = $"FMOD codec '{subsound.CodecName}' is not decodable by the managed streaming decoder.";
                return FailOpen(containerStream, leaveOpen);
            }

            int channels = subsound.Channels;
            int bytesPerSample = 0;
            int framesPerBlock = 0;
            int encodedBlockBytes = 0;
            long totalFrames;
            short[]? dspCoeffs = null;

            switch (subsound.Codec)
            {
                case UnityAudioCodec.Pcm8:
                case UnityAudioCodec.Pcm16:
                case UnityAudioCodec.Pcm24:
                case UnityAudioCodec.Pcm32:
                case UnityAudioCodec.PcmFloat:
                    bytesPerSample = subsound.Codec switch
                    {
                        UnityAudioCodec.Pcm8 => 1,
                        UnityAudioCodec.Pcm16 => 2,
                        UnityAudioCodec.Pcm24 => 3,
                        _ => 4
                    };
                    long physicalFrames = payloadSize / (channels * bytesPerSample);
                    totalFrames = subsound.SampleCount > 0 ? Math.Min(subsound.SampleCount, physicalFrames) : physicalFrames;
                    break;

                case UnityAudioCodec.ImaAdpcm:
                    framesPerBlock = 64;
                    encodedBlockBytes = 36 * channels;
                    long imaBlocks = (payloadSize + encodedBlockBytes - 1L) / encodedBlockBytes;
                    totalFrames = subsound.SampleCount > 0 ? Math.Min(subsound.SampleCount, imaBlocks * 64L) : (payloadSize / encodedBlockBytes) * 64L;
                    break;

                case UnityAudioCodec.Fadpcm:
                    framesPerBlock = 256;
                    encodedBlockBytes = 140 * channels;
                    long fadBlocks = payloadSize / encodedBlockBytes;
                    if (fadBlocks <= 0)
                    {
                        error = $"FMOD FADPCM subsound '{subsound.Name}' contains no complete frames.";
                        return FailOpen(containerStream, leaveOpen);
                    }
                    totalFrames = subsound.SampleCount > 0 ? Math.Min(subsound.SampleCount, fadBlocks * 256L) : fadBlocks * 256L;
                    break;

                case UnityAudioCodec.Gcadpcm:
                    if (dspCoeffData == null || dspCoeffData.Length < 2)
                    {
                        error = $"FMOD GCADPCM subsound '{subsound.Name}' is missing DSP coefficient data.";
                        return FailOpen(containerStream, leaveOpen);
                    }
                    framesPerBlock = 14;
                    encodedBlockBytes = 8 * channels;
                    long gcBlocks = (payloadSize + encodedBlockBytes - 1L) / encodedBlockBytes;
                    totalFrames = subsound.SampleCount > 0 ? Math.Min(subsound.SampleCount, gcBlocks * 14L) : (payloadSize / encodedBlockBytes) * 14L;
                    dspCoeffs = FmodBankParser.ParseDspCoefficientsFlat(dspCoeffData, channels);
                    break;

                default:
                    error = $"FMOD codec '{subsound.CodecName}' is not supported.";
                    return FailOpen(containerStream, leaveOpen);
            }

            if (totalFrames <= 0)
            {
                error = $"FMOD subsound '{subsound.Name}' contains zero audio frames.";
                return FailOpen(containerStream, leaveOpen);
            }

            bool hasLoop = subsound.HasLoop
                && subsound.LoopStartSample.HasValue
                && subsound.LoopEndSample.HasValue
                && subsound.LoopEndSample.Value >= subsound.LoopStartSample.Value
                && subsound.LoopStartSample.Value < totalFrames;
            long loopStart = hasLoop ? subsound.LoopStartSample!.Value : 0L;
            long loopEnd = hasLoop ? Math.Min(subsound.LoopEndSample!.Value, totalFrames - 1L) : 0L;

            bool doDownmix = downmixToStereo && channels > 2;
            int outputChannels = doDownmix ? 2 : channels;

            pcmStream = new FmodSubsoundPcmStream(
                containerStream,
                leaveOpen,
                subsound.Codec,
                sampleDataOffset,
                payloadSize,
                channels,
                outputChannels,
                doDownmix,
                subsound.SampleRate,
                totalFrames,
                hasLoop,
                loopStart,
                loopEnd,
                bytesPerSample,
                framesPerBlock,
                encodedBlockBytes,
                dspCoeffs);
            return true;
        }

        public int ReadFrames(Span<short> interleavedPcm16)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int maxFrames = interleavedPcm16.Length / _outputChannels;
            if (maxFrames <= 0 || _positionFrames >= _totalFrames)
            {
                return 0;
            }

            int remainingCaller = (int)Math.Min(maxFrames, _totalFrames - _positionFrames);
            if (_framesPerBlock == 0)
            {
                return ReadPcmFrames(interleavedPcm16, remainingCaller);
            }

            int framesWritten = 0;
            short[] blockBuf = _blockPcm!;
            while (framesWritten < remainingCaller && _positionFrames < _totalFrames)
            {
                if (_blockFrameOffset < _blockFrameCount)
                {
                    int available = _blockFrameCount - _blockFrameOffset;
                    int take = Math.Min(available, remainingCaller - framesWritten);
                    WriteOutputFrames(
                        blockBuf.AsSpan(_blockFrameOffset * _sourceChannels, take * _sourceChannels),
                        take,
                        interleavedPcm16.Slice(framesWritten * _outputChannels, take * _outputChannels));
                    _blockFrameOffset += take;
                    framesWritten += take;
                    _positionFrames += take;
                    continue;
                }

                if (!DecodeNextBlock())
                {
                    break;
                }
            }

            return framesWritten;
        }

        public bool TrySeekFrame(long frameIndex)
        {
            if (_disposed || !_stream.CanSeek || frameIndex < 0)
            {
                return false;
            }

            long target = Math.Min(frameIndex, _totalFrames);
            if (_framesPerBlock == 0)
            {
                int srcFrameBytes = _sourceChannels * _bytesPerSample;
                _stream.Position = _sampleDataOffset + target * srcFrameBytes;
                _positionFrames = target;
                return true;
            }

            long targetBlock = target / _framesPerBlock;
            int offsetInBlock = (int)(target % _framesPerBlock);

            if (target >= _totalFrames)
            {
                _blockFrameOffset = 0;
                _blockFrameCount = 0;
                _nextBlockIndex = targetBlock;
                _positionFrames = _totalFrames;
                return true;
            }

            if (_codec == UnityAudioCodec.Gcadpcm)
            {
                long currentBlockIndex = _nextBlockIndex > 0 ? _nextBlockIndex - 1 : -1;
                if (targetBlock == currentBlockIndex && offsetInBlock < _blockFrameCount)
                {
                    _blockFrameOffset = offsetInBlock;
                    _positionFrames = target;
                    return true;
                }

                if (targetBlock < _nextBlockIndex)
                {
                    Array.Clear(_gcYn1!, 0, _gcYn1!.Length);
                    Array.Clear(_gcYn2!, 0, _gcYn2!.Length);
                    _nextBlockIndex = 0;
                    _positionFrames = 0;
                }

                _blockFrameOffset = 0;
                _blockFrameCount = 0;
                while (_nextBlockIndex <= targetBlock)
                {
                    if (!DecodeNextBlock())
                    {
                        return false;
                    }
                }

                _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
                _positionFrames = target;
                return true;
            }

            _nextBlockIndex = targetBlock;
            _blockFrameOffset = 0;
            _blockFrameCount = 0;
            if (!DecodeNextBlock())
            {
                return false;
            }

            _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
            _positionFrames = target;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            byte[]? inScratch = _inputScratch;
            _inputScratch = null;
            if (inScratch != null)
            {
                ArrayPool<byte>.Shared.Return(inScratch);
            }

            short[]? blockPcm = _blockPcm;
            _blockPcm = null;
            if (blockPcm != null)
            {
                ArrayPool<short>.Shared.Return(blockPcm);
            }

            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }

        private int ReadPcmFrames(Span<short> destination, int framesTarget)
        {
            int srcFrameBytes = _sourceChannels * _bytesPerSample;
            byte[] scratch = _inputScratch!;
            int maxScratchFrames = Math.Max(1, scratch.Length / srcFrameBytes);
            int totalRead = 0;
            short[]? tempMulti = _downmixToStereo ? ArrayPool<short>.Shared.Rent(maxScratchFrames * _sourceChannels) : null;
            try
            {
                while (totalRead < framesTarget)
                {
                    int chunkFrames = Math.Min(framesTarget - totalRead, maxScratchFrames);
                    int bytesToRead = chunkFrames * srcFrameBytes;
                    int bytesRead = FmodBankParser.ReadExactOrEofInternal(_stream, scratch.AsSpan(0, bytesToRead));
                    int actualFrames = bytesRead / srcFrameBytes;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    int samples = actualFrames * _sourceChannels;
                    ReadOnlySpan<byte> src = scratch.AsSpan(0, actualFrames * srcFrameBytes);
                    Span<short> dst = _downmixToStereo
                        ? tempMulti!.AsSpan(0, samples)
                        : destination.Slice(totalRead * _outputChannels, samples);

                    if (_codec == UnityAudioCodec.Pcm16 && BitConverter.IsLittleEndian)
                    {
                        src.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(dst));
                    }
                    else if (_codec == UnityAudioCodec.Pcm16)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2));
                        }
                    }
                    else if (_codec == UnityAudioCodec.Pcm8)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            dst[i] = (short)((src[i] - 128) * 256);
                        }
                    }
                    else if (_codec == UnityAudioCodec.Pcm24)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            int off = i * 3;
                            dst[i] = (short)(src[off + 1] | (src[off + 2] << 8));
                        }
                    }
                    else if (_codec == UnityAudioCodec.Pcm32)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            dst[i] = (short)(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)) >> 16);
                        }
                    }
                    else if (_codec == UnityAudioCodec.PcmFloat)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            float f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)));
                            short pcm = 0;
                            if (!float.IsNaN(f))
                            {
                                float clamped = Math.Clamp(f, -1f, 1f);
                                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                                pcm = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                            }
                            dst[i] = pcm;
                        }
                    }

                    if (_downmixToStereo)
                    {
                        DownmixInterleavedToStereo(dst, actualFrames, _sourceChannels, destination.Slice(totalRead * 2, actualFrames * 2));
                    }

                    totalRead += actualFrames;
                    _positionFrames += actualFrames;
                    if (bytesRead < bytesToRead)
                    {
                        break;
                    }
                }

                return totalRead;
            }
            finally
            {
                if (tempMulti != null)
                {
                    ArrayPool<short>.Shared.Return(tempMulti);
                }
            }
        }

        private bool DecodeNextBlock()
        {
            long blockBaseFrame = _nextBlockIndex * _framesPerBlock;
            if (blockBaseFrame >= _totalFrames)
            {
                return false;
            }

            long relOffset = _nextBlockIndex * _encodedBlockBytes;
            if (relOffset >= _payloadSize)
            {
                return false;
            }

            int toRead = (int)Math.Min(_encodedBlockBytes, _payloadSize - relOffset);
            _stream.Position = _sampleDataOffset + relOffset;
            byte[] scratch = _inputScratch!;
            int got = FmodBankParser.ReadExactOrEofInternal(_stream, scratch.AsSpan(0, toRead));
            if (got <= 0)
            {
                return false;
            }

            int framesInBlock = (int)Math.Min(_framesPerBlock, _totalFrames - blockBaseFrame);
            short[] outBuf = _blockPcm!;
            outBuf.AsSpan(0, framesInBlock * _sourceChannels).Clear();
            ReadOnlySpan<byte> block = scratch.AsSpan(0, got);

            if (_codec == UnityAudioCodec.ImaAdpcm)
            {
                DecodeImaBlock(block, framesInBlock, outBuf);
            }
            else if (_codec == UnityAudioCodec.Fadpcm)
            {
                if (got < _encodedBlockBytes)
                {
                    return false;
                }
                DecodeFadpcmGroup(block, framesInBlock, outBuf);
            }
            else if (_codec == UnityAudioCodec.Gcadpcm)
            {
                DecodeGcadpcmFrame(block, framesInBlock, outBuf);
            }
            else
            {
                return false;
            }

            _nextBlockIndex++;
            _blockFrameOffset = 0;
            _blockFrameCount = framesInBlock;
            return true;
        }

        private void DecodeImaBlock(ReadOnlySpan<byte> block, int framesInBlock, short[] outBuf)
        {
            if (_sourceChannels == 1)
            {
                if (block.Length < 3)
                {
                    return;
                }

                int h = (short)(block[0] | (block[1] << 8));
                int si = Math.Clamp((int)block[2], 0, 88);
                outBuf[0] = (short)h;

                for (int k = 1; k < framesInBlock; k++)
                {
                    int byteOff = 4 + (k - 1) / 2;
                    if (byteOff >= block.Length)
                    {
                        break;
                    }

                    byte packed = block[byteOff];
                    int nibble = ((k - 1) & 1) == 1 ? ((packed >> 4) & 0x0F) : (packed & 0x0F);
                    h = FmodBankParser.StepImaAdpcmInternal(nibble, h, ref si);
                    outBuf[k] = (short)h;
                }

                return;
            }

            int headerBytes = 4 * _sourceChannels;
            Span<int> hist = stackalloc int[_sourceChannels];
            Span<int> stepIndex = stackalloc int[_sourceChannels];
            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                int hOff = 4 * ch;
                if (hOff + 2 < block.Length)
                {
                    hist[ch] = (short)(block[hOff] | (block[hOff + 1] << 8));
                    stepIndex[ch] = Math.Clamp((int)block[hOff + 2], 0, 88);
                }
                else
                {
                    hist[ch] = 0;
                    stepIndex[ch] = 0;
                }

                outBuf[ch] = (short)hist[ch];
            }

            for (int k = 1; k < framesInBlock; k++)
            {
                int groupOffset = headerBytes + headerBytes * ((k - 1) / 8);
                int byteInWord = ((k - 1) % 8) / 2;
                bool highNibble = ((k - 1) & 1) == 1;

                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    int byteOff = groupOffset + 4 * ch + byteInWord;
                    if (byteOff < block.Length)
                    {
                        byte packed = block[byteOff];
                        int nibble = highNibble ? ((packed >> 4) & 0x0F) : (packed & 0x0F);
                        int si = stepIndex[ch];
                        hist[ch] = FmodBankParser.StepImaAdpcmInternal(nibble, hist[ch], ref si);
                        stepIndex[ch] = si;
                        outBuf[k * _sourceChannels + ch] = (short)hist[ch];
                    }
                }
            }
        }

        private void DecodeFadpcmGroup(ReadOnlySpan<byte> group, int framesInGroup, short[] outBuf)
        {
            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                int blockStart = ch * 140;
                uint num3 = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart, 4));
                uint num4 = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart + 4, 4));
                int prev1 = BinaryPrimitives.ReadInt16LittleEndian(group.Slice(blockStart + 8, 2));
                int prev2 = BinaryPrimitives.ReadInt16LittleEndian(group.Slice(blockStart + 10, 2));

                int sampleInCh = 0;
                for (int j = 0; j < 8 && sampleInCh < framesInGroup; j++)
                {
                    int coefIndex = (int)((num3 >> (j * 4)) & 0xF) % 7;
                    int scale = (int)((num4 >> (j * 4)) & 0xF);
                    int coef1 = FmodBankParser.GetFadpcmCoef(coefIndex, 0);
                    int coef2 = FmodBankParser.GetFadpcmCoef(coefIndex, 1);
                    int shift = 22 - scale;

                    for (int k = 0; k < 4 && sampleInCh < framesInGroup; k++)
                    {
                        uint packedNibbles = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart + 12 + 16 * j + 4 * k, 4));
                        for (int l = 0; l < 8 && sampleInCh < framesInGroup; l++)
                        {
                            int nibble = (int)((packedNibbles >> (l * 4)) & 0xF);
                            int sampleVal = (nibble << 28) >> shift;
                            int predicted = Math.Clamp((sampleVal - prev2 * coef2 + prev1 * coef1) >> 6, short.MinValue, short.MaxValue);
                            short finalSample = (short)predicted;
                            outBuf[sampleInCh * _sourceChannels + ch] = finalSample;
                            prev2 = prev1;
                            prev1 = finalSample;
                            sampleInCh++;
                        }
                    }
                }
            }
        }

        private void DecodeGcadpcmFrame(ReadOnlySpan<byte> frame, int framesInGroup, short[] outBuf)
        {
            short[] coeffs = _dspCoeffs!;
            short[] yn1 = _gcYn1!;
            short[] yn2 = _gcYn2!;

            for (int c = 0; c < _sourceChannels; c++)
            {
                int blockStart = c * 8;
                if (blockStart >= frame.Length)
                {
                    break;
                }

                byte header = frame[blockStart];
                int scale = 1 << (header & 0xF);
                int coefIndex = header >> 4;
                int coeffBase = c * 16 + coefIndex * 2;
                if (coeffBase + 1 >= coeffs.Length)
                {
                    continue;
                }

                short coef1 = coeffs[coeffBase];
                short coef2 = coeffs[coeffBase + 1];

                for (int s = 0; s < framesInGroup; s++)
                {
                    int byteOff = blockStart + 1 + s / 2;
                    if (byteOff >= frame.Length)
                    {
                        break;
                    }

                    byte b = frame[byteOff];
                    int nibble = (s & 1) == 0 ? ((b >> 4) & 0xF) : (b & 0xF);
                    if (nibble >= 8) nibble -= 16;

                    int sampleVal = (nibble * scale) << 11;
                    int predicted = Math.Clamp((sampleVal + 1024 + coef1 * yn1[c] + coef2 * yn2[c]) >> 11, short.MinValue, short.MaxValue);
                    short finalSample = (short)predicted;
                    yn2[c] = yn1[c];
                    yn1[c] = finalSample;
                    outBuf[s * _sourceChannels + c] = finalSample;
                }
            }
        }

        private void WriteOutputFrames(ReadOnlySpan<short> source, int frameCount, Span<short> destination)
        {
            if (!_downmixToStereo)
            {
                source.Slice(0, frameCount * _sourceChannels).CopyTo(destination.Slice(0, frameCount * _sourceChannels));
                return;
            }

            DownmixInterleavedToStereo(source, frameCount, _sourceChannels, destination);
        }

        private static void DownmixInterleavedToStereo(ReadOnlySpan<short> source, int frameCount, int sourceChannels, Span<short> destination)
        {
            float leftNorm = ComputeDownmixNorm(sourceChannels, isLeft: true);
            float rightNorm = ComputeDownmixNorm(sourceChannels, isLeft: false);
            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * sourceChannels;
                float left = 0f;
                float right = 0f;
                for (int ch = 0; ch < sourceChannels; ch++)
                {
                    float s = source[baseIdx + ch] / 32768f;
                    if (ch == 0) left += s;
                    else if (ch == 1) right += s;
                    else if (ch == 2 && sourceChannels != 4)
                    {
                        left += s * 0.70710677f;
                        right += s * 0.70710677f;
                    }
                    else if (ch == 3 && sourceChannels >= 5) continue;
                    else if ((ch & 1) == 0) left += s * 0.70710677f;
                    else right += s * 0.70710677f;
                }

                destination[f * 2] = FloatToInt16(left * leftNorm);
                destination[f * 2 + 1] = FloatToInt16(right * rightNorm);
            }
        }

        private static float ComputeDownmixNorm(int channels, bool isLeft)
        {
            float weight = 1f;
            for (int ch = 2; ch < channels; ch++)
            {
                if (ch == 2 && channels != 4) weight += 0.70710677f;
                else if (ch == 3 && channels >= 5) continue;
                else if (isLeft && (ch & 1) == 0) weight += 0.70710677f;
                else if (!isLeft && (ch & 1) == 1) weight += 0.70710677f;
            }

            return weight > 1f ? 1f / weight : 1f;
        }

        private static short FloatToInt16(float value)
        {
            if (float.IsNaN(value))
            {
                return 0;
            }

            float clamped = Math.Clamp(value, -1f, 1f);
            float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
            return (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
        }

        private static bool FailOpen(Stream stream, bool leaveOpen)
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }

            return false;
        }
    }

    internal sealed class FmodTempFilePcmStream : IAudioPcmStream
    {
        private IAudioPcmStream? _inner;
        private readonly string _tempPath;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;
        private bool _disposed;

        public FmodTempFilePcmStream(
            IAudioPcmStream inner,
            string tempPath,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame)
        {
            _inner = inner;
            _tempPath = tempPath;
            _hasLoop = hasLoop && loopEndFrame >= loopStartFrame;
            _loopStartFrame = _hasLoop ? loopStartFrame : 0L;
            _loopEndFrame = _hasLoop ? loopEndFrame : 0L;
        }

        public int SampleRate => _inner?.SampleRate ?? 0;
        public int Channels => _inner?.Channels ?? 0;
        public long TotalFrames => _inner?.TotalFrames ?? 0;
        public long PositionFrames => _inner?.PositionFrames ?? 0;
        public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
        public bool HasLoop => _hasLoop;
        public long LoopStartFrame => _loopStartFrame;
        public long LoopEndFrame => _loopEndFrame;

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
            try
            {
                inner?.Dispose();
            }
            finally
            {
                MediaTempFiles.TryDeleteNow(_tempPath);
            }
        }
    }

    internal sealed class FmodXorDecryptingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _baseOffset;
        private readonly long _length;
        private readonly byte[] _keyBytes;
        private readonly FmodFsbCipherMode _mode;
        private readonly bool _leaveOpen;
        private long _position;
        private bool _disposed;

        public FmodXorDecryptingStream(
            Stream inner,
            long baseOffset,
            long length,
            byte[] keyBytes,
            FmodFsbCipherMode mode,
            bool leaveOpen = true)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _baseOffset = baseOffset;
            _length = length;
            _keyBytes = keyBytes ?? throw new ArgumentNullException(nameof(keyBytes));
            _mode = mode;
            _leaveOpen = leaveOpen;
            _position = 0;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (value < 0 || value > _length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long remaining = _length - _position;
            if (remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            _inner.Position = _baseOffset + _position;
            int read = _inner.Read(buffer.Slice(0, toRead));
            if (read <= 0)
            {
                return 0;
            }

            FmodFsb5Cipher.DecryptInPlace(buffer.Slice(0, read), _keyBytes, _mode, baseOffset: _position);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (next < 0 || next > _length)
            {
                throw new IOException("Seek position is outside encrypted FSB5 stream bounds.");
            }

            _position = next;
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing && !_leaveOpen)
                {
                    _inner.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
