using System;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Owns a single persistently mapped staging buffer. Resize only after the previous copy completed.</summary>
internal sealed unsafe class VulkanReadbackBuffer
{
    internal ulong Buffer { get; private set; }
    private ulong _memory;
    internal void* Mapped { get; private set; }
    internal int Capacity { get; private set; }

    internal void EnsureCapacity(VulkanContext context, int bytes, string operation)
    {
        if (Capacity >= bytes) return;
        context.CreateBuffer((ulong)bytes, VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buffer, out ulong memory, preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
        void* mapped = null;
        try
        {
            CheckResult(context.Api.MapMemory(context.Device, memory, 0, Math.Max(4UL, (ulong)bytes), 0, &mapped), operation);
            if (mapped == null)
            {
                context.Api.UnmapMemory(context.Device, memory);
                throw new InvalidOperationException($"Vulkan {operation} returned a null pointer.");
            }
        }
        catch
        {
            context.Api.DestroyBuffer(context.Device, buffer, null);
            context.Api.FreeMemory(context.Device, memory, null);
            throw;
        }
        Release(context);
        Buffer = buffer;
        _memory = memory;
        Mapped = mapped;
        Capacity = bytes;
    }

    internal void Release(VulkanContext context)
    {
        if (Mapped != null) context.Api.UnmapMemory(context.Device, _memory);
        if (Buffer != 0) context.Api.DestroyBuffer(context.Device, Buffer, null);
        if (_memory != 0) context.Api.FreeMemory(context.Device, _memory, null);
        Buffer = _memory = 0;
        Mapped = null;
        Capacity = 0;
    }
}
