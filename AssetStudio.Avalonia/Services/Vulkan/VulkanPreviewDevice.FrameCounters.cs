using System;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanFrameCounters
{
    public int MdiGroups { get; init; }
    public int MdiCommands { get; init; }
    public bool IndirectCountActive { get; init; }
    public bool BindlessActive { get; init; }
    public bool DynamicRenderingActive { get; init; }
    public bool PersistentSceneHit { get; init; }
    public bool IncrementalUpdate { get; init; }
    public long PersistentSceneFullBytes { get; init; }
    public long PersistentSceneUploadBytes { get; init; }
    public int DirtyDraws { get; init; }
    public int DirtyRanges { get; init; }
    public int CompactionDispatches { get; init; }
    public bool OcclusionBypassed { get; init; }
    public double HiZRecordMs { get; init; }
    public double CullRecordMs { get; init; }
    public double CompactionRecordMs { get; init; }
    public Guid Generation { get; init; }
    public uint Epoch { get; init; }
    public ulong BatchSequence { get; init; }
    public ulong GraphicsTimeline { get; init; }
    public long AllocatedDeviceBytes { get; init; }
    public long UploadRingBytes { get; init; }
    public int UploadRingChunks { get; init; }
    public int DescriptorPools { get; init; }
    public int PendingRetirements { get; init; }
    public long PendingRetirementBytes { get; init; }
    public long ComputeSemaphoreWaits { get; init; }
    public long SynchronizationOnlySubmissions { get; init; }
    public double ComputeQueueSubmitMs { get; init; }
    public double TransferQueueSubmitMs { get; init; }
    public long GraphicsSubmissions { get; init; }
    public long ComputeSubmissions { get; init; }
    public long TransferSubmissions { get; init; }
    public long GraphicsSemaphoreWaits { get; init; }
    public long GraphicsPrimaries { get; init; }
    public long SecondaryCommandBuffers { get; init; }
    public long SecondaryIndexedDraws { get; init; }
    public long OverlappingSurfacePasses { get; init; }
    public double SurfaceRecordMs { get; init; }
    public long GpuWaits { get; init; }
    public long ImmediateSubmitCompletions { get; init; }
    public long SubmitProbes { get; init; }
    public double SubmitProbeMs { get; init; }
    public long SubmitSpinCompletions { get; init; }
    public long PendingAfterSpin => SubmitProbes - ImmediateSubmitCompletions - SubmitSpinCompletions;
    public long DrawCalls { get; init; }
    public long MultiDrawIndirectCalls { get; init; }
    public long NativeIndexedIndirectCalls { get; init; }
    public long IndirectDrawsSubmitted { get; init; }
    public long IndirectArgumentUploadBytes { get; init; }
    public long ComputeDispatches { get; init; }
    public long AsyncCullDispatches { get; init; }
    public long RenderPasses { get; init; }
    public long GraphicsPipelineBinds { get; init; }
    public long GraphicsPipelinesCreated { get; init; }
    public long ComputePipelinesCreated { get; init; }
    public long GraphicsPipelineCacheHits { get; init; }
    public long ShaderModulesCreated { get; init; }
    public long ShaderTranslations { get; init; }
    public long DescriptorSetsAllocated { get; init; }
    public long DescriptorSetsReused { get; init; }
    public long DescriptorWrites { get; init; }
    public long DescriptorShadowHits { get; init; }
    public long DynamicOffsetReuses { get; init; }
    public long DirectOffsetDraws { get; init; }
    public long UniformRepacks { get; init; }
    public long DynamicOffsetsBound { get; init; }
    public long PushDescriptorWrites { get; init; }
    public long PushConstantCalls { get; init; }
    public long BindlessUpdates { get; init; }
    public long BindlessSetVersions { get; init; }
    public long ImageBarriers { get; init; }
    public long BufferBarriers { get; init; }
    public long BarrierGroups { get; init; }
    public long DiscardMaps { get; init; }
    public long MappedBytesWritten { get; init; }
    public long AppendMaps { get; init; }
    public long BackingCreates { get; init; }
    public long BackingBytesCreated { get; init; }
    public long RedirectedUpdates { get; init; }
    public long NativeMemoryAllocations { get; init; }
    public long UploadRingAllocations { get; init; }
    public long UploadRingRequestedBytes { get; init; }
    public double WaitMs { get; init; }
    public double GraphicsQueueSubmitMs { get; init; }
    public double TargetAndPipelineMs { get; init; }
    public double DescriptorResolutionMs { get; init; }
}

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal Guid Generation { get; } = Guid.NewGuid();
    internal bool MeasureDrawStages { get; set; }
    private long _graphicsPipelineBinds, _pushConstantCalls;
    private long _mappedBytesWritten;
    private long _directBufferBarriers, _directBarrierGroups;
    private long _targetAndPipelineTicks, _descriptorResolutionTicks;
    private long _directOffsetDraws;
    private long _asyncCullDispatches;
    private uint _counterEpoch;

    // Called on the recording thread, outside wallMs. No heap queries, resource walks or timeline polls.
    internal VulkanFrameCounters CaptureFrameCounters(in VulkanFrameCounters start = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (start.Generation != Guid.Empty && (start.Generation != Generation || start.Epoch != _counterEpoch))
            throw new InvalidOperationException("Vulkan device or diagnostics were reset during frame capture.");

        const double milliseconds = 1000.0;
        double tickMs = milliseconds / Stopwatch.Frequency;
        return new VulkanFrameCounters
        {
            Generation = Generation,
            DynamicRenderingActive = _pipelines.UsesDynamicRendering,
            Epoch = _counterEpoch,
            BatchSequence = _batch.Sequence,
            GraphicsTimeline = _context.CurrentGraphicsTimelineSubmitted,
            AllocatedDeviceBytes = _context.MemoryAllocator.TotalAllocatedBytes,
            UploadRingBytes = _uploads.TotalAllocatedBytes,
            UploadRingChunks = _uploads.ChunkCount,
            DescriptorPools = _context.DescriptorPoolCount,
            PendingRetirements = _retirement.Pending,
            PendingRetirementBytes = _retirement.PendingBytes,
            ComputeSemaphoreWaits = _context.ComputeSemaphoreWaits - start.ComputeSemaphoreWaits,
            SynchronizationOnlySubmissions = _context.SynchronizationOnlySubmissions - start.SynchronizationOnlySubmissions,
            ComputeQueueSubmitMs = _context.ComputeQueueSubmitTicks * tickMs - start.ComputeQueueSubmitMs,
            TransferQueueSubmitMs = _context.TransferQueueSubmitTicks * tickMs - start.TransferQueueSubmitMs,
            GraphicsSubmissions = _context.GraphicsQueueSubmissions - start.GraphicsSubmissions,
            ComputeSubmissions = _context.ComputeQueueSubmissions - start.ComputeSubmissions,
            TransferSubmissions = _context.TransferQueueSubmissions - start.TransferSubmissions,
            GraphicsSemaphoreWaits = _context.GraphicsSemaphoreWaits - start.GraphicsSemaphoreWaits,
            GraphicsPrimaries = _context.PrimaryCommandBuffers - start.GraphicsPrimaries,
            SecondaryCommandBuffers = SecondaryCommandBuffersRecorded - start.SecondaryCommandBuffers,
            SecondaryIndexedDraws = _secondaryIndexedDraws - start.SecondaryIndexedDraws,
            OverlappingSurfacePasses = _overlappingSurfacePasses - start.OverlappingSurfacePasses,
            SurfaceRecordMs = _surfaceRecordTicks * tickMs - start.SurfaceRecordMs,
            GpuWaits = _context.GpuWaitCount - start.GpuWaits,
            ImmediateSubmitCompletions = _context.ImmediateSubmitCompletions - start.ImmediateSubmitCompletions,
            SubmitProbes = _context.SubmitProbes - start.SubmitProbes,
            SubmitProbeMs = _context.SubmitProbeTicks * tickMs - start.SubmitProbeMs,
            SubmitSpinCompletions = _context.SubmitSpinCompletions - start.SubmitSpinCompletions,
            DrawCalls = _drawCalls - start.DrawCalls,
            MultiDrawIndirectCalls = _multiDrawIndirectCalls - start.MultiDrawIndirectCalls,
            NativeIndexedIndirectCalls = NativeIndexedIndirectCalls - start.NativeIndexedIndirectCalls,
            IndirectDrawsSubmitted = _indirectDrawsSubmitted - start.IndirectDrawsSubmitted,
            IndirectArgumentUploadBytes = IndirectArgumentUploadBytes - start.IndirectArgumentUploadBytes,
            ComputeDispatches = _computeDispatches - start.ComputeDispatches,
            AsyncCullDispatches = _asyncCullDispatches - start.AsyncCullDispatches,
            RenderPasses = _renderPassesBegun - start.RenderPasses,
            GraphicsPipelineBinds = _graphicsPipelineBinds - start.GraphicsPipelineBinds,
            GraphicsPipelinesCreated = _pipelines.TotalGraphicsPipelinesCreated - start.GraphicsPipelinesCreated,
            ComputePipelinesCreated = _pipelines.TotalComputePipelinesCreated - start.ComputePipelinesCreated,
            GraphicsPipelineCacheHits = _pipelines.GraphicsPipelineCacheHits - start.GraphicsPipelineCacheHits,
            ShaderModulesCreated = _pipelines.ShaderModulesCreated - start.ShaderModulesCreated,
            ShaderTranslations = _translator.TranslationCount - start.ShaderTranslations,
            DescriptorSetsAllocated = _descriptorSetsAllocated - start.DescriptorSetsAllocated,
            DescriptorSetsReused = _descriptorSetsReused - start.DescriptorSetsReused,
            DescriptorWrites = DescriptorWrites - start.DescriptorWrites,
            DescriptorShadowHits = DescriptorShadowHits - start.DescriptorShadowHits,
            DynamicOffsetReuses = DynamicOffsetReuses - start.DynamicOffsetReuses,
            DirectOffsetDraws = _directOffsetDraws - start.DirectOffsetDraws,
            UniformRepacks = UniformRepacks - start.UniformRepacks,
            DynamicOffsetsBound = DynamicOffsetsBound - start.DynamicOffsetsBound,
            PushDescriptorWrites = PushDescriptorWrites - start.PushDescriptorWrites,
            PushConstantCalls = _pushConstantCalls - start.PushConstantCalls,
            BindlessUpdates = _bindlessDescriptorUpdates - start.BindlessUpdates,
            BindlessSetVersions = BindlessSetVersions - start.BindlessSetVersions,
            ImageBarriers = (_context.ImageBarriers + _barriers.Images) - start.ImageBarriers,
            BufferBarriers = _context.BufferBarriers + _directBufferBarriers - start.BufferBarriers,
            BarrierGroups = (_context.ImageBarriers + _context.BufferBarriers + _context.MemoryBarriers + _barriers.Calls + _directBarrierGroups) - start.BarrierGroups,
            DiscardMaps = _discardMaps - start.DiscardMaps,
            MappedBytesWritten = _mappedBytesWritten - start.MappedBytesWritten,
            AppendMaps = _appendMaps - start.AppendMaps,
            BackingCreates = _backingCreates - start.BackingCreates,
            BackingBytesCreated = _backingBytes - start.BackingBytesCreated,
            RedirectedUpdates = _redirectedUpdates - start.RedirectedUpdates,
            NativeMemoryAllocations = _context.MemoryAllocator.NativeMemoryAllocations - start.NativeMemoryAllocations,
            UploadRingAllocations = _uploads.AllocationCount - start.UploadRingAllocations,
            UploadRingRequestedBytes = _uploads.RequestedBytes - start.UploadRingRequestedBytes,
            WaitMs = _context.WaitTicks * tickMs - start.WaitMs,
            GraphicsQueueSubmitMs = _context.GraphicsQueueSubmitTicks * tickMs - start.GraphicsQueueSubmitMs,
            TargetAndPipelineMs = _targetAndPipelineTicks * tickMs - start.TargetAndPipelineMs,
            DescriptorResolutionMs = _descriptorResolutionTicks * tickMs - start.DescriptorResolutionMs,
        };
    }
}
