using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Audio
{
    /// <summary>
    /// Native Linux PulseAudio Simple PCM output sink (<c>libpulse-simple.so.0</c>).
    /// Works seamlessly on both PulseAudio and PipeWire (<c>pipewire-pulse</c>) desktops.
    /// </summary>
    public sealed class PulseAudioPcmSink : IPcmStreamSink
    {
        private const string LibPulseSimple = "libpulse-simple.so.0";
        private const int PaStreamPlayback = 1;
        private const int PaSampleU8 = 0;
        private const int PaSampleS16Le = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct PaSampleSpec
        {
            public int Format;
            public uint Rate;
            public byte Channels;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PaBufferAttr
        {
            public uint MaxLength;
            public uint TargetLength;
            public uint Prebuf;
            public uint MinReq;
            public uint FragSize;
        }

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr pa_simple_new(
            IntPtr server,
            string name,
            int dir,
            IntPtr dev,
            string streamName,
            ref PaSampleSpec ss,
            IntPtr map,
            ref PaBufferAttr attr,
            out int error);

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe int pa_simple_write(IntPtr s, byte* data, nuint bytes, out int error);

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
        private static extern int pa_simple_drain(IntPtr s, out int error);

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
        private static extern int pa_simple_flush(IntPtr s, out int error);

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong pa_simple_get_latency(IntPtr s, out int error);

        [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
        private static extern void pa_simple_free(IntPtr s);

        private readonly object _nativeLock = new();
        private IntPtr _handle;
        private long _lastLatencyMs;
        private int _closed;

        private PulseAudioPcmSink(IntPtr handle, PcmWaveFormat format)
        {
            _handle = handle;
            Format = format;
        }

        public string SinkName => "PulseAudio PCM";

        public PcmWaveFormat Format { get; }

        public bool SupportsNativeVolume => false;

        public bool SupportsNativePause => false;

        public static bool TryOpen(PcmWaveFormat format, out PulseAudioPcmSink? sink, out string? error)
        {
            sink = null;
            if (!OperatingSystem.IsLinux())
            {
                error = "PulseAudio sink is only supported on Linux.";
                return false;
            }

            if (!format.IsValid)
            {
                error = $"Unsupported PulseAudio PCM format: {format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample}-bit.";
                return false;
            }

            try
            {
                var sampleSpec = new PaSampleSpec
                {
                    Format = format.BitsPerSample == 8 ? PaSampleU8 : PaSampleS16Le,
                    Rate = (uint)format.SampleRate,
                    Channels = (byte)format.Channels
                };

                var targetLength = (uint)Math.Max(
                    Math.Max(4096, format.BlockAlign * 64),
                    format.AlignByteCount(format.ByteRate / 20)); // ~50 ms target buffer

                var bufferAttr = new PaBufferAttr
                {
                    MaxLength = uint.MaxValue,
                    TargetLength = targetLength,
                    Prebuf = uint.MaxValue,
                    MinReq = uint.MaxValue,
                    FragSize = uint.MaxValue
                };

                var handle = pa_simple_new(
                    IntPtr.Zero,
                    "AssetStudio",
                    PaStreamPlayback,
                    IntPtr.Zero,
                    "Audio Preview",
                    ref sampleSpec,
                    IntPtr.Zero,
                    ref bufferAttr,
                    out var paError);

                if (handle == IntPtr.Zero)
                {
                    error = $"PulseAudio pa_simple_new failed (code {paError}).";
                    return false;
                }

                sink = new PulseAudioPcmSink(handle, format);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                error = $"PulseAudio library '{LibPulseSimple}' unavailable: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = $"PulseAudio initialization failed: {ex.Message}";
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
            // PulseAudio Simple uses software gain applied by caller.
        }

        public unsafe bool Write(ReadOnlySpan<byte> pcmBytes)
        {
            if (pcmBytes.IsEmpty || Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return false;
                }

                fixed (byte* ptr = pcmBytes)
                {
                    var rc = pa_simple_write(_handle, ptr, (nuint)pcmBytes.Length, out _);
                    if (rc < 0)
                    {
                        return false;
                    }
                }

                UpdateLatencyLocked();
                return true;
            }
        }

        public void Pause()
        {
            Flush();
        }

        public void Resume()
        {
        }

        public void Flush()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                try { pa_simple_flush(_handle, out _); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"PulseAudio flush failed: {ex.Message}");
                }
                Volatile.Write(ref _lastLatencyMs, 0);
            }
        }

        public void Drain()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                try { pa_simple_drain(_handle, out _); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"PulseAudio drain failed: {ex.Message}");
                }
                Volatile.Write(ref _lastLatencyMs, 0);
            }
        }

        public long GetLatencyMs()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return 0;
            }

            if (Monitor.TryEnter(_nativeLock))
            {
                try
                {
                    if (_handle != IntPtr.Zero && Volatile.Read(ref _closed) == 0)
                    {
                        UpdateLatencyLocked();
                    }
                }
                finally
                {
                    Monitor.Exit(_nativeLock);
                }
            }

            return Volatile.Read(ref _lastLatencyMs);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                var handle = _handle;
                _handle = IntPtr.Zero;
                Volatile.Write(ref _lastLatencyMs, 0);
                if (handle != IntPtr.Zero)
                {
                    try { pa_simple_flush(handle, out _); } catch { }
                    try { pa_simple_free(handle); } catch { }
                }
            }
        }

        private void UpdateLatencyLocked()
        {
            try
            {
                var latencyUs = pa_simple_get_latency(_handle, out var err);
                if (err == 0 && latencyUs != ulong.MaxValue)
                {
                    Volatile.Write(ref _lastLatencyMs, (long)Math.Min(latencyUs / 1000UL, 5000UL));
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Native Linux ALSA PCM output sink (<c>libasound.so.2</c>).
    /// Works on minimal/pure ALSA Linux installations even when neither OpenAL nor PulseAudio is installed.
    /// </summary>
    public sealed class AlsaPcmSink : IPcmStreamSink
    {
        private const string LibAsound = "libasound.so.2";
        private const int SndPcmStreamPlayback = 0;
        private const int SndPcmFormatU8 = 1;
        private const int SndPcmFormatS16Le = 2;
        private const int SndPcmAccessRwInterleaved = 3;

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int snd_pcm_open(out IntPtr pcm, string name, int stream, int mode);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_set_params(
            IntPtr pcm,
            int format,
            int access,
            uint channels,
            uint rate,
            int softResample,
            uint latencyUs);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe nint snd_pcm_writei(IntPtr pcm, byte* buffer, nuint size);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_recover(IntPtr pcm, int err, int silent);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_prepare(IntPtr pcm);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_drop(IntPtr pcm);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_drain(IntPtr pcm);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_delay(IntPtr pcm, out nint delayp);

        [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
        private static extern int snd_pcm_close(IntPtr pcm);

        private readonly object _nativeLock = new();
        private IntPtr _handle;
        private long _lastLatencyMs;
        private int _closed;

        private AlsaPcmSink(IntPtr handle, PcmWaveFormat format)
        {
            _handle = handle;
            Format = format;
        }

        public string SinkName => "ALSA PCM";

        public PcmWaveFormat Format { get; }

        public bool SupportsNativeVolume => false;

        public bool SupportsNativePause => false;

        public static bool TryOpen(PcmWaveFormat format, out AlsaPcmSink? sink, out string? error)
        {
            sink = null;
            if (!OperatingSystem.IsLinux())
            {
                error = "ALSA sink is only supported on Linux.";
                return false;
            }

            if (!format.IsValid)
            {
                error = $"Unsupported ALSA PCM format: {format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample}-bit.";
                return false;
            }

            try
            {
                var rc = snd_pcm_open(out var handle, "default", SndPcmStreamPlayback, 0);
                if (rc < 0 || handle == IntPtr.Zero)
                {
                    error = $"ALSA snd_pcm_open('default') failed (code {rc}).";
                    return false;
                }

                var alsaFormat = format.BitsPerSample == 8 ? SndPcmFormatU8 : SndPcmFormatS16Le;
                rc = snd_pcm_set_params(
                    handle,
                    alsaFormat,
                    SndPcmAccessRwInterleaved,
                    (uint)format.Channels,
                    (uint)format.SampleRate,
                    softResample: 1,
                    latencyUs: 60_000);

                if (rc < 0)
                {
                    try { snd_pcm_close(handle); } catch { }
                    error = $"ALSA snd_pcm_set_params failed (code {rc}).";
                    return false;
                }

                sink = new AlsaPcmSink(handle, format);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                error = $"ALSA library '{LibAsound}' unavailable: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = $"ALSA initialization failed: {ex.Message}";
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
            // ALSA uses software gain applied by caller.
        }

        public unsafe bool Write(ReadOnlySpan<byte> pcmBytes)
        {
            var blockAlign = Format.BlockAlign;
            if (blockAlign <= 0 || pcmBytes.Length < blockAlign || Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return false;
                }

                var totalFrames = pcmBytes.Length / blockAlign;
                var framesWritten = 0;

                fixed (byte* basePtr = pcmBytes)
                {
                    while (framesWritten < totalFrames && Volatile.Read(ref _closed) == 0)
                    {
                        var remainingFrames = (nuint)(totalFrames - framesWritten);
                        var ptr = basePtr + framesWritten * blockAlign;
                        var res = snd_pcm_writei(_handle, ptr, remainingFrames);
                        if (res < 0)
                        {
                            var recovered = snd_pcm_recover(_handle, (int)res, silent: 1);
                            if (recovered < 0)
                            {
                                return false;
                            }

                            continue;
                        }

                        if (res == 0)
                        {
                            break;
                        }

                        framesWritten += (int)res;
                    }
                }

                UpdateLatencyLocked();
                return framesWritten > 0;
            }
        }

        public void Pause()
        {
            Flush();
        }

        public void Resume()
        {
        }

        public void Flush()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                try { snd_pcm_drop(_handle); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"ALSA flush drop failed: {ex.Message}");
                }
                try { snd_pcm_prepare(_handle); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"ALSA flush prepare failed: {ex.Message}");
                }
                Volatile.Write(ref _lastLatencyMs, 0);
            }
        }

        public void Drain()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                if (_handle == IntPtr.Zero || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                try { snd_pcm_drain(_handle); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"ALSA drain failed: {ex.Message}");
                }
                try { snd_pcm_prepare(_handle); }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    Logger.Warning($"ALSA post-drain prepare failed: {ex.Message}");
                }
                Volatile.Write(ref _lastLatencyMs, 0);
            }
        }

        public long GetLatencyMs()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return 0;
            }

            if (Monitor.TryEnter(_nativeLock))
            {
                try
                {
                    if (_handle != IntPtr.Zero && Volatile.Read(ref _closed) == 0)
                    {
                        UpdateLatencyLocked();
                    }
                }
                finally
                {
                    Monitor.Exit(_nativeLock);
                }
            }

            return Volatile.Read(ref _lastLatencyMs);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            lock (_nativeLock)
            {
                var handle = _handle;
                _handle = IntPtr.Zero;
                Volatile.Write(ref _lastLatencyMs, 0);
                if (handle != IntPtr.Zero)
                {
                    try { snd_pcm_drop(handle); } catch { }
                    try { snd_pcm_close(handle); } catch { }
                }
            }
        }

        private void UpdateLatencyLocked()
        {
            try
            {
                if (snd_pcm_delay(_handle, out var delayFrames) == 0 && delayFrames > 0 && Format.SampleRate > 0)
                {
                    var ms = (long)delayFrames * 1000L / Format.SampleRate;
                    Volatile.Write(ref _lastLatencyMs, Math.Clamp(ms, 0L, 5000L));
                }
                else
                {
                    Volatile.Write(ref _lastLatencyMs, 0);
                }
            }
            catch
            {
            }
        }
    }
}
