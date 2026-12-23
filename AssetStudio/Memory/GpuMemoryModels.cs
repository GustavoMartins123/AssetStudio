#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio
{
    public enum GpuMemoryCategory
    {
        Textures = 0,
        VertexBuffers = 1,
        IndexBuffers = 2,
        UniformBuffers = 3,
        ConstantBuffers = 4,
        StorageBuffers = 5,
        StagingBuffers = 6,
        RenderTargets = 7,
        DepthBuffers = 8,
        ShadowMaps = 9,
        ReflectionResources = 10,
        TemporalHistoryBuffers = 11,
        ComputeResources = 12,
        PipelineCaches = 13,
        SharedResources = 14
    }

    public static class GpuMemoryCategoryInfo
    {
        public const int Count = 15;

        public static ReadOnlySpan<GpuMemoryCategory> All =>
        [
            GpuMemoryCategory.Textures,
            GpuMemoryCategory.VertexBuffers,
            GpuMemoryCategory.IndexBuffers,
            GpuMemoryCategory.UniformBuffers,
            GpuMemoryCategory.ConstantBuffers,
            GpuMemoryCategory.StorageBuffers,
            GpuMemoryCategory.StagingBuffers,
            GpuMemoryCategory.RenderTargets,
            GpuMemoryCategory.DepthBuffers,
            GpuMemoryCategory.ShadowMaps,
            GpuMemoryCategory.ReflectionResources,
            GpuMemoryCategory.TemporalHistoryBuffers,
            GpuMemoryCategory.ComputeResources,
            GpuMemoryCategory.PipelineCaches,
            GpuMemoryCategory.SharedResources
        ];

        public static bool IsValid(GpuMemoryCategory category) =>
            (uint)category < Count;

        public static string GetDisplayName(GpuMemoryCategory category) => category switch
        {
            GpuMemoryCategory.Textures => "Textures",
            GpuMemoryCategory.VertexBuffers => "Vertex Buffers",
            GpuMemoryCategory.IndexBuffers => "Index Buffers",
            GpuMemoryCategory.UniformBuffers => "Uniform Buffers",
            GpuMemoryCategory.ConstantBuffers => "Constant Buffers",
            GpuMemoryCategory.StorageBuffers => "Storage Buffers",
            GpuMemoryCategory.StagingBuffers => "Staging Buffers",
            GpuMemoryCategory.RenderTargets => "Render Targets",
            GpuMemoryCategory.DepthBuffers => "Depth Buffers",
            GpuMemoryCategory.ShadowMaps => "Shadow Maps",
            GpuMemoryCategory.ReflectionResources => "Reflection Resources",
            GpuMemoryCategory.TemporalHistoryBuffers => "Temporal History Buffers",
            GpuMemoryCategory.ComputeResources => "Compute Resources",
            GpuMemoryCategory.PipelineCaches => "Pipeline Caches",
            GpuMemoryCategory.SharedResources => "Shared Resources",
            _ => category.ToString()
        };
    }

    public enum GpuMemoryArchitecture
    {
        Unknown = 0,
        Discrete = 1,
        UnifiedMemory = 2,
        Software = 3
    }

    public enum GpuBackendKind
    {
        Unknown = 0,
        Direct3D11 = 1,
        Vulkan = 2,
        OpenGL = 3,
        Direct3D12 = 4,
        Metal = 5
    }

    public enum GpuMemoryTrimLevel
    {
        Idle = 0,
        Moderate = 1,
        Aggressive = 2,
        EmergencyOom = 3
    }

    public enum GpuAllocationFailureKind
    {
        None = 0,
        OutOfDeviceMemory = 1,
        OutOfHostMemory = 2,
        FragmentedPool = 3,
        DeviceRemoved = 4
    }

    public sealed class GpuMemoryAllocationException : InvalidOperationException
    {
        public GpuMemoryAllocationException(
            string message,
            GpuAllocationFailureKind failureKind,
            string backendName,
            long requestedBytes = 0,
            int nativeErrorCode = 0,
            bool recoveryAttempted = false,
            Exception? innerException = null)
            : base(message, innerException)
        {
            FailureKind = failureKind;
            BackendName = string.IsNullOrWhiteSpace(backendName) ? "Unknown" : backendName;
            RequestedBytes = Math.Max(0L, requestedBytes);
            NativeErrorCode = nativeErrorCode;
            RecoveryAttempted = recoveryAttempted;
        }

        public GpuAllocationFailureKind FailureKind { get; }
        public string BackendName { get; }
        public long RequestedBytes { get; }
        public int NativeErrorCode { get; }
        public bool RecoveryAttempted { get; }
    }

    public readonly record struct GpuMemoryCategoryBreakdown(
        long TexturesBytes = 0,
        long VertexBuffersBytes = 0,
        long IndexBuffersBytes = 0,
        long UniformBuffersBytes = 0,
        long ConstantBuffersBytes = 0,
        long StorageBuffersBytes = 0,
        long StagingBuffersBytes = 0,
        long RenderTargetsBytes = 0,
        long DepthBuffersBytes = 0,
        long ShadowMapsBytes = 0,
        long ReflectionResourcesBytes = 0,
        long TemporalHistoryBuffersBytes = 0,
        long ComputeResourcesBytes = 0,
        long PipelineCachesBytes = 0,
        long SharedResourcesBytes = 0,
        long PersistentlyMappedBytes = 0,
        long ManagedBufferBytes = 0,
        long DeferredRetirementBytes = 0,
        long PooledIdleBytes = 0,
        long ComputeTextureBytes = 0)
    {
        public long ComputeBufferBytes
        {
            get
            {
                long total = Math.Max(0L, ComputeResourcesBytes);
                long texturePart = Math.Clamp(ComputeTextureBytes, 0L, total);
                return total - texturePart;
            }
        }

        public long LogicalBufferGroupBytes
        {
            get
            {
                long total = 0L;
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, VertexBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, IndexBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, UniformBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ConstantBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, StorageBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, ComputeBufferBytes);
                return total;
            }
        }

        public long LogicalTextureGroupBytes
        {
            get
            {
                long computeTexturePart = Math.Clamp(ComputeTextureBytes, 0L, Math.Max(0L, ComputeResourcesBytes));
                long total = 0L;
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, TexturesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, RenderTargetsBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, DepthBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ShadowMapsBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ReflectionResourcesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, TemporalHistoryBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, SharedResourcesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, computeTexturePart);
                return total;
            }
        }

        public long TotalTrackedDeviceBytes
        {
            get
            {
                long total = 0L;
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, TexturesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, VertexBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, IndexBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, UniformBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ConstantBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, StorageBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, StagingBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, RenderTargetsBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, DepthBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ShadowMapsBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ReflectionResourcesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, TemporalHistoryBuffersBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, ComputeResourcesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, PipelineCachesBytes));
                total = GpuMemoryMath.SaturatingAdd(total, Math.Max(0L, SharedResourcesBytes));
                return total;
            }
        }

        public long GetBytes(GpuMemoryCategory category) => category switch
        {
            GpuMemoryCategory.Textures => TexturesBytes,
            GpuMemoryCategory.VertexBuffers => VertexBuffersBytes,
            GpuMemoryCategory.IndexBuffers => IndexBuffersBytes,
            GpuMemoryCategory.UniformBuffers => UniformBuffersBytes,
            GpuMemoryCategory.ConstantBuffers => ConstantBuffersBytes,
            GpuMemoryCategory.StorageBuffers => StorageBuffersBytes,
            GpuMemoryCategory.StagingBuffers => StagingBuffersBytes,
            GpuMemoryCategory.RenderTargets => RenderTargetsBytes,
            GpuMemoryCategory.DepthBuffers => DepthBuffersBytes,
            GpuMemoryCategory.ShadowMaps => ShadowMapsBytes,
            GpuMemoryCategory.ReflectionResources => ReflectionResourcesBytes,
            GpuMemoryCategory.TemporalHistoryBuffers => TemporalHistoryBuffersBytes,
            GpuMemoryCategory.ComputeResources => ComputeResourcesBytes,
            GpuMemoryCategory.PipelineCaches => PipelineCachesBytes,
            GpuMemoryCategory.SharedResources => SharedResourcesBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.")
        };

        public GpuMemoryCategoryBreakdown WithCategoryDelta(GpuMemoryCategory category, long deltaBytes) => category switch
        {
            GpuMemoryCategory.Textures => this with { TexturesBytes = GpuMemoryMath.SaturatingAddClamped(TexturesBytes, deltaBytes) },
            GpuMemoryCategory.VertexBuffers => this with { VertexBuffersBytes = GpuMemoryMath.SaturatingAddClamped(VertexBuffersBytes, deltaBytes) },
            GpuMemoryCategory.IndexBuffers => this with { IndexBuffersBytes = GpuMemoryMath.SaturatingAddClamped(IndexBuffersBytes, deltaBytes) },
            GpuMemoryCategory.UniformBuffers => this with { UniformBuffersBytes = GpuMemoryMath.SaturatingAddClamped(UniformBuffersBytes, deltaBytes) },
            GpuMemoryCategory.ConstantBuffers => this with { ConstantBuffersBytes = GpuMemoryMath.SaturatingAddClamped(ConstantBuffersBytes, deltaBytes) },
            GpuMemoryCategory.StorageBuffers => this with { StorageBuffersBytes = GpuMemoryMath.SaturatingAddClamped(StorageBuffersBytes, deltaBytes) },
            GpuMemoryCategory.StagingBuffers => this with { StagingBuffersBytes = GpuMemoryMath.SaturatingAddClamped(StagingBuffersBytes, deltaBytes) },
            GpuMemoryCategory.RenderTargets => this with { RenderTargetsBytes = GpuMemoryMath.SaturatingAddClamped(RenderTargetsBytes, deltaBytes) },
            GpuMemoryCategory.DepthBuffers => this with { DepthBuffersBytes = GpuMemoryMath.SaturatingAddClamped(DepthBuffersBytes, deltaBytes) },
            GpuMemoryCategory.ShadowMaps => this with { ShadowMapsBytes = GpuMemoryMath.SaturatingAddClamped(ShadowMapsBytes, deltaBytes) },
            GpuMemoryCategory.ReflectionResources => this with { ReflectionResourcesBytes = GpuMemoryMath.SaturatingAddClamped(ReflectionResourcesBytes, deltaBytes) },
            GpuMemoryCategory.TemporalHistoryBuffers => this with { TemporalHistoryBuffersBytes = GpuMemoryMath.SaturatingAddClamped(TemporalHistoryBuffersBytes, deltaBytes) },
            GpuMemoryCategory.ComputeResources => this with { ComputeResourcesBytes = GpuMemoryMath.SaturatingAddClamped(ComputeResourcesBytes, deltaBytes) },
            GpuMemoryCategory.PipelineCaches => this with { PipelineCachesBytes = GpuMemoryMath.SaturatingAddClamped(PipelineCachesBytes, deltaBytes) },
            GpuMemoryCategory.SharedResources => this with { SharedResourcesBytes = GpuMemoryMath.SaturatingAddClamped(SharedResourcesBytes, deltaBytes) },
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.")
        };

        public GpuMemoryCategoryBreakdown WithCategoryBytes(GpuMemoryCategory category, long bytes)
        {
            long clamped = Math.Max(0L, bytes);
            return category switch
            {
                GpuMemoryCategory.Textures => this with { TexturesBytes = clamped },
                GpuMemoryCategory.VertexBuffers => this with { VertexBuffersBytes = clamped },
                GpuMemoryCategory.IndexBuffers => this with { IndexBuffersBytes = clamped },
                GpuMemoryCategory.UniformBuffers => this with { UniformBuffersBytes = clamped },
                GpuMemoryCategory.ConstantBuffers => this with { ConstantBuffersBytes = clamped },
                GpuMemoryCategory.StorageBuffers => this with { StorageBuffersBytes = clamped },
                GpuMemoryCategory.StagingBuffers => this with { StagingBuffersBytes = clamped },
                GpuMemoryCategory.RenderTargets => this with { RenderTargetsBytes = clamped },
                GpuMemoryCategory.DepthBuffers => this with { DepthBuffersBytes = clamped },
                GpuMemoryCategory.ShadowMaps => this with { ShadowMapsBytes = clamped },
                GpuMemoryCategory.ReflectionResources => this with { ReflectionResourcesBytes = clamped },
                GpuMemoryCategory.TemporalHistoryBuffers => this with { TemporalHistoryBuffersBytes = clamped },
                GpuMemoryCategory.ComputeResources => this with { ComputeResourcesBytes = clamped },
                GpuMemoryCategory.PipelineCaches => this with { PipelineCachesBytes = clamped },
                GpuMemoryCategory.SharedResources => this with { SharedResourcesBytes = clamped },
                _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.")
            };
        }

        public GpuMemoryCategoryBreakdown Combine(in GpuMemoryCategoryBreakdown other) => new(
            TexturesBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, TexturesBytes), Math.Max(0L, other.TexturesBytes)),
            VertexBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, VertexBuffersBytes), Math.Max(0L, other.VertexBuffersBytes)),
            IndexBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, IndexBuffersBytes), Math.Max(0L, other.IndexBuffersBytes)),
            UniformBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, UniformBuffersBytes), Math.Max(0L, other.UniformBuffersBytes)),
            ConstantBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ConstantBuffersBytes), Math.Max(0L, other.ConstantBuffersBytes)),
            StorageBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, StorageBuffersBytes), Math.Max(0L, other.StorageBuffersBytes)),
            StagingBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, StagingBuffersBytes), Math.Max(0L, other.StagingBuffersBytes)),
            RenderTargetsBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, RenderTargetsBytes), Math.Max(0L, other.RenderTargetsBytes)),
            DepthBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, DepthBuffersBytes), Math.Max(0L, other.DepthBuffersBytes)),
            ShadowMapsBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ShadowMapsBytes), Math.Max(0L, other.ShadowMapsBytes)),
            ReflectionResourcesBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ReflectionResourcesBytes), Math.Max(0L, other.ReflectionResourcesBytes)),
            TemporalHistoryBuffersBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, TemporalHistoryBuffersBytes), Math.Max(0L, other.TemporalHistoryBuffersBytes)),
            ComputeResourcesBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ComputeResourcesBytes), Math.Max(0L, other.ComputeResourcesBytes)),
            PipelineCachesBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, PipelineCachesBytes), Math.Max(0L, other.PipelineCachesBytes)),
            SharedResourcesBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, SharedResourcesBytes), Math.Max(0L, other.SharedResourcesBytes)),
            PersistentlyMappedBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, PersistentlyMappedBytes), Math.Max(0L, other.PersistentlyMappedBytes)),
            ManagedBufferBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ManagedBufferBytes), Math.Max(0L, other.ManagedBufferBytes)),
            DeferredRetirementBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, DeferredRetirementBytes), Math.Max(0L, other.DeferredRetirementBytes)),
            PooledIdleBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, PooledIdleBytes), Math.Max(0L, other.PooledIdleBytes)),
            ComputeTextureBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ComputeTextureBytes), Math.Max(0L, other.ComputeTextureBytes)));

        public static GpuMemoryCategoryBreakdown operator +(GpuMemoryCategoryBreakdown left, GpuMemoryCategoryBreakdown right) =>
            left.Combine(in right);
    }

    public readonly record struct GpuMemoryBudgetInfo(
        GpuBackendKind BackendKind,
        string BackendName,
        string AdapterName,
        long AdapterLuid,
        GpuMemoryArchitecture Architecture,
        bool BudgetQuerySupported,
        string BudgetSource,
        long LocalBudgetBytes,
        long LocalUsageBytes,
        long DedicatedVideoMemoryBytes,
        long NonLocalBudgetBytes,
        long NonLocalUsageBytes,
        long SharedSystemMemoryBytes,
        long SystemRamOverlapBytes,
        DateTimeOffset CapturedUtc)
    {
        public bool IsUnifiedMemory => Architecture == GpuMemoryArchitecture.UnifiedMemory;

        public long EffectiveBudgetBytes
        {
            get
            {
                if (LocalBudgetBytes > 0L)
                {
                    return LocalBudgetBytes;
                }

                if (IsUnifiedMemory)
                {
                    if (SharedSystemMemoryBytes > 0L)
                    {
                        return SharedSystemMemoryBytes;
                    }

                    if (DedicatedVideoMemoryBytes > 0L)
                    {
                        return DedicatedVideoMemoryBytes;
                    }

                    return Math.Max(0L, NonLocalBudgetBytes);
                }

                if (DedicatedVideoMemoryBytes > 0L)
                {
                    return DedicatedVideoMemoryBytes;
                }

                return NonLocalBudgetBytes > 0L
                    ? NonLocalBudgetBytes
                    : Math.Max(0L, SharedSystemMemoryBytes);
            }
        }

        public long EffectiveUsageBytes
        {
            get
            {
                long local = Math.Max(0L, LocalUsageBytes);
                long nonLocal = Math.Max(0L, NonLocalUsageBytes);
                if (IsUnifiedMemory)
                {
                    long peak = Math.Max(local, nonLocal);
                    if (SystemRamOverlapBytes <= 0L)
                    {
                        return peak;
                    }

                    long combined = GpuMemoryMath.SaturatingAdd(local, nonLocal);
                    long deduped = Math.Max(0L, combined - SystemRamOverlapBytes);
                    return Math.Max(peak, deduped);
                }

                return local > 0L ? local : nonLocal;
            }
        }

        public double UtilizationRatio =>
            EffectiveBudgetBytes > 0L
                ? Math.Max(0.0, (double)EffectiveUsageBytes / EffectiveBudgetBytes)
                : 0.0;

        public static GpuMemoryBudgetInfo Unavailable(
            string backendName,
            GpuBackendKind kind,
            DateTimeOffset? capturedUtc = null) =>
            new(
                BackendKind: kind,
                BackendName: string.IsNullOrWhiteSpace(backendName) ? kind.ToString() : backendName,
                AdapterName: string.Empty,
                AdapterLuid: 0L,
                Architecture: GpuMemoryArchitecture.Unknown,
                BudgetQuerySupported: false,
                BudgetSource: "Unavailable",
                LocalBudgetBytes: 0L,
                LocalUsageBytes: 0L,
                DedicatedVideoMemoryBytes: 0L,
                NonLocalBudgetBytes: 0L,
                NonLocalUsageBytes: 0L,
                SharedSystemMemoryBytes: 0L,
                SystemRamOverlapBytes: 0L,
                CapturedUtc: capturedUtc ?? DateTimeOffset.UtcNow);
    }

    public readonly record struct GpuFragmentationMetrics(
        long AllocatedDeviceBytes,
        long SuballocatedUsedBytes,
        long FreeBytes,
        long LargestFreeSpanBytes,
        int FreeSpanCount,
        int SlabCount,
        int DedicatedAllocationCount,
        long DedicatedBytes)
    {
        public double FragmentationRatio
        {
            get
            {
                if (FreeBytes <= 0L)
                {
                    return 0.0;
                }

                long largest = Math.Clamp(LargestFreeSpanBytes, 0L, FreeBytes);
                return Math.Clamp(1.0 - (double)largest / FreeBytes, 0.0, 1.0);
            }
        }

        public GpuFragmentationMetrics Combine(in GpuFragmentationMetrics other) => new(
            AllocatedDeviceBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, AllocatedDeviceBytes), Math.Max(0L, other.AllocatedDeviceBytes)),
            SuballocatedUsedBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, SuballocatedUsedBytes), Math.Max(0L, other.SuballocatedUsedBytes)),
            FreeBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, FreeBytes), Math.Max(0L, other.FreeBytes)),
            LargestFreeSpanBytes: Math.Max(Math.Max(0L, LargestFreeSpanBytes), Math.Max(0L, other.LargestFreeSpanBytes)),
            FreeSpanCount: GpuMemoryMath.SaturatingAddInt(Math.Max(0, FreeSpanCount), Math.Max(0, other.FreeSpanCount)),
            SlabCount: GpuMemoryMath.SaturatingAddInt(Math.Max(0, SlabCount), Math.Max(0, other.SlabCount)),
            DedicatedAllocationCount: GpuMemoryMath.SaturatingAddInt(Math.Max(0, DedicatedAllocationCount), Math.Max(0, other.DedicatedAllocationCount)),
            DedicatedBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, DedicatedBytes), Math.Max(0L, other.DedicatedBytes)));

        public static GpuFragmentationMetrics operator +(GpuFragmentationMetrics left, GpuFragmentationMetrics right) =>
            left.Combine(in right);
    }

    public readonly record struct GpuMemoryTrimResult(
        long ReclaimedBytes,
        int ReleasedResources,
        int ReclaimedSlabs,
        int DrainedRetiredResources,
        bool TrimmedDriverMemory)
    {
        public GpuMemoryTrimResult Combine(in GpuMemoryTrimResult other) => new(
            ReclaimedBytes: GpuMemoryMath.SaturatingAdd(Math.Max(0L, ReclaimedBytes), Math.Max(0L, other.ReclaimedBytes)),
            ReleasedResources: GpuMemoryMath.SaturatingAddInt(Math.Max(0, ReleasedResources), Math.Max(0, other.ReleasedResources)),
            ReclaimedSlabs: GpuMemoryMath.SaturatingAddInt(Math.Max(0, ReclaimedSlabs), Math.Max(0, other.ReclaimedSlabs)),
            DrainedRetiredResources: GpuMemoryMath.SaturatingAddInt(Math.Max(0, DrainedRetiredResources), Math.Max(0, other.DrainedRetiredResources)),
            TrimmedDriverMemory: TrimmedDriverMemory || other.TrimmedDriverMemory);

        public static GpuMemoryTrimResult operator +(GpuMemoryTrimResult left, GpuMemoryTrimResult right) =>
            left.Combine(in right);
    }

    public sealed record GpuDeviceMemorySnapshot(
        string DeviceId,
        GpuMemoryBudgetInfo Budget,
        GpuMemoryCategoryBreakdown Categories,
        GpuFragmentationMetrics Fragmentation,
        DateTimeOffset CapturedUtc);

    public sealed record GpuAggregatedMemoryReport(
        long? EffectiveBudgetBytes,
        long? EffectiveUsageBytes,
        bool AnyUnifiedMemory,
        long DedicatedBudgetBytes,
        long DedicatedUsageBytes,
        long SharedHostUsageBytes,
        long UmaOverlapAvoidedBytes,
        GpuMemoryCategoryBreakdown Categories,
        IReadOnlyList<GpuDeviceMemorySnapshot> Devices,
        DateTimeOffset CapturedUtc);

    public readonly record struct GpuBufferGrowthPolicy
    {
        private const long LargeAllocationThresholdBytes = 1024L * 1024L;

        public static long ComputeBucketedCapacity(
            long requestedBytes,
            long currentCapacity,
            long minAlignment = 256L)
        {
            if (requestedBytes <= 0L)
            {
                return 0L;
            }

            long alignment = Math.Max(1L, minAlignment);
            if (currentCapacity >= requestedBytes)
            {
                return currentCapacity;
            }

            long alignedRequest = GpuMemoryMath.AlignUp(requestedBytes, alignment);
            long candidate;
            if (alignedRequest < LargeAllocationThresholdBytes)
            {
                long nextPow2 = GpuMemoryMath.RoundUpPowerOfTwo(alignedRequest);
                long grownSmall = currentCapacity > 0L
                    ? GpuMemoryMath.SaturatingAdd(currentCapacity, Math.Max(currentCapacity / 2L, alignment))
                    : 0L;
                candidate = Math.Max(nextPow2, grownSmall);
            }
            else
            {
                long grownLarge = currentCapacity > 0L
                    ? GpuMemoryMath.SaturatingAdd(currentCapacity, Math.Max(currentCapacity / 2L, alignment))
                    : alignedRequest;
                candidate = Math.Max(alignedRequest, grownLarge);
            }

            return GpuMemoryMath.AlignUp(candidate, alignment);
        }

        public static bool ShouldShrinkOversized(
            long currentCapacity,
            long peakRecentUsedBytes,
            int consecutiveUndersizedFrames,
            int hysteresisFrames = 30)
        {
            if (currentCapacity <= 0L || consecutiveUndersizedFrames < Math.Max(1, hysteresisFrames))
            {
                return false;
            }

            long sanitizedPeak = Math.Max(0L, peakRecentUsedBytes);
            return sanitizedPeak <= currentCapacity / 4L;
        }

        public static long ComputeShrunkCapacity(
            long currentCapacity,
            long peakRecentUsedBytes,
            long minAlignment = 256L)
        {
            if (currentCapacity <= 0L)
            {
                return 0L;
            }

            long alignment = Math.Max(1L, minAlignment);
            long sanitizedPeak = Math.Max(0L, peakRecentUsedBytes);
            long target = Math.Max(GpuMemoryMath.SaturatingAdd(sanitizedPeak, sanitizedPeak), alignment);
            long bucketed = ComputeBucketedCapacity(target, currentCapacity: 0L, minAlignment: alignment);
            return Math.Min(currentCapacity, bucketed);
        }
    }

    public static class GpuMemoryMath
    {
        public static long SaturatingAdd(long a, long b)
        {
            if (b <= 0L)
            {
                return a;
            }

            return a > long.MaxValue - b ? long.MaxValue : a + b;
        }

        public static long SaturatingAddClamped(long current, long delta)
        {
            long safeCurrent = Math.Max(0L, current);
            if (delta >= 0L)
            {
                return SaturatingAdd(safeCurrent, delta);
            }

            if (delta == long.MinValue)
            {
                return 0L;
            }

            long magnitude = -delta;
            return safeCurrent > magnitude ? safeCurrent - magnitude : 0L;
        }

        public static int SaturatingAddInt(int a, int b)
        {
            if (b <= 0)
            {
                return a;
            }

            return a > int.MaxValue - b ? int.MaxValue : a + b;
        }

        public static long AlignUp(long value, long alignment)
        {
            if (value <= 0L)
            {
                return 0L;
            }

            long align = Math.Max(1L, alignment);
            long remainder = value % align;
            if (remainder == 0L)
            {
                return value;
            }

            long padding = align - remainder;
            return SaturatingAdd(value, padding);
        }

        public static long RoundUpPowerOfTwo(long value)
        {
            if (value <= 1L)
            {
                return Math.Max(0L, value);
            }

            ulong u = (ulong)(value - 1L);
            u |= u >> 1;
            u |= u >> 2;
            u |= u >> 4;
            u |= u >> 8;
            u |= u >> 16;
            u |= u >> 32;
            if (u >= (ulong)long.MaxValue)
            {
                return long.MaxValue;
            }

            return (long)(u + 1UL);
        }
    }
}
