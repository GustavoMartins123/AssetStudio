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
            CheckResult(_api.QueueSubmit(_context.Queue, 1, &direct, fence), "vkQueueSubmit(compute-single-queue)");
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

internal readonly record struct VulkanResolvedBarrierMasks(
    uint SrcStageMask,
    uint DstStageMask,
    uint SrcAccessMask,
    uint DstAccessMask,
    uint OldLayout,
    uint NewLayout,
    bool IsExecutionOnly);

internal readonly record struct VulkanPlannedPipelineBarrier(
    int ProducerPassIndex,
    int ConsumerPassIndex,
    bool IsBuffer,
    int ResourceIndex,
    int MipLevel,
    uint SrcStageMask,
    uint DstStageMask,
    uint SrcAccessMask,
    uint DstAccessMask,
    uint OldLayout,
    uint NewLayout,
    uint SrcQueueFamilyIndex,
    uint DstQueueFamilyIndex,
    bool IsExecutionOnly,
    bool IsQueueOwnershipRelease,
    bool IsQueueOwnershipAcquire);

internal readonly record struct VulkanPlannedSemaphoreHandoff(
    int SignalPassIndex,
    int WaitPassIndex,
    Scene3DGraphSyncPointKind Kind,
    uint SignalQueueFamily,
    uint WaitQueueFamily,
    uint WaitDstStageMask,
    int SemaphoreId);

internal readonly record struct VulkanPlannedQueueBatch(
    int BatchIndex,
    bool IsAsyncComputeQueue,
    uint QueueFamilyIndex,
    int FirstPassIndex,
    int LastPassIndex,
    int PassCount,
    int WaitSemaphoreId,
    uint WaitDstStageMask,
    int SignalSemaphoreId);

internal sealed class VulkanAsyncComputeSubmissionPlan
{
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _barriers = new(64);
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _qfotReleases = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _qfotAcquires = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedSemaphoreHandoff> _semaphores = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedQueueBatch> _batches = new(16);

    internal VulkanComputeQueueTopology Topology { get; private set; }
    internal bool UsesAsyncComputeQueue { get; private set; }
    internal bool UsesQueueFamilyOwnershipTransfer { get; private set; }
    internal bool FellBackToSingleQueue { get; private set; }

    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> Barriers => _barriers;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> QfotReleaseBarriers => _qfotReleases;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> QfotAcquireBarriers => _qfotAcquires;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedSemaphoreHandoff> SemaphoreHandoffs => _semaphores;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedQueueBatch> QueueBatches => _batches;

    internal ReadOnlySpan<VulkanPlannedPipelineBarrier> BarriersSpan =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_barriers);

    internal void Reset(VulkanComputeQueueTopology topology, bool usesAsyncCompute, bool usesQfot, bool fellBackToSingleQueue)
    {
        Topology = topology;
        UsesAsyncComputeQueue = usesAsyncCompute;
        UsesQueueFamilyOwnershipTransfer = usesQfot;
        FellBackToSingleQueue = fellBackToSingleQueue;
        _barriers.Clear();
        _qfotReleases.Clear();
        _qfotAcquires.Clear();
        _semaphores.Clear();
        _batches.Clear();
    }

    internal void AddBarrier(in VulkanPlannedPipelineBarrier barrier)
    {
        _barriers.Add(barrier);
        if (barrier.IsQueueOwnershipRelease)
        {
            _qfotReleases.Add(barrier);
        }
        else if (barrier.IsQueueOwnershipAcquire)
        {
            _qfotAcquires.Add(barrier);
        }
    }

    internal void AddSemaphoreHandoff(in VulkanPlannedSemaphoreHandoff handoff) => _semaphores.Add(handoff);
    internal void AddQueueBatch(in VulkanPlannedQueueBatch batch) => _batches.Add(batch);
}

internal static unsafe class VulkanComputeBarrierPlanner
{
    internal const uint VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT = 0x00000002;

    internal static uint ResolveImageLayout(
        Scene3DRenderGraphPassKind passKind,
        Scene3DRenderGraphAccess access,
        bool isBuffer,
        bool isDepthFormat)
    {
        if (isBuffer)
        {
            return VK_IMAGE_LAYOUT_UNDEFINED;
        }
        if ((access & Scene3DRenderGraphAccess.DepthAttachment) != 0)
        {
            return VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        }
        if ((access & Scene3DRenderGraphAccess.ColorAttachment) != 0)
        {
            return VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        }
        if ((access & Scene3DRenderGraphAccess.CopySource) != 0)
        {
            return VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        }
        if ((access & Scene3DRenderGraphAccess.CopyDestination) != 0)
        {
            return VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        }
        if ((access & Scene3DRenderGraphAccess.Write) != 0)
        {
            return passKind == Scene3DRenderGraphPassKind.Transfer
                ? VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL
                : VK_IMAGE_LAYOUT_GENERAL;
        }
        if (passKind == Scene3DRenderGraphPassKind.Transfer)
        {
            return VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        }
        return isDepthFormat
            ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
            : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    }

