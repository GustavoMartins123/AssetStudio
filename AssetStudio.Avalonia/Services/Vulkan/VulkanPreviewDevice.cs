using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;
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
    long NativeSpirVModulesLoaded);

/// <summary>
/// Cross-platform native Vulkan 1.1+ offscreen <see cref="IShaderPreviewDevice"/> implementation
/// with zero-conversion SPIR-V shader execution via <c>vkCreateShaderModule</c>, deterministic
/// off-frame DXBC/GLSL translation, batched command recording with render-pass coalescing,
/// real capability-gated bindless descriptor indexing, and Multi-Draw Indirect.
/// </summary>
internal sealed unsafe partial class VulkanPreviewDevice : IShaderPreviewDevice
{
    private const uint SpirVHeaderMagic = 0x07230203u;
    private const int DummyBufferBytes = 65536;

    private readonly VulkanShaderTranslator _translator;
    private readonly VulkanShaderTargetProfile _shaderTargetProfile;
    private readonly VulkanContext _context;
    private readonly DeviceDispatch _dev;
    internal string AdapterName => _caps.DeviceName;

    internal PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long buffers = _dummyBuffer == 0 ? 0 : DummyBufferBytes;
        long mapped = 0;
        foreach (var buffer in _buffers.Values)
        {
            long bytes = checked((long)buffer.AllocatedSize);
            buffers += bytes;
            if (buffer.MappedPtr != null) mapped += bytes;
            if (buffer.BackingRing != null)
            {
                for (int i = 0; i < buffer.BackingRing.Count; i++)
                {
                    var slice = buffer.BackingRing[i];
                    if (slice.Buffer != buffer.Buffer)
                    {
                        buffers += checked((long)slice.AllocatedSize);
                        if (slice.MappedPtr != null) mapped += checked((long)slice.AllocatedSize);
                    }
                }
            }
        }
        foreach (var buffer in _computeBuffers.Values)
        {
            buffers += buffer.ByteSize;
            if (buffer.MappedPtr != null) mapped += buffer.ByteSize;
        }
        foreach (var buffer in _indirectBuffers.Values)
        {
            long bytes = (long)buffer.Capacity * IndirectStride;
            buffers += bytes;
            if (buffer.MappedPtr != null) mapped += bytes;
        }
        foreach (var buffer in _appendBuffers.Values)
            buffers += (long)buffer.Capacity * buffer.ElementStride + sizeof(uint);

        long textures = _dummyStorageTexture == null ? 0 : TextureBytes(_dummyStorageTexture);
        foreach (var texture in _dummyTextures.Values) textures += TextureBytes(texture);
        foreach (var texture in _textures.Values) textures += TextureBytes(texture);
        foreach (var texture in _deferredDestroyTextures) textures += TextureBytes(texture);
        long staging = _readbackCapacity;
        foreach (var slot in _asyncReadbacks)
        {
            staging += slot.Capacity;
            if (slot.TemporaryTextures != null)
                foreach (var texture in slot.TemporaryTextures) textures += TextureBytes(texture);
        }
        return new(buffers, textures, staging, mapped + staging, 0);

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
    internal GpuFrameProfiler? ActiveProfiler
    {
        get => _context.ActiveProfiler;
        set => _context.ActiveProfiler = value;
    }
    private readonly List<VulkanCommandLane>?[] _recordersBySlot = new List<VulkanCommandLane>?[VulkanContext.CommandRingSlots];
    private VulkanCommandLane? _computeLane;
    private List<(ulong Pool, ulong Set)>? _pendingComputeSets;
    private ulong _readbackBuffer, _readbackMemory;
    private void* _readbackMappedPtr;
    private int _readbackCapacity;
    private readonly VkPhysicalDeviceLimits _limits;
    private readonly VulkanContextCapabilities _caps;

