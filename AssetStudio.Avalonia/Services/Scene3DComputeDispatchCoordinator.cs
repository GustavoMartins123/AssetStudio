#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal enum ComputeDispatchDiagnosticCode : byte
{
    Ok = 0,
    BackendComputeUnsupported = 1,
    UnsupportedComputeBytecode = 2,
    ZeroThreadGroupSize = 3,
    ZeroDispatchGroupCount = 4,
    DispatchDimensionClamped = 5,
    MissingComputeOutputTarget = 6,
    ScriptDrivenBufferMissing = 7,
    MissingConstantBufferBinding = 8,
    MissingTextureBinding = 9,
    InvalidIndirectArgsOffset = 10,
    CounterBufferUnsupported = 11,
    AsyncComputeFallbackToSingleQueue = 12
}

internal enum ComputeDispatchDiagnosticSeverity : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}

internal readonly record struct ComputeDispatchDiagnostic(
    ComputeDispatchDiagnosticCode Code,
    ComputeDispatchDiagnosticSeverity Severity,
    string ResourceName,
    int Slot,
    string Message);

internal sealed record ComputeExecutionEligibilityReport(
    bool CanExecute,
    ComputeDispatchDiagnosticCode PrimaryCode,
    string ShaderName,
    string KernelName,
    ShaderPreviewBackendKind BackendKind,
    ShaderIrFormat KernelIrFormat,
    uint EffectiveGroupsX,
    uint EffectiveGroupsY,
    uint EffectiveGroupsZ,
    bool RequiresAsyncFallback,
    IReadOnlyList<ComputeDispatchDiagnostic> Diagnostics,
    IReadOnlyList<string> MissingScriptDrivenResources);

internal readonly record struct ComputeConstantBufferBinding(
    int Slot,
    GpuBufferHandle Buffer,
    int ByteOffset = 0,
    int ByteSize = 0);

internal readonly record struct ComputeTextureBinding(
    int Slot,
    GpuTextureHandle Texture,
    int MipLevel = -1);

internal readonly record struct ComputeSamplerBinding(
    int Slot,
    GpuSamplerHandle Sampler);

internal enum ComputeSrvBufferKind : byte
{
    GpuBuffer = 0,
    ComputeBuffer = 1,
    AppendBuffer = 2,
    IndirectBuffer = 3
}

internal readonly record struct ComputeSrvBufferBinding(
    int Slot,
    ComputeSrvBufferKind Kind,
    GpuBufferHandle GpuBuffer = default,
    GpuComputeBufferHandle ComputeBuffer = default,
    GpuAppendBufferHandle AppendBuffer = default,
    GpuIndirectBufferHandle IndirectBuffer = default)
{
    internal static ComputeSrvBufferBinding FromGpuBuffer(int slot, GpuBufferHandle buffer) =>
        new(slot, ComputeSrvBufferKind.GpuBuffer, GpuBuffer: buffer);

    internal static ComputeSrvBufferBinding FromComputeBuffer(int slot, GpuComputeBufferHandle buffer) =>
        new(slot, ComputeSrvBufferKind.ComputeBuffer, ComputeBuffer: buffer);

    internal static ComputeSrvBufferBinding FromAppendBuffer(int slot, GpuAppendBufferHandle buffer) =>
        new(slot, ComputeSrvBufferKind.AppendBuffer, AppendBuffer: buffer);

    internal static ComputeSrvBufferBinding FromIndirectBuffer(int slot, GpuIndirectBufferHandle buffer) =>
        new(slot, ComputeSrvBufferKind.IndirectBuffer, IndirectBuffer: buffer);
}

internal enum ComputeUavKind : byte
{
    Texture = 0,
    TextureMip = 1,
    ComputeBuffer = 2,
    CounterBuffer = 3,
    AppendBuffer = 4,
    IndirectBuffer = 5
}

internal readonly record struct ComputeUavBinding(
    int Slot,
    ComputeUavKind Kind,
    GpuTextureHandle Texture = default,
    int MipLevel = 0,
    GpuComputeBufferHandle ComputeBuffer = default,
    GpuAppendBufferHandle AppendBuffer = default,
    GpuIndirectBufferHandle IndirectBuffer = default,
    ComputeCounterInitialMode CounterMode = ComputeCounterInitialMode.Preserve,
    uint InitialCounterValue = 0u)
{
    internal int EffectiveInitialCounter => CounterMode == ComputeCounterInitialMode.Reset
        ? unchecked((int)InitialCounterValue)
        : -1;

    internal static ComputeUavBinding FromTexture(int slot, GpuTextureHandle texture) =>
        new(slot, ComputeUavKind.Texture, Texture: texture);

    internal static ComputeUavBinding FromTextureMip(int slot, GpuTextureHandle texture, int mipLevel) =>
        new(slot, ComputeUavKind.TextureMip, Texture: texture, MipLevel: mipLevel);

    internal static ComputeUavBinding FromComputeBuffer(int slot, GpuComputeBufferHandle buffer) =>
        new(slot, ComputeUavKind.ComputeBuffer, ComputeBuffer: buffer);

    internal static ComputeUavBinding FromCounterBuffer(
        int slot,
        GpuComputeBufferHandle buffer,
        ComputeCounterInitialMode mode = ComputeCounterInitialMode.Preserve,
        uint initialValue = 0u) =>
        new(slot, ComputeUavKind.CounterBuffer, ComputeBuffer: buffer, CounterMode: mode, InitialCounterValue: initialValue);

    internal static ComputeUavBinding FromAppendBuffer(
        int slot,
        GpuAppendBufferHandle buffer,
        ComputeCounterInitialMode mode = ComputeCounterInitialMode.Preserve,
        uint initialValue = 0u) =>
        new(slot, ComputeUavKind.AppendBuffer, AppendBuffer: buffer, CounterMode: mode, InitialCounterValue: initialValue);

    internal static ComputeUavBinding FromIndirectBuffer(int slot, GpuIndirectBufferHandle buffer) =>
        new(slot, ComputeUavKind.IndirectBuffer, IndirectBuffer: buffer);
}

internal readonly struct Scene3DComputeResourceBindings
{
    public IReadOnlyDictionary<int, GpuBufferHandle>? ConstantBuffersBySlot { get; init; }
    public IReadOnlyDictionary<int, GpuTextureHandle>? InputTexturesBySlot { get; init; }
    public IReadOnlyDictionary<int, ComputeSrvBufferBinding>? InputBuffersBySlot { get; init; }
    public IReadOnlyDictionary<int, ComputeUavBinding>? OutputUavsBySlot { get; init; }
    public IReadOnlySet<string>? AvailableSceneResourceNames { get; init; }
    public bool HasCustomBytecodeTranslator { get; init; }
}

internal readonly record struct Scene3DComputeExecutionTelemetry(
    int DispatchesExecuted,
    int AsyncDispatchesExecuted,
    int IndirectDispatchesExecuted,
    int CounterCopiesExecuted,
    int AsyncWaitsExecuted,
    int UavUnbindsEmitted,
    int SrvUnbindsEmitted,
    int ClampedDispatchesCount,
    int SkippedIneligibleDispatchesCount);

internal sealed class Scene3DComputeStageHazardTracker
{
    private enum TrackedResourceKind : byte
    {
        None = 0,
        Texture = 1,
        ComputeBuffer = 2,
        GpuBuffer = 3,
        AppendBuffer = 4,
        IndirectBuffer = 5
    }

    private struct BoundUavSlot
    {
        public int Slot;
        public TrackedResourceKind Kind;
        public int HandleId;
        public int MipLevel;
        public bool Active;
    }

    private struct BoundSrvSlot
    {
        public ShaderPreviewProgramKind Stage;
        public int Slot;
        public TrackedResourceKind Kind;
        public int HandleId;
        public int MipLevel;
        public bool Active;
    }

    private readonly List<BoundUavSlot> _activeUavs = new(16);
    private readonly List<BoundSrvSlot> _activeSrvs = new(32);

    public int UavUnbindsEmitted { get; private set; }
    public int SrvUnbindsEmitted { get; private set; }
    public int ActiveUavCount
    {
        get
        {
            int c = 0;
            for (int i = 0; i < _activeUavs.Count; i++)
            {
                if (_activeUavs[i].Active) c++;
            }
            return c;
        }
    }

    public int ActiveSrvCount
    {
        get
        {
            int c = 0;
            for (int i = 0; i < _activeSrvs.Count; i++)
            {
                if (_activeSrvs[i].Active) c++;
            }
            return c;
        }
    }

    public void ResetStats()
    {
        UavUnbindsEmitted = 0;
        SrvUnbindsEmitted = 0;
    }

    public void ResetBindings()
    {
        for (int i = 0; i < _activeUavs.Count; i++)
        {
            var u = _activeUavs[i];
            u.Active = false;
            _activeUavs[i] = u;
        }
        for (int i = 0; i < _activeSrvs.Count; i++)
        {
            var s = _activeSrvs[i];
            s.Active = false;
            _activeSrvs[i] = s;
        }
    }

    public void BindTextureSrv(IShaderPreviewDevice device, ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel = -1)
    {
        if (texture.IsValid)
        {
            UnbindConflictingUavs(device, TrackedResourceKind.Texture, texture.Id, mipLevel);
        }

        if (mipLevel >= 0)
        {
            device.SetTextureMip(stage, slot, texture, mipLevel);
        }
        else
        {
            device.SetTexture(stage, slot, texture);
        }

        RecordSrvBinding(stage, slot, TrackedResourceKind.Texture, texture.Id, mipLevel, texture.IsValid);
    }

