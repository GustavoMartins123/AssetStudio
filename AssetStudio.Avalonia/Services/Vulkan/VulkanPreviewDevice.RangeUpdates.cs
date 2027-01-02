using System;
using System.Buffers;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice : IPreviewBufferRangeWriter
{
    IPreviewBufferRangeWriter IShaderPreviewDevice.BufferRangeWriter => this;

    bool IPreviewBufferRangeWriter.CanRewindConstantBuffer(GpuBufferHandle buffer)
    {
        var resource = _resources.GetBuffer(buffer);
        // Do not poll or wait to recover space. A completed readback already retired its slot.
        return resource.Kind == PreviewBufferKind.Constant && resource.Mutable &&
            resource.MappedPtr != null && !resource.IsDeviceLocal && resource.RingActiveBuffer == 0 &&
            resource.PendingTransferValue == 0 && !IsBatchSequenceInUse(resource.LastUsedInBatchSeq) &&
            !resource.IsReadByCompute(resource.Buffer, _compute.PendingBufferSequence);
    }

    void IPreviewBufferRangeWriter.RecordMappedWrite(GpuBufferHandle buffer, int offset, int length) =>
        RecordMappedWrite(buffer, offset, length);

    public GpuBufferHandle CreateDeviceLocalStructuredBuffer(ReadOnlySpan<byte> initialData, int structureStride)
    {
        if (structureStride <= 0 || initialData.IsEmpty || initialData.Length % structureStride != 0)
            throw new ArgumentException("Expected complete structured buffer elements.", nameof(structureStride));
        return CreateBufferCore(initialData, PreviewBufferKind.StructuredShaderResource, mutable: true,
            structureStride, useDeviceLocal: true);
    }

    private VkBufferResource GetRangeUpdateTarget(GpuBufferHandle buffer)
    {
        var resource = _resources.GetBuffer(buffer);
        if (!resource.IsDeviceLocal || !resource.Mutable || resource.Kind != PreviewBufferKind.StructuredShaderResource ||
            resource.RingActiveBuffer != 0 || (resource.Usage & VK_BUFFER_USAGE_TRANSFER_DST_BIT) == 0)
            throw new InvalidOperationException("A range update requires a mutable device-local structured buffer.");
        return resource;
    }

    public void UpdateBufferRange(GpuBufferHandle buffer, int byteOffset, ReadOnlySpan<byte> data)
    {
        var resource = GetRangeUpdateTarget(buffer);
        if (byteOffset < 0 || byteOffset > resource.ByteSize - data.Length)
            throw new ArgumentOutOfRangeException(nameof(byteOffset));
        if (!data.IsEmpty) UploadStructuredRange(resource, byteOffset, data);
    }

    private void UploadStructuredRange(VkBufferResource resource, int byteOffset, ReadOnlySpan<byte> data)
    {
        var stage = _uploads.Allocate((ulong)data.Length, sizeof(uint), preferBarDynamic: false);
        data.CopyTo(new Span<byte>(stage.MappedPtr, data.Length));
        var copy = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = (ulong)byteOffset, Size = (ulong)data.Length };
        RecordStructuredCopies(resource, stage.Buffer, &copy, 1, data.Length);
    }

    // Consume the sorted, unique scene slots directly. A sparse animation update needs
    // one staging slice and one copy command, without transferring bytes in the gaps.
    public (int Bytes, int Ranges) UpdateStructuredElements(GpuBufferHandle buffer, ReadOnlySpan<byte> source,
        int stride, ReadOnlySpan<int> slots)
    {
        var resource = GetRangeUpdateTarget(buffer);
        if (stride != resource.StructureStride || stride <= 0)
            throw new ArgumentException("The source stride must match the structured buffer.", nameof(stride));
        if (slots.IsEmpty) return default;
        int rangeCount = 1;
        int first = slots[0], last = slots[^1];
        if (first < 0 || last >= Math.Min(resource.ByteSize, source.Length) / stride)
            throw new ArgumentOutOfRangeException(nameof(slots));
        for (int i = 1; i < slots.Length; i++)
        {
            if (slots[i] <= slots[i - 1]) throw new ArgumentException("Expected strictly increasing slots.", nameof(slots));
            if (slots[i] != slots[i - 1] + 1) rangeCount++;
        }
        int bytes = checked(slots.Length * stride);
        if (rangeCount == 1)
        {
            int offset = checked(first * stride);
            UploadStructuredRange(resource, offset, source.Slice(offset, bytes));
            return (bytes, 1);
        }

        var regions = ArrayPool<VkBufferCopy>.Shared.Rent(rangeCount);
        try
        {
            var stage = _uploads.Allocate((ulong)bytes, sizeof(uint), preferBarDynamic: false);
            var packed = new Span<byte>(stage.MappedPtr, bytes);
            int start = 0;
            for (int index = 0; index < rangeCount; index++)
            {
                int end = start + 1;
                while (end < slots.Length && slots[end] == slots[end - 1] + 1) end++;
                int dst = slots[start] * stride;
                int src = start * stride;
                int length = (end - start) * stride;
                source.Slice(dst, length).CopyTo(packed.Slice(src, length));
                regions[index] = new VkBufferCopy
                {
                    SrcOffset = stage.Offset + (ulong)src, DstOffset = (ulong)dst, Size = (ulong)length
                };
                start = end;
            }
            fixed (VkBufferCopy* copies = regions)
                RecordStructuredCopies(resource, stage.Buffer, copies, rangeCount, bytes);
            return (bytes, rangeCount);
        }
        finally
        {
            ArrayPool<VkBufferCopy>.Shared.Return(regions);
        }
    }

    private void RecordStructuredCopies(VkBufferResource resource, ulong staging, VkBufferCopy* copies, int count, int bytes)
    {
        if (IsBufferUsedByCompute(resource, _compute.PendingBufferSequence))
            SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COPY_BIT);
        if (resource.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForBuffer(resource);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();

        // All copies write disjoint intervals of the same read-only shader resource.
        // Synchronize their enclosing byte interval once, retaining the descriptor and its full range.
        const ulong shaders = VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;
        ulong first = copies[0].DstOffset;
        ulong size = copies[count - 1].DstOffset + copies[count - 1].Size - first;
        if (resource.LastUsedInBatchSeq == _batch.Sequence || _context.IsBatchSeqInFlight(resource.LastUsedInBatchSeq))
            _context.EmitBufferBarrier2(cmd, resource.Buffer, first, size,
                shaders | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
                VK_ACCESS_2_SHADER_READ_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT | VK_ACCESS_2_TRANSFER_READ_BIT,
                VK_PIPELINE_STAGE_2_COPY_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT);
        _dev.CmdCopyBuffer(cmd, staging, resource.Buffer, (uint)count, copies);
        resource.LastUsedInBatchSeq = _batch.Sequence;
        _context.EmitBufferBarrier2(cmd, resource.Buffer, first, size,
            VK_PIPELINE_STAGE_2_COPY_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT, shaders, VK_ACCESS_2_SHADER_READ_BIT);
        ActiveProfiler?.RecordUpload(bytes);
    }
}
