using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly unsafe struct VulkanMemoryAllocation(
    ulong memory,
    ulong offset,
    ulong size,
    uint memoryTypeIndex,
    void* mappedPtr,
    object? block,
    bool isDedicated)
{
    public ulong Memory { get; } = memory;
    public ulong Offset { get; } = offset;
    public ulong Size { get; } = size;
    public uint MemoryTypeIndex { get; } = memoryTypeIndex;
    public void* MappedPtr { get; } = mappedPtr;
    public object? Block { get; } = block;
    public bool IsDedicated { get; } = isDedicated;
    internal bool IsValid => Memory != 0;
}

/// <summary>
/// Lightweight, lock-safe block/slab suballocator for Vulkan device memory.
/// Groups allocations by memory type into 64 MB slabs with aligned free-list coalescing
/// and transparently falls back to direct <c>vkAllocateMemory</c> for oversized allocations.
/// Zero artificial limits on total memory or slab count.
/// </summary>
internal sealed unsafe class VulkanMemoryAllocator : IDisposable
{
    internal const ulong DefaultSlabSize = 64UL * 1024UL * 1024UL;
    internal const ulong OversizedThreshold = DefaultSlabSize / 2UL;

    private readonly struct FreeSpan(ulong offset, ulong size)
    {
        public ulong Offset { get; } = offset;
        public ulong Size { get; } = size;
    }

    private sealed class MemorySlab(uint memoryTypeIndex, ulong memory, ulong size, void* mappedPtr)
    {
        public uint MemoryTypeIndex { get; } = memoryTypeIndex;
        public ulong Memory { get; } = memory;
        public ulong Size { get; } = size;
        public void* MappedPtr { get; } = mappedPtr;
        public List<FreeSpan> FreeSpans { get; } = [new FreeSpan(0, size)];
        public int ActiveAllocations;
    }

    private readonly object _lock = new();
    private readonly nint _device;
    private readonly DeviceDispatch _dev;
    private readonly ulong _slabSize;
    private readonly ulong _oversizedThreshold;
    private readonly Dictionary<uint, List<MemorySlab>> _slabsByType = new();
    private bool _disposed;

    internal int SlabCount
    {
        get
        {
            lock (_lock)
            {
                int count = 0;
                foreach (var list in _slabsByType.Values) count += list.Count;
                return count;
            }
        }
    }

    internal VulkanMemoryAllocator(nint device, DeviceDispatch dev, ulong slabSize = DefaultSlabSize)
    {
        _device = device;
        _dev = dev;
        _slabSize = Math.Max(4096UL, slabSize);
        _oversizedThreshold = Math.Max(4096UL, _slabSize / 2UL);
    }

    internal VulkanMemoryAllocation Allocate(ulong size, ulong alignment, uint memoryTypeIndex, bool hostVisible)
    {
        ulong reqSize = Math.Max(1UL, size);
        ulong reqAlign = Math.Max(1UL, alignment);
        if (hostVisible)
        {
            // Keep suballocations on host-visible slabs at least 256-byte aligned for UBO/bufferAtom compatibility.
            reqAlign = Math.Max(reqAlign, 256UL);
        }

        if (reqSize > _oversizedThreshold || reqAlign > _slabSize)
        {
            return AllocateDedicated(reqSize, memoryTypeIndex, hostVisible);
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slabsByType.TryGetValue(memoryTypeIndex, out var slabs))
            {
                slabs = new List<MemorySlab>(2);
                _slabsByType[memoryTypeIndex] = slabs;
            }

            for (int s = 0; s < slabs.Count; s++)
            {
                if (TryAllocateFromSlab(slabs[s], reqSize, reqAlign, out var alloc))
                {
                    return alloc;
                }
            }

            ulong newSlabSize = Math.Max(_slabSize, AlignUp(reqSize, reqAlign));
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = newSlabSize,
                MemoryTypeIndex = memoryTypeIndex
            };
            ulong mem = 0;
            CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Slab)");
            void* mapped = null;
            if (hostVisible)
            {
                int mapRes = _dev.MapMemory(_device, mem, 0, newSlabSize, 0, &mapped);
                if (mapRes != VK_SUCCESS || mapped == null)
                {
                    _dev.FreeMemory(_device, mem, null);
                    CheckResult(mapRes == VK_SUCCESS ? -1 : mapRes, "vkMapMemory(Slab)");
                }
            }

            var slab = new MemorySlab(memoryTypeIndex, mem, newSlabSize, mapped);
            slabs.Add(slab);
            if (!TryAllocateFromSlab(slab, reqSize, reqAlign, out var freshAlloc))
            {
                throw new InvalidOperationException("Failed to suballocate from newly created Vulkan memory slab.");
            }
            return freshAlloc;
        }
    }

    private VulkanMemoryAllocation AllocateDedicated(ulong size, uint memoryTypeIndex, bool hostVisible)
    {
        var allocInfo = new VkMemoryAllocateInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
            AllocationSize = size,
            MemoryTypeIndex = memoryTypeIndex
        };
        ulong mem = 0;
        CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Dedicated)");
        void* mapped = null;
        if (hostVisible)
        {
            int mapRes = _dev.MapMemory(_device, mem, 0, size, 0, &mapped);
            if (mapRes != VK_SUCCESS || mapped == null)
            {
                _dev.FreeMemory(_device, mem, null);
                CheckResult(mapRes == VK_SUCCESS ? -1 : mapRes, "vkMapMemory(Dedicated)");
            }
        }
        return new VulkanMemoryAllocation(mem, 0UL, size, memoryTypeIndex, mapped, null, isDedicated: true);
    }

    private static bool TryAllocateFromSlab(MemorySlab slab, ulong size, ulong alignment, out VulkanMemoryAllocation allocation)
    {
        var spans = slab.FreeSpans;
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            ulong alignedStart = AlignUp(span.Offset, alignment);
            ulong padding = alignedStart - span.Offset;
            if (alignedStart < span.Offset || span.Size < padding || span.Size - padding < size)
            {
                continue;
            }

            ulong end = alignedStart + size;
            ulong spanEnd = span.Offset + span.Size;
            spans.RemoveAt(i);
            if (padding > 0)
            {
                spans.Insert(i, new FreeSpan(span.Offset, padding));
                i++;
            }
            if (spanEnd > end)
            {
                spans.Insert(i, new FreeSpan(end, spanEnd - end));
            }

            slab.ActiveAllocations++;
            void* ptr = slab.MappedPtr != null ? (byte*)slab.MappedPtr + alignedStart : null;
            allocation = new VulkanMemoryAllocation(slab.Memory, alignedStart, size, slab.MemoryTypeIndex, ptr, slab, isDedicated: false);
            return true;
        }

        allocation = default;
        return false;
    }

    internal void Free(VulkanMemoryAllocation allocation)
    {
        if (!allocation.IsValid)
        {
            return;
        }

        if (allocation.IsDedicated || allocation.Block is not MemorySlab slab)
        {
            if (_device != 0)
            {
                if (allocation.MappedPtr != null)
                {
                    _dev.UnmapMemory(_device, allocation.Memory);
                }
                _dev.FreeMemory(_device, allocation.Memory, null);
            }
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            InsertAndCoalesce(slab.FreeSpans, new FreeSpan(allocation.Offset, allocation.Size));
            if (slab.ActiveAllocations > 0)
            {
                slab.ActiveAllocations--;
            }

            // Reclaim completely empty overflow slabs if this memory type holds more than one slab.
            if (slab.ActiveAllocations == 0 &&
                _slabsByType.TryGetValue(slab.MemoryTypeIndex, out var list) &&
                list.Count > 1)
            {
                list.Remove(slab);
                DestroySlab(slab);
            }
        }
    }

    private static void InsertAndCoalesce(List<FreeSpan> spans, FreeSpan freed)
    {
        int insertIdx = 0;
        while (insertIdx < spans.Count && spans[insertIdx].Offset < freed.Offset)
        {
            insertIdx++;
        }
        spans.Insert(insertIdx, freed);

        if (insertIdx + 1 < spans.Count)
        {
            var cur = spans[insertIdx];
            var next = spans[insertIdx + 1];
            if (cur.Offset + cur.Size == next.Offset)
            {
                spans[insertIdx] = new FreeSpan(cur.Offset, cur.Size + next.Size);
                spans.RemoveAt(insertIdx + 1);
            }
        }

        if (insertIdx > 0)
        {
            var prev = spans[insertIdx - 1];
            var cur = spans[insertIdx];
            if (prev.Offset + prev.Size == cur.Offset)
            {
                spans[insertIdx - 1] = new FreeSpan(prev.Offset, prev.Size + cur.Size);
                spans.RemoveAt(insertIdx);
            }
        }
    }

    private void DestroySlab(MemorySlab slab)
    {
        if (_device != 0 && slab.Memory != 0)
        {
            if (slab.MappedPtr != null)
            {
                _dev.UnmapMemory(_device, slab.Memory);
            }
            _dev.FreeMemory(_device, slab.Memory, null);
        }
    }

    internal int TrimEmptySlabs()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return 0;
            }

            int freedCount = 0;
            foreach (var list in _slabsByType.Values)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].ActiveAllocations == 0)
                    {
                        var slab = list[i];
                        list.RemoveAt(i);
                        DestroySlab(slab);
                        freedCount++;
                    }
                }
            }
            return freedCount;
        }
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment <= 1UL) return value;
        ulong rem = value % alignment;
        return rem == 0UL ? value : value + (alignment - rem);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            foreach (var list in _slabsByType.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    DestroySlab(list[i]);
                }
                list.Clear();
            }
            _slabsByType.Clear();
        }
    }
}

