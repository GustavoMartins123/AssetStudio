using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using FFmpegVideoPlayer.Core;
using OpenTK.Audio.OpenAL;

namespace AssetStudio.Avalonia.Services.Audio
{
    internal readonly record struct OpenAlDiagnostics(
        string? ResolvedLibraryPath,
        string? DeviceSpecifier,
        string? Vendor,
        string? Renderer,
        string? Version);

    /// <summary>
    /// Shared, ref-counted, thread-safe OpenAL device &amp; context manager backed by <c>OpenTK.Audio.OpenAL</c>.
    /// Keeps a single process-wide <see cref="ALDevice"/> / <see cref="ALContext"/> so simultaneous WAV preview
    /// and video streaming players never clobber each other's current OpenAL context.
    /// </summary>
    internal static class OpenAlContextManager
    {
        internal const string OpenAlOverrideEnvVar = "ASSETSTUDIO_OPENAL_PATH";
        internal const string MacOsSystemFramework = "/System/Library/Frameworks/OpenAL.framework/OpenAL";

        private static readonly object SyncRoot = new();
        private static ALDevice _device = ALDevice.Null;
        private static ALContext _context = ALContext.Null;
        private static int _leaseCount;
        private static bool _macOsLibraryProbed;
        private static string? _resolvedLibraryPath;
        private static string? _macOsLibraryLoadError;
        private static bool _lastFailureWasNoAudioDevice;

        internal static string? ResolvedLibraryPath
        {
            get { lock (SyncRoot) { return _resolvedLibraryPath; } }
        }

        internal static bool LastFailureWasNoAudioDevice
        {
            get { lock (SyncRoot) { return _lastFailureWasNoAudioDevice; } }
        }

