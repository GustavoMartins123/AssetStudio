using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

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

internal readonly record struct VulkanPlannedSemaphoreWait(
    int SemaphoreId,
    uint WaitDstStageMask);

internal readonly record struct VulkanPlannedQueueBatch(
    int BatchIndex,
    bool IsAsyncComputeQueue,
    uint QueueFamilyIndex,
    int FirstPassIndex,
    int LastPassIndex,
    int PassCount,
    int WaitSemaphoreId,
    uint WaitDstStageMask,
    int SignalSemaphoreId,
    int WaitSemaphoreStart = 0,
    int WaitSemaphoreCount = 0,
    int SignalSemaphoreStart = 0,
    int SignalSemaphoreCount = 0);

internal sealed class VulkanAsyncComputeSubmissionPlan
{
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _barriers = new(64);
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _qfotReleases = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedPipelineBarrier> _qfotAcquires = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedSemaphoreHandoff> _semaphores = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedQueueBatch> _batches = new(16);
    private readonly System.Collections.Generic.List<VulkanPlannedSemaphoreWait> _batchWaitSemaphores = new(32);
    private readonly System.Collections.Generic.List<int> _batchSignalSemaphores = new(32);

    internal VulkanComputeQueueTopology Topology { get; private set; }
    internal bool UsesAsyncComputeQueue { get; private set; }
    internal bool UsesQueueFamilyOwnershipTransfer { get; private set; }
    internal bool FellBackToSingleQueue { get; private set; }

    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> Barriers => _barriers;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> QfotReleaseBarriers => _qfotReleases;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedPipelineBarrier> QfotAcquireBarriers => _qfotAcquires;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedSemaphoreHandoff> SemaphoreHandoffs => _semaphores;
    internal System.Collections.Generic.IReadOnlyList<VulkanPlannedQueueBatch> QueueBatches => _batches;
    internal int BatchWaitSemaphoreCount => _batchWaitSemaphores.Count;
    internal int BatchSignalSemaphoreCount => _batchSignalSemaphores.Count;

