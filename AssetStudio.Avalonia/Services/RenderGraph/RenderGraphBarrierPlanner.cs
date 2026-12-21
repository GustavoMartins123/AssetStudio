#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;
using static AssetStudio.Avalonia.Services.Scene3DRenderGraph;

namespace AssetStudio.Avalonia.Services;

internal sealed class RenderGraphBarrierPlanner(
    List<LogicalResource> _logicalResources,
    List<PassRecord> _passes,
    List<Scene3DGraphBarrier> _compiledBarriers,
    List<Scene3DGraphQueueSyncPoint> _compiledSyncPoints,
    List<TrackedResourceState> _textureSubresourceStates,
    List<TrackedResourceState> _bufferStates)
{
    internal void EvaluateTextureAccessBarrier(
        int passIndex,
        in PassRecord pass,
        in Scene3DGraphResourceAccess acc,
        bool requiresQfot,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var res = _logicalResources[acc.ResourceIndex];
        bool isDepth = PreviewTextureFormatInfo.IsDepthFormat(res.Desc.Format);
        int mipStart = acc.MipLevel >= 0 ? Math.Clamp(acc.MipLevel, 0, res.SubresourceStateCount - 1) : 0;
        int mipEnd = acc.MipLevel >= 0 ? mipStart + 1 : res.SubresourceStateCount;

        // Track whether we can coalesce a whole-texture barrier (when all mips share identical prior state).
        bool wholeTextureUniform = acc.MipLevel < 0 && res.SubresourceStateCount > 1;
        if (wholeTextureUniform)
        {
            var first = _textureSubresourceStates[res.SubresourceStateStart];
            for (int m = 1; m < res.SubresourceStateCount; m++)
            {
                var cur = _textureSubresourceStates[res.SubresourceStateStart + m];
                if (cur.HasBeenAccessed != first.HasBeenAccessed
                    || cur.LastPassIndex != first.LastPassIndex
                    || cur.LastAccess != first.LastAccess
                    || cur.LastPassKind != first.LastPassKind
                    || cur.LastQueueFamily != first.LastQueueFamily
                    || cur.CurrentLayout != first.CurrentLayout)
                {
                    wholeTextureUniform = false;
                    break;
                }
            }
        }

        if (wholeTextureUniform)
        {
            var state = _textureSubresourceStates[res.SubresourceStateStart];
            EvaluateSingleResourceState(
                passIndex,
                in pass,
                isBuffer: false,
                resourceIndex: acc.ResourceIndex,
                mipLevel: -1,
                isDepthFormat: isDepth,
                nextAccess: acc.Access,
                nextBindingSlot: acc.BindingSlot,
                requiresQfot: requiresQfot,
                ref state,
                ref nextSemaphoreId,
                ref d3d11UavUnbinds,
                ref d3d11SrvUnbinds,
                ref eliminatedRedundantBarriers,
                ref qfotTransitions);

            for (int m = 0; m < res.SubresourceStateCount; m++)
            {
                _textureSubresourceStates[res.SubresourceStateStart + m] = state;
            }
            return;
        }

        for (int m = mipStart; m < mipEnd; m++)
        {
            int stateIdx = res.SubresourceStateStart + m;
            var state = _textureSubresourceStates[stateIdx];
            int reportedMip = acc.MipLevel >= 0 || res.SubresourceStateCount > 1 ? m : -1;
            EvaluateSingleResourceState(
                passIndex,
                in pass,
                isBuffer: false,
                resourceIndex: acc.ResourceIndex,
                mipLevel: reportedMip,
                isDepthFormat: isDepth,
                nextAccess: acc.Access,
                nextBindingSlot: acc.BindingSlot,
                requiresQfot: requiresQfot,
                ref state,
                ref nextSemaphoreId,
                ref d3d11UavUnbinds,
                ref d3d11SrvUnbinds,
                ref eliminatedRedundantBarriers,
                ref qfotTransitions);
            _textureSubresourceStates[stateIdx] = state;
        }
    }

    internal void EvaluateBufferAccessBarrier(
        int passIndex,
        in PassRecord pass,
        in Scene3DGraphResourceAccess acc,
        bool requiresQfot,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var state = _bufferStates[acc.ResourceIndex];
        EvaluateSingleResourceState(
            passIndex,
            in pass,
            isBuffer: true,
            resourceIndex: acc.ResourceIndex,
            mipLevel: -1,
            isDepthFormat: false,
            nextAccess: acc.Access,
            nextBindingSlot: acc.BindingSlot,
            requiresQfot: requiresQfot,
            ref state,
            ref nextSemaphoreId,
            ref d3d11UavUnbinds,
            ref d3d11SrvUnbinds,
            ref eliminatedRedundantBarriers,
            ref qfotTransitions);
        _bufferStates[acc.ResourceIndex] = state;
    }

    private void EvaluateSingleResourceState(
        int passIndex,
        in PassRecord pass,
        bool isBuffer,
        int resourceIndex,
        int mipLevel,
        bool isDepthFormat,
        Scene3DRenderGraphAccess nextAccess,
        int nextBindingSlot,
        bool requiresQfot,
        ref TrackedResourceState state,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var nextLayout = VulkanComputeBarrierPlanner.ResolveImageLayout(pass.Kind, nextAccess, isBuffer, isDepthFormat);

        if (!state.HasBeenAccessed)
        {
            // Initial use of resource in this frame.
            state.HasBeenAccessed = true;
            state.LastPassIndex = passIndex;
            state.LastPassKind = pass.Kind;
            state.LastAccess = nextAccess;
            state.LastQueueFamily = pass.QueueFamilyIndex;
            state.CurrentLayout = nextLayout;
            state.LastBindingSlot = nextBindingSlot;
            return;
        }

        if (state.LastPassIndex == passIndex)
        {
            // Same-pass combined access (e.g. different subresource handled separately, or combined flags).
            state.LastAccess |= nextAccess;
            state.CurrentLayout = nextLayout;
            if (nextBindingSlot >= 0) state.LastBindingSlot = nextBindingSlot;
            return;
        }

        bool prevWrite = state.LastAccess.IsWrite();
        bool nextWrite = nextAccess.IsWrite();
        bool layoutChanged = !isBuffer && state.CurrentLayout != nextLayout;

        var producerPass = _passes[state.LastPassIndex];
        bool crossQueue = producerPass.RunsOnAsyncComputeQueue != pass.RunsOnAsyncComputeQueue;
        bool crossFamily = requiresQfot && state.LastQueueFamily != pass.QueueFamilyIndex;

        bool prevUav = state.LastAccess.IsUnorderedAccess(state.LastPassKind);
        bool nextUav = nextAccess.IsUnorderedAccess(pass.Kind);
        bool prevSrv = state.LastAccess.IsShaderResourceRead(state.LastPassKind);
        bool nextSrv = nextAccess.IsShaderResourceRead(pass.Kind);

        bool needsD3D11UavUnbind = prevUav && !nextUav;
        bool needsD3D11SrvUnbind = prevSrv && (nextUav
            || (nextAccess & (Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.DepthAttachment)) != 0);

        Scene3DGraphBarrierHazardKind hazardKind;
        if (prevWrite && !nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.ReadAfterWrite;
        }
        else if (prevWrite && nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.WriteAfterWrite;
        }
        else if (!prevWrite && nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.WriteAfterRead;
        }
        else if (layoutChanged || crossQueue)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.LayoutTransition;
        }
        else
        {
            // Pure Read -> Read on same queue & compatible layout: no barrier needed!
            eliminatedRedundantBarriers++;
            state.LastPassIndex = passIndex;
            state.LastPassKind = pass.Kind;
            state.LastAccess = nextAccess;
            if (nextBindingSlot >= 0) state.LastBindingSlot = nextBindingSlot;
            return;
        }

        if (needsD3D11UavUnbind) d3d11UavUnbinds++;
        if (needsD3D11SrvUnbind) d3d11SrvUnbinds++;

        var vk = VulkanComputeBarrierPlanner.ResolveTransition(
            state.LastPassKind,
            pass.Kind,
            state.LastAccess,
            nextAccess,
            isBuffer,
            isDepthFormat,
            hazardKind,
            state.CurrentLayout,
            nextLayout);

        if (crossQueue)
        {
            var syncKind = pass.RunsOnAsyncComputeQueue
                ? Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence
                : Scene3DGraphSyncPointKind.AsyncComputeToGraphicsFence;
            RegisterCrossQueueSyncPoint(
                state.LastPassIndex,
                passIndex,
                syncKind,
                state.LastQueueFamily,
                pass.QueueFamilyIndex,
                ref nextSemaphoreId);
        }

        if (crossFamily)
        {
            // Emit explicit Vulkan Queue Family Ownership Transfer (Release on source family + Acquire on destination family).
            qfotTransitions++;
            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: Scene3DGraphBarrierHazardKind.QueueOwnershipRelease,
                RequiresD3D11UavUnbind: needsD3D11UavUnbind,
                RequiresD3D11SrvUnbind: needsD3D11SrvUnbind,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: vk.SrcStageMask,
                VkDstStageMask: VulkanApi.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                VkSrcAccessMask: vk.SrcAccessMask,
                VkDstAccessMask: 0u,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: state.LastQueueFamily,
                VkDstQueueFamily: pass.QueueFamilyIndex,
                IsCrossQueueHandoff: true,
                IsExecutionOnly: false));

            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: Scene3DGraphBarrierHazardKind.QueueOwnershipAcquire,
                RequiresD3D11UavUnbind: false,
                RequiresD3D11SrvUnbind: false,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: VulkanApi.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                VkDstStageMask: vk.DstStageMask,
                VkSrcAccessMask: 0u,
                VkDstAccessMask: vk.DstAccessMask,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: state.LastQueueFamily,
                VkDstQueueFamily: pass.QueueFamilyIndex,
                IsCrossQueueHandoff: true,
                IsExecutionOnly: false));
        }
        else
        {
            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: hazardKind,
                RequiresD3D11UavUnbind: needsD3D11UavUnbind,
                RequiresD3D11SrvUnbind: needsD3D11SrvUnbind,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: vk.SrcStageMask,
                VkDstStageMask: vk.DstStageMask,
                VkSrcAccessMask: vk.SrcAccessMask,
                VkDstAccessMask: vk.DstAccessMask,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: VulkanApi.VK_QUEUE_FAMILY_IGNORED,
                VkDstQueueFamily: VulkanApi.VK_QUEUE_FAMILY_IGNORED,
                IsCrossQueueHandoff: crossQueue,
                IsExecutionOnly: vk.IsExecutionOnly));
        }

        state.LastPassIndex = passIndex;
        state.LastPassKind = pass.Kind;
        state.LastAccess = nextAccess;
        state.LastQueueFamily = pass.QueueFamilyIndex;
        state.CurrentLayout = nextLayout;
        state.LastBindingSlot = nextBindingSlot;
    }

    private void RegisterCrossQueueSyncPoint(
        int signalPassIndex,
        int waitPassIndex,
        Scene3DGraphSyncPointKind kind,
        uint signalQueueFamily,
        uint waitQueueFamily,
        ref int nextSemaphoreId)
    {
        for (int i = 0; i < _compiledSyncPoints.Count; i++)
        {
            var existing = _compiledSyncPoints[i];
            if (existing.SignalPassIndex == signalPassIndex
                && existing.WaitPassIndex == waitPassIndex
                && existing.Kind == kind)
            {
                return;
            }
        }

        _compiledSyncPoints.Add(new Scene3DGraphQueueSyncPoint(
            SignalPassIndex: signalPassIndex,
            WaitPassIndex: waitPassIndex,
            Kind: kind,
            SignalQueueFamily: signalQueueFamily,
            WaitQueueFamily: waitQueueFamily,
            SemaphoreId: nextSemaphoreId++));
    }

}
