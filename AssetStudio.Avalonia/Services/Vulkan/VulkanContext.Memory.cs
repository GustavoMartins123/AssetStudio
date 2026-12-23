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

    internal GpuMemoryBudgetInfo QueryMemoryBudget()
    {
        VkPhysicalDeviceMemoryProperties memProps = _memoryProperties;
        VkPhysicalDeviceMemoryBudgetPropertiesEXT budgetProps = default;
        bool hasBudget = false;

        if (Capabilities.SupportsMemoryBudget && _inst.GetPhysicalDeviceMemoryProperties2 != null && _physicalDevice != 0)
        {
            budgetProps = new VkPhysicalDeviceMemoryBudgetPropertiesEXT
            {
                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_BUDGET_PROPERTIES_EXT
            };
            var props2 = new VkPhysicalDeviceMemoryProperties2
            {
                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PROPERTIES_2,
                PNext = &budgetProps
            };
            _inst.GetPhysicalDeviceMemoryProperties2(_physicalDevice, &props2);
            memProps = props2.MemoryProperties;
            hasBudget = true;
        }

        uint heapCount = Math.Min(memProps.MemoryHeapCount, 16u);
        uint typeCount = Math.Min(memProps.MemoryTypeCount, 32u);

        ulong localBudget = 0UL;
        ulong localUsage = 0UL;
        ulong dedicatedVideoMemory = 0UL;
        ulong nonLocalBudget = 0UL;
        ulong nonLocalUsage = 0UL;
        ulong sharedSystemMemory = 0UL;
        ulong deviceLocalHostVisibleSize = 0UL;
        ulong deviceLocalHostVisibleUsage = 0UL;

        bool isUnified = Capabilities.IsUnifiedMemory;
        bool isSoftware = Capabilities.MemoryArchitecture == GpuMemoryArchitecture.Software;

        for (uint heapIdx = 0; heapIdx < heapCount; heapIdx++)
        {
            var heap = memProps.MemoryHeaps[(int)heapIdx];
            bool isDeviceLocalHeap = (heap.Flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT) != 0;
            bool heapHasHostVisibleType = false;
            for (uint typeIdx = 0; typeIdx < typeCount; typeIdx++)
            {
                var memType = memProps.MemoryTypes[(int)typeIdx];
                if (memType.HeapIndex == heapIdx && (memType.PropertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0)
                {
                    heapHasHostVisibleType = true;
                    break;
                }
            }

            ulong heapBudget = hasBudget ? budgetProps.HeapBudget[(int)heapIdx] : 0UL;
            ulong heapUsage = hasBudget ? budgetProps.HeapUsage[(int)heapIdx] : 0UL;

            // Classify each heap index strictly once so shared/ReBAR heaps are never double-counted.
            if (isDeviceLocalHeap)
            {
                localBudget = SaturatingAddU64(localBudget, heapBudget);
                localUsage = SaturatingAddU64(localUsage, heapUsage);

                if (heapHasHostVisibleType && (isUnified || isSoftware))
                {
                    deviceLocalHostVisibleSize = SaturatingAddU64(deviceLocalHostVisibleSize, heap.Size);
                    deviceLocalHostVisibleUsage = SaturatingAddU64(deviceLocalHostVisibleUsage, heapUsage);
                }
                else
                {
                    dedicatedVideoMemory = SaturatingAddU64(dedicatedVideoMemory, heap.Size);
                }
            }
            else
            {
                nonLocalBudget = SaturatingAddU64(nonLocalBudget, heapBudget);
                nonLocalUsage = SaturatingAddU64(nonLocalUsage, heapUsage);
                sharedSystemMemory = SaturatingAddU64(sharedSystemMemory, heap.Size);
            }
        }

        ulong systemRamOverlap = 0UL;
        if (isUnified || isSoftware)
        {
            sharedSystemMemory = SaturatingAddU64(sharedSystemMemory, deviceLocalHostVisibleSize);
            systemRamOverlap = deviceLocalHostVisibleUsage;
            if (isSoftware)
            {
                dedicatedVideoMemory = 0UL;
            }
        }

        long adapterLuid = ZeroCopyCapabilities.DeviceLuidValid ? ZeroCopyCapabilities.DeviceLuid : 0L;
        return new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.Vulkan,
            BackendName: $"Vulkan {Capabilities.ApiMajor}.{Capabilities.ApiMinor}",
            AdapterName: Capabilities.DeviceName,
            AdapterLuid: adapterLuid,
            Architecture: Capabilities.MemoryArchitecture,
            BudgetQuerySupported: hasBudget,
            BudgetSource: hasBudget ? "VK_EXT_memory_budget" : "VkPhysicalDeviceMemoryProperties",
            LocalBudgetBytes: ClampU64ToI64(localBudget),
            LocalUsageBytes: ClampU64ToI64(localUsage),
            DedicatedVideoMemoryBytes: ClampU64ToI64(dedicatedVideoMemory),
            NonLocalBudgetBytes: ClampU64ToI64(nonLocalBudget),
            NonLocalUsageBytes: ClampU64ToI64(nonLocalUsage),
            SharedSystemMemoryBytes: ClampU64ToI64(sharedSystemMemory),
            SystemRamOverlapBytes: ClampU64ToI64(systemRamOverlap),
            CapturedUtc: DateTimeOffset.UtcNow);
    }

    private static ulong SaturatingAddU64(ulong a, ulong b) =>
        ulong.MaxValue - a < b ? ulong.MaxValue : a + b;

    private static long ClampU64ToI64(ulong value) =>
        value > (ulong)long.MaxValue ? long.MaxValue : (long)value;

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
        uint memType = 0;
        ulong allocSize = 0;
        try
        {
            QueryBufferMemoryRequirements(buf, out var req, out bool requiresDedicated);
            memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
            allocSize = req.Size;
            var dedicatedInfo = new VkMemoryDedicatedAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Buffer = buf
            };
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = requiresDedicated ? &dedicatedInfo : null,
                AllocationSize = req.Size,
                MemoryTypeIndex = memType
            };
            _ = _memoryAllocator.AllocateRawMemoryWithRecovery(&allocInfo, req.Size, out mem);
            _memoryAllocator.RegisterExternalAllocation(mem, allocSize, memType);
            CheckResult(_dev.BindBufferMemory(_device, buf, mem, 0), "vkBindBufferMemory");
        }
        catch
        {
            if (mem != 0)
            {
                _memoryAllocator.UnregisterExternalAllocation(mem);
                _dev.FreeMemory(_device, mem, null);
            }
            _dev.DestroyBuffer(_device, buf, null);
            throw;
        }

        buffer = buf;
        memory = mem;
    }

    internal void CreateBufferDedicated(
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
        CheckResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(Dedicated)");

        VulkanMemoryAllocation alloc = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out var req, out bool requiresOrPrefersDedicated);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
            bool mapMemory = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            alloc = _memoryAllocator.AllocateDedicated(req.Size, memType, mapMemory, dedicatedBuffer: requiresOrPrefersDedicated ? buf : 0UL);
            CheckResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(Dedicated)");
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
            QueryBufferMemoryRequirements(buf, out var req, out bool prefersDedicated);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
            bool mapMemory = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            ulong align = Math.Max(1UL, req.Alignment);
            if ((usage & VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT) != 0)
            {
                align = Math.Max(align, _memoryAllocator.MinUniformBufferOffsetAlignment);
            }
            if ((usage & VK_BUFFER_USAGE_STORAGE_BUFFER_BIT) != 0)
            {
                align = Math.Max(align, _memoryAllocator.MinStorageBufferOffsetAlignment);
            }
            alloc = _memoryAllocator.Allocate(
                req.Size,
                align,
                memType,
                mapMemory: mapMemory,
                isOptimalImage: false,
                forceDedicated: prefersDedicated,
                dedicatedBuffer: prefersDedicated ? buf : 0UL);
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
            QueryImageMemoryRequirements(img, out var req, out bool prefersDedicated);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties);
            bool mapMemory = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            bool isOptimal = copy.Tiling == VK_IMAGE_TILING_OPTIMAL;
            alloc = _memoryAllocator.Allocate(
                req.Size,
                req.Alignment,
                memType,
                mapMemory: mapMemory,
                isOptimalImage: isOptimal,
                forceDedicated: prefersDedicated,
                dedicatedImage: prefersDedicated ? img : 0UL);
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

    private void QueryBufferMemoryRequirements(ulong buffer, out VkMemoryRequirements req, out bool prefersDedicated)
    {
        prefersDedicated = false;
        if (_dev.GetBufferMemoryRequirements2 != null)
        {
            var dedicatedReq = new VkMemoryDedicatedRequirements
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS
            };
            var reqInfo = new VkBufferMemoryRequirementsInfo2
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_REQUIREMENTS_INFO_2,
                Buffer = buffer
            };
            var req2 = new VkMemoryRequirements2
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2,
                PNext = &dedicatedReq
            };
            _dev.GetBufferMemoryRequirements2(_device, &reqInfo, &req2);
            req = req2.MemoryRequirements;
            prefersDedicated = dedicatedReq.RequiresDedicatedAllocation != 0 || dedicatedReq.PrefersDedicatedAllocation != 0;
            return;
        }

        VkMemoryRequirements plain = default;
        _dev.GetBufferMemoryRequirements(_device, buffer, &plain);
        req = plain;
    }

    private void QueryImageMemoryRequirements(ulong image, out VkMemoryRequirements req, out bool prefersDedicated)
    {
        prefersDedicated = false;
        if (_dev.GetImageMemoryRequirements2 != null)
        {
            var dedicatedReq = new VkMemoryDedicatedRequirements
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS
            };
            var reqInfo = new VkImageMemoryRequirementsInfo2
            {
                SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_REQUIREMENTS_INFO_2,
                Image = image
            };
            var req2 = new VkMemoryRequirements2
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2,
                PNext = &dedicatedReq
            };
            _dev.GetImageMemoryRequirements2(_device, &reqInfo, &req2);
            req = req2.MemoryRequirements;
            prefersDedicated = dedicatedReq.RequiresDedicatedAllocation != 0 || dedicatedReq.PrefersDedicatedAllocation != 0;
            return;
        }

        VkMemoryRequirements plain = default;
        _dev.GetImageMemoryRequirements(_device, image, &plain);
        req = plain;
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
            QueryImageMemoryRequirements(img, out var req, out bool prefersDedicated);
            uint memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties);
            var dedicatedInfo = new VkMemoryDedicatedAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Image = img
            };
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = prefersDedicated ? &dedicatedInfo : null,
                AllocationSize = req.Size,
                MemoryTypeIndex = memType
            };
            _ = _memoryAllocator.AllocateRawMemoryWithRecovery(&allocInfo, req.Size, out mem);
            _memoryAllocator.RegisterExternalAllocation(mem, req.Size, memType);
            CheckResult(_dev.BindImageMemory(_device, img, mem, 0), "vkBindImageMemory");
        }
        catch
        {
            if (mem != 0)
            {
                _memoryAllocator.UnregisterExternalAllocation(mem);
                _dev.FreeMemory(_device, mem, null);
            }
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
