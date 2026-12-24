#nullable enable
using FFmpeg.AutoGen;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio.Multimedia
{
    public sealed unsafe class FFmpegAudioPcmStream : IAudioPcmStream
    {
        private const int DefaultNativeSampleCapacity = 8192;
        private const int DefaultResidualSampleCapacity = 16384;

        private readonly int _audioStreamIndex;
        private readonly int _inputSampleRate;
        private readonly int _outputSampleRate;
        private readonly int _outputChannels;
        private readonly long _totalFrames;
        private readonly bool _canSeek;

        private AVFormatContext* _formatContext;
        private AVCodecContext* _codecContext;
        private SwrContext* _swrContext;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private FFmpegStreamIoBridge? _ioBridge;

        private byte* _resampleBuffer;
        private int _resampleSampleCapacity;
        private short[]? _residualBuffer;
        private int _residualOffset;
        private int _residualCount;

        private long _positionFrames;
        private long _discardFramesUntil = -1;
        private bool _pendingPacket;
        private bool _decoderFlushed;
        private bool _resamplerFlushed;
        private bool _disposed;

        private FFmpegAudioPcmStream(
            AVFormatContext* formatContext,
            AVCodecContext* codecContext,
            SwrContext* swrContext,
            AVPacket* packet,
            AVFrame* frame,
            FFmpegStreamIoBridge? ioBridge,
            int audioStreamIndex,
            int inputSampleRate,
            int outputSampleRate,
            int outputChannels,
            long totalFrames,
            bool canSeek)
        {
            _formatContext = formatContext;
            _codecContext = codecContext;
            _swrContext = swrContext;
            _packet = packet;
            _frame = frame;
            _ioBridge = ioBridge;
            _audioStreamIndex = audioStreamIndex;
            _inputSampleRate = inputSampleRate;
            _outputSampleRate = outputSampleRate;
            _outputChannels = outputChannels;
            _totalFrames = totalFrames;
            _canSeek = canSeek;
            _residualBuffer = ArrayPool<short>.Shared.Rent(Math.Max(DefaultResidualSampleCapacity, outputChannels * 256));
        }

        public int SampleRate => _outputSampleRate;
        public int Channels => _outputChannels;
        public long TotalFrames => _totalFrames;
        public long PositionFrames => _positionFrames;
        public bool CanSeek => !_disposed && _canSeek;
        public bool HasLoop => false;
        public long LoopStartFrame => 0;
        public long LoopEndFrame => 0;

        public static bool TryOpen(
            string filePath,
            out FFmpegAudioPcmStream? pcmStream,
            out string? error,
            bool downmixToStereo = false,
            int audioStreamIndex = 0)
        {
            pcmStream = null;
            error = null;

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "Audio file path cannot be empty.";
                return false;
            }

            if (!File.Exists(filePath))
            {
                error = $"Audio file not found: {filePath}";
                return false;
            }

            return TryOpenCore(filePath, seekableStream: null, leaveOpen: true, downmixToStereo, audioStreamIndex, out pcmStream, out error);
        }

        public static bool TryOpen(
            Stream seekableStream,
            bool leaveOpen,
            out FFmpegAudioPcmStream? pcmStream,
            out string? error,
            bool downmixToStereo = false,
            int audioStreamIndex = 0)
        {
            pcmStream = null;
            error = null;

            if (seekableStream == null)
            {
                error = "Audio stream cannot be null.";
                return false;
            }

            if (!seekableStream.CanRead)
            {
                error = "Audio stream must be readable.";
                if (!leaveOpen)
                {
                    seekableStream.Dispose();
                }

                return false;
            }

            return TryOpenCore(filePath: null, seekableStream, leaveOpen, downmixToStereo, audioStreamIndex, out pcmStream, out error);
        }

        public int ReadFrames(Span<short> interleavedPcm16)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int maxFrames = interleavedPcm16.Length / _outputChannels;
            if (maxFrames <= 0)
            {
                return 0;
            }

            int framesWritten = 0;
            framesWritten += DrainResidual(interleavedPcm16, framesWritten, maxFrames);

            while (framesWritten < maxFrames && !_resamplerFlushed)
            {
                int receiveResult = ffmpeg.avcodec_receive_frame(_codecContext, _frame);
                if (receiveResult >= 0)
                {
                    int convertedFrames = ConvertIntoOutput(_frame, interleavedPcm16, ref framesWritten, maxFrames);
                    ffmpeg.av_frame_unref(_frame);
                    if (convertedFrames < 0)
                    {
                        break;
                    }

                    continue;
                }

                if (receiveResult == ffmpeg.AVERROR_EOF)
                {
                    FlushResamplerIntoOutput(interleavedPcm16, ref framesWritten, maxFrames);
                    _resamplerFlushed = true;
                    break;
                }

                if (receiveResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    break;
                }

                if (_decoderFlushed)
                {
                    FlushResamplerIntoOutput(interleavedPcm16, ref framesWritten, maxFrames);
                    _resamplerFlushed = true;
                    break;
                }

                if (_pendingPacket)
                {
                    int retrySend = ffmpeg.avcodec_send_packet(_codecContext, _packet);
                    if (retrySend == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        continue;
                    }

                    ffmpeg.av_packet_unref(_packet);
                    _pendingPacket = false;
                    if (retrySend == ffmpeg.AVERROR_EOF)
                    {
                        _decoderFlushed = true;
                    }

                    continue;
                }

                int readResult = ffmpeg.av_read_frame(_formatContext, _packet);
                if (readResult < 0)
                {
                    int flushResult = ffmpeg.avcodec_send_packet(_codecContext, null);
                    _decoderFlushed = true;
                    if (flushResult < 0 && flushResult != ffmpeg.AVERROR_EOF && flushResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        FlushResamplerIntoOutput(interleavedPcm16, ref framesWritten, maxFrames);
                        _resamplerFlushed = true;
                        break;
                    }

                    continue;
                }

                if (_packet->stream_index != _audioStreamIndex)
                {
                    ffmpeg.av_packet_unref(_packet);
                    continue;
                }

                int sendResult = ffmpeg.avcodec_send_packet(_codecContext, _packet);
                if (sendResult == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    _pendingPacket = true;
                    continue;
                }

                ffmpeg.av_packet_unref(_packet);
                if (sendResult == ffmpeg.AVERROR_EOF)
                {
                    _decoderFlushed = true;
                }
            }

            _positionFrames += framesWritten;
            return framesWritten;
        }

        public bool TrySeekFrame(long frameIndex)
        {
            if (_disposed || !_canSeek || _formatContext == null || _codecContext == null || _swrContext == null || _packet == null)
            {
                return false;
            }

            if (frameIndex < 0)
            {
                return false;
            }

            long targetFrame = _totalFrames > 0 ? Math.Min(frameIndex, _totalFrames) : frameIndex;
            AVStream* audioStream = _formatContext->streams[_audioStreamIndex];
            long startTime = audioStream->start_time != ffmpeg.AV_NOPTS_VALUE ? audioStream->start_time : 0L;
            double targetSeconds = targetFrame / (double)_outputSampleRate;
            long relativeTimestamp = audioStream->time_base.num > 0 && audioStream->time_base.den > 0
                ? (long)Math.Round(targetSeconds * audioStream->time_base.den / audioStream->time_base.num)
                : 0L;
            long targetTimestamp = startTime + relativeTimestamp;

            int seekResult = ffmpeg.av_seek_frame(_formatContext, _audioStreamIndex, targetTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
            if (seekResult < 0 && targetFrame == 0)
            {
                seekResult = ffmpeg.avformat_seek_file(_formatContext, _audioStreamIndex, long.MinValue, startTime, startTime, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }

            if (seekResult < 0 && targetFrame == 0)
            {
                seekResult = ffmpeg.av_seek_frame(_formatContext, -1, 0, ffmpeg.AVSEEK_FLAG_BYTE);
            }

            if (seekResult < 0)
            {
                return false;
            }

            ffmpeg.avcodec_flush_buffers(_codecContext);
            DiscardResamplerDelay();
            ffmpeg.av_packet_unref(_packet);

            _residualOffset = 0;
            _residualCount = 0;
            _pendingPacket = false;
            _decoderFlushed = false;
            _resamplerFlushed = false;
            _positionFrames = targetFrame;
            _discardFramesUntil = targetFrame > 0 ? targetFrame : -1;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_resampleBuffer != null)
            {
                ffmpeg.av_free(_resampleBuffer);
                _resampleBuffer = null;
                _resampleSampleCapacity = 0;
            }

            short[]? residual = _residualBuffer;
            _residualBuffer = null;
            _residualOffset = 0;
            _residualCount = 0;
            if (residual != null)
            {
                ArrayPool<short>.Shared.Return(residual);
            }

            if (_frame != null)
            {
                fixed (AVFrame** ptr = &_frame)
                {
                    ffmpeg.av_frame_free(ptr);
                }
            }

            if (_packet != null)
            {
                fixed (AVPacket** ptr = &_packet)
                {
                    ffmpeg.av_packet_free(ptr);
                }
            }

            if (_swrContext != null)
            {
                fixed (SwrContext** ptr = &_swrContext)
                {
                    ffmpeg.swr_free(ptr);
                }
            }

            if (_codecContext != null)
            {
                fixed (AVCodecContext** ptr = &_codecContext)
                {
                    ffmpeg.avcodec_free_context(ptr);
                }
            }

            if (_formatContext != null)
            {
                fixed (AVFormatContext** ptr = &_formatContext)
                {
                    ffmpeg.avformat_close_input(ptr);
                }
            }

            _ioBridge?.Dispose();
            _ioBridge = null;
        }

        private int ConvertIntoOutput(AVFrame* frame, Span<short> output, ref int framesWritten, int maxFrames)
        {
            long delayedSamples = ffmpeg.swr_get_delay(_swrContext, _inputSampleRate);
            long estimated = (delayedSamples + frame->nb_samples) * _outputSampleRate / _inputSampleRate + 256;
            int requiredSamples = (int)Math.Min(Math.Max(estimated, 256L), int.MaxValue);
            if (!EnsureNativeResampleBuffer(requiredSamples))
            {
                return -1;
            }

            byte** outputData = stackalloc byte*[1];
            outputData[0] = _resampleBuffer;
            int convertedFrames = ffmpeg.swr_convert(
                _swrContext,
                outputData,
                _resampleSampleCapacity,
                frame->extended_data,
                frame->nb_samples);

            if (convertedFrames <= 0)
            {
                return convertedFrames;
            }

            int skipFrames = ComputePreRollSkipFrames(frame, convertedFrames);
            if (skipFrames >= convertedFrames)
            {
                return 0;
            }

            WriteConvertedFramesToOutput(skipFrames, convertedFrames - skipFrames, output, ref framesWritten, maxFrames);
            return convertedFrames - skipFrames;
        }

        private void FlushResamplerIntoOutput(Span<short> output, ref int framesWritten, int maxFrames)
        {
            if (_swrContext == null)
            {
                return;
            }

            byte** outputData = stackalloc byte*[1];
            while (true)
            {
                long delayedSamples = ffmpeg.swr_get_delay(_swrContext, _outputSampleRate);
                if (delayedSamples <= 0)
                {
                    return;
                }

                int requiredSamples = (int)Math.Min(delayedSamples + 256, int.MaxValue);
                if (!EnsureNativeResampleBuffer(requiredSamples))
                {
                    return;
                }

                outputData[0] = _resampleBuffer;
                int convertedFrames = ffmpeg.swr_convert(_swrContext, outputData, _resampleSampleCapacity, (byte**)null, 0);
                if (convertedFrames <= 0)
                {
                    return;
                }

                WriteConvertedFramesToOutput(0, convertedFrames, output, ref framesWritten, maxFrames);
            }
        }

        private void DiscardResamplerDelay()
        {
            if (_swrContext == null)
            {
                return;
            }

            if (!EnsureNativeResampleBuffer(1024))
            {
                return;
            }

            byte** outputData = stackalloc byte*[1];
            while (ffmpeg.swr_get_delay(_swrContext, _outputSampleRate) > 0)
            {
                outputData[0] = _resampleBuffer;
                int converted = ffmpeg.swr_convert(_swrContext, outputData, _resampleSampleCapacity, (byte**)null, 0);
                if (converted <= 0)
                {
                    break;
                }
            }
        }

        private int ComputePreRollSkipFrames(AVFrame* frame, int convertedFrames)
        {
            if (_discardFramesUntil < 0)
            {
                return 0;
            }

            long pts = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                ? frame->best_effort_timestamp
                : frame->pts;
            if (pts == ffmpeg.AV_NOPTS_VALUE)
            {
                _discardFramesUntil = -1;
                return 0;
            }

            AVStream* audioStream = _formatContext->streams[_audioStreamIndex];
            if (audioStream->time_base.den <= 0)
            {
                _discardFramesUntil = -1;
                return 0;
            }

            long startTime = audioStream->start_time != ffmpeg.AV_NOPTS_VALUE ? audioStream->start_time : 0L;
            double frameStartSeconds = (pts - startTime) * ffmpeg.av_q2d(audioStream->time_base);
            long frameStart = (long)Math.Round(frameStartSeconds * _outputSampleRate);
            long frameEnd = frameStart + convertedFrames;
            if (frameEnd <= _discardFramesUntil)
            {
                return convertedFrames;
            }

            int skip = frameStart < _discardFramesUntil
                ? (int)Math.Clamp(_discardFramesUntil - frameStart, 0L, convertedFrames)
                : 0;
            _discardFramesUntil = -1;
            return skip;
        }

        private void WriteConvertedFramesToOutput(
            int startFrame,
            int frameCount,
            Span<short> output,
            ref int framesWritten,
            int maxFrames)
        {
            short* srcSamples = (short*)_resampleBuffer + startFrame * _outputChannels;
            int remainingCallerFrames = maxFrames - framesWritten;
            int directFrames = Math.Min(frameCount, remainingCallerFrames);
            if (directFrames > 0)
            {
                int directSamples = directFrames * _outputChannels;
                new ReadOnlySpan<short>(srcSamples, directSamples)
                    .CopyTo(output.Slice(framesWritten * _outputChannels, directSamples));
                framesWritten += directFrames;
            }

            int leftoverFrames = frameCount - directFrames;
            if (leftoverFrames > 0)
            {
                int leftoverSamples = leftoverFrames * _outputChannels;
                AppendResidual(new ReadOnlySpan<short>(srcSamples + directFrames * _outputChannels, leftoverSamples));
            }
        }

        private int DrainResidual(Span<short> output, int framesWritten, int maxFrames)
        {
            if (_residualCount <= 0 || _residualBuffer == null)
            {
                return 0;
            }

            int availableFrames = _residualCount / _outputChannels;
            int framesToCopy = Math.Min(availableFrames, maxFrames - framesWritten);
            if (framesToCopy <= 0)
            {
                return 0;
            }

            int samplesToCopy = framesToCopy * _outputChannels;
            _residualBuffer.AsSpan(_residualOffset, samplesToCopy)
                .CopyTo(output.Slice(framesWritten * _outputChannels, samplesToCopy));

            _residualOffset += samplesToCopy;
            _residualCount -= samplesToCopy;
            if (_residualCount == 0)
            {
                _residualOffset = 0;
            }

            return framesToCopy;
        }

        private void AppendResidual(ReadOnlySpan<short> samples)
        {
            if (samples.IsEmpty)
            {
                return;
            }

            if (_residualBuffer == null)
            {
                _residualBuffer = ArrayPool<short>.Shared.Rent(Math.Max(DefaultResidualSampleCapacity, samples.Length));
                _residualOffset = 0;
                _residualCount = 0;
            }

            if (_residualCount + samples.Length > _residualBuffer.Length)
            {
                int newLength = checked(Math.Max(_residualBuffer.Length * 2, _residualCount + samples.Length));
                short[] expanded = ArrayPool<short>.Shared.Rent(newLength);
                if (_residualCount > 0)
                {
                    _residualBuffer.AsSpan(_residualOffset, _residualCount).CopyTo(expanded);
                }

                ArrayPool<short>.Shared.Return(_residualBuffer);
                _residualBuffer = expanded;
                _residualOffset = 0;
            }
            else if (_residualOffset + _residualCount + samples.Length > _residualBuffer.Length)
            {
                _residualBuffer.AsSpan(_residualOffset, _residualCount).CopyTo(_residualBuffer);
                _residualOffset = 0;
            }

            samples.CopyTo(_residualBuffer.AsSpan(_residualOffset + _residualCount, samples.Length));
            _residualCount += samples.Length;
        }

        private bool EnsureNativeResampleBuffer(int requiredSamples)
        {
            if (_resampleBuffer != null && requiredSamples <= _resampleSampleCapacity)
            {
                return true;
            }

            int targetCapacity = Math.Max(requiredSamples, Math.Max(DefaultNativeSampleCapacity, _resampleSampleCapacity * 2));
            byte* newBuffer = null;
            int lineSize = 0;
            int allocResult = ffmpeg.av_samples_alloc(
                &newBuffer,
                &lineSize,
                _outputChannels,
                targetCapacity,
                AVSampleFormat.AV_SAMPLE_FMT_S16,
                0);

            if (allocResult < 0 || newBuffer == null)
            {
                if (newBuffer != null)
                {
                    ffmpeg.av_free(newBuffer);
                }

                return false;
            }

            if (_resampleBuffer != null)
            {
                ffmpeg.av_free(_resampleBuffer);
            }

            _resampleBuffer = newBuffer;
            _resampleSampleCapacity = targetCapacity;
            return true;
        }

        private static bool TryOpenCore(
            string? filePath,
            Stream? seekableStream,
            bool leaveOpen,
            bool downmixToStereo,
            int audioStreamIndex,
            out FFmpegAudioPcmStream? pcmStream,
            out string? error)
        {
            pcmStream = null;
            error = null;

            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;
            SwrContext* swrContext = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            FFmpegStreamIoBridge? ioBridge = null;
            bool ownedByStream = false;
            bool streamTransferredToBridge = false;

            try
            {
                FFmpegNativeBootstrap.Initialize();

                if (seekableStream != null)
                {
                    formatContext = ffmpeg.avformat_alloc_context();
                    if (formatContext == null)
                    {
                        error = "Could not allocate FFmpeg format context.";
                        return false;
                    }

                    streamTransferredToBridge = true;
                    if (!FFmpegStreamIoBridge.TryAttach(seekableStream, leaveOpen, formatContext, out ioBridge, out error))
                    {
                        ffmpeg.avformat_free_context(formatContext);
                        formatContext = null;
                        return false;
                    }

                    int openResult = ffmpeg.avformat_open_input(&formatContext, null, null, null);
                    if (openResult < 0)
                    {
                        error = $"avformat_open_input failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(openResult)}";
                        return false;
                    }
                }
                else
                {
                    int openResult = ffmpeg.avformat_open_input(&formatContext, filePath, null, null);
                    if (openResult < 0)
                    {
                        error = $"avformat_open_input failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(openResult)}";
                        return false;
                    }
                }

                int streamInfoResult = ffmpeg.avformat_find_stream_info(formatContext, null);
                if (streamInfoResult < 0)
                {
                    error = $"avformat_find_stream_info failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(streamInfoResult)}";
                    return false;
                }

                int streamIndex = FindAudioStream(formatContext, audioStreamIndex);
                if (streamIndex < 0)
                {
                    error = $"Audio stream {audioStreamIndex} was not found.";
                    return false;
                }

                AVStream* audioStream = formatContext->streams[streamIndex];
                AVCodecParameters* codecParameters = audioStream->codecpar;
                AVCodec* codec = ffmpeg.avcodec_find_decoder(codecParameters->codec_id);
                if (codec == null)
                {
                    error = $"No FFmpeg decoder for codec {codecParameters->codec_id}.";
                    return false;
                }

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                if (codecContext == null)
                {
                    error = "Could not allocate audio decoder context.";
                    return false;
                }

                int paramResult = ffmpeg.avcodec_parameters_to_context(codecContext, codecParameters);
                if (paramResult < 0)
                {
                    error = $"avcodec_parameters_to_context failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(paramResult)}";
                    return false;
                }

                int openCodecResult = ffmpeg.avcodec_open2(codecContext, codec, null);
                if (openCodecResult < 0)
                {
                    error = $"avcodec_open2 failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(openCodecResult)}";
                    return false;
                }

                int inputSampleRate = codecContext->sample_rate > 0 ? codecContext->sample_rate : 48000;
                int inputChannels = codecContext->ch_layout.nb_channels > 0
                    ? codecContext->ch_layout.nb_channels
                    : Math.Max(1, codecParameters->ch_layout.nb_channels);
                int outputChannels = downmixToStereo ? Math.Clamp(inputChannels, 1, 2) : Math.Max(1, inputChannels);

                swrContext = CreateResampler(codecContext, inputSampleRate, inputSampleRate, outputChannels, out error);
                if (swrContext == null)
                {
                    return false;
                }

                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                if (packet == null || frame == null)
                {
                    error = "Could not allocate FFmpeg audio packet/frame.";
                    return false;
                }

                long totalFrames = EstimateTotalFrames(formatContext, audioStream, inputSampleRate);
                bool canSeek = seekableStream == null || seekableStream.CanSeek;

                pcmStream = new FFmpegAudioPcmStream(
                    formatContext,
                    codecContext,
                    swrContext,
                    packet,
                    frame,
                    ioBridge,
                    streamIndex,
                    inputSampleRate,
                    inputSampleRate,
                    outputChannels,
                    totalFrames,
                    canSeek);

                ownedByStream = true;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!ownedByStream)
                {
                    if (frame != null)
                    {
                        ffmpeg.av_frame_free(&frame);
                    }

                    if (packet != null)
                    {
                        ffmpeg.av_packet_free(&packet);
                    }

                    if (swrContext != null)
                    {
                        ffmpeg.swr_free(&swrContext);
                    }

                    if (codecContext != null)
                    {
                        ffmpeg.avcodec_free_context(&codecContext);
                    }

                    if (formatContext != null)
                    {
                        ffmpeg.avformat_close_input(&formatContext);
                    }

                    if (ioBridge != null)
                    {
                        ioBridge.Dispose();
                    }
                    else if (seekableStream != null && !leaveOpen && !streamTransferredToBridge)
                    {
                        seekableStream.Dispose();
                    }
                }
            }
        }

        private static int FindAudioStream(AVFormatContext* formatContext, int ordinal)
        {
            if (ordinal < 0)
            {
                return -1;
            }

            for (int i = 0; i < formatContext->nb_streams; i++)
            {
                if (formatContext->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && ordinal-- == 0)
                {
                    return i;
                }
            }

            return -1;
        }

        private static SwrContext* CreateResampler(
            AVCodecContext* codecContext,
            int inputSampleRate,
            int outputSampleRate,
            int outputChannels,
            out string? error)
        {
            error = null;
            SwrContext* swrContext = ffmpeg.swr_alloc();
            if (swrContext == null)
            {
                error = "Could not allocate FFmpeg audio resampler.";
                return null;
            }

            AVChannelLayout inputLayout = default;
            AVChannelLayout outputLayout = default;
            bool initializedInputLayout = false;
            bool initializedOutputLayout = false;

            try
            {
                if (codecContext->ch_layout.nb_channels > 0)
                {
                    int copyResult = ffmpeg.av_channel_layout_copy(&inputLayout, &codecContext->ch_layout);
                    if (copyResult < 0)
                    {
                        error = $"av_channel_layout_copy failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(copyResult)}";
                        ffmpeg.swr_free(&swrContext);
                        return null;
                    }

                    initializedInputLayout = true;
                }
                else
                {
                    ffmpeg.av_channel_layout_default(&inputLayout, Math.Max(1, outputChannels));
                    initializedInputLayout = true;
                }

                ffmpeg.av_channel_layout_default(&outputLayout, outputChannels);
                initializedOutputLayout = true;

                int optResult = ffmpeg.av_opt_set_chlayout(swrContext, "in_chlayout", &inputLayout, 0);
                if (optResult >= 0) optResult = ffmpeg.av_opt_set_int(swrContext, "in_sample_rate", inputSampleRate, 0);
                if (optResult >= 0) optResult = ffmpeg.av_opt_set_sample_fmt(swrContext, "in_sample_fmt", codecContext->sample_fmt, 0);
                if (optResult >= 0) optResult = ffmpeg.av_opt_set_chlayout(swrContext, "out_chlayout", &outputLayout, 0);
                if (optResult >= 0) optResult = ffmpeg.av_opt_set_int(swrContext, "out_sample_rate", outputSampleRate, 0);
                if (optResult >= 0) optResult = ffmpeg.av_opt_set_sample_fmt(swrContext, "out_sample_fmt", AVSampleFormat.AV_SAMPLE_FMT_S16, 0);

                if (optResult < 0)
                {
                    error = $"Failed to configure FFmpeg audio resampler options: {FFmpegHardwareAccelProbe.FormatFFmpegError(optResult)}";
                    ffmpeg.swr_free(&swrContext);
                    return null;
                }

                int initResult = ffmpeg.swr_init(swrContext);
                if (initResult < 0)
                {
                    error = $"swr_init failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(initResult)}";
                    ffmpeg.swr_free(&swrContext);
                    return null;
                }

                return swrContext;
            }
            finally
            {
                if (initializedOutputLayout)
                {
                    ffmpeg.av_channel_layout_uninit(&outputLayout);
                }

                if (initializedInputLayout)
                {
                    ffmpeg.av_channel_layout_uninit(&inputLayout);
                }
            }
        }

        private static long EstimateTotalFrames(AVFormatContext* formatContext, AVStream* audioStream, int sampleRate)
        {
            if (sampleRate <= 0)
            {
                return 0L;
            }

            if (audioStream->duration > 0 && audioStream->duration != ffmpeg.AV_NOPTS_VALUE && audioStream->time_base.den > 0)
            {
                double seconds = audioStream->duration * ffmpeg.av_q2d(audioStream->time_base);
                if (seconds > 0.0)
                {
                    return (long)Math.Round(seconds * sampleRate);
                }
            }

            if (formatContext->duration > 0 && formatContext->duration != ffmpeg.AV_NOPTS_VALUE)
            {
                double seconds = formatContext->duration / (double)ffmpeg.AV_TIME_BASE;
                if (seconds > 0.0)
                {
                    return (long)Math.Round(seconds * sampleRate);
                }
            }

            return 0L;
        }
    }
}
