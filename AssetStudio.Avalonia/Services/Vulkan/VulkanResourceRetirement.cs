using System;
using System.Collections.Generic;
using System.Diagnostics;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

// Deferred resource retirement queue (drains automatically when command slot fences complete, zero vkDeviceWaitIdle)
internal enum DeferredDestroyKind : byte
{
    Buffer,
    Texture,
    Sampler,
    GraphicsPipeline,
    ComputePipeline,
    Framebuffer,
    DescriptorSet
}

internal readonly struct DeferredDestroyEntry
{
    internal long QueuedAt { get; init; }
    public DeferredDestroyKind Kind { get; init; }
    public ulong LastUsedBatchSeq { get; init; }
    public ulong LastTransferValue { get; init; }
    public ulong Handle { get; init; }
    public ulong DescriptorPool { get; init; }
    public VulkanMemoryAllocation Allocation { get; init; }
    public VkTextureResource? Texture { get; init; }
    public VkGraphicsPipelineResource? GraphicsPipeline { get; init; }
    public VkComputePipelineResource? ComputePipeline { get; init; }
}

/// <summary>Owns resources once detached, until their recording batch and submission fence have retired.</summary>
internal sealed unsafe class VulkanResourceRetirement(VulkanContext context, VulkanCommandBatch batch)
{
    internal int Pending => _deferredDestroys.Count;
    internal long PendingBytes => (long)Math.Min(_pendingBytes, (ulong)long.MaxValue);
    private readonly List<DeferredDestroyEntry> _deferredDestroys = new();
    private readonly List<ulong> _waitSequenceScratch = new(context.CommandSlotCount);
    private ulong _pendingBytes;
    internal long PeakBytes { get; private set; }
    internal int PeakCount { get; private set; }
    internal double OldestMilliseconds => Pending == 0 ? 0 : Stopwatch.GetElapsedTime(_deferredDestroys[0].QueuedAt).TotalMilliseconds;
    internal ulong OldestSequence => Pending == 0 ? 0 : _deferredDestroys[0].LastUsedBatchSeq;

    internal Action<PersistentBindlessSet>? OnFreeBindlessSet { get; set; }

    internal int Enqueued { get; private set; }
    internal int Reclaimed { get; private set; }

    internal void WaitForPendingBatchSequences()
    {
        if (_deferredDestroys.Count == 0)
        {
            return;
        }
        _waitSequenceScratch.Clear();
        ulong lastTransfer = 0;
        for (int i = 0; i < _deferredDestroys.Count; i++)
        {
            lastTransfer = Math.Max(lastTransfer, _deferredDestroys[i].LastTransferValue);
            ulong seq = _deferredDestroys[i].LastUsedBatchSeq;
            if (seq == 0 || (batch.IsOpen && seq == batch.Sequence) || _waitSequenceScratch.Contains(seq))
            {
                continue;
            }
            if (context.IsBatchSeqInFlight(seq))
            {
                _waitSequenceScratch.Add(seq);
            }
        }
        for (int i = 0; i < _waitSequenceScratch.Count; i++)
        {
            context.WaitForBatchSequence(_waitSequenceScratch[i]);
        }
        context.WaitForRetiredTransfer(lastTransfer);
        _waitSequenceScratch.Clear();
    }

