// SPDX-License-Identifier: BSD-3-Clause
// Clean-room C# Wwise Vorbis packet & setup reconstruction based on the public
// Wwise RIFF/RIFX Vorbis format specification documented by ww2ogg (BSD-3-Clause)
// and vgmstream (ISC), using Xiph.Org Vorbis I (RFC 3533 / Vorbis I specification).
#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public enum WwiseVorbisPacketHeaderType
    {
        Unknown = 0,
        TwoByte = 2,
        SixByte = 6,
        EightByte = 8
    }

    public enum WwiseVorbisSetupMode
    {
        Unknown = 0,
        HeaderTriad = 1,
        FullSetup = 2,
        InlineCodebooks = 3,
        ExternalAoTuV603 = 4,
        ExternalStandard = 5
    }

    public sealed class WwiseVorbisInspectionResult
    {
        public bool IsValid { get; init; }
        public bool IsDecodable { get; init; }
        public bool IsLittleEndian { get; init; }
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public uint AvgBytesPerSec { get; init; }
        public uint SampleCount { get; init; }
        public bool HasLoop { get; init; }
        public uint LoopStartSample { get; init; }
        public uint LoopEndSample { get; init; }
        public int BlockSize0Pow { get; init; }
        public int BlockSize1Pow { get; init; }
        public uint CodebookUid { get; init; }
        public bool ModifiedPackets { get; init; }
        public WwiseVorbisPacketHeaderType PacketHeaderType { get; init; }
        public WwiseVorbisSetupMode SetupMode { get; init; }
        public int DataOffset { get; init; }
        public int DataLength { get; init; }
        public uint SetupPacketOffset { get; init; }
        public uint FirstAudioPacketOffset { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class WwiseVorbisDecodeResult
    {
        public bool Success { get; init; }
        public byte[] OggBytes { get; init; } = Array.Empty<byte>();
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public long SampleCount { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public WwiseVorbisSetupMode SetupMode { get; init; }
        public string? Diagnostic { get; init; }
    }

    /// <summary>
    /// Pure-C# managed reconstructor for unencrypted Audiokinetic Wwise Vorbis (codec 0xFFFF) WEM streams
    /// into standard RFC 3533 Ogg Vorbis (.ogg) byte streams with exact Vorbis I granule positions.
    /// Strictly fails closed on corrupt, truncated, encrypted, or unsupported streams.
    /// </summary>
    public static class WwiseVorbisDecoder
    {
        private const string VendorName = "AssetStudio";
        private static readonly byte[] VorbisMagic = Encoding.ASCII.GetBytes("vorbis");

        private sealed class ParsedWemLayout
        {
            public bool LittleEndian;
            public int Channels;
            public int SampleRate;
            public uint AvgBytesPerSec;
            public uint SampleCount;
            public bool HasLoop;
            public uint LoopStart;
            public uint LoopEnd;
            public long FmtOffset;
            public int FmtSize;
            public long VorbOffset;
            public int VorbSize; // -1 when embedded in fmt(0x42)
            public long DataOffset;
            public long DataSize;
            public uint SetupPacketOffset;
            public uint FirstAudioPacketOffset;
            public uint Uid;
            public byte BlockSize0Pow;
            public byte BlockSize1Pow;
            public bool HeaderTriadPresent;
            public bool NoGranule;
            public bool ModPackets;
            public WwiseVorbisPacketHeaderType HeaderType;
        }

        private sealed class ReconstructedHeaders
        {
            public byte[] IdentPacket = Array.Empty<byte>();
            public byte[] CommentPacket = Array.Empty<byte>();
            public byte[] SetupPacket = Array.Empty<byte>();
            public bool[]? ModeBlockFlag;
            public int ModeBits;
            public int BlockSize0Pow;
            public int BlockSize1Pow;
            public WwiseVorbisSetupMode SetupMode;
        }

        public static WwiseVorbisInspectionResult Inspect(ReadOnlySpan<byte> wemData)
        {
            if (!TryParseLayout(wemData, out var layout, out string? error))
            {
                return new WwiseVorbisInspectionResult
                {
                    IsValid = false,
                    IsDecodable = false,
                    Diagnostic = $"WWISE_VORBIS stream cannot be decoded: {error}"
                };
            }

            if (!TryReconstructHeaders(wemData, layout!, out var headers, out string? setupError))
            {
                return new WwiseVorbisInspectionResult
                {
                    IsValid = true,
                    IsDecodable = false,
                    IsLittleEndian = layout!.LittleEndian,
                    Channels = layout.Channels,
                    SampleRate = layout.SampleRate,
                    AvgBytesPerSec = layout.AvgBytesPerSec,
                    SampleCount = layout.SampleCount,
                    HasLoop = layout.HasLoop,
                    LoopStartSample = layout.LoopStart,
                    LoopEndSample = layout.LoopEnd,
                    BlockSize0Pow = layout.BlockSize0Pow,
                    BlockSize1Pow = layout.BlockSize1Pow,
                    CodebookUid = layout.Uid,
                    ModifiedPackets = layout.ModPackets,
                    PacketHeaderType = layout.HeaderType,
                    DataOffset = (int)layout.DataOffset,
                    DataLength = (int)layout.DataSize,
                    SetupPacketOffset = layout.SetupPacketOffset,
                    FirstAudioPacketOffset = layout.FirstAudioPacketOffset,
                    Diagnostic = $"WWISE_VORBIS stream cannot be decoded: {setupError}"
                };
            }

            if (!HasAtLeastOneValidAudioPacket(wemData, layout!, headers!))
            {
                return new WwiseVorbisInspectionResult
                {
                    IsValid = true,
                    IsDecodable = false,
                    IsLittleEndian = layout!.LittleEndian,
                    Channels = layout.Channels,
                    SampleRate = layout.SampleRate,
                    AvgBytesPerSec = layout.AvgBytesPerSec,
                    SampleCount = layout.SampleCount,
                    HasLoop = layout.HasLoop,
                    LoopStartSample = layout.LoopStart,
                    LoopEndSample = layout.LoopEnd,
                    BlockSize0Pow = headers!.BlockSize0Pow,
                    BlockSize1Pow = headers.BlockSize1Pow,
                    CodebookUid = layout.Uid,
                    ModifiedPackets = layout.ModPackets,
                    PacketHeaderType = layout.HeaderType,
                    SetupMode = headers.SetupMode,
                    DataOffset = (int)layout.DataOffset,
                    DataLength = (int)layout.DataSize,
                    SetupPacketOffset = layout.SetupPacketOffset,
                    FirstAudioPacketOffset = layout.FirstAudioPacketOffset,
                    Diagnostic = "WWISE_VORBIS stream cannot be decoded: audio packet stream is empty or truncated."
                };
            }

            return new WwiseVorbisInspectionResult
            {
                IsValid = true,
                IsDecodable = true,
                IsLittleEndian = layout!.LittleEndian,
                Channels = layout.Channels,
                SampleRate = layout.SampleRate,
                AvgBytesPerSec = layout.AvgBytesPerSec,
                SampleCount = layout.SampleCount,
                HasLoop = layout.HasLoop,
                LoopStartSample = layout.LoopStart,
                LoopEndSample = layout.LoopEnd,
                BlockSize0Pow = headers!.BlockSize0Pow,
                BlockSize1Pow = headers.BlockSize1Pow,
                CodebookUid = layout.Uid,
                ModifiedPackets = layout.ModPackets,
                PacketHeaderType = layout.HeaderType,
                SetupMode = headers.SetupMode,
                DataOffset = (int)layout.DataOffset,
                DataLength = (int)layout.DataSize,
                SetupPacketOffset = layout.SetupPacketOffset,
                FirstAudioPacketOffset = layout.FirstAudioPacketOffset
            };
        }

        public static WwiseVorbisDecodeResult ReconstructOgg(
            ReadOnlySpan<byte> wemData,
            double maxDurationSeconds = 0.0,
            uint serialNumber = 1u)
        {
            using var oggOutput = new MemoryStream();
            var result = ReconstructOggToStream(
                wemData,
                oggOutput,
                maxDurationSeconds > 0.0 ? maxDurationSeconds : null,
                CancellationToken.None,
                serialNumber);
            if (!result.Success)
            {
                return result;
            }

            return new WwiseVorbisDecodeResult
            {
                Success = true,
                OggBytes = oggOutput.ToArray(),
                Channels = result.Channels,
                SampleRate = result.SampleRate,
                SampleCount = result.SampleCount,
                DurationSeconds = result.DurationSeconds,
                IsTruncated = result.IsTruncated,
                SetupMode = result.SetupMode,
                Diagnostic = result.Diagnostic
            };
        }

        /// <summary>
        /// Streams a reconstructed RFC 3533 Ogg Vorbis (.ogg) byte stream from a Wwise Vorbis WEM span
        /// directly into <paramref name="oggOutput"/>, flushing each finalized Ogg page incrementally.
        /// </summary>
        public static WwiseVorbisDecodeResult ReconstructOggToStream(
            ReadOnlySpan<byte> wemData,
            Stream oggOutput,
            double? maxDurationSeconds = null,
            CancellationToken cancellationToken = default,
            uint serialNumber = 1u)
        {
            ArgumentNullException.ThrowIfNull(oggOutput);
            if (!oggOutput.CanWrite)
            {
                throw new ArgumentException("Ogg Vorbis output stream must be writable.", nameof(oggOutput));
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!TryParseLayout(wemData, out var layout, out string? error))
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = $"WWISE_VORBIS reconstruction failed: {error}"
                };
            }

            if (!TryReconstructHeaders(wemData, layout!, out var headers, out string? setupError))
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = $"WWISE_VORBIS reconstruction failed: {setupError}"
                };
            }

            int dataOffset = (int)layout!.DataOffset;
            int dataEnd = dataOffset + (int)layout.DataSize;
            int offset = dataOffset + (int)layout.FirstAudioPacketOffset;
            if (offset < dataOffset || offset >= dataEnd)
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = "WWISE_VORBIS reconstruction failed: first audio packet offset is out of range."
                };
            }

            using var writer = new OggStreamWriter(oggOutput, serialNumber);

            // Vorbis I Appendix A.2 header pages:
            //   Page 0: BOS with Identification packet only (granulePos = 0)
            //   Page 1+: Comment + Setup packets, flushed before first audio packet (granulePos = 0)
            writer.WritePacket(headers!.IdentPacket, granulePos: 0, isBos: true, isEos: false, forceFlush: true);
            writer.WritePacket(headers.CommentPacket, granulePos: 0, isBos: false, isEos: false, forceFlush: false);
            writer.WritePacket(headers.SetupPacket, granulePos: 0, isBos: false, isEos: false, forceFlush: true);

            int blockSize0 = headers.BlockSize0Pow is >= 6 and <= 13 ? (1 << headers.BlockSize0Pow) : 0;
            int blockSize1 = headers.BlockSize1Pow is >= 6 and <= 13 ? (1 << headers.BlockSize1Pow) : 0;
            long maxSamples = ComputeMaxSamples(maxDurationSeconds, layout.SampleRate);
            int modeBits = headers.ModeBits;

            bool prevBlockFlag = false;
            int prevBlockSize = 0;
            long granulePos = 0;
            long packetCount = 0;
            bool truncated = false;

            var pktBitWriter = layout.ModPackets ? new LsbBitWriter(4096) : null;

            while (offset < dataEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!TryReadPacketHeader(wemData, offset, dataEnd, layout.HeaderType, layout.LittleEndian,
                    out int pktHeaderSize, out int pktSize, out uint pktGranule))
                {
                    return new WwiseVorbisDecodeResult
                    {
                        Success = false,
                        Diagnostic = "WWISE_VORBIS reconstruction failed: audio packet header is truncated."
                    };
                }

                if (pktSize <= 0)
                {
                    return new WwiseVorbisDecodeResult
                    {
                        Success = false,
                        Diagnostic = "WWISE_VORBIS reconstruction failed: encountered zero-length audio packet."
                    };
                }

                int payloadOffset = offset + pktHeaderSize;
                int nextOffset = payloadOffset + pktSize;
                if (nextOffset > dataEnd || nextOffset <= offset)
                {
                    return new WwiseVorbisDecodeResult
                    {
                        Success = false,
                        Diagnostic = "WWISE_VORBIS reconstruction failed: audio packet payload exceeds data chunk."
                    };
                }

                ReadOnlySpan<byte> rawPacket = wemData.Slice(payloadOffset, pktSize);
                bool hasNextFirstByte = false;
                byte nextFirstByte = 0;
                if (layout.ModPackets && headers.ModeBlockFlag != null && nextOffset < dataEnd)
                {
                    int modeNumber = modeBits == 0 ? 0 : (rawPacket[0] & ((1 << modeBits) - 1));
                    if ((uint)modeNumber < (uint)headers.ModeBlockFlag.Length
                        && headers.ModeBlockFlag[modeNumber]
                        && TryReadPacketHeader(wemData, nextOffset, dataEnd, layout.HeaderType, layout.LittleEndian,
                            out int nextHdrSize, out int nextPktSize, out _)
                        && nextPktSize > 0
                        && nextOffset + nextHdrSize < dataEnd)
                    {
                        nextFirstByte = wemData[nextOffset + nextHdrSize];
                        hasNextFirstByte = true;
                    }
                }

                if (!WriteTransformedPacket(
                    writer,
                    layout,
                    headers,
                    rawPacket,
                    pktGranule,
                    nextFirstByte,
                    hasNextFirstByte,
                    blockSize0,
                    blockSize1,
                    maxSamples,
                    reachedEof: nextOffset >= dataEnd,
                    pktBitWriter,
                    ref prevBlockFlag,
                    ref prevBlockSize,
                    ref granulePos,
                    ref truncated,
                    out bool isLast,
                    out string? packetError))
                {
                    return new WwiseVorbisDecodeResult
                    {
                        Success = false,
                        Diagnostic = packetError
                    };
                }

                packetCount++;
                offset = nextOffset;

                if (isLast)
                {
                    break;
                }
            }

            if (packetCount == 0)
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = "WWISE_VORBIS reconstruction failed: no audio packets found."
                };
            }

            writer.Flush();

            long finalSamples = truncated
                ? granulePos
                : (layout.SampleCount > 0 ? layout.SampleCount : granulePos);
            double duration = layout.SampleRate > 0 ? (double)finalSamples / layout.SampleRate : 0.0;

            return new WwiseVorbisDecodeResult
            {
                Success = true,
                Channels = layout.Channels,
                SampleRate = layout.SampleRate,
                SampleCount = finalSamples,
                DurationSeconds = Math.Round(duration, 6),
                IsTruncated = truncated,
                SetupMode = headers.SetupMode
            };
        }

        /// <summary>
        /// Streams a reconstructed RFC 3533 Ogg Vorbis (.ogg) byte stream from a seekable Wwise Vorbis WEM stream
        /// directly into <paramref name="oggOutput"/> with O(packet) memory usage and incremental page flushing.
        /// </summary>
        public static WwiseVorbisDecodeResult ReconstructOggToStream(
            Stream wemStream,
            Stream oggOutput,
            double? maxDurationSeconds = null,
            CancellationToken cancellationToken = default,
            uint serialNumber = 1u)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(oggOutput);
            if (!oggOutput.CanWrite)
            {
                throw new ArgumentException("Ogg Vorbis output stream must be writable.", nameof(oggOutput));
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = "WWISE_VORBIS reconstruction failed: input stream must be readable and seekable."
                };
            }

            if (wemStream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> buffer))
            {
                return ReconstructOggToStream(
                    buffer.AsSpan(),
                    oggOutput,
                    maxDurationSeconds,
                    cancellationToken,
                    serialNumber);
            }

            if (!TryParseLayoutFromStream(wemStream, out var layout, out string? error, cancellationToken))
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = $"WWISE_VORBIS reconstruction failed: {error}"
                };
            }

            if (!TryReconstructHeadersFromStream(wemStream, layout!, out var headers, out string? setupError))
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = $"WWISE_VORBIS reconstruction failed: {setupError}"
                };
            }

            long dataEnd = layout!.DataOffset + layout.DataSize;
            long offset = layout.DataOffset + layout.FirstAudioPacketOffset;
            if (offset < layout.DataOffset || offset >= dataEnd)
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = "WWISE_VORBIS reconstruction failed: first audio packet offset is out of range."
                };
            }

            using var writer = new OggStreamWriter(oggOutput, serialNumber);

            writer.WritePacket(headers!.IdentPacket, granulePos: 0, isBos: true, isEos: false, forceFlush: true);
            writer.WritePacket(headers.CommentPacket, granulePos: 0, isBos: false, isEos: false, forceFlush: false);
            writer.WritePacket(headers.SetupPacket, granulePos: 0, isBos: false, isEos: false, forceFlush: true);

            int blockSize0 = headers.BlockSize0Pow is >= 6 and <= 13 ? (1 << headers.BlockSize0Pow) : 0;
            int blockSize1 = headers.BlockSize1Pow is >= 6 and <= 13 ? (1 << headers.BlockSize1Pow) : 0;
            long maxSamples = ComputeMaxSamples(maxDurationSeconds, layout.SampleRate);
            int modeBits = headers.ModeBits;

            bool prevBlockFlag = false;
            int prevBlockSize = 0;
            long granulePos = 0;
            long packetCount = 0;
            bool truncated = false;

            var pktBitWriter = layout.ModPackets ? new LsbBitWriter(4096) : null;
            byte[] packetScratch = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                while (offset < dataEnd)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryReadPacketHeaderFromStream(wemStream, offset, dataEnd, layout.HeaderType, layout.LittleEndian,
                        out int pktHeaderSize, out int pktSize, out uint pktGranule))
                    {
                        return new WwiseVorbisDecodeResult
                        {
                            Success = false,
                            Diagnostic = "WWISE_VORBIS reconstruction failed: audio packet header is truncated."
                        };
                    }

                    if (pktSize <= 0)
                    {
                        return new WwiseVorbisDecodeResult
                        {
                            Success = false,
                            Diagnostic = "WWISE_VORBIS reconstruction failed: encountered zero-length audio packet."
                        };
                    }

                    long payloadOffset = offset + pktHeaderSize;
                    long nextOffset = payloadOffset + pktSize;
                    if (nextOffset > dataEnd || nextOffset <= offset)
                    {
                        return new WwiseVorbisDecodeResult
                        {
                            Success = false,
                            Diagnostic = "WWISE_VORBIS reconstruction failed: audio packet payload exceeds data chunk."
                        };
                    }

                    if (packetScratch.Length < pktSize)
                    {
                        byte[] old = packetScratch;
                        packetScratch = Array.Empty<byte>();
                        ArrayPool<byte>.Shared.Return(old);
                        packetScratch = ArrayPool<byte>.Shared.Rent(pktSize);
                    }

                    wemStream.Position = payloadOffset;
                    if (!TryReadExact(wemStream, packetScratch.AsSpan(0, pktSize)))
                    {
                        return new WwiseVorbisDecodeResult
                        {
                            Success = false,
                            Diagnostic = "WWISE_VORBIS reconstruction failed: audio packet payload is truncated."
                        };
                    }

                    ReadOnlySpan<byte> rawPacket = packetScratch.AsSpan(0, pktSize);
                    bool hasNextFirstByte = false;
                    byte nextFirstByte = 0;
                    if (layout.ModPackets && headers.ModeBlockFlag != null && nextOffset < dataEnd)
                    {
                        int modeNumber = modeBits == 0 ? 0 : (rawPacket[0] & ((1 << modeBits) - 1));
                        if ((uint)modeNumber < (uint)headers.ModeBlockFlag.Length
                            && headers.ModeBlockFlag[modeNumber]
                            && TryReadPacketHeaderFromStream(wemStream, nextOffset, dataEnd, layout.HeaderType, layout.LittleEndian,
                                out int nextHdrSize, out int nextPktSize, out _)
                            && nextPktSize > 0
                            && nextOffset + nextHdrSize < dataEnd)
                        {
                            int nextByte = wemStream.ReadByte();
                            if (nextByte >= 0)
                            {
                                nextFirstByte = (byte)nextByte;
                                hasNextFirstByte = true;
                            }
                        }
                    }

                    if (!WriteTransformedPacket(
                        writer,
                        layout,
                        headers,
                        rawPacket,
                        pktGranule,
                        nextFirstByte,
                        hasNextFirstByte,
                        blockSize0,
                        blockSize1,
                        maxSamples,
                        reachedEof: nextOffset >= dataEnd,
                        pktBitWriter,
                        ref prevBlockFlag,
                        ref prevBlockSize,
                        ref granulePos,
                        ref truncated,
                        out bool isLast,
                        out string? packetError))
                    {
                        return new WwiseVorbisDecodeResult
                        {
                            Success = false,
                            Diagnostic = packetError
                        };
                    }

                    packetCount++;
                    offset = nextOffset;

                    if (isLast)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (packetScratch.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(packetScratch);
                }
            }

            if (packetCount == 0)
            {
                return new WwiseVorbisDecodeResult
                {
                    Success = false,
                    Diagnostic = "WWISE_VORBIS reconstruction failed: no audio packets found."
                };
            }

            writer.Flush();

            long finalSamples = truncated
                ? granulePos
                : (layout.SampleCount > 0 ? layout.SampleCount : granulePos);
            double duration = layout.SampleRate > 0 ? (double)finalSamples / layout.SampleRate : 0.0;

            return new WwiseVorbisDecodeResult
            {
                Success = true,
                Channels = layout.Channels,
                SampleRate = layout.SampleRate,
                SampleCount = finalSamples,
                DurationSeconds = Math.Round(duration, 6),
                IsTruncated = truncated,
                SetupMode = headers.SetupMode
            };
        }

        private static long ComputeMaxSamples(double? maxDurationSeconds, int sampleRate)
        {
            if (!maxDurationSeconds.HasValue || !double.IsFinite(maxDurationSeconds.Value) || maxDurationSeconds.Value <= 0.0 || sampleRate <= 0)
            {
                return 0L;
            }

            double scaled = Math.Ceiling(maxDurationSeconds.Value * sampleRate);
            return scaled > 0.0 && scaled < long.MaxValue ? (long)scaled : 0L;
        }

        private static bool WriteTransformedPacket(
            OggStreamWriter writer,
            ParsedWemLayout layout,
            ReconstructedHeaders headers,
            ReadOnlySpan<byte> rawPacket,
            uint pktGranule,
            byte nextFirstByte,
            bool hasNextFirstByte,
            int blockSize0,
            int blockSize1,
            long maxSamples,
            bool reachedEof,
            LsbBitWriter? pktBitWriter,
            ref bool prevBlockFlag,
            ref int prevBlockSize,
            ref long granulePos,
            ref bool truncated,
            out bool isLast,
            out string? error)
        {
            isLast = false;
            error = null;

            ReadOnlySpan<byte> outPacket;
            int curBlockSize = 0;

            if (layout.ModPackets)
            {
                if (headers.ModeBlockFlag == null)
                {
                    error = "WWISE_VORBIS reconstruction failed: missing mode block flags for modified packets.";
                    return false;
                }

                int modeBits = headers.ModeBits;
                int modeNumber = modeBits == 0 ? 0 : (rawPacket[0] & ((1 << modeBits) - 1));
                if ((uint)modeNumber >= (uint)headers.ModeBlockFlag.Length)
                {
                    error = $"WWISE_VORBIS reconstruction failed: modified packet mode {modeNumber} out of range (modes={headers.ModeBlockFlag.Length}).";
                    return false;
                }

                bool curLong = headers.ModeBlockFlag[modeNumber];
                curBlockSize = curLong ? blockSize1 : blockSize0;

                pktBitWriter!.Reset();
                pktBitWriter.WriteBits(0u, 1); // Vorbis audio packet type = 0
                pktBitWriter.WriteBits((uint)modeNumber, modeBits);

                if (curLong)
                {
                    bool nextBlockFlag = false;
                    if (hasNextFirstByte)
                    {
                        int nextMode = modeBits == 0 ? 0 : (nextFirstByte & ((1 << modeBits) - 1));
                        if ((uint)nextMode < (uint)headers.ModeBlockFlag.Length)
                        {
                            nextBlockFlag = headers.ModeBlockFlag[nextMode];
                        }
                    }

                    pktBitWriter.WriteBits(prevBlockFlag ? 1u : 0u, 1);
                    pktBitWriter.WriteBits(nextBlockFlag ? 1u : 0u, 1);
                }

                prevBlockFlag = curLong;

                int remBits = 8 - modeBits;
                if (remBits > 0)
                {
                    uint remainder = (uint)(rawPacket[0] >> modeBits);
                    pktBitWriter.WriteBits(remainder, remBits);
                }

                for (int i = 1; i < rawPacket.Length; i++)
                {
                    pktBitWriter.WriteBits(rawPacket[i], 8);
                }

                pktBitWriter.PadToByte();
                outPacket = pktBitWriter.WrittenSpan;
            }
            else
            {
                outPacket = rawPacket;
                if (headers.ModeBlockFlag != null && (rawPacket[0] & 1) == 0)
                {
                    int modeBits = headers.ModeBits;
                    int modeNumber = modeBits == 0 ? 0 : ((rawPacket[0] >> 1) & ((1 << modeBits) - 1));
                    if ((uint)modeNumber < (uint)headers.ModeBlockFlag.Length)
                    {
                        curBlockSize = headers.ModeBlockFlag[modeNumber] ? blockSize1 : blockSize0;
                    }
                }
            }

            if (curBlockSize > 0)
            {
                if (prevBlockSize == 0)
                {
                    granulePos = 0;
                }
                else
                {
                    granulePos += (prevBlockSize + curBlockSize) / 4;
                }
                prevBlockSize = curBlockSize;
            }
            else if (!layout.NoGranule && pktGranule != 0xFFFFFFFFu)
            {
                granulePos = pktGranule;
            }

            bool reachedDurationCap = maxSamples > 0 && granulePos >= maxSamples && !reachedEof;
            isLast = reachedEof || reachedDurationCap;

            long packetGranuleOut = granulePos;
            if (reachedEof && layout.SampleCount > 0 && packetGranuleOut > layout.SampleCount)
            {
                packetGranuleOut = layout.SampleCount;
            }
            else if (reachedDurationCap)
            {
                truncated = true;
            }

            writer.WritePacket(outPacket, packetGranuleOut, isBos: false, isEos: isLast, forceFlush: isLast);
            return true;
        }

        private static bool TryParseLayout(ReadOnlySpan<byte> data, out ParsedWemLayout? layout, out string? error)
        {
            layout = null;
            error = null;

            if (data.Length < 12)
            {
                error = "input is smaller than a RIFF/RIFX header.";
                return false;
            }

            bool littleEndian;
            if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F')
            {
                littleEndian = true;
            }
            else if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'X')
            {
                littleEndian = false;
            }
            else
            {
                error = "missing RIFF/RIFX signature.";
                return false;
            }

            if (data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E')
            {
                error = "missing WAVE form identifier.";
                return false;
            }

            uint riffBody = ReadU32(data.Slice(4, 4), littleEndian);
            long riffEndLong = Math.Min((long)data.Length, (long)riffBody + 8L);
            int riffEnd = (int)Math.Max(12L, riffEndLong);

            int fmtOffset = -1, fmtSize = -1;
            int vorbOffset = -1, vorbSize = -1;
            int smplOffset = -1, smplSize = -1;
            int dataOffset = -1, dataSize = -1;
            int metaOffset = -1, metaSize = -1;

            int pos = 12;
            while (pos + 8 <= riffEnd)
            {
                uint chunkSizeU = ReadU32(data.Slice(pos + 4, 4), littleEndian);
                int payloadStart = pos + 8;
                if (chunkSizeU > (uint)(riffEnd - payloadStart))
                {
                    error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                    return false;
                }

                int chunkSize = (int)chunkSizeU;
                ReadOnlySpan<byte> tag = data.Slice(pos, 4);
                if (TagEquals(tag, "fmt "))
                {
                    fmtOffset = payloadStart;
                    fmtSize = chunkSize;
                }
                else if (TagEquals(tag, "vorb"))
                {
                    vorbOffset = payloadStart;
                    vorbSize = chunkSize;
                }
                else if (TagEquals(tag, "smpl"))
                {
                    smplOffset = payloadStart;
                    smplSize = chunkSize;
                }
                else if (TagEquals(tag, "data"))
                {
                    dataOffset = payloadStart;
                    dataSize = chunkSize;
                }
                else if (TagEquals(tag, "meta"))
                {
                    metaOffset = payloadStart;
                    metaSize = chunkSize;
                }

                long nextUnpadded = (long)payloadStart + chunkSize;
                if ((chunkSize & 1) == 1 && nextUnpadded < riffEnd)
                {
                    // Wwise WEM chunks are typically unpadded (ww2ogg), while RIFF tools may insert 1 pad byte.
                    bool unpaddedLooksLikeTag = nextUnpadded + 8 <= riffEnd && LooksLikeAsciiFourCc(data.Slice((int)nextUnpadded, 4));
                    bool paddedLooksLikeTag = nextUnpadded + 9 <= riffEnd && data[(int)nextUnpadded] == 0 && LooksLikeAsciiFourCc(data.Slice((int)nextUnpadded + 1, 4));
                    if (!unpaddedLooksLikeTag && paddedLooksLikeTag)
                    {
                        nextUnpadded++;
                    }
                }

                if (nextUnpadded <= pos || nextUnpadded > riffEnd)
                {
                    break;
                }
                pos = (int)nextUnpadded;
            }

            return TryBuildLayoutFromChunks(
                littleEndian,
                fmtOffset >= 0 ? data.Slice(fmtOffset, fmtSize) : ReadOnlySpan<byte>.Empty,
                fmtOffset,
                fmtSize,
                vorbOffset >= 0 ? data.Slice(vorbOffset, vorbSize) : ReadOnlySpan<byte>.Empty,
                vorbOffset,
                vorbSize,
                smplOffset >= 0 ? data.Slice(smplOffset, smplSize) : ReadOnlySpan<byte>.Empty,
                smplSize,
                metaOffset >= 0 ? data.Slice(metaOffset, metaSize) : ReadOnlySpan<byte>.Empty,
                metaSize,
                dataOffset,
                dataSize,
                out layout,
                out error);
        }

        private static bool TryParseLayoutFromStream(
            Stream stream,
            out ParsedWemLayout? layout,
            out string? error,
            CancellationToken cancellationToken)
        {
            layout = null;
            error = null;

            long streamLength = stream.Length;
            if (streamLength < 12)
            {
                error = "input is smaller than a RIFF/RIFX header.";
                return false;
            }

            stream.Position = 0;
            Span<byte> riff = stackalloc byte[12];
            if (!TryReadExact(stream, riff))
            {
                error = "input is smaller than a RIFF/RIFX header.";
                return false;
            }

            bool littleEndian;
            if (riff[0] == (byte)'R' && riff[1] == (byte)'I' && riff[2] == (byte)'F' && riff[3] == (byte)'F')
            {
                littleEndian = true;
            }
            else if (riff[0] == (byte)'R' && riff[1] == (byte)'I' && riff[2] == (byte)'F' && riff[3] == (byte)'X')
            {
                littleEndian = false;
            }
            else
            {
                error = "missing RIFF/RIFX signature.";
                return false;
            }

            if (riff[8] != (byte)'W' || riff[9] != (byte)'A' || riff[10] != (byte)'V' || riff[11] != (byte)'E')
            {
                error = "missing WAVE form identifier.";
                return false;
            }

            uint riffBody = ReadU32(riff.Slice(4, 4), littleEndian);
            long riffEnd = Math.Max(12L, Math.Min(streamLength, (long)riffBody + 8L));

            Span<byte> fmtBuf = stackalloc byte[0x42];
            Span<byte> vorbBuf = stackalloc byte[0x34];
            Span<byte> smplBuf = stackalloc byte[60];
            Span<byte> metaBuf = stackalloc byte[8];
            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> padProbe = stackalloc byte[5];

            long fmtOffset = -1;
            int fmtSize = -1;
            int fmtLoaded = 0;
            long vorbOffset = -1;
            int vorbSize = -1;
            int vorbLoaded = 0;
            int smplSize = -1;
            int smplLoaded = 0;
            int metaSize = -1;
            int metaLoaded = 0;
            long dataOffset = -1;
            long dataSize = -1;

            long pos = 12;
            while (pos + 8 <= riffEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();

                stream.Position = pos;
                if (!TryReadExact(stream, chunkHeader))
                {
                    break;
                }

                uint chunkSizeU = ReadU32(chunkHeader.Slice(4, 4), littleEndian);
                long payloadStart = pos + 8;
                if (chunkSizeU > (ulong)(riffEnd - payloadStart))
                {
                    error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                    return false;
                }

                ReadOnlySpan<byte> tag = chunkHeader.Slice(0, 4);
                if (TagEquals(tag, "fmt "))
                {
                    fmtOffset = payloadStart;
                    fmtSize = chunkSizeU <= int.MaxValue ? (int)chunkSizeU : int.MaxValue;
                    fmtLoaded = 0;
                    if (chunkSizeU <= (uint)fmtBuf.Length)
                    {
                        int toRead = (int)chunkSizeU;
                        if (toRead > 0 && !TryReadExact(stream, fmtBuf.Slice(0, toRead)))
                        {
                            error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                            return false;
                        }
                        fmtLoaded = toRead;
                    }
                }
                else if (TagEquals(tag, "vorb"))
                {
                    vorbOffset = payloadStart;
                    vorbSize = chunkSizeU <= int.MaxValue ? (int)chunkSizeU : int.MaxValue;
                    vorbLoaded = 0;
                    if (chunkSizeU <= (uint)vorbBuf.Length)
                    {
                        int toRead = (int)chunkSizeU;
                        if (toRead > 0 && !TryReadExact(stream, vorbBuf.Slice(0, toRead)))
                        {
                            error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                            return false;
                        }
                        vorbLoaded = toRead;
                    }
                }
                else if (TagEquals(tag, "smpl"))
                {
                    smplSize = chunkSizeU <= int.MaxValue ? (int)chunkSizeU : int.MaxValue;
                    smplLoaded = 0;
                    if (chunkSizeU >= 60u)
                    {
                        if (!TryReadExact(stream, smplBuf))
                        {
                            error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                            return false;
                        }
                        smplLoaded = 60;
                    }
                }
                else if (TagEquals(tag, "data"))
                {
                    dataOffset = payloadStart;
                    dataSize = chunkSizeU;
                }
                else if (TagEquals(tag, "meta"))
                {
                    metaSize = chunkSizeU <= int.MaxValue ? (int)chunkSizeU : int.MaxValue;
                    metaLoaded = 0;
                    if (chunkSizeU >= 8u)
                    {
                        if (!TryReadExact(stream, metaBuf))
                        {
                            error = $"RIFF chunk at offset 0x{pos:X} is truncated.";
                            return false;
                        }
                        metaLoaded = 8;
                    }
                }

                long nextUnpadded = payloadStart + (long)chunkSizeU;
                if ((chunkSizeU & 1u) == 1u && nextUnpadded < riffEnd)
                {
                    int probeLen = (int)Math.Min(5L, riffEnd - nextUnpadded);
                    if (probeLen >= 4)
                    {
                        stream.Position = nextUnpadded;
                        if (TryReadExact(stream, padProbe.Slice(0, probeLen)))
                        {
                            bool unpaddedLooksLikeTag = nextUnpadded + 8 <= riffEnd && LooksLikeAsciiFourCc(padProbe.Slice(0, 4));
                            bool paddedLooksLikeTag = nextUnpadded + 9 <= riffEnd && padProbe[0] == 0 && LooksLikeAsciiFourCc(padProbe.Slice(1, 4));
                            if (!unpaddedLooksLikeTag && paddedLooksLikeTag)
                            {
                                nextUnpadded++;
                            }
                        }
                    }
                }

                if (nextUnpadded <= pos || nextUnpadded > riffEnd)
                {
                    break;
                }
                pos = nextUnpadded;
            }

            return TryBuildLayoutFromChunks(
                littleEndian,
                fmtBuf.Slice(0, fmtLoaded),
                fmtOffset,
                fmtSize,
                vorbBuf.Slice(0, vorbLoaded),
                vorbOffset,
                vorbSize,
                smplBuf.Slice(0, smplLoaded),
                smplSize,
                metaBuf.Slice(0, metaLoaded),
                metaSize,
                dataOffset,
                dataSize,
                out layout,
                out error);
        }

        private static bool TryBuildLayoutFromChunks(
            bool littleEndian,
            ReadOnlySpan<byte> fmt,
            long fmtOffset,
            int fmtSize,
            ReadOnlySpan<byte> vorbChunk,
            long vorbOffset,
            int vorbSize,
            ReadOnlySpan<byte> smpl,
            int smplSize,
            ReadOnlySpan<byte> meta,
            int metaSize,
            long dataOffset,
            long dataSize,
            out ParsedWemLayout? layout,
            out string? error)
        {
            layout = null;
            error = null;

            if (fmtOffset < 0 || dataOffset < 0 || dataSize <= 0)
            {
                error = "missing required 'fmt ' or 'data' chunk.";
                return false;
            }

            if (vorbOffset < 0 && fmtSize != 0x42)
            {
                error = $"missing 'vorb' chunk and 'fmt ' size is 0x{fmtSize:X} (expected 0x42 for embedded Vorbis header).";
                return false;
            }

            if (vorbOffset >= 0 && fmtSize != 0x28 && fmtSize != 0x18 && fmtSize != 0x12)
            {
                error = $"unsupported 'fmt ' chunk size 0x{fmtSize:X} with separate 'vorb' chunk.";
                return false;
            }

            if (fmtSize < 0x12 || fmt.Length < fmtSize)
            {
                error = "'fmt ' chunk is too short for Wwise Vorbis.";
                return false;
            }

            ushort codecId = ReadU16(fmt.Slice(0, 2), littleEndian);
            if (codecId != (ushort)WwiseWemCodec.Vorbis)
            {
                error = $"format tag 0x{codecId:X4} is not Wwise Vorbis (0xFFFF).";
                return false;
            }

            int channels = ReadU16(fmt.Slice(2, 2), littleEndian);
            uint sampleRateU = ReadU32(fmt.Slice(4, 4), littleEndian);
            uint avgBytesPerSec = ReadU32(fmt.Slice(8, 4), littleEndian);
            ushort blockAlign = ReadU16(fmt.Slice(12, 2), littleEndian);
            ushort bitsPerSample = ReadU16(fmt.Slice(14, 2), littleEndian);
            ushort cbSize = ReadU16(fmt.Slice(16, 2), littleEndian);

            if (channels <= 0 || channels > 255 || sampleRateU == 0 || sampleRateU > int.MaxValue)
            {
                error = $"invalid audio parameters (channels={channels}, sampleRate={sampleRateU}).";
                return false;
            }

            if (blockAlign != 0 || bitsPerSample != 0)
            {
                error = $"unexpected blockAlign={blockAlign} or bitsPerSample={bitsPerSample} for Wwise Vorbis.";
                return false;
            }

            if (cbSize != fmtSize - 0x12)
            {
                error = $"extra fmt length mismatch (cbSize=0x{cbSize:X}, fmtSize=0x{fmtSize:X}).";
                return false;
            }

            ReadOnlySpan<byte> vorb;
            if (vorbOffset < 0)
            {
                vorbOffset = fmtOffset + 0x18;
                vorbSize = -1;
                vorb = fmt.Slice(0x18, 0x2A);
            }
            else
            {
                if (vorbSize is not (0x28 or 0x2A or 0x2C or 0x32 or 0x34))
                {
                    error = $"unsupported 'vorb' header size 0x{vorbSize:X} (expected 0x28, 0x2A, 0x2C, 0x32, or 0x34).";
                    return false;
                }

                if (vorbChunk.Length < vorbSize)
                {
                    error = "Vorbis header chunk exceeds buffer bounds.";
                    return false;
                }

                vorb = vorbChunk.Slice(0, vorbSize);
            }

            uint sampleCount = ReadU32(vorb.Slice(0, 4), littleEndian);

            bool noGranule = false;
            bool modPackets = false;
            bool headerTriad = false;
            WwiseVorbisPacketHeaderType headerType;
            uint setupOffset;
            uint firstAudioOffset;
            uint uid = 0;
            byte bs0 = 0;
            byte bs1 = 0;

            if (vorbSize is -1 or 0x2A)
            {
                noGranule = true;
                headerType = WwiseVorbisPacketHeaderType.TwoByte;
                uint modSignal = ReadU32(vorb.Slice(0x04, 4), littleEndian);
                setupOffset = ReadU32(vorb.Slice(0x10, 4), littleEndian);
                firstAudioOffset = ReadU32(vorb.Slice(0x14, 4), littleEndian);
                uid = ReadU32(vorb.Slice(0x24, 4), littleEndian);
                bs0 = vorb[0x28];
                bs1 = vorb[0x29];

                if (modSignal != 0x4A && modSignal != 0x4B && modSignal != 0x69 && modSignal != 0x70 && bs0 != bs1)
                {
                    modPackets = true;
                }

                if (metaSize >= 8 && meta.Length >= 8 && vorbSize == -1)
                {
                    uint metaSetupBase = ReadU32(meta.Slice(0, 4), littleEndian);
                    uint metaExtraSize = ReadU32(meta.Slice(4, 4), littleEndian);
                    if (metaSetupBase == setupOffset && (long)setupOffset + metaExtraSize < firstAudioOffset)
                    {
                        setupOffset += metaExtraSize;
                    }
                }
            }
            else if (vorbSize is 0x32 or 0x34)
            {
                headerType = WwiseVorbisPacketHeaderType.SixByte;
                setupOffset = ReadU32(vorb.Slice(0x18, 4), littleEndian);
                firstAudioOffset = ReadU32(vorb.Slice(0x1C, 4), littleEndian);
                uid = ReadU32(vorb.Slice(0x2C, 4), littleEndian);
                bs0 = vorb[0x30];
                bs1 = vorb[0x31];
            }
            else
            {
                headerType = WwiseVorbisPacketHeaderType.EightByte;
                headerTriad = true;
                setupOffset = ReadU32(vorb.Slice(0x18, 4), littleEndian);
                firstAudioOffset = ReadU32(vorb.Slice(0x1C, 4), littleEndian);
            }

            if (!headerTriad)
            {
                if (bs0 < 6 || bs0 > 13 || bs1 < 6 || bs1 > 13 || bs0 > bs1)
                {
                    error = $"invalid Vorbis blocksize exponents ({bs0}, {bs1}).";
                    return false;
                }
            }

            if ((long)setupOffset >= dataSize || firstAudioOffset <= setupOffset || (long)firstAudioOffset > dataSize)
            {
                error = $"invalid packet offsets (setup=0x{setupOffset:X}, firstAudio=0x{firstAudioOffset:X}, dataSize=0x{dataSize:X}).";
                return false;
            }

            bool hasLoop = false;
            uint loopStart = 0;
            uint loopEnd = 0;
            if (smplSize >= 60 && smpl.Length >= 60)
            {
                uint loopCount = ReadU32(smpl.Slice(0x1C, 4), littleEndian);
                if (loopCount > 0)
                {
                    uint rawStart = ReadU32(smpl.Slice(0x2C, 4), littleEndian);
                    uint rawEnd = ReadU32(smpl.Slice(0x30, 4), littleEndian);
                    uint normalizedEnd = rawEnd == 0 ? sampleCount : (rawEnd < sampleCount ? rawEnd + 1 : rawEnd);
                    if (normalizedEnd > rawStart && (sampleCount == 0 || normalizedEnd <= sampleCount))
                    {
                        hasLoop = true;
                        loopStart = rawStart;
                        loopEnd = normalizedEnd;
                    }
                }
            }

            layout = new ParsedWemLayout
            {
                LittleEndian = littleEndian,
                Channels = channels,
                SampleRate = (int)sampleRateU,
                AvgBytesPerSec = avgBytesPerSec,
                SampleCount = sampleCount,
                HasLoop = hasLoop,
                LoopStart = loopStart,
                LoopEnd = loopEnd,
                FmtOffset = fmtOffset,
                FmtSize = fmtSize,
                VorbOffset = vorbOffset,
                VorbSize = vorbSize,
                DataOffset = dataOffset,
                DataSize = dataSize,
                SetupPacketOffset = setupOffset,
                FirstAudioPacketOffset = firstAudioOffset,
                Uid = uid,
                BlockSize0Pow = bs0,
                BlockSize1Pow = bs1,
                HeaderTriadPresent = headerTriad,
                NoGranule = noGranule,
                ModPackets = modPackets,
                HeaderType = headerType
            };
            return true;
        }

        private static bool TryReconstructHeadersFromStream(
            Stream wemStream,
            ParsedWemLayout layout,
            out ReconstructedHeaders? headers,
            out string? error)
        {
            headers = null;
            long setupStart = layout.DataOffset + layout.SetupPacketOffset;
            long headerSpanLength = (long)layout.FirstAudioPacketOffset - layout.SetupPacketOffset;
            if (headerSpanLength <= 0 || headerSpanLength > int.MaxValue || setupStart + headerSpanLength > layout.DataOffset + layout.DataSize)
            {
                error = "setup packet payload bounds are invalid.";
                return false;
            }

            int len = (int)headerSpanLength;
            byte[] rented = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                wemStream.Position = setupStart;
                if (!TryReadExact(wemStream, rented.AsSpan(0, len)))
                {
                    error = "setup packet payload is truncated.";
                    return false;
                }

                var headerLayout = new ParsedWemLayout
                {
                    LittleEndian = layout.LittleEndian,
                    Channels = layout.Channels,
                    SampleRate = layout.SampleRate,
                    AvgBytesPerSec = layout.AvgBytesPerSec,
                    SampleCount = layout.SampleCount,
                    HasLoop = layout.HasLoop,
                    LoopStart = layout.LoopStart,
                    LoopEnd = layout.LoopEnd,
                    FmtOffset = layout.FmtOffset,
                    FmtSize = layout.FmtSize,
                    VorbOffset = layout.VorbOffset,
                    VorbSize = layout.VorbSize,
                    DataOffset = 0,
                    DataSize = len,
                    SetupPacketOffset = 0,
                    FirstAudioPacketOffset = (uint)len,
                    Uid = layout.Uid,
                    BlockSize0Pow = layout.BlockSize0Pow,
                    BlockSize1Pow = layout.BlockSize1Pow,
                    HeaderTriadPresent = layout.HeaderTriadPresent,
                    NoGranule = layout.NoGranule,
                    ModPackets = layout.ModPackets,
                    HeaderType = layout.HeaderType
                };

                return TryReconstructHeaders(rented.AsSpan(0, len), headerLayout, out headers, out error);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static bool TryReconstructHeaders(
            ReadOnlySpan<byte> wemData,
            ParsedWemLayout layout,
            out ReconstructedHeaders? headers,
            out string? error)
        {
            headers = null;
            error = null;

            if (layout.HeaderTriadPresent)
            {
                return TryReadHeaderTriad(wemData, layout, out headers, out error);
            }

            int dataEnd = (int)layout.DataOffset + (int)layout.DataSize;
            int setupPos = (int)layout.DataOffset + (int)layout.SetupPacketOffset;
            if (!TryReadPacketHeader(wemData, setupPos, dataEnd, layout.HeaderType, layout.LittleEndian,
                out int hdrSize, out int setupSize, out uint setupGranule))
            {
                error = "setup packet header is truncated.";
                return false;
            }

            if (setupGranule != 0)
            {
                error = $"setup packet granule must be 0 (found {setupGranule}).";
                return false;
            }

            int setupPayloadStart = setupPos + hdrSize;
            int setupNextOffset = setupPayloadStart + setupSize;
            if (setupSize <= 0 || setupNextOffset > dataEnd)
            {
                error = "setup packet payload bounds are invalid.";
                return false;
            }

            if (setupNextOffset != (int)layout.DataOffset + (int)layout.FirstAudioPacketOffset)
            {
                error = $"first audio packet offset (0x{layout.FirstAudioPacketOffset:X}) does not immediately follow setup packet (0x{setupNextOffset - (int)layout.DataOffset:X}).";
                return false;
            }

            ReadOnlySpan<byte> setupPayload = wemData.Slice(setupPayloadStart, setupSize);

            // Determine candidate setup modes in priority order.
            var candidates = new List<WwiseVorbisSetupMode>(4);
            bool looksLikeFullBcv = setupPayload.Length >= 4
                && setupPayload[1] == 0x42
                && setupPayload[2] == 0x43
                && setupPayload[3] == 0x56; // 0x564342 ("BCV")

            if (looksLikeFullBcv)
            {
                candidates.Add(WwiseVorbisSetupMode.FullSetup);
            }

            if (layout.VorbSize == -1)
            {
                // Wwise v62+ embedded fmt(0x42) uses aoTuV 6.03 by default; early v56 may use standard.
                candidates.Add(WwiseVorbisSetupMode.ExternalAoTuV603);
                candidates.Add(WwiseVorbisSetupMode.ExternalStandard);
                candidates.Add(WwiseVorbisSetupMode.InlineCodebooks);
            }
            else if (layout.VorbSize == 0x2A)
            {
                // Separate vorb(0x2A) was introduced in v53 (standard codebooks) and later aoTuV 6.03.
                candidates.Add(WwiseVorbisSetupMode.ExternalStandard);
                candidates.Add(WwiseVorbisSetupMode.ExternalAoTuV603);
                candidates.Add(WwiseVorbisSetupMode.InlineCodebooks);
            }
            else
            {
                // Separate vorb(0x32 / 0x34): v38 (full), v44 (inline), v48/v52 (external standard).
                if (setupSize > 0x200)
                {
                    candidates.Add(WwiseVorbisSetupMode.InlineCodebooks);
                    candidates.Add(WwiseVorbisSetupMode.ExternalStandard);
                    candidates.Add(WwiseVorbisSetupMode.ExternalAoTuV603);
                }
                else
                {
                    candidates.Add(WwiseVorbisSetupMode.ExternalStandard);
                    candidates.Add(WwiseVorbisSetupMode.InlineCodebooks);
                    candidates.Add(WwiseVorbisSetupMode.ExternalAoTuV603);
                }
            }

            string? lastError = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var mode = candidates[i];
                if (TryBuildSetupPacket(setupPayload, layout.Channels, mode, out byte[] setupPacket, out bool[]? modeBlockFlag, out int modeBits, out string? modeErr))
                {
                    // Modified packets require parsed modeBlockFlag (FullSetup never uses modPackets).
                    if (layout.ModPackets && modeBlockFlag == null)
                    {
                        lastError = "modified packet format requires stripped setup mode table.";
                        continue;
                    }

                    headers = new ReconstructedHeaders
                    {
                        IdentPacket = BuildIdentificationPacket(
                            (byte)layout.Channels,
                            layout.SampleRate,
                            layout.AvgBytesPerSec * 8u,
                            layout.BlockSize0Pow,
                            layout.BlockSize1Pow),
                        CommentPacket = BuildCommentPacket(VendorName, layout.HasLoop, layout.LoopStart, layout.LoopEnd),
                        SetupPacket = setupPacket,
                        ModeBlockFlag = modeBlockFlag,
                        ModeBits = modeBits,
                        BlockSize0Pow = layout.BlockSize0Pow,
                        BlockSize1Pow = layout.BlockSize1Pow,
                        SetupMode = mode
                    };
                    return true;
                }

                lastError ??= modeErr;
            }

            error = lastError ?? "unable to reconstruct Vorbis setup packet from any supported codebook mode.";
            return false;
        }

        private static bool TryReadHeaderTriad(
            ReadOnlySpan<byte> wemData,
            ParsedWemLayout layout,
            out ReconstructedHeaders? headers,
            out string? error)
        {
            headers = null;
            error = null;
            int dataEnd = (int)layout.DataOffset + (int)layout.DataSize;
            int pos = (int)layout.DataOffset + (int)layout.SetupPacketOffset;

            // 1. Identification packet
            if (!TryReadPacketHeader(wemData, pos, dataEnd, WwiseVorbisPacketHeaderType.EightByte, layout.LittleEndian,
                out int idHdr, out int idSize, out uint idGranule)
                || idGranule != 0
                || idSize < 30
                || pos + idHdr + idSize > dataEnd)
            {
                error = "header triad identification packet is invalid or truncated.";
                return false;
            }

            ReadOnlySpan<byte> idSpan = wemData.Slice(pos + idHdr, idSize);
            if (idSpan[0] != 1 || !idSpan.Slice(1, 6).SequenceEqual(VorbisMagic))
            {
                error = "header triad identification packet does not begin with Vorbis header signature.";
                return false;
            }

            int bs0 = idSpan[28] & 0x0F;
            int bs1 = (idSpan[28] >> 4) & 0x0F;
            if (bs0 < 6 || bs0 > 13 || bs1 < 6 || bs1 > 13 || bs0 > bs1)
            {
                error = $"header triad identification packet has invalid blocksizes ({bs0}, {bs1}).";
                return false;
            }

            byte[] identPacket = idSpan.ToArray();
            pos += idHdr + idSize;

            // 2. Comment packet
            if (!TryReadPacketHeader(wemData, pos, dataEnd, WwiseVorbisPacketHeaderType.EightByte, layout.LittleEndian,
                out int cmHdr, out int cmSize, out uint cmGranule)
                || cmGranule != 0
                || cmSize < 16
                || pos + cmHdr + cmSize > dataEnd)
            {
                error = "header triad comment packet is invalid or truncated.";
                return false;
            }

            ReadOnlySpan<byte> cmSpan = wemData.Slice(pos + cmHdr, cmSize);
            if (cmSpan[0] != 3 || !cmSpan.Slice(1, 6).SequenceEqual(VorbisMagic))
            {
                error = "header triad comment packet does not begin with Vorbis header signature.";
                return false;
            }

            byte[] commentPacket = cmSpan.ToArray();
            pos += cmHdr + cmSize;

            // 3. Setup packet
            if (!TryReadPacketHeader(wemData, pos, dataEnd, WwiseVorbisPacketHeaderType.EightByte, layout.LittleEndian,
                out int spHdr, out int spSize, out uint spGranule)
                || spGranule != 0
                || spSize < 16
                || pos + spHdr + spSize > dataEnd)
            {
                error = "header triad setup packet is invalid or truncated.";
                return false;
            }

            ReadOnlySpan<byte> spSpan = wemData.Slice(pos + spHdr, spSize);
            if (spSpan[0] != 5 || !spSpan.Slice(1, 6).SequenceEqual(VorbisMagic))
            {
                error = "header triad setup packet does not begin with Vorbis header signature.";
                return false;
            }

            int afterSetup = pos + spHdr + spSize;
            if (afterSetup != (int)layout.DataOffset + (int)layout.FirstAudioPacketOffset)
            {
                error = "first audio packet does not immediately follow header triad.";
                return false;
            }

            // Validate codebooks inside the triad setup packet so corrupt payloads fail closed.
            var reader = new LsbBitReader(spSpan.Slice(7));
            var dummyWriter = new LsbBitWriter(spSpan.Length + 64);
            if (!reader.TryReadBits(8, out uint cbCountLess1))
            {
                error = "header triad setup packet is truncated before codebook count.";
                return false;
            }
            int cbCount = (int)cbCountLess1 + 1;
            for (int i = 0; i < cbCount; i++)
            {
                if (!TryCopyFullCodebook(ref reader, dummyWriter, out error))
                {
                    return false;
                }
            }

            headers = new ReconstructedHeaders
            {
                IdentPacket = identPacket,
                CommentPacket = commentPacket,
                SetupPacket = spSpan.ToArray(),
                ModeBlockFlag = null,
                ModeBits = 0,
                BlockSize0Pow = bs0,
                BlockSize1Pow = bs1,
                SetupMode = WwiseVorbisSetupMode.HeaderTriad
            };
            return true;
        }

        private static bool TryBuildSetupPacket(
            ReadOnlySpan<byte> setupPayload,
            int channels,
            WwiseVorbisSetupMode mode,
            out byte[] setupPacket,
            out bool[]? modeBlockFlag,
            out int modeBits,
            out string? error)
        {
            setupPacket = Array.Empty<byte>();
            modeBlockFlag = null;
            modeBits = 0;
            error = null;

            var reader = new LsbBitReader(setupPayload);
            var writer = new LsbBitWriter(Math.Max(2048, setupPayload.Length * 16));

            // Vorbis packet type 5 + "vorbis"
            writer.WriteBits(5u, 8);
            for (int i = 0; i < VorbisMagic.Length; i++)
            {
                writer.WriteBits(VorbisMagic[i], 8);
            }

            // 1. Codebooks
            if (!reader.TryReadBits(8, out uint codebookCountLess1))
            {
                error = "truncated setup packet before codebook count.";
                return false;
            }
            writer.WriteBits(codebookCountLess1, 8);
            int codebookCount = (int)codebookCountLess1 + 1;

            if (mode == WwiseVorbisSetupMode.FullSetup)
            {
                for (int i = 0; i < codebookCount; i++)
                {
                    if (!TryCopyFullCodebook(ref reader, writer, out error))
                    {
                        return false;
                    }
                }
            }
            else if (mode == WwiseVorbisSetupMode.InlineCodebooks)
            {
                for (int i = 0; i < codebookCount; i++)
                {
                    if (!TryRebuildCompactCodebook(ref reader, expectedByteSize: 0, writer, out error))
                    {
                        return false;
                    }
                }
            }
            else
            {
                var cbSet = mode == WwiseVorbisSetupMode.ExternalAoTuV603
                    ? WwiseVorbisCodebookSet.AoTuV603
                    : WwiseVorbisCodebookSet.Standard;

                for (int i = 0; i < codebookCount; i++)
                {
                    if (!reader.TryReadBits(10, out uint codebookId))
                    {
                        error = "truncated setup packet reading external codebook ID.";
                        return false;
                    }

                    if (!WwiseVorbisCodebookTable.TryGetCodebook(cbSet, (int)codebookId, out var packedCb))
                    {
                        error = $"external codebook ID {codebookId} not found in {cbSet} library.";
                        return false;
                    }

                    var cbReader = new LsbBitReader(packedCb);
                    if (!TryRebuildCompactCodebook(ref cbReader, packedCb.Length, writer, out error))
                    {
                        return false;
                    }
                }
            }

            // 2. Time domain transforms (placeholder in Vorbis I)
            writer.WriteBits(0u, 6);
            writer.WriteBits(0u, 16);

            if (mode == WwiseVorbisSetupMode.FullSetup)
            {
                int totalSetupBits = setupPayload.Length * 8;
                while (reader.TotalBitsRead < totalSetupBits)
                {
                    if (!reader.TryReadBits(1, out uint bit))
                    {
                        error = "truncated full setup packet tail.";
                        return false;
                    }
                    writer.WriteBits(bit, 1);
                }

                writer.PadToByte();
                setupPacket = writer.ToArray();
                return true;
            }

            // 3. Floors (always floor type 1 in Wwise Vorbis)
            if (!reader.TryReadBits(6, out uint floorCountLess1))
            {
                error = "truncated setup packet before floor count.";
                return false;
            }
            writer.WriteBits(floorCountLess1, 6);
            int floorCount = (int)floorCountLess1 + 1;

            Span<int> partitionClassList = stackalloc int[32];
            Span<int> classDimensionsList = stackalloc int[16];

            for (int i = 0; i < floorCount; i++)
            {
                writer.WriteBits(1u, 16); // floor_type = 1

                if (!reader.TryReadBits(5, out uint partitionsU))
                {
                    error = "truncated floor1 partitions.";
                    return false;
                }
                writer.WriteBits(partitionsU, 5);
                int partitions = (int)partitionsU;

                int maxClass = -1;
                for (int j = 0; j < partitions; j++)
                {
                    if (!reader.TryReadBits(4, out uint cls))
                    {
                        error = "truncated floor1 partition class.";
                        return false;
                    }
                    writer.WriteBits(cls, 4);
                    partitionClassList[j] = (int)cls;
                    if ((int)cls > maxClass)
                    {
                        maxClass = (int)cls;
                    }
                }

                for (int j = 0; j <= maxClass; j++)
                {
                    if (!reader.TryReadBits(3, out uint classDimLess1)
                        || !reader.TryReadBits(2, out uint classSubclasses))
                    {
                        error = "truncated floor1 class definition.";
                        return false;
                    }
                    writer.WriteBits(classDimLess1, 3);
                    writer.WriteBits(classSubclasses, 2);
                    classDimensionsList[j] = (int)classDimLess1 + 1;

                    if (classSubclasses != 0)
                    {
                        if (!reader.TryReadBits(8, out uint masterbook))
                        {
                            error = "truncated floor1 masterbook.";
                            return false;
                        }
                        writer.WriteBits(masterbook, 8);
                        if (masterbook >= (uint)codebookCount)
                        {
                            error = $"invalid floor1 masterbook index {masterbook} (codebooks={codebookCount}).";
                            return false;
                        }
                    }

                    int subclassEntries = 1 << (int)classSubclasses;
                    for (int k = 0; k < subclassEntries; k++)
                    {
                        if (!reader.TryReadBits(8, out uint subclassBookPlus1))
                        {
                            error = "truncated floor1 subclass book.";
                            return false;
                        }
                        writer.WriteBits(subclassBookPlus1, 8);
                        int subclassBook = (int)subclassBookPlus1 - 1;
                        if (subclassBook >= 0 && subclassBook >= codebookCount)
                        {
                            error = $"invalid floor1 subclass book index {subclassBook} (codebooks={codebookCount}).";
                            return false;
                        }
                    }
                }

                if (!reader.TryReadBits(2, out uint multiplierLess1)
                    || !reader.TryReadBits(4, out uint rangeBits))
                {
                    error = "truncated floor1 rangebits.";
                    return false;
                }
                writer.WriteBits(multiplierLess1, 2);
                writer.WriteBits(rangeBits, 4);

                for (int j = 0; j < partitions; j++)
                {
                    int dims = classDimensionsList[partitionClassList[j]];
                    for (int k = 0; k < dims; k++)
                    {
                        if (!reader.TryReadBits((int)rangeBits, out uint xVal))
                        {
                            error = "truncated floor1 X list.";
                            return false;
                        }
                        writer.WriteBits(xVal, (int)rangeBits);
                    }
                }
            }

            // 4. Residues
            if (!reader.TryReadBits(6, out uint residueCountLess1))
            {
                error = "truncated setup packet before residue count.";
                return false;
            }
            writer.WriteBits(residueCountLess1, 6);
            int residueCount = (int)residueCountLess1 + 1;

            Span<int> residueCascade = stackalloc int[64];
            for (int i = 0; i < residueCount; i++)
            {
                if (!reader.TryReadBits(2, out uint residueType))
                {
                    error = "truncated residue type.";
                    return false;
                }
                writer.WriteBits(residueType, 16);
                if (residueType > 2)
                {
                    error = $"invalid residue type {residueType}.";
                    return false;
                }

                if (!reader.TryReadBits(24, out uint resBegin)
                    || !reader.TryReadBits(24, out uint resEnd)
                    || !reader.TryReadBits(24, out uint resPartitionSizeLess1)
                    || !reader.TryReadBits(6, out uint resClassificationsLess1)
                    || !reader.TryReadBits(8, out uint resClassbook))
                {
                    error = "truncated residue header.";
                    return false;
                }

                writer.WriteBits(resBegin, 24);
                writer.WriteBits(resEnd, 24);
                writer.WriteBits(resPartitionSizeLess1, 24);
                writer.WriteBits(resClassificationsLess1, 6);
                writer.WriteBits(resClassbook, 8);

                if (resClassbook >= (uint)codebookCount)
                {
                    error = $"invalid residue classbook {resClassbook} (codebooks={codebookCount}).";
                    return false;
                }

                int classifications = (int)resClassificationsLess1 + 1;
                for (int j = 0; j < classifications; j++)
                {
                    if (!reader.TryReadBits(3, out uint lowBits)
                        || !reader.TryReadBits(1, out uint bitFlag))
                    {
                        error = "truncated residue cascade.";
                        return false;
                    }
                    writer.WriteBits(lowBits, 3);
                    writer.WriteBits(bitFlag, 1);

                    uint highBits = 0;
                    if (bitFlag != 0)
                    {
                        if (!reader.TryReadBits(5, out highBits))
                        {
                            error = "truncated residue cascade high bits.";
                            return false;
                        }
                        writer.WriteBits(highBits, 5);
                    }

                    residueCascade[j] = (int)(highBits * 8u + lowBits);
                }

                for (int j = 0; j < classifications; j++)
                {
                    int cascade = residueCascade[j];
                    for (int k = 0; k < 8; k++)
                    {
                        if ((cascade & (1 << k)) != 0)
                        {
                            if (!reader.TryReadBits(8, out uint resBook))
                            {
                                error = "truncated residue book.";
                                return false;
                            }
                            writer.WriteBits(resBook, 8);
                            if (resBook >= (uint)codebookCount)
                            {
                                error = $"invalid residue book {resBook} (codebooks={codebookCount}).";
                                return false;
                            }
                        }
                    }
                }
            }

            // 5. Mappings (always mapping type 0)
            if (!reader.TryReadBits(6, out uint mappingCountLess1))
            {
                error = "truncated setup packet before mapping count.";
                return false;
            }
            writer.WriteBits(mappingCountLess1, 6);
            int mappingCount = (int)mappingCountLess1 + 1;
            int channelBits = ILog(channels - 1);

            for (int i = 0; i < mappingCount; i++)
            {
                writer.WriteBits(0u, 16); // mapping_type = 0

                if (!reader.TryReadBits(1, out uint submapsFlag))
                {
                    error = "truncated mapping submaps flag.";
                    return false;
                }
                writer.WriteBits(submapsFlag, 1);

                int submaps = 1;
                if (submapsFlag != 0)
                {
                    if (!reader.TryReadBits(4, out uint submapsLess1))
                    {
                        error = "truncated mapping submaps count.";
                        return false;
                    }
                    writer.WriteBits(submapsLess1, 4);
                    submaps = (int)submapsLess1 + 1;
                }

                if (!reader.TryReadBits(1, out uint couplingFlag))
                {
                    error = "truncated mapping coupling flag.";
                    return false;
                }
                writer.WriteBits(couplingFlag, 1);

                if (couplingFlag != 0)
                {
                    if (!reader.TryReadBits(8, out uint couplingStepsLess1))
                    {
                        error = "truncated mapping coupling steps.";
                        return false;
                    }
                    writer.WriteBits(couplingStepsLess1, 8);
                    int couplingSteps = (int)couplingStepsLess1 + 1;

                    for (int j = 0; j < couplingSteps; j++)
                    {
                        if (!reader.TryReadBits(channelBits, out uint magnitude)
                            || !reader.TryReadBits(channelBits, out uint angle))
                        {
                            error = "truncated mapping coupling channels.";
                            return false;
                        }
                        writer.WriteBits(magnitude, channelBits);
                        writer.WriteBits(angle, channelBits);

                        if (angle == magnitude || magnitude >= (uint)channels || angle >= (uint)channels)
                        {
                            error = $"invalid mapping coupling (mag={magnitude}, angle={angle}, channels={channels}).";
                            return false;
                        }
                    }
                }

                if (!reader.TryReadBits(2, out uint mappingReserved))
                {
                    error = "truncated mapping reserved field.";
                    return false;
                }
                writer.WriteBits(mappingReserved, 2);
                if (mappingReserved != 0)
                {
                    error = $"non-zero mapping reserved field ({mappingReserved}).";
                    return false;
                }

                if (submaps > 1)
                {
                    for (int j = 0; j < channels; j++)
                    {
                        if (!reader.TryReadBits(4, out uint mux))
                        {
                            error = "truncated mapping mux.";
                            return false;
                        }
                        writer.WriteBits(mux, 4);
                        if (mux >= (uint)submaps)
                        {
                            error = $"mapping mux {mux} >= submaps {submaps}.";
                            return false;
                        }
                    }
                }

                for (int j = 0; j < submaps; j++)
                {
                    if (!reader.TryReadBits(8, out uint timeConfig)
                        || !reader.TryReadBits(8, out uint floorNum)
                        || !reader.TryReadBits(8, out uint residueNum))
                    {
                        error = "truncated mapping submap table.";
                        return false;
                    }
                    writer.WriteBits(timeConfig, 8);
                    writer.WriteBits(floorNum, 8);
                    writer.WriteBits(residueNum, 8);

                    if (floorNum >= (uint)floorCount)
                    {
                        error = $"invalid mapping floor {floorNum} (floors={floorCount}).";
                        return false;
                    }
                    if (residueNum >= (uint)residueCount)
                    {
                        error = $"invalid mapping residue {residueNum} (residues={residueCount}).";
                        return false;
                    }
                }
            }

            // 6. Modes
            if (!reader.TryReadBits(6, out uint modeCountLess1))
            {
                error = "truncated setup packet before mode count.";
                return false;
            }
            writer.WriteBits(modeCountLess1, 6);
            int modeCount = (int)modeCountLess1 + 1;

            var blockFlags = new bool[modeCount];
            for (int i = 0; i < modeCount; i++)
            {
                if (!reader.TryReadBits(1, out uint blockFlag)
                    || !reader.TryReadBits(8, out uint mapping))
                {
                    error = "truncated mode entry.";
                    return false;
                }

                writer.WriteBits(blockFlag, 1);
                writer.WriteBits(0u, 16); // windowtype = 0
                writer.WriteBits(0u, 16); // transformtype = 0
                writer.WriteBits(mapping, 8);

                if (mapping >= (uint)mappingCount)
                {
                    error = $"invalid mode mapping {mapping} (mappings={mappingCount}).";
                    return false;
                }

                blockFlags[i] = blockFlag != 0;
            }

            // Framing bit = 1
            writer.WriteBits(1u, 1);
            writer.PadToByte();

            // Exact setup packet byte consumption validation (ww2ogg invariant)
            int consumedBytes = (reader.TotalBitsRead + 7) / 8;
            if (consumedBytes != setupPayload.Length)
            {
                error = $"setup packet size mismatch (consumed {consumedBytes} bytes, expected {setupPayload.Length}).";
                return false;
            }

            modeBlockFlag = blockFlags;
            modeBits = ILog(modeCount - 1);
            setupPacket = writer.ToArray();
            return true;
        }

        private static bool TryCopyFullCodebook(ref LsbBitReader reader, LsbBitWriter writer, out string? error)
        {
            error = null;
            if (!reader.TryReadBits(24, out uint id)
                || !reader.TryReadBits(16, out uint dimensions)
                || !reader.TryReadBits(24, out uint entries))
            {
                error = "truncated full Vorbis codebook header.";
                return false;
            }

            if (id != 0x564342u)
            {
                error = $"invalid Vorbis codebook syncword 0x{id:X6} (expected 0x564342).";
                return false;
            }

            writer.WriteBits(id, 24);
            writer.WriteBits(dimensions, 16);
            writer.WriteBits(entries, 24);

            if (!reader.TryReadBits(1, out uint ordered))
            {
                error = "truncated full codebook ordered flag.";
                return false;
            }
            writer.WriteBits(ordered, 1);

            if (ordered != 0)
            {
                if (!reader.TryReadBits(5, out uint initialLength))
                {
                    error = "truncated full codebook ordered initial length.";
                    return false;
                }
                writer.WriteBits(initialLength, 5);

                uint currentEntry = 0;
                while (currentEntry < entries)
                {
                    int bits = ILog((int)(entries - currentEntry));
                    if (!reader.TryReadBits(bits, out uint count))
                    {
                        error = "truncated full codebook ordered run count.";
                        return false;
                    }
                    writer.WriteBits(count, bits);
                    currentEntry += count;
                    if (currentEntry > entries)
                    {
                        error = "full codebook ordered run exceeds entry count.";
                        return false;
                    }
                }
            }
            else
            {
                if (!reader.TryReadBits(1, out uint sparse))
                {
                    error = "truncated full codebook sparse flag.";
                    return false;
                }
                writer.WriteBits(sparse, 1);

                for (uint i = 0; i < entries; i++)
                {
                    bool present = true;
                    if (sparse != 0)
                    {
                        if (!reader.TryReadBits(1, out uint presentBit))
                        {
                            error = "truncated full codebook sparse presence bit.";
                            return false;
                        }
                        writer.WriteBits(presentBit, 1);
                        present = presentBit != 0;
                    }

                    if (present)
                    {
                        if (!reader.TryReadBits(5, out uint cwLen))
                        {
                            error = "truncated full codebook codeword length.";
                            return false;
                        }
                        writer.WriteBits(cwLen, 5);
                    }
                }
            }

            if (!reader.TryReadBits(4, out uint lookupType))
            {
                error = "truncated full codebook lookup type.";
                return false;
            }
            writer.WriteBits(lookupType, 4);

            if (lookupType == 1)
            {
                if (dimensions == 0)
                {
                    error = "full codebook lookup type 1 has zero dimensions.";
                    return false;
                }
                if (!CopyCodebookLookupType1(ref reader, writer, entries, dimensions, out error))
                {
                    return false;
                }
            }
            else if (lookupType != 0)
            {
                error = $"unsupported full codebook lookup type {lookupType}.";
                return false;
            }

            return true;
        }

        private static bool TryRebuildCompactCodebook(ref LsbBitReader reader, int expectedByteSize, LsbBitWriter writer, out string? error)
        {
            error = null;
            if (!reader.TryReadBits(4, out uint dimensions)
                || !reader.TryReadBits(14, out uint entries))
            {
                error = "truncated compact Vorbis codebook header.";
                return false;
            }

            writer.WriteBits(0x564342u, 24); // "BCV"
            writer.WriteBits(dimensions, 16);
            writer.WriteBits(entries, 24);

            if (!reader.TryReadBits(1, out uint ordered))
            {
                error = "truncated compact codebook ordered flag.";
                return false;
            }
            writer.WriteBits(ordered, 1);

            if (ordered != 0)
            {
                if (!reader.TryReadBits(5, out uint initialLength))
                {
                    error = "truncated compact codebook ordered initial length.";
                    return false;
                }
                writer.WriteBits(initialLength, 5);

                uint currentEntry = 0;
                while (currentEntry < entries)
                {
                    int bits = ILog((int)(entries - currentEntry));
                    if (!reader.TryReadBits(bits, out uint count))
                    {
                        error = "truncated compact codebook ordered count.";
                        return false;
                    }
                    writer.WriteBits(count, bits);
                    currentEntry += count;
                    if (currentEntry > entries)
                    {
                        error = "compact codebook ordered run exceeds entry count.";
                        return false;
                    }
                }
            }
            else
            {
                if (!reader.TryReadBits(3, out uint codewordLengthBits)
                    || !reader.TryReadBits(1, out uint sparse))
                {
                    error = "truncated compact codebook unordered header.";
                    return false;
                }

                if (codewordLengthBits == 0 || codewordLengthBits > 5)
                {
                    error = $"invalid compact codebook codeword length width {codewordLengthBits}.";
                    return false;
                }

                writer.WriteBits(sparse, 1);

                for (uint i = 0; i < entries; i++)
                {
                    bool present = true;
                    if (sparse != 0)
                    {
                        if (!reader.TryReadBits(1, out uint presentBit))
                        {
                            error = "truncated compact codebook sparse bit.";
                            return false;
                        }
                        writer.WriteBits(presentBit, 1);
                        present = presentBit != 0;
                    }

                    if (present)
                    {
                        if (!reader.TryReadBits((int)codewordLengthBits, out uint cwLen))
                        {
                            error = "truncated compact codebook codeword length.";
                            return false;
                        }
                        writer.WriteBits(cwLen, 5);
                    }
                }
            }

            if (!reader.TryReadBits(1, out uint lookupType))
            {
                error = "truncated compact codebook lookup type.";
                return false;
            }
            writer.WriteBits(lookupType, 4);

            if (lookupType == 1)
            {
                if (dimensions == 0)
                {
                    error = "compact codebook lookup type 1 has zero dimensions.";
                    return false;
                }
                if (!CopyCodebookLookupType1(ref reader, writer, entries, dimensions, out error))
                {
                    return false;
                }
            }

            if (expectedByteSize != 0)
            {
                int actualBytes = (reader.TotalBitsRead / 8) + 1;
                if (actualBytes != expectedByteSize)
                {
                    error = $"packed codebook size mismatch (read {actualBytes} bytes, expected {expectedByteSize}).";
                    return false;
                }
            }

            return true;
        }

        private static bool CopyCodebookLookupType1(
            ref LsbBitReader reader,
            LsbBitWriter writer,
            uint entries,
            uint dimensions,
            out string? error)
        {
            error = null;
            if (!reader.TryReadBits(32, out uint min)
                || !reader.TryReadBits(32, out uint max)
                || !reader.TryReadBits(4, out uint valueLengthLess1)
                || !reader.TryReadBits(1, out uint sequenceFlag))
            {
                error = "truncated codebook lookup type 1 header.";
                return false;
            }

            writer.WriteBits(min, 32);
            writer.WriteBits(max, 32);
            writer.WriteBits(valueLengthLess1, 4);
            writer.WriteBits(sequenceFlag, 1);

            uint quantvals = ComputeLookup1Quantvals(entries, dimensions);
            int valBits = (int)valueLengthLess1 + 1;
            for (uint i = 0; i < quantvals; i++)
            {
                if (!reader.TryReadBits(valBits, out uint val))
                {
                    error = "truncated codebook lookup type 1 quantvals.";
                    return false;
                }
                writer.WriteBits(val, valBits);
            }

            return true;
        }

        private static bool HasAtLeastOneValidAudioPacket(
            ReadOnlySpan<byte> wemData,
            ParsedWemLayout layout,
            ReconstructedHeaders headers)
        {
            int dataOffset = (int)layout.DataOffset;
            int dataEnd = dataOffset + (int)layout.DataSize;
            int offset = dataOffset + (int)layout.FirstAudioPacketOffset;
            if (offset < dataOffset || offset >= dataEnd)
            {
                return false;
            }

            if (!TryReadPacketHeader(wemData, offset, dataEnd, layout.HeaderType, layout.LittleEndian,
                out int hdrSize, out int pktSize, out _))
            {
                return false;
            }

            int payloadStart = offset + hdrSize;
            if (pktSize <= 0 || payloadStart + pktSize > dataEnd)
            {
                return false;
            }

            if (layout.ModPackets && headers.ModeBlockFlag != null)
            {
                int modeBits = headers.ModeBits;
                int mode = modeBits == 0 ? 0 : (wemData[payloadStart] & ((1 << modeBits) - 1));
                if ((uint)mode >= (uint)headers.ModeBlockFlag.Length)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryReadPacketHeader(
            ReadOnlySpan<byte> data,
            int offset,
            int limit,
            WwiseVorbisPacketHeaderType headerType,
            bool littleEndian,
            out int headerSize,
            out int packetSize,
            out uint granule)
        {
            headerSize = 0;
            packetSize = 0;
            granule = 0;

            switch (headerType)
            {
                case WwiseVorbisPacketHeaderType.TwoByte:
                    if (offset < 0 || offset + 2 > limit) return false;
                    headerSize = 2;
                    packetSize = ReadU16(data.Slice(offset, 2), littleEndian);
                    granule = 0;
                    return true;

                case WwiseVorbisPacketHeaderType.SixByte:
                    if (offset < 0 || offset + 6 > limit) return false;
                    headerSize = 6;
                    packetSize = ReadU16(data.Slice(offset, 2), littleEndian);
                    granule = ReadU32(data.Slice(offset + 2, 4), littleEndian);
                    return true;

                case WwiseVorbisPacketHeaderType.EightByte:
                    if (offset < 0 || offset + 8 > limit) return false;
                    headerSize = 8;
                    uint sizeU = ReadU32(data.Slice(offset, 4), littleEndian);
                    if (sizeU > (uint)(limit - (offset + 8))) return false;
                    packetSize = (int)sizeU;
                    granule = ReadU32(data.Slice(offset + 4, 4), littleEndian);
                    return true;

                default:
                    return false;
            }
        }

        private static bool TryReadPacketHeaderFromStream(
            Stream stream,
            long offset,
            long limit,
            WwiseVorbisPacketHeaderType headerType,
            bool littleEndian,
            out int headerSize,
            out int packetSize,
            out uint granule)
        {
            headerSize = 0;
            packetSize = 0;
            granule = 0;

            Span<byte> hdr = stackalloc byte[8];
            switch (headerType)
            {
                case WwiseVorbisPacketHeaderType.TwoByte:
                    if (offset < 0 || offset + 2 > limit) return false;
                    stream.Position = offset;
                    if (!TryReadExact(stream, hdr.Slice(0, 2))) return false;
                    headerSize = 2;
                    packetSize = ReadU16(hdr.Slice(0, 2), littleEndian);
                    granule = 0;
                    return true;

                case WwiseVorbisPacketHeaderType.SixByte:
                    if (offset < 0 || offset + 6 > limit) return false;
                    stream.Position = offset;
                    if (!TryReadExact(stream, hdr.Slice(0, 6))) return false;
                    headerSize = 6;
                    packetSize = ReadU16(hdr.Slice(0, 2), littleEndian);
                    granule = ReadU32(hdr.Slice(2, 4), littleEndian);
                    return true;

                case WwiseVorbisPacketHeaderType.EightByte:
                    if (offset < 0 || offset + 8 > limit) return false;
                    stream.Position = offset;
                    if (!TryReadExact(stream, hdr.Slice(0, 8))) return false;
                    headerSize = 8;
                    uint sizeU = ReadU32(hdr.Slice(0, 4), littleEndian);
                    if (sizeU > (ulong)(limit - (offset + 8)) || sizeU > int.MaxValue) return false;
                    packetSize = (int)sizeU;
                    granule = ReadU32(hdr.Slice(4, 4), littleEndian);
                    return true;

                default:
                    return false;
            }
        }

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

        private static byte[] BuildIdentificationPacket(
            byte channels,
            int sampleRate,
            uint nominalBitrate,
            byte blockSize0Pow,
            byte blockSize1Pow)
        {
            var packet = new byte[30];
            packet[0] = 1; // Identification header
            Buffer.BlockCopy(VorbisMagic, 0, packet, 1, 6);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(7, 4), 0u); // vorbis_version = 0
            packet[11] = channels;
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12, 4), sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16, 4), 0u); // bitrate_maximum
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20, 4), nominalBitrate); // bitrate_nominal
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24, 4), 0u); // bitrate_minimum
            packet[28] = (byte)((blockSize0Pow & 0x0F) | ((blockSize1Pow & 0x0F) << 4));
            packet[29] = 1; // framing_flag = 1
            return packet;
        }

        private static byte[] BuildCommentPacket(string vendor, bool hasLoop, uint loopStart, uint loopEnd)
        {
            var vendorBytes = Encoding.UTF8.GetBytes(vendor);
            byte[]? loopStartBytes = null;
            byte[]? loopEndBytes = null;
            int userCommentCount = 0;

            if (hasLoop && loopEnd > loopStart)
            {
                loopStartBytes = Encoding.UTF8.GetBytes("LOOPSTART=" + loopStart.ToString(CultureInfo.InvariantCulture));
                loopEndBytes = Encoding.UTF8.GetBytes("LOOPEND=" + loopEnd.ToString(CultureInfo.InvariantCulture));
                userCommentCount = 2;
            }

            int totalLength = 1 + 6 + 4 + vendorBytes.Length + 4 + 1;
            if (userCommentCount == 2)
            {
                totalLength += 4 + loopStartBytes!.Length + 4 + loopEndBytes!.Length;
            }

            var packet = new byte[totalLength];
            int pos = 0;
            packet[pos++] = 3; // Comment header
            Buffer.BlockCopy(VorbisMagic, 0, packet, pos, 6);
            pos += 6;

            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(pos, 4), vendorBytes.Length);
            pos += 4;
            Buffer.BlockCopy(vendorBytes, 0, packet, pos, vendorBytes.Length);
            pos += vendorBytes.Length;

            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(pos, 4), userCommentCount);
            pos += 4;

            if (userCommentCount == 2)
            {
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(pos, 4), loopStartBytes!.Length);
                pos += 4;
                Buffer.BlockCopy(loopStartBytes, 0, packet, pos, loopStartBytes.Length);
                pos += loopStartBytes.Length;

                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(pos, 4), loopEndBytes!.Length);
                pos += 4;
                Buffer.BlockCopy(loopEndBytes, 0, packet, pos, loopEndBytes.Length);
                pos += loopEndBytes.Length;
            }

            packet[pos] = 1; // framing_bit = 1
            return packet;
        }

        private static uint ComputeLookup1Quantvals(uint entries, uint dimensions)
        {
            if (entries == 0 || dimensions == 0)
            {
                return 0;
            }

            if (dimensions == 1)
            {
                return entries;
            }

            int bits = ILog((int)entries);
            int shift = bits > 1 ? (int)(((long)(bits - 1) * (dimensions - 1)) / dimensions) : 0;
            long vals = Math.Max(1L, entries >> Math.Min(30, shift));

            for (int iter = 0; iter < 64; iter++)
            {
                ulong acc = 1;
                ulong acc1 = 1;
                bool accOverflow = false;
                bool acc1Overflow = false;
                for (uint i = 0; i < dimensions; i++)
                {
                    if (!accOverflow)
                    {
                        if (vals > 0 && acc > entries / (ulong)vals + 1)
                        {
                            accOverflow = true;
                        }
                        else
                        {
                            acc *= (ulong)vals;
                        }
                    }

                    if (!acc1Overflow)
                    {
                        ulong v1 = (ulong)(vals + 1);
                        if (acc1 > entries / v1 + 1)
                        {
                            acc1Overflow = true;
                        }
                        else
                        {
                            acc1 *= v1;
                        }
                    }
                }

                bool accLeEntries = !accOverflow && acc <= entries;
                bool acc1GtEntries = acc1Overflow || acc1 > entries;

                if (accLeEntries && acc1GtEntries)
                {
                    return (uint)vals;
                }

                if (!accLeEntries)
                {
                    if (vals <= 0) return 0;
                    vals--;
                }
                else
                {
                    vals++;
                }
            }

            return (uint)Math.Max(0L, vals);
        }

        private static int ILog(int value)
        {
            int bits = 0;
            while (value > 0)
            {
                bits++;
                value >>= 1;
            }
            return bits;
        }

        private static ushort ReadU16(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);

        private static uint ReadU32(ReadOnlySpan<byte> span, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);

        private static bool TagEquals(ReadOnlySpan<byte> tag, string ascii4) =>
            tag.Length == 4
            && tag[0] == (byte)ascii4[0]
            && tag[1] == (byte)ascii4[1]
            && tag[2] == (byte)ascii4[2]
            && tag[3] == (byte)ascii4[3];

        private static bool LooksLikeAsciiFourCc(ReadOnlySpan<byte> tag)
        {
            if (tag.Length < 4) return false;
            for (int i = 0; i < 4; i++)
            {
                byte b = tag[i];
                if (b < 0x20 || b > 0x7E) return false;
            }
            return true;
        }

        private ref struct LsbBitReader
        {
            private readonly ReadOnlySpan<byte> _data;
            private int _bitPos;
            private readonly int _totalBits;

            public LsbBitReader(ReadOnlySpan<byte> data)
            {
                _data = data;
                _bitPos = 0;
                _totalBits = data.Length * 8;
            }

            public int TotalBitsRead => _bitPos;

            public bool TryReadBits(int count, out uint value)
            {
                value = 0;
                if (count == 0)
                {
                    return true;
                }
                if ((uint)count > 32u || _bitPos + count > _totalBits)
                {
                    return false;
                }

                uint result = 0;
                int shift = 0;
                int remaining = count;
                while (remaining > 0)
                {
                    int byteIdx = _bitPos >> 3;
                    int bitIdx = _bitPos & 7;
                    int avail = Math.Min(remaining, 8 - bitIdx);
                    uint mask = (1u << avail) - 1u;
                    uint chunk = ((uint)_data[byteIdx] >> bitIdx) & mask;
                    result |= chunk << shift;
                    _bitPos += avail;
                    shift += avail;
                    remaining -= avail;
                }

                value = result;
                return true;
            }
        }

        private sealed class LsbBitWriter
        {
            private byte[] _buffer;
            private int _byteLength;
            private byte _bitAcc;
            private int _bitsInAcc;

            public LsbBitWriter(int initialCapacity)
            {
                _buffer = new byte[Math.Max(64, initialCapacity)];
            }

            public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _byteLength);

            public void Reset()
            {
                _byteLength = 0;
                _bitAcc = 0;
                _bitsInAcc = 0;
            }

            public void WriteBits(uint value, int count)
            {
                int remaining = count;
                while (remaining > 0)
                {
                    int space = 8 - _bitsInAcc;
                    int take = Math.Min(remaining, space);
                    uint mask = take == 32 ? 0xFFFFFFFFu : ((1u << take) - 1u);
                    _bitAcc |= (byte)((value & mask) << _bitsInAcc);
                    value >>= take;
                    _bitsInAcc += take;
                    remaining -= take;

                    if (_bitsInAcc == 8)
                    {
                        EnsureCapacity(_byteLength + 1);
                        _buffer[_byteLength++] = _bitAcc;
                        _bitAcc = 0;
                        _bitsInAcc = 0;
                    }
                }
            }

            public void PadToByte()
            {
                if (_bitsInAcc > 0)
                {
                    EnsureCapacity(_byteLength + 1);
                    _buffer[_byteLength++] = _bitAcc;
                    _bitAcc = 0;
                    _bitsInAcc = 0;
                }
            }

            public byte[] ToArray()
            {
                PadToByte();
                return _buffer.AsSpan(0, _byteLength).ToArray();
            }

            private void EnsureCapacity(int required)
            {
                if (required <= _buffer.Length) return;
                int nextSize = Math.Max(required, _buffer.Length * 2);
                Array.Resize(ref _buffer, nextSize);
            }
        }

        private sealed class OggStreamWriter : IDisposable
        {
            private const byte FlagContinued = 0x01;
            private const byte FlagBos = 0x02;
            private const byte FlagEos = 0x04;
            private const int MaxSegmentsPerPage = 255;
            private const int TargetPageBodyBytes = 4096;

            private readonly Stream _output;
            private readonly MemoryStream _body = new(8192);
            private readonly byte[] _segments = new byte[MaxSegmentsPerPage];
            private readonly uint _serialNumber;

            private int _segmentCount;
            private uint _pageSequence;
            private bool _pageIsBos;
            private bool _pageIsContinued;
            private bool _hasFinishedPacketOnPage;
            private long _pageGranulePos = -1L;

            public OggStreamWriter(Stream output, uint serialNumber)
            {
                _output = output;
                _serialNumber = serialNumber;
            }

            public void WritePacket(ReadOnlySpan<byte> packet, long granulePos, bool isBos, bool isEos, bool forceFlush)
            {
                if (isBos && _pageSequence == 0 && _segmentCount == 0)
                {
                    _pageIsBos = true;
                }

                int remaining = packet.Length;
                int offset = 0;
                bool wroteSegmentForCurrentPacket = false;

                while (true)
                {
                    int chunk = remaining >= 255 ? 255 : remaining;

                    if (_segmentCount == MaxSegmentsPerPage)
                    {
                        FlushPage(isEos: false);
                        _pageIsContinued = wroteSegmentForCurrentPacket;
                    }

                    _segments[_segmentCount++] = (byte)chunk;
                    wroteSegmentForCurrentPacket = true;
                    if (chunk > 0)
                    {
                        _body.Write(packet.Slice(offset, chunk));
                        offset += chunk;
                        remaining -= chunk;
                    }

                    if (chunk < 255)
                    {
                        break;
                    }
                }

                _hasFinishedPacketOnPage = true;
                _pageGranulePos = granulePos;

                if (forceFlush || isEos || _body.Length >= TargetPageBodyBytes || _segmentCount == MaxSegmentsPerPage)
                {
                    FlushPage(isEos: isEos);
                    _pageIsContinued = false;
                }
            }

            public void Flush()
            {
                if (_segmentCount > 0)
                {
                    FlushPage(isEos: false);
                }
            }

            public void Dispose()
            {
                _body.Dispose();
            }

            private void FlushPage(bool isEos)
            {
                if (_segmentCount == 0)
                {
                    return;
                }

                int bodyLength = (int)_body.Length;
                int headerLength = 27 + _segmentCount;
                int pageLength = headerLength + bodyLength;
                byte[] rented = ArrayPool<byte>.Shared.Rent(pageLength);
                try
                {
                    var page = rented.AsSpan(0, pageLength);
                    page[0] = (byte)'O';
                    page[1] = (byte)'g';
                    page[2] = (byte)'g';
                    page[3] = (byte)'S';
                    page[4] = 0;

                    byte headerType = 0;
                    if (_pageIsContinued) headerType |= FlagContinued;
                    if (_pageIsBos) headerType |= FlagBos;
                    if (isEos) headerType |= FlagEos;
                    page[5] = headerType;

                    long pageGranule = _hasFinishedPacketOnPage ? _pageGranulePos : -1L;
                    BinaryPrimitives.WriteInt64LittleEndian(page.Slice(6, 8), pageGranule);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(14, 4), _serialNumber);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(18, 4), _pageSequence++);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(22, 4), 0u);
                    page[26] = (byte)_segmentCount;

                    _segments.AsSpan(0, _segmentCount).CopyTo(page.Slice(27, _segmentCount));
                    if (bodyLength > 0)
                    {
                        _body.GetBuffer().AsSpan(0, bodyLength).CopyTo(page.Slice(headerLength, bodyLength));
                    }

                    uint crc = Fsb5VorbisReconstructor.ComputeOggCrc32(page);
                    BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(22, 4), crc);

                    _output.Write(rented, 0, pageLength);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                _segmentCount = 0;
                _body.SetLength(0);
                _pageIsBos = false;
                _hasFinishedPacketOnPage = false;
                _pageGranulePos = -1L;
            }
        }
    }
}
