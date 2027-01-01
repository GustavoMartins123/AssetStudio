using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice : IShaderPreviewDevice
{
    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory2(uint flags, Guid* iid, nint* factory);
    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12CreateDevice(nint adapter, uint level, Guid* iid, nint* device);
    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12GetDebugInterface(Guid* iid, nint* instance);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterDescription
    {
        public fixed char Name[128];
        public uint Vendor, DeviceId, Subsystem, Revision;
        public nuint Dedicated, System, Shared;
        public long Luid;
        public uint Flags;
    }

    private nint _device, _adapter, _queue, _fence;
    private AdapterDescription _description;
    private readonly Lock _gate = new();
    private readonly EventWaitHandle _completed = new(false, EventResetMode.AutoReset);
    private readonly RecordingScope _reusableScope;
    private bool _reusableScopeActive;
    private bool _disposed, _lost;
    private static long s_lastHandle;
    internal enum Operation { CreateQueue, CreateTexture, Upload, Close, Execute, Signal, Wait, Readback, Present, CheckTargetBudget }
    private readonly Action<Operation>? _beforeOperation;

    public string BackendName => "Direct3D 12";
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D12;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal string AdapterName { get; }
    internal long AdapterLuid => _description.Luid;
    internal bool IsSoftware => (_description.Flags & 2) != 0;
    internal int ShaderModel { get; }
    internal int RootSignatureVersion { get; }
    internal bool MultiDrawIndirectEnabled { get; }
    internal bool GpuDrivenEnabled { get; }
    internal bool AsyncComputeCullingEnabled { get; }
    internal bool CanCompileGpuDrivenShaders { get; }
    internal bool CanCompileBindlessShaders { get; }
    internal D3D12OptimizationPolicyReport OptimizationPolicy { get; private set; } = null!;
    internal string Diagnostics => $"{AdapterName} · SM {ShaderModel >> 4}.{ShaderModel & 15} · {DriverVersion} · LUID {AdapterLuid}";
    internal string DriverVersion { get; }
    internal HardwareInfo Hardware { get; }
    internal sealed record HardwareInfo(int FeatureLevel, int ShaderModel, int RootSignature, bool Uma,
        int HeapTier, int BindingTier, int TiledTier, bool? WaveOps, int? DxrTier, int? VrsTier,
        int? MeshTier, int? SamplerFeedbackTier, bool? EnhancedBarriers, bool? GpuUpload,
        int? WorkGraphsTier, ulong TimestampFrequency);

    internal readonly record struct D3D12TelemetrySnapshot(
        long RootCbvCalls,
        long RootCbvReuses,
        long RootConstantCalls,
        long RootSignatureCacheHits,
        long RootSignatureCacheMisses,
        long LegacyBarrierCount,
        long LegacyBarrierGroups,
        long EnhancedBarrierCount,
        long EnhancedBarrierGroups,
        long BarriersCoalesced,
        long BarrierPromotionsSkipped,
        long UavBarriersSkipped,
        long TableCacheHits,
        long TableCacheMisses,
        long DescriptorWrites,
        long DescriptorReuses,
        long DescriptorHeapSwitches,
        long TablesBound,
        long RootChanges,
        long PassStateCalls,
        long PassStateReuses,
        long VertexBufferCalls,
        long VertexBufferReuses,
        long IndexBufferCalls,
        long IndexBufferReuses,
        long PsoCalls,
        long PsoReuses,
        long DirectDrawCalls,
        long SingleIndirectDrawCalls,
        long MultiDrawIndirectCalls,
        long MultiDrawIndirectCountCalls,
        long IndirectCommandsExecuted,
        long ComputeDispatches,
        int BindlessActiveViewSlots,
        int BindlessActiveSamplerSlots,
        long BindlessDescriptorsWritten,
        long BindlessSlotReuses,
        long BindlessHeapGrows,
        long PipelineCreations,
        long PipelineHits,
        long PipelineLibraryHits,
        long DynamicUploadCreations,
        long DynamicUploadReuses,
        long CopyQueueSubmissions = 0,
        long CopyQueueBytesUploaded = 0,
        long AsyncComputeSubmissions = 0,
        long AsyncComputeDispatches = 0,
        long CrossQueueFenceWaits = 0,
        long ParallelRecordPasses = 0,
        long ParallelCommandListsSubmitted = 0,
        long ParallelDrawPacketsRecorded = 0,
        long DescriptorsCreated = 0,
        long PersistentSrvTableHits = 0,
        long PersistentSrvTableMisses = 0,
        long PersistentSrvTableEvictions = 0,
        int PersistentSrvActiveTables = 0);

    internal D3D12TelemetrySnapshot CaptureTelemetrySnapshot() => new(
        RootCbvCalls: RootCbvCalls,
        RootCbvReuses: RootCbvReuses,
        RootConstantCalls: RootConstantCalls,
        RootSignatureCacheHits: RootSignatureCacheHits,
        RootSignatureCacheMisses: RootSignatureCacheMisses,
        LegacyBarrierCount: LegacyBarrierCount,
        LegacyBarrierGroups: LegacyBarrierGroups,
        EnhancedBarrierCount: EnhancedBarrierCount,
        EnhancedBarrierGroups: EnhancedBarrierGroups,
        BarriersCoalesced: BarriersCoalesced,
        BarrierPromotionsSkipped: BarrierPromotionsSkipped,
        UavBarriersSkipped: UavBarriersSkipped,
        TableCacheHits: TableCacheHits,
        TableCacheMisses: TableCacheMisses,
        DescriptorWrites: DescriptorWrites,
        DescriptorReuses: DescriptorReuses,
        DescriptorHeapSwitches: DescriptorHeapSwitches,
        TablesBound: TablesBound,
        RootChanges: RootChanges,
        PassStateCalls: PassStateCalls,
        PassStateReuses: PassStateReuses,
        VertexBufferCalls: VertexBufferCalls,
        VertexBufferReuses: VertexBufferReuses,
        IndexBufferCalls: IndexBufferCalls,
        IndexBufferReuses: IndexBufferReuses,
        PsoCalls: PsoCalls,
        PsoReuses: PsoReuses,
        DirectDrawCalls: DirectDrawCalls,
        SingleIndirectDrawCalls: SingleIndirectDrawCalls,
        MultiDrawIndirectCalls: MultiDrawIndirectCalls,
        MultiDrawIndirectCountCalls: MultiDrawIndirectCountCalls,
        IndirectCommandsExecuted: IndirectCommandsExecuted,
        ComputeDispatches: ComputeDispatches,
        BindlessActiveViewSlots: BindlessActiveViewSlots,
        BindlessActiveSamplerSlots: BindlessActiveSamplerSlots,
        BindlessDescriptorsWritten: BindlessDescriptorsWritten,
        BindlessSlotReuses: BindlessSlotReuses,
        BindlessHeapGrows: BindlessHeapGrows,
        PipelineCreations: PipelineCreations,
        PipelineHits: PipelineHits,
        PipelineLibraryHits: PipelineLibraryHits,
        DynamicUploadCreations: DynamicUploadCreations,
        DynamicUploadReuses: DynamicUploadReuses,
        CopyQueueSubmissions: CopyQueueSubmissions,
        CopyQueueBytesUploaded: CopyQueueBytesUploaded,
        AsyncComputeSubmissions: AsyncComputeSubmissions,
        AsyncComputeDispatches: AsyncComputeDispatches,
        CrossQueueFenceWaits: CrossQueueFenceWaits,
        ParallelRecordPasses: ParallelRecordPasses,
        ParallelCommandListsSubmitted: ParallelCommandListsSubmitted,
        ParallelDrawPacketsRecorded: ParallelDrawPacketsRecorded,
        DescriptorsCreated: DescriptorsCreated,
        PersistentSrvTableHits: PersistentSrvTableHits,
        PersistentSrvTableMisses: PersistentSrvTableMisses,
        PersistentSrvTableEvictions: PersistentSrvTableEvictions,
        PersistentSrvActiveTables: PersistentSrvActiveTables);

    internal static ShaderPreviewBackendSupport Probe()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return ShaderPreviewBackendSupport.Unavailable;
        try
        {
            using var probe = new D3D12PreviewDevice();
            probe.DestroyBuffer(probe.CreateBuffer(stackalloc byte[4], PreviewBufferKind.Vertex));
            return ShaderPreviewBackendSupport.OffscreenOnly;
        }
        catch (Exception e) when (e is ExternalException or InvalidOperationException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return ShaderPreviewBackendSupport.Unavailable;
        }
    }

    internal D3D12PreviewDevice(long? adapterLuid = null, bool forceSoftware = false, int frameCount = 3)
        : this(adapterLuid, forceSoftware, frameCount, null) { }

    internal D3D12PreviewDevice(long? adapterLuid, bool forceSoftware, int frameCount, Action<Operation>? beforeOperation)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Direct3D 12 requires 64-bit Windows.");
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
            var rawOverrides = D3D12OptimizationPolicy.ReadRawOverrides();
            _beforeOperation = beforeOperation;
            _reusableScope = new RecordingScope(this, reusable: true);
            _frames = new Frame[frameCount];
            EnableDiagnostics();
            SelectAdapter(adapterLuid, forceSoftware);
            ListenForBudgetChanges();
            OpenValidationQueue();
            fixed (char* name = _description.Name) AdapterName = new string(name);
            Guid dxgi = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            ulong driver;
            int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)V(_adapter)[9])(_adapter, &dxgi, &driver);
            DriverVersion = result < 0 ? $"DXGI 0x{result:X8}" :
                $"{driver >> 48}.{(driver >> 32) & 65535}.{(driver >> 16) & 65535}.{driver & 65535}";
            CreateTimeline();
            int* options = stackalloc int[15];
            Check(Feature(0, options, 60), "D3D12_OPTIONS");
            int* arch = stackalloc int[4];
            arch[0] = 0;
            Check(Feature(1, arch, 16), "ARCHITECTURE");
            int* levels = stackalloc int[] { 0xc200, 0xc100, 0xc000, 0xb100, 0xb000 };
            LevelQuery level = new() { Count = 5, Levels = levels };
            Check(Feature(2, &level, sizeof(LevelQuery)), "FEATURE_LEVELS");
            ShaderModel = QueryHighest(7, [0x6a, 0x69, 0x68, 0x67, 0x66, 0x65, 0x64, 0x63, 0x62, 0x61, 0x60, 0x51]);
            RootSignatureVersion = QueryHighest(12, [2, 1]);
            ulong frequency;
            Check(((delegate* unmanaged[Stdcall]<nint, ulong*, int>)V(_queue)[16])(_queue, &frequency), "GetTimestampFrequency");
            Hardware = new(level.Max, ShaderModel, RootSignatureVersion, arch[2] != 0, options[14], options[4], options[3],
                Flag(8, 6, 0), Optional(27, 3, 2), Optional(30, 5, 2), Optional(32, 2, 0),
                Optional(32, 2, 1), Flag(41, 3, 1), Flag(45, 2, 1), Optional(53, 4, 0), frequency);
            EnsureTightAlignmentProbed();
            bool supportsPipelineLibrary = SupportsPipelineLibrary;
            bool dxcAvailable = D3D12ShaderCompiler.IsAvailable;
            var policy = D3D12OptimizationPolicy.Resolve(
                new D3D12OptimizationPolicy.HardwareProfile(
                    AdapterName: AdapterName,
                    DriverVersion: DriverVersion,
                    IsSoftware: IsSoftware,
                    Hardware: Hardware,
                    TightAlignmentSupported: _tightAlignmentSupported,
                    TightAlignmentTier: _tightAlignmentTier,
                    SupportsPipelineLibrary: supportsPipelineLibrary,
                    DxcAvailable: dxcAvailable),
                in rawOverrides);
            OptimizationPolicy = policy.Report;
            _pageSize = policy.PlacedHeapPageSizeBytes;
            _cachePassState = policy.StateCache;
            PersistentSrvTablesEnabled = policy.PersistentSrvTables;
            _batchBarriers = policy.BarrierBatching;
            PoolDynamicBuffers = policy.DynamicBufferPooling;
            TrimUploadPages = policy.TrimUploadPages;
            UseGpuBufferClear = policy.GpuUavClear;
            UseGpuUploadHeap = policy.GpuUploadHeapsPreference;
            UseRootCbvs = policy.RootConstantBufferViews;
            MultiDrawIndirectEnabled = policy.MultiDrawIndirect;
            GpuDrivenEnabled = policy.GpuDrivenCulling;
            CopyQueueEnabled = policy.DedicatedCopyQueue;
            AsyncComputeEnabled = policy.AsyncComputeQueue;
            AsyncComputeCullingEnabled = policy.AsyncComputeCulling;
            ParallelRecordingEnabled = policy.ParallelCommandRecording;
            ApplyAliasingPolicy(policy.TightAlignmentPreference, policy.RenderGraphAliasing);
            ApplyPipelineLibraryPolicy(
                policy.PipelineLibraryDirectory,
                policy.PipelineLibraryExplicitlyDisabled,
                policy.PipelineLibraryIsDefault);
            ApplyCompositionPolicy(policy.PresentMode, policy.PresentFallbackReason);
            ApplyEnhancedBarriersPolicy(policy.EnhancedBarriers);
            InitializeBindlessCapabilities(policy.ShaderModel66Bindless);
            CanCompileGpuDrivenShaders = ShaderModel >= 0x60 && dxcAvailable;
            CanCompileBindlessShaders = BindlessEnabled && ShaderModel >= 0x66 && dxcAvailable;
            CreateCopyQueue();
            CreateAsyncComputeQueue();
            Logger.Verbose($"D3D12 optimization policy: {OptimizationPolicy.FormatDiagnosticSummary()}");
            int maximum = 1;
            for (int n = 2; n <= 32; n *= 2)
                if (SupportsSamples(28, n) && SupportsSamples(40, n)) maximum = n;
            Capabilities = new(true, true, options[13] != 0, true, Sampled(71), Sampled(80), Sampled(98),
                maximum, IsSoftware, SupportsNativeDxil: ShaderModel >= 0x60, SupportsSeparateSamplers: true,
                SupportsConstantBufferRange: true, SupportsMapNoOverwriteCb: true, SupportsInstancedDrawing: true,
                SupportsIndirectDrawing: true, SupportsIndex16: true, SupportsIndexBufferOffset: true,
                MaxMultiDrawIndirectCount: MultiDrawIndirectEnabled ? uint.MaxValue : 0u,
                MaxBindlessTextures: BindlessEnabled ? MaxBindlessTextureCapacity : 0,
                SupportsIndirectCount: MultiDrawIndirectEnabled && GpuDrivenEnabled,
                SupportsAsyncCompute: AsyncComputeEnabled,
                SupportsParallelRecording: ParallelRecordingEnabled,
                SupportsPartiallyBoundDescriptors: BindlessEnabled,
                SupportsUpdateAfterBindDescriptors: BindlessEnabled, MaxTexture2DDimension: 16384)
                {
                    SupportsDrawIndirectFirstInstance = MultiDrawIndirectEnabled,
                    SupportsPushConstants = true,
                    SupportsGlobalBindlessHeap = BindlessEnabled,
                    SupportsDedicatedAsyncCompute = AsyncComputeEnabled,
                    SupportsDedicatedTransferQueue = CopyQueueEnabled,
                    SupportsBufferRangeUpdate = true
                };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void EnableDiagnostics()
    {
        string? mode = Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_VALIDATION");
        if (string.IsNullOrEmpty(mode)) return;
        if (mode is not ("debug" or "gpu" or "dred"))
            throw new ArgumentException("ASSETSTUDIO_D3D12_VALIDATION accepts debug, gpu or dred.");
        EnableRemovalDiagnostics();
        if (mode == "dred") return;
        Guid iid = new("affaa4ca-63fe-4d8e-b8ad-159000af4304");
        nint debug = 0;
        Check(D3D12GetDebugInterface(&iid, &debug), "ID3D12Debug1");
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)V(debug)[3])(debug);
            if (mode == "gpu") ((delegate* unmanaged[Stdcall]<nint, int, void>)V(debug)[4])(debug, 1);
        }
        finally { Release(debug); }
    }

    private void SelectAdapter(long? requested, bool software)
    {
        Guid factoryId = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
        Guid adapterId = new("29038f61-3839-4626-91fd-086879011a05");
        Guid adapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");
        Guid deviceId = new("189819f1-1db6-4b57-be54-1821339b85f7");
        nint factory = 0;
        Check(CreateDXGIFactory2(0, &factoryId, &factory), "CreateDXGIFactory2");
        try
        {
            int lastResult = 0;
            for (uint index = 0; ; index++)
            {
                nint item = 0;
                int hr = software
                    ? ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(factory)[27])(factory, &adapterId, &item)
                    : ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)V(factory)[12])(factory, index, &item);
                if (hr == unchecked((int)0x887a0002)) break;
                Check(hr, "DXGI adapter enumeration");
                try
                {
                    AdapterDescription desc;
                    Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)V(item)[10])(item, &desc), "GetDesc1");
                    if (software != ((desc.Flags & 2) != 0) || requested.HasValue && requested != desc.Luid)
                    {
                        if (software) break;
                        continue;
                    }
                    nint device = 0;
                    lastResult = D3D12CreateDevice(item, 0xb000, &deviceId, &device);
                    if (lastResult < 0)
                    {
                        if (requested.HasValue || software) break;
                        continue;
                    }
                    _device = device;
                    _description = desc;
                    nint adapter = 0;
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(item)[0])(item, &adapter3, &adapter), "IDXGIAdapter3");
                    _adapter = adapter;
                    return;
                }
                finally { Release(item); }
            }
            Check(lastResult, "D3D12CreateDevice");
            throw new InvalidOperationException($"No D3D12 adapter for LUID {requested}, software={software}.");
        }
        finally { Release(factory); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LevelQuery { internal int Count; internal int* Levels; internal int Max; }

    private int Feature(int type, void* data, int length) =>
        ((delegate* unmanaged[Stdcall]<nint, int, void*, int, int>)V(_device)[13])(_device, type, data, length);

    private int QueryHighest(int type, ReadOnlySpan<int> versions)
    {
        foreach (int version in versions)
        {
            int value = version;
            int hr = Feature(type, &value, sizeof(int));
            if (hr >= 0) return value;
            if (hr != unchecked((int)0x80070057)) Check(hr, "CheckFeatureSupport");
        }
        throw new NotSupportedException($"D3D12 feature {type} has no recognized version.");
    }

    private int? Optional(int type, int count, int index)
    {
        int* values = stackalloc int[count];
        int hr = Feature(type, values, count * sizeof(int));
        if (hr == unchecked((int)0x80070057)) return null;
        Check(hr, "CheckFeatureSupport");
        return values[index];
    }

    private bool? Flag(int type, int count, int index) => Optional(type, count, index) is int value ? value != 0 : null;
    private bool Sampled(int format)
    {
        int* query = stackalloc int[] { format, 0, 0 };
        Check(Feature(3, query, 12), "FORMAT_SUPPORT");
        return (query[1] & 0x200) != 0;
    }

    private bool SupportsSamples(int format, int samples)
    {
        int* query = stackalloc int[] { format, samples, 0, 0 };
        Check(Feature(4, query, 16), "MULTISAMPLE_QUALITY_LEVELS");
        return query[3] > 0;
    }

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
        if (sampleCount <= 0 || !SupportsSamples(DxFormat(format), sampleCount))
            throw new NotSupportedException($"D3D12 does not support {sampleCount} samples of {format}.");
    }

    public void RequireVertexRenderTargetArrayIndex()
    {
        if (!Capabilities.SupportsVertexRenderTargetArrayIndex)
            throw new NotSupportedException("Vertex shader array indexing is unavailable.");
    }

    public GpuMemoryBudgetInfo QueryMemoryBudget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long* data = stackalloc long[8];
        for (int segment = 0; segment < 2; segment++)
            Check(((delegate* unmanaged[Stdcall]<nint, int, int, long*, int>)V(_adapter)[14])
                (_adapter, 0, segment, data + segment * 4), "QueryVideoMemoryInfo");
        return new(GpuBackendKind.Direct3D12, BackendName, AdapterName, AdapterLuid,
            IsSoftware ? GpuMemoryArchitecture.Software : Hardware.Uma ? GpuMemoryArchitecture.UnifiedMemory : GpuMemoryArchitecture.Discrete,
            true, "IDXGIAdapter3.QueryVideoMemoryInfo", data[0], data[1], (long)_description.Dedicated,
            data[4], data[5], (long)_description.Shared, Hardware.Uma ? data[1] : data[5], DateTimeOffset.UtcNow);
    }

    private static void** V(nint obj) => *(void***)obj;
    private static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)V(obj)[2])(obj);
    }

    private static void Check(int hr, string operation)
    {
        if (hr >= 0) return;
        if (hr == unchecked((int)0x8007000e)) throw new OutOfMemoryException($"D3D12 {operation} failed (0x{hr:X8}).");
        throw new COMException($"D3D12 {operation} failed (0x{hr:X8}).", hr);
    }

    private int NextId()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Handles cross asynchronous viewport generations. Never reuse a retired value.
        return checked((int)Interlocked.Increment(ref s_lastHandle));
    }

    private bool _releasingScene;

    internal IDisposable EnterSceneReleaseScope()
    {
        _gate.Enter();
        if (_disposed)
        {
            _gate.Exit();
            throw new ObjectDisposedException(nameof(D3D12PreviewDevice));
        }
        _releasingScene = true;
        return new SceneReleaseScope(this);
    }

    public IDisposable EnterContextScope()
    {
        _gate.Enter();
        if (!_disposed && (!_lost || _releasingScene))
        {
            if (!_reusableScopeActive)
            {
                _reusableScopeActive = true;
                return _reusableScope;
            }
            return new RecordingScope(this, reusable: false);
        }
        _gate.Exit();
        ObjectDisposedException.ThrowIf(_disposed, this);
        throw Invalidated();
    }

    private sealed class RecordingScope(D3D12PreviewDevice device, bool reusable) : IDisposable
    {
        private D3D12PreviewDevice? _owner = device;
        private readonly bool _reusable = reusable;

        public void Dispose()
        {
            if (_reusable)
            {
                if (_owner is { } owner && owner._gate.IsHeldByCurrentThread && owner._reusableScopeActive)
                {
                    owner._reusableScopeActive = false;
                    owner._gate.Exit();
                }
                return;
            }
            Interlocked.Exchange(ref _owner, null)?._gate.Exit();
        }
    }

    private sealed class SceneReleaseScope(D3D12PreviewDevice device) : IDisposable
    {
        private D3D12PreviewDevice? _device = device;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _device, null) is not { } owner) return;
            owner._releasingScene = false;
            owner._gate.Exit();
        }
    }
}
