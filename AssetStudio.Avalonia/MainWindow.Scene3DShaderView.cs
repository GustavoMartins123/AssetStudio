#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int Scene3DShaderViewIntervalMs = 60;
    private const int Scene3DShaderPrepWaveLimit = 24;
    private const int Scene3DShaderStatusThrottleMs = 250;
    private const int Scene3DShaderAnimatedIdleIntervalMs = 100;
    private const int Scene3DShaderMaxLoggedWarningsPerSession = 12;

    private enum Scene3DShaderAssetState { Pending, Ready, Unsupported }

    private sealed class Scene3DShaderDeviceInitializationException(string message, Exception innerException)
        : InvalidOperationException(message, innerException);

    private readonly record struct Scene3DShaderMaterialPrepWork(int MaterialKey, Scene3DRenderItem Item);

    private readonly record struct Scene3DShaderMeshPrepWork(
        int MeshIndex,
        string ItemName,
        string MeshSourceFileName,
        Scene3DMeshGeometryPayload? FallbackPayload,
        bool HasAlreadyReadyMaterial,
        HashSet<int>? WaveMaterialKeys);

    private readonly record struct Scene3DShaderMaterialPrepOutcome(
        int MaterialKey,
        Scene3DShaderAssetState State,
        bool IsAnimated);

    private readonly record struct Scene3DShaderMeshPrepOutcome(
        int MeshIndex,
        Scene3DShaderAssetState State,
        bool Skipped = false);

    private sealed class Scene3DShaderDrawStateSnapshot
    {
        public static readonly Scene3DShaderDrawStateSnapshot Empty = new(
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>());

        public Scene3DShaderDrawStateSnapshot(
            HashSet<int> readyMaterials,
            HashSet<int> animatedMaterials,
            HashSet<int> readyMeshes,
            HashSet<int> uploadedSessionMeshes,
            HashSet<int> uploadedAnimatedMeshes)
        {
            ReadyMaterials = readyMaterials;
            AnimatedMaterials = animatedMaterials;
            ReadyMeshes = readyMeshes;
            UploadedSessionMeshes = uploadedSessionMeshes;
            UploadedAnimatedMeshes = uploadedAnimatedMeshes;
        }

        public HashSet<int> ReadyMaterials { get; }
        public HashSet<int> AnimatedMaterials { get; }
        public HashSet<int> ReadyMeshes { get; }
        public HashSet<int> UploadedSessionMeshes { get; }
        public HashSet<int> UploadedAnimatedMeshes { get; }
        public bool HasAnyRenderablePair =>
            ReadyMaterials.Count > 0
            && (ReadyMeshes.Count > 0 || UploadedSessionMeshes.Count > 0 || UploadedAnimatedMeshes.Count > 0);
    }

    private readonly record struct Scene3DShaderRenderOutcome(
        bool Skipped,
        Scene3DShaderFrame? Frame,
        bool HasAnimatedDraw,
        int Signature);

    private Scene3DShaderViewWorker? _scene3DShaderWorker;
    private Scene3DShaderAssetSession? _scene3DShaderAssetSession;
    private DispatcherTimer? _scene3DShaderTimer;
    private CancellationTokenSource? _scene3DShaderPrepCts;
    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot;
    private readonly ConcurrentDictionary<Scene3DEditKey, int> _scene3DShaderMaterialKeys = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMaterialStates = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMeshStates = new();
    private readonly HashSet<int> _scene3DShaderAnimatedMaterials = new();
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderDispatchedSessionMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedSessionMeshKeys = new();
    private readonly Dictionary<int, Scene3DAnimatedMeshFrame> _scene3DShaderDispatchedAnimatedMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedAnimatedMeshKeys = new();
    private readonly ConcurrentDictionary<int, long> _scene3DShaderLatestDynamicMeshSeq = new();
    private readonly ConcurrentDictionary<(string Key, string Reason), byte> _scene3DShaderLoggedWarnings = new();
    private readonly Stopwatch _scene3DShaderClock = new();
    private Scene3DShaderDrawStateSnapshot _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
    private bool _scene3DShaderDrawStateDirty = true;
    private int _scene3DShaderNextMaterialKey;
    private int _scene3DShaderEmittedWarningCount;
    private long _scene3DShaderDynamicMeshSeq;
    private bool _scene3DShaderHooksAttached;
    private bool _scene3DShaderPreparing;
    private bool _scene3DShaderAssetsChanged;
    private bool _scene3DShaderHasMoreToPrepare;
    private bool _scene3DShaderHasAnimatedVisibleDraws;
    private bool _scene3DShaderNeedsSettledFrame;
    private int _scene3DShaderGeneration;
    private long _scene3DShaderRenderSequence;
    private long _scene3DShaderLastAppliedRenderSequence;
    private long _scene3DShaderLastCapturedDirtyVersion = -1;
    private long _scene3DShaderLastObservedCameraMoveTimestamp;
    private long _scene3DShaderLastAnimatedRenderTimestamp;
    private long _scene3DShaderLastStatusUpdateTimestamp;
    private int _scene3DShaderLastRenderedSignature;
    private int _scene3DShaderLastRenderedCount;
    private Scene3DDisplayMode _scene3DShaderLastDisplayMode = Scene3DDisplayMode.LitPbr;

    private static int Scene3DShaderMaxPrepConcurrency => Math.Max(1, Math.Min(4, Environment.ProcessorCount));

    private void InitializeScene3DShaderViewHooks()
    {
        if (_scene3DShaderHooksAttached)
        {
            return;
        }

        _scene3DShaderHooksAttached = true;
        ViewModel.Scene3DPreview.ShaderViewToggled += enabled =>
        {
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

        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            StartScene3DShaderView();
        }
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
        if (!ViewModel.Scene3DPreview.IsShaderViewAvailable || IsWindowClosingOrClosed)
        {
            ViewModel.Scene3DPreview.IsShaderViewEnabled = false;
            return;
        }

        if (!ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            return;
        }

        _scene3DShaderClock.Restart();
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastObservedCameraMoveTimestamp = 0;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        _scene3DShaderNeedsSettledFrame = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderLastDisplayMode = GetActiveScene3DDisplayMode();
        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
        _scene3DShaderTimer.Start();
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Preparing real shaders...";
        TickScene3DShaderView();

        // When LoadSnapshot fires ShaderViewSceneResetRequested right before GLPreviewControl.LoadFullScene3D,
        // schedule a follow-up tick once the UI frame finishes setting up the GL scene.
        if (_scene3DShaderSnapshot == null)
        {
            Dispatcher.UIThread.Post(TickScene3DShaderView, DispatcherPriority.Background);
        }
    }

    private void StopScene3DShaderView(bool synchronousDispose = false)
    {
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
        var session = _scene3DShaderAssetSession;
        _scene3DShaderAssetSession = null;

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

        ClearScene3DShaderSceneState();
        _scene3DShaderClock.Reset();
        ViewModel.Scene3DPreview.ShaderViewStatusText = string.Empty;
        GLPreviewControl?.SetScene3DShaderFrame(null);
    }

    private void ClearScene3DShaderSceneState()
    {
        _scene3DShaderSnapshot = null;
        _scene3DShaderMaterialKeys.Clear();
        _scene3DShaderMaterialStates.Clear();
        _scene3DShaderMeshStates.Clear();
        _scene3DShaderAnimatedMaterials.Clear();
        _scene3DShaderDispatchedSessionMeshes.Clear();
        _scene3DShaderUploadedSessionMeshKeys.Clear();
        _scene3DShaderDispatchedAnimatedMeshes.Clear();
        _scene3DShaderUploadedAnimatedMeshKeys.Clear();
        _scene3DShaderLatestDynamicMeshSeq.Clear();
        _scene3DShaderLoggedWarnings.Clear();
        _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
        _scene3DShaderDrawStateDirty = true;
        Volatile.Write(ref _scene3DShaderNextMaterialKey, 0);
        Volatile.Write(ref _scene3DShaderEmittedWarningCount, 0);
        _scene3DShaderPreparing = false;
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderNeedsSettledFrame = false;
        _scene3DShaderRenderSequence = 0;
        _scene3DShaderLastAppliedRenderSequence = 0;
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastObservedCameraMoveTimestamp = 0;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastRenderedCount = 0;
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

    private static D3D11ShaderPreviewRenderer.SceneRenderer CreateScene3DShaderRenderer()
    {
        try
        {
            return new D3D11ShaderPreviewRenderer.SceneRenderer();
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

        var readyMaterials = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterials.Add(kvp.Key);
            }
        }

        var readyMeshes = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMeshStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMeshes.Add(kvp.Key);
            }
        }

        _scene3DShaderDrawStateSnapshot = new Scene3DShaderDrawStateSnapshot(
            readyMaterials,
            new HashSet<int>(_scene3DShaderAnimatedMaterials),
            readyMeshes,
            new HashSet<int>(_scene3DShaderUploadedSessionMeshKeys),
            new HashSet<int>(_scene3DShaderUploadedAnimatedMeshKeys));
        _scene3DShaderDrawStateDirty = false;
        return _scene3DShaderDrawStateSnapshot;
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
            _scene3DShaderNeedsSettledFrame = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            if (displayModeChanged || _scene3DShaderLastRenderedCount != 0)
            {
                GLPreviewControl.SetScene3DShaderFrame(null);
                UpdateScene3DShaderStatus(0, force: false);
            }
            return;
        }

        if (displayModeChanged)
        {
            _scene3DShaderLastDisplayMode = activeDisplayMode;
            _scene3DShaderNeedsSettledFrame = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }

        bool cameraMoving = GLPreviewControl.IsSceneCameraMoving;
        if (cameraMoving)
        {
            // Never schedule interactive D3D11 frames or contend UI/GL capture locks while flying/dragging;
            // CaptureScene3DShaderViewRequest() also returns null while IsSceneCameraMoving is true.
            // Keep the timer active so the first tick after motion settles captures and renders one crisp 1x frame.
            _scene3DShaderNeedsSettledFrame = true;
            return;
        }

        long dirtyVersion = GLPreviewControl.SceneShaderDirtyVersion;
        long cameraMoveTimestamp = GLPreviewControl.LastSceneCameraMoveTimestamp;
        bool cameraMovedSinceLastSettled = cameraMoveTimestamp != _scene3DShaderLastObservedCameraMoveTimestamp;
        bool needsSettledFrame = _scene3DShaderNeedsSettledFrame || cameraMovedSinceLastSettled;
        bool needsAnimatedRefresh = _scene3DShaderHasAnimatedVisibleDraws
            && ElapsedMillisecondsSince(_scene3DShaderLastAnimatedRenderTimestamp) >= Scene3DShaderAnimatedIdleIntervalMs;
        bool needsMorePrep = _scene3DShaderHasMoreToPrepare && !_scene3DShaderPreparing;

        if (_scene3DShaderSnapshot != null
            && _scene3DShaderWorker != null
            && dirtyVersion == _scene3DShaderLastCapturedDirtyVersion
            && !_scene3DShaderAssetsChanged
            && !needsSettledFrame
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
        bool isNewSnapshot = false;
        if (worker == null || _scene3DShaderAssetSession == null || !ReferenceEquals(request.Snapshot, _scene3DShaderSnapshot))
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

        if (!_scene3DShaderPreparing)
        {
            TryStartNextScene3DShaderPrepWave(worker, session, request, generation, prepToken);
        }

        SyncDynamicScene3DShaderMeshes(worker, request, generation, prepToken);

        // Defer D3D11 frame rendering if the capture somehow reported interactive quality.
        if (request.IsInteractiveQuality)
        {
            _scene3DShaderNeedsSettledFrame = true;
            return;
        }

        if (!dirtyChanged
            && !_scene3DShaderAssetsChanged
            && !needsSettledFrame
            && !needsAnimatedRefresh)
        {
            return;
        }

        var drawState = GetOrBuildScene3DShaderDrawStateSnapshot();
        if (!drawState.HasAnyRenderablePair || request.Items.Count == 0)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            _scene3DShaderAssetsChanged = false;
            _scene3DShaderNeedsSettledFrame = false;
            _scene3DShaderLastObservedCameraMoveTimestamp = cameraMoveTimestamp;
            _scene3DShaderHasAnimatedVisibleDraws = false;
            if (_scene3DShaderLastRenderedCount != 0)
            {
                GLPreviewControl.SetScene3DShaderFrame(null);
            }
            UpdateScene3DShaderStatus(0, force: false);
            return;
        }

        bool forceRender = _scene3DShaderAssetsChanged || needsSettledFrame || needsAnimatedRefresh;
        if (needsSettledFrame)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderNeedsSettledFrame = false;
        _scene3DShaderLastObservedCameraMoveTimestamp = cameraMoveTimestamp;
        if (needsAnimatedRefresh)
        {
            _scene3DShaderLastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
        }

        long renderSequence = ++_scene3DShaderRenderSequence;
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        var renderedViewProj = request.ViewRightHanded * request.ProjectionOpenGl;

        worker.ScheduleRender(
                (renderer, renderToken) => BuildAndRenderScene3DShaderFrame(
                    renderer,
                    request,
                    drawState,
                    activeDisplayMode,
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

                        // If the user resumed moving the camera or switched to a diagnostic display mode
                        // while this settled frame was rendering, skip uploading the stale frame.
                        if (GLPreviewControl?.IsSceneCameraMoving == true
                            || !MeshPreviewControl.IsSceneShaderCompositeAllowed(GetActiveScene3DDisplayMode()))
                        {
                            _scene3DShaderNeedsSettledFrame = true;
                            return;
                        }

                        _scene3DShaderLastAppliedRenderSequence = renderSequence;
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
                }, DispatcherPriority.Background);
            }, TaskScheduler.Default);
    }

    internal static int ComputeScene3DShaderRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws)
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

        var lighting = request.EffectiveLighting;
        if (lighting != null)
        {
            hash.Add(1);
            hash.Add(lighting.UsingSceneLights);
            hash.Add(lighting.KeyLightDirection);
            hash.Add(lighting.KeyLightColor);
            hash.Add(lighting.FillLightDirection);
            hash.Add(lighting.FillLightColor);
            hash.Add(lighting.AmbientColor);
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
            hash.Add(draw.WorldUnity);
        }

        return hash.ToHashCode();
    }

    private Scene3DShaderRenderOutcome BuildAndRenderScene3DShaderFrame(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DDisplayMode displayMode,
        bool forceRender,
        float time,
        CancellationToken renderToken)
    {
        renderToken.ThrowIfCancellationRequested();

        var items = request.Items;
        var draws = new List<Scene3DShaderDraw>(items.Count);
        bool hasAnimatedDraw = false;

        for (int i = 0; i < items.Count; i++)
        {
            var visible = items[i];
            var item = visible.Item;
            if (request.LiveEditedItemIndices != null && request.LiveEditedItemIndices.Contains(item.Index))
            {
                continue;
            }

            if (!TryGetScene3DShaderMaterialKey(item, out int materialKey)
                || !drawState.ReadyMaterials.Contains(materialKey))
            {
                continue;
            }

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

            draws.Add(new Scene3DShaderDraw(
                item.Index,
                materialKey,
                meshKey,
                Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded),
                visible.ViewDepth));
            if (drawState.AnimatedMaterials.Contains(materialKey))
            {
                hasAnimatedDraw = true;
            }
        }

        int signature = ComputeScene3DShaderRenderSignature(request, displayMode, draws);
        if (draws.Count == 0)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
            return new Scene3DShaderRenderOutcome(Skipped: false, Frame: null, HasAnimatedDraw: false, Signature: signature);
        }

        if (!forceRender && signature == Volatile.Read(ref _scene3DShaderLastRenderedSignature))
        {
            return new Scene3DShaderRenderOutcome(Skipped: true, Frame: null, HasAnimatedDraw: hasAnimatedDraw, Signature: signature);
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
            sceneLighting: request.EffectiveLighting,
            cameraNear: request.NearPlane,
            cameraFar: request.FarPlane);
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
        return new Scene3DShaderRenderOutcome(Skipped: false, Frame: frame, HasAnimatedDraw: hasAnimatedDraw, Signature: signature);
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

        ClearScene3DShaderSceneState();
        _scene3DShaderWorker = new Scene3DShaderViewWorker(CreateScene3DShaderRenderer);
        _scene3DShaderAssetSession = new Scene3DShaderAssetSession(assetsManager, ResolveSceneDependencyDiskPath);
        _scene3DShaderSnapshot = snapshot;
        GLPreviewControl?.SetScene3DShaderFrame(null);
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

        // Snapshot only the small known-state key sets on the UI thread; perform depth sorting,
        // wave slicing, and source-bundle grouping completely off the UI thread.
        var knownMaterialKeys = new HashSet<int>(_scene3DShaderMaterialStates.Keys);
        var readyMaterialKeys = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterialKeys.Add(kvp.Key);
            }
        }
        var knownMeshIndices = new HashSet<int>(_scene3DShaderMeshStates.Keys);

        _scene3DShaderPreparing = true;
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: false);
        _ = RunScene3DShaderPrepWaveAsync(
            worker,
            session,
            request.Snapshot,
            request.Items,
            knownMaterialKeys,
            readyMaterialKeys,
            knownMeshIndices,
            generation,
            prepToken);
    }

    private async Task RunScene3DShaderPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderViewItem> visibleItems,
        HashSet<int> knownMaterialKeys,
        HashSet<int> readyMaterialKeys,
        HashSet<int> knownMeshIndices,
        int generation,
        CancellationToken prepToken)
    {
        Scene3DShaderMaterialPrepOutcome[] materialOutcomes = Array.Empty<Scene3DShaderMaterialPrepOutcome>();
        Scene3DShaderMeshPrepOutcome[] meshOutcomes = Array.Empty<Scene3DShaderMeshPrepOutcome>();
        bool hasMoreAfterWave = false;
        string? fatalDeviceError = null;

        try
        {
            await Task.Run(async () =>
            {
                prepToken.ThrowIfCancellationRequested();

                // 1. Sort visible items by ViewDepth off the UI thread so closest objects load first.
                var sortedVisible = new Scene3DShaderViewItem[visibleItems.Count];
                for (int i = 0; i < visibleItems.Count; i++)
                {
                    sortedVisible[i] = visibleItems[i];
                }
                Array.Sort(sortedVisible, static (a, b) => a.ViewDepth.CompareTo(b.ViewDepth));

                var waveMaterials = new List<Scene3DShaderMaterialPrepWork>(Scene3DShaderPrepWaveLimit);
                var waveMaterialKeys = new HashSet<int>();
                var waveMeshes = new List<Scene3DShaderMeshPrepWork>(Scene3DShaderPrepWaveLimit);
                var waveMeshIndexToSlot = new Dictionary<int, int>();

                for (int i = 0; i < sortedVisible.Length; i++)
                {
                    var item = sortedVisible[i].Item;
                    bool hasMatKey = TryGetScene3DShaderMaterialKey(item, out int materialKey);
                    bool materialUnseen = hasMatKey && !knownMaterialKeys.Contains(materialKey) && !waveMaterialKeys.Contains(materialKey);

                    if (materialUnseen)
                    {
                        if (waveMaterials.Count < Scene3DShaderPrepWaveLimit)
                        {
                            waveMaterialKeys.Add(materialKey);
                            waveMaterials.Add(new Scene3DShaderMaterialPrepWork(materialKey, item));
                        }
                        else
                        {
                            hasMoreAfterWave = true;
                        }
                    }

                    bool materialAlreadyReady = hasMatKey && readyMaterialKeys.Contains(materialKey);
                    bool materialInWave = hasMatKey && waveMaterialKeys.Contains(materialKey);

                    if ((materialAlreadyReady || materialInWave)
                        && (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
                        && !knownMeshIndices.Contains(item.MeshIndex))
                    {
                        if (waveMeshIndexToSlot.TryGetValue(item.MeshIndex, out int existingSlot))
                        {
                            var existingWork = waveMeshes[existingSlot];
                            if (materialAlreadyReady && !existingWork.HasAlreadyReadyMaterial)
                            {
                                waveMeshes[existingSlot] = existingWork with { HasAlreadyReadyMaterial = true };
                            }
                            else if (materialInWave && !existingWork.HasAlreadyReadyMaterial)
                            {
                                existingWork.WaveMaterialKeys?.Add(materialKey);
                            }
                        }
                        else if (waveMeshes.Count < Scene3DShaderPrepWaveLimit)
                        {
                            var uniqueMesh = snapshot.UniqueMeshes[item.MeshIndex];
                            HashSet<int>? depKeys = materialAlreadyReady ? null : new HashSet<int> { materialKey };
                            waveMeshIndexToSlot[item.MeshIndex] = waveMeshes.Count;
                            waveMeshes.Add(new Scene3DShaderMeshPrepWork(
                                item.MeshIndex,
                                item.Name,
                                uniqueMesh.MeshSourceFileName,
                                uniqueMesh.PreparedGeometry,
                                materialAlreadyReady,
                                depKeys));
                        }
                        else
                        {
                            hasMoreAfterWave = true;
                        }
                    }

                    if (hasMoreAfterWave
                        && waveMaterials.Count >= Scene3DShaderPrepWaveLimit
                        && waveMeshes.Count >= Scene3DShaderPrepWaveLimit)
                    {
                        break;
                    }
                }

                if (waveMaterials.Count == 0 && waveMeshes.Count == 0)
                {
                    return;
                }

                materialOutcomes = new Scene3DShaderMaterialPrepOutcome[waveMaterials.Count];
                meshOutcomes = new Scene3DShaderMeshPrepOutcome[waveMeshes.Count];

                using var gate = new SemaphoreSlim(Scene3DShaderMaxPrepConcurrency);
                var cache = ShaderPreviewSceneCache.Shared;

                // 2. Group material prep work by resolved source bundle path so each Addressables bundle
                // is opened and indexed ONCE across all items sharing that bundle.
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
                            for (int i = 0; i < group.Count; i++)
                            {
                                prepToken.ThrowIfCancellationRequested();
                                if (Volatile.Read(ref fatalDeviceError) != null)
                                {
                                    return;
                                }

                                var (idx, work) = group[i];
                                try
                                {
                                    var prepared = session.TryPrepareMaterial(snapshot, work.Item, cache, prepToken);
                                    if (prepared == null)
                                    {
                                        materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false);
                                        continue;
                                    }

                                    await worker.EnqueueUploadAsync(
                                        renderer => renderer.AddMaterial(work.MaterialKey, prepared.Scene),
                                        prepToken).ConfigureAwait(false);
                                    materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Ready, prepared.IsAnimated);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                {
                                    Volatile.Write(ref fatalDeviceError, ex.Message);
                                    materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false);
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    LogScene3DShaderWarningOnce(
                                        $"mat:{work.MaterialKey}",
                                        ex.Message,
                                        $"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
                                    materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false);
                                }
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, prepToken);
                }

                if (materialGroupTasks.Length > 0)
                {
                    await Task.WhenAll(materialGroupTasks).ConfigureAwait(false);
                }

                if (Volatile.Read(ref fatalDeviceError) != null)
                {
                    return;
                }

                var readyWaveMaterials = new HashSet<int>();
                for (int i = 0; i < materialOutcomes.Length; i++)
                {
                    if (materialOutcomes[i].State == Scene3DShaderAssetState.Ready)
                    {
                        readyWaveMaterials.Add(materialOutcomes[i].MaterialKey);
                    }
                }

                // 3. Filter and group mesh prep work by MeshSourceFileName bundle path so each mesh bundle
                // is opened ONCE across all submesh slices in the wave.
                var eligibleMeshes = new List<(int Index, Scene3DShaderMeshPrepWork Work)>(waveMeshes.Count);
                for (int i = 0; i < waveMeshes.Count; i++)
                {
                    var work = waveMeshes[i];
                    bool hasReadyMaterial = work.HasAlreadyReadyMaterial
                        || (work.WaveMaterialKeys != null && work.WaveMaterialKeys.Overlaps(readyWaveMaterials));
                    if (!hasReadyMaterial)
                    {
                        meshOutcomes[i] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Pending, Skipped: true);
                        continue;
                    }

                    eligibleMeshes.Add((i, work));
                }

                var meshBundleGroups = Scene3DShaderAssetSession.GroupWorkByBundle(
                    eligibleMeshes,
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
                                try
                                {
                                    var preparedMesh = session.TryPrepareMesh(snapshot, work.MeshIndex, work.FallbackPayload, prepToken);
                                    if (preparedMesh == null)
                                    {
                                        meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Unsupported);
                                        continue;
                                    }

                                    await worker.EnqueueUploadAsync(
                                        renderer => renderer.AddMesh(work.MeshIndex, preparedMesh.Vertices, preparedMesh.Indices),
                                        prepToken).ConfigureAwait(false);
                                    meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Ready);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                {
                                    Volatile.Write(ref fatalDeviceError, ex.Message);
                                    meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Unsupported);
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    LogScene3DShaderWarningOnce(
                                        $"mesh:{work.MeshIndex}",
                                        ex.Message,
                                        $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                                    meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Unsupported);
                                }
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, prepToken);
                }

                if (meshGroupTasks.Length > 0)
                {
                    await Task.WhenAll(meshGroupTasks).ConfigureAwait(false);
                }

                // Keep the persistent session LRU strictly bounded between waves while retaining the hottest bundles.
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
        bool capturedHasMore = hasMoreAfterWave;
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
            for (int i = 0; i < materialOutcomes.Length; i++)
            {
                var outcome = materialOutcomes[i];
                if (outcome.MaterialKey == 0)
                {
                    continue;
                }

                _scene3DShaderMaterialStates[outcome.MaterialKey] = outcome.State;
                stateChanged = true;
                if (outcome.State == Scene3DShaderAssetState.Ready && outcome.IsAnimated)
                {
                    _scene3DShaderAnimatedMaterials.Add(outcome.MaterialKey);
                }
                else
                {
                    _scene3DShaderAnimatedMaterials.Remove(outcome.MaterialKey);
                }

                if (outcome.State == Scene3DShaderAssetState.Ready)
                {
                    anyReady = true;
                }
            }

            for (int i = 0; i < meshOutcomes.Length; i++)
            {
                var outcome = meshOutcomes[i];
                if (outcome.Skipped)
                {
                    continue;
                }

                if (outcome.State == Scene3DShaderAssetState.Pending)
                {
                    continue;
                }

                _scene3DShaderMeshStates[outcome.MeshIndex] = outcome.State;
                stateChanged = true;
                if (outcome.State == Scene3DShaderAssetState.Ready)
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

            if (anyReady || _scene3DShaderHasMoreToPrepare)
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
            }, DispatcherPriority.Background);
        }, prepToken);
    }

    private static int SessionShaderMeshKey(int meshIndex) => -(meshIndex + 1);

    private static int AnimatedShaderMeshKey(int itemIndex) => -(1_000_000 + itemIndex);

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

    private bool TryGetScene3DShaderMaterialKey(Scene3DRenderItem item, out int key)
    {
        key = 0;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            return false;
        }

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var editKey = item.MaterialPathId != 0
            ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);
        key = _scene3DShaderMaterialKeys.GetOrAdd(
            editKey,
            _ => Interlocked.Increment(ref _scene3DShaderNextMaterialKey));
        return true;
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
        int unsupported = 0;
        int pending = 0;
        foreach (var state in _scene3DShaderMaterialStates.Values)
        {
            switch (state)
            {
                case Scene3DShaderAssetState.Ready:
                    ready++;
                    break;
                case Scene3DShaderAssetState.Unsupported:
                    unsupported++;
                    break;
                default:
                    pending++;
                    break;
            }
        }

        bool loadingMore = pending > 0 || _scene3DShaderPreparing || _scene3DShaderHasMoreToPrepare;
        ViewModel.Scene3DPreview.ShaderViewStatusText = loadingMore
            ? $"{renderedCount} objects with real shaders · {ready} materials ready, {unsupported} approximate, loading more..."
            : $"{renderedCount} objects with real shaders · {ready} materials ready, {unsupported} approximate";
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
