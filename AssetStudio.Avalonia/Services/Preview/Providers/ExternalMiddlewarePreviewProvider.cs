#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Modding;
using AssetStudio.Multimedia;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class ExternalMiddlewarePreviewPayload : IDisposable
    {
        private readonly OwnedResourceScope _ownedResources = new();
        private int _disposed;

        public ExternalMiddlewarePreviewPayload(
            string moduleId,
            string formatId,
            string formatDisplayName,
            ExternalResourceKind resourceKind,
            ExternalResourceDescriptor? resource,
            Format2DAssetSummary? format2DSummary,
            TextAssetFormatDetectionResult? binaryDetection,
            OwnedBufferLease? playableAudioLease,
            OwnedBufferLease? playableVideoLease,
            string? playableMediaExtension,
            int sampleRate,
            int channels,
            int bitsPerSample,
            double durationSeconds,
            bool isEncrypted,
            ExternalProtectionStatus protectionStatus,
            string formattedInspectionText,
            IEnumerable<IDisposable>? additionalResources = null)
        {
            ModuleId = moduleId;
            FormatId = formatId;
            FormatDisplayName = formatDisplayName;
            ResourceKind = resourceKind;
            Resource = resource;
            Format2DSummary = format2DSummary;
            BinaryDetection = binaryDetection;
            PlayableAudioLease = playableAudioLease;
            PlayableVideoLease = playableVideoLease;
            PlayableMediaExtension = playableMediaExtension;
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            DurationSeconds = durationSeconds;
            IsEncrypted = isEncrypted;
            ProtectionStatus = protectionStatus;
            FormattedInspectionText = formattedInspectionText;

            if (playableAudioLease != null)
            {
                _ownedResources.TryTrack(playableAudioLease);
            }

            if (playableVideoLease != null)
            {
                _ownedResources.TryTrack(playableVideoLease);
            }

            if (additionalResources != null)
            {
                foreach (var res in additionalResources)
                {
                    _ownedResources.TryTrack(res);
                }
            }
        }

        public string ModuleId { get; }
        public string FormatId { get; }
        public string FormatDisplayName { get; }
        public ExternalResourceKind ResourceKind { get; }
        public ExternalResourceDescriptor? Resource { get; }
        public Format2DAssetSummary? Format2DSummary { get; }
        public TextAssetFormatDetectionResult? BinaryDetection { get; }
        public OwnedBufferLease? PlayableAudioLease { get; }
        public OwnedBufferLease? PlayableVideoLease { get; }
        public string? PlayableMediaExtension { get; }
        public string? ExternalFilePath { get; init; }
        public string? PlayableAudioFilePath { get; init; }
        public string? PlayableVideoFilePath { get; init; }
        public bool HasExternalPlayableAudio { get; init; }
        public bool HasExternalPlayableVideo { get; init; }
        public Func<IAudioPcmStream?>? OpenPcmStream { get; init; }
        public bool PreferStreaming { get; init; }
        public IReadOnlyList<ExternalStreamDescriptor> DecodableStreams { get; init; } = Array.Empty<ExternalStreamDescriptor>();
        public int SelectedStreamIndex { get; init; } = -1;
        public string? SelectedStreamId { get; init; }
        internal string? InspectFilePath { get; init; }
        public bool HasPlayableAudio =>
            (OpenPcmStream != null && PreferStreaming)
            || (PlayableAudioLease != null && !PlayableAudioLease.IsDisposed && PlayableAudioLease.Length > 0)
            || (HasExternalPlayableAudio && !string.IsNullOrWhiteSpace(PlayableAudioFilePath ?? ExternalFilePath));
        public bool HasPlayableVideo =>
            (PlayableVideoLease != null && !PlayableVideoLease.IsDisposed && PlayableVideoLease.Length > 0)
            || (HasExternalPlayableVideo && !string.IsNullOrWhiteSpace(PlayableVideoFilePath ?? ExternalFilePath));
        public int SampleRate { get; }
        public int Channels { get; }
        public int BitsPerSample { get; }
        public double DurationSeconds { get; }
        public bool IsEncrypted { get; }
        public ExternalProtectionStatus ProtectionStatus { get; }
        public string FormattedInspectionText { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public byte[]? GetPlayableAudioBytesZeroCopy() => ExtractBytesZeroCopy(PlayableAudioLease);

        public byte[]? GetPlayableVideoBytesZeroCopy() => ExtractBytesZeroCopy(PlayableVideoLease);

        private static byte[]? ExtractBytesZeroCopy(OwnedBufferLease? lease)
        {
            if (lease == null || lease.IsDisposed || lease.Length == 0)
            {
                return null;
            }

            if (MemoryMarshal.TryGetArray(lease.Memory, out var segment)
                && segment.Array != null
                && segment.Offset == 0
                && segment.Count == segment.Array.Length)
            {
                return segment.Array;
            }

            return lease.Span.ToArray();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ownedResources.Dispose();
        }
    }

    public sealed class ExternalMiddlewarePreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.external-middleware";

        private sealed class ActiveExternalMiddlewareHandle : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private readonly ExternalMiddlewarePreviewPayload _initialPayload;
            private int _selectedStreamIndex;
            private PreviewMemorySnapshot _memory;
            private int _disposed;

            public ActiveExternalMiddlewareHandle(
                ExternalMiddlewarePreviewPayload initialPayload,
                PreviewMemorySnapshot memory,
                IPreviewSurfaceHost surfaceHost)
            {
                _initialPayload = initialPayload;
                _selectedStreamIndex = initialPayload.SelectedStreamIndex;
                _memory = memory;
                _surfaceHost = surfaceHost;
            }

            public ExternalMiddlewarePreviewPayload InitialPayload => _initialPayload;
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.ExternalMiddleware;

            public int SelectedStreamIndex
            {
                get { lock (_lock) { return _selectedStreamIndex; } }
            }

            public void UpdateSelection(int streamIndex, PreviewMemorySnapshot memory)
            {
                lock (_lock)
                {
                    if (_disposed == 0)
                    {
                        _selectedStreamIndex = streamIndex;
                        _memory = memory;
                    }
                }
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0 ? PreviewMemorySnapshot.Zero : _memory;
                }
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _disposed, 1);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private static readonly Lazy<ExternalMiddlewareRegistry> SharedDefaultRegistry =
            new(static () => ExternalMiddlewareRegistry.CreateDefault(), LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly HashSet<string> KnownMiddlewareExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".acb",
            ".awb",
            ".hca",
            ".adx",
            ".usm",
            ".cpk",
            ".bnk",
            ".pck",
            ".wem",
            ".fsb",
            ".bank",
            ".skel",
            ".bik",
            ".bk2"
        };

        private readonly ExternalMiddlewareRegistry _middlewareRegistry;

        public ExternalMiddlewarePreviewProvider()
            : this(null)
        {
        }

        public ExternalMiddlewarePreviewProvider(ExternalMiddlewareRegistry? middlewareRegistry)
        {
            _middlewareRegistry = middlewareRegistry ?? SharedDefaultRegistry.Value;
        }

        public ExternalMiddlewareRegistry MiddlewareRegistry => _middlewareRegistry;

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "External Middleware Preview",
            Priority: 110,
            SupportedClassIds: new HashSet<ClassIDType>(),
            PrimarySurface: PreviewSurfaceKind.ExternalMiddleware,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var classId = context.EffectiveClassId;
            bool hasExternalPath = !string.IsNullOrWhiteSpace(context.ExternalSourcePath);
            if (classId is not (ClassIDType.TextAsset or ClassIDType.UnknownType) && !hasExternalPath)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset class is not a TextAsset or external middleware resource.");
            }

            ReadOnlySpan<byte> payload = GetCandidatePayloadSpan(context);
            string nameHint = ResolveNameHint(context);
            string ext = NormalizeEffectiveExtension(nameHint, context.FileExtension);

            // Live2D assets are owned by Live2DPreviewProvider.
            if (Format2DInspector.IsMoc3Header(payload)
                || nameHint.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase)
                || nameHint.EndsWith(".moc3.bytes", StringComparison.OrdinalIgnoreCase)
                || nameHint.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewCapabilityVerdict.Unsupported("Live2D Cubism asset handled by Live2DPreviewProvider.");
            }

            // Bink (.bik / .bk2) video signatures or extensions.
            if (IsBinkHeader(payload, out string binkFormatId)
                || ext.Equals(".bik", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".bk2", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 130,
                    reason: $"Detected Bink video format ({(string.IsNullOrEmpty(binkFormatId) ? ext : binkFormatId)}).");
            }

            // CRIWARE ADX audio stream.
            if ((payload.Length >= CriAdxDecoder.MinimumHeaderSize && CriAdxDecoder.TryParseHeader(payload, out _, out _))
                || ext.Equals(".adx", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 130,
                    reason: "Detected CRIWARE ADX audio stream.");
            }

            // Spine 2D binary (.skel) header or extension.
            if (Format2DInspector.TryProbeSpineBinaryHeader(payload, out _, out _, out _, out _, out _, out _, out _)
                || ext.Equals(".skel", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 135,
                    reason: "Detected Spine 2D binary skeleton (.skel).");
            }

            // Spine 2D or DragonBones JSON schema.
            if (payload.Length > 0
                && LooksLikeJsonObject(payload)
                && Format2DInspector.TryInspectJson2D(
                    payload,
                    string.IsNullOrWhiteSpace(nameHint) ? "skeleton.json" : nameHint,
                    ExternalResourceLimits.Default,
                    out var f2dSummary,
                    out _)
                && f2dSummary != null
                && f2dSummary.FormatKind is AuxiliaryFormatKind.Spine2D or AuxiliaryFormatKind.DragonBones)
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 135,
                    reason: $"Detected {f2dSummary.FormatName}.");
            }

            // Registry-driven detection across CRIWARE, Wwise, FMOD, External Video, and Auxiliary modules.
            var discoveryInput = BuildDiscoveryInput(context, payload, nameHint, ext);
            var detection = _middlewareRegistry.Detect(discoveryInput, out _);
            if (detection != null && detection.IsMatch && IsEligibleMiddlewareDetection(detection, hasExternalPath, ext))
            {
                int specificity = detection.MatchedBySignature ? 130 : 115;
                return PreviewCapabilityVerdict.Supported(
                    specificity: specificity,
                    reason: $"Matched external middleware '{detection.DisplayName}' ({detection.FormatId}) via module '{detection.ModuleId}'.");
            }

            return PreviewCapabilityVerdict.Unsupported("Asset does not match any supported external middleware format.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.Request.AssetObject?.assetsFile?.fileName is { Length: > 0 } fileName)
            {
                return ValueTask.FromResult(new PreviewDependencyBundle(pinnedSourceFiles: new[] { fileName }));
            }

            return ValueTask.FromResult(PreviewDependencyBundle.Empty);
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            return new ValueTask<PreviewDecodedPayload>(
                Task.Run(() => DecodeCore(context, cancellationToken), cancellationToken));
        }

        private PreviewDecodedPayload DecodeCore(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? externalPath = !string.IsNullOrWhiteSpace(context.CapabilityContext.ExternalSourcePath)
                && File.Exists(context.CapabilityContext.ExternalSourcePath)
                ? Path.GetFullPath(context.CapabilityContext.ExternalSourcePath)
                : null;

            byte[]? inMemoryBytes = externalPath == null ? ExtractInMemoryBytes(context) : null;
            string nameHint = ResolveNameHint(context.CapabilityContext);
            string displayName = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : (!string.IsNullOrWhiteSpace(nameHint) ? Path.GetFileName(nameHint) : "External Resource");
            string ext = NormalizeEffectiveExtension(nameHint, context.CapabilityContext.FileExtension);

            var previewDiagnostics = new List<PreviewDiagnostic>();
            var additionalDisposables = new List<IDisposable>();

            try
            {
                if (IsBinkCandidate(inMemoryBytes, externalPath, ext))
                {
                    var binkPayload = DecodeBinkVideo(
                        displayName,
                        nameHint,
                        inMemoryBytes,
                        externalPath,
                        ext,
                        previewDiagnostics);
                    return WrapDecodedPayload(binkPayload, previewDiagnostics);
                }

                if (IsAdxCandidate(inMemoryBytes, externalPath, ext))
                {
                    var adxPayload = DecodeCriAdx(
                        displayName,
                        inMemoryBytes,
                        externalPath,
                        previewDiagnostics,
                        additionalDisposables,
                        cancellationToken);
                    return WrapDecodedPayload(adxPayload, previewDiagnostics);
                }

                if (TryDecodeSpineOrDragonBones(
                        displayName,
                        nameHint,
                        inMemoryBytes,
                        externalPath,
                        ext,
                        previewDiagnostics,
                        out var f2dPayload)
                    && f2dPayload != null)
                {
                    return WrapDecodedPayload(f2dPayload, previewDiagnostics);
                }

                var middlewarePayload = DecodeViaMiddlewareRegistry(
                    displayName,
                    nameHint,
                    ext,
                    externalPath,
                    inMemoryBytes,
                    context.Request.Options,
                    previewDiagnostics,
                    additionalDisposables,
                    cancellationToken);

                return WrapDecodedPayload(middlewarePayload, previewDiagnostics);
            }
            catch
            {
                for (int i = additionalDisposables.Count - 1; i >= 0; i--)
                {
                    try { additionalDisposables[i].Dispose(); } catch { }
                }

                throw;
            }
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Data is not ExternalMiddlewarePreviewPayload payload)
            {
                throw new InvalidOperationException("Decoded external middleware payload was missing.");
            }

            var diagnostics = decoded.Metadata.TryGetValue("Diagnostics", out var rawDiags)
                && rawDiags is IReadOnlyList<PreviewDiagnostic> list
                ? list
                : Array.Empty<PreviewDiagnostic>();

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.ExternalMiddleware,
                data: payload,
                sourceKind: payload.FormatId,
                estimatedMemory: decoded.EstimatedMemory,
                diagnostics: diagnostics,
                ownsData: false));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not ExternalMiddlewarePreviewPayload payload)
            {
                throw new InvalidOperationException("Prepared external middleware payload was missing.");
            }

            var badges = new List<string> { "ExternalMiddleware", payload.FormatDisplayName };
            if (payload.HasPlayableAudio)
            {
                badges.Add("Playable Audio");
            }
            else if (payload.HasPlayableVideo)
            {
                badges.Add("Playable Video");
            }

            if (payload.IsEncrypted || payload.ProtectionStatus != ExternalProtectionStatus.None)
            {
                badges.Add($"Protected ({payload.ProtectionStatus})");
            }

            string title = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : payload.FormatDisplayName;

            string subtitle = BuildSubtitle(payload);

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.ExternalMiddleware,
                ProviderId = Descriptor.ProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.FormattedInspectionText,
                TextContent = payload.FormattedInspectionText,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = payload.FormatId,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ModuleId"] = payload.ModuleId,
                    ["FormatId"] = payload.FormatId,
                    ["FormatDisplayName"] = payload.FormatDisplayName,
                    ["HasPlayableAudio"] = payload.HasPlayableAudio,
                    ["HasPlayableVideo"] = payload.HasPlayableVideo,
                    ["ExternalFilePath"] = payload.ExternalFilePath,
                    ["PlayableAudioFilePath"] = payload.PlayableAudioFilePath,
                    ["PlayableVideoFilePath"] = payload.PlayableVideoFilePath,
                    ["StreamCount"] = payload.Resource?.Streams.Count ?? 0,
                    ["DecodableStreams"] = payload.DecodableStreams,
                    ["DecodableStreamCount"] = payload.DecodableStreams.Count,
                    ["SelectedStreamIndex"] = payload.SelectedStreamIndex,
                    ["SelectedStreamId"] = payload.SelectedStreamId,
                    ["EventCount"] = payload.Resource?.Events.Count ?? 0,
                    ["IsEncrypted"] = payload.IsEncrypted,
                    ["ProtectionStatus"] = payload.ProtectionStatus.ToString()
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
            if (presentation.Payload is ExternalMiddlewarePreviewPayload extPayload)
            {
                return new ActiveExternalMiddlewareHandle(extPayload, presentation.EstimatedMemory, surfaceHost);
            }

            return new DelegatePreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                captureMemory: () => presentation.EstimatedMemory);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (activeHandle is not ActiveExternalMiddlewareHandle handle)
            {
                return false;
            }

            bool isStreamSwitch = string.Equals(update.Kind, PreviewInteractiveUpdate.ArraySlice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(update.Kind, "StreamIndex", StringComparison.OrdinalIgnoreCase)
                || string.Equals(update.Kind, "StreamId", StringComparison.OrdinalIgnoreCase);
            if (!isStreamSwitch)
            {
                return false;
            }

            var basePayload = handle.InitialPayload;
            var resource = basePayload.Resource;
            var decodableStreams = basePayload.DecodableStreams;
            string? inspectFilePath = basePayload.InspectFilePath ?? basePayload.ExternalFilePath;
            if (resource == null || decodableStreams.Count == 0 || string.IsNullOrWhiteSpace(inspectFilePath) || !File.Exists(inspectFilePath))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int targetIndex = ResolveRequestedStreamIndex(update.Parameters, decodableStreams, handle.SelectedStreamIndex);
            if (targetIndex < 0 || targetIndex >= decodableStreams.Count)
            {
                return false;
            }

            var targetStream = decodableStreams[targetIndex];
            string displayName = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : basePayload.FormatDisplayName;

            var updateResult = await Task.Run(() =>
            {
                var diagnostics = new List<PreviewDiagnostic>();
                var decodedAudio = DecodeSelectedMiddlewareStream(
                    resource,
                    targetStream,
                    inspectFilePath,
                    diagnostics,
                    cancellationToken);

                bool hasPlayableAudio = decodedAudio.AudioLease != null
                    || (decodedAudio.OpenPcmStream != null && decodedAudio.PreferStreaming);

                string inspectionText = FormatMiddlewareInspectionReport(
                    displayName,
                    basePayload.ModuleId,
                    basePayload.FormatId,
                    basePayload.FormatDisplayName,
                    basePayload.ResourceKind,
                    detection: null,
                    resource: resource,
                    binaryDetection: basePayload.BinaryDetection,
                    hasPlayableAudio: hasPlayableAudio,
                    hasPlayableVideo: basePayload.HasPlayableVideo,
                    sampleRate: decodedAudio.SampleRate,
                    channels: decodedAudio.Channels,
                    bitsPerSample: decodedAudio.BitsPerSample,
                    durationSeconds: decodedAudio.DurationSeconds,
                    payloadBytes: resource.FileSizeBytes,
                    selectedStream: targetStream,
                    selectedStreamIndex: targetIndex,
                    decodableStreamCount: decodableStreams.Count);

                var nextPayload = new ExternalMiddlewarePreviewPayload(
                    moduleId: basePayload.ModuleId,
                    formatId: basePayload.FormatId,
                    formatDisplayName: basePayload.FormatDisplayName,
                    resourceKind: basePayload.ResourceKind,
                    resource: resource,
                    format2DSummary: basePayload.Format2DSummary,
                    binaryDetection: basePayload.BinaryDetection,
                    playableAudioLease: decodedAudio.AudioLease,
                    playableVideoLease: null,
                    playableMediaExtension: decodedAudio.MediaExtension ?? basePayload.PlayableMediaExtension,
                    sampleRate: decodedAudio.SampleRate,
                    channels: decodedAudio.Channels,
                    bitsPerSample: decodedAudio.BitsPerSample,
                    durationSeconds: decodedAudio.DurationSeconds,
                    isEncrypted: basePayload.IsEncrypted,
                    protectionStatus: basePayload.ProtectionStatus,
                    formattedInspectionText: inspectionText)
                {
                    ExternalFilePath = basePayload.ExternalFilePath,
                    PlayableVideoFilePath = basePayload.PlayableVideoFilePath,
                    HasExternalPlayableVideo = basePayload.HasExternalPlayableVideo,
                    OpenPcmStream = decodedAudio.OpenPcmStream,
                    PreferStreaming = decodedAudio.PreferStreaming,
                    DecodableStreams = decodableStreams,
                    SelectedStreamIndex = targetIndex,
                    SelectedStreamId = targetStream.Id,
                    InspectFilePath = inspectFilePath
                };

                long managedBytes = Encoding.UTF8.GetByteCount(inspectionText) + (decodedAudio.AudioLease?.Length ?? 0);
                return (Payload: nextPayload, Diagnostics: diagnostics, Memory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0));
            }, cancellationToken).ConfigureAwait(false);

            var nextPayload = updateResult.Payload;
            var diagnostics = updateResult.Diagnostics;
            var memory = updateResult.Memory;
            var prepared = new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.ExternalMiddleware,
                data: nextPayload,
                sourceKind: nextPayload.FormatId,
                estimatedMemory: memory,
                diagnostics: diagnostics,
                ownsData: false);

            var presentation = BuildPresentationModel(context, prepared);
            var ownedPresentation = new PreviewPresentationModel
            {
                SurfaceKind = presentation.SurfaceKind,
                ProviderId = presentation.ProviderId,
                Title = presentation.Title,
                Subtitle = presentation.Subtitle,
                MetadataSummary = presentation.MetadataSummary,
                TextContent = presentation.TextContent,
                FromCache = presentation.FromCache,
                SourceKind = presentation.SourceKind,
                MaterialsLoading = presentation.MaterialsLoading,
                Badges = presentation.Badges,
                Diagnostics = diagnostics,
                EstimatedMemory = memory,
                Payload = nextPayload,
                OwnsPayload = true,
                Properties = presentation.Properties
            };

            if (!context.Session.TryAcquireResource(ownedPresentation))
            {
                return false;
            }

            if (diagnostics.Count > 0)
            {
                context.Session.AddDiagnostics(diagnostics);
            }

            handle.UpdateSelection(targetIndex, memory);
            bool presented = await handle.SurfaceHost.PresentAsync(context.Session, ownedPresentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(memory);
            }

            return presented;
        }

        private PreviewDecodedPayload WrapDecodedPayload(
            ExternalMiddlewarePreviewPayload payload,
            List<PreviewDiagnostic> diagnostics)
        {
            long managedBytes = Encoding.UTF8.GetByteCount(payload.FormattedInspectionText)
                + (payload.PlayableAudioLease?.Length ?? 0)
                + (payload.PlayableVideoLease?.Length ?? 0);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Diagnostics"] = diagnostics
            };

            return new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: payload.FormatDisplayName,
                sourceKind: payload.FormatId,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true);
        }

        private ExternalMiddlewarePreviewPayload DecodeViaMiddlewareRegistry(
            string displayName,
            string nameHint,
            string ext,
            string? externalPath,
            byte[]? inMemoryBytes,
            IReadOnlyDictionary<string, object?>? options,
            List<PreviewDiagnostic> diagnostics,
            List<IDisposable> additionalDisposables,
            CancellationToken cancellationToken)
        {
            byte[] bytes = inMemoryBytes ?? Array.Empty<byte>();
            string virtualPath = !string.IsNullOrWhiteSpace(nameHint)
                ? nameHint
                : (displayName + (string.IsNullOrEmpty(ext) ? string.Empty : ext));

            ExternalDiscoveryInput probeInput = externalPath != null
                ? ExternalDiscoveryInput.FromFile(externalPath)
                : new ExternalDiscoveryInput
                {
                    FilePath = virtualPath,
                    RelativePath = virtualPath,
                    Extension = ext,
                    FileSizeBytes = bytes.Length,
                    HeaderSignatureBytes = bytes.Length <= 64 ? bytes : bytes.AsMemory(0, 64)
                };

            var detection = _middlewareRegistry.Detect(probeInput, out var detectDiags);
            AppendExternalDiagnostics(detectDiags, "Decoding", diagnostics);

            ExternalContainerReadResult? readResult = null;
            string? inspectFilePath = externalPath;

            if (externalPath != null)
            {
                readResult = _middlewareRegistry.InspectFile(
                    externalPath,
                    projectRoot: null,
                    limits: ExternalResourceLimits.Default,
                    cancellationToken: cancellationToken);
            }
            else if (bytes.Length > 0)
            {
                // Prefer zero-temp-file in-memory streaming for Wwise modules when available.
                if (detection != null
                    && string.Equals(detection.ModuleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase)
                    && _middlewareRegistry.GetModule(WwiseAudioModule.DefaultModuleId) is WwiseAudioModule wwise)
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    readResult = wwise.ReadContainer(
                        ms,
                        virtualPath,
                        ExternalResourceLimits.Default,
                        keyProfiles: null,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    // Stage in-memory TextAsset bytes into a session-owned temporary file cleaned up on disposal.
                    string safeExt = !string.IsNullOrEmpty(ext) ? ext : ResolveExtensionFromFormatId(detection?.FormatId);
                    var stagedFile = StagedTempFileLease.Create(bytes, safeExt);
                    additionalDisposables.Add(stagedFile);
                    inspectFilePath = stagedFile.FilePath;

                    readResult = _middlewareRegistry.InspectFile(
                        stagedFile.FilePath,
                        projectRoot: null,
                        limits: ExternalResourceLimits.Default,
                        cancellationToken: cancellationToken);
                }
            }

            if (readResult != null)
            {
                AppendExternalDiagnostics(readResult.Diagnostics, "Decoding", diagnostics);
                if (!readResult.Success && !string.IsNullOrWhiteSpace(readResult.ErrorMessage))
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "EXT_MIDDLEWARE_INSPECT_INFO",
                        Severity: PreviewDiagnosticSeverity.Info,
                        Stage: "Decoding",
                        ProviderId: Descriptor.ProviderId,
                        Message: readResult.ErrorMessage));
                }
            }

            var resource = readResult?.Resource;
            string moduleId = resource?.ModuleId ?? detection?.ModuleId ?? "external-middleware";
            string formatId = resource?.FormatId ?? detection?.FormatId ?? "external.unknown";
            string formatDisplayName = resource?.DisplayName ?? detection?.DisplayName ?? "External Middleware Resource";
            ExternalResourceKind kind = resource?.Kind ?? detection?.Kind ?? ExternalResourceKind.Container;
            bool isEncrypted = resource?.IsEncrypted ?? false;
            ExternalProtectionStatus protection = resource?.ProtectionStatus ?? ExternalProtectionStatus.None;

            OwnedBufferLease? playableAudioLease = null;
            Func<IAudioPcmStream?>? openPcmStream = null;
            bool preferStreaming = false;
            OwnedBufferLease? playableVideoLease = null;
            string? playableVideoFilePath = null;
            bool hasExternalPlayableVideo = false;
            string? playableMediaExt = null;
            int sampleRate = 0;
            int channels = 0;
            int bitsPerSample = 0;
            double durationSeconds = 0.0;

            var decodableStreams = resource != null
                ? resource.Streams
                    .Where(static s => s.IsDecodable && !s.IsEncrypted && s.ProtectionStatus == ExternalProtectionStatus.None)
                    .ToArray()
                : Array.Empty<ExternalStreamDescriptor>();
            int selectedStreamIndex = decodableStreams.Length > 0
                ? ResolveRequestedStreamIndex(options, decodableStreams, fallbackIndex: 0)
                : -1;
            ExternalStreamDescriptor? selectedStream = selectedStreamIndex >= 0 && selectedStreamIndex < decodableStreams.Length
                ? decodableStreams[selectedStreamIndex]
                : null;

            if (resource != null && selectedStream != null && !string.IsNullOrWhiteSpace(inspectFilePath) && File.Exists(inspectFilePath))
            {
                var decodedAudio = DecodeSelectedMiddlewareStream(
                    resource,
                    selectedStream,
                    inspectFilePath,
                    diagnostics,
                    cancellationToken);
                playableAudioLease = decodedAudio.AudioLease;
                openPcmStream = decodedAudio.OpenPcmStream;
                preferStreaming = decodedAudio.PreferStreaming;
                playableMediaExt = decodedAudio.MediaExtension;
                sampleRate = decodedAudio.SampleRate;
                channels = decodedAudio.Channels;
                bitsPerSample = decodedAudio.BitsPerSample;
                durationSeconds = decodedAudio.DurationSeconds;
            }

            // Supplement with TextAssetBinaryFormatDetector metadata if available.
            TextAssetFormatDetectionResult? binaryDetection = null;
            if (bytes.Length > 0)
            {
                binaryDetection = TextAssetBinaryFormatDetector.Detect(bytes, displayName, nameHint, inspectArchiveEntries: false);
            }
            else if (externalPath != null && File.Exists(externalPath))
            {
                byte[] headerBytes = probeInput.HeaderSignatureBytes.ToArray();
                if (headerBytes.Length > 0)
                {
                    binaryDetection = TextAssetBinaryFormatDetector.Detect(headerBytes, displayName, nameHint, inspectArchiveEntries: false);
                }
            }

            if (playableVideoLease == null
                && binaryDetection is { MediaKind: TextAssetEmbeddedMediaKind.Video, IsPlayableVideo: true })
            {
                if (externalPath != null)
                {
                    playableVideoFilePath = externalPath;
                    hasExternalPlayableVideo = true;
                    playableMediaExt ??= binaryDetection.RecommendedExtension;
                    if (durationSeconds <= 0)
                    {
                        durationSeconds = binaryDetection.DurationSeconds;
                    }
                }
                else if (bytes.Length > 0)
                {
                    playableVideoLease = OwnedBufferLease.Wrap(bytes);
                    playableMediaExt ??= binaryDetection.RecommendedExtension;
                    if (durationSeconds <= 0)
                    {
                        durationSeconds = binaryDetection.DurationSeconds;
                    }
                }
            }

            string inspectionText = FormatMiddlewareInspectionReport(
                displayName,
                moduleId,
                formatId,
                formatDisplayName,
                kind,
                detection,
                resource,
                binaryDetection,
                playableAudioLease != null || (openPcmStream != null && preferStreaming),
                playableVideoLease != null || hasExternalPlayableVideo,
                sampleRate,
                channels,
                bitsPerSample,
                durationSeconds,
                bytes.Length > 0 ? bytes.Length : (resource?.FileSizeBytes ?? probeInput.FileSizeBytes),
                selectedStream,
                selectedStreamIndex,
                decodableStreams.Length);

            return new ExternalMiddlewarePreviewPayload(
                moduleId: moduleId,
                formatId: formatId,
                formatDisplayName: formatDisplayName,
                resourceKind: kind,
                resource: resource,
                format2DSummary: null,
                binaryDetection: binaryDetection,
                playableAudioLease: playableAudioLease,
                playableVideoLease: playableVideoLease,
                playableMediaExtension: playableMediaExt,
                sampleRate: sampleRate,
                channels: channels,
                bitsPerSample: bitsPerSample,
                durationSeconds: durationSeconds,
                isEncrypted: isEncrypted,
                protectionStatus: protection,
                formattedInspectionText: inspectionText,
                additionalResources: additionalDisposables)
            {
                ExternalFilePath = externalPath,
                PlayableVideoFilePath = playableVideoFilePath,
                HasExternalPlayableVideo = hasExternalPlayableVideo,
                OpenPcmStream = openPcmStream,
                PreferStreaming = preferStreaming,
                DecodableStreams = decodableStreams,
                SelectedStreamIndex = selectedStreamIndex,
                SelectedStreamId = selectedStream?.Id,
                InspectFilePath = inspectFilePath
            };
        }

        private readonly record struct DecodedMiddlewareStreamAudio(
            OwnedBufferLease? AudioLease,
            Func<IAudioPcmStream?>? OpenPcmStream,
            bool PreferStreaming,
            string? MediaExtension,
            int SampleRate,
            int Channels,
            int BitsPerSample,
            double DurationSeconds);

        private DecodedMiddlewareStreamAudio DecodeSelectedMiddlewareStream(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            string inspectFilePath,
            List<PreviewDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(resource.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase)
                && _middlewareRegistry.GetModule(resource.ModuleId)?.AudioDecoder is IExternalStreamingAudioDecoder streamingDecoder)
            {
                var decodeOptions = new ExternalDecodeOptions
                {
                    Limits = ExternalResourceLimits.Default
                };
                var input = ExternalDiscoveryInput.FromFile(inspectFilePath);
                if (streamingDecoder.TryOpenPcmStream(
                        input,
                        stream,
                        decodeOptions,
                        out var probeStream,
                        out var streamDiagnostics,
                        out _,
                        cancellationToken)
                    && probeStream != null)
                {
                    AppendExternalDiagnostics(streamDiagnostics, "Decoding", diagnostics);
                    int sampleRate;
                    int channels;
                    double durationSeconds;
                    using (probeStream)
                    {
                        sampleRate = probeStream.SampleRate > 0 ? probeStream.SampleRate : stream.SampleRate;
                        channels = probeStream.Channels > 0 ? probeStream.Channels : stream.Channels;
                        durationSeconds = probeStream.TotalFrames > 0 && probeStream.SampleRate > 0
                            ? probeStream.TotalFrames / (double)probeStream.SampleRate
                            : stream.DurationSeconds;
                    }

                    int bitsPerSample = stream.BitsPerSample > 0 ? stream.BitsPerSample : 16;
                    Func<IAudioPcmStream?> openPcmStream = () =>
                    {
                        if (!File.Exists(inspectFilePath))
                        {
                            return null;
                        }

                        var streamInput = ExternalDiscoveryInput.FromFile(inspectFilePath);
                        return streamingDecoder.TryOpenPcmStream(
                            streamInput,
                            stream,
                            decodeOptions,
                            out var opened,
                            out _,
                            out _)
                            ? opened
                            : null;
                    };

                    return new DecodedMiddlewareStreamAudio(
                        AudioLease: null,
                        OpenPcmStream: openPcmStream,
                        PreferStreaming: true,
                        MediaExtension: ".wav",
                        SampleRate: sampleRate,
                        Channels: channels,
                        BitsPerSample: bitsPerSample,
                        DurationSeconds: durationSeconds);
                }

                AppendExternalDiagnostics(streamDiagnostics, "Decoding", diagnostics);
            }

            var previewOptions = new ExternalPreviewOptions
            {
                Limits = ExternalResourceLimits.Default
            };

            ExternalPreviewResult? audioPreview;
            if (string.Equals(resource.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase)
                && _middlewareRegistry.GetModule(ExternalVideoModule.DefaultModuleId) is ExternalVideoModule videoMod
                && ExternalVideoModule.SupportsUsmAudioPreview(resource, stream))
            {
                audioPreview = videoMod.CreateUsmAudioPreview(
                    ExternalDiscoveryInput.FromFile(inspectFilePath),
                    stream,
                    previewOptions,
                    cancellationToken);
            }
            else
            {
                audioPreview = _middlewareRegistry.CreatePreview(
                    resource,
                    stream,
                    previewOptions,
                    cancellationToken);
            }

            if (audioPreview != null)
            {
                AppendExternalDiagnostics(audioPreview.Diagnostics, "Decoding", diagnostics);
                if (audioPreview.Success && audioPreview.WavBytes is { Length: > 0 })
                {
                    var audioLease = OwnedBufferLease.Wrap(audioPreview.WavBytes);
                    string mediaExt = IsOggHeader(audioPreview.WavBytes) ? ".ogg" : ".wav";
                    double dur = audioPreview.OriginalDurationSeconds > 0
                        ? audioPreview.OriginalDurationSeconds
                        : audioPreview.PreviewDurationSeconds;
                    return new DecodedMiddlewareStreamAudio(
                        audioLease,
                        OpenPcmStream: null,
                        PreferStreaming: false,
                        mediaExt,
                        audioPreview.SampleRate,
                        audioPreview.Channels,
                        audioPreview.BitsPerSample,
                        dur);
                }
            }

            return default;
        }

        private static int ResolveRequestedStreamIndex(
            IReadOnlyDictionary<string, object?>? parameters,
            IReadOnlyList<ExternalStreamDescriptor> decodableStreams,
            int fallbackIndex)
        {
            if (decodableStreams.Count == 0)
            {
                return -1;
            }

            if (parameters != null && parameters.Count > 0)
            {
                if (parameters.TryGetValue("StreamId", out var rawId) && rawId is string idStr && !string.IsNullOrWhiteSpace(idStr))
                {
                    for (int i = 0; i < decodableStreams.Count; i++)
                    {
                        if (string.Equals(decodableStreams[i].Id, idStr, StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }
                }

                if (PreviewProviderSupport.TryReadIntParameter(parameters, out var numeric, "StreamIndex", "ArraySlice", "Slice", "Index"))
                {
                    return Math.Clamp(numeric, 0, decodableStreams.Count - 1);
                }
            }

            return Math.Clamp(fallbackIndex, 0, decodableStreams.Count - 1);
        }

        private ExternalMiddlewarePreviewPayload DecodeBinkVideo(
            string displayName,
            string nameHint,
            byte[]? inMemoryBytes,
            string? externalPath,
            string ext,
            List<PreviewDiagnostic> diagnostics)
        {
            byte[] probeBytes;
            long payloadSizeBytes;
            OwnedBufferLease? videoLease = null;
            string? videoFilePath = null;
            bool hasExternalVideo = false;

            if (externalPath != null && File.Exists(externalPath))
            {
                var fileProbe = ExternalDiscoveryInput.FromFile(externalPath, maxHeaderBytes: 64);
                probeBytes = fileProbe.HeaderSignatureBytes.ToArray();
                payloadSizeBytes = fileProbe.FileSizeBytes;
                videoFilePath = externalPath;
                hasExternalVideo = payloadSizeBytes > 0;
            }
            else
            {
                byte[] bytes = inMemoryBytes ?? Array.Empty<byte>();
                probeBytes = bytes;
                payloadSizeBytes = bytes.LongLength;
                videoLease = bytes.Length > 0 ? OwnedBufferLease.Wrap(bytes) : null;
            }

            var detection = TextAssetBinaryFormatDetector.Detect(probeBytes, displayName, nameHint, inspectArchiveEntries: false);
            bool isBink2 = (probeBytes.Length >= 3 && probeBytes[0] == (byte)'K' && probeBytes[1] == (byte)'B' && probeBytes[2] == (byte)'2')
                || ext.Equals(".bk2", StringComparison.OrdinalIgnoreCase);

            string formatId = isBink2 ? "bink.bk2" : "bink.bik";
            string formatName = isBink2 ? "RAD Game Tools Bink 2 Video (.bk2)" : "RAD Game Tools Bink Video (.bik)";
            string recExt = isBink2 ? ".bk2" : ".bik";

            var sb = new StringBuilder(512);
            sb.AppendLine($"External Video: {displayName}");
            sb.AppendLine($"Format: {formatName} ({formatId})");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Payload Size: {payloadSizeBytes:N0} byte(s)"));
            if (externalPath != null)
            {
                sb.AppendLine($"Source Path: {externalPath} (streaming from disk)");
            }

            if (detection.Width > 0 && detection.Height > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Resolution: {detection.Width}x{detection.Height}"));
            }

            if (detection.FrameRate > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Frame Rate: {detection.FrameRate:F2} FPS"));
            }

            if (detection.TotalFrames > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Total Frames: {detection.TotalFrames:N0}"));
            }

            if (detection.DurationSeconds > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Duration: {detection.DurationSeconds:F2}s"));
            }

            if (!string.IsNullOrWhiteSpace(detection.VideoCodec))
            {
                sb.AppendLine($"Video Codec: {detection.VideoCodec}");
            }

            if (!string.IsNullOrWhiteSpace(detection.SummaryText))
            {
                sb.AppendLine();
                sb.AppendLine(detection.SummaryText);
            }

            diagnostics.Add(new PreviewDiagnostic(
                Code: "EXT_BINK_VIDEO_INSPECTED",
                Severity: PreviewDiagnosticSeverity.Info,
                Stage: "Decoding",
                ProviderId: Descriptor.ProviderId,
                Message: $"Inspected {formatName} container for '{displayName}'."));

            return new ExternalMiddlewarePreviewPayload(
                moduleId: ExternalVideoModule.DefaultModuleId,
                formatId: formatId,
                formatDisplayName: formatName,
                resourceKind: ExternalResourceKind.Container,
                resource: null,
                format2DSummary: null,
                binaryDetection: detection,
                playableAudioLease: null,
                playableVideoLease: videoLease,
                playableMediaExtension: recExt,
                sampleRate: detection.SampleRate,
                channels: detection.Channels,
                bitsPerSample: detection.BitsPerSample,
                durationSeconds: detection.DurationSeconds,
                isEncrypted: false,
                protectionStatus: ExternalProtectionStatus.None,
                formattedInspectionText: sb.ToString().TrimEnd())
            {
                ExternalFilePath = externalPath,
                PlayableVideoFilePath = videoFilePath,
                HasExternalPlayableVideo = hasExternalVideo
            };
        }

        private ExternalMiddlewarePreviewPayload DecodeCriAdx(
            string displayName,
            byte[]? inMemoryBytes,
            string? externalPath,
            List<PreviewDiagnostic> diagnostics,
            List<IDisposable> additionalDisposables,
            CancellationToken cancellationToken)
        {
            CriAdxHeader? adxHeader;
            string? headerDiag;
            bool headerOk;
            long payloadSizeBytes;
            OwnedBufferLease? audioLease = null;
            string? playableAudioFilePath = null;
            bool hasExternalAudio = false;
            string? mediaExt = null;
            long decodedWavLength = 0;

            if (externalPath != null && File.Exists(externalPath))
            {
                using var fs = new FileStream(externalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                payloadSizeBytes = fs.Length;
                headerOk = CriAdxDecoder.TryParseHeader(fs, out adxHeader, out headerDiag);
                if (headerOk && adxHeader != null && !adxHeader.IsEncrypted)
                {
                    fs.Position = 0;
                    var stagedWav = StagedTempFileLease.CreateEmpty(".wav");
                    try
                    {
                        CriAdxStreamDecodeResult streamDecoded;
                        using (var outFs = new FileStream(stagedWav.FilePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            streamDecoded = CriAdxDecoder.DecodeToStream(
                                fs,
                                outFs,
                                maxDurationSeconds: null,
                                maxOutputBytes: null,
                                cancellationToken: cancellationToken);
                            decodedWavLength = outFs.Length;
                        }

                        if (streamDecoded.Success && decodedWavLength > 0)
                        {
                            additionalDisposables.Add(stagedWav);
                            playableAudioFilePath = stagedWav.FilePath;
                            hasExternalAudio = true;
                            mediaExt = ".wav";
                        }
                        else
                        {
                            stagedWav.Dispose();
                            if (!string.IsNullOrWhiteSpace(streamDecoded.Diagnostic))
                            {
                                diagnostics.Add(new PreviewDiagnostic(
                                    Code: "CRI_ADX_DECODE_INFO",
                                    Severity: PreviewDiagnosticSeverity.Warning,
                                    Stage: "Decoding",
                                    ProviderId: Descriptor.ProviderId,
                                    Message: streamDecoded.Diagnostic));
                            }
                        }
                    }
                    catch
                    {
                        stagedWav.Dispose();
                        throw;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(headerDiag))
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "CRI_ADX_HEADER_INFO",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "Decoding",
                        ProviderId: Descriptor.ProviderId,
                        Message: headerDiag));
                }
            }
            else
            {
                byte[] bytes = inMemoryBytes ?? Array.Empty<byte>();
                payloadSizeBytes = bytes.LongLength;
                headerOk = CriAdxDecoder.TryParseHeader(bytes, out adxHeader, out headerDiag);
                if (headerOk && adxHeader != null && !adxHeader.IsEncrypted)
                {
                    var decoded = CriAdxDecoder.DecodeToWav(bytes, maxDurationSeconds: null, maxOutputBytes: null);
                    if (decoded.Success && decoded.WavBytes is { Length: > 0 })
                    {
                        audioLease = OwnedBufferLease.Wrap(decoded.WavBytes);
                        decodedWavLength = audioLease.Length;
                        mediaExt = ".wav";
                    }
                    else if (!string.IsNullOrWhiteSpace(decoded.Diagnostic))
                    {
                        diagnostics.Add(new PreviewDiagnostic(
                            Code: "CRI_ADX_DECODE_INFO",
                            Severity: PreviewDiagnosticSeverity.Warning,
                            Stage: "Decoding",
                            ProviderId: Descriptor.ProviderId,
                            Message: decoded.Diagnostic));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(headerDiag))
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "CRI_ADX_HEADER_INFO",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "Decoding",
                        ProviderId: Descriptor.ProviderId,
                        Message: headerDiag));
                }
            }

            int sampleRate = adxHeader?.SampleRate ?? 0;
            int channels = adxHeader?.ChannelCount ?? 0;
            double duration = adxHeader != null && adxHeader.SampleRate > 0
                ? (double)adxHeader.TotalSamples / adxHeader.SampleRate
                : 0.0;
            bool isEncrypted = adxHeader?.IsEncrypted ?? false;
            var protection = isEncrypted ? ExternalProtectionStatus.Encrypted : ExternalProtectionStatus.None;

            var sb = new StringBuilder(256);
            sb.AppendLine($"CRIWARE ADX Audio: {displayName}");
            sb.AppendLine($"Format: CRIWARE ADX (criware.adx)");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Payload Size: {payloadSizeBytes:N0} byte(s)"));
            if (adxHeader != null)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Channels: {adxHeader.ChannelCount} | Sample Rate: {adxHeader.SampleRate} Hz | Samples: {adxHeader.TotalSamples:N0}"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Duration: {duration:F2}s | Encoding Type: {adxHeader.EncodingType}"));
                if (adxHeader.HasLoop)
                {
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Loop Range: {adxHeader.LoopStartSample:N0} .. {adxHeader.LoopEndSample:N0}"));
                }

                if (adxHeader.IsEncrypted)
                {
                    sb.AppendLine("Protection: Encrypted ADX stream (decryption skipped to respect content protection).");
                }
            }

            if (decodedWavLength > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Decoded WAV Preview Ready: {decodedWavLength:N0} byte(s)"));
            }

            return new ExternalMiddlewarePreviewPayload(
                moduleId: CriwareAudioModule.DefaultModuleId,
                formatId: "criware.adx",
                formatDisplayName: "CRIWARE ADX Audio (.adx)",
                resourceKind: ExternalResourceKind.AudioStream,
                resource: null,
                format2DSummary: null,
                binaryDetection: null,
                playableAudioLease: audioLease,
                playableVideoLease: null,
                playableMediaExtension: mediaExt,
                sampleRate: sampleRate,
                channels: channels,
                bitsPerSample: 16,
                durationSeconds: duration,
                isEncrypted: isEncrypted,
                protectionStatus: protection,
                formattedInspectionText: sb.ToString().TrimEnd(),
                additionalResources: additionalDisposables)
            {
                ExternalFilePath = externalPath,
                PlayableAudioFilePath = playableAudioFilePath,
                HasExternalPlayableAudio = hasExternalAudio
            };
        }

        private bool TryDecodeSpineOrDragonBones(
            string displayName,
            string nameHint,
            byte[]? inMemoryBytes,
            string? externalPath,
            string ext,
            List<PreviewDiagnostic> diagnostics,
            out ExternalMiddlewarePreviewPayload? payload)
        {
            payload = null;
            byte[] bytes;
            if (inMemoryBytes != null)
            {
                bytes = inMemoryBytes;
            }
            else if (externalPath != null && File.Exists(externalPath))
            {
                // Probe only the header before reading from disk so multi-GB media containers are never read into RAM.
                var headerProbe = ExternalDiscoveryInput.FromFile(externalPath, maxHeaderBytes: 64);
                var headerSpan = headerProbe.HeaderSignatureBytes.Span;
                bool candidate = ext.Equals(".skel", StringComparison.OrdinalIgnoreCase)
                    || Format2DInspector.TryProbeSpineBinaryHeader(headerSpan, out _, out _, out _, out _, out _, out _, out _)
                    || LooksLikeJsonObject(headerSpan);
                if (!candidate)
                {
                    return false;
                }

                bytes = File.ReadAllBytes(externalPath);
            }
            else
            {
                bytes = Array.Empty<byte>();
            }

            if (bytes.Length == 0)
            {
                return false;
            }

            string fileName = string.IsNullOrWhiteSpace(nameHint) ? displayName : nameHint;
            Format2DAssetSummary? summary = null;
            string? formatId = null;

            if (Format2DInspector.TryProbeSpineBinaryHeader(bytes, out _, out _, out _, out _, out _, out _, out _)
                || ext.Equals(".skel", StringComparison.OrdinalIgnoreCase))
            {
                if (Format2DInspector.TryInspectSpineBinary(bytes, fileName, ExternalResourceLimits.Default, out summary, out var err)
                    && summary != null)
                {
                    formatId = AuxiliaryDataModule.SpineBinaryFormatId;
                }
                else if (ext.Equals(".skel", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "SPINE_BINARY_PARSE_WARN",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "Decoding",
                        ProviderId: Descriptor.ProviderId,
                        Message: err ?? "Could not inspect Spine .skel header."));
                    return false;
                }
            }
            else if (LooksLikeJsonObject(bytes)
                && Format2DInspector.TryInspectJson2D(bytes, fileName, ExternalResourceLimits.Default, out var jsonSummary, out _)
                && jsonSummary != null
                && jsonSummary.FormatKind is AuxiliaryFormatKind.Spine2D or AuxiliaryFormatKind.DragonBones)
            {
                summary = jsonSummary;
                formatId = jsonSummary.FormatKind == AuxiliaryFormatKind.Spine2D
                    ? AuxiliaryDataModule.SpineJsonFormatId
                    : AuxiliaryDataModule.DragonBonesFormatId;
            }

            if (summary == null || string.IsNullOrEmpty(formatId))
            {
                return false;
            }

            AppendExternalDiagnostics(summary.Diagnostics, "Decoding", diagnostics);

            var sb = new StringBuilder(512);
            sb.AppendLine($"{summary.FormatName}: {displayName}");
            if (!string.IsNullOrWhiteSpace(summary.RuntimeVersion))
            {
                sb.AppendLine($"Runtime Version: {summary.RuntimeVersion}");
            }

            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Skeleton Structure: {summary.BoneCount:N0} bone(s) | {summary.SlotCount:N0} slot(s) | {summary.SkinCount:N0} skin(s) | {summary.AnimationCount:N0} animation(s)"));

            if (summary.Metadata.Count > 0)
            {
                sb.AppendLine("Metadata:");
                foreach (var kv in summary.Metadata.OrderBy(static k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"  {kv.Key}: {kv.Value}");
                }
            }

            if (summary.TextureReferences.Count > 0)
            {
                sb.AppendLine("Texture References:");
                for (int i = 0; i < summary.TextureReferences.Count; i++)
                {
                    sb.AppendLine($"  - {summary.TextureReferences[i]}");
                }
            }

            if (summary.CompanionReferences.Count > 0)
            {
                sb.AppendLine("Companion References:");
                for (int i = 0; i < summary.CompanionReferences.Count; i++)
                {
                    sb.AppendLine($"  - {summary.CompanionReferences[i]}");
                }
            }

            if (summary.BinaryPreservation != null)
            {
                sb.AppendLine($"Binary Preserved: yes | Size: {summary.BinaryPreservation.SizeBytes:N0} byte(s) | SHA-256: {summary.BinaryPreservation.Sha256Hex}");
            }

            payload = new ExternalMiddlewarePreviewPayload(
                moduleId: AuxiliaryDataModule.DefaultModuleId,
                formatId: formatId,
                formatDisplayName: summary.FormatName,
                resourceKind: ExternalResourceKind.Other,
                resource: null,
                format2DSummary: summary,
                binaryDetection: null,
                playableAudioLease: null,
                playableVideoLease: null,
                playableMediaExtension: null,
                sampleRate: 0,
                channels: 0,
                bitsPerSample: 0,
                durationSeconds: 0.0,
                isEncrypted: false,
                protectionStatus: ExternalProtectionStatus.None,
                formattedInspectionText: sb.ToString().TrimEnd())
            {
                ExternalFilePath = externalPath
            };
            return true;
        }

        private static string FormatMiddlewareInspectionReport(
            string displayName,
            string moduleId,
            string formatId,
            string formatDisplayName,
            ExternalResourceKind kind,
            ExternalDetectionResult? detection,
            ExternalResourceDescriptor? resource,
            TextAssetFormatDetectionResult? binaryDetection,
            bool hasPlayableAudio,
            bool hasPlayableVideo,
            int sampleRate,
            int channels,
            int bitsPerSample,
            double durationSeconds,
            long payloadBytes,
            ExternalStreamDescriptor? selectedStream = null,
            int selectedStreamIndex = -1,
            int decodableStreamCount = 0)
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine($"External Middleware Resource: {displayName}");
            sb.AppendLine($"Format: {formatDisplayName} ({formatId})");
            sb.AppendLine($"Module: {moduleId} | Kind: {kind} | Size: {payloadBytes:N0} byte(s)");

            if (detection is { Evidence.Count: > 0 })
            {
                sb.AppendLine("Detection Evidence: " + string.Join(", ", detection.Evidence));
            }

            if (resource != null)
            {
                if (resource.IsEncrypted || resource.ProtectionStatus != ExternalProtectionStatus.None)
                {
                    sb.AppendLine($"Protection Status: {resource.ProtectionStatus} (encrypted={resource.IsEncrypted})");
                }

                if (resource.Metadata.Count > 0)
                {
                    sb.AppendLine("Container Metadata:");
                    foreach (var kv in resource.Metadata.OrderBy(static k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"  {kv.Key}: {kv.Value}");
                    }
                }

                if (resource.Streams.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Streams ({resource.Streams.Count:N0}):"));
                    for (int i = 0; i < resource.Streams.Count; i++)
                    {
                        var st = resource.Streams[i];
                        string protectionNote = st.IsEncrypted || st.ProtectionStatus != ExternalProtectionStatus.None
                            ? $" [Protected: {st.ProtectionStatus}]"
                            : (st.IsDecodable ? " [Decodable]" : $" [Inspect-Only: {st.UnsupportedReason ?? "unsupported codec"}]");
                        sb.AppendLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"  - {st.Name} (id={st.Id}, codec={st.Codec}, {st.Channels}ch, {st.SampleRate}Hz, {st.DurationSeconds:F2}s, {st.SizeBytes:N0} bytes){protectionNote}"));
                    }
                }

                if (resource.Events.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Events ({resource.Events.Count:N0}):"));
                    for (int i = 0; i < resource.Events.Count; i++)
                    {
                        var ev = resource.Events[i];
                        sb.AppendLine($"  - {ev.Name} (id={ev.Id}{(string.IsNullOrWhiteSpace(ev.Path) ? string.Empty : $", path={ev.Path}")})");
                    }
                }

                if (resource.CompanionPaths.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Companion Files:");
                    for (int i = 0; i < resource.CompanionPaths.Count; i++)
                    {
                        sb.AppendLine($"  - {resource.CompanionPaths[i]}");
                    }
                }
            }
            else if (binaryDetection != null && !string.IsNullOrWhiteSpace(binaryDetection.SummaryText))
            {
                sb.AppendLine();
                sb.AppendLine(binaryDetection.SummaryText);
            }

            if (hasPlayableAudio)
            {
                sb.AppendLine();
                string streamLabel = selectedStream != null && decodableStreamCount > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" (Stream {selectedStreamIndex + 1}/{decodableStreamCount}: {selectedStream.Name})")
                    : string.Empty;
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Audio Preview Ready{streamLabel}: {channels}ch | {sampleRate} Hz | {bitsPerSample}-bit | {durationSeconds:F2}s"));
            }
            else if (hasPlayableVideo)
            {
                sb.AppendLine();
                sb.AppendLine("Video Preview Ready: Container stream prepared for playback.");
            }

            return sb.ToString().TrimEnd();
        }

        private void AppendExternalDiagnostics(
            IReadOnlyList<ExternalDiagnostic>? source,
            string stage,
            List<PreviewDiagnostic> target)
        {
            if (source == null || source.Count == 0)
            {
                return;
            }

            for (int i = 0; i < source.Count; i++)
            {
                var d = source[i];
                var severity = d.Severity switch
                {
                    ExternalDiagnosticSeverity.Error => PreviewDiagnosticSeverity.Error,
                    ExternalDiagnosticSeverity.Warning or ExternalDiagnosticSeverity.Loss => PreviewDiagnosticSeverity.Warning,
                    _ => PreviewDiagnosticSeverity.Info
                };
                target.Add(new PreviewDiagnostic(d.Code, severity, stage, Descriptor.ProviderId, d.Message, d.Context));
            }
        }

        private static string BuildSubtitle(ExternalMiddlewarePreviewPayload payload)
        {
            if (payload.Format2DSummary != null)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{payload.FormatDisplayName} | {payload.Format2DSummary.BoneCount} bones | {payload.Format2DSummary.SlotCount} slots | {payload.Format2DSummary.AnimationCount} anims");
            }

            if (payload.Resource != null)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{payload.FormatDisplayName} | {payload.Resource.Streams.Count} stream(s) | {payload.Resource.Events.Count} event(s)");
            }

            if (payload.HasPlayableAudio)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{payload.FormatDisplayName} | {payload.Channels}ch {payload.SampleRate}Hz");
            }

            return payload.FormatDisplayName;
        }

        private static bool IsEligibleMiddlewareDetection(
            ExternalDetectionResult detection,
            bool hasExternalPath,
            string ext)
        {
            if (string.Equals(detection.FormatId, AuxiliaryDataModule.UnknownBinaryFormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.FormatId, AuxiliaryDataModule.Live2DMoc3FormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.FormatId, AuxiliaryDataModule.Live2DModel3FormatId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (hasExternalPath)
            {
                return true;
            }

            // For Unity TextAssets, only route middleware containers (CRIWARE/Wwise/FMOD/USM/Spine/DragonBones)
            // rather than generic JSON/CSV/MP4/WebM files that belong to TextAssetPreviewProvider.
            if (string.Equals(detection.ModuleId, CriwareAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.ModuleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.ModuleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(detection.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.FormatId, AuxiliaryDataModule.SpineBinaryFormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.FormatId, AuxiliaryDataModule.SpineJsonFormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detection.FormatId, AuxiliaryDataModule.DragonBonesFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return KnownMiddlewareExtensions.Contains(ext);
        }

        private static ExternalDiscoveryInput BuildDiscoveryInput(
            PreviewCapabilityContext context,
            ReadOnlySpan<byte> payload,
            string nameHint,
            string ext)
        {
            if (!string.IsNullOrWhiteSpace(context.ExternalSourcePath) && File.Exists(context.ExternalSourcePath))
            {
                return ExternalDiscoveryInput.FromFile(context.ExternalSourcePath);
            }

            int probeLen = Math.Min(payload.Length, ExternalDiscoveryInput.DefaultHeaderProbeBytes);
            byte[] header = probeLen > 0 ? payload.Slice(0, probeLen).ToArray() : Array.Empty<byte>();
            string virtualPath = !string.IsNullOrWhiteSpace(nameHint) ? nameHint : ("asset" + ext);

            return new ExternalDiscoveryInput
            {
                FilePath = virtualPath,
                RelativePath = virtualPath,
                Extension = ext,
                FileSizeBytes = payload.Length,
                HeaderSignatureBytes = header
            };
        }

        private static ReadOnlySpan<byte> GetCandidatePayloadSpan(PreviewCapabilityContext context)
        {
            if (context.AssetObject is TextAsset ta && ta.m_Script is { Length: > 0 })
            {
                return ta.m_Script;
            }

            if (!context.HeaderBytes.IsEmpty)
            {
                return context.HeaderBytes.Span;
            }

            return ReadOnlySpan<byte>.Empty;
        }

        private static byte[] ExtractInMemoryBytes(PreviewPipelineContext context)
        {
            if (context.Request.AssetObject is TextAsset ta && ta.m_Script != null)
            {
                return ta.m_Script;
            }

            if (!context.CapabilityContext.HeaderBytes.IsEmpty)
            {
                return context.CapabilityContext.HeaderBytes.ToArray();
            }

            if (context.Request.AssetObject != null)
            {
                try
                {
                    return context.Request.AssetObject.GetRawData() ?? Array.Empty<byte>();
                }
                catch
                {
                }
            }

            return Array.Empty<byte>();
        }

        private static string ResolveNameHint(PreviewCapabilityContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.ExternalSourcePath))
            {
                return context.ExternalSourcePath;
            }

            if (!string.IsNullOrWhiteSpace(context.Identity.ContainerPath))
            {
                return context.Identity.ContainerPath;
            }

            if (!string.IsNullOrWhiteSpace(context.AssetItem?.Container))
            {
                return context.AssetItem.Container;
            }

            if (!string.IsNullOrWhiteSpace(context.Identity.DisplayName))
            {
                return context.Identity.DisplayName;
            }

            return context.FileExtension ?? string.Empty;
        }

        private static string NormalizeEffectiveExtension(string nameHint, string? explicitExtension)
        {
            if (!string.IsNullOrWhiteSpace(explicitExtension))
            {
                return ExternalDiscoveryInput.NormalizeExtension(explicitExtension);
            }

            if (string.IsNullOrWhiteSpace(nameHint))
            {
                return string.Empty;
            }

            // Handle Unity TextAsset naming patterns like "bank.bnk.bytes" or "hero.skel.bytes".
            string trimmed = nameHint.Trim();
            if (trimmed.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 6)
            {
                string withoutBytes = trimmed[..^6];
                string innerExt = ExternalDiscoveryInput.NormalizeExtension(withoutBytes);
                if (!string.IsNullOrEmpty(innerExt))
                {
                    return innerExt;
                }
            }

            if (trimmed.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
            {
                string withoutTxt = trimmed[..^4];
                string innerExt = ExternalDiscoveryInput.NormalizeExtension(withoutTxt);
                if (!string.IsNullOrEmpty(innerExt))
                {
                    return innerExt;
                }
            }

            return ExternalDiscoveryInput.NormalizeExtension(trimmed);
        }

        private static bool IsBinkHeader(ReadOnlySpan<byte> data, out string formatId)
        {
            formatId = string.Empty;
            if (data.Length < 4)
            {
                return false;
            }

            if (data[0] == (byte)'B' && data[1] == (byte)'I' && data[2] == (byte)'K'
                && data[3] is (byte)'b' or (byte)'d' or (byte)'f' or (byte)'g' or (byte)'h' or (byte)'i' or (byte)'k')
            {
                formatId = "bink.bik";
                return true;
            }

            if (data[0] == (byte)'K' && data[1] == (byte)'B' && data[2] == (byte)'2'
                && data[3] >= (byte)'a' && data[3] <= (byte)'z')
            {
                formatId = "bink.bk2";
                return true;
            }

            return false;
        }

        private static bool IsBinkCandidate(byte[]? inMemoryBytes, string? externalPath, string ext)
        {
            if (ext.Equals(".bik", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bk2", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (inMemoryBytes is { Length: >= 4 } && IsBinkHeader(inMemoryBytes, out _))
            {
                return true;
            }

            if (externalPath != null && File.Exists(externalPath))
            {
                var input = ExternalDiscoveryInput.FromFile(externalPath, maxHeaderBytes: 16);
                return IsBinkHeader(input.HeaderSignatureBytes.Span, out _);
            }

            return false;
        }

        private static bool IsAdxCandidate(byte[]? inMemoryBytes, string? externalPath, string ext)
        {
            if (ext.Equals(".adx", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (inMemoryBytes is { Length: >= CriAdxDecoder.MinimumHeaderSize }
                && CriAdxDecoder.TryParseHeader(inMemoryBytes, out _, out _))
            {
                return true;
            }

            if (externalPath != null && File.Exists(externalPath))
            {
                using var fs = new FileStream(externalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return CriAdxDecoder.TryParseHeader(fs, out _, out _);
            }

            return false;
        }

        private static bool LooksLikeJsonObject(ReadOnlySpan<byte> data)
        {
            int i = 0;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                i = 3;
            }

            while (i < data.Length && (data[i] == (byte)' ' || data[i] == (byte)'\t' || data[i] == (byte)'\r' || data[i] == (byte)'\n'))
            {
                i++;
            }

            return i < data.Length && data[i] == (byte)'{';
        }

        private static bool IsOggHeader(byte[] bytes) =>
            bytes.Length >= 4
            && bytes[0] == (byte)'O'
            && bytes[1] == (byte)'g'
            && bytes[2] == (byte)'g'
            && bytes[3] == (byte)'S';

        private static string ResolveExtensionFromFormatId(string? formatId) =>
            formatId?.ToLowerInvariant() switch
            {
                CriwareAudioModule.AcbFormatId => ".acb",
                CriwareAudioModule.AwbFormatId => ".awb",
                CriwareAudioModule.HcaFormatId => ".hca",
                CriwareAudioModule.CpkFormatId => ".cpk",
                ExternalVideoModule.CriUsmFormatId => ".usm",
                WwiseAudioModule.BnkFormatId => ".bnk",
                WwiseAudioModule.PckFormatId => ".pck",
                WwiseAudioModule.WemFormatId => ".wem",
                FmodAudioModule.BankFormatId => ".bank",
                FmodAudioModule.Fsb5FormatId => ".fsb",
                _ => ".bin"
            };

        private sealed class StagedTempFileLease : IDisposable
        {
            private int _disposed;

            private StagedTempFileLease(string filePath)
            {
                FilePath = filePath;
            }

            public string FilePath { get; }

            public static StagedTempFileLease Create(byte[] bytes, string extension)
            {
                string path = BuildTempPath(extension, requiredBytes: bytes?.LongLength ?? 0L);
                try
                {
                    File.WriteAllBytes(path, bytes!);
                    return new StagedTempFileLease(path);
                }
                catch
                {
                    MediaTempFiles.TryDeleteImmediatelyOrSchedule(path);
                    throw;
                }
            }

            public static StagedTempFileLease CreateEmpty(string extension)
            {
                return new StagedTempFileLease(BuildTempPath(extension, requiredBytes: 0L));
            }

            private static string BuildTempPath(string extension, long requiredBytes)
            {
                string safeExt = string.IsNullOrWhiteSpace(extension)
                    ? ".bin"
                    : (extension.StartsWith('.') ? extension : "." + extension);
                string tempDir = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(
                    requiredBytes: requiredBytes,
                    subFolder: "ExternalMiddleware",
                    requireFreeSpace: requiredBytes > 0L);
                return MediaTempFiles.CreateUniquePath(tempDir, "assetstudio-mw-", safeExt);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                MediaTempFiles.TryDeleteImmediatelyOrSchedule(FilePath);
            }
        }
    }
}
