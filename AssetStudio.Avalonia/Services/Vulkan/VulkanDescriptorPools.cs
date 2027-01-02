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
    uint DynamicUniformBuffers = 0u,
    uint UniformTexelBuffers = 0u,
    uint StorageTexelBuffers = 0u);

/// <summary>Owns persistent, update-after-bind and per-command-slot descriptor pools.</summary>
internal sealed unsafe class VulkanDescriptorPools : IDisposable
{
    private sealed class PersistentPoolEntry(ulong handle)
    {
        public ulong Handle { get; } = handle;
        public int LiveSets;
        public bool Exhausted;
    }

    private readonly List<PersistentPoolEntry> _descriptorPools = new();
    private readonly List<ulong>[] _transientDescriptorPoolsBySlot;
    private readonly List<PersistentPoolEntry> _updateAfterBindPools = new();
    private readonly int[] _activeTransientPoolIndexBySlot;
    private readonly int[] _usedTransientPoolCountBySlot;

    private readonly nint _device;
    private readonly DeviceDispatch _dev;

    internal int PoolCount
    {
        get
        {
            int count = _descriptorPools.Count + _updateAfterBindPools.Count;
            for (int i = 0; i < _transientDescriptorPoolsBySlot.Length; i++)
            {
                count += _transientDescriptorPoolsBySlot[i].Count;
            }
            return count;
        }
    }

    internal VulkanDescriptorPools(nint device, DeviceDispatch dev)
        : this(device, dev, VulkanContext.CommandRingSlots)
    {
    }

    internal VulkanDescriptorPools(nint device, DeviceDispatch dev, int commandSlotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandSlotCount);
        _device = device;
        _dev = dev;
        _activeTransientPoolIndexBySlot = new int[commandSlotCount];
        _usedTransientPoolCountBySlot = new int[commandSlotCount];
        _transientDescriptorPoolsBySlot = new List<ulong>[commandSlotCount];
        for (int i = 0; i < commandSlotCount; i++)
        {
            _transientDescriptorPoolsBySlot[i] = new List<ulong>();
        }
        try
        {
            CreateDescriptorPoolInternal(default);
            for (int i = 0; i < commandSlotCount; i++) CreateTransientDescriptorPoolInternal(i, default);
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
        // A retired descriptor version can return space in any earlier pool.
        // Only revisit an exhausted pool after a set has actually been freed.
        for (int index = poolList.Count - 1; ; index--)
        {
            bool fresh = index < 0;
            if (fresh)
            {
                if (updateAfterBind) CreateUpdateAfterBindPoolInternal(required);
                else CreateDescriptorPoolInternal(required);
                index = poolList.Count - 1;
            }
            var entry = poolList[index];
            if (entry.Exhausted) continue;
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = entry.Handle,
                DescriptorSetCount = 1,
                PSetLayouts = &layoutLocal
            };

            ulong set = 0;
            int res = _dev.AllocateDescriptorSets(_device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                entry.LiveSets++;
                if (index != poolList.Count - 1)
                    (poolList[index], poolList[^1]) = (poolList[^1], poolList[index]);
                return (entry.Handle, set);
            }
            if (!fresh && (res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL))
            {
                entry.Exhausted = true;
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets");
        }
    }

