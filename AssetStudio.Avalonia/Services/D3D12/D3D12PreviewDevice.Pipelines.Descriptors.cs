using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly struct SamplerKey(ReadOnlyMemory<PreviewSamplerDesc> states) : IEquatable<SamplerKey>
    {
        private readonly ReadOnlyMemory<PreviewSamplerDesc> _states = states;
        public bool Equals(SamplerKey other) => _states.Span.SequenceEqual(other._states.Span);
        public override bool Equals(object? obj) => obj is SamplerKey other && Equals(other);
        public override int GetHashCode()
        {
            HashCode hash = new();
            foreach (ref readonly var entry in _states.Span) hash.Add(entry);
            return hash.ToHashCode();
        }
    }

    private readonly record struct BoundViewRecord(
        int Id, ulong Version, int Mip, int Offset, int Size, bool Counter, nint Ptr, nint CounterPtr);

    private readonly record struct PaddedCbvKey(
        int ResourceId, ulong Version, int Offset, long CopyBytes, long PaddedSize);

    private sealed class PersistentSrvEntry
    {
        internal required PersistentSrvTableCache Owner;
        internal ulong Hash;
        internal ulong Handle;
        internal int LocalOffset;
        internal int SlotCount;
        internal BoundViewRecord[] Records = [];
        internal Resource[] ReferencedResources = [];
        internal PersistentSrvEntry? NextInBucket;
        internal bool Evicted;
    }

    private sealed class PersistentSrvTableCache
    {
        internal readonly Dictionary<ulong, PersistentSrvEntry> Buckets = [];
        internal int EntryCount;
        internal ulong HeapGeneration;

        internal bool HasMru;
        internal ulong MruBindingVersion, MruComputeUavVersion;
        internal ulong MruMutationEpoch, MruStateEpoch, MruPassTargetEpoch, MruSubmission;
        internal ulong MruHandle;
        internal PersistentSrvEntry? MruEntry;

        internal bool TryFind(ulong hash, ReadOnlySpan<BoundViewRecord> key, out PersistentSrvEntry? found)
        {
            if (EntryCount > 0 && Buckets.TryGetValue(hash, out var node))
            {
                while (node != null)
                {
                    if (!node.Evicted && node.Records.Length == key.Length && node.Records.AsSpan().SequenceEqual(key))
                    {
                        found = node;
                        return true;
                    }
                    node = node.NextInBucket;
                }
            }
            found = null;
            return false;
        }

        internal void Insert(PersistentSrvEntry entry)
        {
            if (Buckets.TryGetValue(entry.Hash, out var head))
                entry.NextInBucket = head;
            Buckets[entry.Hash] = entry;
            EntryCount++;
        }

        internal void Remove(PersistentSrvEntry entry)
        {
            if (Buckets.TryGetValue(entry.Hash, out var node))
            {
                PersistentSrvEntry? prev = null;
                while (node != null)
                {
                    if (ReferenceEquals(node, entry))
                    {
                        if (prev == null)
                        {
                            if (node.NextInBucket == null) Buckets.Remove(entry.Hash);
                            else Buckets[entry.Hash] = node.NextInBucket;
                        }
                        else prev.NextInBucket = node.NextInBucket;
                        node.NextInBucket = null;
                        EntryCount--;
                        break;
                    }
                    prev = node;
                    node = node.NextInBucket;
                }
            }
            if (ReferenceEquals(MruEntry, entry))
            {
                HasMru = false;
                MruEntry = null;
            }
        }

        internal void ClearOnly(ulong heapGeneration)
        {
            Buckets.Clear();
            EntryCount = 0;
            HeapGeneration = heapGeneration;
            HasMru = false;
            MruEntry = null;
        }
    }

    private sealed class TableCache
    {
        internal int[] Buckets = [];
        internal CachedEntry[] Entries = [];
        internal BoundViewRecord[] Records = [];
        internal int EntryCount, RecordCount;
        internal ulong HeapGeneration;

        internal bool HasMru;
        internal ulong MruBindingVersion, MruComputeUavVersion;
        internal ulong MruMutationEpoch, MruStateEpoch, MruPassTargetEpoch;
        internal ulong MruHandle;

        internal struct CachedEntry
        {
            internal ulong Hash, Handle;
            internal int RecordOffset, RecordLength, Next;
        }

        internal void Reset(ulong heapGeneration)
        {
            if (Buckets.Length > 0) Array.Fill(Buckets, -1);
            EntryCount = 0;
            RecordCount = 0;
            HeapGeneration = heapGeneration;
            HasMru = false;
        }

        internal bool TryFind(ulong hash, ReadOnlySpan<BoundViewRecord> key, out ulong handle)
        {
            if (EntryCount > 0 && Buckets.Length > 0)
            {
                int bucket = (int)(hash & (uint)(Buckets.Length - 1));
                for (int i = Buckets[bucket]; i >= 0; i = Entries[i].Next)
                {
                    ref readonly var entry = ref Entries[i];
                    if (entry.Hash != hash || entry.RecordLength != key.Length) continue;
                    if (Records.AsSpan(entry.RecordOffset, entry.RecordLength).SequenceEqual(key))
                    {
                        handle = entry.Handle;
                        return true;
                    }
                }
            }
            handle = 0;
            return false;
        }

        internal void Insert(ulong hash, ReadOnlySpan<BoundViewRecord> key, ulong handle)
        {
            if (Buckets.Length == 0 || (EntryCount + 1) * 4 >= Buckets.Length * 3)
                Rehash(Buckets.Length == 0 ? 16 : checked(Buckets.Length * 2));
            if (EntryCount == Entries.Length)
                Array.Resize(ref Entries, Entries.Length == 0 ? 16 : checked(Entries.Length * 2));
            if (RecordCount + key.Length > Records.Length)
            {
                int target = Records.Length == 0 ? Math.Max(32, key.Length) : Records.Length;
                while (target < RecordCount + key.Length) target = checked(target * 2);
                Array.Resize(ref Records, target);
            }
            int offset = RecordCount;
            key.CopyTo(Records.AsSpan(offset, key.Length));
            RecordCount += key.Length;

            int bucket = (int)(hash & (uint)(Buckets.Length - 1));
            int index = EntryCount++;
            Entries[index] = new CachedEntry
            {
                Hash = hash,
                Handle = handle,
                RecordOffset = offset,
                RecordLength = key.Length,
                Next = Buckets[bucket]
            };
            Buckets[bucket] = index;
        }

        private void Rehash(int capacity)
        {
            Buckets = new int[capacity];
            Array.Fill(Buckets, -1);
            int mask = capacity - 1;
            for (int i = 0; i < EntryCount; i++)
            {
                int bucket = (int)(Entries[i].Hash & (uint)mask);
                Entries[i].Next = Buckets[bucket];
                Buckets[bucket] = i;
            }
        }
    }

    private sealed class SamplerTableMemo
    {
        internal ulong Version, HeapGeneration, Handle;
    }

    private sealed class DescriptorPages
    {
        public readonly Dictionary<PipelineLayout, TableCache[]> ViewCaches = [];
        public readonly Dictionary<PipelineLayout, SamplerTableMemo[]> SamplerMemos = [];
        public PipelineLayout? LastViewLayout;
        public TableCache[]? LastViewCaches;
        public PipelineLayout? LastSamplerLayout;
        public SamplerTableMemo[]? LastSamplerMemos;
        public readonly ulong[] BoundGraphicsRootValues = new ulong[64];
        public readonly ulong[] BoundComputeRootValues = new ulong[64];
        public ulong BoundGraphicsRootMask, BoundComputeRootMask;
        public ulong BoundGraphicsPushVersion, BoundComputePushVersion;
        public bool HasBoundGraphicsPush, HasBoundComputePush;
        public int TransientUsed;
        public nint BoundViews, BoundSamplers, GraphicsRoot, ComputeRoot, Pipeline;
        public bool GraphicsRootDirectIndexed, ComputeRootDirectIndexed;

        internal void ClearViewCaches(ulong generation)
        {
            foreach (var caches in ViewCaches.Values)
            {
                for (int i = 0; i < caches.Length; i++)
                    caches[i].Reset(generation);
            }
        }
    }

    private PreviewSamplerDesc[] _samplerScratch = [];
    private ulong[] _samplerTables = [];
    private BoundViewRecord[] _viewRecordScratch = [];
    private Binding[] _resolvedBindingScratch = [];
    private Resource?[] _resolvedResourceScratch = [];
    private readonly HashSet<PipelineLayout> _layoutsWithPersistentSrvCaches = [];
    private nint _nullConstantBuffer;
    private ulong _nullConstantBufferAddress;

    internal long DescriptorWrites { get; private set; }
    internal long SamplerWrites { get; private set; }
    internal long DescriptorHeapSwitches { get; private set; }
    internal long RootChanges { get; private set; }
    internal long DescriptorReuses { get; private set; }
    internal long DescriptorsCreated { get; private set; }
    internal long DescriptorsCopied { get; private set; }
    internal long DescriptorsInvalidated { get; private set; }
    internal long TablesBound { get; private set; }
    internal long TableCacheHits { get; private set; }
    internal long TableCacheMisses { get; private set; }
    internal long PersistentSrvTableHits { get; private set; }
    internal long PersistentSrvTableMisses { get; private set; }
    internal long PersistentSrvTableEvictions { get; private set; }
    internal int PersistentSrvActiveTables { get; private set; }
    internal int PersistentSrvSlotsUsed { get; private set; }
    internal long RootCbvCalls { get; private set; }
    internal long RootCbvReuses { get; private set; }
    internal long RootConstantCalls { get; private set; }

    private ulong EnsureNullConstantBuffer()
    {
        if (_nullConstantBufferAddress != 0) return _nullConstantBufferAddress;
        const long bytes = 65536;
        nint ptr = Committed(BufferDesc(bytes), 2, GenericRead);
        try
        {
            nint map = Map(ptr, 0);
            NativeMemory.Clear((void*)map, (nuint)bytes);
            ((delegate* unmanaged[Stdcall]<nint, uint, nuint*, void>)V(ptr)[9])(ptr, 0, null);
            Name(ptr, "AssetStudio Null CBV");
            _nullConstantBuffer = ptr;
            return _nullConstantBufferAddress = AddressOf(ptr);
        }
        catch
        {
            Release(ptr);
            throw;
        }
    }

    private void ReleaseNullConstantBuffer()
    {
        Release(_nullConstantBuffer);
        _nullConstantBuffer = 0;
        _nullConstantBufferAddress = 0;
    }

    private void EvictPersistentSrvEntry(PersistentSrvEntry entry, bool unlinkResources, bool retireSlots)
    {
        if (entry.Evicted) return;
        entry.Evicted = true;
        entry.Owner.Remove(entry);
        if (unlinkResources)
        {
            var refs = entry.ReferencedResources;
            for (int i = 0; i < refs.Length; i++)
                refs[i].PersistentSrvEntries?.Remove(entry);
        }
        if (retireSlots)
            RetirePersistentSrvSlots(entry.LocalOffset, entry.SlotCount);
        PersistentSrvActiveTables = Math.Max(0, PersistentSrvActiveTables - 1);
        PersistentSrvTableEvictions++;
        DescriptorsInvalidated++;
    }

    private void EvictPersistentSrvTablesForResource(Resource resource)
    {
        var entries = resource.PersistentSrvEntries;
        if (entries == null || entries.Count == 0) return;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry.Evicted) continue;
            var refs = entry.ReferencedResources;
            for (int r = 0; r < refs.Length; r++)
            {
                if (!ReferenceEquals(refs[r], resource))
                    refs[r].PersistentSrvEntries?.Remove(entry);
            }
            EvictPersistentSrvEntry(entry, unlinkResources: false, retireSlots: true);
        }
        entries.Clear();
    }

    private void EvictPersistentSrvTablesForLayout(PipelineLayout layout)
    {
        if (!_layoutsWithPersistentSrvCaches.Remove(layout)) return;
        var caches = layout.PersistentSrvCaches;
        if (caches == null) return;
        for (int i = 0; i < caches.Length; i++)
        {
            var cache = caches[i];
            if (cache == null || cache.EntryCount == 0) continue;
            List<PersistentSrvEntry> toEvict = [];
            foreach (var head in cache.Buckets.Values)
            {
                for (var node = head; node != null; node = node.NextInBucket)
                    if (!node.Evicted) toEvict.Add(node);
            }
            for (int e = 0; e < toEvict.Count; e++)
                EvictPersistentSrvEntry(toEvict[e], unlinkResources: true, retireSlots: true);
            cache.ClearOnly(_globalViewHeap.Generation);
        }
        layout.PersistentSrvCaches = null;
    }

    private void ResetAllPersistentSrvTableCaches(ulong heapGeneration)
    {
        if (_layoutsWithPersistentSrvCaches.Count == 0)
        {
            PersistentSrvActiveTables = 0;
            PersistentSrvSlotsUsed = 0;
            return;
        }
        foreach (var layout in _layoutsWithPersistentSrvCaches)
        {
            var caches = layout.PersistentSrvCaches;
            if (caches == null) continue;
            for (int i = 0; i < caches.Length; i++)
            {
                var cache = caches[i];
                if (cache == null) continue;
                foreach (var head in cache.Buckets.Values)
                {
                    for (var node = head; node != null; node = node.NextInBucket)
                    {
                        node.Evicted = true;
                        var refs = node.ReferencedResources;
                        for (int r = 0; r < refs.Length; r++)
                            refs[r].PersistentSrvEntries?.Remove(node);
                    }
                }
                cache.ClearOnly(heapGeneration);
            }
        }
        PersistentSrvActiveTables = 0;
        PersistentSrvSlotsUsed = 0;
    }

    private PersistentSrvTableCache GetPersistentSrvCache(PipelineLayout layout, int tableIndex)
    {
        var caches = layout.PersistentSrvCaches;
        if (caches == null)
        {
            caches = new PersistentSrvTableCache?[layout.Tables.Length];
            layout.PersistentSrvCaches = caches;
            _layoutsWithPersistentSrvCaches.Add(layout);
        }
        var cache = caches[tableIndex];
        if (cache == null)
        {
            cache = new PersistentSrvTableCache { HeapGeneration = _globalViewHeap.Generation };
            caches[tableIndex] = cache;
        }
        return cache;
    }

    private void EvictLayoutFromCaches(PipelineLayout layout)
    {
        EvictPersistentSrvTablesForLayout(layout);
        foreach (var frame in _frames)
        {
            if (frame?.Pages is not { } pages) continue;
            if (pages.ViewCaches.Remove(layout)) DescriptorsInvalidated++;
            pages.SamplerMemos.Remove(layout);
            if (ReferenceEquals(pages.LastViewLayout, layout))
            {
                pages.LastViewLayout = null;
                pages.LastViewCaches = null;
            }
            if (ReferenceEquals(pages.LastSamplerLayout, layout))
            {
                pages.LastSamplerLayout = null;
                pages.LastSamplerMemos = null;
            }
        }
        _computeSamplerPages.SamplerMemos.Remove(layout);
        if (ReferenceEquals(_computeSamplerPages.LastSamplerLayout, layout))
        {
            _computeSamplerPages.LastSamplerLayout = null;
            _computeSamplerPages.LastSamplerMemos = null;
        }
    }

    private static void DestroyPages(DescriptorPages? pages)
    {
        if (pages == null) return;
        pages.ViewCaches.Clear();
        pages.SamplerMemos.Clear();
        pages.LastViewLayout = null;
        pages.LastViewCaches = null;
        pages.LastSamplerLayout = null;
        pages.LastSamplerMemos = null;
    }

    private void OnSubmittedDescriptors()
    {
        if (_recording?.Pages is not { } pages) return;
        pages.TransientUsed = 0;
        pages.ClearViewCaches(_globalViewHeap.Generation);
        pages.GraphicsRoot = pages.ComputeRoot = pages.Pipeline = 0;
        pages.GraphicsRootDirectIndexed = pages.ComputeRootDirectIndexed = false;
        pages.BoundViews = pages.BoundSamplers = 0;
        pages.BoundGraphicsRootMask = pages.BoundComputeRootMask = 0;
        pages.HasBoundGraphicsPush = pages.HasBoundComputePush = false;
    }

    private void PrepareSamplerTables(DescriptorPages pages, PipelineLayout layout)
    {
        if (layout.Samplers == 0) return;
        EnsureGlobalSamplerHeap(layout.Samplers);
        if (_samplerScratch.Length < layout.Samplers) _samplerScratch = new PreviewSamplerDesc[layout.Samplers];
        if (_samplerTables.Length < layout.Tables.Length) _samplerTables = new ulong[layout.Tables.Length];
        if (_globalSamplerEntries.Length < _globalSamplerHeap.Capacity)
            _globalSamplerEntries = new PreviewSamplerDesc[_globalSamplerHeap.Capacity];
        SamplerTableMemo[] memos;
        if (ReferenceEquals(pages.LastSamplerLayout, layout) && pages.LastSamplerMemos != null)
        {
            memos = pages.LastSamplerMemos;
        }
        else
        {
            if (!pages.SamplerMemos.TryGetValue(layout, out memos!))
            {
                memos = new SamplerTableMemo[layout.Tables.Length];
                for (int i = 0; i < memos.Length; i++) memos[i] = new();
                pages.SamplerMemos.Add(layout, memos);
            }
            pages.LastSamplerLayout = layout;
            pages.LastSamplerMemos = memos;
        }

        for (int i = 0; i < layout.Tables.Length; i++)
        {
            var table = layout.Tables[i];
            if (!table.Samplers) continue;
            ulong samplerVersion = _bindingVersions[BucketIndex(table.Stage, RangeKind.Sampler)];
            var memo = memos[i];
            if (memo.Handle != 0 && memo.Version == samplerVersion && memo.HeapGeneration == _globalSamplerHeap.Generation)
            {
                _samplerTables[i] = memo.Handle;
                continue;
            }
            int count = 0;
            foreach (var range in table.Ranges)
                for (int element = 0; element < range.Count; element++)
                {
                    var binding = GetBinding(range.Stage, RangeKind.Sampler, range.Slot + element);
                    // Samplers have no null descriptor. Initialize gaps according to the preview contract.
                    if (binding.Id != 0)
                    {
                        if (!_samplerHandles.TryGetValue(binding.Id, out var samplerRec))
                            throw new InvalidOperationException($"Invalid or retired D3D12 sampler {binding.Id}.");
                        _samplerScratch[count++] = samplerRec.Description;
                    }
                    else _samplerScratch[count++] = new(2, 1, Comparison: range.Comparison);
                }
            if (_globalSamplerTables.TryGetValue(new(_samplerScratch.AsMemory(0, count)), out ulong existing))
            {
                _samplerTables[i] = existing;
                memo.Version = samplerVersion;
                memo.HeapGeneration = _globalSamplerHeap.Generation;
                memo.Handle = existing;
                continue;
            }

            int dynamicAvailable = _globalSamplerHeap.Capacity - (_globalSamplerHeap.PersistentCapacity + _globalSamplerHeap.DynamicUsed);
            if (dynamicAvailable < count)
            {
                // All tables for one draw must point into the same visible heap. Re-resolve them on
                // the fresh global sampler heap while preserving persistent bindless sampler slots.
                int needed = checked(_globalSamplerHeap.PersistentCapacity + Math.Max(layout.Samplers, count));
                if (needed > _samplerHeapLimit)
                    throw new NotSupportedException($"A sampler table needs {layout.Samplers} entries, above the device limit {_samplerHeapLimit}.");
                int nextCap = _globalSamplerHeap.Capacity < _samplerHeapLimit
                    ? (int)Math.Min(_samplerHeapLimit, Math.Max((long)_globalSamplerHeap.Capacity * 2, needed))
                    : _samplerHeapLimit;
                AllocateGlobalSamplerHeap(_globalSamplerHeap.PersistentCapacity, nextCap, isGrowth: true);
                i = -1;
                continue;
            }
            int start = _globalSamplerHeap.PersistentCapacity + _globalSamplerHeap.DynamicUsed;
            for (int j = 0; j < count; j++)
            {
                var desc = _samplerScratch[j];
                var sampler = _samplerStates.TryGetValue(desc, out var entry) ? entry.State : MakeSampler(desc);
                nuint cpu = _globalSamplerHeap.Cpu + (nuint)(start + j) * _samplerIncrement;
                ((delegate* unmanaged[Stdcall]<nint, SamplerState*, nuint, void>)V(_device)[22])(_device, &sampler, cpu);
                _globalSamplerEntries[start + j] = desc;
            }
            ulong created = _globalSamplerHeap.Gpu + (ulong)start * _samplerIncrement;
            _samplerTables[i] = created;
            _globalSamplerTables.Add(new(_globalSamplerEntries.AsMemory(start, count)), created);
            memo.Version = samplerVersion;
            memo.HeapGeneration = _globalSamplerHeap.Generation;
            memo.Handle = created;
            _globalSamplerHeap.DynamicUsed += count;
            DescriptorWrites += count;
            DescriptorsCreated += count;
            SamplerWrites += count;
        }
    }

    private TableCache[] GetViewCaches(DescriptorPages pages, PipelineLayout layout)
    {
        if (ReferenceEquals(pages.LastViewLayout, layout) && pages.LastViewCaches != null)
            return pages.LastViewCaches;
        if (!pages.ViewCaches.TryGetValue(layout, out var caches))
        {
            caches = new TableCache[layout.Tables.Length];
            for (int i = 0; i < caches.Length; i++) caches[i] = new();
            pages.ViewCaches.Add(layout, caches);
        }
        pages.LastViewLayout = layout;
        pages.LastViewCaches = caches;
        return caches;
    }

    private void EnsureViewScratch(int count)
    {
        if (_viewRecordScratch.Length >= count) return;
        int next = _viewRecordScratch.Length == 0 ? 32 : _viewRecordScratch.Length;
        while (next < count) next = checked(next * 2);
        _viewRecordScratch = new BoundViewRecord[next];
        _resolvedBindingScratch = new Binding[next];
        _resolvedResourceScratch = new Resource?[next];
    }

    private ulong CopyPaddedRootCbv(Frame frame, Resource resource, in Binding binding, long paddedSize)
    {
        long logicalSize = binding.Size == 0 ? resource.Size : binding.Size;
        long copyBytes = Math.Min(logicalSize, resource.Size - binding.Offset);
        var cacheKey = new PaddedCbvKey(resource.Id, resource.Version, binding.Offset, copyBytes, paddedSize);
        if (frame.CbPadCache != null && frame.CbPadCache.TryGetValue(cacheKey, out ulong cachedAddress))
            return cachedAddress;

        long dstOffset = Align(frame.CbPadOffset, 256);
        if (frame.CbPadBuffer == null || paddedSize > frame.CbPadBuffer.Size - dstOffset)
        {
            long newCapacity = frame.CbPadBuffer == null
                ? Math.Max(65536L, Align(paddedSize, 65536))
                : Math.Max(Align(paddedSize, 65536), Align(checked(frame.CbPadBuffer.Size * 2), 65536));
            var desc = BufferDesc(newCapacity);
            nint ptr = Committed(desc, 1, 0);
            try
            {
                Name(ptr, "AssetStudio CBV Pad");
                Retire(frame.CbPadBuffer?.Ptr ?? 0);
                frame.CbPadBuffer = new Resource
                {
                    Desc = desc,
                    Size = newCapacity,
                    Kind = PreviewBufferKind.Constant,
                    Ptr = ptr,
                    Address = AddressOf(ptr),
                    StateSubmission = _submitted
                };
                dstOffset = 0;
            }
            catch
            {
                Release(ptr);
                throw;
            }
        }
        frame.CbPadOffset = dstOffset + paddedSize;
        var pad = frame.CbPadBuffer;
        long srcOffset = resource.ArenaOffset + binding.Offset;
        Transition(resource, CopySource);
        Transition(pad, CopyDestination);
        if (copyBytes > 0)
            CopyBuffer(pad.Ptr, dstOffset, resource.Ptr, srcOffset, copyBytes, commitPromotions: false);
        long zeroOffset = dstOffset + copyBytes;
        long remaining = paddedSize - copyBytes;
        if (remaining > 0)
        {
            _ = EnsureNullConstantBuffer();
            while (remaining > 0)
            {
                long chunk = Math.Min(remaining, 65536L);
                CopyBuffer(pad.Ptr, zeroOffset, _nullConstantBuffer, 0, chunk, commitPromotions: false);
                zeroOffset += chunk;
                remaining -= chunk;
            }
        }
        Transition(pad, 1);
        ulong paddedAddress = pad.Address + (ulong)dstOffset;
        (frame.CbPadCache ??= [])[cacheKey] = paddedAddress;
        return paddedAddress;
    }

    private void ResolveRootCbvAddresses(Frame frame, RootCbvBinding[] rootCbvs, Span<ulong> addresses)
    {
        int count = rootCbvs.Length;
        if (count == 0) return;
        bool anyPadded = false;
        for (int c = 0; c < count; c++)
        {
            var rootCbv = rootCbvs[c];
            var binding = GetBinding(rootCbv.Stage, RangeKind.Cbv, rootCbv.Slot);
            if (binding.Id == 0)
            {
                addresses[c] = EnsureNullConstantBuffer();
                continue;
            }
            var resource = Get(binding.Id);
            if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
            if (resource.ArenaFrame != null)
                EnsureArenaResourceValidForCurrentFrame(resource);
            uint alignedSize = binding.ValidatedAlignedSize != 0
                ? binding.ValidatedAlignedSize
                : ValidateConstantRange(resource.Size, binding.Offset,
                    binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
            if (rootCbv.ConstantByteSize > alignedSize)
            {
                EnsureViewScratch(count);
                _resolvedBindingScratch[c] = binding;
                _resolvedResourceScratch[c] = resource;
                addresses[c] = 0;
                anyPadded = true;
                continue;
            }
            if (resource.Map == 0)
                Transition(resource, 1, allowImplicitPromotion: true);
            addresses[c] = resource.Address + (ulong)binding.Offset;
        }

        if (anyPadded)
        {
            for (int c = 0; c < count; c++)
            {
                if (addresses[c] != 0) continue;
                var resource = _resolvedResourceScratch[c];
                if (resource == null) continue;
                addresses[c] = CopyPaddedRootCbv(frame, resource, in _resolvedBindingScratch[c], Align(rootCbvs[c].ConstantByteSize, 256));
            }
            for (int c = 0; c < count; c++)
            {
                var rootCbv = rootCbvs[c];
                var binding = GetBinding(rootCbv.Stage, RangeKind.Cbv, rootCbv.Slot);
                if (binding.Id == 0) continue;
                var resource = Get(binding.Id);
                if (resource.Map == 0 && addresses[c] == resource.Address + (ulong)binding.Offset)
                    Transition(resource, 1, allowImplicitPromotion: true);
            }
        }
    }

    private void ResolveRootSrvAddresses(PipelineLayout layout, RootSrvBinding[] rootSrvs, Span<ulong> addresses)
    {
        for (int s = 0; s < rootSrvs.Length; s++)
        {
            var rootSrv = rootSrvs[s];
            var binding = GetBinding(rootSrv.Stage, RangeKind.Srv, rootSrv.Slot);
            if (rootSrv.AllStages && binding.Id == 0)
                binding = GetBinding(ShaderPreviewProgramKind.Pixel, RangeKind.Srv, rootSrv.Slot);
            if (binding.Id == 0)
            {
                addresses[s] = EnsureNullConstantBuffer();
                continue;
            }
            ValidateReadAccess(layout, binding);
            var resource = Get(binding.Id);
            if (!resource.IsBuffer)
                throw new InvalidDataException("Expected a buffer view for root shader resource binding.");
            if (resource.ArenaFrame != null)
                EnsureArenaResourceValidForCurrentFrame(resource);
            if (rootSrv.Stride > 0 && resource.Size % rootSrv.Stride != 0)
                throw new InvalidDataException($"Buffer size {resource.Size} is not a multiple of stride {rootSrv.Stride}.");
            int targetState = rootSrv.AllStages ? ReadSrvMask : SrvStateForStage(rootSrv.Stage);
            Transition(resource, targetState, allowImplicitPromotion: true);
            addresses[s] = resource.Address;
        }
    }

    private ulong ResolveViewTable(
        Frame frame,
        DescriptorPages pages,
        PipelineLayout layout,
        int tableIndex,
        in Table table,
        TableCache? cache,
        bool allowPersistentHeapGrowth,
        out bool touchedCache,
        out PersistentSrvTableCache? touchedPersistentCache)
    {
        touchedPersistentCache = null;
        RangeKind rangeKind = table.Kind switch
        {
            TableKind.Srv => RangeKind.Srv,
            TableKind.Uav => RangeKind.Uav,
            _ => RangeKind.Cbv
        };
        ulong bindingVer = _bindingVersions[BucketIndex(table.Stage, rangeKind)];
        bool checkComputeUav = layout.IsCompute && layout.HasUavs && table.Kind == TableKind.Srv;
        ulong computeUavVer = checkComputeUav ? _bindingVersions[BucketIndex(ShaderPreviewProgramKind.Compute, RangeKind.Uav)] : 0UL;
        ulong mutationEpoch = table.Kind == TableKind.Cbv ? _cbvMutationEpoch : _srvUavMutationEpoch;

        bool canUsePersistentSrv = PersistentSrvTablesEnabled && _cachePassState && table.Kind == TableKind.Srv;
        PersistentSrvTableCache? persistentCache = canUsePersistentSrv ? GetPersistentSrvCache(layout, tableIndex) : null;

        if (persistentCache != null)
        {
            if (persistentCache.HeapGeneration != _globalViewHeap.Generation)
                persistentCache.ClearOnly(_globalViewHeap.Generation);
            if (persistentCache.HasMru &&
                persistentCache.MruSubmission == _submitted &&
                persistentCache.MruBindingVersion == bindingVer &&
                (!checkComputeUav || persistentCache.MruComputeUavVersion == computeUavVer) &&
                persistentCache.MruMutationEpoch == mutationEpoch &&
                persistentCache.MruStateEpoch == _stateEpoch &&
                persistentCache.MruPassTargetEpoch == _passTargetIdEpoch)
            {
                DescriptorReuses += table.TotalSlots;
                TableCacheHits++;
                PersistentSrvTableHits++;
                touchedCache = false;
                return persistentCache.MruHandle;
            }
        }

        if (cache != null)
        {
            if (cache.HeapGeneration != _globalViewHeap.Generation) cache.Reset(_globalViewHeap.Generation);
            if (cache.HasMru && table.Kind != TableKind.Uav &&
                cache.MruBindingVersion == bindingVer &&
                (!checkComputeUav || cache.MruComputeUavVersion == computeUavVer) &&
                cache.MruMutationEpoch == mutationEpoch &&
                cache.MruStateEpoch == _stateEpoch &&
                (table.Kind != TableKind.Srv || cache.MruPassTargetEpoch == _passTargetIdEpoch))
            {
                DescriptorReuses += table.TotalSlots;
                TableCacheHits++;
                touchedCache = false;
                return cache.MruHandle;
            }
        }

        int totalSlots = table.TotalSlots;
        EnsureViewScratch(totalSlots);
        int cursor = 0;
        ulong hash = 14695981039346656037UL;
        bool persistentEligible = persistentCache != null;
        for (int r = 0; r < table.Ranges.Length; r++)
        {
            var range = table.Ranges[r];
            for (int element = 0; element < range.Count; element++)
            {
                var binding = ResolveEffectiveBinding(range, range.Slot + element);
                Resource? resource = binding.Id == 0 ? null : Get(binding.Id);
                if (table.Kind == TableKind.Cbv && resource != null)
                    EnsureArenaResourceValidForCurrentFrame(resource);
                if (persistentEligible && resource != null &&
                    (resource.ArenaFrame != null || (resource.IsBuffer && resource.Mutable && resource.Map != 0)))
                {
                    persistentEligible = false;
                }
                var record = new BoundViewRecord(
                    binding.Id,
                    resource?.Version ?? 0,
                    binding.Mip,
                    binding.Offset,
                    binding.Size,
                    range.Counter || binding.Counter,
                    resource?.Ptr ?? 0,
                    (range.Counter || binding.Counter) ? (resource?.Counter ?? 0) : 0);
                _resolvedBindingScratch[cursor] = binding;
                _resolvedResourceScratch[cursor] = resource;
                _viewRecordScratch[cursor] = record;
                hash = (hash ^ (uint)record.Id) * 1099511628211UL;
                hash = (hash ^ record.Version) * 1099511628211UL;
                hash = (hash ^ (uint)record.Offset) * 1099511628211UL;
                hash = (hash ^ (uint)record.Size) * 1099511628211UL;
                hash = (hash ^ (uint)record.Mip) * 1099511628211UL;
                hash = (hash ^ (ulong)record.Ptr) * 1099511628211UL;
                hash = (hash ^ (ulong)record.CounterPtr) * 1099511628211UL;
                hash = (hash ^ (record.Counter ? 1UL : 0UL)) * 1099511628211UL;
                cursor++;
            }
        }

        ulong handle;
        var keySpan = _viewRecordScratch.AsSpan(0, totalSlots);

        if (persistentEligible && persistentCache!.TryFind(hash, keySpan, out var persistentHit))
        {
            cursor = 0;
            for (int r = 0; r < table.Ranges.Length; r++)
            {
                var range = table.Ranges[r];
                for (int element = 0; element < range.Count; element++)
                {
                    TransitionAndValidateBinding(layout, range, _resolvedBindingScratch[cursor], _resolvedResourceScratch[cursor]);
                    cursor++;
                }
            }
            handle = persistentHit!.Handle;
            persistentCache.HasMru = true;
            persistentCache.MruBindingVersion = bindingVer;
            persistentCache.MruComputeUavVersion = computeUavVer;
            persistentCache.MruMutationEpoch = _srvUavMutationEpoch;
            persistentCache.MruStateEpoch = _stateEpoch;
            persistentCache.MruPassTargetEpoch = _passTargetIdEpoch;
            persistentCache.MruSubmission = _submitted;
            persistentCache.MruHandle = handle;
            persistentCache.MruEntry = persistentHit;
            DescriptorReuses += totalSlots;
            TableCacheHits++;
            PersistentSrvTableHits++;
            touchedCache = false;
            touchedPersistentCache = persistentCache;
            return handle;
        }

        if (cache != null && cache.TryFind(hash, keySpan, out handle))
        {
            cursor = 0;
            for (int r = 0; r < table.Ranges.Length; r++)
            {
                var range = table.Ranges[r];
                for (int element = 0; element < range.Count; element++)
                {
                    TransitionAndValidateBinding(layout, range, _resolvedBindingScratch[cursor], _resolvedResourceScratch[cursor]);
                    cursor++;
                }
            }
            cache.HasMru = true;
            cache.MruBindingVersion = bindingVer;
            cache.MruComputeUavVersion = computeUavVer;
            cache.MruMutationEpoch = table.Kind == TableKind.Cbv ? _cbvMutationEpoch : _srvUavMutationEpoch;
            cache.MruStateEpoch = _stateEpoch;
            cache.MruPassTargetEpoch = _passTargetIdEpoch;
            cache.MruHandle = handle;
            DescriptorReuses += totalSlots;
            TableCacheHits++;
            touchedCache = true;
            return handle;
        }

        if (persistentEligible && TryReservePersistentSrvSlots(totalSlots, allowPersistentHeapGrowth, out int localOffset, out int persistentAbsSlot))
        {
            ulong pOffset = (ulong)persistentAbsSlot * _viewIncrement;
            handle = _globalViewHeap.Gpu + pOffset;
            nuint pCpu = _globalViewHeap.Cpu + (nuint)pOffset;
            try
            {
                cursor = 0;
                for (int r = 0; r < table.Ranges.Length; r++)
                {
                    var range = table.Ranges[r];
                    for (int element = 0; element < range.Count; element++)
                    {
                        WriteBinding(layout, range, _resolvedBindingScratch[cursor], _resolvedResourceScratch[cursor], pCpu);
                        pCpu += _viewIncrement;
                        cursor++;
                    }
                }
            }
            catch
            {
                ReturnUnusedPersistentSrvSlots(localOffset, totalSlots);
                throw;
            }

            int uniqueResCount = 0;
            for (int i = 0; i < totalSlots; i++)
            {
                var res = _resolvedResourceScratch[i];
                if (res == null) continue;
                bool dup = false;
                for (int j = 0; j < i; j++)
                {
                    if (ReferenceEquals(_resolvedResourceScratch[j], res)) { dup = true; break; }
                }
                if (!dup) uniqueResCount++;
            }
            var referenced = uniqueResCount == 0 ? [] : new Resource[uniqueResCount];
            if (uniqueResCount > 0)
            {
                int w = 0;
                for (int i = 0; i < totalSlots; i++)
                {
                    var res = _resolvedResourceScratch[i];
                    if (res == null) continue;
                    bool dup = false;
                    for (int j = 0; j < w; j++)
                    {
                        if (ReferenceEquals(referenced[j], res)) { dup = true; break; }
                    }
                    if (!dup) referenced[w++] = res;
                }
            }

            var entry = new PersistentSrvEntry
            {
                Owner = persistentCache!,
                Hash = hash,
                Handle = handle,
                LocalOffset = localOffset,
                SlotCount = totalSlots,
                Records = keySpan.ToArray(),
                ReferencedResources = referenced
            };
            persistentCache!.Insert(entry);
            for (int i = 0; i < referenced.Length; i++)
                (referenced[i].PersistentSrvEntries ??= []).Add(entry);
            PersistentSrvActiveTables++;
            DescriptorWrites += totalSlots;
            DescriptorsCreated += totalSlots;
            TableCacheMisses++;
            PersistentSrvTableMisses++;
            persistentCache.HasMru = true;
            persistentCache.MruBindingVersion = bindingVer;
            persistentCache.MruComputeUavVersion = computeUavVer;
            persistentCache.MruMutationEpoch = _srvUavMutationEpoch;
            persistentCache.MruStateEpoch = _stateEpoch;
            persistentCache.MruPassTargetEpoch = _passTargetIdEpoch;
            persistentCache.MruSubmission = _submitted;
            persistentCache.MruHandle = handle;
            persistentCache.MruEntry = entry;
            touchedCache = false;
            touchedPersistentCache = persistentCache;
            return handle;
        }

        // Validate hazards and compatibility before advancing TransientUsed or publishing cache entries.
        int baseSlot = FrameTransientBase(frame) + pages.TransientUsed;
        ulong offset = (ulong)baseSlot * _viewIncrement;
        handle = _globalViewHeap.Gpu + offset;
        nuint cpu = _globalViewHeap.Cpu + (nuint)offset;
        bool recomputeHash = false;
        cursor = 0;
        for (int r = 0; r < table.Ranges.Length; r++)
        {
            var range = table.Ranges[r];
            for (int element = 0; element < range.Count; element++)
            {
                var binding = _resolvedBindingScratch[cursor];
                var resource = _resolvedResourceScratch[cursor];
                WriteBinding(layout, range, binding, resource, cpu);
                if ((range.Counter || binding.Counter) && resource != null && _viewRecordScratch[cursor].CounterPtr != resource.Counter)
                {
                    _viewRecordScratch[cursor] = _viewRecordScratch[cursor] with { CounterPtr = resource.Counter };
                    recomputeHash = true;
                }
                cpu += _viewIncrement;
                cursor++;
            }
        }
        if (recomputeHash)
        {
            hash = 14695981039346656037UL;
            for (int k = 0; k < totalSlots; k++)
            {
                var rec = _viewRecordScratch[k];
                hash = (hash ^ (uint)rec.Id) * 1099511628211UL;
                hash = (hash ^ rec.Version) * 1099511628211UL;
                hash = (hash ^ (uint)rec.Offset) * 1099511628211UL;
                hash = (hash ^ (uint)rec.Size) * 1099511628211UL;
                hash = (hash ^ (uint)rec.Mip) * 1099511628211UL;
                hash = (hash ^ (ulong)rec.Ptr) * 1099511628211UL;
                hash = (hash ^ (ulong)rec.CounterPtr) * 1099511628211UL;
                hash = (hash ^ (rec.Counter ? 1UL : 0UL)) * 1099511628211UL;
            }
        }
        pages.TransientUsed += totalSlots;
        DescriptorWrites += totalSlots;
        DescriptorsCreated += totalSlots;
        TableCacheMisses++;
        if (cache != null)
        {
            cache.Insert(hash, keySpan, handle);
            cache.HasMru = true;
            cache.MruBindingVersion = bindingVer;
            cache.MruComputeUavVersion = computeUavVer;
            cache.MruMutationEpoch = table.Kind == TableKind.Cbv ? _cbvMutationEpoch : _srvUavMutationEpoch;
            cache.MruStateEpoch = _stateEpoch;
            cache.MruPassTargetEpoch = _passTargetIdEpoch;
            cache.MruHandle = handle;
            touchedCache = true;
        }
        else touchedCache = false;
        return handle;
    }

    private void BindTables(PipelineLayout layout, nint pipeline, bool compute)
    {
        var frame = Current;
        var pages = frame.Pages ??= new();
        var list = frame.ActiveCommands;

        ref nint boundRoot = ref (compute ? ref pages.ComputeRoot : ref pages.GraphicsRoot);
        ref bool boundRootDirectIndexed = ref (compute ? ref pages.ComputeRootDirectIndexed : ref pages.GraphicsRootDirectIndexed);
        ref ulong boundRootMask = ref (compute ? ref pages.BoundComputeRootMask : ref pages.BoundGraphicsRootMask);
        ulong[] boundRootValues = compute ? pages.BoundComputeRootValues : pages.BoundGraphicsRootValues;
        ref ulong boundPushVersion = ref (compute ? ref pages.BoundComputePushVersion : ref pages.BoundGraphicsPushVersion);
        ref bool hasBoundPush = ref (compute ? ref pages.HasBoundComputePush : ref pages.HasBoundGraphicsPush);

        int rootCbvCount = layout.RootCbvs.Length;
        int rootSrvCount = layout.RootSrvs.Length;
        int tableCount = layout.Tables.Length;
        bool hasPushConstants = layout.PushConstantRootIndex >= 0;
        bool needViews = layout.Views > 0 || layout.UsesResourceDescriptorHeap;
        bool needSamplers = layout.Samplers > 0 || layout.UsesSamplerDescriptorHeap;

        if (rootCbvCount == 0 && rootSrvCount == 0 && tableCount == 0 && !hasPushConstants && !needViews && !needSamplers)
        {
            FlushBarriers(commitPromotions: true);
            if (boundRoot != layout.Signature)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[compute ? 29 : 30])(list, layout.Signature);
                boundRoot = layout.Signature;
                boundRootDirectIndexed = false;
                boundRootMask = 0;
                hasBoundPush = false;
                RootChanges++;
            }
            if (pages.Pipeline != pipeline)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, pipeline);
                pages.Pipeline = pipeline;
                PsoCalls++;
            }
            else PsoReuses++;
            return;
        }

        ulong* resolvedCbvAddresses = stackalloc ulong[Math.Max(1, rootCbvCount)];
        if (rootCbvCount > 0)
            ResolveRootCbvAddresses(frame, layout.RootCbvs, new Span<ulong>(resolvedCbvAddresses, rootCbvCount));

        ulong* resolvedSrvAddresses = stackalloc ulong[Math.Max(1, rootSrvCount)];
        if (rootSrvCount > 0)
            ResolveRootSrvAddresses(layout, layout.RootSrvs, new Span<ulong>(resolvedSrvAddresses, rootSrvCount));

        if (needViews) ReserveTransientViews(frame, pages, layout.Views);
        if (needSamplers)
        {
            EnsureGlobalSamplerHeap(Math.Max(1, layout.Samplers));
            if (layout.Samplers > 0) PrepareSamplerTables(pages, layout);
        }

        bool syncedBindlessBuffers = layout.UsesResourceDescriptorHeap &&
            _bindlessDefaultBuffers.Count > 0 && _bindlessBuffersSyncedSubmission != _submitted;
        if (layout.UsesResourceDescriptorHeap && (_bindlessPendingTransitions.Count > 0 || syncedBindlessBuffers))
            TransitionBindlessResourcesForUse(layout, compute);

        ulong* resolvedTableHandles = stackalloc ulong[Math.Max(1, tableCount)];
        bool* tableTouchedCache = stackalloc bool[Math.Max(1, tableCount)];
        TableCache[]? caches = _cachePassState && layout.Views > 0 ? GetViewCaches(pages, layout) : null;
        PersistentSrvTableCache?[]? touchedPersistent = null;
        ulong viewGenBefore = _globalViewHeap.Generation;
        bool allowPersistentGrowth = true;
        for (int i = 0; i < tableCount; i++)
        {
            var table = layout.Tables[i];
            if (table.Samplers)
            {
                resolvedTableHandles[i] = _samplerTables[i];
                tableTouchedCache[i] = false;
            }
            else
            {
                resolvedTableHandles[i] = ResolveViewTable(
                    frame, pages, layout, i, in table, caches?[i], allowPersistentGrowth,
                    out tableTouchedCache[i], out var pCache);
                if (pCache != null)
                {
                    touchedPersistent ??= new PersistentSrvTableCache?[tableCount];
                    touchedPersistent[i] = pCache;
                }
                if (_globalViewHeap.Generation != viewGenBefore)
                {
                    viewGenBefore = _globalViewHeap.Generation;
                    allowPersistentGrowth = false;
                    if (needViews) ReserveTransientViews(frame, pages, layout.Views);
                    if (touchedPersistent != null) Array.Clear(touchedPersistent);
                    i = -1;
                    continue;
                }
            }
        }

        // Flush transitions before emitting root arguments so all referenced buffers and
        // textures are in their required shader-visible states before draw or dispatch.
        FlushBarriers(commitPromotions: true);
        if (syncedBindlessBuffers)
            _bindlessBuffersSyncedSubmission = _submitted;

        ulong epochAfterFlush = _stateEpoch;
        if (caches != null)
        {
            for (int i = 0; i < tableCount; i++)
                if (tableTouchedCache[i]) caches[i].MruStateEpoch = epochAfterFlush;
        }
        if (touchedPersistent != null)
        {
            for (int i = 0; i < tableCount; i++)
                if (touchedPersistent[i] is { } pCache) pCache.MruStateEpoch = epochAfterFlush;
        }

        // Bind shader-visible descriptor heaps before SetRootSignature so directly-indexed
        // SM 6.6 root signatures satisfy D3D12 validation and latch heap base addresses.
        if (needViews || needSamplers)
            EnsureDescriptorHeapsBound(list, pages, needViews, needSamplers);

        if (boundRoot != layout.Signature)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[compute ? 29 : 30])(list, layout.Signature);
            boundRoot = layout.Signature;
            boundRootDirectIndexed = layout.UsesResourceDescriptorHeap || layout.UsesSamplerDescriptorHeap;
            boundRootMask = 0;
            hasBoundPush = false;
            RootChanges++;
        }

        if (pages.Pipeline != pipeline)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, pipeline);
            pages.Pipeline = pipeline;
            PsoCalls++;
        }
        else PsoReuses++;

        if (hasPushConstants)
        {
            if (!_cachePassState || !hasBoundPush || boundPushVersion != _pushConstantVersion)
            {
                fixed (uint* data = _pushConstantData)
                {
                    ((delegate* unmanaged[Stdcall]<nint, int, int, void*, int, void>)V(list)[compute ? 35 : 36])
                        (list, layout.PushConstantRootIndex, layout.PushConstantDwords, data, 0);
                }
                boundPushVersion = _pushConstantVersion;
                hasBoundPush = true;
                RootConstantCalls++;
            }
        }

        for (int c = 0; c < rootCbvCount; c++)
        {
            int rootIndex = layout.RootCbvs[c].RootIndex;
            ulong address = resolvedCbvAddresses[c];
            ulong bit = 1UL << rootIndex;
            if (_cachePassState && (boundRootMask & bit) != 0 && boundRootValues[rootIndex] == address)
            {
                RootCbvReuses++;
                continue;
            }
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[compute ? 37 : 38])(list, rootIndex, address);
            boundRootValues[rootIndex] = address;
            boundRootMask |= bit;
            RootCbvCalls++;
        }

        for (int s = 0; s < rootSrvCount; s++)
        {
            int rootIndex = layout.RootSrvs[s].RootIndex;
            ulong address = resolvedSrvAddresses[s];
            ulong bit = 1UL << rootIndex;
            if (_cachePassState && (boundRootMask & bit) != 0 && boundRootValues[rootIndex] == address)
                continue;
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[compute ? 39 : 40])(list, rootIndex, address);
            boundRootValues[rootIndex] = address;
            boundRootMask |= bit;
        }

        for (int i = 0; i < tableCount; i++)
        {
            int rootIndex = layout.Tables[i].RootIndex;
            ulong handle = resolvedTableHandles[i];
            ulong bit = 1UL << rootIndex;
            if (_cachePassState && (boundRootMask & bit) != 0 && boundRootValues[rootIndex] == handle)
                continue;
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[compute ? 31 : 32])(list, rootIndex, handle);
            boundRootValues[rootIndex] = handle;
            boundRootMask |= bit;
            TablesBound++;
        }
    }
}
