#nullable enable
using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Tracks owned COM identities, explicit per-category device memory counters,
/// pooled idle capacity, and GPU-synchronized deferred release entries.
/// </summary>
internal sealed class D3D11ResourceLifetime
{
    private const long MemoryPressureSyncThresholdBytes = 64L * 1024L;

    private readonly Dictionary<nint, int> _resources = new();
    private readonly long[] _categoryBytes = new long[GpuMemoryCategoryInfo.Count];
    private readonly Queue<DeferredReleaseItem> _deferredItems = new();
    private readonly Queue<PendingFenceQuery> _pendingFences = new();
    private readonly Queue<nint> _idleEventQueries = new();

    private long _trackedGpuBytes;
    private long _computeTextureBytes;
    private long _deferredRetirementBytes;
    private long _pooledIdleBytes;
    private long _reportedMemoryPressureBytes;
    private ulong _lastDeferredEpoch;
    private ulong _lastFencedEpoch;

    internal long TrackedBytes => _trackedGpuBytes;
    internal long ReportedBytes => _reportedMemoryPressureBytes;
    internal long DeferredRetirementBytes => _deferredRetirementBytes;
    internal long PooledIdleBytes => _pooledIdleBytes;
    internal int LiveTrackedResourceCount => _resources.Count;
    internal bool HasPendingDeferredForEpoch(ulong epoch) =>
        _deferredItems.Count > 0 && _lastDeferredEpoch >= epoch && _lastDeferredEpoch > _lastFencedEpoch;