    public void BindBufferSrv(IShaderPreviewDevice device, ShaderPreviewProgramKind stage, in ComputeSrvBufferBinding binding)
    {
        switch (binding.Kind)
        {
            case ComputeSrvBufferKind.GpuBuffer:
                if (binding.GpuBuffer.IsValid)
                {
                    UnbindConflictingUavs(device, TrackedResourceKind.GpuBuffer, binding.GpuBuffer.Id, -1);
                }
                device.SetStructuredBuffer(stage, binding.Slot, binding.GpuBuffer);
                RecordSrvBinding(stage, binding.Slot, TrackedResourceKind.GpuBuffer, binding.GpuBuffer.Id, -1, binding.GpuBuffer.IsValid);
                break;

            case ComputeSrvBufferKind.ComputeBuffer:
                if (binding.ComputeBuffer.IsValid)
                {
                    UnbindConflictingUavs(device, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1);
                }
                device.SetStructuredBuffer(stage, binding.Slot, binding.ComputeBuffer);
                RecordSrvBinding(stage, binding.Slot, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1, binding.ComputeBuffer.IsValid);
                break;

            case ComputeSrvBufferKind.AppendBuffer:
                if (binding.AppendBuffer.IsValid)
                {
                    UnbindConflictingUavs(device, TrackedResourceKind.AppendBuffer, binding.AppendBuffer.Id, -1);
                }
                device.SetStructuredBuffer(stage, binding.Slot, binding.AppendBuffer);
                RecordSrvBinding(stage, binding.Slot, TrackedResourceKind.AppendBuffer, binding.AppendBuffer.Id, -1, binding.AppendBuffer.IsValid);
                break;

            case ComputeSrvBufferKind.IndirectBuffer:
                if (binding.IndirectBuffer.IsValid)
                {
                    UnbindConflictingUavs(device, TrackedResourceKind.IndirectBuffer, binding.IndirectBuffer.Id, -1);
                }
                device.SetIndirectArgumentsBuffer(stage, binding.Slot, binding.IndirectBuffer);
                RecordSrvBinding(stage, binding.Slot, TrackedResourceKind.IndirectBuffer, binding.IndirectBuffer.Id, -1, binding.IndirectBuffer.IsValid);
                break;
        }
    }

    public void BindUav(IShaderPreviewDevice device, in ComputeUavBinding binding)
    {
        switch (binding.Kind)
        {
            case ComputeUavKind.Texture:
                if (binding.Texture.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.Texture, binding.Texture.Id, -1);
                }
                device.SetComputeOutput(binding.Slot, binding.Texture);
                RecordUavBinding(binding.Slot, TrackedResourceKind.Texture, binding.Texture.Id, -1, binding.Texture.IsValid);
                break;

            case ComputeUavKind.TextureMip:
                if (binding.Texture.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.Texture, binding.Texture.Id, binding.MipLevel);
                }
                device.SetComputeOutputMip(binding.Slot, binding.Texture, binding.MipLevel);
                RecordUavBinding(binding.Slot, TrackedResourceKind.Texture, binding.Texture.Id, binding.MipLevel, binding.Texture.IsValid);
                break;

