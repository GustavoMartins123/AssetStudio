#nullable enable
using System;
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
    private struct PhysicalTransientSlot
    {
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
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
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentTextureEntry(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
        {
            Name = name;
            Desc = desc;
            Handle = handle;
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
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentBufferEntry(string name, RenderGraphBufferDesc desc)
        {
            Name = name;
            Desc = desc;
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
    private bool _disposed;

    public void BeginFrame() => _frameId++;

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

    public RenderGraphResourceHandle GetOrCreatePersistentTexture(string name, RenderGraphTextureDesc desc, out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentTextures.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.Handle.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogical(name, desc, existing.Handle);
            }

            var recreated = _device.CreateTexture(desc.ToPreviewDesc());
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
            existing.EstimatedBytes = desc.EstimateBytes();
            existing.LastUsedFrameId = _frameId;
            wasRecreated = true;
            return RegisterPersistentLogical(name, desc, recreated);
        }

        var handle = _device.CreateTexture(desc.ToPreviewDesc());
        var entry = new PersistentTextureEntry(name, desc, handle) { LastUsedFrameId = _frameId };
        _persistentTextures[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogical(name, desc, handle);
    }

    public Scene3DGraphBufferHandle GetOrCreatePersistentBuffer(string name, RenderGraphBufferDesc desc, out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentBuffers.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogicalBuffer(name, existing);
            }

            var replacement = new PersistentBufferEntry(name, desc) { LastUsedFrameId = _frameId };
            AllocatePersistentBufferEntry(replacement, desc);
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

        var entry = new PersistentBufferEntry(name, desc);
        AllocatePersistentBufferEntry(entry, desc);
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

    public void PruneUnusedPoolEntries(int maxIdleFrames = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idleThreshold = Math.Max(1, maxIdleFrames);
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (!slot.Released && slot.Handle.IsValid && (_frameId - slot.LastUsedFrameId) >= idleThreshold)
            {
                _device.DestroyTexture(slot.Handle);
                slot.Handle = default;
                slot.Released = true;
                _transientPool[p] = slot;
            }
        }

        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (!slot.Released && IsBufferSlotValid(in slot) && (_frameId - slot.LastUsedFrameId) >= idleThreshold)
            {
                DestroyBufferSlot(ref slot);
                slot.Released = true;
                _transientBufferPool[p] = slot;
            }
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentTextures)
        {
            if ((_frameId - kv.Value.LastUsedFrameId) >= idleThreshold * 4)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            ReleasePersistentTexture(_pruneScratch[i]);
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentBuffers)
        {
            if ((_frameId - kv.Value.LastUsedFrameId) >= idleThreshold * 4)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            ReleasePersistentBuffer(_pruneScratch[i]);
        }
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
                var newSlot = new PhysicalTransientSlot
                {
                    Desc = res.Desc,
                    Handle = gpuHandle,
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

            int chosenSlot = -1;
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

                if (slot.Desc == buf.Desc && slot.LastAssignedPass < buf.EffectiveFirstPass)
                {
                    chosenSlot = p;
                    break;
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
                slot.UsedThisFrame = true;
                _transientBufferPool[chosenSlot] = slot;
                buf.PhysicalPoolIndex = chosenSlot;
                _logicalBuffers[i] = buf;
            }
            else
            {
                var newSlot = CreatePhysicalBufferSlot(buf.Desc, estBytes, buf.EffectiveLastPass);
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
                activePhysicalBuffers++;
                activeBufferBytes += slot.EstimatedBytes;
            }
        }
    }

    private PhysicalTransientBufferSlot CreatePhysicalBufferSlot(RenderGraphBufferDesc desc, long estimatedBytes, int lastAssignedPass)
    {
        var slot = new PhysicalTransientBufferSlot
        {
            Desc = desc,
            EstimatedBytes = estimatedBytes,
            LastAssignedPass = lastAssignedPass,
            LastUsedFrameId = _frameId,
            UsedThisFrame = true,
            Released = false
        };

        int elemCount = Math.Max(1, desc.ElementCount);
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
                slot.GpuHandle = _device.CreateBuffer(new byte[checked(elemCount * elemStride)], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: elemStride);
                break;
        }
        return slot;
    }

    private void AllocatePersistentBufferEntry(PersistentBufferEntry entry, RenderGraphBufferDesc desc)
    {
        entry.Desc = desc;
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
                entry.GpuHandle = _device.CreateBuffer(new byte[checked(elemCount * elemStride)], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: elemStride);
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

    private RenderGraphResourceHandle RegisterPersistentLogical(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
    {
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = desc,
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