internal readonly record struct VulkanContextOptions(
    bool? ForceSoftware = null,
    bool DisableMultiDrawIndirect = false,
    bool DisableDrawIndirectCount = false,
    bool DisableBindlessTextures = false,
    bool DisablePartiallyBoundDescriptors = false,
    bool DisableUpdateAfterBindDescriptors = false,
    bool DisableAsyncCompute = false,
    bool DisableDrawIndirectFirstInstance = false,
    bool DisableZeroCopyPresentation = false,
    long? PreferredAdapterLuid = null);

internal readonly record struct VulkanDescriptorCounts(
    uint UniformBuffers,
    uint SampledImages,
    uint Samplers,
    uint CombinedImageSamplers,
    uint StorageBuffers,
    uint StorageImages,
    uint DynamicUniformBuffers = 0u);

internal readonly record struct VulkanContextCapabilities(
    int ApiMajor,
    int ApiMinor,
    int ApiPatch,
    string DeviceName,
    uint VendorId,
    uint DeviceId,
    uint DeviceType,
    bool IsSoftwareRenderer,
    bool SupportsCompute,
    bool SupportsGeometryShader,
    bool SupportsTessellationShader,
    bool SupportsDepthClamp,
    bool SupportsAnisotropy,
    float MaxAnisotropy,
    bool SupportsTextureCompressionBc,
    bool DrawIndirectCount,
    bool AsyncCompute,
    bool BindlessTextures,
    bool MultiDrawIndirect,
    bool DrawIndirectFirstInstance,
    bool SupportsIndependentBlend,
    bool SupportsFragmentStoresAndAtomics,
    bool SupportsMirrorClampToEdge,
    int MaxColorAttachments,
    int MaxMsaaSamples,
    bool SupportsD24UnormS8Uint,
    bool SupportsD32SfloatS8Uint,
    bool SupportsD32Sfloat,
    bool SupportsR5G6B5,
    bool SupportsB4G4R4A4,
    bool SupportsR4G4B4A4,
    bool SupportsPartiallyBoundDescriptors = false,
    bool SupportsUpdateAfterBindSampledImages = false,
    bool SupportsVariableDescriptorCount = false,
    int MaxBindlessTextures = 0,
    uint MaxDrawIndirectCount = 0,
    bool SupportsShaderOutputLayer = false,
    bool SupportsZeroCopyPresentation = false,
    PreviewZeroCopyHandleType ZeroCopyHandleType = PreviewZeroCopyHandleType.None,
    bool SupportsZeroCopyExternalSemaphores = false,
    bool SupportsDmaBufExport = false);

/// <summary>
/// Headless Vulkan 1.1+ logical device context (zero window/surface extensions required).
/// Selects a discrete or integrated GPU by default with automatic CPU/software Vulkan fallback,
/// or deterministic software Vulkan selection when <c>ASSETSTUDIO_VULKAN_SOFTWARE=1</c> is set.
/// Thread-safe across Task.Run ThreadPool hops via re-entrant <see cref="EnterScope"/>.
/// </summary>
internal sealed unsafe class VulkanContext : IDisposable
{
    internal const string ForceSoftwareEnvVar = "ASSETSTUDIO_VULKAN_SOFTWARE";
    private const int VK_ERROR_FRAGMENTED_POOL = -12;

    internal const int CommandRingSlots = 3;

    private readonly object _sync = new();
    private readonly List<ulong> _descriptorPools = new();
    private readonly List<ulong>[] _transientDescriptorPoolsBySlot;
    private readonly List<ulong> _updateAfterBindPools = new();
    private readonly int[] _activeTransientPoolIndexBySlot = new int[CommandRingSlots];
    private readonly int[] _usedTransientPoolCountBySlot = new int[CommandRingSlots];
    private readonly nint _instance;
    private readonly nint _physicalDevice;
    private readonly nint _device;
    private readonly nint _queue;
    private readonly uint _queueFamilyIndex;
    private readonly ulong _commandPool;
    private readonly nint[] _commandBuffers;
    private readonly ulong[] _submitFences;
    private readonly bool[] _slotInFlight = new bool[CommandRingSlots];
    private readonly ulong[] _slotBatchSeq = new ulong[CommandRingSlots];
    private int _activeCommandSlot;
    private bool _submissionFailed;
    private static readonly object s_pipelineCacheWriteLock = new();

    private readonly ulong _pipelineCache;
    private nuint _loadedPipelineCacheSize;
    private readonly uint _vendorId;
    private readonly uint _deviceId;
    private readonly byte[] _pipelineCacheUuid;
    private readonly VkPhysicalDeviceMemoryProperties _memoryProperties;
    private readonly VulkanMemoryAllocator _memoryAllocator;
    private readonly InstanceDispatch _inst;
    private readonly DeviceDispatch _dev;
    private int _pipelineCacheDirty;
    private int _scopeDepth;
    private bool _disposed;
    private long _submissionCount;
    private long _gpuWaitCount;
    internal Action<int, ulong>? OnSlotCompleted;

    internal nint Instance => _instance;
    internal nint PhysicalDevice => _physicalDevice;
    internal nint Device => _device;
    internal nint Queue => _queue;
    internal uint QueueFamilyIndex => _queueFamilyIndex;
    internal uint TimestampValidBits { get; private init; }
    internal GpuFrameProfiler? ActiveProfiler { get; set; }
    internal ulong PipelineCache => _pipelineCache;
    internal bool IsPipelineCacheDirty => Volatile.Read(ref _pipelineCacheDirty) != 0;
    internal void MarkPipelineCacheDirty() => Volatile.Write(ref _pipelineCacheDirty, 1);
    internal int TrimEmptyMemorySlabs() => _memoryAllocator.TrimEmptySlabs();
    internal int ActiveCommandSlot => _activeCommandSlot;
    internal VulkanMemoryAllocator MemoryAllocator => _memoryAllocator;
    internal InstanceDispatch InstanceApi => _inst;
    internal DeviceDispatch Api => _dev;
    internal VulkanContextCapabilities Capabilities { get; }
    internal VulkanZeroCopyCapabilities ZeroCopyCapabilities { get; }
    internal long SubmissionCount => _submissionCount;
    internal long GpuWaitCount => _gpuWaitCount;
    internal void ResetCounters() { _submissionCount = 0; _gpuWaitCount = 0; }

    private VulkanContext(
        nint instance,
        InstanceDispatch inst,
        nint physicalDevice,
        nint device,
        DeviceDispatch dev,
        nint queue,
        uint queueFamilyIndex,
        ulong commandPool,
        nint[] commandBuffers,
        ulong[] submitFences,
        ulong pipelineCache,
        nuint loadedPipelineCacheSize,
        uint vendorId,
        uint deviceId,
        byte[] pipelineCacheUuid,
        VkPhysicalDeviceMemoryProperties memoryProperties,
        VulkanContextCapabilities capabilities,
        VulkanZeroCopyCapabilities zeroCopyCapabilities)
    {
        _transientDescriptorPoolsBySlot = new List<ulong>[CommandRingSlots];
        for (int i = 0; i < CommandRingSlots; i++)
        {
            _transientDescriptorPoolsBySlot[i] = new List<ulong>();
        }
        _instance = instance;
        _inst = inst;
        _physicalDevice = physicalDevice;
        _device = device;
        _dev = dev;
        _queue = queue;
        _queueFamilyIndex = queueFamilyIndex;
        _commandPool = commandPool;
        _commandBuffers = commandBuffers;
        _submitFences = submitFences;
        _pipelineCache = pipelineCache;
        _loadedPipelineCacheSize = loadedPipelineCacheSize;
        _vendorId = vendorId;
        _deviceId = deviceId;
        _pipelineCacheUuid = pipelineCacheUuid;
        _memoryProperties = memoryProperties;
        _memoryAllocator = new VulkanMemoryAllocator(device, dev);
        Capabilities = capabilities;
        ZeroCopyCapabilities = zeroCopyCapabilities;
    }

