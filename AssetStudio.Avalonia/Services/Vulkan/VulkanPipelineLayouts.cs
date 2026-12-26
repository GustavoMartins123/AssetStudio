using System;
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
    bool[] SetHasRuntimeArray);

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
    bool IsDxbcUav = false);

internal sealed record MergedDescriptorSet(int SetIndex, MergedDescriptorBinding[] Bindings);

/// <summary>Builds and deduplicates device-owned descriptor set and pipeline layouts.</summary>
internal sealed unsafe class VulkanPipelineLayouts(VulkanContext context, VulkanContextCapabilities caps, VkPhysicalDeviceLimits limits)
{
    private readonly object _layoutCacheLock = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedSetLayouts = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedPipelineLayouts = new();
    private ulong _emptySetLayout;
    private long _descriptorSetLayoutsCreated;
    private long _pipelineLayoutsCreated;

    internal long DescriptorSetLayoutsCreated => Interlocked.Read(ref _descriptorSetLayoutsCreated);
    internal long PipelineLayoutsCreated => Interlocked.Read(ref _pipelineLayoutsCreated);

    internal PipelineLayoutBuildResult CreateDescriptorAndPipelineLayouts(
        IReadOnlyList<MergedDescriptorSet> sets)
    {
        if (sets.Count == 0)
        {
            ulong emptyPipelineLayout = GetOrCreatePipelineLayout([]);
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

                // Promote Set 0 uniform buffer bindings to VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC when
                // within the real physical device maxDescriptorSetUniformBuffersDynamic limit (fallback cleanly to static UBO if exceeded).
                bool promoteDynamicUbos = setIdx == 0 && !hasRuntime && limits.MaxDescriptorSetUniformBuffersDynamic > 0;
                if (promoteDynamicUbos)
                {
                    uint candidateDynamicUbos = 0u;
                    for (int i = 0; i < mergedSet.Bindings.Length; i++)
                    {
                        var b = mergedSet.Bindings[i];
                        if (b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                        {
                            candidateDynamicUbos += (uint)Math.Max(1, b.DescriptorCount);
                        }
                    }
                    if (candidateDynamicUbos == 0u || candidateDynamicUbos > limits.MaxDescriptorSetUniformBuffersDynamic)
                    {
                        promoteDynamicUbos = false;
                    }
                }

                MergedDescriptorBinding[]? promotedBindings = promoteDynamicUbos
                    ? new MergedDescriptorBinding[mergedSet.Bindings.Length]
                    : null;

                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var b = mergedSet.Bindings[i];
                    uint effectiveType = (promoteDynamicUbos && b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                        ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                        : b.DescriptorType;
                    if (promotedBindings != null)
                    {
                        promotedBindings[i] = effectiveType != b.DescriptorType
                            ? b with { DescriptorType = effectiveType }
                            : b;
                    }

                    int descCount = Math.Max(1, b.DescriptorCount);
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
                            bf |= VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT;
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

                setLayouts[setIdx] = GetOrCreateDescriptorSetLayout(vkBindings, bindingFlags, useUpdateAfterBind);
            }
            else
            {
                setLayouts[setIdx] = GetOrCreateEmptyDescriptorSetLayout();
            }
        }

        ulong pl = GetOrCreatePipelineLayout(setLayouts);
        return new PipelineLayoutBuildResult(
            setLayouts, pl, setsByIndex, entriesPerSet, requiredCountsPerSet, setUsesUpdateAfterBind, setHasRuntimeArray);
    }

    internal void DisposeSharedResources()
    {
        lock (_layoutCacheLock)
        {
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
        bool useUpdateAfterBind)
    {
        ShaderContentDigest key = ComputeDescriptorSetLayoutKey(vkBindings, bindingFlags, useUpdateAfterBind);
        lock (_layoutCacheLock)
        {
            if (_sharedSetLayouts.TryGetValue(key, out ulong existing))
            {
                return existing;
            }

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
                    Flags = useUpdateAfterBind ? VK_DESCRIPTOR_SET_LAYOUT_CREATE_UPDATE_AFTER_BIND_POOL_BIT : 0u,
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

    private ulong GetOrCreatePipelineLayout(ReadOnlySpan<ulong> setLayouts)
    {
        ShaderContentDigest key = ComputePipelineLayoutKey(setLayouts);
        lock (_layoutCacheLock)
        {
            if (_sharedPipelineLayouts.TryGetValue(key, out ulong existing))
            {
                return existing;
            }

            ulong pl = 0;
            if (setLayouts.IsEmpty)
            {
                var emptyLayoutInfo = new VkPipelineLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO
                };
                CheckResult(context.Api.CreatePipelineLayout(context.Device, &emptyLayoutInfo, null, &pl), "vkCreatePipelineLayout(Empty)");
            }
            else
            {
                fixed (ulong* pSetLayouts = setLayouts)
                {
                    var plInfo = new VkPipelineLayoutCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                        SetLayoutCount = (uint)setLayouts.Length,
                        PSetLayouts = pSetLayouts
                    };
                    CheckResult(context.Api.CreatePipelineLayout(context.Device, &plInfo, null, &pl), "vkCreatePipelineLayout");
                }
            }

            _sharedPipelineLayouts[key] = pl;
            Interlocked.Increment(ref _pipelineLayoutsCreated);
            return pl;
        }
    }

    private static ShaderContentDigest ComputeDescriptorSetLayoutKey(
        VkDescriptorSetLayoutBinding[] vkBindings,
        uint[]? bindingFlags,
        bool useUpdateAfterBind)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendBool(useUpdateAfterBind);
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

    private static ShaderContentDigest ComputePipelineLayoutKey(ReadOnlySpan<ulong> setLayouts)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(setLayouts.Length);
        for (int i = 0; i < setLayouts.Length; i++)
        {
            builder.AppendUInt64(setLayouts[i]);
        }
        return builder.Finish();
    }

    internal static List<MergedDescriptorSet> MergeDescriptorBindings(IReadOnlyList<CompiledSpirVStage> stages)
    {
        var map = new Dictionary<(int Set, int Binding), MergedDescriptorBindingBuilder>();

        foreach (var stage in stages)
        {
            foreach (var b in stage.Reflection.DescriptorBindings)
            {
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

                var key = (b.Set, b.Binding);
                if (!map.TryGetValue(key, out var builder))
                {
                    builder = new MergedDescriptorBindingBuilder(b.Set, b.Binding, b.DescriptorType, b.DescriptorCount, b.TextureDimension, associatedSampler);
                    builder.SourceSlot = stage.FromDxbc ? b.Binding & 255 : b.Binding;
                    builder.IsRuntimeArray = b.IsRuntimeArray;
                    builder.FromDxbc = stage.FromDxbc;
                    builder.IsDxbcUav = stage.FromDxbc && ((b.Binding >> 8) & 3) == 3;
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

        return map.Values
            .GroupBy(b => b.Set)
            .OrderBy(g => g.Key)
            .Select(g => new MergedDescriptorSet(
                g.Key,
                g.OrderBy(x => x.Binding)
                 .Select(x => new MergedDescriptorBinding(
                     x.Set, x.Binding, x.DescriptorType, x.DescriptorCount, x.StageFlags,
                     x.TextureDimension, x.Stages.ToArray(), x.AssociatedSamplerSlot, x.IsRuntimeArray, x.Strict, x.SourceSlot, x.FromDxbc, x.IsDxbcUav))
                 .ToArray()))
            .ToList();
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
        public int DescriptorCount { get; set; } = descriptorCount;
        public uint StageFlags { get; set; }
        public ShaderPreviewTextureDimension TextureDimension { get; } = textureDimension;
        public List<ShaderPreviewProgramKind> Stages { get; } = new();
        public int AssociatedSamplerSlot { get; set; } = associatedSamplerSlot;
    }
}
