using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct PendingComputeQfotImage(
    VkTextureResource Texture,
    uint Layout,
    uint ComputeQueueFamilyIndex);

internal readonly record struct PendingComputeQfotBuffer(
    IVulkanGraphicsBuffer Owner,
    ulong Buffer,
    ulong Size,
    uint ComputeQueueFamilyIndex);

/// <summary>Owns the async compute lane, timeline-coordinated GPU handoffs, and descriptor lifetime.</summary>
internal sealed unsafe class VulkanComputeSubmission(VulkanContext context) : IDisposable
{
    private VulkanCommandLane? _lane;
    private ulong _bufferSequence;
    private ulong _recordingBufferSequence;
    internal bool IsPending { get; private set; }
    private bool _graphicsWaitQueued;
    internal readonly List<(ulong Pool, ulong Set)> AllocatedSets = new();
    private List<(ulong Buffer, VulkanMemoryAllocation Allocation, VulkanResourceRetirement Retirement, ulong GraphicsSequence)>? _uniformCopies;

    // A graphics upload slot may rewind before the compute lane completes.
    // Give incompatible UBO ranges their own suballocation for that dispatch.
    internal UploadRingSlice AllocateUniformCopy(ulong size, VulkanResourceRetirement retirement, ulong graphicsCopySequence)
    {
        var copies = _uniformCopies ??= new();
        copies.EnsureCapacity(copies.Count + 1);
        bool gpuCopy = graphicsCopySequence != 0;
        context.CreateBufferSuballocated(size, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            gpuCopy ? VulkanMemoryDomain.DeviceLocal : VulkanMemoryDomain.HostUpload,
            out ulong buffer, out var allocation,
            concurrentFamilies: gpuCopy ? [context.QueueFamilyIndex, ComputeQueueFamilyIndex] : []);
        copies.Add((buffer, allocation, retirement, graphicsCopySequence));
        return new UploadRingSlice(buffer, 0, (nint)allocation.MappedPtr, -1);
    }
    internal readonly List<PendingComputeQfotImage> PendingGraphicsAcquireImages = new(8);
    internal readonly List<PendingComputeQfotBuffer> PendingGraphicsAcquireBuffers = new(8);

    // The compute timeline/fence is independent of the graphics command slots. Each attempt, including a
    // failed descriptor resolution, gets a distinct sequence so old references cannot become live.
    internal ulong BeginBufferTracking()
    {
        ulong seq = ++_bufferSequence;
        _recordingBufferSequence = seq;
        return seq;
    }

    internal void CancelBufferTracking() => _recordingBufferSequence = 0UL;

    internal ulong PendingBufferSequence => IsPending ? _bufferSequence : _recordingBufferSequence;
    internal bool IsDedicatedComputeFamily => _lane?.IsDedicatedComputeFamily ?? (context.Capabilities.AsyncCompute && context.AsyncComputeQueue != 0 && context.AsyncComputeQueueFamilyIndex != context.QueueFamilyIndex);
    internal uint ComputeQueueFamilyIndex => _lane?.QueueFamilyIndex ?? (context.Capabilities.AsyncCompute && context.AsyncComputeQueue != 0 ? context.AsyncComputeQueueFamilyIndex : context.QueueFamilyIndex);
    internal ulong PendingTimelineValue => IsPending ? (_lane?.PendingTimelineValue ?? 0UL) : 0UL;
    internal bool HasPendingGraphicsAcquires => PendingGraphicsAcquireImages.Count > 0 || PendingGraphicsAcquireBuffers.Count > 0;

    internal nint Begin()
    {
        _lane ??= new VulkanCommandLane(context, secondary: false);
        _lane.Begin();
        return _lane.Command;
    }

    internal void Submit(ulong waitGraphicsTimelineOverride = 0)
    {
        _lane!.End();
        _lane.SubmitCompute(waitGraphicsTimelineOverride);
        _graphicsWaitQueued = false;
        IsPending = true;
        _recordingBufferSequence = 0UL;
    }

    internal bool TryPollComplete()
    {
        if (!IsPending) return true;
        ulong signal = PendingTimelineValue;
        if (_lane != null && _lane.TryPollComplete())
        {
            CompleteOnHost(signal);
            return true;
        }
        return false;
    }

