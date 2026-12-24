using System;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Headless Vulkan 1.1+ logical device context (zero window/surface extensions required).
/// Selects a discrete or integrated GPU by default with automatic CPU/software Vulkan fallback,
/// or deterministic software Vulkan selection when <c>ASSETSTUDIO_VULKAN_SOFTWARE=1</c> is set.
/// Thread-safe across Task.Run ThreadPool hops via re-entrant <see cref="EnterScope"/>.
/// </summary>
internal sealed unsafe partial class VulkanContext : IDisposable
{
    internal const string ForceSoftwareEnvVar = "ASSETSTUDIO_VULKAN_SOFTWARE";

    internal const int CommandRingSlots = 3;

    private readonly object _sync = new();
    private readonly VulkanDescriptorPools _pools;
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
    private bool _idleForDisposal;
    private bool _hasPendingUnfencedWait;
    private ulong _unfencedWaitBatchSeq;

    private readonly ulong _pipelineCache;
    private readonly PersistentShaderDiskCache? _pipelineDiskCache;
    private readonly IShaderArtifactShareHub? _pipelineDiskHub;
    private readonly bool _ownsPipelineDiskCache;
    private readonly string? _pipelineCacheBlobName;
    private readonly ShaderContentDigest _pipelineCacheStampDigest;
    private nuint _loadedPipelineCacheSize;
    private readonly uint _vendorId;
    private readonly uint _deviceId;
    private readonly byte[] _pipelineCacheUuid;
    private readonly VkPhysicalDeviceMemoryProperties _memoryProperties;
    private readonly VkPhysicalDeviceLimits _limits;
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
    internal uint TimestampValidBits { get; init; }
    internal GpuFrameProfiler? ActiveProfiler { get; set; }
    internal ulong PipelineCache => _pipelineCache;
    internal PersistentShaderDiskCache? PipelineDiskCache => _pipelineDiskCache;
    internal IShaderArtifactShareHub? PipelineDiskHub => _pipelineDiskHub;
    internal bool IsPipelineCacheDirty => Volatile.Read(ref _pipelineCacheDirty) != 0;
    internal void MarkPipelineCacheDirty() => Volatile.Write(ref _pipelineCacheDirty, 1);
    internal int TrimEmptyMemorySlabs() => _memoryAllocator.TrimEmptySlabs(includeLastSlab: true);
    internal (int FreedCount, long ReclaimedBytes) TrimEmptyMemorySlabsWithBytes(bool includeLastSlab = true) =>
        _memoryAllocator.TrimEmptySlabsWithBytes(includeLastSlab);
    internal long AllocatedMemoryBytes => _memoryAllocator.TotalAllocatedBytes;
    internal VkPhysicalDeviceMemoryProperties MemoryProperties => _memoryProperties;
    internal VkPhysicalDeviceLimits Limits => _limits;
    internal bool IsUnifiedMemory => Capabilities.IsUnifiedMemory;
    internal GpuMemoryArchitecture MemoryArchitecture => Capabilities.MemoryArchitecture;
    internal bool SupportsMemoryBudget => Capabilities.SupportsMemoryBudget;
    internal int DescriptorPoolCount => _pools.PoolCount;
    internal int TrimIdleDescriptorPools() => _pools.TrimIdlePools(slot => _slotInFlight[slot]);
    internal bool IsSlotInFlight(int slot) => (uint)slot < CommandRingSlots && _slotInFlight[slot];
    internal int ActiveCommandSlot => _activeCommandSlot;
    internal VulkanMemoryAllocator MemoryAllocator => _memoryAllocator;
    internal InstanceDispatch InstanceApi => _inst;
    internal DeviceDispatch Api => _dev;
    internal VulkanContextCapabilities Capabilities { get; }
    internal VulkanZeroCopyCapabilities ZeroCopyCapabilities { get; }
    internal long SubmissionCount => _submissionCount;
    internal long GpuWaitCount => _gpuWaitCount;
    internal void ResetCounters() { _submissionCount = 0; _gpuWaitCount = 0; }