    internal static (uint StageMask, uint AccessMask) ResolveStageAndAccess(
        Scene3DRenderGraphPassKind passKind,
        Scene3DRenderGraphAccess access)
    {
        uint stage = 0u;
        uint mask = 0u;

        if ((access & Scene3DRenderGraphAccess.DepthAttachment) != 0)
        {
            stage |= VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
            mask |= VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
            if ((access & Scene3DRenderGraphAccess.Read) != 0)
            {
                mask |= VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT;
            }
        }
        if ((access & Scene3DRenderGraphAccess.ColorAttachment) != 0)
        {
            stage |= VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            mask |= VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            if ((access & Scene3DRenderGraphAccess.Read) != 0)
            {
                mask |= VK_ACCESS_COLOR_ATTACHMENT_READ_BIT;
            }
        }
        if ((access & Scene3DRenderGraphAccess.IndirectArgs) != 0)
        {
            stage |= VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT;
            mask |= VK_ACCESS_INDIRECT_COMMAND_READ_BIT;
        }
        if ((access & Scene3DRenderGraphAccess.VertexInput) != 0)
        {
            stage |= VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT;
            mask |= VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_SHADER_READ_BIT;
        }
        if ((access & Scene3DRenderGraphAccess.CopySource) != 0)
        {
            stage |= VK_PIPELINE_STAGE_TRANSFER_BIT;
            mask |= VK_ACCESS_TRANSFER_READ_BIT;
        }
        if ((access & Scene3DRenderGraphAccess.CopyDestination) != 0)
        {
            stage |= VK_PIPELINE_STAGE_TRANSFER_BIT;
            mask |= VK_ACCESS_TRANSFER_WRITE_BIT;
        }

        bool hasRead = (access & Scene3DRenderGraphAccess.Read) != 0;
        bool hasWrite = (access & Scene3DRenderGraphAccess.Write) != 0;
        if (hasRead || hasWrite)
        {
            if (passKind == Scene3DRenderGraphPassKind.Compute)
            {
                stage |= VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT;
                if (hasRead) mask |= VK_ACCESS_SHADER_READ_BIT;
                if (hasWrite) mask |= VK_ACCESS_SHADER_WRITE_BIT;
            }
            else if (passKind == Scene3DRenderGraphPassKind.Transfer)
            {
                stage |= VK_PIPELINE_STAGE_TRANSFER_BIT;
                if (hasRead) mask |= VK_ACCESS_TRANSFER_READ_BIT;
                if (hasWrite) mask |= VK_ACCESS_TRANSFER_WRITE_BIT;
            }
            else if ((access & (Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.DepthAttachment)) == 0)
            {
                stage |= VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT;
                if (hasRead) mask |= VK_ACCESS_SHADER_READ_BIT;
                if (hasWrite) mask |= VK_ACCESS_SHADER_WRITE_BIT;
            }
        }

        if (stage == 0u)
        {
            stage = passKind switch
            {
                Scene3DRenderGraphPassKind.Compute => VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                Scene3DRenderGraphPassKind.Transfer => VK_PIPELINE_STAGE_TRANSFER_BIT,
                _ => VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT
            };
        }

        return (stage, mask);
    }

