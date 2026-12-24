#nullable enable
using FFmpeg.AutoGen;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Multimedia
{
    public sealed record VideoThumbnailMetadata(
        int Width,
        int Height,
        double DurationSeconds,
        double TimestampSeconds,
        string CodecName,
        bool UsedHardwareDecode,
        string? HardwareDeviceType);

    public sealed unsafe class FFmpegVideoStreamDecoder
    {
        private static readonly AVCodecContext_get_format HardwareFormatCallback = SelectHardwarePixelFormat;

        private FFmpegVideoStreamDecoder()
        {
        }

        public static bool TryExtractThumbnail(
            string filePath,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            bool allowHardwareDecode = true,
            CancellationToken cancellationToken = default)
        {
            frame = null;
            metadata = null;
            error = null;

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "Video file path cannot be empty.";
                return false;
            }

            if (pool == null)
            {
                error = "Video frame buffer pool cannot be null.";
                return false;
            }

            if (!File.Exists(filePath))
            {
                error = $"Video file not found: {filePath}";
                return false;
            }

            return TryExtractThumbnailCore(
                filePath,
                seekableStream: null,
                targetPosition,
                maxWidth,
                maxHeight,
                pool,
                out frame,
                out metadata,
                out error,
                allowHardwareDecode,
                cancellationToken);
        }

        public static bool TryExtractThumbnail(
            Stream seekableStream,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            bool allowHardwareDecode = true,
            CancellationToken cancellationToken = default)
        {
            frame = null;
            metadata = null;
            error = null;

            if (seekableStream == null)
            {
                error = "Video stream cannot be null.";
                return false;
            }

            if (!seekableStream.CanRead || !seekableStream.CanSeek)
            {
                error = "Video stream must be readable and seekable.";
                return false;
            }

            if (pool == null)
            {
                error = "Video frame buffer pool cannot be null.";
                return false;
            }

            return TryExtractThumbnailCore(
                filePath: null,
                seekableStream,
                targetPosition,
                maxWidth,
                maxHeight,
                pool,
                out frame,
                out metadata,
                out error,
                allowHardwareDecode,
                cancellationToken);
        }

        private static bool TryExtractThumbnailCore(
            string? filePath,
            Stream? seekableStream,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out string? error,
            bool allowHardwareDecode,
            CancellationToken cancellationToken)
        {
            frame = null;
            metadata = null;
            error = null;

            long initialPosition = seekableStream != null ? seekableStream.Position : 0L;
            if (allowHardwareDecode)
            {
                bool hwSucceeded = TryExtractThumbnailSingleAttempt(
                    filePath,
                    seekableStream,
                    targetPosition,
                    maxWidth,
                    maxHeight,
                    pool,
                    useHardware: true,
                    out frame,
                    out metadata,
                    out AVHWDeviceType failedDeviceType,
                    out AVCodecID failedCodecId,
                    out string? hwError,
                    cancellationToken);

                if (hwSucceeded)
                {
                    return true;
                }

                if (failedDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
                {
                    error = hwError;
                    return false;
                }

                FFmpegHardwareAccelProbe.RecordHardwareCodecFailure(
                    failedDeviceType,
                    failedCodecId,
                    hwError ?? "hardware thumbnail decode failed");

                cancellationToken.ThrowIfCancellationRequested();
                if (seekableStream != null && seekableStream.CanSeek)
                {
                    seekableStream.Position = initialPosition;
                }
            }

            return TryExtractThumbnailSingleAttempt(
                filePath,
                seekableStream,
                targetPosition,
                maxWidth,
                maxHeight,
                pool,
                useHardware: false,
                out frame,
                out metadata,
                out _,
                out _,
                out error,
                cancellationToken);
        }

        private static bool TryExtractThumbnailSingleAttempt(
            string? filePath,
            Stream? seekableStream,
            TimeSpan targetPosition,
            int maxWidth,
            int maxHeight,
            VideoFrameBufferPool pool,
            bool useHardware,
            out PooledVideoFrame? frame,
            out VideoThumbnailMetadata? metadata,
            out AVHWDeviceType selectedHwType,
            out AVCodecID codecId,
            out string? error,
            CancellationToken cancellationToken)
        {
            frame = null;
            metadata = null;
            selectedHwType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
            codecId = AVCodecID.AV_CODEC_ID_NONE;
            error = null;

            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;
            AVBufferRef* hwDeviceContext = null;
            AVPacket* packet = null;
            AVFrame* decodedFrame = null;
            AVFrame* transferFrame = null;
            AVFrame* bestFrame = null;
            SwsContext* swsContext = null;
            FFmpegStreamIoBridge? ioBridge = null;
            GCHandle hwStateHandle = default;
            PooledVideoFrame? pooledFrame = null;
            bool succeeded = false;

            try
            {
                FFmpegNativeBootstrap.Initialize();
                cancellationToken.ThrowIfCancellationRequested();

                if (seekableStream != null)
                {
                    formatContext = ffmpeg.avformat_alloc_context();
                    if (formatContext == null)
                    {
                        error = "Could not allocate FFmpeg format context.";
                        return false;
                    }

                    if (!FFmpegStreamIoBridge.TryAttach(seekableStream, leaveOpen: true, formatContext, out ioBridge, out error))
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

                cancellationToken.ThrowIfCancellationRequested();

                int streamInfoResult = ffmpeg.avformat_find_stream_info(formatContext, null);
                if (streamInfoResult < 0)
                {
                    error = $"avformat_find_stream_info failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(streamInfoResult)}";
                    return false;
                }

                AVCodec* codec = null;
                int videoStreamIndex = ffmpeg.av_find_best_stream(formatContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
                if (videoStreamIndex < 0 || codec == null)
                {
                    error = "No decodable video stream was found.";
                    return false;
                }

                codecId = codec->id;
                AVStream* videoStream = formatContext->streams[videoStreamIndex];
                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                if (codecContext == null)
                {
                    error = "Could not allocate video decoder context.";
                    return false;
                }

                int paramResult = ffmpeg.avcodec_parameters_to_context(codecContext, videoStream->codecpar);
                if (paramResult < 0)
                {
                    error = $"avcodec_parameters_to_context failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(paramResult)}";
                    return false;
                }

                AVPixelFormat hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
                if (useHardware && FFmpegHardwareAccelProbe.TryCreateCodecHardwareContext(
                        codec,
                        codecContext,
                        out hwDeviceContext,
                        out hwPixFmt,
                        out selectedHwType))
                {
                    var state = new HwFormatState { ExpectedHwPixFmt = hwPixFmt };
                    hwStateHandle = GCHandle.Alloc(state);
                    codecContext->opaque = (void*)GCHandle.ToIntPtr(hwStateHandle);
                    codecContext->get_format = HardwareFormatCallback;
                }

                int openCodecResult = ffmpeg.avcodec_open2(codecContext, codec, null);
                if (openCodecResult < 0)
                {
                    error = $"avcodec_open2 failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(openCodecResult)}";
                    return false;
                }

                double durationSeconds = ComputeDurationSeconds(formatContext, videoStream);
                double targetSeconds = Math.Max(0.0, targetPosition.TotalSeconds);
                if (durationSeconds > 0.0 && targetSeconds > durationSeconds)
                {
                    targetSeconds = durationSeconds;
                }

                if (targetSeconds > 0.0)
                {
                    long targetTimestamp = ComputeStreamTimestamp(targetSeconds, videoStream->time_base);
                    if (ffmpeg.av_seek_frame(formatContext, videoStreamIndex, targetTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD) >= 0)
                    {
                        ffmpeg.avcodec_flush_buffers(codecContext);
                    }
                }

                packet = ffmpeg.av_packet_alloc();
                decodedFrame = ffmpeg.av_frame_alloc();
                transferFrame = ffmpeg.av_frame_alloc();
                bestFrame = ffmpeg.av_frame_alloc();
                if (packet == null || decodedFrame == null || transferFrame == null || bestFrame == null)
                {
                    error = "Could not allocate FFmpeg video packet/frame buffers.";
                    return false;
                }

                bool hasBestFrame = false;
                double bestTimestampSeconds = 0.0;
                bool decoderFlushed = false;
                bool pendingPacket = false;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int receiveResult = ffmpeg.avcodec_receive_frame(codecContext, decodedFrame);
                    if (receiveResult >= 0)
                    {
                        AVFrame* candidateFrame = decodedFrame;
                        if (hwPixFmt != AVPixelFormat.AV_PIX_FMT_NONE && decodedFrame->format == (int)hwPixFmt)
                        {
                            ffmpeg.av_frame_unref(transferFrame);
                            int transferResult = ffmpeg.av_hwframe_transfer_data(transferFrame, decodedFrame, 0);
                            if (transferResult < 0)
                            {
                                error = $"av_hwframe_transfer_data failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(transferResult)}";
                                return false;
                            }

                            transferFrame->pts = decodedFrame->pts;
                            transferFrame->best_effort_timestamp = decodedFrame->best_effort_timestamp;
                            candidateFrame = transferFrame;
                        }

                        double frameTs = GetFrameTimestampSeconds(candidateFrame, videoStream->time_base);
                        bool hasValidTs = candidateFrame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                            || candidateFrame->pts != ffmpeg.AV_NOPTS_VALUE;

                        ffmpeg.av_frame_unref(bestFrame);
                        if (ffmpeg.av_frame_ref(bestFrame, candidateFrame) < 0)
                        {
                            error = "Could not retain decoded video frame.";
                            return false;
                        }

                        hasBestFrame = true;
                        bestTimestampSeconds = frameTs;
                        ffmpeg.av_frame_unref(decodedFrame);

                        if (targetSeconds <= 0.0 || !hasValidTs || frameTs + 0.001 >= targetSeconds)
                        {
                            break;
                        }

                        continue;
                    }

                    if (receiveResult == ffmpeg.AVERROR_EOF)
                    {
                        break;
                    }

                    if (receiveResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        error = $"avcodec_receive_frame failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(receiveResult)}";
                        return false;
                    }

                    if (decoderFlushed)
                    {
                        break;
                    }

                    if (pendingPacket)
                    {
                        int retrySend = ffmpeg.avcodec_send_packet(codecContext, packet);
                        if (retrySend == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            continue;
                        }

                        ffmpeg.av_packet_unref(packet);
                        pendingPacket = false;
                        if (retrySend < 0 && retrySend != ffmpeg.AVERROR_EOF)
                        {
                            error = $"avcodec_send_packet failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(retrySend)}";
                            return false;
                        }

                        continue;
                    }

                    int readResult = ffmpeg.av_read_frame(formatContext, packet);
                    if (readResult < 0)
                    {
                        int flushSend = ffmpeg.avcodec_send_packet(codecContext, null);
                        decoderFlushed = true;
                        if (flushSend < 0 && flushSend != ffmpeg.AVERROR_EOF && flushSend != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            break;
                        }

                        continue;
                    }

                    if (packet->stream_index != videoStreamIndex)
                    {
                        ffmpeg.av_packet_unref(packet);
                        continue;
                    }

                    int sendResult = ffmpeg.avcodec_send_packet(codecContext, packet);
                    if (sendResult == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        pendingPacket = true;
                        continue;
                    }

                    ffmpeg.av_packet_unref(packet);
                    if (sendResult < 0 && sendResult != ffmpeg.AVERROR_EOF)
                    {
                        error = $"avcodec_send_packet failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(sendResult)}";
                        return false;
                    }
                }

                if (!hasBestFrame || bestFrame->width <= 0 || bestFrame->height <= 0)
                {
                    error = "Video stream produced no decodable frames.";
                    return false;
                }

                var (dstWidth, dstHeight) = ComputeScaledSize(bestFrame->width, bestFrame->height, maxWidth, maxHeight);
                int stride = checked(dstWidth * 4);
                swsContext = ffmpeg.sws_getContext(
                    bestFrame->width,
                    bestFrame->height,
                    (AVPixelFormat)bestFrame->format,
                    dstWidth,
                    dstHeight,
                    AVPixelFormat.AV_PIX_FMT_BGRA,
                    (int)SwsFlags.SWS_BILINEAR,
                    null,
                    null,
                    null);

                if (swsContext == null)
                {
                    error = "Could not create FFmpeg SwsContext for BGRA conversion.";
                    return false;
                }

                pooledFrame = pool.Rent(dstWidth, dstHeight, stride, bestTimestampSeconds);
                byte*[] srcData = new byte*[8];
                int[] srcLinesize = new int[8];
                CopyFramePlanes(bestFrame, srcData, srcLinesize);

                fixed (byte* dstPtr = pooledFrame.DangerousGetBuffer())
                {
                    byte*[] dstData = { dstPtr, null, null, null };
                    int[] dstLinesize = { stride, 0, 0, 0 };
                    int scaledRows = ffmpeg.sws_scale(swsContext, srcData, srcLinesize, 0, bestFrame->height, dstData, dstLinesize);
                    if (scaledRows <= 0)
                    {
                        error = "FFmpeg sws_scale failed to produce output rows.";
                        return false;
                    }
                }

                bool usedHw = selectedHwType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE && hwPixFmt != AVPixelFormat.AV_PIX_FMT_NONE;
                string? hwDeviceName = usedHw ? (ffmpeg.av_hwdevice_get_type_name(selectedHwType) ?? selectedHwType.ToString()) : null;
                string codecName = ffmpeg.avcodec_get_name(codec->id) ?? codec->id.ToString();

                metadata = new VideoThumbnailMetadata(
                    dstWidth,
                    dstHeight,
                    durationSeconds,
                    bestTimestampSeconds,
                    codecName,
                    usedHw,
                    hwDeviceName);
                frame = pooledFrame;
                succeeded = true;
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!succeeded)
                {
                    pooledFrame?.Dispose();
                }

                if (swsContext != null)
                {
                    ffmpeg.sws_freeContext(swsContext);
                }

                if (bestFrame != null)
                {
                    ffmpeg.av_frame_free(&bestFrame);
                }

                if (transferFrame != null)
                {
                    ffmpeg.av_frame_free(&transferFrame);
                }

                if (decodedFrame != null)
                {
                    ffmpeg.av_frame_free(&decodedFrame);
                }

                if (packet != null)
                {
                    ffmpeg.av_packet_free(&packet);
                }

                if (codecContext != null)
                {
                    ffmpeg.avcodec_free_context(&codecContext);
                }

                if (hwDeviceContext != null)
                {
                    ffmpeg.av_buffer_unref(&hwDeviceContext);
                }

                if (formatContext != null)
                {
                    ffmpeg.avformat_close_input(&formatContext);
                }

                ioBridge?.Dispose();

                if (hwStateHandle.IsAllocated)
                {
                    hwStateHandle.Free();
                }
            }
        }

        internal static (int Width, int Height) ComputeScaledSize(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight)
        {
            if (maxWidth <= 0 || maxHeight <= 0 || (sourceWidth <= maxWidth && sourceHeight <= maxHeight))
            {
                return (Math.Max(1, sourceWidth), Math.Max(1, sourceHeight));
            }

            double scaleX = (double)maxWidth / sourceWidth;
            double scaleY = (double)maxHeight / sourceHeight;
            double scale = Math.Min(scaleX, scaleY);
            int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
            return (width, height);
        }

        internal static double ComputeDurationSeconds(AVFormatContext* formatContext, AVStream* stream)
        {
            if (stream->duration > 0 && stream->duration != ffmpeg.AV_NOPTS_VALUE && stream->time_base.den > 0)
            {
                double streamDuration = stream->duration * ffmpeg.av_q2d(stream->time_base);
                if (streamDuration > 0.0)
                {
                    return streamDuration;
                }
            }

            if (formatContext->duration > 0 && formatContext->duration != ffmpeg.AV_NOPTS_VALUE)
            {
                return formatContext->duration / (double)ffmpeg.AV_TIME_BASE;
            }

            return 0.0;
        }

        internal static double ComputeFrameRate(AVStream* stream)
        {
            if (stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0)
            {
                return ffmpeg.av_q2d(stream->avg_frame_rate);
            }

            if (stream->r_frame_rate.num > 0 && stream->r_frame_rate.den > 0)
            {
                return ffmpeg.av_q2d(stream->r_frame_rate);
            }

            return 0.0;
        }

        internal static long ComputeStreamTimestamp(double seconds, AVRational timeBase)
        {
            if (timeBase.num <= 0 || timeBase.den <= 0)
            {
                return 0L;
            }

            return (long)Math.Round(seconds * timeBase.den / timeBase.num);
        }

        internal static double GetFrameTimestampSeconds(AVFrame* frame, AVRational timeBase)
        {
            long pts = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                ? frame->best_effort_timestamp
                : frame->pts;
            if (pts == ffmpeg.AV_NOPTS_VALUE || timeBase.den <= 0)
            {
                return 0.0;
            }

            return Math.Max(0.0, pts * ffmpeg.av_q2d(timeBase));
        }

        internal static void CopyFramePlanes(AVFrame* frame, byte*[] dstData, int[] dstLinesize)
        {
            for (int i = 0; i < 8; i++)
            {
                dstData[i] = frame->data[(uint)i];
                dstLinesize[i] = frame->linesize[(uint)i];
            }
        }

        internal static AVPixelFormat SelectHardwarePixelFormat(AVCodecContext* ctx, AVPixelFormat* pixFmts)
        {
            if (ctx == null || ctx->opaque == null || pixFmts == null)
            {
                return AVPixelFormat.AV_PIX_FMT_NONE;
            }

            var state = (HwFormatState?)GCHandle.FromIntPtr((IntPtr)ctx->opaque).Target;
            if (state == null)
            {
                return AVPixelFormat.AV_PIX_FMT_NONE;
            }

            for (AVPixelFormat* p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            {
                if (*p == state.ExpectedHwPixFmt)
                {
                    return *p;
                }
            }

            return AVPixelFormat.AV_PIX_FMT_NONE;
        }

        internal sealed class HwFormatState
        {
            public AVPixelFormat ExpectedHwPixFmt { get; set; } = AVPixelFormat.AV_PIX_FMT_NONE;
        }
    }

    public sealed unsafe class FFmpegVideoFrameReader : IDisposable
    {
        private static readonly AVCodecContext_get_format HardwareFormatCallback = FFmpegVideoStreamDecoder.SelectHardwarePixelFormat;

        private readonly byte*[] _srcData = new byte*[8];
        private readonly int[] _srcLinesize = new int[8];
        private readonly byte*[] _dstData = new byte*[4];
        private readonly int[] _dstLinesize = new int[4];

        private readonly int _videoStreamIndex;
        private readonly int _maxWidth;
        private readonly int _maxHeight;
        private readonly AVCodecID _codecId;
        private readonly string _codecName;
        private readonly double _durationSeconds;
        private readonly double _frameRate;
        private readonly bool _canSeek;

        private AVFormatContext* _formatContext;
        private AVCodecContext* _codecContext;
        private AVBufferRef* _hwDeviceContext;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private AVFrame* _swFrame;
        private SwsContext* _swsContext;
        private FFmpegStreamIoBridge? _ioBridge;
        private GCHandle _hwStateHandle;

        private AVPixelFormat _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
        private AVHWDeviceType _hwDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
        private AVPixelFormat _swsSrcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        private int _swsSrcWidth;
        private int _swsSrcHeight;
        private int _outputWidth;
        private int _outputHeight;
        private double _lastTimestampSeconds;
        private bool _usedHardwareDecode;
        private string? _hardwareDeviceType;
        private bool _softwareFallbackAttempted;
        private bool _pendingPacket;
        private bool _decoderFlushed;
        private bool _disposed;

        private FFmpegVideoFrameReader(
            AVFormatContext* formatContext,
            AVCodecContext* codecContext,
            AVBufferRef* hwDeviceContext,
            AVPacket* packet,
            AVFrame* frame,
            AVFrame* swFrame,
            FFmpegStreamIoBridge? ioBridge,
            GCHandle hwStateHandle,
            int videoStreamIndex,
            AVCodecID codecId,
            string codecName,
            AVPixelFormat hwPixFmt,
            AVHWDeviceType hwDeviceType,
            int outputWidth,
            int outputHeight,
            int maxWidth,
            int maxHeight,
            double durationSeconds,
            double frameRate,
            bool canSeek)
        {
            _formatContext = formatContext;
            _codecContext = codecContext;
            _hwDeviceContext = hwDeviceContext;
            _packet = packet;
            _frame = frame;
            _swFrame = swFrame;
            _ioBridge = ioBridge;
            _hwStateHandle = hwStateHandle;
            _videoStreamIndex = videoStreamIndex;
            _codecId = codecId;
            _codecName = codecName;
            _hwPixFmt = hwPixFmt;
            _hwDeviceType = hwDeviceType;
            _usedHardwareDecode = hwDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE && hwPixFmt != AVPixelFormat.AV_PIX_FMT_NONE;
            _hardwareDeviceType = _usedHardwareDecode
                ? (ffmpeg.av_hwdevice_get_type_name(hwDeviceType) ?? hwDeviceType.ToString())
                : null;
            _outputWidth = outputWidth;
            _outputHeight = outputHeight;
            _maxWidth = maxWidth;
            _maxHeight = maxHeight;
            _durationSeconds = durationSeconds;
            _frameRate = frameRate;
            _canSeek = canSeek;
        }

        public int Width => _outputWidth;
        public int Height => _outputHeight;
        public double DurationSeconds => _durationSeconds;
        public double FrameRate => _frameRate;
        public string CodecName => _codecName;
        public bool UsedHardwareDecode => _usedHardwareDecode;
        public string? HardwareDeviceType => _hardwareDeviceType;

        public static bool TryOpen(
            string filePath,
            out FFmpegVideoFrameReader? reader,
            out string? error,
            bool allowHardwareDecode = true,
            int maxWidth = 0,
            int maxHeight = 0)
        {
            reader = null;
            error = null;

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "Video file path cannot be empty.";
                return false;
            }

            if (!File.Exists(filePath))
            {
                error = $"Video file not found: {filePath}";
                return false;
            }

            return TryOpenCore(filePath, seekableStream: null, leaveOpen: true, allowHardwareDecode, maxWidth, maxHeight, out reader, out error);
        }

        public static bool TryOpen(
            Stream seekableStream,
            bool leaveOpen,
            out FFmpegVideoFrameReader? reader,
            out string? error,
            bool allowHardwareDecode = true,
            int maxWidth = 0,
            int maxHeight = 0)
        {
            reader = null;
            error = null;

            if (seekableStream == null)
            {
                error = "Video stream cannot be null.";
                return false;
            }

            if (!seekableStream.CanRead)
            {
                error = "Video stream must be readable.";
                if (!leaveOpen)
                {
                    seekableStream.Dispose();
                }

                return false;
            }

            return TryOpenCore(filePath: null, seekableStream, leaveOpen, allowHardwareDecode, maxWidth, maxHeight, out reader, out error);
        }

        public bool TryReadNextFrame(VideoFrameBufferPool pool, out PooledVideoFrame? frame)
        {
            frame = null;
            if (_disposed || _formatContext == null || _codecContext == null || _packet == null || _frame == null || _swFrame == null)
            {
                return false;
            }

            ArgumentNullException.ThrowIfNull(pool);

            AVStream* videoStream = _formatContext->streams[_videoStreamIndex];
            while (true)
            {
                int receiveResult = ffmpeg.avcodec_receive_frame(_codecContext, _frame);
                if (receiveResult >= 0)
                {
                    AVFrame* sourceFrame = _frame;
                    if (_hwPixFmt != AVPixelFormat.AV_PIX_FMT_NONE && _frame->format == (int)_hwPixFmt)
                    {
                        ffmpeg.av_frame_unref(_swFrame);
                        int transferResult = ffmpeg.av_hwframe_transfer_data(_swFrame, _frame, 0);
                        if (transferResult < 0)
                        {
                            ffmpeg.av_frame_unref(_frame);
                            if (TryFallbackToSoftware(FFmpegHardwareAccelProbe.FormatFFmpegError(transferResult)))
                            {
                                videoStream = _formatContext->streams[_videoStreamIndex];
                                continue;
                            }

                            return false;
                        }

                        _swFrame->pts = _frame->pts;
                        _swFrame->best_effort_timestamp = _frame->best_effort_timestamp;
                        sourceFrame = _swFrame;
                    }

                    double timestampSeconds = FFmpegVideoStreamDecoder.GetFrameTimestampSeconds(sourceFrame, videoStream->time_base);
                    _lastTimestampSeconds = timestampSeconds;

                    bool converted = TryConvertFrame(sourceFrame, timestampSeconds, pool, out frame);
                    ffmpeg.av_frame_unref(_frame);
                    if (sourceFrame == _swFrame)
                    {
                        ffmpeg.av_frame_unref(_swFrame);
                    }

                    return converted;
                }

                if (receiveResult == ffmpeg.AVERROR_EOF)
                {
                    return false;
                }

                if (receiveResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    if (_usedHardwareDecode && TryFallbackToSoftware(FFmpegHardwareAccelProbe.FormatFFmpegError(receiveResult)))
                    {
                        videoStream = _formatContext->streams[_videoStreamIndex];
                        continue;
                    }

                    return false;
                }

                if (_decoderFlushed)
                {
                    return false;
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
                    if (retrySend < 0 && retrySend != ffmpeg.AVERROR_EOF)
                    {
                        if (_usedHardwareDecode && TryFallbackToSoftware(FFmpegHardwareAccelProbe.FormatFFmpegError(retrySend)))
                        {
                            videoStream = _formatContext->streams[_videoStreamIndex];
                            continue;
                        }

                        return false;
                    }

                    continue;
                }

                int readResult = ffmpeg.av_read_frame(_formatContext, _packet);
                if (readResult < 0)
                {
                    int flushSend = ffmpeg.avcodec_send_packet(_codecContext, null);
                    _decoderFlushed = true;
                    if (flushSend < 0 && flushSend != ffmpeg.AVERROR_EOF && flushSend != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        return false;
                    }

                    continue;
                }

                if (_packet->stream_index != _videoStreamIndex)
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
                if (sendResult < 0 && sendResult != ffmpeg.AVERROR_EOF)
                {
                    if (_usedHardwareDecode && TryFallbackToSoftware(FFmpegHardwareAccelProbe.FormatFFmpegError(sendResult)))
                    {
                        videoStream = _formatContext->streams[_videoStreamIndex];
                        continue;
                    }

                    return false;
                }
            }
        }

        public bool TrySeek(TimeSpan position)
        {
            if (_disposed || !_canSeek || _formatContext == null || _codecContext == null || _packet == null)
            {
                return false;
            }

            double targetSeconds = Math.Max(0.0, position.TotalSeconds);
            if (_durationSeconds > 0.0 && targetSeconds > _durationSeconds)
            {
                targetSeconds = _durationSeconds;
            }

            AVStream* videoStream = _formatContext->streams[_videoStreamIndex];
            long targetTimestamp = FFmpegVideoStreamDecoder.ComputeStreamTimestamp(targetSeconds, videoStream->time_base);
            if (ffmpeg.av_seek_frame(_formatContext, _videoStreamIndex, targetTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
            {
                return false;
            }

            ffmpeg.avcodec_flush_buffers(_codecContext);
            ffmpeg.av_packet_unref(_packet);
            _pendingPacket = false;
            _decoderFlushed = false;
            _lastTimestampSeconds = targetSeconds;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_swsContext != null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            if (_swFrame != null)
            {
                fixed (AVFrame** ptr = &_swFrame)
                {
                    ffmpeg.av_frame_free(ptr);
                }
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

            if (_codecContext != null)
            {
                fixed (AVCodecContext** ptr = &_codecContext)
                {
                    ffmpeg.avcodec_free_context(ptr);
                }
            }

            if (_hwDeviceContext != null)
            {
                fixed (AVBufferRef** ptr = &_hwDeviceContext)
                {
                    ffmpeg.av_buffer_unref(ptr);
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

            if (_hwStateHandle.IsAllocated)
            {
                _hwStateHandle.Free();
            }
        }

        private bool TryConvertFrame(AVFrame* sourceFrame, double timestampSeconds, VideoFrameBufferPool pool, out PooledVideoFrame? frame)
        {
            frame = null;
            int srcWidth = sourceFrame->width;
            int srcHeight = sourceFrame->height;
            var srcFormat = (AVPixelFormat)sourceFrame->format;
            if (srcWidth <= 0 || srcHeight <= 0 || srcFormat == AVPixelFormat.AV_PIX_FMT_NONE)
            {
                return false;
            }

            if (_swsContext == null || _swsSrcWidth != srcWidth || _swsSrcHeight != srcHeight || _swsSrcFormat != srcFormat)
            {
                if (_swsContext != null)
                {
                    ffmpeg.sws_freeContext(_swsContext);
                    _swsContext = null;
                }

                var (dstWidth, dstHeight) = FFmpegVideoStreamDecoder.ComputeScaledSize(srcWidth, srcHeight, _maxWidth, _maxHeight);
                _swsContext = ffmpeg.sws_getContext(
                    srcWidth,
                    srcHeight,
                    srcFormat,
                    dstWidth,
                    dstHeight,
                    AVPixelFormat.AV_PIX_FMT_BGRA,
                    (int)SwsFlags.SWS_BILINEAR,
                    null,
                    null,
                    null);

                if (_swsContext == null)
                {
                    return false;
                }

                _swsSrcWidth = srcWidth;
                _swsSrcHeight = srcHeight;
                _swsSrcFormat = srcFormat;
                _outputWidth = dstWidth;
                _outputHeight = dstHeight;
            }

            int stride = checked(_outputWidth * 4);
            PooledVideoFrame pooledFrame = pool.Rent(_outputWidth, _outputHeight, stride, timestampSeconds);
            bool succeeded = false;
            try
            {
                FFmpegVideoStreamDecoder.CopyFramePlanes(sourceFrame, _srcData, _srcLinesize);
                fixed (byte* dstPtr = pooledFrame.DangerousGetBuffer())
                {
                    _dstData[0] = dstPtr;
                    _dstData[1] = null;
                    _dstData[2] = null;
                    _dstData[3] = null;
                    _dstLinesize[0] = stride;
                    _dstLinesize[1] = 0;
                    _dstLinesize[2] = 0;
                    _dstLinesize[3] = 0;

                    int rows = ffmpeg.sws_scale(_swsContext, _srcData, _srcLinesize, 0, srcHeight, _dstData, _dstLinesize);
                    if (rows <= 0)
                    {
                        return false;
                    }
                }

                frame = pooledFrame;
                succeeded = true;
                return true;
            }
            finally
            {
                if (!succeeded)
                {
                    pooledFrame.Dispose();
                }
            }
        }

        private bool TryFallbackToSoftware(string reason)
        {
            if (_softwareFallbackAttempted || _formatContext == null || _packet == null)
            {
                return false;
            }

            _softwareFallbackAttempted = true;
            if (_hwDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
            {
                FFmpegHardwareAccelProbe.RecordHardwareCodecFailure(_hwDeviceType, _codecId, reason);
            }

            if (_swsContext != null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            _swsSrcWidth = 0;
            _swsSrcHeight = 0;
            _swsSrcFormat = AVPixelFormat.AV_PIX_FMT_NONE;

            if (_codecContext != null)
            {
                fixed (AVCodecContext** ptr = &_codecContext)
                {
                    ffmpeg.avcodec_free_context(ptr);
                }
            }

            if (_hwDeviceContext != null)
            {
                fixed (AVBufferRef** ptr = &_hwDeviceContext)
                {
                    ffmpeg.av_buffer_unref(ptr);
                }
            }

            if (_hwStateHandle.IsAllocated)
            {
                _hwStateHandle.Free();
            }

            _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            _hwDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
            _usedHardwareDecode = false;
            _hardwareDeviceType = null;

            AVStream* videoStream = _formatContext->streams[_videoStreamIndex];
            AVCodec* codec = ffmpeg.avcodec_find_decoder(videoStream->codecpar->codec_id);
            if (codec == null)
            {
                return false;
            }

            AVCodecContext* newCodecContext = ffmpeg.avcodec_alloc_context3(codec);
            if (newCodecContext == null)
            {
                return false;
            }

            if (ffmpeg.avcodec_parameters_to_context(newCodecContext, videoStream->codecpar) < 0
                || ffmpeg.avcodec_open2(newCodecContext, codec, null) < 0)
            {
                ffmpeg.avcodec_free_context(&newCodecContext);
                return false;
            }

            _codecContext = newCodecContext;
            ffmpeg.av_packet_unref(_packet);
            _pendingPacket = false;
            _decoderFlushed = false;

            if (_canSeek)
            {
                long ts = FFmpegVideoStreamDecoder.ComputeStreamTimestamp(Math.Max(0.0, _lastTimestampSeconds), videoStream->time_base);
                if (ffmpeg.av_seek_frame(_formatContext, _videoStreamIndex, ts, ffmpeg.AVSEEK_FLAG_BACKWARD) >= 0)
                {
                    ffmpeg.avcodec_flush_buffers(_codecContext);
                }
            }

            return true;
        }

        private static bool TryOpenCore(
            string? filePath,
            Stream? seekableStream,
            bool leaveOpen,
            bool allowHardwareDecode,
            int maxWidth,
            int maxHeight,
            out FFmpegVideoFrameReader? reader,
            out string? error)
        {
            reader = null;
            error = null;

            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;
            AVBufferRef* hwDeviceContext = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            AVFrame* swFrame = null;
            FFmpegStreamIoBridge? ioBridge = null;
            GCHandle hwStateHandle = default;
            bool ownedByReader = false;

            try
            {
                FFmpegNativeBootstrap.Initialize();

                if (seekableStream != null)
                {
                    formatContext = ffmpeg.avformat_alloc_context();
                    if (formatContext == null)
                    {
                        if (!leaveOpen)
                        {
                            seekableStream.Dispose();
                        }

                        error = "Could not allocate FFmpeg format context.";
                        return false;
                    }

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

                int infoResult = ffmpeg.avformat_find_stream_info(formatContext, null);
                if (infoResult < 0)
                {
                    error = $"avformat_find_stream_info failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(infoResult)}";
                    return false;
                }

                AVCodec* codec = null;
                int videoStreamIndex = ffmpeg.av_find_best_stream(formatContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
                if (videoStreamIndex < 0 || codec == null)
                {
                    error = "No decodable video stream was found.";
                    return false;
                }

                AVStream* videoStream = formatContext->streams[videoStreamIndex];
                AVPixelFormat hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
                AVHWDeviceType hwDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

                bool opened = false;
                if (allowHardwareDecode)
                {
                    opened = TryOpenCodecContext(
                        codec,
                        videoStream->codecpar,
                        useHardware: true,
                        out codecContext,
                        out hwDeviceContext,
                        out hwStateHandle,
                        out hwPixFmt,
                        out hwDeviceType,
                        out string? hwError);

                    if (!opened && hwDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
                    {
                        FFmpegHardwareAccelProbe.RecordHardwareCodecFailure(hwDeviceType, codec->id, hwError ?? "open failed");
                    }
                }

                if (!opened)
                {
                    hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
                    hwDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
                    opened = TryOpenCodecContext(
                        codec,
                        videoStream->codecpar,
                        useHardware: false,
                        out codecContext,
                        out hwDeviceContext,
                        out hwStateHandle,
                        out _,
                        out _,
                        out error);
                }

                if (!opened || codecContext == null)
                {
                    return false;
                }

                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                swFrame = ffmpeg.av_frame_alloc();
                if (packet == null || frame == null || swFrame == null)
                {
                    error = "Could not allocate FFmpeg packet/frame buffers.";
                    return false;
                }

                int nativeW = videoStream->codecpar->width > 0 ? videoStream->codecpar->width : codecContext->width;
                int nativeH = videoStream->codecpar->height > 0 ? videoStream->codecpar->height : codecContext->height;
                var (outW, outH) = FFmpegVideoStreamDecoder.ComputeScaledSize(nativeW, nativeH, maxWidth, maxHeight);
                double durationSeconds = FFmpegVideoStreamDecoder.ComputeDurationSeconds(formatContext, videoStream);
                double frameRate = FFmpegVideoStreamDecoder.ComputeFrameRate(videoStream);
                string codecName = ffmpeg.avcodec_get_name(codec->id) ?? codec->id.ToString();
                bool canSeek = seekableStream == null || seekableStream.CanSeek;

                reader = new FFmpegVideoFrameReader(
                    formatContext,
                    codecContext,
                    hwDeviceContext,
                    packet,
                    frame,
                    swFrame,
                    ioBridge,
                    hwStateHandle,
                    videoStreamIndex,
                    codec->id,
                    codecName,
                    hwPixFmt,
                    hwDeviceType,
                    outW,
                    outH,
                    maxWidth,
                    maxHeight,
                    durationSeconds,
                    frameRate,
                    canSeek);

                ownedByReader = true;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!ownedByReader)
                {
                    if (swFrame != null)
                    {
                        ffmpeg.av_frame_free(&swFrame);
                    }

                    if (frame != null)
                    {
                        ffmpeg.av_frame_free(&frame);
                    }

                    if (packet != null)
                    {
                        ffmpeg.av_packet_free(&packet);
                    }

                    if (codecContext != null)
                    {
                        ffmpeg.avcodec_free_context(&codecContext);
                    }

                    if (hwDeviceContext != null)
                    {
                        ffmpeg.av_buffer_unref(&hwDeviceContext);
                    }

                    if (formatContext != null)
                    {
                        ffmpeg.avformat_close_input(&formatContext);
                    }

                    ioBridge?.Dispose();

                    if (hwStateHandle.IsAllocated)
                    {
                        hwStateHandle.Free();
                    }
                }
            }
        }

        private static bool TryOpenCodecContext(
            AVCodec* codec,
            AVCodecParameters* codecParameters,
            bool useHardware,
            out AVCodecContext* codecContext,
            out AVBufferRef* hwDeviceContext,
            out GCHandle hwStateHandle,
            out AVPixelFormat hwPixFmt,
            out AVHWDeviceType hwDeviceType,
            out string? error)
        {
            codecContext = null;
            hwDeviceContext = null;
            hwStateHandle = default;
            hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            hwDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
            error = null;

            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            if (ctx == null)
            {
                error = "Could not allocate video decoder context.";
                return false;
            }

            AVBufferRef* localHwDeviceContext = null;
            bool succeeded = false;
            try
            {
                int paramResult = ffmpeg.avcodec_parameters_to_context(ctx, codecParameters);
                if (paramResult < 0)
                {
                    error = $"avcodec_parameters_to_context failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(paramResult)}";
                    return false;
                }

                if (useHardware && FFmpegHardwareAccelProbe.TryCreateCodecHardwareContext(
                        codec,
                        ctx,
                        out localHwDeviceContext,
                        out hwPixFmt,
                        out hwDeviceType))
                {
                    var state = new FFmpegVideoStreamDecoder.HwFormatState { ExpectedHwPixFmt = hwPixFmt };
                    hwStateHandle = GCHandle.Alloc(state);
                    ctx->opaque = (void*)GCHandle.ToIntPtr(hwStateHandle);
                    ctx->get_format = HardwareFormatCallback;
                }

                int openResult = ffmpeg.avcodec_open2(ctx, codec, null);
                if (openResult < 0)
                {
                    error = $"avcodec_open2 failed: {FFmpegHardwareAccelProbe.FormatFFmpegError(openResult)}";
                    return false;
                }

                codecContext = ctx;
                hwDeviceContext = localHwDeviceContext;
                succeeded = true;
                return true;
            }
            finally
            {
                if (!succeeded)
                {
                    ffmpeg.avcodec_free_context(&ctx);
                    if (localHwDeviceContext != null)
                    {
                        ffmpeg.av_buffer_unref(&localHwDeviceContext);
                    }

                    if (hwStateHandle.IsAllocated)
                    {
                        hwStateHandle.Free();
                    }
                }
            }
        }
    }
}