    internal VulkanContext(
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
        VulkanZeroCopyCapabilities zeroCopyCapabilities,
        VkPhysicalDeviceLimits limits = default,
        PersistentShaderDiskCache? pipelineDiskCache = null,
        bool ownsPipelineDiskCache = false,
        string? pipelineCacheBlobName = null,
        ShaderContentDigest pipelineCacheStampDigest = default,
        IShaderArtifactShareHub? pipelineDiskHub = null)
    {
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
        _pipelineDiskCache = pipelineDiskCache;
        _pipelineDiskHub = pipelineDiskHub;
        _ownsPipelineDiskCache = ownsPipelineDiskCache;
        _pipelineCacheBlobName = pipelineCacheBlobName;
        _pipelineCacheStampDigest = pipelineCacheStampDigest;
        _loadedPipelineCacheSize = loadedPipelineCacheSize;
        _vendorId = vendorId;
        _deviceId = deviceId;
        _pipelineCacheUuid = pipelineCacheUuid;
        _memoryProperties = memoryProperties;
        _limits = limits;
        _memoryAllocator = new VulkanMemoryAllocator(device, dev, memoryProperties: memoryProperties, limits: limits);
        Capabilities = capabilities;
        ZeroCopyCapabilities = zeroCopyCapabilities;
        _pools = new VulkanDescriptorPools(device, dev);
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

    internal static VulkanContext Create(VulkanContextOptions options) => VulkanDeviceFactory.Create(options);

    // Thread-safe context scoping (re-entrant)

    internal IDisposable EnterScope()
    {
        Acquire();
        return new ScopeGuard(this);
    }

    internal PresentationScope EnterPresentationScope()
    {
        Acquire();
        return new PresentationScope(this);
    }

    // A texture export/notification never crosses an await while the context is locked.
    internal ref struct PresentationScope(VulkanContext owner)
    {
        private VulkanContext? _owner = owner;
        public void Dispose()
        {
            var active = _owner;
            _owner = null;
            active?.ExitScope();
        }
    }

    private void Acquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Monitor.Enter(_sync);
        if (_disposed)
        {
            Monitor.Exit(_sync);
            throw new ObjectDisposedException(nameof(VulkanContext));
        }
        _scopeDepth++;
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


    internal (ulong Pool, ulong Set) AllocateDescriptorSet(ulong setLayout, VulkanDescriptorCounts required = default, bool updateAfterBind = false) =>
        _pools.AllocateDescriptorSet(setLayout, required, updateAfterBind);

    internal ulong AllocateTransientDescriptorSet(ulong setLayout, VulkanDescriptorCounts required = default) =>
        _pools.AllocateTransientDescriptorSet(_activeCommandSlot, setLayout, required);

    internal void ResetTransientDescriptorPools() => _pools.ResetTransientDescriptorPoolsForSlot(_activeCommandSlot);

    internal void FreeDescriptorSet(ulong pool, ulong set) => _pools.FreeDescriptorSet(pool, set);

    internal void WaitIdleForDisposal()
    {
        lock (_sync)
        {
            if (_disposed || _idleForDisposal) return;
            int result = _dev.DeviceWaitIdle(_device);
            if (result != VK_SUCCESS)
            {
                _submissionFailed = true;
                Logger.Warning($"Vulkan vkDeviceWaitIdle(disposal) returned {FormatResult(result)} ({result}); continuing teardown of child handles.");
            }
            _idleForDisposal = true;
            _hasPendingUnfencedWait = false;
        }
    }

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
                if (!_idleForDisposal) _ = _dev.DeviceWaitIdle(_device);
                if (!_submissionFailed) pipelineCacheBytesToSave = ExtractPipelineCacheData(onlyIfDirtyOrGrown: true);
                _memoryAllocator.Dispose();
                _pools.Dispose();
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
            if (_pipelineDiskCache != null && !string.IsNullOrEmpty(_pipelineCacheBlobName))
            {
                bool saved = _pipelineDiskCache.WriteNamedBlobSynchronous(
                    _pipelineCacheBlobName,
                    _pipelineCacheStampDigest,
                    pipelineCacheBytesToSave,
                    ShaderDiskArtifactKind.VulkanPipelineCache);
                if (saved)
                {
                    Interlocked.Exchange(ref _pipelineCacheDirty, 0);
                }
            }
            else if (_pipelineDiskHub != null && !string.IsNullOrEmpty(_pipelineCacheBlobName))
            {
                _pipelineDiskHub.WriteNamedDiskBlobSynchronous(
                    _pipelineCacheBlobName,
                    _pipelineCacheStampDigest,
                    pipelineCacheBytesToSave);
                Interlocked.Exchange(ref _pipelineCacheDirty, 0);
            }
            else
            {
                string targetPath = GetDefaultPipelineCachePath();
                _ = VulkanPipelineCacheStorage.WriteAtomically(pipelineCacheBytesToSave, targetPath);
            }
        }

        if (_ownsPipelineDiskCache)
        {
            _pipelineDiskCache?.Dispose();
        }
        else if (_pipelineDiskCache != null)
        {
            _pipelineDiskCache.Flush();
        }
        else
        {
            _pipelineDiskHub?.FlushDiskCache();
        }

        VulkanPipelineCacheStorage.FlushPendingWrites();
    }
}
