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
using AssetStudio.Modding;
using AssetStudio.Multimedia;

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

    public sealed class CriUsmCueEntry
    {
        public int Index { get; init; }
        public uint CueId { get; init; }
        public string Name { get; init; } = string.Empty;
        public long TimeMs { get; init; }
        public uint FrameIndex { get; init; }
        public string? Parameter { get; init; }
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
    }

    public sealed class CriUsmTrackDemuxResult
    {
        public bool Success { get; init; }
        public string TrackId { get; init; } = string.Empty;
        public VideoTrackDescriptor? Track { get; init; }
        public long BytesWritten { get; init; }
        public int ChunkCount { get; init; }
        public bool IsProtectedOrEncrypted { get; init; }
        public string? ErrorMessage { get; init; }
    }

    public sealed class CriUsmDocument
    {
        public string SourceName { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public int TotalChunkCount { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsEncrypted { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public IReadOnlyList<VideoTrackDescriptor> Tracks { get; init; } = Array.Empty<VideoTrackDescriptor>();
        public IReadOnlyList<CriUsmCueEntry> Cues { get; init; } = Array.Empty<CriUsmCueEntry>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    /// <summary>
    /// Streaming CRI Sofdec (.usm) XOR cipher used exclusively when the caller supplies an explicit decryption key.
    /// </summary>
    public static class CriUsmCipher
    {
        private static ReadOnlySpan<byte> AudioSeed => "URUC"u8;

        public static void DeriveMasks(ulong key, Span<byte> videoMask1, Span<byte> videoMask2, Span<byte> audioMask)
        {
            if (videoMask1.Length < 32 || videoMask2.Length < 32 || audioMask.Length < 32)
            {
                throw new ArgumentException("USM cipher mask spans must be at least 32 bytes.");
            }

            Span<byte> k = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(k, key);

            videoMask1[0x00] = k[0];
            videoMask1[0x01] = k[1];
            videoMask1[0x02] = k[2];
            videoMask1[0x03] = unchecked((byte)(k[3] - 0x34));
            videoMask1[0x04] = unchecked((byte)(k[4] + 0xF9));
            videoMask1[0x05] = (byte)(k[5] ^ 0x13);
            videoMask1[0x06] = unchecked((byte)(k[6] + 0x61));
            videoMask1[0x07] = (byte)(videoMask1[0x00] ^ 0xFF);
            videoMask1[0x08] = unchecked((byte)(videoMask1[0x01] + videoMask1[0x02]));
            videoMask1[0x09] = unchecked((byte)(videoMask1[0x01] - videoMask1[0x07]));
            videoMask1[0x0A] = (byte)(videoMask1[0x02] ^ 0xFF);
            videoMask1[0x0B] = (byte)(videoMask1[0x01] ^ 0xFF);
            videoMask1[0x0C] = unchecked((byte)(videoMask1[0x0B] + videoMask1[0x09]));
            videoMask1[0x0D] = unchecked((byte)(videoMask1[0x08] - videoMask1[0x03]));
            videoMask1[0x0E] = (byte)(videoMask1[0x0D] ^ 0xFF);
            videoMask1[0x0F] = unchecked((byte)(videoMask1[0x0A] - videoMask1[0x0B]));
            videoMask1[0x10] = unchecked((byte)(videoMask1[0x08] - videoMask1[0x0F]));
            videoMask1[0x11] = (byte)(videoMask1[0x10] ^ videoMask1[0x07]);
            videoMask1[0x12] = (byte)(videoMask1[0x0F] ^ 0xFF);
            videoMask1[0x13] = (byte)(videoMask1[0x03] ^ 0x10);
            videoMask1[0x14] = unchecked((byte)(videoMask1[0x04] - 0x32));
            videoMask1[0x15] = unchecked((byte)(videoMask1[0x05] + 0xED));
            videoMask1[0x16] = (byte)(videoMask1[0x06] ^ 0xF3);
            videoMask1[0x17] = unchecked((byte)(videoMask1[0x13] - videoMask1[0x0F]));
            videoMask1[0x18] = unchecked((byte)(videoMask1[0x15] + videoMask1[0x07]));
            videoMask1[0x19] = unchecked((byte)(0x21 - videoMask1[0x13]));
            videoMask1[0x1A] = (byte)(videoMask1[0x14] ^ videoMask1[0x17]);
            videoMask1[0x1B] = unchecked((byte)(videoMask1[0x16] + videoMask1[0x16]));
            videoMask1[0x1C] = unchecked((byte)(videoMask1[0x17] + 0x44));
            videoMask1[0x1D] = unchecked((byte)(videoMask1[0x03] + videoMask1[0x04]));
            videoMask1[0x1E] = unchecked((byte)(videoMask1[0x05] - videoMask1[0x16]));
            videoMask1[0x1F] = (byte)(videoMask1[0x1D] ^ videoMask1[0x13]);

            ReadOnlySpan<byte> seed = AudioSeed;
            for (int i = 0; i < 32; i++)
            {
                byte inv = (byte)(videoMask1[i] ^ 0xFF);
                videoMask2[i] = inv;
                audioMask[i] = (i & 1) == 1 ? seed[(i >> 1) & 3] : inv;
            }
        }

        public static void EncryptVideoPayloadInPlace(Span<byte> payload, ulong key)
        {
            if (payload.Length < 0x240)
            {
                return;
            }

            Span<byte> vm1Orig = stackalloc byte[32];
            Span<byte> vm2 = stackalloc byte[32];
            Span<byte> audioMask = stackalloc byte[32];
            DeriveMasks(key, vm1Orig, vm2, audioMask);

            Span<byte> vm1Head = stackalloc byte[32];
            vm1Orig.CopyTo(vm1Head);

            for (int i = 0; i < 0x100; i++)
            {
                vm1Head[i & 0x1F] ^= payload[0x140 + i];
                payload[0x40 + i] ^= vm1Head[i & 0x1F];
            }

            int dataSize = payload.Length - 0x40;
            for (int i = 0x100; i < dataSize; i++)
            {
                byte plain = payload[0x40 + i];
                payload[0x40 + i] = (byte)(plain ^ vm2[i & 0x1F]);
                vm2[i & 0x1F] = (byte)(plain ^ vm1Orig[i & 0x1F]);
            }
        }

        public static void DecryptVideoPayloadInPlace(Span<byte> payload, ulong key)
        {
            if (payload.Length < 0x240)
            {
                return;
            }

            Span<byte> vm1Orig = stackalloc byte[32];
            Span<byte> vm2 = stackalloc byte[32];
            Span<byte> audioMask = stackalloc byte[32];
            DeriveMasks(key, vm1Orig, vm2, audioMask);

            int dataSize = payload.Length - 0x40;
            for (int i = 0x100; i < dataSize; i++)
            {
                payload[0x40 + i] ^= vm2[i & 0x1F];
                vm2[i & 0x1F] = (byte)(payload[0x40 + i] ^ vm1Orig[i & 0x1F]);
            }

            Span<byte> vm1Head = stackalloc byte[32];
            vm1Orig.CopyTo(vm1Head);
            for (int i = 0; i < 0x100; i++)
            {
                vm1Head[i & 0x1F] ^= payload[0x140 + i];
                payload[0x40 + i] ^= vm1Head[i & 0x1F];
            }
        }

        public static void TransformAudioPayloadInPlace(Span<byte> payload, ulong key)
        {
            if (payload.Length <= 0x140)
            {
                return;
            }

            Span<byte> vm1 = stackalloc byte[32];
            Span<byte> vm2 = stackalloc byte[32];
            Span<byte> audioMask = stackalloc byte[32];
            DeriveMasks(key, vm1, vm2, audioMask);

            for (int i = 0x140; i < payload.Length; i++)
            {
                payload[i] ^= audioMask[i & 0x1F];
            }
        }

        public static void DecryptVideoChunkToStream(
            Stream source,
            long payloadLength,
            Stream destination,
            ulong key,
            byte[] copyBuffer,
            CancellationToken cancellationToken)
        {
            if (payloadLength < 0x240)
            {
                CopyExactRange(source, payloadLength, destination, copyBuffer, cancellationToken);
                return;
            }

            Span<byte> vm1Orig = stackalloc byte[32];
            Span<byte> vm2 = stackalloc byte[32];
            Span<byte> audioMask = stackalloc byte[32];
            DeriveMasks(key, vm1Orig, vm2, audioMask);

            byte[] head = ArrayPool<byte>.Shared.Rent(0x240);
            try
            {
                int readHead = ReadExactChunk(source, head, 0, 0x240);
                if (readHead < 0x240)
                {
                    throw new EndOfStreamException("Unexpected EOF while decrypting CRI USM video chunk header window.");
                }

                for (int i = 0x100; i < 0x200; i++)
                {
                    head[0x40 + i] ^= vm2[i & 0x1F];
                    vm2[i & 0x1F] = (byte)(head[0x40 + i] ^ vm1Orig[i & 0x1F]);
                }

                Span<byte> vm1Head = stackalloc byte[32];
                vm1Orig.CopyTo(vm1Head);
                for (int i = 0; i < 0x100; i++)
                {
                    vm1Head[i & 0x1F] ^= head[0x140 + i];
                    head[0x40 + i] ^= vm1Head[i & 0x1F];
                }

                destination.Write(head, 0, 0x240);

                long remaining = payloadLength - 0x240;
                long streamIdx = 0x200;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(remaining, copyBuffer.Length);
                    int n = source.Read(copyBuffer, 0, toRead);
                    if (n <= 0)
                    {
                        throw new EndOfStreamException("Unexpected EOF while decrypting CRI USM video chunk body.");
                    }

                    for (int k = 0; k < n; k++)
                    {
                        int idx = (int)((streamIdx + k) & 0x1F);
                        copyBuffer[k] ^= vm2[idx];
                        vm2[idx] = (byte)(copyBuffer[k] ^ vm1Orig[idx]);
                    }

                    destination.Write(copyBuffer, 0, n);
                    streamIdx += n;
                    remaining -= n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(head);
            }
        }

        public static void DecryptAudioChunkToStream(
            Stream source,
            long payloadLength,
            Stream destination,
            ulong key,
            byte[] copyBuffer,
            CancellationToken cancellationToken)
        {
            if (payloadLength <= 0x140)
            {
                CopyExactRange(source, payloadLength, destination, copyBuffer, cancellationToken);
                return;
            }

            Span<byte> vm1 = stackalloc byte[32];
            Span<byte> vm2 = stackalloc byte[32];
            Span<byte> audioMask = stackalloc byte[32];
            DeriveMasks(key, vm1, vm2, audioMask);

            long chunkPos = 0;
            long remaining = payloadLength;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(remaining, copyBuffer.Length);
                int n = source.Read(copyBuffer, 0, toRead);
                if (n <= 0)
                {
                    throw new EndOfStreamException("Unexpected EOF while decrypting CRI USM audio chunk.");
                }

                long startMaskPos = Math.Max(0x140L, chunkPos);
                if (startMaskPos < chunkPos + n)
                {
                    int localStart = (int)(startMaskPos - chunkPos);
                    for (int k = localStart; k < n; k++)
                    {
                        copyBuffer[k] ^= audioMask[(int)((chunkPos + k) & 0x1F)];
                    }
                }

                destination.Write(copyBuffer, 0, n);
                chunkPos += n;
                remaining -= n;
            }
        }

        private static void CopyExactRange(
            Stream source,
            long length,
            Stream destination,
            byte[] copyBuffer,
            CancellationToken cancellationToken)
        {
            long remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(remaining, copyBuffer.Length);
                int n = source.Read(copyBuffer, 0, toRead);
                if (n <= 0)
                {
                    throw new EndOfStreamException("Unexpected EOF while copying CRI USM chunk payload.");
                }

                destination.Write(copyBuffer, 0, n);
                remaining -= n;
            }
        }

        private static int ReadExactChunk(Stream stream, byte[] buffer, int offset, int count)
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
    }

    /// <summary>
    /// Pure-C# CRIWARE Sofdec (.usm / CRID) container parser and elementary stream demuxer.
    /// Reuses <see cref="CriUtfTableReader"/> read-only and streams directly from <see cref="Stream"/>
    /// under O(1) <see cref="ExternalResourceLimits"/> without full-file copies or unauthorized decryption.
    /// </summary>
    public static class CriUsmParser
    {
        public const int ChunkHeaderSize = 32;
        public const int MinimumDataOffset = 24;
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
            var cues = new List<CriUsmCueEntry>();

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
                        effectiveLimits.EnsureWithinSizeLimit(chunk.PayloadLength, $"CRI USM {chunk.FourCC} table");
                        if (chunk.PayloadLength > int.MaxValue)
                        {
                            diagnostics.Add(new ExternalDiagnostic(
                                "CRI_USM_OVERSIZED_TABLE",
                                ExternalDiagnosticSeverity.Warning,
                                $"Skipped {chunk.FourCC} {chunk.DataType} payload ({chunk.PayloadLength} bytes) exceeding managed span length.",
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
                                    cues,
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
                                    track.IsUsmXorEncrypted = true;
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

                        // Probe the first 64 bytes of the first audio/video stream chunk for codec metadata and
                        // masked/encrypted headers without reading the whole chunk into memory.
                        if (track.ChunkCount == 1 && chunk.PayloadLength >= 4)
                        {
                            int probeLen = (int)Math.Min(chunk.PayloadLength, 64L);
                            byte[] probe = new byte[probeLen];
                            int got = ReadExactOrEof(stream, probe, 0, probeLen);
                            if (got == probeLen)
                            {
                                InspectFirstElementaryChunkProbe(track, probe, diagnostics);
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
                    else if (chunk.FourCCValue == FourCC_CUE && chunk.PayloadLength > 0 && chunk.PayloadLength <= int.MaxValue)
                    {
                        effectiveLimits.EnsureWithinSizeLimit(chunk.PayloadLength, $"CRI USM {chunk.FourCC} cue table");
                        byte[]? cuePayload = ReadPayloadIfComplete(stream, (int)chunk.PayloadLength, streamLength >= 0);
                        if (cuePayload != null && CriUtfTableReader.IsUtfTable(cuePayload))
                        {
                            TryProcessCueUtfPayload(cuePayload, cues, diagnostics, effectiveLimits);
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
                    state.IsUsmXorEncrypted = true;
                    state.ProtectionStatus = containerProtection != ExternalProtectionStatus.None
                        ? containerProtection
                        : ExternalProtectionStatus.Encrypted;
                }

                if (state.IsEncrypted)
                {
                    state.Metadata["encryptionLayer"] = (state.IsUsmXorEncrypted, state.IsElementaryAudioEncrypted) switch
                    {
                        (true, true) => "both",
                        (false, true) => "elementary",
                        _ => "usm-xor"
                    };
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
            if (cues.Count > 0)
            {
                containerMeta["cueCount"] = cues.Count.ToString(CultureInfo.InvariantCulture);
            }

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
                Cues = cues,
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
            var profileHcaKeys = options.KeyProfiles?.ResolveCriwareHcaKeys(sourceFileName);
            bool hasKeyProfile = profileHcaKeys != null && profileHcaKeys.Count > 0;
            ulong? effectiveUsmKey = options.DecryptionKey ?? (hasKeyProfile ? profileHcaKeys![0].KeyCode : null);

            try
            {
                for (int i = 0; i < doc.Tracks.Count; i++)
                {
                    var track = doc.Tracks[i];
                    if (filter != null && !filter.Contains(track.TrackId))
                    {
                        continue;
                    }

                    bool isTrackProtected = track.IsEncrypted || track.ProtectionStatus != ExternalProtectionStatus.None;
                    if (isTrackProtected && !effectiveUsmKey.HasValue && !hasKeyProfile)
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

                    bool applyUsmXor = isTrackProtected && effectiveUsmKey.HasValue && ShouldApplyUsmXorCipher(track);
                    var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize);
                    writers[key] = new StreamWriterState(track, outPath, fs, applyUsmXor);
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
                                if (writerState.ApplyUsmXor && effectiveUsmKey.HasValue)
                                {
                                    if (chunk.FourCCValue == FourCC_SFV || chunk.FourCCValue == FourCC_ALP)
                                    {
                                        CriUsmCipher.DecryptVideoChunkToStream(
                                            sourceStream,
                                            chunk.PayloadLength,
                                            writerState.Stream,
                                            effectiveUsmKey.Value,
                                            copyBuf,
                                            cancellationToken);
                                    }
                                    else if (chunk.FourCCValue == FourCC_SFA)
                                    {
                                        CriUsmCipher.DecryptAudioChunkToStream(
                                            sourceStream,
                                            chunk.PayloadLength,
                                            writerState.Stream,
                                            effectiveUsmKey.Value,
                                            copyBuf,
                                            cancellationToken);
                                    }
                                    else
                                    {
                                        CopyChunkBytes(sourceStream, chunk.PayloadLength, writerState.Stream, copyBuf, writerState.Track.TrackId, cancellationToken);
                                    }

                                    totalWritten += chunk.PayloadLength;
                                    writerState.BytesWritten += chunk.PayloadLength;
                                }
                                else
                                {
                                    CopyChunkBytes(sourceStream, chunk.PayloadLength, writerState.Stream, copyBuf, writerState.Track.TrackId, cancellationToken);
                                    totalWritten += chunk.PayloadLength;
                                    writerState.BytesWritten += chunk.PayloadLength;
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

            bool audioProtectedDecodeFailed = false;
            string? audioDecodeErrorMessage = null;
            if (options.DecodeAudioToWav)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    if (!entry.Extracted
                        || entry.Kind != VideoTrackKind.Audio
                        || string.IsNullOrWhiteSpace(entry.OutputPath)
                        || !File.Exists(entry.OutputPath))
                    {
                        continue;
                    }

                    VideoTrackDescriptor? trackDesc = FindTrackById(doc.Tracks, entry.TrackId);
                    string wavFileName = $"{baseStem}_{DefaultExternalResourceExporter.SanitizeFileNameSegment(entry.TrackId)}.wav";
                    string wavOutPath = options.OverwriteExisting
                        ? SafePathValidator.ResolveSafeOutputPath(fullRoot, wavFileName)
                        : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, wavFileName, reservedPaths, checkExistingOnDisk: true);

                    if (TryDecodeDemuxedAudioFileToWav(
                            entry.OutputPath,
                            wavOutPath,
                            trackDesc,
                            limits,
                            options.DecryptionKey,
                            options.DecryptionSubkey,
                            options.KeyProfiles,
                            sourceFileName,
                            out long decodedBytes,
                            out bool protectedFail,
                            out string? decodeDiagnostic,
                            cancellationToken))
                    {
                        entries[i] = new VideoExtractedTrackEntry
                        {
                            TrackId = entry.TrackId,
                            Kind = entry.Kind,
                            Codec = entry.Codec,
                            Extracted = entry.Extracted,
                            OutputPath = entry.OutputPath,
                            OutputSizeBytes = entry.OutputSizeBytes,
                            DecodedAudioOutputPath = wavOutPath,
                            DecodedAudioSizeBytes = decodedBytes,
                            ChunkCount = entry.ChunkCount,
                            SkippedReason = entry.SkippedReason
                        };
                    }
                    else
                    {
                        bool treatProtectedFailure = protectedFail || (trackDesc?.IsEncrypted == true);
                        if (treatProtectedFailure)
                        {
                            audioProtectedDecodeFailed = true;
                            audioDecodeErrorMessage ??= decodeDiagnostic ?? $"Protected audio track '{entry.TrackId}' failed decryption/CRC16 verification.";
                            diagnostics.Add(new ExternalDiagnostic(
                                "CRI_DECODE_PROTECTED",
                                ExternalDiagnosticSeverity.Error,
                                decodeDiagnostic ?? audioDecodeErrorMessage,
                                entry.TrackId));
                        }
                        else if (!string.IsNullOrWhiteSpace(decodeDiagnostic))
                        {
                            diagnostics.Add(new ExternalDiagnostic(
                                "CRI_USM_AUDIO_DECODE_INFO",
                                ExternalDiagnosticSeverity.Warning,
                                decodeDiagnostic,
                                entry.TrackId));
                        }
                    }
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
                Success = !audioProtectedDecodeFailed,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = sidecarPath,
                Tracks = entries,
                Diagnostics = diagnostics,
                ErrorMessage = audioProtectedDecodeFailed ? audioDecodeErrorMessage : null
            };
        }

        public static CriUsmTrackDemuxResult DemuxTrackToStream(
            Stream sourceStream,
            string sourceName,
            string trackId,
            Stream destination,
            ulong? decryptionKey = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            return DemuxTrackToStream(
                sourceStream,
                sourceName,
                trackId,
                destination,
                decryptionKey,
                decryptionSubkey: null,
                keyProfiles: null,
                limits,
                cancellationToken);
        }

        public static CriUsmTrackDemuxResult DemuxTrackToStream(
            Stream sourceStream,
            string sourceName,
            string trackId,
            Stream destination,
            ulong? decryptionKey,
            ushort? decryptionSubkey,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sourceStream);
            ArgumentNullException.ThrowIfNull(destination);
            _ = decryptionSubkey;
            if (!sourceStream.CanSeek)
            {
                return new CriUsmTrackDemuxResult
                {
                    Success = false,
                    TrackId = trackId ?? string.Empty,
                    ErrorMessage = "CRI USM track demuxing requires a seekable source stream."
                };
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            sourceStream.Position = 0;
            var doc = Inspect(sourceStream, sourceName, effectiveLimits, cancellationToken);

            VideoTrackDescriptor? track = FindTrackById(doc.Tracks, trackId);
            if (track == null)
            {
                return new CriUsmTrackDemuxResult
                {
                    Success = false,
                    TrackId = trackId ?? string.Empty,
                    ErrorMessage = $"CRI USM track '{trackId}' was not found in '{sourceName}'."
                };
            }

            var profileHcaKeys = keyProfiles?.ResolveCriwareHcaKeys(sourceName);
            bool hasKeyProfile = profileHcaKeys != null && profileHcaKeys.Count > 0;
            ulong? effectiveUsmKey = decryptionKey ?? (hasKeyProfile ? profileHcaKeys![0].KeyCode : null);

            bool isProtected = track.IsEncrypted || track.ProtectionStatus != ExternalProtectionStatus.None;
            if (isProtected && !effectiveUsmKey.HasValue && !hasKeyProfile)
            {
                return new CriUsmTrackDemuxResult
                {
                    Success = false,
                    TrackId = track.TrackId,
                    Track = track,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = $"CRI USM track '{track.TrackId}' is encrypted or obfuscated ({track.ProtectionStatus}); streaming extraction is skipped without an explicit decryption key."
                };
            }

            uint targetStmId = ResolveFourCCFromTrack(track);
            int targetChNo = track.ChannelNumber;
            bool applyUsmXor = isProtected && effectiveUsmKey.HasValue && ShouldApplyUsmXorCipher(track);

            sourceStream.Position = 0;
            long streamLength = sourceStream.Length;
            byte[] headerBuf = new byte[ChunkHeaderSize];
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            long position = 0;
            long bytesWritten = 0;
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
                        && chunk.FourCCValue == targetStmId
                        && chunk.ChannelNumber == targetChNo)
                    {
                        if (applyUsmXor && effectiveUsmKey.HasValue)
                        {
                            if (chunk.FourCCValue == FourCC_SFV || chunk.FourCCValue == FourCC_ALP)
                            {
                                CriUsmCipher.DecryptVideoChunkToStream(sourceStream, chunk.PayloadLength, destination, effectiveUsmKey.Value, copyBuf, cancellationToken);
                            }
                            else if (chunk.FourCCValue == FourCC_SFA)
                            {
                                CriUsmCipher.DecryptAudioChunkToStream(sourceStream, chunk.PayloadLength, destination, effectiveUsmKey.Value, copyBuf, cancellationToken);
                            }
                            else
                            {
                                CopyChunkBytes(sourceStream, chunk.PayloadLength, destination, copyBuf, track.TrackId, cancellationToken);
                            }
                        }
                        else
                        {
                            CopyChunkBytes(sourceStream, chunk.PayloadLength, destination, copyBuf, track.TrackId, cancellationToken);
                        }

                        bytesWritten += chunk.PayloadLength;
                        chunkCount++;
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

            return new CriUsmTrackDemuxResult
            {
                Success = bytesWritten > 0,
                TrackId = track.TrackId,
                Track = track,
                BytesWritten = bytesWritten,
                ChunkCount = chunkCount,
                ErrorMessage = bytesWritten > 0 ? null : $"CRI USM track '{track.TrackId}' had no elementary data chunks."
            };
        }

        public static bool TryOpenAudioPcmStream(
            string filePath,
            out IAudioPcmStream? pcmStream,
            out VideoTrackDescriptor? track,
            out IReadOnlyList<ExternalDiagnostic> diagnostics,
            out string? errorMessage,
            string? trackId = null,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            pcmStream = null;
            track = null;
            diagnostics = Array.Empty<ExternalDiagnostic>();
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                errorMessage = $"CRI USM file not found: '{filePath}'.";
                return false;
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize, FileOptions.RandomAccess);
            return TryOpenAudioPcmStream(
                fs,
                Path.GetFileName(filePath),
                out pcmStream,
                out track,
                out diagnostics,
                out errorMessage,
                trackId,
                options,
                cancellationToken);
        }

        public static bool TryOpenAudioPcmStream(
            Stream sourceStream,
            string sourceName,
            out IAudioPcmStream? pcmStream,
            out VideoTrackDescriptor? track,
            out IReadOnlyList<ExternalDiagnostic> diagnostics,
            out string? errorMessage,
            string? trackId = null,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sourceStream);
            pcmStream = null;
            track = null;
            diagnostics = Array.Empty<ExternalDiagnostic>();
            errorMessage = null;
            options ??= new ExternalPreviewOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;

            if (!sourceStream.CanSeek)
            {
                errorMessage = "CRI USM audio streaming requires a seekable stream.";
                return false;
            }

            CriUsmDocument doc;
            try
            {
                sourceStream.Position = 0;
                doc = Inspect(sourceStream, sourceName, limits, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorMessage = ex.Message;
                return false;
            }

            VideoTrackDescriptor? audioTrack = SelectAudioTrack(doc, trackId, out string? selectError);
            if (audioTrack == null)
            {
                errorMessage = selectError;
                return false;
            }

            track = audioTrack;
            bool isProtected = audioTrack.IsEncrypted || audioTrack.ProtectionStatus != ExternalProtectionStatus.None;
            bool hasKeyProfile = options.KeyProfiles != null && options.KeyProfiles.ResolveCriwareHcaKeys(sourceName).Count > 0;
            if (isProtected && !options.DecryptionKey.HasValue && !hasKeyProfile)
            {
                errorMessage = $"Protected CRI USM audio track '{audioTrack.TrackId}' ({audioTrack.ProtectionStatus}) cannot be opened without an explicit decryption key.";
                diagnostics = new[]
                {
                    new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, audioTrack.TrackId)
                };
                return false;
            }

            double? effectiveMaxDuration = options.MaxDurationSeconds > 0
                && double.IsFinite(options.MaxDurationSeconds)
                && options.MaxDurationSeconds < double.MaxValue
                ? options.MaxDurationSeconds
                : null;

            string tempPath = MediaTempFiles.CreateUniquePath(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "assetstudio_usm_audio_",
                ".sfa");
            try
            {
                long written;
                using (var tempFs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, CopyBufferSize, FileOptions.SequentialScan))
                {
                    var demux = DemuxTrackPrefixToStream(
                        sourceStream,
                        sourceName,
                        doc,
                        audioTrack,
                        tempFs,
                        options.DecryptionKey,
                        options.KeyProfiles,
                        effectiveMaxDuration,
                        cancellationToken);
                    if (!demux.Success || demux.BytesWritten <= 0)
                    {
                        MediaTempFiles.TryDeleteNow(tempPath);
                        errorMessage = demux.ErrorMessage ?? $"Failed to demux CRI USM audio track '{audioTrack.TrackId}'.";
                        if (demux.IsProtectedOrEncrypted)
                        {
                            diagnostics = new[]
                            {
                                new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, audioTrack.TrackId)
                            };
                        }
                        return false;
                    }

                    written = demux.BytesWritten;
                }

                if (written <= 0)
                {
                    MediaTempFiles.TryDeleteNow(tempPath);
                    errorMessage = $"CRI USM audio track '{audioTrack.TrackId}' had no elementary data.";
                    return false;
                }

                var elemFs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.RandomAccess);
                bool transferredFs = false;
                try
                {
                    if (!TryOpenElementaryAudioPcmStream(
                        elemFs,
                        leaveOpen: false,
                        audioTrack,
                        options.DecryptionKey,
                        options.DecryptionSubkey,
                        options.KeyProfiles,
                        sourceName,
                        effectiveMaxDuration,
                        out IAudioPcmStream? innerPcm,
                        out bool protectedFailure,
                        out string? openErr,
                        cancellationToken)
                        || innerPcm == null)
                    {
                        transferredFs = true;
                        MediaTempFiles.TryDeleteNow(tempPath);
                        errorMessage = openErr ?? $"CRI USM audio track '{audioTrack.TrackId}' ({audioTrack.Codec}) cannot be opened for streaming PCM decode.";
                        if (protectedFailure)
                        {
                            diagnostics = new[]
                            {
                                new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, errorMessage, audioTrack.TrackId)
                            };
                        }
                        return false;
                    }

                    transferredFs = true;
                    pcmStream = new UsmTempFilePcmStream(innerPcm, tempPath);
                    return true;
                }
                finally
                {
                    if (!transferredFs)
                    {
                        elemFs.Dispose();
                        MediaTempFiles.TryDeleteNow(tempPath);
                    }
                }
            }
            catch
            {
                MediaTempFiles.TryDeleteNow(tempPath);
                throw;
            }
        }

        public static ExternalPreviewResult CreateAudioPreview(
            string filePath,
            string? trackId = null,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = trackId ?? string.Empty,
                    ErrorMessage = $"CRI USM file not found: '{filePath}'."
                };
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize, FileOptions.RandomAccess);
            return CreateAudioPreview(fs, Path.GetFileName(filePath), trackId, options, cancellationToken);
        }

        public static ExternalPreviewResult CreateAudioPreview(
            Stream sourceStream,
            string sourceName,
            string? trackId = null,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sourceStream);
            options ??= new ExternalPreviewOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;

            if (!sourceStream.CanSeek)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = trackId ?? string.Empty,
                    ErrorMessage = "CRI USM audio preview requires a seekable stream."
                };
            }

            sourceStream.Position = 0;
            CriUsmDocument doc;
            try
            {
                doc = Inspect(sourceStream, sourceName, limits, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = trackId ?? string.Empty,
                    ErrorMessage = ex.Message
                };
            }

            VideoTrackDescriptor? audioTrack = SelectAudioTrack(doc, trackId, out string? selectError);
            if (audioTrack == null)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = trackId ?? string.Empty,
                    ErrorMessage = selectError
                };
            }

            bool isProtected = audioTrack.IsEncrypted || audioTrack.ProtectionStatus != ExternalProtectionStatus.None;
            bool hasKeyProfile = options.KeyProfiles != null && options.KeyProfiles.ResolveCriwareHcaKeys(sourceName).Count > 0;
            if (isProtected && !options.DecryptionKey.HasValue && !hasKeyProfile)
            {
                string msg = $"Protected CRI USM audio track '{audioTrack.TrackId}' ({audioTrack.ProtectionStatus}) cannot be previewed without an explicit decryption key.";
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = audioTrack.TrackId,
                    OriginalDurationSeconds = audioTrack.DurationSeconds,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, audioTrack.TrackId)
                    }
                };
            }

            double maxDuration = options.MaxDurationSeconds > 0
                ? options.MaxDurationSeconds
                : ExternalPreviewOptions.DefaultMaxPreviewDurationSeconds;
            double? effectiveMaxDuration = double.IsFinite(maxDuration) && maxDuration < double.MaxValue
                ? maxDuration
                : null;
            int maxBytes = options.MaxPreviewBytes > 0
                ? options.MaxPreviewBytes
                : ExternalPreviewOptions.DefaultMaxPreviewBytes;
            long? effectiveMaxBytes = maxBytes == int.MaxValue ? null : maxBytes;

            string tempFilePath = MediaTempFiles.CreateUniquePath(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "assetstudio_usm_preview_",
                ".sfa");
            try
            {
                using (var demuxBuffer = new FileStream(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, CopyBufferSize, FileOptions.DeleteOnClose))
                {
                    var demux = DemuxTrackPrefixToStream(
                        sourceStream,
                        sourceName,
                        doc,
                        audioTrack,
                        demuxBuffer,
                        options.DecryptionKey,
                        options.KeyProfiles,
                        effectiveMaxDuration,
                        cancellationToken);

                    if (!demux.Success || demux.BytesWritten <= 0)
                    {
                        string demuxErr = demux.ErrorMessage ?? $"Failed to demux CRI USM audio track '{audioTrack.TrackId}'.";
                        return new ExternalPreviewResult
                        {
                            Success = false,
                            StreamId = audioTrack.TrackId,
                            OriginalDurationSeconds = audioTrack.DurationSeconds,
                            ErrorMessage = demuxErr,
                            Diagnostics = demux.IsProtectedOrEncrypted
                                ? new[] { new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, demuxErr, audioTrack.TrackId) }
                                : Array.Empty<ExternalDiagnostic>()
                        };
                    }

                    demuxBuffer.Position = 0;
                    if (TryOpenElementaryAudioPcmStream(
                        demuxBuffer,
                        leaveOpen: true,
                        audioTrack,
                        options.DecryptionKey,
                        options.DecryptionSubkey,
                        options.KeyProfiles,
                        sourceName,
                        effectiveMaxDuration,
                        out IAudioPcmStream? pcmStream,
                        out bool protectedFail,
                        out string? openError,
                        cancellationToken)
                        && pcmStream != null)
                    {
                        using (pcmStream)
                        {
                            byte[] wavBytes = WriteBoundedWavToArray(
                                pcmStream,
                                effectiveMaxDuration,
                                effectiveMaxBytes,
                                out long framesWritten,
                                out bool truncated,
                                cancellationToken);
                            if (wavBytes.Length <= 44)
                            {
                                return new ExternalPreviewResult
                                {
                                    Success = false,
                                    StreamId = audioTrack.TrackId,
                                    OriginalDurationSeconds = audioTrack.DurationSeconds,
                                    ErrorMessage = $"CRI USM audio track '{audioTrack.TrackId}' produced zero preview samples."
                                };
                            }

                            int sr = pcmStream.SampleRate > 0 ? pcmStream.SampleRate : audioTrack.SampleRate;
                            int ch = pcmStream.Channels > 0 ? pcmStream.Channels : audioTrack.Channels;
                            double previewDuration = sr > 0 ? (double)framesWritten / sr : 0d;
                            bool wasLengthTruncated = pcmStream.TotalFrames > 0 && framesWritten < pcmStream.TotalFrames;

                            return new ExternalPreviewResult
                            {
                                Success = true,
                                StreamId = audioTrack.TrackId,
                                WavBytes = wavBytes,
                                SampleRate = sr,
                                Channels = ch,
                                BitsPerSample = 16,
                                PreviewDurationSeconds = Math.Round(previewDuration, 6),
                                OriginalDurationSeconds = audioTrack.DurationSeconds > 0 ? audioTrack.DurationSeconds : Math.Round(previewDuration, 6),
                                IsTruncated = truncated || wasLengthTruncated
                            };
                        }
                    }

                    demuxBuffer.Position = 0;
                    using var wavOut = new MemoryStream();
                    bool ok = TryDecodeAudioStreamToWavStream(
                        demuxBuffer,
                        wavOut,
                        audioTrack,
                        limits,
                        options.DecryptionKey,
                        options.DecryptionSubkey,
                        options.KeyProfiles,
                        sourceName,
                        effectiveMaxDuration,
                        effectiveMaxBytes,
                        out int outSampleRate,
                        out int outChannels,
                        out int outBitsPerSample,
                        out double outDuration,
                        out bool fallbackTruncated,
                        out bool fallbackProtectedFail,
                        out string? decodeError,
                        cancellationToken);

                    if (!ok)
                    {
                        bool anyProtected = protectedFail || fallbackProtectedFail;
                        string err = decodeError ?? openError ?? $"CRI USM audio track '{audioTrack.TrackId}' ({audioTrack.Codec}) cannot be decoded for preview.";
                        return new ExternalPreviewResult
                        {
                            Success = false,
                            StreamId = audioTrack.TrackId,
                            OriginalDurationSeconds = audioTrack.DurationSeconds,
                            ErrorMessage = err,
                            Diagnostics = anyProtected
                                ? new[] { new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, err, audioTrack.TrackId) }
                                : Array.Empty<ExternalDiagnostic>()
                        };
                    }

                    byte[] fallbackBytes = wavOut.ToArray();
                    return new ExternalPreviewResult
                    {
                        Success = true,
                        StreamId = audioTrack.TrackId,
                        WavBytes = fallbackBytes,
                        SampleRate = outSampleRate > 0 ? outSampleRate : audioTrack.SampleRate,
                        Channels = outChannels > 0 ? outChannels : audioTrack.Channels,
                        BitsPerSample = outBitsPerSample > 0 ? outBitsPerSample : 16,
                        PreviewDurationSeconds = Math.Round(outDuration, 6),
                        OriginalDurationSeconds = audioTrack.DurationSeconds > 0 ? audioTrack.DurationSeconds : Math.Round(outDuration, 6),
                        IsTruncated = fallbackTruncated
                    };
                }
            }
            finally
            {
                MediaTempFiles.TryDeleteNow(tempFilePath);
            }
        }

        private static VideoTrackDescriptor? SelectAudioTrack(CriUsmDocument doc, string? trackId, out string? error)
        {
            error = null;
            VideoTrackDescriptor? audioTrack = null;
            if (!string.IsNullOrWhiteSpace(trackId))
            {
                audioTrack = FindTrackById(doc.Tracks, trackId);
            }
            else
            {
                for (int i = 0; i < doc.Tracks.Count; i++)
                {
                    if (doc.Tracks[i].Kind == VideoTrackKind.Audio)
                    {
                        audioTrack = doc.Tracks[i];
                        break;
                    }
                }
            }

            if (audioTrack == null)
            {
                error = string.IsNullOrWhiteSpace(trackId)
                    ? $"CRI USM container '{doc.SourceName}' does not contain an '@SFA' audio track."
                    : $"CRI USM audio track '{trackId}' was not found in '{doc.SourceName}'.";
                return null;
            }

            if (audioTrack.Kind != VideoTrackKind.Audio)
            {
                error = $"CRI USM track '{audioTrack.TrackId}' is a {audioTrack.Kind} track, not an audio track.";
                return null;
            }

            return audioTrack;
        }

        private static CriUsmTrackDemuxResult DemuxTrackPrefixToStream(
            Stream sourceStream,
            string sourceName,
            CriUsmDocument doc,
            VideoTrackDescriptor track,
            Stream destination,
            ulong? decryptionKey,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            double? maxDurationSeconds,
            CancellationToken cancellationToken)
        {
            var profileHcaKeys = keyProfiles?.ResolveCriwareHcaKeys(sourceName);
            bool hasKeyProfile = profileHcaKeys != null && profileHcaKeys.Count > 0;
            ulong? effectiveUsmKey = decryptionKey ?? (hasKeyProfile ? profileHcaKeys![0].KeyCode : null);

            bool isProtected = track.IsEncrypted || track.ProtectionStatus != ExternalProtectionStatus.None;
            if (isProtected && !effectiveUsmKey.HasValue && !hasKeyProfile)
            {
                return new CriUsmTrackDemuxResult
                {
                    Success = false,
                    TrackId = track.TrackId,
                    Track = track,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = $"CRI USM track '{track.TrackId}' is encrypted or obfuscated ({track.ProtectionStatus}); streaming extraction is skipped without an explicit decryption key."
                };
            }

            uint targetStmId = ResolveFourCCFromTrack(track);
            int targetChNo = track.ChannelNumber;
            bool applyUsmXor = isProtected && effectiveUsmKey.HasValue && ShouldApplyUsmXorCipher(track);

            long? targetElementaryBytes = null;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && track.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase) && track.SampleRate > 0 && track.Channels > 0)
            {
                long pcmBytes = (long)Math.Ceiling(maxDurationSeconds.Value * track.SampleRate) * track.Channels * 2L;
                targetElementaryBytes = pcmBytes + 4096L;
            }

            byte[]? headerProbe = maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && !targetElementaryBytes.HasValue
                ? new byte[512]
                : null;
            int headerProbeFilled = 0;

            sourceStream.Position = 0;
            long streamLength = sourceStream.Length;
            byte[] headerBuf = new byte[ChunkHeaderSize];
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            long position = 0;
            long bytesWritten = 0;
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
                        && chunk.FourCCValue == targetStmId
                        && chunk.ChannelNumber == targetChNo)
                    {
                        long writeStart = destination.CanSeek ? destination.Position : -1L;
                        if (applyUsmXor && effectiveUsmKey.HasValue)
                        {
                            CriUsmCipher.DecryptAudioChunkToStream(sourceStream, chunk.PayloadLength, destination, effectiveUsmKey.Value, copyBuf, cancellationToken);
                        }
                        else
                        {
                            CopyChunkBytes(sourceStream, chunk.PayloadLength, destination, copyBuf, track.TrackId, cancellationToken);
                        }

                        if (headerProbe != null && headerProbeFilled < headerProbe.Length && writeStart >= 0 && destination.CanSeek && destination.CanRead)
                        {
                            long endPos = destination.Position;
                            int want = (int)Math.Min(headerProbe.Length - headerProbeFilled, endPos - writeStart);
                            if (want > 0)
                            {
                                destination.Position = writeStart;
                                int readProbe = ReadExactOrEof(destination, headerProbe, headerProbeFilled, want);
                                headerProbeFilled += readProbe;
                                destination.Position = endPos;

                                if (TryEstimateElementaryBytesForDuration(
                                    headerProbe.AsSpan(0, headerProbeFilled),
                                    maxDurationSeconds!.Value,
                                    out long estimated))
                                {
                                    targetElementaryBytes = estimated;
                                    headerProbe = null;
                                }
                            }
                        }

                        bytesWritten += chunk.PayloadLength;
                        chunkCount++;

                        if (targetElementaryBytes.HasValue && bytesWritten >= targetElementaryBytes.Value)
                        {
                            break;
                        }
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

            return new CriUsmTrackDemuxResult
            {
                Success = bytesWritten > 0,
                TrackId = track.TrackId,
                Track = track,
                BytesWritten = bytesWritten,
                ChunkCount = chunkCount,
                ErrorMessage = bytesWritten > 0 ? null : $"CRI USM track '{track.TrackId}' had no elementary data chunks."
            };
        }

        private static bool TryEstimateElementaryBytesForDuration(
            ReadOnlySpan<byte> probe,
            double maxDurationSeconds,
            out long estimatedBytes)
        {
            estimatedBytes = 0;
            if (maxDurationSeconds <= 0d || !double.IsFinite(maxDurationSeconds))
            {
                return false;
            }

            if (probe.Length >= CriAdxDecoder.MinimumHeaderSize && CriAdxDecoder.IsAdxStream(probe))
            {
                ushort copyrightOffset = BinaryPrimitives.ReadUInt16BigEndian(probe.Slice(2, 2));
                int dataOffset = copyrightOffset + 4;
                int blockSize = probe[5];
                int channels = probe[7];
                uint sampleRate = BinaryPrimitives.ReadUInt32BigEndian(probe.Slice(8, 4));
                if (blockSize >= 3 && channels > 0 && channels <= 8 && sampleRate > 0)
                {
                    int samplesPerBlock = (blockSize - 2) * 2;
                    long groupsNeeded = (long)Math.Ceiling(maxDurationSeconds * sampleRate / samplesPerBlock) + 2L;
                    estimatedBytes = dataOffset + groupsNeeded * blockSize * channels;
                    return true;
                }
            }

            if (probe.Length >= 16 && CriHcaInspector.IsHcaStream(probe))
            {
                ushort headerSize = BinaryPrimitives.ReadUInt16BigEndian(probe.Slice(6, 2));
                if (probe.Length >= headerSize
                    && CriHcaInspector.TryInspect(probe.Slice(0, headerSize), awbSubkey: 0, out var hcaHeader, out _)
                    && hcaHeader != null
                    && hcaHeader.FrameSize > 0
                    && hcaHeader.SampleRate > 0)
                {
                    long framesNeeded = (long)Math.Ceiling((maxDurationSeconds * hcaHeader.SampleRate + hcaHeader.EncoderDelay) / CriHcaDecoder.SamplesPerFrame) + 2L;
                    estimatedBytes = hcaHeader.HeaderSize + framesNeeded * hcaHeader.FrameSize;
                    return true;
                }
            }

            if (probe.Length >= 44
                && probe[0] == (byte)'R' && probe[1] == (byte)'I' && probe[2] == (byte)'F' && probe[3] == (byte)'F'
                && probe[8] == (byte)'W' && probe[9] == (byte)'A' && probe[10] == (byte)'V' && probe[11] == (byte)'E')
            {
                int pos = 12;
                uint byteRate = 0;
                int dataStart = -1;
                while (pos + 8 <= probe.Length)
                {
                    uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(probe.Slice(pos + 4, 4));
                    int payload = pos + 8;
                    if (probe[pos] == (byte)'f' && probe[pos + 1] == (byte)'m' && probe[pos + 2] == (byte)'t' && probe[pos + 3] == (byte)' ' && payload + 12 <= probe.Length)
                    {
                        byteRate = BinaryPrimitives.ReadUInt32LittleEndian(probe.Slice(payload + 8, 4));
                    }
                    else if (probe[pos] == (byte)'d' && probe[pos + 1] == (byte)'a' && probe[pos + 2] == (byte)'t' && probe[pos + 3] == (byte)'a')
                    {
                        dataStart = payload;
                        break;
                    }

                    long next = (long)payload + chunkSize + (chunkSize & 1u);
                    if (next <= pos || next > probe.Length)
                    {
                        break;
                    }
                    pos = (int)next;
                }

                if (byteRate > 0 && dataStart >= 0)
                {
                    estimatedBytes = dataStart + (long)Math.Ceiling(maxDurationSeconds * byteRate) + 4096L;
                    return true;
                }
            }

            return false;
        }

        private static bool TryOpenElementaryAudioPcmStream(
            Stream source,
            bool leaveOpen,
            VideoTrackDescriptor? track,
            ulong? decryptionKey,
            ushort? decryptionSubkey,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            string? sourceName,
            double? maxDurationSeconds,
            out IAudioPcmStream? pcmStream,
            out bool protectedFailure,
            out string? diagnostic,
            CancellationToken cancellationToken)
        {
            pcmStream = null;
            protectedFailure = false;
            diagnostic = null;
            cancellationToken.ThrowIfCancellationRequested();

            source.Seek(0, SeekOrigin.Begin);
            Span<byte> probe = stackalloc byte[32];
            int probeRead = source.Read(probe);
            ReadOnlySpan<byte> probeSpan = probe.Slice(0, probeRead);
            source.Seek(0, SeekOrigin.Begin);

            if (CriAdxDecoder.IsAdxStream(probeSpan))
            {
                if (CriAdxPcmStream.TryOpen(source, leaveOpen, out CriAdxPcmStream? adxStream, out string? adxErr, maxDurationSeconds, downmixToStereo: false)
                    && adxStream != null)
                {
                    pcmStream = adxStream;
                    return true;
                }

                diagnostic = adxErr ?? "CRI USM ADX audio stream open failed.";
                protectedFailure = diagnostic.Contains("encrypted", StringComparison.OrdinalIgnoreCase);
                return false;
            }

            if (CriHcaInspector.IsHcaStream(probeSpan))
            {
                ushort requestedSubkey = decryptionSubkey ?? 0;
                ulong? resolvedKey = decryptionKey;
                ushort resolvedSubkey = requestedSubkey;

                if (CriHcaInspector.TryInspect(source, requestedSubkey, out var inspectedHca, out string? inspectErr)
                    && inspectedHca != null
                    && inspectedHca.IsEncrypted)
                {
                    if (!resolvedKey.HasValue)
                    {
                        var candidates = keyProfiles?.ResolveCriwareHcaKeys(sourceName);
                        if (CriHcaDecoder.TryResolveMatchingKeyProfile(
                                inspectedHca,
                                source,
                                requestedSubkey,
                                candidates,
                                out _,
                                out ulong matchedKey,
                                out ushort matchedSubkey,
                                out string? matchErr))
                        {
                            resolvedKey = matchedKey;
                            resolvedSubkey = matchedSubkey;
                        }
                        else
                        {
                            protectedFailure = true;
                            diagnostic = matchErr ?? $"Encrypted HCA requires matching key profile (cipher={inspectedHca.CipherType}, subkey=0x{requestedSubkey:X4}).";
                            if (!leaveOpen) source.Dispose();
                            return false;
                        }
                    }
                    else if (requestedSubkey == 0 && keyProfiles != null)
                    {
                        var candidates = keyProfiles.ResolveCriwareHcaKeys(sourceName);
                        if (CriHcaDecoder.TryResolveMatchingKeyProfile(
                                inspectedHca,
                                source,
                                requestedSubkey,
                                candidates,
                                out _,
                                out ulong matchedKey,
                                out ushort matchedSubkey,
                                out _))
                        {
                            resolvedKey = matchedKey;
                            resolvedSubkey = matchedSubkey;
                        }
                    }
                }
                else if (inspectedHca == null && !string.IsNullOrWhiteSpace(inspectErr))
                {
                    protectedFailure = track?.IsEncrypted == true;
                    diagnostic = inspectErr;
                    if (!leaveOpen) source.Dispose();
                    return false;
                }

                source.Seek(0, SeekOrigin.Begin);
                if (CriHcaPcmStream.TryOpen(
                    source,
                    leaveOpen,
                    out CriHcaPcmStream? hcaStream,
                    out bool isProtected,
                    out string? hcaErr,
                    awbSubkey: resolvedSubkey,
                    decryptionKey: resolvedKey,
                    maxDurationSeconds: maxDurationSeconds,
                    downmixToStereo: false)
                    && hcaStream != null)
                {
                    pcmStream = hcaStream;
                    return true;
                }

                protectedFailure = isProtected;
                diagnostic = hcaErr ?? "CRI USM HCA audio stream open failed.";
                return false;
            }

            if (probeRead >= 12
                && probeSpan[0] == (byte)'R' && probeSpan[1] == (byte)'I' && probeSpan[2] == (byte)'F' && probeSpan[3] == (byte)'F'
                && probeSpan[8] == (byte)'W' && probeSpan[9] == (byte)'A' && probeSpan[10] == (byte)'V' && probeSpan[11] == (byte)'E')
            {
                if (WavPcmStream.TryOpen(source, leaveOpen: true, out WavPcmStream? wavStream, out string? wavErr, downmixToStereo: false)
                    && wavStream != null)
                {
                    pcmStream = leaveOpen ? wavStream : new OwnedUsmPcmStream(wavStream, source);
                    return true;
                }

                source.Seek(0, SeekOrigin.Begin);
                if (FFmpegAudioPcmStream.TryOpen(source, leaveOpen: true, out FFmpegAudioPcmStream? ffWav, out string? ffWavErr, downmixToStereo: false, audioStreamIndex: 0)
                    && ffWav != null)
                {
                    pcmStream = leaveOpen ? ffWav : new OwnedUsmPcmStream(ffWav, source);
                    return true;
                }

                if (!leaveOpen) source.Dispose();
                diagnostic = ffWavErr ?? wavErr ?? "CRI USM WAV audio stream open failed.";
                return false;
            }

            if (track != null
                && track.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase)
                && track.SampleRate > 0
                && track.Channels > 0)
            {
                if (RawPcm16Stream.TryOpen(source, leaveOpen, track.SampleRate, track.Channels, maxDurationSeconds, out RawPcm16Stream? rawPcm, out string? rawErr)
                    && rawPcm != null)
                {
                    pcmStream = rawPcm;
                    return true;
                }

                diagnostic = rawErr ?? "CRI USM raw PCM audio stream open failed.";
                return false;
            }

            if (FFmpegAudioPcmStream.TryOpen(source, leaveOpen: true, out FFmpegAudioPcmStream? ffStream, out string? ffErr, downmixToStereo: false, audioStreamIndex: 0)
                && ffStream != null)
            {
                pcmStream = leaveOpen ? ffStream : new OwnedUsmPcmStream(ffStream, source);
                return true;
            }

            if (!leaveOpen) source.Dispose();
            diagnostic = ffErr ?? $"CRI USM audio track '{track?.TrackId ?? "audio"}' codec '{track?.Codec ?? "unknown"}' is not decodable to PCM.";
            return false;
        }

        private static byte[] WriteBoundedWavToArray(
            IAudioPcmStream pcmStream,
            double? maxDurationSeconds,
            long? maxOutputBytes,
            out long framesWritten,
            out bool truncated,
            CancellationToken cancellationToken)
        {
            const int WavHeaderSize = 44;
            int channels = pcmStream.Channels;
            int sampleRate = pcmStream.SampleRate;
            int frameBytes = channels * sizeof(short);
            framesWritten = 0;
            truncated = false;

            long maxFrames = long.MaxValue;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value) && sampleRate > 0)
            {
                double byDur = Math.Floor(maxDurationSeconds.Value * sampleRate);
                if (double.IsFinite(byDur) && byDur > 0d && byDur < maxFrames)
                {
                    maxFrames = (long)byDur;
                }
            }

            if (maxOutputBytes.HasValue && maxOutputBytes.Value > WavHeaderSize)
            {
                long byBytes = (maxOutputBytes.Value - WavHeaderSize) / frameBytes;
                if (byBytes > 0 && byBytes < maxFrames)
                {
                    maxFrames = byBytes;
                }
            }

            long estimatedBytes = WavHeaderSize;
            if (pcmStream.TotalFrames > 0)
            {
                long target = Math.Min(pcmStream.TotalFrames, maxFrames);
                estimatedBytes = Math.Min(int.MaxValue / 2L, WavHeaderSize + target * frameBytes);
            }

            using var outMs = new MemoryStream((int)Math.Max(WavHeaderSize, Math.Min(estimatedBytes, 16L * 1024L * 1024L)));
            Span<byte> header = stackalloc byte[WavHeaderSize];
            outMs.Write(header);

            int chunkFrames = 8192;
            short[] sampleBuf = ArrayPool<short>.Shared.Rent(chunkFrames * channels);
            byte[] byteBuf = ArrayPool<byte>.Shared.Rent(chunkFrames * frameBytes);
            try
            {
                while (framesWritten < maxFrames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(chunkFrames, maxFrames - framesWritten);
                    int got = pcmStream.ReadFrames(sampleBuf.AsSpan(0, toRead * channels));
                    if (got <= 0)
                    {
                        break;
                    }

                    int samples = got * channels;
                    int bytes = samples * sizeof(short);
                    if (BitConverter.IsLittleEndian)
                    {
                        System.Runtime.InteropServices.MemoryMarshal.AsBytes(sampleBuf.AsSpan(0, samples)).CopyTo(byteBuf.AsSpan(0, bytes));
                    }
                    else
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            BinaryPrimitives.WriteInt16LittleEndian(byteBuf.AsSpan(i * 2, 2), sampleBuf[i]);
                        }
                    }

                    outMs.Write(byteBuf, 0, bytes);
                    framesWritten += got;
                }

                if (framesWritten == maxFrames && maxFrames < long.MaxValue)
                {
                    int extra = pcmStream.ReadFrames(sampleBuf.AsSpan(0, channels));
                    if (extra > 0)
                    {
                        truncated = true;
                    }
                }

                long dataBytes = framesWritten * frameBytes;
                header[0] = (byte)'R'; header[1] = (byte)'I'; header[2] = (byte)'F'; header[3] = (byte)'F';
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), (uint)(36L + dataBytes));
                header[8] = (byte)'W'; header[9] = (byte)'A'; header[10] = (byte)'V'; header[11] = (byte)'E';
                header[12] = (byte)'f'; header[13] = (byte)'m'; header[14] = (byte)'t'; header[15] = (byte)' ';
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 16u);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(22, 2), (ushort)channels);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), (uint)sampleRate);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(28, 4), (uint)(sampleRate * frameBytes));
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(32, 2), (ushort)frameBytes);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(34, 2), 16);
                header[36] = (byte)'d'; header[37] = (byte)'a'; header[38] = (byte)'t'; header[39] = (byte)'a';
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(40, 4), (uint)dataBytes);
                outMs.Position = 0;
                outMs.Write(header);

                return outMs.ToArray();
            }
            finally
            {
                ArrayPool<short>.Shared.Return(sampleBuf);
                ArrayPool<byte>.Shared.Return(byteBuf);
            }
        }

        private sealed class OwnedUsmPcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private IDisposable? _owner;
            private bool _disposed;

            public OwnedUsmPcmStream(IAudioPcmStream inner, IDisposable owner)
            {
                _inner = inner;
                _owner = owner;
            }

            public int SampleRate => _inner?.SampleRate ?? 0;
            public int Channels => _inner?.Channels ?? 0;
            public long TotalFrames => _inner?.TotalFrames ?? 0;
            public long PositionFrames => _inner?.PositionFrames ?? 0;
            public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
            public bool HasLoop => _inner?.HasLoop ?? false;
            public long LoopStartFrame => _inner?.LoopStartFrame ?? 0;
            public long LoopEndFrame => _inner?.LoopEndFrame ?? 0;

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
                var owner = _owner;
                _owner = null;
                try
                {
                    inner?.Dispose();
                }
                finally
                {
                    owner?.Dispose();
                }
            }
        }

        private sealed class UsmTempFilePcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private readonly string _tempPath;
            private bool _disposed;

            public UsmTempFilePcmStream(IAudioPcmStream inner, string tempPath)
            {
                _inner = inner;
                _tempPath = tempPath;
            }

            public int SampleRate => _inner?.SampleRate ?? 0;
            public int Channels => _inner?.Channels ?? 0;
            public long TotalFrames => _inner?.TotalFrames ?? 0;
            public long PositionFrames => _inner?.PositionFrames ?? 0;
            public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
            public bool HasLoop => _inner?.HasLoop ?? false;
            public long LoopStartFrame => _inner?.LoopStartFrame ?? 0;
            public long LoopEndFrame => _inner?.LoopEndFrame ?? 0;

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

        private sealed class RawPcm16Stream : IAudioPcmStream
        {
            private const int ScratchBytes = 65536;

            private readonly Stream _stream;
            private readonly bool _leaveOpen;
            private readonly int _sampleRate;
            private readonly int _channels;
            private readonly int _frameBytes;
            private readonly long _totalFrames;
            private byte[]? _scratch;
            private long _positionFrames;
            private bool _disposed;

            private RawPcm16Stream(Stream stream, bool leaveOpen, int sampleRate, int channels, long totalFrames)
            {
                _stream = stream;
                _leaveOpen = leaveOpen;
                _sampleRate = sampleRate;
                _channels = channels;
                _frameBytes = channels * sizeof(short);
                _totalFrames = totalFrames;
                _scratch = ArrayPool<byte>.Shared.Rent(Math.Max(ScratchBytes, _frameBytes));
                if (_stream.CanSeek)
                {
                    _stream.Position = 0;
                }
            }

            public int SampleRate => _sampleRate;
            public int Channels => _channels;
            public long TotalFrames => _totalFrames;
            public long PositionFrames => _positionFrames;
            public bool CanSeek => !_disposed && _stream.CanSeek;
            public bool HasLoop => false;
            public long LoopStartFrame => 0;
            public long LoopEndFrame => 0;

            public static bool TryOpen(
                Stream stream,
                bool leaveOpen,
                int sampleRate,
                int channels,
                double? maxDurationSeconds,
                out RawPcm16Stream? pcmStream,
                out string? error)
            {
                pcmStream = null;
                error = null;
                if (sampleRate <= 0 || channels <= 0)
                {
                    error = "Invalid raw PCM format.";
                    if (!leaveOpen) stream.Dispose();
                    return false;
                }

                long frameBytes = channels * 2L;
                long totalFrames = stream.Length / frameBytes;
                if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
                {
                    long cap = (long)Math.Floor(maxDurationSeconds.Value * sampleRate);
                    if (cap > 0 && cap < totalFrames)
                    {
                        totalFrames = cap;
                    }
                }

                if (totalFrames <= 0)
                {
                    error = "Raw PCM stream contains zero frames.";
                    if (!leaveOpen) stream.Dispose();
                    return false;
                }

                pcmStream = new RawPcm16Stream(stream, leaveOpen, sampleRate, channels, totalFrames);
                return true;
            }

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int maxFrames = interleavedPcm16.Length / _channels;
                if (maxFrames <= 0 || _positionFrames >= _totalFrames)
                {
                    return 0;
                }

                int target = (int)Math.Min(maxFrames, _totalFrames - _positionFrames);
                byte[] scratch = _scratch!;
                int maxScratchFrames = Math.Max(1, scratch.Length / _frameBytes);
                int totalRead = 0;

                while (totalRead < target)
                {
                    int batchFrames = Math.Min(target - totalRead, maxScratchFrames);
                    int toRead = batchFrames * _frameBytes;
                    int got = ReadExactOrEof(_stream, scratch, 0, toRead);
                    int actualFrames = got / _frameBytes;
                    if (actualFrames <= 0)
                    {
                        break;
                    }

                    int samples = actualFrames * _channels;
                    ReadOnlySpan<byte> src = scratch.AsSpan(0, actualFrames * _frameBytes);
                    Span<short> dst = interleavedPcm16.Slice(totalRead * _channels, samples);
                    if (BitConverter.IsLittleEndian)
                    {
                        src.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(dst));
                    }
                    else
                    {
                        for (int i = 0; i < samples; i++)
                        {
                            dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2));
                        }
                    }

                    totalRead += actualFrames;
                    _positionFrames += actualFrames;
                    if (got < toRead)
                    {
                        break;
                    }
                }

                return totalRead;
            }

            public bool TrySeekFrame(long frameIndex)
            {
                if (_disposed || !_stream.CanSeek || frameIndex < 0)
                {
                    return false;
                }

                long target = Math.Min(frameIndex, _totalFrames);
                _stream.Position = target * _frameBytes;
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
                byte[]? scratch = _scratch;
                _scratch = null;
                if (scratch != null)
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }

                if (!_leaveOpen)
                {
                    _stream.Dispose();
                }
            }
        }

        private static bool TryDecodeDemuxedAudioFileToWav(
            string demuxedAudioPath,
            string wavOutputPath,
            VideoTrackDescriptor? track,
            ExternalResourceLimits limits,
            ulong? decryptionKey,
            ushort? decryptionSubkey,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            string? sourceName,
            out long decodedBytes,
            out bool protectedFailure,
            out string? diagnostic,
            CancellationToken cancellationToken)
        {
            decodedBytes = 0;
            protectedFailure = false;
            diagnostic = null;

            using var inFs = new FileStream(demuxedAudioPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize, FileOptions.RandomAccess);
            bool success;
            using (var outFs = new FileStream(wavOutputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, CopyBufferSize))
            {
                success = TryDecodeAudioStreamToWavStream(
                    inFs,
                    outFs,
                    track,
                    limits,
                    decryptionKey,
                    decryptionSubkey,
                    keyProfiles,
                    sourceName,
                    maxDurationSeconds: limits.MaxMediaDurationSeconds > 0d && limits.MaxMediaDurationSeconds < double.MaxValue ? limits.MaxMediaDurationSeconds : null,
                    maxOutputBytes: limits.MaxDecompressedBytes > 0 && limits.MaxDecompressedBytes < long.MaxValue ? limits.MaxDecompressedBytes : null,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out protectedFailure,
                    out diagnostic,
                    cancellationToken);
                if (success)
                {
                    decodedBytes = outFs.Length;
                }
            }

            if (!success)
            {
                try { if (File.Exists(wavOutputPath)) File.Delete(wavOutputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            return success;
        }

        private static bool TryDecodeAudioStreamToWavStream(
            Stream source,
            Stream wavDestination,
            VideoTrackDescriptor? track,
            ExternalResourceLimits limits,
            ulong? decryptionKey,
            ushort? decryptionSubkey,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            string? sourceName,
            double? maxDurationSeconds,
            long? maxOutputBytes,
            out int sampleRate,
            out int channels,
            out int bitsPerSample,
            out double durationSeconds,
            out bool truncated,
            out bool protectedFailure,
            out string? diagnostic,
            CancellationToken cancellationToken)
        {
            sampleRate = 0;
            channels = 0;
            bitsPerSample = 16;
            durationSeconds = 0d;
            truncated = false;
            protectedFailure = false;
            diagnostic = null;

            source.Seek(0, SeekOrigin.Begin);
            Span<byte> probe = stackalloc byte[32];
            int probeRead = source.Read(probe);
            ReadOnlySpan<byte> probeSpan = probe.Slice(0, probeRead);
            source.Seek(0, SeekOrigin.Begin);

            if (CriAdxDecoder.IsAdxStream(probeSpan))
            {
                var adx = CriAdxDecoder.DecodeToStream(
                    source,
                    wavDestination,
                    maxDurationSeconds: maxDurationSeconds,
                    maxOutputBytes: maxOutputBytes,
                    embedSmplLoopChunk: true,
                    cancellationToken: cancellationToken);
                if (adx.Success && adx.Header != null)
                {
                    sampleRate = adx.Header.SampleRate;
                    channels = adx.Header.ChannelCount;
                    bitsPerSample = 16;
                    durationSeconds = sampleRate > 0 ? (double)adx.DecodedSamplesPerChannel / sampleRate : 0d;
                    truncated = adx.DecodedSamplesPerChannel < adx.Header.TotalSamples;
                    return true;
                }

                protectedFailure = adx.Header?.IsEncrypted == true;
                diagnostic = adx.Diagnostic ?? "CRI USM ADX audio decode failed.";
                return false;
            }

            if (CriHcaInspector.IsHcaStream(probeSpan))
            {
                ushort requestedSubkey = decryptionSubkey ?? 0;
                ulong? resolvedKey = decryptionKey;
                ushort resolvedSubkey = requestedSubkey;

                if (CriHcaInspector.TryInspect(source, requestedSubkey, out var inspectedHca, out string? inspectErr)
                    && inspectedHca != null
                    && inspectedHca.IsEncrypted)
                {
                    if (!resolvedKey.HasValue)
                    {
                        var candidates = keyProfiles?.ResolveCriwareHcaKeys(sourceName);
                        if (CriHcaDecoder.TryResolveMatchingKeyProfile(
                                inspectedHca,
                                source,
                                requestedSubkey,
                                candidates,
                                out _,
                                out ulong matchedKey,
                                out ushort matchedSubkey,
                                out string? matchErr))
                        {
                            resolvedKey = matchedKey;
                            resolvedSubkey = matchedSubkey;
                        }
                        else
                        {
                            protectedFailure = true;
                            diagnostic = matchErr ?? $"Encrypted HCA requires matching key profile (cipher={inspectedHca.CipherType}, subkey=0x{requestedSubkey:X4}).";
                            return false;
                        }
                    }
                    else if (requestedSubkey == 0 && keyProfiles != null)
                    {
                        var candidates = keyProfiles.ResolveCriwareHcaKeys(sourceName);
                        if (CriHcaDecoder.TryResolveMatchingKeyProfile(
                                inspectedHca,
                                source,
                                requestedSubkey,
                                candidates,
                                out _,
                                out ulong matchedKey,
                                out ushort matchedSubkey,
                                out _))
                        {
                            resolvedKey = matchedKey;
                            resolvedSubkey = matchedSubkey;
                        }
                    }
                }
                else if (inspectedHca == null && !string.IsNullOrWhiteSpace(inspectErr))
                {
                    protectedFailure = track?.IsEncrypted == true;
                    diagnostic = inspectErr;
                    return false;
                }

                source.Seek(0, SeekOrigin.Begin);
                var hca = CriHcaDecoder.DecodeToStream(
                    source,
                    wavDestination,
                    awbSubkey: resolvedSubkey,
                    decryptionKey: resolvedKey,
                    maxDurationSeconds: maxDurationSeconds,
                    maxOutputBytes: maxOutputBytes,
                    embedSmplLoopChunk: true,
                    cancellationToken: cancellationToken);
                if (hca.Success && hca.Header != null)
                {
                    sampleRate = hca.Header.SampleRate;
                    channels = hca.Header.Channels;
                    bitsPerSample = 16;
                    durationSeconds = sampleRate > 0 ? (double)hca.DecodedSamplesPerChannel / sampleRate : 0d;
                    truncated = hca.DecodedSamplesPerChannel < hca.Header.SampleCount;
                    return true;
                }

                protectedFailure = hca.IsProtectedOrEncrypted || hca.Header?.IsEncrypted == true;
                diagnostic = hca.Diagnostic ?? "CRI USM HCA audio decode failed.";
                return false;
            }

            if (probeRead >= 12
                && probeSpan[0] == (byte)'R' && probeSpan[1] == (byte)'I' && probeSpan[2] == (byte)'F' && probeSpan[3] == (byte)'F'
                && probeSpan[8] == (byte)'W' && probeSpan[9] == (byte)'A' && probeSpan[10] == (byte)'V' && probeSpan[11] == (byte)'E')
            {
                if (CriwareStreamHelpers.TryInspectWavHeader(
                        source,
                        out int wavRate,
                        out int wavCh,
                        out int wavBits,
                        out _,
                        out double wavDur,
                        out _,
                        out _,
                        out _))
                {
                    sampleRate = wavRate;
                    channels = wavCh;
                    bitsPerSample = wavBits;
                    durationSeconds = wavDur;
                }

                source.Seek(0, SeekOrigin.Begin);
                CriwareStreamHelpers.CopyStreamPooled(source, wavDestination, cancellationToken);
                return true;
            }

            if (track != null
                && track.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase)
                && track.SampleRate > 0
                && track.Channels > 0)
            {
                int frameBytes = track.Channels * 2;
                long pcmBytes = source.Length - (source.Length % frameBytes);
                if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0 && double.IsFinite(maxDurationSeconds.Value) && maxDurationSeconds.Value < double.MaxValue)
                {
                    double rawByDur = Math.Floor(maxDurationSeconds.Value * track.SampleRate) * frameBytes;
                    if (double.IsFinite(rawByDur) && rawByDur > 0 && rawByDur < pcmBytes)
                    {
                        pcmBytes = (long)rawByDur;
                        truncated = true;
                    }
                }

                if (maxOutputBytes.HasValue && maxOutputBytes.Value > 44)
                {
                    long maxByMem = (maxOutputBytes.Value - 44) - ((maxOutputBytes.Value - 44) % frameBytes);
                    if (maxByMem > 0 && maxByMem < pcmBytes)
                    {
                        pcmBytes = maxByMem;
                        truncated = true;
                    }
                }

                if (pcmBytes <= 0 || pcmBytes > uint.MaxValue - 36)
                {
                    diagnostic = "CRI USM PCM audio stream size cannot be written as standard RIFF WAV.";
                    return false;
                }

                Span<byte> hdr = stackalloc byte[44];
                hdr[0] = (byte)'R'; hdr[1] = (byte)'I'; hdr[2] = (byte)'F'; hdr[3] = (byte)'F';
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)(36 + pcmBytes));
                hdr[8] = (byte)'W'; hdr[9] = (byte)'A'; hdr[10] = (byte)'V'; hdr[11] = (byte)'E';
                hdr[12] = (byte)'f'; hdr[13] = (byte)'m'; hdr[14] = (byte)'t'; hdr[15] = (byte)' ';
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), 16u);
                BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(20, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(22, 2), (ushort)track.Channels);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(24, 4), (uint)track.SampleRate);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), (uint)(track.SampleRate * frameBytes));
                BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(32, 2), (ushort)frameBytes);
                BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(34, 2), 16);
                hdr[36] = (byte)'d'; hdr[37] = (byte)'a'; hdr[38] = (byte)'t'; hdr[39] = (byte)'a';
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(40, 4), (uint)pcmBytes);
                wavDestination.Write(hdr);

                byte[] copyBuf = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    long remaining = pcmBytes;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(remaining, copyBuf.Length);
                        int n = source.Read(copyBuf, 0, toRead);
                        if (n <= 0)
                        {
                            break;
                        }

                        wavDestination.Write(copyBuf, 0, n);
                        remaining -= n;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(copyBuf);
                }

                sampleRate = track.SampleRate;
                channels = track.Channels;
                bitsPerSample = 16;
                durationSeconds = (double)(pcmBytes / frameBytes) / sampleRate;
                _ = limits;
                return true;
            }

            diagnostic = $"CRI USM audio track '{track?.TrackId ?? "audio"}' codec '{track?.Codec ?? "unknown"}' is not decodable to PCM WAV by the pure-managed CRIWARE decoder.";
            return false;
        }

        private static bool ShouldApplyUsmXorCipher(VideoTrackDescriptor track)
        {
            if (track.Metadata.TryGetValue("encryptionLayer", out string? layer))
            {
                return !string.Equals(layer, "elementary", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        private static VideoTrackDescriptor? FindTrackById(IReadOnlyList<VideoTrackDescriptor> tracks, string? trackId)
        {
            if (string.IsNullOrWhiteSpace(trackId))
            {
                return null;
            }

            for (int i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].TrackId.Equals(trackId, StringComparison.OrdinalIgnoreCase))
                {
                    return tracks[i];
                }
            }

            return null;
        }

        private static void CopyChunkBytes(
            Stream source,
            long length,
            Stream destination,
            byte[] copyBuf,
            string trackId,
            CancellationToken cancellationToken)
        {
            long remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(remaining, CopyBufferSize);
                int n = source.Read(copyBuf, 0, toRead);
                if (n <= 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF while demuxing CRI USM track '{trackId}'.");
                }

                destination.Write(copyBuf, 0, n);
                remaining -= n;
            }
        }

        private static void TryProcessUtfChunk(
            CriUsmChunkHeader chunk,
            byte[] payload,
            Dictionary<(uint StmId, int ChNo), MutableTrackState> tracksByKey,
            List<(uint StmId, int ChNo)> trackOrder,
            List<CriUsmCueEntry> cues,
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

            if (chunk.FourCCValue == FourCC_CUE)
            {
                ProcessCueTable(table, cues);
                return;
            }

            if (IsMediaStreamFourCC(chunk.FourCCValue))
            {
                var track = GetOrCreateTrack(tracksByKey, trackOrder, chunk.FourCCValue, chunk.ChannelNumber);
                ProcessTrackUtfTable(track, chunk.DataType, table, diagnostics);
            }
        }

        private static void TryProcessCueUtfPayload(
            byte[] payload,
            List<CriUsmCueEntry> cues,
            List<ExternalDiagnostic> diagnostics,
            ExternalResourceLimits limits)
        {
            try
            {
                var table = CriUtfTableReader.Read(payload, limits, currentDepth: 1);
                ProcessCueTable(table, cues);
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
                    $"Failed to parse '@UTF' table in @CUE chunk: {ex.Message}",
                    "@CUE"));
            }
        }

        private static void ProcessCueTable(CriUtfTable table, List<CriUsmCueEntry> cues)
        {
            for (int r = 0; r < table.Rows.Count; r++)
            {
                var row = table.Rows[r];
                uint cueId = (uint)cues.Count;
                if (row.TryGetUInt32("cue_id", out uint c1) || row.TryGetUInt32("CueId", out c1) || row.TryGetUInt32("id", out c1))
                {
                    cueId = c1;
                }

                string name = string.Empty;
                if (!(row.TryGetString("cue_name", out name) && !string.IsNullOrWhiteSpace(name))
                    && !(row.TryGetString("CueName", out name) && !string.IsNullOrWhiteSpace(name))
                    && !(row.TryGetString("name", out name) && !string.IsNullOrWhiteSpace(name))
                    && !(row.TryGetString("label", out name) && !string.IsNullOrWhiteSpace(name)))
                {
                    name = $"Cue_{cueId}";
                }

                long timeMs = 0;
                if (row.TryGetInt64("time_ms", out long t1) || row.TryGetInt64("time", out t1) || row.TryGetInt64("Time", out t1) || row.TryGetInt64("start_time", out t1))
                {
                    timeMs = t1;
                }

                uint frameIndex = 0;
                if (row.TryGetUInt32("frame_index", out uint f1) || row.TryGetUInt32("frame", out f1) || row.TryGetUInt32("Frame", out f1))
                {
                    frameIndex = f1;
                }

                string? param = null;
                if ((row.TryGetString("param", out string p1) && !string.IsNullOrEmpty(p1))
                    || (row.TryGetString("Param", out p1) && !string.IsNullOrEmpty(p1))
                    || (row.TryGetString("user_data", out p1) && !string.IsNullOrEmpty(p1)))
                {
                    param = p1;
                }

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["cueId"] = cueId.ToString(CultureInfo.InvariantCulture),
                    ["timeMs"] = timeMs.ToString(CultureInfo.InvariantCulture),
                    ["frameIndex"] = frameIndex.ToString(CultureInfo.InvariantCulture)
                };
                if (!string.IsNullOrEmpty(param))
                {
                    meta["param"] = param;
                }

                cues.Add(new CriUsmCueEntry
                {
                    Index = cues.Count,
                    CueId = cueId,
                    Name = name,
                    TimeMs = timeMs,
                    FrameIndex = frameIndex,
                    Parameter = param,
                    Metadata = meta
                });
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
                    track.IsUsmXorEncrypted = true;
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
                track.IsUsmXorEncrypted = true;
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

        private static void InspectFirstElementaryChunkProbe(
            MutableTrackState track,
            ReadOnlySpan<byte> probe,
            List<ExternalDiagnostic> diagnostics)
        {
            if (probe.Length < 4 || track.Kind != VideoTrackKind.Audio)
            {
                return;
            }

            if (!track.IsEncrypted)
            {
                // Masked HCA header: 'H'|0x80, 'C'|0x80, 'A'|0x80, 0x00
                if (probe[0] == 0xC8 && probe[1] == 0xC3 && probe[2] == 0xC1 && probe[3] == 0x00)
                {
                    track.IsEncrypted = true;
                    track.IsElementaryAudioEncrypted = true;
                    track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_AUDIO_ENCRYPTED",
                        ExternalDiagnosticSeverity.Warning,
                        $"CRI USM audio track '{track.TrackId}' contains a masked HCA stream header; protected audio will not be decrypted.",
                        track.TrackId));
                    return;
                }

                // Encrypted ADX header: 0x80 0x00 with encryption flag bit (0x08) at byte 19
                if (probe.Length >= 20 && probe[0] == 0x80 && probe[1] == 0x00 && (probe[19] & 0x08) != 0)
                {
                    track.IsEncrypted = true;
                    track.IsElementaryAudioEncrypted = true;
                    track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    diagnostics.Add(new ExternalDiagnostic(
                        "CRI_USM_AUDIO_ENCRYPTED",
                        ExternalDiagnosticSeverity.Warning,
                        $"CRI USM audio track '{track.TrackId}' contains an encrypted ADX stream; protected audio will not be decrypted.",
                        track.TrackId));
                    return;
                }
            }

            if (CriAdxDecoder.IsAdxStream(probe) && CriAdxDecoder.TryParseHeader(probe, out var adxHeader, out _) && adxHeader != null)
            {
                if (string.IsNullOrWhiteSpace(track.Codec) || track.Codec.Equals("CRI-Sofdec-Audio", StringComparison.OrdinalIgnoreCase))
                {
                    track.Codec = "ADX";
                }

                if (track.Channels <= 0) track.Channels = adxHeader.ChannelCount;
                if (track.SampleRate <= 0) track.SampleRate = adxHeader.SampleRate;
                if (track.TotalSamples <= 0) track.TotalSamples = adxHeader.TotalSamples;
            }
            else if (CriHcaInspector.IsHcaStream(probe))
            {
                if (string.IsNullOrWhiteSpace(track.Codec) || track.Codec.Equals("CRI-Sofdec-Audio", StringComparison.OrdinalIgnoreCase))
                {
                    track.Codec = "HCA";
                }

                if (CriHcaInspector.TryInspect(probe, awbSubkey: 0, out var hcaHeader, out _) && hcaHeader != null)
                {
                    if (track.Channels <= 0) track.Channels = hcaHeader.Channels;
                    if (track.SampleRate <= 0) track.SampleRate = hcaHeader.SampleRate;
                    if (track.TotalSamples <= 0) track.TotalSamples = hcaHeader.SampleCount;
                    if (hcaHeader.IsEncrypted && !track.IsEncrypted)
                    {
                        track.IsEncrypted = true;
                        track.IsElementaryAudioEncrypted = true;
                        track.ProtectionStatus = ExternalProtectionStatus.Encrypted;
                    }
                }
            }
            else if (probe.Length >= 12
                && probe[0] == (byte)'R' && probe[1] == (byte)'I' && probe[2] == (byte)'F' && probe[3] == (byte)'F'
                && probe[8] == (byte)'W' && probe[9] == (byte)'A' && probe[10] == (byte)'V' && probe[11] == (byte)'E')
            {
                if (string.IsNullOrWhiteSpace(track.Codec) || track.Codec.Equals("CRI-Sofdec-Audio", StringComparison.OrdinalIgnoreCase))
                {
                    track.Codec = "PCM";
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
            1 => "PCM",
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
                if (codec.Equals("PCM", StringComparison.OrdinalIgnoreCase)) return ".pcm";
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
            public StreamWriterState(VideoTrackDescriptor track, string outputPath, FileStream stream, bool applyUsmXor)
            {
                Track = track;
                OutputPath = outputPath;
                Stream = stream;
                ApplyUsmXor = applyUsmXor;
            }

            public VideoTrackDescriptor Track { get; }
            public string OutputPath { get; }
            public FileStream Stream { get; }
            public bool ApplyUsmXor { get; }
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
            public bool IsUsmXorEncrypted { get; set; }
            public bool IsElementaryAudioEncrypted { get; set; }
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
