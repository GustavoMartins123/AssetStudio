#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public readonly struct WwiseXma2PacketInfo
    {
        public int PacketIndex { get; init; }
        public long DataOffset { get; init; }
        public int FrameCount { get; init; }
        public int FrameOffsetInBits { get; init; }
        public int PacketMetadata { get; init; }
        public int PacketSkipCount { get; init; }
        public bool IsEndOfStreamPacket => PacketSkipCount == 0xFF;
        public bool HasValidHeader { get; init; }
    }

    public sealed class WwiseXma2Info
    {
        public bool IsValid { get; init; }
        public ushort FormatTag { get; init; }
        public bool SourceWasBigEndian { get; init; }
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public uint AvgBytesPerSec { get; init; }
        public ushort BlockAlign { get; init; }
        public ushort BitsPerSample { get; init; }
        public ushort NumStreams { get; init; }
        public uint ChannelMask { get; init; }
        public uint SamplesEncoded { get; init; }
        public uint BytesPerBlock { get; init; }
        public uint PlayBegin { get; init; }
        public uint PlayLength { get; init; }
        public uint LoopBegin { get; init; }
        public uint LoopLength { get; init; }
        public byte LoopCount { get; init; }
        public byte EncoderVersion { get; init; }
        public ushort BlockCount { get; init; }
        public bool HasXma2Chunk { get; init; }
        public bool HasSeekChunk { get; init; }
        public int SeekEntryCount { get; init; }
        public bool HasLoop { get; init; }
        public uint? LoopStartSample { get; init; }
        public uint? LoopEndSample { get; init; }
        public long DataOffset { get; init; }
        public long DataLength { get; init; }
        public int TotalPackets { get; init; }
        public int ValidPackets { get; init; }
        public int TotalFramesDeclared { get; init; }
        public double DurationSeconds { get; init; }
        public bool CanDecodePcmManaged => false;
        public bool CanExtractRiffXma2 => IsValid && DataLength > 0;
        public string? Diagnostic { get; init; }
    }

    public sealed class WwiseXma2ExtractResult
    {
        public bool Success { get; init; }
        public long BytesWritten { get; init; }
        public int PacketCount { get; init; }
        public int BlockCount { get; init; }
        public double DurationSeconds { get; init; }
        public string? Diagnostic { get; init; }
    }

    /// <summary>
    /// Pure-C# streaming parser, 2048-byte packet boundary validator, and lossless RIFF-XMA2 (<c>.xma</c>)
    /// container extractor for Wwise XMA / XMA2 WEMs (<c>0x0165</c> and <c>0x0166</c>).
    /// Never synthesizes fake PCM audio: exposes honest structural metadata and extracts canonical
    /// little-endian RIFF-XMA2 containers (<c>XMA2WAVEFORMATEX</c>) directly via pooled streaming I/O.
    /// </summary>
    public static class WwiseXma2Extractor
    {
        public const ushort FormatTagXma1 = 0x0165;
        public const ushort FormatTagXma2 = 0x0166;
        public const int PacketSizeBytes = 2048;
        public const int PacketPayloadBits = (PacketSizeBytes - 4) * 8; // 16352 bits
        public const int NoFrameStartOffsetBits = 0x7FFF;
        private const int StreamCopyBufferSize = 65536;

        public static bool IsXmaFormatTag(ushort formatTag)
        {
            return formatTag == FormatTagXma1 || formatTag == FormatTagXma2;
        }

        public static WwiseXma2PacketInfo ParsePacketHeader(ReadOnlySpan<byte> packetHeader4Bytes, int packetIndex, long dataOffset)
        {
            if (packetHeader4Bytes.Length < 4)
            {
                return new WwiseXma2PacketInfo
                {
                    PacketIndex = packetIndex,
                    DataOffset = dataOffset,
                    HasValidHeader = false
                };
            }

            uint hdr = BinaryPrimitives.ReadUInt32BigEndian(packetHeader4Bytes);
            int frameCount = (int)((hdr >> 26) & 0x3Fu);
            int frameOffsetInBits = (int)((hdr >> 11) & 0x7FFFu);
            int packetMetadata = (int)((hdr >> 8) & 0x07u);
            int packetSkipCount = (int)(hdr & 0xFFu);

            bool offsetValid = frameOffsetInBits == NoFrameStartOffsetBits || frameOffsetInBits < PacketPayloadBits;
            bool frameLogicValid = frameCount > 0 ? frameOffsetInBits < PacketPayloadBits : offsetValid;

            return new WwiseXma2PacketInfo
            {
                PacketIndex = packetIndex,
                DataOffset = dataOffset,
                FrameCount = frameCount,
                FrameOffsetInBits = frameOffsetInBits,
                PacketMetadata = packetMetadata,
                PacketSkipCount = packetSkipCount,
                HasValidHeader = offsetValid && frameLogicValid
            };
        }

        public static WwiseXma2Info Inspect(Stream stream, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise XMA2 inspector requires a readable, seekable stream.", nameof(stream));
            }

            return ParseHeaderInternal(stream, collectPackets: null, out _, out _, cancellationToken);
        }

        public static WwiseXma2Info Inspect(ReadOnlySpan<byte> wemBytes)
        {
            using var ms = new MemoryStream(wemBytes.ToArray(), writable: false);
            return Inspect(ms);
        }

        /// <summary>
        /// Streams every 2048-byte XMA2 packet header in the WEM <c>data</c> chunk without loading audio payloads into RAM.
        /// </summary>
        public static IReadOnlyList<WwiseXma2PacketInfo> ParsePackets(Stream stream, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise XMA2 packet parser requires a readable, seekable stream.", nameof(stream));
            }

            var packets = new List<WwiseXma2PacketInfo>();
            ParseHeaderInternal(stream, packets, out _, out _, cancellationToken);
            return packets;
        }

        /// <summary>
        /// Streams a canonical little-endian RIFF WAVE container with a 52-byte <c>0x0166</c> (<c>XMA2WAVEFORMATEX</c>)
        /// <c>fmt </c> chunk, optional <c>seek</c> and <c>smpl</c> chunks, and the exact XMA2 <c>data</c> payload.
        /// </summary>
        public static WwiseXma2ExtractResult ExtractToRiffXma2Stream(
            Stream wemStream,
            Stream xmaOutputStream,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(xmaOutputStream);
            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                throw new ArgumentException("Wwise XMA2 extractor requires a readable, seekable input stream.", nameof(wemStream));
            }

            var info = ParseHeaderInternal(wemStream, collectPackets: null, out byte[]? seekBytes, out byte[]? smplBytes, cancellationToken);
            if (!info.IsValid || info.DataLength <= 0)
            {
                return new WwiseXma2ExtractResult
                {
                    Success = false,
                    Diagnostic = info.Diagnostic ?? "Input is not a valid Wwise XMA/XMA2 WEM."
                };
            }

            // Build canonical 52-byte little-endian XMA2WAVEFORMATEX fmt chunk
            Span<byte> fmtChunk = stackalloc byte[8 + 52];
            fmtChunk.Clear();
            fmtChunk[0] = (byte)'f';
            fmtChunk[1] = (byte)'m';
            fmtChunk[2] = (byte)'t';
            fmtChunk[3] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(fmtChunk.Slice(4, 4), 52u);

            var fmt = fmtChunk.Slice(8, 52);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(0, 2), FormatTagXma2);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(2, 2), (ushort)info.Channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(4, 4), (uint)info.SampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(8, 4), info.AvgBytesPerSec);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(12, 2), info.BlockAlign > 0 ? info.BlockAlign : (ushort)Math.Max(1, info.Channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(14, 2), info.BitsPerSample > 0 ? info.BitsPerSample : (ushort)16);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(16, 2), 34); // cbSize
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(18, 2), info.NumStreams > 0 ? info.NumStreams : (ushort)((info.Channels + 1) / 2));
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(20, 4), info.ChannelMask);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(24, 4), info.SamplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(28, 4), info.BytesPerBlock > 0 ? info.BytesPerBlock : (uint)PacketSizeBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(32, 4), info.PlayBegin);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(36, 4), info.PlayLength > 0 ? info.PlayLength : info.SamplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(40, 4), info.LoopBegin);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.Slice(44, 4), info.LoopLength);
            fmt[48] = info.LoopCount;
            fmt[49] = info.EncoderVersion > 0 ? info.EncoderVersion : (byte)4;
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.Slice(50, 2), info.BlockCount);

            long seekChunkTotal = seekBytes is { Length: > 0 } ? 8L + seekBytes.Length + (seekBytes.Length & 1) : 0L;
            long smplChunkTotal = smplBytes is { Length: > 0 } ? 8L + smplBytes.Length + (smplBytes.Length & 1) : 0L;
            long dataPad = info.DataLength & 1L;
            long riffPayloadSize = 4L + fmtChunk.Length + seekChunkTotal + smplChunkTotal + 8L + info.DataLength + dataPad;
            uint riffSize32 = riffPayloadSize <= uint.MaxValue ? (uint)riffPayloadSize : uint.MaxValue;

            Span<byte> riffHeader = stackalloc byte[12];
            riffHeader[0] = (byte)'R';
            riffHeader[1] = (byte)'I';
            riffHeader[2] = (byte)'F';
            riffHeader[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(riffHeader.Slice(4, 4), riffSize32);
            riffHeader[8] = (byte)'W';
            riffHeader[9] = (byte)'A';
            riffHeader[10] = (byte)'V';
            riffHeader[11] = (byte)'E';

            long written = 0;
            xmaOutputStream.Write(riffHeader);
            written += riffHeader.Length;
            xmaOutputStream.Write(fmtChunk);
            written += fmtChunk.Length;

            if (seekBytes is { Length: > 0 })
            {
                written += WriteStandardChunk(xmaOutputStream, "seek", seekBytes);
            }
            if (smplBytes is { Length: > 0 })
            {
                written += WriteStandardChunk(xmaOutputStream, "smpl", smplBytes);
            }

            Span<byte> dataHdr = stackalloc byte[8];
            dataHdr[0] = (byte)'d';
            dataHdr[1] = (byte)'a';
            dataHdr[2] = (byte)'t';
            dataHdr[3] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(dataHdr.Slice(4, 4), info.DataLength <= uint.MaxValue ? (uint)info.DataLength : uint.MaxValue);
            xmaOutputStream.Write(dataHdr);
            written += 8;

            // Stream XMA2 data chunk in 64 KB pooled blocks
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
            try
            {
                wemStream.Position = info.DataOffset;
                long remaining = info.DataLength;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(copyBuf.Length, remaining);
                    int got = wemStream.Read(copyBuf, 0, toRead);
                    if (got <= 0)
                    {
                        break;
                    }
                    xmaOutputStream.Write(copyBuf, 0, got);
                    remaining -= got;
                    written += got;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuf);
            }

            if (dataPad != 0)
            {
                xmaOutputStream.WriteByte(0);
                written++;
            }

            return new WwiseXma2ExtractResult
            {
                Success = true,
                BytesWritten = written,
                PacketCount = info.TotalPackets,
                BlockCount = info.BlockCount,
                DurationSeconds = info.DurationSeconds,
                Diagnostic = "Extracted lossless canonical RIFF-XMA2 container (managed XMA2 PCM decoding is unavailable; use external XMA2 decoder for PCM)."
            };
        }

        public static byte[] ExtractToRiffXma2Bytes(ReadOnlySpan<byte> wemBytes)
        {
            using var src = new MemoryStream(wemBytes.ToArray(), writable: false);
            using var dst = new MemoryStream();
            var res = ExtractToRiffXma2Stream(src, dst);
            if (!res.Success)
            {
                throw new InvalidDataException(res.Diagnostic ?? "Failed to extract Wwise XMA2 container.");
            }
            return dst.ToArray();
        }

        internal static byte[] BuildXma2ExtraData(WwiseXma2Info info)
        {
            var extra = new byte[34];
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(0, 2), info.NumStreams > 0 ? info.NumStreams : (ushort)Math.Max(1, (info.Channels + 1) / 2));
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(2, 4), info.ChannelMask);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(6, 4), info.SamplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(10, 4), info.BytesPerBlock > 0 ? info.BytesPerBlock : (uint)PacketSizeBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(14, 4), info.PlayBegin);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(18, 4), info.PlayLength > 0 ? info.PlayLength : info.SamplesEncoded);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(22, 4), info.LoopBegin);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(26, 4), info.LoopLength);
            extra[30] = info.LoopCount;
            extra[31] = info.EncoderVersion > 0 ? info.EncoderVersion : (byte)4;
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(32, 2), info.BlockCount);
            return extra;
        }

        private static WwiseXma2Info ParseHeaderInternal(
            Stream stream,
            List<WwiseXma2PacketInfo>? collectPackets,
            out byte[]? seekBytes,
            out byte[]? smplBytes,
            CancellationToken cancellationToken)
        {
            seekBytes = null;
            smplBytes = null;

            stream.Position = 0;
            Span<byte> riff = stackalloc byte[12];
            if (!TryReadExact(stream, riff) || !WwiseWemParser.HasRiffWaveSignature(riff))
            {
                return new WwiseXma2Info { IsValid = false, Diagnostic = "Input does not start with a RIFF/RIFX WAVE header." };
            }

            bool littleEndian = riff[3] == (byte)'F';
            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            uint avgBytesPerSec = 0;
            ushort blockAlign = 0;
            ushort bitsPerSample = 16;
            ushort numStreams = 0;
            uint channelMask = 0;
            uint samplesEncoded = 0;
            uint bytesPerBlock = 0;
            uint playBegin = 0;
            uint playLength = 0;
            uint loopBegin = 0;
            uint loopLength = 0;
            byte loopCount = 0;
            byte encoderVersion = 0;
            ushort blockCount = 0;

            bool hasFmt = false;
            bool hasXma2Chunk = false;
            bool hasLoop = false;
            uint? loopStart = null;
            uint? loopEnd = null;
            long dataOffset = 0;
            long dataLength = 0;
            bool hasData = false;

            Span<byte> chunkHdr = stackalloc byte[8];
            long pos = 12;
            while (pos + 8 <= stream.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Position = pos;
                if (!TryReadExact(stream, chunkHdr))
                {
                    break;
                }

                string fourCc = Encoding.ASCII.GetString(chunkHdr.Slice(0, 4));
                uint chunkSize = ReadU32(chunkHdr.Slice(4, 4), littleEndian);
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(stream.Length - payloadStart))
                {
                    break;
                }

                if (fourCc == "fmt " && chunkSize >= 16)
                {
                    int fmtLen = (int)Math.Min(chunkSize, 4096u);
                    byte[] fmtBuf = new byte[fmtLen];
                    if (TryReadExact(stream, fmtBuf))
                    {
                        formatTag = ReadU16(fmtBuf.AsSpan(0, 2), littleEndian);
                        hasFmt = true;

                        if (formatTag == FormatTagXma2)
                        {
                            channels = ReadU16(fmtBuf.AsSpan(2, 2), littleEndian);
                            sampleRate = (int)ReadU32(fmtBuf.AsSpan(4, 4), littleEndian);
                            avgBytesPerSec = ReadU32(fmtBuf.AsSpan(8, 4), littleEndian);
                            blockAlign = ReadU16(fmtBuf.AsSpan(12, 2), littleEndian);
                            bitsPerSample = ReadU16(fmtBuf.AsSpan(14, 2), littleEndian);

                            if (fmtLen >= 52)
                            {
                                numStreams = ReadU16(fmtBuf.AsSpan(18, 2), littleEndian);
                                channelMask = ReadU32(fmtBuf.AsSpan(20, 4), littleEndian);
                                samplesEncoded = ReadU32(fmtBuf.AsSpan(24, 4), littleEndian);
                                bytesPerBlock = ReadU32(fmtBuf.AsSpan(28, 4), littleEndian);
                                playBegin = ReadU32(fmtBuf.AsSpan(32, 4), littleEndian);
                                playLength = ReadU32(fmtBuf.AsSpan(36, 4), littleEndian);
                                loopBegin = ReadU32(fmtBuf.AsSpan(40, 4), littleEndian);
                                loopLength = ReadU32(fmtBuf.AsSpan(44, 4), littleEndian);
                                loopCount = fmtBuf[48];
                                encoderVersion = fmtBuf[49];
                                blockCount = ReadU16(fmtBuf.AsSpan(50, 2), littleEndian);

                                if (loopLength > 0)
                                {
                                    hasLoop = true;
                                    loopStart = loopBegin;
                                    loopEnd = loopBegin + loopLength;
                                }
                            }
                        }
                        else if (formatTag == FormatTagXma1)
                        {
                            // XMA1 WAVEFORMAT (0x0165) can be either WAVEFORMATEX-like (Wwise) or Microsoft XMAWAVEFORMAT (12 + 20*streams)
                            if (fmtLen >= 32 && ReadU16(fmtBuf.AsSpan(2, 2), littleEndian) == 16 && ReadU16(fmtBuf.AsSpan(8, 2), littleEndian) is >= 1 and <= 4)
                            {
                                // Microsoft XMAWAVEFORMAT: [0..2]=0x0165, [2..4]=bitsPerSample, [4..6]=encodeOptions, [6..8]=largestSkip, [8..10]=numStreams, [10]=loopCount, [11]=version
                                bitsPerSample = ReadU16(fmtBuf.AsSpan(2, 2), littleEndian);
                                numStreams = ReadU16(fmtBuf.AsSpan(8, 2), littleEndian);
                                loopCount = fmtBuf[10];
                                encoderVersion = fmtBuf[11];
                                int totalCh = 0;
                                uint combinedMask = 0;
                                for (int s = 0; s < numStreams && 12 + (s + 1) * 20 <= fmtLen; s++)
                                {
                                    int sOff = 12 + s * 20;
                                    uint sRate = ReadU32(fmtBuf.AsSpan(sOff + 4, 4), littleEndian);
                                    if (sampleRate == 0 && sRate > 0) sampleRate = (int)sRate;
                                    uint sLoopStart = ReadU32(fmtBuf.AsSpan(sOff + 8, 4), littleEndian);
                                    uint sLoopEnd = ReadU32(fmtBuf.AsSpan(sOff + 12, 4), littleEndian);
                                    if (!hasLoop && sLoopEnd > sLoopStart)
                                    {
                                        hasLoop = true;
                                        loopBegin = sLoopStart;
                                        loopLength = sLoopEnd - sLoopStart;
                                        loopStart = sLoopStart;
                                        loopEnd = sLoopEnd;
                                    }
                                    totalCh += fmtBuf[sOff + 17];
                                    combinedMask |= ReadU16(fmtBuf.AsSpan(sOff + 18, 2), littleEndian);
                                }
                                channels = totalCh > 0 ? totalCh : numStreams * 2;
                                channelMask = combinedMask;
                            }
                            else
                            {
                                channels = ReadU16(fmtBuf.AsSpan(2, 2), littleEndian);
                                sampleRate = (int)ReadU32(fmtBuf.AsSpan(4, 4), littleEndian);
                                avgBytesPerSec = ReadU32(fmtBuf.AsSpan(8, 4), littleEndian);
                                blockAlign = ReadU16(fmtBuf.AsSpan(12, 2), littleEndian);
                                bitsPerSample = ReadU16(fmtBuf.AsSpan(14, 2), littleEndian);
                                if (fmtLen >= 28 && samplesEncoded == 0)
                                {
                                    samplesEncoded = ReadU32(fmtBuf.AsSpan(24, 4), littleEndian);
                                }
                            }
                        }
                    }
                }
                else if (fourCc == "XMA2" && chunkSize >= 32)
                {
                    // Standalone big-endian XMA2 chunk (34 bytes)
                    int xmaLen = (int)Math.Min(chunkSize, 64u);
                    byte[] xmaBuf = new byte[xmaLen];
                    if (TryReadExact(stream, xmaBuf))
                    {
                        hasXma2Chunk = true;
                        encoderVersion = xmaBuf[0];
                        numStreams = xmaBuf[1];
                        loopCount = xmaBuf[3];
                        uint xmaLoopBegin = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(4, 4));
                        uint xmaLoopEnd = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(8, 4));
                        uint xmaSampleRate = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(12, 4));
                        uint xmaBytesPerBlock = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(16, 4));
                        uint xmaPlayBegin = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(20, 4));
                        uint xmaPlayLength = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(24, 4));
                        uint xmaBlockCount = BinaryPrimitives.ReadUInt32BigEndian(xmaBuf.AsSpan(28, 4));

                        if (xmaSampleRate > 0) sampleRate = (int)xmaSampleRate;
                        if (xmaBytesPerBlock > 0) bytesPerBlock = xmaBytesPerBlock;
                        playBegin = xmaPlayBegin;
                        playLength = xmaPlayLength;
                        if (samplesEncoded == 0 && xmaPlayLength > 0) samplesEncoded = xmaPlayBegin + xmaPlayLength;
                        if (xmaBlockCount > 0) blockCount = (ushort)Math.Min(ushort.MaxValue, xmaBlockCount);
                        if (xmaLoopEnd > xmaLoopBegin)
                        {
                            hasLoop = true;
                            loopBegin = xmaLoopBegin;
                            loopLength = xmaLoopEnd - xmaLoopBegin;
                            loopStart = xmaLoopBegin;
                            loopEnd = xmaLoopEnd;
                        }
                        if (xmaLen >= 34 && channelMask == 0)
                        {
                            channelMask = BinaryPrimitives.ReadUInt16BigEndian(xmaBuf.AsSpan(32, 2));
                        }
                        if (channels == 0 && numStreams > 0)
                        {
                            channels = numStreams * 2;
                        }
                    }
                }
                else if (fourCc == "seek" && chunkSize >= 4 && chunkSize <= int.MaxValue)
                {
                    seekBytes = new byte[(int)chunkSize];
                    if (TryReadExact(stream, seekBytes))
                    {
                        if (!littleEndian)
                        {
                            // Normalize seek uint32 entries to little-endian for canonical RIFF-XMA2 output
                            for (int i = 0; i + 4 <= seekBytes.Length; i += 4)
                            {
                                uint v = BinaryPrimitives.ReadUInt32BigEndian(seekBytes.AsSpan(i, 4));
                                BinaryPrimitives.WriteUInt32LittleEndian(seekBytes.AsSpan(i, 4), v);
                            }
                        }

                        if (samplesEncoded == 0 && seekBytes.Length >= 4)
                        {
                            samplesEncoded = BinaryPrimitives.ReadUInt32LittleEndian(seekBytes.AsSpan(seekBytes.Length - 4, 4));
                        }
                    }
                    else
                    {
                        seekBytes = null;
                    }
                }
                else if (fourCc == "smpl" && chunkSize >= 60 && chunkSize <= 4096)
                {
                    smplBytes = new byte[(int)chunkSize];
                    if (TryReadExact(stream, smplBytes))
                    {
                        uint numLoops = ReadU32(smplBytes.AsSpan(28, 4), littleEndian);
                        if (numLoops > 0)
                        {
                            hasLoop = true;
                            loopStart = ReadU32(smplBytes.AsSpan(44, 4), littleEndian);
                            loopEnd = ReadU32(smplBytes.AsSpan(48, 4), littleEndian);
                            if (loopEnd > loopStart)
                            {
                                loopBegin = loopStart.Value;
                                loopLength = loopEnd.Value - loopStart.Value;
                            }
                        }
                        if (!littleEndian)
                        {
                            // Convert standard 32-bit fields in smpl chunk to little-endian for RIFF output
                            for (int i = 0; i + 4 <= smplBytes.Length; i += 4)
                            {
                                uint v = BinaryPrimitives.ReadUInt32BigEndian(smplBytes.AsSpan(i, 4));
                                BinaryPrimitives.WriteUInt32LittleEndian(smplBytes.AsSpan(i, 4), v);
                            }
                        }
                    }
                    else
                    {
                        smplBytes = null;
                    }
                }
                else if (fourCc == "data")
                {
                    dataOffset = payloadStart;
                    dataLength = chunkSize;
                    hasData = true;
                }

                long nextPos = payloadStart + chunkSize;
                if ((chunkSize & 1u) != 0 && nextPos < stream.Length)
                {
                    stream.Position = nextPos;
                    if (stream.ReadByte() == 0)
                    {
                        nextPos++;
                    }
                }
                pos = nextPos;
            }

            if ((!hasFmt || !IsXmaFormatTag(formatTag)) && !hasXma2Chunk)
            {
                return new WwiseXma2Info
                {
                    IsValid = false,
                    FormatTag = formatTag,
                    SourceWasBigEndian = !littleEndian,
                    Diagnostic = $"WEM format tag 0x{formatTag:X4} is not a Wwise XMA/XMA2 format (expected 0x0165 or 0x0166)."
                };
            }

            if (channels <= 0 || sampleRate <= 0 || !hasData || dataLength <= 0)
            {
                return new WwiseXma2Info
                {
                    IsValid = false,
                    FormatTag = formatTag,
                    SourceWasBigEndian = !littleEndian,
                    Channels = channels,
                    SampleRate = sampleRate,
                    Diagnostic = "Wwise XMA/XMA2 WEM has invalid channels, sample rate, or missing data chunk."
                };
            }

            if (numStreams == 0)
            {
                numStreams = (ushort)Math.Max(1, (channels + 1) / 2);
            }
            if (bytesPerBlock == 0)
            {
                bytesPerBlock = PacketSizeBytes;
            }
            if (blockCount == 0 && bytesPerBlock > 0)
            {
                blockCount = (ushort)Math.Min(ushort.MaxValue, (dataLength + bytesPerBlock - 1) / bytesPerBlock);
            }

            // Stream-scan 2048-byte XMA2 packet boundaries directly from stream
            int totalPackets = (int)(dataLength / PacketSizeBytes);
            int validPackets = 0;
            int totalFramesDeclared = 0;
            Span<byte> pktHdr = stackalloc byte[4];

            for (int p = 0; p < totalPackets; p++)
            {
                if ((p & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                long pktOff = dataOffset + (long)p * PacketSizeBytes;
                stream.Position = pktOff;
                if (!TryReadExact(stream, pktHdr))
                {
                    break;
                }

                var pktInfo = ParsePacketHeader(pktHdr, p, pktOff - dataOffset);
                if (pktInfo.HasValidHeader)
                {
                    validPackets++;
                    totalFramesDeclared += pktInfo.FrameCount;
                }
                collectPackets?.Add(pktInfo);
            }

            // Fallback sample count from XMA2 frames (512 samples/frame) if SamplesEncoded was 0
            if (samplesEncoded == 0 && totalFramesDeclared > 0 && numStreams > 0)
            {
                samplesEncoded = (uint)Math.Min(uint.MaxValue, ((long)totalFramesDeclared * 512L) / numStreams);
            }

            double durationSeconds = sampleRate > 0 && samplesEncoded > 0
                ? (double)samplesEncoded / sampleRate
                : (avgBytesPerSec > 0 ? (double)dataLength / avgBytesPerSec : 0.0);

            return new WwiseXma2Info
            {
                IsValid = true,
                FormatTag = formatTag != 0 ? formatTag : FormatTagXma2,
                SourceWasBigEndian = !littleEndian,
                Channels = channels,
                SampleRate = sampleRate,
                AvgBytesPerSec = avgBytesPerSec,
                BlockAlign = blockAlign,
                BitsPerSample = bitsPerSample,
                NumStreams = numStreams,
                ChannelMask = channelMask,
                SamplesEncoded = samplesEncoded,
                BytesPerBlock = bytesPerBlock,
                PlayBegin = playBegin,
                PlayLength = playLength,
                LoopBegin = loopBegin,
                LoopLength = loopLength,
                LoopCount = loopCount,
                EncoderVersion = encoderVersion,
                BlockCount = blockCount,
                HasXma2Chunk = hasXma2Chunk,
                HasSeekChunk = seekBytes != null && seekBytes.Length >= 4,
                SeekEntryCount = seekBytes != null ? seekBytes.Length / 4 : 0,
                HasLoop = hasLoop,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd,
                DataOffset = dataOffset,
                DataLength = dataLength,
                TotalPackets = totalPackets,
                ValidPackets = validPackets,
                TotalFramesDeclared = totalFramesDeclared,
                DurationSeconds = durationSeconds,
                Diagnostic = "Wwise XMA2 codec is parsed with lossless RIFF-XMA2 (.xma) container extraction; managed PCM decoding is unavailable without an external XMA2 decoder."
            };
        }

        private static long WriteStandardChunk(Stream dst, string fourCc, byte[] payload)
        {
            Span<byte> hdr = stackalloc byte[8];
            hdr[0] = (byte)fourCc[0];
            hdr[1] = (byte)fourCc[1];
            hdr[2] = (byte)fourCc[2];
            hdr[3] = (byte)fourCc[3];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)payload.Length);
            dst.Write(hdr);
            dst.Write(payload, 0, payload.Length);
            long written = 8L + payload.Length;
            if ((payload.Length & 1) != 0)
            {
                dst.WriteByte(0);
                written++;
            }
            return written;
        }

        private static ushort ReadU16(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);

        private static uint ReadU32(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);

        private static bool TryReadExact(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    return false;
                }
                total += n;
            }
            return true;
        }
    }
}
