#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class SdkExtensionPreviewFallbackException : Exception
    {
        public SdkExtensionPreviewFallbackException(
            string pluginId,
            ExtensionOperationStatus status,
            string message)
            : base(message)
        {
            PluginId = pluginId;
            ExtensionStatus = status;
        }

        public string PluginId { get; }
        public ExtensionOperationStatus ExtensionStatus { get; }
    }

    public sealed class SdkExtensionPreviewPayload : IDisposable
    {
        private readonly OwnedResourceScope _ownedResources = new();
        private readonly OwnedBufferLease? _sourceFrameLease;
        private int _disposed;

        public SdkExtensionPreviewPayload(
            string pluginId,
            string pluginName,
            bool isOutOfProcess,
            string mediaType,
            PreviewSurfaceKind targetSurfaceKind,
            int imageWidth,
            int imageHeight,
            SKBitmap? decodedImage,
            string? textContent,
            ExtensionAssetDescriptor matchedDescriptor,
            int rawPayloadByteLength,
            OwnedBufferLease? sourceFrameLease = null,
            IEnumerable<IDisposable>? additionalResources = null)
        {
            PluginId = pluginId;
            PluginName = pluginName;
            IsOutOfProcess = isOutOfProcess;
            MediaType = mediaType;
            TargetSurfaceKind = targetSurfaceKind;
            ImageWidth = imageWidth;
            ImageHeight = imageHeight;
            DecodedImage = decodedImage;
            TextContent = textContent;
            MatchedDescriptor = matchedDescriptor;
            RawPayloadByteLength = rawPayloadByteLength;
            _sourceFrameLease = sourceFrameLease;

            if (decodedImage != null)
            {
                _ownedResources.TryTrack(decodedImage);
            }

            if (additionalResources != null)
            {
                foreach (var resource in additionalResources)
                {
                    _ownedResources.TryTrack(resource);
                }
            }
        }

        public string PluginId { get; }
        public string PluginName { get; }
        public bool IsOutOfProcess { get; }
        public string MediaType { get; }
        public PreviewSurfaceKind TargetSurfaceKind { get; }
        public int ImageWidth { get; }
        public int ImageHeight { get; }
        public SKBitmap? DecodedImage { get; }
        public string? TextContent { get; }
        public ExtensionAssetDescriptor MatchedDescriptor { get; }
        public int RawPayloadByteLength { get; }
        public bool IsFrameLeaseDisposed => _sourceFrameLease?.IsDisposed ?? true;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ownedResources.Dispose();
        }
    }

    public sealed class SdkExtensionPreviewProviderAdapter : IPreviewProvider
    {
        public const string ProviderIdPrefix = "sdk.previewer.";
        public const int DefaultBasePriority = 200;
        public const string FormatIdPropertyKey = "FormatId";

        private readonly PluginRuntimeManager _runtimeManager;
        private readonly string _pluginId;
        private readonly string _pluginName;
        private readonly ExtensionResourceBudget _resourceBudget;
        private readonly IReadOnlyList<ExtensionCapabilityDescriptor> _previewerCapabilities;

        public SdkExtensionPreviewProviderAdapter(
            PluginRuntimeManager runtimeManager,
            PluginRuntimeEntry pluginEntry,
            int? priorityOverride = null,
            ExtensionResourceBudget? resourceBudget = null)
        {
            _runtimeManager = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
            ArgumentNullException.ThrowIfNull(pluginEntry);
            if (string.IsNullOrWhiteSpace(pluginEntry.PluginId))
            {
                throw new ArgumentException("PluginRuntimeEntry.PluginId cannot be null or whitespace.", nameof(pluginEntry));
            }

            _pluginId = pluginEntry.PluginId;
            _pluginName = string.IsNullOrWhiteSpace(pluginEntry.Name) ? pluginEntry.PluginId : pluginEntry.Name;
            _resourceBudget = resourceBudget ?? ExtensionResourceBudget.Default;
            _previewerCapabilities = (pluginEntry.Capabilities ?? Array.Empty<ExtensionCapabilityDescriptor>())
                .Where(static c => c.CapabilityKind == ExtensionCapabilityKind.AssetPreviewer)
                .ToArray();

            int capabilityBonus = _previewerCapabilities.Count > 0
                ? _previewerCapabilities.Max(static c => Math.Max(0, c.Priority))
                : 0;
            int effectivePriority = priorityOverride ?? (DefaultBasePriority + capabilityBonus);

            Descriptor = new PreviewProviderDescriptor(
                ProviderId: BuildProviderId(_pluginId),
                DisplayName: $"{_pluginName} (SDK Previewer)",
                Priority: effectivePriority,
                SupportedClassIds: new HashSet<ClassIDType>(),
                PrimarySurface: PreviewSurfaceKind.ExtensionPlugin,
                IsExternalPlugin: true,
                SupportsIncrementalUpdates: false,
                SupportsSuspension: true,
                FallbackAllowed: true);
        }

        public string PluginId => _pluginId;
        public string PluginName => _pluginName;
        public PreviewProviderDescriptor Descriptor { get; }

        public static string BuildProviderId(string pluginId) =>
            ProviderIdPrefix + pluginId.Trim();

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            if (!TryGetActivePluginEntry(out var liveEntry) || liveEntry == null)
            {
                return PreviewCapabilityVerdict.Unsupported(
                    $"SDK previewer plugin '{_pluginId}' is not active.",
                    fallbackAllowed: true);
            }

            long estimatedPayloadLength = EstimatePayloadLength(context, out var estimateError);
            if (estimateError != null)
            {
                Logger.Warning($"SDK previewer '{_pluginId}' could not stat external source file: {DiagnosticExceptionClassifier.FormatCompactSummary(estimateError)}");
            }
            var candidateDescriptors = BuildCandidateDescriptors(context, estimatedPayloadLength);

            if (liveEntry.Status == PluginRuntimeStatus.Loaded)
            {
                if (!_runtimeManager.Registry.TryGetEntry(_pluginId, out var regEntry)
                    || regEntry?.Instance is not IExtensionAssetPreviewer previewer)
                {
                    return PreviewCapabilityVerdict.Unsupported(
                        $"In-process SDK plugin '{_pluginId}' does not expose IExtensionAssetPreviewer.",
                        fallbackAllowed: true);
                }

                for (int i = 0; i < candidateDescriptors.Count; i++)
                {
                    var candidate = candidateDescriptors[i];
                    try
                    {
                        if (previewer.CanPreview(candidate))
                        {
                            int specificity = ComputeDescriptorSpecificity(candidate, i);
                            return PreviewCapabilityVerdict.Supported(
                                specificity: specificity,
                                reason: $"Matched in-process SDK previewer '{_pluginId}' for format '{candidate.FormatId}'.",
                                fallbackAllowed: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        var diag = new PreviewDiagnostic(
                            Code: "SDK_PREVIEWER_CANPREVIEW_FAULT",
                            Severity: PreviewDiagnosticSeverity.Warning,
                            Stage: "VerifyingCapabilities",
                            ProviderId: Descriptor.ProviderId,
                            Message: $"SDK previewer '{_pluginId}' CanPreview threw {ex.GetType().Name}: {ex.Message}",
                            Detail: candidate.FormatId);
                        return new PreviewCapabilityVerdict(
                            CanHandle: false,
                            Specificity: 0,
                            Reason: diag.Message,
                            FallbackAllowed: true,
                            Diagnostics: new[] { diag });
                    }
                }

                return PreviewCapabilityVerdict.Unsupported(
                    $"In-process SDK previewer '{_pluginId}' declined this asset.",
                    fallbackAllowed: true);
            }

            if (liveEntry.Status == PluginRuntimeStatus.OutOfProcessReady)
            {
                // Match purely against declared manifest capabilities without spawning a worker process.
                var capabilities = (liveEntry.Capabilities ?? _previewerCapabilities)
                    .Where(static c => c.CapabilityKind == ExtensionCapabilityKind.AssetPreviewer)
                    .ToArray();

                if (TryMatchManifestCapabilities(capabilities, context, candidateDescriptors, out var matchedFormat, out int specificity))
                {
                    return PreviewCapabilityVerdict.Supported(
                        specificity: specificity,
                        reason: $"Matched out-of-process SDK previewer '{_pluginId}' via manifest capability '{matchedFormat}'.",
                        fallbackAllowed: true);
                }

                return PreviewCapabilityVerdict.Unsupported(
                    $"Out-of-process SDK previewer '{_pluginId}' manifest capabilities did not match this asset.",
                    fallbackAllowed: true);
            }

            return PreviewCapabilityVerdict.Unsupported(
                $"SDK previewer '{_pluginId}' is in non-active status '{liveEntry.Status}'.",
                fallbackAllowed: true);
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(PreviewDependencyBundle.Empty);
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryGetActivePluginEntry(out var liveEntry) || liveEntry == null)
            {
                throw new SdkExtensionPreviewFallbackException(
                    _pluginId,
                    ExtensionOperationStatus.Unsupported,
                    $"SDK previewer plugin '{_pluginId}' is no longer active.");
            }

            byte[] payloadBytes;
            try
            {
                payloadBytes = ExtractAssetPayloadBytes(context);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: context.CapabilityContext.ExternalSourcePath);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                context.Session.AddDiagnostic(new PreviewDiagnostic(
                    Code: classified.Code,
                    Severity: PreviewDiagnosticSeverity.Error,
                    Stage: "Decoding",
                    ProviderId: Descriptor.ProviderId,
                    Message: $"Failed to read raw payload bytes for SDK previewer '{_pluginId}': {compact}",
                    Detail: DiagnosticExceptionClassifier.FormatExceptionDetails(ex)));
                DiagnosticExceptionClassifier.MarkRecorded(ex);
                throw new SdkExtensionPreviewFallbackException(
                    _pluginId,
                    ExtensionOperationStatus.Faulted,
                    $"Failed to read raw payload bytes for SDK previewer '{_pluginId}': {compact}");
            }
            var candidateDescriptors = BuildCandidateDescriptors(context.CapabilityContext, payloadBytes.Length);
            ExtensionAssetDescriptor matchedDescriptor = ResolveInvocationDescriptor(liveEntry, context.CapabilityContext, candidateDescriptors);

            var diagnosticSink = new ExtensionDiagnosticSink(maxEntries: 0);
            var progressBridge = new Progress<ExtensionProgress>(p =>
            {
                if (!context.Session.IsDisposed)
                {
                    context.Session.ReportProgress(p.Completed, p.Total, p.Stage, p.Detail);
                }
            });

            var opContext = new ExtensionOperationContext(
                cancellationToken: cancellationToken,
                progress: progressBridge,
                budget: _resourceBudget,
                diagnostics: diagnosticSink);

            ExtensionResult<ExtensionPreviewFrame> result;
            using (OwnedBufferLease inputLease = OwnedBufferLease.CopyFrom(payloadBytes))
            {
                result = await _runtimeManager.InvokePreviewerAsync(
                    _pluginId,
                    matchedDescriptor,
                    inputLease,
                    opContext).ConfigureAwait(false);
            }

            PropagateExtensionDiagnostics(context.Session, diagnosticSink, result, _pluginId);

            if (result.Status == ExtensionOperationStatus.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (!result.IsSuccess || result.Value is null)
            {
                string failureMessage = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? $"SDK previewer '{_pluginId}' returned status '{result.Status}'."
                    : result.ErrorMessage!;

                context.Session.AddDiagnostic(new PreviewDiagnostic(
                    Code: $"SDK_PREVIEWER_{result.Status.ToString().ToUpperInvariant()}",
                    Severity: result.Status == ExtensionOperationStatus.Unsupported
                        ? PreviewDiagnosticSeverity.Info
                        : PreviewDiagnosticSeverity.Warning,
                    Stage: "Decoding",
                    ProviderId: Descriptor.ProviderId,
                    Message: failureMessage,
                    Detail: _pluginId));

                throw new SdkExtensionPreviewFallbackException(_pluginId, result.Status, failureMessage);
            }

            ExtensionPreviewFrame frame = result.Value;
            try
            {
                // Register frame ownership immediately on PreviewSession (or dispose on cancel/rejection).
                if (!context.Session.TryAcquireResource(frame, estimatedManagedBytes: frame.Payload.Length))
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                bool isOutOfProcess = liveEntry.Status == PluginRuntimeStatus.OutOfProcessReady;
                var decodedHolder = new SdkDecodedFrameHolder(
                    Frame: frame,
                    MatchedDescriptor: matchedDescriptor,
                    IsOutOfProcess: isOutOfProcess);

                return new PreviewDecodedPayload(
                    providerId: Descriptor.ProviderId,
                    data: decodedHolder,
                    formatName: frame.MediaType,
                    sourceKind: isOutOfProcess ? "SdkOutOfProcess" : "SdkInProcess",
                    estimatedMemory: new PreviewMemorySnapshot(frame.Payload.Length, 0, 0, 0, 0, 0),
                    ownsData: false);
            }
            catch
            {
                if (!frame.Payload.IsDisposed)
                {
                    frame.Dispose();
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

            if (decoded.Data is not SdkDecodedFrameHolder holder)
            {
                throw new InvalidOperationException("Decoded SDK preview frame holder was missing.");
            }

            ExtensionPreviewFrame frame = holder.Frame;
            string rawMediaType = string.IsNullOrWhiteSpace(frame.MediaType)
                ? "application/octet-stream"
                : frame.MediaType.Trim();
            string normalizedMediaType = NormalizeMediaType(rawMediaType);
            ReadOnlySpan<byte> frameBytes = frame.Payload.Span;

            SKBitmap? bitmap = null;
            string? textContent = null;
            PreviewSurfaceKind targetSurface;
            int width = frame.Width;
            int height = frame.Height;

            try
            {
                switch (normalizedMediaType)
                {
                    case "image/rgba8":
                    case "image/bgra8":
                        bitmap = DecodeRawPixelFrame(frameBytes, frame.Width, frame.Height, isBgra: normalizedMediaType == "image/bgra8");
                        width = bitmap.Width;
                        height = bitmap.Height;
                        targetSurface = PreviewSurfaceKind.Texture;
                        break;

                    case "image/png":
                    case "image/jpeg":
                    case "image/jpg":
                    case "image/webp":
                        bitmap = DecodeEncodedImageFrame(frameBytes, normalizedMediaType);
                        width = bitmap.Width;
                        height = bitmap.Height;
                        targetSurface = PreviewSurfaceKind.Texture;
                        break;

                    case "text/plain":
                    case "text/markdown":
                    case "application/json":
                        textContent = DecodeTextFrame(frameBytes, normalizedMediaType);
                        targetSurface = PreviewSurfaceKind.Text;
                        break;

                    default:
                        textContent = BuildBinaryFrameSummary(rawMediaType, frameBytes.Length, frame.Width, frame.Height);
                        targetSurface = PreviewSurfaceKind.ExtensionPlugin;
                        break;
                }
            }
            catch
            {
                bitmap?.Dispose();
                throw;
            }

            var payload = new SdkExtensionPreviewPayload(
                pluginId: _pluginId,
                pluginName: _pluginName,
                isOutOfProcess: holder.IsOutOfProcess,
                mediaType: rawMediaType,
                targetSurfaceKind: targetSurface,
                imageWidth: width,
                imageHeight: height,
                decodedImage: bitmap,
                textContent: textContent,
                matchedDescriptor: holder.MatchedDescriptor,
                rawPayloadByteLength: frameBytes.Length,
                sourceFrameLease: frame.Payload);

            var memory = new PreviewMemorySnapshot(
                ManagedBytes: textContent != null ? Encoding.UTF8.GetByteCount(textContent) : frameBytes.Length,
                UnmanagedBitmapBytes: bitmap?.ByteCount ?? 0,
                GpuBufferBytes: 0,
                GpuTextureBytes: 0,
                StagingBytes: 0,
                TempFileBytes: 0);

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: targetSurface,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: memory,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not SdkExtensionPreviewPayload payload)
            {
                throw new InvalidOperationException("Prepared SDK preview payload was missing.");
            }

            string isolationLabel = payload.IsOutOfProcess ? "Out-of-Process" : "In-Process";
            string title = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : payload.MatchedDescriptor.Name;

            string subtitle = payload.DecodedImage != null
                ? string.Create(CultureInfo.InvariantCulture, $"{payload.PluginName} ({isolationLabel}) | {payload.MediaType} | {payload.ImageWidth}x{payload.ImageHeight}")
                : string.Create(CultureInfo.InvariantCulture, $"{payload.PluginName} ({isolationLabel}) | {payload.MediaType} | {payload.RawPayloadByteLength:N0} byte(s)");

            string metadataSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"SDK Previewer: {payload.PluginName} ({payload.PluginId})\nIsolation: {isolationLabel}\nMedia Type: {payload.MediaType}\nFormat ID: {payload.MatchedDescriptor.FormatId}\nPayload Bytes: {payload.RawPayloadByteLength:N0}");

            return new PreviewPresentationModel
            {
                SurfaceKind = payload.TargetSurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = metadataSummary,
                TextContent = payload.TextContent,
                Badges = new[] { "SDK Plugin", isolationLabel, payload.MediaType },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ExtensionPluginId"] = payload.PluginId,
                    ["ExtensionPluginName"] = payload.PluginName,
                    ["ExtensionMediaType"] = payload.MediaType,
                    ["IsOutOfProcess"] = payload.IsOutOfProcess,
                    ["ImageWidth"] = payload.ImageWidth,
                    ["ImageHeight"] = payload.ImageHeight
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
            return new DelegatePreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                captureMemory: () => presentation.EstimatedMemory);
        }

        private bool TryGetActivePluginEntry(out PluginRuntimeEntry? entry)
        {
            if (!_runtimeManager.TryGetEntry(_pluginId, out entry) || entry == null)
            {
                return false;
            }

            return entry.IsEnabled
                && entry.Status is PluginRuntimeStatus.Loaded or PluginRuntimeStatus.OutOfProcessReady;
        }

        private ExtensionAssetDescriptor ResolveInvocationDescriptor(
            PluginRuntimeEntry liveEntry,
            PreviewCapabilityContext capabilityContext,
            List<ExtensionAssetDescriptor> candidates)
        {
            if (liveEntry.Status == PluginRuntimeStatus.Loaded
                && _runtimeManager.Registry.TryGetEntry(_pluginId, out var regEntry)
                && regEntry?.Instance is IExtensionAssetPreviewer previewer)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    try
                    {
                        if (previewer.CanPreview(candidates[i]))
                        {
                            return candidates[i];
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"SDK previewer '{_pluginId}' CanPreview threw while resolving invocation descriptor: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        break;
                    }
                }
            }
            else if (liveEntry.Status == PluginRuntimeStatus.OutOfProcessReady)
            {
                var caps = (liveEntry.Capabilities ?? _previewerCapabilities)
                    .Where(static c => c.CapabilityKind == ExtensionCapabilityKind.AssetPreviewer)
                    .ToArray();

                for (int i = 0; i < candidates.Count; i++)
                {
                    if (MatchesAnyCapabilityFormat(caps, candidates[i].FormatId))
                    {
                        return candidates[i];
                    }
                }

                // If matched by file extension, pick the first declared format ID from the matching capability.
                string ext = ResolveEffectiveExtension(capabilityContext);
                if (!string.IsNullOrEmpty(ext))
                {
                    for (int c = 0; c < caps.Length; c++)
                    {
                        if (caps[c].SupportedExtensions.Any(e => NormalizeExtensionToken(e).Equals(ext, StringComparison.OrdinalIgnoreCase))
                            && caps[c].FormatIds.Count > 0)
                        {
                            var first = candidates[0];
                            return first with { FormatId = caps[c].FormatIds[0] };
                        }
                    }
                }
            }

            return candidates[0];
        }

        private static bool TryMatchManifestCapabilities(
            ExtensionCapabilityDescriptor[] capabilities,
            PreviewCapabilityContext context,
            List<ExtensionAssetDescriptor> candidates,
            out string matchedFormat,
            out int specificity)
        {
            matchedFormat = string.Empty;
            specificity = 0;

            if (capabilities.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                string fmt = candidates[i].FormatId;
                if (MatchesAnyCapabilityFormat(capabilities, fmt))
                {
                    matchedFormat = fmt;
                    specificity = ComputeDescriptorSpecificity(candidates[i], i);
                    return true;
                }
            }

            string ext = ResolveEffectiveExtension(context);
            if (!string.IsNullOrEmpty(ext))
            {
                for (int c = 0; c < capabilities.Length; c++)
                {
                    var exts = capabilities[c].SupportedExtensions;
                    for (int e = 0; e < exts.Count; e++)
                    {
                        if (NormalizeExtensionToken(exts[e]).Equals(ext, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedFormat = ext;
                            specificity = 120;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool MatchesAnyCapabilityFormat(ExtensionCapabilityDescriptor[] capabilities, string formatId)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                return false;
            }

            for (int c = 0; c < capabilities.Length; c++)
            {
                var formats = capabilities[c].FormatIds;
                for (int f = 0; f < formats.Count; f++)
                {
                    string declared = formats[f];
                    if (string.Equals(declared, "*", StringComparison.Ordinal)
                        || string.Equals(declared, formatId, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static int ComputeDescriptorSpecificity(ExtensionAssetDescriptor candidate, int candidateIndex)
        {
            if (string.Equals(candidate.FormatId, "generic-asset", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.FormatId, "binary", StringComparison.OrdinalIgnoreCase))
            {
                return 20;
            }

            return Math.Max(40, 150 - candidateIndex * 10);
        }

        private static void PropagateExtensionDiagnostics(
            PreviewSession session,
            ExtensionDiagnosticSink sink,
            ExtensionResult<ExtensionPreviewFrame> result,
            string fallbackPluginId)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string fallbackProviderId = BuildProviderId(fallbackPluginId);

            void AddOne(ExtensionDiagnostic d)
            {
                string key = $"{d.Code}|{d.Severity}|{d.Message}|{d.Detail}";
                if (!seen.Add(key))
                {
                    return;
                }

                var severity = d.Severity switch
                {
                    ExtensionDiagnosticSeverity.Error => PreviewDiagnosticSeverity.Error,
                    ExtensionDiagnosticSeverity.Warning => PreviewDiagnosticSeverity.Warning,
                    _ => PreviewDiagnosticSeverity.Info
                };
                string effectiveExtensionId = string.IsNullOrWhiteSpace(d.SourceExtensionId)
                    ? fallbackPluginId
                    : d.SourceExtensionId;
                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: d.Code,
                    Severity: severity,
                    Stage: "Decoding",
                    ProviderId: BuildProviderId(effectiveExtensionId),
                    Message: d.Message,
                    Detail: d.Detail));
            }

            var sinkItems = sink.Snapshot();
            for (int i = 0; i < sinkItems.Count; i++)
            {
                AddOne(sinkItems[i]);
            }

            for (int i = 0; i < result.Diagnostics.Count; i++)
            {
                AddOne(result.Diagnostics[i]);
            }

            for (int i = 0; i < result.Warnings.Count; i++)
            {
                string warning = result.Warnings[i];
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    string key = $"SDK_WARNING|{warning}";
                    if (seen.Add(key))
                    {
                        session.AddDiagnostic(new PreviewDiagnostic(
                            Code: "SDK_PREVIEWER_WARNING",
                            Severity: PreviewDiagnosticSeverity.Warning,
                            Stage: "Decoding",
                            ProviderId: fallbackProviderId,
                            Message: warning));
                    }
                }
            }
        }

        private static List<ExtensionAssetDescriptor> BuildCandidateDescriptors(
            PreviewCapabilityContext context,
            long payloadLength)
        {
            var identity = context.Identity;
            var classId = context.EffectiveClassId;
            string? explicitFmt = context.Properties.TryGetValue(FormatIdPropertyKey, out var explicitFmtObj)
                ? explicitFmtObj as string
                : null;

            return SdkExtensionAssetDescriptorBuilder.BuildCandidateDescriptors(
                assetUniqueId: identity.AssetUniqueId,
                displayName: !string.IsNullOrWhiteSpace(identity.DisplayName)
                    ? identity.DisplayName
                    : context.AssetItem?.Name,
                assetKind: classId != ClassIDType.UnknownType
                    ? classId.ToString()
                    : context.AssetItem?.TypeString,
                classId: classId,
                pathId: identity.PathId,
                containerPath: identity.ContainerPath ?? context.AssetItem?.Container,
                sourceFileName: identity.SerializedFileName ?? context.AssetObject?.assetsFile?.fileName,
                serializedFile: context.AssetObject?.assetsFile ?? context.AssetItem?.SourceFile,
                payloadLength: payloadLength,
                explicitFormatId: explicitFmt,
                fileExtension: context.FileExtension,
                externalSourcePath: context.ExternalSourcePath);
        }

        private static long EstimatePayloadLength(PreviewCapabilityContext context, out Exception? error)
        {
            error = null;
            if (context.AssetObject is TextAsset ta && ta.m_Script != null)
            {
                return ta.m_Script.Length;
            }

            if (!context.HeaderBytes.IsEmpty)
            {
                return context.HeaderBytes.Length;
            }

            if (!string.IsNullOrWhiteSpace(context.ExternalSourcePath) && File.Exists(context.ExternalSourcePath))
            {
                try
                {
                    return new FileInfo(context.ExternalSourcePath).Length;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex;
                }
            }

            return context.AssetItem?.FullSize ?? 0;
        }

        private static byte[] ExtractAssetPayloadBytes(PreviewPipelineContext context)
        {
            if (context.Request.AssetObject is TextAsset ta && ta.m_Script != null)
            {
                return ta.m_Script;
            }

            if (context.Request.AssetObject != null)
            {
                byte[]? raw = context.Request.AssetObject.GetRawData();
                if (raw != null)
                {
                    return raw;
                }

                var assetItem = context.Request.AssetItem;
                var assetName = assetItem != null && !string.IsNullOrWhiteSpace(assetItem.Name)
                    ? assetItem.Name
                    : !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                        ? context.Request.Identity.DisplayName
                        : context.Request.AssetObject.GetType().Name;
                var assetType = assetItem != null && !string.IsNullOrWhiteSpace(assetItem.TypeString)
                    ? assetItem.TypeString
                    : context.Request.AssetObject.type.ToString();
                throw new InvalidDataException(
                    $"GetRawData() returned null for '{assetName}' ({assetType}).");
            }

            if (!context.CapabilityContext.HeaderBytes.IsEmpty)
            {
                return context.CapabilityContext.HeaderBytes.ToArray();
            }

            if (!string.IsNullOrWhiteSpace(context.CapabilityContext.ExternalSourcePath)
                && File.Exists(context.CapabilityContext.ExternalSourcePath))
            {
                return File.ReadAllBytes(context.CapabilityContext.ExternalSourcePath);
            }

            return Array.Empty<byte>();
        }

        private static string ResolveEffectiveExtension(PreviewCapabilityContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.FileExtension))
            {
                return NormalizeExtensionToken(context.FileExtension);
            }

            string? candidate = SdkExtensionAssetDescriptorBuilder.ExtractExtensionToken(context.ExternalSourcePath)
                ?? SdkExtensionAssetDescriptorBuilder.ExtractExtensionToken(context.Identity.ContainerPath)
                ?? SdkExtensionAssetDescriptorBuilder.ExtractExtensionToken(context.Identity.DisplayName);

            return string.IsNullOrWhiteSpace(candidate) ? string.Empty : NormalizeExtensionToken(candidate);
        }

        private static string NormalizeExtensionToken(string ext)
        {
            string trimmed = ext.Trim();
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            return trimmed.StartsWith('.') ? trimmed.ToLowerInvariant() : "." + trimmed.ToLowerInvariant();
        }

        private static string NormalizeMediaType(string mediaType)
        {
            int semicolon = mediaType.IndexOf(';');
            string core = semicolon >= 0 ? mediaType[..semicolon] : mediaType;
            return core.Trim().ToLowerInvariant();
        }

        private static SKBitmap DecodeRawPixelFrame(ReadOnlySpan<byte> payload, int width, int height, bool isBgra)
        {
            if (width <= 0 || height <= 0)
            {
                throw new InvalidDataException($"Invalid pixel frame dimensions: {width}x{height}.");
            }

            long expectedBytes = (long)width * height * 4L;
            if (expectedBytes > payload.Length || expectedBytes > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"Pixel frame buffer ({payload.Length} bytes) is smaller than required {expectedBytes} bytes for {width}x{height}.");
            }

            int byteCount = (int)expectedBytes;
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var bitmap = new SKBitmap(info);
            try
            {
                IntPtr dstPtr = bitmap.GetPixels();
                if (dstPtr == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to allocate SKBitmap pixel buffer.");
                }

                byte[] pixelCopy = new byte[byteCount];
                payload.Slice(0, byteCount).CopyTo(pixelCopy);

                if (!isBgra)
                {
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        (pixelCopy[i], pixelCopy[i + 2]) = (pixelCopy[i + 2], pixelCopy[i]);
                    }
                }

                Marshal.Copy(pixelCopy, 0, dstPtr, byteCount);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static SKBitmap DecodeEncodedImageFrame(ReadOnlySpan<byte> payload, string mediaType)
        {
            if (payload.IsEmpty)
            {
                throw new InvalidDataException($"SDK previewer returned empty payload for '{mediaType}'.");
            }

            using var skData = SKData.CreateCopy(payload);
            var bitmap = SKBitmap.Decode(skData);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                bitmap?.Dispose();
                throw new InvalidDataException($"Failed to decode SDK preview image payload of type '{mediaType}'.");
            }

            return bitmap;
        }

        private static string DecodeTextFrame(ReadOnlySpan<byte> payload, string mediaType)
        {
            string rawText = Encoding.UTF8.GetString(payload);
            if (string.Equals(mediaType, "application/json", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawText);
                    return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
                }
                catch (JsonException)
                {
                    return rawText;
                }
            }

            return rawText;
        }

        private static string BuildBinaryFrameSummary(string mediaType, int byteLength, int width, int height)
        {
            var sb = new StringBuilder(128);
            sb.AppendLine($"SDK Preview Frame ({mediaType})");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Payload Size: {byteLength:N0} byte(s)"));
            if (width > 0 && height > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Dimensions: {width}x{height}"));
            }

            return sb.ToString().TrimEnd();
        }

        private sealed record SdkDecodedFrameHolder(
            ExtensionPreviewFrame Frame,
            ExtensionAssetDescriptor MatchedDescriptor,
            bool IsOutOfProcess);
    }

    public sealed class SdkExtensionPreviewRegistrySynchronizer
    {
        private sealed class RegistryPinTrackingState
        {
            public object SyncLock { get; } = new();
            public HashSet<string> ManagedPinKeys { get; } = new(StringComparer.Ordinal);
        }

        private static readonly ConditionalWeakTable<IPreviewProviderRegistry, RegistryPinTrackingState> PinStateByRegistry = new();

        private readonly PluginRuntimeManager _runtimeManager;
        private readonly IPreviewProviderRegistry _previewRegistry;
        private readonly ExtensionResourceBudget? _resourceBudget;

        public SdkExtensionPreviewRegistrySynchronizer(
            PluginRuntimeManager runtimeManager,
            IPreviewProviderRegistry previewRegistry,
            ExtensionResourceBudget? resourceBudget = null)
        {
            _runtimeManager = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
            _previewRegistry = previewRegistry ?? throw new ArgumentNullException(nameof(previewRegistry));
            _resourceBudget = resourceBudget;
        }

        public IReadOnlyList<SdkExtensionPreviewProviderAdapter> Sync()
        {
            return Sync(_runtimeManager, _previewRegistry, _resourceBudget);
        }

        public static IReadOnlyList<PluginRuntimeEntry> GetActivePreviewerEntries(PluginRuntimeManager runtimeManager)
        {
            ArgumentNullException.ThrowIfNull(runtimeManager);
            return runtimeManager.GetEntries()
                .Where(static e => e.IsEnabled
                    && e.Origin == PluginOrigin.ExtensionPackage
                    && e.Status is PluginRuntimeStatus.Loaded or PluginRuntimeStatus.OutOfProcessReady
                    && e.Capabilities.Any(static c => c.CapabilityKind == ExtensionCapabilityKind.AssetPreviewer))
                .OrderBy(static e => e.PluginId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static IReadOnlyList<SdkExtensionPreviewProviderAdapter> Sync(
            PluginRuntimeManager runtimeManager,
            IPreviewProviderRegistry previewRegistry,
            ExtensionResourceBudget? resourceBudget = null)
        {
            ArgumentNullException.ThrowIfNull(runtimeManager);
            ArgumentNullException.ThrowIfNull(previewRegistry);
            var tracking = PinStateByRegistry.GetOrCreateValue(previewRegistry);
            lock (tracking.SyncLock)
            {
                return SyncCore(runtimeManager, previewRegistry, resourceBudget, tracking.ManagedPinKeys);
            }
        }

        private static IReadOnlyList<SdkExtensionPreviewProviderAdapter> SyncCore(
            PluginRuntimeManager runtimeManager,
            IPreviewProviderRegistry previewRegistry,
            ExtensionResourceBudget? resourceBudget,
            HashSet<string>? managedPinKeys)
        {
            var activeEntries = GetActivePreviewerEntries(runtimeManager);
            var adapters = new List<SdkExtensionPreviewProviderAdapter>(activeEntries.Count);
            var activePluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < activeEntries.Count; i++)
            {
                var entry = activeEntries[i];
                activePluginIds.Add(entry.PluginId);
                adapters.Add(new SdkExtensionPreviewProviderAdapter(
                    runtimeManager,
                    entry,
                    priorityOverride: null,
                    resourceBudget: resourceBudget));
            }

            previewRegistry.ReplaceByPrefix(SdkExtensionPreviewProviderAdapter.ProviderIdPrefix, adapters);

            // Synchronize any AssetPreviewer capability pins from PluginRuntimeManager configuration.
            const string pinPrefix = nameof(ExtensionCapabilityKind.AssetPreviewer) + ":";
            var config = runtimeManager.GetConfigurationSnapshot();
            var nextPinKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kv in config.CapabilityPins)
            {
                if (!kv.Key.StartsWith(pinPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string formatKey = kv.Key[pinPrefix.Length..].Trim();
                string pluginId = kv.Value.Trim();
                if (string.IsNullOrEmpty(formatKey) || string.IsNullOrEmpty(pluginId))
                {
                    continue;
                }

                if (activePluginIds.Contains(pluginId))
                {
                    previewRegistry.SetPinnedProvider(formatKey, SdkExtensionPreviewProviderAdapter.BuildProviderId(pluginId));
                    nextPinKeys.Add(formatKey);
                }
                else
                {
                    previewRegistry.SetPinnedProvider(formatKey, null);
                }
            }

            if (managedPinKeys != null)
            {
                foreach (var oldKey in managedPinKeys)
                {
                    if (!nextPinKeys.Contains(oldKey))
                    {
                        previewRegistry.SetPinnedProvider(oldKey, null);
                    }
                }

                managedPinKeys.Clear();
                foreach (var key in nextPinKeys)
                {
                    managedPinKeys.Add(key);
                }
            }

            return adapters;
        }
    }
}
