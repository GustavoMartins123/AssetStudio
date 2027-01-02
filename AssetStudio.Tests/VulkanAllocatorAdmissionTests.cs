using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Tests;

public sealed class VulkanAllocatorAdmissionTests
{
    private const ulong MiB = 1024 * 1024;

    [Fact]
    public void MisalignedBinHeadDoesNotHideAnAlignedRangeAndAllNeighboursCoalesce()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator();
        var first = allocator.Allocate(16, 16, 0, false);
        var misaligned = allocator.Allocate(64, 16, 0, false);
        var gap = allocator.Allocate(176, 16, 0, false);
        var aligned = allocator.Allocate(64, 16, 0, false);
        var tail = allocator.Allocate(4 * MiB - 320, 16, 0, false);
        allocator.Free(aligned);
        allocator.Free(misaligned);

        var reused = allocator.Allocate(63, 256, 0, false);
        Assert.Equal(first.Memory, reused.Memory);
        Assert.Equal(256UL, reused.Offset);
        Assert.Single(driver.Sizes);
        var pool = Assert.Single(allocator.QueryHeapMetrics(0).Pools);
        Assert.Equal(64UL, pool.FreeBytes);
        Assert.Equal(1UL, pool.UsedBytes - pool.RequestedBytes);
        allocator.Free(gap);
        allocator.Free(reused);
        allocator.Free(tail);
        allocator.Free(first);
        pool = Assert.Single(allocator.QueryHeapMetrics(0).Pools);
        Assert.Equal(1, pool.FreeRanges);
        Assert.Equal(4 * MiB, pool.LargestFreeRange);
        Assert.Equal(0UL, pool.RequestedBytes);
        Assert.Equal((1, (long)(4 * MiB)), allocator.TrimEmptySlabsWithBytes());
        Assert.Equal(0, allocator.QueryHeapMetrics(0).GlobalNativeSlots);
        Assert.Equal(1, driver.Frees);
    }

    [Fact]
    public void ShrinkingBudgetStillAllowsReuseButNotNewNativeReservations()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator();
        var first = allocator.Allocate(32, 16, 0, false);
        driver.Budget = 0;
        var next = allocator.Allocate(32, 16, 0, false);
        Assert.Equal(first.Memory, next.Memory);
        var error = Assert.Throws<GpuMemoryAllocationException>(() =>
            allocator.Allocate(32, 16, 1, mapMemory: false, isOptimalImage: true));
        Assert.True(VulkanMemoryAllocator.IsHeapPressure(error));
        Assert.Equal(0, error.NativeErrorCode);
        Assert.Contains("driver budget=0", error.Message);
        Assert.Single(driver.Sizes);
        allocator.Free(next);
        allocator.Free(first);
        var metrics = allocator.QueryHeapMetrics(0);
        Assert.Equal(0UL, metrics.ReservedBytes);
        Assert.Equal(4 * MiB, metrics.ReleasedBytes);
        Assert.Equal(1, metrics.Rejections);
        Assert.Equal(0UL, metrics.PendingBytes);
    }

    [Fact]
    public void GrowthDropsToRequiredBytesBeforeCallingTheDriverOrEvicting()
    {
        using var driver = new MemoryDriver { Budget = 8 * MiB };
        using var allocator = driver.NewAllocator();
        var first = allocator.Allocate(4 * MiB, 256, 0, false);
        var next = allocator.Allocate(4 * MiB, 256, 0, false);
        Assert.NotEqual(first.Memory, next.Memory);
        Assert.Equal(new[] { 4 * MiB, 4 * MiB }, driver.Sizes);
        Assert.Equal(0, allocator.QueryHeapMetrics(0).Recoveries);
        allocator.Free(next);
        allocator.Free(first);
    }

    [Fact]
    public void LargeImageMetadataDoesNotDoubleThePoolReservation()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator();
        var image = allocator.Allocate(16 * MiB + 4096, 4096, 0, false, isOptimalImage: true);
        Assert.Equal(20 * MiB, Assert.Single(driver.Sizes));
        var other = allocator.Allocate(3 * MiB, 4096, 0, false, isOptimalImage: true);
        Assert.Equal(image.Memory, other.Memory);
        Assert.Equal(19 * MiB + 4096, Assert.Single(allocator.QueryHeapMetrics(0).Pools).RequestedBytes);
        allocator.Free(other);
        allocator.Free(image);
    }

    [Fact]
    public void NativeFailureRetriesOnlyTheSmallerRequestBeforeRecovery()
    {
        using var driver = new MemoryDriver { MaximumNativeSize = 4 * MiB };
        using var allocator = driver.NewAllocator();
        allocator.Allocate(4 * MiB, 256, 0, false);
        allocator.Allocate(4 * MiB, 256, 0, false);
        Assert.Equal(new[] { 4 * MiB, 8 * MiB, 4 * MiB }, driver.Sizes);
        var metrics = allocator.QueryHeapMetrics(0);
        Assert.Equal(0, metrics.Recoveries);
        Assert.Equal(2, metrics.GlobalNativeSlots);
        Assert.Equal(8 * MiB, metrics.ReservedBytes);
    }

    [Fact]
    public void HistoryIsChronologicalBoundedAndFrozenOnFailure()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator();
        Assert.Empty(allocator.CaptureHistory());
        allocator.ConfigureHistory(3);
        var first = allocator.AllocateDedicated(128, 0, false);
        allocator.Free(first);
        allocator.AllocateDedicated(32, 1, false);
        driver.AllocationResult = VK_ERROR_DEVICE_LOST;
        var error = Assert.Throws<GpuMemoryAllocationException>(() => allocator.AllocateDedicated(16, 0, false));
        var events = Assert.IsType<VulkanMemoryEvent[]>(error.Data["Vulkan.MemoryHistory"]);
        allocator.ConfigureHistory(0);
        Assert.Empty(allocator.CaptureHistory());
        Assert.Collection(events,
            entry => Assert.Equal("release", entry.Operation),
            entry => Assert.Equal(32UL, entry.ReservedBytes),
            entry => Assert.Equal(VK_ERROR_DEVICE_LOST, entry.Result));
    }

    [Fact]
    public void NativeSlotLimitDoesNotInventAnOutOfMemoryResult()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator(maxSlots: 1);
        var first = allocator.AllocateDedicated(64, 0, false);
        var error = Assert.Throws<GpuMemoryAllocationException>(() => allocator.AllocateDedicated(64, 0, false));
        Assert.False(VulkanMemoryAllocator.IsHeapPressure(error));
        Assert.Equal(0, error.NativeErrorCode);
        Assert.Contains("maxMemoryAllocationCount", error.Message);
        Assert.Single(driver.Sizes);
        allocator.Free(first);
        allocator.AllocateDedicated(64, 0, false);
        Assert.Equal(2, driver.Sizes.Count);
    }

    [Fact]
    public void DrainReleasesTheRequestedHeapBeforeRetryAndAvoidsEviction()
    {
        using var driver = new MemoryDriver { Budget = 256 };
        using var allocator = driver.NewAllocator();
        var old = allocator.AllocateDedicated(200, 0, false);
        int drains = 0, evictions = 0;
        allocator.SetRecoveryHooks(() => { drains++; allocator.Free(old); }, null);
        allocator.RegisterOomEvictionCallback(_ => ++evictions);
        allocator.AllocateDedicated(224, 1, false);
        Assert.Equal(1, drains);
        Assert.Equal(0, evictions);
        var metrics = allocator.QueryHeapMetrics(0);
        Assert.Equal(200UL, metrics.ReleasedBytes);
        Assert.Equal(224UL, metrics.DedicatedBytes);
        Assert.Equal(1, metrics.DedicatedCount);
        Assert.Equal(1, metrics.GlobalNativeSlots);
        Assert.Equal(1, metrics.Recoveries);
    }

    [Fact]
    public void DrainedRangeInAPartialSlabAvoidsTrimmingAndEviction()
    {
        using var driver = new MemoryDriver { Budget = 4 * MiB };
        using var allocator = driver.NewAllocator();
        var first = allocator.Allocate(2 * MiB, 256, 0, false);
        var other = allocator.Allocate(2 * MiB, 256, 0, false);
        int drains = 0, trims = 0, evictions = 0;
        allocator.SetRecoveryHooks(() => { drains++; allocator.Free(first); }, _ => { trims++; return default; });
        allocator.RegisterOomEvictionCallback(_ => ++evictions);

        var replacement = allocator.Allocate(2 * MiB, 256, 0, false);
        Assert.Equal((1, 0, 0), (drains, trims, evictions));
        Assert.Equal(first.Memory, replacement.Memory);
        Assert.Equal(first.Offset, replacement.Offset);
        Assert.Equal(4 * MiB, Assert.Single(driver.Sizes));
        Assert.Equal(0, driver.Frees);
        Assert.Equal(2, Assert.Single(allocator.QueryHeapMetrics(0).Pools).LiveAllocations);
        allocator.Free(replacement);
        allocator.Free(other);
    }

    [Fact]
    public async Task DisposeWaitsForDrainAndCancelsSubsequentRecoveryActions()
    {
        using var driver = new MemoryDriver { Budget = 64 };
        using var allocator = driver.NewAllocator();
        allocator.AllocateDedicated(64, 0, false);
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int trims = 0, evictions = 0;
        allocator.SetRecoveryHooks(() => { entered.TrySetResult(); resume.Wait(); }, _ => { trims++; return default; });
        allocator.RegisterOomEvictionCallback(_ => ++evictions);

        var pending = Task.Run(() => allocator.AllocateDedicated(64, 0, false));
        await Task.WhenAny(entered.Task, pending);
        Assert.True(entered.Task.IsCompleted);
        var dispose = Task.Run(allocator.Dispose);
        try
        {
            // Queries stop exposing live allocations as soon as disposal starts.
            while (allocator.QueryFragmentationMetrics().DedicatedAllocationCount != 0)
                await Task.Yield();
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, driver.Frees);
        }
        finally
        {
            resume.Set();
            await dispose;
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => { await pending; });
        Assert.Equal((0, 0), (trims, evictions));
        Assert.Equal(1, driver.Frees);
        Assert.Single(driver.Sizes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UploadRingReservesOnlyRequiredBytesBeforeEvicting(bool admissionRefuses)
    {
        using var driver = new MemoryDriver(uploadHeapSize: admissionRefuses ? 256UL : 4 * MiB)
        {
            MaximumNativeSize = 256
        };
        using var context = driver.NewContext();
        var ring = new VulkanUploadRing(context, new VulkanResourceRetirement(context, new VulkanCommandBatch(context)));
        int callbacks = 0;
        context.MemoryAllocator.SetRecoveryHooks(() => callbacks++, _ => { callbacks++; return default; });
        context.MemoryAllocator.RegisterOomEvictionCallback(_ => ++callbacks);
        try
        {
            var slice = ring.Allocate(256, 256);
            Assert.NotEqual((nint)0, slice.MappedAddress);
            Assert.Equal(256, ring.TotalAllocatedBytes);
            Assert.Equal(256UL, ring.TotalUsedBytes);
            Assert.Equal(new ulong[] { 4 * MiB, 256 }, driver.BufferSizes);
            if (admissionRefuses)
                Assert.Equal(256UL, Assert.Single(driver.Sizes));
            else
                Assert.Equal(new ulong[] { 4 * MiB, 256 * 1024UL, 256 }, driver.Sizes);
            Assert.Equal(0, callbacks);
            Assert.Equal(0, context.MemoryAllocator.QueryHeapMetrics(0).Recoveries);
        }
        finally
        {
            ring.Release();
        }
        Assert.Equal(2, driver.DestroyedBuffers);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("map")]
    [InlineData("bind")]
    public void UploadRingCannotShrinkAfterAnUnrelatedDeviceMemoryError(string operation)
    {
        using var driver = new MemoryDriver(uploadHeapSize: 4 * MiB);
        if (operation == "create") driver.CreateResult = VK_ERROR_OUT_OF_DEVICE_MEMORY;
        if (operation == "map") driver.MapResult = VK_ERROR_OUT_OF_DEVICE_MEMORY;
        if (operation == "bind") driver.BindResult = VK_ERROR_OUT_OF_DEVICE_MEMORY;
        using var context = driver.NewContext();
        var ring = new VulkanUploadRing(context, new VulkanResourceRetirement(context, new VulkanCommandBatch(context)));
        var error = Assert.Throws<GpuMemoryAllocationException>(() => ring.Allocate(256, 256));
        Assert.Equal(VK_ERROR_OUT_OF_DEVICE_MEMORY, error.NativeErrorCode);
        Assert.False(error.RecoveryAttempted);
        Assert.Null(error.Data["Vulkan.Reducible"]);
        Assert.Equal(4 * MiB, Assert.Single(driver.BufferSizes));
        Assert.Equal(operation == "create" ? 0 : 1, driver.DestroyedBuffers);
        Assert.Equal(0, ring.ChunkCount);
        Assert.Equal(0, context.MemoryAllocator.QueryHeapMetrics(0).Recoveries);
    }

    [Fact]
    public void FailedSpeculativeRequestAtNativeSlotLimitDoesNotEvictOrShrink()
    {
        using var driver = new MemoryDriver();
        using var allocator = driver.NewAllocator(maxSlots: 1);
        allocator.AllocateDedicated(64, 0, false);
        var error = Assert.Throws<GpuMemoryAllocationException>(() =>
            allocator.Allocate(4 * MiB, 256, 0, mapMemory: false, isOptimalImage: false, speculative: true));
        Assert.False(error.RecoveryAttempted);
        Assert.Null(error.Data["Vulkan.Reducible"]);
        Assert.Contains("maxMemoryAllocationCount", error.Message);
        Assert.Single(driver.Sizes);
    }

    [Fact]
    public void CallbackCannotWaitForItselfAndLogicalReclamationDoesNotJustifyARetry()
    {
        using var driver = new MemoryDriver { AllocationResult = VK_ERROR_OUT_OF_DEVICE_MEMORY };
        using var allocator = driver.NewAllocator();
        GpuMemoryAllocationException? nested = null;
        allocator.RegisterOomEvictionCallback(bytes =>
        {
            nested = Assert.Throws<GpuMemoryAllocationException>(() => allocator.AllocateDedicated(16, 0, false));
            return bytes;
        });
        var error = Assert.Throws<GpuMemoryAllocationException>(() => allocator.AllocateDedicated(64, 0, false));
        Assert.NotNull(nested);
        Assert.False(nested.RecoveryAttempted);
        Assert.True(error.RecoveryAttempted);
        Assert.Equal(VK_ERROR_OUT_OF_DEVICE_MEMORY, error.NativeErrorCode);
        Assert.Equal(new ulong[] { 64, 16 }, driver.Sizes);
        Assert.Equal(0, allocator.QueryHeapMetrics(0).GlobalNativeSlots);
    }

    [Fact]
    public async Task ConcurrentImageAndBufferPoolsCannotSpendTheSameHeadroom()
    {
        using var driver = new MemoryDriver { Budget = 128 };
        using var allocator = driver.NewAllocator();
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.BeforeAllocate = () => { entered.TrySetResult(); resume.Wait(); };
        var pending = Task.Run(() => allocator.AllocateDedicated(96, 0, false));
        try
        {
            await Task.WhenAny(entered.Task, pending);
            Assert.True(entered.Task.IsCompleted);
            Assert.Equal(96UL, allocator.QueryHeapMetrics(0).PendingBytes);
            var error = Assert.Throws<GpuMemoryAllocationException>(() =>
                allocator.Allocate(64, 16, 1, mapMemory: false, isOptimalImage: true));
            Assert.True(VulkanMemoryAllocator.IsHeapPressure(error));
            Assert.Contains("pending=96", error.Message);
        }
        finally
        {
            resume.Set();
            allocator.Free(await pending);
        }
        Assert.Single(driver.Sizes);
        Assert.Equal(0UL, allocator.QueryHeapMetrics(0).PendingBytes);
    }

    [Theory]
    [InlineData(VK_ERROR_OUT_OF_HOST_MEMORY, GpuAllocationFailureKind.OutOfHostMemory)]
    [InlineData(VK_ERROR_DEVICE_LOST, GpuAllocationFailureKind.DeviceRemoved)]
    [InlineData(VK_ERROR_FRAGMENTED_POOL, GpuAllocationFailureKind.FragmentedPool)]
    [InlineData(VK_ERROR_OUT_OF_POOL_MEMORY, GpuAllocationFailureKind.None)]
    [InlineData(-456789, GpuAllocationFailureKind.None)]
    public void NonHeapResultIsPreservedAndNotRetried(int result, GpuAllocationFailureKind expected)
    {
        using var driver = new MemoryDriver { AllocationResult = result };
        using var allocator = driver.NewAllocator();
        var failure = Assert.Throws<GpuMemoryAllocationException>(() => allocator.Allocate(256, 128, 0, false));
        Assert.Equal(result, failure.NativeErrorCode);
        Assert.Equal(expected, failure.FailureKind);
        Assert.False(failure.RecoveryAttempted);
        Assert.Single(driver.Sizes);
        Assert.Equal(0, allocator.TotalAllocatedBytes);
        Assert.Equal(0, allocator.QueryHeapMetrics(0).GlobalNativeSlots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MappingErrorReturnsNativeMemoryWithoutPublishingIt(bool dedicated)
    {
        using var driver = new MemoryDriver { MapResult = VK_ERROR_MEMORY_MAP_FAILED };
        using var allocator = driver.NewAllocator();
        var error = Assert.Throws<GpuMemoryAllocationException>(() =>
            allocator.Allocate(49, 16, 1, mapMemory: true, isOptimalImage: false, forceDedicated: dedicated,
                dedicatedBuffer: dedicated ? 22UL : 0UL));
        Assert.Equal(VK_ERROR_MEMORY_MAP_FAILED, error.NativeErrorCode);
        Assert.False(error.RecoveryAttempted);
        Assert.Equal(1, driver.Frees);
        Assert.Equal(dedicated ? 49UL : 4 * MiB, Assert.Single(driver.Sizes));
        var metrics = allocator.QueryHeapMetrics(0);
        Assert.Equal(0, metrics.GlobalNativeSlots);
        Assert.Equal(0UL, metrics.PendingBytes);
        Assert.Equal(0UL, metrics.ReservedBytes);
    }

    [Theory]
    [InlineData(true, VK_ERROR_OUT_OF_HOST_MEMORY)]
    [InlineData(false, VK_ERROR_DEVICE_LOST)]
    public void BufferCreationAndBindRollbackPreserveTheFirstFailure(bool creation, int result)
    {
        using var driver = new MemoryDriver();
        if (creation) driver.CreateResult = result;
        else driver.BindResult = result;
        using var context = driver.NewContext();
        Assert.NotEmpty(driver.DescriptorPools);
        var error = Assert.Throws<GpuMemoryAllocationException>(() =>
            context.CreateBuffer(256, VK_BUFFER_USAGE_TRANSFER_SRC_BIT, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out _, out _));
        Assert.Equal(result, error.NativeErrorCode);
        Assert.Equal(256, error.RequestedBytes);
        if (!creation)
        {
            Assert.Equal("Buffer", error.Data["Vulkan.Resource"]);
            Assert.Equal(1u, error.Data["Vulkan.MemoryTypeBits"]);
            Assert.Equal(16UL, error.Data["Vulkan.Alignment"]);
        }
        Assert.Equal(creation ? 0 : 1, driver.DestroyedBuffers);
        Assert.Equal(creation ? 0 : 1, driver.Frees);
        Assert.Equal(0, context.MemoryAllocator.QueryHeapMetrics(0).GlobalNativeSlots);
        Assert.Equal(0, context.MemoryAllocator.TotalAllocatedBytes);
        context.Dispose();
        Assert.Empty(driver.DescriptorPools);
        Assert.Equal(0, driver.UnmatchedPoolDestructions);
    }

    [Theory]
    [InlineData(VK_ERROR_OUT_OF_POOL_MEMORY)]
    [InlineData(VK_ERROR_FRAGMENTED_POOL)]
    public void FreshTransientPoolFailureStopsGrowthAndPreservesTheDriverCode(int result)
    {
        using var driver = new MemoryDriver { SetResult = result };
        using (var pools = driver.NewPools())
        {
            int initialPools = pools.PoolCount;
            var error = Assert.Throws<GpuMemoryAllocationException>(() => pools.AllocateTransientDescriptorSet(0, 1));
            Assert.Equal(result, error.NativeErrorCode);
            Assert.Equal(2, driver.SetRequests);
            Assert.Equal(initialPools, pools.PoolCount);
            Assert.False(SceneRenderFailure.IsPassError(error));
            driver.SetResult = VK_SUCCESS;
            Assert.Equal(1UL, pools.AllocateTransientDescriptorSet(0, 1));
        }
        Assert.Empty(driver.DescriptorPools);
        Assert.Equal(0, driver.UnmatchedPoolDestructions);
    }

    [Theory]
    [InlineData(-4)]
    [InlineData(-13)]
    public void FailedSubmissionCannotBeRecordedOrSentAgain(int result)
    {
        using var driver = new MemoryDriver();
        using var context = driver.NewContext();
        var failure = Assert.ThrowsAny<InvalidOperationException>(() => context.CheckSubmissionResult(result, "vkQueueSubmit2"));
        Assert.Equal(result, failure.Data["Vulkan.Result"]);
        Assert.Equal("vkQueueSubmit2", failure.Data["Vulkan.Submission"]);
        var blocked = Assert.Throws<InvalidOperationException>(() => context.CanBeginOneShot());
        Assert.Same(failure, SceneRenderFailure.FindDeviceError(blocked));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => context.EndAndSubmitOneShotWithSync(0, 0, 0, false)).InnerException);
    }

    private sealed unsafe class MemoryDriver : IDisposable
    {
        private readonly GCHandle _owner;
        private readonly DeviceDispatch _api;
        private readonly VkPhysicalDeviceMemoryProperties _properties;
        internal ulong Budget = 8 * 1024 * MiB;
        internal ulong MaximumNativeSize = ulong.MaxValue;
        internal int AllocationResult, MapResult, CreateResult, BindResult, Frees, DestroyedBuffers;
        internal readonly List<ulong> Sizes = [];
        internal readonly List<ulong> BufferSizes = [];
        private readonly bool _upload;
        private byte[]? _mapping;
        internal readonly HashSet<ulong> DescriptorPools = [];
        internal int SetResult;
        internal int SetRequests;
        internal int UnmatchedPoolDestructions;
        internal VulkanDescriptorPools NewPools() => new(GCHandle.ToIntPtr(_owner), _api);

        [UnmanagedCallersOnly]
        private static int AllocateSets(nint device, VkDescriptorSetAllocateInfo* info, ulong* set)
        {
            var owner = Owner(device);
            owner.SetRequests++;
            // A defective allocator that creates a third identical pool must
            // fail the assertion without making the test exhaust host memory.
            if (owner.SetResult != VK_SUCCESS && owner.SetRequests > 2) return VK_ERROR_OUT_OF_HOST_MEMORY;
            if (owner.SetResult == VK_SUCCESS) *set = 1;
            return owner.SetResult;
        }
        private ulong _nextPool;
        internal Action? BeforeAllocate;

        internal MemoryDriver(ulong? uploadHeapSize = null)
        {
            _upload = uploadHeapSize.HasValue;
            _owner = GCHandle.Alloc(this);
            _api = new DeviceDispatch(&Resolve, GCHandle.ToIntPtr(_owner));
            var props = new VkPhysicalDeviceMemoryProperties { MemoryTypeCount = 2, MemoryHeapCount = 1 };
            props.MemoryHeaps[0] = new() { Size = uploadHeapSize ?? 8 * 1024 * MiB, Flags = VK_MEMORY_HEAP_DEVICE_LOCAL_BIT };
            props.MemoryTypes[0] = new() { PropertyFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT };
            props.MemoryTypes[1] = new() { PropertyFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT |
                (_upload ? VK_MEMORY_PROPERTY_HOST_COHERENT_BIT : 0u) };
            _properties = props;
        }

        internal VulkanMemoryAllocator NewAllocator(uint maxSlots = uint.MaxValue) =>
            new(GCHandle.ToIntPtr(_owner), _api, memoryProperties: _properties,
                limits: new VkPhysicalDeviceLimits { MaxMemoryAllocationCount = maxSlots, NonCoherentAtomSize = 256 },
                heapBudgetProvider: index => new(index, _properties.MemoryHeaps[0].Size, 0, Budget, true, true, true));

        internal VulkanContext NewContext() =>
            new(0, null!, 0, GCHandle.ToIntPtr(_owner), _api, 0, 0, 0,
                new nint[VulkanContext.CommandRingSlots], new ulong[VulkanContext.CommandRingSlots], 0, 0, 0, 0, [], _properties,
                default, VulkanZeroCopyCapabilities.Unsupported("No presentation in the allocator test"));

        private static MemoryDriver Owner(nint device) => (MemoryDriver)GCHandle.FromIntPtr(device).Target!;

        [UnmanagedCallersOnly]
        private static nint Resolve(nint device, byte* name) =>
            Marshal.PtrToStringUTF8((nint)name) switch
            {
                "vkAllocateMemory" => (nint)(delegate* unmanaged<nint, VkMemoryAllocateInfo*, void*, ulong*, int>)&Allocate,
                "vkFreeMemory" => (nint)(delegate* unmanaged<nint, ulong, void*, void>)&Free,
                "vkUnmapMemory" => (nint)(delegate* unmanaged<nint, ulong, void>)&Unmap,
                "vkMapMemory" => (nint)(delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int>)&Map,
                "vkAllocateDescriptorSets" => (nint)(delegate* unmanaged<nint, VkDescriptorSetAllocateInfo*, ulong*, int>)&AllocateSets,
            "vkCreateDescriptorPool" => (nint)(delegate* unmanaged<nint, VkDescriptorPoolCreateInfo*, void*, ulong*, int>)&CreatePool,
                "vkDestroyDescriptorPool" => (nint)(delegate* unmanaged<nint, ulong, void*, void>)&DestroyPool,
                "vkCreateBuffer" => (nint)(delegate* unmanaged<nint, VkBufferCreateInfo*, void*, ulong*, int>)&CreateBuffer,
                "vkGetBufferMemoryRequirements2" or "vkGetBufferMemoryRequirements2KHR" => 0,
                "vkGetBufferMemoryRequirements" => (nint)(delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)&Requirements,
                "vkBindBufferMemory" => (nint)(delegate* unmanaged<nint, ulong, ulong, ulong, int>)&Bind,
                "vkDestroyBuffer" => (nint)(delegate* unmanaged<nint, ulong, void*, void>)&DestroyBuffer,
                "vkDeviceWaitIdle" => (nint)(delegate* unmanaged<nint, int>)&Idle,
                "vkDestroyDevice" => (nint)(delegate* unmanaged<nint, void*, void>)&DestroyDevice,
                _ => (nint)(delegate* unmanaged<nint, int>)&Unused
            };

        [UnmanagedCallersOnly]
        private static int Allocate(nint device, VkMemoryAllocateInfo* info, void* callbacks, ulong* memory)
        {
            var driver = Owner(device);
            Interlocked.Exchange(ref driver.BeforeAllocate, null)?.Invoke();
            driver.Sizes.Add(info->AllocationSize);
            if (info->AllocationSize > driver.MaximumNativeSize) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
            if (driver.AllocationResult != VK_SUCCESS) return driver.AllocationResult;
            *memory = (ulong)driver.Sizes.Count;
            return VK_SUCCESS;
        }

        [UnmanagedCallersOnly]
        private static void Free(nint device, ulong memory, void* callbacks) => Owner(device).Frees++;

        [UnmanagedCallersOnly]
        private static int Map(nint device, ulong memory, ulong offset, ulong size, uint flags, void** data)
        {
            var owner = Owner(device);
            if (owner.MapResult != VK_SUCCESS) return owner.MapResult;
            owner._mapping = GC.AllocateArray<byte>(checked((int)size), pinned: true);
            fixed (byte* mapped = owner._mapping) *data = mapped;
            return VK_SUCCESS;
        }

        [UnmanagedCallersOnly]
        private static void Unmap(nint device, ulong memory) => Owner(device)._mapping = null;

        [UnmanagedCallersOnly]
        private static int CreatePool(nint device, VkDescriptorPoolCreateInfo* info, void* callbacks, ulong* pool)
        {
            var owner = Owner(device);
            *pool = ++owner._nextPool;
            owner.DescriptorPools.Add(*pool);
            return VK_SUCCESS;
        }

        [UnmanagedCallersOnly]
        private static void DestroyPool(nint device, ulong pool, void* callbacks)
        {
            var owner = Owner(device);
            if (!owner.DescriptorPools.Remove(pool)) owner.UnmatchedPoolDestructions++;
        }

        [UnmanagedCallersOnly]
        private static int CreateBuffer(nint device, VkBufferCreateInfo* info, void* callbacks, ulong* buffer)
        {
            var owner = Owner(device);
            owner.BufferSizes.Add(info->Size);
            *buffer = 22;
            return owner.CreateResult;
        }

        [UnmanagedCallersOnly]
        private static void Requirements(nint device, ulong buffer, VkMemoryRequirements* requirements)
        {
            var owner = Owner(device);
            *requirements = new VkMemoryRequirements
            {
                Size = owner.BufferSizes[^1],
                Alignment = 16,
                MemoryTypeBits = owner._upload ? 2u : 1u
            };
        }

        [UnmanagedCallersOnly]
        private static int Bind(nint device, ulong buffer, ulong memory, ulong offset) => Owner(device).BindResult;

        [UnmanagedCallersOnly]
        private static void DestroyBuffer(nint device, ulong buffer, void* callbacks) => Owner(device).DestroyedBuffers++;

        [UnmanagedCallersOnly]
        private static int Idle(nint device) => VK_SUCCESS;

        [UnmanagedCallersOnly]
        private static void DestroyDevice(nint device, void* callbacks) { }

        [UnmanagedCallersOnly]
        private static int Unused(nint device) => VK_ERROR_FEATURE_NOT_PRESENT;

        public void Dispose() => _owner.Free();
    }
}
