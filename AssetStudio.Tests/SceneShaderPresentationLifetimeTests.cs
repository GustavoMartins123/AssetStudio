#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using OpenTK;
using OpenTK.Graphics.OpenGL;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using PixelFormat = OpenTK.Graphics.OpenGL.PixelFormat;

public sealed class SceneShaderPresentationLifetimeTests
{
    [Fact]
    public void SnapshotRetainsOnlyTheCompletedImageAndNeedsNoProducer()
    {
        byte[] pixels = [255, 0, 0, 255, 0, 255, 0, 255];
        var image = MeshPreviewControl.CreateViewportSnapshot(2, 1, pixels);
        Assert.Same(pixels, image.RgbaPixels);
        Assert.True(MeshPreviewControl.IsValidSceneShaderFrame(image));
        Assert.Null(image.OpenGlPresentPacket);
        Assert.Null(image.VulkanPresentPacket);
        Assert.Null(image.ViewportBuffer);
        Assert.Equal(0, image.SharedPresentHandle);
        Assert.Empty(image.RenderedItemIndices);
        Assert.Throws<InvalidOperationException>(() => MeshPreviewControl.CreateViewportSnapshot(2, 2, pixels));
    }

    [Fact]
    public void SceneClearSurvivesReplacementBeforeTheNextPaint()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        using var context = OpenGlOffscreenContext.Create(forceSoftware: GraphicsTestProfile.Software);
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        control.SetScene3DShaderFrame(null);
        var replacement = CpuFrame();
        control.SetScene3DShaderFrame(replacement);
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(ReleasePending(control, replacement));
        AssertReleased(control, upload);
        Assert.True(control.HasPendingScene3DShaderFrame);

