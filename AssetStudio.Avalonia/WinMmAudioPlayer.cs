#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Multimedia;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia
{
    public class WinMmAudioPlayer : IAudioPlayer, IStreamingPcmAudioPlayer, IDisposable
    {
        private const int MMSYSERR_NOERROR = 0;
        private const int MMSYSERR_BADDEVICEID = 2;
        private const int MMSYSERR_NODRIVER = 6;
        private const int WAVERR_BADFORMAT = 32;
        private const uint CALLBACK_NULL = 0u;
        private const uint CALLBACK_EVENT = 0x00050000u;
        private const uint WAVE_MAPPER = unchecked((uint)-1);
        private const int WHDR_DONE = 0x00000001;
        private const int TIME_BYTES = 0x0004;
        private const int MaxQueuedStreamingBuffers = 256;
        private const int WaveRingBufferCount = 6;
        private const int WaveRingChunkMs = 35;
        private const int StartupHandshakeTimeoutMs = 2000;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public short nChannels;
            public int nSamplesPerSec;
            public int nAvgBytesPerSec;
            public short nBlockAlign;
            public short wBitsPerSample;
            public short cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MmTime
        {
            public uint wType;
            public uint cb;
            public uint reserved1;
        }

        private sealed class PlaybackStartup
        {
            private readonly object _gate = new();
            private bool _completed;
            private bool _succeeded;
            private string? _error;

            public void Complete(bool succeeded, string? error = null)
            {
                lock (_gate)
                {
                    if (_completed)
                    {
                        return;
                    }

                    _succeeded = succeeded;
                    _error = error;
                    _completed = true;
                    Monitor.PulseAll(_gate);
                }
            }

            public bool Wait(int timeoutMs, out bool succeeded, out string? error)
            {
                lock (_gate)
                {
                    if (!_completed)
                    {
                        Monitor.Wait(_gate, timeoutMs);
                    }

                    succeeded = _succeeded;
                    error = _error;
                    return _completed;
                }
            }
        }

        private sealed class StreamingWaveBuffer
        {
            public IntPtr NativeBuffer;
            public int NativeCapacity;
            public IntPtr HeaderPtr;
            public bool IsPrepared;
        }

        private sealed class RingWaveSlot
        {
            public IntPtr NativeBuffer;
            public IntPtr HeaderPtr;
            public int Capacity;
            public bool IsPrepared;
            public bool IsInFlight;
        }

        private readonly record struct PlaybackRequest(
            int Serial,
            PcmWaveFormat Format,
            byte[] PcmData,
            IAudioPcmStream? PcmStream,
            int StreamSourceChannels,
            long TotalBytes,
            long StartByte,
            PlaybackStartup Startup);

        [DllImport("winmm.dll")]
        private static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutPause(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutRestart(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutSetVolume(IntPtr hwo, uint dwVolume);

        [DllImport("winmm.dll")]
        private static extern int waveOutGetPosition(IntPtr hwo, ref MmTime pmmt, int cbmmt);

        private static readonly TimeSpan PlaybackThreadJoinTimeout = TimeSpan.FromMilliseconds(500);
        private static readonly int WaveHeaderSize = Marshal.SizeOf<WaveHeader>();

        private readonly object _lock = new();
        private readonly object _streamIoLock = new();
        private readonly object _waveOutLock = new();
        private readonly Queue<StreamingWaveBuffer> _streamingBuffers = new();
        private readonly Stack<StreamingWaveBuffer> _freeStreamingBuffers = new();
        private volatile bool _isDisposed;

        // Streaming (FFmpeg) mode fields
        private IntPtr _hWaveOut;
        private int _sampleRate;
        private int _channels;
        private volatile float _volume = 1f;
        private double _playbackTimeBaseSec;
        private readonly System.Diagnostics.Stopwatch _playbackClock = new();

        // PCM preview / WAV streaming mode fields
        private byte[] _pcmData = Array.Empty<byte>();
        private IAudioPcmStream? _pcmStream;
        private int _streamSourceChannels;
        private PcmWaveFormat _wavFormat;
        private long _totalMediaBytes;
        private long _durationMs;
        private long _startByte;
        private long _waveOutBaseByte;
        private long _pendingSeekByte;
        private bool _hasPendingSeek;
        private bool _seekPending;
        private int _seekGeneration;
        private int _appliedSeekGeneration;
        private IntPtr _waveOut;
        private AutoResetEvent? _wavWakeEvent;
        private Thread? _playThread;
        private volatile bool _isPlaying;
        private volatile bool _isPaused;
        private volatile bool _isCompleted;
        private bool _loopExiting;
        private int _playbackSerial;
        private int _wavVolume = 80;

        public string BackendName => "WinMM PCM";

        internal bool IsStreamingDeviceOpen
        {
            get
            {
                lock (_waveOutLock)
                {
                    return !_isDisposed && _hWaveOut != IntPtr.Zero;
                }
            }
        }

        public long DurationMs
        {
            get
            {
                lock (_lock)
                {
                    return _durationMs;
                }
            }
        }

        public bool IsPlaying => _isPlaying && !_isPaused && !_isCompleted;
        public bool IsPaused => _isPaused;
        public bool IsCompleted => _isCompleted;

        public WinMmAudioPlayer(int sampleRate, int channels)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("WinMmAudioPlayer streaming output is only supported on Windows.");
            }

            _sampleRate = sampleRate;
            _channels = channels;

            var waveFormat = new WaveFormatEx
            {
                wFormatTag = 1,
                nChannels = (short)channels,
                nSamplesPerSec = sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (short)(channels * 2),
                nAvgBytesPerSec = sampleRate * channels * 2,
                cbSize = 0
            };

            lock (_waveOutLock)
            {
                var res = waveOutOpen(out _hWaveOut, WAVE_MAPPER, ref waveFormat, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
                if (res != MMSYSERR_NOERROR)
                {
                    _hWaveOut = IntPtr.Zero;
                }
                else
                {
                    SetVolumeInternal(_volume);
                    _playbackClock.Start();
                }
            }
        }

        public WinMmAudioPlayer()
        {
        }

        public void SetVolume(float volume)
        {
            _volume = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 0f;
            SetVolumeInternal(_volume);
        }

        private void SetVolumeInternal(float volume)
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed || !OperatingSystem.IsWindows())
                {
                    return;
                }

                var val = (ushort)(volume * 0xFFFF);
                var combined = val | ((uint)val << 16);
                waveOutSetVolume(_hWaveOut, combined);
            }
        }

        public void Resume()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed || !OperatingSystem.IsWindows())
                {
                    return;
                }

                waveOutRestart(_hWaveOut);
            }

            _playbackClock.Start();
        }

        public void Pause()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed || !OperatingSystem.IsWindows())
                {
                    return;
                }

                waveOutPause(_hWaveOut);
            }

            _playbackClock.Stop();
        }

        public void Stop()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut != IntPtr.Zero && !_isDisposed && OperatingSystem.IsWindows())
                {
                    try
                    {
                        waveOutReset(_hWaveOut);
                    }
                    catch (Exception)
                    {
                        // Best-effort device reset on stop.
                    }
                }

                ReapCompletedStreamingBuffersLocked(forceAll: true);
            }

            _playbackClock.Reset();
            _playbackTimeBaseSec = 0;
        }

        public double GetPlaybackTime()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut != IntPtr.Zero && !_isDisposed && OperatingSystem.IsWindows())
                {
                    var time = new MmTime { wType = TIME_BYTES };
                    if (waveOutGetPosition(_hWaveOut, ref time, Marshal.SizeOf<MmTime>()) == MMSYSERR_NOERROR)
                    {
                        var bytes = time.cb;
                        var bytesPerSec = _sampleRate * _channels * 2;
                        if (bytesPerSec > 0)
                        {
                            return _playbackTimeBaseSec + (double)bytes / bytesPerSec;
                        }
                    }
                }
            }

            return _playbackTimeBaseSec + _playbackClock.Elapsed.TotalSeconds;
        }

        private unsafe StreamingWaveBuffer RentStreamingBufferLocked(int byteCount)
        {
            StreamingWaveBuffer? item = null;
            while (_freeStreamingBuffers.Count > 0)
            {
                var candidate = _freeStreamingBuffers.Pop();
                if (candidate.NativeCapacity >= byteCount)
                {
                    item = candidate;
                    break;
                }

                FreeStreamingBufferMemory(candidate);
            }

            if (item == null)
            {
                item = new StreamingWaveBuffer
                {
                    HeaderPtr = Marshal.AllocHGlobal(WaveHeaderSize),
                    NativeBuffer = (IntPtr)NativeMemory.Alloc((nuint)byteCount),
                    NativeCapacity = byteCount
                };
            }

            return item;
        }

        private unsafe void QueuePreparedStreamingBufferLocked(StreamingWaveBuffer item, int byteCount)
        {
            if (_isDisposed || _hWaveOut == IntPtr.Zero || !OperatingSystem.IsWindows())
            {
                _freeStreamingBuffers.Push(item);
                return;
            }

            try
            {
                var header = new WaveHeader
                {
                    lpData = item.NativeBuffer,
                    dwBufferLength = (uint)byteCount
                };
                Marshal.StructureToPtr(header, item.HeaderPtr, false);

                if (waveOutPrepareHeader(_hWaveOut, item.HeaderPtr, WaveHeaderSize) != MMSYSERR_NOERROR)
                {
                    item.IsPrepared = false;
                    _freeStreamingBuffers.Push(item);
                    return;
                }

                item.IsPrepared = true;

                if (waveOutWrite(_hWaveOut, item.HeaderPtr, WaveHeaderSize) != MMSYSERR_NOERROR)
                {
                    UnprepareAndRecycleStreamingBufferLocked(item);
                    return;
                }

                _streamingBuffers.Enqueue(item);
            }
            catch (Exception ex)
            {
                Logger.Warning($"WinMM failed to queue streaming audio buffer: {ex.Message}");
                UnprepareAndRecycleStreamingBufferLocked(item);
            }
        }

        public unsafe void QueueSamplesS16(short* samples, int count)
        {
            if (samples == null || count <= 0)
            {
                return;
            }

            var byteCount = checked(count * sizeof(short));
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed || !OperatingSystem.IsWindows())
                {
                    return;
                }

                ReapCompletedStreamingBuffersLocked(forceAll: false);
                if (_streamingBuffers.Count >= MaxQueuedStreamingBuffers)
                {
                    return;
                }

                var item = RentStreamingBufferLocked(byteCount);
                Buffer.MemoryCopy(samples, (void*)item.NativeBuffer, item.NativeCapacity, byteCount);
                QueuePreparedStreamingBufferLocked(item, byteCount);
            }
        }

        public unsafe void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                return;
            }

            var byteCount = checked(samples.Length * sizeof(short));
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed || !OperatingSystem.IsWindows())
                {
                    return;
                }

                ReapCompletedStreamingBuffersLocked(forceAll: false);
                if (_streamingBuffers.Count >= MaxQueuedStreamingBuffers)
                {
                    return;
                }

                var item = RentStreamingBufferLocked(byteCount);
                var dst = new Span<byte>((void*)item.NativeBuffer, byteCount);
                for (var i = 0; i < samples.Length; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), PcmSampleConverter.FloatToS16(samples[i]));
                }

                QueuePreparedStreamingBufferLocked(item, byteCount);
            }
        }

        private void ReapCompletedStreamingBuffersLocked(bool forceAll)
        {
            while (_streamingBuffers.Count > 0)
            {
                var head = _streamingBuffers.Peek();
                if (!forceAll && head.HeaderPtr != IntPtr.Zero)
                {
                    var currentHeader = Marshal.PtrToStructure<WaveHeader>(head.HeaderPtr);
                    if ((currentHeader.dwFlags & WHDR_DONE) == 0)
                    {
                        break;
                    }
                }

                _streamingBuffers.Dequeue();
                UnprepareAndRecycleStreamingBufferLocked(head);
            }
        }

        private void UnprepareAndRecycleStreamingBufferLocked(StreamingWaveBuffer item)
        {
            if (item.IsPrepared && _hWaveOut != IntPtr.Zero && item.HeaderPtr != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                try
                {
                    waveOutUnprepareHeader(_hWaveOut, item.HeaderPtr, WaveHeaderSize);
                }
                catch (Exception)
                {
                    // Best-effort header unprepare during recycle/teardown.
                }
            }

            item.IsPrepared = false;
            if (_isDisposed)
            {
                FreeStreamingBufferMemory(item);
            }
            else
            {
                _freeStreamingBuffers.Push(item);
            }
        }

        private static unsafe void FreeStreamingBufferMemory(StreamingWaveBuffer item)
        {
            if (item.HeaderPtr != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(item.HeaderPtr); } catch (Exception) { /* best-effort native header free */ }
                item.HeaderPtr = IntPtr.Zero;
            }

            if (item.NativeBuffer != IntPtr.Zero)
            {
                NativeMemory.Free((void*)item.NativeBuffer);
                item.NativeBuffer = IntPtr.Zero;
            }

            item.NativeCapacity = 0;
            item.IsPrepared = false;
        }

        private void FreeAllPooledStreamingBuffersLocked()
        {
            while (_freeStreamingBuffers.Count > 0)
            {
                FreeStreamingBufferMemory(_freeStreamingBuffers.Pop());
            }
        }

        public static bool IsSupportedWave(string path)
        {
            return PcmWaveReader.IsSupportedWave(path);
        }

        public bool Load(string path)
        {
            if (!PcmWaveReader.TryOpenFile(path, out var pcmStream, out _) || pcmStream == null)
            {
                return false;
            }

            return LoadStream(pcmStream);
        }

        public bool Load(PcmWaveData waveData)
        {
            if (waveData == null || !waveData.Format.IsValid || waveData.PcmBytes.Length == 0)
            {
                return false;
            }

            Thread? priorThread;
            IntPtr handleToReset;
            IAudioPcmStream? priorStream;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return false;
                }

                StopWavLocked(out priorThread, out handleToReset);
                priorStream = DetachStreamLocked();
                _pcmData = Array.Empty<byte>();
                _wavFormat = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _waveOutBaseByte = 0;
                _isCompleted = false;
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(priorThread);
            DisposeStreamSafely(priorStream);

            lock (_lock)
            {
                if (_isDisposed)
                {
                    return false;
                }

                _wavFormat = waveData.Format;
                _pcmData = waveData.PcmBytes;
                _totalMediaBytes = waveData.Format.AlignByteCount(waveData.PcmBytes.Length);
                _durationMs = waveData.DurationMs;
                _startByte = 0;
                _waveOutBaseByte = 0;
                _hasPendingSeek = false;
                _seekPending = false;
                _isCompleted = false;
                _isPaused = false;
                _isPlaying = false;
                return _totalMediaBytes > 0;
            }
        }

        public bool LoadStream(IAudioPcmStream pcmStream)
        {
            if (pcmStream == null)
            {
                return false;
            }

            if (pcmStream.SampleRate <= 0 || pcmStream.Channels <= 0 || pcmStream.TotalFrames <= 0)
            {
                DisposeStreamQuietly(pcmStream);
                return false;
            }

            var outputChannels = pcmStream.Channels == 1 ? 1 : 2;
            var format = new PcmWaveFormat(pcmStream.SampleRate, outputChannels, 16);
            var totalBytes = pcmStream.TotalFrames * format.BlockAlign;
            if (!format.IsValid || totalBytes <= 0)
            {
                DisposeStreamQuietly(pcmStream);
                return false;
            }

            Thread? priorThread;
            IntPtr handleToReset;
            IAudioPcmStream? priorStream = null;
            bool sameInstance;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    DisposeStreamQuietly(pcmStream);
                    return false;
                }

                sameInstance = ReferenceEquals(_pcmStream, pcmStream);
                StopWavLocked(out priorThread, out handleToReset);
                if (!sameInstance)
                {
                    priorStream = DetachStreamLocked();
                }

                _pcmData = Array.Empty<byte>();
                _wavFormat = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _waveOutBaseByte = 0;
                _isCompleted = false;
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(priorThread);
            if (!sameInstance)
            {
                DisposeStreamSafely(priorStream);
            }

            lock (_lock)
            {
                if (_isDisposed)
                {
                    DisposeStreamSafely(pcmStream);
                    return false;
                }

                _wavFormat = format;
                _pcmData = Array.Empty<byte>();
                _pcmStream = pcmStream;
                _streamSourceChannels = pcmStream.Channels;
                _totalMediaBytes = totalBytes;
                _durationMs = PcmWaveFormat.FramesToMilliseconds(pcmStream.TotalFrames, pcmStream.SampleRate);
                _startByte = 0;
                _waveOutBaseByte = 0;
                _hasPendingSeek = false;
                _seekPending = false;
                _isCompleted = false;
                _isPaused = false;
                _isPlaying = false;
                return true;
            }
        }

        public void ReleaseMedia()
        {
            Thread? priorThread;
            IntPtr handleToReset;
            IAudioPcmStream? priorStream;
            lock (_lock)
            {
                StopWavLocked(out priorThread, out handleToReset);
                priorStream = DetachStreamLocked();
                _pcmData = Array.Empty<byte>();
                _wavFormat = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _waveOutBaseByte = 0;
                _hasPendingSeek = false;
                _seekPending = false;
                _isCompleted = false;
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(priorThread);
            DisposeStreamSafely(priorStream);
        }

        AudioPlaybackStateSnapshot IStreamingPcmAudioPlayer.GetStateSnapshot() => GetStateSnapshot();

        bool IStreamingPcmAudioPlayer.TryPlay(long positionMs, out string? error) => TryPlay(positionMs, out error);

        internal AudioPlaybackStateSnapshot GetStateSnapshot()
        {
            lock (_lock)
            {
                if (_isDisposed || _wavFormat.ByteRate <= 0 || _totalMediaBytes <= 0)
                {
                    return new AudioPlaybackStateSnapshot(false, false, false, 0, _isDisposed ? 0 : _durationMs);
                }

                var isCompleted = _isCompleted;
                var isPaused = _isPaused;
                var isPlaying = _isPlaying && !isPaused && !isCompleted;
                long positionMs;
                if (isCompleted)
                {
                    positionMs = _durationMs;
                }
                else
                {
                    var bytes = ComputePositionBytesLocked();
                    positionMs = _wavFormat.BytesToMilliseconds(Math.Clamp(bytes, 0, _totalMediaBytes));
                }

                return new AudioPlaybackStateSnapshot(isPlaying, isPaused, isCompleted, positionMs, _durationMs);
            }
        }

        void IPcmAudioPlayer.Pause() => PauseWav();

        void IPcmAudioPlayer.Resume() => ResumeWav();

        void IPcmAudioPlayer.Stop() => StopWav();

        public void Play(long positionMs = 0)
        {
            TryPlay(positionMs, out _);
        }

        internal bool TryPlay(long positionMs, out string? error)
        {
            error = null;
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("WinMmAudioPlayer playback is only supported on Windows.");
            }

            Thread? priorThread;
            IntPtr handleToReset = IntPtr.Zero;
            int reservedSerial;
            lock (_lock)
            {
                if (_isDisposed || _totalMediaBytes <= 0 || !_wavFormat.IsValid)
                {
                    error = "Audio playback media is not loaded.";
                    return false;
                }

                // Fast path: reuse live waveOut device and worker thread if already open and not exiting.
                if (_playThread != null
                    && _waveOut != IntPtr.Zero
                    && !_loopExiting
                    && !_isCompleted
                    && (_pcmStream == null || _pcmStream.CanSeek))
                {
                    var alignedReuse = _wavFormat.MillisecondsToAlignedByteOffset(positionMs, _totalMediaBytes);
                    _startByte = alignedReuse;
                    _waveOutBaseByte = alignedReuse;
                    _pendingSeekByte = alignedReuse;
                    _hasPendingSeek = true;
                    _seekPending = true;
                    var reuseSeekGen = ++_seekGeneration;
                    _isCompleted = false;
                    _isPaused = false;
                    _isPlaying = true;
                    var reuseHandle = _waveOut;
                    SignalWakeLocked();
                    if (Volatile.Read(ref _appliedSeekGeneration) < reuseSeekGen)
                    {
                        handleToReset = reuseHandle;
                    }
                }
                else
                {
                    StopWavLocked(out priorThread, out handleToReset);
                    reservedSerial = _playbackSerial;
                    goto ColdStart;
                }
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            return true;

        ColdStart:
            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(priorThread);

            PlaybackStartup startup;
            lock (_lock)
            {
                if (_isDisposed || reservedSerial != _playbackSerial || _totalMediaBytes <= 0 || !_wavFormat.IsValid)
                {
                    error = "Audio playback was superseded before starting.";
                    return false;
                }

                var alignedStart = _wavFormat.MillisecondsToAlignedByteOffset(positionMs, _totalMediaBytes);
                _startByte = alignedStart;
                _waveOutBaseByte = alignedStart;
                _hasPendingSeek = false;
                _seekPending = false;
                _seekGeneration++;
                Volatile.Write(ref _appliedSeekGeneration, _seekGeneration);
                _isCompleted = false;
                _isPaused = false;

                if (alignedStart >= _totalMediaBytes)
                {
                    _isPlaying = false;
                    _isCompleted = true;
                    return true;
                }

                startup = new PlaybackStartup();
                var request = new PlaybackRequest(
                    ++_playbackSerial,
                    _wavFormat,
                    _pcmData,
                    _pcmStream,
                    _streamSourceChannels,
                    _totalMediaBytes,
                    alignedStart,
                    startup);

                _loopExiting = false;
                _isPlaying = false;
                var thread = new Thread(() => PlaybackLoop(request))
                {
                    IsBackground = true,
                    Name = "PCM WAV Preview"
                };
                _playThread = thread;
                try
                {
                    thread.Start();
                }
                catch
                {
                    _playThread = null;
                    _isPlaying = false;
                    throw;
                }
            }

            if (startup.Wait(StartupHandshakeTimeoutMs, out var started, out var startError))
            {
                error = startError;
                return started;
            }

            return true;
        }

        public void PauseWav()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_lock)
            {
                if (_waveOut == IntPtr.Zero || !_isPlaying || _isPaused || _isCompleted)
                {
                    return;
                }

                waveOutPause(_waveOut);
                _isPaused = true;
                SignalWakeLocked();
            }
        }

        public void ResumeWav()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_lock)
            {
                if (_waveOut == IntPtr.Zero || !_isPaused)
                {
                    return;
                }

                _isPaused = false;
                if (!_seekPending)
                {
                    waveOutRestart(_waveOut);
                }

                SignalWakeLocked();
            }
        }

        public void StopWav()
        {
            Thread? threadToJoin;
            IntPtr handleToReset;
            lock (_lock)
            {
                StopWavLocked(out threadToJoin, out handleToReset);
                _startByte = 0;
                _waveOutBaseByte = 0;
                _hasPendingSeek = false;
                _seekPending = false;
                _isCompleted = false;
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(threadToJoin);
        }

        public void Seek(long positionMs)
        {
            IntPtr handleToReset = IntPtr.Zero;
            int targetSeekGen = 0;
            lock (_lock)
            {
                if (_isDisposed || _totalMediaBytes <= 0 || !_wavFormat.IsValid)
                {
                    return;
                }

                var aligned = _wavFormat.MillisecondsToAlignedByteOffset(positionMs, _totalMediaBytes);
                var shouldStayActive = (_isPlaying || _isPaused) && _playThread != null;
                if (!shouldStayActive)
                {
                    _startByte = aligned;
                    _waveOutBaseByte = aligned;
                    _hasPendingSeek = false;
                    _seekPending = false;
                    _isCompleted = false;
                    return;
                }

                if (_pcmStream != null && !_pcmStream.CanSeek)
                {
                    return;
                }

                _startByte = aligned;
                _waveOutBaseByte = aligned;
                _pendingSeekByte = aligned;
                _hasPendingSeek = true;
                _seekPending = true;
                targetSeekGen = ++_seekGeneration;
                _isCompleted = false;
                handleToReset = _waveOut;
                SignalWakeLocked();
            }

            if (handleToReset != IntPtr.Zero && OperatingSystem.IsWindows() && Volatile.Read(ref _appliedSeekGeneration) < targetSeekGen)
            {
                TryResetWaveOut(handleToReset);
            }
        }

        public long GetPositionMs()
        {
            return GetStateSnapshot().PositionMs;
        }

        public void SetVolume(int volume)
        {
            lock (_lock)
            {
                _wavVolume = Math.Clamp(volume, 0, 100);
                if (!OperatingSystem.IsWindows())
                {
                    return;
                }

                var handle = _waveOut;
                if (handle != IntPtr.Zero)
                {
                    waveOutSetVolume(handle, BuildWinMmVolume(_wavVolume));
                }
            }
        }

        private long ComputePositionBytesLocked()
        {
            if (_seekPending)
            {
                return _startByte;
            }

            var bytes = _waveOutBaseByte;
            if (OperatingSystem.IsWindows() && _waveOut != IntPtr.Zero && _isPlaying)
            {
                var time = new MmTime { wType = TIME_BYTES };
                if (waveOutGetPosition(_waveOut, ref time, Marshal.SizeOf<MmTime>()) == MMSYSERR_NOERROR && time.wType == TIME_BYTES)
                {
                    bytes = _waveOutBaseByte + time.cb;
                }
            }

            return Math.Clamp(bytes, 0, _totalMediaBytes);
        }

        private void StopWavLocked(out Thread? threadToJoin, out IntPtr handleToReset)
        {
            _playbackSerial++;
            handleToReset = _waveOut;
            _waveOut = IntPtr.Zero;
            SignalWakeLocked();
            threadToJoin = _playThread;
            _playThread = null;
            _isPlaying = false;
            _isPaused = false;
            _hasPendingSeek = false;
            _seekPending = false;
        }

        private void SignalWakeLocked()
        {
            var wake = _wavWakeEvent;
            if (wake != null)
            {
                try { wake.Set(); } catch (ObjectDisposedException) { }
            }
        }

        private IAudioPcmStream? DetachStreamLocked()
        {
            var stream = _pcmStream;
            _pcmStream = null;
            _streamSourceChannels = 0;
            return stream;
        }

        private static void TryResetWaveOut(IntPtr handle)
        {
            try { waveOutReset(handle); } catch (Exception) { /* best-effort device reset */ }
        }

        private static void JoinPlaybackThread(Thread? thread)
        {
            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(PlaybackThreadJoinTimeout); } catch (Exception) { /* best-effort worker join */ }
            }
        }

        private unsafe void PlaybackLoop(PlaybackRequest request)
        {
            if (!OperatingSystem.IsWindows())
            {
                request.Startup.Complete(false, "WinMmAudioPlayer playback is only supported on Windows.");
                return;
            }

            using var wakeEvent = new AutoResetEvent(initialState: false);
            var safeWaitHandle = wakeEvent.SafeWaitHandle;
            var eventHandleRefAdded = false;
            IntPtr handle = IntPtr.Zero;
            bool usedEventCallback = false;

            int chunkBytes = request.Format.ComputeChunkBytes(WaveRingChunkMs);
            int blockAlign = Math.Max(1, request.Format.BlockAlign);
            int chunkFrames = Math.Max(1, chunkBytes / blockAlign);
            var ring = new RingWaveSlot[WaveRingBufferCount];
            byte[]? stagingBytes = null;
            short[]? readScratch = null;
            short[]? downmixScratch = null;

            try
            {
                var waveFormat = new WaveFormatEx
                {
                    wFormatTag = 1,
                    nChannels = (short)request.Format.Channels,
                    nSamplesPerSec = request.Format.SampleRate,
                    nAvgBytesPerSec = request.Format.ByteRate,
                    nBlockAlign = (short)request.Format.BlockAlign,
                    wBitsPerSample = (short)request.Format.BitsPerSample,
                    cbSize = 0
                };

                safeWaitHandle.DangerousAddRef(ref eventHandleRefAdded);
                var eventHandle = safeWaitHandle.DangerousGetHandle();

                var result = waveOutOpen(
                    out handle,
                    WAVE_MAPPER,
                    ref waveFormat,
                    eventHandle,
                    IntPtr.Zero,
                    CALLBACK_EVENT);

                if (result == MMSYSERR_NOERROR && handle != IntPtr.Zero)
                {
                    usedEventCallback = true;
                }
                else
                {
                    Logger.Debug($"WinMM waveOutOpen(CALLBACK_EVENT) returned MMRESULT={result}; retrying with CALLBACK_NULL.");
                    if (eventHandleRefAdded)
                    {
                        safeWaitHandle.DangerousRelease();
                        eventHandleRefAdded = false;
                    }

                    result = waveOutOpen(
                        out handle,
                        WAVE_MAPPER,
                        ref waveFormat,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CALLBACK_NULL);
                }

                if (result != MMSYSERR_NOERROR || handle == IntPtr.Zero)
                {
                    var noOutputDevice = result == MMSYSERR_BADDEVICEID
                        || result == MMSYSERR_NODRIVER
                        || waveOutGetNumDevs() == 0;
                    var openError = noOutputDevice
                        ? "No active audio output device is connected."
                        : result == WAVERR_BADFORMAT
                            ? $"Audio format ({request.Format.SampleRate} Hz, {request.Format.Channels} ch, {request.Format.BitsPerSample}-bit) is not supported by the active audio output device."
                            : $"Audio output device could not be opened (MMRESULT={result}, {request.Format.SampleRate} Hz, {request.Format.Channels} ch, {request.Format.BitsPerSample}-bit).";
                    Logger.Warning(openError);
                    lock (_lock)
                    {
                        if (request.Serial == _playbackSerial)
                        {
                            _isPlaying = false;
                            _isPaused = false;
                            _isCompleted = false;
                            _loopExiting = true;
                            if (ReferenceEquals(_playThread, Thread.CurrentThread))
                            {
                                _playThread = null;
                            }
                        }
                    }

                    request.Startup.Complete(false, openError);
                    return;
                }

                lock (_lock)
                {
                    if (_isDisposed || request.Serial != _playbackSerial)
                    {
                        request.Startup.Complete(false, "Audio playback was cancelled before starting.");
                        return;
                    }

                    _waveOut = handle;
                    _wavWakeEvent = wakeEvent;
                    waveOutSetVolume(handle, BuildWinMmVolume(_wavVolume));
                    _loopExiting = false;
                    _isPlaying = true;
                }

                request.Startup.Complete(true);

                for (var i = 0; i < ring.Length; i++)
                {
                    ring[i] = new RingWaveSlot
                    {
                        NativeBuffer = (IntPtr)NativeMemory.Alloc((nuint)chunkBytes),
                        HeaderPtr = Marshal.AllocHGlobal(WaveHeaderSize),
                        Capacity = chunkBytes
                    };
                }

                if (request.PcmStream != null)
                {
                    stagingBytes = ArrayPool<byte>.Shared.Rent(chunkBytes);
                    readScratch = ArrayPool<short>.Shared.Rent(checked(chunkFrames * Math.Max(1, request.StreamSourceChannels)));
                    downmixScratch = request.StreamSourceChannels > 2
                        ? ArrayPool<short>.Shared.Rent(checked(chunkFrames * 2))
                        : Array.Empty<short>();
                }

                long offset;
                int localSeekGen;
                lock (_lock)
                {
                    if (_hasPendingSeek)
                    {
                        offset = _pendingSeekByte;
                        _hasPendingSeek = false;
                    }
                    else
                    {
                        offset = request.StartByte;
                    }

                    localSeekGen = _seekGeneration;
                    Volatile.Write(ref _appliedSeekGeneration, localSeekGen);
                    _waveOutBaseByte = offset;
                    _seekPending = false;
                }

                var totalLength = request.Format.AlignByteOffset(request.TotalBytes, request.TotalBytes);
                if (request.PcmStream != null
                    && (offset > 0 || request.PcmStream.PositionFrames != offset / blockAlign)
                    && !TrySeekStream(request.PcmStream, request.Serial, offset / blockAlign))
                {
                    return;
                }

                var eofReached = request.PcmStream == null && offset >= totalLength;
                var totalQueuedBytes = 0L;

                while (true)
                {
                    ReapRingSlots(handle, ring, forceAll: false);

                    bool isPaused;
                    bool applySeek;
                    long seekByte;
                    bool isDone;

                    lock (_lock)
                    {
                        if (_isDisposed || request.Serial != _playbackSerial)
                        {
                            _loopExiting = true;
                            break;
                        }

                        if (_hasPendingSeek || localSeekGen != _seekGeneration)
                        {
                            applySeek = true;
                            seekByte = _pendingSeekByte;
                            localSeekGen = _seekGeneration;
                            _hasPendingSeek = false;
                        }
                        else
                        {
                            applySeek = false;
                            seekByte = offset;
                        }

                        isPaused = _isPaused;
                        isDone = eofReached && !HasInFlightSlots(ring) && !applySeek;
                    }

                    if (applySeek)
                    {
                        TryResetWaveOut(handle);
                        ReapRingSlots(handle, ring, forceAll: true);
                        offset = request.Format.AlignByteOffset(Math.Clamp(seekByte, 0, totalLength), totalLength);
                        eofReached = offset >= totalLength;

                        if (request.PcmStream != null && !eofReached)
                        {
                            if (!TrySeekStream(request.PcmStream, request.Serial, offset / blockAlign))
                            {
                                lock (_lock)
                                {
                                    _loopExiting = true;
                                }

                                break;
                            }
                        }

                        var waitWhilePaused = false;
                        lock (_lock)
                        {
                            if (_isDisposed || request.Serial != _playbackSerial)
                            {
                                _loopExiting = true;
                                break;
                            }

                            isPaused = _isPaused;
                            if (!_hasPendingSeek && localSeekGen == _seekGeneration)
                            {
                                _waveOutBaseByte = offset;
                                _seekPending = false;
                                Volatile.Write(ref _appliedSeekGeneration, localSeekGen);
                                if (isPaused)
                                {
                                    try { waveOutPause(handle); } catch (Exception) { /* keep device paused after reset */ }
                                    waitWhilePaused = true;
                                }
                                else
                                {
                                    try { waveOutRestart(handle); } catch (Exception) { /* best-effort restart after reset */ }
                                }
                            }
                        }

                        if (waitWhilePaused)
                        {
                            wakeEvent.WaitOne();
                        }

                        continue;
                    }

                    if (isPaused)
                    {
                        wakeEvent.WaitOne();
                        continue;
                    }

                    if (isDone)
                    {
                        lock (_lock)
                        {
                            if (_isDisposed || request.Serial != _playbackSerial)
                            {
                                _loopExiting = true;
                                break;
                            }

                            if (_hasPendingSeek || localSeekGen != _seekGeneration || _isPaused)
                            {
                                continue;
                            }

                            var completed = totalQueuedBytes > 0 || offset >= totalLength;
                            if (completed)
                            {
                                var finalBytes = Math.Max(totalLength, offset);
                                if (finalBytes > _totalMediaBytes)
                                {
                                    _totalMediaBytes = finalBytes;
                                    _durationMs = request.Format.BytesToMilliseconds(finalBytes);
                                }

                                _waveOutBaseByte = finalBytes;
                            }
                            else
                            {
                                _waveOutBaseByte = offset;
                            }

                            _isCompleted = completed;
                            _loopExiting = true;
                        }

                        break;
                    }

                    var queuedAny = false;
                    var wroteFailed = false;
                    var stateChangedInFill = false;
                    if (!eofReached)
                    {
                        for (var i = 0; i < ring.Length; i++)
                        {
                            var slot = ring[i];
                            if (slot.IsInFlight)
                            {
                                continue;
                            }

                            if (request.PcmStream == null && offset >= totalLength)
                            {
                                eofReached = true;
                                break;
                            }

                            lock (_lock)
                            {
                                if (_isDisposed || request.Serial != _playbackSerial || _hasPendingSeek || localSeekGen != _seekGeneration || _isPaused)
                                {
                                    stateChangedInFill = true;
                                    break;
                                }
                            }

                            int requestedBytes;
                            if (request.PcmStream != null)
                            {
                                requestedBytes = request.Format.AlignByteCount(chunkBytes);
                            }
                            else
                            {
                                var remaining = totalLength - offset;
                                requestedBytes = request.Format.AlignByteCount((int)Math.Min(chunkBytes, remaining));
                            }

                            if (requestedBytes <= 0)
                            {
                                eofReached = true;
                                break;
                            }

                            int copyBytes;
                            if (request.PcmStream != null)
                            {
                                copyBytes = ReadStreamChunk(
                                    request.PcmStream,
                                    request.Serial,
                                    request.StreamSourceChannels,
                                    request.Format.Channels,
                                    requestedBytes / blockAlign,
                                    ref readScratch!,
                                    ref downmixScratch!,
                                    stagingBytes!.AsSpan(0, requestedBytes));

                                if (copyBytes <= 0)
                                {
                                    if (totalQueuedBytes == 0 && offset < totalLength)
                                    {
                                        Logger.Warning($"WinMM PCM stream yielded zero frames before any audio was queued (offset={offset}, totalLength={totalLength}).");
                                    }

                                    eofReached = true;
                                    break;
                                }

                                stagingBytes!.AsSpan(0, copyBytes).CopyTo(new Span<byte>((void*)slot.NativeBuffer, slot.Capacity));
                            }
                            else
                            {
                                copyBytes = requestedBytes;
                                request.PcmData.AsSpan((int)offset, copyBytes).CopyTo(new Span<byte>((void*)slot.NativeBuffer, slot.Capacity));
                            }

                            var header = new WaveHeader
                            {
                                lpData = slot.NativeBuffer,
                                dwBufferLength = (uint)copyBytes
                            };
                            Marshal.StructureToPtr(header, slot.HeaderPtr, false);

                            var prepareRes = waveOutPrepareHeader(handle, slot.HeaderPtr, WaveHeaderSize);
                            if (prepareRes != MMSYSERR_NOERROR)
                            {
                                Logger.Warning($"WinMM waveOutPrepareHeader failed (MMRESULT={prepareRes}, bytes={copyBytes}).");
                                wroteFailed = true;
                                break;
                            }

                            slot.IsPrepared = true;

                            var writeRes = waveOutWrite(handle, slot.HeaderPtr, WaveHeaderSize);
                            if (writeRes != MMSYSERR_NOERROR)
                            {
                                Logger.Warning($"WinMM waveOutWrite failed (MMRESULT={writeRes}, bytes={copyBytes}).");
                                try { waveOutUnprepareHeader(handle, slot.HeaderPtr, WaveHeaderSize); } catch (Exception) { /* best-effort header unprepare */ }
                                slot.IsPrepared = false;
                                wroteFailed = true;
                                break;
                            }

                            slot.IsInFlight = true;
                            offset += copyBytes;
                            totalQueuedBytes += copyBytes;
                            if (offset > totalLength)
                            {
                                totalLength = offset;
                            }
                            queuedAny = true;
                        }
                    }

                    if (wroteFailed)
                    {
                        lock (_lock)
                        {
                            _loopExiting = true;
                        }

                        break;
                    }

                    if (stateChangedInFill || (eofReached && !HasInFlightSlots(ring) && !queuedAny))
                    {
                        continue;
                    }

                    wakeEvent.WaitOne(usedEventCallback ? 50 : 10);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"WinMM playback loop faulted: {ex.Message}");
                request.Startup.Complete(false, ex.Message);
            }
            finally
            {
                request.Startup.Complete(false, "WinMM audio playback exited before starting.");

                if (stagingBytes != null)
                {
                    ArrayPool<byte>.Shared.Return(stagingBytes);
                }

                if (readScratch != null && readScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(readScratch);
                }

                if (downmixScratch != null && downmixScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(downmixScratch);
                }

                lock (_lock)
                {
                    _loopExiting = true;
                    if (ReferenceEquals(_wavWakeEvent, wakeEvent))
                    {
                        _wavWakeEvent = null;
                    }

                    if (_waveOut == handle)
                    {
                        _waveOut = IntPtr.Zero;
                    }

                    if (request.Serial == _playbackSerial)
                    {
                        if (ReferenceEquals(_playThread, Thread.CurrentThread))
                        {
                            _playThread = null;
                        }

                        _isPlaying = false;
                        _isPaused = false;
                    }
                }

                if (handle != IntPtr.Zero)
                {
                    try { waveOutReset(handle); } catch (Exception) { /* best-effort device reset */ }
                    ReapRingSlots(handle, ring, forceAll: true);
                    try { waveOutClose(handle); } catch (Exception) { /* best-effort device close */ }
                }

                for (var i = 0; i < ring.Length; i++)
                {
                    var slot = ring[i];
                    if (slot == null)
                    {
                        continue;
                    }

                    if (slot.HeaderPtr != IntPtr.Zero)
                    {
                        try { Marshal.FreeHGlobal(slot.HeaderPtr); } catch (Exception) { /* best-effort native header free */ }
                        slot.HeaderPtr = IntPtr.Zero;
                    }

                    if (slot.NativeBuffer != IntPtr.Zero)
                    {
                        NativeMemory.Free((void*)slot.NativeBuffer);
                        slot.NativeBuffer = IntPtr.Zero;
                    }
                }

                if (eventHandleRefAdded)
                {
                    safeWaitHandle.DangerousRelease();
                }
            }
        }

        private static bool HasInFlightSlots(RingWaveSlot[] ring)
        {
            for (var i = 0; i < ring.Length; i++)
            {
                if (ring[i] != null && ring[i].IsInFlight)
                {
                    return true;
                }
            }

            return false;
        }

        private static void ReapRingSlots(IntPtr handle, RingWaveSlot[] ring, bool forceAll)
        {
            for (var i = 0; i < ring.Length; i++)
            {
                var slot = ring[i];
                if (slot == null || (!slot.IsInFlight && !slot.IsPrepared))
                {
                    continue;
                }

                if (!forceAll && slot.HeaderPtr != IntPtr.Zero)
                {
                    var currentHeader = Marshal.PtrToStructure<WaveHeader>(slot.HeaderPtr);
                    if ((currentHeader.dwFlags & WHDR_DONE) == 0)
                    {
                        continue;
                    }
                }

                if (slot.IsPrepared && slot.HeaderPtr != IntPtr.Zero)
                {
                    try { waveOutUnprepareHeader(handle, slot.HeaderPtr, WaveHeaderSize); } catch (Exception) { /* best-effort header unprepare */ }
                }

                slot.IsPrepared = false;
                slot.IsInFlight = false;
            }
        }

        private bool TrySeekStream(IAudioPcmStream stream, int serial, long frameIndex)
        {
            lock (_streamIoLock)
            {
                lock (_lock)
                {
                    if (_isDisposed || serial != _playbackSerial || !ReferenceEquals(_pcmStream, stream))
                    {
                        return false;
                    }
                }

                try
                {
                    return stream.TrySeekFrame(frameIndex);
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"WinMM PCM stream seek failed at frame {frameIndex}: {ex.Message}");
                    return false;
                }
            }
        }

        private int ReadStreamChunk(
            IAudioPcmStream stream,
            int serial,
            int sourceChannels,
            int outputChannels,
            int framesRequested,
            ref short[] readScratch,
            ref short[] downmixScratch,
            Span<byte> destination)
        {
            lock (_streamIoLock)
            {
                lock (_lock)
                {
                    if (_isDisposed || serial != _playbackSerial || !ReferenceEquals(_pcmStream, stream))
                    {
                        return 0;
                    }
                }

                try
                {
                    return PcmSampleConverter.ReadInterleavedPcm16Bytes(
                        stream,
                        sourceChannels,
                        outputChannels,
                        framesRequested,
                        ref readScratch,
                        ref downmixScratch,
                        destination,
                        out _);
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"WinMM PCM stream read failed: {ex.Message}");
                    return 0;
                }
            }
        }

        private void DisposeStreamSafely(IAudioPcmStream? stream)
        {
            if (stream == null)
            {
                return;
            }

            lock (_streamIoLock)
            {
                DisposeStreamQuietly(stream);
            }
        }

        private static void DisposeStreamQuietly(IAudioPcmStream stream)
        {
            try { stream.Dispose(); } catch (Exception) { /* best-effort stream teardown */ }
        }

        private static uint BuildWinMmVolume(int volume)
        {
            var value = (uint)Math.Clamp(volume * 0xFFFF / 100, 0, 0xFFFF);
            return value | (value << 16);
        }

        public void Dispose()
        {
            Thread? threadToJoin;
            IntPtr handleToReset;
            IAudioPcmStream? streamToDispose;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                StopWavLocked(out threadToJoin, out handleToReset);
                streamToDispose = DetachStreamLocked();
            }

            if (handleToReset != IntPtr.Zero)
            {
                TryResetWaveOut(handleToReset);
            }

            JoinPlaybackThread(threadToJoin);
            DisposeStreamSafely(streamToDispose);

            lock (_lock)
            {
                _pcmData = Array.Empty<byte>();
                _wavFormat = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _waveOutBaseByte = 0;
                _isCompleted = false;
            }

            lock (_waveOutLock)
            {
                if (_hWaveOut != IntPtr.Zero && OperatingSystem.IsWindows())
                {
                    try { waveOutReset(_hWaveOut); } catch (Exception) { /* best-effort device reset */ }
                    ReapCompletedStreamingBuffersLocked(forceAll: true);
                    try { waveOutClose(_hWaveOut); } catch (Exception) { /* best-effort device close */ }
                    _hWaveOut = IntPtr.Zero;
                }
                else
                {
                    ReapCompletedStreamingBuffersLocked(forceAll: true);
                }

                FreeAllPooledStreamingBuffersLocked();
            }

            _playbackClock.Stop();
        }
    }
}
