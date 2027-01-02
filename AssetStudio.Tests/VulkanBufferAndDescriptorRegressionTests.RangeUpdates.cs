#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class VulkanBufferAndDescriptorRegressionTests
{
    [Fact]
    public void UnconsumedUploadsRetireWithoutBlockingOrInventingGraphicsWork()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        device.Flush();
        var context = device.ProfilingContext;
        bool dedicated = context.HasDedicatedTransferQueue && context.UsesTimelineSync &&
                         context.TransferQueueFamilyIndex != context.QueueFamilyIndex;
        Assert.Throws<InvalidOperationException>(() => context.WaitForRetiredTransfer(ulong.MaxValue));
        var input = device.CreateDeviceLocalStructuredBuffer(new byte[64], sizeof(uint));
        var texture = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource), new byte[64]);
        var before = device.CaptureFrameCounters();
        device.DestroyTexture(texture);
        device.DestroyBuffer(input);
        var after = device.CaptureFrameCounters(before);
        Assert.Equal(0, after.GraphicsSubmissions);
        Assert.Equal(0, after.GpuWaits);
        Assert.Equal(dedicated ? 1 : 0, after.TransferSubmissions);
        device.Flush();
        Assert.Equal(0, device.DeferredDestroyPendingCount);
        Assert.Equal(device.DeferredDestroyEnqueuedCount, device.DeferredDestroyReclaimedCount);
    }

    [Fact]
    public void CompletedTransferStillSuppliesOneGraphicsMemoryDependency()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        device.Flush();
        var context = device.ProfilingContext;
        bool dedicated = context.HasDedicatedTransferQueue && context.UsesTimelineSync &&
                         context.TransferQueueFamilyIndex != context.QueueFamilyIndex;
        var journal = new VulkanSubmissionJournal(1);
        context.SubmissionJournal = journal;
        uint[] initial = [11, 22, 33, 44];
        var input = device.CreateDeviceLocalStructuredBuffer(MemoryMarshal.AsBytes(initial.AsSpan()), sizeof(uint));
        context.WaitForPendingTransferTimeline();
        Assert.False(context.IsTransferSlotInUse(context.ActiveCommandSlot));
        int afterHostWait = journal.Count;
        context.WaitForPendingTransferTimeline();
        Assert.Equal(afterHostWait, journal.Count);
        var kernel = new ShaderPreviewComputeKernel("CopyWord", "main", new ShaderPreviewStage([], [], []),
            1, 1, 1, [new ShaderPreviewComputeOutput("Result", 1, null)]);
        var pipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel,
            NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, CopyWordShader(true, 2 * sizeof(uint)))));
        var output = device.CreateComputeBuffer(1, sizeof(uint));
        device.BindComputePipeline(pipeline);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        device.SetComputeOutput(1, output);
        device.Dispatch(1, 1, 1);
        Assert.Equal(33u, BinaryPrimitives.ReadUInt32LittleEndian(device.ReadComputeBuffer(output)));
        device.Flush();
        ulong signal = 0;
        int waits = 0;
        foreach (var item in journal.Slice(0, journal.Count).Span)
        {
            if (item.Queue == "transfer")
            {
                Assert.True(item.Signal > 0);
                signal = item.Signal;
            }
            if (item.TransferDependency == 0) continue;
            Assert.Equal("graphics", item.Queue);
            Assert.Equal(signal, item.TransferDependency);
            waits++;
        }
        Assert.Equal(dedicated, signal != 0);
        Assert.Equal(dedicated ? 1 : 0, waits);
        device.DestroyBuffer(input);
        device.DestroyComputeBuffer(output);
        device.DestroyComputePipeline(pipeline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceLocalSparseCopiesPreserveGapsAndPendingReadersAfterDestroy(bool hostWait)
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        Assert.True(device.Capabilities.SupportsBufferRangeUpdate);
        uint[] initial = [11, 22, 33, 44];
        uint[] changed = [55, 66, 77, 88];
        var input = device.CreateDeviceLocalStructuredBuffer(MemoryMarshal.AsBytes(initial.AsSpan()), sizeof(uint));
        var kernel = new ShaderPreviewComputeKernel("CopyWord", "main", new ShaderPreviewStage([], [], []),
            1, 1, 1, [new ShaderPreviewComputeOutput("Result", 1, null)]);

        GpuComputeBufferHandle Capture(int index, bool asyncCompute)
        {
            uint offset = (uint)index * sizeof(uint);
            var pipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, CopyWordShader(true, offset))));
            var result = device.CreateComputeBuffer(1, sizeof(uint));
            device.BindComputePipeline(pipeline);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
            device.SetComputeOutput(1, result);
            if (asyncCompute) device.DispatchAsync(1, 1, 1);
            else device.Dispatch(1, 1, 1);
            return result;
        }

        var beforeDispatch = device.CaptureFrameCounters();
        var pending = Capture(0, device.Capabilities.SupportsAsyncCompute);
        if (device.Capabilities.SupportsAsyncCompute)
        {
            var dispatch = device.CaptureFrameCounters(beforeDispatch);
            Assert.Equal(1, dispatch.ComputeSubmissions);
            if (!device.ProfilingContext.UsesTimelineSync)
            {
                Assert.True(dispatch.GraphicsSemaphoreWaits > 0);
                Assert.True(dispatch.SynchronizationOnlySubmissions >= 2);
            }
        }
        if (hostWait) device.WaitForCompute();
        var beforeCopy = device.CaptureFrameCounters();
        device.UpdateBufferRange(input, sizeof(uint), [101, 0, 0, 0]);
        var sparse = device.UpdateStructuredElements(input, MemoryMarshal.AsBytes(changed.AsSpan()), sizeof(uint), [0, 2, 3]);
        Assert.Equal(3 * sizeof(uint), sparse.Bytes);
        Assert.Equal(2, sparse.Ranges);
        var results = new GpuComputeBufferHandle[initial.Length];
        for (int i = 0; i < results.Length; i++) results[i] = Capture(i, asyncCompute: false);

        device.DestroyBuffer(input);
        Assert.Throws<InvalidOperationException>(() => device.UpdateBufferRange(input, 0, new byte[4]));
        Assert.Equal(initial[0], BinaryPrimitives.ReadUInt32LittleEndian(device.ReadComputeBuffer(pending)));
        uint[] expected = [55, 101, 77, 88];
        for (int i = 0; i < results.Length; i++)
            Assert.Equal(expected[i], BinaryPrimitives.ReadUInt32LittleEndian(device.ReadComputeBuffer(results[i])));
        device.Flush();
        if (device.Capabilities.SupportsAsyncCompute && device.ProfilingContext.UsesTimelineSync)
            Assert.True(device.CaptureFrameCounters(beforeCopy).GraphicsSemaphoreWaits > 0);
        Assert.Equal(0, device.DeferredDestroyPendingCount);
    }

    [Fact]
    public void DeviceLocalPartialUpdatesRejectIncompatibleBuffersAndMalformedRanges()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        byte[] data = new byte[16];
        Assert.Throws<ArgumentException>(() => device.CreateDeviceLocalStructuredBuffer(data, 0));
        Assert.Throws<ArgumentException>(() => device.CreateDeviceLocalStructuredBuffer(data, 3));
        var host = device.CreateBuffer(data, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: 4);
        Assert.Throws<InvalidOperationException>(() => device.UpdateBufferRange(host, 0, data));
        var input = device.CreateDeviceLocalStructuredBuffer(data, 4);
        Assert.Throws<InvalidOperationException>(() => device.MapDynamicBuffer(input));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateBufferRange(input, -1, data));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateBufferRange(input, int.MaxValue, data));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateBufferRange(input, 1, data));
        Assert.Throws<ArgumentException>(() => device.UpdateStructuredElements(input, data, 8, [0]));
        Assert.Throws<ArgumentException>(() => device.UpdateStructuredElements(input, data, 4, [1, 1]));
        Assert.Throws<ArgumentException>(() => device.UpdateStructuredElements(input, data, 4, [2, 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateStructuredElements(input, data, 4, [0, 4]));
        device.UpdateBufferRange(input, data.Length, []);
        Assert.Equal((0, 0), device.UpdateStructuredElements(input, data, 4, []));
        Assert.Equal((8, 1), device.UpdateStructuredElements(input, data, 4, [1, 2]));
        device.DestroyBuffer(input);
        device.Flush();
        Assert.Equal(0, device.DeferredDestroyPendingCount);
    }

    [Fact]
    public void SharedDeviceLeaseForwardsPartialUpdatesAndOwnsTheCreatedBuffers()
    {
        using var pool = new SharedPreviewDevicePool(() => new VulkanPreviewDevice(GraphicsTestProfile.Software));
        using var lease = pool.AcquireLease();
        var proxy = lease.Device;
        var underlying = Assert.IsType<VulkanPreviewDevice>(lease.UnderlyingDevice);
        Assert.True(proxy.Capabilities.SupportsBufferRangeUpdate);
        var writer = Assert.IsAssignableFrom<IPreviewBufferRangeWriter>(proxy.BufferRangeWriter);
        Assert.Same(proxy, writer);
        GpuBufferHandle input;
        GpuIndirectBufferHandle args;
        using (proxy.EnterContextScope())
        {
            input = proxy.CreateDeviceLocalStructuredBuffer(new byte[16], 4);
            proxy.UpdateBufferRange(input, 4, [1, 2, 3, 4]);
            Assert.Equal((8, 2), writer.UpdateStructuredElements(input, new byte[16], 4, [0, 2]));
            var mapped = proxy.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);
            Assert.True(writer.CanRewindConstantBuffer(mapped));
            Assert.False(writer.CanRewindConstantBuffer(input));
            var before = underlying.CaptureFrameCounters();
            nint address = proxy.MapDynamicBuffer(mapped);
            try
            {
                Marshal.WriteInt32(address, sizeof(int), 101);
                writer.RecordMappedWrite(mapped, sizeof(int), sizeof(int));
            }
            finally
            {
                proxy.UnmapDynamicBuffer(mapped);
            }
            Assert.Equal((long)sizeof(int), underlying.CaptureFrameCounters(before).MappedBytesWritten);
            args = proxy.CreateIndirectArgumentsBuffer(2);
            proxy.UpdateIndirectArgumentsBufferRange(args, 1, [3, 1, 0, 0, 0], noOverwrite: false);
            Assert.Equal(5L * sizeof(uint), underlying.IndirectArgumentUploadBytes);
        }
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => proxy.UpdateBufferRange(input, 0, new byte[4]));
        Assert.Throws<ObjectDisposedException>(() => writer.UpdateStructuredElements(input, new byte[16], 4, [1]));
        Assert.Throws<ObjectDisposedException>(() => writer.RecordMappedWrite(input, 0, 4));
        Assert.Throws<ObjectDisposedException>(() => writer.CanRewindConstantBuffer(input));
        Assert.Throws<ObjectDisposedException>(() =>
            proxy.UpdateIndirectArgumentsBufferRange(args, 0, new uint[5], noOverwrite: false));
        using (underlying.EnterContextScope())
        {
            Assert.Throws<InvalidOperationException>(() => underlying.UpdateBufferRange(input, 0, new byte[4]));
            Assert.Throws<KeyNotFoundException>(() =>
                underlying.UpdateIndirectArgumentsBufferRange(args, 0, new uint[5], noOverwrite: false));
        }
    }
}
