using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services.Vulkan;

// Owned by a single device's recording lane. Reuse the reverse links when
// a new draw replaces a resource in the same slots. No handle survives Clear.
internal sealed class VulkanBindingIndex<THandle, TSlot>
    where THandle : notnull
    where TSlot : notnull
{
    private readonly Dictionary<THandle, HashSet<TSlot>> _active = new();
    private readonly Stack<HashSet<TSlot>> _unused = new();

    internal void Track(THandle handle, TSlot slot)
    {
        ref var links = ref CollectionsMarshal.GetValueRefOrAddDefault(_active, handle, out _);
        links ??= _unused.TryPop(out var spare) ? spare : new();
        links.Add(slot);
    }

    internal void Untrack(THandle handle, TSlot slot)
    {
        if (!_active.TryGetValue(handle, out var links) || !links.Remove(slot) || links.Count != 0) return;
        _active.Remove(handle);
        _unused.Push(links);
    }

    internal bool TryGetValue(THandle handle, [NotNullWhen(true)] out HashSet<TSlot>? slots) =>
        _active.TryGetValue(handle, out slots);

    // Destruction detaches the set. Its caller can enumerate it even if
    // unbinding the resource changes this index during the enumeration.
    internal bool Remove(THandle handle, [NotNullWhen(true)] out HashSet<TSlot>? slots) =>
        _active.Remove(handle, out slots);

    internal void Clear()
    {
        if (_active.Count == 0) return;
        foreach (var links in _active.Values)
        {
            links.Clear();
            _unused.Push(links);
        }
        _active.Clear();
    }
}
