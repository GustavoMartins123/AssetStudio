using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanDescriptorCounts(
    uint UniformBuffers,
    uint SampledImages,
    uint Samplers,
    uint CombinedImageSamplers,
    uint StorageBuffers,
    uint StorageImages,
    uint DynamicUniformBuffers = 0u);

/// <summary>Owns persistent, update-after-bind and per-command-slot descriptor pools.</summary>
internal sealed unsafe class VulkanDescriptorPools : IDisposable
{
    private const int VK_ERROR_FRAGMENTED_POOL = -12;

    private readonly List<ulong> _descriptorPools = new();
    private readonly List<ulong>[] _transientDescriptorPoolsBySlot;
    private readonly List<ulong> _updateAfterBindPools = new();
    private readonly int[] _activeTransientPoolIndexBySlot = new int[VulkanContext.CommandRingSlots];
    private readonly int[] _usedTransientPoolCountBySlot = new int[VulkanContext.CommandRingSlots];

    private readonly nint _device;
    private readonly DeviceDispatch _dev;

    internal VulkanDescriptorPools(nint device, DeviceDispatch dev)
    {
        _device = device;
        _dev = dev;
        _transientDescriptorPoolsBySlot = new List<ulong>[VulkanContext.CommandRingSlots];
        for (int i = 0; i < VulkanContext.CommandRingSlots; i++)
        {
            _transientDescriptorPoolsBySlot[i] = new List<ulong>();
        }
        try
        {
            CreateDescriptorPoolInternal(default);
            for (int i = 0; i < VulkanContext.CommandRingSlots; i++) CreateTransientDescriptorPoolInternal(i, default);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal (ulong Pool, ulong Set) AllocateDescriptorSet(ulong setLayout, VulkanDescriptorCounts required = default, bool updateAfterBind = false)
    {
        var poolList = updateAfterBind ? _updateAfterBindPools : _descriptorPools;
        if (poolList.Count == 0)
        {
            if (updateAfterBind) CreateUpdateAfterBindPoolInternal(required);
            else CreateDescriptorPoolInternal(required);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ulong pool = poolList[^1];
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layoutLocal
            };

            ulong set = 0;
            int res = _dev.AllocateDescriptorSets(_device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                return (pool, set);
            }
            if ((res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL) && attempt == 0)
            {
                if (updateAfterBind) CreateUpdateAfterBindPoolInternal(required);
                else CreateDescriptorPoolInternal(required);
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets");
        }

        throw new InvalidOperationException("Failed to allocate Vulkan descriptor set.");
    }

    internal ulong AllocateTransientDescriptorSet(int slot, ulong setLayout, VulkanDescriptorCounts required = default)
    {
        var pools = _transientDescriptorPoolsBySlot[slot];
        while (true)
        {
            int activeIdx = _activeTransientPoolIndexBySlot[slot];
            if (activeIdx >= pools.Count)
            {
                CreateTransientDescriptorPoolInternal(slot, required);
            }

            ulong pool = pools[activeIdx];
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layoutLocal
            };

            ulong set = 0;
            int res = _dev.AllocateDescriptorSets(_device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                if (_usedTransientPoolCountBySlot[slot] <= activeIdx)
                {
                    _usedTransientPoolCountBySlot[slot] = activeIdx + 1;
                }
                return set;
            }
            if (res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL)
            {
                _activeTransientPoolIndexBySlot[slot]++;
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets(Transient)");
        }
    }

    internal void ResetTransientDescriptorPoolsForSlot(int slot)
    {
        var pools = _transientDescriptorPoolsBySlot[slot];
        int used = _usedTransientPoolCountBySlot[slot];
        for (int i = 0; i < used; i++)
        {
            CheckResult(_dev.ResetDescriptorPool(_device, pools[i], 0), "vkResetDescriptorPool(Transient)");
        }
        _activeTransientPoolIndexBySlot[slot] = 0;
        _usedTransientPoolCountBySlot[slot] = 0;
    }

    internal void FreeDescriptorSet(ulong pool, ulong set)
    {
        if (pool == 0 || set == 0)
        {
            return;
        }
        ulong local = set;
        _ = _dev.FreeDescriptorSets(_device, pool, 1, &local);
    }

    private ulong CreateDescriptorPoolWithFlags(uint flags, uint maxSets, VulkanDescriptorCounts required)
    {
        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[7];
        sizes[0] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, DescriptorCount = Math.Max(2048u, required.UniformBuffers) };
        sizes[1] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, DescriptorCount = Math.Max(2048u, required.DynamicUniformBuffers) };
        sizes[2] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, DescriptorCount = Math.Max(2048u, required.SampledImages) };
        sizes[3] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLER, DescriptorCount = Math.Max(2048u, required.Samplers) };
        sizes[4] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, DescriptorCount = Math.Max(2048u, required.CombinedImageSamplers) };
        sizes[5] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, DescriptorCount = Math.Max(1024u, required.StorageBuffers) };
        sizes[6] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, DescriptorCount = Math.Max(1024u, required.StorageImages) };

        var poolInfo = new VkDescriptorPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
            Flags = flags,
            MaxSets = maxSets,
            PoolSizeCount = 7,
            PPoolSizes = sizes
        };

        ulong pool = 0;
        CheckResult(_dev.CreateDescriptorPool(_device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        return pool;
    }

    private void CreateDescriptorPoolInternal(VulkanDescriptorCounts required) =>
        _descriptorPools.Add(CreateDescriptorPoolWithFlags(VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT, 512u, required));

    private void CreateTransientDescriptorPoolInternal(int slot, VulkanDescriptorCounts required) =>
        _transientDescriptorPoolsBySlot[slot].Add(CreateDescriptorPoolWithFlags(0u, 1024u, required));

    private void CreateUpdateAfterBindPoolInternal(VulkanDescriptorCounts required) =>
        _updateAfterBindPools.Add(CreateDescriptorPoolWithFlags(
            VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT | VK_DESCRIPTOR_POOL_CREATE_UPDATE_AFTER_BIND_BIT,
            256u,
            required));
    public void Dispose()
    {
        DestroyPools(_descriptorPools);
        foreach (var slot in _transientDescriptorPoolsBySlot) DestroyPools(slot);
        DestroyPools(_updateAfterBindPools);
    }

    private void DestroyPools(List<ulong> pools)
    {
        foreach (ulong pool in pools)
            if (pool != 0) _dev.DestroyDescriptorPool(_device, pool, null);
        pools.Clear();
    }
}
