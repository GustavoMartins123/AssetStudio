using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private ulong _bindingGeneration = 1;
    private ulong _bindlessBindingGeneration = 1;

    // Active pass & binding state
    private PreviewRenderPassDesc _activeRenderPass;
    private VkGraphicsPipelineResource? _activeGraphicsPipeline;
    private VkComputePipelineResource? _activeComputePipeline;
    private readonly BoundVertexStream[] _boundVertexStreams = new BoundVertexStream[8];
    private int _boundVertexStreamCount;
    private VkBufferResource? _boundIndexBuffer;
    private int _boundIndexByteOffset;
    private PreviewPrimitiveTopology _activeTopology = PreviewPrimitiveTopology.TriangleList;

    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundConstantBuffer> _boundConstantBuffers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuTextureHandle> _boundTextures = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), int> _boundTextureMips = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuSamplerHandle> _boundSamplers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundStructuredSource> _boundStructuredBuffers = new();
    private readonly Dictionary<int, GpuComputeBufferHandle> _boundComputeOutputBuffers = new();
    private readonly Dictionary<int, GpuTextureHandle> _boundComputeOutputTextures = new();
    private readonly Dictionary<int, int> _boundComputeOutputMips = new();
    private readonly Dictionary<int, GpuIndirectBufferHandle> _boundComputeOutputIndirects = new();

    private readonly record struct BoundStructuredSource(
        GpuBufferHandle Buffer,
        GpuComputeBufferHandle ComputeBuffer,
        GpuAppendBufferHandle AppendBuffer,
        GpuIndirectBufferHandle IndirectBuffer = default)
    {
        internal static BoundStructuredSource FromBuffer(GpuBufferHandle handle) => new(handle, default, default);
        internal static BoundStructuredSource FromComputeBuffer(GpuComputeBufferHandle handle) => new(default, handle, default);
        internal static BoundStructuredSource FromAppendBuffer(GpuAppendBufferHandle handle) => new(default, default, handle);
        internal static BoundStructuredSource FromIndirectBuffer(GpuIndirectBufferHandle handle) => new(default, default, default, handle);
    }

    private readonly record struct BoundVertexStream(VkBufferResource? Buffer, int Stride, int Offset);
    private readonly record struct BoundConstantBuffer(GpuBufferHandle Handle, int ByteOffset, int ByteSize);

    public void ClearBindings()
    {
        _boundConstantBuffers.Clear();
        bool anyBindlessRemoved = false;
        if (_boundTextures.Count > 0)
        {
            foreach (var key in _boundTextures.Keys)
            {
                if (key.Slot >= 65536)
                {
                    anyBindlessRemoved = true;
                    break;
                }
            }
            _boundTextures.Clear();
        }
        _boundTextureMips.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        _boundComputeOutputTextures.Clear();
        _boundComputeOutputMips.Clear();
        _boundComputeOutputIndirects.Clear();
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _activeGraphicsPipeline = null;
        _activeComputePipeline = null;
        _activeRenderPass = default;
        _bindingGeneration++;
        if (anyBindlessRemoved)
        {
            _bindlessBindingGeneration++;
        }
    }

    // -------------------------------------------------------------------------
    // Render Pass, Geometry & Resource Binding
    // -------------------------------------------------------------------------

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        if (pass.AppendTarget != _activeRenderPass.AppendTarget)
        {
            _bindingGeneration++;
        }
        _activeGraphicsPipeline = _resources.GetGraphicsPipeline(pass.Pipeline);
        _activeComputePipeline = null;
        _activeRenderPass = pass;

        if (pass.AppendTarget.IsValid)
        {
            var append = _resources.GetAppendBuffer(pass.AppendTarget);
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            if (append.LastUsedInBatchSeq == _batch.Sequence || _context.IsBatchSeqInFlight(append.LastUsedInBatchSeq))
            {
                var preBarrier = new VkBufferMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                    DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                    SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                    Buffer = append.CounterBuffer,
                    Offset = 0,
                    Size = sizeof(uint)
                };
                _dev.CmdPipelineBarrier(cmd,
                    VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                    VK_PIPELINE_STAGE_TRANSFER_BIT,
                    0, 0, null, 1, &preBarrier, 0, null);
            }
            _dev.CmdFillBuffer(cmd, append.CounterBuffer, 0, sizeof(uint), 0u);
            var barrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = append.CounterBuffer,
                Offset = 0,
                Size = sizeof(uint)
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &barrier, 0, null);
            append.LastUsedInBatchSeq = _batch.Sequence;
        }
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (vertexBuffer.IsValid)
        {
            _boundVertexStreams[0] = new BoundVertexStream(_resources.GetBuffer(vertexBuffer), vertexStride, 0);
            _boundVertexStreamCount = 1;
        }
        else
        {
            Array.Clear(_boundVertexStreams);
            _boundVertexStreamCount = 0;
        }
        _boundIndexBuffer = indexBuffer.IsValid ? _resources.GetBuffer(indexBuffer) : null;
        _boundIndexByteOffset = indexBuffer.IsValid ? indexByteOffset : 0;
        _activeTopology = topology;
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (streams.Length > _boundVertexStreams.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"Vulkan preview supports at most {_boundVertexStreams.Length} simultaneous vertex streams.");
        }
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            _boundVertexStreams[i] = new BoundVertexStream(s.Buffer.IsValid ? _resources.GetBuffer(s.Buffer) : null, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            _boundIndexBuffer = _resources.GetBuffer(indexBuffer);
            _boundIndexByteOffset = indexByteOffset;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = _resources.GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = new BoundConstantBuffer(buffer, 0, 0);
        if (!_boundConstantBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundConstantBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        var key = (stage, slot);
        var val = new BoundConstantBuffer(buffer, byteOffset, byteSize);
        if (!_boundConstantBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundConstantBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        var key = (stage, slot);
        bool mipRemoved = _boundTextureMips.Remove(key);
        if (mipRemoved || !_boundTextures.TryGetValue(key, out var prev) || prev != texture)
        {
            _boundTextures[key] = texture;
            _bindingGeneration++;
            if (slot >= 65536) _bindlessBindingGeneration++;
        }
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        var key = (stage, slot);
        bool texChanged = !_boundTextures.TryGetValue(key, out var prev) || prev != texture;
        bool mipChanged = !_boundTextureMips.TryGetValue(key, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundTextures[key] = texture;
            _boundTextureMips[key] = mipLevel;
            _bindingGeneration++;
            if (slot >= 65536) _bindlessBindingGeneration++;
        }
    }

    public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        bool changed = false;
        bool bindlessChanged = false;
        for (int i = 0; i < textures.Length; i++)
        {
            int slot = startSlot + i;
            var key = (stage, slot);
            var tex = textures[i];
            bool mipRemoved = _boundTextureMips.Remove(key);
            if (mipRemoved || !_boundTextures.TryGetValue(key, out var prev) || prev != tex)
            {
                _boundTextures[key] = tex;
                changed = true;
                if (slot >= 65536) bindlessChanged = true;
            }
        }
        if (changed) _bindingGeneration++;
        if (bindlessChanged) _bindlessBindingGeneration++;
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        var key = (stage, slot);
        if (!_boundSamplers.TryGetValue(key, out var prev) || prev != sampler)
        {
            _boundSamplers[key] = sampler;
            _bindingGeneration++;
        }
    }

    public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        bool changed = false;
        for (int i = 0; i < samplers.Length; i++)
        {
            var key = (stage, startSlot + i);
            var samp = samplers[i];
            if (!_boundSamplers.TryGetValue(key, out var prev) || prev != samp)
            {
                _boundSamplers[key] = samp;
                changed = true;
            }
        }
        if (changed) _bindingGeneration++;
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromComputeBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromAppendBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromIndirectBuffer(argsBuffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        bool removed = _boundComputeOutputIndirects.Remove(slot);
        if (removed || !_boundComputeOutputBuffers.TryGetValue(slot, out var prev) || prev != buffer)
        {
            _boundComputeOutputBuffers[slot] = buffer;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        bool mipRemoved = _boundComputeOutputMips.Remove(slot);
        if (mipRemoved || !_boundComputeOutputTextures.TryGetValue(slot, out var prev) || prev != texture)
        {
            _boundComputeOutputTextures[slot] = texture;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        bool texChanged = !_boundComputeOutputTextures.TryGetValue(slot, out var prev) || prev != texture;
        bool mipChanged = !_boundComputeOutputMips.TryGetValue(slot, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundComputeOutputTextures[slot] = texture;
            _boundComputeOutputMips[slot] = mipLevel;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
    {
        bool removed = _boundComputeOutputBuffers.Remove(slot);
        if (removed || !_boundComputeOutputIndirects.TryGetValue(slot, out var prev) || prev != argsBuffer)
        {
            _boundComputeOutputIndirects[slot] = argsBuffer;
            _bindingGeneration++;
        }
    }
}
