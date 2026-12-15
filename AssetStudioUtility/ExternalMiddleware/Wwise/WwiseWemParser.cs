#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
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
        Xma2 = 0x0166,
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
        public bool IsEncrypted { get; init; }
        public bool IsDecodable { get; init; }
        public int DataOffset { get; init; }
        public int DataLength { get; init; }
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

    public static class WwiseWemParser
    {
        private static readonly int[] ImaStepTable = new int[89]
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

        private static readonly int[] ImaIndexTable = new int[16]
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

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

        private static bool LooksLikeAsciiFourCc(ReadOnlySpan<byte> tag)
        {
            if (tag.Length < 4) return false;
            for (int i = 0; i < 4; i++)
            {
                if (tag[i] < 0x20 || tag[i] > 0x7E) return false;
            }
            return true;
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

            bool littleEndian = data[3] == (byte)'F';
            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            uint avgBytesPerSec = 0;
            ushort blockAlign = 0;
            int bitsPerSample = 0;
            bool hasFmt = false;

            int dataOffset = 0;
            int dataLength = 0;
            bool hasData = false;

            bool hasLoop = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            bool hasVorb = false;
            bool hasJunk = false;
            bool hasAkd = false;
            uint vorbSampleCount = 0;

            var chunkIds = new List<string>();
            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                string fourCc = Encoding.ASCII.GetString(data.Slice(pos, 4));
                uint chunkSize = ReadU32(data.Slice(pos + 4, 4), littleEndian);
                int payloadStart = pos + 8;
                if (chunkSize > (uint)(data.Length - payloadStart))
                {
                    break;
                }

                int payloadLen = (int)chunkSize;
                chunkIds.Add(fourCc);
                var payload = data.Slice(payloadStart, payloadLen);

                if (fourCc == "fmt " && payloadLen >= 16)
                {
                    formatTag = ReadU16(payload.Slice(0, 2), littleEndian);
                    channels = ReadU16(payload.Slice(2, 2), littleEndian);
                    sampleRate = ReadI32(payload.Slice(4, 4), littleEndian);
                    avgBytesPerSec = ReadU32(payload.Slice(8, 4), littleEndian);
                    blockAlign = ReadU16(payload.Slice(12, 2), littleEndian);
                    bitsPerSample = ReadU16(payload.Slice(14, 2), littleEndian);
                    hasFmt = true;

                    // Wwise Vorbis fmt chunk >= 0x30 bytes embeds sample count at offset 0x18 (24)
                    if (formatTag == (ushort)WwiseWemCodec.Vorbis && payloadLen >= 28 && vorbSampleCount == 0)
                    {
                        vorbSampleCount = ReadU32(payload.Slice(24, 4), littleEndian);
                    }
                }
                else if (fourCc == "data")
                {
                    dataOffset = payloadStart;
                    dataLength = payloadLen;
                    hasData = true;
                }
                else if (fourCc == "smpl" && payloadLen >= 36)
                {
                    uint numLoops = ReadU32(payload.Slice(28, 4), littleEndian);
                    if (numLoops > 0 && payloadLen >= 60)
                    {
                        hasLoop = true;
                        loopStart = ReadU32(payload.Slice(44, 4), littleEndian);
                        loopEnd = ReadU32(payload.Slice(48, 4), littleEndian);
                    }
                }
                else if (fourCc == "vorb")
                {
                    hasVorb = true;
                    if (payloadLen >= 4)
                    {
                        vorbSampleCount = ReadU32(payload.Slice(0, 4), littleEndian);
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

                long nextPos = (long)payloadStart + payloadLen;
                if ((payloadLen & 1) == 1 && nextPos < data.Length)
                {
                    bool unpaddedLooksLikeTag = nextPos + 8 <= data.Length && LooksLikeAsciiFourCc(data.Slice((int)nextPos, 4));
                    bool paddedLooksLikeTag = nextPos + 9 <= data.Length && data[(int)nextPos] == 0 && LooksLikeAsciiFourCc(data.Slice((int)nextPos + 1, 4));
                    if (!unpaddedLooksLikeTag && paddedLooksLikeTag)
                    {
                        nextPos++;
                    }
                }

                if (nextPos > data.Length || nextPos <= pos)
                {
                    break;
                }
                pos = (int)nextPos;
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

            limits.EnsureWithinDurationLimit(duration, "Wwise WEM");

            bool isDecodable;
            string? diagnostic = null;
            if (!hasData)
            {
                isDecodable = false;
                diagnostic = "WEM container does not contain a 'data' chunk.";
            }
            else if (codec == WwiseWemCodec.Vorbis)
            {
                var vorbisInspect = WwiseVorbisDecoder.Inspect(data);
                isDecodable = vorbisInspect.IsDecodable;
                if (!isDecodable)
                {
                    diagnostic = vorbisInspect.Diagnostic
                        ?? "WWISE_VORBIS stream cannot be decoded by the managed Wwise Vorbis reconstructor.";
                }
            }
            else
            {
                isDecodable = IsDecodableCodec(codec, bitsPerSample, blockAlign, channels);
                if (!isDecodable)
                {
                    diagnostic = $"WEM codec '{FormatCodecName(codec, formatTag)}' (0x{formatTag:X4}) is inspected for metadata only and is not decoded by the managed PCM/ADPCM/Vorbis decoder.";
                }
            }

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
                IsEncrypted = false,
                IsDecodable = isDecodable,
                DataOffset = dataOffset,
                DataLength = dataLength,
                ChunkIds = chunkIds,
                Diagnostic = diagnostic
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

                // 4-byte preamble per channel (predictor is sample 0)
                for (int ch = 0; ch < channels; ch++)
                {
                    predictors[ch] = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(pos, 2));
                    stepIndices[ch] = Math.Clamp((int)payload[pos + 2], 0, 88);
                    pos += 4;
                    output[outPos++] = (short)predictors[ch];
                }

                // Interleaved 4-byte (8-nibble) chunks per channel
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
            // Wwise sometimes tags its 36-byte-per-channel IMA ADPCM blocks with format tag 0x0002.
            if (channels > 0 && blockAlign == channels * 36)
            {
                return DecodeWwiseImaAdpcm(payload, channels, blockAlign);
            }

            return DecodeStandardImaAdpcm(payload, channels, blockAlign);
        }

        private static short DecodeImaNibble(int nibble, ref int predictor, ref int stepIndex)
        {
            int step = ImaStepTable[stepIndex];
            int diff = step >> 3;
            if ((nibble & 1) != 0) diff += step >> 2;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 4) != 0) diff += step;
            if ((nibble & 8) != 0) predictor -= diff;
            else predictor += diff;

            predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
            stepIndex = Math.Clamp(stepIndex + ImaIndexTable[nibble & 0x0F], 0, 88);
            return (short)predictor;
        }

        public static byte[] BuildPcm16Wav(short[] pcmSamples, int sampleRate, int channels)
        {
            int dataBytes = checked(pcmSamples.Length * 2);
            var wav = new byte[44 + dataBytes];
            var span = wav.AsSpan();

            // RIFF header
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(36 + dataBytes));
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';

            // fmt chunk
            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1); // PCM
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

            // data chunk
            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)dataBytes);

            int offset = 44;
            for (int i = 0; i < pcmSamples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset, 2), pcmSamples[i]);
                offset += 2;
            }

            return wav;
        }

        private static long EstimateSampleCount(
            WwiseWemCodec codec,
            int channels,
            int bitsPerSample,
            ushort blockAlign,
            int dataLength,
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
                int blocks = dataLength / blockAlign;
                int samplesPerBlock = 1 + ((blockAlign - 4 * channels) * 2) / channels;
                return (long)blocks * samplesPerBlock;
            }

            if ((codec == WwiseWemCodec.WwiseImaAdpcm || codec == WwiseWemCodec.MsAdpcm) && blockAlign >= channels * 8)
            {
                int blocks = dataLength / blockAlign;
                int perChBlock = blockAlign / channels;
                int samplesPerBlock = (perChBlock - 4) * 2;
                return (long)blocks * samplesPerBlock;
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
                WwiseWemCodec.WwiseImaAdpcm => "WWISE_IMA_ADPCM",
                WwiseWemCodec.Vorbis => "WWISE_VORBIS",
                WwiseWemCodec.OpusNx => "WWISE_OPUS_NX",
                WwiseWemCodec.Opus => "WWISE_OPUS",
                WwiseWemCodec.Xma2 => "XMA2",
                WwiseWemCodec.Aac => "AAC",
                WwiseWemCodec.DspAdpcm => "GCADPCM",
                WwiseWemCodec.Atrac9 => "ATRAC9",
                WwiseWemCodec.Hevag => "HEVAG",
                WwiseWemCodec.Extensible => "WAVE_EXTENSIBLE",
                _ => $"Unknown(0x{formatTag:X4})"
            };
        }
    }
}
