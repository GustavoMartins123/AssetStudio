#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using AssetStudio.Multimedia;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public sealed class CriAdxHeader
    {
        public byte EncodingType { get; init; }
        public byte BlockSize { get; init; }
        public byte SampleBitDepth { get; init; }
        public int ChannelCount { get; init; }
        public int SampleRate { get; init; }
        public uint TotalSamples { get; init; }
        public ushort HighpassFrequency { get; init; }
        public byte Version { get; init; }
        public byte Flags { get; init; }
        public ushort CopyrightOffset { get; init; }
        public int DataOffset { get; init; }
        public bool IsEncrypted { get; init; }
        public bool HasLoop { get; init; }
        public uint LoopStartSample { get; init; }
        public uint LoopEndSample { get; init; }
        public double DurationSeconds => SampleRate > 0 ? (double)TotalSamples / SampleRate : 0d;
    }

    public sealed class CriAdxDecodeResult
    {
        public bool Success { get; init; }
        public byte[] WavBytes { get; init; } = Array.Empty<byte>();
        public CriAdxHeader? Header { get; init; }
        public long DecodedSamplesPerChannel { get; init; }
        public bool SmplChunkWritten { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class CriAdxStreamDecodeResult
    {
        public bool Success { get; init; }
        public CriAdxHeader? Header { get; init; }
        public long BytesWritten { get; init; }
        public long DecodedSamplesPerChannel { get; init; }
        public bool SmplChunkWritten { get; init; }
        public bool IsTruncated { get; init; }
        public string? Diagnostic { get; init; }
    }

    public sealed class CriHcaHeader
    {
        public int VersionMajor { get; init; }
        public int VersionMinor { get; init; }
        public ushort HeaderSize { get; init; }
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public uint FrameCount { get; init; }
        public ushort EncoderDelay { get; init; }
        public ushort EncoderPadding { get; init; }
        public long SampleCount { get; init; }
        public double DurationSeconds => SampleRate > 0 ? (double)SampleCount / SampleRate : 0d;
        public ushort FrameSize { get; init; }
        public byte MinResolution { get; init; }
        public byte MaxResolution { get; init; }
        public byte TrackCount { get; init; }
        public byte ChannelConfig { get; init; }
        public int TotalBandCount { get; init; }
        public int BaseBandCount { get; init; }
        public int StereoBandCount { get; init; }
        public byte BandsPerHfrGroup { get; init; }
        public byte MsStereo { get; init; }
        public bool UseAthCurve { get; init; }
        public ushort VbrMaxFrameSize { get; init; }
        public ushort VbrNoiseLevel { get; init; }
        public float RvaVolume { get; init; } = 1.0f;
        public bool HeaderCrcValid { get; init; }
        public bool HasLoop { get; init; }
        public uint LoopStartSample { get; init; }
        public uint LoopEndSample { get; init; }
        public ushort CipherType { get; init; }
        public bool HasMaskedHeader { get; init; }
        public bool HasAwbSubkey { get; init; }
        public bool IsEncrypted => HasMaskedHeader || CipherType != 0 || HasAwbSubkey;
        public string? Comment { get; init; }
    }

    public static class CriAdxDecoder
    {
        public const int MinimumHeaderSize = 20;

        public static bool IsAdxStream(ReadOnlySpan<byte> data)
        {
            return data.Length >= MinimumHeaderSize
                && data[0] == 0x80
                && data[1] == 0x00;
        }

        public static bool TryParseHeader(
            Stream stream,
            out CriAdxHeader? header,
            out string? diagnostic)
        {
            header = null;
            diagnostic = null;

            if (stream == null || !stream.CanRead || !stream.CanSeek)
            {
                diagnostic = "CRI ADX header reader requires a readable and seekable stream.";
                return false;
            }

            long streamLength = stream.Length;
            if (streamLength < MinimumHeaderSize)
            {
                diagnostic = "Stream does not start with a valid CRI ADX (0x8000) header.";
                return false;
            }

            stream.Position = 0;
            int probeLen = (int)Math.Min(streamLength, 128L);
            Span<byte> headerBuf = stackalloc byte[128];
            int got = ReadExactOrEof(stream, headerBuf.Slice(0, probeLen));
            if (got < MinimumHeaderSize || !IsAdxStream(headerBuf.Slice(0, got)))
            {
                diagnostic = "Stream does not start with a valid CRI ADX (0x8000) header.";
                return false;
            }

            return TryParseHeaderCore(headerBuf.Slice(0, got), streamLength, out header, out diagnostic);
        }

        public static bool TryParseHeader(
            ReadOnlySpan<byte> data,
            out CriAdxHeader? header,
            out string? diagnostic)
        {
            return TryParseHeaderCore(data, data.Length, out header, out diagnostic);
        }

        private static bool TryParseHeaderCore(
            ReadOnlySpan<byte> data,
            long totalStreamLength,
            out CriAdxHeader? header,
            out string? diagnostic)
        {
            header = null;
            diagnostic = null;

            if (!IsAdxStream(data))
            {
                diagnostic = "Stream does not start with a valid CRI ADX (0x8000) header.";
                return false;
            }

            ushort copyrightOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            int dataOffset = copyrightOffset + 4;
            if (copyrightOffset < 16 || dataOffset > totalStreamLength)
            {
                diagnostic = $"CRI ADX header copyright offset ({copyrightOffset}) is out of range for stream length ({totalStreamLength}).";
                return false;
            }

            byte encodingType = data[4];
            byte blockSize = data[5];
            byte sampleBitDepth = data[6];
            byte channelCount = data[7];
            uint sampleRate = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            uint totalSamples = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
            ushort highpassFrequency = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(16, 2));
            byte version = data[18];
            byte flags = data[19];

            if (channelCount == 0 || channelCount > 8)
            {
                diagnostic = $"CRI ADX channel count ({channelCount}) is invalid.";
                return false;
            }

            if (sampleRate == 0 || sampleRate > 384000)
            {
                diagnostic = $"CRI ADX sample rate ({sampleRate}) is out of supported range.";
                return false;
            }

            bool isEncrypted = flags == 0x08 || flags == 0x09;
            bool hasLoop = false;
            uint loopStart = 0;
            uint loopEnd = 0;

            if (version == 3 && copyrightOffset >= 0x2C && data.Length >= 0x2C)
            {
                uint loopEnabled = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x18, 4));
                if (loopEnabled == 1)
                {
                    loopStart = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x1C, 4));
                    loopEnd = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x24, 4));
                    hasLoop = loopEnd > loopStart;
                }
            }
            else if (version == 4 && copyrightOffset >= 0x38 && data.Length >= 0x38)
            {
                uint loopEnabled = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x24, 4));
                if (loopEnabled == 1)
                {
                    loopStart = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x28, 4));
                    loopEnd = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0x30, 4));
                    hasLoop = loopEnd > loopStart;
                }
            }

            header = new CriAdxHeader
            {
                EncodingType = encodingType,
                BlockSize = blockSize,
                SampleBitDepth = sampleBitDepth,
                ChannelCount = channelCount,
                SampleRate = (int)sampleRate,
                TotalSamples = totalSamples,
                HighpassFrequency = highpassFrequency,
                Version = version,
                Flags = flags,
                CopyrightOffset = copyrightOffset,
                DataOffset = dataOffset,
                IsEncrypted = isEncrypted,
                HasLoop = hasLoop,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd
            };

            return true;
        }

        public static CriAdxDecodeResult DecodeToWav(
            ReadOnlySpan<byte> adxData,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true)
        {
            if (!TryParseHeader(adxData, out var header, out var diagnostic) || header == null)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Diagnostic = diagnostic ?? "Invalid CRI ADX header."
                };
            }

            if (header.IsEncrypted)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"CRI ADX stream is encrypted (flags=0x{header.Flags:X2}); decoding is skipped to respect content protection."
                };
            }

            if (header.EncodingType != 3 && header.EncodingType != 4)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"CRI ADX encoding type {header.EncodingType} is not supported for PCM decoding (only standard ADX v3/v4 ADPCM is decoded)."
                };
            }

            if (header.Version != 3 && header.Version != 4 && header.Version != 5)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Unsupported CRI ADX version {header.Version}."
                };
            }

            if (header.BlockSize < 3 || header.SampleBitDepth != 4)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Unsupported CRI ADX block layout (blockSize={header.BlockSize}, bitDepth={header.SampleBitDepth})."
                };
            }

            long samplesToDecode = header.TotalSamples;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
            {
                double rawCapped = maxDurationSeconds.Value * header.SampleRate;
                if (double.IsFinite(rawCapped) && rawCapped < samplesToDecode)
                {
                    samplesToDecode = Math.Max(0L, (long)Math.Ceiling(rawCapped));
                }
            }

            int channels = header.ChannelCount;

            // The declared sample count comes from the header; the stream can only physically yield as many
            // samples as it has complete frame groups. Bounding by the bytes actually present prevents a tiny
            // corrupt header from allocating a huge silent output buffer.
            long availableDataBytes = Math.Max(0L, (long)adxData.Length - header.DataOffset);
            long availableFrameGroups = availableDataBytes / ((long)header.BlockSize * channels);
            long physicallyDecodableSamples = availableFrameGroups * ((header.BlockSize - 2L) * 2L);
            if (samplesToDecode > physicallyDecodableSamples)
            {
                samplesToDecode = physicallyDecodableSamples;
            }

            long pcmByteCount = checked(samplesToDecode * channels * 2L);
            bool writeSmpl = embedSmplLoopChunk
                && header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopEndSample <= samplesToDecode;

            const int wavHeaderSize = 44;
            const int smplChunkTotalSize = 68; // 8-byte chunk header + 60-byte payload
            long totalWavBytes = wavHeaderSize + pcmByteCount + (writeSmpl ? smplChunkTotalSize : 0);

            if (maxOutputBytes.HasValue && totalWavBytes > maxOutputBytes.Value)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Decoded WAV size ({totalWavBytes} bytes) exceeds configured safety limit ({maxOutputBytes.Value} bytes)."
                };
            }

            if (totalWavBytes > int.MaxValue)
            {
                return new CriAdxDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Decoded WAV size ({totalWavBytes} bytes) exceeds maximum in-memory buffer size."
                };
            }

            var wav = new byte[(int)totalWavBytes];
            WriteWavHeader(wav.AsSpan(0, wavHeaderSize), channels, header.SampleRate, (uint)pcmByteCount, (uint)(totalWavBytes - 8));

            ComputeCoefficients(header.HighpassFrequency, header.SampleRate, out int coef1, out int coef2);

            int samplesPerBlock = (header.BlockSize - 2) * 2;
            int blockSize = header.BlockSize;
            int frameGroupBytes = blockSize * channels;
            int dataPos = header.DataOffset;

            Span<int> hist1 = stackalloc int[channels];
            Span<int> hist2 = stackalloc int[channels];
            hist1.Clear();
            hist2.Clear();

            long decodedSamples = 0;
            int pcmWriteBase = wavHeaderSize;

            while (decodedSamples < samplesToDecode && dataPos + frameGroupBytes <= adxData.Length)
            {
                int blockSamples = (int)Math.Min(samplesPerBlock, samplesToDecode - decodedSamples);

                for (int ch = 0; ch < channels; ch++)
                {
                    ReadOnlySpan<byte> block = adxData.Slice(dataPos + ch * blockSize, blockSize);
                    ushort rawScale = BinaryPrimitives.ReadUInt16BigEndian(block.Slice(0, 2));
                    int scale = header.EncodingType == 4
                        ? (int)Math.Clamp(Math.Pow(2.0, rawScale & 0x1FFF), 1.0, 32768.0)
                        : (rawScale & 0x1FFF) + 1;

                    int h1 = hist1[ch];
                    int h2 = hist2[ch];
                    int s = 0;

                    for (int b = 2; b < blockSize && s < blockSamples; b++)
                    {
                        byte packed = block[b];

                        int hi = (packed >> 4) & 0x0F;
                        if (hi >= 8)
                        {
                            hi -= 16;
                        }

                        int predicted = (coef1 * h1 + coef2 * h2) >> 12;
                        int sample = Math.Clamp(hi * scale + predicted, short.MinValue, short.MaxValue);
                        h2 = h1;
                        h1 = sample;

                        int outOffset = pcmWriteBase + (int)((decodedSamples + s) * channels + ch) * 2;
                        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(outOffset, 2), (short)sample);
                        s++;

                        if (s >= blockSamples)
                        {
                            break;
                        }

                        int lo = packed & 0x0F;
                        if (lo >= 8)
                        {
                            lo -= 16;
                        }

                        predicted = (coef1 * h1 + coef2 * h2) >> 12;
                        sample = Math.Clamp(lo * scale + predicted, short.MinValue, short.MaxValue);
                        h2 = h1;
                        h1 = sample;

                        outOffset = pcmWriteBase + (int)((decodedSamples + s) * channels + ch) * 2;
                        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(outOffset, 2), (short)sample);
                        s++;
                    }

                    hist1[ch] = h1;
                    hist2[ch] = h2;
                }

                decodedSamples += blockSamples;
                dataPos += frameGroupBytes;
            }

            if (writeSmpl)
            {
                WriteWavSmplChunk(
                    wav.AsSpan(wavHeaderSize + (int)pcmByteCount, smplChunkTotalSize),
                    header.LoopStartSample,
                    header.LoopEndSample,
                    header.SampleRate);
            }

            return new CriAdxDecodeResult
            {
                Success = true,
                WavBytes = wav,
                Header = header,
                DecodedSamplesPerChannel = decodedSamples,
                SmplChunkWritten = writeSmpl
            };
        }

        /// <summary>
        /// Decodes a CRI ADX stream frame-by-frame directly into <paramref name="outputWavStream"/>
        /// using pooled chunk buffers without loading the ADX or decoded WAV into memory.
        /// </summary>
        public static CriAdxStreamDecodeResult DecodeToStream(
            Stream adxStream,
            Stream outputWavStream,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(adxStream);
            ArgumentNullException.ThrowIfNull(outputWavStream);

            if (!TryParseHeader(adxStream, out var header, out var diagnostic) || header == null)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Diagnostic = diagnostic ?? "Invalid CRI ADX header."
                };
            }

            if (header.IsEncrypted)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"CRI ADX stream is encrypted (flags=0x{header.Flags:X2}); decoding is skipped to respect content protection."
                };
            }

            if (header.EncodingType != 3 && header.EncodingType != 4)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"CRI ADX encoding type {header.EncodingType} is not supported for PCM decoding (only standard ADX v3/v4 ADPCM is decoded)."
                };
            }

            if (header.Version != 3 && header.Version != 4 && header.Version != 5)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Unsupported CRI ADX version {header.Version}."
                };
            }

            if (header.BlockSize < 3 || header.SampleBitDepth != 4)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Unsupported CRI ADX block layout (blockSize={header.BlockSize}, bitDepth={header.SampleBitDepth})."
                };
            }

            int channels = header.ChannelCount;
            long samplesToDecode = header.TotalSamples;
            bool truncated = false;
            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
            {
                double rawCapped = maxDurationSeconds.Value * header.SampleRate;
                if (double.IsFinite(rawCapped) && rawCapped < samplesToDecode)
                {
                    samplesToDecode = Math.Max(0L, (long)Math.Ceiling(rawCapped));
                    truncated = true;
                }
            }

            long availableDataBytes = Math.Max(0L, adxStream.Length - header.DataOffset);
            long availableFrameGroups = availableDataBytes / ((long)header.BlockSize * channels);
            long physicallyDecodableSamples = availableFrameGroups * ((header.BlockSize - 2L) * 2L);
            if (samplesToDecode > physicallyDecodableSamples)
            {
                samplesToDecode = physicallyDecodableSamples;
            }

            long pcmByteCount = checked(samplesToDecode * channels * 2L);
            bool writeSmpl = embedSmplLoopChunk
                && !truncated
                && header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopEndSample <= samplesToDecode;

            const int wavHeaderSize = 44;
            const int smplChunkTotalSize = 68;
            long totalWavBytes = wavHeaderSize + pcmByteCount + (writeSmpl ? smplChunkTotalSize : 0);

            if (maxOutputBytes.HasValue && totalWavBytes > maxOutputBytes.Value)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Decoded WAV size ({totalWavBytes} bytes) exceeds configured safety limit ({maxOutputBytes.Value} bytes)."
                };
            }

            if (totalWavBytes - 8L > uint.MaxValue)
            {
                return new CriAdxStreamDecodeResult
                {
                    Success = false,
                    Header = header,
                    Diagnostic = $"Decoded WAV size ({totalWavBytes} bytes) exceeds 4 GiB RIFF/WAVE limit."
                };
            }

            Span<byte> wavHeader = stackalloc byte[wavHeaderSize];
            WriteWavHeader(wavHeader, channels, header.SampleRate, (uint)pcmByteCount, (uint)(totalWavBytes - 8L));
            outputWavStream.Write(wavHeader);

            ComputeCoefficients(header.HighpassFrequency, header.SampleRate, out int coef1, out int coef2);

            int samplesPerBlock = (header.BlockSize - 2) * 2;
            int blockSize = header.BlockSize;
            int frameGroupBytes = blockSize * channels;
            int outBytesPerGroup = samplesPerBlock * channels * 2;
            int groupsPerBatch = Math.Max(1, (64 * 1024) / Math.Max(frameGroupBytes, outBytesPerGroup));

            byte[] inBuf = ArrayPool<byte>.Shared.Rent(groupsPerBatch * frameGroupBytes);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(groupsPerBatch * outBytesPerGroup);
            Span<int> hist1 = stackalloc int[channels];
            Span<int> hist2 = stackalloc int[channels];
            hist1.Clear();
            hist2.Clear();

            try
            {
                adxStream.Position = header.DataOffset;
                long decodedSamples = 0;

                while (decodedSamples < samplesToDecode)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long groupsRemaining = (samplesToDecode - decodedSamples + samplesPerBlock - 1L) / samplesPerBlock;
                    int batchGroups = (int)Math.Min(groupsPerBatch, groupsRemaining);
                    int got = ReadExactOrEof(adxStream, inBuf.AsSpan(0, batchGroups * frameGroupBytes));
                    int fullGroups = got / frameGroupBytes;
                    if (fullGroups <= 0)
                    {
                        break;
                    }

                    int outBytePos = 0;
                    for (int g = 0; g < fullGroups && decodedSamples < samplesToDecode; g++)
                    {
                        int groupBase = g * frameGroupBytes;
                        int blockSamples = (int)Math.Min(samplesPerBlock, samplesToDecode - decodedSamples);
                        int groupOutBase = outBytePos;

                        for (int ch = 0; ch < channels; ch++)
                        {
                            ReadOnlySpan<byte> block = inBuf.AsSpan(groupBase + ch * blockSize, blockSize);
                            ushort rawScale = BinaryPrimitives.ReadUInt16BigEndian(block.Slice(0, 2));
                            int scale = header.EncodingType == 4
                                ? (int)Math.Clamp(Math.Pow(2.0, rawScale & 0x1FFF), 1.0, 32768.0)
                                : (rawScale & 0x1FFF) + 1;

                            int h1 = hist1[ch];
                            int h2 = hist2[ch];
                            int s = 0;

                            for (int b = 2; b < blockSize && s < blockSamples; b++)
                            {
                                byte packed = block[b];

                                int hi = (packed >> 4) & 0x0F;
                                if (hi >= 8) hi -= 16;

                                int predicted = (coef1 * h1 + coef2 * h2) >> 12;
                                int sample = Math.Clamp(hi * scale + predicted, short.MinValue, short.MaxValue);
                                h2 = h1;
                                h1 = sample;
                                BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(groupOutBase + (s * channels + ch) * 2, 2), (short)sample);
                                s++;

                                if (s >= blockSamples) break;

                                int lo = packed & 0x0F;
                                if (lo >= 8) lo -= 16;

                                predicted = (coef1 * h1 + coef2 * h2) >> 12;
                                sample = Math.Clamp(lo * scale + predicted, short.MinValue, short.MaxValue);
                                h2 = h1;
                                h1 = sample;
                                BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(groupOutBase + (s * channels + ch) * 2, 2), (short)sample);
                                s++;
                            }

                            hist1[ch] = h1;
                            hist2[ch] = h2;
                        }

                        outBytePos += blockSamples * channels * 2;
                        decodedSamples += blockSamples;
                    }

                    if (outBytePos > 0)
                    {
                        outputWavStream.Write(outBuf, 0, outBytePos);
                    }
                }

                if (writeSmpl)
                {
                    Span<byte> smplSpan = stackalloc byte[smplChunkTotalSize];
                    WriteWavSmplChunk(smplSpan, header.LoopStartSample, header.LoopEndSample, header.SampleRate);
                    outputWavStream.Write(smplSpan);
                }

                return new CriAdxStreamDecodeResult
                {
                    Success = true,
                    Header = header,
                    BytesWritten = wavHeaderSize + decodedSamples * channels * 2L + (writeSmpl ? smplChunkTotalSize : 0L),
                    DecodedSamplesPerChannel = decodedSamples,
                    SmplChunkWritten = writeSmpl,
                    IsTruncated = truncated || decodedSamples < header.TotalSamples
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
            }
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

        private static void ComputeCoefficients(ushort highpassFrequency, int sampleRate, out int coef1, out int coef2)
        {
            if (highpassFrequency == 0 || sampleRate <= 0)
            {
                coef1 = 0;
                coef2 = 0;
                return;
            }

            double a = Math.Sqrt(2.0) - Math.Cos(2.0 * Math.PI * highpassFrequency / sampleRate);
            double b = Math.Sqrt(2.0) - 1.0;
            double c = (a - Math.Sqrt(Math.Max(0.0, (a + b) * (a - b)))) / b;
            coef1 = (int)Math.Floor(c * 8192.0);
            coef2 = (int)Math.Floor(c * c * -4096.0);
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
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1); // PCM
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

        internal static int ReadExactOrEofInternal(Stream stream, Span<byte> destination) =>
            ReadExactOrEof(stream, destination);

        internal static void ComputeCoefficientsInternal(ushort highpassFrequency, int sampleRate, out int coef1, out int coef2) =>
            ComputeCoefficients(highpassFrequency, sampleRate, out coef1, out coef2);

        private static void WriteWavSmplChunk(Span<byte> span, uint loopStartSample, uint loopEndSample, int sampleRate)
        {
            const uint smplPayloadSize = 60u;
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), smplPayloadSize);

            uint samplePeriodNs = sampleRate > 0
                ? (uint)Math.Clamp((long)Math.Round(1_000_000_000.0 / sampleRate), 1L, uint.MaxValue)
                : 22676u;

            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(32, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), 0u);

            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(44, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(48, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(60, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(64, 4), 0u);
        }
    }

    public sealed class CriAdxPcmStream : IAudioPcmStream
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly CriAdxHeader _header;
        private readonly int _sourceChannels;
        private readonly int _outputChannels;
        private readonly int _coef1;
        private readonly int _coef2;
        private readonly int _samplesPerBlock;
        private readonly int _frameGroupBytes;
        private readonly long _totalFrames;
        private readonly bool _downmixToStereo;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;

        private readonly int[] _hist1;
        private readonly int[] _hist2;
        private byte[]? _inputScratch;
        private short[]? _blockPcm;
        private int _blockFrameOffset;
        private int _blockFrameCount;
        private long _nextBlockIndex;
        private long _positionFrames;
        private bool _disposed;

        private CriAdxPcmStream(
            Stream stream,
            bool leaveOpen,
            CriAdxHeader header,
            int sourceChannels,
            int outputChannels,
            int coef1,
            int coef2,
            int samplesPerBlock,
            int frameGroupBytes,
            long totalFrames,
            bool downmixToStereo,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _header = header;
            _sourceChannels = sourceChannels;
            _outputChannels = outputChannels;
            _coef1 = coef1;
            _coef2 = coef2;
            _samplesPerBlock = samplesPerBlock;
            _frameGroupBytes = frameGroupBytes;
            _totalFrames = totalFrames;
            _downmixToStereo = downmixToStereo;
            _hasLoop = hasLoop;
            _loopStartFrame = loopStartFrame;
            _loopEndFrame = loopEndFrame;

            _hist1 = new int[sourceChannels];
            _hist2 = new int[sourceChannels];
            _inputScratch = ArrayPool<byte>.Shared.Rent(frameGroupBytes);
            _blockPcm = ArrayPool<short>.Shared.Rent(samplesPerBlock * sourceChannels);

            if (_stream.CanSeek)
            {
                _stream.Position = _header.DataOffset;
            }
        }

        public CriAdxHeader Header => _header;
        public int SampleRate => _header.SampleRate;
        public int Channels => _outputChannels;
        public long TotalFrames => _totalFrames;
        public long PositionFrames => _positionFrames;
        public bool CanSeek => !_disposed && _stream.CanSeek;
        public bool HasLoop => _hasLoop;
        public long LoopStartFrame => _loopStartFrame;
        public long LoopEndFrame => _loopEndFrame;

        public static bool TryOpen(
            Stream adxStream,
            bool leaveOpen,
            out CriAdxPcmStream? pcmStream,
            out string? error,
            double? maxDurationSeconds = null,
            bool downmixToStereo = false)
        {
            pcmStream = null;
            error = null;

            if (adxStream == null)
            {
                error = "CRI ADX stream cannot be null.";
                return false;
            }

            if (!CriAdxDecoder.TryParseHeader(adxStream, out var header, out var diagnostic) || header == null)
            {
                error = diagnostic ?? "Invalid CRI ADX header.";
                return FailOpen(adxStream, leaveOpen);
            }

            if (header.IsEncrypted)
            {
                error = $"CRI ADX stream is encrypted (flags=0x{header.Flags:X2}); decoding is skipped to respect content protection.";
                return FailOpen(adxStream, leaveOpen);
            }

            if (header.EncodingType != 3 && header.EncodingType != 4)
            {
                error = $"CRI ADX encoding type {header.EncodingType} is not supported for PCM decoding.";
                return FailOpen(adxStream, leaveOpen);
            }

            if (header.Version != 3 && header.Version != 4 && header.Version != 5)
            {
                error = $"Unsupported CRI ADX version {header.Version}.";
                return FailOpen(adxStream, leaveOpen);
            }

            if (header.BlockSize < 3 || header.SampleBitDepth != 4)
            {
                error = $"Unsupported CRI ADX block layout (blockSize={header.BlockSize}, bitDepth={header.SampleBitDepth}).";
                return FailOpen(adxStream, leaveOpen);
            }

            int channels = header.ChannelCount;
            int samplesPerBlock = (header.BlockSize - 2) * 2;
            int frameGroupBytes = header.BlockSize * channels;
            long availableDataBytes = Math.Max(0L, adxStream.Length - header.DataOffset);
            long availableFrameGroups = availableDataBytes / frameGroupBytes;
            long physicallyDecodableSamples = availableFrameGroups * samplesPerBlock;
            long totalFrames = Math.Min(header.TotalSamples, physicallyDecodableSamples);

            if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d && double.IsFinite(maxDurationSeconds.Value))
            {
                double rawCap = maxDurationSeconds.Value * header.SampleRate;
                if (double.IsFinite(rawCap) && rawCap < totalFrames)
                {
                    totalFrames = Math.Max(0L, (long)Math.Ceiling(rawCap));
                }
            }

            if (totalFrames <= 0)
            {
                error = "CRI ADX stream contains zero decodable frames.";
                return FailOpen(adxStream, leaveOpen);
            }

            bool hasLoop = header.HasLoop
                && header.LoopEndSample > header.LoopStartSample
                && header.LoopStartSample < totalFrames;
            long loopStart = hasLoop ? header.LoopStartSample : 0L;
            long loopEnd = hasLoop ? Math.Min(header.LoopEndSample, totalFrames - 1L) : 0L;

            CriAdxDecoder.ComputeCoefficientsInternal(header.HighpassFrequency, header.SampleRate, out int coef1, out int coef2);
            bool doDownmix = downmixToStereo && channels > 2;
            int outChannels = doDownmix ? 2 : channels;

            pcmStream = new CriAdxPcmStream(
                adxStream,
                leaveOpen,
                header,
                channels,
                outChannels,
                coef1,
                coef2,
                samplesPerBlock,
                frameGroupBytes,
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

                if (!DecodeBlock(_nextBlockIndex, writeOutput: true))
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
            if (target >= _totalFrames)
            {
                _blockFrameOffset = 0;
                _blockFrameCount = 0;
                _nextBlockIndex = target / _samplesPerBlock;
                _positionFrames = _totalFrames;
                return true;
            }

            long targetBlock = target / _samplesPerBlock;
            int offsetInBlock = (int)(target % _samplesPerBlock);

            if (_blockFrameCount > 0 && targetBlock == _nextBlockIndex - 1)
            {
                _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
                _positionFrames = target;
                return true;
            }

            long warmupBlocks = ComputeSeekWarmupBlocks(targetBlock);
            long startBlock;
            if (targetBlock >= _nextBlockIndex && (targetBlock - _nextBlockIndex) <= warmupBlocks)
            {
                startBlock = _nextBlockIndex;
            }
            else
            {
                Array.Clear(_hist1, 0, _hist1.Length);
                Array.Clear(_hist2, 0, _hist2.Length);
                startBlock = Math.Max(0L, targetBlock - warmupBlocks);
            }

            _blockFrameOffset = 0;
            _blockFrameCount = 0;

            for (long blockIdx = startBlock; blockIdx < targetBlock; blockIdx++)
            {
                if (!DecodeBlock(blockIdx, writeOutput: false))
                {
                    _positionFrames = Math.Min(_nextBlockIndex * _samplesPerBlock, _totalFrames);
                    return false;
                }
            }

            if (!DecodeBlock(targetBlock, writeOutput: true))
            {
                _positionFrames = Math.Min(_nextBlockIndex * _samplesPerBlock, _totalFrames);
                return false;
            }

            _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
            _positionFrames = target;
            return true;
        }

        private long ComputeSeekWarmupBlocks(long targetBlock)
        {
            if (targetBlock <= 0)
            {
                return 0L;
            }

            double poleRadiusSq = Math.Clamp(-_coef2 / 4096.0, 0.0, 1.0);
            if (poleRadiusSq <= 0.0)
            {
                return 1L;
            }

            double poleRadius = Math.Sqrt(poleRadiusSq);
            double decay = -Math.Log(poleRadius);
            if (decay <= 1e-6)
            {
                return targetBlock;
            }

            long warmupSamples = (long)Math.Ceiling(24.0 / decay);
            long blocks = Math.Max(1L, (warmupSamples + _samplesPerBlock - 1L) / _samplesPerBlock);
            return Math.Min(targetBlock, blocks);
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

        private bool DecodeBlock(long blockIndex, bool writeOutput)
        {
            long blockBaseFrame = blockIndex * _samplesPerBlock;
            if (blockBaseFrame >= _totalFrames)
            {
                return false;
            }

            long byteOffset = _header.DataOffset + blockIndex * _frameGroupBytes;
            if (byteOffset + _frameGroupBytes > _stream.Length)
            {
                return false;
            }

            _stream.Position = byteOffset;
            byte[] inBuf = _inputScratch!;
            int got = CriAdxDecoder.ReadExactOrEofInternal(_stream, inBuf.AsSpan(0, _frameGroupBytes));
            if (got < _frameGroupBytes)
            {
                return false;
            }

            int blockSamples = (int)Math.Min(_samplesPerBlock, _totalFrames - blockBaseFrame);
            int blockSize = _header.BlockSize;
            short[] outBuf = _blockPcm!;

            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                ReadOnlySpan<byte> block = inBuf.AsSpan(ch * blockSize, blockSize);
                ushort rawScale = BinaryPrimitives.ReadUInt16BigEndian(block.Slice(0, 2));
                int scale = _header.EncodingType == 4
                    ? (int)Math.Clamp(Math.Pow(2.0, rawScale & 0x1FFF), 1.0, 32768.0)
                    : (rawScale & 0x1FFF) + 1;

                int h1 = _hist1[ch];
                int h2 = _hist2[ch];
                int s = 0;

                for (int b = 2; b < blockSize && s < blockSamples; b++)
                {
                    byte packed = block[b];

                    int hi = (packed >> 4) & 0x0F;
                    if (hi >= 8) hi -= 16;

                    int predicted = (_coef1 * h1 + _coef2 * h2) >> 12;
                    int sample = Math.Clamp(hi * scale + predicted, short.MinValue, short.MaxValue);
                    h2 = h1;
                    h1 = sample;
                    if (writeOutput)
                    {
                        outBuf[s * _sourceChannels + ch] = (short)sample;
                    }
                    s++;

                    if (s >= blockSamples) break;

                    int lo = packed & 0x0F;
                    if (lo >= 8) lo -= 16;

                    predicted = (_coef1 * h1 + _coef2 * h2) >> 12;
                    sample = Math.Clamp(lo * scale + predicted, short.MinValue, short.MaxValue);
                    h2 = h1;
                    h1 = sample;
                    if (writeOutput)
                    {
                        outBuf[s * _sourceChannels + ch] = (short)sample;
                    }
                    s++;
                }

                _hist1[ch] = h1;
                _hist2[ch] = h2;
            }

            _nextBlockIndex = blockIndex + 1;
            if (writeOutput)
            {
                _blockFrameOffset = 0;
                _blockFrameCount = blockSamples;
            }

            return true;
        }

        private void WriteOutputFrames(ReadOnlySpan<short> source, int frameCount, Span<short> destination)
        {
            if (!_downmixToStereo)
            {
                source.Slice(0, frameCount * _sourceChannels).CopyTo(destination.Slice(0, frameCount * _sourceChannels));
                return;
            }

            float leftNorm = 1f;
            float rightNorm = 1f;
            for (int ch = 2; ch < _sourceChannels; ch++)
            {
                if (ch == 2 && _sourceChannels != 4)
                {
                    leftNorm += 0.70710677f;
                    rightNorm += 0.70710677f;
                }
                else if (ch == 3 && _sourceChannels >= 5) continue;
                else if ((ch & 1) == 0) leftNorm += 0.70710677f;
                else rightNorm += 0.70710677f;
            }
            leftNorm = leftNorm > 1f ? 1f / leftNorm : 1f;
            rightNorm = rightNorm > 1f ? 1f / rightNorm : 1f;

            for (int f = 0; f < frameCount; f++)
            {
                int baseIdx = f * _sourceChannels;
                float left = 0f;
                float right = 0f;
                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    float s = source[baseIdx + ch] / 32768f;
                    if (ch == 0) left += s;
                    else if (ch == 1) right += s;
                    else if (ch == 2 && _sourceChannels != 4)
                    {
                        left += s * 0.70710677f;
                        right += s * 0.70710677f;
                    }
                    else if (ch == 3 && _sourceChannels >= 5) continue;
                    else if ((ch & 1) == 0) left += s * 0.70710677f;
                    else right += s * 0.70710677f;
                }

                destination[f * 2] = FloatToInt16(left * leftNorm);
                destination[f * 2 + 1] = FloatToInt16(right * rightNorm);
            }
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

    public static class CriHcaInspector
    {
        public static bool IsHcaStream(ReadOnlySpan<byte> data)
        {
            return data.Length >= 8
                && (data[0] & 0x7F) == (byte)'H'
                && (data[1] & 0x7F) == (byte)'C'
                && (data[2] & 0x7F) == (byte)'A'
                && (data[3] & 0x7F) == 0;
        }

        public static bool TryInspect(
            Stream stream,
            ushort awbSubkey,
            out CriHcaHeader? header,
            out string? diagnostic)
        {
            header = null;
            diagnostic = null;

            if (stream == null || !stream.CanRead || !stream.CanSeek)
            {
                diagnostic = "CRI HCA header inspector requires a readable and seekable stream.";
                return false;
            }

            long streamLength = stream.Length;
            if (streamLength < 16)
            {
                diagnostic = "Stream does not start with a valid CRI HCA header.";
                return false;
            }

            stream.Position = 0;
            Span<byte> prefix = stackalloc byte[8];
            int prefixRead = 0;
            while (prefixRead < 8)
            {
                int n = stream.Read(prefix.Slice(prefixRead));
                if (n <= 0) break;
                prefixRead += n;
            }

            if (prefixRead < 8 || !IsHcaStream(prefix))
            {
                diagnostic = "Stream does not start with a valid CRI HCA header.";
                return false;
            }

            ushort headerSize = BinaryPrimitives.ReadUInt16BigEndian(prefix.Slice(6, 2));
            if (headerSize < 16 || headerSize > streamLength)
            {
                diagnostic = $"CRI HCA declared header size ({headerSize}) is invalid for stream length ({streamLength}).";
                return false;
            }

            byte[] hdrBuf = ArrayPool<byte>.Shared.Rent(headerSize);
            try
            {
                prefix.CopyTo(hdrBuf.AsSpan(0, 8));
                int read = 8;
                while (read < headerSize)
                {
                    int n = stream.Read(hdrBuf, read, headerSize - read);
                    if (n <= 0) break;
                    read += n;
                }

                if (read < headerSize)
                {
                    diagnostic = $"CRI HCA header is truncated ({read} < {headerSize} bytes).";
                    return false;
                }

                return TryInspect(hdrBuf.AsSpan(0, headerSize), awbSubkey, out header, out diagnostic);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(hdrBuf);
            }
        }

        public static bool TryInspect(
            ReadOnlySpan<byte> data,
            ushort awbSubkey,
            out CriHcaHeader? header,
            out string? diagnostic)
        {
            header = null;
            diagnostic = null;

            if (!IsHcaStream(data))
            {
                diagnostic = "Stream does not start with a valid CRI HCA header.";
                return false;
            }

            bool hasMaskedHeader = ((data[0] | data[1] | data[2] | data[3]) & 0x80) != 0;
            ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
            ushort headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));

            if (headerSize < 16 || headerSize > data.Length)
            {
                diagnostic = $"CRI HCA declared header size ({headerSize}) is invalid for stream length ({data.Length}).";
                return false;
            }

            int channels = 0;
            int sampleRate = 0;
            uint frameCount = 0;
            ushort encoderDelay = 0;
            ushort encoderPadding = 0;
            ushort frameSize = 0;
            byte minResolution = 0;
            byte maxResolution = 0;
            byte trackCount = 1;
            byte channelConfig = 0;
            int totalBandCount = 0;
            int baseBandCount = 0;
            int stereoBandCount = 0;
            byte bandsPerHfrGroup = 0;
            byte msStereo = 0;
            bool sawAth = false;
            bool useAthCurve = false;
            ushort vbrMaxFrameSize = 0;
            ushort vbrNoiseLevel = 0;
            float rvaVolume = 1.0f;
            bool hasLoop = false;
            uint loopStartFrame = 0;
            uint loopEndFrame = 0;
            ushort preLoopSamples = 0;
            ushort postLoopSamples = 0;
            ushort cipherType = 0;
            string? comment = null;
            bool sawFmt = false;

            bool headerCrcValid = CriHcaDecoder.ComputeCrc16(data.Slice(0, headerSize)) == 0;

            int pos = 8;
            int headerLimit = Math.Max(8, headerSize - 2); // exclude trailing 2-byte CRC16

            while (pos + 4 <= headerLimit)
            {
                byte c0 = (byte)(data[pos] & 0x7F);
                byte c1 = (byte)(data[pos + 1] & 0x7F);
                byte c2 = (byte)(data[pos + 2] & 0x7F);
                byte c3 = (byte)(data[pos + 3] & 0x7F);
                bool c3Blank = c3 == 0 || c3 == (byte)' ';

                if (c0 == (byte)'f' && c1 == (byte)'m' && c2 == (byte)'t' && c3Blank)
                {
                    if (pos + 16 > headerSize)
                    {
                        break;
                    }

                    channels = data[pos + 4];
                    sampleRate = (data[pos + 5] << 16) | (data[pos + 6] << 8) | data[pos + 7];
                    frameCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 8, 4));
                    encoderDelay = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 12, 2));
                    encoderPadding = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 14, 2));
                    sawFmt = true;
                    pos += 16;
                }
                else if (c0 == (byte)'c' && c1 == (byte)'o' && c2 == (byte)'m' && c3 == (byte)'p')
                {
                    if (pos + 16 > headerSize)
                    {
                        break;
                    }

                    frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 4, 2));
                    minResolution = data[pos + 6];
                    maxResolution = data[pos + 7];
                    trackCount = data[pos + 8];
                    channelConfig = data[pos + 9];
                    totalBandCount = data[pos + 10];
                    baseBandCount = data[pos + 11];
                    stereoBandCount = data[pos + 12];
                    bandsPerHfrGroup = data[pos + 13];
                    msStereo = data[pos + 14];
                    pos += 16;
                }
                else if (c0 == (byte)'d' && c1 == (byte)'e' && c2 == (byte)'c' && c3Blank)
                {
                    if (pos + 12 > headerSize)
                    {
                        break;
                    }

                    frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 4, 2));
                    minResolution = data[pos + 6];
                    maxResolution = data[pos + 7];
                    totalBandCount = data[pos + 8] + 1;
                    baseBandCount = data[pos + 9] + 1;
                    byte trackAndCfg = data[pos + 10];
                    trackCount = (byte)((trackAndCfg >> 4) & 0x0F);
                    channelConfig = (byte)(trackAndCfg & 0x0F);
                    byte decStereoType = data[pos + 11];
                    if (decStereoType == 0)
                    {
                        baseBandCount = totalBandCount;
                        stereoBandCount = 0;
                    }
                    else
                    {
                        stereoBandCount = Math.Max(0, totalBandCount - baseBandCount);
                    }
                    bandsPerHfrGroup = 0;
                    pos += 12;
                }
                else if (c0 == (byte)'v' && c1 == (byte)'b' && c2 == (byte)'r' && c3Blank)
                {
                    if (pos + 8 > headerSize)
                    {
                        break;
                    }

                    vbrMaxFrameSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 4, 2));
                    vbrNoiseLevel = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 6, 2));
                    pos += 8;
                }
                else if (c0 == (byte)'a' && c1 == (byte)'t' && c2 == (byte)'h' && c3Blank)
                {
                    if (pos + 6 > headerSize)
                    {
                        break;
                    }

                    sawAth = true;
                    useAthCurve = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 4, 2)) == 1;
                    pos += 6;
                }
                else if (c0 == (byte)'l' && c1 == (byte)'o' && c2 == (byte)'o' && c3 == (byte)'p')
                {
                    if (pos + 16 > headerSize)
                    {
                        break;
                    }

                    loopStartFrame = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
                    loopEndFrame = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 8, 4));
                    preLoopSamples = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 12, 2));
                    postLoopSamples = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 14, 2));
                    hasLoop = loopEndFrame >= loopStartFrame;
                    pos += 16;
                }
                else if (c0 == (byte)'c' && c1 == (byte)'i' && c2 == (byte)'p' && c3 == (byte)'h')
                {
                    if (pos + 6 > headerSize)
                    {
                        break;
                    }

                    cipherType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 4, 2));
                    pos += 6;
                }
                else if (c0 == (byte)'r' && c1 == (byte)'v' && c2 == (byte)'a' && c3Blank)
                {
                    if (pos + 8 > headerSize)
                    {
                        break;
                    }

                    rvaVolume = BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos + 4, 4));
                    pos += 8;
                }
                else if (c0 == (byte)'c' && c1 == (byte)'o' && c2 == (byte)'m' && c3 == (byte)'m')
                {
                    if (pos + 5 > headerSize)
                    {
                        break;
                    }

                    byte len = data[pos + 4];
                    if (pos + 5 + len > headerSize)
                    {
                        break;
                    }

                    if (len > 0)
                    {
                        ReadOnlySpan<byte> textSpan = data.Slice(pos + 5, len);
                        int nullPos = textSpan.IndexOf((byte)0);
                        if (nullPos >= 0)
                        {
                            textSpan = textSpan.Slice(0, nullPos);
                        }

                        comment = Encoding.UTF8.GetString(textSpan);
                    }

                    pos += 5 + len;
                }
                else if (c0 == (byte)'p' && c1 == (byte)'a' && c2 == (byte)'d' && c3Blank)
                {
                    break;
                }
                else
                {
                    break;
                }
            }

            if (!sawFmt)
            {
                diagnostic = "CRI HCA header is missing required 'fmt ' chunk.";
                return false;
            }

            if (!sawAth && version < 0x0200)
            {
                useAthCurve = true;
            }

            if (trackCount == 0)
            {
                trackCount = 1;
            }

            long rawSamples = (long)frameCount * 1024L - encoderDelay - encoderPadding;
            long sampleCount = Math.Max(0L, rawSamples);

            uint loopStartSample = 0;
            uint loopEndSample = 0;
            if (hasLoop)
            {
                long start = (long)loopStartFrame * 1024L + preLoopSamples - encoderDelay;
                long end = ((long)loopEndFrame + 1L) * 1024L - postLoopSamples - encoderDelay;
                start = Math.Clamp(start, 0L, sampleCount);
                end = Math.Clamp(end, start, sampleCount);
                loopStartSample = (uint)Math.Min(start, uint.MaxValue);
                loopEndSample = (uint)Math.Min(end, uint.MaxValue);
                hasLoop = loopEndSample > loopStartSample;
            }

            header = new CriHcaHeader
            {
                VersionMajor = (version >> 8) & 0xFF,
                VersionMinor = version & 0xFF,
                HeaderSize = headerSize,
                Channels = channels,
                SampleRate = sampleRate,
                FrameCount = frameCount,
                EncoderDelay = encoderDelay,
                EncoderPadding = encoderPadding,
                SampleCount = sampleCount,
                FrameSize = frameSize,
                MinResolution = minResolution,
                MaxResolution = maxResolution,
                TrackCount = trackCount,
                ChannelConfig = channelConfig,
                TotalBandCount = totalBandCount,
                BaseBandCount = baseBandCount,
                StereoBandCount = stereoBandCount,
                BandsPerHfrGroup = bandsPerHfrGroup,
                MsStereo = msStereo,
                UseAthCurve = useAthCurve,
                VbrMaxFrameSize = vbrMaxFrameSize,
                VbrNoiseLevel = vbrNoiseLevel,
                RvaVolume = rvaVolume,
                HeaderCrcValid = headerCrcValid,
                HasLoop = hasLoop,
                LoopStartSample = loopStartSample,
                LoopEndSample = loopEndSample,
                CipherType = cipherType,
                HasMaskedHeader = hasMaskedHeader,
                HasAwbSubkey = awbSubkey != 0,
                Comment = comment
            };

            return true;
        }
    }
}
