using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct GlBufferPoolKey(PreviewBufferKind Kind, long CapacityBytes, bool Mutable);

internal readonly record struct GlPooledBuffer(uint GlBuffer, long CapacityBytes, PreviewBufferKind Kind, bool Mutable);

internal readonly record struct GlTexturePoolKey(
    int Width,
    int Height,
    PreviewTextureFormat Format,
    PreviewTextureUsage Usage,
    ShaderPreviewTextureDimension Dimension,
    int MipLevels,
    int ArraySize,
    int Depth,
    int SampleCount,
    bool Srgb,
    bool IncludeStencil);

internal readonly record struct GlPooledTexture(uint GlTexture, uint Target, PreviewTextureDesc Desc,
    GlTextureFormatInfo Format, long EstimatedBytes, bool? Immutable);

// One table owns every registered GL name, fence-deferred retirement queue, and idle pools.
internal sealed unsafe class OpenGlResourceTable(GlDispatchTable _gl) : IDisposable
{
    private readonly object _metaLock = new();
    private int _nextHandleId = 1;
    private bool _disposed;
    private bool _inOomRecovery;

    private readonly Dictionary<int, GlBufferResource> _buffers = new();
    private readonly Dictionary<int, GlComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, GlAppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, GlTextureResource> _textures = new();
    private readonly Dictionary<int, GlSamplerResource> _samplers = new();
    private readonly Dictionary<int, GlGraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, GlComputePipelineResource> _computePipelines = new();

    private readonly List<PendingRetirementItem> _pendingBuffers = new();
    private readonly List<uint> _pendingRawBuffers = new();
    private readonly List<uint> _pendingRawTextures = new();
    private readonly List<PendingPooledTexture> _pendingPooledTextures = new();
    private readonly List<uint> _pendingSamplers = new();
    private readonly List<uint> _pendingVertexArrays = new();
    private readonly List<uint> _pendingPrograms = new();
    private readonly List<ulong> _pendingNonResidentHandles = new();
    private long _pendingTrackedBytes;

    private readonly Queue<RetiredBatch> _retirementQueue = new();
    private long _deferredRetirementBytes;

    private readonly Dictionary<GlBufferPoolKey, Stack<GlPooledBuffer>> _idleBufferPool = new();
    private readonly Dictionary<GlTexturePoolKey, Stack<GlPooledTexture>> _idleTexturePool = new();
    private long _pooledIdleBytes;

    public GpuFrameProfiler? Profiler { get; set; }
    internal Func<long, long>? OomEvictionCallback { get; set; }
    internal Func<long>? TrimReadbackCallback { get; set; }
    internal Action<uint>? GlTextureInvalidatedCallback { get; set; }
    internal Action<uint>? GlBufferInvalidatedCallback { get; set; }
    internal Action<uint>? GlSamplerInvalidatedCallback { get; set; }
    internal Action<uint>? GlVaoInvalidatedCallback { get; set; }
    internal Action<uint>? GlProgramInvalidatedCallback { get; set; }
    internal Action? GlActiveTextureInvalidatedCallback { get; set; }

    public int NextId() => _nextHandleId++;

    internal PreviewMemoryMetrics CaptureMemoryMetrics(
        long readbackBytes,
        long zeroFallbackBufferBytes = 0L,
        long zeroFallbackUavBufferBytes = 0L,
        long zeroFallbackTextureBytes = 0L) =>
        CaptureDetailedMemoryMetrics(
            readbackBytes,
            zeroFallbackBufferBytes,
            zeroFallbackUavBufferBytes,
            zeroFallbackTextureBytes).ToPreviewMemoryMetrics();

    internal GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics(
        long readbackBytes,
        long zeroFallbackBufferBytes = 0L,
        long zeroFallbackUavBufferBytes = 0L,
        long zeroFallbackTextureBytes = 0L)
    {
        lock (_metaLock)
        {
            var breakdown = new GpuMemoryCategoryBreakdown();
            long managed = 0L;
            long computeTexBytes = 0L;

            foreach (var buffer in _buffers.Values)
            {
                breakdown = breakdown.WithCategoryDelta(buffer.Category, Math.Max(0L, buffer.ByteSize));
                managed = OpenGlMemoryMath.SaturatingAdd(managed, buffer.CpuShadow?.LongLength ?? 0L);
                if (!ReferenceEquals(buffer.ConstantReadbackCache, buffer.CpuShadow))
                {
                    managed = OpenGlMemoryMath.SaturatingAdd(managed, buffer.ConstantReadbackCache?.LongLength ?? 0L);
                }
            }

            foreach (var buffer in _computeBuffers.Values)
            {
                breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ComputeResources, Math.Max(0L, buffer.ByteSize));
            }

            foreach (var buffer in _appendBuffers.Values)
            {
                breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ComputeResources, Math.Max(0L, buffer.TotalByteSize));
            }

