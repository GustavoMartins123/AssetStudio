using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanComputeQueueTopology(
    uint GraphicsQueueFamilyIndex,
    uint? DedicatedComputeQueueFamilyIndex,
    bool HasAsyncComputeQueueOnDevice,
    uint TotalQueueFamilies,
    uint ComputeCapableQueueCount)
{
    internal bool HasIndependentComputeFamily => DedicatedComputeQueueFamilyIndex.HasValue;
    internal bool HasDedicatedComputeQueue => HasIndependentComputeFamily || HasAsyncComputeQueueOnDevice;
    internal bool CanUseAsyncComputeSubmission => HasAsyncComputeQueueOnDevice;
    internal uint EffectiveComputeQueueFamilyIndex => DedicatedComputeQueueFamilyIndex ?? GraphicsQueueFamilyIndex;
    internal bool RequiresQueueFamilyOwnershipTransfer =>
        HasIndependentComputeFamily
        && DedicatedComputeQueueFamilyIndex!.Value != GraphicsQueueFamilyIndex
        && CanUseAsyncComputeSubmission;

    internal static unsafe VulkanComputeQueueTopology Discover(VulkanContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        uint count = 0;
        context.InstanceApi.GetPhysicalDeviceQueueFamilyProperties(context.PhysicalDevice, &count, null);
        if (count == 0)
        {
            return new VulkanComputeQueueTopology(context.QueueFamilyIndex, null, context.Capabilities.AsyncCompute, 0, 0);
        }

        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* ptr = families)
        {
            context.InstanceApi.GetPhysicalDeviceQueueFamilyProperties(context.PhysicalDevice, &count, ptr);
        }

        return Analyze(context.QueueFamilyIndex, families, context.Capabilities.AsyncCompute);
    }

    internal static VulkanComputeQueueTopology Analyze(
        uint graphicsQueueFamilyIndex,
        ReadOnlySpan<VkQueueFamilyProperties> families,
        bool deviceCreatedAsyncComputeQueue)
    {
        uint? dedicatedCompute = null;
        uint computeQueues = 0;
        for (uint i = 0; i < (uint)families.Length; i++)
        {
            var f = families[(int)i];
            bool hasCompute = (f.QueueFlags & VK_QUEUE_COMPUTE_BIT) != 0;
            bool hasGraphics = (f.QueueFlags & VK_QUEUE_GRAPHICS_BIT) != 0;
            if (hasCompute)
            {
                computeQueues += f.QueueCount;
                if (!hasGraphics && !dedicatedCompute.HasValue && f.QueueCount > 0)
                {
                    dedicatedCompute = i;
                }
            }
        }

        return new VulkanComputeQueueTopology(
            GraphicsQueueFamilyIndex: graphicsQueueFamilyIndex,
            DedicatedComputeQueueFamilyIndex: dedicatedCompute,
            HasAsyncComputeQueueOnDevice: deviceCreatedAsyncComputeQueue,
            TotalQueueFamilies: (uint)families.Length,
            ComputeCapableQueueCount: computeQueues);
    }
}

// A command pool must be externally synchronized. Give each recording worker its own pool.
internal sealed unsafe class VulkanCommandLane : IDisposable
{
    private readonly VulkanContext _context;
    private readonly DeviceDispatch _api;
    private readonly nint _device;
    private readonly ulong _pool, _ready, _done, _fence;
    private readonly nint _computeQueue;
    private readonly bool _secondary;
    private readonly bool _usesAsyncComputeQueue;
    private bool _pending;
    private bool _disposed;
    internal nint Command { get; }
    internal bool IsSecondary => _secondary;
    internal bool UsesAsyncComputeQueue => _usesAsyncComputeQueue;
    internal uint QueueFamilyIndex { get; }

    internal VulkanCommandLane(VulkanContext context, bool secondary)
    {
        _context = context;
        _api = context.Api;
        _device = context.Device;
        _secondary = secondary;
        QueueFamilyIndex = context.QueueFamilyIndex;

        var pool = new VkCommandPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
            QueueFamilyIndex = QueueFamilyIndex
        };
        ulong handle = 0;
        CheckResult(_api.CreateCommandPool(_device, &pool, null, &handle), "vkCreateCommandPool(worker)");
        _pool = handle;
        try
        {
            var alloc = new VkCommandBufferAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                CommandPool = _pool,
                Level = secondary ? VK_COMMAND_BUFFER_LEVEL_SECONDARY : VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                CommandBufferCount = 1
            };
            nint command = 0;
            CheckResult(_api.AllocateCommandBuffers(_device, &alloc, &command), "vkAllocateCommandBuffers(worker)");
            Command = command;
            if (secondary) return;

