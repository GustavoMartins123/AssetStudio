#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Multimedia;

namespace AssetStudio.Multimedia
{
    public readonly record struct AudioSmplLoopInfo(
        uint LoopStartFrame,
        uint LoopEndFrame,
        uint PlayCount = 0,
        uint MidiUnityNote = 60);

    public interface IAudioPcmStream : IDisposable
    {
        int SampleRate { get; }
        int Channels { get; }
        long TotalFrames { get; }
        long PositionFrames { get; }
        bool CanSeek { get; }
        bool HasLoop { get; }
        long LoopStartFrame { get; }
        long LoopEndFrame { get; }
        int ReadFrames(Span<short> interleavedPcm16);
        bool TrySeekFrame(long frameIndex);
    }

    public static class AudioPcmStreamExtensions
    {
        private const int DefaultChunkFrames = 8192;
        private const int WavHeaderSize = 44;
        private const int SmplPayloadSize = 60;
        private const int SmplChunkTotalSize = 8 + SmplPayloadSize;

        public static long WriteToWavStream(
            this IAudioPcmStream pcmStream,
            Stream seekableOutput,
            AudioSmplLoopInfo? loopInfo = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(pcmStream);
            ArgumentNullException.ThrowIfNull(seekableOutput);

            if (!seekableOutput.CanWrite)
            {
                throw new ArgumentException("Output stream must be writable.", nameof(seekableOutput));
            }

            if (!seekableOutput.CanSeek)
            {
                throw new ArgumentException("Output stream must be seekable to patch the RIFF/WAVE header.", nameof(seekableOutput));
            }

            int sampleRate = pcmStream.SampleRate;
            int channels = pcmStream.Channels;
            if (sampleRate <= 0)
            {
                throw new InvalidOperationException($"Invalid PCM sample rate: {sampleRate}.");
            }

            if (channels <= 0)
            {
                throw new InvalidOperationException($"Invalid PCM channel count: {channels}.");
            }

            long riffStartOffset = seekableOutput.Position;
            Span<byte> header = stackalloc byte[WavHeaderSize];
            WriteWavHeader(header, sampleRate, channels, dataLength: 0, riffPayloadLength: 36);
            seekableOutput.Write(header);

            int samplesPerChunk = checked(DefaultChunkFrames * channels);
            short[] sampleBuffer = ArrayPool<short>.Shared.Rent(samplesPerChunk);
            byte[] byteBuffer = ArrayPool<byte>.Shared.Rent(checked(samplesPerChunk * sizeof(short)));
            long totalFramesWritten = 0;
            long dataBytesWritten = 0;

            try
            {
                Span<short> sampleSpan = sampleBuffer.AsSpan(0, samplesPerChunk);

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int framesRead = pcmStream.ReadFrames(sampleSpan);
                    if (framesRead <= 0)
                    {
                        break;
                    }

                    int samplesRead = checked(framesRead * channels);
                    int bytesToWrite = checked(samplesRead * sizeof(short));
                    long nextDataBytes = dataBytesWritten + bytesToWrite;
                    long trailingBytes = loopInfo.HasValue ? SmplChunkTotalSize + (nextDataBytes & 1L) : 0L;
                    if ((ulong)nextDataBytes + 36UL + (ulong)trailingBytes > uint.MaxValue)
                    {
                        throw new InvalidOperationException("WAV output exceeds the standard 32-bit RIFF size ceiling.");
                    }

                    if (BitConverter.IsLittleEndian)
                    {
                        MemoryMarshal.AsBytes(sampleSpan.Slice(0, samplesRead)).CopyTo(byteBuffer.AsSpan(0, bytesToWrite));
                    }
                    else
                    {
                        Span<byte> dest = byteBuffer.AsSpan(0, bytesToWrite);
                        for (int i = 0; i < samplesRead; i++)
                        {
                            BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * 2, 2), sampleSpan[i]);
                        }
                    }

                    seekableOutput.Write(byteBuffer, 0, bytesToWrite);
                    totalFramesWritten += framesRead;
                    dataBytesWritten = nextDataBytes;
                }

                if (loopInfo.HasValue)
                {
                    if ((dataBytesWritten & 1L) != 0)
                    {
                        seekableOutput.WriteByte(0);
                    }

                    Span<byte> smplChunk = stackalloc byte[SmplChunkTotalSize];
                    WriteSmplChunk(smplChunk, loopInfo.Value, sampleRate);
                    seekableOutput.Write(smplChunk);
                }

                long endPosition = seekableOutput.Position;
                long riffPayloadLength = endPosition - riffStartOffset - 8;
                if ((ulong)riffPayloadLength > uint.MaxValue || (ulong)dataBytesWritten > uint.MaxValue)
                {
                    throw new InvalidOperationException("WAV output exceeds the standard 32-bit RIFF size ceiling.");
                }

                WriteWavHeader(header, sampleRate, channels, (uint)dataBytesWritten, (uint)riffPayloadLength);
                seekableOutput.Position = riffStartOffset;
                seekableOutput.Write(header);
                seekableOutput.Position = endPosition;

                return totalFramesWritten;
            }
            finally
            {
                ArrayPool<short>.Shared.Return(sampleBuffer);
                ArrayPool<byte>.Shared.Return(byteBuffer);
            }
        }

        private static void WriteWavHeader(
            Span<byte> destination,
            int sampleRate,
            int channels,
            uint dataLength,
            uint riffPayloadLength)
        {
            long blockAlign = (long)channels * 2L;
            long byteRate = sampleRate * blockAlign;

            destination[0] = (byte)'R';
            destination[1] = (byte)'I';
            destination[2] = (byte)'F';
            destination[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), riffPayloadLength);
            destination[8] = (byte)'W';
            destination[9] = (byte)'A';
            destination[10] = (byte)'V';
            destination[11] = (byte)'E';
            destination[12] = (byte)'f';
            destination[13] = (byte)'m';
            destination[14] = (byte)'t';
            destination[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(22, 2), checked((ushort)channels));
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(24, 4), checked((uint)sampleRate));
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(28, 4), (uint)Math.Min(byteRate, uint.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(32, 2), checked((ushort)blockAlign));
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(34, 2), 16);
            destination[36] = (byte)'d';
            destination[37] = (byte)'a';
            destination[38] = (byte)'t';
            destination[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(40, 4), dataLength);
        }

        private static void WriteSmplChunk(Span<byte> destination, AudioSmplLoopInfo loopInfo, int sampleRate)
        {
            destination[0] = (byte)'s';
            destination[1] = (byte)'m';
            destination[2] = (byte)'p';
            destination[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), SmplPayloadSize);

            uint samplePeriodNs = sampleRate > 0
                ? (uint)Math.Clamp((long)Math.Round(1_000_000_000.0 / sampleRate), 1L, uint.MaxValue)
                : 22676u;

            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(20, 4), loopInfo.MidiUnityNote);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(24, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(28, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(32, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(40, 4), 0u);

            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(44, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(48, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(52, 4), loopInfo.LoopStartFrame);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(56, 4), loopInfo.LoopEndFrame);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(60, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(64, 4), loopInfo.PlayCount);
        }
    }
}

namespace AssetStudio.ExternalMiddleware
{
    public interface IExternalStreamingAudioDecoder
    {
        bool TryOpenPcmStream(
            ExternalDiscoveryInput input,
            ExternalStreamDescriptor stream,
            ExternalDecodeOptions? options,
            out IAudioPcmStream? pcmStream,
            out IReadOnlyList<ExternalDiagnostic> diagnostics,
            out string? errorMessage,
            CancellationToken cancellationToken = default);
    }
}
