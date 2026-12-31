using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly record struct MappedBuffer(nint Pointer, nint Map, long Bytes);
    private sealed class DynamicPages
    {
        internal List<MappedBuffer> Available = [];
        internal List<MappedBuffer> Pending = [];
    }

    internal bool PoolDynamicBuffers { get; init; }
    internal bool TrimUploadPages { get; init; }
    internal long DynamicUploadCreations { get; private set; }
    internal long DynamicUploadReuses { get; private set; }
    internal long ReturnedUploadBytes { get; private set; }

    private static bool ReadSwitch(string name) => Environment.GetEnvironmentVariable(name) switch
    {
        null or "0" => false,
        "1" => true,
        _ => throw new ArgumentException($"{name} must be 0 or 1.")
    };

    private MappedBuffer AcquireDynamicPage(Resource resource, DynamicPages? pages)
    {
        long bytes = checked((long)resource.Desc.Width);
        if (pages != null)
        {
            var free = pages.Available;
            for (int i = free.Count - 1; i >= 0; --i)
            {
                var page = free[i];
                if (page.Bytes != bytes) continue;
                free[i] = free[^1];
                free.RemoveAt(free.Count - 1);
                _stagingBytes -= bytes;
                _mappedBytes -= bytes;
                DynamicUploadReuses++;
                return page;
            }
        }

        nint pointer = Committed(resource.Desc, 2, GenericRead);
        try
        {
            var page = new MappedBuffer(pointer, Map(pointer, 0), bytes);
            DynamicUploadCreations++;
            return page;
        }
        catch { Release(pointer); throw; }
    }

    private long ReleaseMappedBuffers(List<MappedBuffer> pages)
    {
        long bytes = 0;
        foreach (var page in pages)
        {
            Release(page.Pointer);
            bytes += page.Bytes;
        }
        pages.Clear();
        _stagingBytes -= bytes;
        _mappedBytes -= bytes;
        return bytes;
    }

    private void CompleteUploadRecording(Frame frame)
    {
        if (frame.Dynamic is { } pool)
        {
            ReturnedUploadBytes += ReleaseMappedBuffers(pool.Available);
            // Only BeginRecording can reuse this list, after waiting for this slot's fence.
            (pool.Available, pool.Pending) = (pool.Pending, pool.Available);
        }

        if (!TrimUploadPages) return;
        int used = 0;
        for (int i = 0; i < frame.Uploads.Count; ++i)
        {
            var page = frame.Uploads[i];
            if (page.Offset != 0)
            {
                frame.Uploads[used++] = page;
                continue;
            }
            Release(page.Ptr);
            _stagingBytes -= page.Capacity;
            _mappedBytes -= page.Capacity;
            ReturnedUploadBytes += page.Capacity;
        }
        frame.Uploads.RemoveRange(used, frame.Uploads.Count - used);
    }
}