    internal ReadOnlySpan<VulkanPlannedPipelineBarrier> BarriersSpan =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_barriers);

    internal ReadOnlySpan<VulkanPlannedSemaphoreWait> GetBatchWaitSemaphores(int batchIndex) =>
        GetBatchWaitSemaphores(_batches[batchIndex]);

    internal ReadOnlySpan<VulkanPlannedSemaphoreWait> GetBatchWaitSemaphores(scoped in VulkanPlannedQueueBatch batch) =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_batchWaitSemaphores).Slice(batch.WaitSemaphoreStart, batch.WaitSemaphoreCount);

    internal ReadOnlySpan<int> GetBatchSignalSemaphores(int batchIndex) =>
        GetBatchSignalSemaphores(_batches[batchIndex]);

    internal ReadOnlySpan<int> GetBatchSignalSemaphores(scoped in VulkanPlannedQueueBatch batch) =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_batchSignalSemaphores).Slice(batch.SignalSemaphoreStart, batch.SignalSemaphoreCount);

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
        _batchWaitSemaphores.Clear();
        _batchSignalSemaphores.Clear();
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

    internal void AppendOrMergeBatchWaitSemaphore(int batchWaitStart, int semaphoreId, uint waitDstStageMask)
    {
        for (int i = batchWaitStart; i < _batchWaitSemaphores.Count; i++)
        {
            var existing = _batchWaitSemaphores[i];
            if (existing.SemaphoreId == semaphoreId)
            {
                _batchWaitSemaphores[i] = new VulkanPlannedSemaphoreWait(semaphoreId, existing.WaitDstStageMask | waitDstStageMask);
                return;
            }
        }
        _batchWaitSemaphores.Add(new VulkanPlannedSemaphoreWait(semaphoreId, waitDstStageMask));
    }

    internal void AppendUniqueBatchSignalSemaphore(int batchSignalStart, int semaphoreId)
    {
        for (int i = batchSignalStart; i < _batchSignalSemaphores.Count; i++)
        {
            if (_batchSignalSemaphores[i] == semaphoreId)
            {
                return;
            }
        }
        _batchSignalSemaphores.Add(semaphoreId);
    }

    internal static VulkanAsyncComputeSubmissionPlan FromPreviewPlan(PreviewAsyncComputeSubmissionPlan preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var topo = new VulkanComputeQueueTopology(
            preview.Topology.GraphicsQueueFamilyIndex,
            preview.Topology.DedicatedComputeQueueFamilyIndex,
            preview.Topology.HasAsyncComputeQueueOnDevice,
            preview.Topology.TotalQueueFamilies,
            preview.Topology.ComputeCapableQueueCount);
        var plan = new VulkanAsyncComputeSubmissionPlan();
        plan.Reset(topo, preview.UsesAsyncComputeQueue, preview.UsesQueueFamilyOwnershipTransfer, preview.FellBackToSingleQueue);

        for (int i = 0; i < preview.Barriers.Count; i++)
        {
            var b = preview.Barriers[i];
            plan.AddBarrier(new VulkanPlannedPipelineBarrier(
                b.ProducerPassIndex,
                b.ConsumerPassIndex,
                b.IsBuffer,
                b.ResourceIndex,
                b.MipLevel,
                b.SrcStageMask,
                b.DstStageMask,
                b.SrcAccessMask,
                b.DstAccessMask,
                b.OldLayout,
                b.NewLayout,
                b.SrcQueueFamilyIndex,
                b.DstQueueFamilyIndex,
                b.IsExecutionOnly,
                b.IsQueueOwnershipRelease,
                b.IsQueueOwnershipAcquire));
        }

        for (int i = 0; i < preview.SemaphoreHandoffs.Count; i++)
        {
            var s = preview.SemaphoreHandoffs[i];
            plan.AddSemaphoreHandoff(new VulkanPlannedSemaphoreHandoff(
                s.SignalPassIndex,
                s.WaitPassIndex,
                s.Kind,
                s.SignalQueueFamily,
                s.WaitQueueFamily,
                s.WaitDstStageMask,
                s.SemaphoreId));
        }

        for (int i = 0; i < preview.BatchWaitSemaphores.Count; i++)
        {
            var w = preview.BatchWaitSemaphores[i];
            plan._batchWaitSemaphores.Add(new VulkanPlannedSemaphoreWait(w.SemaphoreId, w.WaitDstStageMask));
        }

        for (int i = 0; i < preview.BatchSignalSemaphores.Count; i++)
        {
            plan._batchSignalSemaphores.Add(preview.BatchSignalSemaphores[i]);
        }

        for (int i = 0; i < preview.QueueBatches.Count; i++)
        {
            var qb = preview.QueueBatches[i];
            plan.AddQueueBatch(new VulkanPlannedQueueBatch(
                qb.BatchIndex,
                qb.IsAsyncComputeQueue,
                qb.QueueFamilyIndex,
                qb.FirstPassIndex,
                qb.LastPassIndex,
                qb.PassCount,
                qb.WaitSemaphoreId,
                qb.WaitDstStageMask,
                qb.SignalSemaphoreId,
                qb.WaitSemaphoreStart,
                qb.WaitSemaphoreCount,
                qb.SignalSemaphoreStart,
                qb.SignalSemaphoreCount));
        }

        return plan;
    }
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
            int waitStart = plan.BatchWaitSemaphoreCount;
            int signalStart = plan.BatchSignalSemaphoreCount;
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
                        if (waitSem < 0)
                        {
                            waitSem = h.SemaphoreId;
                        }
                        waitStage |= h.WaitDstStageMask;
                        plan.AppendOrMergeBatchWaitSemaphore(waitStart, h.SemaphoreId, h.WaitDstStageMask);
                    }
                    if (h.SignalPassIndex >= batchStart && h.SignalPassIndex <= batchLast)
                    {
                        if (signalSem < 0)
                        {
                            signalSem = h.SemaphoreId;
                        }
                        plan.AppendUniqueBatchSignalSemaphore(signalStart, h.SemaphoreId);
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
                SignalSemaphoreId: signalSem,
                WaitSemaphoreStart: waitStart,
                WaitSemaphoreCount: plan.BatchWaitSemaphoreCount - waitStart,
                SignalSemaphoreStart: signalStart,
                SignalSemaphoreCount: plan.BatchSignalSemaphoreCount - signalStart));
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
        uint layerCount = 1u,
        bool useSync2 = false)
    {
        ArgumentNullException.ThrowIfNull(api);
        if (commandBuffer == 0)
        {
            throw new ArgumentException("Command buffer handle must be non-zero.", nameof(commandBuffer));
        }

        if (useSync2 && api.CmdPipelineBarrier2 != null)
        {
            EmitBarrier2ToCommandBuffer(api, commandBuffer, in barrier, bufferOrImageHandle, imageAspectMask, baseMipLevel, levelCount, layerCount);
            return;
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

    internal static void EmitBarrier2ToCommandBuffer(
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

        ulong srcStage2 = barrier.IsQueueOwnershipAcquire ? VK_PIPELINE_STAGE_2_NONE : (ulong)barrier.SrcStageMask;
        ulong dstStage2 = barrier.IsQueueOwnershipRelease ? VK_PIPELINE_STAGE_2_NONE : (ulong)barrier.DstStageMask;
        ulong srcAccess2 = barrier.IsQueueOwnershipAcquire ? VK_ACCESS_2_NONE : (ulong)barrier.SrcAccessMask;
        ulong dstAccess2 = barrier.IsQueueOwnershipRelease ? VK_ACCESS_2_NONE : (ulong)barrier.DstAccessMask;

        if (barrier.IsExecutionOnly)
        {
            var memBarrier = new VkMemoryBarrier2
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                SrcStageMask = srcStage2,
                SrcAccessMask = VK_ACCESS_2_NONE,
                DstStageMask = dstStage2,
                DstAccessMask = VK_ACCESS_2_NONE
            };
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                MemoryBarrierCount = 1u,
                PMemoryBarriers = &memBarrier
            };
            api.CmdPipelineBarrier2(commandBuffer, &depInfo);
            return;
        }

        if (barrier.IsBuffer)
        {
            var bufBarrier = new VkBufferMemoryBarrier2
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2,
                SrcStageMask = srcStage2,
                SrcAccessMask = srcAccess2,
                DstStageMask = dstStage2,
                DstAccessMask = dstAccess2,
                SrcQueueFamilyIndex = barrier.SrcQueueFamilyIndex,
                DstQueueFamilyIndex = barrier.DstQueueFamilyIndex,
                Buffer = bufferOrImageHandle,
                Offset = 0UL,
                Size = VK_WHOLE_SIZE
            };
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                BufferMemoryBarrierCount = 1u,
                PBufferMemoryBarriers = &bufBarrier
            };
            api.CmdPipelineBarrier2(commandBuffer, &depInfo);
            return;
        }

        var imgBarrier = new VkImageMemoryBarrier2
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
            SrcStageMask = srcStage2,
            SrcAccessMask = srcAccess2,
            DstStageMask = dstStage2,
            DstAccessMask = dstAccess2,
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
        var imgDep = new VkDependencyInfo
        {
            SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
            ImageMemoryBarrierCount = 1u,
            PImageMemoryBarriers = &imgBarrier
        };
        api.CmdPipelineBarrier2(commandBuffer, &imgDep);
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
