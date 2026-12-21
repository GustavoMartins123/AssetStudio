using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanDeviceStats(
    long Submissions,
    long GpuWaits,
    long DrawCalls,
    long MultiDrawIndirectCalls,
    long IndirectDrawsSubmitted,
    long ComputeDispatches,
    long RenderPassesBegun,
    long PipelinesCreatedDuringDraw,
    long DescriptorSetsAllocated,
    long DescriptorSetsReused,
    long BindlessDescriptorUpdates,
    long FramebuffersCreated,
    long ShaderTranslations,
    long ShaderTranslationCacheHits,
    long NativeSpirVModulesLoaded);

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long buffers = _resources.DummyBuffer == 0 ? 0 : DummyBufferBytes;
        long mapped = 0;
        foreach (var buffer in _resources.Buffers.Values)
        {
            long bytes = checked((long)buffer.AllocatedSize);
            buffers += bytes;
            if (buffer.MappedPtr != null) mapped += bytes;
            if (buffer.BackingRing != null)
            {
                for (int i = 0; i < buffer.BackingRing.Count; i++)
                {
                    var slice = buffer.BackingRing[i];
                    if (slice.Buffer != buffer.Buffer)
                    {
                        buffers += checked((long)slice.AllocatedSize);
                        if (slice.MappedPtr != null) mapped += checked((long)slice.AllocatedSize);
                    }
                }
            }
        }
        foreach (var buffer in _resources.ComputeBuffers.Values)
        {
            buffers += buffer.ByteSize;
            if (buffer.MappedPtr != null) mapped += buffer.ByteSize;
        }
        foreach (var buffer in _resources.IndirectBuffers.Values)
        {
            long bytes = (long)buffer.Capacity * IndirectStride;
            buffers += bytes;
            if (buffer.MappedPtr != null) mapped += bytes;
        }
        foreach (var buffer in _resources.AppendBuffers.Values)
            buffers += (long)buffer.Capacity * buffer.ElementStride + sizeof(uint);

        long textures = _resources.DummyStorageTexture == null ? 0 : TextureBytes(_resources.DummyStorageTexture);
        foreach (var texture in _resources.DummyTextures.Values) textures += TextureBytes(texture);
        foreach (var texture in _resources.Textures.Values) textures += TextureBytes(texture);
        foreach (var texture in _deferredDestroyTextures) textures += TextureBytes(texture);
        long staging = _readback.Capacity;
        foreach (var slot in _asyncReadbacks)
        {
            staging += slot.Staging.Capacity;
            if (slot.TemporaryTextures != null)
                foreach (var texture in slot.TemporaryTextures) textures += TextureBytes(texture);
        }
        return new(buffers, textures, staging, mapped + staging, 0);

        static long TextureBytes(VkTextureResource texture)
        {
            var desc = texture.Desc with { IncludeStencil = false };
            if (texture.Format.UploadTransform != CpuUploadTransform.None)
                desc = desc with { Format = PreviewTextureFormat.Rgba8Unorm };
            if (texture.Format.VkFormat == VK_FORMAT_D32_SFLOAT_S8_UINT)
                desc = desc with { Format = PreviewTextureFormat.Depth32Float, IncludeStencil = true };
            return PreviewMemoryMetrics.EstimateTextureBytes(desc);
        }
    }

    // Performance & verification telemetry
    private long _drawCalls;
    private long _multiDrawIndirectCalls;
    private long _indirectDrawsSubmitted;
    private long _computeDispatches;
    private long _renderPassesBegun;

    private long _descriptorSetsAllocated;
    private long _descriptorSetsReused;
    private long _bindlessDescriptorUpdates;

    internal VulkanDeviceStats Stats => new(
        Submissions: _context.SubmissionCount,
        GpuWaits: _context.GpuWaitCount,
        DrawCalls: _drawCalls,
        MultiDrawIndirectCalls: _multiDrawIndirectCalls,
        IndirectDrawsSubmitted: _indirectDrawsSubmitted,
        ComputeDispatches: _computeDispatches,
        RenderPassesBegun: _renderPassesBegun,
        PipelinesCreatedDuringDraw: _pipelines.PipelinesCreatedDuringDraw,
        DescriptorSetsAllocated: _descriptorSetsAllocated,
        DescriptorSetsReused: _descriptorSetsReused,
        BindlessDescriptorUpdates: _bindlessDescriptorUpdates,
        FramebuffersCreated: _targets.FramebuffersCreated,
        ShaderTranslations: _translator.TranslationCount,
        ShaderTranslationCacheHits: _translator.CacheHitCount,
        NativeSpirVModulesLoaded: _translator.NativeSpirVCount);

    internal void ResetStats()
    {
        _context.ResetCounters();
        _translator.ResetCounters();
        _drawCalls = 0;
        _multiDrawIndirectCalls = 0;
        _indirectDrawsSubmitted = 0;
        _computeDispatches = 0;
        _renderPassesBegun = 0;
        _pipelines.PipelinesCreatedDuringDraw = 0;
        _descriptorSetsAllocated = 0;
        _descriptorSetsReused = 0;
        _bindlessDescriptorUpdates = 0;
        _targets.FramebuffersCreated = 0;
    }

    internal int DeferredDestroyPendingCount => _retirement.Pending;
    internal int DeferredDestroyEnqueuedCount => _retirement.Enqueued;
    internal int DeferredDestroyReclaimedCount => _retirement.Reclaimed;
    internal long CoalescedBarrierCalls => _barriers.Calls;
    internal VulkanMemoryAllocator MemoryAllocator => _context.MemoryAllocator;
    internal bool TrySavePipelineCache(string? pathOverride = null) => _context.TrySavePipelineCache(pathOverride);
    internal bool TrySavePipelineCacheIfDirty(string? pathOverride = null) => _context.TrySavePipelineCacheIfDirty(pathOverride);
    internal bool IsPipelineCacheDirty => _context.IsPipelineCacheDirty;
}
