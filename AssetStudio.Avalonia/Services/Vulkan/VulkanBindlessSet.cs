using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct PersistentDescriptorSlot(
    bool Valid,
    bool IsBuffer,
    ulong HandleA,
    ulong HandleB,
    ulong Extra,
    bool HadPriorBinding = false,
    ulong RetiredAtSeq = 0);

internal sealed class PersistentBindlessSet(ulong pool, ulong set, int slotCount, bool usesUpdateAfterBind, bool hasBuffers, int setIndex = 0)
{
    private readonly PersistentDescriptorSlot[] _slots = new PersistentDescriptorSlot[slotCount];
    private readonly Dictionary<ulong, List<int>> _viewSlots = new();
    private readonly Dictionary<ulong, List<int>> _bufferSlots = new();
    private readonly Dictionary<ulong, List<int>> _samplerSlots = new();
    private readonly List<int> _invalidateScratch = new();

    public ulong Pool { get; private set; } = pool;
    public ulong Set { get; private set; } = set;

    internal void ReplaceAllocation(ulong pool, ulong set)
    {
        Pool = pool;
        Set = set;
        LastUsedInBatchSeq = 0;
    }
    public int SetIndex { get; } = setIndex;
    public bool UsesUpdateAfterBind { get; } = usesUpdateAfterBind;
    public bool HasBuffers { get; } = hasBuffers;
    public ulong LastUsedInBatchSeq { get; set; }
    public ulong ValidatedGeneration { get; set; }
    public ulong ValidatedUnpackedBufferGen { get; set; }
    public ulong ValidatedUnpackedTextureGen { get; set; }
    public ulong ValidatedUnpackedSamplerGen { get; set; }
    public byte UnpackedFallbackMask { get; set; }
    public List<VkTextureResource> CachedSampledTextures { get; } = new();
    public List<VkTextureResource> CachedStorageTextures { get; } = new();

    internal ref readonly PersistentDescriptorSlot GetSlot(int index) => ref _slots[index];

    internal bool HasImageView(ulong imageView) => _viewSlots.ContainsKey(imageView);
    internal bool HasBuffer(ulong buffer) => _bufferSlots.ContainsKey(buffer);
    internal bool HasSampler(ulong sampler) => _samplerSlots.ContainsKey(sampler);

    internal void SetSlot(
        int index,
        PersistentDescriptorSlot value,
        Action<ulong>? onViewRemoved = null,
        Action<ulong>? onBufferRemoved = null,
        Action<ulong>? onSamplerRemoved = null)
    {
        var previous = _slots[index];
        if (previous.Valid)
        {
            UnindexSlot(previous, index, onViewRemoved, onBufferRemoved, onSamplerRemoved);
        }
        _slots[index] = value;
        if (value.Valid)
        {
            IndexSlot(value, index);
        }
    }

    internal void UnregisterAllHandles(
        Action<ulong> onViewRemoved,
        Action<ulong> onBufferRemoved,
        Action<ulong> onSamplerRemoved)
    {
        foreach (ulong view in _viewSlots.Keys)
        {
            onViewRemoved(view);
        }
        foreach (ulong buffer in _bufferSlots.Keys)
        {
            onBufferRemoved(buffer);
        }
        foreach (ulong sampler in _samplerSlots.Keys)
        {
            onSamplerRemoved(sampler);
        }
        _viewSlots.Clear();
        _bufferSlots.Clear();
        _samplerSlots.Clear();
    }

