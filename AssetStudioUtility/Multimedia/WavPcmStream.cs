#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace AssetStudio.Multimedia
{
    public sealed class WavPcmStream : IAudioPcmStream
    {
        private const ushort FormatTagPcm = 1;
        private const ushort FormatTagIeeeFloat = 3;
        private const ushort FormatTagExtensible = 0xFFFE;
        private const int DefaultScratchBytes = 65536;

        private static readonly Guid SubFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly long _dataOffset;
        private readonly long _totalFrames;
        private readonly int _sourceChannels;
        private readonly int _outputChannels;
        private readonly int _sampleRate;
        private readonly int _bytesPerSample;
        private readonly int _blockAlign;
        private readonly bool _isFloat;
        private readonly bool _downmixToStereo;
        private readonly bool _hasLoop;
        private readonly long _loopStartFrame;
        private readonly long _loopEndFrame;

        private byte[]? _scratchBuffer;
        private long _positionFrames;
        private bool _disposed;

        private WavPcmStream(
            Stream stream,
            bool leaveOpen,
            long dataOffset,
            long totalFrames,
            int sourceChannels,
            int outputChannels,
            int sampleRate,
            int bytesPerSample,
            int blockAlign,
            bool isFloat,
            bool downmixToStereo,
            bool hasLoop,
            long loopStartFrame,
            long loopEndFrame)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _dataOffset = dataOffset;
            _totalFrames = totalFrames;
            _sourceChannels = sourceChannels;
            _outputChannels = outputChannels;
            _sampleRate = sampleRate;
            _bytesPerSample = bytesPerSample;
            _blockAlign = blockAlign;
            _isFloat = isFloat;
            _downmixToStereo = downmixToStereo;
            _hasLoop = hasLoop;
            _loopStartFrame = loopStartFrame;
            _loopEndFrame = loopEndFrame;
            _scratchBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(DefaultScratchBytes, blockAlign));
        }

        public int SampleRate => _sampleRate;
        public int Channels => _outputChannels;
        public long TotalFrames => _totalFrames;
        public long PositionFrames => _positionFrames;
        public bool CanSeek => !_disposed && _stream.CanSeek;
        public bool HasLoop => _hasLoop;
        public long LoopStartFrame => _loopStartFrame;
        public long LoopEndFrame => _loopEndFrame;

        public static bool TryOpenFile(
            string filePath,
            out WavPcmStream? pcmStream,
            out string? error,
            bool downmixToStereo = false)
        {
            pcmStream = null;
            error = null;

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "File path cannot be empty.";
                return false;
            }

            if (!File.Exists(filePath))
            {
                error = $"WAV file not found: {filePath}";
                return false;
            }

            FileStream? fs = null;
            try
            {
                fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 65536,
                    FileOptions.RandomAccess);
                if (TryOpen(fs, leaveOpen: false, out pcmStream, out error, downmixToStereo))
                {
                    fs = null;
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                fs?.Dispose();
            }
        }

        public static bool TryOpen(
            Stream stream,
            bool leaveOpen,
            out WavPcmStream? pcmStream,
            out string? error,
            bool downmixToStereo = false)
        {
            pcmStream = null;
            error = null;

            if (stream == null)
            {
                error = "Stream cannot be null.";
                return false;
            }

            if (!stream.CanRead || !stream.CanSeek)
            {
                error = "WAV stream must be readable and seekable.";
                if (!leaveOpen)
                {
                    stream.Dispose();
                }

                return false;
            }

            try
            {
                long startOffset = stream.Position;
                long streamLength = stream.Length;
                if (streamLength - startOffset < 12)
                {
                    return FailOpen(stream, leaveOpen, "Stream is too short to be a RIFF/WAVE header.", out error);
                }

                Span<byte> riffHeader = stackalloc byte[12];
                if (!ReadExact(stream, riffHeader))
                {
                    return FailOpen(stream, leaveOpen, "Failed to read RIFF/WAVE header.", out error);
                }

                if (riffHeader[0] != (byte)'R'
                    || riffHeader[1] != (byte)'I'
                    || riffHeader[2] != (byte)'F'
                    || riffHeader[3] != (byte)'F'
                    || riffHeader[8] != (byte)'W'
                    || riffHeader[9] != (byte)'A'
                    || riffHeader[10] != (byte)'V'
                    || riffHeader[11] != (byte)'E')
                {
                    return FailOpen(stream, leaveOpen, "Stream is not a valid RIFF/WAVE file.", out error);
                }

                uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(riffHeader.Slice(4, 4));
                long containerEnd = streamLength;
                if (riffSize >= 4)
                {
                    long declaredEnd = startOffset + 8L + riffSize;
                    if (declaredEnd > startOffset + 12 && declaredEnd < containerEnd)
                    {
                        containerEnd = declaredEnd;
                    }
                }

                bool hasFmt = false;
                bool isFloat = false;
                int sourceChannels = 0;
                int sampleRate = 0;
                int blockAlign = 0;
                int bytesPerSample = 0;

                long dataOffset = -1;
                long dataLength = 0;
                bool hasLoop = false;
                long loopStartFrame = 0;
                long loopEndFrame = 0;

                Span<byte> chunkHeader = stackalloc byte[8];
                byte[]? metaScratch = ArrayPool<byte>.Shared.Rent(128);
                try
                {
                    long pos = startOffset + 12;
                    while (pos + 8 <= containerEnd)
                    {
                        stream.Seek(pos, SeekOrigin.Begin);
                        if (!ReadExact(stream, chunkHeader))
                        {
                            break;
                        }

                        uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(0, 4));
                        uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
                        long payloadOffset = pos + 8;
                        long available = containerEnd - payloadOffset;
                        if (available < 0)
                        {
                            break;
                        }

                        if (chunkId == 0x20746D66u)
                        {
                            int toRead = (int)Math.Min(Math.Min(chunkSize, available), 128L);
                            if (toRead < 16 || !ReadExact(stream, metaScratch.AsSpan(0, toRead)))
                            {
                                return FailOpen(stream, leaveOpen, "Invalid or truncated WAV fmt chunk.", out error);
                            }

                            if (!TryParseFmtChunk(
                                    metaScratch.AsSpan(0, toRead),
                                    out sourceChannels,
                                    out sampleRate,
                                    out blockAlign,
                                    out bytesPerSample,
                                    out isFloat,
                                    out string? fmtError))
                            {
                                return FailOpen(stream, leaveOpen, fmtError ?? "Unsupported WAV format.", out error);
                            }

                            hasFmt = true;
                        }
                        else if (chunkId == 0x61746164u)
                        {
                            dataOffset = payloadOffset;
                            dataLength = Math.Min((long)chunkSize, available);
                        }
                        else if (chunkId == 0x6C706D73u && available >= 60 && chunkSize >= 60)
                        {
                            if (ReadExact(stream, metaScratch.AsSpan(0, 60)))
                            {
                                uint numLoops = BinaryPrimitives.ReadUInt32LittleEndian(metaScratch.AsSpan(28, 4));
                                if (numLoops > 0)
                                {
                                    hasLoop = true;
                                    loopStartFrame = BinaryPrimitives.ReadUInt32LittleEndian(metaScratch.AsSpan(44, 4));
                                    loopEndFrame = BinaryPrimitives.ReadUInt32LittleEndian(metaScratch.AsSpan(48, 4));
                                }
                            }
                        }

                        long nextPos = payloadOffset + chunkSize + (chunkSize & 1u);
                        if (nextPos <= pos || nextPos > containerEnd)
                        {
                            break;
                        }

                        pos = nextPos;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(metaScratch);
                }

                if (!hasFmt)
                {
                    return FailOpen(stream, leaveOpen, "WAV file is missing a fmt chunk.", out error);
                }

                if (dataOffset < 0 || dataLength <= 0)
                {
                    return FailOpen(stream, leaveOpen, "WAV file is missing a non-empty data chunk.", out error);
                }

                long totalFrames = dataLength / blockAlign;
                if (totalFrames <= 0)
                {
                    return FailOpen(stream, leaveOpen, "WAV data chunk contains zero complete audio frames.", out error);
                }

                if (hasLoop)
                {
                    if (loopStartFrame < 0 || loopStartFrame >= totalFrames || loopEndFrame < loopStartFrame)
                    {
                        hasLoop = false;
                        loopStartFrame = 0;
                        loopEndFrame = 0;
                    }
                    else if (loopEndFrame >= totalFrames)
                    {
                        loopEndFrame = totalFrames - 1;
                    }
                }

                int outputChannels = downmixToStereo && sourceChannels > 2 ? 2 : sourceChannels;
                stream.Seek(dataOffset, SeekOrigin.Begin);

                pcmStream = new WavPcmStream(
                    stream,
                    leaveOpen,
                    dataOffset,
                    totalFrames,
                    sourceChannels,
                    outputChannels,
                    sampleRate,
                    bytesPerSample,
                    blockAlign,
                    isFloat,
                    downmixToStereo && sourceChannels > 2,
                    hasLoop,
                    loopStartFrame,
                    loopEndFrame);
                return true;
            }
            catch (Exception ex)
            {
                return FailOpen(stream, leaveOpen, ex.Message, out error);
            }
        }

        public int ReadFrames(Span<short> interleavedPcm16)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int maxFrames = interleavedPcm16.Length / _outputChannels;
            if (maxFrames <= 0 || _positionFrames >= _totalFrames)
            {
                return 0;
            }

            long remainingFrames = _totalFrames - _positionFrames;
            int framesTarget = (int)Math.Min(maxFrames, remainingFrames);
            byte[] scratch = _scratchBuffer!;
            int maxScratchFrames = Math.Max(1, scratch.Length / _blockAlign);
            int totalFramesRead = 0;

            while (totalFramesRead < framesTarget)
            {
                int chunkFrames = Math.Min(framesTarget - totalFramesRead, maxScratchFrames);
                int bytesToRead = chunkFrames * _blockAlign;
                int bytesRead = ReadAvailable(scratch.AsSpan(0, bytesToRead));
                int framesRead = bytesRead / _blockAlign;
                if (framesRead <= 0)
                {
                    break;
                }

                ConvertFrames(
                    scratch.AsSpan(0, framesRead * _blockAlign),
                    framesRead,
                    interleavedPcm16.Slice(totalFramesRead * _outputChannels, framesRead * _outputChannels));

                totalFramesRead += framesRead;
                _positionFrames += framesRead;

                if (bytesRead < bytesToRead)
                {
                    break;
                }
            }

            return totalFramesRead;
        }

        public bool TrySeekFrame(long frameIndex)
        {
            if (_disposed || !_stream.CanSeek || frameIndex < 0)
            {
                return false;
            }

            long clampedFrame = Math.Min(frameIndex, _totalFrames);
            long byteOffset = checked(_dataOffset + clampedFrame * _blockAlign);
            _stream.Seek(byteOffset, SeekOrigin.Begin);
            _positionFrames = clampedFrame;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            byte[]? scratch = _scratchBuffer;
            _scratchBuffer = null;
            if (scratch != null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }

            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }

        private void ConvertFrames(ReadOnlySpan<byte> source, int frameCount, Span<short> destination)
        {
            int packedFrameBytes = _sourceChannels * _bytesPerSample;
            bool isTightlyPacked = _blockAlign == packedFrameBytes;

            if (!_downmixToStereo && isTightlyPacked && !_isFloat && _bytesPerSample == 2 && BitConverter.IsLittleEndian)
            {
                int sampleCount = frameCount * _sourceChannels;
                source.Slice(0, sampleCount * 2).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(destination.Slice(0, sampleCount)));
                return;
            }

            if (!_downmixToStereo)
            {
                if (isTightlyPacked)
                {
                    int sampleCount = frameCount * _sourceChannels;
                    for (int i = 0; i < sampleCount; i++)
                    {
                        destination[i] = DecodeSampleToInt16(source.Slice(i * _bytesPerSample, _bytesPerSample));
                    }
                }
                else
                {
                    int dstIndex = 0;
                    for (int f = 0; f < frameCount; f++)
                    {
                        int frameOffset = f * _blockAlign;
                        for (int ch = 0; ch < _sourceChannels; ch++)
                        {
                            destination[dstIndex++] = DecodeSampleToInt16(source.Slice(frameOffset + ch * _bytesPerSample, _bytesPerSample));
                        }
                    }
                }

                return;
            }

            float leftNorm = ComputeDownmixNormalization(_sourceChannels, isLeft: true);
            float rightNorm = ComputeDownmixNormalization(_sourceChannels, isLeft: false);
            for (int f = 0; f < frameCount; f++)
            {
                int frameOffset = f * _blockAlign;
                float left = 0f;
                float right = 0f;

                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    float sample = DecodeSampleToFloat(source.Slice(frameOffset + ch * _bytesPerSample, _bytesPerSample));
                    if (ch == 0)
                    {
                        left += sample;
                    }
                    else if (ch == 1)
                    {
                        right += sample;
                    }
                    else if (ch == 2 && _sourceChannels != 4)
                    {
                        left += sample * 0.70710677f;
                        right += sample * 0.70710677f;
                    }
                    else if (ch == 3 && _sourceChannels >= 5)
                    {
                        continue;
                    }
                    else if ((ch & 1) == 0)
                    {
                        left += sample * 0.70710677f;
                    }
                    else
                    {
                        right += sample * 0.70710677f;
                    }
                }

                destination[f * 2] = FloatToInt16(left * leftNorm);
                destination[f * 2 + 1] = FloatToInt16(right * rightNorm);
            }
        }

        private static float ComputeDownmixNormalization(int channels, bool isLeft)
        {
            float weightSum = 1f;
            for (int ch = 2; ch < channels; ch++)
            {
                if (ch == 2 && channels != 4)
                {
                    weightSum += 0.70710677f;
                }
                else if (ch == 3 && channels >= 5)
                {
                    continue;
                }
                else if (isLeft && (ch & 1) == 0)
                {
                    weightSum += 0.70710677f;
                }
                else if (!isLeft && (ch & 1) == 1)
                {
                    weightSum += 0.70710677f;
                }
            }

            return weightSum > 1f ? 1f / weightSum : 1f;
        }

        private short DecodeSampleToInt16(ReadOnlySpan<byte> sample)
        {
            if (_isFloat)
            {
                return FloatToInt16(DecodeFloat(sample));
            }

            return _bytesPerSample switch
            {
                1 => (short)((sample[0] - 128) << 8),
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample),
                3 => (short)(sample[1] | (sample[2] << 8)),
                4 => (short)(BinaryPrimitives.ReadInt32LittleEndian(sample) >> 16),
                _ => 0
            };
        }

        private float DecodeSampleToFloat(ReadOnlySpan<byte> sample)
        {
            if (_isFloat)
            {
                return DecodeFloat(sample);
            }

            return _bytesPerSample switch
            {
                1 => (sample[0] - 128) / 128f,
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => (((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) >> 8) / 8388608f,
                4 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
                _ => 0f
            };
        }

        private float DecodeFloat(ReadOnlySpan<byte> sample)
        {
            if (_bytesPerSample == 4)
            {
                return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(sample));
            }

            if (_bytesPerSample == 8)
            {
                return (float)BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(sample));
            }

            return 0f;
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

        private int ReadAvailable(Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = _stream.Read(buffer.Slice(totalRead));
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            return totalRead;
        }

        private static bool ReadExact(Stream stream, Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(totalRead));
                if (read <= 0)
                {
                    return false;
                }

                totalRead += read;
            }

            return true;
        }

        private static bool TryParseFmtChunk(
            ReadOnlySpan<byte> fmt,
            out int channels,
            out int sampleRate,
            out int blockAlign,
            out int bytesPerSample,
            out bool isFloat,
            out string? error)
        {
            channels = 0;
            sampleRate = 0;
            blockAlign = 0;
            bytesPerSample = 0;
            isFloat = false;
            error = null;

            ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(0, 2));
            channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(2, 2));
            sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.Slice(4, 4));
            blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(12, 2));
            int bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(14, 2));

            if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
            {
                error = $"Invalid WAV fmt parameters (channels={channels}, rate={sampleRate}, bits={bitsPerSample}).";
                return false;
            }

            if (formatTag == FormatTagPcm)
            {
                isFloat = false;
            }
            else if (formatTag == FormatTagIeeeFloat)
            {
                isFloat = true;
            }
            else if (formatTag == FormatTagExtensible)
            {
                if (fmt.Length < 40)
                {
                    error = "WAV WAVE_FORMAT_EXTENSIBLE fmt chunk is truncated.";
                    return false;
                }

                ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(16, 2));
                if (cbSize < 22)
                {
                    error = "WAV WAVE_FORMAT_EXTENSIBLE extension size is too small.";
                    return false;
                }

                var subFormat = new Guid(fmt.Slice(24, 16));
                if (subFormat == SubFormatPcm)
                {
                    isFloat = false;
                }
                else if (subFormat == SubFormatIeeeFloat)
                {
                    isFloat = true;
                }
                else
                {
                    error = $"Unsupported WAV extensible subformat GUID: {subFormat}.";
                    return false;
                }
            }
            else
            {
                error = $"Unsupported WAV format tag: 0x{formatTag:X4}.";
                return false;
            }

            if (bitsPerSample % 8 != 0)
            {
                error = $"Unsupported WAV bit depth (not byte-aligned): {bitsPerSample}-bit {(isFloat ? "float" : "PCM")}.";
                return false;
            }

            bytesPerSample = bitsPerSample / 8;
            bool supportedDepth = isFloat
                ? bytesPerSample is 4 or 8
                : bytesPerSample is 1 or 2 or 3 or 4;
            if (!supportedDepth)
            {
                error = $"Unsupported WAV bit depth: {bitsPerSample}-bit {(isFloat ? "float" : "PCM")}.";
                return false;
            }

            int expectedBlockAlign = checked(channels * bytesPerSample);
            if (blockAlign < expectedBlockAlign)
            {
                blockAlign = expectedBlockAlign;
            }

            return true;
        }

        private static bool FailOpen(Stream stream, bool leaveOpen, string message, out string? error)
        {
            error = message;
            if (!leaveOpen)
            {
                stream.Dispose();
            }

            return false;
        }
    }
}
