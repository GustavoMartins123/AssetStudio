using System;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal static class OpenGlBudget
{
    // NVX reports adapter-wide availability and a cumulative eviction count.
    // Neither measures the live resources owned by this preview.
    internal static GpuMemoryBudgetInfo FromNvx(string backend, string adapter, long luid,
        GpuMemoryArchitecture architecture, DateTimeOffset now, long trackedBytes,
        int dedicatedKb, int totalAvailableKb, int currentAvailableKb)
    {
        long dedicatedBytes = Math.Max(0, dedicatedKb) * 1024L;
        long totalBytes = Math.Max(0, totalAvailableKb) * 1024L;
        long availableBytes = Math.Max(0, currentAvailableKb) * 1024L;
        bool unified = architecture == GpuMemoryArchitecture.UnifiedMemory;
        long capacity = unified || dedicatedBytes == 0 ? Math.Max(totalBytes, dedicatedBytes) : dedicatedBytes;
        long usableBytes = Math.Min(capacity, OpenGlMemoryMath.SaturatingAdd(availableBytes, trackedBytes));
        long sharedBytes = unified ? capacity : Math.Max(0, totalBytes - dedicatedBytes);
        return new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.OpenGL, BackendName: backend, AdapterName: adapter,
            AdapterLuid: luid, Architecture: architecture, BudgetQuerySupported: usableBytes > 0,
            BudgetSource: "GL_NVX_gpu_memory_info (global free + tracked)",
            LocalBudgetBytes: usableBytes, LocalUsageBytes: trackedBytes,
            DedicatedVideoMemoryBytes: dedicatedBytes,
            NonLocalBudgetBytes: unified ? 0 : sharedBytes, NonLocalUsageBytes: 0,
            SharedSystemMemoryBytes: sharedBytes, SystemRamOverlapBytes: 0, CapturedUtc: now);
    }
}
