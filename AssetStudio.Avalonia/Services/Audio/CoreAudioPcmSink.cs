using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Audio
{
    internal readonly record struct CoreAudioDeviceProbeResult(
        bool FrameworkLoaded,
        bool HasOutputDevice,
        uint DeviceId,
        int OsStatus,
        string? Error);

    /// <summary>
    /// Native macOS CoreAudio AudioQueue PCM output sink (<c>AudioToolbox.framework</c>).
    /// Uses Apple's official non-deprecated C ABI (works identically on Intel x64 and Apple Silicon arm64)
    /// with native hardware/mixer volume, pause/resume, stop/reset, recycled buffer queue, and
    /// <see cref="UnmanagedCallersOnlyAttribute"/> callback rooted via <see cref="GCHandle"/>.
    /// </summary>
    public sealed class CoreAudioPcmSink : IPcmStreamSink
    {
        internal const string AudioToolboxFramework = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
        internal const string CoreAudioFramework = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
        internal const uint AudioFormatLinearPcm = 0x6C70636D; // 'lpcm'
        internal const uint LinearPcmFormatFlagIsSignedInteger = 1u << 2;
        internal const uint LinearPcmFormatFlagIsPacked = 1u << 3;
        internal const uint AudioQueueParamVolume = 1u;
        internal const uint AudioObjectSystemObject = 1u;
        internal const uint AudioObjectUnknown = 0u;
        internal const uint AudioHardwarePropertyDefaultOutputDevice = 0x644F7574u; // 'dOut'
        internal const uint AudioObjectPropertyScopeGlobal = 0x676C6F62u; // 'glob'
        internal const uint AudioObjectPropertyElementMain = 0u;
        private const int BufferCount = 6;

        [StructLayout(LayoutKind.Sequential)]
        internal struct AudioStreamBasicDescription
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
        internal struct AudioQueueBuffer
        {
            public uint AudioDataBytesCapacity;
            public IntPtr AudioData;
            public uint AudioDataByteSize;
            public IntPtr UserData;
            public uint PacketDescriptionCapacity;
            public IntPtr PacketDescriptions;
            public uint PacketDescriptionCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct AudioObjectPropertyAddress
        {
            public uint Selector;
            public uint Scope;
            public uint Element;
        }

        [DllImport(CoreAudioFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioObjectGetPropertyData(
            uint inObjectID,
            ref AudioObjectPropertyAddress inAddress,
            uint inQualifierDataSize,
            IntPtr inQualifierData,
            ref uint ioDataSize,
            out uint outData);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern unsafe int AudioQueueNewOutput(
            ref AudioStreamBasicDescription inFormat,
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void> inCallbackProc,
            IntPtr inUserData,
            IntPtr inCallbackRunLoop,
            IntPtr inCallbackRunLoopMode,
            uint inFlags,
            out IntPtr outAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueAllocateBuffer(IntPtr inAQ, uint inBufferByteSize, out IntPtr outBuffer);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueEnqueueBuffer(IntPtr inAQ, IntPtr inBuffer, uint inNumPacketDescs, IntPtr inPacketDescs);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueStart(IntPtr inAQ, IntPtr inStartTime);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueuePause(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueStop(IntPtr inAQ, byte inImmediate);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueReset(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueFlush(IntPtr inAQ);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueSetParameter(IntPtr inAQ, uint inParamID, float inValue);

        [DllImport(AudioToolboxFramework, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AudioQueueDispose(IntPtr inAQ, byte inImmediate);

        private readonly object _queueLock = new();
        private readonly ConcurrentQueue<IntPtr> _freeBuffers = new();
        private readonly SemaphoreSlim _freeBufferSignal = new(0, BufferCount);
        private readonly ManualResetEventSlim _drainedSignal = new(initialState: true);
        private readonly int _bufferByteCapacity;

        private GCHandle _selfHandle;
        private IntPtr _queue;
        private int _activeBufferCount;
        private long _bufferedBytes;
        private int _flushGeneration;
        private bool _started;
        private bool _paused;
        private int _closed;

        private CoreAudioPcmSink(PcmWaveFormat format, int bufferByteCapacity)
        {
            Format = format;
            _bufferByteCapacity = bufferByteCapacity;
        }

        // Note: _selfHandle (GCHandleType.Normal) intentionally roots this instance until Dispose()
        // completes AudioQueueDispose(queue, 1), preventing CoreAudio's native thread from ever
        // invoking OnBufferCompletedNative on a collected object; a finalizer would be unreachable.

        public string SinkName => "CoreAudio PCM";

        public PcmWaveFormat Format { get; }

        public bool SupportsNativeVolume => true;

        public bool SupportsNativePause => true;

        internal string? LastError { get; private set; }

        internal static AudioStreamBasicDescription CreateAsbd(PcmWaveFormat format)
        {
            var formatFlags = format.BitsPerSample == 8
                ? LinearPcmFormatFlagIsPacked
                : LinearPcmFormatFlagIsSignedInteger | LinearPcmFormatFlagIsPacked;

            return new AudioStreamBasicDescription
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
        }

        internal static CoreAudioDeviceProbeResult ProbeDefaultOutputDevice()
        {
            if (!OperatingSystem.IsMacOS())
            {
                return new CoreAudioDeviceProbeResult(
                    FrameworkLoaded: false,
                    HasOutputDevice: false,
                    DeviceId: AudioObjectUnknown,
                    OsStatus: 0,
                    Error: "CoreAudio is only supported on macOS.");
            }

            try
            {
                var address = new AudioObjectPropertyAddress
                {
                    Selector = AudioHardwarePropertyDefaultOutputDevice,
                    Scope = AudioObjectPropertyScopeGlobal,
                    Element = AudioObjectPropertyElementMain
                };

                uint dataSize = sizeof(uint);
                int status = AudioObjectGetPropertyData(
                    AudioObjectSystemObject,
                    ref address,
                    0,
                    IntPtr.Zero,
                    ref dataSize,
                    out uint deviceId);

                if (status != 0)
                {
                    return new CoreAudioDeviceProbeResult(
                        FrameworkLoaded: true,
                        HasOutputDevice: false,
                        DeviceId: AudioObjectUnknown,
                        OsStatus: status,
                        Error: $"CoreAudio default output device query failed (OSStatus {status}).");
                }

                if (deviceId == AudioObjectUnknown)
                {
                    return new CoreAudioDeviceProbeResult(
                        FrameworkLoaded: true,
                        HasOutputDevice: false,
                        DeviceId: AudioObjectUnknown,
                        OsStatus: 0,
                        Error: "No macOS CoreAudio default output device is attached.");
                }

                return new CoreAudioDeviceProbeResult(
                    FrameworkLoaded: true,
                    HasOutputDevice: true,
                    DeviceId: deviceId,
                    OsStatus: 0,
                    Error: null);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return new CoreAudioDeviceProbeResult(
                    FrameworkLoaded: false,
                    HasOutputDevice: false,
                    DeviceId: AudioObjectUnknown,
                    OsStatus: 0,
                    Error: $"CoreAudio framework unavailable: {ex.Message}");
            }
            catch (Exception ex)
            {
                return new CoreAudioDeviceProbeResult(
                    FrameworkLoaded: true,
                    HasOutputDevice: false,
                    DeviceId: AudioObjectUnknown,
                    OsStatus: 0,
                    Error: $"CoreAudio output device probe failed: {ex.Message}");
            }
        }

        public static unsafe bool TryOpen(PcmWaveFormat format, out CoreAudioPcmSink? sink, out string? error)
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

            var deviceProbe = ProbeDefaultOutputDevice();
            if (!deviceProbe.FrameworkLoaded || !deviceProbe.HasOutputDevice)
            {
                error = deviceProbe.Error ?? "No macOS CoreAudio default output device is available.";
                return false;
            }

            CoreAudioPcmSink? candidate = null;
            try
            {
                var bufferCapacity = Math.Max(
                    Math.Max(4096, format.BlockAlign * 64),
                    format.AlignByteCount(format.ByteRate / 25)); // ~40 ms per AudioQueue buffer

                candidate = new CoreAudioPcmSink(format, bufferCapacity);
                candidate._selfHandle = GCHandle.Alloc(candidate, GCHandleType.Normal);
                var asbd = CreateAsbd(format);

                var status = AudioQueueNewOutput(
                    ref asbd,
                    &OnBufferCompletedNative,
                    GCHandle.ToIntPtr(candidate._selfHandle),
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
                candidate?.Dispose();
                error = $"CoreAudio AudioToolbox framework unavailable: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                candidate?.Dispose();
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

            var startFlushGen = Volatile.Read(ref _flushGeneration);
            var offset = 0;
            while (offset < pcmBytes.Length)
            {
                if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _flushGeneration) != startFlushGen)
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

                if (Volatile.Read(ref _flushGeneration) != startFlushGen)
                {
                    TryReturnFreeBuffer(bufferPtr);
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
                lock (_queueLock)
                {
                    if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _flushGeneration) != startFlushGen)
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

                    var status = AudioQueueEnqueueBuffer(_queue, bufferPtr, 0, IntPtr.Zero);
                    if (status != 0)
                    {
                        LastError = $"CoreAudio AudioQueueEnqueueBuffer failed (OSStatus {status}).";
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

                    if (!_started && !_paused)
                    {
                        var startStatus = AudioQueueStart(_queue, IntPtr.Zero);
                        if (startStatus == 0)
                        {
                            _started = true;
                        }
                        else
                        {
                            // Never leave enqueued buffers stranded on an unstarted queue (which would starve _freeBufferSignal).
                            LastError = $"CoreAudio AudioQueueStart failed (OSStatus {startStatus}).";
                            try { AudioQueueStop(_queue, 1); } catch (Exception) { /* best-effort teardown */ }
                            try { AudioQueueReset(_queue); } catch (Exception) { /* best-effort teardown */ }
                            _started = false;
                            Volatile.Write(ref _activeBufferCount, 0);
                            Volatile.Write(ref _bufferedBytes, 0);
                            TrySetDrainedSignal();
                            return false;
                        }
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
            Interlocked.Increment(ref _flushGeneration);
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                AudioQueueStop(_queue, 1);
                AudioQueueReset(_queue);
                _started = false;
                _paused = false;
                Volatile.Write(ref _activeBufferCount, 0);
                Volatile.Write(ref _bufferedBytes, 0);
                TrySetDrainedSignal();
            }
        }

        public void Drain()
        {
            lock (_queueLock)
            {
                if (_queue == IntPtr.Zero || Volatile.Read(ref _closed) != 0 || _paused)
                {
                    return;
                }

                if (!_started && Volatile.Read(ref _activeBufferCount) > 0)
                {
                    var startStatus = AudioQueueStart(_queue, IntPtr.Zero);
                    if (startStatus == 0)
                    {
                        _started = true;
                    }
                    else
                    {
                        LastError = $"CoreAudio AudioQueueStart during drain failed (OSStatus {startStatus}).";
                        return;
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

            Interlocked.Increment(ref _flushGeneration);

            // Hold _queueLock across AudioQueueDispose so no in-flight Write() can copy into
            // native AudioQueueBuffer memory while or after CoreAudio frees those buffers.
            // OnBufferCompleted does not acquire _queueLock, so synchronous disposal callbacks cannot deadlock.
            lock (_queueLock)
            {
                var queue = _queue;
                _queue = IntPtr.Zero;
                if (queue != IntPtr.Zero)
                {
                    try { AudioQueueDispose(queue, 1); } catch (Exception) { /* best-effort teardown */ }
                }

                // Free the GCHandle ONLY after AudioQueueDispose(queue, true) returns,
                // guaranteeing CoreAudio will never invoke OnBufferCompletedNative again.
                if (_selfHandle.IsAllocated)
                {
                    _selfHandle.Free();
                }
            }

            TrySetDrainedSignal();
            try { _freeBufferSignal.Release(); } catch (Exception) { /* signal may already be full or disposed */ }
            try { _drainedSignal.Dispose(); } catch (ObjectDisposedException) { }
            try { _freeBufferSignal.Dispose(); } catch (ObjectDisposedException) { }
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

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnBufferCompletedNative(IntPtr inUserData, IntPtr inAQ, IntPtr inBuffer)
        {
            if (inUserData == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var handle = GCHandle.FromIntPtr(inUserData);
                if (handle.IsAllocated && handle.Target is CoreAudioPcmSink sink)
                {
                    sink.OnBufferCompleted(inBuffer);
                }
            }
            catch
            {
                // Never allow managed exceptions to propagate into CoreAudio native threads.
            }
        }

        private unsafe void OnBufferCompleted(IntPtr inBuffer)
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
