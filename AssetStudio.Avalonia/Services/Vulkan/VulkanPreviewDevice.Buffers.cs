using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineState;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly ulong _uboOffsetAlignment;

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        if (initialData.Length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        uint usage = MapBufferUsage(kind);
        ulong allocSize = (ulong)initialData.Length;
        bool useDeviceLocal = !mutable && kind != PreviewBufferKind.Constant;

        if (useDeviceLocal)
        {
            _context.CreateBufferSuballocated(
                allocSize,
                usage | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
                out ulong devBuffer,
                out var devAlloc);
            ulong devLastUse = 0;
            try
            {
                var stage = _uploads.Allocate(allocSize, 16UL);
                initialData.CopyTo(new Span<byte>(stage.MappedPtr, initialData.Length));
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                devLastUse = _batch.Sequence;
                var region = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = 0, Size = allocSize };
                _dev.CmdCopyBuffer(cmd, stage.Buffer, devBuffer, 1, &region);
                EmitBufferUploadPostBarrier(cmd, devBuffer, 0, allocSize, kind);

                int devId = _resources.NextHandleId++;
                var devRes = new VkBufferResource(devBuffer, devAlloc, kind, initialData.Length, allocSize, structureStride, mutable, usage | VK_BUFFER_USAGE_TRANSFER_DST_BIT)
                {
                    LastUsedInBatchSeq = devLastUse
                };
                _resources.Buffers.Add(devId, devRes);
                return new GpuBufferHandle(devId);
            }
            catch
            {
                _retirement.RetireBuffer(devBuffer, devAlloc, devLastUse);
                throw;
            }
        }

        _context.CreateBufferSuballocated(
            allocSize,
            usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buffer,
            out var alloc);
        try
        {
            initialData.CopyTo(new Span<byte>(alloc.MappedPtr, initialData.Length));
            int id = _resources.NextHandleId++;
            _resources.Buffers.Add(id, new VkBufferResource(buffer, alloc, kind, initialData.Length, allocSize, structureStride, mutable, usage));
            return new GpuBufferHandle(id);
        }
        catch
        {
            _retirement.DestroyBuffer(buffer, alloc);
            throw;
        }
    }

    private void EmitBufferUploadPostBarrier(nint cmd, ulong buffer, ulong offset, ulong size, PreviewBufferKind kind)
    {
        uint dstStage = kind switch
        {
            PreviewBufferKind.Vertex => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT,
            PreviewBufferKind.Constant => VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            PreviewBufferKind.StructuredShaderResource => VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            _ => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT
        };
        uint dstAccess = kind switch
        {
            PreviewBufferKind.Vertex => VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_ACCESS_INDEX_READ_BIT,
            PreviewBufferKind.Constant => VK_ACCESS_UNIFORM_READ_BIT,
            PreviewBufferKind.StructuredShaderResource => VK_ACCESS_SHADER_READ_BIT,
            _ => VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_SHADER_READ_BIT
        };
        var postBarrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = dstAccess,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = buffer,
            Offset = offset,
            Size = size
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, dstStage,
            0, 0, null, 1, &postBarrier, 0, null);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        ActiveProfiler?.RecordUpload(data.Length);
        WaitForCompute();
        var res = _resources.GetBuffer(buffer);
        if (data.Length <= 0)
        {
            return;
        }

        if ((ulong)data.Length <= res.AllocatedSize)
        {
            bool usedInOpenBatch = _batch.IsOpen && res.LastUsedInBatchSeq == _batch.Sequence;
            bool usedInInFlightBatch = _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq);

            // Fast zero-stall path for host-visible buffers currently referenced by the open or an in-flight batch:
            // allocate an aligned slice from the current command slot's persistently-mapped upload ring and redirect
            // the active (VkBuffer, offset) binding — ZERO FlushPendingCommands, ZERO EndActiveRenderPass, ZERO barrier!
            if (res.MappedPtr != null && (usedInOpenBatch || usedInInFlightBatch))
            {
                ulong sliceBytes = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? res.AllocatedSize
                    : (ulong)data.Length;
                ulong align = res.Kind == PreviewBufferKind.Constant ? _uboOffsetAlignment : 16UL;
                var ringSlice = _uploads.Allocate(sliceBytes, align);
                data.CopyTo(new Span<byte>(ringSlice.MappedPtr, data.Length));
                if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
                {
                    int tailLen = checked((int)res.AllocatedSize - data.Length);
                    new Span<byte>((byte*)ringSlice.MappedPtr + data.Length, tailLen).Clear();
                }

                res.RingActiveSlot = ringSlice.Slot;
                res.RingActiveBuffer = ringSlice.Buffer;
                res.RingActiveOffset = ringSlice.Offset;
                res.RingMappedPtr = ringSlice.MappedPtr;
                res.RingDataBytes = checked((int)sliceBytes);
                int nextByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? checked((int)res.AllocatedSize)
                    : data.Length;
                res.ByteSize = nextByteSize;
                _bindingGeneration++;
                return;
            }

            if (res.MappedPtr == null)
            {
                // DEVICE_LOCAL buffer updated from CPU: copy via staging ring on the active command buffer.
                var stage = _uploads.Allocate((ulong)data.Length, 16UL);
                data.CopyTo(new Span<byte>(stage.MappedPtr, data.Length));
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                if (usedInOpenBatch || usedInInFlightBatch)
                {
                    var preBarrier = new VkBufferMemoryBarrier
                    {
                        SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                        SrcAccessMask = VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                        DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                        SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                        Buffer = res.Buffer,
                        Offset = 0,
                        Size = VK_WHOLE_SIZE
                    };
                    _dev.CmdPipelineBarrier(cmd,
                        VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                        VK_PIPELINE_STAGE_TRANSFER_BIT,
                        0, 0, null, 1, &preBarrier, 0, null);
                }
                var copyRegion = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = 0, Size = (ulong)data.Length };
                _dev.CmdCopyBuffer(cmd, stage.Buffer, res.Buffer, 1, &copyRegion);
                if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
                {
                    _dev.CmdFillBuffer(cmd, res.Buffer, (ulong)data.Length, res.AllocatedSize - (ulong)data.Length, 0u);
                }
                EmitBufferUploadPostBarrier(cmd, res.Buffer, 0, VK_WHOLE_SIZE, res.Kind);
                res.LastUsedInBatchSeq = _batch.Sequence;
                int devNextByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? checked((int)res.AllocatedSize)
                    : data.Length;
                if (res.ByteSize != devNextByteSize)
                {
                    res.ByteSize = devNextByteSize;
                    _bindingGeneration++;
                }
                return;
            }

            // Base buffer is idle on GPU: clear any stale ring redirection and write directly to base mapped pointer.
            bool hadRing = res.RingActiveBuffer != 0;
            res.RingActiveSlot = -1;
            res.RingActiveBuffer = 0;
            res.RingActiveOffset = 0;
            res.RingMappedPtr = null;
            res.RingDataBytes = 0;

            data.CopyTo(new Span<byte>(res.MappedPtr, data.Length));
            if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
            {
                int tailLen = checked((int)res.AllocatedSize - data.Length);
                new Span<byte>((byte*)res.MappedPtr + data.Length, tailLen).Clear();
            }
            int updatedByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                ? checked((int)res.AllocatedSize)
                : data.Length;
            if (hadRing || res.ByteSize != updatedByteSize)
            {
                res.ByteSize = updatedByteSize;
                _bindingGeneration++;
            }
            return;
        }

        // Grow path: allocate fresh backing buffer from slab and retire old buffer(s) via deferred deletion queue (zero vkDeviceWaitIdle).
        ulong newAllocSize = (ulong)data.Length;
        _context.CreateBufferSuballocated(
            newAllocSize,
            res.Usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong newBuf,
            out var newAlloc);
        data.CopyTo(new Span<byte>(newAlloc.MappedPtr, data.Length));
        RetireBufferBackings(res);
        res.Buffer = newBuf;
        res.Allocation = newAlloc;
        res.MappedPtr = newAlloc.MappedPtr;
        res.AllocatedSize = newAllocSize;
        res.ByteSize = data.Length;
        res.LastUsedInBatchSeq = 0;
        res.RingActiveSlot = -1;
        res.RingActiveBuffer = 0;
        res.RingActiveOffset = 0;
        res.RingMappedPtr = null;
        res.RingDataBytes = 0;
        _bindingGeneration++;
    }

    private void RetireBufferBackings(VkBufferResource res)
    {
        if (res.BackingRing != null)
        {
            for (int i = 0; i < res.BackingRing.Count; i++)
            {
                var slice = res.BackingRing[i];
                InvalidatePersistentBindlessBuffer(slice.Buffer);
                ulong lastUse = i == res.ActiveBackingIndex ? res.LastUsedInBatchSeq : slice.LastUsedInBatchSeq;
                _retirement.RetireBuffer(slice.Buffer, slice.Allocation, lastUse);
            }
            // A replacement starts as one owned buffer. Its first discard will seed a new ring.
            res.BackingRing = null;
            res.ActiveBackingIndex = 0;
        }
        else if (res.Buffer != 0)
        {
            InvalidatePersistentBindlessBuffer(res.Buffer);
            _retirement.RetireBuffer(res.Buffer, res.Allocation, res.LastUsedInBatchSeq);
        }
        res.Buffer = 0;
        res.Allocation = default;
        res.MappedPtr = null;
        res.AllocatedSize = 0;
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var res = _resources.GetBuffer(buffer);
        if (!noOverwrite)
        {
            ulong pendingCompute = _compute.PendingBufferSequence;
            bool inUse = (_batch.IsOpen && res.LastUsedInBatchSeq == _batch.Sequence)
                || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq)
                || res.IsReadByCompute(res.Buffer, pendingCompute);
            if (inUse)
            {
                // Zero-stall buffer orphaning: rotate to an idle backing buffer from the per-resource ring,
                // growing dynamically from the slab suballocator if all existing backings are still in flight.
                if (res.BackingRing == null)
                {
                    res.BackingRing = new List<BufferBackingSlice>(VulkanContext.CommandRingSlots)
                    {
                        new BufferBackingSlice(res.Buffer, res.Allocation, res.AllocatedSize)
                        {
                            LastUsedInBatchSeq = res.LastUsedInBatchSeq
                        }
                    };
                    res.ActiveBackingIndex = 0;
                }
                else
                {
                    res.BackingRing[res.ActiveBackingIndex].LastUsedInBatchSeq = res.LastUsedInBatchSeq;
                }

                _context.PollCompletedSlots();
                int chosenIndex = -1;
                for (int i = 0; i < res.BackingRing.Count; i++)
                {
                    if (i == res.ActiveBackingIndex) continue;
                    var slice = res.BackingRing[i];
                    ulong seq = slice.LastUsedInBatchSeq;
                    bool sliceBusy = (_batch.IsOpen && seq == _batch.Sequence) || _context.IsBatchSeqInFlight(seq)
                        || res.IsReadByCompute(slice.Buffer, pendingCompute);
                    if (!sliceBusy)
                    {
                        chosenIndex = i;
                        break;
                    }
                }

                if (chosenIndex < 0)
                {
                    _context.CreateBufferSuballocated(
                        res.AllocatedSize,
                        res.Usage,
                        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                        out ulong orphanBuf,
                        out var orphanAlloc);
                    res.BackingRing.Add(new BufferBackingSlice(orphanBuf, orphanAlloc, res.AllocatedSize));
                    chosenIndex = res.BackingRing.Count - 1;
                }

                var chosen = res.BackingRing[chosenIndex];
                res.ActiveBackingIndex = chosenIndex;
                res.Buffer = chosen.Buffer;
                res.Allocation = chosen.Allocation;
                res.MappedPtr = chosen.MappedPtr;
                res.LastUsedInBatchSeq = chosen.LastUsedInBatchSeq;
            }
            if (inUse || res.RingActiveBuffer != 0)
            {
                // A discard writes the base allocation even when compute was reading an upload slice.
                res.RingActiveSlot = -1;
                res.RingActiveBuffer = 0;
                res.RingActiveOffset = 0;
                res.RingMappedPtr = null;
                res.RingDataBytes = 0;
                _bindingGeneration++;
            }
        }
        return (nint)res.MappedPtr;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        _ = _resources.GetBuffer(buffer);
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize)
    {
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Constant buffer byte size must be positive.");
        }
        int alignedSize = (byteSize + 255) & ~255;
        uint usage = VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        _context.CreateBufferSuballocated((ulong)alignedSize, usage, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out ulong buffer, out var alloc);
        try
        {
            int id = _resources.NextHandleId++;
            _resources.Buffers.Add(id, new VkBufferResource(buffer, alloc, PreviewBufferKind.Constant, alignedSize, (ulong)alignedSize, 0, false, usage));
            return new GpuBufferHandle(id);
        }
        catch
        {
            _retirement.DestroyBuffer(buffer, alloc);
            throw;
        }
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        if (elementCount <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Compute buffer count and stride must be positive.");
        }

        int byteSize = checked(elementCount * elementStride);
        _context.CreateBufferSuballocated(
            (ulong)byteSize,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
            out ulong buffer,
            out var alloc);

        ulong lastUse = 0;
        try
        {
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            lastUse = _batch.Sequence;
            _dev.CmdFillBuffer(cmd, buffer, 0, (ulong)byteSize, 0u);
            var barrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = buffer,
                Offset = 0,
                Size = (ulong)byteSize
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &barrier, 0, null);

            int id = _resources.NextHandleId++;
            var res = new VkComputeBufferResource(buffer, alloc, elementCount, elementStride, byteSize)
            {
                LastUsedInBatchSeq = lastUse
            };
            _resources.ComputeBuffers.Add(id, res);
            return new GpuComputeBufferHandle(id);
        }
        catch
        {
            _retirement.RetireBuffer(buffer, alloc, lastUse);
            throw;
        }
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.ComputeBuffers.TryGetValue(handle.Id, out var res))
        {
            return;
        }
        if (res.IsUsedByCompute(_compute.PendingBufferSequence)) WaitForCompute();
        _resources.ComputeBuffers.Remove(handle.Id);
        foreach (var (slot, value) in _boundComputeOutputBuffers)
            if (value == handle) _boundComputeOutputBuffers.Remove(slot);
        foreach (var (key, value) in _boundStructuredBuffers)
            if (value.ComputeBuffer == handle) _boundStructuredBuffers.Remove(key);
        InvalidatePersistentBindlessBuffer(res.Buffer);
        _retirement.RetireBuffer(res.Buffer, res.Allocation, res.LastUsedInBatchSeq);
        _bindingGeneration++;
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        if (!Capabilities.SupportsAppendBuffer)
        {
            throw new NotSupportedException("This Vulkan device does not support fragment shader storage buffers/atomics.");
        }
        if (capacity <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Append buffer capacity and stride must be positive.");
        }

        int dataBytes = checked(capacity * elementStride);
        _context.CreateBufferSuballocated(
            (ulong)dataBytes,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
            out ulong dataBuffer,
            out var dataAlloc);

        ulong counterBuffer = 0;
        VulkanMemoryAllocation counterAlloc = default;
        nint cmd;
        int id = _resources.NextHandleId++;
        try
        {
            _context.CreateBufferSuballocated(
                sizeof(uint),
                VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
                out counterBuffer,
                out counterAlloc);

            cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            _resources.AppendBuffers.Add(id, new VkAppendBufferResource(
                dataBuffer, dataAlloc, counterBuffer, counterAlloc, capacity, elementStride)
            {
                LastUsedInBatchSeq = _batch.Sequence
            });
        }
        catch
        {
            _retirement.DestroyBuffer(counterBuffer, counterAlloc);
            _retirement.DestroyBuffer(dataBuffer, dataAlloc);
            throw;
        }

        _dev.CmdFillBuffer(cmd, dataBuffer, 0, (ulong)dataBytes, 0u);
        _dev.CmdFillBuffer(cmd, counterBuffer, 0, sizeof(uint), 0u);
        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[2];
        barriers[0] = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = dataBuffer,
            Offset = 0,
            Size = (ulong)dataBytes
        };
        barriers[1] = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = counterBuffer,
            Offset = 0,
            Size = sizeof(uint)
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 2, barriers, 0, null);

        return new GpuAppendBufferHandle(id);
    }

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.AppendBuffers.TryGetValue(handle.Id, out var append)) return;
        if (append.IsUsedByCompute(_compute.PendingBufferSequence)) WaitForCompute();
        _resources.AppendBuffers.Remove(handle.Id);

        if (_activeRenderPass.AppendTarget == handle)
        {
            EndActiveRenderPass();
            _activeRenderPass = _activeRenderPass with { AppendTarget = default };
        }
        // Dictionary.Remove preserves active enumerators on the supported .NET runtime.
        foreach (var (key, binding) in _boundStructuredBuffers)
            if (binding.AppendBuffer == handle) _boundStructuredBuffers.Remove(key);

        InvalidatePersistentBindlessBuffer(append.CounterBuffer);
        InvalidatePersistentBindlessBuffer(append.DataBuffer);
        _bindingGeneration++;
        _bindlessBindingGeneration++;

        // The counter and data store are recorded and consumed as a pair. Both belong
        // to the same fence, including the initial vkCmdFillBuffer before the first draw.
        _retirement.RetireBuffer(append.CounterBuffer, append.CounterAllocation, append.LastUsedInBatchSeq);
        _retirement.RetireBuffer(append.DataBuffer, append.DataAllocation, append.LastUsedInBatchSeq);
    }

    internal byte[] ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        WaitForCompute();
        var res = _resources.GetComputeBuffer(handle);
        if (res.MappedPtr != null)
        {
            FlushPendingCommands();
            _context.WaitAllInFlightSubmits();
            var direct = new byte[res.ByteSize];
            new ReadOnlySpan<byte>(res.MappedPtr, res.ByteSize).CopyTo(direct);
            return direct;
        }

        _context.CreateBufferSuballocated(
            (ulong)res.ByteSize,
            VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong stageBuf,
            out var stageAlloc,
            preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
        bool completed = false;
        ulong stageLastUse = 0;
        try
        {
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            stageLastUse = _batch.Sequence;
            var pre = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = res.Buffer,
                Offset = 0,
                Size = (ulong)res.ByteSize
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &pre, 0, null);
            var copy = new VkBufferCopy { SrcOffset = 0, DstOffset = 0, Size = (ulong)res.ByteSize };
            _dev.CmdCopyBuffer(cmd, res.Buffer, stageBuf, 1, &copy);
            var post = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_HOST_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = stageBuf,
                Offset = 0,
                Size = (ulong)res.ByteSize
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
                0, 0, null, 1, &post, 0, null);
            FlushPendingCommands();
            completed = true;
            var bytes = new byte[res.ByteSize];
            new ReadOnlySpan<byte>(stageAlloc.MappedPtr, res.ByteSize).CopyTo(bytes);
            return bytes;
        }
        finally
        {
            if (completed)
            {
                _retirement.DestroyBuffer(stageBuf, stageAlloc);
            }
            else
            {
                _retirement.RetireBuffer(stageBuf, stageAlloc, stageLastUse);
            }
        }
    }

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_resources.Buffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        for (int i = 0; i < _boundVertexStreamCount; i++)
        {
            if (ReferenceEquals(_boundVertexStreams[i].Buffer, resource))
            {
                _boundVertexStreams[i] = default;
            }
        }
        if (ReferenceEquals(_boundIndexBuffer, resource))
        {
            _boundIndexBuffer = null;
            _boundIndexByteOffset = 0;
        }
        foreach (var (key, value) in _boundConstantBuffers)
        {
            if (value.Handle == handle) _boundConstantBuffers.Remove(key);
        }
        foreach (var (key, value) in _boundStructuredBuffers)
        {
            if (value.Buffer == handle) _boundStructuredBuffers.Remove(key);
        }

        RetireBufferBackings(resource);
        _bindingGeneration++;
    }
}
