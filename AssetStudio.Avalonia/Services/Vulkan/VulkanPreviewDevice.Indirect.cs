using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.SpirV;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly struct VulkanIndirectRecordingPlan
{
    private readonly int _commandsPerCall;
    private readonly int _remainder;
    private readonly int _workers;
    internal int NativeCalls { get; }
    internal int MultiDrawCalls => _commandsPerCall > 1 ? NativeCalls : _remainder;

    internal VulkanIndirectRecordingPlan(int commandCount, int workers, uint maxDrawIndirectCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandCount);
        if (workers < 1 || workers > commandCount) throw new ArgumentOutOfRangeException(nameof(workers));
        _workers = workers;
        // Zero is the device contract for disabled multiDrawIndirect. A single draw remains legal.
        int limit = (int)Math.Clamp(maxDrawIndirectCount, 1u, (uint)commandCount);
        NativeCalls = Math.Max(workers, 1 + (commandCount - 1) / limit);
        _commandsPerCall = commandCount / NativeCalls;
        _remainder = commandCount % NativeCalls;
    }

    internal int FirstCall(int worker) => (int)((long)NativeCalls * worker / _workers);
    internal int FirstCommand(int call) => call * _commandsPerCall + Math.Min(call, _remainder);
    internal int CommandCount(int call) => _commandsPerCall + (call < _remainder ? 1 : 0);

    internal static bool ReadsDrawIndex(IReadOnlyList<CompiledSpirVStage> stages)
    {
        // Explicit parallel draws previously had DrawIndex == 0. Grouping them would
        // change that shader input. Check interface block members as well as variables.
        for (int i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.SelectedInterface is { } selected)
            {
                foreach (var input in selected.Inputs)
                    if (input.BuiltIn == SpirVBuiltIn.DrawIndex) return true;
            }
            var inputs = stage.Reflection.StageInputs;
            for (int j = 0; j < inputs.Count; j++)
                if (inputs[j].BuiltIn == SpirVBuiltIn.DrawIndex) return true;
        }
        return false;
    }
}

internal sealed unsafe partial class VulkanPreviewDevice
{
    private const int IndirectStride = 5 * sizeof(uint);
    internal long NativeIndexedIndirectCalls { get; private set; }
    internal long SecondaryCommandBuffersRecorded { get; private set; }
    internal long IndirectArgumentUploadBytes { get; private set; }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        ulong byteSize = checked((ulong)drawCount * IndirectStride);
        _context.CreateBufferSuballocated(byteSize,
            VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out ulong buffer, out var alloc);

        ulong lastUse = 0;
        try
        {
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            lastUse = _batch.Sequence;
            _dev.CmdFillBuffer(cmd, buffer, 0, byteSize, 0u);
            var barrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = buffer,
                Offset = 0,
                Size = byteSize
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                0, 0, null, 1, &barrier, 0, null);
            _directBufferBarriers += 1;
            _directBarrierGroups++;