    private int _nextHandleId = 1;
    private const int IndirectStride = 5 * sizeof(uint);
    private readonly Dictionary<int, IndirectBuffer> _indirectBuffers = new();
    private sealed class IndirectBuffer(ulong buffer, VulkanMemoryAllocation allocation, int capacity)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public void* MappedPtr { get; set; } = allocation.MappedPtr;
        public int Capacity { get; } = capacity;
        public int Written { get; set; }
        public ulong LastUsedInBatchSeq { get; set; }
    }

    // Per-command-slot host-coherent bump-allocated upload/CB ring (lazy, dynamically growing with zero artificial caps)
    private sealed class UploadRingChunk(ulong buffer, VulkanMemoryAllocation allocation, ulong size)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public ulong Size { get; } = size;
        public void* MappedPtr => Allocation.MappedPtr;
        public ulong Cursor;
    }

    private sealed class SlotUploadRing
    {
        public List<UploadRingChunk> Chunks { get; } = new();
        public int ActiveChunkIndex;
    }

    private const ulong DefaultUploadRingChunkBytes = 4UL * 1024UL * 1024UL;
    private readonly SlotUploadRing[] _uploadRingsBySlot;
    private readonly ulong _uboOffsetAlignment;

    // Deferred resource retirement queue (drains automatically when command slot fences complete, zero vkDeviceWaitIdle)
    private enum DeferredDestroyKind : byte
    {
        Buffer,
        Texture,
        Sampler,
        GraphicsPipeline,
        ComputePipeline,
        Framebuffer
    }

    private readonly struct DeferredDestroyEntry
    {
        public DeferredDestroyKind Kind { get; init; }
        public ulong LastUsedBatchSeq { get; init; }
        public ulong Handle { get; init; }
        public VulkanMemoryAllocation Allocation { get; init; }
        public VkTextureResource? Texture { get; init; }
        public VkGraphicsPipelineResource? GraphicsPipeline { get; init; }
        public VkComputePipelineResource? ComputePipeline { get; init; }
    }

    private readonly List<DeferredDestroyEntry> _deferredDestroys = new();
    private readonly List<VkTextureResource> _texturesWithPendingClear = new();
    private uint[] _shadowDynamicOffsets = new uint[32];
    private int _shadowDynamicOffsetCount;
    private uint[] _scratchDynamicOffsets = new uint[32];
    private VkImageMemoryBarrier[] _scratchImageBarriers = new VkImageMemoryBarrier[32];
    private int _deferredDestroyEnqueuedCount;
    private int _deferredDestroyReclaimedCount;
    private long _coalescedBarrierCalls;

    private readonly Dictionary<int, VkBufferResource> _buffers = new();
    private readonly Dictionary<int, VkComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, VkAppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, VkTextureResource> _textures = new();
    private readonly Dictionary<int, VkSamplerResource> _samplers = new();
    private readonly Dictionary<int, VkGraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, VkComputePipelineResource> _computePipelines = new();

    // Cached render passes & framebuffers (zero per-draw allocation)
    private readonly Dictionary<RenderPassKey, ulong> _renderPasses = new();
    private readonly Dictionary<FramebufferKey, ulong> _framebufferCache = new();

    // Deferred primary command buffer batching & render-pass coalescing state
    private bool _batchOpen;
    private nint _batchCmd;
    private ulong _batchSeq = 1;
    private bool _inRenderPass;
    private ulong _activeRpHandle;
    private ulong _activeFbHandle;
    private uint _activeFbWidth, _activeFbHeight, _activeFbLayers;
    private ulong _shadowBoundPipeline;
    private VkViewport _shadowViewport;
    private bool _hasShadowViewport;
    private VkRect2D _shadowScissor;
    private bool _hasShadowScissor;
    private byte _shadowStencilRef;
    private bool _hasShadowStencilRef;
    private float _shadowDepthBiasUnits, _shadowDepthBiasFactor;
    private bool _hasShadowDepthBias;
    private ulong _shadowIndexBuffer, _shadowIndexOffset;
    private uint _shadowIndexType;
    private bool _hasShadowIndex;
    private readonly ulong[] _shadowVertexBuffers = new ulong[8];
    private readonly ulong[] _shadowVertexOffsets = new ulong[8];
    private int _shadowVertexCount;
    private ulong[] _shadowDescriptorSets = new ulong[32];
    private ulong _shadowDescriptorPipelineLayout;
    private int _shadowDescriptorSetCount;
    private ulong _shadowDescriptorPipeline;
    private ulong _shadowDescriptorGen;
    private ulong _bindingGeneration = 1;
    private ulong _bindlessBindingGeneration = 1;
    private ulong _recordersLastUsedBatchSeq;

    // Reusable per-draw scratch storage (eliminates per-draw heap allocations)
    private VkDescriptorBufferInfo[] _scratchBufInfos = new VkDescriptorBufferInfo[64];
    private VkDescriptorImageInfo[] _scratchImgInfos = new VkDescriptorImageInfo[64];
    private VkWriteDescriptorSet[] _scratchWrites = new VkWriteDescriptorSet[32];
    private readonly List<VkTextureResource> _scratchSampledTextures = new(32);
    private readonly List<VkTextureResource> _scratchStorageTextures = new(16);
    private readonly VkTextureResource[] _scratchColorTargets = new VkTextureResource[8];
    private readonly ulong[] _scratchAttachmentViews = new ulong[9];
    private readonly ulong[] _scratchDescriptorSets = new ulong[32];
    private readonly List<VkTextureResource> _deferredDestroyTextures = new();
    private readonly Dictionary<BatchDescriptorKey, ulong> _batchDescriptorCache = new();
    private readonly List<ulong> _batchDescriptorKeyScratch = new(64);

    // Performance & verification telemetry
    private long _drawCalls;
    private long _multiDrawIndirectCalls;
    private long _indirectDrawsSubmitted;
    private long _computeDispatches;
    private long _renderPassesBegun;
    private long _pipelinesCreatedDuringDraw;
    private long _descriptorSetsAllocated;
    private long _descriptorSetsReused;
    private long _bindlessDescriptorUpdates;
    private long _framebuffersCreated;

    // Dummy fallback resources for optional/unbound shader descriptors
    private ulong _defaultSampler;
    private ulong _dummyBuffer;
    private VulkanMemoryAllocation _dummyBufferAlloc;
    private readonly Dictionary<ShaderPreviewTextureDimension, VkTextureResource> _dummyTextures = new();
    private VkTextureResource? _dummyStorageTexture;

    // Active pass & binding state
    private PreviewRenderPassDesc _activeRenderPass;
    private VkGraphicsPipelineResource? _activeGraphicsPipeline;
    private VkComputePipelineResource? _activeComputePipeline;
    private readonly BoundVertexStream[] _boundVertexStreams = new BoundVertexStream[8];
    private int _boundVertexStreamCount;
    private VkBufferResource? _boundIndexBuffer;
    private int _boundIndexByteOffset;
    private PreviewPrimitiveTopology _activeTopology = PreviewPrimitiveTopology.TriangleList;

    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundConstantBuffer> _boundConstantBuffers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuTextureHandle> _boundTextures = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), int> _boundTextureMips = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuSamplerHandle> _boundSamplers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundStructuredSource> _boundStructuredBuffers = new();
    private readonly Dictionary<int, GpuComputeBufferHandle> _boundComputeOutputBuffers = new();
    private readonly Dictionary<int, GpuTextureHandle> _boundComputeOutputTextures = new();
    private readonly Dictionary<int, int> _boundComputeOutputMips = new();
    private readonly Dictionary<int, GpuIndirectBufferHandle> _boundComputeOutputIndirects = new();

    private bool _disposed;

    public string BackendName { get; }
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Vulkan;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal VulkanContextCapabilities ContextCapabilities => _caps;
    internal VulkanZeroCopyCapabilities ZeroCopyCapabilities => _context.ZeroCopyCapabilities;
    internal VulkanShaderTargetProfile ShaderTargetProfile => _shaderTargetProfile;
    internal VulkanShaderTranslator ShaderTranslator => _translator;

    internal VulkanDeviceStats Stats => new(
        Submissions: _context.SubmissionCount,
        GpuWaits: _context.GpuWaitCount,
        DrawCalls: _drawCalls,
        MultiDrawIndirectCalls: _multiDrawIndirectCalls,
        IndirectDrawsSubmitted: _indirectDrawsSubmitted,
        ComputeDispatches: _computeDispatches,
        RenderPassesBegun: _renderPassesBegun,
        PipelinesCreatedDuringDraw: _pipelinesCreatedDuringDraw,
        DescriptorSetsAllocated: _descriptorSetsAllocated,
        DescriptorSetsReused: _descriptorSetsReused,
        BindlessDescriptorUpdates: _bindlessDescriptorUpdates,
        FramebuffersCreated: _framebuffersCreated,
        ShaderTranslations: _translator.TranslationCount,
        ShaderTranslationCacheHits: _translator.CacheHitCount,
        NativeSpirVModulesLoaded: _translator.NativeSpirVCount);

    internal void ResetStats()
    {
        _context.ResetCounters();
        _translator.ResetCounters();
        _drawCalls = 0;
        _multiDrawIndirectCalls = 0;
        _indirectDrawsSubmitted = 0;
        _computeDispatches = 0;
        _renderPassesBegun = 0;
        _pipelinesCreatedDuringDraw = 0;
        _descriptorSetsAllocated = 0;
        _descriptorSetsReused = 0;
        _bindlessDescriptorUpdates = 0;
        _framebuffersCreated = 0;
    }

    internal VulkanPreviewDevice() : this(new VulkanContextOptions(ForceSoftware: null))
    {
    }

    internal VulkanPreviewDevice(bool? forceSoftware) : this(new VulkanContextOptions(ForceSoftware: forceSoftware))
    {
    }

    internal VulkanPreviewDevice(VulkanContextOptions options)
    {
        _context = VulkanContext.Create(options);
        _dev = _context.Api;
        _caps = _context.Capabilities;
        _uploadRingsBySlot = new SlotUploadRing[VulkanContext.CommandRingSlots];
        for (int i = 0; i < VulkanContext.CommandRingSlots; i++)
        {
            _uploadRingsBySlot[i] = new SlotUploadRing();
        }
        _context.OnSlotCompleted = OnContextSlotCompleted;

        VkPhysicalDeviceProperties physProps = default;
        _context.InstanceApi.GetPhysicalDeviceProperties(_context.PhysicalDevice, &physProps);
        _limits = physProps.Limits;
        VkPhysicalDeviceFeatures supportedFeatures = default;
        _context.InstanceApi.GetPhysicalDeviceFeatures(_context.PhysicalDevice, &supportedFeatures);
        int uboAlignment = (int)Math.Clamp(physProps.Limits.MinUniformBufferOffsetAlignment, 16UL, 4096UL);
        _uboOffsetAlignment = Math.Max(16UL, physProps.Limits.MinUniformBufferOffsetAlignment);

        _shaderTargetProfile = VulkanShaderTargetProfile.FromCapabilities(_caps, supportedFeatures.ImageCubeArray != 0);
        _translator = new VulkanShaderTranslator(_shaderTargetProfile);

        BackendName = $"Vulkan {_caps.ApiMajor}.{_caps.ApiMinor}";
        Capabilities = new PreviewDeviceCapabilities(
            SupportsCompute: _caps.SupportsCompute,
            SupportsAppendBuffer: _caps.SupportsFragmentStoresAndAtomics,
            SupportsVertexRenderTargetArrayIndex: _caps.SupportsShaderOutputLayer,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: _caps.SupportsTextureCompressionBc,
            SupportsRgtc: _caps.SupportsTextureCompressionBc,
            SupportsBptc: _caps.SupportsTextureCompressionBc,
            MaxMsaaSamples: _caps.MaxMsaaSamples,
            IsSoftwareRenderer: _caps.IsSoftwareRenderer,
            SupportsNativeSpirV: true,
            SupportsNativeDxil: false,
            SupportsSeparateSamplers: true,
            MaxColorAttachments: Math.Min(8, _caps.MaxColorAttachments),
            SupportsConstantBufferRange: true,
            ConstantBufferOffsetAlignment: uboAlignment,
            SupportsMapNoOverwriteCb: true,
            SupportsInstancedDrawing: true,
            SupportsIndirectDrawing: true,
            SupportsIndex16: true,
            SupportsIndexBufferOffset: true,
            MaxMultiDrawIndirectCount: _caps.MaxDrawIndirectCount,
            MaxBindlessTextures: _caps.MaxBindlessTextures,
            SupportsIndirectCount: _caps.DrawIndirectCount,
            SupportsAsyncCompute: _caps.AsyncCompute,
            SupportsParallelRecording: true,
            SupportsPartiallyBoundDescriptors: _caps.SupportsPartiallyBoundDescriptors,
            SupportsUpdateAfterBindDescriptors: _caps.SupportsUpdateAfterBindSampledImages,
            SupportsVariableDescriptorCount: _caps.SupportsVariableDescriptorCount,
            SupportsZeroCopyPresentation: _caps.SupportsZeroCopyPresentation,
            ZeroCopyHandleType: _caps.ZeroCopyHandleType,
            SupportsZeroCopyExternalSemaphores: _caps.SupportsZeroCopyExternalSemaphores);

        try
        {
            using (_context.EnterScope())
            {
                InitializeFallbackResources();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool IsAvailable() => VulkanContext.IsAvailable(out _);

    internal static bool IsAvailable(out string? reason, bool? forceSoftware = null) =>
        VulkanContext.IsAvailable(out reason, forceSoftware);

    public IDisposable EnterContextScope() => _context.EnterScope();

    private void InitializeFallbackResources()
    {
        var samplerInfo = new VkSamplerCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
            MagFilter = VK_FILTER_LINEAR,
            MinFilter = VK_FILTER_LINEAR,
            MipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR,
            AddressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            AddressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            AddressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            MaxAnisotropy = 1f,
            CompareOp = VK_COMPARE_OP_ALWAYS,
            MaxLod = VK_LOD_CLAMP_NONE,
            BorderColor = VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
        };
        ulong sampler = 0;
        CheckResult(_dev.CreateSampler(_context.Device, &samplerInfo, null, &sampler), "vkCreateSampler(Default)");
        _defaultSampler = sampler;

        _context.CreateBufferSuballocated(
            DummyBufferBytes,
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out _dummyBuffer,
            out _dummyBufferAlloc);
        new Span<byte>(_dummyBufferAlloc.MappedPtr, DummyBufferBytes).Clear();

        byte[] whitePixel = [255, 255, 255, 255];
        byte[] cubeWhite = new byte[6 * 4];
        for (int i = 0; i < cubeWhite.Length; i++) cubeWhite[i] = 255;

        _dummyTextures[ShaderPreviewTextureDimension.Texture2D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            whitePixel,
            default);
        _dummyTextures[ShaderPreviewTextureDimension.Texture2DArray] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 1),
            whitePixel,
            default);
        _dummyTextures[ShaderPreviewTextureDimension.Cube] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube, ArraySize: 6),
            cubeWhite,
            default);
        VkPhysicalDeviceFeatures supportedFeatures = default;
        _context.InstanceApi.GetPhysicalDeviceFeatures(_context.PhysicalDevice, &supportedFeatures);
        if (supportedFeatures.ImageCubeArray != 0)
        {
            Span<PreviewTextureSubresource> cubeSubs =
            [
                new(0, 4, 4, 4), new(4, 4, 4, 4), new(8, 4, 4, 4),
                new(12, 4, 4, 4), new(16, 4, 4, 4), new(20, 4, 4, 4)
            ];
            _dummyTextures[ShaderPreviewTextureDimension.TextureCubeArray] = CreateTextureResourceInternal(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray, ArraySize: 6),
                cubeWhite,
                cubeSubs);
        }
        _dummyTextures[ShaderPreviewTextureDimension.Texture3D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 1),
            whitePixel,
            default);

        _dummyStorageTexture = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess),
            whitePixel,
            default);
    }

    // -------------------------------------------------------------------------
    // Batch Command Recording & Persistent Mapping Helpers
    // -------------------------------------------------------------------------

    private nint EnsureBatchRecording()
    {
        if (!_batchOpen)
        {
            WaitForCompute();
            _batchCmd = _context.BeginOneShot();
            _batchOpen = true;
        }
        return _batchCmd;
    }

    private void EndActiveRenderPass()
    {
        if (!_inRenderPass)
        {
            return;
        }
        _dev.CmdEndRenderPass(_batchCmd);
        _inRenderPass = false;
        _activeRpHandle = 0;
        _activeFbHandle = 0;
        _activeFbWidth = _activeFbHeight = _activeFbLayers = 0;
        ResetRenderPassShadowState();
    }

    private void ResetRenderPassShadowState()
    {
        _shadowBoundPipeline = 0;
        _hasShadowViewport = false;
        _hasShadowScissor = false;
        _hasShadowStencilRef = false;
        _hasShadowDepthBias = false;
        _hasShadowIndex = false;
        _shadowIndexBuffer = 0;
        _shadowIndexOffset = 0;
        _shadowIndexType = 0;
        _shadowVertexCount = 0;
        _shadowDescriptorPipelineLayout = 0;
        _shadowDescriptorSetCount = 0;
        _shadowDynamicOffsetCount = 0;
        _shadowDescriptorPipeline = 0;
        _shadowDescriptorGen = 0;
    }

    internal void FlushPendingCommands() => SubmitPendingCommands(waitForCompletion: true);

    internal void SubmitOffscreenFrame() => SubmitPendingCommands(waitForCompletion: false);

    internal int DeferredDestroyPendingCount => _deferredDestroys.Count;
    internal int DeferredDestroyEnqueuedCount => _deferredDestroyEnqueuedCount;
    internal int DeferredDestroyReclaimedCount => _deferredDestroyReclaimedCount;
    internal long CoalescedBarrierCalls => _coalescedBarrierCalls;
    internal VulkanMemoryAllocator MemoryAllocator => _context.MemoryAllocator;
    internal bool TrySavePipelineCache(string? pathOverride = null) => _context.TrySavePipelineCache(pathOverride);
    internal bool TrySavePipelineCacheIfDirty(string? pathOverride = null) => _context.TrySavePipelineCacheIfDirty(pathOverride);
    internal bool IsPipelineCacheDirty => _context.IsPipelineCacheDirty;

    internal int TrimUnusedMemory()
    {
        if (_disposed)
        {
            return 0;
        }

        using (_context.EnterScope())
        {
            _context.PollCompletedSlots();
            DrainDeferredDestroys(forceAll: false);
            return _context.TrimEmptyMemorySlabs();
        }
    }

    private void OnContextSlotCompleted(int completedSlot, ulong completedBatchSeq)
    {
        // Reset the completed slot's upload ring cursors after persisting any mutable CB still pointing into it.
        var ring = _uploadRingsBySlot[completedSlot];
        if (ring.Chunks.Count > 0)
        {
            PersistRingBackedBuffersForSlot(completedSlot);
            for (int i = 0; i < ring.Chunks.Count; i++)
            {
                ring.Chunks[i].Cursor = 0;
            }
            ring.ActiveChunkIndex = 0;
        }
        DrainDeferredDestroys(forceAll: false);
    }

    private void PersistRingBackedBuffersForSlot(int completedSlot)
    {
        foreach (var buf in _buffers.Values)
        {
            if (buf.RingActiveSlot == completedSlot && buf.RingActiveBuffer != 0)
            {
                if (buf.MappedPtr != null && buf.RingMappedPtr != null && buf.RingDataBytes > 0)
                {
                    int copyLen = Math.Min(buf.RingDataBytes, checked((int)buf.AllocatedSize));
                    new ReadOnlySpan<byte>(buf.RingMappedPtr, copyLen).CopyTo(new Span<byte>(buf.MappedPtr, copyLen));
                }
                buf.RingActiveSlot = -1;
                buf.RingActiveBuffer = 0;
                buf.RingActiveOffset = 0;
                buf.RingMappedPtr = null;
                buf.RingDataBytes = 0;
                _bindingGeneration++;
            }
        }
    }

    private readonly struct UploadRingSlice(ulong buffer, ulong offset, nint mappedAddress, int slot)
    {
        public ulong Buffer { get; } = buffer;
        public ulong Offset { get; } = offset;
        public nint MappedAddress { get; } = mappedAddress;
        public void* MappedPtr => (void*)MappedAddress;
        public int Slot { get; } = slot;
    }

    private UploadRingSlice AllocateUploadRingSlice(ulong byteCount, ulong alignment)
    {
        int slot = _context.PrepareCommandSlot();
        var ring = _uploadRingsBySlot[slot];
        ulong reqSize = Math.Max(4UL, byteCount);
        ulong reqAlign = Math.Max(16UL, alignment);

        for (int i = ring.ActiveChunkIndex; i < ring.Chunks.Count; i++)
        {
            var chunk = ring.Chunks[i];
            ulong aligned = AlignUp(chunk.Cursor, reqAlign);
            if (aligned + reqSize <= chunk.Size)
            {
                chunk.Cursor = aligned + reqSize;
                ring.ActiveChunkIndex = i;
                return new UploadRingSlice(chunk.Buffer, aligned, (nint)((byte*)chunk.MappedPtr + aligned), slot);
            }
        }

        ulong chunkBytes = Math.Max(DefaultUploadRingChunkBytes, AlignUp(reqSize, reqAlign));
        if (ring.Chunks.Count > 0)
        {
            ulong prev = ring.Chunks[^1].Size;
            chunkBytes = Math.Max(chunkBytes, Math.Min(prev * 2UL, 64UL * 1024UL * 1024UL));
        }

        const uint ringUsage =
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT |
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT |
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT |
            VK_BUFFER_USAGE_VERTEX_BUFFER_BIT |
            VK_BUFFER_USAGE_INDEX_BUFFER_BIT;
        _context.CreateBufferSuballocated(
            chunkBytes,
            ringUsage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buf,
            out var alloc);
        var newChunk = new UploadRingChunk(buf, alloc, chunkBytes)
        {
            Cursor = reqSize
        };
        ring.Chunks.Add(newChunk);
        ring.ActiveChunkIndex = ring.Chunks.Count - 1;
        return new UploadRingSlice(newChunk.Buffer, 0UL, (nint)newChunk.MappedPtr, slot);
    }

    private void EnqueueDeferredDestroy(DeferredDestroyEntry entry)
    {
        _deferredDestroyEnqueuedCount++;
        bool inUse = (_batchOpen && entry.LastUsedBatchSeq == _batchSeq)
            || _context.IsBatchSeqInFlight(entry.LastUsedBatchSeq);
        if (!inUse)
        {
            ExecuteDeferredDestroy(in entry);
            _deferredDestroyReclaimedCount++;
            return;
        }
        _deferredDestroys.Add(entry);
    }

    private void DrainDeferredDestroys(bool forceAll)
    {
        if (_deferredDestroys.Count == 0)
        {
            return;
        }
        int write = 0;
        for (int i = 0; i < _deferredDestroys.Count; i++)
        {
            var entry = _deferredDestroys[i];
            bool inUse = !forceAll && (
                (_batchOpen && entry.LastUsedBatchSeq == _batchSeq) ||
                _context.IsBatchSeqInFlight(entry.LastUsedBatchSeq));
            if (inUse)
            {
                _deferredDestroys[write++] = entry;
            }
            else
            {
                ExecuteDeferredDestroy(in entry);
                _deferredDestroyReclaimedCount++;
            }
        }
        if (write < _deferredDestroys.Count)
        {
            _deferredDestroys.RemoveRange(write, _deferredDestroys.Count - write);
        }
    }

    private void ExecuteDeferredDestroy(in DeferredDestroyEntry entry)
    {
        switch (entry.Kind)
        {
            case DeferredDestroyKind.Buffer:
                if (entry.Handle != 0) _dev.DestroyBuffer(_context.Device, entry.Handle, null);
                if (entry.Allocation.IsValid) _context.FreeSuballocation(entry.Allocation);
                break;
            case DeferredDestroyKind.Texture:
                if (entry.Texture != null) DestroyTextureResource(entry.Texture);
                break;
            case DeferredDestroyKind.Sampler:
                if (entry.Handle != 0) _dev.DestroySampler(_context.Device, entry.Handle, null);
                break;
            case DeferredDestroyKind.GraphicsPipeline:
                if (entry.GraphicsPipeline != null) DestroyGraphicsPipelineResources(entry.GraphicsPipeline);
                break;
            case DeferredDestroyKind.ComputePipeline:
                if (entry.ComputePipeline != null) DestroyComputePipelineResources(entry.ComputePipeline);
                break;
            case DeferredDestroyKind.Framebuffer:
                if (entry.Handle != 0) _dev.DestroyFramebuffer(_context.Device, entry.Handle, null);
                break;
        }
    }

    private void DestroyGraphicsPipelineResources(VkGraphicsPipelineResource gp)
    {
        foreach (var pbs in gp.PersistentBindlessSets)
        {
            if (pbs != null) _context.FreeDescriptorSet(pbs.Pool, pbs.Set);
        }
        foreach (ulong pipe in gp.CompiledVariants.Values)
        {
            if (pipe != 0) _dev.DestroyPipeline(_context.Device, pipe, null);
        }
        if (gp.PipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, gp.PipelineLayout, null);
        foreach (ulong dsl in gp.SetLayouts)
        {
            if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
        }
        foreach (var st in gp.Stages)
        {
            if (st.Module != 0) _dev.DestroyShaderModule(_context.Device, st.Module, null);
        }
    }

    private void DestroyComputePipelineResources(VkComputePipelineResource cp)
    {
        foreach (var pbs in cp.PersistentBindlessSets)
        {
            if (pbs != null) _context.FreeDescriptorSet(pbs.Pool, pbs.Set);
        }
        if (cp.Pipeline != 0) _dev.DestroyPipeline(_context.Device, cp.Pipeline, null);
        if (cp.PipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, cp.PipelineLayout, null);
        foreach (ulong dsl in cp.SetLayouts)
        {
            if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
        }
        if (cp.Stage.Module != 0) _dev.DestroyShaderModule(_context.Device, cp.Stage.Module, null);
    }

    private void MaterializeAllPendingClears()
    {
        if (_texturesWithPendingClear.Count == 0)
        {
            return;
        }
        for (int i = _texturesWithPendingClear.Count - 1; i >= 0; i--)
        {
            MaterializePendingClear(_texturesWithPendingClear[i]);
        }
        _texturesWithPendingClear.Clear();
    }

    private void MaterializePendingClear(VkTextureResource tex)
    {
        if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
        {
            return;
        }

        if (tex.HasPendingColorClear)
        {
            NumericsVector4 color = tex.PendingColorClearValue;
            tex.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(tex);
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                ClearMsaaColorTarget(tex, color);
            }
            else
            {
                ExecuteImmediateColorClear(tex, color, arraySlice: -1, mipLevel: 0, clearAllMips: true);
            }
        }

        if (tex.HasPendingDepthClear)
        {
            float depthVal = tex.PendingDepthClearValue;
            bool clearStencil = tex.PendingDepthClearStencil;
            tex.HasPendingDepthClear = false;
            _texturesWithPendingClear.Remove(tex);
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                ClearMsaaDepthTarget(tex, depthVal);
            }
            else
            {
                ExecuteImmediateDepthClear(tex, depthVal, clearStencil);
            }
        }
    }

    private void SubmitPendingCommands(bool waitForCompletion)
    {
        if (!_batchOpen && _texturesWithPendingClear.Count == 0)
        {
            _context.PollCompletedSlots();
            DrainDeferredDestroys(forceAll: false);
            return;
        }

        MaterializeAllPendingClears();
        if (!_batchOpen)
        {
            return;
        }

        EndActiveRenderPass();
        try
        {
            if (waitForCompletion)
                _context.EndAndSubmitOneShot(_batchSeq);
            else
                _context.EndAndSubmitOneShotAsync(_batchSeq);
        }
        finally
        {
            _batchOpen = false;
            _batchCmd = 0;
            _batchDescriptorCache.Clear();
        }
        RetireBatch();
    }

    private void RetireBatch()
    {
        if (_deferredDestroyTextures.Count > 0)
        {
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                var dt = _deferredDestroyTextures[i];
                EnqueueDeferredDestroy(new DeferredDestroyEntry
                {
                    Kind = DeferredDestroyKind.Texture,
                    LastUsedBatchSeq = _batchSeq,
                    Texture = dt
                });
            }
            _deferredDestroyTextures.Clear();
        }
        _context.PollCompletedSlots();
        DrainDeferredDestroys(forceAll: false);
        _batchSeq++;
    }

    public void Flush()
    {
        WaitForCompute();
        FlushPendingCommands();
        _context.WaitAllInFlightSubmits();
        if (_deferredDestroyTextures.Count > 0)
        {
            _context.WaitQueueIdle();
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                DestroyTextureResource(_deferredDestroyTextures[i]);
            }
            _deferredDestroyTextures.Clear();
        }
        DrainDeferredDestroys(forceAll: true);
    }

    public nint GetTextureSharedHandle(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return 0;
        }
        return (nint)tex.ExportedImage.GenerationId;
    }

    internal long GetZeroCopyGenerationId(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return 0L;
        }
        return tex.ExportedImage.GenerationId;
    }

    public bool TryExportTextureZeroCopy(GpuTextureHandle handle, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return false;
        }
        return tex.ExportedImage.TryExportHandles(_context, out exportInfo);
    }

    public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100)
    {
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex))
        {
            return false;
        }
        if (tex.ExportedImage == null)
        {
            return true;
        }
        return tex.ExportedImage.State != VulkanPresentSlotState.GlConsuming;
    }

    public void ReleaseSharedTexture(GpuTextureHandle handle) => PrepareSharedTextureForPresent(handle);

    internal void SetSharedTextureExternalSemaphoreSync(GpuTextureHandle handle, bool enabled)
    {
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return;
        }
        var exp = tex.ExportedImage;
        if (!enabled)
        {
            WaitForSharedTextureConsumer(handle);
            exp.DisableExternalSemaphoreSync();
        }
        else if (exp.HasExternalSemaphores && !exp.RenderFinishedSemaphorePendingWait)
        {
            exp.ExternalSemaphoreSyncActive = true;
        }
    }

    public void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle)
    {
        WaitForCompute();
        FlushPendingCommands();
        _context.WaitAllInFlightSubmits();
        if (!_disposed && handle.IsValid && _textures.TryGetValue(handle.Id, out var tex) && tex.ExportedImage != null)
        {
            var exp = tex.ExportedImage;
            if (exp.RenderFinishedSemaphorePendingWait)
            {
                _context.EnqueueSemaphoreWait(exp.RenderFinishedSemaphore);
                exp.RenderFinishedSemaphorePendingWait = false;
            }
            exp.DisableExternalSemaphoreSync();
        }
    }

    public void PrepareSharedTextureForPresent(GpuTextureHandle handle) => SubmitSharedTextureForPresent(handle);

    internal void WaitForSharedTextureConsumer(GpuTextureHandle handle) =>
        _ = WaitForSharedTextureConsumerIfNeeded(handle);

    internal bool WaitForSharedTextureConsumerIfNeeded(GpuTextureHandle handle)
    {
        var exp = GetTexture(handle).ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        if (!exp.AwaitPresentCompleteSemaphore) return false;
        _context.EnqueueSemaphoreWait(exp.PresentCompleteSemaphore);
        exp.AwaitPresentCompleteSemaphore = false;
        return true;
    }

    internal void DiscardSharedTexturePresentation(GpuTextureHandle handle) =>
        _ = DiscardSharedTexturePresentationAndCheckWait(handle);

    internal bool DiscardSharedTexturePresentationAndCheckWait(GpuTextureHandle handle)
    {
        var exp = GetTexture(handle).ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        bool waited = false;
        if (exp.RenderFinishedSemaphorePendingWait)
        {
            _context.EnqueueSemaphoreWait(exp.RenderFinishedSemaphore);
            exp.RenderFinishedSemaphorePendingWait = false;
            waited = true;
        }
        exp.State = VulkanPresentSlotState.Idle;
        return waited;
    }

    internal bool SubmitSharedTextureForPresent(GpuTextureHandle handle)
    {
        var tex = GetTexture(handle);
        var exp = tex.ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        if (exp.CanUseExternalSemaphoreSync && exp.RenderFinishedSemaphorePendingWait)
            throw new InvalidOperationException("The previous Vulkan presentation is still pending.");
        WaitForCompute();
        MaterializeAllPendingClears();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();

        _context.TransitionImageLayout(
            cmd,
            tex.Image,
            tex.Format.AspectMask,
            tex.CurrentLayout,
            VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            (uint)tex.Desc.MipLevels,
            tex.ArrayLayers);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        tex.LastUsedInBatchSeq = _batchSeq;

        bool useSemaphores = exp.CanUseExternalSemaphoreSync;
        ulong waitSem = useSemaphores && exp.AwaitPresentCompleteSemaphore ? exp.PresentCompleteSemaphore : 0UL;
        ulong signalSem = useSemaphores ? exp.RenderFinishedSemaphore : 0UL;

        _context.EndAndSubmitOneShotWithSync(
            waitSemaphore: waitSem,
            waitStageMask: VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
            signalSemaphore: signalSem,
            waitForFence: !useSemaphores,
            batchSeq: _batchSeq);

        if (waitSem != 0UL)
        {
            exp.AwaitPresentCompleteSemaphore = false;
        }
        if (signalSem != 0UL)
        {
            exp.RenderFinishedSemaphorePendingWait = true;
        }
        exp.State = VulkanPresentSlotState.VulkanSubmitted;

        _batchOpen = false;
        _batchCmd = 0;
        _batchDescriptorCache.Clear();

        RetireBatch();
        return useSemaphores;
    }

    public void CompleteSharedTexturePresent(GpuTextureHandle handle) =>
        CompleteSharedTexturePresent(handle, consumerSignaledExternalSemaphore: false);

    public void CompleteSharedTexturePresent(GpuTextureHandle handle, bool consumerSignaledExternalSemaphore)
    {
        if (_disposed || !handle.IsValid || !_textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return;
        }
        var exp = tex.ExportedImage;
        exp.State = VulkanPresentSlotState.GlSignaled;
        if (consumerSignaledExternalSemaphore && exp.CanUseExternalSemaphoreSync)
        {
            exp.RenderFinishedSemaphorePendingWait = false;
            exp.AwaitPresentCompleteSemaphore = true;
        }
        else
        {
            exp.DisableExternalSemaphoreSync();
        }
    }

    internal GpuTextureHandle CreateExportablePresentTexture(
        int width,
        int height,
        PreviewTextureFormat format = PreviewTextureFormat.Rgba8Unorm,
        PreviewZeroCopyHandleType? handleTypeOverride = null)
    {
        var desc = new PreviewTextureDesc(
            Width: width,
            Height: height,
            Format: format,
            Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
            SharedKeyedMutex: true);
        var res = CreateTextureResourceInternal(desc, default, default, handleTypeOverride);
        int id = _nextHandleId++;
        _textures.Add(id, res);
        return new GpuTextureHandle(id);
    }

    private void* MapMemoryPersistent(ulong memory, ulong size, string tag)
    {
        void* mapped = null;
        CheckResult(_dev.MapMemory(_context.Device, memory, 0, Math.Max(4UL, size), 0, &mapped), tag);
        if (mapped == null)
        {
            _dev.UnmapMemory(_context.Device, memory);
            throw new InvalidOperationException($"Vulkan {tag} returned a null pointer.");
        }
        return mapped;
    }

    private void UnmapMemoryPersistent(ulong memory, void* mappedPtr)
    {
        if (mappedPtr != null && memory != 0)
        {
            _dev.UnmapMemory(_context.Device, memory);
        }
    }

    // -------------------------------------------------------------------------
    // Buffers
    // -------------------------------------------------------------------------

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        if (initialData.Length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        uint usage = MapBufferUsage(kind);
        ulong allocSize = (ulong)initialData.Length;
        bool useDeviceLocal = !mutable && kind != PreviewBufferKind.Constant;

        if (useDeviceLocal)
        {
            _context.CreateBufferSuballocated(
                allocSize,
                usage | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
                out ulong devBuffer,
                out var devAlloc);
            var stage = AllocateUploadRingSlice(allocSize, 16UL);
            initialData.CopyTo(new Span<byte>(stage.MappedPtr, initialData.Length));
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            var region = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = 0, Size = allocSize };
            _dev.CmdCopyBuffer(cmd, stage.Buffer, devBuffer, 1, &region);
            EmitBufferUploadPostBarrier(cmd, devBuffer, 0, allocSize, kind);

            int devId = _nextHandleId++;
            var devRes = new VkBufferResource(devBuffer, devAlloc, kind, initialData.Length, allocSize, structureStride, mutable, usage | VK_BUFFER_USAGE_TRANSFER_DST_BIT)
            {
                LastUsedInBatchSeq = _batchSeq
            };
            _buffers.Add(devId, devRes);
            return new GpuBufferHandle(devId);
        }

        _context.CreateBufferSuballocated(
            allocSize,
            usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buffer,
            out var alloc);
        initialData.CopyTo(new Span<byte>(alloc.MappedPtr, initialData.Length));

        int id = _nextHandleId++;
        _buffers.Add(id, new VkBufferResource(buffer, alloc, kind, initialData.Length, allocSize, structureStride, mutable, usage));
        return new GpuBufferHandle(id);
    }

    private void EmitBufferUploadPostBarrier(nint cmd, ulong buffer, ulong offset, ulong size, PreviewBufferKind kind)
    {
        uint dstStage = kind switch
        {
            PreviewBufferKind.Vertex => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT,
            PreviewBufferKind.Constant => VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            PreviewBufferKind.StructuredShaderResource => VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            _ => VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT
        };
        uint dstAccess = kind switch
        {
            PreviewBufferKind.Vertex => VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_ACCESS_INDEX_READ_BIT,
            PreviewBufferKind.Constant => VK_ACCESS_UNIFORM_READ_BIT,
            PreviewBufferKind.StructuredShaderResource => VK_ACCESS_SHADER_READ_BIT,
            _ => VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_SHADER_READ_BIT
        };
        var postBarrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = dstAccess,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = buffer,
            Offset = offset,
            Size = size
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, dstStage,
            0, 0, null, 1, &postBarrier, 0, null);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        ActiveProfiler?.RecordUpload(data.Length);
        WaitForCompute();
        var res = GetBuffer(buffer);
        if (data.Length <= 0)
        {
            return;
        }

        if ((ulong)data.Length <= res.AllocatedSize)
        {
            bool usedInOpenBatch = _batchOpen && res.LastUsedInBatchSeq == _batchSeq;
            bool usedInInFlightBatch = _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq);

            // Fast zero-stall path for host-visible buffers currently referenced by the open or an in-flight batch:
            // allocate an aligned slice from the current command slot's persistently-mapped upload ring and redirect
            // the active (VkBuffer, offset) binding — ZERO FlushPendingCommands, ZERO EndActiveRenderPass, ZERO barrier!
            if (res.MappedPtr != null && (usedInOpenBatch || usedInInFlightBatch))
            {
                ulong sliceBytes = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? res.AllocatedSize
                    : (ulong)data.Length;
                ulong align = res.Kind == PreviewBufferKind.Constant ? _uboOffsetAlignment : 16UL;
                var ringSlice = AllocateUploadRingSlice(sliceBytes, align);
                data.CopyTo(new Span<byte>(ringSlice.MappedPtr, data.Length));
                if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
                {
                    int tailLen = checked((int)res.AllocatedSize - data.Length);
                    new Span<byte>((byte*)ringSlice.MappedPtr + data.Length, tailLen).Clear();
                }

                res.RingActiveSlot = ringSlice.Slot;
                res.RingActiveBuffer = ringSlice.Buffer;
                res.RingActiveOffset = ringSlice.Offset;
                res.RingMappedPtr = ringSlice.MappedPtr;
                res.RingDataBytes = checked((int)sliceBytes);
                int nextByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? checked((int)res.AllocatedSize)
                    : data.Length;
                res.ByteSize = nextByteSize;
                _bindingGeneration++;
                return;
            }

            if (res.MappedPtr == null)
            {
                // DEVICE_LOCAL buffer updated from CPU: copy via staging ring on the active command buffer.
                var stage = AllocateUploadRingSlice((ulong)data.Length, 16UL);
                data.CopyTo(new Span<byte>(stage.MappedPtr, data.Length));
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                if (usedInOpenBatch || usedInInFlightBatch)
                {
                    var preBarrier = new VkBufferMemoryBarrier
                    {
                        SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                        SrcAccessMask = VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                        DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                        SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                        Buffer = res.Buffer,
                        Offset = 0,
                        Size = VK_WHOLE_SIZE
                    };
                    _dev.CmdPipelineBarrier(cmd,
                        VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                        VK_PIPELINE_STAGE_TRANSFER_BIT,
                        0, 0, null, 1, &preBarrier, 0, null);
                }
                var copyRegion = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = 0, Size = (ulong)data.Length };
                _dev.CmdCopyBuffer(cmd, stage.Buffer, res.Buffer, 1, &copyRegion);
                if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
                {
                    _dev.CmdFillBuffer(cmd, res.Buffer, (ulong)data.Length, res.AllocatedSize - (ulong)data.Length, 0u);
                }
                EmitBufferUploadPostBarrier(cmd, res.Buffer, 0, VK_WHOLE_SIZE, res.Kind);
                res.LastUsedInBatchSeq = _batchSeq;
                int devNextByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                    ? checked((int)res.AllocatedSize)
                    : data.Length;
                if (res.ByteSize != devNextByteSize)
                {
                    res.ByteSize = devNextByteSize;
                    _bindingGeneration++;
                }
                return;
            }

            // Base buffer is idle on GPU: clear any stale ring redirection and write directly to base mapped pointer.
            bool hadRing = res.RingActiveBuffer != 0;
            res.RingActiveSlot = -1;
            res.RingActiveBuffer = 0;
            res.RingActiveOffset = 0;
            res.RingMappedPtr = null;
            res.RingDataBytes = 0;

            data.CopyTo(new Span<byte>(res.MappedPtr, data.Length));
            if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
            {
                int tailLen = checked((int)res.AllocatedSize - data.Length);
                new Span<byte>((byte*)res.MappedPtr + data.Length, tailLen).Clear();
            }
            int updatedByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                ? checked((int)res.AllocatedSize)
                : data.Length;
            if (hadRing || res.ByteSize != updatedByteSize)
            {
                res.ByteSize = updatedByteSize;
                _bindingGeneration++;
            }
            return;
        }

        // Grow path: allocate fresh backing buffer from slab and retire old buffer(s) via deferred deletion queue (zero vkDeviceWaitIdle).
        RetireBufferBackings(res);

        ulong newAllocSize = (ulong)data.Length;
        _context.CreateBufferSuballocated(
            newAllocSize,
            res.Usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong newBuf,
            out var newAlloc);
        data.CopyTo(new Span<byte>(newAlloc.MappedPtr, data.Length));
        res.Buffer = newBuf;
        res.Allocation = newAlloc;
        res.MappedPtr = newAlloc.MappedPtr;
        res.AllocatedSize = newAllocSize;
        res.ByteSize = data.Length;
        res.LastUsedInBatchSeq = 0;
        res.RingActiveSlot = -1;
        res.RingActiveBuffer = 0;
        res.RingActiveOffset = 0;
        res.RingMappedPtr = null;
        res.RingDataBytes = 0;
        _bindingGeneration++;
    }

    private void RetireBufferBackings(VkBufferResource res)
    {
        if (res.BackingRing != null)
        {
            for (int i = 0; i < res.BackingRing.Count; i++)
            {
                var slice = res.BackingRing[i];
                InvalidatePersistentBindlessBuffer(slice.Buffer);
                EnqueueDeferredDestroy(new DeferredDestroyEntry
                {
                    Kind = DeferredDestroyKind.Buffer,
                    LastUsedBatchSeq = Math.Max(slice.LastUsedInBatchSeq, res.LastUsedInBatchSeq),
                    Handle = slice.Buffer,
                    Allocation = slice.Allocation
                });
            }
            res.BackingRing.Clear();
        }
        else if (res.Buffer != 0)
        {
            InvalidatePersistentBindlessBuffer(res.Buffer);
            EnqueueDeferredDestroy(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Buffer,
                LastUsedBatchSeq = res.LastUsedInBatchSeq,
                Handle = res.Buffer,
                Allocation = res.Allocation
            });
        }
        res.Buffer = 0;
        res.Allocation = default;
        res.MappedPtr = null;
        res.AllocatedSize = 0;
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var res = GetBuffer(buffer);
        if (!noOverwrite)
        {
            bool inUse = (_batchOpen && res.LastUsedInBatchSeq == _batchSeq)
                || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq);
            if (inUse)
            {
                // Zero-stall buffer orphaning: rotate to an idle backing buffer from the per-resource ring,
                // growing dynamically from the slab suballocator if all existing backings are still in flight.
                if (res.BackingRing == null)
                {
                    res.BackingRing = new List<BufferBackingSlice>(VulkanContext.CommandRingSlots)
                    {
                        new BufferBackingSlice(res.Buffer, res.Allocation, res.AllocatedSize)
                        {
                            LastUsedInBatchSeq = res.LastUsedInBatchSeq
                        }
                    };
                    res.ActiveBackingIndex = 0;
                }
                else
                {
                    res.BackingRing[res.ActiveBackingIndex].LastUsedInBatchSeq = res.LastUsedInBatchSeq;
                }

                _context.PollCompletedSlots();
                int chosenIndex = -1;
                for (int i = 0; i < res.BackingRing.Count; i++)
                {
                    if (i == res.ActiveBackingIndex) continue;
                    ulong seq = res.BackingRing[i].LastUsedInBatchSeq;
                    bool sliceBusy = (_batchOpen && seq == _batchSeq) || _context.IsBatchSeqInFlight(seq);
                    if (!sliceBusy)
                    {
                        chosenIndex = i;
                        break;
                    }
                }

                if (chosenIndex < 0)
                {
                    _context.CreateBufferSuballocated(
                        res.AllocatedSize,
                        res.Usage,
                        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                        out ulong orphanBuf,
                        out var orphanAlloc);
                    res.BackingRing.Add(new BufferBackingSlice(orphanBuf, orphanAlloc, res.AllocatedSize));
                    chosenIndex = res.BackingRing.Count - 1;
                }

                var chosen = res.BackingRing[chosenIndex];
                res.ActiveBackingIndex = chosenIndex;
                res.Buffer = chosen.Buffer;
                res.Allocation = chosen.Allocation;
                res.MappedPtr = chosen.MappedPtr;
                res.LastUsedInBatchSeq = chosen.LastUsedInBatchSeq;
                res.RingActiveSlot = -1;
                res.RingActiveBuffer = 0;
                res.RingActiveOffset = 0;
                res.RingMappedPtr = null;
                res.RingDataBytes = 0;
                _bindingGeneration++;
            }
        }
        return (nint)res.MappedPtr;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        _ = GetBuffer(buffer);
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize)
    {
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Constant buffer byte size must be positive.");
        }
        int alignedSize = (byteSize + 255) & ~255;
        uint usage = VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        _context.CreateBufferSuballocated((ulong)alignedSize, usage, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out ulong buffer, out var alloc);
        int id = _nextHandleId++;
        _buffers.Add(id, new VkBufferResource(buffer, alloc, PreviewBufferKind.Constant, alignedSize, (ulong)alignedSize, 0, false, usage));
        return new GpuBufferHandle(id);
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        if (elementCount <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Compute buffer count and stride must be positive.");
        }

        int byteSize = checked(elementCount * elementStride);
        _context.CreateBufferSuballocated(
            (ulong)byteSize,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
            out ulong buffer,
            out var alloc);

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _dev.CmdFillBuffer(cmd, buffer, 0, (ulong)byteSize, 0u);
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = buffer,
            Offset = 0,
            Size = (ulong)byteSize
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 1, &barrier, 0, null);

        int id = _nextHandleId++;
        var res = new VkComputeBufferResource(buffer, alloc, elementCount, elementStride, byteSize)
        {
            LastUsedInBatchSeq = _batchSeq
        };
        _computeBuffers.Add(id, res);
        return new GpuComputeBufferHandle(id);
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_computeBuffers.Remove(handle.Id, out var res))
        {
            return;
        }
        InvalidatePersistentBindlessBuffer(res.Buffer);
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.Buffer,
            LastUsedBatchSeq = res.LastUsedInBatchSeq,
            Handle = res.Buffer,
            Allocation = res.Allocation
        });
        _bindingGeneration++;
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        if (!Capabilities.SupportsAppendBuffer)
        {
            throw new NotSupportedException("This Vulkan device does not support fragment shader storage buffers/atomics.");
        }
        if (capacity <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Append buffer capacity and stride must be positive.");
        }

        int dataBytes = checked(capacity * elementStride);
        _context.CreateBufferSuballocated(
            (ulong)dataBytes,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
            out ulong dataBuffer,
            out var dataAlloc);

        _context.CreateBufferSuballocated(
            sizeof(uint),
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
            out ulong counterBuffer,
            out var counterAlloc);

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _dev.CmdFillBuffer(cmd, dataBuffer, 0, (ulong)dataBytes, 0u);
        _dev.CmdFillBuffer(cmd, counterBuffer, 0, sizeof(uint), 0u);
        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[2];
        barriers[0] = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = dataBuffer,
            Offset = 0,
            Size = (ulong)dataBytes
        };
        barriers[1] = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = counterBuffer,
            Offset = 0,
            Size = sizeof(uint)
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 2, barriers, 0, null);

        int id = _nextHandleId++;
        var res = new VkAppendBufferResource(dataBuffer, dataAlloc, counterBuffer, counterAlloc, capacity, elementStride)
        {
            LastUsedInBatchSeq = _batchSeq
        };
        _appendBuffers.Add(id, res);
        return new GpuAppendBufferHandle(id);
    }

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_appendBuffers.Remove(handle.Id, out var res))
        {
            return;
        }
        InvalidatePersistentBindlessBuffer(res.DataBuffer);
        InvalidatePersistentBindlessBuffer(res.CounterBuffer);
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.Buffer,
            LastUsedBatchSeq = res.LastUsedInBatchSeq,
            Handle = res.DataBuffer,
            Allocation = res.DataAllocation
        });
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.Buffer,
            LastUsedBatchSeq = res.LastUsedInBatchSeq,
            Handle = res.CounterBuffer,
            Allocation = res.CounterAllocation
        });
        _bindingGeneration++;
    }

    internal byte[] ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        WaitForCompute();
        var res = GetComputeBuffer(handle);
        if (res.MappedPtr != null)
        {
            FlushPendingCommands();
            _context.WaitAllInFlightSubmits();
            var direct = new byte[res.ByteSize];
            new ReadOnlySpan<byte>(res.MappedPtr, res.ByteSize).CopyTo(direct);
            return direct;
        }

        _context.CreateBufferSuballocated(
            (ulong)res.ByteSize,
            VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong stageBuf,
            out var stageAlloc,
            preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
        try
        {
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            var pre = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = res.Buffer,
                Offset = 0,
                Size = (ulong)res.ByteSize
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &pre, 0, null);
            var copy = new VkBufferCopy { SrcOffset = 0, DstOffset = 0, Size = (ulong)res.ByteSize };
            _dev.CmdCopyBuffer(cmd, res.Buffer, stageBuf, 1, &copy);
            var post = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_HOST_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = stageBuf,
                Offset = 0,
                Size = (ulong)res.ByteSize
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
                0, 0, null, 1, &post, 0, null);
            FlushPendingCommands();
            var bytes = new byte[res.ByteSize];
            new ReadOnlySpan<byte>(stageAlloc.MappedPtr, res.ByteSize).CopyTo(bytes);
            return bytes;
        }
        finally
        {
            _dev.DestroyBuffer(_context.Device, stageBuf, null);
            _context.FreeSuballocation(stageAlloc);
        }
    }

    // -------------------------------------------------------------------------
    // Textures
    // -------------------------------------------------------------------------

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        var res = CreateTextureResourceInternal(desc, initialData, subresources);
        int id = _nextHandleId++;
        _textures.Add(id, res);
        return new GpuTextureHandle(id);
    }

    private VkTextureResource CreateTextureResourceInternal(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources,
        PreviewZeroCopyHandleType? zeroCopyHandleTypeOverride = null)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.MipLevels <= 0 || desc.ArraySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(desc), "Invalid texture dimensions.");
        }
        if (desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }

        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        ResolvedVkFormat fmt = ResolveTextureFormat(effectiveFormat, desc.Srgb);
        bool generateMips = desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1)
            && !fmt.IsCompressed
            && !fmt.IsDepth
            && (effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm
                || (effectiveFormat == PreviewTextureFormat.Rgba16Float && initialData.IsEmpty &&
                    (desc.Usage & PreviewTextureUsage.RenderTarget) != 0));
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint sampleBits = MapSampleCount(desc.SampleCount);
        uint imageType = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? VK_IMAGE_TYPE_3D : VK_IMAGE_TYPE_2D;
        uint arrayLayers = desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Cube => 6u,
            ShaderPreviewTextureDimension.TextureCubeArray => (uint)desc.ArraySize,
            ShaderPreviewTextureDimension.Texture2DArray => (uint)desc.ArraySize,
            _ => 1u
        };
        uint depth = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? (uint)Math.Max(1, desc.Depth) : 1u;
        uint createFlags = desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT : 0u;

        _context.QueryFormatFeatures(fmt.VkFormat, out var formatProps);
        uint optFeatures = formatProps.OptimalTilingFeatures;
        const uint linearBlit = VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT |
            VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT;
        if (generateMips && (desc.Usage & PreviewTextureUsage.RenderTarget) != 0 && (optFeatures & linearBlit) != linearBlit)
            throw new NotSupportedException($"Vulkan cannot filter render target mipmaps for {effectiveFormat}.");

        uint usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        if ((optFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_SAMPLED_BIT;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ||
            (!fmt.IsDepth && !fmt.IsCompressed && (optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0))
        {
            if ((optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || fmt.IsDepth)
        {
            if ((optFeatures & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 &&
            (optFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_STORAGE_BIT;
        }

        var imgInfo = new VkImageCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            Flags = createFlags,
            ImageType = imageType,
            Format = fmt.VkFormat,
            Extent = new VkExtent3D { Width = (uint)desc.Width, Height = (uint)desc.Height, Depth = depth },
            MipLevels = (uint)effectiveMipLevels,
            ArrayLayers = arrayLayers,
            Samples = sampleBits,
            Tiling = VK_IMAGE_TILING_OPTIMAL,
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE,
            InitialLayout = VK_IMAGE_LAYOUT_UNDEFINED
        };

        ulong image;
        VulkanMemoryAllocation memoryAlloc = default;
        VulkanExportedImageResource? exportedImage = null;
        bool createExportable = desc.SharedKeyedMutex
            && _caps.SupportsZeroCopyPresentation
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && effectiveMipLevels == 1
            && !fmt.IsDepth
            && !fmt.IsCompressed;

        if (createExportable)
        {
            exportedImage = VulkanZeroCopyInterop.CreateExportableImage(
                _context,
                imgInfo,
                desc.Width,
                desc.Height,
                effectiveFormat,
                zeroCopyHandleTypeOverride);
            image = exportedImage.Image;
            memoryAlloc = new VulkanMemoryAllocation(exportedImage.Memory, 0UL, exportedImage.AllocationSize, 0u, null, null, isDedicated: true);
        }
        else
        {
            _context.CreateImageSuballocated(imgInfo, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out image, out memoryAlloc);
        }

        ulong sampledView = 0;
        ulong attachmentView = 0;
        try
        {
            uint viewType = desc.Dimension switch
            {
                ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                ShaderPreviewTextureDimension.Cube => VK_IMAGE_VIEW_TYPE_CUBE,
                ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_CUBE_ARRAY,
                ShaderPreviewTextureDimension.Texture2DArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                _ => VK_IMAGE_VIEW_TYPE_2D
            };

            VkComponentMapping swizzle = desc.Format == PreviewTextureFormat.A8Unorm
                ? new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_ZERO,
                    G = VK_COMPONENT_SWIZZLE_ZERO,
                    B = VK_COMPONENT_SWIZZLE_ZERO,
                    A = VK_COMPONENT_SWIZZLE_R
                }
                : new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };

            uint sampledAspect = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
            sampledView = CreateImageViewInternal(image, viewType, fmt.VkFormat, swizzle, sampledAspect, 0, (uint)effectiveMipLevels, 0, arrayLayers);

            // Attachment/storage views must have IDENTITY swizzle per Vulkan specification, single mip level,
            // and include stencil aspect for depth-stencil attachments while keeping 3D images as VK_IMAGE_VIEW_TYPE_3D.
            uint attachAspect = fmt.AspectMask;
            if (desc.Format == PreviewTextureFormat.A8Unorm || attachAspect != sampledAspect || effectiveMipLevels > 1)
            {
                var identity = new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };
                uint attachViewType = desc.Dimension switch
                {
                    ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                    ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                    _ => VK_IMAGE_VIEW_TYPE_2D
                };
                uint attachLayers = desc.Dimension is ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray ? arrayLayers : 1u;
                attachmentView = CreateImageViewInternal(image, attachViewType, fmt.VkFormat, identity, attachAspect, 0, 1, 0, attachLayers);
            }
            else
            {
                attachmentView = sampledView;
            }

            var res = new VkTextureResource(image, memoryAlloc, sampledView, attachmentView, effectiveDesc, fmt, arrayLayers, depth, sampleBits, usage, exportedImage);

            if (!initialData.IsEmpty)
            {
                UploadInitialTextureData(res, initialData, subresources);
            }
            else
            {
                uint initialTargetLayout = (usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                    ? VK_IMAGE_LAYOUT_GENERAL
                    : fmt.IsDepth
                        ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                        : (desc.Usage & PreviewTextureUsage.RenderTarget) != 0
                            ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
                            : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

                // Record initial layout transition directly onto the active batch command buffer (zero ExecuteOneShot stall).
                // Keep CurrentLayout = UNDEFINED until first use when no batch is open so tests that inspect stats immediately
                // after CreateTexture see 0 submissions; only record immediately if a batch is already open.
                if (_batchOpen)
                {
                    EndActiveRenderPass();
                    _context.TransitionImageLayout(_batchCmd, image, fmt.AspectMask, VK_IMAGE_LAYOUT_UNDEFINED,
                        initialTargetLayout, (uint)effectiveMipLevels, arrayLayers);
                    res.CurrentLayout = initialTargetLayout;
                    res.LastUsedInBatchSeq = _batchSeq;
                }
            }

            return res;
        }
        catch
        {
            if (attachmentView != 0 && attachmentView != sampledView) _dev.DestroyImageView(_context.Device, attachmentView, null);
            if (sampledView != 0) _dev.DestroyImageView(_context.Device, sampledView, null);
            exportedImage?.DestroySyncObjects(_context);
            _dev.DestroyImage(_context.Device, image, null);
            if (exportedImage != null)
            {
                if (memoryAlloc.Memory != 0) _dev.FreeMemory(_context.Device, memoryAlloc.Memory, null);
            }
            else if (memoryAlloc.IsValid)
            {
                _context.FreeSuballocation(memoryAlloc);
            }
            throw;
        }
    }

    private ulong CreateImageViewInternal(
        ulong image,
        uint viewType,
        uint format,
        VkComponentMapping components,
        uint aspectMask,
        uint baseMipLevel,
        uint levelCount,
        uint baseArrayLayer,
        uint layerCount)
    {
        var viewInfo = new VkImageViewCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            Image = image,
            ViewType = viewType,
            Format = format,
            Components = components,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = baseMipLevel,
                LevelCount = levelCount,
                BaseArrayLayer = baseArrayLayer,
                LayerCount = layerCount
            }
        };
        ulong view = 0;
        CheckResult(_dev.CreateImageView(_context.Device, &viewInfo, null, &view), "vkCreateImageView");
        return view;
    }

    private void UploadInitialTextureData(VkTextureResource tex, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        var desc = tex.Desc;
        var fmt = tex.Format;
        int mips = desc.MipLevels;
        int layers = (int)tex.ArrayLayers;

        var uploadPayloads = new List<(byte[]? Bytes, VkBufferImageCopy Region)>();
        ulong totalStagingBytes = 0;

        if (desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                ReadOnlySpan<byte> mipSlice = GetSubresourceSlice(initialData, subresources, mip);
                if (mipSlice.IsEmpty) continue;

                byte[] prepared = PrepareUploadBytes3D(desc.Format, fmt, mipSlice, w, h, d);
                ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                var region = new VkBufferImageCopy
                {
                    BufferOffset = alignedOffset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = (uint)d }
                };
                uploadPayloads.Add((prepared, region));
                totalStagingBytes = alignedOffset + (ulong)prepared.Length;
            }
        }
        else if (desc.GenerateMips && desc.Dimension == ShaderPreviewTextureDimension.Texture2D && mips > 1 &&
            (subresources.IsEmpty || subresources.Length == 1) &&
            (desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm))
        {
            ReadOnlySpan<byte> mip0Slice = GetSubresourceSlice(initialData, subresources, 0);
            if (!mip0Slice.IsEmpty)
            {
                int tightRowBytes = checked(desc.Width * 4);
                int srcRowPitch = !subresources.IsEmpty && subresources[0].RowPitch > tightRowBytes
                    ? subresources[0].RowPitch
                    : tightRowBytes;
                byte[] mip0Tight = PackTight2D(mip0Slice, desc.Width, desc.Height, 4, srcRowPitch);
                byte[][] generatedChain = GenerateRgba8MipChain(mip0Tight, desc.Width, desc.Height, mips, desc.Srgb);
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    byte[] levelBytes = generatedChain[mip];
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = 0,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                    };
                    uploadPayloads.Add((levelBytes, region));
                    totalStagingBytes = alignedOffset + (ulong)levelBytes.Length;
                }
            }
        }
        else
        {
            for (int layer = 0; layer < layers; layer++)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int subIndex = layer * mips + mip;
                    ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                    if (slice.IsEmpty) continue;

                    byte[]? prepared = fmt.UploadTransform == CpuUploadTransform.None
                        ? null : PrepareUploadBytes2D(desc.Format, fmt, slice, w, h);
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = (uint)layer,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                    };
                    uploadPayloads.Add((prepared, region));
                    totalStagingBytes = alignedOffset + (ulong)(prepared?.Length ?? slice.Length);
                }
            }
        }

        if (uploadPayloads.Count == 0 || totalStagingBytes == 0)
        {
            return;
        }

        var stage = AllocateUploadRingSlice(totalStagingBytes, 16UL);
        var regions = new VkBufferImageCopy[uploadPayloads.Count];
        for (int i = 0; i < uploadPayloads.Count; i++)
        {
            var (bytes, region) = uploadPayloads[i];
            ReadOnlySpan<byte> source = bytes != null ? bytes : GetSubresourceSlice(initialData, subresources,
                checked((int)(region.ImageSubresource.BaseArrayLayer * mips + region.ImageSubresource.MipLevel)));
            source.CopyTo(new Span<byte>((byte*)stage.MappedPtr + region.BufferOffset, source.Length));
            region.BufferOffset += stage.Offset;
            regions[i] = region;
        }

        uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
            ? VK_IMAGE_LAYOUT_GENERAL
            : fmt.IsDepth
                ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
        fixed (VkBufferImageCopy* pRegions = regions)
        {
            _dev.CmdCopyBufferToImage(cmd, stage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                (uint)regions.Length, pRegions);
        }
        _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            finalLayout, (uint)mips, tex.ArrayLayers);
        tex.CurrentLayout = finalLayout;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var tex = GetTexture(texture);
        if (!tex.Desc.GenerateMips || tex.Desc.MipLevels <= 1 || tex.ArrayLayers != 1 ||
            (tex.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
            throw new InvalidOperationException("The Vulkan render target has no mip chain.");

        MaterializePendingClear(tex);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        const uint aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        uint count = (uint)tex.Desc.MipLevels;
        _context.TransitionImageLayout(cmd, tex.Image, aspect, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1);
        _context.TransitionImageLayout(cmd, tex.Image, aspect, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, count - 1, 1, baseMipLevel: 1);
        int width = tex.Desc.Width, height = tex.Desc.Height;
        for (uint level = 1; level < count; level++)
        {
            int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level - 1, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = width, Y = height, Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = w, Y = h, Z = 1 }
            };
            _dev.CmdBlitImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_LINEAR);
            _context.TransitionImageLayout(cmd, tex.Image, aspect, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1, baseMipLevel: level);
            width = w;
            height = h;
        }
        tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        WaitForCompute();
        var tex = GetTexture(texture);
        if (tex.HasPendingColorClear)
        {
            tex.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(tex);
        }
        int w = Math.Max(1, tex.Desc.Width >> mipLevel);
        int h = Math.Max(1, tex.Desc.Height >> mipLevel);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int tightRowBytes = checked(w * bpp);

        byte[] tight;
        if (rowPitch <= tightRowBytes || tex.Format.IsCompressed)
        {
            tight = pixels.ToArray();
        }
        else
        {
            tight = new byte[checked(tightRowBytes * h)];
            for (int y = 0; y < h; y++)
            {
                pixels.Slice(y * rowPitch, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }

        byte[] prepared = PrepareUploadBytes2D(tex.Desc.Format, tex.Format, tight, w, h);

        bool regenerateMips = mipLevel == 0
            && tex.Desc.GenerateMips
            && tex.Desc.MipLevels > 1
            && tex.Desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && (tex.Desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm);

        if (regenerateMips)
        {
            int mips = tex.Desc.MipLevels;
            byte[][] mipChain = GenerateRgba8MipChain(prepared, w, h, mips, tex.Desc.Srgb);
            var regions = new VkBufferImageCopy[mips];
            ulong totalBytes = 0;
            for (int mip = 0; mip < mips; mip++)
            {
                int mw = Math.Max(1, w >> mip);
                int mh = Math.Max(1, h >> mip);
                ulong offset = AlignUp(totalBytes, 16UL);
                regions[mip] = new VkBufferImageCopy
                {
                    BufferOffset = offset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = (uint)arraySlice,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)mw, Height = (uint)mh, Depth = 1 }
                };
                totalBytes = offset + (ulong)mipChain[mip].Length;
            }

            var mipStage = AllocateUploadRingSlice(totalBytes, 16UL);
            for (int mip = 0; mip < mips; mip++)
            {
                mipChain[mip].CopyTo(new Span<byte>((byte*)mipStage.MappedPtr + regions[mip].BufferOffset, mipChain[mip].Length));
                regions[mip].BufferOffset += mipStage.Offset;
            }

            uint mipFinalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            nint mipCmd = EnsureBatchRecording();
            EndActiveRenderPass();
            _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
            fixed (VkBufferImageCopy* pRegions = regions)
            {
                _dev.CmdCopyBufferToImage(mipCmd, mipStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    (uint)mips, pRegions);
            }
            _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                mipFinalLayout, (uint)mips, tex.ArrayLayers);
            tex.CurrentLayout = mipFinalLayout;
            tex.LastUsedInBatchSeq = _batchSeq;
            return;
        }

        var texStage = AllocateUploadRingSlice((ulong)prepared.Length, 16UL);
        prepared.AsSpan().CopyTo(new Span<byte>(texStage.MappedPtr, prepared.Length));
        var region = new VkBufferImageCopy
        {
            BufferOffset = texStage.Offset,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = tex.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                MipLevel = (uint)mipLevel,
                BaseArrayLayer = (uint)arraySlice,
                LayerCount = 1
            },
            ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
        };

        uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
            ? VK_IMAGE_LAYOUT_GENERAL
            : tex.Format.IsDepth
                ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdCopyBufferToImage(cmd, texStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            finalLayout, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        tex.CurrentLayout = finalLayout;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    // -------------------------------------------------------------------------
    // Samplers
    // -------------------------------------------------------------------------

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint MapAddressMode(int wrapMode) => desc.BorderZero
            ? VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER
            : wrapMode switch
            {
                0 => VK_SAMPLER_ADDRESS_MODE_REPEAT,
                1 => VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                2 => VK_SAMPLER_ADDRESS_MODE_MIRRORED_REPEAT,
                3 => _caps.SupportsMirrorClampToEdge ? VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE : VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                _ => throw new InvalidDataException($"Invalid sampler wrap mode {wrapMode}.")
            };

        uint addressModeU = MapAddressMode(desc.EffectiveWrapU);
        uint addressModeV = MapAddressMode(desc.EffectiveWrapV);
        uint addressModeW = MapAddressMode(desc.EffectiveWrapW);

        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1 && _caps.SupportsAnisotropy;
        (uint magFilter, uint minFilter, uint mipmapMode) = useAniso
            ? (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR)
            : desc.FilterMode switch
            {
                0 => (VK_FILTER_NEAREST, VK_FILTER_NEAREST, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                1 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                2 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR),
                _ => throw new InvalidDataException($"Invalid sampler filter mode {desc.FilterMode}.")
            };

        var createInfo = new VkSamplerCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
            MagFilter = magFilter,
            MinFilter = minFilter,
            MipmapMode = mipmapMode,
            AddressModeU = addressModeU,
            AddressModeV = addressModeV,
            AddressModeW = addressModeW,
            MipLodBias = desc.MipBias,
            AnisotropyEnable = useAniso ? VK_TRUE : VK_FALSE,
            MaxAnisotropy = useAniso ? Math.Clamp(desc.Anisotropy, 1f, _caps.MaxAnisotropy) : 1f,
            CompareEnable = desc.Comparison ? VK_TRUE : VK_FALSE,
            CompareOp = desc.Comparison ? MapCompareOp(desc.ComparisonFunc) : VK_COMPARE_OP_ALWAYS,
            MinLod = 0f,
            MaxLod = VK_LOD_CLAMP_NONE,
            BorderColor = VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
        };

        ulong sampler = 0;
        CheckResult(_dev.CreateSampler(_context.Device, &createInfo, null, &sampler), "vkCreateSampler");

        int id = _nextHandleId++;
        _samplers.Add(id, new VkSamplerResource(sampler, desc));
        return new GpuSamplerHandle(id);
    }

    // -------------------------------------------------------------------------
    // Graphics & Compute Pipelines (Zero-Conversion Native SPIR-V)
    // -------------------------------------------------------------------------

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);

        if ((desc.Hull != null || desc.Domain != null || desc.NativeHull != null || desc.NativeDomain != null) &&
            !_caps.SupportsTessellationShader)
        {
            throw new NotSupportedException("This Vulkan device does not support tessellation shaders.");
        }
        if ((desc.Geometry != null || desc.NativeGeometry != null) && !_caps.SupportsGeometryShader)
        {
            throw new NotSupportedException("This Vulkan device does not support geometry shaders.");
        }

        var stages = new List<CompiledSpirVStage>(5);
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;

        try
        {
            stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Vertex, VK_SHADER_STAGE_VERTEX_BIT, desc.NativeVertex, desc.Vertex, required: true, desc.SpecializationConstants)!);

            if (desc.NativeHull != null || desc.Hull != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Hull, VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT, desc.NativeHull, desc.Hull, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeDomain != null || desc.Domain != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Domain, VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT, desc.NativeDomain, desc.Domain, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeGeometry != null || desc.Geometry != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Geometry, VK_SHADER_STAGE_GEOMETRY_BIT, desc.NativeGeometry, desc.Geometry, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeFragment != null || desc.Fragment != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Pixel, VK_SHADER_STAGE_FRAGMENT_BIT, desc.NativeFragment, desc.Fragment, required: true, desc.SpecializationConstants)!);
            }

            var mergedSets = MergeDescriptorBindings(stages);
            var layoutResult = CreateDescriptorAndPipelineLayouts(mergedSets);
            setLayouts = layoutResult.SetLayouts;
            pipelineLayout = layoutResult.PipelineLayout;

            var vertexStage = stages[0];
            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var vertexInputs = BuildVertexAttributeDescriptions(vertexStage.Reflection.VertexInputs, resolvedAttrs, desc.VertexStride,
                desc.VertexLayout, desc.Vertex.VertexChannels);
            var vertexBindings = BuildVertexBindingDescriptions(vertexInputs, desc.VertexStride, desc.VertexLayout);
            int patchControlPoints = stages.Select(s => s.Reflection.OutputVertices).FirstOrDefault(v => v > 0);
            if (patchControlPoints <= 0) patchControlPoints = 3;

            var resource = new VkGraphicsPipelineResource(
                desc,
                stages,
                mergedSets,
                setLayouts,
                pipelineLayout,
                layoutResult.SetsByIndex,
                layoutResult.EntriesPerSet,
                layoutResult.RequiredCountsPerSet,
                layoutResult.SetUsesUpdateAfterBind,
                layoutResult.SetHasRuntimeArray,
                vertexBindings,
                vertexInputs,
                patchControlPoints);

            // Eagerly pre-compile the primary pipeline variant off-frame so steady-state draws perform zero pipeline compilation.
            PrecompilePrimaryGraphicsPipelineVariant(resource);

            int id = _nextHandleId++;
            _graphicsPipelines.Add(id, resource);
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            if (pipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) _dev.DestroyDescriptorSetLayout(_context.Device, layout, null);
            }
            foreach (var stage in stages)
            {
                if (stage.Module != 0) _dev.DestroyShaderModule(_context.Device, stage.Module, null);
            }
            throw;
        }
    }

    internal GpuGraphicsPipelineHandle CreatePretranslatedDxbcGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        byte[] vertexSpirV,
        byte[] fragmentSpirV,
        int runtimeTextureCount)
    {
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentNullException.ThrowIfNull(vertexSpirV);
        ArgumentNullException.ThrowIfNull(fragmentSpirV);

        var stages = new List<CompiledSpirVStage>(2);
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;

        try
        {
            VulkanShaderTranslator.ValidateSpirV(vertexSpirV, ShaderPreviewProgramKind.Vertex, "main", _shaderTargetProfile.MaxSpirVVersion);
            VulkanShaderTranslator.ValidateSpirV(fragmentSpirV, ShaderPreviewProgramKind.Pixel, "main", _shaderTargetProfile.MaxSpirVVersion);

            SpirVReflection vsRefl = ReflectSpirV(vertexSpirV, ShaderPreviewProgramKind.Vertex, 0);
            var vsSpec = VulkanShaderTranslator.ResolveSpecialization(vsRefl.SpecializationConstants, desc.NativeVertex?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Vertex);
            ulong vsMod = _context.CreateShaderModule(vertexSpirV);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Vertex,
                VK_SHADER_STAGE_VERTEX_BIT,
                vsMod,
                ResolveEntryPoint(vsRefl, ShaderPreviewProgramKind.Vertex, "main"),
                vsRefl,
                desc.Vertex,
                Translated: false,
                FromDxbc: true,
                Specialization: vsSpec));

            SpirVReflection psRefl = ReflectSpirV(fragmentSpirV, ShaderPreviewProgramKind.Pixel, runtimeTextureCount);
            var psSpec = VulkanShaderTranslator.ResolveSpecialization(psRefl.SpecializationConstants, desc.NativeFragment?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Pixel);
            ulong psMod = _context.CreateShaderModule(fragmentSpirV);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Pixel,
                VK_SHADER_STAGE_FRAGMENT_BIT,
                psMod,
                ResolveEntryPoint(psRefl, ShaderPreviewProgramKind.Pixel, "main"),
                psRefl,
                desc.Fragment,
                Translated: false,
                FromDxbc: true,
                Specialization: psSpec));

            var mergedSets = MergeDescriptorBindings(stages);
            var layoutResult = CreateDescriptorAndPipelineLayouts(mergedSets);
            setLayouts = layoutResult.SetLayouts;
            pipelineLayout = layoutResult.PipelineLayout;

            var vertexStage = stages[0];
            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var vertexInputs = BuildVertexAttributeDescriptions(vertexStage.Reflection.VertexInputs, resolvedAttrs, desc.VertexStride,
                desc.VertexLayout, desc.Vertex.VertexChannels);
            var vertexBindings = BuildVertexBindingDescriptions(vertexInputs, desc.VertexStride, desc.VertexLayout);

            var resource = new VkGraphicsPipelineResource(
                desc,
                stages,
                mergedSets,
                setLayouts,
                pipelineLayout,
                layoutResult.SetsByIndex,
                layoutResult.EntriesPerSet,
                layoutResult.RequiredCountsPerSet,
                layoutResult.SetUsesUpdateAfterBind,
                layoutResult.SetHasRuntimeArray,
                vertexBindings,
                vertexInputs,
                patchControlPoints: 3);

            PrecompilePrimaryGraphicsPipelineVariant(resource);

            int id = _nextHandleId++;
            _graphicsPipelines.Add(id, resource);
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            if (pipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) _dev.DestroyDescriptorSetLayout(_context.Device, layout, null);
            }
            foreach (var stage in stages)
            {
                if (stage.Module != 0) _dev.DestroyShaderModule(_context.Device, stage.Module, null);
            }
            throw;
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (!_caps.SupportsCompute)
        {
            throw new NotSupportedException("This Vulkan device does not expose a compute-capable queue.");
        }

        CompiledSpirVStage? computeStage = null;
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;
        ulong pipeline = 0;
        var stringAllocs = new List<nint>(1);

        try
        {
            computeStage = CompileSpirVStage(ShaderPreviewProgramKind.Compute, VK_SHADER_STAGE_COMPUTE_BIT,
                desc.NativeCompute, desc.Kernel?.Stage, required: true, desc.SpecializationConstants)!;

            var mergedSets = MergeDescriptorBindings([computeStage]);
            var layoutResult = CreateDescriptorAndPipelineLayouts(mergedSets);
            setLayouts = layoutResult.SetLayouts;
            pipelineLayout = layoutResult.PipelineLayout;

            byte* entryPtr = AllocAsciiString(computeStage.EntryPoint, stringAllocs);
            void* specInfoPtr = AllocNativeSpecializationInfo(computeStage.Specialization, stringAllocs);
            var createInfo = new VkComputePipelineCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                Stage = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = VK_SHADER_STAGE_COMPUTE_BIT,
                    Module = computeStage.Module,
                    PName = entryPtr,
                    PSpecializationInfo = specInfoPtr
                },
                Layout = pipelineLayout,
                BasePipelineIndex = -1
            };

            CheckResult(_dev.CreateComputePipelines(_context.Device, _context.PipelineCache, 1, &createInfo, null, &pipeline),
                "vkCreateComputePipelines");
            _context.MarkPipelineCacheDirty();

            int id = _nextHandleId++;
            _computePipelines.Add(id, new VkComputePipelineResource(
                desc,
                computeStage,
                mergedSets,
                setLayouts,
                pipelineLayout,
                layoutResult.SetsByIndex,
                layoutResult.EntriesPerSet,
                layoutResult.RequiredCountsPerSet,
                layoutResult.SetUsesUpdateAfterBind,
                layoutResult.SetHasRuntimeArray,
                pipeline));
            return new GpuComputePipelineHandle(id);
        }
        catch
        {
            if (pipeline != 0) _dev.DestroyPipeline(_context.Device, pipeline, null);
            if (pipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) _dev.DestroyDescriptorSetLayout(_context.Device, layout, null);
            }
            if (computeStage != null && computeStage.Module != 0)
            {
                _dev.DestroyShaderModule(_context.Device, computeStage.Module, null);
            }
            throw;
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }

    private CompiledSpirVStage? CompileSpirVStage(
        ShaderPreviewProgramKind programKind,
        uint vkStageBit,
        PreviewNativeShaderStage? nativeStage,
        ShaderPreviewStage? legacyStage,
        bool required,
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineSpecializationOverrides = null)
    {
        byte[]? bytecode = nativeStage is null ? legacyStage?.Bytecode : nativeStage.Bytecode;
        string requestedEntry = nativeStage is null ? legacyStage?.EntryPoint ?? "main" : nativeStage.EntryPoint;

        if (bytecode == null || bytecode.Length == 0)
        {
            if (required)
            {
                throw new NotSupportedException(
                    $"Missing Vulkan shader payload for {programKind}.");
            }
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(requestedEntry);
        var resolved = _translator.ResolveStage(bytecode, nativeStage?.IrFormat, programKind, requestedEntry, _shaderTargetProfile);
        SpirVReflection reflection = ReflectSpirV(resolved.SpirV, programKind, nativeStage?.RuntimeTextureCount ?? 0);
        var effectiveOverrides = MergeStageSpecializationOverrides(
            reflection.SpecializationConstants,
            pipelineSpecializationOverrides,
            nativeStage?.SpecializationConstants);
        var packedSpec = VulkanShaderTranslator.ResolveSpecialization(reflection.SpecializationConstants, effectiveOverrides, programKind);
        string entryPoint = ResolveEntryPoint(reflection, programKind, requestedEntry);
        ulong module = _context.CreateShaderModule(resolved.SpirV);
        return new CompiledSpirVStage(
            programKind,
            vkStageBit,
            module,
            entryPoint,
            reflection,
            legacyStage,
            resolved.WasTranslated,
            resolved.SourceFormat is PreviewShaderIrFormat.Dxbc or PreviewShaderIrFormat.Dxil,
            packedSpec);
    }

    private static IReadOnlyList<PreviewSpecializationConstantOverride>? MergeStageSpecializationOverrides(
        IReadOnlyList<PreviewSpecializationConstantMetadata> declared,
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineLevel,
        IReadOnlyList<PreviewSpecializationConstantOverride>? stageLevel)
    {
        if (stageLevel is { Count: > 0 } && (pipelineLevel == null || pipelineLevel.Count == 0))
        {
            return stageLevel;
        }
        if (pipelineLevel is { Count: > 0 } && (stageLevel == null || stageLevel.Count == 0))
        {
            // When pipeline-level overrides target a multi-stage pipeline, keep overrides targeting this stage's declared SpecIds,
            // or pass them all through if no stage declares them so invalid IDs still fail closed.
            if (declared.Count == 0)
            {
                return pipelineLevel;
            }
            return pipelineLevel;
        }
        if (stageLevel == null || stageLevel.Count == 0)
        {
            return null;
        }

        var merged = new List<PreviewSpecializationConstantOverride>(pipelineLevel!.Count + stageLevel.Count);
        HashSet<uint> overriddenIds = [with(capacity: stageLevel.Count)];
        for (int i = 0; i < stageLevel.Count; i++)
        {
            merged.Add(stageLevel[i]);
            overriddenIds.Add(stageLevel[i].ConstantId);
        }
        for (int i = 0; i < pipelineLevel.Count; i++)
        {
            if (!overriddenIds.Contains(pipelineLevel[i].ConstantId))
            {
                merged.Add(pipelineLevel[i]);
            }
        }
        return merged;
    }

    private static void* AllocNativeSpecializationInfo(VulkanPackedSpecialization spec, List<nint> allocs)
    {
        if (!spec.HasEntries)
        {
            return null;
        }

        int entriesBytes = spec.MapEntries.Length * sizeof(VkSpecializationMapEntry);
        nint entriesMem = Marshal.AllocHGlobal(entriesBytes);
        allocs.Add(entriesMem);
        fixed (VkSpecializationMapEntry* srcEntries = spec.MapEntries)
        {
            Buffer.MemoryCopy(srcEntries, (void*)entriesMem, entriesBytes, entriesBytes);
        }

        nint dataMem = Marshal.AllocHGlobal(spec.Data.Length);
        allocs.Add(dataMem);
        Marshal.Copy(spec.Data, 0, dataMem, spec.Data.Length);

        nint infoMem = Marshal.AllocHGlobal(sizeof(VkSpecializationInfo));
        allocs.Add(infoMem);
        *(VkSpecializationInfo*)infoMem = new VkSpecializationInfo
        {
            MapEntryCount = (uint)spec.MapEntries.Length,
            PMapEntries = (VkSpecializationMapEntry*)entriesMem,
            DataSize = (nuint)spec.Data.Length,
            PData = (void*)dataMem
        };
        return (void*)infoMem;
    }

    private static string BuildCanonicalPipelineSpecializationKey(IReadOnlyList<CompiledSpirVStage> stages, out ulong combinedHash)
    {
        combinedHash = 0UL;
        bool any = false;
        for (int i = 0; i < stages.Count; i++)
        {
            if (stages[i].Specialization.HasEntries)
            {
                any = true;
                break;
            }
        }
        if (!any)
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(64);
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < stages.Count; i++)
        {
            var st = stages[i];
            if (!st.Specialization.HasEntries) continue;
            if (sb.Length > 0) sb.Append('|');
            sb.Append((int)st.ProgramKind).Append('[').Append(st.Specialization.CanonicalKey).Append(']');
            h = (h ^ (uint)st.ProgramKind) * 1099511628211UL;
            h = (h ^ st.Specialization.SignatureHash) * 1099511628211UL;
        }
        combinedHash = h;
        return sb.ToString();
    }

    internal VulkanComputeQueueTopology QueryComputeQueueTopology() =>
        VulkanComputeQueueTopology.Discover(_context);

    internal string GetGraphicsPipelineSpecializationCacheKey(GpuGraphicsPipelineHandle handle)
    {
        var pipe = GetGraphicsPipeline(handle);
        return BuildCanonicalPipelineSpecializationKey(pipe.Stages, out _);
    }

    internal string GetComputePipelineSpecializationCacheKey(GpuComputePipelineHandle handle)
    {
        var pipe = GetComputePipeline(handle);
        return pipe.Stage.Specialization.CanonicalKey;
    }

    private List<VulkanCommandLane> GetRecorders(int count)
    {
        var recorders = _recordersBySlot[_context.PrepareCommandSlot()] ??= new();
        while (recorders.Count < count)
            recorders.Add(new VulkanCommandLane(_context, secondary: true));
        return recorders;
    }

    internal void RecordParallelSecondaryRenderPasses(
        nint primaryCmd,
        ulong renderPass,
        ulong framebuffer,
        int workerCount,
        Action<int, nint> recordWorker)
    {
        ArgumentNullException.ThrowIfNull(recordWorker);
        int workers = Math.Max(1, workerCount);
        var recorders = GetRecorders(workers);

        System.Threading.Tasks.Parallel.For(0, workers, i =>
        {
            var lane = recorders[i];
            lane.Begin(renderPass, framebuffer);
            recordWorker(i, lane.Command);
            lane.End();
        });

        nint* commands = stackalloc nint[workers];
        for (int i = 0; i < workers; i++)
        {
            commands[i] = recorders[i].Command;
        }
        _dev.CmdExecuteCommands(primaryCmd, (uint)workers, commands);
    }

    private void PrecompilePrimaryGraphicsPipelineVariant(VkGraphicsPipelineResource pipeline)
    {
        var desc = pipeline.Desc;
        uint sampleBits = desc.Multisampled
            ? MapSampleCount(Math.Min(4, _caps.MaxMsaaSamples))
            : VK_SAMPLE_COUNT_1_BIT;
        uint depthFormat = desc.DepthOnly || desc.State.ZWrite || desc.State.ZTest != ShaderPreviewDepth.Off
            ? (_caps.SupportsD32Sfloat ? VK_FORMAT_D32_SFLOAT : (_caps.SupportsD24UnormS8Uint ? VK_FORMAT_D24_UNORM_S8_UINT : VK_FORMAT_D32_SFLOAT_S8_UINT))
            : VK_FORMAT_UNDEFINED;

        Span<uint> colorFormats = stackalloc uint[8];
        int colorCount = desc.DepthOnly ? 0 : Math.Min(8, desc.EffectiveColorTargetCount);
        for (int i = 0; i < colorCount; i++)
        {
            PreviewTextureFormat fmt = desc.ColorTargetFormats != null && i < desc.ColorTargetFormats.Count
                ? desc.ColorTargetFormats[i]
                : PreviewTextureFormat.Rgba8Unorm;
            colorFormats[i] = ResolveTextureFormat(fmt, srgb: false).VkFormat;
        }

        var rpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong renderPass = GetOrCreateRenderPass(rpKey);
        PreviewPrimitiveTopology topology = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain)
            ? PreviewPrimitiveTopology.TrianglePatchList
            : PreviewPrimitiveTopology.TriangleList;
        bool hasDepth = depthFormat != VK_FORMAT_UNDEFINED;
        bool hasStencil = depthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT;
        _ = GetOrCreateCompiledGraphicsPipeline(pipeline, rpKey, renderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);
    }

    private static string ResolveEntryPoint(SpirVReflection reflection, ShaderPreviewProgramKind kind, string requested)
    {
        uint expectedModel = kind switch
        {
            ShaderPreviewProgramKind.Vertex => 0u,
            ShaderPreviewProgramKind.Hull => 1u,
            ShaderPreviewProgramKind.Domain => 2u,
            ShaderPreviewProgramKind.Geometry => 3u,
            ShaderPreviewProgramKind.Pixel => 4u,
            ShaderPreviewProgramKind.Compute => 5u,
            _ => throw new NotSupportedException($"Unsupported SPIR-V stage {kind}.")
        };

        foreach (var ep in reflection.EntryPoints)
        {
            if (ep.ExecutionModel == expectedModel && ep.Name.Equals(requested, StringComparison.Ordinal))
            {
                return ep.Name;
            }
        }
        throw new InvalidDataException($"SPIR-V entry point '{requested}' for {kind} was not found.");
    }

    // -------------------------------------------------------------------------
    // Clears & Bindings
    // -------------------------------------------------------------------------

    public void ClearBindings()
    {
        _boundConstantBuffers.Clear();
        bool anyBindlessRemoved = false;
        if (_boundTextures.Count > 0)
        {
            foreach (var key in _boundTextures.Keys)
            {
                if (key.Slot >= 65536)
                {
                    anyBindlessRemoved = true;
                    break;
                }
            }
            _boundTextures.Clear();
        }
        _boundTextureMips.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        _boundComputeOutputTextures.Clear();
        _boundComputeOutputMips.Clear();
        _boundComputeOutputIndirects.Clear();
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _activeGraphicsPipeline = null;
        _activeComputePipeline = null;
        _activeRenderPass = default;
        _bindingGeneration++;
        if (anyBindlessRemoved)
        {
            _bindlessBindingGeneration++;
        }
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        if (colorTarget.IsValid)
        {
            ClearColor(colorTarget, new NumericsVector4(background, background, background, 1f));
        }
        if (depthTarget.IsValid)
        {
            ClearDepth(depthTarget, depthValue, clearStencil: true);
        }
        if (showBackgroundPattern && colorTarget.IsValid)
        {
            ClearBackgroundTiles(colorTarget, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColorInternal(colorTarget, color, arraySlice: -1, mipLevel: 0, clearAllMips: true);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColorInternal(colorTarget, color, arraySlice, mipLevel, clearAllMips: false);

    private void ClearColorInternal(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel, bool clearAllMips)
    {
        var tex = GetTexture(colorTarget);
        // Defer full-surface color clears for single-mip render targets into VK_ATTACHMENT_LOAD_OP_CLEAR on the next render pass.
        if (clearAllMips && arraySlice < 0 && tex.Desc.MipLevels == 1 && (tex.Usage & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) != 0)
        {
            if (_inRenderPass)
            {
                EndActiveRenderPass();
            }
            if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
            {
                _texturesWithPendingClear.Add(tex);
            }
            tex.HasPendingColorClear = true;
            tex.PendingColorClearValue = color;
            return;
        }

        if (tex.HasPendingColorClear)
        {
            MaterializePendingClear(tex);
        }

        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            // Vulkan spec forbids vkCmdClearColorImage on multisampled images; clear via render pass attachment.
            ClearMsaaColorTarget(tex, color);
            return;
        }

        ExecuteImmediateColorClear(tex, color, arraySlice, mipLevel, clearAllMips);
    }

    private void ExecuteImmediateColorClear(VkTextureResource tex, NumericsVector4 color, int arraySlice, int mipLevel, bool clearAllMips)
    {
        var clearVal = new VkClearColorValue
        {
            Float0 = color.X,
            Float1 = color.Y,
            Float2 = color.Z,
            Float3 = color.W
        };
        var range = new VkImageSubresourceRange
        {
            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
            BaseMipLevel = clearAllMips ? 0u : checked((uint)mipLevel),
            LevelCount = clearAllMips ? (uint)tex.Desc.MipLevels : 1u,
            BaseArrayLayer = arraySlice >= 0 ? checked((uint)arraySlice) : 0u,
            LayerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (tex.CurrentLayout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL)
        {
            var barrier = new VkMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 1, &barrier, 0, null, 0, null);
        }
        else
        {
            _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        }
        _dev.CmdClearColorImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    private void ClearMsaaColorTarget(VkTextureResource tex, NumericsVector4 color)
    {
        Span<uint> fmts = [tex.Format.VkFormat];
        ulong rp = GetOrCreateRenderPass(RenderPassKey.Create(
            fmts,
            VK_FORMAT_UNDEFINED,
            tex.SampleCountBits,
            clearColorOnLoad: true,
            clearDepthOnLoad: false));

        Span<ulong> views = [tex.AttachmentView];
        ulong fb = GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        var clearVal = new VkClearValue
        {
            Color = new VkClearColorValue { Float0 = color.X, Float1 = color.Y, Float2 = color.Z, Float3 = color.W }
        };
        var beginInfo = new VkRenderPassBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
            RenderPass = rp,
            Framebuffer = fb,
            RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
            ClearValueCount = 1,
            PClearValues = &clearVal
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
        _renderPassesBegun++;
        _dev.CmdEndRenderPass(cmd);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = GetTexture(depthTarget);
        // Defer full-surface depth clears for single-mip depth targets into VK_ATTACHMENT_LOAD_OP_CLEAR on the next render pass.
        if (tex.Desc.MipLevels == 1 && (tex.Usage & VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0 &&
            (clearStencil || !tex.Format.HasStencil))
        {
            if (_inRenderPass)
            {
                EndActiveRenderPass();
            }
            if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
            {
                _texturesWithPendingClear.Add(tex);
            }
            tex.HasPendingDepthClear = true;
            tex.PendingDepthClearValue = value;
            tex.PendingDepthClearStencil = clearStencil;
            return;
        }

        if (tex.HasPendingDepthClear)
        {
            MaterializePendingClear(tex);
        }

        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            ClearMsaaDepthTarget(tex, value);
            return;
        }

        ExecuteImmediateDepthClear(tex, value, clearStencil);
    }

    private void ExecuteImmediateDepthClear(VkTextureResource tex, float value, bool clearStencil)
    {
        uint aspect = clearStencil ? tex.Format.AspectMask : VK_IMAGE_ASPECT_DEPTH_BIT;
        var clearVal = new VkClearDepthStencilValue { Depth = value, Stencil = 0 };
        var range = new VkImageSubresourceRange
        {
            AspectMask = aspect,
            BaseMipLevel = 0,
            LevelCount = (uint)tex.Desc.MipLevels,
            BaseArrayLayer = 0,
            LayerCount = tex.ArrayLayers
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (tex.CurrentLayout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL)
        {
            var barrier = new VkMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 1, &barrier, 0, null, 0, null);
        }
        else
        {
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        }
        _dev.CmdClearDepthStencilImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    private void ClearMsaaDepthTarget(VkTextureResource tex, float value)
    {
        ulong rp = GetOrCreateRenderPass(RenderPassKey.Create(
            [],
            tex.Format.VkFormat,
            tex.SampleCountBits,
            clearColorOnLoad: false,
            clearDepthOnLoad: true));

        Span<ulong> views = [tex.AttachmentView];
        ulong fb = GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        var clearVal = new VkClearValue
        {
            DepthStencil = new VkClearDepthStencilValue { Depth = value, Stencil = 0 }
        };
        var beginInfo = new VkRenderPassBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
            RenderPass = rp,
            Framebuffer = fb,
            RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
            ClearValueCount = 1,
            PClearValues = &clearVal
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
        _renderPassesBegun++;
        _dev.CmdEndRenderPass(cmd);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = GetTexture(colorTarget);
        MaterializePendingClear(tex);
        const int tiles = 8;
        int clampedWidth = Math.Min(size, tex.Desc.Width);
        int clampedHeight = Math.Min(size, tex.Desc.Height);
        if (clampedWidth <= 0 || clampedHeight <= 0)
        {
            return;
        }

        Span<uint> fmts = [tex.Format.VkFormat];
        ulong rp = GetOrCreateRenderPass(RenderPassKey.Create(
            fmts,
            VK_FORMAT_UNDEFINED,
            tex.SampleCountBits,
            clearColorOnLoad: false,
            clearDepthOnLoad: false));

        Span<ulong> views = [tex.AttachmentView];
        ulong fb = GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        var clearAtt = new VkClearAttachment
        {
            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
            ColorAttachment = 0,
            ClearValue = new VkClearValue
            {
                Color = new VkClearColorValue { Float0 = 0.32f, Float1 = 0.35f, Float2 = 0.40f, Float3 = 1f }
            }
        };

        VkClearRect* rects = stackalloc VkClearRect[32];
        int rectCount = 0;
        for (int row = 0; row < tiles; row++)
        {
            int top = Math.Min(clampedHeight, row * size / tiles);
            int bottom = Math.Min(clampedHeight, (row + 1) * size / tiles);
            if (bottom <= top) continue;

            for (int col = row % 2; col < tiles; col += 2)
            {
                int left = Math.Min(clampedWidth, col * size / tiles);
                int right = Math.Min(clampedWidth, (col + 1) * size / tiles);
                if (right <= left) continue;

                rects[rectCount++] = new VkClearRect
                {
                    Rect = new VkRect2D
                    {
                        Offset = new VkOffset2D { X = left, Y = top },
                        Extent = new VkExtent2D { Width = (uint)(right - left), Height = (uint)(bottom - top) }
                    },
                    BaseArrayLayer = 0,
                    LayerCount = tex.ArrayLayers
                };
            }
        }

        if (rectCount == 0)
        {
            return;
        }

        var beginInfo = new VkRenderPassBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
            RenderPass = rp,
            Framebuffer = fb,
            RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } }
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
        _renderPassesBegun++;
        _dev.CmdClearAttachments(cmd, 1, &clearAtt, (uint)rectCount, rects);
        _dev.CmdEndRenderPass(cmd);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batchSeq;
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        WaitForCompute();
        var res = GetComputeBuffer(buffer);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (res.LastUsedInBatchSeq == _batchSeq || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq))
        {
            var preBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = res.Buffer,
                Offset = 0,
                Size = VK_WHOLE_SIZE
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &preBarrier, 0, null);
        }
        _dev.CmdFillBuffer(cmd, res.Buffer, 0, VK_WHOLE_SIZE, 0u);
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = res.Buffer,
            Offset = 0,
            Size = VK_WHOLE_SIZE
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 1, &barrier, 0, null);
        res.LastUsedInBatchSeq = _batchSeq;
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        ClearColor(texture, NumericsVector4.Zero);
    }

    // -------------------------------------------------------------------------
    // Render Pass, Geometry & Resource Binding
    // -------------------------------------------------------------------------

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        if (pass.AppendTarget != _activeRenderPass.AppendTarget)
        {
            _bindingGeneration++;
        }
        _activeGraphicsPipeline = GetGraphicsPipeline(pass.Pipeline);
        _activeComputePipeline = null;
        _activeRenderPass = pass;

        if (pass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(pass.AppendTarget);
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            if (append.LastUsedInBatchSeq == _batchSeq || _context.IsBatchSeqInFlight(append.LastUsedInBatchSeq))
            {
                var preBarrier = new VkBufferMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                    DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                    SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                    Buffer = append.CounterBuffer,
                    Offset = 0,
                    Size = sizeof(uint)
                };
                _dev.CmdPipelineBarrier(cmd,
                    VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                    VK_PIPELINE_STAGE_TRANSFER_BIT,
                    0, 0, null, 1, &preBarrier, 0, null);
            }
            _dev.CmdFillBuffer(cmd, append.CounterBuffer, 0, sizeof(uint), 0u);
            var barrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = append.CounterBuffer,
                Offset = 0,
                Size = sizeof(uint)
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &barrier, 0, null);
            append.LastUsedInBatchSeq = _batchSeq;
        }
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (vertexBuffer.IsValid)
        {
            _boundVertexStreams[0] = new BoundVertexStream(GetBuffer(vertexBuffer), vertexStride, 0);
            _boundVertexStreamCount = 1;
        }
        else
        {
            Array.Clear(_boundVertexStreams);
            _boundVertexStreamCount = 0;
        }
        _boundIndexBuffer = indexBuffer.IsValid ? GetBuffer(indexBuffer) : null;
        _boundIndexByteOffset = indexBuffer.IsValid ? indexByteOffset : 0;
        _activeTopology = topology;
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (streams.Length > _boundVertexStreams.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"Vulkan preview supports at most {_boundVertexStreams.Length} simultaneous vertex streams.");
        }
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            _boundVertexStreams[i] = new BoundVertexStream(s.Buffer.IsValid ? GetBuffer(s.Buffer) : null, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            _boundIndexBuffer = GetBuffer(indexBuffer);
            _boundIndexByteOffset = indexByteOffset;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = new BoundConstantBuffer(buffer, 0, 0);
        if (!_boundConstantBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundConstantBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        var key = (stage, slot);
        var val = new BoundConstantBuffer(buffer, byteOffset, byteSize);
        if (!_boundConstantBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundConstantBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        var key = (stage, slot);
        bool mipRemoved = _boundTextureMips.Remove(key);
        if (mipRemoved || !_boundTextures.TryGetValue(key, out var prev) || prev != texture)
        {
            _boundTextures[key] = texture;
            _bindingGeneration++;
            if (slot >= 65536) _bindlessBindingGeneration++;
        }
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        var key = (stage, slot);
        bool texChanged = !_boundTextures.TryGetValue(key, out var prev) || prev != texture;
        bool mipChanged = !_boundTextureMips.TryGetValue(key, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundTextures[key] = texture;
            _boundTextureMips[key] = mipLevel;
            _bindingGeneration++;
            if (slot >= 65536) _bindlessBindingGeneration++;
        }
    }

    public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        bool changed = false;
        bool bindlessChanged = false;
        for (int i = 0; i < textures.Length; i++)
        {
            int slot = startSlot + i;
            var key = (stage, slot);
            var tex = textures[i];
            bool mipRemoved = _boundTextureMips.Remove(key);
            if (mipRemoved || !_boundTextures.TryGetValue(key, out var prev) || prev != tex)
            {
                _boundTextures[key] = tex;
                changed = true;
                if (slot >= 65536) bindlessChanged = true;
            }
        }
        if (changed) _bindingGeneration++;
        if (bindlessChanged) _bindlessBindingGeneration++;
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        var key = (stage, slot);
        if (!_boundSamplers.TryGetValue(key, out var prev) || prev != sampler)
        {
            _boundSamplers[key] = sampler;
            _bindingGeneration++;
        }
    }

    public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        bool changed = false;
        for (int i = 0; i < samplers.Length; i++)
        {
            var key = (stage, startSlot + i);
            var samp = samplers[i];
            if (!_boundSamplers.TryGetValue(key, out var prev) || prev != samp)
            {
                _boundSamplers[key] = samp;
                changed = true;
            }
        }
        if (changed) _bindingGeneration++;
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromComputeBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromAppendBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer)
    {
        var key = (stage, slot);
        var val = BoundStructuredSource.FromIndirectBuffer(argsBuffer);
        if (!_boundStructuredBuffers.TryGetValue(key, out var prev) || prev != val)
        {
            _boundStructuredBuffers[key] = val;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        bool removed = _boundComputeOutputIndirects.Remove(slot);
        if (removed || !_boundComputeOutputBuffers.TryGetValue(slot, out var prev) || prev != buffer)
        {
            _boundComputeOutputBuffers[slot] = buffer;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        bool mipRemoved = _boundComputeOutputMips.Remove(slot);
        if (mipRemoved || !_boundComputeOutputTextures.TryGetValue(slot, out var prev) || prev != texture)
        {
            _boundComputeOutputTextures[slot] = texture;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        bool texChanged = !_boundComputeOutputTextures.TryGetValue(slot, out var prev) || prev != texture;
        bool mipChanged = !_boundComputeOutputMips.TryGetValue(slot, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundComputeOutputTextures[slot] = texture;
            _boundComputeOutputMips[slot] = mipLevel;
            _bindingGeneration++;
        }
    }

    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
    {
        bool removed = _boundComputeOutputBuffers.Remove(slot);
        if (removed || !_boundComputeOutputIndirects.TryGetValue(slot, out var prev) || prev != argsBuffer)
        {
            _boundComputeOutputIndirects[slot] = argsBuffer;
            _bindingGeneration++;
        }
    }

    // -------------------------------------------------------------------------
    // Drawing & Compute Dispatch
    // -------------------------------------------------------------------------

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        ulong byteSize = checked((ulong)drawCount * IndirectStride);
        _context.CreateBufferSuballocated(byteSize,
            VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out ulong buffer, out var alloc);

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _dev.CmdFillBuffer(cmd, buffer, 0, byteSize, 0u);
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = buffer,
            Offset = 0,
            Size = byteSize
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, null, 1, &barrier, 0, null);

        int id = _nextHandleId++;
        var res = new IndirectBuffer(buffer, alloc, drawCount)
        {
            LastUsedInBatchSeq = _batchSeq
        };
        _indirectBuffers.Add(id, res);
        return new GpuIndirectBufferHandle(id);
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data)
    {
        ActiveProfiler?.RecordUpload(checked(data.Length * sizeof(uint)));
        var args = _indirectBuffers[argsBuffer.Id];
        if (data.IsEmpty || data.Length % 5 != 0 || data.Length / 5 > args.Capacity)
            throw new ArgumentException("Expected complete VkDrawIndexedIndirectCommand records within buffer capacity.", nameof(data));
        if (!_caps.DrawIndirectFirstInstance)
            for (int i = 4; i < data.Length; i += 5)
                if (data[i] != 0) throw new NotSupportedException("drawIndirectFirstInstance is unavailable.");
        args.Written = 0;
        RecordIndirectBufferCopyUpload(args, 0UL, MemoryMarshal.AsBytes(data), noOverwrite: false);
        args.Written = data.Length / 5;
    }

    internal void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data, bool noOverwrite)
    {
        var args = _indirectBuffers[argsBuffer.Id];
        if (commandOffset < 0 || data.IsEmpty || data.Length % 5 != 0)
            throw new ArgumentException("Expected complete VkDrawIndexedIndirectCommand records.", nameof(data));
        int count = data.Length / 5;
        if (commandOffset + count > args.Capacity)
            throw new ArgumentOutOfRangeException(nameof(commandOffset), "Indirect command range exceeds buffer capacity.");
        if (!_caps.DrawIndirectFirstInstance)
            for (int i = 4; i < data.Length; i += 5)
                if (data[i] != 0) throw new NotSupportedException("drawIndirectFirstInstance is unavailable.");
        RecordIndirectBufferCopyUpload(args, checked((ulong)commandOffset * IndirectStride), MemoryMarshal.AsBytes(data), noOverwrite);
        args.Written = Math.Max(args.Written, commandOffset + count);
    }

    private void RecordIndirectBufferCopyUpload(IndirectBuffer args, ulong dstOffset, ReadOnlySpan<byte> bytes, bool noOverwrite)
    {
        var stage = AllocateUploadRingSlice((ulong)bytes.Length, 16UL);
        bytes.CopyTo(new Span<byte>(stage.MappedPtr, bytes.Length));

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (!noOverwrite && (args.LastUsedInBatchSeq == _batchSeq || _context.IsBatchSeqInFlight(args.LastUsedInBatchSeq)))
        {
            var preBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = args.Buffer,
                Offset = dstOffset,
                Size = (ulong)bytes.Length
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &preBarrier, 0, null);
        }
        var region = new VkBufferCopy { SrcOffset = stage.Offset, DstOffset = dstOffset, Size = (ulong)bytes.Length };
        _dev.CmdCopyBuffer(cmd, stage.Buffer, args.Buffer, 1, &region);
        var postBarrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = args.Buffer,
            Offset = dstOffset,
            Size = (ulong)bytes.Length
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, null, 1, &postBarrier, 0, null);
        args.LastUsedInBatchSeq = _batchSeq;
    }

    internal void MarkIndirectArgumentsWritten(GpuIndirectBufferHandle argsBuffer, int commandCount)
    {
        var args = _indirectBuffers[argsBuffer.Id];
        args.Written = Math.Clamp(commandCount, 0, args.Capacity);
    }

    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
    {
        if (!_indirectBuffers.Remove(handle.Id, out var args)) return;
        InvalidatePersistentBindlessBuffer(args.Buffer);
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.Buffer,
            LastUsedBatchSeq = args.LastUsedInBatchSeq,
            Handle = args.Buffer,
            Allocation = args.Allocation
        });
        _bindingGeneration++;
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        MultiDrawIndexedIndirect(argsBuffer, byteOffset, 1);

    public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        DrawIndirectRange(argsBuffer, byteOffset, drawCount);

    public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount)
    {
        if (!Capabilities.SupportsIndirectCount)
            throw new NotSupportedException("Vulkan drawIndirectCount capability is unavailable on this device.");
        var counts = GetComputeBuffer(counter);
        if (counterOffset < 0 || (counterOffset & 3) != 0 || counterOffset > counts.ByteSize - sizeof(uint))
            throw new ArgumentOutOfRangeException(nameof(counterOffset));
        DrawIndirectRange(argsBuffer, byteOffset, maxDrawCount, counts, (ulong)counterOffset);
    }

    public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers)
    {
        if (workers < 2 || workers > 32 || workers > drawCount) throw new ArgumentOutOfRangeException(nameof(workers));
        DrawIndirectRange(argsBuffer, byteOffset, drawCount, workers: workers);
    }

    private void DrawIndirectRange(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount,
        VkComputeBufferResource? counterResource = null, ulong counterOffset = 0, int workers = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        if (workers == 0 && drawCount > 1)
        {
            if (!Capabilities.SupportsMultiDrawIndirect)
                throw new NotSupportedException("Vulkan multiDrawIndirect capability is unavailable on this device.");
            if ((uint)drawCount > Capabilities.MaxMultiDrawIndirectCount)
                throw new NotSupportedException($"Requested {drawCount} draws exceed the enabled multiDrawIndirect limit ({Capabilities.MaxMultiDrawIndirectCount}).");
        }
        if (!_indirectBuffers.TryGetValue(argsBuffer.Id, out var args))
            throw new InvalidOperationException($"Invalid Vulkan indirect buffer handle {argsBuffer.Id}.");
        if (byteOffset < 0 || byteOffset % IndirectStride != 0 || byteOffset / IndirectStride > args.Written - drawCount)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Draw range must cover initialized, complete indirect commands.");
        if (_activeGraphicsPipeline is null || _boundVertexStreamCount == 0 || _boundIndexBuffer is null)
            throw new InvalidOperationException("Indexed indirect drawing requires a pipeline, vertex and index buffers.");
        if (drawCount > 1 || counterResource != null)
        {
            _multiDrawIndirectCalls++;
        }
        _indirectDrawsSubmitted += drawCount;
        ExecuteGraphicsDraw(_activeGraphicsPipeline, true, drawCount, 0, true, null,
            indirectArgs: args, indirectOffset: (ulong)byteOffset, counterResource: counterResource, counterOffset: counterOffset, workers: workers);
    }

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexed.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexed.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true, topologyOverride: null);
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexedInstanced.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexedInstanced.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true,
            topologyOverride: null, instanceCount: instanceCount, baseVertex: baseVertex, startInstance: startInstance);
    }

    public void DrawVertices(int vertexCount)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawVertices.");
        ExecuteGraphicsDraw(pipeline, indexed: false, count: vertexCount, startIndex: 0, useVertexBuffer: _boundVertexStreamCount > 0 && pipeline.VertexAttributes.Length > 0, topologyOverride: null);
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawAppendPoints.");
        var append = GetAppendBuffer(appendBuffer);

        _context.CreateBufferSuballocated(
            sizeof(uint),
            VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong stageBuf,
            out var stageAlloc,
            preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
        uint count;
        try
        {
            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            var pre = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = append.CounterBuffer,
                Offset = 0,
                Size = sizeof(uint)
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &pre, 0, null);
            var copy = new VkBufferCopy { SrcOffset = 0, DstOffset = 0, Size = sizeof(uint) };
            _dev.CmdCopyBuffer(cmd, append.CounterBuffer, stageBuf, 1, &copy);
            var post = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_HOST_READ_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = stageBuf,
                Offset = 0,
                Size = sizeof(uint)
            };
            _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
                0, 0, null, 1, &post, 0, null);
            FlushPendingCommands();
            count = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(stageAlloc.MappedPtr, sizeof(uint)));
        }
        finally
        {
            _dev.DestroyBuffer(_context.Device, stageBuf, null);
            _context.FreeSuballocation(stageAlloc);
        }

        int drawCount = (int)Math.Min(count, (uint)append.Capacity);
        if (drawCount <= 0)
        {
            return;
        }

        ExecuteGraphicsDraw(pipeline, indexed: false, count: drawCount, startIndex: 0, useVertexBuffer: false, topologyOverride: PreviewPrimitiveTopology.PointList);
    }

    private void ExecuteGraphicsDraw(
        VkGraphicsPipelineResource pipeline,
        bool indexed,
        int count,
        int startIndex,
        bool useVertexBuffer,
        PreviewPrimitiveTopology? topologyOverride,
        int instanceCount = 1,
        int baseVertex = 0,
        int startInstance = 0,
        IndirectBuffer? indirectArgs = null,
        ulong indirectOffset = 0,
        VkComputeBufferResource? counterResource = null,
        ulong counterOffset = 0,
        int workers = 0)
    {
        if (count <= 0)
        {
            return;
        }

        ulong indirectBuffer = indirectArgs?.Buffer ?? 0UL;
        ulong counter = counterResource?.Buffer ?? 0UL;

        Span<GpuTextureHandle> colorHandles = stackalloc GpuTextureHandle[8];
        int colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
        Span<uint> colorFormats = stackalloc uint[8];
        uint sampleBits = VK_SAMPLE_COUNT_1_BIT;
        uint fbWidth = (uint)Math.Max(1, _activeRenderPass.ViewportWidth);
        uint fbHeight = (uint)Math.Max(1, _activeRenderPass.ViewportHeight);
        uint fbLayers = uint.MaxValue;

        bool useSubresourceView = _activeRenderPass.RenderTargetArraySlice >= 0 || _activeRenderPass.RenderTargetMipSlice > 0;
        for (int i = 0; i < colorCount; i++)
        {
            var tex = GetTexture(colorHandles[i]);
            _scratchColorTargets[i] = tex;
            colorFormats[i] = tex.Format.VkFormat;
            sampleBits = tex.SampleCountBits;
            int mip = i == 0 && useSubresourceView ? _activeRenderPass.RenderTargetMipSlice : 0;
            fbWidth = (uint)Math.Max(1, tex.Desc.Width >> mip);
            fbHeight = (uint)Math.Max(1, tex.Desc.Height >> mip);
            uint targetLayers = i == 0 && _activeRenderPass.RenderTargetArraySlice >= 0 ? 1u : tex.ArrayLayers;
            fbLayers = Math.Min(fbLayers, targetLayers);
        }

        VkTextureResource? depthTarget = _activeRenderPass.DepthTarget.IsValid ? GetTexture(_activeRenderPass.DepthTarget) : null;
        uint depthFormat = depthTarget?.Format.VkFormat ?? VK_FORMAT_UNDEFINED;
        if (depthTarget != null)
        {
            if (colorCount == 0)
            {
                sampleBits = depthTarget.SampleCountBits;
                fbWidth = (uint)depthTarget.Desc.Width;
                fbHeight = (uint)depthTarget.Desc.Height;
            }
            fbLayers = Math.Min(fbLayers, depthTarget.ArrayLayers);
        }
        if (fbLayers == uint.MaxValue || fbLayers == 0)
        {
            fbLayers = 1;
        }

        bool anyPendingColorClear = false;
        bool allPendingColorClear = colorCount > 0;
        for (int i = 0; i < colorCount; i++)
        {
            if (_scratchColorTargets[i].HasPendingColorClear) anyPendingColorClear = true;
            else allPendingColorClear = false;
        }
        bool useLoadOpClearColor = false;
        if (anyPendingColorClear)
        {
            if (allPendingColorClear && !useSubresourceView)
            {
                useLoadOpClearColor = true;
            }
            else
            {
                for (int i = 0; i < colorCount; i++) MaterializePendingClear(_scratchColorTargets[i]);
            }
        }
        bool useLoadOpClearDepth = depthTarget != null && depthTarget.HasPendingDepthClear;

        // Compile graphics pipeline against the base LOAD_OP_LOAD render pass (compatible with LOAD_OP_CLEAR per Vulkan spec!)
        // so LOAD_OP_CLEAR never forces duplicate graphics pipeline compilations.
        var baseRpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong baseRenderPass = GetOrCreateRenderPass(baseRpKey);
        var rpKey = (useLoadOpClearColor || useLoadOpClearDepth)
            ? RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: useLoadOpClearColor, clearDepthOnLoad: useLoadOpClearDepth)
            : baseRpKey;
        ulong renderPass = (useLoadOpClearColor || useLoadOpClearDepth)
            ? GetOrCreateRenderPass(rpKey)
            : baseRenderPass;

        PreviewPrimitiveTopology topology = topologyOverride ?? _activeTopology;
        ulong vkPipeline = GetOrCreateCompiledGraphicsPipeline(pipeline, baseRpKey, baseRenderPass, topology, depthTarget != null, depthTarget?.Format.HasStencil == true, countAsDrawTimeCompile: true);

        int attachmentCount = colorCount + (depthTarget != null ? 1 : 0);
        for (int i = 0; i < colorCount; i++)
        {
            _scratchAttachmentViews[i] = i == 0 && useSubresourceView
                ? GetOrCreateSubresourceAttachmentView(_scratchColorTargets[i], _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice)
                : _scratchColorTargets[i].AttachmentView;
        }
        if (depthTarget != null) _scratchAttachmentViews[colorCount] = depthTarget.AttachmentView;

        // Framebuffer is compatible across LOAD_OP_CLEAR and LOAD_OP_LOAD render passes per Vulkan spec!
        // Create the framebuffer against baseRenderPass so LOAD_OP_CLEAR and LOAD_OP_LOAD share ONE VkFramebuffer!
        ulong framebuffer = GetOrCreateFramebuffer(baseRenderPass, _scratchAttachmentViews.AsSpan(0, attachmentCount), fbWidth, fbHeight, fbLayers);

        // DXBC produces Direct3D clip coordinates. Vulkan 1.1 negative height
        // preserves the viewport rectangle while applying the D3D Y convention.
        bool d3dViewport = pipeline.Stages[0].FromDxbc;
        var viewport = new VkViewport
        {
            X = _activeRenderPass.ViewportX,
            Y = _activeRenderPass.ViewportY + (d3dViewport ? _activeRenderPass.ViewportHeight : 0),
            Width = _activeRenderPass.ViewportWidth,
            Height = d3dViewport ? -_activeRenderPass.ViewportHeight : _activeRenderPass.ViewportHeight,
            MinDepth = 0f,
            MaxDepth = 1f
        };
        var scissor = new VkRect2D
        {
            Offset = new VkOffset2D { X = Math.Max(0, _activeRenderPass.ViewportX), Y = Math.Max(0, _activeRenderPass.ViewportY) },
            Extent = new VkExtent2D { Width = (uint)Math.Max(1, _activeRenderPass.ViewportWidth), Height = (uint)Math.Max(1, _activeRenderPass.ViewportHeight) }
        };

        void StampDrawResourcesInActiveBatch()
        {
            if (useVertexBuffer)
            {
                for (int i = 0; i < _boundVertexStreamCount; i++)
                {
                    if (_boundVertexStreams[i].Buffer is { } vb) vb.LastUsedInBatchSeq = _batchSeq;
                }
            }
            if (indexed && _boundIndexBuffer != null)
            {
                _boundIndexBuffer.LastUsedInBatchSeq = _batchSeq;
            }
            if (_activeRenderPass.AppendTarget.IsValid)
            {
                GetAppendBuffer(_activeRenderPass.AppendTarget).LastUsedInBatchSeq = _batchSeq;
            }
            if (indirectArgs != null)
            {
                indirectArgs.LastUsedInBatchSeq = _batchSeq;
            }
            if (counterResource != null)
            {
                counterResource.LastUsedInBatchSeq = _batchSeq;
            }
        }

        // O(1) fast path: active render pass, identical pipeline, no pending clears, and zero resource binding mutations since previous draw.
        if (workers == 0 && _inRenderPass && !useLoadOpClearColor && !useLoadOpClearDepth &&
            _activeRpHandle == renderPass && _activeFbHandle == framebuffer &&
            _activeFbWidth == fbWidth && _activeFbHeight == fbHeight && _activeFbLayers == fbLayers &&
            _shadowBoundPipeline == vkPipeline &&
            _shadowDescriptorPipeline == vkPipeline &&
            _shadowDescriptorGen == _bindingGeneration)
        {
            StampDrawResourcesInActiveBatch();
            _descriptorSetsReused += _shadowDescriptorSetCount;
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batchSeq;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batchSeq;
            _drawCalls++;
            RecordDraw(_batchCmd, pipeline, vkPipeline, viewport, scissor, _shadowDescriptorSets, _shadowDescriptorSetCount,
                _shadowDynamicOffsets, _shadowDynamicOffsetCount,
                useVertexBuffer, indexed, count, instanceCount, startIndex, baseVertex, startInstance,
                indirectBuffer, indirectOffset, counter, counterOffset, individual: false, useShadowState: true);
            return;
        }

        // Flush BEFORE descriptor resolution if secondary command pools from an earlier parallel draw are still live in this batch.
        if (workers > 0 && _batchOpen && _recordersLastUsedBatchSeq == _batchSeq)
        {
            FlushPendingCommands();
        }

        _scratchSampledTextures.Clear();
        _scratchStorageTextures.Clear();
        int dynamicOffsetCount = 0;
        int descriptorSetCount = ResolveAndWriteDescriptorSets(
            pipeline.SetLayouts,
            pipeline.SetsByIndex,
            pipeline.EntriesPerSet,
            pipeline.RequiredCountsPerSet,
            pipeline.SetUsesUpdateAfterBind,
            pipeline.SetHasRuntimeArray,
            pipeline.PersistentBindlessSets,
            isCompute: false,
            asyncComputeSets: null,
            _scratchDescriptorSets,
            ref _scratchDynamicOffsets,
            out dynamicOffsetCount,
            _scratchSampledTextures,
            _scratchStorageTextures);

        // Materialize pending clears on any sampled/storage input textures before reading them in shaders.
        for (int i = 0; i < _scratchSampledTextures.Count; i++) MaterializePendingClear(_scratchSampledTextures[i]);
        for (int i = 0; i < _scratchStorageTextures.Count; i++) MaterializePendingClear(_scratchStorageTextures[i]);

        // Stamp resources AFTER ResolveAndWriteDescriptorSets (in case a persistent bindless update flushed & incremented _batchSeq).
        StampDrawResourcesInActiveBatch();

        bool needsTransitions = useLoadOpClearColor || useLoadOpClearDepth;
        if (!needsTransitions)
        {
            for (int i = 0; i < _scratchSampledTextures.Count; i++)
            {
                var st = _scratchSampledTextures[i];
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                if (st.CurrentLayout != targetLayout) { needsTransitions = true; break; }
            }
        }
        if (!needsTransitions)
        {
            for (int i = 0; i < _scratchStorageTextures.Count; i++)
            {
                if (_scratchStorageTextures[i].CurrentLayout != VK_IMAGE_LAYOUT_GENERAL) { needsTransitions = true; break; }
            }
        }
        if (!needsTransitions)
        {
            for (int i = 0; i < colorCount; i++)
            {
                if (_scratchColorTargets[i].CurrentLayout != VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL) { needsTransitions = true; break; }
            }
        }
        if (!needsTransitions && depthTarget != null && depthTarget.CurrentLayout != VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
        {
            needsTransitions = true;
        }

        nint cmd = EnsureBatchRecording();
        bool canCoalesce = workers == 0 && _inRenderPass && !needsTransitions &&
                           _activeRpHandle == renderPass && _activeFbHandle == framebuffer &&
                           _activeFbWidth == fbWidth && _activeFbHeight == fbHeight && _activeFbLayers == fbLayers;

        if (!canCoalesce)
        {
            EndActiveRenderPass();

            // Coalesce all needed image layout transitions into ONE vkCmdPipelineBarrier call (zero per-draw heap allocs).
            int barrierCount = 0;
            uint unionSrcStage = 0u;
            uint unionDstStage = 0u;
            for (int i = 0; i < _scratchSampledTextures.Count; i++)
            {
                var st = _scratchSampledTextures[i];
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                if (st.CurrentLayout != targetLayout)
                {
                    AppendCoalescedImageBarrier(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                st.LastUsedInBatchSeq = _batchSeq;
            }
            for (int i = 0; i < _scratchStorageTextures.Count; i++)
            {
                var st = _scratchStorageTextures[i];
                if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
                {
                    AppendCoalescedImageBarrier(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                st.LastUsedInBatchSeq = _batchSeq;
            }
            for (int i = 0; i < colorCount; i++)
            {
                var ct = _scratchColorTargets[i];
                if (ct.CurrentLayout != VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL)
                {
                    AppendCoalescedImageBarrier(ct, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                ct.LastUsedInBatchSeq = _batchSeq;
            }
            if (depthTarget != null)
            {
                if (depthTarget.CurrentLayout != VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
                {
                    AppendCoalescedImageBarrier(depthTarget, depthTarget.Format.AspectMask, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                depthTarget.LastUsedInBatchSeq = _batchSeq;
            }
            if (barrierCount > 0)
            {
                FlushCoalescedImageBarriers(cmd, barrierCount, unionSrcStage, unionDstStage);
            }

            VkClearValue* clearValues = stackalloc VkClearValue[Math.Max(1, attachmentCount)];
            uint clearValueCount = 0u;
            if (useLoadOpClearColor || useLoadOpClearDepth)
            {
                clearValueCount = (uint)attachmentCount;
                for (int i = 0; i < colorCount; i++)
                {
                    var ct = _scratchColorTargets[i];
                    if (useLoadOpClearColor)
                    {
                        var c = ct.PendingColorClearValue;
                        clearValues[i] = new VkClearValue
                        {
                            Color = new VkClearColorValue { Float0 = c.X, Float1 = c.Y, Float2 = c.Z, Float3 = c.W }
                        };
                        ct.HasPendingColorClear = false;
                        if (!ct.HasPendingDepthClear) _texturesWithPendingClear.Remove(ct);
                    }
                    else
                    {
                        clearValues[i] = default;
                    }
                }
                if (depthTarget != null)
                {
                    if (useLoadOpClearDepth)
                    {
                        clearValues[colorCount] = new VkClearValue
                        {
                            DepthStencil = new VkClearDepthStencilValue { Depth = depthTarget.PendingDepthClearValue, Stencil = 0u }
                        };
                        depthTarget.HasPendingDepthClear = false;
                        if (!depthTarget.HasPendingColorClear) _texturesWithPendingClear.Remove(depthTarget);
                    }
                    else
                    {
                        clearValues[colorCount] = default;
                    }
                }
            }

            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = renderPass,
                Framebuffer = framebuffer,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = fbWidth, Height = fbHeight } },
                ClearValueCount = clearValueCount,
                PClearValues = clearValueCount > 0 ? clearValues : null
            };
            _dev.CmdBeginRenderPass(cmd, &beginInfo, workers == 0 ? VK_SUBPASS_CONTENTS_INLINE : 1u);
            _renderPassesBegun++;
            if (workers == 0)
            {
                _inRenderPass = true;
                // After a LOAD_OP_CLEAR render pass begins, subsequent draws with LOAD_OP_LOAD on the same attachments
                // can safely coalesce into the already-open render pass because the clear has already occurred at BeginRenderPass!
                _activeRpHandle = baseRenderPass;
                _activeFbHandle = framebuffer;
                _activeFbWidth = fbWidth;
                _activeFbHeight = fbHeight;
                _activeFbLayers = fbLayers;
                ResetRenderPassShadowState();
            }
        }
        else
        {
            for (int i = 0; i < _scratchSampledTextures.Count; i++) _scratchSampledTextures[i].LastUsedInBatchSeq = _batchSeq;
            for (int i = 0; i < _scratchStorageTextures.Count; i++) _scratchStorageTextures[i].LastUsedInBatchSeq = _batchSeq;
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batchSeq;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batchSeq;
        }

        _drawCalls++;
        if (workers == 0)
        {
            RecordDraw(cmd, pipeline, vkPipeline, viewport, scissor, _scratchDescriptorSets, descriptorSetCount,
                _scratchDynamicOffsets, dynamicOffsetCount, useVertexBuffer, indexed,
                count, instanceCount, startIndex, baseVertex, startInstance, indirectBuffer, indirectOffset, counter, counterOffset,
                individual: false, useShadowState: true);
            _shadowDescriptorPipeline = vkPipeline;
            _shadowDescriptorGen = _bindingGeneration;
        }
        else
        {
            ulong[] parallelSets = descriptorSetCount > 0 ? _scratchDescriptorSets.AsSpan(0, descriptorSetCount).ToArray() : [];
            uint[] parallelDynOffsets = dynamicOffsetCount > 0 ? _scratchDynamicOffsets.AsSpan(0, dynamicOffsetCount).ToArray() : [];
            RecordParallel(cmd, workers, pipeline, vkPipeline, viewport, scissor, parallelSets, parallelDynOffsets,
                renderPass, framebuffer, count, indirectBuffer, indirectOffset);
            _dev.CmdEndRenderPass(cmd);
            _recordersLastUsedBatchSeq = _batchSeq;
        }
    }

    private void AppendCoalescedImageBarrier(
        VkTextureResource tex,
        uint aspectMask,
        uint newLayout,
        ref int barrierCount,
        ref uint unionSrcStage,
        ref uint unionDstStage)
    {
        if (tex.CurrentLayout == newLayout)
        {
            return;
        }
        if (barrierCount >= _scratchImageBarriers.Length)
        {
            Array.Resize(ref _scratchImageBarriers, _scratchImageBarriers.Length * 2);
        }
        (uint srcStage, uint srcAccess) = VulkanContext.LayoutToStageAccess(tex.CurrentLayout, isSource: true);
        (uint dstStage, uint dstAccess) = VulkanContext.LayoutToStageAccess(newLayout, isSource: false);
        unionSrcStage |= srcStage;
        unionDstStage |= dstStage;
        _scratchImageBarriers[barrierCount++] = new VkImageMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = tex.CurrentLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Image = tex.Image,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = 0,
                LevelCount = (uint)tex.Desc.MipLevels,
                BaseArrayLayer = 0,
                LayerCount = tex.ArrayLayers
            }
        };
        tex.CurrentLayout = newLayout;
    }

    private void FlushCoalescedImageBarriers(nint cmd, int barrierCount, uint unionSrcStage, uint unionDstStage)
    {
        if (barrierCount <= 0) return;
        fixed (VkImageMemoryBarrier* pBarriers = _scratchImageBarriers)
        {
            _dev.CmdPipelineBarrier(cmd, unionSrcStage, unionDstStage, 0, 0, null, 0, null, (uint)barrierCount, pBarriers);
        }
        _coalescedBarrierCalls++;
    }

    private void RecordParallel(nint primary, int workers, VkGraphicsPipelineResource pipeline, ulong vkPipeline,
        VkViewport viewport, VkRect2D scissor, ulong[] descriptorSets, uint[] dynamicOffsets, ulong renderPass, ulong framebuffer,
        int count, ulong indirectBuffer, ulong indirectOffset)
    {
        var recorders = GetRecorders(workers);
        // Each pool has one writer. Replay in slice order even when workers finish out of order.
        System.Threading.Tasks.Parallel.For(0, workers, i =>
        {
            int first = (int)((long)count * i / workers);
            int end = (int)((long)count * (i + 1) / workers);
            var lane = recorders[i];
            lane.Begin(renderPass, framebuffer);
            RecordDraw(lane.Command, pipeline, vkPipeline, viewport, scissor, descriptorSets, descriptorSets.Length,
                dynamicOffsets, dynamicOffsets.Length, true, true,
                end - first, 1, 0, 0, 0, indirectBuffer, indirectOffset + (ulong)first * IndirectStride, 0, 0,
                individual: true, useShadowState: false);
            lane.End();
        });
        nint* commands = stackalloc nint[workers];
        for (int i = 0; i < workers; i++) commands[i] = recorders[i].Command;
        _dev.CmdExecuteCommands(primary, (uint)workers, commands);
    }

    private void RecordDraw(nint cmd, VkGraphicsPipelineResource pipeline, ulong vkPipeline, VkViewport viewport,
        VkRect2D scissor, ulong[] descriptorSets, int descriptorSetCount, uint[] dynamicOffsets, int dynamicOffsetCount,
        bool useVertexBuffer, bool indexed, int count, int instanceCount,
        int startIndex, int baseVertex, int startInstance, ulong indirectBuffer, ulong indirectOffset,
        ulong counter, ulong counterOffset, bool individual, bool useShadowState)
    {
        if (!useShadowState || _shadowBoundPipeline != vkPipeline)
        {
            _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, vkPipeline);
            if (useShadowState) _shadowBoundPipeline = vkPipeline;
        }
        if (!useShadowState || !_hasShadowViewport ||
            _shadowViewport.X != viewport.X || _shadowViewport.Y != viewport.Y ||
            _shadowViewport.Width != viewport.Width || _shadowViewport.Height != viewport.Height ||
            _shadowViewport.MinDepth != viewport.MinDepth || _shadowViewport.MaxDepth != viewport.MaxDepth)
        {
            _dev.CmdSetViewport(cmd, 0, 1, &viewport);
            if (useShadowState) { _shadowViewport = viewport; _hasShadowViewport = true; }
        }
        if (!useShadowState || !_hasShadowScissor ||
            _shadowScissor.Offset.X != scissor.Offset.X || _shadowScissor.Offset.Y != scissor.Offset.Y ||
            _shadowScissor.Extent.Width != scissor.Extent.Width || _shadowScissor.Extent.Height != scissor.Extent.Height)
        {
            _dev.CmdSetScissor(cmd, 0, 1, &scissor);
            if (useShadowState) { _shadowScissor = scissor; _hasShadowScissor = true; }
        }
        if (!useShadowState || !_hasShadowStencilRef || _shadowStencilRef != _activeRenderPass.StencilReference)
        {
            _dev.CmdSetStencilReference(cmd, VK_STENCIL_FACE_FRONT_AND_BACK, _activeRenderPass.StencilReference);
            if (useShadowState) { _shadowStencilRef = _activeRenderPass.StencilReference; _hasShadowStencilRef = true; }
        }
        float biasUnits = pipeline.Desc.State.OffsetUnits;
        float biasFactor = pipeline.Desc.State.OffsetFactor;
        if (!useShadowState || !_hasShadowDepthBias || _shadowDepthBiasUnits != biasUnits || _shadowDepthBiasFactor != biasFactor)
        {
            _dev.CmdSetDepthBias(cmd, biasUnits, 0f, biasFactor);
            if (useShadowState) { _shadowDepthBiasUnits = biasUnits; _shadowDepthBiasFactor = biasFactor; _hasShadowDepthBias = true; }
        }

        if (descriptorSetCount > 0)
        {
            bool bindDescriptors = !useShadowState ||
                _shadowDescriptorPipelineLayout != pipeline.PipelineLayout ||
                _shadowDescriptorSetCount != descriptorSetCount ||
                _shadowDynamicOffsetCount != dynamicOffsetCount;
            if (!bindDescriptors)
            {
                if (_shadowDescriptorSets.Length < descriptorSetCount)
                {
                    bindDescriptors = true;
                }
                else
                {
                    for (int i = 0; i < descriptorSetCount; i++)
                    {
                        if (_shadowDescriptorSets[i] != descriptorSets[i])
                        {
                            bindDescriptors = true;
                            break;
                        }
                    }
                }
            }
            if (!bindDescriptors)
            {
                if (_shadowDynamicOffsets.Length < dynamicOffsetCount)
                {
                    bindDescriptors = true;
                }
                else
                {
                    for (int i = 0; i < dynamicOffsetCount; i++)
                    {
                        if (_shadowDynamicOffsets[i] != dynamicOffsets[i])
                        {
                            bindDescriptors = true;
                            break;
                        }
                    }
                }
            }
            if (bindDescriptors)
            {
                fixed (ulong* pSets = descriptorSets)
                fixed (uint* pDyn = dynamicOffsets)
                {
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                        0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                }
                if (useShadowState)
                {
                    _shadowDescriptorPipelineLayout = pipeline.PipelineLayout;
                    _shadowDescriptorSetCount = descriptorSetCount;
                    if (_shadowDescriptorSets.Length < descriptorSetCount)
                    {
                        _shadowDescriptorSets = new ulong[Math.Max(descriptorSetCount, _shadowDescriptorSets.Length * 2)];
                    }
                    for (int i = 0; i < descriptorSetCount; i++) _shadowDescriptorSets[i] = descriptorSets[i];
                    _shadowDynamicOffsetCount = dynamicOffsetCount;
                    if (_shadowDynamicOffsets.Length < dynamicOffsetCount)
                    {
                        _shadowDynamicOffsets = new uint[Math.Max(dynamicOffsetCount, _shadowDynamicOffsets.Length * 2)];
                    }
                    for (int i = 0; i < dynamicOffsetCount; i++)
                    {
                        _shadowDynamicOffsets[i] = dynamicOffsets[i];
                    }
                }
            }
        }

        if (useVertexBuffer && pipeline.VertexBindings.Length > 0)
        {
            int bindCount = Math.Max(_boundVertexStreamCount, pipeline.VertexBindings.Length);
            ulong* vbs = stackalloc ulong[bindCount];
            ulong* offsets = stackalloc ulong[bindCount];
            bool vbChanged = !useShadowState || _shadowVertexCount != bindCount;
            for (int i = 0; i < bindCount; i++)
            {
                if (i < _boundVertexStreamCount && _boundVertexStreams[i].Buffer is { } streamBuf)
                {
                    ResolveActiveBufferAndBaseOffset(streamBuf, out ulong vbHandle, out ulong vbBaseOffset);
                    vbs[i] = vbHandle;
                    offsets[i] = vbBaseOffset + (ulong)Math.Max(0, _boundVertexStreams[i].Offset);
                }
                else
                {
                    vbs[i] = _dummyBuffer;
                    offsets[i] = 0;
                }
                if (!vbChanged && (_shadowVertexBuffers[i] != vbs[i] || _shadowVertexOffsets[i] != offsets[i]))
                {
                    vbChanged = true;
                }
            }
            if (vbChanged)
            {
                _dev.CmdBindVertexBuffers(cmd, 0, (uint)bindCount, vbs, offsets);
                if (useShadowState)
                {
                    _shadowVertexCount = bindCount;
                    for (int i = 0; i < bindCount; i++) { _shadowVertexBuffers[i] = vbs[i]; _shadowVertexOffsets[i] = offsets[i]; }
                }
            }
        }

        if (indexed)
        {
            uint indexType = _boundIndexBuffer!.Kind == PreviewBufferKind.Index16 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32;
            ResolveActiveBufferAndBaseOffset(_boundIndexBuffer, out ulong idxHandle, out ulong idxBaseOffset);
            ulong indexOffset = idxBaseOffset + (ulong)_boundIndexByteOffset;
            if (!useShadowState || !_hasShadowIndex || _shadowIndexBuffer != idxHandle ||
                _shadowIndexOffset != indexOffset || _shadowIndexType != indexType)
            {
                _dev.CmdBindIndexBuffer(cmd, idxHandle, indexOffset, indexType);
                if (useShadowState)
                {
                    _shadowIndexBuffer = idxHandle;
                    _shadowIndexOffset = indexOffset;
                    _shadowIndexType = indexType;
                    _hasShadowIndex = true;
                }
            }
            if (counter != 0)
                _dev.CmdDrawIndexedIndirectCount(cmd, indirectBuffer, indirectOffset, counter, counterOffset, (uint)count, IndirectStride);
            else if (individual)
            {
                for (int i = 0; i < count; i++)
                    _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset + (ulong)i * IndirectStride, 1, IndirectStride);
            }
            else if (indirectBuffer != 0)
                _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset, (uint)count, IndirectStride);
            else
                _dev.CmdDrawIndexed(cmd, (uint)count, checked((uint)instanceCount), (uint)startIndex, baseVertex, checked((uint)startInstance));
        }
        else
        {
            _dev.CmdDraw(cmd, (uint)count, checked((uint)instanceCount), 0, checked((uint)startInstance));
        }
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => DispatchCore(groupsX, groupsY, groupsZ, false);

    public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (!_caps.AsyncCompute) throw new NotSupportedException("A second compute-capable queue is required.");
        DispatchCore(groupsX, groupsY, groupsZ, true);
    }

    public void WaitForCompute()
    {
        if (_pendingComputeSets == null) return;
        _computeLane!.Wait();
        foreach (var (pool, set) in _pendingComputeSets) _context.FreeDescriptorSet(pool, set);
        _pendingComputeSets = null;
    }

    private void DispatchCore(uint groupsX, uint groupsY, uint groupsZ, bool asynchronous)
    {
        WaitForCompute();
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
        {
            return;
        }

        if (asynchronous)
        {
            FlushPendingCommands();
        }

        var asyncAllocatedSets = asynchronous ? new List<(ulong Pool, ulong Set)>() : null;
        _scratchSampledTextures.Clear();
        _scratchStorageTextures.Clear();

        try
        {
            int descriptorSetCount = ResolveAndWriteDescriptorSets(
                pipeline.SetLayouts,
                pipeline.SetsByIndex,
                pipeline.EntriesPerSet,
                pipeline.RequiredCountsPerSet,
                pipeline.SetUsesUpdateAfterBind,
                pipeline.SetHasRuntimeArray,
                pipeline.PersistentBindlessSets,
                isCompute: true,
                asyncComputeSets: asyncAllocatedSets,
                _scratchDescriptorSets,
                ref _scratchDynamicOffsets,
                out int dynamicOffsetCount,
                _scratchSampledTextures,
                _scratchStorageTextures);

            for (int i = 0; i < _scratchSampledTextures.Count; i++) MaterializePendingClear(_scratchSampledTextures[i]);
            for (int i = 0; i < _scratchStorageTextures.Count; i++) MaterializePendingClear(_scratchStorageTextures[i]);

            void Record(nint cmd)
            {
                int barrierCount = 0;
                uint unionSrcStage = 0u;
                uint unionDstStage = 0u;
                for (int i = 0; i < _scratchSampledTextures.Count; i++)
                {
                    var st = _scratchSampledTextures[i];
                    // If the same texture is simultaneously bound as a storage image in this compute dispatch (e.g. Hi-Z mip build),
                    // keep it in VK_IMAGE_LAYOUT_GENERAL for both descriptors so layout transitions never conflict.
                    if (_scratchStorageTextures.Contains(st))
                    {
                        st.LastUsedInBatchSeq = _batchSeq;
                        continue;
                    }
                    uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                    if (st.CurrentLayout != targetLayout)
                    {
                        AppendCoalescedImageBarrier(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                    }
                    st.LastUsedInBatchSeq = _batchSeq;
                }
                for (int i = 0; i < _scratchStorageTextures.Count; i++)
                {
                    var st = _scratchStorageTextures[i];
                    if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
                    {
                        AppendCoalescedImageBarrier(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                    }
                    st.LastUsedInBatchSeq = _batchSeq;
                }
                if (barrierCount > 0)
                {
                    FlushCoalescedImageBarriers(cmd, barrierCount, unionSrcStage, unionDstStage);
                }

                _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.Pipeline);
                if (descriptorSetCount > 0)
                {
                    fixed (ulong* pSets = _scratchDescriptorSets)
                    fixed (uint* pDyn = _scratchDynamicOffsets)
                    {
                        _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout,
                            0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                    }
                }

                _dev.CmdDispatch(cmd, groupsX, groupsY, groupsZ);
                _computeDispatches++;

                var memBarrier = new VkMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
                    DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT |
                        VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT
                };
                _dev.CmdPipelineBarrier(cmd,
                    VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                    VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                    0, 1, &memBarrier, 0, null, 0, null);
            }

            if (asynchronous)
            {
                _computeLane ??= new VulkanCommandLane(_context, secondary: false);
                _computeLane.Begin();
                Record(_computeLane.Command);
                _computeLane.End();
                _computeLane.SubmitCompute();
                _pendingComputeSets = asyncAllocatedSets;
            }
            else
            {
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                Record(cmd);
            }
        }
        finally
        {
            if (asynchronous && _pendingComputeSets == null && asyncAllocatedSets != null)
            {
                foreach (var (pool, set) in asyncAllocatedSets) _context.FreeDescriptorSet(pool, set);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Copy, Resolve, Capability Checks & Top-Down ReadPixels
    // -------------------------------------------------------------------------

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        MaterializePendingClear(src);
        if (dst.HasPendingColorClear)
        {
            dst.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(dst);
        }
        bool doResolve = resolveMultisample || (src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT);

        if (doResolve && src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT)
        {
            if (src.Format.VkFormat == dst.Format.VkFormat &&
                src.Desc.Width == dst.Desc.Width &&
                src.Desc.Height == dst.Desc.Height)
            {
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
                };

                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
                _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
                _dev.CmdResolveImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                src.LastUsedInBatchSeq = _batchSeq;
                dst.LastUsedInBatchSeq = _batchSeq;
                return;
            }

            // Format/size mismatch during MSAA resolve: resolve to temp 1x image of src format, then blit to dst.
            var tempDesc = new PreviewTextureDesc(src.Desc.Width, src.Desc.Height, src.Desc.Format, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination);
            var temp = CreateTextureResourceInternal(tempDesc, default, default);
            var resolve2 = new VkImageResolve
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
            };
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = src.Desc.Width, Y = src.Desc.Height, Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = dst.Desc.Width, Y = dst.Desc.Height, Z = 1 }
            };

            nint cmd2 = EnsureBatchRecording();
            EndActiveRenderPass();
            _context.TransitionImageLayout(cmd2, src.Image, src.Format.AspectMask, src.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
            _context.TransitionImageLayout(cmd2, temp.Image, temp.Format.AspectMask, temp.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
            _dev.CmdResolveImage(cmd2, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                temp.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve2);
            _context.TransitionImageLayout(cmd2, temp.Image, temp.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1);
            _context.TransitionImageLayout(cmd2, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
            _dev.CmdBlitImage(cmd2, temp.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
            src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            src.LastUsedInBatchSeq = _batchSeq;
            dst.LastUsedInBatchSeq = _batchSeq;
            _deferredDestroyTextures.Add(temp);
            return;
        }

        CopyOrBlitImageRegion(src, 0, 0, dst, 0, 0, Math.Min(src.ArrayLayers, dst.ArrayLayers));
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        MaterializePendingClear(src);
        MaterializePendingClear(dst);
        CopyOrBlitImageRegion(src, (uint)sourceMip, (uint)sourceSlice, dst, (uint)destinationMip, (uint)destinationSlice, 1u);
    }

    public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount)
    {
        if (byteCount <= 0) return;
        var src = GetComputeBuffer(srcBuffer);
        var dst = GetBuffer(dstBuffer);
        if (srcByteOffset < 0 || dstByteOffset < 0 || srcByteOffset + byteCount > src.ByteSize || (ulong)(dstByteOffset + byteCount) > dst.AllocatedSize)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Buffer copy region exceeds buffer bounds.");
        }
        // Clear any transient ring redirection on destination buffer so subsequent reads see the GPU-copied base buffer.
        if (dst.RingActiveBuffer != 0)
        {
            dst.RingActiveSlot = -1;
            dst.RingActiveBuffer = 0;
            dst.RingActiveOffset = 0;
            dst.RingMappedPtr = null;
            dst.RingDataBytes = 0;
            _bindingGeneration++;
        }
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        // Prevent WAR hazards when overwriting a destination buffer that earlier draws/dispatches in this batch are still reading.
        if (dst.LastUsedInBatchSeq == _batchSeq || _context.IsBatchSeqInFlight(dst.LastUsedInBatchSeq))
        {
            var preBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = dst.Buffer,
                Offset = (ulong)dstByteOffset,
                Size = (ulong)byteCount
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &preBarrier, 0, null);
        }
        var region = new VkBufferCopy { SrcOffset = (ulong)srcByteOffset, DstOffset = (ulong)dstByteOffset, Size = (ulong)byteCount };
        _dev.CmdCopyBuffer(cmd, src.Buffer, dst.Buffer, 1, &region);
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = dst.Buffer,
            Offset = (ulong)dstByteOffset,
            Size = (ulong)byteCount
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT,
            0, 0, null, 1, &barrier, 0, null);
        src.LastUsedInBatchSeq = _batchSeq;
        dst.LastUsedInBatchSeq = _batchSeq;
    }

    private void CopyOrBlitImageRegion(
        VkTextureResource src,
        uint srcMip,
        uint srcSlice,
        VkTextureResource dst,
        uint dstMip,
        uint dstSlice,
        uint layerCount)
    {
        int srcW = Math.Max(1, src.Desc.Width >> (int)srcMip);
        int srcH = Math.Max(1, src.Desc.Height >> (int)srcMip);
        int dstW = Math.Max(1, dst.Desc.Width >> (int)dstMip);
        int dstH = Math.Max(1, dst.Desc.Height >> (int)dstMip);

        bool canCopy = src.Format.VkFormat == dst.Format.VkFormat &&
                       srcW == dstW && srcH == dstH &&
                       src.SampleCountBits == dst.SampleCountBits;

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);

        if (canCopy)
        {
            var copy = new VkImageCopy
            {
                SrcSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = src.Format.AspectMask,
                    MipLevel = srcMip,
                    BaseArrayLayer = srcSlice,
                    LayerCount = layerCount
                },
                DstSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = dst.Format.AspectMask,
                    MipLevel = dstMip,
                    BaseArrayLayer = dstSlice,
                    LayerCount = layerCount
                },
                Extent = new VkExtent3D { Width = (uint)srcW, Height = (uint)srcH, Depth = 1 }
            };
            _dev.CmdCopyImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
        }
        else
        {
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = src.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = srcMip,
                    BaseArrayLayer = srcSlice,
                    LayerCount = layerCount
                },
                SrcOffsets1 = new VkOffset3D { X = srcW, Y = srcH, Z = 1 },
                DstSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = dst.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = dstMip,
                    BaseArrayLayer = dstSlice,
                    LayerCount = layerCount
                },
                DstOffsets1 = new VkOffset3D { X = dstW, Y = dstH, Z = 1 }
            };
            _dev.CmdBlitImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
        }

        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        src.LastUsedInBatchSeq = _batchSeq;
        dst.LastUsedInBatchSeq = _batchSeq;
    }

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
        if (sampleCount <= 1)
        {
            return;
        }
        if (sampleCount > _caps.MaxMsaaSamples)
        {
            throw new NotSupportedException(
                $"Vulkan device supports at most {_caps.MaxMsaaSamples} MSAA samples (requested {sampleCount} for {format}).");
        }
    }

    public void RequireVertexRenderTargetArrayIndex()
    {
        if (!_caps.SupportsShaderOutputLayer)
        {
            throw new NotSupportedException(
                "Vulkan device does not support vertex/domain shader SV_RenderTargetArrayIndex (shaderOutputLayer / VK_EXT_shader_viewport_index_layer).");
        }
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        int outputBytes = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        var result = new byte[outputBytes];
        ReadPixelsInto(source, width, height, format, result);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var tex = GetTexture(source);
        MaterializePendingClear(tex);
        int outputBytes = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        if (width <= 0 || height <= 0 || width > tex.Desc.Width || height > tex.Desc.Height)
            throw new ArgumentOutOfRangeException(nameof(width), "Readback exceeds the source image.");
        if (destination.Length < outputBytes)
            throw new ArgumentException($"Destination span ({destination.Length} bytes) is smaller than required ({outputBytes} bytes).", nameof(destination));

        VkTextureResource readSource = tex;
        VkTextureResource? tempResolved = null;
        VkTextureResource? tempBlit = null;

        try
        {
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                tempResolved = CreateTextureResourceInternal(
                    new PreviewTextureDesc(tex.Desc.Width, tex.Desc.Height, tex.Desc.Format, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination),
                    default,
                    default);
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height, Depth = 1 }
                };
                nint cmdResolve = EnsureBatchRecording();
                EndActiveRenderPass();
                _context.TransitionImageLayout(cmdResolve, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
                _context.TransitionImageLayout(cmdResolve, tempResolved.Image, tempResolved.Format.AspectMask, tempResolved.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
                _dev.CmdResolveImage(cmdResolve, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    tempResolved.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                tempResolved.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                readSource = tempResolved;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm && readSource.Desc.Format == PreviewTextureFormat.A8Unorm)
            {
                // Preserve A8Unorm swizzle semantics (0, 0, 0, R) on direct CPU readback.
                CopyImageToStagingBuffer(readSource, width, height, 1, VK_IMAGE_ASPECT_COLOR_BIT, out int r8Bytes);
                var r8 = new ReadOnlySpan<byte>(_readbackMappedPtr, r8Bytes);
                destination[..outputBytes].Clear();
                for (int i = 0; i < r8.Length; i++)
                {
                    destination[i * 4 + 3] = r8[i];
                }
                return;
            }

            if (format == PreviewTextureFormat.Depth32Float || readSource.Format.IsDepth)
            {
                if (readSource.Format.VkFormat == VK_FORMAT_D24_UNORM_S8_UINT)
                {
                    CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT, out int rawBytes);
                    var srcU32 = MemoryMarshal.Cast<byte, uint>(new ReadOnlySpan<byte>(_readbackMappedPtr, rawBytes));
                    var dstF32 = MemoryMarshal.Cast<byte, float>(destination[..outputBytes]);
                    for (int i = 0; i < dstF32.Length; i++)
                    {
                        dstF32[i] = (srcU32[i] & 0x00FFFFFFu) / 16777215.0f;
                    }
                    return;
                }

                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT, out int depthBytes);
                new ReadOnlySpan<byte>(_readbackMappedPtr, depthBytes).CopyTo(destination);
                return;
            }

            if (format == PreviewTextureFormat.R32Float && readSource.Format.VkFormat == VK_FORMAT_R32_SFLOAT)
            {
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int r32Bytes);
                new ReadOnlySpan<byte>(_readbackMappedPtr, r32Bytes).CopyTo(destination);
                return;
            }

            if (format is PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float
                && readSource.Desc.Format == format)
            {
                int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
                CopyImageToStagingBuffer(readSource, width, height, bytesPerPixel, VK_IMAGE_ASPECT_COLOR_BIT, out int floatBytes);
                new ReadOnlySpan<byte>(_readbackMappedPtr, floatBytes).CopyTo(destination);
                return;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm && readSource.Format.VkFormat == VK_FORMAT_R8G8B8A8_UNORM)
            {
                var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int rgbaBytes);
                long start = profiler != null ? Stopwatch.GetTimestamp() : 0;
                new ReadOnlySpan<byte>(_readbackMappedPtr, rgbaBytes).CopyTo(destination);
                if (profiler != null)
                {
                    profiler.CpuCopyMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                return;
            }

            if (format is PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float)
            {
                throw new NotSupportedException($"Vulkan cannot read {readSource.Desc.Format} as {format} without an explicit conversion path.");
            }

            // General color conversion via vkCmdBlitImage to temporary VK_FORMAT_R8G8B8A8_UNORM image
            tempBlit = CreateTextureResourceInternal(
                new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination),
                default,
                default);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = Math.Min(width, readSource.Desc.Width), Y = Math.Min(height, readSource.Desc.Height), Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = width, Y = height, Z = 1 }
            };
            nint cmdBlit = EnsureBatchRecording();
            EndActiveRenderPass();
            _context.TransitionImageLayout(cmdBlit, readSource.Image, readSource.Format.AspectMask, readSource.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)readSource.Desc.MipLevels, readSource.ArrayLayers);
            _context.TransitionImageLayout(cmdBlit, tempBlit.Image, VK_IMAGE_ASPECT_COLOR_BIT, tempBlit.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
            _dev.CmdBlitImage(cmdBlit, readSource.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                tempBlit.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
            readSource.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            tempBlit.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;

            CopyImageToStagingBuffer(tempBlit, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int blitBytes);
            new ReadOnlySpan<byte>(_readbackMappedPtr, blitBytes).CopyTo(destination);
        }
        finally
        {
            if (tempBlit != null) DestroyTextureResource(tempBlit);
            if (tempResolved != null) DestroyTextureResource(tempResolved);
        }
    }

    private void CopyImageToStagingBuffer(VkTextureResource src, int width, int height, int bytesPerPixel, uint aspectMask, out int byteCount)
    {
        byteCount = checked(width * height * bytesPerPixel);
        if (_readbackCapacity < byteCount)
        {
            FlushPendingCommands();
            _context.CreateBuffer((ulong)byteCount, VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                out ulong buffer, out ulong memory, preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
            void* mapped = MapMemoryPersistent(memory, (ulong)byteCount, "vkMapMemory(Readback)");
            ReleaseReadback();
            _readbackBuffer = buffer;
            _readbackMemory = memory;
            _readbackMappedPtr = mapped;
            _readbackCapacity = byteCount;
        }

        var region = new VkBufferImageCopy
        {
            BufferOffset = 0,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = aspectMask,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1
            },
            ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
        profiler?.BeginTransfer(byteCount);
        _dev.CmdCopyImageToBuffer(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, _readbackBuffer, 1, &region);
        profiler?.EndTransfer();
        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        FlushPendingCommands();
    }

    internal void ReleaseReadback()
    {
        UnmapMemoryPersistent(_readbackMemory, _readbackMappedPtr);
        _readbackMappedPtr = null;
        if (_readbackBuffer != 0) _dev.DestroyBuffer(_context.Device, _readbackBuffer, null);
        if (_readbackMemory != 0) _dev.FreeMemory(_context.Device, _readbackMemory, null);
        _readbackBuffer = _readbackMemory = 0;
        _readbackCapacity = 0;
    }

    // -------------------------------------------------------------------------
    // RenderPass, Graphics Pipeline & Descriptor Set Construction
    // -------------------------------------------------------------------------

    private ulong GetOrCreateRenderPass(RenderPassKey key)
    {
        if (_renderPasses.TryGetValue(key, out ulong existing))
        {
            return existing;
        }

        int colorCount = key.ColorCount;
        bool hasDepth = key.DepthFormat != VK_FORMAT_UNDEFINED;
        int totalAttachments = colorCount + (hasDepth ? 1 : 0);

        VkAttachmentDescription* attachments = stackalloc VkAttachmentDescription[Math.Max(1, totalAttachments)];
        VkAttachmentReference* colorRefs = stackalloc VkAttachmentReference[Math.Max(1, colorCount)];

        for (int i = 0; i < colorCount; i++)
        {
            attachments[i] = new VkAttachmentDescription
            {
                Format = key.GetColorFormat(i),
                Samples = key.SampleBits,
                LoadOp = key.ClearColorOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                InitialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
            colorRefs[i] = new VkAttachmentReference
            {
                Attachment = (uint)i,
                Layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
        }

        VkAttachmentReference depthRef = default;
        if (hasDepth)
        {
            attachments[colorCount] = new VkAttachmentDescription
            {
                Format = key.DepthFormat,
                Samples = key.SampleBits,
                LoadOp = key.ClearDepthOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = key.ClearDepthOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                InitialLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
            depthRef = new VkAttachmentReference
            {
                Attachment = (uint)colorCount,
                Layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
        }

        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
            ColorAttachmentCount = (uint)colorCount,
            PColorAttachments = colorCount > 0 ? colorRefs : null,
            PDepthStencilAttachment = hasDepth ? &depthRef : null
        };

        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK_SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            DstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            SrcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            DstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT |
                            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT
        };

        var rpInfo = new VkRenderPassCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
            AttachmentCount = (uint)totalAttachments,
            PAttachments = totalAttachments > 0 ? attachments : null,
            SubpassCount = 1,
            PSubpasses = &subpass,
            DependencyCount = 1,
            PDependencies = &dependency
        };

        ulong rp = 0;
        CheckResult(_dev.CreateRenderPass(_context.Device, &rpInfo, null, &rp), "vkCreateRenderPass");
        _renderPasses[key] = rp;
        return rp;
    }

    private ulong GetOrCreateFramebuffer(ulong renderPass, ReadOnlySpan<ulong> attachments, uint width, uint height, uint layers)
    {
        var key = FramebufferKey.Create(renderPass, attachments, width, height, Math.Max(1u, layers));
        if (_framebufferCache.TryGetValue(key, out ulong existing))
        {
            return existing;
        }

        fixed (ulong* pAtt = attachments)
        {
            var fbInfo = new VkFramebufferCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                RenderPass = renderPass,
                AttachmentCount = (uint)attachments.Length,
                PAttachments = attachments.Length > 0 ? pAtt : null,
                Width = width,
                Height = height,
                Layers = Math.Max(1u, layers)
            };
            ulong fb = 0;
            CheckResult(_dev.CreateFramebuffer(_context.Device, &fbInfo, null, &fb), "vkCreateFramebuffer");
            _framebufferCache[key] = fb;
            _framebuffersCreated++;
            return fb;
        }
    }

    private void InvalidateCachedFramebuffersForView(ulong imageView, ulong lastUsedBatchSeq)
    {
        if (imageView == 0 || _framebufferCache.Count == 0)
        {
            return;
        }
        List<FramebufferKey>? toRemove = null;
        foreach (var (k, fb) in _framebufferCache)
        {
            if (k.ReferencesView(imageView))
            {
                toRemove ??= new List<FramebufferKey>();
                toRemove.Add(k);
                if (fb != 0)
                {
                    EnqueueDeferredDestroy(new DeferredDestroyEntry
                    {
                        Kind = DeferredDestroyKind.Framebuffer,
                        LastUsedBatchSeq = lastUsedBatchSeq,
                        Handle = fb
                    });
                }
            }
        }
        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++) _framebufferCache.Remove(toRemove[i]);
        }
    }

    private ulong GetOrCreateCompiledGraphicsPipeline(
        VkGraphicsPipelineResource pipeline,
        RenderPassKey rpKey,
        ulong renderPass,
        PreviewPrimitiveTopology topology,
        bool hasDepth,
        bool hasStencil,
        bool countAsDrawTimeCompile)
    {
        string specKey = BuildCanonicalPipelineSpecializationKey(pipeline.Stages, out ulong specHash);
        var variantKey = new GraphicsPipelineVariantKey(rpKey, topology, specHash, specKey);
        if (pipeline.CompiledVariants.TryGetValue(variantKey, out ulong existing))
        {
            return existing;
        }
        if (countAsDrawTimeCompile)
        {
            _pipelinesCreatedDuringDraw++;
        }

        var stringAllocs = new List<nint>(pipeline.Stages.Count * 4);
        try
        {
            var stageInfos = new VkPipelineShaderStageCreateInfo[pipeline.Stages.Count];
            for (int i = 0; i < pipeline.Stages.Count; i++)
            {
                var st = pipeline.Stages[i];
                stageInfos[i] = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = st.VkStageBit,
                    Module = st.Module,
                    PName = AllocAsciiString(st.EntryPoint, stringAllocs),
                    PSpecializationInfo = AllocNativeSpecializationInfo(st.Specialization, stringAllocs)
                };
            }

            bool hasVertexInputs = pipeline.VertexAttributes.Length > 0 && pipeline.VertexBindings.Length > 0;

            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                Topology = MapTopology(topology),
                PrimitiveRestartEnable = VK_FALSE
            };

            bool hasTess = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain);
            var tessState = new VkPipelineTessellationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_TESSELLATION_STATE_CREATE_INFO,
                PatchControlPoints = (uint)pipeline.PatchControlPoints
            };

            var viewportState = new VkPipelineViewportStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                ViewportCount = 1,
                ScissorCount = 1
            };

            var state = pipeline.Desc.State;
            var rasterState = new VkPipelineRasterizationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                DepthClampEnable = (!state.ZClip && _caps.SupportsDepthClamp) ? VK_TRUE : VK_FALSE,
                RasterizerDiscardEnable = VK_FALSE,
                PolygonMode = VK_POLYGON_MODE_FILL,
                CullMode = state.Cull switch
                {
                    ShaderPreviewCull.Off => VK_CULL_MODE_NONE,
                    ShaderPreviewCull.Front => VK_CULL_MODE_FRONT_BIT,
                    _ => VK_CULL_MODE_BACK_BIT
                },
                FrontFace = pipeline.Desc.FrontCounterClockwise
                    ? VK_FRONT_FACE_COUNTER_CLOCKWISE
                    : VK_FRONT_FACE_CLOCKWISE,
                DepthBiasEnable = (state.OffsetFactor != 0f || state.OffsetUnits != 0) ? VK_TRUE : VK_FALSE,
                DepthBiasConstantFactor = state.OffsetUnits,
                DepthBiasSlopeFactor = state.OffsetFactor,
                LineWidth = 1f
            };

            var multisampleState = new VkPipelineMultisampleStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                RasterizationSamples = rpKey.SampleBits,
                AlphaToCoverageEnable = state.AlphaToMask ? VK_TRUE : VK_FALSE
            };

            bool depthEnabled = hasDepth && (state.ZWrite || state.ZTest != ShaderPreviewDepth.Off);
            bool stencilEnabled = hasDepth && hasStencil && state.Stencil != null;
            var depthStencil = new VkPipelineDepthStencilStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                DepthTestEnable = depthEnabled ? VK_TRUE : VK_FALSE,
                DepthWriteEnable = (hasDepth && state.ZWrite) ? VK_TRUE : VK_FALSE,
                DepthCompareOp = MapCompareOp(state.ZTest),
                StencilTestEnable = stencilEnabled ? VK_TRUE : VK_FALSE,
                Front = stencilEnabled ? MapStencilFace(state.Stencil!.Front, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                Back = stencilEnabled ? MapStencilFace(state.Stencil!.Back, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                MinDepthBounds = 0f,
                MaxDepthBounds = 1f
            };

            int colorCount = rpKey.ColorCount;
            VkPipelineColorBlendAttachmentState* blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(1, colorCount)];
            var perRtBlends = pipeline.Desc.ColorTargetBlends;
            for (int i = 0; i < colorCount; i++)
            {
                if (!_caps.SupportsIndependentBlend && i > 0)
                {
                    blendAttachments[i] = blendAttachments[0];
                }
                else if (perRtBlends != null && i < perRtBlends.Count)
                {
                    var rt = perRtBlends[i];
                    blendAttachments[i] = BuildBlendAttachment(rt.Blend, rt.Source, rt.Destination, rt.SourceAlpha, rt.DestinationAlpha,
                        rt.Operation, rt.AlphaOperation, rt.ColorMask);
                }
                else
                {
                    blendAttachments[i] = BuildBlendAttachment(state.Blend, state.Source, state.Destination, state.SourceAlpha,
                        state.DestinationAlpha, state.Operation, state.AlphaOperation, state.ColorMask);
                }
            }

            var blendState = new VkPipelineColorBlendStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
                LogicOpEnable = VK_FALSE,
                AttachmentCount = (uint)colorCount,
                PAttachments = colorCount > 0 ? blendAttachments : null
            };

            uint* dynamicStates = stackalloc uint[]
            {
                VK_DYNAMIC_STATE_VIEWPORT,
                VK_DYNAMIC_STATE_SCISSOR,
                VK_DYNAMIC_STATE_DEPTH_BIAS,
                VK_DYNAMIC_STATE_STENCIL_REFERENCE
            };
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                DynamicStateCount = 4,
                PDynamicStates = dynamicStates
            };

            fixed (VkPipelineShaderStageCreateInfo* pStages = stageInfos)
            fixed (VkVertexInputBindingDescription* pBindings = pipeline.VertexBindings)
            fixed (VkVertexInputAttributeDescription* pAttrs = pipeline.VertexAttributes)
            {
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
                    VertexBindingDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexBindings.Length : 0u,
                    PVertexBindingDescriptions = hasVertexInputs ? pBindings : null,
                    VertexAttributeDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexAttributes.Length : 0u,
                    PVertexAttributeDescriptions = hasVertexInputs ? pAttrs : null
                };

                var gpInfo = new VkGraphicsPipelineCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                    StageCount = (uint)stageInfos.Length,
                    PStages = pStages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PTessellationState = hasTess ? &tessState : null,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterState,
                    PMultisampleState = &multisampleState,
                    PDepthStencilState = &depthStencil,
                    PColorBlendState = &blendState,
                    PDynamicState = &dynamicState,
                    Layout = pipeline.PipelineLayout,
                    RenderPass = renderPass,
                    Subpass = 0,
                    BasePipelineIndex = -1
                };

                ulong vkPipe = 0;
                CheckResult(_dev.CreateGraphicsPipelines(_context.Device, _context.PipelineCache, 1, &gpInfo, null, &vkPipe),
                    "vkCreateGraphicsPipelines");
                _context.MarkPipelineCacheDirty();
                pipeline.CompiledVariants[variantKey] = vkPipe;
                return vkPipe;
            }
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }

    private readonly record struct PipelineLayoutBuildResult(
        ulong[] SetLayouts,
        ulong PipelineLayout,
        MergedDescriptorSet?[] SetsByIndex,
        int[] EntriesPerSet,
        VulkanDescriptorCounts[] RequiredCountsPerSet,
        bool[] SetUsesUpdateAfterBind,
        bool[] SetHasRuntimeArray);

    private PipelineLayoutBuildResult CreateDescriptorAndPipelineLayouts(
        IReadOnlyList<MergedDescriptorSet> sets)
    {
        if (sets.Count == 0)
        {
            var emptyLayoutInfo = new VkPipelineLayoutCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO
            };
            ulong emptyPipelineLayout = 0;
            CheckResult(_dev.CreatePipelineLayout(_context.Device, &emptyLayoutInfo, null, &emptyPipelineLayout), "vkCreatePipelineLayout(Empty)");
            return new PipelineLayoutBuildResult([], emptyPipelineLayout, [], [], [], [], []);
        }

        int maxSet = sets.Max(s => s.SetIndex);
        if (maxSet < 0 || maxSet >= _limits.MaxBoundDescriptorSets)
        {
            throw new InvalidDataException($"SPIR-V descriptor set {maxSet} exceeds maxBoundDescriptorSets ({_limits.MaxBoundDescriptorSets}).");
        }

        long images = 0, samplers = 0;
        bool anyUpdateAfterBind = false;
        foreach (var set in sets)
        {
            foreach (var binding in set.Bindings)
            {
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    images += binding.DescriptorCount;
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    samplers += binding.DescriptorCount;
                if (!binding.IsRuntimeArray) continue;
                if (_caps.SupportsUpdateAfterBindSampledImages) anyUpdateAfterBind = true;
                foreach (var other in set.Bindings)
                {
                    if (other == binding || other.Binding >= binding.Binding + binding.DescriptorCount ||
                        binding.Binding >= other.Binding + other.DescriptorCount) continue;
                    if (other.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER ||
                        binding.DescriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER && other.DescriptorType == VK_DESCRIPTOR_TYPE_SAMPLER)
                        throw new InvalidDataException($"Runtime descriptor slots overlap at set {set.SetIndex}, binding {binding.Binding}.");
                }
            }
        }

        long maxSampledImagesLimit = anyUpdateAfterBind && _caps.MaxBindlessTextures > 0
            ? Math.Max((long)_limits.MaxDescriptorSetSampledImages, _caps.MaxBindlessTextures)
            : _limits.MaxDescriptorSetSampledImages;
        long maxSamplersLimit = anyUpdateAfterBind && _caps.MaxBindlessTextures > 0
            ? Math.Max((long)_limits.MaxDescriptorSetSamplers, _caps.MaxBindlessTextures)
            : _limits.MaxDescriptorSetSamplers;
        if (images > maxSampledImagesLimit || samplers > maxSamplersLimit)
            throw new NotSupportedException("Pipeline exceeds Vulkan sampled image or sampler limits.");

        int setCount = maxSet + 1;
        var setLayouts = new ulong[setCount];
        var setsByIndex = new MergedDescriptorSet?[setCount];
        var entriesPerSet = new int[setCount];
        var requiredCountsPerSet = new VulkanDescriptorCounts[setCount];
        var setUsesUpdateAfterBind = new bool[setCount];
        var setHasRuntimeArray = new bool[setCount];
        foreach (var s in sets)
        {
            setsByIndex[s.SetIndex] = s;
        }

        try
        {
            for (int setIdx = 0; setIdx < setCount; setIdx++)
            {
                var mergedSet = setsByIndex[setIdx];
                if (mergedSet != null && mergedSet.Bindings.Length > 0)
                {
                    var vkBindings = new VkDescriptorSetLayoutBinding[mergedSet.Bindings.Length];
                    uint[]? bindingFlags = null;
                    bool hasRuntime = false;
                    bool useUpdateAfterBind = false;
                    int totalEntries = 0;
                    uint uboCount = 0, dynUboCount = 0, sampledCount = 0, samplerCount = 0, combinedCount = 0, ssboCount = 0, storageImgCount = 0;

                    for (int i = 0; i < mergedSet.Bindings.Length; i++)
                    {
                        if (mergedSet.Bindings[i].IsRuntimeArray)
                        {
                            hasRuntime = true;
                            break;
                        }
                    }

                    // Promote Set 0 uniform buffer bindings to VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC when
                    // within the real physical device maxDescriptorSetUniformBuffersDynamic limit (fallback cleanly to static UBO if exceeded).
                    bool promoteDynamicUbos = setIdx == 0 && !hasRuntime && _limits.MaxDescriptorSetUniformBuffersDynamic > 0;
                    if (promoteDynamicUbos)
                    {
                        uint candidateDynamicUbos = 0u;
                        for (int i = 0; i < mergedSet.Bindings.Length; i++)
                        {
                            var b = mergedSet.Bindings[i];
                            if (b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                            {
                                candidateDynamicUbos += (uint)Math.Max(1, b.DescriptorCount);
                            }
                        }
                        if (candidateDynamicUbos == 0u || candidateDynamicUbos > _limits.MaxDescriptorSetUniformBuffersDynamic)
                        {
                            promoteDynamicUbos = false;
                        }
                    }

                    MergedDescriptorBinding[]? promotedBindings = promoteDynamicUbos
                        ? new MergedDescriptorBinding[mergedSet.Bindings.Length]
                        : null;

                    for (int i = 0; i < mergedSet.Bindings.Length; i++)
                    {
                        var b = mergedSet.Bindings[i];
                        uint effectiveType = (promoteDynamicUbos && b.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER)
                            ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                            : b.DescriptorType;
                        if (promotedBindings != null)
                        {
                            promotedBindings[i] = effectiveType != b.DescriptorType
                                ? b with { DescriptorType = effectiveType }
                                : b;
                        }

                        int descCount = Math.Max(1, b.DescriptorCount);
                        totalEntries += descCount;
                        switch (effectiveType)
                        {
                            case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER: uboCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC: dynUboCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE: sampledCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_SAMPLER: samplerCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER: combinedCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER: ssboCount += (uint)descCount; break;
                            case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE: storageImgCount += (uint)descCount; break;
                        }
                        vkBindings[i] = new VkDescriptorSetLayoutBinding
                        {
                            Binding = (uint)b.Binding,
                            DescriptorType = effectiveType,
                            DescriptorCount = (uint)descCount,
                            StageFlags = b.StageFlags
                        };
                        if (b.IsRuntimeArray)
                        {
                            hasRuntime = true;
                            uint bf = 0u;
                            if (_caps.SupportsPartiallyBoundDescriptors)
                            {
                                bf |= VK_DESCRIPTOR_BINDING_PARTIALLY_BOUND_BIT;
                            }
                            if (_caps.SupportsUpdateAfterBindSampledImages)
                            {
                                bf |= VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT;
                                useUpdateAfterBind = true;
                            }
                            if (bf != 0u)
                            {
                                bindingFlags ??= new uint[mergedSet.Bindings.Length];
                                bindingFlags[i] = bf;
                            }
                        }
                    }

                    if (promotedBindings != null)
                    {
                        setsByIndex[setIdx] = new MergedDescriptorSet(mergedSet.SetIndex, promotedBindings);
                    }

                    entriesPerSet[setIdx] = totalEntries;
                    requiredCountsPerSet[setIdx] = new VulkanDescriptorCounts(uboCount, sampledCount, samplerCount, combinedCount, ssboCount, storageImgCount, dynUboCount);
                    setHasRuntimeArray[setIdx] = hasRuntime;
                    setUsesUpdateAfterBind[setIdx] = useUpdateAfterBind;

                    fixed (VkDescriptorSetLayoutBinding* pB = vkBindings)
                    fixed (uint* pFlags = bindingFlags)
                    {
                        var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_BINDING_FLAGS_CREATE_INFO,
                            BindingCount = bindingFlags != null ? (uint)bindingFlags.Length : 0u,
                            PBindingFlags = pFlags
                        };
                        var dslInfo = new VkDescriptorSetLayoutCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                            PNext = bindingFlags != null ? &flagsInfo : null,
                            Flags = useUpdateAfterBind ? VK_DESCRIPTOR_SET_LAYOUT_CREATE_UPDATE_AFTER_BIND_POOL_BIT : 0u,
                            BindingCount = (uint)vkBindings.Length,
                            PBindings = pB
                        };
                        ulong dsl = 0;
                        CheckResult(_dev.CreateDescriptorSetLayout(_context.Device, &dslInfo, null, &dsl), "vkCreateDescriptorSetLayout");
                        setLayouts[setIdx] = dsl;
                    }
                }
                else
                {
                    var emptyDsl = new VkDescriptorSetLayoutCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO
                    };
                    ulong dsl = 0;
                    CheckResult(_dev.CreateDescriptorSetLayout(_context.Device, &emptyDsl, null, &dsl), "vkCreateDescriptorSetLayout(Empty)");
                    setLayouts[setIdx] = dsl;
                }
            }

            fixed (ulong* pSetLayouts = setLayouts)
            {
                var plInfo = new VkPipelineLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                    SetLayoutCount = (uint)setLayouts.Length,
                    PSetLayouts = pSetLayouts
                };
                ulong pl = 0;
                CheckResult(_dev.CreatePipelineLayout(_context.Device, &plInfo, null, &pl), "vkCreatePipelineLayout");
                return new PipelineLayoutBuildResult(
                    setLayouts, pl, setsByIndex, entriesPerSet, requiredCountsPerSet, setUsesUpdateAfterBind, setHasRuntimeArray);
            }
        }
        catch
        {
            foreach (ulong dsl in setLayouts)
            {
                if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
            }
            throw;
        }
    }

    private void EnsureDescriptorScratchCapacity(int entries, int writeCount)
    {
        if (_scratchBufInfos.Length < entries) _scratchBufInfos = new VkDescriptorBufferInfo[Math.Max(entries, _scratchBufInfos.Length * 2)];
        if (_scratchImgInfos.Length < entries) _scratchImgInfos = new VkDescriptorImageInfo[Math.Max(entries, _scratchImgInfos.Length * 2)];
        if (_scratchWrites.Length < writeCount) _scratchWrites = new VkWriteDescriptorSet[Math.Max(writeCount, _scratchWrites.Length * 2)];
    }

    private int ResolveAndWriteDescriptorSets(
        ulong[] setLayouts,
        MergedDescriptorSet?[] setsByIndex,
        int[] entriesPerSet,
        VulkanDescriptorCounts[] requiredCountsPerSet,
        bool[] setUsesUpdateAfterBind,
        bool[] setHasRuntimeArray,
        PersistentBindlessSet?[] persistentBindlessSets,
        bool isCompute,
        List<(ulong Pool, ulong Set)>? asyncComputeSets,
        ulong[] outSets,
        ref uint[] outDynamicOffsets,
        out int dynamicOffsetCount,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures)
    {
        dynamicOffsetCount = 0;
        int setCount = setLayouts.Length;
        if (setCount == 0)
        {
            return 0;
        }

        // Pass 1: Resolve all persistent bindless sets BEFORE allocating any transient descriptor sets,
        // so any FlushPendingCommands() triggered by a bindless overwrite cannot invalidate transient sets
        // allocated for other descriptor set indices in this same draw/dispatch.
        if (asyncComputeSets == null)
        {
            int setOffset = _context.PrepareCommandSlot() * setCount;
            ulong seqBeforeBindless = _batchSeq;
            for (int setIdx = 0; setIdx < setCount; setIdx++)
            {
                var mergedSet = setsByIndex[setIdx];
                if (mergedSet == null || mergedSet.Bindings.Length == 0 || !setHasRuntimeArray[setIdx])
                {
                    continue;
                }
                outSets[setIdx] = ResolvePersistentBindlessSet(
                    setLayouts[setIdx],
                    mergedSet,
                    entriesPerSet[setIdx],
                    requiredCountsPerSet[setIdx],
                    setUsesUpdateAfterBind[setIdx],
                    ref persistentBindlessSets[setOffset + setIdx],
                    isCompute,
                    sampledTextures,
                    storageTextures);
            }

            if (_batchSeq != seqBeforeBindless)
            {
                // A later persistent bindless set flushed the batch; ensure earlier bindless sets & their buffers carry the new _batchSeq.
                for (int setIdx = 0; setIdx < setCount; setIdx++)
                {
                    var mergedSet = setsByIndex[setIdx];
                    if (mergedSet == null || mergedSet.Bindings.Length == 0 || !setHasRuntimeArray[setIdx])
                    {
                        continue;
                    }
                    var pbs = persistentBindlessSets[setOffset + setIdx];
                    if (pbs != null && pbs.LastUsedInBatchSeq != _batchSeq)
                    {
                        if (pbs.HasBuffers)
                        {
                            outSets[setIdx] = ResolvePersistentBindlessSet(
                                setLayouts[setIdx],
                                mergedSet,
                                entriesPerSet[setIdx],
                                requiredCountsPerSet[setIdx],
                                setUsesUpdateAfterBind[setIdx],
                                ref persistentBindlessSets[setOffset + setIdx],
                                isCompute,
                                sampledTextures,
                                storageTextures);
                        }
                        else
                        {
                            pbs.LastUsedInBatchSeq = _batchSeq;
                        }
                    }
                }
            }
        }

        // Pass 2: Resolve all non-bindless (or async compute) descriptor sets using the final post-flush _batchSeq.
        for (int setIdx = 0; setIdx < setCount; setIdx++)
        {
            var mergedSet = setsByIndex[setIdx];
            if (mergedSet == null || mergedSet.Bindings.Length == 0)
            {
                ulong emptySet;
                if (asyncComputeSets != null)
                {
                    var alloc = _context.AllocateDescriptorSet(setLayouts[setIdx]);
                    asyncComputeSets.Add(alloc);
                    emptySet = alloc.Set;
                }
                else
                {
                    emptySet = _context.AllocateTransientDescriptorSet(setLayouts[setIdx]);
                }
                _descriptorSetsAllocated++;
                outSets[setIdx] = emptySet;
                continue;
            }

            if (setHasRuntimeArray[setIdx] && asyncComputeSets == null)
            {
                continue;
            }

            int totalEntries = entriesPerSet[setIdx];
            EnsureDescriptorScratchCapacity(totalEntries, mergedSet.Bindings.Length);

            int bufCursor = 0;
            int imgCursor = 0;
            int writeCount = 0;
            _batchDescriptorKeyScratch.Clear();

            fixed (VkDescriptorBufferInfo* pBufInfos = _scratchBufInfos)
            fixed (VkDescriptorImageInfo* pImgInfos = _scratchImgInfos)
            {
                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var binding = mergedSet.Bindings[i];
                    int count = Math.Max(1, binding.DescriptorCount);
                    var write = new VkWriteDescriptorSet
                    {
                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                        DstSet = 0,
                        DstBinding = (uint)binding.Binding,
                        DstArrayElement = 0,
                        DescriptorCount = (uint)count,
                        DescriptorType = binding.DescriptorType
                    };

                    switch (binding.DescriptorType)
                    {
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range);
                                _scratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _batchDescriptorKeyScratch.Add(buf); _batchDescriptorKeyScratch.Add(offset); _batchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range);
                                if (dynamicOffsetCount >= outDynamicOffsets.Length)
                                {
                                    Array.Resize(ref outDynamicOffsets, outDynamicOffsets.Length * 2);
                                }
                                ulong descriptorOffset = 0UL;
                                uint dynOffset = 0u;
                                if (offset <= uint.MaxValue && (offset % _uboOffsetAlignment) == 0UL)
                                {
                                    dynOffset = (uint)offset;
                                }
                                else
                                {
                                    // Unaligned or >4GB offset fallback: bake into static descriptor offset.
                                    descriptorOffset = offset;
                                }
                                outDynamicOffsets[dynamicOffsetCount++] = dynOffset;
                                _scratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = descriptorOffset, Range = range };
                                // Key cache on (buffer, descriptorOffset, range) WITHOUT dynamic offset so every CB ring slice reuses ONE descriptor set!
                                _batchDescriptorKeyScratch.Add(buf); _batchDescriptorKeyScratch.Add(descriptorOffset); _batchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range);
                                _scratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _batchDescriptorKeyScratch.Add(buf); _batchDescriptorKeyScratch.Add(offset); _batchDescriptorKeyScratch.Add(range);
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ulong sampler = ResolveSampler(binding, arr);
                                _scratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler };
                                _batchDescriptorKeyScratch.Add(sampler);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTextureView(binding, arr, out ulong imgView);
                                sampledTextures.Add(tex);
                                uint layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                    ? VK_IMAGE_LAYOUT_GENERAL
                                    : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                                _scratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = layout };
                                _batchDescriptorKeyScratch.Add(imgView); _batchDescriptorKeyScratch.Add(layout);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTextureView(binding, arr, out ulong imgView);
                                ulong sampler = ResolveSamplerForCombined(binding, arr);
                                sampledTextures.Add(tex);
                                uint layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                    ? VK_IMAGE_LAYOUT_GENERAL
                                    : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                                _scratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = imgView, ImageLayout = layout };
                                _batchDescriptorKeyScratch.Add(sampler); _batchDescriptorKeyScratch.Add(imgView); _batchDescriptorKeyScratch.Add(layout);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveStorageTextureView(binding, arr, isCompute, out ulong imgView);
                                storageTextures.Add(tex);
                                _scratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                                _batchDescriptorKeyScratch.Add(imgView);
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                    }

                    _scratchWrites[writeCount++] = write;
                }

                // Check within-batch descriptor set cache to avoid redundant allocation & vkUpdateDescriptorSets
                if (asyncComputeSets == null)
                {
                    ulong sigHash = ComputeDescriptorSignatureHash(setLayouts[setIdx], CollectionsMarshal.AsSpan(_batchDescriptorKeyScratch));
                    var cacheKey = new BatchDescriptorKey(setLayouts[setIdx], sigHash, _batchDescriptorKeyScratch.Count);
                    if (_batchDescriptorCache.TryGetValue(cacheKey, out ulong cachedSet))
                    {
                        _descriptorSetsReused++;
                        outSets[setIdx] = cachedSet;
                        continue;
                    }

                    ulong set = _context.AllocateTransientDescriptorSet(setLayouts[setIdx], requiredCountsPerSet[setIdx]);
                    _descriptorSetsAllocated++;
                    for (int w = 0; w < writeCount; w++) _scratchWrites[w].DstSet = set;
                    fixed (VkWriteDescriptorSet* pWrites = _scratchWrites)
                    {
                        _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    _batchDescriptorCache[cacheKey] = set;
                    outSets[setIdx] = set;
                }
                else
                {
                    var alloc = _context.AllocateDescriptorSet(setLayouts[setIdx], requiredCountsPerSet[setIdx], setUsesUpdateAfterBind[setIdx]);
                    asyncComputeSets.Add(alloc);
                    _descriptorSetsAllocated++;
                    for (int w = 0; w < writeCount; w++) _scratchWrites[w].DstSet = alloc.Set;
                    fixed (VkWriteDescriptorSet* pWrites = _scratchWrites)
                    {
                        _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                    }
                    outSets[setIdx] = alloc.Set;
                }
            }
        }

        return setCount;
    }

    private ulong ResolvePersistentBindlessSet(
        ulong setLayout,
        MergedDescriptorSet mergedSet,
        int totalEntries,
        VulkanDescriptorCounts requiredCounts,
        bool usesUpdateAfterBind,
        ref PersistentBindlessSet? persistent,
        bool isCompute,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures)
    {
        bool pureBindlessSet = mergedSet.SetIndex >= 1 && (persistent?.HasBuffers != true);
        ulong trackedGen = pureBindlessSet ? _bindlessBindingGeneration : _bindingGeneration;

        if (persistent == null)
        {
            var (pool, set) = _context.AllocateDescriptorSet(setLayout, requiredCounts, updateAfterBind: usesUpdateAfterBind);
            bool hasBuffers = false;
            for (int i = 0; i < mergedSet.Bindings.Length; i++)
            {
                if (mergedSet.Bindings[i].DescriptorType is VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER or VK_DESCRIPTOR_TYPE_STORAGE_BUFFER)
                {
                    hasBuffers = true;
                    break;
                }
            }
            persistent = new PersistentBindlessSet(pool, set, totalEntries, usesUpdateAfterBind, hasBuffers);
            pureBindlessSet = mergedSet.SetIndex >= 1 && !hasBuffers;
            trackedGen = pureBindlessSet ? _bindlessBindingGeneration : _bindingGeneration;
            _descriptorSetsAllocated++;
        }
        else
        {
            _descriptorSetsReused++;
            if (persistent.ValidatedGeneration == trackedGen &&
                (!persistent.HasBuffers || persistent.LastUsedInBatchSeq == _batchSeq))
            {
                var cachedSampled = persistent.CachedSampledTextures;
                for (int i = 0; i < cachedSampled.Count; i++) sampledTextures.Add(cachedSampled[i]);
                var cachedStorage = persistent.CachedStorageTextures;
                for (int i = 0; i < cachedStorage.Count; i++) storageTextures.Add(cachedStorage[i]);
                persistent.LastUsedInBatchSeq = _batchSeq;
                return persistent.Set;
            }
        }

        int sampledStart = sampledTextures.Count;
        int storageStart = storageTextures.Count;
        EnsureDescriptorScratchCapacity(totalEntries, totalEntries);
        int bufCursor = 0;
        int imgCursor = 0;
        int writeCount = 0;
        int flatSlot = 0;
        bool overwrittenPreviouslyBound = false;

        fixed (VkDescriptorBufferInfo* pBufInfos = _scratchBufInfos)
        fixed (VkDescriptorImageInfo* pImgInfos = _scratchImgInfos)
        {
            for (int i = 0; i < mergedSet.Bindings.Length; i++)
            {
                var binding = mergedSet.Bindings[i];
                int count = Math.Max(1, binding.DescriptorCount);

                if (binding.IsRuntimeArray &&
                    binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                {
                    bool allowPartial = _caps.SupportsPartiallyBoundDescriptors;
                    int boundInArray = 0;
                    for (int arr = 0; arr < count; arr++, flatSlot++)
                    {
                        int slot = binding.SourceSlot + arr;
                        if (!TryResolveStrictSampledTexture(binding, slot, out var tex))
                        {
                            if (!allowPartial)
                            {
                                throw new InvalidOperationException($"Missing GpuTextureHandle at bindless set {binding.Set}, slot {slot} (partially-bound descriptors unavailable).");
                            }
                            continue;
                        }
                        boundInArray++;
                        sampledTextures.Add(tex);
                        uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                        ulong sampler = binding.DescriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
                            ? ResolveSamplerForCombinedBindless(binding, arr, allowPartial)
                            : 0UL;

                        ref var cur = ref persistent.Slots[flatSlot];
                        if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                        {
                            if (cur.Valid) overwrittenPreviouslyBound = true;
                            cur = new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout);
                            int imgIdx = imgCursor++;
                            _scratchImgInfos[imgIdx] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = tex.SampledView, ImageLayout = layout };
                            _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                            {
                                SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                DstSet = persistent.Set,
                                DstBinding = (uint)binding.Binding,
                                DstArrayElement = (uint)arr,
                                DescriptorCount = 1u,
                                DescriptorType = binding.DescriptorType,
                                PImageInfo = pImgInfos + imgIdx
                            };
                        }
                    }

                    if (boundInArray == 0)
                    {
                        throw new InvalidOperationException($"Bindless descriptor array at set {binding.Set}, binding {binding.Binding} has zero bound textures.");
                    }
                    continue;
                }

                // Non-runtime bindings sharing the same set as a bindless array
                for (int arr = 0; arr < count; arr++, flatSlot++)
                {
                    ref var cur = ref persistent.Slots[flatSlot];
                    switch (binding.DescriptorType)
                    {
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                        {
                            ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range);
                            if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, true, buf, offset, range);
                                int bIdx = bufCursor++;
                                _scratchBufInfos[bIdx] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PBufferInfo = pBufInfos + bIdx
                                };
                            }
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                        {
                            ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range);
                            if (!cur.Valid || !cur.IsBuffer || cur.HandleA != buf || cur.HandleB != offset || cur.Extra != range)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, true, buf, offset, range);
                                int bIdx = bufCursor++;
                                _scratchBufInfos[bIdx] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PBufferInfo = pBufInfos + bIdx
                                };
                            }
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLER:
                        {
                            ulong sampler = ResolveSampler(binding, arr);
                            if (!cur.Valid || cur.IsBuffer || cur.HandleB != sampler)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, false, 0, sampler, 0);
                                int iIdx = imgCursor++;
                                _scratchImgInfos[iIdx] = new VkDescriptorImageInfo { Sampler = sampler };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PImageInfo = pImgInfos + iIdx
                                };
                            }
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                        {
                            var tex = ResolveSampledTexture(binding, arr);
                            sampledTextures.Add(tex);
                            uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                            if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.Extra != layout)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, false, tex.SampledView, 0, layout);
                                int iIdx = imgCursor++;
                                _scratchImgInfos[iIdx] = new VkDescriptorImageInfo { ImageView = tex.SampledView, ImageLayout = layout };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PImageInfo = pImgInfos + iIdx
                                };
                            }
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                        {
                            var tex = ResolveSampledTexture(binding, arr);
                            ulong sampler = ResolveSamplerForCombined(binding, arr);
                            sampledTextures.Add(tex);
                            uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                            if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.SampledView || cur.HandleB != sampler || cur.Extra != layout)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, false, tex.SampledView, sampler, layout);
                                int iIdx = imgCursor++;
                                _scratchImgInfos[iIdx] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = tex.SampledView, ImageLayout = layout };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PImageInfo = pImgInfos + iIdx
                                };
                            }
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                        {
                            var tex = ResolveStorageTexture(binding, arr, isCompute);
                            storageTextures.Add(tex);
                            if (!cur.Valid || cur.IsBuffer || cur.HandleA != tex.AttachmentView)
                            {
                                if (cur.Valid) overwrittenPreviouslyBound = true;
                                cur = new PersistentDescriptorSlot(true, false, tex.AttachmentView, 0, VK_IMAGE_LAYOUT_GENERAL);
                                int iIdx = imgCursor++;
                                _scratchImgInfos[iIdx] = new VkDescriptorImageInfo { ImageView = tex.AttachmentView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                                _scratchWrites[writeCount++] = new VkWriteDescriptorSet
                                {
                                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                    DstSet = persistent.Set,
                                    DstBinding = (uint)binding.Binding,
                                    DstArrayElement = (uint)arr,
                                    DescriptorCount = 1u,
                                    DescriptorType = binding.DescriptorType,
                                    PImageInfo = pImgInfos + iIdx
                                };
                            }
                            break;
                        }
                    }
                }
            }

            if (writeCount > 0)
            {
                if (_batchOpen && persistent.LastUsedInBatchSeq == _batchSeq && (!usesUpdateAfterBind || overwrittenPreviouslyBound))
                {
                    FlushPendingCommands();
                }
                fixed (VkWriteDescriptorSet* pWrites = _scratchWrites)
                {
                    _dev.UpdateDescriptorSets(_context.Device, (uint)writeCount, pWrites, 0, null);
                }
                _bindlessDescriptorUpdates += writeCount;
            }
        }

        persistent.CachedSampledTextures.Clear();
        for (int i = sampledStart; i < sampledTextures.Count; i++) persistent.CachedSampledTextures.Add(sampledTextures[i]);
        persistent.CachedStorageTextures.Clear();
        for (int i = storageStart; i < storageTextures.Count; i++) persistent.CachedStorageTextures.Add(storageTextures[i]);
        persistent.ValidatedGeneration = trackedGen;
        persistent.LastUsedInBatchSeq = _batchSeq;
        return persistent.Set;
    }

    private bool TryResolveStrictSampledTexture(MergedDescriptorBinding binding, int slot, out VkTextureResource texture)
    {
        int packed = PackDescriptorSlot(binding.Set, slot);
        GpuTextureHandle? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!_boundTextures.TryGetValue((stage, packed), out var value) || !value.IsValid) continue;
            if (result.HasValue && result.Value != value)
                throw new InvalidOperationException($"Conflicting GpuTextureHandle resources at set {binding.Set}, slot {slot}.");
            result = value;
        }
        if (result.HasValue)
        {
            texture = GetTexture(result.Value);
            return true;
        }
        texture = null!;
        return false;
    }

    private ulong ResolveSamplerForCombinedBindless(MergedDescriptorBinding binding, int arrayIndex, bool allowDefaultFallback)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int explicitSamplerSlot = binding.AssociatedSamplerSlot >= 0 ? binding.AssociatedSamplerSlot + arrayIndex : slot;
        int packed = PackDescriptorSlot(binding.Set, explicitSamplerSlot);
        GpuSamplerHandle? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!_boundSamplers.TryGetValue((stage, packed), out var value) || !value.IsValid) continue;
            if (result.HasValue && result.Value != value)
                throw new InvalidOperationException($"Conflicting GpuSamplerHandle resources at set {binding.Set}, slot {explicitSamplerSlot}.");
            result = value;
        }
        if (result.HasValue) return GetSampler(result.Value).Sampler;
        if (allowDefaultFallback && TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, binding.SourceSlot, static h => h.IsValid, out var sharedSampler, allowCrossStageFallback: false))
        {
            return GetSampler(sharedSampler).Sampler;
        }
        if (allowDefaultFallback) return _defaultSampler;
        throw new InvalidOperationException($"Missing GpuSamplerHandle at bindless set {binding.Set}, slot {explicitSamplerSlot}.");
    }

    private static ulong ComputeDescriptorSignatureHash(ulong setLayout, ReadOnlySpan<ulong> values)
    {
        // FNV-1a 64-bit mixing with SplitMix64 finalizer for low-collision batch deduplication
        ulong h = 14695981039346656037UL ^ setLayout;
        h *= 1099511628211UL;
        for (int i = 0; i < values.Length; i++)
        {
            h ^= values[i];
            h *= 1099511628211UL;
        }
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return h;
    }

    internal static int PackDescriptorSlot(int descriptorSet, int binding) =>
        descriptorSet > 0 ? (descriptorSet << 16) | (binding & 0xFFFF) : binding;

    private static bool TryFindStageBinding<THandle>(
        Dictionary<(ShaderPreviewProgramKind Stage, int Slot), THandle> table,
        ShaderPreviewProgramKind[] stages,
        int descriptorSet,
        int bindingSlot,
        Func<THandle, bool> isValid,
        out THandle found,
        bool allowCrossStageFallback = true)
    {
        int packed = PackDescriptorSlot(descriptorSet, bindingSlot);
        if (packed != bindingSlot)
        {
            foreach (var stage in stages)
            {
                if (table.TryGetValue((stage, packed), out var h) && isValid(h))
                {
                    found = h;
                    return true;
                }
            }
            if (allowCrossStageFallback)
            {
                foreach (var ((_, s), h) in table)
                {
                    if (s == packed && isValid(h))
                    {
                        found = h;
                        return true;
                    }
                }
            }
        }

        foreach (var stage in stages)
        {
            if (table.TryGetValue((stage, bindingSlot), out var h) && isValid(h))
            {
                found = h;
                return true;
            }
        }
        if (allowCrossStageFallback)
        {
            foreach (var ((_, s), h) in table)
            {
                if (s == bindingSlot && isValid(h))
                {
                    found = h;
                    return true;
                }
            }
        }

        found = default!;
        return false;
    }

    private void ResolveActiveBufferAndBaseOffset(VkBufferResource res, out ulong buffer, out ulong baseOffset)
    {
        if (res.RingActiveBuffer != 0)
        {
            int curSlot = _context.ActiveCommandSlot;
            if (res.RingActiveSlot == curSlot)
            {
                buffer = res.RingActiveBuffer;
                baseOffset = res.RingActiveOffset;
                return;
            }

            // Cross-frame persistence: a previous command slot still holds the latest ring slice.
            // If the base buffer is no longer in flight, persist directly back into base; otherwise copy into the current slot's ring.
            bool baseBusy = (_batchOpen && res.LastUsedInBatchSeq == _batchSeq) || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq);
            if (!baseBusy && res.MappedPtr != null && res.RingMappedPtr != null && res.RingDataBytes > 0)
            {
                int copyLen = Math.Min(res.RingDataBytes, checked((int)res.AllocatedSize));
                new ReadOnlySpan<byte>(res.RingMappedPtr, copyLen).CopyTo(new Span<byte>(res.MappedPtr, copyLen));
                res.RingActiveSlot = -1;
                res.RingActiveBuffer = 0;
                res.RingActiveOffset = 0;
                res.RingMappedPtr = null;
                res.RingDataBytes = 0;
                buffer = res.Buffer;
                baseOffset = 0UL;
                return;
            }
            if (res.RingMappedPtr != null && res.RingDataBytes > 0)
            {
                ulong align = res.Kind == PreviewBufferKind.Constant ? _uboOffsetAlignment : 16UL;
                var copied = AllocateUploadRingSlice((ulong)res.RingDataBytes, align);
                new ReadOnlySpan<byte>(res.RingMappedPtr, res.RingDataBytes).CopyTo(new Span<byte>(copied.MappedPtr, res.RingDataBytes));
                res.RingActiveSlot = copied.Slot;
                res.RingActiveBuffer = copied.Buffer;
                res.RingActiveOffset = copied.Offset;
                res.RingMappedPtr = copied.MappedPtr;
                buffer = copied.Buffer;
                baseOffset = copied.Offset;
                return;
            }
        }
        buffer = res.Buffer;
        baseOffset = 0UL;
    }

    private void ResolveUniformBuffer(MergedDescriptorBinding binding, int arrayIndex, out ulong buffer, out ulong offset, out ulong range)
    {
        int slot = binding.SourceSlot + arrayIndex;
        BoundConstantBuffer bound = default;
        if (binding.Strict) bound = RequireBinding(_boundConstantBuffers, binding, slot);
        if (binding.Strict || TryFindStageBinding(_boundConstantBuffers, binding.Stages, binding.Set, slot, static b => b.Handle.IsValid, out bound, allowCrossStageFallback: !binding.FromDxbc))
        {
            var res = GetBuffer(bound.Handle);
            ResolveActiveBufferAndBaseOffset(res, out ulong activeBuf, out ulong baseOffset);
            res.LastUsedInBatchSeq = _batchSeq;
            buffer = activeBuf;
            offset = baseOffset + (ulong)Math.Max(0, bound.ByteOffset);
            int remaining = Math.Max(0, res.ByteSize - bound.ByteOffset);
            range = bound.ByteSize > 0
                ? (ulong)Math.Min(bound.ByteSize, remaining)
                : (ulong)remaining;
            return;
        }
        buffer = _dummyBuffer;
        offset = 0;
        range = DummyBufferBytes;
    }

    private void ResolveStorageBuffer(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, out ulong buffer, out ulong offset, out ulong range)
    {
        offset = 0UL;
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);

        // DXBC strict separation between SRV bank 1 (tN) and UAV bank 3 (uN)
        if (binding.FromDxbc)
        {
            if (binding.IsDxbcUav)
            {
                if (isCompute && _boundComputeOutputBuffers.TryGetValue(slot, out var outCb) && outCb.IsValid)
                {
                    var cb = GetComputeBuffer(outCb);
                    cb.LastUsedInBatchSeq = _batchSeq;
                    buffer = cb.Buffer;
                    range = (ulong)cb.ByteSize;
                    return;
                }
                if (isCompute && _boundComputeOutputIndirects.TryGetValue(slot, out var outInd) && outInd.IsValid &&
                    _indirectBuffers.TryGetValue(outInd.Id, out var indBuf))
                {
                    indBuf.LastUsedInBatchSeq = _batchSeq;
                    buffer = indBuf.Buffer;
                    range = checked((ulong)indBuf.Capacity * IndirectStride);
                    return;
                }
                if (!isCompute && _activeRenderPass.AppendTarget.IsValid)
                {
                    var append = GetAppendBuffer(_activeRenderPass.AppendTarget);
                    append.LastUsedInBatchSeq = _batchSeq;
                    if (slot >= 128)
                    {
                        buffer = append.CounterBuffer;
                        range = sizeof(uint);
                    }
                    else
                    {
                        buffer = append.DataBuffer;
                        range = (ulong)(append.Capacity * append.ElementStride);
                    }
                    return;
                }
                buffer = _dummyBuffer;
                range = DummyBufferBytes;
                return;
            }
            if (TryFindStageBinding(_boundStructuredBuffers, binding.Stages, binding.Set, slot,
                    static s => s.Buffer.IsValid || s.ComputeBuffer.IsValid || s.AppendBuffer.IsValid || s.IndirectBuffer.IsValid, out var srvSrc, allowCrossStageFallback: false))
            {
                ResolveStructuredVkBuffer(srvSrc, out buffer, out offset, out range);
                return;
            }
            buffer = _dummyBuffer;
            range = DummyBufferBytes;
            return;
        }

        if (binding.Strict)
        {
            if (isCompute && _boundComputeOutputBuffers.TryGetValue(packed, out var output))
            {
                var compute = GetComputeBuffer(output);
                compute.LastUsedInBatchSeq = _batchSeq;
                buffer = compute.Buffer;
                range = (ulong)compute.ByteSize;
            }
            else if (isCompute && _boundComputeOutputIndirects.TryGetValue(packed, out var indOut) && _indirectBuffers.TryGetValue(indOut.Id, out var ind))
            {
                ind.LastUsedInBatchSeq = _batchSeq;
                buffer = ind.Buffer;
                range = checked((ulong)ind.Capacity * IndirectStride);
            }
            else ResolveStructuredVkBuffer(RequireBinding(_boundStructuredBuffers, binding, slot), out buffer, out offset, out range);
            return;
        }
        if (isCompute &&
            ((packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var packedOut) && packedOut.IsValid) ||
             (_boundComputeOutputBuffers.TryGetValue(slot, out packedOut) && packedOut.IsValid)))
        {
            var cb = GetComputeBuffer(packedOut);
            cb.LastUsedInBatchSeq = _batchSeq;
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }
        if (isCompute &&
            ((packed != slot && _boundComputeOutputIndirects.TryGetValue(packed, out var packedInd) && packedInd.IsValid) ||
             (_boundComputeOutputIndirects.TryGetValue(slot, out packedInd) && packedInd.IsValid)) &&
            _indirectBuffers.TryGetValue(packedInd.Id, out var indRes))
        {
            indRes.LastUsedInBatchSeq = _batchSeq;
            buffer = indRes.Buffer;
            range = checked((ulong)indRes.Capacity * IndirectStride);
            return;
        }

        if (TryFindStageBinding(_boundStructuredBuffers, binding.Stages, binding.Set, slot,
                static s => s.Buffer.IsValid || s.ComputeBuffer.IsValid || s.AppendBuffer.IsValid || s.IndirectBuffer.IsValid, out var src))
        {
            ResolveStructuredVkBuffer(src, out buffer, out offset, out range);
            return;
        }

        if ((packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var fallbackOut) && fallbackOut.IsValid) ||
            (_boundComputeOutputBuffers.TryGetValue(slot, out fallbackOut) && fallbackOut.IsValid))
        {
            var cb = GetComputeBuffer(fallbackOut);
            cb.LastUsedInBatchSeq = _batchSeq;
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }

        if (!isCompute && _activeRenderPass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(_activeRenderPass.AppendTarget);
            append.LastUsedInBatchSeq = _batchSeq;
            buffer = append.DataBuffer;
            range = (ulong)(append.Capacity * append.ElementStride);
            return;
        }

        buffer = _dummyBuffer;
        range = DummyBufferBytes;
    }

    private void ResolveStructuredVkBuffer(BoundStructuredSource src, out ulong buffer, out ulong offset, out ulong range)
    {
        offset = 0UL;
        if (src.Buffer.IsValid)
        {
            var b = GetBuffer(src.Buffer);
            ResolveActiveBufferAndBaseOffset(b, out buffer, out offset);
            b.LastUsedInBatchSeq = _batchSeq;
            range = (ulong)b.ByteSize;
            return;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = GetComputeBuffer(src.ComputeBuffer);
            cb.LastUsedInBatchSeq = _batchSeq;
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }
        if (src.IndirectBuffer.IsValid && _indirectBuffers.TryGetValue(src.IndirectBuffer.Id, out var ind))
        {
            ind.LastUsedInBatchSeq = _batchSeq;
            buffer = ind.Buffer;
            range = checked((ulong)ind.Capacity * IndirectStride);
            return;
        }
        var ab = GetAppendBuffer(src.AppendBuffer);
        ab.LastUsedInBatchSeq = _batchSeq;
        buffer = ab.DataBuffer;
        range = (ulong)(ab.Capacity * ab.ElementStride);
    }

    private static T RequireBinding<T>(Dictionary<(ShaderPreviewProgramKind Stage, int Slot), T> table,
        MergedDescriptorBinding binding, int slot) where T : struct
    {
        int packed = PackDescriptorSlot(binding.Set, slot);
        T? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!table.TryGetValue((stage, packed), out var value)) continue;
            if (result.HasValue && !EqualityComparer<T>.Default.Equals(result.Value, value))
                throw new InvalidOperationException($"Conflicting resources at set {binding.Set}, slot {slot}.");
            result = value;
        }
        return result ?? throw new InvalidOperationException($"Missing {typeof(T).Name} at set {binding.Set}, slot {slot}.");
    }

    private bool IsBoundAsComputeStorageTexture(VkTextureResource tex)
    {
        foreach (var h in _boundComputeOutputTextures.Values)
        {
            if (h.IsValid && _textures.TryGetValue(h.Id, out var bound) && ReferenceEquals(bound, tex))
            {
                return true;
            }
        }
        return false;
    }

    private VkTextureResource ResolveSampledTextureView(MergedDescriptorBinding binding, int arrayIndex, out ulong view)
    {
        int slot = binding.SourceSlot + arrayIndex;
        VkTextureResource tex = ResolveSampledTexture(binding, arrayIndex);
        int packed = PackDescriptorSlot(binding.Set, slot);
        for (int i = 0; i < binding.Stages.Length; i++)
        {
            var st = binding.Stages[i];
            if (_boundTextureMips.TryGetValue((st, packed), out int mip) ||
                (packed != slot && _boundTextureMips.TryGetValue((st, slot), out mip)))
            {
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
        }
        view = tex.SampledView;
        return tex;
    }

    private VkTextureResource ResolveStorageTextureView(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, out ulong view)
    {
        int slot = binding.SourceSlot + arrayIndex;
        VkTextureResource tex = ResolveStorageTexture(binding, arrayIndex, isCompute);
        if (isCompute)
        {
            int packed = PackDescriptorSlot(binding.Set, slot);
            if (_boundComputeOutputMips.TryGetValue(packed, out int mip) ||
                (packed != slot && _boundComputeOutputMips.TryGetValue(slot, out mip)))
            {
                view = GetOrCreateSingleMipView(tex, mip);
                return tex;
            }
        }
        view = tex.AttachmentView;
        return tex;
    }

    private ulong GetOrCreateSingleMipView(VkTextureResource tex, int mipLevel)
    {
        int clampedMip = Math.Clamp(mipLevel, 0, Math.Max(0, tex.Desc.MipLevels - 1));
        if (tex.SingleMipViews != null && tex.SingleMipViews.TryGetValue(clampedMip, out ulong cached))
        {
            return cached;
        }

        var identity = new VkComponentMapping
        {
            R = VK_COMPONENT_SWIZZLE_IDENTITY,
            G = VK_COMPONENT_SWIZZLE_IDENTITY,
            B = VK_COMPONENT_SWIZZLE_IDENTITY,
            A = VK_COMPONENT_SWIZZLE_IDENTITY
        };
        uint viewType = tex.Desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
            ShaderPreviewTextureDimension.Cube => VK_IMAGE_VIEW_TYPE_CUBE,
            ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_CUBE_ARRAY,
            ShaderPreviewTextureDimension.Texture2DArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
            _ => tex.ArrayLayers > 1 ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D
        };
        uint aspect = tex.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
        ulong view = CreateImageViewInternal(tex.Image, viewType, tex.Format.VkFormat, identity, aspect,
            (uint)clampedMip, 1u, 0u, tex.ArrayLayers);
        tex.SingleMipViews ??= new Dictionary<int, ulong>();
        tex.SingleMipViews[clampedMip] = view;
        return view;
    }

    private VkTextureResource ResolveSampledTexture(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
            return GetTexture(RequireBinding(_boundTextures, binding, slot));
        if (TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, allowCrossStageFallback: !binding.FromDxbc))
        {
            return GetTexture(handle);
        }
        return _dummyTextures.TryGetValue(binding.TextureDimension, out var dummy)
            ? dummy
            : _dummyTextures[ShaderPreviewTextureDimension.Texture2D];
    }

    private ulong ResolveSampler(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
            return GetSampler(RequireBinding(_boundSamplers, binding, slot)).Sampler;
        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, allowCrossStageFallback: !binding.FromDxbc))
        {
            return GetSampler(handle).Sampler;
        }
        return _defaultSampler;
    }

    private ulong ResolveSamplerForCombined(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int explicitSamplerSlot = binding.AssociatedSamplerSlot >= 0 ? binding.AssociatedSamplerSlot + arrayIndex : slot;
        if (binding.Strict)
            return GetSampler(RequireBinding(_boundSamplers, binding, explicitSamplerSlot)).Sampler;

        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, explicitSamplerSlot, static h => h.IsValid, out var handle, allowCrossStageFallback: !binding.FromDxbc))
        {
            return GetSampler(handle).Sampler;
        }
        if (explicitSamplerSlot != slot &&
            TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var slotHandle, allowCrossStageFallback: !binding.FromDxbc))
        {
            return GetSampler(slotHandle).Sampler;
        }
        return _defaultSampler;
    }

    private VkTextureResource ResolveStorageTexture(MergedDescriptorBinding binding, int arrayIndex, bool isCompute)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);
        if (binding.FromDxbc && binding.IsDxbcUav)
        {
            if (_boundComputeOutputTextures.TryGetValue(slot, out var dxOut) && dxOut.IsValid)
            {
                return GetTexture(dxOut);
            }
            return _dummyStorageTexture!;
        }
        if (binding.Strict)
            return GetTexture(isCompute ? _boundComputeOutputTextures[packed] : RequireBinding(_boundTextures, binding, slot));
        if ((packed != slot && _boundComputeOutputTextures.TryGetValue(packed, out var outHandle) && outHandle.IsValid) ||
            (_boundComputeOutputTextures.TryGetValue(slot, out outHandle) && outHandle.IsValid))
        {
            return GetTexture(outHandle);
        }
        if (!isCompute && TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle, allowCrossStageFallback: !binding.FromDxbc))
        {
            return GetTexture(handle);
        }
        return _dummyStorageTexture!;
    }

    // -------------------------------------------------------------------------
    // Lightweight Zero-Dependency SPIR-V Binary Reflector
    // -------------------------------------------------------------------------

    private SpirVReflection ReflectSpirV(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount)
    {
        if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
        {
            throw new InvalidDataException($"Invalid SPIR-V bytecode length ({spirvBytes.Length}).");
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
        if (words[0] != SpirVHeaderMagic)
        {
            throw new InvalidDataException($"Invalid SPIR-V magic 0x{words[0]:X8}.");
        }

        if (words[3] == 0 || words[4] != 0 || words[1] < 0x10000 || words[1] > _shaderTargetProfile.MaxSpirVVersion)
            throw new InvalidDataException("Invalid or unsupported SPIR-V header.");

        var entryPoints = new List<SpirVEntryPoint>();
        var names = new Dictionary<uint, string>();
        var locations = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var descriptorSets = new Dictionary<uint, uint>();
        var builtIns = new HashSet<uint>();
        var bufferBlockTypes = new HashSet<uint>();

        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new HashSet<uint>();
        var vectorTypes = new Dictionary<uint, (uint ComponentType, uint Count)>();
        var imageTypes = new Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)>();
        var samplerTypes = new HashSet<uint>();
        var sampledImageTypes = new Dictionary<uint, uint>(); // id -> imageTypeId
        var runtimeArrays = new Dictionary<uint, uint>();
        var arrayTypes = new Dictionary<uint, (uint ElementType, uint LengthId)>();
        var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
        var uintConstants = new Dictionary<uint, uint>();
        var variables = new List<(uint ResultType, uint ResultId, uint StorageClass)>();
        int outputVertices = 0;

        int pos = 5;
        while (pos < words.Length)
        {
            uint header = words[pos];
            int wordCount = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            if (wordCount <= 0 || pos + wordCount > words.Length)
            {
                throw new InvalidDataException($"Invalid SPIR-V instruction at word {pos}.");
            }

            switch (opcode)
            {
                case 5 when wordCount >= 3: // OpName
                {
                    uint target = words[pos + 1];
                    names[target] = ReadSpirVString(words.Slice(pos + 2, wordCount - 2));
                    break;
                }
                case 15 when wordCount >= 4: // OpEntryPoint
                {
                    uint execModel = words[pos + 1];
                    string epName = ReadSpirVString(words.Slice(pos + 3, wordCount - 3));
                    entryPoints.Add(new SpirVEntryPoint(execModel, epName));
                    break;
                }
                case 16 when wordCount >= 4: // OpExecutionMode
                {
                    uint mode = words[pos + 2];
                    if (mode == 1) // OutputVertices
                    {
                        outputVertices = (int)words[pos + 3];
                    }
                    break;
                }
                case 21 when wordCount >= 4: // OpTypeInt
                {
                    intTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 22 when wordCount >= 3: // OpTypeFloat
                {
                    floatTypes.Add(words[pos + 1]);
                    break;
                }
                case 23 when wordCount >= 4: // OpTypeVector
                {
                    vectorTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 25 when wordCount >= 9: // OpTypeImage
                {
                    imageTypes[words[pos + 1]] = (words[pos + 3], words[pos + 5], words[pos + 7]);
                    break;
                }
                case 26 when wordCount >= 2: // OpTypeSampler
                {
                    samplerTypes.Add(words[pos + 1]);
                    break;
                }
                case 27 when wordCount >= 3: // OpTypeSampledImage
                {
                    sampledImageTypes[words[pos + 1]] = words[pos + 2];
                    break;
                }
                case 17 when wordCount == 2: // OpCapability (1 operand -> wordCount == 2)
                {
                    uint cap = words[pos + 1];
                    if (cap is 5301 or 5302 or 5307) // ShaderNonUniform, RuntimeDescriptorArray, SampledImageArrayNonUniformIndexing
                    {
                        if (!Capabilities.SupportsBindlessTextures)
                        {
                            throw new NotSupportedException($"Vulkan sampled image descriptor indexing (SPIR-V capability {cap}) is unavailable on this device.");
                        }
                    }
                    else if (cap is 5306 or 5308 or 5309 or 5310 or 5311 or 5312)
                    {
                        throw new NotSupportedException($"SPIR-V descriptor indexing capability {cap} is not enabled on this Vulkan device.");
                    }
                    break;
                }
                case 29 when wordCount == 3: // OpTypeRuntimeArray
                    runtimeArrays.Add(words[pos + 1], words[pos + 2]);
                    break;
                case 28 when wordCount >= 4: // OpTypeArray
                {
                    arrayTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 32 when wordCount >= 4: // OpTypePointer
                {
                    pointerTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 43 when wordCount >= 4: // OpConstant
                {
                    uintConstants[words[pos + 2]] = words[pos + 3];
                    break;
                }
                case 59 when wordCount >= 4: // OpVariable
                {
                    variables.Add((words[pos + 1], words[pos + 2], words[pos + 3]));
                    break;
                }
                case 71 when wordCount >= 3: // OpDecorate
                {
                    uint target = words[pos + 1];
                    uint decoration = words[pos + 2];
                    if (decoration == 3) // BufferBlock
                    {
                        bufferBlockTypes.Add(target);
                    }
                    else if (decoration == 11) // BuiltIn
                    {
                        builtIns.Add(target);
                    }
                    else if (decoration == 30 && wordCount >= 4) // Location
                    {
                        locations[target] = words[pos + 3];
                    }
                    else if (decoration == 33 && wordCount >= 4) // Binding
                    {
                        bindings[target] = words[pos + 3];
                    }
                    else if (decoration == 34 && wordCount >= 4) // DescriptorSet
                    {
                        descriptorSets[target] = words[pos + 3];
                    }
                    break;
                }
            }

            pos += wordCount;
        }

        var reflectedInputs = new List<SpirVVertexInput>();
        var reflectedBindings = new List<SpirVDescriptorBinding>();

        foreach (var (ptrTypeId, varId, storageClass) in variables)
        {
            if (!pointerTypes.TryGetValue(ptrTypeId, out var ptrInfo))
            {
                continue;
            }

            uint pointeeType = ptrInfo.PointeeType;
            string name = names.GetValueOrDefault(varId, string.Empty);

            // Vertex shader inputs (StorageClass.Input == 1)
            if (programKind == ShaderPreviewProgramKind.Vertex && storageClass == 1 &&
                !builtIns.Contains(varId) && locations.TryGetValue(varId, out uint loc))
            {
                int compCount = 4;
                VertexComponentKind compKind = VertexComponentKind.Float;
                if (vectorTypes.TryGetValue(pointeeType, out var vec))
                {
                    compCount = (int)vec.Count;
                    compKind = ClassifyScalar(vec.ComponentType, floatTypes, intTypes);
                }
                else
                {
                    compCount = 1;
                    compKind = ClassifyScalar(pointeeType, floatTypes, intTypes);
                }
                reflectedInputs.Add(new SpirVVertexInput((int)loc, name, compCount, compKind));
                continue;
            }

            // Descriptor bindings: UniformConstant(0), Uniform(2), StorageBuffer(12)
            if (!bindings.TryGetValue(varId, out uint bindingNum))
            {
                if (storageClass is 0 or 2 or 12)
                    throw new InvalidDataException($"SPIR-V resource {varId} has no binding.");
                continue;
            }
            if (!descriptorSets.TryGetValue(varId, out uint rawSet))
                throw new InvalidDataException($"SPIR-V resource {varId} has no descriptor set.");
            if (rawSet >= 32u)
            {
                throw new InvalidDataException($"SPIR-V variable declares descriptor set {rawSet} exceeding supported maximum 31.");
            }
            int setNum = (int)rawSet;

            int descriptorCount = 1;
            uint baseType = pointeeType;
            bool runtime = runtimeArrays.TryGetValue(baseType, out uint elementType);
            if (runtime)
            {
                if (!Capabilities.SupportsBindlessTextures || storageClass != 0 ||
                    !(sampledImageTypes.ContainsKey(elementType) ||
                      imageTypes.TryGetValue(elementType, out var image) && image.Sampled == 1))
                    throw new NotSupportedException("Runtime arrays require enabled sampled image descriptor indexing.");
                if (runtimeTextureCount <= 0 || runtimeTextureCount > Capabilities.MaxBindlessTextures)
                    throw new InvalidDataException($"RuntimeTextureCount must be between 1 and {Capabilities.MaxBindlessTextures}.");
                descriptorCount = runtimeTextureCount;
                baseType = elementType;
            }
            else if (arrayTypes.TryGetValue(baseType, out var arrInfo))
            {
                baseType = arrInfo.ElementType;
                if (uintConstants.TryGetValue(arrInfo.LengthId, out uint len) && len > 0)
                {
                    uint maxAllowed = (uint)Math.Max((long)_limits.MaxPerStageResources, Capabilities.MaxBindlessTextures);
                    if (len > maxAllowed || len > int.MaxValue)
                    {
                        throw new InvalidDataException($"SPIR-V descriptor array length {len} exceeds physical device descriptor limit ({maxAllowed}).");
                    }
                    descriptorCount = (int)len;
                }
                else throw new InvalidDataException("Descriptor array length is unresolved.");
            }
            if (bindingNum > 65536 - descriptorCount)
                throw new InvalidDataException("Descriptor range exceeds the packed binding space.");

            if (storageClass == 0) // UniformConstant
            {
                if (samplerTypes.Contains(baseType))
                {
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_SAMPLER,
                        descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
                }
                else if (sampledImageTypes.TryGetValue(baseType, out uint imgTypeId))
                {
                    var texDim = ResolveImageDimension(imageTypes, imgTypeId);
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                        descriptorCount, texDim, name, runtime));
                }
                else if (imageTypes.TryGetValue(baseType, out var imgInfo))
                {
                    var texDim = ResolveImageDimension(imgInfo);
                    uint descType = imgInfo.Sampled == 2u ? VK_DESCRIPTOR_TYPE_STORAGE_IMAGE : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                        descriptorCount, texDim, name, runtime));
                }
            }
            else if (storageClass == 2) // Uniform (UBO or legacy SPIR-V 1.0 BufferBlock SSBO)
            {
                uint descType = bufferBlockTypes.Contains(baseType)
                    ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
                    : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
            else if (storageClass == 12) // StorageBuffer
            {
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
        }

        long images = 0, samplers = 0, resources = 0;
        bool hasRuntimeArray = false;
        foreach (var binding in reflectedBindings)
        {
            if (binding.IsRuntimeArray) hasRuntimeArray = true;
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                images += binding.DescriptorCount;
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                samplers += binding.DescriptorCount;
            if (binding.DescriptorType != VK_DESCRIPTOR_TYPE_SAMPLER)
                resources += binding.DescriptorCount;
        }
        long maxStageImages = hasRuntimeArray && _caps.SupportsUpdateAfterBindSampledImages
            ? Math.Max((long)_limits.MaxPerStageDescriptorSampledImages, Capabilities.MaxBindlessTextures)
            : _limits.MaxPerStageDescriptorSampledImages;
        long maxStageSamplers = hasRuntimeArray && _caps.SupportsUpdateAfterBindSampledImages
            ? Math.Max((long)_limits.MaxPerStageDescriptorSamplers, Capabilities.MaxBindlessTextures)
            : _limits.MaxPerStageDescriptorSamplers;
        long maxStageResources = hasRuntimeArray && _caps.SupportsUpdateAfterBindSampledImages
            ? Math.Max((long)_limits.MaxPerStageResources, Capabilities.MaxBindlessTextures)
            : _limits.MaxPerStageResources;
        if (images > maxStageImages || samplers > maxStageSamplers || resources > maxStageResources)
            throw new NotSupportedException($"{programKind} shader exceeds per-stage Vulkan descriptor limits.");
        reflectedInputs.Sort(static (a, b) => a.Location.CompareTo(b.Location));
        var specConstants = VulkanShaderTranslator.ReflectSpecializationConstants(spirvBytes);
        return new SpirVReflection(entryPoints, reflectedInputs, reflectedBindings, outputVertices, specConstants);
    }

    private static VertexComponentKind ClassifyScalar(
        uint scalarTypeId,
        HashSet<uint> floatTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes)
    {
        if (floatTypes.Contains(scalarTypeId)) return VertexComponentKind.Float;
        if (intTypes.TryGetValue(scalarTypeId, out var info))
        {
            return info.Signedness != 0 ? VertexComponentKind.SInt32 : VertexComponentKind.UInt32;
        }
        return VertexComponentKind.Float;
    }

    private static ShaderPreviewTextureDimension ResolveImageDimension(
        Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)> imageTypes, uint imgTypeId) =>
        imageTypes.TryGetValue(imgTypeId, out var info) ? ResolveImageDimension(info) : ShaderPreviewTextureDimension.Texture2D;

    private static ShaderPreviewTextureDimension ResolveImageDimension((uint Dim, uint Arrayed, uint Sampled) info) => info.Dim switch
    {
        2u => ShaderPreviewTextureDimension.Texture3D,
        3u when info.Arrayed != 0 => ShaderPreviewTextureDimension.TextureCubeArray,
        3u => ShaderPreviewTextureDimension.Cube,
        1u when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
        _ => ShaderPreviewTextureDimension.Texture2D
    };

    private static string ReadSpirVString(ReadOnlySpan<uint> words)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(words);
        int zero = bytes.IndexOf((byte)0);
        if (zero < 0) throw new InvalidDataException("Unterminated SPIR-V string.");
        return Encoding.UTF8.GetString(bytes.Slice(0, zero));
    }

    private static List<MergedDescriptorSet> MergeDescriptorBindings(IReadOnlyList<CompiledSpirVStage> stages)
    {
        var map = new Dictionary<(int Set, int Binding), MergedDescriptorBindingBuilder>();

        foreach (var stage in stages)
        {
            foreach (var b in stage.Reflection.DescriptorBindings)
            {
                int associatedSampler = -1;
                if (stage.LegacyStage != null)
                {
                    foreach (var texBind in stage.LegacyStage.Textures)
                    {
                        if (texBind.DescriptorSet == b.Set && texBind.Slot == PackDescriptorSlot(b.Set, b.Binding))
                        {
                            associatedSampler = texBind.SamplerSlot < 0 ? -1 : texBind.SamplerSlot & 0xffff;
                            break;
                        }
                    }
                }

                var key = (b.Set, b.Binding);
                if (!map.TryGetValue(key, out var builder))
                {
                    builder = new MergedDescriptorBindingBuilder(b.Set, b.Binding, b.DescriptorType, b.DescriptorCount, b.TextureDimension, associatedSampler);
                    builder.SourceSlot = stage.FromDxbc ? b.Binding & 255 : b.Binding;
                    builder.IsRuntimeArray = b.IsRuntimeArray;
                    builder.FromDxbc = stage.FromDxbc;
                    builder.IsDxbcUav = stage.FromDxbc && ((b.Binding >> 8) & 3) == 3;
                    map.Add(key, builder);
                }
                else
                {
                    if (builder.DescriptorCount != b.DescriptorCount || builder.DescriptorType != b.DescriptorType ||
                        builder.TextureDimension != b.TextureDimension || builder.IsRuntimeArray != b.IsRuntimeArray ||
                        builder.FromDxbc != stage.FromDxbc ||
                        builder.Stages.Contains(stage.ProgramKind))
                        throw new InvalidDataException($"Incompatible SPIR-V descriptors at set {b.Set}, binding {b.Binding}.");
                    if (builder.AssociatedSamplerSlot < 0 && associatedSampler >= 0)
                    {
                        builder.AssociatedSamplerSlot = associatedSampler;
                    }
                }

                // Translated non-DXBC shaders (e.g. GLSL) and runtime arrays enforce strict explicit bindings;
                // DXBC shaders preserve D3D11 optional-slot semantics with strict per-stage bank isolation.
                builder.Strict |= (stage.Translated && !stage.FromDxbc) || b.IsRuntimeArray;
                builder.StageFlags |= stage.VkStageBit;
                if (!builder.Stages.Contains(stage.ProgramKind))
                {
                    builder.Stages.Add(stage.ProgramKind);
                }
            }
        }

        return map.Values
            .GroupBy(b => b.Set)
            .OrderBy(g => g.Key)
            .Select(g => new MergedDescriptorSet(
                g.Key,
                g.OrderBy(x => x.Binding)
                 .Select(x => new MergedDescriptorBinding(
                     x.Set, x.Binding, x.DescriptorType, x.DescriptorCount, x.StageFlags,
                     x.TextureDimension, x.Stages.ToArray(), x.AssociatedSamplerSlot, x.IsRuntimeArray, x.Strict, x.SourceSlot, x.FromDxbc, x.IsDxbcUav))
                 .ToArray()))
            .ToList();
    }

    private static VkVertexInputBindingDescription[] BuildVertexBindingDescriptions(
        VkVertexInputAttributeDescription[] vertexAttributes,
        int vertexStride,
        PreviewVertexLayoutKind layout)
    {
        if (vertexAttributes.Length == 0)
        {
            return [];
        }
        if (layout == PreviewVertexLayoutKind.Monolithic240)
        {
            if (vertexStride <= 0)
            {
                return [];
            }
            return
            [
                new VkVertexInputBindingDescription
                {
                    Binding = 0,
                    Stride = (uint)vertexStride,
                    InputRate = VK_VERTEX_INPUT_RATE_VERTEX
                }
            ];
        }

        int[] strides = ShaderPreviewRenderer.GetVertexStreamStrides(layout, vertexStride);
        var bindings = new VkVertexInputBindingDescription[strides.Length];
        for (int i = 0; i < strides.Length; i++)
        {
            bindings[i] = new VkVertexInputBindingDescription
            {
                Binding = (uint)i,
                Stride = (uint)Math.Max(0, strides[i]),
                InputRate = VK_VERTEX_INPUT_RATE_VERTEX
            };
        }
        return bindings;
    }

    private static VkVertexInputAttributeDescription[] BuildVertexAttributeDescriptions(
        IReadOnlyList<SpirVVertexInput> spirvInputs,
        IReadOnlyList<PreviewVertexAttribute> descAttrs,
        int vertexStride,
        PreviewVertexLayoutKind layout,
        IReadOnlyDictionary<int, int>? channels)
    {
        if (spirvInputs.Count == 0 || descAttrs.Count == 0 || (layout == PreviewVertexLayoutKind.Monolithic240 && vertexStride <= 0))
        {
            return [];
        }

        var result = new List<VkVertexInputAttributeDescription>(spirvInputs.Count);
        foreach (var input in spirvInputs)
        {
            PreviewVertexAttribute? matched = channels == null ? MatchVertexAttribute(input, descAttrs)
                : MatchUnityChannel(input.Location, channels, descAttrs);
            if (matched is { } attr)
            {
                int byteOffset = attr.ByteOffset;
                if (layout == PreviewVertexLayoutKind.Monolithic240 &&
                    attr.SemanticName.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase) &&
                    attr.SemanticIndex == 0 &&
                    input.ComponentKind == VertexComponentKind.Float &&
                    byteOffset == 208 &&
                    vertexStride >= 240)
                {
                    byteOffset = 224;
                }
                result.Add(new VkVertexInputAttributeDescription
                {
                    Location = (uint)input.Location,
                    Binding = (uint)Math.Max(0, attr.InputSlot),
                    Format = MapVertexAttributeFormat(attr.ComponentCount, attr.Format, input.ComponentKind),
                    Offset = (uint)Math.Max(0, byteOffset)
                });
            }
            else throw new InvalidDataException($"Missing vertex attribute at SPIR-V location {input.Location}.");
        }
        return result.ToArray();
    }

    private static PreviewVertexAttribute MatchUnityChannel(int location, IReadOnlyDictionary<int, int> channels,
        IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (!channels.TryGetValue(location, out int source))
            throw new InvalidDataException($"No Unity channel for SPIR-V vertex location {location}.");
        var (semantic, index) = source switch
        {
            0 => ("POSITION", 0), 1 => ("NORMAL", 0), 2 => ("TANGENT", 0), 3 => ("COLOR", 0),
            >= 4 and <= 11 => ("TEXCOORD", source - 4),
            12 => ("BLENDWEIGHT", 0), 13 => ("BLENDINDICES", 0),
            _ => throw new NotSupportedException($"Unsupported Unity vertex channel {source}.")
        };
        foreach (var attribute in attributes)
            if (attribute.SemanticIndex == index && attribute.SemanticName.Equals(semantic, StringComparison.OrdinalIgnoreCase))
                return attribute;
        throw new InvalidDataException($"Missing Unity vertex attribute {semantic}{index}.");
    }

    private static PreviewVertexAttribute? MatchVertexAttribute(SpirVVertexInput input, IReadOnlyList<PreviewVertexAttribute> attrs)
    {
        if (!string.IsNullOrEmpty(input.Name))
        {
            string normalized = NormalizeSemanticName(input.Name);
            for (int i = 0; i < attrs.Count; i++)
            {
                var a = attrs[i];
                string withIndex = $"{a.SemanticName}{a.SemanticIndex}";
                if (normalized.Equals(withIndex, StringComparison.OrdinalIgnoreCase) ||
                    (a.SemanticIndex == 0 && normalized.Equals(a.SemanticName, StringComparison.OrdinalIgnoreCase)))
                {
                    return a;
                }
            }
        }

        if (input.Location >= 0 && input.Location < attrs.Count)
        {
            return attrs[input.Location];
        }

        return null;
    }

    private static string NormalizeSemanticName(string spirvName)
    {
        if (spirvName.StartsWith("in_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("vs_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("a_", StringComparison.OrdinalIgnoreCase))
            return spirvName[2..];
        return spirvName;
    }

    private static uint MapVertexAttributeFormat(int componentCount, PreviewVertexAttributeFormat attrFormat, VertexComponentKind spirvKind)
    {
        if (attrFormat == PreviewVertexAttributeFormat.Unorm8)
        {
            return VK_FORMAT_R8G8B8A8_UNORM;
        }
        int count = Math.Clamp(componentCount, 1, 4);
        if (attrFormat == PreviewVertexAttributeFormat.UInt32 || spirvKind == VertexComponentKind.UInt32)
        {
            return count switch
            {
                1 => VK_FORMAT_R32_UINT,
                2 => VK_FORMAT_R32G32_UINT,
                3 => VK_FORMAT_R32G32B32_UINT,
                _ => VK_FORMAT_R32G32B32A32_UINT
            };
        }
        if (spirvKind == VertexComponentKind.SInt32)
        {
            return count switch
            {
                1 => VK_FORMAT_R32_SINT,
                2 => VK_FORMAT_R32G32_SINT,
                3 => VK_FORMAT_R32G32B32_SINT,
                _ => VK_FORMAT_R32G32B32A32_SINT
            };
        }
        return count switch
        {
            1 => VK_FORMAT_R32_SFLOAT,
            2 => VK_FORMAT_R32G32_SFLOAT,
            3 => VK_FORMAT_R32G32B32_SFLOAT,
            _ => VK_FORMAT_R32G32B32A32_SFLOAT
        };
    }

    // -------------------------------------------------------------------------
    // Format Mapping & CPU Decode/Expand Helpers
    // -------------------------------------------------------------------------

    private ResolvedVkFormat ResolveTextureFormat(PreviewTextureFormat format, bool srgb = false) => format switch
    {
        PreviewTextureFormat.Rgba32Float => new(VK_FORMAT_R32G32B32A32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba16Float => new(VK_FORMAT_R16G16B16A16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R11G11B10Float => new(VK_FORMAT_B10G11R11_UFLOAT_PACK32, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba8Unorm => new(srgb ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg16Float => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth32Float => new(VK_FORMAT_D32_SFLOAT, VK_IMAGE_ASPECT_DEPTH_BIT, true, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R32Float => new(VK_FORMAT_R32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth24Stencil8 => _caps.SupportsD24UnormS8Uint
            ? new(VK_FORMAT_D24_UNORM_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
            : new(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg8Unorm => new(VK_FORMAT_R8G8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Float => new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Unorm => new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.A8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Bgra8Unorm => new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.B5G6R5Unorm => _caps.SupportsR5G6B5
            ? new(VK_FORMAT_R5G6B5_UNORM_PACK16, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None)
            : new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB5G6R5),
        // DXGI_FORMAT_B4G4R4A4_UNORM packs bits 15..12=A, 11..8=R, 7..4=G, 3..0=B (A4R4G4B4),
        // whereas core VK_FORMAT_B4G4R4A4_UNORM_PACK16 packs B,G,R,A. Always expand on CPU to RGBA8.
        PreviewTextureFormat.B4G4R4A4Unorm =>
            new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB4G4R4A4),
        PreviewTextureFormat.Bc1Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC1_RGBA_SRGB_BLOCK : VK_FORMAT_BC1_RGBA_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc2Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC2_SRGB_BLOCK : VK_FORMAT_BC2_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : throw new NotSupportedException("The Vulkan device does not support BC2 textures."),
        PreviewTextureFormat.Bc3Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC3_SRGB_BLOCK : VK_FORMAT_BC3_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc4Unorm => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC4_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc5Unorm => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC5_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc6hUf16 => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC6H_UFLOAT_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc7Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC7_SRGB_BLOCK : VK_FORMAT_BC7_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        _ => throw new NotSupportedException($"Unsupported preview texture format {format}.")
    };

    private static byte[] PackTight2D(ReadOnlySpan<byte> src, int width, int height, int bytesPerPixel, int rowPitch)
    {
        int tightRowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(tightRowBytes * height);
        if (rowPitch <= tightRowBytes && src.Length >= totalBytes)
        {
            return src[..totalBytes].ToArray();
        }
        var tight = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowPitch;
            if (srcOffset + tightRowBytes <= src.Length)
            {
                src.Slice(srcOffset, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }
        return tight;
    }

    private static byte[][] GenerateRgba8MipChain(byte[] mip0, int width, int height, int mipCount, bool srgb)
    {
        var levels = new byte[mipCount][];
        levels[0] = mip0;
        int prevW = width;
        int prevH = height;

        for (int mip = 1; mip < mipCount; mip++)
        {
            int nextW = Math.Max(1, prevW >> 1);
            int nextH = Math.Max(1, prevH >> 1);
            byte[] prev = levels[mip - 1];
            byte[] next = new byte[checked(nextW * nextH * 4)];

            for (int y = 0; y < nextH; y++)
            {
                int sy0 = Math.Min(prevH - 1, y * 2);
                int sy1 = Math.Min(prevH - 1, sy0 + 1);
                for (int x = 0; x < nextW; x++)
                {
                    int sx0 = Math.Min(prevW - 1, x * 2);
                    int sx1 = Math.Min(prevW - 1, sx0 + 1);

                    int i00 = (sy0 * prevW + sx0) * 4;
                    int i10 = (sy0 * prevW + sx1) * 4;
                    int i01 = (sy1 * prevW + sx0) * 4;
                    int i11 = (sy1 * prevW + sx1) * 4;
                    int dst = (y * nextW + x) * 4;

                    if (srgb)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            float avg = 0.25f * (
                                SrgbByteToLinear(prev[i00 + c]) +
                                SrgbByteToLinear(prev[i10 + c]) +
                                SrgbByteToLinear(prev[i01 + c]) +
                                SrgbByteToLinear(prev[i11 + c]));
                            next[dst + c] = LinearToSrgbByte(avg);
                        }
                    }
                    else
                    {
                        next[dst + 0] = (byte)((prev[i00 + 0] + prev[i10 + 0] + prev[i01 + 0] + prev[i11 + 0] + 2) >> 2);
                        next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                        next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                    }
                    next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                }
            }

            levels[mip] = next;
            prevW = nextW;
            prevH = nextH;
        }

        return levels;
    }

    private static float SrgbByteToLinear(byte value)
    {
        float s = value / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    }

    private static byte LinearToSrgbByte(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        float s = c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }

    private static byte[] PrepareUploadBytes2D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h)
    {
        switch (resolved.UploadTransform)
        {
            case CpuUploadTransform.None:
                return src.ToArray();
            case CpuUploadTransform.DecodeBcToBgra8:
            {
                var decoded = new byte[checked(w * h * 4)];
                DecodeCompressedBlockSlice(format, src, w, h, decoded);
                return decoded;
            }
            case CpuUploadTransform.ExpandB5G6R5:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 11) & 0x1F) * 255 / 31);
                    dst[i * 4 + 1] = (byte)(((p >> 5) & 0x3F) * 255 / 63);
                    dst[i * 4 + 2] = (byte)((p & 0x1F) * 255 / 31);
                    dst[i * 4 + 3] = 255;
                }
                return dst;
            }
            case CpuUploadTransform.ExpandB4G4R4A4:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 8) & 0xF) * 17);
                    dst[i * 4 + 1] = (byte)(((p >> 4) & 0xF) * 17);
                    dst[i * 4 + 2] = (byte)((p & 0xF) * 17);
                    dst[i * 4 + 3] = (byte)(((p >> 12) & 0xF) * 17);
                }
                return dst;
            }
            default:
                return src.ToArray();
        }
    }

    private static byte[] PrepareUploadBytes3D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h, int d)
    {
        if (resolved.UploadTransform == CpuUploadTransform.None)
        {
            return src.ToArray();
        }
        if (resolved.UploadTransform == CpuUploadTransform.DecodeBcToBgra8)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            var decoded = new byte[checked(w * h * d * 4)];
            for (int z = 0; z < d; z++)
            {
                DecodeCompressedBlockSlice(format, src.Slice(z * sliceBytes, sliceBytes), w, h,
                    decoded.AsSpan(z * w * h * 4, w * h * 4));
            }
            return decoded;
        }
        return PrepareUploadBytes2D(format, resolved, src, w, h * d);
    }

    private static ReadOnlySpan<byte> GetSubresourceSlice(ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources, int index)
    {
        if (subresources.IsEmpty)
        {
            return index == 0 ? initialData : default;
        }
        if ((uint)index >= (uint)subresources.Length)
        {
            throw new InvalidDataException($"Missing subresource descriptor at index {index}.");
        }
        var sub = subresources[index];
        return initialData.Slice(sub.Offset, sub.Length);
    }

    private static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h)
    {
        int cols = (w + 3) / 4;
        int rows = (h + 3) / 4;
        return checked(cols * rows * PreviewTextureFormatInfo.GetBytesPerBlock(format));
    }

    private static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> bgraOut)
    {
        bool ok = format switch
        {
            PreviewTextureFormat.Bc1Unorm => TextureDecoder.DecodeDXT1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc3Unorm => TextureDecoder.DecodeDXT5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc4Unorm => TextureDecoder.DecodeBC4(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc5Unorm => TextureDecoder.DecodeBC5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc6hUf16 => TextureDecoder.DecodeBC6(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc7Unorm => TextureDecoder.DecodeBC7(compressed, width, height, bgraOut),
            _ => throw new NotSupportedException($"CPU fallback decode is not implemented for {format}.")
        };
        if (!ok)
        {
            throw new InvalidDataException($"Texture2DDecoder failed to decode {format} ({width}x{height}).");
        }
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1UL) & ~(alignment - 1UL);

    private static uint MapBufferUsage(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_BUFFER_USAGE_INDEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Constant => VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.StructuredShaderResource => VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static uint MapSampleCount(int sampleCount) => sampleCount switch
    {
        <= 1 => VK_SAMPLE_COUNT_1_BIT,
        2 => VK_SAMPLE_COUNT_2_BIT,
        4 => VK_SAMPLE_COUNT_4_BIT,
        8 => VK_SAMPLE_COUNT_8_BIT,
        16 => VK_SAMPLE_COUNT_16_BIT,
        _ => throw new NotSupportedException($"Unsupported MSAA sample count {sampleCount}.")
    };

    private static uint MapTopology(PreviewPrimitiveTopology topology) => topology switch
    {
        PreviewPrimitiveTopology.TriangleList => VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
        PreviewPrimitiveTopology.TrianglePatchList => VK_PRIMITIVE_TOPOLOGY_PATCH_LIST,
        PreviewPrimitiveTopology.PointList => VK_PRIMITIVE_TOPOLOGY_POINT_LIST,
        _ => throw new ArgumentOutOfRangeException(nameof(topology))
    };

    private static uint MapCompareOp(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => VK_COMPARE_OP_NEVER,
        ShaderPreviewDepth.Less => VK_COMPARE_OP_LESS,
        ShaderPreviewDepth.Equal => VK_COMPARE_OP_EQUAL,
        ShaderPreviewDepth.LEqual => VK_COMPARE_OP_LESS_OR_EQUAL,
        ShaderPreviewDepth.Greater => VK_COMPARE_OP_GREATER,
        ShaderPreviewDepth.NotEqual => VK_COMPARE_OP_NOT_EQUAL,
        ShaderPreviewDepth.GEqual => VK_COMPARE_OP_GREATER_OR_EQUAL,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => VK_COMPARE_OP_ALWAYS,
        _ => VK_COMPARE_OP_LESS_OR_EQUAL
    };

    private static uint MapStencilOp(ShaderPreviewStencilOp op) => op switch
    {
        ShaderPreviewStencilOp.Keep => VK_STENCIL_OP_KEEP,
        ShaderPreviewStencilOp.Zero => VK_STENCIL_OP_ZERO,
        ShaderPreviewStencilOp.Replace => VK_STENCIL_OP_REPLACE,
        ShaderPreviewStencilOp.IncrSat => VK_STENCIL_OP_INCREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.DecrSat => VK_STENCIL_OP_DECREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.Invert => VK_STENCIL_OP_INVERT,
        ShaderPreviewStencilOp.IncrWrap => VK_STENCIL_OP_INCREMENT_AND_WRAP,
        ShaderPreviewStencilOp.DecrWrap => VK_STENCIL_OP_DECREMENT_AND_WRAP,
        _ => VK_STENCIL_OP_KEEP
    };

    private static VkStencilOpState MapStencilFace(ShaderPreviewStencilFace face, byte readMask, byte writeMask, byte reference) => new()
    {
        FailOp = MapStencilOp(face.Fail),
        PassOp = MapStencilOp(face.Pass),
        DepthFailOp = MapStencilOp(face.DepthFail),
        CompareOp = MapCompareOp(face.Function),
        CompareMask = readMask,
        WriteMask = writeMask,
        Reference = reference
    };

    private static VkPipelineColorBlendAttachmentState BuildBlendAttachment(
        bool blend,
        ShaderPreviewBlend srcColor,
        ShaderPreviewBlend dstColor,
        ShaderPreviewBlend srcAlpha,
        ShaderPreviewBlend dstAlpha,
        ShaderPreviewBlendOp colorOp,
        ShaderPreviewBlendOp alphaOp,
        byte colorMask) => new()
        {
            BlendEnable = blend ? VK_TRUE : VK_FALSE,
            SrcColorBlendFactor = MapBlendFactor(srcColor, alpha: false),
            DstColorBlendFactor = MapBlendFactor(dstColor, alpha: false),
            ColorBlendOp = MapBlendOp(colorOp),
            SrcAlphaBlendFactor = MapBlendFactor(srcAlpha, alpha: true),
            DstAlphaBlendFactor = MapBlendFactor(dstAlpha, alpha: true),
            AlphaBlendOp = MapBlendOp(alphaOp),
            ColorWriteMask = (uint)(colorMask & 0x0F)
        };

    private static uint MapBlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => VK_BLEND_FACTOR_ZERO,
        ShaderPreviewBlend.One => VK_BLEND_FACTOR_ONE,
        ShaderPreviewBlend.SrcColor => alpha ? VK_BLEND_FACTOR_SRC_ALPHA : VK_BLEND_FACTOR_SRC_COLOR,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR,
        ShaderPreviewBlend.DstColor => alpha ? VK_BLEND_FACTOR_DST_ALPHA : VK_BLEND_FACTOR_DST_COLOR,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR,
        ShaderPreviewBlend.SrcAlpha => VK_BLEND_FACTOR_SRC_ALPHA,
        ShaderPreviewBlend.OneMinusSrcAlpha => VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA,
        ShaderPreviewBlend.DstAlpha => VK_BLEND_FACTOR_DST_ALPHA,
        ShaderPreviewBlend.OneMinusDstAlpha => VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? VK_BLEND_FACTOR_ONE : VK_BLEND_FACTOR_SRC_ALPHA_SATURATE,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private static uint MapBlendOp(ShaderPreviewBlendOp op) => op switch
    {
        ShaderPreviewBlendOp.Add => VK_BLEND_OP_ADD,
        ShaderPreviewBlendOp.Sub => VK_BLEND_OP_SUBTRACT,
        ShaderPreviewBlendOp.RevSub => VK_BLEND_OP_REVERSE_SUBTRACT,
        ShaderPreviewBlendOp.Min => VK_BLEND_OP_MIN,
        ShaderPreviewBlendOp.Max => VK_BLEND_OP_MAX,
        _ => VK_BLEND_OP_ADD
    };

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_buffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        for (int i = 0; i < _boundVertexStreamCount; i++)
        {
            if (ReferenceEquals(_boundVertexStreams[i].Buffer, resource))
            {
                _boundVertexStreams[i] = default;
            }
        }
        if (ReferenceEquals(_boundIndexBuffer, resource))
        {
            _boundIndexBuffer = null;
            _boundIndexByteOffset = 0;
        }

        RetireBufferBackings(resource);
        _bindingGeneration++;
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_graphicsPipelines.Remove(handle.Id, out var gp))
        {
            return;
        }

        if (ReferenceEquals(_activeGraphicsPipeline, gp))
        {
            _activeGraphicsPipeline = null;
        }
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.GraphicsPipeline,
            LastUsedBatchSeq = _batchOpen ? _batchSeq : (_batchSeq > 0 ? _batchSeq - 1 : 0),
            GraphicsPipeline = gp
        });
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_computePipelines.Remove(handle.Id, out var cp))
        {
            return;
        }

        if (ReferenceEquals(_activeComputePipeline, cp))
        {
            _activeComputePipeline = null;
        }
        EnqueueDeferredDestroy(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.ComputePipeline,
            LastUsedBatchSeq = _batchOpen ? _batchSeq : (_batchSeq > 0 ? _batchSeq - 1 : 0),
            ComputePipeline = cp
        });
    }

    private void DetachTextureFromActiveState(VkTextureResource resource)
    {
        if (resource.HasPendingColorClear || resource.HasPendingDepthClear)
        {
            resource.HasPendingColorClear = false;
            resource.HasPendingDepthClear = false;
            _texturesWithPendingClear.Remove(resource);
        }

        // If this texture is attached to the currently open render pass, close it before retiring its framebuffers.
        if (_inRenderPass && resource.LastUsedInBatchSeq == _batchSeq)
        {
            EndActiveRenderPass();
        }

        ulong retireSeq = resource.LastUsedInBatchSeq;
        InvalidateCachedFramebuffersForView(resource.AttachmentView, retireSeq);
        if (resource.SampledView != resource.AttachmentView)
        {
            InvalidateCachedFramebuffersForView(resource.SampledView, retireSeq);
        }
        if (resource.SubresourceAttachmentViews != null)
        {
            foreach (ulong subView in resource.SubresourceAttachmentViews.Values)
            {
                InvalidateCachedFramebuffersForView(subView, retireSeq);
            }
        }
        InvalidatePersistentBindlessView(resource.SampledView);
        if (resource.AttachmentView != resource.SampledView)
        {
            InvalidatePersistentBindlessView(resource.AttachmentView);
        }
    }

    internal void DestroyExportedTextureDeferred(GpuTextureHandle handle, bool queuedFenceLessWait)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        DetachTextureFromActiveState(resource);
        if (queuedFenceLessWait)
        {
            // A fence-less semaphore wait was submitted after the last fenced batch; defer
            // destruction until the next fenced batch completes (or explicit Flush/Dispose).
            _deferredDestroyTextures.Add(resource);
        }
        else
        {
            EnqueueDeferredDestroy(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Texture,
                LastUsedBatchSeq = resource.LastUsedInBatchSeq,
                Texture = resource
            });
        }
        _bindingGeneration++;
        _bindlessBindingGeneration++;
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        DetachTextureFromActiveState(resource);
        ulong retireSeq = resource.LastUsedInBatchSeq;

        // For exported zero-copy images, wait for GPU completion before destroying external sync/memory objects.
        if (resource.ExportedImage != null)
        {
            FlushPendingCommands();
            _context.WaitAllInFlightSubmits();
            DestroyTextureResource(resource);
        }
        else
        {
            EnqueueDeferredDestroy(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Texture,
                LastUsedBatchSeq = retireSeq,
                Texture = resource
            });
        }
        _bindingGeneration++;
        _bindlessBindingGeneration++;
    }

    private void InvalidatePersistentBindlessView(ulong imageView)
    {
        if (imageView == 0) return;
        foreach (var gp in _graphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateImageView(imageView);
        }
        foreach (var cp in _computePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateImageView(imageView);
        }
    }

    private void InvalidatePersistentBindlessBuffer(ulong buffer)
    {
        if (buffer == 0) return;
        foreach (var gp in _graphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateBuffer(buffer);
        }
        foreach (var cp in _computePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateBuffer(buffer);
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_samplers.Remove(handle.Id, out var resource))
        {
            return;
        }

        foreach (var gp in _graphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateSampler(resource.Sampler);
        }
        foreach (var cp in _computePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateSampler(resource.Sampler);
        }
        if (resource.Sampler != 0)
        {
            EnqueueDeferredDestroy(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Sampler,
                LastUsedBatchSeq = _batchOpen ? _batchSeq : (_batchSeq > 0 ? _batchSeq - 1 : 0),
                Handle = resource.Sampler
            });
        }
        _bindingGeneration++;
    }

    private ulong GetOrCreateSubresourceAttachmentView(VkTextureResource tex, int arraySlice, int mipSlice)
    {
        if (arraySlice < 0 && mipSlice == 0)
        {
            return tex.AttachmentView;
        }
        if (mipSlice < 0 || mipSlice >= tex.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipSlice), mipSlice,
                $"Mip slice {mipSlice} is outside the texture mip range [0, {tex.Desc.MipLevels - 1}].");
        }
        if (arraySlice >= (int)tex.ArrayLayers)
        {
            throw new ArgumentOutOfRangeException(nameof(arraySlice), arraySlice,
                $"Array slice {arraySlice} is outside the texture array range [0, {tex.ArrayLayers - 1}].");
        }

        var key = (arraySlice, mipSlice);
        if (tex.SubresourceAttachmentViews != null && tex.SubresourceAttachmentViews.TryGetValue(key, out ulong cached))
        {
            return cached;
        }

        var identity = new VkComponentMapping
        {
            R = VK_COMPONENT_SWIZZLE_IDENTITY,
            G = VK_COMPONENT_SWIZZLE_IDENTITY,
            B = VK_COMPONENT_SWIZZLE_IDENTITY,
            A = VK_COMPONENT_SWIZZLE_IDENTITY
        };
        uint baseLayer = arraySlice >= 0 ? (uint)arraySlice : 0u;
        uint layerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers;
        uint viewType = layerCount > 1 ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D;
        ulong view = CreateImageViewInternal(tex.Image, viewType, tex.Format.VkFormat, identity, tex.Format.AspectMask,
            (uint)mipSlice, 1u, baseLayer, layerCount);
        tex.SubresourceAttachmentViews ??= new Dictionary<(int ArraySlice, int MipSlice), ulong>();
        tex.SubresourceAttachmentViews[key] = view;
        return view;
    }

    private void DestroyTextureResource(VkTextureResource tex)
    {
        if (tex.SingleMipViews != null)
        {
            foreach (ulong mipView in tex.SingleMipViews.Values)
            {
                if (mipView != 0)
                {
                    _dev.DestroyImageView(_context.Device, mipView, null);
                }
            }
            tex.SingleMipViews.Clear();
        }
        if (tex.SubresourceAttachmentViews != null)
        {
            foreach (ulong subView in tex.SubresourceAttachmentViews.Values)
            {
                if (subView != 0)
                {
                    _dev.DestroyImageView(_context.Device, subView, null);
                }
            }
            tex.SubresourceAttachmentViews.Clear();
        }
        if (tex.AttachmentView != 0 && tex.AttachmentView != tex.SampledView)
        {
            _dev.DestroyImageView(_context.Device, tex.AttachmentView, null);
        }
        if (tex.SampledView != 0)
        {
            _dev.DestroyImageView(_context.Device, tex.SampledView, null);
        }
        tex.ExportedImage?.DestroySyncObjects(_context);
        if (tex.Image != 0)
        {
            _dev.DestroyImage(_context.Device, tex.Image, null);
        }
        if (tex.ExportedImage != null)
        {
            if (tex.Allocation.Memory != 0)
            {
                _dev.FreeMemory(_context.Device, tex.Allocation.Memory, null);
            }
        }
        else if (tex.Allocation.IsValid)
        {
            _context.FreeSuballocation(tex.Allocation);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            using (_context.EnterScope())
            {
                if (_batchOpen)
                {
                    EndActiveRenderPass();
                    _ = _dev.EndCommandBuffer(_batchCmd);
                    _batchOpen = false;
                    _batchCmd = 0;
                }
                _context.WaitAllInFlightSubmits();
                _ = _dev.DeviceWaitIdle(_context.Device);
                WaitForCompute();
                _computeLane?.Dispose();
                ReleaseReadback();
                foreach (var slot in _asyncReadbacks) ReleaseReadbackSlot(slot);
                foreach (var recorders in _recordersBySlot)
                    if (recorders != null)
                        foreach (var recorder in recorders) recorder.Dispose();

                DrainDeferredDestroys(forceAll: true);
                _texturesWithPendingClear.Clear();

                for (int s = 0; s < _uploadRingsBySlot.Length; s++)
                {
                    var ring = _uploadRingsBySlot[s];
                    for (int c = 0; c < ring.Chunks.Count; c++)
                    {
                        var chunk = ring.Chunks[c];
                        if (chunk.Buffer != 0) _dev.DestroyBuffer(_context.Device, chunk.Buffer, null);
                        if (chunk.Allocation.IsValid) _context.FreeSuballocation(chunk.Allocation);
                    }
                    ring.Chunks.Clear();
                }

                foreach (ulong fb in _framebufferCache.Values)
                {
                    if (fb != 0) _dev.DestroyFramebuffer(_context.Device, fb, null);
                }
                _framebufferCache.Clear();

                foreach (var dt in _deferredDestroyTextures) DestroyTextureResource(dt);
                _deferredDestroyTextures.Clear();

                foreach (var gp in _graphicsPipelines.Values)
                {
                    DestroyGraphicsPipelineResources(gp);
                }

                foreach (var cp in _computePipelines.Values)
                {
                    DestroyComputePipelineResources(cp);
                }

                foreach (ulong rp in _renderPasses.Values)
                {
                    if (rp != 0) _dev.DestroyRenderPass(_context.Device, rp, null);
                }

                foreach (var s in _samplers.Values)
                {
                    if (s.Sampler != 0) _dev.DestroySampler(_context.Device, s.Sampler, null);
                }
                if (_defaultSampler != 0) _dev.DestroySampler(_context.Device, _defaultSampler, null);

                foreach (var tex in _textures.Values) DestroyTextureResource(tex);
                foreach (var dummy in _dummyTextures.Values) DestroyTextureResource(dummy);
                if (_dummyStorageTexture != null) DestroyTextureResource(_dummyStorageTexture);

                foreach (var args in _indirectBuffers.Values)
                {
                    args.MappedPtr = null;
                    if (args.Buffer != 0) _dev.DestroyBuffer(_context.Device, args.Buffer, null);
                    if (args.Allocation.IsValid) _context.FreeSuballocation(args.Allocation);
                }
                _indirectBuffers.Clear();
                foreach (var b in _buffers.Values)
                {
                    if (b.BackingRing != null)
                    {
                        for (int i = 0; i < b.BackingRing.Count; i++)
                        {
                            var slice = b.BackingRing[i];
                            if (slice.Buffer != 0) _dev.DestroyBuffer(_context.Device, slice.Buffer, null);
                            if (slice.Allocation.IsValid) _context.FreeSuballocation(slice.Allocation);
                        }
                        b.BackingRing.Clear();
                    }
                    else
                    {
                        if (b.Buffer != 0) _dev.DestroyBuffer(_context.Device, b.Buffer, null);
                        if (b.Allocation.IsValid) _context.FreeSuballocation(b.Allocation);
                    }
                    b.MappedPtr = null;
                }
                foreach (var cb in _computeBuffers.Values)
                {
                    cb.MappedPtr = null;
                    if (cb.Buffer != 0) _dev.DestroyBuffer(_context.Device, cb.Buffer, null);
                    if (cb.Allocation.IsValid) _context.FreeSuballocation(cb.Allocation);
                }
                foreach (var ab in _appendBuffers.Values)
                {
                    if (ab.CounterBuffer != 0) _dev.DestroyBuffer(_context.Device, ab.CounterBuffer, null);
                    if (ab.CounterAllocation.IsValid) _context.FreeSuballocation(ab.CounterAllocation);
                    if (ab.DataBuffer != 0) _dev.DestroyBuffer(_context.Device, ab.DataBuffer, null);
                    if (ab.DataAllocation.IsValid) _context.FreeSuballocation(ab.DataAllocation);
                }
                if (_dummyBuffer != 0) _dev.DestroyBuffer(_context.Device, _dummyBuffer, null);
                if (_dummyBufferAlloc.IsValid) _context.FreeSuballocation(_dummyBufferAlloc);
            }
        }
        finally
        {
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _renderPasses.Clear();
            _samplers.Clear();
            _textures.Clear();
            _dummyTextures.Clear();
            _dummyStorageTexture = null;
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _context.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Resource Lookup Helpers & Internal Models
    // -------------------------------------------------------------------------

    private VkBufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan buffer handle {handle.Id}.");

    private VkComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute buffer handle {handle.Id}.");

    private VkAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan append buffer handle {handle.Id}.");

    private VkTextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan texture handle {handle.Id}.");

    private VkSamplerResource GetSampler(GpuSamplerHandle handle) =>
        _samplers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan sampler handle {handle.Id}.");

    private VkGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan graphics pipeline handle {handle.Id}.");

    private VkComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle) =>
        _computePipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute pipeline handle {handle.Id}.");

    private enum CpuUploadTransform
    {
        None,
        DecodeBcToBgra8,
        ExpandB5G6R5,
        ExpandB4G4R4A4
    }

    private enum VertexComponentKind
    {
        Float,
        SInt32,
        UInt32
    }

    private readonly record struct ResolvedVkFormat(
        uint VkFormat,
        uint AspectMask,
        bool IsDepth,
        bool HasStencil,
        bool IsCompressed,
        CpuUploadTransform UploadTransform);

    private readonly record struct BoundStructuredSource(
        GpuBufferHandle Buffer,
        GpuComputeBufferHandle ComputeBuffer,
        GpuAppendBufferHandle AppendBuffer,
        GpuIndirectBufferHandle IndirectBuffer = default)
    {
        internal static BoundStructuredSource FromBuffer(GpuBufferHandle handle) => new(handle, default, default);
        internal static BoundStructuredSource FromComputeBuffer(GpuComputeBufferHandle handle) => new(default, handle, default);
        internal static BoundStructuredSource FromAppendBuffer(GpuAppendBufferHandle handle) => new(default, default, handle);
        internal static BoundStructuredSource FromIndirectBuffer(GpuIndirectBufferHandle handle) => new(default, default, default, handle);
    }

    private readonly record struct SpirVEntryPoint(uint ExecutionModel, string Name);

    private readonly record struct SpirVVertexInput(int Location, string Name, int ComponentCount, VertexComponentKind ComponentKind);

    private readonly record struct SpirVDescriptorBinding(
        int Set,
        int Binding,
        uint DescriptorType,
        int DescriptorCount,
        ShaderPreviewTextureDimension TextureDimension,
        string Name,
        bool IsRuntimeArray = false);

    private sealed record SpirVReflection(
        IReadOnlyList<SpirVEntryPoint> EntryPoints,
        IReadOnlyList<SpirVVertexInput> VertexInputs,
        IReadOnlyList<SpirVDescriptorBinding> DescriptorBindings,
        int OutputVertices,
        IReadOnlyList<PreviewSpecializationConstantMetadata> SpecializationConstants);

    private sealed record CompiledSpirVStage(
        ShaderPreviewProgramKind ProgramKind,
        uint VkStageBit,
        ulong Module,
        string EntryPoint,
        SpirVReflection Reflection,
        ShaderPreviewStage? LegacyStage,
        bool Translated,
        bool FromDxbc,
        VulkanPackedSpecialization Specialization);

    private sealed class MergedDescriptorBindingBuilder(
        int set,
        int binding,
        uint descriptorType,
        int descriptorCount,
        ShaderPreviewTextureDimension textureDimension,
        int associatedSamplerSlot)
    {
        public int Set { get; } = set;
        public int Binding { get; } = binding;
        public uint DescriptorType { get; } = descriptorType;
        public int SourceSlot { get; set; }
        public bool Strict { get; set; }
        public bool IsRuntimeArray { get; set; }
        public bool FromDxbc { get; set; }
        public bool IsDxbcUav { get; set; }
        public int DescriptorCount { get; set; } = descriptorCount;
        public uint StageFlags { get; set; }
        public ShaderPreviewTextureDimension TextureDimension { get; } = textureDimension;
        public List<ShaderPreviewProgramKind> Stages { get; } = new();
        public int AssociatedSamplerSlot { get; set; } = associatedSamplerSlot;
    }

    private sealed record MergedDescriptorBinding(
        int Set,
        int Binding,
        uint DescriptorType,
        int DescriptorCount,
        uint StageFlags,
        ShaderPreviewTextureDimension TextureDimension,
        ShaderPreviewProgramKind[] Stages,
        int AssociatedSamplerSlot,
        bool IsRuntimeArray,
        bool Strict,
        int SourceSlot,
        bool FromDxbc = false,
        bool IsDxbcUav = false);

    private sealed record MergedDescriptorSet(int SetIndex, MergedDescriptorBinding[] Bindings);

    private readonly record struct BatchDescriptorKey(ulong SetLayout, ulong SignatureHash, int ElementCount);

    private readonly record struct PersistentDescriptorSlot(bool Valid, bool IsBuffer, ulong HandleA, ulong HandleB, ulong Extra);

    private sealed class PersistentBindlessSet(ulong pool, ulong set, int slotCount, bool usesUpdateAfterBind, bool hasBuffers)
    {
        public ulong Pool { get; } = pool;
        public ulong Set { get; } = set;
        public bool UsesUpdateAfterBind { get; } = usesUpdateAfterBind;
        public bool HasBuffers { get; } = hasBuffers;
        public PersistentDescriptorSlot[] Slots { get; } = new PersistentDescriptorSlot[slotCount];
        public ulong LastUsedInBatchSeq { get; set; }
        public ulong ValidatedGeneration { get; set; }
        public List<VkTextureResource> CachedSampledTextures { get; } = new();
        public List<VkTextureResource> CachedStorageTextures { get; } = new();

        public void InvalidateImageView(ulong imageView)
        {
            bool changed = false;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Valid && !Slots[i].IsBuffer && Slots[i].HandleA == imageView)
                {
                    Slots[i] = default;
                    changed = true;
                }
            }
            if (changed)
            {
                ValidatedGeneration = 0;
                CachedSampledTextures.Clear();
                CachedStorageTextures.Clear();
            }
        }

        public void InvalidateBuffer(ulong buffer)
        {
            bool changed = false;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Valid && Slots[i].IsBuffer && Slots[i].HandleA == buffer)
                {
                    Slots[i] = default;
                    changed = true;
                }
            }
            if (changed)
            {
                ValidatedGeneration = 0;
                CachedSampledTextures.Clear();
                CachedStorageTextures.Clear();
            }
        }

        public void InvalidateSampler(ulong sampler)
        {
            bool changed = false;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Valid && !Slots[i].IsBuffer && Slots[i].HandleB == sampler)
                {
                    Slots[i] = default;
                    changed = true;
                }
            }
            if (changed)
            {
                ValidatedGeneration = 0;
                CachedSampledTextures.Clear();
                CachedStorageTextures.Clear();
            }
        }
    }

    private readonly record struct RenderPassKey(
        uint Color0, uint Color1, uint Color2, uint Color3,
        uint Color4, uint Color5, uint Color6, uint Color7,
        int ColorCount,
        uint DepthFormat,
        uint SampleBits,
        bool ClearColorOnLoad,
        bool ClearDepthOnLoad)
    {
        public static RenderPassKey Create(ReadOnlySpan<uint> colorFormats, uint depthFormat, uint sampleBits, bool clearColorOnLoad, bool clearDepthOnLoad) => new(
            colorFormats.Length > 0 ? colorFormats[0] : 0u,
            colorFormats.Length > 1 ? colorFormats[1] : 0u,
            colorFormats.Length > 2 ? colorFormats[2] : 0u,
            colorFormats.Length > 3 ? colorFormats[3] : 0u,
            colorFormats.Length > 4 ? colorFormats[4] : 0u,
            colorFormats.Length > 5 ? colorFormats[5] : 0u,
            colorFormats.Length > 6 ? colorFormats[6] : 0u,
            colorFormats.Length > 7 ? colorFormats[7] : 0u,
            colorFormats.Length,
            depthFormat,
            sampleBits,
            clearColorOnLoad,
            clearDepthOnLoad);

        public uint GetColorFormat(int index) => index switch
        {
            0 => Color0, 1 => Color1, 2 => Color2, 3 => Color3,
            4 => Color4, 5 => Color5, 6 => Color6, 7 => Color7,
            _ => 0u
        };
    }

    private readonly record struct FramebufferKey(
        ulong RenderPass,
        ulong Att0, ulong Att1, ulong Att2, ulong Att3,
        ulong Att4, ulong Att5, ulong Att6, ulong Att7, ulong Att8,
        int AttachmentCount,
        uint Width,
        uint Height,
        uint Layers)
    {
        public static FramebufferKey Create(ulong renderPass, ReadOnlySpan<ulong> attachments, uint width, uint height, uint layers) => new(
            renderPass,
            attachments.Length > 0 ? attachments[0] : 0UL,
            attachments.Length > 1 ? attachments[1] : 0UL,
            attachments.Length > 2 ? attachments[2] : 0UL,
            attachments.Length > 3 ? attachments[3] : 0UL,
            attachments.Length > 4 ? attachments[4] : 0UL,
            attachments.Length > 5 ? attachments[5] : 0UL,
            attachments.Length > 6 ? attachments[6] : 0UL,
            attachments.Length > 7 ? attachments[7] : 0UL,
            attachments.Length > 8 ? attachments[8] : 0UL,
            attachments.Length,
            width,
            height,
            layers);

        public bool ReferencesView(ulong view) =>
            (AttachmentCount > 0 && Att0 == view) || (AttachmentCount > 1 && Att1 == view) ||
            (AttachmentCount > 2 && Att2 == view) || (AttachmentCount > 3 && Att3 == view) ||
            (AttachmentCount > 4 && Att4 == view) || (AttachmentCount > 5 && Att5 == view) ||
            (AttachmentCount > 6 && Att6 == view) || (AttachmentCount > 7 && Att7 == view) ||
            (AttachmentCount > 8 && Att8 == view);
    }

    private readonly record struct GraphicsPipelineVariantKey(
        RenderPassKey RenderPassKey,
        PreviewPrimitiveTopology Topology,
        ulong SpecializationHash,
        string SpecializationKey);

    private sealed class BufferBackingSlice(ulong buffer, VulkanMemoryAllocation allocation, ulong allocatedSize)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public ulong AllocatedSize { get; } = allocatedSize;
        public void* MappedPtr => Allocation.MappedPtr;
        public ulong LastUsedInBatchSeq { get; set; }
    }

    private sealed class VkBufferResource(ulong buffer, VulkanMemoryAllocation allocation, PreviewBufferKind kind, int byteSize, ulong allocatedSize, int structureStride, bool mutable, uint usage)
    {
        public ulong Buffer { get; set; } = buffer;
        public VulkanMemoryAllocation Allocation { get; set; } = allocation;
        public void* MappedPtr { get; set; } = allocation.MappedPtr;
        public PreviewBufferKind Kind { get; } = kind;
        public int ByteSize { get; set; } = byteSize;
        public ulong AllocatedSize { get; set; } = allocatedSize;
        public int StructureStride { get; } = structureStride;
        public bool Mutable { get; } = mutable;
        public uint Usage { get; } = usage;
        public ulong LastUsedInBatchSeq { get; set; }
        public List<BufferBackingSlice>? BackingRing { get; set; }
        public int ActiveBackingIndex { get; set; }
        public int RingActiveSlot { get; set; } = -1;
        public ulong RingActiveBuffer { get; set; }
        public ulong RingActiveOffset { get; set; }
        public void* RingMappedPtr { get; set; }
        public int RingDataBytes { get; set; }
    }

    private sealed class VkComputeBufferResource(ulong buffer, VulkanMemoryAllocation allocation, int elementCount, int elementStride, int byteSize)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public void* MappedPtr { get; set; } = allocation.MappedPtr;
        public int ElementCount { get; } = elementCount;
        public int ElementStride { get; } = elementStride;
        public int ByteSize { get; } = byteSize;
        public ulong LastUsedInBatchSeq { get; set; }
    }

    private sealed class VkAppendBufferResource(ulong dataBuffer, VulkanMemoryAllocation dataAllocation, ulong counterBuffer, VulkanMemoryAllocation counterAllocation, int capacity, int elementStride)
    {
        public ulong DataBuffer { get; } = dataBuffer;
        public VulkanMemoryAllocation DataAllocation { get; } = dataAllocation;
        public ulong CounterBuffer { get; } = counterBuffer;
        public VulkanMemoryAllocation CounterAllocation { get; } = counterAllocation;
        public int Capacity { get; } = capacity;
        public int ElementStride { get; } = elementStride;
        public ulong LastUsedInBatchSeq { get; set; }
    }

    private sealed class VkTextureResource(
        ulong image,
        VulkanMemoryAllocation allocation,
        ulong sampledView,
        ulong attachmentView,
        PreviewTextureDesc desc,
        ResolvedVkFormat format,
        uint arrayLayers,
        uint depth,
        uint sampleCountBits,
        uint usage,
        VulkanExportedImageResource? exportedImage = null)
    {
        public ulong Image { get; } = image;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public ulong SampledView { get; } = sampledView;
        public ulong AttachmentView { get; } = attachmentView;
        public PreviewTextureDesc Desc { get; } = desc;
        public ResolvedVkFormat Format { get; } = format;
        public uint ArrayLayers { get; } = arrayLayers;
        public uint Depth { get; } = depth;
        public uint SampleCountBits { get; } = sampleCountBits;
        public uint Usage { get; } = usage;
        public VulkanExportedImageResource? ExportedImage { get; } = exportedImage;
        public uint CurrentLayout { get; set; } = VK_IMAGE_LAYOUT_UNDEFINED;
        public ulong LastUsedInBatchSeq { get; set; }
        public bool HasPendingColorClear { get; set; }
        public NumericsVector4 PendingColorClearValue { get; set; }
        public bool HasPendingDepthClear { get; set; }
        public float PendingDepthClearValue { get; set; }
        public bool PendingDepthClearStencil { get; set; }
        public Dictionary<(int ArraySlice, int MipSlice), ulong>? SubresourceAttachmentViews { get; set; }
        public Dictionary<int, ulong>? SingleMipViews { get; set; }
    }

    private sealed record VkSamplerResource(ulong Sampler, PreviewSamplerDesc Desc);

    private readonly record struct BoundVertexStream(VkBufferResource? Buffer, int Stride, int Offset);
    private readonly record struct BoundConstantBuffer(GpuBufferHandle Handle, int ByteOffset, int ByteSize);

    private sealed class VkGraphicsPipelineResource(
        PreviewGraphicsPipelineDesc desc,
        IReadOnlyList<CompiledSpirVStage> stages,
        IReadOnlyList<MergedDescriptorSet> descriptorSets,
        ulong[] setLayouts,
        ulong pipelineLayout,
        MergedDescriptorSet?[] setsByIndex,
        int[] entriesPerSet,
        VulkanDescriptorCounts[] requiredCountsPerSet,
        bool[] setUsesUpdateAfterBind,
        bool[] setHasRuntimeArray,
        VkVertexInputBindingDescription[] vertexBindings,
        VkVertexInputAttributeDescription[] vertexAttributes,
        int patchControlPoints)
    {
        public PreviewGraphicsPipelineDesc Desc { get; } = desc;
        public IReadOnlyList<CompiledSpirVStage> Stages { get; } = stages;
        public IReadOnlyList<MergedDescriptorSet> DescriptorSets { get; } = descriptorSets;
        public ulong[] SetLayouts { get; } = setLayouts;
        public ulong PipelineLayout { get; } = pipelineLayout;
        public MergedDescriptorSet?[] SetsByIndex { get; } = setsByIndex;
        public int[] EntriesPerSet { get; } = entriesPerSet;
        public VulkanDescriptorCounts[] RequiredCountsPerSet { get; } = requiredCountsPerSet;
        public bool[] SetUsesUpdateAfterBind { get; } = setUsesUpdateAfterBind;
        public bool[] SetHasRuntimeArray { get; } = setHasRuntimeArray;
        public PersistentBindlessSet?[] PersistentBindlessSets { get; } = new PersistentBindlessSet?[VulkanContext.CommandRingSlots * setLayouts.Length];
        public VkVertexInputBindingDescription[] VertexBindings { get; } = vertexBindings;
        public VkVertexInputAttributeDescription[] VertexAttributes { get; } = vertexAttributes;
        public int PatchControlPoints { get; } = patchControlPoints;
        public Dictionary<GraphicsPipelineVariantKey, ulong> CompiledVariants { get; } = new();
    }

    private sealed class VkComputePipelineResource(
        PreviewComputePipelineDesc desc,
        CompiledSpirVStage stage,
        IReadOnlyList<MergedDescriptorSet> descriptorSets,
        ulong[] setLayouts,
        ulong pipelineLayout,
        MergedDescriptorSet?[] setsByIndex,
        int[] entriesPerSet,
        VulkanDescriptorCounts[] requiredCountsPerSet,
        bool[] setUsesUpdateAfterBind,
        bool[] setHasRuntimeArray,
        ulong pipeline)
    {
        public PreviewComputePipelineDesc Desc { get; } = desc;
        public CompiledSpirVStage Stage { get; } = stage;
        public IReadOnlyList<MergedDescriptorSet> DescriptorSets { get; } = descriptorSets;
        public ulong[] SetLayouts { get; } = setLayouts;
        public ulong PipelineLayout { get; } = pipelineLayout;
        public MergedDescriptorSet?[] SetsByIndex { get; } = setsByIndex;
        public int[] EntriesPerSet { get; } = entriesPerSet;
        public VulkanDescriptorCounts[] RequiredCountsPerSet { get; } = requiredCountsPerSet;
        public bool[] SetUsesUpdateAfterBind { get; } = setUsesUpdateAfterBind;
        public bool[] SetHasRuntimeArray { get; } = setHasRuntimeArray;
        public PersistentBindlessSet?[] PersistentBindlessSets { get; } = new PersistentBindlessSet?[VulkanContext.CommandRingSlots * setLayouts.Length];
        public ulong Pipeline { get; } = pipeline;
    }
}