            case ComputeUavKind.ComputeBuffer:
                if (binding.ComputeBuffer.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1);
                }
                device.SetComputeOutput(binding.Slot, binding.ComputeBuffer);
                RecordUavBinding(binding.Slot, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1, binding.ComputeBuffer.IsValid);
                break;

            case ComputeUavKind.CounterBuffer:
                if (binding.ComputeBuffer.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1);
                }
                device.SetComputeOutputWithCounter(binding.Slot, binding.ComputeBuffer, binding.EffectiveInitialCounter);
                RecordUavBinding(binding.Slot, TrackedResourceKind.ComputeBuffer, binding.ComputeBuffer.Id, -1, binding.ComputeBuffer.IsValid);
                break;

            case ComputeUavKind.AppendBuffer:
                if (binding.AppendBuffer.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.AppendBuffer, binding.AppendBuffer.Id, -1);
                }
                device.SetComputeOutputAppend(binding.Slot, binding.AppendBuffer, binding.EffectiveInitialCounter);
                RecordUavBinding(binding.Slot, TrackedResourceKind.AppendBuffer, binding.AppendBuffer.Id, -1, binding.AppendBuffer.IsValid);
                break;

            case ComputeUavKind.IndirectBuffer:
                if (binding.IndirectBuffer.IsValid)
                {
                    UnbindConflictingSrvs(device, TrackedResourceKind.IndirectBuffer, binding.IndirectBuffer.Id, -1);
                }
                device.SetComputeOutputIndirect(binding.Slot, binding.IndirectBuffer);
                RecordUavBinding(binding.Slot, TrackedResourceKind.IndirectBuffer, binding.IndirectBuffer.Id, -1, binding.IndirectBuffer.IsValid);
                break;
        }
    }

    public void UnbindIndirectBufferFromUav(IShaderPreviewDevice device, GpuIndirectBufferHandle argsBuffer)
    {
        if (argsBuffer.IsValid)
        {
            UnbindConflictingUavs(device, TrackedResourceKind.IndirectBuffer, argsBuffer.Id, -1);
        }
    }

    public void UnbindAllActiveUavs(IShaderPreviewDevice device)
    {
        for (int i = 0; i < _activeUavs.Count; i++)
        {
            var entry = _activeUavs[i];
            if (!entry.Active)
            {
                continue;
            }
            EmitSingleUavUnbind(device, in entry);
            entry.Active = false;
            _activeUavs[i] = entry;
        }
    }

    public void UnbindAllActiveComputeSrvs(IShaderPreviewDevice device)
    {
        for (int i = 0; i < _activeSrvs.Count; i++)
        {
            var entry = _activeSrvs[i];
            if (!entry.Active || entry.Stage != ShaderPreviewProgramKind.Compute)
            {
                continue;
            }
            EmitSingleSrvUnbind(device, in entry);
            entry.Active = false;
            _activeSrvs[i] = entry;
        }
    }

    private void UnbindConflictingUavs(IShaderPreviewDevice device, TrackedResourceKind kind, int handleId, int mipLevel)
    {
        for (int i = 0; i < _activeUavs.Count; i++)
        {
            var entry = _activeUavs[i];
            if (!entry.Active || entry.Kind != kind || entry.HandleId != handleId)
            {
                continue;
            }
            if (!SubresourceOverlaps(entry.MipLevel, mipLevel))
            {
                continue;
            }
            EmitSingleUavUnbind(device, in entry);
            entry.Active = false;
            _activeUavs[i] = entry;
        }
    }

    private void UnbindConflictingSrvs(IShaderPreviewDevice device, TrackedResourceKind kind, int handleId, int mipLevel)
    {
        for (int i = 0; i < _activeSrvs.Count; i++)
        {
            var entry = _activeSrvs[i];
            if (!entry.Active || entry.Kind != kind || entry.HandleId != handleId)
            {
                continue;
            }
            if (!SubresourceOverlaps(entry.MipLevel, mipLevel))
            {
                continue;
            }
            EmitSingleSrvUnbind(device, in entry);
            entry.Active = false;
            _activeSrvs[i] = entry;
        }
    }

    private void EmitSingleUavUnbind(IShaderPreviewDevice device, in BoundUavSlot entry)
    {
        if (entry.Kind == TrackedResourceKind.Texture)
        {
            device.SetComputeOutput(entry.Slot, default(GpuTextureHandle));
        }
        else
        {
            device.SetComputeOutput(entry.Slot, default(GpuComputeBufferHandle));
        }
        UavUnbindsEmitted++;
    }

    private void EmitSingleSrvUnbind(IShaderPreviewDevice device, in BoundSrvSlot entry)
    {
        switch (entry.Kind)
        {
            case TrackedResourceKind.Texture:
                device.SetTexture(entry.Stage, entry.Slot, default);
                break;
            case TrackedResourceKind.ComputeBuffer:
                device.SetStructuredBuffer(entry.Stage, entry.Slot, default(GpuComputeBufferHandle));
                break;
            case TrackedResourceKind.GpuBuffer:
                device.SetStructuredBuffer(entry.Stage, entry.Slot, default(GpuBufferHandle));
                break;
            case TrackedResourceKind.AppendBuffer:
                device.SetStructuredBuffer(entry.Stage, entry.Slot, default(GpuAppendBufferHandle));
                break;
            case TrackedResourceKind.IndirectBuffer:
                device.SetIndirectArgumentsBuffer(entry.Stage, entry.Slot, default);
                break;
        }
        SrvUnbindsEmitted++;
    }

    private void RecordUavBinding(int slot, TrackedResourceKind kind, int handleId, int mipLevel, bool active)
    {
        for (int i = 0; i < _activeUavs.Count; i++)
        {
            if (_activeUavs[i].Slot == slot && (_activeUavs[i].Kind == kind || !_activeUavs[i].Active))
            {
                _activeUavs[i] = new BoundUavSlot
                {
                    Slot = slot,
                    Kind = kind,
                    HandleId = handleId,
                    MipLevel = mipLevel,
                    Active = active
                };
                return;
            }
        }
        if (active)
        {
            _activeUavs.Add(new BoundUavSlot
            {
                Slot = slot,
                Kind = kind,
                HandleId = handleId,
                MipLevel = mipLevel,
                Active = true
            });
        }
    }

    private void RecordSrvBinding(ShaderPreviewProgramKind stage, int slot, TrackedResourceKind kind, int handleId, int mipLevel, bool active)
    {
        for (int i = 0; i < _activeSrvs.Count; i++)
        {
            if (_activeSrvs[i].Stage == stage && _activeSrvs[i].Slot == slot && (_activeSrvs[i].Kind == kind || !_activeSrvs[i].Active))
            {
                _activeSrvs[i] = new BoundSrvSlot
                {
                    Stage = stage,
                    Slot = slot,
                    Kind = kind,
                    HandleId = handleId,
                    MipLevel = mipLevel,
                    Active = active
                };
                return;
            }
        }
        if (active)
        {
            _activeSrvs.Add(new BoundSrvSlot
            {
                Stage = stage,
                Slot = slot,
                Kind = kind,
                HandleId = handleId,
                MipLevel = mipLevel,
                Active = true
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SubresourceOverlaps(int mipA, int mipB) =>
        mipA < 0 || mipB < 0 || mipA == mipB;
}

internal sealed class Scene3DComputeDispatchCoordinator
{
    internal const uint D3D11MaxDispatchGroupsPerDimension = 65535u;
    internal const uint D3D11FeatureLevel10MaxDispatchZ = 1u;

    private static readonly HashSet<string> KnownBuiltInSceneResourceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Globals",
        "UnityPerFrame",
        "UnityPerCamera",
        "UnityPerDraw",
        "UnityPerPass",
        "ShaderVariablesGlobal",
        "ShaderVariablesLightList",
        "_CameraDepthTexture",
        "_CameraOpaqueTexture",
        "_CameraColorTexture",
        "_CameraNormalsTexture",
        "_CameraMotionVectorsTexture",
        "_MainLightShadowmapTexture",
        "_AdditionalLightsShadowmapTexture",
        "_HiZDepthTexture",
        "_GBuffer0",
        "_GBuffer1",
        "_GBuffer2",
        "_GBuffer3"
    };

    private enum WorkItemKind : byte
    {
        DirectDispatch = 0,
        IndirectDispatch = 1,
        CounterCopy = 2,
        AsyncWaitBarrier = 3
    }

    private readonly record struct DeferredTextureSrvBinding(
        int Slot,
        RenderGraphResourceHandle TextureHandle,
        int MipLevel);

    private readonly record struct DeferredBufferSrvBinding(
        int Slot,
        Scene3DGraphBufferHandle BufferHandle);

    private sealed class ScheduledWorkItem
    {
        public Scene3DComputeDispatchCoordinator Coordinator = null!;
        public WorkItemKind Kind;
        public GpuComputePipelineHandle Pipeline;
        public uint GroupsX;
        public uint GroupsY;
        public uint GroupsZ;
        public bool EnableAsyncCompute;
        public bool UnbindUavsAfterDispatch;
        public ComputeDispatchIndirectRequest IndirectRequest;
        public ComputeCounterCopyRequest CounterCopyRequest;
        public RenderGraphResourceHandle DeferredUavTextureHandle;
        public int DeferredUavTextureSlot;
        public int DeferredUavTextureMip;
        public Scene3DGraphBufferHandle DeferredUavBufferHandle;
        public int DeferredUavBufferSlot;
        public ComputeCounterInitialMode DeferredCounterMode;
        public uint DeferredInitialCounter;
        public Scene3DGraphBufferHandle DeferredIndirectArgsHandle;
        public int DeferredIndirectArgsSlot;
        public int DeferredIndirectByteOffset;
        public bool DeferredUavBufferHasCounter;
        public int CbStart;
        public int CbCount;
        public int TexStart;
        public int TexCount;
        public int DeferredTexStart;
        public int DeferredTexCount;
        public int SamplerStart;
        public int SamplerCount;
        public int SrvBufStart;
        public int SrvBufCount;
        public int DeferredBufStart;
        public int DeferredBufCount;
        public int UavStart;
        public int UavCount;
    }

    private static readonly Action<RenderGraphExecutionContext, object?> s_executeWorkItemDelegate = static (ctx, state) =>
    {
        var item = (ScheduledWorkItem)state!;
        item.Coordinator.ExecuteWorkItem(ctx, item);
    };

    private readonly IShaderPreviewDevice _device;
    private readonly Scene3DRenderGraph _graph;
    private readonly Scene3DComputeStageHazardTracker _hazardTracker = new();
    private readonly List<ScheduledWorkItem> _workItemPool = new(16);
    private readonly List<ComputeConstantBufferBinding> _cbPool = new(32);
    private readonly List<ComputeTextureBinding> _texPool = new(32);
    private readonly List<DeferredTextureSrvBinding> _deferredTexPool = new(32);
    private readonly List<ComputeSamplerBinding> _samplerPool = new(16);
    private readonly List<ComputeSrvBufferBinding> _srvBufPool = new(32);
    private readonly List<DeferredBufferSrvBinding> _deferredBufPool = new(32);
    private readonly List<ComputeUavBinding> _uavPool = new(32);
    private readonly List<ComputeDispatchDiagnostic> _frameDiagnostics = new(16);

    private int _workItemCursor;
    private int _dispatchesExecuted;
    private int _asyncDispatchesExecuted;
    private int _indirectDispatchesExecuted;
    private int _counterCopiesExecuted;
    private int _asyncWaitsExecuted;
    private int _clampedDispatchesCount;
    private int _skippedIneligibleCount;
    private bool _hasPendingAsyncCompute;

    public Scene3DComputeDispatchCoordinator(IShaderPreviewDevice device, Scene3DRenderGraph graph)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
    }

    public IShaderPreviewDevice Device => _device;
    public Scene3DRenderGraph Graph => _graph;
    public Scene3DComputeStageHazardTracker HazardTracker => _hazardTracker;
    public IReadOnlyList<ComputeDispatchDiagnostic> LastFrameDiagnostics => _frameDiagnostics;
    public bool HasPendingAsyncCompute => _hasPendingAsyncCompute;
    public bool IsDirect3D11FeatureLevel10 { get; set; }

    public Scene3DComputeExecutionTelemetry LastTelemetry => new(
        DispatchesExecuted: _dispatchesExecuted,
        AsyncDispatchesExecuted: _asyncDispatchesExecuted,
        IndirectDispatchesExecuted: _indirectDispatchesExecuted,
        CounterCopiesExecuted: _counterCopiesExecuted,
        AsyncWaitsExecuted: _asyncWaitsExecuted,
        UavUnbindsEmitted: _hazardTracker.UavUnbindsEmitted,
        SrvUnbindsEmitted: _hazardTracker.SrvUnbindsEmitted,
        ClampedDispatchesCount: _clampedDispatchesCount,
        SkippedIneligibleDispatchesCount: _skippedIneligibleCount);

    public void BeginFrame()
    {
        _workItemCursor = 0;
        _cbPool.Clear();
        _texPool.Clear();
        _deferredTexPool.Clear();
        _samplerPool.Clear();
        _srvBufPool.Clear();
        _deferredBufPool.Clear();
        _uavPool.Clear();
        _frameDiagnostics.Clear();
        _hazardTracker.ResetStats();
        _hazardTracker.ResetBindings();
        _dispatchesExecuted = 0;
        _asyncDispatchesExecuted = 0;
        _indirectDispatchesExecuted = 0;
        _counterCopiesExecuted = 0;
        _asyncWaitsExecuted = 0;
        _clampedDispatchesCount = 0;
        _skippedIneligibleCount = 0;
        _hasPendingAsyncCompute = false;
    }

    public static (uint GroupsX, uint GroupsY, uint GroupsZ, bool WasClamped, string? DiagnosticMessage) ValidateAndClampDispatchGroups(
        ShaderPreviewBackendKind backendKind,
        uint groupsX,
        uint groupsY,
        uint groupsZ,
        bool isDirect3D11FeatureLevel10 = false)
    {
        if (groupsX == 0u || groupsY == 0u || groupsZ == 0u)
        {
            return (0u, 0u, 0u, false,
                $"Compute dispatch group counts ({groupsX}, {groupsY}, {groupsZ}) contain a zero dimension; dispatch skipped.");
        }

        if (backendKind == ShaderPreviewBackendKind.Direct3D11)
        {
            uint maxZ = isDirect3D11FeatureLevel10 ? D3D11FeatureLevel10MaxDispatchZ : D3D11MaxDispatchGroupsPerDimension;
            uint clampedX = Math.Min(groupsX, D3D11MaxDispatchGroupsPerDimension);
            uint clampedY = Math.Min(groupsY, D3D11MaxDispatchGroupsPerDimension);
            uint clampedZ = Math.Min(groupsZ, maxZ);

            if (clampedX != groupsX || clampedY != groupsY || clampedZ != groupsZ)
            {
                string limitKind = isDirect3D11FeatureLevel10 ? "D3D11 FL10 (max Z=1, max X/Y=65535)" : "D3D11 (max 65535 per dimension)";
                return (clampedX, clampedY, clampedZ, true,
                    $"Compute dispatch ({groupsX}, {groupsY}, {groupsZ}) exceeded {limitKind} and was clamped to ({clampedX}, {clampedY}, {clampedZ}).");
            }
        }

        return (groupsX, groupsY, groupsZ, false, null);
    }

    public static ComputeExecutionEligibilityReport EvaluateComputeExecutionEligibility(
        ShaderPreviewComputeKernel kernel,
        IShaderPreviewDevice device,
        in Scene3DComputeResourceBindings bindings,
        uint dispatchX = 1u,
        uint dispatchY = 1u,
        uint dispatchZ = 1u,
        bool requestAsyncCompute = false,
        bool isDirect3D11FeatureLevel10 = false)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(device);

        var diagnostics = new List<ComputeDispatchDiagnostic>(8);
        var missingScriptResources = new List<string>(4);
        var primaryCode = ComputeDispatchDiagnosticCode.Ok;
        bool hasError = false;

        void AddDiag(ComputeDispatchDiagnosticCode code, ComputeDispatchDiagnosticSeverity severity, string resourceName, int slot, string message)
        {
            diagnostics.Add(new ComputeDispatchDiagnostic(code, severity, resourceName, slot, message));
            if (severity == ComputeDispatchDiagnosticSeverity.Error)
            {
                if (!hasError)
                {
                    primaryCode = code;
                }
                hasError = true;
            }
            else if (primaryCode == ComputeDispatchDiagnosticCode.Ok)
            {
                primaryCode = code;
            }
        }

        if (!device.Capabilities.SupportsCompute)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.BackendComputeUnsupported,
                ComputeDispatchDiagnosticSeverity.Error,
                kernel.Name,
                -1,
                $"Backend '{device.BackendName}' does not support compute shaders.");
        }

        if (kernel.ThreadsX == 0u || kernel.ThreadsY == 0u || kernel.ThreadsZ == 0u)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.ZeroThreadGroupSize,
                ComputeDispatchDiagnosticSeverity.Error,
                kernel.Name,
                -1,
                $"Compute kernel '{kernel.ShaderName}/{kernel.Name}' has invalid thread group size ({kernel.ThreadsX}, {kernel.ThreadsY}, {kernel.ThreadsZ}).");
        }

        var (effX, effY, effZ, wasClamped, clampMsg) = ValidateAndClampDispatchGroups(
            device.BackendKind, dispatchX, dispatchY, dispatchZ, isDirect3D11FeatureLevel10);
        if (effX == 0u || effY == 0u || effZ == 0u)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.ZeroDispatchGroupCount,
                ComputeDispatchDiagnosticSeverity.Error,
                kernel.Name,
                -1,
                clampMsg ?? "Compute dispatch group count is zero.");
        }
        else if (wasClamped && clampMsg != null)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.DispatchDimensionClamped,
                ComputeDispatchDiagnosticSeverity.Warning,
                kernel.Name,
                -1,
                clampMsg);
        }

        bool bytecodeEmpty = kernel.Stage?.Bytecode == null || kernel.Stage.Bytecode.Length == 0;
        bool bytecodeCompatible = !bytecodeEmpty && IsIrFormatSupportedByBackend(kernel.IrFormat, device, bindings.HasCustomBytecodeTranslator);
        bool openGlNativeComputeUnavailable = bytecodeCompatible
            && !bindings.HasCustomBytecodeTranslator
            && device is OpenGl.OpenGlPreviewDevice glDevice
            && !glDevice.UsesNativeGlCompute
            && kernel.IrFormat is ShaderIrFormat.GlslCore or ShaderIrFormat.GlslEs;
        if (openGlNativeComputeUnavailable)
        {
            bytecodeCompatible = false;
        }
        if (!bytecodeCompatible)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.UnsupportedComputeBytecode,
                ComputeDispatchDiagnosticSeverity.Error,
                kernel.Name,
                -1,
                bytecodeEmpty
                    ? $"Compute kernel '{kernel.ShaderName}/{kernel.Name}' contains empty bytecode."
                    : openGlNativeComputeUnavailable
                        ? $"Compute kernel '{kernel.ShaderName}/{kernel.Name}' IR format '{kernel.IrFormat}' requires OpenGL 4.3+ native compute shader support, which is unavailable on '{device.BackendName}'."
                        : $"Compute kernel '{kernel.ShaderName}/{kernel.Name}' IR format '{kernel.IrFormat}' is unsupported on backend '{device.BackendKind}'.");
        }

        bool requiresAsyncFallback = requestAsyncCompute && !device.Capabilities.SupportsAsyncCompute;
        if (requiresAsyncFallback)
        {
            AddDiag(
                ComputeDispatchDiagnosticCode.AsyncComputeFallbackToSingleQueue,
                ComputeDispatchDiagnosticSeverity.Info,
                kernel.Name,
                -1,
                $"Async compute requested for '{kernel.Name}', falling back to unified queue on '{device.BackendName}'.");
        }

        // Validate UAV outputs (RWStructuredBuffer, RWTexture, Append/Consume, Counter, IndirectArgs).
        var outputs = kernel.Outputs ?? Array.Empty<ShaderPreviewComputeOutput>();
        for (int i = 0; i < outputs.Length; i++)
        {
            var output = outputs[i];
            if (output.Kind == ShaderPreviewComputeBufferKind.AppendConsumeBuffer && !device.Capabilities.SupportsAppendBuffer)
            {
                AddDiag(
                    ComputeDispatchDiagnosticCode.CounterBufferUnsupported,
                    ComputeDispatchDiagnosticSeverity.Error,
                    output.Name,
                    output.Slot,
                    $"Output '{output.Name}' (u{output.Slot}) requires append/consume buffer support not exposed by '{device.BackendName}'.");
            }

            bool bound = bindings.OutputUavsBySlot != null
                && bindings.OutputUavsBySlot.TryGetValue(output.Slot, out var uav)
                && IsUavBindingValid(in uav);
            if (!bound)
            {
                bool isSceneProvided = IsResourceSatisfiedByScene(output.Name, bindings.AvailableSceneResourceNames);
                if (!isSceneProvided)
                {
                    bool isCustomBuffer = !output.Dimension.HasValue;
                    var code = isCustomBuffer
                        ? ComputeDispatchDiagnosticCode.ScriptDrivenBufferMissing
                        : ComputeDispatchDiagnosticCode.MissingComputeOutputTarget;
                    if (isCustomBuffer)
                    {
                        missingScriptResources.Add(output.Name);
                    }
                    AddDiag(
                        code,
                        ComputeDispatchDiagnosticSeverity.Error,
                        output.Name,
                        output.Slot,
                        isCustomBuffer
                            ? $"Kernel '{kernel.Name}' depends on runtime script-driven RW buffer '{output.Name}' at slot u{output.Slot} which is not bound."
                            : $"Kernel '{kernel.Name}' is missing RW texture output target '{output.Name}' at slot u{output.Slot}.");
                }
            }
        }

        // Validate SRV structured buffers.
        var srvBuffers = kernel.Stage?.StructuredBuffers ?? Array.Empty<ShaderPreviewStructuredBufferBinding>();
        for (int i = 0; i < srvBuffers.Length; i++)
        {
            var srv = srvBuffers[i];
            bool bound = bindings.InputBuffersBySlot != null
                && bindings.InputBuffersBySlot.TryGetValue(srv.Slot, out var srvBinding)
                && IsSrvBufferBindingValid(in srvBinding);
            if (!bound && !IsResourceSatisfiedByScene(srv.Name, bindings.AvailableSceneResourceNames))
            {
                missingScriptResources.Add(srv.Name);
                AddDiag(
                    ComputeDispatchDiagnosticCode.ScriptDrivenBufferMissing,
                    ComputeDispatchDiagnosticSeverity.Error,
                    srv.Name,
                    srv.Slot,
                    $"Kernel '{kernel.Name}' depends on runtime script-driven input buffer '{srv.Name}' at slot t{srv.Slot} which is not bound.");
            }
        }

        // Validate SRV textures.
        var textures = kernel.Stage?.Textures ?? Array.Empty<ShaderPreviewTextureBinding>();
        for (int i = 0; i < textures.Length; i++)
        {
            var tex = textures[i];
            bool bound = bindings.InputTexturesBySlot != null
                && bindings.InputTexturesBySlot.TryGetValue(tex.Slot, out var texHandle)
                && texHandle.IsValid;
            if (!bound && !IsResourceSatisfiedByScene(tex.Name, bindings.AvailableSceneResourceNames))
            {
                AddDiag(
                    ComputeDispatchDiagnosticCode.MissingTextureBinding,
                    ComputeDispatchDiagnosticSeverity.Error,
                    tex.Name,
                    tex.Slot,
                    $"Kernel '{kernel.Name}' is missing input texture '{tex.Name}' at slot t{tex.Slot}.");
            }
        }

        // Validate Constant Buffers (allow built-in Unity global CBs if scene supplies globals).
        var cbs = kernel.Stage?.Buffers ?? Array.Empty<ShaderPreviewBuffer>();
        for (int i = 0; i < cbs.Length; i++)
        {
            var cb = cbs[i];
            bool bound = bindings.ConstantBuffersBySlot != null
                && bindings.ConstantBuffersBySlot.TryGetValue(cb.Slot, out var cbHandle)
                && cbHandle.IsValid;
            if (!bound && !IsResourceSatisfiedByScene(cb.Name, bindings.AvailableSceneResourceNames))
            {
                AddDiag(
                    ComputeDispatchDiagnosticCode.MissingConstantBufferBinding,
                    ComputeDispatchDiagnosticSeverity.Error,
                    cb.Name,
                    cb.Slot,
                    $"Kernel '{kernel.Name}' is missing constant buffer '{cb.Name}' at slot b{cb.Slot}.");
            }
        }

        return new ComputeExecutionEligibilityReport(
            CanExecute: !hasError,
            PrimaryCode: primaryCode,
            ShaderName: kernel.ShaderName,
            KernelName: kernel.Name,
            BackendKind: device.BackendKind,
            KernelIrFormat: kernel.IrFormat,
            EffectiveGroupsX: effX,
            EffectiveGroupsY: effY,
            EffectiveGroupsZ: effZ,
            RequiresAsyncFallback: requiresAsyncFallback,
            Diagnostics: diagnostics,
            MissingScriptDrivenResources: missingScriptResources);
    }

    public bool TryExecuteControlledComputeKernel(
        ShaderPreviewComputeKernel kernel,
        GpuComputePipelineHandle pipeline,
        in Scene3DComputeResourceBindings bindings,
        uint groupsX,
        uint groupsY,
        uint groupsZ,
        bool requestAsyncCompute,
        out ComputeExecutionEligibilityReport report)
    {
        report = EvaluateComputeExecutionEligibility(
            kernel,
            _device,
            in bindings,
            groupsX,
            groupsY,
            groupsZ,
            requestAsyncCompute,
            IsDirect3D11FeatureLevel10);

        for (int i = 0; i < report.Diagnostics.Count; i++)
        {
            _frameDiagnostics.Add(report.Diagnostics[i]);
        }

        if (!report.CanExecute || !pipeline.IsValid)
        {
            _skippedIneligibleCount++;
            return false;
        }

        if (report.PrimaryCode == ComputeDispatchDiagnosticCode.DispatchDimensionClamped)
        {
            _clampedDispatchesCount++;
        }

        _device.BindComputePipeline(pipeline);

        if (bindings.ConstantBuffersBySlot != null)
        {
            foreach (var kv in bindings.ConstantBuffersBySlot)
            {
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, kv.Key, kv.Value);
            }
        }
        if (bindings.InputTexturesBySlot != null)
        {
            foreach (var kv in bindings.InputTexturesBySlot)
            {
                _hazardTracker.BindTextureSrv(_device, ShaderPreviewProgramKind.Compute, kv.Key, kv.Value);
            }
        }
        if (bindings.InputBuffersBySlot != null)
        {
            foreach (var kv in bindings.InputBuffersBySlot)
            {
                _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, kv.Value);
            }
        }
        if (bindings.OutputUavsBySlot != null)
        {
            foreach (var kv in bindings.OutputUavsBySlot)
            {
                _hazardTracker.BindUav(_device, kv.Value);
            }
        }

        bool useAsync = requestAsyncCompute && _device.Capabilities.SupportsAsyncCompute;
        if (useAsync)
        {
            _device.DispatchAsync(report.EffectiveGroupsX, report.EffectiveGroupsY, report.EffectiveGroupsZ);
            _asyncDispatchesExecuted++;
            _hasPendingAsyncCompute = true;
        }
        else
        {
            _device.Dispatch(report.EffectiveGroupsX, report.EffectiveGroupsY, report.EffectiveGroupsZ);
        }
        _dispatchesExecuted++;

        if (!useAsync)
        {
            _hazardTracker.UnbindAllActiveUavs(_device);
        }

        return true;
    }

    public void EnsureAsyncComputeSynchronized()
    {
        if (!_hasPendingAsyncCompute)
        {
            return;
        }
        _device.WaitForCompute();
        _asyncWaitsExecuted++;
        _hasPendingAsyncCompute = false;
        _hazardTracker.UnbindAllActiveUavs(_device);
    }

    // =========================================================================
    // Concrete Scene Compute Pass Builders Connected to Scene3DRenderGraph
    // =========================================================================

    /// <summary>
    /// 1. GPU Skinning Compute Pass: Compute Write deformed vertex + motion buffer -> Graphics VertexInput barrier.
    /// </summary>
    public int ScheduleGpuSkinningPass(
        string passName,
        GpuComputePipelineHandle pipeline,
        GpuBufferHandle skinningCb,
        Scene3DGraphBufferHandle restVerticesBuffer,
        Scene3DGraphBufferHandle boneWeightsBuffer,
        Scene3DGraphBufferHandle boneMatricesBuffer,
        Scene3DGraphBufferHandle deformedOutputBuffer,
        uint vertexCount,
        uint threadsX = 64u,
        bool allowPassCulling = false)
    {
        uint groupsX = (uint)((vertexCount + Math.Max(1u, threadsX) - 1u) / Math.Max(1u, threadsX));
        var item = AcquireWorkItem(WorkItemKind.DirectDispatch);
        item.Pipeline = pipeline;
        item.GroupsX = Math.Max(1u, groupsX);
        item.GroupsY = 1u;
        item.GroupsZ = 1u;
        item.EnableAsyncCompute = false;
        item.UnbindUavsAfterDispatch = true;
        item.DeferredUavBufferHandle = deformedOutputBuffer;
        item.DeferredUavBufferSlot = 0;

        if (skinningCb.IsValid)
        {
            AddCbToItem(item, new ComputeConstantBufferBinding(0, skinningCb));
        }

        if (restVerticesBuffer.IsValid) AddDeferredBufToItem(item, new DeferredBufferSrvBinding(0, restVerticesBuffer));
        if (boneWeightsBuffer.IsValid) AddDeferredBufToItem(item, new DeferredBufferSrvBinding(1, boneWeightsBuffer));
        if (boneMatricesBuffer.IsValid) AddDeferredBufToItem(item, new DeferredBufferSrvBinding(2, boneMatricesBuffer));

        Span<Scene3DGraphResourceAccess> accesses =
        [
            Scene3DGraphResourceAccess.FromBuffer(restVerticesBuffer, Scene3DRenderGraphAccess.Read, bindingSlot: 0),
            Scene3DGraphResourceAccess.FromBuffer(boneWeightsBuffer, Scene3DRenderGraphAccess.Read, bindingSlot: 1),
            Scene3DGraphResourceAccess.FromBuffer(boneMatricesBuffer, Scene3DRenderGraphAccess.Read, bindingSlot: 2),
            Scene3DGraphResourceAccess.FromBuffer(deformedOutputBuffer, Scene3DRenderGraphAccess.Write, bindingSlot: 0)
        ];

        return _graph.AddComputePass(passName, accesses, s_executeWorkItemDelegate, item, enableAsyncCompute: false, allowPassCulling: allowPassCulling);
    }

    /// <summary>
    /// 2. GPU Indirect Culling / DrawArgs Compute Pass: Reads Hi-Z + instance/batch buffers, writes IndirectDrawIndexedArgs -> DRAW_INDIRECT_BIT barrier.
    /// </summary>
    public int ScheduleIndirectCullingPass(
        string passName,
        GpuComputePipelineHandle pipeline,
        GpuBufferHandle cullCb,
        RenderGraphResourceHandle hiZTexture,
        Scene3DGraphBufferHandle instancesBuffer,
        Scene3DGraphBufferHandle batchesBuffer,
        Scene3DGraphBufferHandle indirectArgsOutput,
        Scene3DGraphBufferHandle visibilityOutput,
        uint instanceCount,
        uint threadsX = 64u,
        bool allowPassCulling = false,
        int indirectArgsUavSlot = 0,
        int visibilityUavSlot = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(indirectArgsUavSlot);
        ArgumentOutOfRangeException.ThrowIfNegative(visibilityUavSlot);
        uint groupsX = (uint)((instanceCount + Math.Max(1u, threadsX) - 1u) / Math.Max(1u, threadsX));
        var item = AcquireWorkItem(WorkItemKind.DirectDispatch);
        item.Pipeline = pipeline;
        item.GroupsX = Math.Max(1u, groupsX);
        item.GroupsY = 1u;
        item.GroupsZ = 1u;
        item.EnableAsyncCompute = false;
        item.UnbindUavsAfterDispatch = true;
        item.DeferredIndirectArgsHandle = indirectArgsOutput;
        item.DeferredIndirectArgsSlot = indirectArgsUavSlot;
        item.DeferredUavBufferHandle = visibilityOutput;
        item.DeferredUavBufferSlot = visibilityUavSlot;

        if (cullCb.IsValid)
        {
            AddCbToItem(item, new ComputeConstantBufferBinding(0, cullCb));
        }
        if (instancesBuffer.IsValid) AddDeferredBufToItem(item, new DeferredBufferSrvBinding(0, instancesBuffer));
        if (batchesBuffer.IsValid) AddDeferredBufToItem(item, new DeferredBufferSrvBinding(1, batchesBuffer));
        if (hiZTexture.IsValid) AddDeferredTexToItem(item, new DeferredTextureSrvBinding(2, hiZTexture, -1));

        Span<Scene3DGraphResourceAccess> accesses =
        [
            Scene3DGraphResourceAccess.FromBuffer(instancesBuffer, Scene3DRenderGraphAccess.Read, bindingSlot: 0),
            Scene3DGraphResourceAccess.FromBuffer(batchesBuffer, Scene3DRenderGraphAccess.Read, bindingSlot: 1),
            Scene3DGraphResourceAccess.FromTexture(hiZTexture, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 2),
            Scene3DGraphResourceAccess.FromBuffer(indirectArgsOutput, Scene3DRenderGraphAccess.Write, bindingSlot: indirectArgsUavSlot),
            Scene3DGraphResourceAccess.FromBuffer(visibilityOutput, Scene3DRenderGraphAccess.Write, bindingSlot: visibilityUavSlot)
        ];

        return _graph.AddComputePass(passName, accesses, s_executeWorkItemDelegate, item, enableAsyncCompute: false, allowPassCulling: allowPassCulling);
    }

    /// <summary>
    /// 3. Hi-Z Depth Pyramid Reduction Compute Passes: DepthAttachment -> per-mip Compute Read/Write RAW barriers & D3D11 UAV unbinds.
    /// </summary>
    public int ScheduleHiZDepthPyramidPasses(
        string passPrefix,
        GpuComputePipelineHandle pipeline,
        GpuBufferHandle hiZCb,
        RenderGraphResourceHandle depthSourceTexture,
        RenderGraphResourceHandle hiZPyramidTexture,
        int mip0Width,
        int mip0Height,
        int mipCount,
        bool allowPassCulling = false)
    {
        int clampedMips = Math.Max(1, mipCount);
        int lastPassIndex = -1;
        Span<Scene3DGraphResourceAccess> accesses = stackalloc Scene3DGraphResourceAccess[2];

        for (int mip = 0; mip < clampedMips; mip++)
        {
            int dstW = Math.Max(1, mip0Width >> mip);
            int dstH = Math.Max(1, mip0Height >> mip);

            var item = AcquireWorkItem(WorkItemKind.DirectDispatch);
            item.Pipeline = pipeline;
            item.GroupsX = (uint)((dstW + 7) >> 3);
            item.GroupsY = (uint)((dstH + 7) >> 3);
            item.GroupsZ = 1u;
            item.EnableAsyncCompute = false;
            item.UnbindUavsAfterDispatch = true;
            item.DeferredUavTextureHandle = hiZPyramidTexture;
            item.DeferredUavTextureSlot = 0;
            item.DeferredUavTextureMip = mip;

            if (hiZCb.IsValid)
            {
                AddCbToItem(item, new ComputeConstantBufferBinding(0, hiZCb));
            }
            if (mip == 0)
            {
                if (depthSourceTexture.IsValid) AddDeferredTexToItem(item, new DeferredTextureSrvBinding(0, depthSourceTexture, -1));
                accesses[0] = Scene3DGraphResourceAccess.FromTexture(depthSourceTexture, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 0);
            }
            else
            {
                if (hiZPyramidTexture.IsValid) AddDeferredTexToItem(item, new DeferredTextureSrvBinding(0, hiZPyramidTexture, mip - 1));
                accesses[0] = Scene3DGraphResourceAccess.FromTexture(hiZPyramidTexture, Scene3DRenderGraphAccess.Read, mipLevel: mip - 1, bindingSlot: 0);
            }
            accesses[1] = Scene3DGraphResourceAccess.FromTexture(hiZPyramidTexture, Scene3DRenderGraphAccess.Write, mipLevel: mip, bindingSlot: 0);

            string name = mip < s_hiZMipPassNames.Length ? s_hiZMipPassNames[mip] : passPrefix;
            lastPassIndex = _graph.AddComputePass(name, accesses, s_executeWorkItemDelegate, item, enableAsyncCompute: false, allowPassCulling: allowPassCulling);
        }

        return lastPassIndex;
    }

    private static readonly string[] s_hiZMipPassNames =
    [
        "HiZReduceMip0", "HiZReduceMip1", "HiZReduceMip2", "HiZReduceMip3",
        "HiZReduceMip4", "HiZReduceMip5", "HiZReduceMip6", "HiZReduceMip7",
        "HiZReduceMip8", "HiZReduceMip9", "HiZReduceMip10", "HiZReduceMip11"
    ];

    /// <summary>
    /// 4. Async-Eligible Volumetric Froxel / Exposure Histogram / 3D LUT Compute Pass:
    /// Schedules with EnableAsyncCompute=true (cross-queue fence & lifetime extension on Vulkan, strict UAV unbind on D3D11).
    /// </summary>
    public int ScheduleAsyncVolumetricOrLutPass(
        string passName,
        GpuComputePipelineHandle pipeline,
        GpuBufferHandle paramsCb,
        RenderGraphResourceHandle inputTexture,
        GpuSamplerHandle inputSampler,
        RenderGraphResourceHandle outputTexture,
        uint groupsX,
        uint groupsY,
        uint groupsZ = 1u,
        bool enableAsyncCompute = true,
        bool allowPassCulling = false)
    {
        var item = AcquireWorkItem(WorkItemKind.DirectDispatch);
        item.Pipeline = pipeline;
        item.GroupsX = groupsX;
        item.GroupsY = groupsY;
        item.GroupsZ = groupsZ;
        item.EnableAsyncCompute = enableAsyncCompute;
        item.UnbindUavsAfterDispatch = true;
        item.DeferredUavTextureHandle = outputTexture;
        item.DeferredUavTextureSlot = 0;
        item.DeferredUavTextureMip = -1;

        if (paramsCb.IsValid)
        {
            AddCbToItem(item, new ComputeConstantBufferBinding(0, paramsCb));
        }
        if (inputSampler.IsValid)
        {
            AddSamplerToItem(item, new ComputeSamplerBinding(0, inputSampler));
        }
        if (inputTexture.IsValid)
        {
            AddDeferredTexToItem(item, new DeferredTextureSrvBinding(0, inputTexture, -1));
        }

        if (inputTexture.IsValid)
        {
            Span<Scene3DGraphResourceAccess> accesses =
            [
                Scene3DGraphResourceAccess.FromTexture(inputTexture, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(outputTexture, Scene3DRenderGraphAccess.Write, mipLevel: -1, bindingSlot: 0)
            ];
            return _graph.AddComputePass(passName, accesses, s_executeWorkItemDelegate, item, enableAsyncCompute: enableAsyncCompute, allowPassCulling: allowPassCulling);
        }

        Span<Scene3DGraphResourceAccess> writeOnly =
        [
            Scene3DGraphResourceAccess.FromTexture(outputTexture, Scene3DRenderGraphAccess.Write, mipLevel: -1, bindingSlot: 0)
        ];
        return _graph.AddComputePass(passName, writeOnly, s_executeWorkItemDelegate, item, enableAsyncCompute: enableAsyncCompute, allowPassCulling: allowPassCulling);
    }

    /// <summary>
    /// 5. Particle / VFX Simulation Compute Pass: Append/Counter buffer (Preserve/Reset counter) + CopyStructureCount -> DispatchIndirect / DrawIndirect.
    /// </summary>
    public (int SimulatePassIndex, int CopyCountPassIndex, int IndirectDispatchPassIndex) ScheduleParticleSimulationPass(
        string simulatePassName,
        string copyCountPassName,
        string indirectPassName,
        GpuComputePipelineHandle simulatePipeline,
        GpuComputePipelineHandle indirectStepPipeline,
        GpuBufferHandle simCb,
        Scene3DGraphBufferHandle particleAppendOrCounterBuffer,
        Scene3DGraphBufferHandle indirectArgsBuffer,
        uint emitGroupsX,
        ComputeCounterInitialMode counterInitialMode = ComputeCounterInitialMode.Preserve,
        uint initialCounterValue = 0u,
        int counterDestinationByteOffset = 0,
        bool includeIndirectComputeStep = true,
        bool allowPassCulling = false)
    {
        // Pass A: Particle simulation compute pass writing append/counter buffer.
        var simItem = AcquireWorkItem(WorkItemKind.DirectDispatch);
        simItem.Pipeline = simulatePipeline;
        simItem.GroupsX = Math.Max(1u, emitGroupsX);
        simItem.GroupsY = 1u;
        simItem.GroupsZ = 1u;
        simItem.EnableAsyncCompute = false;
        simItem.UnbindUavsAfterDispatch = true;
        simItem.DeferredUavBufferHandle = particleAppendOrCounterBuffer;
        simItem.DeferredUavBufferSlot = 0;
        simItem.DeferredUavBufferHasCounter = true;
        simItem.DeferredCounterMode = counterInitialMode;
        simItem.DeferredInitialCounter = initialCounterValue;

        if (simCb.IsValid)
        {
            AddCbToItem(simItem, new ComputeConstantBufferBinding(0, simCb));
        }

        Span<Scene3DGraphResourceAccess> simAccesses =
        [
            Scene3DGraphResourceAccess.FromBuffer(particleAppendOrCounterBuffer, Scene3DRenderGraphAccess.ReadWrite, bindingSlot: 0)
        ];
        int simPassIdx = _graph.AddComputePass(simulatePassName, simAccesses, s_executeWorkItemDelegate, simItem, enableAsyncCompute: false, allowPassCulling: allowPassCulling);

        // Pass B: Transfer pass copying live counter value into IndirectArguments buffer (CopyStructureCount).
        var copyItem = AcquireWorkItem(WorkItemKind.CounterCopy);
        copyItem.DeferredUavBufferHandle = particleAppendOrCounterBuffer;
        copyItem.DeferredIndirectArgsHandle = indirectArgsBuffer;
        copyItem.DeferredIndirectByteOffset = counterDestinationByteOffset;

        Span<Scene3DGraphResourceAccess> copyAccesses =
        [
            Scene3DGraphResourceAccess.FromBuffer(particleAppendOrCounterBuffer, Scene3DRenderGraphAccess.CopySource, bindingSlot: 0),
            Scene3DGraphResourceAccess.FromBuffer(indirectArgsBuffer, Scene3DRenderGraphAccess.CopyDestination, bindingSlot: 0)
        ];
        int copyPassIdx = _graph.AddTransferPass(copyCountPassName, copyAccesses, s_executeWorkItemDelegate, copyItem, allowPassCulling: allowPassCulling);

        // Pass C (optional): DispatchIndirect pass consuming the indirect dispatch arguments (uint3 = 12 bytes).
        int indirectPassIdx = -1;
        if (includeIndirectComputeStep && indirectStepPipeline.IsValid)
        {
            var indirectItem = AcquireWorkItem(WorkItemKind.IndirectDispatch);
            indirectItem.Pipeline = indirectStepPipeline;
            indirectItem.UnbindUavsAfterDispatch = true;
            indirectItem.DeferredIndirectArgsHandle = indirectArgsBuffer;
            indirectItem.DeferredIndirectByteOffset = 0;
            indirectItem.DeferredUavBufferHandle = particleAppendOrCounterBuffer;
            indirectItem.DeferredUavBufferSlot = 0;
            indirectItem.DeferredUavBufferHasCounter = true;
            indirectItem.DeferredCounterMode = ComputeCounterInitialMode.Preserve;

            if (simCb.IsValid)
            {
                AddCbToItem(indirectItem, new ComputeConstantBufferBinding(0, simCb));
            }

            Span<Scene3DGraphResourceAccess> indAccesses =
            [
                Scene3DGraphResourceAccess.FromBuffer(indirectArgsBuffer, Scene3DRenderGraphAccess.IndirectArgs, bindingSlot: -1),
                Scene3DGraphResourceAccess.FromBuffer(particleAppendOrCounterBuffer, Scene3DRenderGraphAccess.ReadWrite, bindingSlot: 0)
            ];
            indirectPassIdx = _graph.AddComputePass(indirectPassName, indAccesses, s_executeWorkItemDelegate, indirectItem, enableAsyncCompute: false, allowPassCulling: allowPassCulling);
        }

        return (simPassIdx, copyPassIdx, indirectPassIdx);
    }

    public int ScheduleCustomComputePass(
        string passName,
        GpuComputePipelineHandle pipeline,
        uint groupsX,
        uint groupsY,
        uint groupsZ,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        ReadOnlySpan<ComputeConstantBufferBinding> constantBuffers,
        ReadOnlySpan<ComputeTextureBinding> inputTextures,
        ReadOnlySpan<ComputeSamplerBinding> samplers,
        ReadOnlySpan<ComputeSrvBufferBinding> inputBuffers,
        ReadOnlySpan<ComputeUavBinding> outputUavs,
        bool enableAsyncCompute = false,
        bool allowPassCulling = false)
    {
        var item = AcquireWorkItem(WorkItemKind.DirectDispatch);
        item.Pipeline = pipeline;
        item.GroupsX = groupsX;
        item.GroupsY = groupsY;
        item.GroupsZ = groupsZ;
        item.EnableAsyncCompute = enableAsyncCompute;
        item.UnbindUavsAfterDispatch = true;

        for (int i = 0; i < constantBuffers.Length; i++) AddCbToItem(item, constantBuffers[i]);
        for (int i = 0; i < inputTextures.Length; i++) AddTexToItem(item, inputTextures[i]);
        for (int i = 0; i < samplers.Length; i++) AddSamplerToItem(item, samplers[i]);
        for (int i = 0; i < inputBuffers.Length; i++) AddSrvBufToItem(item, inputBuffers[i]);
        for (int i = 0; i < outputUavs.Length; i++) AddUavToItem(item, outputUavs[i]);

        return _graph.AddComputePass(passName, accesses, s_executeWorkItemDelegate, item, enableAsyncCompute: enableAsyncCompute, allowPassCulling: allowPassCulling);
    }

    public int ScheduleAsyncWaitPass(
        string passName,
        ReadOnlySpan<Scene3DGraphResourceAccess> accesses,
        bool allowPassCulling = false)
    {
        var item = AcquireWorkItem(WorkItemKind.AsyncWaitBarrier);
        return _graph.AddGraphicsPass(passName, accesses, s_executeWorkItemDelegate, item, allowPassCulling: allowPassCulling);
    }

    private void ExecuteWorkItem(RenderGraphExecutionContext ctx, ScheduledWorkItem item)
    {
        switch (item.Kind)
        {
            case WorkItemKind.AsyncWaitBarrier:
                EnsureAsyncComputeSynchronized();
                break;

            case WorkItemKind.CounterCopy:
                ExecuteCounterCopyWorkItem(ctx, item);
                break;

            case WorkItemKind.IndirectDispatch:
                ExecuteIndirectDispatchWorkItem(ctx, item);
                break;

            case WorkItemKind.DirectDispatch:
                ExecuteDirectDispatchWorkItem(ctx, item);
                break;
        }
    }

    private void ExecuteDirectDispatchWorkItem(RenderGraphExecutionContext ctx, ScheduledWorkItem item)
    {
        if (!item.Pipeline.IsValid)
        {
            return;
        }

        // If this pass runs on graphics/unified queue and waits on a prior async compute pass, synchronize first.
        if (!ctx.IsAsyncComputePass && _hasPendingAsyncCompute && PassHasCrossQueueWait(ctx))
        {
            EnsureAsyncComputeSynchronized();
        }

        var (effX, effY, effZ, wasClamped, clampMsg) = ValidateAndClampDispatchGroups(
            _device.BackendKind, item.GroupsX, item.GroupsY, item.GroupsZ, IsDirect3D11FeatureLevel10);

        if (effX == 0u || effY == 0u || effZ == 0u)
        {
            _skippedIneligibleCount++;
            _frameDiagnostics.Add(new ComputeDispatchDiagnostic(
                ComputeDispatchDiagnosticCode.ZeroDispatchGroupCount,
                ComputeDispatchDiagnosticSeverity.Error,
                "Dispatch",
                -1,
                clampMsg ?? "Compute dispatch skipped due to zero group count."));
            return;
        }

        if (wasClamped)
        {
            _clampedDispatchesCount++;
            if (clampMsg != null)
            {
                _frameDiagnostics.Add(new ComputeDispatchDiagnostic(
                    ComputeDispatchDiagnosticCode.DispatchDimensionClamped,
                    ComputeDispatchDiagnosticSeverity.Warning,
                    "Dispatch",
                    -1,
                    clampMsg));
            }
        }

        _device.BindComputePipeline(item.Pipeline);
        BindCommonInputsAndOutputs(ctx, item);

        bool runAsync = ctx.IsAsyncComputePass && _device.Capabilities.SupportsAsyncCompute;
        if (runAsync)
        {
            _device.DispatchAsync(effX, effY, effZ);
            _asyncDispatchesExecuted++;
            _hasPendingAsyncCompute = true;
        }
        else
        {
            _device.Dispatch(effX, effY, effZ);
        }
        _dispatchesExecuted++;

        if (item.UnbindUavsAfterDispatch && !runAsync)
        {
            _hazardTracker.UnbindAllActiveUavs(_device);
        }
    }

    private void ExecuteIndirectDispatchWorkItem(RenderGraphExecutionContext ctx, ScheduledWorkItem item)
    {
        if (!item.Pipeline.IsValid)
        {
            return;
        }

        var argsHandle = item.IndirectRequest.ArgsBuffer.IsValid
            ? item.IndirectRequest.ArgsBuffer
            : (item.DeferredIndirectArgsHandle.IsValid ? ctx.GetIndirectBuffer(item.DeferredIndirectArgsHandle) : default);
        int byteOffset = item.IndirectRequest.ArgsBuffer.IsValid
            ? item.IndirectRequest.ByteOffset
            : item.DeferredIndirectByteOffset;

        var req = new ComputeDispatchIndirectRequest(argsHandle, byteOffset);
        if (!req.IsValid)
        {
            _skippedIneligibleCount++;
            _frameDiagnostics.Add(new ComputeDispatchDiagnostic(
                ComputeDispatchDiagnosticCode.InvalidIndirectArgsOffset,
                ComputeDispatchDiagnosticSeverity.Error,
                "DispatchIndirect",
                -1,
                $"Invalid indirect dispatch arguments (handle={argsHandle.Id}, offset={byteOffset}; must be 4-byte aligned and non-negative)."));
            return;
        }

        if (_hasPendingAsyncCompute && PassHasCrossQueueWait(ctx))
        {
            EnsureAsyncComputeSynchronized();
        }

        // Ensure the indirect arguments buffer is not bound as UAV before indirect command read.
        _hazardTracker.UnbindIndirectBufferFromUav(_device, argsHandle);

        _device.BindComputePipeline(item.Pipeline);
        BindCommonInputsAndOutputs(ctx, item);

        _device.DispatchIndirect(argsHandle, byteOffset);
        _indirectDispatchesExecuted++;
        _dispatchesExecuted++;

        if (item.UnbindUavsAfterDispatch)
        {
            _hazardTracker.UnbindAllActiveUavs(_device);
        }
    }

    private void ExecuteCounterCopyWorkItem(RenderGraphExecutionContext ctx, ScheduledWorkItem item)
    {
        var dstIndirect = item.CounterCopyRequest.DestinationIndirectBuffer.IsValid
            ? item.CounterCopyRequest.DestinationIndirectBuffer
            : (item.DeferredIndirectArgsHandle.IsValid ? ctx.GetIndirectBuffer(item.DeferredIndirectArgsHandle) : default);
        int dstOffset = item.CounterCopyRequest.DestinationIndirectBuffer.IsValid
            ? item.CounterCopyRequest.DestinationByteOffset
            : item.DeferredIndirectByteOffset;

        if (!dstIndirect.IsValid || dstOffset < 0 || (dstOffset & 3) != 0)
        {
            _skippedIneligibleCount++;
            _frameDiagnostics.Add(new ComputeDispatchDiagnostic(
                ComputeDispatchDiagnosticCode.InvalidIndirectArgsOffset,
                ComputeDispatchDiagnosticSeverity.Error,
                "CopyStructureCount",
                -1,
                $"Invalid destination indirect args buffer or offset ({dstOffset}) for CopyStructureCount."));
            return;
        }

        if (_hasPendingAsyncCompute && PassHasCrossQueueWait(ctx))
        {
            EnsureAsyncComputeSynchronized();
        }

        // Unbind destination indirect args buffer from UAV before copying counter into it.
        _hazardTracker.UnbindIndirectBufferFromUav(_device, dstIndirect);

        if (item.CounterCopyRequest.IsValid)
        {
            if (item.CounterCopyRequest.SourceIsAppendBuffer)
            {
                _device.CopyStructureCount(item.CounterCopyRequest.SourceAppendBuffer, dstIndirect, dstOffset);
            }
            else
            {
                _device.CopyStructureCount(item.CounterCopyRequest.SourceCounterBuffer, dstIndirect, dstOffset);
            }
            _counterCopiesExecuted++;
            return;
        }

        if (item.DeferredUavBufferHandle.IsValid)
        {
            var append = ctx.GetAppendBuffer(item.DeferredUavBufferHandle);
            if (append.IsValid)
            {
                _device.CopyStructureCount(append, dstIndirect, dstOffset);
                _counterCopiesExecuted++;
                return;
            }
            var counterBuf = ctx.GetComputeBuffer(item.DeferredUavBufferHandle);
            if (counterBuf.IsValid)
            {
                _device.CopyStructureCount(counterBuf, dstIndirect, dstOffset);
                _counterCopiesExecuted++;
            }
        }
    }

    private void BindCommonInputsAndOutputs(RenderGraphExecutionContext ctx, ScheduledWorkItem item)
    {
        // Constant buffers
        int cbEnd = item.CbStart + item.CbCount;
        for (int i = item.CbStart; i < cbEnd; i++)
        {
            var cb = _cbPool[i];
            if (cb.ByteSize > 0 && cb.ByteOffset > 0 && _device.Capabilities.SupportsConstantBufferRange)
            {
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, cb.Slot, cb.Buffer, cb.ByteOffset, cb.ByteSize);
            }
            else
            {
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, cb.Slot, cb.Buffer);
            }
        }

        // Samplers
        int sampEnd = item.SamplerStart + item.SamplerCount;
        for (int i = item.SamplerStart; i < sampEnd; i++)
        {
            var s = _samplerPool[i];
            _device.SetSampler(ShaderPreviewProgramKind.Compute, s.Slot, s.Sampler);
        }

        // SRV textures (enforces UAV-before-SRV unbind via hazard tracker!)
        int texEnd = item.TexStart + item.TexCount;
        for (int i = item.TexStart; i < texEnd; i++)
        {
            var t = _texPool[i];
            _hazardTracker.BindTextureSrv(_device, ShaderPreviewProgramKind.Compute, t.Slot, t.Texture, t.MipLevel);
        }

        int defTexEnd = item.DeferredTexStart + item.DeferredTexCount;
        for (int i = item.DeferredTexStart; i < defTexEnd; i++)
        {
            var dt = _deferredTexPool[i];
            var gpuTex = ctx.GetTexture(dt.TextureHandle);
            if (gpuTex.IsValid)
            {
                _hazardTracker.BindTextureSrv(_device, ShaderPreviewProgramKind.Compute, dt.Slot, gpuTex, dt.MipLevel);
            }
        }

        // SRV buffers (enforces UAV-before-SRV unbind via hazard tracker!)
        int srvEnd = item.SrvBufStart + item.SrvBufCount;
        for (int i = item.SrvBufStart; i < srvEnd; i++)
        {
            _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, _srvBufPool[i]);
        }

        int defBufEnd = item.DeferredBufStart + item.DeferredBufCount;
        for (int i = item.DeferredBufStart; i < defBufEnd; i++)
        {
            var db = _deferredBufPool[i];
            var compBuf = ctx.GetComputeBuffer(db.BufferHandle);
            if (compBuf.IsValid)
            {
                var srv = ComputeSrvBufferBinding.FromComputeBuffer(db.Slot, compBuf);
                _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, in srv);
                continue;
            }
            var gpuBuf = ctx.GetGpuBuffer(db.BufferHandle);
            if (gpuBuf.IsValid)
            {
                var srv = ComputeSrvBufferBinding.FromGpuBuffer(db.Slot, gpuBuf);
                _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, in srv);
                continue;
            }
            var indBuf = ctx.GetIndirectBuffer(db.BufferHandle);
            if (indBuf.IsValid)
            {
                var srv = ComputeSrvBufferBinding.FromIndirectBuffer(db.Slot, indBuf);
                _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, in srv);
                continue;
            }
            var appBuf = ctx.GetAppendBuffer(db.BufferHandle);
            if (appBuf.IsValid)
            {
                var srv = ComputeSrvBufferBinding.FromAppendBuffer(db.Slot, appBuf);
                _hazardTracker.BindBufferSrv(_device, ShaderPreviewProgramKind.Compute, in srv);
            }
        }

        // Explicit UAV bindings (enforces SRV-before-UAV unbind via hazard tracker!)
        int uavEnd = item.UavStart + item.UavCount;
        for (int i = item.UavStart; i < uavEnd; i++)
        {
            _hazardTracker.BindUav(_device, _uavPool[i]);
        }

        // Deferred graph-resolved transient/persistent UAV bindings
        if (item.DeferredUavTextureHandle.IsValid)
        {
            var texHandle = ctx.GetTexture(item.DeferredUavTextureHandle);
            if (texHandle.IsValid)
            {
                var uav = item.DeferredUavTextureMip >= 0
                    ? ComputeUavBinding.FromTextureMip(item.DeferredUavTextureSlot, texHandle, item.DeferredUavTextureMip)
                    : ComputeUavBinding.FromTexture(item.DeferredUavTextureSlot, texHandle);
                _hazardTracker.BindUav(_device, in uav);
            }
        }

        if (item.DeferredIndirectArgsHandle.IsValid && item.Kind == WorkItemKind.DirectDispatch)
        {
            var indHandle = ctx.GetIndirectBuffer(item.DeferredIndirectArgsHandle);
            if (indHandle.IsValid)
            {
                int indirectSlot = ResolveIndirectArgsUavSlot(item);
                if (indirectSlot >= 0)
                {
                    var uav = ComputeUavBinding.FromIndirectBuffer(indirectSlot, indHandle);
                    _hazardTracker.BindUav(_device, in uav);
                }
                else
                {
                    _frameDiagnostics.Add(new ComputeDispatchDiagnostic(
                        ComputeDispatchDiagnosticCode.MissingComputeOutputTarget,
                        ComputeDispatchDiagnosticSeverity.Error,
                        "IndirectArgs",
                        -1,
                        "Deferred indirect arguments UAV binding is missing an explicit slot."));
                }
            }
        }

        if (item.DeferredUavBufferHandle.IsValid)
        {
            var appendHandle = ctx.GetAppendBuffer(item.DeferredUavBufferHandle);
            if (appendHandle.IsValid)
            {
                var uav = ComputeUavBinding.FromAppendBuffer(
                    item.DeferredUavBufferSlot, appendHandle, item.DeferredCounterMode, item.DeferredInitialCounter);
                _hazardTracker.BindUav(_device, in uav);
            }
            else
            {
                var compHandle = ctx.GetComputeBuffer(item.DeferredUavBufferHandle);
                if (compHandle.IsValid)
                {
                    var uav = (item.DeferredUavBufferHasCounter || item.DeferredCounterMode == ComputeCounterInitialMode.Reset)
                        ? ComputeUavBinding.FromCounterBuffer(
                            item.DeferredUavBufferSlot, compHandle, item.DeferredCounterMode, item.DeferredInitialCounter)
                        : ComputeUavBinding.FromComputeBuffer(item.DeferredUavBufferSlot, compHandle);
                    _hazardTracker.BindUav(_device, in uav);
                }
            }
        }
    }

    private int ResolveIndirectArgsUavSlot(ScheduledWorkItem item)
    {
        if (item.DeferredIndirectArgsSlot >= 0)
        {
            return item.DeferredIndirectArgsSlot;
        }

        int uavEnd = item.UavStart + item.UavCount;
        for (int i = item.UavStart; i < uavEnd; i++)
        {
            if (_uavPool[i].Kind == ComputeUavKind.IndirectBuffer)
            {
                return _uavPool[i].Slot;
            }
        }

        return -1;
    }

    private static bool PassHasCrossQueueWait(RenderGraphExecutionContext ctx)
    {
        var barriers = ctx.GetPassBarriers();
        for (int i = 0; i < barriers.Length; i++)
        {
            if (barriers[i].IsCrossQueueHandoff)
            {
                return true;
            }
        }
        return false;
    }

    private ScheduledWorkItem AcquireWorkItem(WorkItemKind kind)
    {
        ScheduledWorkItem item;
        if (_workItemCursor < _workItemPool.Count)
        {
            item = _workItemPool[_workItemCursor++];
        }
        else
        {
            item = new ScheduledWorkItem { Coordinator = this };
            _workItemPool.Add(item);
            _workItemCursor++;
        }

        item.Coordinator = this;
        item.Kind = kind;
        item.Pipeline = default;
        item.GroupsX = 0u;
        item.GroupsY = 0u;
        item.GroupsZ = 0u;
        item.EnableAsyncCompute = false;
        item.UnbindUavsAfterDispatch = true;
        item.IndirectRequest = default;
        item.CounterCopyRequest = default;
        item.DeferredUavTextureHandle = RenderGraphResourceHandle.Invalid;
        item.DeferredUavTextureSlot = 0;
        item.DeferredUavTextureMip = -1;
        item.DeferredUavBufferHandle = Scene3DGraphBufferHandle.Invalid;
        item.DeferredUavBufferSlot = 0;
        item.DeferredUavBufferHasCounter = false;
        item.DeferredCounterMode = ComputeCounterInitialMode.Preserve;
        item.DeferredInitialCounter = 0u;
        item.DeferredIndirectArgsHandle = Scene3DGraphBufferHandle.Invalid;
        item.DeferredIndirectArgsSlot = -1;
        item.DeferredIndirectByteOffset = 0;
        item.CbStart = _cbPool.Count;
        item.CbCount = 0;
        item.TexStart = _texPool.Count;
        item.TexCount = 0;
        item.DeferredTexStart = _deferredTexPool.Count;
        item.DeferredTexCount = 0;
        item.SamplerStart = _samplerPool.Count;
        item.SamplerCount = 0;
        item.SrvBufStart = _srvBufPool.Count;
        item.SrvBufCount = 0;
        item.DeferredBufStart = _deferredBufPool.Count;
        item.DeferredBufCount = 0;
        item.UavStart = _uavPool.Count;
        item.UavCount = 0;
        return item;
    }

    private void AddCbToItem(ScheduledWorkItem item, in ComputeConstantBufferBinding cb)
    {
        if (item.CbCount == 0) item.CbStart = _cbPool.Count;
        _cbPool.Add(cb);
        item.CbCount++;
    }

    private void AddTexToItem(ScheduledWorkItem item, in ComputeTextureBinding tex)
    {
        if (item.TexCount == 0) item.TexStart = _texPool.Count;
        _texPool.Add(tex);
        item.TexCount++;
    }

    private void AddDeferredTexToItem(ScheduledWorkItem item, in DeferredTextureSrvBinding tex)
    {
        if (item.DeferredTexCount == 0) item.DeferredTexStart = _deferredTexPool.Count;
        _deferredTexPool.Add(tex);
        item.DeferredTexCount++;
    }

    private void AddSamplerToItem(ScheduledWorkItem item, in ComputeSamplerBinding sampler)
    {
        if (item.SamplerCount == 0) item.SamplerStart = _samplerPool.Count;
        _samplerPool.Add(sampler);
        item.SamplerCount++;
    }

    private void AddSrvBufToItem(ScheduledWorkItem item, in ComputeSrvBufferBinding srv)
    {
        if (item.SrvBufCount == 0) item.SrvBufStart = _srvBufPool.Count;
        _srvBufPool.Add(srv);
        item.SrvBufCount++;
    }

    private void AddDeferredBufToItem(ScheduledWorkItem item, in DeferredBufferSrvBinding srv)
    {
        if (item.DeferredBufCount == 0) item.DeferredBufStart = _deferredBufPool.Count;
        _deferredBufPool.Add(srv);
        item.DeferredBufCount++;
    }

    private void AddUavToItem(ScheduledWorkItem item, in ComputeUavBinding uav)
    {
        if (item.UavCount == 0) item.UavStart = _uavPool.Count;
        _uavPool.Add(uav);
        item.UavCount++;
    }

    private static bool IsIrFormatSupportedByBackend(
        ShaderIrFormat irFormat,
        IShaderPreviewDevice device,
        bool hasCustomTranslator)
    {
        var backendKind = device.BackendKind;
        var route = GraphicsRouting.Current;
        if (backendKind == ShaderPreviewBackendKind.Direct3D12)
        {
            if (irFormat == ShaderIrFormat.SpirV)
                return device.TranslatesSpirvCompute;
            return route.Policy != ShaderTranslationPolicy.Require &&
                (irFormat == ShaderIrFormat.Dxbc || irFormat == ShaderIrFormat.Dxil && device.Capabilities.SupportsNativeDxil);
        }
        if (route.Policy == ShaderTranslationPolicy.Require && backendKind == ShaderPreviewBackendKind.Vulkan)
            return false;
        if ((route.RequestsSource || route.UsesOpenGlSpirvSource) &&
            backendKind is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.OpenGL &&
            irFormat is ShaderIrFormat.SpirV or ShaderIrFormat.Dxil)
            return true;
        if (hasCustomTranslator && irFormat != ShaderIrFormat.Unknown)
        {
            return true;
        }

        return backendKind switch
        {
            ShaderPreviewBackendKind.Direct3D11 => irFormat == ShaderIrFormat.Dxbc,
            ShaderPreviewBackendKind.Vulkan => irFormat is ShaderIrFormat.SpirV or ShaderIrFormat.Dxbc,
            ShaderPreviewBackendKind.OpenGL => irFormat is ShaderIrFormat.GlslCore or ShaderIrFormat.GlslEs or ShaderIrFormat.Dxbc,
            ShaderPreviewBackendKind.Metal => irFormat is ShaderIrFormat.MetalSource or ShaderIrFormat.MetalAir,
            _ => false
        };
    }

    private static bool IsResourceSatisfiedByScene(string name, IReadOnlySet<string>? sceneResources) =>
        KnownBuiltInSceneResourceNames.Contains(name)
        || (sceneResources != null && sceneResources.Contains(name));

    private static bool IsUavBindingValid(in ComputeUavBinding uav) => uav.Kind switch
    {
        ComputeUavKind.Texture or ComputeUavKind.TextureMip => uav.Texture.IsValid,
        ComputeUavKind.ComputeBuffer or ComputeUavKind.CounterBuffer => uav.ComputeBuffer.IsValid,
        ComputeUavKind.AppendBuffer => uav.AppendBuffer.IsValid,
        ComputeUavKind.IndirectBuffer => uav.IndirectBuffer.IsValid,
        _ => false
    };

    private static bool IsSrvBufferBindingValid(in ComputeSrvBufferBinding srv) => srv.Kind switch
    {
        ComputeSrvBufferKind.GpuBuffer => srv.GpuBuffer.IsValid,
        ComputeSrvBufferKind.ComputeBuffer => srv.ComputeBuffer.IsValid,
        ComputeSrvBufferKind.AppendBuffer => srv.AppendBuffer.IsValid,
        ComputeSrvBufferKind.IndirectBuffer => srv.IndirectBuffer.IsValid,
        _ => false
    };
}
