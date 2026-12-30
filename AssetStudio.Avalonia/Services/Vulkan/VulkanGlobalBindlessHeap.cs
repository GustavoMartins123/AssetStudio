using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe class VulkanGlobalBindlessHeap : IDisposable
{
    internal const uint SampledTexturesBinding = 0u;
    internal const uint SamplersBinding = 1u;
    internal const uint StorageBuffersBinding = 2u;

    private const int InitialTextureCapacity = 4096;
    private const int InitialSamplerCapacity = 256;
    private const int InitialStorageBufferCapacity = 1024;

    private readonly record struct RetiredSlot(uint Slot, ulong RetiredAtSeq);

    private readonly record struct SlotDescriptorEntry(
        bool Active,
        ulong Handle,
        ulong Secondary,
        ulong Extra,
        uint Layout);

    private sealed class SlotTable(int initialCapacity, int maxCapacity)
    {
        internal int Capacity { get; set; } = initialCapacity;
        internal int MaxCapacity { get; } = maxCapacity;
        internal uint NextFreshSlot;
        internal readonly Queue<RetiredSlot> Retired = new();
        internal readonly Dictionary<ulong, uint> SlotByHandle = new();
        internal readonly List<SlotDescriptorEntry> Entries = new();
        internal readonly List<ulong> LastUsedSeqBySlot = new();

        internal bool TryAcquire(ulong handle, Func<ulong, bool> isSeqInFlight, out uint slot, out bool reused, out bool needsGrow)
        {
            needsGrow = false;
            if (SlotByHandle.TryGetValue(handle, out slot))
            {
                reused = true;
                return true;
            }
            while (Retired.Count > 0 && !isSeqInFlight(Retired.Peek().RetiredAtSeq))
            {
                slot = Retired.Dequeue().Slot;
                SlotByHandle[handle] = slot;
                reused = false;
                return true;
            }
            if (NextFreshSlot < (uint)Capacity)
            {
                slot = NextFreshSlot++;
                EnsureSlotStorage((int)slot);
                SlotByHandle[handle] = slot;
                reused = false;
                return true;
            }
            if (Capacity < MaxCapacity)
            {
                slot = uint.MaxValue;
                reused = false;
                needsGrow = true;
                return false;
            }
            slot = uint.MaxValue;
            reused = false;
            return false;
        }

        internal void CommitEntry(uint slot, ulong handle, ulong secondary = 0UL, ulong extra = 0UL, uint layout = 0u)
        {
            EnsureSlotStorage((int)slot);
            Entries[(int)slot] = new SlotDescriptorEntry(Active: true, handle, secondary, extra, layout);
        }

        internal void Release(ulong handle, ulong retiredAtSeq)
        {
            if (handle == 0 || !SlotByHandle.Remove(handle, out uint slot))
            {
                return;
            }
            EnsureSlotStorage((int)slot);
            Entries[(int)slot] = default;
            LastUsedSeqBySlot[(int)slot] = retiredAtSeq;
            Retired.Enqueue(new RetiredSlot(slot, retiredAtSeq));
        }

        private void EnsureSlotStorage(int slotIndex)
        {
            while (Entries.Count <= slotIndex)
            {
                Entries.Add(default);
                LastUsedSeqBySlot.Add(0UL);
            }
        }

        internal int ActiveCount => SlotByHandle.Count;
        internal int RetiredCount => Retired.Count;
    }

    private readonly VulkanContext _context;
    private readonly SlotTable _textures;
    private readonly SlotTable _samplers;
    private readonly SlotTable? _storageBuffers;
    private readonly List<(ulong Pool, ulong SetLayout)> _retiredHeaps = new();
    private ulong _setLayout;
    private ulong _pool;
    private ulong _descriptorSet;
    private bool _disposed;

    internal ulong SetLayout => _setLayout;
    internal ulong DescriptorSet => _descriptorSet;
    internal bool SupportsStorageBuffers => _storageBuffers != null;
    internal int TextureCapacity => _textures.Capacity;
    internal int SamplerCapacity => _samplers.Capacity;
    internal int StorageBufferCapacity => _storageBuffers?.Capacity ?? 0;
    internal int ActiveTextureCount => _textures.ActiveCount;
    internal int ActiveSamplerCount => _samplers.ActiveCount;
    internal int ActiveStorageBufferCount => _storageBuffers?.ActiveCount ?? 0;
    internal int RetiredTextureSlotCount => _textures.RetiredCount;

    internal VulkanGlobalBindlessHeap(
        VulkanContext context,
        VulkanContextCapabilities caps,
        VkPhysicalDeviceLimits limits)
    {
        _context = context;
        if (!caps.BindlessTextures || !caps.SupportsPartiallyBoundDescriptors || !caps.SupportsUpdateAfterBindSampledImages || caps.MaxBindlessTextures <= 0)
        {
            throw new NotSupportedException("Global bindless heap requires update-after-bind and partially-bound descriptor indexing.");
        }

        int maxTexCap = caps.MaxBindlessTextures;
        int maxSamplerCap = (int)Math.Min((long)maxTexCap, Math.Max(1L, (long)limits.MaxDescriptorSetSamplers));
        int maxStorageCap = caps.SupportsStorageBufferUpdateAfterBind
            ? (int)Math.Min((long)maxTexCap, Math.Max(1L, (long)limits.MaxDescriptorSetStorageBuffers))
            : 0;

        int initTexCap = Math.Min(maxTexCap, InitialTextureCapacity);
        int initSamplerCap = Math.Min(maxSamplerCap, InitialSamplerCapacity);
        int initStorageCap = maxStorageCap > 0 ? Math.Min(maxStorageCap, InitialStorageBufferCapacity) : 0;

        _textures = new SlotTable(initTexCap, maxTexCap);
        _samplers = new SlotTable(initSamplerCap, maxSamplerCap);
        _storageBuffers = maxStorageCap > 0 ? new SlotTable(initStorageCap, maxStorageCap) : null;

        try
        {
            AllocateHeapResources(initTexCap, initSamplerCap, initStorageCap, out _setLayout, out _pool, out _descriptorSet);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void AllocateHeapResources(
        int texCap,
        int samplerCap,
        int storageCap,
        out ulong outSetLayout,
        out ulong outPool,
        out ulong outDescriptorSet)
    {
        bool includeStorage = _storageBuffers != null && storageCap > 0;
        int bindingCount = includeStorage ? 3 : 2;
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[3];
        uint* flags = stackalloc uint[3];
        uint bindFlags = VK_DESCRIPTOR_BINDING_PARTIALLY_BOUND_BIT
            | VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT
            | VK_DESCRIPTOR_BINDING_UPDATE_UNUSED_WHILE_PENDING_BIT;

        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = SampledTexturesBinding,
            DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
            DescriptorCount = (uint)texCap,
            StageFlags = VK_SHADER_STAGE_ALL
        };
        flags[0] = bindFlags;

        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            Binding = SamplersBinding,
            DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLER,
            DescriptorCount = (uint)samplerCap,
            StageFlags = VK_SHADER_STAGE_ALL
        };
        flags[1] = bindFlags;

        if (includeStorage)
        {
            bindings[2] = new VkDescriptorSetLayoutBinding
            {
                Binding = StorageBuffersBinding,
                DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                DescriptorCount = (uint)storageCap,
                StageFlags = VK_SHADER_STAGE_ALL
            };
            flags[2] = bindFlags;
        }

        var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_BINDING_FLAGS_CREATE_INFO,
            BindingCount = (uint)bindingCount,
            PBindingFlags = flags
        };
        var dslInfo = new VkDescriptorSetLayoutCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
            PNext = &flagsInfo,
            Flags = VK_DESCRIPTOR_SET_LAYOUT_CREATE_UPDATE_AFTER_BIND_POOL_BIT,
            BindingCount = (uint)bindingCount,
            PBindings = bindings
        };
        ulong dsl = 0;
        ulong pool = 0;
        try
        {
            CheckResult(_context.Api.CreateDescriptorSetLayout(_context.Device, &dslInfo, null, &dsl), "vkCreateDescriptorSetLayout(GlobalBindless)");

            VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[3];
            poolSizes[0] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, DescriptorCount = (uint)texCap };
            poolSizes[1] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLER, DescriptorCount = (uint)samplerCap };
            if (includeStorage)
            {
                poolSizes[2] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, DescriptorCount = (uint)storageCap };
            }
            var poolInfo = new VkDescriptorPoolCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                Flags = VK_DESCRIPTOR_POOL_CREATE_UPDATE_AFTER_BIND_BIT,
                MaxSets = 1u,
                PoolSizeCount = (uint)bindingCount,
                PPoolSizes = poolSizes
            };
            CheckResult(_context.Api.CreateDescriptorPool(_context.Device, &poolInfo, null, &pool), "vkCreateDescriptorPool(GlobalBindless)");

            ulong layoutLocal = dsl;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1u,
                PSetLayouts = &layoutLocal
            };
            ulong set = 0;
            CheckResult(_context.Api.AllocateDescriptorSets(_context.Device, &allocInfo, &set), "vkAllocateDescriptorSets(GlobalBindless)");

            outSetLayout = dsl;
            outPool = pool;
            outDescriptorSet = set;
        }
        catch
        {
            if (pool != 0) _context.Api.DestroyDescriptorPool(_context.Device, pool, null);
            if (dsl != 0) _context.Api.DestroyDescriptorSetLayout(_context.Device, dsl, null);
            throw;
        }
    }

    private bool TryGrowTable(SlotTable target)
    {
        if (target.Capacity >= target.MaxCapacity)
        {
            return false;
        }
        int nextTexCap = ReferenceEquals(target, _textures)
            ? (int)Math.Min((long)_textures.MaxCapacity, Math.Max((long)_textures.Capacity * 2L, (long)_textures.Capacity + 1L))
            : _textures.Capacity;
        int nextSamplerCap = ReferenceEquals(target, _samplers)
            ? (int)Math.Min((long)_samplers.MaxCapacity, Math.Max((long)_samplers.Capacity * 2L, (long)_samplers.Capacity + 1L))
            : _samplers.Capacity;
        int nextStorageCap = _storageBuffers == null
            ? 0
            : (ReferenceEquals(target, _storageBuffers)
                ? (int)Math.Min((long)_storageBuffers.MaxCapacity, Math.Max((long)_storageBuffers.Capacity * 2L, (long)_storageBuffers.Capacity + 1L))
                : _storageBuffers.Capacity);

        AllocateHeapResources(nextTexCap, nextSamplerCap, nextStorageCap, out ulong newLayout, out ulong newPool, out ulong newSet);
        try
        {
            ReplayDescriptorsToSet(newSet);
        }
        catch
        {
            _context.Api.DestroyDescriptorPool(_context.Device, newPool, null);
            _context.Api.DestroyDescriptorSetLayout(_context.Device, newLayout, null);
            throw;
        }

        if (_pool != 0 || _setLayout != 0)
        {
            _retiredHeaps.Add((_pool, _setLayout));
        }
        _textures.Capacity = nextTexCap;
        _samplers.Capacity = nextSamplerCap;
        if (_storageBuffers != null)
        {
            _storageBuffers.Capacity = nextStorageCap;
        }
        _setLayout = newLayout;
        _pool = newPool;
        _descriptorSet = newSet;
        return true;
    }

    private void ReplayDescriptorsToSet(ulong dstSet)
    {
        int imgCount = _textures.ActiveCount + _samplers.ActiveCount;
        int bufCount = _storageBuffers?.ActiveCount ?? 0;
        int writeCount = imgCount + bufCount;
        if (writeCount == 0)
        {
            return;
        }

        var imgInfos = imgCount > 0 ? new VkDescriptorImageInfo[imgCount] : [];
        var bufInfos = bufCount > 0 ? new VkDescriptorBufferInfo[bufCount] : [];
        var writes = new VkWriteDescriptorSet[writeCount];
        int imgIdx = 0;
        int bufIdx = 0;
        int wIdx = 0;

        fixed (VkDescriptorImageInfo* pImg = imgInfos)
        fixed (VkDescriptorBufferInfo* pBuf = bufInfos)
        {
            for (int slot = 0; slot < _textures.Entries.Count; slot++)
            {
                var entry = _textures.Entries[slot];
                if (!entry.Active) continue;
                int curImg = imgIdx++;
                imgInfos[curImg] = new VkDescriptorImageInfo { ImageView = entry.Handle, ImageLayout = entry.Layout };
                writes[wIdx++] = new VkWriteDescriptorSet
                {
                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                    DstSet = dstSet,
                    DstBinding = SampledTexturesBinding,
                    DstArrayElement = (uint)slot,
                    DescriptorCount = 1u,
                    DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                    PImageInfo = pImg + curImg
                };
            }

            for (int slot = 0; slot < _samplers.Entries.Count; slot++)
            {
                var entry = _samplers.Entries[slot];
                if (!entry.Active) continue;
                int curImg = imgIdx++;
                imgInfos[curImg] = new VkDescriptorImageInfo { Sampler = entry.Handle };
                writes[wIdx++] = new VkWriteDescriptorSet
                {
                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                    DstSet = dstSet,
                    DstBinding = SamplersBinding,
                    DstArrayElement = (uint)slot,
                    DescriptorCount = 1u,
                    DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLER,
                    PImageInfo = pImg + curImg
                };
            }

            if (_storageBuffers != null)
            {
                for (int slot = 0; slot < _storageBuffers.Entries.Count; slot++)
                {
                    var entry = _storageBuffers.Entries[slot];
                    if (!entry.Active) continue;
                    int curBuf = bufIdx++;
                    bufInfos[curBuf] = new VkDescriptorBufferInfo { Buffer = entry.Handle, Offset = entry.Secondary, Range = entry.Extra };
                    writes[wIdx++] = new VkWriteDescriptorSet
                    {
                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                        DstSet = dstSet,
                        DstBinding = StorageBuffersBinding,
                        DstArrayElement = (uint)slot,
                        DescriptorCount = 1u,
                        DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                        PBufferInfo = pBuf + curBuf
                    };
                }
            }

            if (wIdx > 0)
            {
                fixed (VkWriteDescriptorSet* pWrites = writes)
                {
                    _context.Api.UpdateDescriptorSets(_context.Device, (uint)wIdx, pWrites, 0u, null);
                }
            }
        }
    }

    internal bool TryRegisterTexture(VkTextureResource texture, Func<ulong, bool> isSeqInFlight, out uint slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ulong view = texture.SampledView;
        if (view == 0)
        {
            slot = uint.MaxValue;
            return false;
        }
        if (!_textures.TryAcquire(view, isSeqInFlight, out slot, out bool reused, out bool needsGrow))
        {
            if (!needsGrow || !TryGrowTable(_textures) || !_textures.TryAcquire(view, isSeqInFlight, out slot, out reused, out _))
            {
                return false;
            }
        }
        if (!reused)
        {
            uint layout = texture.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            _textures.CommitEntry(slot, view, layout: layout);
            var imgInfo = new VkDescriptorImageInfo { ImageView = view, ImageLayout = layout };
            var write = new VkWriteDescriptorSet
            {
                SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                DstSet = _descriptorSet,
                DstBinding = SampledTexturesBinding,
                DstArrayElement = slot,
                DescriptorCount = 1u,
                DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                PImageInfo = &imgInfo
            };
            _context.Api.UpdateDescriptorSets(_context.Device, 1u, &write, 0u, null);
        }
        return true;
    }

    internal bool TryRegisterSampler(ulong sampler, Func<ulong, bool> isSeqInFlight, out uint slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sampler == 0)
        {
            slot = uint.MaxValue;
            return false;
        }
        if (!_samplers.TryAcquire(sampler, isSeqInFlight, out slot, out bool reused, out bool needsGrow))
        {
            if (!needsGrow || !TryGrowTable(_samplers) || !_samplers.TryAcquire(sampler, isSeqInFlight, out slot, out reused, out _))
            {
                return false;
            }
        }
        if (!reused)
        {
            _samplers.CommitEntry(slot, sampler);
            var imgInfo = new VkDescriptorImageInfo { Sampler = sampler };
            var write = new VkWriteDescriptorSet
            {
                SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                DstSet = _descriptorSet,
                DstBinding = SamplersBinding,
                DstArrayElement = slot,
                DescriptorCount = 1u,
                DescriptorType = VK_DESCRIPTOR_TYPE_SAMPLER,
                PImageInfo = &imgInfo
            };
            _context.Api.UpdateDescriptorSets(_context.Device, 1u, &write, 0u, null);
        }
        return true;
    }

    internal bool TryRegisterStorageBuffer(ulong buffer, ulong offset, ulong range, Func<ulong, bool> isSeqInFlight, out uint slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_storageBuffers == null || buffer == 0)
        {
            slot = uint.MaxValue;
            return false;
        }
        if (!_storageBuffers.TryAcquire(buffer, isSeqInFlight, out slot, out bool reused, out bool needsGrow))
        {
            if (!needsGrow || !TryGrowTable(_storageBuffers) || !_storageBuffers.TryAcquire(buffer, isSeqInFlight, out slot, out reused, out _))
            {
                return false;
            }
        }
        if (!reused)
        {
            ulong effectiveRange = range == 0 ? VK_WHOLE_SIZE : range;
            _storageBuffers.CommitEntry(slot, buffer, offset, effectiveRange);
            var bufInfo = new VkDescriptorBufferInfo { Buffer = buffer, Offset = offset, Range = effectiveRange };
            var write = new VkWriteDescriptorSet
            {
                SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                DstSet = _descriptorSet,
                DstBinding = StorageBuffersBinding,
                DstArrayElement = slot,
                DescriptorCount = 1u,
                DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                PBufferInfo = &bufInfo
            };
            _context.Api.UpdateDescriptorSets(_context.Device, 1u, &write, 0u, null);
        }
        return true;
    }

    internal void ReleaseTextureView(ulong imageView, ulong retiredAtSeq) =>
        _textures.Release(imageView, retiredAtSeq);

    internal void ReleaseSampler(ulong sampler, ulong retiredAtSeq) =>
        _samplers.Release(sampler, retiredAtSeq);

    internal void ReleaseStorageBuffer(ulong buffer, ulong retiredAtSeq) =>
        _storageBuffers?.Release(buffer, retiredAtSeq);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_pool != 0)
        {
            _context.Api.DestroyDescriptorPool(_context.Device, _pool, null);
            _pool = 0;
            _descriptorSet = 0;
        }
        if (_setLayout != 0)
        {
            _context.Api.DestroyDescriptorSetLayout(_context.Device, _setLayout, null);
            _setLayout = 0;
        }
        for (int i = 0; i < _retiredHeaps.Count; i++)
        {
            var (retiredPool, retiredLayout) = _retiredHeaps[i];
            if (retiredPool != 0) _context.Api.DestroyDescriptorPool(_context.Device, retiredPool, null);
            if (retiredLayout != 0) _context.Api.DestroyDescriptorSetLayout(_context.Device, retiredLayout, null);
        }
        _retiredHeaps.Clear();
    }
}