    internal static VulkanResolvedBarrierMasks ResolveTransition(
        Scene3DRenderGraphPassKind producerPassKind,
        Scene3DRenderGraphPassKind consumerPassKind,
        Scene3DRenderGraphAccess previousAccess,
        Scene3DRenderGraphAccess nextAccess,
        bool isBuffer,
        bool isDepthFormat,
        Scene3DGraphBarrierHazardKind hazardKind,
        uint oldLayout,
        uint newLayout)
    {
        var (srcStage, srcFullAccess) = ResolveStageAndAccess(producerPassKind, previousAccess);
        var (dstStage, dstFullAccess) = ResolveStageAndAccess(consumerPassKind, nextAccess);

        if (isBuffer)
        {
            oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            newLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        }
        else if (oldLayout == VK_IMAGE_LAYOUT_UNDEFINED && newLayout == VK_IMAGE_LAYOUT_UNDEFINED)
        {
            newLayout = ResolveImageLayout(consumerPassKind, nextAccess, isBuffer: false, isDepthFormat);
        }

        if (hazardKind == Scene3DGraphBarrierHazardKind.WriteAfterRead)
        {
            bool layoutChanged = !isBuffer && oldLayout != newLayout;
            if (!layoutChanged)
            {
                // WAR with unchanged layout is a pure execution barrier (no cache flush/invalidate needed).
                return new VulkanResolvedBarrierMasks(
                    SrcStageMask: srcStage,
                    DstStageMask: dstStage,
                    SrcAccessMask: 0u,
                    DstAccessMask: 0u,
                    OldLayout: oldLayout,
                    NewLayout: newLayout,
                    IsExecutionOnly: true);
            }

            // Layout transition after read requires no source write flush, only destination visibility.
            return new VulkanResolvedBarrierMasks(
                SrcStageMask: srcStage,
                DstStageMask: dstStage,
                SrcAccessMask: 0u,
                DstAccessMask: dstFullAccess,
                OldLayout: oldLayout,
                NewLayout: newLayout,
                IsExecutionOnly: false);
        }

        uint srcWriteMask = ExtractWriteAccessBits(srcFullAccess);
        if (hazardKind == Scene3DGraphBarrierHazardKind.LayoutTransition)
        {
            return new VulkanResolvedBarrierMasks(
                SrcStageMask: srcStage,
                DstStageMask: dstStage,
                SrcAccessMask: srcWriteMask,
                DstAccessMask: dstFullAccess,
                OldLayout: oldLayout,
                NewLayout: newLayout,
                IsExecutionOnly: false);
        }

        return new VulkanResolvedBarrierMasks(
            SrcStageMask: srcStage,
            DstStageMask: dstStage,
            SrcAccessMask: srcWriteMask != 0u ? srcWriteMask : srcFullAccess,
            DstAccessMask: dstFullAccess,
            OldLayout: oldLayout,
            NewLayout: newLayout,
            IsExecutionOnly: false);
    }

