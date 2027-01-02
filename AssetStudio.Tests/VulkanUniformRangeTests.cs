using System;
using NumericsVector4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class VulkanUniformRangeTests
{
    [Fact]
    public void PhysicalLayoutDoesNotIdentifyTheSourceRegistersOfDifferentShaders()
    {
        var binding = new MergedDescriptorBinding(0, 3, VulkanApi.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC,
            1, VulkanApi.VK_SHADER_STAGE_FRAGMENT_BIT, default, [ShaderPreviewProgramKind.Pixel],
            0, false, true, 3);
        var native = new MergedDescriptorSet(0, [binding]);
        Assert.True(native.HasSameSources(new(0, [binding with { Stages = [ShaderPreviewProgramKind.Pixel] }])));
        Assert.False(native.HasSameSources(new(0, [binding with { SourceSlot = 0 }])));
        Assert.False(native.HasSameSources(new(0, [binding with { FromDxbc = true }])));
        Assert.False(native.HasSameSources(new(0, [binding with { Stages = [ShaderPreviewProgramKind.Vertex] }])));
        Assert.False(native.HasSameSources(new(0, [binding with { Strict = false }])));
        Assert.False(native.HasSameSources(null));
    }

    [Fact]
    public void RejectedInstanceCannotChangeTheActiveDescriptorBindings()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        int stride = device.Capabilities.ConstantBufferOffsetAlignment;
        byte[] bytes = new byte[2 * stride];
        WriteColor(bytes, 0, new NumericsVector4(1, 0, 0, 1));
        WriteColor(bytes, stride, new NumericsVector4(0, 1, 0, 1));
        var buffer = device.CreateBuffer(bytes, PreviewBufferKind.Constant);
        Draw(device, target, pipeline, buffer, 0, 0, 16);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, buffer, stride, 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.DrawIndexedInstanced(3, 1, startInstance: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.DrawIndexed(3, startIndex: -1));
        Assert.Equal(0, device.DynamicOffsetReuses);
        Draw(device, target, pipeline, buffer, 1, stride, 16);
        var pixels = device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm);
        AssertColor(pixels, 0, 255, 0, 0);
        AssertColor(pixels, 1, 0, 255, 0);
    }

    [Fact]
    public unsafe void DirectWritesRetainBindingNumbersAndIndependentArrayCursors()
    {
        static MergedDescriptorBinding Binding(int slot, uint type, int count) =>
            new(0, slot, type, count, 0, default, [], 0, false, false, slot);
        MergedDescriptorBinding[] bindings =
        [
            Binding(0, VulkanApi.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, 2),
            Binding(3, VulkanApi.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 3),
            Binding(7, VulkanApi.VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER, 2),
            Binding(8, VulkanApi.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1),
            Binding(9, VulkanApi.VK_DESCRIPTOR_TYPE_SAMPLER, 1),
            Binding(11, VulkanApi.VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, 1)
        ];
        var writes = new VulkanApi.VkWriteDescriptorSet[bindings.Length];
        VulkanApi.VkDescriptorBufferInfo* buffers = stackalloc VulkanApi.VkDescriptorBufferInfo[3];
        VulkanApi.VkDescriptorImageInfo* images = stackalloc VulkanApi.VkDescriptorImageInfo[4];
        ulong* views = stackalloc ulong[3];
        VulkanPreviewDevice.PopulateDirectWrites(bindings, 42, buffers, images, views, writes);
        for (int i = 0; i < bindings.Length; i++)
        {
            Assert.Equal(42UL, writes[i].DstSet);
            Assert.Equal((uint)bindings[i].Binding, writes[i].DstBinding);
            Assert.Equal((uint)bindings[i].DescriptorCount, writes[i].DescriptorCount);
            Assert.Equal(bindings[i].DescriptorType, writes[i].DescriptorType);
        }
        Assert.True(writes[0].PBufferInfo == buffers && writes[3].PBufferInfo == buffers + 2);
        Assert.True(writes[1].PImageInfo == images && writes[4].PImageInfo == images + 3);
        Assert.True(writes[2].PTexelBufferView == views && writes[5].PTexelBufferView == views + 2);
    }

    [Fact]
    public void RecycledDescriptorSlotsRequireExactKeysAndLiveResources()
    {
        var entry = new VulkanPersistentDescriptorCache.TransientSet(1);
        ulong[] key = [7, 0, 16];
        Assert.False(entry.Matches(0, key));
        entry.BeginWrite(key);
        Assert.False(entry.Matches(0, key));
        entry.CommitWrite(0);
        key[2] = 32;
        Assert.False(entry.Matches(0, key));
        Assert.True(entry.Matches(0, [7, 0, 16]));
        Assert.False(entry.Matches(1, [7, 0, 16]));
        Assert.False(entry.Matches(0, [7, 0]));
        entry.BeginWrite(key);
        Assert.False(entry.Matches(0, [7, 0, 16]));
        Assert.False(entry.Matches(0, key));
    }

    [Fact]
    public void CompletedSlotKeepsTheNativeWriteAcrossFramesUntilBufferDestruction()
    {
        using var device = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software) { FrameContexts = 1 });
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        int stride = device.Capabilities.ConstantBufferOffsetAlignment;
        byte[] bytes = new byte[2 * stride];
        WriteColor(bytes, 0, new NumericsVector4(1, 0, 0, 1));
        WriteColor(bytes, stride, new NumericsVector4(0, 1, 0, 1));
        var buffer = device.CreateBuffer(bytes, PreviewBufferKind.Constant, mutable: true);
        Draw(device, target, pipeline, buffer, 0, 0, 16);
        AssertColor(device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm), 0, 255, 0, 0);
        long writes = device.DescriptorWrites;
        Assert.True(writes > 0);
        Draw(device, target, pipeline, buffer, 1, stride, 16);
        AssertColor(device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm), 1, 0, 255, 0);
        Assert.Equal(writes, device.DescriptorWrites);
        Draw(device, target, pipeline, buffer, 2, 0, 32);
        AssertColor(device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm), 2, 255, 0, 0);
        Assert.True(device.DescriptorWrites > writes);
        writes = device.DescriptorWrites;
        device.DestroyBuffer(buffer);
        WriteColor(bytes, 0, new NumericsVector4(0, 0, 1, 1));
        var replacement = device.CreateBuffer(bytes, PreviewBufferKind.Constant, mutable: true);
        Draw(device, target, pipeline, replacement, 2, 0, 32);
        AssertColor(device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm), 2, 0, 0, 255);
        Assert.True(device.DescriptorWrites > writes);
    }

    [Fact]
    public void OffsetOnlyChangesReuseTheBoundSetUntilBackingOrRangeChanges()
    {
        using var device = new VulkanPreviewDevice(forceSoftware: GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        int stride = device.Capabilities.ConstantBufferOffsetAlignment;
        byte[] bytes = new byte[3 * stride];
        WriteColor(bytes, 0, new NumericsVector4(1, 0, 0, 1));
        WriteColor(bytes, stride, new NumericsVector4(0, 1, 0, 1));
        WriteColor(bytes, stride * 2, new NumericsVector4(0, 0, 1, 1));
        var buffer = device.CreateBuffer(bytes, PreviewBufferKind.Constant, mutable: true);
        Draw(device, target, pipeline, buffer, 0, 0, 16);
        long writes = device.DescriptorWrites;
        Draw(device, target, pipeline, buffer, 1, stride, 16);
        Assert.Equal(1, device.DynamicOffsetReuses);
        Assert.Equal(writes, device.DescriptorWrites);
        Assert.Equal(2, device.DynamicOffsetsBound);

        Draw(device, target, pipeline, buffer, 2, stride * 2, 16);
        Assert.Equal(2, device.DynamicOffsetReuses);
        Assert.Equal(2, device.CaptureFrameCounters().DirectOffsetDraws);
        WriteColor(bytes, 0, NumericsVector4.One);
        device.UpdateBuffer(buffer, bytes);
        Draw(device, target, pipeline, buffer, 3, 0, 32);
        Assert.Equal(2, device.DynamicOffsetReuses);
        Assert.True(device.DescriptorWrites > writes);
        byte[] pixels = device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm);
        AssertColor(pixels, 0, 255, 0, 0);
        AssertColor(pixels, 1, 0, 255, 0);
        AssertColor(pixels, 2, 0, 0, 255);
        AssertColor(pixels, 3, 255, 255, 255);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnalignedUniformRangesPreserveExactBytesAcrossUpdates(bool deviceLocal)
    {
        using var device = new VulkanPreviewDevice(forceSoftware: GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        byte[] bytes = new byte[64];
        WriteColor(bytes, 4, new NumericsVector4(1, 0, 0, 1));
        var buffer = deviceLocal
            ? device.CreateGpuWritableConstantBuffer(bytes.Length)
            : device.CreateBuffer(bytes, PreviewBufferKind.Constant, mutable: true);
        if (deviceLocal) device.UpdateBuffer(buffer, bytes);
        Draw(device, target, pipeline, buffer, 0, 4, 16);
        WriteColor(bytes, 4, new NumericsVector4(0, 0, 1, 1));
        device.UpdateBuffer(buffer, bytes);
        Draw(device, target, pipeline, buffer, 1, 4, 16);
        Assert.Equal(2, device.UniformRepacks);
        Assert.Equal(0, device.DynamicOffsetReuses);
        Assert.Equal(0, device.Stats.Submissions);
        device.DestroyBuffer(buffer);
        byte[] pixels = device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm);
        AssertColor(pixels, 0, 255, 0, 0);
        AssertColor(pixels, 1, 0, 0, 255);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceCopyInvalidatesAnUnalignedUniformSnapshotWithinTheBatch(bool deviceLocal)
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        byte[] data = new byte[32];
        WriteColor(data, 0, new NumericsVector4(1, 0, 0, 1));
        WriteColor(data, 16, new NumericsVector4(0, 1, 0, 1));
        var source = device.CreateComputeBuffer(2, 16);
        ((IPreviewComputeReadback)device).WriteComputeBuffer(source, data);
        var destination = deviceLocal ? device.CreateGpuWritableConstantBuffer(32)
            : device.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);
        for (int i = 0; i < 2; i++)
        {
            device.CopyBufferRegion(source, i * 16, destination, 4, 16);
            Draw(device, target, pipeline, destination, i, 4, 16);
        }
        Assert.Equal(2, device.UniformRepacks);
        var pixels = device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm);
        AssertColor(pixels, 0, 255, 0, 0);
        AssertColor(pixels, 1, 0, 255, 0);
    }

    [Fact]
    public void InvalidRangeDoesNotTruncateOrReuseAnEarlierDescriptor()
    {
        using var device = new VulkanPreviewDevice(forceSoftware: GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var (target, pipeline) = PrepareDraw(device);
        int stride = device.Capabilities.ConstantBufferOffsetAlignment;
        var buffer = device.CreateBuffer(new byte[stride + 8], PreviewBufferKind.Constant);
        Draw(device, target, pipeline, buffer, 0, 0, 16);
        Assert.Throws<InvalidOperationException>(() => Draw(device, target, pipeline, buffer, 1, stride, 16));
        Assert.Equal(0, device.DynamicOffsetReuses);
        Draw(device, target, pipeline, buffer, 1, 0, 16);
        _ = device.ReadPixels(target, 32, 8, PreviewTextureFormat.Rgba8Unorm);
    }

    private static (GpuTextureHandle Target, GpuGraphicsPipelineHandle Pipeline) PrepareDraw(VulkanPreviewDevice device)
    {
        var target = device.CreateTexture(new PreviewTextureDesc(32, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pipeline = VulkanPerformanceOptimizationTests.CreateSolidColorUboPipeline(device);
        var vertices = device.CreateBuffer<float>([-1, -1, 0, 3, -1, 0, -1, 3, 0], PreviewBufferKind.Vertex);
        var indices = device.CreateBuffer<uint>([0, 1, 2], PreviewBufferKind.Index);
        device.SetGeometry(vertices, indices, 12, PreviewPrimitiveTopology.TriangleList);
        device.ClearColor(target, NumericsVector4.Zero);
        device.ResetStats();
        return (target, pipeline);
    }

    private static void Draw(VulkanPreviewDevice device, GpuTextureHandle target, GpuGraphicsPipelineHandle pipeline,
        GpuBufferHandle buffer, int strip, int offset, int size)
    {
        device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, strip * 8, 0, 8, 8));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, buffer, offset, size);
        device.DrawIndexed(3);
    }

    private static void WriteColor(byte[] bytes, int offset, NumericsVector4 color) =>
        MemoryMarshal.Write(bytes.AsSpan(offset), in color);

    private static void AssertColor(byte[] pixels, int strip, byte red, byte green, byte blue)
    {
        int index = (4 * 32 + strip * 8 + 4) * 4;
        Assert.Equal(new byte[] { red, green, blue, 255 }, pixels.AsSpan(index, 4).ToArray());
    }
}
