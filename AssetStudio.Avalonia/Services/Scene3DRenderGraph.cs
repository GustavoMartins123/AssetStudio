#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct RenderGraphTextureDesc(
    int Width,
    int Height,
    PreviewTextureFormat Format,
    PreviewTextureUsage Usage,
    int MipLevels = 1,
    int ArraySize = 1,
    ShaderPreviewTextureDimension Dimension = ShaderPreviewTextureDimension.Texture2D,
    int Depth = 1,
    int SampleCount = 1,
    bool IncludeStencil = false)
{
    public PreviewTextureDesc ToPreviewDesc() => new(
        Width: Math.Max(1, Width),
        Height: Math.Max(1, Height),
        Format: Format,
        Usage: Usage,
        MipLevels: Math.Max(1, MipLevels),
        ArraySize: Math.Max(1, ArraySize),
        Dimension: Dimension,
        Depth: Math.Max(1, Depth),
        SampleCount: Math.Max(1, SampleCount),
        IncludeStencil: IncludeStencil);

    public long EstimateBytes() =>
        PreviewMemoryMetrics.EstimateTextureBytes(ToPreviewDesc());
}

internal enum Scene3DRenderGraphPassKind : byte
{
    Graphics = 0,
    Compute = 1,
    Transfer = 2
}

[Flags]
internal enum Scene3DRenderGraphAccess : ushort
{
    None = 0,
    Read = 1 << 0,
    Write = 1 << 1,
    ReadWrite = Read | Write,
    IndirectArgs = 1 << 2,
    CopySource = 1 << 3,
    CopyDestination = 1 << 4,
    VertexInput = 1 << 5,
    ColorAttachment = 1 << 6,
    DepthAttachment = 1 << 7
}

