#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Platform;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class VulkanPresentationShutdownTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PendingCompositorCanRefuseSwitchWithoutDetachingTheProducer()
    {
        var backend = new DelayedCompositor();
        await using var surface = new VulkanCompositionSurface(backend);
        int acknowledgements = 0;
        var frame = surface.PresentAsync(Frame(1), Export, (_, signaled) =>
        {
            Assert.True(signaled);
            ++acknowledgements;
            return Task.CompletedTask;
        });
        try
        {
            Assert.False(frame.IsCompleted);
            using var canceled = new CancellationTokenSource();
            var pending = surface.WaitForPresentationAsync(canceled.Token);
            Assert.False(pending.IsCompleted);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, acknowledgements);
            Assert.Equal(0, backend.Releases);
            Assert.Equal(0, backend.Disposals);
        }
        finally
        {
            backend.Update.TrySetResult();
        }
        Assert.True(await frame);
        await surface.WaitForPresentationAsync(CancellationToken.None);
        Assert.Equal(1, acknowledgements);
        Assert.Equal(0, backend.Releases);
        await surface.ResetAsync(keepLastFrame: true);
        Assert.Equal(3, backend.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SceneRetiresTheWorkerAfterTheLastCompositorCallback(bool close)
    {
        var backend = new DelayedCompositor();
        await using var surface = new VulkanCompositionSurface(backend);
        using var worker = new Scene3DShaderViewWorker(() =>
            throw new InvalidOperationException("A surface reset must not create a renderer."));
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completions = new List<(long Sequence, bool Signaled)>();
        Task Complete(VulkanZeroCopyFramePacket frame, bool signaled)
        {
            completions.Add((frame.FrameSequence, signaled));
            if (!signaled) return Task.CompletedTask;
            acknowledged.SetResult();
            return release.Task;
        }

        Task<bool> accepted = surface.PresentAsync(Frame(1), Export, Complete);
        Task<bool> queued = surface.PresentAsync(Frame(2), Export, Complete);
        Task reset = close ? surface.DisposeAsync().AsTask() : surface.ResetAsync();
        Task retired = SceneRenderingCoordinator.RetirePresentationProducerAsync(reset, worker, null);
        try
        {
            Assert.False(retired.IsCompleted);
            Assert.False(worker.Completion.IsCompleted);
            backend.Update.SetResult();
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(worker.Completion.IsCompleted);
            Assert.False(reset.IsCompleted);
        }
        finally
        {
            backend.Update.TrySetResult();
            release.TrySetResult();
        }

        Assert.False(await accepted);
        Assert.False(await queued);
        await retired.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(worker.Completion.IsCompletedSuccessfully);
        Assert.Equal(new[] { (1L, true), (2L, false) }, completions);
        Assert.Equal(1, backend.Updates);
        Assert.Equal(3, backend.Releases);
        Assert.Equal(close ? 1 : 0, backend.Disposals);
    }

    [Fact]
    public async Task NativeMeshCloseLeavesTheRingAliveUntilItsAcceptedFrameHasCompleted()
    {
        var backend = new DelayedCompositor();
        await using var surface = new VulkanCompositionSurface(backend);
        var gate = new NativeMeshPresentationGate();
        int releases = 0;
        int confirmations = 0;
        async Task RenderAsync()
        {
            await gate.WaitAsync();
            try
            {
                Assert.False(await surface.PresentAsync(Frame(1), Export, (_, signaled) =>
                {
                    Assert.True(signaled);
                    Assert.Equal(0, releases);
                    confirmations++;
                    return Task.CompletedTask;
                }));
            }
            finally
            {
                gate.Release();
            }
        }

        Task frame = RenderAsync();
        Task shutdown = surface.DisposeAsync().AsTask();
        Task close = gate.CloseAsync(() => releases++);
        Assert.Same(close, gate.CloseAsync(() => releases++));
        Assert.True(gate.IsClosed);
        Assert.False(close.IsCompleted);
        Assert.Equal(0, releases);
        backend.Update.SetResult();
        await Task.WhenAll(frame, shutdown, close).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, confirmations);
        Assert.Equal(1, releases);
        Assert.Equal(3, backend.Releases);
    }

    [Fact]
    public async Task WorkerDrainsQueuedPresentationWorkBeforeReleasingItsVulkanRing()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }

        using var worker = Scene3DShaderViewWorker.CreateForVulkan(enableZeroCopyPresent: false);
        var queued = await worker.InvokeAsync(_ =>
        {
            // Dispose on the worker itself to put shutdown deterministically between
            // enqueue and dispatch. A stale packet is rejected by the live ring, not
            // canceled by the worker. Ordinary work must still be canceled.
            var confirmation = worker.NotifyVulkanPresentConsumerCompletedAsync(Frame(1), true);
            var discard = worker.DiscardVulkanPresentFrameAsync(Frame(2));
            var ordinary = worker.InvokeAsync(static _ => true);
            worker.Dispose();
            return (confirmation, discard, ordinary);
        });

        await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(await queued.confirmation);
        Assert.False(await queued.discard);
        Assert.True(queued.ordinary.IsCanceled);
    }

    private static VulkanZeroCopyFramePacket Frame(long sequence) =>
        new(71, 0, 8, 8, PreviewTextureFormat.Rgba8Unorm, true, true, default, null, null, 0, sequence);

    private static Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)> Export(VulkanZeroCopyFramePacket packet)
    {
        for (int i = 0; i < 3; i++) VulkanZeroCopyHandleTracker.RecordExported();
        var info = new PreviewZeroCopyExportInfo(
            PreviewZeroCopyHandleType.VulkanOpaqueWin32, 100001, 2048, packet.Width, packet.Height,
            packet.Format, true, false, HasReadySemaphore: true, ReadySemaphoreHandle: 100002,
            HasCompleteSemaphore: true, CompleteSemaphoreHandle: 100003, GenerationId: packet.GenerationId);
        return Task.FromResult((true, info));
    }

    private sealed class DelayedCompositor : IVulkanCompositionBackend
    {
        internal TaskCompletionSource Update { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Updates { get; private set; }
        internal int Releases { get; private set; }
        internal int Disposals { get; private set; }
        public bool IsReady => Disposals == 0;
        public IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties) => new Import(this);
        public IImportedGpuResource ImportSemaphore(IPlatformHandle handle) => new Import(this);
        public Task UpdateWithSemaphoresAsync(IImportedGpuResource image, IImportedGpuResource ready, IImportedGpuResource complete)
        {
            Updates++;
            return Update.Task;
        }
        public void SetVisualSize(double width, double height) { }
        public void SetVisualBounds(double offsetX, double offsetY, double width, double height) { }
        public void SetVisualOpacity(float opacity) { }
        public void DisposeSurface() => Disposals++;

        private sealed class Import(DelayedCompositor owner) : IImportedGpuResource
        {
            public Task ImportCompleted => Task.CompletedTask;
            public ValueTask DisposeAsync()
            {
                owner.Releases++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