    internal bool TryQueueGpuWaitOnGraphics(ulong waitStageMask)
    {
        if (!IsPending || _lane == null || !context.UsesTimelineSync || _lane.PendingTimelineValue == 0)
        {
            return false;
        }
        context.QueueGraphicsWaitOnComputeTimeline(_lane.PendingTimelineValue,
            HasPendingGraphicsAcquires ? VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT : waitStageMask);
        _graphicsWaitQueued = true;
        return true;
    }

    internal void ForgetPendingAcquires(IVulkanGraphicsBuffer owner)
    {
        for (int i = PendingGraphicsAcquireBuffers.Count - 1; i >= 0; i--)
            if (ReferenceEquals(PendingGraphicsAcquireBuffers[i].Owner, owner))
                PendingGraphicsAcquireBuffers.RemoveAt(i);
    }

    internal void ForgetPendingAcquires(VkTextureResource texture)
    {
        for (int i = PendingGraphicsAcquireImages.Count - 1; i >= 0; i--)
            if (ReferenceEquals(PendingGraphicsAcquireImages[i].Texture, texture))
                PendingGraphicsAcquireImages.RemoveAt(i);
    }

    internal void EmitPendingGraphicsAcquires(nint graphicsCmd, VulkanImageBarriers barriers, ulong batchSequence)
    {
        if (!HasPendingGraphicsAcquires)
        {
            return;
        }

        if (PendingGraphicsAcquireImages.Count > 0)
        {
            if (context.UsesSynchronization2)
            {
                int barrierCount = 0;
                for (int i = 0; i < PendingGraphicsAcquireImages.Count; i++)
                {
                    var item = PendingGraphicsAcquireImages[i];
                    if (item.Texture.Image == 0) continue;
                    item.Texture.LastUsedInBatchSeq = batchSequence;
                    (ulong dstStage, ulong dstAccess) = VulkanContext.LayoutToStageAccess2(item.Layout, isSource: false);
                    barriers.Append2Qfot(
                        item.Texture,
                        item.Texture.Format.AspectMask,
                        item.Layout,
                        item.Layout,
                        VK_PIPELINE_STAGE_2_NONE,
                        VK_ACCESS_2_NONE,
                        dstStage,
                        dstAccess,
                        item.ComputeQueueFamilyIndex,
                        context.QueueFamilyIndex,
                        ref barrierCount);
                }
                if (barrierCount > 0)
                {
                    barriers.Flush2(graphicsCmd, barrierCount);
                }
            }
            else
            {
                for (int i = 0; i < PendingGraphicsAcquireImages.Count; i++)
                {
                    var item = PendingGraphicsAcquireImages[i];
                    if (item.Texture.Image == 0) continue;
                    item.Texture.LastUsedInBatchSeq = batchSequence;
                    context.TransitionImageLayout(
                        graphicsCmd,
                        item.Texture.Image,
                        item.Texture.Format.AspectMask,
                        item.Layout,
                        item.Layout,
                        (uint)item.Texture.Desc.MipLevels,
                        item.Texture.ArrayLayers,
                        srcQueueFamilyIndex: item.ComputeQueueFamilyIndex,
                        dstQueueFamilyIndex: context.QueueFamilyIndex);
                }
            }
            PendingGraphicsAcquireImages.Clear();
        }

        if (PendingGraphicsAcquireBuffers.Count > 0)
        {
            const ulong consumerStages =
                VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT |
                VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
                VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
                VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
            const ulong consumerAccess =
                VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT |
                VK_ACCESS_2_SHADER_STORAGE_READ_BIT |
                VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                VK_ACCESS_2_TRANSFER_READ_BIT;

            for (int i = 0; i < PendingGraphicsAcquireBuffers.Count; i++)
            {
                var item = PendingGraphicsAcquireBuffers[i];
                // The acquire itself references this backing even if no draw uses it.
                item.Owner.LastUsedInBatchSeq = batchSequence;
                context.EmitBufferBarrier2(
                    graphicsCmd,
                    item.Buffer,
                    0UL,
                    item.Size,
                    VK_PIPELINE_STAGE_2_NONE,
                    VK_ACCESS_2_NONE,
                    consumerStages,
                    consumerAccess,
                    item.ComputeQueueFamilyIndex,
                    context.QueueFamilyIndex);
            }
            PendingGraphicsAcquireBuffers.Clear();
        }
    }

