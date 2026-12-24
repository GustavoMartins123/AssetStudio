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
    public enum WwiseOpusPacketFraming
    {
        Unknown = 0,
        SeekTableUInt16LE = 1,
        SeekTableUInt16BE = 2,
        LengthPrefixedUInt16BE = 3,
        LengthPrefixedUInt16LE = 4,
        SwitchOpusNxUInt32BE = 5,
        FixedBlockAlign = 6
    }

    public sealed class WwiseOpusHeaderInfo
    {
        public bool IsValid { get; init; }
        public ushort FormatTag { get; init; }
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public ushort PreSkip { get; init; }
        public uint SampleCount { get; init; }
        public ushort BlockAlign { get; init; }
        public uint ChannelMask { get; init; }
        public WwiseOpusPacketFraming Framing { get; init; }
        public long PacketDataOffset { get; init; }
        public long PacketDataLength { get; init; }
        public int PacketCount { get; init; }
        public bool HasSeekTable { get; init; }
        public bool HasLoop { get; init; }
        public uint? LoopStartSample { get; init; }
        public uint? LoopEndSample { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class WwiseOpusRepackResult
    {
        public bool Success { get; init; }
        public long BytesWritten { get; init; }
        public int PacketsWritten { get; init; }
        public int PagesWritten { get; init; }
        public long TotalGranuleSamples48k { get; init; }
        public double DurationSeconds { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class OggOpusInspectionResult
    {
        public bool IsValid { get; init; }
        public int Channels { get; init; }
        public ushort PreSkip { get; init; }
        public uint InputSampleRate { get; init; }
        public byte ChannelMappingFamily { get; init; }
        public string Vendor { get; init; } = string.Empty;
        public IReadOnlyList<string> Comments { get; init; } = Array.Empty<string>();
        public int PageCount { get; init; }
        public int AudioPacketCount { get; init; }
        public long FinalGranulePosition { get; init; }
        public bool AllPageCrcsValid { get; init; }
        public IReadOnlyList<byte[]> AudioPackets { get; init; } = Array.Empty<byte[]>();
        public string? Diagnostic { get; init; }
    }

    /// <summary>
    /// Pure-C# streaming parser and lossless RFC 7845 OggOpus (<c>.opus</c>) repacker for Wwise Opus WEMs
    /// (<c>0x3039</c> Wwise Opus WEM, <c>0x3040</c> Switch Opus NX, <c>0x3041</c> Wwise Opus).
    /// Produces CRC32-verified OggS pages with exact RFC 6716 TOC-derived granule positions and zero fake audio.
    /// </summary>
    public static class WwiseOpusExtractor
    {
        public const ushort FormatTagOpusWem = 0x3039;
        public const ushort FormatTagOpusNx = 0x3040;
        public const ushort FormatTagOpus = 0x3041;
        public const int OpusSampleRate = 48000;
        public const ushort DefaultOpusPreSkip = 312;

        // Standard Vorbis/OggOpus channel mapping family 1 tables (channels 3..8) per RFC 7845 Section 5.1.1.2
        private static readonly (byte StreamCount, byte CoupledCount, byte[] Mapping)[] ChannelMapFamily1 =
        {
            (2, 1, new byte[] { 0, 2, 1 }),                         // 3ch: FL, FC, FR
            (2, 2, new byte[] { 0, 1, 2, 3 }),                      // 4ch: FL, FR, RL, RR
            (3, 2, new byte[] { 0, 4, 1, 2, 3 }),                   // 5ch: FL, FC, FR, RL, RR
            (4, 2, new byte[] { 0, 4, 1, 2, 3, 5 }),                // 5.1: FL, FC, FR, RL, RR, LFE
            (4, 3, new byte[] { 0, 4, 1, 2, 3, 5, 6 }),             // 6.1
            (5, 3, new byte[] { 0, 6, 1, 2, 3, 4, 5, 7 })           // 7.1
        };

        private static readonly Lazy<uint[]> OggCrcTable = new(BuildOggCrcTable);

        public static bool IsOpusFormatTag(ushort formatTag)
        {
            return formatTag == FormatTagOpusWem || formatTag == FormatTagOpusNx || formatTag == FormatTagOpus;
        }

        /// <summary>
        /// Computes the exact 48 kHz sample duration of a raw RFC 6716 Opus packet from its TOC byte (and frame count byte if code==3).
        /// </summary>
        public static int GetOpusPacketSamples48k(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 1)
            {
                return 0;
            }

            byte toc = packet[0];
            int config = (toc >> 3) & 0x1F;
            int frameSamples;
            if (config < 12)
            {
                // SILK-only NB/MB/WB: 10, 20, 40, 60 ms
                frameSamples = (config & 3) switch
                {
                    0 => 480,
                    1 => 960,
                    2 => 1920,
                    _ => 2880
                };
            }
            else if (config < 16)
            {
                // Hybrid SWB/FB: 10, 20 ms
                frameSamples = (config & 1) == 0 ? 480 : 960;
            }
            else
            {
                // CELT-only NB/WB/SWB/FB: 2.5, 5, 10, 20 ms
                frameSamples = (config & 3) switch
                {
                    0 => 120,
                    1 => 240,
                    2 => 480,
                    _ => 960
                };
            }

            int frameCode = toc & 0x03;
            int frameCount;
            if (frameCode == 0)
            {
                frameCount = 1;
            }
            else if (frameCode == 1 || frameCode == 2)
            {
                frameCount = 2;
            }
            else
            {
                if (packet.Length < 2)
                {
                    return 0;
                }
                frameCount = packet[1] & 0x3F;
                if (frameCount <= 0 || frameCount > 48)
                {
                    return 0;
                }
            }

            int total = frameSamples * frameCount;
            return total <= 5760 ? total : 0; // RFC 6716 max packet duration = 120 ms = 5760 samples @ 48 kHz
        }

        /// <summary>
        /// Computes the standard Ogg CRC32 (RFC 3533 polynomial 0x04C11DB7, MSB-first, zero init, zero final XOR).
        /// </summary>
        public static uint ComputeOggCrc32(ReadOnlySpan<byte> pageBytes)
        {
            uint crc = 0;
            uint[] table = OggCrcTable.Value;
            for (int i = 0; i < pageBytes.Length; i++)
            {
                crc = (crc << 8) ^ table[((crc >> 24) ^ pageBytes[i]) & 0xFFu];
            }
            return crc;
        }

        internal static WwiseOpusHeaderInfo InspectWithSeekTable(Stream stream, out byte[]? seekBytes, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise Opus inspector requires a readable, seekable stream.", nameof(stream));
            }

            return ParseHeaderInternal(stream, out seekBytes, cancellationToken);
        }

        public static WwiseOpusHeaderInfo Inspect(Stream stream, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise Opus inspector requires a readable, seekable stream.", nameof(stream));
            }

            return ParseHeaderInternal(stream, out _, cancellationToken);
        }

        public static WwiseOpusHeaderInfo Inspect(ReadOnlySpan<byte> wemBytes)
        {
            using var ms = new MemoryStream(wemBytes.ToArray(), writable: false);
            return Inspect(ms);
        }

        /// <summary>
        /// Losslessly repacks a Wwise Opus WEM (<c>0x3039</c>/<c>0x3040</c>/<c>0x3041</c>) from a seekable stream
        /// directly into an RFC 7845 OggOpus (<c>.opus</c>) output stream with CRC32-verified OggS pages.
        /// </summary>
        public static WwiseOpusRepackResult RepackToOggOpusStream(
            Stream wemStream,
            Stream opusOutputStream,
            bool writeLoopComments = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(opusOutputStream);
            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                throw new ArgumentException("Wwise Opus repacker requires a readable, seekable input stream.", nameof(wemStream));
            }

            var header = ParseHeaderInternal(wemStream, out byte[]? seekBytes, cancellationToken);
            if (!header.IsValid)
            {
                return new WwiseOpusRepackResult
                {
                    Success = false,
                    Diagnostic = header.Diagnostic ?? "Invalid Wwise Opus WEM."
                };
            }

            if (header.Framing == WwiseOpusPacketFraming.Unknown || header.PacketDataLength <= 0)
            {
                return new WwiseOpusRepackResult
                {
                    Success = false,
                    Diagnostic = header.Diagnostic ?? "Could not determine valid Opus packet framing in WEM data chunk."
                };
            }

            uint serialNo = ComputeDeterministicSerial(header);
            uint pageSeq = 0;
            long totalBytesWritten = 0;
            int packetsWritten = 0;
            int pagesWritten = 0;

            // Page 0 (BOS): OpusHead
            byte[] opusHead = BuildOpusHeadPacket(header.Channels, header.PreSkip, (uint)header.SampleRate);
            totalBytesWritten += WriteSinglePacketOggPage(opusOutputStream, opusHead, headerType: 0x02, granulePos: 0, serialNo, pageSeq++);
            pagesWritten++;

            // Page 1: OpusTags (+ optional LOOPSTART/LOOPEND comments)
            byte[] opusTags = BuildOpusTagsPacket(writeLoopComments && header.HasLoop ? header.LoopStartSample : null, writeLoopComments && header.HasLoop ? header.LoopEndSample : null);
            totalBytesWritten += WriteSinglePacketOggPage(opusOutputStream, opusTags, headerType: 0x00, granulePos: 0, serialNo, pageSeq++);
            pagesWritten++;

            // Stream audio packets into OggS pages with pooled buffers (bounded O(page) memory)
            long dataStart = header.PacketDataOffset;
            long dataEnd = dataStart + header.PacketDataLength;
            long cursor = dataStart;
            int seekEntryIndex = 0;
            int seekEntryCount = seekBytes != null ? seekBytes.Length / 2 : 0;

            var pagePacketLengths = new List<int>(24);
            var pagePacketDurations = new List<int>(24);
            int currentPageSegments = 0;
            int pageBodyLength = 0;
            long cumulativeSamples = 0;
            long lastWrittenGranule = 0;
            byte[] packetScratch = ArrayPool<byte>.Shared.Rent(4096);
            byte[] pageBodyBuffer = ArrayPool<byte>.Shared.Rent(8192);

            try
            {
                bool TryReadNextPacket(out int packetLength, out int packetSamples, out string? error)
                {
                    packetLength = 0;
                    packetSamples = 0;
                    error = null;

                    if (cursor >= dataEnd)
                    {
                        return false;
                    }

                    int pktLen;
                    switch (header.Framing)
                    {
                        case WwiseOpusPacketFraming.SeekTableUInt16LE:
                        case WwiseOpusPacketFraming.SeekTableUInt16BE:
                            if (seekBytes == null || seekEntryIndex >= seekEntryCount)
                            {
                                return false;
                            }
                            pktLen = header.Framing == WwiseOpusPacketFraming.SeekTableUInt16LE
                                ? BinaryPrimitives.ReadUInt16LittleEndian(seekBytes.AsSpan(seekEntryIndex * 2, 2))
                                : BinaryPrimitives.ReadUInt16BigEndian(seekBytes.AsSpan(seekEntryIndex * 2, 2));
                            seekEntryIndex++;
                            break;

                        case WwiseOpusPacketFraming.LengthPrefixedUInt16BE:
                        case WwiseOpusPacketFraming.LengthPrefixedUInt16LE:
                        {
                            if (cursor + 2 > dataEnd)
                            {
                                error = "Truncated 16-bit Opus packet length prefix.";
                                return false;
                            }
                            Span<byte> lenBuf = stackalloc byte[2];
                            wemStream.Position = cursor;
                            if (!TryReadExact(wemStream, lenBuf))
                            {
                                error = "Unexpected EOF reading 16-bit Opus packet length.";
                                return false;
                            }
                            cursor += 2;
                            pktLen = header.Framing == WwiseOpusPacketFraming.LengthPrefixedUInt16BE
                                ? BinaryPrimitives.ReadUInt16BigEndian(lenBuf)
                                : BinaryPrimitives.ReadUInt16LittleEndian(lenBuf);
                            break;
                        }

                        case WwiseOpusPacketFraming.SwitchOpusNxUInt32BE:
                        {
                            if (cursor + 8 > dataEnd)
                            {
                                error = "Truncated Switch Opus NX 8-byte packet header.";
                                return false;
                            }
                            Span<byte> nxHdr = stackalloc byte[8];
                            wemStream.Position = cursor;
                            if (!TryReadExact(wemStream, nxHdr))
                            {
                                error = "Unexpected EOF reading Switch Opus NX packet header.";
                                return false;
                            }
                            cursor += 8;
                            uint uLen = BinaryPrimitives.ReadUInt32BigEndian(nxHdr.Slice(0, 4));
                            if (uLen > int.MaxValue || cursor + uLen > dataEnd)
                            {
                                error = $"Switch Opus NX packet length ({uLen}) exceeds remaining data chunk.";
                                return false;
                            }
                            pktLen = (int)uLen;
                            break;
                        }

                        case WwiseOpusPacketFraming.FixedBlockAlign:
                            pktLen = Math.Min((int)header.BlockAlign, (int)(dataEnd - cursor));
                            break;

                        default:
                            error = "Unsupported Wwise Opus packet framing.";
                            return false;
                    }

                    if (pktLen <= 0 || cursor + pktLen > dataEnd)
                    {
                        error = $"Invalid Opus packet length ({pktLen} bytes at offset 0x{cursor:X}).";
                        return false;
                    }

                    if (packetScratch.Length < pktLen)
                    {
                        byte[] old = packetScratch;
                        packetScratch = Array.Empty<byte>();
                        ArrayPool<byte>.Shared.Return(old);
                        packetScratch = ArrayPool<byte>.Shared.Rent(pktLen);
                    }

                    Span<byte> pktSpan = packetScratch.AsSpan(0, pktLen);
                    wemStream.Position = cursor;
                    if (!TryReadExact(wemStream, pktSpan))
                    {
                        error = "Unexpected EOF reading Opus packet payload.";
                        return false;
                    }
                    cursor += pktLen;

                    packetSamples = GetOpusPacketSamples48k(pktSpan);
                    if (packetSamples <= 0)
                    {
                        error = $"Opus packet #{packetsWritten} has invalid RFC 6716 TOC byte 0x{pktSpan[0]:X2}.";
                        return false;
                    }

                    packetLength = pktLen;
                    return true;
                }

                void FlushAudioPage(bool isEos)
                {
                    if (pagePacketLengths.Count == 0)
                    {
                        return;
                    }

                    for (int i = 0; i < pagePacketDurations.Count; i++)
                    {
                        cumulativeSamples += pagePacketDurations[i];
                    }

                    long granule = cumulativeSamples;
                    if (isEos && header.SampleCount > 0)
                    {
                        long expectedEndGranule = (long)header.SampleCount + header.PreSkip;
                        if (expectedEndGranule <= granule && expectedEndGranule > lastWrittenGranule)
                        {
                            granule = expectedEndGranule;
                        }
                    }

                    totalBytesWritten += WriteAudioPacketsOggPages(
                        opusOutputStream,
                        pageBodyBuffer.AsSpan(0, pageBodyLength),
                        pagePacketLengths,
                        isEos,
                        granule,
                        serialNo,
                        ref pageSeq,
                        ref pagesWritten);
                    lastWrittenGranule = granule;
                    packetsWritten += pagePacketLengths.Count;
                    pagePacketLengths.Clear();
                    pagePacketDurations.Clear();
                    pageBodyLength = 0;
                    currentPageSegments = 0;
                }

                const int MaxPacketsPerPage = 24;
                while (cursor < dataEnd)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryReadNextPacket(out int pktLen, out int pktSamples, out string? pktError))
                    {
                        if (pktError != null)
                        {
                            return new WwiseOpusRepackResult
                            {
                                Success = false,
                                BytesWritten = totalBytesWritten,
                                PacketsWritten = packetsWritten,
                                PagesWritten = pagesWritten,
                                Diagnostic = pktError
                            };
                        }
                        break;
                    }

                    int pktSegs = (pktLen / 255) + 1;
                    if (pagePacketLengths.Count > 0 && (pagePacketLengths.Count >= MaxPacketsPerPage || currentPageSegments + pktSegs > 255))
                    {
                        FlushAudioPage(isEos: false);
                    }

                    int requiredBody = pageBodyLength + pktLen;
                    if (pageBodyBuffer.Length < requiredBody)
                    {
                        int nextSize = pageBodyBuffer.Length <= int.MaxValue / 2
                            ? Math.Max(requiredBody, pageBodyBuffer.Length * 2)
                            : requiredBody;
                        byte[] expanded = ArrayPool<byte>.Shared.Rent(nextSize);
                        if (pageBodyLength > 0)
                        {
                            pageBodyBuffer.AsSpan(0, pageBodyLength).CopyTo(expanded.AsSpan(0, pageBodyLength));
                        }
                        byte[] old = pageBodyBuffer;
                        pageBodyBuffer = expanded;
                        ArrayPool<byte>.Shared.Return(old);
                    }

                    packetScratch.AsSpan(0, pktLen).CopyTo(pageBodyBuffer.AsSpan(pageBodyLength, pktLen));
                    pageBodyLength += pktLen;
                    pagePacketLengths.Add(pktLen);
                    pagePacketDurations.Add(pktSamples);
                    currentPageSegments += pktSegs;
                }

                if (pagePacketLengths.Count > 0)
                {
                    FlushAudioPage(isEos: true);
                }
                else if (packetsWritten == 0)
                {
                    return new WwiseOpusRepackResult
                    {
                        Success = false,
                        Diagnostic = "Wwise Opus WEM contains zero audio packets."
                    };
                }
            }
            finally
            {
                if (packetScratch.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(packetScratch);
                }

                if (pageBodyBuffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(pageBodyBuffer);
                }
            }

            long audibleSamples = Math.Max(0L, lastWrittenGranule - header.PreSkip);
            double durationSec = audibleSamples > 0 ? (double)audibleSamples / OpusSampleRate : 0.0;

            return new WwiseOpusRepackResult
            {
                Success = true,
                BytesWritten = totalBytesWritten,
                PacketsWritten = packetsWritten,
                PagesWritten = pagesWritten,
                TotalGranuleSamples48k = lastWrittenGranule,
                DurationSeconds = durationSec
            };
        }

        public static byte[] RepackToOggOpusBytes(ReadOnlySpan<byte> wemBytes, bool writeLoopComments = true)
        {
            using var src = new MemoryStream(wemBytes.ToArray(), writable: false);
            using var dst = new MemoryStream();
            var res = RepackToOggOpusStream(src, dst, writeLoopComments);
            if (!res.Success)
            {
                throw new InvalidDataException(res.Diagnostic ?? "Failed to repack Wwise Opus WEM to OggOpus.");
            }
            return dst.ToArray();
        }

        /// <summary>
        /// Parses and verifies every OggS page CRC32, <c>OpusHead</c>, <c>OpusTags</c>, granule position,
        /// and raw Opus audio packet in an OggOpus (<c>.opus</c>) stream.
        /// </summary>
        public static OggOpusInspectionResult InspectOggOpus(ReadOnlySpan<byte> opusBytes)
        {
            int pos = 0;
            int pageCount = 0;
            bool allCrcsValid = true;
            long finalGranule = 0;

            int channels = 0;
            ushort preSkip = 0;
            uint inputRate = 0;
            byte mappingFamily = 0;
            string vendor = string.Empty;
            var comments = new List<string>();
            var audioPackets = new List<byte[]>();

            var packetAssembler = new MemoryStream();
            bool parsedHead = false;
            bool parsedTags = false;

            while (pos + 27 <= opusBytes.Length)
            {
                if (opusBytes[pos] != (byte)'O' || opusBytes[pos + 1] != (byte)'g' || opusBytes[pos + 2] != (byte)'g' || opusBytes[pos + 3] != (byte)'S')
                {
                    return new OggOpusInspectionResult { IsValid = false, Diagnostic = $"Missing OggS capture pattern at offset 0x{pos:X}." };
                }

                byte segCount = opusBytes[pos + 26];
                if (pos + 27 + segCount > opusBytes.Length)
                {
                    return new OggOpusInspectionResult { IsValid = false, Diagnostic = "Truncated OggS segment table." };
                }

                int bodyLen = 0;
                for (int s = 0; s < segCount; s++)
                {
                    bodyLen += opusBytes[pos + 27 + s];
                }

                int pageLen = 27 + segCount + bodyLen;
                if (pos + pageLen > opusBytes.Length)
                {
                    return new OggOpusInspectionResult { IsValid = false, Diagnostic = "Truncated OggS page payload." };
                }

                uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(opusBytes.Slice(pos + 22, 4));
                byte[] crcCopy = ArrayPool<byte>.Shared.Rent(pageLen);
                try
                {
                    opusBytes.Slice(pos, pageLen).CopyTo(crcCopy.AsSpan(0, pageLen));
                    crcCopy[22] = 0;
                    crcCopy[23] = 0;
                    crcCopy[24] = 0;
                    crcCopy[25] = 0;
                    uint computedCrc = ComputeOggCrc32(crcCopy.AsSpan(0, pageLen));
                    if (computedCrc != storedCrc)
                    {
                        allCrcsValid = false;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(crcCopy);
                }

                long granule = BinaryPrimitives.ReadInt64LittleEndian(opusBytes.Slice(pos + 6, 8));
                if (granule >= 0)
                {
                    finalGranule = granule;
                }

                int bodyPos = pos + 27 + segCount;
                for (int s = 0; s < segCount; s++)
                {
                    byte segLen = opusBytes[pos + 27 + s];
                    if (segLen > 0)
                    {
                        packetAssembler.Write(opusBytes.Slice(bodyPos, segLen));
                        bodyPos += segLen;
                    }

                    if (segLen < 255)
                    {
                        byte[] completed = packetAssembler.ToArray();
                        packetAssembler.SetLength(0);

                        if (!parsedHead)
                        {
                            if (completed.Length < 19 || !completed.AsSpan(0, 8).SequenceEqual("OpusHead"u8))
                            {
                                return new OggOpusInspectionResult { IsValid = false, Diagnostic = "First OggOpus packet is not a valid OpusHead." };
                            }
                            channels = completed[9];
                            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(completed.AsSpan(10, 2));
                            inputRate = BinaryPrimitives.ReadUInt32LittleEndian(completed.AsSpan(12, 4));
                            mappingFamily = completed[18];
                            parsedHead = true;
                        }
                        else if (!parsedTags)
                        {
                            if (completed.Length < 16 || !completed.AsSpan(0, 8).SequenceEqual("OpusTags"u8))
                            {
                                return new OggOpusInspectionResult { IsValid = false, Diagnostic = "Second OggOpus packet is not a valid OpusTags." };
                            }
                            int tPos = 8;
                            uint vLen = BinaryPrimitives.ReadUInt32LittleEndian(completed.AsSpan(tPos, 4));
                            tPos += 4;
                            if (tPos + vLen <= completed.Length)
                            {
                                vendor = Encoding.UTF8.GetString(completed, tPos, (int)vLen);
                                tPos += (int)vLen;
                            }
                            if (tPos + 4 <= completed.Length)
                            {
                                uint cCount = BinaryPrimitives.ReadUInt32LittleEndian(completed.AsSpan(tPos, 4));
                                tPos += 4;
                                for (uint c = 0; c < cCount && tPos + 4 <= completed.Length; c++)
                                {
                                    uint cLen = BinaryPrimitives.ReadUInt32LittleEndian(completed.AsSpan(tPos, 4));
                                    tPos += 4;
                                    if (tPos + cLen > completed.Length) break;
                                    comments.Add(Encoding.UTF8.GetString(completed, tPos, (int)cLen));
                                    tPos += (int)cLen;
                                }
                            }
                            parsedTags = true;
                        }
                        else
                        {
                            audioPackets.Add(completed);
                        }
                    }
                }

                pageCount++;
                pos += pageLen;
            }

            return new OggOpusInspectionResult
            {
                IsValid = parsedHead && parsedTags && allCrcsValid && pageCount >= 3,
                Channels = channels,
                PreSkip = preSkip,
                InputSampleRate = inputRate,
                ChannelMappingFamily = mappingFamily,
                Vendor = vendor,
                Comments = comments,
                PageCount = pageCount,
                AudioPacketCount = audioPackets.Count,
                FinalGranulePosition = finalGranule,
                AllPageCrcsValid = allCrcsValid,
                AudioPackets = audioPackets,
                Diagnostic = !allCrcsValid ? "One or more OggS pages failed CRC32 verification." : null
            };
        }

        private static WwiseOpusHeaderInfo ParseHeaderInternal(
            Stream stream,
            out byte[]? seekBytes,
            CancellationToken cancellationToken)
        {
            seekBytes = null;
            stream.Position = 0;
            Span<byte> riff = stackalloc byte[12];
            if (!TryReadExact(stream, riff) || !WwiseWemParser.HasRiffWaveSignature(riff))
            {
                return new WwiseOpusHeaderInfo { IsValid = false, Diagnostic = "Input is not a RIFF/WAVE WEM." };
            }

            bool littleEndian = riff[3] == (byte)'F';
            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            ushort blockAlign = 0;
            uint channelMask = 0;
            uint sampleCount = 0;
            ushort preSkip = DefaultOpusPreSkip;
            bool hasFmt = false;
            long dataOffset = 0;
            long dataLength = 0;
            bool hasData = false;
            bool hasLoop = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> smpl = stackalloc byte[60];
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
                        channels = ReadU16(fmtBuf.AsSpan(2, 2), littleEndian);
                        sampleRate = (int)ReadU32(fmtBuf.AsSpan(4, 4), littleEndian);
                        blockAlign = ReadU16(fmtBuf.AsSpan(12, 2), littleEndian);
                        if (fmtLen >= 24)
                        {
                            channelMask = ReadU32(fmtBuf.AsSpan(20, 4), littleEndian);
                        }
                        if (fmtLen >= 28)
                        {
                            sampleCount = ReadU32(fmtBuf.AsSpan(24, 4), littleEndian);
                        }
                        if (fmtLen >= 30)
                        {
                            ushort candidatePreSkip = ReadU16(fmtBuf.AsSpan(28, 2), littleEndian);
                            if (candidatePreSkip > 0 && candidatePreSkip <= 3840)
                            {
                                preSkip = candidatePreSkip;
                            }
                            else if (fmtLen >= 34)
                            {
                                ushort altPreSkip = ReadU16(fmtBuf.AsSpan(32, 2), littleEndian);
                                if (altPreSkip > 0 && altPreSkip <= 3840)
                                {
                                    preSkip = altPreSkip;
                                }
                            }
                        }
                        hasFmt = true;
                    }
                }
                else if (fourCc == "seek" && chunkSize >= 2 && chunkSize <= int.MaxValue)
                {
                    seekBytes = new byte[(int)chunkSize];
                    if (!TryReadExact(stream, seekBytes))
                    {
                        seekBytes = null;
                    }
                }
                else if (fourCc == "smpl" && chunkSize >= 60)
                {
                    if (TryReadExact(stream, smpl))
                    {
                        uint numLoops = ReadU32(smpl.Slice(28, 4), littleEndian);
                        if (numLoops > 0)
                        {
                            hasLoop = true;
                            loopStart = ReadU32(smpl.Slice(44, 4), littleEndian);
                            loopEnd = ReadU32(smpl.Slice(48, 4), littleEndian);
                        }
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
                    int b = stream.ReadByte();
                    if (b == 0)
                    {
                        nextPos++;
                    }
                }
                pos = nextPos;
            }

            if (!hasFmt || !IsOpusFormatTag(formatTag))
            {
                return new WwiseOpusHeaderInfo
                {
                    IsValid = false,
                    FormatTag = formatTag,
                    Diagnostic = $"WEM format tag 0x{formatTag:X4} is not a Wwise Opus format (expected 0x3039, 0x3040, or 0x3041)."
                };
            }

            if (channels <= 0 || channels > 8 || sampleRate <= 0 || !hasData || dataLength <= 0)
            {
                return new WwiseOpusHeaderInfo
                {
                    IsValid = false,
                    FormatTag = formatTag,
                    Channels = channels,
                    SampleRate = sampleRate,
                    Diagnostic = "Wwise Opus WEM has invalid channels, sample rate, or missing data chunk."
                };
            }

            long packetDataOffset = dataOffset;
            long packetDataLength = dataLength;

            // Detect Switch Opus NX optional container header inside data (0x80000001 ... 0x80000004)
            if (formatTag == FormatTagOpusNx && dataLength >= 32)
            {
                Span<byte> nxProbe = stackalloc byte[32];
                stream.Position = dataOffset;
                if (TryReadExact(stream, nxProbe))
                {
                    uint magic0 = BinaryPrimitives.ReadUInt32LittleEndian(nxProbe.Slice(0, 4));
                    if (magic0 == 0x80000001u)
                    {
                        uint nxHdrSize = BinaryPrimitives.ReadUInt32LittleEndian(nxProbe.Slice(4, 4));
                        int nxChannels = nxProbe[9];
                        if (nxChannels > 0 && nxChannels <= 8)
                        {
                            channels = nxChannels;
                        }
                        ushort nxPreSkip = BinaryPrimitives.ReadUInt16LittleEndian(nxProbe.Slice(22, 2));
                        if (nxPreSkip > 0 && nxPreSkip <= 3840)
                        {
                            preSkip = nxPreSkip;
                        }
                        long nxDataBlockPos = dataOffset + 8 + nxHdrSize;
                        if (nxDataBlockPos + 8 <= dataOffset + dataLength)
                        {
                            Span<byte> dataTag = stackalloc byte[8];
                            stream.Position = nxDataBlockPos;
                            if (TryReadExact(stream, dataTag) && BinaryPrimitives.ReadUInt32LittleEndian(dataTag.Slice(0, 4)) == 0x80000004u)
                            {
                                uint nxDataBytes = BinaryPrimitives.ReadUInt32LittleEndian(dataTag.Slice(4, 4));
                                packetDataOffset = nxDataBlockPos + 8;
                                packetDataLength = Math.Min(nxDataBytes, (dataOffset + dataLength) - packetDataOffset);
                            }
                        }
                    }
                }
            }

            // Determine exact packet framing without loading audio data into RAM
            var framing = DetectPacketFraming(
                stream,
                formatTag,
                packetDataOffset,
                packetDataLength,
                blockAlign,
                seekBytes,
                out int packetCount,
                cancellationToken);

            return new WwiseOpusHeaderInfo
            {
                IsValid = true,
                FormatTag = formatTag,
                Channels = channels,
                SampleRate = sampleRate,
                PreSkip = preSkip,
                SampleCount = sampleCount,
                BlockAlign = blockAlign,
                ChannelMask = channelMask,
                Framing = framing,
                PacketDataOffset = packetDataOffset,
                PacketDataLength = packetDataLength,
                PacketCount = packetCount,
                HasSeekTable = seekBytes != null && seekBytes.Length >= 2,
                HasLoop = hasLoop,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd,
                Diagnostic = framing == WwiseOpusPacketFraming.Unknown
                    ? "Wwise Opus data chunk framing could not be validated against seek table or length prefixes."
                    : null
            };
        }

        private static WwiseOpusPacketFraming DetectPacketFraming(
            Stream stream,
            ushort formatTag,
            long dataOffset,
            long dataLength,
            ushort blockAlign,
            byte[]? seekBytes,
            out int packetCount,
            CancellationToken cancellationToken)
        {
            packetCount = 0;

            // 1) Seek table (uint16 LE or BE packet lengths summing exactly to dataLength)
            if (seekBytes != null && seekBytes.Length >= 2 && (seekBytes.Length & 1) == 0)
            {
                int entries = seekBytes.Length / 2;
                long sumLe = 0;
                long sumBe = 0;
                bool validLe = true;
                bool validBe = true;
                for (int i = 0; i < entries; i++)
                {
                    ushort vLe = BinaryPrimitives.ReadUInt16LittleEndian(seekBytes.AsSpan(i * 2, 2));
                    ushort vBe = BinaryPrimitives.ReadUInt16BigEndian(seekBytes.AsSpan(i * 2, 2));
                    if (vLe == 0) validLe = false;
                    if (vBe == 0) validBe = false;
                    sumLe += vLe;
                    sumBe += vBe;
                }

                if (validLe && sumLe == dataLength && VerifyFirstOpusToc(stream, dataOffset))
                {
                    packetCount = entries;
                    return WwiseOpusPacketFraming.SeekTableUInt16LE;
                }
                if (validBe && sumBe == dataLength && VerifyFirstOpusToc(stream, dataOffset))
                {
                    packetCount = entries;
                    return WwiseOpusPacketFraming.SeekTableUInt16BE;
                }
            }

            // 2) Switch Opus NX 8-byte header ([uint32 BE len][uint32 BE rangeState][payload])
            if (formatTag == FormatTagOpusNx && ValidateSwitchNxFraming(stream, dataOffset, dataLength, out int nxCount, cancellationToken))
            {
                packetCount = nxCount;
                return WwiseOpusPacketFraming.SwitchOpusNxUInt32BE;
            }

            // 3) 16-bit Big-Endian packet length prefix (standard Wwise Opus 0x3041 / 0x3039 length-framed stream)
            if (ValidateUInt16PrefixedFraming(stream, dataOffset, dataLength, bigEndian: true, out int beCount, cancellationToken))
            {
                packetCount = beCount;
                return WwiseOpusPacketFraming.LengthPrefixedUInt16BE;
            }

            // 4) 16-bit Little-Endian packet length prefix
            if (ValidateUInt16PrefixedFraming(stream, dataOffset, dataLength, bigEndian: false, out int leCount, cancellationToken))
            {
                packetCount = leCount;
                return WwiseOpusPacketFraming.LengthPrefixedUInt16LE;
            }

            // 5) Switch Opus NX framing fallback even on 0x3041 if present
            if (formatTag != FormatTagOpusNx && ValidateSwitchNxFraming(stream, dataOffset, dataLength, out int nxFallbackCount, cancellationToken))
            {
                packetCount = nxFallbackCount;
                return WwiseOpusPacketFraming.SwitchOpusNxUInt32BE;
            }

            // 6) Fixed blockAlign CBR packets
            if (blockAlign > 0 && (dataLength % blockAlign) == 0 && VerifyFirstOpusToc(stream, dataOffset))
            {
                packetCount = (int)(dataLength / blockAlign);
                return WwiseOpusPacketFraming.FixedBlockAlign;
            }

            return WwiseOpusPacketFraming.Unknown;
        }

        private static bool ValidateUInt16PrefixedFraming(
            Stream stream,
            long dataOffset,
            long dataLength,
            bool bigEndian,
            out int count,
            CancellationToken cancellationToken)
        {
            count = 0;
            long pos = dataOffset;
            long end = dataOffset + dataLength;
            Span<byte> probe = stackalloc byte[4];

            while (pos < end)
            {
                if ((count & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (pos + 3 > end)
                {
                    return false;
                }
                stream.Position = pos;
                int toRead = (int)Math.Min(4L, end - pos);
                if (!TryReadExact(stream, probe.Slice(0, toRead)))
                {
                    return false;
                }

                ushort pktLen = bigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(probe.Slice(0, 2))
                    : BinaryPrimitives.ReadUInt16LittleEndian(probe.Slice(0, 2));
                if (pktLen == 0 || pos + 2 + pktLen > end)
                {
                    return false;
                }

                // Validate Opus TOC byte on packet start
                int tocAvail = Math.Min(pktLen, toRead - 2);
                if (GetOpusPacketSamples48k(probe.Slice(2, tocAvail)) <= 0)
                {
                    return false;
                }

                pos += 2 + pktLen;
                count++;
            }

            return count > 0 && pos == end;
        }

        private static bool ValidateSwitchNxFraming(
            Stream stream,
            long dataOffset,
            long dataLength,
            out int count,
            CancellationToken cancellationToken)
        {
            count = 0;
            long pos = dataOffset;
            long end = dataOffset + dataLength;
            Span<byte> probe = stackalloc byte[10];

            while (pos < end)
            {
                if ((count & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (pos + 9 > end)
                {
                    return false;
                }
                stream.Position = pos;
                int toRead = (int)Math.Min(10L, end - pos);
                if (!TryReadExact(stream, probe.Slice(0, toRead)))
                {
                    return false;
                }

                uint pktLen = BinaryPrimitives.ReadUInt32BigEndian(probe.Slice(0, 4));
                if (pktLen == 0 || pktLen > 1275 * 48 || pos + 8L + pktLen > end)
                {
                    return false;
                }

                int tocAvail = (int)Math.Min(pktLen, (uint)(toRead - 8));
                if (GetOpusPacketSamples48k(probe.Slice(8, tocAvail)) <= 0)
                {
                    return false;
                }

                pos += 8L + pktLen;
                count++;
            }

            return count > 0 && pos == end;
        }

        private static bool VerifyFirstOpusToc(Stream stream, long offset)
        {
            if (offset < 0 || offset >= stream.Length)
            {
                return false;
            }
            Span<byte> buf = stackalloc byte[2];
            int toRead = (int)Math.Min(2L, stream.Length - offset);
            stream.Position = offset;
            if (!TryReadExact(stream, buf.Slice(0, toRead)))
            {
                return false;
            }
            return GetOpusPacketSamples48k(buf.Slice(0, toRead)) > 0;
        }

        internal static byte[] BuildOpusHeadPacket(int channels, ushort preSkip, uint inputSampleRate)
        {
            if (channels <= 2)
            {
                var head = new byte[19];
                "OpusHead"u8.CopyTo(head.AsSpan(0, 8));
                head[8] = 1; // version
                head[9] = (byte)channels;
                BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10, 2), preSkip);
                BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12, 4), inputSampleRate);
                BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16, 2), 0); // output gain
                head[18] = 0; // channel mapping family 0 (mono/stereo)
                return head;
            }

            int mapIdx = Math.Clamp(channels - 3, 0, ChannelMapFamily1.Length - 1);
            var (streamCount, coupledCount, mapping) = ChannelMapFamily1[mapIdx];
            var multi = new byte[21 + channels];
            "OpusHead"u8.CopyTo(multi.AsSpan(0, 8));
            multi[8] = 1;
            multi[9] = (byte)channels;
            BinaryPrimitives.WriteUInt16LittleEndian(multi.AsSpan(10, 2), preSkip);
            BinaryPrimitives.WriteUInt32LittleEndian(multi.AsSpan(12, 4), inputSampleRate);
            BinaryPrimitives.WriteInt16LittleEndian(multi.AsSpan(16, 2), 0);
            multi[18] = 1; // channel mapping family 1 (Vorbis order)
            multi[19] = streamCount;
            multi[20] = coupledCount;
            mapping.AsSpan(0, Math.Min(mapping.Length, channels)).CopyTo(multi.AsSpan(21, channels));
            return multi;
        }

        private static byte[] BuildOpusTagsPacket(uint? loopStart, uint? loopEnd)
        {
            byte[] vendorBytes = Encoding.UTF8.GetBytes("AssetStudio");
            var comments = new List<byte[]>(2);
            if (loopStart.HasValue)
            {
                comments.Add(Encoding.UTF8.GetBytes($"LOOPSTART={loopStart.Value}"));
            }
            if (loopEnd.HasValue && loopEnd.Value > (loopStart ?? 0u))
            {
                comments.Add(Encoding.UTF8.GetBytes($"LOOPEND={loopEnd.Value}"));
            }

            int total = 8 + 4 + vendorBytes.Length + 4;
            for (int i = 0; i < comments.Count; i++)
            {
                total += 4 + comments[i].Length;
            }

            byte[] tags = new byte[total];
            int pos = 0;
            "OpusTags"u8.CopyTo(tags.AsSpan(pos, 8));
            pos += 8;
            BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(pos, 4), (uint)vendorBytes.Length);
            pos += 4;
            vendorBytes.CopyTo(tags.AsSpan(pos));
            pos += vendorBytes.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(pos, 4), (uint)comments.Count);
            pos += 4;
            for (int i = 0; i < comments.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(pos, 4), (uint)comments[i].Length);
                pos += 4;
                comments[i].CopyTo(tags.AsSpan(pos));
                pos += comments[i].Length;
            }
            return tags;
        }

        private static long WriteSinglePacketOggPage(
            Stream output,
            byte[] packet,
            byte headerType,
            long granulePos,
            uint serialNo,
            uint pageSeq)
        {
            int segCount = (packet.Length / 255) + 1;
            int pageSize = 27 + segCount + packet.Length;
            byte[] page = ArrayPool<byte>.Shared.Rent(pageSize);
            try
            {
                Span<byte> span = page.AsSpan(0, pageSize);
                WriteOggPageHeader(span, headerType, granulePos, serialNo, pageSeq, (byte)segCount);

                int rem = packet.Length;
                int segPos = 27;
                while (rem >= 255)
                {
                    span[segPos++] = 255;
                    rem -= 255;
                }
                span[segPos++] = (byte)rem;
                packet.CopyTo(span.Slice(segPos));

                uint crc = ComputeOggCrc32(span);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22, 4), crc);
                output.Write(page, 0, pageSize);
                return pageSize;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(page);
            }
        }

        private static long WriteAudioPacketsOggPages(
            Stream output,
            ReadOnlySpan<byte> pageBody,
            List<int> packetLengths,
            bool isEos,
            long granulePos,
            uint serialNo,
            ref uint pageSeq,
            ref int pagesWritten)
        {
            // Fast path: all packets fit into a single OggS page (<= 255 segments)
            int totalSegs = 0;
            for (int i = 0; i < packetLengths.Count; i++)
            {
                totalSegs += (packetLengths[i] / 255) + 1;
            }

            if (totalSegs <= 255)
            {
                int pageSize = 27 + totalSegs + pageBody.Length;
                byte[] page = ArrayPool<byte>.Shared.Rent(pageSize);
                try
                {
                    Span<byte> span = page.AsSpan(0, pageSize);
                    WriteOggPageHeader(span, isEos ? (byte)0x04 : (byte)0x00, granulePos, serialNo, pageSeq++, (byte)totalSegs);

                    int segPos = 27;
                    for (int i = 0; i < packetLengths.Count; i++)
                    {
                        int rem = packetLengths[i];
                        while (rem >= 255)
                        {
                            span[segPos++] = 255;
                            rem -= 255;
                        }
                        span[segPos++] = (byte)rem;
                    }

                    pageBody.CopyTo(span.Slice(27 + totalSegs));

                    uint crc = ComputeOggCrc32(span);
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22, 4), crc);
                    output.Write(page, 0, pageSize);
                    pagesWritten++;
                    return pageSize;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(page);
                }
            }

            // Multi-page continuation path for oversized packet (> 65025 bytes)
            long written = 0;
            int pktOffset = 0;
            for (int p = 0; p < packetLengths.Count; p++)
            {
                int pktLen = packetLengths[p];
                ReadOnlySpan<byte> pkt = pageBody.Slice(pktOffset, pktLen);
                pktOffset += pktLen;
                bool isLastPkt = p == packetLengths.Count - 1;
                int offset = 0;
                bool continued = false;
                while (true)
                {
                    int remaining = pkt.Length - offset;
                    int segsThisPage = Math.Min(255, (remaining / 255) + 1);
                    bool finishesPkt = segsThisPage < 255 || remaining < 255 * 255;
                    int bytesThisPage = finishesPkt ? remaining : 255 * 255;
                    byte flags = (byte)((continued ? 0x01 : 0x00) | (isLastPkt && finishesPkt && isEos ? 0x04 : 0x00));
                    long pageGranule = finishesPkt ? granulePos : -1L;

                    int pageSize = 27 + segsThisPage + bytesThisPage;
                    byte[] page = ArrayPool<byte>.Shared.Rent(pageSize);
                    try
                    {
                        Span<byte> span = page.AsSpan(0, pageSize);
                        WriteOggPageHeader(span, flags, pageGranule, serialNo, pageSeq++, (byte)segsThisPage);

                        int rem = bytesThisPage;
                        int segPos = 27;
                        if (finishesPkt)
                        {
                            while (rem >= 255)
                            {
                                span[segPos++] = 255;
                                rem -= 255;
                            }
                            span[segPos++] = (byte)rem;
                        }
                        else
                        {
                            for (int s = 0; s < 255; s++) span[segPos++] = 255;
                        }

                        pkt.Slice(offset, bytesThisPage).CopyTo(span.Slice(27 + segsThisPage));
                        uint crc = ComputeOggCrc32(span);
                        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22, 4), crc);
                        output.Write(page, 0, pageSize);
                        written += pageSize;
                        pagesWritten++;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(page);
                    }

                    offset += bytesThisPage;
                    continued = true;
                    if (finishesPkt)
                    {
                        break;
                    }
                }
            }
            return written;
        }

        private static void WriteOggPageHeader(
            Span<byte> span,
            byte headerType,
            long granulePos,
            uint serialNo,
            uint pageSeq,
            byte segmentCount)
        {
            span[0] = (byte)'O';
            span[1] = (byte)'g';
            span[2] = (byte)'g';
            span[3] = (byte)'S';
            span[4] = 0; // Ogg stream structure version
            span[5] = headerType;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(6, 8), granulePos);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14, 4), serialNo);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18, 4), pageSeq);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22, 4), 0u); // CRC placeholder
            span[26] = segmentCount;
        }

        private static uint ComputeDeterministicSerial(WwiseOpusHeaderInfo h)
        {
            uint hash = 2166136261u;
            hash = (hash ^ h.FormatTag) * 16777619u;
            hash = (hash ^ (uint)h.Channels) * 16777619u;
            hash = (hash ^ (uint)h.SampleRate) * 16777619u;
            hash = (hash ^ h.SampleCount) * 16777619u;
            hash = (hash ^ (uint)h.PacketDataLength) * 16777619u;
            return hash == 0 ? 0x574F5055u : hash;
        }

        private static uint[] BuildOggCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint r = i << 24;
                for (int bit = 0; bit < 8; bit++)
                {
                    r = (r & 0x80000000u) != 0 ? (r << 1) ^ 0x04C11DB7u : (r << 1);
                }
                table[i] = r;
            }
            return table;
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
