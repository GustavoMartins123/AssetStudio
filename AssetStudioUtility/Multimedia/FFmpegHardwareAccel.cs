#nullable enable
using FFmpeg.AutoGen;
using FFmpegVideoPlayer.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio.Multimedia
{
    internal static class FFmpegNativeBootstrap
    {
        private static readonly object InitLock = new();

        public static void Initialize()
        {
            if (FFmpegInitializer.IsInitialized)
            {
                return;
            }

            lock (InitLock)
            {
                if (FFmpegInitializer.IsInitialized)
                {
                    return;
                }

                string? localPath = FindBundledPath();
                FFmpegInitializer.Initialize(localPath, autoInstall: false, useBundledBinaries: true);
            }
        }

        private static string? FindBundledPath()
        {
            string baseDir = AppContext.BaseDirectory;
            foreach (string candidate in GetCandidateDirectories(baseDir))
            {
                if (HasRequiredLibraries(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static IEnumerable<string> GetCandidateDirectories(string baseDir)
        {
            foreach (string envVar in new[] { "ASSETSTUDIO_FFMPEG_DIR", "FFMPEG_LINUX_DIR", "ASSETSTUDIO_FFMPEG_SOURCE_DIR" })
            {
                string? overrideDir = Environment.GetEnvironmentVariable(envVar);
                if (!string.IsNullOrWhiteSpace(overrideDir))
                {
                    yield return overrideDir.Trim();
                }
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                yield return baseDir;
                yield return Path.Combine(baseDir, Environment.Is64BitProcess ? "x64" : "x86");
                yield return Path.Combine(baseDir, "ffmpeg");
                yield return Path.Combine(baseDir, "runtimes", Environment.Is64BitProcess ? "win-x64" : "win-x86", "native");
                yield break;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                string archFolder = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
                string ridFolder = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

                yield return baseDir;
                yield return Path.Combine(baseDir, archFolder, "ffmpeg");
                yield return Path.Combine(baseDir, "x64", "ffmpeg");
                yield return Path.Combine(baseDir, "ffmpeg");
                yield return Path.Combine(baseDir, "runtimes", ridFolder, "native");
                yield return Path.Combine(baseDir, "runtimes", "linux-x64", "native");
                yield return Path.Combine(baseDir, "runtimes", "linux-arm64", "native");
                yield return "/usr/lib/x86_64-linux-gnu";
                yield return "/usr/lib/aarch64-linux-gnu";
                yield return "/usr/lib64";
                yield return "/usr/lib";
                yield return "/usr/local/lib";
                yield break;
            }

            yield return baseDir;
            yield return Path.Combine(baseDir, "ffmpeg");
            yield return Path.Combine(baseDir, "runtimes", "osx-x64", "native");
            yield return Path.Combine(baseDir, "runtimes", "osx-arm64", "native");
        }

        private static bool HasRequiredLibraries(string directory)
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return File.Exists(Path.Combine(directory, "avcodec-62.dll"));
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return File.Exists(Path.Combine(directory, "libavcodec.so.62"));
            }

            return File.Exists(Path.Combine(directory, "libavcodec.62.dylib"));
        }
    }

    public sealed record FFmpegHardwareAccelCapabilities(
        bool IsAvailable,
        IReadOnlyList<string> AvailableDeviceTypes,
        string? PreferredDeviceType);

    public sealed unsafe class FFmpegHardwareAccelProbe
    {
        private const int AvCodecHwConfigMethodHwDeviceCtx = 1;

        private static readonly object ProbeLock = new();
        private static readonly ConcurrentDictionary<(AVHWDeviceType DeviceType, AVCodecID CodecId), string> FailedCodecPairs = new();

        private static FFmpegHardwareAccelCapabilities? s_cachedCapabilities;
        private static AVHWDeviceType[]? s_orderedAvailableTypes;

        private FFmpegHardwareAccelProbe()
        {
        }

        public static FFmpegHardwareAccelCapabilities GetCapabilities()
        {
            EnsureProbed(out FFmpegHardwareAccelCapabilities capabilities, out _);
            return capabilities;
        }

        public static bool IsCodecPairFailed(AVHWDeviceType deviceType, AVCodecID codecId)
        {
            return FailedCodecPairs.ContainsKey((deviceType, codecId));
        }

        public static void RecordHardwareCodecFailure(AVHWDeviceType deviceType, AVCodecID codecId, string reason)
        {
            if (deviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
            {
                return;
            }

            string normalizedReason = string.IsNullOrWhiteSpace(reason) ? "unknown failure" : reason;
            if (FailedCodecPairs.TryAdd((deviceType, codecId), normalizedReason))
            {
                string deviceName = ffmpeg.av_hwdevice_get_type_name(deviceType) ?? deviceType.ToString();
                string codecName = ffmpeg.avcodec_get_name(codecId) ?? codecId.ToString();
                Logger.Warning($"FFmpeg hardware decode unavailable for {codecName} on {deviceName}: {normalizedReason}; falling back to software.");
            }
        }

        public static bool TryCreateCodecHardwareContext(
            AVCodec* codec,
            AVCodecContext* codecCtx,
            out AVBufferRef* hwDeviceCtx,
            out AVPixelFormat hwPixFmt,
            out AVHWDeviceType selectedType)
        {
            hwDeviceCtx = null;
            hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            selectedType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

            if (codec == null || codecCtx == null)
            {
                return false;
            }

            EnsureProbed(out _, out AVHWDeviceType[] availableTypes);
            if (availableTypes.Length == 0)
            {
                return false;
            }

            for (int t = 0; t < availableTypes.Length; t++)
            {
                AVHWDeviceType candidate = availableTypes[t];
                if (FailedCodecPairs.ContainsKey((candidate, codec->id)))
                {
                    continue;
                }

                AVPixelFormat candidatePixFmt = FindHardwarePixelFormat(codec, candidate);
                if (candidatePixFmt == AVPixelFormat.AV_PIX_FMT_NONE)
                {
                    continue;
                }

                AVBufferRef* createdCtx = null;
                int createResult = ffmpeg.av_hwdevice_ctx_create(&createdCtx, candidate, null, null, 0);
                if (createResult < 0 || createdCtx == null)
                {
                    if (createdCtx != null)
                    {
                        ffmpeg.av_buffer_unref(&createdCtx);
                    }

                    RecordHardwareCodecFailure(candidate, codec->id, FormatFFmpegError(createResult));
                    continue;
                }

                AVBufferRef* codecDeviceRef = ffmpeg.av_buffer_ref(createdCtx);
                if (codecDeviceRef == null)
                {
                    ffmpeg.av_buffer_unref(&createdCtx);
                    RecordHardwareCodecFailure(candidate, codec->id, "av_buffer_ref returned null");
                    continue;
                }

                codecCtx->hw_device_ctx = codecDeviceRef;
                hwDeviceCtx = createdCtx;
                hwPixFmt = candidatePixFmt;
                selectedType = candidate;
                return true;
            }

            return false;
        }

        internal static string FormatFFmpegError(int error)
        {
            byte* buffer = stackalloc byte[1024];
            ffmpeg.av_strerror(error, buffer, 1024UL);
            return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? error.ToString();
        }

        private static void EnsureProbed(
            out FFmpegHardwareAccelCapabilities capabilities,
            out AVHWDeviceType[] availableTypes)
        {
            FFmpegHardwareAccelCapabilities? cachedCaps = s_cachedCapabilities;
            AVHWDeviceType[]? cachedTypes = s_orderedAvailableTypes;
            if (cachedCaps != null && cachedTypes != null)
            {
                capabilities = cachedCaps;
                availableTypes = cachedTypes;
                return;
            }

            lock (ProbeLock)
            {
                if (s_cachedCapabilities != null && s_orderedAvailableTypes != null)
                {
                    capabilities = s_cachedCapabilities;
                    availableTypes = s_orderedAvailableTypes;
                    return;
                }

                try
                {
                    FFmpegNativeBootstrap.Initialize();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"FFmpeg initialization failed during hardware accel probe: {ex.Message}");
                    availableTypes = Array.Empty<AVHWDeviceType>();
                    capabilities = new FFmpegHardwareAccelCapabilities(false, Array.Empty<string>(), null);
                    return;
                }

                var compiledTypes = new HashSet<AVHWDeviceType>();
                AVHWDeviceType current = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
                while ((current = ffmpeg.av_hwdevice_iterate_types(current)) != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
                {
                    compiledTypes.Add(current);
                }

                var workingTypes = new List<AVHWDeviceType>();
                var workingNames = new List<string>();
                AVHWDeviceType[] preferenceOrder = GetPlatformPreferredOrder();

                for (int i = 0; i < preferenceOrder.Length; i++)
                {
                    AVHWDeviceType candidate = preferenceOrder[i];
                    if (!compiledTypes.Contains(candidate))
                    {
                        continue;
                    }

                    AVBufferRef* probeCtx = null;
                    try
                    {
                        int result = ffmpeg.av_hwdevice_ctx_create(&probeCtx, candidate, null, null, 0);
                        if (result >= 0 && probeCtx != null)
                        {
                            workingTypes.Add(candidate);
                            string name = ffmpeg.av_hwdevice_get_type_name(candidate) ?? candidate.ToString();
                            workingNames.Add(name);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (probeCtx != null)
                        {
                            ffmpeg.av_buffer_unref(&probeCtx);
                        }
                    }
                }

                availableTypes = workingTypes.ToArray();
                capabilities = new FFmpegHardwareAccelCapabilities(
                    workingNames.Count > 0,
                    workingNames.AsReadOnly(),
                    workingNames.Count > 0 ? workingNames[0] : null);

                s_orderedAvailableTypes = availableTypes;
                s_cachedCapabilities = capabilities;
            }
        }

        private static AVHWDeviceType[] GetPlatformPreferredOrder()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new[]
                {
                    AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_QSV,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN
                };
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return new[]
                {
                    AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_QSV,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN
                };
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return new[]
                {
                    AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX
                };
            }

            return Array.Empty<AVHWDeviceType>();
        }

        private static AVPixelFormat FindHardwarePixelFormat(AVCodec* codec, AVHWDeviceType deviceType)
        {
            for (int index = 0; ; index++)
            {
                AVCodecHWConfig* config = ffmpeg.avcodec_get_hw_config(codec, index);
                if (config == null)
                {
                    return AVPixelFormat.AV_PIX_FMT_NONE;
                }

                if ((config->methods & AvCodecHwConfigMethodHwDeviceCtx) != 0 && config->device_type == deviceType)
                {
                    return config->pix_fmt;
                }
            }
        }
    }

    internal sealed unsafe class FFmpegStreamIoBridge : IDisposable
    {
        private const int DefaultBufferSize = 65536;
        private const int AvSeekForce = 0x20000;
        private const int ErrnoEio = 5;

        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly long _baseOffset;
        private readonly avio_alloc_context_read_packet _readDelegate;
        private readonly avio_alloc_context_seek? _seekDelegate;
        private GCHandle _selfHandle;
        private AVIOContext* _avioContext;
        private bool _disposed;

        private FFmpegStreamIoBridge(Stream stream, bool leaveOpen)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;
            _baseOffset = stream.CanSeek ? stream.Position : 0L;
            _readDelegate = ReadPacketCallback;
            _seekDelegate = stream.CanSeek ? SeekCallback : null;
        }

        public static bool TryAttach(
            Stream stream,
            bool leaveOpen,
            AVFormatContext* formatContext,
            out FFmpegStreamIoBridge? bridge,
            out string? error)
        {
            bridge = null;
            error = null;

            if (stream == null || !stream.CanRead)
            {
                error = "Input stream must be readable.";
                if (stream != null && !leaveOpen)
                {
                    stream.Dispose();
                }

                return false;
            }

            if (formatContext == null)
            {
                error = "FFmpeg format context was null.";
                if (!leaveOpen)
                {
                    stream.Dispose();
                }

                return false;
            }

            var created = new FFmpegStreamIoBridge(stream, leaveOpen);
            created._selfHandle = GCHandle.Alloc(created);

            byte* ioBuffer = (byte*)ffmpeg.av_malloc((ulong)DefaultBufferSize);
            if (ioBuffer == null)
            {
                created.Dispose();
                error = "Could not allocate FFmpeg AVIO buffer.";
                return false;
            }

            avio_alloc_context_seek_func seekFunc = created._seekDelegate != null
                ? (avio_alloc_context_seek_func)created._seekDelegate
                : default;

            AVIOContext* avioContext = ffmpeg.avio_alloc_context(
                ioBuffer,
                DefaultBufferSize,
                0,
                (void*)GCHandle.ToIntPtr(created._selfHandle),
                created._readDelegate,
                default,
                seekFunc);

            if (avioContext == null)
            {
                ffmpeg.av_free(ioBuffer);
                created.Dispose();
                error = "Could not allocate FFmpeg AVIOContext.";
                return false;
            }

            created._avioContext = avioContext;
            formatContext->pb = avioContext;
            formatContext->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            bridge = created;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_avioContext != null)
            {
                ffmpeg.av_freep(&_avioContext->buffer);
                fixed (AVIOContext** ptr = &_avioContext)
                {
                    ffmpeg.avio_context_free(ptr);
                }
            }

            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }

            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }

        private static int ReadPacketCallback(void* opaque, byte* buffer, int bufferSize)
        {
            if (opaque == null || buffer == null || bufferSize <= 0)
            {
                return ffmpeg.AVERROR(ErrnoEio);
            }

            try
            {
                var self = (FFmpegStreamIoBridge)GCHandle.FromIntPtr((IntPtr)opaque).Target!;
                int bytesRead = self._stream.Read(new Span<byte>(buffer, bufferSize));
                return bytesRead <= 0 ? ffmpeg.AVERROR_EOF : bytesRead;
            }
            catch
            {
                return ffmpeg.AVERROR(ErrnoEio);
            }
        }

        private static long SeekCallback(void* opaque, long offset, int whence)
        {
            if (opaque == null)
            {
                return -1L;
            }

            try
            {
                var self = (FFmpegStreamIoBridge)GCHandle.FromIntPtr((IntPtr)opaque).Target!;
                if (!self._stream.CanSeek)
                {
                    return -1L;
                }

                if (whence == ffmpeg.AVSEEK_SIZE)
                {
                    return Math.Max(0L, self._stream.Length - self._baseOffset);
                }

                int mode = whence & ~AvSeekForce;
                long targetPosition;
                switch (mode)
                {
                    case 0:
                        targetPosition = checked(self._baseOffset + offset);
                        break;
                    case 1:
                        targetPosition = checked(self._stream.Position + offset);
                        break;
                    case 2:
                        targetPosition = checked(self._stream.Length + offset);
                        break;
                    default:
                        return -1L;
                }

                if (targetPosition < self._baseOffset)
                {
                    return -1L;
                }

                return self._stream.Seek(targetPosition, SeekOrigin.Begin) - self._baseOffset;
            }
            catch
            {
                return -1L;
            }
        }
    }
}
