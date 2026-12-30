using System;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal void ConfigureMemoryHistory(int capacity) => _context.MemoryAllocator.ConfigureHistory(capacity);

    internal VulkanMemoryEvent[] CaptureMemoryHistory() => _context.MemoryAllocator.CaptureHistory();

    internal VulkanHeapAllocationMetrics[] QueryHeapMetrics()
    {
        if (_disposed) return [];
        uint count = Math.Min(_context.MemoryProperties.MemoryHeapCount, 16u);
        var heaps = new VulkanHeapAllocationMetrics[count];
        for (uint i = 0; i < count; i++)
            heaps[i] = _context.MemoryAllocator.QueryHeapMetrics(i);
        return heaps;
    }
}