    internal static VulkanAsyncComputeSubmissionPlan BuildSubmissionPlan(
        Scene3DRenderGraph graph,
        VulkanComputeQueueTopology topology,
        VulkanAsyncComputeSubmissionPlan? reusablePlan = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var plan = reusablePlan ?? new VulkanAsyncComputeSubmissionPlan();

        bool canAsync = topology.CanUseAsyncComputeSubmission;
        bool requiresQfot = topology.RequiresQueueFamilyOwnershipTransfer;
        bool requestedAnyAsync = false;
        bool ranAnyAsync = false;

        int passCount = graph.PassCount;
        for (int p = 0; p < passCount; p++)
        {
            var info = graph.GetPassInfo(p);
            if (info.IsCulled) continue;
            if (info.EnableAsyncComputeRequested) requestedAnyAsync = true;
            if (info.RunsOnAsyncComputeQueue) ranAnyAsync = true;
        }

        bool fellBack = requestedAnyAsync && !canAsync;
        bool effectiveAsync = canAsync && ranAnyAsync;
        bool effectiveQfot = effectiveAsync && requiresQfot;

        plan.Reset(topology, effectiveAsync, effectiveQfot, fellBack);

        var compiledBarriers = graph.CompiledBarriers;
        for (int i = 0; i < compiledBarriers.Count; i++)
        {
            var b = compiledBarriers[i];
            bool isQfotRelease = b.HazardKind == Scene3DGraphBarrierHazardKind.QueueOwnershipRelease;
            bool isQfotAcquire = b.HazardKind == Scene3DGraphBarrierHazardKind.QueueOwnershipAcquire;

            // If caller plans against a single-queue fallback topology, collapse QFOT pairs into a clean intra-queue barrier.
            if (!effectiveQfot && (isQfotRelease || isQfotAcquire))
            {
                if (isQfotRelease)
                {
                    var next = (i + 1 < compiledBarriers.Count && compiledBarriers[i + 1].HazardKind == Scene3DGraphBarrierHazardKind.QueueOwnershipAcquire)
                        ? compiledBarriers[i + 1]
                        : b;
                    plan.AddBarrier(new VulkanPlannedPipelineBarrier(
                        ProducerPassIndex: b.ProducerPassIndex,
                        ConsumerPassIndex: b.ConsumerPassIndex,
                        IsBuffer: b.IsBuffer,
                        ResourceIndex: b.ResourceIndex,
                        MipLevel: b.MipLevel,
                        SrcStageMask: b.VkSrcStageMask,
                        DstStageMask: next.VkDstStageMask,
                        SrcAccessMask: b.VkSrcAccessMask,
                        DstAccessMask: next.VkDstAccessMask,
                        OldLayout: b.VkOldLayout,
                        NewLayout: b.VkNewLayout,
                        SrcQueueFamilyIndex: VK_QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex: VK_QUEUE_FAMILY_IGNORED,
                        IsExecutionOnly: b.VkSrcAccessMask == 0u && next.VkDstAccessMask == 0u && b.VkOldLayout == b.VkNewLayout,
                        IsQueueOwnershipRelease: false,
                        IsQueueOwnershipAcquire: false));
                }
                continue;
            }

            plan.AddBarrier(new VulkanPlannedPipelineBarrier(
                ProducerPassIndex: b.ProducerPassIndex,
                ConsumerPassIndex: b.ConsumerPassIndex,
                IsBuffer: b.IsBuffer,
                ResourceIndex: b.ResourceIndex,
                MipLevel: b.MipLevel,
                SrcStageMask: b.VkSrcStageMask,
                DstStageMask: b.VkDstStageMask,
                SrcAccessMask: b.VkSrcAccessMask,
                DstAccessMask: b.VkDstAccessMask,
                OldLayout: b.VkOldLayout,
                NewLayout: b.VkNewLayout,
                SrcQueueFamilyIndex: isQfotRelease || isQfotAcquire ? b.VkSrcQueueFamily : VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex: isQfotRelease || isQfotAcquire ? b.VkDstQueueFamily : VK_QUEUE_FAMILY_IGNORED,
                IsExecutionOnly: b.IsExecutionOnly,
                IsQueueOwnershipRelease: isQfotRelease,
                IsQueueOwnershipAcquire: isQfotAcquire));
        }

        if (effectiveAsync)
        {
            var syncPoints = graph.CompiledSyncPoints;
            for (int i = 0; i < syncPoints.Count; i++)
            {
                var sync = syncPoints[i];
                uint waitStage = sync.Kind == Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence
                    ? VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT
                    : ResolveConsumerWaitStageMask(graph, sync.WaitPassIndex);

                plan.AddSemaphoreHandoff(new VulkanPlannedSemaphoreHandoff(
                    SignalPassIndex: sync.SignalPassIndex,
                    WaitPassIndex: sync.WaitPassIndex,
                    Kind: sync.Kind,
                    SignalQueueFamily: sync.SignalQueueFamily,
                    WaitQueueFamily: sync.WaitQueueFamily,
                    WaitDstStageMask: waitStage,
                    SemaphoreId: sync.SemaphoreId));
            }
        }

        // Partition live passes into contiguous queue submission batches.
        int batchIndex = 0;
        int batchStart = -1;
        int batchLast = -1;
        int batchCount = 0;
        bool batchAsync = false;
        uint batchFamily = topology.GraphicsQueueFamilyIndex;

        void FlushBatch()
        {
            if (batchCount <= 0) return;
            int waitSem = -1;
            uint waitStage = 0u;
            int signalSem = -1;
            if (effectiveAsync)
            {
                var handoffs = plan.SemaphoreHandoffs;
                for (int s = 0; s < handoffs.Count; s++)
                {
                    var h = handoffs[s];
                    if (h.WaitPassIndex >= batchStart && h.WaitPassIndex <= batchLast)
                    {
                        waitSem = h.SemaphoreId;
                        waitStage |= h.WaitDstStageMask;
                    }
                    if (h.SignalPassIndex >= batchStart && h.SignalPassIndex <= batchLast)
                    {
                        signalSem = h.SemaphoreId;
                    }
                }
            }

            plan.AddQueueBatch(new VulkanPlannedQueueBatch(
                BatchIndex: batchIndex++,
                IsAsyncComputeQueue: batchAsync,
                QueueFamilyIndex: batchFamily,
                FirstPassIndex: batchStart,
                LastPassIndex: batchLast,
                PassCount: batchCount,
                WaitSemaphoreId: waitSem,
                WaitDstStageMask: waitStage,
                SignalSemaphoreId: signalSem));
            batchStart = -1;
            batchLast = -1;
            batchCount = 0;
        }

        for (int p = 0; p < passCount; p++)
        {
            var info = graph.GetPassInfo(p);
            if (info.IsCulled) continue;

            bool passAsync = effectiveAsync && info.RunsOnAsyncComputeQueue;
            uint passFamily = passAsync ? topology.EffectiveComputeQueueFamilyIndex : topology.GraphicsQueueFamilyIndex;

            bool mustSplit = batchCount > 0 && (passAsync != batchAsync || passFamily != batchFamily);
            if (!mustSplit && effectiveAsync && batchCount > 0)
            {
                // Split a graphics batch at semaphore signal/wait boundaries so async compute can fork & join promptly.
                var handoffs = plan.SemaphoreHandoffs;
                for (int s = 0; s < handoffs.Count; s++)
                {
                    var h = handoffs[s];
                    if (h.SignalPassIndex == batchLast || h.WaitPassIndex == p)
                    {
                        mustSplit = true;
                        break;
                    }
                }
            }

            if (mustSplit)
            {
                FlushBatch();
            }

            if (batchCount == 0)
            {
                batchStart = p;
                batchAsync = passAsync;
                batchFamily = passFamily;
            }
            batchLast = p;
            batchCount++;
        }
        FlushBatch();

        return plan;
    }

