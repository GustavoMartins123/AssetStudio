#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Modding;
using AssetStudio.Multimedia;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class AudioPreviewPayload : IDisposable
    {
        private AudioPreviewSource? _decodedSource;
        private float[] _waveformPeaks = Array.Empty<float>();
        private MultiresolutionWaveform? _multiresolutionWaveform;
        private int _disposed;

        public AudioClip? AudioClip { get; init; }
        public AudioPreviewSource? DecodedSource
        {
            get => Volatile.Read(ref _decodedSource);
            init => _decodedSource = value;
        }
        public float[] WaveformPeaks
        {
            get => Volatile.Read(ref _waveformPeaks);
            init => _waveformPeaks = value ?? Array.Empty<float>();
        }
        public MultiresolutionWaveform? MultiresolutionWaveform
        {
            get => Volatile.Read(ref _multiresolutionWaveform);
            init => _multiresolutionWaveform = value;
        }
        public string CompressionLabel { get; init; } = string.Empty;
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public int BitsPerSample { get; init; }
        public double DurationSeconds { get; init; }
        public long RawByteSize { get; init; }
        public string MetadataSummary { get; init; } = string.Empty;
        public bool HasPlayableAudio { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var source = Interlocked.Exchange(ref _decodedSource, null);
            if (source is { OwnsExistingFilePath: true, ExistingFilePath.Length: > 0 })
            {
                MediaTempFiles.TryDeleteImmediatelyOrSchedule(source.ExistingFilePath);
            }

            Interlocked.Exchange(ref _waveformPeaks, Array.Empty<float>());
            Interlocked.Exchange(ref _multiresolutionWaveform, null);
        }
    }

    public sealed class VideoPreviewPayload : IDisposable
    {
        private int _disposed;

        public ClassIDType SourceClassId { get; init; }
        public VideoClip? VideoClip { get; init; }
        public VideoPlayer? VideoPlayer { get; init; }
        public MovieTexture? MovieTexture { get; init; }
        public VideoCodecContainerInfo? CodecInfo { get; init; }
        public MovieTextureMetadata? MovieMetadata { get; init; }
        public string ContainerFormat { get; init; } = string.Empty;
        public string VideoCodec { get; init; } = string.Empty;
        public string RecommendedExtension { get; init; } = ".mp4";
        public int Width { get; init; }
        public int Height { get; init; }
        public double FrameRate { get; init; }
        public ulong FrameCount { get; init; }
        public double DurationSeconds { get; init; }
        public long ByteSize { get; init; }
        public bool HasAudio { get; init; }
        public bool IsLooping { get; init; }
        public bool HasPlayableMedia { get; init; }
        public string? ExternalUrl { get; init; }
        public string MetadataSummary { get; init; } = string.Empty;
        public string? FallbackText { get; init; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }
    }

    public sealed class AudioClipPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.audioclip";
        private const int WaveformBarCount = 128;

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.AudioClip };

        private sealed class ActiveAudioHandle : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private readonly AudioPreviewPayload _payload;
            private readonly long _managedBytes;
            private double _positionSeconds;
            private double _playbackSpeed = 1.0;
            private bool _isSuspended;
            private int _disposed;

            public ActiveAudioHandle(
                AudioPreviewPayload payload,
                long managedBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                _payload = payload;
                _managedBytes = Math.Max(0L, managedBytes);
                _surfaceHost = surfaceHost;
            }

            public AudioPreviewPayload Payload => _payload;
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Audio;

            public double PositionSeconds
            {
                get { lock (_lock) { return _positionSeconds; } }
            }

            public double PlaybackSpeed
            {
                get { lock (_lock) { return _playbackSpeed; } }
            }

            public bool IsSuspended
            {
                get { lock (_lock) { return _isSuspended; } }
            }

            public void UpdateTransport(double? positionSeconds, double? speed)
            {
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        return;
                    }

                    if (positionSeconds.HasValue && double.IsFinite(positionSeconds.Value))
                    {
                        _positionSeconds = _payload.DurationSeconds > 0
                            ? Math.Clamp(positionSeconds.Value, 0.0, _payload.DurationSeconds)
                            : Math.Max(0.0, positionSeconds.Value);
                    }

                    if (speed.HasValue && double.IsFinite(speed.Value) && speed.Value > 0.0)
                    {
                        _playbackSpeed = speed.Value;
                    }
                }
            }

            public void Suspend()
            {
                lock (_lock)
                {
                    if (_disposed == 0)
                    {
                        _isSuspended = true;
                    }
                }
            }

            public void Resume()
            {
                lock (_lock)
                {
                    if (_disposed == 0)
                    {
                        _isSuspended = false;
                    }
                }
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(_managedBytes, 0, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _payload.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "AudioClip Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Audio,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.AudioClip && context.AssetObject is not AudioClip)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not an AudioClip.");
            }

            List<PreviewDiagnostic>? diagnostics = null;
            if (!context.RetainAudioData)
            {
                diagnostics =
                [
                    new PreviewDiagnostic(
                        Code: "AUDIO_DATA_NOT_RETAINED",
                        Severity: PreviewDiagnosticSeverity.Info,
                        Stage: "VerifyingCapabilities",
                        ProviderId: DefaultProviderId,
                        Message: "Audio data retention is disabled; metadata summary will be displayed.")
                ];
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 20,
                reason: "Matched AudioClip asset.",
                diagnostics: diagnostics);
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = context.Request.AssetObject as AudioClip ?? context.CapabilityContext.AssetObject as AudioClip;
            if (clip == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, clip);
            if (!string.IsNullOrWhiteSpace(clip.m_Source))
            {
                pinned.Add(clip.m_Source);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { clip },
                pinnedSourceFiles: new List<string>(pinned)));
        }

        private sealed class OwnedAudioPreviewSourceLease : IDisposable
        {
            private string? _ownedFilePath;
            private int _disposed;

            public OwnedAudioPreviewSourceLease(string ownedFilePath)
            {
                _ownedFilePath = ownedFilePath;
            }

            public void TransferOwnership()
            {
                Interlocked.Exchange(ref _ownedFilePath, null);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var path = Interlocked.Exchange(ref _ownedFilePath, null);
                if (!string.IsNullOrEmpty(path))
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(path);
                }
            }
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = context.Request.AssetObject as AudioClip ?? context.CapabilityContext.AssetObject as AudioClip;
            AudioPreviewSource? decodedSource = null;
            MultiresolutionWaveform? multiresolutionWaveform = null;
            string? warning = null;

            bool metadataOnly = context.Request.Options != null
                && context.Request.Options.TryGetValue("MetadataOnly", out var metaOnlyObj)
                && metaOnlyObj is true;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && clip != null;

            if (clip != null && !metadataOnly && !deferToInteractiveHost && context.CapabilityContext.RetainAudioData)
            {
                long size = clip.m_Size > 0 ? clip.m_Size : (clip.m_AudioData?.LongSize ?? 0L);
                if (size > 0 && clip.m_AudioData != null)
                {
                    try
                    {
                        bool isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
                        if (UnityAudioDecoder.TryOpenPcmStream(clip, out var pcmStream, out _, downmixToStereo: false)
                            && pcmStream != null)
                        {
                            long streamDurationMs;
                            using (pcmStream)
                            {
                                multiresolutionWaveform = MultiresolutionWaveformBuilder.BuildFromPcmStream(
                                    pcmStream,
                                    cancellationToken: cancellationToken);
                                streamDurationMs = pcmStream.TotalFrames > 0 && pcmStream.SampleRate > 0
                                    ? (long)Math.Round(pcmStream.TotalFrames * 1000.0 / pcmStream.SampleRate)
                                    : (clip.m_Length > 0 ? (long)Math.Round(clip.m_Length * 1000.0) : 0L);
                            }

                            decodedSource = new AudioPreviewSource(
                                Array.Empty<byte>(),
                                ".wav",
                                streamDurationMs,
                                AudioPreviewPreparer.FormatStreamSourceDescription(clip))
                            {
                                OpenPcmStream = () => UnityAudioDecoder.TryOpenPcmStream(clip, out var s, out _, downmixToStereo: false)
                                    ? s
                                    : null,
                                PreferStreaming = true
                            };
                        }
                        else
                        {
                            decodedSource = AudioPreviewPreparer.PrepareAudioClipForPlayback(
                                clip,
                                isLinux: isLinux,
                                preferTranscode: false,
                                cancellationToken: cancellationToken,
                                tempDirectory: null,
                                transcoder: null,
                                allowStreaming: false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        warning = $"AudioClip decoding degraded to metadata: {ex.Message}";
                    }
                }
                else
                {
                    warning = "AudioClip has no embedded or streamed audio bytes; displaying metadata.";
                }
            }

            long managedBytes = decodedSource?.Data.LongLength ?? 0L;
            var sourceLease = decodedSource is { OwnsExistingFilePath: true, ExistingFilePath.Length: > 0 }
                ? new OwnedAudioPreviewSourceLease(decodedSource.ExistingFilePath)
                : null;
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["AudioClip"] = clip,
                ["DecodedSource"] = decodedSource,
                ["DecodedSourceLease"] = sourceLease,
                ["MultiresolutionWaveform"] = multiresolutionWaveform,
                ["Warning"] = warning,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            string sourceKind = deferToInteractiveHost
                ? "audio-interactive-host"
                : (decodedSource != null ? "audio-decoded" : "audio-metadata");

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: sourceLease ?? (object?)decodedSource,
                formatName: clip != null ? AudioPreviewPreparer.FormatAudioClipCompressionInfo(clip) : "AudioClip",
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: sourceLease != null));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = decoded.Metadata.TryGetValue("AudioClip", out var rawClip) ? rawClip as AudioClip : null;
            var source = decoded.Metadata.TryGetValue("DecodedSource", out var rawSrc) ? rawSrc as AudioPreviewSource : null;
            var sourceLease = decoded.Metadata.TryGetValue("DecodedSourceLease", out var rawLease)
                ? rawLease as OwnedAudioPreviewSourceLease
                : null;
            var multiresolutionWaveform = decoded.Metadata.TryGetValue("MultiresolutionWaveform", out var rawWf)
                ? rawWf as MultiresolutionWaveform
                : null;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            bool deferredToHost = decoded.Metadata.TryGetValue("DeferredToHost", out var rawDeferred) && rawDeferred is true;

            if (multiresolutionWaveform == null && source != null)
            {
                try
                {
                    multiresolutionWaveform = BuildWaveformFromSource(source, cancellationToken);
                }
                catch
                {
                    if (source is { OwnsExistingFilePath: true, ExistingFilePath.Length: > 0 })
                    {
                        MediaTempFiles.TryDeleteImmediatelyOrSchedule(source.ExistingFilePath);
                    }
                    throw;
                }
            }

            string compressionLabel = clip != null
                ? AudioPreviewPreparer.FormatAudioClipCompressionInfo(clip)
                : "Compression format: Unknown";
            int channels = clip?.m_Channels > 0 ? clip.m_Channels : (multiresolutionWaveform?.Channels ?? 0);
            int sampleRate = clip?.m_Frequency > 0 ? clip.m_Frequency : (multiresolutionWaveform?.SampleRate ?? 0);
            int bitsPerSample = clip?.m_BitsPerSample ?? 0;
            double durationSeconds = source is { DurationMs: > 0 }
                ? source.DurationMs / 1000.0
                : (multiresolutionWaveform is { TotalFrames: > 0, SampleRate: > 0 }
                    ? multiresolutionWaveform.TotalFrames / (double)multiresolutionWaveform.SampleRate
                    : Math.Max(0.0, clip?.m_Length ?? 0.0));
            long rawByteSize = clip != null
                ? (clip.m_Size > 0 ? clip.m_Size : (clip.m_AudioData?.LongSize ?? 0L))
                : (source?.Data.LongLength ?? 0L);

            float[] waveformPeaks = multiresolutionWaveform != null
                ? multiresolutionWaveform.ExtractPeakEnvelope(WaveformBarCount)
                : Array.Empty<float>();

            var summary = BuildAudioMetadataSummary(
                clip,
                compressionLabel,
                channels,
                sampleRate,
                bitsPerSample,
                durationSeconds,
                rawByteSize,
                source,
                warning);

            bool hasSourceMedia = source != null
                && (source.Data.Length > 0
                    || source.OpenPcmStream != null
                    || (!string.IsNullOrWhiteSpace(source.ExistingFilePath) && File.Exists(source.ExistingFilePath)));

            var payload = new AudioPreviewPayload
            {
                AudioClip = clip,
                DecodedSource = source,
                WaveformPeaks = waveformPeaks,
                MultiresolutionWaveform = multiresolutionWaveform,
                CompressionLabel = compressionLabel,
                Channels = channels,
                SampleRate = sampleRate,
                BitsPerSample = bitsPerSample,
                DurationSeconds = durationSeconds,
                RawByteSize = rawByteSize,
                MetadataSummary = summary,
                HasPlayableAudio = deferredToHost ? rawByteSize > 0 : hasSourceMedia
            };
            sourceLease?.TransferOwnership();

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "AUDIO_DECODE_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long managedBytes = decoded.EstimatedMemory.ManagedBytes + (long)waveformPeaks.Length * 4L + (long)summary.Length * 2L;
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Audio,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as AudioPreviewPayload ?? new AudioPreviewPayload();
            var title = PreviewProviderSupport.ResolveDisplayName(context, payload.AudioClip);
            var badges = new List<string> { "AudioClip" };
            if (payload.Channels > 0)
            {
                badges.Add($"{payload.Channels}ch");
            }

            if (payload.SampleRate > 0)
            {
                badges.Add($"{payload.SampleRate} Hz");
            }

            if (payload.DurationSeconds > 0)
            {
                badges.Add(string.Create(CultureInfo.InvariantCulture, $"{payload.DurationSeconds:0.##}s"));
            }

            string subtitle = payload.SampleRate > 0 && payload.Channels > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{payload.Channels}ch • {payload.SampleRate} Hz • {payload.DurationSeconds:0.##}s")
                : payload.CompressionLabel;

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Audio,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.MetadataSummary,
                TextContent = payload.HasPlayableAudio ? null : payload.MetadataSummary,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Channels"] = payload.Channels,
                    ["SampleRate"] = payload.SampleRate,
                    ["BitsPerSample"] = payload.BitsPerSample,
                    ["DurationSeconds"] = payload.DurationSeconds,
                    ["HasPlayableAudio"] = payload.HasPlayableAudio,
                    ["WaveformPeakCount"] = payload.WaveformPeaks.Length,
                    ["CompressionLabel"] = payload.CompressionLabel
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var payload = presentation.Payload as AudioPreviewPayload ?? new AudioPreviewPayload();
            return new ActiveAudioHandle(payload, presentation.EstimatedMemory.ManagedBytes, surfaceHost);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (activeHandle is not ActiveAudioHandle handle)
            {
                return ValueTask.FromResult(false);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSeek, StringComparison.OrdinalIgnoreCase)
                && TryReadDouble(update.Parameters, out var pos, "PositionSeconds", "Position"))
            {
                handle.UpdateTransport(positionSeconds: pos, speed: null);
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSpeed, StringComparison.OrdinalIgnoreCase)
                && TryReadDouble(update.Parameters, out var spd, "Speed", "PlaybackSpeed"))
            {
                handle.UpdateTransport(positionSeconds: null, speed: spd);
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(false);
        }

        private static bool TryReadDouble(IReadOnlyDictionary<string, object?>? parameters, out double value, params string[] keys)
        {
            value = 0.0;
            if (parameters == null)
            {
                return false;
            }

            for (int i = 0; i < keys.Length; i++)
            {
                if (!parameters.TryGetValue(keys[i], out var raw) || raw == null)
                {
                    continue;
                }

                switch (raw)
                {
                    case double d:
                        value = d;
                        return true;
                    case float f:
                        value = f;
                        return true;
                    case int iv:
                        value = iv;
                        return true;
                    case long lv:
                        value = lv;
                        return true;
                }
            }

            return false;
        }

        private static MultiresolutionWaveform? BuildWaveformFromSource(
            AudioPreviewSource source,
            CancellationToken cancellationToken)
        {
            if (source.OpenPcmStream != null)
            {
                using var pcmStream = source.OpenPcmStream();
                if (pcmStream != null)
                {
                    return MultiresolutionWaveformBuilder.BuildFromPcmStream(
                        pcmStream,
                        cancellationToken: cancellationToken);
                }
            }

            if (!string.IsNullOrWhiteSpace(source.ExistingFilePath) && File.Exists(source.ExistingFilePath))
            {
                if (WavPcmStream.TryOpenFile(source.ExistingFilePath, out var wavStream, out _) && wavStream != null)
                {
                    using (wavStream)
                    {
                        return MultiresolutionWaveformBuilder.BuildFromPcmStream(
                            wavStream,
                            cancellationToken: cancellationToken);
                    }
                }

                if (FFmpegAudioTranscoder.TryOpenPcmStream(source.ExistingFilePath, out var ffStream, out _) && ffStream != null)
                {
                    using (ffStream)
                    {
                        return MultiresolutionWaveformBuilder.BuildFromPcmStream(
                            ffStream,
                            cancellationToken: cancellationToken);
                    }
                }
            }

            if (source.Data.Length > 0 && string.Equals(source.Extension, ".wav", StringComparison.OrdinalIgnoreCase))
            {
                using var ms = new MemoryStream(source.Data, writable: false);
                if (WavPcmStream.TryOpen(ms, leaveOpen: true, out var wavStream, out _) && wavStream != null)
                {
                    using (wavStream)
                    {
                        return MultiresolutionWaveformBuilder.BuildFromPcmStream(
                            wavStream,
                            cancellationToken: cancellationToken);
                    }
                }
            }

            return null;
        }

        private static string BuildAudioMetadataSummary(
            AudioClip? clip,
            string compressionLabel,
            int channels,
            int sampleRate,
            int bitsPerSample,
            double durationSeconds,
            long rawByteSize,
            AudioPreviewSource? source,
            string? warning)
        {
            var sb = new StringBuilder();
            if (clip != null)
            {
                sb.AppendLine($"AudioClip: {clip.m_Name}");
            }

            sb.AppendLine(compressionLabel);
            if (channels > 0)
            {
                sb.AppendLine($"Channels: {channels}");
            }

            if (sampleRate > 0)
            {
                sb.AppendLine($"Frequency: {sampleRate} Hz");
            }

            if (bitsPerSample > 0)
            {
                sb.AppendLine($"Bits Per Sample: {bitsPerSample}");
            }

            if (durationSeconds > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Duration: {durationSeconds:0.###} s"));
            }

            sb.AppendLine($"Size: {rawByteSize:N0} bytes");
            if (source != null && !string.IsNullOrWhiteSpace(source.SourceDescription))
            {
                sb.AppendLine($"Prepared Stream: {source.SourceDescription} ({source.Extension})");
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.AppendLine($"Note: {warning}");
            }

            return sb.ToString().TrimEnd();
        }
    }

    public sealed class VideoPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.video";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType>
            {
                ClassIDType.VideoClip,
                ClassIDType.VideoPlayer,
                ClassIDType.MovieTexture
            };

        private sealed class ActiveVideoHandle : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly VideoPreviewPayload _payload;
            private readonly long _managedBytes;
            private double _positionSeconds;
            private double _playbackSpeed = 1.0;
            private bool _isSuspended;
            private int _disposed;

            public ActiveVideoHandle(VideoPreviewPayload payload, long managedBytes)
            {
                _payload = payload;
                _managedBytes = Math.Max(0L, managedBytes);
            }

            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => _payload.HasPlayableMedia ? PreviewSurfaceKind.Video : PreviewSurfaceKind.Text;

            public double PositionSeconds
            {
                get { lock (_lock) { return _positionSeconds; } }
            }

            public double PlaybackSpeed
            {
                get { lock (_lock) { return _playbackSpeed; } }
            }

            public bool IsSuspended
            {
                get { lock (_lock) { return _isSuspended; } }
            }

            public void UpdateTransport(double? positionSeconds, double? speed)
            {
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        return;
                    }

                    if (positionSeconds.HasValue && double.IsFinite(positionSeconds.Value))
                    {
                        _positionSeconds = _payload.DurationSeconds > 0
                            ? Math.Clamp(positionSeconds.Value, 0.0, _payload.DurationSeconds)
                            : Math.Max(0.0, positionSeconds.Value);
                    }

                    if (speed.HasValue && double.IsFinite(speed.Value) && speed.Value > 0.0)
                    {
                        _playbackSpeed = speed.Value;
                    }
                }
            }

            public void Suspend()
            {
                lock (_lock)
                {
                    if (_disposed == 0)
                    {
                        _isSuspended = true;
                    }
                }
            }

            public void Resume()
            {
                lock (_lock)
                {
                    if (_disposed == 0)
                    {
                        _isSuspended = false;
                    }
                }
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(_managedBytes, 0, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _payload.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Video Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Video,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            var classId = context.EffectiveClassId;
            if (classId is not (ClassIDType.VideoClip or ClassIDType.VideoPlayer or ClassIDType.MovieTexture)
                && context.AssetObject is not (VideoClip or VideoPlayer or MovieTexture))
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a VideoClip, VideoPlayer, or MovieTexture.");
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 20,
                reason: $"Matched {classId} video asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            if (asset == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { asset };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, asset);

            VideoClip? resolvedVideoClip = asset as VideoClip;
            AudioClip? linkedAudioClip = null;

            if (asset is VideoPlayer videoPlayer
                && videoPlayer.m_VideoClip != null
                && !videoPlayer.m_VideoClip.IsNull
                && videoPlayer.m_VideoClip.TryGet(out var clipFromPlayer)
                && clipFromPlayer != null)
            {
                resolvedVideoClip = clipFromPlayer;
                deps.Add(clipFromPlayer);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, clipFromPlayer);
            }

            if (resolvedVideoClip != null && !string.IsNullOrWhiteSpace(resolvedVideoClip.m_ExternalResources?.m_Source))
            {
                pinned.Add(resolvedVideoClip.m_ExternalResources.m_Source);
            }

            if (asset is MovieTexture movieTexture
                && movieTexture.m_AudioClip != null
                && !movieTexture.m_AudioClip.IsNull
                && movieTexture.m_AudioClip.TryGet(out var movieAudio)
                && movieAudio != null)
            {
                linkedAudioClip = movieAudio;
                deps.Add(movieAudio);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, movieAudio);
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ResolvedVideoClip"] = resolvedVideoClip,
                ["LinkedAudioClip"] = linkedAudioClip
            };

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned),
                metadata: metadata));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            var resolvedClip = dependencies.Metadata.TryGetValue("ResolvedVideoClip", out var rawClip) ? rawClip as VideoClip : null;

            VideoCodecContainerInfo? codecInfo = null;
            MovieTextureMetadata? movieMetadata = null;

            if (resolvedClip != null)
            {
                codecInfo = VideoPreviewService.InspectVideoClip(resolvedClip);
            }
            else if (asset is MovieTexture movieTexture)
            {
                movieMetadata = MovieTexturePreviewService.Inspect(movieTexture);
            }

            cancellationToken.ThrowIfCancellationRequested();
            long inMemoryBytes = asset is MovieTexture mt && mt.m_MovieData != null
                ? mt.m_MovieData.LongLength
                : 0L;

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["SourceAsset"] = asset,
                ["ResolvedVideoClip"] = resolvedClip,
                ["CodecInfo"] = codecInfo,
                ["MovieMetadata"] = movieMetadata
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: codecInfo ?? (object?)movieMetadata,
                formatName: codecInfo?.ContainerFormat ?? movieMetadata?.DetectedFormat ?? asset?.type.ToString(),
                sourceKind: asset?.type.ToString().ToLowerInvariant() ?? "video",
                estimatedMemory: new PreviewMemorySnapshot(inMemoryBytes, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: false));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = decoded.Metadata.TryGetValue("SourceAsset", out var rawAsset) ? rawAsset as AssetStudio.Object : null;
            var resolvedClip = decoded.Metadata.TryGetValue("ResolvedVideoClip", out var rawClip) ? rawClip as VideoClip : null;
            var codecInfo = decoded.Metadata.TryGetValue("CodecInfo", out var rawCodec) ? rawCodec as VideoCodecContainerInfo : null;
            var movieMeta = decoded.Metadata.TryGetValue("MovieMetadata", out var rawMovie) ? rawMovie as MovieTextureMetadata : null;

            var diagnostics = new List<PreviewDiagnostic>();
            VideoPreviewPayload payload;
            PreviewSurfaceKind surfaceKind;

            if (resolvedClip != null && codecInfo != null)
            {
                var videoPlayer = asset as VideoPlayer;
                bool hasPlayable = context.CapabilityContext.RetainVideoData && codecInfo.ByteSize > 0;
                surfaceKind = hasPlayable ? PreviewSurfaceKind.Video : PreviewSurfaceKind.Text;

                var sb = new StringBuilder();
                if (videoPlayer != null)
                {
                    sb.AppendLine(videoPlayer.Dump());
                }

                sb.AppendLine($"VideoClip: {resolvedClip.m_Name}");
                sb.AppendLine($"Resolution: {codecInfo.Width}x{codecInfo.Height} (Proxy: {codecInfo.ProxyWidth}x{codecInfo.ProxyHeight})");
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Frame Rate: {codecInfo.FrameRate:0.##} FPS | Frames: {codecInfo.FrameCount:N0}"));
                sb.AppendLine($"Format: {codecInfo.ContainerFormat} ({codecInfo.VideoCodec})");
                sb.AppendLine($"Audio: {(codecInfo.HasAudio ? "Yes" : "No")}");
                sb.AppendLine($"Size: {codecInfo.ByteSize:N0} bytes");
                string summary = sb.ToString().TrimEnd();

                if (!hasPlayable)
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "VIDEO_CLIP_EMPTY",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "PreparingData",
                        ProviderId: DefaultProviderId,
                        Message: "VideoClip has no playable stream bytes; displaying metadata summary."));
                }

                payload = new VideoPreviewPayload
                {
                    SourceClassId = asset?.type ?? ClassIDType.VideoClip,
                    VideoClip = resolvedClip,
                    VideoPlayer = videoPlayer,
                    CodecInfo = codecInfo,
                    ContainerFormat = codecInfo.ContainerFormat,
                    VideoCodec = codecInfo.VideoCodec,
                    RecommendedExtension = codecInfo.RecommendedExtension,
                    Width = codecInfo.Width,
                    Height = codecInfo.Height,
                    FrameRate = codecInfo.FrameRate,
                    FrameCount = codecInfo.FrameCount,
                    DurationSeconds = codecInfo.EstimatedDurationSeconds,
                    ByteSize = codecInfo.ByteSize,
                    HasAudio = codecInfo.HasAudio,
                    HasPlayableMedia = hasPlayable,
                    MetadataSummary = summary,
                    FallbackText = hasPlayable ? null : summary
                };
            }
            else if (asset is MovieTexture movieTexture && movieMeta != null)
            {
                bool hasPlayable = context.CapabilityContext.RetainVideoData && movieMeta.HasMovieData;
                surfaceKind = hasPlayable ? PreviewSurfaceKind.Video : PreviewSurfaceKind.Text;

                if (!hasPlayable)
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "MOVIE_TEXTURE_EMPTY",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "PreparingData",
                        ProviderId: DefaultProviderId,
                        Message: "MovieTexture contains no embedded video bytes; displaying metadata summary."));
                }

                payload = new VideoPreviewPayload
                {
                    SourceClassId = ClassIDType.MovieTexture,
                    MovieTexture = movieTexture,
                    MovieMetadata = movieMeta,
                    ContainerFormat = movieMeta.DetectedFormat,
                    VideoCodec = movieMeta.VideoCodec,
                    RecommendedExtension = movieMeta.RecommendedExtension,
                    Width = movieMeta.Width,
                    Height = movieMeta.Height,
                    FrameRate = movieMeta.FrameRate,
                    ByteSize = movieMeta.ByteSize,
                    HasAudio = movieMeta.HasEmbeddedAudio || movieMeta.HasLinkedAudioClip,
                    IsLooping = movieMeta.IsLooping,
                    HasPlayableMedia = hasPlayable,
                    MetadataSummary = movieMeta.SummaryText,
                    FallbackText = hasPlayable ? null : movieMeta.SummaryText
                };
            }
            else if (asset is VideoPlayer videoPlayer)
            {
                surfaceKind = PreviewSurfaceKind.Text;
                string dump = videoPlayer.Dump();
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "VIDEO_PLAYER_NO_CLIP",
                    Severity: PreviewDiagnosticSeverity.Info,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: videoPlayer.m_Source == 1 && !string.IsNullOrWhiteSpace(videoPlayer.m_Url)
                        ? $"VideoPlayer references external URL '{videoPlayer.m_Url}'."
                        : "VideoPlayer has no resolved VideoClip."));

                payload = new VideoPreviewPayload
                {
                    SourceClassId = ClassIDType.VideoPlayer,
                    VideoPlayer = videoPlayer,
                    ContainerFormat = videoPlayer.m_Source == 1 ? "URL" : "Unresolved VideoClip",
                    VideoCodec = "None",
                    ExternalUrl = videoPlayer.m_Url,
                    HasPlayableMedia = false,
                    MetadataSummary = dump,
                    FallbackText = dump
                };
            }
            else
            {
                surfaceKind = PreviewSurfaceKind.Text;
                string summary = $"Video asset: {PreviewProviderSupport.ResolveDisplayName(context)}";
                payload = new VideoPreviewPayload
                {
                    SourceClassId = context.CapabilityContext.EffectiveClassId,
                    HasPlayableMedia = false,
                    MetadataSummary = summary,
                    FallbackText = summary
                };
            }

            long managedBytes = (long)payload.MetadataSummary.Length * 2L + (payload.MovieTexture?.m_MovieData?.LongLength ?? 0L);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: surfaceKind,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as VideoPreviewPayload ?? new VideoPreviewPayload();
            string title = payload.VideoClip != null
                ? (payload.VideoPlayer != null ? $"{PreviewProviderSupport.ResolveDisplayName(context)} (VideoPlayer)" : PreviewProviderSupport.ResolveDisplayName(context, payload.VideoClip))
                : PreviewProviderSupport.ResolveDisplayName(context, payload.MovieTexture);

            var badges = new List<string> { payload.SourceClassId.ToString() };
            if (!string.IsNullOrWhiteSpace(payload.ContainerFormat))
            {
                badges.Add(payload.ContainerFormat);
            }

            if (payload.Width > 0 && payload.Height > 0)
            {
                badges.Add($"{payload.Width}x{payload.Height}");
            }

            string subtitle = payload.Width > 0 && payload.Height > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{payload.Width}x{payload.Height} • {payload.FrameRate:0.##} FPS • {payload.VideoCodec}")
                : payload.ContainerFormat;

            return new PreviewPresentationModel
            {
                SurfaceKind = prepared.SurfaceKind,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.MetadataSummary,
                TextContent = payload.HasPlayableMedia ? null : (payload.FallbackText ?? payload.MetadataSummary),
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["SourceClassId"] = payload.SourceClassId,
                    ["Width"] = payload.Width,
                    ["Height"] = payload.Height,
                    ["FrameRate"] = payload.FrameRate,
                    ["FrameCount"] = payload.FrameCount,
                    ["DurationSeconds"] = payload.DurationSeconds,
                    ["ContainerFormat"] = payload.ContainerFormat,
                    ["VideoCodec"] = payload.VideoCodec,
                    ["HasAudio"] = payload.HasAudio,
                    ["IsLooping"] = payload.IsLooping,
                    ["HasPlayableMedia"] = payload.HasPlayableMedia,
                    ["ExternalUrl"] = payload.ExternalUrl
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var payload = presentation.Payload as VideoPreviewPayload ?? new VideoPreviewPayload();
            return new ActiveVideoHandle(payload, presentation.EstimatedMemory.ManagedBytes);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (activeHandle is not ActiveVideoHandle handle)
            {
                return ValueTask.FromResult(false);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSeek, StringComparison.OrdinalIgnoreCase)
                && update.Parameters != null
                && update.Parameters.TryGetValue("PositionSeconds", out var rawPos)
                && rawPos is double pos)
            {
                handle.UpdateTransport(positionSeconds: pos, speed: null);
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSpeed, StringComparison.OrdinalIgnoreCase)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Speed", out var rawSpeed)
                && rawSpeed is double speed)
            {
                handle.UpdateTransport(positionSeconds: null, speed: speed);
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(false);
        }
    }
}