    internal GpuMemoryCategoryBreakdown Breakdown => new(
        TexturesBytes: _categoryBytes[(int)GpuMemoryCategory.Textures],
        VertexBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.VertexBuffers],
        IndexBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.IndexBuffers],
        UniformBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.UniformBuffers],
        ConstantBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.ConstantBuffers],
        StorageBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.StorageBuffers],
        StagingBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.StagingBuffers],
        RenderTargetsBytes: _categoryBytes[(int)GpuMemoryCategory.RenderTargets],
        DepthBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.DepthBuffers],
        ShadowMapsBytes: _categoryBytes[(int)GpuMemoryCategory.ShadowMaps],
        ReflectionResourcesBytes: _categoryBytes[(int)GpuMemoryCategory.ReflectionResources],
        TemporalHistoryBuffersBytes: _categoryBytes[(int)GpuMemoryCategory.TemporalHistoryBuffers],
        ComputeResourcesBytes: _categoryBytes[(int)GpuMemoryCategory.ComputeResources],
        PipelineCachesBytes: _categoryBytes[(int)GpuMemoryCategory.PipelineCaches],
        SharedResourcesBytes: _categoryBytes[(int)GpuMemoryCategory.SharedResources],
        PersistentlyMappedBytes: 0L,
        ManagedBufferBytes: 0L,
        DeferredRetirementBytes: _deferredRetirementBytes,
        PooledIdleBytes: _pooledIdleBytes,
        ComputeTextureBytes: _computeTextureBytes);

    internal PreviewMemoryMetrics Metrics => Breakdown.ToPreviewMemoryMetrics();

    internal void TrackCategory(GpuMemoryCategory category, long bytes, bool isComputeTexture = false)
    {
        if (bytes <= 0L)
        {
            return;
        }
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        int index = (int)category;
        _categoryBytes[index] = GpuMemoryMath.SaturatingAdd(_categoryBytes[index], bytes);
        if (isComputeTexture && category == GpuMemoryCategory.ComputeResources)
        {
            _computeTextureBytes = Math.Min(
                _categoryBytes[index],
                GpuMemoryMath.SaturatingAdd(_computeTextureBytes, bytes));
        }
        _trackedGpuBytes = RecomputeActiveBytes();
        SyncMemoryPressure(force: false);
    }

    internal void UntrackCategory(GpuMemoryCategory category, long bytes, bool isComputeTexture = false)
    {
        if (bytes <= 0L)
        {
            return;
        }
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        int index = (int)category;
        long updated = _categoryBytes[index] > bytes ? _categoryBytes[index] - bytes : 0L;
        _categoryBytes[index] = updated;
        if (isComputeTexture && category == GpuMemoryCategory.ComputeResources)
        {
            long nextTex = _computeTextureBytes > bytes ? _computeTextureBytes - bytes : 0L;
            _computeTextureBytes = Math.Min(updated, nextTex);
        }
        else if (category == GpuMemoryCategory.ComputeResources)
        {
            _computeTextureBytes = Math.Min(_computeTextureBytes, updated);
        }
        _trackedGpuBytes = RecomputeActiveBytes();
        SyncMemoryPressure(force: ActiveAndDeferredBytes == 0L);
    }

    internal void ReclassifyCategory(
        GpuMemoryCategory oldCategory,
        GpuMemoryCategory newCategory,
        long bytes,
        bool oldIsComputeTexture,
        bool newIsComputeTexture)
    {
        if (bytes <= 0L || (oldCategory == newCategory && oldIsComputeTexture == newIsComputeTexture))
        {
            return;
        }
        if (!GpuMemoryCategoryInfo.IsValid(oldCategory))
        {
            throw new ArgumentOutOfRangeException(nameof(oldCategory), oldCategory, "Unknown GPU memory category.");
        }
        if (!GpuMemoryCategoryInfo.IsValid(newCategory))
        {
            throw new ArgumentOutOfRangeException(nameof(newCategory), newCategory, "Unknown GPU memory category.");
        }
        UntrackCategory(oldCategory, bytes, oldIsComputeTexture);
        TrackCategory(newCategory, bytes, newIsComputeTexture);
    }

    internal void TrackPooledIdle(long bytes)
    {
        if (bytes <= 0L)
        {
            return;
        }
        _pooledIdleBytes = GpuMemoryMath.SaturatingAdd(_pooledIdleBytes, bytes);
    }

    internal void UntrackPooledIdle(long bytes)
    {
        if (bytes <= 0L)
        {
            return;
        }
        _pooledIdleBytes = _pooledIdleBytes > bytes ? _pooledIdleBytes - bytes : 0L;
    }

    internal void TrackTexture(long bytes) => TrackCategory(GpuMemoryCategory.Textures, bytes);

    internal void UntrackTexture(long bytes) => UntrackCategory(GpuMemoryCategory.Textures, bytes);

    internal void TrackStaging(long bytes) => TrackCategory(GpuMemoryCategory.StagingBuffers, bytes);

    internal void ClearStaging()
    {
        _categoryBytes[(int)GpuMemoryCategory.StagingBuffers] = 0L;
        _trackedGpuBytes = RecomputeActiveBytes();
        SyncMemoryPressure(force: ActiveAndDeferredBytes == 0L);
    }

    internal void TrackGpuMemory(long bytes) => TrackCategory(GpuMemoryCategory.StorageBuffers, bytes);

    internal void UntrackGpuMemory(long bytes) => UntrackCategory(GpuMemoryCategory.StorageBuffers, bytes);

    internal void TrackResource(nint resource)
    {
        if (resource != 0)
        {
            _resources[resource] = _resources.TryGetValue(resource, out int count) ? count + 1 : 1;
        }
    }

    internal void ReleaseTracked(nint resource)
    {
        if (resource != 0 && _resources.TryGetValue(resource, out int count))
        {
            if (count <= 1)
            {
                _resources.Remove(resource);
            }
            else
            {
                _resources[resource] = count - 1;
            }
            Release(resource);
        }
    }

    internal void DeferRelease(nint resource, ulong epoch, long byteWeight = 0L)
    {
        if (resource == 0 || !_resources.ContainsKey(resource))
        {
            return;
        }
        long clampedBytes = Math.Max(0L, byteWeight);
        _deferredItems.Enqueue(new DeferredReleaseItem(resource, epoch, clampedBytes));
        if (epoch > _lastDeferredEpoch)
        {
            _lastDeferredEpoch = epoch;
        }
        if (clampedBytes > 0L)
        {
            _deferredRetirementBytes = GpuMemoryMath.SaturatingAdd(_deferredRetirementBytes, clampedBytes);
            SyncMemoryPressure(force: false);
        }
    }

    internal bool TryRentIdleEventQuery(out nint query)
    {
        if (_idleEventQueries.Count > 0)
        {
            query = _idleEventQueries.Dequeue();
            return true;
        }
        query = 0;
        return false;
    }

    internal void RegisterFenceQuery(nint query, ulong fencedEpoch)
    {
        _pendingFences.Enqueue(new PendingFenceQuery(query, fencedEpoch));
        if (fencedEpoch > _lastFencedEpoch)
        {
            _lastFencedEpoch = fencedEpoch;
        }
    }

    internal bool TryPeekFenceQuery(out nint query, out ulong fencedEpoch)
    {
        if (_pendingFences.Count > 0)
        {
            var front = _pendingFences.Peek();
            query = front.Query;
            fencedEpoch = front.Epoch;
            return true;
        }
        query = 0;
        fencedEpoch = 0;
        return false;
    }

    internal void CompleteFrontFenceQuery(bool returnToIdlePool)
    {
        if (_pendingFences.Count == 0)
        {
            return;
        }
        var completed = _pendingFences.Dequeue();
        if (returnToIdlePool)
        {
            _idleEventQueries.Enqueue(completed.Query);
        }
        else
        {
            Release(completed.Query);
        }
    }

    internal (int Count, long Bytes) DrainDeferredUpTo(ulong completedEpoch)
    {
        int count = 0;
        long bytes = 0L;
        while (_deferredItems.Count > 0 && _deferredItems.Peek().Epoch <= completedEpoch)
        {
            var item = _deferredItems.Dequeue();
            ReleaseTracked(item.Pointer);
            if (item.ByteWeight > 0L)
            {
                _deferredRetirementBytes = _deferredRetirementBytes > item.ByteWeight
                    ? _deferredRetirementBytes - item.ByteWeight
                    : 0L;
                bytes = GpuMemoryMath.SaturatingAdd(bytes, item.ByteWeight);
            }
            count++;
        }
        if (count > 0)
        {
            SyncMemoryPressure(force: ActiveAndDeferredBytes == 0L);
        }
        return (count, bytes);
    }

    internal (int Count, long Bytes) DrainAllDeferred(bool releaseQueries)
    {
        int count = 0;
        long bytes = 0L;
        while (_deferredItems.Count > 0)
        {
            var item = _deferredItems.Dequeue();
            ReleaseTracked(item.Pointer);
            bytes = GpuMemoryMath.SaturatingAdd(bytes, item.ByteWeight);
            count++;
        }
        _deferredRetirementBytes = 0L;
        _lastDeferredEpoch = 0UL;
        _lastFencedEpoch = 0UL;
        if (releaseQueries)
        {
            while (_pendingFences.Count > 0)
            {
                Release(_pendingFences.Dequeue().Query);
            }
        }
        SyncMemoryPressure(force: ActiveAndDeferredBytes == 0L);
        return (count, bytes);
    }

    private long ActiveAndDeferredBytes =>
        GpuMemoryMath.SaturatingAdd(_trackedGpuBytes, _deferredRetirementBytes);

    private long RecomputeActiveBytes()
    {
        long total = 0L;
        for (int i = 0; i < _categoryBytes.Length; i++)
        {
            total = GpuMemoryMath.SaturatingAdd(total, _categoryBytes[i]);
        }
        return total;
    }

    private void SyncMemoryPressure(bool force)
    {
        long retained = ActiveAndDeferredBytes;
        long delta = retained - _reportedMemoryPressureBytes;
        if (!force && Math.Abs(delta) < MemoryPressureSyncThresholdBytes)
        {
            return;
        }
        if (delta > 0L)
        {
            GC.AddMemoryPressure(delta);
            _reportedMemoryPressureBytes += delta;
        }
        else if (delta < 0L)
        {
            long remove = Math.Min(-delta, _reportedMemoryPressureBytes);
            if (remove > 0L)
            {
                GC.RemoveMemoryPressure(remove);
                _reportedMemoryPressureBytes -= remove;
            }
        }
    }

    internal void ReleaseAll()
    {
        _deferredItems.Clear();
        while (_pendingFences.Count > 0)
        {
            Release(_pendingFences.Dequeue().Query);
        }
        while (_idleEventQueries.Count > 0)
        {
            Release(_idleEventQueries.Dequeue());
        }
        foreach (var (ptr, count) in _resources)
        {
            for (int i = 0; i < count; i++)
            {
                Release(ptr);
            }
        }
        _resources.Clear();
        Array.Clear(_categoryBytes);
        _computeTextureBytes = 0L;
        _deferredRetirementBytes = 0L;
        _pooledIdleBytes = 0L;
        _trackedGpuBytes = 0L;
        _lastDeferredEpoch = 0UL;
        _lastFencedEpoch = 0UL;
        SyncMemoryPressure(force: true);
    }

    private readonly record struct DeferredReleaseItem(nint Pointer, ulong Epoch, long ByteWeight);
    private readonly record struct PendingFenceQuery(nint Query, ulong Epoch);
}
