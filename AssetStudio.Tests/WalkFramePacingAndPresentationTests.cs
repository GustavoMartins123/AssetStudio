#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class WalkFramePacingAndPresentationTests
{
    private sealed class FakeImportedImage : IImportedGpuResource
    {
        private readonly TaskCompletionSource? _disposeGate;

        public FakeImportedImage(TaskCompletionSource? disposeGate = null)
        {
            _disposeGate = disposeGate;
        }

        public Task ImportCompleted { get; } = Task.CompletedTask;
        public bool DisposeStarted { get; private set; }
        public bool IsDisposed { get; private set; }
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeStarted = true;
            DisposeCount++;
            if (_disposeGate == null || _disposeGate.Task.IsCompleted)
            {
                IsDisposed = true;
                return ValueTask.CompletedTask;
            }

            return new ValueTask(CompleteAsync(_disposeGate.Task));
        }

        private async Task CompleteAsync(Task gate)
        {
            await gate.ConfigureAwait(false);
            IsDisposed = true;
        }
    }

    private sealed class FakeImportedSemaphore : IImportedGpuResource
    {
        private readonly TaskCompletionSource? _disposeGate;

        public FakeImportedSemaphore(TaskCompletionSource? disposeGate = null)
        {
            _disposeGate = disposeGate;
        }

        public Task ImportCompleted { get; } = Task.CompletedTask;
        public bool DisposeStarted { get; private set; }
        public bool IsDisposed { get; private set; }
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeStarted = true;
            DisposeCount++;
            if (_disposeGate == null || _disposeGate.Task.IsCompleted)
            {
                IsDisposed = true;
                return ValueTask.CompletedTask;
            }

            return new ValueTask(CompleteAsync(_disposeGate.Task));
        }

        private async Task CompleteAsync(Task gate)
        {
            await gate.ConfigureAwait(false);
            IsDisposed = true;
        }
    }

    private sealed class FakeVulkanCompositionBackend : IVulkanCompositionBackend
    {
        public bool IsReady { get; set; } = true;
        public int ImportImageCalls { get; private set; }
        public int ImportSemaphoreCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public int SetVisualSizeCalls { get; private set; }
        public int SetVisualBoundsCalls { get; private set; }
        public double LastOffsetX { get; private set; }
        public double LastOffsetY { get; private set; }
        public double LastWidth { get; private set; }
        public double LastHeight { get; private set; }
        public int SetVisualOpacityCalls { get; private set; }
        public float LastOpacity { get; private set; } = float.NaN;
        public bool FailNextUpdate { get; set; }
        public TaskCompletionSource? NextUpdateGate { get; set; }
        public TaskCompletionSource? NextDisposeGate { get; set; }
        public List<FakeImportedImage> ImportedImages { get; } = new();
        public List<FakeImportedSemaphore> ImportedSemaphores { get; } = new();

        public IImportedGpuResource ImportImage(
            IPlatformHandle handle,
            PlatformGraphicsExternalImageProperties properties)
        {
            ImportImageCalls++;
            var img = new FakeImportedImage(NextDisposeGate);
            ImportedImages.Add(img);
            return img;
        }

        public IImportedGpuResource ImportSemaphore(IPlatformHandle handle)
        {
            ImportSemaphoreCalls++;
            var sem = new FakeImportedSemaphore(NextDisposeGate);
            ImportedSemaphores.Add(sem);
            return sem;
        }

        public Task UpdateWithSemaphoresAsync(
            IImportedGpuResource image,
            IImportedGpuResource waitForImageSubmittedSemaphore,
            IImportedGpuResource signalImagePresentedSemaphore)
        {
            UpdateCalls++;
            if (FailNextUpdate)
            {
                FailNextUpdate = false;
                return Task.FromException(new InvalidOperationException("Simulated present failure."));
            }
            if (NextUpdateGate is { } gate)
            {
                NextUpdateGate = null;
                return gate.Task;
            }
            return Task.CompletedTask;
        }

        public void SetVisualSize(double width, double height) => SetVisualBounds(0, 0, width, height);

        public void SetVisualBounds(double offsetX, double offsetY, double width, double height)
        {
            SetVisualSizeCalls++;
            SetVisualBoundsCalls++;
            LastOffsetX = offsetX;
            LastOffsetY = offsetY;
            LastWidth = width;
            LastHeight = height;
        }

        public void SetVisualOpacity(float opacity)
        {
            SetVisualOpacityCalls++;
            LastOpacity = opacity;
        }
        public void DisposeSurface() => IsReady = false;
    }

    private sealed class FakeD3D11PreviewBackend : ID3D11PreviewSurfaceBackend
    {
        public bool IsReady { get; set; } = true;
        public int ImportImageCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public int SetVisualSizeCalls { get; private set; }
        public int SetVisualBoundsCalls { get; private set; }
        public double LastOffsetX { get; private set; }
        public double LastOffsetY { get; private set; }
        public double LastWidth { get; private set; }
        public double LastHeight { get; private set; }
        public int SetVisualOpacityCalls { get; private set; }
        public float LastOpacity { get; private set; } = float.NaN;
        public TaskCompletionSource? NextUpdateGate { get; set; }
        public TaskCompletionSource? NextDisposeGate { get; set; }
        public List<FakeImportedImage> ImportedImages { get; } = new();

        public IImportedGpuResource ImportImage(
            IPlatformHandle handle,
            PlatformGraphicsExternalImageProperties properties)
        {
            ImportImageCalls++;
            var img = new FakeImportedImage(NextDisposeGate);
            ImportedImages.Add(img);
            return img;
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

        public void SetVisualSize(double width, double height) => SetVisualBounds(0, 0, width, height);

        public void SetVisualBounds(double offsetX, double offsetY, double width, double height)
        {
            SetVisualSizeCalls++;
            SetVisualBoundsCalls++;
            LastOffsetX = offsetX;
            LastOffsetY = offsetY;
            LastWidth = width;
            LastHeight = height;
        }

        public void SetVisualOpacity(float opacity)
        {
            SetVisualOpacityCalls++;
            LastOpacity = opacity;
        }
        public void DisposeSurface() => IsReady = false;
    }

    [Fact]
    public async Task RetiringSharedImage_OnlyLastBackendCanInitializeAfterDelayedRetirement()
    {
        var transitions = new SceneSurfaceTransition();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = transitions.Retire(gate.Task);
        var first = transitions.WaitAsync(ShaderPreviewBackendKind.Direct3D11).AsTask();
        var intervening = transitions.WaitAsync(ShaderPreviewBackendKind.Vulkan).AsTask();
        var final = transitions.WaitAsync(ShaderPreviewBackendKind.Direct3D11).AsTask();
        var duplicate = transitions.WaitAsync(ShaderPreviewBackendKind.Direct3D11).AsTask();
        Assert.False(final.IsCompleted);
        gate.SetResult();
        await release;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => intervening);
        await Task.WhenAll(final, duplicate);
        var failed = transitions.Retire(Task.FromException(new InvalidOperationException()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transitions.WaitAsync(ShaderPreviewBackendKind.Vulkan).AsTask());
        await transitions.WaitAsync(ShaderPreviewBackendKind.Direct3D11);
    }

    [Fact]
    public async Task RetiringSharedImage_SubmittedFrameRemainsVisibleWhenNewerFramesAreQueued()
    {
        var backend = new FakeD3D11PreviewBackend();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextUpdateGate = gate;
        await using var surface = new PreviewGpuSurface(backend, () => (640, 480));
        bool superseded = false;
        var submitted = surface.PresentSharedHandleAsync((nint)123, 640, 480, isSuperseded: () => superseded);
        Assert.Equal(1, backend.UpdateCalls);
        superseded = true;
        gate.SetResult();
        Assert.True(await submitted);
        Assert.Equal(1f, backend.LastOpacity);
        Assert.False(await surface.PresentSharedHandleAsync((nint)123, 640, 480, isSuperseded: () => superseded));
        Assert.Equal(1, backend.UpdateCalls);
    }

    [Fact]
    public async Task RetiringSharedImage_DrainsInFlightPresentsBeforeDetachingDevice()
    {
        var backend = new FakeD3D11PreviewBackend();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextUpdateGate = gate;
        var surface = new PreviewGpuSurface(backend, () => (640, 480));
        var pending = surface.PresentSharedHandleAsync((nint)123, 640, 480);
        var release = surface.DisposeAsync().AsTask();
        Assert.False(release.IsCompleted);
        Assert.False(Assert.Single(backend.ImportedImages).DisposeStarted);
        gate.SetResult();
        Assert.False(await pending);
        await release;
        Assert.Equal(1, Assert.Single(backend.ImportedImages).DisposeCount);
        Assert.False(backend.IsReady);
        Assert.Equal(0, surface.CachedSlotCount);
    }

    [Fact]
    public async Task RetiringSharedImages_ObservesFailureAndStillDrainsEveryImport()
    {
        var owner = new CompositionResourceRetirement();
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeImportedImage(fail);
        var second = new FakeImportedImage(wait);
        owner.Retire(first);
        owner.Retire(second);
        var drain = owner.DrainAsync();
        fail.SetException(new InvalidOperationException("import lost"));
        Assert.False(drain.IsCompleted);
        wait.SetResult();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => drain);
        Assert.IsType<InvalidOperationException>(Assert.Single(failure.InnerExceptions));
        await owner.DrainAsync();
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    private static PreviewZeroCopyExportInfo MakeFakeExportInfo(long generationId, int width, int height, int slot) =>
        new(
            HandleType: PreviewZeroCopyHandleType.VulkanOpaqueWin32,
            MemoryHandle: (nint)(0x10000 + slot * 0x100 + generationId),
            AllocationSize: (ulong)width * (ulong)height * 4UL,
            Width: width,
            Height: height,
            Format: PreviewTextureFormat.Rgba8Unorm,
            DedicatedAllocation: true,
            LinearTiling: false,
            HasReadySemaphore: true,
            ReadySemaphoreHandle: (nint)(0x20000 + slot * 0x100 + generationId),
            HasCompleteSemaphore: true,
            CompleteSemaphoreHandle: (nint)(0x30000 + slot * 0x100 + generationId),
            MemoryOffset: 0UL,
            RowPitchBytes: (uint)(width * 4),
            GenerationId: generationId);

    private static VulkanZeroCopyFramePacket MakeFakePacket(long generationId, int slot, int width, int height, long seq) =>
        new(
            GenerationId: generationId,
            SlotIndex: slot,
            Width: width,
            Height: height,
            Format: PreviewTextureFormat.Rgba8Unorm,
            IsZeroCopy: true,
            UsesExternalSemaphores: true,
            VulkanTexture: default,
            FallbackRgbaPixels: null,
            FallbackReason: null,
            GpuToCpuBytesCopiedThisFrame: 0,
            FrameSequence: seq);

    [Fact]
    public async Task VulkanCompositionSurface_PerSlotCache_AvoidsPerFrameReimportsAcrossTripleBufferAndResize()
    {
        double width = 1280;
        double height = 720;
        var backend = new FakeVulkanCompositionBackend();
        await using var surface = new VulkanCompositionSurface(backend, () => (width, height));

        int exportCalls = 0;
        int completedSignaled = 0;
        Task<(bool, PreviewZeroCopyExportInfo)> Export(VulkanZeroCopyFramePacket pkt)
        {
            exportCalls++;
            return Task.FromResult((true, MakeFakeExportInfo(pkt.GenerationId, pkt.Width, pkt.Height, pkt.SlotIndex)));
        }

        Task Complete(VulkanZeroCopyFramePacket _, bool signaled)
        {
            if (signaled) completedSignaled++;
            return Task.CompletedTask;
        }

        // Present 12 frames rotating across 3 slots (0, 1, 2, 0, 1, 2, ...).
        // Each slot must be exported and imported EXACTLY ONCE (3 total instead of 12).
        for (int frame = 0; frame < 12; frame++)
        {
            int slot = frame % 3;
            long gen = 100 + slot;
            await surface.PresentAsync(MakeFakePacket(gen, slot, 1280, 720, frame + 1), Export, Complete);
        }

        Assert.Equal(3, exportCalls);
        Assert.Equal(3, backend.ImportImageCalls);
        Assert.Equal(6, backend.ImportSemaphoreCalls);
        Assert.Equal(12, backend.UpdateCalls);
        Assert.Equal(12, completedSignaled);
        Assert.Equal(3, surface.CachedSlotCount);
        Assert.Equal(1, backend.SetVisualSizeCalls);
        Assert.Equal(1, backend.SetVisualOpacityCalls);
        Assert.All(backend.ImportedImages, img => Assert.False(img.IsDisposed));
        Assert.All(backend.ImportedSemaphores, sem => Assert.False(sem.IsDisposed));

        // Dynamic >3 slot growth works seamlessly without throwing or invalidating existing slots.
        await surface.PresentAsync(MakeFakePacket(103, slot: 3, 1280, 720, 13), Export, Complete);
        Assert.Equal(4, exportCalls);
        Assert.Equal(4, surface.CachedSlotCount);

        // Resize evicts all mismatched-dimension slots immediately and imports the new dimensions cleanly.
        width = 1920;
        height = 1080;
        await surface.PresentAsync(MakeFakePacket(200, slot: 0, 1920, 1080, 14), Export, Complete);
        Assert.Equal(5, exportCalls);
        Assert.Equal(1, surface.CachedSlotCount);
        Assert.Equal(2, backend.SetVisualSizeCalls);
        for (int i = 0; i < 4; i++)
        {
            Assert.True(backend.ImportedImages[i].IsDisposed);
        }
        Assert.False(backend.ImportedImages[4].IsDisposed);

        // Faulted present evicts only that slot so next frame re-imports cleanly.
        backend.FailNextUpdate = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            surface.PresentAsync(MakeFakePacket(200, slot: 0, 1920, 1080, 15), Export, Complete));
        Assert.True(backend.ImportedImages[4].IsDisposed);
        Assert.Equal(0, surface.CachedSlotCount);

        await surface.PresentAsync(MakeFakePacket(200, slot: 0, 1920, 1080, 16), Export, Complete);
        Assert.Equal(6, exportCalls);
        Assert.Equal(1, surface.CachedSlotCount);

        await surface.DisposeAsync();
        Assert.All(backend.ImportedImages, img => Assert.True(img.IsDisposed));
        Assert.All(backend.ImportedSemaphores, sem => Assert.True(sem.IsDisposed));
    }

    [Fact]
    public async Task PreviewGpuSurface_TripleBufferedSlotCache_GrowsDynamicallyAndSkipsRedundantVisualWrites()
    {
        double width = 1280;
        double height = 720;
        var backend = new FakeD3D11PreviewBackend();
        await using var surface = new PreviewGpuSurface(backend, () => (width, height));

        Assert.Equal(3, surface.SlotCapacity);

        // Rotate across 3 slots for 9 frames: only 3 imports, 1 visual size write, 1 visual opacity write.
        for (int frame = 0; frame < 9; frame++)
        {
            int slot = frame % 3;
            await surface.PresentSharedHandleAsync((nint)(0x5000 + slot), 1280, 720, slot);
        }

        Assert.Equal(3, backend.ImportImageCalls);
        Assert.Equal(9, backend.UpdateCalls);
        Assert.Equal(3, surface.CachedSlotCount);
        Assert.Equal(1, backend.SetVisualSizeCalls);
        Assert.Equal(1, backend.SetVisualOpacityCalls);

        // Dynamically grow to slot index 4.
        await surface.PresentSharedHandleAsync((nint)0x5004, 1280, 720, slot: 4);
        Assert.Equal(5, surface.SlotCapacity);
        Assert.Equal(4, surface.CachedSlotCount);
        Assert.Equal(4, backend.ImportImageCalls);

        // Resize evicts stale dimensions and updates visual size once.
        width = 1600;
        height = 900;
        await surface.PresentSharedHandleAsync((nint)0x6000, 1600, 900, slot: 0);
        Assert.Equal(5, backend.ImportImageCalls);
        Assert.Equal(1, surface.CachedSlotCount);
        Assert.Equal(2, backend.SetVisualSizeCalls);
        for (int i = 0; i < 4; i++)
        {
            Assert.True(backend.ImportedImages[i].IsDisposed);
        }

        await surface.DisposeAsync();
        Assert.All(backend.ImportedImages, img => Assert.True(img.IsDisposed));
    }

    [Fact]
    public void WalkController_ComputeCameraPoseCache_HitsOnRepeatCallsAndInvalidatesOnEveryMutator()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        builder.AddBoxCollider(new NVector3(0f, -0.5f, 0f), new NVector3(20f, 0.5f, 20f), NMatrix.Identity, 0, true, false, 0);
        builder.AddBoxCollider(new NVector3(0f, 2f, -2.5f), new NVector3(10f, 2f, 0.25f), NMatrix.Identity, 0, true, false, 1);
        using var index = builder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new NVector3(0f, 0f, 0f), yawRadians: 0f, pitchRadians: 0f);

        walk.ComputeCameraPose(index, filter, out var eye1, out var target1, out var fwd1);
        Assert.Equal(1L, walk.CameraPoseCacheMisses);
        Assert.Equal(0L, walk.CameraPoseCacheHits);

        // Repeated queries within the same frame hit O(1) cache with zero extra raycasts.
        for (int i = 0; i < 5; i++)
        {
            walk.ComputeCameraPose(index, filter, out var eyeR, out var targetR, out var fwdR);
            Assert.Equal(eye1, eyeR);
            Assert.Equal(target1, targetR);
            Assert.Equal(fwd1, fwdR);
        }
        Assert.Equal(1L, walk.CameraPoseCacheMisses);
        Assert.Equal(5L, walk.CameraPoseCacheHits);

        // RotateLook invalidates cache.
        walk.RotateLook(0.25f, -0.05f);
        walk.ComputeCameraPose(index, filter, out var eye2, out _, out _);
        Assert.Equal(2L, walk.CameraPoseCacheMisses);
        Assert.NotEqual(eye1, eye2);

        // AdjustThirdPersonDistance invalidates cache (zoom in past the wall so eye moves closer).
        walk.Config.ThirdPersonDistance = 2.0f;
        walk.ComputeCameraPose(index, filter, out var eye2b, out _, out _);
        long missesBeforeWheel = walk.CameraPoseCacheMisses;
        walk.AdjustThirdPersonDistance(1.0f);
        walk.ComputeCameraPose(index, filter, out var eye3, out _, out _);
        Assert.Equal(missesBeforeWheel + 1, walk.CameraPoseCacheMisses);
        Assert.NotEqual(eye2b, eye3);

        // Step invalidates cache.
        long missesBeforeStep = walk.CameraPoseCacheMisses;
        var fwdInput = new WalkInputState(1f, 0f);
        walk.Step(index, in fwdInput, 1f / 60f, filter);
        walk.ComputeCameraPose(index, filter, out _, out _, out _);
        Assert.Equal(missesBeforeStep + 1, walk.CameraPoseCacheMisses);

        // Switching 3rd-person <-> 1st-person invalidates cache.
        long missesBeforePerspective = walk.CameraPoseCacheMisses;
        walk.IsThirdPerson = false;
        walk.ComputeCameraPose(index, filter, out var fpEye, out _, out _);
        Assert.Equal(missesBeforePerspective + 1, walk.CameraPoseCacheMisses);
        Assert.NotEqual(eye3, fpEye);

        // Changing query filter invalidates cache.
        long missesBeforeFilter = walk.CameraPoseCacheMisses;
        walk.ComputeCameraPose(index, ColliderQueryFilter.All, out _, out _, out _);
        Assert.Equal(missesBeforeFilter + 1, walk.CameraPoseCacheMisses);

        // Direct Config.ThirdPersonDistance mutation invalidates cache cleanly.
        walk.IsThirdPerson = true;
        walk.ComputeCameraPose(index, filter, out _, out _, out _);
        long missesBeforeConfig = walk.CameraPoseCacheMisses;
        walk.Config.ThirdPersonDistance = 1.5f;
        walk.ComputeCameraPose(index, filter, out _, out _, out _);
        Assert.Equal(missesBeforeConfig + 1, walk.CameraPoseCacheMisses);
    }

    [Fact]
    public void WalkCharacterAnimator_PelvisSubtreeShiftMatchesFullHierarchyRebuild_AndGlUniformsAreLazyBitExact()
    {
        string? glbPath = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
        Assert.False(string.IsNullOrWhiteSpace(glbPath));
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath!);
        asset.ReleaseCpuGeometryAndImageData();

        // 28-degree lateral slope guarantees nonzero pelvis drop + Foot IK + turn lean simultaneously.
        using var rampBuilder = new Scene3DColliderIndexBuilder(4);
        float slopeRad = 28f * (MathF.PI / 180f);
        var rampMat = NMatrix.CreateRotationZ(slopeRad) * NMatrix.CreateTranslation(new NVector3(0f, -0.5f / MathF.Cos(slopeRad), 0f));
        rampBuilder.AddBoxCollider(NVector3.Zero, new NVector3(10f, 0.5f, 10f), rampMat, 0, true, false, 0);
        using var rampIndex = rampBuilder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
        var motion = new WalkCharacterMotionInput(
            horizontalSpeed: 3.2f,
            verticalSpeed: 0f,
            isGrounded: true,
            isSprinting: false,
            hasMoveIntent: true,
            justJumped: false,
            justLanded: false,
            isOnTooSteepSlope: false,
            slopeLimitCos: 0.5735f,
            avatarWorldMatrix: NMatrix.Identity,
            turnAngularVelocity: 2.5f);

        for (int i = 0; i < 45; i++)
        {
            animator.Update(1f / 60f, in motion, rampIndex, filter);
        }

        // Confirm pelvis offset and turn lean are both nonzero so the optimized path actually ran.
        Assert.True(MathF.Abs(animator.LastIkTelemetry.PelvisOffsetY) > 0.01f);
        Assert.True(MathF.Abs(animator.CurrentTurnLeanRadians) > 0.01f);

        // Before reading GlSkinMatrixFloats, lazy packing must remain deferred (zero wasted work on DX11/Vulkan).
        Assert.True(animator.AreGlUniformsDirty);

        var glFloats = animator.GlSkinMatrixFloats;
        Assert.False(animator.AreGlUniformsDirty);
        var skins = animator.SkinMatrices;
        for (int j = 0; j < asset.JointCount; j++)
        {
            var m = skins[j];
            int o = j * 16;
            Assert.Equal(m.M11, glFloats[o + 0]);
            Assert.Equal(m.M12, glFloats[o + 1]);
            Assert.Equal(m.M13, glFloats[o + 2]);
            Assert.Equal(m.M14, glFloats[o + 3]);
            Assert.Equal(m.M21, glFloats[o + 4]);
            Assert.Equal(m.M22, glFloats[o + 5]);
            Assert.Equal(m.M23, glFloats[o + 6]);
            Assert.Equal(m.M24, glFloats[o + 7]);
            Assert.Equal(m.M31, glFloats[o + 8]);
            Assert.Equal(m.M32, glFloats[o + 9]);
            Assert.Equal(m.M33, glFloats[o + 10]);
            Assert.Equal(m.M34, glFloats[o + 11]);
            Assert.Equal(m.M41, glFloats[o + 12]);
            Assert.Equal(m.M42, glFloats[o + 13]);
            Assert.Equal(m.M43, glFloats[o + 14]);
            Assert.Equal(m.M44, glFloats[o + 15]);
        }

        // Cross-check world matrices of all non-IK upper-body/root joints against a full BuildHierarchyFromLocalTrs
        // using the exact post-shift _curPos/_curRot/_curScale buffers.
        var curPosField = typeof(Scene3DWalkCharacterAnimator).GetField("_curPos", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var curRotField = typeof(Scene3DWalkCharacterAnimator).GetField("_curRot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var curScaleField = typeof(Scene3DWalkCharacterAnimator).GetField("_curScale", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var worldField = typeof(Scene3DWalkCharacterAnimator).GetField("_worldMats", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var buildMethod = typeof(Scene3DWalkCharacterAnimator).GetMethod("BuildHierarchyFromLocalTrs", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var rig = asset.HumanoidRig;
        var legJoints = new HashSet<int>
        {
            rig.LeftThighJoint, rig.LeftShinJoint, rig.LeftFootJoint, rig.LeftToeJoint,
            rig.RightThighJoint, rig.RightShinJoint, rig.RightFootJoint, rig.RightToeJoint
        };
        var optimizedWorlds = ((NMatrix[])worldField.GetValue(animator)!).AsSpan().ToArray();

        // Rebuild full hierarchy from the shifted TRS arrays and compare every non-leg joint bit-close (<= 1e-5).
        _ = curPosField.GetValue(animator);
        _ = curRotField.GetValue(animator);
        _ = curScaleField.GetValue(animator);
        buildMethod.Invoke(animator, [animator.CurrentTurnLeanRadians]);
        var rebuiltWorlds = (NMatrix[])worldField.GetValue(animator)!;

        for (int j = 0; j < asset.JointCount; j++)
        {
            if (legJoints.Contains(j))
                continue;
            AssertMatricesClose(rebuiltWorlds[j], optimizedWorlds[j], 1e-5f);
        }
    }

    [Fact]
    public async Task Scene3DShaderViewWorker_YieldsStreamingUploadsDuringInteractiveMotion()
    {
        using var startedFirstUpload = new ManualResetEventSlim(false);
        using var releaseFirstUpload = new ManualResetEventSlim(false);
        int executedUploadsBeforeRender = 0;
        int executedUploadsTotal = 0;
        int renderSawUploads = -1;

        using var worker = new Scene3DShaderViewWorker(
            rendererFactory: () => null!,
            uploadBudgetMs: 250.0);

        // Hold worker in an initial upload so we can queue many uploads + a pending interactive render deterministically.
        var blockerUpload = worker.EnqueueUploadAsync(_ =>
        {
            startedFirstUpload.Set();
            releaseFirstUpload.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Increment(ref executedUploadsTotal);
            return true;
        });
        Assert.True(startedFirstUpload.Wait(TimeSpan.FromSeconds(5)));

        var queuedUploads = new List<Task<bool>>();
        for (int i = 0; i < 8; i++)
        {
            queuedUploads.Add(worker.EnqueueUploadAsync(_ =>
            {
                Thread.Sleep(5);
                Interlocked.Increment(ref executedUploadsTotal);
                return true;
            }));
        }

        // Mark interactive walk/camera motion active and schedule a render.
        worker.NotifyInteractiveMotion();
        Assert.True(worker.IsInteractiveMotionActive);

        var renderTask = worker.ScheduleRender((_, _) =>
        {
            renderSawUploads = Volatile.Read(ref executedUploadsTotal);
            return 42;
        });

        releaseFirstUpload.Set();
        int result = await renderTask.WaitAsync(TimeSpan.FromSeconds(5));
        await blockerUpload.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(queuedUploads).WaitAsync(TimeSpan.FromSeconds(5));

        executedUploadsBeforeRender = renderSawUploads;
        Assert.Equal(42, result);
        // Because interactive motion is active, DrainUploadBurst MUST yield immediately after the in-flight upload
        // instead of burning through the 250ms budget of 8 queued streaming uploads!
        Assert.Equal(1, executedUploadsBeforeRender);
        Assert.Equal(9, executedUploadsTotal);
    }

    [Fact]
    public void MeshPreviewControl_No12MsSwallowOnCameraMove_AndOverlayGatingMatchesActiveContent()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "Floor",
            IsActive = true,
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-2f, -0.1f, -2f),
            WorldMax = new NVector3(2f, 0.1f, 2f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "PacingTest",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "Floor", LocalMin = new NVector3(-2f, -0.1f, -2f), LocalMax = new NVector3(2f, 0.1f, 2f) }],
            Items = [item],
            BoundsMin = new NVector3(-2f, -0.1f, -2f),
            BoundsMax = new NVector3(2f, 0.1f, 2f),
            FocusBoundsMin = new NVector3(-2f, -0.1f, -2f),
            FocusBoundsMax = new NVector3(2f, 0.1f, 2f),
            RendererItemCount = 1
        };
        vm.LoadSnapshot(snapshot);

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MeshPreviewControl).GetField("isScene3DMode", privateInstance)!.SetValue(control, true);
        typeof(MeshPreviewControl).GetField("activeSceneSnapshot", privateInstance)!.SetValue(control, snapshot);
        typeof(MeshPreviewControl).GetField("activeSceneViewModel", privateInstance)!.SetValue(control, vm);
        control.NativeScenePresentationActive = true;

        // 1. Rapid consecutive NotifySceneCameraMoved calls (e.g. mouse-look followed 1ms later by walk step)
        //    must NEVER be swallowed by a 12ms throttle gate!
        int liveNotifications = 0;
        control.SceneShaderLiveUpdateRequested += () => liveNotifications++;
        var notifyMoved = typeof(MeshPreviewControl).GetMethod(
            "NotifySceneCameraMoved",
            privateInstance)!;
        notifyMoved.Invoke(control, [true, false]);
        notifyMoved.Invoke(control, [false, false]);
        notifyMoved.Invoke(control, [false, false]);
        Assert.Equal(3, liveNotifications);

        // 2. Overlay content gating: empty in normal native scene (no selection, no gizmo, no spatial overlays, native walk avatar).
        Assert.False(control.HasActiveSceneOverlayContent());

        // Selection enables overlay content; clearing disables it again.
        var selectedField = typeof(MeshPreviewControl).GetField("scene3DSelectedItemIndex", privateInstance)!;
        selectedField.SetValue(control, 0);
        Assert.True(control.HasActiveSceneOverlayContent());
        selectedField.SetValue(control, -1);
        Assert.False(control.HasActiveSceneOverlayContent());

        // Spatial overlay toggle enables overlay content.
        vm.ShowColliders = true;
        Assert.True(control.HasActiveSceneOverlayContent());
        vm.ShowColliders = false;
        Assert.False(control.HasActiveSceneOverlayContent());

        // Walk mode with native GPU avatar keeps overlay empty (zero per-frame Skia overlay redraw!).
        vm.IsWalkModeEnabled = true;
        Assert.True(control.IsWalkModeActive);
        if (control.UsesNativeWalkAvatar)
        {
            Assert.False(control.HasActiveSceneOverlayContent());
        }

        // First-person walk mode never draws a 3rd-person CPU avatar overlay.
        control.WalkController.IsThirdPerson = false;
        Assert.False(control.HasActiveSceneOverlayContent());

        // Switching back to 3rd-person with shader view OFF falls back to overlay avatar cleanly.
        control.WalkController.IsThirdPerson = true;
        vm.UseOriginalShaders = false;
        Assert.False(control.UsesNativeWalkAvatar);
        Assert.True(control.HasActiveSceneOverlayContent());
    }

    [Fact]
    public void FirstPersonWalkMode_OverlaySnapshotNeverIncludesWalkAvatarEvenWithSelectedItem()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "RoomFloor",
            IsActive = true,
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-4f, -0.1f, -4f),
            WorldMax = new NVector3(4f, 0.1f, 4f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "FirstPersonOverlayTest",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "RoomFloor", LocalMin = new NVector3(-4f, -0.1f, -4f), LocalMax = new NVector3(4f, 0.1f, 4f) }],
            Items = [item],
            BoundsMin = new NVector3(-4f, -0.1f, -4f),
            BoundsMax = new NVector3(4f, 2.0f, 4f),
            FocusBoundsMin = new NVector3(-4f, -0.1f, -4f),
            FocusBoundsMax = new NVector3(4f, 2.0f, 4f),
            RendererItemCount = 1
        };
        vm.LoadSnapshot(snapshot);
        vm.IsWalkModeEnabled = true;
        vm.IsThirdPersonWalkCamera = false;

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MeshPreviewControl).GetField("isScene3DMode", privateInstance)!.SetValue(control, true);
        typeof(MeshPreviewControl).GetField("activeSceneSnapshot", privateInstance)!.SetValue(control, snapshot);
        typeof(MeshPreviewControl).GetField("activeSceneViewModel", privateInstance)!.SetValue(control, vm);
        typeof(MeshPreviewControl).GetField("scene3DSelectedItemIndex", privateInstance)!.SetValue(control, 0);
        control.NativeScenePresentationActive = true;
        control.WalkController.IsThirdPerson = false;

        Assert.True(control.IsWalkModeActive);
        Assert.False(control.UsesNativeWalkAvatar);
        Assert.True(control.HasActiveSceneOverlayContent());

        var overlay = control.CaptureScene3DOverlaySnapshot(NMatrix.Identity, NVector3.Zero);
        Assert.False(overlay.IncludesWalkAvatar);
        Assert.Empty(overlay.Triangles);
        Assert.Equal(12, overlay.Lines.Count); // Selection AABB wireframe still renders cleanly.

        // Even in OpenGL mode (!NativeScenePresentationActive) in 3rd-person, CPU Skia overlay must never double-draw WalkAvatar.
        control.WalkController.IsThirdPerson = true;
        control.NativeScenePresentationActive = false;
        var glOverlay = control.CaptureScene3DOverlaySnapshot(NMatrix.Identity, NVector3.Zero);
        Assert.False(glOverlay.IncludesWalkAvatar);
        Assert.Empty(glOverlay.Triangles);
    }

    [Fact]
    public void WalkNavigationLoop_HostAndControlRafWithin2Ms_StepsPhysicsOnlyOnce()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var floorItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "Ground",
            IsActive = true,
            IsCollider = true,
            ColliderKind = AssetStudio.ColliderKind.Box,
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-20f, -1f, -20f),
            WorldMax = new NVector3(20f, 0f, 20f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "SingleStepTest",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "Ground", LocalMin = new NVector3(-20f, -1f, -20f), LocalMax = new NVector3(20f, 0f, 20f) }],
            Items = [floorItem],
            BoundsMin = new NVector3(-20f, -1f, -20f),
            BoundsMax = new NVector3(20f, 4f, 20f),
            FocusBoundsMin = new NVector3(-20f, -1f, -20f),
            FocusBoundsMax = new NVector3(20f, 4f, 20f),
            RendererItemCount = 0,
            ColliderItemCount = 1
        };
        vm.LoadSnapshot(snapshot);
        vm.IsWalkModeEnabled = true;
        vm.UseVisualMeshColliders = false;
        vm.IsThirdPersonWalkCamera = false;

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MeshPreviewControl).GetField("isScene3DMode", privateInstance)!.SetValue(control, true);
        typeof(MeshPreviewControl).GetField("activeSceneSnapshot", privateInstance)!.SetValue(control, snapshot);
        typeof(MeshPreviewControl).GetField("activeSceneViewModel", privateInstance)!.SetValue(control, vm);
        control.SyncScene3DSettingsFromViewModel();
        control.WalkController.IsThirdPerson = false;
        control.WalkController.Teleport(new NVector3(0f, 0.02f, 0f), yawRadians: 0f, pitchRadians: 0f);

        var pressedKeys = (HashSet<global::Avalonia.Input.Key>)typeof(MeshPreviewControl).GetField("pressedFlyKeys", privateInstance)!.GetValue(control)!;
        pressedKeys.Add(global::Avalonia.Input.Key.W);

        var ensureMethod = typeof(MeshPreviewControl).GetMethod("EnsureSceneFlyTimerRunning", privateInstance)!;
        var stepMethod = typeof(MeshPreviewControl).GetMethod("StepSceneFlyFrame", privateInstance)!;
        var lastTickField = typeof(MeshPreviewControl).GetField("sceneFlyLastTickTimestamp", privateInstance)!;
        var lastSteppedField = typeof(MeshPreviewControl).GetField("sceneFlyLastSteppedTimestamp", privateInstance)!;

        ensureMethod.Invoke(control, null);
        // Simulate 16.6ms elapsed since loop start.
        long sixteenMsTicks = (long)(0.0166 * Stopwatch.Frequency);
        lastTickField.SetValue(control, Stopwatch.GetTimestamp() - sixteenMsTicks);

        int liveUpdates = 0;
        control.SceneShaderLiveUpdateRequested += () => liveUpdates++;

        // 1. Host RAF fires first (invokedFromHost: true), followed immediately (< 2ms) by control RAF (invokedFromHost: false).
        control.StepActiveNavigationFrameFromHost();
        var posAfterHost = control.WalkController.FeetPosition;
        Assert.True(posAfterHost.Z > 0f, "First host VSync step must advance walk physics.");
        Assert.Equal(0, liveUpdates); // Host defers live update to its own TickScene3DShaderView.

        stepMethod.Invoke(control, [false]);
        Assert.Equal(posAfterHost, control.WalkController.FeetPosition);
        Assert.Equal(0, liveUpdates); // Duplicate control RAF tick within < 2ms MUST be skipped!

        // 2. Simulate next VSync 16.6ms later, now control RAF fires first and host RAF follows immediately (< 2ms).
        long prevTick = Stopwatch.GetTimestamp() - sixteenMsTicks;
        lastTickField.SetValue(control, prevTick);
        lastSteppedField.SetValue(control, prevTick);

        stepMethod.Invoke(control, [false]);
        var posAfterControl = control.WalkController.FeetPosition;
        Assert.True(posAfterControl.Z > posAfterHost.Z, "Control RAF on next VSync must advance walk physics.");
        Assert.Equal(1, liveUpdates);

        control.StepActiveNavigationFrameFromHost();
        Assert.Equal(posAfterControl, control.WalkController.FeetPosition);
    }

    [Fact]
    public async Task PreviewGpuSurface_PreservesPresentedAspectAcrossResize_AndDisposesStaleSlotsNonBlocking()
    {
        double hostW = 1280;
        double hostH = 720;
        var backend = new FakeD3D11PreviewBackend();
        await using var surface = new PreviewGpuSurface(backend, () => (hostW, hostH));

        // Present 1280x720 settled frame (16:9).
        var slowDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextDisposeGate = slowDisposeGate;
        await surface.PresentSharedHandleAsync((nint)0x7000, 1280, 720, slot: 0);
        await surface.PresentSharedHandleAsync((nint)0x7001, 1280, 720, slot: 1);
        Assert.Equal(0.0, backend.LastOffsetX);
        Assert.Equal(0.0, backend.LastOffsetY);
        Assert.Equal(1280.0, backend.LastWidth);
        Assert.Equal(720.0, backend.LastHeight);
        int writesBeforeDrag = backend.SetVisualBoundsCalls;

        // Drag host wider (1600x720) BEFORE new frame renders:
        // uniform contain keeps exact 16:9 (1280x720) with zero stretching.
        hostW = 1600;
        hostH = 720;
        surface.Resize();
        Assert.Equal(1280.0, backend.LastWidth);
        Assert.Equal(720.0, backend.LastHeight);
        Assert.Equal(writesBeforeDrag, backend.SetVisualBoundsCalls);

        // Shrink host to 800x600 (4:3) BEFORE new frame renders:
        // uniform contain scales to 800x450 preserving exact 16:9 aspect ratio with zero stretch or overflow.
        hostW = 800;
        hostH = 600;
        surface.Resize();
        Assert.Equal(800.0, backend.LastWidth, precision: 4);
        Assert.Equal(450.0, backend.LastHeight, precision: 4);
        Assert.Equal(16.0 / 9.0, backend.LastWidth / backend.LastHeight, precision: 4);

        // Present matching 800x600 frame while old 1280x720 slots have slow async DisposeAsync:
        // PresentSharedHandleAsync MUST return immediately without blocking on stale disposal!
        backend.NextDisposeGate = null;
        var presentTask = surface.PresentSharedHandleAsync((nint)0x8000, 800, 600, slot: 0);
        await presentTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(800.0, backend.LastWidth);
        Assert.Equal(600.0, backend.LastHeight);
        Assert.Equal(0.0, backend.LastOffsetX);
        Assert.Equal(0.0, backend.LastOffsetY);
        Assert.Equal(1, surface.CachedSlotCount);
        Assert.True(backend.ImportedImages[0].DisposeStarted);
        Assert.True(backend.ImportedImages[1].DisposeStarted);
        Assert.False(backend.ImportedImages[0].IsDisposed); // Still awaiting slowDisposeGate off critical path.

        // Release stale disposal gate and ensure ResetAsync/DisposeAsync drains all resources with 0 leaks.
        slowDisposeGate.SetResult();
        await surface.DisposeAsync();
        Assert.All(backend.ImportedImages, img => Assert.True(img.IsDisposed));
    }

    [Fact]
    public async Task VulkanCompositionSurface_PreservesPresentedAspectAcrossResize_AndDisposesStaleSlotsNonBlocking()
    {
        double hostW = 1280;
        double hostH = 720;
        var backend = new FakeVulkanCompositionBackend();
        await using var surface = new VulkanCompositionSurface(backend, () => (hostW, hostH));

        Task<(bool, PreviewZeroCopyExportInfo)> Export(VulkanZeroCopyFramePacket pkt) =>
            Task.FromResult((true, MakeFakeExportInfo(pkt.GenerationId, pkt.Width, pkt.Height, pkt.SlotIndex)));
        static Task Complete(VulkanZeroCopyFramePacket _, bool __) => Task.CompletedTask;

        var slowDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.NextDisposeGate = slowDisposeGate;
        await surface.PresentAsync(MakeFakePacket(10, slot: 0, 1280, 720, 1), Export, Complete);
        await surface.PresentAsync(MakeFakePacket(11, slot: 1, 1280, 720, 2), Export, Complete);
        Assert.Equal(1280.0, backend.LastWidth);
        Assert.Equal(720.0, backend.LastHeight);
        int writesBeforeResize = backend.SetVisualBoundsCalls;

        // Resize host BEFORE new frame arrives -> visual stays exact 1280x720 (zero aspect distortion).
        hostW = 1920;
        hostH = 720;
        surface.Resize();
        Assert.Equal(1280.0, backend.LastWidth);
        Assert.Equal(720.0, backend.LastHeight);
        Assert.Equal(writesBeforeResize, backend.SetVisualBoundsCalls);

        // Present new matching 1920x720 frame -> completes immediately without blocking on slow stale DisposeAsync!
        backend.NextDisposeGate = null;
        await surface.PresentAsync(MakeFakePacket(20, slot: 0, 1920, 720, 3), Export, Complete)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1920.0, backend.LastWidth);
        Assert.Equal(720.0, backend.LastHeight);
        Assert.Equal(1, surface.CachedSlotCount);
        Assert.True(backend.ImportedImages[0].DisposeStarted);
        Assert.True(backend.ImportedImages[1].DisposeStarted);
        Assert.False(backend.ImportedImages[0].IsDisposed);

        slowDisposeGate.SetResult();
        await surface.DisposeAsync();
        Assert.All(backend.ImportedImages, img => Assert.True(img.IsDisposed));
        Assert.All(backend.ImportedSemaphores, sem => Assert.True(sem.IsDisposed));

        // OpenGL viewport fills 100% when aspect matches (even scaled) and scales uniformly when aspect differs.
        var settledVp = MeshPreviewControl.ComputeAspectPreservingOpenGlViewport(0, 0, 1280, 720, 1280, 720, 1.0);
        Assert.Equal((0, 0, 1280, 720), settledVp);
        var proportionalVp = MeshPreviewControl.ComputeAspectPreservingOpenGlViewport(0, 0, 1600, 900, 1280, 720, 1.0);
        Assert.Equal((0, 0, 1600, 900), proportionalVp);
        var mismatchedVp = MeshPreviewControl.ComputeAspectPreservingOpenGlViewport(0, 0, 800, 600, 1280, 720, 1.0);
        Assert.Equal((0, 150, 800, 450), mismatchedVp);
    }

    [Fact]
    public void AspectPreservingBounds_FillsFullHostWhenLongEdgeClamped_AndPreservesAspectOnMismatch()
    {
        // Bug C regression: 1440x940 logical bounds at 1.0x and 1.25x DPI clamped proportionally
        // to long-edge 1280 (1280x836) MUST fill 100% (1440x940) with zero right-edge black bar!
        var clamped1x = PreviewGpuSurface.ComputeAspectPreservingVisualBounds(
            hostWidth: 1440,
            hostHeight: 940,
            currentRenderScaling: 1.0,
            presentedPixelWidth: 1280,
            presentedPixelHeight: 836,
            presentedRenderScaling: 1.0,
            presentedSettledWidth: 0,
            presentedSettledHeight: 0);
        Assert.True(clamped1x.MatchedHost);
        Assert.Equal(0.0, clamped1x.OffsetX);
        Assert.Equal(0.0, clamped1x.OffsetY);
        Assert.Equal(1440.0, clamped1x.Width);
        Assert.Equal(940.0, clamped1x.Height);

        var clamped125x = PreviewGpuSurface.ComputeAspectPreservingVisualBounds(
            hostWidth: 1440,
            hostHeight: 940,
            currentRenderScaling: 1.25,
            presentedPixelWidth: 1280,
            presentedPixelHeight: 836,
            presentedRenderScaling: 1.25,
            presentedSettledWidth: 0,
            presentedSettledHeight: 0);
        Assert.True(clamped125x.MatchedHost);
        Assert.Equal(1440.0, clamped125x.Width);
        Assert.Equal(940.0, clamped125x.Height);

        // Matching 2560x1440 viewport fills 100%.
        var clamped4k = PreviewGpuSurface.ComputeAspectPreservingVisualBounds(
            hostWidth: 2560,
            hostHeight: 1440,
            currentRenderScaling: 1.5,
            presentedPixelWidth: 2560,
            presentedPixelHeight: 1440,
            presentedRenderScaling: 1.5,
            presentedSettledWidth: 0,
            presentedSettledHeight: 0);
        Assert.True(clamped4k.MatchedHost);
        Assert.Equal(2560.0, clamped4k.Width);
        Assert.Equal(1440.0, clamped4k.Height);

        // Genuinely different aspect (1280x720 = 16:9 inside 800x900 = 8:9) preserves exact 16:9 with zero stretch!
        var mismatched = PreviewGpuSurface.ComputeAspectPreservingVisualBounds(
            hostWidth: 800,
            hostHeight: 900,
            currentRenderScaling: 1.0,
            presentedPixelWidth: 1280,
            presentedPixelHeight: 720,
            presentedRenderScaling: 1.0,
            presentedSettledWidth: 1280,
            presentedSettledHeight: 720);
        Assert.False(mismatched.MatchedHost);
        Assert.Equal(0.0, mismatched.OffsetX);
        Assert.Equal(0.0, mismatched.OffsetY);
        Assert.Equal(800.0, mismatched.Width, precision: 4);
        Assert.Equal(450.0, mismatched.Height, precision: 4);
        Assert.Equal(16.0 / 9.0, mismatched.Width / mismatched.Height, precision: 4);

        // OpenGL fallback viewport matches the exact same invariants.
        var glClamped = MeshPreviewControl.ComputeAspectPreservingOpenGlViewport(0, 0, 1440, 940, 1280, 836, 1.25);
        Assert.Equal((0, 0, 1440, 940), glClamped);

        var glMismatch = MeshPreviewControl.ComputeAspectPreservingOpenGlViewport(0, 0, 800, 900, 1280, 720, 1.0);
        Assert.Equal((0, 450, 800, 450), glMismatch);
        Assert.Equal(16.0 / 9.0, glMismatch.Width / (double)glMismatch.Height, precision: 4);
    }

    [Fact]
    public async Task SameSceneDeviceChangeCanDrainImportsWithoutBlankingTheCompositor()
    {
        var dx = new FakeD3D11PreviewBackend();
        await using (var surface = new PreviewGpuSurface(dx, () => (640, 480)))
        {
            Assert.True(await surface.PresentSharedHandleAsync(1, 640, 480, slot: 0));
            await surface.ResetAsync(keepLastFrame: true);
            Assert.Equal(1f, dx.LastOpacity);
            Assert.Equal(1, Assert.Single(dx.ImportedImages).DisposeCount);
            await surface.ResetAsync();
            Assert.Equal(0f, dx.LastOpacity);
        }

        var vk = new FakeVulkanCompositionBackend();
        await using (var surface = new VulkanCompositionSurface(vk, () => (640, 480)))
        {
            int acknowledgements = 0;
            Assert.True(await surface.PresentAsync(MakeFakePacket(1, 0, 640, 480, 1),
                packet => Task.FromResult((true, MakeFakeExportInfo(packet.GenerationId,
                    packet.Width, packet.Height, packet.SlotIndex))),
                (_, signaled) =>
                {
                    Assert.True(signaled);
                    acknowledgements++;
                    return Task.CompletedTask;
                }));
            await surface.ResetAsync(keepLastFrame: true);
            Assert.Equal(1f, vk.LastOpacity);
            Assert.Equal(1, Assert.Single(vk.ImportedImages).DisposeCount);
            Assert.Equal(2, vk.ImportedSemaphores.Count);
            Assert.All(vk.ImportedSemaphores, imported => Assert.Equal(1, imported.DisposeCount));
            await surface.ResetAsync();
            Assert.Equal(0f, vk.LastOpacity);
            Assert.Equal(1, acknowledgements);
        }
    }

    [Fact]
    public async Task PreviewGpuSurface_AndVulkanSurface_DoNotReShowStaleSceneAfterTransitionInvalidate()
    {
        // Direct3D 11 surface: Scene A update finishes AFTER InvalidatePendingPresents() -> must NOT set Opacity=1,
        // and a second queued Scene A present must be skipped without calling UpdateWithKeyedMutexAsync.
        var dxBackend = new FakeD3D11PreviewBackend();
        await using (var dxSurface = new PreviewGpuSurface(dxBackend, () => (1280, 720)))
        {
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dxBackend.NextUpdateGate = updateGate;

            bool sceneACurrent = true;
            Task<bool> staleInFlight = dxSurface.PresentSharedHandleAsync((nint)0x1111, 1280, 720, slot: 0, isCurrent: () => sceneACurrent);
            Task<bool> staleQueued = dxSurface.PresentSharedHandleAsync((nint)0x2222, 1280, 720, slot: 1, isCurrent: () => sceneACurrent);

            // Scene switch pauses/hides surface while staleInFlight is still awaiting UpdateWithKeyedMutexAsync.
            sceneACurrent = false;
            dxSurface.InvalidatePendingPresents();
            Assert.Equal(0f, dxBackend.LastOpacity);

            updateGate.SetResult();
            Assert.False(await staleInFlight);
            Assert.False(await staleQueued);
            Assert.Equal(1, dxBackend.UpdateCalls); // staleQueued was skipped before GPU update!
            Assert.Equal(0f, dxBackend.LastOpacity); // staleInFlight did NOT re-show Scene A!

            // Scene B presents cleanly and makes surface visible again.
            Assert.True(await dxSurface.PresentSharedHandleAsync((nint)0x3333, 1280, 720, slot: 0, isCurrent: static () => true));
            Assert.Equal(2, dxBackend.UpdateCalls);
            Assert.Equal(1f, dxBackend.LastOpacity);
        }

        // Vulkan surface: identical guarantee + queued stale packet cleanly invokes complete(packet, false).
        var vkBackend = new FakeVulkanCompositionBackend();
        await using (var vkSurface = new VulkanCompositionSurface(vkBackend, () => (1280, 720)))
        {
            Task<(bool, PreviewZeroCopyExportInfo)> Export(VulkanZeroCopyFramePacket pkt) =>
                Task.FromResult((true, MakeFakeExportInfo(pkt.GenerationId, pkt.Width, pkt.Height, pkt.SlotIndex)));
            var completions = new List<(long Seq, bool Signaled)>();
            Task Complete(VulkanZeroCopyFramePacket pkt, bool signaled)
            {
                completions.Add((pkt.FrameSequence, signaled));
                return Task.CompletedTask;
            }

            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vkBackend.NextUpdateGate = updateGate;

            bool sceneACurrent = true;
            Task<bool> staleInFlight = vkSurface.PresentAsync(MakeFakePacket(1, 0, 1280, 720, 101), Export, Complete, isCurrent: () => sceneACurrent);
            Task<bool> staleQueued = vkSurface.PresentAsync(MakeFakePacket(2, 1, 1280, 720, 102), Export, Complete, isCurrent: () => sceneACurrent);

            sceneACurrent = false;
            vkSurface.InvalidatePendingPresents();
            Assert.Equal(0f, vkBackend.LastOpacity);

            updateGate.SetResult();
            Assert.False(await staleInFlight);
            Assert.False(await staleQueued);
            Assert.Equal(1, vkBackend.UpdateCalls);
            Assert.Equal(0f, vkBackend.LastOpacity);
            Assert.Contains((101L, true), completions);  // GPU already consumed & signaled semaphores for in-flight packet
            Assert.Contains((102L, false), completions); // Queued stale packet was cleanly discarded!

            // Scene B presents cleanly and becomes visible.
            Assert.True(await vkSurface.PresentAsync(MakeFakePacket(3, 0, 1280, 720, 201), Export, Complete, isCurrent: static () => true));
            Assert.Equal(2, vkBackend.UpdateCalls);
            Assert.Equal(1f, vkBackend.LastOpacity);
        }
    }

    [Fact]
    public void Scene3DShaderRafLoop_GenerationRestartAndStaleCallback_NeverKillsLoop()
    {
        long scheduledGen = 0;

        // Arm generation 1.
        Assert.True(MainWindow.TryArmScene3DShaderRafGeneration(rafActive: true, currentGeneration: 1, ref scheduledGen));
        Assert.Equal(1, scheduledGen);
        // Duplicate arm for same generation is coalesced.
        Assert.False(MainWindow.TryArmScene3DShaderRafGeneration(rafActive: true, currentGeneration: 1, ref scheduledGen));

        // Restart loop to generation 2 while generation 1 callback is still pending in compositor:
        // MUST arm generation 2 (old bool bug skipped arming and killed the loop when gen 1 returned!).
        Assert.True(MainWindow.TryArmScene3DShaderRafGeneration(rafActive: true, currentGeneration: 2, ref scheduledGen));
        Assert.Equal(2, scheduledGen);

        // Stale generation 1 callback arrives: MUST return false AND MUST NOT clobber scheduledGen (2)!
        Assert.False(MainWindow.TryConsumeScene3DShaderRafCallback(rafActive: true, callbackGeneration: 1, currentGeneration: 2, ref scheduledGen));
        Assert.Equal(2, scheduledGen);

        // Current generation 2 callback arrives: MUST execute and clear scheduledGen for rescheduling.
        Assert.True(MainWindow.TryConsumeScene3DShaderRafCallback(rafActive: true, callbackGeneration: 2, currentGeneration: 2, ref scheduledGen));
        Assert.Equal(0, scheduledGen);
    }

    [Fact]
    public async Task StreamingSceneSwitchWithWalkMode_BuildsCollidersAsyncAndPausesGravityUntilReady()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var floorItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "StreamingGround",
            IsActive = true,
            IsCollider = true,
            ColliderKind = AssetStudio.ColliderKind.Box,
            WorldMatrix = NMatrix.Identity,
            WorldMin = new NVector3(-20f, -1f, -20f),
            WorldMax = new NVector3(20f, 0f, 20f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "AsyncWalkColliderTest",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "StreamingGround", LocalMin = new NVector3(-20f, -1f, -20f), LocalMax = new NVector3(20f, 0f, 20f) }],
            Items = [floorItem],
            BoundsMin = new NVector3(-20f, -1f, -20f),
            BoundsMax = new NVector3(20f, 4f, 20f),
            FocusBoundsMin = new NVector3(-20f, -1f, -20f),
            FocusBoundsMax = new NVector3(20f, 4f, 20f),
            RendererItemCount = 0,
            ColliderItemCount = 1
        };
        vm.LoadSnapshot(snapshot);
        vm.IsWalkModeEnabled = true;
        vm.UseVisualMeshColliders = false;

        using var resolveStarted = new ManualResetEventSlim(false);
        using var releaseResolve = new ManualResetEventSlim(false);

        var control = new MeshPreviewControl
        {
            Scene3DBeginLazyResolveScope = _ =>
            {
                resolveStarted.Set();
                releaseResolve.Wait(TimeSpan.FromSeconds(5));
                return new MeshPreviewControl.Scene3DLazyResolveScope(null, null);
            }
        };
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));

        // LoadFullScene3DStreaming MUST return immediately without blocking on lazy collider resolution!
        control.LoadFullScene3DStreaming(snapshot, vm);
        Assert.True(resolveStarted.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(control.IsWalkColliderPreparationPending);
        Assert.Null(control.ActiveSceneColliderIndex);

        // Stepping Walk physics while background collider build is in flight MUST pause gravity (no falling through floor!).
        control.WalkController.Teleport(new NVector3(0f, 2.0f, 0f), yawRadians: 0f, pitchRadians: 0f);
        var posBefore = control.WalkController.FeetPosition;
        control.StepWalkControllerFromTimer(1f / 60f, 0f, 0f, false, false, false, false);
        Assert.Equal(posBefore, control.WalkController.FeetPosition);

        // Release background build and let the next step apply the prepared index atomically.
        releaseResolve.Set();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            control.StepWalkControllerFromTimer(1f / 60f, 0f, 0f, false, false, false, false);
            if (!control.IsWalkColliderPreparationPending && control.ActiveSceneColliderIndex != null)
            {
                break;
            }
            await Task.Delay(10);
        }

        Assert.False(control.IsWalkColliderPreparationPending);
        Assert.NotNull(control.ActiveSceneColliderIndex);
        Assert.Equal(1, control.ActiveSceneColliderIndex!.ColliderCount);

        control.ClearScene3DMode();
        Assert.Null(control.ActiveSceneColliderIndex);
    }

    [Fact]
    public void LiveUpdateStorm_WhileRafArmedAndWorkerBusy_DoesNotRecaptureOrWrapRingBuffers()
    {
        // Only defer when VSync RAF is actively armed AND the worker is busy rendering.
        Assert.True(MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: true, rafScheduled: true, workerRenderBusy: true));
        Assert.False(MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: true, rafScheduled: true, workerRenderBusy: false));
        Assert.False(MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: true, rafScheduled: false, workerRenderBusy: true));
        Assert.False(MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: false, rafScheduled: true, workerRenderBusy: true));
        Assert.False(MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: false, rafScheduled: false, workerRenderBusy: false));

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        var items = new List<Scene3DRenderItem>(12);
        var meshes = new List<Scene3DUniqueMesh>(12);
        for (int i = 0; i < 12; i++)
        {
            var center = new NVector3((i - 6) * 1.5f, 1.0f, -5.0f);
            meshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = i,
                Name = $"Prop_{i}",
                LocalMin = new NVector3(-0.5f),
                LocalMax = new NVector3(0.5f)
            });
            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = i,
                Name = $"Prop_{i}",
                IsActive = true,
                WorldMatrix = NMatrix.CreateTranslation(center),
                WorldMin = center - new NVector3(0.5f),
                WorldMax = center + new NVector3(0.5f)
            });
        }

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MouseLookRingSafetyTest",
            UniqueMeshes = meshes,
            Items = items,
            BoundsMin = new NVector3(-20f, -2f, -20f),
            BoundsMax = new NVector3(20f, 10f, 20f),
            FocusBoundsMin = new NVector3(-10f, 0f, -10f),
            FocusBoundsMax = new NVector3(10f, 4f, 10f),
            RendererItemCount = items.Count,
            ColliderItemCount = 0
        };

        vm.LoadSnapshot(snapshot);
        vm.UseOriginalShaders = true;
        vm.IsWalkModeEnabled = true;
        vm.IsThirdPersonWalkCamera = false;
        vm.UseVisualMeshColliders = false;
        Assert.True(vm.IsShaderViewEnabled);

        var control = new MeshPreviewControl();
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        control.LoadFullScene3DStreaming(snapshot, vm);
        control.NativeScenePresentationActive = true;

        // Capture frame 0 currently being iterated by the GPU worker thread.
        var inFlightRequest = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(inFlightRequest);
        var inFlightItemsRef = inFlightRequest!.Items;
        var inFlightSnapshotIds = new List<int>(inFlightItemsRef.Count);
        for (int i = 0; i < inFlightItemsRef.Count; i++)
        {
            inFlightSnapshotIds.Add(inFlightItemsRef[i].Item.Index);
        }
        var initialView = inFlightRequest.ViewRightHanded;

        // Simulate a 1000 Hz mouse-look storm (64 events >> 8-slot ring) while RAF is armed and worker is busy.
        int liveUpdateEvents = 0;
        int capturesDuringStorm = 0;
        bool needsRefresh = false;
        control.SceneShaderLiveUpdateRequested += () =>
        {
            liveUpdateEvents++;
            if (MainWindow.ShouldDeferLiveUpdateToArmedRaf(rafActive: true, rafScheduled: true, workerRenderBusy: true))
            {
                needsRefresh = true;
                return;
            }

            capturesDuringStorm++;
            _ = control.CaptureScene3DShaderViewRequest();
        };

        var applyMouseLook = typeof(MeshPreviewControl).GetMethod(
            "ApplyWalkMouseLookDelta",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < 64; i++)
        {
            applyMouseLook.Invoke(control, [2.0f, 0.25f, false]);
        }

        Assert.Equal(64, liveUpdateEvents);
        Assert.Equal(0, capturesDuringStorm);
        Assert.True(needsRefresh);

        // In-flight items list MUST remain completely intact (never cleared or wrapped by the 64-event storm).
        Assert.Equal(inFlightSnapshotIds.Count, inFlightItemsRef.Count);
        for (int i = 0; i < inFlightSnapshotIds.Count; i++)
        {
            Assert.Equal(inFlightSnapshotIds[i], inFlightItemsRef[i].Item.Index);
        }

        // Once the worker completes / armed RAF fires, exactly ONE fresh capture reflects the accumulated mouse look
        // and uses a distinct ring buffer slot without touching the previous frame's list.
        var settledRequest = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(settledRequest);
        Assert.NotSame(inFlightItemsRef, settledRequest!.Items);
        Assert.NotEqual(initialView, settledRequest.ViewRightHanded);

        control.ClearScene3DMode();
    }

    private static void AssertMatricesClose(in NMatrix expected, in NMatrix actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.M11 - actual.M11), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M12 - actual.M12), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M13 - actual.M13), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M14 - actual.M14), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M21 - actual.M21), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M22 - actual.M22), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M23 - actual.M23), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M24 - actual.M24), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M31 - actual.M31), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M32 - actual.M32), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M33 - actual.M33), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M34 - actual.M34), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M41 - actual.M41), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M42 - actual.M42), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M43 - actual.M43), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M44 - actual.M44), 0f, tol);
    }
}
