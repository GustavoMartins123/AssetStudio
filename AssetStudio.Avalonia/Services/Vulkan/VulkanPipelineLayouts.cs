using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct PipelineLayoutBuildResult(
    ulong[] SetLayouts,
    ulong PipelineLayout,
    MergedDescriptorSet?[] SetsByIndex,
    int[] EntriesPerSet,
    VulkanDescriptorCounts[] RequiredCountsPerSet,
    bool[] SetUsesUpdateAfterBind,
    bool[] SetHasRuntimeArray)
{
    internal bool UsesPushDescriptorSet0 { get; init; }
    internal VkPushConstantRange[] PushConstantRanges { get; init; } = [];
}

internal sealed record MergedDescriptorBinding(
    int Set,
    int Binding,
    uint DescriptorType,
    int DescriptorCount,
    uint StageFlags,
    ShaderPreviewTextureDimension TextureDimension,
    ShaderPreviewProgramKind[] Stages,
    int AssociatedSamplerSlot,
    bool IsRuntimeArray,
    bool Strict,
    int SourceSlot,
    bool FromDxbc = false,
    bool IsDxbcUav = false,
    string? BufferName = null);

internal sealed record MergedDescriptorSet(int SetIndex, MergedDescriptorBinding[] Bindings)
{
    // The native layout omits the source register, stage lookup order and
    // translation rules. They must agree before using another shader's set.
    internal bool HasSameSources(MergedDescriptorSet? previous)
    {
        if (ReferenceEquals(this, previous)) return true;
        if (previous == null || previous.SetIndex != SetIndex || Bindings.Length != previous.Bindings.Length)
            return false;
        for (int i = 0; i < Bindings.Length; i++)
        {
            var a = Bindings[i];
            var b = previous.Bindings[i];
            if (a.Set != b.Set || a.Binding != b.Binding || a.DescriptorType != b.DescriptorType ||
                a.DescriptorCount != b.DescriptorCount || a.StageFlags != b.StageFlags ||
                a.SourceSlot != b.SourceSlot || a.FromDxbc != b.FromDxbc || a.Strict != b.Strict ||
                a.AssociatedSamplerSlot != b.AssociatedSamplerSlot || a.TextureDimension != b.TextureDimension ||
                a.IsDxbcUav != b.IsDxbcUav || a.IsRuntimeArray != b.IsRuntimeArray || a.BufferName != b.BufferName ||
                !a.Stages.AsSpan().SequenceEqual(b.Stages))
                return false;
        }
        return true;
    }
}

/// <summary>Builds and deduplicates device-owned descriptor set and pipeline layouts.</summary>
internal sealed unsafe class VulkanPipelineLayouts(VulkanContext context, VulkanContextCapabilities caps, VkPhysicalDeviceLimits limits)
{
    private sealed class MergedDescriptorSetCollection : List<MergedDescriptorSet>
    {
        internal VkPushConstantRange[] PushConstantRanges { get; init; } = [];
    }

    private readonly object _layoutCacheLock = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedSetLayouts = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedPipelineLayouts = new();
    private readonly ConcurrentDictionary<ulong, ulong> _descriptorUpdateTemplates = new();
    private ulong _emptySetLayout;
    private long _descriptorSetLayoutsCreated;
    private long _pipelineLayoutsCreated;
    private long _descriptorUpdateTemplatesCreated;

    internal long DescriptorSetLayoutsCreated => Interlocked.Read(ref _descriptorSetLayoutsCreated);
    internal long PipelineLayoutsCreated => Interlocked.Read(ref _pipelineLayoutsCreated);
    internal long DescriptorUpdateTemplatesCreated => Interlocked.Read(ref _descriptorUpdateTemplatesCreated);

    internal PipelineLayoutBuildResult CreateDescriptorAndPipelineLayouts(
        IReadOnlyList<MergedDescriptorSet> sets) =>
        CreateDescriptorAndPipelineLayouts(
            sets,
            sets is MergedDescriptorSetCollection col ? col.PushConstantRanges : []);

