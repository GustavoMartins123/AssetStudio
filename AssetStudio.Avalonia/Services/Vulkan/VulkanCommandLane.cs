using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

// A command pool must be externally synchronized. Give each recording worker its own pool.
internal sealed unsafe class VulkanCommandLane : IDisposable
{
    private readonly VulkanContext _context;
    private readonly DeviceDispatch _api;
    private readonly nint _device;
    private readonly ulong _pool, _ready, _done, _fence;
    private readonly nint _computeQueue;
    private bool _pending;
    internal nint Command { get; }

    internal VulkanCommandLane(VulkanContext context, bool secondary)
    {
        _context = context;
        _api = context.Api;
        _device = context.Device;
        var pool = new VkCommandPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
            QueueFamilyIndex = context.QueueFamilyIndex
        };
        ulong handle = 0;
        CheckResult(_api.CreateCommandPool(_device, &pool, null, &handle), "vkCreateCommandPool(worker)");
        _pool = handle;
        try
        {
            var alloc = new VkCommandBufferAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                CommandPool = _pool, Level = secondary ? 1u : VK_COMMAND_BUFFER_LEVEL_PRIMARY, CommandBufferCount = 1
            };
            nint command = 0;
            CheckResult(_api.AllocateCommandBuffers(_device, &alloc, &command), "vkAllocateCommandBuffers(worker)");
            Command = command;
            if (secondary) return;
            if (!context.Capabilities.AsyncCompute) throw new NotSupportedException("No second compute queue.");
            nint queue = 0;
            _api.GetDeviceQueue(_device, context.QueueFamilyIndex, 1, &queue);
            _computeQueue = queue;
            var semaphore = new VkSemaphoreCreateInfo { SType = 9 };
            CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(ready)");
            _ready = handle;
            CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(done)");
            _done = handle;
            var fence = new VkFenceCreateInfo { SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
            CheckResult(_api.CreateFence(_device, &fence, null, &handle), "vkCreateFence(compute)");
            _fence = handle;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Begin(ulong renderPass = 0, ulong framebuffer = 0)
    {
        if (_pending) throw new InvalidOperationException("Compute commands are still in flight.");
        CheckResult(_api.ResetCommandPool(_device, _pool, 0), "vkResetCommandPool(worker)");
        var inheritance = new VkCommandBufferInheritanceInfo { SType = 41, RenderPass = renderPass, Framebuffer = framebuffer };
        var begin = new VkCommandBufferBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
            Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT | (renderPass == 0 ? 0u : 2u),
            PInheritanceInfo = renderPass == 0 ? null : &inheritance
        };
        CheckResult(_api.BeginCommandBuffer(Command, &begin), "vkBeginCommandBuffer(worker)");
    }

    internal void End() => CheckResult(_api.EndCommandBuffer(Command), "vkEndCommandBuffer(worker)");

    internal void SubmitCompute()
    {
        ulong ready = _ready, done = _done, fence = _fence;
        uint stages = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
        nint command = Command;
        CheckResult(_api.ResetFences(_device, 1, &fence), "vkResetFences(compute)");
        var release = new VkSubmitInfo { SType = VK_STRUCTURE_TYPE_SUBMIT_INFO, SignalSemaphoreCount = 1, PSignalSemaphores = &ready };
        var dispatch = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO, WaitSemaphoreCount = 1, PWaitSemaphores = &ready, PWaitDstStageMask = &stages,
            CommandBufferCount = 1, PCommandBuffers = &command, SignalSemaphoreCount = 1, PSignalSemaphores = &done
        };
        var acquire = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO, WaitSemaphoreCount = 1, PWaitSemaphores = &done, PWaitDstStageMask = &stages
        };
        CheckResult(_api.QueueSubmit(_context.Queue, 1, &release, 0), "vkQueueSubmit(release)");
        try
        {
            CheckResult(_api.QueueSubmit(_computeQueue, 1, &dispatch, 0), "vkQueueSubmit(compute)");
            CheckResult(_api.QueueSubmit(_context.Queue, 1, &acquire, fence), "vkQueueSubmit(acquire)");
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
        CheckResult(_api.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue), "vkWaitForFences(compute)");
        _pending = false;
    }

    public void Dispose()
    {
        Wait();
        if (_fence != 0) _api.DestroyFence(_device, _fence, null);
        if (_done != 0) _api.DestroySemaphore(_device, _done, null);
        if (_ready != 0) _api.DestroySemaphore(_device, _ready, null);
        _api.DestroyCommandPool(_device, _pool, null);
    }
}
