using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private ulong ResolvePersistentBindlessSet(
        ulong setLayout,
        MergedDescriptorSet mergedSet,
        int totalEntries,
        VulkanDescriptorCounts requiredCounts,
        bool usesUpdateAfterBind,
        ref PersistentBindlessSet? persistent,
        bool isCompute,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures)
    {
        bool pureBindlessSet = mergedSet.SetIndex >= 1 && (persistent?.HasBuffers != true);
        ulong trackedGen = pureBindlessSet ? _bindlessBindingGeneration : _bindingGeneration;

        if (persistent == null)
        {
            var (pool, set) = _context.AllocateDescriptorSet(setLayout, requiredCounts, updateAfterBind: usesUpdateAfterBind);
            bool hasBuffers = false;
            for (int i = 0; i < mergedSet.Bindings.Length; i++)
            {
                if (mergedSet.Bindings[i].DescriptorType is VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER or VK_DESCRIPTOR_TYPE_STORAGE_BUFFER)
                {
                    hasBuffers = true;
                    break;
                }
            }
            persistent = new PersistentBindlessSet(pool, set, totalEntries, usesUpdateAfterBind, hasBuffers);
            pureBindlessSet = mergedSet.SetIndex >= 1 && !hasBuffers;
            trackedGen = pureBindlessSet ? _bindlessBindingGeneration : _bindingGeneration;
            _descriptorSetsAllocated++;
        }
        else
        {
            _descriptorSetsReused++;
            if (persistent.ValidatedGeneration == trackedGen &&
                (!persistent.HasBuffers || (_batch.IsOpen && persistent.LastUsedInBatchSeq == _batch.Sequence)))
            {
                var cachedSampled = persistent.CachedSampledTextures;
                for (int i = 0; i < cachedSampled.Count; i++) sampledTextures.Add(cachedSampled[i]);
                var cachedStorage = persistent.CachedStorageTextures;
                for (int i = 0; i < cachedStorage.Count; i++) storageTextures.Add(cachedStorage[i]);
                _descriptors.ScratchPersistentBindlessSets.Add(persistent);
                return persistent.Set;
            }
        }

        int sampledStart = sampledTextures.Count;
        int storageStart = storageTextures.Count;
        _descriptors.EnsureCapacity(totalEntries, totalEntries);
        int bufCursor = 0;
        int imgCursor = 0;
        int writeCount = 0;
        int flatSlot = 0;
        bool overwrittenPreviouslyBound = false;
        List<(int Index, PersistentDescriptorSlot Slot)>? pendingSlots = null;

        try
        {
            fixed (VkDescriptorBufferInfo* pBufInfos = _descriptors.ScratchBufInfos)
            fixed (VkDescriptorImageInfo* pImgInfos = _descriptors.ScratchImgInfos)
            {
                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var binding = mergedSet.Bindings[i];
                    int count = Math.Max(1, binding.DescriptorCount);

                    if (binding.IsRuntimeArray &&
                        binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    {
                        bool allowPartial = _caps.SupportsPartiallyBoundDescriptors;
                        int boundInArray = 0;
                        for (int arr = 0; arr < count; arr++, flatSlot++)
                        {
                            int slot = binding.SourceSlot + arr;
                            if (!TryResolveStrictSampledTexture(binding, slot, out var tex))
                            {
                                if (!allowPartial)
                                {
                                    throw new InvalidOperationException($"Missing GpuTextureHandle at bindless set {binding.Set}, slot {slot} (partially-bound descriptors unavailable).");
                                }
                                continue;
                            }
                            boundInArray++;
                            sampledTextures.Add(tex);
                            uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                            ulong sampler = binding.DescriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
                                ? ResolveSamplerForCombinedBindless(binding, arr, allowPartial)
                                : 0UL;

                            ref readonly var cur = ref persistent.Slots[flatSlot];
                            if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                            {
                                if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout, HadPriorBinding: true)));
                                int imgIdx = imgCursor++;
                                _descriptors.ScratchImgInfos[imgIdx] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = tex.SampledView, ImageLayout = layout };
                                _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PImageInfo = pImgInfos + imgIdx
                                };
                            }
                        }

                        if (boundInArray == 0)
                        {
                            throw new InvalidOperationException($"Bindless descriptor array at set {binding.Set}, binding {binding.Binding} has zero bound textures.");
                        }
                        continue;
                    }

                    // Non-runtime bindings sharing the same set as a bindless array
                    for (int arr = 0; arr < count; arr++, flatSlot++)
                    {
                        ref readonly var cur = ref persistent.Slots[flatSlot];
                        switch (binding.DescriptorType)
                        {
                            case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range);
                                if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, true, buf, offset, range, HadPriorBinding: true)));
                                    int bIdx = bufCursor++;
                                    _descriptors.ScratchBufInfos[bIdx] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PBufferInfo = pBufInfos + bIdx
                                    };
                                }
                                break;
                            }
                            case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                            {
                                ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range);
                                if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, true, buf, offset, range, HadPriorBinding: true)));
                                    int bIdx = bufCursor++;
                                    _descriptors.ScratchBufInfos[bIdx] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PBufferInfo = pBufInfos + bIdx
                                    };
                                }
                                break;
                            }
                            case VK_DESCRIPTOR_TYPE_SAMPLER:
                            {
                                ulong sampler = ResolveSampler(binding, arr);
                                if (!cur.Valid || cur.IsBuffer || cur.HandleB != sampler)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, false, 0, sampler, 0, HadPriorBinding: true)));
                                    int iIdx = imgCursor++;
                                    _descriptors.ScratchImgInfos[iIdx] = new VkDescriptorImageInfo { Sampler = sampler };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PImageInfo = pImgInfos + iIdx
                                    };
                                }
                                break;
                            }
                            case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                            {
                                var tex = ResolveSampledTexture(binding, arr);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.Extra != layout)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, 0, layout, HadPriorBinding: true)));
                                    int iIdx = imgCursor++;
                                    _descriptors.ScratchImgInfos[iIdx] = new VkDescriptorImageInfo { ImageView = tex.SampledView, ImageLayout = layout };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PImageInfo = pImgInfos + iIdx
                                    };
                                }
                                break;
                            }
                            case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                            {
                                var tex = ResolveSampledTexture(binding, arr);
                                ulong sampler = ResolveSamplerForCombined(binding, arr);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout, HadPriorBinding: true)));
                                    int iIdx = imgCursor++;
                                    _descriptors.ScratchImgInfos[iIdx] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = tex.SampledView, ImageLayout = layout };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PImageInfo = pImgInfos + iIdx
                                    };
                                }
                                break;
                            }
                            case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                            {
                                var tex = ResolveStorageTexture(binding, arr, isCompute);
                                storageTextures.Add(tex);
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.AttachmentView)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    (pendingSlots ??= []).Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.AttachmentView, 0, VK_IMAGE_LAYOUT_GENERAL, HadPriorBinding: true)));
                                    int iIdx = imgCursor++;
                                    _descriptors.ScratchImgInfos[iIdx] = new VkDescriptorImageInfo { ImageView = tex.AttachmentView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                                    _descriptors.ScratchWrites[writeCount++] = new VkWriteDescriptorSet
                                    {
                                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                        DstSet = persistent.Set,
                                        DstBinding = (uint)binding.Binding,
                                        DstArrayElement = (uint)arr,
                                        DescriptorCount = 1u,
                                        DescriptorType = binding.DescriptorType,
                                        PImageInfo = pImgInfos + iIdx
                                    };
                                }
                                break;
                            }
                        }
                    }
                }

                if (writeCount > 0)
                {
                    bool openBatchUsesSet = _batch.IsOpen && persistent.LastUsedInBatchSeq == _batch.Sequence;
                    bool inFlightBatchUsesSet = _context.IsBatchSeqInFlight(persistent.LastUsedInBatchSeq);
                    if ((openBatchUsesSet || inFlightBatchUsesSet) && (!usesUpdateAfterBind || overwrittenPreviouslyBound))
                    {
                        if (openBatchUsesSet)
                        {
                            FlushPendingCommands();
                        }
                        _context.WaitForBatchSeqIfInFlight(persistent.LastUsedInBatchSeq);
                    }
                    fixed (VkWriteDescriptorSet* pWrites = _descriptors.ScratchWrites)
                    {
                        _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    _bindlessDescriptorUpdates += writeCount;
                }
            }

            if (pendingSlots != null)
            {
                for (int p = 0; p < pendingSlots.Count; p++)
                {
                    var (idx, value) = pendingSlots[p];
                    persistent.Slots[idx] = value;
                }
            }
        }
        catch
        {
            persistent.ValidatedGeneration = 0;
            persistent.CachedSampledTextures.Clear();
            persistent.CachedStorageTextures.Clear();
            throw;
        }

        persistent.CachedSampledTextures.Clear();
        for (int i = sampledStart; i < sampledTextures.Count; i++) persistent.CachedSampledTextures.Add(sampledTextures[i]);
        persistent.CachedStorageTextures.Clear();
        for (int i = storageStart; i < storageTextures.Count; i++) persistent.CachedStorageTextures.Add(storageTextures[i]);
        persistent.ValidatedGeneration = trackedGen;
        _descriptors.ScratchPersistentBindlessSets.Add(persistent);
        return persistent.Set;
    }

    private bool TryResolveStrictSampledTexture(MergedDescriptorBinding binding, int slot, out VkTextureResource texture)
    {
        int packed = PackDescriptorSlot(binding.Set, slot);
        GpuTextureHandle? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!_boundTextures.TryGetValue((stage, packed), out var value) || !value.IsValid) continue;
            if (result.HasValue && result.Value != value)
                throw new InvalidOperationException($"Conflicting GpuTextureHandle resources at set {binding.Set}, slot {slot}.");
            result = value;
        }
        if (result.HasValue)
        {
            texture = _resources.GetTexture(result.Value);
            return true;
        }
        texture = null!;
        return false;
    }

    private ulong ResolveSamplerForCombinedBindless(MergedDescriptorBinding binding, int arrayIndex, bool allowDefaultFallback)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int explicitSamplerSlot = binding.AssociatedSamplerSlot >= 0 ? binding.AssociatedSamplerSlot + arrayIndex : slot;
        int packed = PackDescriptorSlot(binding.Set, explicitSamplerSlot);
        GpuSamplerHandle? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!_boundSamplers.TryGetValue((stage, packed), out var value) || !value.IsValid) continue;
            if (result.HasValue && result.Value != value)
                throw new InvalidOperationException($"Conflicting GpuSamplerHandle resources at set {binding.Set}, slot {explicitSamplerSlot}.");
            result = value;
        }
        if (result.HasValue) return _resources.GetSampler(result.Value).Sampler;
        if (allowDefaultFallback && TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, binding.SourceSlot, static h => h.IsValid, out var sharedSampler, allowCrossStageFallback: false))
        {
            return _resources.GetSampler(sharedSampler).Sampler;
        }
        if (allowDefaultFallback) return _resources.DefaultSampler;
        throw new InvalidOperationException($"Missing GpuSamplerHandle at bindless set {binding.Set}, slot {explicitSamplerSlot}.");
    }

    private void InvalidatePersistentBindlessView(ulong imageView)
    {
        if (imageView == 0) return;
        foreach (var gp in _resources.GraphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateImageView(imageView);
        }
        foreach (var cp in _resources.ComputePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateImageView(imageView);
        }
    }

    private void InvalidatePersistentBindlessBuffer(ulong buffer)
    {
        if (buffer == 0) return;
        foreach (var gp in _resources.GraphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateBuffer(buffer);
        }
        foreach (var cp in _resources.ComputePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateBuffer(buffer);
        }
    }
}
