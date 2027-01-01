using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private const int ImplicitBufferPromotionMask = 1 | 2 | 0x40 | 0x80 | 0x200 | CopyDestination | CopySource;
    private const int ReadSrvMask = 0x40 | 0x80;
    private const int CoalesceLookupThreshold = 16;

    private readonly bool _batchBarriers;
    private Barrier[] _pendingLegacy = [];
    private int _pendingLegacyCount;
    private Dictionary<(nint Resource, int Subresource), int>? _legacyIndex;
    private Dictionary<nint, int>? _legacyResourceSubMask;

    private readonly List<Resource> _pendingPromotions = [];

    private EnhancedBuffer[] _pendingEnhancedBuffers = [];
    private int _pendingEnhancedBufferCount;
    private Dictionary<nint, int>? _enhancedBufferIndex;

    private EnhancedTexture[] _pendingEnhancedTextures = [];
    private int _pendingEnhancedTextureCount;
    private Dictionary<(nint Resource, int Subresource), int>? _enhancedTextureIndex;
    private Dictionary<nint, int>? _enhancedTextureGranularity;

    internal long LegacyBarrierCount { get; private set; }
    internal long LegacyBarrierGroups { get; private set; }
    internal long BarriersCoalesced { get; private set; }
    internal long BarrierPromotionsSkipped { get; private set; }
    internal long UavBarriersSkipped { get; private set; }

    private static bool CanImplicitlyPromoteBuffer(int after) =>
        after != 0 && (after & ~ImplicitBufferPromotionMask) == 0;

    private static int MergeReadSrvState(int before, int requested)
    {
        if (requested is not (0x40 or 0x80)) return requested;
        if (before == ReadSrvMask) return ReadSrvMask;
        if (before is 0x40 or 0x80 && before != requested) return ReadSrvMask;
        return requested;
    }

    private void DiscardPendingPromotions()
    {
        for (int i = 0; i < _pendingPromotions.Count; i++)
            _pendingPromotions[i].PendingPromotedState = 0;
        _pendingPromotions.Clear();
    }

    private void CommitPendingPromotions()
    {
        if (_pendingPromotions.Count == 0) return;
        for (int i = 0; i < _pendingPromotions.Count; i++)
        {
            var r = _pendingPromotions[i];
            int promoted = r.PendingPromotedState;
            r.PendingPromotedState = 0;
            if (promoted == 0 || r.StateSubmission != _submitted || r.State != 0) continue;
            r.State = promoted;
            r.UavDirty = false;
            BarrierPromotionsSkipped++;
            _stateEpoch++;
        }
        _pendingPromotions.Clear();
    }

    private void ClearPendingBarriers()
    {
        DiscardPendingPromotions();
        _pendingLegacyCount = 0;
        _legacyIndex?.Clear();
        _legacyResourceSubMask?.Clear();
        _pendingEnhancedBufferCount = 0;
        _enhancedBufferIndex?.Clear();
        _pendingEnhancedTextureCount = 0;
        _enhancedTextureIndex?.Clear();
        _enhancedTextureGranularity?.Clear();
    }

    private void Grow<T>(ref T[] array, int required)
    {
        if (array.Length >= required) return;
        int next = array.Length == 0 ? 32 : array.Length;
        while (next < required) next = checked(next * 2);
        Array.Resize(ref array, next);
    }

    private void QueueLegacyBarrier(nint ptr, int before, int after, int subresource, bool isUav)
    {
        if (isUav)
        {
            for (int i = _pendingLegacyCount - 1; i >= 0; i--)
            {
                ref var existing = ref _pendingLegacy[i];
                if (existing.Type == -1 || existing.Resource != ptr) continue;
                if (existing.Type == 2)
                {
                    BarriersCoalesced++;
                    return;
                }
                break;
            }
            int uavIndex = _pendingLegacyCount;
            Grow(ref _pendingLegacy, uavIndex + 1);
            _pendingLegacy[uavIndex] = new() { Type = 2, Resource = ptr };
            _pendingLegacyCount = uavIndex + 1;
            if (_pendingLegacyCount > CoalesceLookupThreshold)
                RebuildLegacyIndicesIfNeeded(uavIndex, ptr, subresource: -1, granularity: 4);
            if (!_batchBarriers) FlushQueuedBarriers();
            return;
        }

        int granularity = subresource < 0 ? 1 : 2;
        bool checkMatch = false;
        int matchedIndex = -1;
        if (_pendingLegacyCount > CoalesceLookupThreshold)
        {
            _legacyIndex ??= [];
            _legacyResourceSubMask ??= [];
            if (_legacyResourceSubMask.TryGetValue(ptr, out int priorMask) && (priorMask & ~granularity) == 0 &&
                _legacyIndex.TryGetValue((ptr, subresource), out int idx))
            {
                matchedIndex = idx;
                checkMatch = true;
            }
        }
        else
        {
            for (int i = _pendingLegacyCount - 1; i >= 0; i--)
            {
                ref var existing = ref _pendingLegacy[i];
                if (existing.Type == -1 || existing.Resource != ptr) continue;
                if (existing.Type != 0 || (existing.Subresource < 0) != (subresource < 0)) break;
                if (existing.Subresource == subresource)
                {
                    matchedIndex = i;
                    checkMatch = true;
                    break;
                }
            }
        }

        if (checkMatch && matchedIndex >= 0 && matchedIndex < _pendingLegacyCount)
        {
            ref var existing = ref _pendingLegacy[matchedIndex];
            if (existing.Type == 0 && existing.Resource == ptr && existing.Subresource == subresource && existing.After == before)
            {
                existing.After = after;
                BarriersCoalesced++;
                if (existing.Before == existing.After)
                {
                    existing.Type = -1;
                    _legacyIndex?.Remove((ptr, subresource));
                }
                if (!_batchBarriers) FlushQueuedBarriers();
                return;
            }
        }

        int index = _pendingLegacyCount;
        Grow(ref _pendingLegacy, index + 1);
        _pendingLegacy[index] = new() { Type = 0, Resource = ptr, Subresource = subresource, Before = before, After = after };
        _pendingLegacyCount = index + 1;
        if (_pendingLegacyCount > CoalesceLookupThreshold)
        {
            RebuildLegacyIndicesIfNeeded(index, ptr, subresource, granularity);
        }
        if (!_batchBarriers) FlushQueuedBarriers();
    }

    private void RebuildLegacyIndicesIfNeeded(int addedIndex, nint ptr, int subresource, int granularity)
    {
        _legacyIndex ??= [];
        _legacyResourceSubMask ??= [];
        if (_legacyResourceSubMask.Count == 0 && addedIndex > 0)
        {
            for (int i = 0; i < addedIndex; i++)
            {
                ref readonly var b = ref _pendingLegacy[i];
                if (b.Type == -1 || b.Resource == 0) continue;
                int g = b.Type == 0 ? (b.Subresource < 0 ? 1 : 2) : 4;
                _legacyResourceSubMask[b.Resource] = _legacyResourceSubMask.TryGetValue(b.Resource, out int m) ? m | g : g;
                if (b.Type == 0) _legacyIndex[(b.Resource, b.Subresource)] = i;
            }
        }
        _legacyResourceSubMask[ptr] = _legacyResourceSubMask.TryGetValue(ptr, out int cur) ? cur | granularity : granularity;
        if (granularity != 4) _legacyIndex[(ptr, subresource)] = addedIndex;
    }

    private void QueueEnhancedBuffer(EnhancedBuffer barrier)
    {
        nint ptr = barrier.Resource;
        int match = -1;
        if (_pendingEnhancedBufferCount > CoalesceLookupThreshold)
        {
            _enhancedBufferIndex ??= [];
            if (_enhancedBufferIndex.TryGetValue(ptr, out int idx)) match = idx;
        }
        else
        {
            for (int i = _pendingEnhancedBufferCount - 1; i >= 0; i--)
            {
                if (_pendingEnhancedBuffers[i].Resource == ptr)
                {
                    match = i;
                    break;
                }
            }
        }

        if (match >= 0)
        {
            ref var existing = ref _pendingEnhancedBuffers[match];
            if (existing.Scope.AccessAfter == barrier.Scope.AccessBefore &&
                (existing.Scope.SyncAfter == barrier.Scope.SyncBefore ||
                 existing.Scope.AccessAfter == EnhancedAccess.UnorderedAccess))
            {
                existing.Scope.SyncAfter = barrier.Scope.SyncAfter;
                existing.Scope.AccessAfter = barrier.Scope.AccessAfter;
                BarriersCoalesced++;
                if (!_batchBarriers) FlushQueuedBarriers();
                return;
            }
            // Enhanced Barriers forbid two entries for the same buffer in one Barrier call.
            FlushQueuedBarriers();
        }

        int index = _pendingEnhancedBufferCount;
        Grow(ref _pendingEnhancedBuffers, index + 1);
        _pendingEnhancedBuffers[index] = barrier;
        _pendingEnhancedBufferCount = index + 1;
        if (_pendingEnhancedBufferCount > CoalesceLookupThreshold)
        {
            _enhancedBufferIndex ??= [];
            if (_enhancedBufferIndex.Count == 0 && index > 0)
            {
                for (int i = 0; i < index; i++)
                    _enhancedBufferIndex[_pendingEnhancedBuffers[i].Resource] = i;
            }
            _enhancedBufferIndex[ptr] = index;
        }
        if (!_batchBarriers) FlushQueuedBarriers();
    }

    private void QueueEnhancedTexture(EnhancedTexture barrier)
    {
        nint ptr = barrier.Resource;
        int sub = barrier.IndexOrFirstMip == uint.MaxValue ? -1 : checked((int)barrier.IndexOrFirstMip);
        int granularity = sub < 0 ? 1 : 2;
        bool hasConflict = false;
        int match = -1;

        if (_pendingEnhancedTextureCount > CoalesceLookupThreshold)
        {
            _enhancedTextureIndex ??= [];
            _enhancedTextureGranularity ??= [];
            if (_enhancedTextureGranularity.TryGetValue(ptr, out int mask))
            {
                if ((mask & ~granularity) != 0) hasConflict = true;
                else if (_enhancedTextureIndex.TryGetValue((ptr, sub), out int idx)) match = idx;
            }
        }
        else
        {
            for (int i = _pendingEnhancedTextureCount - 1; i >= 0; i--)
            {
                ref readonly var existing = ref _pendingEnhancedTextures[i];
                if (existing.Resource != ptr) continue;
                int existingSub = existing.IndexOrFirstMip == uint.MaxValue ? -1 : (int)existing.IndexOrFirstMip;
                if ((existingSub < 0) != (sub < 0))
                {
                    hasConflict = true;
                    break;
                }
                if (existingSub == sub)
                {
                    match = i;
                    break;
                }
            }
        }

        if (hasConflict)
        {
            FlushQueuedBarriers();
        }
        else if (match >= 0)
        {
            ref var existing = ref _pendingEnhancedTextures[match];
            if (barrier.Flags == 0 &&
                existing.LayoutAfter == barrier.LayoutBefore &&
                existing.Scope.AccessAfter == barrier.Scope.AccessBefore &&
                (existing.Scope.SyncAfter == barrier.Scope.SyncBefore ||
                 existing.Scope.AccessAfter == EnhancedAccess.UnorderedAccess))
            {
                existing.Scope.SyncAfter = barrier.Scope.SyncAfter;
                existing.Scope.AccessAfter = barrier.Scope.AccessAfter;
                existing.LayoutAfter = barrier.LayoutAfter;
                BarriersCoalesced++;
                if (!_batchBarriers) FlushQueuedBarriers();
                return;
            }
            // Enhanced Barriers forbid overlapping subresources in a single Barrier call.
            FlushQueuedBarriers();
        }

        int index = _pendingEnhancedTextureCount;
        Grow(ref _pendingEnhancedTextures, index + 1);
        _pendingEnhancedTextures[index] = barrier;
        _pendingEnhancedTextureCount = index + 1;
        if (_pendingEnhancedTextureCount > CoalesceLookupThreshold)
        {
            _enhancedTextureIndex ??= [];
            _enhancedTextureGranularity ??= [];
            if (_enhancedTextureIndex.Count == 0 && index > 0)
            {
                for (int i = 0; i < index; i++)
                {
                    ref readonly var b = ref _pendingEnhancedTextures[i];
                    int s = b.IndexOrFirstMip == uint.MaxValue ? -1 : (int)b.IndexOrFirstMip;
                    int g = s < 0 ? 1 : 2;
                    _enhancedTextureGranularity[b.Resource] =
                        _enhancedTextureGranularity.TryGetValue(b.Resource, out int m) ? m | g : g;
                    _enhancedTextureIndex[(b.Resource, s)] = i;
                }
            }
            _enhancedTextureGranularity[ptr] =
                _enhancedTextureGranularity.TryGetValue(ptr, out int cur) ? cur | granularity : granularity;
            _enhancedTextureIndex[(ptr, sub)] = index;
        }
        if (!_batchBarriers) FlushQueuedBarriers();
    }

    private void FlushBarriers(bool commitPromotions = true)
    {
        if (commitPromotions) CommitPendingPromotions();
        else DiscardPendingPromotions();
        FlushQueuedBarriers();
    }

    private void FlushQueuedBarriers()
    {
        if (EnhancedBarriersEnabled)
        {
            int bufCount = _pendingEnhancedBufferCount;
            int texCount = _pendingEnhancedTextureCount;
            if (bufCount == 0 && texCount == 0) return;
            EnhancedGroup* groups = stackalloc EnhancedGroup[2];
            int groupCount = 0;
            fixed (EnhancedTexture* texPtr = _pendingEnhancedTextures)
            fixed (EnhancedBuffer* bufPtr = _pendingEnhancedBuffers)
            {
                if (texCount > 0)
                    groups[groupCount++] = new EnhancedGroup { Type = 1, Count = (uint)texCount, Barriers = texPtr };
                if (bufCount > 0)
                    groups[groupCount++] = new EnhancedGroup { Type = 2, Count = (uint)bufCount, Barriers = bufPtr };
                nint commands = EnhancedList();
                ((delegate* unmanaged[Stdcall]<nint, uint, EnhancedGroup*, void>)V(commands)[80])
                    (commands, (uint)groupCount, groups);
            }
            EnhancedBarrierCount += bufCount + texCount;
            EnhancedBarrierGroups++;
            _pendingEnhancedBufferCount = 0;
            _enhancedBufferIndex?.Clear();
            _pendingEnhancedTextureCount = 0;
            _enhancedTextureIndex?.Clear();
            _enhancedTextureGranularity?.Clear();
            return;
        }

        int count = _pendingLegacyCount;
        if (count == 0) return;
        int write = 0;
        for (int i = 0; i < count; i++)
        {
            if (_pendingLegacy[i].Type == -1) continue;
            if (write != i) _pendingLegacy[write] = _pendingLegacy[i];
            write++;
        }
        _pendingLegacyCount = 0;
        _legacyIndex?.Clear();
        _legacyResourceSubMask?.Clear();
        if (write == 0) return;
        fixed (Barrier* ptr = _pendingLegacy)
        {
            nint list = List;
            ((delegate* unmanaged[Stdcall]<nint, uint, Barrier*, void>)V(list)[26])(list, (uint)write, ptr);
        }
        LegacyBarrierCount += write;
        LegacyBarrierGroups++;
    }
}
