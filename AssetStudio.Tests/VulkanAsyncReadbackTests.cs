using System;
using System.Diagnostics;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed partial class VulkanAsyncReadbackTests(ITestOutputHelper output)
{
    [Fact]
    public void OffscreenSubmissionAllowsAnotherFrameBeforeHostReadback()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }
        using var device = new VulkanPreviewDevice();
        using var scope = device.EnterContextScope();
        var texture = device.CreateTexture(new PreviewTextureDesc(13, 7, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ResetStats();
        device.ClearColor(texture, new(1, 0, 0, 1));
        device.SubmitOffscreenFrame();
        device.SubmitOffscreenFrame();
        Assert.Equal(1, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);
        device.ClearColor(texture, new(0, 1, 0, 1));
        device.SubmitOffscreenFrame();
        Assert.Equal(2, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);
        Assert.Equal(0, device.CaptureMemoryMetrics().StagingBytes);
        AssertColor(device.ReadPixels(texture, 13, 7, PreviewTextureFormat.Rgba8Unorm), 0, 255, 0);
    }

    [Fact]
    public void DelayedReadbackAcquiresItsCopyAfterTheCommandSlotWasReused()
    {
        using var device = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software)
        {
            FrameContexts = 1
        });
        using var scope = device.EnterContextScope();
        var target = device.CreateTexture(new PreviewTextureDesc(13, 7, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(target, new(1, 0, 0, 1));
        var start = device.CaptureFrameCounters();
        Assert.True(device.TryQueueRgba8Readback(target, 13, 7, out var ticket));
        var copy = device.CaptureFrameCounters(in start);
        Assert.Equal(1, copy.BufferBarriers);
        Assert.Equal(0, copy.GpuWaits);
        device.ClearColor(target, new(0, 1, 0, 1));
        var pixels = device.ReadPixels(target, 13, 7, PreviewTextureFormat.Rgba8Unorm);
        AssertColor(pixels, 0, 255, 0);
        device.DestroyTexture(target);
        var beforeCollection = device.CaptureFrameCounters();
        Assert.True(device.TryCompleteRgba8Readback(ticket, pixels));
        AssertColor(pixels, 255, 0, 0);
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(ticket, pixels));
        var collected = device.CaptureFrameCounters(in beforeCollection);
        Assert.Equal(0, collected.GraphicsSubmissions);
        Assert.Equal(0, collected.GpuWaits);
    }

    [Fact]
    public void RejectedReadbackConversionKeepsTheMsaaSourceAliveUntilResolveCompletes()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        device.RequireMultisampling(PreviewTextureFormat.Rgba8Unorm, 4);
        var target = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource, SampleCount: 4));
        device.ClearColor(target, new(1, 0, 0, 1));
        device.FlushPendingCommands();
        Assert.Throws<NotSupportedException>(() => device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba16Float));
        int pending = device.CaptureFrameCounters().PendingRetirements;
        device.DestroyTexture(target);
        Assert.True(device.CaptureFrameCounters().PendingRetirements > pending);
        device.FlushPendingCommands();
        Assert.Equal(0, device.CaptureFrameCounters().PendingRetirements);
    }

    [Fact]
    public void TwoFramesCanBeReadInReverseOrderWithoutOverwritingAnOutstandingTicket()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }
        using var device = new VulkanPreviewDevice();
        using var scope = device.EnterContextScope();
        output.WriteLine(device.AdapterName);
        var texture = device.CreateTexture(new PreviewTextureDesc(13, 7, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pixels = new byte[13 * 7 * 4];
        void AssertReadbackMemory(long expected)
        {
            var metrics = device.CaptureMemoryMetrics();
            Assert.Equal(expected, metrics.StagingBytes);
            Assert.Equal(expected, metrics.PersistentlyMappedBytes);
        }
        AssertReadbackMemory(0);
        device.ResetStats();
        device.ClearColor(texture, new(1, 0, 0, 1));
        Assert.True(device.TryQueueRgba8Readback(texture, 3, 2, out var red));
        device.ClearColor(texture, new(0, 0, 1, 1));
        Assert.True(device.TryQueueRgba8Readback(texture, 13, 7, out var blue));
        AssertReadbackMemory(24 + 364);
        Assert.False(device.TryQueueRgba8Readback(texture, 13, 7, out _));
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(blue, new byte[4]));
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(default, pixels));
        Complete(device, blue, pixels);
        AssertColor(pixels, 0, 0, 255);
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(blue, pixels));
        Assert.Equal(2, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);

        // The command fence can be reused while the red ticket still owns its staging data.
        device.ClearColor(texture, new(0, 1, 0, 1));
        Assert.True(device.TryQueueRgba8Readback(texture, 13, 7, out var green));
        Assert.Throws<ArgumentException>(() => device.TryCompleteRgba8Readback(blue, pixels));
        Complete(device, red, pixels);
        AssertColor(pixels.AsSpan(0, 3 * 2 * 4), 255, 0, 0);
        AssertColor(pixels.AsSpan(3 * 2 * 4), 0, 0, 255);
        Complete(device, green, pixels);
        AssertColor(pixels, 0, 255, 0);
        AssertReadbackMemory(24 + 364);

        Assert.True(device.TryQueueRgba8Readback(texture, 13, 7, out var larger));
        device.DestroyTexture(texture);
        Complete(device, larger, pixels);
        AssertColor(pixels, 0, 255, 0);
        AssertReadbackMemory(364 + 364);
        var bgra = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Bgra8Unorm,
            PreviewTextureUsage.CopySource));
        Assert.Throws<NotSupportedException>(() => device.TryQueueRgba8Readback(bgra, 1, 1, out _));
    }

    [Fact]
    public void DisposingWithBothCopiesPendingInvalidatesTheirTickets()
    {
        if (!VulkanPreviewDevice.IsAvailable(out string? reason))
        {
            output.WriteLine($"Vulkan unavailable: {reason}");
            return;
        }
        using var device = new VulkanPreviewDevice();
        using var scope = device.EnterContextScope();
        var texture = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(texture, new(1, 0, 0, 1));
        Assert.True(device.TryQueueRgba8Readback(texture, 16, 16, out var first));
        Assert.True(device.TryQueueRgba8Readback(texture, 16, 16, out var second));
        device.Dispose();
        var pixels = new byte[16 * 16 * 4];
        Assert.Throws<ObjectDisposedException>(() => device.TryCompleteRgba8Readback(first, pixels));
        Assert.Throws<ObjectDisposedException>(() => device.TryCompleteRgba8Readback(second, pixels));
    }

    private static void AssertColor(ReadOnlySpan<byte> pixels, byte r, byte g, byte b)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(r, pixels[i]);
            Assert.Equal(g, pixels[i + 1]);
            Assert.Equal(b, pixels[i + 2]);
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    internal static void Complete(VulkanPreviewDevice device, VulkanReadbackTicket ticket, byte[] pixels)
    {
        long start = Stopwatch.GetTimestamp();
        while (!device.TryCompleteRgba8Readback(ticket, pixels))
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Vulkan readback did not complete.");
            Thread.Yield();
        }
    }
}