    internal void RetireBuffer(ulong buffer, VulkanMemoryAllocation allocation, ulong lastUse, ulong transfer = 0) =>
        Enqueue(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.Buffer,
            LastUsedBatchSeq = lastUse,
            LastTransferValue = transfer,
            Handle = buffer,
            Allocation = allocation
        });

    internal void Enqueue(DeferredDestroyEntry entry)
    {
        Enqueued++;
        bool inUse = entry.LastTransferValue != 0 || (batch.IsOpen && entry.LastUsedBatchSeq == batch.Sequence)
            || (entry.Kind == DeferredDestroyKind.DescriptorSet
                ? context.IsBatchSeqInFlight(entry.LastUsedBatchSeq)
                : context.IsTimelineSequenceInFlight(entry.LastUsedBatchSeq));
        if (!inUse)
        {
            ExecuteDeferredDestroy(in entry);
            Reclaimed++;
            return;
        }
        _deferredDestroys.Add(entry with { QueuedAt = Stopwatch.GetTimestamp() });
        _pendingBytes = SaturatingAdd(_pendingBytes, GetEntryBytes(in entry));
        PeakBytes = Math.Max(PeakBytes, PendingBytes);
        PeakCount = Math.Max(PeakCount, Pending);
    }

    internal void Drain(bool forceAll)
    {
        if (_deferredDestroys.Count == 0)
        {
            return;
        }
        ulong completedSeq = forceAll ? ulong.MaxValue : context.CompletedGraphicsSequence;
        ulong? completedTransfer = null;
        int write = 0;
        for (int i = 0; i < _deferredDestroys.Count; i++)
        {
            var entry = _deferredDestroys[i];
            bool inUse = !forceAll && (
                (entry.LastTransferValue != 0 && entry.LastTransferValue > (completedTransfer ??= context.CompletedTransferValue)) ||
                (batch.IsOpen && entry.LastUsedBatchSeq == batch.Sequence) ||
                (entry.LastUsedBatchSeq > completedSeq && context.IsBatchSeqInFlight(entry.LastUsedBatchSeq)));
            if (inUse)
            {
                _deferredDestroys[write++] = entry;
            }
            else
            {
                ulong bytes = GetEntryBytes(in entry);
                _pendingBytes = _pendingBytes > bytes ? _pendingBytes - bytes : 0UL;
                ExecuteDeferredDestroy(in entry);
                Reclaimed++;
            }
        }
        if (write < _deferredDestroys.Count)
        {
            _deferredDestroys.RemoveRange(write, _deferredDestroys.Count - write);
        }
    }

    private static ulong GetEntryBytes(in DeferredDestroyEntry entry) => entry.Kind switch
    {
        DeferredDestroyKind.Buffer => entry.Allocation.Size,
        DeferredDestroyKind.Texture => entry.Texture?.Allocation.Size ?? 0UL,
        _ => 0UL
    };

    private static ulong SaturatingAdd(ulong a, ulong b) =>
        ulong.MaxValue - a < b ? ulong.MaxValue : a + b;

    private void ExecuteDeferredDestroy(in DeferredDestroyEntry entry)
    {
        switch (entry.Kind)
        {
            case DeferredDestroyKind.Buffer:
                DestroyBuffer(entry.Handle, entry.Allocation);
                break;
            case DeferredDestroyKind.Texture:
                if (entry.Texture != null) DestroyTextureResource(entry.Texture);
                break;
            case DeferredDestroyKind.Sampler:
                if (entry.Handle != 0) context.Api.DestroySampler(context.Device, entry.Handle, null);
                break;
            case DeferredDestroyKind.GraphicsPipeline:
                if (entry.GraphicsPipeline != null) DestroyGraphicsPipelineResources(entry.GraphicsPipeline);
                break;
            case DeferredDestroyKind.ComputePipeline:
                if (entry.ComputePipeline != null) DestroyComputePipelineResources(entry.ComputePipeline);
                break;
            case DeferredDestroyKind.Framebuffer:
                if (entry.Handle != 0) context.Api.DestroyFramebuffer(context.Device, entry.Handle, null);
                break;
            case DeferredDestroyKind.DescriptorSet:
                context.FreeDescriptorSet(entry.DescriptorPool, entry.Handle);
                break;
        }
    }

    internal void DestroyGraphicsPipelineResources(VkGraphicsPipelineResource gp)
    {
        for (int i = 0; i < gp.PersistentBindlessSets.Length; i++)
        {
            var pbs = gp.PersistentBindlessSets[i];
            if (pbs != null)
            {
                gp.PersistentBindlessSets[i] = null;
                OnFreeBindlessSet?.Invoke(pbs);
                context.FreeDescriptorSet(pbs.Pool, pbs.Set);
            }
        }
        foreach (ulong pipe in gp.CompiledVariants.Values)
        {
            if (pipe != 0) context.Api.DestroyPipeline(context.Device, pipe, null);
        }
        gp.CompiledVariants.Clear();
        if (gp.PipelineLayout != 0)
        {
            context.Api.DestroyPipelineLayout(context.Device, gp.PipelineLayout, null);
            gp.PipelineLayout = 0;
        }
        for (int i = 0; i < gp.SetLayouts.Length; i++)
        {
            if (gp.SetLayouts[i] != 0)
            {
                context.Api.DestroyDescriptorSetLayout(context.Device, gp.SetLayouts[i], null);
                gp.SetLayouts[i] = 0;
            }
        }
        if (gp.Stages is CompiledSpirVStage[] stageArray)
        {
            for (int i = 0; i < stageArray.Length; i++)
            {
                if (stageArray[i].Module != 0)
                {
                    context.Api.DestroyShaderModule(context.Device, stageArray[i].Module, null);
                    stageArray[i] = stageArray[i] with { Module = 0 };
                }
            }
        }
        else if (gp.Stages is List<CompiledSpirVStage> stageList)
        {
            for (int i = 0; i < stageList.Count; i++)
            {
                if (stageList[i].Module != 0)
                {
                    context.Api.DestroyShaderModule(context.Device, stageList[i].Module, null);
                    stageList[i] = stageList[i] with { Module = 0 };
                }
            }
            stageList.Clear();
        }
        else
        {
            foreach (var st in gp.Stages)
            {
                if (st.Module != 0) context.Api.DestroyShaderModule(context.Device, st.Module, null);
            }
        }
    }

    internal void DestroyTextureResource(VkTextureResource tex)
    {
        if (tex.SingleMipViews != null)
        {
            foreach (ulong mipView in tex.SingleMipViews.Values)
            {
                if (mipView != 0)
                {
                    context.Api.DestroyImageView(context.Device, mipView, null);
                }
            }
            tex.SingleMipViews.Clear();
        }
        if (tex.SubresourceAttachmentViews != null)
        {
            foreach (ulong subView in tex.SubresourceAttachmentViews.Values)
            {
                if (subView != 0)
                {
                    context.Api.DestroyImageView(context.Device, subView, null);
                }
            }
            tex.SubresourceAttachmentViews.Clear();
        }
        if (tex.AttachmentView != 0 && tex.AttachmentView != tex.SampledView)
        {
            context.Api.DestroyImageView(context.Device, tex.AttachmentView, null);
        }
        tex.AttachmentView = 0;
        if (tex.SampledView != 0)
        {
            context.Api.DestroyImageView(context.Device, tex.SampledView, null);
            tex.SampledView = 0;
        }
        tex.ExportedImage?.DestroySyncObjects(context);
        if (tex.Image != 0)
        {
            context.Api.DestroyImage(context.Device, tex.Image, null);
            tex.Image = 0;
        }
        var allocation = tex.Allocation;
        tex.Allocation = default;
        if (tex.ExportedImage != null)
        {
            if (allocation.Memory != 0)
            {
                context.MemoryAllocator.UnregisterExternalAllocation(allocation.Memory);
                context.Api.FreeMemory(context.Device, allocation.Memory, null);
            }
        }
        else if (allocation.IsValid)
        {
            context.FreeSuballocation(allocation);
        }
    }

    internal void DestroyComputePipelineResources(VkComputePipelineResource cp)
    {
        for (int i = 0; i < cp.PersistentBindlessSets.Length; i++)
        {
            var pbs = cp.PersistentBindlessSets[i];
            if (pbs != null)
            {
                cp.PersistentBindlessSets[i] = null;
                OnFreeBindlessSet?.Invoke(pbs);
                context.FreeDescriptorSet(pbs.Pool, pbs.Set);
            }
        }
        if (cp.Pipeline != 0)
        {
            context.Api.DestroyPipeline(context.Device, cp.Pipeline, null);
            cp.Pipeline = 0;
        }
        if (cp.PipelineLayout != 0)
        {
            context.Api.DestroyPipelineLayout(context.Device, cp.PipelineLayout, null);
            cp.PipelineLayout = 0;
        }
        for (int i = 0; i < cp.SetLayouts.Length; i++)
        {
            if (cp.SetLayouts[i] != 0)
            {
                context.Api.DestroyDescriptorSetLayout(context.Device, cp.SetLayouts[i], null);
                cp.SetLayouts[i] = 0;
            }
        }
        if (cp.Stage.Module != 0)
        {
            context.Api.DestroyShaderModule(context.Device, cp.Stage.Module, null);
            cp.Stage = cp.Stage with { Module = 0 };
        }
    }

    internal void DestroyBuffer(ulong buffer, VulkanMemoryAllocation allocation)
    {
        if (buffer != 0) context.Api.DestroyBuffer(context.Device, buffer, null);
        if (allocation.IsValid) context.FreeSuballocation(allocation);
    }
}