        var active = AllocateUpload(control, replacement);
        Assert.True(ReleasePending(control, replacement));
        Assert.True(GL.IsTexture(active.Texture));
        Assert.True(GL.IsBuffer(active.First));
        Assert.True(GL.IsBuffer(active.Second));
        control.SetScene3DShaderFrame(null);
        Assert.True(ReleasePending(control, null));
        AssertReleased(control, active);
    }

    [Fact]
    public void SharedPresentationReleasesUploadsAndReusesTheSurfaceAcrossSlots()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        using var context = OpenGlOffscreenContext.Create(forceSoftware: GraphicsTestProfile.Software);
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        var shared = frame with { RgbaPixels = [], SharedPresentHandle = 1 };
        control.SetScene3DShaderFrame(shared);
        Assert.False(ReleasePending(control, frame));
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(ReleasePending(control, shared));
        AssertReleased(control, upload);

        int texture = CreateTexture(shared);
        Field("sceneShaderAngleSharedTexture").SetValue(control, texture);
        var otherSlot = shared with { SharedPresentHandle = 2 };
        control.SetScene3DShaderFrame(otherSlot);
        Assert.True(ReleasePending(control, otherSlot));
        Assert.True(GL.IsTexture(texture));

        var resized = otherSlot with { Width = 8, Height = 5 };
        control.SetScene3DShaderFrame(resized);
        Assert.True(ReleasePending(control, resized));
        Assert.False(GL.IsTexture(texture));
        Assert.True(control.HasPendingScene3DShaderFrame);
    }

    [Fact]
    public void ResizeReleasesBothUploadBuffersEvenIfOnlyOneNewFrameArrives()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);

        using var context = OpenGlOffscreenContext.Create(forceSoftware: GraphicsTestProfile.Software);
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        var next = CpuFrame();
        control.SetScene3DShaderFrame(next);
        Assert.True(ReleasePending(control, next));
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(GL.IsBuffer(upload.First));
        Assert.True(GL.IsBuffer(upload.Second));

        var resized = CpuFrame(7, 5);
        control.SetScene3DShaderFrame(resized);
        Assert.True(ReleasePending(control, resized));
        AssertReleased(control, upload);
    }

    [Fact]
    public void UsesNativeWalkAvatar_ReturnsTrueForDirect3D12Direct3D11AndVulkan_AndFalseForOpenGl()
    {
        Assert.True(MeshPreviewControl.IsNativeWalkAvatarBackend(ShaderPreviewBackendKind.Direct3D11));
        Assert.True(MeshPreviewControl.IsNativeWalkAvatarBackend(ShaderPreviewBackendKind.Direct3D12));
        Assert.True(MeshPreviewControl.IsNativeWalkAvatarBackend(ShaderPreviewBackendKind.Vulkan));
        Assert.False(MeshPreviewControl.IsNativeWalkAvatarBackend(ShaderPreviewBackendKind.OpenGL));
        Assert.False(MeshPreviewControl.IsNativeWalkAvatarBackend(null));

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var snapshot = CreateMinimalWalkSnapshot();
        vm.LoadSnapshot(snapshot);
        vm.UseOriginalShaders = true;
        vm.IsWalkModeEnabled = true;
        vm.IsThirdPersonWalkCamera = true;

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        Field("isScene3DMode").SetValue(control, true);
        Field("activeSceneSnapshot").SetValue(control, snapshot);
        Field("activeSceneViewModel").SetValue(control, vm);
        control.NativeScenePresentationActive = true;

        if (OperatingSystem.IsWindows())
        {
            using (GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility)))
            {
                if (ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Direct3D12)
                {
                    Assert.True(control.UsesNativeWalkAvatar);
                    Assert.False(control.HasActiveSceneOverlayContent());
                }
            }

            using (GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D11, ShaderTranslationPolicy.Compatibility)))
            {
                if (ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Direct3D11)
                {
                    Assert.True(control.UsesNativeWalkAvatar);
                    Assert.False(control.HasActiveSceneOverlayContent());
                }
            }
        }

        using (GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.OpenGL, ShaderTranslationPolicy.Compatibility)))
        {
            if (ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.OpenGL)
            {
                Assert.False(control.UsesNativeWalkAvatar);
            }
        }
    }

    [Fact]
    public void OverlayFallbackPath_UsesLightweightCapsuleProxyInsteadOfCpuSkinningHighPolyWalkAvatar()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var snapshot = CreateMinimalWalkSnapshot();
        vm.LoadSnapshot(snapshot);
        vm.UseOriginalShaders = false;
        vm.IsWalkModeEnabled = true;
        vm.IsThirdPersonWalkCamera = true;
        vm.WalkAvatarMode = Scene3DWalkAvatarMode.Character;

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        Field("isScene3DMode").SetValue(control, true);
        Field("activeSceneSnapshot").SetValue(control, snapshot);
        Field("activeSceneViewModel").SetValue(control, vm);
        control.NativeScenePresentationActive = true;

        Assert.False(control.UsesNativeWalkAvatar);
        Assert.True(control.HasActiveSceneOverlayContent());

        var overlay = control.CaptureScene3DOverlaySnapshot(Matrix4x4.Identity, Vector3.Zero);
        Assert.True(overlay.IncludesWalkAvatar);
        Assert.InRange(overlay.Triangles.Count, 1, 2000);
    }

    [Fact]
    public async Task PreviewGpuSurface_DeferredTimeout_PinsSlotUntilCompositorCompletesAndDropsSupersededRequest()
    {
        var backend = new DelayedD3D11SurfaceBackend();
        var delayedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextUpdateGate = delayedGate;

        await using var surface = new PreviewGpuSurface(
            backend,
            boundsProvider: static () => (640, 480),
            operationTimeout: TimeSpan.FromMilliseconds(40));

        var ex = await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
            surface.PresentSharedHandleAsync((nint)0x1001, 640, 480, slot: 0));
        Assert.Same(delayedGate.Task, ex.InFlightOperation);
        Assert.Equal(0, ex.SlotIndex);
        Assert.True(surface.HasInFlightTimedOutOperation);
        Assert.Equal(1, surface.InFlightTimedOutOperationCount);
        Assert.False(Assert.Single(backend.ImportedImages).IsDisposed);

        // Re-presenting the same slot or same handle while the timed-out op is still in flight
        // must immediately reject reuse without invoking ImportImage or UpdateWithKeyedMutexAsync again.
        int importsBeforeReuse = backend.ImportedImages.Count;
        var sameSlotEx = await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
            surface.PresentSharedHandleAsync((nint)0x1003, 640, 480, slot: 0));
        Assert.Same(delayedGate.Task, sameSlotEx.InFlightOperation);
        Assert.Equal(importsBeforeReuse, backend.ImportedImages.Count);
        Assert.Equal(1, backend.UpdateCalls);

        var sameHandleEx = await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
            surface.PresentSharedHandleAsync((nint)0x1001, 640, 480, slot: 2));
        Assert.Same(delayedGate.Task, sameHandleEx.InFlightOperation);
        Assert.Equal(importsBeforeReuse, backend.ImportedImages.Count);
        Assert.Equal(1, backend.UpdateCalls);

        // Superseded request must return false without invoking the compositor.
        bool supersededPresented = await surface.PresentSharedHandleAsync(
            (nint)0x1002,
            640,
            480,
            slot: 1,
            isSuperseded: static () => true);
        Assert.False(supersededPresented);
        Assert.Equal(1, backend.UpdateCalls);

        // A distinct free slot with a distinct handle can still present without disturbing the pinned timed-out import.
        Assert.True(await surface.PresentSharedHandleAsync((nint)0x1002, 640, 480, slot: 1));
        Assert.Equal(2, backend.UpdateCalls);
        Assert.False(backend.ImportedImages[0].IsDisposed);

        // Once the delayed compositor finishes, the pinned import retires and timeout count returns to zero.
        delayedGate.SetResult();
        await Task.Delay(50);
        Assert.Equal(0, surface.InFlightTimedOutOperationCount);
        Assert.False(surface.HasInFlightTimedOutOperation);
        Assert.True(backend.ImportedImages[0].IsDisposed);

        // Slot 0 can be reused cleanly after completion.
        Assert.True(await surface.PresentSharedHandleAsync((nint)0x1001, 640, 480, slot: 0));
        Assert.Equal(3, backend.UpdateCalls);
    }

    [Fact]
    public async Task PreviewGpuSurface_ResetAsync_AwaitsInFlightTimedOutOperationBeforeDrainingRetirement()
    {
        var backend = new DelayedD3D11SurfaceBackend();
        var delayedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextUpdateGate = delayedGate;

        await using var surface = new PreviewGpuSurface(
            backend,
            boundsProvider: static () => (640, 480),
            operationTimeout: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
            surface.PresentSharedHandleAsync((nint)0x2001, 640, 480, slot: 0));
        Assert.True(surface.HasInFlightTimedOutOperation);
        Assert.False(Assert.Single(backend.ImportedImages).IsDisposed);

        // ResetAsync must wait for the still-running compositor operation before returning or draining.
        Task resetTask = surface.ResetAsync();
        await Task.Delay(40);
        Assert.False(resetTask.IsCompleted);
        Assert.True(surface.HasInFlightTimedOutOperation);
        Assert.False(backend.ImportedImages[0].IsDisposed);

        delayedGate.SetResult();
        await resetTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(surface.HasInFlightTimedOutOperation);
        Assert.Equal(0, surface.InFlightTimedOutOperationCount);
        Assert.True(backend.ImportedImages[0].IsDisposed);
    }

    [Fact]
    public async Task PreviewGpuSurface_DisposeAndReset_OrderRetireBeforeDrainAndBackendDispose()
    {
        for (int iteration = 0; iteration < 25; iteration++)
        {
            var backend = new DelayedD3D11SurfaceBackend();
            var delayedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowDisposeFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.NextUpdateGate = delayedGate;
            backend.NextImageDisposeEntered = disposeEntered;
            backend.NextImageDisposeGate = allowDisposeFinish;

            var surface = new PreviewGpuSurface(
                backend,
                boundsProvider: static () => (640, 480),
                operationTimeout: TimeSpan.FromMilliseconds(20));

            await Assert.ThrowsAsync<PreviewGpuSurface.PreviewPresentDeferredTimeoutException>(() =>
                surface.PresentSharedHandleAsync((nint)(0x3000 + iteration), 640, 480, slot: 0));
            var image = Assert.Single(backend.ImportedImages);

            Task disposeSurfaceTask = surface.DisposeAsync().AsTask();
            delayedGate.SetResult();

            // Wait until the timed-out resource actually enters DisposeAsync inside retirement drain.
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(disposeSurfaceTask.IsCompleted);
            Assert.True(backend.IsReady, "Backend must not be disposed before retired timed-out resource finishes DisposeAsync.");

            allowDisposeFinish.SetResult();
            await disposeSurfaceTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(image.IsDisposed);
            Assert.False(backend.IsReady);
            Assert.True(backend.DisposeSurfaceObservedAllImagesDisposed);
            Assert.Equal(0, surface.InFlightTimedOutOperationCount);
        }
    }

    private static Scene3DPreviewSnapshot CreateMinimalWalkSnapshot()
    {
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "Ground",
            IsActive = true,
            WorldMatrix = Matrix4x4.Identity,
            WorldMin = new Vector3(-10f, -0.1f, -10f),
            WorldMax = new Vector3(10f, 0.1f, 10f)
        };
        return new Scene3DPreviewSnapshot
        {
            SceneTitle = "WalkAvatarGateTest",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "Ground",
                    LocalMin = new Vector3(-10f, -0.1f, -10f),
                    LocalMax = new Vector3(10f, 0.1f, 10f)
                }
            ],
            Items = [item],
            BoundsMin = new Vector3(-10f, -0.1f, -10f),
            BoundsMax = new Vector3(10f, 2f, 10f),
            FocusBoundsMin = new Vector3(-10f, -0.1f, -10f),
            FocusBoundsMax = new Vector3(10f, 2f, 10f),
            RendererItemCount = 1
        };
    }

    private sealed class DelayedImportedImage : IImportedGpuResource
    {
        private readonly TaskCompletionSource? _disposeEntered;
        private readonly TaskCompletionSource? _disposeGate;

        public DelayedImportedImage(TaskCompletionSource? disposeEntered = null, TaskCompletionSource? disposeGate = null)
        {
            _disposeEntered = disposeEntered;
            _disposeGate = disposeGate;
        }

        public Task ImportCompleted { get; } = Task.CompletedTask;
        public bool IsDisposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            _disposeEntered?.TrySetResult();
            if (_disposeGate != null)
            {
                await _disposeGate.Task.ConfigureAwait(false);
            }
            IsDisposed = true;
        }
    }

    private sealed class DelayedD3D11SurfaceBackend : ID3D11PreviewSurfaceBackend
    {
        public bool IsReady { get; private set; } = true;
        public bool DisposeSurfaceObservedAllImagesDisposed { get; private set; }
        public int UpdateCalls { get; private set; }
        public TaskCompletionSource? NextUpdateGate { get; set; }
        public TaskCompletionSource? NextImageDisposeEntered { get; set; }
        public TaskCompletionSource? NextImageDisposeGate { get; set; }
        public List<DelayedImportedImage> ImportedImages { get; } = [];

        public IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties)
        {
            var image = new DelayedImportedImage(NextImageDisposeEntered, NextImageDisposeGate);
            NextImageDisposeEntered = null;
            NextImageDisposeGate = null;
            ImportedImages.Add(image);
            return image;
        }

        public Task UpdateWithKeyedMutexAsync(IImportedGpuResource image, uint acquireIndex, uint releaseIndex)
        {
            UpdateCalls++;
            if (NextUpdateGate is { } gate)
            {
                NextUpdateGate = null;
                return gate.Task;
            }
            return Task.CompletedTask;
        }

        public void SetVisualSize(double width, double height) { }
        public void SetVisualBounds(double offsetX, double offsetY, double width, double height) { }
        public void SetVisualOpacity(float opacity) { }
        public void DisposeSurface()
        {
            DisposeSurfaceObservedAllImagesDisposed = ImportedImages.TrueForAll(static i => i.IsDisposed);
            IsReady = false;
        }
    }

    private static Scene3DShaderFrame CpuFrame(int width = 16, int height = 9) =>
        new(width, height, new byte[width * height * 4], [], new HashSet<int>(), IsUnifiedSceneFrame: true);

    private static int CreateTexture(Scene3DShaderFrame frame)
    {
        int texture = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, texture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, frame.Width, frame.Height,
            0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        return texture;
    }

    private static (int Texture, int First, int Second) AllocateUpload(MeshPreviewControl control, Scene3DShaderFrame frame)
    {
        int texture = CreateTexture(frame);
        var pair = new MeshPreviewControl.SceneShaderPboPair { Pbo0 = GL.GenBuffer(), Pbo1 = GL.GenBuffer() };
        foreach (int buffer in new[] { pair.Pbo0, pair.Pbo1 })
        {
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, buffer);
            GL.BufferData(BufferTarget.PixelUnpackBuffer, (IntPtr)frame.RgbaPixels.Length, IntPtr.Zero, BufferUsageHint.StreamDraw);
        }
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
        Field("sceneShaderColorPbos").SetValue(control, pair);
        Field("sceneShaderColorTexture").SetValue(control, texture);
        Field("uploadedScene3DShaderFrame").SetValue(control, frame);
        Assert.Equal(ErrorCode.NoError, GL.GetError());
        return (texture, pair.Pbo0, pair.Pbo1);
    }

    private static void AssertReleased(MeshPreviewControl control, (int Texture, int First, int Second) upload)
    {
        Assert.False(GL.IsTexture(upload.Texture));
        Assert.False(GL.IsBuffer(upload.First));
        Assert.False(GL.IsBuffer(upload.Second));
        Assert.Null(Field("uploadedScene3DShaderFrame").GetValue(control));
        Assert.Equal(ErrorCode.NoError, GL.GetError());
    }

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(MeshPreviewControl).GetField(name, PrivateInstance)!;

    private static bool ReleasePending(MeshPreviewControl control, Scene3DShaderFrame? frame) =>
        (bool)typeof(MeshPreviewControl).GetMethod("TryReleasePendingSceneShaderTextures", PrivateInstance)!
            .Invoke(control, [frame])!;

    private sealed class Bindings(OpenGlOffscreenContext context) : IBindingsContext
    {
        public IntPtr GetProcAddress(string procName) => context.GetProcAddress(procName);
    }
}
