using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct PendingComputeQfotImage(
    VkTextureResource Texture,
    uint Layout,
    uint ComputeQueueFamilyIndex);

internal readonly record struct PendingComputeQfotBuffer(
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
    internal readonly List<(ulong Pool, ulong Set)> AllocatedSets = new();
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
        IsPending = true;
        _recordingBufferSequence = 0UL;
    }

    internal bool TryPollComplete()
    {
        if (!IsPending) return true;
        if (_lane != null && _lane.TryPollComplete())
        {
            IsPending = false;
            ReleaseUnsubmittedSets();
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
        context.QueueGraphicsWaitOnComputeTimeline(_lane.PendingTimelineValue, waitStageMask);
        return true;
    }

    internal void EmitPendingGraphicsAcquires(nint graphicsCmd, VulkanImageBarriers barriers, Func<ulong, bool>? isBufferLive = null)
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
                if (item.Buffer == 0 || (isBufferLive != null && !isBufferLive(item.Buffer))) continue;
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

    internal void SubmitComputePlan(
        VulkanAsyncComputeSubmissionPlan plan,
        Action<nint, VulkanPlannedQueueBatch>? recordBatch = null,
        Action? flushGraphicsBatch = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var batches = plan.QueueBatches;
        if (batches.Count == 0)
        {
            return;
        }

        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            if (batch.IsAsyncComputeQueue && context.Capabilities.AsyncCompute)
            {
                Wait();
                flushGraphicsBatch?.Invoke();
                nint cmd = Begin();
                recordBatch?.Invoke(cmd, batch);
                Submit();
                if (!TryQueueGpuWaitOnGraphics(
                    batch.WaitDstStageMask != 0u
                        ? (ulong)batch.WaitDstStageMask
                        : VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT))
                {
                    Wait();
                }
            }
            else if (recordBatch != null)
            {
                nint cmd = context.BeginOneShot();
                recordBatch(cmd, batch);
                context.EndAndSubmitOneShot();
            }
        }
    }

    internal void Wait()
    {
        if (!IsPending) return;
        _lane!.Wait();
        IsPending = false;
        ReleaseUnsubmittedSets();
    }

    internal void ReleaseUnsubmittedSets()
    {
        if (IsPending) return;
        foreach (var (pool, set) in AllocatedSets)
            context.FreeDescriptorSet(pool, set);
        AllocatedSets.Clear();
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
