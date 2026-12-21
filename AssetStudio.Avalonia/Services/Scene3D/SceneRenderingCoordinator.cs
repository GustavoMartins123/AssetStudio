#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneRenderingCoordinator : IDisposable
{
    private readonly Scene3DShaderViewSessionState _state;
    private readonly ISceneRenderingHost _host;
    private readonly Scene3DEnvironmentCoordinator _environment;
    private ShaderPreviewSceneCache? _sessionShaderCache;
    private Func<ExecutionContextToken>? _executionTokenProvider;
    private ExecutionContextToken _environmentLoadToken = ExecutionContextToken.Empty;

    public SceneRenderingCoordinator(Scene3DShaderViewSessionState state, ISceneRenderingHost host)
        : this(state, host, shaderSceneCache: null, executionTokenProvider: null)
    {
    }

    public SceneRenderingCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        ShaderPreviewSceneCache? shaderSceneCache,
        Func<ExecutionContextToken>? executionTokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
        _sessionShaderCache = shaderSceneCache;
        _executionTokenProvider = executionTokenProvider;
        _environment = new Scene3DEnvironmentCoordinator(
            state,
            host,
            LogWarningOnce,
            OnEnvironmentFatalDeviceFailure,
            OnEnvironmentUpdateStatus,
            OnEnvironmentTick,
            OnEnvironmentTryReleaseIdleHeaders,
            shaderSceneCacheProvider: () => _sessionShaderCache);
    }

    public Scene3DShaderViewSessionState State => _state;

    public ShaderPreviewSceneCache? SessionShaderCache
    {
        get => _sessionShaderCache;
        set => _sessionShaderCache = value;
    }

    public Func<ExecutionContextToken>? ExecutionTokenProvider
    {
        get => _executionTokenProvider;
        set => _executionTokenProvider = value;
    }

    private ExecutionContextToken CaptureExecutionToken()
    {
        var token = _executionTokenProvider?.Invoke() ?? ExecutionContextToken.Empty;
        _state.ActiveExecutionToken = token;
        return token;
    }

    private bool IsExecutionTokenCurrent(ExecutionContextToken captured)
    {
        if (captured.IsEmpty)
        {
            return true;
        }

        var current = _executionTokenProvider?.Invoke() ?? _state.ActiveExecutionToken;
        if (current.IsEmpty)
        {
            return false;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, current)
            : ExecutionContextValidator.IsSessionCurrent(captured, current);
    }

    private void OnEnvironmentFatalDeviceFailure(int generation, string reason)
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        _state.EnvironmentLoading = false;
        HandleFatalDeviceFailure(generation, reason);
    }

    private void OnEnvironmentUpdateStatus(int renderedCount, bool force)
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        if (_state.EnvironmentLoadCompleted)
        {
            _state.EnvironmentLoading = false;
        }

        UpdateStatus(renderedCount, force);
    }

    private void OnEnvironmentTick()
    {
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        if (_state.EnvironmentLoadCompleted)
        {
            _state.EnvironmentLoading = false;
        }

        Tick();
    }

    private void OnEnvironmentTryReleaseIdleHeaders(int generation)
    {
        _state.EnvironmentLoading = false;
        if (_state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(_environmentLoadToken))
        {
            return;
        }

        TryReleaseIdleSessionHeaders(generation);
    }

    public static int MaxPrepConcurrency =>
        Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: false, Environment.ProcessorCount);

    public static bool ShouldDeferLiveUpdateToArmedRaf(bool rafActive, bool rafScheduled, bool workerRenderBusy) =>
        rafActive && rafScheduled && workerRenderBusy;

    public static bool TryArmRafGeneration(bool rafActive, long currentGeneration, ref long scheduledGeneration)
    {
        if (!rafActive || currentGeneration <= 0 || scheduledGeneration == currentGeneration)
        {
            return false;
        }

        scheduledGeneration = currentGeneration;
        return true;
    }

    public static bool TryConsumeRafCallback(
        bool rafActive,
        long callbackGeneration,
        long currentGeneration,
        ref long scheduledGeneration)
    {
        if (!rafActive || callbackGeneration != currentGeneration)
        {
            if (scheduledGeneration == callbackGeneration)
            {
                scheduledGeneration = 0;
            }
            return false;
        }

        scheduledGeneration = 0;
        return true;
    }

    public static bool CanRecycleWorker(
        bool hasWorker,
        bool workerExited,
        bool deviceFailed,
        ShaderPreviewBackendKind? workerBackendKind,
        ShaderPreviewBackendKind? preferredBackend,
        bool workerOpenGlViewportMatches,
        bool workerUsesVulkanZeroCopy,
        bool workerCreatedWithSharedPresent,
        bool desiredEnableSharedPresent,
        long? workerAdapterLuid,
        long? desiredAdapterLuid)
    {
        if (!hasWorker || workerExited || deviceFailed)
        {
            return false;
        }

        if (workerBackendKind != preferredBackend)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            return workerOpenGlViewportMatches && !workerUsesVulkanZeroCopy;
        }

        if (!workerOpenGlViewportMatches)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.Vulkan)
        {
            return workerUsesVulkanZeroCopy && workerAdapterLuid == desiredAdapterLuid;
        }

        return !workerUsesVulkanZeroCopy
            && workerCreatedWithSharedPresent == desiredEnableSharedPresent
            && workerAdapterLuid == desiredAdapterLuid;
    }

    public static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        item != null
        && item.MaterialPathId == 0
        && string.IsNullOrEmpty(item.MaterialSourceFileName)
        && string.Equals(item.MaterialName, "Sprite", StringComparison.Ordinal)
        && item.IsUnlit
        && item.IsDoubleSided;

    public static bool TryReclaimStreamingWaveLohGarbage(
        ref long lastTrimAllocatedBytes,
        long allocationIntervalBytes = Scene3DShaderViewSessionState.WaveLohTrimAllocationIntervalBytes)
    {
        long allocatedNow = GC.GetTotalAllocatedBytes(precise: false);
        long last = Volatile.Read(ref lastTrimAllocatedBytes);
        if (last == 0)
        {
            Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
            return false;
        }

        if (allocatedNow - last < allocationIntervalBytes)
        {
            return false;
        }

        Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
        return true;
    }

    public static void UploadPreparedMesh(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        int meshKey,
        PreparedScene3DShaderMesh preparedMesh)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(preparedMesh);

        if (preparedMesh.PrepackedSplit is { } prepacked)
        {
            renderer.AddPrepackedMesh(
                meshKey,
                prepacked.Stream0,
                prepacked.Stream1,
                prepacked.Stream2,
                prepacked.Indices,
                prepacked.LocalMin,
                prepacked.LocalMax);
        }
        else
        {
            renderer.AddMesh(meshKey, preparedMesh.Vertices, preparedMesh.Indices);
        }
    }

    public static PreparedScene3DShaderMesh BuildPrepackedFromPayload(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            if (payload.SourceMesh != null)
            {
                var fromSource = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    payload.SourceMesh,
                    payload.FirstSubMesh,
                    payload.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), fromSource.Indices)
                {
                    HasFullVertexData = true,
                    Occluder = payload.OccluderMesh,
                    PrepackedSplit = fromSource
                };
            }

            var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(
                payload.InterleavedPosNormUv,
                payload.Indices,
                payload.Uv1);
            return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
            {
                HasFullVertexData = false,
                Occluder = payload.OccluderMesh,
                PrepackedSplit = prepacked
            };
        }
        catch
        {
            return Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        }
    }

    public static PreparedScene3DShaderMesh BuildPrepackedFromAnimatedFrame(Scene3DAnimatedMeshFrame frame)
    {
        try
        {
            if (frame.SourceMesh != null && frame.UnityPositions != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount,
                    frame.UnityPositions,
                    frame.UnityNormals);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.SourceMesh != null && (frame.Vertices == null || frame.Vertices.Length == 0))
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.Vertices != null && frame.Indices != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(frame.Vertices, frame.Indices);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = false,
                    PrepackedSplit = prepacked
                };
            }
        }
        catch
        {
        }

        return Scene3DShaderAssetSession.BuildAnimatedMeshVertices(frame);
    }

    public static int ComputeRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws) =>
        ComputeRenderSignature(request, displayMode, draws, Scene3DShaderRenderOptions.LegacyDefault);

    public static int ComputeRenderSignature(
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
        hash.Add(renderOptions.EnableGpuOcclusionCulling);

        HashLighting(ref hash, request.EffectiveLighting);
        HashWalkAvatar(ref hash, request.WalkAvatar);
        HashDraws(ref hash, draws);
        return hash.ToHashCode();
    }

    private static void HashLighting(ref HashCode hash, Scene3DEffectiveLighting? lighting)
    {
        if (lighting == null)
        {
            hash.Add(0);
            return;
        }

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

    private static void HashWalkAvatar(ref HashCode hash, Scene3DWalkAvatarGpuPayload? walkAvatarSig)
    {
        if (walkAvatarSig is not { } avatar)
        {
            hash.Add(0);
            return;
        }

        hash.Add(1);
        hash.Add(avatar.GeometryVersion);
        hash.Add(avatar.WorldUnity);
        hash.Add((int)avatar.ShadingMode);
        hash.Add(avatar.OutlineWidthMeters);
        hash.Add(avatar.SkinPoseHash);
        hash.Add(avatar.HasExplicitLighting);
        if (avatar.HasExplicitLighting)
        {
            hash.Add(avatar.LightDirUnity);
            hash.Add(avatar.LightColor);
            hash.Add(avatar.AmbientSky);
            hash.Add(avatar.AmbientGround);
            hash.Add(avatar.LocalLightCount);
            if (avatar.LocalLights is { } localLightsSig)
            {
                int sigCount = Math.Min(Math.Min(avatar.LocalLightCount, localLightsSig.Length), 4);
                for (int li = 0; li < sigCount; li++)
                {
                    hash.Add(localLightsSig[li].PositionLH);
                    hash.Add(localLightsSig[li].Range);
                    hash.Add(localLightsSig[li].Color);
                }
            }
        }
        if (avatar.ContactShadow is { } contactShadowSig)
        {
            hash.Add(1);
            hash.Add(contactShadowSig.WorldUnity);
            hash.Add(contactShadowSig.Opacity);
            hash.Add(contactShadowSig.LeftFootLocalXZ);
            hash.Add(contactShadowSig.RightFootLocalXZ);
            hash.Add(contactShadowSig.LeftFootStrength);
            hash.Add(contactShadowSig.RightFootStrength);
        }
        else
        {
            hash.Add(0);
        }
    }

    private static void HashDraws(ref HashCode hash, IReadOnlyList<Scene3DShaderDraw> draws)
    {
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
            hash.Add(draw.SecondaryReflectionProbeIndex);
            hash.Add(draw.ReflectionProbeBlendWeight);
            hash.Add(draw.ShadowPassOnly);
            hash.Add(draw.RenderingLayerMask);
            hash.Add(draw.WorldUnity);
        }
    }

    public static void ReleaseUnpresentedFrame(Scene3DShaderViewWorker worker, Scene3DShaderFrame? frame)
    {
        frame?.OpenGlPresentPacket?.Release();
        if (frame?.VulkanPresentPacket is { } packet)
        {
            DiscardVulkanFrame(worker, packet);
        }
    }

    public static void DiscardVulkanFrame(Scene3DShaderViewWorker worker, VulkanZeroCopyFramePacket packet)
    {
        try
        {
            Task discard = worker.DiscardVulkanPresentFrameAsync(packet);
            if (!discard.IsCompletedSuccessfully)
            {
                _ = discard.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static void NotifyVulkanPresentConsumerCompletedSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet,
        bool consumerSignaledExternalSemaphore)
    {
        try
        {
            Task notifyTask = worker.NotifyVulkanPresentConsumerCompletedAsync(packet, consumerSignaledExternalSemaphore);
            if (!notifyTask.IsCompletedSuccessfully)
            {
                _ = notifyTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static bool FlushVulkanPresentSlotForFenceConsumerSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet)
    {
        try
        {
            var flushTask = worker.FlushVulkanPresentSlotForFenceConsumerAsync(packet);
            if (flushTask.Wait(TimeSpan.FromSeconds(2)))
            {
                return flushTask.Result;
            }
            _ = flushTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(static inner => inner is OperationCanceledException or ObjectDisposedException))
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return false;
    }

    public void OnShaderViewToggled(bool enabled)
    {
        _state.ShaderEnabledFlag = enabled;
        if (enabled)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    public void OnOptionsChanged()
    {
        _state.NeedsFrameRefresh = true;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _host.NotifyShaderOptionsChanged();
        UpdateStatus(_state.LastRenderedCount, force: true);
        Tick();
    }

    public void OnLiveUpdateRequested()
    {
        if (_state.IsSuspendedForHiddenTab
            || _state.DeferShaderViewStartDuringSceneLoad
            || !_host.IsShaderViewEnabled
            || !_host.IsSceneModeActive
            || _host.IsClosingOrClosed)
        {
            return;
        }

        var worker = _state.Worker;
        if (ShouldDeferLiveUpdateToArmedRaf(_state.RafActive, _state.IsRafScheduled, worker is { IsRenderBusy: true }))
        {
            worker!.NotifyInteractiveMotion();
            _state.NeedsFrameRefresh = true;
            return;
        }

        worker?.NotifyInteractiveMotion();
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public void OnSceneResetRequested()
    {
        if (_state.DeferShaderViewStartDuringSceneLoad)
        {
            return;
        }

        Stop();
        if (_host.IsSceneModeActive
            && _host.IsShaderViewEnabled
            && _host.IsShaderViewAvailable
            && !_host.IsClosingOrClosed)
        {
            Start();
        }
    }

    public void SuspendForHiddenTab()
    {
        _state.IsSuspendedForHiddenTab = true;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        _state.DeferredPresentRetry = false;
        _state.Preparing = false;
        _state.EnvironmentLoading = false;
        _state.DeferredLightmapLoading = false;
        _state.RafActive = false;
        _state.RafGeneration++;
        Volatile.Write(ref _state.ScheduledRafGeneration, 0L);

        _host.StopFrameLoop();
        _state.ReplacePrepCts(null);
        _state.Worker?.ClearPendingWork();
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        _host.InvalidatePendingSurfacePresents();

        _state.NeedsFrameRefresh = true;
        if (_state.Snapshot != null && !_state.EnvironmentLoadCompleted)
        {
            _state.HasMoreToPrepare = true;
        }
    }

    public void ResumeAfterHiddenTab()
    {
        if (!_state.IsSuspendedForHiddenTab)
        {
            return;
        }

        _state.IsSuspendedForHiddenTab = false;
        if (_host.IsClosingOrClosed
            || !_host.IsSceneModeActive
            || !_host.IsShaderViewEnabled
            || !_host.IsShaderViewAvailable)
        {
            return;
        }

        _ = CaptureExecutionToken();
        if (_state.Worker != null && _state.Snapshot != null && _state.PrepCts == null)
        {
            var prepToken = _state.ReplacePrepCts(new CancellationTokenSource())!.Token;
            if (_state.AssetSession != null && !_state.EnvironmentLoadCompleted)
            {
                var freshReq = _host.CaptureViewRequest();
                if (freshReq != null && ReferenceEquals(freshReq.Snapshot, _state.Snapshot))
                {
                    _environmentLoadToken = _state.ActiveExecutionToken;
                    _state.EnvironmentLoading = true;
                    _environment.StartEnvironmentLoadAsync(_state.Worker, _state.AssetSession, freshReq, _state.Generation, prepToken);
                }
            }
        }

        _state.NeedsFrameRefresh = true;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _host.EnsureFrameLoopRunning();
        Tick();
    }

    public void PauseForSceneTransition()
    {
        _state.DeferShaderViewStartDuringSceneLoad = true;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.DeferredPresentRetry = false;
        _state.Preparing = false;
        _host.StopFrameLoop();
        _host.SuspendForHiddenTab();

        _state.ReplacePrepCts(null);
        _state.Worker?.ClearPendingWork();
        _host.SetShaderFrame(null);
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        _host.InvalidatePendingSurfacePresents();
    }

    public void BeginSceneTransition() => PauseForSceneTransition();

    public void EndSceneTransition()
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        if (!_host.IsClosingOrClosed && _host.IsSceneModeActive)
        {
            _host.ResumeAfterHiddenTab();
            if (_host.IsShaderViewEnabled && _host.IsShaderViewAvailable)
            {
                Start();
            }
        }
    }

    public void ResumeAfterAbortedTransition()
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        if (!_host.IsClosingOrClosed && _host.IsSceneModeActive && _host.CurrentSnapshot != null)
        {
            _host.ResumeAfterHiddenTab();
            if (_host.IsShaderViewEnabled && _host.IsShaderViewAvailable)
            {
                Start();
            }
            return;
        }

        Stop();
    }

    public void Start()
    {
        if (!_host.IsShaderViewAvailable || _host.IsClosingOrClosed)
        {
            _state.ShaderEnabledFlag = false;
            return;
        }

        _state.ShaderEnabledFlag = _host.IsShaderViewEnabled;
        if (!_host.IsSceneModeActive)
        {
            return;
        }

        _state.IsSuspendedForHiddenTab = false;
        _ = CaptureExecutionToken();
        _state.Clock.Restart();
        _state.DeviceFailed = false;
        Volatile.Write(ref _state.LastRenderedSignature, 0);
        _state.LastCapturedDirtyVersion = -1;
        _state.LastAnimatedRenderTimestamp = 0;
        _state.LastStatusUpdateTimestamp = 0;
        _state.NeedsFrameRefresh = true;
        _state.DeferredPresentRetry = false;
        _state.HasAnimatedVisibleDraws = false;
        _state.LastDisplayMode = _host.GetActiveDisplayMode();
        _host.StartFrameLoop();
        _host.SetGpuHiZActive(true);
        _host.SetShaderViewStatusText("Preparing unified shaders...");
        Tick();

        if (_state.Snapshot == null)
        {
            _host.PostToUi(Tick, Scene3DUiDispatchPriority.Render);
        }
    }

    public void Stop(bool synchronousDispose = false)
    {
        _state.IsSuspendedForHiddenTab = false;
        _state.EnvironmentLoading = false;
        _environmentLoadToken = ExecutionContextToken.Empty;
        _state.DeferShaderViewStartDuringSceneLoad = false;
        _state.ShaderEnabledFlag = _host.IsShaderViewEnabled;
        _state.Generation++;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        _state.DeferredPresentRetry = false;
        _host.StopFrameLoop();
        _host.InvalidatePendingSurfacePresents();

        _state.ReplacePrepCts(null);

        var worker = _state.Worker;
        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;
        var session = _state.AssetSession;
        _state.AssetSession = null;
        bool shouldCompactLoh = !_host.IsSceneModeActive && ShouldRequestLohCompactionOnTeardown(worker, session);

        _host.SetShaderFrame(null);
        _host.NativeScenePresentationActive = false;
        _host.IsGpuPreviewHostVisible = false;
        _host.SetOverlayHostVisible(false);
        _ = synchronousDispose ? _host.ResetGpuSurfaceAsync() : _host.ResetGpuSurfaceImportsAsync();
        _host.ClearVulkanZeroCopyCallbacks();
        _host.SetGpuHiZActive(false);
        if (_host.IsSceneModeActive && !_host.IsShaderViewEnabled)
        {
            _host.RequestDeferredGlFallbackSyncIfNeeded();
        }

        TeardownWorkerAndSession(worker, session, synchronousDispose, shouldCompactLoh);
        _state.ClearSceneState(clearStreamCaches: !_host.IsSceneModeActive);
        _state.Clock.Reset();
        _host.SetShaderViewStatusText(string.Empty);
    }

    private void TeardownWorkerAndSession(
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session,
        bool synchronousDispose,
        bool shouldCompactLoh)
    {
        worker?.ClearPendingWork();

        if (synchronousDispose)
        {
            _state.TransitionGate.DrainSynchronous(TimeSpan.FromSeconds(5));
            try { worker?.Dispose(); } catch { }
            try { session?.Dispose(); } catch { }
            return;
        }

        if (worker == null && session == null)
        {
            return;
        }

        _ = _state.TransitionGate.EnqueueTeardown(
            clearPending: null,
            disposeResources: () =>
            {
                try { worker?.Dispose(); } catch { }
            },
            awaitCompletion: async () =>
            {
                if (worker != null)
                {
                    try { await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                }
                try { session?.Dispose(); } catch { }
            },
            requestLohCompaction: shouldCompactLoh);
    }

    private bool ShouldRequestLohCompactionOnTeardown(
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session)
    {
        if (worker == null && session == null)
        {
            return false;
        }

        return _state.MaterialStates.Count > 0
            || _state.MeshTiers.Count > 0
            || _state.HasRenderedUnifiedFrame
            || (session != null && session.TotalBundleOpenCount > 0)
            || GC.GetTotalMemory(forceFullCollection: false) >= 128L * 1024 * 1024;
    }

    public bool IsPresentGenerationCurrent(int generation) =>
        generation == _state.Generation
        && !_host.IsClosingOrClosed
        && _host.IsShaderViewEnabled
        && _host.IsSceneModeActive
        && _host.IsCompositeAllowed(_host.GetActiveDisplayMode())
        && !_host.IsMeshDebugModeActive;

    public void WakeDeferredPresentRetryIfNeeded(int generation)
    {
        if (!IsPresentGenerationCurrent(generation))
        {
            return;
        }

        bool needsWake = _state.DeferredPresentRetry
            || _state.NeedsFrameRefresh
            || _state.ConsecutiveSharedBusyCount > 0
            || (_host.IsViewportAvailable && _host.GetDirtyVersion() != _state.LastCapturedDirtyVersion);
        if (!needsWake)
        {
            return;
        }

        _state.DeferredPresentRetry = false;
        Tick();
    }

    public void OnMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot == null || _host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
        {
            return;
        }

        var executionToken = CaptureExecutionToken();
        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || _state.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrent(executionToken)
                || !_host.IsShaderViewEnabled
                || _state.Worker == null
                || !ReferenceEquals(snapshot, _state.Snapshot)
                || _host.IsMeshStreamingActive)
            {
                return;
            }

            _state.NextPrepItem = 0;
            _state.HasMoreToPrepare = true;
            Tick();
        }, Scene3DUiDispatchPriority.Render);
    }

    public void OnStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
    {
        if (snapshot == null || batch == null || batch.Count == 0 || _host.IsClosingOrClosed || _state.IsSuspendedForHiddenTab)
        {
            return;
        }

        var executionToken = CaptureExecutionToken();
        bool workerReadyForSnapshot = _state.Worker != null && ReferenceEquals(_state.Snapshot, snapshot);
        if (!_state.TryFilterAndStageStreamedMeshBatch(snapshot, batch, workerReadyForSnapshot, out var toUpload))
        {
            return;
        }

        _host.PostToUi(() =>
        {
            if (_host.IsClosingOrClosed
                || _state.IsSuspendedForHiddenTab
                || !IsExecutionTokenCurrent(executionToken)
                || !ReferenceEquals(snapshot, _state.StreamUsageMap?.Snapshot))
            {
                return;
            }

            if (!_host.IsShaderViewEnabled)
            {
                _state.ShaderEnabledFlag = false;
                return;
            }

            if (_state.Worker == null || !ReferenceEquals(snapshot, _state.Snapshot))
            {
                if (workerReadyForSnapshot)
                {
                    _state.StagePendingFastMeshes(snapshot, toUpload);
                }
                Tick();
                if (_state.Worker == null || !ReferenceEquals(snapshot, _state.Snapshot))
                {
                    return;
                }
            }

            DispatchFastFallbackMeshUploads(
                _state.Worker,
                toUpload,
                _state.Generation,
                _state.PrepCts?.Token ?? CancellationToken.None);
        }, Scene3DUiDispatchPriority.Render);
    }

    public TerrainData? ResolveTerrainDataEphemeral(string sourceFileName, long pathId)
    {
        if (string.IsNullOrEmpty(sourceFileName) || pathId == 0)
        {
            return null;
        }

        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(pathId, out var obj) && obj is TerrainData td)
            {
                return td;
            }
        }
        return null;
    }

    public Mesh? ResolveMeshForDebugEphemeral(Scene3DUniqueMesh unique)
    {
        if (unique == null || string.IsNullOrEmpty(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        var files = _host.AssetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh m)
            {
                return m;
            }
        }
        return null;
    }

    public async Task<Scene3DGpuPickOutcomeData?> PickItemOnGpuAsync(
        Scene3DGpuPickRequestData request,
        CancellationToken cancellationToken)
    {
        var worker = _state.Worker;
        if (worker == null
            || _state.DeviceFailed
            || !ReferenceEquals(_state.Snapshot, request.Snapshot)
            || request.Candidates.Count == 0)
        {
            return null;
        }

        var drawState = GetOrBuildDrawStateSnapshot();
        var (gpuCandidates, itemsByIndex, unresolvedIndices) = BuildGpuPickCandidates(request, drawState);
        if (gpuCandidates.Count == 0)
        {
            return new Scene3DGpuPickOutcomeData(Hit: null, UsedGpuPick: false, UnresolvedCandidateIndices: unresolvedIndices);
        }

        try
        {
            var pickResult = await worker.ScheduleInteractiveAsync(
                renderer => renderer.PickItemAtPixel(
                    gpuCandidates,
                    request.ClickX,
                    request.ClickY,
                    request.ViewportWidth,
                    request.ViewportHeight,
                    request.ViewRightHanded,
                    request.ProjectionOpenGl,
                    request.EyeRightHanded,
                    request.NearPlane,
                    request.FarPlane,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);

            Scene3DPickHit? hit = null;
            if (pickResult.HasValue && itemsByIndex.TryGetValue(pickResult.Value.ItemIndex, out var hitItem))
            {
                hit = new Scene3DPickHit(hitItem, pickResult.Value.Distance, pickResult.Value.WorldHitRH, UsedTriangleTest: true);
            }

            return new Scene3DGpuPickOutcomeData(Hit: hit, UsedGpuPick: true, UnresolvedCandidateIndices: unresolvedIndices);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogWarningOnce("gpu-pick", ex.Message, $"Scene 3D GPU picking fell back to CPU ray picker: {ex.Message}");
            return null;
        }
    }

    private (List<Scene3DGpuPickCandidate> Candidates, Dictionary<int, Scene3DRenderItem> ItemsByIndex, HashSet<int>? Unresolved)
        BuildGpuPickCandidates(Scene3DGpuPickRequestData request, Scene3DShaderDrawStateSnapshot drawState)
    {
        var gpuCandidates = new List<Scene3DGpuPickCandidate>(request.Candidates.Count);
        var itemsByIndex = new Dictionary<int, Scene3DRenderItem>(request.Candidates.Count);
        HashSet<int>? unresolvedIndices = null;
        var environment = request.Snapshot.Environment;
        bool enableFog = _host.EnableSceneFog;

        for (int i = 0; i < request.Candidates.Count; i++)
        {
            var cand = request.Candidates[i];
            var item = cand.Item;
            if (item == null || Scene3DEnvironmentCoordinator.ShouldSkipHeightFogItem(environment, item, enableFog, out _))
            {
                continue;
            }

            if (item.IsCollider || !drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
            {
                unresolvedIndices ??= new HashSet<int>();
                unresolvedIndices.Add(item.Index);
                continue;
            }

            int materialKey = 0;
            bool isFallbackPbr = false;
            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            if (drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
            {
                materialKey = liveKey;
                isFallbackPbr = true;
            }
            else if (TryGetRealMaterialKey(item, drawState.DeclaredLightmaps, request.Uses2DRenderer, out int realMatKey, out _, out _, out _))
            {
                materialKey = realMatKey;
                isFallbackPbr = false;
            }

            bool fallbackDoubleSided = item.IsDoubleSided || item.AlphaMode != 0;
            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(cand.World);
            gpuCandidates.Add(new Scene3DGpuPickCandidate(
                ItemIndex: item.Index,
                MeshKey: meshKey,
                MaterialKey: materialKey,
                IsFallbackPbr: isFallbackPbr,
                WorldUnity: worldUnity,
                FallbackDoubleSided: fallbackDoubleSided));
            itemsByIndex[item.Index] = item;
        }

        return (gpuCandidates, itemsByIndex, unresolvedIndices);
    }

    public void Tick()
    {
        if (_state.IsSuspendedForHiddenTab
            || !_host.IsShaderViewEnabled
            || _state.DeviceFailed
            || !_host.IsSceneModeActive
            || _host.IsClosingOrClosed
            || _host.IsWindowMinimized
            || !_host.IsViewportAvailable
            || _host.IsRenderingPaused)
        {
            return;
        }

        var activeDisplayMode = _host.GetActiveDisplayMode();
        if (HandleDisplayModeGate(activeDisplayMode))
        {
            return;
        }

        long dirtyVersion = _host.GetDirtyVersion();
        bool showInactiveObjects = _host.ShowInactiveObjects;
        bool needsAnimatedRefresh = _state.HasAnimatedVisibleDraws
            && ElapsedMillisecondsSince(_state.LastAnimatedRenderTimestamp) >= Scene3DShaderViewSessionState.AnimatedIdleIntervalMs;
        if (ShouldSkipIdleOrDebouncedTick(dirtyVersion, showInactiveObjects, needsAnimatedRefresh))
        {
            return;
        }

        var request = _host.CaptureViewRequest();
        if (request == null || !ReferenceEquals(request.Snapshot, _host.CurrentSnapshot))
        {
            return;
        }

        if (!EnsureWorkerReadyForRequest(request, out var worker, out var session, out bool isNewSnapshot))
        {
            return;
        }

        bool dirtyChanged = isNewSnapshot || dirtyVersion != _state.LastCapturedDirtyVersion;
        bool isImmediateInput = RecordCapturedFrameState(request, dirtyVersion, isNewSnapshot, dirtyChanged, worker);
        var prepToken = _state.PrepCts?.Token ?? CancellationToken.None;
        int generation = _state.Generation;

        SyncLiveOverrideFallbackMaterials(worker, request, generation, prepToken);
        TriggerNextPrepWaveIfNeeded(worker, session, request, showInactiveObjects, generation, prepToken);
        SyncDynamicMeshes(worker, request, generation, prepToken);

        if (!dirtyChanged && !_state.AssetsChanged && !_state.NeedsFrameRefresh && !needsAnimatedRefresh)
        {
            return;
        }

        DispatchRenderFrame(worker, request, activeDisplayMode, isImmediateInput, needsAnimatedRefresh, generation, prepToken);
    }

    private bool HandleDisplayModeGate(Scene3DDisplayMode activeDisplayMode)
    {
        bool meshDebugBlocksComposite = _host.IsMeshDebugModeActive;
        bool displayModeChanged = activeDisplayMode != _state.LastDisplayMode;
        if (!_host.IsCompositeAllowed(activeDisplayMode) || meshDebugBlocksComposite)
        {
            _state.LastDisplayMode = activeDisplayMode;
            _state.NeedsFrameRefresh = true;
            Volatile.Write(ref _state.LastRenderedSignature, 0);
            if (displayModeChanged || meshDebugBlocksComposite || _state.LastRenderedCount != 0 || _state.HasRenderedUnifiedFrame)
            {
                _state.HasRenderedUnifiedFrame = false;
                _host.NativeScenePresentationActive = false;
                _host.SetShaderFrame(null);
                _host.IsGpuPreviewHostVisible = false;
                _host.SetOverlayHostVisible(false);
                UpdateStatus(0, force: false);
            }
            return true;
        }

        if (displayModeChanged)
        {
            _state.LastDisplayMode = activeDisplayMode;
            _state.NeedsFrameRefresh = true;
            Volatile.Write(ref _state.LastRenderedSignature, 0);
        }
        return false;
    }

    private bool ShouldSkipIdleOrDebouncedTick(long dirtyVersion, bool showInactiveObjects, bool needsAnimatedRefresh)
    {
        bool needsMorePrep = !_state.Preparing && (_state.HasMoreToPrepare
            || _state.UrgentFullMeshUpgrades.Count > 0
            || _state.PrepUses2DRenderer != _host.Uses2DRenderer
            || (showInactiveObjects && _state.PrepShowInactive != true));
        bool isStreamingActiveBeforeTick = _state.Preparing || needsMorePrep;
        bool streamingRedrawReady = !isStreamingActiveBeforeTick
            || !_state.HasRenderedUnifiedFrame
            || ElapsedMillisecondsSince(_state.LastStreamingRenderTimestamp) >= Scene3DShaderViewSessionState.StreamingRedrawIntervalMs;

        if (_state.Snapshot != null
            && _state.Worker != null
            && dirtyVersion == _state.LastCapturedDirtyVersion
            && !(_state.AssetsChanged && streamingRedrawReady)
            && !_state.NeedsFrameRefresh
            && !(needsAnimatedRefresh && streamingRedrawReady)
            && !needsMorePrep)
        {
            if (_state.HasRenderedUnifiedFrame)
            {
                _host.SyncOverlayHostVisibility(allowOverlay: _host.NativeScenePresentationActive, invalidate: false);
            }
            return true;
        }

        if (_state.Worker != null
            && _state.AssetSession != null
            && _state.Snapshot != null
            && ReferenceEquals(_state.Snapshot, _host.CurrentSnapshot)
            && _state.PendingTransitionSnapshot == null)
        {
            var (pendingW, pendingH) = _host.GetPendingTargetPixelSize();
            double nowMs = Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
            if (_state.ResizeDebouncer.ShouldDeferResize(pendingW, pendingH, nowMs))
            {
                _state.NeedsFrameRefresh = true;
                _host.EnsureFrameLoopRunning();
                return true;
            }
        }

        return false;
    }

    private bool EnsureWorkerReadyForRequest(
        Scene3DShaderViewRequest request,
        out Scene3DShaderViewWorker worker,
        out Scene3DShaderAssetSession session,
        out bool isNewSnapshot)
    {
        worker = null!;
        session = null!;
        isNewSnapshot = false;

        if (_state.PendingTransitionSnapshot != null
            && ReferenceEquals(request.Snapshot, _state.PendingTransitionSnapshot)
            && _state.PendingTransitionGeneration == _state.Generation)
        {
            return false;
        }

        var existingWorker = _state.Worker;
        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        bool isOpenGlPrimary = preferredBackend == ShaderPreviewBackendKind.OpenGL;
        bool isNativeD3D11Primary = preferredBackend == ShaderPreviewBackendKind.Direct3D11;
        if (existingWorker == null && isOpenGlPrimary && _host.SharedOpenGlViewport == null)
        {
            return false;
        }

        bool backendChanged = existingWorker != null && _state.WorkerBackendKind != preferredBackend;
        bool zeroCopyUpgradedAfterGlInit = existingWorker != null
            && !_state.WorkerUsesVulkanZeroCopy
            && !isNativeD3D11Primary
            && _host.SupportsZeroCopyD3D11Interop
            && (!_state.WorkerCreatedWithSharedPresent
                || _state.WorkerAdapterLuid != _host.PreferredD3D11AdapterLuid);

        if (existingWorker == null
            || _state.AssetSession == null
            || !ReferenceEquals(request.Snapshot, _state.Snapshot)
            || backendChanged
            || (isOpenGlPrimary && !ReferenceEquals(existingWorker.OpenGlViewport, _host.SharedOpenGlViewport))
            || zeroCopyUpgradedAfterGlInit)
        {
            isNewSnapshot = true;
            ResetWorkerForNewSnapshot(request);
            existingWorker = _state.Worker;
            if (existingWorker == null || _state.AssetSession == null)
            {
                return false;
            }
        }

        worker = existingWorker;
        session = _state.AssetSession!;
        return true;
    }

    private bool RecordCapturedFrameState(
        Scene3DShaderViewRequest request,
        long dirtyVersion,
        bool isNewSnapshot,
        bool dirtyChanged,
        Scene3DShaderViewWorker worker)
    {
        bool occluderDirtyFromWave = _state.PendingOccluderDirtyFromWave;
        _state.PendingOccluderDirtyFromWave = false;
        bool gpuOcclusionChanged = isNewSnapshot || request.EnableGpuOcclusionCulling != _state.LastCapturedGpuOcclusion;
        bool cameraOrViewportChanged = isNewSnapshot
            || request.ViewRightHanded != _state.LastCapturedView
            || request.ProjectionOpenGl != _state.LastCapturedProj
            || request.PixelWidth != _state.LastCapturedWidth
            || request.PixelHeight != _state.LastCapturedHeight;
        bool overrideVersionChanged = isNewSnapshot || request.OverrideVersion != _state.LastCapturedOverrideVersion;
        bool isImmediateInput = isNewSnapshot
            || _state.NeedsFrameRefresh
            || !_state.HasRenderedUnifiedFrame
            || cameraOrViewportChanged
            || gpuOcclusionChanged
            || overrideVersionChanged
            || (dirtyChanged && !occluderDirtyFromWave);

        if (cameraOrViewportChanged || (dirtyChanged && !occluderDirtyFromWave && _host.IsWalkModeActive))
        {
            worker.NotifyInteractiveMotion();
        }

        _state.LastCapturedDirtyVersion = dirtyVersion;
        _state.LastCapturedOverrideVersion = request.OverrideVersion;
        _state.LastCapturedView = request.ViewRightHanded;
        _state.LastCapturedProj = request.ProjectionOpenGl;
        _state.LastCapturedWidth = request.PixelWidth;
        _state.LastCapturedHeight = request.PixelHeight;
        _state.LastCapturedGpuOcclusion = request.EnableGpuOcclusionCulling;

        if (overrideVersionChanged && !_state.HasMoreToPrepare && HasUnpreparedVisibleItem(request))
        {
            _state.HasMoreToPrepare = true;
        }

        return isImmediateInput;
    }

    private void TriggerNextPrepWaveIfNeeded(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        bool showInactiveObjects,
        int generation,
        CancellationToken prepToken)
    {
        bool shouldStartPrepWave = !_state.Preparing
            && (_state.HasMoreToPrepare
                || _state.UrgentFullMeshUpgrades.Count > 0
                || _state.PrepUses2DRenderer != request.Uses2DRenderer
                || (showInactiveObjects && _state.PrepShowInactive != true));
        if (shouldStartPrepWave)
        {
            TryStartNextPrepWave(worker, session, request, showInactiveObjects, generation, prepToken);
        }
    }

    private void DispatchRenderFrame(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode activeDisplayMode,
        bool isImmediateUserOrCameraInput,
        bool needsAnimatedRefresh,
        int generation,
        CancellationToken prepToken)
    {
        bool isStreamingActive = _state.Preparing || _state.HasMoreToPrepare || _state.UrgentFullMeshUpgrades.Count > 0;
        if (!Scene3DShaderWavePlanner.ShouldScheduleRender(
                isStreamingActive,
                isImmediateUserOrCameraInput,
                _state.HasRenderedUnifiedFrame,
                worker.IsRenderBusy,
                ElapsedMillisecondsSince(_state.LastStreamingRenderTimestamp)))
        {
            return;
        }

        var drawState = GetOrBuildDrawStateSnapshot();
        bool canRenderUnified = drawState.HasAnyRenderablePair || _state.HasSkybox || _state.HasRenderedUnifiedFrame;
        if (!canRenderUnified)
        {
            Volatile.Write(ref _state.LastRenderedSignature, 0);
            _state.AssetsChanged = false;
            _state.NeedsFrameRefresh = false;
            _state.HasAnimatedVisibleDraws = false;
            UpdateStatus(0, force: false);
            return;
        }

        bool forceRender = _state.AssetsChanged || _state.NeedsFrameRefresh || needsAnimatedRefresh;
        if (_state.NeedsFrameRefresh)
        {
            Volatile.Write(ref _state.LastRenderedSignature, 0);
        }
        _state.AssetsChanged = false;
        _state.NeedsFrameRefresh = false;
        long nowTs = Stopwatch.GetTimestamp();
        _state.LastStreamingRenderTimestamp = nowTs;
        if (needsAnimatedRefresh)
        {
            _state.LastAnimatedRenderTimestamp = nowTs;
        }

        bool enableShadows = _host.EnableShadows;
        bool enableSkybox = _host.EnableSkybox;
        bool enableFog = _host.EnableSceneFog;
        bool allowSharedPresent = ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop
            || worker.OpenGlViewport != null;
        bool requireVulkanPresent = _state.WorkerUsesVulkanZeroCopy;

        long renderSequence = ++_state.RenderSequence;
        _state.ResizeDebouncer.MarkRenderScheduled(
            request.PixelWidth,
            request.PixelHeight,
            nowTs * (1000.0 / Stopwatch.Frequency));
        float time = (float)_state.Clock.Elapsed.TotalSeconds;
        var renderedViewProj = request.ViewRightHanded * request.ProjectionOpenGl;

        Task<Scene3DShaderRenderOutcome> renderTask = requireVulkanPresent
            ? worker.ScheduleVulkanSceneRenderAsync(
                request.PixelWidth,
                request.PixelHeight,
                (renderer, renderToken) => BuildAndRenderFrame(
                    renderer, request, drawState, activeDisplayMode,
                    enableShadows, enableSkybox, enableFog, allowSharedPresent,
                    forceRender, time, renderToken, requireVulkanPresent),
                prepToken)
            : worker.ScheduleRender(
                (renderer, renderToken) => BuildAndRenderFrame(
                    renderer, request, drawState, activeDisplayMode,
                    enableShadows, enableSkybox, enableFog, allowSharedPresent,
                    forceRender, time, renderToken, requireVulkanPresent),
                prepToken);

        var renderExecutionToken = CaptureExecutionToken();
        renderTask.ContinueWith(
            task =>
            {
                if (task.IsCanceled) return;
                _host.PostToUi(
                    () => HandleRenderTaskCompletion(task, worker, generation, renderSequence, renderedViewProj, renderExecutionToken),
                    Scene3DUiDispatchPriority.Render);
            },
            TaskScheduler.Default);
    }

    private void HandleRenderTaskCompletion(
        Task<Scene3DShaderRenderOutcome> task,
        Scene3DShaderViewWorker worker,
        int generation,
        long renderSequence,
        Matrix4x4 renderedViewProj,
        ExecutionContextToken executionToken)
    {
        if (_state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || _host.IsClosingOrClosed
            || !_host.IsShaderViewEnabled
            || !IsExecutionTokenCurrent(executionToken))
        {
            if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            ApplyRenderedFrameOutcome(task.Result, worker, generation, renderSequence, renderedViewProj);
        }
        else if (task.Exception != null)
        {
            HandleRenderTaskFailure(task.Exception.GetBaseException(), generation);
        }
    }

    private void ApplyRenderedFrameOutcome(
        Scene3DShaderRenderOutcome outcome,
        Scene3DShaderViewWorker worker,
        int generation,
        long renderSequence,
        Matrix4x4 renderedViewProj)
    {
        _state.HasAnimatedVisibleDraws = outcome.HasAnimatedDraw;
        if (outcome.HasAnimatedDraw && !outcome.Skipped)
        {
            _state.LastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
        }

        if (outcome.Skipped)
        {
            RetriggerIfDirtyAndIdle(worker);
            return;
        }

        if (renderSequence < _state.LastAppliedRenderSequence)
        {
            ReleaseUnpresentedFrame(worker, outcome.Frame);
            return;
        }

        bool hasNativeVulkanFrame = outcome.Frame?.VulkanPresentPacket is { IsZeroCopy: true };
        bool hasNativeD3D11Frame = outcome.Frame is { SharedPresentHandle: not 0 };
        bool hasOpenGlFrame = _host.IsViewportAvailable
            && ReferenceEquals(worker.OpenGlViewport, _host.SharedOpenGlViewport)
            && (outcome.Frame?.VulkanPresentPacket is not { } packet || _host.IsRequestedVulkanSize(packet));
        if (!_host.IsCompositeAllowed(_host.GetActiveDisplayMode())
            || _host.IsMeshDebugModeActive
            || (!hasNativeVulkanFrame && !hasNativeD3D11Frame && !hasOpenGlFrame))
        {
            ReleaseUnpresentedFrame(worker, outcome.Frame);
            _state.NeedsFrameRefresh = true;
            return;
        }

        _state.LastAppliedRenderSequence = renderSequence;
        _state.ConsecutiveSharedBusyCount = 0;
        if (outcome.Frame != null)
        {
            _state.HasRenderedUnifiedFrame = true;
        }
        _state.LastRealDrawCount = outcome.RealDrawCount;
        _state.LastFallbackDrawCount = outcome.FallbackDrawCount;

        PresentRenderedFrame(outcome.Frame, worker, generation, renderedViewProj, hasNativeD3D11Frame, hasNativeVulkanFrame);
        UpdateStatus(outcome.Frame?.RenderedItemIndices.Count ?? 0, force: false);
        RetriggerIfDirtyAndIdle(worker);
    }

    private void PresentRenderedFrame(
        Scene3DShaderFrame? frame,
        Scene3DShaderViewWorker worker,
        int generation,
        Matrix4x4 renderedViewProj,
        bool hasNativeD3D11Frame,
        bool hasNativeVulkanFrame)
    {
        var preferred = ShaderPreviewRendererFactory.Default.PreferredBackend;
        if (hasNativeD3D11Frame && preferred == ShaderPreviewBackendKind.Direct3D11)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestD3D11PresentSeq;
            _ = _host.PresentD3D11FrameAsync(frame!, worker.DeviceAdapterLuid, generation, presentSeq)
                .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        else if (hasNativeVulkanFrame && preferred == ShaderPreviewBackendKind.Vulkan && frame?.VulkanPresentPacket is { } vulkanPacket)
        {
            PrepareNativeHostVisibility(generation);
            long presentSeq = ++_state.LatestVulkanPresentSeq;
            _ = _host.PresentVulkanFrameAsync(vulkanPacket, worker, generation, presentSeq)
                .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        else
        {
            _host.NativeScenePresentationActive = false;
            _host.SetShaderFrame(frame, renderedViewProj);
            if (_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = false;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: false);
        }
    }

    private void PrepareNativeHostVisibility(int generation)
    {
        _host.NativeScenePresentationActive = true;
        _host.SetShaderFrame(null);
        if (_state.PresentedGeneration == generation)
        {
            if (!_host.IsGpuPreviewHostVisible)
            {
                _host.IsGpuPreviewHostVisible = true;
            }
            _host.SyncOverlayHostVisibility(allowOverlay: true);
        }
    }

    private void RetriggerIfDirtyAndIdle(Scene3DShaderViewWorker worker)
    {
        if (ReferenceEquals(worker, _state.Worker)
            && !worker.IsRenderBusy
            && (_state.NeedsFrameRefresh
                || (_host.IsViewportAvailable && _host.GetDirtyVersion() != _state.LastCapturedDirtyVersion)))
        {
            Tick();
        }
    }

    private void HandleRenderTaskFailure(Exception baseEx, int generation)
    {
        if (baseEx is OperationCanceledException)
        {
            return;
        }

        if (baseEx is OpenGlPreviewDevice.OpenGlPresentBusyException or VulkanPresentBusyException)
        {
            _state.NeedsFrameRefresh = true;
            _state.DeferredPresentRetry = true;
            return;
        }

        if (baseEx is D3D11SharedPresentBusyException)
        {
            _state.NeedsFrameRefresh = true;
            _state.DeferredPresentRetry = true;
            _state.ConsecutiveSharedBusyCount++;
            if (_state.ConsecutiveSharedBusyCount >= Scene3DShaderViewSessionState.MaxSilentSharedBusyFrames)
            {
                LogWarningOnce(
                    "render-shared-busy",
                    "keyed-mutex-stalled",
                    $"Scene shader view zero-copy shared present remained busy for {_state.ConsecutiveSharedBusyCount} consecutive frames.");
            }
            return;
        }

        if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(baseEx))
        {
            HandleFatalDeviceFailure(generation, baseEx.Message);
        }
        else
        {
            LogWarningOnce(
                "render-transient",
                baseEx.Message,
                $"Scene shader view frame skipped after transient error: {baseEx.Message}");
        }
    }

    private Scene3DShaderRenderOutcome BuildAndRenderFrame(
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
        CancellationToken renderToken,
        bool requireVulkanPresent = false)
    {
        renderToken.ThrowIfCancellationRequested();

        var items = request.Items;
        var draws = Interlocked.Exchange(ref _state.DrawsPool, null) ?? new List<Scene3DShaderDraw>(items.Count);
        draws.Clear();
        if (draws.Capacity < items.Count)
        {
            draws.Capacity = items.Count;
        }

        try
        {
            renderer.SetWalkAvatar(request.WalkAvatar);
            bool shadowsSupported = Scene3DEnvironmentCoordinator.AreShadowsSupportedForEnvironment(request.Snapshot.Environment);
            var (hasAnimatedDraw, realDrawCount, fallbackDrawCount) = PopulateFrameDraws(
                renderer, request, drawState, enableFog, shadowsSupported, draws);

            bool useSharedPresent = requireVulkanPresent || (allowSharedPresent && renderer.SupportsSharedPresent);
            var renderOptions = new Scene3DShaderRenderOptions(
                EnableShadows: enableShadows && shadowsSupported,
                EnableSkybox: enableSkybox,
                EnableFog: enableFog,
                UseSharedPresent: useSharedPresent,
                RequireCpuReadback: !useSharedPresent,
                UnifiedMode: true,
                ReuseReadbackBuffer: !useSharedPresent,
                EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling);

            int signature = ComputeRenderSignature(request, displayMode, draws, renderOptions);
            if (draws.Count == 0 && !renderer.HasSkyboxMaterial && !_state.HasRenderedUnifiedFrame)
            {
                Volatile.Write(ref _state.LastRenderedSignature, signature);
                return new Scene3DShaderRenderOutcome(false, null, false, signature, 0, 0);
            }

            if (!forceRender && signature == Volatile.Read(ref _state.LastRenderedSignature))
            {
                return new Scene3DShaderRenderOutcome(true, null, hasAnimatedDraw, signature, realDrawCount, fallbackDrawCount);
            }

            renderToken.ThrowIfCancellationRequested();
            var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
                request.ViewRightHanded,
                request.ProjectionOpenGl,
                request.EyeRightHanded);
            var frame = renderer.Render(
                draws, view, projection, eye,
                request.PixelWidth, request.PixelHeight, time, renderToken, renderOptions,
                sceneLighting: request.EffectiveLighting,
                cameraNear: request.NearPlane,
                cameraFar: request.FarPlane);
            Volatile.Write(ref _state.LastRenderedSignature, signature);
            return new Scene3DShaderRenderOutcome(false, frame, hasAnimatedDraw, signature, realDrawCount, fallbackDrawCount);
        }
        finally
        {
            draws.Clear();
            Interlocked.Exchange(ref _state.DrawsPool, draws);
        }
    }

    private (bool HasAnimatedDraw, int RealDrawCount, int FallbackDrawCount) PopulateFrameDraws(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        bool enableFog,
        bool shadowsSupported,
        List<Scene3DShaderDraw> draws)
    {
        bool hasAnimatedDraw = false;
        int realDrawCount = 0;
        int fallbackDrawCount = 0;
        var items = request.Items;
        var probes = drawState.ReflectionProbes;
        var environment = request.Snapshot.Environment;
        var denseCache = GetOrCreateItemDenseCache(request.Snapshot, drawState.DeclaredLightmaps, request.Uses2DRenderer, probes);
        var liveEdited = request.LiveEditedItemIndices;
        bool hasLiveEdited = liveEdited != null && liveEdited.Count > 0;
        bool hasProbes = probes.Length > 0;

        for (int i = 0; i < items.Count; i++)
        {
            var visible = items[i];
            var item = visible.Item;
            if (Scene3DEnvironmentCoordinator.ShouldSkipHeightFogItem(environment, item, enableFog, out var itemHeightFog))
            {
                continue;
            }
            if (!drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
            {
                continue;
            }

            bool isShadowOnly = item.IsShadowsOnly || visible.IsShadowOnlyCapture;
            if (!shadowsSupported && isShadowOnly)
            {
                continue;
            }

            if (!TryResolveDrawMaterial(
                item, isShadowOnly, hasLiveEdited, liveEdited, drawState, denseCache, request.Uses2DRenderer, meshKey,
                out int selectedMaterialKey, out bool isFallbackPbr, out byte matFlags))
            {
                continue;
            }

            int lightmapIdx = drawState.IsValidLightmap(item.LightmapIndex) ? item.LightmapIndex : -1;
            if (item.LightmapIndex >= 0
                && lightmapIdx < 0
                && Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(
                    isFallbackPbr, item.LightmapIndex, drawState.ValidLightmaps,
                    drawState.DeclaredLightmaps, drawState.FailedLightmaps, drawState.EnvironmentLoadCompleted))
            {
                continue;
            }

            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded);
            bool hasEffectiveBounds = (visible.EffectiveWorldMaxRH - visible.EffectiveWorldMinRH).LengthSquared() > 1e-10f;
            var minRh = hasEffectiveBounds ? visible.EffectiveWorldMinRH : item.WorldMin;
            var maxRh = hasEffectiveBounds ? visible.EffectiveWorldMaxRH : item.WorldMax;
            var centerRh = (minRh + maxRh) * 0.5f;
            var worldCenterUnity = new Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
            var worldBoundsExtentUnity = Vector3.Abs(maxRh - minRh) * 0.5f;

            var probeSel = ResolveDrawReflectionProbes(
                renderer, item, selectedMaterialKey, isFallbackPbr, hasProbes, hasEffectiveBounds, worldCenterUnity, probes, denseCache);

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
                ReflectionProbeIndex: probeSel.PrimaryIndex,
                WorldCenterUnity: worldCenterUnity,
                WorldBoundsExtentUnity: worldBoundsExtentUnity,
                ShadowPassOnly: visible.IsShadowOnlyCapture,
                RenderingLayerMask: item.RenderingLayerMask,
                HeightFog: itemHeightFog,
                SecondaryReflectionProbeIndex: probeSel.SecondaryIndex,
                ReflectionProbeBlendWeight: probeSel.BlendWeight,
                UseHdrpProbeVolumes: isFallbackPbr && environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition));

            if (!isShadowOnly)
            {
                if (isFallbackPbr)
                {
                    fallbackDrawCount++;
                }
                else
                {
                    realDrawCount++;
                    if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagAnimated) != 0)
                    {
                        hasAnimatedDraw = true;
                    }
                }
            }
        }

        return (hasAnimatedDraw, realDrawCount, fallbackDrawCount);
    }

    private bool TryResolveDrawMaterial(
        Scene3DRenderItem item,
        bool isShadowOnly,
        bool hasLiveEdited,
        IReadOnlySet<int>? liveEdited,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DShaderItemDenseCache denseCache,
        bool uses2DRenderer,
        int meshKey,
        out int selectedMaterialKey,
        out bool isFallbackPbr,
        out byte matFlags)
    {
        selectedMaterialKey = 0;
        isFallbackPbr = false;
        matFlags = 0;

        bool isLiveEdited = !isShadowOnly && hasLiveEdited && liveEdited!.Contains(item.Index);
        bool isSpriteFallback = !isShadowOnly && IsSpriteFallbackRenderItem(item);
        if (isLiveEdited || isSpriteFallback)
        {
            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            if (!drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
            {
                return false;
            }
            selectedMaterialKey = liveKey;
            isFallbackPbr = true;
            return true;
        }

        if (!TryGetCachedRealMaterialKey(item, drawState.DeclaredLightmaps, uses2DRenderer, denseCache.RealMaterialKeys, out int realMatKey))
        {
            return false;
        }

        matFlags = drawState.GetMaterialFlags(realMatKey);
        if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagReady) == 0)
        {
            return false;
        }

        var meshTier = drawState.IsFastUploadedMesh(meshKey)
            ? Scene3DShaderMeshTier.FastUploaded
            : Scene3DShaderMeshTier.FullReady;
        if (Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
                meshKey, item.MeshIndex, (matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagFullMesh) != 0, meshTier))
        {
            return false;
        }

        selectedMaterialKey = realMatKey;
        return true;
    }

    private bool TryGetCachedRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        int[] denseMatKeys,
        out int realMatKey)
    {
        if ((uint)item.Index < (uint)denseMatKeys.Length)
        {
            int cachedKey = denseMatKeys[item.Index];
            if (cachedKey > 0)
            {
                realMatKey = cachedKey;
                return true;
            }
            if (cachedKey < 0)
            {
                realMatKey = 0;
                return false;
            }

            bool resolved = TryGetRealMaterialKey(item, declaredLightmaps, uses2DRenderer, out realMatKey, out _, out _, out _);
            denseMatKeys[item.Index] = resolved ? realMatKey : -1;
            return resolved;
        }

        return TryGetRealMaterialKey(item, declaredLightmaps, uses2DRenderer, out realMatKey, out _, out _, out _);
    }

    private static Scene3DDualReflectionProbeSelection ResolveDrawReflectionProbes(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DRenderItem item,
        int selectedMaterialKey,
        bool isFallbackPbr,
        bool hasProbes,
        bool hasEffectiveBounds,
        Vector3 worldCenterUnity,
        Scene3DReflectionProbeBounds[] probes,
        Scene3DShaderItemDenseCache denseCache)
    {
        if (item.ReflectionProbeUsage == 0 || !hasProbes)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        bool useProbeRotation = !isFallbackPbr && renderer.UsesProbeRotation(selectedMaterialKey);
        if (!hasEffectiveBounds && (uint)item.Index < (uint)denseCache.StaticDualProbesNoRot.Length)
        {
            var probeArr = useProbeRotation ? denseCache.StaticDualProbesWithRot : denseCache.StaticDualProbesNoRot;
            var cachedProbe = probeArr[item.Index];
            if (cachedProbe.PrimaryIndex != Scene3DShaderItemDenseCache.UncachedProbe)
            {
                return cachedProbe;
            }

            var computed = Scene3DEnvironmentCoordinator.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
            probeArr[item.Index] = computed;
            return computed;
        }

        return Scene3DEnvironmentCoordinator.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
    }

    private void ResetWorkerForNewSnapshot(Scene3DShaderViewRequest request)
    {
        var snapshot = request.Snapshot;
        _state.Generation++;
        int generation = _state.Generation;
        _state.PresentedGeneration = 0;
        _state.LatestD3D11PresentSeq = 0;
        _state.LatestVulkanPresentSeq = 0;
        _host.InvalidatePendingSurfacePresents();

        var prepToken = _state.ReplacePrepCts(new CancellationTokenSource())!.Token;
        _host.SetShaderFrame(null);

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        Task<bool>? surfaceInitTask = null;
        if (preferredBackend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan
            && !_host.IsGpuSurfaceReadyForBackend(preferredBackend.Value)
            && _host.CanPreInitializeGpuSurface(preferredBackend.Value))
        {
            surfaceInitTask = _host.TryPrepareGpuSurfaceAsync(preferredBackend.Value);
        }

        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        long? desiredPreferredLuid = preferredBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(preferredBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool desiredEnableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop;
        var currentOpenGlViewport = _host.SharedOpenGlViewport;

        var oldWorker = _state.Worker;
        var oldSession = _state.AssetSession;
        _state.AssetSession = null;

        bool canRecycleWorker = surfaceInitTask == null
            && CanRecycleWorker(
                hasWorker: oldWorker != null,
                workerExited: oldWorker?.Completion.IsCompleted == true,
                deviceFailed: _state.DeviceFailed,
                workerBackendKind: _state.WorkerBackendKind,
                preferredBackend: preferredBackend,
                workerOpenGlViewportMatches: preferredBackend != ShaderPreviewBackendKind.OpenGL
                    ? oldWorker?.OpenGlViewport == null
                    : (currentOpenGlViewport is { IsActive: true } && ReferenceEquals(oldWorker?.OpenGlViewport, currentOpenGlViewport)),
                workerUsesVulkanZeroCopy: _state.WorkerUsesVulkanZeroCopy,
                workerCreatedWithSharedPresent: _state.WorkerCreatedWithSharedPresent,
                desiredEnableSharedPresent: desiredEnableSharedPresent,
                workerAdapterLuid: _state.WorkerAdapterLuid,
                desiredAdapterLuid: desiredPreferredLuid);

        var (teardownTask, recycleResetState, surfaceResetTask) = ScheduleTransitionTeardownOrRecycle(
            oldWorker, oldSession, canRecycleWorker);

        bool preserveStreamCache = ReferenceEquals(_state.StreamUsageMap?.Snapshot, snapshot);
        _state.ClearSceneState(clearStreamCaches: !preserveStreamCache);
        _state.EnsureStreamCacheBoundToSnapshot(snapshot);

        if (teardownTask.IsCompleted
            && surfaceInitTask == null
            && (surfaceResetTask == null || surfaceResetTask.IsCompleted)
            && recycleResetState == null)
        {
            _state.PendingTransitionSnapshot = null;
            _state.PendingTransitionGeneration = 0;
            CompleteWorkerInitializationForSnapshot(request, generation, prepToken);
            return;
        }

        _state.PendingTransitionSnapshot = snapshot;
        _state.PendingTransitionGeneration = generation;
        _host.SetShaderViewStatusText("Switching scene...");

        var transitionExecutionToken = CaptureExecutionToken();
        _ = CompleteSceneTransitionAsync(teardownTask, surfaceInitTask, surfaceResetTask, snapshot, request, generation, prepToken, transitionExecutionToken, recycleResetState)
            .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private (Task TeardownTask, Scene3DShaderRecycleResetState? RecycleState, Task? SurfaceResetTask)
        ScheduleTransitionTeardownOrRecycle(
            Scene3DShaderViewWorker? oldWorker,
            Scene3DShaderAssetSession? oldSession,
            bool canRecycleWorker)
    {
        if (canRecycleWorker && oldWorker != null)
        {
            var recycleState = new Scene3DShaderRecycleResetState(oldWorker);
            var task = _state.TransitionGate.EnqueueTeardown(
                clearPending: oldWorker.ClearPendingWork,
                disposeResources: null,
                awaitCompletion: async () =>
                {
                    try
                    {
                        await oldWorker.ResetSceneAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        recycleState.Canceled = true;
                    }
                    catch (Exception ex)
                    {
                        recycleState.Fault = ex;
                    }

                    try { oldSession?.Dispose(); } catch { }
                },
                requestLohCompaction: false);
            return (task, recycleState, null);
        }

        _host.ClearVulkanZeroCopyCallbacks();
        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;

        Task? surfaceResetTask = oldWorker != null ? _host.ResetGpuSurfaceImportsAsync() : null;
        if (oldWorker == null && oldSession == null)
        {
            return (_state.TransitionGate.CurrentTeardownTask, null, surfaceResetTask);
        }

        var teardownTask = _state.TransitionGate.EnqueueTeardown(
            clearPending: oldWorker != null ? oldWorker.ClearPendingWork : null,
            disposeResources: () =>
            {
                try { oldWorker?.Dispose(); } catch { }
            },
            awaitCompletion: async () =>
            {
                if (oldWorker != null)
                {
                    try { await oldWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                }
                try { oldSession?.Dispose(); } catch { }
            },
            requestLohCompaction: false);
        return (teardownTask, null, surfaceResetTask);
    }

    private async Task CompleteSceneTransitionAsync(
        Task teardownTask,
        Task<bool>? surfaceInitTask,
        Task? surfaceResetTask,
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken,
        Scene3DShaderRecycleResetState? recycleResetState = null)
    {
        if (!teardownTask.IsCompleted)
        {
            try { await teardownTask.ConfigureAwait(true); } catch { }
        }
        if (surfaceResetTask != null && !surfaceResetTask.IsCompleted)
        {
            try { await surfaceResetTask.ConfigureAwait(true); } catch { }
        }
        if (surfaceInitTask != null)
        {
            try { await surfaceInitTask.ConfigureAwait(true); } catch { }
        }

        if (_state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || prepToken.IsCancellationRequested
            || _host.IsClosingOrClosed
            || !_host.IsSceneModeActive
            || !_host.IsShaderViewEnabled
            || !IsExecutionTokenCurrent(executionToken))
        {
            return;
        }

        _state.PendingTransitionSnapshot = null;
        _state.PendingTransitionGeneration = 0;
        if (!ReferenceEquals(_host.CurrentSnapshot, snapshot))
        {
            return;
        }

        var (shouldAbort, recycledWorker) = await EvaluateRecycledWorkerStateAsync(recycleResetState, generation).ConfigureAwait(true);
        if (shouldAbort
            || _state.IsSuspendedForHiddenTab
            || generation != _state.Generation
            || prepToken.IsCancellationRequested
            || _host.IsClosingOrClosed
            || !IsExecutionTokenCurrent(executionToken)
            || !ReferenceEquals(_host.CurrentSnapshot, snapshot))
        {
            return;
        }

        var freshRequest = _host.CaptureViewRequest();
        CompleteWorkerInitializationForSnapshot(
            freshRequest != null && ReferenceEquals(freshRequest.Snapshot, snapshot) ? freshRequest : request,
            generation,
            prepToken,
            recycledWorker);
        Tick();
    }

    private async Task<(bool ShouldAbort, Scene3DShaderViewWorker? RecycledWorker)> EvaluateRecycledWorkerStateAsync(
        Scene3DShaderRecycleResetState? recycleResetState,
        int generation)
    {
        if (recycleResetState == null)
        {
            return (false, null);
        }

        if (recycleResetState.Fault != null)
        {
            if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(recycleResetState.Fault))
            {
                HandleFatalDeviceFailure(generation, recycleResetState.Fault.Message);
                return (true, null);
            }

            LogWarningOnce(
                "scene-recycle-reset",
                recycleResetState.Fault.Message,
                $"Scene shader view worker recycle reset failed, recreating worker: {recycleResetState.Fault.Message}");
            await RetireWorkerAfterRecycleFailureAsync(recycleResetState.Worker).ConfigureAwait(true);
            return (false, null);
        }

        if (!recycleResetState.Canceled
            && ReferenceEquals(_state.Worker, recycleResetState.Worker)
            && !recycleResetState.Worker.Completion.IsCompleted)
        {
            return (false, recycleResetState.Worker);
        }

        await RetireWorkerAfterRecycleFailureAsync(recycleResetState.Worker).ConfigureAwait(true);
        return (false, null);
    }

    private async Task RetireWorkerAfterRecycleFailureAsync(Scene3DShaderViewWorker worker)
    {
        if (!ReferenceEquals(_state.Worker, worker))
        {
            return;
        }

        _state.Worker = null;
        _state.WorkerCreatedWithSharedPresent = false;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerBackendKind = null;
        _state.WorkerAdapterLuid = null;
        await _host.ResetGpuSurfaceImportsAsync().ConfigureAwait(true);
        if (!worker.Completion.IsCompleted)
        {
            _ = _state.TransitionGate.EnqueueTeardown(
                clearPending: worker.ClearPendingWork,
                disposeResources: () => { try { worker.Dispose(); } catch { } },
                awaitCompletion: async () =>
                {
                    try { await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                },
                requestLohCompaction: false);
        }
    }

    private void CompleteWorkerInitializationForSnapshot(
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        Scene3DShaderViewWorker? recycledWorker = null)
    {
        if (generation != _state.Generation || prepToken.IsCancellationRequested || _host.IsClosingOrClosed)
        {
            return;
        }

        var snapshot = request.Snapshot;
        if (!EnsureWorkerInstance(recycledWorker))
        {
            return;
        }

        _state.AssetSession = new Scene3DShaderAssetSession(
            _host.AssetsManager,
            _host.ResolveDiskPath,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            isProjectScanComplete: _host.IsProjectScanComplete);
        _state.Snapshot = snapshot;
        var initialView = request.Items;
        _state.PreparationOrder = new(() => Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, initialView));

        var allReferencedLightmaps = Scene3DEnvironmentCoordinator.CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        _state.Lightmaps = snapshot.Lightmaps
            .Where(lm => lm != null && lm.Index >= 0 && lm.ColorLightmap.IsValid && allReferencedLightmaps.Contains(lm.Index))
            .ToFrozenDictionary(lm => lm.Index);

        var initialFastBatch = _state.SnapshotPendingFastMeshes(snapshot);
        if (initialFastBatch.Count > 0)
        {
            DispatchFastFallbackMeshUploads(_state.Worker!, initialFastBatch, generation, prepToken);
        }

        _environmentLoadToken = CaptureExecutionToken();
        _state.EnvironmentLoading = true;
        _environment.StartEnvironmentLoadAsync(_state.Worker!, _state.AssetSession, request, generation, prepToken);
    }

    private bool EnsureWorkerInstance(Scene3DShaderViewWorker? recycledWorker)
    {
        if (recycledWorker != null
            && ReferenceEquals(_state.Worker, recycledWorker)
            && !recycledWorker.Completion.IsCompleted)
        {
            return true;
        }

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        long? preferredLuid = preferredBackend.HasValue
            ? (_host.GetGpuSurfaceAdapterLuid(preferredBackend.Value) ?? (useVulkan ? null : _host.PreferredD3D11AdapterLuid))
            : (useVulkan ? null : _host.PreferredD3D11AdapterLuid);
        bool enableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            || _host.SupportsZeroCopyD3D11Interop;

        if (useVulkan)
        {
            _state.Worker = Scene3DShaderViewWorker.CreateForVulkan(
                new VulkanContextOptions(PreferredAdapterLuid: preferredLuid),
                enableZeroCopyPresent: true);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.Vulkan;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerAdapterLuid = preferredLuid;
            _state.WorkerUsesVulkanZeroCopy = true;
            return true;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            if (_host.SharedOpenGlViewport is not { IsActive: true } viewport)
            {
                return false;
            }

            _state.Worker = new Scene3DShaderViewWorker(viewport);
            _state.WorkerBackendKind = ShaderPreviewBackendKind.OpenGL;
            _state.WorkerCreatedWithSharedPresent = false;
            _state.WorkerUsesVulkanZeroCopy = false;
            _state.WorkerAdapterLuid = null;
            return true;
        }

        _state.WorkerBackendKind = preferredBackend;
        _state.WorkerCreatedWithSharedPresent = enableSharedPresent;
        _state.WorkerUsesVulkanZeroCopy = false;
        _state.WorkerAdapterLuid = preferredLuid;
        _state.Worker = new Scene3DShaderViewWorker(() => CreateSceneRenderer(preferredLuid, enableSharedPresent));
        return true;
    }

    private static D3D11ShaderPreviewRenderer.SceneRenderer CreateSceneRenderer(
        long? preferredAdapterLuid,
        bool enableSharedPresent)
    {
        try
        {
            return new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true);
        }
        catch (Exception ex)
        {
            throw new Scene3DShaderDeviceInitializationException(ex.Message, ex);
        }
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

        int snapshotHash = RuntimeHelpers.GetHashCode(snapshot);
        var executionToken = CaptureExecutionToken();
        _ = Task.Run(async () =>
        {
            var prepared = PrepareFallbackTextureUploads(batch, usageMap, snapshotHash, prepToken);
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
                        if (item.SrgbTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.SrgbTex, srgb: true);
                        if (item.LinearTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.LinearTex, srgb: false);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                _host.PostToUi(() =>
                {
                    if (!_state.IsSuspendedForHiddenTab && IsExecutionTokenCurrent(executionToken))
                    {
                        HandleFatalDeviceFailure(generation, ex.Message);
                    }
                }, Scene3DUiDispatchPriority.Normal);
                return;
            }
            catch (Exception ex)
            {
                LogWarningOnce("fallback-tex-upload", ex.Message, $"Fallback PBR texture upload skipped: {ex.Message}");
                return;
            }

            var uploadedMeta = BuildUploadedFallbackTextureMetadata(prepared);
            _host.PostToUi(() =>
            {
                if (_state.IsSuspendedForHiddenTab
                    || generation != _state.Generation
                    || _host.IsClosingOrClosed
                    || !IsExecutionTokenCurrent(executionToken))
                {
                    return;
                }
                for (int i = 0; i < uploadedMeta.Length; i++)
                {
                    _state.FallbackTextureMeta[uploadedMeta[i].TextureIndex] = uploadedMeta[i].Meta;
                }
                _state.AssetsChanged = true;
                Tick();
            }, Scene3DUiDispatchPriority.Normal);
        }, prepToken);
    }

    private List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)>
        PrepareFallbackTextureUploads(
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
            Scene3DStreamTextureUsageMap usageMap,
            int snapshotHash,
            CancellationToken prepToken)
    {
        var prepared = new List<(int, int, int, bool, bool, ShaderPreviewTexture?, ShaderPreviewTexture?)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            if (prepToken.IsCancellationRequested)
            {
                prepared.Clear();
                return prepared;
            }

            var entry = batch[i];
            bool isBaseMap = usageMap.BaseMapIndices.Contains(entry.TextureIndex);
            bool needSrgb = usageMap.SrgbIndices.Contains(entry.TextureIndex);
            bool needLinear = usageMap.LinearIndices.Contains(entry.TextureIndex);
            if (!needSrgb && !needLinear) needSrgb = true;

            bool hasTransparent = (entry.PreserveAlpha || isBaseMap)
                && Scene3DEnvironmentCoordinator.HasTransparentPixels(entry.Rgba);

            string baseKey = $"scene-fb-tex:{snapshotHash}:{entry.TextureIndex}";
            byte[] bottomUp = Scene3DEnvironmentCoordinator.FlipRgbaRowsVertically(entry.Rgba, entry.Width, entry.Height);
            var srgbTex = needSrgb
                ? Scene3DEnvironmentCoordinator.CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: true, $"{baseKey}:srgb")
                : null;
            var linTex = needLinear
                ? Scene3DEnvironmentCoordinator.CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: false, $"{baseKey}:lin")
                : null;
            prepared.Add((entry.TextureIndex, entry.Width, entry.Height, hasTransparent, entry.PreserveAlpha, srgbTex, linTex));
        }

        return prepared;
    }

    private (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[] BuildUploadedFallbackTextureMetadata(
        List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)> prepared)
    {
        var uploadedMeta = new (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[prepared.Count];
        for (int i = 0; i < prepared.Count; i++)
        {
            var item = prepared[i];
            int version = Interlocked.Increment(ref _state.FallbackTextureSeq);
            uploadedMeta[i] = (
                item.TextureIndex,
                new Scene3DFallbackTextureMetadata(
                    item.Width, item.Height, item.HasTransparentPixels, item.PreserveAlpha,
                    item.SrgbTex != null, item.LinearTex != null, version));
        }
        return uploadedMeta;
    }

    private void DispatchFastFallbackMeshUploads(
        Scene3DShaderViewWorker worker,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
        int generation,
        CancellationToken prepToken)
    {
        if (_state.Snapshot is not { } activeSnap) return;
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>? eligible = null;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if ((!_state.MeshTiers.TryGetValue(item.MeshIndex, out var tier) || tier == Scene3DShaderMeshTier.None)
                && _state.DispatchedFastMeshIndices.Add(item.MeshIndex))
            {
                eligible ??= new List<(int, Scene3DMeshGeometryPayload)>(batch.Count);
                eligible.Add(item);
            }
        }

        if (eligible == null || eligible.Count == 0)
        {
            _state.RemovePendingFastMeshes(activeSnap, batch);
            return;
        }

        _ = Task.Run(async () =>
        {
            List<int>? uploadedIndices = null;
            try
            {
                prepToken.ThrowIfCancellationRequested();
                var builtBatch = await BuildFastMeshBatchAsync(eligible, prepToken).ConfigureAwait(false);
                if (builtBatch.Count == 0) return;

                uploadedIndices = await worker.EnqueueUploadAsync(renderer =>
                {
                    var applied = new List<int>(builtBatch.Count);
                    for (int i = 0; i < builtBatch.Count; i++)
                    {
                        var (meshIndex, built) = builtBatch[i];
                        if (!renderer.HasMesh(meshIndex))
                        {
                            UploadPreparedMesh(renderer, meshIndex, built);
                            applied.Add(meshIndex);
                        }
                    }
                    return applied;
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                _state.RemovePendingFastMeshes(activeSnap, eligible);
                var capturedUploaded = uploadedIndices;
                _host.PostToUi(
                    () => CompleteFastFallbackMeshUploadOnUi(activeSnap, eligible, capturedUploaded, generation),
                    Scene3DUiDispatchPriority.Render);
            }
        });
    }

    private async Task<List<(int MeshIndex, PreparedScene3DShaderMesh Built)>> BuildFastMeshBatchAsync(
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> eligible,
        CancellationToken prepToken)
    {
        var builtBatch = new List<(int MeshIndex, PreparedScene3DShaderMesh Built)>(eligible.Count);
        await _state.FastMeshConvertGate.WaitAsync(prepToken).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < eligible.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    builtBatch.Clear();
                    return builtBatch;
                }

                var (meshIndex, payload) = eligible[i];
                try
                {
                    builtBatch.Add((meshIndex, BuildPrepackedFromPayload(payload)));
                }
                catch (OperationCanceledException)
                {
                    builtBatch.Clear();
                    return builtBatch;
                }
                catch
                {
                }
            }
        }
        finally
        {
            _state.FastMeshConvertGate.Release();
        }
        return builtBatch;
    }

    private void CompleteFastFallbackMeshUploadOnUi(
        Scene3DPreviewSnapshot activeSnap,
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> eligible,
        List<int>? capturedUploaded,
        int generation)
    {
        if (generation != _state.Generation || _host.IsClosingOrClosed)
        {
            return;
        }

        for (int i = 0; i < eligible.Count; i++)
        {
            _state.DispatchedFastMeshIndices.Remove(eligible[i].MeshIndex);
        }

        if (capturedUploaded == null || capturedUploaded.Count == 0)
        {
            return;
        }

        bool anyAdded = false;
        bool showInactive = _host.ShowInactiveObjects;
        var matMeshIndex = _state.MaterialMeshIndex;
        for (int i = 0; i < capturedUploaded.Count; i++)
        {
            int idx = capturedUploaded[i];
            _state.FastUploadedMeshIndices[idx] = 0;
            if (!_state.MeshTiers.TryGetValue(idx, out var tier) || tier == Scene3DShaderMeshTier.None)
            {
                var assignedTier = activeSnap.UniqueMeshes[idx].TerrainPatch.HasValue
                    ? Scene3DShaderMeshTier.FullReady : Scene3DShaderMeshTier.FastUploaded;
                _state.MeshTiers[idx] = assignedTier;
                anyAdded = true;

                if (assignedTier == Scene3DShaderMeshTier.FastUploaded
                    && matMeshIndex != null
                    && (showInactive || matMeshIndex.ActiveMeshIndices.Contains(idx))
                    && matMeshIndex.MaterialsByMeshIndex.TryGetValue(idx, out var matKeys))
                {
                    for (int m = 0; m < matKeys.Length; m++)
                    {
                        if (_state.MaterialsRequiringFullMesh.Contains(matKeys[m]))
                        {
                            _state.UrgentFullMeshUpgrades.Add(idx);
                            _state.HasMoreToPrepare = true;
                            break;
                        }
                    }
                }
            }
        }

        if (anyAdded)
        {
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
            Tick();
        }
    }

    private void SyncLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var liveIndices = request.LiveEditedItemIndices;
        var items = request.Items;
        if (!HasAnyFallbackMaterialTarget(liveIndices, items))
        {
            ClearAllLiveOverrideFallbackMaterials(worker, prepToken);
            return;
        }

        var (updates, activeKeys, neededTextures) = CollectLiveOverrideMaterialUpdates(request, liveIndices, items);
        if (neededTextures.Count > 0)
        {
            var usage = _state.EnsureStreamCacheBoundToSnapshot(request.Snapshot);
            _ = Task.Run(() => _host.StreamTexturesForFallbackEdits(
                request.Snapshot,
                () => prepToken.IsCancellationRequested,
                neededTextures.Contains,
                batch => DispatchFallbackTextureGpuUploads(worker, request.Snapshot, usage, batch, generation, prepToken),
                prepToken), prepToken);
        }

        RemoveStaleLiveOverrideFallbackMaterials(worker, activeKeys, prepToken);
        if (updates is { Count: > 0 })
        {
            UploadLiveOverrideFallbackMaterialsAsync(worker, request, updates, generation, prepToken);
        }
    }

    private static bool HasAnyFallbackMaterialTarget(
        IReadOnlySet<int>? liveIndices,
        IReadOnlyList<Scene3DShaderViewItem> items)
    {
        if (liveIndices != null && liveIndices.Count > 0) return true;
        for (int i = 0; i < items.Count; i++)
        {
            if (IsSpriteFallbackRenderItem(items[i].Item)) return true;
        }
        return false;
    }

    private void ClearAllLiveOverrideFallbackMaterials(Scene3DShaderViewWorker worker, CancellationToken prepToken)
    {
        if (_state.DispatchedLiveOverrideVersions.Count == 0) return;

        var keysToRemove = _state.DispatchedLiveOverrideVersions.Keys.ToArray();
        _state.DispatchedLiveOverrideVersions.Clear();
        _state.ReadyLiveOverrideMaterials.Clear();
        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        _ = worker.EnqueueUploadAsync(renderer =>
        {
            for (int i = 0; i < keysToRemove.Length; i++)
            {
                renderer.RemoveFallbackMaterial(keysToRemove[i]);
            }
        }, prepToken);
    }

    private (List<(int LiveKey, Scene3DRenderItem Item, MaterialLivePreviewOverride? MaterialOverride)>? Updates, HashSet<int> ActiveKeys, HashSet<int> NeededTextures)
        CollectLiveOverrideMaterialUpdates(
            Scene3DShaderViewRequest request,
            IReadOnlySet<int>? liveIndices,
            IReadOnlyList<Scene3DShaderViewItem> items)
    {
        List<(int, Scene3DRenderItem, MaterialLivePreviewOverride?)>? updates = null;
        var activeKeys = new HashSet<int>(liveIndices?.Count ?? 16);
        var neededTextures = new HashSet<int>();

        void RequestTexture(int index)
        {
            if (index >= 0 && _state.EditTextureRequests.Add(index))
            {
                neededTextures.Add(index);
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            bool isLiveItem = liveIndices != null && liveIndices.Contains(item.Index);
            bool isSpriteItem = IsSpriteFallbackRenderItem(item);
            if (!isLiveItem && !isSpriteItem) continue;

            RequestTexture(item.TextureIndex);
            RequestTexture(item.NormalTextureIndex);
            RequestTexture(item.MaskTextureIndex);
            RequestTexture(item.EmissionTextureIndex);
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps) RequestTexture(map.TextureIndex);
            }

            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            activeKeys.Add(liveKey);
            var texSig = Scene3DEnvironmentCoordinator.ComputeFallbackMaterialTextureSignature(item, _state.FallbackTextureMeta);
            int combinedVersion = HashCode.Combine(isLiveItem ? request.OverrideVersion : 0, texSig);
            if (_state.DispatchedLiveOverrideVersions.TryGetValue(liveKey, out int prevVer) && prevVer == combinedVersion)
            {
                continue;
            }

            _state.DispatchedLiveOverrideVersions[liveKey] = combinedVersion;
            var matOverride = isLiveItem
                ? ResolveLiveMaterialOverrideForItem(item, request.LiveMaterialOverride, request.SessionMaterialOverrides)
                : null;
            updates ??= new List<(int, Scene3DRenderItem, MaterialLivePreviewOverride?)>(liveIndices?.Count ?? 16);
            updates.Add((liveKey, item, matOverride));
        }

        return (updates, activeKeys, neededTextures);
    }

    private void RemoveStaleLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        HashSet<int> activeKeys,
        CancellationToken prepToken)
    {
        List<int>? removals = null;
        foreach (int existingKey in _state.DispatchedLiveOverrideVersions.Keys.ToArray())
        {
            if (!activeKeys.Contains(existingKey))
            {
                _state.DispatchedLiveOverrideVersions.Remove(existingKey);
                _state.ReadyLiveOverrideMaterials.Remove(existingKey);
                removals ??= new List<int>();
                removals.Add(existingKey);
            }
        }

        if (removals == null || removals.Count == 0) return;

        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        var removedCopy = removals;
        _ = worker.EnqueueUploadAsync(renderer =>
        {
            for (int i = 0; i < removedCopy.Count; i++)
            {
                renderer.RemoveFallbackMaterial(removedCopy[i]);
            }
        }, prepToken);
    }

    private void UploadLiveOverrideFallbackMaterialsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        List<(int LiveKey, Scene3DRenderItem Item, MaterialLivePreviewOverride? MaterialOverride)> updatesCopy,
        int generation,
        CancellationToken prepToken)
    {
        var metaSnapshot = _state.FallbackTextureMeta;
        var sessionTexOverrides = request.SessionTextureOverrides;
        var executionToken = CaptureExecutionToken();
        _ = Task.Run(async () =>
        {
            var prepared = new List<(int Key, FallbackPbrMaterialData Data)>(updatesCopy.Count);
            for (int i = 0; i < updatesCopy.Count; i++)
            {
                if (prepToken.IsCancellationRequested) return;
                var (liveKey, item, matOverride) = updatesCopy[i];
                var data = Scene3DEnvironmentCoordinator.BuildFallbackPbrMaterialData(item, matOverride, metaSnapshot, sessionTexOverrides);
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

            _host.PostToUi(() =>
            {
                if (_state.IsSuspendedForHiddenTab
                    || generation != _state.Generation
                    || _host.IsClosingOrClosed
                    || !IsExecutionTokenCurrent(executionToken))
                {
                    return;
                }
                for (int i = 0; i < prepared.Count; i++)
                {
                    if (_state.DispatchedLiveOverrideVersions.ContainsKey(prepared[i].Key))
                    {
                        _state.ReadyLiveOverrideMaterials.Add(prepared[i].Key);
                    }
                }
                _state.DrawStateDirty = true;
                _state.AssetsChanged = true;
                Tick();
            }, Scene3DUiDispatchPriority.Render);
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

    private bool HasUnpreparedVisibleItem(Scene3DShaderViewRequest request)
    {
        var items = request.Items;
        int uniqueMeshCount = request.Snapshot.UniqueMeshes.Count;
        bool meshStreamingActive = _host.IsMeshStreamingActive;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            if (item == null || item.IsCollider) continue;

            bool hasKey = TryGetRealMaterialKey(item, _state.Lightmaps, request.Uses2DRenderer, out int matKey, out _, out _, out _);
            if (hasKey && !_state.MaterialStates.ContainsKey(matKey))
            {
                return true;
            }

            if ((uint)item.MeshIndex < (uint)uniqueMeshCount)
            {
                var tier = _state.MeshTiers.GetValueOrDefault(item.MeshIndex, Scene3DShaderMeshTier.None);
                bool needsFull = hasKey
                    && _state.MaterialStates.TryGetValue(matKey, out var st)
                    && st == Scene3DShaderAssetState.Ready
                    && _state.MaterialsRequiringFullMesh.Contains(matKey);
                if (Scene3DShaderWavePlanner.ShouldUpgradeMeshInPrepWave(tier, needsFull, meshStreamingActive))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void TryStartNextPrepWave(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        bool showInactiveObjects,
        int generation,
        CancellationToken prepToken)
    {
        if (_state.PrepUses2DRenderer != request.Uses2DRenderer)
        {
            _state.PrepUses2DRenderer = request.Uses2DRenderer;
            _state.MaterialMeshIndex = null;
            _state.NextPrepItem = 0;
        }
        if (_state.PrepShowInactive != showInactiveObjects)
        {
            bool enabledInactive = showInactiveObjects && _state.PrepShowInactive != true;
            _state.PrepShowInactive = showInactiveObjects;
            if (enabledInactive)
            {
                _state.NextPrepItem = 0;
                if (_state.DeferredInactiveLightmaps is { Count: > 0 } deferredLms)
                {
                    _environment.StartDeferredLightmapsAsync(worker, session, deferredLms, generation, prepToken);
                }
            }
        }
        _state.HasMoreToPrepare = false;
        if (_state.PreparationOrder == null || request.Snapshot.Items.Count == 0)
        {
            return;
        }

        var waveInput = CapturePrepWaveInput(request, showInactiveObjects);
        var executionToken = CaptureExecutionToken();
        _state.Preparing = true;
        UpdateStatus(_state.LastRenderedCount, force: false);
        _ = RunPrepWaveAsync(worker, session, waveInput, generation, prepToken, executionToken);
    }

    private PrepWaveInput CapturePrepWaveInput(Scene3DShaderViewRequest request, bool showInactiveObjects)
    {
        var knownMaterialKeys = new HashSet<int>(_state.MaterialStates.Keys);
        var readyMaterialKeys = new HashSet<int>();
        foreach (var kvp in _state.MaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterialKeys.Add(kvp.Key);
            }
        }

        int effectiveFogMode = request.Snapshot.Environment is { FogEnabled: true, FogMode: > 0 }
            ? request.Snapshot.Environment.FogMode
            : 0;

        return new PrepWaveInput(
            Snapshot: request.Snapshot,
            PreparationOrder: _state.PreparationOrder!,
            CurrentVisibleItems: request.Items.Count > 0 ? request.Items.ToArray() : Array.Empty<Scene3DShaderViewItem>(),
            ExistingMaterialMeshIndex: _state.MaterialMeshIndex,
            StartIndex: _state.NextPrepItem,
            ShowInactiveObjects: showInactiveObjects,
            KnownMaterialKeys: knownMaterialKeys,
            ReadyMaterialKeys: readyMaterialKeys,
            MaterialsRequiringFullMesh: new HashSet<int>(_state.MaterialsRequiringFullMesh),
            MeshTiersSnapshot: new Dictionary<int, Scene3DShaderMeshTier>(_state.MeshTiers),
            UrgentFullMeshUpgrades: new HashSet<int>(_state.UrgentFullMeshUpgrades),
            DeclaredLightmaps: _state.Lightmaps,
            Uses2DRenderer: request.Uses2DRenderer,
            EffectiveFogMode: effectiveFogMode,
            RetainCpuOccluders: _host.ShouldRetainCpuOccluderMeshes());
    }

    private sealed record PrepWaveInput(
        Scene3DPreviewSnapshot Snapshot,
        Lazy<IReadOnlyList<Scene3DRenderItem>> PreparationOrder,
        IReadOnlyList<Scene3DShaderViewItem> CurrentVisibleItems,
        Scene3DShaderMaterialMeshIndex? ExistingMaterialMeshIndex,
        int StartIndex,
        bool ShowInactiveObjects,
        HashSet<int> KnownMaterialKeys,
        HashSet<int> ReadyMaterialKeys,
        HashSet<int> MaterialsRequiringFullMesh,
        Dictionary<int, Scene3DShaderMeshTier> MeshTiersSnapshot,
        HashSet<int> UrgentFullMeshUpgrades,
        FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps,
        bool Uses2DRenderer,
        int EffectiveFogMode,
        bool RetainCpuOccluders);

    private sealed class PrepWaveAccumulator(Scene3DShaderMaterialMeshIndex? initialIndex, int startIndex)
    {
        public ConcurrentBag<Scene3DShaderMaterialPrepOutcome> MaterialOutcomes { get; } = new();
        public ConcurrentBag<(int MeshIndex, Scene3DShaderMeshTier Tier)> MeshOutcomes { get; } = new();
        public ConcurrentBag<(int MeshIndex, Scene3DOccluderMesh Occluder)> Occluders { get; } = new();
        public ConcurrentBag<int> UnavailableMeshes { get; } = new();
        public List<int>? ConsumedUrgentUpgrades { get; set; }
        public Scene3DShaderMaterialMeshIndex? BuiltMaterialMeshIndex { get; set; } = initialIndex;
        public int HasMoreAfterWave;
        public int NextIndex { get; set; } = startIndex;
        public string? FatalDeviceError;
    }

    private async Task RunPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        PrepWaveInput input,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken)
    {
        var acc = new PrepWaveAccumulator(input.ExistingMaterialMeshIndex, input.StartIndex);

        await Scene3DShaderWavePlanner.RunPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => Task.Run(
                () => ExecutePrepWaveWorkAsync(worker, session, input, acc, prepToken),
                prepToken),
            postCompletion: (wasCanceled, unhandledError) =>
            {
                if (unhandledError != null)
                {
                    if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(unhandledError))
                    {
                        Volatile.Write(ref acc.FatalDeviceError, unhandledError.Message);
                    }
                    else
                    {
                        LogWarningOnce(
                            "prep-wave",
                            unhandledError.Message,
                            $"Real shader wave preparation encountered an error: {unhandledError.Message}");
                    }
                }

                CommitPrepWaveResultsOnUi(input, acc, generation, prepToken, executionToken, wasCanceled);
            }).ConfigureAwait(false);
    }

    private async Task ExecutePrepWaveWorkAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        PrepWaveInput input,
        PrepWaveAccumulator acc,
        CancellationToken prepToken)
    {
        prepToken.ThrowIfCancellationRequested();

        var selection = SelectWaveForExecution(input, acc, prepToken);
        if (selection.WaveMaterials.Count == 0 && selection.WaveMeshes.Count == 0)
        {
            return;
        }

        int prepConcurrency = Scene3DShaderWavePlanner.ResolvePrepConcurrency(_host.IsAssetStreamingActive, Environment.ProcessorCount);
        var cache = (_sessionShaderCache ?? ShaderPreviewSceneCache.Shared).CreateScopedView(worker.TryGetUploadedTextureStub);
        var orderedMaterials = OrderWaveMaterialsByBundle(session, selection.WaveMaterials);
        var orderedMeshes = OrderWaveMeshesByBundle(session, selection.WaveMeshes);

        var (meshWorkByIndex, meshBatchRequests) = FilterWaveMeshRequests(orderedMeshes);
        bool hasMaterials = orderedMaterials.Length > 0;
        bool hasMeshes = meshBatchRequests.Count > 0;
        int matConcurrency = hasMaterials ? (hasMeshes ? Math.Max(1, prepConcurrency / 2) : prepConcurrency) : 0;
        int meshConcurrency = hasMeshes ? (hasMaterials ? Math.Max(1, prepConcurrency - matConcurrency) : prepConcurrency) : 0;

        using var uploadHub = new PrepWaveUploadHub(this, worker, input.Snapshot, input.RetainCpuOccluders, acc, prepToken);
        var stageTasks = new List<Task>(2);

        if (hasMaterials)
        {
            stageTasks.Add(Task.Run(
                () => RunMaterialPrepStage(session, input.Snapshot, orderedMaterials, cache, matConcurrency, uploadHub, acc, prepToken),
                prepToken));
        }

        if (hasMeshes)
        {
            stageTasks.Add(Task.Run(
                () => RunMeshPrepStage(session, input.Snapshot, meshWorkByIndex, meshBatchRequests, meshConcurrency, uploadHub, acc, prepToken),
                prepToken));
        }

        if (stageTasks.Count > 0)
        {
            await Task.WhenAll(stageTasks).ConfigureAwait(false);
        }

        await uploadHub.FlushAndAwaitAllAsync().ConfigureAwait(false);
        session.TrimToCapacity();
        TryReclaimStreamingWaveLohGarbage(ref _state.LastWaveLohTrimAllocatedBytes);
    }

    private Scene3DShaderWaveSelectionResult SelectWaveForExecution(
        PrepWaveInput input,
        PrepWaveAccumulator acc,
        CancellationToken prepToken)
    {
        var items = input.PreparationOrder.Value;
        acc.BuiltMaterialMeshIndex ??= Scene3DShaderWavePlanner.BuildMaterialMeshIndex(
            items,
            input.Snapshot.UniqueMeshes.Count,
            item =>
            {
                bool ok = TryGetRealMaterialKey(item, input.DeclaredLightmaps, input.Uses2DRenderer, out int key, out _, out _, out _);
                return (ok, key);
            },
            input.Snapshot);

        var selection = Scene3DShaderWavePlanner.SelectPrepWave(
            input.Snapshot,
            items,
            input.CurrentVisibleItems,
            input.StartIndex,
            includeInactive: input.ShowInactiveObjects,
            _host.IsMeshStreamingActive,
            input.KnownMaterialKeys,
            input.ReadyMaterialKeys,
            input.MaterialsRequiringFullMesh,
            input.MeshTiersSnapshot,
            input.UrgentFullMeshUpgrades,
            item =>
            {
                bool ok = TryGetRealMaterialKey(
                    item, input.DeclaredLightmaps, input.Uses2DRenderer,
                    out int key, out bool isLm, out bool hasDir, out bool hasMask);
                return (ok, key, isLm, hasDir, hasMask);
            },
            meshIndex => _state.TryGetPendingFastMesh(input.Snapshot, meshIndex, out var cachedFast) ? cachedFast : null,
            input.EffectiveFogMode,
            input.Uses2DRenderer,
            prepToken: prepToken,
            materialMeshIndex: acc.BuiltMaterialMeshIndex);

        acc.NextIndex = selection.NextIndex;
        acc.ConsumedUrgentUpgrades = selection.ConsumedUrgentMeshUpgrades;
        if (selection.HasMore)
        {
            Volatile.Write(ref acc.HasMoreAfterWave, 1);
        }

        return selection;
    }

    private static Scene3DShaderMaterialPrepWork[] OrderWaveMaterialsByBundle(
        Scene3DShaderAssetSession session,
        List<Scene3DShaderMaterialPrepWork> waveMaterials)
    {
        if (waveMaterials.Count == 0) return Array.Empty<Scene3DShaderMaterialPrepWork>();
        return Scene3DShaderWavePlanner.FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
            waveMaterials,
            work => $"{Scene3DShaderWavePlanner.ResolveMaterialWaveBundleKey(session, work.Item)}|{work.Item.ShaderName ?? string.Empty}"));
    }

    private static Scene3DShaderMeshPrepWork[] OrderWaveMeshesByBundle(
        Scene3DShaderAssetSession session,
        List<Scene3DShaderMeshPrepWork> waveMeshes)
    {
        if (waveMeshes.Count == 0) return Array.Empty<Scene3DShaderMeshPrepWork>();
        return Scene3DShaderWavePlanner.FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
            waveMeshes,
            work => Scene3DShaderWavePlanner.ResolveMeshWaveBundleKey(session, work.MeshSourceFileName)));
    }

    private (Dictionary<int, Scene3DShaderMeshPrepWork> WorkByIndex, List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> BatchRequests)
        FilterWaveMeshRequests(Scene3DShaderMeshPrepWork[] orderedMeshes)
    {
        var meshWorkByIndex = new Dictionary<int, Scene3DShaderMeshPrepWork>(orderedMeshes.Length);
        var meshBatchRequests = new List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)>(orderedMeshes.Length);
        for (int i = 0; i < orderedMeshes.Length; i++)
        {
            var work = orderedMeshes[i];
            if (!work.RequiresFullAttributes && _state.FastUploadedMeshIndices.ContainsKey(work.MeshIndex))
            {
                continue;
            }

            if (meshWorkByIndex.TryAdd(work.MeshIndex, work))
            {
                meshBatchRequests.Add((work.MeshIndex, work.FallbackPayload));
            }
        }
        return (meshWorkByIndex, meshBatchRequests);
    }

    private void RunMaterialPrepStage(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderMaterialPrepWork[] orderedMaterials,
        ShaderPreviewSceneCache cache,
        int matConcurrency,
        PrepWaveUploadHub uploadHub,
        PrepWaveAccumulator acc,
        CancellationToken prepToken)
    {
        var batchRequests = new Scene3DShaderMaterialBatchRequest[orderedMaterials.Length];
        for (int mIdx = 0; mIdx < orderedMaterials.Length; mIdx++)
        {
            var work = orderedMaterials[mIdx];
            batchRequests[mIdx] = new Scene3DShaderMaterialBatchRequest(mIdx, work.Item, work.PrepareOptions);
        }

        session.TryPrepareMaterialBatch(
            snapshot,
            batchRequests,
            cache,
            onMaterialCompleted: (reqIdx, prepared, error) =>
            {
                var work = orderedMaterials[reqIdx];
                if (error != null)
                {
                    if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(error))
                    {
                        Volatile.Write(ref acc.FatalDeviceError, error.Message);
                        acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                        return;
                    }

                    LogWarningOnce(
                        $"mat:{work.MaterialKey}",
                        error.Message,
                        $"Real shader unavailable for material '{work.Item.MaterialName}': {error.Message}");
                    var state = error is Scene3DMaterialTextureException
                        ? Scene3DShaderAssetState.InvalidTexture
                        : Scene3DShaderAssetState.Unsupported;
                    acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                    return;
                }

                if (prepared == null)
                {
                    acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                    return;
                }

                uploadHub.StagePreparedMaterial(work, prepared);
            },
            cancellationToken: prepToken,
            maxDegreeOfParallelism: matConcurrency,
            shouldStop: () => Volatile.Read(ref acc.FatalDeviceError) != null);
    }

    private void RunMeshPrepStage(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<int, Scene3DShaderMeshPrepWork> meshWorkByIndex,
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        int meshConcurrency,
        PrepWaveUploadHub uploadHub,
        PrepWaveAccumulator acc,
        CancellationToken prepToken)
    {
        using var terrainCacheScope = session.BeginTerrainDataCacheScope();
        var stagedMeshIndices = new ConcurrentDictionary<int, byte>();
        try
        {
            _ = session.PrepareSplitMeshesBatch(
                snapshot,
                meshBatchRequests,
                prepToken,
                maxDegreeOfParallelism: meshConcurrency,
                onMeshPrepared: (meshIndex, preparedMesh) =>
                {
                    if (Volatile.Read(ref acc.FatalDeviceError) != null) return;
                    if (stagedMeshIndices.TryAdd(meshIndex, 0) && meshWorkByIndex.TryGetValue(meshIndex, out var work))
                    {
                        uploadHub.StagePreparedMesh(work, preparedMesh);
                    }
                },
                onSharedGroupPrepared: sharedGroup =>
                {
                    if (Volatile.Read(ref acc.FatalDeviceError) != null)
                    {
                        sharedGroup.Dispose();
                        return;
                    }
                    for (int s = 0; s < sharedGroup.Slices.Length; s++)
                    {
                        stagedMeshIndices.TryAdd(sharedGroup.Slices[s].MeshKey, 0);
                    }
                    uploadHub.RegisterSharedMeshGroup(sharedGroup);
                },
                retainResultMap: false);

            if (Volatile.Read(ref acc.FatalDeviceError) == null)
            {
                MarkUnstagedMeshesUnavailable(meshBatchRequests, stagedMeshIndices, acc);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
        {
            Volatile.Write(ref acc.FatalDeviceError, ex.Message);
            MarkUnstagedMeshesUnavailable(meshBatchRequests, stagedMeshIndices, acc);
        }
        catch (Exception batchEx)
        {
            LogWarningOnce("mesh-batch-fallback", batchEx.Message,
                $"Split mesh batch prep fell back to per-mesh recovery: {batchEx.Message}");
            RecoverSplitMeshesIndividually(session, snapshot, meshWorkByIndex, meshBatchRequests, stagedMeshIndices, uploadHub, acc, prepToken);
        }
    }

    private static void MarkUnstagedMeshesUnavailable(
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        ConcurrentDictionary<int, byte> stagedMeshIndices,
        PrepWaveAccumulator acc)
    {
        for (int i = 0; i < meshBatchRequests.Count; i++)
        {
            int meshIndex = meshBatchRequests[i].MeshIndex;
            if (!stagedMeshIndices.ContainsKey(meshIndex))
            {
                acc.UnavailableMeshes.Add(meshIndex);
            }
        }
    }

    private void RecoverSplitMeshesIndividually(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<int, Scene3DShaderMeshPrepWork> meshWorkByIndex,
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        ConcurrentDictionary<int, byte> stagedMeshIndices,
        PrepWaveUploadHub uploadHub,
        PrepWaveAccumulator acc,
        CancellationToken prepToken)
    {
        for (int i = 0; i < meshBatchRequests.Count; i++)
        {
            prepToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref acc.FatalDeviceError) != null) return;

            var req = meshBatchRequests[i];
            if (stagedMeshIndices.ContainsKey(req.MeshIndex)) continue;

            var work = meshWorkByIndex[req.MeshIndex];
            try
            {
                var preparedMesh = session.TryPrepareSplitMesh(snapshot, req.MeshIndex, req.FallbackPayload, prepToken);
                if (preparedMesh == null)
                {
                    acc.UnavailableMeshes.Add(req.MeshIndex);
                    continue;
                }

                if (stagedMeshIndices.TryAdd(req.MeshIndex, 0))
                {
                    uploadHub.StagePreparedMesh(work, preparedMesh);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                Volatile.Write(ref acc.FatalDeviceError, ex.Message);
                acc.UnavailableMeshes.Add(req.MeshIndex);
                return;
            }
            catch (Exception ex)
            {
                LogWarningOnce($"mesh:{req.MeshIndex}", ex.Message,
                    $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                acc.UnavailableMeshes.Add(req.MeshIndex);
            }
        }
    }

    private sealed class PrepWaveUploadHub : IDisposable
    {
        private readonly SceneRenderingCoordinator _owner;
        private readonly Scene3DShaderViewWorker _worker;
        private readonly Scene3DPreviewSnapshot _snapshot;
        private readonly bool _retainCpuOccluders;
        private readonly PrepWaveAccumulator _acc;
        private readonly CancellationToken _prepToken;

        private readonly object _uploadTasksLock = new();
        private readonly List<Task> _uploadTasks = new();
        private readonly object _matBatchLock = new();
        private readonly List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> _pendingMaterialUploads = new(Scene3DShaderViewSessionState.MaterialUploadBatchSize);
        private readonly object _meshBatchLock = new();
        private readonly List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)> _pendingMeshUploads = new(Scene3DShaderViewSessionState.MeshUploadBatchSize);
        private readonly SemaphoreSlim _materialUploadBackpressure = new(
            Scene3DShaderViewSessionState.MaxInFlightMaterialBatches,
            Scene3DShaderViewSessionState.MaxInFlightMaterialBatches);

        public PrepWaveUploadHub(
            SceneRenderingCoordinator owner,
            Scene3DShaderViewWorker worker,
            Scene3DPreviewSnapshot snapshot,
            bool retainCpuOccluders,
            PrepWaveAccumulator acc,
            CancellationToken prepToken)
        {
            _owner = owner;
            _worker = worker;
            _snapshot = snapshot;
            _retainCpuOccluders = retainCpuOccluders;
            _acc = acc;
            _prepToken = prepToken;
        }

        public void StagePreparedMaterial(Scene3DShaderMaterialPrepWork work, PreparedScene3DShaderMaterial prepared)
        {
            List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? toFlush = null;
            lock (_matBatchLock)
            {
                _pendingMaterialUploads.Add((work, prepared));
                if (_pendingMaterialUploads.Count >= Scene3DShaderViewSessionState.MaterialUploadBatchSize)
                {
                    toFlush = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(_pendingMaterialUploads);
                    _pendingMaterialUploads.Clear();
                }
            }

            if (toFlush != null)
            {
                FlushMaterialBatchWithBackpressure(toFlush);
            }
        }

        public void StagePreparedMesh(Scene3DShaderMeshPrepWork work, PreparedScene3DShaderMesh preparedMesh)
        {
            List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? toFlush = null;
            lock (_meshBatchLock)
            {
                _pendingMeshUploads.Add((work, preparedMesh));
                if (_pendingMeshUploads.Count >= Scene3DShaderViewSessionState.MeshUploadBatchSize)
                {
                    toFlush = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(_pendingMeshUploads);
                    _pendingMeshUploads.Clear();
                }
            }

            if (toFlush != null)
            {
                RegisterUploadTask(EnqueueMeshBatchAsync(toFlush));
            }
        }

        public void RegisterSharedMeshGroup(PreparedSharedScene3DShaderMeshGroup sharedGroup)
        {
            RegisterUploadTask(EnqueueSharedMeshGroupAsync(sharedGroup));
        }

        public async Task FlushAndAwaitAllAsync()
        {
            if (Volatile.Read(ref _acc.FatalDeviceError) == null)
            {
                List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? finalMatBatch = null;
                lock (_matBatchLock)
                {
                    if (_pendingMaterialUploads.Count > 0)
                    {
                        finalMatBatch = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(_pendingMaterialUploads);
                        _pendingMaterialUploads.Clear();
                    }
                }
                if (finalMatBatch != null)
                {
                    FlushMaterialBatchWithBackpressure(finalMatBatch);
                }

                List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? finalMeshBatch = null;
                lock (_meshBatchLock)
                {
                    if (_pendingMeshUploads.Count > 0)
                    {
                        finalMeshBatch = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(_pendingMeshUploads);
                        _pendingMeshUploads.Clear();
                    }
                }
                if (finalMeshBatch != null)
                {
                    RegisterUploadTask(EnqueueMeshBatchAsync(finalMeshBatch));
                }
            }
            else
            {
                lock (_matBatchLock) { _pendingMaterialUploads.Clear(); }
                lock (_meshBatchLock) { _pendingMeshUploads.Clear(); }
            }

            Task[] uploadsToAwait;
            lock (_uploadTasksLock)
            {
                uploadsToAwait = _uploadTasks.Count > 0 ? _uploadTasks.ToArray() : Array.Empty<Task>();
            }
            if (uploadsToAwait.Length > 0)
            {
                await Task.WhenAll(uploadsToAwait).ConfigureAwait(false);
            }
        }

        private void RegisterUploadTask(Task uploadTask)
        {
            lock (_uploadTasksLock)
            {
                _uploadTasks.Add(uploadTask);
            }
        }

        private void FlushMaterialBatchWithBackpressure(
            List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
        {
            if (Volatile.Read(ref _acc.FatalDeviceError) != null)
            {
                batch.Clear();
                return;
            }

            try
            {
                _materialUploadBackpressure.Wait(_prepToken);
            }
            catch
            {
                batch.Clear();
                throw;
            }

            if (Volatile.Read(ref _acc.FatalDeviceError) != null)
            {
                batch.Clear();
                try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
                return;
            }

            RegisterUploadTask(EnqueueMaterialBatchAsync(batch));
        }

        private Task EnqueueMaterialBatchAsync(
            List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
        {
            int permitReleased = 0;
            void ReleasePermitOnce(bool clearBatch)
            {
                if (Interlocked.Exchange(ref permitReleased, 1) == 0)
                {
                    if (clearBatch) batch.Clear();
                    try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
                }
            }

            Task uploadTask;
            try
            {
                uploadTask = _worker.EnqueueUploadAsync(renderer =>
                {
                    try
                    {
                        UploadMaterialBatchOnWorker(renderer, batch);
                    }
                    finally
                    {
                        batch.Clear();
                        ReleasePermitOnce(clearBatch: false);
                    }
                }, _prepToken);
            }
            catch
            {
                ReleasePermitOnce(clearBatch: true);
                throw;
            }

            if (uploadTask.IsCompleted)
            {
                ReleasePermitOnce(clearBatch: true);
            }
            else
            {
                _ = uploadTask.ContinueWith(
                    static (_, state) => ((Action<bool>)state!)(true),
                    (Action<bool>)ReleasePermitOnce,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return uploadTask;
        }

        private void UploadMaterialBatchOnWorker(
            D3D11ShaderPreviewRenderer.SceneRenderer renderer,
            List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
        {
            for (int b = 0; b < batch.Count; b++)
            {
                _prepToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

                var (work, prepared) = batch[b];
                try
                {
                    renderer.AddMaterial(work.MaterialKey, prepared.Scene);
                    _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(
                        work.MaterialKey, Scene3DShaderAssetState.Ready, prepared.IsAnimated, prepared.RequiresFullMeshAttributes));
                    if (prepared.RequiresFullMeshAttributes)
                    {
                        Volatile.Write(ref _acc.HasMoreAfterWave, 1);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
                {
                    Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                    _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                    return;
                }
                catch (Exception ex)
                {
                    _owner.LogWarningOnce($"mat:{work.MaterialKey}", ex.Message,
                        $"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
                    var state = ex is Scene3DMaterialTextureException
                        ? Scene3DShaderAssetState.InvalidTexture
                        : Scene3DShaderAssetState.Unsupported;
                    _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                }
            }
        }

        private Task EnqueueMeshBatchAsync(
            List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)> batch)
        {
            return _worker.EnqueueUploadAsync(renderer =>
            {
                try
                {
                    for (int b = 0; b < batch.Count; b++)
                    {
                        _prepToken.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

                        var (work, preparedMesh) = batch[b];
                        try
                        {
                            UploadPreparedMesh(renderer, work.MeshIndex, preparedMesh);
                            if (_retainCpuOccluders && preparedMesh.Occluder is { IsValid: true } occluder)
                            {
                                _acc.Occluders.Add((work.MeshIndex, occluder));
                            }
                            var tier = preparedMesh.HasFullVertexData
                                ? Scene3DShaderMeshTier.FullReady
                                : Scene3DShaderMeshTier.CompactOnly;
                            _acc.MeshOutcomes.Add((work.MeshIndex, tier));
                            _owner._state.RemovePendingFastMesh(_snapshot, work.MeshIndex);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
                        {
                            Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                            _acc.UnavailableMeshes.Add(work.MeshIndex);
                            return;
                        }
                        catch (Exception ex)
                        {
                            _owner.LogWarningOnce($"mesh:{work.MeshIndex}", ex.Message,
                                $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                            _acc.UnavailableMeshes.Add(work.MeshIndex);
                        }
                    }
                }
                finally
                {
                    batch.Clear();
                }
            }, _prepToken);
        }

        private Task EnqueueSharedMeshGroupAsync(PreparedSharedScene3DShaderMeshGroup sharedGroup)
        {
            return _worker.EnqueueUploadAsync(renderer =>
            {
                try
                {
                    _prepToken.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

                    var slices = sharedGroup.Slices;
                    try
                    {
                        renderer.AddSharedVertexMeshSlices(
                            sharedGroup.Stream0Span,
                            sharedGroup.Stream1Span,
                            sharedGroup.Stream2Span,
                            sharedGroup.CombinedIndicesSpan,
                            slices);
                        for (int s = 0; s < slices.Length; s++)
                        {
                            int meshIdx = slices[s].MeshKey;
                            _acc.MeshOutcomes.Add((meshIdx, Scene3DShaderMeshTier.FullReady));
                            _owner._state.RemovePendingFastMesh(_snapshot, meshIdx);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
                    {
                        Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                        for (int s = 0; s < slices.Length; s++) _acc.UnavailableMeshes.Add(slices[s].MeshKey);
                    }
                    catch (Exception ex)
                    {
                        _owner.LogWarningOnce($"mesh-shared:{slices[0].MeshKey}", ex.Message,
                            $"Shared static-batch shader mesh upload unavailable: {ex.Message}");
                        for (int s = 0; s < slices.Length; s++) _acc.UnavailableMeshes.Add(slices[s].MeshKey);
                    }
                }
                finally
                {
                    sharedGroup.Dispose();
                }
            }, _prepToken);
        }

        public void Dispose() => _materialUploadBackpressure.Dispose();
    }

    private void CommitPrepWaveResultsOnUi(
        PrepWaveInput input,
        PrepWaveAccumulator acc,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken,
        bool wasCanceled)
    {
        string? capturedFatal = Volatile.Read(ref acc.FatalDeviceError);
        bool capturedHasMore = Volatile.Read(ref acc.HasMoreAfterWave) != 0;
        var capturedMaterialOutcomes = acc.MaterialOutcomes.ToArray();
        var capturedMeshOutcomes = acc.MeshOutcomes.ToArray();
        var capturedOccluders = acc.Occluders.ToArray();
        var capturedUnavailable = acc.UnavailableMeshes.ToArray();
        var capturedConsumedUrgent = acc.ConsumedUrgentUpgrades;
        var capturedMatMeshIndex = acc.BuiltMaterialMeshIndex;
        int capturedNextIndex = acc.NextIndex;

        _host.PostToUi(() =>
        {
            if (_state.IsSuspendedForHiddenTab
                || generation != _state.Generation
                || _host.IsClosingOrClosed
                || !IsExecutionTokenCurrent(executionToken))
            {
                return;
            }

            _state.Preparing = false;
            if (wasCanceled)
            {
                if (!prepToken.IsCancellationRequested
                    && (_state.HasMoreToPrepare || _state.UrgentFullMeshUpgrades.Count > 0))
                {
                    Tick();
                }
                return;
            }

            if (capturedMatMeshIndex != null
                && ReferenceEquals(_state.Lightmaps, input.DeclaredLightmaps)
                && _state.PrepUses2DRenderer == input.Uses2DRenderer)
            {
                _state.MaterialMeshIndex = capturedMatMeshIndex;
            }

            if (capturedFatal != null)
            {
                HandleFatalDeviceFailure(generation, capturedFatal);
                return;
            }

            ApplyWaveMeshAndMaterialResults(
                input.Snapshot, capturedOccluders, capturedMeshOutcomes, capturedUnavailable,
                capturedConsumedUrgent, capturedMaterialOutcomes, capturedMatMeshIndex, ref capturedHasMore);

            if (!_state.HasMoreToPrepare)
            {
                _state.NextPrepItem = capturedNextIndex;
            }
            _state.HasMoreToPrepare |= capturedHasMore || _state.UrgentFullMeshUpgrades.Count > 0;
            UpdateStatus(_state.LastRenderedCount, force: true);

            if (_state.AssetsChanged || _state.HasMoreToPrepare)
            {
                Tick();
            }

            TryReleaseIdleSessionHeaders(generation);
        }, Scene3DUiDispatchPriority.Normal);
    }

    private void ApplyWaveMeshAndMaterialResults(
        Scene3DPreviewSnapshot snapshot,
        (int MeshIndex, Scene3DOccluderMesh Occluder)[] capturedOccluders,
        (int MeshIndex, Scene3DShaderMeshTier Tier)[] capturedMeshOutcomes,
        int[] capturedUnavailable,
        List<int>? capturedConsumedUrgent,
        Scene3DShaderMaterialPrepOutcome[] capturedMaterialOutcomes,
        Scene3DShaderMaterialMeshIndex? capturedMatMeshIndex,
        ref bool capturedHasMore)
    {
        if (capturedOccluders.Length > 0)
        {
            _state.PendingOccluderDirtyFromWave = true;
            _host.SetSceneShaderOccluders(snapshot, capturedOccluders);
        }

        if (capturedMeshOutcomes.Length > 0)
        {
            for (int i = 0; i < capturedMeshOutcomes.Length; i++)
            {
                var (meshIndex, tier) = capturedMeshOutcomes[i];
                _state.MeshTiers[meshIndex] = tier;
            }
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
        }

        if (capturedUnavailable.Length > 0)
        {
            for (int i = 0; i < capturedUnavailable.Length; i++)
            {
                int meshIndex = capturedUnavailable[i];
                _state.MeshTiers[meshIndex] = _state.MeshTiers.GetValueOrDefault(meshIndex) == Scene3DShaderMeshTier.FastUploaded
                    ? Scene3DShaderMeshTier.CompactOnly
                    : Scene3DShaderMeshTier.Unsupported;
            }
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
        }

        if (capturedConsumedUrgent != null)
        {
            for (int i = 0; i < capturedConsumedUrgent.Count; i++)
            {
                _state.UrgentFullMeshUpgrades.Remove(capturedConsumedUrgent[i]);
            }
        }

        List<int>? newlyRequiringFullMesh = capturedMaterialOutcomes.Length > 0 ? new List<int>() : null;
        ApplyMaterialOutcomesOnUi(capturedMaterialOutcomes, newlyRequiringFullMesh);

        if (newlyRequiringFullMesh is { Count: > 0 })
        {
            int queued = Scene3DShaderWavePlanner.QueueUrgentFullMeshUpgradesForMaterials(
                newlyRequiringFullMesh,
                _state.MaterialMeshIndex ?? capturedMatMeshIndex,
                _state.MeshTiers,
                _state.UrgentFullMeshUpgrades,
                includeInactive: _host.ShowInactiveObjects);
            if (queued > 0)
            {
                capturedHasMore = true;
            }
        }
    }

    private void ApplyMaterialOutcomesOnUi(
        IReadOnlyList<Scene3DShaderMaterialPrepOutcome> outcomes,
        List<int>? newlyRequiringFullMesh)
    {
        if (outcomes.Count == 0) return;

        bool needsRedraw = false;
        bool stateChanged = false;
        for (int i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (outcome.MaterialKey == 0) continue;

            _state.MaterialStates[outcome.MaterialKey] = outcome.State;
            stateChanged = true;
            if (outcome.State == Scene3DShaderAssetState.Ready)
            {
                needsRedraw = true;
                if (outcome.IsAnimated) _state.AnimatedMaterials.Add(outcome.MaterialKey);
                else _state.AnimatedMaterials.Remove(outcome.MaterialKey);

                if (outcome.RequiresFullMeshAttributes)
                {
                    _state.MaterialsRequiringFullMesh.Add(outcome.MaterialKey);
                    newlyRequiringFullMesh?.Add(outcome.MaterialKey);
                }
                else
                {
                    _state.MaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
                }
            }
            else
            {
                needsRedraw |= outcome.State == Scene3DShaderAssetState.InvalidTexture;
                _state.AnimatedMaterials.Remove(outcome.MaterialKey);
                _state.MaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
            }
        }

        if (stateChanged) _state.DrawStateDirty = true;
        if (needsRedraw) _state.AssetsChanged = true;
    }

    private bool IsDynamicMeshUploadCurrent(int meshKey, long expectedSeq) =>
        _state.LatestDynamicMeshSeq.TryGetValue(meshKey, out long latest) && latest == expectedSeq;

    private void SyncDynamicMeshes(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var sessionMeshUpdates = CollectSessionMeshUpdates(request.SessionMeshOverrides, out var removedSessionMeshIndices);
        var animatedMeshUpdates = CollectAnimatedMeshUpdates(request.AnimatedMeshes, out var removedAnimatedItemIndices);

        EnqueueDynamicMeshRemovals(worker, removedSessionMeshIndices, removedAnimatedItemIndices, prepToken);
        if (sessionMeshUpdates.Count == 0 && animatedMeshUpdates.Count == 0)
        {
            return;
        }

        var sequencedSession = SequenceDynamicUpdates(sessionMeshUpdates, static (idx, _) => Scene3DShaderKeyCodec.SessionShaderMeshKey(idx));
        var sequencedAnimated = SequenceDynamicUpdates(animatedMeshUpdates, static (idx, _) => Scene3DShaderKeyCodec.AnimatedShaderMeshKey(idx));

        _ = UploadDynamicMeshesAsync(worker, sequencedSession, sequencedAnimated, generation, prepToken);
    }

    private (int Index, int MeshKey, long UploadSeq, TValue Value)[] SequenceDynamicUpdates<TValue>(
        List<(int Index, TValue Value)> updates,
        Func<int, TValue, int> keySelector)
    {
        var result = new (int Index, int MeshKey, long UploadSeq, TValue Value)[updates.Count];
        for (int i = 0; i < updates.Count; i++)
        {
            var (idx, val) = updates[i];
            int meshKey = keySelector(idx, val);
            long uploadSeq = Interlocked.Increment(ref _state.DynamicMeshSeq);
            _state.LatestDynamicMeshSeq[meshKey] = uploadSeq;
            result[i] = (idx, meshKey, uploadSeq, val);
        }
        return result;
    }

    private void EnqueueDynamicMeshRemovals(
        Scene3DShaderViewWorker worker,
        List<int> removedSessionMeshIndices,
        List<int> removedAnimatedItemIndices,
        CancellationToken prepToken)
    {
        if (removedSessionMeshIndices.Count == 0 && removedAnimatedItemIndices.Count == 0)
        {
            return;
        }

        var removals = new List<(int MeshKey, long Seq)>(removedSessionMeshIndices.Count + removedAnimatedItemIndices.Count);
        for (int i = 0; i < removedSessionMeshIndices.Count; i++)
        {
            int key = Scene3DShaderKeyCodec.SessionShaderMeshKey(removedSessionMeshIndices[i]);
            long seq = Interlocked.Increment(ref _state.DynamicMeshSeq);
            _state.LatestDynamicMeshSeq[key] = seq;
            removals.Add((key, seq));
        }
        for (int i = 0; i < removedAnimatedItemIndices.Count; i++)
        {
            int key = Scene3DShaderKeyCodec.AnimatedShaderMeshKey(removedAnimatedItemIndices[i]);
            long seq = Interlocked.Increment(ref _state.DynamicMeshSeq);
            _state.LatestDynamicMeshSeq[key] = seq;
            removals.Add((key, seq));
        }

        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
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

    private Task UploadDynamicMeshesAsync(
        Scene3DShaderViewWorker worker,
        (int Index, int MeshKey, long UploadSeq, Scene3DMeshGeometryPayload Value)[] sequencedSession,
        (int Index, int MeshKey, long UploadSeq, Scene3DAnimatedMeshFrame Value)[] sequencedAnimated,
        int generation,
        CancellationToken prepToken)
    {
        var executionToken = CaptureExecutionToken();
        return Task.Run(async () =>
        {
            var uploadedSessionIndices = new List<int>(sequencedSession.Length);
            var uploadedAnimatedIndices = new List<int>(sequencedAnimated.Length);
            using var gate = new SemaphoreSlim(MaxPrepConcurrency);
            var uploadTasks = new List<Task>(sequencedSession.Length + sequencedAnimated.Length);

            for (int i = 0; i < sequencedSession.Length; i++)
            {
                var entry = sequencedSession[i];
                uploadTasks.Add(UploadSingleDynamicMeshAsync(
                    worker, gate, entry.Index, entry.MeshKey, entry.UploadSeq,
                    () => BuildPrepackedFromPayload(entry.Value),
                    uploadedSessionIndices, "session-mesh", "session mesh", prepToken));
            }

            for (int i = 0; i < sequencedAnimated.Length; i++)
            {
                var entry = sequencedAnimated[i];
                uploadTasks.Add(UploadSingleDynamicMeshAsync(
                    worker, gate, entry.Index, entry.MeshKey, entry.UploadSeq,
                    () => BuildPrepackedFromAnimatedFrame(entry.Value),
                    uploadedAnimatedIndices, "anim-mesh", "animated mesh", prepToken));
            }

            try
            {
                await Task.WhenAll(uploadTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (uploadedSessionIndices.Count == 0 && uploadedAnimatedIndices.Count == 0) return;

            _host.PostToUi(() =>
            {
                if (_state.IsSuspendedForHiddenTab
                    || generation != _state.Generation
                    || _host.IsClosingOrClosed
                    || !IsExecutionTokenCurrent(executionToken))
                {
                    return;
                }
                for (int i = 0; i < uploadedSessionIndices.Count; i++)
                {
                    int idx = uploadedSessionIndices[i];
                    if (_state.DispatchedSessionMeshes.ContainsKey(idx)) _state.UploadedSessionMeshKeys.Add(idx);
                }
                for (int i = 0; i < uploadedAnimatedIndices.Count; i++)
                {
                    int idx = uploadedAnimatedIndices[i];
                    if (_state.DispatchedAnimatedMeshes.ContainsKey(idx)) _state.UploadedAnimatedMeshKeys.Add(idx);
                }
                _state.DrawStateDirty = true;
                _state.AssetsChanged = true;
                Tick();
            }, Scene3DUiDispatchPriority.Render);
        }, prepToken);
    }

    private Task UploadSingleDynamicMeshAsync(
        Scene3DShaderViewWorker worker,
        SemaphoreSlim gate,
        int index,
        int meshKey,
        long uploadSeq,
        Func<PreparedScene3DShaderMesh> buildMesh,
        List<int> completedList,
        string warnKeyPrefix,
        string warnLabel,
        CancellationToken prepToken)
    {
        return Task.Run(async () =>
        {
            await gate.WaitAsync(prepToken).ConfigureAwait(false);
            try
            {
                prepToken.ThrowIfCancellationRequested();
                if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq)) return;

                var built = buildMesh();
                if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq)) return;

                bool applied = await worker.EnqueueUploadAsync(renderer =>
                {
                    if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq)) return false;
                    UploadPreparedMesh(renderer, meshKey, built);
                    return true;
                }, prepToken).ConfigureAwait(false);

                if (applied)
                {
                    lock (completedList)
                    {
                        completedList.Add(index);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogWarningOnce($"{warnKeyPrefix}:{index}", ex.Message,
                    $"Real shader {warnLabel} update skipped for {index}: {ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        }, prepToken);
    }

    private List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> CollectSessionMeshUpdates(
        IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>? desired,
        out List<int> removedMeshIndices)
    {
        removedMeshIndices = new List<int>();
        var updates = new List<(int, Scene3DMeshGeometryPayload)>();
        foreach (int existingMeshIndex in _state.DispatchedSessionMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingMeshIndex))
            {
                _state.DispatchedSessionMeshes.Remove(existingMeshIndex);
                _state.UploadedSessionMeshKeys.Remove(existingMeshIndex);
                removedMeshIndices.Add(existingMeshIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (meshIndex, payload) in desired)
            {
                if (payload == null || !payload.IsValid) continue;
                if (!_state.DispatchedSessionMeshes.TryGetValue(meshIndex, out var previous) || !ReferenceEquals(previous, payload))
                {
                    _state.DispatchedSessionMeshes[meshIndex] = payload;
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
        foreach (int existingItemIndex in _state.DispatchedAnimatedMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingItemIndex))
            {
                _state.DispatchedAnimatedMeshes.Remove(existingItemIndex);
                _state.UploadedAnimatedMeshKeys.Remove(existingItemIndex);
                removedItemIndices.Add(existingItemIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (itemIndex, frame) in desired)
            {
                if (frame.Vertices.Length < Scene3DMeshGeometryPayload.VertexFloatStride * 3 || frame.Indices.Length < 3) continue;
                if (!_state.DispatchedAnimatedMeshes.TryGetValue(itemIndex, out var previous) || !ReferenceEquals(previous.Vertices, frame.Vertices))
                {
                    _state.DispatchedAnimatedMeshes[itemIndex] = frame;
                    updates.Add((itemIndex, frame));
                }
            }
        }

        return updates;
    }

    private bool TryGetRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        key = 0;
        isLightmapped = false;
        hasDirLightmap = false;
        hasShadowMask = false;
        if (IsSpriteFallbackRenderItem(item)) return false;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0) return false;

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? (string.IsNullOrEmpty(item.MaterialAssetId)
                ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
                : new Scene3DEditKey(item.MaterialAssetId, item.MaterialPathId))
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);

        isLightmapped = declaredLightmaps.TryGetValue(item.LightmapIndex, out var lightmap);
        hasDirLightmap = lightmap?.DirLightmap.IsValid == true;
        hasShadowMask = lightmap?.ShadowMask.IsValid == true;

        var variantKey = new Scene3DRealMaterialVariantKey(baseKey, item.TerrainDataId, uses2DRenderer, isLightmapped, hasDirLightmap, hasShadowMask);
        key = _state.MaterialKeys.GetOrAdd(variantKey, _ => Interlocked.Increment(ref _state.NextMaterialKey));
        return true;
    }

    private Scene3DShaderDrawStateSnapshot GetOrBuildDrawStateSnapshot()
    {
        if (!_state.DrawStateDirty)
        {
            return _state.DrawStateSnapshot;
        }

        var readyMeshes = new HashSet<int>();
        var fastUploadedMeshes = new HashSet<int>();
        foreach (var kvp in _state.MeshTiers)
        {
            if (kvp.Value is Scene3DShaderMeshTier.FastUploaded or Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly)
            {
                readyMeshes.Add(kvp.Key);
            }
            if (kvp.Value == Scene3DShaderMeshTier.FastUploaded)
            {
                fastUploadedMeshes.Add(kvp.Key);
            }
        }

        _state.DrawStateSnapshot = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState>(_state.MaterialStates),
            new HashSet<int>(_state.AnimatedMaterials),
            fastUploadedMeshes,
            new HashSet<int>(_state.MaterialsRequiringFullMesh),
            new HashSet<int>(_state.ReadyLiveOverrideMaterials),
            readyMeshes,
            new HashSet<int>(_state.UploadedSessionMeshKeys),
            new HashSet<int>(_state.UploadedAnimatedMeshKeys),
            new HashSet<int>(_state.LoadedLightmapIndices),
            new HashSet<int>(_state.FailedLightmapIndices),
            _state.EnvironmentLoadCompleted,
            _state.Lightmaps,
            _state.ReflectionProbeBounds);
        _state.DrawStateDirty = false;
        return _state.DrawStateSnapshot;
    }

    private Scene3DShaderItemDenseCache GetOrCreateItemDenseCache(
        Scene3DPreviewSnapshot snapshot,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        Scene3DReflectionProbeBounds[] reflectionProbes)
    {
        var existing = _state.ItemDenseCache;
        if (existing != null
            && ReferenceEquals(existing.Snapshot, snapshot)
            && ReferenceEquals(existing.DeclaredLightmaps, declaredLightmaps)
            && existing.Uses2DRenderer == uses2DRenderer
            && ReferenceEquals(existing.ReflectionProbes, reflectionProbes))
        {
            return existing;
        }

        var created = new Scene3DShaderItemDenseCache(snapshot, declaredLightmaps, uses2DRenderer, reflectionProbes);
        _state.ItemDenseCache = created;
        return created;
    }

    private void TryReleaseIdleSessionHeaders(int generation)
    {
        if (generation != _state.Generation
            || _host.IsClosingOrClosed
            || _state.Preparing
            || _state.HasMoreToPrepare
            || _state.UrgentFullMeshUpgrades.Count > 0
            || !_state.EnvironmentLoadCompleted
            || _state.DeferredLightmapLoading
            || _host.IsMeshStreamingActive)
        {
            return;
        }

        var session = _state.AssetSession;
        bool hasStandaloneToRelease = session != null && session.OpenStandaloneFileCount > 0;
        bool needsOneTimeIdleCompact = _state.IdleCompactedGeneration != generation;
        if (!hasStandaloneToRelease && !needsOneTimeIdleCompact)
        {
            return;
        }

        _state.IdleCompactedGeneration = generation;
        _ = Task.Run(() =>
        {
            try
            {
                if (session != null)
                {
                    _ = session.ReleaseIdleStandaloneFileHeaders();
                }

                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
            catch
            {
            }
        });
    }

    public void LogWarningOnce(string key, string reason, string message)
    {
        if (!_state.LoggedWarnings.TryAdd((key ?? string.Empty, reason ?? string.Empty), 0))
        {
            return;
        }

        if (Interlocked.Increment(ref _state.EmittedWarningCount) <= Scene3DShaderViewSessionState.MaxLoggedWarningsPerSession)
        {
            Logger.Warning(message);
        }
    }

    private void HandleFatalDeviceFailure(int generation, string reason)
    {
        if (generation != _state.Generation || _host.IsClosingOrClosed)
        {
            return;
        }

        LogWarningOnce("device-init", reason, $"Scene shader view device initialization failed: {reason}");
        _state.DeviceFailed = true;
        Stop();
        _state.ShaderEnabledFlag = false;
        _host.SetShaderViewStatusText("Real shaders unavailable: GPU shader backend could not be initialized.");
    }

    private void UpdateStatus(int renderedCount, bool force)
    {
        if (!_host.IsShaderViewEnabled) return;

        _state.LastRenderedCount = renderedCount;
        long now = Stopwatch.GetTimestamp();
        if (!force && _state.LastStatusUpdateTimestamp != 0
            && ElapsedMillisecondsSince(_state.LastStatusUpdateTimestamp, now) < Scene3DShaderViewSessionState.StatusThrottleMs)
        {
            return;
        }

        _state.LastStatusUpdateTimestamp = now;
        int ready = 0;
        int pending = 0;
        int unavailable = 0;
        foreach (var state in _state.MaterialStates.Values)
        {
            switch (state)
            {
                case Scene3DShaderAssetState.Ready: ready++; break;
                case Scene3DShaderAssetState.InvalidTexture:
                case Scene3DShaderAssetState.Unsupported: unavailable++; break;
                case Scene3DShaderAssetState.Pending: pending++; break;
            }
        }

        bool hasFrameCounts = _state.HasRenderedUnifiedFrame
            || _state.LastRealDrawCount > 0
            || _state.LastFallbackDrawCount > 0;
        int realDrawCount = hasFrameCounts ? _state.LastRealDrawCount : ready;
        int fallbackCount = hasFrameCounts ? _state.LastFallbackDrawCount : 0;
        bool loadingMore = pending > 0 || _state.Preparing || _state.HasMoreToPrepare;
        bool shadowsActive = _host.EnableShadows
            && Scene3DEnvironmentCoordinator.AreShadowsSupportedForEnvironment(_state.Snapshot?.Environment);
        _host.SetShaderViewStatusText(Scene3DEnvironmentCoordinator.FormatStatusText(
            realDrawCount,
            fallbackCount,
            loadingMore,
            shadowsActive,
            _state.HasSkybox,
            _host.EnableSkybox,
            realReadyUniqueMaterialCount: ready,
            unavailableMaterialCount: unavailable));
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

    public void Dispose() => _state.Dispose();
}
