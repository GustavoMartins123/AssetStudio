#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public enum WwiseWemCodec : ushort
    {
        Unknown = 0x0000,
        Pcm = 0x0001,
        MsAdpcm = 0x0002,
        IeeeFloat = 0x0003,
        ImaAdpcm = 0x0011,
        XboxImaAdpcm = 0x0069,
        Xma = 0x0165,
        Xma2 = 0x0166,
        OpusWem = 0x3039,
        OpusNx = 0x3040,
        Opus = 0x3041,
        WwiseImaAdpcm = 0x8311,
        Aac = 0xAAC0,
        DspAdpcm = 0xFFF0,
        Atrac9 = 0xFFFB,
        Hevag = 0xFFFC,
        Extensible = 0xFFFE,
        Vorbis = 0xFFFF
    }

    public sealed class WwiseWemInfo
    {
        public bool IsValid { get; init; }
        public ushort FormatTag { get; init; }
        public WwiseWemCodec Codec { get; init; }
        public string CodecName { get; init; } = string.Empty;
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public int BitsPerSample { get; init; }
        public ushort BlockAlign { get; init; }
        public uint AvgBytesPerSec { get; init; }
        public long SampleCount { get; init; }
        public double DurationSeconds { get; init; }
        public bool HasLoop { get; init; }
        public uint? LoopStartSample { get; init; }
        public uint? LoopEndSample { get; init; }
        public bool HasVorbChunk { get; init; }
        public bool HasJunkChunk { get; init; }
        public bool HasAkdChunk { get; init; }
        public bool HasSeekChunk { get; init; }
        public bool HasXma2Chunk { get; init; }
        public WwiseOpusPacketFraming OpusFraming { get; init; }
        public ushort OpusPreSkip { get; init; }
        public int OpusPacketCount { get; init; }
        public ushort Xma2NumStreams { get; init; }
        public uint Xma2BytesPerBlock { get; init; }
        public ushort Xma2BlockCount { get; init; }
        public int Xma2PacketCount { get; init; }
        public byte Xma2EncoderVersion { get; init; }
        public bool IsEncrypted { get; init; }
        public bool IsDecodable { get; init; }
        public int DataOffset { get; init; }
        public int DataLength { get; init; }
        public long DataOffsetLong { get; init; }
        public long DataLengthLong { get; init; }
        public IReadOnlyList<string> ChunkIds { get; init; } = Array.Empty<string>();
        public string? Diagnostic { get; init; }
    }

    public sealed class WwiseDecodeOutput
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

    public sealed class WwiseStreamDecodeResult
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

    public static class WwiseWemParser
    {
        private const int StreamBufferSize = 64 * 1024;

        private static class ImaAdpcmTables
        {
            internal static readonly int[] StepTable = new int[89]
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

            internal static readonly int[] IndexTable = new int[16]
            {
                -1, -1, -1, -1, 2, 4, 6, 8,
                -1, -1, -1, -1, 2, 4, 6, 8
            };
        }

        // Physical ceiling only: the decoded PCM16 samples plus the 44-byte WAV header and an optional smpl
        // chunk must fit in a single managed byte array. Decoded size is always proportional to the payload
        // actually present in the file, so long legitimate tracks are never rejected by an arbitrary cap.
        private const long MaxDecodedSamples = (0x7FFFFFC7L - 44L - 1024L) / 2L;

        public static bool HasRiffWaveSignature(ReadOnlySpan<byte> header)
        {
            return header.Length >= 12
                && header[0] == (byte)'R'
                && header[1] == (byte)'I'
                && header[2] == (byte)'F'
                && (header[3] == (byte)'F' || header[3] == (byte)'X')
                && header[8] == (byte)'W'
                && header[9] == (byte)'A'
                && header[10] == (byte)'V'
                && header[11] == (byte)'E';
        }

        private static ushort ReadU16(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);

        private static uint ReadU32(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);

        private static int ReadI32(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span);

        private static void WriteU32(Span<byte> span, uint value, bool littleEndian)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(span, value);
            }
        }

        private static bool LooksLikeAsciiFourCc(ReadOnlySpan<byte> tag)
        {
            if (tag.Length < 4) return false;
            for (int i = 0; i < 4; i++)
            {
                if (tag[i] < 0x20 || tag[i] > 0x7E) return false;
            }
            return true;
        }

        /// <summary>
        /// Streams WEM container metadata directly from a seekable <see cref="Stream"/> without
        /// buffering the audio <c>data</c> chunk into RAM.
        /// </summary>
        public static WwiseWemInfo Parse(
            Stream stream,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise WEM streaming parser requires a readable and seekable stream.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            long streamLength = stream.Length;
            limits.EnsureWithinSizeLimit(streamLength, "Wwise WEM");

            stream.Position = 0;
            Span<byte> riffHeader = stackalloc byte[12];
            int hdrRead = ReadExactOrEof(stream, riffHeader);
            if (hdrRead < 12 || !HasRiffWaveSignature(riffHeader))
            {
                return new WwiseWemInfo
                {
                    IsValid = false,
                    Diagnostic = "Input does not start with a RIFF/WAVE header."
                };
            }

            bool littleEndian = riffHeader[3] == (byte)'F';
            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            uint avgBytesPerSec = 0;
            ushort blockAlign = 0;
            int bitsPerSample = 0;
            bool hasFmt = false;
            byte[]? fmtPayloadBytes = null;
            byte[]? vorbPayloadBytes = null;
            byte[]? smplPayloadBytes = null;

            long dataOffset = 0;
            long dataLength = 0;
            bool hasData = false;

            bool hasLoop = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            bool hasVorb = false;
            bool hasJunk = false;
            bool hasAkd = false;
            bool hasSeek = false;
            bool hasXma2 = false;
            uint vorbSampleCount = 0;

            var chunkIds = new List<string>();
            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> peekPad = stackalloc byte[9];
            long pos = 12;

            while (pos + 8 <= streamLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Position = pos;
                if (ReadExactOrEof(stream, chunkHdr) < 8)
                {
                    break;
                }

                string fourCc = Encoding.ASCII.GetString(chunkHdr.Slice(0, 4));
                uint chunkSize = ReadU32(chunkHdr.Slice(4, 4), littleEndian);
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(streamLength - payloadStart))
                {
                    break;
                }

                long payloadLen = chunkSize;
                chunkIds.Add(fourCc);

                if (fourCc == "fmt " && payloadLen >= 16 && payloadLen <= int.MaxValue)
                {
                    byte[] buf = new byte[(int)payloadLen];
                    if (ReadExactOrEof(stream, buf) == buf.Length)
                    {
                        fmtPayloadBytes = buf;
                        formatTag = ReadU16(buf.AsSpan(0, 2), littleEndian);
                        channels = ReadU16(buf.AsSpan(2, 2), littleEndian);
                        sampleRate = ReadI32(buf.AsSpan(4, 4), littleEndian);
                        avgBytesPerSec = ReadU32(buf.AsSpan(8, 4), littleEndian);
                        blockAlign = ReadU16(buf.AsSpan(12, 2), littleEndian);
                        bitsPerSample = ReadU16(buf.AsSpan(14, 2), littleEndian);
                        hasFmt = true;

                        if (formatTag == (ushort)WwiseWemCodec.Vorbis && buf.Length >= 28 && vorbSampleCount == 0)
                        {
                            vorbSampleCount = ReadU32(buf.AsSpan(24, 4), littleEndian);
                        }
                    }
                }
                else if (fourCc == "data")
                {
                    dataOffset = payloadStart;
                    dataLength = payloadLen;
                    hasData = true;
                }
                else if (fourCc == "smpl" && payloadLen >= 36 && payloadLen <= int.MaxValue)
                {
                    byte[] buf = new byte[(int)payloadLen];
                    if (ReadExactOrEof(stream, buf) == buf.Length)
                    {
                        smplPayloadBytes = buf;
                        uint numLoops = ReadU32(buf.AsSpan(28, 4), littleEndian);
                        if (numLoops > 0 && buf.Length >= 60)
                        {
                            hasLoop = true;
                            loopStart = ReadU32(buf.AsSpan(44, 4), littleEndian);
                            loopEnd = ReadU32(buf.AsSpan(48, 4), littleEndian);
                        }
                    }
                }
                else if (fourCc == "vorb")
                {
                    hasVorb = true;
                    if (payloadLen >= 4 && payloadLen <= int.MaxValue)
                    {
                        byte[] buf = new byte[(int)payloadLen];
                        if (ReadExactOrEof(stream, buf) == buf.Length)
                        {
                            vorbPayloadBytes = buf;
                            vorbSampleCount = ReadU32(buf.AsSpan(0, 4), littleEndian);
                        }
                    }
                }
                else if (fourCc == "JUNK")
                {
                    hasJunk = true;
                }
                else if (fourCc == "akd ")
                {
                    hasAkd = true;
                }
                else if (fourCc == "seek")
                {
                    hasSeek = true;
                }
                else if (fourCc == "XMA2")
                {
                    hasXma2 = true;
                }

                long nextPos = payloadStart + payloadLen;
                if ((payloadLen & 1L) == 1L && nextPos < streamLength)
                {
                    stream.Position = nextPos;
                    int peekLen = (int)Math.Min(9L, streamLength - nextPos);
                    int got = ReadExactOrEof(stream, peekPad.Slice(0, peekLen));
                    bool unpaddedLooksLikeTag = got >= 8 && LooksLikeAsciiFourCc(peekPad.Slice(0, 4));
                    bool paddedLooksLikeTag = got >= 9 && peekPad[0] == 0 && LooksLikeAsciiFourCc(peekPad.Slice(1, 4));
                    if (!unpaddedLooksLikeTag && paddedLooksLikeTag)
                    {
                        nextPos++;
                    }
                }

                if (nextPos > streamLength || nextPos <= pos)
                {
                    break;
                }
                pos = nextPos;
            }

            if (!hasFmt || channels <= 0 || sampleRate <= 0)
            {
                return new WwiseWemInfo
                {
                    IsValid = false,
                    ChunkIds = chunkIds,
                    Diagnostic = "WEM container is missing a valid 'fmt ' chunk."
                };
            }

            var codec = ResolveCodec(formatTag);
            long sampleCount = EstimateSampleCount(codec, channels, bitsPerSample, blockAlign, dataLength, vorbSampleCount, avgBytesPerSec, sampleRate);
            double duration = sampleRate > 0 ? (double)sampleCount / sampleRate : 0.0;

            WwiseOpusPacketFraming opusFraming = WwiseOpusPacketFraming.Unknown;
            ushort opusPreSkip = 0;
            int opusPacketCount = 0;
            ushort xma2NumStreams = 0;
            uint xma2BytesPerBlock = 0;
            ushort xma2BlockCount = 0;
            int xma2PacketCount = 0;
            byte xma2EncoderVersion = 0;

            bool isDecodable;
            string? diagnostic = null;
            if (!hasData)
            {
                isDecodable = false;
                diagnostic = "WEM container does not contain a 'data' chunk.";
            }
            else if (codec == WwiseWemCodec.Vorbis)
            {
                var vorbisInspect = InspectVorbisFromStream(
                    stream,
                    littleEndian,
                    fmtPayloadBytes,
                    vorbPayloadBytes,
                    smplPayloadBytes,
                    dataOffset,
                    dataLength);
                isDecodable = vorbisInspect.IsDecodable;
                if (!isDecodable)
                {
                    diagnostic = vorbisInspect.Diagnostic
                        ?? "WWISE_VORBIS stream cannot be decoded by the managed Wwise Vorbis reconstructor.";
                }
            }
            else if (WwiseOpusExtractor.IsOpusFormatTag(formatTag))
            {
                var opusInfo = WwiseOpusExtractor.Inspect(stream, cancellationToken);
                opusFraming = opusInfo.Framing;
                opusPreSkip = opusInfo.PreSkip;
                opusPacketCount = opusInfo.PacketCount;
                if (opusInfo.SampleCount > 0)
                {
                    sampleCount = opusInfo.SampleCount;
                    duration = opusInfo.SampleRate > 0 ? (double)sampleCount / opusInfo.SampleRate : duration;
                }
                if (opusInfo.HasLoop && !hasLoop)
                {
                    hasLoop = true;
                    loopStart = opusInfo.LoopStartSample;
                    loopEnd = opusInfo.LoopEndSample;
                }
                isDecodable = opusInfo.IsValid && opusInfo.Framing != WwiseOpusPacketFraming.Unknown;
                if (!isDecodable)
                {
                    diagnostic = opusInfo.Diagnostic
                        ?? "Wwise Opus stream could not be validated for lossless OggOpus repacking.";
                }
            }
            else if (WwiseXma2Extractor.IsXmaFormatTag(formatTag) || hasXma2)
            {
                var xmaInfo = WwiseXma2Extractor.Inspect(stream, cancellationToken);
                if (xmaInfo.IsValid)
                {
                    if (xmaInfo.Channels > 0) channels = xmaInfo.Channels;
                    if (xmaInfo.SampleRate > 0) sampleRate = xmaInfo.SampleRate;
                    if (xmaInfo.SamplesEncoded > 0) sampleCount = xmaInfo.SamplesEncoded;
                    if (xmaInfo.DurationSeconds > 0) duration = xmaInfo.DurationSeconds;
                    if (xmaInfo.HasLoop && !hasLoop)
                    {
                        hasLoop = true;
                        loopStart = xmaInfo.LoopStartSample;
                        loopEnd = xmaInfo.LoopEndSample;
                    }
                    xma2NumStreams = xmaInfo.NumStreams;
                    xma2BytesPerBlock = xmaInfo.BytesPerBlock;
                    xma2BlockCount = xmaInfo.BlockCount;
                    xma2PacketCount = xmaInfo.TotalPackets;
                    xma2EncoderVersion = xmaInfo.EncoderVersion;
                }

                if (xmaInfo.IsValid && WwiseXma2PcmDecoder.HasDecodableFrameBitstream(stream, xmaInfo, out string? xmaPcmDiag))
                {
                    isDecodable = true;
                    diagnostic = null;
                }
                else
                {
                    isDecodable = false;
                    diagnostic = xmaInfo.Diagnostic
                        ?? $"WEM codec '{FormatCodecName(codec, formatTag)}' (0x{formatTag:X4}) supports lossless RIFF-XMA2 extraction but not PCM decoding.";
                }
            }
            else
            {
                isDecodable = IsDecodableCodec(codec, bitsPerSample, blockAlign, channels);
                if (!isDecodable)
                {
                    diagnostic = $"WEM codec '{FormatCodecName(codec, formatTag)}' (0x{formatTag:X4}) is inspected for metadata only and is not decoded by the managed PCM/ADPCM/Vorbis/Opus decoder.";
                }
            }

            limits.EnsureWithinDurationLimit(duration, "Wwise WEM");

            return new WwiseWemInfo
            {
                IsValid = true,
                FormatTag = formatTag,
                Codec = codec,
                CodecName = FormatCodecName(codec, formatTag),
                Channels = channels,
                SampleRate = sampleRate,
                BitsPerSample = bitsPerSample,
                BlockAlign = blockAlign,
                AvgBytesPerSec = avgBytesPerSec,
                SampleCount = sampleCount,
                DurationSeconds = Math.Round(duration, 6),
                HasLoop = hasLoop,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd,
                HasVorbChunk = hasVorb,
                HasJunkChunk = hasJunk,
                HasAkdChunk = hasAkd,
                HasSeekChunk = hasSeek,
                HasXma2Chunk = hasXma2,
                OpusFraming = opusFraming,
                OpusPreSkip = opusPreSkip,
                OpusPacketCount = opusPacketCount,
                Xma2NumStreams = xma2NumStreams,
                Xma2BytesPerBlock = xma2BytesPerBlock,
                Xma2BlockCount = xma2BlockCount,
                Xma2PacketCount = xma2PacketCount,
                Xma2EncoderVersion = xma2EncoderVersion,
                IsEncrypted = false,
                IsDecodable = isDecodable,
                DataOffset = (int)Math.Min(dataOffset, int.MaxValue),
                DataLength = (int)Math.Min(dataLength, int.MaxValue),
                DataOffsetLong = dataOffset,
                DataLengthLong = dataLength,
                ChunkIds = chunkIds,
                Diagnostic = diagnostic
            };
        }

        private static WwiseVorbisInspectionResult InspectVorbisFromStream(
            Stream stream,
            bool littleEndian,
            byte[]? fmtPayload,
            byte[]? vorbPayload,
            byte[]? smplPayload,
            long dataOffset,
            long dataLength)
        {
            if (fmtPayload == null || dataLength <= 0)
            {
                return new WwiseVorbisInspectionResult
                {
                    IsValid = false,
                    IsDecodable = false,
                    Diagnostic = "WWISE_VORBIS stream is missing required fmt or data chunks."
                };
            }

            // Determine minimal data prefix needed to inspect setup packet + first audio packet without buffering a huge WEM.
            long dataPrefixLen = Math.Min(dataLength, 64L * 1024L);
            uint firstAudioHint = 0;
            if (vorbPayload != null && vorbPayload.Length >= 0x1C)
            {
                firstAudioHint = ReadU32(vorbPayload.AsSpan(0x18, 4), littleEndian);
            }
            else if (fmtPayload.Length == 0x42)
            {
                firstAudioHint = ReadU32(fmtPayload.AsSpan(0x18 + 0x14, 4), littleEndian);
            }

            if (firstAudioHint > 0 && firstAudioHint < (ulong)dataLength)
            {
                dataPrefixLen = Math.Min(dataLength, Math.Max(dataPrefixLen, (long)firstAudioHint + 4096L));
            }

            if (dataPrefixLen > 16L * 1024L * 1024L)
            {
                dataPrefixLen = Math.Min(dataLength, 16L * 1024L * 1024L);
            }

            int probeDataLen = (int)dataPrefixLen;
            long totalBodyLong = 4L
                + 8L + fmtPayload.Length
                + (vorbPayload != null ? 8L + vorbPayload.Length : 0L)
                + (smplPayload != null ? 8L + smplPayload.Length : 0L)
                + 8L + probeDataLen;
            if (totalBodyLong + 8L > int.MaxValue)
            {
                return new WwiseVorbisInspectionResult
                {
                    IsValid = false,
                    IsDecodable = false,
                    Diagnostic = "WWISE_VORBIS header chunks exceed single inspection buffer bounds."
                };
            }

            int totalBody = (int)totalBodyLong;

            byte[] probeWem = ArrayPool<byte>.Shared.Rent(8 + totalBody);
            try
            {
                var span = probeWem.AsSpan(0, 8 + totalBody);
                span[0] = (byte)'R';
                span[1] = (byte)'I';
                span[2] = (byte)'F';
                span[3] = littleEndian ? (byte)'F' : (byte)'X';
                WriteU32(span.Slice(4, 4), (uint)totalBody, littleEndian);
                span[8] = (byte)'W';
                span[9] = (byte)'A';
                span[10] = (byte)'V';
                span[11] = (byte)'E';

                int cursor = 12;
                WriteChunk(span, ref cursor, "fmt ", fmtPayload, littleEndian);
                if (vorbPayload != null)
                {
                    WriteChunk(span, ref cursor, "vorb", vorbPayload, littleEndian);
                }
                if (smplPayload != null)
                {
                    WriteChunk(span, ref cursor, "smpl", smplPayload, littleEndian);
                }

                span[cursor] = (byte)'d';
                span[cursor + 1] = (byte)'a';
                span[cursor + 2] = (byte)'t';
                span[cursor + 3] = (byte)'a';
                WriteU32(span.Slice(cursor + 4, 4), (uint)probeDataLen, littleEndian);
                cursor += 8;

                stream.Position = dataOffset;
                int got = ReadExactOrEof(stream, span.Slice(cursor, probeDataLen));
                if (got < probeDataLen)
                {
                    return new WwiseVorbisInspectionResult
                    {
                        IsValid = false,
                        IsDecodable = false,
                        Diagnostic = "WWISE_VORBIS stream data chunk is truncated."
                    };
                }

                return WwiseVorbisDecoder.Inspect(span);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(probeWem);
            }
        }

        private static void WriteChunk(Span<byte> dst, ref int cursor, string fourCc, byte[] payload, bool littleEndian)
        {
            dst[cursor] = (byte)fourCc[0];
            dst[cursor + 1] = (byte)fourCc[1];
            dst[cursor + 2] = (byte)fourCc[2];
            dst[cursor + 3] = (byte)fourCc[3];
            WriteU32(dst.Slice(cursor + 4, 4), (uint)payload.Length, littleEndian);
            payload.AsSpan().CopyTo(dst.Slice(cursor + 8, payload.Length));
            cursor += 8 + payload.Length;
        }

        public static WwiseWemInfo Parse(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits = null)
        {
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, "Wwise WEM");

            if (!HasRiffWaveSignature(data))
            {
                return new WwiseWemInfo
                {
                    IsValid = false,
                    Diagnostic = "Input does not start with a RIFF/WAVE header."
                };
            }

            using var ms = new MemoryStream(data.ToArray(), writable: false);
            return Parse(ms, limits);
        }

        /// <summary>
        /// Decodes a WEM stream directly to PCM16 WAV for preview/playback, including Wwise Opus
        /// (0x3039/0x3040/0x3041) and Wwise XMA/XMA2 (0x0165/0x0166), using streaming I/O and fail-closed validation.
        /// </summary>
        public static WwiseStreamDecodeResult DecodeToPcmWavStream(
            Stream wemStream,
            Stream outputStream,
            WwiseWemInfo? parsedInfo = null,
            double maxDurationSeconds = 0.0,
            long? maxOutputBytes = null,
            bool injectSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(outputStream);

            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "WEM streaming PCM decode requires a readable and seekable input stream."
                };
            }

            var info = parsedInfo ?? Parse(wemStream, ExternalResourceLimits.Default, cancellationToken);
            if (!info.IsValid)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? "Invalid WEM stream."
                };
            }

            if (info.IsEncrypted)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "WEM stream is encrypted; protection bypass is not performed."
                };
            }

            if (WwiseOpusExtractor.IsOpusFormatTag(info.FormatTag))
            {
                double? maxDur = maxDurationSeconds > 0.0 ? maxDurationSeconds : null;
                var opusPcm = WwiseOpusPcmDecoder.DecodeToWavStream(
                    wemStream,
                    outputStream,
                    maxDurationSeconds: maxDur,
                    maxOutputBytes: maxOutputBytes,
                    embedSmplLoopChunk: injectSmplLoopChunk,
                    cancellationToken: cancellationToken);
                if (!opusPcm.Success)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = opusPcm.Diagnostic ?? "Failed to decode Wwise Opus stream to PCM WAV."
                    };
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = opusPcm.BytesWritten,
                    DecodedSamplesPerChannel = opusPcm.DecodedSamplesPerChannel,
                    SmplChunkWritten = opusPcm.SmplChunkWritten,
                    IsTruncated = opusPcm.IsTruncated,
                    DurationSeconds = opusPcm.DurationSeconds
                };
            }

            if (WwiseXma2Extractor.IsXmaFormatTag(info.FormatTag) || info.HasXma2Chunk)
            {
                if (!info.IsDecodable)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = info.Diagnostic ?? $"WEM codec '{info.CodecName}' does not contain a decodable XMA2 bitstream."
                    };
                }

                double? maxDur = maxDurationSeconds > 0.0 ? maxDurationSeconds : null;
                var xmaPcm = WwiseXma2PcmDecoder.DecodeToWavStream(
                    wemStream,
                    outputStream,
                    maxDurationSeconds: maxDur,
                    maxOutputBytes: maxOutputBytes,
                    embedSmplLoopChunk: injectSmplLoopChunk,
                    cancellationToken: cancellationToken);
                if (!xmaPcm.Success)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = xmaPcm.Diagnostic ?? "Failed to decode Wwise XMA/XMA2 stream to PCM WAV."
                    };
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = xmaPcm.BytesWritten,
                    DecodedSamplesPerChannel = xmaPcm.DecodedSamplesPerChannel,
                    SmplChunkWritten = xmaPcm.SmplChunkWritten,
                    IsTruncated = xmaPcm.IsTruncated,
                    DurationSeconds = xmaPcm.DurationSeconds
                };
            }

            return DecodeToStream(wemStream, outputStream, info, maxDurationSeconds, injectSmplLoopChunk, cancellationToken);
        }

        /// <summary>
        /// Decodes a WEM stream directly into <paramref name="outputStream"/> using pooled chunk buffers
        /// without loading the entire WEM or decoded WAV into RAM.
        /// </summary>
        public static WwiseStreamDecodeResult DecodeToStream(
            Stream wemStream,
            Stream outputStream,
            WwiseWemInfo? parsedInfo = null,
            double maxDurationSeconds = 0.0,
            bool injectSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(outputStream);

            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "WEM streaming decode requires a readable and seekable input stream."
                };
            }

            var info = parsedInfo ?? Parse(wemStream, ExternalResourceLimits.Default, cancellationToken);
            if (!info.IsValid)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? "Invalid WEM stream."
                };
            }

            if (info.IsEncrypted)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "WEM stream is encrypted; protection bypass is not performed."
                };
            }

            if (!info.IsDecodable)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? $"WEM codec '{info.CodecName}' is not decodable."
                };
            }

            if (WwiseOpusExtractor.IsOpusFormatTag(info.FormatTag))
            {
                var opusRes = WwiseOpusExtractor.RepackToOggOpusStream(
                    wemStream,
                    outputStream,
                    writeLoopComments: injectSmplLoopChunk,
                    cancellationToken: cancellationToken);
                if (!opusRes.Success)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = opusRes.Diagnostic ?? "Failed to repack Wwise Opus stream to OggOpus."
                    };
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".opus",
                    OutputFormat = "OPUS",
                    BytesWritten = opusRes.BytesWritten,
                    DecodedSamplesPerChannel = opusRes.TotalGranuleSamples48k,
                    SmplChunkWritten = false,
                    IsTruncated = false,
                    DurationSeconds = opusRes.DurationSeconds
                };
            }

            if (WwiseXma2Extractor.IsXmaFormatTag(info.FormatTag) || info.HasXma2Chunk)
            {
                double? maxDur = maxDurationSeconds > 0.0 ? maxDurationSeconds : null;
                var xmaPcm = WwiseXma2PcmDecoder.DecodeToWavStream(
                    wemStream,
                    outputStream,
                    maxDurationSeconds: maxDur,
                    maxOutputBytes: null,
                    embedSmplLoopChunk: injectSmplLoopChunk,
                    cancellationToken: cancellationToken);
                if (!xmaPcm.Success)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = xmaPcm.Diagnostic ?? "Failed to decode Wwise XMA/XMA2 stream to PCM WAV."
                    };
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = xmaPcm.BytesWritten,
                    DecodedSamplesPerChannel = xmaPcm.DecodedSamplesPerChannel,
                    SmplChunkWritten = xmaPcm.SmplChunkWritten,
                    IsTruncated = xmaPcm.IsTruncated,
                    DurationSeconds = xmaPcm.DurationSeconds
                };
            }

            if (info.Codec == WwiseWemCodec.Vorbis)
            {
                double? maxDur = maxDurationSeconds > 0.0 && double.IsFinite(maxDurationSeconds) ? maxDurationSeconds : null;
                WwiseVorbisDecodeResult vorbisOut;
                long bytesWritten;
                if (outputStream.CanSeek)
                {
                    long startPos = outputStream.Position;
                    vorbisOut = WwiseVorbisDecoder.ReconstructOggToStream(wemStream, outputStream, maxDur, cancellationToken);
                    bytesWritten = outputStream.Position - startPos;
                }
                else
                {
                    using var counting = new CountingWriteStream(outputStream);
                    vorbisOut = WwiseVorbisDecoder.ReconstructOggToStream(wemStream, counting, maxDur, cancellationToken);
                    bytesWritten = counting.BytesWritten;
                }

                if (!vorbisOut.Success)
                {
                    return new WwiseStreamDecodeResult
                    {
                        Success = false,
                        Diagnostic = vorbisOut.Diagnostic ?? "Failed to reconstruct WWISE_VORBIS stream to Ogg Vorbis."
                    };
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".ogg",
                    OutputFormat = "OGG",
                    BytesWritten = bytesWritten,
                    DecodedSamplesPerChannel = vorbisOut.SampleCount,
                    SmplChunkWritten = false,
                    IsTruncated = vorbisOut.IsTruncated,
                    DurationSeconds = vorbisOut.DurationSeconds
                };
            }

            long dataOffset = info.DataOffsetLong > 0 || info.DataOffset == 0 ? info.DataOffsetLong : info.DataOffset;
            long dataLength = info.DataLengthLong > 0 ? info.DataLengthLong : info.DataLength;
            if (dataOffset < 0 || dataLength <= 0 || dataOffset + dataLength > wemStream.Length)
            {
                return new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = "WEM 'data' chunk bounds are invalid."
                };
            }

            return info.Codec switch
            {
                WwiseWemCodec.Pcm => StreamDecodePcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                WwiseWemCodec.IeeeFloat => StreamDecodeFloatToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                WwiseWemCodec.ImaAdpcm => StreamDecodeStandardImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                WwiseWemCodec.WwiseImaAdpcm => StreamDecodeWwiseImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                WwiseWemCodec.XboxImaAdpcm => info.BlockAlign == 0 || info.BlockAlign == info.Channels * 36
                    ? StreamDecodeWwiseImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken)
                    : StreamDecodeStandardImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                WwiseWemCodec.MsAdpcm => info.Channels > 0 && info.BlockAlign == info.Channels * 36
                    ? StreamDecodeWwiseImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken)
                    : StreamDecodeStandardImaAdpcmToWav(wemStream, info, dataOffset, dataLength, outputStream, maxDurationSeconds, injectSmplLoopChunk, cancellationToken),
                _ => new WwiseStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = $"Failed to decode WEM payload for codec '{info.CodecName}'."
                }
            };
        }

        public static WwiseDecodeOutput DecodeToWav(ReadOnlySpan<byte> wemData, WwiseWemInfo? parsedInfo = null)
        {
            return Decode(wemData, parsedInfo, maxDurationSeconds: 0.0);
        }

        public static WwiseDecodeOutput Decode(
            ReadOnlySpan<byte> wemData,
            WwiseWemInfo? parsedInfo = null,
            double maxDurationSeconds = 0.0)
        {
            var info = parsedInfo ?? Parse(wemData);
            if (!info.IsValid)
            {
                return new WwiseDecodeOutput
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? "Invalid WEM stream."
                };
            }

            if (info.IsEncrypted)
            {
                return new WwiseDecodeOutput
                {
                    Success = false,
                    Diagnostic = "WEM stream is encrypted; protection bypass is not performed."
                };
            }

            if (!info.IsDecodable)
            {
                return new WwiseDecodeOutput
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? $"WEM codec '{info.CodecName}' is not decodable."
                };
            }

            if (WwiseOpusExtractor.IsOpusFormatTag(info.FormatTag))
            {
                using var srcMs = new MemoryStream(wemData.ToArray(), writable: false);
                using var dstMs = new MemoryStream();
                var opusRes = WwiseOpusExtractor.RepackToOggOpusStream(srcMs, dstMs, writeLoopComments: true);
                if (!opusRes.Success)
                {
                    return new WwiseDecodeOutput
                    {
                        Success = false,
                        Diagnostic = opusRes.Diagnostic ?? "Failed to repack Wwise Opus stream to OggOpus."
                    };
                }

                return new WwiseDecodeOutput
                {
                    Success = true,
                    Data = dstMs.ToArray(),
                    OutputExtension = ".opus",
                    OutputFormat = "OPUS",
                    SmplChunkWritten = false,
                    IsTruncated = false,
                    DurationSeconds = opusRes.DurationSeconds
                };
            }

            if (WwiseXma2Extractor.IsXmaFormatTag(info.FormatTag) || info.HasXma2Chunk)
            {
                double? maxDur = maxDurationSeconds > 0.0 ? maxDurationSeconds : null;
                var xmaPcm = WwiseXma2PcmDecoder.DecodeToWav(
                    wemData,
                    out byte[] xmaWavBytes,
                    maxDurationSeconds: maxDur,
                    maxOutputBytes: null,
                    embedSmplLoopChunk: true);
                if (!xmaPcm.Success)
                {
                    return new WwiseDecodeOutput
                    {
                        Success = false,
                        Diagnostic = xmaPcm.Diagnostic ?? "Failed to decode Wwise XMA/XMA2 stream to PCM WAV."
                    };
                }

                return new WwiseDecodeOutput
                {
                    Success = true,
                    Data = xmaWavBytes,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    SmplChunkWritten = xmaPcm.SmplChunkWritten,
                    IsTruncated = xmaPcm.IsTruncated,
                    DurationSeconds = xmaPcm.DurationSeconds
                };
            }

            if (info.Codec == WwiseWemCodec.Vorbis)
            {
                var vorbisOut = WwiseVorbisDecoder.ReconstructOgg(wemData, maxDurationSeconds);
                if (!vorbisOut.Success)
                {
                    return new WwiseDecodeOutput
                    {
                        Success = false,
                        Diagnostic = vorbisOut.Diagnostic ?? "Failed to reconstruct WWISE_VORBIS stream to Ogg Vorbis."
                    };
                }

                return new WwiseDecodeOutput
                {
                    Success = true,
                    Data = vorbisOut.OggBytes,
                    OutputExtension = ".ogg",
                    OutputFormat = "OGG",
                    SmplChunkWritten = false,
                    IsTruncated = vorbisOut.IsTruncated,
                    DurationSeconds = vorbisOut.DurationSeconds
                };
            }

            if (info.DataOffset < 0 || info.DataLength <= 0 || (long)info.DataOffset + info.DataLength > wemData.Length)
            {
                return new WwiseDecodeOutput
                {
                    Success = false,
                    Diagnostic = "WEM 'data' chunk bounds are invalid."
                };
            }

            var payload = wemData.Slice(info.DataOffset, info.DataLength);
            short[]? pcm16 = info.Codec switch
            {
                WwiseWemCodec.Pcm => DecodePcmToPcm16(payload, info.BitsPerSample),
                WwiseWemCodec.IeeeFloat => DecodeFloatToPcm16(payload, info.BitsPerSample),
                WwiseWemCodec.ImaAdpcm => DecodeStandardImaAdpcm(payload, info.Channels, info.BlockAlign),
                WwiseWemCodec.WwiseImaAdpcm => DecodeWwiseImaAdpcm(payload, info.Channels, info.BlockAlign),
                WwiseWemCodec.XboxImaAdpcm => info.BlockAlign == 0 || info.BlockAlign == info.Channels * 36
                    ? DecodeWwiseImaAdpcm(payload, info.Channels, info.BlockAlign)
                    : DecodeStandardImaAdpcm(payload, info.Channels, info.BlockAlign),
                WwiseWemCodec.MsAdpcm => DecodeWwiseOrStandardAdpcm(payload, info.Channels, info.BlockAlign),
                _ => null
            };

            if (pcm16 == null || pcm16.Length == 0)
            {
                return new WwiseDecodeOutput
                {
                    Success = false,
                    Diagnostic = $"Failed to decode WEM payload for codec '{info.CodecName}'."
                };
            }

            byte[] wav = BuildPcm16Wav(pcm16, info.SampleRate, info.Channels);
            bool smplWritten = false;
            if (info.HasLoop && info.LoopStartSample.HasValue && info.LoopEndSample.HasValue)
            {
                wav = AudioMetadataExporter.InjectWavSmplChunk(
                    wav,
                    info.LoopStartSample.Value,
                    info.LoopEndSample.Value,
                    info.SampleRate);
                smplWritten = true;
            }

            return new WwiseDecodeOutput
            {
                Success = true,
                Data = wav,
                OutputExtension = ".wav",
                OutputFormat = "WAV",
                SmplChunkWritten = smplWritten,
                DurationSeconds = info.DurationSeconds
            };
        }

        private static WwiseStreamDecodeResult StreamDecodePcmToWav(
            Stream wemStream,
            WwiseWemInfo info,
            long dataOffset,
            long dataLength,
            Stream outputStream,
            double maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int bytesPerSample = info.BitsPerSample switch
            {
                8 => 1,
                16 => 2,
                24 => 3,
                32 => 4,
                _ => 0
            };

            if (bytesPerSample == 0 || info.Channels <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = $"Unsupported PCM bit depth {info.BitsPerSample}." };
            }

            int srcFrameBytes = info.Channels * bytesPerSample;
            long totalFrames = dataLength / srcFrameBytes;
            if (totalFrames <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "WEM PCM payload contains zero frames." };
            }

            long targetFrames = totalFrames;
            bool truncated = false;
            if (maxDurationSeconds > 0.0 && info.SampleRate > 0)
            {
                long cap = (long)Math.Floor(maxDurationSeconds * info.SampleRate);
                if (cap > 0 && cap < targetFrames)
                {
                    targetFrames = cap;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetFrames * info.Channels * 2L;
            bool writeSmpl = injectSmplLoopChunk && !truncated && info.HasLoop && info.LoopStartSample.HasValue && info.LoopEndSample.HasValue;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (36L + pcmOutBytes + smplBytes > uint.MaxValue)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Decoded WEM WAV exceeds 4 GiB RIFF size limit." };
            }

            Span<byte> wavHdr = stackalloc byte[44];
            WriteWavHeader(wavHdr, info.Channels, info.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHdr);

            int framesPerChunk = Math.Max(1, StreamBufferSize / Math.Max(srcFrameBytes, info.Channels * 2));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(framesPerChunk * srcFrameBytes);
            byte[]? outBuf = info.BitsPerSample == 16 ? null : ArrayPool<byte>.Shared.Rent(framesPerChunk * info.Channels * 2);

            try
            {
                wemStream.Position = dataOffset;
                long remainingFrames = targetFrames;

                while (remainingFrames > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batchFrames = (int)Math.Min(remainingFrames, framesPerChunk);
                    int got = ReadExactOrEof(wemStream, inBuf.AsSpan(0, batchFrames * srcFrameBytes));
                    int actualFrames = got / srcFrameBytes;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    if (info.BitsPerSample == 16)
                    {
                        outputStream.Write(inBuf, 0, actualFrames * srcFrameBytes);
                    }
                    else
                    {
                        int totalSamples = actualFrames * info.Channels;
                        var src = inBuf.AsSpan(0, actualFrames * srcFrameBytes);
                        var dst = outBuf!.AsSpan(0, totalSamples * 2);
                        for (int i = 0; i < totalSamples; i++)
                        {
                            int off = i * bytesPerSample;
                            short s = info.BitsPerSample switch
                            {
                                8 => (short)((src[off] - 128) * 256),
                                24 => (short)(src[off + 1] | (src[off + 2] << 8)),
                                32 => (short)(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(off, 4)) >> 16),
                                _ => 0
                            };
                            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), s);
                        }
                        outputStream.Write(outBuf!, 0, totalSamples * 2);
                    }

                    remainingFrames -= actualFrames;
                    if (actualFrames < batchFrames)
                    {
                        break;
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smpl = stackalloc byte[68];
                    WriteWavSmplChunk(smpl, info.LoopStartSample!.Value, info.LoopEndSample!.Value, info.SampleRate);
                    outputStream.Write(smpl);
                }

                long decodedFrames = targetFrames - remainingFrames;
                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedFrames * info.Channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedFrames,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = info.SampleRate > 0 ? Math.Round((double)decodedFrames / info.SampleRate, 6) : 0.0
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

        private static WwiseStreamDecodeResult StreamDecodeFloatToWav(
            Stream wemStream,
            WwiseWemInfo info,
            long dataOffset,
            long dataLength,
            Stream outputStream,
            double maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            if (info.BitsPerSample != 32 || info.Channels <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = $"Unsupported IEEE Float bit depth {info.BitsPerSample}." };
            }

            int srcFrameBytes = info.Channels * 4;
            long totalFrames = dataLength / srcFrameBytes;
            if (totalFrames <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "WEM IEEE Float payload contains zero frames." };
            }

            long targetFrames = totalFrames;
            bool truncated = false;
            if (maxDurationSeconds > 0.0 && info.SampleRate > 0)
            {
                long cap = (long)Math.Floor(maxDurationSeconds * info.SampleRate);
                if (cap > 0 && cap < targetFrames)
                {
                    targetFrames = cap;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetFrames * info.Channels * 2L;
            bool writeSmpl = injectSmplLoopChunk && !truncated && info.HasLoop && info.LoopStartSample.HasValue && info.LoopEndSample.HasValue;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (36L + pcmOutBytes + smplBytes > uint.MaxValue)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Decoded WEM WAV exceeds 4 GiB RIFF size limit." };
            }

            Span<byte> wavHdr = stackalloc byte[44];
            WriteWavHeader(wavHdr, info.Channels, info.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHdr);

            int framesPerChunk = Math.Max(1, StreamBufferSize / srcFrameBytes);
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(framesPerChunk * srcFrameBytes);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(framesPerChunk * info.Channels * 2);

            try
            {
                wemStream.Position = dataOffset;
                long remainingFrames = targetFrames;

                while (remainingFrames > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batchFrames = (int)Math.Min(remainingFrames, framesPerChunk);
                    int got = ReadExactOrEof(wemStream, inBuf.AsSpan(0, batchFrames * srcFrameBytes));
                    int actualFrames = got / srcFrameBytes;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    int totalSamples = actualFrames * info.Channels;
                    var src = inBuf.AsSpan(0, actualFrames * srcFrameBytes);
                    var dst = outBuf.AsSpan(0, totalSamples * 2);
                    for (int i = 0; i < totalSamples; i++)
                    {
                        float sample = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)));
                        short pcm;
                        if (float.IsNaN(sample))
                        {
                            pcm = 0;
                        }
                        else
                        {
                            float clamped = Math.Clamp(sample, -1f, 1f);
                            float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                            pcm = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                        }
                        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), pcm);
                    }

                    outputStream.Write(outBuf, 0, totalSamples * 2);
                    remainingFrames -= actualFrames;
                    if (actualFrames < batchFrames)
                    {
                        break;
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smpl = stackalloc byte[68];
                    WriteWavSmplChunk(smpl, info.LoopStartSample!.Value, info.LoopEndSample!.Value, info.SampleRate);
                    outputStream.Write(smpl);
                }

                long decodedFrames = targetFrames - remainingFrames;
                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedFrames * info.Channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedFrames,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = info.SampleRate > 0 ? Math.Round((double)decodedFrames / info.SampleRate, 6) : 0.0
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        private static WwiseStreamDecodeResult StreamDecodeStandardImaAdpcmToWav(
            Stream wemStream,
            WwiseWemInfo info,
            long dataOffset,
            long dataLength,
            Stream outputStream,
            double maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int channels = info.Channels;
            int blockAlign = info.BlockAlign;
            if (channels <= 0 || channels > 8 || blockAlign < channels * 4)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Invalid IMA-ADPCM channel or blockAlign configuration." };
            }

            long totalBlocks = dataLength / blockAlign;
            if (totalBlocks <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "IMA-ADPCM payload contains zero complete blocks." };
            }

            int dataBytesPerBlock = blockAlign - (4 * channels);
            int samplesPerChannelPerBlock = 1 + (dataBytesPerBlock * 2) / channels;
            long totalFrames = totalBlocks * samplesPerChannelPerBlock;
            long targetFrames = totalFrames;
            bool truncated = false;
            if (maxDurationSeconds > 0.0 && info.SampleRate > 0)
            {
                long cap = (long)Math.Floor(maxDurationSeconds * info.SampleRate);
                if (cap > 0 && cap < targetFrames)
                {
                    targetFrames = cap;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetFrames * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk && !truncated && info.HasLoop && info.LoopStartSample.HasValue && info.LoopEndSample.HasValue;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (36L + pcmOutBytes + smplBytes > uint.MaxValue)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Decoded IMA-ADPCM WAV exceeds 4 GiB RIFF limit." };
            }

            Span<byte> wavHdr = stackalloc byte[44];
            WriteWavHeader(wavHdr, channels, info.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHdr);

            int outBytesPerBlock = samplesPerChannelPerBlock * channels * 2;
            int blocksPerBatch = Math.Max(1, StreamBufferSize / Math.Max(blockAlign, outBytesPerBlock));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * blockAlign);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * outBytesPerBlock);
            Span<int> predictors = stackalloc int[channels];
            Span<int> stepIndices = stackalloc int[channels];

            try
            {
                wemStream.Position = dataOffset;
                long decodedFrames = 0;

                while (decodedFrames < targetFrames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long blocksRemaining = (targetFrames - decodedFrames + samplesPerChannelPerBlock - 1L) / samplesPerChannelPerBlock;
                    int batchBlocks = (int)Math.Min(blocksPerBatch, blocksRemaining);
                    int got = ReadExactOrEof(wemStream, inBuf.AsSpan(0, batchBlocks * blockAlign));
                    int fullBlocks = got / blockAlign;
                    if (fullBlocks <= 0)
                    {
                        break;
                    }

                    int outBytePos = 0;
                    for (int b = 0; b < fullBlocks && decodedFrames < targetFrames; b++)
                    {
                        int blockStart = b * blockAlign;
                        int pos = blockStart;
                        int blockFramesToWrite = (int)Math.Min(samplesPerChannelPerBlock, targetFrames - decodedFrames);
                        int blockOutBase = outBytePos;

                        for (int ch = 0; ch < channels; ch++)
                        {
                            predictors[ch] = BinaryPrimitives.ReadInt16LittleEndian(inBuf.AsSpan(pos, 2));
                            stepIndices[ch] = Math.Clamp((int)inBuf[pos + 2], 0, 88);
                            pos += 4;
                            BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + ch * 2, 2), (short)predictors[ch]);
                        }

                        int frameIdx = 1;
                        int blockEnd = blockStart + blockAlign;
                        while (pos + (4 * channels) <= blockEnd && frameIdx < blockFramesToWrite)
                        {
                            int groupBase = frameIdx;
                            for (int ch = 0; ch < channels; ch++)
                            {
                                int pred = predictors[ch];
                                int si = stepIndices[ch];
                                for (int byteIdx = 0; byteIdx < 4; byteIdx++)
                                {
                                    byte packed = inBuf[pos++];
                                    short s0 = DecodeImaNibble(packed & 0x0F, ref pred, ref si);
                                    short s1 = DecodeImaNibble((packed >> 4) & 0x0F, ref pred, ref si);
                                    int f0 = groupBase + byteIdx * 2;
                                    int f1 = f0 + 1;
                                    if (f0 < blockFramesToWrite)
                                    {
                                        BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + (f0 * channels + ch) * 2, 2), s0);
                                    }
                                    if (f1 < blockFramesToWrite)
                                    {
                                        BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + (f1 * channels + ch) * 2, 2), s1);
                                    }
                                }
                                predictors[ch] = pred;
                                stepIndices[ch] = si;
                            }
                            frameIdx += 8;
                        }

                        outBytePos += blockFramesToWrite * channels * 2;
                        decodedFrames += blockFramesToWrite;
                    }

                    if (outBytePos > 0)
                    {
                        outputStream.Write(outBuf, 0, outBytePos);
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smpl = stackalloc byte[68];
                    WriteWavSmplChunk(smpl, info.LoopStartSample!.Value, info.LoopEndSample!.Value, info.SampleRate);
                    outputStream.Write(smpl);
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedFrames * channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedFrames,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = info.SampleRate > 0 ? Math.Round((double)decodedFrames / info.SampleRate, 6) : 0.0
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        private static WwiseStreamDecodeResult StreamDecodeWwiseImaAdpcmToWav(
            Stream wemStream,
            WwiseWemInfo info,
            long dataOffset,
            long dataLength,
            Stream outputStream,
            double maxDurationSeconds,
            bool injectSmplLoopChunk,
            CancellationToken cancellationToken)
        {
            int channels = info.Channels;
            if (channels <= 0 || channels > 8)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Invalid Wwise IMA-ADPCM channel count." };
            }

            int effectiveBlockAlign = info.BlockAlign >= channels * 36 ? info.BlockAlign : channels * 36;
            int perChannelBlockBytes = effectiveBlockAlign / channels;
            if (perChannelBlockBytes < 8)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Invalid Wwise IMA-ADPCM per-channel block size." };
            }

            long totalBlocks = dataLength / effectiveBlockAlign;
            if (totalBlocks <= 0)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Wwise IMA-ADPCM payload contains zero complete blocks." };
            }

            int samplesPerChannelBlock = (perChannelBlockBytes - 4) * 2;
            long totalFrames = totalBlocks * samplesPerChannelBlock;
            long targetFrames = totalFrames;
            bool truncated = false;
            if (maxDurationSeconds > 0.0 && info.SampleRate > 0)
            {
                long cap = (long)Math.Floor(maxDurationSeconds * info.SampleRate);
                if (cap > 0 && cap < targetFrames)
                {
                    targetFrames = cap;
                    truncated = true;
                }
            }

            long pcmOutBytes = targetFrames * channels * 2L;
            bool writeSmpl = injectSmplLoopChunk && !truncated && info.HasLoop && info.LoopStartSample.HasValue && info.LoopEndSample.HasValue;
            long smplBytes = writeSmpl ? 68L : 0L;
            if (36L + pcmOutBytes + smplBytes > uint.MaxValue)
            {
                return new WwiseStreamDecodeResult { Success = false, Diagnostic = "Decoded Wwise IMA-ADPCM WAV exceeds 4 GiB RIFF limit." };
            }

            Span<byte> wavHdr = stackalloc byte[44];
            WriteWavHeader(wavHdr, channels, info.SampleRate, (uint)pcmOutBytes, (uint)(36L + pcmOutBytes + smplBytes));
            outputStream.Write(wavHdr);

            int outBytesPerBlock = samplesPerChannelBlock * channels * 2;
            int blocksPerBatch = Math.Max(1, StreamBufferSize / Math.Max(effectiveBlockAlign, outBytesPerBlock));
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * effectiveBlockAlign);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(blocksPerBatch * outBytesPerBlock);

            try
            {
                wemStream.Position = dataOffset;
                long decodedFrames = 0;

                while (decodedFrames < targetFrames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long blocksRemaining = (targetFrames - decodedFrames + samplesPerChannelBlock - 1L) / samplesPerChannelBlock;
                    int batchBlocks = (int)Math.Min(blocksPerBatch, blocksRemaining);
                    int got = ReadExactOrEof(wemStream, inBuf.AsSpan(0, batchBlocks * effectiveBlockAlign));
                    int fullBlocks = got / effectiveBlockAlign;
                    if (fullBlocks <= 0)
                    {
                        break;
                    }

                    int outBytePos = 0;
                    for (int b = 0; b < fullBlocks && decodedFrames < targetFrames; b++)
                    {
                        int blockStart = b * effectiveBlockAlign;
                        int blockFramesToWrite = (int)Math.Min(samplesPerChannelBlock, targetFrames - decodedFrames);
                        int blockOutBase = outBytePos;

                        for (int ch = 0; ch < channels; ch++)
                        {
                            int chOffset = blockStart + ch * perChannelBlockBytes;
                            int predictor = BinaryPrimitives.ReadInt16LittleEndian(inBuf.AsSpan(chOffset, 2));
                            int stepIndex = Math.Clamp((int)inBuf[chOffset + 2], 0, 88);
                            int nibblePos = chOffset + 4;
                            int sampleIdx = 0;

                            for (int i = 0; i < perChannelBlockBytes - 4 && sampleIdx < blockFramesToWrite; i++)
                            {
                                byte packed = inBuf[nibblePos + i];
                                short s0 = DecodeImaNibble(packed & 0x0F, ref predictor, ref stepIndex);
                                BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + (sampleIdx * channels + ch) * 2, 2), s0);
                                sampleIdx++;
                                if (sampleIdx < blockFramesToWrite)
                                {
                                    short s1 = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor, ref stepIndex);
                                    BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(blockOutBase + (sampleIdx * channels + ch) * 2, 2), s1);
                                    sampleIdx++;
                                }
                            }
                        }

                        outBytePos += blockFramesToWrite * channels * 2;
                        decodedFrames += blockFramesToWrite;
                    }

                    if (outBytePos > 0)
                    {
                        outputStream.Write(outBuf, 0, outBytePos);
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smpl = stackalloc byte[68];
                    WriteWavSmplChunk(smpl, info.LoopStartSample!.Value, info.LoopEndSample!.Value, info.SampleRate);
                    outputStream.Write(smpl);
                }

                return new WwiseStreamDecodeResult
                {
                    Success = true,
                    OutputExtension = ".wav",
                    OutputFormat = "WAV",
                    BytesWritten = 44L + decodedFrames * channels * 2L + smplBytes,
                    DecodedSamplesPerChannel = decodedFrames,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated,
                    DurationSeconds = info.SampleRate > 0 ? Math.Round((double)decodedFrames / info.SampleRate, 6) : 0.0
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        private static short[]? DecodePcmToPcm16(ReadOnlySpan<byte> payload, int bitsPerSample)
        {
            int bytesPerSample = bitsPerSample switch
            {
                8 => 1,
                16 => 2,
                24 => 3,
                32 => 4,
                _ => 0
            };

            if (bytesPerSample == 0)
            {
                return null;
            }

            int totalSamples = payload.Length / bytesPerSample;
            if (totalSamples <= 0 || totalSamples > MaxDecodedSamples)
            {
                return null;
            }

            var output = new short[totalSamples];
            for (int i = 0; i < totalSamples; i++)
            {
                int offset = i * bytesPerSample;
                output[i] = bitsPerSample switch
                {
                    8 => (short)((payload[offset] - 128) * 256),
                    16 => BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(offset, 2)),
                    24 => (short)(payload[offset + 1] | (payload[offset + 2] << 8)),
                    32 => (short)(BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4)) >> 16),
                    _ => 0
                };
            }

            return output;
        }

        private static short[]? DecodeFloatToPcm16(ReadOnlySpan<byte> payload, int bitsPerSample)
        {
            if (bitsPerSample != 32)
            {
                return null;
            }

            int totalSamples = payload.Length / 4;
            if (totalSamples <= 0 || totalSamples > MaxDecodedSamples)
            {
                return null;
            }

            var output = new short[totalSamples];
            for (int i = 0; i < totalSamples; i++)
            {
                float sample = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(i * 4, 4)));
                if (float.IsNaN(sample))
                {
                    output[i] = 0;
                    continue;
                }

                float clamped = Math.Clamp(sample, -1f, 1f);
                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                output[i] = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
            }

            return output;
        }

        private static short[]? DecodeStandardImaAdpcm(ReadOnlySpan<byte> payload, int channels, ushort blockAlign)
        {
            if (channels <= 0 || channels > 8 || blockAlign < channels * 4)
            {
                return null;
            }

            int numBlocks = payload.Length / blockAlign;
            if (numBlocks <= 0)
            {
                return null;
            }

            int dataBytesPerBlock = blockAlign - (4 * channels);
            int samplesPerChannelPerBlock = 1 + (dataBytesPerBlock * 2) / channels;
            long totalSamples = (long)numBlocks * samplesPerChannelPerBlock * channels;
            if (totalSamples <= 0 || totalSamples > MaxDecodedSamples)
            {
                return null;
            }

            var output = new short[totalSamples];
            int[] predictors = new int[channels];
            int[] stepIndices = new int[channels];
            int outPos = 0;

            for (int b = 0; b < numBlocks; b++)
            {
                int blockStart = b * blockAlign;
                int pos = blockStart;

                for (int ch = 0; ch < channels; ch++)
                {
                    predictors[ch] = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(pos, 2));
                    stepIndices[ch] = Math.Clamp((int)payload[pos + 2], 0, 88);
                    pos += 4;
                    output[outPos++] = (short)predictors[ch];
                }

                int blockEnd = blockStart + blockAlign;
                while (pos + (4 * channels) <= blockEnd)
                {
                    int groupBase = outPos;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        for (int byteIdx = 0; byteIdx < 4; byteIdx++)
                        {
                            byte packed = payload[pos++];
                            short s0 = DecodeImaNibble(packed & 0x0F, ref predictors[ch], ref stepIndices[ch]);
                            short s1 = DecodeImaNibble((packed >> 4) & 0x0F, ref predictors[ch], ref stepIndices[ch]);
                            output[groupBase + (byteIdx * 2) * channels + ch] = s0;
                            output[groupBase + (byteIdx * 2 + 1) * channels + ch] = s1;
                        }
                    }
                    outPos += 8 * channels;
                }
            }

            return output;
        }

        private static short[]? DecodeWwiseImaAdpcm(ReadOnlySpan<byte> payload, int channels, ushort blockAlign)
        {
            if (channels <= 0 || channels > 8)
            {
                return null;
            }

            int effectiveBlockAlign = blockAlign >= channels * 36 ? blockAlign : channels * 36;
            int perChannelBlockBytes = effectiveBlockAlign / channels;
            if (perChannelBlockBytes < 8)
            {
                return null;
            }

            int numBlocks = payload.Length / effectiveBlockAlign;
            if (numBlocks <= 0)
            {
                return null;
            }

            int nibblesPerChannelBlock = (perChannelBlockBytes - 4) * 2;
            long totalSamples = (long)numBlocks * nibblesPerChannelBlock * channels;
            if (totalSamples <= 0 || totalSamples > MaxDecodedSamples)
            {
                return null;
            }

            var output = new short[totalSamples];
            int outFrameBase = 0;

            for (int b = 0; b < numBlocks; b++)
            {
                int blockStart = b * effectiveBlockAlign;
                for (int ch = 0; ch < channels; ch++)
                {
                    int chOffset = blockStart + ch * perChannelBlockBytes;
                    int predictor = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(chOffset, 2));
                    int stepIndex = Math.Clamp((int)payload[chOffset + 2], 0, 88);
                    int nibblePos = chOffset + 4;
                    int sampleIdx = 0;

                    for (int i = 0; i < perChannelBlockBytes - 4; i++)
                    {
                        byte packed = payload[nibblePos + i];
                        short s0 = DecodeImaNibble(packed & 0x0F, ref predictor, ref stepIndex);
                        short s1 = DecodeImaNibble((packed >> 4) & 0x0F, ref predictor, ref stepIndex);
                        output[(outFrameBase + sampleIdx) * channels + ch] = s0;
                        sampleIdx++;
                        output[(outFrameBase + sampleIdx) * channels + ch] = s1;
                        sampleIdx++;
                    }
                }

                outFrameBase += nibblesPerChannelBlock;
            }

            return output;
        }

        private static short[]? DecodeWwiseOrStandardAdpcm(ReadOnlySpan<byte> payload, int channels, ushort blockAlign)
        {
            if (channels > 0 && blockAlign == channels * 36)
            {
                return DecodeWwiseImaAdpcm(payload, channels, blockAlign);
            }

            return DecodeStandardImaAdpcm(payload, channels, blockAlign);
        }

        private static short DecodeImaNibble(int nibble, ref int predictor, ref int stepIndex)
        {
            int step = ImaAdpcmTables.StepTable[stepIndex];
            int diff = step >> 3;
            if ((nibble & 1) != 0) diff += step >> 2;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 4) != 0) diff += step;
            if ((nibble & 8) != 0) predictor -= diff;
            else predictor += diff;

            predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
            stepIndex = Math.Clamp(stepIndex + ImaAdpcmTables.IndexTable[nibble & 0x0F], 0, 88);
            return (short)predictor;
        }

        public static byte[] BuildPcm16Wav(short[] pcmSamples, int sampleRate, int channels)
        {
            int dataBytes = checked(pcmSamples.Length * 2);
            var wav = new byte[44 + dataBytes];
            var span = wav.AsSpan();
            WriteWavHeader(span.Slice(0, 44), channels, sampleRate, (uint)dataBytes, (uint)(36 + dataBytes));

            int offset = 44;
            for (int i = 0; i < pcmSamples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset, 2), pcmSamples[i]);
                offset += 2;
            }

            return wav;
        }

        private static void WriteWavHeader(Span<byte> span, int channels, int sampleRate, uint dataBytes, uint riffSize)
        {
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), riffSize);
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';

            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), dataBytes);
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

        private static long EstimateSampleCount(
            WwiseWemCodec codec,
            int channels,
            int bitsPerSample,
            ushort blockAlign,
            long dataLength,
            uint vorbSampleCount,
            uint avgBytesPerSec,
            int sampleRate)
        {
            if (vorbSampleCount > 0)
            {
                return vorbSampleCount;
            }

            if (dataLength <= 0 || channels <= 0)
            {
                return 0L;
            }

            if (codec == WwiseWemCodec.Pcm || codec == WwiseWemCodec.IeeeFloat)
            {
                int bytesPerSample = Math.Max(1, bitsPerSample / 8);
                return dataLength / (channels * bytesPerSample);
            }

            if (codec == WwiseWemCodec.ImaAdpcm && blockAlign >= channels * 4)
            {
                long blocks = dataLength / blockAlign;
                int samplesPerBlock = 1 + ((blockAlign - 4 * channels) * 2) / channels;
                return blocks * samplesPerBlock;
            }

            if ((codec == WwiseWemCodec.WwiseImaAdpcm || codec == WwiseWemCodec.XboxImaAdpcm || codec == WwiseWemCodec.MsAdpcm))
            {
                int effectiveBlockAlign = blockAlign >= channels * 8 ? blockAlign : channels * 36;
                long blocks = dataLength / effectiveBlockAlign;
                int perChBlock = effectiveBlockAlign / channels;
                int samplesPerBlock = (perChBlock - 4) * 2;
                return blocks * samplesPerBlock;
            }

            if (avgBytesPerSec > 0 && sampleRate > 0)
            {
                return (long)Math.Round(((double)dataLength / avgBytesPerSec) * sampleRate);
            }

            return 0L;
        }

        private static bool IsDecodableCodec(WwiseWemCodec codec, int bitsPerSample, ushort blockAlign, int channels)
        {
            return codec switch
            {
                WwiseWemCodec.Pcm => bitsPerSample is 8 or 16 or 24 or 32,
                WwiseWemCodec.IeeeFloat => bitsPerSample == 32,
                WwiseWemCodec.ImaAdpcm => channels > 0 && blockAlign >= channels * 4,
                WwiseWemCodec.WwiseImaAdpcm => channels > 0 && (blockAlign == 0 || blockAlign >= channels * 8),
                WwiseWemCodec.XboxImaAdpcm => channels > 0 && (blockAlign == 0 || blockAlign >= channels * 4),
                WwiseWemCodec.MsAdpcm => channels > 0 && blockAlign >= channels * 8,
                _ => false
            };
        }

        private static WwiseWemCodec ResolveCodec(ushort formatTag)
        {
            return Enum.IsDefined(typeof(WwiseWemCodec), formatTag)
                ? (WwiseWemCodec)formatTag
                : WwiseWemCodec.Unknown;
        }

        private static string FormatCodecName(WwiseWemCodec codec, ushort formatTag)
        {
            return codec switch
            {
                WwiseWemCodec.Pcm => "PCM",
                WwiseWemCodec.MsAdpcm => "Wwise/MS-ADPCM",
                WwiseWemCodec.IeeeFloat => "IEEE_FLOAT",
                WwiseWemCodec.ImaAdpcm => "IMA_ADPCM",
                WwiseWemCodec.XboxImaAdpcm => "WWISE_XBOX_IMA_ADPCM",
                WwiseWemCodec.WwiseImaAdpcm => "WWISE_IMA_ADPCM",
                WwiseWemCodec.Vorbis => "WWISE_VORBIS",
                WwiseWemCodec.OpusWem => "WWISE_OPUS_WEM",
                WwiseWemCodec.OpusNx => "WWISE_OPUS_NX",
                WwiseWemCodec.Opus => "WWISE_OPUS",
                WwiseWemCodec.Xma => "XMA",
                WwiseWemCodec.Xma2 => "XMA2",
                WwiseWemCodec.Aac => "AAC",
                WwiseWemCodec.DspAdpcm => "GCADPCM",
                WwiseWemCodec.Atrac9 => "ATRAC9",
                WwiseWemCodec.Hevag => "HEVAG",
                WwiseWemCodec.Extensible => "WAVE_EXTENSIBLE",
                _ => $"Unknown(0x{formatTag:X4})"
            };
        }
        internal static int ReadExactOrEofInternal(Stream stream, Span<byte> destination) =>
            ReadExactOrEof(stream, destination);

        internal static short DecodeImaNibbleInternal(int nibble, ref int predictor, ref int stepIndex) =>
            DecodeImaNibble(nibble, ref predictor, ref stepIndex);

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
    }

    public sealed class WwiseWemPcmStream : IAudioPcmStream
    {
        private enum StreamMode
        {
            Pcm,
            IeeeFloat,
            StandardImaAdpcm,
            WwiseImaAdpcm
        }

        private const int PcmScratchBytes = 65520;

        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly StreamMode _mode;
        private readonly long _dataOffset;
        private readonly long _dataLength;
        private readonly int _sourceChannels;
        private readonly int _outputChannels;
        private readonly int _sampleRate;
        private readonly int _bitsPerSample;
        private readonly int _bytesPerSample;
        private readonly int _blockAlign;
        private readonly int _framesPerBlock;
        private readonly long _totalFrames;
        private readonly bool _downmixToStereo;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;

        private byte[]? _inputScratch;
        private short[]? _blockPcm;
        private int _blockFrameOffset;
        private int _blockFrameCount;
        private long _nextBlockIndex;
        private long _positionFrames;
        private bool _disposed;

        private WwiseWemPcmStream(
            Stream stream,
            bool leaveOpen,
            StreamMode mode,
            long dataOffset,
            long dataLength,
            int sourceChannels,
            int outputChannels,
            int sampleRate,
            int bitsPerSample,
            int bytesPerSample,
            int blockAlign,
            int framesPerBlock,
            long totalFrames,
            bool downmixToStereo,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _mode = mode;
            _dataOffset = dataOffset;
            _dataLength = dataLength;
            _sourceChannels = sourceChannels;
            _outputChannels = outputChannels;
            _sampleRate = sampleRate;
            _bitsPerSample = bitsPerSample;
            _bytesPerSample = bytesPerSample;
            _blockAlign = blockAlign;
            _framesPerBlock = framesPerBlock;
            _totalFrames = totalFrames;
            _downmixToStereo = downmixToStereo;
            _hasLoop = hasLoop;
            _loopStartFrame = loopStartFrame;
            _loopEndFrame = loopEndFrame;

            int inRent = framesPerBlock > 0 ? Math.Max(blockAlign, 64) : Math.Max(PcmScratchBytes, sourceChannels * Math.Max(1, bytesPerSample));
            _inputScratch = ArrayPool<byte>.Shared.Rent(inRent);
            if (framesPerBlock > 0)
            {
                _blockPcm = ArrayPool<short>.Shared.Rent(framesPerBlock * sourceChannels);
            }

            if (_stream.CanSeek)
            {
                _stream.Position = _dataOffset;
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
            Stream wemStream,
            bool leaveOpen,
            out IAudioPcmStream? pcmStream,
            out string? error,
            WwiseWemInfo? parsedInfo = null,
            double? maxDurationSeconds = null,
            bool downmixToStereo = false,
            CancellationToken cancellationToken = default)
        {
            pcmStream = null;
            error = null;

            if (wemStream == null)
            {
                error = "Wwise WEM stream cannot be null.";
                return false;
            }

            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                error = "Wwise WEM streaming requires a readable and seekable stream.";
                return FailOpen(wemStream, leaveOpen);
            }

            var info = parsedInfo ?? WwiseWemParser.Parse(wemStream, ExternalResourceLimits.Default, cancellationToken);
            if (!info.IsValid)
            {
                error = info.Diagnostic ?? "Invalid Wwise WEM stream.";
                return FailOpen(wemStream, leaveOpen);
            }

            if (info.IsEncrypted)
            {
                error = "WEM stream is encrypted; protection bypass is not performed.";
                return FailOpen(wemStream, leaveOpen);
            }

            double? effectiveMaxDuration = maxDurationSeconds.HasValue
                && double.IsFinite(maxDurationSeconds.Value)
                && maxDurationSeconds.Value > 0d
                && maxDurationSeconds.Value < double.MaxValue
                ? maxDurationSeconds.Value
                : null;

            bool hasLoop = info.HasLoop
                && info.LoopStartSample.HasValue
                && info.LoopEndSample.HasValue
                && info.LoopEndSample.Value >= info.LoopStartSample.Value;
            long loopStart = hasLoop ? info.LoopStartSample!.Value : 0L;
            long loopEnd = hasLoop ? info.LoopEndSample!.Value : 0L;

            if (info.Codec == WwiseWemCodec.Vorbis)
            {
                if (!info.IsDecodable)
                {
                    error = info.Diagnostic ?? "WWISE_VORBIS stream cannot be decoded.";
                    return FailOpen(wemStream, leaveOpen);
                }

                return TryOpenTempTranscoded(
                    wemStream,
                    leaveOpen,
                    ".ogg",
                    tempOut =>
                    {
                        var vorbisRes = WwiseVorbisDecoder.ReconstructOggToStream(wemStream, tempOut, effectiveMaxDuration, cancellationToken);
                        return (vorbisRes.Success, vorbisRes.Diagnostic);
                    },
                    hasLoop,
                    loopStart,
                    loopEnd,
                    downmixToStereo,
                    out pcmStream,
                    out error);
            }

            if (WwiseOpusExtractor.IsOpusFormatTag(info.FormatTag))
            {
                if (!info.IsDecodable)
                {
                    error = info.Diagnostic ?? "Wwise Opus stream cannot be repacked for streaming playback.";
                    return FailOpen(wemStream, leaveOpen);
                }

                return TryOpenTempTranscoded(
                    wemStream,
                    leaveOpen,
                    ".opus",
                    tempOut =>
                    {
                        var opusRes = WwiseOpusExtractor.RepackToOggOpusStream(wemStream, tempOut, writeLoopComments: true, cancellationToken);
                        return (opusRes.Success, opusRes.Diagnostic);
                    },
                    hasLoop,
                    loopStart,
                    loopEnd,
                    downmixToStereo,
                    out pcmStream,
                    out error);
            }

            if (WwiseXma2Extractor.IsXmaFormatTag(info.FormatTag) || info.HasXma2Chunk)
            {
                if (!info.IsDecodable)
                {
                    error = info.Diagnostic ?? $"WEM codec '{info.CodecName}' does not contain a decodable XMA2 bitstream.";
                    return FailOpen(wemStream, leaveOpen);
                }

                return TryOpenTempTranscoded(
                    wemStream,
                    leaveOpen,
                    ".xma",
                    tempOut =>
                    {
                        var xmaRes = WwiseXma2Extractor.ExtractToRiffXma2Stream(wemStream, tempOut, cancellationToken);
                        return (xmaRes.Success, xmaRes.Diagnostic);
                    },
                    hasLoop,
                    loopStart,
                    loopEnd,
                    downmixToStereo,
                    out pcmStream,
                    out error);
            }

            if (!info.IsDecodable)
            {
                error = info.Diagnostic ?? $"WEM codec '{info.CodecName}' is not decodable.";
                return FailOpen(wemStream, leaveOpen);
            }

            long dataOffset = info.DataOffsetLong > 0 || info.DataOffset == 0 ? info.DataOffsetLong : info.DataOffset;
            long dataLength = info.DataLengthLong > 0 ? info.DataLengthLong : info.DataLength;
            if (dataOffset < 0 || dataLength <= 0 || dataOffset + dataLength > wemStream.Length || info.Channels <= 0 || info.SampleRate <= 0)
            {
                error = "WEM 'data' chunk bounds or format are invalid.";
                return FailOpen(wemStream, leaveOpen);
            }

            StreamMode mode;
            int bytesPerSample = 0;
            int effectiveBlockAlign = info.BlockAlign;
            int framesPerBlock = 0;
            long totalFrames;

            switch (info.Codec)
            {
                case WwiseWemCodec.Pcm:
                    bytesPerSample = info.BitsPerSample switch
                    {
                        8 => 1,
                        16 => 2,
                        24 => 3,
                        32 => 4,
                        _ => 0
                    };
                    if (bytesPerSample == 0)
                    {
                        error = $"Unsupported PCM bit depth {info.BitsPerSample}.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    mode = StreamMode.Pcm;
                    effectiveBlockAlign = info.Channels * bytesPerSample;
                    totalFrames = dataLength / effectiveBlockAlign;
                    break;

                case WwiseWemCodec.IeeeFloat:
                    if (info.BitsPerSample != 32)
                    {
                        error = $"Unsupported IEEE Float bit depth {info.BitsPerSample}.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    mode = StreamMode.IeeeFloat;
                    bytesPerSample = 4;
                    effectiveBlockAlign = info.Channels * 4;
                    totalFrames = dataLength / effectiveBlockAlign;
                    break;

                case WwiseWemCodec.ImaAdpcm:
                    if (info.Channels > 8 || info.BlockAlign < info.Channels * 4)
                    {
                        error = "Invalid IMA-ADPCM channel or blockAlign configuration.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    mode = StreamMode.StandardImaAdpcm;
                    effectiveBlockAlign = info.BlockAlign;
                    framesPerBlock = 1 + ((effectiveBlockAlign - 4 * info.Channels) * 2) / info.Channels;
                    totalFrames = (dataLength / effectiveBlockAlign) * framesPerBlock;
                    break;

                case WwiseWemCodec.WwiseImaAdpcm:
                    if (info.Channels > 8)
                    {
                        error = "Invalid Wwise IMA-ADPCM channel count.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    effectiveBlockAlign = info.BlockAlign >= info.Channels * 36 ? info.BlockAlign : info.Channels * 36;
                    if (effectiveBlockAlign / info.Channels < 8)
                    {
                        error = "Invalid Wwise IMA-ADPCM per-channel block size.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    mode = StreamMode.WwiseImaAdpcm;
                    framesPerBlock = (effectiveBlockAlign / info.Channels - 4) * 2;
                    totalFrames = (dataLength / effectiveBlockAlign) * framesPerBlock;
                    break;

                case WwiseWemCodec.XboxImaAdpcm:
                case WwiseWemCodec.MsAdpcm:
                    if (info.Channels > 8)
                    {
                        error = $"Invalid {info.CodecName} channel count.";
                        return FailOpen(wemStream, leaveOpen);
                    }
                    if ((info.Codec == WwiseWemCodec.XboxImaAdpcm && (info.BlockAlign == 0 || info.BlockAlign == info.Channels * 36))
                        || (info.Codec == WwiseWemCodec.MsAdpcm && info.BlockAlign == info.Channels * 36))
                    {
                        effectiveBlockAlign = info.BlockAlign >= info.Channels * 36 ? info.BlockAlign : info.Channels * 36;
                        mode = StreamMode.WwiseImaAdpcm;
                        framesPerBlock = (effectiveBlockAlign / info.Channels - 4) * 2;
                    }
                    else
                    {
                        if (info.BlockAlign < info.Channels * 4)
                        {
                            error = $"Invalid {info.CodecName} blockAlign.";
                            return FailOpen(wemStream, leaveOpen);
                        }
                        effectiveBlockAlign = info.BlockAlign;
                        mode = StreamMode.StandardImaAdpcm;
                        framesPerBlock = 1 + ((effectiveBlockAlign - 4 * info.Channels) * 2) / info.Channels;
                    }
                    totalFrames = (dataLength / effectiveBlockAlign) * framesPerBlock;
                    break;

                default:
                    error = $"WEM codec '{info.CodecName}' is not supported by WwiseWemPcmStream.";
                    return FailOpen(wemStream, leaveOpen);
            }

            if (totalFrames <= 0)
            {
                error = $"WEM {info.CodecName} payload contains zero audio frames.";
                return FailOpen(wemStream, leaveOpen);
            }

            if (effectiveMaxDuration.HasValue)
            {
                long cap = (long)Math.Floor(effectiveMaxDuration.Value * info.SampleRate);
                if (cap > 0 && cap < totalFrames)
                {
                    totalFrames = cap;
                }
            }

            if (hasLoop)
            {
                if (loopStart >= totalFrames || loopEnd < loopStart)
                {
                    hasLoop = false;
                    loopStart = 0;
                    loopEnd = 0;
                }
                else if (loopEnd >= totalFrames)
                {
                    loopEnd = totalFrames - 1;
                }
            }

            bool doDownmix = downmixToStereo && info.Channels > 2;
            int outChannels = doDownmix ? 2 : info.Channels;

            pcmStream = new WwiseWemPcmStream(
                wemStream,
                leaveOpen,
                mode,
                dataOffset,
                dataLength,
                info.Channels,
                outChannels,
                info.SampleRate,
                info.BitsPerSample,
                bytesPerSample,
                effectiveBlockAlign,
                framesPerBlock,
                totalFrames,
                doDownmix,
                hasLoop,
                loopStart,
                loopEnd);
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
                return ReadPcmOrFloatFrames(interleavedPcm16, remainingCaller);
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
                _stream.Position = _dataOffset + target * _blockAlign;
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

        private int ReadPcmOrFloatFrames(Span<short> destination, int framesTarget)
        {
            byte[] scratch = _inputScratch!;
            int maxScratchFrames = Math.Max(1, scratch.Length / _blockAlign);
            int totalRead = 0;
            short[]? tempMulti = _downmixToStereo ? ArrayPool<short>.Shared.Rent(maxScratchFrames * _sourceChannels) : null;
            try
            {
                while (totalRead < framesTarget)
                {
                    int chunkFrames = Math.Min(framesTarget - totalRead, maxScratchFrames);
                    int bytesToRead = chunkFrames * _blockAlign;
                    int got = WwiseWemParser.ReadExactOrEofInternal(_stream, scratch.AsSpan(0, bytesToRead));
                    int actualFrames = got / _blockAlign;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    int samples = actualFrames * _sourceChannels;
                    ReadOnlySpan<byte> src = scratch.AsSpan(0, actualFrames * _blockAlign);
                    Span<short> outSlice = _downmixToStereo
                        ? tempMulti!.AsSpan(0, samples)
                        : destination.Slice(totalRead * _outputChannels, samples);

                    if (_mode == StreamMode.IeeeFloat)
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            float sample = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)));
                            short pcm = 0;
                            if (!float.IsNaN(sample))
                            {
                                float clamped = Math.Clamp(sample, -1f, 1f);
                                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                                pcm = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                            }
                            outSlice[i] = pcm;
                        }
                    }
                    else if (_bitsPerSample == 16 && BitConverter.IsLittleEndian)
                    {
                        src.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(outSlice));
                    }
                    else
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            int off = i * _bytesPerSample;
                            outSlice[i] = _bitsPerSample switch
                            {
                                8 => (short)((src[off] - 128) * 256),
                                16 => BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2)),
                                24 => (short)(src[off + 1] | (src[off + 2] << 8)),
                                32 => (short)(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(off, 4)) >> 16),
                                _ => 0
                            };
                        }
                    }

                    if (_downmixToStereo)
                    {
                        DownmixInterleavedToStereo(outSlice, actualFrames, _sourceChannels, destination.Slice(totalRead * 2, actualFrames * 2));
                    }

                    totalRead += actualFrames;
                    _positionFrames += actualFrames;
                    if (got < bytesToRead)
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

            long relOffset = _nextBlockIndex * _blockAlign;
            if (relOffset + _blockAlign > _dataLength)
            {
                return false;
            }

            _stream.Position = _dataOffset + relOffset;
            byte[] scratch = _inputScratch!;
            int got = WwiseWemParser.ReadExactOrEofInternal(_stream, scratch.AsSpan(0, _blockAlign));
            if (got < _blockAlign)
            {
                return false;
            }

            int framesInBlock = (int)Math.Min(_framesPerBlock, _totalFrames - blockBaseFrame);
            short[] outBuf = _blockPcm!;
            ReadOnlySpan<byte> block = scratch.AsSpan(0, _blockAlign);

            if (_mode == StreamMode.StandardImaAdpcm)
            {
                DecodeStandardImaBlock(block, framesInBlock, outBuf);
            }
            else if (_mode == StreamMode.WwiseImaAdpcm)
            {
                DecodeWwiseImaBlock(block, framesInBlock, outBuf);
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

        private void DecodeStandardImaBlock(ReadOnlySpan<byte> block, int framesInBlock, short[] outBuf)
        {
            Span<int> predictors = stackalloc int[_sourceChannels];
            Span<int> stepIndices = stackalloc int[_sourceChannels];
            int pos = 0;

            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                predictors[ch] = BinaryPrimitives.ReadInt16LittleEndian(block.Slice(pos, 2));
                stepIndices[ch] = Math.Clamp((int)block[pos + 2], 0, 88);
                pos += 4;
                outBuf[ch] = (short)predictors[ch];
            }

            int frameIdx = 1;
            while (pos + (4 * _sourceChannels) <= block.Length && frameIdx < framesInBlock)
            {
                int groupBase = frameIdx;
                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    int pred = predictors[ch];
                    int si = stepIndices[ch];
                    for (int byteIdx = 0; byteIdx < 4; byteIdx++)
                    {
                        byte packed = block[pos++];
                        short s0 = WwiseWemParser.DecodeImaNibbleInternal(packed & 0x0F, ref pred, ref si);
                        short s1 = WwiseWemParser.DecodeImaNibbleInternal((packed >> 4) & 0x0F, ref pred, ref si);
                        int f0 = groupBase + byteIdx * 2;
                        int f1 = f0 + 1;
                        if (f0 < framesInBlock)
                        {
                            outBuf[f0 * _sourceChannels + ch] = s0;
                        }
                        if (f1 < framesInBlock)
                        {
                            outBuf[f1 * _sourceChannels + ch] = s1;
                        }
                    }

                    predictors[ch] = pred;
                    stepIndices[ch] = si;
                }

                frameIdx += 8;
            }
        }

        private void DecodeWwiseImaBlock(ReadOnlySpan<byte> block, int framesInBlock, short[] outBuf)
        {
            int perChannelBlockBytes = _blockAlign / _sourceChannels;
            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                int chOffset = ch * perChannelBlockBytes;
                int predictor = BinaryPrimitives.ReadInt16LittleEndian(block.Slice(chOffset, 2));
                int stepIndex = Math.Clamp((int)block[chOffset + 2], 0, 88);
                int nibblePos = chOffset + 4;
                int sampleIdx = 0;

                for (int i = 0; i < perChannelBlockBytes - 4 && sampleIdx < framesInBlock; i++)
                {
                    byte packed = block[nibblePos + i];
                    short s0 = WwiseWemParser.DecodeImaNibbleInternal(packed & 0x0F, ref predictor, ref stepIndex);
                    outBuf[sampleIdx * _sourceChannels + ch] = s0;
                    sampleIdx++;
                    if (sampleIdx < framesInBlock)
                    {
                        short s1 = WwiseWemParser.DecodeImaNibbleInternal((packed >> 4) & 0x0F, ref predictor, ref stepIndex);
                        outBuf[sampleIdx * _sourceChannels + ch] = s1;
                        sampleIdx++;
                    }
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

        private static bool TryOpenTempTranscoded(
            Stream wemStream,
            bool leaveOpen,
            string extension,
            Func<Stream, (bool Success, string? Diagnostic)> writer,
            bool hasLoop,
            long loopStart,
            long loopEnd,
            bool downmixToStereo,
            out IAudioPcmStream? pcmStream,
            out string? error)
        {
            pcmStream = null;
            error = null;
            string tempPath = MediaTempFiles.CreateUniquePath(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "assetstudio_wwise_",
                extension);
            try
            {
                bool ok;
                string? diag;
                using (var tempFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    wemStream.Position = 0;
                    (ok, diag) = writer(tempFs);
                }

                if (!ok)
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    error = diag ?? $"Failed to repack Wwise stream to {extension}.";
                    return FailOpen(wemStream, leaveOpen);
                }

                if (!FFmpegAudioPcmStream.TryOpen(tempPath, out FFmpegAudioPcmStream? ffStream, out string? ffError, downmixToStereo, audioStreamIndex: 0)
                    || ffStream == null)
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    error = ffError ?? $"Failed to open repacked Wwise {extension} stream with FFmpeg.";
                    return FailOpen(wemStream, leaveOpen);
                }

                if (!leaveOpen)
                {
                    wemStream.Dispose();
                }

                pcmStream = new WwiseTempFilePcmStream(ffStream, tempPath, hasLoop, loopStart, loopEnd);
                return true;
            }
            catch
            {
                MediaTempFiles.TryDeleteNow(tempPath);
                if (!leaveOpen)
                {
                    wemStream.Dispose();
                }
                throw;
            }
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

    internal sealed class WwiseTempFilePcmStream : IAudioPcmStream
    {
        private IAudioPcmStream? _inner;
        private readonly string _tempPath;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;
        private bool _disposed;

        public WwiseTempFilePcmStream(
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
}
