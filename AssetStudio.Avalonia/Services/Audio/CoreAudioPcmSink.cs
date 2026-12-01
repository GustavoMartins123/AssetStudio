using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Native macOS CoreAudio AudioQueue PCM output sink (<c>AudioToolbox.framework</c>).
    /// Uses Apple's official non-deprecated C ABI (works identically on Intel x64 and Apple Silicon arm64)
    /// with native hardware/mixer volume, pause/resume, reset, and recycled buffer queue.
    /// </summary>
    public sealed class CoreAudioPcmSink : IPcmStreamSink
    {
        private const string AudioToolboxFramework = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
        private const uint AudioFormatLinearPcm = 0x6C70636D; // 'lpcm'
        private const uint LinearPcmFormatFlagIsSignedInteger = 1u << 2;
        private const uint LinearPcmFormatFlagIsPacked = 1u << 3;
        private const uint AudioQueueParamVolume = 1u;
        private const int BufferCount = 6;

        [StructLayout(LayoutKind.Sequential)]
        private struct AudioStreamBasicDescription
        {
            public double SampleRate;
            public uint FormatID;
            public uint FormatFlags;
            public uint BytesPerPacket;
            public uint FramesPerPacket;
            public uint BytesPerFrame;
            public uint ChannelsPerFrame;
            public uint BitsPerChannel;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AudioQueueBuffer
        {
            public uint AudioDataBytesCapacity;
            public IntPtr AudioData;
            public uint AudioDataByteSize;
            public IntPtr UserData;
            public uint PacketDescriptionCapacity;
            public IntPtr PacketDescriptions;
            public uint PacketDescriptionCount;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AudioQueueOutputCallback(IntPtr inUserData, IntPtr inAQ, IntPtr inBuffer);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueNewOutput(
            ref AudioStreamBasicDescription inFormat,
            AudioQueueOutputCallback inCallbackProc,
            IntPtr inUserData,
            IntPtr inCallbackRunLoop,
            IntPtr inCallbackRunLoopMode,
            uint inFlags,
            out IntPtr outAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueAllocateBuffer(IntPtr inAQ, uint inBufferByteSize, out IntPtr outBuffer);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueEnqueueBuffer(IntPtr inAQ, IntPtr inBuffer, uint inNumPacketDescs, IntPtr inPacketDescs);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueStart(IntPtr inAQ, IntPtr inStartTime);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueuePause(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueReset(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueFlush(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueSetParameter(IntPtr inAQ, uint inParamID, float inValue);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl)]
        private static extern int AudioQueueDispose(IntPtr inAQ, [MarshalAs(UnmanagedType.U1)] bool inImmediate);

        private readonly object _queueLock = new();
        private readonly ConcurrentQueue<IntPtr> _freeBuffers = new();
        private readonly SemaphoreSlim _freeBufferSignal = new(0, BufferCount);
        private readonly ManualResetEventSlim _drainedSignal = new(initialState: true);
        private readonly AudioQueueOutputCallback _callbackDelegate;
        private readonly int _bufferByteCapacity;

        private IntPtr _queue;
        private int _activeBufferCount;
        private long _bufferedBytes;
        private bool _started;
        private bool _paused;
        private int _closed;

        private CoreAudioPcmSink(PcmWaveFormat format, int bufferByteCapacity)
        {
            Format = format;
            _bufferByteCapacity = bufferByteCapacity;
            _callbackDelegate = OnBufferCompleted;
        }

        public string SinkName => "CoreAudio PCM";

        public PcmWaveFormat Format { get; }

        public bool SupportsNativeVolume => true;

        public bool SupportsNativePause => true;

        public static bool TryOpen(PcmWaveFormat format, out CoreAudioPcmSink? sink, out string? error)
        {
            sink = null;
            if (!OperatingSystem.IsMacOS())
            {
                error = "CoreAudio sink is only supported on macOS.";
                return false;
            }

            if (!format.IsValid)
            {
                error = $"Unsupported CoreAudio PCM format: {format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample}-bit.";
                return false;
            }

            try
            {
                var bufferCapacity = Math.Max(
                    Math.Max(4096, format.BlockAlign * 64),
                    format.AlignByteCount(format.ByteRate / 25)); // ~40 ms per AudioQueue buffer

                var candidate = new CoreAudioPcmSink(format, bufferCapacity);
                var formatFlags = format.BitsPerSample == 8
                    ? LinearPcmFormatFlagIsPacked
                    : LinearPcmFormatFlagIsSignedInteger | LinearPcmFormatFlagIsPacked;

                var asbd = new AudioStreamBasicDescription
                {
                    SampleRate = format.SampleRate,
                    FormatID = AudioFormatLinearPcm,
                    FormatFlags = formatFlags,
                    BytesPerPacket = (uint)format.BlockAlign,
                    FramesPerPacket = 1,
                    BytesPerFrame = (uint)format.BlockAlign,
                    ChannelsPerFrame = (uint)format.Channels,
                    BitsPerChannel = (uint)format.BitsPerSample,
                    Reserved = 0
                };

                var status = AudioQueueNewOutput(
                    ref asbd,
                    candidate._callbackDelegate,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0,
                    out var queue);

                if (status != 0 || queue == IntPtr.Zero)
                {
                    candidate.Dispose();
                    error = $"CoreAudio AudioQueueNewOutput failed (OSStatus {status}).";
                    return false;
                }

                candidate._queue = queue;

                for (var i = 0; i < BufferCount; i++)
                {
                    status = AudioQueueAllocateBuffer(queue, (uint)bufferCapacity, out var bufferPtr);
                    if (status != 0 || bufferPtr == IntPtr.Zero)
                    {
                        candidate.Dispose();
                        error = $"CoreAudio AudioQueueAllocateBuffer failed (OSStatus {status}).";
                        return false;
                    }

                    candidate._freeBuffers.Enqueue(bufferPtr);
                    candidate._freeBufferSignal.Release();
                }

                sink = candidate;
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                error = $"CoreAudio AudioToolbox framework unavailable: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = $"CoreAudio initialization failed: {ex.Message}";
                return false;
            }
        }

        public static bool IsAvailable(out string? error)
        {
            if (TryOpen(new PcmWaveFormat(44100, 2, 16), out var probe, out error) && probe != null)
            {
                probe.Dispose();
                return true;
            }

            return false;
        }

        public void SetVolume(float volume)
        {
            var clamped = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 0f;
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                AudioQueueSetParameter(_queue, AudioQueueParamVolume, clamped);
            }
        }

        public unsafe bool Write(ReadOnlySpan<byte> pcmBytes)
        {
            if (pcmBytes.IsEmpty || Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            var offset = 0;
            while (offset < pcmBytes.Length)
            {
                if (Volatile.Read(ref _closed) != 0)
                {
                    return false;
                }

                try
                {
                    if (!_freeBufferSignal.Wait(100))
                    {
                        continue;
                    }
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                if (Volatile.Read(ref _closed) != 0 || !_freeBuffers.TryDequeue(out var bufferPtr))
                {
                    return false;
                }

                var chunkLength = Math.Min(_bufferByteCapacity, pcmBytes.Length - offset);
                chunkLength = Format.AlignByteCount(chunkLength);
                if (chunkLength <= 0)
                {
                    TryReturnFreeBuffer(bufferPtr);
                    break;
                }

                int copyCount;
                int status;
                lock (_queueLock)
                {
                    if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                    {
                        TryReturnFreeBuffer(bufferPtr);
                        return false;
                    }

                    var aqBuf = (AudioQueueBuffer*)bufferPtr;
                    copyCount = (int)Math.Min((uint)chunkLength, aqBuf->AudioDataBytesCapacity);
                    fixed (byte* src = pcmBytes.Slice(offset, copyCount))
                    {
                        Buffer.MemoryCopy(src, (void*)aqBuf->AudioData, aqBuf->AudioDataBytesCapacity, copyCount);
                    }

                    aqBuf->AudioDataByteSize = (uint)copyCount;

                    Interlocked.Increment(ref _activeBufferCount);
                    Interlocked.Add(ref _bufferedBytes, copyCount);
                    TryResetDrainedSignal();

                    status = AudioQueueEnqueueBuffer(_queue, bufferPtr, 0, IntPtr.Zero);
                    if (status == 0)
                    {
                        if (!_started && !_paused)
                        {
                            var startStatus = AudioQueueStart(_queue, IntPtr.Zero);
                            if (startStatus == 0)
                            {
                                _started = true;
                            }
                        }
                    }
                    else
                    {
                        var remaining = Interlocked.Decrement(ref _activeBufferCount);
                        Interlocked.Add(ref _bufferedBytes, -copyCount);
                        if (remaining <= 0)
                        {
                            Volatile.Write(ref _activeBufferCount, 0);
                            TrySetDrainedSignal();
                        }

                        TryReturnFreeBuffer(bufferPtr);
                        return false;
                    }
                }

                offset += copyCount;
            }

            return true;
        }

        public void Pause()
        {
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                _paused = true;
                AudioQueuePause(_queue);
            }
        }

        public void Resume()
        {
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                _paused = false;
                if (AudioQueueStart(_queue, IntPtr.Zero) == 0)
                {
                    _started = true;
                }
            }
        }

        public void Flush()
        {
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                AudioQueueReset(_queue);
                _started = false;
                _paused = false;
                Volatile.Write(ref _bufferedBytes, 0);
            }
        }

        public void Drain()
        {
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                if (!_started && Volatile.Read(ref _activeBufferCount) > 0)
                {
                    if (AudioQueueStart(_queue, IntPtr.Zero) == 0)
                    {
                        _started = true;
                    }
                }

                AudioQueueFlush(_queue);
            }

            var deadline = Environment.TickCount64 + 1500;
            while (Volatile.Read(ref _closed) == 0 && Environment.TickCount64 < deadline)
            {
                try
                {
                    if (_drainedSignal.Wait(25))
                    {
                        break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        public long GetLatencyMs()
        {
            var buffered = Math.Max(0, Volatile.Read(ref _bufferedBytes));
            return Format.BytesToMilliseconds(buffered);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            // Hold _queueLock across AudioQueueDispose so no in-flight Write() can copy into
            // native AudioQueueBuffer memory while or after CoreAudio frees those buffers.
            // OnBufferCompleted does not acquire _queueLock, so synchronous disposal callbacks cannot deadlock.
            lock (_queueLock)
            {
                var queue = _queue;
                _queue = IntPtr.Zero;
                if (queue != IntPtr.Zero)
                {
                    try { AudioQueueDispose(queue, inImmediate: true); } catch { }
                    GC.KeepAlive(_callbackDelegate);
                }
            }

            TrySetDrainedSignal();
            try { _drainedSignal.Dispose(); } catch { }
            try { _freeBufferSignal.Dispose(); } catch { }
        }

        private void TryReturnFreeBuffer(IntPtr bufferPtr)
        {
            if (bufferPtr == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            _freeBuffers.Enqueue(bufferPtr);
            if (Volatile.Read(ref _closed) == 0)
            {
                try { _freeBufferSignal.Release(); }
                catch (ObjectDisposedException) { }
                catch (SemaphoreFullException) { }
            }
        }

        private void TrySetDrainedSignal()
        {
            try { _drainedSignal.Set(); }
            catch (ObjectDisposedException) { }
        }

        private void TryResetDrainedSignal()
        {
            try { _drainedSignal.Reset(); }
            catch (ObjectDisposedException) { }
        }

        private unsafe void OnBufferCompleted(IntPtr inUserData, IntPtr inAQ, IntPtr inBuffer)
        {
            if (inBuffer != IntPtr.Zero)
            {
                var aqBuf = (AudioQueueBuffer*)inBuffer;
                var size = (long)aqBuf->AudioDataByteSize;
                if (size > 0)
                {
                    var remainingBytes = Interlocked.Add(ref _bufferedBytes, -size);
                    if (remainingBytes < 0)
                    {
                        Volatile.Write(ref _bufferedBytes, 0);
                    }
                }

                TryReturnFreeBuffer(inBuffer);
            }

            var active = Interlocked.Decrement(ref _activeBufferCount);
            if (active <= 0)
            {
                Volatile.Write(ref _activeBufferCount, 0);
                TrySetDrainedSignal();
            }
        }
    }
}
