using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// One entry per COM identity with one count per owned native reference. Cached
/// shader/layout clients share a reference until their final logical release.
/// </summary>
internal sealed class D3D11ResourceLifetime
{
    private const long MemoryPressureSyncThresholdBytes = 64L * 1024L;

    private readonly Dictionary<nint, int> _resources = new();

    private long _trackedGpuBytes;
    private long _textureBytes;
    private long _stagingBytes;
    private long _reportedMemoryPressureBytes;

    internal long TrackedBytes => _trackedGpuBytes;
    internal long ReportedBytes => _reportedMemoryPressureBytes;
    internal PreviewMemoryMetrics Metrics =>
        new(_trackedGpuBytes - _textureBytes - _stagingBytes, _textureBytes, _stagingBytes, 0, 0);

    internal void TrackTexture(long bytes)
    {
        _textureBytes += bytes;
        TrackGpuMemory(bytes);
    }

    internal void UntrackTexture(long bytes)
    {
        _textureBytes -= bytes;
        UntrackGpuMemory(bytes);
    }

    internal void TrackStaging(long bytes)
    {
        _stagingBytes += bytes;
        TrackGpuMemory(bytes);
    }

    internal void ClearStaging()
    {
        UntrackGpuMemory(_stagingBytes);
        _stagingBytes = 0;
    }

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

    internal void TrackGpuMemory(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }
        _trackedGpuBytes += bytes;
        SyncMemoryPressure(force: false);
    }

    internal void UntrackGpuMemory(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }
        _trackedGpuBytes = Math.Max(0L, _trackedGpuBytes - bytes);
        SyncMemoryPressure(force: _trackedGpuBytes == 0);
    }

    private void SyncMemoryPressure(bool force)
    {
        long delta = _trackedGpuBytes - _reportedMemoryPressureBytes;
        if (!force && Math.Abs(delta) < MemoryPressureSyncThresholdBytes)
        {
            return;
        }
        if (delta > 0)
        {
            GC.AddMemoryPressure(delta);
            _reportedMemoryPressureBytes += delta;
        }
        else if (delta < 0)
        {
            long remove = Math.Min(-delta, _reportedMemoryPressureBytes);
            if (remove > 0)
            {
                GC.RemoveMemoryPressure(remove);
                _reportedMemoryPressureBytes -= remove;
            }
        }
    }

    internal void ReleaseAll()
    {
        foreach (var (ptr, count) in _resources)
        {
            for (int i = 0; i < count; i++)
            {
                Release(ptr);
            }
        }
        _resources.Clear();
        _trackedGpuBytes = 0;
        _textureBytes = _stagingBytes = 0;
        SyncMemoryPressure(force: true);
    }
}
