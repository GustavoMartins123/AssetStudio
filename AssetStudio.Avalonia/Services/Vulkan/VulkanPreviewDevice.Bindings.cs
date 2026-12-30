using System;
using System.Collections.Generic;
using System.Numerics;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private const byte UnpackedFallbackBuffer = 1;
    private const byte UnpackedFallbackTexture = 2;
    private const byte UnpackedFallbackSampler = 4;

    private readonly ulong[] _setGenerations = CreateInitialSetGenerations();
    private ulong _highSetGeneration = 1;
    private ulong _unpackedBufferGen = 1;
    private ulong _unpackedTextureGen = 1;
    private ulong _unpackedSamplerGen = 1;
    private ulong _setsWithBufferBindingsMask = 1UL;
    private bool _highSetsHaveBuffers;

    private static ulong[] CreateInitialSetGenerations()
    {
        var gens = new ulong[64];
        gens.AsSpan().Fill(1UL);
        return gens;
    }

    private ulong GetSetGeneration(int setIndex) =>
        (uint)setIndex < 64u ? _setGenerations[setIndex] : _highSetGeneration;

    private static int GetSlotSetIndex(int slot) => slot >= 65536 ? slot >> 16 : 0;

    private void BumpUnpackedGeneration(byte kind)
    {
        if ((kind & UnpackedFallbackBuffer) != 0) _unpackedBufferGen++;
        if ((kind & UnpackedFallbackTexture) != 0) _unpackedTextureGen++;
        if ((kind & UnpackedFallbackSampler) != 0) _unpackedSamplerGen++;
    }

    private void MarkSetDirty(int setIndex)
    {
        if ((uint)setIndex < 64u)
        {
            _setGenerations[setIndex]++;
        }
        else
        {
            _highSetGeneration++;
        }
    }

    private void MarkSlotSetDirty(int slot, byte unpackedKind)
    {
        if (slot >= 65536)
        {
            MarkSetDirty(slot >> 16);
        }
        else
        {
            MarkSetDirty(0);
            BumpUnpackedGeneration(unpackedKind);
        }
    }

    private void MarkBufferSetIndex(int setIndex)
    {
        if ((uint)setIndex < 64u)
        {
            _setsWithBufferBindingsMask |= 1UL << setIndex;
        }
        else
        {
            _highSetsHaveBuffers = true;
        }
    }

    private void MarkBufferSlotSetDirty(int slot)
    {
        MarkBufferSetIndex(GetSlotSetIndex(slot));
        MarkSlotSetDirty(slot, UnpackedFallbackBuffer);
    }

    private void MarkBufferSetsDirty()
    {
        ulong mask = _setsWithBufferBindingsMask | 1UL;
        while (mask != 0UL)
        {
            int bit = BitOperations.TrailingZeroCount(mask);
            _setGenerations[bit]++;
            mask &= mask - 1UL;
        }
        _unpackedBufferGen++;
        if (_highSetsHaveBuffers)
        {
            _highSetGeneration++;
        }
    }

    private void MarkAllSetsDirty()
    {
        for (int i = 0; i < _setGenerations.Length; i++)
        {
            _setGenerations[i]++;
        }
        _highSetGeneration++;
        _unpackedBufferGen++;
        _unpackedTextureGen++;
        _unpackedSamplerGen++;
    }

    private void DecrementComputeStorageBindCount(GpuTextureHandle handle)
    {
        if (handle.IsValid && _resources.Textures.TryGetValue(handle.Id, out var tex) && tex.ComputeStorageBindCount > 0)
        {
            tex.ComputeStorageBindCount--;
        }
    }

    private void IncrementComputeStorageBindCount(GpuTextureHandle handle)
    {
        if (handle.IsValid && _resources.Textures.TryGetValue(handle.Id, out var tex))
        {
            tex.ComputeStorageBindCount++;
        }
    }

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

    private readonly Dictionary<GpuBufferHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _bufferCbBindingKeys = new();
    private readonly Dictionary<GpuBufferHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _bufferSrvBindingKeys = new();
    private readonly Dictionary<GpuComputeBufferHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _computeSrvBindingKeys = new();
    private readonly Dictionary<GpuAppendBufferHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _appendSrvBindingKeys = new();
    private readonly Dictionary<GpuIndirectBufferHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _indirectSrvBindingKeys = new();
    private readonly Dictionary<GpuComputeBufferHandle, HashSet<int>> _computeOutputBufferSlots = new();
    private readonly Dictionary<GpuIndirectBufferHandle, HashSet<int>> _computeOutputIndirectSlots = new();
    private readonly Dictionary<GpuTextureHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _textureBindingKeys = new();
    private readonly Dictionary<GpuTextureHandle, HashSet<int>> _computeOutputTextureSlots = new();
    private readonly Dictionary<GpuSamplerHandle, HashSet<(ShaderPreviewProgramKind Stage, int Slot)>> _samplerBindingKeys = new();

    private static void TrackReverse<THandle, TKey>(
        Dictionary<THandle, HashSet<TKey>> index,
        THandle handle,
        TKey key) where THandle : notnull where TKey : notnull
    {
        if (!index.TryGetValue(handle, out var keys))
        {
            keys = new HashSet<TKey>();
            index[handle] = keys;
        }
        keys.Add(key);
    }

    private static void UntrackReverse<THandle, TKey>(
        Dictionary<THandle, HashSet<TKey>> index,
        THandle handle,
        TKey key) where THandle : notnull where TKey : notnull
    {
        if (!index.TryGetValue(handle, out var keys))
        {
            return;
        }
        keys.Remove(key);
        if (keys.Count == 0)
        {
            index.Remove(handle);
        }
    }

    private void TrackStructuredReverse(BoundStructuredSource src, (ShaderPreviewProgramKind Stage, int Slot) key)
    {
        if (src.Buffer.IsValid) TrackReverse(_bufferSrvBindingKeys, src.Buffer, key);
        else if (src.ComputeBuffer.IsValid) TrackReverse(_computeSrvBindingKeys, src.ComputeBuffer, key);
        else if (src.AppendBuffer.IsValid) TrackReverse(_appendSrvBindingKeys, src.AppendBuffer, key);
        else if (src.IndirectBuffer.IsValid) TrackReverse(_indirectSrvBindingKeys, src.IndirectBuffer, key);
    }

    private void UntrackStructuredReverse(BoundStructuredSource src, (ShaderPreviewProgramKind Stage, int Slot) key)
    {
        if (src.Buffer.IsValid) UntrackReverse(_bufferSrvBindingKeys, src.Buffer, key);
        else if (src.ComputeBuffer.IsValid) UntrackReverse(_computeSrvBindingKeys, src.ComputeBuffer, key);
        else if (src.AppendBuffer.IsValid) UntrackReverse(_appendSrvBindingKeys, src.AppendBuffer, key);
        else if (src.IndirectBuffer.IsValid) UntrackReverse(_indirectSrvBindingKeys, src.IndirectBuffer, key);
    }

    private void MarkSetsForBufferDirty(GpuBufferHandle handle)
    {
        if (!handle.IsValid)
        {
            return;
        }
        ulong dirtyMask = 0UL;
        bool dirtyHigh = false;
        bool dirtyUnpacked = false;
        if (_bufferCbBindingKeys.TryGetValue(handle, out var cbKeys))
        {
            foreach (var (_, slot) in cbKeys)
            {
                if (slot >= 65536)
                {
                    int setIdx = slot >> 16;
                    if ((uint)setIdx < 64u) dirtyMask |= 1UL << setIdx;
                    else dirtyHigh = true;
                }
                else
                {
                    dirtyMask |= 1UL;
                    dirtyUnpacked = true;
                }
            }
        }
        if (_bufferSrvBindingKeys.TryGetValue(handle, out var srvKeys))
        {
            foreach (var (_, slot) in srvKeys)
            {
                if (slot >= 65536)
                {
                    int setIdx = slot >> 16;
                    if ((uint)setIdx < 64u) dirtyMask |= 1UL << setIdx;
                    else dirtyHigh = true;
                }
                else
                {
                    dirtyMask |= 1UL;
                    dirtyUnpacked = true;
                }
            }
        }
        ApplyDirtySets(dirtyMask, dirtyHigh, dirtyUnpacked ? UnpackedFallbackBuffer : (byte)0);
    }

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
        _boundTextures.Clear();
        _boundTextureMips.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        if (_boundComputeOutputTextures.Count > 0)
        {
            foreach (var handle in _boundComputeOutputTextures.Values)
            {
                DecrementComputeStorageBindCount(handle);
            }
            _boundComputeOutputTextures.Clear();
        }
        _boundComputeOutputMips.Clear();
        _boundComputeOutputIndirects.Clear();
        _bufferCbBindingKeys.Clear();
        _bufferSrvBindingKeys.Clear();
        _computeSrvBindingKeys.Clear();
        _appendSrvBindingKeys.Clear();
        _indirectSrvBindingKeys.Clear();
        _computeOutputBufferSlots.Clear();
        _computeOutputIndirectSlots.Clear();
        _textureBindingKeys.Clear();
        _computeOutputTextureSlots.Clear();
        _samplerBindingKeys.Clear();
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _activeGraphicsPipeline = null;
        _activeComputePipeline = null;
        _activeRenderPass = default;
        _setsWithBufferBindingsMask = 1UL;
        _highSetsHaveBuffers = false;
        ResetPendingPushConstants();
        MarkAllSetsDirty();
    }

    // Render Pass, Geometry & Resource Binding

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        if (pass.AppendTarget != _activeRenderPass.AppendTarget)
        {
            MarkBufferSetsDirty();
        }
        _activeGraphicsPipeline = _resources.GetGraphicsPipeline(pass.Pipeline);
        _activeComputePipeline = null;
        _activeRenderPass = pass;

        if (pass.AppendTarget.IsValid)
        {
            var append = _resources.GetAppendBuffer(pass.AppendTarget);
            if (append.IsUsedByCompute(_compute.PendingBufferSequence))
            {
                WaitForCompute();
            }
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
        bool hadPrev = _boundConstantBuffers.TryGetValue(key, out var prev);
        if (!hadPrev || prev != val)
        {
            if (hadPrev && prev.Handle.IsValid && prev.Handle != buffer)
            {
                UntrackReverse(_bufferCbBindingKeys, prev.Handle, key);
            }
            if (buffer.IsValid)
            {
                TrackReverse(_bufferCbBindingKeys, buffer, key);
            }
            _boundConstantBuffers[key] = val;
            MarkBufferSlotSetDirty(slot);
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
        bool hadPrev = _boundConstantBuffers.TryGetValue(key, out var prev);
        if (!hadPrev || prev != val)
        {
            if (hadPrev && prev.Handle.IsValid && prev.Handle != buffer)
            {
                UntrackReverse(_bufferCbBindingKeys, prev.Handle, key);
            }
            if (buffer.IsValid)
            {
                TrackReverse(_bufferCbBindingKeys, buffer, key);
            }
            _boundConstantBuffers[key] = val;
            MarkBufferSlotSetDirty(slot);
        }
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        var key = (stage, slot);
        bool mipRemoved = _boundTextureMips.Remove(key);
        bool hadPrev = _boundTextures.TryGetValue(key, out var prev);
        if (mipRemoved || !hadPrev || prev != texture)
        {
            if (hadPrev && prev.IsValid && prev != texture)
            {
                UntrackReverse(_textureBindingKeys, prev, key);
            }
            if (texture.IsValid)
            {
                TrackReverse(_textureBindingKeys, texture, key);
            }
            _boundTextures[key] = texture;
            MarkSlotSetDirty(slot, UnpackedFallbackTexture);
        }
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        var key = (stage, slot);
        bool hadPrev = _boundTextures.TryGetValue(key, out var prev);
        bool texChanged = !hadPrev || prev != texture;
        bool mipChanged = !_boundTextureMips.TryGetValue(key, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            if (hadPrev && prev.IsValid && prev != texture)
            {
                UntrackReverse(_textureBindingKeys, prev, key);
            }
            if (texture.IsValid)
            {
                TrackReverse(_textureBindingKeys, texture, key);
            }
            _boundTextures[key] = texture;
            _boundTextureMips[key] = mipLevel;
            MarkSlotSetDirty(slot, UnpackedFallbackTexture);
        }
    }

    public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        ulong dirtyMask = 0UL;
        bool dirtyHigh = false;
        bool dirtyUnpacked = false;
        for (int i = 0; i < textures.Length; i++)
        {
            int slot = startSlot + i;
            var key = (stage, slot);
            var tex = textures[i];
            bool mipRemoved = _boundTextureMips.Remove(key);
            bool hadPrev = _boundTextures.TryGetValue(key, out var prev);
            if (mipRemoved || !hadPrev || prev != tex)
            {
                if (hadPrev && prev.IsValid && prev != tex)
                {
                    UntrackReverse(_textureBindingKeys, prev, key);
                }
                if (tex.IsValid)
                {
                    TrackReverse(_textureBindingKeys, tex, key);
                }
                _boundTextures[key] = tex;
                if (slot >= 65536)
                {
                    int setIdx = slot >> 16;
                    if ((uint)setIdx < 64u) dirtyMask |= 1UL << setIdx;
                    else dirtyHigh = true;
                }
                else
                {
                    dirtyMask |= 1UL;
                    dirtyUnpacked = true;
                }
            }
        }
        ApplyDirtySets(dirtyMask, dirtyHigh, dirtyUnpacked ? UnpackedFallbackTexture : (byte)0);
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        var key = (stage, slot);
        bool hadPrev = _boundSamplers.TryGetValue(key, out var prev);
        if (!hadPrev || prev != sampler)
        {
            if (hadPrev && prev.IsValid && prev != sampler)
            {
                UntrackReverse(_samplerBindingKeys, prev, key);
            }
            if (sampler.IsValid)
            {
                TrackReverse(_samplerBindingKeys, sampler, key);
            }
            _boundSamplers[key] = sampler;
            MarkSlotSetDirty(slot, UnpackedFallbackSampler);
        }
    }

    public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        ulong dirtyMask = 0UL;
        bool dirtyHigh = false;
        bool dirtyUnpacked = false;
        for (int i = 0; i < samplers.Length; i++)
        {
            int slot = startSlot + i;
            var key = (stage, slot);
            var samp = samplers[i];
            bool hadPrev = _boundSamplers.TryGetValue(key, out var prev);
            if (!hadPrev || prev != samp)
            {
                if (hadPrev && prev.IsValid && prev != samp)
                {
                    UntrackReverse(_samplerBindingKeys, prev, key);
                }
                if (samp.IsValid)
                {
                    TrackReverse(_samplerBindingKeys, samp, key);
                }
                _boundSamplers[key] = samp;
                if (slot >= 65536)
                {
                    int setIdx = slot >> 16;
                    if ((uint)setIdx < 64u) dirtyMask |= 1UL << setIdx;
                    else dirtyHigh = true;
                }
                else
                {
                    dirtyMask |= 1UL;
                    dirtyUnpacked = true;
                }
            }
        }
        ApplyDirtySets(dirtyMask, dirtyHigh, dirtyUnpacked ? UnpackedFallbackSampler : (byte)0);
    }

    private void ApplyDirtySets(ulong dirtyMask, bool dirtyHigh, byte dirtyUnpackedKind)
    {
        if (dirtyMask != 0UL)
        {
            ulong iter = dirtyMask;
            while (iter != 0UL)
            {
                int bit = BitOperations.TrailingZeroCount(iter);
                _setGenerations[bit]++;
                iter &= iter - 1UL;
            }
        }
        if (dirtyHigh)
        {
            _highSetGeneration++;
        }
        if (dirtyUnpackedKind != 0)
        {
            BumpUnpackedGeneration(dirtyUnpackedKind);
        }
    }

    private void SetStructuredBufferInternal(ShaderPreviewProgramKind stage, int slot, BoundStructuredSource val)
    {
        var key = (stage, slot);
        bool hadPrev = _boundStructuredBuffers.TryGetValue(key, out var prev);
        if (!hadPrev || prev != val)
        {
            if (hadPrev)
            {
                UntrackStructuredReverse(prev, key);
            }
            TrackStructuredReverse(val, key);
            _boundStructuredBuffers[key] = val;
            MarkBufferSlotSetDirty(slot);
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        SetStructuredBufferInternal(stage, slot, BoundStructuredSource.FromBuffer(buffer));

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        SetStructuredBufferInternal(stage, slot, BoundStructuredSource.FromComputeBuffer(buffer));

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
        SetStructuredBufferInternal(stage, slot, BoundStructuredSource.FromAppendBuffer(buffer));

    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) =>
        SetStructuredBufferInternal(stage, slot, BoundStructuredSource.FromIndirectBuffer(argsBuffer));

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        bool removed = false;
        if (_boundComputeOutputIndirects.Remove(slot, out var prevInd) && prevInd.IsValid)
        {
            UntrackReverse(_computeOutputIndirectSlots, prevInd, slot);
            removed = true;
        }
        bool hadPrev = _boundComputeOutputBuffers.TryGetValue(slot, out var prev);
        if (removed || !hadPrev || prev != buffer)
        {
            if (hadPrev && prev.IsValid && prev != buffer)
            {
                UntrackReverse(_computeOutputBufferSlots, prev, slot);
            }
            if (buffer.IsValid)
            {
                TrackReverse(_computeOutputBufferSlots, buffer, slot);
            }
            _boundComputeOutputBuffers[slot] = buffer;
            MarkBufferSlotSetDirty(slot);
        }
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        bool mipRemoved = _boundComputeOutputMips.Remove(slot);
        bool hadPrev = _boundComputeOutputTextures.TryGetValue(slot, out var prev);
        if (mipRemoved || !hadPrev || prev != texture)
        {
            if (hadPrev && prev != texture)
            {
                UntrackReverse(_computeOutputTextureSlots, prev, slot);
                DecrementComputeStorageBindCount(prev);
            }
            if (!hadPrev || prev != texture)
            {
                if (texture.IsValid)
                {
                    TrackReverse(_computeOutputTextureSlots, texture, slot);
                }
                IncrementComputeStorageBindCount(texture);
            }
            _boundComputeOutputTextures[slot] = texture;
            MarkSlotSetDirty(slot, UnpackedFallbackTexture);
        }
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        bool hadPrev = _boundComputeOutputTextures.TryGetValue(slot, out var prev);
        bool texChanged = !hadPrev || prev != texture;
        bool mipChanged = !_boundComputeOutputMips.TryGetValue(slot, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            if (hadPrev && texChanged)
            {
                UntrackReverse(_computeOutputTextureSlots, prev, slot);
                DecrementComputeStorageBindCount(prev);
            }
            if (texChanged)
            {
                if (texture.IsValid)
                {
                    TrackReverse(_computeOutputTextureSlots, texture, slot);
                }
                IncrementComputeStorageBindCount(texture);
            }
            _boundComputeOutputTextures[slot] = texture;
            _boundComputeOutputMips[slot] = mipLevel;
            MarkSlotSetDirty(slot, UnpackedFallbackTexture);
        }
    }

    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
    {
        bool removed = false;
        if (_boundComputeOutputBuffers.Remove(slot, out var prevBuf) && prevBuf.IsValid)
        {
            UntrackReverse(_computeOutputBufferSlots, prevBuf, slot);
            removed = true;
        }
        bool hadPrev = _boundComputeOutputIndirects.TryGetValue(slot, out var prev);
        if (removed || !hadPrev || prev != argsBuffer)
        {
            if (hadPrev && prev.IsValid && prev != argsBuffer)
            {
                UntrackReverse(_computeOutputIndirectSlots, prev, slot);
            }
            if (argsBuffer.IsValid)
            {
                TrackReverse(_computeOutputIndirectSlots, argsBuffer, slot);
            }
            _boundComputeOutputIndirects[slot] = argsBuffer;
            MarkBufferSlotSetDirty(slot);
        }
    }
}
