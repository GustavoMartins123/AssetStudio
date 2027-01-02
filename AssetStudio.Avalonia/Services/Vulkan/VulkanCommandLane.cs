using System;
using System.Runtime.InteropServices;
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

    internal PreviewComputeQueueTopology ToPreviewTopology() => new(
        GraphicsQueueFamilyIndex,
        DedicatedComputeQueueFamilyIndex,
        HasAsyncComputeQueueOnDevice,
        TotalQueueFamilies,
        ComputeCapableQueueCount);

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
    private const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_RENDERING_INFO = 1000044004u;

    [StructLayout(LayoutKind.Sequential)]
    private struct VkCommandBufferInheritanceRenderingInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint ViewMask;
        public uint ColorAttachmentCount;
        public uint* PColorAttachmentFormats;
        public uint DepthAttachmentFormat;
        public uint StencilAttachmentFormat;
        public uint RasterizationSamples;
    }

    private readonly VulkanContext _context;
    private readonly DeviceDispatch _api;
    private readonly nint _device;
    private readonly ulong _pool, _ready, _done, _fence;
    private readonly nint _computeQueue;
    private readonly bool _secondary;
    private readonly bool _usesAsyncComputeQueue;
    private readonly bool _isDedicatedComputeFamily;
    private bool _pending;
    private ulong _pendingTimelineValue;
    private bool _disposed;
    internal nint Command { get; }
    internal bool IsSecondary => _secondary;
    internal bool UsesAsyncComputeQueue => _usesAsyncComputeQueue;
    internal bool IsDedicatedComputeFamily => _isDedicatedComputeFamily;
    internal ulong PendingTimelineValue => _pendingTimelineValue;
    internal uint QueueFamilyIndex { get; }

    internal VulkanCommandLane(VulkanContext context, bool secondary)
    {
        _context = context;
        _api = context.Api;
        _device = context.Device;
        _secondary = secondary;

        if (!secondary && context.Capabilities.AsyncCompute)
        {
            if (context.AsyncComputeQueue != 0)
            {
                _computeQueue = context.AsyncComputeQueue;
                QueueFamilyIndex = context.AsyncComputeQueueFamilyIndex;
                _usesAsyncComputeQueue = true;
                _isDedicatedComputeFamily = QueueFamilyIndex != context.QueueFamilyIndex;
            }
            else
            {
                nint queue = 0;
                _api.GetDeviceQueue(_device, context.QueueFamilyIndex, 1, &queue);
                _computeQueue = queue != 0 ? queue : context.Queue;
                QueueFamilyIndex = context.QueueFamilyIndex;
                _usesAsyncComputeQueue = queue != 0;
                _isDedicatedComputeFamily = false;
            }
        }
        else
        {
            _computeQueue = context.Queue;
            QueueFamilyIndex = context.QueueFamilyIndex;
            _usesAsyncComputeQueue = false;
            _isDedicatedComputeFamily = false;
        }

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

            context.EnableTimelineSync();
            if (!context.UsesTimelineSync || !_usesAsyncComputeQueue)
            {
                var fence = new VkFenceCreateInfo { SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                CheckResult(_api.CreateFence(_device, &fence, null, &handle), "vkCreateFence(compute)");
                _fence = handle;

                if (_usesAsyncComputeQueue)
                {
                    var semaphore = new VkSemaphoreCreateInfo { SType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
                    CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(ready)");
                    _ready = handle;
                    CheckResult(_api.CreateSemaphore(_device, &semaphore, null, &handle), "vkCreateSemaphore(done)");
                    _done = handle;
                }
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

    internal void BeginDynamicRendering(
        ReadOnlySpan<uint> colorFormats,
        uint depthFormat,
        uint stencilFormat,
        uint rasterizationSamples)
    {
        if (!_secondary) throw new InvalidOperationException("Dynamic rendering inheritance is only valid for secondary command buffers.");
        CheckResult(_api.ResetCommandPool(_device, _pool, 0), "vkResetCommandPool(worker)");

        fixed (uint* pColorFmts = colorFormats)
        {
            var renderingInheritance = new VkCommandBufferInheritanceRenderingInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_RENDERING_INFO,
                Flags = 0u,
                ViewMask = 0u,
                ColorAttachmentCount = (uint)colorFormats.Length,
                PColorAttachmentFormats = colorFormats.Length > 0 ? pColorFmts : null,
                DepthAttachmentFormat = depthFormat,
                StencilAttachmentFormat = stencilFormat,
                RasterizationSamples = rasterizationSamples
            };
            var inheritance = new VkCommandBufferInheritanceInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,
                PNext = &renderingInheritance,
                RenderPass = 0UL,
                Subpass = 0u,
                Framebuffer = 0UL
            };
            var begin = new VkCommandBufferBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT | VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT,
                PInheritanceInfo = &inheritance
            };
            CheckResult(_api.BeginCommandBuffer(Command, &begin), "vkBeginCommandBuffer(worker-dynamic)");
        }
    }

    internal void End() => CheckResult(_api.EndCommandBuffer(Command), "vkEndCommandBuffer(worker)");

    internal void SubmitCompute(ulong waitGraphicsTimelineOverride = 0)
    {
        nint command = Command;

        if (_usesAsyncComputeQueue && _context.UsesTimelineSync && _context.ComputeTimelineSemaphore != 0)
        {
            ulong waitGraphicsVal = waitGraphicsTimelineOverride != 0
                ? waitGraphicsTimelineOverride
                : _context.CurrentGraphicsTimelineSubmitted;
            ulong signalComputeVal = _context.NextComputeTimelineSignalValue;

            var waitInfo = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _context.GraphicsTimelineSemaphore,
                Value = waitGraphicsVal,
                StageMask = IsDedicatedComputeFamily ? VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT : VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT
            };
            var cmdInfo = new VkCommandBufferSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
                CommandBuffer = command
            };
            var signalInfo = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _context.ComputeTimelineSemaphore,
                Value = signalComputeVal,
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
            var submit2 = new VkSubmitInfo2
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                WaitSemaphoreInfoCount = waitGraphicsVal > 0 ? 1u : 0u,
                PWaitSemaphoreInfos = waitGraphicsVal > 0 ? &waitInfo : null,
                CommandBufferInfoCount = 1u,
                PCommandBufferInfos = &cmdInfo,
                SignalSemaphoreInfoCount = 1u,
                PSignalSemaphoreInfos = &signalInfo
            };

            _context.SubmissionJournal?.Reserve();
            long computeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _context.CheckSubmissionResult(_api.QueueSubmit2(_computeQueue, 1, &submit2, 0UL), "vkQueueSubmit2(async-compute)");
            _context.RecordComputeSubmit(computeStart, waitGraphicsVal > 0 ? 1 : 0, signalComputeVal, waitGraphicsVal);
            _pendingTimelineValue = signalComputeVal;
            _pending = true;
            return;
        }

        ulong fence = _fence;
        CheckResult(_api.ResetFences(_device, 1, &fence), "vkResetFences(compute)");

        if (!_usesAsyncComputeQueue)
        {
            var direct = new VkSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            _context.SubmissionJournal?.Reserve();
            long singleStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &direct, fence), "vkQueueSubmit(compute-single-queue)");
            _context.RecordGraphicsSubmit(singleStart, 1, 0, "compute-on-graphics");
            _pendingTimelineValue = 0;
            _pending = true;
            return;
        }

        ulong ready = _ready, done = _done;
        uint computeWaitStage = IsDedicatedComputeFamily ? VK_PIPELINE_STAGE_ALL_COMMANDS_BIT : VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT;
        uint graphicsWaitStage = IsDedicatedComputeFamily ? VK_PIPELINE_STAGE_ALL_COMMANDS_BIT :
            VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT |
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT;
        var release = new VkSubmitInfo { SType = VK_STRUCTURE_TYPE_SUBMIT_INFO, SignalSemaphoreCount = 1, PSignalSemaphores = &ready };
        var dispatch = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &ready,
            PWaitDstStageMask = &computeWaitStage,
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
            PWaitDstStageMask = &graphicsWaitStage
        };
        _context.SubmissionJournal?.Reserve();
        long releaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &release, 0), "vkQueueSubmit(release)");
        _context.RecordGraphicsSubmit(releaseStart, 0, 0, "compute-release");
        try
        {
            _context.SubmissionJournal?.Reserve();
            long dispatchStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _context.CheckSubmissionResult(_api.QueueSubmit(_computeQueue, 1, &dispatch, 0), "vkQueueSubmit(compute)");
            _context.RecordComputeSubmit(dispatchStart, 1);
            _context.SubmissionJournal?.Reserve();
            long acquireStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _context.CheckSubmissionResult(_api.QueueSubmit(_context.Queue, 1, &acquire, fence), "vkQueueSubmit(acquire)");
            _context.RecordGraphicsSubmit(acquireStart, 0, 1, "compute-acquire");
            _pendingTimelineValue = 0;
            _pending = true;
        }
        catch
        {
            _api.DeviceWaitIdle(_device);
            throw;
        }
    }

    internal bool TryPollComplete()
    {
        if (!_pending) return true;
        if (_pendingTimelineValue != 0)
        {
            if (!_context.TryPollComputeTimelineValue(_pendingTimelineValue))
            {
                return false;
            }
            _pending = false;
            _pendingTimelineValue = 0;
            return true;
        }
        ulong fence = _fence;
        int res = _api.WaitForFences(_device, 1, &fence, VK_TRUE, 0);
        if (res == VK_TIMEOUT)
        {
            return false;
        }
        _context.CheckSubmissionResult(res, "vkWaitForFences(compute-poll)");
        _pending = false;
        return true;
    }

    internal void Wait()
    {
        if (!_pending) return;
        if (_pendingTimelineValue != 0)
        {
            ulong target = _pendingTimelineValue;
            _context.WaitForComputeTimelineValue(target);
            _pendingTimelineValue = 0;
            _pending = false;
            return;
        }
        ulong fence = _fence;
        _context.SubmissionJournal?.ReserveHostWait();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        _context.CheckSubmissionResult(_api.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue), "vkWaitForFences(compute)");
        _context.RecordCompletedWait(start, "compute", "fence");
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
        _pendingTimelineValue = 0;
        if (_fence != 0) _api.DestroyFence(_device, _fence, null);
        if (_done != 0) _api.DestroySemaphore(_device, _done, null);
        if (_ready != 0) _api.DestroySemaphore(_device, _ready, null);
        _api.DestroyCommandPool(_device, _pool, null);
    }
}
