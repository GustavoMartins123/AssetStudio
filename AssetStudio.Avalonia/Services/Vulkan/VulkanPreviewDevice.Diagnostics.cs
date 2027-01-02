using System;
using System.Threading;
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
    long NativeSpirVModulesLoaded,
    long AllocatedDeviceBytes = 0,
    int SlabCount = 0,
    double FragmentationRatio = 0.0,
    long BudgetBytes = 0,
    long BudgetUsageBytes = 0,
    long UploadRingBytes = 0,
    int UploadRingChunkCount = 0,
    long PipelineCacheBytes = 0,
    long DeferredRetirementBytes = 0,
    int DeferredRetirementCount = 0,
    long PooledTempTextureBytes = 0,
    int PooledTempTextureCount = 0,
    int DescriptorPoolCount = 0,
    int QueryPoolCount = 0,
    long ShaderModulesCreated = 0,
    long ShaderModuleCacheHits = 0,
    long DescriptorSetLayoutsCreated = 0,
    long PipelineLayoutsCreated = 0,
    long TotalGraphicsPipelinesCreated = 0,
    long TotalComputePipelinesCreated = 0,
    long GraphicsPipelineCacheHits = 0,
    long ShaderTranslationDiskHits = 0,
    long ShaderTranslationInFlightCoalesced = 0,
    int DescriptorFallbackCount = 0,
    long DescriptorFallbackHitCount = 0,
    bool GlobalBindlessHeapActive = false,
    int GlobalBindlessTextureSlotsUsed = 0,
    int GlobalBindlessSamplerSlotsUsed = 0,
    int GlobalBindlessStorageBufferSlotsUsed = 0,
    bool PushConstantsSupported = false,
    bool PushDescriptorsSupported = false,
    VulkanHeapBudgetSnapshot[]? MemoryHeapBudgets = null,
    long PeakRetirementBytes = 0,
    int PeakRetirementCount = 0,
    double OldestRetirementMilliseconds = 0,
    ulong OldestRetirementSequence = 0);

