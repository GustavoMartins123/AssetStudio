using System;
using System.Linq;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum VulkanMemoryDomain : byte
{
    DeviceLocal = 0,
    HostUpload = 1,
    BarDynamic = 2,
    HostCachedReadback = 3
}

internal readonly record struct VulkanHeapBudgetSnapshot(
    uint HeapIndex,
    ulong Size,
    ulong Usage,
    ulong Budget,
    bool IsDeviceLocal,
    bool IsHostVisible,
    bool BudgetQuerySupported)
{
    internal ulong EffectiveLimit => BudgetQuerySupported ? Math.Min(Size, Budget) : Size;
    internal ulong AvailableBytes => EffectiveLimit > Usage ? EffectiveLimit - Usage : 0UL;

    internal VulkanHeapBudgetSnapshot AccountForLavapipeHostMemory(bool lavapipe, ulong tracked)
    {
        // Lavapipe on Windows reports free and used system RAM as complementary
        // heap counters. Subtracting system usage again can deny the first buffer.
        if (!lavapipe || !BudgetQuerySupported || !IsHostVisible || Usage > Size || Budget != Size - Usage)
            return this;
        ulong headroom = Math.Min(Budget, Size - Math.Min(tracked, Size));
        return this with { Usage = tracked, Budget = tracked + headroom };
    }
}

internal sealed unsafe partial class VulkanContext
{
    private const uint DisallowedAmdUncachedFlags =
        VK_MEMORY_PROPERTY_DEVICE_COHERENT_BIT_AMD | VK_MEMORY_PROPERTY_DEVICE_UNCACHED_BIT_AMD;
    private const long HeapBudgetCacheRefreshMs = 250L;
    private readonly object _heapBudgetCacheLock = new();
    private readonly VulkanHeapBudgetSnapshot[] _cachedHeapBudgets = new VulkanHeapBudgetSnapshot[16];
    private readonly ulong[] _cachedHeapTrackedBaseline = new ulong[16];
    private uint _cachedHeapBudgetCount;
    private long _cachedHeapBudgetTickMs = long.MinValue;

    private bool UsesLavapipeHostMemory => OperatingSystem.IsWindows() &&
        Capabilities.DeviceType == VK_PHYSICAL_DEVICE_TYPE_CPU && Capabilities.IsSoftwareRenderer &&
        Capabilities.DeviceName.StartsWith("llvmpipe", StringComparison.OrdinalIgnoreCase);

    internal void InvalidateHeapBudgetCache()
    {
        lock (_heapBudgetCacheLock)
        {
            _cachedHeapBudgetTickMs = long.MinValue;
        }
    }

    internal uint FindMemoryType(uint typeFilter, uint requiredProperties, uint preferredProperties = 0)
    {
        uint count = Math.Min(_memoryProperties.MemoryTypeCount, 32u);

        if (preferredProperties != 0)
        {
            uint wanted = requiredProperties | preferredProperties;
            for (uint i = 0; i < count; i++)
            {
                if ((typeFilter & (1u << (int)i)) == 0) continue;
                uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                if ((flags & DisallowedAmdUncachedFlags) == 0 && (flags & wanted) == wanted)
                {
                    return i;
                }
            }
        }

        for (uint i = 0; i < count; i++)
        {
            if ((typeFilter & (1u << (int)i)) == 0) continue;
            uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
            if ((flags & DisallowedAmdUncachedFlags) == 0 && (flags & requiredProperties) == requiredProperties)
            {
                return i;
            }
        }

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

    internal VulkanHeapBudgetSnapshot GetHeapBudget(uint heapIndex)
    {
        lock (_heapBudgetCacheLock)
        {
            long now = Environment.TickCount64;
            if (_cachedHeapBudgetTickMs == long.MinValue || now - _cachedHeapBudgetTickMs >= HeapBudgetCacheRefreshMs)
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

                PopulateHeapBudgetCacheLocked(in memProps, in budgetProps, hasBudget, now);
            }

            if (heapIndex >= _cachedHeapBudgetCount)
            {
                return default;
            }

            var cached = _cachedHeapBudgets[heapIndex];
            ulong trackedNow = _memoryAllocator.GetTrackedHeapUsageBytes(heapIndex);
            ulong baseTracked = _cachedHeapTrackedBaseline[heapIndex];
            ulong adjustedUsage;
            if (trackedNow >= baseTracked)
            {
                adjustedUsage = SaturatingAddU64(cached.Usage, trackedNow - baseTracked);
            }
            else
            {
                ulong freed = baseTracked - trackedNow;
                adjustedUsage = cached.Usage > freed ? cached.Usage - freed : 0UL;
            }

            return cached with { Usage = adjustedUsage };
        }
    }

