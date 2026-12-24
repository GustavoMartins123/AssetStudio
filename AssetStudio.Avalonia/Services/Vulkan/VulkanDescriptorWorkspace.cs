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
    internal VkWriteDescriptorSet[] ScratchWrites = new VkWriteDescriptorSet[32];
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

    internal void ClearScratch()
    {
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
        if (ScratchWrites.Length < writeCount) ScratchWrites = new VkWriteDescriptorSet[Math.Max(writeCount, ScratchWrites.Length * 2)];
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
