using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe class VulkanPersistentDescriptorCache(
    VulkanContext context,
    Func<ulong, bool> isBatchSeqInUse) : IDisposable
{
    internal sealed class CacheEntry(
        ulong setLayout,
        ulong signatureHash,
        ulong set,
        ulong[] keyValues,
        ulong[] buffers,
        ulong[] imageViews,
        ulong[] samplers,
        ulong[] texelViews)
    {
        internal ulong SetLayout { get; } = setLayout;
        internal ulong SignatureHash { get; } = signatureHash;
        internal ulong Set { get; } = set;
        internal ulong[] KeyValues { get; } = keyValues;
        internal ulong[] Buffers { get; } = buffers;
        internal ulong[] ImageViews { get; } = imageViews;
        internal ulong[] Samplers { get; } = samplers;
        internal ulong[] TexelViews { get; } = texelViews;
        internal ulong LastUsedBatchSeq { get; set; }
        internal bool Alive { get; set; } = true;
    }

    private readonly record struct RetiredSet(ulong Set, ulong RetireSeq);

    private sealed class FreeSetPool
    {
        internal Queue<RetiredSet> Pending { get; } = new();
        internal Stack<ulong> Ready { get; } = new();
        internal ulong LastScannedBatchSeq;
        internal ulong LastScannedCompletedSeq;
    }

    // Each entry belongs to one physical layout and one completed command slot.
    // Dynamic offsets are supplied at bind time and never form part of the native write.
    internal sealed class TransientSet(ulong handle)
    {
        private ulong[]? _key;
        private ulong _generation;
        private bool _valid;

        internal ulong Handle { get; } = handle;

        internal bool Matches(ulong generation, ReadOnlySpan<ulong> key) =>
            _valid && _generation == generation && key.SequenceEqual(_key);

        internal void BeginWrite(ReadOnlySpan<ulong> key)
        {
            _valid = false;
            if (_key == null || _key.Length != key.Length)
                _key = new ulong[key.Length];
            key.CopyTo(_key);
        }

        internal void CommitWrite(ulong generation)
        {
            _generation = generation;
            _valid = true;
        }
    }

    internal ulong ResourceGeneration { get; private set; }

    private sealed class TransientLayoutSlab
    {
        internal List<TransientSet> Sets { get; } = new();
        internal int Cursor;
        internal bool IsActive;
    }

    private sealed class TransientSlotArena
    {
        internal Dictionary<ulong, TransientLayoutSlab> SlabsByLayout { get; } = new();
        internal List<TransientLayoutSlab> ActiveSlabs { get; } = new();
        internal ulong LastBatchSeq;
    }

    private readonly List<ulong> _pools = new();
    private readonly Dictionary<ulong, List<CacheEntry>> _bucketsByHash = new();
    private readonly Dictionary<ulong, FreeSetPool> _freeSetsByLayout = new();
    private readonly Dictionary<ulong, ulong> _emptySetsByLayout = new();
    private readonly TransientSlotArena[] _transientSlots = CreateTransientSlotArenas(context.CommandSlotCount);
    private readonly Dictionary<ulong, HashSet<CacheEntry>> _entriesByBuffer = new();
    private readonly Dictionary<ulong, HashSet<CacheEntry>> _entriesByImageView = new();
    private readonly Dictionary<ulong, HashSet<CacheEntry>> _entriesBySampler = new();
    private readonly Dictionary<ulong, HashSet<CacheEntry>> _entriesByTexelView = new();
    private int _liveEntryCount;
    private bool _disposed;

    private static TransientSlotArena[] CreateTransientSlotArenas(int commandSlotCount)
    {
        var arenas = new TransientSlotArena[commandSlotCount];
        for (int i = 0; i < arenas.Length; i++)
        {
            arenas[i] = new TransientSlotArena();
        }
        return arenas;
    }

    internal int LiveEntryCount => _liveEntryCount;
    internal int PoolCount => _pools.Count;

    internal bool TryGet(
        ulong setLayout,
        ulong signatureHash,
        ReadOnlySpan<ulong> keyValues,
        ulong activeBatchSeq,
        out ulong set)
    {
        if (!_disposed && _bucketsByHash.TryGetValue(signatureHash, out var bucket))
        {
            for (int i = 0; i < bucket.Count; i++)
            {
                var entry = bucket[i];
                if (entry.Alive &&
                    entry.SetLayout == setLayout &&
                    keyValues.SequenceEqual(entry.KeyValues))
                {
                    if (activeBatchSeq > entry.LastUsedBatchSeq)
                    {
                        entry.LastUsedBatchSeq = activeBatchSeq;
                    }
                    set = entry.Set;
                    return true;
                }
            }
        }
        set = 0UL;
        return false;
    }

    internal ulong GetOrAllocateEmptySet(ulong setLayout, out bool reused)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_emptySetsByLayout.TryGetValue(setLayout, out ulong existing))
        {
            reused = true;
            return existing;
        }
        ulong allocated = AllocateNewSet(setLayout, default);
        _emptySetsByLayout[setLayout] = allocated;
        reused = false;
        return allocated;
    }

    internal TransientSet AcquireTransientSet(
        int commandSlot,
        ulong activeBatchSeq,
        ulong setLayout,
        VulkanDescriptorCounts required,
        out bool reused)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var arena = _transientSlots[commandSlot];
        if (activeBatchSeq != 0UL && activeBatchSeq != arena.LastBatchSeq)
        {
            if (arena.LastBatchSeq == 0UL || !IsSequenceInUse(arena.LastBatchSeq))
            {
                for (int i = 0; i < arena.ActiveSlabs.Count; i++)
                {
                    var activeSlab = arena.ActiveSlabs[i];
                    activeSlab.Cursor = 0;
                    activeSlab.IsActive = false;
                }
                arena.ActiveSlabs.Clear();
                arena.LastBatchSeq = activeBatchSeq;
            }
        }

        if (!arena.SlabsByLayout.TryGetValue(setLayout, out var slab))
        {
            slab = new TransientLayoutSlab();
            arena.SlabsByLayout[setLayout] = slab;
        }
        if (!slab.IsActive)
        {
            slab.IsActive = true;
            arena.ActiveSlabs.Add(slab);
        }

        if (slab.Cursor < slab.Sets.Count)
        {
            reused = true;
            return slab.Sets[slab.Cursor++];
        }

        var set = new TransientSet(AcquireOrAllocateSet(setLayout, required, out reused, activeBatchSeq));
        slab.Sets.Add(set);
        slab.Cursor = slab.Sets.Count;
        return set;
    }

    internal ulong AcquireOrAllocateSet(
        ulong setLayout,
        VulkanDescriptorCounts required,
        out bool reusedFromFreeList,
        ulong activeBatchSeq = 0UL)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryPopFreeSet(setLayout, activeBatchSeq, out ulong freeSet))
        {
            reusedFromFreeList = true;
            return freeSet;
        }

        reusedFromFreeList = false;
        return AllocateNewSet(setLayout, required);
    }

    private bool TryPopFreeSet(ulong setLayout, ulong activeBatchSeq, out ulong set)
    {
        if (!_freeSetsByLayout.TryGetValue(setLayout, out var freePool))
        {
            set = 0UL;
            return false;
        }
        if (freePool.Ready.Count > 0)
        {
            set = freePool.Ready.Pop();
            return true;
        }
        if (freePool.Pending.Count > 0)
        {
            ulong completedSeq = context.CompletedGraphicsSequence;
            if (completedSeq != freePool.LastScannedCompletedSeq ||
                (activeBatchSeq != 0UL && activeBatchSeq != freePool.LastScannedBatchSeq))
            {
                freePool.LastScannedCompletedSeq = completedSeq;
                freePool.LastScannedBatchSeq = activeBatchSeq;
                int pendingCount = freePool.Pending.Count;
                for (int i = 0; i < pendingCount; i++)
                {
                    var candidate = freePool.Pending.Dequeue();
                    if (candidate.RetireSeq == 0UL || (!isBatchSeqInUse(candidate.RetireSeq) && candidate.RetireSeq <= completedSeq))
                    {
                        freePool.Ready.Push(candidate.Set);
                    }
                    else
                    {
                        freePool.Pending.Enqueue(candidate);
                    }
                }
            }
            if (freePool.Ready.Count > 0)
            {
                set = freePool.Ready.Pop();
                return true;
            }
        }
        set = 0UL;
        return false;
    }

    private ulong AllocateNewSet(ulong setLayout, VulkanDescriptorCounts required)
    {
        if (_pools.Count == 0)
        {
            CreatePool(required);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ulong pool = _pools[^1];
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1u,
                PSetLayouts = &layoutLocal
            };
            ulong set = 0UL;
            int res = context.Api.AllocateDescriptorSets(context.Device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                return set;
            }
            if ((res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL) && attempt == 0)
            {
                CreatePool(required);
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets(PersistentCache)");
        }

        throw new InvalidOperationException("Failed to allocate Vulkan persistent descriptor set.");
    }

    internal void Store(
        ulong setLayout,
        ulong signatureHash,
        ReadOnlySpan<ulong> keyValues,
        ulong set,
        ulong activeBatchSeq,
        ReadOnlySpan<ulong> buffers,
        ReadOnlySpan<ulong> imageViews,
        ReadOnlySpan<ulong> samplers,
        ReadOnlySpan<ulong> texelViews)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = new CacheEntry(
            setLayout,
            signatureHash,
            set,
            keyValues.ToArray(),
            CopyUniqueNonZero(buffers),
            CopyUniqueNonZero(imageViews),
            CopyUniqueNonZero(samplers),
            CopyUniqueNonZero(texelViews))
        {
            LastUsedBatchSeq = activeBatchSeq
        };

        if (!_bucketsByHash.TryGetValue(signatureHash, out var bucket))
        {
            bucket = new List<CacheEntry>(1);
            _bucketsByHash[signatureHash] = bucket;
        }
        bucket.Add(entry);

        RegisterHandles(_entriesByBuffer, entry.Buffers, entry);
        RegisterHandles(_entriesByImageView, entry.ImageViews, entry);
        RegisterHandles(_entriesBySampler, entry.Samplers, entry);
        RegisterHandles(_entriesByTexelView, entry.TexelViews, entry);
        _liveEntryCount++;
    }

    internal void InvalidateBuffer(ulong buffer, ulong fallbackBatchSeq = 0UL) =>
        InvalidateByIndex(_entriesByBuffer, buffer, fallbackBatchSeq);

    // Rewinding an upload page changes its bytes, but preserves the native buffer.
    internal void RewindBuffer(ulong buffer) =>
        InvalidateByIndex(_entriesByBuffer, buffer, 0UL, rewound: true);

    internal void InvalidateImageView(ulong imageView, ulong fallbackBatchSeq = 0UL) =>
        InvalidateByIndex(_entriesByImageView, imageView, fallbackBatchSeq);

    internal void InvalidateSampler(ulong sampler, ulong fallbackBatchSeq = 0UL) =>
        InvalidateByIndex(_entriesBySampler, sampler, fallbackBatchSeq);

    internal void InvalidateTexelView(ulong texelView, ulong fallbackBatchSeq = 0UL) =>
        InvalidateByIndex(_entriesByTexelView, texelView, fallbackBatchSeq);

    private void InvalidateByIndex(Dictionary<ulong, HashSet<CacheEntry>> index, ulong handle, ulong fallbackBatchSeq, bool rewound = false)
    {
        if (_disposed || handle == 0UL) return;
        // Transient descriptors have no reverse index. A recycled native handle can
        // compare equal to the old key even when no persistent set referenced it.
        if (!rewound) ResourceGeneration++;
        if (!index.Remove(handle, out var entries))
        {
            return;
        }
        ulong completedSeq = context.CompletedGraphicsSequence;
        foreach (var entry in entries)
        {
            if (!entry.Alive)
            {
                continue;
            }
            entry.Alive = false;
            _liveEntryCount--;

            if (_bucketsByHash.TryGetValue(entry.SignatureHash, out var bucket))
            {
                bucket.Remove(entry);
                if (bucket.Count == 0)
                {
                    _bucketsByHash.Remove(entry.SignatureHash);
                }
            }

            if (!ReferenceEquals(index, _entriesByBuffer)) UnregisterHandles(_entriesByBuffer, entry.Buffers, entry);
            if (!ReferenceEquals(index, _entriesByImageView)) UnregisterHandles(_entriesByImageView, entry.ImageViews, entry);
            if (!ReferenceEquals(index, _entriesBySampler)) UnregisterHandles(_entriesBySampler, entry.Samplers, entry);
            if (!ReferenceEquals(index, _entriesByTexelView)) UnregisterHandles(_entriesByTexelView, entry.TexelViews, entry);

            if (!_freeSetsByLayout.TryGetValue(entry.SetLayout, out var freePool))
            {
                freePool = new FreeSetPool();
                _freeSetsByLayout[entry.SetLayout] = freePool;
            }
            ulong retireSeq = Math.Max(entry.LastUsedBatchSeq, fallbackBatchSeq);
            if (retireSeq == 0UL || (!isBatchSeqInUse(retireSeq) && retireSeq <= completedSeq))
            {
                freePool.Ready.Push(entry.Set);
            }
            else
            {
                freePool.Pending.Enqueue(new RetiredSet(entry.Set, retireSeq));
            }
        }
    }

    private bool IsSequenceInUse(ulong sequence) =>
        sequence != 0UL && (isBatchSeqInUse(sequence) || context.IsTimelineSequenceInFlight(sequence));

    private static ulong[] CopyUniqueNonZero(ReadOnlySpan<ulong> source)
    {
        if (source.IsEmpty)
        {
            return [];
        }
        var temp = new List<ulong>(source.Length);
        for (int i = 0; i < source.Length; i++)
        {
            ulong v = source[i];
            if (v != 0UL && !temp.Contains(v))
            {
                temp.Add(v);
            }
        }
        return temp.Count == 0 ? [] : temp.ToArray();
    }

    private static void RegisterHandles(Dictionary<ulong, HashSet<CacheEntry>> index, ulong[] handles, CacheEntry entry)
    {
        for (int i = 0; i < handles.Length; i++)
        {
            ulong h = handles[i];
            if (!index.TryGetValue(h, out var set))
            {
                set = new HashSet<CacheEntry>();
                index[h] = set;
            }
            set.Add(entry);
        }
    }

    private static void UnregisterHandles(Dictionary<ulong, HashSet<CacheEntry>> index, ulong[] handles, CacheEntry entry)
    {
        for (int i = 0; i < handles.Length; i++)
        {
            ulong h = handles[i];
            if (index.TryGetValue(h, out var set))
            {
                set.Remove(entry);
                if (set.Count == 0)
                {
                    index.Remove(h);
                }
            }
        }
    }

    private void CreatePool(VulkanDescriptorCounts required)
    {
        ulong slabSets = 1024UL << Math.Min(_pools.Count, 8);
        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[9];
        static uint Scale(uint count, uint floor, ulong sets) =>
            (uint)Math.Min(uint.MaxValue, Math.Max(count, floor) * sets);

        sizes[0] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, DescriptorCount = Scale(required.UniformBuffers, 8u, slabSets) };
        sizes[1] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, DescriptorCount = Scale(required.DynamicUniformBuffers, 8u, slabSets) };
        sizes[2] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, DescriptorCount = Scale(required.SampledImages, 16u, slabSets) };
        sizes[3] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLER, DescriptorCount = Scale(required.Samplers, 8u, slabSets) };
        sizes[4] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, DescriptorCount = Scale(required.CombinedImageSamplers, 4u, slabSets) };
        sizes[5] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, DescriptorCount = Scale(required.StorageBuffers, 4u, slabSets) };
        sizes[6] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, DescriptorCount = Scale(required.StorageImages, 2u, slabSets) };
        sizes[7] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER, DescriptorCount = Scale(required.UniformTexelBuffers, 1u, slabSets) };
        sizes[8] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER, DescriptorCount = Scale(required.StorageTexelBuffers, 1u, slabSets) };

        var info = new VkDescriptorPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
            MaxSets = (uint)Math.Min(uint.MaxValue, slabSets),
            PoolSizeCount = 9u,
            PPoolSizes = sizes
        };
        ulong pool = 0UL;
        CheckResult(context.Api.CreateDescriptorPool(context.Device, &info, null, &pool), "vkCreateDescriptorPool(PersistentCache)");
        _pools.Add(pool);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _bucketsByHash.Clear();
        _freeSetsByLayout.Clear();
        _emptySetsByLayout.Clear();
        for (int i = 0; i < _transientSlots.Length; i++)
        {
            _transientSlots[i].SlabsByLayout.Clear();
            _transientSlots[i].ActiveSlabs.Clear();
            _transientSlots[i].LastBatchSeq = 0UL;
        }
        _entriesByBuffer.Clear();
        _entriesByImageView.Clear();
        _entriesBySampler.Clear();
        _entriesByTexelView.Clear();
        _liveEntryCount = 0;
        for (int i = 0; i < _pools.Count; i++)
        {
            if (_pools[i] != 0UL)
            {
                context.Api.DestroyDescriptorPool(context.Device, _pools[i], null);
            }
        }
        _pools.Clear();
    }
}
