using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct PersistentDescriptorSlot(bool Valid, bool IsBuffer, ulong HandleA, ulong HandleB, ulong Extra, bool HadPriorBinding = false);

internal sealed class PersistentBindlessSet(ulong pool, ulong set, int slotCount, bool usesUpdateAfterBind, bool hasBuffers)
{
    public ulong Pool { get; } = pool;
    public ulong Set { get; } = set;
    public bool UsesUpdateAfterBind { get; } = usesUpdateAfterBind;
    public bool HasBuffers { get; } = hasBuffers;
    public PersistentDescriptorSlot[] Slots { get; } = new PersistentDescriptorSlot[slotCount];
    public ulong LastUsedInBatchSeq { get; set; }
    public ulong ValidatedGeneration { get; set; }
    public List<VkTextureResource> CachedSampledTextures { get; } = new();
    public List<VkTextureResource> CachedStorageTextures { get; } = new();

    public void InvalidateImageView(ulong imageView)
    {
        bool changed = false;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (Slots[i].Valid && !Slots[i].IsBuffer && Slots[i].HandleA == imageView)
            {
                Slots[i] = new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true);
                changed = true;
            }
        }
        if (changed)
        {
            ValidatedGeneration = 0;
            CachedSampledTextures.Clear();
            CachedStorageTextures.Clear();
        }
    }

    public void InvalidateBuffer(ulong buffer)
    {
        bool changed = false;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (Slots[i].Valid && Slots[i].IsBuffer && Slots[i].HandleA == buffer)
            {
                Slots[i] = new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true);
                changed = true;
            }
        }
        if (changed)
        {
            ValidatedGeneration = 0;
            CachedSampledTextures.Clear();
            CachedStorageTextures.Clear();
        }
    }

    public void InvalidateSampler(ulong sampler)
    {
        bool changed = false;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (Slots[i].Valid && !Slots[i].IsBuffer && Slots[i].HandleB == sampler)
            {
                Slots[i] = new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true);
                changed = true;
            }
        }
        if (changed)
        {
            ValidatedGeneration = 0;
            CachedSampledTextures.Clear();
            CachedStorageTextures.Clear();
        }
    }
}
