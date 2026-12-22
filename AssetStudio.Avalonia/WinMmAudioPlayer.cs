using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Audio;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia
{
    public class WinMmAudioPlayer : IAudioPlayer, IPcmAudioPlayer, IDisposable
    {
        private const int MMSYSERR_NOERROR = 0;
        private const int CALLBACK_NULL = 0;
        private const int WAVE_MAPPER = -1;
        private const int WHDR_DONE = 0x00000001;
        private const int TIME_BYTES = 0x0004;

        #region Structs & Enums
        [StructLayout(LayoutKind.Sequential)]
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
            public uint reserved2;
            public uint reserved3;
            public uint reserved4;
        }

        private sealed class WavPlaybackCancellation
        {
            private volatile bool _stopRequested;
            public bool IsStopRequested => _stopRequested;
            public void RequestStop() => _stopRequested = true;
        }

        private readonly record struct PlaybackState(
            int Serial,
            WavPlaybackCancellation Cancellation,
            byte[] PcmData,
            int SampleRate,
            short Channels,
            short BitsPerSample,
            short BlockAlign,
            int ByteRate,
            long StartByte);
        #endregion

        #region P/Invokes
        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);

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
        #endregion

        #region State Fields
        private sealed class StreamingWaveBuffer
        {
            public IntPtr NativeBuffer;
            public IntPtr HeaderPtr;
            public bool IsPrepared;
        }

        private const int MaxQueuedStreamingBuffers = 256;
        private static readonly TimeSpan PlaybackThreadJoinTimeout = TimeSpan.FromMilliseconds(500);
        private readonly object _lock = new();
        private readonly object _waveOutLock = new();
        private readonly System.Collections.Generic.Queue<StreamingWaveBuffer> _streamingBuffers = new();
        private volatile bool _isDisposed;

        // Streaming (FFmpeg) mode fields
        private IntPtr _hWaveOut;
        private int _sampleRate;
        private int _channels;
        private volatile float _volume = 1f;
        private double _playbackTimeBaseSec;
        private System.Diagnostics.Stopwatch _playbackClock = new();

        // Static WAV mode fields
        private byte[] _pcmData = Array.Empty<byte>();
        private int _wavSampleRate;
        private short _wavChannels;
        private short _bitsPerSample;
        private short _blockAlign;
        private int _byteRate;
        private long _startByte;
        private IntPtr _waveOut; // waveOut handle for static WAV playback
        private Thread? _playThread;
        private WavPlaybackCancellation _activeWavCancellation = new();
        private volatile bool _isPlaying;
        private volatile bool _isPaused;
        private volatile bool _isCompleted;
        private int _playbackSerial;
        private int _wavVolume = 80;
        #endregion

        #region Properties for Static WAV Mode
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
                    return _byteRate > 0 ? (long)(_pcmData.Length * 1000.0 / _byteRate) : 0;
                }
            }
        }
        public bool IsPlaying => _isPlaying && !_isPaused && !_isCompleted;
        public bool IsPaused => _isPaused;
        public bool IsCompleted => _isCompleted;
        #endregion

        #region Constructors
        // Constructor for Streaming (FFmpeg) Mode
        public WinMmAudioPlayer(int sampleRate, int channels)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("WinMmAudioPlayer streaming output is only supported on Windows.");
            }

            _sampleRate = sampleRate;
            _channels = channels;

            WaveFormatEx waveFormat = new WaveFormatEx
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

        // Constructor for Static WAV Mode
        public WinMmAudioPlayer()
        {
        }
        #endregion

        #region Streaming (FFmpeg) Mode Implementation
        public void SetVolume(float volume)
        {
            _volume = Math.Clamp(volume, 0f, 1f);
            SetVolumeInternal(_volume);
        }

        private void SetVolumeInternal(float volume)
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed) return;
                ushort val = (ushort)(volume * 0xFFFF);
                uint combined = val | ((uint)val << 16);
                waveOutSetVolume(_hWaveOut, combined);
            }
        }

        public void Resume()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed) return;
                waveOutRestart(_hWaveOut);
            }
            _playbackClock.Start();
        }

        public void Pause()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed) return;
                waveOutPause(_hWaveOut);
            }
            _playbackClock.Stop();
        }

        public void Stop()
        {
            lock (_waveOutLock)
            {
                if (_hWaveOut != IntPtr.Zero && !_isDisposed)
                {
                    try
                    {
                        waveOutReset(_hWaveOut);
                    }
                    catch { }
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
                if (_hWaveOut != IntPtr.Zero && !_isDisposed)
                {
                    MmTime time = new MmTime { wType = TIME_BYTES };
                    if (waveOutGetPosition(_hWaveOut, ref time, Marshal.SizeOf<MmTime>()) == MMSYSERR_NOERROR)
                    {
                        var bytes = time.cb;
                        var bytesPerSec = _sampleRate * _channels * 2;
                        if (bytesPerSec > 0)
                        {
                            return (double)bytes / bytesPerSec;
                        }
                    }
                }
            }

            return _playbackTimeBaseSec + _playbackClock.Elapsed.TotalSeconds;
        }

        private unsafe void QueueNativeBufferPlayback(IntPtr nativeBuffer, int byteCount)
        {
            if (nativeBuffer == IntPtr.Zero || byteCount <= 0)
            {
                if (nativeBuffer != IntPtr.Zero)
                {
                    NativeMemory.Free((void*)nativeBuffer);
                }
                return;
            }

            lock (_waveOutLock)
            {
                if (_isDisposed || _hWaveOut == IntPtr.Zero)
                {
                    NativeMemory.Free((void*)nativeBuffer);
                    return;
                }

                ReapCompletedStreamingBuffersLocked(forceAll: false);
                if (_streamingBuffers.Count >= MaxQueuedStreamingBuffers)
                {
                    NativeMemory.Free((void*)nativeBuffer);
                    return;
                }

                var item = new StreamingWaveBuffer
                {
                    NativeBuffer = nativeBuffer
                };
                var headerSize = Marshal.SizeOf<WaveHeader>();
                try
                {
                    var header = new WaveHeader
                    {
                        lpData = nativeBuffer,
                        dwBufferLength = (uint)byteCount
                    };
                    item.HeaderPtr = Marshal.AllocHGlobal(headerSize);
                    Marshal.StructureToPtr(header, item.HeaderPtr, false);

                    if (waveOutPrepareHeader(_hWaveOut, item.HeaderPtr, headerSize) != MMSYSERR_NOERROR)
                    {
                        ReleaseStreamingBufferLocked(item, headerSize);
                        return;
                    }
                    item.IsPrepared = true;

                    if (waveOutWrite(_hWaveOut, item.HeaderPtr, headerSize) != MMSYSERR_NOERROR)
                    {
                        ReleaseStreamingBufferLocked(item, headerSize);
                        return;
                    }

                    _streamingBuffers.Enqueue(item);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"WinMM failed to queue streaming audio buffer: {ex.Message}");
                    ReleaseStreamingBufferLocked(item, headerSize);
                }
            }
        }

        public unsafe void QueueSamplesS16(short* samples, int count)
        {
            if (samples == null || count <= 0)
            {
                return;
            }

            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed) return;
            }

            int byteCount = checked(count * 2);
            void* nativeBuffer = NativeMemory.Alloc((nuint)byteCount);
            Buffer.MemoryCopy(samples, nativeBuffer, byteCount, byteCount);

            QueueNativeBufferPlayback((IntPtr)nativeBuffer, byteCount);
        }

        public unsafe void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                return;
            }

            lock (_waveOutLock)
            {
                if (_hWaveOut == IntPtr.Zero || _isDisposed) return;
            }

            int byteCount = checked(samples.Length * 2);
            byte* nativeBuffer = (byte*)NativeMemory.Alloc((nuint)byteCount);
            var dst = new Span<byte>(nativeBuffer, byteCount);
            for (var i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), PcmSampleConverter.FloatToS16(samples[i]));
            }

            QueueNativeBufferPlayback((IntPtr)nativeBuffer, byteCount);
        }

        private void ReapCompletedStreamingBuffersLocked(bool forceAll)
        {
            var headerSize = Marshal.SizeOf<WaveHeader>();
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
                ReleaseStreamingBufferLocked(head, headerSize);
            }
        }

        private unsafe void ReleaseStreamingBufferLocked(StreamingWaveBuffer item, int headerSize)
        {
            if (item.IsPrepared && _hWaveOut != IntPtr.Zero && item.HeaderPtr != IntPtr.Zero)
            {
                try
                {
                    waveOutUnprepareHeader(_hWaveOut, item.HeaderPtr, headerSize);
                }
                catch { }
            }

            if (item.HeaderPtr != IntPtr.Zero)
            {
                try
                {
                    Marshal.FreeHGlobal(item.HeaderPtr);
                }
                catch { }
                item.HeaderPtr = IntPtr.Zero;
            }

            if (item.NativeBuffer != IntPtr.Zero)
            {
                NativeMemory.Free((void*)item.NativeBuffer);
                item.NativeBuffer = IntPtr.Zero;
            }
        }
        #endregion

        #region Static WAV Mode Implementation
        public static bool IsSupportedWave(string path)
        {
            return PcmWaveReader.IsSupportedWave(path);
        }

        public bool Load(string path)
        {
            if (!PcmWaveReader.TryRead(path, out var waveData) || waveData == null)
            {
                return false;
            }

            return Load(waveData);
        }

        public bool Load(PcmWaveData waveData)
        {
            StopWav();

            lock (_lock)
            {
                if (_isDisposed || waveData == null || !waveData.Format.IsValid || waveData.PcmBytes.Length == 0)
                {
                    return false;
                }

                _wavSampleRate = waveData.Format.SampleRate;
                _wavChannels = (short)waveData.Format.Channels;
                _bitsPerSample = (short)waveData.Format.BitsPerSample;
                _blockAlign = (short)waveData.Format.BlockAlign;
                _byteRate = waveData.Format.ByteRate;
                _pcmData = waveData.PcmBytes;

                _startByte = 0;
                _isCompleted = false;
                _isPaused = false;
                _isPlaying = false;
                return _pcmData.Length > 0;
            }
        }

        void IPcmAudioPlayer.Pause() => PauseWav();

        void IPcmAudioPlayer.Resume() => ResumeWav();

        void IPcmAudioPlayer.Stop() => StopWav();

        public void Play(long positionMs = 0)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("WinMmAudioPlayer playback is only supported on Windows.");
            }

            Thread? priorThread;
            int reservedSerial;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return;
                }

                StopWavLocked(out priorThread);
                reservedSerial = _playbackSerial;
            }

            JoinPlaybackThread(priorThread);

            lock (_lock)
            {
                if (_isDisposed || reservedSerial != _playbackSerial)
                {
                    return;
                }

                _startByte = AlignBytePosition((long)(positionMs * _byteRate / 1000.0));
                var cancellation = new WavPlaybackCancellation();
                _activeWavCancellation = cancellation;
                _isCompleted = false;
                _isPaused = false;
                var state = new PlaybackState(
                    ++_playbackSerial,
                    cancellation,
                    _pcmData,
                    _wavSampleRate,
                    _wavChannels,
                    _bitsPerSample,
                    _blockAlign,
                    _byteRate,
                    _startByte);
                _playThread = new Thread(() => PlaybackLoop(state))
                {
                    IsBackground = true,
                    Name = "PCM WAV Preview"
                };
                _playThread.Start();
            }
        }

        public void PauseWav()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_lock)
            {
                if (_waveOut == IntPtr.Zero)
                {
                    return;
                }

                waveOutPause(_waveOut);
                _isPaused = true;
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
                if (_waveOut == IntPtr.Zero)
                {
                    return;
                }

                waveOutRestart(_waveOut);
                _isPaused = false;
            }
        }

        public void StopWav()
        {
            Thread? threadToJoin;
            lock (_lock)
            {
                StopWavLocked(out threadToJoin);
            }

            JoinPlaybackThread(threadToJoin);
        }

        public void Seek(long positionMs)
        {
            bool shouldPlay;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return;
                }

                shouldPlay = _isPlaying || _isPaused;
                if (!shouldPlay)
                {
                    _startByte = AlignBytePosition((long)(positionMs * _byteRate / 1000.0));
                    _isCompleted = false;
                    return;
                }
            }

            Play(positionMs);
        }

        public long GetPositionMs()
        {
            lock (_lock)
            {
                var bytes = _startByte;
                if (OperatingSystem.IsWindows())
                {
                    var handle = _waveOut;
                    if (handle != IntPtr.Zero)
                    {
                        var time = new MmTime { wType = TIME_BYTES };
                        if (waveOutGetPosition(handle, ref time, Marshal.SizeOf<MmTime>()) == MMSYSERR_NOERROR)
                        {
                            bytes = _startByte + time.cb;
                        }
                    }
                }

                if (_byteRate <= 0)
                {
                    return 0;
                }

                bytes = Math.Clamp(bytes, 0, _pcmData.Length);
                return (long)(bytes * 1000.0 / _byteRate);
            }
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

        private void StopWavLocked(out Thread? threadToJoin)
        {
            _activeWavCancellation.RequestStop();
            _playbackSerial++;
            var handle = _waveOut;
            _waveOut = IntPtr.Zero;
            if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                try
                {
                    waveOutReset(handle);
                }
                catch {}
            }

            threadToJoin = _playThread;
            _playThread = null;
            _isPlaying = false;
            _isPaused = false;
        }

        private static void JoinPlaybackThread(Thread? thread)
        {
            if (thread != null && thread != Thread.CurrentThread)
            {
                try
                {
                    thread.Join(PlaybackThreadJoinTimeout);
                }
                catch
                {
                }
            }
        }

        private void PlaybackLoop(PlaybackState state)
        {
            var waveFormat = new WaveFormatEx
            {
                wFormatTag = 1,
                nChannels = state.Channels,
                nSamplesPerSec = state.SampleRate,
                nAvgBytesPerSec = state.ByteRate,
                nBlockAlign = state.BlockAlign,
                wBitsPerSample = state.BitsPerSample,
                cbSize = 0
            };

            var result = waveOutOpen(out var handle, WAVE_MAPPER, ref waveFormat, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
            if (result != MMSYSERR_NOERROR)
            {
                lock (_lock)
                {
                    if (state.Serial == _playbackSerial)
                    {
                        _isPlaying = false;
                        _isCompleted = true;
                    }
                }
                return;
            }

            lock (_lock)
            {
                if (_isDisposed || state.Serial != _playbackSerial || state.Cancellation.IsStopRequested)
                {
                    waveOutClose(handle);
                    return;
                }

                _waveOut = handle;
                waveOutSetVolume(handle, BuildWinMmVolume(_wavVolume));
                _isPlaying = true;
            }

            try
            {
                var offset = (int)Math.Min(state.StartByte, state.PcmData.Length);
                var count = AlignBufferLength(state.PcmData.Length - offset, state.BlockAlign);
                if (count <= 0)
                {
                    offset = state.PcmData.Length;
                }
                else if (WriteBufferWav(handle, state.PcmData, offset, count, state.Cancellation))
                {
                    offset = state.PcmData.Length;
                }

                lock (_lock)
                {
                    if (state.Serial == _playbackSerial)
                    {
                        _isCompleted = !state.Cancellation.IsStopRequested && offset >= state.PcmData.Length;
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    try
                    {
                        waveOutReset(handle);
                        waveOutClose(handle);
                    }
                    catch {}
                    if (state.Serial == _playbackSerial)
                    {
                        _waveOut = IntPtr.Zero;
                        _isPlaying = false;
                        _isPaused = false;
                    }
                }
            }
        }

        private unsafe bool WriteBufferWav(IntPtr handle, byte[] pcmData, int offset, int count, WavPlaybackCancellation cancellation)
        {
            void* nativeBuffer = NativeMemory.Alloc((nuint)count);
            var headerPtr = IntPtr.Zero;
            var headerPrepared = false;
            var headerQueued = false;
            var playbackDone = false;
            try
            {
                pcmData.AsSpan(offset, count).CopyTo(new Span<byte>(nativeBuffer, count));

                var header = new WaveHeader
                {
                    lpData = (IntPtr)nativeBuffer,
                    dwBufferLength = (uint)count
                };
                var headerSize = Marshal.SizeOf<WaveHeader>();
                headerPtr = Marshal.AllocHGlobal(headerSize);
                Marshal.StructureToPtr(header, headerPtr, false);

                if (waveOutPrepareHeader(handle, headerPtr, headerSize) != MMSYSERR_NOERROR)
                {
                    return false;
                }
                headerPrepared = true;

                if (cancellation.IsStopRequested)
                {
                    return false;
                }

                if (waveOutWrite(handle, headerPtr, headerSize) != MMSYSERR_NOERROR)
                {
                    return false;
                }
                headerQueued = true;

                while (!cancellation.IsStopRequested)
                {
                    var currentHeader = Marshal.PtrToStructure<WaveHeader>(headerPtr);
                    if ((currentHeader.dwFlags & WHDR_DONE) == WHDR_DONE)
                    {
                        playbackDone = true;
                        break;
                    }

                    Thread.Sleep(5);
                }

                return !cancellation.IsStopRequested;
            }
            finally
            {
                if (headerPrepared && headerPtr != IntPtr.Zero)
                {
                    if (headerQueued && !playbackDone)
                    {
                        waveOutReset(handle);
                    }

                    waveOutUnprepareHeader(handle, headerPtr, Marshal.SizeOf<WaveHeader>());
                }

                if (headerPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(headerPtr);
                }

                if (nativeBuffer != null)
                {
                    NativeMemory.Free(nativeBuffer);
                }
            }
        }

        private long AlignBytePosition(long bytePosition)
        {
            if (_blockAlign <= 0)
            {
                return Math.Max(0, bytePosition);
            }

            return Math.Clamp(bytePosition / _blockAlign * _blockAlign, 0, _pcmData.Length);
        }

        private static int AlignBufferLength(int size, short blockAlign)
        {
            if (blockAlign <= 0)
            {
                return size;
            }

            return size / blockAlign * blockAlign;
        }

        private static uint BuildWinMmVolume(int volume)
        {
            var value = (uint)Math.Clamp(volume * 0xFFFF / 100, 0, 0xFFFF);
            return value | (value << 16);
        }
        #endregion

        #region IDisposable Implementation
        public void Dispose()
        {
            Thread? threadToJoin;
            lock (_lock)
            {
                if (_isDisposed) return;
                _isDisposed = true;
                StopWavLocked(out threadToJoin);
            }

            JoinPlaybackThread(threadToJoin);

            lock (_lock)
            {
                _pcmData = Array.Empty<byte>();
                _startByte = 0;
                _byteRate = 0;
                _isCompleted = false;
            }

            // Stop and clean up streaming mode resources under _waveOutLock
            lock (_waveOutLock)
            {
                if (_hWaveOut != IntPtr.Zero && OperatingSystem.IsWindows())
                {
                    try
                    {
                        waveOutReset(_hWaveOut);
                    }
                    catch {}

                    ReapCompletedStreamingBuffersLocked(forceAll: true);

                    try
                    {
                        waveOutClose(_hWaveOut);
                    }
                    catch {}
                    _hWaveOut = IntPtr.Zero;
                }
                else
                {
                    ReapCompletedStreamingBuffersLocked(forceAll: true);
                }
            }
            _playbackClock.Stop();
        }
        #endregion
    }
}