    internal static ulong GraphicsConsumerStages(VulkanAsyncComputeSubmissionPlan plan,
        in VulkanPlannedQueueBatch producer)
    {
        ulong stages = 0;
        var signals = plan.GetBatchSignalSemaphores(producer);
        foreach (var handoff in plan.SemaphoreHandoffs)
        {
            if (handoff.WaitQueueFamily != plan.Topology.GraphicsQueueFamilyIndex ||
                handoff.SignalPassIndex < producer.FirstPassIndex || handoff.SignalPassIndex > producer.LastPassIndex)
                continue;
            if (!signals.Contains(handoff.SemaphoreId))
                throw new InvalidOperationException("Compute handoff has no matching signal in its batch.");
            stages |= handoff.WaitDstStageMask;
        }
        // The graph can end with a compute result consumed by a later, external pass.
        return stages == 0 || plan.UsesQueueFamilyOwnershipTransfer ? VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT : stages;
    }

    internal void SubmitComputePlan(
        VulkanAsyncComputeSubmissionPlan plan,
        Func<nint, VulkanPlannedQueueBatch, int> recordBatch,
        Action flushGraphicsBatch)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var batches = plan.QueueBatches;
        if (batches.Count == 0)
        {
            return;
        }
        ArgumentNullException.ThrowIfNull(recordBatch);
        ArgumentNullException.ThrowIfNull(flushGraphicsBatch);
        for (int i = 0; i < batches.Count; i++)
        {
            if (batches[i].PassCount <= 0)
                throw new ArgumentException("A Vulkan submission batch must contain a pass.", nameof(plan));
            if (batches[i].IsAsyncComputeQueue && !context.Capabilities.AsyncCompute)
                throw new NotSupportedException("The planned compute queue is unavailable.");
            if (batches[i].IsAsyncComputeQueue)
                _ = GraphicsConsumerStages(plan, batches[i]);
        }

        // A primary may already be recording in the active slot. Close it before the plan
        // starts using that pool, even when the first planned batch is graphics.
        flushGraphicsBatch();
        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            if (batch.IsAsyncComputeQueue)
            {
                if (!TryPollComplete()) Wait();
                nint cmd = Begin();
                if (recordBatch(cmd, batch) <= 0)
                    throw new InvalidOperationException("The Vulkan batch did not record any commands.");
                Submit();
                if (!TryQueueGpuWaitOnGraphics(GraphicsConsumerStages(plan, batch)))
                {
                    Wait();
                }
            }
            else
            {
                nint cmd = context.BeginOneShot();
                if (recordBatch(cmd, batch) <= 0)
                    throw new InvalidOperationException("The Vulkan batch did not record any commands.");
                // Raw graph commands have no per-resource batch stamps. Retire them before returning ownership.
                context.EndAndSubmitOneShot();
            }
        }
    }

    internal void Wait()
    {
        if (!IsPending) return;
        ulong signal = PendingTimelineValue;
        _lane!.Wait();
        CompleteOnHost(signal);
    }

    private void CompleteOnHost(ulong signal)
    {
        // Polling or waiting on the host retires the pool, but does not make the
        // compute writes visible to a subsequent submission on the graphics queue.
        if (signal != 0 && !_graphicsWaitQueued)
            context.QueueGraphicsWaitOnComputeTimeline(signal, VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT);
        else if (_graphicsWaitQueued)
            context.CoverPendingComputeConsumers(signal);
        IsPending = false;
        ReleaseUnsubmittedSets();
    }

    internal void ReleaseUnsubmittedSets()
    {
        if (IsPending) return;
        foreach (var (pool, set) in AllocatedSets)
            context.FreeDescriptorSet(pool, set);
        AllocatedSets.Clear();
        if (_uniformCopies is { Count: > 0 } copies)
        {
            foreach (var copy in copies)
                copy.Retirement.RetireBuffer(copy.Buffer, copy.Allocation, copy.GraphicsSequence);
            copies.Clear();
        }
    }

    internal void ReleaseAfterDeviceIdle()
    {
        IsPending = false;
        _recordingBufferSequence = 0UL;
        PendingGraphicsAcquireImages.Clear();
        PendingGraphicsAcquireBuffers.Clear();
        ReleaseUnsubmittedSets();
        _lane?.ReleaseAfterDeviceIdle();
        _lane = null;
        context.ReleaseSubmissionSyncObjectsAfterDeviceIdle();
    }

    public void Dispose()
    {
        try
        {
            Wait();
        }
        finally
        {
            ReleaseAfterDeviceIdle();
        }
    }
}
