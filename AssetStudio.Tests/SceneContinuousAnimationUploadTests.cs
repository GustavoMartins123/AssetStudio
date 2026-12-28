#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class SceneContinuousAnimationUploadTests
{
    [Fact]
    public async Task MaterialCompletionSurvivesAnimationAndUnrelatedTextureChanges()
    {
        using var scene = new Scene();
        var edit = new MaterialLivePreviewOverride { MaterialPathId = 10 };
        scene.Material(edit);
        Action confirm = await scene.NextUi();
        for (int i = 1; i <= 48; i++)
        {
            var unrelated = new MaterialLiveTexturePayload(1, 1, [0, 0, 0, 255], false);
            scene.Material(edit, i, new Dictionary<int, MaterialLiveTexturePayload> { [42] = unrelated });
        }
        confirm();

        Assert.Contains(scene.MaterialKey, scene.State.ReadyLiveOverrideMaterials);
        Assert.True(await scene.Worker.InvokeAsync(r => r.HasFallbackMaterial(scene.MaterialKey), default));
        Assert.Equal(1, scene.Ticks);
        Assert.True(scene.State.LiveMaterials.IsCurrent(scene.MaterialKey, 1));
    }

    [Fact]
    public async Task SessionTextureChangeAndRevertAreIndependentOfAnimationVersion()
    {
        using var scene = new Scene(textureIndex: 7);
        scene.State.EditTextureRequests.Add(7);
        var edit = new MaterialLivePreviewOverride { MaterialPathId = 10 };
        var red = new MaterialLiveTexturePayload(1, 1, [255, 0, 0, 255], false);
        var blue = new MaterialLiveTexturePayload(1, 1, [0, 0, 255, 255], false);
        void Show(MaterialLiveTexturePayload texture) =>
            scene.Material(edit, 1, new Dictionary<int, MaterialLiveTexturePayload> { [7] = texture });
        Show(red);
        Action original = await scene.NextUi();
        Show(blue);
        Action changed = await scene.NextUi();
        Show(red);
        Action reverted = await scene.NextUi();
        Show(red);
        reverted();
        changed();
        original();
        Assert.Contains(scene.MaterialKey, scene.State.ReadyLiveOverrideMaterials);
        Assert.True(await scene.Worker.InvokeAsync(r => r.HasFallbackMaterial(scene.MaterialKey), default));
        Assert.Equal(1, scene.Ticks);
    }

    [Fact]
    public async Task MaterialRevertAndRemovalRejectReorderedUiCallbacks()
    {
        using var scene = new Scene();
        var a = new MaterialLivePreviewOverride { MaterialPathId = 10, Metallic = 1 };
        var b = new MaterialLivePreviewOverride { MaterialPathId = 10, Metallic = 0 };
        scene.Material(a);
        Action original = await scene.NextUi();
        scene.Material(b);
        Action intermediate = await scene.NextUi();
        scene.Material(a);
        Action reverted = await scene.NextUi();

        intermediate();
        original();
        Assert.Empty(scene.State.ReadyLiveOverrideMaterials);
        reverted();
        Assert.Contains(scene.MaterialKey, scene.State.ReadyLiveOverrideMaterials);
        scene.Material(b);
        Action removed = await scene.NextUi();
        scene.Material(null);
        removed();
        Assert.Empty(scene.State.ReadyLiveOverrideMaterials);
        Assert.False(await scene.Worker.InvokeAsync(r => r.HasFallbackMaterial(scene.MaterialKey), default));
        Assert.Equal(1, scene.Ticks);
    }

    [Fact]
    public async Task SlowWorkerPresentsAnInFlightFrameThenTheNewestFrameWithoutWaitingForIdle()
    {
        using var scene = new Scene();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task blocked = scene.Worker.EnqueueUploadAsync(_ =>
        {
            started.SetResult();
            release.Task.GetAwaiter().GetResult();
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            for (int frame = 0; frame < 64; frame++) scene.Animate(Frame(frame));
        }
        finally { release.TrySetResult(); }
        await blocked;

        Action first = await scene.NextUi();
        var latest = Frame(64);
        scene.Animate(latest);
        first();
        Assert.Contains(0, scene.State.UploadedAnimatedMeshKeys);
        Assert.True(await scene.Worker.InvokeAsync(r => r.HasMesh(scene.AnimationKey), default));
        Assert.Equal(1, scene.Ticks);
        (await scene.NextUi())();
        Assert.Equal(2, scene.Ticks);
        Assert.Same(latest, scene.State.DynamicMeshes[scene.AnimationKey].Frame);
        Assert.False(scene.State.DynamicMeshes[scene.AnimationKey].Queued);
        Assert.Empty(scene.Device.ReadPixelsCalls);
    }

    [Fact]
    public async Task RemovingAnimationAndReusingItsIndexNeverConfirmsTheOldOwner()
    {
        using var scene = new Scene();
        var frame = Frame(1);
        scene.Animate(frame);
        Action stale = await scene.NextUi();
        scene.Animate(null);
        stale();
        Assert.Empty(scene.State.UploadedAnimatedMeshKeys);
        Assert.False(await scene.Worker.InvokeAsync(r => r.HasMesh(scene.AnimationKey), default));
        scene.Animate(frame);
        (await scene.NextUi())();
        Assert.Contains(0, scene.State.UploadedAnimatedMeshKeys);
        Assert.Equal(1, scene.Ticks);
    }

    [Fact]
    public async Task SessionMeshRevertDoesNotPublishAnEarlierUploadOfTheSamePayload()
    {
        using var scene = new Scene();
        var a = new Scene3DMeshGeometryPayload { Indices = [0, 1, 2], InterleavedPosNormUv = Frame(1).Vertices };
        var b = new Scene3DMeshGeometryPayload { Indices = [0, 1, 2], InterleavedPosNormUv = Frame(2).Vertices };
        scene.EditMesh(a);
        Action first = await scene.NextUi();
        scene.EditMesh(b);
        scene.EditMesh(a);
        first();
        Assert.Empty(scene.State.UploadedSessionMeshKeys);
        (await scene.NextUi())();
        Assert.Contains(0, scene.State.UploadedSessionMeshKeys);
        Assert.True(await scene.Worker.InvokeAsync(r => r.HasMesh(Scene3DShaderKeyCodec.SessionShaderMeshKey(0)), default));
        Assert.Equal(1, scene.Ticks);
    }

    [Fact]
    public async Task AbortedTransitionResubmitsUnconfirmedWorkAndKeepsResidentKeys()
    {
        using var scene = new Scene();
        var edit = new MaterialLivePreviewOverride { MaterialPathId = 10 };
        var frame = Frame(1);
        scene.Material(edit);
        Action original = await scene.NextUi();
        scene.Animate(frame);
        (await scene.NextUi())();
        scene.State.Generation++;
        scene.State.ReplacePrepCts(new CancellationTokenSource());
        scene.Material(edit);
        scene.Animate(frame);
        original();
        Assert.Empty(scene.State.ReadyLiveOverrideMaterials);
        Assert.Contains(0, scene.State.UploadedAnimatedMeshKeys);
        Assert.False(scene.State.DynamicMeshes[scene.AnimationKey].Queued);
        (await scene.NextUi())();
        Assert.Contains(scene.MaterialKey, scene.State.ReadyLiveOverrideMaterials);
        Assert.Equal(2, scene.Ticks);
    }

    [Fact]
    public async Task SceneChangeDiscardsCompletedUploadsAwaitingUiDelivery()
    {
        using var scene = new Scene();
        scene.Animate(Frame(1));
        Action mesh = await scene.NextUi();
        scene.Material(new MaterialLivePreviewOverride { MaterialPathId = 10 });
        Action material = await scene.NextUi();
        scene.State.Generation++;
        scene.State.ClearSceneState();
        scene.State.Snapshot = scene.Request.Snapshot;
        material();
        mesh();
        Assert.Empty(scene.State.UploadedAnimatedMeshKeys);
        Assert.Empty(scene.State.ReadyLiveOverrideMaterials);
        Assert.Equal(0, scene.Ticks);
    }

    private static Scene3DAnimatedMeshFrame Frame(float x) => new([0, 1, 2],
    [
        x, 0, 0,  0, 0, 1,  0, 0,
        x + 1, 0, 0,  0, 0, 1,  1, 0,
        x, 1, 0,  0, 0, 1,  0, 1
    ]);

    // Renderer and worker execute their normal upload paths. The test owns only
    // the display queue, so delivering a late callback requires no sleeps.
    private sealed class Scene : ISceneRenderingHost, IDisposable
    {
        public Scene3DShaderViewSessionState State { get; } = new();
        public Scene3DShaderViewWorker Worker { get; }
        public Scene3DShaderViewTests.RecordingScenePreviewDevice Device { get; } =
            new(ShaderPreviewBackendKind.Vulkan, "Recording");
        public Scene3DShaderViewRequest Request { get; }
        public int Ticks { get; private set; }
        public int AnimationKey => Scene3DShaderKeyCodec.AnimatedShaderMeshKey(0);
        public int MaterialKey => Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(0);
        private readonly Channel<Action> _ui = Channel.CreateUnbounded<Action>();
        private readonly SceneIncrementalUploads _materials;
        private readonly SceneDynamicMeshUploader _meshes;

        public Scene(int textureIndex = -1)
        {
            Worker = new Scene3DShaderViewWorker(() => new D3D11ShaderPreviewRenderer.SceneRenderer(Device));
            var item = new Scene3DRenderItem { Index = 0, MeshIndex = 0, MaterialPathId = 10, TextureIndex = textureIndex };
            State.Snapshot = new Scene3DPreviewSnapshot { Items = [item] };
            State.Worker = Worker;
            State.ReplacePrepCts(new CancellationTokenSource());
            Request = new Scene3DShaderViewRequest(NMatrix.Identity, NMatrix.Identity, NVector3.Zero,
                64, 64, State.Snapshot, [new Scene3DShaderViewItem(item, NMatrix.Identity, 1)]);
            _materials = new SceneIncrementalUploads(State, this, (_, message) => Fail(message),
                (_, _, message) => Fail(message), () => Ticks++);
            _meshes = new SceneDynamicMeshUploader(State, this, (_, _, message) => Fail(message), () => Ticks++);
        }

        private void Fail(string message) => _ui.Writer.TryComplete(new InvalidOperationException(message));
        public void Dispose() => State.Dispose();
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority) => _ui.Writer.TryWrite(action);
        public Task<Action> NextUi() => _ui.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

        public void Material(MaterialLivePreviewOverride? edit, int frame = 0,
            IReadOnlyDictionary<int, MaterialLiveTexturePayload>? textures = null) =>
            _materials.SyncLiveOverrideFallbackMaterials(Worker, Request with
            {
                OverrideVersion = frame,
                LiveEditedItemIndices = edit == null ? null : new HashSet<int> { 0 },
                LiveMaterialOverride = edit,
                SessionTextureOverrides = textures
            }, State.Generation, State.PrepCts!.Token);

        public void Animate(Scene3DAnimatedMeshFrame? frame) =>
            _meshes.SyncDynamicMeshes(Worker, Request with
            {
                AnimatedMeshes = frame == null ? null : new Dictionary<int, Scene3DAnimatedMeshFrame> { [0] = frame }
            }, State.Generation, State.PrepCts!.Token);

        public void EditMesh(Scene3DMeshGeometryPayload payload) =>
            _meshes.SyncDynamicMeshes(Worker, Request with
            {
                SessionMeshOverrides = new Dictionary<int, Scene3DMeshGeometryPayload> { [0] = payload }
            }, State.Generation, State.PrepCts!.Token);

        public bool IsClosingOrClosed => false;
        public bool IsWindowMinimized => throw new NotSupportedException();
        public bool IsRenderingPaused => throw new NotSupportedException();
        public bool IsViewportAvailable => throw new NotSupportedException();
        public bool IsSceneModeActive => throw new NotSupportedException();
        public bool IsShaderViewEnabled => throw new NotSupportedException();
        public bool IsShaderViewAvailable => throw new NotSupportedException();
        public bool IsMeshDebugModeActive => throw new NotSupportedException();
        public bool ShowInactiveObjects => throw new NotSupportedException();
        public bool Uses2DRenderer => throw new NotSupportedException();
        public bool EnableShadows => throw new NotSupportedException();
        public bool EnableSkybox => throw new NotSupportedException();
        public bool EnableSceneFog => throw new NotSupportedException();
        public bool IsWalkModeActive => throw new NotSupportedException();
        public bool IsAssetStreamingActive => throw new NotSupportedException();
        public bool IsMeshStreamingActive => throw new NotSupportedException();
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot => throw new NotSupportedException();
        public AssetsManager AssetsManager => throw new NotSupportedException();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => throw new NotSupportedException();
        public bool SupportsZeroCopyD3D11Interop => throw new NotSupportedException();
        public long? PreferredD3D11AdapterLuid => throw new NotSupportedException();
        public Scene3DDisplayMode GetActiveDisplayMode() => throw new NotSupportedException();
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => throw new NotSupportedException();
        public long GetDirtyVersion() => throw new NotSupportedException();
        public (int Width, int Height) GetPendingTargetPixelSize() => throw new NotSupportedException();
        public Scene3DShaderViewRequest? CaptureViewRequest() => throw new NotSupportedException();
        public bool ShouldRetainCpuOccluderMeshes() => throw new NotSupportedException();
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => throw new NotSupportedException();
        public bool IsProjectScanComplete() => throw new NotSupportedException();
        public string? ResolveDiskPath(string serializedFileName) => throw new NotSupportedException();
        public void StartFrameLoop() => throw new NotSupportedException();
        public void EnsureFrameLoopRunning() => throw new NotSupportedException();
        public void StopFrameLoop() => throw new NotSupportedException();
        public void SetShaderFrame(Scene3DShaderFrame? frame, NMatrix? renderedViewProj = null) => throw new NotSupportedException();
        public void SetOverlayHostVisible(bool visible) => throw new NotSupportedException();
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) => throw new NotSupportedException();
        public void ClearVulkanZeroCopyCallbacks() => throw new NotSupportedException();
        public void SetGpuHiZActive(bool active) => throw new NotSupportedException();
        public void NotifyShaderOptionsChanged() => throw new NotSupportedException();
        public void RequestDeferredGlFallbackSyncIfNeeded() => throw new NotSupportedException();
        public void SuspendForHiddenTab() => throw new NotSupportedException();
        public void ResumeAfterHiddenTab() => throw new NotSupportedException();
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) => throw new NotSupportedException();
        public void SetShaderViewStatusText(string text) => throw new NotSupportedException();
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => throw new NotSupportedException();
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => throw new NotSupportedException();
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => throw new NotSupportedException();
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => throw new NotSupportedException();
        public void InvalidatePendingSurfacePresents() => throw new NotSupportedException();
        public Task ResetGpuSurfaceImportsAsync() => throw new NotSupportedException();
        public Task ResetGpuSurfaceAsync() => throw new NotSupportedException();
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => throw new NotSupportedException();
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => throw new NotSupportedException();
        public void StreamTexturesForFallbackEdits(
            Scene3DPreviewSnapshot snapshot,
            Func<bool> shouldCancel,
            Func<int, bool> textureIndexFilter,
            Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
            Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
