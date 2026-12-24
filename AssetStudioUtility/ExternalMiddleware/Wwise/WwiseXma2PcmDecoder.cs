#nullable enable
using FFmpeg.AutoGen;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public sealed class WwiseXma2PcmDecodeResult
    {
        public bool Success { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; } = 16;
        public long DecodedSamplesPerChannel { get; init; }
        public long BytesWritten { get; init; }
        public int PacketsDecoded { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public bool SmplChunkWritten { get; init; }
        public WwiseXma2Info? Info { get; init; }
        public string? Diagnostic { get; init; }
    }

    /// <summary>
    /// Streaming PCM16 WAV decoder for Wwise XMA / XMA2 WEMs (format tags 0x0165 and 0x0166,
    /// little-endian RIFF and big-endian RIFX). Strictly validates 2048-byte XMA2 packet headers
    /// and 15-bit frame bit-length headers before streaming packets into FFmpeg's XMA2 decoder,
    /// failing closed on corrupt, truncated, or zero-filled placeholder packets.
    /// </summary>
    public static unsafe class WwiseXma2PcmDecoder
    {
        private const int MinValidXmaFrameBits = 16;
        private const int XmaFrameEndMarker = 0x7FFF;

        private static int _availabilityChecked;
        private static bool _decoderAvailable;

        public static bool IsDecoderAvailable
        {
            get
            {
                if (Volatile.Read(ref _availabilityChecked) == 0)
                {
                    bool available = false;
                    try
                    {
                        FFmpegRuntime.Initialize();
                        available = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_XMA2) != null;
                    }
                    catch
                    {
                        available = false;
                    }

                    _decoderAvailable = available;
                    Volatile.Write(ref _availabilityChecked, 1);
                }

                return _decoderAvailable;
            }
        }

        /// <summary>
        /// Validates that an XMA2 2048-byte packet's bitstream starts with a non-zero, in-bounds 15-bit
        /// XMA2 frame length header (fail-closed check rejecting zero-filled or truncated packets).
        /// </summary>
        public static bool ValidatePacketFrameBitstream(
            ReadOnlySpan<byte> packet2048,
            int packetIndex,
            long totalRemainingStreamBits,
            out int firstFrameBitLength,
            out string? error)
        {
            firstFrameBitLength = 0;
            error = null;

            if (packet2048.Length < WwiseXma2Extractor.PacketSizeBytes)
            {
                error = $"XMA2 packet {packetIndex} is truncated ({packet2048.Length} < {WwiseXma2Extractor.PacketSizeBytes} bytes).";
                return false;
            }

            var hdr = WwiseXma2Extractor.ParsePacketHeader(packet2048.Slice(0, 4), packetIndex, 0L);
            if (!hdr.HasValidHeader)
            {
                error = $"XMA2 packet {packetIndex} has an invalid 4-byte packet header.";
                return false;
            }

            if (hdr.FrameCount == 0 || hdr.FrameOffsetInBits == WwiseXma2Extractor.NoFrameStartOffsetBits)
            {
                return true;
            }

            int bitPos = 32 + hdr.FrameOffsetInBits;
            if (bitPos + 15 > WwiseXma2Extractor.PacketSizeBytes * 8)
            {
                error = $"XMA2 packet {packetIndex} first frame offset ({hdr.FrameOffsetInBits} bits) points past packet boundary.";
                return false;
            }

            int frameLenBits = ReadBitsMsb(packet2048, bitPos, 15);
            if (frameLenBits == XmaFrameEndMarker)
            {
                error = $"XMA2 packet {packetIndex} declares {hdr.FrameCount} frame(s) but immediately starts with end-of-packet marker 0x7FFF.";
                return false;
            }

            if (frameLenBits < MinValidXmaFrameBits)
            {
                error = $"XMA2 packet {packetIndex} declares an invalid frame bit length ({frameLenBits} bits).";
                return false;
            }

            if (totalRemainingStreamBits > 0 && frameLenBits > totalRemainingStreamBits)
            {
                error = $"XMA2 packet {packetIndex} frame bit length ({frameLenBits} bits) exceeds remaining stream bits ({totalRemainingStreamBits}).";
                return false;
            }

            firstFrameBitLength = frameLenBits;
            return true;
        }

        /// <summary>
        /// Fast O(packet) check determining whether an XMA/XMA2 WEM contains a valid decodable frame bitstream
        /// and FFmpeg XMA2 decoder support is present. Rejects zero-filled/placeholder packets.
        /// </summary>
        public static bool HasDecodableFrameBitstream(
            Stream wemStream,
            WwiseXma2Info info,
            out string? diagnostic)
        {
            diagnostic = null;
            if (info == null || !info.IsValid || info.DataLength < WwiseXma2Extractor.PacketSizeBytes)
            {
                diagnostic = info?.Diagnostic ?? "XMA/XMA2 WEM header or payload is invalid.";
                return false;
            }

            if (!IsDecoderAvailable)
            {
                diagnostic = "FFmpeg XMA2 decoder is not available in this runtime.";
                return false;
            }

            if (info.Channels < 1 || info.Channels > 8 || info.SampleRate <= 0)
            {
                diagnostic = $"XMA/XMA2 audio format ({info.Channels} ch, {info.SampleRate} Hz) is outside supported range.";
                return false;
            }

            if (info.TotalPackets <= 0 || info.ValidPackets <= 0 || info.TotalFramesDeclared <= 0)
            {
                diagnostic = "XMA/XMA2 stream contains no valid packet frames.";
                return false;
            }

            byte[] pktBuf = ArrayPool<byte>.Shared.Rent(WwiseXma2Extractor.PacketSizeBytes);
            try
            {
                int packetsToProbe = Math.Min(info.TotalPackets, Math.Max(4, info.NumStreams * 2));
                bool foundValidFrame = false;
                for (int p = 0; p < packetsToProbe; p++)
                {
                    long pktOff = info.DataOffset + (long)p * WwiseXma2Extractor.PacketSizeBytes;
                    wemStream.Position = pktOff;
                    if (!TryReadExact(wemStream, pktBuf.AsSpan(0, WwiseXma2Extractor.PacketSizeBytes)))
                    {
                        diagnostic = $"XMA2 packet {p} is truncated.";
                        return false;
                    }

                    long remainingPayloadBits = (long)(info.TotalPackets - p) * WwiseXma2Extractor.PacketPayloadBits;
                    if (!ValidatePacketFrameBitstream(
                        pktBuf.AsSpan(0, WwiseXma2Extractor.PacketSizeBytes),
                        p,
                        remainingPayloadBits,
                        out int firstLen,
                        out string? pktErr))
                    {
                        diagnostic = pktErr;
                        return false;
                    }

                    if (firstLen >= MinValidXmaFrameBits)
                    {
                        foundValidFrame = true;
                        break;
                    }
                }

                if (!foundValidFrame)
                {
                    diagnostic = "XMA/XMA2 stream contains no valid non-empty audio frames.";
                    return false;
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pktBuf);
            }
        }

        public static WwiseXma2PcmDecodeResult DecodeToWav(
            ReadOnlySpan<byte> wemBytes,
            out byte[] wavBytes,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            using var src = new MemoryStream(wemBytes.ToArray(), writable: false);
            using var dst = new MemoryStream();
            var res = DecodeToWavStream(src, dst, maxDurationSeconds, maxOutputBytes, embedSmplLoopChunk, cancellationToken);
            wavBytes = res.Success ? dst.ToArray() : Array.Empty<byte>();
            return res;
        }

        public static WwiseXma2PcmDecodeResult DecodeToWavStream(
            Stream wemStream,
            Stream outputWavStream,
            double? maxDurationSeconds = null,
            long? maxOutputBytes = null,
            bool embedSmplLoopChunk = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(wemStream);
            ArgumentNullException.ThrowIfNull(outputWavStream);

            if (!wemStream.CanRead || !wemStream.CanSeek)
            {
                return Fail("Wwise XMA2 PCM decoder requires a readable and seekable input stream.");
            }

            if (!outputWavStream.CanWrite || !outputWavStream.CanSeek)
            {
                return Fail("Wwise XMA2 PCM decoder requires a writable and seekable output stream.");
            }

            var info = WwiseXma2Extractor.Inspect(wemStream, cancellationToken);
            if (!info.IsValid || info.DataLength <= 0)
            {
                return Fail(info.Diagnostic ?? "Input is not a valid Wwise XMA/XMA2 WEM.", info);
            }

            if ((info.DataLength % WwiseXma2Extractor.PacketSizeBytes) != 0)
            {
                return Fail($"Wwise XMA/XMA2 data payload ({info.DataLength} bytes) is not aligned to {WwiseXma2Extractor.PacketSizeBytes}-byte packets.", info);
            }

            if (!HasDecodableFrameBitstream(wemStream, info, out string? preCheckDiag))
            {
                return Fail(preCheckDiag ?? "Wwise XMA/XMA2 bitstream validation failed.", info);
            }

            AVCodecContext* codecContext = null;
            SwrContext* swrContext = null;
            AVPacket* avPacket = null;
            AVFrame* avFrame = null;
            byte* nativePcmBuffer = null;
            int nativePcmCapacitySamples = 0;
            byte[]? packetBuffer = null;
            byte[]? pcmOutBuffer = null;

            try
            {
                FFmpegRuntime.Initialize();

                AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_XMA2);
                if (codec == null)
                {
                    return Fail("FFmpeg XMA2 decoder (AV_CODEC_ID_XMA2) is not available.", info);
                }

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                if (codecContext == null)
                {
                    return Fail("Failed to allocate FFmpeg XMA2 codec context.", info);
                }

                int channels = info.Channels;
                int sampleRate = info.SampleRate;
                codecContext->sample_rate = sampleRate;
                ffmpeg.av_channel_layout_default(&codecContext->ch_layout, channels);
                codecContext->bits_per_coded_sample = 16;
                codecContext->block_align = info.BytesPerBlock >= WwiseXma2Extractor.PacketSizeBytes
                    ? (int)Math.Min(int.MaxValue, info.BytesPerBlock)
                    : WwiseXma2Extractor.PacketSizeBytes;
                codecContext->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;

                byte[] extraData = WwiseXma2Extractor.BuildXma2ExtraData(info);
                codecContext->extradata = (byte*)ffmpeg.av_mallocz((ulong)(extraData.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
                if (codecContext->extradata == null)
                {
                    return Fail("Failed to allocate XMA2WAVEFORMATEX extradata buffer.", info);
                }

                Marshal.Copy(extraData, 0, (IntPtr)codecContext->extradata, extraData.Length);
                codecContext->extradata_size = extraData.Length;

                int openErr = ffmpeg.avcodec_open2(codecContext, codec, null);
                if (openErr < 0)
                {
                    return Fail($"Failed to open FFmpeg XMA2 decoder: {GetFfmpegError(openErr)}", info);
                }

                avPacket = ffmpeg.av_packet_alloc();
                avFrame = ffmpeg.av_frame_alloc();
                if (avPacket == null || avFrame == null)
                {
                    return Fail("Failed to allocate FFmpeg packet/frame for XMA2 decoding.", info);
                }

                long declaredPlayable = info.PlayLength > 0
                    ? info.PlayLength
                    : (info.SamplesEncoded > info.PlayBegin ? info.SamplesEncoded - info.PlayBegin : long.MaxValue);
                long targetSamplesCap = declaredPlayable > 0 ? declaredPlayable : long.MaxValue;
                bool hasUserCap = false;
                bool capWasHit = false;

                if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
                {
                    long durCap = (long)Math.Floor(maxDurationSeconds.Value * sampleRate);
                    if (durCap > 0 && durCap < targetSamplesCap)
                    {
                        targetSamplesCap = durCap;
                        hasUserCap = true;
                    }
                }

                int bytesPerFrame = channels * 2;
                if (maxOutputBytes.HasValue && maxOutputBytes.Value > 128)
                {
                    long byteCap = Math.Max(1L, (maxOutputBytes.Value - 44L - 68L) / bytesPerFrame);
                    if (byteCap < targetSamplesCap)
                    {
                        targetSamplesCap = byteCap;
                        hasUserCap = true;
                    }
                }

                long wavStartPos = outputWavStream.Position;
                bool wavHeaderWritten = false;
                long playBeginRemaining = info.PlayBegin;
                long writtenSamples = 0;
                long writtenPcmBytes = 0;
                int packetsDecoded = 0;

                packetBuffer = ArrayPool<byte>.Shared.Rent(WwiseXma2Extractor.PacketSizeBytes);
                pcmOutBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(16384, 4096 * bytesPerFrame));

                for (int p = 0; p < info.TotalPackets && writtenSamples < targetSamplesCap; p++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long pktOff = info.DataOffset + (long)p * WwiseXma2Extractor.PacketSizeBytes;
                    wemStream.Position = pktOff;
                    if (!TryReadExact(wemStream, packetBuffer.AsSpan(0, WwiseXma2Extractor.PacketSizeBytes)))
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail($"XMA2 packet {p} is truncated.", info);
                    }

                    long remainingPayloadBits = (long)(info.TotalPackets - p) * WwiseXma2Extractor.PacketPayloadBits;
                    if (!ValidatePacketFrameBitstream(
                        packetBuffer.AsSpan(0, WwiseXma2Extractor.PacketSizeBytes),
                        p,
                        remainingPayloadBits,
                        out _,
                        out string? pktErr))
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail(pktErr ?? $"Invalid XMA2 packet {p}.", info);
                    }

                    int newPktErr = ffmpeg.av_new_packet(avPacket, WwiseXma2Extractor.PacketSizeBytes);
                    if (newPktErr < 0)
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail($"Failed to allocate AVPacket: {GetFfmpegError(newPktErr)}", info);
                    }

                    try
                    {
                        Marshal.Copy(packetBuffer, 0, (IntPtr)avPacket->data, WwiseXma2Extractor.PacketSizeBytes);
                        int sendErr = ffmpeg.avcodec_send_packet(codecContext, avPacket);
                        if (sendErr < 0)
                        {
                            TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                            return Fail($"XMA2 packet {p} decode failed: {GetFfmpegError(sendErr)}", info);
                        }
                    }
                    finally
                    {
                        ffmpeg.av_packet_unref(avPacket);
                    }

                    packetsDecoded++;

                    if (!DrainDecodedFrames(
                        codecContext,
                        ref swrContext,
                        avFrame,
                        channels,
                        sampleRate,
                        outputWavStream,
                        wavStartPos,
                        ref wavHeaderWritten,
                        ref playBeginRemaining,
                        targetSamplesCap,
                        ref writtenSamples,
                        ref writtenPcmBytes,
                        ref capWasHit,
                        ref nativePcmBuffer,
                        ref nativePcmCapacitySamples,
                        ref pcmOutBuffer,
                        out string? drainErr,
                        cancellationToken))
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail(drainErr ?? "Failed while draining decoded XMA2 PCM frames.", info);
                    }
                }

                if (writtenSamples < targetSamplesCap)
                {
                    int flushErr = ffmpeg.avcodec_send_packet(codecContext, null);
                    if (flushErr >= 0)
                    {
                        DrainDecodedFrames(
                            codecContext,
                            ref swrContext,
                            avFrame,
                            channels,
                            sampleRate,
                            outputWavStream,
                            wavStartPos,
                            ref wavHeaderWritten,
                            ref playBeginRemaining,
                            targetSamplesCap,
                            ref writtenSamples,
                            ref writtenPcmBytes,
                            ref capWasHit,
                            ref nativePcmBuffer,
                            ref nativePcmCapacitySamples,
                            ref pcmOutBuffer,
                            out _,
                            cancellationToken);
                    }
                }

                if (!wavHeaderWritten || writtenSamples <= 0 || writtenPcmBytes <= 0)
                {
                    TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                    return Fail("Wwise XMA2 stream decoded zero valid PCM samples.", info);
                }

                if (writtenPcmBytes + 36L + 68L > uint.MaxValue)
                {
                    TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                    return Fail("Decoded XMA2 WAV output exceeds 4 GiB RIFF/WAVE limit.", info);
                }

                bool isTruncated = hasUserCap && (capWasHit || (writtenSamples >= targetSamplesCap && packetsDecoded < info.TotalPackets));
                bool smplWritten = false;
                long smplBytes = 0;
                if (embedSmplLoopChunk
                    && !isTruncated
                    && info.HasLoop
                    && info.LoopStartSample.HasValue
                    && info.LoopEndSample.HasValue
                    && info.LoopEndSample.Value > info.LoopStartSample.Value
                    && info.LoopEndSample.Value <= writtenSamples)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteSmplChunk(smplChunk, sampleRate, info.LoopStartSample.Value, info.LoopEndSample.Value);
                    outputWavStream.Write(smplChunk);
                    smplWritten = true;
                    smplBytes = 68;
                }

                long endPos = outputWavStream.Position;
                outputWavStream.Position = wavStartPos;
                Span<byte> finalHdr = stackalloc byte[44];
                WriteWavHeader(finalHdr, sampleRate, channels, (uint)writtenPcmBytes, (uint)(36L + writtenPcmBytes + smplBytes));
                outputWavStream.Write(finalHdr);
                outputWavStream.Position = endPos;

                double duration = (double)writtenSamples / sampleRate;
                return new WwiseXma2PcmDecodeResult
                {
                    Success = true,
                    SampleRate = sampleRate,
                    Channels = channels,
                    BitsPerSample = 16,
                    DecodedSamplesPerChannel = writtenSamples,
                    BytesWritten = 44L + writtenPcmBytes + smplBytes,
                    PacketsDecoded = packetsDecoded,
                    DurationSeconds = Math.Round(duration, 6),
                    IsTruncated = isTruncated,
                    SmplChunkWritten = smplWritten,
                    Info = info
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail($"Wwise XMA2 PCM decode error: {ex.Message}", info);
            }
            finally
            {
                if (nativePcmBuffer != null)
                {
                    ffmpeg.av_free(nativePcmBuffer);
                    nativePcmBuffer = null;
                }

                if (pcmOutBuffer != null && pcmOutBuffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(pcmOutBuffer);
                }

                if (packetBuffer != null && packetBuffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(packetBuffer);
                }

                if (avFrame != null)
                {
                    ffmpeg.av_frame_free(&avFrame);
                }

                if (avPacket != null)
                {
                    ffmpeg.av_packet_free(&avPacket);
                }

                if (swrContext != null)
                {
                    ffmpeg.swr_free(&swrContext);
                }

                if (codecContext != null)
                {
                    ffmpeg.avcodec_free_context(&codecContext);
                }
            }
        }

        private static bool DrainDecodedFrames(
            AVCodecContext* codecContext,
            ref SwrContext* swrContext,
            AVFrame* avFrame,
            int channels,
            int outputSampleRate,
            Stream outputWavStream,
            long wavStartPos,
            ref bool wavHeaderWritten,
            ref long playBeginRemaining,
            long targetSamplesCap,
            ref long writtenSamples,
            ref long writtenPcmBytes,
            ref bool capWasHit,
            ref byte* nativePcmBuffer,
            ref int nativePcmCapacitySamples,
            ref byte[] pcmOutBuffer,
            out string? error,
            CancellationToken cancellationToken)
        {
            error = null;
            int bytesPerFrame = channels * 2;
            Span<byte> placeholder = stackalloc byte[44];

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int recvErr = ffmpeg.avcodec_receive_frame(codecContext, avFrame);
                if (recvErr == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvErr == ffmpeg.AVERROR_EOF)
                {
                    return true;
                }

                if (recvErr < 0)
                {
                    error = $"FFmpeg XMA2 avcodec_receive_frame failed: {GetFfmpegError(recvErr)}";
                    return false;
                }

                try
                {
                    int nbSamples = avFrame->nb_samples;
                    if (nbSamples <= 0)
                    {
                        continue;
                    }

                    if (swrContext == null)
                    {
                        swrContext = CreateResampler(avFrame, channels, outputSampleRate);
                        if (swrContext == null)
                        {
                            error = "Failed to initialize FFmpeg audio resampler for XMA2 PCM conversion.";
                            return false;
                        }
                    }

                    if (nativePcmBuffer == null || nativePcmCapacitySamples < nbSamples)
                    {
                        int allocSamples = nativePcmCapacitySamples > 0 && nativePcmCapacitySamples <= int.MaxValue / 2
                            ? Math.Max(nbSamples, nativePcmCapacitySamples * 2)
                            : nbSamples;
                        if (nativePcmBuffer != null)
                        {
                            ffmpeg.av_free(nativePcmBuffer);
                            nativePcmBuffer = null;
                            nativePcmCapacitySamples = 0;
                        }

                        byte* allocated = null;
                        int lineSize = 0;
                        int allocErr = ffmpeg.av_samples_alloc(
                            &allocated,
                            &lineSize,
                            channels,
                            allocSamples,
                            AVSampleFormat.AV_SAMPLE_FMT_S16,
                            0);
                        if (allocErr < 0 || allocated == null)
                        {
                            if (allocated != null)
                            {
                                ffmpeg.av_free(allocated);
                            }

                            error = $"Failed to allocate native PCM scratch buffer: {GetFfmpegError(allocErr)}";
                            return false;
                        }

                        nativePcmBuffer = allocated;
                        nativePcmCapacitySamples = allocSamples;
                    }

                    byte* outData = nativePcmBuffer;
                    int convertedSamples = ffmpeg.swr_convert(
                        swrContext,
                        &outData,
                        nbSamples,
                        avFrame->extended_data,
                        nbSamples);

                    if (convertedSamples < 0)
                    {
                        error = $"FFmpeg XMA2 swr_convert failed: {GetFfmpegError(convertedSamples)}";
                        return false;
                    }

                    if (convertedSamples == 0)
                    {
                        continue;
                    }

                    int startSample = 0;
                    if (playBeginRemaining > 0)
                    {
                        int drop = (int)Math.Min(playBeginRemaining, convertedSamples);
                        playBeginRemaining -= drop;
                        startSample = drop;
                    }

                    int avail = convertedSamples - startSample;
                    if (avail <= 0)
                    {
                        continue;
                    }

                    long remainingCap = targetSamplesCap - writtenSamples;
                    if (remainingCap <= 0)
                    {
                        capWasHit = true;
                        return true;
                    }

                    if (avail > remainingCap)
                    {
                        avail = (int)remainingCap;
                        capWasHit = true;
                    }

                    if (!wavHeaderWritten)
                    {
                        outputWavStream.Position = wavStartPos;
                        WriteWavHeader(placeholder, outputSampleRate, channels, 0u, 36u);
                        outputWavStream.Write(placeholder);
                        wavHeaderWritten = true;
                    }

                    int byteOffset = startSample * bytesPerFrame;
                    int byteCount = avail * bytesPerFrame;
                    if (pcmOutBuffer.Length < byteCount)
                    {
                        byte[] old = pcmOutBuffer;
                        pcmOutBuffer = Array.Empty<byte>();
                        ArrayPool<byte>.Shared.Return(old);
                        pcmOutBuffer = ArrayPool<byte>.Shared.Rent(byteCount);
                    }

                    new ReadOnlySpan<byte>(nativePcmBuffer + byteOffset, byteCount).CopyTo(pcmOutBuffer.AsSpan(0, byteCount));
                    outputWavStream.Write(pcmOutBuffer, 0, byteCount);
                    writtenSamples += avail;
                    writtenPcmBytes += byteCount;
                }
                finally
                {
                    ffmpeg.av_frame_unref(avFrame);
                }
            }
        }

        private static SwrContext* CreateResampler(AVFrame* frame, int outputChannels, int outputSampleRate)
        {
            SwrContext* swr = ffmpeg.swr_alloc();
            if (swr == null)
            {
                return null;
            }

            AVChannelLayout inLayout = frame->ch_layout;
            bool initializedInputLayout = false;
            AVChannelLayout outLayout = default;
            bool initializedOutputLayout = false;
            try
            {
                if (inLayout.nb_channels <= 0)
                {
                    ffmpeg.av_channel_layout_default(&inLayout, outputChannels);
                    initializedInputLayout = true;
                }

                ffmpeg.av_channel_layout_default(&outLayout, outputChannels);
                initializedOutputLayout = true;

                int inRate = frame->sample_rate > 0 ? frame->sample_rate : outputSampleRate;
                ffmpeg.av_opt_set_chlayout(swr, "in_chlayout", &inLayout, 0);
                ffmpeg.av_opt_set_int(swr, "in_sample_rate", inRate, 0);
                ffmpeg.av_opt_set_sample_fmt(swr, "in_sample_fmt", (AVSampleFormat)frame->format, 0);
                ffmpeg.av_opt_set_chlayout(swr, "out_chlayout", &outLayout, 0);
                ffmpeg.av_opt_set_int(swr, "out_sample_rate", outputSampleRate, 0);
                ffmpeg.av_opt_set_sample_fmt(swr, "out_sample_fmt", AVSampleFormat.AV_SAMPLE_FMT_S16, 0);

                if (ffmpeg.swr_init(swr) < 0)
                {
                    ffmpeg.swr_free(&swr);
                    return null;
                }

                return swr;
            }
            finally
            {
                if (initializedOutputLayout)
                {
                    ffmpeg.av_channel_layout_uninit(&outLayout);
                }

                if (initializedInputLayout)
                {
                    ffmpeg.av_channel_layout_uninit(&inLayout);
                }
            }
        }

        private static int ReadBitsMsb(ReadOnlySpan<byte> data, int bitPos, int bitCount)
        {
            int val = 0;
            for (int i = 0; i < bitCount; i++)
            {
                int pos = bitPos + i;
                int bit = (data[pos >> 3] >> (7 - (pos & 7))) & 1;
                val = (val << 1) | bit;
            }

            return val;
        }

        private static void TruncateBackOnFailure(Stream outputStream, long wavStartPos, bool wavHeaderWritten)
        {
            if (wavHeaderWritten && outputStream.CanSeek)
            {
                try
                {
                    outputStream.SetLength(wavStartPos);
                    outputStream.Position = wavStartPos;
                }
                catch
                {
                }
            }
        }

        private static void WriteWavHeader(Span<byte> span, int sampleRate, int channels, uint pcmDataBytes, uint riffPayloadBytes)
        {
            span[0] = (byte)'R';
            span[1] = (byte)'I';
            span[2] = (byte)'F';
            span[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), riffPayloadBytes);
            span[8] = (byte)'W';
            span[9] = (byte)'A';
            span[10] = (byte)'V';
            span[11] = (byte)'E';
            span[12] = (byte)'f';
            span[13] = (byte)'m';
            span[14] = (byte)'t';
            span[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);
            span[36] = (byte)'d';
            span[37] = (byte)'a';
            span[38] = (byte)'t';
            span[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), pcmDataBytes);
        }

        private static void WriteSmplChunk(Span<byte> span, int sampleRate, uint loopStartSample, uint loopEndSample)
        {
            span.Clear();
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 60u);
            uint samplePeriodNs = sampleRate > 0 ? (uint)Math.Round(1_000_000_000.0 / sampleRate) : 0u;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);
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

        private static string GetFfmpegError(int errCode)
        {
            byte* buf = stackalloc byte[256];
            ffmpeg.av_strerror(errCode, buf, 256);
            return Marshal.PtrToStringUTF8((IntPtr)buf) ?? $"FFmpeg error {errCode}";
        }

        private static WwiseXma2PcmDecodeResult Fail(string diagnostic, WwiseXma2Info? info = null) =>
            new()
            {
                Success = false,
                Info = info,
                Diagnostic = diagnostic
            };
    }
}
