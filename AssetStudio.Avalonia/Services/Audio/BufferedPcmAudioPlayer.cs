#nullable enable
using System;
using System.Buffers;
using System.Threading;
using AssetStudio.Multimedia;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Platform-agnostic, seekable PCM wave preview player backed by any <see cref="IPcmStreamSink"/> factory
    /// (PulseAudio Simple, ALSA, CoreAudio AudioQueue, or fake sinks in tests).
    /// Streams ~20 ms chunks directly from <see cref="IAudioPcmStream"/> or in-memory PCM with pooled buffers,
    /// event-driven waits, and sink reuse across seeks.
    /// </summary>
    public sealed class BufferedPcmAudioPlayer : IStreamingPcmAudioPlayer
    {
        private const int ChunkTargetMs = 20;
        private const int VolumeRampMs = 3;

        private readonly record struct PlaybackRequest(
            int Serial,
            PcmWaveFormat Format,
            byte[] PcmData,
            IAudioPcmStream? PcmStream,
            int StreamSourceChannels,
            long TotalBytes,
            long StartByte);

        private readonly object _gate = new();
        private readonly object _streamIoLock = new();
        private readonly string _backendName;
        private readonly Func<PcmWaveFormat, IPcmStreamSink?> _sinkFactory;

        private PcmWaveFormat _format;
        private byte[] _pcmData = Array.Empty<byte>();
        private IAudioPcmStream? _pcmStream;
        private int _streamSourceChannels;
        private long _totalMediaBytes;
        private long _durationMs;
        private long _startByte;
        private long _writtenBytes;
        private long _pausedByte;
        private long _pendingSeekByte;
        private bool _hasPendingSeek;
        private int _seekGeneration;
        private int _appliedSeekGeneration;
        private int _pauseGeneration;
        private int _volume = 80;
        private int _playbackSerial;
        private volatile bool _isPlaying;
        private volatile bool _isPaused;
        private volatile bool _isCompleted;
        private IPcmStreamSink? _activeSink;
        private Thread? _playThread;
        private volatile bool _disposed;

        public BufferedPcmAudioPlayer(string backendName, Func<PcmWaveFormat, IPcmStreamSink?> sinkFactory)
        {
            _backendName = string.IsNullOrWhiteSpace(backendName) ? "Native PCM" : backendName;
            _sinkFactory = sinkFactory ?? throw new ArgumentNullException(nameof(sinkFactory));
        }

        public string BackendName => _backendName;

        public long DurationMs
        {
            get { lock (_gate) { return _durationMs; } }
        }

        public bool IsPlaying => _isPlaying && !_isPaused && !_isCompleted;

        public bool IsPaused => _isPaused;

        public bool IsCompleted => _isCompleted;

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

            IPcmStreamSink? previousSink;
            Thread? previousThread;
            IAudioPcmStream? previousStream;
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                previousSink = CancelPlaybackLocked(out previousThread);
                previousStream = DetachStreamLocked();
                _pcmData = Array.Empty<byte>();
                _format = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _isCompleted = false;
            }

            FlushQuietly(previousSink);
            JoinPlaybackThread(previousThread);
            DisposeStreamSafely(previousStream);

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _format = waveData.Format;
                _pcmData = waveData.PcmBytes;
                _totalMediaBytes = waveData.Format.AlignByteCount(waveData.PcmBytes.Length);
                _durationMs = waveData.DurationMs;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _hasPendingSeek = false;
                _isPlaying = false;
                _isPaused = false;
                _isCompleted = false;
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

            IPcmStreamSink? previousSink;
            Thread? previousThread;
            IAudioPcmStream? previousStream = null;
            bool sameInstance;
            lock (_gate)
            {
                if (_disposed)
                {
                    DisposeStreamQuietly(pcmStream);
                    return false;
                }

                sameInstance = ReferenceEquals(_pcmStream, pcmStream);
                previousSink = CancelPlaybackLocked(out previousThread);
                if (!sameInstance)
                {
                    previousStream = DetachStreamLocked();
                }

                _pcmData = Array.Empty<byte>();
                _format = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _isCompleted = false;
            }

            FlushQuietly(previousSink);
            JoinPlaybackThread(previousThread);
            if (!sameInstance)
            {
                DisposeStreamSafely(previousStream);
            }

            var outputChannels = pcmStream.Channels == 1 ? 1 : 2;
            var format = new PcmWaveFormat(pcmStream.SampleRate, outputChannels, 16);
            var totalBytes = pcmStream.TotalFrames * format.BlockAlign;
            if (!format.IsValid || totalBytes <= 0)
            {
                DisposeStreamSafely(pcmStream);
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    DisposeStreamSafely(pcmStream);
                    return false;
                }

                _format = format;
                _pcmData = Array.Empty<byte>();
                _pcmStream = pcmStream;
                _streamSourceChannels = pcmStream.Channels;
                _totalMediaBytes = totalBytes;
                _durationMs = PcmWaveFormat.FramesToMilliseconds(pcmStream.TotalFrames, pcmStream.SampleRate);
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _hasPendingSeek = false;
                _isPlaying = false;
                _isPaused = false;
                _isCompleted = false;
                return true;
            }
        }

        public void ReleaseMedia()
        {
            IPcmStreamSink? sinkToFlush;
            Thread? playThread;
            IAudioPcmStream? streamToDispose;
            lock (_gate)
            {
                sinkToFlush = CancelPlaybackLocked(out playThread);
                streamToDispose = DetachStreamLocked();
                _pcmData = Array.Empty<byte>();
                _format = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _hasPendingSeek = false;
                _isCompleted = false;
            }

            FlushQuietly(sinkToFlush);
            JoinPlaybackThread(playThread);
            DisposeStreamSafely(streamToDispose);
        }

        AudioPlaybackStateSnapshot IStreamingPcmAudioPlayer.GetStateSnapshot() => GetStateSnapshot();

        internal AudioPlaybackStateSnapshot GetStateSnapshot()
        {
            lock (_gate)
            {
                if (_disposed || _format.ByteRate <= 0 || _totalMediaBytes <= 0)
                {
                    return new AudioPlaybackStateSnapshot(false, false, false, 0, _disposed ? 0 : _durationMs);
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
                    var effectiveByte = isPaused ? _pausedByte : ComputeEffectiveBytePositionLocked();
                    positionMs = _format.BytesToMilliseconds(Math.Clamp(effectiveByte, 0, _totalMediaBytes));
                }

                return new AudioPlaybackStateSnapshot(isPlaying, isPaused, isCompleted, positionMs, _durationMs);
            }
        }

        public void Play(long positionMs = 0)
        {
            IPcmStreamSink? previousSink;
            int reservedSerial;

            lock (_gate)
            {
                if (_disposed || _totalMediaBytes <= 0 || !_format.IsValid)
                {
                    return;
                }

                previousSink = CancelPlaybackLocked(out _);
                reservedSerial = _playbackSerial;
            }

            FlushQuietly(previousSink);

            lock (_gate)
            {
                if (_disposed || reservedSerial != _playbackSerial || _totalMediaBytes <= 0 || !_format.IsValid)
                {
                    return;
                }

                var alignedStart = _format.MillisecondsToAlignedByteOffset(positionMs, _totalMediaBytes);
                _startByte = alignedStart;
                _writtenBytes = alignedStart;
                _pausedByte = alignedStart;
                _hasPendingSeek = false;
                _seekGeneration++;
                Volatile.Write(ref _appliedSeekGeneration, _seekGeneration);
                _isPaused = false;

                if (alignedStart >= _totalMediaBytes)
                {
                    _isPlaying = false;
                    _isCompleted = true;
                }
                else
                {
                    _isCompleted = false;
                    _isPlaying = true;
                    var request = new PlaybackRequest(
                        reservedSerial,
                        _format,
                        _pcmData,
                        _pcmStream,
                        _streamSourceChannels,
                        _totalMediaBytes,
                        alignedStart);
                    var threadToStart = new Thread(() => PlaybackLoop(request))
                    {
                        IsBackground = true,
                        Name = $"PCM Preview ({_backendName})"
                    };
                    _playThread = threadToStart;
                    try
                    {
                        threadToStart.Start();
                    }
                    catch
                    {
                        _playThread = null;
                        _isPlaying = false;
                        throw;
                    }
                }
            }
        }

        public void Pause()
        {
            IPcmStreamSink? sinkToPause;
            lock (_gate)
            {
                if (_disposed || !_isPlaying || _isPaused || _isCompleted)
                {
                    return;
                }

                _pausedByte = _format.AlignByteOffset(ComputeEffectiveBytePositionLocked(), _totalMediaBytes);
                _isPaused = true;
                _pauseGeneration++;
                sinkToPause = _activeSink;
                Monitor.PulseAll(_gate);
            }

            if (sinkToPause != null)
            {
                try { sinkToPause.Pause(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warning($"PCM audio sink pause failed: {ex.Message}");
                }
            }
        }

        public void Resume()
        {
            IPcmStreamSink? sinkToResume;
            lock (_gate)
            {
                if (_disposed || !_isPaused)
                {
                    return;
                }

                _isPaused = false;
                sinkToResume = _activeSink;
                Monitor.PulseAll(_gate);
            }

            if (sinkToResume != null)
            {
                try { sinkToResume.Resume(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warning($"PCM audio sink resume failed: {ex.Message}");
                }
            }
        }

        public void Stop()
        {
            IPcmStreamSink? sinkToFlush;
            lock (_gate)
            {
                sinkToFlush = CancelPlaybackLocked(out _);
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _hasPendingSeek = false;
                _isCompleted = false;
            }

            FlushQuietly(sinkToFlush);
        }

        public void Seek(long positionMs)
        {
            IPcmStreamSink? sinkToFlush = null;
            int targetSeekGen = 0;

            lock (_gate)
            {
                if (_disposed || _totalMediaBytes <= 0 || !_format.IsValid)
                {
                    return;
                }

                var aligned = _format.MillisecondsToAlignedByteOffset(positionMs, _totalMediaBytes);
                if ((!_isPlaying && !_isPaused) || _playThread == null)
                {
                    _startByte = aligned;
                    _writtenBytes = aligned;
                    _pausedByte = aligned;
                    _hasPendingSeek = false;
                    _isCompleted = false;
                    return;
                }

                if (_pcmStream != null && !_pcmStream.CanSeek)
                {
                    return;
                }

                _startByte = aligned;
                _writtenBytes = aligned;
                _pausedByte = aligned;
                _pendingSeekByte = aligned;
                _hasPendingSeek = true;
                targetSeekGen = ++_seekGeneration;
                _isCompleted = false;
                sinkToFlush = _activeSink;
                Monitor.PulseAll(_gate);
            }

            if (sinkToFlush != null && Volatile.Read(ref _appliedSeekGeneration) < targetSeekGen)
            {
                FlushQuietly(sinkToFlush);
            }
        }

        public long GetPositionMs()
        {
            return GetStateSnapshot().PositionMs;
        }

        public void SetVolume(int volume)
        {
            var clamped = Math.Clamp(volume, 0, 100);
            IPcmStreamSink? sink;
            lock (_gate)
            {
                _volume = clamped;
                sink = _activeSink;
            }

            if (sink != null && sink.SupportsNativeVolume)
            {
                try { sink.SetVolume(clamped / 100f); }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warning($"PCM audio sink set volume failed: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            IPcmStreamSink? sinkToFlush;
            Thread? playThread;
            IAudioPcmStream? streamToDispose;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                sinkToFlush = CancelPlaybackLocked(out playThread);
                streamToDispose = DetachStreamLocked();
                _pcmData = Array.Empty<byte>();
                _format = default;
                _totalMediaBytes = 0;
                _durationMs = 0;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _hasPendingSeek = false;
            }

            FlushQuietly(sinkToFlush);
            JoinPlaybackThread(playThread);
            DisposeStreamSafely(streamToDispose);
        }

        private IPcmStreamSink? CancelPlaybackLocked(out Thread? thread)
        {
            _playbackSerial++;
            var sink = _activeSink;
            _activeSink = null;
            thread = _playThread;
            _playThread = null;
            _isPlaying = false;
            _isPaused = false;
            _hasPendingSeek = false;
            Monitor.PulseAll(_gate);
            return sink;
        }

        private IAudioPcmStream? DetachStreamLocked()
        {
            var stream = _pcmStream;
            _pcmStream = null;
            _streamSourceChannels = 0;
            return stream;
        }

        private long ComputeEffectiveBytePositionLocked()
        {
            var start = Math.Clamp(_startByte, 0, _totalMediaBytes);
            var written = Math.Clamp(Volatile.Read(ref _writtenBytes), start, _totalMediaBytes);
            var sink = _activeSink;
            if (!_isPlaying || sink == null || _format.ByteRate <= 0)
            {
                return written;
            }

            long latencyMs = 0;
            try
            {
                latencyMs = Math.Max(0, sink.GetLatencyMs());
            }
            catch (Exception)
            {
                latencyMs = 0;
            }

            var latencyBytes = latencyMs * _format.ByteRate / 1000L;
            return Math.Clamp(written - latencyBytes, start, written);
        }

        private void UpdateWrittenBytesIfCurrent(int serial, int seekGen, int pauseGen, long newWrittenBytes)
        {
            lock (_gate)
            {
                if (!_disposed && serial == _playbackSerial && seekGen == _seekGeneration && pauseGen == _pauseGeneration && !_hasPendingSeek && !_isPaused)
                {
                    Volatile.Write(ref _writtenBytes, newWrittenBytes);
                }
            }
        }

        private bool IsGenerationCurrent(int serial)
        {
            lock (_gate)
            {
                return !_disposed && serial == _playbackSerial;
            }
        }

        private void PlaybackLoop(PlaybackRequest request)
        {
            IPcmStreamSink? sink = null;
            byte[]? rentedChunkBuffer = null;
            byte[]? rentedGainBuffer = null;
            short[]? readScratch = null;
            short[]? downmixScratch = null;

            try
            {
                if (!IsGenerationCurrent(request.Serial))
                {
                    return;
                }

                sink = _sinkFactory(request.Format);
                if (sink == null)
                {
                    lock (_gate)
                    {
                        if (request.Serial == _playbackSerial)
                        {
                            _isPlaying = false;
                            _isPaused = false;
                            _isCompleted = true;
                        }
                    }

                    return;
                }

                int currentVolume;
                int localSeekGen;
                int localPauseGen;
                long offset;
                bool hasSeekAtStart;
                long seekByteAtStart;
                lock (_gate)
                {
                    if (_disposed || request.Serial != _playbackSerial)
                    {
                        return;
                    }

                    _activeSink = sink;
                    currentVolume = _volume;
                    localSeekGen = _seekGeneration;
                    localPauseGen = _pauseGeneration;
                    Volatile.Write(ref _appliedSeekGeneration, localSeekGen);
                    hasSeekAtStart = _hasPendingSeek;
                    seekByteAtStart = _pendingSeekByte;
                    _hasPendingSeek = false;
                    offset = hasSeekAtStart ? seekByteAtStart : request.StartByte;
                }

                if (sink.SupportsNativeVolume)
                {
                    try { sink.SetVolume(currentVolume / 100f); }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception ex)
                    {
                        Logger.Warning($"PCM audio sink initial volume update failed: {ex.Message}");
                    }
                }

                var blockAlign = Math.Max(1, request.Format.BlockAlign);
                var chunkSize = request.Format.ComputeChunkBytes(ChunkTargetMs);
                var chunkFramesMax = Math.Max(1, chunkSize / blockAlign);

                if (request.PcmStream != null)
                {
                    rentedChunkBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                    readScratch = ArrayPool<short>.Shared.Rent(checked(chunkFramesMax * Math.Max(1, request.StreamSourceChannels)));
                    downmixScratch = request.StreamSourceChannels > 2
                        ? ArrayPool<short>.Shared.Rent(checked(chunkFramesMax * 2))
                        : Array.Empty<short>();

                    if ((offset > 0 || request.PcmStream.PositionFrames != offset / blockAlign)
                        && !TrySeekStream(request.PcmStream, request.Serial, offset / blockAlign))
                    {
                        return;
                    }
                }

                if (!sink.SupportsNativeVolume)
                {
                    rentedGainBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                }

                var totalLength = request.Format.AlignByteOffset(request.TotalBytes, request.TotalBytes);
                var lastAppliedNativeVolume = currentVolume;
                var currentGain = currentVolume / 100f;
                var rampTargetGain = currentGain;
                var rampRemainingFrames = 0;
                var rampTotalFrames = Math.Max(1, request.Format.SampleRate * VolumeRampMs / 1000);
                var streamNeedsSeek = false;
                var hasWrittenAudio = false;

                while (true)
                {
                    bool waitPaused;
                    bool applySeek;
                    long seekTarget;
                    int vol;

                    lock (_gate)
                    {
                        if (_disposed || request.Serial != _playbackSerial)
                        {
                            break;
                        }

                        if (_isPaused)
                        {
                            if (!sink.SupportsNativePause && !_hasPendingSeek)
                            {
                                var rewoundByte = request.Format.AlignByteOffset(
                                    Math.Clamp(_pausedByte, _startByte, totalLength),
                                    totalLength);
                                Volatile.Write(ref _writtenBytes, rewoundByte);
                                offset = rewoundByte;
                                streamNeedsSeek = request.PcmStream != null;
                                localPauseGen = _pauseGeneration;
                            }

                            while (_isPaused && !_disposed && request.Serial == _playbackSerial)
                            {
                                Monitor.Wait(_gate);
                            }

                            if (_disposed || request.Serial != _playbackSerial)
                            {
                                break;
                            }
                        }

                        if (_hasPendingSeek || localSeekGen != _seekGeneration)
                        {
                            applySeek = true;
                            seekTarget = _pendingSeekByte;
                            localSeekGen = _seekGeneration;
                            localPauseGen = _pauseGeneration;
                            _hasPendingSeek = false;
                            Volatile.Write(ref _appliedSeekGeneration, localSeekGen);
                        }
                        else
                        {
                            applySeek = false;
                            seekTarget = offset;
                            if (localPauseGen != _pauseGeneration)
                            {
                                localPauseGen = _pauseGeneration;
                                if (!sink.SupportsNativePause)
                                {
                                    var rewoundByte = request.Format.AlignByteOffset(
                                        Math.Clamp(_pausedByte, _startByte, totalLength),
                                        totalLength);
                                    Volatile.Write(ref _writtenBytes, rewoundByte);
                                    offset = rewoundByte;
                                    streamNeedsSeek = request.PcmStream != null;
                                }
                            }
                        }

                        waitPaused = _isPaused;
                        vol = _volume;
                    }

                    if (waitPaused)
                    {
                        continue;
                    }

                    if (applySeek)
                    {
                        FlushQuietly(sink);
                        offset = request.Format.AlignByteOffset(Math.Clamp(seekTarget, 0, totalLength), totalLength);
                        streamNeedsSeek = request.PcmStream != null;
                    }

                    if (offset >= totalLength)
                    {
                        try { sink.Drain(); }
                        catch (ObjectDisposedException) { break; }
                        catch (Exception ex)
                        {
                            Logger.Warning($"PCM audio sink drain failed: {ex.Message}");
                        }

                        var completed = false;
                        lock (_gate)
                        {
                            if (_disposed || request.Serial != _playbackSerial)
                            {
                                break;
                            }

                            if (_hasPendingSeek || localSeekGen != _seekGeneration || _isPaused)
                            {
                                continue;
                            }

                            Volatile.Write(ref _writtenBytes, request.TotalBytes);
                            _isCompleted = true;
                            completed = true;
                        }

                        if (completed)
                        {
                            break;
                        }
                    }

                    if (request.PcmStream != null && streamNeedsSeek)
                    {
                        if (!TrySeekStream(request.PcmStream, request.Serial, offset / blockAlign))
                        {
                            break;
                        }

                        streamNeedsSeek = false;
                    }

                    var remaining = totalLength - offset;
                    var count = request.Format.AlignByteCount((int)Math.Min(chunkSize, remaining));
                    if (count <= 0)
                    {
                        offset = totalLength;
                        continue;
                    }

                    ReadOnlySpan<byte> sourceSpan;
                    if (request.PcmStream != null)
                    {
                        var bytesRead = ReadStreamChunk(
                            request.PcmStream,
                            request.Serial,
                            request.StreamSourceChannels,
                            request.Format.Channels,
                            count / blockAlign,
                            ref readScratch!,
                            ref downmixScratch!,
                            rentedChunkBuffer!.AsSpan(0, count));

                        if (bytesRead <= 0)
                        {
                            if (!IsGenerationCurrent(request.Serial))
                            {
                                break;
                            }

                            bool pendingSeek;
                            lock (_gate)
                            {
                                pendingSeek = _hasPendingSeek || localSeekGen != _seekGeneration || _isPaused;
                            }

                            if (pendingSeek)
                            {
                                continue;
                            }

                            offset = totalLength;
                            continue;
                        }

                        sourceSpan = rentedChunkBuffer!.AsSpan(0, bytesRead);
                        count = bytesRead;
                    }
                    else
                    {
                        sourceSpan = request.PcmData.AsSpan((int)offset, count);
                    }

                    bool wrote;
                    if (sink.SupportsNativeVolume)
                    {
                        if (vol != lastAppliedNativeVolume)
                        {
                            lastAppliedNativeVolume = vol;
                            try { sink.SetVolume(vol / 100f); }
                            catch (ObjectDisposedException) { break; }
                            catch (Exception ex)
                            {
                                Logger.Warning($"PCM audio sink volume update failed: {ex.Message}");
                            }
                        }

                        try { wrote = sink.Write(sourceSpan); }
                        catch (ObjectDisposedException) { break; }
                    }
                    else
                    {
                        var destSpan = rentedGainBuffer!.AsSpan(0, count);
                        var targetGain = vol / 100f;
                        if (!hasWrittenAudio)
                        {
                            currentGain = targetGain;
                            rampTargetGain = targetGain;
                            rampRemainingFrames = 0;
                            hasWrittenAudio = true;
                        }

                        ApplyVolumeWithSmoothRamp(
                            sourceSpan,
                            destSpan,
                            request.Format,
                            targetGain,
                            rampTotalFrames,
                            ref currentGain,
                            ref rampTargetGain,
                            ref rampRemainingFrames);
                        try { wrote = sink.Write(destSpan); }
                        catch (ObjectDisposedException) { break; }
                    }

                    if (!wrote)
                    {
                        bool retryForSeekOrPause;
                        lock (_gate)
                        {
                            retryForSeekOrPause = !_disposed
                                && request.Serial == _playbackSerial
                                && (_hasPendingSeek || localSeekGen != _seekGeneration || _isPaused);
                        }

                        if (retryForSeekOrPause)
                        {
                            continue;
                        }

                        break;
                    }

                    offset += count;
                    UpdateWrittenBytesIfCurrent(request.Serial, localSeekGen, localPauseGen, offset);
                }
            }
            finally
            {
                if (rentedChunkBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedChunkBuffer);
                }

                if (rentedGainBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedGainBuffer);
                }

                if (readScratch != null && readScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(readScratch);
                }

                if (downmixScratch != null && downmixScratch.Length > 0)
                {
                    ArrayPool<short>.Shared.Return(downmixScratch);
                }

                lock (_gate)
                {
                    if (request.Serial == _playbackSerial)
                    {
                        if (ReferenceEquals(_activeSink, sink))
                        {
                            _activeSink = null;
                        }

                        if (ReferenceEquals(_playThread, Thread.CurrentThread))
                        {
                            _playThread = null;
                        }

                        _isPlaying = false;
                        _isPaused = false;
                    }
                }

                if (sink != null)
                {
                    try { sink.Dispose(); } catch (Exception) { /* best-effort sink teardown */ }
                }
            }
        }

        private bool TrySeekStream(IAudioPcmStream stream, int serial, long frameIndex)
        {
            lock (_streamIoLock)
            {
                lock (_gate)
                {
                    if (_disposed || serial != _playbackSerial || !ReferenceEquals(_pcmStream, stream))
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
                    Logger.Warning($"PCM stream seek failed at frame {frameIndex}: {ex.Message}");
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
                lock (_gate)
                {
                    if (_disposed || serial != _playbackSerial || !ReferenceEquals(_pcmStream, stream))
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
                    Logger.Warning($"PCM stream read failed: {ex.Message}");
                    return 0;
                }
            }
        }

        internal static void ApplyVolumeWithSmoothRamp(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            PcmWaveFormat format,
            float targetGain,
            int rampTotalFrames,
            ref float currentGain,
            ref float rampTargetGain,
            ref int rampRemainingFrames)
        {
            if (MathF.Abs(targetGain - rampTargetGain) >= 0.0001f)
            {
                rampTargetGain = targetGain;
                rampRemainingFrames = Math.Max(1, rampTotalFrames);
            }

            if (rampRemainingFrames <= 0 || MathF.Abs(rampTargetGain - currentGain) < 0.0001f)
            {
                currentGain = rampTargetGain;
                rampRemainingFrames = 0;
                PcmSampleConverter.ApplyGain(source, destination, format.BitsPerSample, currentGain);
                return;
            }

            var blockAlign = Math.Max(1, format.BlockAlign);
            var totalFrames = source.Length / blockAlign;
            if (totalFrames <= 0)
            {
                return;
            }

            var rampFrames = Math.Min(totalFrames, rampRemainingFrames);
            var rampBytes = rampFrames * blockAlign;
            var nextGain = rampFrames >= rampRemainingFrames
                ? rampTargetGain
                : currentGain + (rampTargetGain - currentGain) * (rampFrames / (float)rampRemainingFrames);

            PcmSampleConverter.ApplyGainWithRamp(
                source.Slice(0, rampBytes),
                destination.Slice(0, rampBytes),
                format.BitsPerSample,
                format.Channels,
                currentGain,
                nextGain);

            currentGain = nextGain;
            rampRemainingFrames -= rampFrames;

            if (rampBytes < source.Length)
            {
                PcmSampleConverter.ApplyGain(
                    source.Slice(rampBytes),
                    destination.Slice(rampBytes),
                    format.BitsPerSample,
                    rampTargetGain);
            }
        }

        private static void JoinPlaybackThread(Thread? thread)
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

        private static void FlushQuietly(IPcmStreamSink? sink)
        {
            if (sink == null)
            {
                return;
            }

            try
            {
                sink.Flush();
            }
            catch (Exception)
            {
                // Best-effort flush on stop, seek, or disposal.
            }
        }
    }

    /// <summary>
    /// Non-blocking streaming <see cref="IAudioPlayer"/> backed by any <see cref="IPcmStreamSink"/>
    /// (used for FFmpeg video/audio streaming on PulseAudio, ALSA, CoreAudio AudioQueue, or fake sinks in tests).
    /// Uses a pooled <see cref="PcmRingBuffer"/> and event-driven writer thread so FFmpeg's decode loop never stalls.
    /// </summary>
    public sealed class SinkStreamingAudioPlayer : IAudioPlayer, IDisposable
    {
        private const int RingBufferTargetMs = 500;
        private const int WriteBackpressureTimeoutMs = 150;
        private const int VolumeRampMs = 3;

        private readonly object _queueLock = new();
        private readonly IPcmStreamSink _sink;
        private readonly PcmRingBuffer _ringBuffer;
        private readonly int _sampleRate;
        private readonly int _inputChannels;
        private readonly int _outputChannels;
        private readonly int _frameBytes;
        private readonly int _chunkBytes;
        private readonly Thread _writerThread;

        private float _volume = 1f;
        private long _writtenFrames;
        private long _droppedPackets;
        private int _streamGeneration;
        private int _resourceReleaseRefs = 2;
        private bool _isPaused;
        private volatile bool _disposed;

        public SinkStreamingAudioPlayer(int sampleRate, int channels, IPcmStreamSink sink)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));

            _sampleRate = sampleRate;
            _inputChannels = channels;
            _outputChannels = sink.Format.Channels;
            _frameBytes = Math.Max(2, _outputChannels * sizeof(short));
            _chunkBytes = Math.Max(_frameBytes, sink.Format.ComputeChunkBytes(20));

            var ringCapacity = PcmRingBuffer.ComputeCapacityBytes(sampleRate, _outputChannels, sizeof(short), RingBufferTargetMs);
            _ringBuffer = new PcmRingBuffer(ringCapacity);

            if (_sink.SupportsNativeVolume)
            {
                try { _sink.SetVolume(_volume); }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warning($"Streaming audio sink initial volume update failed: {ex.Message}");
                }
            }

            _writerThread = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = $"Streaming Audio ({_sink.SinkName})"
            };
            _writerThread.Start();
        }

        public string SinkName => _sink.SinkName;

        internal long DroppedPackets => Interlocked.Read(ref _droppedPackets);

        public void SetVolume(float volume)
        {
            var clamped = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 0f;
            lock (_queueLock)
            {
                _volume = clamped;
            }

            if (_sink.SupportsNativeVolume)
            {
                try { _sink.SetVolume(clamped); }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warning($"Streaming audio sink set volume failed: {ex.Message}");
                }
            }
        }

        public void Pause()
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _isPaused = true;
                Monitor.PulseAll(_queueLock);
            }

            try { _sink.Pause(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.Warning($"Streaming audio sink pause failed: {ex.Message}");
            }
        }

        public void Resume()
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _isPaused = false;
                Monitor.PulseAll(_queueLock);
            }

            try { _sink.Resume(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.Warning($"Streaming audio sink resume failed: {ex.Message}");
            }
        }

        public void Stop()
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _streamGeneration++;
                _ringBuffer.Clear();
                _isPaused = false;
                Volatile.Write(ref _writtenFrames, 0);
                Monitor.PulseAll(_queueLock);
            }

            try { _sink.Flush(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.Warning($"Streaming audio sink flush failed: {ex.Message}");
            }
        }

        public double GetPlaybackTime()
        {
            if (_disposed || _sampleRate <= 0)
            {
                return 0.0;
            }

            var writtenSeconds = Volatile.Read(ref _writtenFrames) / (double)_sampleRate;
            double latencySeconds = 0.0;
            try
            {
                latencySeconds = Math.Max(0, _sink.GetLatencyMs()) / 1000.0;
            }
            catch
            {
            }

            return Math.Max(0.0, writtenSeconds - latencySeconds);
        }

        public unsafe void QueueSamplesS16(short* samples, int count)
        {
            if (samples == null || count <= 0 || _disposed)
            {
                return;
            }

            if (_inputChannels == _outputChannels)
            {
                var byteCount = count * sizeof(short);
                var span = new ReadOnlySpan<byte>(samples, byteCount);
                WriteRingBytes(span);
                return;
            }

            var source = new ReadOnlySpan<short>(samples, count);
            var frameCount = count / _inputChannels;
            if (frameCount <= 0)
            {
                return;
            }

            var byteCapacity = frameCount * _outputChannels * sizeof(short);
            var pooledBytes = ArrayPool<byte>.Shared.Rent(byteCapacity);
            try
            {
                var written = PcmSampleConverter.DownmixS16ToStereoBytes(source, _inputChannels, pooledBytes.AsSpan(0, byteCapacity));
                WriteRingBytes(pooledBytes.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooledBytes);
            }
        }

        public void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0 || _disposed)
            {
                return;
            }

            if (_inputChannels == _outputChannels)
            {
                var byteCount = samples.Length * sizeof(short);
                var pooledBytes = ArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    var written = PcmSampleConverter.FloatSamplesToS16Bytes(samples, pooledBytes.AsSpan(0, byteCount));
                    WriteRingBytes(pooledBytes.AsSpan(0, written));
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
                WriteRingBytes(pooledBytesDownmix.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<short>.Shared.Return(pooledShorts);
                ArrayPool<byte>.Shared.Return(pooledBytesDownmix);
            }
        }

        public void Dispose()
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _streamGeneration++;
                _ringBuffer.CompleteWriting();
                _ringBuffer.Clear();
                _isPaused = false;
                Monitor.PulseAll(_queueLock);
            }

            try { _sink.Flush(); } catch (Exception) { /* best-effort sink flush on dispose */ }

            if (_writerThread != Thread.CurrentThread)
            {
                try { _writerThread.Join(TimeSpan.FromMilliseconds(500)); } catch (Exception) { /* best-effort worker join */ }
            }

            ReleaseResources();
        }

        private void ReleaseResources()
        {
            if (Interlocked.Decrement(ref _resourceReleaseRefs) == 0)
            {
                try { _ringBuffer.Dispose(); } catch (Exception) { /* best-effort buffer teardown */ }
                try { _sink.Dispose(); } catch (Exception) { /* best-effort sink teardown */ }
            }
        }

        private void WriteRingBytes(ReadOnlySpan<byte> pcmBytes)
        {
            var alignedLength = pcmBytes.Length / _frameBytes * _frameBytes;
            if (alignedLength <= 0)
            {
                return;
            }

            var data = pcmBytes.Slice(0, alignedLength);
            var offset = 0;
            var deadline = Environment.TickCount64 + WriteBackpressureTimeoutMs;

            while (offset < data.Length && !_disposed)
            {
                int written;
                lock (_queueLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    written = _ringBuffer.TryWrite(data.Slice(offset));
                    if (written > 0)
                    {
                        offset += written;
                        Monitor.Pulse(_queueLock);
                        continue;
                    }

                    if (_isPaused)
                    {
                        Interlocked.Increment(ref _droppedPackets);
                        return;
                    }

                    var remainingMs = (int)(deadline - Environment.TickCount64);
                    if (remainingMs <= 0)
                    {
                        Interlocked.Increment(ref _droppedPackets);
                        return;
                    }

                    Monitor.Wait(_queueLock, remainingMs);
                }
            }
        }

        private void WriterLoop()
        {
            var readBuffer = ArrayPool<byte>.Shared.Rent(_chunkBytes);
            byte[]? gainBuffer = _sink.SupportsNativeVolume ? null : ArrayPool<byte>.Shared.Rent(_chunkBytes);

            try
            {
                float currentGain;
                lock (_queueLock)
                {
                    currentGain = _volume;
                }

                var rampTargetGain = currentGain;
                var rampRemainingFrames = 0;
                var rampTotalFrames = Math.Max(1, _sampleRate * VolumeRampMs / 1000);
                var hasWrittenAudio = false;

                while (true)
                {
                    int bytesRead;
                    float volume;
                    int generation;

                    lock (_queueLock)
                    {
                        while (!_disposed && (_isPaused || _ringBuffer.AvailableBytes < _frameBytes))
                        {
                            Monitor.Wait(_queueLock);
                        }

                        if (_disposed)
                        {
                            return;
                        }

                        var toRead = Math.Min(_chunkBytes, _ringBuffer.AvailableBytes / _frameBytes * _frameBytes);
                        bytesRead = toRead > 0 ? _ringBuffer.Read(readBuffer.AsSpan(0, toRead)) : 0;
                        volume = _volume;
                        generation = _streamGeneration;
                        if (bytesRead > 0)
                        {
                            Monitor.PulseAll(_queueLock);
                        }
                    }

                    var alignedLen = bytesRead / _frameBytes * _frameBytes;
                    if (alignedLen <= 0)
                    {
                        continue;
                    }

                    bool wrote;
                    var sourceSpan = readBuffer.AsSpan(0, alignedLen);
                    if (_sink.SupportsNativeVolume)
                    {
                        try { wrote = _sink.Write(sourceSpan); }
                        catch (ObjectDisposedException) { return; }
                    }
                    else
                    {
                        if (!hasWrittenAudio)
                        {
                            currentGain = volume;
                            rampTargetGain = volume;
                            rampRemainingFrames = 0;
                            hasWrittenAudio = true;
                        }

                        var destSpan = gainBuffer!.AsSpan(0, alignedLen);
                        BufferedPcmAudioPlayer.ApplyVolumeWithSmoothRamp(
                            sourceSpan,
                            destSpan,
                            _sink.Format,
                            volume,
                            rampTotalFrames,
                            ref currentGain,
                            ref rampTargetGain,
                            ref rampRemainingFrames);
                        try { wrote = _sink.Write(destSpan); }
                        catch (ObjectDisposedException) { return; }
                    }

                    if (wrote)
                    {
                        lock (_queueLock)
                        {
                            if (!_disposed && generation == _streamGeneration)
                            {
                                Interlocked.Add(ref _writtenFrames, alignedLen / _frameBytes);
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuffer);
                if (gainBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(gainBuffer);
                }

                ReleaseResources();
            }
        }
    }
}