internal sealed unsafe partial class VulkanPreviewDevice
{
    public GpuMemoryBudgetInfo QueryMemoryBudget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _context.QueryMemoryBudget();
    }

    public GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _context.MemoryAllocator.QueryFragmentationMetrics();
    }

    public void RegisterOomEvictionCallback(Func<long, long>? callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _context.MemoryAllocator.RegisterOomEvictionCallback(callback);
    }

    public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category)
    {
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        if (_disposed || !buffer.IsValid)
        {
            return;
        }
        if (_resources.Buffers.TryGetValue(buffer.Id, out var res))
        {
            res.CategoryOverride = category;
        }
    }

    public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category)
    {
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        if (_disposed || !texture.IsValid)
        {
            return;
        }
        if (_resources.Textures.TryGetValue(texture.Id, out var res))
        {
            res.CategoryOverride = category;
        }
    }

    public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var breakdown = default(GpuMemoryCategoryBreakdown);
        long mapped = 0L;
        long computeTextureBytes = 0L;

        if (_resources.DummyBuffer != 0)
        {
            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ConstantBuffers, DummyBufferBytes);
        }

        foreach (var buffer in _resources.Buffers.Values)
        {
            long bytes = checked((long)buffer.AllocatedSize);
            var category = buffer.Category;
            breakdown = breakdown.WithCategoryDelta(category, bytes);
            if (buffer.MappedPtr != null) mapped += bytes;
            if (buffer.BackingRing != null)
            {
                for (int i = 0; i < buffer.BackingRing.Count; i++)
                {
                    var slice = buffer.BackingRing[i];
                    if (slice.Buffer != buffer.Buffer)
                    {
                        long sliceBytes = checked((long)slice.AllocatedSize);
                        breakdown = breakdown.WithCategoryDelta(category, sliceBytes);
                        if (slice.MappedPtr != null) mapped += sliceBytes;
                    }
                }
            }
        }

        foreach (var buffer in _resources.ComputeBuffers.Values)
        {
            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ComputeResources, buffer.ByteSize);
            if (buffer.MappedPtr != null) mapped += buffer.ByteSize;
        }

        foreach (var buffer in _resources.IndirectBuffers.Values)
        {
            long bytes = (long)buffer.Capacity * IndirectStride;
            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.StorageBuffers, bytes);
            if (buffer.MappedPtr != null) mapped += bytes;
        }

        foreach (var buffer in _resources.AppendBuffers.Values)
        {
            long bytes = (long)buffer.Capacity * buffer.ElementStride + sizeof(uint);
            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ComputeResources, bytes);
        }

        void AccumulateTexture(VkTextureResource texture)
        {
            long bytes = TextureBytes(texture);
            var category = texture.Category;
            breakdown = breakdown.WithCategoryDelta(category, bytes);
            if (category == GpuMemoryCategory.ComputeResources)
            {
                computeTextureBytes += bytes;
            }
        }

        if (_resources.DummyStorageTexture != null) AccumulateTexture(_resources.DummyStorageTexture);
        foreach (var texture in _resources.DummyTextures.Values) AccumulateTexture(texture);
        foreach (var texture in _resources.Textures.Values) AccumulateTexture(texture);
        foreach (var entry in _deferredDestroyTextures) AccumulateTexture(entry.Texture);

        long staging = _readback.Capacity;
        long readbackSlack = Math.Max(0L, _readback.BackingCapacity - _readback.Capacity);
        foreach (var slot in _asyncReadbacks)
        {
            staging += slot.Staging.Capacity;
            readbackSlack += Math.Max(0L, slot.Staging.BackingCapacity - slot.Staging.Capacity);
        }

        long pipelineCacheBytes = _context.QueryPipelineCacheSizeBytes();
        long pooledIdleBytes = _uploads.TotalAllocatedBytes
            + _targets.TempPoolBytes
            + _computeReadback.BackingCapacity
            + _appendCounterReadback.BackingCapacity
            + readbackSlack;
        long managedBytes = Math.Max(0L, Volatile.Read(ref _managedFallbackBufferBytes));

        breakdown = breakdown
            .WithCategoryDelta(GpuMemoryCategory.StagingBuffers, Math.Max(0L, staging))
            .WithCategoryDelta(GpuMemoryCategory.PipelineCaches, Math.Max(0L, pipelineCacheBytes));

        return breakdown with
        {
            PersistentlyMappedBytes = Math.Max(0L, mapped + staging),
            ManagedBufferBytes = managedBytes,
            DeferredRetirementBytes = _retirement.PendingBytes,
            PooledIdleBytes = Math.Max(0L, pooledIdleBytes),
            ComputeTextureBytes = Math.Max(0L, computeTextureBytes)
        };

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

    public PreviewMemoryMetrics CaptureMemoryMetrics() =>
        CaptureDetailedMemoryMetrics().ToPreviewMemoryMetrics();

    // Performance & verification telemetry
    private long _drawCalls;
    private long _multiDrawIndirectCalls;
    private long _indirectDrawsSubmitted;
    private long _computeDispatches;
    private long _renderPassesBegun;

    private long _descriptorSetsAllocated;
    private long _descriptorSetsReused;
    private long _bindlessDescriptorUpdates;

    internal VulkanHeapBudgetSnapshot[] QueryPerHeapBudgets()
    {
        if (_disposed)
        {
            return [];
        }
        uint heapCount = Math.Min(_context.MemoryProperties.MemoryHeapCount, 16u);
        if (heapCount == 0u)
        {
            return [];
        }
        var result = new VulkanHeapBudgetSnapshot[heapCount];
        for (uint i = 0; i < heapCount; i++)
        {
            result[i] = _context.GetHeapBudget(i);
        }
        return result;
    }

    internal VulkanDeviceStats Stats
    {
        get
        {
            var frag = _disposed ? default : _context.MemoryAllocator.QueryFragmentationMetrics();
            var budget = _disposed ? default : _context.QueryMemoryBudget();
            int fallbackCount;
            long fallbackHits = 0L;
            lock (_descriptorFallbackDiagnosticsLock)
            {
                fallbackCount = _descriptorFallbackDiagnostics.Count;
                for (int i = 0; i < fallbackCount; i++)
                {
                    fallbackHits += _descriptorFallbackDiagnostics[i].HitCount;
                }
            }
            var globalHeap = _globalBindlessHeap;
            return new VulkanDeviceStats(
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
                NativeSpirVModulesLoaded: _translator.NativeSpirVCount,
                AllocatedDeviceBytes: frag.AllocatedDeviceBytes,
                SlabCount: frag.SlabCount,
                FragmentationRatio: frag.FragmentationRatio,
                BudgetBytes: budget.EffectiveBudgetBytes,
                BudgetUsageBytes: budget.EffectiveUsageBytes,
                UploadRingBytes: _uploads.TotalAllocatedBytes,
                UploadRingChunkCount: _uploads.ChunkCount,
                PipelineCacheBytes: _disposed ? 0L : _context.QueryPipelineCacheSizeBytes(),
                DeferredRetirementBytes: _retirement.PendingBytes,
                DeferredRetirementCount: _retirement.Pending,
                PooledTempTextureBytes: _targets.TempPoolBytes,
                PooledTempTextureCount: _targets.TempPoolCount,
                DescriptorPoolCount: _disposed ? 0 : _context.DescriptorPoolCount,
                QueryPoolCount: ActiveProfiler is VulkanFrameProfiler vkProfiler ? vkProfiler.PoolCount : 0,
                ShaderModulesCreated: _pipelines.ShaderModulesCreated,
                ShaderModuleCacheHits: _pipelines.ShaderModuleCacheHits,
                DescriptorSetLayoutsCreated: _layouts.DescriptorSetLayoutsCreated,
                PipelineLayoutsCreated: _layouts.PipelineLayoutsCreated,
                TotalGraphicsPipelinesCreated: _pipelines.TotalGraphicsPipelinesCreated,
                TotalComputePipelinesCreated: _pipelines.TotalComputePipelinesCreated,
                GraphicsPipelineCacheHits: _pipelines.GraphicsPipelineCacheHits,
                ShaderTranslationDiskHits: _translator.DiskHitCount,
                ShaderTranslationInFlightCoalesced: _translator.InFlightCoalescedCount,
                DescriptorFallbackCount: fallbackCount,
                DescriptorFallbackHitCount: fallbackHits,
                GlobalBindlessHeapActive: globalHeap != null,
                GlobalBindlessTextureSlotsUsed: globalHeap?.ActiveTextureCount ?? 0,
                GlobalBindlessSamplerSlotsUsed: globalHeap?.ActiveSamplerCount ?? 0,
                GlobalBindlessStorageBufferSlotsUsed: globalHeap?.ActiveStorageBufferCount ?? 0,
                PushConstantsSupported: Capabilities.SupportsPushConstants,
                PushDescriptorsSupported: _caps.SupportsPushDescriptor && _dev.CmdPushDescriptorSet != null,
                MemoryHeapBudgets: QueryPerHeapBudgets(),
                PeakRetirementBytes: _retirement.PeakBytes,
                PeakRetirementCount: _retirement.PeakCount,
                OldestRetirementMilliseconds: _retirement.OldestMilliseconds,
                OldestRetirementSequence: _retirement.OldestSequence);
        }
    }

    internal void ResetStats()
    {
        _counterEpoch++;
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
        DescriptorShadowHits = 0;
        DynamicOffsetReuses = 0;
        _directOffsetDraws = 0;
        _secondaryIndexedDraws = _overlappingSurfacePasses = _surfaceRecordTicks = 0;
        SecondaryCommandBuffersRecorded = 0;
        _asyncCullDispatches = 0;
        DescriptorWrites = 0;
        UniformRepacks = 0;
        DynamicOffsetsBound = 0;
        PushDescriptorWrites = 0;
        BindlessSetVersions = 0;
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
