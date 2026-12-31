using System;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice : IShaderPreviewDevice
{
    private const int DxgiRgba32Float = 2, DxgiRgba16Float = 10, DxgiR11G11B10Float = 26,
        DxgiR32G8X24Typeless = 19, DxgiD32FloatS8X24Uint = 20, DxgiR32FloatX8X24Typeless = 21,
        DxgiRgba8 = 28, DxgiRgba8Srgb = 29, DxgiRg16Float = 34,
        DxgiR32Typeless = 39, DxgiD32Float = 40, DxgiR32Float = 41, DxgiR32Uint = 42,
        DxgiR24G8Typeless = 44, DxgiD24UnormS8Uint = 45, DxgiR24UnormX8Typeless = 46,
        DxgiRg8Unorm = 49, DxgiR16Float = 54, DxgiR16Unorm = 56, DxgiR16Uint = 57, DxgiR8Unorm = 61, DxgiA8Unorm = 65,
        DxgiBc1Unorm = 71, DxgiBc1UnormSrgb = 72, DxgiBc2Unorm = 74, DxgiBc2UnormSrgb = 75,
        DxgiBc3Unorm = 77, DxgiBc3UnormSrgb = 78, DxgiBc4Unorm = 80, DxgiBc5Unorm = 83,
        DxgiB5G6R5Unorm = 85, DxgiBgra8Unorm = 87, DxgiBgra8UnormSrgb = 91, DxgiBc6hUf16 = 95, DxgiBc7Unorm = 98, DxgiBc7UnormSrgb = 99,
        DxgiB4G4R4A4Unorm = 115;

    private const uint BindVertexBuffer = 1, BindIndexBuffer = 2, BindConstantBuffer = 4,
        BindShaderResource = 8, BindRenderTarget = 32, BindDepthStencil = 64, BindUnorderedAccess = 128;

    private const uint MiscGenerateMips = 0x1u, MiscShared = 0x2u, MiscTextureCube = 0x4u, MiscDrawIndirectArgs = 0x10u, MiscSharedKeyedMutex = 0x100u;
    private const int RtvDimensionTexture2D = 4, RtvDimensionTexture2DArray = 5;

    private const uint TopologyPointList = 1, TopologyTriangleList = 4, TopologyTrianglePatchList = 35;
    private const int StageCount = 6, ConstantBufferSlots = 14, ShaderResourceSlots = 128, SamplerSlots = 16, MaxShadowVertexStreams = 8, CsUavSlots = 64;

    private static readonly Guid IidDxgiResource = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
    private static readonly Guid IidDxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");

    // Slots are from the Windows SDK definitions of ID3D11Device, ID3D11DeviceContext, and ID3D11DeviceContext1.
    private readonly nint _device;
    private readonly nint _context;
    private readonly nint _context1;
    private readonly bool _supportsMapNoOverwriteSrv;
    private readonly D3D11Hardware _hardware;
    private readonly D3D11ResourceLifetime _lifetime = new();
    private Func<long, long>? _oomEvictionCallback;
    private bool _inOomRecovery;
    private ulong _currentFenceEpoch = 1UL;
    private ulong _completedFenceEpoch;
    private bool _hasUnflushedCommands;
    private long _maintenanceEpoch;
    private bool _disposed;

    public D3D11PreviewDevice() : this(preferredAdapterLuid: null, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid) : this(preferredAdapterLuid, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid, bool singleThreaded)
        : this(preferredAdapterLuid, singleThreaded, forceSoftware: false)
    {
    }

    internal D3D11PreviewDevice(long? preferredAdapterLuid, bool singleThreaded, bool forceSoftware)
    {
        _hardware = new D3D11Hardware(preferredAdapterLuid, singleThreaded, forceSoftware);
        // Borrowed aliases keep vtable dispatch on the hot path unchanged.
        _device = _hardware.Device;
        _context = _hardware.Context;
        _context1 = _hardware.Context1;
        _supportsMapNoOverwriteSrv = _hardware.SupportsMapNoOverwriteSrv;
        IsSingleThreaded = singleThreaded;
        Array.Fill(_boundRtvMips, -1);
        Array.Fill(_boundCsUavMips, -1);
    }

    public string BackendName => "Direct3D 11";
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
    public PreviewDeviceCapabilities Capabilities => _hardware.Capabilities;
    internal long AdapterLuid => _hardware.AdapterLuid;
    internal long? QueryDriverVersion() => _hardware.QueryDriverVersion();
    internal string AdapterName => _hardware.AdapterName;
    internal bool IsSingleThreaded { get; }
    internal long TrackedGpuMemoryBytes => _lifetime.TrackedBytes;
    internal long ReportedMemoryPressureBytes => _lifetime.ReportedBytes;
    internal bool LastDisposeTrimmedDxgi => _hardware.LastDisposeTrimmedDxgi;

    public GpuMemoryBudgetInfo QueryMemoryBudget() => _hardware.QueryMemoryBudget();

    public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _lifetime.Breakdown;
    }

    public PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _lifetime.Metrics;
    }

    public GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        GetBufferPoolStats(out long bufPooled, out long bufLargest, out int bufCount);
        GetTexturePoolStats(out long texPooled, out long texLargest, out int texCount);
        long active = _lifetime.TrackedBytes;
        long deferred = _lifetime.DeferredRetirementBytes;
        long pooled = GpuMemoryMath.SaturatingAdd(bufPooled, texPooled);
        long largest = Math.Max(bufLargest, texLargest);
        int freeSpanCount = GpuMemoryMath.SaturatingAddInt(bufCount, texCount);
        long dedicated = GpuMemoryMath.SaturatingAdd(active, deferred);
        long allocated = GpuMemoryMath.SaturatingAdd(dedicated, pooled);
        return new GpuFragmentationMetrics(
            AllocatedDeviceBytes: allocated,
            SuballocatedUsedBytes: active,
            FreeBytes: pooled,
            LargestFreeSpanBytes: Math.Min(largest, pooled),
            FreeSpanCount: freeSpanCount,
            SlabCount: 0,
            DedicatedAllocationCount: _lifetime.LiveTrackedResourceCount,
            DedicatedBytes: dedicated);
    }

    public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        if (_disposed)
        {
            return default;
        }
        _maintenanceEpoch++;
        long reclaimedBytes = 0L;
        int releasedResources = 0;
        int drainedRetired = 0;
        bool trimmedDriver = false;

        var initialPoll = PollDeferredDestructionsCore(allowEmit: true);
        drainedRetired += initialPoll.Count;
        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, initialPoll.Bytes);

        switch (level)
        {
            case GpuMemoryTrimLevel.Idle:
            {
                var bufTrim = TrimBufferPool(maxIdleEpochs: 60L, releaseImmediately: false);
                var texTrim = TrimTexturePool(maxIdleEpochs: 60L, releaseImmediately: false);
                var indirectTrim = ShrinkIndirectUploadBuffer(allowReleaseWhenUnused: true, forceShrink: false, releaseImmediately: false);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, bufTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, texTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, indirectTrim.ReclaimedBytes);
                releasedResources += bufTrim.ReleasedCount + texTrim.ReleasedCount + indirectTrim.ReleasedCount;
                break;
            }
            case GpuMemoryTrimLevel.Moderate:
            {
                var bufTrim = TrimBufferPool(maxIdleEpochs: 15L, releaseImmediately: false);
                var texTrim = TrimTexturePool(maxIdleEpochs: 15L, releaseImmediately: false);
                var stagingTrim = TrimOversizedStagingTextures();
                var indirectTrim = ShrinkIndirectUploadBuffer(allowReleaseWhenUnused: true, forceShrink: true, releaseImmediately: false);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, bufTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, texTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, stagingTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, indirectTrim.ReclaimedBytes);
                releasedResources += bufTrim.ReleasedCount + texTrim.ReleasedCount + stagingTrim.ReleasedCount + indirectTrim.ReleasedCount;
                break;
            }
            case GpuMemoryTrimLevel.Aggressive:
            {
                var bufTrim = TrimBufferPool(maxIdleEpochs: 0L, releaseImmediately: false);
                var texTrim = TrimTexturePool(maxIdleEpochs: 0L, releaseImmediately: false);
                var readbackTrim = ReleaseReadbackCore(releaseImmediately: false);
                var indirectTrim = ShrinkIndirectUploadBuffer(allowReleaseWhenUnused: true, forceShrink: true, releaseImmediately: false);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, bufTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, texTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, readbackTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, indirectTrim.ReclaimedBytes);
                releasedResources += bufTrim.ReleasedCount + texTrim.ReleasedCount + readbackTrim.ReleasedCount + indirectTrim.ReleasedCount;
                var finalPoll = PollDeferredDestructionsCore(allowEmit: true);
                drainedRetired += finalPoll.Count;
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, finalPoll.Bytes);
                trimmedDriver = _hardware.TrimDxgiDevice();
                break;
            }
            case GpuMemoryTrimLevel.EmergencyOom:
            {
                var bufTrim = TrimBufferPool(maxIdleEpochs: 0L, releaseImmediately: true);
                var texTrim = TrimTexturePool(maxIdleEpochs: 0L, releaseImmediately: true);
                var readbackTrim = ReleaseReadbackCore(releaseImmediately: true);
                var indirectTrim = ShrinkIndirectUploadBuffer(allowReleaseWhenUnused: true, forceShrink: true, releaseImmediately: true);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, bufTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, texTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, readbackTrim.ReclaimedBytes);
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, indirectTrim.ReclaimedBytes);
                releasedResources += bufTrim.ReleasedCount + texTrim.ReleasedCount + readbackTrim.ReleasedCount + indirectTrim.ReleasedCount;
                var drainedAll = _lifetime.DrainAllDeferred(releaseQueries: true);
                drainedRetired += drainedAll.Count;
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, drainedAll.Bytes);
                trimmedDriver = _hardware.TrimDxgiDevice();
                break;
            }
        }

        return new GpuMemoryTrimResult(
            ReclaimedBytes: reclaimedBytes,
            ReleasedResources: releasedResources,
            ReclaimedSlabs: 0,
            DrainedRetiredResources: drainedRetired,
            TrimmedDriverMemory: trimmedDriver);
    }

    public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category) =>
        TagBufferCategoryCore(buffer, category);

    public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category) =>
        TagTextureCategoryCore(texture, category);

    public void RegisterOomEvictionCallback(Func<long, long>? callback) =>
        _oomEvictionCallback = callback;

    public void PollDeferredDestructions()
    {
        if (!_disposed)
        {
            _ = PollDeferredDestructionsCore(allowEmit: true);
        }
    }

    private bool ReleaseOrDefer(nint resource, long byteWeight = 0L)
    {
        if (resource == 0)
        {
            return false;
        }
        if (!_disposed && _hasUnflushedCommands)
        {
            _lifetime.DeferRelease(resource, _currentFenceEpoch, byteWeight);
            return false;
        }
        _lifetime.ReleaseTracked(resource);
        return true;
    }

    private bool TryRecoverFromOom(long requestedBytes)
    {
        if (_disposed || _inOomRecovery)
        {
            return false;
        }
        _inOomRecovery = true;
        try
        {
            _ = TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom);
            var callback = _oomEvictionCallback;
            if (callback != null)
            {
                _ = callback(Math.Max(0L, requestedBytes));
                _ = TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom);
            }
            return true;
        }
        finally
        {
            _inOomRecovery = false;
        }
    }

    internal static bool IsSupportedOnCurrentHost() => IsSupportedOnCurrentHost(forceSoftware: false);

    internal static bool IsSupportedOnCurrentHost(bool forceSoftware)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            using var device = new D3D11PreviewDevice(null, singleThreaded: false, forceSoftware: forceSoftware);
            return !forceSoftware || device.Capabilities.IsSoftwareRenderer;
        }
        catch (Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Rendering);
            var code = classified.OutcomeKind == AssetOutcomeKind.MissingDependency
                ? AssetDiagnosticCode.DependencyMissing
                : AssetDiagnosticCode.DeviceFailed;
            Logger.Warning(
                $"Direct3D 11 preview probe unavailable [{code}] ({ex.GetType().Name}): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return false;
        }
    }

    public IDisposable EnterContextScope() => NoOpScope.Instance;

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int dxgiFormat = format == PreviewTextureFormat.Depth32Float ? DxgiD32Float : ToDxgiFormat(format);
        uint levels = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, int, uint, uint*, int>)Slot(_device, 30))(
            _device, dxgiFormat, checked((uint)sampleCount), &levels);
        Check(result, "check multisampled support");
        if (levels == 0)
        {
            throw new NotSupportedException($"D3D11 format {format} ({dxgiFormat}) does not support {sampleCount} samples.");
        }
    }

    public void RequireVertexRenderTargetArrayIndex()
    {
        if (!Capabilities.SupportsVertexRenderTargetArrayIndex)
        {
            throw new NotSupportedException("This Direct3D 11 device cannot select a render target array slice from a vertex shader.");
        }
    }

    private nint Keep(int hr, nint resource, string operation, long requestedBytes = 0L, bool recoveryAttempted = false)
    {
        if (hr < 0)
        {
            Release(resource);
            Check(hr, operation, requestedBytes, recoveryAttempted);
        }
        if (resource == 0)
        {
            throw new InvalidOperationException($"Direct3D 11 returned no resource while attempting to {operation}.");
        }
        _lifetime.TrackResource(resource);
        return resource;
    }

    private void Check(int result, string operation, long requestedBytes = 0L, bool recoveryAttempted = false) =>
        D3D11Native.Check(result, operation, _device, requestedBytes, recoveryAttempted);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        System.Collections.Generic.List<Exception>? failures = null;
        var profiler = ActiveProfiler;
        ActiveProfiler = null;
        try
        {
            profiler?.Dispose();
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }
        finally
        {
            _disposed = true;
            _oomEvictionCallback = null;
        }
        try
        {
            _hardware.ClearState();
            _lifetime.ReleaseAll();
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _indirectBuffers.Clear();
            _bufferPool.Clear();
            _textures.Clear();
            _renderTargetPool.Clear();
            _samplers.Clear();
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _stagingTextures.Clear();
            _activeReadbackPinnedStaging = 0;
            _activeReadbackPinnedSecond = 0;
            CancelPendingReadback();
            _shaderCache.Clear();
            _shaderSrvSignatures.Clear();
            _formatSampleCmpSupport.Clear();
            _inputLayoutCache.Clear();
            _blendCache.Clear();
            _depthCache.Clear();
            _rasterizerCache.Clear();
            _samplerCache.Clear();
            _indirectUploadBuffer = 0;
            _indirectUploadCapacity = 0L;
            _indirectUploadOffset = 0L;
            _indirectUploadPeakUsedBytes = 0L;
            _indirectUploadUndersizedTicks = 0;
            _liveIndirectBufferCount = 0;
            _hasUnflushedCommands = false;
            ResetShadowState();
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }
        finally
        {
            try
            {
                _hardware.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }
        if (failures != null)
        {
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            throw new AggregateException(failures);
        }
    }

    private sealed class NoOpScope : IDisposable
    {
        internal static readonly NoOpScope Instance = new();
        public void Dispose() { }
    }
}