            var fence = new VkFenceCreateInfo { SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
            CheckResult(_api.CreateFence(_device, &fence, null, &handle), "vkCreateFence(compute)");
            _fence = handle;

            if (context.Capabilities.AsyncCompute)
            {
                nint queue = 0;
                _api.GetDeviceQueue(_device, context.QueueFamilyIndex, 1, &queue);
                _computeQueue = queue;
                _usesAsyncComputeQueue = queue != 0;
                var semaphore = new VkSemaphoreCreateInfo { SType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
                CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(ready)");
                _ready = handle;
                CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(done)");
                _done = handle;
            }
            else
            {
                // Preserve clean single-queue compute execution when no independent compute queue is available.
                _computeQueue = context.Queue;
                _usesAsyncComputeQueue = false;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Begin(ulong renderPass = 0, ulong framebuffer = 0, uint subpass = 0)
    {
        if (_pending) throw new InvalidOperationException("Compute commands are still in flight.");
        CheckResult(_api.ResetCommandPool(_device, _pool, 0), "vkResetCommandPool(worker)");
        var inheritance = new VkCommandBufferInheritanceInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,
            RenderPass = renderPass,
            Subpass = subpass,
            Framebuffer = framebuffer
        };
        uint flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        if (_secondary && renderPass != 0)
        {
            flags |= VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT;
        }
        var begin = new VkCommandBufferBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
            Flags = flags,
            PInheritanceInfo = _secondary ? &inheritance : null
        };
        CheckResult(_api.BeginCommandBuffer(Command, &begin), "vkBeginCommandBuffer(worker)");
    }

    internal void End() => CheckResult(_api.EndCommandBuffer(Command), "vkEndCommandBuffer(worker)");

    internal void SubmitCompute()
    {
        ulong fence = _fence;
        nint command = Command;
        CheckResult(_api.ResetFences(_device, 1, &fence), "vkResetFences(compute)");

        if (!_usesAsyncComputeQueue)
        {
            var direct = new VkSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &direct, fence), "vkQueueSubmit(compute-single-queue)");
            _pending = true;
            return;
        }

        ulong ready = _ready, done = _done;
        uint stages = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
        var release = new VkSubmitInfo { SType = VK_STRUCTURE_TYPE_SUBMIT_INFO, SignalSemaphoreCount = 1, PSignalSemaphores = &ready };
        var dispatch = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &ready,
            PWaitDstStageMask = &stages,
            CommandBufferCount = 1,
            PCommandBuffers = &command,
            SignalSemaphoreCount = 1,
            PSignalSemaphores = &done
        };
        var acquire = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &done,
            PWaitDstStageMask = &stages
        };
        _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &release, 0), "vkQueueSubmit(release)");
        try
        {
            _context.CheckSubmissionResult(_api.QueueSubmit(_computeQueue, 1, &dispatch, 0), "vkQueueSubmit(compute)");
            _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &acquire, fence), "vkQueueSubmit(acquire)");
            _pending = true;
        }
        catch
        {
            _api.DeviceWaitIdle(_device);
            throw;
        }
    }

    internal void Wait()
    {
        if (!_pending) return;
        ulong fence = _fence;
        _context.CheckSubmissionResult(_api.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue), "vkWaitForFences(compute)");
        _pending = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        try
        {
            Wait();
        }
        finally
        {
            ReleaseAfterDeviceIdle();
        }
    }

    internal void ReleaseAfterDeviceIdle()
    {
        if (_disposed) return;
        _disposed = true;
        _pending = false;
        if (_fence != 0) _api.DestroyFence(_device, _fence, null);
        if (_done != 0) _api.DestroySemaphore(_device, _done, null);
        if (_ready != 0) _api.DestroySemaphore(_device, _ready, null);
        _api.DestroyCommandPool(_device, _pool, null);
    }
}
