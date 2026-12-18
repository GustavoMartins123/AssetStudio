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
    int SampleCount = 1)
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
        SampleCount: Math.Max(1, SampleCount));

    public long EstimateBytes()
    {
        int bpp = Format switch
        {
            PreviewTextureFormat.R8Unorm => 1,
            PreviewTextureFormat.R16Float => 2,
            PreviewTextureFormat.Rg16Float => 4,
            PreviewTextureFormat.R32Float => 4,
            PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm => 4,
            PreviewTextureFormat.Depth32Float => 4,
            PreviewTextureFormat.Depth24Stencil8 => 4,
            PreviewTextureFormat.Rgba16Float => 8,
            PreviewTextureFormat.Rgba32Float => 16,
            _ => 4
        };

        int mips = Math.Max(1, MipLevels);
        int slices = Math.Max(1, ArraySize);
        int samples = Math.Max(1, SampleCount);
        int w = Math.Max(1, Width);
        int h = Math.Max(1, Height);
        int d = Dimension == ShaderPreviewTextureDimension.Texture3D ? Math.Max(1, Depth) : 1;

        long total = 0;
        for (int m = 0; m < mips; m++)
        {
            total += (long)w * h * d * bpp * slices * samples;
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            if (Dimension == ShaderPreviewTextureDimension.Texture3D)
            {
                d = Math.Max(1, d >> 1);
            }
        }
        return total;
    }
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
    private enum ResourceKind : byte
    {
        Imported = 0,
        Transient = 1,
        Persistent = 2
    }

    private struct LogicalResource
    {
        public string Name;
        public ResourceKind Kind;
        public RenderGraphTextureDesc Desc;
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

    private struct LogicalBufferResource
    {
        public string Name;
        public ResourceKind Kind;
        public RenderGraphBufferDesc Desc;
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

    private struct PhysicalTransientSlot
    {
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public long EstimatedBytes;
        public int LastAssignedPass;
        public int LastUsedFrameId;
        public bool UsedThisFrame;
        public bool Released;
    }

    private struct PhysicalTransientBufferSlot
    {
        public RenderGraphBufferDesc Desc;
        public GpuComputeBufferHandle ComputeHandle;
        public GpuIndirectBufferHandle IndirectHandle;
        public GpuBufferHandle GpuHandle;
        public GpuAppendBufferHandle AppendHandle;
        public long EstimatedBytes;
        public int LastAssignedPass;
        public int LastUsedFrameId;
        public bool UsedThisFrame;
        public bool Released;
    }

    private sealed class PersistentTextureEntry
    {
        public string Name;
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentTextureEntry(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
        {
            Name = name;
            Desc = desc;
            Handle = handle;
            EstimatedBytes = desc.EstimateBytes();
        }
    }

    private sealed class PersistentBufferEntry
    {
        public string Name;
        public RenderGraphBufferDesc Desc;
        public GpuComputeBufferHandle ComputeHandle;
        public GpuIndirectBufferHandle IndirectHandle;
        public GpuBufferHandle GpuHandle;
        public GpuAppendBufferHandle AppendHandle;
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentBufferEntry(string name, RenderGraphBufferDesc desc)
        {
            Name = name;
            Desc = desc;
            EstimatedBytes = desc.EstimateBytes();
        }

        public bool IsValid => Desc.Kind switch
        {
            Scene3DGraphBufferKind.ComputeStructured => ComputeHandle.IsValid,
            Scene3DGraphBufferKind.IndirectArgs => IndirectHandle.IsValid,
            Scene3DGraphBufferKind.VertexOrStructured => GpuHandle.IsValid,
            Scene3DGraphBufferKind.AppendConsume => AppendHandle.IsValid,
            _ => false
        };
    }

    private struct PassRecord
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

    private struct TrackedResourceState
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
    private readonly List<PhysicalTransientSlot> _transientPool = new(16);
    private readonly List<PhysicalTransientBufferSlot> _transientBufferPool = new(16);
    private readonly Dictionary<string, PersistentTextureEntry> _persistentTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PersistentBufferEntry> _persistentBuffers = new(StringComparer.Ordinal);
    private readonly List<PassRecord> _passes = new(16);
    private readonly List<Scene3DGraphResourceAccess> _passAccesses = new(64);
    private readonly List<Scene3DGraphBarrier> _compiledBarriers = new(64);
    private readonly List<Scene3DGraphQueueSyncPoint> _compiledSyncPoints = new(16);
    private readonly List<TrackedResourceState> _textureSubresourceStates = new(64);
    private readonly List<TrackedResourceState> _bufferStates = new(32);
    private readonly List<GpuBarrierTransition> _barrierDispatchScratch = new(16);
    private readonly List<int> _transientOrderScratch = new(32);
    private readonly List<string> _pruneScratch = new(8);
    private VulkanComputeQueueTopology _vulkanQueueTopology;
    private bool _hasExplicitVulkanTopology;
    private int _frameId;
    private int _eliminatedCopiesThisFrame;
    private bool _compiled;
    private bool _disposed;

    public Scene3DRenderGraph(IShaderPreviewDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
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
    public VulkanComputeQueueTopology ActiveVulkanQueueTopology => _vulkanQueueTopology;
    public int PassCount => _passes.Count;
    public bool AutoApplyD3D11HazardUnbinds { get; set; } = true;

    public int PhysicalPoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _transientPool.Count; i++)
            {
                if (!_transientPool[i].Released && _transientPool[i].Handle.IsValid)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public int PhysicalBufferPoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _transientBufferPool.Count; i++)
            {
                var slot = _transientBufferPool[i];
                if (!slot.Released && IsBufferSlotValid(in slot))
                {
                    count++;
                }
            }
            return count;
        }
    }

    public void ConfigureVulkanQueueTopology(VulkanComputeQueueTopology topology)
    {
        _vulkanQueueTopology = topology;
        _hasExplicitVulkanTopology = true;
    }

    public void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _frameId++;
        _logicalResources.Clear();
        _logicalBuffers.Clear();
        _passes.Clear();
        _passAccesses.Clear();
        _compiledBarriers.Clear();
        _compiledSyncPoints.Clear();
        _textureSubresourceStates.Clear();
        _bufferStates.Clear();
        _eliminatedCopiesThisFrame = 0;
        _compiled = false;
    }

    public RenderGraphResourceHandle ImportTexture(string name, GpuTextureHandle handle, RenderGraphTextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc,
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
            ExternalHandle = default,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    public RenderGraphResourceHandle GetOrCreatePersistentTexture(string name, RenderGraphTextureDesc desc, out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentTextures.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.Handle.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogical(name, desc, existing.Handle);
            }

            if (existing.Handle.IsValid)
            {
                _device.DestroyTexture(existing.Handle);
            }

            var recreated = _device.CreateTexture(desc.ToPreviewDesc());
            existing.Desc = desc;
            existing.Handle = recreated;
            existing.EstimatedBytes = desc.EstimateBytes();
            existing.LastUsedFrameId = _frameId;
            wasRecreated = true;
            return RegisterPersistentLogical(name, desc, recreated);
        }

        var handle = _device.CreateTexture(desc.ToPreviewDesc());
        var entry = new PersistentTextureEntry(name, desc, handle) { LastUsedFrameId = _frameId };
        _persistentTextures[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogical(name, desc, handle);
    }

    public Scene3DGraphBufferHandle ImportComputeBuffer(string name, GpuComputeBufferHandle handle, RenderGraphBufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc with { Kind = Scene3DGraphBufferKind.ComputeStructured },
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
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc with { Kind = Scene3DGraphBufferKind.IndirectArgs },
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
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc with { Kind = Scene3DGraphBufferKind.VertexOrStructured },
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
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc with { Kind = Scene3DGraphBufferKind.AppendConsume, HasCounter = true },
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
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
    }

    public Scene3DGraphBufferHandle GetOrCreatePersistentBuffer(string name, RenderGraphBufferDesc desc, out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentBuffers.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogicalBuffer(name, existing);
            }

            DestroyPersistentBufferEntry(existing);
            AllocatePersistentBufferEntry(existing, desc);
            existing.LastUsedFrameId = _frameId;
            wasRecreated = true;
            return RegisterPersistentLogicalBuffer(name, existing);
        }

        var entry = new PersistentBufferEntry(name, desc);
        AllocatePersistentBufferEntry(entry, desc);
        entry.LastUsedFrameId = _frameId;
        _persistentBuffers[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogicalBuffer(name, entry);
    }

    public bool TryGetPersistentTextureHandle(string name, out GpuTextureHandle handle)
    {
        if (_persistentTextures.TryGetValue(name, out var entry) && entry.Handle.IsValid)
        {
            handle = entry.Handle;
            return true;
        }
        handle = default;
        return false;
    }

    public bool SwapPersistentTextures(string nameA, string nameB)
    {
        if (!_persistentTextures.TryGetValue(nameA, out var a) || !_persistentTextures.TryGetValue(nameB, out var b))
        {
            return false;
        }

        (a.Handle, b.Handle) = (b.Handle, a.Handle);
        (a.Desc, b.Desc) = (b.Desc, a.Desc);
        (a.EstimatedBytes, b.EstimatedBytes) = (b.EstimatedBytes, a.EstimatedBytes);
        return true;
    }

    public void ReleasePersistentTexture(string name)
    {
        if (_persistentTextures.Remove(name, out var entry) && entry.Handle.IsValid)
        {
            _device.DestroyTexture(entry.Handle);
        }
    }

    public void ReleasePersistentBuffer(string name)
    {
        if (_persistentBuffers.Remove(name, out var entry))
        {
            DestroyPersistentBufferEntry(entry);
        }
    }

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

        // Step 1: Dead-pass culling (backward liveness propagation from pinned passes and external/persistent outputs).
        RunDeadPassCulling(out int culledPassCount);

        // Step 2: Resolve queue assignments (async compute vs graphics) and initial lifetimes across live passes.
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

        // Step 3: Build exact barrier schedule (D3D11 UAV/SRV unbinds + Vulkan stage/access/layout/QFOT + cross-queue syncs).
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
                    EvaluateBufferAccessBarrier(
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
                    EvaluateTextureAccessBarrier(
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

        // Step 4: Extend transient lifetimes across async compute intervals so no concurrent graphics pass aliases a live async resource.
        int asyncLifetimeExtensions = ExtendAsyncComputeTransientLifetimes();

        // Step 5: Interval-based transient pooling & aliasing for textures and buffers using effective lifetimes.
        AllocateTransientTextures(
            out int logicalTransientCount,
            out int aliasedReuses,
            out long naiveTransientBytes,
            out int activePhysicalCount,
            out int totalPhysicalPool,
            out long activeVramBytes);

        AllocateTransientBuffers(
            out int logicalTransientBufferCount,
            out int aliasedBufferReuses,
            out long naiveBufferBytes,
            out int activePhysicalBuffers,
            out long activeBufferBytes);

        int persistentCount = 0;
        long persistentBytes = 0;
        foreach (var entry in _persistentTextures.Values)
        {
            if (entry.Handle.IsValid)
            {
                persistentCount++;
                persistentBytes += entry.EstimatedBytes;
            }
        }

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
        _compiled = true;
    }

    public void Execute()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_compiled)
        {
            Compile();
        }

        for (int i = 0; i < _passes.Count; i++)
        {
            var pass = _passes[i];
            if (!pass.IsLive)
            {
                continue;
            }

            if (pass.BarrierCount > 0)
            {
                var barriers = CollectionsMarshal.AsSpan(_compiledBarriers).Slice(pass.BarrierStart, pass.BarrierCount);
                if (AutoApplyD3D11HazardUnbinds && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
                {
                    ApplyD3D11BarrierUnbinds(barriers);
                }

                _barrierDispatchScratch.Clear();
                for (int b = 0; b < barriers.Length; b++)
                {
                    _barrierDispatchScratch.Add(barriers[b].ToGpuTransition());
                }
                _device.SubmitPipelineBarriers(CollectionsMarshal.AsSpan(_barrierDispatchScratch));
            }

            if (pass.Execute != null)
            {
                pass.Execute(new RenderGraphExecutionContext(this, i), pass.State);
            }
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

    public void PruneUnusedPoolEntries(int maxIdleFrames = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idleThreshold = Math.Max(1, maxIdleFrames);
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (!slot.Released && slot.Handle.IsValid && (_frameId - slot.LastUsedFrameId) >= idleThreshold)
            {
                _device.DestroyTexture(slot.Handle);
                slot.Handle = default;
                slot.Released = true;
                _transientPool[p] = slot;
            }
        }

        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (!slot.Released && IsBufferSlotValid(in slot) && (_frameId - slot.LastUsedFrameId) >= idleThreshold)
            {
                DestroyBufferSlot(ref slot);
                slot.Released = true;
                _transientBufferPool[p] = slot;
            }
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentTextures)
        {
            if ((_frameId - kv.Value.LastUsedFrameId) >= idleThreshold * 4)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            ReleasePersistentTexture(_pruneScratch[i]);
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentBuffers)
        {
            if ((_frameId - kv.Value.LastUsedFrameId) >= idleThreshold * 4)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            ReleasePersistentBuffer(_pruneScratch[i]);
        }
    }

    internal GpuTextureHandle ResolveTexture(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return default;
        }

        var res = _logicalResources[handle.Index];
        if (res.Kind == ResourceKind.Transient)
        {
            return (uint)res.PhysicalPoolIndex < (uint)_transientPool.Count
                ? _transientPool[res.PhysicalPoolIndex].Handle
                : default;
        }
        return res.ExternalHandle;
    }

    internal GpuComputeBufferHandle ResolveComputeBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].ComputeHandle
                : default;
        }
        return buf.ExternalComputeHandle;
    }

    internal GpuIndirectBufferHandle ResolveIndirectBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].IndirectHandle
                : default;
        }
        return buf.ExternalIndirectHandle;
    }

    internal GpuBufferHandle ResolveGpuBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].GpuHandle
                : default;
        }
        return buf.ExternalGpuBufferHandle;
    }

    internal GpuAppendBufferHandle ResolveAppendBuffer(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return default;
        }
        var buf = _logicalBuffers[handle.Index];
        if (buf.Kind == ResourceKind.Transient)
        {
            return (uint)buf.PhysicalPoolIndex < (uint)_transientBufferPool.Count
                ? _transientBufferPool[buf.PhysicalPoolIndex].AppendHandle
                : default;
        }
        return buf.ExternalAppendHandle;
    }

    internal int GetPhysicalSlotIndex(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return -1;
        }
        return _logicalResources[handle.Index].PhysicalPoolIndex;
    }

    internal int GetPhysicalBufferSlotIndex(Scene3DGraphBufferHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalBuffers.Count)
        {
            return -1;
        }
        return _logicalBuffers[handle.Index].PhysicalPoolIndex;
    }

    private void RunDeadPassCulling(out int culledPassCount)
    {
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var r = _logicalResources[i];
            r.IsLive = r.Kind != ResourceKind.Transient;
            _logicalResources[i] = r;
        }
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var b = _logicalBuffers[i];
            b.IsLive = b.Kind != ResourceKind.Transient;
            _logicalBuffers[i] = b;
        }

        // Seed live passes: pinned passes (!AllowPassCulling) or passes writing an external/persistent resource.
        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            bool live = !pass.AllowPassCulling;
            if (!live)
            {
                int end = pass.AccessStart + pass.AccessCount;
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsWrite())
                    {
                        continue;
                    }
                    bool externalOrPersistent = acc.IsBuffer
                        ? _logicalBuffers[acc.ResourceIndex].Kind != ResourceKind.Transient
                        : _logicalResources[acc.ResourceIndex].Kind != ResourceKind.Transient;
                    if (externalOrPersistent)
                    {
                        live = true;
                        break;
                    }
                }
            }
            pass.IsLive = live;
            _passes[p] = pass;
        }

        // Backward propagation: any pass writing a resource consumed by a downstream live pass is live.
        for (int p = _passes.Count - 1; p >= 0; p--)
        {
            var pass = _passes[p];
            int end = pass.AccessStart + pass.AccessCount;

            if (!pass.IsLive)
            {
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsWrite())
                    {
                        continue;
                    }
                    bool consumedDownstream = acc.IsBuffer
                        ? _logicalBuffers[acc.ResourceIndex].IsLive
                        : _logicalResources[acc.ResourceIndex].IsLive;
                    if (consumedDownstream)
                    {
                        pass.IsLive = true;
                        _passes[p] = pass;
                        break;
                    }
                }
            }

            if (pass.IsLive)
            {
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsRead())
                    {
                        continue;
                    }
                    if (acc.IsBuffer)
                    {
                        var b = _logicalBuffers[acc.ResourceIndex];
                        b.IsLive = true;
                        _logicalBuffers[acc.ResourceIndex] = b;
                    }
                    else
                    {
                        var r = _logicalResources[acc.ResourceIndex];
                        r.IsLive = true;
                        _logicalResources[acc.ResourceIndex] = r;
                    }
                }
            }
        }

        culledPassCount = 0;
        for (int p = 0; p < _passes.Count; p++)
        {
            if (!_passes[p].IsLive)
            {
                culledPassCount++;
            }
        }
    }

    private void EvaluateTextureAccessBarrier(
        int passIndex,
        in PassRecord pass,
        in Scene3DGraphResourceAccess acc,
        bool requiresQfot,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var res = _logicalResources[acc.ResourceIndex];
        bool isDepth = PreviewTextureFormatInfo.IsDepthFormat(res.Desc.Format);
        int mipStart = acc.MipLevel >= 0 ? Math.Clamp(acc.MipLevel, 0, res.SubresourceStateCount - 1) : 0;
        int mipEnd = acc.MipLevel >= 0 ? mipStart + 1 : res.SubresourceStateCount;

        // Track whether we can coalesce a whole-texture barrier (when all mips share identical prior state).
        bool wholeTextureUniform = acc.MipLevel < 0 && res.SubresourceStateCount > 1;
        if (wholeTextureUniform)
        {
            var first = _textureSubresourceStates[res.SubresourceStateStart];
            for (int m = 1; m < res.SubresourceStateCount; m++)
            {
                var cur = _textureSubresourceStates[res.SubresourceStateStart + m];
                if (cur.HasBeenAccessed != first.HasBeenAccessed
                    || cur.LastPassIndex != first.LastPassIndex
                    || cur.LastAccess != first.LastAccess
                    || cur.LastPassKind != first.LastPassKind
                    || cur.LastQueueFamily != first.LastQueueFamily
                    || cur.CurrentLayout != first.CurrentLayout)
                {
                    wholeTextureUniform = false;
                    break;
                }
            }
        }

        if (wholeTextureUniform)
        {
            var state = _textureSubresourceStates[res.SubresourceStateStart];
            EvaluateSingleResourceState(
                passIndex,
                in pass,
                isBuffer: false,
                resourceIndex: acc.ResourceIndex,
                mipLevel: -1,
                isDepthFormat: isDepth,
                nextAccess: acc.Access,
                nextBindingSlot: acc.BindingSlot,
                requiresQfot: requiresQfot,
                ref state,
                ref nextSemaphoreId,
                ref d3d11UavUnbinds,
                ref d3d11SrvUnbinds,
                ref eliminatedRedundantBarriers,
                ref qfotTransitions);

            for (int m = 0; m < res.SubresourceStateCount; m++)
            {
                _textureSubresourceStates[res.SubresourceStateStart + m] = state;
            }
            return;
        }

        for (int m = mipStart; m < mipEnd; m++)
        {
            int stateIdx = res.SubresourceStateStart + m;
            var state = _textureSubresourceStates[stateIdx];
            int reportedMip = acc.MipLevel >= 0 || res.SubresourceStateCount > 1 ? m : -1;
            EvaluateSingleResourceState(
                passIndex,
                in pass,
                isBuffer: false,
                resourceIndex: acc.ResourceIndex,
                mipLevel: reportedMip,
                isDepthFormat: isDepth,
                nextAccess: acc.Access,
                nextBindingSlot: acc.BindingSlot,
                requiresQfot: requiresQfot,
                ref state,
                ref nextSemaphoreId,
                ref d3d11UavUnbinds,
                ref d3d11SrvUnbinds,
                ref eliminatedRedundantBarriers,
                ref qfotTransitions);
            _textureSubresourceStates[stateIdx] = state;
        }
    }

    private void EvaluateBufferAccessBarrier(
        int passIndex,
        in PassRecord pass,
        in Scene3DGraphResourceAccess acc,
        bool requiresQfot,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var state = _bufferStates[acc.ResourceIndex];
        EvaluateSingleResourceState(
            passIndex,
            in pass,
            isBuffer: true,
            resourceIndex: acc.ResourceIndex,
            mipLevel: -1,
            isDepthFormat: false,
            nextAccess: acc.Access,
            nextBindingSlot: acc.BindingSlot,
            requiresQfot: requiresQfot,
            ref state,
            ref nextSemaphoreId,
            ref d3d11UavUnbinds,
            ref d3d11SrvUnbinds,
            ref eliminatedRedundantBarriers,
            ref qfotTransitions);
        _bufferStates[acc.ResourceIndex] = state;
    }

    private void EvaluateSingleResourceState(
        int passIndex,
        in PassRecord pass,
        bool isBuffer,
        int resourceIndex,
        int mipLevel,
        bool isDepthFormat,
        Scene3DRenderGraphAccess nextAccess,
        int nextBindingSlot,
        bool requiresQfot,
        ref TrackedResourceState state,
        ref int nextSemaphoreId,
        ref int d3d11UavUnbinds,
        ref int d3d11SrvUnbinds,
        ref int eliminatedRedundantBarriers,
        ref int qfotTransitions)
    {
        var nextLayout = VulkanComputeBarrierPlanner.ResolveImageLayout(pass.Kind, nextAccess, isBuffer, isDepthFormat);

        if (!state.HasBeenAccessed)
        {
            // Initial use of resource in this frame.
            state.HasBeenAccessed = true;
            state.LastPassIndex = passIndex;
            state.LastPassKind = pass.Kind;
            state.LastAccess = nextAccess;
            state.LastQueueFamily = pass.QueueFamilyIndex;
            state.CurrentLayout = nextLayout;
            state.LastBindingSlot = nextBindingSlot;
            return;
        }

        if (state.LastPassIndex == passIndex)
        {
            // Same-pass combined access (e.g. different subresource handled separately, or combined flags).
            state.LastAccess |= nextAccess;
            state.CurrentLayout = nextLayout;
            if (nextBindingSlot >= 0) state.LastBindingSlot = nextBindingSlot;
            return;
        }

        bool prevWrite = state.LastAccess.IsWrite();
        bool nextWrite = nextAccess.IsWrite();
        bool layoutChanged = !isBuffer && state.CurrentLayout != nextLayout;

        var producerPass = _passes[state.LastPassIndex];
        bool crossQueue = producerPass.RunsOnAsyncComputeQueue != pass.RunsOnAsyncComputeQueue;
        bool crossFamily = requiresQfot && state.LastQueueFamily != pass.QueueFamilyIndex;

        bool prevUav = state.LastAccess.IsUnorderedAccess(state.LastPassKind);
        bool nextUav = nextAccess.IsUnorderedAccess(pass.Kind);
        bool prevSrv = state.LastAccess.IsShaderResourceRead(state.LastPassKind);
        bool nextSrv = nextAccess.IsShaderResourceRead(pass.Kind);

        bool needsD3D11UavUnbind = prevUav && !nextUav;
        bool needsD3D11SrvUnbind = prevSrv && (nextUav
            || (nextAccess & (Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.DepthAttachment)) != 0);

        Scene3DGraphBarrierHazardKind hazardKind;
        if (prevWrite && !nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.ReadAfterWrite;
        }
        else if (prevWrite && nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.WriteAfterWrite;
        }
        else if (!prevWrite && nextWrite)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.WriteAfterRead;
        }
        else if (layoutChanged || crossQueue)
        {
            hazardKind = Scene3DGraphBarrierHazardKind.LayoutTransition;
        }
        else
        {
            // Pure Read -> Read on same queue & compatible layout: no barrier needed!
            eliminatedRedundantBarriers++;
            state.LastPassIndex = passIndex;
            state.LastPassKind = pass.Kind;
            state.LastAccess = nextAccess;
            if (nextBindingSlot >= 0) state.LastBindingSlot = nextBindingSlot;
            return;
        }

        if (needsD3D11UavUnbind) d3d11UavUnbinds++;
        if (needsD3D11SrvUnbind) d3d11SrvUnbinds++;

        var vk = VulkanComputeBarrierPlanner.ResolveTransition(
            state.LastPassKind,
            pass.Kind,
            state.LastAccess,
            nextAccess,
            isBuffer,
            isDepthFormat,
            hazardKind,
            state.CurrentLayout,
            nextLayout);

        if (crossQueue)
        {
            var syncKind = pass.RunsOnAsyncComputeQueue
                ? Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence
                : Scene3DGraphSyncPointKind.AsyncComputeToGraphicsFence;
            RegisterCrossQueueSyncPoint(
                state.LastPassIndex,
                passIndex,
                syncKind,
                state.LastQueueFamily,
                pass.QueueFamilyIndex,
                ref nextSemaphoreId);
        }

        if (crossFamily)
        {
            // Emit explicit Vulkan Queue Family Ownership Transfer (Release on source family + Acquire on destination family).
            qfotTransitions++;
            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: Scene3DGraphBarrierHazardKind.QueueOwnershipRelease,
                RequiresD3D11UavUnbind: needsD3D11UavUnbind,
                RequiresD3D11SrvUnbind: needsD3D11SrvUnbind,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: vk.SrcStageMask,
                VkDstStageMask: VulkanApi.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                VkSrcAccessMask: vk.SrcAccessMask,
                VkDstAccessMask: 0u,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: state.LastQueueFamily,
                VkDstQueueFamily: pass.QueueFamilyIndex,
                IsCrossQueueHandoff: true,
                IsExecutionOnly: false));

            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: Scene3DGraphBarrierHazardKind.QueueOwnershipAcquire,
                RequiresD3D11UavUnbind: false,
                RequiresD3D11SrvUnbind: false,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: VulkanApi.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                VkDstStageMask: vk.DstStageMask,
                VkSrcAccessMask: 0u,
                VkDstAccessMask: vk.DstAccessMask,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: state.LastQueueFamily,
                VkDstQueueFamily: pass.QueueFamilyIndex,
                IsCrossQueueHandoff: true,
                IsExecutionOnly: false));
        }
        else
        {
            _compiledBarriers.Add(new Scene3DGraphBarrier(
                ProducerPassIndex: state.LastPassIndex,
                ConsumerPassIndex: passIndex,
                IsBuffer: isBuffer,
                ResourceIndex: resourceIndex,
                MipLevel: mipLevel,
                ProducerPassKind: state.LastPassKind,
                ConsumerPassKind: pass.Kind,
                PreviousAccess: state.LastAccess,
                NextAccess: nextAccess,
                HazardKind: hazardKind,
                RequiresD3D11UavUnbind: needsD3D11UavUnbind,
                RequiresD3D11SrvUnbind: needsD3D11SrvUnbind,
                PreviousBindingSlot: state.LastBindingSlot,
                VkSrcStageMask: vk.SrcStageMask,
                VkDstStageMask: vk.DstStageMask,
                VkSrcAccessMask: vk.SrcAccessMask,
                VkDstAccessMask: vk.DstAccessMask,
                VkOldLayout: vk.OldLayout,
                VkNewLayout: vk.NewLayout,
                VkSrcQueueFamily: VulkanApi.VK_QUEUE_FAMILY_IGNORED,
                VkDstQueueFamily: VulkanApi.VK_QUEUE_FAMILY_IGNORED,
                IsCrossQueueHandoff: crossQueue,
                IsExecutionOnly: vk.IsExecutionOnly));
        }

        state.LastPassIndex = passIndex;
        state.LastPassKind = pass.Kind;
        state.LastAccess = nextAccess;
        state.LastQueueFamily = pass.QueueFamilyIndex;
        state.CurrentLayout = nextLayout;
        state.LastBindingSlot = nextBindingSlot;
    }

    private void RegisterCrossQueueSyncPoint(
        int signalPassIndex,
        int waitPassIndex,
        Scene3DGraphSyncPointKind kind,
        uint signalQueueFamily,
        uint waitQueueFamily,
        ref int nextSemaphoreId)
    {
        for (int i = 0; i < _compiledSyncPoints.Count; i++)
        {
            var existing = _compiledSyncPoints[i];
            if (existing.SignalPassIndex == signalPassIndex
                && existing.WaitPassIndex == waitPassIndex
                && existing.Kind == kind)
            {
                return;
            }
        }

        _compiledSyncPoints.Add(new Scene3DGraphQueueSyncPoint(
            SignalPassIndex: signalPassIndex,
            WaitPassIndex: waitPassIndex,
            Kind: kind,
            SignalQueueFamily: signalQueueFamily,
            WaitQueueFamily: waitQueueFamily,
            SemaphoreId: nextSemaphoreId++));
    }

    private int ExtendAsyncComputeTransientLifetimes()
    {
        // Initialize effective lifetimes equal to raw lifetimes.
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var r = _logicalResources[i];
            r.EffectiveFirstPass = r.FirstPass;
            r.EffectiveLastPass = r.LastPass;
            _logicalResources[i] = r;
        }
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var b = _logicalBuffers[i];
            b.EffectiveFirstPass = b.FirstPass;
            b.EffectiveLastPass = b.LastPass;
            _logicalBuffers[i] = b;
        }

        if (_passes.Count == 0)
        {
            return 0;
        }

        // For every live async compute pass, determine its graphics fork pass (wait-on-graphics)
        // and its graphics join pass (first graphics pass waiting on the async compute fence).
        int lastLivePass = _passes.Count - 1;
        while (lastLivePass >= 0 && !_passes[lastLivePass].IsLive)
        {
            lastLivePass--;
        }

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }

            int forkPass = p;
            int joinPass = -1;

            for (int s = 0; s < _compiledSyncPoints.Count; s++)
            {
                var sync = _compiledSyncPoints[s];
                if (sync.Kind == Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence && sync.WaitPassIndex == p)
                {
                    if (sync.SignalPassIndex < forkPass)
                    {
                        forkPass = sync.SignalPassIndex;
                    }
                }
                else if (sync.Kind == Scene3DGraphSyncPointKind.AsyncComputeToGraphicsFence && sync.SignalPassIndex == p)
                {
                    if (joinPass < 0 || sync.WaitPassIndex > joinPass)
                    {
                        joinPass = sync.WaitPassIndex;
                    }
                }
            }

            pass.AsyncForkPass = forkPass;
            pass.AsyncJoinPass = joinPass;
            _passes[p] = pass;
        }

        // Propagate join pass backward along async-to-async dependency chains so intermediate
        // async passes stay pinned through their downstream async consumer's graphics join fence.
        for (int i = _compiledBarriers.Count - 1; i >= 0; i--)
        {
            var b = _compiledBarriers[i];
            if (b.ProducerPassIndex < 0 || b.ConsumerPassIndex < 0)
            {
                continue;
            }
            var prod = _passes[b.ProducerPassIndex];
            var cons = _passes[b.ConsumerPassIndex];
            if (prod.IsLive && cons.IsLive && prod.RunsOnAsyncComputeQueue && cons.RunsOnAsyncComputeQueue)
            {
                if (cons.AsyncJoinPass >= 0 && (prod.AsyncJoinPass < 0 || cons.AsyncJoinPass > prod.AsyncJoinPass))
                {
                    prod.AsyncJoinPass = cons.AsyncJoinPass;
                    _passes[b.ProducerPassIndex] = prod;
                }
            }
        }

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }
            if (pass.AsyncJoinPass < 0)
            {
                pass.AsyncJoinPass = Math.Max(p, lastLivePass);
                _passes[p] = pass;
            }
        }

        // Propagate extended lifetimes to every transient resource touched by an async compute pass.
        int extensions = 0;
        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }

            int forkPass = pass.AsyncForkPass;
            int joinPass = pass.AsyncJoinPass;
            int end = pass.AccessStart + pass.AccessCount;

            for (int a = pass.AccessStart; a < end; a++)
            {
                var acc = _passAccesses[a];
                if (acc.IsBuffer)
                {
                    var b = _logicalBuffers[acc.ResourceIndex];
                    if (b.Kind != ResourceKind.Transient || b.EffectiveLastPass < b.EffectiveFirstPass)
                    {
                        continue;
                    }
                    bool extended = false;
                    if (forkPass < b.EffectiveFirstPass)
                    {
                        b.EffectiveFirstPass = forkPass;
                        extended = true;
                    }
                    if (joinPass > b.EffectiveLastPass)
                    {
                        b.EffectiveLastPass = joinPass;
                        extended = true;
                    }
                    if (extended)
                    {
                        _logicalBuffers[acc.ResourceIndex] = b;
                        extensions++;
                    }
                }
                else
                {
                    var r = _logicalResources[acc.ResourceIndex];
                    if (r.Kind != ResourceKind.Transient || r.EffectiveLastPass < r.EffectiveFirstPass)
                    {
                        continue;
                    }
                    bool extended = false;
                    if (forkPass < r.EffectiveFirstPass)
                    {
                        r.EffectiveFirstPass = forkPass;
                        extended = true;
                    }
                    if (joinPass > r.EffectiveLastPass)
                    {
                        r.EffectiveLastPass = joinPass;
                        extended = true;
                    }
                    if (extended)
                    {
                        _logicalResources[acc.ResourceIndex] = r;
                        extensions++;
                    }
                }
            }
        }

        return extensions;
    }

    private void AllocateTransientTextures(
        out int logicalTransientCount,
        out int aliasedReuses,
        out long naiveTransientBytes,
        out int activePhysicalCount,
        out int totalPhysicalPool,
        out long activeVramBytes)
    {
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            slot.LastAssignedPass = -1;
            slot.UsedThisFrame = false;
            _transientPool[p] = slot;
        }

        logicalTransientCount = 0;
        aliasedReuses = 0;
        naiveTransientBytes = 0;

        _transientOrderScratch.Clear();
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var res = _logicalResources[i];
            if (res.Kind == ResourceKind.Transient && res.EffectiveLastPass >= res.EffectiveFirstPass)
            {
                _transientOrderScratch.Add(i);
            }
        }
        // Sort transient resources by (EffectiveFirstPass, EffectiveLastPass) for optimal interval-graph aliasing.
        for (int k = 1; k < _transientOrderScratch.Count; k++)
        {
            int keyIdx = _transientOrderScratch[k];
            var keyRes = _logicalResources[keyIdx];
            int j = k - 1;
            while (j >= 0)
            {
                var prevRes = _logicalResources[_transientOrderScratch[j]];
                if (prevRes.EffectiveFirstPass < keyRes.EffectiveFirstPass
                    || (prevRes.EffectiveFirstPass == keyRes.EffectiveFirstPass && prevRes.EffectiveLastPass <= keyRes.EffectiveLastPass))
                {
                    break;
                }
                _transientOrderScratch[j + 1] = _transientOrderScratch[j];
                j--;
            }
            _transientOrderScratch[j + 1] = keyIdx;
        }

        for (int order = 0; order < _transientOrderScratch.Count; order++)
        {
            int i = _transientOrderScratch[order];
            var res = _logicalResources[i];

            logicalTransientCount++;
            long estBytes = res.Desc.EstimateBytes();
            naiveTransientBytes += estBytes;

            int chosenSlot = -1;
            int freeReleasedSlot = -1;
            for (int p = 0; p < _transientPool.Count; p++)
            {
                var slot = _transientPool[p];
                if (slot.Released)
                {
                    if (freeReleasedSlot < 0)
                    {
                        freeReleasedSlot = p;
                    }
                    continue;
                }

                // Alias whenever descriptors match and effective lifetimes do not overlap.
                if (slot.Desc == res.Desc && slot.LastAssignedPass < res.EffectiveFirstPass)
                {
                    chosenSlot = p;
                    break;
                }
            }

            if (chosenSlot >= 0)
            {
                var slot = _transientPool[chosenSlot];
                if (slot.UsedThisFrame)
                {
                    aliasedReuses++;
                }
                slot.LastAssignedPass = res.EffectiveLastPass;
                slot.LastUsedFrameId = _frameId;
                slot.UsedThisFrame = true;
                _transientPool[chosenSlot] = slot;
                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
            else
            {
                var gpuHandle = _device.CreateTexture(res.Desc.ToPreviewDesc());
                var newSlot = new PhysicalTransientSlot
                {
                    Desc = res.Desc,
                    Handle = gpuHandle,
                    EstimatedBytes = estBytes,
                    LastAssignedPass = res.EffectiveLastPass,
                    LastUsedFrameId = _frameId,
                    UsedThisFrame = true,
                    Released = false
                };
                if (freeReleasedSlot >= 0)
                {
                    _transientPool[freeReleasedSlot] = newSlot;
                    chosenSlot = freeReleasedSlot;
                }
                else
                {
                    chosenSlot = _transientPool.Count;
                    _transientPool.Add(newSlot);
                }

                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
        }

        activePhysicalCount = 0;
        totalPhysicalPool = 0;
        activeVramBytes = 0;
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (slot.Released || !slot.Handle.IsValid)
            {
                continue;
            }

            totalPhysicalPool++;
            if (slot.UsedThisFrame)
            {
                activePhysicalCount++;
                activeVramBytes += slot.EstimatedBytes;
            }
        }
    }

    private void AllocateTransientBuffers(
        out int logicalTransientBufferCount,
        out int aliasedBufferReuses,
        out long naiveBufferBytes,
        out int activePhysicalBuffers,
        out long activeBufferBytes)
    {
        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            slot.LastAssignedPass = -1;
            slot.UsedThisFrame = false;
            _transientBufferPool[p] = slot;
        }

        logicalTransientBufferCount = 0;
        aliasedBufferReuses = 0;
        naiveBufferBytes = 0;

        _transientOrderScratch.Clear();
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var buf = _logicalBuffers[i];
            if (buf.Kind == ResourceKind.Transient && buf.EffectiveLastPass >= buf.EffectiveFirstPass)
            {
                _transientOrderScratch.Add(i);
            }
        }
        // Sort transient buffers by (EffectiveFirstPass, EffectiveLastPass) for optimal interval-graph aliasing.
        for (int k = 1; k < _transientOrderScratch.Count; k++)
        {
            int keyIdx = _transientOrderScratch[k];
            var keyBuf = _logicalBuffers[keyIdx];
            int j = k - 1;
            while (j >= 0)
            {
                var prevBuf = _logicalBuffers[_transientOrderScratch[j]];
                if (prevBuf.EffectiveFirstPass < keyBuf.EffectiveFirstPass
                    || (prevBuf.EffectiveFirstPass == keyBuf.EffectiveFirstPass && prevBuf.EffectiveLastPass <= keyBuf.EffectiveLastPass))
                {
                    break;
                }
                _transientOrderScratch[j + 1] = _transientOrderScratch[j];
                j--;
            }
            _transientOrderScratch[j + 1] = keyIdx;
        }

        for (int order = 0; order < _transientOrderScratch.Count; order++)
        {
            int i = _transientOrderScratch[order];
            var buf = _logicalBuffers[i];

            logicalTransientBufferCount++;
            long estBytes = buf.Desc.EstimateBytes();
            naiveBufferBytes += estBytes;

            int chosenSlot = -1;
            int freeReleasedSlot = -1;
            for (int p = 0; p < _transientBufferPool.Count; p++)
            {
                var slot = _transientBufferPool[p];
                if (slot.Released)
                {
                    if (freeReleasedSlot < 0)
                    {
                        freeReleasedSlot = p;
                    }
                    continue;
                }

                if (slot.Desc == buf.Desc && slot.LastAssignedPass < buf.EffectiveFirstPass)
                {
                    chosenSlot = p;
                    break;
                }
            }

            if (chosenSlot >= 0)
            {
                var slot = _transientBufferPool[chosenSlot];
                if (slot.UsedThisFrame)
                {
                    aliasedBufferReuses++;
                }
                slot.LastAssignedPass = buf.EffectiveLastPass;
                slot.LastUsedFrameId = _frameId;
                slot.UsedThisFrame = true;
                _transientBufferPool[chosenSlot] = slot;
                buf.PhysicalPoolIndex = chosenSlot;
                _logicalBuffers[i] = buf;
            }
            else
            {
                var newSlot = CreatePhysicalBufferSlot(buf.Desc, estBytes, buf.EffectiveLastPass);
                if (freeReleasedSlot >= 0)
                {
                    _transientBufferPool[freeReleasedSlot] = newSlot;
                    chosenSlot = freeReleasedSlot;
                }
                else
                {
                    chosenSlot = _transientBufferPool.Count;
                    _transientBufferPool.Add(newSlot);
                }

                buf.PhysicalPoolIndex = chosenSlot;
                _logicalBuffers[i] = buf;
            }
        }

        activePhysicalBuffers = 0;
        activeBufferBytes = 0;
        for (int p = 0; p < _transientBufferPool.Count; p++)
        {
            var slot = _transientBufferPool[p];
            if (slot.Released || !IsBufferSlotValid(in slot))
            {
                continue;
            }
            if (slot.UsedThisFrame)
            {
                activePhysicalBuffers++;
                activeBufferBytes += slot.EstimatedBytes;
            }
        }
    }

    private PhysicalTransientBufferSlot CreatePhysicalBufferSlot(RenderGraphBufferDesc desc, long estimatedBytes, int lastAssignedPass)
    {
        var slot = new PhysicalTransientBufferSlot
        {
            Desc = desc,
            EstimatedBytes = estimatedBytes,
            LastAssignedPass = lastAssignedPass,
            LastUsedFrameId = _frameId,
            UsedThisFrame = true,
            Released = false
        };

        int elemCount = Math.Max(1, desc.ElementCount);
        int elemStride = Math.Max(4, desc.ElementStride);
        switch (desc.Kind)
        {
            case Scene3DGraphBufferKind.ComputeStructured:
                slot.ComputeHandle = _device.CreateComputeBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.IndirectArgs:
                slot.IndirectHandle = _device.CreateIndirectArgumentsBuffer(elemCount);
                break;
            case Scene3DGraphBufferKind.AppendConsume:
                slot.AppendHandle = _device.CreateAppendBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.VertexOrStructured:
                slot.GpuHandle = _device.CreateBuffer(new byte[checked(elemCount * elemStride)], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: elemStride);
                break;
        }
        return slot;
    }

    private void AllocatePersistentBufferEntry(PersistentBufferEntry entry, RenderGraphBufferDesc desc)
    {
        entry.Desc = desc;
        entry.EstimatedBytes = desc.EstimateBytes();
        int elemCount = Math.Max(1, desc.ElementCount);
        int elemStride = Math.Max(4, desc.ElementStride);
        switch (desc.Kind)
        {
            case Scene3DGraphBufferKind.ComputeStructured:
                entry.ComputeHandle = _device.CreateComputeBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.IndirectArgs:
                entry.IndirectHandle = _device.CreateIndirectArgumentsBuffer(elemCount);
                break;
            case Scene3DGraphBufferKind.AppendConsume:
                entry.AppendHandle = _device.CreateAppendBuffer(elemCount, elemStride);
                break;
            case Scene3DGraphBufferKind.VertexOrStructured:
                entry.GpuHandle = _device.CreateBuffer(new byte[checked(elemCount * elemStride)], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: elemStride);
                break;
        }
    }

    private void DestroyPersistentBufferEntry(PersistentBufferEntry entry)
    {
        if (entry.ComputeHandle.IsValid)
        {
            _device.DestroyComputeBuffer(entry.ComputeHandle);
            entry.ComputeHandle = default;
        }
        if (entry.IndirectHandle.IsValid)
        {
            _device.DestroyIndirectArgumentsBuffer(entry.IndirectHandle);
            entry.IndirectHandle = default;
        }
        if (entry.GpuHandle.IsValid)
        {
            _device.DestroyBuffer(entry.GpuHandle);
            entry.GpuHandle = default;
        }
        entry.AppendHandle = default;
    }

    private void DestroyBufferSlot(ref PhysicalTransientBufferSlot slot)
    {
        if (slot.ComputeHandle.IsValid)
        {
            _device.DestroyComputeBuffer(slot.ComputeHandle);
            slot.ComputeHandle = default;
        }
        if (slot.IndirectHandle.IsValid)
        {
            _device.DestroyIndirectArgumentsBuffer(slot.IndirectHandle);
            slot.IndirectHandle = default;
        }
        if (slot.GpuHandle.IsValid)
        {
            _device.DestroyBuffer(slot.GpuHandle);
            slot.GpuHandle = default;
        }
        slot.AppendHandle = default;
    }

    private static bool IsBufferSlotValid(in PhysicalTransientBufferSlot slot) => slot.Desc.Kind switch
    {
        Scene3DGraphBufferKind.ComputeStructured => slot.ComputeHandle.IsValid,
        Scene3DGraphBufferKind.IndirectArgs => slot.IndirectHandle.IsValid,
        Scene3DGraphBufferKind.VertexOrStructured => slot.GpuHandle.IsValid,
        Scene3DGraphBufferKind.AppendConsume => slot.AppendHandle.IsValid,
        _ => false
    };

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

    private RenderGraphResourceHandle RegisterPersistentLogical(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
    {
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = desc,
            ExternalHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    private Scene3DGraphBufferHandle RegisterPersistentLogicalBuffer(string name, PersistentBufferEntry entry)
    {
        int idx = _logicalBuffers.Count;
        _logicalBuffers.Add(new LogicalBufferResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = entry.Desc,
            ExternalComputeHandle = entry.ComputeHandle,
            ExternalIndirectHandle = entry.IndirectHandle,
            ExternalGpuBufferHandle = entry.GpuHandle,
            ExternalAppendHandle = entry.AppendHandle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1,
            EffectiveFirstPass = int.MaxValue,
            EffectiveLastPass = -1
        });
        return new Scene3DGraphBufferHandle(idx);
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

        for (int i = 0; i < _transientPool.Count; i++)
        {
            var slot = _transientPool[i];
            if (!slot.Released && slot.Handle.IsValid)
            {
                _device.DestroyTexture(slot.Handle);
            }
        }
        _transientPool.Clear();

        for (int i = 0; i < _transientBufferPool.Count; i++)
        {
            var slot = _transientBufferPool[i];
            if (!slot.Released)
            {
                DestroyBufferSlot(ref slot);
            }
        }
        _transientBufferPool.Clear();

        foreach (var entry in _persistentTextures.Values)
        {
            if (entry.Handle.IsValid)
            {
                _device.DestroyTexture(entry.Handle);
            }
        }
        _persistentTextures.Clear();

        foreach (var entry in _persistentBuffers.Values)
        {
            DestroyPersistentBufferEntry(entry);
        }
        _persistentBuffers.Clear();

        _logicalResources.Clear();
        _logicalBuffers.Clear();
        _passes.Clear();
        _passAccesses.Clear();
        _compiledBarriers.Clear();
        _compiledSyncPoints.Clear();
        _textureSubresourceStates.Clear();
        _bufferStates.Clear();
        _barrierDispatchScratch.Clear();
        _disposed = true;
    }
}
