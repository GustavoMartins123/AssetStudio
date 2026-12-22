using System;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice : IShaderPreviewDevice
{
    private const int DxgiRgba32Float = 2, DxgiRgba16Float = 10, DxgiR11G11B10Float = 26,
        DxgiR32G8X24Typeless = 19, DxgiD32FloatS8X24Uint = 20, DxgiR32FloatX8X24Typeless = 21,
        DxgiRgba8 = 28, DxgiRgba8Srgb = 29, DxgiRg16Float = 34,
        DxgiR32Typeless = 39, DxgiD32Float = 40, DxgiR32Float = 41, DxgiR32Uint = 42, DxgiD24UnormS8Uint = 45,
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
    private const int StageCount = 6, ConstantBufferSlots = 14, ShaderResourceSlots = 64, SamplerSlots = 16, MaxShadowVertexStreams = 8, CsUavSlots = 64;

    private static readonly Guid IidDxgiResource = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
    private static readonly Guid IidDxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");

    // Slots are from the Windows SDK definitions of ID3D11Device, ID3D11DeviceContext, and ID3D11DeviceContext1.
    private readonly nint _device;
    private readonly nint _context;
    private readonly nint _context1;
    private readonly bool _supportsMapNoOverwriteSrv;
    private readonly D3D11Hardware _hardware;
    private readonly D3D11ResourceLifetime _lifetime = new();
    private bool _disposed;

    public D3D11PreviewDevice() : this(preferredAdapterLuid: null, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid) : this(preferredAdapterLuid, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid, bool singleThreaded)
    {
        _hardware = new D3D11Hardware(preferredAdapterLuid, singleThreaded);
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
    internal bool IsSingleThreaded { get; }
    internal long TrackedGpuMemoryBytes => _lifetime.TrackedBytes;
    internal long ReportedMemoryPressureBytes => _lifetime.ReportedBytes;
    internal bool LastDisposeTrimmedDxgi => _hardware.LastDisposeTrimmedDxgi;

    internal PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _lifetime.Metrics;
    }

    internal static bool IsSupportedOnCurrentHost()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            using var device = new D3D11PreviewDevice();
            return true;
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

    private nint Keep(int hr, nint resource, string operation)
    {
        if (hr < 0)
        {
            Release(resource);
            Check(hr, operation);
        }
        if (resource == 0)
        {
            throw new InvalidOperationException($"Direct3D 11 returned no resource while attempting to {operation}.");
        }
        _lifetime.TrackResource(resource);
        return resource;
    }

    private void Check(int result, string operation) => D3D11Native.Check(result, operation, _device);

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
        }
        try
        {
            _hardware.ClearState();
            _lifetime.ReleaseAll();
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _indirectBuffers.Clear();
            _textures.Clear();
            _samplers.Clear();
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _stagingTextures.Clear();
            _shaderCache.Clear();
            _shaderSrvSignatures.Clear();
            _formatSampleCmpSupport.Clear();
            _inputLayoutCache.Clear();
            _indirectUploadBuffer = 0;
            _indirectUploadCapacity = 0;
            _indirectUploadOffset = 0;
            _liveIndirectBufferCount = 0;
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
