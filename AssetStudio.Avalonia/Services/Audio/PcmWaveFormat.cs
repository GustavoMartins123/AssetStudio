using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Multimedia;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Normalized uncompressed PCM audio stream format supported by all native output backends
    /// (8-bit unsigned PCM or 16-bit signed little-endian PCM, 1 or 2 channels).
    /// </summary>
    public readonly record struct PcmWaveFormat(int SampleRate, int Channels, int BitsPerSample)
    {
        public int BytesPerSample => BitsPerSample / 8;

        public int BlockAlign => Channels * BytesPerSample;

        public int ByteRate => SampleRate * BlockAlign;

        public bool IsValid =>
            SampleRate > 0
            && Channels is >= 1 and <= 2
            && BitsPerSample is 8 or 16;

        public long AlignByteOffset(long byteOffset, long dataLength)
        {
            if (dataLength <= 0)
            {
                return 0;
            }

            var clamped = Math.Clamp(byteOffset, 0, dataLength);
            var blockAlign = BlockAlign;
            if (blockAlign <= 1)
            {
                return clamped;
            }

            return clamped / blockAlign * blockAlign;
        }

        public int AlignByteCount(int byteCount)
        {
            if (byteCount <= 0)
            {
                return 0;
            }

            var blockAlign = BlockAlign;
            if (blockAlign <= 1)
            {
                return byteCount;
            }

            return byteCount / blockAlign * blockAlign;
        }

        public long BytesToMilliseconds(long byteOffset)
        {
            var byteRate = ByteRate;
            if (byteRate <= 0 || byteOffset <= 0)
            {
                return 0;
            }

            return (long)(byteOffset * 1000.0 / byteRate);
        }

        public long MillisecondsToAlignedByteOffset(long positionMs, long dataLength)
        {
            if (positionMs <= 0 || ByteRate <= 0 || dataLength <= 0)
            {
                return 0;
            }

            var rawBytes = (long)(positionMs * (double)ByteRate / 1000.0);
            return AlignByteOffset(rawBytes, dataLength);
        }

        internal int ComputeChunkBytes(int targetMs = 20)
        {
            var blockAlign = Math.Max(1, BlockAlign);
            long rawBytes = (long)Math.Max(1, SampleRate) * blockAlign * Math.Max(1, targetMs) / 1000L;
            long aligned = Math.Max(blockAlign, rawBytes / blockAlign * blockAlign);
            long maxAligned = (long)int.MaxValue / blockAlign * blockAlign;
            return (int)Math.Min(aligned, Math.Max(blockAlign, maxAligned));
        }

        internal static long FramesToMilliseconds(long frames, int sampleRate)
        {
            if (sampleRate <= 0 || frames <= 0)
            {
                return 0;
            }

            return (long)(frames * 1000.0 / sampleRate);
        }

        internal static long MillisecondsToFrameIndex(long positionMs, int sampleRate, long totalFrames)
        {
            if (sampleRate <= 0 || positionMs <= 0 || totalFrames <= 0)
            {
                return 0;
            }

            return Math.Clamp((long)(positionMs * (double)sampleRate / 1000.0), 0, totalFrames);
        }
    }

    /// <summary>
    /// Decoded, backend-ready PCM wave buffer and its normalized format metadata.
    /// </summary>
    public sealed record PcmWaveData(PcmWaveFormat Format, byte[] PcmBytes)
    {
        public long DurationMs => Format.ByteRate > 0
            ? (long)(PcmBytes.Length * 1000.0 / Format.ByteRate)
            : 0;
    }

    /// <summary>
    /// Pure managed RIFF/WAVE PCM reader supporting 8-bit/16-bit PCM directly and normalizing
    /// 24-bit/32-bit integer PCM, 32-bit IEEE float PCM, WAVE_FORMAT_EXTENSIBLE, and >2 channels to 16-bit PCM.
    /// </summary>
    public static class PcmWaveReader
    {
        private const ushort FormatTagPcm = 1;
        private const ushort FormatTagIeeeFloat = 3;
        private const ushort FormatTagExtensible = 0xFFFE;

        private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

        private struct ParsedHeader
        {
            public ushort AudioFormat;
            public int Channels;
            public int SampleRate;
            public int BitsPerSample;
            public long DataOffset;
            public int DataSize;
        }

        public static bool IsSupportedWave(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                using var stream = File.OpenRead(path);
                return TryParseHeader(stream, out var header) && IsSupportedHeader(header);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryOpenStream(
            Stream stream,
            bool leaveOpen,
            out IAudioPcmStream? pcmStream,
            out string? error)
        {
            pcmStream = null;
            if (WavPcmStream.TryOpen(stream, leaveOpen, out var wavStream, out error, downmixToStereo: true) && wavStream != null)
            {
                pcmStream = wavStream;
                return true;
            }

            return false;
        }

        public static bool TryOpenFile(
            string path,
            out IAudioPcmStream? pcmStream,
            out string? error)
        {
            pcmStream = null;
            if (WavPcmStream.TryOpenFile(path, out var wavStream, out error, downmixToStereo: true) && wavStream != null)
            {
                pcmStream = wavStream;
                return true;
            }

            return false;
        }

        public static bool TryRead(string path, out PcmWaveData? waveData)
        {
            waveData = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                using var stream = File.OpenRead(path);
                return TryRead(stream, out waveData);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryRead(ReadOnlySpan<byte> data, out PcmWaveData? waveData)
        {
            waveData = null;
            if (data.Length < 44)
            {
                return false;
            }

            using var stream = new MemoryStream(data.ToArray(), writable: false);
            return TryRead(stream, out waveData);
        }

        public static bool TryRead(Stream stream, out PcmWaveData? waveData)
        {
            waveData = null;
            if (stream == null || !stream.CanRead || !stream.CanSeek)
            {
                return false;
            }

            if (!TryParseHeader(stream, out var header) || !IsSupportedHeader(header))
            {
                return false;
            }

            var rawBytes = new byte[header.DataSize];
            stream.Position = header.DataOffset;
            var totalRead = 0;
            while (totalRead < rawBytes.Length)
            {
                var read = stream.Read(rawBytes, totalRead, rawBytes.Length - totalRead);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead <= 0)
            {
                return false;
            }

            if (totalRead != rawBytes.Length)
            {
                Array.Resize(ref rawBytes, totalRead);
            }

            return TryNormalizePcm(header, rawBytes, out waveData);
        }

        private static bool IsSupportedHeader(ParsedHeader header)
        {
            if (header.SampleRate <= 0 || header.Channels <= 0 || header.DataSize <= 0)
            {
                return false;
            }

            return header.AudioFormat switch
            {
                FormatTagPcm => header.BitsPerSample is 8 or 16 or 24 or 32,
                FormatTagIeeeFloat => header.BitsPerSample == 32,
                _ => false
            };
        }

        private static bool TryNormalizePcm(ParsedHeader header, byte[] rawBytes, out PcmWaveData? waveData)
        {
            waveData = null;
            var sourceBytesPerSample = header.BitsPerSample / 8;
            var sourceBlockAlign = header.Channels * sourceBytesPerSample;
            if (sourceBlockAlign <= 0)
            {
                return false;
            }

            var alignedLength = rawBytes.Length / sourceBlockAlign * sourceBlockAlign;
            if (alignedLength <= 0)
            {
                return false;
            }

            // Fast zero-copy path for standard 8-bit/16-bit mono/stereo PCM.
            if (header.AudioFormat == FormatTagPcm
                && header.Channels is >= 1 and <= 2
                && header.BitsPerSample is 8 or 16)
            {
                if (alignedLength != rawBytes.Length)
                {
                    Array.Resize(ref rawBytes, alignedLength);
                }

                var format = new PcmWaveFormat(header.SampleRate, header.Channels, header.BitsPerSample);
                waveData = new PcmWaveData(format, rawBytes);
                return true;
            }

            // Normalize higher bit depths, IEEE float, or >2 channels into 16-bit PCM (mono or stereo).
            var frameCount = alignedLength / sourceBlockAlign;
            var targetChannels = header.Channels == 1 ? 1 : 2;
            var normalizedBytes = new byte[frameCount * targetChannels * 2];
            var src = rawBytes.AsSpan(0, alignedLength);
            var dst = normalizedBytes.AsSpan();

            for (var frame = 0; frame < frameCount; frame++)
            {
                var frameBase = frame * sourceBlockAlign;
                if (targetChannels == 1)
                {
                    var sample = ReadNormalizedSampleAsS16(src, frameBase, header.AudioFormat, header.BitsPerSample);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(frame * 2, 2), sample);
                }
                else if (header.Channels == 2)
                {
                    var left = ReadNormalizedSampleAsS16(src, frameBase, header.AudioFormat, header.BitsPerSample);
                    var right = ReadNormalizedSampleAsS16(src, frameBase + sourceBytesPerSample, header.AudioFormat, header.BitsPerSample);
                    var dstOffset = frame * 4;
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOffset, 2), left);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOffset + 2, 2), right);
                }
                else
                {
                    // Fold multi-channel streams cleanly into stereo.
                    double leftSum = 0;
                    double rightSum = 0;
                    var leftCount = 0;
                    var rightCount = 0;
                    for (var ch = 0; ch < header.Channels; ch++)
                    {
                        var sample = ReadNormalizedSampleAsS16(src, frameBase + ch * sourceBytesPerSample, header.AudioFormat, header.BitsPerSample);
                        if ((ch & 1) == 0)
                        {
                            leftSum += sample;
                            leftCount++;
                        }
                        else
                        {
                            rightSum += sample;
                            rightCount++;
                        }
                    }

                    var left = (short)Math.Clamp(Math.Round(leftSum / Math.Max(1, leftCount)), short.MinValue, short.MaxValue);
                    var right = (short)Math.Clamp(Math.Round(rightSum / Math.Max(1, rightCount)), short.MinValue, short.MaxValue);
                    var dstOffset = frame * 4;
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOffset, 2), left);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOffset + 2, 2), right);
                }
            }

            var targetFormat = new PcmWaveFormat(header.SampleRate, targetChannels, 16);
            waveData = new PcmWaveData(targetFormat, normalizedBytes);
            return normalizedBytes.Length > 0;
        }

        private static short ReadNormalizedSampleAsS16(ReadOnlySpan<byte> src, int offset, ushort audioFormat, int bitsPerSample)
        {
            if (audioFormat == FormatTagIeeeFloat && bitsPerSample == 32)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(offset, 4));
                return PcmSampleConverter.FloatToS16(value);
            }

            return bitsPerSample switch
            {
                8 => (short)((src[offset] - 128) << 8),
                16 => BinaryPrimitives.ReadInt16LittleEndian(src.Slice(offset, 2)),
                24 => (short)((src[offset + 1]) | ((sbyte)src[offset + 2] << 8)),
                32 => (short)(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, 4)) >> 16),
                _ => 0
            };
        }

        private static bool TryParseHeader(Stream stream, out ParsedHeader header)
        {
            header = default;
            if (stream.Length < 44)
            {
                return false;
            }

            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF")
            {
                return false;
            }

            reader.ReadUInt32(); // RIFF chunk size
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
            {
                return false;
            }

            var hasFormat = false;
            while (stream.Position + 8 <= stream.Length)
            {
                var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
                var chunkSize = reader.ReadUInt32();
                var chunkStart = stream.Position;
                var remaining = stream.Length - chunkStart;
                var safeChunkSize = (long)Math.Min(chunkSize, (ulong)Math.Max(0, remaining));

                if (chunkId == "fmt " && safeChunkSize >= 16)
                {
                    var formatTag = reader.ReadUInt16();
                    var channels = reader.ReadInt16();
                    var sampleRate = reader.ReadInt32();
                    _ = reader.ReadInt32(); // byteRate
                    _ = reader.ReadInt16(); // blockAlign
                    var bitsPerSample = reader.ReadInt16();

                    if (formatTag == FormatTagExtensible && safeChunkSize >= 40)
                    {
                        _ = reader.ReadUInt16(); // cbSize
                        _ = reader.ReadUInt16(); // validBitsPerSample
                        _ = reader.ReadUInt32(); // channelMask
                        var subFormatBytes = reader.ReadBytes(16);
                        var subFormat = new Guid(subFormatBytes);
                        if (subFormat == SubTypePcm)
                        {
                            formatTag = FormatTagPcm;
                        }
                        else if (subFormat == SubTypeIeeeFloat)
                        {
                            formatTag = FormatTagIeeeFloat;
                        }
                    }

                    header.AudioFormat = formatTag;
                    header.Channels = channels;
                    header.SampleRate = sampleRate;
                    header.BitsPerSample = bitsPerSample;
                    hasFormat = true;
                }
                else if (chunkId == "data" && hasFormat)
                {
                    header.DataOffset = chunkStart;
                    header.DataSize = (int)Math.Min(safeChunkSize, int.MaxValue);
                    return header.DataSize > 0;
                }

                var paddedSize = safeChunkSize + (safeChunkSize & 1L);
                if (paddedSize < 0 || chunkStart + paddedSize > stream.Length)
                {
                    break;
                }

                stream.Position = chunkStart + paddedSize;
            }

            return false;
        }
    }

    /// <summary>
    /// Pure managed PCM sample conversion and gain scaling utilities shared across all platforms.
    /// </summary>
    public static class PcmSampleConverter
    {
        public static short FloatToS16(float sample)
        {
            if (!float.IsFinite(sample))
            {
                return 0;
            }

            var scaled = sample * 32767f;
            return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }

        public static byte[] FloatSamplesToS16Bytes(ReadOnlySpan<float> samples)
        {
            if (samples.IsEmpty)
            {
                return Array.Empty<byte>();
            }

            var bytes = new byte[samples.Length * 2];
            for (var i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), FloatToS16(samples[i]));
            }

            return bytes;
        }

        public static byte[] DownmixS16ToStereoBytes(ReadOnlySpan<short> samples, int sourceChannels)
        {
            if (samples.IsEmpty || sourceChannels <= 0)
            {
                return Array.Empty<byte>();
            }

            if (sourceChannels <= 2)
            {
                var bytes = new byte[samples.Length * 2];
                for (var i = 0; i < samples.Length; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
                }

                return bytes;
            }

            var frameCount = samples.Length / sourceChannels;
            if (frameCount <= 0)
            {
                return Array.Empty<byte>();
            }

            var output = new byte[frameCount * 4];
            for (var frame = 0; frame < frameCount; frame++)
            {
                var frameOffset = frame * sourceChannels;
                var leftSum = 0;
                var rightSum = 0;
                var leftCount = 0;
                var rightCount = 0;

                for (var ch = 0; ch < sourceChannels; ch++)
                {
                    var sample = samples[frameOffset + ch];
                    if ((ch & 1) == 0)
                    {
                        leftSum += sample;
                        leftCount++;
                    }
                    else
                    {
                        rightSum += sample;
                        rightCount++;
                    }
                }

                var left = (short)Math.Clamp(leftSum / Math.Max(1, leftCount), short.MinValue, short.MaxValue);
                var right = (short)Math.Clamp(rightSum / Math.Max(1, rightCount), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(frame * 4, 2), left);
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(frame * 4 + 2, 2), right);
            }

            return output;
        }

        internal static int FloatSamplesToS16Bytes(ReadOnlySpan<float> samples, Span<byte> destination)
        {
            var byteCount = samples.Length * 2;
            if (samples.IsEmpty || destination.Length < byteCount)
            {
                return 0;
            }

            for (var i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), FloatToS16(samples[i]));
            }

            return byteCount;
        }

        internal static int DownmixS16ToStereo(ReadOnlySpan<short> source, int sourceChannels, Span<short> destination)
        {
            if (source.IsEmpty || sourceChannels <= 0)
            {
                return 0;
            }

            if (sourceChannels <= 2)
            {
                if (destination.Length < source.Length)
                {
                    return 0;
                }

                source.CopyTo(destination);
                return source.Length;
            }

            var frameCount = source.Length / sourceChannels;
            var outputSamples = frameCount * 2;
            if (frameCount <= 0 || destination.Length < outputSamples)
            {
                return 0;
            }

            for (var frame = 0; frame < frameCount; frame++)
            {
                var frameOffset = frame * sourceChannels;
                var leftSum = 0;
                var rightSum = 0;
                var leftCount = 0;
                var rightCount = 0;

                for (var ch = 0; ch < sourceChannels; ch++)
                {
                    var sample = source[frameOffset + ch];
                    if ((ch & 1) == 0)
                    {
                        leftSum += sample;
                        leftCount++;
                    }
                    else
                    {
                        rightSum += sample;
                        rightCount++;
                    }
                }

                destination[frame * 2] = (short)Math.Clamp(leftSum / Math.Max(1, leftCount), short.MinValue, short.MaxValue);
                destination[frame * 2 + 1] = (short)Math.Clamp(rightSum / Math.Max(1, rightCount), short.MinValue, short.MaxValue);
            }

            return outputSamples;
        }

        internal static int WritePcm16Bytes(ReadOnlySpan<short> samples, Span<byte> destination)
        {
            if (samples.IsEmpty)
            {
                return 0;
            }

            var byteCount = samples.Length * sizeof(short);
            if (destination.Length < byteCount)
            {
                return 0;
            }

            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(samples).CopyTo(destination.Slice(0, byteCount));
            }
            else
            {
                for (var i = 0; i < samples.Length; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), samples[i]);
                }
            }

            return byteCount;
        }

        internal static int DownmixS16ToStereoBytes(ReadOnlySpan<short> samples, int sourceChannels, Span<byte> destination)
        {
            if (samples.IsEmpty || sourceChannels <= 0)
            {
                return 0;
            }

            if (sourceChannels <= 2)
            {
                return WritePcm16Bytes(samples, destination);
            }

            var frameCount = samples.Length / sourceChannels;
            var byteCount = frameCount * 4;
            if (frameCount <= 0 || destination.Length < byteCount)
            {
                return 0;
            }

            var stereoPool = ArrayPool<short>.Shared.Rent(frameCount * 2);
            try
            {
                var written = DownmixS16ToStereo(samples, sourceChannels, stereoPool.AsSpan(0, frameCount * 2));
                return WritePcm16Bytes(stereoPool.AsSpan(0, written), destination);
            }
            finally
            {
                ArrayPool<short>.Shared.Return(stereoPool);
            }
        }

        internal static int ReadInterleavedPcm16Bytes(
            IAudioPcmStream stream,
            int sourceChannels,
            int outputChannels,
            int framesRequested,
            ref short[] readScratch,
            ref short[] downmixScratch,
            Span<byte> destination,
            out int framesRead)
        {
            framesRead = 0;
            if (framesRequested <= 0 || sourceChannels <= 0 || outputChannels <= 0)
            {
                return 0;
            }

            var maxDestFrames = destination.Length / (outputChannels * sizeof(short));
            var targetFrames = Math.Min(framesRequested, maxDestFrames);
            if (targetFrames <= 0)
            {
                return 0;
            }

            var requiredReadSamples = checked(targetFrames * sourceChannels);
            if (readScratch.Length < requiredReadSamples)
            {
                var previous = readScratch;
                readScratch = Array.Empty<short>();
                if (previous.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(previous);
                }

                readScratch = ArrayPool<short>.Shared.Rent(requiredReadSamples);
            }

            framesRead = stream.ReadFrames(readScratch.AsSpan(0, requiredReadSamples));
            if (framesRead <= 0)
            {
                return 0;
            }

            var sourceSamples = readScratch.AsSpan(0, framesRead * sourceChannels);
            if (sourceChannels <= 2)
            {
                return WritePcm16Bytes(sourceSamples, destination);
            }

            var requiredStereoSamples = checked(framesRead * 2);
            if (downmixScratch.Length < requiredStereoSamples)
            {
                var previous = downmixScratch;
                downmixScratch = Array.Empty<short>();
                if (previous.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(previous);
                }

                downmixScratch = ArrayPool<short>.Shared.Rent(requiredStereoSamples);
            }

            var stereoSamples = DownmixS16ToStereo(sourceSamples, sourceChannels, downmixScratch.AsSpan(0, requiredStereoSamples));
            return WritePcm16Bytes(downmixScratch.AsSpan(0, stereoSamples), destination);
        }

        internal static void ApplyGainWithRamp(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            int bitsPerSample,
            int channels,
            float startGain,
            float endGain)
        {
            var clampedStart = float.IsFinite(startGain) ? Math.Clamp(startGain, 0f, 1f) : 0f;
            var clampedEnd = float.IsFinite(endGain) ? Math.Clamp(endGain, 0f, 1f) : 0f;
            if (MathF.Abs(clampedEnd - clampedStart) < 0.0001f || channels <= 0)
            {
                ApplyGain(source, destination, bitsPerSample, clampedEnd);
                return;
            }

            if (source.Length > destination.Length)
            {
                throw new ArgumentException("Destination span must be at least as large as source span.", nameof(destination));
            }

            if (bitsPerSample == 8)
            {
                var frameCount = source.Length / channels;
                if (frameCount <= 0)
                {
                    return;
                }

                var invDenom = frameCount > 1 ? 1f / (frameCount - 1) : 1f;
                var delta = clampedEnd - clampedStart;
                var idx = 0;
                for (var f = 0; f < frameCount; f++)
                {
                    var gain = clampedStart + delta * (f * invDenom);
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var centered = source[idx] - 128;
                        var scaled = (int)MathF.Round(centered * gain) + 128;
                        destination[idx] = (byte)Math.Clamp(scaled, 0, 255);
                        idx++;
                    }
                }

                return;
            }

            if (bitsPerSample == 16)
            {
                var frameBytes = channels * 2;
                var frameCount = source.Length / frameBytes;
                if (frameCount <= 0)
                {
                    return;
                }

                var invDenom = frameCount > 1 ? 1f / (frameCount - 1) : 1f;
                var delta = clampedEnd - clampedStart;
                var byteOffset = 0;
                for (var f = 0; f < frameCount; f++)
                {
                    var gain = clampedStart + delta * (f * invDenom);
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var sample = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(byteOffset, 2));
                        var scaled = (int)MathF.Round(sample * gain);
                        BinaryPrimitives.WriteInt16LittleEndian(
                            destination.Slice(byteOffset, 2),
                            (short)Math.Clamp(scaled, short.MinValue, short.MaxValue));
                        byteOffset += 2;
                    }
                }

                return;
            }

            source.CopyTo(destination);
        }

        /// <summary>
        /// Applies linear volume gain [0..1] to 8-bit unsigned or 16-bit signed PCM bytes.
        /// </summary>
        public static void ApplyGain(ReadOnlySpan<byte> source, Span<byte> destination, int bitsPerSample, float gain)
        {
            var clampedGain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1f) : 0f;
            if (source.Length > destination.Length)
            {
                throw new ArgumentException("Destination span must be at least as large as source span.", nameof(destination));
            }

            if (clampedGain >= 0.9999f)
            {
                source.CopyTo(destination);
                return;
            }

            if (bitsPerSample == 8)
            {
                if (clampedGain <= 0.0001f)
                {
                    destination.Slice(0, source.Length).Fill(128);
                    return;
                }

                for (var i = 0; i < source.Length; i++)
                {
                    var centered = source[i] - 128;
                    var scaled = (int)MathF.Round(centered * clampedGain) + 128;
                    destination[i] = (byte)Math.Clamp(scaled, 0, 255);
                }

                return;
            }

            if (bitsPerSample == 16)
            {
                var byteLen = source.Length & ~1;
                if (clampedGain <= 0.0001f)
                {
                    destination.Slice(0, byteLen).Clear();
                    return;
                }

                for (var i = 0; i < byteLen; i += 2)
                {
                    var sample = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(i, 2));
                    var scaled = (int)MathF.Round(sample * clampedGain);
                    BinaryPrimitives.WriteInt16LittleEndian(
                        destination.Slice(i, 2),
                        (short)Math.Clamp(scaled, short.MinValue, short.MaxValue));
                }

                return;
            }

            source.CopyTo(destination);
        }

        internal static unsafe void QueueSamplesS16Span(FFmpegVideoPlayer.Core.IAudioPlayer player, ReadOnlySpan<short> samples)
        {
            if (samples.IsEmpty)
            {
                player.QueueSamplesS16(null, 0);
                return;
            }

            fixed (short* ptr = samples)
            {
                player.QueueSamplesS16(ptr, samples.Length);
            }
        }
    }
}
