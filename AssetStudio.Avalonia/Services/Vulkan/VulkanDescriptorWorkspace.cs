using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VulkanDescriptorWorkspace
{
    internal uint[] ScratchDynamicOffsets = new uint[32];

    // Reusable per-draw scratch storage (eliminates per-draw heap allocations)
    internal VkDescriptorBufferInfo[] ScratchBufInfos = new VkDescriptorBufferInfo[64];
    internal VkDescriptorImageInfo[] ScratchImgInfos = new VkDescriptorImageInfo[64];
    internal ulong[] ScratchTexelBufferViews = new ulong[32];
    internal byte[] ScratchTemplateData = new byte[4096];
    internal VkWriteDescriptorSet[] ScratchWrites = new VkWriteDescriptorSet[32];
    internal readonly List<(int Index, PersistentDescriptorSlot Slot)> BindlessChanges = new();
    internal readonly List<VkCopyDescriptorSet> BindlessCopies = new();
    internal readonly List<VkTextureResource> ScratchSampledTextures = new(32);
    internal readonly List<VkTextureResource> ScratchStorageTextures = new(16);
    internal readonly List<VkSamplerResource> ScratchSamplers = new(16);
    internal readonly List<(VkBufferResource Buffer, ulong ActiveBacking)> ScratchBuffers = new(16);
    internal readonly List<VkComputeBufferResource> ScratchComputeBuffers = new(8);
    internal readonly List<VkAppendBufferResource> ScratchAppendBuffers = new(4);
    internal readonly List<IndirectBuffer> ScratchIndirectBuffers = new(4);
    internal readonly List<PersistentBindlessSet> ScratchPersistentBindlessSets = new(4);

    internal ulong[] ScratchDescriptorSets = new ulong[32];
    internal byte[] ScratchSetUnpackedFallbackMask = new byte[32];
    internal int[] ScratchSetDynamicOffsetStarts = new int[32];
    internal int[] ScratchSetDynamicOffsetCounts = new int[32];

    internal readonly List<ulong> BatchDescriptorKeyScratch = new(64);
    internal readonly List<ulong> PersistentBuffersScratch = new(16);
    internal readonly List<ulong> PersistentImageViewsScratch = new(32);
    internal readonly List<ulong> PersistentSamplersScratch = new(16);
    internal readonly List<ulong> PersistentTexelViewsScratch = new(8);

    internal bool ForAsyncCompute { get; private set; }

    internal void ClearScratch(bool asynchronous = false)
    {
        ForAsyncCompute = asynchronous;
        ScratchSampledTextures.Clear();
        ScratchStorageTextures.Clear();
        ScratchSamplers.Clear();
        ScratchBuffers.Clear();
        ScratchComputeBuffers.Clear();
        ScratchAppendBuffers.Clear();
        ScratchIndirectBuffers.Clear();
        ScratchPersistentBindlessSets.Clear();
    }

    internal void EnsureCapacity(int entries, int writeCount)
    {
        if (ScratchBufInfos.Length < entries) ScratchBufInfos = new VkDescriptorBufferInfo[Math.Max(entries, ScratchBufInfos.Length * 2)];
        if (ScratchImgInfos.Length < entries) ScratchImgInfos = new VkDescriptorImageInfo[Math.Max(entries, ScratchImgInfos.Length * 2)];
        if (ScratchTexelBufferViews.Length < entries) ScratchTexelBufferViews = new ulong[Math.Max(entries, ScratchTexelBufferViews.Length * 2)];
        if (ScratchWrites.Length < writeCount) ScratchWrites = new VkWriteDescriptorSet[Math.Max(writeCount, ScratchWrites.Length * 2)];
    }

    internal void EnsureTemplateCapacity(int byteCount)
    {
        if (ScratchTemplateData.Length < byteCount)
        {
            ScratchTemplateData = new byte[Math.Max(byteCount, ScratchTemplateData.Length * 2)];
        }
    }

    internal void EnsureSetCapacity(int setCount)
    {
        if (ScratchDescriptorSets.Length < setCount)
        {
            int newSize = Math.Max(setCount, ScratchDescriptorSets.Length * 2);
            ScratchDescriptorSets = new ulong[newSize];
        }
        if (ScratchSetUnpackedFallbackMask.Length < setCount)
        {
            int newSize = Math.Max(setCount, ScratchSetUnpackedFallbackMask.Length * 2);
            ScratchSetUnpackedFallbackMask = new byte[newSize];
            ScratchSetDynamicOffsetStarts = new int[newSize];
            ScratchSetDynamicOffsetCounts = new int[newSize];
        }
    }
}
