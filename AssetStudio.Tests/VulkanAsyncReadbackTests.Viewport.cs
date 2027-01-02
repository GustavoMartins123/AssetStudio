#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed partial class VulkanAsyncReadbackTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleRenderTaskFailure")]
    private static extern void HandleFailure(SceneRenderingCoordinator coordinator, Exception failure, int generation, long renderSequence);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticViewportReportsStallsUntilTheReadbackQueueMakesProgress(bool saturated)
    {
        var host = new Scene3DRendererOptimizationTests.ConfigurableSceneRenderingHost();
        var state = new Scene3DShaderViewSessionState
        {
            Generation = 8, RenderSequence = 1, WorkerBackendKind = ShaderPreviewBackendKind.Vulkan, LastRenderedSignature = 51
        };
        using var coordinator = new SceneRenderingCoordinator(state, host);
        var timeout = new Scene3DShaderViewWorker.ViewportTransferException(51, new TimeoutException("Readback stalled."));
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, 1, timeout));
        HandleFailure(coordinator, timeout, 8, state.RenderSequence);
        Assert.Equal(0, state.LastRenderedSignature);
        Assert.True(state.NeedsFrameRefresh);
        Assert.True(state.DeferredPresentRetry);
        Assert.Equal(1, host.DeferredRetryRequests);
        state.NeedsFrameRefresh = false;
        state.DeferredPresentRetry = false;
        state.RenderSequence++;
        Exception failure = saturated ? new VulkanPresentBusyException() : timeout;
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, state.RenderSequence, failure));
        HandleFailure(coordinator, failure, 8, state.RenderSequence);
        Assert.False(state.NeedsFrameRefresh);
        Assert.False(state.DeferredPresentRetry);
        Assert.Equal(1, host.DeferredRetryRequests);
        Assert.False(string.IsNullOrWhiteSpace(host.LastStatusText));
        state.RenderSequence++;
        var progress = new Scene3DShaderViewWorker.ViewportTransferException(51, new TimeoutException("Slow transfer."))
        {
            CompletedVulkanReadbackBatch = 19
        };
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, state.RenderSequence, progress));
        HandleFailure(coordinator, progress, 8, state.RenderSequence);
        Assert.Equal(2, host.DeferredRetryRequests);
        Assert.True(state.NeedsFrameRefresh);
        state.Generation++;
        HandleFailure(coordinator, timeout, 9, state.RenderSequence);
        Assert.Equal(3, host.DeferredRetryRequests);
        Assert.True(state.NeedsFrameRefresh);
    }

    [Theory]
    [InlineData(3, 4)]
    [InlineData(4, 3)]
    public void TwoExpiredTicketsKeepTheSamePendingRecoveryInEitherCallbackOrder(long first, long second)
    {
        var host = new Scene3DRendererOptimizationTests.ConfigurableSceneRenderingHost();
        var state = new Scene3DShaderViewSessionState
        {
            Generation = 8, RenderSequence = 4, WorkerBackendKind = ShaderPreviewBackendKind.Vulkan,
            LastRenderedSignature = 51, LastAppliedRenderSequence = 2
        };
        using var coordinator = new SceneRenderingCoordinator(state, host);
        var timeout = new Scene3DShaderViewWorker.ViewportTransferException(51, new TimeoutException("Readback stalled."));
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, first, timeout));
        HandleFailure(coordinator, timeout, 8, first);
        Assert.True(state.NeedsFrameRefresh);
        Assert.True(state.DeferredPresentRetry);
        Assert.False(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, second, timeout));
        Assert.True(state.NeedsFrameRefresh);
        Assert.True(state.DeferredPresentRetry);
        Assert.Equal(1, host.DeferredRetryRequests);
        Assert.Null(host.LastStatusText);
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, second, new OutOfMemoryException()));
        state.RenderSequence++;
        state.LastRenderedSignature = 51;
        Assert.False(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, second, timeout));
        Assert.Equal(51, state.LastRenderedSignature);
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 8, state.RenderSequence, timeout));
        Assert.Equal(0, state.LastRenderedSignature);
    }

    [Fact]
    public void TransferTimeoutDoesNotChangeTheRetryPolicyOfOtherPresentationPaths()
    {
        var host = new Scene3DRendererOptimizationTests.ConfigurableSceneRenderingHost();
        var state = new Scene3DShaderViewSessionState { Generation = 8, NeedsFrameRefresh = false };
        using var coordinator = new SceneRenderingCoordinator(state, host);
        var timeout = new Scene3DShaderViewWorker.ViewportTransferException(51, new TimeoutException("Readback stalled."));
        state.WorkerBackendKind = ShaderPreviewBackendKind.OpenGL;
        HandleFailure(coordinator, timeout, 8, state.RenderSequence);
        state.WorkerBackendKind = ShaderPreviewBackendKind.Direct3D12;
        HandleFailure(coordinator, timeout, 8, state.RenderSequence);
        state.WorkerBackendKind = ShaderPreviewBackendKind.Vulkan;
        state.WorkerUsesVulkanZeroCopy = true;
        HandleFailure(coordinator, timeout, 8, state.RenderSequence);
        Assert.Equal(0, host.DeferredRetryRequests);
        Assert.False(state.NeedsFrameRefresh);
        Assert.False(state.DeferredPresentRetry);
    }

    [Fact]
    public async Task ResizeBackToOriginalExtentRequiresRedrawEvenWhenIntermediateWorkWasCoalesced()
    {
        using var worker = Scene3DShaderViewWorker.CreateForVulkanViewport(new(ForceSoftware: GraphicsTestProfile.Software));
        var displayed = (await worker.ScheduleViewportRender(1, 1, 17, 3,
            (renderer, _) => SolidViewport(renderer, 17, 1, new(1, 0, 0, 1)))).Frame!;
        displayed.ViewportBuffer!.Release(displayed);
        Assert.False(worker.RequiresViewportRedraw);
        Task<Scene3DShaderRenderOutcome>? intermediate = null;
        Task<Scene3DShaderRenderOutcome>? latest = null;
        var canceled = worker.ScheduleViewportRender(1, 2, 17, 3, (renderer, _) =>
        {
            var initial = SolidViewport(renderer, 17, 2, new(0, 1, 0, 1));
            intermediate = worker.ScheduleViewportRender(1, 3, 21, 3,
                (_, _) => throw new InvalidOperationException("The intermediate viewport must be superseded."));
            latest = worker.ScheduleViewportRender(1, 4, 17, 3, (next, _) =>
            {
                Assert.True(worker.RequiresViewportRedraw);
                return SolidViewport(next, 17, 2, new(0, 1, 0, 1));
            });
            return initial;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => intermediate!);
        var frame = (await latest!).Frame!;
        AssertColor(frame.RgbaPixels, 0, 255, 0);
        Assert.Equal(2, Assert.Single(frame.RenderedItemIndices));
        Assert.False(worker.RequiresViewportRedraw);
        frame.ViewportBuffer!.Release(frame);
    }

    [Fact]
    public void FullViewportRejectsAnotherSubmissionWithoutOverwritingHeldTicketsOrReadingSynchronously()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var readback = new SceneFrameReadback(device);
        var target = device.CreateTexture(new(7, 5, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var ids = new ViewportTransferId[readback.TransferCapacity];
        var buffers = new byte[ids.Length][];
        device.ResetStats();
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = new(2, i, 7, 5);
            device.ClearColor(target, i == 0 ? new(1, 0, 0, 1) : new(0, 1, 0, 1));
            readback.BeginViewportTransfer(ids[i]);
            buffers[i] = readback.CompletePresentation(target, 7, 5, true, true);
            Assert.Same(buffers[i], readback.EndViewportTransfer());
        }
        readback.BeginViewportTransfer(new(2, ids.Length, 7, 5));
        Assert.Throws<VulkanPresentBusyException>(() => readback.CompletePresentation(target, 7, 5, true, true));
        Assert.Null(readback.EndViewportTransfer());
        Assert.Equal(ids.Length, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);
        Assert.Equal(0L, device.CollectedRgba8ReadbackBytes);
        for (int i = 0; i < ids.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            while (!readback.CollectViewport(ids[i], buffers[i], discard: false))
            {
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > SceneRenderingCoordinator.ActivePresentWatchdogTimeoutMs)
                    throw new TimeoutException("Vulkan viewport transfer did not finish.");
                Thread.Yield();
            }
            if (i == 0) AssertColor(buffers[i], 255, 0, 0);
            else AssertColor(buffers[i], 0, 255, 0);
        }
        Assert.Equal((long)ids.Length * 7 * 5 * 4, device.CollectedRgba8ReadbackBytes);
    }

    [Fact]
    public void DiscardedUploadTicketExpiresImmediatelyAndCannotCorruptLaterCopies()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        const int width = 13, height = 7;
        byte[] source = new byte[width * height * 4];
        for (int i = 0; i < source.Length; i++) source[i] = unchecked((byte)(i * 53));
        var texture = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource), source);
        bool pendingTransfer = device.HasPendingPrePassTransfers;
        Assert.True(device.TryQueueRgba8Readback(texture, width, height, out var first));
        Assert.False(device.HasPendingPrePassTransfers);
        Assert.True(device.TryQueueRgba8Readback(texture, width, height, out var second));
        Assert.Equal(0UL, device.PollCompletedReadbackBatch());
        device.DiscardRgba8Readback(first);
        var pixels = new byte[source.Length];
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(first, pixels));
        Assert.Throws<ArgumentException>(() => device.DiscardRgba8Readback(first));
        Complete(device, second, pixels);
        Assert.Equal(second.Batch, device.PollCompletedReadbackBatch());
        Assert.Equal(source, pixels);
        Assert.True(device.TryQueueRgba8Readback(texture, width, height, out var reused));
        Assert.Equal(first.Slot, reused.Slot);
        Assert.NotEqual(first.Batch, reused.Batch);
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(first, pixels));
        device.DestroyTexture(texture);
        Array.Clear(pixels);
        Complete(device, reused, pixels);
        Assert.Equal(reused.Batch, device.PollCompletedReadbackBatch());
        Assert.Equal(source, pixels);
        Assert.Equal(1L, device.DiscardedRgba8Readbacks);
        Assert.Equal(2L * pixels.Length, device.CollectedRgba8ReadbackBytes);
        output.WriteLine($"Dedicated transfer pending before readback: {pendingTransfer}");
    }

    [Fact]
    public async Task ViewportMatchesGenerationSequenceAndExtentWhileExactCapturesStaySynchronous()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var readback = new SceneFrameReadback(device);
        Assert.Equal(device.AsyncReadbackCapacity, readback.TransferCapacity);
        var target = device.CreateTexture(new(9, 5, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var id = new ViewportTransferId(4, 11, 9, 5);
        device.ClearColor(target, new(1, 0, 0, 1));
        readback.BeginViewportTransfer(id);
        byte[] pending = readback.CompletePresentation(target, 9, 5, readback: true, reuse: true);
        Assert.Same(pending, readback.EndViewportTransfer());
        Assert.Throws<InvalidOperationException>(() => readback.CollectViewport(id with { Generation = 5 }, pending, false));
        Assert.Throws<InvalidOperationException>(() => readback.CollectViewport(id with { Sequence = 12 }, pending, false));
        Assert.Throws<InvalidOperationException>(() => readback.CollectViewport(id with { Height = 4 }, pending, false));
        Assert.Throws<ArgumentException>(() => readback.CollectViewport(id, new byte[4], false));
        readback.CancelViewport();
        Assert.Throws<InvalidOperationException>(() => readback.CollectViewport(id, pending, true));
        Assert.Equal(1L, device.DiscardedRgba8Readbacks);
        Assert.Equal(0L, device.CollectedRgba8ReadbackBytes);

        device.ClearColor(target, new(0, 1, 0, 1));
        readback.BeginViewportTransfer(id with { Sequence = 12 });
        var capture = readback.RequestCapture();
        var pixels = readback.CompletePresentation(target, 9, 5, readback: true, reuse: true);
        Assert.Null(readback.EndViewportTransfer());
        Assert.True(capture.IsCompletedSuccessfully);
        var captured = await capture;
        Assert.NotSame(pixels, captured.Rgba);
        AssertColor(captured.Rgba, 0, 255, 0);
        Assert.Equal(pixels, captured.Rgba);
        Assert.Equal(1L, device.QueuedRgba8Readbacks);
        Assert.Empty(readback.CompletePresentation(target, 9, 5, readback: false, reuse: true));
        Assert.Equal(1L, device.QueuedRgba8Readbacks);
    }

    [Fact]
    public async Task FirstViewportRenderQueuesTheSceneAndPublishesExactlyTheSynchronousPixels()
    {
        using var worker = Scene3DShaderViewWorker.CreateForVulkanViewport(new(ForceSoftware: GraphicsTestProfile.Software));
        const int width = 31, height = 17;
        var eye = new NumericsVector3(0, 0, 3);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, width / (float)height, .1f, 100);
        Scene3DShaderFrame Draw(ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token) =>
            renderer.Render([], view, projection, eye, width, height, 0, token,
                Scene3DShaderRenderOptions.UnifiedDefault with
                {
                    RequireCpuReadback = true, ReuseReadbackBuffer = true, RetainViewportPixels = true,
                    UseSharedPresent = false, EnableShadows = false, EnableSkybox = false
                });
        var result = await worker.ScheduleViewportRender(7, 1, width, height, (renderer, token) =>
        {
            var frame = Draw(renderer, token);
            var vk = Assert.IsType<VulkanPreviewDevice>(renderer.FrameReadback.Vulkan);
            Assert.Equal(1L, vk.QueuedRgba8Readbacks);
            Assert.Equal(0L, vk.CollectedRgba8ReadbackBytes);
            return new(false, frame, false, 99, 0, 0);
        });
        var completed = Assert.IsType<Scene3DShaderFrame>(result.Frame);
        var synchronous = await worker.ScheduleRender(Draw);
        Assert.NotSame(synchronous.RgbaPixels, completed.RgbaPixels);
        Assert.Equal(synchronous.RgbaPixels, completed.RgbaPixels);
        Assert.Equal(width * height * 4, completed.RgbaPixels.Length);
        var bytes = await worker.InvokeAsync(r => r.FrameReadback.Vulkan!.CollectedRgba8ReadbackBytes);
        Assert.Equal(width * height * 4L, bytes);
        worker.RecordViewportReadback(completed);
        var stats = worker.CapturePresentationStats();
        Assert.Equal(Scene3DShaderPresentationPath.VulkanReadback, stats.Path);
        Assert.Equal(bytes, stats.GpuToCpuBytesCopied);
        Assert.Equal(0, stats.ZeroCopyFrames);
        completed.ViewportBuffer!.Release(completed);
        synchronous.ViewportBuffer!.Release(synchronous);
    }

    [Theory]
    [InlineData(1, 21)]
    [InlineData(2, 17)]
    public async Task ReplacementBeforeCollectionDiscardsOnlyTheOldViewport(int generation, int width)
    {
        using var worker = Scene3DShaderViewWorker.CreateForVulkanViewport(new(ForceSoftware: GraphicsTestProfile.Software));
        Task<Scene3DShaderRenderOutcome>? replacement = null;
        Scene3DShaderFrame? previous = null;
        var first = worker.ScheduleViewportRender(1, 1, 17, 3, (renderer, _) =>
        {
            var result = SolidViewport(renderer, 17, 1, new(1, 0, 0, 1));
            previous = result.Frame;
            replacement = worker.ScheduleViewportRender(generation, 2, width, 3,
                (next, _) => SolidViewport(next, width, 2, new(0, 0, 1, 1)));
            return result;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var current = Assert.IsType<Scene3DShaderFrame>((await replacement!).Frame);
        Assert.False(previous!.ViewportBuffer!.InUse);
        Assert.Equal(width, current.Width);
        Assert.Equal(2, Assert.Single(current.RenderedItemIndices));
        AssertColor(current.RgbaPixels, 0, 0, 255);
        Assert.Equal(1L, await worker.InvokeAsync(r => r.FrameReadback.Vulkan!.DiscardedRgba8Readbacks));
        current.ViewportBuffer!.Release(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAndShutdownAfterSubmissionNeverPublishTheFrame(bool shutdown)
    {
        using var worker = Scene3DShaderViewWorker.CreateForVulkanViewport(new(ForceSoftware: GraphicsTestProfile.Software));
        using var cancellation = new CancellationTokenSource();
        Scene3DShaderFrame? previous = null;
        var first = worker.ScheduleViewportRender(1, 1, 17, 3, (renderer, _) =>
        {
            var result = SolidViewport(renderer, 17, 1, new(1, 0, 0, 1));
            previous = result.Frame;
            if (shutdown) worker.Dispose();
            else cancellation.Cancel();
            return result;
        }, cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        if (shutdown) await worker.Completion;
        else Assert.Equal(1L, await worker.InvokeAsync(r => r.FrameReadback.Vulkan!.DiscardedRgba8Readbacks));
        Assert.False(previous!.ViewportBuffer!.InUse);
    }

    private static Scene3DShaderRenderOutcome SolidViewport(ShaderPreviewRenderer.SceneRenderer renderer,
        int width, int item, NumericsVector4 color)
    {
        var readback = renderer.FrameReadback;
        var vk = Assert.IsType<VulkanPreviewDevice>(readback.Vulkan);
        using var scope = vk.EnterContextScope();
        var coverage = Assert.IsType<BitsetReadOnlySet>(readback.AcquireViewportIndices());
        coverage.Add(item);
        var texture = vk.CreateTexture(new(width, 3, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        try
        {
            vk.ClearColor(texture, color);
            byte[] pixels = readback.CompletePresentation(texture, width, 3, readback: true, reuse: true);
            var frame = new Scene3DShaderFrame(width, 3, pixels, [], coverage, IsUnifiedSceneFrame: true)
            {
                ViewportBuffer = readback.FindViewportBuffer(pixels)
            };
            return new(false, frame, false, item, 1, 0);
        }
        finally
        {
            vk.DestroyTexture(texture);
        }
    }
}
