using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Owns live handle mappings. Removal transfers native ownership to retirement or an external consumer.</summary>
internal sealed unsafe class VulkanDeviceResources
{
    internal int NextHandleId = 1;

    internal readonly Dictionary<int, IndirectBuffer> IndirectBuffers = new();

    internal readonly Dictionary<int, VkBufferResource> Buffers = new();
    internal readonly HashSet<VkBufferResource> RingBackedBuffers = new();
    internal readonly HashSet<VkBufferResource> OrphanedBackingRingBuffers = new();
    internal readonly HashSet<VkBufferResource> ShrinkCandidateBuffers = new();
    internal readonly HashSet<VkBufferResource> PendingTransferAcquireBuffers = new();
    internal readonly HashSet<VkTextureResource> PendingTransferAcquireTextures = new();
    internal readonly Dictionary<int, VkComputeBufferResource> ComputeBuffers = new();
    internal readonly Dictionary<int, VkAppendBufferResource> AppendBuffers = new();
    internal readonly Dictionary<int, VkTextureResource> Textures = new();
    internal readonly Dictionary<int, VkSamplerResource> Samplers = new();
    internal readonly Dictionary<int, VkGraphicsPipelineResource> GraphicsPipelines = new();
    internal readonly Dictionary<int, VkComputePipelineResource> ComputePipelines = new();

    // Dummy fallback resources for optional/unbound shader descriptors
    internal ulong DefaultSampler;
    internal ulong DummyBuffer;
    internal VulkanMemoryAllocation DummyBufferAlloc;
    internal readonly Dictionary<ShaderPreviewTextureDimension, VkTextureResource> DummyTextures = new();
    internal VkTextureResource? DummyStorageTexture;

    internal VkBufferResource GetBuffer(GpuBufferHandle handle) =>
        Buffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan buffer handle {handle.Id}.");

    internal VkComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        ComputeBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute buffer handle {handle.Id}.");

    internal VkAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        AppendBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan append buffer handle {handle.Id}.");

    internal VkTextureResource GetTexture(GpuTextureHandle handle) =>
        Textures.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan texture handle {handle.Id}.");

    internal VkSamplerResource GetSampler(GpuSamplerHandle handle) =>
        Samplers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan sampler handle {handle.Id}.");

    internal VkGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        GraphicsPipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan graphics pipeline handle {handle.Id}.");

    internal VkComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle) =>
        ComputePipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute pipeline handle {handle.Id}.");

    internal void ReleasePipelines(VulkanResourceRetirement retirement)
    {
        foreach (var gp in GraphicsPipelines.Values) retirement.DestroyGraphicsPipelineResources(gp);
        foreach (var cp in ComputePipelines.Values) retirement.DestroyComputePipelineResources(cp);
        GraphicsPipelines.Clear();
        ComputePipelines.Clear();
    }

    internal void ReleaseImagesAndBuffers(VulkanContext context, VulkanResourceRetirement retirement)
    {
        foreach (var s in Samplers.Values)
            if (s.Sampler != 0) context.Api.DestroySampler(context.Device, s.Sampler, null);
        if (DefaultSampler != 0) context.Api.DestroySampler(context.Device, DefaultSampler, null);
        Samplers.Clear();
        DefaultSampler = 0;

        foreach (var tex in Textures.Values) retirement.DestroyTextureResource(tex);
        foreach (var dummy in DummyTextures.Values) retirement.DestroyTextureResource(dummy);
        if (DummyStorageTexture != null) retirement.DestroyTextureResource(DummyStorageTexture);
        Textures.Clear();
        DummyTextures.Clear();
        DummyStorageTexture = null;

        foreach (var args in IndirectBuffers.Values)
        {
            args.MappedPtr = null;
            retirement.DestroyBuffer(args.Buffer, args.Allocation);
        }
        IndirectBuffers.Clear();
        foreach (var b in Buffers.Values)
        {
            if (b.BackingRing != null)
            {
                foreach (var slice in b.BackingRing) retirement.DestroyBuffer(slice.Buffer, slice.Allocation);
                b.BackingRing.Clear();
            }
            else retirement.DestroyBuffer(b.Buffer, b.Allocation);
            b.MappedPtr = null;
        }
        Buffers.Clear();
        RingBackedBuffers.Clear();
        OrphanedBackingRingBuffers.Clear();
        ShrinkCandidateBuffers.Clear();
        PendingTransferAcquireBuffers.Clear();
        PendingTransferAcquireTextures.Clear();
        foreach (var cb in ComputeBuffers.Values)
        {
            cb.MappedPtr = null;
            retirement.DestroyBuffer(cb.Buffer, cb.Allocation);
        }
        ComputeBuffers.Clear();
        foreach (var ab in AppendBuffers.Values)
        {
            retirement.DestroyBuffer(ab.CounterBuffer, ab.CounterAllocation);
            retirement.DestroyBuffer(ab.DataBuffer, ab.DataAllocation);
        }
        AppendBuffers.Clear();
        retirement.DestroyBuffer(DummyBuffer, DummyBufferAlloc);
        DummyBuffer = 0;
        DummyBufferAlloc = default;
    }
}
