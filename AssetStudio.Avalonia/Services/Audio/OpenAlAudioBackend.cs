#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Multimedia;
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

            Add(MacOsSystemFramework);
            Add("/System/Library/Frameworks/OpenAL.framework/Versions/A/OpenAL");

            Add("/opt/homebrew/opt/openal-soft/lib/libopenal.1.dylib");
            Add("/opt/homebrew/opt/openal-soft/lib/libopenal.dylib");
            Add("/opt/homebrew/lib/libopenal.1.dylib");
            Add("/opt/homebrew/lib/libopenal.dylib");
            Add("/usr/local/opt/openal-soft/lib/libopenal.1.dylib");
            Add("/usr/local/opt/openal-soft/lib/libopenal.dylib");
            Add("/usr/local/lib/libopenal.1.dylib");
            Add("/usr/local/lib/libopenal.dylib");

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
                try { deviceSpec = ALC.GetString(_device, AlcGetString.DeviceSpecifier); } catch (Exception) { deviceSpec = null; }
                try { vendor = AL.Get(ALGetString.Vendor); } catch (Exception) { vendor = null; }
                try { renderer = AL.Get(ALGetString.Renderer); } catch (Exception) { renderer = null; }
                try { version = AL.Get(ALGetString.Version); } catch (Exception) { version = null; }
                try { _ = AL.GetError(); } catch (Exception) { /* diagnostic probe cleanup */ }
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
                        try { ALC.CloseDevice(device); } catch (Exception) { /* best-effort device close */ }
                        lease = null;
                        error = "OpenAL could not create an audio context.";
                        return false;
                    }

                    if (!ALC.MakeContextCurrent(context))
                    {
                        try { ALC.DestroyContext(context); } catch (Exception) { /* best-effort context destroy */ }
                        try { ALC.CloseDevice(device); } catch (Exception) { /* best-effort device close */ }
                        lease = null;
                        error = "OpenAL could not activate its audio context.";
                        return false;
                    }

                    try { _ = AL.GetError(); } catch (Exception) { /* clear initial AL error state */ }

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
                catch (Exception)
                {
                    // Best-effort context detach during release.
                }

                if (context != ALContext.Null)
                {
                    try { ALC.DestroyContext(context); } catch (Exception) { /* best-effort context destroy */ }
                }

                if (device != ALContext.Null)
                {
                    try { ALC.CloseDevice(device); } catch (Exception) { /* best-effort device close */ }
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
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                OpenAlContextManager.ReleaseLease();
            }
        }
    }

    /// <summary>
    /// Native cross-platform OpenAL PCM WAV player supporting both zero-retention static buffers
    /// for in-memory clips and a 6-buffer circular streaming ring for <see cref="IAudioPcmStream"/> sources.
    /// </summary>
    public sealed class OpenAlPcmAudioPlayer : IStreamingPcmAudioPlayer
    {
        private const int StreamingBufferCount = 6;
        private const int StreamingChunkMs = 40;
        private const int StreamingRefillWaitMs = 20;

        private readonly record struct QueuedStreamBuffer(int BufferId, long FrameCount);

        private readonly object _lock = new();
        private readonly object _streamIoLock = new();
        private readonly OpenAlContextLease _lease;
        private readonly Queue<QueuedStreamBuffer> _queuedStreamBuffers = new();
        private readonly Stack<int> _streamFreeBuffers = new();

        private int _source;
        private int _buffer;
        private PcmWaveFormat _format;
        private long _staticByteLength;
        private IAudioPcmStream? _pcmStream;
        private int _streamSourceChannels;
        private long _streamTotalFrames;
        private long _durationMs;
        private int _volume = 80;
        private long _anchorByte;
        private long _anchorFrame;
        private long _completedFrames;
        private bool _hasStarted;
        private bool _isPaused;
        private bool _isCompleted;
        private bool _eofReached;
        private bool _hasPendingSeek;
        private long _pendingSeekFrame;
        private int _mediaGeneration;
        private int _feederSerial;
        private Thread? _feederThread;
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

        public bool IsPlaying => GetStateSnapshot().IsPlaying;

        public bool IsPaused => GetStateSnapshot().IsPaused;

        public bool IsCompleted => GetStateSnapshot().IsCompleted;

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

            var alFormat = MapFormat(waveData.Format);
            if (alFormat == null)
            {
                return false;
            }

            Thread? priorFeeder;
            IAudioPcmStream? priorStream;
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return false;
                }

                priorFeeder = CancelFeederLocked();
                priorStream = DetachStreamLocked();
                _mediaGeneration++;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                _eofReached = false;
                _hasPendingSeek = false;
            }

            JoinThread(priorFeeder);
            DisposeStreamSafely(priorStream);

            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return false;
                }

                var alignedLength = waveData.Format.AlignByteCount(waveData.PcmBytes.Length);
                if (alignedLength <= 0)
                {
                    return false;
                }

                var loaded = OpenAlContextManager.Execute(() =>
                {
                    _ = AL.GetError();
                    AL.SourceStop(_source);
                    DeleteStreamingBuffersLocked();

                    // Detach and delete the previous static buffer before allocating/uploading the new one
                    // to avoid holding multiple full-clip native copies simultaneously.
                    AL.Source(_source, ALSourcei.Buffer, 0);
                    if (_buffer != 0)
                    {
                        try { AL.DeleteBuffer(_buffer); } catch (Exception) { /* best-effort buffer delete */ }
                        _buffer = 0;
                    }

                    _ = AL.GetError();
                    var newBuffer = AL.GenBuffer();
                    if (newBuffer == 0)
                    {
                        return false;
                    }

                    AL.BufferData(newBuffer, alFormat.Value, (ReadOnlySpan<byte>)waveData.PcmBytes.AsSpan(0, alignedLength), waveData.Format.SampleRate);
                    if (AL.GetError() != ALError.NoError)
                    {
                        AL.DeleteBuffer(newBuffer);
                        return false;
                    }

                    AL.Source(_source, ALSourcei.Buffer, newBuffer);
                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                    if (AL.GetError() != ALError.NoError)
                    {
                        AL.Source(_source, ALSourcei.Buffer, 0);
                        AL.DeleteBuffer(newBuffer);
                        return false;
                    }

                    _buffer = newBuffer;
                    return true;
                });

                if (!loaded)
                {
                    ClearMetadataLocked();
                    return false;
                }

                _format = waveData.Format;
                _staticByteLength = alignedLength;
                _streamTotalFrames = 0;
                _streamSourceChannels = 0;
                _durationMs = waveData.DurationMs;
                _anchorByte = 0;
                _anchorFrame = 0;
                _completedFrames = 0;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                return true;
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
            if (!format.IsValid || MapFormat(format) == null)
            {
                DisposeStreamQuietly(pcmStream);
                return false;
            }

            Thread? priorFeeder;
            IAudioPcmStream? priorStream = null;
            bool sameInstance;
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    DisposeStreamQuietly(pcmStream);
                    return false;
                }

                sameInstance = ReferenceEquals(_pcmStream, pcmStream);
                priorFeeder = CancelFeederLocked();
                if (!sameInstance)
                {
                    priorStream = DetachStreamLocked();
                }

                _mediaGeneration++;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                _eofReached = false;
                _hasPendingSeek = false;
            }

            JoinThread(priorFeeder);
            if (!sameInstance)
            {
                DisposeStreamSafely(priorStream);
            }

            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    DisposeStreamSafely(pcmStream);
                    return false;
                }

                OpenAlContextManager.Execute(() =>
                {
                    _ = AL.GetError();
                    AL.SourceStop(_source);
                    DeleteStreamingBuffersLocked();
                    AL.Source(_source, ALSourcei.Buffer, 0);
                    if (_buffer != 0)
                    {
                        try { AL.DeleteBuffer(_buffer); } catch (Exception) { /* best-effort buffer delete */ }
                        _buffer = 0;
                    }

                    _ = AL.GetError();
                });

                _format = format;
                _staticByteLength = 0;
                _pcmStream = pcmStream;
                _streamSourceChannels = pcmStream.Channels;
                _streamTotalFrames = pcmStream.TotalFrames;
                _durationMs = PcmWaveFormat.FramesToMilliseconds(pcmStream.TotalFrames, pcmStream.SampleRate);
                _anchorByte = 0;
                _anchorFrame = 0;
                _completedFrames = 0;
                _eofReached = false;
                _hasPendingSeek = false;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
                return true;
            }
        }

        public void ReleaseMedia()
        {
            Thread? priorFeeder;
            IAudioPcmStream? priorStream;
            lock (_lock)
            {
                priorFeeder = CancelFeederLocked();
                priorStream = DetachStreamLocked();
                _mediaGeneration++;
                ClearMetadataLocked();

                if (!_disposed && _source != 0)
                {
                    OpenAlContextManager.Execute(() =>
                    {
                        try { AL.SourceStop(_source); } catch (Exception) { /* best-effort source stop */ }
                        DeleteStreamingBuffersLocked();
                        try { AL.Source(_source, ALSourcei.Buffer, 0); } catch (Exception) { /* best-effort buffer detach */ }
                        if (_buffer != 0)
                        {
                            try { AL.DeleteBuffer(_buffer); } catch (Exception) { /* best-effort buffer delete */ }
                            _buffer = 0;
                        }

                        try { _ = AL.GetError(); } catch (Exception) { /* clear AL error state */ }
                    });
                }
            }

            JoinThread(priorFeeder);
            DisposeStreamSafely(priorStream);
        }

        AudioPlaybackStateSnapshot IStreamingPcmAudioPlayer.GetStateSnapshot() => GetStateSnapshot();

        internal AudioPlaybackStateSnapshot GetStateSnapshot()
        {
            lock (_lock)
            {
                if (_disposed || _format.ByteRate <= 0)
                {
                    return new AudioPlaybackStateSnapshot(false, false, false, 0, _disposed ? 0 : _durationMs);
                }

                if (_pcmStream != null && _streamTotalFrames > 0)
                {
                    long currentFrame = _anchorFrame;
                    if (_hasStarted && !_isPaused && !_isCompleted && _source != 0)
                    {
                        currentFrame = OpenAlContextManager.Execute(() =>
                        {
                            RefreshStreamingStateLocked();
                            if (_isCompleted)
                            {
                                return _streamTotalFrames;
                            }

                            var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                            var sampleOffset = state is ALSourceState.Playing or ALSourceState.Paused
                                ? Math.Max(0, AL.GetSource(_source, ALGetSourcei.SampleOffset))
                                : 0;
                            var observed = _queuedStreamBuffers.Count > 0
                                ? Math.Clamp(_completedFrames + sampleOffset, 0, _streamTotalFrames)
                                : _anchorFrame;
                            _anchorFrame = observed;
                            return observed;
                        }, fallback: _anchorFrame);
                    }
                    else if (_isCompleted)
                    {
                        currentFrame = _streamTotalFrames;
                    }

                    var posMs = _isCompleted
                        ? _durationMs
                        : PcmWaveFormat.FramesToMilliseconds(Math.Clamp(currentFrame, 0, _streamTotalFrames), _format.SampleRate);
                    return new AudioPlaybackStateSnapshot(
                        _hasStarted && !_isPaused && !_isCompleted,
                        _isPaused,
                        _isCompleted,
                        posMs,
                        _durationMs);
                }

                if (_staticByteLength <= 0)
                {
                    return new AudioPlaybackStateSnapshot(false, false, false, 0, _durationMs);
                }

                long bytePos = _anchorByte;
                if (_hasStarted && !_isPaused && !_isCompleted && _source != 0)
                {
                    bytePos = OpenAlContextManager.Execute(() =>
                    {
                        var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                        if (state == ALSourceState.Stopped)
                        {
                            _isCompleted = true;
                            _hasStarted = false;
                            _isPaused = false;
                            _anchorByte = _staticByteLength;
                            return _staticByteLength;
                        }

                        var liveOffset = AL.GetSource(_source, ALGetSourcei.ByteOffset);
                        if (liveOffset >= 0)
                        {
                            var clamped = Math.Clamp(liveOffset, 0, _staticByteLength);
                            _anchorByte = clamped;
                            return clamped;
                        }

                        return _anchorByte;
                    }, fallback: _anchorByte);
                }
                else if (_isCompleted)
                {
                    bytePos = _staticByteLength;
                }

                var staticPosMs = _isCompleted
                    ? _durationMs
                    : _format.BytesToMilliseconds(Math.Clamp(bytePos, 0, _staticByteLength));
                return new AudioPlaybackStateSnapshot(
                    _hasStarted && !_isPaused && !_isCompleted,
                    _isPaused,
                    _isCompleted,
                    staticPosMs,
                    _durationMs);
            }
        }

        public void Play(long positionMs = 0)
        {
            Thread? priorFeeder = null;
            IAudioPcmStream? streamToPlay = null;
            int streamChannels = 0;
            PcmWaveFormat streamFormat = default;
            int serial = 0;
            int mediaGen = 0;
            long startFrame = 0;
            bool isStreaming = false;

            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                if (_pcmStream != null && _streamTotalFrames > 0)
                {
                    isStreaming = true;
                    priorFeeder = CancelFeederLocked();
                    streamToPlay = _pcmStream;
                    streamChannels = _streamSourceChannels;
                    streamFormat = _format;
                    serial = _feederSerial;
                    mediaGen = _mediaGeneration;
                    startFrame = PcmWaveFormat.MillisecondsToFrameIndex(positionMs, streamFormat.SampleRate, _streamTotalFrames);
                }
                else
                {
                    if (_buffer == 0 || _staticByteLength <= 0)
                    {
                        return;
                    }

                    var alignedByte = (int)Math.Min(
                        _format.MillisecondsToAlignedByteOffset(positionMs, _staticByteLength),
                        int.MaxValue);

                    if (alignedByte >= _staticByteLength)
                    {
                        OpenAlContextManager.Execute(() => AL.SourceStop(_source));
                        _anchorByte = _staticByteLength;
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
                    return;
                }
            }

            if (!isStreaming || streamToPlay == null)
            {
                return;
            }

            JoinThread(priorFeeder);

            lock (_lock)
            {
                if (_disposed || _source == 0 || mediaGen != _mediaGeneration || serial != _feederSerial || !ReferenceEquals(_pcmStream, streamToPlay))
                {
                    return;
                }

                if (startFrame >= _streamTotalFrames)
                {
                    OpenAlContextManager.Execute(() =>
                    {
                        AL.SourceStop(_source);
                        UnqueueStreamingBuffersLocked();
                    });
                    _anchorFrame = _streamTotalFrames;
                    _completedFrames = _streamTotalFrames;
                    _eofReached = true;
                    _hasStarted = false;
                    _isPaused = false;
                    _isCompleted = true;
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    AL.SourceStop(_source);
                    UnqueueStreamingBuffersLocked();
                    AL.Source(_source, ALSourcei.Buffer, 0);
                    _ = AL.GetError();
                });

                _anchorFrame = startFrame;
                _completedFrames = startFrame;
                _eofReached = false;
                _hasPendingSeek = false;
                _hasStarted = true;
                _isPaused = false;
                _isCompleted = false;
            }

            var chunkBytes = streamFormat.ComputeChunkBytes(StreamingChunkMs);
            var chunkFrames = Math.Max(1, chunkBytes / streamFormat.BlockAlign);
            var byteBuffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
            var readScratch = ArrayPool<short>.Shared.Rent(checked(chunkFrames * Math.Max(1, streamChannels)));
            var downmixScratch = streamChannels > 2
                ? ArrayPool<short>.Shared.Rent(checked(chunkFrames * 2))
                : Array.Empty<short>();

            try
            {
                if ((startFrame > 0 || streamToPlay.PositionFrames != startFrame)
                    && !SeekStreamLocked(streamToPlay, mediaGen, startFrame))
                {
                    lock (_lock)
                    {
                        if (mediaGen == _mediaGeneration && serial == _feederSerial)
                        {
                            _hasStarted = false;
                            _isCompleted = true;
                        }
                    }

                    return;
                }

                bool eof = false;
                var queuedAny = PrimeStreamingBuffers(
                    streamToPlay,
                    mediaGen,
                    serial,
                    streamFormat,
                    streamChannels,
                    chunkFrames,
                    ref readScratch,
                    ref downmixScratch,
                    byteBuffer,
                    out eof);

                lock (_lock)
                {
                    if (_disposed || _source == 0 || mediaGen != _mediaGeneration || serial != _feederSerial)
                    {
                        return;
                    }

                    _eofReached = eof;
                    if (!queuedAny)
                    {
                        _hasStarted = false;
                        _isCompleted = true;
                        return;
                    }

                    OpenAlContextManager.Execute(() =>
                    {
                        AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                        AL.SourcePlay(_source);
                    });

                    var feeder = new Thread(() => StreamingFeederLoop(streamToPlay, mediaGen, serial, streamFormat, streamChannels, chunkBytes, chunkFrames))
                    {
                        IsBackground = true,
                        Name = "OpenAL PCM Streamer"
                    };
                    _feederThread = feeder;
                    try
                    {
                        feeder.Start();
                    }
                    catch
                    {
                        _feederThread = null;
                        _hasStarted = false;
                        throw;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(byteBuffer);
                ArrayPool<short>.Shared.Return(readScratch);
                if (downmixScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(downmixScratch);
                }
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

                if (_pcmStream != null && _streamTotalFrames > 0)
                {
                    OpenAlContextManager.Execute(() =>
                    {
                        RefreshStreamingStateLocked();
                        if (!_hasStarted || _isCompleted)
                        {
                            return;
                        }

                        var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                        var sampleOffset = state is ALSourceState.Playing or ALSourceState.Paused
                            ? Math.Max(0, AL.GetSource(_source, ALGetSourcei.SampleOffset))
                            : 0;
                        if (_queuedStreamBuffers.Count > 0)
                        {
                            _anchorFrame = Math.Clamp(_completedFrames + sampleOffset, 0, _streamTotalFrames);
                        }

                        AL.SourcePause(_source);
                    });

                    if (!_isCompleted)
                    {
                        _isPaused = true;
                        Monitor.PulseAll(_lock);
                    }

                    return;
                }

                RefreshStaticStateLocked();
                if (!_hasStarted || _isCompleted)
                {
                    return;
                }

                OpenAlContextManager.Execute(() =>
                {
                    var offset = AL.GetSource(_source, ALGetSourcei.ByteOffset);
                    if (offset >= 0)
                    {
                        _anchorByte = Math.Clamp(offset, 0, _staticByteLength);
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
                if (_disposed || _source == 0 || !_isPaused)
                {
                    return;
                }

                if (_pcmStream != null && _streamTotalFrames > 0)
                {
                    _isPaused = false;
                    _hasStarted = true;
                    _isCompleted = false;
                    if (!_hasPendingSeek)
                    {
                        OpenAlContextManager.Execute(() =>
                        {
                            if (_queuedStreamBuffers.Count > 0)
                            {
                                AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                                AL.SourcePlay(_source);
                            }
                        });
                    }

                    Monitor.PulseAll(_lock);
                    return;
                }

                if (_buffer == 0)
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
            Thread? priorFeeder;
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                priorFeeder = CancelFeederLocked();
                OpenAlContextManager.Execute(() =>
                {
                    AL.SourceStop(_source);
                    if (_pcmStream != null)
                    {
                        UnqueueStreamingBuffersLocked();
                    }
                    else
                    {
                        AL.SourceRewind(_source);
                    }
                });

                _anchorByte = 0;
                _anchorFrame = 0;
                _completedFrames = 0;
                _eofReached = false;
                _hasPendingSeek = false;
                _hasStarted = false;
                _isPaused = false;
                _isCompleted = false;
            }

            JoinThread(priorFeeder);
        }

        public void Seek(long positionMs)
        {
            lock (_lock)
            {
                if (_disposed || _source == 0)
                {
                    return;
                }

                if (_pcmStream != null && _streamTotalFrames > 0)
                {
                    if (!_pcmStream.CanSeek)
                    {
                        return;
                    }

                    var targetFrame = PcmWaveFormat.MillisecondsToFrameIndex(positionMs, _format.SampleRate, _streamTotalFrames);
                    var shouldStayActive = (_hasStarted && !_isCompleted) || _isPaused;
                    if (!shouldStayActive)
                    {
                        _anchorFrame = targetFrame;
                        _completedFrames = targetFrame;
                        _isCompleted = false;
                        return;
                    }

                    OpenAlContextManager.Execute(() =>
                    {
                        AL.SourceStop(_source);
                        UnqueueStreamingBuffersLocked();
                    });

                    _anchorFrame = targetFrame;
                    _completedFrames = targetFrame;
                    _eofReached = false;
                    _isCompleted = false;
                    _pendingSeekFrame = targetFrame;
                    _hasPendingSeek = true;
                    Monitor.PulseAll(_lock);
                    return;
                }

                if (_staticByteLength <= 0)
                {
                    return;
                }

                RefreshStaticStateLocked();
                var shouldPlay = (_hasStarted && !_isCompleted) || _isPaused;
                if (shouldPlay)
                {
                    Play(positionMs);
                    return;
                }

                _anchorByte = _format.MillisecondsToAlignedByteOffset(positionMs, _staticByteLength);
                _isCompleted = false;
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
            Thread? feederToJoin;
            IAudioPcmStream? streamToDispose;
            int source;
            int buffer;
            List<int> trackedBufferIds;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                feederToJoin = CancelFeederLocked();
                streamToDispose = DetachStreamLocked();
                _mediaGeneration++;
                ClearMetadataLocked();
                source = _source;
                buffer = _buffer;
                _source = 0;
                _buffer = 0;

                trackedBufferIds = new List<int>(_queuedStreamBuffers.Count + _streamFreeBuffers.Count + (buffer != 0 ? 1 : 0));
                if (buffer != 0)
                {
                    trackedBufferIds.Add(buffer);
                }

                while (_queuedStreamBuffers.Count > 0)
                {
                    var id = _queuedStreamBuffers.Dequeue().BufferId;
                    if (id != 0)
                    {
                        trackedBufferIds.Add(id);
                    }
                }

                while (_streamFreeBuffers.Count > 0)
                {
                    var id = _streamFreeBuffers.Pop();
                    if (id != 0)
                    {
                        trackedBufferIds.Add(id);
                    }
                }
            }

            JoinThread(feederToJoin);

            OpenAlContextManager.Execute(() =>
            {
                var idsToDelete = new HashSet<int>(trackedBufferIds);
                if (source != 0)
                {
                    try { AL.SourceStop(source); } catch (Exception) { /* best-effort source stop */ }
                    try { UnqueueAndCollectBuffers(source, idsToDelete); } catch (Exception) { /* best-effort unqueue */ }
                    try { AL.Source(source, ALSourcei.Buffer, 0); } catch (Exception) { /* best-effort buffer detach */ }
                    try { AL.DeleteSource(source); } catch (Exception) { /* best-effort source delete */ }
                }

                foreach (var id in idsToDelete)
                {
                    try { AL.DeleteBuffer(id); } catch (Exception) { /* best-effort buffer delete */ }
                }

                try { _ = AL.GetError(); } catch (Exception) { /* clear AL error state */ }
            });

            DisposeStreamSafely(streamToDispose);
            _lease.Dispose();
        }

        private Thread? CancelFeederLocked()
        {
            _feederSerial++;
            var feeder = _feederThread;
            _feederThread = null;
            Monitor.PulseAll(_lock);
            return feeder;
        }

        private IAudioPcmStream? DetachStreamLocked()
        {
            var stream = _pcmStream;
            _pcmStream = null;
            _streamSourceChannels = 0;
            _streamTotalFrames = 0;
            return stream;
        }

        private void ClearMetadataLocked()
        {
            _format = default;
            _staticByteLength = 0;
            _durationMs = 0;
            _anchorByte = 0;
            _anchorFrame = 0;
            _completedFrames = 0;
            _eofReached = false;
            _hasPendingSeek = false;
            _hasStarted = false;
            _isPaused = false;
            _isCompleted = false;
        }

        private void StreamingFeederLoop(
            IAudioPcmStream stream,
            int mediaGen,
            int serial,
            PcmWaveFormat format,
            int sourceChannels,
            int chunkBytes,
            int chunkFrames)
        {
            var byteBuffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
            var readScratch = ArrayPool<short>.Shared.Rent(checked(chunkFrames * Math.Max(1, sourceChannels)));
            var downmixScratch = sourceChannels > 2
                ? ArrayPool<short>.Shared.Rent(checked(chunkFrames * 2))
                : Array.Empty<short>();

            try
            {
                while (true)
                {
                    bool applySeek;
                    long seekFrame;
                    bool needMoreBuffers;

                    lock (_lock)
                    {
                        while (!_disposed && mediaGen == _mediaGeneration && serial == _feederSerial && (_isPaused || _isCompleted))
                        {
                            Monitor.Wait(_lock);
                        }

                        if (_disposed || mediaGen != _mediaGeneration || serial != _feederSerial || !ReferenceEquals(_pcmStream, stream))
                        {
                            return;
                        }

                        if (_hasPendingSeek)
                        {
                            applySeek = true;
                            seekFrame = _pendingSeekFrame;
                            _hasPendingSeek = false;
                            needMoreBuffers = true;
                        }
                        else
                        {
                            applySeek = false;
                            seekFrame = 0;
                            needMoreBuffers = !_eofReached;
                        }
                    }

                    if (applySeek)
                    {
                        if (!SeekStreamLocked(stream, mediaGen, seekFrame))
                        {
                            lock (_lock)
                            {
                                if (mediaGen == _mediaGeneration && serial == _feederSerial)
                                {
                                    _hasStarted = false;
                                    _isCompleted = true;
                                }
                            }

                            return;
                        }

                        bool eofAfterSeek;
                        var queuedAfterSeek = PrimeStreamingBuffers(
                            stream,
                            mediaGen,
                            serial,
                            format,
                            sourceChannels,
                            chunkFrames,
                            ref readScratch,
                            ref downmixScratch,
                            byteBuffer,
                            out eofAfterSeek);

                        lock (_lock)
                        {
                            if (_disposed || mediaGen != _mediaGeneration || serial != _feederSerial)
                            {
                                return;
                            }

                            if (_hasPendingSeek)
                            {
                                continue;
                            }

                            _eofReached = eofAfterSeek;
                            if (!queuedAfterSeek)
                            {
                                _hasStarted = false;
                                _isCompleted = true;
                            }
                            else if (!_isPaused)
                            {
                                OpenAlContextManager.Execute(() =>
                                {
                                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                                    AL.SourcePlay(_source);
                                });
                            }
                        }

                        continue;
                    }

                    if (needMoreBuffers)
                    {
                        int availableSlots;
                        lock (_lock)
                        {
                            if (_disposed || mediaGen != _mediaGeneration || serial != _feederSerial || _isPaused)
                            {
                                continue;
                            }

                            OpenAlContextManager.Execute(ReapStreamingBuffersLocked);
                            availableSlots = StreamingBufferCount - _queuedStreamBuffers.Count;
                        }

                        while (availableSlots > 0)
                        {
                            var bytesRead = ReadStreamChunk(
                                stream,
                                mediaGen,
                                sourceChannels,
                                format.Channels,
                                chunkFrames,
                                ref readScratch,
                                ref downmixScratch,
                                byteBuffer.AsSpan(0, chunkBytes),
                                out var framesRead);

                            if (bytesRead <= 0 || framesRead <= 0)
                            {
                                lock (_lock)
                                {
                                    if (mediaGen == _mediaGeneration && serial == _feederSerial && !_hasPendingSeek)
                                    {
                                        _eofReached = true;
                                    }
                                }

                                break;
                            }

                            bool queuedOk;
                            bool shouldAbort;
                            lock (_lock)
                            {
                                if (_disposed || _source == 0 || mediaGen != _mediaGeneration || serial != _feederSerial)
                                {
                                    return;
                                }

                                if (_hasPendingSeek || _isPaused)
                                {
                                    shouldAbort = true;
                                    queuedOk = false;
                                }
                                else
                                {
                                    shouldAbort = false;
                                    queuedOk = QueueStreamBufferLocked(format, byteBuffer, 0, bytesRead, framesRead);
                                }
                            }

                            if (shouldAbort || !queuedOk)
                            {
                                break;
                            }

                            availableSlots--;
                        }
                    }

                    lock (_lock)
                    {
                        if (_disposed || mediaGen != _mediaGeneration || serial != _feederSerial)
                        {
                            return;
                        }

                        if (_hasPendingSeek || _isPaused)
                        {
                            continue;
                        }

                        OpenAlContextManager.Execute(() =>
                        {
                            RefreshStreamingStateLocked();
                            if (!_isCompleted && !_isPaused && _queuedStreamBuffers.Count > 0)
                            {
                                var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
                                if (state != ALSourceState.Playing)
                                {
                                    AL.Source(_source, ALSourcef.Gain, _volume / 100f);
                                    AL.SourcePlay(_source);
                                }
                            }
                        });

                        if (_isCompleted)
                        {
                            continue;
                        }

                        Monitor.Wait(_lock, StreamingRefillWaitMs);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(byteBuffer);
                ArrayPool<short>.Shared.Return(readScratch);
                if (downmixScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(downmixScratch);
                }

                lock (_lock)
                {
                    if (ReferenceEquals(_feederThread, Thread.CurrentThread))
                    {
                        _feederThread = null;
                    }
                }
            }
        }

        private bool PrimeStreamingBuffers(
            IAudioPcmStream stream,
            int mediaGen,
            int serial,
            PcmWaveFormat format,
            int sourceChannels,
            int chunkFrames,
            ref short[] readScratch,
            ref short[] downmixScratch,
            byte[] byteBuffer,
            out bool eofReached)
        {
            eofReached = false;
            var queuedAny = false;
            for (var i = 0; i < StreamingBufferCount; i++)
            {
                var bytesRead = ReadStreamChunk(
                    stream,
                    mediaGen,
                    sourceChannels,
                    format.Channels,
                    chunkFrames,
                    ref readScratch,
                    ref downmixScratch,
                    byteBuffer.AsSpan(0, chunkFrames * format.BlockAlign),
                    out var framesRead);

                if (bytesRead <= 0 || framesRead <= 0)
                {
                    eofReached = true;
                    break;
                }

                lock (_lock)
                {
                    if (_disposed || _source == 0 || mediaGen != _mediaGeneration || serial != _feederSerial || _hasPendingSeek)
                    {
                        return queuedAny;
                    }

                    if (!QueueStreamBufferLocked(format, byteBuffer, 0, bytesRead, framesRead))
                    {
                        break;
                    }

                    queuedAny = true;
                }
            }

            return queuedAny;
        }

        private bool QueueStreamBufferLocked(PcmWaveFormat format, byte[] pcmBuffer, int offset, int byteCount, int frameCount)
        {
            var alFormat = MapFormat(format);
            if (alFormat == null || _source == 0 || pcmBuffer == null || byteCount <= 0 || offset < 0 || offset + byteCount > pcmBuffer.Length || frameCount <= 0)
            {
                return false;
            }

            return OpenAlContextManager.Execute(() =>
            {
                _ = AL.GetError();
                var bufferId = _streamFreeBuffers.Count > 0 ? _streamFreeBuffers.Pop() : AL.GenBuffer();
                if (bufferId == 0)
                {
                    return false;
                }

                AL.BufferData(bufferId, alFormat.Value, (ReadOnlySpan<byte>)pcmBuffer.AsSpan(offset, byteCount), format.SampleRate);
                if (AL.GetError() != ALError.NoError)
                {
                    _streamFreeBuffers.Push(bufferId);
                    return false;
                }

                AL.SourceQueueBuffer(_source, bufferId);
                if (AL.GetError() != ALError.NoError)
                {
                    _streamFreeBuffers.Push(bufferId);
                    return false;
                }

                _queuedStreamBuffers.Enqueue(new QueuedStreamBuffer(bufferId, frameCount));
                return true;
            }, fallback: false);
        }

        private void ReapStreamingBuffersLocked()
        {
            if (_source == 0 || _queuedStreamBuffers.Count == 0)
            {
                return;
            }

            var processed = AL.GetSource(_source, ALGetSourcei.BuffersProcessed);
            while (processed-- > 0 && _queuedStreamBuffers.Count > 0)
            {
                var bufferId = AL.SourceUnqueueBuffer(_source);
                var entry = _queuedStreamBuffers.Dequeue();
                _completedFrames += entry.FrameCount;
                if (bufferId != 0)
                {
                    _streamFreeBuffers.Push(bufferId);
                }
            }
        }

        private void UnqueueStreamingBuffersLocked()
        {
            if (_source == 0)
            {
                _queuedStreamBuffers.Clear();
                return;
            }

            var reclaimed = new HashSet<int>();
            var processed = AL.GetSource(_source, ALGetSourcei.BuffersProcessed);
            while (processed-- > 0)
            {
                var bufferId = AL.SourceUnqueueBuffer(_source);
                if (bufferId != 0 && reclaimed.Add(bufferId))
                {
                    _streamFreeBuffers.Push(bufferId);
                }
            }

            AL.Source(_source, ALSourcei.Buffer, 0);
            _ = AL.GetError();

            while (_queuedStreamBuffers.Count > 0)
            {
                var entry = _queuedStreamBuffers.Dequeue();
                if (entry.BufferId != 0 && reclaimed.Add(entry.BufferId))
                {
                    _streamFreeBuffers.Push(entry.BufferId);
                }
            }
        }

        private void DeleteStreamingBuffersLocked()
        {
            var ids = new HashSet<int>();
            if (_source != 0)
            {
                try
                {
                    var processed = AL.GetSource(_source, ALGetSourcei.BuffersProcessed);
                    while (processed-- > 0)
                    {
                        var id = AL.SourceUnqueueBuffer(_source);
                        if (id != 0)
                        {
                            ids.Add(id);
                        }
                    }
                }
                catch (Exception)
                {
                    // Best-effort unqueue before deleting remaining buffers.
                }

                try { AL.Source(_source, ALSourcei.Buffer, 0); } catch (Exception) { /* best-effort buffer detach */ }
                try { _ = AL.GetError(); } catch (Exception) { /* clear AL error state */ }
            }

            while (_queuedStreamBuffers.Count > 0)
            {
                var id = _queuedStreamBuffers.Dequeue().BufferId;
                if (id != 0)
                {
                    ids.Add(id);
                }
            }

            while (_streamFreeBuffers.Count > 0)
            {
                var id = _streamFreeBuffers.Pop();
                if (id != 0)
                {
                    ids.Add(id);
                }
            }

            foreach (var id in ids)
            {
                try { AL.DeleteBuffer(id); } catch (Exception) { /* best-effort buffer delete */ }
            }
        }

        private static void UnqueueAndCollectBuffers(int source, HashSet<int> collected)
        {
            var processed = AL.GetSource(source, ALGetSourcei.BuffersProcessed);
            while (processed-- > 0)
            {
                var id = AL.SourceUnqueueBuffer(source);
                if (id != 0)
                {
                    collected.Add(id);
                }
            }
        }

        private void RefreshStreamingStateLocked()
        {
            if (_disposed || !_hasStarted || _isPaused || _isCompleted || _source == 0)
            {
                return;
            }

            ReapStreamingBuffersLocked();
            var state = (ALSourceState)AL.GetSource(_source, ALGetSourcei.SourceState);
            if (state == ALSourceState.Stopped && _eofReached && _queuedStreamBuffers.Count == 0)
            {
                _isCompleted = true;
                _hasStarted = false;
                _isPaused = false;
                _anchorFrame = _streamTotalFrames;
            }
        }

        private void RefreshStaticStateLocked()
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
                _anchorByte = _staticByteLength;
            }
        }

        private bool SeekStreamLocked(IAudioPcmStream stream, int mediaGen, long frameIndex)
        {
            lock (_streamIoLock)
            {
                lock (_lock)
                {
                    if (_disposed || mediaGen != _mediaGeneration || !ReferenceEquals(_pcmStream, stream))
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
                    Logger.Warning($"OpenAL PCM stream seek failed at frame {frameIndex}: {ex.Message}");
                    return false;
                }
            }
        }

        private int ReadStreamChunk(
            IAudioPcmStream stream,
            int mediaGen,
            int sourceChannels,
            int outputChannels,
            int framesRequested,
            ref short[] readScratch,
            ref short[] downmixScratch,
            Span<byte> destination,
            out int framesRead)
        {
            framesRead = 0;
            lock (_streamIoLock)
            {
                lock (_lock)
                {
                    if (_disposed || mediaGen != _mediaGeneration || !ReferenceEquals(_pcmStream, stream))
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
                        out framesRead);
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"OpenAL PCM stream read failed: {ex.Message}");
                    return 0;
                }
            }
        }

        private static void JoinThread(Thread? thread)
        {
            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(TimeSpan.FromMilliseconds(500)); } catch (Exception) { /* best-effort worker join */ }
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
    /// and <c>VideoPlayerControl</c>. Reuses pooled OpenAL buffers and pooled staging arrays, downmixes
    /// &gt;2 channels to stereo, applies bounded backpressure before dropping, and reports sample-frame time.
    /// </summary>
    public sealed class OpenAlStreamingAudioPlayer : IAudioPlayer, IDisposable
    {
        private const int MaxQueuedBuffers = 256;
        private const int BackpressureTimeoutMs = 150;
        private const int BackpressurePollMs = 5;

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
        private long _droppedPackets;
        private bool _isPaused;
        private bool _disposed;

        internal ALError LastDisposeError { get; private set; } = ALError.NoError;

        internal long DroppedPackets => Interlocked.Read(ref _droppedPackets);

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

            if (_inputChannels <= 2)
            {
                var byteCount = count * sizeof(short);
                QueuePcmData(managedBuffer: null, offset: 0, rawPointer: (nint)samples, byteCount: byteCount);
                return;
            }

            var span = new ReadOnlySpan<short>(samples, count);
            var frameCount = count / _inputChannels;
            if (frameCount <= 0)
            {
                return;
            }

            var byteCapacity = frameCount * _outputChannels * sizeof(short);
            var pooledBytes = ArrayPool<byte>.Shared.Rent(byteCapacity);
            try
            {
                var written = PcmSampleConverter.DownmixS16ToStereoBytes(span, _inputChannels, pooledBytes.AsSpan(0, byteCapacity));
                QueuePcmData(pooledBytes, offset: 0, rawPointer: IntPtr.Zero, byteCount: written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooledBytes);
            }
        }

        public void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                return;
            }

            if (_inputChannels <= 2)
            {
                var byteCount = samples.Length * sizeof(short);
                var pooledBytes = ArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    var written = PcmSampleConverter.FloatSamplesToS16Bytes(samples, pooledBytes.AsSpan(0, byteCount));
                    QueuePcmData(pooledBytes, offset: 0, rawPointer: IntPtr.Zero, byteCount: written);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pooledBytes);
                }

                return;
            }

            var pooledShorts = ArrayPool<short>.Shared.Rent(samples.Length);
            var frameCount = samples.Length / _inputChannels;
            var byteCapacity = frameCount * _outputChannels * sizeof(short);
            var pooledBytesDownmix = ArrayPool<byte>.Shared.Rent(Math.Max(1, byteCapacity));
            try
            {
                for (var i = 0; i < samples.Length; i++)
                {
                    pooledShorts[i] = PcmSampleConverter.FloatToS16(samples[i]);
                }

                var written = PcmSampleConverter.DownmixS16ToStereoBytes(
                    pooledShorts.AsSpan(0, samples.Length),
                    _inputChannels,
                    pooledBytesDownmix.AsSpan(0, byteCapacity));
                QueuePcmData(pooledBytesDownmix, offset: 0, rawPointer: IntPtr.Zero, byteCount: written);
            }
            finally
            {
                ArrayPool<short>.Shared.Return(pooledShorts);
                ArrayPool<byte>.Shared.Return(pooledBytesDownmix);
            }
        }

        private unsafe void QueuePcmData(byte[]? managedBuffer, int offset, nint rawPointer, int byteCount)
        {
            var frameBytes = _outputChannels * sizeof(short);
            if (byteCount < frameBytes)
            {
                return;
            }

            if (managedBuffer != null && (offset < 0 || offset + byteCount > managedBuffer.Length))
            {
                return;
            }

            if (managedBuffer == null && rawPointer == IntPtr.Zero)
            {
                return;
            }

            var alignedLen = byteCount / frameBytes * frameBytes;
            var frameCount = alignedLen / frameBytes;
            var deadline = Environment.TickCount64 + BackpressureTimeoutMs;

            while (true)
            {
                bool shouldRetry = false;
                lock (_lock)
                {
                    if (_disposed || _source == 0)
                    {
                        return;
                    }

                    bool queued = OpenAlContextManager.Execute(() =>
                    {
                        ReapProcessedBuffersLocked();
                        if (_queuedBuffers.Count >= MaxQueuedBuffers)
                        {
                            return false;
                        }

                        _ = AL.GetError();
                        var bufferId = _freeBuffers.Count > 0 ? _freeBuffers.Pop() : AL.GenBuffer();
                        if (bufferId == 0)
                        {
                            return true;
                        }

                        ReadOnlySpan<byte> sourceSpan = managedBuffer != null
                            ? (ReadOnlySpan<byte>)managedBuffer.AsSpan(offset, alignedLen)
                            : new ReadOnlySpan<byte>((void*)rawPointer, alignedLen);
                        AL.BufferData(bufferId, _alFormat, sourceSpan, _sampleRate);
                        if (AL.GetError() != ALError.NoError)
                        {
                            _freeBuffers.Push(bufferId);
                            return true;
                        }

                        AL.SourceQueueBuffer(_source, bufferId);
                        if (AL.GetError() != ALError.NoError)
                        {
                            _freeBuffers.Push(bufferId);
                            return true;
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

                        return true;
                    }, fallback: true);

                    if (queued)
                    {
                        return;
                    }

                    if (_isPaused || Environment.TickCount64 >= deadline)
                    {
                        Interlocked.Increment(ref _droppedPackets);
                        return;
                    }

                    shouldRetry = true;
                }

                if (shouldRetry)
                {
                    Thread.Sleep(BackpressurePollMs);
                }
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
                    try { _ = AL.GetError(); } catch (Exception) { /* clear AL error state */ }
                    var buffersToDelete = new HashSet<int>();

                    if (source != 0)
                    {
                        try { AL.SourceStop(source); } catch (Exception) { /* best-effort source stop */ }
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
                        catch (Exception)
                        {
                            // Best-effort unqueue before detaching buffers.
                        }

                        try { AL.Source(source, ALSourcei.Buffer, 0); } catch (Exception) { /* best-effort buffer detach */ }
                        try { _ = AL.GetError(); } catch (Exception) { /* clear AL error state */ }
                        try { AL.DeleteSource(source); } catch (Exception) { /* best-effort source delete */ }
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
                        try { AL.DeleteBuffer(id); } catch (Exception) { /* best-effort buffer delete */ }
                    }

                    try
                    {
                        LastDisposeError = AL.GetError();
                        while (AL.GetError() != ALError.NoError) { }
                    }
                    catch (Exception)
                    {
                        // Best-effort diagnostic error drain during teardown.
                    }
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