    public void InvalidateImageView(
        ulong imageView,
        Action<ulong>? onViewRemoved = null,
        Action<ulong>? onBufferRemoved = null,
        Action<ulong>? onSamplerRemoved = null,
        ulong retiredAtSeq = 0)
    {
        if (!_viewSlots.TryGetValue(imageView, out var indices))
        {
            return;
        }
        _invalidateScratch.Clear();
        _invalidateScratch.AddRange(indices);
        for (int i = 0; i < _invalidateScratch.Count; i++)
        {
            int slotIdx = _invalidateScratch[i];
            SetSlot(
                slotIdx,
                new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true, RetiredAtSeq: retiredAtSeq),
                onViewRemoved,
                onBufferRemoved,
                onSamplerRemoved);
        }
        _invalidateScratch.Clear();
        MarkInvalidated();
    }

    public void InvalidateBuffer(
        ulong buffer,
        Action<ulong>? onViewRemoved = null,
        Action<ulong>? onBufferRemoved = null,
        Action<ulong>? onSamplerRemoved = null,
        ulong retiredAtSeq = 0)
    {
        if (!_bufferSlots.TryGetValue(buffer, out var indices))
        {
            return;
        }
        _invalidateScratch.Clear();
        _invalidateScratch.AddRange(indices);
        for (int i = 0; i < _invalidateScratch.Count; i++)
        {
            int slotIdx = _invalidateScratch[i];
            SetSlot(
                slotIdx,
                new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true, RetiredAtSeq: retiredAtSeq),
                onViewRemoved,
                onBufferRemoved,
                onSamplerRemoved);
        }
        _invalidateScratch.Clear();
        MarkInvalidated();
    }

    public void InvalidateSampler(
        ulong sampler,
        Action<ulong>? onViewRemoved = null,
        Action<ulong>? onBufferRemoved = null,
        Action<ulong>? onSamplerRemoved = null,
        ulong retiredAtSeq = 0)
    {
        if (!_samplerSlots.TryGetValue(sampler, out var indices))
        {
            return;
        }
        _invalidateScratch.Clear();
        _invalidateScratch.AddRange(indices);
        for (int i = 0; i < _invalidateScratch.Count; i++)
        {
            int slotIdx = _invalidateScratch[i];
            SetSlot(
                slotIdx,
                new PersistentDescriptorSlot(false, false, 0, 0, 0, HadPriorBinding: true, RetiredAtSeq: retiredAtSeq),
                onViewRemoved,
                onBufferRemoved,
                onSamplerRemoved);
        }
        _invalidateScratch.Clear();
        MarkInvalidated();
    }

    private void MarkInvalidated()
    {
        ValidatedGeneration = 0;
        ValidatedUnpackedBufferGen = 0;
        ValidatedUnpackedTextureGen = 0;
        ValidatedUnpackedSamplerGen = 0;
        CachedSampledTextures.Clear();
        CachedStorageTextures.Clear();
    }

    private void IndexSlot(PersistentDescriptorSlot slot, int index)
    {
        if (slot.IsBuffer)
        {
            if (slot.HandleA != 0) AddIndex(_bufferSlots, slot.HandleA, index);
            return;
        }
        if (slot.HandleA != 0) AddIndex(_viewSlots, slot.HandleA, index);
        if (slot.HandleB != 0) AddIndex(_samplerSlots, slot.HandleB, index);
    }

    private void UnindexSlot(
        PersistentDescriptorSlot slot,
        int index,
        Action<ulong>? onViewRemoved,
        Action<ulong>? onBufferRemoved,
        Action<ulong>? onSamplerRemoved)
    {
        if (slot.IsBuffer)
        {
            if (slot.HandleA != 0 && RemoveIndex(_bufferSlots, slot.HandleA, index))
            {
                onBufferRemoved?.Invoke(slot.HandleA);
            }
            return;
        }
        if (slot.HandleA != 0 && RemoveIndex(_viewSlots, slot.HandleA, index))
        {
            onViewRemoved?.Invoke(slot.HandleA);
        }
        if (slot.HandleB != 0 && RemoveIndex(_samplerSlots, slot.HandleB, index))
        {
            onSamplerRemoved?.Invoke(slot.HandleB);
        }
    }

    private static void AddIndex(Dictionary<ulong, List<int>> map, ulong key, int slotIndex)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<int>(1);
            map[key] = list;
        }
        list.Add(slotIndex);
    }

    private static bool RemoveIndex(Dictionary<ulong, List<int>> map, ulong key, int slotIndex)
    {
        if (!map.TryGetValue(key, out var list))
        {
            return false;
        }
        int lastIdx = list.Count - 1;
        for (int i = lastIdx; i >= 0; i--)
        {
            if (list[i] == slotIndex)
            {
                if (i != lastIdx)
                {
                    list[i] = list[lastIdx];
                }
                list.RemoveAt(lastIdx);
                break;
            }
        }
        if (list.Count == 0)
        {
            map.Remove(key);
            return true;
        }
        return false;
    }
}
