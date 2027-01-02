#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed partial class VulkanBufferAndDescriptorRegressionTests(ITestOutputHelper output)
{
    [Fact]
    public void DynamicOffsetsKeepTheEntireRangeAcrossCacheHitsAndRenderPassResets()
    {
        var state = new VulkanRenderPassState();
        var offsets = new uint[97];
        for (int i = 0; i < offsets.Length; i++) offsets[i] = (uint)i * 256;

        foreach (int count in new[] { 32, 33, 65, 97 })
        {
            state.CacheDynamicOffsets(offsets.AsSpan(0, count));
            Assert.Equal(count, state.ShadowDynamicOffsetCount);
            Assert.True(state.MatchesDynamicOffsets(offsets.AsSpan(0, count)));
            Assert.True(state.MatchesDynamicOffsets(state.ShadowDynamicOffsets.AsSpan(0, count)));
            offsets[count - 1] += 256;
            Assert.False(state.MatchesDynamicOffsets(offsets.AsSpan(0, count)));
            Assert.False(state.MatchesDynamicOffsets(offsets.AsSpan(0, count - 1)));
        }

        var storage = state.ShadowDynamicOffsets;
        state.Reset();
        Assert.Equal(0, state.ShadowDynamicOffsetCount);
        Assert.True(state.MatchesDynamicOffsets([]));
        state.CacheDynamicOffsets(offsets);
        Assert.Same(storage, state.ShadowDynamicOffsets);
        Assert.True(state.MatchesDynamicOffsets(offsets));
    }

    [Fact]
    public void ComputeReadProtectsOnlyItsPhysicalBackingAndPreservesTheGraphicsFence()
    {
        var buffer = new VkBufferResource(17, default, PreviewBufferKind.Constant, 16, 16, 0, true, 0);
        buffer.RecordDescriptorUse(17, graphicsSequence: 3, computeSequence: 0);
        buffer.RecordDescriptorUse(17, graphicsSequence: 4, computeSequence: 11);
        Assert.Equal(3UL, buffer.LastUsedInBatchSeq);
        Assert.True(buffer.IsReadByCompute(17, 11));
        Assert.False(buffer.IsReadByCompute(18, 11));
        Assert.False(buffer.IsReadByCompute(17, 0));
        Assert.False(buffer.IsReadByCompute(17, 12));

        buffer.RecordDescriptorUse(18, graphicsSequence: 4, computeSequence: 12);
        Assert.False(buffer.IsReadByCompute(17, 12));
        Assert.True(buffer.IsReadByCompute(18, 12));
        buffer.RecordDescriptorUse(18, graphicsSequence: 5, computeSequence: 0);
        Assert.Equal(5UL, buffer.LastUsedInBatchSeq);
        Assert.True(buffer.IsReadByCompute(18, 12));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrowAfterDiscardRetiresEachBackingOnceAndKeepsTheNewData(bool discardAgain)
    {
        if (!HasVulkan()) return;
        using var device = new VulkanPreviewDevice();
        using var scope = device.EnterContextScope();
        var (input, result) = BindCopyKernel(device, structured: false);
        int enqueued = device.DeferredDestroyEnqueuedCount;
        int reclaimed = device.DeferredDestroyReclaimedCount;
        device.Dispatch(1, 1, 1);
        nint firstDiscard = device.MapDynamicBuffer(input);
        Assert.NotEqual(nint.Zero, firstDiscard);
        device.UnmapDynamicBuffer(input);

        var larger = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(larger, 29);
        device.UpdateBuffer(input, larger);
        Assert.Equal(enqueued + 2, device.DeferredDestroyEnqueuedCount);
        device.Dispatch(1, 1, 1);
        if (discardAgain)
        {
            nint afterGrowth = device.MapDynamicBuffer(input);
            Assert.NotEqual(nint.Zero, afterGrowth);
            Marshal.WriteInt32(afterGrowth, 71);
            device.UnmapDynamicBuffer(input);
        }

        device.DestroyBuffer(input);
        device.DestroyBuffer(input);
        int total = discardAgain ? 4 : 3;
        Assert.Equal(enqueued + total, device.DeferredDestroyEnqueuedCount);
        Assert.Equal(29, BinaryPrimitives.ReadInt32LittleEndian(device.ReadComputeBuffer(result)));
        device.Flush();
        Assert.Equal(reclaimed + total, device.DeferredDestroyReclaimedCount);
        Assert.Equal(0, device.DeferredDestroyPendingCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsyncDispatchKeepsItsInputUntilItsFenceAndReusesItAfterward(bool structured)
    {
        if (!HasVulkan()) return;
        using var device = new VulkanPreviewDevice();
        if (!device.Capabilities.SupportsAsyncCompute)
        {
            output.WriteLine($"A second compute queue is unavailable on {device.AdapterName}.");
            return;
        }
        using var scope = device.EnterContextScope();
        var (input, result) = BindCopyKernel(device, structured);
        var unrelated = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        nint idle = MapAndWrite(device, unrelated, 3);
        nint original = MapAndWrite(device, input, 41);
        device.Flush();
        device.ResetStats();

        device.DispatchAsync(1, 1, 1);
        Assert.Equal(idle, MapAndWrite(device, unrelated, 5));
        nint alternate = MapAndWrite(device, input, 73);
        Assert.NotEqual(original, alternate);
        Assert.Equal(0, device.Stats.GpuWaits);
        device.WaitForCompute();
        Assert.Equal(41, BinaryPrimitives.ReadInt32LittleEndian(device.ReadComputeBuffer(result)));

        device.DispatchAsync(1, 1, 1);
        Assert.Equal(original, MapAndWrite(device, input, 97));
        device.WaitForCompute();
        Assert.Equal(73, BinaryPrimitives.ReadInt32LittleEndian(device.ReadComputeBuffer(result)));
    }

    private bool HasVulkan()
    {
        if (VulkanPreviewDevice.IsAvailable(out string? reason)) return true;
        output.WriteLine($"Vulkan unavailable: {reason}");
        return false;
    }

    private static nint MapAndWrite(VulkanPreviewDevice device, GpuBufferHandle input, int value)
    {
        nint pointer = device.MapDynamicBuffer(input);
        Assert.NotEqual(nint.Zero, pointer);
        Marshal.WriteInt32(pointer, value);
        device.UnmapDynamicBuffer(input);
        return pointer;
    }

    private static (GpuBufferHandle Input, GpuComputeBufferHandle Result) BindCopyKernel(
        VulkanPreviewDevice device, bool structured)
    {
        var input = device.CreateBuffer(new byte[16],
            structured ? PreviewBufferKind.StructuredShaderResource : PreviewBufferKind.Constant,
            mutable: true, structureStride: structured ? sizeof(uint) : 0);
        var result = device.CreateComputeBuffer(1, sizeof(uint));
        var kernel = new ShaderPreviewComputeKernel("CopyWord", "main", new ShaderPreviewStage([], [], []),
            1, 1, 1, [new ShaderPreviewComputeOutput("Result", 1, null)]);
        var pipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel,
            NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, CopyWordShader(structured))));
        device.BindComputePipeline(pipeline);
        if (structured) device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        else device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        device.SetComputeOutput(1, result);
        return (input, result);
    }

    // SPIR-V 1.0 for a single invocation copying one uint from binding 0 to the SSBO at binding 1.
    private static byte[] CopyWordShader(bool structured, uint byteOffset = 0)
    {
        var words = new List<uint> { 0x07230203, 0x00010000, 0, 17, 0 };
        void Op(uint code, params uint[] args)
        {
            words.Add(((uint)(args.Length + 1) << 16) | code);
            words.AddRange(args);
        }
        Op(17, 1);                       // Capability Shader
        Op(14, 0, 1);                    // MemoryModel Logical GLSL450
        Op(15, 5, 12, 0x6e69616d, 0);    // EntryPoint GLCompute %12 "main"
        Op(16, 12, 17, 1, 1, 1);         // LocalSize
        Op(71, 5, structured ? 3u : 2u); // BufferBlock or Block
        Op(71, 6, 3);                    // BufferBlock
        Op(72, 5, 0, 35, byteOffset);    // Member offsets
        Op(72, 6, 0, 35, 0);
        Op(71, 10, 34, 0); Op(71, 10, 33, 0);
        Op(71, 11, 34, 0); Op(71, 11, 33, 1);
        Op(19, 1); Op(33, 2, 1);         // void and function type
        Op(21, 3, 32, 0); Op(43, 3, 4, 0);
        Op(30, 5, 3); Op(30, 6, 3);      // input and output structs
        Op(32, 7, 2, 5); Op(32, 8, 2, 6); Op(32, 9, 2, 3);
        Op(59, 7, 10, 2); Op(59, 8, 11, 2);
        Op(54, 1, 12, 0, 2); Op(248, 13);
        Op(65, 9, 14, 10, 4); Op(61, 3, 15, 14); // load input[0]
        Op(65, 9, 16, 11, 4); Op(62, 16, 15);    // store output[0]
        Op(253); Op(56);
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).ToArray();
    }
}
