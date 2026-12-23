#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.Live2D;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed record UiCanvasPreviewPresentationPayload(
        string ElementName,
        ClassIDType SourceClassId,
        string? MatchedUiScriptName,
        bool IsMonoBehaviourUiElement,
        string SummaryText);

    public sealed class UiCanvasPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.ui-canvas";

        private static readonly HashSet<string> AdditionalUguiScriptNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Button",
            "Toggle",
            "Slider",
            "Scrollbar",
            "ScrollRect",
            "InputField",
            "Dropdown",
            "ContentSizeFitter",
            "AspectRatioFitter",
            "LayoutElement",
            "Outline",
            "Shadow",
            "GraphicRaycaster",
            "CanvasGroup"
        };

        private static readonly HashSet<string> ExcludedNonUguiScripts = new(StringComparer.OrdinalIgnoreCase)
        {
            "TMP_FontAsset",
            "TMP_SpriteAsset",
            "VisualTreeAsset",
            "StyleSheet",
            "ThemeStyleSheet",
            "PanelSettings",
            "UIDocument",
            "CubismMoc",
            "CubismModel",
            "CubismModel3Json"
        };

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.RectTransform,
            ClassIDType.Canvas,
            ClassIDType.CanvasGroup,
            ClassIDType.CanvasRenderer,
            ClassIDType.MonoBehaviour
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "UI Canvas Preview",
            Priority: 110,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.UiCanvas,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var classId = context.EffectiveClassId;

            if (classId is ClassIDType.RectTransform
                or ClassIDType.Canvas
                or ClassIDType.CanvasGroup
                or ClassIDType.CanvasRenderer)
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 110,
                    reason: $"Built-in UI Canvas surface for {classId}.");
            }

            if (classId == ClassIDType.MonoBehaviour)
            {
                string? scriptName = ResolveScriptClassName(context, out string? scriptNamespace);
                if (!string.IsNullOrWhiteSpace(scriptName) && IsUguiScript(scriptName, scriptNamespace))
                {
                    return PreviewCapabilityVerdict.Supported(
                        specificity: 115,
                        reason: $"Matched UGUI MonoBehaviour script '{scriptName}'.");
                }
            }

            return PreviewCapabilityVerdict.Unsupported("Asset is not a UI Canvas or UGUI component.");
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
            cancellationToken.ThrowIfCancellationRequested();

            var classId = context.CapabilityContext.EffectiveClassId;
            string? scriptName = ResolveScriptClassName(context.CapabilityContext, out _);
            string displayName = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : (!string.IsNullOrWhiteSpace(scriptName) ? scriptName : classId.ToString());

            var sb = new StringBuilder(256);
            sb.AppendLine($"UI Canvas Element: {displayName}");
            sb.AppendLine($"Component Type: {classId}");
            if (!string.IsNullOrWhiteSpace(scriptName))
            {
                sb.AppendLine($"UGUI Script: {scriptName}");
            }

            if (context.Request.AssetObject is RectTransform rect)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"AnchorMin: ({rect.m_AnchorMin.X:F2}, {rect.m_AnchorMin.Y:F2})"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"AnchorMax: ({rect.m_AnchorMax.X:F2}, {rect.m_AnchorMax.Y:F2})"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"AnchoredPosition: ({rect.m_AnchoredPosition.X:F2}, {rect.m_AnchoredPosition.Y:F2})"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"SizeDelta: ({rect.m_SizeDelta.X:F2}, {rect.m_SizeDelta.Y:F2})"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Pivot: ({rect.m_Pivot.X:F2}, {rect.m_Pivot.Y:F2})"));
            }

            var payload = new UiCanvasPreviewPresentationPayload(
                ElementName: displayName,
                SourceClassId: classId,
                MatchedUiScriptName: scriptName,
                IsMonoBehaviourUiElement: classId == ClassIDType.MonoBehaviour,
                SummaryText: sb.ToString().TrimEnd());

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: "UnityUgui",
                sourceKind: scriptName ?? classId.ToString(),
                estimatedMemory: new PreviewMemorySnapshot(Encoding.UTF8.GetByteCount(payload.SummaryText), 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.UiCanvas,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not UiCanvasPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared UI Canvas payload was missing.");
            }

            var badges = new List<string> { "UiCanvas" };
            if (!string.IsNullOrWhiteSpace(payload.MatchedUiScriptName))
            {
                badges.Add(payload.MatchedUiScriptName);
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.UiCanvas,
                ProviderId = Descriptor.ProviderId,
                Title = payload.ElementName,
                Subtitle = payload.IsMonoBehaviourUiElement
                    ? $"UGUI MonoBehaviour ({payload.MatchedUiScriptName})"
                    : $"UI Component ({payload.SourceClassId})",
                MetadataSummary = payload.SummaryText,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsMonoBehaviourUiElement"] = payload.IsMonoBehaviourUiElement,
                    ["MatchedUiScriptName"] = payload.MatchedUiScriptName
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

        internal static bool IsUguiScript(string scriptName, string? scriptNamespace)
        {
            string shortName = ExtractShortTypeName(scriptName);
            if (string.IsNullOrWhiteSpace(shortName) || ExcludedNonUguiScripts.Contains(shortName))
            {
                return false;
            }

            if (UiAndParticlePreviewCoordinator.IsVisualUiMonoBehaviourScriptName(shortName))
            {
                return true;
            }

            if (AdditionalUguiScriptNames.Contains(shortName))
            {
                return string.IsNullOrWhiteSpace(scriptNamespace)
                    || scriptNamespace.StartsWith("UnityEngine.UI", StringComparison.OrdinalIgnoreCase)
                    || scriptNamespace.StartsWith("TMPro", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        internal static string? ResolveScriptClassName(PreviewCapabilityContext context, out string? scriptNamespace)
        {
            scriptNamespace = context.ScriptNamespace;

            if (!string.IsNullOrWhiteSpace(context.ScriptClassName))
            {
                return context.ScriptClassName.Trim();
            }

            if (context.AssetObject is MonoBehaviour mb
                && mb.m_Script != null
                && !mb.m_Script.IsNull
                && mb.m_Script.TryGet(out var monoScript)
                && monoScript != null)
            {
                if (string.IsNullOrWhiteSpace(scriptNamespace))
                {
                    scriptNamespace = monoScript.m_Namespace;
                }

                if (!string.IsNullOrWhiteSpace(monoScript.m_ClassName))
                {
                    return monoScript.m_ClassName.Trim();
                }
            }

            if (context.Properties.TryGetValue("ScriptClassName", out var rawName)
                && rawName is string propName
                && !string.IsNullOrWhiteSpace(propName))
            {
                return propName.Trim();
            }

            return null;
        }

        internal static string ExtractShortTypeName(string typeName)
        {
            string trimmed = typeName.Trim();
            int dot = trimmed.LastIndexOf('.');
            return dot >= 0 && dot + 1 < trimmed.Length ? trimmed[(dot + 1)..] : trimmed;
        }
    }

    public sealed record ParticleSystemPreviewPresentationPayload(
        string Name,
        ClassIDType SourceClassId,
        string SummaryText);

    public sealed class ParticleSystemActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly Action? _onSuspend;
        private readonly Action? _onResume;
        private readonly Action? _onDispose;
        private readonly PreviewMemorySnapshot _memory;
        private bool _isPlaying = true;
        private bool _wasPlayingBeforeSuspend;
        private bool _isSuspended;
        private double _simulationTimeSeconds;
        private double _playbackSpeed = 1.0;
        private int _disposed;

        public ParticleSystemActiveHandle(
            string providerId,
            PreviewMemorySnapshot memory,
            Action? onSuspend = null,
            Action? onResume = null,
            Action? onDispose = null)
        {
            ProviderId = providerId;
            _memory = memory;
            _onSuspend = onSuspend;
            _onResume = onResume;
            _onDispose = onDispose;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.ParticleSystem;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsPlaying { get { lock (_sync) { return _isPlaying; } } }
        public bool IsSuspended { get { lock (_sync) { return _isSuspended; } } }
        public double SimulationTimeSeconds { get { lock (_sync) { return _simulationTimeSeconds; } } }
        public double PlaybackSpeed { get { lock (_sync) { return _playbackSpeed; } } }

        internal void SetSimulationTime(double seconds)
        {
            lock (_sync)
            {
                if (!IsDisposed && double.IsFinite(seconds))
                {
                    _simulationTimeSeconds = Math.Max(0.0, seconds);
                }
            }
        }

        internal void SetPlaybackSpeed(double speed)
        {
            lock (_sync)
            {
                if (!IsDisposed && double.IsFinite(speed) && speed > 0.0)
                {
                    _playbackSpeed = speed;
                }
            }
        }

        public void Suspend()
        {
            lock (_sync)
            {
                if (IsDisposed || _isSuspended)
                {
                    return;
                }

                _wasPlayingBeforeSuspend = _isPlaying;
                _isPlaying = false;
                _isSuspended = true;
            }

            _onSuspend?.Invoke();
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (IsDisposed || !_isSuspended)
                {
                    return;
                }

                _isSuspended = false;
                _isPlaying = _wasPlayingBeforeSuspend;
            }

            _onResume?.Invoke();
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot() =>
            IsDisposed ? PreviewMemorySnapshot.Zero : _memory;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_sync)
            {
                _isPlaying = false;
                _isSuspended = false;
            }

            _onDispose?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class ParticleSystemPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.particle-system";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.ParticleSystem,
            ClassIDType.ParticleSystemRenderer
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Particle System Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.ParticleSystem,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var classId = context.EffectiveClassId;
            if (classId is not (ClassIDType.ParticleSystem or ClassIDType.ParticleSystemRenderer))
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a ParticleSystem or ParticleSystemRenderer.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in ParticleSystem simulator preview.");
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
            cancellationToken.ThrowIfCancellationRequested();

            var classId = context.CapabilityContext.EffectiveClassId;
            string name = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : classId.ToString();

            var sb = new StringBuilder(128);
            sb.AppendLine($"Particle System: {name}");
            sb.AppendLine($"Component Type: {classId}");
            sb.AppendLine("Lifecycle: Simulation pauses on session suspension and disposes cleanly on session end.");

            var payload = new ParticleSystemPreviewPresentationPayload(name, classId, sb.ToString().TrimEnd());
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: "UnityParticleSystem",
                sourceKind: classId.ToString(),
                estimatedMemory: new PreviewMemorySnapshot(Encoding.UTF8.GetByteCount(payload.SummaryText), 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.ParticleSystem,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not ParticleSystemPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared ParticleSystem payload was missing.");
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.ParticleSystem,
                ProviderId = Descriptor.ProviderId,
                Title = payload.Name,
                Subtitle = payload.SourceClassId.ToString(),
                MetadataSummary = payload.SummaryText,
                Badges = new[] { "ParticleSystem", "Interactive" },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload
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
            return new ParticleSystemActiveHandle(Descriptor.ProviderId, presentation.EstimatedMemory);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not ParticleSystemActiveHandle handle || handle.IsDisposed)
            {
                return ValueTask.FromResult(false);
            }

            if ((string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSeek, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal))
                && update.Parameters != null
                && update.Parameters.TryGetValue("TimeSeconds", out var timeObj))
            {
                handle.SetSimulationTime(Convert.ToDouble(timeObj, CultureInfo.InvariantCulture));
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSpeed, StringComparison.Ordinal)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Speed", out var speedObj))
            {
                handle.SetPlaybackSpeed(Convert.ToDouble(speedObj, CultureInfo.InvariantCulture));
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(
                string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal));
        }
    }

    public sealed class Live2DPreviewPresentationPayload : IDisposable
    {
        private readonly OwnedResourceScope _ownedResources = new();
        private Live2DLoadedModelBundle? _ownedModelBundle;
        private int _disposed;

        public Live2DPreviewPresentationPayload(
            string modelName,
            string formatLabel,
            string? runtimeVersion,
            bool hasInteractiveModelBundle,
            bool isMetadataOnlyFallback,
            Live2DLoadedModelBundle? modelBundle,
            CubismMoc3ModelData? parsedMocModel,
            Format2DAssetSummary? inspectedSummary,
            int textureCount,
            int expressionCount,
            int motionCount,
            string summaryText)
        {
            ModelName = modelName;
            FormatLabel = formatLabel;
            RuntimeVersion = runtimeVersion;
            HasInteractiveModelBundle = hasInteractiveModelBundle;
            IsMetadataOnlyFallback = isMetadataOnlyFallback;
            ModelBundle = modelBundle;
            _ownedModelBundle = modelBundle;
            ParsedMocModel = parsedMocModel;
            InspectedSummary = inspectedSummary;
            TextureCount = textureCount;
            ExpressionCount = expressionCount;
            MotionCount = motionCount;
            SummaryText = summaryText;
        }

        public string ModelName { get; }
        public string FormatLabel { get; }
        public string? RuntimeVersion { get; }
        public bool HasInteractiveModelBundle { get; }
        public bool IsMetadataOnlyFallback { get; }
        public Live2DLoadedModelBundle? ModelBundle { get; }
        public CubismMoc3ModelData? ParsedMocModel { get; }
        public Format2DAssetSummary? InspectedSummary { get; }
        public int TextureCount { get; }
        public int ExpressionCount { get; }
        public int MotionCount { get; }
        public string SummaryText { get; }
        public bool IsModelBundleDetached => ModelBundle != null && Volatile.Read(ref _ownedModelBundle) == null;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public Live2DLoadedModelBundle? DetachModelBundle()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            return Interlocked.Exchange(ref _ownedModelBundle, null);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var ownedBundle = Interlocked.Exchange(ref _ownedModelBundle, null);
            if (ownedBundle != null)
            {
                try
                {
                    ownedBundle.Dispose();
                }
                catch
                {
                }
            }

            _ownedResources.Dispose();
        }
    }

    public sealed class Live2DPreviewActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly PreviewMemorySnapshot _memory;
        private bool _isPlaying = true;
        private bool _wasPlayingBeforeSuspend;
        private bool _isSuspended;
        private int _disposed;

        public Live2DPreviewActiveHandle(string providerId, PreviewMemorySnapshot memory)
        {
            ProviderId = providerId;
            _memory = memory;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Live2D;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsPlaying { get { lock (_sync) { return _isPlaying; } } }
        public bool IsSuspended { get { lock (_sync) { return _isSuspended; } } }

        public void Suspend()
        {
            lock (_sync)
            {
                if (IsDisposed || _isSuspended)
                {
                    return;
                }

                _wasPlayingBeforeSuspend = _isPlaying;
                _isPlaying = false;
                _isSuspended = true;
            }
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (IsDisposed || !_isSuspended)
                {
                    return;
                }

                _isSuspended = false;
                _isPlaying = _wasPlayingBeforeSuspend;
            }
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot() =>
            IsDisposed ? PreviewMemorySnapshot.Zero : _memory;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_sync)
            {
                _isPlaying = false;
                _isSuspended = false;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class Live2DPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.live2d";
        public const string LoadedSerializedFilesServiceKey = "LoadedSerializedFiles";
        public const string AssetsManagerServiceKey = "AssetsManager";

        private static readonly HashSet<string> Live2DMonoBehaviourScripts = new(StringComparer.OrdinalIgnoreCase)
        {
            "CubismMoc",
            "CubismModel",
            "CubismModel3Json",
            "CubismExpressionData",
            "CubismFadeMotionData",
            "CubismPhysicsController",
            "CubismRenderController"
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Live2D Cubism Preview",
            Priority: 115,
            SupportedClassIds: new HashSet<ClassIDType>(),
            PrimarySurface: PreviewSurfaceKind.Live2D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var classId = context.EffectiveClassId;
            if (classId is not (ClassIDType.TextAsset or ClassIDType.MonoBehaviour or ClassIDType.UnknownType))
            {
                return PreviewCapabilityVerdict.Unsupported("Asset class cannot contain Live2D Cubism data.");
            }

            if (classId == ClassIDType.MonoBehaviour)
            {
                string? scriptName = UiCanvasPreviewProvider.ResolveScriptClassName(context, out string? scriptNamespace);
                if (!string.IsNullOrWhiteSpace(scriptName))
                {
                    string shortName = UiCanvasPreviewProvider.ExtractShortTypeName(scriptName);
                    if (Live2DMonoBehaviourScripts.Contains(shortName)
                        || (!string.IsNullOrWhiteSpace(scriptNamespace)
                            && scriptNamespace.StartsWith("Live2D.Cubism", StringComparison.OrdinalIgnoreCase)))
                    {
                        return PreviewCapabilityVerdict.Supported(
                            specificity: 135,
                            reason: $"Matched Live2D Cubism MonoBehaviour '{shortName}'.");
                    }
                }

                return PreviewCapabilityVerdict.Unsupported("MonoBehaviour is not a Live2D Cubism component.");
            }

            ReadOnlySpan<byte> payloadSpan = GetCandidatePayloadSpan(context);
            if (Format2DInspector.IsMoc3Header(payloadSpan))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 145,
                    reason: "Detected Live2D Cubism MOC3 binary header.");
            }

            string nameHint = ResolveNameHint(context);
            if (IsMoc3FileName(nameHint))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 130,
                    reason: "Matched Live2D .moc3 filename.");
            }

            if (IsModel3JsonFileName(nameHint))
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 140,
                    reason: "Matched Live2D .model3.json filename.");
            }

            if (payloadSpan.Length > 0
                && LooksLikeJsonObject(payloadSpan)
                && Format2DInspector.TryInspectJson2D(
                    payloadSpan,
                    string.IsNullOrWhiteSpace(nameHint) ? "model.model3.json" : nameHint,
                    ExternalResourceLimits.Default,
                    out var summary,
                    out _)
                && summary is { FormatKind: AuxiliaryFormatKind.Live2DModel3 })
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 140,
                    reason: "Detected Live2D Cubism model3.json schema.");
            }

            return PreviewCapabilityVerdict.Unsupported("Asset is not a Live2D Cubism model.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var files = CollectCandidateSerializedFiles(context);
            var pinned = files
                .Select(static f => f.fileName)
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["SerializedFiles"] = files
            };

            return ValueTask.FromResult(new PreviewDependencyBundle(
                pinnedSourceFiles: pinned,
                metadata: metadata));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string nameHint = ResolveNameHint(context.CapabilityContext);
            string displayName = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : (string.IsNullOrWhiteSpace(nameHint) ? "Live2D Model" : Path.GetFileName(nameHint));

            Live2DLoadedModelBundle? matchedBundle = null;
            var discoveredBundles = new List<Live2DLoadedModelBundle>();

            if (dependencies.Metadata.TryGetValue("SerializedFiles", out var rawFiles)
                && rawFiles is IReadOnlyList<SerializedFile> files
                && files.Count > 0)
            {
                long targetPathId = context.Request.Identity.PathId;
                string targetFileName = context.Request.Identity.SerializedFileName;
                SerializedFile? assetObjectFile = context.Request.AssetObject?.assetsFile;
                string modelHint = StripLive2DExtensions(displayName);

                var triedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
                Live2DLoadedModelBundle? DiscoverAndPick(IReadOnlyList<SerializedFile> candidateFiles)
                {
                    var discovered = Live2DPreviewDiscoveryService.DiscoverModels(candidateFiles);
                    Live2DLoadedModelBundle? picked = null;
                    for (int i = 0; i < discovered.Count; i++)
                    {
                        var candidate = discovered[i];
                        if (targetPathId != 0 && candidate.MocPathId == targetPathId)
                        {
                            picked = candidate;
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(candidate.ModelName)
                            && displayName.Contains(candidate.ModelName, StringComparison.OrdinalIgnoreCase))
                        {
                            picked = candidate;
                        }
                    }

                    if (picked == null && discovered.Count == 1)
                    {
                        picked = discovered[0];
                    }

                    for (int i = 0; i < discovered.Count; i++)
                    {
                        if (!ReferenceEquals(discovered[i], picked))
                        {
                            discovered[i].Dispose();
                        }
                    }

                    return picked;
                }

                bool matchedExactTarget = false;

                bool ShouldAcceptCandidate(Live2DLoadedModelBundle? current, Live2DLoadedModelBundle candidate, bool currentIsExact)
                {
                    bool candidateIsExact = targetPathId != 0 && candidate.MocPathId == targetPathId;
                    if (current == null)
                    {
                        return true;
                    }

                    if (candidateIsExact && !currentIsExact)
                    {
                        return true;
                    }

                    if (currentIsExact && !candidateIsExact)
                    {
                        return false;
                    }

                    return candidate.Textures.Count > current.Textures.Count;
                }

                void TryAdoptCandidate(Live2DLoadedModelBundle? candidate)
                {
                    if (candidate == null)
                    {
                        return;
                    }

                    if (ShouldAcceptCandidate(matchedBundle, candidate, matchedExactTarget))
                    {
                        matchedBundle?.Dispose();
                        matchedBundle = candidate;
                        matchedExactTarget = targetPathId != 0 && candidate.MocPathId == targetPathId;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }

                // Prefer the target object's own file before widening to sibling or unrelated files.
                var targetFiles = new List<SerializedFile>(files.Count);
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    if (file == null)
                    {
                        continue;
                    }

                    bool isExactFile = ReferenceEquals(file, assetObjectFile)
                        || (!string.IsNullOrWhiteSpace(targetFileName)
                            && (string.Equals(file.fileName, targetFileName, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(Path.GetFileName(file.fileName), Path.GetFileName(targetFileName), StringComparison.OrdinalIgnoreCase)));
                    if (isExactFile && triedFiles.Add(file))
                    {
                        targetFiles.Add(file);
                    }
                }

                if (targetFiles.Count > 0)
                {
                    TryAdoptCandidate(DiscoverAndPick(targetFiles));
                }

                // Widen to sibling serialized files in the same bundle only if textures were not resolved yet.
                if (matchedBundle == null || matchedBundle.Textures.Count == 0)
                {
                    var bundleOriginPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < targetFiles.Count; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(targetFiles[i].originalPath))
                        {
                            bundleOriginPaths.Add(targetFiles[i].originalPath);
                        }
                    }

                    if (bundleOriginPaths.Count > 0)
                    {
                        var sameBundleFiles = new List<SerializedFile>(targetFiles);
                        for (int i = 0; i < files.Count; i++)
                        {
                            var file = files[i];
                            if (file != null
                                && !string.IsNullOrWhiteSpace(file.originalPath)
                                && bundleOriginPaths.Contains(file.originalPath)
                                && triedFiles.Add(file))
                            {
                                sameBundleFiles.Add(file);
                            }
                        }

                        if (sameBundleFiles.Count > targetFiles.Count)
                        {
                            TryAdoptCandidate(DiscoverAndPick(sameBundleFiles));
                        }
                    }
                }

                // Widen to files matching target PathID or model name hint while keeping already-matched target files included.
                if (matchedBundle == null || matchedBundle.Textures.Count == 0)
                {
                    var hintFiles = new List<SerializedFile>(triedFiles);
                    bool addedHintFile = false;
                    for (int i = 0; i < files.Count; i++)
                    {
                        var file = files[i];
                        if (file == null || triedFiles.Contains(file))
                        {
                            continue;
                        }

                        bool matchesPathId = targetPathId != 0 && file.TryGetObjectClassId(targetPathId, out _);
                        bool matchesName = !string.IsNullOrWhiteSpace(modelHint)
                            && ((!string.IsNullOrWhiteSpace(file.fileName) && file.fileName.Contains(modelHint, StringComparison.OrdinalIgnoreCase))
                                || (!string.IsNullOrWhiteSpace(file.originalPath) && file.originalPath.Contains(modelHint, StringComparison.OrdinalIgnoreCase)));
                        if (matchesPathId || matchesName)
                        {
                            hintFiles.Add(file);
                            triedFiles.Add(file);
                            addedHintFile = true;
                        }
                    }

                    if (addedHintFile)
                    {
                        TryAdoptCandidate(DiscoverAndPick(hintFiles));
                    }
                }

                if ((matchedBundle == null || matchedBundle.Textures.Count == 0) && triedFiles.Count < files.Count)
                {
                    TryAdoptCandidate(DiscoverAndPick(files));
                }

                if (matchedBundle != null)
                {
                    discoveredBundles.Add(matchedBundle);
                }
            }

            byte[] rawBytes = ExtractRawPayloadBytes(context);
            Format2DAssetSummary? inspectedSummary = null;
            CubismMoc3ModelData? parsedMoc = matchedBundle?.Model;
            var diagnostics = new List<PreviewDiagnostic>();

            if (rawBytes.Length > 0)
            {
                if (Format2DInspector.IsMoc3Header(rawBytes))
                {
                    Format2DInspector.TryInspectLive2DMoc3(
                        rawBytes,
                        string.IsNullOrWhiteSpace(nameHint) ? displayName : nameHint,
                        ExternalResourceLimits.Default,
                        out inspectedSummary,
                        out _);

                    if (parsedMoc == null)
                    {
                        CubismMoc3ModelReader.TryReadModel(rawBytes, out parsedMoc, out _);
                    }
                }
                else if (LooksLikeJsonObject(rawBytes))
                {
                    Format2DInspector.TryInspectJson2D(
                        rawBytes,
                        string.IsNullOrWhiteSpace(nameHint) ? "model.model3.json" : nameHint,
                        ExternalResourceLimits.Default,
                        out inspectedSummary,
                        out _);
                }
            }

            bool hasInteractiveBundle = matchedBundle != null && matchedBundle.Textures.Count > 0;
            bool isMetadataFallback = !hasInteractiveBundle;

            if (isMetadataFallback)
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "LIVE2D_METADATA_FALLBACK",
                    Severity: PreviewDiagnosticSeverity.Info,
                    Stage: "Decoding",
                    ProviderId: Descriptor.ProviderId,
                    Message: "Live2D model textures or companion bundle were not resolved; displaying inspected Cubism metadata."));
            }

            string modelName = !string.IsNullOrWhiteSpace(matchedBundle?.ModelName)
                ? matchedBundle.ModelName
                : StripLive2DExtensions(displayName);
            string formatLabel = inspectedSummary?.FormatName
                ?? (parsedMoc != null ? "Live2D Cubism MOC3" : "Live2D Cubism Asset");
            string? runtimeVersion = matchedBundle?.Model.Header.CubismVersionLabel
                ?? parsedMoc?.Header.CubismVersionLabel
                ?? inspectedSummary?.RuntimeVersion;

            int textureCount = matchedBundle?.Textures.Count ?? inspectedSummary?.TextureReferences.Count ?? 0;
            int expressionCount = matchedBundle?.Expressions.Count ?? 0;
            int motionCount = matchedBundle?.Motions.Count ?? inspectedSummary?.AnimationCount ?? 0;

            string summaryText = BuildLive2DSummaryText(
                modelName,
                formatLabel,
                runtimeVersion,
                hasInteractiveBundle,
                matchedBundle,
                parsedMoc,
                inspectedSummary,
                textureCount,
                expressionCount,
                motionCount);

            long bitmapBytes = 0;
            if (matchedBundle != null)
            {
                for (int i = 0; i < matchedBundle.Textures.Count; i++)
                {
                    var bmp = matchedBundle.Textures[i];
                    if (bmp != null)
                    {
                        bitmapBytes += bmp.ByteCount;
                    }
                }
            }

            var payload = new Live2DPreviewPresentationPayload(
                modelName: modelName,
                formatLabel: formatLabel,
                runtimeVersion: runtimeVersion,
                hasInteractiveModelBundle: hasInteractiveBundle,
                isMetadataOnlyFallback: isMetadataFallback,
                modelBundle: matchedBundle,
                parsedMocModel: parsedMoc,
                inspectedSummary: inspectedSummary,
                textureCount: textureCount,
                expressionCount: expressionCount,
                motionCount: motionCount,
                summaryText: summaryText);

            var memory = new PreviewMemorySnapshot(
                ManagedBytes: Encoding.UTF8.GetByteCount(summaryText),
                UnmanagedBitmapBytes: bitmapBytes,
                GpuBufferBytes: 0,
                GpuTextureBytes: 0,
                StagingBytes: 0,
                TempFileBytes: 0);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Diagnostics"] = diagnostics
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: formatLabel,
                sourceKind: hasInteractiveBundle ? "InteractiveBundle" : "MetadataFallback",
                estimatedMemory: memory,
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Data is not Live2DPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Decoded Live2D payload was missing.");
            }

            var diagnostics = decoded.Metadata.TryGetValue("Diagnostics", out var rawDiags)
                && rawDiags is IReadOnlyList<PreviewDiagnostic> list
                ? list
                : Array.Empty<PreviewDiagnostic>();

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.Live2D,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                diagnostics: diagnostics,
                ownsData: false));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not Live2DPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared Live2D payload was missing.");
            }

            var badges = new List<string> { "Live2D" };
            if (!string.IsNullOrWhiteSpace(payload.RuntimeVersion))
            {
                badges.Add(payload.RuntimeVersion);
            }

            badges.Add(payload.HasInteractiveModelBundle ? "Interactive" : "Metadata");

            string subtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"{payload.FormatLabel} | {payload.TextureCount} texture(s) | {payload.ExpressionCount} expression(s) | {payload.MotionCount} motion(s)");

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Live2D,
                ProviderId = Descriptor.ProviderId,
                Title = payload.ModelName,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.IsMetadataOnlyFallback ? payload.SummaryText : null,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasInteractiveModelBundle"] = payload.HasInteractiveModelBundle,
                    ["IsMetadataOnlyFallback"] = payload.IsMetadataOnlyFallback,
                    ["RuntimeVersion"] = payload.RuntimeVersion,
                    ["TextureCount"] = payload.TextureCount,
                    ["ExpressionCount"] = payload.ExpressionCount,
                    ["MotionCount"] = payload.MotionCount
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
            return new Live2DPreviewActiveHandle(Descriptor.ProviderId, presentation.EstimatedMemory);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(
                !string.IsNullOrWhiteSpace(update.Kind)
                && (string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSpeed, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)));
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

        private static byte[] ExtractRawPayloadBytes(PreviewPipelineContext context)
        {
            if (context.Request.AssetObject is TextAsset ta && ta.m_Script != null)
            {
                return ta.m_Script;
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

        private static IReadOnlyList<SerializedFile> CollectCandidateSerializedFiles(PreviewPipelineContext context)
        {
            if (context.TryGetService<IReadOnlyList<SerializedFile>>(LoadedSerializedFilesServiceKey, out var explicitFiles)
                && explicitFiles != null)
            {
                return explicitFiles;
            }

            if (context.TryGetService<AssetsManager>(AssetsManagerServiceKey, out var assetsManager)
                && assetsManager != null)
            {
                lock (assetsManager.loadLock)
                {
                    if (assetsManager.assetsFileList is { Count: > 0 })
                    {
                        return assetsManager.assetsFileList.ToArray();
                    }
                }
            }

            if (context.Request.AssetObject?.assetsFile != null)
            {
                return new[] { context.Request.AssetObject.assetsFile };
            }

            return Array.Empty<SerializedFile>();
        }

        private static string ResolveNameHint(PreviewCapabilityContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.Identity.ContainerPath))
            {
                return context.Identity.ContainerPath;
            }

            if (!string.IsNullOrWhiteSpace(context.ExternalSourcePath))
            {
                return context.ExternalSourcePath;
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

        private static bool IsMoc3FileName(string name) =>
            !string.IsNullOrWhiteSpace(name)
            && (name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".moc3.bytes", StringComparison.OrdinalIgnoreCase));

        private static bool IsModel3JsonFileName(string name) =>
            !string.IsNullOrWhiteSpace(name)
            && (name.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".model3", StringComparison.OrdinalIgnoreCase));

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

        private static string StripLive2DExtensions(string name)
        {
            string current = Path.GetFileName(name);
            string[] suffixes = { ".model3.json", ".moc3.bytes", ".moc3", ".model3", ".json", ".bytes" };
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (current.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase) && current.Length > suffixes[i].Length)
                {
                    current = current[..^suffixes[i].Length];
                }
            }

            return string.IsNullOrWhiteSpace(current) ? "Live2D Model" : current;
        }

        private static string BuildLive2DSummaryText(
            string modelName,
            string formatLabel,
            string? runtimeVersion,
            bool hasInteractiveBundle,
            Live2DLoadedModelBundle? bundle,
            CubismMoc3ModelData? mocModel,
            Format2DAssetSummary? inspected,
            int textureCount,
            int expressionCount,
            int motionCount)
        {
            var sb = new StringBuilder(512);
            sb.AppendLine($"Live2D Model: {modelName}");
            sb.AppendLine($"Format: {formatLabel}");
            if (!string.IsNullOrWhiteSpace(runtimeVersion))
            {
                sb.AppendLine($"Cubism Version: {runtimeVersion}");
            }

            sb.AppendLine($"Preview Mode: {(hasInteractiveBundle ? "Interactive Live2D Surface" : "Inspected Metadata Fallback")}");

            if (mocModel != null)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Parameters: {mocModel.Parameters.Count:N0} | Parts: {mocModel.Parts.Count:N0} | Drawables: {mocModel.Drawables.Count:N0}"));
            }

            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Textures: {textureCount:N0} | Expressions: {expressionCount:N0} | Motions: {motionCount:N0}"));

            if (inspected != null)
            {
                if (inspected.Metadata.Count > 0)
                {
                    sb.AppendLine("Metadata:");
                    foreach (var kv in inspected.Metadata.OrderBy(static k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"  {kv.Key}: {kv.Value}");
                    }
                }

                if (inspected.TextureReferences.Count > 0)
                {
                    sb.AppendLine("Texture References:");
                    for (int i = 0; i < inspected.TextureReferences.Count; i++)
                    {
                        sb.AppendLine($"  - {inspected.TextureReferences[i]}");
                    }
                }

                if (inspected.CompanionReferences.Count > 0)
                {
                    sb.AppendLine("Companion References:");
                    for (int i = 0; i < inspected.CompanionReferences.Count; i++)
                    {
                        sb.AppendLine($"  - {inspected.CompanionReferences[i]}");
                    }
                }

                if (inspected.BinaryPreservation != null)
                {
                    sb.AppendLine($"SHA-256: {inspected.BinaryPreservation.Sha256Hex}");
                }
            }

            _ = bundle;
            return sb.ToString().TrimEnd();
        }
    }

    public sealed record Scene3DPreviewPresentationPayload(
        string SceneTitle,
        int MeshNodeCount,
        int TextureReferenceCount,
        bool SupportsStreaming,
        string SummaryText);

    public sealed class Scene3DPreviewActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _streamingCts;
        private readonly Action? _onSuspend;
        private readonly Action? _onResume;
        private readonly Action? _onDispose;
        private PreviewMemorySnapshot _memory;
        private bool _isSuspended;
        private bool _streamingCompleted;
        private int _disposed;

        public Scene3DPreviewActiveHandle(
            string providerId,
            CancellationToken sessionToken,
            PreviewMemorySnapshot initialMemory,
            Action? onSuspend = null,
            Action? onResume = null,
            Action? onDispose = null)
        {
            ProviderId = providerId;
            _streamingCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _memory = initialMemory;
            _onSuspend = onSuspend;
            _onResume = onResume;
            _onDispose = onDispose;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Scene3D;
        public CancellationToken StreamingCancellationToken => _streamingCts.Token;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsSuspended { get { lock (_sync) { return _isSuspended; } } }
        public bool StreamingCompleted { get { lock (_sync) { return _streamingCompleted; } } }

        internal void UpdateStreamingProgress(PreviewMemorySnapshot memory, bool completed = false)
        {
            lock (_sync)
            {
                if (IsDisposed)
                {
                    return;
                }

                _memory = memory;
                if (completed)
                {
                    _streamingCompleted = true;
                }
            }
        }

        public void Suspend()
        {
            lock (_sync)
            {
                if (IsDisposed || _isSuspended)
                {
                    return;
                }

                _isSuspended = true;
            }

            _onSuspend?.Invoke();
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (IsDisposed || !_isSuspended)
                {
                    return;
                }

                _isSuspended = false;
            }

            _onResume?.Invoke();
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot()
        {
            lock (_sync)
            {
                return IsDisposed ? PreviewMemorySnapshot.Zero : _memory;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _streamingCts.Cancel();
            }
            catch
            {
            }

            try
            {
                _onDispose?.Invoke();
            }
            catch
            {
            }

            try
            {
                _streamingCts.Dispose();
            }
            catch
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class Scene3DPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.scene3d";
        public const string IsScene3DRequestPropertyKey = "IsScene3DRequest";
        public const string StreamingCallbackServiceKey = "Scene3DStreamingRunner";

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Interactive 3D Scene Preview",
            Priority: 100,
            SupportedClassIds: new HashSet<ClassIDType>(),
            PrimarySurface: PreviewSurfaceKind.Scene3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            if (context.Properties.TryGetValue(IsScene3DRequestPropertyKey, out var flag) && flag is true)
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 150,
                    reason: "Explicit Scene3D interactive session request.");
            }

            if (context.EffectiveClassId == ClassIDType.SceneAsset)
            {
                return PreviewCapabilityVerdict.Supported(
                    specificity: 100,
                    reason: "Built-in SceneAsset 3D scene preview.");
            }

            return PreviewCapabilityVerdict.Unsupported("Asset is not a SceneAsset or explicit Scene3D request.");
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
            cancellationToken.ThrowIfCancellationRequested();

            string sceneTitle = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : "Scene 3D";

            int meshNodeCount = context.CapabilityContext.Properties.TryGetValue("SceneMeshNodeCount", out var mc) && mc is int mVal
                ? Math.Max(0, mVal)
                : 0;
            int textureRefCount = context.CapabilityContext.Properties.TryGetValue("SceneTextureCount", out var tc) && tc is int tVal
                ? Math.Max(0, tVal)
                : 0;

            var sb = new StringBuilder(256);
            sb.AppendLine($"Scene3D: {sceneTitle}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Mesh Nodes: {meshNodeCount:N0} | Texture References: {textureRefCount:N0}"));
            sb.AppendLine("Lifecycle: Session-bound streaming cancellation, tab suspension/resume, GPU memory metrics, and deterministic disposal.");

            var payload = new Scene3DPreviewPresentationPayload(
                SceneTitle: sceneTitle,
                MeshNodeCount: meshNodeCount,
                TextureReferenceCount: textureRefCount,
                SupportsStreaming: true,
                SummaryText: sb.ToString().TrimEnd());

            long gpuBufferEstimate = (long)meshNodeCount * 4096;
            long gpuTextureEstimate = (long)textureRefCount * 16384;
            var memory = new PreviewMemorySnapshot(
                ManagedBytes: Encoding.UTF8.GetByteCount(payload.SummaryText),
                UnmanagedBitmapBytes: 0,
                GpuBufferBytes: gpuBufferEstimate,
                GpuTextureBytes: gpuTextureEstimate,
                StagingBytes: 0,
                TempFileBytes: 0);

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: "UnityScene3D",
                sourceKind: "Scene3D",
                estimatedMemory: memory));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.Scene3D,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not Scene3DPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared Scene3D payload was missing.");
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Scene3D,
                ProviderId = Descriptor.ProviderId,
                Title = payload.SceneTitle,
                Subtitle = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{payload.MeshNodeCount:N0} mesh(es) | {payload.TextureReferenceCount:N0} texture(s)"),
                MetadataSummary = payload.SummaryText,
                Badges = new[] { "Scene3D", "Streaming" },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["MeshNodeCount"] = payload.MeshNodeCount,
                    ["TextureReferenceCount"] = payload.TextureReferenceCount,
                    ["SupportsStreaming"] = payload.SupportsStreaming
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
            return new Scene3DPreviewActiveHandle(
                Descriptor.ProviderId,
                context.Session.CancellationToken,
                presentation.EstimatedMemory);
        }

        public async Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not Scene3DPreviewActiveHandle sceneHandle || !context.IsCurrentAndUsable)
            {
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sceneHandle.StreamingCancellationToken);

            if (context.TryGetService<Func<PreviewPipelineContext, CancellationToken, Task<PreviewMemorySnapshot?>>>(
                    StreamingCallbackServiceKey,
                    out var streamingRunner)
                && streamingRunner != null)
            {
                var updated = await streamingRunner(context, linked.Token).ConfigureAwait(false);
                if (context.IsCurrentAndUsable && !sceneHandle.IsDisposed)
                {
                    sceneHandle.UpdateStreamingProgress(updated ?? sceneHandle.CaptureMemorySnapshot(), completed: true);
                }
            }
            else
            {
                linked.Token.ThrowIfCancellationRequested();
                sceneHandle.UpdateStreamingProgress(sceneHandle.CaptureMemorySnapshot(), completed: true);
            }
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(
                activeHandle is Scene3DPreviewActiveHandle { IsDisposed: false }
                && (string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.LiveMaterialOverride, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal)));
        }
    }
}
