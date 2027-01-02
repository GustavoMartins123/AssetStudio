using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly Dictionary<ulong, HashSet<PersistentBindlessSet>> _bindlessSetsByView = new();
    private readonly Dictionary<ulong, HashSet<PersistentBindlessSet>> _bindlessSetsByBuffer = new();
    private readonly Dictionary<ulong, HashSet<PersistentBindlessSet>> _bindlessSetsBySampler = new();

    private static void AddSetToIndex(Dictionary<ulong, HashSet<PersistentBindlessSet>> index, ulong handle, PersistentBindlessSet set)
    {
        if (handle == 0) return;
        if (!index.TryGetValue(handle, out var sets))
        {
            sets = new HashSet<PersistentBindlessSet>();
            index[handle] = sets;
        }
        sets.Add(set);
    }

    private static void RemoveSetFromIndex(Dictionary<ulong, HashSet<PersistentBindlessSet>> index, ulong handle, PersistentBindlessSet set)
    {
        if (handle == 0 || !index.TryGetValue(handle, out var sets)) return;
        sets.Remove(set);
        if (sets.Count == 0)
        {
            index.Remove(handle);
        }
    }

    private void UnregisterPersistentBindlessSet(PersistentBindlessSet pbs)
    {
        pbs.UnregisterAllHandles(
            view => RemoveSetFromIndex(_bindlessSetsByView, view, pbs),
            buf => RemoveSetFromIndex(_bindlessSetsByBuffer, buf, pbs),
            samp => RemoveSetFromIndex(_bindlessSetsBySampler, samp, pbs));
    }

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
        ulong trackedSetGen = GetSetGeneration(mergedSet.SetIndex);
        ulong trackedUnpackedBufGen = _unpackedBufferGen;
        ulong trackedUnpackedTexGen = _unpackedTextureGen;
        ulong trackedUnpackedSampGen = _unpackedSamplerGen;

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
            if (hasBuffers)
            {
                if ((uint)mergedSet.SetIndex < 64u) _setsWithBufferBindingsMask |= 1UL << mergedSet.SetIndex;
                else _highSetsHaveBuffers = true;
            }
            persistent = new PersistentBindlessSet(pool, set, totalEntries, usesUpdateAfterBind, hasBuffers, mergedSet.SetIndex);
            _descriptorSetsAllocated++;
        }
        else
        {
            _descriptorSetsReused++;
            byte fallbackMask = persistent.UnpackedFallbackMask;
            bool unpackedMatches = ((fallbackMask & UnpackedFallbackBuffer) == 0 || persistent.ValidatedUnpackedBufferGen == trackedUnpackedBufGen)
                && ((fallbackMask & UnpackedFallbackTexture) == 0 || persistent.ValidatedUnpackedTextureGen == trackedUnpackedTexGen)
                && ((fallbackMask & UnpackedFallbackSampler) == 0 || persistent.ValidatedUnpackedSamplerGen == trackedUnpackedSampGen);
            if (persistent.ValidatedGeneration == trackedSetGen &&
                unpackedMatches &&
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
        byte unpackedFallbackMask = 0;
        var pendingSlots = _descriptors.BindlessChanges;
        pendingSlots.Clear();

        try
        {
            fixed (VkDescriptorBufferInfo* pBufInfos = _descriptors.ScratchBufInfos)
            fixed (VkDescriptorImageInfo* pImgInfos = _descriptors.ScratchImgInfos)
            {
                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var binding = mergedSet.Bindings[i];
                    int count = Math.Max(1, binding.DescriptorCount);
                    if (!binding.Strict && !binding.FromDxbc && mergedSet.SetIndex > 0 && !binding.IsRuntimeArray)
                    {
                        unpackedFallbackMask |= binding.DescriptorType switch
                        {
                            VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER or VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC or VK_DESCRIPTOR_TYPE_STORAGE_BUFFER => UnpackedFallbackBuffer,
                            VK_DESCRIPTOR_TYPE_SAMPLER => UnpackedFallbackSampler,
                            VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER => UnpackedFallbackTexture | UnpackedFallbackSampler,
                            _ => UnpackedFallbackTexture
                        };
                    }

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
                            ulong sampler = 0UL;
                            if (binding.DescriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                            {
                                sampler = ResolveSamplerForCombinedBindless(binding, arr, allowPartial, isCompute, out bool samplerUsedUnpacked);
                                if (samplerUsedUnpacked)
                                {
                                    unpackedFallbackMask |= UnpackedFallbackSampler;
                                }
                            }

                            ref readonly var cur = ref persistent.GetSlot(flatSlot);
                            if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                            {
                                if (cur.Valid || (cur.HadPriorBinding && cur.RetiredAtSeq != 0 && ((_batch.IsOpen && cur.RetiredAtSeq == _batch.Sequence) || _context.IsTimelineSequenceInFlight(cur.RetiredAtSeq))))
                                {
                                    overwrittenPreviouslyBound = true;
                                }
                                pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout, HadPriorBinding: true)));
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
                        ref readonly var cur = ref persistent.GetSlot(flatSlot);
                        switch (binding.DescriptorType)
                        {
                            case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask);
                                if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, true, buf, offset, range, HadPriorBinding: true)));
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
                                ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask);
                                if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, true, buf, offset, range, HadPriorBinding: true)));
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
                                ulong sampler = ResolveSampler(binding, arr, isCompute, ref unpackedFallbackMask);
                                if (!cur.Valid || cur.IsBuffer || cur.HandleB != sampler)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, false, 0, sampler, 0, HadPriorBinding: true)));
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
                                var tex = ResolveSampledTexture(binding, arr, ref unpackedFallbackMask);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.Extra != layout)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, 0, layout, HadPriorBinding: true)));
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
                                var tex = ResolveSampledTexture(binding, arr, ref unpackedFallbackMask);
                                ulong sampler = ResolveSamplerForCombined(binding, arr, isCompute, ref unpackedFallbackMask);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout, HadPriorBinding: true)));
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
                                var tex = ResolveStorageTexture(binding, arr, isCompute, ref unpackedFallbackMask);
                                storageTextures.Add(tex);
                                if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.AttachmentView)
                                {
                                    if (cur.Valid || cur.HadPriorBinding) overwrittenPreviouslyBound = true;
                                    pendingSlots.Add((flatSlot, new PersistentDescriptorSlot(true, false, tex.AttachmentView, 0, VK_IMAGE_LAYOUT_GENERAL, HadPriorBinding: true)));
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
                    if ((!usesUpdateAfterBind || overwrittenPreviouslyBound) &&
                        (openBatchUsesSet || _context.IsBatchSeqInFlight(persistent.LastUsedInBatchSeq)))
                    {
                        VersionBindlessSet(persistent, setLayout, requiredCounts, mergedSet, writeCount);
                    }
                    else
                    {
                        fixed (VkWriteDescriptorSet* pWrites = _descriptors.ScratchWrites)
                            _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    _bindlessDescriptorUpdates += writeCount;
                }
            }

            if (pendingSlots.Count != 0)
            {
                var target = persistent;
                for (int p = 0; p < pendingSlots.Count; p++)
                {
                    var (idx, value) = pendingSlots[p];
                    var prior = target.GetSlot(idx);
                    target.SetSlot(idx, value);
                    if (prior.Valid && prior.IsBuffer && !target.HasBuffer(prior.HandleA))
                        RemoveSetFromIndex(_bindlessSetsByBuffer, prior.HandleA, target);
                    if (prior.Valid && !prior.IsBuffer)
                    {
                        if (!target.HasImageView(prior.HandleA)) RemoveSetFromIndex(_bindlessSetsByView, prior.HandleA, target);
                        if (!target.HasSampler(prior.HandleB)) RemoveSetFromIndex(_bindlessSetsBySampler, prior.HandleB, target);
                    }
                    if (value.Valid)
                    {
                        if (value.IsBuffer)
                        {
                            AddSetToIndex(_bindlessSetsByBuffer, value.HandleA, target);
                        }
                        else
                        {
                            AddSetToIndex(_bindlessSetsByView, value.HandleA, target);
                            AddSetToIndex(_bindlessSetsBySampler, value.HandleB, target);
                        }
                    }
                }
            }
        }
        catch
        {
            persistent.ValidatedGeneration = 0;
            persistent.ValidatedUnpackedBufferGen = 0;
            persistent.ValidatedUnpackedTextureGen = 0;
            persistent.ValidatedUnpackedSamplerGen = 0;
            persistent.CachedSampledTextures.Clear();
            persistent.CachedStorageTextures.Clear();
            throw;
        }

        persistent.CachedSampledTextures.Clear();
        for (int i = sampledStart; i < sampledTextures.Count; i++) persistent.CachedSampledTextures.Add(sampledTextures[i]);
        persistent.CachedStorageTextures.Clear();
        for (int i = storageStart; i < storageTextures.Count; i++) persistent.CachedStorageTextures.Add(storageTextures[i]);
        if (persistent.HasBuffers) unpackedFallbackMask |= UnpackedFallbackBuffer;
        persistent.UnpackedFallbackMask = unpackedFallbackMask;
        persistent.ValidatedGeneration = trackedSetGen;
        persistent.ValidatedUnpackedBufferGen = trackedUnpackedBufGen;
        persistent.ValidatedUnpackedTextureGen = trackedUnpackedTexGen;
        persistent.ValidatedUnpackedSamplerGen = trackedUnpackedSampGen;
        _descriptors.ScratchPersistentBindlessSets.Add(persistent);
        return persistent.Set;
    }

    private void VersionBindlessSet(PersistentBindlessSet current, ulong layout,
        VulkanDescriptorCounts required, MergedDescriptorSet merged, int writeCount)
    {
        // Already recorded command buffers must keep their original set. Vulkan
        // applies copies after writes, so skip every changed slot and every hole.
        var changes = _descriptors.BindlessChanges;
        var copies = _descriptors.BindlessCopies;
        copies.Clear();
        int flat = 0, changed = 0;
        foreach (var binding in merged.Bindings)
        {
            int count = Math.Max(1, binding.DescriptorCount);
            int start = 0;
            for (int element = 0; element < count; element++, flat++)
            {
                bool written = changed < changes.Count && changes[changed].Index == flat;
                if (written) changed++;
                if (written || !current.GetSlot(flat).Valid)
                {
                    if (element != start)
                        copies.Add(MakeBindlessCopy(current.Set, binding.Binding, start, element - start));
                    start = element + 1;
                }
            }
            if (start != count)
                copies.Add(MakeBindlessCopy(current.Set, binding.Binding, start, count - start));
        }

        var (pool, set) = _context.AllocateDescriptorSet(layout, required, current.UsesUpdateAfterBind);
        try
        {
            for (int w = 0; w < writeCount; w++) _descriptors.ScratchWrites[w].DstSet = set;
            var copySpan = CollectionsMarshal.AsSpan(copies);
            foreach (ref var copy in copySpan) copy.DstSet = set;
            fixed (VkWriteDescriptorSet* writes = _descriptors.ScratchWrites)
            fixed (VkCopyDescriptorSet* ranges = copySpan)
                _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, writes, (uint)copies.Count, ranges);
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.DescriptorSet,
                DescriptorPool = current.Pool,
                Handle = current.Set,
                LastUsedBatchSeq = current.LastUsedInBatchSeq
            });
        }
        catch
        {
            _context.FreeDescriptorSet(pool, set);
            throw;
        }
        current.ReplaceAllocation(pool, set);
        _descriptorSetsReused--;
        _descriptorSetsAllocated++;
        BindlessSetVersions++;
    }

    private static VkCopyDescriptorSet MakeBindlessCopy(ulong source, int binding, int start, int count) => new()
    {
        SType = VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET,
        SrcSet = source,
        SrcBinding = (uint)binding,
        DstBinding = (uint)binding,
        SrcArrayElement = (uint)start,
        DstArrayElement = (uint)start,
        DescriptorCount = (uint)count
    };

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
            if (texture.PendingTransferQueueAcquire)
            {
                FlushPendingTransferQueueAcquireForTexture(texture);
            }
            return true;
        }
        texture = null!;
        return false;
    }

    private ulong ResolveSamplerForCombinedBindless(
        MergedDescriptorBinding binding,
        int arrayIndex,
        bool allowDefaultFallback,
        bool isCompute,
        out bool usedUnpackedFallback)
    {
        usedUnpackedFallback = false;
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
        if (result.HasValue)
        {
            var res = _resources.GetSampler(result.Value);
            if (isCompute) _descriptors.ScratchSamplers.Add(res);
            return res.Sampler;
        }
        if (allowDefaultFallback && TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, binding.SourceSlot, static h => h.IsValid, out var sharedSampler, out bool fallbackUsed, allowCrossStageFallback: false))
        {
            if (fallbackUsed && binding.Set > 0) usedUnpackedFallback = true;
            var res = _resources.GetSampler(sharedSampler);
            if (isCompute) _descriptors.ScratchSamplers.Add(res);
            return res.Sampler;
        }
        if (allowDefaultFallback)
        {
            if (binding.Set > 0) usedUnpackedFallback = true;
            return _resources.DefaultSampler;
        }
        throw new InvalidOperationException($"Missing GpuSamplerHandle at bindless set {binding.Set}, slot {explicitSamplerSlot}.");
    }

    private void InvalidatePersistentBindlessView(ulong imageView, ulong retiredAtSeq = 0)
    {
        if (imageView == 0 || !_bindlessSetsByView.Remove(imageView, out var sets))
        {
            return;
        }
        foreach (var pbs in sets)
        {
            pbs.InvalidateImageView(
                imageView,
                onViewRemoved: null,
                onBufferRemoved: buf => RemoveSetFromIndex(_bindlessSetsByBuffer, buf, pbs),
                onSamplerRemoved: samp => RemoveSetFromIndex(_bindlessSetsBySampler, samp, pbs),
                retiredAtSeq: retiredAtSeq);
        }
    }

    private void InvalidatePersistentBindlessBuffer(ulong buffer, ulong retiredAtSeq = 0)
    {
        if (buffer == 0 || !_bindlessSetsByBuffer.Remove(buffer, out var sets))
        {
            return;
        }
        foreach (var pbs in sets)
        {
            pbs.InvalidateBuffer(
                buffer,
                onViewRemoved: view => RemoveSetFromIndex(_bindlessSetsByView, view, pbs),
                onBufferRemoved: null,
                onSamplerRemoved: samp => RemoveSetFromIndex(_bindlessSetsBySampler, samp, pbs),
                retiredAtSeq: retiredAtSeq);
        }
    }

    private void InvalidatePersistentBindlessSampler(ulong sampler, ulong retiredAtSeq = 0)
    {
        if (sampler == 0 || !_bindlessSetsBySampler.Remove(sampler, out var sets))
        {
            return;
        }
        foreach (var pbs in sets)
        {
            pbs.InvalidateSampler(
                sampler,
                onViewRemoved: view => RemoveSetFromIndex(_bindlessSetsByView, view, pbs),
                onBufferRemoved: buf => RemoveSetFromIndex(_bindlessSetsByBuffer, buf, pbs),
                onSamplerRemoved: null,
                retiredAtSeq: retiredAtSeq);
        }
    }
}
