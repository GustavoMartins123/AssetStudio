#nullable enable
using FFmpeg.AutoGen;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public sealed class WwiseOpusPcmDecodeResult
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
        public WwiseOpusHeaderInfo? Header { get; init; }
        public string? Diagnostic { get; init; }
    }

    /// <summary>
    /// Streaming PCM16 WAV decoder for Wwise Opus WEMs (format tags 0x3039, 0x3040, 0x3041).
    /// Validates RFC 6716 packet TOC/frame framing and streams packets directly through FFmpeg's
    /// Opus decoder (SILK, Hybrid, and CELT, 1..8 channels) with O(packet) memory and fail-closed error handling.
    /// </summary>
    public static unsafe class WwiseOpusPcmDecoder
    {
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
                        available = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_OPUS) != null;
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
        /// Validates RFC 6716 Section 3.2 Opus packet TOC byte and internal frame length framing.
        /// </summary>
        public static bool ValidateOpusPacketFraming(
            ReadOnlySpan<byte> packet,
            out int frameCount,
            out int samplesPerFrame48k,
            out string? error)
        {
            frameCount = 0;
            samplesPerFrame48k = 0;
            error = null;

            if (packet.Length < 1)
            {
                error = "Opus packet is empty.";
                return false;
            }

            byte toc = packet[0];
            int config = (toc >> 3) & 0x1F;
            if (config < 12)
            {
                samplesPerFrame48k = (config & 3) switch
                {
                    0 => 480,
                    1 => 960,
                    2 => 1920,
                    _ => 2880
                };
            }
            else if (config < 16)
            {
                samplesPerFrame48k = (config & 1) == 0 ? 480 : 960;
            }
            else
            {
                samplesPerFrame48k = (config & 3) switch
                {
                    0 => 120,
                    1 => 240,
                    2 => 480,
                    _ => 960
                };
            }

            int code = toc & 0x03;
            switch (code)
            {
                case 0:
                    frameCount = 1;
                    return true;

                case 1:
                    frameCount = 2;
                    if (((packet.Length - 1) & 1) != 0)
                    {
                        error = "RFC 6716 code-1 Opus packet has odd payload length for two equal frames.";
                        return false;
                    }
                    return true;

                case 2:
                {
                    frameCount = 2;
                    if (packet.Length < 2)
                    {
                        error = "RFC 6716 code-2 Opus packet is truncated before first frame length.";
                        return false;
                    }

                    int pos = 1;
                    if (!TryReadOpusFrameLength(packet, ref pos, out int frame1Len))
                    {
                        error = "RFC 6716 code-2 Opus packet has truncated frame length.";
                        return false;
                    }

                    if (pos + frame1Len > packet.Length)
                    {
                        error = $"RFC 6716 code-2 Opus frame 0 length ({frame1Len}) exceeds packet length ({packet.Length - pos}).";
                        return false;
                    }

                    return true;
                }

                case 3:
                {
                    if (packet.Length < 2)
                    {
                        error = "RFC 6716 code-3 Opus packet is truncated before frame count byte.";
                        return false;
                    }

                    byte b1 = packet[1];
                    bool isVbr = (b1 & 0x80) != 0;
                    bool hasPadding = (b1 & 0x40) != 0;
                    int m = b1 & 0x3F;
                    if (m <= 0 || m > 48)
                    {
                        error = $"RFC 6716 code-3 Opus packet frame count ({m}) is outside valid range 1..48.";
                        return false;
                    }

                    if (m * samplesPerFrame48k > 5760)
                    {
                        error = $"RFC 6716 code-3 Opus packet duration ({m * samplesPerFrame48k} samples) exceeds 120 ms limit.";
                        return false;
                    }

                    int pos = 2;
                    int paddingBytes = 0;
                    if (hasPadding)
                    {
                        while (true)
                        {
                            if (pos >= packet.Length)
                            {
                                error = "RFC 6716 code-3 Opus packet is truncated inside padding header.";
                                return false;
                            }

                            byte p = packet[pos++];
                            paddingBytes += p == 255 ? 254 : p;
                            if (p < 255)
                            {
                                break;
                            }
                        }
                    }

                    int endAfterPadding = packet.Length - paddingBytes;
                    if (endAfterPadding < pos)
                    {
                        error = "RFC 6716 code-3 Opus padding exceeds packet length.";
                        return false;
                    }

                    if (isVbr)
                    {
                        int sumFrameBytes = 0;
                        for (int i = 0; i < m - 1; i++)
                        {
                            if (!TryReadOpusFrameLength(packet, ref pos, out int fLen))
                            {
                                error = $"RFC 6716 code-3 VBR Opus frame {i} length is truncated.";
                                return false;
                            }

                            sumFrameBytes += fLen;
                        }

                        if (pos + sumFrameBytes > endAfterPadding)
                        {
                            error = "RFC 6716 code-3 VBR Opus frame lengths exceed available packet payload.";
                            return false;
                        }
                    }
                    else
                    {
                        int payloadRem = endAfterPadding - pos;
                        if (payloadRem % m != 0)
                        {
                            error = "RFC 6716 code-3 CBR Opus payload length is not divisible by frame count.";
                            return false;
                        }
                    }

                    frameCount = m;
                    return true;
                }

                default:
                    error = "Invalid Opus TOC frame code.";
                    return false;
            }
        }

        public static WwiseOpusPcmDecodeResult DecodeToWav(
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

        public static WwiseOpusPcmDecodeResult DecodeToWavStream(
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
                return Fail("Wwise Opus PCM decoder requires a readable and seekable input stream.");
            }

            if (!outputWavStream.CanWrite || !outputWavStream.CanSeek)
            {
                return Fail("Wwise Opus PCM decoder requires a writable and seekable output stream.");
            }

            var header = WwiseOpusExtractor.InspectWithSeekTable(wemStream, out byte[]? seekBytes, cancellationToken);
            if (!header.IsValid)
            {
                return Fail(header.Diagnostic ?? "Input is not a valid Wwise Opus WEM.", header);
            }

            if (header.Framing == WwiseOpusPacketFraming.Unknown || header.PacketDataLength <= 0)
            {
                return Fail(header.Diagnostic ?? "Wwise Opus WEM has invalid or unsupported packet framing.", header);
            }

            if (header.Channels < 1 || header.Channels > 8)
            {
                return Fail($"Wwise Opus channel count ({header.Channels}) is outside supported range 1..8.", header);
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

                AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_OPUS);
                if (codec == null)
                {
                    return Fail("FFmpeg Opus decoder (AV_CODEC_ID_OPUS) is not available.", header);
                }

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                if (codecContext == null)
                {
                    return Fail("Failed to allocate FFmpeg Opus codec context.", header);
                }

                int channels = header.Channels;
                const int outputSampleRate = WwiseOpusExtractor.OpusSampleRate;
                codecContext->sample_rate = outputSampleRate;
                ffmpeg.av_channel_layout_default(&codecContext->ch_layout, channels);
                codecContext->err_recognition = ffmpeg.AV_EF_CRCCHECK | ffmpeg.AV_EF_BITSTREAM | ffmpeg.AV_EF_BUFFER | ffmpeg.AV_EF_EXPLODE;

                byte[] opusHead = WwiseOpusExtractor.BuildOpusHeadPacket(channels, header.PreSkip, (uint)header.SampleRate);
                codecContext->extradata = (byte*)ffmpeg.av_mallocz((ulong)(opusHead.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
                if (codecContext->extradata == null)
                {
                    return Fail("Failed to allocate OpusHead extradata buffer.", header);
                }

                Marshal.Copy(opusHead, 0, (IntPtr)codecContext->extradata, opusHead.Length);
                codecContext->extradata_size = opusHead.Length;

                int openErr = ffmpeg.avcodec_open2(codecContext, codec, null);
                if (openErr < 0)
                {
                    return Fail($"Failed to open FFmpeg Opus decoder: {GetFfmpegError(openErr)}", header);
                }

                avPacket = ffmpeg.av_packet_alloc();
                avFrame = ffmpeg.av_frame_alloc();
                if (avPacket == null || avFrame == null)
                {
                    return Fail("Failed to allocate FFmpeg packet/frame for Opus decoding.", header);
                }

                long targetSamplesCap = header.SampleCount > 0 ? header.SampleCount : long.MaxValue;
                bool hasUserCap = false;
                bool capWasHit = false;
                if (maxDurationSeconds.HasValue && maxDurationSeconds.Value > 0d)
                {
                    long durCap = (long)Math.Floor(maxDurationSeconds.Value * outputSampleRate);
                    if (durCap > 0 && durCap < targetSamplesCap)
                    {
                        targetSamplesCap = durCap;
                        hasUserCap = true;
                    }
                }

                int bytesPerSampleFrame = channels * 2;
                if (maxOutputBytes.HasValue && maxOutputBytes.Value > 128)
                {
                    long byteSampleCap = Math.Max(1L, (maxOutputBytes.Value - 44L - 68L) / bytesPerSampleFrame);
                    if (byteSampleCap < targetSamplesCap)
                    {
                        targetSamplesCap = byteSampleCap;
                        hasUserCap = true;
                    }
                }

                long wavStartPos = outputWavStream.Position;
                bool wavHeaderWritten = false;
                // FFmpeg AV_CODEC_ID_OPUS already discards OpusHead initial_padding (header.PreSkip) on frame 0.
                long preSkipRemaining = 0;
                long writtenSamples = 0;
                long writtenPcmBytes = 0;
                int packetsDecoded = 0;

                long dataStart = header.PacketDataOffset;
                long dataEnd = dataStart + header.PacketDataLength;
                long cursor = dataStart;
                int seekEntryIndex = 0;
                int seekEntryCount = seekBytes != null ? seekBytes.Length / 2 : 0;

                packetBuffer = ArrayPool<byte>.Shared.Rent(4096);
                pcmOutBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(16384, 5760 * bytesPerSampleFrame));

                while (cursor < dataEnd && writtenSamples < targetSamplesCap)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryReadNextWwiseOpusPacket(
                        wemStream,
                        header,
                        seekBytes,
                        ref seekEntryIndex,
                        seekEntryCount,
                        ref cursor,
                        dataEnd,
                        ref packetBuffer,
                        out int pktLen,
                        out bool reachedNormalEnd,
                        out string? readErr))
                    {
                        if (reachedNormalEnd)
                        {
                            break;
                        }

                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail(readErr ?? "Truncated or invalid Wwise Opus packet.", header);
                    }

                    if (!ValidateOpusPacketFraming(packetBuffer.AsSpan(0, pktLen), out _, out _, out string? tocErr))
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail($"Invalid Opus packet #{packetsDecoded}: {tocErr}", header);
                    }

                    int newPktErr = ffmpeg.av_new_packet(avPacket, pktLen);
                    if (newPktErr < 0)
                    {
                        TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                        return Fail($"Failed to allocate AVPacket: {GetFfmpegError(newPktErr)}", header);
                    }

                    try
                    {
                        Marshal.Copy(packetBuffer, 0, (IntPtr)avPacket->data, pktLen);
                        int sendErr = ffmpeg.avcodec_send_packet(codecContext, avPacket);
                        if (sendErr < 0)
                        {
                            TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                            return Fail($"Opus packet #{packetsDecoded} decode failed: {GetFfmpegError(sendErr)}", header);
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
                        outputSampleRate,
                        outputWavStream,
                        wavStartPos,
                        ref wavHeaderWritten,
                        ref preSkipRemaining,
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
                        return Fail(drainErr ?? "Failed while draining decoded Opus PCM frames.", header);
                    }
                }

                // Flush decoder if target cap not yet reached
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
                            outputSampleRate,
                            outputWavStream,
                            wavStartPos,
                            ref wavHeaderWritten,
                            ref preSkipRemaining,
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
                    return Fail("Wwise Opus stream decoded zero valid PCM samples.", header);
                }

                if (writtenPcmBytes + 36L + 68L > uint.MaxValue)
                {
                    TruncateBackOnFailure(outputWavStream, wavStartPos, wavHeaderWritten);
                    return Fail("Decoded Opus WAV output exceeds 4 GiB RIFF/WAVE limit.", header);
                }

                bool isTruncated = hasUserCap && (capWasHit || (writtenSamples >= targetSamplesCap && cursor < dataEnd));
                bool smplWritten = false;
                long smplBytes = 0;
                if (embedSmplLoopChunk
                    && !isTruncated
                    && header.HasLoop
                    && header.LoopStartSample.HasValue
                    && header.LoopEndSample.HasValue
                    && header.LoopEndSample.Value > header.LoopStartSample.Value
                    && header.LoopEndSample.Value <= writtenSamples)
                {
                    Span<byte> smplChunk = stackalloc byte[68];
                    WriteSmplChunk(smplChunk, outputSampleRate, header.LoopStartSample.Value, header.LoopEndSample.Value);
                    outputWavStream.Write(smplChunk);
                    smplWritten = true;
                    smplBytes = 68;
                }

                long endPos = outputWavStream.Position;
                outputWavStream.Position = wavStartPos;
                Span<byte> finalHdr = stackalloc byte[44];
                WriteWavHeader(finalHdr, outputSampleRate, channels, (uint)writtenPcmBytes, (uint)(36L + writtenPcmBytes + smplBytes));
                outputWavStream.Write(finalHdr);
                outputWavStream.Position = endPos;

                double duration = (double)writtenSamples / outputSampleRate;
                return new WwiseOpusPcmDecodeResult
                {
                    Success = true,
                    SampleRate = outputSampleRate,
                    Channels = channels,
                    BitsPerSample = 16,
                    DecodedSamplesPerChannel = writtenSamples,
                    BytesWritten = 44L + writtenPcmBytes + smplBytes,
                    PacketsDecoded = packetsDecoded,
                    DurationSeconds = Math.Round(duration, 6),
                    IsTruncated = isTruncated,
                    SmplChunkWritten = smplWritten,
                    Header = header
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail($"Wwise Opus PCM decode error: {ex.Message}", header);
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
            ref long preSkipRemaining,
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
                    error = $"FFmpeg Opus avcodec_receive_frame failed: {GetFfmpegError(recvErr)}";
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
                            error = "Failed to initialize FFmpeg audio resampler for Opus PCM conversion.";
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
                        error = $"FFmpeg Opus swr_convert failed: {GetFfmpegError(convertedSamples)}";
                        return false;
                    }

                    if (convertedSamples == 0)
                    {
                        continue;
                    }

                    int startSample = 0;
                    if (preSkipRemaining > 0)
                    {
                        int drop = (int)Math.Min(preSkipRemaining, convertedSamples);
                        preSkipRemaining -= drop;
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

        private static bool TryReadNextWwiseOpusPacket(
            Stream wemStream,
            WwiseOpusHeaderInfo header,
            byte[]? seekBytes,
            ref int seekEntryIndex,
            int seekEntryCount,
            ref long cursor,
            long dataEnd,
            ref byte[] packetBuffer,
            out int pktLen,
            out bool reachedNormalEnd,
            out string? error)
        {
            pktLen = 0;
            reachedNormalEnd = false;
            error = null;

            if (cursor >= dataEnd)
            {
                reachedNormalEnd = true;
                return false;
            }

            switch (header.Framing)
            {
                case WwiseOpusPacketFraming.SeekTableUInt16LE:
                case WwiseOpusPacketFraming.SeekTableUInt16BE:
                    if (seekBytes == null || seekEntryIndex >= seekEntryCount)
                    {
                        reachedNormalEnd = true;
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
                        error = "Truncated 16-bit Wwise Opus packet length prefix.";
                        return false;
                    }

                    Span<byte> lenBuf = stackalloc byte[2];
                    wemStream.Position = cursor;
                    if (!TryReadExact(wemStream, lenBuf))
                    {
                        error = "Unexpected EOF reading Wwise Opus 16-bit packet length.";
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
                    uint len32 = BinaryPrimitives.ReadUInt32BigEndian(nxHdr.Slice(0, 4));
                    if (len32 == 0 || len32 > 1275u * 48u)
                    {
                        error = $"Invalid Switch Opus NX packet length ({len32}).";
                        return false;
                    }

                    pktLen = (int)len32;
                    break;
                }

                case WwiseOpusPacketFraming.FixedBlockAlign:
                    if (header.BlockAlign == 0)
                    {
                        error = "FixedBlockAlign Opus stream has zero blockAlign.";
                        return false;
                    }

                    pktLen = (int)Math.Min(header.BlockAlign, dataEnd - cursor);
                    break;

                default:
                    error = "Unsupported Wwise Opus packet framing.";
                    return false;
            }

            if (pktLen <= 0 || cursor + pktLen > dataEnd)
            {
                error = $"Wwise Opus packet length ({pktLen}) exceeds data chunk bounds.";
                return false;
            }

            if (packetBuffer.Length < pktLen)
            {
                byte[] old = packetBuffer;
                packetBuffer = Array.Empty<byte>();
                ArrayPool<byte>.Shared.Return(old);
                packetBuffer = ArrayPool<byte>.Shared.Rent(pktLen);
            }

            wemStream.Position = cursor;
            if (!TryReadExact(wemStream, packetBuffer.AsSpan(0, pktLen)))
            {
                error = "Unexpected EOF reading Wwise Opus packet payload.";
                return false;
            }

            cursor += pktLen;
            return true;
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

        private static bool TryReadOpusFrameLength(ReadOnlySpan<byte> packet, ref int pos, out int frameLength)
        {
            frameLength = 0;
            if (pos >= packet.Length)
            {
                return false;
            }

            byte b0 = packet[pos++];
            if (b0 < 252)
            {
                frameLength = b0;
                return true;
            }

            if (pos >= packet.Length)
            {
                return false;
            }

            byte b1 = packet[pos++];
            frameLength = (b1 * 4) + b0;
            return true;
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

        private static WwiseOpusPcmDecodeResult Fail(string diagnostic, WwiseOpusHeaderInfo? header = null) =>
            new()
            {
                Success = false,
                Header = header,
                Diagnostic = diagnostic
            };
    }
}