            long pooledIdleBytes = _pooledIdleBytes;
            if (zeroFallbackBufferBytes > 0L)
            {
                pooledIdleBytes = OpenGlMemoryMath.SaturatingAdd(pooledIdleBytes, zeroFallbackBufferBytes);
            }
            if (zeroFallbackUavBufferBytes > 0L)
            {
                pooledIdleBytes = OpenGlMemoryMath.SaturatingAdd(pooledIdleBytes, zeroFallbackUavBufferBytes);
            }
            if (zeroFallbackTextureBytes > 0L)
            {
                pooledIdleBytes = OpenGlMemoryMath.SaturatingAdd(pooledIdleBytes, zeroFallbackTextureBytes);
            }
            if (readbackBytes > 0L)
            {
                breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.StagingBuffers, readbackBytes);
            }

            foreach (var texture in _textures.Values)
            {
                if (!texture.IsLayerView)
                {
                    long bytes = EstimateTextureStorageBytes(texture);
                    breakdown = breakdown.WithCategoryDelta(texture.Category, bytes);
                    if (texture.Category == GpuMemoryCategory.ComputeResources)
                    {
                        computeTexBytes = OpenGlMemoryMath.SaturatingAdd(computeTexBytes, bytes);
                    }
                }
                if (texture.ShadowDepthMirror != 0)
                {
                    long mirrorBytes = texture.ShadowDepthMirrorBytes > 0L
                        ? texture.ShadowDepthMirrorBytes
                        : (long)texture.Desc.Width * texture.Desc.Height * sizeof(float);
                    breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.ShadowMaps, mirrorBytes);
                }
            }

            HashSet<uint>? countedPrograms = null;
            foreach (var pipeline in _graphicsPipelines.Values)
            {
                if (pipeline.ProgramBytes > 0L)
                {
                    uint programId = pipeline.EffectiveProgram;
                    if (programId == 0u || (countedPrograms ??= new HashSet<uint>()).Add(programId))
                    {
                        breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.PipelineCaches, pipeline.ProgramBytes);
                    }
                }
            }

            foreach (var computePipeline in _computePipelines.Values)
            {
                foreach (var variant in computePipeline.CompiledVariants)
                {
                    if (variant.ProgramBytes > 0L)
                    {
                        uint programId = variant.EffectiveProgram;
                        if (programId == 0u || (countedPrograms ??= new HashSet<uint>()).Add(programId))
                        {
                            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.PipelineCaches, variant.ProgramBytes);
                        }
                    }
                }

                if (computePipeline.LastVariant is { ProgramBytes: > 0L } lastVariant)
                {
                    uint programId = lastVariant.EffectiveProgram;
                    if (programId == 0u || (countedPrograms ??= new HashSet<uint>()).Add(programId))
                    {
                        breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.PipelineCaches, lastVariant.ProgramBytes);
                    }
                }
            }

            return breakdown with
            {
                PersistentlyMappedBytes = 0L,
                ManagedBufferBytes = managed,
                DeferredRetirementBytes = _deferredRetirementBytes,
                PooledIdleBytes = pooledIdleBytes,
                ComputeTextureBytes = computeTexBytes
            };
        }
    }

    internal GpuFragmentationMetrics QueryFragmentationMetrics(
        long readbackLogicalBytes,
        long readbackCapacityBytes,
        long zeroFallbackBytes = 0L)
    {
        lock (_metaLock)
        {
            long allocated = Math.Max(0L, readbackCapacityBytes);
            long used = Math.Max(0L, readbackLogicalBytes);
            long free = 0L;
            long largestFree = 0L;
            int freeSpanCount = 0;
            int dedicatedCount = readbackCapacityBytes > 0L ? 1 : 0;

            if (zeroFallbackBytes > 0L)
            {
                allocated = OpenGlMemoryMath.SaturatingAdd(allocated, zeroFallbackBytes);
                dedicatedCount++;
            }

            if (readbackCapacityBytes > readbackLogicalBytes)
            {
                long slack = readbackCapacityBytes - readbackLogicalBytes;
                free = OpenGlMemoryMath.SaturatingAdd(free, slack);
                largestFree = Math.Max(largestFree, slack);
                freeSpanCount++;
            }

            foreach (var buffer in _buffers.Values)
            {
                long cap = Math.Max(buffer.ByteSize, buffer.AllocatedCapacityBytes);
                long logical = Math.Max(0L, buffer.ByteSize);
                allocated = OpenGlMemoryMath.SaturatingAdd(allocated, cap);
                used = OpenGlMemoryMath.SaturatingAdd(used, logical);
                dedicatedCount++;
                if (cap > logical)
                {
                    long slack = cap - logical;
                    free = OpenGlMemoryMath.SaturatingAdd(free, slack);
                    largestFree = Math.Max(largestFree, slack);
                    freeSpanCount++;
                }
            }

            foreach (var cb in _computeBuffers.Values)
            {
                long size = Math.Max(0L, cb.ByteSize);
                allocated = OpenGlMemoryMath.SaturatingAdd(allocated, size);
                used = OpenGlMemoryMath.SaturatingAdd(used, size);
                dedicatedCount++;
            }

            foreach (var ab in _appendBuffers.Values)
            {
                long size = Math.Max(0L, ab.TotalByteSize);
                allocated = OpenGlMemoryMath.SaturatingAdd(allocated, size);
                used = OpenGlMemoryMath.SaturatingAdd(used, size);
                dedicatedCount += 2;
            }

            foreach (var tex in _textures.Values)
            {
                if (!tex.IsLayerView)
                {
                    long size = EstimateTextureStorageBytes(tex);
                    allocated = OpenGlMemoryMath.SaturatingAdd(allocated, size);
                    used = OpenGlMemoryMath.SaturatingAdd(used, size);
                    dedicatedCount++;
                }
                if (tex.ShadowDepthMirror != 0)
                {
                    long mirrorSize = tex.ShadowDepthMirrorBytes > 0L
                        ? tex.ShadowDepthMirrorBytes
                        : (long)tex.Desc.Width * tex.Desc.Height * sizeof(float);
                    allocated = OpenGlMemoryMath.SaturatingAdd(allocated, mirrorSize);
                    used = OpenGlMemoryMath.SaturatingAdd(used, mirrorSize);
                    dedicatedCount++;
                }
            }

            int pooledCount = 0;
            foreach (var stack in _idleBufferPool.Values)
            {
                foreach (var entry in stack)
                {
                    allocated = OpenGlMemoryMath.SaturatingAdd(allocated, entry.CapacityBytes);
                    free = OpenGlMemoryMath.SaturatingAdd(free, entry.CapacityBytes);
                    largestFree = Math.Max(largestFree, entry.CapacityBytes);
                    freeSpanCount++;
                    pooledCount++;
                }
            }

            foreach (var stack in _idleTexturePool.Values)
            {
                foreach (var entry in stack)
                {
                    allocated = OpenGlMemoryMath.SaturatingAdd(allocated, entry.EstimatedBytes);
                    free = OpenGlMemoryMath.SaturatingAdd(free, entry.EstimatedBytes);
                    largestFree = Math.Max(largestFree, entry.EstimatedBytes);
                    freeSpanCount++;
                    pooledCount++;
                }
            }

            return new GpuFragmentationMetrics(
                AllocatedDeviceBytes: allocated,
                SuballocatedUsedBytes: used,
                FreeBytes: free,
                LargestFreeSpanBytes: largestFree,
                FreeSpanCount: freeSpanCount,
                SlabCount: pooledCount,
                DedicatedAllocationCount: dedicatedCount,
                DedicatedBytes: allocated);
        }
    }

    internal static long EstimateTextureStorageBytes(GlTextureResource texture)
    {
        var desc = texture.Desc;
        if (!texture.Format.IsCompressed && PreviewTextureFormatInfo.IsBlockCompressed(desc.Format))
        {
            var storageFormat = texture.Format.InternalFormat switch
            {
                GlDispatchTable.GL_RGBA16F => PreviewTextureFormat.Rgba16Float,
                GlDispatchTable.GL_R16 => PreviewTextureFormat.R16Unorm,
                GlDispatchTable.GL_R16F => PreviewTextureFormat.R16Float,
                GlDispatchTable.GL_RG16F => PreviewTextureFormat.Rg16Float,
                _ => PreviewTextureFormat.Rgba8Unorm
            };
            desc = desc with { Format = storageFormat };
        }
        return PreviewMemoryMetrics.EstimateTextureBytes(desc);
    }

    internal void TagBufferCategory(GpuBufferHandle handle, GpuMemoryCategory category)
    {
        if (!handle.IsValid || !GpuMemoryCategoryInfo.IsValid(category))
        {
            return;
        }
        lock (_metaLock)
        {
            if (_buffers.TryGetValue(handle.Id, out var buffer))
            {
                buffer.Category = category;
            }
        }
    }

    internal void TagTextureCategory(GpuTextureHandle handle, GpuMemoryCategory category)
    {
        if (!handle.IsValid || !GpuMemoryCategoryInfo.IsValid(category))
        {
            return;
        }
        lock (_metaLock)
        {
            if (_textures.TryGetValue(handle.Id, out var texture))
            {
                texture.Category = category;
            }
        }
    }

    internal void Add(int id, GlBufferResource value)
    {
        lock (_metaLock)
        {
            _buffers.Add(id, value);
        }
    }

    internal void Add(int id, GlTextureResource value)
    {
        lock (_metaLock)
        {
            _textures.Add(id, value);
        }
    }

    internal void Add(int id, GlGraphicsPipelineResource value)
    {
        lock (_metaLock)
        {
            _graphicsPipelines.Add(id, value);
        }
    }

    internal void Add(int id, GlSamplerResource value)
    {
        lock (_metaLock)
        {
            _samplers.Add(id, value);
        }
    }

    internal void Add(int id, GlAppendBufferResource value)
    {
        lock (_metaLock)
        {
            _appendBuffers.Add(id, value);
        }
    }

    internal void Add(int id, GlComputeBufferResource value)
    {
        lock (_metaLock)
        {
            _computeBuffers.Add(id, value);
        }
    }

    internal void Add(int id, GlComputePipelineResource value)
    {
        lock (_metaLock)
        {
            _computePipelines.Add(id, value);
        }
    }

    internal GlBufferResource GetBuffer(GpuBufferHandle handle)
    {
        lock (_metaLock)
        {
            return _buffers.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU buffer handle {handle.Id}.");
        }
    }

    internal GlComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle)
    {
        lock (_metaLock)
        {
            return _computeBuffers.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU compute buffer handle {handle.Id}.");
        }
    }

    internal GlAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle)
    {
        lock (_metaLock)
        {
            return _appendBuffers.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU append buffer handle {handle.Id}.");
        }
    }

    internal GlTextureResource GetTexture(GpuTextureHandle handle)
    {
        lock (_metaLock)
        {
            return _textures.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU texture handle {handle.Id}.");
        }
    }

    internal GlSamplerResource GetSampler(GpuSamplerHandle handle)
    {
        lock (_metaLock)
        {
            return _samplers.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU sampler handle {handle.Id}.");
        }
    }

    internal GlGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        lock (_metaLock)
        {
            return _graphicsPipelines.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU graphics pipeline handle {handle.Id}.");
        }
    }

    internal GlComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle)
    {
        lock (_metaLock)
        {
            return _computePipelines.TryGetValue(handle.Id, out var res)
                ? res
                : throw new InvalidOperationException($"Invalid GPU compute pipeline handle {handle.Id}.");
        }
    }

    internal bool TryRentBuffer(PreviewBufferKind kind, long requestedBytes, bool mutable, out GlPooledBuffer rented)
    {
        if (!mutable || requestedBytes <= 0L)
        {
            rented = default;
            return false;
        }

        long bucketCapacity = GpuBufferGrowthPolicy.ComputeBucketedCapacity(requestedBytes, currentCapacity: 0L, minAlignment: 256L);
        lock (_metaLock)
        {
            var exactKey = new GlBufferPoolKey(kind, bucketCapacity, mutable);
            if (_idleBufferPool.TryGetValue(exactKey, out var exactStack) && exactStack.Count > 0)
            {
                rented = exactStack.Pop();
                if (exactStack.Count == 0)
                {
                    _idleBufferPool.Remove(exactKey);
                }
                _pooledIdleBytes = Math.Max(0L, _pooledIdleBytes - rented.CapacityBytes);
                return true;
            }

            GlBufferPoolKey? bestKey = null;
            long bestCapacity = long.MaxValue;
            long maxAcceptable = OpenGlMemoryMath.SaturatingAdd(requestedBytes, requestedBytes);
            foreach (var (key, stack) in _idleBufferPool)
            {
                if (key.Kind != kind || key.Mutable != mutable || stack.Count == 0)
                {
                    continue;
                }
                if (key.CapacityBytes >= requestedBytes && key.CapacityBytes <= maxAcceptable && key.CapacityBytes < bestCapacity)
                {
                    bestCapacity = key.CapacityBytes;
                    bestKey = key;
                }
            }

            if (bestKey is { } found && _idleBufferPool.TryGetValue(found, out var stackFound))
            {
                rented = stackFound.Pop();
                if (stackFound.Count == 0)
                {
                    _idleBufferPool.Remove(found);
                }
                _pooledIdleBytes = Math.Max(0L, _pooledIdleBytes - rented.CapacityBytes);
                return true;
            }
        }

        rented = default;
        return false;
    }

    internal bool TryRentTexture(PreviewTextureDesc desc, out GlPooledTexture rented)
    {
        if (!IsPoolableTextureDesc(desc))
        {
            rented = default;
            return false;
        }

        var key = BuildTexturePoolKey(desc);
        lock (_metaLock)
        {
            if (_idleTexturePool.TryGetValue(key, out var stack) && stack.Count > 0)
            {
                rented = stack.Pop();
                if (stack.Count == 0)
                {
                    _idleTexturePool.Remove(key);
                }
                _pooledIdleBytes = Math.Max(0L, _pooledIdleBytes - rented.EstimatedBytes);
                return true;
            }
        }

        rented = default;
        return false;
    }

    private static bool IsPoolableTextureDesc(PreviewTextureDesc desc) =>
        !desc.SharedKeyedMutex &&
        (desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0;

    private static GlTexturePoolKey BuildTexturePoolKey(PreviewTextureDesc desc) => new(
        desc.Width,
        desc.Height,
        desc.Format,
        desc.Usage,
        desc.Dimension,
        desc.MipLevels,
        desc.ArraySize,
        desc.Depth,
        desc.SampleCount,
        desc.Srgb,
        desc.IncludeStencil);

    private void QueueTextureBindlessHandlesLocked(GlTextureResource texture)
    {
        if (texture.ResidentHandles == null)
        {
            return;
        }
        foreach (var (samplerId, handle) in texture.ResidentHandles)
        {
            _pendingNonResidentHandles.Add(handle);
            if (samplerId != 0 && _samplers.TryGetValue(samplerId, out var sampler))
            {
                sampler.ResidentTextures?.Remove(texture);
            }
        }
        texture.ResidentHandles = null;
    }

    private void QueueSamplerBindlessHandlesLocked(int samplerId, GlSamplerResource sampler)
    {
        if (sampler.ResidentTextures == null)
        {
            return;
        }
        foreach (var texture in sampler.ResidentTextures)
        {
            if (texture.ResidentHandles != null && texture.ResidentHandles.Remove(samplerId, out ulong handle))
            {
                _pendingNonResidentHandles.Add(handle);
            }
        }
        sampler.ResidentTextures = null;
    }

    internal void DeferRawBuffer(uint glBuffer, long trackedBytes)
    {
        if (glBuffer == 0)
        {
            return;
        }
        lock (_metaLock)
        {
            if (_disposed)
            {
                return;
            }
            _pendingRawBuffers.Add(glBuffer);
            _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, Math.Max(0L, trackedBytes));
            _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, Math.Max(0L, trackedBytes));
        }
    }

    internal GlBufferResource? DestroyBuffer(GpuBufferHandle handle)
    {
        GlBufferResource? resource;
        uint invalidatedTbo = 0;
        uint invalidatedBuf = 0;
        lock (_metaLock)
        {
            if (_disposed || !_buffers.Remove(handle.Id, out resource))
            {
                return null;
            }
            if (resource.TboTexture != 0)
            {
                invalidatedTbo = resource.TboTexture;
                _pendingRawTextures.Add(resource.TboTexture);
            }
            if (resource.GlBuffer != 0)
            {
                invalidatedBuf = resource.GlBuffer;
                long trackedBytes = Math.Max(resource.ByteSize, resource.AllocatedCapacityBytes);
                bool canPool = resource.Mutable && resource.TboTexture == 0 && resource.AllocatedCapacityBytes > 0L;
                if (canPool)
                {
                    _pendingBuffers.Add(new PendingRetirementItem(
                        new GlPooledBuffer(resource.GlBuffer, resource.AllocatedCapacityBytes, resource.Kind, resource.Mutable)));
                }
                else
                {
                    _pendingRawBuffers.Add(resource.GlBuffer);
                }
                _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, trackedBytes);
                _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, trackedBytes);
            }
        }
        if (invalidatedTbo != 0) GlTextureInvalidatedCallback?.Invoke(invalidatedTbo);
        if (invalidatedBuf != 0) GlBufferInvalidatedCallback?.Invoke(invalidatedBuf);
        return resource;
    }

    internal GlGraphicsPipelineResource? DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        GlGraphicsPipelineResource? pipeline;
        uint invalidatedVao = 0;
        uint invalidatedProgram = 0;
        lock (_metaLock)
        {
            if (_disposed || !_graphicsPipelines.Remove(handle.Id, out pipeline))
            {
                return null;
            }
            if (pipeline.Vao != 0)
            {
                invalidatedVao = pipeline.Vao;
                _pendingVertexArrays.Add(pipeline.Vao);
            }
            if (pipeline.Program != 0)
            {
                invalidatedProgram = pipeline.Program;
                _pendingPrograms.Add(pipeline.Program);
                _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, Math.Max(0L, pipeline.ProgramBytes));
                _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, Math.Max(0L, pipeline.ProgramBytes));
            }
        }
        if (invalidatedVao != 0) GlVaoInvalidatedCallback?.Invoke(invalidatedVao);
        if (invalidatedProgram != 0) GlProgramInvalidatedCallback?.Invoke(invalidatedProgram);
        return pipeline;
    }

    internal GlComputePipelineResource? DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        GlComputePipelineResource? pipeline;
        List<uint>? invalidatedPrograms = null;
        lock (_metaLock)
        {
            if (_disposed || !_computePipelines.Remove(handle.Id, out pipeline))
            {
                return null;
            }
            foreach (var variant in pipeline.CompiledVariants)
            {
                if (variant.Program != 0)
                {
                    (invalidatedPrograms ??= []).Add(variant.Program);
                    _pendingPrograms.Add(variant.Program);
                    _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, Math.Max(0L, variant.ProgramBytes));
                    _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, Math.Max(0L, variant.ProgramBytes));
                }
            }
            pipeline.CompiledVariants.Clear();
            pipeline.LastVariant = null;
        }
        if (invalidatedPrograms != null && GlProgramInvalidatedCallback != null)
        {
            for (int i = 0; i < invalidatedPrograms.Count; i++)
            {
                GlProgramInvalidatedCallback(invalidatedPrograms[i]);
            }
        }
        return pipeline;
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (!handle.IsValid)
        {
            return;
        }
        Dictionary<int, uint>? invalidatedViews = null;
        uint invalidatedMirror = 0;
        uint invalidatedTexture = 0;
        lock (_metaLock)
        {
            if (_disposed || !_textures.Remove(handle.Id, out var resource))
            {
                return;
            }
            QueueTextureBindlessHandlesLocked(resource);
            if (resource.PerMipViews != null)
            {
                foreach (uint mipView in resource.PerMipViews.Values)
                {
                    if (mipView != 0) _pendingRawTextures.Add(mipView);
                }
                invalidatedViews = resource.PerMipViews;
                resource.PerMipViews = null;
            }
            if (resource.ShadowDepthMirror != 0)
            {
                invalidatedMirror = resource.ShadowDepthMirror;
                _pendingRawTextures.Add(resource.ShadowDepthMirror);
                long mirrorBytes = resource.ShadowDepthMirrorBytes > 0L
                    ? resource.ShadowDepthMirrorBytes
                    : (long)resource.Desc.Width * resource.Desc.Height * sizeof(float);
                _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, mirrorBytes);
                _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, mirrorBytes);
            }
            if (resource.GlTexture != 0)
            {
                invalidatedTexture = resource.GlTexture;
                long texBytes = resource.IsLayerView ? 0L : EstimateTextureStorageBytes(resource);
                bool canPool = !resource.IsLayerView && !resource.HasMutableMipClamp
                    && IsPoolableTextureDesc(resource.Desc) && texBytes > 0L;
                if (canPool)
                {
                    _pendingPooledTextures.Add(new PendingPooledTexture(
                        new GlPooledTexture(resource.GlTexture, resource.Target, resource.Desc, resource.Format,
                            texBytes, resource.IsImmutableStorage)));
                }
                else
                {
                    _pendingRawTextures.Add(resource.GlTexture);
                }
                _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, texBytes);
                _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, texBytes);
            }
        }
        if (invalidatedViews != null)
        {
            foreach (uint view in invalidatedViews.Values)
                if (view != 0) GlTextureInvalidatedCallback?.Invoke(view);
        }
        if (invalidatedMirror != 0) GlTextureInvalidatedCallback?.Invoke(invalidatedMirror);
        if (invalidatedTexture != 0) GlTextureInvalidatedCallback?.Invoke(invalidatedTexture);
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (!handle.IsValid)
        {
            return;
        }
        uint invalidatedSampler = 0;
        lock (_metaLock)
        {
            if (_disposed || !_samplers.Remove(handle.Id, out var resource))
            {
                return;
            }
            if (resource.GlSampler != 0)
            {
                invalidatedSampler = resource.GlSampler;
                QueueSamplerBindlessHandlesLocked(handle.Id, resource);
                _pendingSamplers.Add(resource.GlSampler);
            }
        }
        if (invalidatedSampler != 0) GlSamplerInvalidatedCallback?.Invoke(invalidatedSampler);
    }

    internal void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        uint invalidatedTbo = 0;
        uint invalidatedBuf = 0;
        lock (_metaLock)
        {
            if (_disposed || !_computeBuffers.Remove(handle.Id, out var resource))
            {
                return;
            }
            if (resource.TboTexture != 0)
            {
                invalidatedTbo = resource.TboTexture;
                _pendingRawTextures.Add(resource.TboTexture);
            }
            if (resource.GlBuffer != 0)
            {
                invalidatedBuf = resource.GlBuffer;
                _pendingRawBuffers.Add(resource.GlBuffer);
                _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, Math.Max(0L, resource.ByteSize));
                _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, Math.Max(0L, resource.ByteSize));
            }
        }
        if (invalidatedTbo != 0) GlTextureInvalidatedCallback?.Invoke(invalidatedTbo);
        if (invalidatedBuf != 0) GlBufferInvalidatedCallback?.Invoke(invalidatedBuf);
    }

    internal void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        uint invalidatedCounter = 0;
        uint invalidatedData = 0;
        lock (_metaLock)
        {
            if (_disposed || !_appendBuffers.Remove(handle.Id, out var resource))
            {
                return;
            }
            if (resource.CounterBuffer != 0)
            {
                invalidatedCounter = resource.CounterBuffer;
                _pendingRawBuffers.Add(resource.CounterBuffer);
            }
            if (resource.DataBuffer != 0)
            {
                invalidatedData = resource.DataBuffer;
                _pendingRawBuffers.Add(resource.DataBuffer);
            }
            long total = Math.Max(0L, resource.TotalByteSize);
            _pendingTrackedBytes = OpenGlMemoryMath.SaturatingAdd(_pendingTrackedBytes, total);
            _deferredRetirementBytes = OpenGlMemoryMath.SaturatingAdd(_deferredRetirementBytes, total);
        }
        if (invalidatedCounter != 0) GlBufferInvalidatedCallback?.Invoke(invalidatedCounter);
        if (invalidatedData != 0) GlBufferInvalidatedCallback?.Invoke(invalidatedData);
    }

    internal bool IsTextureLive(GpuTextureHandle handle, GlTextureResource expected)
    {
        if (!handle.IsValid)
        {
            return false;
        }
        lock (_metaLock)
        {
            return _textures.TryGetValue(handle.Id, out var current) && ReferenceEquals(current, expected);
        }
    }

    internal bool IsSamplerLive(GpuSamplerHandle handle, GlSamplerResource? expected)
    {
        if (!handle.IsValid)
        {
            return expected == null;
        }
        lock (_metaLock)
        {
            return _samplers.TryGetValue(handle.Id, out var current) && ReferenceEquals(current, expected);
        }
    }

    internal void SealPendingRetirements(bool flush = true)
    {
        RetiredBatch? batch = ExtractPendingBatch();
        if (batch == null)
        {
            return;
        }

        if (_gl?.FenceSync == null || _gl.ClientWaitSync == null || _gl.DeleteSync == null)
        {
            RetireBatch(batch, allowPooling: true);
            return;
        }

        nint sync = _gl.FenceSync(GlDispatchTable.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
        if (sync == 0)
        {
            _gl.Finish();
            RetireBatch(batch, allowPooling: true);
            return;
        }

        if (flush && _gl.Flush != null)
        {
            _gl.Flush();
        }

        batch = batch with { Sync = sync };
        lock (_metaLock)
        {
            _retirementQueue.Enqueue(batch);
        }
    }

    internal int PollDeferredDestructions()
    {
        SealPendingRetirements(flush: true);
        int drainedCount = 0;

        while (true)
        {
            RetiredBatch? head;
            lock (_metaLock)
            {
                if (_retirementQueue.Count == 0)
                {
                    break;
                }
                head = _retirementQueue.Peek();
            }

            if (head.Sync == 0)
            {
                lock (_metaLock)
                {
                    if (_retirementQueue.Count > 0 && ReferenceEquals(_retirementQueue.Peek(), head))
                    {
                        _retirementQueue.Dequeue();
                    }
                }
                drainedCount += RetireBatch(head, allowPooling: true);
                continue;
            }

            uint status = _gl.ClientWaitSync(head.Sync, GlDispatchTable.GL_SYNC_FLUSH_COMMANDS_BIT, 0);
            if (status == GlDispatchTable.GL_TIMEOUT_EXPIRED)
            {
                break;
            }

            if (status == GlDispatchTable.GL_WAIT_FAILED)
            {
                // A failed wait is not proof that the GPU has finished using bindless handles.
                // Keep this batch owned by the queue for the explicit device drain.
                _gl.CheckError("OpenGL deferred retirement fence");
                throw new InvalidOperationException("OpenGL failed to confirm completion of deferred resources.");
            }

            lock (_metaLock)
            {
                if (_retirementQueue.Count > 0 && ReferenceEquals(_retirementQueue.Peek(), head))
                {
                    _retirementQueue.Dequeue();
                }
            }
            _gl.DeleteSync(head.Sync);
            drainedCount += RetireBatch(head, allowPooling: true);
        }

        return drainedCount;
    }

    internal int DrainAllRetirements(bool allowPooling)
    {
        int drained = 0;
        var pending = ExtractPendingBatch();

        List<RetiredBatch>? queued = null;
        lock (_metaLock)
        {
            if (_retirementQueue.Count > 0)
            {
                queued = new List<RetiredBatch>(_retirementQueue.Count);
                while (_retirementQueue.Count > 0)
                {
                    queued.Add(_retirementQueue.Dequeue());
                }
            }
        }

        if (pending != null || queued != null)
        {
            try { _gl.Finish(); }
            catch (Exception ex) { Logger.Warning($"OpenGL glFinish while draining retired resources failed: {ex.Message}"); }
        }

        if (queued != null)
        {
            foreach (var batch in queued)
            {
                if (batch.Sync != 0)
                {
                    try { _gl.DeleteSync(batch.Sync); } catch { }
                }
                drained += RetireBatch(batch, allowPooling);
            }
        }

        if (pending != null)
        {
            drained += RetireBatch(pending, allowPooling);
        }

        return drained;
    }

    internal GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level)
    {
        long reclaimedBytes = 0L;
        int releasedResources = 0;
        int drainedRetired = 0;

        if (level >= GpuMemoryTrimLevel.Aggressive)
        {
            drainedRetired = DrainAllRetirements(allowPooling: false);
        }
        else
        {
            drainedRetired = PollDeferredDestructions();
        }

        var (poolBytes, poolCount) = PurgeIdlePools();
        reclaimedBytes = OpenGlMemoryMath.SaturatingAdd(reclaimedBytes, poolBytes);
        releasedResources = OpenGlMemoryMath.SaturatingAddInt(releasedResources, poolCount);

        if (level >= GpuMemoryTrimLevel.Moderate && TrimReadbackCallback != null)
        {
            long readbackBytes = TrimReadbackCallback();
            if (readbackBytes > 0L)
            {
                reclaimedBytes = OpenGlMemoryMath.SaturatingAdd(reclaimedBytes, readbackBytes);
                releasedResources = OpenGlMemoryMath.SaturatingAddInt(releasedResources, 1);
            }
        }

        if (level >= GpuMemoryTrimLevel.Moderate)
        {
            long shrunkBytes = ShrinkOversizedMutableBuffers(aggressive: level >= GpuMemoryTrimLevel.Aggressive);
            reclaimedBytes = OpenGlMemoryMath.SaturatingAdd(reclaimedBytes, shrunkBytes);
        }

        if (level == GpuMemoryTrimLevel.EmergencyOom && OomEvictionCallback != null)
        {
            long evicted = OomEvictionCallback(0L);
            if (evicted > 0L)
            {
                reclaimedBytes = OpenGlMemoryMath.SaturatingAdd(reclaimedBytes, evicted);
            }
        }

        if (level >= GpuMemoryTrimLevel.Aggressive)
        {
            drainedRetired = OpenGlMemoryMath.SaturatingAddInt(drainedRetired, DrainAllRetirements(allowPooling: false));
            var (extraPoolBytes, extraPoolCount) = PurgeIdlePools();
            reclaimedBytes = OpenGlMemoryMath.SaturatingAdd(reclaimedBytes, extraPoolBytes);
            releasedResources = OpenGlMemoryMath.SaturatingAddInt(releasedResources, extraPoolCount);
            poolCount = OpenGlMemoryMath.SaturatingAddInt(poolCount, extraPoolCount);
        }
        else
        {
            SealPendingRetirements(flush: true);
        }

        return new GpuMemoryTrimResult(
            ReclaimedBytes: reclaimedBytes,
            ReleasedResources: releasedResources,
            ReclaimedSlabs: poolCount,
            DrainedRetiredResources: drainedRetired,
            TrimmedDriverMemory: false);
    }

    internal T ExecuteWithOomRecovery<T>(long requestedBytes, Func<T> allocation)
    {
        bool recoveryAttempted = false;
        while (true)
        {
            try
            {
                return allocation();
            }
            catch (GpuMemoryAllocationException ex) when (recoveryAttempted)
            {
                throw CreateRetryExhaustedException(ex, requestedBytes);
            }
            catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
            {
                if (!TryRecoverFromOutOfMemory(requestedBytes))
                {
                    throw;
                }
                recoveryAttempted = true;
            }
        }
    }

    internal void ExecuteWithOomRecovery(long requestedBytes, Action allocation)
    {
        ExecuteWithOomRecovery(requestedBytes, () =>
        {
            allocation();
            return 0;
        });
    }

    internal bool TryRecoverFromOutOfMemory(long requestedBytes)
    {
        if (_inOomRecovery)
        {
            return false;
        }

        RecoverFromOutOfMemory(requestedBytes);
        return true;
    }

    internal static GpuMemoryAllocationException CreateRetryExhaustedException(GpuMemoryAllocationException retryEx, long requestedBytes) =>
        new(
            retryEx.Message,
            retryEx.FailureKind,
            retryEx.BackendName,
            requestedBytes: requestedBytes > 0L ? requestedBytes : retryEx.RequestedBytes,
            nativeErrorCode: retryEx.NativeErrorCode,
            recoveryAttempted: true,
            innerException: retryEx);

    private void RecoverFromOutOfMemory(long requestedBytes)
    {
        _inOomRecovery = true;
        try
        {
            DrainAllRetirements(allowPooling: false);
            PurgeIdlePools();
            if (TrimReadbackCallback != null)
            {
                TrimReadbackCallback();
                DrainAllRetirements(allowPooling: false);
            }
            ShrinkOversizedMutableBuffers(aggressive: true);
            if (OomEvictionCallback != null)
            {
                OomEvictionCallback(requestedBytes);
                DrainAllRetirements(allowPooling: false);
            }
            PurgeIdlePools();
            _gl.DrainErrors();
        }
        finally
        {
            _inOomRecovery = false;
        }
    }

    private (long ReclaimedBytes, int ReleasedCount) PurgeIdlePools()
    {
        List<GlPooledBuffer>? buffersToDelete = null;
        List<GlPooledTexture>? texturesToDelete = null;
        long reclaimed = 0L;
        int count = 0;

        lock (_metaLock)
        {
            if (_idleBufferPool.Count > 0)
            {
                buffersToDelete = new List<GlPooledBuffer>();
                foreach (var stack in _idleBufferPool.Values)
                {
                    while (stack.Count > 0)
                    {
                        var entry = stack.Pop();
                        buffersToDelete.Add(entry);
                        reclaimed = OpenGlMemoryMath.SaturatingAdd(reclaimed, entry.CapacityBytes);
                        count++;
                    }
                }
                _idleBufferPool.Clear();
            }

            if (_idleTexturePool.Count > 0)
            {
                texturesToDelete = new List<GlPooledTexture>();
                foreach (var stack in _idleTexturePool.Values)
                {
                    while (stack.Count > 0)
                    {
                        var entry = stack.Pop();
                        texturesToDelete.Add(entry);
                        reclaimed = OpenGlMemoryMath.SaturatingAdd(reclaimed, entry.EstimatedBytes);
                        count++;
                    }
                }
                _idleTexturePool.Clear();
            }

            _pooledIdleBytes = 0L;
        }

        if (buffersToDelete != null)
        {
            foreach (var entry in buffersToDelete)
            {
                if (entry.GlBuffer != 0)
                {
                    _gl.DeleteBuffer(entry.GlBuffer);
                }
            }
        }

        if (texturesToDelete != null)
        {
            foreach (var entry in texturesToDelete)
            {
                if (entry.GlTexture != 0)
                {
                    _gl.DeleteTexture(entry.GlTexture);
                }
            }
        }

        return (reclaimed, count);
    }

    private long ShrinkOversizedMutableBuffers(bool aggressive)
    {
        List<GlBufferResource>? candidates = null;
        lock (_metaLock)
        {
            foreach (var buffer in _buffers.Values)
            {
                if (!buffer.Mutable || buffer.GlBuffer == 0 || buffer.ByteSize <= 0L)
                {
                    continue;
                }
                long minAligned = OpenGlMemoryMath.AlignUp(buffer.ByteSize, 256L);
                bool oversized = aggressive
                    ? buffer.AllocatedCapacityBytes > minAligned
                    : buffer.AllocatedCapacityBytes >= OpenGlMemoryMath.SaturatingAdd(minAligned, minAligned);
                if (oversized)
                {
                    (candidates ??= []).Add(buffer);
                }
            }
        }

        if (candidates == null)
        {
            return 0L;
        }

        long reclaimed = 0L;
        bool touchedTboUnit = false;
        foreach (var buffer in candidates)
        {
            long targetCapacity = aggressive
                ? OpenGlMemoryMath.AlignUp(buffer.ByteSize, 256L)
                : GpuBufferGrowthPolicy.ComputeShrunkCapacity(buffer.AllocatedCapacityBytes, buffer.ByteSize, 256L);
            if (targetCapacity >= buffer.AllocatedCapacityBytes || targetCapacity < buffer.ByteSize)
            {
                continue;
            }

            uint replacement = _gl.GenBuffer();
            if (replacement == 0)
            {
                continue;
            }

            uint oldBuffer;
            long oldCapacity;
            long copyBytes;
            uint tboTexture;
            lock (_metaLock)
            {
                oldBuffer = buffer.GlBuffer;
                oldCapacity = buffer.AllocatedCapacityBytes;
                copyBytes = buffer.ByteSize;
                tboTexture = buffer.TboTexture;
            }

            bool tboReattached = false;
            try
            {
                _gl.BindBuffer(GlDispatchTable.GL_COPY_WRITE_BUFFER, replacement);
                _gl.BufferData(GlDispatchTable.GL_COPY_WRITE_BUFFER, (nint)targetCapacity, null, GlDispatchTable.GL_DYNAMIC_DRAW);
                _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, oldBuffer);
                _gl.CopyBufferSubData(
                    GlDispatchTable.GL_COPY_READ_BUFFER,
                    GlDispatchTable.GL_COPY_WRITE_BUFFER,
                    0,
                    0,
                    (nint)copyBytes);
                _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, 0);
                _gl.BindBuffer(GlDispatchTable.GL_COPY_WRITE_BUFFER, 0);
                _gl.CheckError("ShrinkOversizedMutableBuffers", targetCapacity);

                if (tboTexture != 0)
                {
                    touchedTboUnit = true;
                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tboTexture);
                    _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, replacement);
                    tboReattached = true;
                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
                    _gl.CheckError("ShrinkOversizedMutableBuffers (TexBuffer)");
                }

                long saved = Math.Max(0L, oldCapacity - targetCapacity);
                lock (_metaLock)
                {
                    buffer.GlBuffer = replacement;
                    buffer.AllocatedCapacityBytes = targetCapacity;
                    // Only the logical bytes were copied. Padding in the new store is undefined.
                    buffer.ConstantPrefixBytes = targetCapacity;
                    buffer.ConsecutiveUndersizedUpdates = 0;
                    buffer.PeakRecentUsedBytes = copyBytes;
                }
                replacement = 0;
                GlBufferInvalidatedCallback?.Invoke(oldBuffer);

                if (aggressive)
                {
                    _gl.DeleteBuffer(oldBuffer);
                }
                else
                {
                    DeferRawBuffer(oldBuffer, oldCapacity);
                }

                reclaimed = OpenGlMemoryMath.SaturatingAdd(reclaimed, saved);
            }
            catch (Exception ex)
            {
                if (tboReattached && tboTexture != 0)
                {
                    try
                    {
                        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tboTexture);
                        _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, oldBuffer);
                    }
                    finally
                    {
                        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
                    }
                }
                _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, 0);
                _gl.BindBuffer(GlDispatchTable.GL_COPY_WRITE_BUFFER, 0);
                _gl.DrainErrors();
                Logger.Debug($"OpenGL buffer shrink skipped: {ex.Message}");
            }
            finally
            {
                if (replacement != 0)
                {
                    _gl.DeleteBuffer(replacement);
                }
            }
        }

        if (touchedTboUnit)
        {
            GlActiveTextureInvalidatedCallback?.Invoke();
        }
        return reclaimed;
    }

    private bool HasUnsealedResources =>
        _pendingBuffers.Count != 0 || _pendingRawBuffers.Count != 0 || _pendingRawTextures.Count != 0 ||
        _pendingPooledTextures.Count != 0 || _pendingSamplers.Count != 0 || _pendingVertexArrays.Count != 0 ||
        _pendingPrograms.Count != 0 || _pendingNonResidentHandles.Count != 0;

    internal bool HasRetirements
    {
        get
        {
            lock (_metaLock) return HasUnsealedResources || _retirementQueue.Count != 0;
        }
    }

    private RetiredBatch? ExtractPendingBatch()
    {
        lock (_metaLock)
        {
            if (!HasUnsealedResources)
            {
                return null;
            }

            var batch = new RetiredBatch(
                Sync: 0,
                TrackedBytes: _pendingTrackedBytes,
                PooledBuffers: _pendingBuffers.Count > 0 ? _pendingBuffers.ToArray() : null,
                RawBuffers: _pendingRawBuffers.Count > 0 ? _pendingRawBuffers.ToArray() : null,
                RawTextures: _pendingRawTextures.Count > 0 ? _pendingRawTextures.ToArray() : null,
                PooledTextures: _pendingPooledTextures.Count > 0 ? _pendingPooledTextures.ToArray() : null,
                Samplers: _pendingSamplers.Count > 0 ? _pendingSamplers.ToArray() : null,
                VertexArrays: _pendingVertexArrays.Count > 0 ? _pendingVertexArrays.ToArray() : null,
                Programs: _pendingPrograms.Count > 0 ? _pendingPrograms.ToArray() : null,
                NonResidentHandles: _pendingNonResidentHandles.Count > 0 ? _pendingNonResidentHandles.ToArray() : null);

            _pendingBuffers.Clear();
            _pendingRawBuffers.Clear();
            _pendingRawTextures.Clear();
            _pendingPooledTextures.Clear();
            _pendingSamplers.Clear();
            _pendingVertexArrays.Clear();
            _pendingPrograms.Clear();
            _pendingNonResidentHandles.Clear();
            _pendingTrackedBytes = 0L;
            return batch;
        }
    }

    private int RetireBatch(RetiredBatch batch, bool allowPooling)
    {
        int count = 0;

        if (batch.NonResidentHandles != null && _gl.MakeTextureHandleNonResidentARB != null)
        {
            foreach (ulong handle in batch.NonResidentHandles)
            {
                if (handle != 0)
                {
                    try { _gl.MakeTextureHandleNonResidentARB(handle); } catch { }
                    count++;
                }
            }
        }

        if (batch.VertexArrays != null)
        {
            foreach (uint vao in batch.VertexArrays)
            {
                if (vao != 0) { _gl.DeleteVertexArray(vao); count++; }
            }
        }

        if (batch.Programs != null)
        {
            foreach (uint program in batch.Programs)
            {
                if (program != 0) { _gl.DeleteProgram(program); count++; }
            }
        }

        if (batch.Samplers != null)
        {
            foreach (uint sampler in batch.Samplers)
            {
                if (sampler != 0) { _gl.DeleteSampler(sampler); count++; }
            }
        }

        if (batch.RawTextures != null)
        {
            foreach (uint texture in batch.RawTextures)
            {
                if (texture != 0) { _gl.DeleteTexture(texture); count++; }
            }
        }

        if (batch.RawBuffers != null)
        {
            foreach (uint buffer in batch.RawBuffers)
            {
                if (buffer != 0) { _gl.DeleteBuffer(buffer); count++; }
            }
        }

        if (batch.PooledTextures != null)
        {
            foreach (var item in batch.PooledTextures)
            {
                var tex = item.Texture;
                if (allowPooling && !_disposed && tex.GlTexture != 0 && tex.EstimatedBytes > 0L)
                {
                    var key = BuildTexturePoolKey(tex.Desc);
                    lock (_metaLock)
                    {
                        if (!_idleTexturePool.TryGetValue(key, out var stack))
                        {
                            stack = new Stack<GlPooledTexture>();
                            _idleTexturePool.Add(key, stack);
                        }
                        stack.Push(tex);
                        _pooledIdleBytes = OpenGlMemoryMath.SaturatingAdd(_pooledIdleBytes, tex.EstimatedBytes);
                    }
                }
                else if (tex.GlTexture != 0)
                {
                    _gl.DeleteTexture(tex.GlTexture);
                }
                count++;
            }
        }

        if (batch.PooledBuffers != null)
        {
            foreach (var item in batch.PooledBuffers)
            {
                var buf = item.Buffer;
                if (allowPooling && !_disposed && buf.GlBuffer != 0 && buf.CapacityBytes > 0L)
                {
                    var key = new GlBufferPoolKey(buf.Kind, buf.CapacityBytes, buf.Mutable);
                    lock (_metaLock)
                    {
                        if (!_idleBufferPool.TryGetValue(key, out var stack))
                        {
                            stack = new Stack<GlPooledBuffer>();
                            _idleBufferPool.Add(key, stack);
                        }
                        stack.Push(buf);
                        _pooledIdleBytes = OpenGlMemoryMath.SaturatingAdd(_pooledIdleBytes, buf.CapacityBytes);
                    }
                }
                else if (buf.GlBuffer != 0)
                {
                    _gl.DeleteBuffer(buf.GlBuffer);
                }
                count++;
            }
        }

        lock (_metaLock)
        {
            _deferredRetirementBytes = Math.Max(0L, _deferredRetirementBytes - batch.TrackedBytes);
        }

        return count;
    }

    internal void ClearWithoutContext()
    {
        lock (_metaLock)
        {
            _disposed = true;
            foreach (var t in _textures.Values) t.ResidentHandles = null;
            foreach (var s in _samplers.Values) s.ResidentTextures = null;
            foreach (var cp in _computePipelines.Values)
            {
                cp.CompiledVariants.Clear();
                cp.LastVariant = null;
            }
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _samplers.Clear();
            _textures.Clear();
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _pendingBuffers.Clear();
            _pendingRawBuffers.Clear();
            _pendingRawTextures.Clear();
            _pendingPooledTextures.Clear();
            _pendingSamplers.Clear();
            _pendingVertexArrays.Clear();
            _pendingPrograms.Clear();
            _pendingNonResidentHandles.Clear();
            _pendingTrackedBytes = 0L;
            _retirementQueue.Clear();
            _deferredRetirementBytes = 0L;
            _idleBufferPool.Clear();
            _idleTexturePool.Clear();
            _pooledIdleBytes = 0L;
        }
    }

    public void Dispose()
    {
        lock (_metaLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        try
        {
            DrainAllRetirements(allowPooling: false);
            PurgeIdlePools();

            foreach (var p in _graphicsPipelines.Values)
            {
                _gl.DeleteVertexArray(p.Vao);
                _gl.DeleteProgram(p.Program);
            }
            foreach (var cp in _computePipelines.Values)
            {
                foreach (var v in cp.CompiledVariants)
                {
                    _gl.DeleteProgram(v.Program);
                }
            }
            foreach (var t in _textures.Values)
            {
                if (t.ResidentHandles != null && _gl.MakeTextureHandleNonResidentARB != null)
                {
                    foreach (ulong handle in t.ResidentHandles.Values)
                    {
                        if (handle != 0)
                        {
                            try { _gl.MakeTextureHandleNonResidentARB(handle); } catch { }
                        }
                    }
                    t.ResidentHandles = null;
                }
                if (t.PerMipViews != null)
                {
                    foreach (uint mipView in t.PerMipViews.Values)
                    {
                        if (mipView != 0) _gl.DeleteTexture(mipView);
                    }
                    t.PerMipViews.Clear();
                }
                if (t.ShadowDepthMirror != 0) _gl.DeleteTexture(t.ShadowDepthMirror);
                _gl.DeleteTexture(t.GlTexture);
            }
            foreach (var s in _samplers.Values) _gl.DeleteSampler(s.GlSampler);
            foreach (var b in _buffers.Values)
            {
                _gl.DeleteTexture(b.TboTexture);
                _gl.DeleteBuffer(b.GlBuffer);
            }
            foreach (var cb in _computeBuffers.Values)
            {
                _gl.DeleteTexture(cb.TboTexture);
                _gl.DeleteBuffer(cb.GlBuffer);
            }
            foreach (var ab in _appendBuffers.Values)
            {
                _gl.DeleteBuffer(ab.CounterBuffer);
                _gl.DeleteBuffer(ab.DataBuffer);
            }
        }
        finally
        {
            lock (_metaLock)
            {
                _graphicsPipelines.Clear();
                _computePipelines.Clear();
                _samplers.Clear();
                _textures.Clear();
                _buffers.Clear();
                _computeBuffers.Clear();
                _appendBuffers.Clear();
                _deferredRetirementBytes = 0L;
                _pooledIdleBytes = 0L;
            }
        }
    }

    private readonly record struct PendingRetirementItem(GlPooledBuffer Buffer);
    private readonly record struct PendingPooledTexture(GlPooledTexture Texture);

    private sealed record RetiredBatch(
        nint Sync,
        long TrackedBytes,
        PendingRetirementItem[]? PooledBuffers,
        uint[]? RawBuffers,
        uint[]? RawTextures,
        PendingPooledTexture[]? PooledTextures,
        uint[]? Samplers,
        uint[]? VertexArrays,
        uint[]? Programs,
        ulong[]? NonResidentHandles);
}
