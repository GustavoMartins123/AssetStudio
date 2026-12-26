using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum VulkanFallbackResourceKind : byte
{
    DummyUniformBuffer = 0,
    DummyStorageBuffer = 1,
    DummySampledTexture = 2,
    DefaultSampler = 3,
    DummyStorageTexture = 4
}

internal readonly record struct VulkanDescriptorFallbackDiagnostic(
    VulkanFallbackResourceKind ResourceKind,
    int DescriptorSet,
    int BindingSlot,
    int SourceSlot,
    bool IsCompute,
    bool FromDxbc,
    string Reason,
    long HitCount = 1);

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly record struct DescriptorFallbackKey(
        VulkanFallbackResourceKind ResourceKind,
        int DescriptorSet,
        int BindingSlot,
        int SourceSlot,
        bool IsCompute,
        bool FromDxbc,
        string Reason);

    private bool[] _scratchReusedSets = Array.Empty<bool>();
    private readonly List<VulkanDescriptorFallbackDiagnostic> _descriptorFallbackDiagnostics = new();
    private readonly Dictionary<DescriptorFallbackKey, int> _descriptorFallbackDiagnosticIndices = new();
    private readonly object _descriptorFallbackDiagnosticsLock = new();

    internal int DescriptorFallbackDiagnosticCount
    {
        get
        {
            lock (_descriptorFallbackDiagnosticsLock)
            {
                return _descriptorFallbackDiagnostics.Count;
            }
        }
    }

    internal IReadOnlyList<VulkanDescriptorFallbackDiagnostic> GetDescriptorFallbackDiagnostics()
    {
        lock (_descriptorFallbackDiagnosticsLock)
        {
            return _descriptorFallbackDiagnostics.Count == 0
                ? Array.Empty<VulkanDescriptorFallbackDiagnostic>()
                : _descriptorFallbackDiagnostics.ToArray();
        }
    }

    internal void ClearDescriptorFallbackDiagnostics()
    {
        lock (_descriptorFallbackDiagnosticsLock)
        {
            _descriptorFallbackDiagnostics.Clear();
            _descriptorFallbackDiagnosticIndices.Clear();
        }
    }

    private void RecordDescriptorFallback(
        VulkanFallbackResourceKind resourceKind,
        MergedDescriptorBinding binding,
        int sourceSlot,
        bool isCompute,
        string reason)
    {
        var key = new DescriptorFallbackKey(
            resourceKind,
            binding.Set,
            binding.Binding,
            sourceSlot,
            isCompute,
            binding.FromDxbc,
            reason);
        lock (_descriptorFallbackDiagnosticsLock)
        {
            if (_descriptorFallbackDiagnosticIndices.TryGetValue(key, out int existingIndex))
            {
                var existing = _descriptorFallbackDiagnostics[existingIndex];
                _descriptorFallbackDiagnostics[existingIndex] = existing with { HitCount = existing.HitCount + 1L };
                return;
            }
            _descriptorFallbackDiagnosticIndices[key] = _descriptorFallbackDiagnostics.Count;
            _descriptorFallbackDiagnostics.Add(new VulkanDescriptorFallbackDiagnostic(
                resourceKind,
                binding.Set,
                binding.Binding,
                sourceSlot,
                isCompute,
                binding.FromDxbc,
                reason,
                HitCount: 1L));
        }
    }

    private static string GetSampledTextureFallbackReason(ShaderPreviewTextureDimension dimension, bool matchedDimension)
    {
        if (!matchedDimension)
        {
            return "Unbound sampled texture (missing dimension dummy; fell back to Texture2D dummy)";
        }
        return dimension switch
        {
            ShaderPreviewTextureDimension.Texture2D => "Unbound sampled texture (Texture2D)",
            ShaderPreviewTextureDimension.Texture2DArray => "Unbound sampled texture (Texture2DArray)",
            ShaderPreviewTextureDimension.Cube => "Unbound sampled texture (Cube)",
            ShaderPreviewTextureDimension.TextureCubeArray => "Unbound sampled texture (TextureCubeArray)",
            ShaderPreviewTextureDimension.Texture3D => "Unbound sampled texture (Texture3D)",
            _ => "Unbound sampled texture"
        };
    }

    private void CommitResolvedDescriptorUses(ulong graphicsSequence, ulong computeSequence)
    {
        var buffers = _descriptors.ScratchBuffers;
        for (int i = 0; i < buffers.Count; i++)
        {
            var (buf, activeBacking) = buffers[i];
            buf.RecordDescriptorUse(activeBacking, graphicsSequence, computeSequence);
        }
        var computeBuffers = _descriptors.ScratchComputeBuffers;
        for (int i = 0; i < computeBuffers.Count; i++)
        {
            computeBuffers[i].RecordDescriptorUse(graphicsSequence, computeSequence);
        }
        var appendBuffers = _descriptors.ScratchAppendBuffers;
        for (int i = 0; i < appendBuffers.Count; i++)
        {
            appendBuffers[i].RecordDescriptorUse(graphicsSequence, computeSequence);
        }
        var indirectBuffers = _descriptors.ScratchIndirectBuffers;
        for (int i = 0; i < indirectBuffers.Count; i++)
        {
            indirectBuffers[i].RecordDescriptorUse(graphicsSequence, computeSequence);
        }
        var sampledTextures = _descriptors.ScratchSampledTextures;
        for (int i = 0; i < sampledTextures.Count; i++)
        {
            sampledTextures[i].RecordDescriptorUse(graphicsSequence, computeSequence);
        }
        var storageTextures = _descriptors.ScratchStorageTextures;
        for (int i = 0; i < storageTextures.Count; i++)
        {
            storageTextures[i].RecordDescriptorUse(graphicsSequence, computeSequence);
        }
        if (computeSequence != 0)
        {
            var samplers = _descriptors.ScratchSamplers;
            for (int i = 0; i < samplers.Count; i++)
            {
                samplers[i].RecordComputeUse(computeSequence);
            }
        }
        else
        {
            var bindlessSets = _descriptors.ScratchPersistentBindlessSets;
            for (int i = 0; i < bindlessSets.Count; i++)
            {
                bindlessSets[i].LastUsedInBatchSeq = graphicsSequence;
            }
        }
    }

    private int ResolveAndWriteDescriptorSets(
        ulong[] setLayouts,
        MergedDescriptorSet?[] setsByIndex,
        int[] entriesPerSet,
        VulkanDescriptorCounts[] requiredCountsPerSet,
        bool[] setUsesUpdateAfterBind,
        bool[] setHasRuntimeArray,
        PersistentBindlessSet?[] persistentBindlessSets,
        bool isCompute,
        List<(ulong Pool, ulong Set)>? asyncComputeSets,
        ref ulong[] outSets,
        ref uint[] outDynamicOffsets,
        out int dynamicOffsetCount,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures,
        bool allowPerSetReuse,
        out bool reusedAnySet)
    {
        dynamicOffsetCount = 0;
        reusedAnySet = false;
        int setCount = setLayouts.Length;
        if (setCount == 0)
        {
            return 0;
        }
        _descriptors.EnsureSetCapacity(setCount);
        if (_scratchReusedSets.Length < setCount)
        {
            _scratchReusedSets = new bool[Math.Max(setCount, _scratchReusedSets.Length * 2)];
        }
        Array.Clear(_scratchReusedSets, 0, setCount);
        if (outSets.Length < setCount)
        {
            outSets = new ulong[Math.Max(setCount, outSets.Length * 2)];
        }

        // Pass 1: Resolve all persistent bindless sets BEFORE allocating any transient descriptor sets,
        // so any FlushPendingCommands() triggered by a bindless overwrite cannot invalidate transient sets
        // allocated for other descriptor set indices in this same draw/dispatch.
        if (asyncComputeSets == null)
        {
            int setOffset = _context.PrepareCommandSlot() * setCount;
            ulong seqBeforeBindless = _batch.Sequence;
            for (int setIdx = 0; setIdx < setCount; setIdx++)
            {
                var mergedSet = setsByIndex[setIdx];
                if (mergedSet == null || mergedSet.Bindings.Length == 0 || !setHasRuntimeArray[setIdx])
                {
                    continue;
                }
                outSets[setIdx] = ResolvePersistentBindlessSet(
                    setLayouts[setIdx],
                    mergedSet,
                    entriesPerSet[setIdx],
                    requiredCountsPerSet[setIdx],
                    setUsesUpdateAfterBind[setIdx],
                    ref persistentBindlessSets[setOffset + setIdx],
                    isCompute,
                    sampledTextures,
                    storageTextures);
            }

            if (_batch.Sequence != seqBeforeBindless)
            {
                // A later persistent bindless set flushed the batch; ensure earlier bindless sets & their buffers carry the new _batch.Sequence.
                for (int setIdx = 0; setIdx < setCount; setIdx++)
                {
                    var mergedSet = setsByIndex[setIdx];
                    if (mergedSet == null || mergedSet.Bindings.Length == 0 || !setHasRuntimeArray[setIdx])
                    {
                        continue;
                    }
                    var pbs = persistentBindlessSets[setOffset + setIdx];
                    if (pbs != null && pbs.LastUsedInBatchSeq != _batch.Sequence && pbs.HasBuffers)
                    {
                        outSets[setIdx] = ResolvePersistentBindlessSet(
                            setLayouts[setIdx],
                            mergedSet,
                            entriesPerSet[setIdx],
                            requiredCountsPerSet[setIdx],
                            setUsesUpdateAfterBind[setIdx],
                            ref persistentBindlessSets[setOffset + setIdx],
                            isCompute,
                            sampledTextures,
                            storageTextures);
                    }
                }
            }
        }

        // Pass 2: Resolve all non-bindless (or async compute) descriptor sets using the final post-flush _batch.Sequence.
        for (int setIdx = 0; setIdx < setCount; setIdx++)
        {
            var mergedSet = setsByIndex[setIdx];
            if (mergedSet == null || mergedSet.Bindings.Length == 0)
            {
                _descriptors.ScratchSetDynamicOffsetStarts[setIdx] = dynamicOffsetCount;
                _descriptors.ScratchSetDynamicOffsetCounts[setIdx] = 0;
                _descriptors.ScratchSetUnpackedFallbackMask[setIdx] = 0;
                ulong emptySet;
                if (asyncComputeSets != null)
                {
                    var alloc = _context.AllocateDescriptorSet(setLayouts[setIdx]);
                    asyncComputeSets.Add(alloc);
                    emptySet = alloc.Set;
                }
                else
                {
                    emptySet = _context.AllocateTransientDescriptorSet(setLayouts[setIdx]);
                }
                _descriptorSetsAllocated++;
                outSets[setIdx] = emptySet;
                continue;
            }

            if (setHasRuntimeArray[setIdx] && asyncComputeSets == null)
            {
                int setOffset = _context.ActiveCommandSlot * setCount;
                var pbs = persistentBindlessSets[setOffset + setIdx];
                _descriptors.ScratchSetDynamicOffsetStarts[setIdx] = dynamicOffsetCount;
                _descriptors.ScratchSetDynamicOffsetCounts[setIdx] = 0;
                _descriptors.ScratchSetUnpackedFallbackMask[setIdx] = pbs?.UnpackedFallbackMask ?? 0;
                continue;
            }

            if (allowPerSetReuse &&
                _inRenderPass &&
                asyncComputeSets == null &&
                !isCompute &&
                _passState.CanReuseSetState(setIdx, setLayouts[setIdx], GetSetGeneration(setIdx),
                    _unpackedBufferGen, _unpackedTextureGen, _unpackedSamplerGen, _batch.Sequence))
            {
                int cachedDynStart = _passState.ShadowSetDynamicOffsetStarts[setIdx];
                int cachedDynCount = _passState.ShadowSetDynamicOffsetCounts[setIdx];
                int newDynStart = dynamicOffsetCount;
                if (cachedDynCount > 0)
                {
                    if (dynamicOffsetCount + cachedDynCount > outDynamicOffsets.Length)
                    {
                        Array.Resize(ref outDynamicOffsets, Math.Max(dynamicOffsetCount + cachedDynCount, outDynamicOffsets.Length * 2));
                    }
                    _passState.ShadowDynamicOffsets.AsSpan(cachedDynStart, cachedDynCount).CopyTo(outDynamicOffsets.AsSpan(dynamicOffsetCount, cachedDynCount));
                    dynamicOffsetCount += cachedDynCount;
                }
                _descriptors.ScratchSetDynamicOffsetStarts[setIdx] = newDynStart;
                _descriptors.ScratchSetDynamicOffsetCounts[setIdx] = cachedDynCount;
                _descriptors.ScratchSetUnpackedFallbackMask[setIdx] = _passState.ShadowSetUnpackedFallbackMask[setIdx];
                outSets[setIdx] = _passState.ShadowDescriptorSets[setIdx];
                _descriptorSetsReused++;
                _scratchReusedSets[setIdx] = true;
                reusedAnySet = true;
                continue;
            }

            int totalEntries = entriesPerSet[setIdx];
            _descriptors.EnsureCapacity(totalEntries, mergedSet.Bindings.Length);

            int bufCursor = 0;
            int imgCursor = 0;
            int writeCount = 0;
            int setDynStart = dynamicOffsetCount;
            byte unpackedFallbackMask = 0;
            _descriptors.BatchDescriptorKeyScratch.Clear();

            fixed (VkDescriptorBufferInfo* pBufInfos = _descriptors.ScratchBufInfos)
            fixed (VkDescriptorImageInfo* pImgInfos = _descriptors.ScratchImgInfos)
            {
                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var binding = mergedSet.Bindings[i];
                    int count = Math.Max(1, binding.DescriptorCount);
                    var write = new VkWriteDescriptorSet
                    {
                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                        DstSet = 0,
                        DstBinding = (uint)binding.Binding,
                        DstArrayElement = 0,
                        DescriptorCount = (uint)count,
                        DescriptorType = binding.DescriptorType
                    };

                    switch (binding.DescriptorType)
                    {
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask, isCompute);
                                _descriptors.ScratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _descriptors.BatchDescriptorKeyScratch.Add(buf); _descriptors.BatchDescriptorKeyScratch.Add(offset); _descriptors.BatchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask, isCompute);
                                if (dynamicOffsetCount >= outDynamicOffsets.Length)
                                {
                                    Array.Resize(ref outDynamicOffsets, outDynamicOffsets.Length * 2);
                                }
                                ulong descriptorOffset = 0UL;
                                uint dynOffset = 0u;
                                if (offset <= uint.MaxValue && (offset % _uboOffsetAlignment) == 0UL)
                                {
                                    dynOffset = (uint)offset;
                                }
                                else
                                {
                                    // Unaligned or >4GB offset fallback: bake into static descriptor offset.
                                    descriptorOffset = offset;
                                }
                                outDynamicOffsets[dynamicOffsetCount++] = dynOffset;
                                _descriptors.ScratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = descriptorOffset, Range = range };
                                // Key cache on (buffer, descriptorOffset, range) WITHOUT dynamic offset so every CB ring slice reuses ONE descriptor set!
                                _descriptors.BatchDescriptorKeyScratch.Add(buf); _descriptors.BatchDescriptorKeyScratch.Add(descriptorOffset); _descriptors.BatchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask);
                                _descriptors.ScratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _descriptors.BatchDescriptorKeyScratch.Add(buf); _descriptors.BatchDescriptorKeyScratch.Add(offset); _descriptors.BatchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ulong sampler = ResolveSampler(binding, arr, isCompute, ref unpackedFallbackMask);
                                _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler };
                                _descriptors.BatchDescriptorKeyScratch.Add(sampler);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTextureView(binding, arr, out ulong imgView, ref unpackedFallbackMask, isCompute);
                                sampledTextures.Add(tex);
                                uint layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                    ? VK_IMAGE_LAYOUT_GENERAL
                                    : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                                _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = layout };
                                _descriptors.BatchDescriptorKeyScratch.Add(imgView); _descriptors.BatchDescriptorKeyScratch.Add(layout);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTextureView(binding, arr, out ulong imgView, ref unpackedFallbackMask, isCompute);
                                ulong sampler = ResolveSamplerForCombined(binding, arr, isCompute, ref unpackedFallbackMask);
                                sampledTextures.Add(tex);
                                uint layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                    ? VK_IMAGE_LAYOUT_GENERAL
                                    : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                                _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = imgView, ImageLayout = layout };
                                _descriptors.BatchDescriptorKeyScratch.Add(sampler); _descriptors.BatchDescriptorKeyScratch.Add(imgView); _descriptors.BatchDescriptorKeyScratch.Add(layout);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveStorageTextureView(binding, arr, isCompute, out ulong imgView, ref unpackedFallbackMask);
                                storageTextures.Add(tex);
                                _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                                _descriptors.BatchDescriptorKeyScratch.Add(imgView);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER:
                        case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER:
                            throw new NotSupportedException($"Vulkan descriptor type {binding.DescriptorType} at set {binding.Set}, binding {binding.Binding} is not yet supported by descriptor binding.");
                    }

                    _descriptors.ScratchWrites[writeCount++] = write;
                }

                _descriptors.ScratchSetDynamicOffsetStarts[setIdx] = setDynStart;
                _descriptors.ScratchSetDynamicOffsetCounts[setIdx] = dynamicOffsetCount - setDynStart;
                _descriptors.ScratchSetUnpackedFallbackMask[setIdx] = unpackedFallbackMask;

                // Check within-batch descriptor set cache with full structural equality to avoid wrong-set aliasing.
                if (asyncComputeSets == null)
                {
                    ulong sigHash = ComputeDescriptorSignatureHash(setLayouts[setIdx], CollectionsMarshal.AsSpan(_descriptors.BatchDescriptorKeyScratch));
                    if (_batch.TryGetCachedDescriptorSet(setLayouts[setIdx], sigHash, _descriptors.BatchDescriptorKeyScratch, out ulong cachedSet))
                    {
                        _descriptorSetsReused++;
                        outSets[setIdx] = cachedSet;
                        continue;
                    }

                    ulong set = _context.AllocateTransientDescriptorSet(setLayouts[setIdx], requiredCountsPerSet[setIdx]);
                    _descriptorSetsAllocated++;
                    for (int w = 0; w < writeCount; w++) _descriptors.ScratchWrites[w].DstSet = set;
                    fixed (VkWriteDescriptorSet* pWrites = _descriptors.ScratchWrites)
                    {
                        _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    _batch.CacheDescriptorSet(setLayouts[setIdx], sigHash, _descriptors.BatchDescriptorKeyScratch, set);
                    outSets[setIdx] = set;
                }
                else
                {
                    var alloc = _context.AllocateDescriptorSet(setLayouts[setIdx], requiredCountsPerSet[setIdx], setUsesUpdateAfterBind[setIdx]);
                    asyncComputeSets.Add(alloc);
                    _descriptorSetsAllocated++;
                    for (int w = 0; w < writeCount; w++) _descriptors.ScratchWrites[w].DstSet = alloc.Set;
                    fixed (VkWriteDescriptorSet* pWrites = _descriptors.ScratchWrites)
                    {
                        _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    outSets[setIdx] = alloc.Set;
                }
            }
        }

        return setCount;
    }

    private static ulong ComputeDescriptorSignatureHash(ulong setLayout, ReadOnlySpan<ulong> values)
    {
        // FNV-1a 64-bit mixing with SplitMix64 finalizer for low-collision batch deduplication
        ulong h = 14695981039346656037UL ^ setLayout;
        h *= 1099511628211UL;
        for (int i = 0; i < values.Length; i++)
        {
            h ^= values[i];
            h *= 1099511628211UL;
        }
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return h;
    }

    internal static int PackDescriptorSlot(int descriptorSet, int binding) =>
        descriptorSet > 0 ? (descriptorSet << 16) | (binding & 0xFFFF) : binding;

    private static bool TryFindStageBinding<THandle>(
        Dictionary<(ShaderPreviewProgramKind Stage, int Slot), THandle> table,
        ShaderPreviewProgramKind[] stages,
        int descriptorSet,
        int bindingSlot,
        Func<THandle, bool> isValid,
        out THandle found,
        out bool usedUnpackedFallback,
        bool allowCrossStageFallback = true)
    {
        usedUnpackedFallback = false;
        int packed = PackDescriptorSlot(descriptorSet, bindingSlot);
        if (packed != bindingSlot)
        {
            foreach (var stage in stages)
            {
                if (table.TryGetValue((stage, packed), out var h) && isValid(h))
                {
                    found = h;
                    return true;
                }
            }
            if (allowCrossStageFallback)
            {
                foreach (var ((_, s), h) in table)
                {
                    if (s == packed && isValid(h))
                    {
                        found = h;
                        return true;
                    }
                }
            }
        }

        foreach (var stage in stages)
        {
            if (table.TryGetValue((stage, bindingSlot), out var h) && isValid(h))
            {
                usedUnpackedFallback = descriptorSet > 0;
                found = h;
                return true;
            }
        }
        if (allowCrossStageFallback)
        {
            foreach (var ((_, s), h) in table)
            {
                if (s == bindingSlot && isValid(h))
                {
                    usedUnpackedFallback = descriptorSet > 0;
                    found = h;
                    return true;
                }
            }
        }

        found = default!;
        return false;
    }

    private void ResolveActiveBufferAndBaseOffset(VkBufferResource res, out ulong buffer, out ulong baseOffset)
    {
        if (res.RingActiveBuffer != 0)
        {
            int curSlot = _context.ActiveCommandSlot;
            if (res.RingActiveSlot == curSlot)
            {
                buffer = res.RingActiveBuffer;
                baseOffset = res.RingActiveOffset;
                return;
            }

            // Cross-frame persistence: a previous command slot still holds the latest ring slice.
            // If the base buffer is no longer in flight (graphics or async compute), persist back into base;
            // otherwise copy into the current slot's ring. Never clear RingActiveSlot while async compute reads it.
            ulong pendingCompute = _compute.PendingBufferSequence;
            if (res.IsReadByCompute(res.RingActiveBuffer, pendingCompute))
            {
                WaitForCompute();
                pendingCompute = 0;
            }
            bool baseBusy = (_batch.IsOpen && res.LastUsedInBatchSeq == _batch.Sequence)
                || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq)
                || res.IsReadByCompute(res.Buffer, pendingCompute);
            if (!baseBusy && res.MappedPtr != null && res.RingMappedPtr != null && res.RingDataBytes > 0)
            {
                ulong copyLen = Math.Min((ulong)res.RingDataBytes, res.AllocatedSize);
                Buffer.MemoryCopy(res.RingMappedPtr, res.MappedPtr, res.AllocatedSize, copyLen);
                if (res.Kind == PreviewBufferKind.Constant && copyLen < res.AllocatedSize)
                {
                    ClearNativeBytes((byte*)res.MappedPtr + copyLen, res.AllocatedSize - copyLen);
                }
                if (res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource)
                {
                    res.ByteSize = (long)Math.Min(res.AllocatedSize, (ulong)long.MaxValue);
                }
                res.RingActiveSlot = -1;
                res.RingActiveBuffer = 0;
                res.RingActiveOffset = 0;
                res.RingMappedPtr = null;
                res.RingDataBytes = 0;
                MarkBufferSetsDirty();
                buffer = res.Buffer;
                baseOffset = 0UL;
                return;
            }
            if (res.RingMappedPtr != null && res.RingDataBytes > 0)
            {
                ulong align = res.Kind == PreviewBufferKind.Constant ? _uboOffsetAlignment : 16UL;
                ulong ringBytes = (ulong)res.RingDataBytes;
                var copied = _uploads.Allocate(ringBytes, align);
                Buffer.MemoryCopy(res.RingMappedPtr, copied.MappedPtr, ringBytes, ringBytes);
                res.RingActiveSlot = copied.Slot;
                res.RingActiveBuffer = copied.Buffer;
                res.RingActiveOffset = copied.Offset;
                res.RingMappedPtr = copied.MappedPtr;
                MarkBufferSetsDirty();
                buffer = copied.Buffer;
                baseOffset = copied.Offset;
                return;
            }
        }
        buffer = res.Buffer;
        baseOffset = 0UL;
    }

    private void ResolveUniformBuffer(MergedDescriptorBinding binding, int arrayIndex, out ulong buffer, out ulong offset, out ulong range, ref byte unpackedFallbackMask, bool isCompute = false)
    {
        int slot = binding.SourceSlot + arrayIndex;
        BoundConstantBuffer bound = default;
        if (binding.Strict) bound = RequireBinding(_boundConstantBuffers, binding, slot);
        bool found = binding.Strict;
        if (!found)
        {
            found = TryFindStageBinding(_boundConstantBuffers, binding.Stages, binding.Set, slot, static b => b.Handle.IsValid, out bound, out bool fb, allowCrossStageFallback: !binding.FromDxbc);
            if (fb) unpackedFallbackMask |= UnpackedFallbackBuffer;
        }
        if (found)
        {
            var res = _resources.GetBuffer(bound.Handle);
            ResolveActiveBufferAndBaseOffset(res, out ulong activeBuf, out ulong baseOffset);
            _descriptors.ScratchBuffers.Add((res, activeBuf));
            buffer = activeBuf;
            offset = baseOffset + (ulong)Math.Max(0, bound.ByteOffset);
            long remaining = Math.Max(0L, res.ByteSize - bound.ByteOffset);
            range = bound.ByteSize > 0
                ? (ulong)Math.Min((long)bound.ByteSize, remaining)
                : (ulong)remaining;
            return;
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackBuffer;
        }
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DummyUniformBuffer,
            binding,
            slot,
            isCompute,
            binding.FromDxbc ? "Unbound DXBC uniform buffer (cross-stage fallback disabled)" : "Unbound uniform buffer");
        buffer = _resources.DummyBuffer;
        offset = 0;
        range = DummyBufferBytes;
    }

    private void ResolveStorageBuffer(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, out ulong buffer, out ulong offset, out ulong range, ref byte unpackedFallbackMask)
    {
        offset = 0UL;
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);

        // DXBC strict separation between SRV bank 1 (tN) and UAV bank 3 (uN)
        if (binding.FromDxbc)
        {
            if (binding.IsDxbcUav)
            {
                if (binding.Set > 0)
                {
                    unpackedFallbackMask |= UnpackedFallbackBuffer;
                    MarkBufferSetIndex(binding.Set);
                }
                if (isCompute && _boundComputeOutputBuffers.TryGetValue(slot, out var outCb) && outCb.IsValid)
                {
                    var cb = _resources.GetComputeBuffer(outCb);
                    _descriptors.ScratchComputeBuffers.Add(cb);
                    buffer = cb.Buffer;
                    range = (ulong)cb.ByteSize;
                    return;
                }
                if (isCompute && _boundComputeOutputIndirects.TryGetValue(slot, out var outInd) && outInd.IsValid &&
                    _resources.IndirectBuffers.TryGetValue(outInd.Id, out var indBuf))
                {
                    _descriptors.ScratchIndirectBuffers.Add(indBuf);
                    buffer = indBuf.Buffer;
                    range = checked((ulong)indBuf.Capacity * IndirectStride);
                    return;
                }
                if (!isCompute && _activeRenderPass.AppendTarget.IsValid)
                {
                    int appendDataSlot = ResolveActiveDxbcAppendDataSlot();
                    if (appendDataSlot >= 0 && (slot == appendDataSlot || slot == 128 + appendDataSlot))
                    {
                        var append = _resources.GetAppendBuffer(_activeRenderPass.AppendTarget);
                        _descriptors.ScratchAppendBuffers.Add(append);
                        if (slot >= 128)
                        {
                            buffer = append.CounterBuffer;
                            range = sizeof(uint);
                        }
                        else
                        {
                            buffer = append.DataBuffer;
                            range = (ulong)(append.Capacity * append.ElementStride);
                        }
                        return;
                    }
                }
                RecordDescriptorFallback(
                    VulkanFallbackResourceKind.DummyStorageBuffer,
                    binding,
                    slot,
                    isCompute,
                    isCompute ? "Unbound DXBC compute UAV storage buffer" : "Unbound DXBC non-compute UAV storage buffer");
                buffer = _resources.DummyBuffer;
                range = DummyBufferBytes;
                return;
            }
            if (TryFindStageBinding(_boundStructuredBuffers, binding.Stages, binding.Set, slot,
                    static s => s.Buffer.IsValid || s.ComputeBuffer.IsValid || s.AppendBuffer.IsValid || s.IndirectBuffer.IsValid, out var srvSrc, out bool fbDx, allowCrossStageFallback: false))
            {
                if (fbDx) unpackedFallbackMask |= UnpackedFallbackBuffer;
                ResolveStructuredVkBuffer(srvSrc, out buffer, out offset, out range);
                return;
            }
            if (binding.Set > 0)
            {
                unpackedFallbackMask |= UnpackedFallbackBuffer;
            }
            RecordDescriptorFallback(
                VulkanFallbackResourceKind.DummyStorageBuffer,
                binding,
                slot,
                isCompute,
                "Unbound DXBC SRV storage buffer");
            buffer = _resources.DummyBuffer;
            range = DummyBufferBytes;
            return;
        }

        if (binding.Strict)
        {
            if (isCompute && _boundComputeOutputBuffers.TryGetValue(packed, out var output))
            {
                MarkBufferSetIndex(binding.Set);
                var compute = _resources.GetComputeBuffer(output);
                _descriptors.ScratchComputeBuffers.Add(compute);
                buffer = compute.Buffer;
                range = (ulong)compute.ByteSize;
            }
            else if (isCompute && _boundComputeOutputIndirects.TryGetValue(packed, out var indOut) && _resources.IndirectBuffers.TryGetValue(indOut.Id, out var ind))
            {
                MarkBufferSetIndex(binding.Set);
                _descriptors.ScratchIndirectBuffers.Add(ind);
                buffer = ind.Buffer;
                range = checked((ulong)ind.Capacity * IndirectStride);
            }
            else ResolveStructuredVkBuffer(RequireBinding(_boundStructuredBuffers, binding, slot), out buffer, out offset, out range);
            return;
        }
        if (isCompute)
        {
            if (packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var packedOut) && packedOut.IsValid)
            {
                MarkBufferSetIndex(binding.Set);
                var cb = _resources.GetComputeBuffer(packedOut);
                _descriptors.ScratchComputeBuffers.Add(cb);
                buffer = cb.Buffer;
                range = (ulong)cb.ByteSize;
                return;
            }
            if (_boundComputeOutputBuffers.TryGetValue(slot, out var unpackedOut) && unpackedOut.IsValid)
            {
                if (packed != slot)
                {
                    unpackedFallbackMask |= UnpackedFallbackBuffer;
                    MarkBufferSetIndex(binding.Set);
                }
                var cb = _resources.GetComputeBuffer(unpackedOut);
                _descriptors.ScratchComputeBuffers.Add(cb);
                buffer = cb.Buffer;
                range = (ulong)cb.ByteSize;
                return;
            }
            if (packed != slot && _boundComputeOutputIndirects.TryGetValue(packed, out var packedInd) && packedInd.IsValid &&
                _resources.IndirectBuffers.TryGetValue(packedInd.Id, out var packedIndRes))
            {
                MarkBufferSetIndex(binding.Set);
                _descriptors.ScratchIndirectBuffers.Add(packedIndRes);
                buffer = packedIndRes.Buffer;
                range = checked((ulong)packedIndRes.Capacity * IndirectStride);
                return;
            }
            if (_boundComputeOutputIndirects.TryGetValue(slot, out var unpackedInd) && unpackedInd.IsValid &&
                _resources.IndirectBuffers.TryGetValue(unpackedInd.Id, out var unpackedIndRes))
            {
                if (packed != slot)
                {
                    unpackedFallbackMask |= UnpackedFallbackBuffer;
                    MarkBufferSetIndex(binding.Set);
                }
                _descriptors.ScratchIndirectBuffers.Add(unpackedIndRes);
                buffer = unpackedIndRes.Buffer;
                range = checked((ulong)unpackedIndRes.Capacity * IndirectStride);
                return;
            }
        }

        if (TryFindStageBinding(_boundStructuredBuffers, binding.Stages, binding.Set, slot,
                static s => s.Buffer.IsValid || s.ComputeBuffer.IsValid || s.AppendBuffer.IsValid || s.IndirectBuffer.IsValid, out var src, out bool fb))
        {
            if (fb) unpackedFallbackMask |= UnpackedFallbackBuffer;
            ResolveStructuredVkBuffer(src, out buffer, out offset, out range);
            return;
        }

        if (packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var packedFallbackOut) && packedFallbackOut.IsValid)
        {
            MarkBufferSetIndex(binding.Set);
            var cb = _resources.GetComputeBuffer(packedFallbackOut);
            _descriptors.ScratchComputeBuffers.Add(cb);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }
        if (_boundComputeOutputBuffers.TryGetValue(slot, out var unpackedFallbackOut) && unpackedFallbackOut.IsValid)
        {
            if (packed != slot)
            {
                unpackedFallbackMask |= UnpackedFallbackBuffer;
                MarkBufferSetIndex(binding.Set);
            }
            var cb = _resources.GetComputeBuffer(unpackedFallbackOut);
            _descriptors.ScratchComputeBuffers.Add(cb);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }

        if (!isCompute && _activeRenderPass.AppendTarget.IsValid)
        {
            if (binding.Set > 0)
            {
                unpackedFallbackMask |= UnpackedFallbackBuffer;
                MarkBufferSetIndex(binding.Set);
            }
            var append = _resources.GetAppendBuffer(_activeRenderPass.AppendTarget);
            _descriptors.ScratchAppendBuffers.Add(append);
            buffer = append.DataBuffer;
            range = (ulong)(append.Capacity * append.ElementStride);
            return;
        }

        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackBuffer;
            MarkBufferSetIndex(binding.Set);
        }
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DummyStorageBuffer,
            binding,
            slot,
            isCompute,
            "Unbound storage buffer");
        buffer = _resources.DummyBuffer;
        range = DummyBufferBytes;
    }

    private int ResolveActiveDxbcAppendDataSlot()
    {
        var sets = _activeGraphicsPipeline?.SetsByIndex;
        if (sets == null)
        {
            return -1;
        }

        int firstDataSlot = -1;
        for (int s = 0; s < sets.Length; s++)
        {
            var mergedSet = sets[s];
            if (mergedSet == null) continue;
            var bindings = mergedSet.Bindings;
            for (int i = 0; i < bindings.Length; i++)
            {
                var b = bindings[i];
                if (!b.FromDxbc || !b.IsDxbcUav) continue;
                if (b.SourceSlot >= 128)
                {
                    return b.SourceSlot - 128;
                }
                if (firstDataSlot < 0 || b.SourceSlot < firstDataSlot)
                {
                    firstDataSlot = b.SourceSlot;
                }
            }
        }
        return firstDataSlot;
    }

    private void ResolveStructuredVkBuffer(BoundStructuredSource src, out ulong buffer, out ulong offset, out ulong range)
    {
        offset = 0UL;
        if (src.Buffer.IsValid)
        {
            var b = _resources.GetBuffer(src.Buffer);
            ResolveActiveBufferAndBaseOffset(b, out buffer, out offset);
            _descriptors.ScratchBuffers.Add((b, buffer));
            if (b.RingActiveBuffer != 0 && buffer == b.RingActiveBuffer && b.RingDataBytes > 0)
            {
                range = (ulong)b.RingDataBytes;
            }
            else
            {
                range = offset < (ulong)b.ByteSize ? (ulong)b.ByteSize - offset : 0UL;
            }
            return;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(src.ComputeBuffer);
            _descriptors.ScratchComputeBuffers.Add(cb);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }
        if (src.IndirectBuffer.IsValid && _resources.IndirectBuffers.TryGetValue(src.IndirectBuffer.Id, out var ind))
        {
            _descriptors.ScratchIndirectBuffers.Add(ind);
            buffer = ind.Buffer;
            range = checked((ulong)ind.Capacity * IndirectStride);
            return;
        }
        var ab = _resources.GetAppendBuffer(src.AppendBuffer);
        _descriptors.ScratchAppendBuffers.Add(ab);
        buffer = ab.DataBuffer;
        range = (ulong)(ab.Capacity * ab.ElementStride);
    }

    private static T RequireBinding<T>(Dictionary<(ShaderPreviewProgramKind Stage, int Slot), T> table,
        MergedDescriptorBinding binding, int slot) where T : struct
    {
        int packed = PackDescriptorSlot(binding.Set, slot);
        T? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!table.TryGetValue((stage, packed), out var value)) continue;
            if (result.HasValue && !EqualityComparer<T>.Default.Equals(result.Value, value))
                throw new InvalidOperationException($"Conflicting resources at set {binding.Set}, slot {slot}.");
            result = value;
        }
        return result ?? throw new InvalidOperationException($"Missing {typeof(T).Name} at set {binding.Set}, slot {slot}.");
    }

    private static bool IsBoundAsComputeStorageTexture(VkTextureResource tex) =>
        tex.ComputeStorageBindCount > 0;

    private VkTextureResource ResolveSampledTextureView(MergedDescriptorBinding binding, int arrayIndex, out ulong view, ref byte unpackedFallbackMask, bool isCompute = false)
    {
        int slot = binding.SourceSlot + arrayIndex;
        VkTextureResource tex = ResolveSampledTexture(binding, arrayIndex, ref unpackedFallbackMask, isCompute);
        int packed = PackDescriptorSlot(binding.Set, slot);
        for (int i = 0; i < binding.Stages.Length; i++)
        {
            var st = binding.Stages[i];
            if (_boundTextureMips.TryGetValue((st, packed), out int mip))
            {
                if (i > 0 && binding.Set > 0)
                {
                    unpackedFallbackMask |= UnpackedFallbackTexture;
                }
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
            if (packed != slot && _boundTextureMips.TryGetValue((st, slot), out mip))
            {
                unpackedFallbackMask |= UnpackedFallbackTexture;
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackTexture;
        }
        view = tex.SampledView;
        return tex;
    }

    private VkTextureResource ResolveStorageTextureView(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, out ulong view, ref byte unpackedFallbackMask)
    {
        int slot = binding.SourceSlot + arrayIndex;
        VkTextureResource tex = ResolveStorageTexture(binding, arrayIndex, isCompute, ref unpackedFallbackMask);
        if (isCompute)
        {
            int packed = PackDescriptorSlot(binding.Set, slot);
            if (_boundComputeOutputMips.TryGetValue(packed, out int mip))
            {
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
            if (packed != slot && _boundComputeOutputMips.TryGetValue(slot, out mip))
            {
                unpackedFallbackMask |= UnpackedFallbackTexture;
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
            if (binding.Set > 0)
            {
                unpackedFallbackMask |= UnpackedFallbackTexture;
            }
        }
        view = tex.AttachmentView;
        return tex;
    }

    private ulong GetOrCreateSingleMipView(VkTextureResource tex, int mipLevel)
    {
        int clampedMip = Math.Clamp(mipLevel, 0, Math.Max(0, tex.Desc.MipLevels - 1));
        if (tex.SingleMipViews != null && tex.SingleMipViews.TryGetValue(clampedMip, out ulong cached))
        {
            return cached;
        }

        var identity = new VkComponentMapping
        {
            R = VK_COMPONENT_SWIZZLE_IDENTITY,
            G = VK_COMPONENT_SWIZZLE_IDENTITY,
            B = VK_COMPONENT_SWIZZLE_IDENTITY,
            A = VK_COMPONENT_SWIZZLE_IDENTITY
        };
        uint viewType = tex.Desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
            ShaderPreviewTextureDimension.Cube => VK_IMAGE_VIEW_TYPE_CUBE,
            ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_CUBE_ARRAY,
            ShaderPreviewTextureDimension.Texture2DArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
            _ => tex.ArrayLayers > 1 ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D
        };
        uint aspect = tex.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
        ulong view = CreateImageViewInternal(tex.Image, viewType, tex.Format.VkFormat, identity, aspect,
            (uint)clampedMip, 1u, 0u, tex.ArrayLayers);
        tex.SingleMipViews ??= new Dictionary<int, ulong>();
        tex.SingleMipViews[clampedMip] = view;
        return view;
    }

    private VkTextureResource ResolveSampledTexture(MergedDescriptorBinding binding, int arrayIndex, ref byte unpackedFallbackMask, bool isCompute = false)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
            return _resources.GetTexture(RequireBinding(_boundTextures, binding, slot));
        if (TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, out bool fb, allowCrossStageFallback: !binding.FromDxbc))
        {
            if (fb) unpackedFallbackMask |= UnpackedFallbackTexture;
            return _resources.GetTexture(handle);
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackTexture;
        }
        bool matchedDimension = _resources.DummyTextures.TryGetValue(binding.TextureDimension, out var dummy);
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DummySampledTexture,
            binding,
            slot,
            isCompute,
            GetSampledTextureFallbackReason(binding.TextureDimension, matchedDimension));
        return matchedDimension
            ? dummy!
            : _resources.DummyTextures[ShaderPreviewTextureDimension.Texture2D];
    }

    private ulong ResolveSampler(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, ref byte unpackedFallbackMask)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
        {
            var strictRes = _resources.GetSampler(RequireBinding(_boundSamplers, binding, slot));
            if (isCompute) _descriptors.ScratchSamplers.Add(strictRes);
            return strictRes.Sampler;
        }
        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, out bool fb, allowCrossStageFallback: !binding.FromDxbc))
        {
            if (fb) unpackedFallbackMask |= UnpackedFallbackSampler;
            var res = _resources.GetSampler(handle);
            if (isCompute) _descriptors.ScratchSamplers.Add(res);
            return res.Sampler;
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackSampler;
        }
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DefaultSampler,
            binding,
            slot,
            isCompute,
            "Unbound sampler");
        return _resources.DefaultSampler;
    }

    private ulong ResolveSamplerForCombined(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, ref byte unpackedFallbackMask)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int explicitSamplerSlot = binding.AssociatedSamplerSlot >= 0 ? binding.AssociatedSamplerSlot + arrayIndex : slot;
        if (binding.Strict)
        {
            var strictRes = _resources.GetSampler(RequireBinding(_boundSamplers, binding, explicitSamplerSlot));
            if (isCompute) _descriptors.ScratchSamplers.Add(strictRes);
            return strictRes.Sampler;
        }

        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, explicitSamplerSlot, static h => h.IsValid, out var handle, out bool fb, allowCrossStageFallback: !binding.FromDxbc))
        {
            if (fb) unpackedFallbackMask |= UnpackedFallbackSampler;
            var res = _resources.GetSampler(handle);
            if (isCompute) _descriptors.ScratchSamplers.Add(res);
            return res.Sampler;
        }
        if (explicitSamplerSlot != slot)
        {
            if (binding.Set > 0)
            {
                unpackedFallbackMask |= UnpackedFallbackSampler;
            }
            if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var slotHandle, out _, allowCrossStageFallback: !binding.FromDxbc))
            {
                var res = _resources.GetSampler(slotHandle);
                if (isCompute) _descriptors.ScratchSamplers.Add(res);
                return res.Sampler;
            }
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackSampler;
        }
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DefaultSampler,
            binding,
            explicitSamplerSlot,
            isCompute,
            explicitSamplerSlot != slot
                ? "Unbound combined image sampler (associated sampler and texture slots unbound)"
                : "Unbound combined image sampler");
        return _resources.DefaultSampler;
    }

    private VkTextureResource ResolveStorageTexture(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, ref byte unpackedFallbackMask)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);
        if (binding.FromDxbc && binding.IsDxbcUav)
        {
            if (binding.Set > 0)
            {
                unpackedFallbackMask |= UnpackedFallbackTexture;
            }
            if (_boundComputeOutputTextures.TryGetValue(slot, out var dxOut) && dxOut.IsValid)
            {
                return _resources.GetTexture(dxOut);
            }
            RecordDescriptorFallback(
                VulkanFallbackResourceKind.DummyStorageTexture,
                binding,
                slot,
                isCompute,
                "Unbound DXBC UAV storage texture");
            return _resources.DummyStorageTexture!;
        }
        if (binding.Strict)
        {
            if (isCompute)
            {
                if (!_boundComputeOutputTextures.TryGetValue(packed, out var computeHandle) || !computeHandle.IsValid)
                {
                    throw new InvalidOperationException($"Missing compute output storage texture at set {binding.Set}, binding {binding.Binding} (slot {slot}, packed {packed}).");
                }
                return _resources.GetTexture(computeHandle);
            }
            return _resources.GetTexture(RequireBinding(_boundTextures, binding, slot));
        }
        if (packed != slot && _boundComputeOutputTextures.TryGetValue(packed, out var packedHandle) && packedHandle.IsValid)
        {
            return _resources.GetTexture(packedHandle);
        }
        if (_boundComputeOutputTextures.TryGetValue(slot, out var unpackedHandle) && unpackedHandle.IsValid)
        {
            if (packed != slot)
            {
                unpackedFallbackMask |= UnpackedFallbackTexture;
            }
            return _resources.GetTexture(unpackedHandle);
        }
        if (!isCompute && TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, out bool fb, allowCrossStageFallback: !binding.FromDxbc))
        {
            if (fb || packed != slot) unpackedFallbackMask |= UnpackedFallbackTexture;
            return _resources.GetTexture(handle);
        }
        if (binding.Set > 0)
        {
            unpackedFallbackMask |= UnpackedFallbackTexture;
        }
        RecordDescriptorFallback(
            VulkanFallbackResourceKind.DummyStorageTexture,
            binding,
            slot,
            isCompute,
            "Unbound storage texture");
        return _resources.DummyStorageTexture!;
    }
}