        internal static IReadOnlyList<string> GetMacOsLibraryCandidates(
            string baseDirectory,
            Architecture architecture,
            string? envOverride = null)
        {
            var candidates = new List<string>(20);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string? candidate)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    candidates.Add(candidate);
                }
            }

            Add(envOverride?.Trim());

            string? archFolder = architecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X64 => "x64",
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                if (archFolder != null)
                {
                    Add(Path.Combine(baseDirectory, archFolder, "libopenal.1.dylib"));
                    Add(Path.Combine(baseDirectory, archFolder, "libopenal.dylib"));
                }

                Add(Path.Combine(baseDirectory, "libopenal.1.dylib"));
                Add(Path.Combine(baseDirectory, "libopenal.dylib"));

                var frameworksDir = Path.GetFullPath(Path.Combine(baseDirectory, "..", "Frameworks"));
                Add(Path.Combine(frameworksDir, "libopenal.1.dylib"));
                Add(Path.Combine(frameworksDir, "libopenal.dylib"));
            }

            // Stock macOS system framework (present in dyld shared cache on Intel and Apple Silicon).
            Add(MacOsSystemFramework);
            Add("/System/Library/Frameworks/OpenAL.framework/Versions/A/OpenAL");

            // Homebrew OpenAL-Soft fallbacks (Apple Silicon /opt/homebrew and Intel /usr/local).
            Add("/opt/homebrew/opt/openal-soft/lib/libopenal.1.dylib");
            Add("/opt/homebrew/opt/openal-soft/lib/libopenal.dylib");
            Add("/opt/homebrew/lib/libopenal.1.dylib");
            Add("/opt/homebrew/lib/libopenal.dylib");
            Add("/usr/local/opt/openal-soft/lib/libopenal.1.dylib");
            Add("/usr/local/opt/openal-soft/lib/libopenal.dylib");
            Add("/usr/local/lib/libopenal.1.dylib");
            Add("/usr/local/lib/libopenal.dylib");

            // Default dyld search path fallback.
            Add("libopenal.1.dylib");
            Add("libopenal.dylib");

            return candidates;
        }

        private static bool EnsureMacOsLibraryResolvedLocked(out string? error)
        {
            if (!OperatingSystem.IsMacOS())
            {
                error = null;
                return true;
            }

            if (_macOsLibraryProbed)
            {
                error = _macOsLibraryLoadError;
                return _resolvedLibraryPath != null;
            }

            _macOsLibraryProbed = true;
            var candidates = GetMacOsLibraryCandidates(
                AppContext.BaseDirectory,
                RuntimeInformation.ProcessArchitecture,
                Environment.GetEnvironmentVariable(OpenAlOverrideEnvVar));

            foreach (var candidate in candidates)
            {
                if (!NativeLibrary.TryLoad(candidate, out nint handle))
                {
                    continue;
                }

                bool valid = NativeLibrary.TryGetExport(handle, "alcOpenDevice", out _)
                    && NativeLibrary.TryGetExport(handle, "alGenSources", out _);
                NativeLibrary.Free(handle);

                if (valid)
                {
                    _resolvedLibraryPath = candidate;
                    _macOsLibraryLoadError = null;
                    OpenALLibraryNameContainer.OverridePath = candidate;
                    error = null;
                    return true;
                }
            }

            _macOsLibraryLoadError = $"OpenAL native library unavailable on macOS (probed: {string.Join(", ", candidates)}).";
            error = _macOsLibraryLoadError;
            return false;
        }

        internal static OpenAlDiagnostics QueryDiagnostics()
        {
            lock (SyncRoot)
            {
                if (_leaseCount <= 0 || _device == ALDevice.Null || _context == ALContext.Null)
                {
                    return new OpenAlDiagnostics(_resolvedLibraryPath, null, null, null, null);
                }

                EnsureContextCurrentLocked();
                string? deviceSpec = null;
                string? vendor = null;
                string? renderer = null;
                string? version = null;
                try { deviceSpec = ALC.GetString(_device, AlcGetString.DeviceSpecifier); } catch { }
                try { vendor = AL.Get(ALGetString.Vendor); } catch { }
                try { renderer = AL.Get(ALGetString.Renderer); } catch { }
                try { version = AL.Get(ALGetString.Version); } catch { }
                try { _ = AL.GetError(); } catch { }
                return new OpenAlDiagnostics(_resolvedLibraryPath, deviceSpec, vendor, renderer, version);
            }
        }

        public static bool TryAcquireLease(out OpenAlContextLease? lease, out string? error)
        {
            lock (SyncRoot)
            {
                _lastFailureWasNoAudioDevice = false;

                if (_leaseCount > 0 && _device != ALDevice.Null && _context != ALContext.Null)
                {
                    _leaseCount++;
                    lease = new OpenAlContextLease();
                    error = null;
                    return true;
                }

                if (!EnsureMacOsLibraryResolvedLocked(out error))
                {
                    lease = null;
                    return false;
                }

                try
                {
                    var device = ALC.OpenDevice(null);
                    if (device == ALDevice.Null)
                    {
                        _lastFailureWasNoAudioDevice = true;
                        lease = null;
                        error = "OpenAL could not open a default audio playback device.";
                        return false;
                    }

                    var context = ALC.CreateContext(device, (int[]?)null);
                    if (context == ALContext.Null)
                    {
                        try { ALC.CloseDevice(device); } catch { }
                        lease = null;
                        error = "OpenAL could not create an audio context.";
                        return false;
                    }

                    if (!ALC.MakeContextCurrent(context))
                    {
                        try { ALC.DestroyContext(context); } catch { }
                        try { ALC.CloseDevice(device); } catch { }
                        lease = null;
                        error = "OpenAL could not activate its audio context.";
                        return false;
                    }

                    // Clear any initial error state.
                    try { _ = AL.GetError(); } catch { }

                    _device = device;
                    _context = context;
                    _leaseCount = 1;
                    lease = new OpenAlContextLease();
                    error = null;
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException
                    or EntryPointNotFoundException
                    or BadImageFormatException
                    or TypeInitializationException
                    or InvalidOperationException)
                {
                    lease = null;
                    error = $"OpenAL native library unavailable: {ex.Message}";
                    return false;
                }
                catch (Exception ex)
                {
                    lease = null;
                    error = $"OpenAL initialization failed: {ex.Message}";
                    return false;
                }
            }
        }

        public static void Execute(Action action)
        {
            lock (SyncRoot)
            {
                if (_leaseCount <= 0 || _context == ALContext.Null)
                {
                    return;
                }

                EnsureContextCurrentLocked();
                action();
            }
        }

        public static T Execute<T>(Func<T> func, T fallback = default!)
        {
            lock (SyncRoot)
            {
                if (_leaseCount <= 0 || _context == ALContext.Null)
                {
                    return fallback;
                }

                EnsureContextCurrentLocked();
                return func();
            }
        }

        internal static void ReleaseLease()
        {
            lock (SyncRoot)
            {
                if (_leaseCount <= 0)
                {
                    return;
                }

                _leaseCount--;
                if (_leaseCount > 0)
                {
                    return;
                }

                var context = _context;
                var device = _device;
                _context = ALContext.Null;
                _device = ALDevice.Null;

                try
                {
                    if (ALC.GetCurrentContext() == context)
                    {
                        ALC.MakeContextCurrent(ALContext.Null);
                    }
                }
                catch { }

                if (context != ALContext.Null)
                {
                    try { ALC.DestroyContext(context); } catch { }
                }

                if (device != ALDevice.Null)
                {
                    try { ALC.CloseDevice(device); } catch { }
                }
            }
        }

        private static void EnsureContextCurrentLocked()
        {
            if (ALC.GetCurrentContext() != _context)
            {
                ALC.MakeContextCurrent(_context);
            }
        }
    }

    internal sealed class OpenAlContextLease : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                OpenAlContextManager.ReleaseLease();
            }
        }
    }

    /// <summary>
    /// Native cross-platform OpenAL static PCM WAV player (zero background thread, hardware/OpenAL-Soft
    /// mixed gain, exact <c>AL_BYTE_OFFSET</c> seek and position reporting).
    /// Works on Linux (<c>libopenal.so.1</c>), macOS (<c>OpenAL.framework</c>), and Windows (<c>openal32.dll</c>).
    /// </summary>
    public sealed class OpenAlPcmAudioPlayer : IPcmAudioPlayer
    {
        private readonly object _lock = new();
        private readonly OpenAlContextLease _lease;
        private int _source;
        private int _buffer;
        private PcmWaveFormat _format;
        private byte[] _pcmData = Array.Empty<byte>();
        private long _durationMs;
        private int _volume = 80;
        private long _anchorByte;
        private bool _hasStarted;
        private bool _isPaused;
        private bool _isCompleted;
        private bool _disposed;

        private OpenAlPcmAudioPlayer(OpenAlContextLease lease, int source)
        {
            _lease = lease;
            _source = source;
        }

        public static bool TryCreate(out OpenAlPcmAudioPlayer? player, out string? error)
        {
            player = null;
            if (!OpenAlContextManager.TryAcquireLease(out var lease, out error) || lease == null)
            {
                return false;
            }

            try
            {
                var source = OpenAlContextManager.Execute(() =>
                {
                    _ = AL.GetError();
                    var sid = AL.GenSource();
                    var err = AL.GetError();
                    if (sid == 0 || err != ALError.NoError)
                    {
                        if (sid != 0)
                        {
                            AL.DeleteSource(sid);
                        }
                        return 0;
                    }

                    AL.Source(sid, ALSourcef.Gain, 0.8f);
                    return sid;
                });

                if (source == 0)
                {
                    lease.Dispose();
                    error = "OpenAL could not allocate an audio source.";
                    return false;
                }

                player = new OpenAlPcmAudioPlayer(lease, source);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                lease.Dispose();
                error = $"OpenAL PCM player creation failed: {ex.Message}";
                return false;
            }
        }

        public string BackendName => "OpenAL PCM";

        public long DurationMs
        {
            get { lock (_lock) { return _durationMs; } }
        }

        public bool IsPlaying
        {
            get
            {
                lock (_lock)
                {
                    RefreshStateLocked();
                    return _hasStarted && !_isPaused && !_isCompleted;
                }
            }
        }

        public bool IsPaused
        {
            get
            {
                lock (_lock)
                {
                    RefreshStateLocked();
                    return _isPaused;
                }
            }
        }

        public bool IsCompleted
        {
            get
            {
                lock (_lock)
                {
                    RefreshStateLocked();
                    return _isCompleted;
                }
            }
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
            if (waveData == null || !waveData.Format.IsValid || waveData.PcmBytes.Length == 0)
            {
                return false;
            }

            var alFormat = MapFormat(waveData.Format);
            if (alFormat == null)
            {
                return false;
            }

            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return false;
                }

                var oldBuffer = _buffer;
                var loadOutcome = OpenAlContextManager.Execute(() =>
                {
                    _ = AL.GetError();
                    var newBuffer = AL.GenBuffer();
                    if (newBuffer == 0)
                    {
                        return 0;
                    }

                    AL.BufferData(newBuffer, alFormat.Value, (ReadOnlySpan<byte>)waveData.PcmBytes, waveData.Format.SampleRate);
                    if (AL.GetError() != ALError.NoError)
                    {
                        AL.DeleteBuffer(newBuffer);
                        return 0;
                    }

                    AL.SourceStop(_source);
                    AL.Source(_source, ALSourcei.Buffer, 0);
                    AL.Source(_source, ALSourcei.Buffer, newBuffer);
                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                    if (AL.GetError() != ALError.NoError)
                    {
                        AL.Source(_source, ALSourcei.Buffer, 0);
                        AL.DeleteBuffer(newBuffer);
                        if (oldBuffer != 0)
                        {
                            AL.Source(_source, ALSourcei.Buffer, oldBuffer);
                            if (AL.GetError() == ALError.NoError)
                            {
                                return 0;
                            }

                            AL.Source(_source, ALSourcei.Buffer, 0);
                            AL.DeleteBuffer(oldBuffer);
                            _buffer = 0;
                            return -1;
                        }

                        return -1;
                    }

                    if (oldBuffer != 0)
                    {
                        AL.DeleteBuffer(oldBuffer);
                    }

                    _buffer = newBuffer;
                    return 1;
                });

                if (loadOutcome != 1)
                {
                    if (loadOutcome < 0)
                    {
                        _format = default;
                        _pcmData = Array.Empty<byte>();
                        _durationMs = 0;
                        _anchorByte = 0;
                        _hasStarted = false;
                        _isPaused = false;
                        _isCompleted = false;
                    }

                    return false;
                }

                _format = waveData.Format;
                _pcmData = waveData.PcmBytes;
                _durationMs = waveData.DurationMs;
                _anchorByte = 0;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                return true;
            }
        }

        public void Play(long positionMs = 0)
        {
            lock (_lock)
            {
                if (_disposed || _source == 0 || _buffer == 0 || _pcmData.Length == 0)
                {
                    return;
                }

                var alignedByte = (int)Math.Min(
                    _format.MillisecondsToAlignedByteOffset(positionMs, _pcmData.Length),
                    int.MaxValue);

                if (alignedByte >= _pcmData.Length)
                {
                    OpenAlContextManager.Execute(() => AL.SourceStop(_source));
                    _anchorByte = _pcmData.Length;
                    _hasStarted = false;
                    _isPaused = false;
                    _isCompleted = true;
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    AL.SourceStop(_source);
                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                    AL.Source(_source, ALSourcei.ByteOffset, alignedByte);
                    AL.SourcePlay(_source);
                    if (alignedByte > 0)
                    {
                        var observed = AL.GetSource(_source, ALGetSourcei.ByteOffset);
                        if (observed == 0)
                        {
                            AL.Source(_source, ALSourcei.ByteOffset, alignedByte);
                        }
                    }
                });

                _anchorByte = alignedByte;
                _hasStarted = true;
                _isPaused = false;
                _isCompleted = false;
            }
        }

        public void Pause()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0 || !_hasStarted || _isPaused || _isCompleted)
                {
                    return;
                }

                RefreshStateLocked();
                if (!_hasStarted || _isCompleted)
                {
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    var offset = AL.GetSource(_source, ALGetSourcei.ByteOffset);
                    if (offset >= 0)
                    {
                        _anchorByte = Math.Clamp(offset, 0, _pcmData.Length);
                    }

                    AL.SourcePause(_source);
                });

                _isPaused = true;
            }
        }

        public void Resume()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0 || _buffer == 0 || !_isPaused)
                {
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                    AL.SourcePlay(_source);
                });

                _isPaused = false;
                _hasStarted = true;
                _isCompleted = false;
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    AL.SourceStop(_source);
                    AL.SourceRewind(_source);
                });

                _anchorByte = 0;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
            }
        }

        public void Seek(long positionMs)
        {
            lock (_lock)
            {
                if (_disposed || _pcmData.Length == 0)
                {
                    return;
                }

                RefreshStateLocked();
                var shouldPlay = (_hasStarted && !_isCompleted) || _isPaused;
                if (shouldPlay)
                {
                    Play(positionMs);
                    return;
                }

                _anchorByte = _format.MillisecondsToAlignedByteOffset(positionMs, _pcmData.Length);
                _isCompleted = false;
            }
        }

        public long GetPositionMs()
        {
            lock (_lock)
            {
                if (_disposed || _format.ByteRate <= 0 || _pcmData.Length == 0)
                {
                    return 0;
                }

                RefreshStateLocked();
                if (_isCompleted)
                {
                    return _durationMs;
                }

                long bytePos = _anchorByte;
                if (_hasStarted && !_isPaused && _source != 0)
                {
                    var liveOffset = OpenAlContextManager.Execute(
                        () => AL.GetSource(_source, ALGetSourcei.ByteOffset),
                        fallback: -1);
                    if (liveOffset >= 0)
                    {
                        bytePos = liveOffset;
                        _anchorByte = Math.Clamp(liveOffset, 0, _pcmData.Length);
                    }
                }

                bytePos = Math.Clamp(bytePos, 0, _pcmData.Length);
                return _format.BytesToMilliseconds(bytePos);
            }
        }

        public void SetVolume(int volume)
        {
            lock (_lock)
            {
                _volume = Math.Clamp(volume, 0, 100);
                if (_disposed || _source == 0)
                {
                    return;
                }

                var gain = _volume / 100f;
                OpenAlContextManager.Execute(() => AL.Source(_source, ALSourcef.Gain, gain));
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                _format = default;
                _pcmData = Array.Empty<byte>();
                _durationMs = 0;
                _anchorByte = 0;
                var source = _source;
                var buffer = _buffer;
                _source = 0;
                _buffer = 0;

                OpenAlContextManager.Execute(() =>
                {
                    if (source != 0)
                    {
                        try { AL.SourceStop(source); } catch { }
                        try { AL.Source(source, ALSourcei.Buffer, 0); } catch { }
                        try { AL.DeleteSource(source); } catch { }
                    }

                    if (buffer != 0)
                    {
                        try { AL.DeleteBuffer(buffer); } catch { }
                    }

                    try { _ = AL.GetError(); } catch { }
                });

                _lease.Dispose();
            }
        }

        private void RefreshStateLocked()
        {
            if (_disposed || !_hasStarted || _isPaused || _isCompleted || _source == 0)
            {
                return;
            }

            var state = OpenAlContextManager.Execute(
                () => (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState),
                fallback: ALSourceState.Stopped);

            if (state == ALSourceState.Stopped)
            {
                _isCompleted = true;
                _hasStarted = false;
                _isPaused = false;
                _anchorByte = _pcmData.Length;
            }
        }

        private static ALFormat? MapFormat(PcmWaveFormat format)
        {
            return (format.Channels, format.BitsPerSample) switch
            {
                (1, 8) => ALFormat.Mono8,
                (1, 16) => ALFormat.Mono16,
                (2, 8) => ALFormat.Stereo8,
                (2, 16) => ALFormat.Stereo16,
                _ => null
            };
        }
    }

    /// <summary>
    /// Native cross-platform OpenAL streaming <see cref="IAudioPlayer"/> for <c>FFmpegMediaPlayer</c>
    /// and <c>VideoPlayerControl</c>. Reuses pooled OpenAL buffers, downmixes &gt;2 channels to stereo,
    /// and reports accurate sample-frame playback time for A/V sync.
    /// </summary>
    public sealed class OpenAlStreamingAudioPlayer : IAudioPlayer, IDisposable
    {
        private const int MaxQueuedBuffers = 256;

        private readonly record struct QueuedBuffer(int BufferId, long FrameCount);

        private readonly object _lock = new();
        private readonly OpenAlContextLease _lease;
        private readonly int _sampleRate;
        private readonly int _inputChannels;
        private readonly int _outputChannels;
        private readonly ALFormat _alFormat;
        private readonly Queue<QueuedBuffer> _queuedBuffers = new();
        private readonly Stack<int> _freeBuffers = new();
        private int _source;
        private float _volume = 1f;
        private long _completedFrames;
        private bool _isPaused;
        private bool _disposed;

        internal ALError LastDisposeError { get; private set; } = ALError.NoError;

        private OpenAlStreamingAudioPlayer(OpenAlContextLease lease, int source, int sampleRate, int inputChannels)
        {
            _lease = lease;
            _source = source;
            _sampleRate = sampleRate;
            _inputChannels = inputChannels;
            _outputChannels = inputChannels == 1 ? 1 : 2;
            _alFormat = _outputChannels == 1 ? ALFormat.Mono16 : ALFormat.Stereo16;
        }

        public static bool TryCreate(int sampleRate, int channels, out OpenAlStreamingAudioPlayer? player, out string? error)
        {
            player = null;
            if (sampleRate <= 0 || channels <= 0)
            {
                error = $"Invalid OpenAL audio format: {sampleRate} Hz, {channels} ch.";
                return false;
            }

            if (!OpenAlContextManager.TryAcquireLease(out var lease, out error) || lease == null)
            {
                return false;
            }

            try
            {
                var source = OpenAlContextManager.Execute(() =>
                {
                    _ = AL.GetError();
                    var sid = AL.GenSource();
                    var err = AL.GetError();
                    if (sid == 0 || err != ALError.NoError)
                    {
                        if (sid != 0)
                        {
                            AL.DeleteSource(sid);
                        }
                        return 0;
                    }

                    AL.Source(sid, ALSourcef.Gain, 1f);
                    return sid;
                });

                if (source == 0)
                {
                    lease.Dispose();
                    error = "OpenAL could not allocate a streaming audio source.";
                    return false;
                }

                player = new OpenAlStreamingAudioPlayer(lease, source, sampleRate, channels);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                lease.Dispose();
                error = $"OpenAL streaming player creation failed: {ex.Message}";
                return false;
            }
        }

        public void SetVolume(float volume)
        {
            var clamped = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 0f;
            lock (_lock)
            {
                _volume = clamped;
                if (_disposed || _source == 0)
                {
                    return;
                }

                OpenAlContextManager.Execute(() => AL.Source(_source, ALSourcef.Gain, clamped));
            }
        }

        public void Resume()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                _isPaused = false;
                OpenAlContextManager.Execute(() =>
                {
                    ReapProcessedBuffersLocked();
                    if (_queuedBuffers.Count > 0)
                    {
                        AL.Source(_source, ALSourcef.Gain, _volume);
                        AL.SourcePlay(_source);
                    }
                });
            }
        }

        public void Pause()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                _isPaused = true;
                OpenAlContextManager.Execute(() => AL.SourcePause(_source));
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                _isPaused = false;
                _completedFrames = 0;

                OpenAlContextManager.Execute(() =>
                {
                    AL.SourceStop(_source);
                    UnqueueAllBuffersLocked();
                });
            }
        }

        public double GetPlaybackTime()
        {
            lock (_lock)
            {
                if (_disposed || _source == 0 || _sampleRate <= 0)
                {
                    return 0.0;
                }

                return OpenAlContextManager.Execute(() =>
                {
                    ReapProcessedBuffersLocked();
                    var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                    var currentOffset = state is ALSourceState.Playing or ALSourceState.Paused
                        ? Math.Max(0, AL.GetSource(_source, ALGetSourcei.SampleOffset))
                        : 0;
                    return (_completedFrames + currentOffset) / (double)_sampleRate;
                }, fallback: 0.0);
            }
        }

        public unsafe void QueueSamplesS16(short* samples, int count)
        {
            if (samples == null || count <= 0)
            {
                return;
            }

            byte[] pcmBytes;
            if (_inputChannels <= 2)
            {
                var byteCount = count * 2;
                pcmBytes = new byte[byteCount];
                Marshal.Copy((IntPtr)samples, pcmBytes, 0, byteCount);
            }
            else
            {
                var span = new ReadOnlySpan<short>(samples, count);
                pcmBytes = PcmSampleConverter.DownmixS16ToStereoBytes(span, _inputChannels);
            }

            QueuePcmBytes(pcmBytes);
        }

        public void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                return;
            }

            if (_inputChannels <= 2)
            {
                QueuePcmBytes(PcmSampleConverter.FloatSamplesToS16Bytes(samples));
                return;
            }

            var shorts = new short[samples.Length];
            for (var i = 0; i < samples.Length; i++)
            {
                shorts[i] = PcmSampleConverter.FloatToS16(samples[i]);
            }

            QueuePcmBytes(PcmSampleConverter.DownmixS16ToStereoBytes(shorts, _inputChannels));
        }

        private void QueuePcmBytes(byte[] pcmBytes)
        {
            var frameBytes = _outputChannels * 2;
            if (pcmBytes.Length < frameBytes)
            {
                return;
            }

            var alignedLen = pcmBytes.Length / frameBytes * frameBytes;
            var frameCount = alignedLen / frameBytes;

            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    ReapProcessedBuffersLocked();
                    if (_queuedBuffers.Count >= MaxQueuedBuffers)
                    {
                        return;
                    }

                    _ = AL.GetError();
                    var bufferId = _freeBuffers.Count > 0 ? _freeBuffers.Pop() : AL.GenBuffer();
                    if (bufferId == 0)
                    {
                        return;
                    }

                    AL.BufferData(bufferId, _alFormat, (ReadOnlySpan<byte>)pcmBytes.AsSpan(0, alignedLen), _sampleRate);
                    if (AL.GetError() != ALError.NoError)
                    {
                        _freeBuffers.Push(bufferId);
                        return;
                    }

                    AL.SourceQueueBuffer(_source, bufferId);
                    if (AL.GetError() != ALError.NoError)
                    {
                        _freeBuffers.Push(bufferId);
                        return;
                    }

                    _queuedBuffers.Enqueue(new QueuedBuffer(bufferId, frameCount));

                    if (!_isPaused)
                    {
                        var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                        if (state != ALSourceState.Playing)
                        {
                            AL.Source(_source, ALSourcef.Gain, _volume);
                            AL.SourcePlay(_source);
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                var source = _source;
                _source = 0;

                OpenAlContextManager.Execute(() =>
                {
                    try { _ = AL.GetError(); } catch { }
                    var buffersToDelete = new HashSet<int>();

                    if (source != 0)
                    {
                        try { AL.SourceStop(source); } catch { }
                        try
                        {
                            var processed = AL.GetSource(source, ALGetSourcei.BuffersProcessed);
                            while (processed-- > 0)
                            {
                                var id = AL.SourceUnqueueBuffer(source);
                                if (id != 0)
                                {
                                    buffersToDelete.Add(id);
                                }
                            }
                        }
                        catch { }

                        // Explicitly detach any remaining queued buffer (critical on Apple's OpenAL.framework
                        // where alDeleteBuffers returns AL_INVALID_OPERATION if any buffer stays attached).
                        try { AL.Source(source, ALSourcei.Buffer, 0); } catch { }
                        try { _ = AL.GetError(); } catch { }
                        try { AL.DeleteSource(source); } catch { }
                    }

                    while (_queuedBuffers.Count > 0)
                    {
                        var entry = _queuedBuffers.Dequeue();
                        if (entry.BufferId != 0)
                        {
                            buffersToDelete.Add(entry.BufferId);
                        }
                    }

                    while (_freeBuffers.Count > 0)
                    {
                        var id = _freeBuffers.Pop();
                        if (id != 0)
                        {
                            buffersToDelete.Add(id);
                        }
                    }

                    foreach (var id in buffersToDelete)
                    {
                        try { AL.DeleteBuffer(id); } catch { }
                    }

                    try
                    {
                        LastDisposeError = AL.GetError();
                        while (AL.GetError() != ALError.NoError) { }
                    }
                    catch { }
                });

                _lease.Dispose();
            }
        }

        private void ReapProcessedBuffersLocked()
        {
            if (_source == 0 || _queuedBuffers.Count == 0)
            {
                return;
            }

            var processed = AL.GetSource(_source, ALGetSourcei.BuffersProcessed);
            while (processed-- > 0 && _queuedBuffers.Count > 0)
            {
                var bufferId = AL.SourceUnqueueBuffer(_source);
                var entry = _queuedBuffers.Dequeue();
                _completedFrames += entry.FrameCount;
                if (bufferId != 0)
                {
                    _freeBuffers.Push(bufferId);
                }
            }
        }

        private void UnqueueAllBuffersLocked()
        {
            if (_source == 0)
            {
                _queuedBuffers.Clear();
                return;
            }

            var reclaimed = new HashSet<int>();
            var processed = AL.GetSource(_source, ALGetSourcei.BuffersProcessed);
            while (processed-- > 0)
            {
                var bufferId = AL.SourceUnqueueBuffer(_source);
                if (bufferId != 0 && reclaimed.Add(bufferId))
                {
                    _freeBuffers.Push(bufferId);
                }
            }

            // Ensure all remaining queued buffers are detached (Apple OpenAL.framework compatibility).
            AL.Source(_source, ALSourcei.Buffer, 0);
            _ = AL.GetError();

            while (_queuedBuffers.Count > 0)
            {
                var entry = _queuedBuffers.Dequeue();
                if (entry.BufferId != 0 && reclaimed.Add(entry.BufferId))
                {
                    _freeBuffers.Push(entry.BufferId);
                }
            }
        }
    }
}
