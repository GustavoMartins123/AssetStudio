#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Platform;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class VulkanResourceLifetimeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SwitchingSurfacesWhilePresentingDrainsTheOldOwnerAndNeverReusesItsImports()
    {
        for (int cycle = 0; cycle < 8; cycle++)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldBackend = new TestBackend { Update = gate.Task };
            var old = new VulkanCompositionSurface(oldBackend);
            var completions = new List<(long Sequence, bool Signaled)>();
            Task Complete(VulkanZeroCopyFramePacket frame, bool signaled)
            {
                completions.Add((frame.FrameSequence, signaled));
                return Task.CompletedTask;
            }

            var accepted = old.PresentAsync(Frame(1), Export, Complete);
            var queued = old.PresentAsync(Frame(2), Export, Complete);
            Assert.Equal(1, oldBackend.Updates);
            Task dispose = old.DisposeAsync().AsTask();
            Task disposeAgain = old.DisposeAsync().AsTask();
            Assert.False(dispose.IsCompleted);
            Assert.False(disposeAgain.IsCompleted);

            // A new backend can legitimately reuse the same slot, frame size and generation.
            var nextBackend = new TestBackend();
            await using var next = new VulkanCompositionSurface(nextBackend);
            Assert.True(await next.PresentAsync(Frame(3), Export, static (_, _) => Task.CompletedTask));
            Assert.Equal(3, nextBackend.Resources.Count);

            gate.SetResult();
            Assert.False(await accepted);
            Assert.False(await queued);
            await Task.WhenAll(dispose, disposeAgain);
            Assert.Equal(new[] { (1L, true), (2L, false) }, completions);
            Assert.Equal(0f, oldBackend.Opacity);
            Assert.Equal(1, oldBackend.Updates);
            Assert.Equal(1, oldBackend.Disposals);
            Assert.Equal(0, old.CachedSlotCount);
            Assert.All(oldBackend.Resources, resource => Assert.Equal(1, resource.Disposals));
            Assert.All(nextBackend.Resources, resource => Assert.Equal(0, resource.Disposals));
            Assert.Equal(1f, nextBackend.Opacity);
        }
    }

    [Fact]
    public async Task ProducerCompletionFailureDoesNotDiscardAnAlreadySignaledFrame()
    {
        var backend = new TestBackend();
        await using var surface = new VulkanCompositionSurface(backend);
        var signals = new List<bool>();
        await Assert.ThrowsAsync<IOException>(() => surface.PresentAsync(Frame(1), Export, (_, signaled) =>
        {
            signals.Add(signaled);
            throw new IOException("The producer stopped.");
        }));

        Assert.Equal(new[] { true }, signals);
        Assert.True(await surface.PresentAsync(Frame(2), Export, static (_, _) => Task.CompletedTask));
        Assert.Equal(3, backend.Resources.Count);
        Assert.Equal(2, backend.Updates);
    }

    [Fact]
    public async Task FailedExportReleasesProducerAndDoesNotPoisonNextPresentation()
    {
        var backend = new TestBackend();
        await using var surface = new VulkanCompositionSurface(backend);
        var signals = new List<bool>();
        Task Complete(VulkanZeroCopyFramePacket _, bool signaled)
        {
            signals.Add(signaled);
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => surface.PresentAsync(
            Frame(1), static _ => Task.FromResult((false, default(PreviewZeroCopyExportInfo))), Complete));
        Assert.Equal(0, surface.CachedSlotCount);
        Assert.Equal(0, backend.Updates);
        Assert.True(await surface.PresentAsync(Frame(2), Export, Complete));
        Assert.Equal(new[] { false, true }, signals);
    }

    [Fact]
    public void AppendBufferRetiresBothAllocationsOnlyAfterTheRecordedBatchCompletes()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }
        using var device = new VulkanPreviewDevice();
        using var scope = device.EnterContextScope();
        if (!device.Capabilities.SupportsAppendBuffer)
        {
            output.WriteLine($"No fragment stores or atomics on {device.AdapterName}.");
            return;
        }
        device.Flush();
        var baseline = device.CaptureMemoryMetrics();
        int reclaimed = device.DeferredDestroyReclaimedCount;
        var append = device.CreateAppendBuffer(64, 16);
        Assert.Equal(baseline.BufferBytes + 64 * 16 + sizeof(uint), device.CaptureMemoryMetrics().BufferBytes);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, append);
        device.DestroyAppendBuffer(append);
        device.DestroyAppendBuffer(append);
        Assert.Equal(2, device.DeferredDestroyPendingCount);
        Assert.Equal(reclaimed, device.DeferredDestroyReclaimedCount);
        Assert.Equal(baseline.BufferBytes, device.CaptureMemoryMetrics().BufferBytes);
        device.Flush();
        Assert.Equal(0, device.DeferredDestroyPendingCount);
        Assert.Equal(reclaimed + 2, device.DeferredDestroyReclaimedCount);
        Assert.Equal(baseline.BufferBytes, device.CaptureMemoryMetrics().BufferBytes);
    }

    [Fact]
    public void DiscardThenResizeKeepsAnUnfencedSemaphoreWaitAliveUntilFlush()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }
        using var device = new VulkanPreviewDevice();
        if (!device.Capabilities.SupportsZeroCopyPresentation || !device.Capabilities.SupportsZeroCopyExternalSemaphores)
        {
            output.WriteLine($"External memory and semaphores unavailable on {device.AdapterName}.");
            return;
        }

        using var scope = device.EnterContextScope();
        using var ring = new VulkanZeroCopyPresentRing(device);
        device.Flush();
        long baseline = device.CaptureMemoryMetrics().TextureBytes;
        ring.EnsureSize(32, 16);
        var image = ring.AcquireNextWriteSlot(out int index);
        device.ClearColor(image, new(0f, 0f, 1f, 1f));
        var packet = ring.EndFrameAndBuildPacket(index);
        Assert.True(packet.UsesExternalSemaphores);
        long withImage = device.CaptureMemoryMetrics().TextureBytes;
        Assert.True(withImage > baseline);

        device.ResetStats();
        Assert.True(ring.DiscardFrame(packet));
        ring.EnsureSize(64, 32);
        Assert.Equal(0, device.Stats.GpuWaits);
        Assert.Equal(withImage, device.CaptureMemoryMetrics().TextureBytes);
        device.Flush();
        Assert.Equal(baseline, device.CaptureMemoryMetrics().TextureBytes);
    }

    private static VulkanZeroCopyFramePacket Frame(long sequence) =>
        new(101, 0, 32, 16, PreviewTextureFormat.Rgba8Unorm, true, true, default, null, null, 0, sequence);

    private static Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)> Export(VulkanZeroCopyFramePacket packet)
    {
        // The fake backend takes ownership of three synthetic handles, exactly like a successful import.
        for (int i = 0; i < 3; i++) VulkanZeroCopyHandleTracker.RecordExported();
        var info = new PreviewZeroCopyExportInfo(
            PreviewZeroCopyHandleType.VulkanOpaqueWin32, 100001, 2048, packet.Width, packet.Height,
            packet.Format, true, false, HasReadySemaphore: true, ReadySemaphoreHandle: 100002,
            HasCompleteSemaphore: true, CompleteSemaphoreHandle: 100003, GenerationId: packet.GenerationId);
        return Task.FromResult((true, info));
    }

    private sealed class TestResource : IImportedGpuResource
    {
        public Task ImportCompleted => Task.CompletedTask;
        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestBackend : IVulkanCompositionBackend
    {
        internal List<TestResource> Resources { get; } = new();
        internal int Updates { get; private set; }
        internal int Disposals { get; private set; }
        internal float Opacity { get; private set; } = 1f;
        internal Task Update { get; init; } = Task.CompletedTask;
        public bool IsReady => Disposals == 0;

        private IImportedGpuResource Create()
        {
            var resource = new TestResource();
            Resources.Add(resource);
            return resource;
        }

        public IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties) => Create();
        public IImportedGpuResource ImportSemaphore(IPlatformHandle handle) => Create();

        public Task UpdateWithSemaphoresAsync(IImportedGpuResource image, IImportedGpuResource ready, IImportedGpuResource complete)
        {
            Updates++;
            return Update;
        }

        public void SetVisualSize(double width, double height) { }
        public void SetVisualBounds(double offsetX, double offsetY, double width, double height) { }
        public void SetVisualOpacity(float opacity) => Opacity = opacity;
        public void DisposeSurface() => Disposals++;
    }
}
