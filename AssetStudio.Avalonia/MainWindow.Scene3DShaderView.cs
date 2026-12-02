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
    private const int Scene3DShaderPrepWaveLimit = 20;
    private const int Scene3DShaderStatusThrottleMs = 250;
    private const int Scene3DShaderAnimatedIdleIntervalMs = 100;

    private enum Scene3DShaderAssetState { Pending, Ready, Unsupported }

    private sealed class Scene3DShaderDeviceInitializationException(string message, Exception innerException)
        : InvalidOperationException(message, innerException);

    private readonly record struct Scene3DShaderMaterialPrepWork(int MaterialKey, Scene3DRenderItem Item);

    private readonly record struct Scene3DShaderMeshPrepWork(
        int MeshIndex,
        string ItemName,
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

    private Scene3DShaderViewWorker? _scene3DShaderWorker;
    private DispatcherTimer? _scene3DShaderTimer;
    private CancellationTokenSource? _scene3DShaderPrepCts;
    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot;
    private readonly Dictionary<Scene3DEditKey, int> _scene3DShaderMaterialKeys = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMaterialStates = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMeshStates = new();
    private readonly HashSet<int> _scene3DShaderAnimatedMaterials = new();
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderDispatchedSessionMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedSessionMeshKeys = new();
    private readonly Dictionary<int, Scene3DAnimatedMeshFrame> _scene3DShaderDispatchedAnimatedMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedAnimatedMeshKeys = new();
    private readonly ConcurrentDictionary<int, long> _scene3DShaderLatestDynamicMeshSeq = new();
    private readonly Stopwatch _scene3DShaderClock = new();
    private long _scene3DShaderDynamicMeshSeq;
    private bool _scene3DShaderHooksAttached;
    private bool _scene3DShaderPreparing;
    private bool _scene3DShaderAssetsChanged;
    private bool _scene3DShaderHasMoreToPrepare;
    private bool _scene3DShaderHasAnimatedVisibleDraws;
    private bool _scene3DShaderLastFrameWasInteractive;
    private bool _scene3DShaderLastScheduledWasInteractive;
    private int _scene3DShaderGeneration;
    private long _scene3DShaderRenderSequence;
    private long _scene3DShaderLastAppliedRenderSequence;
    private long _scene3DShaderLastCapturedDirtyVersion = -1;
    private long _scene3DShaderLastAnimatedRenderTimestamp;
    private long _scene3DShaderLastStatusUpdateTimestamp;
    private int _scene3DShaderLastSignature;
    private int _scene3DShaderLastRenderedCount;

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
        _scene3DShaderLastSignature = 0;
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        _scene3DShaderLastFrameWasInteractive = false;
        _scene3DShaderLastScheduledWasInteractive = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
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
        if (worker != null)
        {
            worker.ClearPendingWork();
            if (synchronousDispose)
            {
                worker.Dispose();
            }
            else
            {
                _ = Task.Run(() =>
                {
                    try { worker.Dispose(); } catch { }
                });
            }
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
        _scene3DShaderPreparing = false;
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderLastFrameWasInteractive = false;
        _scene3DShaderLastScheduledWasInteractive = false;
        _scene3DShaderRenderSequence = 0;
        _scene3DShaderLastAppliedRenderSequence = 0;
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        _scene3DShaderLastSignature = 0;
        _scene3DShaderLastRenderedCount = 0;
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

        Logger.Warning($"Scene shader view device initialization failed: {reason}");
        StopScene3DShaderView();
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Real shaders unavailable: GPU shader backend could not be initialized.";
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

        long dirtyVersion = GLPreviewControl.SceneShaderDirtyVersion;
        bool cameraMoving = GLPreviewControl.IsSceneCameraMoving;
        bool needsSettledFrame = (_scene3DShaderLastFrameWasInteractive || _scene3DShaderLastScheduledWasInteractive) && !cameraMoving;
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
        if (worker == null || !ReferenceEquals(request.Snapshot, _scene3DShaderSnapshot))
        {
            ResetWorkerForNewSnapshot(request.Snapshot);
            worker = _scene3DShaderWorker!;
        }

        _scene3DShaderLastCapturedDirtyVersion = dirtyVersion;
        var prepToken = _scene3DShaderPrepCts?.Token ?? CancellationToken.None;
        int generation = _scene3DShaderGeneration;

        if (!_scene3DShaderPreparing)
        {
            TryStartNextScene3DShaderPrepWave(worker, request, generation, prepToken);
        }

        SyncDynamicScene3DShaderMeshes(worker, request, generation, prepToken);

        var draws = new List<Scene3DShaderDraw>(request.Items.Count);
        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        hash.Add(request.OverrideVersion);
        hash.Add(request.IsInteractiveQuality);
        bool hasAnimatedDraw = false;

        foreach (var visible in request.Items)
        {
            var item = visible.Item;
            if (request.LiveEditedItemIndices != null && request.LiveEditedItemIndices.Contains(item.Index))
            {
                continue;
            }

            if (!TryGetScene3DShaderMaterialKey(item, out int materialKey)
                || _scene3DShaderMaterialStates.GetValueOrDefault(materialKey) != Scene3DShaderAssetState.Ready)
            {
                continue;
            }

            int meshKey;
            if (_scene3DShaderUploadedAnimatedMeshKeys.Contains(item.Index))
            {
                meshKey = AnimatedShaderMeshKey(item.Index);
            }
            else if (_scene3DShaderUploadedSessionMeshKeys.Contains(item.MeshIndex))
            {
                meshKey = SessionShaderMeshKey(item.MeshIndex);
            }
            else if (_scene3DShaderMeshStates.GetValueOrDefault(item.MeshIndex) == Scene3DShaderAssetState.Ready)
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
            hash.Add(item.Index);
            hash.Add(materialKey);
            hash.Add(meshKey);
            hash.Add(visible.WorldRightHanded);
            if (_scene3DShaderAnimatedMaterials.Contains(materialKey))
            {
                hasAnimatedDraw = true;
            }
        }

        _scene3DShaderHasAnimatedVisibleDraws = hasAnimatedDraw;
        int signature = hash.ToHashCode();

        if (draws.Count == 0)
        {
            _scene3DShaderLastSignature = signature;
            _scene3DShaderAssetsChanged = false;
            _scene3DShaderLastFrameWasInteractive = false;
            _scene3DShaderLastScheduledWasInteractive = false;
            if (_scene3DShaderLastRenderedCount != 0)
            {
                GLPreviewControl.SetScene3DShaderFrame(null);
            }
            UpdateScene3DShaderStatus(0, force: false);
            return;
        }

        bool signatureChanged = signature != _scene3DShaderLastSignature;
        bool shouldRender = signatureChanged
            || _scene3DShaderAssetsChanged
            || needsSettledFrame
            || (hasAnimatedDraw && ElapsedMillisecondsSince(_scene3DShaderLastAnimatedRenderTimestamp) >= Scene3DShaderAnimatedIdleIntervalMs);
        if (!shouldRender)
        {
            return;
        }

        _scene3DShaderLastSignature = signature;
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderLastScheduledWasInteractive = request.IsInteractiveQuality;
        if (hasAnimatedDraw)
        {
            _scene3DShaderLastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
        }

        long renderSequence = ++_scene3DShaderRenderSequence;
        bool isInteractiveFrame = request.IsInteractiveQuality;
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            request.ViewRightHanded,
            request.ProjectionOpenGl,
            request.EyeRightHanded);
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        int pixelWidth = request.PixelWidth;
        int pixelHeight = request.PixelHeight;

        worker.ScheduleRender(
                (renderer, renderToken) => renderer.Render(draws, view, projection, eye, pixelWidth, pixelHeight, time, renderToken),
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
                        if (renderSequence < _scene3DShaderLastAppliedRenderSequence)
                        {
                            return;
                        }

                        _scene3DShaderLastAppliedRenderSequence = renderSequence;
                        _scene3DShaderLastFrameWasInteractive = isInteractiveFrame;
                        if (!isInteractiveFrame)
                        {
                            _scene3DShaderLastScheduledWasInteractive = false;
                        }

                        GLPreviewControl?.SetScene3DShaderFrame(task.Result);
                        UpdateScene3DShaderStatus(task.Result?.RenderedItemIndices.Count ?? 0, force: false);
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
                            Logger.Warning($"Scene shader view frame skipped after transient error: {baseEx.Message}");
                        }
                    }
                });
            }, TaskScheduler.Default);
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
        if (oldWorker != null)
        {
            oldWorker.ClearPendingWork();
            _ = Task.Run(() =>
            {
                try { oldWorker.Dispose(); } catch { }
            });
        }

        ClearScene3DShaderSceneState();
        _scene3DShaderWorker = new Scene3DShaderViewWorker(CreateScene3DShaderRenderer);
        _scene3DShaderSnapshot = snapshot;
        GLPreviewControl?.SetScene3DShaderFrame(null);
    }

    private void TryStartNextScene3DShaderPrepWave(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var waveMaterials = new List<Scene3DShaderMaterialPrepWork>(Scene3DShaderPrepWaveLimit);
        var waveMaterialKeys = new HashSet<int>();
        var waveMeshes = new List<Scene3DShaderMeshPrepWork>(Scene3DShaderPrepWaveLimit);
        var waveMeshIndexToSlot = new Dictionary<int, int>();
        bool hasMoreAfterWave = false;

        foreach (var visible in request.Items.OrderBy(static v => v.ViewDepth))
        {
            var item = visible.Item;
            bool hasMatKey = TryGetScene3DShaderMaterialKey(item, out int materialKey);
            bool materialUnseen = hasMatKey && !_scene3DShaderMaterialStates.ContainsKey(materialKey) && !waveMaterialKeys.Contains(materialKey);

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

            bool materialAlreadyReady = hasMatKey && _scene3DShaderMaterialStates.GetValueOrDefault(materialKey) == Scene3DShaderAssetState.Ready;
            bool materialInWave = hasMatKey && waveMaterialKeys.Contains(materialKey);

            if ((materialAlreadyReady || materialInWave)
                && (uint)item.MeshIndex < (uint)request.Snapshot.UniqueMeshes.Count
                && !_scene3DShaderMeshStates.ContainsKey(item.MeshIndex))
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
                    var fallbackPayload = request.Snapshot.UniqueMeshes[item.MeshIndex].PreparedGeometry;
                    HashSet<int>? depKeys = materialAlreadyReady ? null : new HashSet<int> { materialKey };
                    waveMeshIndexToSlot[item.MeshIndex] = waveMeshes.Count;
                    waveMeshes.Add(new Scene3DShaderMeshPrepWork(item.MeshIndex, item.Name, fallbackPayload, materialAlreadyReady, depKeys));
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

        _scene3DShaderHasMoreToPrepare = hasMoreAfterWave;
        if (waveMaterials.Count == 0 && waveMeshes.Count == 0)
        {
            return;
        }

        for (int i = 0; i < waveMaterials.Count; i++)
        {
            _scene3DShaderMaterialStates[waveMaterials[i].MaterialKey] = Scene3DShaderAssetState.Pending;
        }

        for (int i = 0; i < waveMeshes.Count; i++)
        {
            _scene3DShaderMeshStates[waveMeshes[i].MeshIndex] = Scene3DShaderAssetState.Pending;
        }

        _scene3DShaderPreparing = true;
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: false);
        _ = RunScene3DShaderPrepWaveAsync(worker, request.Snapshot, waveMaterials, waveMeshes, generation, prepToken);
    }

    private async Task RunScene3DShaderPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DPreviewSnapshot snapshot,
        List<Scene3DShaderMaterialPrepWork> waveMaterials,
        List<Scene3DShaderMeshPrepWork> waveMeshes,
        int generation,
        CancellationToken prepToken)
    {
        var materialOutcomes = new Scene3DShaderMaterialPrepOutcome[waveMaterials.Count];
        var meshOutcomes = new Scene3DShaderMeshPrepOutcome[waveMeshes.Count];
        string? fatalDeviceError = null;

        try
        {
            await Task.Run(async () =>
            {
                using var session = new Scene3DShaderAssetSession(assetsManager, ResolveSceneDependencyDiskPath);
                using var gate = new SemaphoreSlim(Scene3DShaderMaxPrepConcurrency);
                var cache = ShaderPreviewSceneCache.Shared;

                var materialTasks = new Task[waveMaterials.Count];
                for (int i = 0; i < waveMaterials.Count; i++)
                {
                    int idx = i;
                    var work = waveMaterials[idx];
                    materialTasks[idx] = Task.Run(async () =>
                    {
                        await gate.WaitAsync(prepToken).ConfigureAwait(false);
                        try
                        {
                            prepToken.ThrowIfCancellationRequested();
                            var prepared = session.TryPrepareMaterial(snapshot, work.Item, cache, prepToken);
                            if (prepared == null)
                            {
                                materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false);
                                return;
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
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
                            materialOutcomes[idx] = new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, prepToken);
                }

                if (materialTasks.Length > 0)
                {
                    await Task.WhenAll(materialTasks).ConfigureAwait(false);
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

                var meshTasks = new List<Task>(waveMeshes.Count);
                for (int i = 0; i < waveMeshes.Count; i++)
                {
                    int idx = i;
                    var work = waveMeshes[idx];
                    bool hasReadyMaterial = work.HasAlreadyReadyMaterial
                        || (work.WaveMaterialKeys != null && work.WaveMaterialKeys.Overlaps(readyWaveMaterials));
                    if (!hasReadyMaterial)
                    {
                        meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Pending, Skipped: true);
                        continue;
                    }

                    meshTasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(prepToken).ConfigureAwait(false);
                        try
                        {
                            prepToken.ThrowIfCancellationRequested();
                            var preparedMesh = session.TryPrepareMesh(snapshot, work.MeshIndex, work.FallbackPayload, prepToken);
                            if (preparedMesh == null)
                            {
                                meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Unsupported);
                                return;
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
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                            meshOutcomes[idx] = new Scene3DShaderMeshPrepOutcome(work.MeshIndex, Scene3DShaderAssetState.Unsupported);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, prepToken));
                }

                if (meshTasks.Count > 0)
                {
                    await Task.WhenAll(meshTasks).ConfigureAwait(false);
                }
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
            Logger.Warning($"Real shader wave preparation encountered an error: {ex.Message}");
        }

        string? capturedFatal = Volatile.Read(ref fatalDeviceError);
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
            {
                return;
            }

            _scene3DShaderPreparing = false;
            if (capturedFatal != null)
            {
                HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                return;
            }

            bool anyReady = false;
            for (int i = 0; i < materialOutcomes.Length; i++)
            {
                var outcome = materialOutcomes[i];
                if (outcome.MaterialKey == 0)
                {
                    continue;
                }

                _scene3DShaderMaterialStates[outcome.MaterialKey] = outcome.State;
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
                    _scene3DShaderMeshStates.Remove(outcome.MeshIndex);
                    continue;
                }

                if (outcome.State == Scene3DShaderAssetState.Pending)
                {
                    continue;
                }

                _scene3DShaderMeshStates[outcome.MeshIndex] = outcome.State;
                if (outcome.State == Scene3DShaderAssetState.Ready)
                {
                    anyReady = true;
                }
            }

            _scene3DShaderAssetsChanged |= anyReady;
            UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);

            if (anyReady || _scene3DShaderHasMoreToPrepare)
            {
                TickScene3DShaderView();
            }
        });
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
                        Logger.Warning($"Real shader session mesh update skipped for mesh {meshIndex}: {ex.Message}");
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
                        Logger.Warning($"Real shader animated mesh update skipped for item {itemIndex}: {ex.Message}");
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

                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            });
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

        var editKey = item.MaterialPathId != 0
            ? Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId)
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);
        if (!_scene3DShaderMaterialKeys.TryGetValue(editKey, out key))
        {
            key = _scene3DShaderMaterialKeys.Count + 1;
            _scene3DShaderMaterialKeys[editKey] = key;
        }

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
