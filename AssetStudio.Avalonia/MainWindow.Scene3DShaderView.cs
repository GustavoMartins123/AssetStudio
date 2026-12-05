#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal const int Scene3DShaderViewIntervalMs = 16;
    private const int Scene3DShaderPrepWaveLimit = 24;
    private const int Scene3DShaderMeshWaveLimit = 48;
    private const int Scene3DShaderStatusThrottleMs = 250;
    private const int Scene3DShaderAnimatedIdleIntervalMs = 33;
    private const int Scene3DShaderMaxLoggedWarningsPerSession = 12;
    private const long Scene3DShaderMaxPendingFastMeshBytes = 64L * 1024 * 1024;

    private enum Scene3DShaderAssetState { Pending, Ready, Unsupported, InvalidTexture }
    internal enum Scene3DShaderMeshTier { None, FastUploaded, FullReady, Unsupported }

    private sealed class Scene3DShaderDeviceInitializationException(string message, Exception innerException)
        : InvalidOperationException(message, innerException);

    internal readonly record struct Scene3DReflectionProbeBounds(
        System.Numerics.Vector3 BoxMinUnity,
        System.Numerics.Vector3 BoxMaxUnity,
        System.Numerics.Vector3 WorldPositionUnity,
        int Importance,
        System.Numerics.Quaternion WorldToProbeRotationUnity = default);

    internal readonly record struct Scene3DFallbackTextureMetadata(
        int Width,
        int Height,
        bool HasTransparentPixels,
        bool PreserveAlpha,
        bool HasSrgbGpu,
        bool HasLinearGpu,
        int Version);

    internal readonly record struct Scene3DFallbackMaterialTextureSignature(
        int BaseTexVersion,
        int NormalTexVersion,
        int MaskTexVersion,
        int EmissionTexVersion);

    internal sealed class Scene3DStreamTextureUsageMap(
        Scene3DPreviewSnapshot snapshot,
        HashSet<int> srgbIndices,
        HashSet<int> linearIndices,
        HashSet<int> baseMapIndices)
    {
        public Scene3DPreviewSnapshot Snapshot { get; } = snapshot;
        public HashSet<int> SrgbIndices { get; } = srgbIndices;
        public HashSet<int> LinearIndices { get; } = linearIndices;
        public HashSet<int> BaseMapIndices { get; } = baseMapIndices;
    }

    private readonly record struct Scene3DStagedFallbackTexture(
        byte[] Rgba,
        int Width,
        int Height,
        bool PreserveAlpha);

    private readonly record struct Scene3DRealMaterialVariantKey(
        Scene3DEditKey BaseKey,
        bool IsLightmapped,
        bool HasDirLightmap,
        bool HasShadowMask);

    private readonly record struct Scene3DFallbackMaterialSignatureKey(
        Scene3DEditKey BaseKey,
        int TextureIndex,
        int NormalTextureIndex,
        int MaskTextureIndex,
        int EmissionTextureIndex,
        int AlphaMode,
        int MaskPackingKind,
        bool IsDoubleSided,
        bool IsUnlit,
        bool IsToon,
        Scene3DShadingMode ShadingMode,
        int TintHash,
        int EmissionHash,
        int UvHash,
        int MaterialParamsHash);

    private readonly record struct Scene3DShaderMaterialPrepWork(
        int MaterialKey,
        Scene3DRenderItem Item,
        Scene3DShaderPrepareOptions PrepareOptions);

    private readonly record struct Scene3DShaderMeshPrepWork(
        int MeshIndex,
        string ItemName,
        string MeshSourceFileName,
        Scene3DMeshGeometryPayload? FallbackPayload,
        bool RequiresFullAttributes = false);

    private readonly record struct Scene3DShaderMaterialPrepOutcome(
        int MaterialKey,
        Scene3DShaderAssetState State,
        bool IsAnimated,
        bool RequiresFullMeshAttributes = false);

    private readonly record struct Scene3DShaderMeshPrepOutcome(
        int MeshIndex,
        Scene3DShaderMeshTier Tier);

    private sealed class Scene3DShaderDrawStateSnapshot
    {
        public static readonly Scene3DShaderDrawStateSnapshot Empty = new(
            new Dictionary<int, Scene3DShaderAssetState>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            Array.Empty<Scene3DReflectionProbeBounds>());

        public Scene3DShaderDrawStateSnapshot(
            Dictionary<int, Scene3DShaderAssetState> materialStates,
            HashSet<int> animatedMaterials,
            HashSet<int> readyFallbackMaterials,
            HashSet<int> readyLiveOverrideMaterials,
            HashSet<int> readyMeshes,
            HashSet<int> uploadedSessionMeshes,
            HashSet<int> uploadedAnimatedMeshes,
            HashSet<int> validLightmaps,
            Scene3DReflectionProbeBounds[] reflectionProbes)
        {
            MaterialStates = materialStates;
            AnimatedMaterials = animatedMaterials;
            ReadyFallbackMaterials = readyFallbackMaterials;
            ReadyLiveOverrideMaterials = readyLiveOverrideMaterials;
            ReadyMeshes = readyMeshes;
            UploadedSessionMeshes = uploadedSessionMeshes;
            UploadedAnimatedMeshes = uploadedAnimatedMeshes;
            ValidLightmaps = validLightmaps;
            ReflectionProbes = reflectionProbes;
            HasAnyRenderablePair = (materialStates.ContainsValue(Scene3DShaderAssetState.Ready)
                || readyFallbackMaterials.Count > 0 || readyLiveOverrideMaterials.Count > 0)
                && (readyMeshes.Count > 0 || uploadedSessionMeshes.Count > 0 || uploadedAnimatedMeshes.Count > 0);
        }

        public Dictionary<int, Scene3DShaderAssetState> MaterialStates { get; }
        public HashSet<int> AnimatedMaterials { get; }
        public HashSet<int> ReadyFallbackMaterials { get; }
        public HashSet<int> ReadyLiveOverrideMaterials { get; }
        public HashSet<int> ReadyMeshes { get; }
        public HashSet<int> UploadedSessionMeshes { get; }
        public HashSet<int> UploadedAnimatedMeshes { get; }
        public HashSet<int> ValidLightmaps { get; }
        public Scene3DReflectionProbeBounds[] ReflectionProbes { get; }

        public bool HasAnyRenderablePair { get; }
    }

    private readonly record struct Scene3DShaderRenderOutcome(
        bool Skipped,
        Scene3DShaderFrame? Frame,
        bool HasAnimatedDraw,
        int Signature,
        int RealDrawCount,
        int FallbackDrawCount);

    private Scene3DShaderViewWorker? _scene3DShaderWorker;
    private Scene3DShaderAssetSession? _scene3DShaderAssetSession;
    private DispatcherTimer? _scene3DShaderTimer;
    private CancellationTokenSource? _scene3DShaderPrepCts;
    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot;

    // Real Unity shader keys (dual-keyed by lightmap state) & states
    private readonly ConcurrentDictionary<Scene3DRealMaterialVariantKey, int> _scene3DShaderMaterialKeys = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMaterialStates = new();
    private readonly HashSet<int> _scene3DShaderAnimatedMaterials = new();
    private readonly HashSet<int> _scene3DShaderMaterialsRequiringFullMesh = new();

    // Native Fallback PBR material keys & per-texture dirty signature tracking
    private readonly ConcurrentDictionary<Scene3DFallbackMaterialSignatureKey, int> _scene3DShaderFallbackMaterialKeys = new();
    private readonly Dictionary<int, Scene3DRenderItem> _scene3DShaderFallbackMaterialItems = new();
    private readonly Dictionary<int, Scene3DFallbackMaterialTextureSignature> _scene3DShaderUploadedFallbackSignatures = new();
    private readonly HashSet<int> _scene3DShaderReadyFallbackMaterials = new();

    // Live-override Fallback PBR material tracking (negative keys: -(itemIndex + 1))
    private readonly Dictionary<int, int> _scene3DShaderDispatchedLiveOverrideVersions = new();
    private readonly HashSet<int> _scene3DShaderReadyLiveOverrideMaterials = new();

    // Mesh states (FastUploaded -> FullReady upgrade only when needed) + dynamic meshes
    private readonly Dictionary<int, Scene3DShaderMeshTier> _scene3DShaderMeshTiers = new();
    private readonly HashSet<int> _scene3DShaderDispatchedFastMeshIndices = new();
    private readonly ConcurrentDictionary<int, byte> _scene3DShaderFastUploadedMeshIndices = new();
    private readonly SemaphoreSlim _scene3DShaderFastMeshConvertGate = new(
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)),
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)));
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderDispatchedSessionMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedSessionMeshKeys = new();
    private readonly Dictionary<int, Scene3DAnimatedMeshFrame> _scene3DShaderDispatchedAnimatedMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedAnimatedMeshKeys = new();
    private readonly ConcurrentDictionary<int, long> _scene3DShaderLatestDynamicMeshSeq = new();
    private readonly ConcurrentDictionary<(string Key, string Reason), byte> _scene3DShaderLoggedWarnings = new();

    // Lightweight GPU-uploaded texture metadata (ZERO retained CPU RGBA arrays!) + synchronized stream cache
    private readonly object _scene3DStreamCacheLock = new();
    private volatile Scene3DStreamTextureUsageMap? _scene3DShaderStreamUsageMap;
    private readonly ConcurrentDictionary<int, Scene3DFallbackTextureMetadata> _scene3DShaderFallbackTextureMeta = new();
    private readonly ConcurrentDictionary<int, Scene3DStagedFallbackTexture> _scene3DShaderStagedFallbackTextures = new();
    private volatile bool _scene3DShaderEnabledFlag;
    private volatile bool _scene3DShaderHadStreamedTexturesForSnapshot;
    private volatile bool _scene3DShaderNeedsPostStreamTextureResync;
    private volatile bool _scene3DShaderHadStreamedMeshesForSnapshot;
    private volatile bool _scene3DShaderNeedsPostStreamMeshResync;
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderPendingFastMeshes = new();
    private long _scene3DShaderPendingFastMeshBytes;
    private int _scene3DShaderFallbackTextureSeq;

    // Scene environment GPU state (lightmaps, reflection probes, skybox)
    private readonly HashSet<int> _scene3DShaderDeclaredLightmapIndices = new();
    private readonly HashSet<int> _scene3DShaderDeclaredDirLightmapIndices = new();
    private readonly HashSet<int> _scene3DShaderDeclaredShadowMaskIndices = new();
    private readonly HashSet<int> _scene3DShaderLoadedLightmapIndices = new();
    private Scene3DReflectionProbeBounds[] _scene3DShaderReflectionProbeBounds = Array.Empty<Scene3DReflectionProbeBounds>();
    private bool _scene3DShaderHasSkybox;

    private readonly Stopwatch _scene3DShaderClock = new();
    private Scene3DShaderDrawStateSnapshot _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
    private bool _scene3DShaderDrawStateDirty = true;
    private int _scene3DShaderNextMaterialKey;
    private int _scene3DShaderNextFallbackMaterialKey;
    private int _scene3DShaderEmittedWarningCount;
    private long _scene3DShaderDynamicMeshSeq;
    private bool _scene3DShaderHooksAttached;
    private bool _scene3DShaderGlHooksAttached;
    private bool _scene3DShaderPreparing;
    private bool _scene3DShaderAssetsChanged;
    private bool _scene3DShaderHasMoreToPrepare;
    private bool _scene3DShaderHasAnimatedVisibleDraws;
    private bool _scene3DShaderHasRenderedUnifiedFrame;
    private bool _scene3DShaderNeedsFrameRefresh;
    private bool _scene3DShaderWorkerCreatedWithSharedPresent;
    private long? _scene3DShaderWorkerAdapterLuid;
    private int _scene3DShaderGeneration;
    private long _scene3DShaderRenderSequence;
    private long _scene3DShaderLastAppliedRenderSequence;
    private long _scene3DShaderLastCapturedDirtyVersion = -1;
    private long _scene3DShaderLastAnimatedRenderTimestamp;
    private long _scene3DShaderLastStatusUpdateTimestamp;
    private int _scene3DShaderLastRenderedSignature;
    private int _scene3DShaderLastRenderedCount;
    private int _scene3DShaderLastRealDrawCount;
    private int _scene3DShaderLastFallbackDrawCount;
    private Scene3DDisplayMode _scene3DShaderLastDisplayMode = Scene3DDisplayMode.LitPbr;

    internal static int ResolveScene3DShaderPrepConcurrency(bool isAssetStreamingActive, int processorCount) =>
        isAssetStreamingActive ? 1 : Math.Max(1, Math.Min(4, processorCount));

    private static int Scene3DShaderMaxPrepConcurrency => Math.Max(1, Math.Min(4, Environment.ProcessorCount));

    private void InitializeScene3DShaderViewHooks()
    {
        if (_scene3DShaderHooksAttached)
        {
            EnsureScene3DShaderGlHooksAttached();
            return;
        }

        _scene3DShaderHooksAttached = true;
        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        ViewModel.Scene3DPreview.ShaderViewToggled += enabled =>
        {
            _scene3DShaderEnabledFlag = enabled;
            if (enabled)
            {
                StartScene3DShaderView();
            }
            else
            {
                StopScene3DShaderView();
            }
        };

        ViewModel.Scene3DPreview.ShaderViewSceneResetRequested += OnScene3DShaderViewSceneResetRequested;
        ViewModel.Scene3DPreview.ShaderOptionsChanged += OnScene3DShaderOptionsChanged;
        EnsureScene3DShaderGlHooksAttached();

        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            StartScene3DShaderView();
        }
    }

    private void EnsureScene3DShaderGlHooksAttached()
    {
        if (_scene3DShaderGlHooksAttached || GLPreviewControl == null)
        {
            return;
        }

        _scene3DShaderGlHooksAttached = true;
        GLPreviewControl.SceneShaderLiveUpdateRequested += OnScene3DShaderLiveUpdateRequested;
        GLPreviewControl.Scene3DMeshBatchReceived += OnScene3DShaderStreamedMeshBatch;
        GLPreviewControl.Scene3DTextureBatchReceived += OnScene3DShaderStreamedTextureBatch;
        GLPreviewControl.Scene3DGlFallbackSyncRequested += OnScene3DGlFallbackSyncRequested;
    }

    private void OnScene3DShaderOptionsChanged()
    {
        _scene3DShaderNeedsFrameRefresh = true;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        GLPreviewControl?.NotifySceneShaderOptionsChanged();
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);
        TickScene3DShaderView();
    }

    private void OnScene3DShaderLiveUpdateRequested()
    {
        if (!ViewModel.Scene3DPreview.IsShaderViewEnabled
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || IsWindowClosingOrClosed)
        {
            return;
        }

        TickScene3DShaderView();
    }

    private void OnScene3DShaderViewSceneResetRequested()
    {
        StopScene3DShaderView();
        if (ViewModel.Scene3DPreview.IsSceneModeActive
            && ViewModel.Scene3DPreview.IsShaderViewEnabled
            && ViewModel.Scene3DPreview.IsShaderViewAvailable
            && !IsWindowClosingOrClosed)
        {
            StartScene3DShaderView();
        }
    }

    private void StartScene3DShaderView()
    {
        EnsureScene3DShaderGlHooksAttached();
        if (!ViewModel.Scene3DPreview.IsShaderViewAvailable || IsWindowClosingOrClosed)
        {
            _scene3DShaderEnabledFlag = false;
            ViewModel.Scene3DPreview.IsShaderViewEnabled = false;
            return;
        }

        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        if (!ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            return;
        }

        _scene3DShaderClock.Restart();
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        _scene3DShaderNeedsFrameRefresh = true;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderLastDisplayMode = GetActiveScene3DDisplayMode();
        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
        _scene3DShaderTimer.Start();
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Preparing unified shaders...";
        TickScene3DShaderView();

        if (_scene3DShaderSnapshot == null)
        {
            Dispatcher.UIThread.Post(TickScene3DShaderView, DispatcherPriority.Render);
        }
    }

    private void StopScene3DShaderView(bool synchronousDispose = false)
    {
        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        _scene3DShaderGeneration++;
        _scene3DShaderTimer?.Stop();

        var previousCts = Interlocked.Exchange(ref _scene3DShaderPrepCts, null);
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        var worker = _scene3DShaderWorker;
        _scene3DShaderWorker = null;
        _scene3DShaderWorkerCreatedWithSharedPresent = false;
        _scene3DShaderWorkerAdapterLuid = null;
        var session = _scene3DShaderAssetSession;
        _scene3DShaderAssetSession = null;

        // Clear the GL control's pending frame synchronously BEFORE disposing the worker
        // so the GL render thread never dereferences a shared present handle from a torn-down device.
        GLPreviewControl?.SetScene3DShaderFrame(null);
        if (ViewModel.Scene3DPreview.IsSceneModeActive && !ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            GLPreviewControl?.RequestDeferredGlFallbackSyncIfNeeded();
        }

        if (worker != null)
        {
            worker.ClearPendingWork();
        }

        if (synchronousDispose)
        {
            if (worker != null)
            {
                try { worker.Dispose(); } catch { }
            }
            if (session != null)
            {
                try { session.Dispose(); } catch { }
            }
        }
        else if (worker != null || session != null)
        {
            _ = Task.Run(() =>
            {
                if (worker != null)
                {
                    try { worker.Dispose(); } catch { }
                }
                if (session != null)
                {
                    try { session.Dispose(); } catch { }
                }
            });
        }

        ClearScene3DShaderSceneState(clearStreamCaches: !ViewModel.Scene3DPreview.IsSceneModeActive);
        _scene3DShaderClock.Reset();
        ViewModel.Scene3DPreview.ShaderViewStatusText = string.Empty;
    }

    private void ClearScene3DShaderSceneState(bool clearStreamCaches = true)
    {
        _scene3DShaderSnapshot = null;
        _scene3DShaderMaterialKeys.Clear();
        _scene3DShaderMaterialStates.Clear();
        _scene3DShaderAnimatedMaterials.Clear();
        _scene3DShaderMaterialsRequiringFullMesh.Clear();
        _scene3DShaderFallbackMaterialKeys.Clear();
        _scene3DShaderFallbackMaterialItems.Clear();
        _scene3DShaderUploadedFallbackSignatures.Clear();
        _scene3DShaderReadyFallbackMaterials.Clear();
        _scene3DShaderDispatchedLiveOverrideVersions.Clear();
        _scene3DShaderReadyLiveOverrideMaterials.Clear();
        _scene3DShaderMeshTiers.Clear();
        _scene3DShaderDispatchedFastMeshIndices.Clear();
        _scene3DShaderFastUploadedMeshIndices.Clear();
        _scene3DShaderDispatchedSessionMeshes.Clear();
        _scene3DShaderUploadedSessionMeshKeys.Clear();
        _scene3DShaderDispatchedAnimatedMeshes.Clear();
        _scene3DShaderUploadedAnimatedMeshKeys.Clear();
        _scene3DShaderLatestDynamicMeshSeq.Clear();
        _scene3DShaderLoggedWarnings.Clear();
        _scene3DShaderDeclaredLightmapIndices.Clear();
        _scene3DShaderDeclaredDirLightmapIndices.Clear();
        _scene3DShaderDeclaredShadowMaskIndices.Clear();
        _scene3DShaderLoadedLightmapIndices.Clear();
        _scene3DShaderReflectionProbeBounds = Array.Empty<Scene3DReflectionProbeBounds>();
        _scene3DShaderHasSkybox = false;
        _scene3DShaderFallbackTextureMeta.Clear();
        Volatile.Write(ref _scene3DShaderFallbackTextureSeq, 0);

        if (clearStreamCaches)
        {
            lock (_scene3DStreamCacheLock)
            {
                _scene3DShaderStreamUsageMap = null;
                _scene3DShaderStagedFallbackTextures.Clear();
                _scene3DShaderHadStreamedTexturesForSnapshot = false;
                _scene3DShaderNeedsPostStreamTextureResync = false;
                _scene3DShaderHadStreamedMeshesForSnapshot = false;
                _scene3DShaderNeedsPostStreamMeshResync = false;
                _scene3DShaderPendingFastMeshes.Clear();
                _scene3DShaderPendingFastMeshBytes = 0;
            }
        }

        _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
        _scene3DShaderDrawStateDirty = true;
        Volatile.Write(ref _scene3DShaderNextMaterialKey, 0);
        Volatile.Write(ref _scene3DShaderNextFallbackMaterialKey, 0);
        Volatile.Write(ref _scene3DShaderEmittedWarningCount, 0);
        _scene3DShaderPreparing = false;
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderHasRenderedUnifiedFrame = false;
        _scene3DShaderNeedsFrameRefresh = false;
        _scene3DShaderRenderSequence = 0;
        _scene3DShaderLastAppliedRenderSequence = 0;
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastRenderedCount = 0;
        _scene3DShaderLastRealDrawCount = 0;
        _scene3DShaderLastFallbackDrawCount = 0;
        _scene3DShaderLastDisplayMode = Scene3DDisplayMode.LitPbr;
    }

    private Scene3DDisplayMode GetActiveScene3DDisplayMode()
    {
        if (GLPreviewControl != null)
        {
            return GLPreviewControl.ResolveCurrentScene3DDisplayMode();
        }

        int modeIndex = Math.Clamp(
            ViewModel.Scene3DPreview.SelectedDisplayModeIndex,
            0,
            (int)Scene3DDisplayMode.ShadingHeatmap);
        return (Scene3DDisplayMode)modeIndex;
    }

    private DispatcherTimer CreateScene3DShaderTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs) };
        timer.Tick += (_, _) => TickScene3DShaderView();
        return timer;
    }

    private static D3D11ShaderPreviewRenderer.SceneRenderer CreateScene3DShaderRenderer(
        long? preferredAdapterLuid,
        bool enableSharedPresent)
    {
        try
        {
            return new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent);
        }
        catch (Exception ex)
        {
            throw new Scene3DShaderDeviceInitializationException(ex.Message, ex);
        }
    }

    private static bool IsFatalShaderDeviceException(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is Scene3DShaderDeviceInitializationException
                or PlatformNotSupportedException
                or DllNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    private void HandleFatalScene3DShaderDeviceFailure(int generation, string reason)
    {
        if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
        {
            return;
        }

        LogScene3DShaderWarningOnce("device-init", reason, $"Scene shader view device initialization failed: {reason}");
        StopScene3DShaderView();
        GLPreviewControl?.RequestDeferredGlFallbackSyncIfNeeded();
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Real shaders unavailable: GPU shader backend could not be initialized.";
    }

    private void LogScene3DShaderWarningOnce(string key, string reason, string message)
    {
        if (!_scene3DShaderLoggedWarnings.TryAdd((key ?? string.Empty, reason ?? string.Empty), 0))
        {
            return;
        }

        if (Interlocked.Increment(ref _scene3DShaderEmittedWarningCount) <= Scene3DShaderMaxLoggedWarningsPerSession)
        {
            Logger.Warning(message);
        }
    }

    private Scene3DShaderDrawStateSnapshot GetOrBuildScene3DShaderDrawStateSnapshot()
    {
        if (!_scene3DShaderDrawStateDirty)
        {
            return _scene3DShaderDrawStateSnapshot;
        }

        var readyMeshes = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMeshTiers)
        {
            if (kvp.Value is Scene3DShaderMeshTier.FastUploaded or Scene3DShaderMeshTier.FullReady)
            {
                readyMeshes.Add(kvp.Key);
            }
        }

        _scene3DShaderDrawStateSnapshot = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState>(_scene3DShaderMaterialStates),
            new HashSet<int>(_scene3DShaderAnimatedMaterials),
            new HashSet<int>(_scene3DShaderReadyFallbackMaterials),
            new HashSet<int>(_scene3DShaderReadyLiveOverrideMaterials),
            readyMeshes,
            new HashSet<int>(_scene3DShaderUploadedSessionMeshKeys),
            new HashSet<int>(_scene3DShaderUploadedAnimatedMeshKeys),
            new HashSet<int>(_scene3DShaderLoadedLightmapIndices),
            _scene3DShaderReflectionProbeBounds);
        _scene3DShaderDrawStateDirty = false;
        return _scene3DShaderDrawStateSnapshot;
    }

    internal void OnScene3DShaderStreamedTextureBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch)
    {
        if (snapshot == null || batch == null || batch.Count == 0 || IsWindowClosingOrClosed)
        {
            return;
        }

        var usageMap = EnsureStreamCacheBoundToSnapshot(snapshot);
        _scene3DShaderHadStreamedTexturesForSnapshot = true;
        if (!_scene3DShaderEnabledFlag)
        {
            _scene3DShaderNeedsPostStreamTextureResync = true;
            return;
        }

        var validEntries = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var entry = batch[i];
            if (entry.TextureIndex < 0 || entry.Rgba == null || entry.Width <= 0 || entry.Height <= 0)
            {
                continue;
            }

            long expectedBytes = (long)entry.Width * entry.Height * 4;
            if (expectedBytes <= 0 || entry.Rgba.Length < expectedBytes)
            {
                continue;
            }

            validEntries.Add(entry);
        }

        if (validEntries.Count == 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !ReferenceEquals(snapshot, _scene3DShaderStreamUsageMap?.Snapshot))
            {
                return;
            }

            if (!ViewModel.Scene3DPreview.IsShaderViewEnabled)
            {
                // Mark that textures streamed while shader view was disabled so re-enabling backfills cleanly.
                _scene3DShaderNeedsPostStreamTextureResync = true;
                return;
            }

            if (_scene3DShaderWorker != null && ReferenceEquals(snapshot, _scene3DShaderSnapshot))
            {
                DispatchFallbackTextureGpuUploads(
                    _scene3DShaderWorker,
                    snapshot,
                    usageMap,
                    validEntries,
                    _scene3DShaderGeneration,
                    _scene3DShaderPrepCts?.Token ?? CancellationToken.None);
            }
            else
            {
                // Stage until the D3D11 worker initializes (immediately flushed & released on ResetWorkerForNewSnapshot).
                for (int i = 0; i < validEntries.Count; i++)
                {
                    var e = validEntries[i];
                    _scene3DShaderStagedFallbackTextures[e.TextureIndex] = new Scene3DStagedFallbackTexture(
                        e.Rgba, e.Width, e.Height, e.PreserveAlpha);
                }
            }
        }, DispatcherPriority.Background);
    }

    private void DispatchFallbackTextureGpuUploads(
        Scene3DShaderViewWorker worker,
        Scene3DPreviewSnapshot snapshot,
        Scene3DStreamTextureUsageMap usageMap,
        IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
        int generation,
        CancellationToken prepToken)
    {
        if (batch == null || batch.Count == 0)
        {
            return;
        }

        var srgbIndices = usageMap.SrgbIndices;
        var linearIndices = usageMap.LinearIndices;
        var baseMapIndices = usageMap.BaseMapIndices;
        int snapshotHash = RuntimeHelpers.GetHashCode(snapshot);

        _ = Task.Run(async () =>
        {
            var prepared = new List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)>(batch.Count);
            for (int i = 0; i < batch.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    return;
                }

                var entry = batch[i];
                bool isBaseMap = baseMapIndices.Contains(entry.TextureIndex);
                bool needSrgb = srgbIndices.Contains(entry.TextureIndex);
                bool needLinear = linearIndices.Contains(entry.TextureIndex);
                if (!needSrgb && !needLinear)
                {
                    needSrgb = true;
                }

                bool hasTransparent = (entry.PreserveAlpha || isBaseMap)
                    && MeshPreviewControl.HasTransparentPixels(entry.Rgba);

                string baseKey = $"scene-fb-tex:{snapshotHash}:{entry.TextureIndex}";
                byte[] bottomUp = FlipRgbaRowsVertically(entry.Rgba, entry.Width, entry.Height);
                ShaderPreviewTexture? srgbTex = needSrgb
                    ? CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: true, $"{baseKey}:srgb")
                    : null;
                ShaderPreviewTexture? linTex = needLinear
                    ? CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: false, $"{baseKey}:lin")
                    : null;
                prepared.Add((entry.TextureIndex, entry.Width, entry.Height, hasTransparent, entry.PreserveAlpha, srgbTex, linTex));
            }

            if (prepared.Count == 0)
            {
                return;
            }

            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        var item = prepared[i];
                        if (item.SrgbTex != null)
                        {
                            renderer.UploadFallbackSceneTexture(item.TextureIndex, item.SrgbTex, srgb: true);
                        }
                        if (item.LinearTex != null)
                        {
                            renderer.UploadFallbackSceneTexture(item.TextureIndex, item.LinearTex, srgb: false);
                        }
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                Dispatcher.UIThread.Post(() => HandleFatalScene3DShaderDeviceFailure(generation, ex.Message), DispatcherPriority.Background);
                return;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("fallback-tex-upload", ex.Message, $"Fallback PBR texture upload skipped: {ex.Message}");
                return;
            }

            // Retain ONLY lightweight metadata after GPU upload completes; CPU RGBA arrays are GC-eligible immediately.
            var uploadedMeta = new (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[prepared.Count];
            for (int i = 0; i < prepared.Count; i++)
            {
                var item = prepared[i];
                int version = Interlocked.Increment(ref _scene3DShaderFallbackTextureSeq);
                uploadedMeta[i] = (
                    item.TextureIndex,
                    new Scene3DFallbackTextureMetadata(
                        Width: item.Width,
                        Height: item.Height,
                        HasTransparentPixels: item.HasTransparentPixels,
                        PreserveAlpha: item.PreserveAlpha,
                        HasSrgbGpu: item.SrgbTex != null,
                        HasLinearGpu: item.LinearTex != null,
                        Version: version));
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < uploadedMeta.Length; i++)
                {
                    _scene3DShaderFallbackTextureMeta[uploadedMeta[i].TextureIndex] = uploadedMeta[i].Meta;
                }

                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Background);
        }, prepToken);
    }

    internal void OnScene3DShaderStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
    {
        if (snapshot == null || batch == null || batch.Count == 0 || IsWindowClosingOrClosed)
        {
            return;
        }

        EnsureStreamCacheBoundToSnapshot(snapshot);
        _scene3DShaderHadStreamedMeshesForSnapshot = true;
        if (!_scene3DShaderEnabledFlag)
        {
            _scene3DShaderNeedsPostStreamMeshResync = true;
            return;
        }

        var toUpload = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var entry = batch[i];
            if (entry.MeshIndex >= 0 && entry.Payload != null && entry.Payload.IsValid)
            {
                toUpload.Add(entry);
            }
        }

        if (toUpload.Count == 0)
        {
            return;
        }

        bool workerReadyForSnapshot = _scene3DShaderWorker != null && ReferenceEquals(_scene3DShaderSnapshot, snapshot);
        bool anyUncachedByStageLimit = !workerReadyForSnapshot && StagePendingFastMeshes(snapshot, toUpload);

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !ReferenceEquals(snapshot, _scene3DShaderStreamUsageMap?.Snapshot))
            {
                return;
            }

            if (!ViewModel.Scene3DPreview.IsShaderViewEnabled)
            {
                _scene3DShaderEnabledFlag = false;
                _scene3DShaderNeedsPostStreamMeshResync = true;
                return;
            }

            if (_scene3DShaderWorker == null || !ReferenceEquals(snapshot, _scene3DShaderSnapshot))
            {
                if (workerReadyForSnapshot)
                {
                    anyUncachedByStageLimit = StagePendingFastMeshes(snapshot, toUpload);
                }
                if (anyUncachedByStageLimit)
                {
                    _scene3DShaderNeedsPostStreamMeshResync = true;
                }
                TickScene3DShaderView();
                if (_scene3DShaderWorker == null || !ReferenceEquals(snapshot, _scene3DShaderSnapshot))
                {
                    return;
                }
            }

            DispatchFastFallbackMeshUploads(
                _scene3DShaderWorker,
                toUpload,
                _scene3DShaderGeneration,
                _scene3DShaderPrepCts?.Token ?? CancellationToken.None);
        }, DispatcherPriority.Render);
    }

    private bool StagePendingFastMeshes(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        bool anyUncachedByStageLimit = false;
        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot))
            {
                return false;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (_scene3DShaderPendingFastMeshes.ContainsKey(entry.MeshIndex))
                {
                    continue;
                }

                long bytes = entry.Payload.EstimatedCpuBytes;
                if (_scene3DShaderPendingFastMeshBytes + bytes <= Scene3DShaderMaxPendingFastMeshBytes)
                {
                    _scene3DShaderPendingFastMeshes[entry.MeshIndex] = entry.Payload;
                    _scene3DShaderPendingFastMeshBytes += bytes;
                }
                else
                {
                    anyUncachedByStageLimit = true;
                }
            }
        }

        return anyUncachedByStageLimit;
    }

    internal static Scene3DStreamTextureUsageMap BuildStreamTextureUsageMap(Scene3DPreviewSnapshot snapshot)
    {
        var srgb = new HashSet<int>();
        var linear = new HashSet<int>();
        var baseMaps = new HashSet<int>();
        var items = snapshot.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null) continue;
            if (item.TextureIndex >= 0)
            {
                baseMaps.Add(item.TextureIndex);
                srgb.Add(item.TextureIndex);
            }
            if (item.EmissionTextureIndex >= 0)
            {
                srgb.Add(item.EmissionTextureIndex);
            }
            if (item.NormalTextureIndex >= 0)
            {
                linear.Add(item.NormalTextureIndex);
            }
            if (item.MaskTextureIndex >= 0)
            {
                linear.Add(item.MaskTextureIndex);
            }
        }

        return new Scene3DStreamTextureUsageMap(snapshot, srgb, linear, baseMaps);
    }

    internal Scene3DStreamTextureUsageMap EnsureStreamCacheBoundToSnapshot(Scene3DPreviewSnapshot snapshot)
    {
        var existing = _scene3DShaderStreamUsageMap;
        if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
        {
            return existing;
        }

        lock (_scene3DStreamCacheLock)
        {
            existing = _scene3DShaderStreamUsageMap;
            if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
            {
                return existing;
            }

            // Build immutable texture classification sets BEFORE publishing the new snapshot binding
            // so concurrent streaming threads never observe empty/stale sRGB/Linear sets.
            var built = BuildStreamTextureUsageMap(snapshot);
            _scene3DShaderStagedFallbackTextures.Clear();
            _scene3DShaderHadStreamedTexturesForSnapshot = false;
            _scene3DShaderNeedsPostStreamTextureResync = false;
            _scene3DShaderHadStreamedMeshesForSnapshot = false;
            _scene3DShaderNeedsPostStreamMeshResync = false;
            _scene3DShaderPendingFastMeshes.Clear();
            _scene3DShaderPendingFastMeshBytes = 0;
            _scene3DShaderStreamUsageMap = built;
            return built;
        }
    }

    private bool TryGetPendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex, out Scene3DMeshGeometryPayload? payload)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot)
                && _scene3DShaderPendingFastMeshes.TryGetValue(meshIndex, out payload))
            {
                return true;
            }
        }

        payload = null;
        return false;
    }

    private void RemovePendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot)
                && _scene3DShaderPendingFastMeshes.Remove(meshIndex, out var removedPayload))
            {
                _scene3DShaderPendingFastMeshBytes = Math.Max(0L, _scene3DShaderPendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
            }
        }
    }

    private void RemovePendingFastMeshes(
        Scene3DPreviewSnapshot? snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        if (snapshot == null || entries.Count == 0)
        {
            return;
        }

        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot) || _scene3DShaderPendingFastMeshes.Count == 0)
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                if (_scene3DShaderPendingFastMeshes.Remove(entries[i].MeshIndex, out var removedPayload))
                {
                    _scene3DShaderPendingFastMeshBytes = Math.Max(0L, _scene3DShaderPendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
                }
            }
        }
    }

    private List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> SnapshotPendingFastMeshes(Scene3DPreviewSnapshot snapshot)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot) || _scene3DShaderPendingFastMeshes.Count == 0)
            {
                return new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(0);
            }

            var list = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(_scene3DShaderPendingFastMeshes.Count);
            foreach (var kvp in _scene3DShaderPendingFastMeshes)
            {
                list.Add((kvp.Key, kvp.Value));
            }
            return list;
        }
    }

    private void DispatchFastFallbackMeshUploads(
        Scene3DShaderViewWorker worker,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
        int generation,
        CancellationToken prepToken)
    {
        var activeSnap = _scene3DShaderSnapshot;
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>? eligible = null;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if ((!_scene3DShaderMeshTiers.TryGetValue(item.MeshIndex, out var tier) || tier == Scene3DShaderMeshTier.None)
                && _scene3DShaderDispatchedFastMeshIndices.Add(item.MeshIndex))
            {
                eligible ??= new List<(int, Scene3DMeshGeometryPayload)>(batch.Count);
                eligible.Add(item);
            }
        }

        if (eligible == null || eligible.Count == 0)
        {
            RemovePendingFastMeshes(activeSnap, batch);
            return;
        }

        _ = Task.Run(async () =>
        {
            List<int>? uploadedIndices = null;
            try
            {
                prepToken.ThrowIfCancellationRequested();
                var builtBatch = new List<(int MeshIndex, PreparedScene3DShaderMesh Built)>(eligible.Count);
                await _scene3DShaderFastMeshConvertGate.WaitAsync(prepToken).ConfigureAwait(false);
                try
                {
                    for (int i = 0; i < eligible.Count; i++)
                    {
                        if (prepToken.IsCancellationRequested)
                        {
                            return;
                        }

                        var (meshIndex, payload) = eligible[i];
                        try
                        {
                            var built = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
                            builtBatch.Add((meshIndex, built));
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    _scene3DShaderFastMeshConvertGate.Release();
                }

                if (builtBatch.Count == 0)
                {
                    return;
                }

                // Enqueue the entire incoming mesh batch in ONE worker upload item instead of 1 per mesh.
                uploadedIndices = await worker.EnqueueUploadAsync(renderer =>
                {
                    var applied = new List<int>(builtBatch.Count);
                    for (int i = 0; i < builtBatch.Count; i++)
                    {
                        var (meshIndex, built) = builtBatch[i];
                        if (!renderer.HasMesh(meshIndex))
                        {
                            renderer.AddMesh(meshIndex, built.Vertices, built.Indices);
                            applied.Add(meshIndex);
                        }
                    }
                    return applied;
                }, prepToken).ConfigureAwait(false);

                if (uploadedIndices.Count > 0)
                {
                    for (int i = 0; i < uploadedIndices.Count; i++)
                    {
                        _scene3DShaderFastUploadedMeshIndices[uploadedIndices[i]] = 0;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                RemovePendingFastMeshes(activeSnap, eligible);

                var capturedUploaded = uploadedIndices;
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                    {
                        return;
                    }

                    for (int i = 0; i < eligible.Count; i++)
                    {
                        _scene3DShaderDispatchedFastMeshIndices.Remove(eligible[i].MeshIndex);
                    }

                    if (capturedUploaded == null || capturedUploaded.Count == 0)
                    {
                        return;
                    }

                    bool anyAdded = false;
                    for (int i = 0; i < capturedUploaded.Count; i++)
                    {
                        int idx = capturedUploaded[i];
                        if (!_scene3DShaderMeshTiers.TryGetValue(idx, out var tier) || tier == Scene3DShaderMeshTier.None)
                        {
                            _scene3DShaderMeshTiers[idx] = Scene3DShaderMeshTier.FastUploaded;
                            anyAdded = true;
                        }
                    }

                    if (anyAdded)
                    {
                        _scene3DShaderDrawStateDirty = true;
                        _scene3DShaderAssetsChanged = true;
                        TickScene3DShaderView();
                    }
                }, DispatcherPriority.Render);
            }
        });
    }

    private void TickScene3DShaderView()
    {
        if (!ViewModel.Scene3DPreview.IsShaderViewEnabled
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || IsWindowClosingOrClosed
            || WindowState == WindowState.Minimized
            || GLPreviewControl == null
            || GLPreviewControl.IsScene3DRenderingPaused)
        {
            return;
        }

        var activeDisplayMode = GetActiveScene3DDisplayMode();
        bool displayModeChanged = activeDisplayMode != _scene3DShaderLastDisplayMode;
        if (!MeshPreviewControl.IsSceneShaderCompositeAllowed(activeDisplayMode))
        {
            _scene3DShaderLastDisplayMode = activeDisplayMode;
            _scene3DShaderNeedsFrameRefresh = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            if (displayModeChanged || _scene3DShaderLastRenderedCount != 0 || _scene3DShaderHasRenderedUnifiedFrame)
            {
                _scene3DShaderHasRenderedUnifiedFrame = false;
                GLPreviewControl.SetScene3DShaderFrame(null);
                UpdateScene3DShaderStatus(0, force: false);
            }
            return;
        }

        if (displayModeChanged)
        {
            _scene3DShaderLastDisplayMode = activeDisplayMode;
            _scene3DShaderNeedsFrameRefresh = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }

        // True live 60 FPS: NEVER suppress or stall while camera is moving; stay 0% CPU when static.
        long dirtyVersion = GLPreviewControl.SceneShaderDirtyVersion;
        bool needsAnimatedRefresh = _scene3DShaderHasAnimatedVisibleDraws
            && ElapsedMillisecondsSince(_scene3DShaderLastAnimatedRenderTimestamp) >= Scene3DShaderAnimatedIdleIntervalMs;
        bool needsMorePrep = _scene3DShaderHasMoreToPrepare && !_scene3DShaderPreparing;

        if (_scene3DShaderSnapshot != null
            && _scene3DShaderWorker != null
            && dirtyVersion == _scene3DShaderLastCapturedDirtyVersion
            && !_scene3DShaderAssetsChanged
            && !_scene3DShaderNeedsFrameRefresh
            && !needsAnimatedRefresh
            && !needsMorePrep)
        {
            return;
        }

        var request = GLPreviewControl.CaptureScene3DShaderViewRequest();
        if (request == null)
        {
            return;
        }

        var worker = _scene3DShaderWorker;
        bool zeroCopyUpgradedAfterGlInit = worker != null
            && GLPreviewControl.SupportsZeroCopyD3D11Interop
            && (!_scene3DShaderWorkerCreatedWithSharedPresent
                || _scene3DShaderWorkerAdapterLuid != GLPreviewControl.PreferredD3D11AdapterLuid);
        bool isNewSnapshot = false;
        if (worker == null
            || _scene3DShaderAssetSession == null
            || !ReferenceEquals(request.Snapshot, _scene3DShaderSnapshot)
            || zeroCopyUpgradedAfterGlInit)
        {
            isNewSnapshot = true;
            ResetWorkerForNewSnapshot(request.Snapshot);
            worker = _scene3DShaderWorker!;
        }

        var session = _scene3DShaderAssetSession!;
        bool dirtyChanged = isNewSnapshot || dirtyVersion != _scene3DShaderLastCapturedDirtyVersion;
        _scene3DShaderLastCapturedDirtyVersion = dirtyVersion;
        var prepToken = _scene3DShaderPrepCts?.Token ?? CancellationToken.None;
        int generation = _scene3DShaderGeneration;

        // Immediately sync Fallback PBR materials & live overrides so 100% of visible objects
        // render inside SceneRenderer from frame 1 (then upgrade seamlessly to real Unity shaders).
        SyncFallbackPbrMaterialsForVisibleItems(worker, request, generation, prepToken);
        SyncLiveOverrideFallbackMaterials(worker, request, generation, prepToken);

        if (!_scene3DShaderPreparing)
        {
            TryStartNextScene3DShaderPrepWave(worker, session, request, generation, prepToken);
        }

        SyncDynamicScene3DShaderMeshes(worker, request, generation, prepToken);

        if (!dirtyChanged
            && !_scene3DShaderAssetsChanged
            && !_scene3DShaderNeedsFrameRefresh
            && !needsAnimatedRefresh)
        {
            return;
        }

        var drawState = GetOrBuildScene3DShaderDrawStateSnapshot();
        bool canRenderUnified = drawState.HasAnyRenderablePair || _scene3DShaderHasSkybox || _scene3DShaderHasRenderedUnifiedFrame;
        if (!canRenderUnified)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            _scene3DShaderAssetsChanged = false;
            _scene3DShaderNeedsFrameRefresh = false;
            _scene3DShaderHasAnimatedVisibleDraws = false;
            UpdateScene3DShaderStatus(0, force: false);
            return;
        }

        bool forceRender = _scene3DShaderAssetsChanged || _scene3DShaderNeedsFrameRefresh || needsAnimatedRefresh;
        if (_scene3DShaderNeedsFrameRefresh)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderNeedsFrameRefresh = false;
        if (needsAnimatedRefresh)
        {
            _scene3DShaderLastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
        }

        bool enableShadows = ViewModel.Scene3DPreview.EnableShadows;
        bool enableSkybox = ViewModel.Scene3DPreview.EnableSkybox;
        bool enableFog = ViewModel.Scene3DPreview.EnableSceneFog;
        bool allowSharedPresent = GLPreviewControl.SupportsZeroCopyD3D11Interop;

        long renderSequence = ++_scene3DShaderRenderSequence;
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        var renderedViewProj = request.ViewRightHanded * request.ProjectionOpenGl;

        worker.ScheduleRender(
                (renderer, renderToken) => BuildAndRenderScene3DShaderFrame(
                    renderer,
                    request,
                    drawState,
                    activeDisplayMode,
                    enableShadows,
                    enableSkybox,
                    enableFog,
                    allowSharedPresent,
                    forceRender,
                    time,
                    renderToken),
                prepToken)
            .ContinueWith(task =>
            {
                if (task.IsCanceled)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scene3DShaderGeneration
                        || IsWindowClosingOrClosed
                        || !ViewModel.Scene3DPreview.IsShaderViewEnabled)
                    {
                        return;
                    }

                    if (task.IsCompletedSuccessfully)
                    {
                        var outcome = task.Result;
                        _scene3DShaderHasAnimatedVisibleDraws = outcome.HasAnimatedDraw;
                        if (outcome.HasAnimatedDraw && !outcome.Skipped)
                        {
                            _scene3DShaderLastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
                        }

                        if (outcome.Skipped)
                        {
                            return;
                        }

                        if (renderSequence < _scene3DShaderLastAppliedRenderSequence)
                        {
                            return;
                        }

                        if (!MeshPreviewControl.IsSceneShaderCompositeAllowed(GetActiveScene3DDisplayMode()))
                        {
                            _scene3DShaderNeedsFrameRefresh = true;
                            return;
                        }

                        _scene3DShaderLastAppliedRenderSequence = renderSequence;
                        if (outcome.Frame != null)
                        {
                            _scene3DShaderHasRenderedUnifiedFrame = true;
                        }
                        _scene3DShaderLastRealDrawCount = outcome.RealDrawCount;
                        _scene3DShaderLastFallbackDrawCount = outcome.FallbackDrawCount;
                        GLPreviewControl?.SetScene3DShaderFrame(outcome.Frame, renderedViewProj);
                        UpdateScene3DShaderStatus(outcome.Frame?.RenderedItemIndices.Count ?? 0, force: false);
                    }
                    else if (task.Exception != null)
                    {
                        var baseEx = task.Exception.GetBaseException();
                        if (baseEx is OperationCanceledException)
                        {
                            return;
                        }

                        if (IsFatalShaderDeviceException(baseEx))
                        {
                            HandleFatalScene3DShaderDeviceFailure(generation, baseEx.Message);
                        }
                        else
                        {
                            LogScene3DShaderWarningOnce(
                                "render-transient",
                                baseEx.Message,
                                $"Scene shader view frame skipped after transient error: {baseEx.Message}");
                        }
                    }
                }, DispatcherPriority.Render);
            }, TaskScheduler.Default);
    }

    internal static int ComputeScene3DShaderRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws) =>
        ComputeScene3DShaderRenderSignature(request, displayMode, draws, Scene3DShaderRenderOptions.LegacyDefault);

    internal static int ComputeScene3DShaderRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws,
        Scene3DShaderRenderOptions renderOptions)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(draws);

        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        hash.Add(request.OverrideVersion);
        hash.Add(displayMode);
        hash.Add(request.NearPlane);
        hash.Add(request.FarPlane);
        hash.Add(renderOptions.EnableShadows);
        hash.Add(renderOptions.EnableSkybox);
        hash.Add(renderOptions.EnableFog);
        hash.Add(renderOptions.UseSharedPresent);
        hash.Add(renderOptions.UnifiedMode);

        var lighting = request.EffectiveLighting;
        if (lighting != null)
        {
            hash.Add(1);
            hash.Add(lighting.UsingSceneLights);
            hash.Add(lighting.UseSceneLights);
            hash.Add(lighting.KeyLightDirection);
            hash.Add(lighting.KeyLightColor);
            hash.Add(lighting.FillLightDirection);
            hash.Add(lighting.FillLightColor);
            hash.Add(lighting.AmbientColor);
            hash.Add(lighting.AdditionalLights.Count);
        }
        else
        {
            hash.Add(0);
        }

        for (int i = 0; i < draws.Count; i++)
        {
            var draw = draws[i];
            hash.Add(draw.ItemIndex);
            hash.Add(draw.MaterialKey);
            hash.Add(draw.MeshKey);
            hash.Add(draw.IsFallbackPbr);
            hash.Add(draw.CastShadows);
            hash.Add(draw.ReceiveShadows);
            hash.Add(draw.LightmapIndex);
            hash.Add(draw.ReflectionProbeIndex);
            hash.Add(draw.ShadowPassOnly);
            hash.Add(draw.RenderingLayerMask);
            hash.Add(draw.WorldUnity);
        }

        return hash.ToHashCode();
    }

    private Scene3DShaderRenderOutcome BuildAndRenderScene3DShaderFrame(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DDisplayMode displayMode,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool allowSharedPresent,
        bool forceRender,
        float time,
        CancellationToken renderToken)
    {
        renderToken.ThrowIfCancellationRequested();

        var items = request.Items;
        var draws = new List<Scene3DShaderDraw>(items.Count);
        bool hasAnimatedDraw = false;
        int realDrawCount = 0;
        int fallbackDrawCount = 0;
        var probes = drawState.ReflectionProbes;

        for (int i = 0; i < items.Count; i++)
        {
            var visible = items[i];
            var item = visible.Item;

            int meshKey;
            if (drawState.UploadedAnimatedMeshes.Contains(item.Index))
            {
                meshKey = AnimatedShaderMeshKey(item.Index);
            }
            else if (drawState.UploadedSessionMeshes.Contains(item.MeshIndex))
            {
                meshKey = SessionShaderMeshKey(item.MeshIndex);
            }
            else if (drawState.ReadyMeshes.Contains(item.MeshIndex))
            {
                meshKey = item.MeshIndex;
            }
            else
            {
                continue;
            }

            int selectedMaterialKey;
            bool isFallbackPbr;
            bool isShadowOnly = item.IsShadowsOnly || visible.IsShadowOnlyCapture;
            bool isLiveEdited = !isShadowOnly
                && request.LiveEditedItemIndices != null
                && request.LiveEditedItemIndices.Contains(item.Index);

            if (isLiveEdited)
            {
                int liveKey = LiveOverrideFallbackMaterialKey(item.Index);
                if (drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
                {
                    selectedMaterialKey = liveKey;
                    isFallbackPbr = true;
                }
                else if (TryGetScene3DShaderFallbackMaterialKey(item, out int fbKey)
                    && drawState.ReadyFallbackMaterials.Contains(fbKey))
                {
                    selectedMaterialKey = fbKey;
                    isFallbackPbr = true;
                }
                else
                {
                    continue;
                }
            }
            else if (TryGetScene3DShaderRealMaterialKey(item, out int realMatKey, out _, out _, out _)
                && drawState.MaterialStates.TryGetValue(realMatKey, out var state)
                && state is Scene3DShaderAssetState.Ready or Scene3DShaderAssetState.InvalidTexture)
            {
                if (state == Scene3DShaderAssetState.InvalidTexture)
                {
                    continue;
                }
                selectedMaterialKey = realMatKey;
                isFallbackPbr = false;
            }
            else if (TryGetScene3DShaderFallbackMaterialKey(item, out int fallbackKey)
                && drawState.ReadyFallbackMaterials.Contains(fallbackKey))
            {
                selectedMaterialKey = fallbackKey;
                isFallbackPbr = true;
            }
            else
            {
                continue;
            }

            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded);
            bool hasEffectiveBounds = (visible.EffectiveWorldMaxRH - visible.EffectiveWorldMinRH).LengthSquared() > 1e-10f;
            var minRh = hasEffectiveBounds ? visible.EffectiveWorldMinRH : item.WorldMin;
            var maxRh = hasEffectiveBounds ? visible.EffectiveWorldMaxRH : item.WorldMax;
            var centerRh = (minRh + maxRh) * 0.5f;
            var worldCenterUnity = new System.Numerics.Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
            var worldBoundsExtentUnity = System.Numerics.Vector3.Abs(maxRh - minRh) * 0.5f;

            int lightmapIdx = (item.LightmapIndex >= 0 && drawState.ValidLightmaps.Contains(item.LightmapIndex))
                ? item.LightmapIndex
                : -1;
            bool useProbeRotation = !isFallbackPbr && renderer.UsesProbeRotation(selectedMaterialKey);
            int probeIdx = item.ReflectionProbeUsage != 0
                ? SelectReflectionProbeIndex(worldCenterUnity, probes, useProbeRotation)
                : -1;

            draws.Add(new Scene3DShaderDraw(
                ItemIndex: item.Index,
                MaterialKey: selectedMaterialKey,
                MeshKey: meshKey,
                WorldUnity: worldUnity,
                ViewDepth: visible.ViewDepth,
                IsFallbackPbr: isFallbackPbr,
                CastShadows: item.CastShadows,
                ReceiveShadows: item.ReceiveShadows,
                LightmapIndex: lightmapIdx,
                LightmapScaleOffset: item.LightmapScaleOffset,
                ReflectionProbeIndex: probeIdx,
                WorldCenterUnity: worldCenterUnity,
                WorldBoundsExtentUnity: worldBoundsExtentUnity,
                ShadowPassOnly: visible.IsShadowOnlyCapture,
                RenderingLayerMask: item.RenderingLayerMask));

            if (!isShadowOnly)
            {
                if (isFallbackPbr)
                {
                    fallbackDrawCount++;
                }
                else
                {
                    realDrawCount++;
                    if (drawState.AnimatedMaterials.Contains(selectedMaterialKey))
                    {
                        hasAnimatedDraw = true;
                    }
                }
            }
        }

        bool useSharedPresent = allowSharedPresent && renderer.SupportsSharedPresent;
        var renderOptions = new Scene3DShaderRenderOptions(
            EnableShadows: enableShadows,
            EnableSkybox: enableSkybox,
            EnableFog: enableFog,
            UseSharedPresent: useSharedPresent,
            RequireCpuReadback: !useSharedPresent,
            UnifiedMode: true);

        int signature = ComputeScene3DShaderRenderSignature(request, displayMode, draws, renderOptions);
        if (draws.Count == 0 && !renderer.HasSkyboxMaterial && !_scene3DShaderHasRenderedUnifiedFrame)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
            return new Scene3DShaderRenderOutcome(Skipped: false, Frame: null, HasAnimatedDraw: false, Signature: signature, RealDrawCount: 0, FallbackDrawCount: 0);
        }

        if (!forceRender && signature == Volatile.Read(ref _scene3DShaderLastRenderedSignature))
        {
            return new Scene3DShaderRenderOutcome(Skipped: true, Frame: null, HasAnimatedDraw: hasAnimatedDraw, Signature: signature, RealDrawCount: realDrawCount, FallbackDrawCount: fallbackDrawCount);
        }

        renderToken.ThrowIfCancellationRequested();
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            request.ViewRightHanded,
            request.ProjectionOpenGl,
            request.EyeRightHanded);
        var frame = renderer.Render(
            draws,
            view,
            projection,
            eye,
            request.PixelWidth,
            request.PixelHeight,
            time,
            renderToken,
            renderOptions,
            sceneLighting: request.EffectiveLighting,
            cameraNear: request.NearPlane,
            cameraFar: request.FarPlane);
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
        return new Scene3DShaderRenderOutcome(
            Skipped: false,
            Frame: frame,
            HasAnimatedDraw: hasAnimatedDraw,
            Signature: signature,
            RealDrawCount: realDrawCount,
            FallbackDrawCount: fallbackDrawCount);
    }

    private void ResetWorkerForNewSnapshot(Scene3DPreviewSnapshot snapshot)
    {
        _scene3DShaderGeneration++;

        var previousCts = Interlocked.Exchange(ref _scene3DShaderPrepCts, new CancellationTokenSource());
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        // Clear GL's pending frame synchronously BEFORE scheduling async worker disposal so
        // the GL render thread never attempts to wrap or bind a shared handle from a disposed device.
        GLPreviewControl?.SetScene3DShaderFrame(null);

        var oldWorker = _scene3DShaderWorker;
        var oldSession = _scene3DShaderAssetSession;
        if (oldWorker != null)
        {
            oldWorker.ClearPendingWork();
        }

        if (oldWorker != null || oldSession != null)
        {
            _ = Task.Run(() =>
            {
                if (oldWorker != null)
                {
                    try { oldWorker.Dispose(); } catch { }
                }
                if (oldSession != null)
                {
                    try { oldSession.Dispose(); } catch { }
                }
            });
        }

        bool preserveStreamCache = ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot);
        ClearScene3DShaderSceneState(clearStreamCaches: !preserveStreamCache);
        var usageMap = EnsureStreamCacheBoundToSnapshot(snapshot);

        long? preferredLuid = GLPreviewControl?.PreferredD3D11AdapterLuid;
        bool enableSharedPresent = GLPreviewControl?.SupportsZeroCopyD3D11Interop == true;
        _scene3DShaderWorkerCreatedWithSharedPresent = enableSharedPresent;
        _scene3DShaderWorkerAdapterLuid = preferredLuid;
        _scene3DShaderWorker = new Scene3DShaderViewWorker(() => CreateScene3DShaderRenderer(preferredLuid, enableSharedPresent));
        _scene3DShaderAssetSession = new Scene3DShaderAssetSession(
            assetsManager,
            ResolveSceneDependencyDiskPath,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            isProjectScanComplete: () => currentScanResult != null && !isBuildingAssetStructures && !isBuildingLazyConnections);
        _scene3DShaderSnapshot = snapshot;

        // Pre-index declared lightmap capabilities synchronously so wave-1 shaders pick exact keywords.
        if (snapshot.Lightmaps is { Count: > 0 } lightmaps)
        {
            for (int i = 0; i < lightmaps.Count; i++)
            {
                var lm = lightmaps[i];
                if (lm == null || lm.Index < 0 || !lm.ColorLightmap.IsValid)
                {
                    continue;
                }

                _scene3DShaderDeclaredLightmapIndices.Add(lm.Index);
                if (lm.DirLightmap.IsValid)
                {
                    _scene3DShaderDeclaredDirLightmapIndices.Add(lm.Index);
                }
                if (lm.ShadowMask.IsValid)
                {
                    _scene3DShaderDeclaredShadowMaskIndices.Add(lm.Index);
                }
            }
        }

        var prepToken = _scene3DShaderPrepCts!.Token;
        int generation = _scene3DShaderGeneration;

        // Immediately flush any staged textures that streamed before the worker initialized (releasing CPU bytes!).
        HashSet<int>? stagedTextureIndices = null;
        if (!_scene3DShaderStagedFallbackTextures.IsEmpty)
        {
            var initialTexBatch = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(_scene3DShaderStagedFallbackTextures.Count);
            foreach (var kvp in _scene3DShaderStagedFallbackTextures)
            {
                if (_scene3DShaderStagedFallbackTextures.TryRemove(kvp.Key, out var staged))
                {
                    initialTexBatch.Add((kvp.Key, staged.Rgba, staged.Width, staged.Height, staged.PreserveAlpha));
                    stagedTextureIndices ??= new HashSet<int>();
                    stagedTextureIndices.Add(kvp.Key);
                }
            }
            if (initialTexBatch.Count > 0)
            {
                DispatchFallbackTextureGpuUploads(_scene3DShaderWorker, snapshot, usageMap, initialTexBatch, generation, prepToken);
            }
        }

        // If the worker was recreated on the same snapshot after textures already streamed (e.g. zero-copy
        // upgrade after GL init or toggling Shaders OFF->ON), ensure previously streamed textures 0..K are
        // backfilled cleanly (immediately if streaming finished, or right after streaming finishes if mid-stream!).
        if (preserveStreamCache
            && (_scene3DShaderHadStreamedTexturesForSnapshot || _scene3DShaderNeedsPostStreamTextureResync)
            && snapshot.UniqueTextureCount > 0)
        {
            _scene3DShaderNeedsPostStreamTextureResync = true;
            if (!IsScene3DAssetStreamingActive)
            {
                TryStartScene3DShaderMissingTextureBackfill(snapshot, generation, prepToken, stagedTextureIndices);
            }
        }

        // Immediately flush any fast mesh payloads that streamed before the worker initialized.
        HashSet<int>? stagedMeshIndices = null;
        var initialFastBatch = SnapshotPendingFastMeshes(snapshot);
        if (initialFastBatch.Count > 0)
        {
            stagedMeshIndices = new HashSet<int>(initialFastBatch.Count);
            for (int i = 0; i < initialFastBatch.Count; i++)
            {
                stagedMeshIndices.Add(initialFastBatch[i].MeshIndex);
            }
            DispatchFastFallbackMeshUploads(_scene3DShaderWorker, initialFastBatch, generation, prepToken);
        }

        // If the worker was recreated on the same snapshot after meshes already streamed (e.g. zero-copy
        // upgrade after GL init or toggling Shaders OFF->ON), backfill any already-streamed meshes that
        // were evicted from the fast staging cache so the scene repopulates progressively at full speed.
        if (preserveStreamCache
            && (_scene3DShaderHadStreamedMeshesForSnapshot || _scene3DShaderNeedsPostStreamMeshResync)
            && snapshot.UniqueMeshCount > 0)
        {
            _scene3DShaderNeedsPostStreamMeshResync = true;
            if (!IsScene3DMeshStreamingActive)
            {
                TryStartScene3DShaderMissingMeshBackfill(snapshot, generation, prepToken, stagedMeshIndices);
            }
        }

        // Load Skybox, Environment Reflection, Lightmaps, and ReflectionProbes off the UI thread.
        StartScene3DShaderEnvironmentLoadAsync(_scene3DShaderWorker, _scene3DShaderAssetSession, snapshot, generation, prepToken);
    }

    private void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot == null || IsWindowClosingOrClosed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !ViewModel.Scene3DPreview.IsShaderViewEnabled
                || _scene3DShaderWorker == null
                || !ReferenceEquals(snapshot, _scene3DShaderSnapshot)
                || IsScene3DMeshStreamingActive)
            {
                return;
            }

            if (_scene3DShaderNeedsPostStreamMeshResync)
            {
                TryStartScene3DShaderMissingMeshBackfill(
                    snapshot,
                    _scene3DShaderGeneration,
                    _scene3DShaderPrepCts?.Token ?? CancellationToken.None,
                    alreadyQueuedIndices: null);
            }

            _scene3DShaderHasMoreToPrepare = true;
            TickScene3DShaderView();
        }, DispatcherPriority.Render);
    }

    private void TryStartScene3DShaderMissingMeshBackfill(
        Scene3DPreviewSnapshot snapshot,
        int generation,
        CancellationToken prepToken,
        HashSet<int>? alreadyQueuedIndices)
    {
        if (snapshot == null || snapshot.UniqueMeshCount <= 0 || IsWindowClosingOrClosed)
        {
            _scene3DShaderNeedsPostStreamMeshResync = false;
            return;
        }

        _scene3DShaderNeedsPostStreamMeshResync = false;
        var skipIndices = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMeshTiers)
        {
            if (kvp.Value != Scene3DShaderMeshTier.None)
            {
                skipIndices.Add(kvp.Key);
            }
        }
        foreach (int idx in _scene3DShaderDispatchedFastMeshIndices)
        {
            skipIndices.Add(idx);
        }
        if (alreadyQueuedIndices != null)
        {
            foreach (int idx in alreadyQueuedIndices)
            {
                skipIndices.Add(idx);
            }
        }

        _ = Task.Run(() =>
        {
            try
            {
                Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                    mainAssetsManager: assetsManager,
                    snapshot: snapshot,
                    resolveDiskPathByFileName: ResolveSceneDependencyDiskPath,
                    onMeshBatch: batch =>
                    {
                        if (!prepToken.IsCancellationRequested && generation == Volatile.Read(ref _scene3DShaderGeneration) && !IsWindowClosingOrClosed)
                        {
                            OnScene3DShaderStreamedMeshBatch(snapshot, batch);
                        }
                    },
                    getPendingUploadBytes: null,
                    cancellationToken: prepToken,
                    meshIndexFilter: idx =>
                        !skipIndices.Contains(idx)
                        && !_scene3DShaderFastUploadedMeshIndices.ContainsKey(idx));
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, prepToken);
    }

    private void OnScene3DAssetStreamingCompleted(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot == null || IsWindowClosingOrClosed || !_scene3DShaderNeedsPostStreamTextureResync)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !_scene3DShaderNeedsPostStreamTextureResync
                || !ViewModel.Scene3DPreview.IsShaderViewEnabled
                || _scene3DShaderWorker == null
                || !ReferenceEquals(snapshot, _scene3DShaderSnapshot)
                || IsScene3DAssetStreamingActive)
            {
                return;
            }

            TryStartScene3DShaderMissingTextureBackfill(
                snapshot,
                _scene3DShaderGeneration,
                _scene3DShaderPrepCts?.Token ?? CancellationToken.None,
                alreadyQueuedIndices: null);
        }, DispatcherPriority.Background);
    }

    private void TryStartScene3DShaderMissingTextureBackfill(
        Scene3DPreviewSnapshot snapshot,
        int generation,
        CancellationToken prepToken,
        HashSet<int>? alreadyQueuedIndices)
    {
        if (snapshot == null || snapshot.UniqueTextureCount <= 0 || IsWindowClosingOrClosed)
        {
            _scene3DShaderNeedsPostStreamTextureResync = false;
            return;
        }

        _scene3DShaderNeedsPostStreamTextureResync = false;
        _ = Task.Run(() =>
        {
            try
            {
                StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => prepToken.IsCancellationRequested || generation != _scene3DShaderGeneration || IsWindowClosingOrClosed,
                    textureIndexFilter: idx =>
                        !_scene3DShaderFallbackTextureMeta.ContainsKey(idx)
                        && (alreadyQueuedIndices == null || !alreadyQueuedIndices.Contains(idx)));
            }
            catch
            {
            }
        }, prepToken);
    }

    private void StartScene3DShaderEnvironmentLoadAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        int generation,
        CancellationToken prepToken)
    {
        bool hasEnv = snapshot.Environment != null;
        bool hasLightmaps = snapshot.Lightmaps is { Count: > 0 };
        bool hasProbes = snapshot.ReflectionProbes is { Count: > 0 };
        if (!hasEnv && !hasLightmaps && !hasProbes)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool hasSkybox = false;
            var loadedLightmapIndices = new List<int>();
            var probeBoundsList = new List<Scene3DReflectionProbeBounds>();
            bool anyEnvUploaded = false;
            string? fatalError = null;

            try
            {
                var cache = ShaderPreviewSceneCache.Shared;
                var env = snapshot.Environment;

                // 1. Real Scene Skybox material
                if (env?.SkyboxMaterial is { IsValid: true } skyboxRef)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var skyboxScene = session.TryPrepareSkyboxMaterial(skyboxRef, prepToken, cache);
                        if (skyboxScene != null)
                        {
                            await worker.EnqueueUploadAsync(r => r.SetSkyboxMaterial(skyboxScene), prepToken).ConfigureAwait(false);
                            hasSkybox = true;
                            anyEnvUploaded = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:skybox", ex.Message, $"Scene skybox could not be prepared: {ex.Message}");
                    }
                }

                // 2. Environment Reflection Cubemap (Custom when DefaultReflectionMode == 1, else GeneratedSkyboxReflection)
                if (env != null)
                {
                    prepToken.ThrowIfCancellationRequested();
                    Scene3DAssetRef reflRef = env.DefaultReflectionMode == 1 && env.CustomReflectionTexture.IsValid
                        ? env.CustomReflectionTexture
                        : (env.GeneratedSkyboxReflectionTexture.IsValid
                            ? env.GeneratedSkyboxReflectionTexture
                            : env.CustomReflectionTexture);
                    if (reflRef.IsValid)
                    {
                        try
                        {
                            var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: true, cache, prepToken, out var reflFormat);
                            if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                            {
                                // Pass base intensity 1.0 here because SceneRenderer.ResolveFrameEnvironmentAndBakeIbl
                                // applies env.ReflectionIntensity dynamically each frame (avoiding squaring intensity).
                                await worker.EnqueueUploadAsync(
                                    r => r.SetEnvironmentReflection(reflTex, reflFormat, intensity: 1f),
                                    prepToken).ConfigureAwait(false);
                                anyEnvUploaded = true;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                        {
                            fatalError = ex.Message;
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogScene3DShaderWarningOnce("env:reflection", ex.Message, $"Scene environment reflection cubemap skipped: {ex.Message}");
                        }
                    }
                }

                // 3. Lightmaps (Color, Dir, ShadowMask)
                if (snapshot.Lightmaps is { Count: > 0 } lightmaps)
                {
                    var gpuLightmaps = new List<Scene3DLightmapGpuEntry>(lightmaps.Count);
                    for (int i = 0; i < lightmaps.Count; i++)
                    {
                        prepToken.ThrowIfCancellationRequested();
                        var entry = lightmaps[i];
                        if (entry == null || entry.Index < 0 || !entry.ColorLightmap.IsValid)
                        {
                            continue;
                        }

                        try
                        {
                            var colorTex = session.TryPrepareTexture(entry.ColorLightmap, linearColorSpace: true, cache, prepToken, out var colorFormat);
                            if (colorTex == null || colorTex.Dimension != ShaderPreviewTextureDimension.Texture2D)
                            {
                                continue;
                            }

                            var dirTex = entry.DirLightmap.IsValid
                                ? session.TryPrepareTexture(entry.DirLightmap, linearColorSpace: true, cache, prepToken, out _)
                                : null;
                            if (dirTex != null && dirTex.Dimension != ShaderPreviewTextureDimension.Texture2D)
                            {
                                dirTex = null;
                            }

                            var maskTex = entry.ShadowMask.IsValid
                                ? session.TryPrepareTexture(entry.ShadowMask, linearColorSpace: true, cache, prepToken, out _)
                                : null;
                            if (maskTex != null && maskTex.Dimension != ShaderPreviewTextureDimension.Texture2D)
                            {
                                maskTex = null;
                            }

                            gpuLightmaps.Add(new Scene3DLightmapGpuEntry(entry.Index, colorTex, colorFormat, dirTex, maskTex));
                            loadedLightmapIndices.Add(entry.Index);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogScene3DShaderWarningOnce($"env:lm:{entry.Index}", ex.Message, $"Scene lightmap {entry.Index} skipped: {ex.Message}");
                        }
                    }

                    if (gpuLightmaps.Count > 0)
                    {
                        await worker.EnqueueUploadAsync(r => r.SetLightmaps(gpuLightmaps), prepToken).ConfigureAwait(false);
                        anyEnvUploaded = true;
                    }
                }

                // 4. ReflectionProbes (RH -> Unity LH -X bounds)
                if (snapshot.ReflectionProbes is { Count: > 0 } probes)
                {
                    var gpuProbes = new List<Scene3DReflectionProbeGpuEntry>(probes.Count);
                    for (int i = 0; i < probes.Count; i++)
                    {
                        prepToken.ThrowIfCancellationRequested();
                        var probe = probes[i];
                        if (probe == null || !probe.IsEnabled || !probe.EffectiveTexture.IsValid)
                        {
                            continue;
                        }

                        try
                        {
                            var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: true, cache, prepToken, out var cubeFormat);
                            if (cubeTex is not { Dimension: ShaderPreviewTextureDimension.Cube })
                            {
                                continue;
                            }

                            var gpuEntry = ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out var bounds);
                            gpuProbes.Add(gpuEntry);
                            probeBoundsList.Add(bounds);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogScene3DShaderWarningOnce($"env:probe:{i}", ex.Message, $"Reflection probe '{probe.Name}' skipped: {ex.Message}");
                        }
                    }

                    if (gpuProbes.Count > 0)
                    {
                        await worker.EnqueueUploadAsync(r => r.SetReflectionProbes(gpuProbes), prepToken).ConfigureAwait(false);
                        anyEnvUploaded = true;
                    }
                }

                session.TrimToCapacity();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                fatalError ??= ex.Message;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("env:load", ex.Message, $"Scene environment setup skipped: {ex.Message}");
            }

            string? capturedFatal = fatalError;
            var capturedProbes = probeBoundsList.ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                if (capturedFatal != null)
                {
                    HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                    return;
                }

                _scene3DShaderHasSkybox = hasSkybox;
                _scene3DShaderLoadedLightmapIndices.Clear();
                for (int i = 0; i < loadedLightmapIndices.Count; i++)
                {
                    _scene3DShaderLoadedLightmapIndices.Add(loadedLightmapIndices[i]);
                }
                _scene3DShaderReflectionProbeBounds = capturedProbes;

                if (anyEnvUploaded)
                {
                    _scene3DShaderDrawStateDirty = true;
                    _scene3DShaderAssetsChanged = true;
                    UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);
                    TickScene3DShaderView();
                }
            }, DispatcherPriority.Background);
        }, prepToken);
    }

    internal static Scene3DFallbackMaterialTextureSignature ComputeFallbackMaterialTextureSignature(
        Scene3DRenderItem item,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        int baseVer = item.TextureIndex >= 0 && textureMeta.TryGetValue(item.TextureIndex, out var bm) ? bm.Version : 0;
        int normVer = item.NormalTextureIndex >= 0 && textureMeta.TryGetValue(item.NormalTextureIndex, out var nm) ? nm.Version : 0;
        int maskVer = item.MaskTextureIndex >= 0 && textureMeta.TryGetValue(item.MaskTextureIndex, out var mm) ? mm.Version : 0;
        int emisVer = item.EmissionTextureIndex >= 0 && textureMeta.TryGetValue(item.EmissionTextureIndex, out var em) ? em.Version : 0;
        return new Scene3DFallbackMaterialTextureSignature(baseVer, normVer, maskVer, emisVer);
    }

    internal static List<(int FallbackKey, Scene3DRenderItem Item)> CollectDirtyFallbackPbrMaterials(
        IReadOnlyList<Scene3DShaderViewItem> visibleItems,
        Func<Scene3DRenderItem, int> getFallbackKey,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata> textureMeta,
        IDictionary<int, Scene3DFallbackMaterialTextureSignature> uploadedSignatures)
    {
        List<(int FallbackKey, Scene3DRenderItem Item)>? pendingUploads = null;
        HashSet<int>? seenKeys = null;

        for (int i = 0; i < visibleItems.Count; i++)
        {
            var item = visibleItems[i].Item;
            int fallbackKey = getFallbackKey(item);
            if (fallbackKey == 0)
            {
                continue;
            }

            if (seenKeys != null && !seenKeys.Add(fallbackKey))
            {
                continue;
            }

            var currentSig = ComputeFallbackMaterialTextureSignature(item, textureMeta);
            if (uploadedSignatures.TryGetValue(fallbackKey, out var uploadedSig) && uploadedSig == currentSig)
            {
                seenKeys ??= new HashSet<int>();
                seenKeys.Add(fallbackKey);
                continue;
            }

            seenKeys ??= new HashSet<int>();
            seenKeys.Add(fallbackKey);
            uploadedSignatures[fallbackKey] = currentSig;
            pendingUploads ??= new List<(int, Scene3DRenderItem)>(16);
            pendingUploads.Add((fallbackKey, item));
        }

        return pendingUploads ?? new List<(int FallbackKey, Scene3DRenderItem Item)>(0);
    }

    private void SyncFallbackPbrMaterialsForVisibleItems(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var pendingUploads = CollectDirtyFallbackPbrMaterials(
            request.Items,
            item => TryGetScene3DShaderFallbackMaterialKey(item, out int key) ? key : 0,
            _scene3DShaderFallbackTextureMeta,
            _scene3DShaderUploadedFallbackSignatures);

        if (pendingUploads.Count == 0)
        {
            return;
        }

        for (int i = 0; i < pendingUploads.Count; i++)
        {
            _scene3DShaderFallbackMaterialItems[pendingUploads[i].FallbackKey] = pendingUploads[i].Item;
        }

        var metaSnapshot = _scene3DShaderFallbackTextureMeta;
        var batchToUpload = pendingUploads;
        _ = Task.Run(async () =>
        {
            var prepared = new List<(int Key, FallbackPbrMaterialData Data)>(batchToUpload.Count);
            for (int i = 0; i < batchToUpload.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    return;
                }

                var (key, item) = batchToUpload[i];
                var data = BuildFallbackPbrMaterialData(item, liveOverride: null, metaSnapshot, sessionTextureOverrides: null);
                prepared.Add((key, data));
            }

            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        renderer.SetFallbackMaterial(prepared[i].Key, prepared[i].Data);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                Dispatcher.UIThread.Post(() => HandleFatalScene3DShaderDeviceFailure(generation, ex.Message), DispatcherPriority.Background);
                return;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("fallback-pbr-upload", ex.Message, $"Fallback PBR upload skipped: {ex.Message}");
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < prepared.Count; i++)
                {
                    _scene3DShaderReadyFallbackMaterials.Add(prepared[i].Key);
                }

                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Render);
        }, prepToken);
    }

    private void SyncLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var liveIndices = request.LiveEditedItemIndices;
        if (liveIndices == null || liveIndices.Count == 0)
        {
            if (_scene3DShaderDispatchedLiveOverrideVersions.Count > 0)
            {
                var keysToRemove = _scene3DShaderDispatchedLiveOverrideVersions.Keys.ToArray();
                _scene3DShaderDispatchedLiveOverrideVersions.Clear();
                _scene3DShaderReadyLiveOverrideMaterials.Clear();
                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                _ = worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < keysToRemove.Length; i++)
                    {
                        renderer.RemoveFallbackMaterial(keysToRemove[i]);
                    }
                }, prepToken);
            }
            return;
        }

        List<(int LiveKey, Scene3DRenderItem Item, MaterialLivePreviewOverride? MaterialOverride)>? updates = null;
        var activeKeys = new HashSet<int>(liveIndices.Count);

        var items = request.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            if (!liveIndices.Contains(item.Index))
            {
                continue;
            }

            int liveKey = LiveOverrideFallbackMaterialKey(item.Index);
            activeKeys.Add(liveKey);
            var texSig = ComputeFallbackMaterialTextureSignature(item, _scene3DShaderFallbackTextureMeta);
            int combinedVersion = HashCode.Combine(request.OverrideVersion, texSig);
            if (_scene3DShaderDispatchedLiveOverrideVersions.TryGetValue(liveKey, out int prevVer) && prevVer == combinedVersion)
            {
                continue;
            }

            _scene3DShaderDispatchedLiveOverrideVersions[liveKey] = combinedVersion;
            var matOverride = ResolveLiveMaterialOverrideForItem(item, request.LiveMaterialOverride, request.SessionMaterialOverrides);
            updates ??= new List<(int, Scene3DRenderItem, MaterialLivePreviewOverride?)>(liveIndices.Count);
            updates.Add((liveKey, item, matOverride));
        }

        List<int>? removals = null;
        foreach (int existingKey in _scene3DShaderDispatchedLiveOverrideVersions.Keys.ToArray())
        {
            if (!activeKeys.Contains(existingKey))
            {
                _scene3DShaderDispatchedLiveOverrideVersions.Remove(existingKey);
                _scene3DShaderReadyLiveOverrideMaterials.Remove(existingKey);
                removals ??= new List<int>();
                removals.Add(existingKey);
            }
        }

        if (removals != null && removals.Count > 0)
        {
            _scene3DShaderDrawStateDirty = true;
            _scene3DShaderAssetsChanged = true;
            var removedCopy = removals;
            _ = worker.EnqueueUploadAsync(renderer =>
            {
                for (int i = 0; i < removedCopy.Count; i++)
                {
                    renderer.RemoveFallbackMaterial(removedCopy[i]);
                }
            }, prepToken);
        }

        if (updates == null || updates.Count == 0)
        {
            return;
        }

        var metaSnapshot = _scene3DShaderFallbackTextureMeta;
        var sessionTexOverrides = request.SessionTextureOverrides;
        var updatesCopy = updates;
        _ = Task.Run(async () =>
        {
            var prepared = new List<(int Key, FallbackPbrMaterialData Data)>(updatesCopy.Count);
            for (int i = 0; i < updatesCopy.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    return;
                }

                var (liveKey, item, matOverride) = updatesCopy[i];
                var data = BuildFallbackPbrMaterialData(item, matOverride, metaSnapshot, sessionTexOverrides);
                prepared.Add((liveKey, data));
            }

            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        renderer.SetFallbackMaterial(prepared[i].Key, prepared[i].Data);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < prepared.Count; i++)
                {
                    if (_scene3DShaderDispatchedLiveOverrideVersions.ContainsKey(prepared[i].Key))
                    {
                        _scene3DShaderReadyLiveOverrideMaterials.Add(prepared[i].Key);
                    }
                }

                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Render);
        }, prepToken);
    }

    private static MaterialLivePreviewOverride? ResolveLiveMaterialOverrideForItem(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? activeLive,
        IReadOnlyDictionary<Scene3DEditKey, MaterialLivePreviewOverride>? sessionOverrides)
    {
        if (activeLive != null && MaterialLivePreviewService.MatchesSceneItem(item, activeLive))
        {
            return activeLive;
        }

        if (sessionOverrides != null && item.MaterialPathId != 0)
        {
            var key = Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId);
            if (sessionOverrides.TryGetValue(key, out var found))
            {
                return found;
            }
        }

        return null;
    }

    internal static bool ShouldUpgradeMeshInPrepWave(
        Scene3DShaderMeshTier currentTier,
        bool itemHasReadyMaterialRequiringFullMesh,
        bool isMeshStreamingActive = false)
    {
        return currentTier switch
        {
            Scene3DShaderMeshTier.None => !isMeshStreamingActive,
            Scene3DShaderMeshTier.FastUploaded => itemHasReadyMaterialRequiringFullMesh,
            _ => false
        };
    }

    private void TryStartNextScene3DShaderPrepWave(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        if (request.Items.Count == 0)
        {
            _scene3DShaderHasMoreToPrepare = false;
            return;
        }

        var knownMaterialKeys = new HashSet<int>(_scene3DShaderMaterialStates.Keys);
        var readyMaterialKeys = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterialKeys.Add(kvp.Key);
            }
        }
        var materialsRequiringFullMesh = new HashSet<int>(_scene3DShaderMaterialsRequiringFullMesh);
        var meshTiersSnapshot = new Dictionary<int, Scene3DShaderMeshTier>(_scene3DShaderMeshTiers);

        int effectiveFogMode = request.Snapshot.Environment is { FogEnabled: true, FogMode: > 0 }
            ? request.Snapshot.Environment.FogMode
            : 0;
        var declaredLightmaps = new HashSet<int>(_scene3DShaderDeclaredLightmapIndices);
        var declaredDirLightmaps = new HashSet<int>(_scene3DShaderDeclaredDirLightmapIndices);
        var declaredShadowMasks = new HashSet<int>(_scene3DShaderDeclaredShadowMaskIndices);

        _scene3DShaderPreparing = true;
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: false);
        _ = RunScene3DShaderPrepWaveAsync(
            worker,
            session,
            request.Snapshot,
            request.Items,
            knownMaterialKeys,
            readyMaterialKeys,
            materialsRequiringFullMesh,
            meshTiersSnapshot,
            declaredLightmaps,
            declaredDirLightmaps,
            declaredShadowMasks,
            effectiveFogMode,
            generation,
            prepToken);
    }

    private void ApplyScene3DShaderMaterialOutcomesOnUiThread(
        int generation,
        IReadOnlyList<Scene3DShaderMaterialPrepOutcome> outcomes)
    {
        if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed || outcomes.Count == 0)
        {
            return;
        }

        bool needsRedraw = false;
        bool stateChanged = false;
        for (int i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (outcome.MaterialKey == 0)
            {
                continue;
            }

            _scene3DShaderMaterialStates[outcome.MaterialKey] = outcome.State;
            stateChanged = true;
            if (outcome.State == Scene3DShaderAssetState.Ready)
            {
                needsRedraw = true;
                if (outcome.IsAnimated)
                {
                    _scene3DShaderAnimatedMaterials.Add(outcome.MaterialKey);
                }
                else
                {
                    _scene3DShaderAnimatedMaterials.Remove(outcome.MaterialKey);
                }

                if (outcome.RequiresFullMeshAttributes)
                {
                    _scene3DShaderMaterialsRequiringFullMesh.Add(outcome.MaterialKey);
                }
                else
                {
                    _scene3DShaderMaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
                }
            }
            else
            {
                needsRedraw |= outcome.State == Scene3DShaderAssetState.InvalidTexture;
                _scene3DShaderAnimatedMaterials.Remove(outcome.MaterialKey);
                _scene3DShaderMaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
            }
        }

        if (stateChanged)
        {
            _scene3DShaderDrawStateDirty = true;
        }

        if (needsRedraw)
        {
            _scene3DShaderAssetsChanged = true;
            UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: false);
            TickScene3DShaderView();
        }
    }

    private async Task RunScene3DShaderPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderViewItem> visibleItems,
        HashSet<int> knownMaterialKeys,
        HashSet<int> readyMaterialKeys,
        HashSet<int> materialsRequiringFullMesh,
        Dictionary<int, Scene3DShaderMeshTier> meshTiersSnapshot,
        HashSet<int> declaredLightmaps,
        HashSet<int> declaredDirLightmaps,
        HashSet<int> declaredShadowMasks,
        int effectiveFogMode,
        int generation,
        CancellationToken prepToken)
    {
        Scene3DShaderMeshPrepOutcome[] meshOutcomes = Array.Empty<Scene3DShaderMeshPrepOutcome>();
        int hasMoreAfterWave = 0;
        int anyMaterialCommittedIncrementally = 0;
        string? fatalDeviceError = null;

        try
        {
            await Task.Run(async () =>
            {
                prepToken.ThrowIfCancellationRequested();

                // 1. Sort visible items by ViewDepth off the UI thread so closest on-screen objects load first.
                //    Shadow-only off-screen casters have far depth (1_000_000f + dist) and always sort last.
                var sortedVisible = new Scene3DShaderViewItem[visibleItems.Count];
                for (int i = 0; i < visibleItems.Count; i++)
                {
                    sortedVisible[i] = visibleItems[i];
                }
                Array.Sort(sortedVisible, static (a, b) => a.ViewDepth.CompareTo(b.ViewDepth));

                var waveMaterials = new List<Scene3DShaderMaterialPrepWork>(Scene3DShaderPrepWaveLimit);
                var waveMaterialKeys = new HashSet<int>();
                var waveMeshes = new List<Scene3DShaderMeshPrepWork>(Scene3DShaderMeshWaveLimit);
                var waveMeshIndices = new HashSet<int>();
                bool meshStreamingActive = IsScene3DMeshStreamingActive;

                for (int i = 0; i < sortedVisible.Length; i++)
                {
                    var visible = sortedVisible[i];
                    var item = visible.Item;
                    int materialKey = 0;
                    bool isLightmapped = false;
                    bool hasDirLightmap = false;
                    bool hasShadowMask = false;
                    bool hasRealMaterialKey = !visible.IsShadowOnlyCapture
                        && TryGetScene3DShaderRealMaterialKeyCore(
                            item,
                            declaredLightmaps,
                            declaredDirLightmaps,
                            declaredShadowMasks,
                            out materialKey,
                            out isLightmapped,
                            out hasDirLightmap,
                            out hasShadowMask);

                    // Prioritize real Unity shaders for visible on-screen items.
                    if (hasRealMaterialKey
                        && !knownMaterialKeys.Contains(materialKey)
                        && !waveMaterialKeys.Contains(materialKey))
                    {
                        if (waveMaterials.Count < Scene3DShaderPrepWaveLimit)
                        {
                            waveMaterialKeys.Add(materialKey);
                            // Compile shadow-capable variants once so the Shadows checkbox toggles instantaneously
                            // via Scene3DShaderRenderOptions.EnableShadows without recompiling shaders.
                            var prepareOptions = new Scene3DShaderPrepareOptions(
                                EnableShadows: true,
                                EnableAdditionalLights: true,
                                EnableLightmap: isLightmapped,
                                EnableDirLightmap: hasDirLightmap,
                                EnableShadowmask: hasShadowMask,
                                FogMode: effectiveFogMode);
                            waveMaterials.Add(new Scene3DShaderMaterialPrepWork(materialKey, item, prepareOptions));
                        }
                        else
                        {
                            Volatile.Write(ref hasMoreAfterWave, 1);
                        }
                    }

                    // Stream missing meshes (None) once Stage 1 mesh streaming is not actively reading them from disk,
                    // and ONLY upgrade already-FastUploaded meshes when a ready real shader requires extra vertex
                    // attributes (UV2..7, COLOR, m_Skin, tangents).
                    if ((uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
                        && !waveMeshIndices.Contains(item.MeshIndex))
                    {
                        var currentTier = meshTiersSnapshot.TryGetValue(item.MeshIndex, out var tier)
                            ? tier
                            : Scene3DShaderMeshTier.None;
                        bool needsFullUpgrade = hasRealMaterialKey
                            && readyMaterialKeys.Contains(materialKey)
                            && materialsRequiringFullMesh.Contains(materialKey);

                        if (ShouldUpgradeMeshInPrepWave(currentTier, needsFullUpgrade, meshStreamingActive))
                        {
                            if (waveMeshes.Count < Scene3DShaderMeshWaveLimit)
                            {
                                waveMeshIndices.Add(item.MeshIndex);
                                var uniqueMesh = snapshot.UniqueMeshes[item.MeshIndex];
                                Scene3DMeshGeometryPayload? fallbackPayload = uniqueMesh.PreparedGeometry;
                                if (fallbackPayload == null && TryGetPendingFastMesh(snapshot, item.MeshIndex, out var cachedFast))
                                {
                                    fallbackPayload = cachedFast;
                                }

                                waveMeshes.Add(new Scene3DShaderMeshPrepWork(
                                    item.MeshIndex,
                                    item.Name,
                                    uniqueMesh.MeshSourceFileName,
                                    fallbackPayload,
                                    RequiresFullAttributes: needsFullUpgrade));
                            }
                            else
                            {
                                Volatile.Write(ref hasMoreAfterWave, 1);
                            }
                        }
                    }

                    if (Volatile.Read(ref hasMoreAfterWave) != 0
                        && waveMaterials.Count >= Scene3DShaderPrepWaveLimit
                        && waveMeshes.Count >= Scene3DShaderMeshWaveLimit)
                    {
                        break;
                    }
                }

                if (waveMaterials.Count == 0 && waveMeshes.Count == 0)
                {
                    return;
                }

                int prepConcurrency = ResolveScene3DShaderPrepConcurrency(IsScene3DAssetStreamingActive, Environment.ProcessorCount);
                using var gate = new SemaphoreSlim(prepConcurrency);
                var cache = ShaderPreviewSceneCache.Shared;

                // 2. Prepare real Unity materials FIRST (grouped by bundle) and commit ready materials incrementally
                //    so real shaders appear on screen immediately instead of waiting behind 48 disk mesh upgrades!
                if (waveMaterials.Count > 0)
                {
                    var indexedMaterials = new (int Index, Scene3DShaderMaterialPrepWork Work)[waveMaterials.Count];
                    for (int i = 0; i < waveMaterials.Count; i++)
                    {
                        indexedMaterials[i] = (i, waveMaterials[i]);
                    }

                    var materialBundleGroups = Scene3DShaderAssetSession.GroupWorkByBundle(
                        indexedMaterials,
                        entry => ResolveMaterialWaveBundleKey(session, entry.Work.Item));

                    var materialGroupTasks = new Task[materialBundleGroups.Count];
                    for (int g = 0; g < materialBundleGroups.Count; g++)
                    {
                        var group = materialBundleGroups[g];
                        materialGroupTasks[g] = Task.Run(async () =>
                        {
                            await gate.WaitAsync(prepToken).ConfigureAwait(false);
                            try
                            {
                                var groupOutcomes = new List<Scene3DShaderMaterialPrepOutcome>(group.Count);
                                for (int i = 0; i < group.Count; i++)
                                {
                                    prepToken.ThrowIfCancellationRequested();
                                    if (Volatile.Read(ref fatalDeviceError) != null)
                                    {
                                        return;
                                    }

                                    var (_, work) = group[i];
                                    try
                                    {
                                        var prepared = session.TryPrepareMaterial(snapshot, work.Item, cache, prepToken, work.PrepareOptions);
                                        if (prepared == null)
                                        {
                                            groupOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                                            continue;
                                        }

                                        await worker.EnqueueUploadAsync(
                                            renderer => renderer.AddMaterial(work.MaterialKey, prepared.Scene),
                                            prepToken).ConfigureAwait(false);
                                        groupOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(
                                            work.MaterialKey,
                                            Scene3DShaderAssetState.Ready,
                                            prepared.IsAnimated,
                                            prepared.RequiresFullMeshAttributes));
                                        if (prepared.RequiresFullMeshAttributes)
                                        {
                                            Volatile.Write(ref hasMoreAfterWave, 1);
                                        }
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                    {
                                        Volatile.Write(ref fatalDeviceError, ex.Message);
                                        groupOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                                        return;
                                    }
                                    catch (Exception ex)
                                    {
                                        LogScene3DShaderWarningOnce(
                                            $"mat:{work.MaterialKey}",
                                            ex.Message,
                                            $"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
                                        var state = ex is Scene3DMaterialTextureException
                                            ? Scene3DShaderAssetState.InvalidTexture
                                            : Scene3DShaderAssetState.Unsupported;
                                        groupOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                                    }

                                    // Commit incrementally every 4 materials so real shaders show up immediately.
                                    if (groupOutcomes.Count >= 4)
                                    {
                                        var chunk = groupOutcomes.ToArray();
                                        groupOutcomes.Clear();
                                        Volatile.Write(ref anyMaterialCommittedIncrementally, 1);
                                        Dispatcher.UIThread.Post(
                                            () => ApplyScene3DShaderMaterialOutcomesOnUiThread(generation, chunk),
                                            DispatcherPriority.Background);
                                    }
                                }

                                if (groupOutcomes.Count > 0)
                                {
                                    var finalChunk = groupOutcomes.ToArray();
                                    Volatile.Write(ref anyMaterialCommittedIncrementally, 1);
                                    Dispatcher.UIThread.Post(
                                        () => ApplyScene3DShaderMaterialOutcomesOnUiThread(generation, finalChunk),
                                        DispatcherPriority.Background);
                                }
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }, prepToken);
                    }

                    await Task.WhenAll(materialGroupTasks).ConfigureAwait(false);
                }

                if (Volatile.Read(ref fatalDeviceError) != null)
                {
                    return;
                }

                // 3. Prepare missing meshes (None) or targeted full-attribute upgrades (FastUploaded -> FullReady).
                if (waveMeshes.Count > 0)
                {
                    meshOutcomes = new Scene3DShaderMeshPrepOutcome[waveMeshes.Count];
                    var indexedMeshes = new (int Index, Scene3DShaderMeshPrepWork Work)[waveMeshes.Count];
                    for (int i = 0; i < waveMeshes.Count; i++)
                    {
                        indexedMeshes[i] = (i, waveMeshes[i]);
                    }

                    var meshBundleGroups = Scene3DShaderAssetSession.GroupWorkByBundle(
                        indexedMeshes,
                        entry => ResolveMeshWaveBundleKey(session, entry.Work.MeshSourceFileName));

                    var meshGroupTasks = new Task[meshBundleGroups.Count];
                    for (int g = 0; g < meshBundleGroups.Count; g++)
                    {
                        var group = meshBundleGroups[g];
                        meshGroupTasks[g] = Task.Run(async () =>
                        {
                            await gate.WaitAsync(prepToken).ConfigureAwait(false);
                            try
                            {
                                for (int i = 0; i < group.Count; i++)
                                {
                                    prepToken.ThrowIfCancellationRequested();
                                    if (Volatile.Read(ref fatalDeviceError) != null)
                                    {
                                        return;
                                    }

                                    var (idx, work) = group[i];
                                    if (!work.RequiresFullAttributes && _scene3DShaderFastUploadedMeshIndices.ContainsKey(work.MeshIndex))
                                    {
                                        // Fast mesh stream already uploaded this mesh while material shaders were compiling.
                                        continue;
                                    }

                                    try
                                    {
                                        var preparedMesh = session.TryPrepareMesh(snapshot, work.MeshIndex, work.FallbackPayload, prepToken);
                                        if (preparedMesh == null)
                                        {
                                            meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderMeshTier.Unsupported);
                                            continue;
                                        }

                                        await worker.EnqueueUploadAsync(
                                            renderer => renderer.AddMesh(work.MeshIndex, preparedMesh.Vertices, preparedMesh.Indices),
                                            prepToken).ConfigureAwait(false);
                                        meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderMeshTier.FullReady);
                                        RemovePendingFastMesh(snapshot, work.MeshIndex);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                    {
                                        Volatile.Write(ref fatalDeviceError, ex.Message);
                                        meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderMeshTier.Unsupported);
                                        return;
                                    }
                                    catch (Exception ex)
                                    {
                                        LogScene3DShaderWarningOnce(
                                            $"mesh:{work.MeshIndex}",
                                            ex.Message,
                                            $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                                        meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderMeshTier.Unsupported);
                                    }
                                }
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }, prepToken);
                    }

                    await Task.WhenAll(meshGroupTasks).ConfigureAwait(false);
                }

                session.TrimToCapacity();
            }, prepToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            Volatile.Write(ref fatalDeviceError, ex.Message);
        }
        catch (Exception ex)
        {
            LogScene3DShaderWarningOnce(
                "prep-wave",
                ex.Message,
                $"Real shader wave preparation encountered an error: {ex.Message}");
        }

        string? capturedFatal = Volatile.Read(ref fatalDeviceError);
        bool capturedHasMore = Volatile.Read(ref hasMoreAfterWave) != 0;
        bool capturedMaterialCommitted = Volatile.Read(ref anyMaterialCommittedIncrementally) != 0;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
            {
                return;
            }

            _scene3DShaderPreparing = false;
            _scene3DShaderHasMoreToPrepare = capturedHasMore;
            if (capturedFatal != null)
            {
                HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                return;
            }

            bool anyReady = false;
            bool stateChanged = false;
            for (int i = 0; i < meshOutcomes.Length; i++)
            {
                var outcome = meshOutcomes[i];
                if (outcome.Tier == Scene3DShaderMeshTier.None)
                {
                    continue;
                }

                if (outcome.Tier == Scene3DShaderMeshTier.Unsupported
                    && _scene3DShaderMeshTiers.TryGetValue(outcome.MeshIndex, out var existingTier)
                    && existingTier == Scene3DShaderMeshTier.FastUploaded)
                {
                    // Keep the already-uploaded fast geometry instead of downgrading to Unsupported.
                    continue;
                }

                _scene3DShaderMeshTiers[outcome.MeshIndex] = outcome.Tier;
                stateChanged = true;
                if (outcome.Tier == Scene3DShaderMeshTier.FullReady)
                {
                    anyReady = true;
                }
            }

            if (stateChanged)
            {
                _scene3DShaderDrawStateDirty = true;
            }

            _scene3DShaderAssetsChanged |= anyReady;
            UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);

            if (anyReady || capturedMaterialCommitted || _scene3DShaderHasMoreToPrepare)
            {
                TickScene3DShaderView();
            }
        }, DispatcherPriority.Background);
    }

    private static string ResolveMaterialWaveBundleKey(Scene3DShaderAssetSession session, Scene3DRenderItem item)
    {
        string? primary = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        if (string.IsNullOrWhiteSpace(primary))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(primary) ?? primary;
    }

    private static string ResolveMeshWaveBundleKey(Scene3DShaderAssetSession session, string? meshSourceFileName)
    {
        if (string.IsNullOrWhiteSpace(meshSourceFileName))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(meshSourceFileName) ?? meshSourceFileName;
    }

    private bool IsDynamicMeshUploadCurrent(int meshKey, long expectedSeq) =>
        _scene3DShaderLatestDynamicMeshSeq.TryGetValue(meshKey, out long latest) && latest == expectedSeq;

    private void SyncDynamicScene3DShaderMeshes(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var sessionMeshUpdates = CollectSessionMeshUpdates(request.SessionMeshOverrides, out var removedSessionMeshIndices);
        var animatedMeshUpdates = CollectAnimatedMeshUpdates(request.AnimatedMeshes, out var removedAnimatedItemIndices);

        if (removedSessionMeshIndices.Count > 0 || removedAnimatedItemIndices.Count > 0)
        {
            var removals = new List<(int MeshKey, long Seq)>(removedSessionMeshIndices.Count + removedAnimatedItemIndices.Count);
            for (int i = 0; i < removedSessionMeshIndices.Count; i++)
            {
                int key = SessionShaderMeshKey(removedSessionMeshIndices[i]);
                long seq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
                _scene3DShaderLatestDynamicMeshSeq[key] = seq;
                removals.Add((key, seq));
            }
            for (int i = 0; i < removedAnimatedItemIndices.Count; i++)
            {
                int key = AnimatedShaderMeshKey(removedAnimatedItemIndices[i]);
                long seq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
                _scene3DShaderLatestDynamicMeshSeq[key] = seq;
                removals.Add((key, seq));
            }

            _scene3DShaderDrawStateDirty = true;
            _scene3DShaderAssetsChanged = true;
            _ = worker.EnqueueUploadAsync(renderer =>
            {
                for (int i = 0; i < removals.Count; i++)
                {
                    var (meshKey, removalSeq) = removals[i];
                    if (IsDynamicMeshUploadCurrent(meshKey, removalSeq))
                    {
                        renderer.RemoveMesh(meshKey);
                    }
                }
            }, prepToken);
        }

        if (sessionMeshUpdates.Count == 0 && animatedMeshUpdates.Count == 0)
        {
            return;
        }

        var sequencedSessionUpdates = new (int MeshIndex, int MeshKey, long UploadSeq, Scene3DMeshGeometryPayload Payload)[sessionMeshUpdates.Count];
        for (int i = 0; i < sessionMeshUpdates.Count; i++)
        {
            var (meshIndex, payload) = sessionMeshUpdates[i];
            int meshKey = SessionShaderMeshKey(meshIndex);
            long uploadSeq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
            _scene3DShaderLatestDynamicMeshSeq[meshKey] = uploadSeq;
            sequencedSessionUpdates[i] = (meshIndex, meshKey, uploadSeq, payload);
        }

        var sequencedAnimatedUpdates = new (int ItemIndex, int MeshKey, long UploadSeq, Scene3DAnimatedMeshFrame Frame)[animatedMeshUpdates.Count];
        for (int i = 0; i < animatedMeshUpdates.Count; i++)
        {
            var (itemIndex, frame) = animatedMeshUpdates[i];
            int meshKey = AnimatedShaderMeshKey(itemIndex);
            long uploadSeq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
            _scene3DShaderLatestDynamicMeshSeq[meshKey] = uploadSeq;
            sequencedAnimatedUpdates[i] = (itemIndex, meshKey, uploadSeq, frame);
        }

        _ = Task.Run(async () =>
        {
            var uploadedSessionIndices = new List<int>(sequencedSessionUpdates.Length);
            var uploadedAnimatedIndices = new List<int>(sequencedAnimatedUpdates.Length);

            using var gate = new SemaphoreSlim(Scene3DShaderMaxPrepConcurrency);
            var uploadTasks = new List<Task>(sequencedSessionUpdates.Length + sequencedAnimatedUpdates.Length);

            for (int i = 0; i < sequencedSessionUpdates.Length; i++)
            {
                var (meshIndex, meshKey, uploadSeq, payload) = sequencedSessionUpdates[i];
                uploadTasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(prepToken).ConfigureAwait(false);
                    try
                    {
                        prepToken.ThrowIfCancellationRequested();
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        var built = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        bool applied = await worker.EnqueueUploadAsync(renderer =>
                        {
                            if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                            {
                                return false;
                            }

                            renderer.AddMesh(meshKey, built.Vertices, built.Indices);
                            return true;
                        }, prepToken).ConfigureAwait(false);

                        if (applied)
                        {
                            lock (uploadedSessionIndices)
                            {
                                uploadedSessionIndices.Add(meshIndex);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce(
                            $"session-mesh:{meshIndex}",
                            ex.Message,
                            $"Real shader session mesh update skipped for mesh {meshIndex}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, prepToken));
            }

            for (int i = 0; i < sequencedAnimatedUpdates.Length; i++)
            {
                var (itemIndex, meshKey, uploadSeq, frame) = sequencedAnimatedUpdates[i];
                uploadTasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(prepToken).ConfigureAwait(false);
                    try
                    {
                        prepToken.ThrowIfCancellationRequested();
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        var built = Scene3DShaderAssetSession.BuildAnimatedMeshVertices(frame);
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        bool applied = await worker.EnqueueUploadAsync(renderer =>
                        {
                            if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                            {
                                return false;
                            }

                            renderer.AddMesh(meshKey, built.Vertices, built.Indices);
                            return true;
                        }, prepToken).ConfigureAwait(false);

                        if (applied)
                        {
                            lock (uploadedAnimatedIndices)
                            {
                                uploadedAnimatedIndices.Add(itemIndex);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce(
                            $"anim-mesh:{itemIndex}",
                            ex.Message,
                            $"Real shader animated mesh update skipped for item {itemIndex}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, prepToken));
            }

            try
            {
                await Task.WhenAll(uploadTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (uploadedSessionIndices.Count == 0 && uploadedAnimatedIndices.Count == 0)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < uploadedSessionIndices.Count; i++)
                {
                    int idx = uploadedSessionIndices[i];
                    if (_scene3DShaderDispatchedSessionMeshes.ContainsKey(idx))
                    {
                        _scene3DShaderUploadedSessionMeshKeys.Add(idx);
                    }
                }

                for (int i = 0; i < uploadedAnimatedIndices.Count; i++)
                {
                    int idx = uploadedAnimatedIndices[i];
                    if (_scene3DShaderDispatchedAnimatedMeshes.ContainsKey(idx))
                    {
                        _scene3DShaderUploadedAnimatedMeshKeys.Add(idx);
                    }
                }

                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Render);
        }, prepToken);
    }

    private static int SessionShaderMeshKey(int meshIndex) => -(meshIndex + 1);

    private static int AnimatedShaderMeshKey(int itemIndex) => -(1_000_000 + itemIndex);

    private static int LiveOverrideFallbackMaterialKey(int itemIndex) => -(itemIndex + 1);

    private List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> CollectSessionMeshUpdates(
        IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>? desired,
        out List<int> removedMeshIndices)
    {
        removedMeshIndices = new List<int>();
        var updates = new List<(int, Scene3DMeshGeometryPayload)>();
        foreach (int existingMeshIndex in _scene3DShaderDispatchedSessionMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingMeshIndex))
            {
                _scene3DShaderDispatchedSessionMeshes.Remove(existingMeshIndex);
                _scene3DShaderUploadedSessionMeshKeys.Remove(existingMeshIndex);
                removedMeshIndices.Add(existingMeshIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (meshIndex, payload) in desired)
            {
                if (payload == null || !payload.IsValid)
                {
                    continue;
                }

                if (!_scene3DShaderDispatchedSessionMeshes.TryGetValue(meshIndex, out var previous) || !ReferenceEquals(previous, payload))
                {
                    _scene3DShaderDispatchedSessionMeshes[meshIndex] = payload;
                    updates.Add((meshIndex, payload));
                }
            }
        }

        return updates;
    }

    private List<(int ItemIndex, Scene3DAnimatedMeshFrame Frame)> CollectAnimatedMeshUpdates(
        IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? desired,
        out List<int> removedItemIndices)
    {
        removedItemIndices = new List<int>();
        var updates = new List<(int, Scene3DAnimatedMeshFrame)>();
        foreach (int existingItemIndex in _scene3DShaderDispatchedAnimatedMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingItemIndex))
            {
                _scene3DShaderDispatchedAnimatedMeshes.Remove(existingItemIndex);
                _scene3DShaderUploadedAnimatedMeshKeys.Remove(existingItemIndex);
                removedItemIndices.Add(existingItemIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (itemIndex, frame) in desired)
            {
                if (frame.Vertices.Length < Scene3DMeshGeometryPayload.VertexFloatStride * 3 || frame.Indices.Length < 3)
                {
                    continue;
                }

                if (!_scene3DShaderDispatchedAnimatedMeshes.TryGetValue(itemIndex, out var previous) || !ReferenceEquals(previous.Vertices, frame.Vertices))
                {
                    _scene3DShaderDispatchedAnimatedMeshes[itemIndex] = frame;
                    updates.Add((itemIndex, frame));
                }
            }
        }

        return updates;
    }

    private bool TryGetScene3DShaderRealMaterialKey(
        Scene3DRenderItem item,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask) =>
        TryGetScene3DShaderRealMaterialKeyCore(
            item,
            _scene3DShaderDeclaredLightmapIndices,
            _scene3DShaderDeclaredDirLightmapIndices,
            _scene3DShaderDeclaredShadowMaskIndices,
            out key,
            out isLightmapped,
            out hasDirLightmap,
            out hasShadowMask);

    private bool TryGetScene3DShaderRealMaterialKeyCore(
        Scene3DRenderItem item,
        HashSet<int> declaredLightmaps,
        HashSet<int> declaredDirLightmaps,
        HashSet<int> declaredShadowMasks,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        key = 0;
        isLightmapped = false;
        hasDirLightmap = false;
        hasShadowMask = false;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            return false;
        }

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? GetScene3DRenderMaterialKey(item, materialFile)
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);

        isLightmapped = item.LightmapIndex >= 0 && declaredLightmaps.Contains(item.LightmapIndex);
        hasDirLightmap = isLightmapped && declaredDirLightmaps.Contains(item.LightmapIndex);
        hasShadowMask = isLightmapped && declaredShadowMasks.Contains(item.LightmapIndex);

        var variantKey = new Scene3DRealMaterialVariantKey(baseKey, isLightmapped, hasDirLightmap, hasShadowMask);
        key = _scene3DShaderMaterialKeys.GetOrAdd(
            variantKey,
            _ => Interlocked.Increment(ref _scene3DShaderNextMaterialKey));
        return true;
    }

    private static Scene3DEditKey GetScene3DRenderMaterialKey(Scene3DRenderItem item, string materialFile) =>
        string.IsNullOrEmpty(item.MaterialAssetId)
            ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
            : new Scene3DEditKey(item.MaterialAssetId, item.MaterialPathId);

    private bool TryGetScene3DShaderFallbackMaterialKey(Scene3DRenderItem item, out int key)
    {
        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? GetScene3DRenderMaterialKey(item, materialFile)
            : Scene3DEditKey.Create($"fb:{item.MaterialName}:{item.ShaderName}", 0L);

        var sigKey = new Scene3DFallbackMaterialSignatureKey(
            baseKey,
            item.TextureIndex,
            item.NormalTextureIndex,
            item.MaskTextureIndex,
            item.EmissionTextureIndex,
            item.AlphaMode,
            item.MaskPackingKind,
            item.IsDoubleSided,
            item.IsUnlit,
            item.IsToon,
            item.ShadingMode,
            HashCode.Combine(item.Tint.X, item.Tint.Y, item.Tint.Z, item.Tint.W),
            HashCode.Combine(item.EmissionColor.X, item.EmissionColor.Y, item.EmissionColor.Z),
            HashCode.Combine(item.UvScaleOffset.X, item.UvScaleOffset.Y, item.UvScaleOffset.Z, item.UvScaleOffset.W),
            HashCode.Combine(item.Metallic, item.Roughness, item.NormalScale, item.AlphaCutoff, item.Layer));

        key = _scene3DShaderFallbackMaterialKeys.GetOrAdd(
            sigKey,
            _ => Interlocked.Increment(ref _scene3DShaderNextFallbackMaterialKey));
        return true;
    }

    internal static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe,
        ShaderPreviewTexture cubemap,
        TextureFormat sourceFormat,
        out Scene3DReflectionProbeBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(cubemap);

        var worldPosUnity = new System.Numerics.Vector3(-probe.WorldPositionRH.X, probe.WorldPositionRH.Y, probe.WorldPositionRH.Z);
        var boxOffsetUnity = new System.Numerics.Vector3(-probe.BoxOffsetRH.X, probe.BoxOffsetRH.Y, probe.BoxOffsetRH.Z);
        var halfSize = System.Numerics.Vector3.Abs(probe.BoxSize) * 0.5f;
        var boxCenterUnity = worldPosUnity + boxOffsetUnity;
        var boxMinUnity = boxCenterUnity - halfSize;
        var boxMaxUnity = boxCenterUnity + halfSize;

        var q = probe.WorldToProbeRotationUnity;
        if (q.LengthSquared() <= 1e-8f)
        {
            q = System.Numerics.Quaternion.Identity;
        }
        bounds = new Scene3DReflectionProbeBounds(boxMinUnity, boxMaxUnity, worldPosUnity, probe.Importance, q);
        return new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: worldPosUnity,
            BoxMinUnity: boxMinUnity,
            BoxMaxUnity: boxMaxUnity,
            Intensity: probe.Intensity,
            BlendDistance: probe.BlendDistance,
            BoxProjection: probe.BoxProjection,
            Importance: probe.Importance,
            IsHdr: probe.IsHdr,
            Cubemap: cubemap,
            SourceFormat: sourceFormat)
        {
            WorldToProbeRotationUnity = new System.Numerics.Vector4(q.X, q.Y, q.Z, q.W)
        };
    }

    internal static int SelectReflectionProbeIndex(
        System.Numerics.Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return -1;
        }

        int bestIndex = -1;
        int bestImportance = int.MinValue;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldCenterUnity;
            if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
            {
                point = System.Numerics.Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
            }

            if (point.X < probe.BoxMinUnity.X || point.X > probe.BoxMaxUnity.X
                || point.Y < probe.BoxMinUnity.Y || point.Y > probe.BoxMaxUnity.Y
                || point.Z < probe.BoxMinUnity.Z || point.Z > probe.BoxMaxUnity.Z)
            {
                continue;
            }

            float distSq = System.Numerics.Vector3.DistanceSquared(worldCenterUnity, boxCenter);
            if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
            {
                bestImportance = probe.Importance;
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSceneTexture(int texIndex, bool srgb)
        {
            if (texIndex < 0)
            {
                return (null, -1);
            }

            if (sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(texIndex, out var sessionPayload)
                && sessionPayload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 })
            {
                return (CreateBottomUpShaderPreviewTexture(
                    sessionPayload.RgbaBytes,
                    sessionPayload.Width,
                    sessionPayload.Height,
                    srgb,
                    $"scene-sess-tex:{RuntimeHelpers.GetHashCode(sessionPayload)}:{(srgb ? "srgb" : "lin")}"), -1);
            }

            if (textureMeta != null && textureMeta.TryGetValue(texIndex, out var meta)
                && (srgb ? meta.HasSrgbGpu : meta.HasLinearGpu))
            {
                return (null, texIndex);
            }

            return (null, -1);
        }

        (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveLiveChannelTexture(
            LiveTextureOverrideMode mode,
            MaterialLiveTexturePayload? payload,
            int originalTexIndex,
            bool srgb)
        {
            return mode switch
            {
                LiveTextureOverrideMode.Clear => (null, -1),
                LiveTextureOverrideMode.Replace when payload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 } =>
                    (CreateBottomUpShaderPreviewTexture(
                        payload.RgbaBytes,
                        payload.Width,
                        payload.Height,
                        srgb,
                        $"scene-live-tex:{RuntimeHelpers.GetHashCode(payload)}:{(srgb ? "srgb" : "lin")}"), -1),
                _ => ResolveSceneTexture(originalTexIndex, srgb)
            };
        }

        var tint = liveOverride != null ? liveOverride.Tint : item.Tint;
        var baseColorLinear = new System.Numerics.Vector4(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.X, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Y, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Z, 0f, 1f)),
            Math.Clamp(float.IsFinite(tint.W) ? tint.W : 1f, 0f, 1f));

        var rawEmission = liveOverride != null ? liveOverride.EmissionColor : item.EmissionColor;
        var emissionLinear = new System.Numerics.Vector4(
            float.IsFinite(rawEmission.X) ? MathF.Max(0f, rawEmission.X) : 0f,
            float.IsFinite(rawEmission.Y) ? MathF.Max(0f, rawEmission.Y) : 0f,
            float.IsFinite(rawEmission.Z) ? MathF.Max(0f, rawEmission.Z) : 0f,
            1f);

        var uvSt = liveOverride != null ? liveOverride.UvScaleOffset : item.UvScaleOffset;
        if (!float.IsFinite(uvSt.X) || !float.IsFinite(uvSt.Y) || (uvSt.X == 0f && uvSt.Y == 0f))
        {
            uvSt = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        }

        float metallic = Math.Clamp(liveOverride != null ? liveOverride.Metallic : item.Metallic, 0f, 1f);
        float roughness = Math.Clamp(liveOverride != null ? liveOverride.Roughness : item.Roughness, 0.02f, 1f);
        float smoothness = Math.Clamp(1f - roughness, 0.04f, 0.98f);
        float normalScale = liveOverride != null ? liveOverride.NormalScale : item.NormalScale;
        if (!float.IsFinite(normalScale))
        {
            normalScale = 1f;
        }
        float alphaCutoff = Math.Clamp(liveOverride != null ? liveOverride.AlphaCutoff : item.AlphaCutoff, 0.01f, 0.99f);
        int alphaMode = liveOverride != null ? liveOverride.AlphaMode : item.AlphaMode;
        if (alphaMode == 0 && baseColorLinear.W < 0.98f)
        {
            alphaMode = 2;
        }

        int maskPackingKind = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0
                ? liveOverride.MaskPackingKind
                : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                    ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                    : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Clear ? 0 : item.MaskPackingKind)))
            : item.MaskPackingKind;
        var maskMode = (FallbackMaskPackingMode)Math.Clamp(maskPackingKind, 0, (int)FallbackMaskPackingMode.OrmRoughnessMetallic);

        bool isDoubleSided = liveOverride != null ? liveOverride.IsDoubleSided : item.IsDoubleSided;
        var shadingMode = liveOverride != null ? liveOverride.ShadingMode : item.ShadingMode;
        bool isUnlit = (liveOverride != null ? liveOverride.IsUnlit : item.IsUnlit) || shadingMode == Scene3DShadingMode.Unlit;
        bool isToon = !isUnlit && ((liveOverride != null ? liveOverride.IsToon : item.IsToon) || shadingMode == Scene3DShadingMode.ToonApproximation);
        bool isWater = !isUnlit && IsLikelyWaterSurface(item);

        var (baseMap, baseMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.BaseColorTextureMode, liveOverride.BaseColorTexture, item.TextureIndex, srgb: true)
            : ResolveSceneTexture(item.TextureIndex, srgb: true);
        var (normalMap, normalMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.NormalTextureMode, liveOverride.NormalTexture, item.NormalTextureIndex, srgb: false)
            : ResolveSceneTexture(item.NormalTextureIndex, srgb: false);
        var (maskMap, maskMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.MaskTextureMode, liveOverride.MaskTexture, item.MaskTextureIndex, srgb: false)
            : ResolveSceneTexture(item.MaskTextureIndex, srgb: false);
        var (emissionMap, emissionMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.EmissionTextureMode, liveOverride.EmissionTexture, item.EmissionTextureIndex, srgb: true)
            : ResolveSceneTexture(item.EmissionTextureIndex, srgb: true);

        bool hasMaskTexture = maskMap != null || maskMapIdx >= 0;
        bool baseHasTransparentPixels = false;
        bool baseMetaPreserveAlpha = false;
        if (liveOverride != null && liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace)
        {
            baseHasTransparentPixels = liveOverride.BaseColorTexture is { HasAlpha: true };
        }
        else if (liveOverride == null || liveOverride.BaseColorTextureMode != LiveTextureOverrideMode.Clear)
        {
            if (item.TextureIndex >= 0
                && sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(item.TextureIndex, out var sessBase))
            {
                baseHasTransparentPixels = sessBase.HasAlpha;
            }
            else if (item.TextureIndex >= 0
                && textureMeta != null
                && textureMeta.TryGetValue(item.TextureIndex, out var baseMeta))
            {
                baseHasTransparentPixels = baseMeta.HasTransparentPixels;
                baseMetaPreserveAlpha = baseMeta.PreserveAlpha;
            }
        }

        // Enable auto alpha-clip for cutout materials and foliage/double-sided/alpha-preserving base textures
        // with transparent pixels (matching OpenGL's HasTransparentPixels cutout behavior while never clipping
        // opaque walls/characters whose diffuse alpha stores smoothness/specular masks).
        bool autoAlphaClip = alphaMode == 1
            || (alphaMode == 0
                && baseHasTransparentPixels
                && (item.PreserveAlpha || baseMetaPreserveAlpha || isDoubleSided || IsLikelyFoliageOrCutoutSurface(item)));
        int renderQueue = alphaMode == 2 ? 3000 : ((alphaMode == 1 || autoAlphaClip) ? 2450 : 2000);

        return new FallbackPbrMaterialData(
            BaseColorLinear: baseColorLinear,
            EmissionColorLinear: emissionLinear,
            UvScaleOffset: uvSt,
            Metallic: metallic,
            Smoothness: smoothness,
            NormalScale: normalScale,
            OcclusionStrength: 1f,
            AlphaCutoff: alphaCutoff,
            AlphaMode: alphaMode,
            MaskMode: hasMaskTexture ? maskMode : FallbackMaskPackingMode.None,
            IsDoubleSided: isDoubleSided,
            IsUnlit: isUnlit,
            IsToon: isToon,
            IsWater: isWater,
            RenderQueue: renderQueue,
            BaseMap: baseMap,
            NormalMap: normalMap,
            MaskMap: maskMap,
            EmissionMap: emissionMap,
            UseVertexColor: item.IsVertexColorMaterial,
            AutoAlphaClip: autoAlphaClip,
            BaseMapTextureIndex: baseMapIdx,
            NormalMapTextureIndex: normalMapIdx,
            MaskMapTextureIndex: maskMapIdx,
            EmissionMapTextureIndex: emissionMapIdx);
    }

    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);

    private static bool IsLikelyFoliageOrCutoutSurface(Scene3DRenderItem item) =>
        Scene3DSceneBuilder.ContainsCutoutHint(item.ShaderName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.MaterialName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.Name);

    private static bool IsLikelyWaterSurface(Scene3DRenderItem item) =>
        item.Layer == 4
        || MaterialPbrApproximationResolver.IsWaterName(item.ShaderName)
        || MaterialPbrApproximationResolver.IsWaterName(item.MaterialName);

    internal static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey)
    {
        byte[] bottomUp = FlipRgbaRowsVertically(topDownRgba, width, height);
        return CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, width, height, srgb, assetCacheKey);
    }

    private static ShaderPreviewTexture CreateShaderPreviewTextureFromBottomUpRgba(
        byte[] bottomUpRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey) =>
        new(
            Width: width,
            Height: height,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: bottomUpRgba,
            Filter: 1,
            Wrap: 0,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 1,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: srgb)
        {
            AssetCacheKey = assetCacheKey
        };

    private static byte[] FlipRgbaRowsVertically(byte[] src, int width, int height)
    {
        int rowBytes = checked(width * 4);
        int totalBytes = checked(rowBytes * height);
        var flipped = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(src, y * rowBytes, flipped, (height - 1 - y) * rowBytes, rowBytes);
        }
        return flipped;
    }

    internal static string FormatScene3DShaderStatusText(
        int realReadyMaterialCount,
        int fallbackMaterialCount,
        bool loadingMore,
        bool shadowsEnabled,
        bool hasSkybox,
        bool skyboxEnabled,
        int realReadyUniqueMaterialCount = -1)
    {
        var parts = new List<string>(5);
        string realLabel = realReadyMaterialCount == 1 ? "1 real shader" : $"{realReadyMaterialCount} real shaders";
        if (realReadyUniqueMaterialCount >= 0)
        {
            string matSuffix = realReadyUniqueMaterialCount == 1 ? "1 mat" : $"{realReadyUniqueMaterialCount} mats";
            realLabel = $"{realLabel} ({matSuffix})";
        }
        parts.Add(realLabel);
        if (fallbackMaterialCount > 0)
        {
            parts.Add($"{fallbackMaterialCount} fallback PBR");
        }
        if (shadowsEnabled)
        {
            parts.Add("Shadows");
        }
        if (hasSkybox && skyboxEnabled)
        {
            parts.Add("Skybox");
        }
        if (loadingMore)
        {
            parts.Add("loading...");
        }
        return string.Join(" · ", parts);
    }

    private void UpdateScene3DShaderStatus(int renderedCount, bool force)
    {
        _scene3DShaderLastRenderedCount = renderedCount;
        long now = Stopwatch.GetTimestamp();
        if (!force && _scene3DShaderLastStatusUpdateTimestamp != 0
            && ElapsedMillisecondsSince(_scene3DShaderLastStatusUpdateTimestamp, now) < Scene3DShaderStatusThrottleMs)
        {
            return;
        }

        _scene3DShaderLastStatusUpdateTimestamp = now;
        int ready = 0;
        int pending = 0;
        foreach (var state in _scene3DShaderMaterialStates.Values)
        {
            switch (state)
            {
                case Scene3DShaderAssetState.Ready:
                    ready++;
                    break;
                case Scene3DShaderAssetState.Pending:
                    pending++;
                    break;
            }
        }

        bool hasFrameCounts = _scene3DShaderHasRenderedUnifiedFrame
            || _scene3DShaderLastRealDrawCount > 0
            || _scene3DShaderLastFallbackDrawCount > 0;
        int realDrawCount = hasFrameCounts ? _scene3DShaderLastRealDrawCount : ready;
        int fallbackCount = hasFrameCounts
            ? _scene3DShaderLastFallbackDrawCount
            : Math.Max(0, _scene3DShaderReadyFallbackMaterials.Count - ready);
        bool loadingMore = pending > 0 || _scene3DShaderPreparing || _scene3DShaderHasMoreToPrepare;
        ViewModel.Scene3DPreview.ShaderViewStatusText = FormatScene3DShaderStatusText(
            realDrawCount,
            fallbackCount,
            loadingMore,
            ViewModel.Scene3DPreview.EnableShadows,
            _scene3DShaderHasSkybox,
            ViewModel.Scene3DPreview.EnableSkybox,
            realReadyUniqueMaterialCount: ready);
    }

    private static double ElapsedMillisecondsSince(long startTimestamp, long nowTimestamp = 0)
    {
        if (startTimestamp <= 0)
        {
            return double.PositiveInfinity;
        }

        long now = nowTimestamp > 0 ? nowTimestamp : Stopwatch.GetTimestamp();
        long elapsed = now - startTimestamp;
        return elapsed <= 0 ? 0.0 : elapsed * 1000.0 / Stopwatch.Frequency;
    }
}