    internal ulong AllocateTransientDescriptorSet(int slot, ulong setLayout, VulkanDescriptorCounts required = default)
    {
        var pools = _transientDescriptorPoolsBySlot[slot];
        while (true)
        {
            int activeIdx = _activeTransientPoolIndexBySlot[slot];
            bool fresh = activeIdx >= pools.Count;
            if (fresh)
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
            if (fresh)
            {
                // An empty pool sized for this exact layout has just failed.
                // Repeating its creation cannot provide a different capacity.
                pools.RemoveAt(activeIdx);
                _dev.DestroyDescriptorPool(_device, pool, null);
                CheckResult(res, "vkAllocateDescriptorSets(new transient pool)");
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
        DecrementLiveSets(_descriptorPools, pool);
        DecrementLiveSets(_updateAfterBindPools, pool);
    }

    internal int TrimIdlePools(Func<int, bool> isSlotInFlight)
    {
        int trimmed = 0;
        trimmed += TrimPersistentList(_descriptorPools, keepMinimum: 1);
        trimmed += TrimPersistentList(_updateAfterBindPools, keepMinimum: 0);
        for (int slot = 0; slot < _transientDescriptorPoolsBySlot.Length; slot++)
        {
            if (isSlotInFlight(slot) || _usedTransientPoolCountBySlot[slot] > 0)
            {
                continue;
            }
            var pools = _transientDescriptorPoolsBySlot[slot];
            for (int i = pools.Count - 1; i >= 1; i--)
            {
                ulong handle = pools[i];
                pools.RemoveAt(i);
                if (handle != 0)
                {
                    _dev.DestroyDescriptorPool(_device, handle, null);
                    trimmed++;
                }
            }
            _activeTransientPoolIndexBySlot[slot] = 0;
        }
        return trimmed;
    }

    private int TrimPersistentList(List<PersistentPoolEntry> pools, int keepMinimum)
    {
        int trimmed = 0;
        for (int i = pools.Count - 1; i >= 0 && pools.Count > keepMinimum; i--)
        {
            if (pools[i].LiveSets <= 0)
            {
                ulong handle = pools[i].Handle;
                pools.RemoveAt(i);
                if (handle != 0)
                {
                    _dev.DestroyDescriptorPool(_device, handle, null);
                    trimmed++;
                }
            }
        }
        return trimmed;
    }

    private static void DecrementLiveSets(List<PersistentPoolEntry> pools, ulong poolHandle)
    {
        for (int i = 0; i < pools.Count; i++)
        {
            if (pools[i].Handle == poolHandle)
            {
                if (pools[i].LiveSets > 0)
                {
                    pools[i].LiveSets--;
                    pools[i].Exhausted = false;
                }
                return;
            }
        }
    }

    private ulong CreateDescriptorPoolWithFlags(uint flags, uint maxSets, VulkanDescriptorCounts required)
    {
        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[9];
        sizes[0] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, DescriptorCount = Math.Max(2048u, required.UniformBuffers) };
        sizes[1] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, DescriptorCount = Math.Max(2048u, required.DynamicUniformBuffers) };
        sizes[2] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, DescriptorCount = Math.Max(2048u, required.SampledImages) };
        sizes[3] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLER, DescriptorCount = Math.Max(2048u, required.Samplers) };
        sizes[4] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, DescriptorCount = Math.Max(2048u, required.CombinedImageSamplers) };
        sizes[5] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, DescriptorCount = Math.Max(1024u, required.StorageBuffers) };
        sizes[6] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, DescriptorCount = Math.Max(1024u, required.StorageImages) };
        sizes[7] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, DescriptorCount = Math.Max(256u, required.UniformTexelBuffers) };
        sizes[8] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER, DescriptorCount = Math.Max(256u, required.StorageTexelBuffers) };

        var poolInfo = new VkDescriptorPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
            Flags = flags,
            MaxSets = maxSets,
            PoolSizeCount = 9,
            PPoolSizes = sizes
        };

        ulong pool = 0;
        CheckResult(_dev.CreateDescriptorPool(_device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        return pool;
    }

    private void CreateDescriptorPoolInternal(VulkanDescriptorCounts required) =>
        _descriptorPools.Add(new PersistentPoolEntry(
            CreateDescriptorPoolWithFlags(VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT, 512u, required)));

    private void CreateTransientDescriptorPoolInternal(int slot, VulkanDescriptorCounts required)
    {
        int existingCount = _transientDescriptorPoolsBySlot[slot].Count;
        uint shift = (uint)Math.Min(existingCount, 8);
        uint maxSets = 1024u << (int)shift;
        uint scale = 1u << (int)shift;
        var scaledRequired = new VulkanDescriptorCounts(
            UniformBuffers: Math.Max(required.UniformBuffers, 2048u * scale),
            SampledImages: Math.Max(required.SampledImages, 2048u * scale),
            Samplers: Math.Max(required.Samplers, 2048u * scale),
            CombinedImageSamplers: Math.Max(required.CombinedImageSamplers, 2048u * scale),
            StorageBuffers: Math.Max(required.StorageBuffers, 1024u * scale),
            StorageImages: Math.Max(required.StorageImages, 1024u * scale),
            DynamicUniformBuffers: Math.Max(required.DynamicUniformBuffers, 2048u * scale),
            UniformTexelBuffers: Math.Max(required.UniformTexelBuffers, 256u * scale),
            StorageTexelBuffers: Math.Max(required.StorageTexelBuffers, 256u * scale));
        _transientDescriptorPoolsBySlot[slot].Add(CreateDescriptorPoolWithFlags(0u, maxSets, scaledRequired));
    }

    private void CreateUpdateAfterBindPoolInternal(VulkanDescriptorCounts required) =>
        _updateAfterBindPools.Add(new PersistentPoolEntry(
            CreateDescriptorPoolWithFlags(
                VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT | VK_DESCRIPTOR_POOL_CREATE_UPDATE_AFTER_BIND_BIT,
                256u,
                required)));

    public void Dispose()
    {
        DestroyPersistentPools(_descriptorPools);
        foreach (var slot in _transientDescriptorPoolsBySlot) DestroyPools(slot);
        DestroyPersistentPools(_updateAfterBindPools);
    }

    private void DestroyPersistentPools(List<PersistentPoolEntry> pools)
    {
        foreach (var entry in pools)
            if (entry.Handle != 0) _dev.DestroyDescriptorPool(_device, entry.Handle, null);
        pools.Clear();
    }

    private void DestroyPools(List<ulong> pools)
    {
        foreach (ulong pool in pools)
            if (pool != 0) _dev.DestroyDescriptorPool(_device, pool, null);
        pools.Clear();
    }
}
