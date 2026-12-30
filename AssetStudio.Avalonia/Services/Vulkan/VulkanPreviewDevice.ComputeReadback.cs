using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice : IPreviewComputeReadback
{
    void IPreviewComputeReadback.ValidateComputeRange(uint groups, uint threads, int byteSize)
    {
        var limits = _limits;
        if (groups == 0 || threads == 0 || byteSize <= 0 || groups > limits.MaxComputeWorkGroupCount[0] ||
            threads > limits.MaxComputeWorkGroupSize[0] || threads > limits.MaxComputeWorkGroupInvocations ||
            byteSize > limits.MaxStorageBufferRange)
            throw new NotSupportedException($"Vulkan compute limits exceeded ({groups} × {threads}, {byteSize} bytes).");
    }

    byte[] IPreviewComputeReadback.ReadComputeBuffer(GpuComputeBufferHandle handle) => ReadComputeBuffer(handle);

    void IPreviewComputeReadback.WriteComputeBuffer(GpuComputeBufferHandle handle, ReadOnlySpan<byte> data)
    {
        var resource = _resources.GetComputeBuffer(handle);
        if (resource.ByteSize != data.Length)
            throw new ArgumentException("Compute upload size must match the complete buffer.", nameof(data));
        if (resource.IsUsedByCompute(_compute.PendingBufferSequence)) WaitForCompute();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT |
                VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT,
            DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = resource.Buffer,
            Size = (ulong)resource.ByteSize
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 1, &barrier, 0, null);
        resource.LastUsedInBatchSeq = _batch.Sequence;
        RecordBufferUploadWithZeroTail(cmd, resource.Buffer, barrier.Size, PreviewBufferKind.StructuredShaderResource, data);
        barrier.SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        barrier.DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT |
            VK_ACCESS_INDIRECT_COMMAND_READ_BIT;
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
            0, 0, null, 1, &barrier, 0, null);
    }
}
