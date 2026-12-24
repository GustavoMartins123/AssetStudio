#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Video
{
    /// <summary>
    /// Pure-C# header and box/element inspector for standard video containers:
    /// ISO BMFF (.mp4, .m4v, .mov), EBML/Matroska (.webm, .mkv), and Ogg Video (.ogv).
    /// Streams directly from <see cref="Stream"/> under O(1) <see cref="ExternalResourceLimits"/>
    /// with zero full-file copies and zero native dependencies.
    /// </summary>
    public static class StandardVideoInspector
    {
        private const int MaxSmallBoxReadBytes = 256 * 1024;
        private const int OggTailScanBytes = 64 * 1024;

        public static bool IsIsoBmff(ReadOnlySpan<byte> header)
        {
            if (header.Length < 12)
            {
                return false;
            }

            uint size = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
            if (size != 0 && size != 1 && size < 8)
            {
                return false;
            }

            return header[4] == (byte)'f'
                && header[5] == (byte)'t'
                && header[6] == (byte)'y'
                && header[7] == (byte)'p';
        }

        public static bool IsEbml(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == 0x1A
                && header[1] == 0x45
                && header[2] == 0xDF
                && header[3] == 0xA3;
        }

        public static bool IsOgg(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'O'
                && header[1] == (byte)'g'
                && header[2] == (byte)'g'
                && header[3] == (byte)'S';
        }

        public static VideoContainerMetadata InspectIsoBmff(
            Stream stream,
            string sourceName,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("ISO BMFF inspection requires a readable, seekable stream.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            long fileLength = stream.Length;
            effectiveLimits.EnsureWithinSizeLimit(fileLength, sourceName);
            stream.Position = 0;

            var state = new IsoParseState(sourceName, effectiveLimits);
            ParseIsoBoxes(stream, 0, fileLength, depth: 0, state, currentTrack: null, cancellationToken);

            if (!state.SawFtyp && !state.SawMoov)
            {
                throw new InvalidDataException($"Input '{sourceName}' does not contain valid ISO BMFF ('ftyp'/'moov') boxes.");
            }

            string formatId = string.Equals(state.MajorBrand, "qt  ", StringComparison.OrdinalIgnoreCase)
                || sourceName.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)
                ? ExternalVideoModule.IsoBmffMovFormatId
                : ExternalVideoModule.IsoBmffMp4FormatId;

            string displayName = formatId == ExternalVideoModule.IsoBmffMovFormatId
                ? "QuickTime Movie (MOV / ISO BMFF)"
                : "MPEG-4 Video (MP4 / ISO BMFF)";

            double containerDuration = state.MovieTimescale > 0 && state.MovieDuration > 0
                ? (double)state.MovieDuration / state.MovieTimescale
                : 0d;

            var tracks = new List<VideoTrackDescriptor>(state.Tracks.Count);
            bool anyEncrypted = false;

            for (int i = 0; i < state.Tracks.Count; i++)
            {
                var trk = state.Tracks[i];
                double trackDuration = trk.MediaTimescale > 0 && trk.MediaDuration > 0
                    ? (double)trk.MediaDuration / trk.MediaTimescale
                    : (state.MovieTimescale > 0 && trk.TrackDuration > 0
                        ? (double)trk.TrackDuration / state.MovieTimescale
                        : containerDuration);

                if (trackDuration > 0d)
                {
                    effectiveLimits.EnsureWithinDurationLimit(trackDuration, $"ISO BMFF track {trk.TrackId}");
                    if (trackDuration > containerDuration)
                    {
                        containerDuration = trackDuration;
                    }
                }

                double frameRate = 0d;
                if (trk.Kind == VideoTrackKind.Video && trk.SampleCount > 0 && trackDuration > 0d)
                {
                    frameRate = trk.SampleCount / trackDuration;
                }

                if (trk.IsEncrypted)
                {
                    anyEncrypted = true;
                }

                int width = trk.SampleWidth > 0 ? trk.SampleWidth : trk.TrackWidth;
                int height = trk.SampleHeight > 0 ? trk.SampleHeight : trk.TrackHeight;

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(trk.HandlerType))
                {
                    meta["handlerType"] = trk.HandlerType;
                }

                if (!string.IsNullOrEmpty(trk.RawCodecFourCC))
                {
                    meta["codecFourCC"] = trk.RawCodecFourCC;
                }

                if (trk.MediaTimescale > 0)
                {
                    meta["timescale"] = trk.MediaTimescale.ToString(CultureInfo.InvariantCulture);
                }

                tracks.Add(new VideoTrackDescriptor
                {
                    TrackId = trk.TrackId > 0 ? $"track_{trk.TrackId}" : $"track_{i + 1}",
                    Kind = trk.Kind,
                    Codec = string.IsNullOrEmpty(trk.CodecName) ? "Unknown" : trk.CodecName,
                    Name = !string.IsNullOrWhiteSpace(trk.HandlerName) ? trk.HandlerName : $"track_{trk.TrackId}",
                    ChannelNumber = (int)trk.TrackId,
                    Width = width,
                    Height = height,
                    FrameRate = Math.Round(frameRate, 6),
                    DurationSeconds = Math.Round(trackDuration, 6),
                    SampleRate = trk.SampleRate,
                    Channels = trk.Channels,
                    Language = trk.Language,
                    TotalFrames = trk.SampleCount,
                    IsEncrypted = trk.IsEncrypted,
                    ProtectionStatus = trk.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    Metadata = meta
                });
            }

            if (containerDuration > 0d)
            {
                effectiveLimits.EnsureWithinDurationLimit(containerDuration, sourceName);
            }

            var containerMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["boxCount"] = state.BoxCount.ToString(CultureInfo.InvariantCulture),
                ["trackCount"] = tracks.Count.ToString(CultureInfo.InvariantCulture)
            };

            if (!string.IsNullOrEmpty(state.MajorBrand))
            {
                containerMeta["majorBrand"] = state.MajorBrand.Trim();
            }

            if (state.CompatibleBrands.Count > 0)
            {
                containerMeta["compatibleBrands"] = string.Join(",", state.CompatibleBrands);
            }

            if (state.MovieTimescale > 0)
            {
                containerMeta["movieTimescale"] = state.MovieTimescale.ToString(CultureInfo.InvariantCulture);
            }

            return new VideoContainerMetadata
            {
                FormatId = formatId,
                DisplayName = displayName,
                FilePath = sourceName,
                FileSizeBytes = fileLength,
                DurationSeconds = Math.Round(containerDuration, 6),
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Tracks = tracks,
                Metadata = containerMeta,
                Diagnostics = state.Diagnostics
            };
        }

        private static void ParseIsoBoxes(
            Stream stream,
            long startOffset,
            long endOffset,
            int depth,
            IsoParseState state,
            IsoTrackState? currentTrack,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"ISO BMFF box nesting ({state.SourceName})");

            long pos = startOffset;
            byte[] headerBuf = new byte[16];

            while (pos + 8 <= endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.BoxCount++;
                state.Limits.EnsureWithinEntryLimit(state.BoxCount, $"ISO BMFF boxes ({state.SourceName})");

                stream.Position = pos;
                if (ReadExact(stream, headerBuf, 0, 8) < 8)
                {
                    break;
                }

                uint size32 = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));
                string boxType = Encoding.ASCII.GetString(headerBuf, 4, 4);
                long headerSize = 8;
                long boxSize;

                if (size32 == 1)
                {
                    if (pos + 16 > endOffset || ReadExact(stream, headerBuf, 8, 8) < 8)
                    {
                        break;
                    }

                    ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(headerBuf.AsSpan(8, 8));
                    if (size64 < 16 || size64 > long.MaxValue)
                    {
                        break;
                    }

                    headerSize = 16;
                    boxSize = (long)size64;
                }
                else if (size32 == 0)
                {
                    boxSize = endOffset - pos;
                }
                else
                {
                    if (size32 < 8)
                    {
                        break;
                    }

                    boxSize = size32;
                }

                long boxEnd = ClampEndOffset(pos, boxSize, endOffset);

                long payloadStart = pos + headerSize;
                long payloadLen = boxEnd - payloadStart;

                switch (boxType)
                {
                    case "ftyp":
                        state.SawFtyp = true;
                        ReadIsoFtyp(stream, payloadStart, payloadLen, state);
                        break;

                    case "moov":
                        state.SawMoov = true;
                        ParseIsoBoxes(stream, payloadStart, boxEnd, depth + 1, state, null, cancellationToken);
                        break;

                    case "mvhd":
                        ReadIsoMvhd(stream, payloadStart, payloadLen, state);
                        break;

                    case "trak":
                        var newTrack = new IsoTrackState();
                        state.Tracks.Add(newTrack);
                        ParseIsoBoxes(stream, payloadStart, boxEnd, depth + 1, state, newTrack, cancellationToken);
                        break;

                    case "mdia":
                    case "minf":
                    case "stbl":
                        if (currentTrack != null)
                        {
                            ParseIsoBoxes(stream, payloadStart, boxEnd, depth + 1, state, currentTrack, cancellationToken);
                        }
                        break;

                    case "tkhd":
                        if (currentTrack != null)
                        {
                            ReadIsoTkhd(stream, payloadStart, payloadLen, currentTrack);
                        }
                        break;

                    case "mdhd":
                        if (currentTrack != null)
                        {
                            ReadIsoMdhd(stream, payloadStart, payloadLen, currentTrack);
                        }
                        break;

                    case "hdlr":
                        if (currentTrack != null)
                        {
                            ReadIsoHdlr(stream, payloadStart, payloadLen, currentTrack);
                        }
                        break;

                    case "stsd":
                        if (currentTrack != null)
                        {
                            ReadIsoStsd(stream, payloadStart, payloadLen, currentTrack, state);
                        }
                        break;

                    case "stts":
                        if (currentTrack != null)
                        {
                            ReadIsoStts(stream, payloadStart, payloadLen, currentTrack, state);
                        }
                        break;
                }

                if (boxEnd <= pos)
                {
                    break;
                }

                pos = boxEnd;
            }
        }

        private static void ReadIsoFtyp(Stream stream, long offset, long length, IsoParseState state)
        {
            if (length < 8)
            {
                return;
            }

            int toRead = (int)Math.Min(length, 512);
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 8)
            {
                return;
            }

            state.MajorBrand = Encoding.ASCII.GetString(buf, 0, 4);
            for (int i = 8; i + 4 <= toRead; i += 4)
            {
                string brand = Encoding.ASCII.GetString(buf, i, 4).Trim();
                if (!string.IsNullOrEmpty(brand) && !state.CompatibleBrands.Contains(brand))
                {
                    state.CompatibleBrands.Add(brand);
                }
            }
        }

        private static void ReadIsoMvhd(Stream stream, long offset, long length, IsoParseState state)
        {
            if (length < 24)
            {
                return;
            }

            int toRead = (int)Math.Min(length, 40);
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 20)
            {
                return;
            }

            byte version = buf[0];
            if (version == 1 && toRead >= 32)
            {
                state.MovieTimescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
                state.MovieDuration = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24, 8));
            }
            else if (version == 0 && toRead >= 20)
            {
                state.MovieTimescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
                state.MovieDuration = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
            }
        }

        private static void ReadIsoTkhd(Stream stream, long offset, long length, IsoTrackState track)
        {
            if (length < 84)
            {
                return;
            }

            int toRead = (int)Math.Min(length, 96);
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 84)
            {
                return;
            }

            byte version = buf[0];
            int widthOffset;
            if (version == 1 && toRead >= 96)
            {
                track.TrackId = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
                track.TrackDuration = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(28, 8));
                widthOffset = 88;
            }
            else
            {
                track.TrackId = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
                track.TrackDuration = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
                widthOffset = 76;
            }

            if (widthOffset + 8 <= toRead)
            {
                uint fixedWidth = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(widthOffset, 4));
                uint fixedHeight = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(widthOffset + 4, 4));
                track.TrackWidth = (int)(fixedWidth >> 16);
                track.TrackHeight = (int)(fixedHeight >> 16);
            }
        }

        private static void ReadIsoMdhd(Stream stream, long offset, long length, IsoTrackState track)
        {
            if (length < 24)
            {
                return;
            }

            int toRead = (int)Math.Min(length, 40);
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 22)
            {
                return;
            }

            byte version = buf[0];
            int langOffset;
            if (version == 1 && toRead >= 34)
            {
                track.MediaTimescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
                track.MediaDuration = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24, 8));
                langOffset = 32;
            }
            else
            {
                track.MediaTimescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
                track.MediaDuration = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
                langOffset = 20;
            }

            if (langOffset + 2 <= toRead)
            {
                ushort packedLang = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(langOffset, 2));
                int c1 = ((packedLang >> 10) & 0x1F) + 0x60;
                int c2 = ((packedLang >> 5) & 0x1F) + 0x60;
                int c3 = (packedLang & 0x1F) + 0x60;
                if (c1 is >= 'a' and <= 'z' && c2 is >= 'a' and <= 'z' && c3 is >= 'a' and <= 'z')
                {
                    string lang = new string(new[] { (char)c1, (char)c2, (char)c3 });
                    if (!string.Equals(lang, "und", StringComparison.OrdinalIgnoreCase))
                    {
                        track.Language = lang;
                    }
                }
            }
        }

        private static void ReadIsoHdlr(Stream stream, long offset, long length, IsoTrackState track)
        {
            if (length < 24)
            {
                return;
            }

            int toRead = (int)Math.Min(length, 256);
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 24)
            {
                return;
            }

            string handlerType = Encoding.ASCII.GetString(buf, 8, 4);
            track.HandlerType = handlerType;
            track.Kind = handlerType switch
            {
                "vide" => VideoTrackKind.Video,
                "soun" => VideoTrackKind.Audio,
                "subt" or "sbtl" or "text" or "tx3g" => VideoTrackKind.Subtitle,
                _ => VideoTrackKind.Unknown
            };

            if (toRead > 24)
            {
                int nameLen = toRead - 24;
                int zeroIdx = Array.IndexOf(buf, (byte)0, 24, nameLen);
                int actualLen = zeroIdx >= 24 ? zeroIdx - 24 : nameLen;
                if (actualLen > 0)
                {
                    track.HandlerName = Encoding.UTF8.GetString(buf, 24, actualLen).Trim();
                }
            }
        }

        private static void ReadIsoStsd(Stream stream, long offset, long length, IsoTrackState track, IsoParseState state)
        {
            if (length < 16)
            {
                return;
            }

            int toRead = (int)Math.Min(length, Math.Min(MaxSmallBoxReadBytes, 4096));
            byte[] buf = new byte[toRead];
            stream.Position = offset;
            if (ReadExact(stream, buf, 0, toRead) < 16)
            {
                return;
            }

            uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4, 4));
            if (entryCount == 0)
            {
                return;
            }

            state.Limits.EnsureWithinEntryLimit(entryCount, $"ISO BMFF stsd entries ({state.SourceName})");

            uint entrySize = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(8, 4));
            if (entrySize < 8)
            {
                return;
            }

            string fourCc = Encoding.ASCII.GetString(buf, 12, 4);
            track.RawCodecFourCC = fourCc;
            track.CodecName = MapIsoCodecFourCC(fourCc);

            if (string.Equals(fourCc, "encv", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fourCc, "enca", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fourCc, "encs", StringComparison.OrdinalIgnoreCase))
            {
                track.IsEncrypted = true;
                state.Diagnostics.Add(new ExternalDiagnostic(
                    "ISO_BMFF_ENCRYPTED_TRACK",
                    ExternalDiagnosticSeverity.Warning,
                    $"ISO BMFF track {track.TrackId} uses protected sample entry '{fourCc}'; encrypted content is not decrypted.",
                    $"track_{track.TrackId}"));
            }

            int entryPayloadStart = 16; // 8 bytes stsd header + 8 bytes entry box header
            if (track.Kind == VideoTrackKind.Video && entryPayloadStart + 28 <= toRead)
            {
                // VisualSampleEntry: 6 reserved + 2 data_ref_idx + 16 pre_defined/reserved = 24 bytes -> width (2), height (2)
                ushort w = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(entryPayloadStart + 24, 2));
                ushort h = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(entryPayloadStart + 26, 2));
                if (w > 0) track.SampleWidth = w;
                if (h > 0) track.SampleHeight = h;
            }
            else if (track.Kind == VideoTrackKind.Audio && entryPayloadStart + 28 <= toRead)
            {
                // AudioSampleEntry: 6 reserved + 2 data_ref_idx + 8 reserved = 16 bytes -> channelcount (2), samplesize (2), pre_defined (2), reserved (2), samplerate (4, 16.16 fixed)
                ushort channels = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(entryPayloadStart + 16, 2));
                uint fixedSampleRate = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(entryPayloadStart + 24, 4));
                if (channels > 0) track.Channels = channels;
                int sampleRate = (int)(fixedSampleRate >> 16);
                if (sampleRate > 0) track.SampleRate = sampleRate;
            }
        }

        private static void ReadIsoStts(Stream stream, long offset, long length, IsoTrackState track, IsoParseState state)
        {
            if (length < 8)
            {
                return;
            }

            Span<byte> header = stackalloc byte[8];
            stream.Position = offset;
            int headerRead = 0;
            while (headerRead < 8)
            {
                int n = stream.Read(header.Slice(headerRead));
                if (n <= 0)
                {
                    return;
                }

                headerRead += n;
            }

            uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
            state.Limits.EnsureWithinEntryLimit(entryCount, $"ISO BMFF stts entries ({state.SourceName})");

            long maxEntries = Math.Min(entryCount, (length - 8) / 8);
            if (maxEntries <= 0)
            {
                track.SampleCount = 0;
                return;
            }

            const int EntriesPerChunk = 1024;
            int chunkEntries = (int)Math.Min(maxEntries, EntriesPerChunk);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkEntries * 8);
            try
            {
                long totalSamples = 0;
                long remainingEntries = maxEntries;
                while (remainingEntries > 0)
                {
                    int batchEntries = (int)Math.Min(remainingEntries, chunkEntries);
                    int bytesToRead = batchEntries * 8;
                    int bytesRead = ReadExact(stream, buffer, 0, bytesToRead);
                    int fullEntries = bytesRead / 8;
                    ReadOnlySpan<byte> span = buffer.AsSpan(0, fullEntries * 8);
                    for (int i = 0; i < fullEntries; i++)
                    {
                        uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(i * 8, 4));
                        totalSamples += sampleCount;
                    }

                    if (bytesRead < bytesToRead)
                    {
                        break;
                    }

                    remainingEntries -= fullEntries;
                }

                track.SampleCount = totalSamples;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static string MapIsoCodecFourCC(string fourCc) => fourCc switch
        {
            "avc1" or "avc3" => $"H.264 ({fourCc})",
            "hvc1" or "hev1" => $"H.265/HEVC ({fourCc})",
            "vp09" => "VP9 (vp09)",
            "vp08" => "VP8 (vp08)",
            "av01" => "AV1 (av01)",
            "mp4v" => "MPEG-4 Visual (mp4v)",
            "mp4a" => "AAC (mp4a)",
            "Opus" => "Opus",
            "ac-3" => "AC-3",
            "ec-3" => "E-AC-3",
            "fLaC" => "FLAC",
            "tx3g" => "Timed Text (tx3g)",
            "encv" => "Encrypted Video (encv)",
            "enca" => "Encrypted Audio (enca)",
            _ => fourCc
        };

        // EBML / Matroska (.webm, .mkv)

        public static VideoContainerMetadata InspectEbml(
            Stream stream,
            string sourceName,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("EBML inspection requires a readable, seekable stream.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            long fileLength = stream.Length;
            effectiveLimits.EnsureWithinSizeLimit(fileLength, sourceName);
            stream.Position = 0;

            var state = new EbmlParseState(sourceName, effectiveLimits);

            if (!TryReadEbmlElementHeader(stream, fileLength, out ulong firstId, out long firstSize, out bool firstUnknown)
                || firstId != 0x1A45DFA3)
            {
                throw new InvalidDataException($"Input '{sourceName}' does not start with a valid EBML header (0x1A45DFA3).");
            }

            state.ElementCount++;
            long ebmlEnd = firstUnknown ? fileLength : ClampEndOffset(stream.Position, firstSize, fileLength);
            ParseEbmlHeader(stream, ebmlEnd, depth: 1, state, cancellationToken);
            stream.Position = ebmlEnd;

            while (stream.Position < fileLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, fileLength, out ulong id, out long size, out bool unknownSize))
                {
                    break;
                }

                state.ElementCount++;
                effectiveLimits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({sourceName})");

                long elemEnd = unknownSize ? fileLength : ClampEndOffset(stream.Position, size, fileLength);
                if (id == 0x18538067) // Segment
                {
                    ParseEbmlSegment(stream, elemEnd, depth: 1, state, cancellationToken);
                    break;
                }

                if (elemEnd <= stream.Position)
                {
                    break;
                }

                stream.Position = elemEnd;
            }

            bool isWebm = string.Equals(state.DocType, "webm", StringComparison.OrdinalIgnoreCase)
                || sourceName.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);

            string formatId = isWebm ? ExternalVideoModule.WebmFormatId : ExternalVideoModule.MatroskaFormatId;
            string displayName = isWebm ? "WebM Video (EBML)" : "Matroska Video (MKV / EBML)";

            double durationSeconds = state.DurationRaw > 0d
                ? (state.DurationRaw * state.TimecodeScale) / 1_000_000_000.0
                : 0d;

            if (durationSeconds > 0d)
            {
                effectiveLimits.EnsureWithinDurationLimit(durationSeconds, sourceName);
            }

            var tracks = new List<VideoTrackDescriptor>(state.Tracks.Count);
            bool anyEncrypted = false;

            for (int i = 0; i < state.Tracks.Count; i++)
            {
                var trk = state.Tracks[i];
                double fps = trk.DefaultDurationNs > 0 ? 1_000_000_000.0 / trk.DefaultDurationNs : 0d;
                if (trk.IsEncrypted)
                {
                    anyEncrypted = true;
                }

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["trackNumber"] = trk.TrackNumber.ToString(CultureInfo.InvariantCulture),
                    ["trackType"] = trk.TrackType.ToString(CultureInfo.InvariantCulture)
                };
                if (!string.IsNullOrEmpty(trk.CodecId))
                {
                    meta["codecId"] = trk.CodecId;
                }

                tracks.Add(new VideoTrackDescriptor
                {
                    TrackId = $"track_{trk.TrackNumber}",
                    Kind = trk.TrackType switch
                    {
                        1 => VideoTrackKind.Video,
                        2 => VideoTrackKind.Audio,
                        17 => VideoTrackKind.Subtitle,
                        _ => VideoTrackKind.Unknown
                    },
                    Codec = string.IsNullOrEmpty(trk.CodecId) ? "Unknown" : trk.CodecId,
                    Name = !string.IsNullOrWhiteSpace(trk.Name) ? trk.Name : $"track_{trk.TrackNumber}",
                    ChannelNumber = (int)trk.TrackNumber,
                    Width = trk.PixelWidth,
                    Height = trk.PixelHeight,
                    FrameRate = Math.Round(fps, 6),
                    DurationSeconds = Math.Round(durationSeconds, 6),
                    SampleRate = double.IsFinite(trk.SamplingFrequency) && trk.SamplingFrequency >= 0d && trk.SamplingFrequency <= int.MaxValue
                        ? (int)Math.Round(trk.SamplingFrequency)
                        : 0,
                    Channels = trk.Channels,
                    Language = trk.Language,
                    IsEncrypted = trk.IsEncrypted,
                    ProtectionStatus = trk.IsEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                    Metadata = meta
                });
            }

            var containerMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["docType"] = string.IsNullOrEmpty(state.DocType) ? (isWebm ? "webm" : "matroska") : state.DocType,
                ["timecodeScaleNs"] = state.TimecodeScale.ToString(CultureInfo.InvariantCulture),
                ["trackCount"] = tracks.Count.ToString(CultureInfo.InvariantCulture),
                ["inspectedElements"] = state.ElementCount.ToString(CultureInfo.InvariantCulture)
            };
            if (!string.IsNullOrEmpty(state.MuxingApp))
            {
                containerMeta["muxingApp"] = state.MuxingApp;
            }

            if (!string.IsNullOrEmpty(state.WritingApp))
            {
                containerMeta["writingApp"] = state.WritingApp;
            }

            return new VideoContainerMetadata
            {
                FormatId = formatId,
                DisplayName = displayName,
                FilePath = sourceName,
                FileSizeBytes = fileLength,
                DurationSeconds = Math.Round(durationSeconds, 6),
                IsEncrypted = anyEncrypted,
                ProtectionStatus = anyEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None,
                Tracks = tracks,
                Metadata = containerMeta,
                Diagnostics = state.Diagnostics
            };
        }

        private static void ParseEbmlHeader(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML header ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);

                if (id == 0x4282) // DocType
                {
                    state.DocType = ReadEbmlString(stream, elemEnd - stream.Position);
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlSegment(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML Segment ({state.SourceName})");
            bool sawInfo = false;
            bool sawTracks = false;

            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown))
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");

                long elemStart = stream.Position;
                long elemEnd = unknown ? endOffset : ClampEndOffset(elemStart, size, endOffset);

                if (id == 0x1549A966) // Info
                {
                    sawInfo = true;
                    ParseEbmlInfo(stream, elemEnd, depth + 1, state, cancellationToken);
                }
                else if (id == 0x1654AE6B) // Tracks
                {
                    sawTracks = true;
                    ParseEbmlTracks(stream, elemEnd, depth + 1, state, cancellationToken);
                }
                else if (id == 0x1F43B675) // Cluster
                {
                    // Stop scanning clusters once we have Info and Tracks (or if unknown-size Cluster starts)
                    if ((sawInfo && sawTracks) || unknown)
                    {
                        break;
                    }
                }

                if (unknown || elemEnd < elemStart)
                {
                    break;
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlInfo(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML Info ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);
                long payloadLen = elemEnd - stream.Position;

                switch (id)
                {
                    case 0x2AD7B1: // TimecodeScale
                        ulong scale = ReadEbmlUInt(stream, payloadLen);
                        if (scale > 0) state.TimecodeScale = scale;
                        break;
                    case 0x4489: // Duration
                        state.DurationRaw = ReadEbmlFloat(stream, payloadLen);
                        break;
                    case 0x4D80: // MuxingApp
                        state.MuxingApp = ReadEbmlString(stream, payloadLen);
                        break;
                    case 0x5741: // WritingApp
                        state.WritingApp = ReadEbmlString(stream, payloadLen);
                        break;
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlTracks(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML Tracks ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);

                if (id == 0xAE) // TrackEntry
                {
                    var track = new EbmlTrackState();
                    ParseEbmlTrackEntry(stream, elemEnd, depth + 1, state, track, cancellationToken);
                    state.Tracks.Add(track);
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlTrackEntry(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            EbmlTrackState track,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML TrackEntry ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);
                long payloadLen = elemEnd - stream.Position;

                switch (id)
                {
                    case 0xD7: // TrackNumber
                        track.TrackNumber = ReadEbmlUInt(stream, payloadLen);
                        break;
                    case 0x83: // TrackType
                        track.TrackType = (int)ReadEbmlUInt(stream, payloadLen);
                        break;
                    case 0x86: // CodecID
                        track.CodecId = ReadEbmlString(stream, payloadLen);
                        break;
                    case 0x536E: // Name
                        track.Name = ReadEbmlString(stream, payloadLen);
                        break;
                    case 0x22B59C: // Language
                        track.Language = ReadEbmlString(stream, payloadLen);
                        break;
                    case 0x23E383: // DefaultDuration
                        track.DefaultDurationNs = ReadEbmlUInt(stream, payloadLen);
                        break;
                    case 0xE0: // Video
                        ParseEbmlVideoSettings(stream, elemEnd, depth + 1, state, track, cancellationToken);
                        break;
                    case 0xE1: // Audio
                        ParseEbmlAudioSettings(stream, elemEnd, depth + 1, state, track, cancellationToken);
                        break;
                    case 0x6D80: // ContentEncodings
                        ParseEbmlContentEncodings(stream, elemEnd, depth + 1, state, track, cancellationToken);
                        break;
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlVideoSettings(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            EbmlTrackState track,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML Video ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);
                long payloadLen = elemEnd - stream.Position;

                if (id == 0xB0) // PixelWidth
                {
                    track.PixelWidth = (int)ReadEbmlUInt(stream, payloadLen);
                }
                else if (id == 0xBA) // PixelHeight
                {
                    track.PixelHeight = (int)ReadEbmlUInt(stream, payloadLen);
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlAudioSettings(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            EbmlTrackState track,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML Audio ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);
                long payloadLen = elemEnd - stream.Position;

                if (id == 0xB5) // SamplingFrequency
                {
                    track.SamplingFrequency = ReadEbmlFloat(stream, payloadLen);
                }
                else if (id == 0x9F) // Channels
                {
                    track.Channels = (int)ReadEbmlUInt(stream, payloadLen);
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlContentEncodings(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            EbmlTrackState track,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML ContentEncodings ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);

                if (id == 0x6240) // ContentEncoding
                {
                    ParseEbmlContentEncoding(stream, elemEnd, depth + 1, state, track, cancellationToken);
                }

                stream.Position = elemEnd;
            }
        }

        private static void ParseEbmlContentEncoding(
            Stream stream,
            long endOffset,
            int depth,
            EbmlParseState state,
            EbmlTrackState track,
            CancellationToken cancellationToken)
        {
            state.Limits.EnsureWithinNestingLimit(depth, $"EBML ContentEncoding ({state.SourceName})");
            while (stream.Position < endOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadEbmlElementHeader(stream, endOffset, out ulong id, out long size, out bool unknown) || unknown)
                {
                    break;
                }

                state.ElementCount++;
                state.Limits.EnsureWithinEntryLimit(state.ElementCount, $"EBML elements ({state.SourceName})");
                long elemEnd = ClampEndOffset(stream.Position, size, endOffset);
                long payloadLen = elemEnd - stream.Position;

                if (id == 0x5033 && ReadEbmlUInt(stream, payloadLen) == 1) // ContentEncodingType == 1 (Encryption)
                {
                    track.IsEncrypted = true;
                    state.Diagnostics.Add(new ExternalDiagnostic(
                        "EBML_ENCRYPTED_TRACK",
                        ExternalDiagnosticSeverity.Warning,
                        $"EBML track {track.TrackNumber} declares ContentEncodingType=Encryption; encrypted content is not decrypted.",
                        $"track_{track.TrackNumber}"));
                }

                stream.Position = elemEnd;
            }
        }

        private static bool TryReadEbmlElementHeader(
            Stream stream,
            long limitEnd,
            out ulong elementId,
            out long dataSize,
            out bool unknownSize)
        {
            elementId = 0;
            dataSize = 0;
            unknownSize = false;

            if (!TryReadVint(stream, limitEnd, keepMarkerBit: true, maxBytes: 4, out elementId, out _))
            {
                return false;
            }

            if (!TryReadVint(stream, limitEnd, keepMarkerBit: false, maxBytes: 8, out ulong rawSize, out bool allOnes))
            {
                return false;
            }

            unknownSize = allOnes;
            if (!unknownSize)
            {
                if (rawSize > long.MaxValue)
                {
                    return false;
                }

                dataSize = (long)rawSize;
            }

            return true;
        }

        private static bool TryReadVint(
            Stream stream,
            long limitEnd,
            bool keepMarkerBit,
            int maxBytes,
            out ulong value,
            out bool allDataBitsSet)
        {
            value = 0;
            allDataBitsSet = false;
            if (stream.Position >= limitEnd)
            {
                return false;
            }

            int first = stream.ReadByte();
            if (first <= 0)
            {
                return false;
            }

            int length = 1;
            int mask = 0x80;
            while (length <= maxBytes && (first & mask) == 0)
            {
                mask >>= 1;
                length++;
            }

            if (length > maxBytes || stream.Position + (length - 1) > limitEnd)
            {
                return false;
            }

            ulong dataMask = (ulong)(mask - 1);
            ulong acc = keepMarkerBit ? (byte)first : ((byte)first & dataMask);
            ulong allOnesMask = dataMask;

            for (int i = 1; i < length; i++)
            {
                int b = stream.ReadByte();
                if (b < 0)
                {
                    return false;
                }

                acc = (acc << 8) | (byte)b;
                allOnesMask = (allOnesMask << 8) | 0xFFul;
            }

            value = acc;
            allDataBitsSet = !keepMarkerBit && acc == allOnesMask;
            return true;
        }

        private static ulong ReadEbmlUInt(Stream stream, long length)
        {
            if (length <= 0 || length > 8)
            {
                return 0;
            }

            byte[] buf = new byte[length];
            if (ReadExact(stream, buf, 0, (int)length) < length)
            {
                return 0;
            }

            ulong value = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                value = (value << 8) | buf[i];
            }

            return value;
        }

        private static double ReadEbmlFloat(Stream stream, long length)
        {
            if (length == 4)
            {
                byte[] buf = new byte[4];
                if (ReadExact(stream, buf, 0, 4) == 4)
                {
                    return BinaryPrimitives.ReadSingleBigEndian(buf);
                }
            }
            else if (length == 8)
            {
                byte[] buf = new byte[8];
                if (ReadExact(stream, buf, 0, 8) == 8)
                {
                    return BinaryPrimitives.ReadDoubleBigEndian(buf);
                }
            }

            return 0d;
        }

        private static string ReadEbmlString(Stream stream, long length)
        {
            if (length <= 0)
            {
                return string.Empty;
            }

            int toRead = (int)Math.Min(length, 4096);
            byte[] buf = new byte[toRead];
            int got = ReadExact(stream, buf, 0, toRead);
            int nullIdx = Array.IndexOf(buf, (byte)0, 0, got);
            int actual = nullIdx >= 0 ? nullIdx : got;
            return actual > 0 ? Encoding.UTF8.GetString(buf, 0, actual) : string.Empty;
        }

        // Ogg Video (.ogv)

        public static VideoContainerMetadata InspectOgg(
            Stream stream,
            string sourceName,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Ogg inspection requires a readable, seekable stream.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            long fileLength = stream.Length;
            effectiveLimits.EnsureWithinSizeLimit(fileLength, sourceName);
            stream.Position = 0;

            var tracksBySerial = new Dictionary<uint, OggTrackState>();
            var trackOrder = new List<uint>();
            var diagnostics = new List<ExternalDiagnostic>();
            byte[] pageHeader = new byte[27];
            byte[] laceBuf = new byte[255];
            int pageCount = 0;
            bool sawOgg = false;

            // Read BOS pages at the beginning of the stream
            while (stream.Position + 27 <= fileLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadExact(stream, pageHeader, 0, 27) < 27)
                {
                    break;
                }

                if (!IsOgg(pageHeader))
                {
                    if (!sawOgg)
                    {
                        throw new InvalidDataException($"Input '{sourceName}' does not start with a valid 'OggS' page.");
                    }

                    break;
                }

                sawOgg = true;
                pageCount++;
                effectiveLimits.EnsureWithinEntryLimit(pageCount, $"Ogg pages ({sourceName})");

                byte headerType = pageHeader[5];
                long granule = BinaryPrimitives.ReadInt64LittleEndian(pageHeader.AsSpan(6, 8));
                uint serial = BinaryPrimitives.ReadUInt32LittleEndian(pageHeader.AsSpan(14, 4));
                byte segmentCount = pageHeader[26];

                if (segmentCount > 0 && ReadExact(stream, laceBuf, 0, segmentCount) < segmentCount)
                {
                    break;
                }

                int payloadSize = 0;
                for (int i = 0; i < segmentCount; i++)
                {
                    payloadSize += laceBuf[i];
                }

                bool isBos = (headerType & 0x02) != 0;
                if (!isBos)
                {
                    // All BOS pages precede non-BOS pages in valid Ogg bitstreams
                    break;
                }

                int readPayload = (int)Math.Min(payloadSize, 256);
                byte[] payload = new byte[readPayload];
                if (readPayload > 0)
                {
                    ReadExact(stream, payload, 0, readPayload);
                }

                if (payloadSize > readPayload)
                {
                    stream.Seek(payloadSize - readPayload, SeekOrigin.Current);
                }

                var track = ParseOggBosPacket(serial, payload);
                if (granule > 0)
                {
                    track.LastGranule = granule;
                }

                if (!tracksBySerial.ContainsKey(serial))
                {
                    trackOrder.Add(serial);
                }

                tracksBySerial[serial] = track;
            }

            if (!sawOgg)
            {
                throw new InvalidDataException($"Input '{sourceName}' does not contain valid OggS pages.");
            }

            // Estimate duration from last-page granule positions near the tail of the stream
            ScanOggTailGranules(stream, fileLength, tracksBySerial, effectiveLimits, sourceName, cancellationToken);

            var tracks = new List<VideoTrackDescriptor>(trackOrder.Count);
            double maxDuration = 0d;

            for (int i = 0; i < trackOrder.Count; i++)
            {
                var trk = tracksBySerial[trackOrder[i]];
                double duration = trk.ComputeDurationSeconds();
                if (duration > 0d)
                {
                    effectiveLimits.EnsureWithinDurationLimit(duration, $"Ogg stream 0x{trk.Serial:X8}");
                    if (duration > maxDuration)
                    {
                        maxDuration = duration;
                    }
                }

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["bitstreamSerial"] = $"0x{trk.Serial:X8}"
                };
                if (trk.LastGranule > 0)
                {
                    meta["lastGranulePosition"] = trk.LastGranule.ToString(CultureInfo.InvariantCulture);
                }

                if (trk.Kind == VideoTrackKind.Video && trk.KeyframeGranuleShift > 0)
                {
                    meta["keyframeGranuleShift"] = trk.KeyframeGranuleShift.ToString(CultureInfo.InvariantCulture);
                }

                tracks.Add(new VideoTrackDescriptor
                {
                    TrackId = $"ogg_{trk.Serial:X8}",
                    Kind = trk.Kind,
                    Codec = trk.Codec,
                    Name = $"{trk.Codec}_{i}",
                    ChannelNumber = i,
                    Width = trk.Width,
                    Height = trk.Height,
                    FrameRate = Math.Round(trk.FrameRate, 6),
                    DurationSeconds = Math.Round(duration, 6),
                    SampleRate = trk.SampleRate,
                    Channels = trk.Channels,
                    BitRate = trk.BitRate,
                    Metadata = meta
                });
            }

            var containerMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["bosPages"] = trackOrder.Count.ToString(CultureInfo.InvariantCulture),
                ["trackCount"] = tracks.Count.ToString(CultureInfo.InvariantCulture)
            };

            return new VideoContainerMetadata
            {
                FormatId = ExternalVideoModule.OggVideoFormatId,
                DisplayName = "Ogg Video (OGV / Theora)",
                FilePath = sourceName,
                FileSizeBytes = fileLength,
                DurationSeconds = Math.Round(maxDuration, 6),
                IsEncrypted = false,
                ProtectionStatus = ExternalProtectionStatus.None,
                Tracks = tracks,
                Metadata = containerMeta,
                Diagnostics = diagnostics
            };
        }

        private static OggTrackState ParseOggBosPacket(uint serial, ReadOnlySpan<byte> packet)
        {
            var track = new OggTrackState { Serial = serial, Codec = "Unknown" };

            // Theora BOS: 0x80 "theora" (42 bytes)
            if (packet.Length >= 42
                && packet[0] == 0x80
                && packet[1] == (byte)'t'
                && packet[2] == (byte)'h'
                && packet[3] == (byte)'e'
                && packet[4] == (byte)'o'
                && packet[5] == (byte)'r'
                && packet[6] == (byte)'a')
            {
                track.Kind = VideoTrackKind.Video;
                track.Codec = "Theora";

                int picW = (packet[14] << 16) | (packet[15] << 8) | packet[16];
                int picH = (packet[17] << 16) | (packet[18] << 8) | packet[19];
                int codedW = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(10, 2)) * 16;
                int codedH = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12, 2)) * 16;
                track.Width = picW > 0 ? picW : codedW;
                track.Height = picH > 0 ? picH : codedH;

                uint frn = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(22, 4));
                uint frd = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(26, 4));
                if (frn > 0 && frd > 0)
                {
                    track.FrameRate = (double)frn / frd;
                }

                track.KeyframeGranuleShift = ((packet[40] & 0x03) << 3) | ((packet[41] & 0xE0) >> 5);
                return track;
            }

            // Vorbis BOS: 0x01 "vorbis" (30 bytes)
            if (packet.Length >= 30
                && packet[0] == 0x01
                && packet[1] == (byte)'v'
                && packet[2] == (byte)'o'
                && packet[3] == (byte)'r'
                && packet[4] == (byte)'b'
                && packet[5] == (byte)'i'
                && packet[6] == (byte)'s')
            {
                track.Kind = VideoTrackKind.Audio;
                track.Codec = "Vorbis";
                track.Channels = packet[11];
                track.SampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4));
                int nomBitrate = BinaryPrimitives.ReadInt32LittleEndian(packet.Slice(20, 4));
                if (nomBitrate > 0)
                {
                    track.BitRate = nomBitrate;
                }

                return track;
            }

            // Opus BOS: "OpusHead" (19 bytes)
            if (packet.Length >= 19
                && packet[0] == (byte)'O'
                && packet[1] == (byte)'p'
                && packet[2] == (byte)'u'
                && packet[3] == (byte)'s'
                && packet[4] == (byte)'H'
                && packet[5] == (byte)'e'
                && packet[6] == (byte)'a'
                && packet[7] == (byte)'d')
            {
                track.Kind = VideoTrackKind.Audio;
                track.Codec = "Opus";
                track.Channels = packet[9];
                track.OpusPreSkip = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10, 2));
                uint inputRate = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4));
                track.SampleRate = inputRate > 0 ? (int)inputRate : 48000;
                return track;
            }

            return track;
        }

        private static void ScanOggTailGranules(
            Stream stream,
            long fileLength,
            Dictionary<uint, OggTrackState> tracksBySerial,
            ExternalResourceLimits limits,
            string sourceName,
            CancellationToken cancellationToken)
        {
            if (tracksBySerial.Count == 0 || fileLength < 27)
            {
                return;
            }

            long scanStart = Math.Max(0, fileLength - OggTailScanBytes);
            int tailLen = (int)(fileLength - scanStart);
            byte[] tail = new byte[tailLen];
            stream.Position = scanStart;
            int got = ReadExact(stream, tail, 0, tailLen);
            if (got < 27)
            {
                return;
            }

            int scannedPages = 0;
            for (int i = 0; i <= got - 27; i++)
            {
                if (tail[i] != (byte)'O'
                    || tail[i + 1] != (byte)'g'
                    || tail[i + 2] != (byte)'g'
                    || tail[i + 3] != (byte)'S'
                    || tail[i + 4] != 0)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                scannedPages++;
                limits.EnsureWithinEntryLimit(scannedPages, $"Ogg tail pages ({sourceName})");

                long granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6, 8));
                uint serial = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 14, 4));

                if (granule >= 0 && tracksBySerial.TryGetValue(serial, out var track))
                {
                    if (granule > track.LastGranule)
                    {
                        track.LastGranule = granule;
                    }
                }
            }
        }

        private static long ClampEndOffset(long start, long size, long endOffset)
        {
            if (size <= 0 || start >= endOffset)
            {
                return Math.Min(start, endOffset);
            }

            long remaining = endOffset - start;
            return size > remaining ? endOffset : start + size;
        }

        private static int ReadExact(Stream stream, byte[] buffer, int offset, int count)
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

        private sealed class IsoParseState
        {
            public IsoParseState(string sourceName, ExternalResourceLimits limits)
            {
                SourceName = sourceName;
                Limits = limits;
            }

            public string SourceName { get; }
            public ExternalResourceLimits Limits { get; }
            public bool SawFtyp { get; set; }
            public bool SawMoov { get; set; }
            public string MajorBrand { get; set; } = string.Empty;
            public List<string> CompatibleBrands { get; } = new();
            public uint MovieTimescale { get; set; }
            public ulong MovieDuration { get; set; }
            public int BoxCount { get; set; }
            public List<IsoTrackState> Tracks { get; } = new();
            public List<ExternalDiagnostic> Diagnostics { get; } = new();
        }

        private sealed class IsoTrackState
        {
            public uint TrackId { get; set; }
            public ulong TrackDuration { get; set; }
            public int TrackWidth { get; set; }
            public int TrackHeight { get; set; }
            public uint MediaTimescale { get; set; }
            public ulong MediaDuration { get; set; }
            public string? Language { get; set; }
            public string HandlerType { get; set; } = string.Empty;
            public string HandlerName { get; set; } = string.Empty;
            public VideoTrackKind Kind { get; set; } = VideoTrackKind.Unknown;
            public string RawCodecFourCC { get; set; } = string.Empty;
            public string CodecName { get; set; } = string.Empty;
            public int SampleWidth { get; set; }
            public int SampleHeight { get; set; }
            public int Channels { get; set; }
            public int SampleRate { get; set; }
            public long SampleCount { get; set; }
            public bool IsEncrypted { get; set; }
        }

        private sealed class EbmlParseState
        {
            public EbmlParseState(string sourceName, ExternalResourceLimits limits)
            {
                SourceName = sourceName;
                Limits = limits;
            }

            public string SourceName { get; }
            public ExternalResourceLimits Limits { get; }
            public string DocType { get; set; } = string.Empty;
            public ulong TimecodeScale { get; set; } = 1_000_000;
            public double DurationRaw { get; set; }
            public string MuxingApp { get; set; } = string.Empty;
            public string WritingApp { get; set; } = string.Empty;
            public int ElementCount { get; set; }
            public List<EbmlTrackState> Tracks { get; } = new();
            public List<ExternalDiagnostic> Diagnostics { get; } = new();
        }

        private sealed class EbmlTrackState
        {
            public ulong TrackNumber { get; set; }
            public int TrackType { get; set; }
            public string CodecId { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string? Language { get; set; }
            public ulong DefaultDurationNs { get; set; }
            public int PixelWidth { get; set; }
            public int PixelHeight { get; set; }
            public double SamplingFrequency { get; set; }
            public int Channels { get; set; }
            public bool IsEncrypted { get; set; }
        }

        private sealed class OggTrackState
        {
            public uint Serial { get; init; }
            public VideoTrackKind Kind { get; set; } = VideoTrackKind.Unknown;
            public string Codec { get; set; } = string.Empty;
            public int Width { get; set; }
            public int Height { get; set; }
            public double FrameRate { get; set; }
            public int SampleRate { get; set; }
            public int Channels { get; set; }
            public long BitRate { get; set; }
            public int KeyframeGranuleShift { get; set; }
            public ushort OpusPreSkip { get; set; }
            public long LastGranule { get; set; }

            public double ComputeDurationSeconds()
            {
                if (LastGranule <= 0)
                {
                    return 0d;
                }

                if (string.Equals(Codec, "Vorbis", StringComparison.OrdinalIgnoreCase) && SampleRate > 0)
                {
                    return (double)LastGranule / SampleRate;
                }

                if (string.Equals(Codec, "Opus", StringComparison.OrdinalIgnoreCase))
                {
                    long samples = Math.Max(0L, LastGranule - OpusPreSkip);
                    return samples / 48000.0;
                }

                if (string.Equals(Codec, "Theora", StringComparison.OrdinalIgnoreCase) && FrameRate > 0d)
                {
                    int shift = Math.Clamp(KeyframeGranuleShift, 0, 31);
                    long mask = shift > 0 ? (1L << shift) - 1L : 0L;
                    long keyFrame = LastGranule >> shift;
                    long interFrame = LastGranule & mask;
                    long frameIndex = keyFrame + interFrame;
                    return frameIndex / FrameRate;
                }

                return 0d;
            }
        }
    }
}
