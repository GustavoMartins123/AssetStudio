using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal interface IVulkanGraphicsBuffer
{
    ulong LastUsedInBatchSeq { get; set; }
}

internal sealed unsafe class IndirectBuffer(ulong buffer, VulkanMemoryAllocation allocation, int capacity) : IVulkanGraphicsBuffer
{
    public ulong Buffer { get; } = buffer;
    public VulkanMemoryAllocation Allocation { get; } = allocation;
    public void* MappedPtr { get; set; } = allocation.MappedPtr;
    public int Capacity { get; } = capacity;
    public int Written { get; set; }
    public ulong LastUsedInBatchSeq { get; set; }
    private ulong _computeUseSequence;

    internal void RecordDescriptorUse(ulong graphicsSequence, ulong computeSequence)
    {
        if (computeSequence == 0)
        {
            LastUsedInBatchSeq = graphicsSequence;
            return;
        }
        _computeUseSequence = computeSequence;
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;
}

internal sealed unsafe class BufferBackingSlice(ulong buffer, VulkanMemoryAllocation allocation, ulong allocatedSize)
{
    public ulong Buffer { get; } = buffer;
    public VulkanMemoryAllocation Allocation { get; } = allocation;
    public ulong AllocatedSize { get; } = allocatedSize;
    public void* MappedPtr => Allocation.MappedPtr;
    public ulong LastUsedInBatchSeq { get; set; }
}

internal sealed unsafe class VkBufferResource(ulong buffer, VulkanMemoryAllocation allocation, PreviewBufferKind kind, long byteSize, ulong allocatedSize, int structureStride, bool mutable, uint usage, bool isDeviceLocal = false) : IVulkanGraphicsBuffer
{
    internal ulong LastTransferWriteSequence;
    public ulong Buffer { get; set; } = buffer;
    public VulkanMemoryAllocation Allocation { get; set; } = allocation;
    public void* MappedPtr { get; set; } = allocation.MappedPtr;
    public PreviewBufferKind Kind { get; } = kind;
    public long ByteSize { get; set; } = byteSize;
    public ulong AllocatedSize { get; set; } = allocatedSize;
    public int StructureStride { get; } = structureStride;
    public bool Mutable { get; } = mutable;
    public bool IsDeviceLocal { get; } = isDeviceLocal;
    public uint Usage { get; } = usage;
    public GpuMemoryCategory? CategoryOverride { get; set; }
    public GpuMemoryCategory Category => CategoryOverride ?? InferCategory(Kind);
    public long PeakRecentUsedBytes { get; set; } = byteSize;
    public int ConsecutiveUndersizedUpdates { get; set; }
    public bool WasMappedDirectly { get; set; }
    public ulong LastUsedInBatchSeq { get; set; }
    public List<BufferBackingSlice>? BackingRing { get; set; }
    public int ActiveBackingIndex { get; set; }
    private ulong _computeReadSequence;
    private ulong _computeReadBuffer;

    internal static GpuMemoryCategory InferCategory(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => GpuMemoryCategory.VertexBuffers,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GpuMemoryCategory.IndexBuffers,
        PreviewBufferKind.Constant => GpuMemoryCategory.ConstantBuffers,
        PreviewBufferKind.StructuredShaderResource => GpuMemoryCategory.StorageBuffers,
        _ => GpuMemoryCategory.StorageBuffers
    };

    internal void RecordDescriptorUse(ulong backing, ulong graphicsSequence, ulong computeSequence)
    {
        if (computeSequence == 0)
        {
            LastUsedInBatchSeq = graphicsSequence;
            return;
        }
        // Only one async submission can be pending. Keep the graphics fence of this slice intact.
        _computeReadSequence = computeSequence;
        _computeReadBuffer = backing;
    }

    internal bool IsReadByCompute(ulong backing, ulong pendingSequence) =>
        pendingSequence != 0 && _computeReadSequence == pendingSequence && _computeReadBuffer == backing;

    public int RingActiveSlot { get; set; } = -1;
    public ulong RingActiveBuffer { get; set; }
    public ulong RingActiveOffset { get; set; }
    public void* RingMappedPtr { get; set; }
    public long RingDataBytes { get; set; }
    public byte[]? RingCpuShadow { get; set; }
    public int RingCpuShadowLength { get; set; }
    public GpuBufferHandle Handle { get; set; }
    public ulong PendingTransferValue { get; set; }
    public bool PendingTransferQueueAcquire => PendingTransferValue != 0;
    public uint PendingTransferQueueFamily { get; set; }
}

internal sealed unsafe class VkComputeBufferResource(ulong buffer, VulkanMemoryAllocation allocation, int elementCount, int elementStride, int byteSize) : IVulkanGraphicsBuffer
{
    public ulong Buffer { get; } = buffer;
    public VulkanMemoryAllocation Allocation { get; } = allocation;
    public void* MappedPtr { get; set; } = allocation.MappedPtr;
    public int ElementCount { get; } = elementCount;
    public int ElementStride { get; } = elementStride;
    public int ByteSize { get; } = byteSize;
    public ulong LastUsedInBatchSeq { get; set; }
    private ulong _computeUseSequence;

    internal void RecordDescriptorUse(ulong graphicsSequence, ulong computeSequence)
    {
        if (computeSequence == 0)
        {
            LastUsedInBatchSeq = graphicsSequence;
            return;
        }
        _computeUseSequence = computeSequence;
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;
}

internal sealed unsafe class VkAppendBufferResource(ulong dataBuffer, VulkanMemoryAllocation dataAllocation, ulong counterBuffer, VulkanMemoryAllocation counterAllocation, int capacity, int elementStride) : IVulkanGraphicsBuffer
{
    public ulong DataBuffer { get; } = dataBuffer;
    public VulkanMemoryAllocation DataAllocation { get; } = dataAllocation;
    public ulong CounterBuffer { get; } = counterBuffer;
    public VulkanMemoryAllocation CounterAllocation { get; } = counterAllocation;
    public int Capacity { get; } = capacity;
    public int ElementStride { get; } = elementStride;
    public ulong LastUsedInBatchSeq { get; set; }
    private ulong _computeUseSequence;

    internal void RecordDescriptorUse(ulong graphicsSequence, ulong computeSequence)
    {
        if (computeSequence == 0)
        {
            LastUsedInBatchSeq = graphicsSequence;
            return;
        }
        _computeUseSequence = computeSequence;
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;
}
