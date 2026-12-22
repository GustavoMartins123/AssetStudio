using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Platform-agnostic, seekable PCM WAV player backed by any <see cref="IPcmStreamSink"/> factory
    /// (PulseAudio Simple, ALSA, CoreAudio AudioQueue, or fake sinks in tests).
    /// Streams ~20 ms chunks so pause/resume/seek/volume/stop respond immediately and cleanly.
    /// </summary>
    public sealed class BufferedPcmAudioPlayer : IPcmAudioPlayer
    {
        private readonly record struct PlaybackRequest(
            int Serial,
            PcmWaveFormat Format,
            byte[] PcmData,
            long StartByte);

        private readonly object _gate = new();
        private readonly string _backendName;
        private readonly Func<PcmWaveFormat, IPcmStreamSink?> _sinkFactory;
        private readonly ManualResetEventSlim _pauseGate = new(initialState: true);

        private PcmWaveFormat _format;
        private byte[] _pcmData = Array.Empty<byte>();
        private long _durationMs;
        private long _startByte;
        private long _writtenBytes;
        private long _pausedByte;
        private int _volume = 80;
        private int _playbackSerial;
        private volatile bool _isPlaying;
        private volatile bool _isPaused;
        private volatile bool _isCompleted;
        private IPcmStreamSink? _activeSink;
        private Thread? _playThread;
        private int _activePlayThreads;
        private bool _pauseGateReleased;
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

            Stop();

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _format = waveData.Format;
                _pcmData = waveData.PcmBytes;
                _durationMs = waveData.DurationMs;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
                _isPlaying = false;
                _isPaused = false;
                _isCompleted = false;
                return true;
            }
        }

        public void Play(long positionMs = 0)
        {
            IPcmStreamSink? previousSink;
            int reservedSerial;

            lock (_gate)
            {
                if (_disposed || _pcmData.Length == 0 || !_format.IsValid)
                {
                    return;
                }

                previousSink = CancelPlaybackLocked(out _);
                reservedSerial = _playbackSerial;
            }

            FlushQuietly(previousSink);

            lock (_gate)
            {
                if (_disposed || reservedSerial != _playbackSerial || _pcmData.Length == 0 || !_format.IsValid)
                {
                    return;
                }

                var alignedStart = _format.MillisecondsToAlignedByteOffset(positionMs, _pcmData.Length);
                _startByte = alignedStart;
                _writtenBytes = alignedStart;
                _pausedByte = alignedStart;
                _isPaused = false;
                SetPauseGateQuietly(set: true);

                if (alignedStart >= _pcmData.Length)
                {
                    _isPlaying = false;
                    _isCompleted = true;
                }
                else
                {
                    _isCompleted = false;
                    _isPlaying = true;
                    var request = new PlaybackRequest(reservedSerial, _format, _pcmData, alignedStart);
                    var threadToStart = new Thread(() => PlaybackLoop(request))
                    {
                        IsBackground = true,
                        Name = $"PCM Preview ({_backendName})"
                    };
                    _playThread = threadToStart;
                    _activePlayThreads++;
                    try
                    {
                        threadToStart.Start();
                    }
                    catch
                    {
                        _activePlayThreads--;
                        _playThread = null;
                        _isPlaying = false;
                        throw;
                    }
                }
            }
        }

        public void Pause()
        {
            IPcmStreamSink? sinkToPause = null;
            lock (_gate)
            {
                if (_disposed || !_isPlaying || _isPaused || _isCompleted)
                {
                    return;
                }

                // Capture pre-flush latency-compensated position BEFORE pausing/flushing the sink
                // so non-native-pause sinks (PulseAudio/ALSA) rewind accurately on resume.
                _pausedByte = _format.AlignByteOffset(ComputeEffectiveBytePositionLocked(), _pcmData.Length);
                _isPaused = true;
                SetPauseGateQuietly(set: false);
                sinkToPause = _activeSink;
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
            IPcmStreamSink? sinkToResume = null;
            lock (_gate)
            {
                if (_disposed || !_isPaused)
                {
                    return;
                }

                _isPaused = false;
                SetPauseGateQuietly(set: true);
                sinkToResume = _activeSink;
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
                _isCompleted = false;
            }

            FlushQuietly(sinkToFlush);
        }

        public void Seek(long positionMs)
        {
            bool shouldPlay;
            lock (_gate)
            {
                if (_disposed || _pcmData.Length == 0 || !_format.IsValid)
                {
                    return;
                }

                shouldPlay = _isPlaying || _isPaused;
                if (!shouldPlay)
                {
                    var aligned = _format.MillisecondsToAlignedByteOffset(positionMs, _pcmData.Length);
                    _startByte = aligned;
                    _writtenBytes = aligned;
                    _pausedByte = aligned;
                    _isCompleted = false;
                    return;
                }
            }

            Play(positionMs);
        }

        public long GetPositionMs()
        {
            lock (_gate)
            {
                if (_disposed || _format.ByteRate <= 0 || _pcmData.Length == 0)
                {
                    return 0;
                }

                if (_isCompleted)
                {
                    return _durationMs;
                }

                var effectiveByte = _isPaused
                    ? _pausedByte
                    : ComputeEffectiveBytePositionLocked();
                return _format.BytesToMilliseconds(Math.Clamp(effectiveByte, 0, _pcmData.Length));
            }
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
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                sinkToFlush = CancelPlaybackLocked(out playThread);
                _pcmData = Array.Empty<byte>();
                _durationMs = 0;
                _startByte = 0;
                _writtenBytes = 0;
                _pausedByte = 0;
            }

            FlushQuietly(sinkToFlush);

            if (playThread != null && playThread != Thread.CurrentThread)
            {
                try { playThread.Join(TimeSpan.FromMilliseconds(500)); } catch { }
            }

            bool disposePauseGate = false;
            lock (_gate)
            {
                if (_activePlayThreads == 0 && !_pauseGateReleased)
                {
                    _pauseGateReleased = true;
                    disposePauseGate = true;
                }
            }

            if (disposePauseGate)
            {
                try { _pauseGate.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        private void SetPauseGateQuietly(bool set)
        {
            try
            {
                if (set)
                {
                    _pauseGate.Set();
                }
                else
                {
                    _pauseGate.Reset();
                }
            }
            catch (ObjectDisposedException)
            {
            }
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
            SetPauseGateQuietly(set: true);
            return sink;
        }

        private long ComputeEffectiveBytePositionLocked()
        {
            var start = Math.Clamp(_startByte, 0, _pcmData.Length);
            var written = Math.Clamp(Volatile.Read(ref _writtenBytes), start, _pcmData.Length);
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
            catch
            {
            }

            var latencyBytes = latencyMs * _format.ByteRate / 1000L;
            return Math.Clamp(written - latencyBytes, start, written);
        }

        private void UpdateWrittenBytesIfCurrent(int serial, long newWrittenBytes)
        {
            lock (_gate)
            {
                if (!_disposed && serial == _playbackSerial)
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
                lock (_gate)
                {
                    if (_disposed || request.Serial != _playbackSerial)
                    {
                        return;
                    }

                    _activeSink = sink;
                    currentVolume = _volume;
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
                var twentyMsBytes = Math.Max(blockAlign, request.Format.AlignByteCount(request.Format.ByteRate / 50));
                var chunkSize = Math.Clamp(twentyMsBytes, blockAlign, 16384 / blockAlign * blockAlign);
                var gainBuffer = sink.SupportsNativeVolume ? Array.Empty<byte>() : new byte[chunkSize];

                var offset = (int)Math.Min(request.StartByte, request.PcmData.Length);
                var totalLength = request.Format.AlignByteCount(request.PcmData.Length);
                var lastAppliedNativeVolume = currentVolume;

                while (offset < totalLength && IsGenerationCurrent(request.Serial))
                {
                    if (_isPaused)
                    {
                        // For sinks whose Pause() flushes buffered audio (e.g. PulseAudio Simple, ALSA),
                        // rewind offset to the pre-flush _pausedByte captured in Pause() so resume does not skip.
                        if (!sink.SupportsNativePause)
                        {
                            long rewoundByte = offset;
                            lock (_gate)
                            {
                                if (!_disposed && request.Serial == _playbackSerial)
                                {
                                    rewoundByte = request.Format.AlignByteOffset(
                                        Math.Clamp(_pausedByte, request.StartByte, totalLength),
                                        totalLength);
                                    Volatile.Write(ref _writtenBytes, rewoundByte);
                                }
                            }

                            offset = (int)rewoundByte;
                        }

                        while (_isPaused && IsGenerationCurrent(request.Serial))
                        {
                            try
                            {
                                _pauseGate.Wait(25);
                            }
                            catch (ObjectDisposedException)
                            {
                                return;
                            }
                        }

                        if (!IsGenerationCurrent(request.Serial))
                        {
                            break;
                        }
                    }

                    var remaining = totalLength - offset;
                    var count = request.Format.AlignByteCount(Math.Min(chunkSize, remaining));
                    if (count <= 0)
                    {
                        break;
                    }

                    int vol;
                    lock (_gate)
                    {
                        vol = _volume;
                    }

                    bool wrote;
                    var sourceSpan = request.PcmData.AsSpan(offset, count);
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
                        var destSpan = gainBuffer.AsSpan(0, count);
                        PcmSampleConverter.ApplyGain(sourceSpan, destSpan, request.Format.BitsPerSample, vol / 100f);
                        try { wrote = sink.Write(destSpan); }
                        catch (ObjectDisposedException) { break; }
                    }

                    if (!wrote)
                    {
                        break;
                    }

                    offset += count;
                    UpdateWrittenBytesIfCurrent(request.Serial, offset);
                }

                if (offset >= totalLength && IsGenerationCurrent(request.Serial))
                {
                    try { sink.Drain(); }
                    catch (ObjectDisposedException) { }
                    catch (Exception ex)
                    {
                        Logger.Warning($"PCM audio sink drain failed: {ex.Message}");
                    }

                    lock (_gate)
                    {
                        if (!_disposed && request.Serial == _playbackSerial)
                        {
                            Volatile.Write(ref _writtenBytes, request.PcmData.Length);
                            _isCompleted = true;
                        }
                    }
                }
            }
            finally
            {
                bool disposePauseGate = false;
                lock (_gate)
                {
                    if (request.Serial == _playbackSerial)
                    {
                        if (ReferenceEquals(_activeSink, sink))
                        {
                            _activeSink = null;
                        }

                        _isPlaying = false;
                        _isPaused = false;
                    }

                    _activePlayThreads--;
                    if (_disposed && _activePlayThreads == 0 && !_pauseGateReleased)
                    {
                        _pauseGateReleased = true;
                        disposePauseGate = true;
                    }
                }

                if (sink != null)
                {
                    try { sink.Dispose(); } catch { }
                }

                if (disposePauseGate)
                {
                    try { _pauseGate.Dispose(); } catch (ObjectDisposedException) { }
                }
            }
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
            catch
            {
            }
        }
    }

    /// <summary>
    /// Non-blocking streaming <see cref="IAudioPlayer"/> backed by any <see cref="IPcmStreamSink"/>
    /// (used for FFmpeg video/audio streaming on PulseAudio, ALSA, CoreAudio AudioQueue, or fake sinks in tests).
    /// Uses a bounded queue and dedicated writer thread so FFmpeg's decode loop never stalls.
    /// </summary>
    public sealed class SinkStreamingAudioPlayer : IAudioPlayer, IDisposable
    {
        private const int MaxQueuedChunks = 256;

        private readonly object _queueLock = new();
        private readonly IPcmStreamSink _sink;
        private readonly int _sampleRate;
        private readonly int _inputChannels;
        private readonly int _outputChannels;
        private readonly Queue<byte[]> _queue = new();
        private readonly Thread _writerThread;

        private float _volume = 1f;
        private long _writtenFrames;
        private int _streamGeneration;
        private int _sinkReleaseRefs = 2;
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
                _queue.Clear();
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

            byte[] pcmBytes;
            if (_inputChannels == _outputChannels)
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

            EnqueueChunk(pcmBytes);
        }

        public void QueueSamples(float[] samples)
        {
            if (samples == null || samples.Length == 0 || _disposed)
            {
                return;
            }

            if (_inputChannels == _outputChannels)
            {
                EnqueueChunk(PcmSampleConverter.FloatSamplesToS16Bytes(samples));
                return;
            }

            var shorts = new short[samples.Length];
            for (var i = 0; i < samples.Length; i++)
            {
                shorts[i] = PcmSampleConverter.FloatToS16(samples[i]);
            }

            EnqueueChunk(PcmSampleConverter.DownmixS16ToStereoBytes(shorts, _inputChannels));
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
                _queue.Clear();
                _isPaused = false;
                Monitor.PulseAll(_queueLock);
            }

            try { _sink.Flush(); } catch { }

            if (_writerThread != Thread.CurrentThread)
            {
                try { _writerThread.Join(TimeSpan.FromMilliseconds(500)); } catch { }
            }

            ReleaseSinkRef();
        }

        private void ReleaseSinkRef()
        {
            if (Interlocked.Decrement(ref _sinkReleaseRefs) == 0)
            {
                try { _sink.Dispose(); } catch { }
            }
        }

        private void EnqueueChunk(byte[] pcmBytes)
        {
            if (pcmBytes.Length == 0)
            {
                return;
            }

            lock (_queueLock)
            {
                if (_disposed || _queue.Count >= MaxQueuedChunks)
                {
                    return;
                }

                _queue.Enqueue(pcmBytes);
                Monitor.Pulse(_queueLock);
            }
        }

        private void WriterLoop()
        {
            try
            {
                var frameBytes = Math.Max(2, _outputChannels * 2);
                byte[] scaledBuffer = Array.Empty<byte>();

                while (true)
                {
                    byte[] chunk;
                    float volume;
                    int generation;

                    lock (_queueLock)
                    {
                        while (!_disposed && (_isPaused || _queue.Count == 0))
                        {
                            Monitor.Wait(_queueLock, 50);
                        }

                        if (_disposed)
                        {
                            return;
                        }

                        chunk = _queue.Dequeue();
                        volume = _volume;
                        generation = _streamGeneration;
                    }

                    var alignedLen = chunk.Length / frameBytes * frameBytes;
                    if (alignedLen <= 0)
                    {
                        continue;
                    }

                    bool wrote;
                    if (_sink.SupportsNativeVolume || volume >= 0.9999f)
                    {
                        try { wrote = _sink.Write(chunk.AsSpan(0, alignedLen)); }
                        catch (ObjectDisposedException) { return; }
                    }
                    else
                    {
                        if (scaledBuffer.Length < alignedLen)
                        {
                            scaledBuffer = new byte[alignedLen];
                        }

                        PcmSampleConverter.ApplyGain(chunk.AsSpan(0, alignedLen), scaledBuffer.AsSpan(0, alignedLen), 16, volume);
                        try { wrote = _sink.Write(scaledBuffer.AsSpan(0, alignedLen)); }
                        catch (ObjectDisposedException) { return; }
                    }

                    if (wrote)
                    {
                        lock (_queueLock)
                        {
                            if (!_disposed && generation == _streamGeneration)
                            {
                                Interlocked.Add(ref _writtenFrames, alignedLen / frameBytes);
                            }
                        }
                    }
                }
            }
            finally
            {
                ReleaseSinkRef();
            }
        }
    }
}