internal static class Scene3DRenderGraphAccessExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWrite(this Scene3DRenderGraphAccess access) =>
        (access & (Scene3DRenderGraphAccess.Write
                   | Scene3DRenderGraphAccess.CopyDestination
                   | Scene3DRenderGraphAccess.ColorAttachment
                   | Scene3DRenderGraphAccess.DepthAttachment)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsRead(this Scene3DRenderGraphAccess access) =>
        (access & (Scene3DRenderGraphAccess.Read
                   | Scene3DRenderGraphAccess.IndirectArgs
                   | Scene3DRenderGraphAccess.CopySource
                   | Scene3DRenderGraphAccess.VertexInput)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsUnorderedAccess(this Scene3DRenderGraphAccess access, Scene3DRenderGraphPassKind passKind) =>
        (access & Scene3DRenderGraphAccess.Write) != 0
        && (access & (Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.DepthAttachment | Scene3DRenderGraphAccess.CopyDestination)) == 0
        && passKind != Scene3DRenderGraphPassKind.Transfer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsShaderResourceRead(this Scene3DRenderGraphAccess access, Scene3DRenderGraphPassKind passKind) =>
        (access & Scene3DRenderGraphAccess.Read) != 0
        && (access & Scene3DRenderGraphAccess.Write) == 0
        && (access & (Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.DepthAttachment | Scene3DRenderGraphAccess.CopySource | Scene3DRenderGraphAccess.CopyDestination)) == 0
        && passKind != Scene3DRenderGraphPassKind.Transfer;
}

internal enum Scene3DGraphBufferKind : byte
{
    ComputeStructured = 0,
    IndirectArgs = 1,
    VertexOrStructured = 2,
    AppendConsume = 3
}

internal readonly record struct RenderGraphBufferDesc(
    int ElementCount,
    int ElementStride,
    Scene3DGraphBufferKind Kind = Scene3DGraphBufferKind.ComputeStructured,
    bool HasCounter = false)
{
    public long EstimateBytes() => Math.Max(1L, (long)Math.Max(1, ElementCount) * Math.Max(1, ElementStride));
}

internal readonly record struct RenderGraphResourceHandle(int Index)
{
    public bool IsValid => Index >= 0;
    public static RenderGraphResourceHandle Invalid => new(-1);
}

internal readonly record struct Scene3DGraphBufferHandle(int Index)
{
    public bool IsValid => Index >= 0;
    public static Scene3DGraphBufferHandle Invalid => new(-1);
}

internal readonly record struct Scene3DGraphResourceAccess(
    bool IsBuffer,
    int ResourceIndex,
    Scene3DRenderGraphAccess Access,
    int MipLevel = -1,
    int BindingSlot = -1)
{
    public static Scene3DGraphResourceAccess FromTexture(
        RenderGraphResourceHandle handle,
        Scene3DRenderGraphAccess access,
        int mipLevel = -1,
        int bindingSlot = -1) =>
        new(IsBuffer: false, handle.Index, access, mipLevel, bindingSlot);

    public static Scene3DGraphResourceAccess FromBuffer(
        Scene3DGraphBufferHandle handle,
        Scene3DRenderGraphAccess access,
        int bindingSlot = -1) =>
        new(IsBuffer: true, handle.Index, access, MipLevel: -1, bindingSlot);
}

internal enum Scene3DGraphBarrierHazardKind : byte
{
    None = 0,
    ReadAfterWrite = 1,
    WriteAfterWrite = 2,
    WriteAfterRead = 3,
    LayoutTransition = 4,
    QueueOwnershipRelease = 5,
    QueueOwnershipAcquire = 6
}

internal readonly record struct Scene3DGraphBarrier(
    int ProducerPassIndex,
    int ConsumerPassIndex,
    bool IsBuffer,
    int ResourceIndex,
    int MipLevel,
    Scene3DRenderGraphPassKind ProducerPassKind,
    Scene3DRenderGraphPassKind ConsumerPassKind,
    Scene3DRenderGraphAccess PreviousAccess,
    Scene3DRenderGraphAccess NextAccess,
    Scene3DGraphBarrierHazardKind HazardKind,
    bool RequiresD3D11UavUnbind,
    bool RequiresD3D11SrvUnbind,
    int PreviousBindingSlot,
    uint VkSrcStageMask,
    uint VkDstStageMask,
    uint VkSrcAccessMask,
    uint VkDstAccessMask,
    uint VkOldLayout,
    uint VkNewLayout,
    uint VkSrcQueueFamily,
    uint VkDstQueueFamily,
    bool IsCrossQueueHandoff,
    bool IsExecutionOnly)
{
    public GpuBarrierTransition ToGpuTransition() => new(
        IsBuffer: IsBuffer,
        LogicalResourceIndex: ResourceIndex,
        MipLevel: MipLevel,
        SrcStageMask: VkSrcStageMask,
        DstStageMask: VkDstStageMask,
        SrcAccessMask: VkSrcAccessMask,
        DstAccessMask: VkDstAccessMask,
        OldLayout: VkOldLayout,
        NewLayout: VkNewLayout,
        SrcQueueFamilyIndex: VkSrcQueueFamily,
        DstQueueFamilyIndex: VkDstQueueFamily,
        RequiresD3D11UavUnbind: RequiresD3D11UavUnbind,
        RequiresD3D11SrvUnbind: RequiresD3D11SrvUnbind,
        IsExecutionOnly: IsExecutionOnly);
}

internal enum Scene3DGraphSyncPointKind : byte
{
    GraphicsToAsyncComputeFence = 0,
    AsyncComputeToGraphicsFence = 1
}

internal readonly record struct Scene3DGraphQueueSyncPoint(
    int SignalPassIndex,
    int WaitPassIndex,
    Scene3DGraphSyncPointKind Kind,
    uint SignalQueueFamily,
    uint WaitQueueFamily,
    int SemaphoreId);

internal readonly record struct Scene3DGraphPassInfo(
    int PassIndex,
    string Name,
    Scene3DRenderGraphPassKind Kind,
    bool EnableAsyncComputeRequested,
    bool RunsOnAsyncComputeQueue,
    uint QueueFamilyIndex,
    bool AllowPassCulling,
    bool IsCulled,
    int BarrierStart,
    int BarrierCount);

internal readonly record struct RenderGraphFrameMetrics(
    int PassCount,
    int LogicalTransientResourceCount,
    int PhysicalTransientPoolCount,
    int PhysicalTargetsUsedThisFrame,
    int AliasedResourceReuseCount,
    int EliminatedCopyCount,
    long ActiveTransientVramBytes,
    long NaiveDedicatedVramBytes,
    long SavedVramBytes,
    int PersistentHistoryTargetCount,
    long PersistentHistoryVramBytes,
    int ComputePassCount = 0,
    int AsyncComputePassCount = 0,
    int TransferPassCount = 0,
    int CulledPassCount = 0,
    int EmittedBarrierCount = 0,
    int EliminatedRedundantBarrierCount = 0,
    int D3D11UavUnbindCount = 0,
    int D3D11SrvUnbindCount = 0,
    int CrossQueueSyncCount = 0,
    int QfotTransitionCount = 0,
    int AsyncLifetimeExtensionCount = 0,
    int LogicalTransientBufferCount = 0,
    int PhysicalBuffersUsedThisFrame = 0,
    int AliasedBufferReuseCount = 0,
    long ActiveTransientBufferBytes = 0,
    long NaiveDedicatedBufferBytes = 0,
    long SavedBufferBytes = 0);

internal readonly struct RenderGraphExecutionContext
{
    private readonly Scene3DRenderGraph _graph;

    internal RenderGraphExecutionContext(Scene3DRenderGraph graph, int passIndex)
    {
        _graph = graph;
        PassIndex = passIndex;
    }

    public int PassIndex { get; }
    public IShaderPreviewDevice Device => _graph.Device;
    public bool IsAsyncComputePass => _graph.IsPassRunningOnAsyncCompute(PassIndex);
    public uint QueueFamilyIndex => _graph.GetPassQueueFamily(PassIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuTextureHandle GetTexture(RenderGraphResourceHandle handle) => _graph.ResolveTexture(handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuComputeBufferHandle GetComputeBuffer(Scene3DGraphBufferHandle handle) => _graph.ResolveComputeBuffer(handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuIndirectBufferHandle GetIndirectBuffer(Scene3DGraphBufferHandle handle) => _graph.ResolveIndirectBuffer(handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuBufferHandle GetGpuBuffer(Scene3DGraphBufferHandle handle) => _graph.ResolveGpuBuffer(handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuAppendBufferHandle GetAppendBuffer(Scene3DGraphBufferHandle handle) => _graph.ResolveAppendBuffer(handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Scene3DGraphBarrier> GetPassBarriers() => _graph.GetPassBarriers(PassIndex);
}

internal sealed class Scene3DRenderGraph : IDisposable
{
    internal enum ResourceKind : byte
    {
        Imported = 0,
        Transient = 1,
        Persistent = 2
    }

    internal struct LogicalResource
    {
        public string Name;
        public ResourceKind Kind;
        public RenderGraphTextureDesc Desc;
        public GpuMemoryCategory Category;
        public GpuTextureHandle ExternalHandle;
        public int PhysicalPoolIndex;
        public int FirstPass;
        public int LastPass;
        public int EffectiveFirstPass;
        public int EffectiveLastPass;
        public int SubresourceStateStart;
        public int SubresourceStateCount;
        public bool IsLive;
    }

    internal struct LogicalBufferResource
    {
        public string Name;
        public ResourceKind Kind;
        public RenderGraphBufferDesc Desc;
        public GpuMemoryCategory Category;
        public GpuComputeBufferHandle ExternalComputeHandle;
        public GpuIndirectBufferHandle ExternalIndirectHandle;
        public GpuBufferHandle ExternalGpuBufferHandle;
        public GpuAppendBufferHandle ExternalAppendHandle;
        public int PhysicalPoolIndex;
        public int FirstPass;
        public int LastPass;
        public int EffectiveFirstPass;
        public int EffectiveLastPass;
        public bool IsLive;
    }

    internal struct PassRecord
    {
        public string Name;
        public Scene3DRenderGraphPassKind Kind;
        public bool EnableAsyncCompute;
        public bool AllowPassCulling;
        public bool IsLive;
        public bool RunsOnAsyncComputeQueue;
        public uint QueueFamilyIndex;
        public int AccessStart;
        public int AccessCount;
        public int BarrierStart;
        public int BarrierCount;
        public int AsyncForkPass;
        public int AsyncJoinPass;
        public Action<RenderGraphExecutionContext, object?>? Execute;
        public object? State;
    }

    internal struct TrackedResourceState
    {
        public int LastPassIndex;
        public Scene3DRenderGraphPassKind LastPassKind;
        public Scene3DRenderGraphAccess LastAccess;
        public uint LastQueueFamily;
        public uint CurrentLayout;
        public int LastBindingSlot;
        public bool HasBeenAccessed;
    }

    private readonly IShaderPreviewDevice _device;
    private readonly List<LogicalResource> _logicalResources = new(32);
    private readonly List<LogicalBufferResource> _logicalBuffers = new(32);
    private readonly List<PassRecord> _passes = new(16);
    private readonly List<Scene3DGraphResourceAccess> _passAccesses = new(64);
    private readonly List<Scene3DGraphBarrier> _compiledBarriers = new(64);
    private readonly List<Scene3DGraphQueueSyncPoint> _compiledSyncPoints = new(16);
    private readonly List<TrackedResourceState> _textureSubresourceStates = new(64);
    private readonly List<TrackedResourceState> _bufferStates = new(32);
    private readonly List<GpuBarrierTransition> _barrierDispatchScratch = new(16);
    private readonly List<D3D12PreviewDevice.D3D12TransientAliasingPlacement> _d3d12AliasingPlacements = [];
    private readonly Dictionary<int, int> _d3d12AliasedTextureHandles = [];
    private readonly Dictionary<int, int> _d3d12AliasedBufferHandles = [];
    private readonly Dictionary<int, int> _d3d12TexturePlacementIndex = [];
    private readonly Dictionary<int, int> _d3d12BufferPlacementIndex = [];
    private readonly List<(int Index, int SavedEffectiveLastPass)> _maskedTexturesScratch = [];
    private readonly List<(int Index, int SavedEffectiveLastPass)> _maskedBuffersScratch = [];
    private VulkanComputeQueueTopology _vulkanQueueTopology;
    private bool _hasExplicitVulkanTopology;
    private readonly RenderGraphResourcePool _pool;
    private readonly RenderGraphBarrierPlanner _barriers;
    private readonly RenderGraphPassAnalysis _analysis;
    private int _eliminatedCopiesThisFrame;
    private GpuMemoryTrimLevel _pressureTrimHint = GpuMemoryTrimLevel.Idle;
    private bool _inFrame;
    private bool _compiled;
    private bool _disposed;

    public int AutoPruneIdleFrames { get; set; } = 16;

    internal bool IsInFrame => _inFrame;

    public void SetPressureTrimHint(GpuMemoryTrimLevel level) => _pressureTrimHint = level;

    public int OversizedBufferShrinkHysteresisFrames
    {
        get => _pool.OversizedShrinkHysteresisFrames;
        set => _pool.OversizedShrinkHysteresisFrames = Math.Max(1, value);
    }

    public Scene3DRenderGraph(IShaderPreviewDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _pool = new(device, _logicalResources, _logicalBuffers);
        _barriers = new(_logicalResources, _passes, _compiledBarriers, _compiledSyncPoints, _textureSubresourceStates, _bufferStates);
        _analysis = new(_logicalResources, _logicalBuffers, _passes, _passAccesses, _compiledBarriers, _compiledSyncPoints);
        _vulkanQueueTopology = new VulkanComputeQueueTopology(
            GraphicsQueueFamilyIndex: 0u,
            DedicatedComputeQueueFamilyIndex: null,
            HasAsyncComputeQueueOnDevice: device.Capabilities.SupportsAsyncCompute,
            TotalQueueFamilies: 1u,
            ComputeCapableQueueCount: device.Capabilities.SupportsAsyncCompute ? 2u : (device.Capabilities.SupportsCompute ? 1u : 0u));
    }

    public IShaderPreviewDevice Device => _device;
    public RenderGraphFrameMetrics LastFrameMetrics { get; private set; }
    public IReadOnlyList<Scene3DGraphBarrier> CompiledBarriers => _compiledBarriers;
    public IReadOnlyList<Scene3DGraphQueueSyncPoint> CompiledSyncPoints => _compiledSyncPoints;
    internal IReadOnlyList<D3D12PreviewDevice.D3D12TransientAliasingPlacement> D3D12AliasingPlacements => _d3d12AliasingPlacements;
    public VulkanComputeQueueTopology ActiveVulkanQueueTopology => _vulkanQueueTopology;
    public int PassCount => _passes.Count;
    public bool AutoApplyD3D11HazardUnbinds { get; set; } = true;

    public int PhysicalPoolCount => _pool.PhysicalPoolCount;
    public int PhysicalBufferPoolCount => _pool.PhysicalBufferPoolCount;

    public void ConfigureVulkanQueueTopology(VulkanComputeQueueTopology topology)
    {
        _vulkanQueueTopology = topology;
        _hasExplicitVulkanTopology = true;
    }

    public void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _inFrame = true;
        _pool.BeginFrame();
        _pool.PruneUnusedPoolEntries(ResolveAutoPruneIdleFrames());
        _logicalResources.Clear();
        _logicalBuffers.Clear();
        _passes.Clear();
        _passAccesses.Clear();
        _compiledBarriers.Clear();
        _compiledSyncPoints.Clear();
        _textureSubresourceStates.Clear();
        _bufferStates.Clear();
        _d3d12AliasingPlacements.Clear();
        _d3d12AliasedTextureHandles.Clear();
        _d3d12AliasedBufferHandles.Clear();
        _d3d12TexturePlacementIndex.Clear();
        _d3d12BufferPlacementIndex.Clear();
        _eliminatedCopiesThisFrame = 0;
        _compiled = false;
    }

    public void EndFrame()
    {
        _pool.MarkFrameExecuted();
        _inFrame = false;
    }

    private int ResolveAutoPruneIdleFrames() => _pressureTrimHint switch
    {
        GpuMemoryTrimLevel.Idle => Math.Max(1, AutoPruneIdleFrames),
        GpuMemoryTrimLevel.Moderate => Math.Min(Math.Max(1, AutoPruneIdleFrames), 4),
        GpuMemoryTrimLevel.Aggressive => 1,
        GpuMemoryTrimLevel.EmergencyOom => 1,
        _ => Math.Max(1, AutoPruneIdleFrames)
    };

    internal static GpuMemoryCategory ClassifyTextureCategory(string name, RenderGraphTextureDesc desc)
    {
        if (!string.IsNullOrEmpty(name))
        {
            if (name.Contains("History", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Temporal", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PrevHiZ", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CurrHiZ", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Taa", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryCategory.TemporalHistoryBuffers;
            }
            if (name.Contains("Shadow", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryCategory.ShadowMaps;
            }
            if (name.Contains("Reflect", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Ssr", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Probe", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Planar", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryCategory.ReflectionResources;
            }
        }

        if (PreviewTextureFormatInfo.IsDepthFormat(desc.Format)
            || (desc.Usage & PreviewTextureUsage.DepthStencil) != 0)
        {
            return GpuMemoryCategory.DepthBuffers;
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
        {
            return GpuMemoryCategory.ComputeResources;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0)
        {
            return GpuMemoryCategory.RenderTargets;
        }
        return GpuMemoryCategory.Textures;
    }

    internal static GpuMemoryCategory ClassifyBufferCategory(RenderGraphBufferDesc desc) => desc.Kind switch
    {
        Scene3DGraphBufferKind.ComputeStructured => GpuMemoryCategory.ComputeResources,
        Scene3DGraphBufferKind.IndirectArgs => GpuMemoryCategory.ComputeResources,
        Scene3DGraphBufferKind.AppendConsume => GpuMemoryCategory.ComputeResources,
        Scene3DGraphBufferKind.VertexOrStructured => GpuMemoryCategory.StorageBuffers,
        _ => GpuMemoryCategory.StorageBuffers
    };

    public RenderGraphResourceHandle ImportTexture(string name, GpuTextureHandle handle, RenderGraphTextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc,
            Category = ClassifyTextureCategory(name, desc),
            ExternalHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    public RenderGraphResourceHandle CreateTransientTexture(string name, RenderGraphTextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Transient,
            Desc = desc,
            Category = ClassifyTextureCategory(name, desc),
            ExternalHandle = default,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    public RenderGraphResourceHandle GetOrCreatePersistentTexture(string name, RenderGraphTextureDesc desc, out bool wasRecreated) =>
        _pool.GetOrCreatePersistentTexture(name, desc, ClassifyTextureCategory(name, desc), out wasRecreated);

    public Scene3DGraphBufferHandle ImportComputeBuffer(string name, GpuComputeBufferHandle handle, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = desc with { Kind = Scene3DGraphBufferKind.ComputeStructured };
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = normalized,
            Category = ClassifyBufferCategory(normalized),
            ExternalComputeHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle ImportIndirectBuffer(string name, GpuIndirectBufferHandle handle, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = desc with { Kind = Scene3DGraphBufferKind.IndirectArgs };
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = normalized,
            Category = ClassifyBufferCategory(normalized),
            ExternalIndirectHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle ImportGpuBuffer(string name, GpuBufferHandle handle, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = desc with { Kind = Scene3DGraphBufferKind.VertexOrStructured };
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = normalized,
            Category = ClassifyBufferCategory(normalized),
            ExternalGpuBufferHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle ImportAppendBuffer(string name, GpuAppendBufferHandle handle, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = desc with { Kind = Scene3DGraphBufferKind.AppendConsume, HasCounter = true };
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = normalized,
            Category = ClassifyBufferCategory(normalized),
            ExternalAppendHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle CreateTransientBuffer(string name, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Transient,
            Desc = desc,
            Category = ClassifyBufferCategory(desc),
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle GetOrCreatePersistentBuffer(string name, RenderGraphBufferDesc desc, out bool wasRecreated) =>
        _pool.GetOrCreatePersistentBuffer(name, desc, ClassifyBufferCategory(desc), out wasRecreated);

    public bool TryGetPersistentTextureHandle(string name, out GpuTextureHandle handle) =>
        _pool.TryGetPersistentTextureHandle(name, out handle);

    public bool SwapPersistentTextures(string nameA, string nameB) =>
        _pool.SwapPersistentTextures(nameA, nameB);

    public void ReleasePersistentTexture(string name) =>
        _pool.ReleasePersistentTexture(name);

    public void ReleasePersistentBuffer(string name) =>
        _pool.ReleasePersistentBuffer(name);

    public int AddPass(
        string name,
        ReadOnlySpan<RenderGraphResourceHandle> reads,
        ReadOnlySpan<RenderGraphResourceHandle> writes,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state = null,
        int eliminatedCopies = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int passIndex = _passes.Count;
        int accessStart = _passAccesses.Count;

        for (int i = 0; i < reads.Length; i++)
        {
            var r = reads[i];
            if (r.IsValid && (uint)r.Index < (uint)_logicalResources.Count)
            {
                _passAccesses.Add(new Scene3DGraphResourceAccess(
                    IsBuffer: false,
                    ResourceIndex: r.Index,
                    Access: Scene3DRenderGraphAccess.Read,
                    MipLevel: -1,
                    BindingSlot: -1));
            }
        }

        for (int i = 0; i < writes.Length; i++)
        {
            var w = writes[i];
            if (w.IsValid && (uint)w.Index < (uint)_logicalResources.Count)
            {
                bool isDepth = PreviewTextureFormatInfo.IsDepthFormat(_logicalResources[w.Index].Desc.Format);
                _passAccesses.Add(new Scene3DGraphResourceAccess(
                    IsBuffer: false,
                    ResourceIndex: w.Index,
                    Access: isDepth ? Scene3DRenderGraphAccess.DepthAttachment : Scene3DRenderGraphAccess.ColorAttachment,
                    MipLevel: -1,
                    BindingSlot: -1));
            }
        }

        _passes.Add(new PassRecord
        {
            Name = name,
            Kind = Scene3DRenderGraphPassKind.Graphics,
            EnableAsyncCompute = false,
            AllowPassCulling = false,
            IsLive = true,
            AccessStart = accessStart,
            AccessCount = _passAccesses.Count - accessStart,
            AsyncForkPass = -1,
            AsyncJoinPass = -1,
            Execute = execute,
            State = state
        });
        _eliminatedCopiesThisFrame += Math.Max(0, eliminatedCopies);
        return passIndex;
    }

    public int AddGraphicsPass(
        string name,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state = null,
        bool allowPassCulling = false,
        int eliminatedCopies = 0) =>
        AddTypedPass(name, Scene3DRenderGraphPassKind.Graphics, accesses, execute, state, enableAsyncCompute: false, allowPassCulling, eliminatedCopies);

    public int AddComputePass(
        string name,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state = null,
        bool enableAsyncCompute = false,
        bool allowPassCulling = false,
        int eliminatedCopies = 0) =>
        AddTypedPass(name, Scene3DRenderGraphPassKind.Compute, accesses, execute, state, enableAsyncCompute, allowPassCulling, eliminatedCopies);

    public int AddTransferPass(
        string name,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state = null,
        bool allowPassCulling = false,
        int eliminatedCopies = 0) =>
        AddTypedPass(name, Scene3DRenderGraphPassKind.Transfer, accesses, execute, state, enableAsyncCompute: false, allowPassCulling, eliminatedCopies);

    private int AddTypedPass(
        string name,
        Scene3DRenderGraphPassKind kind,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state,
        bool enableAsyncCompute,
        bool allowPassCulling,
        int eliminatedCopies)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int passIndex = _passes.Count;
        int accessStart = _passAccesses.Count;

        for (int i = 0; i < accesses.Length; i++)
        {
            var a = accesses[i];
            if (a.Access == Scene3DRenderGraphAccess.None || a.ResourceIndex < 0)
            {
                continue;
            }
            if (a.IsBuffer)
            {
                if ((uint)a.ResourceIndex < (uint)_logicalBuffers.Count)
                {
                    _passAccesses.Add(a);
                }
            }
            else
            {
                if ((uint)a.ResourceIndex < (uint)_logicalResources.Count)
                {
                    _passAccesses.Add(a);
                }
            }
        }

        _passes.Add(new PassRecord
        {
            Name = name,
            Kind = kind,
            EnableAsyncCompute = kind == Scene3DRenderGraphPassKind.Compute && enableAsyncCompute,
            AllowPassCulling = allowPassCulling,
            IsLive = !allowPassCulling,
            AccessStart = accessStart,
            AccessCount = _passAccesses.Count - accessStart,
            AsyncForkPass = -1,
            AsyncJoinPass = -1,
            Execute = execute,
            State = state
        });
        _eliminatedCopiesThisFrame += Math.Max(0, eliminatedCopies);
        return passIndex;
    }

    public void Compile()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _compiledBarriers.Clear();
        _compiledSyncPoints.Clear();
        _textureSubresourceStates.Clear();
        _bufferStates.Clear();
        _d3d12AliasingPlacements.Clear();
        _d3d12AliasedTextureHandles.Clear();
        _d3d12AliasedBufferHandles.Clear();
        _d3d12TexturePlacementIndex.Clear();
        _d3d12BufferPlacementIndex.Clear();

        // Dead-pass culling via backward liveness propagation from pinned passes and external/persistent outputs.
        _analysis.RunDeadPassCulling(out int culledPassCount);

        // Resolve queue assignments (async compute vs graphics) and initial lifetimes across live passes.
        bool canUseAsyncCompute = _hasExplicitVulkanTopology
            ? _vulkanQueueTopology.CanUseAsyncComputeSubmission
            : _device.Capabilities.SupportsAsyncCompute;
        uint graphicsFamily = _vulkanQueueTopology.GraphicsQueueFamilyIndex;
        uint asyncComputeFamily = _vulkanQueueTopology.DedicatedComputeQueueFamilyIndex ?? graphicsFamily;
        bool requiresQfot = canUseAsyncCompute && asyncComputeFamily != graphicsFamily;

        int computePassCount = 0;
        int asyncComputePassCount = 0;
        int transferPassCount = 0;

        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var res = _logicalResources[i];
            res.FirstPass = int.MaxValue;
            res.LastPass = -1;
            res.EffectiveFirstPass = int.MaxValue;
            res.EffectiveLastPass = -1;
            res.PhysicalPoolIndex = -1;
            res.SubresourceStateStart = _textureSubresourceStates.Count;
            res.SubresourceStateCount = Math.Max(1, res.Desc.MipLevels);
            for (int m = 0; m < res.SubresourceStateCount; m++)
            {
                _textureSubresourceStates.Add(new TrackedResourceState
                {
                    LastPassIndex = -1,
                    LastQueueFamily = graphicsFamily,
                    CurrentLayout = VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED,
                    LastBindingSlot = -1
                });
            }
            _logicalResources[i] = res;
        }

        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var buf = _logicalBuffers[i];
            buf.FirstPass = int.MaxValue;
            buf.LastPass = -1;
            buf.EffectiveFirstPass = int.MaxValue;
            buf.EffectiveLastPass = -1;
            buf.PhysicalPoolIndex = -1;
            _logicalBuffers[i] = buf;
            _bufferStates.Add(new TrackedResourceState
            {
                LastPassIndex = -1,
                LastQueueFamily = graphicsFamily,
                CurrentLayout = VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED,
                LastBindingSlot = -1
            });
        }

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive)
            {
                pass.RunsOnAsyncComputeQueue = false;
                pass.QueueFamilyIndex = graphicsFamily;
                pass.BarrierStart = 0;
                pass.BarrierCount = 0;
                _passes[p] = pass;
                continue;
            }

            bool runsAsync = pass.Kind == Scene3DRenderGraphPassKind.Compute
                && pass.EnableAsyncCompute
                && canUseAsyncCompute;
            pass.RunsOnAsyncComputeQueue = runsAsync;
            pass.QueueFamilyIndex = runsAsync ? asyncComputeFamily : graphicsFamily;
            pass.AsyncForkPass = -1;
            pass.AsyncJoinPass = -1;
            _passes[p] = pass;

            if (pass.Kind == Scene3DRenderGraphPassKind.Compute)
            {
                computePassCount++;
                if (runsAsync) asyncComputePassCount++;
            }
            else if (pass.Kind == Scene3DRenderGraphPassKind.Transfer)
            {
                transferPassCount++;
            }

            int end = pass.AccessStart + pass.AccessCount;
            for (int a = pass.AccessStart; a < end; a++)
            {
                var acc = _passAccesses[a];
                if (acc.IsBuffer)
                {
                    TouchBufferLifetime(acc.ResourceIndex, p);
                }
                else
                {
                    TouchTextureLifetime(acc.ResourceIndex, p);
                }
            }
        }

        // Build exact barrier schedule (D3D11 UAV/SRV unbinds + Vulkan stage/access/layout/QFOT + cross-queue syncs).
        int nextSemaphoreId = 1;
        int d3d11UavUnbinds = 0;
        int d3d11SrvUnbinds = 0;
        int eliminatedRedundantBarriers = 0;
        int qfotTransitions = 0;

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            pass.BarrierStart = _compiledBarriers.Count;
            if (!pass.IsLive)
            {
                pass.BarrierCount = 0;
                _passes[p] = pass;
                continue;
            }

            int end = pass.AccessStart + pass.AccessCount;
            for (int a = pass.AccessStart; a < end; a++)
            {
                var acc = _passAccesses[a];
                if (acc.IsBuffer)
                {
                    _barriers.EvaluateBufferAccessBarrier(
                        p,
                        in pass,
                        in acc,
                        requiresQfot,
                        ref nextSemaphoreId,
                        ref d3d11UavUnbinds,
                        ref d3d11SrvUnbinds,
                        ref eliminatedRedundantBarriers,
                        ref qfotTransitions);
                }
                else
                {
                    _barriers.EvaluateTextureAccessBarrier(
                        p,
                        in pass,
                        in acc,
                        requiresQfot,
                        ref nextSemaphoreId,
                        ref d3d11UavUnbinds,
                        ref d3d11SrvUnbinds,
                        ref eliminatedRedundantBarriers,
                        ref qfotTransitions);
                }
            }

            pass.BarrierCount = _compiledBarriers.Count - pass.BarrierStart;
            _passes[p] = pass;
        }

        // Extend transient lifetimes across async compute intervals so no concurrent graphics pass aliases a live async resource.
        int asyncLifetimeExtensions = _analysis.ExtendAsyncComputeTransientLifetimes();

        // Interval-based transient pooling and physical offset aliasing using effective lifetimes.
        int aliasedD3D12Textures = 0;
        int aliasedD3D12TextureReuses = 0;
        long aliasedD3D12TextureVirtualBytes = 0;
        long aliasedD3D12TexturePhysicalBytes = 0;
        int aliasedD3D12Buffers = 0;
        int aliasedD3D12BufferReuses = 0;
        long aliasedD3D12BufferVirtualBytes = 0;
        long aliasedD3D12BufferPhysicalBytes = 0;
        int aliasedD3D12HeapCount = 0;

        bool useD3D12Aliasing = _device is D3D12PreviewDevice dx12 && dx12.TransientAliasingEnabled;
        _maskedTexturesScratch.Clear();
        _maskedBuffersScratch.Clear();
        if (useD3D12Aliasing)
        {
            CompileD3D12TransientAliasing(
                (D3D12PreviewDevice)_device,
                out aliasedD3D12Textures,
                out aliasedD3D12TextureReuses,
                out aliasedD3D12TextureVirtualBytes,
                out aliasedD3D12TexturePhysicalBytes,
                out aliasedD3D12Buffers,
                out aliasedD3D12BufferReuses,
                out aliasedD3D12BufferVirtualBytes,
                out aliasedD3D12BufferPhysicalBytes,
                out aliasedD3D12HeapCount);
        }

        int logicalTransientCount;
        int aliasedReuses;
        long naiveTransientBytes;
        int activePhysicalCount;
        int totalPhysicalPool;
        long activeVramBytes;
        int logicalTransientBufferCount;
        int aliasedBufferReuses;
        long naiveBufferBytes;
        int activePhysicalBuffers;
        long activeBufferBytes;

        try
        {
            _pool.AllocateTransientTextures(
                out logicalTransientCount,
                out aliasedReuses,
                out naiveTransientBytes,
                out activePhysicalCount,
                out totalPhysicalPool,
                out activeVramBytes);

            _pool.AllocateTransientBuffers(
                out logicalTransientBufferCount,
                out aliasedBufferReuses,
                out naiveBufferBytes,
                out activePhysicalBuffers,
                out activeBufferBytes);
        }
        finally
        {
            for (int i = 0; i < _maskedTexturesScratch.Count; i++)
            {
                var entry = _maskedTexturesScratch[i];
                var res = _logicalResources[entry.Index];
                res.EffectiveLastPass = entry.SavedEffectiveLastPass;
                _logicalResources[entry.Index] = res;
            }
            for (int i = 0; i < _maskedBuffersScratch.Count; i++)
            {
                var entry = _maskedBuffersScratch[i];
                var buf = _logicalBuffers[entry.Index];
                buf.EffectiveLastPass = entry.SavedEffectiveLastPass;
                _logicalBuffers[entry.Index] = buf;
            }
            _maskedTexturesScratch.Clear();
            _maskedBuffersScratch.Clear();
        }

        if (useD3D12Aliasing)
        {
            logicalTransientCount += aliasedD3D12Textures;
            aliasedReuses += aliasedD3D12TextureReuses;
            naiveTransientBytes += aliasedD3D12TextureVirtualBytes;
            activeVramBytes += aliasedD3D12TexturePhysicalBytes;
            if (aliasedD3D12Textures > 0)
            {
                activePhysicalCount += aliasedD3D12HeapCount;
                totalPhysicalPool += aliasedD3D12HeapCount;
            }
            logicalTransientBufferCount += aliasedD3D12Buffers;
            aliasedBufferReuses += aliasedD3D12BufferReuses;
            naiveBufferBytes += aliasedD3D12BufferVirtualBytes;
            activeBufferBytes += aliasedD3D12BufferPhysicalBytes;
            if (aliasedD3D12Buffers > 0)
            {
                activePhysicalBuffers += aliasedD3D12HeapCount;
            }
        }

        var (persistentCount, persistentBytes) = _pool.GetPersistentTextureMetrics();

        int livePassCount = _passes.Count - culledPassCount;
        LastFrameMetrics = new RenderGraphFrameMetrics(
            PassCount: livePassCount,
            LogicalTransientResourceCount: logicalTransientCount,
            PhysicalTransientPoolCount: totalPhysicalPool,
            PhysicalTargetsUsedThisFrame: activePhysicalCount,
            AliasedResourceReuseCount: aliasedReuses,
            EliminatedCopyCount: _eliminatedCopiesThisFrame,
            ActiveTransientVramBytes: activeVramBytes,
            NaiveDedicatedVramBytes: naiveTransientBytes,
            SavedVramBytes: Math.Max(0L, naiveTransientBytes - activeVramBytes),
            PersistentHistoryTargetCount: persistentCount,
            PersistentHistoryVramBytes: persistentBytes,
            ComputePassCount: computePassCount,
            AsyncComputePassCount: asyncComputePassCount,
            TransferPassCount: transferPassCount,
            CulledPassCount: culledPassCount,
            EmittedBarrierCount: _compiledBarriers.Count,
            EliminatedRedundantBarrierCount: eliminatedRedundantBarriers,
            D3D11UavUnbindCount: d3d11UavUnbinds,
            D3D11SrvUnbindCount: d3d11SrvUnbinds,
            CrossQueueSyncCount: _compiledSyncPoints.Count,
            QfotTransitionCount: qfotTransitions,
            AsyncLifetimeExtensionCount: asyncLifetimeExtensions,
            LogicalTransientBufferCount: logicalTransientBufferCount,
            PhysicalBuffersUsedThisFrame: activePhysicalBuffers,
            AliasedBufferReuseCount: aliasedBufferReuses,
            ActiveTransientBufferBytes: activeBufferBytes,
            NaiveDedicatedBufferBytes: naiveBufferBytes,
            SavedBufferBytes: Math.Max(0L, naiveBufferBytes - activeBufferBytes));
        _pool.MarkFrameCompiled();
        _compiled = true;
    }

    public void Execute()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_compiled)
        {
            Compile();
        }

        try
        {
            for (int i = 0; i < _passes.Count; i++)
            {
                var pass = _passes[i];
                if (!pass.IsLive)
                {
                    continue;
                }

                if (_device is D3D12PreviewDevice dx12Exec && _d3d12AliasingPlacements.Count > 0)
                {
                    EmitD3D12AliasingBarriersForPass(dx12Exec, i);
                }

                if (pass.BarrierCount > 0)
                {
                    var barriers = CollectionsMarshal.AsSpan(_compiledBarriers).Slice(pass.BarrierStart, pass.BarrierCount);
                    if (AutoApplyD3D11HazardUnbinds && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
                    {
                        ApplyD3D11BarrierUnbinds(barriers);
                    }

                    bool useAccessIntent = _device.BackendKind == ShaderPreviewBackendKind.Direct3D12;
                    _barrierDispatchScratch.Clear();
                    for (int b = 0; b < barriers.Length; b++)
                    {
                        ref readonly var barrier = ref barriers[b];
                        _barrierDispatchScratch.Add(useAccessIntent
                            ? new GpuBarrierTransition
                            {
                                IsBuffer = barrier.IsBuffer, LogicalResourceIndex = barrier.ResourceIndex,
                                PhysicalResourceId = ResolveBarrierResource(barrier), MipLevel = barrier.MipLevel,
                                Intent = barrier.NextAccess
                            }
                            : barrier.ToGpuTransition());
                    }
                    _device.SubmitPipelineBarriers(CollectionsMarshal.AsSpan(_barrierDispatchScratch));
                }

                if (pass.Execute != null)
                {
                    pass.Execute(new RenderGraphExecutionContext(this, i), pass.State);
                }
            }
        }
        finally
        {
            _pool.MarkFrameExecuted();
            _inFrame = false;
        }
    }

    public Scene3DGraphPassInfo GetPassInfo(int passIndex)
    {
        var p = _passes[passIndex];
        return new Scene3DGraphPassInfo(
            PassIndex: passIndex,
            Name: p.Name,
            Kind: p.Kind,
            EnableAsyncComputeRequested: p.EnableAsyncCompute,
            RunsOnAsyncComputeQueue: p.RunsOnAsyncComputeQueue,
            QueueFamilyIndex: p.QueueFamilyIndex,
            AllowPassCulling: p.AllowPassCulling,
            IsCulled: !p.IsLive,
            BarrierStart: p.BarrierStart,
            BarrierCount: p.BarrierCount);
    }

    public ReadOnlySpan<Scene3DGraphBarrier> GetPassBarriers(int passIndex)
    {
        if ((uint)passIndex >= (uint)_passes.Count)
        {
            return ReadOnlySpan<Scene3DGraphBarrier>.Empty;
        }
        var p = _passes[passIndex];
        if (p.BarrierCount <= 0)
        {
            return ReadOnlySpan<Scene3DGraphBarrier>.Empty;
        }
        return CollectionsMarshal.AsSpan(_compiledBarriers).Slice(p.BarrierStart, p.BarrierCount);
    }

    internal bool IsPassRunningOnAsyncCompute(int passIndex) =>
        (uint)passIndex < (uint)_passes.Count && _passes[passIndex].RunsOnAsyncComputeQueue;

    internal uint GetPassQueueFamily(int passIndex) =>
        (uint)passIndex < (uint)_passes.Count ? _passes[passIndex].QueueFamilyIndex : _vulkanQueueTopology.GraphicsQueueFamilyIndex;

    internal bool IsPassCulled(int passIndex) =>
        (uint)passIndex < (uint)_passes.Count && !_passes[passIndex].IsLive;

    internal (int FirstPass, int LastPass, int EffectiveFirstPass, int EffectiveLastPass) GetTextureLifetime(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return (-1, -1, -1, -1);
        }
        var res = _logicalResources[handle.Index];
        return (res.FirstPass, res.LastPass, res.EffectiveFirstPass, res.EffectiveLastPass);
    }

    internal (int FirstPass, int LastPass, int EffectiveFirstPass, int EffectiveLastPass) GetBufferLifetime(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return (-1, -1, -1, -1);
        }
        var buf = _logicalBuffers[handle.Index];
        return (buf.FirstPass, buf.LastPass, buf.EffectiveFirstPass, buf.EffectiveLastPass);
    }

    public void PruneUnusedPoolEntries(int maxIdleFrames = 8) =>
        _pool.PruneUnusedPoolEntries(maxIdleFrames);

    public GpuMemoryCategoryBreakdown CaptureCategoryBreakdown() =>
        _pool.CaptureCategoryBreakdown();

    public GpuMemoryTrimResult TrimMemory(GpuMemoryTrimLevel level)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int maxIdle = level switch
        {
            GpuMemoryTrimLevel.Idle => Math.Max(1, AutoPruneIdleFrames),
            GpuMemoryTrimLevel.Moderate => Math.Min(Math.Max(1, AutoPruneIdleFrames), 4),
            GpuMemoryTrimLevel.Aggressive => 0,
            GpuMemoryTrimLevel.EmergencyOom => 0,
            _ => Math.Max(1, AutoPruneIdleFrames)
        };
        bool includeInactivePersistent = level == GpuMemoryTrimLevel.EmergencyOom && !_inFrame;
        var result = _pool.PruneUnusedPoolEntriesWithMetrics(maxIdle, includeInactivePersistent, isMidFrame: _inFrame);
        if (_device is D3D12PreviewDevice dx12 && !_inFrame && level >= GpuMemoryTrimLevel.Aggressive)
        {
            dx12.ReleaseTransientAliasingCache();
        }
        return result;
    }

    internal bool IsTextureAliasable(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count) return false;
        return IsTextureAliasableCore(_logicalResources[handle.Index]);
    }

    internal bool IsBufferAliasable(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count) return false;
        return IsBufferAliasableCore(_logicalBuffers[handle.Index]);
    }

    private static bool IsTextureAliasableCore(in LogicalResource res) =>
        res.Kind == ResourceKind.Transient
        && res.Category != GpuMemoryCategory.TemporalHistoryBuffers
        && res.Desc.SampleCount <= 1;

    private static bool IsBufferAliasableCore(in LogicalBufferResource buf) =>
        buf.Kind == ResourceKind.Transient
        && buf.Desc.Kind != Scene3DGraphBufferKind.AppendConsume;

    internal bool TryGetD3D12AliasingPlacement(
        RenderGraphResourceHandle handle,
        out D3D12PreviewDevice.D3D12TransientAliasingPlacement placement)
    {
        if (handle.IsValid && _d3d12TexturePlacementIndex.TryGetValue(handle.Index, out int idx))
        {
            placement = _d3d12AliasingPlacements[idx];
            return true;
        }
        placement = default;
        return false;
    }

    internal bool TryGetD3D12AliasingPlacement(
        Scene3DGraphBufferHandle handle,
        out D3D12PreviewDevice.D3D12TransientAliasingPlacement placement)
    {
        if (handle.IsValid && _d3d12BufferPlacementIndex.TryGetValue(handle.Index, out int idx))
        {
            placement = _d3d12AliasingPlacements[idx];
            return true;
        }
        placement = default;
        return false;
    }

    private struct AliasingCandidate
    {
        public bool IsBuffer;
        public int LogicalIndex;
        public int FirstPass;
        public int LastPass;
        public int HeapFlags;
        public long SizeBytes;
        public int Alignment;
        public long OffsetBytes;
        public int PhysicalResourceId;
        public int PredecessorResourceId;
        public bool RequiresActivationBarrier;
        public D3D12PreviewDevice.ResourceDesc NativeDesc;
        public PreviewTextureDesc EffectiveTextureDesc;
        public int TargetFormat;
        public int SrvFormat;
        public long LogicalBufferBytes;
        public int BufferStride;
        public PreviewBufferKind BufferKind;
        public GpuMemoryCategory Category;
    }

    private void CompileD3D12TransientAliasing(
        D3D12PreviewDevice dx12,
        out int aliasedTextures,
        out int aliasedTextureReuses,
        out long textureVirtualBytes,
        out long texturePhysicalBytes,
        out int aliasedBuffers,
        out int aliasedBufferReuses,
        out long bufferVirtualBytes,
        out long bufferPhysicalBytes,
        out int heapCount)
    {
        aliasedTextures = 0;
        aliasedTextureReuses = 0;
        textureVirtualBytes = 0;
        texturePhysicalBytes = 0;
        aliasedBuffers = 0;
        aliasedBufferReuses = 0;
        bufferVirtualBytes = 0;
        bufferPhysicalBytes = 0;
        heapCount = 0;

        List<AliasingCandidate>? candidates = null;

        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var res = _logicalResources[i];
            if (!IsTextureAliasableCore(in res) || res.EffectiveLastPass < res.EffectiveFirstPass)
                continue;

            var layout = dx12.QueryTransientTextureLayout(in res.Desc);
            if (layout.Alignment > D3D12PreviewDevice.DefaultHeapAlignmentBytes)
                continue;
            (candidates ??= []).Add(new AliasingCandidate
            {
                IsBuffer = false,
                LogicalIndex = i,
                FirstPass = res.EffectiveFirstPass,
                LastPass = res.EffectiveLastPass,
                HeapFlags = layout.HeapFlags,
                SizeBytes = layout.SizeBytes,
                Alignment = layout.Alignment,
                NativeDesc = layout.Desc,
                EffectiveTextureDesc = layout.EffectiveDesc,
                TargetFormat = layout.TargetFormat,
                SrvFormat = layout.SrvFormat,
                Category = res.Category
            });
            _maskedTexturesScratch.Add((i, res.EffectiveLastPass));
            res.EffectiveLastPass = -1;
            _logicalResources[i] = res;
        }

        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var buf = _logicalBuffers[i];
            if (!IsBufferAliasableCore(in buf) || buf.EffectiveLastPass < buf.EffectiveFirstPass)
                continue;

            var layout = dx12.QueryTransientBufferLayout(in buf.Desc);
            if (layout.Alignment > D3D12PreviewDevice.DefaultHeapAlignmentBytes)
                continue;
            (candidates ??= []).Add(new AliasingCandidate
            {
                IsBuffer = true,
                LogicalIndex = i,
                FirstPass = buf.EffectiveFirstPass,
                LastPass = buf.EffectiveLastPass,
                HeapFlags = layout.HeapFlags,
                SizeBytes = layout.SizeBytes,
                Alignment = layout.Alignment,
                NativeDesc = layout.Desc,
                LogicalBufferBytes = layout.LogicalBytes,
                BufferStride = layout.Stride,
                BufferKind = layout.Kind,
                Category = buf.Category
            });
            _maskedBuffersScratch.Add((i, buf.EffectiveLastPass));
            buf.EffectiveLastPass = -1;
            _logicalBuffers[i] = buf;
        }

        if (candidates == null || candidates.Count == 0) return;

        // Sort largest-first, breaking ties by earliest first-pass for tight interval-graph packing.
        candidates.Sort(static (a, b) =>
        {
            int byHeap = a.HeapFlags.CompareTo(b.HeapFlags);
            if (byHeap != 0) return byHeap;
            int bySize = b.SizeBytes.CompareTo(a.SizeBytes);
            if (bySize != 0) return bySize;
            int byStart = a.FirstPass.CompareTo(b.FirstPass);
            if (byStart != 0) return byStart;
            return a.LastPass.CompareTo(b.LastPass);
        });

        List<(long Start, long End)> overlaps = [];
        long totalVirtualBytes = 0;
        long totalPhysicalBytes = 0;
        int cursor = 0;

        while (cursor < candidates.Count)
        {
            int bucketFlags = candidates[cursor].HeapFlags;
            int bucketStart = cursor;
            while (cursor < candidates.Count && candidates[cursor].HeapFlags == bucketFlags)
                cursor++;
            int bucketEnd = cursor;
            heapCount++;

            long bucketPeakPhysical = 0;
            long bucketTexVirtual = 0;
            long bucketBufVirtual = 0;

            for (int i = bucketStart; i < bucketEnd; i++)
            {
                var item = candidates[i];
                overlaps.Clear();
                for (int j = bucketStart; j < i; j++)
                {
                    var placed = candidates[j];
                    if (placed.FirstPass <= item.LastPass && item.FirstPass <= placed.LastPass)
                    {
                        overlaps.Add((placed.OffsetBytes, placed.OffsetBytes + placed.SizeBytes));
                    }
                }
                overlaps.Sort(static (x, y) => x.Start.CompareTo(y.Start));

                long offset = 0;
                for (int k = 0; k < overlaps.Count; k++)
                {
                    var occ = overlaps[k];
                    if (offset + item.SizeBytes <= occ.Start) break;
                    if (occ.End > offset) offset = D3D12PreviewDevice.Align(occ.End, item.Alignment);
                }

                item.OffsetBytes = offset;
                candidates[i] = item;
                bucketPeakPhysical = Math.Max(bucketPeakPhysical, offset + item.SizeBytes);
                if (item.IsBuffer)
                {
                    aliasedBuffers++;
                    bucketBufVirtual += item.SizeBytes;
                }
                else
                {
                    aliasedTextures++;
                    bucketTexVirtual += item.SizeBytes;
                }
            }

            totalVirtualBytes += bucketTexVirtual + bucketBufVirtual;
            totalPhysicalBytes += bucketPeakPhysical;
            textureVirtualBytes += bucketTexVirtual;
            bufferVirtualBytes += bucketBufVirtual;
            if (bucketTexVirtual + bucketBufVirtual > 0)
            {
                if (bucketBufVirtual == 0) texturePhysicalBytes += bucketPeakPhysical;
                else if (bucketTexVirtual == 0) bufferPhysicalBytes += bucketPeakPhysical;
                else
                {
                    long texShare = (long)Math.Round(bucketPeakPhysical * ((double)bucketTexVirtual / (bucketTexVirtual + bucketBufVirtual)));
                    texturePhysicalBytes += texShare;
                    bufferPhysicalBytes += Math.Max(0L, bucketPeakPhysical - texShare);
                }
            }

            // Materialize placed resources inside the bucket's shared transient heap.
            for (int i = bucketStart; i < bucketEnd; i++)
            {
                var item = candidates[i];
                int physId = item.IsBuffer
                    ? dx12.AcquireAliasedTransientBuffer(
                        bucketFlags,
                        bucketPeakPhysical,
                        item.OffsetBytes,
                        in item.NativeDesc,
                        item.LogicalBufferBytes,
                        item.BufferStride,
                        item.BufferKind,
                        item.Category)
                    : dx12.AcquireAliasedTransientTexture(
                        bucketFlags,
                        bucketPeakPhysical,
                        item.OffsetBytes,
                        in item.NativeDesc,
                        in item.EffectiveTextureDesc,
                        item.TargetFormat,
                        item.SrvFormat,
                        item.Category);
                item.PhysicalResourceId = physId;
                candidates[i] = item;
            }

            // Simulate exact interval occupancy in ascending FirstPass order starting from the
            // bucket's live occupancy map so intra-frame, cross-frame, partial-range, and
            // topology-change transitions all emit exact aliasing barriers.
            List<int> executionOrder = new(bucketEnd - bucketStart);
            for (int i = bucketStart; i < bucketEnd; i++) executionOrder.Add(i);
            executionOrder.Sort((aIdx, bIdx) =>
            {
                int byFirst = candidates[aIdx].FirstPass.CompareTo(candidates[bIdx].FirstPass);
                if (byFirst != 0) return byFirst;
                return candidates[aIdx].OffsetBytes.CompareTo(candidates[bIdx].OffsetBytes);
            });

            List<(long Start, long End, int PhysicalResourceId)> simulatedOccupancy = [];
            dx12.CopyTransientBucketOccupants(bucketFlags, simulatedOccupancy);

            for (int orderIdx = 0; orderIdx < executionOrder.Count; orderIdx++)
            {
                int i = executionOrder[orderIdx];
                var item = candidates[i];
                long itemStart = item.OffsetBytes;
                long itemEnd = itemStart + item.SizeBytes;
                bool hadIntraFrameOverlap = false;

                for (int j = bucketStart; j < bucketEnd; j++)
                {
                    if (i == j) continue;
                    var other = candidates[j];
                    if (other.LastPass >= item.FirstPass) continue;
                    long otherStart = other.OffsetBytes;
                    long otherEnd = otherStart + other.SizeBytes;
                    if (itemStart < otherEnd && otherStart < itemEnd)
                    {
                        hadIntraFrameOverlap = true;
                        break;
                    }
                }

                if (D3D12PreviewDevice.QueryOverlappingDifferentOccupants(
                    simulatedOccupancy, itemStart, itemEnd, item.PhysicalResourceId, out int predResourceId))
                {
                    item.PredecessorResourceId = predResourceId;
                    item.RequiresActivationBarrier = true;
                }
                else
                {
                    item.PredecessorResourceId = 0;
                    item.RequiresActivationBarrier = false;
                }

                D3D12PreviewDevice.UpdateOccupancyIntervals(
                    simulatedOccupancy, itemStart, itemEnd, item.PhysicalResourceId);

                if (hadIntraFrameOverlap)
                {
                    if (item.IsBuffer) aliasedBufferReuses++;
                    else aliasedTextureReuses++;
                }

                int placementIndex = _d3d12AliasingPlacements.Count;
                _d3d12AliasingPlacements.Add(new D3D12PreviewDevice.D3D12TransientAliasingPlacement(
                    IsBuffer: item.IsBuffer,
                    LogicalIndex: item.LogicalIndex,
                    HeapFlags: bucketFlags,
                    HeapOffsetBytes: item.OffsetBytes,
                    SizeBytes: item.SizeBytes,
                    AlignmentBytes: item.Alignment,
                    FirstPass: item.FirstPass,
                    LastPass: item.LastPass,
                    PhysicalResourceId: item.PhysicalResourceId,
                    PredecessorResourceId: item.PredecessorResourceId,
                    RequiresActivationBarrier: item.RequiresActivationBarrier));

                if (item.IsBuffer)
                {
                    _d3d12AliasedBufferHandles[item.LogicalIndex] = item.PhysicalResourceId;
                    _d3d12BufferPlacementIndex[item.LogicalIndex] = placementIndex;
                }
                else
                {
                    _d3d12AliasedTextureHandles[item.LogicalIndex] = item.PhysicalResourceId;
                    _d3d12TexturePlacementIndex[item.LogicalIndex] = placementIndex;
                }
            }
        }

        dx12.RecordTransientAliasingFrameMetrics(
            totalVirtualBytes,
            totalPhysicalBytes,
            aliasedTextures + aliasedBuffers);
    }

    private void EmitD3D12AliasingBarriersForPass(D3D12PreviewDevice dx12, int passIndex)
    {
        for (int i = 0; i < _d3d12AliasingPlacements.Count; i++)
        {
            var placement = _d3d12AliasingPlacements[i];
            if (placement.FirstPass != passIndex)
                continue;
            if (placement.RequiresActivationBarrier)
                dx12.EmitTransientAliasingActivation(placement.PredecessorResourceId, placement.PhysicalResourceId);
            else if (!placement.IsBuffer)
                dx12.InitializeTransientTextureIfNeeded(placement.PhysicalResourceId);
            dx12.RecordTransientBucketOccupant(
                placement.HeapFlags,
                placement.HeapOffsetBytes,
                placement.HeapOffsetBytes + placement.SizeBytes,
                placement.PhysicalResourceId);
        }
    }

    internal GpuTextureHandle ResolveTexture(RenderGraphResourceHandle handle) =>
        handle.IsValid && _d3d12AliasedTextureHandles.TryGetValue(handle.Index, out int physId)
            ? new GpuTextureHandle(physId)
            : _pool.ResolveTexture(handle);

    internal GpuComputeBufferHandle ResolveComputeBuffer(Scene3DGraphBufferHandle handle) =>
        handle.IsValid && _d3d12AliasedBufferHandles.TryGetValue(handle.Index, out int physId)
            ? new GpuComputeBufferHandle(physId)
            : _pool.ResolveComputeBuffer(handle);

    internal GpuIndirectBufferHandle ResolveIndirectBuffer(Scene3DGraphBufferHandle handle) =>
        handle.IsValid && _d3d12AliasedBufferHandles.TryGetValue(handle.Index, out int physId)
            ? new GpuIndirectBufferHandle(physId)
            : _pool.ResolveIndirectBuffer(handle);

    internal GpuBufferHandle ResolveGpuBuffer(Scene3DGraphBufferHandle handle) =>
        handle.IsValid && _d3d12AliasedBufferHandles.TryGetValue(handle.Index, out int physId)
            ? new GpuBufferHandle(physId)
            : _pool.ResolveGpuBuffer(handle);

    internal GpuAppendBufferHandle ResolveAppendBuffer(Scene3DGraphBufferHandle handle) =>
        _pool.ResolveAppendBuffer(handle);

    internal int GetPhysicalSlotIndex(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return -1;
        }
        if (_d3d12TexturePlacementIndex.TryGetValue(handle.Index, out int placementIndex))
        {
            return placementIndex;
        }
        return _logicalResources[handle.Index].PhysicalPoolIndex;
    }

    internal int GetPhysicalBufferSlotIndex(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return -1;
        }
        if (_d3d12BufferPlacementIndex.TryGetValue(handle.Index, out int placementIndex))
        {
            return placementIndex;
        }
        return _logicalBuffers[handle.Index].PhysicalPoolIndex;
    }

    private int ResolveBarrierResource(in Scene3DGraphBarrier barrier)
    {
        if (!barrier.IsBuffer) return ResolveTexture(new(barrier.ResourceIndex)).Id;
        var handle = new Scene3DGraphBufferHandle(barrier.ResourceIndex);
        return _logicalBuffers[handle.Index].Desc.Kind switch
        {
            Scene3DGraphBufferKind.ComputeStructured => ResolveComputeBuffer(handle).Id,
            Scene3DGraphBufferKind.IndirectArgs => ResolveIndirectBuffer(handle).Id,
            Scene3DGraphBufferKind.VertexOrStructured => ResolveGpuBuffer(handle).Id,
            Scene3DGraphBufferKind.AppendConsume => ResolveAppendBuffer(handle).Id,
            _ => throw new InvalidOperationException("Unknown render graph buffer type.")
        };
    }

    private void ApplyD3D11BarrierUnbinds(ReadOnlySpan<Scene3DGraphBarrier> barriers)
    {
        for (int i = 0; i < barriers.Length; i++)
        {
            ref readonly var b = ref barriers[i];
            if (b.RequiresD3D11UavUnbind)
            {
                if (b.PreviousBindingSlot >= 0)
                {
                    if (b.IsBuffer)
                    {
                        _device.SetComputeOutput(b.PreviousBindingSlot, default(GpuComputeBufferHandle));
                    }
                    else
                    {
                        _device.SetComputeOutput(b.PreviousBindingSlot, default(GpuTextureHandle));
                    }
                }
                else
                {
                    _device.ClearBindings();
                }
            }
            else if (b.RequiresD3D11SrvUnbind)
            {
                if (b.PreviousBindingSlot >= 0)
                {
                    var prevStage = b.ProducerPassKind == Scene3DRenderGraphPassKind.Compute
                        ? ShaderPreviewProgramKind.Compute
                        : ShaderPreviewProgramKind.Pixel;
                    if (b.IsBuffer)
                    {
                        _device.SetStructuredBuffer(prevStage, b.PreviousBindingSlot, default(GpuComputeBufferHandle));
                    }
                    else
                    {
                        _device.SetTexture(prevStage, b.PreviousBindingSlot, default);
                    }
                }
                else
                {
                    _device.ClearBindings();
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TouchTextureLifetime(int resourceIndex, int passIndex)
    {
        var res = _logicalResources[resourceIndex];
        if (passIndex < res.FirstPass) res.FirstPass = passIndex;
        if (passIndex > res.LastPass) res.LastPass = passIndex;
        _logicalResources[resourceIndex] = res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TouchBufferLifetime(int bufferIndex, int passIndex)
    {
        var buf = _logicalBuffers[bufferIndex];
        if (passIndex < buf.FirstPass) buf.FirstPass = passIndex;
        if (passIndex > buf.LastPass) buf.LastPass = passIndex;
        _logicalBuffers[bufferIndex] = buf;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_device is D3D12PreviewDevice dx12Dispose)
        {
            dx12Dispose.ReleaseTransientAliasingCache();
        }
        _pool.Dispose();
        _d3d12AliasingPlacements.Clear();
        _d3d12AliasedTextureHandles.Clear();
        _d3d12AliasedBufferHandles.Clear();
        _d3d12TexturePlacementIndex.Clear();
        _d3d12BufferPlacementIndex.Clear();
        _logicalResources.Clear();
        _logicalBuffers.Clear();
        _passes.Clear();
        _passAccesses.Clear();
        _compiledBarriers.Clear();
        _compiledSyncPoints.Clear();
        _textureSubresourceStates.Clear();
        _bufferStates.Clear();
        _barrierDispatchScratch.Clear();
        _inFrame = false;
        _disposed = true;
    }
}
