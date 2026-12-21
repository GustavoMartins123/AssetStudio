#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public enum PreviewSessionState
    {
        Idle = 0,
        Resolving = 1,
        VerifyingCapabilities = 2,
        LoadingDependencies = 3,
        Decoding = 4,
        PreparingData = 5,
        BuildingPresentation = 6,
        InitializingResources = 7,
        Active = 8,
        Updating = 9,
        Suspended = 10,
        Cancelling = 11,
        DegradedFallback = 12,
        Failed = 13,
        Disposed = 14
    }

    public readonly record struct PreviewAssetIdentity(
        string? ProjectSessionId,
        string? TabId,
        string AssetUniqueId,
        long PathId,
        string SerializedFileName,
        ClassIDType ClassId,
        string DisplayName,
        string? ContainerPath = null,
        string? OptionsSignature = null)
    {
        public static PreviewAssetIdentity Empty => new(
            ProjectSessionId: null,
            TabId: null,
            AssetUniqueId: string.Empty,
            PathId: 0,
            SerializedFileName: string.Empty,
            ClassId: ClassIDType.UnknownType,
            DisplayName: string.Empty);

        public bool MatchesSingleFlight(PreviewAssetIdentity other) =>
            !string.IsNullOrEmpty(AssetUniqueId)
            && string.Equals(ProjectSessionId, other.ProjectSessionId, StringComparison.Ordinal)
            && string.Equals(TabId, other.TabId, StringComparison.Ordinal)
            && string.Equals(AssetUniqueId, other.AssetUniqueId, StringComparison.Ordinal)
            && string.Equals(OptionsSignature, other.OptionsSignature, StringComparison.Ordinal);
    }

    public readonly record struct PreviewProgressSnapshot(
        int CompletedSteps,
        int TotalSteps,
        double Percent,
        string Stage,
        string? Detail = null)
    {
        public static PreviewProgressSnapshot Empty => new(0, 0, 0.0, string.Empty, null);

        public static PreviewProgressSnapshot Create(
            int completedSteps,
            int totalSteps,
            string stage,
            string? detail = null)
        {
            var safeCompleted = Math.Max(0, completedSteps);
            var safeTotal = Math.Max(0, totalSteps);
            var percent = safeTotal > 0
                ? Math.Clamp((double)safeCompleted / safeTotal * 100.0, 0.0, 100.0)
                : 0.0;
            return new PreviewProgressSnapshot(
                safeCompleted,
                safeTotal,
                percent,
                stage ?? string.Empty,
                detail);
        }
    }

    public readonly record struct PreviewMemorySnapshot(
        long ManagedBytes,
        long UnmanagedBitmapBytes,
        long GpuBufferBytes,
        long GpuTextureBytes,
        long StagingBytes,
        long TempFileBytes)
    {
        public static PreviewMemorySnapshot Zero => new(0, 0, 0, 0, 0, 0);

        public long TotalGpuBytes =>
            Math.Max(0L, GpuBufferBytes)
            + Math.Max(0L, GpuTextureBytes)
            + Math.Max(0L, StagingBytes);

        public long TotalEstimatedBytes =>
            Math.Max(0L, ManagedBytes)
            + Math.Max(0L, UnmanagedBitmapBytes)
            + TotalGpuBytes
            + Math.Max(0L, TempFileBytes);

        public PreviewMemorySnapshot Add(PreviewMemorySnapshot delta) => new(
            Math.Max(0L, ManagedBytes + delta.ManagedBytes),
            Math.Max(0L, UnmanagedBitmapBytes + delta.UnmanagedBitmapBytes),
            Math.Max(0L, GpuBufferBytes + delta.GpuBufferBytes),
            Math.Max(0L, GpuTextureBytes + delta.GpuTextureBytes),
            Math.Max(0L, StagingBytes + delta.StagingBytes),
            Math.Max(0L, TempFileBytes + delta.TempFileBytes));
    }

    public enum PreviewDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public sealed record PreviewDiagnostic(
        string Code,
        PreviewDiagnosticSeverity Severity,
        string Stage,
        string ProviderId,
        string Message,
        string? Detail = null);

    public enum PreviewExecutionStatus
    {
        None = 0,
        Succeeded = 1,
        SucceededWithFallback = 2,
        Unsupported = 3,
        Cancelled = 4,
        Failed = 5
    }

    public sealed record PreviewExecutionResult(
        PreviewExecutionStatus Status,
        string ProviderId,
        PreviewSurfaceKind SurfaceKind,
        TimeSpan Elapsed,
        bool FromCache,
        string? SourceKind,
        IReadOnlyList<PreviewDiagnostic> Diagnostics,
        string? FailureMessage = null)
    {
        public bool IsSuccess => Status is PreviewExecutionStatus.Succeeded or PreviewExecutionStatus.SucceededWithFallback;
    }

    public sealed record PreviewProviderDescriptor(
        string ProviderId,
        string DisplayName,
        int Priority,
        IReadOnlySet<ClassIDType> SupportedClassIds,
        PreviewSurfaceKind PrimarySurface,
        bool IsExternalPlugin = false,
        bool SupportsIncrementalUpdates = false,
        bool SupportsSuspension = true,
        bool FallbackAllowed = true);

    public sealed class PreviewCapabilityContext
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyProperties =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        public PreviewAssetIdentity Identity { get; init; } = PreviewAssetIdentity.Empty;
        public AssetItem? AssetItem { get; init; }
        public AssetStudio.Object? AssetObject { get; init; }
        public ClassIDType ClassId { get; init; } = ClassIDType.UnknownType;
        public IPlatformCapabilitiesService? PlatformCapabilities { get; init; }
        public bool EnablePreview { get; init; } = true;
        public bool RetainTextureData { get; init; } = true;
        public bool RetainMeshData { get; init; } = true;
        public bool RetainAudioData { get; init; } = true;
        public bool RetainVideoData { get; init; } = true;
        public bool IsLazyMode { get; init; }
        public string? ScriptClassName { get; init; }
        public string? ScriptNamespace { get; init; }
        public string? ScriptAssemblyName { get; init; }
        public string? FileExtension { get; init; }
        public ReadOnlyMemory<byte> HeaderBytes { get; init; }
        public string? ExternalSourcePath { get; init; }
        public IReadOnlyDictionary<string, object?> Properties { get; init; } = EmptyProperties;

        public ClassIDType EffectiveClassId =>
            ClassId != ClassIDType.UnknownType
                ? ClassId
                : Identity.ClassId != ClassIDType.UnknownType
                    ? Identity.ClassId
                    : AssetObject?.type
                        ?? AssetItem?.Type
                        ?? ClassIDType.UnknownType;
    }

    public readonly record struct PreviewCapabilityVerdict(
        bool CanHandle,
        int Specificity = 0,
        string? Reason = null,
        bool FallbackAllowed = true,
        IReadOnlyList<PreviewDiagnostic>? Diagnostics = null)
    {
        public static PreviewCapabilityVerdict Unsupported(string? reason = null, bool fallbackAllowed = true) =>
            new(false, 0, reason, fallbackAllowed, null);

        public static PreviewCapabilityVerdict Supported(
            int specificity = 0,
            string? reason = null,
            bool fallbackAllowed = true,
            IReadOnlyList<PreviewDiagnostic>? diagnostics = null) =>
            new(true, specificity, reason, fallbackAllowed, diagnostics);
    }

    public static class PreviewPipelineOptionKeys
    {
        public const string PreferInteractiveHostDecode = "preview.preferInteractiveHostDecode";
    }

    public sealed record PreviewResolutionRequest(
        PreviewAssetIdentity Identity,
        AssetItem? AssetItem = null,
        AssetStudio.Object? AssetObject = null,
        string? CapabilityPinKey = null,
        bool ForceReload = false,
        bool AllowFallback = false,
        CancellationToken ExternalCancellationToken = default,
        IReadOnlyDictionary<string, object?>? Options = null);

    public readonly record struct ResolvedPreviewCandidate(
        IPreviewProvider Provider,
        PreviewCapabilityVerdict Verdict,
        bool IsPinned);

    public sealed class PreviewDependencyBundle : IDisposable
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyMetadata =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        private readonly OwnedResourceScope? _ownedResources;
        private int _disposed;

        public static PreviewDependencyBundle Empty { get; } = new(isSharedSentinel: true);

        private PreviewDependencyBundle(bool isSharedSentinel)
        {
            Dependencies = Array.Empty<AssetStudio.Object>();
            PinnedSourceFiles = Array.Empty<string>();
            Metadata = EmptyMetadata;
            _ownedResources = isSharedSentinel ? null : new OwnedResourceScope();
        }

        public PreviewDependencyBundle(
            IReadOnlyList<AssetStudio.Object>? dependencies = null,
            IReadOnlyList<string>? pinnedSourceFiles = null,
            IReadOnlyDictionary<string, object?>? metadata = null,
            IEnumerable<IDisposable>? ownedResources = null)
        {
            Dependencies = dependencies ?? Array.Empty<AssetStudio.Object>();
            PinnedSourceFiles = pinnedSourceFiles ?? Array.Empty<string>();
            Metadata = metadata ?? EmptyMetadata;
            if (ownedResources != null)
            {
                _ownedResources = new OwnedResourceScope();
                foreach (var resource in ownedResources)
                {
                    _ownedResources.TryTrack(resource);
                }
            }
        }

        public IReadOnlyList<AssetStudio.Object> Dependencies { get; }
        public IReadOnlyList<string> PinnedSourceFiles { get; }
        public IReadOnlyDictionary<string, object?> Metadata { get; }
        public bool IsDisposed => _ownedResources != null && Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (_ownedResources == null)
            {
                return;
            }

            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ownedResources.Dispose();
        }
    }

    public sealed class PreviewDecodedPayload : IDisposable
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyMetadata =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        private readonly OwnedResourceScope _ownedResources = new();
        private int _disposed;

        public PreviewDecodedPayload(
            string providerId,
            object? data = null,
            string? formatName = null,
            bool fromCache = false,
            string? sourceKind = null,
            PreviewMemorySnapshot estimatedMemory = default,
            IReadOnlyDictionary<string, object?>? metadata = null,
            bool ownsData = true,
            IEnumerable<IDisposable>? additionalResources = null)
        {
            ProviderId = providerId ?? string.Empty;
            Data = data;
            FormatName = formatName;
            FromCache = fromCache;
            SourceKind = sourceKind;
            EstimatedMemory = estimatedMemory;
            Metadata = metadata ?? EmptyMetadata;

            if (ownsData && data is IDisposable disposableData)
            {
                _ownedResources.TryTrack(disposableData);
            }

            if (additionalResources != null)
            {
                foreach (var resource in additionalResources)
                {
                    _ownedResources.TryTrack(resource);
                }
            }
        }

        public string ProviderId { get; }
        public object? Data { get; }
        public string? FormatName { get; }
        public bool FromCache { get; }
        public string? SourceKind { get; }
        public PreviewMemorySnapshot EstimatedMemory { get; }
        public IReadOnlyDictionary<string, object?> Metadata { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void TrackResource(IDisposable resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            _ownedResources.Track(resource);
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

    public sealed class PreviewPreparedData : IDisposable
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyMetadata =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        private readonly OwnedResourceScope _ownedResources = new();
        private int _disposed;

        public PreviewPreparedData(
            string providerId,
            PreviewSurfaceKind surfaceKind,
            object? data = null,
            bool fromCache = false,
            string? sourceKind = null,
            PreviewMemorySnapshot estimatedMemory = default,
            IReadOnlyDictionary<string, object?>? metadata = null,
            IReadOnlyList<PreviewDiagnostic>? diagnostics = null,
            bool ownsData = true,
            IEnumerable<IDisposable>? additionalResources = null)
        {
            ProviderId = providerId ?? string.Empty;
            SurfaceKind = surfaceKind;
            Data = data;
            FromCache = fromCache;
            SourceKind = sourceKind;
            EstimatedMemory = estimatedMemory;
            Metadata = metadata ?? EmptyMetadata;
            Diagnostics = diagnostics ?? Array.Empty<PreviewDiagnostic>();

            if (ownsData && data is IDisposable disposableData)
            {
                _ownedResources.TryTrack(disposableData);
            }

            if (additionalResources != null)
            {
                foreach (var resource in additionalResources)
                {
                    _ownedResources.TryTrack(resource);
                }
            }
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public object? Data { get; }
        public bool FromCache { get; }
        public string? SourceKind { get; }
        public PreviewMemorySnapshot EstimatedMemory { get; }
        public IReadOnlyDictionary<string, object?> Metadata { get; }
        public IReadOnlyList<PreviewDiagnostic> Diagnostics { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void TrackResource(IDisposable resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            _ownedResources.Track(resource);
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

    public sealed class PreviewPresentationModel : IDisposable
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyProperties =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        private readonly OwnedResourceScope _ownedResources = new();
        private int _disposed;

        public PreviewSurfaceKind SurfaceKind { get; init; }
        public string ProviderId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public string MetadataSummary { get; init; } = string.Empty;
        public string? TextContent { get; init; }
        public bool FromCache { get; init; }
        public string? SourceKind { get; init; }
        public bool MaterialsLoading { get; init; }
        public IReadOnlyList<string> Badges { get; init; } = Array.Empty<string>();
        public IReadOnlyList<PreviewDiagnostic> Diagnostics { get; init; } = Array.Empty<PreviewDiagnostic>();
        public PreviewMemorySnapshot EstimatedMemory { get; init; }
        public object? Payload { get; init; }
        public bool OwnsPayload { get; init; }
        public IReadOnlyDictionary<string, object?> Properties { get; init; } = EmptyProperties;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void TrackResource(IDisposable resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            _ownedResources.Track(resource);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsPayload && Payload is IDisposable disposablePayload)
            {
                try
                {
                    disposablePayload.Dispose();
                }
                catch
                {
                }
            }

            _ownedResources.Dispose();
        }
    }

    public sealed record PreviewInteractiveUpdate(
        string Kind,
        IReadOnlyDictionary<string, object?>? Parameters = null)
    {
        public const string ChannelMask = "ChannelMask";
        public const string MipLevel = "MipLevel";
        public const string ArraySlice = "ArraySlice";
        public const string BlendShapeWeight = "BlendShapeWeight";
        public const string Camera = "Camera";
        public const string Time = "Time";
        public const string LiveMaterialOverride = "LiveMaterialOverride";
        public const string DisplayMode = "DisplayMode";
        public const string Filter = "Filter";
        public const string PlaybackSeek = "PlaybackSeek";
        public const string PlaybackSpeed = "PlaybackSpeed";
    }

    public sealed class PreviewPipelineContext
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyServices =
            new Dictionary<string, object?>(StringComparer.Ordinal);

        public PreviewPipelineContext(
            PreviewSession session,
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            IPreviewScopeContextProvider? scopeContextProvider = null,
            SharedPreviewDevicePool? sharedDevicePool = null,
            IReadOnlyDictionary<string, object?>? services = null)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            Request = request ?? throw new ArgumentNullException(nameof(request));
            CapabilityContext = capabilityContext ?? throw new ArgumentNullException(nameof(capabilityContext));
            ScopeContextProvider = scopeContextProvider;
            SharedDevicePool = sharedDevicePool;
            Services = services ?? EmptyServices;
        }

        public PreviewSession Session { get; }
        public PreviewResolutionRequest Request { get; }
        public PreviewCapabilityContext CapabilityContext { get; }
        public IPlatformCapabilitiesService? PlatformCapabilities => CapabilityContext.PlatformCapabilities;
        public IOperationProgressSink ProgressSink => Session.ProgressSink;
        public IPreviewScopeContextProvider? ScopeContextProvider { get; }
        public SharedPreviewDevicePool? SharedDevicePool { get; }
        public CancellationToken CancellationToken => Session.CancellationToken;
        public bool IsCurrentAndUsable => Session.IsCurrentAndUsable;
        public IReadOnlyDictionary<string, object?> Services { get; }

        public bool PreferInteractiveHostDecode =>
            (Request.Options != null
                && Request.Options.TryGetValue(PreviewPipelineOptionKeys.PreferInteractiveHostDecode, out var optVal)
                && optVal is true)
            || (CapabilityContext.Properties.TryGetValue(PreviewPipelineOptionKeys.PreferInteractiveHostDecode, out var propVal)
                && propVal is true);

        public bool TryGetService<T>(string key, out T? service)
            where T : class
        {
            if (!string.IsNullOrEmpty(key)
                && Services.TryGetValue(key, out var raw)
                && raw is T typed)
            {
                service = typed;
                return true;
            }

            service = null;
            return false;
        }
    }

    public interface IPreviewScopeContextProvider
    {
        string? CurrentProjectSessionId { get; }
        string? CurrentTabId { get; }
        CancellationToken ParentCancellationToken { get; }
        PreviewScope? CreatePreviewScope(string previewIdentity, string assetKey, PreviewSurfaceKind surfaceKind);
    }

    public interface IPreviewActiveHandle : IDisposable, IAsyncDisposable
    {
        string ProviderId { get; }
        PreviewSurfaceKind SurfaceKind { get; }
        bool DeferCompletionToHost => false;
        void Suspend();
        void Resume();
        PreviewMemorySnapshot CaptureMemorySnapshot();
    }

    public sealed class DelegatePreviewActiveHandle : IPreviewActiveHandle
    {
        private readonly Action? _onSuspend;
        private readonly Action? _onResume;
        private readonly Func<PreviewMemorySnapshot>? _captureMemory;
        private readonly Action? _onDispose;
        private readonly Func<ValueTask>? _onDisposeAsync;
        private int _disposed;

        public DelegatePreviewActiveHandle(
            string providerId,
            PreviewSurfaceKind surfaceKind,
            Action? onSuspend = null,
            Action? onResume = null,
            Func<PreviewMemorySnapshot>? captureMemory = null,
            Action? onDispose = null,
            Func<ValueTask>? onDisposeAsync = null)
        {
            ProviderId = providerId ?? string.Empty;
            SurfaceKind = surfaceKind;
            _onSuspend = onSuspend;
            _onResume = onResume;
            _captureMemory = captureMemory;
            _onDispose = onDispose;
            _onDisposeAsync = onDisposeAsync;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public bool DeferCompletionToHost { get; init; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Suspend()
        {
            if (!IsDisposed)
            {
                _onSuspend?.Invoke();
            }
        }

        public void Resume()
        {
            if (!IsDisposed)
            {
                _onResume?.Invoke();
            }
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot()
        {
            if (IsDisposed || _captureMemory == null)
            {
                return PreviewMemorySnapshot.Zero;
            }

            return _captureMemory();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _onDispose?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            if (_onDisposeAsync != null)
            {
                return _onDisposeAsync();
            }

            _onDispose?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    public interface IPreviewSurfaceHost
    {
        bool IsClosingOrClosed { get; }
        PreviewSurfaceKind ActiveSurfaceKind { get; }
        bool PostIfCurrent(PreviewSession session, Action action);
        ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default);
        ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default);
        void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null);
        void SuspendActiveSurface();
        void ResumeActiveSurface();
        void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null);
    }

    public interface IPreviewProvider
    {
        PreviewProviderDescriptor Descriptor { get; }
        PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context);
        ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken);
        ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken);
        ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken);
        PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared);
        ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(PreviewPipelineContext context, PreviewPresentationModel presentation, IPreviewSurfaceHost surfaceHost, CancellationToken cancellationToken);

        ValueTask<PreviewPresentationModel?> TryRecoverAsync(
            PreviewPipelineContext context,
            string failedStage,
            Exception exception,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<PreviewPresentationModel?>(null);
    }

    public interface IIncrementalPreviewProvider : IPreviewProvider
    {
        Task RunIncrementalUpdatesAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, CancellationToken cancellationToken);
        ValueTask<bool> TryApplyInteractiveUpdateAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, PreviewInteractiveUpdate update, CancellationToken cancellationToken);
    }

    public sealed class PreviewProviderRegistryChangedEventArgs : EventArgs
    {
        public PreviewProviderRegistryChangedEventArgs(string reason, string? providerId = null)
        {
            Reason = reason ?? string.Empty;
            ProviderId = providerId;
        }

        public string Reason { get; }
        public string? ProviderId { get; }
    }

    public interface IPreviewProviderRegistry
    {
        event EventHandler<PreviewProviderRegistryChangedEventArgs>? RegistryChanged;

        int Count { get; }
        IReadOnlyList<IPreviewProvider> GetProvidersSnapshot();
        bool TryGetProvider(string providerId, out IPreviewProvider? provider);
        void Register(IPreviewProvider provider);
        bool Unregister(string providerId);
        void ReplaceByPrefix(string idPrefix, IEnumerable<IPreviewProvider> providers);
        void SetPinnedProvider(string capabilityOrAssetKey, string? providerId);
        string? GetPinnedProvider(string capabilityOrAssetKey);
        IReadOnlyList<ResolvedPreviewCandidate> ResolveCandidates(PreviewResolutionRequest request, PreviewCapabilityContext capabilityContext);
    }
}
