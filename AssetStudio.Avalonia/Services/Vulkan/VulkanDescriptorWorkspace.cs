using System;
using System.Collections.Generic;
using System.Linq;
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

    internal readonly ulong[] ScratchDescriptorSets = new ulong[32];

    internal readonly List<ulong> BatchDescriptorKeyScratch = new(64);

    internal void EnsureCapacity(int entries, int writeCount)
    {
        if (ScratchBufInfos.Length < entries) ScratchBufInfos = new VkDescriptorBufferInfo[Math.Max(entries, ScratchBufInfos.Length * 2)];
        if (ScratchImgInfos.Length < entries) ScratchImgInfos = new VkDescriptorImageInfo[Math.Max(entries, ScratchImgInfos.Length * 2)];
        if (ScratchWrites.Length < writeCount) ScratchWrites = new VkWriteDescriptorSet[Math.Max(writeCount, ScratchWrites.Length * 2)];
    }
}