    private void PopulateHeapBudgetCacheLocked(
        in VkPhysicalDeviceMemoryProperties memProps,
        in VkPhysicalDeviceMemoryBudgetPropertiesEXT budgetProps,
        bool hasBudget,
        long nowMs)
    {
        uint heapCount = Math.Min(memProps.MemoryHeapCount, 16u);
        uint typeCount = Math.Min(memProps.MemoryTypeCount, 32u);
        for (uint h = 0u; h < heapCount; h++)
        {
            var heap = memProps.MemoryHeaps[(int)h];
            bool isDeviceLocal = (heap.Flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT) != 0;
            bool isHostVisible = false;
            for (uint t = 0u; t < typeCount; t++)
            {
                var mt = memProps.MemoryTypes[(int)t];
                if (mt.HeapIndex == h && (mt.PropertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0)
                {
                    isHostVisible = true;
                    break;
                }
            }

            ulong tracked = _memoryAllocator.GetTrackedHeapUsageBytes(h);
            ulong usage = hasBudget ? budgetProps.HeapUsage[(int)h] : tracked;
            _cachedHeapTrackedBaseline[h] = tracked;
            _cachedHeapBudgets[h] = new VulkanHeapBudgetSnapshot(
                HeapIndex: h,
                Size: heap.Size,
                Usage: usage,
                Budget: hasBudget ? budgetProps.HeapBudget[(int)h] : 0UL,
                IsDeviceLocal: isDeviceLocal,
                IsHostVisible: isHostVisible,
                BudgetQuerySupported: hasBudget).AccountForLavapipeHostMemory(UsesLavapipeHostMemory, tracked);
        }
        _cachedHeapBudgetCount = heapCount;
        _cachedHeapBudgetTickMs = nowMs;
    }

    internal bool IsMemoryTypeOnBarHeap(uint memoryTypeIndex)
    {
        uint typeCount = Math.Min(_memoryProperties.MemoryTypeCount, 32u);
        uint heapCount = Math.Min(_memoryProperties.MemoryHeapCount, 16u);
        if (memoryTypeIndex >= typeCount)
        {
            return false;
        }
        const uint barFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT | VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
        var mt = _memoryProperties.MemoryTypes[(int)memoryTypeIndex];
        return (mt.PropertyFlags & DisallowedAmdUncachedFlags) == 0 &&
               (mt.PropertyFlags & barFlags) == barFlags &&
               mt.HeapIndex < heapCount;
    }

    internal bool TryFindBarMemoryType(uint typeFilter, out uint memoryTypeIndex, out uint heapIndex)
    {
        uint typeCount = Math.Min(_memoryProperties.MemoryTypeCount, 32u);
        uint heapCount = Math.Min(_memoryProperties.MemoryHeapCount, 16u);
        const uint barFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT | VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
        for (uint i = 0; i < typeCount; i++)
        {
            if ((typeFilter & (1u << (int)i)) == 0) continue;
            var mt = _memoryProperties.MemoryTypes[(int)i];
            if ((mt.PropertyFlags & DisallowedAmdUncachedFlags) != 0) continue;
            if ((mt.PropertyFlags & barFlags) == barFlags && mt.HeapIndex < heapCount)
            {
                memoryTypeIndex = i;
                heapIndex = mt.HeapIndex;
                return true;
            }
        }
        memoryTypeIndex = 0u;
        heapIndex = 0u;
        return false;
    }

    internal bool HasBarHeadroom(ulong requestedBytes)
    {
        if (!TryFindBarMemoryType(uint.MaxValue, out _, out uint barHeapIndex))
        {
            return false;
        }
        return HasHeapHeadroomForBar(barHeapIndex, requestedBytes);
    }

    private bool HasHeapHeadroomForBar(uint barHeapIndex, ulong requestedBytes)
    {
        VulkanHeapBudgetSnapshot snapshot = GetHeapBudget(barHeapIndex);
        if (snapshot.Size == 0UL)
        {
            return false;
        }
        ulong effectiveLimit = snapshot.EffectiveLimit;
        ulong maxSingleBarChunk = Math.Max(4096UL, effectiveLimit / 8UL);
        if (requestedBytes > maxSingleBarChunk)
        {
            return false;
        }
        ulong reserve = effectiveLimit / 4UL;
        return snapshot.AvailableBytes > reserve && snapshot.AvailableBytes - reserve > requestedBytes;
    }

    internal uint FindMemoryTypeForDomain(uint typeFilter, VulkanMemoryDomain domain, ulong requestedBytes = 0UL)
    {
        uint count = Math.Min(_memoryProperties.MemoryTypeCount, 32u);
        switch (domain)
        {
            case VulkanMemoryDomain.DeviceLocal:
            {
                if (!Capabilities.IsUnifiedMemory)
                {
                    for (uint i = 0; i < count; i++)
                    {
                        if ((typeFilter & (1u << (int)i)) == 0) continue;
                        uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                        if ((flags & DisallowedAmdUncachedFlags) == 0 &&
                            (flags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) != 0 &&
                            (flags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) == 0)
                        {
                            return i;
                        }
                    }
                }
                return FindMemoryType(typeFilter, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            }

            case VulkanMemoryDomain.HostUpload:
            {
                const uint coherentHost = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
                if (!Capabilities.IsUnifiedMemory)
                {
                    for (uint i = 0; i < count; i++)
                    {
                        if ((typeFilter & (1u << (int)i)) == 0) continue;
                        uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                        if ((flags & DisallowedAmdUncachedFlags) == 0 &&
                            (flags & coherentHost) == coherentHost &&
                            (flags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) == 0 &&
                            (flags & VK_MEMORY_PROPERTY_HOST_CACHED_BIT) == 0)
                        {
                            return i;
                        }
                    }
                    for (uint i = 0; i < count; i++)
                    {
                        if ((typeFilter & (1u << (int)i)) == 0) continue;
                        uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                        if ((flags & DisallowedAmdUncachedFlags) == 0 &&
                            (flags & coherentHost) == coherentHost &&
                            (flags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) == 0)
                        {
                            return i;
                        }
                    }
                }
                return FindMemoryType(typeFilter, coherentHost);
            }

            case VulkanMemoryDomain.BarDynamic:
            {
                if (TryFindBarMemoryType(typeFilter, out uint barType, out uint barHeapIndex) &&
                    HasHeapHeadroomForBar(barHeapIndex, Math.Max(4096UL, requestedBytes)))
                {
                    return barType;
                }
                return FindMemoryTypeForDomain(typeFilter, VulkanMemoryDomain.HostUpload, requestedBytes);
            }

            case VulkanMemoryDomain.HostCachedReadback:
            {
                const uint cachedCoherent = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT | VK_MEMORY_PROPERTY_HOST_CACHED_BIT;
                for (uint i = 0; i < count; i++)
                {
                    if ((typeFilter & (1u << (int)i)) == 0) continue;
                    uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                    if ((flags & DisallowedAmdUncachedFlags) == 0 && (flags & cachedCoherent) == cachedCoherent)
                    {
                        return i;
                    }
                }
                const uint cachedOnly = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_CACHED_BIT;
                for (uint i = 0; i < count; i++)
                {
                    if ((typeFilter & (1u << (int)i)) == 0) continue;
                    uint flags = _memoryProperties.MemoryTypes[(int)i].PropertyFlags;
                    if ((flags & DisallowedAmdUncachedFlags) == 0 && (flags & cachedOnly) == cachedOnly)
                    {
                        return i;
                    }
                }
                return FindMemoryType(typeFilter, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
            }

            default:
                return FindMemoryType(typeFilter, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        }
    }

    internal bool IsMemoryTypeHostCoherent(uint memoryTypeIndex)
    {
        if (memoryTypeIndex >= Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            return true;
        }
        return (_memoryProperties.MemoryTypes[(int)memoryTypeIndex].PropertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
    }

    internal void InvalidateHostMemoryRange(in VulkanMemoryAllocation allocation, ulong offset = 0UL, ulong size = VK_WHOLE_SIZE)
    {
        if (!allocation.IsValid || IsMemoryTypeHostCoherent(allocation.MemoryTypeIndex))
        {
            return;
        }
        var range = BuildAlignedMappedRange(in allocation, offset, size);
        VulkanMemoryAllocator.CheckMemoryResult(_dev.InvalidateMappedMemoryRanges(_device, 1, &range), "vkInvalidateMappedMemoryRanges");
    }

    internal void FlushHostMemoryRange(in VulkanMemoryAllocation allocation, ulong offset = 0UL, ulong size = VK_WHOLE_SIZE)
    {
        if (!allocation.IsValid || IsMemoryTypeHostCoherent(allocation.MemoryTypeIndex))
        {
            return;
        }
        var range = BuildAlignedMappedRange(in allocation, offset, size);
        VulkanMemoryAllocator.CheckMemoryResult(_dev.FlushMappedMemoryRanges(_device, 1, &range), "vkFlushMappedMemoryRanges");
    }

    private VkMappedMemoryRange BuildAlignedMappedRange(in VulkanMemoryAllocation allocation, ulong offset, ulong size)
    {
        ulong atom = Math.Max(1UL, _memoryAllocator.NonCoherentAtomSize);
        ulong backingSize = allocation.BackingSize > 0UL ? allocation.BackingSize : allocation.Offset + allocation.Size;
        ulong start = allocation.Offset + offset;
        ulong alignedStart = (start / atom) * atom;
        if (allocation.IsDedicated && size == VK_WHOLE_SIZE)
        {
            return new VkMappedMemoryRange
            {
                SType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE,
                Memory = allocation.Memory,
                Offset = alignedStart,
                Size = VK_WHOLE_SIZE
            };
        }
        ulong end = size == VK_WHOLE_SIZE ? allocation.Offset + allocation.Size : start + size;
        ulong alignedEnd = VulkanMemoryAllocator.AlignUp(end, atom);
        ulong rangeSize = alignedEnd >= backingSize
            ? VK_WHOLE_SIZE
            : (alignedEnd > alignedStart ? alignedEnd - alignedStart : atom);
        return new VkMappedMemoryRange
        {
            SType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE,
            Memory = allocation.Memory,
            Offset = alignedStart,
            Size = rangeSize
        };
    }

    internal ulong GetBufferDeviceAddress(ulong buffer)
    {
        if (!Capabilities.SupportsBufferDeviceAddress || _dev.GetBufferDeviceAddress == null)
        {
            throw new NotSupportedException("Vulkan buffer device address is not supported or enabled on this device.");
        }
        var info = new VkBufferDeviceAddressInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_DEVICE_ADDRESS_INFO,
            Buffer = buffer
        };
        return _dev.GetBufferDeviceAddress(_device, &info);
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

        lock (_heapBudgetCacheLock)
        {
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

            PopulateHeapBudgetCacheLocked(in memProps, in budgetProps, hasBudget, Environment.TickCount64);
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
            if (hasBudget && UsesLavapipeHostMemory)
            {
                var snapshot = new VulkanHeapBudgetSnapshot(heapIdx, heap.Size, heapUsage, heapBudget,
                    isDeviceLocalHeap, heapHasHostVisibleType, hasBudget)
                    .AccountForLavapipeHostMemory(true, _memoryAllocator.GetTrackedHeapUsageBytes(heapIdx));
                heapBudget = snapshot.Budget;
                heapUsage = snapshot.Usage;
            }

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
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer", createInfo.Size);

        ulong mem = 0;
        uint memType = 0;
        VkMemoryRequirements req = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out req, out bool requiresDedicated);
            memType = FindMemoryType(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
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
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindBufferMemory(_device, buf, mem, 0), "vkBindBufferMemory", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Buffer", createInfo.Usage, req);
            if (mem != 0)
            {
                _dev.FreeMemory(_device, mem, null);
                _memoryAllocator.UnregisterExternalAllocation(mem);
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
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(Dedicated)", createInfo.Size);

        VulkanMemoryAllocation alloc = default;
        VkMemoryRequirements req = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out req, out bool requiresOrPrefersDedicated);
            uint memType = ResolveMemoryTypeForLegacyFlags(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
            bool mapMemory = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            alloc = _memoryAllocator.AllocateDedicated(req.Size, memType, mapMemory, dedicatedBuffer: requiresOrPrefersDedicated ? buf : 0UL);
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(Dedicated)", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Buffer", createInfo.Usage, req);
            if (alloc.IsValid) _memoryAllocator.Free(alloc);
            _dev.DestroyBuffer(_device, buf, null);
            throw;
        }

        buffer = buf;
        allocation = alloc;
    }

    internal void CreateBufferDedicated(
        ulong size,
        uint usage,
        VulkanMemoryDomain domain,
        out ulong buffer,
        out VulkanMemoryAllocation allocation,
        float priority = 0.5f,
        bool deviceAddress = false)
    {
        if (deviceAddress && !Capabilities.SupportsBufferDeviceAddress)
        {
            throw new NotSupportedException("Vulkan buffer device address is not supported on this device.");
        }

        uint effectiveUsage = deviceAddress ? usage | VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT : usage;
        var createInfo = new VkBufferCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = Math.Max(4UL, size),
            Usage = effectiveUsage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE
        };

        ulong buf = 0;
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(DedicatedDomain)", createInfo.Size);

        VulkanMemoryAllocation alloc = default;
        VkMemoryRequirements req = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out req, out bool requiresOrPrefersDedicated);
            uint memType = FindMemoryTypeForDomain(req.MemoryTypeBits, domain, req.Size);
            bool mapMemory = domain != VulkanMemoryDomain.DeviceLocal;
            alloc = _memoryAllocator.AllocateDedicated(
                req.Size,
                memType,
                mapMemory,
                dedicatedBuffer: requiresOrPrefersDedicated ? buf : 0UL,
                priority: priority,
                deviceAddress: deviceAddress);
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(DedicatedDomain)", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Buffer", createInfo.Usage, req);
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
        uint preferredMemoryProperties = 0,
        bool speculative = false)
    {
        var createInfo = new VkBufferCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = Math.Max(4UL, size),
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE
        };

        ulong buf = 0;
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(Suballoc)", createInfo.Size);

        VulkanMemoryAllocation alloc = default;
        VkMemoryRequirements req = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out req, out bool prefersDedicated);
            uint memType = ResolveMemoryTypeForLegacyFlags(req.MemoryTypeBits, requiredMemoryProperties, preferredMemoryProperties);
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
                dedicatedBuffer: prefersDedicated ? buf : 0UL,
                speculative: speculative);
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(Suballoc)", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Buffer", createInfo.Usage, req);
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
        VulkanMemoryDomain domain,
        out ulong buffer,
        out VulkanMemoryAllocation allocation,
        float priority = 0.5f,
        bool deviceAddress = false,
        ReadOnlySpan<uint> concurrentFamilies = default,
        bool speculative = false)
    {
        if (deviceAddress && !Capabilities.SupportsBufferDeviceAddress)
        {
            throw new NotSupportedException("Vulkan buffer device address is not supported on this device.");
        }

        uint effectiveUsage = deviceAddress ? usage | VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT : usage;
        uint* distinctFamilies = stackalloc uint[concurrentFamilies.Length];
        int distinctCount = 0;
        for (int i = 0; i < concurrentFamilies.Length; i++)
        {
            uint family = concurrentFamilies[i];
            bool exists = false;
            for (int j = 0; j < distinctCount; j++)
            {
                if (distinctFamilies[j] == family)
                {
                    exists = true;
                    break;
                }
            }
            if (!exists)
            {
                distinctFamilies[distinctCount++] = family;
            }
        }

        bool useConcurrent = distinctCount >= 2;
        var createInfo = new VkBufferCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = Math.Max(4UL, size),
            Usage = effectiveUsage,
            SharingMode = useConcurrent ? VK_SHARING_MODE_CONCURRENT : VK_SHARING_MODE_EXCLUSIVE,
            QueueFamilyIndexCount = useConcurrent ? (uint)distinctCount : 0u,
            PQueueFamilyIndices = useConcurrent ? distinctFamilies : null
        };

        ulong buf = 0;
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateBuffer(_device, &createInfo, null, &buf), "vkCreateBuffer(SuballocDomain)", createInfo.Size);

        VulkanMemoryAllocation alloc = default;
        VkMemoryRequirements req = default;
        try
        {
            QueryBufferMemoryRequirements(buf, out req, out bool prefersDedicated);
            uint memType = FindMemoryTypeForDomain(req.MemoryTypeBits, domain, req.Size);
            bool mapMemory = domain != VulkanMemoryDomain.DeviceLocal;
            ulong align = Math.Max(1UL, req.Alignment);
            if ((effectiveUsage & VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT) != 0)
            {
                align = Math.Max(align, _memoryAllocator.MinUniformBufferOffsetAlignment);
            }
            if ((effectiveUsage & VK_BUFFER_USAGE_STORAGE_BUFFER_BIT) != 0)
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
                dedicatedBuffer: prefersDedicated ? buf : 0UL,
                priority: priority,
                deviceAddress: deviceAddress,
                speculative: speculative);
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindBufferMemory(_device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory(SuballocDomain)", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Buffer", createInfo.Usage, req);
            if (alloc.IsValid) _memoryAllocator.Free(alloc);
            _dev.DestroyBuffer(_device, buf, null);
            throw;
        }

        buffer = buf;
        allocation = alloc;
    }

    private uint ResolveMemoryTypeForLegacyFlags(uint typeFilter, uint requiredProperties, uint preferredProperties)
    {
        if (preferredProperties == 0)
        {
            if (requiredProperties == VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)
            {
                return FindMemoryTypeForDomain(typeFilter, VulkanMemoryDomain.DeviceLocal);
            }
            if (requiredProperties == (VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT))
            {
                return FindMemoryTypeForDomain(typeFilter, VulkanMemoryDomain.HostUpload);
            }
        }
        else if ((preferredProperties & VK_MEMORY_PROPERTY_HOST_CACHED_BIT) != 0 &&
                 (requiredProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0)
        {
            return FindMemoryTypeForDomain(typeFilter, VulkanMemoryDomain.HostCachedReadback);
        }

        return FindMemoryType(typeFilter, requiredProperties, preferredProperties);
    }

    internal void CreateImageSuballocated(
        in VkImageCreateInfo createInfo,
        uint requiredMemoryProperties,
        out ulong image,
        out VulkanMemoryAllocation allocation) =>
        CreateImageSuballocated(in createInfo, requiredMemoryProperties, out image, out allocation, priority: 0.8f);

    internal void CreateImageSuballocated(
        in VkImageCreateInfo createInfo,
        uint requiredMemoryProperties,
        out ulong image,
        out VulkanMemoryAllocation allocation,
        float priority)
    {
        VkImageCreateInfo copy = createInfo;
        ulong img = 0;
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateImage(_device, &copy, null, &img), "vkCreateImage(Suballoc)");

        VulkanMemoryAllocation alloc = default;
        VkMemoryRequirements req = default;
        try
        {
            QueryImageMemoryRequirements(img, out req, out bool prefersDedicated);
            uint memType = ResolveMemoryTypeForLegacyFlags(req.MemoryTypeBits, requiredMemoryProperties, preferredProperties: 0);
            bool mapMemory = (requiredMemoryProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            bool isOptimal = copy.Tiling == VK_IMAGE_TILING_OPTIMAL;
            alloc = _memoryAllocator.Allocate(
                req.Size,
                req.Alignment,
                memType,
                mapMemory: mapMemory,
                isOptimalImage: isOptimal,
                forceDedicated: prefersDedicated,
                dedicatedImage: prefersDedicated ? img : 0UL,
                priority: priority);
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindImageMemory(_device, img, alloc.Memory, alloc.Offset), "vkBindImageMemory(Suballoc)", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Image", copy.Usage, req);
            if (alloc.IsValid) _memoryAllocator.Free(alloc);
            _dev.DestroyImage(_device, img, null);
            throw;
        }

        image = img;
        allocation = alloc;
    }

    private static void DescribeBindingFailure(Exception failure, string resource, uint usage, VkMemoryRequirements requirements)
    {
        if (failure is not GpuMemoryAllocationException) return;
        failure.Data["Vulkan.Resource"] = resource;
        failure.Data["Vulkan.Usage"] = usage;
        failure.Data["Vulkan.RequirementBytes"] = requirements.Size;
        failure.Data["Vulkan.Alignment"] = requirements.Alignment;
        failure.Data["Vulkan.MemoryTypeBits"] = requirements.MemoryTypeBits;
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
        VulkanMemoryAllocator.CheckMemoryResult(_dev.CreateImage(_device, &copy, null, &img), "vkCreateImage");

        ulong mem = 0;
        VkMemoryRequirements req = default;
        try
        {
            QueryImageMemoryRequirements(img, out req, out bool prefersDedicated);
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
            VulkanMemoryAllocator.CheckMemoryResult(_dev.BindImageMemory(_device, img, mem, 0), "vkBindImageMemory", req.Size);
        }
        catch (Exception failure)
        {
            DescribeBindingFailure(failure, "Image", copy.Usage, req);
            if (mem != 0)
            {
                _dev.FreeMemory(_device, mem, null);
                _memoryAllocator.UnregisterExternalAllocation(mem);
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
        VulkanMemoryAllocator.CheckMemoryResult(_dev.MapMemory(_device, memory, offset, (ulong)data.Length, 0, &mapped), "vkMapMemory(Write)", (ulong)data.Length);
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
        VulkanMemoryAllocator.CheckMemoryResult(_dev.MapMemory(_device, memory, offset, (ulong)destination.Length, 0, &mapped), "vkMapMemory(Read)", (ulong)destination.Length);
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
