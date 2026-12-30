using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe class VulkanTexelBufferViewCache(
    VulkanContext context,
    ulong minTexelBufferOffsetAlignment,
    Func<ulong, bool>? isBatchSeqInUse = null,
    Action<ulong, ulong>? onViewInvalidated = null) : IDisposable
{
    private readonly record struct BufferViewKey(ulong Buffer, uint VkFormat, ulong Offset, ulong Range);

    private sealed class BufferViewEntry(ulong view)
    {
        internal ulong View { get; } = view;
        internal ulong LastUsedBatchSeq { get; set; }
    }

    private readonly record struct RetiredBufferView(ulong View, ulong LastUsedBatchSeq);

    private readonly Dictionary<BufferViewKey, BufferViewEntry> _views = new();
    private readonly Dictionary<ulong, List<BufferViewKey>> _keysByBuffer = new();
    private readonly List<RetiredBufferView> _retired = new();
    private readonly ulong _minTexelAlign = Math.Max(1UL, minTexelBufferOffsetAlignment);
    private bool _disposed;

    internal int CachedCount => _views.Count;
    internal int RetiredCount => _retired.Count;

    internal ulong GetOrCreate(ulong buffer, uint vkFormat, ulong offset, ulong range, ulong activeBatchSeq)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer == 0)
        {
            throw new ArgumentException("Cannot create a Vulkan buffer view for a null buffer handle.", nameof(buffer));
        }
        if ((offset % _minTexelAlign) != 0UL)
        {
            throw new InvalidOperationException(
                $"Vulkan texel buffer view offset {offset} is not aligned to minTexelBufferOffsetAlignment ({_minTexelAlign}).");
        }

        ulong effectiveRange = range == 0UL ? VK_WHOLE_SIZE : range;
        var key = new BufferViewKey(buffer, vkFormat, offset, effectiveRange);
        if (_views.TryGetValue(key, out var existing))
        {
            existing.LastUsedBatchSeq = Math.Max(existing.LastUsedBatchSeq, activeBatchSeq);
            return existing.View;
        }

        var createInfo = new VkBufferViewCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO,
            Buffer = buffer,
            Format = vkFormat,
            Offset = offset,
            Range = effectiveRange
        };
        ulong view = 0;
        CheckResult(context.Api.CreateBufferView(context.Device, &createInfo, null, &view), "vkCreateBufferView");

        _views[key] = new BufferViewEntry(view) { LastUsedBatchSeq = activeBatchSeq };
        if (!_keysByBuffer.TryGetValue(buffer, out var keys))
        {
            keys = new List<BufferViewKey>(1);
            _keysByBuffer[buffer] = keys;
        }
        keys.Add(key);
        return view;
    }

    internal void RecordUse(ulong buffer, uint vkFormat, ulong offset, ulong range, ulong batchSeq)
    {
        ulong effectiveRange = range == 0UL ? VK_WHOLE_SIZE : range;
        var key = new BufferViewKey(buffer, vkFormat, offset, effectiveRange);
        if (_views.TryGetValue(key, out var existing))
        {
            existing.LastUsedBatchSeq = Math.Max(existing.LastUsedBatchSeq, batchSeq);
        }
    }

    private bool IsSequenceInUse(ulong sequence) =>
        sequence != 0UL && ((isBatchSeqInUse != null && isBatchSeqInUse(sequence)) || context.IsTimelineSequenceInFlight(sequence));

    internal void InvalidateBuffer(ulong buffer, ulong fallbackBatchSeq = 0UL)
    {
        if (_disposed || buffer == 0 || !_keysByBuffer.Remove(buffer, out var keys))
        {
            return;
        }
        for (int i = 0; i < keys.Count; i++)
        {
            if (_views.Remove(keys[i], out var entry))
            {
                ulong retireSeq = Math.Max(entry.LastUsedBatchSeq, fallbackBatchSeq);
                onViewInvalidated?.Invoke(entry.View, retireSeq);
                if (!IsSequenceInUse(retireSeq))
                {
                    context.Api.DestroyBufferView(context.Device, entry.View, null);
                }
                else
                {
                    _retired.Add(new RetiredBufferView(entry.View, retireSeq));
                }
            }
        }
    }

    internal void Drain(bool forceAll)
    {
        if (_retired.Count == 0)
        {
            return;
        }
        int write = 0;
        for (int i = 0; i < _retired.Count; i++)
        {
            var entry = _retired[i];
            if (!forceAll && IsSequenceInUse(entry.LastUsedBatchSeq))
            {
                _retired[write++] = entry;
            }
            else if (entry.View != 0)
            {
                context.Api.DestroyBufferView(context.Device, entry.View, null);
            }
        }
        if (write < _retired.Count)
        {
            _retired.RemoveRange(write, _retired.Count - write);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var entry in _views.Values)
        {
            if (entry.View != 0)
            {
                context.Api.DestroyBufferView(context.Device, entry.View, null);
            }
        }
        _views.Clear();
        _keysByBuffer.Clear();
        for (int i = 0; i < _retired.Count; i++)
        {
            if (_retired[i].View != 0)
            {
                context.Api.DestroyBufferView(context.Device, _retired[i].View, null);
            }
        }
        _retired.Clear();
    }
}
