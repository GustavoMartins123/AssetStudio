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
        const ulong consumerStages =
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
            VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT |
            VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
        _context.EmitBufferBarrier2(
            cmd,
            resource.Buffer,
            0UL,
            (ulong)resource.ByteSize,
            consumerStages,
            VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                VK_ACCESS_2_TRANSFER_WRITE_BIT | VK_ACCESS_2_TRANSFER_READ_BIT | VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT,
            VK_PIPELINE_STAGE_2_COPY_BIT,
            VK_ACCESS_2_TRANSFER_WRITE_BIT);
        resource.LastUsedInBatchSeq = _batch.Sequence;
        RecordBufferUploadWithZeroTail(cmd, resource.Buffer, (ulong)resource.ByteSize, PreviewBufferKind.StructuredShaderResource, data);
        _context.EmitBufferBarrier2(
            cmd,
            resource.Buffer,
            0UL,
            (ulong)resource.ByteSize,
            VK_PIPELINE_STAGE_2_COPY_BIT,
            VK_ACCESS_2_TRANSFER_WRITE_BIT,
            consumerStages,
            VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                VK_ACCESS_2_TRANSFER_READ_BIT | VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT);
    }
}