    internal PipelineLayoutBuildResult CreateDescriptorAndPipelineLayouts(
        IReadOnlyList<MergedDescriptorSet> sets,
        IReadOnlyList<VkPushConstantRange> pushConstantRanges)
    {
        VkPushConstantRange[] validatedPushRanges = ValidateAndNormalizePushConstantRanges(pushConstantRanges);
        if (sets.Count == 0)
        {
            ulong emptyPipelineLayout = GetOrCreatePipelineLayout([], validatedPushRanges);
            return new PipelineLayoutBuildResult([], emptyPipelineLayout, [], [], [], [], []);
        }

        int maxSet = sets.Max(s => s.SetIndex);
        if (maxSet < 0 || maxSet >= limits.MaxBoundDescriptorSets)
        {
            throw new InvalidDataException($"SPIR-V descriptor set {maxSet} exceeds maxBoundDescriptorSets ({limits.MaxBoundDescriptorSets}).");
        }

        long images = 0, samplers = 0;
        bool anyUpdateAfterBind = false;
        foreach (var set in sets)
        {
            foreach (var binding in set.Bindings)
            {
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    images += binding.DescriptorCount;
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    samplers += binding.DescriptorCount;
                if (!binding.IsRuntimeArray) continue;
                if (caps.SupportsUpdateAfterBindSampledImages) anyUpdateAfterBind = true;
                foreach (var other in set.Bindings)
                {
                    if (other == binding || other.Binding >= binding.Binding + binding.DescriptorCount ||
                        binding.Binding >= other.Binding + other.DescriptorCount) continue;
                    throw new InvalidDataException($"Runtime descriptor slots overlap at set {set.SetIndex}, binding {binding.Binding} with binding {other.Binding} (type {other.DescriptorType}).");
                }
            }
        }

        long maxSampledImagesLimit = anyUpdateAfterBind && caps.MaxBindlessTextures > 0
            ? Math.Max((long)limits.MaxDescriptorSetSampledImages, caps.MaxBindlessTextures)
            : limits.MaxDescriptorSetSampledImages;
        long maxSamplersLimit = anyUpdateAfterBind && caps.MaxBindlessTextures > 0
            ? Math.Max((long)limits.MaxDescriptorSetSamplers, caps.MaxBindlessTextures)
            : limits.MaxDescriptorSetSamplers;
        if (images > maxSampledImagesLimit || samplers > maxSamplersLimit)
            throw new NotSupportedException("Pipeline exceeds Vulkan sampled image or sampler limits.");

        int setCount = maxSet + 1;
        var setLayouts = new ulong[setCount];
        var setsByIndex = new MergedDescriptorSet?[setCount];
        var entriesPerSet = new int[setCount];
        var requiredCountsPerSet = new VulkanDescriptorCounts[setCount];
        var setUsesUpdateAfterBind = new bool[setCount];
        var setHasRuntimeArray = new bool[setCount];
        foreach (var s in sets)
        {
            setsByIndex[s.SetIndex] = s;
        }

        for (int setIdx = 0; setIdx < setCount; setIdx++)
        {
            var mergedSet = setsByIndex[setIdx];
            if (mergedSet != null && mergedSet.Bindings.Length > 0)
            {
                var vkBindings = new VkDescriptorSetLayoutBinding[mergedSet.Bindings.Length];
                uint[]? bindingFlags = null;
                bool hasRuntime = false;
                bool useUpdateAfterBind = false;
                int totalEntries = 0;
                uint uboCount = 0, dynUboCount = 0, sampledCount = 0, samplerCount = 0, combinedCount = 0, ssboCount = 0, storageImgCount = 0, uniformTexelCount = 0, storageTexelCount = 0;

                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    if (mergedSet.Bindings[i].IsRuntimeArray)
                    {
                        hasRuntime = true;
                        break;
                    }
                }

                // Promote up to maxDescriptorSetUniformBuffersDynamic Set 0 uniform buffer bindings
                // to VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, prioritizing high-churn per-draw/material
                // buffers and balancing VS/PS slots instead of letting low Vertex binding numbers starve Pixel.
                uint maxDynamicUbos = (setIdx == 0 && !hasRuntime) ? limits.MaxDescriptorSetUniformBuffersDynamic : 0u;
                bool[]? promoteToDynamic = SelectDynamicUniformBufferBindings(mergedSet.Bindings, maxDynamicUbos);
                MergedDescriptorBinding[]? promotedBindings = null;
                if (promoteToDynamic != null)
                {
                    promotedBindings = new MergedDescriptorBinding[mergedSet.Bindings.Length];
                }

                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var b = mergedSet.Bindings[i];
                    int descCount = Math.Max(1, b.DescriptorCount);
                    uint effectiveType = (promoteToDynamic != null && promoteToDynamic[i])
                        ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                        : b.DescriptorType;
                    if (promotedBindings != null)
                    {
                        promotedBindings[i] = effectiveType != b.DescriptorType
                            ? b with { DescriptorType = effectiveType }
                            : b;
                    }

                    totalEntries += descCount;
                    switch (effectiveType)
                    {
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER: uboCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC: dynUboCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE: sampledCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_SAMPLER: samplerCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER: combinedCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER: ssboCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE: storageImgCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER: uniformTexelCount += (uint)descCount; break;
                        case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER: storageTexelCount += (uint)descCount; break;
                    }
                    vkBindings[i] = new VkDescriptorSetLayoutBinding
                    {
                        Binding = (uint)b.Binding,
                        DescriptorType = effectiveType,
                        DescriptorCount = (uint)descCount,
                        StageFlags = b.StageFlags
                    };
                    if (b.IsRuntimeArray)
                    {
                        hasRuntime = true;
                        uint bf = 0u;
                        if (caps.SupportsPartiallyBoundDescriptors)
                        {
                            bf |= VK_DESCRIPTOR_BINDING_PARTIALLY_BOUND_BIT;
                        }
                        if (caps.SupportsUpdateAfterBindSampledImages)
                        {
                            bf |= VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT | VK_DESCRIPTOR_BINDING_UPDATE_UNUSED_WHILE_PENDING_BIT;
                            useUpdateAfterBind = true;
                        }
                        if (bf != 0u)
                        {
                            bindingFlags ??= new uint[mergedSet.Bindings.Length];
                            bindingFlags[i] = bf;
                        }
                    }
                }

                if (promotedBindings != null)
                {
                    setsByIndex[setIdx] = new MergedDescriptorSet(mergedSet.SetIndex, promotedBindings);
                }

                entriesPerSet[setIdx] = totalEntries;
                requiredCountsPerSet[setIdx] = new VulkanDescriptorCounts(uboCount, sampledCount, samplerCount, combinedCount, ssboCount, storageImgCount, dynUboCount, uniformTexelCount, storageTexelCount);
                setHasRuntimeArray[setIdx] = hasRuntime;
                setUsesUpdateAfterBind[setIdx] = useUpdateAfterBind;

                setLayouts[setIdx] = GetOrCreateDescriptorSetLayout(vkBindings, bindingFlags, useUpdateAfterBind, usePushDescriptor: false);
            }
            else
            {
                setLayouts[setIdx] = GetOrCreateEmptyDescriptorSetLayout();
            }
        }

        ulong pl = GetOrCreatePipelineLayout(setLayouts, validatedPushRanges);
        return new PipelineLayoutBuildResult(
            setLayouts, pl, setsByIndex, entriesPerSet, requiredCountsPerSet, setUsesUpdateAfterBind, setHasRuntimeArray);
    }

    internal bool CanUsePushDescriptor(MergedDescriptorSet set, bool allowDynamicUbo = true)
    {
        if (!caps.SupportsPushDescriptor || context.Api.CmdPushDescriptorSet == null || set.Bindings.Length == 0)
        {
            return false;
        }
        // Preserve dynamic-UBO descriptor-set reuse for single-binding dynamic UBO sets.
        if (set.Bindings.Length == 1 && set.Bindings[0].DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC)
        {
            return false;
        }
        long totalCount = 0;
        for (int i = 0; i < set.Bindings.Length; i++)
        {
            var b = set.Bindings[i];
            if (b.IsRuntimeArray || (!allowDynamicUbo && b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC))
            {
                return false;
            }
            totalCount += Math.Max(1, b.DescriptorCount);
        }
        return totalCount > 0 && totalCount <= caps.MaxPushDescriptors;
    }

    internal ulong GetOrCreatePushDescriptorSetLayout(MergedDescriptorSet set)
    {
        if (!CanUsePushDescriptor(set))
        {
            throw new NotSupportedException($"Descriptor set {set.SetIndex} is not eligible for VK_KHR_push_descriptor.");
        }
        var vkBindings = new VkDescriptorSetLayoutBinding[set.Bindings.Length];
        for (int i = 0; i < set.Bindings.Length; i++)
        {
            var b = set.Bindings[i];
            uint effectiveType = b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER
                : b.DescriptorType;
            vkBindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = (uint)b.Binding,
                DescriptorType = effectiveType,
                DescriptorCount = (uint)Math.Max(1, b.DescriptorCount),
                StageFlags = b.StageFlags
            };
        }
        return GetOrCreateDescriptorSetLayout(vkBindings, bindingFlags: null, useUpdateAfterBind: false, usePushDescriptor: true);
    }

    internal bool TryPushDescriptorSet(
        nint cmd,
        uint pipelineBindPoint,
        ulong pipelineLayout,
        uint setIndex,
        ReadOnlySpan<VkWriteDescriptorSet> writes)
    {
        if (!caps.SupportsPushDescriptor || context.Api.CmdPushDescriptorSet == null || writes.IsEmpty || cmd == 0 || pipelineLayout == 0)
        {
            return false;
        }
        fixed (VkWriteDescriptorSet* pWrites = writes)
        {
            context.Api.CmdPushDescriptorSet(cmd, pipelineBindPoint, pipelineLayout, setIndex, (uint)writes.Length, pWrites);
        }
        return true;
    }

    internal ulong GetOrCreateDescriptorUpdateTemplate(ulong setLayout, MergedDescriptorSet set)
    {
        if (setLayout == 0 ||
            set.Bindings.Length == 0 ||
            context.Api.CreateDescriptorUpdateTemplate == null ||
            context.Api.UpdateDescriptorSetWithTemplate == null)
        {
            return 0UL;
        }

        if (_descriptorUpdateTemplates.TryGetValue(setLayout, out ulong cachedTemplate))
        {
            return cachedTemplate;
        }

        lock (_layoutCacheLock)
        {
            if (_descriptorUpdateTemplates.TryGetValue(setLayout, out ulong existing))
            {
                return existing;
            }

            int bufOffset = 0;
            int imgOffset = 0;
            int texelOffset = 0;
            int totalBufBytes = 0;
            int totalImgBytes = 0;
            for (int i = 0; i < set.Bindings.Length; i++)
            {
                var b = set.Bindings[i];
                int count = Math.Max(1, b.DescriptorCount);
                if (b.DescriptorType is VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER or VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC or VK_DESCRIPTOR_TYPE_STORAGE_BUFFER)
                {
                    totalBufBytes += count * sizeof(VkDescriptorBufferInfo);
                }
                else if (b.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER or VK_DESCRIPTOR_TYPE_STORAGE_IMAGE)
                {
                    totalImgBytes += count * sizeof(VkDescriptorImageInfo);
                }
            }
            imgOffset = totalBufBytes;
            texelOffset = totalBufBytes + totalImgBytes;

            var entries = new VkDescriptorUpdateTemplateEntry[set.Bindings.Length];
            for (int i = 0; i < set.Bindings.Length; i++)
            {
                var b = set.Bindings[i];
                int count = Math.Max(1, b.DescriptorCount);
                nuint offset;
                nuint stride;
                if (b.DescriptorType is VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER or VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC or VK_DESCRIPTOR_TYPE_STORAGE_BUFFER)
                {
                    offset = (nuint)bufOffset;
                    stride = (nuint)sizeof(VkDescriptorBufferInfo);
                    bufOffset += count * sizeof(VkDescriptorBufferInfo);
                }
                else if (b.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER or VK_DESCRIPTOR_TYPE_STORAGE_IMAGE)
                {
                    offset = (nuint)imgOffset;
                    stride = (nuint)sizeof(VkDescriptorImageInfo);
                    imgOffset += count * sizeof(VkDescriptorImageInfo);
                }
                else if (b.DescriptorType is VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER or VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER)
                {
                    offset = (nuint)texelOffset;
                    stride = (nuint)sizeof(ulong);
                    texelOffset += count * sizeof(ulong);
                }
                else
                {
                    return 0UL;
                }

                entries[i] = new VkDescriptorUpdateTemplateEntry
                {
                    DstBinding = (uint)b.Binding,
                    DstArrayElement = 0u,
                    DescriptorCount = (uint)count,
                    DescriptorType = b.DescriptorType,
                    Offset = offset,
                    Stride = stride
                };
            }

            fixed (VkDescriptorUpdateTemplateEntry* pEntries = entries)
            {
                var createInfo = new VkDescriptorUpdateTemplateCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO,
                    DescriptorUpdateEntryCount = (uint)entries.Length,
                    PDescriptorUpdateEntries = pEntries,
                    TemplateType = VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET,
                    DescriptorSetLayout = setLayout
                };
                ulong template = 0;
                int res = context.Api.CreateDescriptorUpdateTemplate(context.Device, &createInfo, null, &template);
                if (res != VK_SUCCESS || template == 0)
                {
                    return 0UL;
                }
                _descriptorUpdateTemplates[setLayout] = template;
                Interlocked.Increment(ref _descriptorUpdateTemplatesCreated);
                return template;
            }
        }
    }

    internal void DisposeSharedResources()
    {
        lock (_layoutCacheLock)
        {
            if (context.Api.DestroyDescriptorUpdateTemplate != null)
            {
                foreach (ulong tmpl in _descriptorUpdateTemplates.Values)
                {
                    if (tmpl != 0)
                    {
                        context.Api.DestroyDescriptorUpdateTemplate(context.Device, tmpl, null);
                    }
                }
            }
            _descriptorUpdateTemplates.Clear();

            foreach (ulong pl in _sharedPipelineLayouts.Values)
            {
                if (pl != 0)
                {
                    context.Api.DestroyPipelineLayout(context.Device, pl, null);
                }
            }
            _sharedPipelineLayouts.Clear();

            foreach (ulong dsl in _sharedSetLayouts.Values)
            {
                if (dsl != 0)
                {
                    context.Api.DestroyDescriptorSetLayout(context.Device, dsl, null);
                }
            }
            _sharedSetLayouts.Clear();

            if (_emptySetLayout != 0)
            {
                context.Api.DestroyDescriptorSetLayout(context.Device, _emptySetLayout, null);
                _emptySetLayout = 0;
            }
        }
    }

    private ulong GetOrCreateEmptyDescriptorSetLayout()
    {
        lock (_layoutCacheLock)
        {
            if (_emptySetLayout != 0)
            {
                return _emptySetLayout;
            }

            var emptyDsl = new VkDescriptorSetLayoutCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO
            };
            ulong dsl = 0;
            CheckResult(context.Api.CreateDescriptorSetLayout(context.Device, &emptyDsl, null, &dsl), "vkCreateDescriptorSetLayout(Empty)");
            _emptySetLayout = dsl;
            Interlocked.Increment(ref _descriptorSetLayoutsCreated);
            return dsl;
        }
    }

    private ulong GetOrCreateDescriptorSetLayout(
        VkDescriptorSetLayoutBinding[] vkBindings,
        uint[]? bindingFlags,
        bool useUpdateAfterBind,
        bool usePushDescriptor)
    {
        ShaderContentDigest key = ComputeDescriptorSetLayoutKey(vkBindings, bindingFlags, useUpdateAfterBind, usePushDescriptor);
        lock (_layoutCacheLock)
        {
            if (_sharedSetLayouts.TryGetValue(key, out ulong existing))
            {
                return existing;
            }

            uint flags = 0u;
            if (useUpdateAfterBind) flags |= VK_DESCRIPTOR_SET_LAYOUT_CREATE_UPDATE_AFTER_BIND_POOL_BIT;
            if (usePushDescriptor) flags |= VK_DESCRIPTOR_SET_LAYOUT_CREATE_PUSH_DESCRIPTOR_BIT;

            fixed (VkDescriptorSetLayoutBinding* pB = vkBindings)
            fixed (uint* pFlags = bindingFlags)
            {
                var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_BINDING_FLAGS_CREATE_INFO,
                    BindingCount = bindingFlags != null ? (uint)bindingFlags.Length : 0u,
                    PBindingFlags = pFlags
                };
                var dslInfo = new VkDescriptorSetLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                    PNext = bindingFlags != null ? &flagsInfo : null,
                    Flags = flags,
                    BindingCount = (uint)vkBindings.Length,
                    PBindings = pB
                };
                ulong dsl = 0;
                CheckResult(context.Api.CreateDescriptorSetLayout(context.Device, &dslInfo, null, &dsl), "vkCreateDescriptorSetLayout");
                _sharedSetLayouts[key] = dsl;
                Interlocked.Increment(ref _descriptorSetLayoutsCreated);
                return dsl;
            }
        }
    }

    private VkPushConstantRange[] ValidateAndNormalizePushConstantRanges(IReadOnlyList<VkPushConstantRange> ranges)
    {
        if (ranges.Count == 0)
        {
            return [];
        }
        var normalized = new List<VkPushConstantRange>(ranges.Count);
        for (int i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Size == 0u || r.StageFlags == 0u)
            {
                continue;
            }
            uint alignedOffset = r.Offset & ~3u;
            uint alignedEnd = checked((r.Offset + r.Size + 3u) & ~3u);
            if (caps.MaxPushConstantsSize > 0u && alignedEnd > caps.MaxPushConstantsSize)
            {
                throw new NotSupportedException(
                    $"Pipeline push constant range [{alignedOffset}..{alignedEnd}) exceeds device maxPushConstantsSize ({caps.MaxPushConstantsSize} bytes).");
            }
            normalized.Add(new VkPushConstantRange
            {
                StageFlags = r.StageFlags,
                Offset = alignedOffset,
                Size = alignedEnd - alignedOffset
            });
        }
        if (normalized.Count <= 1)
        {
            return normalized.ToArray();
        }
        normalized.Sort(static (a, b) =>
        {
            int cmp = a.Offset.CompareTo(b.Offset);
            return cmp != 0 ? cmp : a.Size.CompareTo(b.Size);
        });
        var merged = new List<VkPushConstantRange>(normalized.Count);
        var current = normalized[0];
        for (int i = 1; i < normalized.Count; i++)
        {
            var next = normalized[i];
            ulong curEnd = (ulong)current.Offset + current.Size;
            ulong nextEnd = (ulong)next.Offset + next.Size;
            if (next.Offset < curEnd)
            {
                current = new VkPushConstantRange
                {
                    StageFlags = current.StageFlags | next.StageFlags,
                    Offset = current.Offset,
                    Size = (uint)(Math.Max(curEnd, nextEnd) - current.Offset)
                };
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged.ToArray();
    }

    private ulong GetOrCreatePipelineLayout(ReadOnlySpan<ulong> setLayouts, VkPushConstantRange[] pushConstantRanges)
    {
        ShaderContentDigest key = ComputePipelineLayoutKey(setLayouts, pushConstantRanges);
        lock (_layoutCacheLock)
        {
            if (_sharedPipelineLayouts.TryGetValue(key, out ulong existing))
            {
                return existing;
            }

            ulong pl = 0;
            fixed (ulong* pSetLayouts = setLayouts)
            fixed (VkPushConstantRange* pPushRanges = pushConstantRanges)
            {
                var plInfo = new VkPipelineLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                    SetLayoutCount = (uint)setLayouts.Length,
                    PSetLayouts = setLayouts.IsEmpty ? null : pSetLayouts,
                    PushConstantRangeCount = (uint)pushConstantRanges.Length,
                    PPushConstantRanges = pushConstantRanges.Length == 0 ? null : pPushRanges
                };
                CheckResult(context.Api.CreatePipelineLayout(context.Device, &plInfo, null, &pl), "vkCreatePipelineLayout");
            }

            _sharedPipelineLayouts[key] = pl;
            Interlocked.Increment(ref _pipelineLayoutsCreated);
            return pl;
        }
    }

    private static ShaderContentDigest ComputeDescriptorSetLayoutKey(
        VkDescriptorSetLayoutBinding[] vkBindings,
        uint[]? bindingFlags,
        bool useUpdateAfterBind,
        bool usePushDescriptor)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendBool(useUpdateAfterBind);
        builder.AppendBool(usePushDescriptor);
        builder.AppendInt32(vkBindings.Length);
        for (int i = 0; i < vkBindings.Length; i++)
        {
            var b = vkBindings[i];
            builder.AppendUInt32(b.Binding);
            builder.AppendUInt32(b.DescriptorType);
            builder.AppendUInt32(b.DescriptorCount);
            builder.AppendUInt32(b.StageFlags);
            builder.AppendUInt32(bindingFlags != null ? bindingFlags[i] : 0u);
        }
        return builder.Finish();
    }

    private static ShaderContentDigest ComputePipelineLayoutKey(ReadOnlySpan<ulong> setLayouts, VkPushConstantRange[] pushConstantRanges)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(setLayouts.Length);
        for (int i = 0; i < setLayouts.Length; i++)
        {
            builder.AppendUInt64(setLayouts[i]);
        }
        builder.AppendInt32(pushConstantRanges.Length);
        for (int i = 0; i < pushConstantRanges.Length; i++)
        {
            var r = pushConstantRanges[i];
            builder.AppendUInt32(r.StageFlags);
            builder.AppendUInt32(r.Offset);
            builder.AppendUInt32(r.Size);
        }
        return builder.Finish();
    }

    internal static VkPushConstantRange[] MergePushConstantRanges(IReadOnlyList<CompiledSpirVStage> stages)
    {
        var raw = new List<VkPushConstantRange>();
        for (int s = 0; s < stages.Count; s++)
        {
            var stage = stages[s];
            var pushConstants = stage.Reflection.PushConstants;
            for (int i = 0; i < pushConstants.Count; i++)
            {
                var pc = pushConstants[i];
                if (pc.ByteSize <= 0)
                {
                    continue;
                }
                uint stageFlags = pc.StageFlags != 0u ? pc.StageFlags : stage.VkStageBit;
                raw.Add(new VkPushConstantRange
                {
                    StageFlags = stageFlags,
                    Offset = (uint)Math.Max(0, pc.ByteOffset),
                    Size = (uint)pc.ByteSize
                });
            }
        }
        if (raw.Count <= 1)
        {
            return raw.ToArray();
        }
        raw.Sort(static (a, b) =>
        {
            int cmp = a.Offset.CompareTo(b.Offset);
            return cmp != 0 ? cmp : a.Size.CompareTo(b.Size);
        });
        var merged = new List<VkPushConstantRange>(raw.Count);
        var current = raw[0];
        for (int i = 1; i < raw.Count; i++)
        {
            var next = raw[i];
            ulong curEnd = (ulong)current.Offset + current.Size;
            ulong nextEnd = (ulong)next.Offset + next.Size;
            if (next.Offset < curEnd)
            {
                current = new VkPushConstantRange
                {
                    StageFlags = current.StageFlags | next.StageFlags,
                    Offset = current.Offset,
                    Size = (uint)(Math.Max(curEnd, nextEnd) - current.Offset)
                };
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged.ToArray();
    }

    private readonly record struct DynamicUboCandidate(
        int BindingIndex,
        int DescriptorCount,
        int PriorityTier,
        int SourceSlot,
        int StageTieBreak,
        int Binding);

    private static bool[]? SelectDynamicUniformBufferBindings(MergedDescriptorBinding[] bindings, uint maxDynamicUbos)
    {
        if (maxDynamicUbos == 0u || bindings.Length == 0)
        {
            return null;
        }

        int uboBindingCount = 0;
        ulong totalUboDescriptors = 0UL;
        for (int i = 0; i < bindings.Length; i++)
        {
            if (bindings[i].DescriptorType != VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
            {
                continue;
            }
            uboBindingCount++;
            totalUboDescriptors += (uint)Math.Max(1, bindings[i].DescriptorCount);
        }
        if (uboBindingCount == 0)
        {
            return null;
        }

        var selected = new bool[bindings.Length];
        if (totalUboDescriptors <= maxDynamicUbos)
        {
            for (int i = 0; i < bindings.Length; i++)
            {
                if (bindings[i].DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                {
                    selected[i] = true;
                }
            }
            return selected;
        }

        var candidates = new DynamicUboCandidate[uboBindingCount];
        int cursor = 0;
        for (int i = 0; i < bindings.Length; i++)
        {
            var b = bindings[i];
            if (b.DescriptorType != VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
            {
                continue;
            }
            int descCount = Math.Max(1, b.DescriptorCount);
            candidates[cursor++] = new DynamicUboCandidate(
                BindingIndex: i,
                DescriptorCount: descCount,
                PriorityTier: ClassifyConstantBufferPriority(b.BufferName),
                SourceSlot: b.SourceSlot,
                StageTieBreak: GetPrimaryStageTieBreak(b.StageFlags),
                Binding: b.Binding);
        }

        Array.Sort(candidates, static (a, b) =>
        {
            int cmp = a.PriorityTier.CompareTo(b.PriorityTier);
            if (cmp != 0) return cmp;
            cmp = a.SourceSlot.CompareTo(b.SourceSlot);
            if (cmp != 0) return cmp;
            cmp = a.StageTieBreak.CompareTo(b.StageTieBreak);
            if (cmp != 0) return cmp;
            return a.Binding.CompareTo(b.Binding);
        });

        uint used = 0u;
        bool anySelected = false;
        for (int i = 0; i < candidates.Length; i++)
        {
            uint count = (uint)candidates[i].DescriptorCount;
            if (used + count > maxDynamicUbos)
            {
                continue;
            }
            selected[candidates[i].BindingIndex] = true;
            used += count;
            anySelected = true;
            if (used == maxDynamicUbos)
            {
                break;
            }
        }
        return anySelected ? selected : null;
    }

    private static int GetPrimaryStageTieBreak(uint stageFlags)
    {
        if ((stageFlags & VK_SHADER_STAGE_VERTEX_BIT) != 0u) return 0;
        if ((stageFlags & VK_SHADER_STAGE_FRAGMENT_BIT) != 0u) return 1;
        return 2;
    }

    private static int ClassifyConstantBufferPriority(string? bufferName)
    {
        if (IsGenericConstantBufferName(bufferName))
        {
            return 2;
        }
        string name = bufferName!;

        // Frame-global and rare constant buffers keep static bindings when dynamic slots are scarce.
        if (name.Equals("UnityPerDrawRare", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerCamera", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerCameraRare", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerFrame", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerFrameData", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityGlobal", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerView", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityStereo", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityShadows", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityFog", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityLighting", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityLightProbes", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityReflectionProbes", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerScene", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerEnvironment", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityGlobalIllumination", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerCluster", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityDither", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerQuality", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerTarget", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("ShaderVariables", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (name.Equals("UnityPerDraw", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityPerDraw", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityDrawCall", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityDrawCall", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerObject", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityPerObject", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityInstancing", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityInstancing", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PerDraw", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PerObject", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerBatch", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("FallbackObjectCb", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("FallbackInstanceData", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ShadowCasterCb", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (name.Equals("$Globals", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerMaterial", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityPerMaterial", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerLight", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UnityPerLight", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerPass", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UnityPerInstance", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PerMaterial", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PerLight", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CBuffer", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static bool IsGenericConstantBufferName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }
        if (name.Length < 3 || (name[0] != 'c' && name[0] != 'C') || (name[1] != 'b' && name[1] != 'B'))
        {
            return false;
        }
        int i = 2;
        if (!char.IsAsciiDigit(name[i]))
        {
            return false;
        }
        while (i < name.Length && char.IsAsciiDigit(name[i]))
        {
            i++;
        }
        if (i == name.Length)
        {
            return true;
        }
        if (name[i] != '_' || i + 1 >= name.Length)
        {
            return false;
        }
        i++;
        while (i < name.Length)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                return false;
            }
            i++;
        }
        return true;
    }

    internal static List<MergedDescriptorSet> MergeDescriptorBindings(IReadOnlyList<CompiledSpirVStage> stages)
    {
        var map = new Dictionary<(int Set, int Binding), MergedDescriptorBindingBuilder>();

        foreach (var stage in stages)
        {
            foreach (var b in stage.Reflection.DescriptorBindings)
            {
                int sourceSlot = stage.FromDxbc ? b.Binding & 255 : b.Binding;
                int associatedSampler = -1;
                if (stage.LegacyStage != null)
                {
                    foreach (var texBind in stage.LegacyStage.Textures)
                    {
                        if (texBind.DescriptorSet == b.Set && texBind.Slot == VulkanPreviewDevice.PackDescriptorSlot(b.Set, b.Binding))
                        {
                            associatedSampler = texBind.SamplerSlot < 0 ? -1 : texBind.SamplerSlot & 0xffff;
                            break;
                        }
                    }
                }

                string? bufferName = null;
                if (b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                {
                    if (stage.LegacyStage?.Buffers != null)
                    {
                        var legacyBuffers = stage.LegacyStage.Buffers;
                        int packedSlot = VulkanPreviewDevice.PackDescriptorSlot(b.Set, sourceSlot);
                        for (int bi = 0; bi < legacyBuffers.Length; bi++)
                        {
                            var legacyBuf = legacyBuffers[bi];
                            if (legacyBuf.Slot == packedSlot)
                            {
                                bufferName = legacyBuf.Name;
                                break;
                            }
                        }
                        if (bufferName == null && b.Set > 0)
                        {
                            for (int bi = 0; bi < legacyBuffers.Length; bi++)
                            {
                                var legacyBuf = legacyBuffers[bi];
                                if (legacyBuf.Slot == sourceSlot)
                                {
                                    bufferName = legacyBuf.Name;
                                    break;
                                }
                            }
                        }
                    }
                    if (string.IsNullOrWhiteSpace(bufferName) && !string.IsNullOrWhiteSpace(b.Name))
                    {
                        bufferName = b.Name;
                    }
                }

                var key = (b.Set, b.Binding);
                if (!map.TryGetValue(key, out var builder))
                {
                    builder = new MergedDescriptorBindingBuilder(b.Set, b.Binding, b.DescriptorType, b.DescriptorCount, b.TextureDimension, associatedSampler);
                    builder.SourceSlot = sourceSlot;
                    builder.IsRuntimeArray = b.IsRuntimeArray;
                    builder.FromDxbc = stage.FromDxbc;
                    builder.IsDxbcUav = stage.FromDxbc && ((b.Binding >> 8) & 3) == 3;
                    builder.BufferName = bufferName;
                    map.Add(key, builder);
                }
                else
                {
                    if (builder.DescriptorCount != b.DescriptorCount || builder.DescriptorType != b.DescriptorType ||
                        builder.TextureDimension != b.TextureDimension || builder.IsRuntimeArray != b.IsRuntimeArray ||
                        builder.FromDxbc != stage.FromDxbc ||
                        builder.Stages.Contains(stage.ProgramKind))
                        throw new InvalidDataException($"Incompatible SPIR-V descriptors at set {b.Set}, binding {b.Binding}.");
                    if (builder.AssociatedSamplerSlot < 0 && associatedSampler >= 0)
                    {
                        builder.AssociatedSamplerSlot = associatedSampler;
                    }
                    if (IsGenericConstantBufferName(builder.BufferName) && !IsGenericConstantBufferName(bufferName))
                    {
                        builder.BufferName = bufferName;
                    }
                }

                // Translated non-DXBC shaders (e.g. GLSL) and runtime arrays enforce strict explicit bindings;
                // DXBC shaders preserve D3D11 optional-slot semantics with strict per-stage bank isolation.
                builder.Strict |= (stage.Translated && !stage.FromDxbc) || b.IsRuntimeArray;
                builder.StageFlags |= stage.VkStageBit;
                if (!builder.Stages.Contains(stage.ProgramKind))
                {
                    builder.Stages.Add(stage.ProgramKind);
                }
            }
        }

        var result = new MergedDescriptorSetCollection
        {
            PushConstantRanges = MergePushConstantRanges(stages)
        };
        foreach (var g in map.Values.GroupBy(b => b.Set).OrderBy(g => g.Key))
        {
            result.Add(new MergedDescriptorSet(
                g.Key,
                g.OrderBy(x => x.Binding)
                 .Select(x => new MergedDescriptorBinding(
                     x.Set, x.Binding, x.DescriptorType, x.DescriptorCount, x.StageFlags,
                     x.TextureDimension, x.Stages.ToArray(), x.AssociatedSamplerSlot, x.IsRuntimeArray, x.Strict, x.SourceSlot, x.FromDxbc, x.IsDxbcUav, x.BufferName))
                 .ToArray()));
        }
        return result;
    }

    private sealed class MergedDescriptorBindingBuilder(
        int set,
        int binding,
        uint descriptorType,
        int descriptorCount,
        ShaderPreviewTextureDimension textureDimension,
        int associatedSamplerSlot)
    {
        public int Set { get; } = set;
        public int Binding { get; } = binding;
        public uint DescriptorType { get; } = descriptorType;
        public int SourceSlot { get; set; }
        public bool Strict { get; set; }
        public bool IsRuntimeArray { get; set; }
        public bool FromDxbc { get; set; }
        public bool IsDxbcUav { get; set; }
        public string? BufferName { get; set; }
        public int DescriptorCount { get; set; } = descriptorCount;
        public uint StageFlags { get; set; }
        public ShaderPreviewTextureDimension TextureDimension { get; } = textureDimension;
        public List<ShaderPreviewProgramKind> Stages { get; } = new();
        public int AssociatedSamplerSlot { get; set; } = associatedSamplerSlot;
    }
}
