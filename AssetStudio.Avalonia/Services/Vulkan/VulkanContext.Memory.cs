using System;
using System.Linq;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanContext
{
    internal uint FindMemoryType(uint typeFilter, uint requiredProperties, uint preferredProperties = 0)
    {
        uint count = _memoryProperties.MemoryTypeCount;
        if (preferredProperties != 0)
        {
            uint wanted = requiredProperties | preferredProperties;
            for (uint i = 0; i < count; i++)
            {
                if ((typeFilter & (1u << (int)i)) != 0 &&
                    (_memoryProperties.MemoryTypes[(int)i].PropertyFlags & wanted) == wanted)
                {
                    return i;
                }
            }
        }

        for (uint i = 0; i < count; i++)
        {
            if ((typeFilter & (1u << (int)i)) != 0 &&
                (_memoryProperties.MemoryTypes[(int)i].PropertyFlags & requiredProperties) == requiredProperties)
            {
                return i;
            }
        }

        throw new InvalidOperationException(
            $"No Vulkan memory type matched filter=0x{typeFilter:X} requiredProperties=0x{requiredProperties:X}.");
    }

    internal bool QueryFormatFeatures(uint vkFormat, out VkFormatProperties props)
    {
        VkFormatProperties fp = default;
        _inst.GetPhysicalDeviceFormatProperties(_physicalDevice, vkFormat, &fp);
        props = fp;
        return fp.OptimalTilingFeatures != 0 || fp.LinearTilingFeatures != 0 || fp.BufferFeatures != 0;
    }

    internal void CreateBuffer(ulong size, uint usage, uint requiredMemoryProperties, out ulong buffer, out ulong memory, uint preferredMemoryProperties = 0)
    {
        var createInfo = new VkBufferCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = Math.Max(4UL, size),
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE
        };

        ulong buf = 0;
        CheckResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer");

        ulong mem = 0;
        try
        {
            VkMemoryRequirements req = default;
            _dev.GetBufferMemoryRequirements(_device, buf, &req);

            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = req.Size,
                MemoryTypeIndex = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties)
            };
            CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Buffer)");
            CheckResult(_dev.BindBufferMemory(_device, buf, mem, 0), "vkBindBufferMemory");
        }
        catch
        {
            if (mem != 0) _dev.FreeMemory(_device, mem, null);
            _dev.DestroyBuffer(_device, buf, null);
            throw;
        }

        buffer = buf;
        memory = mem;
    }

    internal void CreateBufferSuballocated(
        ulong size,
        uint usage,
        uint requiredMemoryProperties,
        out ulong buffer,
        out VulkanMemoryAllocation allocation,
        uint preferredMemoryProperties = 0)
    {
        var createInfo = new VkBufferCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = Math.Max(4UL, size),
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE
        };

        ulong buf = 0;
        CheckResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(Suballoc)");

        VulkanMemoryAllocation alloc = default;
        try
        {
            VkMemoryRequirements req = default;
            _dev.GetBufferMemoryRequirements(_device, buf, &req);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
            bool hostVisible = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            alloc = _memoryAllocator.Allocate(req.Size, req.Alignment, memType, hostVisible);
            CheckResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(Suballoc)");
        }
        catch
        {
            if (alloc.IsValid) _memoryAllocator.Free(alloc);
            _dev.DestroyBuffer(_device, buf, null);
            throw;
        }

        buffer = buf;
        allocation = alloc;
    }

    internal void CreateImageSuballocated(
        in VkImageCreateInfo createInfo,
        uint requiredMemoryProperties,
        out ulong image,
        out VulkanMemoryAllocation allocation)
    {
        VkImageCreateInfo copy = createInfo;
        ulong img = 0;
        CheckResult(_dev.CreateImage(_device, &copy, null, &img), "vkCreateImage(Suballoc)");

        VulkanMemoryAllocation alloc = default;
        try
        {
            VkMemoryRequirements req = default;
            _dev.GetImageMemoryRequirements(_device, img, &req);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties);
            bool hostVisible = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            alloc = _memoryAllocator.Allocate(req.Size, req.Alignment, memType, hostVisible);
            CheckResult(_dev.BindImageMemory(_device, img, alloc.Memory, alloc.Offset), "vkBindImageMemory(Suballoc)");
        }
        catch
        {
            if (alloc.IsValid) _memoryAllocator.Free(alloc);
            _dev.DestroyImage(_device, img, null);
            throw;
        }

        image = img;
        allocation = alloc;
    }

    internal void FreeSuballocation(VulkanMemoryAllocation allocation) => _memoryAllocator.Free(allocation);

    internal void CreateImage(in VkImageCreateInfo createInfo, uint requiredMemoryProperties, out ulong image, out ulong memory)
    {
        VkImageCreateInfo copy = createInfo;
        ulong img = 0;
        CheckResult(_dev.CreateImage(_device, &copy, null, &img), "vkCreateImage");

        ulong mem = 0;
        try
        {
            VkMemoryRequirements req = default;
            _dev.GetImageMemoryRequirements(_device, img, &req);

            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = req.Size,
                MemoryTypeIndex = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties)
            };
            CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Image)");
            CheckResult(_dev.BindImageMemory(_device, img, mem, 0), "vkBindImageMemory");
        }
        catch
        {
            if (mem != 0) _dev.FreeMemory(_device, mem, null);
            _dev.DestroyImage(_device, img, null);
            throw;
        }

        image = img;
        memory = mem;
    }

    internal ulong CreateShaderModule(ReadOnlySpan<byte> spirvBytes)
    {
        if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
        {
            throw new ArgumentException($"Invalid SPIR-V bytecode length ({spirvBytes.Length} bytes; must be >= 20 and multiple of 4).", nameof(spirvBytes));
        }

        uint magic = MemoryMarshal.Read<uint>(spirvBytes);
        if (magic != 0x07230203u)
        {
            throw new InvalidOperationException($"Invalid SPIR-V magic 0x{magic:X8} (expected 0x07230203).");
        }

        int wordCount = spirvBytes.Length / 4;
        fixed (byte* pRaw = spirvBytes)
        {
            if (((nuint)pRaw & 3u) == 0)
            {
                var info = new VkShaderModuleCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                    CodeSize = (nuint)spirvBytes.Length,
                    PCode = (uint*)pRaw
                };
                ulong module = 0;
                CheckResult(_dev.CreateShaderModule(_device, &info, null, &module), "vkCreateShaderModule");
                return module;
            }
        }

        uint[] words = BigArrayPool<uint>.Shared.Rent(wordCount);
        try
        {
            MemoryMarshal.Cast<byte, uint>(spirvBytes).CopyTo(words.AsSpan(0, wordCount));
            fixed (uint* pCode = words)
            {
                var info = new VkShaderModuleCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                    CodeSize = (nuint)spirvBytes.Length,
                    PCode = pCode
                };
                ulong module = 0;
                CheckResult(_dev.CreateShaderModule(_device, &info, null, &module), "vkCreateShaderModule");
                return module;
            }
        }
        finally
        {
            BigArrayPool<uint>.Shared.Return(words);
        }
    }

    internal void DestroyShaderModule(ulong module)
    {
        if (module != 0 && _device != 0)
        {
            _dev.DestroyShaderModule(_device, module, null);
        }
    }

    internal void WriteHostMemory(ulong memory, ReadOnlySpan<byte> data, ulong offset = 0)
    {
        if (data.IsEmpty)
        {
            return;
        }
        void* mapped = null;
        CheckResult(_dev.MapMemory(_device, memory, offset, (ulong)data.Length, 0, &mapped), "vkMapMemory(Write)");
        try
        {
            data.CopyTo(new Span<byte>(mapped, data.Length));
        }
        finally
        {
            _dev.UnmapMemory(_device, memory);
        }
    }

    internal void ReadHostMemory(ulong memory, Span<byte> destination, ulong offset = 0)
    {
        if (destination.IsEmpty)
        {
            return;
        }
        void* mapped = null;
        CheckResult(_dev.MapMemory(_device, memory, offset, (ulong)destination.Length, 0, &mapped), "vkMapMemory(Read)");
        try
        {
            new ReadOnlySpan<byte>(mapped, destination.Length).CopyTo(destination);
        }
        finally
        {
            _dev.UnmapMemory(_device, memory);
        }
    }
}