            int id = _resources.NextHandleId++;
            var res = new IndirectBuffer(buffer, alloc, drawCount)
            {
                LastUsedInBatchSeq = lastUse
            };
            _resources.IndirectBuffers.Add(id, res);
            return new GpuIndirectBufferHandle(id);
        }
        catch
        {
            _retirement.RetireBuffer(buffer, alloc, lastUse);
            throw;
        }
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data)
    {
        var args = _resources.IndirectBuffers[argsBuffer.Id];
        if (data.IsEmpty || data.Length % 5 != 0 || data.Length / 5 > args.Capacity)
            throw new ArgumentException("Expected complete VkDrawIndexedIndirectCommand records within buffer capacity.", nameof(data));
        if (!_caps.DrawIndirectFirstInstance)
            for (int i = 4; i < data.Length; i += 5)
                if (data[i] != 0) throw new NotSupportedException("drawIndirectFirstInstance is unavailable.");
        args.Written = 0;
        RecordIndirectBufferCopyUpload(args, 0UL, MemoryMarshal.AsBytes(data), noOverwrite: false);
        args.Written = data.Length / 5;
    }

    public void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data, bool noOverwrite)
    {
        var args = _resources.IndirectBuffers[argsBuffer.Id];
        if (commandOffset < 0 || data.IsEmpty || data.Length % 5 != 0)
            throw new ArgumentException("Expected complete VkDrawIndexedIndirectCommand records.", nameof(data));
        int count = data.Length / 5;
        if (commandOffset > args.Capacity - count)
            throw new ArgumentOutOfRangeException(nameof(commandOffset), "Indirect command range exceeds buffer capacity.");
        if (!_caps.DrawIndirectFirstInstance)
            for (int i = 4; i < data.Length; i += 5)
                if (data[i] != 0) throw new NotSupportedException("drawIndirectFirstInstance is unavailable.");
        RecordIndirectBufferCopyUpload(args, checked((ulong)commandOffset * IndirectStride), MemoryMarshal.AsBytes(data), noOverwrite);
        args.Written = Math.Max(args.Written, commandOffset + count);
    }

    private void RecordIndirectBufferCopyUpload(IndirectBuffer args, ulong dstOffset, ReadOnlySpan<byte> bytes, bool noOverwrite)
    {
        if (args.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        var stage = _uploads.Allocate((ulong)bytes.Length, 16UL);
        bytes.CopyTo(new Span<byte>(stage.MappedPtr, bytes.Length));

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (!noOverwrite && (args.LastUsedInBatchSeq == _batch.Sequence || _context.IsBatchSeqInFlight(args.LastUsedInBatchSeq)))
        {
            var preBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = args.Buffer,
                Offset = dstOffset,
                Size = (ulong)bytes.Length
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &preBarrier, 0, null);
            _directBufferBarriers += 1;
            _directBarrierGroups++;
        }
        var region = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = dstOffset, Size = (ulong)bytes.Length };
        _dev.CmdCopyBuffer(cmd, stage.Buffer, args.Buffer, 1, &region);
        var postBarrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = args.Buffer,
            Offset = dstOffset,
            Size = (ulong)bytes.Length
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, null, 1, &postBarrier, 0, null);
        _directBufferBarriers += 1;
        _directBarrierGroups++;
        args.LastUsedInBatchSeq = _batch.Sequence;
        IndirectArgumentUploadBytes += bytes.Length;
        ActiveProfiler?.RecordUpload(bytes.Length);
    }

    public void MarkIndirectArgumentsWritten(GpuIndirectBufferHandle argsBuffer, int commandCount)
    {
        var args = _resources.IndirectBuffers[argsBuffer.Id];
        args.Written = Math.Clamp(commandCount, 0, args.Capacity);
    }

    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.IndirectBuffers.TryGetValue(handle.Id, out var args)) return;
        if (args.IsUsedByCompute(_compute.PendingBufferSequence)) WaitForCompute();
        _compute.ForgetPendingAcquires(args);
        _resources.IndirectBuffers.Remove(handle.Id);
        if (_computeOutputIndirectSlots.Remove(handle, out var outSlots))
        {
            foreach (int slot in outSlots)
            {
                _boundComputeOutputIndirects.Remove(slot);
                MarkBufferSlotSetDirty(slot);
            }
        }
        if (_indirectSrvBindingKeys.Remove(handle, out var srvKeys))
        {
            foreach (var key in srvKeys)
            {
                _boundStructuredBuffers.Remove(key);
                MarkBufferSlotSetDirty(key.Slot);
            }
        }
        InvalidatePersistentBindlessBuffer(args.Buffer, args.LastUsedInBatchSeq);
        _persistentDescriptors.InvalidateBuffer(args.Buffer, args.LastUsedInBatchSeq);
        _texelBufferViews.InvalidateBuffer(args.Buffer, args.LastUsedInBatchSeq);
        _globalBindlessHeap?.ReleaseStorageBuffer(args.Buffer, args.LastUsedInBatchSeq);
        _retirement.RetireBuffer(args.Buffer, args.Allocation, args.LastUsedInBatchSeq);
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        MultiDrawIndexedIndirect(argsBuffer, byteOffset, 1);

    public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        DrawIndirectRange(argsBuffer, byteOffset, drawCount);

    public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount)
    {
        if (!Capabilities.SupportsIndirectCount)
            throw new NotSupportedException("Vulkan drawIndirectCount capability is unavailable on this device.");
        var counts = _resources.GetComputeBuffer(counter);
        if (counterOffset < 0 || (counterOffset & 3) != 0 || counterOffset > counts.ByteSize - sizeof(uint))
            throw new ArgumentOutOfRangeException(nameof(counterOffset));
        DrawIndirectRange(argsBuffer, byteOffset, maxDrawCount, counts, (ulong)counterOffset);
    }

    public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers)
    {
        if (workers < 2 || workers > drawCount) throw new ArgumentOutOfRangeException(nameof(workers));
        DrawIndirectRange(argsBuffer, byteOffset, drawCount, workers: workers);
    }

    private void DrawIndirectRange(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount,
        VkComputeBufferResource? counterResource = null, ulong counterOffset = 0, int workers = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        if (workers == 0 && drawCount > 1)
        {
            if (!Capabilities.SupportsMultiDrawIndirect)
                throw new NotSupportedException("Vulkan multiDrawIndirect capability is unavailable on this device.");
            if ((uint)drawCount > Capabilities.MaxMultiDrawIndirectCount)
                throw new NotSupportedException($"Requested {drawCount} draws exceed the enabled multiDrawIndirect limit ({Capabilities.MaxMultiDrawIndirectCount}).");
        }
        if (!_resources.IndirectBuffers.TryGetValue(argsBuffer.Id, out var args))
            throw new InvalidOperationException($"Invalid Vulkan indirect buffer handle {argsBuffer.Id}.");
        if (byteOffset < 0 || byteOffset % IndirectStride != 0 || byteOffset / IndirectStride > args.Written - drawCount)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Draw range must cover initialized, complete indirect commands.");
        if (_activeGraphicsPipeline is null || _boundVertexStreamCount == 0 || _boundIndexBuffer is null)
            throw new InvalidOperationException("Indexed indirect drawing requires a pipeline, vertex and index buffers.");
        ExecuteGraphicsDraw(_activeGraphicsPipeline, true, drawCount, 0, true, null,
            indirectArgs: args, indirectOffset: (ulong)byteOffset, counterResource: counterResource, counterOffset: counterOffset, workers: workers);
        if (workers == 0)
        {
            NativeIndexedIndirectCalls++;
            if (drawCount > 1 || counterResource != null) _multiDrawIndirectCalls++;
        }
        _indirectDrawsSubmitted += drawCount;
    }
}
