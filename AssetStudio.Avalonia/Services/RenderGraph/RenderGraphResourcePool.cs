#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;
using static AssetStudio.Avalonia.Services.Scene3DRenderGraph;

namespace AssetStudio.Avalonia.Services;

// Imports are borrowed. Only persistent entries and physical transient slots are owned here.
internal sealed class RenderGraphResourcePool(
    IShaderPreviewDevice _device,
    List<LogicalResource> _logicalResources,
    List<LogicalBufferResource> _logicalBuffers) : IDisposable
{
    internal const int DefaultOversizedShrinkHysteresisFrames = 30;

    private struct PhysicalTransientSlot
    {
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public GpuMemoryCategory Category;
        public long EstimatedBytes;
        public int LastAssignedPass;
        public int LastUsedFrameId;
        public bool UsedThisFrame;
        public bool Released;
    }

    private struct PhysicalTransientBufferSlot
    {
        public RenderGraphBufferDesc Desc;
        public GpuComputeBufferHandle ComputeHandle;
        public GpuIndirectBufferHandle IndirectHandle;
        public GpuBufferHandle GpuHandle;
        public GpuAppendBufferHandle AppendHandle;
        public GpuMemoryCategory Category;
        public int CapacityElements;
        public int FramePeakElements;
        public int PeakRecentElements;
        public int ConsecutiveUndersizedFrames;
        public long EstimatedBytes;
        public int LastAssignedPass;
        public int LastUsedFrameId;
        public bool UsedThisFrame;
        public bool Released;
    }

    private sealed class PersistentTextureEntry
    {
        public string Name;
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public GpuMemoryCategory Category;
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentTextureEntry(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle, GpuMemoryCategory category)
        {
            Name = name;
            Desc = desc;
            Handle = handle;
            Category = category;
            EstimatedBytes = desc.EstimateBytes();
        }
    }

    private sealed class PersistentBufferEntry
    {
        public string Name;
        public RenderGraphBufferDesc Desc;
        public GpuComputeBufferHandle ComputeHandle;
        public GpuIndirectBufferHandle IndirectHandle;
        public GpuBufferHandle GpuHandle;
        public GpuAppendBufferHandle AppendHandle;
        public GpuMemoryCategory Category;
        public int PeakRecentElements;
        public int ConsecutiveUndersizedFrames;
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentBufferEntry(string name, RenderGraphBufferDesc desc, GpuMemoryCategory category)
        {
            Name = name;
            Desc = desc;
            Category = category;
            PeakRecentElements = Math.Max(1, desc.ElementCount);
            EstimatedBytes = desc.EstimateBytes();
        }

        public bool IsValid => Desc.Kind switch
        {
            Scene3DGraphBufferKind.ComputeStructured => ComputeHandle.IsValid,
            Scene3DGraphBufferKind.IndirectArgs => IndirectHandle.IsValid,
            Scene3DGraphBufferKind.VertexOrStructured => GpuHandle.IsValid,
            Scene3DGraphBufferKind.AppendConsume => AppendHandle.IsValid,
            _ => false
        };
    }

    private readonly List<PhysicalTransientSlot> _transientPool = new(16);
    private readonly List<PhysicalTransientBufferSlot> _transientBufferPool = new(16);
    private readonly Dictionary<string, PersistentTextureEntry> _persistentTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PersistentBufferEntry> _persistentBuffers = new(StringComparer.Ordinal);
    private readonly List<int> _transientOrderScratch = new(32);
    private readonly List<string> _pruneScratch = new(8);
    // A failed device wait may also prevent rolling a new allocation back.
    // Keep such handles separate from reusable slots until teardown.
    private List<GpuTextureHandle>? _failedTextureRollbacks;
    private List<PersistentBufferEntry>? _failedBufferRollbacks;
    private int _frameId;
    private bool _inCompiledActiveFrame;
    private bool _disposed;

    public int OversizedShrinkHysteresisFrames { get; set; } = DefaultOversizedShrinkHysteresisFrames;

    public void BeginFrame()
    {
        _frameId++;
        _inCompiledActiveFrame = false;
    }

    public void MarkFrameCompiled() => _inCompiledActiveFrame = true;

    public void MarkFrameExecuted() => _inCompiledActiveFrame = false;

    public int PhysicalPoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _transientPool.Count; i++)
            {
                if (!_transientPool[i].Released && _transientPool[i].Handle.IsValid)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public int PhysicalBufferPoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _transientBufferPool.Count; i++)
            {
                var slot = _transientBufferPool[i];
                if (!slot.Released && IsBufferSlotValid(in slot))
                {
                    count++;
                }
            }
            return count;
        }
    }

    public RenderGraphResourceHandle GetOrCreatePersistentTexture(
        string name,
        RenderGraphTextureDesc desc,
        GpuMemoryCategory category,
        out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentTextures.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.Handle.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogical(name, desc, existing.Handle, existing.Category);
            }

            var recreated = _device.CreateTexture(desc.ToPreviewDesc());
            _device.TagTextureCategory(recreated, category);
            try
            {
                if (existing.Handle.IsValid) _device.DestroyTexture(existing.Handle);
            }
            catch (Exception failure)
            {
                try { if (recreated.IsValid) _device.DestroyTexture(recreated); }
                catch (Exception rollback)
                {
                    (_failedTextureRollbacks ??= []).Add(recreated);
                    throw new AggregateException(failure, rollback);
                }
                throw;
            }
            existing.Desc = desc;
            existing.Handle = recreated;
            existing.Category = category;
            existing.EstimatedBytes = desc.EstimateBytes();
            existing.LastUsedFrameId = _frameId;
            wasRecreated = true;
            return RegisterPersistentLogical(name, desc, recreated, category);
        }

        var handle = _device.CreateTexture(desc.ToPreviewDesc());
        _device.TagTextureCategory(handle, category);
        var entry = new PersistentTextureEntry(name, desc, handle, category) { LastUsedFrameId = _frameId };
        _persistentTextures[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogical(name, desc, handle, category);
    }

    public Scene3DGraphBufferHandle GetOrCreatePersistentBuffer(
        string name,
        RenderGraphBufferDesc desc,
        GpuMemoryCategory category,
        out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int requestedElements = Math.Max(1, desc.ElementCount);
        int elemStride = Math.Max(4, desc.ElementStride);
        var normalizedDesc = desc with { ElementCount = requestedElements, ElementStride = elemStride };

        if (_persistentBuffers.TryGetValue(name, out var existing))
        {
            bool compatible = existing.Desc.Kind == normalizedDesc.Kind
                && existing.Desc.ElementStride == normalizedDesc.ElementStride
                && existing.Desc.HasCounter == normalizedDesc.HasCounter
                && existing.IsValid;

            if (compatible && requestedElements <= existing.Desc.ElementCount)
            {
                existing.LastUsedFrameId = _frameId;
                if (requestedElements <= existing.Desc.ElementCount / 4)
                {
                    existing.PeakRecentElements = existing.ConsecutiveUndersizedFrames == 0
                        ? requestedElements
                        : Math.Max(existing.PeakRecentElements, requestedElements);
                    existing.ConsecutiveUndersizedFrames++;
                    long curBytes = (long)existing.Desc.ElementCount * elemStride;
                    long peakBytes = (long)Math.Max(1, existing.PeakRecentElements) * elemStride;
                    if (GpuBufferGrowthPolicy.ShouldShrinkOversized(
                        curBytes,
                        peakBytes,
                        existing.ConsecutiveUndersizedFrames,
                        OversizedShrinkHysteresisFrames))
                    {
                        int shrunkElems = ComputeShrunkElementCount(
                            existing.Desc.ElementCount,
                            existing.PeakRecentElements,
                            requestedElements,
                            elemStride);
                        if (shrunkElems < existing.Desc.ElementCount)
                        {
                            var shrunkDesc = normalizedDesc with { ElementCount = shrunkElems };
                            var shrunk = new PersistentBufferEntry(name, shrunkDesc, category) { LastUsedFrameId = _frameId };
                            AllocatePersistentBufferEntry(shrunk, shrunkDesc, category);
                            try { DestroyPersistentBufferEntry(existing); }
                            catch (Exception failure)
                            {
                                try { DestroyPersistentBufferEntry(shrunk); }
                                catch (Exception rollback)
                                {
                                    (_failedBufferRollbacks ??= []).Add(shrunk);
                                    throw new AggregateException(failure, rollback);
                                }
                                throw;
                            }
                            _persistentBuffers[name] = shrunk;
                            wasRecreated = true;
                            return RegisterPersistentLogicalBuffer(name, shrunk);
                        }
                    }
                }
                else
                {
                    existing.ConsecutiveUndersizedFrames = 0;
                    existing.PeakRecentElements = Math.Max(requestedElements, existing.PeakRecentElements);
                }

                wasRecreated = false;
                return RegisterPersistentLogicalBuffer(name, existing);
            }

            var replacement = new PersistentBufferEntry(name, normalizedDesc, category) { LastUsedFrameId = _frameId };
            AllocatePersistentBufferEntry(replacement, normalizedDesc, category);
            try { DestroyPersistentBufferEntry(existing); }
            catch (Exception failure)
            {
                try { DestroyPersistentBufferEntry(replacement); }
                catch (Exception rollback)
                {
                    (_failedBufferRollbacks ??= []).Add(replacement);
                    throw new AggregateException(failure, rollback);
                }
                throw;
            }
            _persistentBuffers[name] = replacement;
            wasRecreated = true;
            return RegisterPersistentLogicalBuffer(name, replacement);
        }

        var entry = new PersistentBufferEntry(name, normalizedDesc, category);
        AllocatePersistentBufferEntry(entry, normalizedDesc, category);
        entry.LastUsedFrameId = _frameId;
        _persistentBuffers[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogicalBuffer(name, entry);
    }

    public bool TryGetPersistentTextureHandle(string name, out GpuTextureHandle handle)
    {
        if (_persistentTextures.TryGetValue(name, out var entry) && entry.Handle.IsValid)
        {
            handle = entry.Handle;
            return true;
        }
        handle = default;
        return false;
    }

    public bool SwapPersistentTextures(string nameA, string nameB)
    {
        if (!_persistentTextures.TryGetValue(nameA, out var a) || !_persistentTextures.TryGetValue(nameB, out var b))
        {
            return false;
        }

        (a.Handle, b.Handle) = (b.Handle, a.Handle);
        (a.Desc, b.Desc) = (b.Desc, a.Desc);
        (a.Category, b.Category) = (b.Category, a.Category);
        (a.EstimatedBytes, b.EstimatedBytes) = (b.EstimatedBytes, a.EstimatedBytes);
        return true;
    }

    public void ReleasePersistentTexture(string name)
    {
        if (!_persistentTextures.TryGetValue(name, out var entry)) return;
        if (entry.Handle.IsValid) _device.DestroyTexture(entry.Handle);
        _persistentTextures.Remove(name);
    }

    public void ReleasePersistentBuffer(string name)
    {
        if (!_persistentBuffers.TryGetValue(name, out var entry)) return;
        DestroyPersistentBufferEntry(entry);
        _persistentBuffers.Remove(name);
    }

    public void PruneUnusedPoolEntries(int maxIdleFrames = 8) =>
        _ = PruneUnusedPoolEntriesWithMetrics(maxIdleFrames, includeInactivePersistent: false);

    public GpuMemoryTrimResult PruneUnusedPoolEntriesWithMetrics(
        int maxIdleFrames = 8,
        bool includeInactivePersistent = false,
        bool isMidFrame = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idleThreshold = Math.Max(0, maxIdleFrames);
        long reclaimedBytes = 0L;
        int releasedResources = 0;

        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (slot.Released || !slot.Handle.IsValid)
            {
                continue;
            }

            bool canRelease = isMidFrame
                ? (!slot.UsedThisFrame && slot.LastUsedFrameId < _frameId && (idleThreshold == 0 || (_frameId - slot.LastUsedFrameId) >= idleThreshold))
                : idleThreshold == 0
                    ? (!_inCompiledActiveFrame || !slot.UsedThisFrame)
                    : (_frameId - slot.LastUsedFrameId) >= idleThreshold;
            if (canRelease)
            {
                _device.DestroyTexture(slot.Handle);
                reclaimedBytes += Math.Max(0L, slot.EstimatedBytes);
                releasedResources++;
                slot.Handle = default;
                slot.EstimatedBytes = 0L;
                slot.UsedThisFrame = false;
                slot.Released = true;
                _transientPool[p] = slot;
            }
        }

        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (slot.Released || !IsBufferSlotValid(in slot))
            {
                continue;
            }

            bool canRelease = isMidFrame
                ? (!slot.UsedThisFrame && slot.LastUsedFrameId < _frameId && (idleThreshold == 0 || (_frameId - slot.LastUsedFrameId) >= idleThreshold))
                : idleThreshold == 0
                    ? (!_inCompiledActiveFrame || !slot.UsedThisFrame)
                    : (_frameId - slot.LastUsedFrameId) >= idleThreshold;
            if (canRelease)
            {
                DestroyBufferSlot(ref slot);
                reclaimedBytes += Math.Max(0L, slot.EstimatedBytes);
                releasedResources++;
                slot.CapacityElements = 0;
                slot.FramePeakElements = 0;
                slot.PeakRecentElements = 0;
                slot.ConsecutiveUndersizedFrames = 0;
                slot.EstimatedBytes = 0L;
                slot.UsedThisFrame = false;
                slot.Released = true;
                _transientBufferPool[p] = slot;
            }
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentTextures)
        {
            int idleFrames = _frameId - kv.Value.LastUsedFrameId;
            bool expire = (includeInactivePersistent && idleFrames >= 1)
                || (idleThreshold > 0 && idleFrames >= idleThreshold * 4);
            if (expire)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            string key = _pruneScratch[i];
            if (_persistentTextures.TryGetValue(key, out var entry))
            {
                reclaimedBytes += Math.Max(0L, entry.EstimatedBytes);
                releasedResources++;
                ReleasePersistentTexture(key);
            }
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentBuffers)
        {
            int idleFrames = _frameId - kv.Value.LastUsedFrameId;
            bool expire = (includeInactivePersistent && idleFrames >= 1)
                || (idleThreshold > 0 && idleFrames >= idleThreshold * 4);
            if (expire)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            string key = _pruneScratch[i];
            if (_persistentBuffers.TryGetValue(key, out var entry))
            {
                reclaimedBytes += Math.Max(0L, entry.EstimatedBytes);
                releasedResources++;
                ReleasePersistentBuffer(key);
            }
        }

        return new GpuMemoryTrimResult(
            ReclaimedBytes: reclaimedBytes,
            ReleasedResources: releasedResources,
            ReclaimedSlabs: 0,
            DrainedRetiredResources: 0,
            TrimmedDriverMemory: false);
    }

    public GpuMemoryCategoryBreakdown CaptureCategoryBreakdown()
    {
        GpuMemoryCategoryBreakdown breakdown = default;
        long pooledIdleBytes = 0L;
        long computeTextureBytes = 0L;

        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (slot.Released || !slot.Handle.IsValid)
            {
                continue;
            }

            long bytes = Math.Max(0L, slot.EstimatedBytes);
            breakdown = breakdown.WithCategoryDelta(slot.Category, bytes);
            if (slot.Category == GpuMemoryCategory.ComputeResources)
            {
                computeTextureBytes += bytes;
            }
            if (!slot.UsedThisFrame)
            {
                pooledIdleBytes += bytes;
            }
        }

        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (slot.Released || !IsBufferSlotValid(in slot))
            {
                continue;
            }

            long bytes = Math.Max(0L, slot.EstimatedBytes);
            breakdown = breakdown.WithCategoryDelta(slot.Category, bytes);
            if (!slot.UsedThisFrame)
            {
                pooledIdleBytes += bytes;
            }
        }

        foreach (var entry in _persistentTextures.Values)
        {
            if (!entry.Handle.IsValid)
            {
                continue;
            }

            long bytes = Math.Max(0L, entry.EstimatedBytes);
            breakdown = breakdown.WithCategoryDelta(entry.Category, bytes);
            if (entry.Category == GpuMemoryCategory.ComputeResources)
            {
                computeTextureBytes += bytes;
            }
        }

        foreach (var entry in _persistentBuffers.Values)
        {
            if (!entry.IsValid)
            {
                continue;
            }

            breakdown = breakdown.WithCategoryDelta(entry.Category, Math.Max(0L, entry.EstimatedBytes));
        }

        return breakdown with
        {
            PooledIdleBytes = pooledIdleBytes,
            ComputeTextureBytes = computeTextureBytes
        };
    }

    internal GpuTextureHandle ResolveTexture(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return default;
        }

        var res = _logicalResources[handle.Index];
        if (res.Kind == ResourceKind.Transient)
        {
            return (uint)res.PhysicalPoolIndex < (uint)_transientPool.Count
                ? _transientPool[res.PhysicalPoolIndex].Handle
                : default;
        }
        return res.ExternalHandle;
    }

    internal GpuComputeBufferHandle ResolveComputeBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].ComputeHandle
                : default;
        }
        return buf.ExternalComputeHandle;
    }

    internal GpuIndirectBufferHandle ResolveIndirectBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].IndirectHandle
                : default;
        }
        return buf.ExternalIndirectHandle;
    }

    internal GpuBufferHandle ResolveGpuBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].GpuHandle
                : default;
        }
        return buf.ExternalGpuBufferHandle;
    }

    internal GpuAppendBufferHandle ResolveAppendBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].AppendHandle
                : default;
        }
        return buf.ExternalAppendHandle;
    }

    internal void AllocateTransientTextures(
        out int logicalTransientCount,
        out int aliasedReuses,
        out long naiveTransientBytes,
        out int activePhysicalCount,
        out int totalPhysicalPool,
        out long activeVramBytes)
    {
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            slot.LastAssignedPass = -1;
            slot.UsedThisFrame = false;
            _transientPool[p] = slot;
        }

        logicalTransientCount = 0;
        aliasedReuses = 0;
        naiveTransientBytes = 0;

        _transientOrderScratch.Clear();
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var res = _logicalResources[i];
            if (res.Kind == ResourceKind.Transient && res.EffectiveLastPass >= res.EffectiveFirstPass)
            {
                _transientOrderScratch.Add(i);
            }
        }
        // Sort transient resources by (EffectiveFirstPass, EffectiveLastPass) for optimal interval-graph aliasing.
        for (int k = 1; k < _transientOrderScratch.Count; k++)
        {
            int keyIdx = _transientOrderScratch[k];
            var keyRes = _logicalResources[keyIdx];
            int j = k - 1;
            while (j >= 0)
            {
                var prevRes = _logicalResources[_transientOrderScratch[j]];
                if (prevRes.EffectiveFirstPass < keyRes.EffectiveFirstPass
                    || (prevRes.EffectiveFirstPass == keyRes.EffectiveFirstPass && prevRes.EffectiveLastPass <= keyRes.EffectiveLastPass))
                {
                    break;
                }
                _transientOrderScratch[j + 1] = _transientOrderScratch[j];
                j--;
            }
            _transientOrderScratch[j + 1] = keyIdx;
        }

        for (int order = 0; order < _transientOrderScratch.Count; order++)
        {
            int i = _transientOrderScratch[order];
            var res = _logicalResources[i];

            logicalTransientCount++;
            long estBytes = res.Desc.EstimateBytes();
            naiveTransientBytes += estBytes;

            int chosenSlot = -1;
            int freeReleasedSlot = -1;
            for (int p = 0; p < _transientPool.Count; p++)
            {
                var slot = _transientPool[p];
                if (slot.Released)
                {
                    if (freeReleasedSlot < 0)
                    {
                        freeReleasedSlot = p;
                    }
                    continue;
                }

                // Alias whenever descriptors match and effective lifetimes do not overlap.
                if (slot.Desc == res.Desc && slot.LastAssignedPass < res.EffectiveFirstPass)
                {
                    chosenSlot = p;
                    break;
                }
            }

            if (chosenSlot >= 0)
            {
                var slot = _transientPool[chosenSlot];
                if (slot.UsedThisFrame)
                {
                    aliasedReuses++;
                }
                if (slot.Category != res.Category)
                {
                    _device.TagTextureCategory(slot.Handle, res.Category);
                    slot.Category = res.Category;
                }
                slot.LastAssignedPass = res.EffectiveLastPass;
                slot.LastUsedFrameId = _frameId;
                slot.UsedThisFrame = true;
                _transientPool[chosenSlot] = slot;
                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
            else
            {
                var gpuHandle = _device.CreateTexture(res.Desc.ToPreviewDesc());
                _device.TagTextureCategory(gpuHandle, res.Category);
                var newSlot = new PhysicalTransientSlot
                {
                    Desc = res.Desc,
                    Handle = gpuHandle,
                    Category = res.Category,
                    EstimatedBytes = estBytes,
                    LastAssignedPass = res.EffectiveLastPass,
                    LastUsedFrameId = _frameId,
                    UsedThisFrame = true,
                    Released = false
                };
                if (freeReleasedSlot >= 0)
                {
                    _transientPool[freeReleasedSlot] = newSlot;
                    chosenSlot = freeReleasedSlot;
                }
                else
                {
                    chosenSlot = _transientPool.Count;
                    _transientPool.Add(newSlot);
                }

                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
        }

        activePhysicalCount = 0;
        totalPhysicalPool = 0;
        activeVramBytes = 0;
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (slot.Released || !slot.Handle.IsValid)
            {
                continue;
            }

            totalPhysicalPool++;
            if (slot.UsedThisFrame)
            {
                activePhysicalCount++;
                activeVramBytes += slot.EstimatedBytes;
            }
        }
    }

    internal void AllocateTransientBuffers(
        out int logicalTransientBufferCount,
        out int aliasedBufferReuses,
        out long naiveBufferBytes,
        out int activePhysicalBuffers,
        out long activeBufferBytes)
    {
        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            slot.LastAssignedPass = -1;
            slot.FramePeakElements = 0;
            slot.UsedThisFrame = false;
            _transientBufferPool[p] = slot;
        }

        logicalTransientBufferCount = 0;
        aliasedBufferReuses = 0;
        naiveBufferBytes = 0;

        _transientOrderScratch.Clear();
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var buf = _logicalBuffers[i];
            if (buf.Kind == ResourceKind.Transient && buf.EffectiveLastPass >= buf.EffectiveFirstPass)
            {
                _transientOrderScratch.Add(i);
            }
        }
        // Sort transient buffers by (EffectiveFirstPass, EffectiveLastPass) for optimal interval-graph aliasing.
        for (int k = 1; k < _transientOrderScratch.Count; k++)
        {
            int keyIdx = _transientOrderScratch[k];
            var keyBuf = _logicalBuffers[keyIdx];
            int j = k - 1;
            while (j >= 0)
            {
                var prevBuf = _logicalBuffers[_transientOrderScratch[j]];
                if (prevBuf.EffectiveFirstPass < keyBuf.EffectiveFirstPass
                    || (prevBuf.EffectiveFirstPass == keyBuf.EffectiveFirstPass && prevBuf.EffectiveLastPass <= keyBuf.EffectiveLastPass))
                {
                    break;
                }
                _transientOrderScratch[j + 1] = _transientOrderScratch[j];
                j--;
            }
            _transientOrderScratch[j + 1] = keyIdx;
        }

        for (int order = 0; order < _transientOrderScratch.Count; order++)
        {
            int i = _transientOrderScratch[order];
            var buf = _logicalBuffers[i];

            logicalTransientBufferCount++;
            long estBytes = buf.Desc.EstimateBytes();
            naiveBufferBytes += estBytes;

            int reqCount = Math.Max(1, buf.Desc.ElementCount);
            int elemStride = Math.Max(4, buf.Desc.ElementStride);
            int bucketedReq = ComputeBucketedElementCount(reqCount, 0, elemStride);
            long maxOversize = Math.Max((long)bucketedReq * 4L, (long)reqCount * 8L);

            int chosenSlot = -1;
            int chosenCapacity = int.MaxValue;
            int freeReleasedSlot = -1;
            for (int p = 0; p < _transientBufferPool.Count; p++)
            {
                var slot = _transientBufferPool[p];
                if (slot.Released)
                {
                    if (freeReleasedSlot < 0)
                    {
                        freeReleasedSlot = p;
                    }
                    continue;
                }

                if (slot.Desc.Kind == buf.Desc.Kind
                    && slot.Desc.ElementStride == elemStride
                    && slot.Desc.HasCounter == buf.Desc.HasCounter
                    && slot.LastAssignedPass < buf.EffectiveFirstPass
                    && slot.CapacityElements >= reqCount
                    && slot.CapacityElements <= maxOversize
                    && slot.CapacityElements < chosenCapacity)
                {
                    chosenSlot = p;
                    chosenCapacity = slot.CapacityElements;
                    if (chosenCapacity == reqCount)
                    {
                        break;
                    }
                }
            }

            if (chosenSlot >= 0)
            {
                var slot = _transientBufferPool[chosenSlot];
                if (slot.UsedThisFrame)
                {
                    aliasedBufferReuses++;
                }
                slot.LastAssignedPass = buf.EffectiveLastPass;
                slot.LastUsedFrameId = _frameId;
                slot.FramePeakElements = Math.Max(slot.FramePeakElements, reqCount);
                slot.UsedThisFrame = true;
                slot.Category = buf.Category;
                _transientBufferPool[chosenSlot] = slot;
                buf.PhysicalPoolIndex = chosenSlot;
                _logicalBuffers[i] = buf;
            }
            else
            {
                var bucketedDesc = buf.Desc with { ElementCount = bucketedReq, ElementStride = elemStride };
                var newSlot = CreatePhysicalBufferSlot(
                    bucketedDesc,
                    bucketedDesc.EstimateBytes(),
                    buf.Category,
                    bucketedReq,
                    reqCount,
                    buf.EffectiveLastPass);
                if (freeReleasedSlot >= 0)
                {
                    _transientBufferPool[freeReleasedSlot] = newSlot;
                    chosenSlot = freeReleasedSlot;
                }
                else
                {
                    chosenSlot = _transientBufferPool.Count;
                    _transientBufferPool.Add(newSlot);
                }

                buf.PhysicalPoolIndex = chosenSlot;
                _logicalBuffers[i] = buf;
            }
        }

        int hysteresis = Math.Max(1, OversizedShrinkHysteresisFrames);
        activePhysicalBuffers = 0;
        activeBufferBytes = 0;
        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (slot.Released || !IsBufferSlotValid(in slot))
            {
                continue;
            }

            if (slot.UsedThisFrame)
            {
                if (slot.FramePeakElements <= slot.CapacityElements / 4)
                {
                    slot.PeakRecentElements = slot.ConsecutiveUndersizedFrames == 0
                        ? slot.FramePeakElements
                        : Math.Max(slot.PeakRecentElements, slot.FramePeakElements);
                    slot.ConsecutiveUndersizedFrames++;
                    long curBytes = (long)slot.CapacityElements * slot.Desc.ElementStride;
                    long peakBytes = (long)Math.Max(1, slot.PeakRecentElements) * slot.Desc.ElementStride;
                    if (GpuBufferGrowthPolicy.ShouldShrinkOversized(curBytes, peakBytes, slot.ConsecutiveUndersizedFrames, hysteresis))
                    {
                        int shrunkElems = ComputeShrunkElementCount(
                            slot.CapacityElements,
                            slot.PeakRecentElements,
                            slot.FramePeakElements,
                            slot.Desc.ElementStride);
                        if (shrunkElems < slot.CapacityElements)
                        {
                            var shrunkDesc = slot.Desc with { ElementCount = shrunkElems };
                            var replacement = CreatePhysicalBufferSlot(
                                shrunkDesc,
                                shrunkDesc.EstimateBytes(),
                                slot.Category,
                                shrunkElems,
                                slot.FramePeakElements,
                                slot.LastAssignedPass);
                            try
                            {
                                DestroyBufferSlot(ref slot);
                            }
                            catch (Exception failure)
                            {
                                try { DestroyBufferSlot(ref replacement); }
                                catch (Exception rollback)
                                {
                                    (_failedBufferRollbacks ??= []).Add(new PersistentBufferEntry(string.Empty, replacement.Desc, replacement.Category)
                                    {
                                        ComputeHandle = replacement.ComputeHandle,
                                        IndirectHandle = replacement.IndirectHandle,
                                        GpuHandle = replacement.GpuHandle,
                                        AppendHandle = replacement.AppendHandle
                                    });
                                    throw new AggregateException(failure, rollback);
                                }
                                throw;
                            }
                            slot = replacement;
                        }
                    }
                }
                else
                {
                    slot.ConsecutiveUndersizedFrames = 0;
                    slot.PeakRecentElements = slot.FramePeakElements;
                }

                _transientBufferPool[p] = slot;
                activePhysicalBuffers++;
                activeBufferBytes += slot.EstimatedBytes;
            }
        }
    }

    private static int ComputeBucketedElementCount(int requestedElements, int currentCapacityElements, int elementStride)
    {
        long safeStride = Math.Max(4L, elementStride);
        long reqBytes = Math.Max(safeStride, (long)Math.Max(1, requestedElements) * safeStride);
        long curBytes = Math.Max(0L, (long)Math.Max(0, currentCapacityElements) * safeStride);
        long align = Math.Max(safeStride, 256L);
        long bucketBytes = GpuBufferGrowthPolicy.ComputeBucketedCapacity(reqBytes, curBytes, align);
        long elements = (bucketBytes + safeStride - 1L) / safeStride;
        return (int)Math.Clamp(elements, Math.Max(1, requestedElements), int.MaxValue);
    }

    private static int ComputeShrunkElementCount(
        int currentCapacityElements,
        int peakRecentElements,
        int minRequiredElements,
        int elementStride)
    {
        long safeStride = Math.Max(4L, elementStride);
        long curBytes = (long)Math.Max(1, currentCapacityElements) * safeStride;
        long peakBytes = (long)Math.Max(1, peakRecentElements) * safeStride;
        long align = Math.Max(safeStride, 256L);
        long shrunkBytes = GpuBufferGrowthPolicy.ComputeShrunkCapacity(curBytes, peakBytes, align);
        long shrunkElems = (shrunkBytes + safeStride - 1L) / safeStride;
        return (int)Math.Clamp(shrunkElems, Math.Max(1, minRequiredElements), Math.Max(1, currentCapacityElements));
    }

    private GpuBufferHandle CreateZeroedStructuredBuffer(int elemCount, int elemStride, GpuMemoryCategory category)
    {
        int totalBytes = checked(elemCount * elemStride);
        byte[] rented = BigArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            rented.AsSpan(0, totalBytes).Clear();
            var handle = _device.CreateBuffer(
                rented.AsSpan(0, totalBytes),
                PreviewBufferKind.StructuredShaderResource,
                mutable: true,
                structureStride: elemStride);
            _device.TagBufferCategory(handle, category);
            return handle;
        }
        finally
        {
            BigArrayPool<byte>.Shared.Return(rented);
        }
    }

    private PhysicalTransientBufferSlot CreatePhysicalBufferSlot(
        RenderGraphBufferDesc desc,
        long estimatedBytes,
        GpuMemoryCategory category,
        int capacityElements,
        int framePeakElements,
        int lastAssignedPass)
    {
        var slot = new PhysicalTransientBufferSlot
        {
            Desc = desc,
            Category = category,
            CapacityElements = capacityElements,
            FramePeakElements = framePeakElements,
            PeakRecentElements = framePeakElements,
            ConsecutiveUndersizedFrames = 0,
            EstimatedBytes = estimatedBytes,
            LastAssignedPass = lastAssignedPass,
            LastUsedFrameId = _frameId,
            UsedThisFrame = true,
            Released = false
        };

        int elemCount = Math.Max(1, capacityElements);
        int elemStride = Math.Max(4, desc.ElementStride);
        switch (desc.Kind)
        {
            case Scene3DGraphBufferKind.ComputeStructured:
                slot.ComputeHandle = _device.CreateComputeBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.IndirectArgs:
                slot.IndirectHandle = _device.CreateIndirectArgumentsBuffer(elemCount);
                break;
            case Scene3DGraphBufferKind.AppendConsume:
                slot.AppendHandle = _device.CreateAppendBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.VertexOrStructured:
                slot.GpuHandle = CreateZeroedStructuredBuffer(elemCount, elemStride, category);
                break;
        }
        return slot;
    }

    private void AllocatePersistentBufferEntry(PersistentBufferEntry entry, RenderGraphBufferDesc desc, GpuMemoryCategory category)
    {
        entry.Desc = desc;
        entry.Category = category;
        entry.EstimatedBytes = desc.EstimateBytes();
        int elemCount = Math.Max(1, desc.ElementCount);
        int elemStride = Math.Max(4, desc.ElementStride);
        switch (desc.Kind)
        {
            case Scene3DGraphBufferKind.ComputeStructured:
                entry.ComputeHandle = _device.CreateComputeBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.IndirectArgs:
                entry.IndirectHandle = _device.CreateIndirectArgumentsBuffer(elemCount);
                break;
            case Scene3DGraphBufferKind.AppendConsume:
                entry.AppendHandle = _device.CreateAppendBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.VertexOrStructured:
                entry.GpuHandle = CreateZeroedStructuredBuffer(elemCount, elemStride, category);
                break;
        }
    }

    private void DestroyPersistentBufferEntry(PersistentBufferEntry entry)
    {
        if (entry.ComputeHandle.IsValid)
        {
            _device.DestroyComputeBuffer(entry.ComputeHandle);
            entry.ComputeHandle = default;
        }
        if (entry.IndirectHandle.IsValid)
        {
            _device.DestroyIndirectArgumentsBuffer(entry.IndirectHandle);
            entry.IndirectHandle = default;
        }
        if (entry.GpuHandle.IsValid)
        {
            _device.DestroyBuffer(entry.GpuHandle);
            entry.GpuHandle = default;
        }
        if (entry.AppendHandle.IsValid)
        {
            _device.DestroyAppendBuffer(entry.AppendHandle);
            entry.AppendHandle = default;
        }
    }

    private void DestroyBufferSlot(ref PhysicalTransientBufferSlot slot)
    {
        if (slot.ComputeHandle.IsValid)
        {
            _device.DestroyComputeBuffer(slot.ComputeHandle);
            slot.ComputeHandle = default;
        }
        if (slot.IndirectHandle.IsValid)
        {
            _device.DestroyIndirectArgumentsBuffer(slot.IndirectHandle);
            slot.IndirectHandle = default;
        }
        if (slot.GpuHandle.IsValid)
        {
            _device.DestroyBuffer(slot.GpuHandle);
            slot.GpuHandle = default;
        }
        if (slot.AppendHandle.IsValid)
        {
            _device.DestroyAppendBuffer(slot.AppendHandle);
            slot.AppendHandle = default;
        }
    }

    private static bool IsBufferSlotValid(in PhysicalTransientBufferSlot slot) => slot.Desc.Kind switch
    {
        Scene3DGraphBufferKind.ComputeStructured => slot.ComputeHandle.IsValid,
        Scene3DGraphBufferKind.IndirectArgs => slot.IndirectHandle.IsValid,
        Scene3DGraphBufferKind.VertexOrStructured => slot.GpuHandle.IsValid,
        Scene3DGraphBufferKind.AppendConsume => slot.AppendHandle.IsValid,
        _ => false
    };

    private RenderGraphResourceHandle RegisterPersistentLogical(
        string name,
        RenderGraphTextureDesc desc,
        GpuTextureHandle handle,
        GpuMemoryCategory category)
    {
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = desc,
            Category = category,
            ExternalHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    private Scene3DGraphBufferHandle RegisterPersistentLogicalBuffer(string name, PersistentBufferEntry entry)
    {
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = entry.Desc,
            Category = entry.Category,
            ExternalComputeHandle = entry.ComputeHandle,
            ExternalIndirectHandle = entry.IndirectHandle,
            ExternalGpuBufferHandle = entry.GpuHandle,
            ExternalAppendHandle = entry.AppendHandle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public (int Count, long Bytes) GetPersistentTextureMetrics()
    {
        int persistentCount = 0;
        long persistentBytes = 0;
        foreach (var entry in _persistentTextures.Values)
        {
            if (entry.Handle.IsValid)
            {
                persistentCount++;
                persistentBytes += entry.EstimatedBytes;
            }
        }
        return (persistentCount, persistentBytes);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        List<Exception>? failures = null;
        for (int i = 0; i < _transientPool.Count; i++)
        {
            var slot = _transientPool[i];
            if (slot.Released || !slot.Handle.IsValid) continue;
            try
            {
                _device.DestroyTexture(slot.Handle);
                slot.Handle = default;
                slot.Released = true;
                _transientPool[i] = slot;
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        for (int i = 0; i < _transientBufferPool.Count; i++)
        {
            var slot = _transientBufferPool[i];
            if (slot.Released) continue;
            try
            {
                DestroyBufferSlot(ref slot);
                slot.Released = true;
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
            _transientBufferPool[i] = slot;
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentTextures)
        {
            var entry = kv.Value;
            if (!entry.Handle.IsValid)
            {
                _pruneScratch.Add(kv.Key);
                continue;
            }
            try
            {
                _device.DestroyTexture(entry.Handle);
                entry.Handle = default;
                _pruneScratch.Add(kv.Key);
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            _persistentTextures.Remove(_pruneScratch[i]);
        }
        _pruneScratch.Clear();

        foreach (var kv in _persistentBuffers)
        {
            try
            {
                DestroyPersistentBufferEntry(kv.Value);
                _pruneScratch.Add(kv.Key);
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            _persistentBuffers.Remove(_pruneScratch[i]);
        }
        _pruneScratch.Clear();

        if (_failedTextureRollbacks is { } textures)
        {
            for (int i = textures.Count - 1; i >= 0; i--)
            {
                try
                {
                    _device.DestroyTexture(textures[i]);
                    textures.RemoveAt(i);
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
        }
        if (_failedBufferRollbacks is { } buffers)
        {
            for (int i = buffers.Count - 1; i >= 0; i--)
            {
                try
                {
                    DestroyPersistentBufferEntry(buffers[i]);
                    buffers.RemoveAt(i);
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
        }

        if (failures != null) throw new AggregateException(failures);
        _transientPool.Clear();
        _transientBufferPool.Clear();
        _persistentTextures.Clear();
        _persistentBuffers.Clear();
        _failedTextureRollbacks?.Clear();
        _failedBufferRollbacks?.Clear();
        _disposed = true;
    }
}
