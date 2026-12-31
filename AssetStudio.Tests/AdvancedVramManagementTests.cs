#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class AdvancedVramManagementTests(ITestOutputHelper output)
{
    [Fact]
    public void LavapipeHostUsageDoesNotConsumeTheReportedFreeRamTwice()
    {
        var host = new VulkanHeapBudgetSnapshot(0, 32, 29, 3, true, true, true);
        var process = host.AccountForLavapipeHostMemory(true, 2);
        Assert.Equal(2UL, process.Usage);
        Assert.Equal(5UL, process.Budget);
        Assert.Equal(3UL, process.AvailableBytes);
        Assert.Equal(0UL, (host with { Usage = 32, Budget = 0 }).AccountForLavapipeHostMemory(true, 2).AvailableBytes);
        Assert.Equal(1UL, host.AccountForLavapipeHostMemory(true, 31).AvailableBytes);
        Assert.Equal(host, host.AccountForLavapipeHostMemory(false, 2));
        var ordinary = host with { Budget = 28 };
        Assert.Equal(ordinary, ordinary.AccountForLavapipeHostMemory(true, 2));
    }

    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class StubSystemMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public StubSystemMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public long TotalPhysicalMemoryBytes { get; set; } = 32L * GiB;
        public long AvailablePhysicalMemoryBytes { get; set; } = 20L * GiB;
        public long EffectiveProcessMemoryLimitBytes { get; set; } = 32L * GiB;
        public double SystemMemoryLoadPercent { get; set; } = 40.0;
        public long ProcessWorkingSetBytes { get; set; } = 512L * MiB;
        public long OtherApplicationsMemoryBytes { get; set; } = 4L * GiB;
        public long? AvailableTempDiskBytes { get; set; } = 10L * GiB;
        public long? GpuBudgetBytes { get; set; }
        public long? GpuUsageBytes { get; set; }
        public bool GpuUsesUnifiedMemory { get; set; }
        public long GpuDedicatedBudgetBytes { get; set; }
        public long GpuDedicatedUsageBytes { get; set; }
        public long GpuSharedHostUsageBytes { get; set; }
        public long GpuUmaOverlapBytes { get; set; }

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null) =>
            new(
                TotalPhysicalMemoryBytes: TotalPhysicalMemoryBytes,
                AvailablePhysicalMemoryBytes: AvailablePhysicalMemoryBytes,
                EffectiveProcessMemoryLimitBytes: EffectiveProcessMemoryLimitBytes,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: ProcessWorkingSetBytes,
                OtherApplicationsMemoryBytes: OtherApplicationsMemoryBytes,
                AvailableTempDiskBytes: AvailableTempDiskBytes,
                GpuBudgetBytes: GpuBudgetBytes,
                GpuUsageBytes: GpuUsageBytes,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow(),
                GpuUsesUnifiedMemory: GpuUsesUnifiedMemory,
                GpuDedicatedBudgetBytes: GpuDedicatedBudgetBytes,
                GpuDedicatedUsageBytes: GpuDedicatedUsageBytes,
                GpuSharedHostUsageBytes: GpuSharedHostUsageBytes,
                GpuDevices: null,
                GpuUmaOverlapBytes: GpuUmaOverlapBytes);
    }

    private sealed class MockBudgetPreviewDevice : IShaderPreviewDevice
    {
        public string BackendName { get; init; } = "MockGpu";
        public ShaderPreviewBackendKind BackendKind { get; init; } = ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; init; } = new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: true);
        public GpuMemoryBudgetInfo Budget { get; set; }
        public GpuMemoryCategoryBreakdown Categories { get; set; }
        public GpuFragmentationMetrics Fragmentation { get; set; }
        public GpuMemoryTrimResult TrimResult { get; set; }
        public int TrimCallCount { get; private set; }
        public GpuMemoryTrimLevel? LastTrimLevel { get; private set; }

        public IDisposable EnterContextScope() => NoOpDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => default;
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => default;
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => default;
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => default;
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => default;
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => default;
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => default;
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public GpuMemoryBudgetInfo QueryMemoryBudget() => Budget;
        public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics() => Categories;
        public PreviewMemoryMetrics CaptureMemoryMetrics() => Categories.ToPreviewMemoryMetrics();
        public GpuFragmentationMetrics QueryFragmentationMetrics() => Fragmentation;

        public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
        {
            TrimCallCount++;
            LastTrimLevel = level;
            return TrimResult;
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void DepthNormalsResizeCannotPublishOrLeakHalfAPair(int failingTarget)
    {
        using var device = new CountingRenderGraphDevice();
        var targets = new UrpDepthTargets();
        targets.Ensure(device, 1280, 720, true);
        var previous = targets.Normals;
        targets.Ensure(device, 1280, 720, true);
        Assert.Equal(2, device.CreatedTextures);

        var cause = new GpuMemoryAllocationException("injected", GpuAllocationFailureKind.OutOfDeviceMemory, "Vulkan", 4194304, -2);
        device.FailTexture = failingTarget + 2;
        device.Failure = cause;
        var failure = Assert.Throws<GpuMemoryAllocationException>(() => targets.Ensure(device, 1920, 1080, true));
        Assert.Same(cause, failure);
        Assert.Equal(failingTarget == 1 ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.R8Unorm,
            failure.Data["DepthNormals.Target"]);
        Assert.False(targets.Normals.IsValid);
        Assert.False(targets.Layers.IsValid);
        Assert.Equal(0, targets.Width);
        Assert.Equal(1 + failingTarget, device.DestroyedTextures);

        device.Failure = null;
        targets.Ensure(device, 1920, 1080, true);
        Assert.True(targets.Normals.IsValid && targets.Layers.IsValid);
        Assert.NotEqual(previous, targets.Normals);
        targets.Release(device);
        targets.Release(device);
        Assert.Equal(device.CreatedTextures, device.DestroyedTextures);
    }

    [Fact]
    public void DepthNormalsFailedLayerExtensionKeepsTheMatchingNormals()
    {
        using var device = new CountingRenderGraphDevice();
        var targets = new UrpDepthTargets();
        targets.Ensure(device, 2560, 1440, false);
        var existing = targets.Normals;
        device.FailTexture = 2;
        device.Failure = new GpuMemoryAllocationException("injected", GpuAllocationFailureKind.DeviceRemoved, "Vulkan", 0, -4);
        Assert.Throws<GpuMemoryAllocationException>(() => targets.Ensure(device, 2560, 1440, true));
        Assert.Equal(existing, targets.Normals);
        Assert.False(targets.Layers.IsValid);
        Assert.Equal(0, device.DestroyedTextures);
        device.Failure = null;
        targets.Ensure(device, 2560, 1440, true);
        Assert.Equal(existing, targets.Normals);
        Assert.True(targets.Layers.IsValid);
        targets.Release(device);
        Assert.Equal(2, device.DestroyedTextures);
    }

    private sealed class CountingRenderGraphDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;

        public string BackendName => "CountingRenderGraphMock";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: true);

        public int FailTexture { get; set; }
        public Exception? Failure { get; set; }
        public int CreatedTextures { get; private set; }
        public int DestroyedTextures { get; private set; }
        public int CreatedComputeBuffers { get; private set; }
        public int DestroyedComputeBuffers { get; private set; }
        public int CreatedIndirectBuffers { get; private set; }
        public int DestroyedIndirectBuffers { get; private set; }
        public int CreatedBuffers { get; private set; }
        public int DestroyedBuffers { get; private set; }
        public int CreatedAppendBuffers { get; private set; }
        public int DestroyedAppendBuffers { get; private set; }
        public int TextureTagCalls { get; private set; }
        public int BufferTagCalls { get; private set; }

        public int TotalCreates => CreatedTextures + CreatedComputeBuffers + CreatedIndirectBuffers + CreatedBuffers + CreatedAppendBuffers;

        public IDisposable EnterContextScope() => NoOpDisposable.Instance;

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            CreatedBuffers++;
            return new GpuBufferHandle(_nextId++);
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) => DestroyedBuffers++;

        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
        {
            CreatedComputeBuffers++;
            return new GpuComputeBufferHandle(_nextId++);
        }

        public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) => DestroyedComputeBuffers++;

        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
        {
            CreatedAppendBuffers++;
            return new GpuAppendBufferHandle(_nextId++);
        }

        public void DestroyAppendBuffer(GpuAppendBufferHandle buffer) => DestroyedAppendBuffers++;

        public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
        {
            CreatedIndirectBuffers++;
            return new GpuIndirectBufferHandle(_nextId++);
        }

        public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle) => DestroyedIndirectBuffers++;

        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            if (Failure != null && CreatedTextures + 1 == FailTexture) throw Failure;
            CreatedTextures++;
            return new GpuTextureHandle(_nextId++);
        }

        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) => DestroyedTextures++;
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category) => BufferTagCalls++;
        public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category) => TextureTagCalls++;
        public void Dispose() { }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    [Fact]
    public void AllGpuMemoryCategoriesAreEnumeratedAndPartitionWithoutOverlap()
    {
        var all = GpuMemoryCategoryInfo.All.ToArray();
        var enumValues = Enum.GetValues<GpuMemoryCategory>().OrderBy(static c => (int)c).ToArray();

        Assert.Equal(15, GpuMemoryCategoryInfo.Count);
        Assert.Equal(15, all.Length);
        Assert.Equal(enumValues, all.OrderBy(static c => (int)c).ToArray());
        Assert.False(GpuMemoryCategoryInfo.IsValid((GpuMemoryCategory)(-1)));
        Assert.False(GpuMemoryCategoryInfo.IsValid((GpuMemoryCategory)GpuMemoryCategoryInfo.Count));

        GpuMemoryCategoryBreakdown breakdown = default;
        for (int i = 0; i < all.Length; i++)
        {
            var category = all[i];
            Assert.True(GpuMemoryCategoryInfo.IsValid(category));
            Assert.False(string.IsNullOrWhiteSpace(GpuMemoryCategoryInfo.GetDisplayName(category)));
            breakdown = breakdown.WithCategoryBytes(category, (i + 1L) * 1000L);
        }

        const long computeTotal = ((int)GpuMemoryCategory.ComputeResources + 1L) * 1000L;
        const long computeTexPart = 3500L;
        breakdown = breakdown with { ComputeTextureBytes = computeTexPart };

        Assert.Equal(computeTotal - computeTexPart, breakdown.ComputeBufferBytes);
        Assert.Equal(
            breakdown.TotalTrackedDeviceBytes,
            breakdown.LogicalBufferGroupBytes
                + breakdown.LogicalTextureGroupBytes
                + breakdown.StagingBuffersBytes
                + breakdown.PipelineCachesBytes);

        var expectedTotal = Enumerable.Range(1, 15).Sum(static i => i * 1000L);
        Assert.Equal(expectedTotal, breakdown.TotalTrackedDeviceBytes);
        Assert.Equal(
            breakdown.LogicalBufferGroupBytes,
            breakdown.VertexBuffersBytes
                + breakdown.IndexBuffersBytes
                + breakdown.UniformBuffersBytes
                + breakdown.ConstantBuffersBytes
                + breakdown.StorageBuffersBytes
                + breakdown.ComputeBufferBytes);
        Assert.Equal(
            breakdown.LogicalTextureGroupBytes,
            breakdown.TexturesBytes
                + breakdown.RenderTargetsBytes
                + breakdown.DepthBuffersBytes
                + breakdown.ShadowMapsBytes
                + breakdown.ReflectionResourcesBytes
                + breakdown.TemporalHistoryBuffersBytes
                + breakdown.SharedResourcesBytes
                + computeTexPart);
    }

    [Fact]
    public void CategoryBreakdownHandlesDeltasOverridesCombineAndInvalidCategories()
    {
        var first = default(GpuMemoryCategoryBreakdown)
            .WithCategoryDelta(GpuMemoryCategory.UniformBuffers, 2048L)
            .WithCategoryDelta(GpuMemoryCategory.ShadowMaps, 4096L)
            .WithCategoryDelta(GpuMemoryCategory.ShadowMaps, -5000L)
            .WithCategoryBytes(GpuMemoryCategory.ReflectionResources, -123L)
            .WithCategoryBytes(GpuMemoryCategory.PipelineCaches, 8192L);

        Assert.Equal(2048L, first.GetBytes(GpuMemoryCategory.UniformBuffers));
        Assert.Equal(0L, first.GetBytes(GpuMemoryCategory.ShadowMaps));
        Assert.Equal(0L, first.GetBytes(GpuMemoryCategory.ReflectionResources));
        Assert.Equal(8192L, first.GetBytes(GpuMemoryCategory.PipelineCaches));

        var second = new GpuMemoryCategoryBreakdown(
            UniformBuffersBytes: 1024L,
            TemporalHistoryBuffersBytes: 3072L,
            ComputeResourcesBytes: 4096L,
            ComputeTextureBytes: 1024L,
            StagingBuffersBytes: 512L,
            PersistentlyMappedBytes: 256L,
            ManagedBufferBytes: 128L,
            DeferredRetirementBytes: 64L,
            PooledIdleBytes: 32L);

        var combined = first + second;
        Assert.Equal(combined, first.Combine(in second));
        Assert.Equal(3072L, combined.UniformBuffersBytes);
        Assert.Equal(3072L, combined.TemporalHistoryBuffersBytes);
        Assert.Equal(4096L, combined.ComputeResourcesBytes);
        Assert.Equal(1024L, combined.ComputeTextureBytes);
        Assert.Equal(3072L, combined.ComputeBufferBytes);
        Assert.Equal(8192L, combined.PipelineCachesBytes);
        Assert.Equal(512L, combined.StagingBuffersBytes);
        Assert.Equal(256L, combined.PersistentlyMappedBytes);
        Assert.Equal(128L, combined.ManagedBufferBytes);
        Assert.Equal(64L, combined.DeferredRetirementBytes);
        Assert.Equal(32L, combined.PooledIdleBytes);

        var invalid = (GpuMemoryCategory)99;
        Assert.Throws<ArgumentOutOfRangeException>(() => first.GetBytes(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => first.WithCategoryDelta(invalid, 1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => first.WithCategoryBytes(invalid, 1L));
    }

    [Theory]
    [InlineData(-50L, 100L, 100L)]
    [InlineData(-50L, -10L, 0L)]
    [InlineData(500L, long.MinValue, 0L)]
    [InlineData(long.MaxValue - 5L, 100L, long.MaxValue)]
    [InlineData(100L, -250L, 0L)]
    [InlineData(100L, -40L, 60L)]
    [InlineData(0L, long.MaxValue, long.MaxValue)]
    public void SaturatingAddClampedHandlesBoundaryValues(long current, long delta, long expected)
    {
        Assert.Equal(expected, GpuMemoryMath.SaturatingAddClamped(current, delta));
    }

    [Fact]
    public void GpuMemoryMathAndBufferGrowthPolicyApplyBucketedGrowthAndHysteresisShrink()
    {
        Assert.Equal(long.MaxValue, GpuMemoryMath.SaturatingAdd(long.MaxValue - 1L, 10L));
        Assert.Equal(int.MaxValue, GpuMemoryMath.SaturatingAddInt(int.MaxValue - 1, 10));
        Assert.Equal(0L, GpuMemoryMath.AlignUp(0L, 256L));
        Assert.Equal(512L, GpuMemoryMath.AlignUp(257L, 256L));
        Assert.Equal(0L, GpuMemoryMath.RoundUpPowerOfTwo(0L));
        Assert.Equal(1L, GpuMemoryMath.RoundUpPowerOfTwo(1L));
        Assert.Equal(512L, GpuMemoryMath.RoundUpPowerOfTwo(257L));
        Assert.Equal(long.MaxValue, GpuMemoryMath.RoundUpPowerOfTwo(long.MaxValue - 1L));

        Assert.Equal(0L, GpuBufferGrowthPolicy.ComputeBucketedCapacity(0L, 512L));
        Assert.Equal(1024L, GpuBufferGrowthPolicy.ComputeBucketedCapacity(800L, 1024L));
        Assert.Equal(512L, GpuBufferGrowthPolicy.ComputeBucketedCapacity(260L, 256L, 256L));
        Assert.Equal(2048L, GpuBufferGrowthPolicy.ComputeBucketedCapacity(1025L, 1024L, 256L));
        Assert.Equal(3L * MiB, GpuBufferGrowthPolicy.ComputeBucketedCapacity(2L * MiB + 1L, 2L * MiB, 256L));

        long largeInitial = GpuBufferGrowthPolicy.ComputeBucketedCapacity(2L * MiB + 17L, 0L, 256L);
        Assert.Equal(0L, largeInitial % 256L);
        Assert.True(largeInitial >= 2L * MiB + 17L);
        long largeGrown = GpuBufferGrowthPolicy.ComputeBucketedCapacity(largeInitial + 1L, largeInitial, 256L);
        Assert.True(largeGrown >= largeInitial + largeInitial / 2L);
        Assert.Equal(0L, largeGrown % 256L);

        Assert.False(GpuBufferGrowthPolicy.ShouldShrinkOversized(4096L, 1024L, consecutiveUndersizedFrames: 29, hysteresisFrames: 30));
        Assert.True(GpuBufferGrowthPolicy.ShouldShrinkOversized(4096L, 1024L, consecutiveUndersizedFrames: 30, hysteresisFrames: 30));
        Assert.False(GpuBufferGrowthPolicy.ShouldShrinkOversized(4096L, 1025L, consecutiveUndersizedFrames: 30, hysteresisFrames: 30));

        long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(4096L, 256L, 256L);
        Assert.Equal(512L, shrunk);
        Assert.Equal(0L, shrunk % 256L);
        Assert.True(shrunk <= 4096L);
        Assert.Equal(0L, GpuBufferGrowthPolicy.ComputeShrunkCapacity(0L, 256L));
    }

    [Fact]
    public void BudgetInfoDifferentiatesUnifiedAndDiscreteWithoutDoubleCounting()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var umaOverlap = new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.Direct3D11,
            BackendName: "Direct3D 11",
            AdapterName: "Integrated GPU",
            AdapterLuid: 1001L,
            Architecture: GpuMemoryArchitecture.UnifiedMemory,
            BudgetQuerySupported: true,
            BudgetSource: "DXGI",
            LocalBudgetBytes: 8L * GiB,
            LocalUsageBytes: 2L * GiB,
            DedicatedVideoMemoryBytes: 512L * MiB,
            NonLocalBudgetBytes: 8L * GiB,
            NonLocalUsageBytes: 2L * GiB,
            SharedSystemMemoryBytes: 8L * GiB,
            SystemRamOverlapBytes: 2L * GiB,
            CapturedUtc: now);

        Assert.True(umaOverlap.IsUnifiedMemory);
        Assert.Equal(8L * GiB, umaOverlap.EffectiveBudgetBytes);
        Assert.Equal(2L * GiB, umaOverlap.EffectiveUsageBytes);
        Assert.Equal(0.25, umaOverlap.UtilizationRatio, precision: 6);

        var umaNoOverlap = umaOverlap with { SystemRamOverlapBytes = 0L, NonLocalUsageBytes = 3L * GiB };
        Assert.Equal(3L * GiB, umaNoOverlap.EffectiveUsageBytes);

        var discrete = new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.Vulkan,
            BackendName: "Vulkan 1.3",
            AdapterName: "Discrete GPU",
            AdapterLuid: 2002L,
            Architecture: GpuMemoryArchitecture.Discrete,
            BudgetQuerySupported: true,
            BudgetSource: "VK_EXT_memory_budget",
            LocalBudgetBytes: 12L * GiB,
            LocalUsageBytes: 6L * GiB,
            DedicatedVideoMemoryBytes: 12L * GiB,
            NonLocalBudgetBytes: 16L * GiB,
            NonLocalUsageBytes: 1L * GiB,
            SharedSystemMemoryBytes: 16L * GiB,
            SystemRamOverlapBytes: 0L,
            CapturedUtc: now);

        Assert.False(discrete.IsUnifiedMemory);
        Assert.Equal(12L * GiB, discrete.EffectiveBudgetBytes);
        Assert.Equal(6L * GiB, discrete.EffectiveUsageBytes);
        Assert.Equal(0.5, discrete.UtilizationRatio, precision: 6);

        var unavailable = GpuMemoryBudgetInfo.Unavailable("OpenGL", GpuBackendKind.OpenGL, now);
        Assert.False(unavailable.BudgetQuerySupported);
        Assert.Equal(0L, unavailable.EffectiveBudgetBytes);
        Assert.Equal(0L, unavailable.EffectiveUsageBytes);
        Assert.Equal(0.0, unavailable.UtilizationRatio);
    }

    [Fact]
    public void TelemetryHubDeduplicatesSharedUmaAdapterLuidAndGatesTrimCalls()
    {
        var time = new FakeTimeProvider();
        using var hub = new GpuMemoryTelemetryHub(time);
        var now = time.GetUtcNow();
        const long sharedLuid = 0x1234_5678L;

        var d3dDevice = new MockBudgetPreviewDevice
        {
            BackendName = "Direct3D 11",
            BackendKind = ShaderPreviewBackendKind.Direct3D11,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.Direct3D11, "Direct3D 11", "Shared UMA Adapter", sharedLuid,
                GpuMemoryArchitecture.UnifiedMemory, true, "DXGI",
                LocalBudgetBytes: 8L * GiB, LocalUsageBytes: 2L * GiB, DedicatedVideoMemoryBytes: 512L * MiB,
                NonLocalBudgetBytes: 8L * GiB, NonLocalUsageBytes: 2L * GiB, SharedSystemMemoryBytes: 8L * GiB,
                SystemRamOverlapBytes: 2L * GiB, CapturedUtc: now),
            Categories = new GpuMemoryCategoryBreakdown(TexturesBytes: 128L * MiB),
            TrimResult = new GpuMemoryTrimResult(ReclaimedBytes: 64L * MiB, ReleasedResources: 2, ReclaimedSlabs: 0, DrainedRetiredResources: 1, TrimmedDriverMemory: true)
        };

        var vkDevice = new MockBudgetPreviewDevice
        {
            BackendName = "Vulkan 1.3",
            BackendKind = ShaderPreviewBackendKind.Vulkan,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.Vulkan, "Vulkan 1.3", "Shared UMA Adapter", sharedLuid,
                GpuMemoryArchitecture.UnifiedMemory, true, "VK_EXT_memory_budget",
                LocalBudgetBytes: 8L * GiB, LocalUsageBytes: 3L * GiB, DedicatedVideoMemoryBytes: 512L * MiB,
                NonLocalBudgetBytes: 8L * GiB, NonLocalUsageBytes: 3L * GiB, SharedSystemMemoryBytes: 8L * GiB,
                SystemRamOverlapBytes: 3L * GiB, CapturedUtc: now),
            Categories = new GpuMemoryCategoryBreakdown(VertexBuffersBytes: 64L * MiB),
            TrimResult = new GpuMemoryTrimResult(ReclaimedBytes: 32L * MiB, ReleasedResources: 1, ReclaimedSlabs: 1, DrainedRetiredResources: 2, TrimmedDriverMemory: true)
        };

        using (var d3dLease = hub.RegisterDevice("dx11", d3dDevice, canTrim: () => false))
        using (var vkLease = hub.RegisterDevice("vk", vkDevice, canTrim: () => true))
        {
            Assert.Equal(2, hub.RegisteredDeviceCount);

            var report = hub.CaptureAggregatedReport();
            Assert.True(report.AnyUnifiedMemory);
            Assert.Equal(2, report.Devices.Count);
            Assert.Equal(8L * GiB, report.EffectiveBudgetBytes);
            Assert.Equal(3L * GiB, report.EffectiveUsageBytes);
            Assert.Equal(0L, report.DedicatedBudgetBytes);
            Assert.Equal(0L, report.DedicatedUsageBytes);
            Assert.Equal(3L * GiB, report.SharedHostUsageBytes);
            Assert.Equal(5L * GiB, report.UmaOverlapAvoidedBytes);
            Assert.Equal(128L * MiB, report.Categories.TexturesBytes);
            Assert.Equal(64L * MiB, report.Categories.VertexBuffersBytes);

            var trimmed = hub.TrimAllDevices(GpuMemoryTrimLevel.Aggressive);
            Assert.Equal(0, d3dDevice.TrimCallCount);
            Assert.Equal(1, vkDevice.TrimCallCount);
            Assert.Equal(GpuMemoryTrimLevel.Aggressive, vkDevice.LastTrimLevel);
            Assert.Equal(32L * MiB, trimmed.ReclaimedBytes);
            Assert.Equal(1, trimmed.ReleasedResources);
            Assert.Equal(1, trimmed.ReclaimedSlabs);
            Assert.Equal(2, trimmed.DrainedRetiredResources);
            Assert.True(trimmed.TrimmedDriverMemory);
        }

        Assert.Equal(0, hub.RegisteredDeviceCount);

        var discreteDevice = new MockBudgetPreviewDevice
        {
            BackendName = "Vulkan 1.3",
            BackendKind = ShaderPreviewBackendKind.Vulkan,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.Vulkan, "Vulkan 1.3", "Discrete Adapter", 0x2222_0001L,
                GpuMemoryArchitecture.Discrete, true, "VK_EXT_memory_budget",
                LocalBudgetBytes: 12L * GiB, LocalUsageBytes: 4L * GiB, DedicatedVideoMemoryBytes: 12L * GiB,
                NonLocalBudgetBytes: 16L * GiB, NonLocalUsageBytes: 1L * GiB, SharedSystemMemoryBytes: 16L * GiB,
                SystemRamOverlapBytes: 0L, CapturedUtc: now)
        };

        using (var d3dLease = hub.RegisterDevice("uma-dx11", d3dDevice))
        using (var vkUmaLease = hub.RegisterDevice("uma-vk", vkDevice))
        using (var dgpuLease = hub.RegisterDevice("dgpu-vk", discreteDevice))
        {
            var hybridReport = hub.CaptureAggregatedReport();
            Assert.True(hybridReport.AnyUnifiedMemory);
            Assert.Equal(3, hybridReport.Devices.Count);
            Assert.Equal(20L * GiB, hybridReport.EffectiveBudgetBytes);
            Assert.Equal(7L * GiB, hybridReport.EffectiveUsageBytes);
            Assert.Equal(12L * GiB, hybridReport.DedicatedBudgetBytes);
            Assert.Equal(4L * GiB, hybridReport.DedicatedUsageBytes);
            Assert.Equal(4L * GiB, hybridReport.SharedHostUsageBytes);
            Assert.Equal(5L * GiB, hybridReport.UmaOverlapAvoidedBytes);
        }

        var fallbackA = new MockBudgetPreviewDevice
        {
            BackendName = "OpenGL 4.6",
            BackendKind = ShaderPreviewBackendKind.OpenGL,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.OpenGL, "OpenGL 4.6", "Fallback UMA", AdapterLuid: 0L,
                GpuMemoryArchitecture.UnifiedMemory, true, "GL_NVX_gpu_memory_info",
                LocalBudgetBytes: 6L * GiB, LocalUsageBytes: 1L * GiB, DedicatedVideoMemoryBytes: 0L,
                NonLocalBudgetBytes: 6L * GiB, NonLocalUsageBytes: 1L * GiB, SharedSystemMemoryBytes: 6L * GiB,
                SystemRamOverlapBytes: 1L * GiB, CapturedUtc: now)
        };
        var fallbackB = new MockBudgetPreviewDevice
        {
            BackendName = "OpenGL 4.6",
            BackendKind = ShaderPreviewBackendKind.OpenGL,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.OpenGL, "OpenGL 4.6", "Fallback UMA", AdapterLuid: 0L,
                GpuMemoryArchitecture.UnifiedMemory, true, "GL_NVX_gpu_memory_info",
                LocalBudgetBytes: 6L * GiB, LocalUsageBytes: 2L * GiB, DedicatedVideoMemoryBytes: 0L,
                NonLocalBudgetBytes: 6L * GiB, NonLocalUsageBytes: 2L * GiB, SharedSystemMemoryBytes: 6L * GiB,
                SystemRamOverlapBytes: 2L * GiB, CapturedUtc: now)
        };

        using (var fbLeaseA = hub.RegisterDevice("gl-a", fallbackA))
        using (var fbLeaseB = hub.RegisterDevice("gl-b", fallbackB))
        {
            var fallbackReport = hub.CaptureAggregatedReport();
            Assert.True(fallbackReport.AnyUnifiedMemory);
            Assert.Equal(2, fallbackReport.Devices.Count);
            Assert.Equal(6L * GiB, fallbackReport.EffectiveBudgetBytes);
            Assert.Equal(2L * GiB, fallbackReport.EffectiveUsageBytes);
            Assert.Equal(0L, fallbackReport.DedicatedBudgetBytes);
            Assert.Equal(0L, fallbackReport.DedicatedUsageBytes);
            Assert.Equal(2L * GiB, fallbackReport.SharedHostUsageBytes);
            Assert.Equal(3L * GiB, fallbackReport.UmaOverlapAvoidedBytes);
        }
    }

    [Fact]
    public void ConsolidatedLedgerAndCoordinatorAvoidDoublePenaltyOnPureUmaAndScaleOnHybridDiscrete()
    {
        var time = new FakeTimeProvider();
        var policy = new MemoryBudgetPolicy { Mode = MemoryBudgetMode.AutomaticAdaptive };

        var umaLowSensor = new StubSystemMemorySensor(time)
        {
            GpuUsesUnifiedMemory = true,
            GpuDedicatedBudgetBytes = 0L,
            GpuDedicatedUsageBytes = 0L,
            GpuBudgetBytes = 8L * GiB,
            GpuUsageBytes = 1L * GiB,
            GpuSharedHostUsageBytes = 1L * GiB,
            GpuUmaOverlapBytes = 1L * GiB
        };
        var umaHighSensor = new StubSystemMemorySensor(time)
        {
            GpuUsesUnifiedMemory = true,
            GpuDedicatedBudgetBytes = 0L,
            GpuDedicatedUsageBytes = 0L,
            GpuBudgetBytes = 8L * GiB,
            GpuUsageBytes = 7L * GiB,
            GpuSharedHostUsageBytes = 7L * GiB,
            GpuUmaOverlapBytes = 7L * GiB
        };

        using var umaLowTracker = new MemoryBudgetTracker(policy);
        using var umaLowCoordinator = new AdaptiveMemoryCoordinator(umaLowTracker, umaLowSensor, timeProvider: time);
        using var umaHighTracker = new MemoryBudgetTracker(policy);
        using var umaHighCoordinator = new AdaptiveMemoryCoordinator(umaHighTracker, umaHighSensor, timeProvider: time);

        var umaLowDirectives = umaLowCoordinator.EvaluateAndApplyPressure();
        var umaHighDirectives = umaHighCoordinator.EvaluateAndApplyPressure();
        Assert.Equal(umaLowDirectives.EffectiveAdaptiveBudgetBytes, umaHighDirectives.EffectiveAdaptiveBudgetBytes);
        Assert.Equal(MemoryPressureLevel.Normal, umaHighDirectives.PressureLevel);

        var umaSnapshot = umaHighCoordinator.GetConsolidatedSnapshot();
        Assert.Equal(7L * GiB, umaSnapshot.UmaAvoidedDoubleCountBytes);
        Assert.True(umaSnapshot.UmaAvoidedDoubleCountBytes > 0L);
        Assert.Equal(umaSnapshot.UmaAvoidedDoubleCountBytes, umaSnapshot.AvoidedDoubleCountBytes);
        Assert.Equal(0L, umaSnapshot.DedicatedVramUsedBytes);
        Assert.Equal(7L * GiB, umaSnapshot.SharedHostGpuBytes);

        long discreteBudget = 10L * GiB;
        long discreteLowUsage = 2L * GiB;
        long discreteHighUsage = 9L * GiB + 512L * MiB;
        var hybridLowSensor = new StubSystemMemorySensor(time)
        {
            GpuUsesUnifiedMemory = true,
            GpuDedicatedBudgetBytes = discreteBudget,
            GpuDedicatedUsageBytes = discreteLowUsage,
            GpuBudgetBytes = 16L * GiB,
            GpuUsageBytes = discreteLowUsage + 1L * GiB,
            GpuSharedHostUsageBytes = 1L * GiB,
            GpuUmaOverlapBytes = 1L * GiB
        };
        var hybridHighSensor = new StubSystemMemorySensor(time)
        {
            GpuUsesUnifiedMemory = true,
            GpuDedicatedBudgetBytes = discreteBudget,
            GpuDedicatedUsageBytes = discreteHighUsage,
            GpuBudgetBytes = 16L * GiB,
            GpuUsageBytes = discreteHighUsage + 1L * GiB,
            GpuSharedHostUsageBytes = 1L * GiB,
            GpuUmaOverlapBytes = 1L * GiB
        };

        using var hybridLowTracker = new MemoryBudgetTracker(policy);
        using var hybridLowCoordinator = new AdaptiveMemoryCoordinator(hybridLowTracker, hybridLowSensor, timeProvider: time);
        using var hybridHighTracker = new MemoryBudgetTracker(policy);
        using var hybridHighCoordinator = new AdaptiveMemoryCoordinator(hybridHighTracker, hybridHighSensor, timeProvider: time);

        var hybridLowDirectives = hybridLowCoordinator.EvaluateAndApplyPressure();
        var hybridHighDirectives = hybridHighCoordinator.EvaluateAndApplyPressure();
        double actualScale = (double)hybridHighDirectives.EffectiveAdaptiveBudgetBytes / hybridLowDirectives.EffectiveAdaptiveBudgetBytes;
        Assert.Equal(0.80, actualScale, precision: 6);

        var hybridSnapshot = hybridHighCoordinator.GetConsolidatedSnapshot();
        Assert.Equal(discreteHighUsage, hybridSnapshot.DedicatedVramUsedBytes);
        Assert.Equal(1L * GiB, hybridSnapshot.SharedHostGpuBytes);
        Assert.Equal(1L * GiB, hybridSnapshot.UmaAvoidedDoubleCountBytes);
        Assert.Equal(1L * GiB, hybridSnapshot.AvoidedDoubleCountBytes);
    }

    [Fact]
    public void ConsolidatedLedgerFillEvictableCandidatesMatchesListAndPreservesMaxHolderClaim()
    {
        var ledger = new ConsolidatedMemoryLedger();
        var sharedKey = new ResourceAccountingKey("scene", "mesh:shared");
        var pinnedKey = new ResourceAccountingKey("scene", "mesh:pinned");
        var texKey = new ResourceAccountingKey("scene", "tex:albedo");

        using var holderA = ledger.Track(sharedKey, MemoryBudgetCategory.Meshes, ResourcePriority.BackgroundProcessing, 4L * MiB);
        using var holderB = ledger.Track(sharedKey, MemoryBudgetCategory.Meshes, ResourcePriority.VisibleScene, 10L * MiB);
        Assert.Equal(10L * MiB, ledger.CurrentTrackedBytes);

        holderB.UpdateBytes(2L * MiB);
        Assert.Equal(4L * MiB, ledger.CurrentTrackedBytes);

        using var pinned = ledger.Track(pinnedKey, MemoryBudgetCategory.Meshes, ResourcePriority.Speculative, 1L * MiB, startPinned: true);
        using var texture = ledger.Track(texKey, MemoryBudgetCategory.Textures, ResourcePriority.Prefetch, 2L * MiB);

        var expectedAll = ledger.GetEvictableCandidates();
        var reusable = new List<TrackedResourceSnapshot>
        {
            new(new ResourceAccountingKey("stale", "stale"), MemoryBudgetCategory.Audio, ResourcePriority.Speculative, 123L, 1, 0, 1L)
        };
        var reusableRef = reusable;
        ledger.FillEvictableCandidates(reusable);

        Assert.Same(reusableRef, reusable);
        Assert.Equal(expectedAll, reusable);
        Assert.Equal(new[] { texKey, sharedKey }, reusable.Select(static c => c.Key).ToArray());

        var expectedTextures = ledger.GetEvictableCandidates(MemoryBudgetCategory.Textures);
        ledger.FillEvictableCandidates(reusable, MemoryBudgetCategory.Textures);
        Assert.Equal(expectedTextures, reusable);
        Assert.Single(reusable);
        Assert.Equal(texKey, reusable[0].Key);

        holderA.Dispose();
        Assert.Equal(4L * MiB + 1L * MiB + 2L * MiB, ledger.CurrentTrackedBytes);
        holderB.UpdateBytes(2L * MiB);
        Assert.Equal(2L * MiB + 1L * MiB + 2L * MiB, ledger.CurrentTrackedBytes);
        holderB.Dispose();
        Assert.Equal(1L * MiB + 2L * MiB, ledger.CurrentTrackedBytes);
    }

    [Theory]
    [InlineData("NVIDIA Corporation", "NVIDIA GeForce RTX 4090/PCIe/SSE2", false, GpuMemoryArchitecture.Discrete)]
    [InlineData("ATI Technologies Inc.", "AMD Radeon RX 7900 XTX", false, GpuMemoryArchitecture.Discrete)]
    [InlineData("Intel", "Intel(R) Arc(TM) A770 Graphics", false, GpuMemoryArchitecture.Discrete)]
    [InlineData("Intel", "Intel(R) UHD Graphics 770", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("Intel", "Intel(R) Iris(R) Xe Graphics", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("AMD", "AMD Radeon 780M Graphics", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("AMD", "AMD Radeon 890M Graphics", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("Apple", "Apple M3 Max", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("ARM", "Mali-G715", false, GpuMemoryArchitecture.UnifiedMemory)]
    [InlineData("Mesa", "llvmpipe (LLVM 18.1.3, 256 bits)", false, GpuMemoryArchitecture.Software)]
    [InlineData("Microsoft Corporation", "Microsoft Basic Render Driver", true, GpuMemoryArchitecture.Software)]
    public void OpenGlClassifyMemoryArchitectureIdentifiesDiscreteUnifiedAndSoftware(
        string vendor,
        string renderer,
        bool isSoftware,
        GpuMemoryArchitecture expected)
    {
        Assert.Equal(expected, OpenGlOffscreenContext.ClassifyMemoryArchitecture(vendor, renderer, isSoftware));
    }

    [Fact]
    public void ThumbnailResidencyPoolUsesSingleFootprintOnUnifiedMemory()
    {
        const int width = 256;
        const int height = 128;
        long singleRgba = (long)width * height * 4L;

        Assert.Equal(singleRgba, ThumbnailResidencyPool.EstimateResidentBytes(width, height, isUnifiedMemory: true));
        Assert.Equal(singleRgba * 2L, ThumbnailResidencyPool.EstimateResidentBytes(width, height, isUnifiedMemory: false));
        Assert.Equal(singleRgba * 2L, ThumbnailResidencyPool.EstimateResidentBytes(width, height));

        using var umaPool = new ThumbnailResidencyPool(isUnifiedMemory: true);
        using var discretePool = new ThumbnailResidencyPool(isUnifiedMemory: false);
        Assert.True(umaPool.IsUnifiedMemory);
        Assert.False(discretePool.IsUnifiedMemory);
        Assert.Equal(singleRgba, umaPool.EstimateEntryBytes(width, height));
        Assert.Equal(singleRgba * 2L, discretePool.EstimateEntryBytes(width, height));

        var key = new ThumbnailCacheKey(
            projectKey: "proj",
            sourceFileKey: "file",
            sourceFingerprint: "fp",
            assetUniqueId: "asset:1",
            assetRevision: 1L,
            targetSideBucket: 256,
            fitMode: ThumbnailFitMode.Contain,
            decoderVersion: 1,
            transformFlags: ThumbnailTransformFlags.DefaultTexture,
            colorFlags: ThumbnailColorFlags.Default);
        using var lease = umaPool.StoreAndAcquireLease(key, new object(), umaPool.EstimateEntryBytes(width, height));
        Assert.NotNull(lease);
        Assert.Equal(singleRgba, umaPool.ResidentBytes);
    }

    [Fact]
    public void ResidencyComparePriorityAndStreamingOrderFollowStrictTierHierarchy()
    {
        var items = new (string Name, GpuResidencySignals Signals)[]
        {
            ("oldest-inf", new GpuResidencySignals(CameraDistanceSq: float.PositiveInfinity, LastUsedFrame: 1, LastUsedTicks: 10)),
            ("ticks-older", new GpuResidencySignals(CameraDistanceSq: 25.0f, LastUsedFrame: 7, LastUsedTicks: 50)),
            ("ticks-newer", new GpuResidencySignals(CameraDistanceSq: 25.0f, LastUsedFrame: 7, LastUsedTicks: 100)),
            ("nan-newer", new GpuResidencySignals(CameraDistanceSq: float.NaN, LastUsedFrame: 2, LastUsedTicks: 20)),
            ("near-camera", new GpuResidencySignals(CameraDistanceSq: 4.0f, LastUsedFrame: 1, LastUsedTicks: 1)),
            ("active-op", new GpuResidencySignals(ActiveOperationCount: 1, CameraDistanceSq: 900.0f, LastUsedFrame: 1, LastUsedTicks: 1)),
            ("next-frame", new GpuResidencySignals(IsNeededForNextFrame: true, CameraDistanceSq: 1000.0f, LastUsedFrame: 1, LastUsedTicks: 1)),
            ("selected", new GpuResidencySignals(IsUsedBySelectedObject: true, CameraDistanceSq: 2000.0f, LastUsedFrame: 1, LastUsedTicks: 1)),
            ("visible", new GpuResidencySignals(IsCurrentlyVisible: true, CameraDistanceSq: 5000.0f, LastUsedFrame: 1, LastUsedTicks: 1)),
            ("clamped-neg-dist", new GpuResidencySignals(CameraDistanceSq: -5.0f, LastUsedFrame: 1, LastUsedTicks: 1))
        };

        var ordered = GpuResidencyManager.GetPrioritizedStreamingOrder(items, static item => item.Signals)
            .Select(static item => item.Name)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "visible",
                "selected",
                "next-frame",
                "active-op",
                "clamped-neg-dist",
                "near-camera",
                "ticks-newer",
                "ticks-older",
                "nan-newer",
                "oldest-inf"
            },
            ordered);

        var nanSignals = new GpuResidencySignals(CameraDistanceSq: float.NaN, LastUsedFrame: 5, LastUsedTicks: 1);
        var infSignals = new GpuResidencySignals(CameraDistanceSq: float.PositiveInfinity, LastUsedFrame: 5, LastUsedTicks: 1);
        Assert.Equal(0, GpuResidencyManager.ComparePriority(in nanSignals, in infSignals));
    }

    [Fact]
    public void ResidencyEvictProgressivelyRespectsBudgetTargetsCancellationAndProtectionTiers()
    {
        var manager = new GpuResidencyManager();
        var evicted = new List<string>();
        using var preCanceledCts = new CancellationTokenSource();
        preCanceledCts.Cancel();
        using var midPassCts = new CancellationTokenSource();

        void Add(string key, long size, GpuResidencySignals signals, Action? onEvict = null) =>
            manager.RegisterOrUpdate(key, GpuMemoryCategory.Textures, size, signals, () =>
            {
                evicted.Add(key);
                onEvict?.Invoke();
                return size;
            });

        Add("visible", 1024L, new GpuResidencySignals(IsCurrentlyVisible: true, LastUsedFrame: 1));
        Add("selected", 1024L, new GpuResidencySignals(IsUsedBySelectedObject: true, LastUsedFrame: 1));
        Add("active-op", 1024L, new GpuResidencySignals(ActiveOperationCount: 1, LastUsedFrame: 1));
        Add("next-frame", 1024L, new GpuResidencySignals(IsNeededForNextFrame: true, LastUsedFrame: 1));
        Add("cold-oldest", 1000L, new GpuResidencySignals(CameraDistanceSq: 100f, LastUsedFrame: 1, LastUsedTicks: 1), () => midPassCts.Cancel());
        Add("cold-middle", 1000L, new GpuResidencySignals(CameraDistanceSq: 100f, LastUsedFrame: 2, LastUsedTicks: 2));
        Add("cold-newest", 1000L, new GpuResidencySignals(CameraDistanceSq: 100f, LastUsedFrame: 3, LastUsedTicks: 3));

        var preCanceled = manager.EvictProgressively(targetBytesToReclaim: 5000L, GpuMemoryTrimLevel.Moderate, preCanceledCts.Token);
        Assert.Equal(0, preCanceled.EvictedCount);
        Assert.Equal(0L, preCanceled.ReclaimedBytes);
        Assert.Equal(4, preCanceled.SkippedProtectedCount);
        Assert.Equal(7, preCanceled.RemainingResidentCount);
        Assert.Equal(4 * 1024L + 3 * 1000L, preCanceled.RemainingResidentBytes);
        Assert.Empty(evicted);

        var canceledMidPass = manager.EvictProgressively(targetBytesToReclaim: 5000L, GpuMemoryTrimLevel.Moderate, midPassCts.Token);
        Assert.Equal(1, canceledMidPass.EvictedCount);
        Assert.Equal(1000L, canceledMidPass.ReclaimedBytes);
        Assert.Equal(4, canceledMidPass.SkippedProtectedCount);
        Assert.Equal(new[] { "cold-oldest" }, evicted);

        var budgetStop = manager.EvictProgressively(targetBytesToReclaim: 900L, GpuMemoryTrimLevel.Aggressive);
        Assert.Equal(1, budgetStop.EvictedCount);
        Assert.Equal(1000L, budgetStop.ReclaimedBytes);
        Assert.Equal(new[] { "cold-oldest", "cold-middle" }, evicted);

        var aggressive = manager.EvictProgressively(targetBytesToReclaim: long.MaxValue, GpuMemoryTrimLevel.Aggressive);
        Assert.Equal(1, aggressive.EvictedCount);
        Assert.Equal(4, aggressive.SkippedProtectedCount);
        Assert.Equal(new[] { "cold-oldest", "cold-middle", "cold-newest" }, evicted);

        var emergency = manager.EvictProgressively(targetBytesToReclaim: long.MaxValue, GpuMemoryTrimLevel.EmergencyOom);
        Assert.Equal(1, emergency.EvictedCount);
        Assert.Equal(1024L, emergency.ReclaimedBytes);
        Assert.Equal(3, emergency.SkippedProtectedCount);
        Assert.Equal(3, emergency.RemainingResidentCount);
        Assert.Equal(new[] { "cold-oldest", "cold-middle", "cold-newest", "next-frame" }, evicted);
    }

    [Fact]
    public void ResidencyEvictionHandlesReentrancyActiveOpPinsAndCallbackExceptions()
    {
        var manager = new GpuResidencyManager();

        manager.RegisterOrUpdate(
            "reregister",
            GpuMemoryCategory.Textures,
            1024L,
            new GpuResidencySignals(LastUsedFrame: 1),
            () =>
            {
                manager.RegisterOrUpdate(
                    "reregister",
                    GpuMemoryCategory.Textures,
                    4096L,
                    new GpuResidencySignals(IsCurrentlyVisible: true, LastUsedFrame: 2),
                    () => 4096L);
                return 1024L;
            });

        var reregisterResult = manager.EvictProgressively(2048L, GpuMemoryTrimLevel.Aggressive);
        Assert.Equal(1, reregisterResult.EvictedCount);
        var reregisterSnap = Assert.Single(manager.GetSnapshot());
        Assert.Equal("reregister", reregisterSnap.ResourceKey);
        Assert.Equal(4096L, reregisterSnap.ByteSize);
        Assert.True(reregisterSnap.Signals.IsCurrentlyVisible);
        Assert.True(manager.Unregister("reregister"));

        manager.RegisterOrUpdate(
            "pin-during-evict",
            GpuMemoryCategory.Textures,
            512L,
            new GpuResidencySignals(LastUsedFrame: 1),
            () =>
            {
                manager.BeginActiveOperation("pin-during-evict");
                manager.RegisterOrUpdate(
                    "pin-during-evict",
                    GpuMemoryCategory.Textures,
                    2048L,
                    new GpuResidencySignals(LastUsedFrame: 2),
                    () => 2048L);
                return 512L;
            });

        manager.EvictProgressively(1024L, GpuMemoryTrimLevel.Aggressive);
        var pinnedSnap = Assert.Single(manager.GetSnapshot());
        Assert.Equal(2048L, pinnedSnap.ByteSize);
        Assert.Equal(1, pinnedSnap.Signals.ActiveOperationCount);
        Assert.Equal(0, manager.EvictProgressively(10_000L, GpuMemoryTrimLevel.EmergencyOom).EvictedCount);
        manager.EndActiveOperation("pin-during-evict");
        Assert.Equal(1, manager.EvictProgressively(10_000L, GpuMemoryTrimLevel.Idle).EvictedCount);

        int attempts = 0;
        manager.RegisterOrUpdate(
            "throwing",
            GpuMemoryCategory.Textures,
            1500L,
            new GpuResidencySignals(LastUsedFrame: 1),
            () =>
            {
                attempts++;
                if (attempts == 1)
                {
                    manager.BeginActiveOperation("throwing");
                    throw new InvalidOperationException("Simulated eviction failure.");
                }
                return 1500L;
            });

        var failedPass = manager.EvictProgressively(2000L, GpuMemoryTrimLevel.Aggressive);
        Assert.Equal(0, failedPass.EvictedCount);
        Assert.Equal(1, manager.ResidentCount);
        var afterThrow = Assert.Single(manager.GetSnapshot());
        Assert.Equal(1, afterThrow.Signals.ActiveOperationCount);
        Assert.Equal(0, manager.EvictProgressively(5000L, GpuMemoryTrimLevel.EmergencyOom).EvictedCount);

        manager.EndActiveOperation("throwing");
        Assert.Equal(0, Assert.Single(manager.GetSnapshot()).Signals.ActiveOperationCount);
        var retryPass = manager.EvictProgressively(2000L, GpuMemoryTrimLevel.Idle);
        Assert.Equal(1, retryPass.EvictedCount);
        Assert.Equal(1500L, retryPass.ReclaimedBytes);
        Assert.Equal(0, manager.ResidentCount);
    }

    [Fact]
    public void RenderGraphPoolsFluctuatingBuffersPrunesWhenIdleAndPreservesPoolingAfterTrim()
    {
        using var device = new CountingRenderGraphDevice();
        using var graph = new Scene3DRenderGraph(device) { AutoPruneIdleFrames = 8 };

        var colorDesc = new RenderGraphTextureDesc(128, 128, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var depthDesc = new RenderGraphTextureDesc(128, 128, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var shadowDesc = new RenderGraphTextureDesc(128, 128, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var reflectDesc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var historyDesc = new RenderGraphTextureDesc(128, 128, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var computeTexDesc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.R32Float, PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource);

        void RunCategorizedFrame(int elementCount)
        {
            graph.BeginFrame();
            var color = graph.CreateTransientTexture("SceneColor", colorDesc);
            var depth = graph.CreateTransientTexture("SceneDepth", depthDesc);
            var shadow = graph.CreateTransientTexture("DirShadowMap", shadowDesc);
            var reflect = graph.CreateTransientTexture("SsrTrace", reflectDesc);
            var history = graph.CreateTransientTexture("TaaHistory", historyDesc);
            var computeTex = graph.CreateTransientTexture("HiZPyramid", computeTexDesc);
            var computeBuf = graph.CreateTransientBuffer("CullScratch", new RenderGraphBufferDesc(elementCount, 16, Scene3DGraphBufferKind.ComputeStructured));
            var instanceBuf = graph.CreateTransientBuffer("InstanceData", new RenderGraphBufferDesc(64, 16, Scene3DGraphBufferKind.VertexOrStructured));

            graph.AddGraphicsPass("Base",
                [
                    Scene3DGraphResourceAccess.FromTexture(color, Scene3DRenderGraphAccess.ColorAttachment),
                    Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.DepthAttachment),
                    Scene3DGraphResourceAccess.FromTexture(shadow, Scene3DRenderGraphAccess.DepthAttachment),
                    Scene3DGraphResourceAccess.FromTexture(reflect, Scene3DRenderGraphAccess.ColorAttachment),
                    Scene3DGraphResourceAccess.FromTexture(history, Scene3DRenderGraphAccess.ColorAttachment),
                    Scene3DGraphResourceAccess.FromBuffer(instanceBuf, Scene3DRenderGraphAccess.VertexInput)
                ],
                null);
            graph.AddComputePass("Compute",
                [
                    Scene3DGraphResourceAccess.FromTexture(computeTex, Scene3DRenderGraphAccess.Write),
                    Scene3DGraphResourceAccess.FromBuffer(computeBuf, Scene3DRenderGraphAccess.Write)
                ],
                null);

            graph.Compile();
            graph.Execute();
        }

        int[] deltas = [0, 1, -1, 16, -32, 64, -128, 256, -256, 13, -7, 199];
        for (int frame = 0; frame < 120; frame++)
        {
            RunCategorizedFrame(1024 + deltas[frame % deltas.Length]);
        }

        Assert.InRange(device.CreatedComputeBuffers, 1, 3);
        Assert.Equal(6, device.CreatedTextures);
        Assert.True(device.TextureTagCalls > 0);
        Assert.True(device.BufferTagCalls > 0);

        var categories = graph.CaptureCategoryBreakdown();
        Assert.True(categories.RenderTargetsBytes > 0L);
        Assert.True(categories.DepthBuffersBytes > 0L);
        Assert.True(categories.ShadowMapsBytes > 0L);
        Assert.True(categories.ReflectionResourcesBytes > 0L);
        Assert.True(categories.TemporalHistoryBuffersBytes > 0L);
        Assert.True(categories.StorageBuffersBytes > 0L);
        Assert.True(categories.ComputeResourcesBytes > 0L);
        Assert.True(categories.ComputeTextureBytes > 0L);
        Assert.True(categories.ComputeBufferBytes > 0L);
        Assert.Equal(categories.TotalTrackedDeviceBytes, categories.LogicalTextureGroupBytes + categories.LogicalBufferGroupBytes);

        var trimmed = graph.TrimMemory(GpuMemoryTrimLevel.Aggressive);
        Assert.True(trimmed.ReleasedResources > 0);
        Assert.True(trimmed.ReclaimedBytes > 0L);
        Assert.Equal(0, graph.PhysicalPoolCount + graph.PhysicalBufferPoolCount);
        Assert.True(device.DestroyedTextures > 0);
        Assert.True(device.DestroyedComputeBuffers > 0);

        RunCategorizedFrame(1024);
        int createsAfterWarmup = device.TotalCreates;
        RunCategorizedFrame(1024);
        Assert.Equal(createsAfterWarmup, device.TotalCreates);
        Assert.True(graph.PhysicalPoolCount + graph.PhysicalBufferPoolCount > 0);

        for (int idle = 0; idle < graph.AutoPruneIdleFrames + 2; idle++)
        {
            graph.BeginFrame();
            graph.Compile();
            graph.Execute();
        }

        Assert.Equal(0, graph.PhysicalPoolCount + graph.PhysicalBufferPoolCount);
    }

    [Fact]
    public void RenderGraphTextureDescEstimateBytesMatchesPreviewMemoryMetrics()
    {
        var descs = new[]
        {
            new RenderGraphTextureDesc(127, 63, PreviewTextureFormat.Bc1Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 4),
            new RenderGraphTextureDesc(256, 256, PreviewTextureFormat.Bc3Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 5),
            new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Bc7Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 3),
            new RenderGraphTextureDesc(128, 128, PreviewTextureFormat.Etc2Rgb8Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 4),
            new RenderGraphTextureDesc(100, 100, PreviewTextureFormat.Astc4x4Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 3),
            new RenderGraphTextureDesc(100, 100, PreviewTextureFormat.Astc6x6Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 3),
            new RenderGraphTextureDesc(32, 32, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource, MipLevels: 4, ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube),
            new RenderGraphTextureDesc(32, 32, PreviewTextureFormat.Bc1Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 3, ArraySize: 12, Dimension: ShaderPreviewTextureDimension.TextureCubeArray),
            new RenderGraphTextureDesc(32, 32, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 3, Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 16),
            new RenderGraphTextureDesc(512, 512, PreviewTextureFormat.Depth24Stencil8, PreviewTextureUsage.DepthStencil, SampleCount: 4),
            new RenderGraphTextureDesc(512, 512, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil, SampleCount: 4)
        };

        foreach (var desc in descs)
        {
            Assert.Equal(PreviewMemoryMetrics.EstimateTextureBytes(desc.ToPreviewDesc()), desc.EstimateBytes());
        }
    }

    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    [InlineData("OpenGL")]
    public void LiveBackendBudgetQueryAndCategoryTaggingStayConsistent(string backend)
    {
        if (!TryCreateLiveDevice(backend, out var device, out var unavailableReason))
        {
            output.WriteLine($"{backend} unavailable: {unavailableReason}");
            return;
        }

        using (device)
        using (var scope = device.EnterContextScope())
        {
            var budget = device.QueryMemoryBudget();
            Assert.Equal(PreviewMemoryMetrics.MapGpuBackendKind(device.BackendKind), budget.BackendKind);
            Assert.False(string.IsNullOrWhiteSpace(budget.BackendName));
            Assert.False(string.IsNullOrWhiteSpace(budget.BudgetSource));
            Assert.True(budget.EffectiveUsageBytes >= 0L);
            if (device is D3D11PreviewDevice)
            {
                Assert.True(budget.BudgetQuerySupported);
            }
            if (device is VulkanPreviewDevice vkDevice && vkDevice.ContextCapabilities.SupportsMemoryBudget)
            {
                Assert.True(budget.BudgetQuerySupported);
                Assert.Equal("VK_EXT_memory_budget", budget.BudgetSource);
            }
            if (budget.BudgetQuerySupported)
            {
                Assert.True(budget.EffectiveBudgetBytes > 0L);
            }
            else
            {
                Assert.True(budget.EffectiveBudgetBytes >= 0L);
            }

            var baseline = device.CaptureDetailedMemoryMetrics();
            Assert.True(baseline.PipelineCachesBytes >= 0L);
            AssertConsistentMetrics(device, baseline);

            const int bufBytes = 256;
            var buffer = device.CreateBuffer(new byte[bufBytes], PreviewBufferKind.Vertex, mutable: false);
            var texDesc = new PreviewTextureDesc(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
            long texBytes = PreviewMemoryMetrics.EstimateTextureBytes(texDesc);
            var texture = device.CreateTexture(texDesc);

            try
            {
                var afterCreate = device.CaptureDetailedMemoryMetrics();
                Assert.Equal(baseline.TotalTrackedDeviceBytes + bufBytes + texBytes, afterCreate.TotalTrackedDeviceBytes);
                AssertConsistentMetrics(device, afterCreate);

                GpuMemoryCategory prevBufCategory = FindIncreasedCategory(baseline, afterCreate, bufBytes, excludeComputeTex: false);
                GpuMemoryCategory prevTexCategory = FindIncreasedCategory(baseline, afterCreate, texBytes, excludeComputeTex: true);

                foreach (var nextCategory in new[] { GpuMemoryCategory.UniformBuffers, GpuMemoryCategory.ComputeResources, GpuMemoryCategory.PipelineCaches })
                {
                    var before = device.CaptureDetailedMemoryMetrics();
                    device.TagBufferCategory(buffer, nextCategory);
                    var after = device.CaptureDetailedMemoryMetrics();

                    Assert.Equal(before.TotalTrackedDeviceBytes, after.TotalTrackedDeviceBytes);
                    if (prevBufCategory != nextCategory)
                    {
                        Assert.Equal(before.GetBytes(prevBufCategory) - bufBytes, after.GetBytes(prevBufCategory));
                        Assert.Equal(before.GetBytes(nextCategory) + bufBytes, after.GetBytes(nextCategory));
                    }
                    if (nextCategory == GpuMemoryCategory.ComputeResources && prevBufCategory != GpuMemoryCategory.ComputeResources)
                    {
                        Assert.Equal(before.ComputeBufferBytes + bufBytes, after.ComputeBufferBytes);
                        Assert.Equal(before.ComputeTextureBytes, after.ComputeTextureBytes);
                    }
                    else if (prevBufCategory == GpuMemoryCategory.ComputeResources && nextCategory != GpuMemoryCategory.ComputeResources)
                    {
                        Assert.Equal(before.ComputeBufferBytes - bufBytes, after.ComputeBufferBytes);
                        Assert.Equal(before.ComputeTextureBytes, after.ComputeTextureBytes);
                    }

                    AssertConsistentMetrics(device, after);
                    prevBufCategory = nextCategory;
                }

                foreach (var nextCategory in new[]
                {
                    GpuMemoryCategory.ShadowMaps,
                    GpuMemoryCategory.ReflectionResources,
                    GpuMemoryCategory.TemporalHistoryBuffers,
                    GpuMemoryCategory.SharedResources,
                    GpuMemoryCategory.ComputeResources,
                    GpuMemoryCategory.Textures
                })
                {
                    var before = device.CaptureDetailedMemoryMetrics();
                    device.TagTextureCategory(texture, nextCategory);
                    var after = device.CaptureDetailedMemoryMetrics();

                    Assert.Equal(before.TotalTrackedDeviceBytes, after.TotalTrackedDeviceBytes);
                    if (prevTexCategory != nextCategory)
                    {
                        Assert.Equal(before.GetBytes(prevTexCategory) - texBytes, after.GetBytes(prevTexCategory));
                        Assert.Equal(before.GetBytes(nextCategory) + texBytes, after.GetBytes(nextCategory));
                    }
                    if (nextCategory == GpuMemoryCategory.ComputeResources && prevTexCategory != GpuMemoryCategory.ComputeResources)
                    {
                        Assert.Equal(before.ComputeTextureBytes + texBytes, after.ComputeTextureBytes);
                        Assert.Equal(before.ComputeBufferBytes, after.ComputeBufferBytes);
                    }
                    else if (prevTexCategory == GpuMemoryCategory.ComputeResources && nextCategory != GpuMemoryCategory.ComputeResources)
                    {
                        Assert.Equal(before.ComputeTextureBytes - texBytes, after.ComputeTextureBytes);
                        Assert.Equal(before.ComputeBufferBytes, after.ComputeBufferBytes);
                    }

                    AssertConsistentMetrics(device, after);
                    prevTexCategory = nextCategory;
                }
            }
            finally
            {
                device.DestroyTexture(texture);
                device.DestroyBuffer(buffer);
            }
        }
    }

    [Fact]
    public void LiveD3D11ReadbackBoxReuseAndDeferredCleanupHaveZeroLeaks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(D3D11PreviewDevice.IsSupportedOnCurrentHost(), "Direct3D 11 must be supported on Windows.");

        using var device = new D3D11PreviewDevice();
        using var scope = device.EnterContextScope();
        var baseline = device.CaptureDetailedMemoryMetrics();

        GpuTextureHandle tex256 = default;
        GpuTextureHandle tex260 = default;
        try
        {
            tex256 = device.CreateTexture(new PreviewTextureDesc(256, 256, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            tex260 = device.CreateTexture(new PreviewTextureDesc(260, 256, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(tex256, new NumericsVector4(1f, 0f, 0f, 1f));
            device.ClearColor(tex260, new NumericsVector4(0f, 0f, 1f, 1f));

            byte[] first = device.ReadPixels(tex256, 256, 256, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(first, 256, 256, 255, 0, 0, 255);
            Assert.Equal(256L * 256L * 4L, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes - baseline.StagingBuffersBytes);

            byte[] grown = device.ReadPixels(tex260, 260, 256, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(grown, 260, 256, 0, 0, 255, 255);
            long peakStaging = 260L * 256L * 4L;
            Assert.Equal(peakStaging, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes - baseline.StagingBuffersBytes);

            byte[] reused = device.ReadPixels(tex256, 256, 256, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(reused, 256, 256, 255, 0, 0, 255);
            Assert.Equal(peakStaging, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes - baseline.StagingBuffersBytes);
        }
        finally
        {
            if (tex256.IsValid)
            {
                device.DestroyTexture(tex256);
            }
            if (tex260.IsValid)
            {
                device.DestroyTexture(tex260);
            }
            device.PollDeferredDestructions();
            device.TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom);
        }

        var afterTrim = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(baseline.StagingBuffersBytes, afterTrim.StagingBuffersBytes);
        Assert.Equal(baseline.TotalTrackedDeviceBytes, afterTrim.TotalTrackedDeviceBytes);
        Assert.Equal(0L, afterTrim.DeferredRetirementBytes);
        Assert.Equal(0L, afterTrim.PooledIdleBytes);
    }

    [Fact]
    public void LiveVulkanStartupFragmentationGrowthAndReadbackTrim()
    {
        bool useSoftware = false;
        if (!VulkanPreviewDevice.IsAvailable(out var hwReason, forceSoftware: false))
        {
            if (!VulkanPreviewDevice.IsAvailable(out var swReason, forceSoftware: true))
            {
                output.WriteLine($"Vulkan unavailable (hardware: {hwReason}; software: {swReason}).");
                return;
            }
            useSoftware = true;
            output.WriteLine($"Vulkan hardware unavailable ({hwReason}); using software ICD.");
        }

        using var device = new VulkanPreviewDevice(forceSoftware: useSoftware);
        using var scope = device.EnterContextScope();

        Assert.InRange(device.AllocatedMemoryBytes, 1L, 32L * MiB);

        var frag = device.QueryFragmentationMetrics();
        Assert.InRange(frag.FragmentationRatio, 0.0, 1.0);
        Assert.True(frag.SlabCount > 0);
        Assert.True(frag.AllocatedDeviceBytes > 0L);
        Assert.Equal(frag.AllocatedDeviceBytes, device.Stats.AllocatedDeviceBytes);

        var baseline = device.CaptureDetailedMemoryMetrics();
        var staticVertex = device.CreateBuffer(new byte[256], PreviewBufferKind.Vertex, mutable: false);
        var mutableVertex = device.CreateBuffer(new byte[256], PreviewBufferKind.Vertex, mutable: true);
        try
        {
            Assert.InRange(device.AllocatedMemoryBytes, 1L, 32L * MiB);
            Assert.Equal(512L, device.CaptureDetailedMemoryMetrics().VertexBuffersBytes - baseline.VertexBuffersBytes);
            Assert.Equal(256L, device.CaptureDetailedMemoryMetrics().PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);

            device.UpdateBuffer(staticVertex, new byte[260]);
            var afterGrow = device.CaptureDetailedMemoryMetrics();
            Assert.Equal(768L, afterGrow.VertexBuffersBytes - baseline.VertexBuffersBytes);
            Assert.Equal(256L, afterGrow.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);

            device.UpdateBuffer(staticVertex, new byte[280]);
            var afterSmallDelta = device.CaptureDetailedMemoryMetrics();
            Assert.Equal(768L, afterSmallDelta.VertexBuffersBytes - baseline.VertexBuffersBytes);
            Assert.Equal(256L, afterSmallDelta.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);

            var payload256 = new byte[256];
            for (int i = 0; i < payload256.Length; i++)
            {
                payload256[i] = (byte)(i % 251);
            }

            device.UpdateBuffer(mutableVertex, new byte[4096]);
            Assert.Equal(512L + 4096L, device.CaptureDetailedMemoryMetrics().VertexBuffersBytes - baseline.VertexBuffersBytes);

            for (int i = 0; i < 30; i++)
            {
                device.UpdateBuffer(mutableVertex, payload256);
            }

            var afterShrink = device.CaptureDetailedMemoryMetrics();
            Assert.Equal(512L + 512L, afterShrink.VertexBuffersBytes - baseline.VertexBuffersBytes);
            Assert.Equal(512L, afterShrink.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);

            device.UpdateBuffer(mutableVertex, new byte[4096]);
            device.UpdateBuffer(mutableVertex, payload256);
            device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);

            var afterTrimShrink = device.CaptureDetailedMemoryMetrics();
            Assert.Equal(512L + 512L, afterTrimShrink.VertexBuffersBytes - baseline.VertexBuffersBytes);
            Assert.Equal(512L, afterTrimShrink.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);
        }
        finally
        {
            device.DestroyBuffer(mutableVertex);
            device.DestroyBuffer(staticVertex);
        }

        var readbackBaseline = device.CaptureDetailedMemoryMetrics();
        var largeTex = device.CreateTexture(new PreviewTextureDesc(512, 512, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var smallTex = device.CreateTexture(new PreviewTextureDesc(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        try
        {
            device.ClearColor(largeTex, new NumericsVector4(1f, 0f, 0f, 1f));
            device.ClearColor(smallTex, new NumericsVector4(0f, 0f, 1f, 1f));

            byte[] largePixels = device.ReadPixels(largeTex, 512, 512, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(largePixels, 512, 512, 255, 0, 0, 255);
            Assert.True(device.CaptureDetailedMemoryMetrics().StagingBuffersBytes - readbackBaseline.StagingBuffersBytes >= 512L * 512L * 4L);

            byte[] smallPixels = device.ReadPixels(smallTex, 64, 64, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(smallPixels, 64, 64, 0, 0, 255, 255);

            device.PollDeferredDestructions();
            device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
            Assert.Equal(readbackBaseline.StagingBuffersBytes, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes);

            byte[] postTrimPixels = device.ReadPixels(smallTex, 64, 64, PreviewTextureFormat.Rgba8Unorm);
            AssertSolidRgba(postTrimPixels, 64, 64, 0, 0, 255, 255);
            Assert.Equal(64L * 64L * 4L, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes - readbackBaseline.StagingBuffersBytes);
        }
        finally
        {
            device.DestroyTexture(smallTex);
            device.DestroyTexture(largeTex);
            device.PollDeferredDestructions();
            device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
        }

        var afterCleanup = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(baseline.TotalTrackedDeviceBytes, afterCleanup.TotalTrackedDeviceBytes);
        Assert.Equal(0L, afterCleanup.DeferredRetirementBytes);
    }

    [Fact]
    public void LiveOpenGlBufferGrowthShrinkAndDeferredCleanup()
    {
        if (!OpenGlOffscreenContext.IsAvailable(out var reason))
        {
            output.WriteLine($"OpenGL unavailable: {reason}");
            return;
        }

        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var baselineFrag = device.QueryFragmentationMetrics();
        var baselineMetrics = device.CaptureDetailedMemoryMetrics();

        var dynamicBuffer = device.CreateBuffer(new byte[256], PreviewBufferKind.Vertex, mutable: true);
        GpuTextureHandle color = default;
        try
        {
            device.UpdateBuffer(dynamicBuffer, new byte[260]);
            var afterGrow = device.QueryFragmentationMetrics();
            Assert.Equal(260L, afterGrow.SuballocatedUsedBytes - baselineFrag.SuballocatedUsedBytes);
            Assert.Equal(512L, afterGrow.AllocatedDeviceBytes - baselineFrag.AllocatedDeviceBytes);
            Assert.Equal(252L, afterGrow.FreeBytes - baselineFrag.FreeBytes);

            device.UpdateBuffer(dynamicBuffer, new byte[280]);
            var afterInBucket = device.QueryFragmentationMetrics();
            Assert.Equal(280L, afterInBucket.SuballocatedUsedBytes - baselineFrag.SuballocatedUsedBytes);
            Assert.Equal(512L, afterInBucket.AllocatedDeviceBytes - baselineFrag.AllocatedDeviceBytes);

            device.UpdateBuffer(dynamicBuffer, new byte[4096]);
            var afterPeak = device.QueryFragmentationMetrics();
            Assert.Equal(4096L, afterPeak.AllocatedDeviceBytes - baselineFrag.AllocatedDeviceBytes);

            for (int i = 0; i < 30; i++)
            {
                device.UpdateBuffer(dynamicBuffer, new byte[256]);
            }

            var afterShrink = device.QueryFragmentationMetrics();
            Assert.Equal(256L, afterShrink.SuballocatedUsedBytes - baselineFrag.SuballocatedUsedBytes);
            Assert.Equal(512L, afterShrink.AllocatedDeviceBytes - baselineFrag.AllocatedDeviceBytes);
            Assert.True(device.CaptureDetailedMemoryMetrics().DeferredRetirementBytes >= 4096L);

            color = device.CreateTexture(new PreviewTextureDesc(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(color, new NumericsVector4(0f, 0f, 1f, 1f));
            Assert.True(device.TryQueuePresentationReadback(color, 64, 64));
            byte[]? pixels = device.TryCompletePresentationReadback(5_000_000_000UL);
            Assert.NotNull(pixels);
            AssertSolidRgba(pixels!, 64, 64, 0, 0, 255, 255);
        }
        finally
        {
            if (color.IsValid)
            {
                device.DestroyTexture(color);
            }
            device.DestroyBuffer(dynamicBuffer);
            device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
        }

        var afterTrim = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(baselineMetrics.TotalTrackedDeviceBytes, afterTrim.TotalTrackedDeviceBytes);
        Assert.Equal(0L, afterTrim.DeferredRetirementBytes);
        Assert.Equal(0L, afterTrim.PooledIdleBytes);
    }

    [Fact]
    public void GpuMemoryAllocationExceptionExposesFailureMetadata()
    {
        var inner = new Exception("Native error.");
        var ex = new GpuMemoryAllocationException(
            "Out of video memory.",
            GpuAllocationFailureKind.OutOfDeviceMemory,
            "Vulkan",
            requestedBytes: 64L * MiB,
            nativeErrorCode: -2,
            recoveryAttempted: true,
            innerException: inner);

        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.Equal(GpuAllocationFailureKind.OutOfDeviceMemory, ex.FailureKind);
        Assert.Equal("Vulkan", ex.BackendName);
        Assert.Equal(64L * MiB, ex.RequestedBytes);
        Assert.Equal(-2, ex.NativeErrorCode);
        Assert.True(ex.RecoveryAttempted);
        Assert.Same(inner, ex.InnerException);

        var sanitized = new GpuMemoryAllocationException(
            "Fallback metadata.",
            GpuAllocationFailureKind.FragmentedPool,
            "   ",
            requestedBytes: -42L);
        Assert.Equal("Unknown", sanitized.BackendName);
        Assert.Equal(0L, sanitized.RequestedBytes);
        Assert.Equal(0, sanitized.NativeErrorCode);
        Assert.False(sanitized.RecoveryAttempted);
    }

    [Fact]
    public void AdaptivePreviewQualityReductionRemainsDisabledByDefaultUnlessOptedIn()
    {
        Assert.False(MemoryPressurePolicy.Default.AllowAdaptivePreviewQualityReduction);

        static void VerifyAcrossLevels(MemoryPressurePolicy? policy, bool expectedFlag)
        {
            var time = new FakeTimeProvider();
            var sensor = new StubSystemMemorySensor(time) { SystemMemoryLoadPercent = 30.0 };
            using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 512L * MiB });
            using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, policy, time);

            Assert.Equal(expectedFlag, coordinator.CurrentDirectives.AllowAdaptivePreviewQualityReduction);

            foreach (double load in new[] { 30.0, 66.0, 80.0, 92.0 })
            {
                sensor.SystemMemoryLoadPercent = load;
                var directives = coordinator.EvaluateAndApplyPressure();
                Assert.Equal(expectedFlag, directives.AllowAdaptivePreviewQualityReduction);
            }
        }

        VerifyAcrossLevels(null, expectedFlag: false);
        VerifyAcrossLevels(new MemoryPressurePolicy { AllowAdaptivePreviewQualityReduction = true }, expectedFlag: true);
    }

    private static bool TryCreateLiveDevice(
        string backend,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IShaderPreviewDevice? device,
        out string? unavailableReason)
    {
        device = null;
        unavailableReason = null;

        if (backend == "DX11")
        {
            if (!OperatingSystem.IsWindows())
            {
                unavailableReason = "Direct3D 11 requires Windows.";
                return false;
            }
            Assert.True(D3D11PreviewDevice.IsSupportedOnCurrentHost(), "Direct3D 11 must be supported on Windows.");
            device = new D3D11PreviewDevice();
            return true;
        }

        if (backend == "Vulkan")
        {
            if (VulkanPreviewDevice.IsAvailable(out var hwReason, forceSoftware: false))
            {
                device = new VulkanPreviewDevice(forceSoftware: false);
                return true;
            }
            if (VulkanPreviewDevice.IsAvailable(out var swReason, forceSoftware: true))
            {
                device = new VulkanPreviewDevice(forceSoftware: true);
                return true;
            }
            unavailableReason = $"hardware: {hwReason}; software: {swReason}";
            return false;
        }

        if (backend == "OpenGL")
        {
            if (!OpenGlOffscreenContext.IsAvailable(out var glReason))
            {
                unavailableReason = glReason;
                return false;
            }
            device = new OpenGlPreviewDevice();
            return true;
        }

        throw new ArgumentOutOfRangeException(nameof(backend), backend, "Unknown preview backend.");
    }

    private static void AssertConsistentMetrics(IShaderPreviewDevice device, GpuMemoryCategoryBreakdown detailed)
    {
        var legacy = device.CaptureMemoryMetrics();
        Assert.Equal(detailed.LogicalBufferGroupBytes, legacy.BufferBytes);
        Assert.Equal(detailed.LogicalTextureGroupBytes, legacy.TextureBytes);
        Assert.Equal(detailed.StagingBuffersBytes, legacy.StagingBytes);
        Assert.Equal(detailed.PersistentlyMappedBytes, legacy.PersistentlyMappedBytes);
        Assert.Equal(detailed.ManagedBufferBytes, legacy.ManagedBufferBytes);
        Assert.Equal(
            detailed.TotalTrackedDeviceBytes,
            detailed.LogicalBufferGroupBytes
                + detailed.LogicalTextureGroupBytes
                + detailed.StagingBuffersBytes
                + detailed.PipelineCachesBytes);
    }

    private static GpuMemoryCategory FindIncreasedCategory(
        GpuMemoryCategoryBreakdown before,
        GpuMemoryCategoryBreakdown after,
        long expectedDelta,
        bool excludeComputeTex)
    {
        foreach (var category in GpuMemoryCategoryInfo.All)
        {
            if (after.GetBytes(category) - before.GetBytes(category) == expectedDelta)
            {
                if (!excludeComputeTex || category != GpuMemoryCategory.ComputeResources || after.ComputeTextureBytes - before.ComputeTextureBytes == expectedDelta)
                {
                    return category;
                }
            }
        }

        throw new InvalidOperationException($"Could not locate category delta of {expectedDelta} bytes.");
    }

    private static void AssertSolidRgba(byte[] pixels, int width, int height, byte r, byte g, byte b, byte a)
    {
        int expectedLength = checked(width * height * 4);
        Assert.Equal(expectedLength, pixels.Length);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(r, pixels[i]);
            Assert.Equal(g, pixels[i + 1]);
            Assert.Equal(b, pixels[i + 2]);
            Assert.Equal(a, pixels[i + 3]);
        }
    }
}
