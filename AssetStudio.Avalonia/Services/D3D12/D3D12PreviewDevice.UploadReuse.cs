using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly record struct MappedBuffer(nint Pointer, nint Map, long Bytes, int HeapType = 2);
    private sealed class DynamicPages
    {
        internal List<MappedBuffer> Available = [];
        internal List<MappedBuffer> Pending = [];
    }

    internal bool PoolDynamicBuffers { get; init; }
    internal bool TrimUploadPages { get; init; }
    internal bool UseGpuUploadHeap { get; init; }
    internal long DynamicUploadCreations { get; private set; }
    internal long DynamicUploadReuses { get; private set; }
    internal long ReturnedUploadBytes { get; private set; }
    internal long ArenaAllocations { get; private set; }
    internal long ArenaBytesUsed { get; private set; }
    internal long ArenaGrowthCount { get; private set; }

    private static long DynamicSizeClass(long bytes)
    {
        const long minGranularity = 65536;
        const long powerLimit = 1L << 20;
        if (bytes <= minGranularity) return minGranularity;
        if (bytes <= powerLimit)
        {
            long size = minGranularity;
            while (size < bytes) size <<= 1;
            return size;
        }
        return Align(bytes, (int)minGranularity);
    }

    private MappedBuffer AcquireDynamicPage(Resource resource, DynamicPages? pages)
    {
        long required = resource.Kind == PreviewBufferKind.Constant ? Align(resource.Size, 256) : resource.Size;
        long sizeClass = DynamicSizeClass(required);
        long maxReuseBytes = sizeClass <= long.MaxValue / 2 ? sizeClass * 2 : long.MaxValue;
        int heapType = resource.HeapType is 2 or 5
            ? resource.HeapType
            : (UseGpuUploadHeap && GpuUploadHeapSupported && !Hardware.Uma ? 5 : 2);
        if (pages != null)
        {
            var free = pages.Available;
            int bestIndex = -1;
            long bestBytes = long.MaxValue;
            for (int i = free.Count - 1; i >= 0; --i)
            {
                var candidate = free[i];
                if (candidate.HeapType != heapType || candidate.Bytes < required ||
                    candidate.Bytes > maxReuseBytes || candidate.Bytes >= bestBytes) continue;
                bestIndex = i;
                bestBytes = candidate.Bytes;
                if (candidate.Bytes == sizeClass) break;
            }
            if (bestIndex >= 0)
            {
                var page = free[bestIndex];
                free[bestIndex] = free[^1];
                free.RemoveAt(free.Count - 1);
                _stagingBytes -= page.Bytes;
                DynamicUploadReuses++;
                return page;
            }
        }

        long bytes = sizeClass;
        ResourceDesc pageDesc = resource.Desc;
        pageDesc.Width = checked((ulong)bytes);
        nint pointer = Committed(pageDesc, heapType, GenericRead);
        try
        {
            var page = new MappedBuffer(pointer, Map(pointer, 0), bytes, heapType);
            _mappedBytes += bytes;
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
            // Only leftover Available pages from earlier completed submissions are GPU-idle.
            // Release them before appending newly retired in-flight Pending pages.
            if (TrimUploadPages && pool.Available.Count > 0)
                ReturnedUploadBytes += ReleaseMappedBuffers(pool.Available);
            if (pool.Pending.Count > 0)
            {
                pool.Available.AddRange(pool.Pending);
                pool.Pending.Clear();
            }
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