    internal static bool IsAvailable(out string? reason, bool? forceSoftware = null)
    {
        try
        {
            using var ctx = Create(forceSoftware);
            reason = null;
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    internal static VulkanContext Create(bool? forceSoftware = null) =>
        Create(new VulkanContextOptions(ForceSoftware: forceSoftware));

    internal static VulkanContext Create(VulkanContextOptions options)
    {
        bool preferSoftware = options.ForceSoftware ?? IsEnvEnabled(ForceSoftwareEnvVar);

        if (!TryLoadLoader(out var getInstanceProcAddr, out string? loadError))
        {
            throw new PlatformNotSupportedException(loadError ?? "Vulkan loader is not available on this host.");
        }

        var enumerateInstanceVersion = (delegate* unmanaged<uint*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkEnumerateInstanceVersion");
        var enumerateInstanceExt = (delegate* unmanaged<byte*, uint*, VkExtensionProperties*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkEnumerateInstanceExtensionProperties");
        var createInstance = (delegate* unmanaged<VkInstanceCreateInfo*, void*, nint*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkCreateInstance");
        if (createInstance == null)
        {
            throw new PlatformNotSupportedException("Vulkan loader does not expose vkCreateInstance.");
        }

        uint instanceVersion = VK_API_VERSION_1_0;
        if (enumerateInstanceVersion != null)
        {
            uint queried = 0;
            if (enumerateInstanceVersion(&queried) == VK_SUCCESS && queried != 0)
            {
                instanceVersion = queried;
            }
        }

        uint targetApiVersion = instanceVersion >= VK_API_VERSION_1_2
            ? VK_API_VERSION_1_2
            : instanceVersion >= VK_API_VERSION_1_1
                ? VK_API_VERSION_1_1
                : VK_API_VERSION_1_0;

        bool hasPortabilityEnumeration = false;
        bool hasGetPhysicalDeviceProps2Ext = false;
        bool hasExtMemCapsExt = false;
        bool hasExtSemCapsExt = false;
        if (enumerateInstanceExt != null)
        {
            uint extCount = 0;
            if (enumerateInstanceExt(null, &extCount, null) == VK_SUCCESS && extCount > 0)
            {
                var exts = new VkExtensionProperties[extCount];
                fixed (VkExtensionProperties* pExts = exts)
                {
                    if (enumerateInstanceExt(null, &extCount, pExts) == VK_SUCCESS)
                    {
                        for (int i = 0; i < extCount; i++)
                        {
                            string extName = ReadFixedUtf8(pExts[i].ExtensionName, 256);
                            if (extName.Equals(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasPortabilityEnumeration = true;
                            }
                            else if (extName.Equals(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasGetPhysicalDeviceProps2Ext = true;
                            }
                            else if (extName.Equals(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasExtMemCapsExt = true;
                            }
                            else if (extName.Equals(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasExtSemCapsExt = true;
                            }
                        }
                    }
                }
            }
        }

        nint instance = 0;
        InstanceDispatch? inst = null;
        nint device = 0;
        DeviceDispatch? dev = null;
        ulong commandPool = 0;
        var submitFences = new ulong[CommandRingSlots];
        ulong pipelineCache = 0;
        var stringAllocs = new List<nint>(16);

        try
        {
            byte* appName = AllocAsciiString("AssetStudio", stringAllocs);
            byte* engineName = AllocAsciiString("AssetStudio.VulkanRHI", stringAllocs);
            var appInfo = new VkApplicationInfo
            {
                SType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
                PApplicationName = appName,
                ApplicationVersion = MakeApiVersion(0, 1, 0, 0),
                PEngineName = engineName,
                EngineVersion = MakeApiVersion(0, 1, 0, 0),
                ApiVersion = targetApiVersion
            };

            var instExtList = new List<string>(4);
            if (hasPortabilityEnumeration) instExtList.Add(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME);
            if (targetApiVersion < VK_API_VERSION_1_1)
            {
                if (hasGetPhysicalDeviceProps2Ext) instExtList.Add(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME);
                if (hasExtMemCapsExt) instExtList.Add(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME);
                if (hasExtSemCapsExt) instExtList.Add(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME);
            }
            byte** enabledInstExts = null;
            if (instExtList.Count > 0)
            {
                nint instExtArrayMem = Marshal.AllocHGlobal(checked(instExtList.Count * sizeof(nint)));
                stringAllocs.Add(instExtArrayMem);
                enabledInstExts = (byte**)instExtArrayMem;
                for (int i = 0; i < instExtList.Count; i++)
                {
                    enabledInstExts[i] = AllocAsciiString(instExtList[i], stringAllocs);
                }
            }

            var instCreate = new VkInstanceCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
                Flags = hasPortabilityEnumeration ? VK_INSTANCE_CREATE_ENUMERATE_PORTABILITY_BIT_KHR : 0u,
                PApplicationInfo = &appInfo,
                EnabledExtensionCount = (uint)instExtList.Count,
                PpEnabledExtensionNames = enabledInstExts
            };

            int instRes = createInstance(&instCreate, null, &instance);
            if (instRes != VK_SUCCESS || instance == 0)
            {
                throw new PlatformNotSupportedException($"vkCreateInstance failed with {FormatResult(instRes)} ({instRes}).");
            }

            inst = new InstanceDispatch(getInstanceProcAddr, instance);

            // Enumerate and select physical device
            uint deviceCount = 0;
            CheckResult(inst.EnumeratePhysicalDevices(instance, &deviceCount, null), "vkEnumeratePhysicalDevices(count)");
            if (deviceCount == 0)
            {
                throw new PlatformNotSupportedException("No Vulkan physical devices were reported by the Vulkan loader.");
            }

            var physicalDevices = new nint[deviceCount];
            fixed (nint* pDevices = physicalDevices)
            {
                CheckResult(inst.EnumeratePhysicalDevices(instance, &deviceCount, pDevices), "vkEnumeratePhysicalDevices");
            }

            if (!TrySelectPhysicalDevice(
                    inst,
                    physicalDevices,
                    preferSoftware,
                    options.PreferredAdapterLuid,
                    out nint physicalDevice,
                    out uint queueFamilyIndex,
                    out bool supportsComputeQueue,
                    out VkPhysicalDeviceProperties selectedProps,
                    out VkPhysicalDeviceFeatures supportedFeatures,
                    out HashSet<string> deviceExtensions))
            {
                string mode = preferSoftware ? "software (CPU)" : "graphics-capable";
                throw new PlatformNotSupportedException($"No suitable {mode} Vulkan physical device was found.");
            }

            // Enable supported optional device features safely (honoring real physical-device capabilities and test gating options)
            var enabledFeatures = new VkPhysicalDeviceFeatures
            {
                FullDrawIndexUint32 = supportedFeatures.FullDrawIndexUint32,
                ImageCubeArray = supportedFeatures.ImageCubeArray,
                MultiDrawIndirect = options.DisableMultiDrawIndirect ? 0u : supportedFeatures.MultiDrawIndirect,
                DrawIndirectFirstInstance = options.DisableDrawIndirectFirstInstance ? 0u : supportedFeatures.DrawIndirectFirstInstance,
                ShaderSampledImageArrayDynamicIndexing = options.DisableBindlessTextures ? 0u : supportedFeatures.ShaderSampledImageArrayDynamicIndexing,
                IndependentBlend = supportedFeatures.IndependentBlend,
                GeometryShader = supportedFeatures.GeometryShader,
                TessellationShader = supportedFeatures.TessellationShader,
                DepthClamp = supportedFeatures.DepthClamp,
                FillModeNonSolid = supportedFeatures.FillModeNonSolid,
                SamplerAnisotropy = supportedFeatures.SamplerAnisotropy,
                TextureCompressionBC = supportedFeatures.TextureCompressionBC,
                VertexPipelineStoresAndAtomics = supportedFeatures.VertexPipelineStoresAndAtomics,
                FragmentStoresAndAtomics = supportedFeatures.FragmentStoresAndAtomics,
                ShaderStorageImageExtendedFormats = supportedFeatures.ShaderStorageImageExtendedFormats,
                ShaderStorageImageReadWithoutFormat = supportedFeatures.ShaderStorageImageReadWithoutFormat,
                ShaderStorageImageWriteWithoutFormat = supportedFeatures.ShaderStorageImageWriteWithoutFormat
            };

            var enabledDeviceExts = new List<string>(4);
            if (deviceExtensions.Contains(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME))
            {
                enabledDeviceExts.Add(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            }
            bool supportsMirrorClamp = false;
            bool supportsVulkan12 = targetApiVersion >= VK_API_VERSION_1_2 && selectedProps.ApiVersion >= VK_API_VERSION_1_2;

            uint familyCount = 0;
            inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, null);
            var families = new VkQueueFamilyProperties[familyCount];
            fixed (VkQueueFamilyProperties* props = families)
                inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, props);
            bool asyncCompute = !options.DisableAsyncCompute && supportsComputeQueue && families[queueFamilyIndex].QueueCount >= 2;
            float* priorities = stackalloc float[2] { 1f, 1f };
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                QueueFamilyIndex = queueFamilyIndex,
                QueueCount = asyncCompute ? 2u : 1u,
                PQueuePriorities = priorities
            };

            var indexing12 = new VkPhysicalDeviceVulkan12Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES };
            var indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES };
            var indexingProps = new VkPhysicalDeviceDescriptorIndexingProperties { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_PROPERTIES };
            bool hasIndexingProps = false;
            bool bindless = false;
            bool partiallyBound = false;
            bool updateAfterBind = false;
            bool variableCount = false;
            bool counted = false;
            bool shaderOutputLayer = false;
            bool shaderOutputViewportIndex = false;
            void* deviceCreatePNext = null;

            bool hasDescriptorIndexingExt = deviceExtensions.Contains(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
            bool hasDrawIndirectCountExt = deviceExtensions.Contains(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
            bool hasViewportIndexLayerExt = deviceExtensions.Contains(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);

            if ((supportsVulkan12 || hasDescriptorIndexingExt) && inst.GetPhysicalDeviceProperties2 != null)
            {
                var props2 = new VkPhysicalDeviceProperties2
                {
                    SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                    PNext = &indexingProps
                };
                inst.GetPhysicalDeviceProperties2(physicalDevice, &props2);
                hasIndexingProps = true;
            }

            if (supportsVulkan12)
            {
                if (inst.GetPhysicalDeviceFeatures2 == null)
                    throw new InvalidOperationException("Vulkan 1.2 did not expose vkGetPhysicalDeviceFeatures2.");
                var query = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &indexing12 };
                inst.GetPhysicalDeviceFeatures2(physicalDevice, &query);

                counted = !options.DisableDrawIndirectCount &&
                    indexing12.DrawIndirectCount != 0 &&
                    enabledFeatures.MultiDrawIndirect != 0 &&
                    selectedProps.Limits.MaxDrawIndirectCount > 1;
                bindless = !options.DisableBindlessTextures &&
                    enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0 &&
                    indexing12.SampledImageNonUniform != 0 &&
                    indexing12.RuntimeDescriptorArray != 0;
                partiallyBound = bindless && !options.DisablePartiallyBoundDescriptors && indexing12.PartiallyBound != 0;
                updateAfterBind = bindless && !options.DisableUpdateAfterBindDescriptors && indexing12.SampledImageUpdate != 0;
                variableCount = bindless && indexing12.VariableCount != 0;
                bool updateUnused = bindless && indexing12.UpdateUnused != 0;
                bool mirrorClamp12 = indexing12.SamplerMirrorClampToEdge != 0;
                shaderOutputLayer = indexing12.ShaderOutputLayer != 0;
                shaderOutputViewportIndex = indexing12.ShaderOutputViewportIndex != 0;

                if (bindless || counted || mirrorClamp12 || shaderOutputLayer || shaderOutputViewportIndex)
                {
                    indexing12 = new VkPhysicalDeviceVulkan12Features
                    {
                        SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,
                        SamplerMirrorClampToEdge = mirrorClamp12 ? 1u : 0u,
                        DrawIndirectCount = counted ? 1u : 0u,
                        DescriptorIndexing = bindless && indexing12.DescriptorIndexing != 0 ? 1u : 0u,
                        SampledImageNonUniform = bindless ? 1u : 0u,
                        RuntimeDescriptorArray = bindless ? 1u : 0u,
                        PartiallyBound = partiallyBound ? 1u : 0u,
                        SampledImageUpdate = updateAfterBind ? 1u : 0u,
                        VariableCount = variableCount ? 1u : 0u,
                        UpdateUnused = updateUnused ? 1u : 0u,
                        ShaderOutputViewportIndex = shaderOutputViewportIndex ? 1u : 0u,
                        ShaderOutputLayer = shaderOutputLayer ? 1u : 0u
                    };
                    deviceCreatePNext = &indexing12;
                    supportsMirrorClamp = mirrorClamp12;
                }
            }
            else
            {
                if (deviceExtensions.Contains(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME))
                {
                    enabledDeviceExts.Add(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME);
                    supportsMirrorClamp = true;
                }
                if (hasViewportIndexLayerExt)
                {
                    enabledDeviceExts.Add(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);
                    shaderOutputLayer = true;
                }
                if (!options.DisableDrawIndirectCount && hasDrawIndirectCountExt &&
                    enabledFeatures.MultiDrawIndirect != 0 && selectedProps.Limits.MaxDrawIndirectCount > 1)
                {
                    enabledDeviceExts.Add(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
                    counted = true;
                }
                if (!options.DisableBindlessTextures && hasDescriptorIndexingExt && inst.GetPhysicalDeviceFeatures2 != null)
                {
                    var query = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &indexingExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &query);
                    bindless = enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0 &&
                        indexingExt.ShaderSampledImageArrayNonUniformIndexing != 0 &&
                        indexingExt.RuntimeDescriptorArray != 0;
                    if (bindless)
                    {
                        partiallyBound = !options.DisablePartiallyBoundDescriptors && indexingExt.DescriptorBindingPartiallyBound != 0;
                        updateAfterBind = !options.DisableUpdateAfterBindDescriptors && indexingExt.DescriptorBindingSampledImageUpdateAfterBind != 0;
                        variableCount = indexingExt.DescriptorBindingVariableDescriptorCount != 0;
                        bool updateUnused = indexingExt.DescriptorBindingUpdateUnusedWhilePending != 0;
                        if (deviceExtensions.Contains(VK_KHR_MAINTENANCE_3_EXTENSION_NAME))
                        {
                            enabledDeviceExts.Add(VK_KHR_MAINTENANCE_3_EXTENSION_NAME);
                        }
                        enabledDeviceExts.Add(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
                        indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES,
                            ShaderSampledImageArrayNonUniformIndexing = 1u,
                            RuntimeDescriptorArray = 1u,
                            DescriptorBindingPartiallyBound = partiallyBound ? 1u : 0u,
                            DescriptorBindingSampledImageUpdateAfterBind = updateAfterBind ? 1u : 0u,
                            DescriptorBindingVariableDescriptorCount = variableCount ? 1u : 0u,
                            DescriptorBindingUpdateUnusedWhilePending = updateUnused ? 1u : 0u
                        };
                        deviceCreatePNext = &indexingExt;
                    }
                }
            }

            if (!options.DisableZeroCopyPresentation)
            {
                void AddDevExtIfPresent(string extName)
                {
                    if (deviceExtensions.Contains(extName) && !enabledDeviceExts.Contains(extName))
                    {
                        enabledDeviceExts.Add(extName);
                    }
                }

                AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_EXTENSION_NAME);

                if (OperatingSystem.IsWindows())
                {
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_WIN32_EXTENSION_NAME);
                }
                else if (OperatingSystem.IsLinux())
                {
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME);
                }
            }

            byte** ppDevExts = null;
            if (enabledDeviceExts.Count > 0)
            {
                nint devExtArrayMem = Marshal.AllocHGlobal(checked(enabledDeviceExts.Count * sizeof(nint)));
                stringAllocs.Add(devExtArrayMem);
                ppDevExts = (byte**)devExtArrayMem;
                for (int i = 0; i < enabledDeviceExts.Count; i++)
                {
                    ppDevExts[i] = AllocAsciiString(enabledDeviceExts[i], stringAllocs);
                }
            }

            var deviceInfo = new VkDeviceCreateInfo
            {
                PNext = deviceCreatePNext,
                SType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                QueueCreateInfoCount = 1,
                PQueueCreateInfos = &queueInfo,
                EnabledExtensionCount = (uint)enabledDeviceExts.Count,
                PpEnabledExtensionNames = ppDevExts,
                PEnabledFeatures = &enabledFeatures
            };

            CheckResult(inst.CreateDevice(physicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
            dev = new DeviceDispatch(inst.GetDeviceProcAddr, device);

            nint queue = 0;
            dev.GetDeviceQueue(device, queueFamilyIndex, 0, &queue);

            var cmdPoolInfo = new VkCommandPoolCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                Flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                QueueFamilyIndex = queueFamilyIndex
            };
            CheckResult(dev.CreateCommandPool(device, &cmdPoolInfo, null, &commandPool), "vkCreateCommandPool");

            var cmdAllocInfo = new VkCommandBufferAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                CommandPool = commandPool,
                Level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                CommandBufferCount = CommandRingSlots
            };
            var commandBuffers = new nint[CommandRingSlots];
            fixed (nint* pCmds = commandBuffers)
            {
                CheckResult(dev.AllocateCommandBuffers(device, &cmdAllocInfo, pCmds), "vkAllocateCommandBuffers");
            }

            var fenceInfo = new VkFenceCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO
            };
            for (int i = 0; i < CommandRingSlots; i++)
            {
                ulong f = 0;
                CheckResult(dev.CreateFence(device, &fenceInfo, null, &f), "vkCreateFence");
                submitFences[i] = f;
            }

            var pipelineCacheUuid = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                pipelineCacheUuid[i] = selectedProps.PipelineCacheUUID[i];
            }

            byte[]? initialCacheData = TryLoadValidatedPipelineCacheData(
                GetDefaultPipelineCachePath(),
                selectedProps.VendorID,
                selectedProps.DeviceID,
                pipelineCacheUuid);

            nuint loadedPipelineCacheSize = 0;
            if (initialCacheData != null && initialCacheData.Length > 0)
            {
                fixed (byte* pCacheData = initialCacheData)
                {
                    var cacheInfo = new VkPipelineCacheCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO,
                        InitialDataSize = (nuint)initialCacheData.Length,
                        PInitialData = pCacheData
                    };
                    if (dev.CreatePipelineCache(device, &cacheInfo, null, &pipelineCache) != VK_SUCCESS || pipelineCache == 0)
                    {
                        var emptyInfo = new VkPipelineCacheCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO
                        };
                        CheckResult(dev.CreatePipelineCache(device, &emptyInfo, null, &pipelineCache), "vkCreatePipelineCache(Fallback)");
                    }
                    else
                    {
                        loadedPipelineCacheSize = (nuint)initialCacheData.Length;
                    }
                }
            }
            else
            {
                var cacheInfo = new VkPipelineCacheCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO
                };
                CheckResult(dev.CreatePipelineCache(device, &cacheInfo, null, &pipelineCache), "vkCreatePipelineCache");
            }

            VkPhysicalDeviceMemoryProperties memProps = default;
            inst.GetPhysicalDeviceMemoryProperties(physicalDevice, &memProps);

            var enabledExtSet = new HashSet<string>(enabledDeviceExts, StringComparer.Ordinal);
            var zeroCopyCaps = VulkanZeroCopyInterop.ProbeCapabilities(
                inst,
                physicalDevice,
                dev,
                enabledExtSet,
                options.DisableZeroCopyPresentation);

            var caps = BuildCapabilities(inst, physicalDevice, selectedProps, enabledFeatures, supportsComputeQueue,
                supportsMirrorClamp, bindless, counted && dev.CmdDrawIndexedIndirectCount != null, asyncCompute,
                partiallyBound, updateAfterBind, variableCount, indexingProps, hasIndexingProps, shaderOutputLayer,
                zeroCopyCaps);

            var ctx = new VulkanContext(
                instance,
                inst,
                physicalDevice,
                device,
                dev,
                queue,
                queueFamilyIndex,
                commandPool,
                commandBuffers,
                submitFences,
                pipelineCache,
                loadedPipelineCacheSize,
                selectedProps.VendorID,
                selectedProps.DeviceID,
                pipelineCacheUuid,
                memProps,
                caps,
                zeroCopyCaps)
            {
                TimestampValidBits = families[queueFamilyIndex].TimestampValidBits
            };

            // Create initial descriptor pools eagerly (persistent + fast resettable transient batch pools per ring slot)
            ctx.CreateDescriptorPoolInternal(default);
            for (int i = 0; i < CommandRingSlots; i++)
            {
                ctx.CreateTransientDescriptorPoolInternal(i, default);
            }
            return ctx;
        }
        catch
        {
            if (dev != null && device != 0)
            {
                _ = dev.DeviceWaitIdle(device);
                if (pipelineCache != 0) dev.DestroyPipelineCache(device, pipelineCache, null);
                for (int i = 0; i < submitFences.Length; i++)
                {
                    if (submitFences[i] != 0) dev.DestroyFence(device, submitFences[i], null);
                }
                if (commandPool != 0) dev.DestroyCommandPool(device, commandPool, null);
                dev.DestroyDevice(device, null);
            }
            if (inst != null && instance != 0)
            {
                inst.DestroyInstance(instance, null);
            }
            throw;
        }
        finally
        {
            foreach (nint mem in stringAllocs)
            {
                Marshal.FreeHGlobal(mem);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Physical device selection & capability probing
    // -------------------------------------------------------------------------

    private static bool TrySelectPhysicalDevice(
        InstanceDispatch inst,
        nint[] physicalDevices,
        bool preferSoftware,
        long? preferredAdapterLuid,
        out nint selectedDevice,
        out uint selectedQueueFamily,
        out bool selectedSupportsCompute,
        out VkPhysicalDeviceProperties selectedProps,
        out VkPhysicalDeviceFeatures selectedFeatures,
        out HashSet<string> selectedExtensions)
    {
        selectedDevice = 0;
        selectedQueueFamily = 0;
        selectedSupportsCompute = false;
        selectedProps = default;
        selectedFeatures = default;
        selectedExtensions = new HashSet<string>(StringComparer.Ordinal);
        int bestScore = int.MinValue;

        foreach (nint candidate in physicalDevices)
        {
            VkPhysicalDeviceProperties props = default;
            inst.GetPhysicalDeviceProperties(candidate, &props);

            VkPhysicalDeviceFeatures features = default;
            inst.GetPhysicalDeviceFeatures(candidate, &features);

            uint qCount = 0;
            inst.GetPhysicalDeviceQueueFamilyProperties(candidate, &qCount, null);
            if (qCount == 0)
            {
                continue;
            }

            var qProps = new VkQueueFamilyProperties[qCount];
            fixed (VkQueueFamilyProperties* pQ = qProps)
            {
                inst.GetPhysicalDeviceQueueFamilyProperties(candidate, &qCount, pQ);
            }

            int bestQueue = -1;
            bool queueHasCompute = false;
            for (int q = 0; q < qCount; q++)
            {
                if (qProps[q].QueueCount == 0)
                {
                    continue;
                }
                uint flags = qProps[q].QueueFlags;
                if ((flags & (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT)) == (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT))
                {
                    bestQueue = q;
                    queueHasCompute = true;
                    break;
                }
                if ((flags & VK_QUEUE_GRAPHICS_BIT) != 0 && bestQueue < 0)
                {
                    bestQueue = q;
                }
            }

            if (bestQueue < 0)
            {
                continue;
            }

            string name = ReadFixedUtf8(props.DeviceName, 256);
            bool isSoftware = IsSoftwareDevice(props.DeviceType, name);

            if (preferSoftware && !isSoftware)
            {
                continue;
            }

            int score = props.DeviceType switch
            {
                VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU => 4000,
                VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU => 3000,
                VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU => 2000,
                VK_PHYSICAL_DEVICE_TYPE_OTHER => isSoftware ? 500 : 1000,
                VK_PHYSICAL_DEVICE_TYPE_CPU => 500,
                _ => 100
            };

            if (props.ApiVersion >= VK_API_VERSION_1_2) score += 250;
            else if (props.ApiVersion >= VK_API_VERSION_1_1) score += 200;
            if (queueHasCompute) score += 100;
            if (features.TextureCompressionBC != 0) score += 50;
            if (features.GeometryShader != 0) score += 20;
            if (features.TessellationShader != 0) score += 20;
            if (features.IndependentBlend != 0) score += 10;

            if (preferredAdapterLuid.HasValue && preferredAdapterLuid.Value != 0L)
            {
                VulkanZeroCopyInterop.QueryPhysicalDeviceIdentity(
                    inst,
                    candidate,
                    out _,
                    out _,
                    out long candidateLuid,
                    out bool candidateLuidValid);
                if (candidateLuidValid && candidateLuid == preferredAdapterLuid.Value)
                {
                    score += 10000;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                selectedDevice = candidate;
                selectedQueueFamily = (uint)bestQueue;
                selectedSupportsCompute = queueHasCompute;
                selectedProps = props;
                selectedFeatures = features;
                selectedExtensions = QueryDeviceExtensions(inst, candidate);
            }
        }

        return selectedDevice != 0;
    }

    private static HashSet<string> QueryDeviceExtensions(InstanceDispatch inst, nint physicalDevice)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        if (inst.EnumerateDeviceExtensionProperties(physicalDevice, null, &count, null) != VK_SUCCESS || count == 0)
        {
            return result;
        }
        var exts = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* pExts = exts)
        {
            if (inst.EnumerateDeviceExtensionProperties(physicalDevice, null, &count, pExts) == VK_SUCCESS)
            {
                for (int i = 0; i < count; i++)
                {
                    result.Add(ReadFixedUtf8(pExts[i].ExtensionName, 256));
                }
            }
        }
        return result;
    }

    private static VulkanContextCapabilities BuildCapabilities(
        InstanceDispatch inst,
        nint physicalDevice,
        VkPhysicalDeviceProperties props,
        VkPhysicalDeviceFeatures enabledFeatures,
        bool supportsComputeQueue,
        bool supportsMirrorClamp,
        bool bindless, bool counted, bool asyncCompute,
        bool partiallyBound, bool updateAfterBind, bool variableCount,
        in VkPhysicalDeviceDescriptorIndexingProperties indexingProps,
        bool hasIndexingProps,
        bool supportsShaderOutputLayer,
        VulkanZeroCopyCapabilities zeroCopyCaps)
    {
        string deviceName = ReadFixedUtf8(props.DeviceName, 256);
        bool isSoftware = IsSoftwareDevice(props.DeviceType, deviceName);

        uint msaaMask = props.Limits.FramebufferColorSampleCounts & props.Limits.FramebufferDepthSampleCounts;
        int maxMsaa = 1;
        if ((msaaMask & VK_SAMPLE_COUNT_16_BIT) != 0) maxMsaa = 16;
        else if ((msaaMask & VK_SAMPLE_COUNT_8_BIT) != 0) maxMsaa = 8;
        else if ((msaaMask & VK_SAMPLE_COUNT_4_BIT) != 0) maxMsaa = 4;
        else if ((msaaMask & VK_SAMPLE_COUNT_2_BIT) != 0) maxMsaa = 2;

        bool HasOptimalFeature(uint format, uint requiredFlags)
        {
            VkFormatProperties fp = default;
            inst.GetPhysicalDeviceFormatProperties(physicalDevice, format, &fp);
            return (fp.OptimalTilingFeatures & requiredFlags) == requiredFlags;
        }

        uint maxDrawIndirectCount = enabledFeatures.MultiDrawIndirect != 0 && props.Limits.MaxDrawIndirectCount > 1
            ? props.Limits.MaxDrawIndirectCount
            : 0u;
        int maxBindlessTextures = ComputeMaxBindlessTextures(bindless, updateAfterBind, props.Limits, indexingProps, hasIndexingProps);
        bool effectiveBindless = bindless && maxBindlessTextures > 0;

        return new VulkanContextCapabilities(
            ApiMajor: (int)ApiVersionMajor(props.ApiVersion),
            ApiMinor: (int)ApiVersionMinor(props.ApiVersion),
            ApiPatch: (int)ApiVersionPatch(props.ApiVersion),
            DeviceName: deviceName,
            VendorId: props.VendorID,
            DeviceId: props.DeviceID,
            DeviceType: props.DeviceType,
            IsSoftwareRenderer: isSoftware,
            SupportsCompute: supportsComputeQueue,
            SupportsGeometryShader: enabledFeatures.GeometryShader != 0,
            SupportsTessellationShader: enabledFeatures.TessellationShader != 0,
            SupportsDepthClamp: enabledFeatures.DepthClamp != 0,
            SupportsAnisotropy: enabledFeatures.SamplerAnisotropy != 0,
            MaxAnisotropy: Math.Max(1f, props.Limits.MaxSamplerAnisotropy),
            SupportsTextureCompressionBc: enabledFeatures.TextureCompressionBC != 0,
            DrawIndirectCount: counted && maxDrawIndirectCount > 1,
            AsyncCompute: asyncCompute,
            BindlessTextures: effectiveBindless,
            MultiDrawIndirect: maxDrawIndirectCount > 1,
            DrawIndirectFirstInstance: enabledFeatures.DrawIndirectFirstInstance != 0,
            SupportsIndependentBlend: enabledFeatures.IndependentBlend != 0,
            SupportsFragmentStoresAndAtomics: enabledFeatures.FragmentStoresAndAtomics != 0,
            SupportsMirrorClampToEdge: supportsMirrorClamp,
            MaxColorAttachments: (int)Math.Max(1u, props.Limits.MaxColorAttachments),
            MaxMsaaSamples: maxMsaa,
            SupportsD24UnormS8Uint: HasOptimalFeature(VK_FORMAT_D24_UNORM_S8_UINT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsD32SfloatS8Uint: HasOptimalFeature(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsD32Sfloat: HasOptimalFeature(VK_FORMAT_D32_SFLOAT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsR5G6B5: HasOptimalFeature(VK_FORMAT_R5G6B5_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsB4G4R4A4: HasOptimalFeature(VK_FORMAT_B4G4R4A4_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsR4G4B4A4: HasOptimalFeature(VK_FORMAT_R4G4B4A4_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsPartiallyBoundDescriptors: effectiveBindless && partiallyBound,
            SupportsUpdateAfterBindSampledImages: effectiveBindless && updateAfterBind,
            SupportsVariableDescriptorCount: effectiveBindless && variableCount,
            MaxBindlessTextures: maxBindlessTextures,
            MaxDrawIndirectCount: maxDrawIndirectCount,
            SupportsShaderOutputLayer: supportsShaderOutputLayer,
            SupportsZeroCopyPresentation: zeroCopyCaps.IsSupported,
            ZeroCopyHandleType: zeroCopyCaps.PrimaryHandleType,
            SupportsZeroCopyExternalSemaphores: zeroCopyCaps.SupportsExternalSemaphores,
            SupportsDmaBufExport: zeroCopyCaps.SupportsDmaBufExport);
    }

    private static int ComputeMaxBindlessTextures(
        bool bindless,
        bool updateAfterBind,
        in VkPhysicalDeviceLimits limits,
        in VkPhysicalDeviceDescriptorIndexingProperties indexingProps,
        bool hasIndexingProps)
    {
        if (!bindless)
        {
            return 0;
        }

        uint maxSampledPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageDescriptorUpdateAfterBindSampledImages > 0
            ? indexingProps.MaxPerStageDescriptorUpdateAfterBindSampledImages
            : limits.MaxPerStageDescriptorSampledImages;
        uint maxSampledPerSet = updateAfterBind && hasIndexingProps && indexingProps.MaxDescriptorSetUpdateAfterBindSampledImages > 0
            ? indexingProps.MaxDescriptorSetUpdateAfterBindSampledImages
            : limits.MaxDescriptorSetSampledImages;
        uint maxSamplersPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageDescriptorUpdateAfterBindSamplers > 0
            ? indexingProps.MaxPerStageDescriptorUpdateAfterBindSamplers
            : limits.MaxPerStageDescriptorSamplers;
        uint maxSamplersPerSet = updateAfterBind && hasIndexingProps && indexingProps.MaxDescriptorSetUpdateAfterBindSamplers > 0
            ? indexingProps.MaxDescriptorSetUpdateAfterBindSamplers
            : limits.MaxDescriptorSetSamplers;
        uint maxResourcesPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageUpdateAfterBindResources > 0
            ? indexingProps.MaxPerStageUpdateAfterBindResources
            : limits.MaxPerStageResources;

        uint limit = Math.Min(maxResourcesPerStage,
            Math.Min(Math.Min(maxSampledPerStage, maxSampledPerSet),
                     Math.Min(maxSamplersPerStage, maxSamplersPerSet)));
        if (updateAfterBind && hasIndexingProps && indexingProps.MaxUpdateAfterBindDescriptorsInAllPools > 0)
        {
            limit = Math.Min(limit, indexingProps.MaxUpdateAfterBindDescriptorsInAllPools);
        }
        return (int)Math.Min(limit, (uint)int.MaxValue);
    }

    private static bool IsSoftwareDevice(uint deviceType, string deviceName)
    {
        if (deviceType == VK_PHYSICAL_DEVICE_TYPE_CPU)
        {
            return true;
        }
        return deviceName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("lavapipe", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("swiftshader", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("software", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEnvEnabled(string envVar)
    {
        string? raw = Environment.GetEnvironmentVariable(envVar)?.Trim();
        return raw is "1" or "true" or "TRUE" or "True" or "yes" or "YES" or "on" or "ON";
    }

    // -------------------------------------------------------------------------
    // Thread-safe context scoping (re-entrant)
    // -------------------------------------------------------------------------

    internal IDisposable EnterScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Monitor.Enter(_sync);
        _scopeDepth++;
        return new ScopeGuard(this);
    }

    private void ExitScope()
    {
        _scopeDepth--;
        Monitor.Exit(_sync);
    }

    private sealed class ScopeGuard(VulkanContext owner) : IDisposable
    {
        private VulkanContext? _owner = owner;

        public void Dispose()
        {
            var o = Interlocked.Exchange(ref _owner, null);
            o?.ExitScope();
        }
    }

    // -------------------------------------------------------------------------
    // Memory, Buffer, Image, ShaderModule, Descriptor & Command helpers
    // -------------------------------------------------------------------------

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

        // Copy to a 4-byte-aligned uint[] buffer to guarantee strict alignment on all architectures.
        uint[] words = new uint[spirvBytes.Length / 4];
        MemoryMarshal.Cast<byte, uint>(spirvBytes).CopyTo(words);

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

    internal (ulong Pool, ulong Set) AllocateDescriptorSet(ulong setLayout, VulkanDescriptorCounts required = default, bool updateAfterBind = false)
    {
        var poolList = updateAfterBind ? _updateAfterBindPools : _descriptorPools;
        if (poolList.Count == 0)
        {
            if (updateAfterBind) CreateUpdateAfterBindPoolInternal(required);
            else CreateDescriptorPoolInternal(required);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ulong pool = poolList[^1];
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layoutLocal
            };

            ulong set = 0;
            int res = _dev.AllocateDescriptorSets(_device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                return (pool, set);
            }
            if ((res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL) && attempt == 0)
            {
                if (updateAfterBind) CreateUpdateAfterBindPoolInternal(required);
                else CreateDescriptorPoolInternal(required);
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets");
        }

        throw new InvalidOperationException("Failed to allocate Vulkan descriptor set.");
    }

    internal ulong AllocateTransientDescriptorSet(ulong setLayout, VulkanDescriptorCounts required = default)
    {
        int slot = _activeCommandSlot;
        var pools = _transientDescriptorPoolsBySlot[slot];
        while (true)
        {
            int activeIdx = _activeTransientPoolIndexBySlot[slot];
            if (activeIdx >= pools.Count)
            {
                CreateTransientDescriptorPoolInternal(slot, required);
            }

            ulong pool = pools[activeIdx];
            ulong layoutLocal = setLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                DescriptorPool = pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layoutLocal
            };

            ulong set = 0;
            int res = _dev.AllocateDescriptorSets(_device, &allocInfo, &set);
            if (res == VK_SUCCESS)
            {
                if (_usedTransientPoolCountBySlot[slot] <= activeIdx)
                {
                    _usedTransientPoolCountBySlot[slot] = activeIdx + 1;
                }
                return set;
            }
            if (res == VK_ERROR_OUT_OF_POOL_MEMORY || res == VK_ERROR_FRAGMENTED_POOL)
            {
                _activeTransientPoolIndexBySlot[slot]++;
                continue;
            }
            CheckResult(res, "vkAllocateDescriptorSets(Transient)");
        }
    }

    internal void ResetTransientDescriptorPools() => ResetTransientDescriptorPoolsForSlot(_activeCommandSlot);

    private void ResetTransientDescriptorPoolsForSlot(int slot)
    {
        var pools = _transientDescriptorPoolsBySlot[slot];
        int used = _usedTransientPoolCountBySlot[slot];
        for (int i = 0; i < used; i++)
        {
            CheckResult(_dev.ResetDescriptorPool(_device, pools[i], 0), "vkResetDescriptorPool(Transient)");
        }
        _activeTransientPoolIndexBySlot[slot] = 0;
        _usedTransientPoolCountBySlot[slot] = 0;
    }

    internal void FreeDescriptorSet(ulong pool, ulong set)
    {
        if (pool == 0 || set == 0)
        {
            return;
        }
        ulong local = set;
        _ = _dev.FreeDescriptorSets(_device, pool, 1, &local);
    }

    private ulong CreateDescriptorPoolWithFlags(uint flags, uint maxSets, VulkanDescriptorCounts required)
    {
        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[7];
        sizes[0] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, DescriptorCount = Math.Max(2048u, required.UniformBuffers) };
        sizes[1] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, DescriptorCount = Math.Max(2048u, required.DynamicUniformBuffers) };
        sizes[2] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, DescriptorCount = Math.Max(2048u, required.SampledImages) };
        sizes[3] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_SAMPLER, DescriptorCount = Math.Max(2048u, required.Samplers) };
        sizes[4] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, DescriptorCount = Math.Max(2048u, required.CombinedImageSamplers) };
        sizes[5] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, DescriptorCount = Math.Max(1024u, required.StorageBuffers) };
        sizes[6] = new VkDescriptorPoolSize { Type = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, DescriptorCount = Math.Max(1024u, required.StorageImages) };

        var poolInfo = new VkDescriptorPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
            Flags = flags,
            MaxSets = maxSets,
            PoolSizeCount = 7,
            PPoolSizes = sizes
        };

        ulong pool = 0;
        CheckResult(_dev.CreateDescriptorPool(_device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        return pool;
    }

    private void CreateDescriptorPoolInternal(VulkanDescriptorCounts required) =>
        _descriptorPools.Add(CreateDescriptorPoolWithFlags(VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT, 512u, required));

    private void CreateTransientDescriptorPoolInternal(int slot, VulkanDescriptorCounts required) =>
        _transientDescriptorPoolsBySlot[slot].Add(CreateDescriptorPoolWithFlags(0u, 1024u, required));

    private void CreateUpdateAfterBindPoolInternal(VulkanDescriptorCounts required) =>
        _updateAfterBindPools.Add(CreateDescriptorPoolWithFlags(
            VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT | VK_DESCRIPTOR_POOL_CREATE_UPDATE_AFTER_BIND_BIT,
            256u,
            required));

    internal bool IsBatchSeqInFlight(ulong batchSeq)
    {
        if (batchSeq == 0)
        {
            return false;
        }
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i] && _slotBatchSeq[i] == batchSeq)
            {
                return true;
            }
        }
        return false;
    }

    internal void WaitForBatchSeqIfInFlight(ulong batchSeq)
    {
        if (batchSeq == 0)
        {
            return;
        }
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i] && _slotBatchSeq[i] == batchSeq)
            {
                WaitSlotFenceIfInFlight(i);
            }
        }
    }

    internal void WaitAllInFlightSubmits()
    {
        for (int i = 0; i < CommandRingSlots; i++)
        {
            WaitSlotFenceIfInFlight(i);
        }
    }

    internal void WaitQueueIdle()
    {
        if (_queue != 0 && _dev.QueueWaitIdle != null)
        {
            _ = _dev.QueueWaitIdle(_queue);
        }
    }

    private void WaitSlotFenceIfInFlight(int slot)
    {
        if (!_slotInFlight[slot])
        {
            return;
        }
        WaitForSubmitFence(slot);
    }

    private void WaitForSubmitFence(int slot)
    {
        ulong fence = _submitFences[slot];
        var profiler = ActiveProfiler;
        long start = profiler != null ? Stopwatch.GetTimestamp() : 0;
        int result = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue);
        if (profiler != null)
        {
            profiler.WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        CheckResult(result, "vkWaitForFences");
        _gpuWaitCount++;
        ulong completedSeq = _slotBatchSeq[slot];
        _slotInFlight[slot] = false;
        _slotBatchSeq[slot] = 0;
        ResetTransientDescriptorPoolsForSlot(slot);
        OnSlotCompleted?.Invoke(slot, completedSeq);
    }

    internal int PrepareCommandSlot()
    {
        // A draw can allocate descriptors before it begins the primary command buffer.
        // Retire the previous submission before touching any resource in this slot.
        if (!CanBeginOneShot()) WaitForSubmitFence(_activeCommandSlot);
        return _activeCommandSlot;
    }

    internal nint BeginOneShot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int slot = PrepareCommandSlot();

        nint cmd = _commandBuffers[slot];
        CheckResult(_dev.ResetCommandBuffer(cmd, 0), "vkResetCommandBuffer");
        var beginInfo = new VkCommandBufferBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
            Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT
        };
        CheckResult(_dev.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer");
        return cmd;
    }

    internal void EndAndSubmitOneShot(ulong batchSeq = 0) =>
        EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: true, batchSeq: batchSeq);

    internal int EndAndSubmitOneShotAsync(ulong batchSeq)
    {
        int slot = _activeCommandSlot;
        try
        {
            EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: false, batchSeq: batchSeq);
        }
        catch
        {
            // Image layouts were tracked while recording and may no longer match the device.
            _submissionFailed = true;
            throw;
        }
        return slot;
    }

    internal bool CanBeginOneShot()
    {
        if (_submissionFailed)
            throw new InvalidOperationException("Vulkan submission failed. Recreate the device before recording more commands.");
        return TryCompleteSubmit(_activeCommandSlot, _slotBatchSeq[_activeCommandSlot]);
    }

    internal bool TryCompleteSubmit(int slot, ulong batchSeq)
    {
        if (!_slotInFlight[slot] || _slotBatchSeq[slot] != batchSeq)
        {
            return true;
        }
        ulong fence = _submitFences[slot];
        int result = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, 0);
        if (result == VK_TIMEOUT)
        {
            return false;
        }
        CheckResult(result, "vkWaitForFences(async readback)");
        ulong completedSeq = _slotBatchSeq[slot];
        _slotInFlight[slot] = false;
        _slotBatchSeq[slot] = 0;
        ResetTransientDescriptorPoolsForSlot(slot);
        OnSlotCompleted?.Invoke(slot, completedSeq);
        return true;
    }

    internal void PollCompletedSlots()
    {
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i])
            {
                _ = TryCompleteSubmit(i, _slotBatchSeq[i]);
            }
        }
    }

    // Consume a binary semaphore without recording a new frame or waiting on the host.
    internal void EnqueueSemaphoreWait(ulong semaphore)
    {
        uint stage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
        var submit = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &semaphore,
            PWaitDstStageMask = &stage
        };
        CheckResult(_dev.QueueSubmit(_queue, 1, &submit, 0), "vkQueueSubmit(presentation wait)");
        _submissionCount++;
    }

    internal void EndAndSubmitOneShotWithSync(ulong waitSemaphore, uint waitStageMask, ulong signalSemaphore, bool waitForFence, ulong batchSeq = 0)
    {
        int slot = _activeCommandSlot;
        nint cmd = _commandBuffers[slot];
        CheckResult(_dev.EndCommandBuffer(cmd), "vkEndCommandBuffer");

        ulong fence = _submitFences[slot];
        CheckResult(_dev.ResetFences(_device, 1, &fence), "vkResetFences");

        ulong localWaitSem = waitSemaphore;
        uint localWaitStage = waitStageMask != 0 ? waitStageMask : VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        ulong localSignalSem = signalSemaphore;

        var submit = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = localWaitSem != 0 ? 1u : 0u,
            PWaitSemaphores = localWaitSem != 0 ? &localWaitSem : null,
            PWaitDstStageMask = localWaitSem != 0 ? &localWaitStage : null,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
            SignalSemaphoreCount = localSignalSem != 0 ? 1u : 0u,
            PSignalSemaphores = localSignalSem != 0 ? &localSignalSem : null
        };
        CheckResult(_dev.QueueSubmit(_queue, 1, &submit, fence), "vkQueueSubmit");
        _submissionCount++;

        if (waitForFence)
        {
            WaitForSubmitFence(slot);
        }
        else
        {
            _slotInFlight[slot] = true;
            _slotBatchSeq[slot] = batchSeq;
            _activeCommandSlot = (slot + 1) % CommandRingSlots;
        }
    }

    internal void ExecuteOneShot(Action<nint> recordCommands)
    {
        nint cmd = BeginOneShot();
        recordCommands(cmd);
        EndAndSubmitOneShot();
    }

    internal void TransitionImageLayout(
        nint cmd,
        ulong image,
        uint aspectMask,
        uint oldLayout,
        uint newLayout,
        uint mipLevels,
        uint layerCount,
        uint baseMipLevel = 0,
        uint baseArrayLayer = 0)
    {
        if (oldLayout == newLayout)
        {
            return;
        }

        (uint srcStage, uint srcAccess) = LayoutToStageAccess(oldLayout, isSource: true);
        (uint dstStage, uint dstAccess) = LayoutToStageAccess(newLayout, isSource: false);

        var barrier = new VkImageMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Image = image,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = baseMipLevel,
                LevelCount = mipLevels,
                BaseArrayLayer = baseArrayLayer,
                LayerCount = layerCount
            }
        };

        _dev.CmdPipelineBarrier(cmd, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
    }

    internal static (uint Stage, uint Access) LayoutToStageAccess(uint layout, bool isSource) => layout switch
    {
        VK_IMAGE_LAYOUT_UNDEFINED => (VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0u),
        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL => (VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT),
        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL => (VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_READ_BIT),
        VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
            VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_SHADER_READ_BIT),
        VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            VK_ACCESS_SHADER_READ_BIT),
        VK_IMAGE_LAYOUT_GENERAL => (
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            isSource
                ? VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT
                : VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT),
        _ => (VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT)
    };

    // -------------------------------------------------------------------------
    // Persistent VkPipelineCache Helpers
    // -------------------------------------------------------------------------

    internal static string GetDefaultPipelineCachePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "VulkanPipelineCache.bin");

    internal static bool IsValidPipelineCacheHeader(
        ReadOnlySpan<byte> data,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        if (data.Length < 32 || expectedUuid.Length < 16)
        {
            return false;
        }
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint headerVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint vendorId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint deviceId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        if (headerLength < 32 || headerLength > (uint)data.Length || headerVersion != 1u)
        {
            return false;
        }
        if (vendorId != expectedVendorId || deviceId != expectedDeviceId)
        {
            return false;
        }
        return data.Slice(16, 16).SequenceEqual(expectedUuid.Slice(0, 16));
    }

    internal static byte[]? TryLoadValidatedPipelineCacheData(
        string cachePath,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(cachePath) || !File.Exists(cachePath))
            {
                return null;
            }
            byte[] bytes = File.ReadAllBytes(cachePath);
            return IsValidPipelineCacheHeader(bytes, expectedVendorId, expectedDeviceId, expectedUuid)
                ? bytes
                : null;
        }
        catch
        {
            return null;
        }
    }

    private byte[]? ExtractPipelineCacheData(bool onlyIfDirtyOrGrown)
    {
        if (_device == 0 || _pipelineCache == 0 || _dev.GetPipelineCacheData == null)
        {
            return null;
        }
        try
        {
            nuint dataSize = 0;
            if (_dev.GetPipelineCacheData(_device, _pipelineCache, &dataSize, null) != VK_SUCCESS || dataSize < 32)
            {
                return null;
            }
            if (onlyIfDirtyOrGrown && Volatile.Read(ref _pipelineCacheDirty) == 0 && dataSize <= _loadedPipelineCacheSize)
            {
                return null;
            }
            byte[] data = new byte[checked((int)dataSize)];
            fixed (byte* pData = data)
            {
                nuint written = dataSize;
                if (_dev.GetPipelineCacheData(_device, _pipelineCache, &written, pData) != VK_SUCCESS || written < 32)
                {
                    return null;
                }
                if ((int)written < data.Length)
                {
                    Array.Resize(ref data, (int)written);
                }
            }

            return IsValidPipelineCacheHeader(data, _vendorId, _deviceId, _pipelineCacheUuid)
                ? data
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool WritePipelineCacheAtomically(byte[] data, string targetPath)
    {
        try
        {
            lock (s_pipelineCacheWriteLock)
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tempPath, data);
                File.Move(tempPath, targetPath, overwrite: true);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    internal bool TrySavePipelineCache(string? cachePathOverride = null)
    {
        byte[]? data = ExtractPipelineCacheData(onlyIfDirtyOrGrown: false);
        if (data == null)
        {
            return false;
        }
        string targetPath = string.IsNullOrWhiteSpace(cachePathOverride) ? GetDefaultPipelineCachePath() : cachePathOverride;
        bool saved = WritePipelineCacheAtomically(data, targetPath);
        if (saved)
        {
            Interlocked.Exchange(ref _pipelineCacheDirty, 0);
            _loadedPipelineCacheSize = (nuint)data.Length;
        }
        return saved;
    }

    internal bool TrySavePipelineCacheIfDirty(string? cachePathOverride = null)
    {
        byte[]? data = ExtractPipelineCacheData(onlyIfDirtyOrGrown: true);
        if (data == null)
        {
            return false;
        }
        string targetPath = string.IsNullOrWhiteSpace(cachePathOverride) ? GetDefaultPipelineCachePath() : cachePathOverride;
        bool saved = WritePipelineCacheAtomically(data, targetPath);
        if (saved)
        {
            Interlocked.Exchange(ref _pipelineCacheDirty, 0);
            _loadedPipelineCacheSize = (nuint)data.Length;
        }
        return saved;
    }

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    public void Dispose()
    {
        byte[]? pipelineCacheBytesToSave = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_device != 0)
            {
                _ = _dev.DeviceWaitIdle(_device);
                pipelineCacheBytesToSave = ExtractPipelineCacheData(onlyIfDirtyOrGrown: true);
                _memoryAllocator.Dispose();

                foreach (ulong pool in _descriptorPools)
                {
                    if (pool != 0)
                    {
                        _dev.DestroyDescriptorPool(_device, pool, null);
                    }
                }
                _descriptorPools.Clear();

                for (int s = 0; s < CommandRingSlots; s++)
                {
                    foreach (ulong pool in _transientDescriptorPoolsBySlot[s])
                    {
                        if (pool != 0)
                        {
                            _dev.DestroyDescriptorPool(_device, pool, null);
                        }
                    }
                    _transientDescriptorPoolsBySlot[s].Clear();
                }

                foreach (ulong pool in _updateAfterBindPools)
                {
                    if (pool != 0)
                    {
                        _dev.DestroyDescriptorPool(_device, pool, null);
                    }
                }
                _updateAfterBindPools.Clear();

                if (_pipelineCache != 0) _dev.DestroyPipelineCache(_device, _pipelineCache, null);
                for (int i = 0; i < _submitFences.Length; i++)
                {
                    if (_submitFences[i] != 0) _dev.DestroyFence(_device, _submitFences[i], null);
                }
                if (_commandPool != 0) _dev.DestroyCommandPool(_device, _commandPool, null);
                _dev.DestroyDevice(_device, null);
            }

            if (_instance != 0)
            {
                _inst.DestroyInstance(_instance, null);
            }
        }

        if (pipelineCacheBytesToSave != null)
        {
            string targetPath = GetDefaultPipelineCachePath();
            _ = Task.Run(() => WritePipelineCacheAtomically(pipelineCacheBytesToSave, targetPath));
        }
    }
}