    internal static void EmitBarrierToCommandBuffer(
        DeviceDispatch api,
        nint commandBuffer,
        in VulkanPlannedPipelineBarrier barrier,
        ulong bufferOrImageHandle,
        uint imageAspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
        uint baseMipLevel = 0u,
        uint levelCount = 1u,
        uint layerCount = 1u)
    {
        ArgumentNullException.ThrowIfNull(api);
        if (commandBuffer == 0)
        {
            throw new ArgumentException("Command buffer handle must be non-zero.", nameof(commandBuffer));
        }

        if (barrier.IsExecutionOnly)
        {
            api.CmdPipelineBarrier(
                commandBuffer,
                barrier.SrcStageMask,
                barrier.DstStageMask,
                0u,
                0u, null,
                0u, null,
                0u, null);
            return;
        }

        if (barrier.IsBuffer)
        {
            var bufBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = barrier.SrcAccessMask,
                DstAccessMask = barrier.DstAccessMask,
                SrcQueueFamilyIndex = barrier.SrcQueueFamilyIndex,
                DstQueueFamilyIndex = barrier.DstQueueFamilyIndex,
                Buffer = bufferOrImageHandle,
                Offset = 0UL,
                Size = VK_WHOLE_SIZE
            };
            api.CmdPipelineBarrier(
                commandBuffer,
                barrier.SrcStageMask,
                barrier.DstStageMask,
                0u,
                0u, null,
                1u, &bufBarrier,
                0u, null);
            return;
        }

        var imgBarrier = new VkImageMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            SrcAccessMask = barrier.SrcAccessMask,
            DstAccessMask = barrier.DstAccessMask,
            OldLayout = barrier.OldLayout,
            NewLayout = barrier.NewLayout,
            SrcQueueFamilyIndex = barrier.SrcQueueFamilyIndex,
            DstQueueFamilyIndex = barrier.DstQueueFamilyIndex,
            Image = bufferOrImageHandle,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = imageAspectMask,
                BaseMipLevel = barrier.MipLevel >= 0 ? (uint)barrier.MipLevel : baseMipLevel,
                LevelCount = barrier.MipLevel >= 0 ? 1u : levelCount,
                BaseArrayLayer = 0u,
                LayerCount = layerCount
            }
        };
        api.CmdPipelineBarrier(
            commandBuffer,
            barrier.SrcStageMask,
            barrier.DstStageMask,
            0u,
            0u, null,
            0u, null,
            1u, &imgBarrier);
    }

    private static uint ResolveConsumerWaitStageMask(Scene3DRenderGraph graph, int consumerPassIndex)
    {
        var barriers = graph.GetPassBarriers(consumerPassIndex);
        uint mask = 0u;
        for (int i = 0; i < barriers.Length; i++)
        {
            if (barriers[i].IsCrossQueueHandoff && barriers[i].HazardKind != Scene3DGraphBarrierHazardKind.QueueOwnershipRelease)
            {
                mask |= barriers[i].VkDstStageMask;
            }
        }
        return mask != 0u ? mask : VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT;
    }

    private static uint ExtractWriteAccessBits(uint accessMask) =>
        accessMask & (VK_ACCESS_SHADER_WRITE_BIT
                      | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT
                      | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT
                      | VK_ACCESS_TRANSFER_WRITE_BIT
                      | VK_ACCESS_HOST_WRITE_BIT
                      | VK_ACCESS_MEMORY_WRITE_BIT);
}
