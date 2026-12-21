using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NumericsVector4 = System.Numerics.Vector4;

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
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const long MemoryPressureSyncThresholdBytes = 64L * 1024L;

    private const uint CreateDeviceSingleThreaded = 0x1u, CreateDeviceBgraSupport = 0x20u;
    private const uint TopologyPointList = 1, TopologyTriangleList = 4, TopologyTrianglePatchList = 35;
    private const int StageCount = 6, ConstantBufferSlots = 14, ShaderResourceSlots = 32, SamplerSlots = 16, MaxShadowVertexStreams = 8, CsUavSlots = 64;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");
    private static readonly Guid IidDxgiResource = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
    private static readonly Guid IidDxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    private static readonly Guid IidD3D11DeviceContext1 = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1");

    // Slots are from the Windows SDK definitions of ID3D11Device, ID3D11DeviceContext, and ID3D11DeviceContext1.
    private readonly nint _device;
    private readonly nint _context;
    private readonly nint _context1;
    private readonly bool _supportsMapNoOverwriteSrv;
    private readonly Dictionary<nint, int> _resources = new();
    private readonly DenseSlotTable<BufferResource> _buffers = new(64);
    private readonly DenseSlotTable<ComputeBufferResource> _computeBuffers = new(8);
    private readonly DenseSlotTable<AppendBufferResource> _appendBuffers = new(4);
    private readonly DenseSlotTable<IndirectBufferResource> _indirectBuffers = new(8);
    private readonly DenseSlotTable<TextureResource> _textures = new(64);
    private readonly DenseSlotTable<nint> _samplers = new(32);
    private readonly DenseSlotTable<GraphicsPipelineResource> _graphicsPipelines = new(64);
    private readonly DenseSlotTable<nint> _computePipelines = new(16);
    private readonly Dictionary<(int Width, int Height, int Format), nint> _stagingTextures = new();
    private readonly Dictionary<ShaderCacheKey, CachedComEntry> _shaderCache = new();
    private readonly Dictionary<nint, ShaderCacheKey> _shaderKeyByPtr = new();
    private readonly Dictionary<InputLayoutCacheKey, CachedComEntry> _inputLayoutCache = new();
    private readonly Dictionary<nint, InputLayoutCacheKey> _inputLayoutKeyByPtr = new();
    private nint _indirectUploadBuffer;
    private int _indirectUploadCapacity;
    private int _indirectUploadOffset;
    private int _liveIndirectBufferCount;
    private long _trackedGpuBytes;
    private long _textureBytes;
    private long _stagingBytes;
    private long _reportedMemoryPressureBytes;
    private bool _disposed;

    // Shadowed OM / RS / IA / Shader / Resource binding state
    private readonly nint[] _boundRtvs = new nint[8];
    private readonly nint[] _boundRtvResources = new nint[8];
    private readonly int[] _boundRtvMips = new int[8];
    private int _boundRtvCount;
    private nint _boundDepth;
    private nint _boundDepthResource;
    private int _boundDepthMip = -1;
    private bool _hasBoundTargets, _hasBoundOmAppendUav, _hasBoundViewport;
    private nint _boundOmAppendResource;
    private int _boundVpX, _boundVpY, _boundVpW, _boundVpH;
    private int _boundGraphicsPipelineId;
    private nint _boundBlend, _boundDepthState, _boundRasterizer, _boundInputLayout;
    private bool _hasBoundBlend, _hasBoundDepthState;
    private byte _boundStencilRef;
    private nint _boundVs, _boundPs, _boundHull, _boundDomain, _boundGeometry, _boundCompute;
    private uint _boundTopology;
    private readonly int[] _boundVbIds = new int[MaxShadowVertexStreams];
    private readonly uint[] _boundVbStrides = new uint[MaxShadowVertexStreams];
    private readonly uint[] _boundVbOffsets = new uint[MaxShadowVertexStreams];
    private int _boundIbId;
    private uint _boundIbOffset;
    private uint _boundIbFormat;
    private readonly BoundCbSlot[] _boundCbs = new BoundCbSlot[StageCount * ConstantBufferSlots];
    private readonly BoundSrvSlot[] _boundSrvs = new BoundSrvSlot[StageCount * ShaderResourceSlots];
    private readonly uint[] _boundSrvStageMask = new uint[StageCount];
    private readonly nint[] _boundCsUavs = new nint[CsUavSlots];
    private readonly nint[] _boundCsUavResources = new nint[CsUavSlots];
    private readonly int[] _boundCsUavMips = new int[CsUavSlots];
    private ulong _boundCsUavMask;
    private readonly nint[] _boundSamplers = new nint[StageCount * SamplerSlots];
    private D3D11ShadowStats _shadowStats;

    public D3D11PreviewDevice() : this(preferredAdapterLuid: null, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid) : this(preferredAdapterLuid, singleThreaded: false)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid, bool singleThreaded)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Direct3D 11 shader preview requires Windows.");
        }

        uint createFlags = CreateDeviceBgraSupport | (singleThreaded ? CreateDeviceSingleThreaded : 0u);
        nint device = 0;
        nint context = 0;
        if (preferredAdapterLuid.HasValue && TryFindAdapterByLuid(preferredAdapterLuid.Value, out nint matchedAdapter))
        {
            try
            {
                int adapterResult = D3D11CreateDevice(matchedAdapter, 0 /* D3D_DRIVER_TYPE_UNKNOWN */, 0,
                    createFlags, null, 0, 7 /* SDK version */, &device, null, &context);
                if (adapterResult < 0 || device == 0 || context == 0)
                {
                    Release(context);
                    Release(device);
                    device = 0;
                    context = 0;
                }
            }
            finally
            {
                Release(matchedAdapter);
            }
        }

        if (device == 0 || context == 0)
        {
            int result = D3D11CreateDevice(0, 1 /* Hardware */, 0, createFlags,
                null, 0, 7 /* SDK version */, &device, null, &context);
            if (result < 0 || device == 0 || context == 0)
            {
                Release(context);
                Release(device);
                Check(result, "create the hardware device");
                throw new InvalidOperationException("Direct3D 11 did not return a hardware device and context.");
            }
        }

        IsSingleThreaded = singleThreaded;
        Array.Fill(_boundRtvMips, -1);
        Array.Fill(_boundCsUavMips, -1);

        _device = device;
        _context = context;
        _context1 = QueryDeviceContext1(context);
        bool supportsCbOffsetting = false;
        bool supportsMapNoOverwriteCb = false;
        bool supportsMapNoOverwriteSrv = false;
        if (_context1 != 0)
        {
            QueryD3D11Options(out supportsCbOffsetting, out supportsMapNoOverwriteCb, out supportsMapNoOverwriteSrv);
        }
        _supportsMapNoOverwriteSrv = _context1 != 0 && supportsMapNoOverwriteSrv;

        AdapterLuid = QueryDeviceAdapterLuid(_device);
        Capabilities = new PreviewDeviceCapabilities(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: SupportsVertexRenderTargetArrayIndex(),
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false,
            SupportsNativeSpirV: false,
            SupportsNativeDxil: false,
            SupportsSeparateSamplers: true,
            MaxColorAttachments: 8,
            SupportsConstantBufferRange: _context1 != 0 && supportsCbOffsetting,
            ConstantBufferOffsetAlignment: 256,
            SupportsMapNoOverwriteCb: _context1 != 0 && supportsMapNoOverwriteCb,
            SupportsInstancedDrawing: true,
            SupportsIndirectDrawing: true,
            SupportsIndex16: true,
            SupportsIndexBufferOffset: true);
    }

    public string BackendName => "Direct3D 11";
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal long AdapterLuid { get; }
    internal bool IsSingleThreaded { get; }
    internal long TrackedGpuMemoryBytes => _trackedGpuBytes;

    internal PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new(_trackedGpuBytes - _textureBytes - _stagingBytes, _textureBytes, _stagingBytes, 0, 0);
    }
    internal long ReportedMemoryPressureBytes => _reportedMemoryPressureBytes;
    internal bool LastDisposeTrimmedDxgi { get; private set; }
    internal D3D11ShadowStats ShadowStats => _shadowStats;
    internal void ResetShadowStats() => _shadowStats = default;

    private static nint QueryDeviceContext1(nint context)
    {
        Guid iid = IidD3D11DeviceContext1;
        nint context1 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(context, 0))(context, &iid, &context1);
        if (hr >= 0 && context1 != 0)
        {
            return context1;
        }
        Release(context1);
        return 0;
    }

    private void QueryD3D11Options(out bool cbOffsetting, out bool mapNoOverwriteCb, out bool mapNoOverwriteSrv)
    {
        const uint featureD3D11Options = 5u;
        D3D11OptionsData options = default;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        if (check(_device, featureD3D11Options, &options, (uint)sizeof(D3D11OptionsData)) >= 0)
        {
            cbOffsetting = options.ConstantBufferOffsetting != 0;
            mapNoOverwriteCb = options.MapNoOverwriteOnDynamicConstantBuffer != 0;
            mapNoOverwriteSrv = options.MapNoOverwriteOnDynamicBufferSrv != 0;
            return;
        }
        cbOffsetting = false;
        mapNoOverwriteCb = false;
        mapNoOverwriteSrv = false;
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
        catch
        {
            return false;
        }
    }

    internal static int ToDxgiFormat(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => DxgiRgba32Float,
        PreviewTextureFormat.Rgba16Float => DxgiRgba16Float,
        PreviewTextureFormat.R11G11B10Float => DxgiR11G11B10Float,
        PreviewTextureFormat.Rgba8Unorm => DxgiRgba8,
        PreviewTextureFormat.Rg16Float => DxgiRg16Float,
        PreviewTextureFormat.Depth32Float => DxgiR32Typeless,
        PreviewTextureFormat.R32Float => DxgiR32Float,
        PreviewTextureFormat.Depth24Stencil8 => DxgiD24UnormS8Uint,
        PreviewTextureFormat.Rg8Unorm => DxgiRg8Unorm,
        PreviewTextureFormat.R16Float => DxgiR16Float,
        PreviewTextureFormat.R16Unorm => DxgiR16Unorm,
        PreviewTextureFormat.R8Unorm => DxgiR8Unorm,
        PreviewTextureFormat.A8Unorm => DxgiA8Unorm,
        PreviewTextureFormat.Bc1Unorm => DxgiBc1Unorm,
        PreviewTextureFormat.Bc2Unorm => DxgiBc2Unorm,
        PreviewTextureFormat.Bc3Unorm => DxgiBc3Unorm,
        PreviewTextureFormat.Bc4Unorm => DxgiBc4Unorm,
        PreviewTextureFormat.Bc5Unorm => DxgiBc5Unorm,
        PreviewTextureFormat.B5G6R5Unorm => DxgiB5G6R5Unorm,
        PreviewTextureFormat.Bgra8Unorm => DxgiBgra8Unorm,
        PreviewTextureFormat.Bc6hUf16 => DxgiBc6hUf16,
        PreviewTextureFormat.Bc7Unorm => DxgiBc7Unorm,
        PreviewTextureFormat.B4G4R4A4Unorm => DxgiB4G4R4A4Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported Direct3D 11 texture format.")
    };

    internal static int ToDxgiFormat(PreviewTextureFormat format, bool srgb) => srgb
        ? format switch
        {
            PreviewTextureFormat.Rgba8Unorm => DxgiRgba8Srgb,
            PreviewTextureFormat.Bgra8Unorm => DxgiBgra8UnormSrgb,
            PreviewTextureFormat.Bc1Unorm => DxgiBc1UnormSrgb,
            PreviewTextureFormat.Bc2Unorm => DxgiBc2UnormSrgb,
            PreviewTextureFormat.Bc3Unorm => DxgiBc3UnormSrgb,
            PreviewTextureFormat.Bc7Unorm => DxgiBc7UnormSrgb,
            _ => ToDxgiFormat(format)
        }
        : ToDxgiFormat(format);

    public IDisposable EnterContextScope() => NoOpScope.Instance;

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        uint* featureLevels, uint featureLevelCount, uint sdkVersion, nint* device, uint* featureLevel, nint* context);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(Guid* riid, nint* factory);

    private static bool TryFindAdapterByLuid(long targetLuid, out nint matchedAdapter)
    {
        matchedAdapter = 0;
        Guid factoryIid = IidDxgiFactory1;
        nint factory = 0;
        if (CreateDXGIFactory1(&factoryIid, &factory) < 0 || factory == 0)
        {
            return false;
        }

        try
        {
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12);
            for (uint index = 0; ; index++)
            {
                nint adapter = 0;
                int hr = enumAdapters1(factory, index, &adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == 0)
                {
                    break;
                }

                DxgiAdapterDesc1 desc = default;
                int descHr = ((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)Slot(adapter, 10))(adapter, &desc);
                if (descHr >= 0)
                {
                    long luid = ((long)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
                    if (luid == targetLuid)
                    {
                        matchedAdapter = adapter;
                        return true;
                    }
                }
                Release(adapter);
            }
            return false;
        }
        finally
        {
            Release(factory);
        }
    }

    private static long QueryDeviceAdapterLuid(nint device)
    {
        Guid dxgiDeviceIid = IidDxgiDevice;
        nint dxgiDevice = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(device, 0))(device, &dxgiDeviceIid, &dxgiDevice) < 0 || dxgiDevice == 0)
        {
            return 0;
        }

        nint adapter = 0;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiDevice, 7))(dxgiDevice, &adapter) < 0 || adapter == 0)
            {
                return 0;
            }
            DxgiAdapterDesc desc = default;
            if (((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc*, int>)Slot(adapter, 8))(adapter, &desc) < 0)
            {
                return 0;
            }
            return ((long)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
        }
        finally
        {
            Release(adapter);
            Release(dxgiDevice);
        }
    }

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        uint bindFlags = kind switch
        {
            PreviewBufferKind.Vertex => BindVertexBuffer,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => BindIndexBuffer,
            PreviewBufferKind.Constant => BindConstantBuffer,
            PreviewBufferKind.StructuredShaderResource => BindShaderResource,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        bool structured = kind == PreviewBufferKind.StructuredShaderResource;
        if (structured && (structureStride <= 0 || initialData.Length % structureStride != 0))
        {
            throw new InvalidDataException("Structured buffer requires a positive stride dividing the initial data length.");
        }
        bool dynamicBuffer = mutable && kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource;
        var desc = new BufferDesc
        {
            ByteWidth = checked((uint)initialData.Length),
            Usage = dynamicBuffer ? 2u : (mutable ? 0u : 1u),
            BindFlags = bindFlags,
            CpuAccess = dynamicBuffer ? 0x10000u : 0u,
            StructureStride = structured ? (uint)structureStride : 0u,
            MiscFlags = structured ? 0x40u : 0u
        };
        nint buffer;
        fixed (byte* data = initialData)
        {
            var initial = new SubresourceData { Data = data };
            buffer = CreateRawBuffer(desc, &initial);
        }
        nint shaderView = structured ? CreateStructuredView(buffer, (uint)(initialData.Length / structureStride)) : 0;
        int id = _buffers.Add(new BufferResource(buffer, shaderView, initialData.Length, dynamicBuffer, kind));
        TrackGpuMemory(initialData.Length);
        return new GpuBufferHandle(id);
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize) =>
        CreateConstantBuffer(byteSize, dynamicWrite: false);

    internal GpuBufferHandle CreateConstantBuffer(int byteSize, bool dynamicWrite)
    {
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Constant buffer byte size must be positive.");
        }
        int aligned = checked((byteSize + 255) & ~255);
        var desc = new BufferDesc
        {
            ByteWidth = checked((uint)aligned),
            Usage = dynamicWrite ? 2u : 0u,
            BindFlags = BindConstantBuffer,
            CpuAccess = dynamicWrite ? 0x10000u : 0u,
            StructureStride = 0u,
            MiscFlags = 0u
        };
        nint buffer = CreateRawBuffer(desc);
        int id = _buffers.Add(new BufferResource(buffer, 0, aligned, dynamicWrite, PreviewBufferKind.Constant));
        TrackGpuMemory(aligned);
        return new GpuBufferHandle(id);
    }

    internal bool IsBufferDynamic(GpuBufferHandle handle) =>
        _buffers.TryGet(handle.Id, out var resource) && resource.IsDynamic;

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = GetBuffer(buffer);
        if (!resource.IsDynamic)
        {
            throw new InvalidOperationException("MapDynamicBuffer requires a mutable constant or structured dynamic buffer.");
        }
        bool allowNoOverwrite = noOverwrite && (resource.Kind == PreviewBufferKind.Constant
            ? Capabilities.SupportsMapNoOverwriteCb
            : _supportsMapNoOverwriteSrv);
        uint mapType = allowNoOverwrite ? 5u /* D3D11_MAP_WRITE_NO_OVERWRITE */ : 4u /* D3D11_MAP_WRITE_DISCARD */;
        MappedResource mapped = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, resource.Buffer, 0, mapType, 0, &mapped);
        Check(hr, "map a dynamic buffer");
        if (mapped.Data == null)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
            throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping a dynamic buffer.");
        }
        if (mapType == 4u && resource.Kind == PreviewBufferKind.Constant)
        {
            for (int i = 0; i < _boundCbs.Length; i++)
            {
                if (_boundCbs[i].Buffer == resource.Buffer)
                {
                    _boundCbs[i] = default;
                }
            }
        }
        return (nint)mapped.Data;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = GetBuffer(buffer);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        ActiveProfiler?.RecordUpload(data.Length);
        var resource = GetBuffer(buffer);
        if (resource.IsDynamic)
        {
            if (data.Length > resource.ByteWidth)
            {
                throw new ArgumentException($"Update data ({data.Length} bytes) exceeds the dynamic buffer size ({resource.ByteWidth} bytes).", nameof(data));
            }
            if (data.IsEmpty && resource.Kind != PreviewBufferKind.Constant)
            {
                return;
            }
            MappedResource mapped = default;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
                _context, resource.Buffer, 0, 4u /* D3D11_MAP_WRITE_DISCARD */, 0, &mapped);
            Check(hr, "map a dynamic buffer");
            try
            {
                if (mapped.Data == null)
                {
                    throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping a dynamic buffer.");
                }
                if (!data.IsEmpty)
                {
                    fixed (byte* bytes = data)
                    {
                        Buffer.MemoryCopy(bytes, mapped.Data, resource.ByteWidth, data.Length);
                    }
                }
                if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.ByteWidth)
                {
                    Unsafe.InitBlockUnaligned((byte*)mapped.Data + data.Length, 0, (uint)(resource.ByteWidth - data.Length));
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
            }
            return;
        }
        if (data.IsEmpty)
        {
            return;
        }
        if (data.Length > resource.ByteWidth)
        {
            throw new ArgumentException($"Update data ({data.Length} bytes) exceeds the buffer size ({resource.ByteWidth} bytes).", nameof(data));
        }
        fixed (byte* bytes = data)
        {
            if (data.Length == resource.ByteWidth || resource.Kind == PreviewBufferKind.Constant)
            {
                UpdateResource(resource.Buffer, bytes, 0);
            }
            else
            {
                var box = new D3D11Box
                {
                    Left = 0u,
                    Top = 0u,
                    Front = 0u,
                    Right = checked((uint)data.Length),
                    Bottom = 1u,
                    Back = 1u
                };
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, D3D11Box*, void*, uint, uint, void>)Slot(_context, 48))(
                    _context, resource.Buffer, 0u, &box, bytes, 0u, 0u);
            }
        }
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        uint count = checked((uint)elementCount);
        uint stride = checked((uint)elementStride);
        long byteWidth = checked((long)count * stride);
        nint buffer = CreateWritableBuffer(count, stride);
        nint srv = CreateStructuredView(buffer, count);
        nint uav = CreateUnorderedBufferView(buffer, count, flags: 0);
        int id = _computeBuffers.Add(new ComputeBufferResource(buffer, srv, uav, checked((int)byteWidth)));
        TrackGpuMemory(byteWidth);
        return new GpuComputeBufferHandle(id);
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (handle.IsValid && _computeBuffers.Remove(handle.Id, out var resource))
        {
            if (resource.ShaderView != 0)
            {
                ClearBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                ClearBoundCsUavByView(resource.UnorderedView);
            }
            ReleaseTracked(resource.UnorderedView);
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.Buffer);
            UntrackGpuMemory(resource.ByteWidth);
        }
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        uint count = checked((uint)capacity);
        uint stride = checked((uint)elementStride);
        long byteWidth = checked((long)count * stride + 16L);
        nint points = CreateWritableBuffer(count, stride);
        uint* args = stackalloc uint[] { 0, 1, 0, 0 };
        var initial = new SubresourceData { Data = args };
        nint indirect = CreateRawBuffer(new BufferDesc { ByteWidth = 16, MiscFlags = MiscDrawIndirectArgs }, &initial);
        nint srv = CreateStructuredView(points, count);
        nint appendView = CreateUnorderedBufferView(points, count, flags: 2 /* D3D11_BUFFER_UAV_FLAG_APPEND */);
        int id = _appendBuffers.Add(new AppendBufferResource(points, srv, appendView, indirect, byteWidth));
        TrackGpuMemory(byteWidth);
        return new GpuAppendBufferHandle(id);
    }

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (handle.IsValid && _appendBuffers.Remove(handle.Id, out var resource))
        {
            if (resource.ShaderView != 0)
            {
                ClearBoundSrvByView(resource.ShaderView);
            }
            if (resource.AppendView != 0)
            {
                ClearBoundCsUavByView(resource.AppendView);
            }
            if (_hasBoundOmAppendUav && _boundOmAppendResource == resource.Buffer)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                    _context, 0, null, 0, 0, 0, null, null);
                _shadowStats.OmSetRenderTargetsCalls++;
                ClearBoundOmTargetShadow();
            }
            ReleaseTracked(resource.AppendView);
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.DrawArguments);
            ReleaseTracked(resource.Buffer);
            UntrackGpuMemory(resource.ByteWidth);
        }
    }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        if (drawCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(drawCount), "Indirect draw count must be positive.");
        }
        uint uintCount = checked((uint)drawCount * 5u);
        uint byteWidth = checked(uintCount * 4u);
        nint buffer = CreateRawBuffer(new BufferDesc
        {
            ByteWidth = byteWidth,
            Usage = 0u, // D3D11_USAGE_DEFAULT
            BindFlags = BindShaderResource | BindUnorderedAccess,
            CpuAccess = 0u,
            MiscFlags = MiscDrawIndirectArgs,
            StructureStride = 0u
        });
        var srvDesc = new ShaderViewDesc { Format = DxgiR32Uint, Dimension = 1, MostDetailedMip = 0, MipLevels = uintCount };
        nint srv = CreateView(7, buffer, "create an indirect arguments shader resource view", &srvDesc);
        var uavDesc = new BufferUavDesc { Format = DxgiR32Uint, Dimension = 1, First = 0, Count = uintCount, Flags = 0 };
        nint uav = CreateView(8, buffer, "create an indirect arguments unordered access view", &uavDesc);
        int id = _indirectBuffers.Add(new IndirectBufferResource(buffer, srv, uav, checked((int)byteWidth)));
        _liveIndirectBufferCount++;
        TrackGpuMemory(byteWidth);
        return new GpuIndirectBufferHandle(id);
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        UpdateIndirectArgumentsBufferCore(argsBuffer, dstByteOffset: 0, data);

    internal void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data)
    {
        if (commandOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commandOffset), "Indirect command offset must be non-negative.");
        }
        UpdateIndirectArgumentsBufferCore(argsBuffer, checked(commandOffset * 5 * sizeof(uint)), data);
    }

    private void UpdateIndirectArgumentsBufferCore(GpuIndirectBufferHandle argsBuffer, int dstByteOffset, ReadOnlySpan<uint> data)
    {
        int byteCount = checked(data.Length * sizeof(uint));
        ActiveProfiler?.RecordUpload(byteCount);
        if (data.IsEmpty)
        {
            return;
        }
        var resource = GetIndirectBuffer(argsBuffer);
        if (dstByteOffset < 0 || dstByteOffset + byteCount > resource.ByteWidth)
        {
            throw new ArgumentException($"Indirect argument update ([{dstByteOffset}, {dstByteOffset + byteCount})) exceeds buffer size ({resource.ByteWidth} bytes).", nameof(data));
        }

        EnsureIndirectUploadBuffer(byteCount);
        int alignedOffset = (_indirectUploadOffset + 15) & ~15;
        bool noOverwrite = alignedOffset > 0 && alignedOffset + byteCount <= _indirectUploadCapacity;
        int srcOffset = noOverwrite ? alignedOffset : 0;
        uint mapType = noOverwrite ? 5u /* D3D11_MAP_WRITE_NO_OVERWRITE */ : 4u /* D3D11_MAP_WRITE_DISCARD */;

        MappedResource mapped = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, _indirectUploadBuffer, 0, mapType, 0, &mapped);
        Check(hr, "map the indirect arguments upload buffer");
        try
        {
            if (mapped.Data == null)
            {
                throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping the indirect arguments upload buffer.");
            }
            fixed (uint* srcPtr = data)
            {
                Buffer.MemoryCopy(srcPtr, (byte*)mapped.Data + srcOffset, byteCount, byteCount);
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, _indirectUploadBuffer, 0);
        }

        var srcBox = new D3D11Box
        {
            Left = checked((uint)srcOffset),
            Top = 0u,
            Front = 0u,
            Right = checked((uint)(srcOffset + byteCount)),
            Bottom = 1u,
            Back = 1u
        };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
            _context, resource.Buffer, 0u, checked((uint)dstByteOffset), 0u, 0u, _indirectUploadBuffer, 0u, &srcBox);
        _indirectUploadOffset = srcOffset + byteCount;
        _shadowStats.IndirectStagingCopies++;
    }

    private void EnsureIndirectUploadBuffer(int minByteCount)
    {
        if (_indirectUploadBuffer != 0 && minByteCount <= _indirectUploadCapacity)
        {
            return;
        }
        long desired = Math.Max(64L * 1024L, Math.Max((long)minByteCount * 4L, (long)_indirectUploadCapacity * 2L));
        int newCapacity = checked((int)((desired + 4095L) & ~4095L));
        ReleaseIndirectUploadBuffer();
        _indirectUploadBuffer = CreateRawBuffer(new BufferDesc
        {
            ByteWidth = checked((uint)newCapacity),
            Usage = 2u, // D3D11_USAGE_DYNAMIC (supports MAP_WRITE_NO_OVERWRITE + CopySubresourceRegion source)
            BindFlags = BindVertexBuffer,
            CpuAccess = 0x10000u, // D3D11_CPU_ACCESS_WRITE
            MiscFlags = 0u,
            StructureStride = 0u
        });
        _indirectUploadCapacity = newCapacity;
        _indirectUploadOffset = 0;
        TrackGpuMemory(newCapacity);
    }

    private void ReleaseIndirectUploadBuffer()
    {
        if (_indirectUploadBuffer != 0)
        {
            ReleaseTracked(_indirectUploadBuffer);
            UntrackGpuMemory(_indirectUploadCapacity);
            _indirectUploadBuffer = 0;
            _indirectUploadCapacity = 0;
            _indirectUploadOffset = 0;
        }
    }

    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
    {
        if (handle.IsValid && _indirectBuffers.Remove(handle.Id, out var resource))
        {
            if (resource.ShaderView != 0)
            {
                ClearBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                ClearBoundCsUavByView(resource.UnorderedView);
            }
            ReleaseTracked(resource.UnorderedView);
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.Buffer);
            UntrackGpuMemory(resource.ByteWidth);
            if (--_liveIndirectBufferCount <= 0)
            {
                _liveIndirectBufferCount = 0;
                ReleaseIndirectUploadBuffer();
            }
        }
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        bool depth32Stencil8 = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil;
        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        int dxgiFormat = depth32Stencil8 ? DxgiR32G8X24Typeless : ToDxgiFormat(effectiveFormat, desc.Srgb);
        bool generateMips = desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && desc.ArraySize == 1
            && !desc.SharedKeyedMutex
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1)
            && (desc.Usage & PreviewTextureUsage.ShaderResource) != 0
            && (desc.Usage & (PreviewTextureUsage.DepthStencil | PreviewTextureUsage.UnorderedAccess)) == 0
            && effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm
                or PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.Rgba32Float;
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint bindFlags = 0;
        if ((desc.Usage & PreviewTextureUsage.ShaderResource) != 0) bindFlags |= BindShaderResource;
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 || generateMips) bindFlags |= BindRenderTarget;
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0) bindFlags |= BindDepthStencil;
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0) bindFlags |= BindUnorderedAccess;

        bool canBeImmutable = !generateMips && !desc.Mutable && !desc.SharedKeyedMutex && !initialData.IsEmpty &&
            (desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil |
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopyDestination)) == 0;
        uint usage = canBeImmutable ? 1u : 0u;
        bool cube = desc.Dimension == ShaderPreviewTextureDimension.Cube;
        bool cubeArray = desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray;
        if (cubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }
        bool isCubeResource = cube || cubeArray;

        nint image;
        bool hasKeyedMutex = false;
        if (!generateMips && !initialData.IsEmpty && !subresources.IsEmpty)
        {
            var levels = stackalloc SubresourceData[subresources.Length];
            fixed (byte* data = initialData)
            {
                for (int i = 0; i < subresources.Length; i++)
                {
                    var sub = subresources[i];
                    levels[i] = new SubresourceData
                    {
                        Data = data + sub.Offset,
                        RowPitch = checked((uint)sub.RowPitch),
                        SlicePitch = checked((uint)sub.SlicePitch)
                    };
                }
                image = CreateRawTexture(effectiveDesc, dxgiFormat, usage, bindFlags, isCubeResource, generateMips: false, levels, out hasKeyedMutex);
            }
        }
        else
        {
            image = CreateRawTexture(effectiveDesc, dxgiFormat, usage, bindFlags, isCubeResource, generateMips, null, out hasKeyedMutex);
        }

        nint sharedHandle = 0;
        nint keyedMutex = 0;
        if (desc.SharedKeyedMutex && desc.Dimension != ShaderPreviewTextureDimension.Texture3D)
        {
            sharedHandle = QuerySharedHandle(image);
            if (hasKeyedMutex)
            {
                keyedMutex = QueryKeyedMutex(image);
            }
        }

        nint shaderView = 0;
        if ((desc.Usage & PreviewTextureUsage.ShaderResource) != 0)
        {
            if (desc.Format == PreviewTextureFormat.Depth32Float)
            {
                int viewFormat = depth32Stencil8 ? DxgiR32FloatX8X24Typeless : DxgiR32Float;
                shaderView = desc.Dimension == ShaderPreviewTextureDimension.Texture2DArray && desc.SampleCount == 1
                    ? CreateTexture2DArrayView(image, viewFormat, effectiveDesc.MipLevels, desc.ArraySize)
                    : CreateDepthShaderView(image, viewFormat, desc.SampleCount);
            }
            else if (cube)
            {
                shaderView = CreateCubeView(image, dxgiFormat, effectiveDesc.MipLevels);
            }
            else if (cubeArray)
            {
                shaderView = CreateCubeArrayView(image, dxgiFormat, effectiveDesc.MipLevels, desc.ArraySize / 6);
            }
            else if (desc.Dimension == ShaderPreviewTextureDimension.Texture2DArray)
            {
                shaderView = CreateTexture2DArrayView(image, dxgiFormat, effectiveDesc.MipLevels, desc.ArraySize);
            }
            else
            {
                shaderView = CreateShaderView(image);
            }
        }

        if (generateMips && !initialData.IsEmpty)
        {
            ReadOnlySpan<byte> mip0Data;
            uint mip0RowPitch;
            if (!subresources.IsEmpty)
            {
                var sub0 = subresources[0];
                mip0Data = initialData.Slice(sub0.Offset, sub0.Length);
                mip0RowPitch = checked((uint)sub0.RowPitch);
            }
            else
            {
                mip0Data = initialData;
                mip0RowPitch = checked((uint)(desc.Width * PreviewTextureFormatInfo.GetBytesPerBlock(effectiveFormat)));
            }
            fixed (byte* mip0Ptr = mip0Data)
            {
                UpdateResource(image, mip0Ptr, mip0RowPitch, subresource: 0);
            }
            GenerateMipsRaw(shaderView);
        }

        nint renderView = (desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ? CreateRenderView(image) : 0;
        nint depthView = 0;
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0)
        {
            depthView = depth32Stencil8
                ? CreateDepth32Stencil8View(image, checked((uint)desc.SampleCount))
                : desc.Format == PreviewTextureFormat.Depth32Float
                    ? CreateDepth32View(image, checked((uint)desc.SampleCount))
                    : CreateDepthView(image);
        }
        nint unorderedView = (desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? CreateUnorderedTextureView(image) : 0;

        long estimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc);
        int id = _textures.Add(new TextureResource(image, shaderView, renderView, depthView, unorderedView, effectiveDesc, dxgiFormat, sharedHandle, keyedMutex, estimatedBytes));
        _textureBytes += estimatedBytes;
        TrackGpuMemory(estimatedBytes);
        return new GpuTextureHandle(id);
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var resource = GetTexture(texture);
        if (!resource.Desc.GenerateMips || resource.Desc.MipLevels <= 1 || resource.ShaderView == 0 || resource.RenderView == 0)
            throw new InvalidOperationException("The Direct3D render target has no mip chain.");
        GenerateMipsRaw(resource.ShaderView);
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        var resource = GetTexture(texture);
        uint subresource = checked((uint)(mipLevel + arraySlice * resource.Desc.MipLevels));
        fixed (byte* bytes = pixels)
        {
            UpdateResource(resource.Image, bytes, checked((uint)rowPitch), subresource);
        }
        if (mipLevel == 0 && resource.Desc.GenerateMips && resource.ShaderView != 0 && resource.Desc.MipLevels > 1)
        {
            GenerateMipsRaw(resource.ShaderView);
        }
    }

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint addressU = MapAddressMode(desc.EffectiveWrapU, desc.BorderZero);
        uint addressV = MapAddressMode(desc.EffectiveWrapV, desc.BorderZero);
        uint addressW = MapAddressMode(desc.EffectiveWrapW, desc.BorderZero);
        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1;
        uint filter = useAniso ? 0x55u : desc.FilterMode switch
        {
            0 => 0u,
            1 => 0x14u,
            2 => 0x15u,
            _ => throw new InvalidDataException("Invalid filter mode.")
        };
        var samplerDesc = new SamplerDesc
        {
            Filter = desc.Comparison ? filter | 0x80u : filter,
            AddressU = addressU,
            AddressV = addressV,
            AddressW = addressW,
            MaxAnisotropy = useAniso ? (uint)Math.Clamp(desc.Anisotropy, 1, 16) : 1u,
            LodBias = desc.MipBias,
            Comparison = desc.Comparison ? MapComparisonFunc(desc.ComparisonFunc) : (uint)ShaderPreviewDepth.Always,
            MaxLod = float.MaxValue
        };
        samplerDesc.BorderColor[0] = 0f;
        samplerDesc.BorderColor[1] = 0f;
        samplerDesc.BorderColor[2] = 0f;
        samplerDesc.BorderColor[3] = 0f;
        nint sampler = CreateSamplerState(samplerDesc);
        int id = _samplers.Add(sampler);
        return new GpuSamplerHandle(id);
    }

    private static uint MapAddressMode(int wrapMode, bool borderZero) => borderZero
        ? 4u // D3D11_TEXTURE_ADDRESS_BORDER
        : wrapMode switch
        {
            0 => 1u, // D3D11_TEXTURE_ADDRESS_WRAP
            1 => 3u, // D3D11_TEXTURE_ADDRESS_CLAMP
            2 => 2u, // D3D11_TEXTURE_ADDRESS_MIRROR
            3 => 5u, // D3D11_TEXTURE_ADDRESS_MIRROR_ONCE
            _ => throw new InvalidDataException($"Invalid wrap mode {wrapMode}.")
        };

    private static uint MapComparisonFunc(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => 1u,
        ShaderPreviewDepth.Less => 2u,
        ShaderPreviewDepth.Equal => 3u,
        ShaderPreviewDepth.LEqual => 4u,
        ShaderPreviewDepth.Greater => 5u,
        ShaderPreviewDepth.NotEqual => 6u,
        ShaderPreviewDepth.GEqual => 7u,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => 8u,
        _ => 4u
    };

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        var attributes = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
        nint layout = GetOrCreateInputLayout(desc.Vertex.Bytecode, attributes);
        nint vertex = GetOrCreateShader(desc.Vertex.Bytecode, ShaderPreviewProgramKind.Vertex);
        nint pixel = desc.Fragment != null ? GetOrCreateShader(desc.Fragment.Bytecode, ShaderPreviewProgramKind.Pixel) : 0;
        nint geometry = desc.Geometry != null ? GetOrCreateShader(desc.Geometry.Bytecode, ShaderPreviewProgramKind.Geometry) : 0;
        nint hull = desc.Hull != null ? GetOrCreateShader(desc.Hull.Bytecode, ShaderPreviewProgramKind.Hull) : 0;
        nint domain = desc.Domain != null ? GetOrCreateShader(desc.Domain.Bytecode, ShaderPreviewProgramKind.Domain) : 0;
        nint blend = desc.DepthOnly ? 0 : CreateBlend(desc.State, desc.ColorTargetBlends);
        nint depth = CreateDepth(desc.State);
        nint rasterizer = CreateRasterizerState(new RasterizerDesc
        {
            FillMode = 3,
            CullMode = (int)desc.State.Cull,
            FrontCounterClockwise = desc.FrontCounterClockwise ? 1 : 0,
            DepthClipEnable = desc.State.ZClip ? 1 : 0,
            DepthBias = desc.State.OffsetUnits,
            SlopeScaledDepthBias = desc.State.OffsetFactor,
            MultisampleEnable = desc.Multisampled ? 1 : 0
        });

        int id = _graphicsPipelines.Add(new GraphicsPipelineResource(layout, vertex, pixel, geometry, hull, domain, blend, depth, rasterizer));
        return new GpuGraphicsPipelineHandle(id);
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        nint shader = GetOrCreateShader(desc.Kernel.Stage.Bytecode, ShaderPreviewProgramKind.Compute);
        int id = _computePipelines.Add(shader);
        return new GpuComputePipelineHandle(id);
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (handle.IsValid && _computePipelines.Remove(handle.Id, out nint shader))
        {
            if (shader != 0 && _boundCompute == shader && IsLastCachedShaderReference(shader))
            {
                _boundCompute = 0;
            }
            ReleaseCachedShader(shader);
        }
    }

    public void ClearBindings()
    {
        // Targeted hazard unbinding instead of ID3D11DeviceContext::ClearState():
        // unbind active OM render targets/depth/append-UAV and active CS UAVs ONLY,
        // preserving bound shaders, input layout, blend/depth/rasterizer states, samplers,
        // CBs, VBs/IB, and unrelated SRVs in both the runtime and our shadow cache.
        if (_hasBoundOmAppendUav)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 0, null, 0, 0, 0, null, null);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
        }
        else if (!_hasBoundTargets || _boundRtvCount > 0 || _boundDepth != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                _context, 0, null, 0);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
        }

        if (_boundCsUavMask != 0)
        {
            int minSlot = BitOperations.TrailingZeroCount(_boundCsUavMask);
            int maxSlot = 63 - BitOperations.LeadingZeroCount(_boundCsUavMask);
            int count = maxSlot - minSlot + 1;
            nint* nulls = stackalloc nint[count];
            new Span<nint>(nulls, count).Clear();
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                _context, (uint)minSlot, (uint)count, nulls, null);
            for (int i = minSlot; i <= maxSlot; i++)
            {
                _boundCsUavs[i] = 0;
                _boundCsUavResources[i] = 0;
                _boundCsUavMips[i] = -1;
            }
            _boundCsUavMask = 0;
        }
    }

    internal void ResetDeviceBindingsFull()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 110))(_context);
        ResetShadowState();
    }

    private void ClearBoundOmTargetShadow()
    {
        _hasBoundTargets = true;
        _hasBoundOmAppendUav = false;
        _boundOmAppendResource = 0;
        _boundRtvCount = 0;
        Array.Clear(_boundRtvs);
        Array.Clear(_boundRtvResources);
        Array.Fill(_boundRtvMips, -1);
        _boundDepth = 0;
        _boundDepthResource = 0;
        _boundDepthMip = -1;
    }

    private void ResetShadowState()
    {
        _hasBoundTargets = false;
        _hasBoundOmAppendUav = false;
        _boundOmAppendResource = 0;
        _boundRtvCount = 0;
        Array.Clear(_boundRtvs);
        Array.Clear(_boundRtvResources);
        Array.Fill(_boundRtvMips, -1);
        _boundDepth = 0;
        _boundDepthResource = 0;
        _boundDepthMip = -1;
        _hasBoundViewport = false;
        _boundGraphicsPipelineId = 0;
        _boundBlend = 0;
        _hasBoundBlend = false;
        _boundDepthState = 0;
        _hasBoundDepthState = false;
        _boundStencilRef = 0;
        _boundRasterizer = 0;
        _boundInputLayout = 0;
        _boundVs = 0;
        _boundPs = 0;
        _boundHull = 0;
        _boundDomain = 0;
        _boundGeometry = 0;
        _boundCompute = 0;
        _boundTopology = 0;
        Array.Clear(_boundVbIds);
        Array.Clear(_boundVbStrides);
        Array.Clear(_boundVbOffsets);
        _boundIbId = 0;
        _boundIbOffset = 0;
        _boundIbFormat = 0;
        Array.Clear(_boundCbs);
        Array.Clear(_boundSrvs);
        Array.Clear(_boundSrvStageMask);
        Array.Clear(_boundCsUavs);
        Array.Clear(_boundCsUavResources);
        Array.Fill(_boundCsUavMips, -1);
        _boundCsUavMask = 0;
        Array.Clear(_boundSamplers);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SubresourcesConflict(int mipA, int mipB) =>
        mipA < 0 || mipB < 0 || mipA == mipB;

    private void ClearConflictingSrvs(nint resource, int targetMip, bool alsoUnbindRuntime)
    {
        if (resource == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            uint mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int idx = stageBase + slot;
                ref var bound = ref _boundSrvs[idx];
                if (bound.Resource == resource && SubresourcesConflict(bound.MipLevel, targetMip))
                {
                    bound = default;
                    _boundSrvStageMask[stage] &= ~(1u << slot);
                    if (alsoUnbindRuntime)
                    {
                        Bind(0, slot, GetShaderResourceMethodSlot((ShaderPreviewProgramKind)stage));
                    }
                }
            }
        }
    }

    private void UnbindConflictingWriteOutputsForSrv(nint resource, int srvMip)
    {
        if (resource == 0)
        {
            return;
        }
        if (_boundCsUavMask != 0)
        {
            ulong uavMask = _boundCsUavMask;
            while (uavMask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(uavMask);
                uavMask &= uavMask - 1;
                if (_boundCsUavResources[slot] == resource && SubresourcesConflict(_boundCsUavMips[slot], srvMip))
                {
                    nint nullUav = 0;
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                        _context, (uint)slot, 1, &nullUav, null);
                    _boundCsUavs[slot] = 0;
                    _boundCsUavResources[slot] = 0;
                    _boundCsUavMips[slot] = -1;
                    _boundCsUavMask &= ~(1UL << slot);
                }
            }
        }
        if (_hasBoundOmAppendUav && _boundOmAppendResource == resource)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 0, null, 0, 0, 0, null, null);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
            return;
        }
        if (_hasBoundTargets)
        {
            bool conflict = _boundDepthResource == resource && SubresourcesConflict(_boundDepthMip, srvMip);
            if (!conflict)
            {
                for (int i = 0; i < _boundRtvCount; i++)
                {
                    if (_boundRtvResources[i] == resource && SubresourcesConflict(_boundRtvMips[i], srvMip))
                    {
                        conflict = true;
                        break;
                    }
                }
            }
            if (conflict)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                    _context, 0, null, 0);
                _shadowStats.OmSetRenderTargetsCalls++;
                ClearBoundOmTargetShadow();
            }
        }
    }

    private void ClearBoundSrvByView(nint view)
    {
        if (view == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            uint mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int idx = stageBase + slot;
                if (_boundSrvs[idx].View == view)
                {
                    _boundSrvs[idx] = default;
                    _boundSrvStageMask[stage] &= ~(1u << slot);
                }
            }
        }
    }

    private void ClearBoundCsUavByView(nint view)
    {
        if (view == 0 || _boundCsUavMask == 0)
        {
            return;
        }
        ulong mask = _boundCsUavMask;
        while (mask != 0)
        {
            int slot = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            if (_boundCsUavs[slot] == view)
            {
                _boundCsUavs[slot] = 0;
                _boundCsUavResources[slot] = 0;
                _boundCsUavMips[slot] = -1;
                _boundCsUavMask &= ~(1UL << slot);
            }
        }
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        nint surface = GetTexture(colorTarget).RenderView;
        nint depth = GetTexture(depthTarget).DepthView;
        ClearColorRaw(surface, new NumericsVector4(background, background, background, 1f));
        ClearDepthRaw(depth, depthValue, clearStencil: true);
        if (showBackgroundPattern)
        {
            ClearBackgroundTiles(surface, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColorRaw(GetTexture(colorTarget).RenderView, color);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColorRaw(GetRenderTargetView(GetTexture(colorTarget), arraySlice, mipLevel), color);

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) =>
        ClearDepthRaw(GetTexture(depthTarget).DepthView, value, clearStencil);

    public void ClearComputeOutput(GpuComputeBufferHandle buffer) =>
        ClearComputeOutputRaw(GetComputeBuffer(buffer).UnorderedView);

    public void ClearComputeOutput(GpuTextureHandle texture) =>
        ClearComputeOutputRaw(GetTexture(texture).UnorderedView);

    public nint GetTextureSharedHandle(GpuTextureHandle handle) =>
        handle.IsValid && _textures.TryGet(handle.Id, out var resource) ? resource.SharedHandle : 0;

    internal bool HasKeyedMutex(GpuTextureHandle handle) =>
        handle.IsValid && _textures.TryGet(handle.Id, out var resource) && resource.KeyedMutex != 0;

    internal bool TryAcquireKeyedMutex(GpuTextureHandle handle, uint timeoutMs, out bool timedOut)
    {
        timedOut = false;
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource))
        {
            return false;
        }
        if (resource.KeyedMutex == 0)
        {
            return true;
        }
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(resource.KeyedMutex, 8))(
            resource.KeyedMutex, 0UL, timeoutMs);
        if (hr == 0)
        {
            return true;
        }
        timedOut = hr == 0x102; // WAIT_TIMEOUT
        return false;
    }

    public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100)
    {
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource) || resource.KeyedMutex == 0)
        {
            return true;
        }
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(resource.KeyedMutex, 8))(
            resource.KeyedMutex, 0UL, timeoutMs);
        return hr == 0;
    }

    public void ReleaseSharedTexture(GpuTextureHandle handle)
    {
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource) || resource.KeyedMutex == 0)
        {
            return;
        }
        _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(resource.KeyedMutex, 9))(resource.KeyedMutex, 0UL);
    }

    public void Flush()
    {
        if (!_disposed && _context != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 111))(_context);
        }
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        var pipeline = GetGraphicsPipeline(pass.Pipeline);
        Span<GpuTextureHandle> colorTargets = stackalloc GpuTextureHandle[8];
        int colorCount = pass.CopyColorTargets(colorTargets);
        nint* outputs = stackalloc nint[8];
        nint* outputResources = stackalloc nint[8];
        int* outputMips = stackalloc int[8];
        for (int i = 0; i < colorCount; i++)
        {
            var tex = GetTexture(colorTargets[i]);
            bool useSubView = i == 0 && (pass.RenderTargetArraySlice >= 0 || pass.RenderTargetMipSlice > 0);
            outputs[i] = useSubView
                ? GetRenderTargetView(tex, pass.RenderTargetArraySlice, pass.RenderTargetMipSlice)
                : tex.RenderView;
            outputResources[i] = tex.Image;
            outputMips[i] = useSubView ? pass.RenderTargetMipSlice : (tex.Desc.MipLevels <= 1 ? 0 : -1);
        }
        nint surface = colorCount > 0 ? outputs[0] : 0;
        TextureResource? depthTex = pass.DepthTarget.IsValid ? GetTexture(pass.DepthTarget) : null;
        nint depth = depthTex != null ? depthTex.DepthView : 0;
        nint depthResource = depthTex != null ? depthTex.Image : 0;
        int depthMip = depthTex != null && depthTex.Desc.MipLevels <= 1 ? 0 : -1;

        if (pass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(pass.AppendTarget);
            nint appendView = append.AppendView;
            uint resetCount = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 1, &surface, depth, 1, 1, &appendView, &resetCount);
            _shadowStats.OmSetRenderTargetsCalls++;
            _hasBoundTargets = false;
            _hasBoundOmAppendUav = true;
            _boundOmAppendResource = append.Buffer;
            _boundRtvCount = colorCount > 0 ? 1 : 0;
            Array.Clear(_boundRtvs);
            Array.Clear(_boundRtvResources);
            Array.Fill(_boundRtvMips, -1);
            if (colorCount > 0)
            {
                _boundRtvs[0] = outputs[0];
                _boundRtvResources[0] = outputResources[0];
                _boundRtvMips[0] = outputMips[0];
                ClearConflictingSrvs(outputResources[0], outputMips[0], alsoUnbindRuntime: false);
            }
            _boundDepth = depth;
            _boundDepthResource = depthResource;
            _boundDepthMip = depthMip;
            if (depthResource != 0)
            {
                ClearConflictingSrvs(depthResource, depthMip, alsoUnbindRuntime: false);
            }
            ClearConflictingSrvs(append.Buffer, -1, alsoUnbindRuntime: false);
        }
        else
        {
            bool targetsMatch = _hasBoundTargets && !_hasBoundOmAppendUav && _boundRtvCount == colorCount && _boundDepth == depth;
            if (targetsMatch)
            {
                for (int i = 0; i < colorCount; i++)
                {
                    if (_boundRtvs[i] != outputs[i])
                    {
                        targetsMatch = false;
                        break;
                    }
                }
            }
            if (!targetsMatch)
            {
                uint outputCount = checked((uint)colorCount);
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                    _context, outputCount, outputCount == 0 ? null : outputs, depth);
                _shadowStats.OmSetRenderTargetsCalls++;
                _hasBoundTargets = true;
                _hasBoundOmAppendUav = false;
                _boundOmAppendResource = 0;
                _boundRtvCount = colorCount;
                for (int i = 0; i < colorCount; i++)
                {
                    _boundRtvs[i] = outputs[i];
                    _boundRtvResources[i] = outputResources[i];
                    _boundRtvMips[i] = outputMips[i];
                    // D3D11 runtime silently unbinds only SRVs overlapping the newly bound RTVs/DSV.
                    ClearConflictingSrvs(outputResources[i], outputMips[i], alsoUnbindRuntime: false);
                }
                for (int i = colorCount; i < 8; i++)
                {
                    _boundRtvs[i] = 0;
                    _boundRtvResources[i] = 0;
                    _boundRtvMips[i] = -1;
                }
                _boundDepth = depth;
                _boundDepthResource = depthResource;
                _boundDepthMip = depthMip;
                if (depthResource != 0)
                {
                    ClearConflictingSrvs(depthResource, depthMip, alsoUnbindRuntime: false);
                }
            }
        }

        if (!_hasBoundViewport || _boundVpX != pass.ViewportX || _boundVpY != pass.ViewportY ||
            _boundVpW != pass.ViewportWidth || _boundVpH != pass.ViewportHeight)
        {
            var viewport = new Viewport
            {
                X = pass.ViewportX,
                Y = pass.ViewportY,
                Width = pass.ViewportWidth,
                Height = pass.ViewportHeight,
                MaxDepth = 1
            };
            ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)Slot(_context, 44))(_context, 1, &viewport);
            _shadowStats.RsSetViewportsCalls++;
            _hasBoundViewport = true;
            _boundVpX = pass.ViewportX;
            _boundVpY = pass.ViewportY;
            _boundVpW = pass.ViewportWidth;
            _boundVpH = pass.ViewportHeight;
        }

        if (pass.Pipeline.Id == _boundGraphicsPipelineId && _hasBoundBlend && _hasBoundDepthState && pass.StencilReference == _boundStencilRef)
        {
            return;
        }

        if (!_hasBoundBlend || pipeline.Blend != _boundBlend)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)Slot(_context, 35))(_context, pipeline.Blend, null, uint.MaxValue);
            _shadowStats.OmSetBlendStateCalls++;
            _boundBlend = pipeline.Blend;
            _hasBoundBlend = true;
        }
        if (!_hasBoundDepthState || pipeline.Depth != _boundDepthState || pass.StencilReference != _boundStencilRef)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 36))(_context, pipeline.Depth, pass.StencilReference);
            _shadowStats.OmSetDepthStencilStateCalls++;
            _boundDepthState = pipeline.Depth;
            _boundStencilRef = pass.StencilReference;
            _hasBoundDepthState = true;
        }
        if (pipeline.Rasterizer != _boundRasterizer)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 43))(_context, pipeline.Rasterizer);
            _shadowStats.RsSetStateCalls++;
            _boundRasterizer = pipeline.Rasterizer;
        }
        if (pipeline.Layout != _boundInputLayout)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 17))(_context, pipeline.Layout);
            _shadowStats.IaSetInputLayoutCalls++;
            _boundInputLayout = pipeline.Layout;
        }
        if (pipeline.Vertex != _boundVs)
        {
            SetShaderRaw(pipeline.Vertex, ShaderPreviewProgramKind.Vertex);
            _boundVs = pipeline.Vertex;
        }
        if (pipeline.Pixel != _boundPs)
        {
            SetShaderRaw(pipeline.Pixel, ShaderPreviewProgramKind.Pixel);
            _boundPs = pipeline.Pixel;
        }
        if (pipeline.Hull != _boundHull)
        {
            SetShaderRaw(pipeline.Hull, ShaderPreviewProgramKind.Hull);
            _boundHull = pipeline.Hull;
        }
        if (pipeline.Domain != _boundDomain)
        {
            SetShaderRaw(pipeline.Domain, ShaderPreviewProgramKind.Domain);
            _boundDomain = pipeline.Domain;
        }
        if (pipeline.Geometry != _boundGeometry)
        {
            SetShaderRaw(pipeline.Geometry, ShaderPreviewProgramKind.Geometry);
            _boundGeometry = pipeline.Geometry;
        }
        _boundGraphicsPipelineId = pass.Pipeline.Id;
    }

    private void BindIndexBufferInternal(GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        var resource = GetBuffer(indexBuffer);
        uint format = resource.Kind == PreviewBufferKind.Index16 ? (uint)DxgiR16Uint : (uint)DxgiR32Uint;
        uint byteOffset = checked((uint)indexByteOffset);
        if (_boundIbId != indexBuffer.Id || _boundIbOffset != byteOffset || _boundIbFormat != format)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, void>)Slot(_context, 19))(_context, resource.Buffer, format, byteOffset);
            _shadowStats.IaSetIndexBufferCalls++;
            _boundIbId = indexBuffer.Id;
            _boundIbOffset = byteOffset;
            _boundIbFormat = format;
        }
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        uint stride = checked((uint)vertexStride);
        if (_boundVbIds[0] != vertexBuffer.Id || _boundVbStrides[0] != stride || _boundVbOffsets[0] != 0u)
        {
            nint vertices = GetBuffer(vertexBuffer).Buffer;
            uint offset = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
                _context, 0, 1, &vertices, &stride, &offset);
            _shadowStats.IaSetVertexBuffersCalls++;
            _boundVbIds[0] = vertexBuffer.Id;
            _boundVbStrides[0] = stride;
            _boundVbOffsets[0] = 0u;
        }
        BindIndexBufferInternal(indexBuffer, indexByteOffset);
        SetTopology(topology);
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (streams.Length > MaxShadowVertexStreams)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"Direct3D 11 preview supports at most {MaxShadowVertexStreams} simultaneous vertex streams.");
        }

        if (streams.Length > 0)
        {
            bool changed = false;
            for (int i = 0; i < streams.Length; i++)
            {
                var stream = streams[i];
                uint stride = checked((uint)stream.Stride);
                uint offset = checked((uint)stream.Offset);
                if (_boundVbIds[i] != stream.Buffer.Id || _boundVbStrides[i] != stride || _boundVbOffsets[i] != offset)
                {
                    changed = true;
                    break;
                }
            }
            if (changed)
            {
                nint* bufs = stackalloc nint[streams.Length];
                uint* strides = stackalloc uint[streams.Length];
                uint* offsets = stackalloc uint[streams.Length];
                for (int i = 0; i < streams.Length; i++)
                {
                    var stream = streams[i];
                    bufs[i] = stream.Buffer.IsValid ? GetBuffer(stream.Buffer).Buffer : 0;
                    strides[i] = checked((uint)stream.Stride);
                    offsets[i] = checked((uint)stream.Offset);
                    _boundVbIds[i] = stream.Buffer.Id;
                    _boundVbStrides[i] = strides[i];
                    _boundVbOffsets[i] = offsets[i];
                }
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
                    _context, 0, (uint)streams.Length, bufs, strides, offsets);
                _shadowStats.IaSetVertexBuffersCalls++;
            }
        }

        if (indexBuffer.IsValid)
        {
            BindIndexBufferInternal(indexBuffer, indexByteOffset);
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology)
    {
        uint native = topology switch
        {
            PreviewPrimitiveTopology.TriangleList => TopologyTriangleList,
            PreviewPrimitiveTopology.TrianglePatchList => TopologyTrianglePatchList,
            PreviewPrimitiveTopology.PointList => TopologyPointList,
            _ => throw new ArgumentOutOfRangeException(nameof(topology))
        };
        if (_boundTopology != native)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(_context, 24))(_context, native);
            _shadowStats.IaSetTopologyCalls++;
            _boundTopology = native;
        }
    }

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (!_computePipelines.TryGet(pipeline.Id, out nint shader))
        {
            throw new InvalidOperationException("Invalid compute pipeline handle.");
        }
        if (shader != _boundCompute)
        {
            SetShaderRaw(shader, ShaderPreviewProgramKind.Compute);
            _boundCompute = shader;
        }
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        nint ptr = GetBuffer(buffer).Buffer;
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ConstantBufferSlots)
        {
            int cacheIndex = stageIndex * ConstantBufferSlots + slot;
            ref var cached = ref _boundCbs[cacheIndex];
            if (cached.Buffer == ptr && cached.FirstConstant == 0u && cached.NumConstants == 0u)
            {
                return;
            }
            cached = new BoundCbSlot(ptr, 0u, 0u);
        }
        Bind(ptr, slot, stage switch
        {
            ShaderPreviewProgramKind.Vertex => 7,
            ShaderPreviewProgramKind.Geometry => 22,
            ShaderPreviewProgramKind.Pixel => 16,
            ShaderPreviewProgramKind.Compute => 71,
            ShaderPreviewProgramKind.Hull => 62,
            ShaderPreviewProgramKind.Domain => 66,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        });
        _shadowStats.SetConstantBufferCalls++;
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        if (!Capabilities.SupportsConstantBufferRange || _context1 == 0)
        {
            if (byteOffset == 0)
            {
                SetConstantBuffer(stage, slot, buffer);
                return;
            }
            throw new NotSupportedException("This Direct3D 11 device does not support constant buffer offsetting.");
        }
        if ((byteOffset & 255) != 0)
        {
            throw new ArgumentException($"Direct3D 11.1 constant buffer offset ({byteOffset}) must be 256-byte aligned.", nameof(byteOffset));
        }

        var resource = GetBuffer(buffer);
        if (byteOffset >= resource.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset),
                $"Constant buffer offset ({byteOffset}) exceeds buffer size ({resource.ByteWidth}).");
        }
        int effectiveBytes = byteSize > 0 ? Math.Min(byteSize, resource.ByteWidth - byteOffset) : resource.ByteWidth - byteOffset;
        uint firstConstant = checked((uint)(byteOffset >> 4));
        uint numConstants = Math.Clamp(checked((uint)(((effectiveBytes + 255) & ~255) >> 4)), 16u, 4096u);

        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ConstantBufferSlots)
        {
            int cacheIndex = stageIndex * ConstantBufferSlots + slot;
            ref var cached = ref _boundCbs[cacheIndex];
            if (cached.Buffer == resource.Buffer && cached.FirstConstant == firstConstant && cached.NumConstants == numConstants)
            {
                return;
            }
            cached = new BoundCbSlot(resource.Buffer, firstConstant, numConstants);
        }

        int method = stage switch
        {
            ShaderPreviewProgramKind.Vertex => 119,
            ShaderPreviewProgramKind.Hull => 120,
            ShaderPreviewProgramKind.Domain => 121,
            ShaderPreviewProgramKind.Geometry => 122,
            ShaderPreviewProgramKind.Pixel => 123,
            ShaderPreviewProgramKind.Compute => 124,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        nint ptr = resource.Buffer;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context1, method))(
            _context1, checked((uint)slot), 1, &ptr, &firstConstant, &numConstants);
        _shadowStats.SetConstantBufferRangeCalls++;
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            SetShaderResourceRaw(stage, slot, view: 0, resource: 0, mipLevel: -1);
            return;
        }
        var tex = GetTexture(texture);
        SetShaderResourceRaw(stage, slot, tex.ShaderView, tex.Image, tex.Desc.MipLevels <= 1 ? 0 : -1);
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetShaderResourceRaw(stage, slot, view: 0, resource: 0, mipLevel: -1);
            return;
        }
        var tex = GetTexture(texture);
        SetShaderResourceRaw(stage, slot, GetPerMipShaderView(tex, mipLevel), tex.Image, mipLevel);
    }

    public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        if (textures.IsEmpty)
        {
            return;
        }
        if (textures.Length == 1)
        {
            SetTexture(stage, startSlot, textures[0]);
            return;
        }
        if (startSlot < 0 || textures.Length > ShaderResourceSlots)
        {
            for (int i = 0; i < textures.Length; i++)
            {
                SetTexture(stage, startSlot + i, textures[i]);
            }
            return;
        }

        int stageIndex = (int)stage;
        bool canCache = (uint)stageIndex < StageCount && startSlot + textures.Length <= ShaderResourceSlots;
        nint* views = stackalloc nint[textures.Length];
        nint* resources = stackalloc nint[textures.Length];
        int* mips = stackalloc int[textures.Length];
        bool changed = !canCache;
        int baseCacheIdx = stageIndex * ShaderResourceSlots + startSlot;
        for (int i = 0; i < textures.Length; i++)
        {
            nint view = 0;
            nint res = 0;
            int mip = -1;
            if (textures[i].IsValid)
            {
                var tex = GetTexture(textures[i]);
                view = tex.ShaderView;
                res = tex.Image;
                mip = tex.Desc.MipLevels <= 1 ? 0 : -1;
                if (view != 0)
                {
                    UnbindConflictingWriteOutputsForSrv(res, mip);
                }
            }
            views[i] = view;
            resources[i] = res;
            mips[i] = mip;
            if (canCache && _boundSrvs[baseCacheIdx + i].View != view)
            {
                changed = true;
            }
        }
        if (!changed)
        {
            return;
        }
        if (canCache)
        {
            uint stageMask = _boundSrvStageMask[stageIndex];
            for (int i = 0; i < textures.Length; i++)
            {
                nint view = views[i];
                _boundSrvs[baseCacheIdx + i] = view != 0 ? new BoundSrvSlot(view, resources[i], mips[i]) : default;
                uint bit = 1u << (startSlot + i);
                if (view != 0)
                {
                    stageMask |= bit;
                }
                else
                {
                    stageMask &= ~bit;
                }
            }
            _boundSrvStageMask[stageIndex] = stageMask;
        }
        int method = GetShaderResourceMethodSlot(stage);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, method))(
            _context, checked((uint)startSlot), checked((uint)textures.Length), views);
        _shadowStats.SetShaderResourceCalls++;
    }

    private static int GetSamplerMethodSlot(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Vertex => 26,
        ShaderPreviewProgramKind.Geometry => 32,
        ShaderPreviewProgramKind.Pixel => 10,
        ShaderPreviewProgramKind.Compute => 70,
        ShaderPreviewProgramKind.Hull => 61,
        ShaderPreviewProgramKind.Domain => 65,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        if (!_samplers.TryGet(sampler.Id, out nint handle))
        {
            throw new InvalidOperationException("Invalid sampler handle.");
        }
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < SamplerSlots)
        {
            int cacheIndex = stageIndex * SamplerSlots + slot;
            if (_boundSamplers[cacheIndex] == handle)
            {
                return;
            }
            _boundSamplers[cacheIndex] = handle;
        }
        Bind(handle, slot, GetSamplerMethodSlot(stage));
        _shadowStats.SetSamplerCalls++;
    }

    public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        if (samplers.IsEmpty)
        {
            return;
        }
        if (samplers.Length == 1)
        {
            SetSampler(stage, startSlot, samplers[0]);
            return;
        }
        if (startSlot < 0 || samplers.Length > SamplerSlots)
        {
            for (int i = 0; i < samplers.Length; i++)
            {
                SetSampler(stage, startSlot + i, samplers[i]);
            }
            return;
        }

        int stageIndex = (int)stage;
        bool canCache = (uint)stageIndex < StageCount && startSlot + samplers.Length <= SamplerSlots;
        nint* handles = stackalloc nint[samplers.Length];
        int firstChanged = samplers.Length;
        int lastChanged = -1;
        int baseCacheIdx = stageIndex * SamplerSlots + startSlot;
        for (int i = 0; i < samplers.Length; i++)
        {
            nint handle = 0;
            if (samplers[i].IsValid)
            {
                if (!_samplers.TryGet(samplers[i].Id, out handle))
                {
                    throw new InvalidOperationException("Invalid sampler handle.");
                }
            }
            handles[i] = handle;
            if (!canCache || _boundSamplers[baseCacheIdx + i] != handle)
            {
                if (firstChanged == samplers.Length)
                {
                    firstChanged = i;
                }
                lastChanged = i;
            }
        }
        if (lastChanged < 0)
        {
            return;
        }
        if (canCache)
        {
            for (int i = firstChanged; i <= lastChanged; i++)
            {
                _boundSamplers[baseCacheIdx + i] = handles[i];
            }
        }
        int bindStart = startSlot + firstChanged;
        int bindCount = lastChanged - firstChanged + 1;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, GetSamplerMethodSlot(stage)))(
            _context, checked((uint)bindStart), checked((uint)bindCount), handles + firstChanged);
        _shadowStats.SetSamplerCalls++;
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1);
            return;
        }
        var res = GetBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1);
            return;
        }
        var res = GetComputeBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1);
            return;
        }
        var res = GetAppendBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1);
    }

    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer)
    {
        if (!argsBuffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1);
            return;
        }
        var res = GetIndirectBuffer(argsBuffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1);
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var res = GetComputeBuffer(buffer);
        SetComputeOutputRaw(res.UnorderedView, res.Buffer, -1, slot);
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var tex = GetTexture(texture);
        SetComputeOutputRaw(tex.UnorderedView, tex.Image, tex.Desc.MipLevels <= 1 ? 0 : -1, slot);
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var tex = GetTexture(texture);
        SetComputeOutputRaw(GetPerMipUnorderedView(tex, mipLevel), tex.Image, mipLevel, slot);
    }

    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
    {
        if (!argsBuffer.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var res = GetIndirectBuffer(argsBuffer);
        SetComputeOutputRaw(res.UnorderedView, res.Buffer, -1, slot);
    }

    public void DrawIndexed(int indexCount, int startIndex = 0) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, int, void>)Slot(_context, 12))(_context, (uint)indexCount, (uint)startIndex, 0);

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        _shadowStats.DrawIndexedInstancedCalls++;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, int, uint, void>)Slot(_context, 20))(
            _context, checked((uint)indexCount), checked((uint)instanceCount), checked((uint)startIndex), baseVertex, checked((uint)startInstance));
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset)
    {
        var resource = GetIndirectBuffer(argsBuffer);
        if (byteOffset < 0 || (byteOffset & 3) != 0 || byteOffset + 20 > resource.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), byteOffset,
                $"Indirect draw offset must be 4-byte aligned within [0, {resource.ByteWidth - 20}].");
        }
        _shadowStats.DrawIndexedInstancedIndirectCalls++;
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 39))(
            _context, resource.Buffer, checked((uint)byteOffset));
    }

    public void DrawVertices(int count) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)Slot(_context, 13))(_context, (uint)count, 0);

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var append = GetAppendBuffer(appendBuffer);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void>)Slot(_context, 49))(_context, append.DrawArguments, 0, append.AppendView);
        SetTopology(PreviewPrimitiveTopology.PointList);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 40))(_context, append.DrawArguments, 0);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(_context, 41))(_context, groupsX, groupsY, groupsZ);

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        if (resolveMultisample)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, int, void>)Slot(_context, 57))(
                _context, dst.Image, 0, src.Image, 0, dst.DxgiFormat);
        }
        else
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, dst.Image, src.Image);
        }
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        uint sourceIndex = checked((uint)(sourceMip + sourceSlice * src.Desc.MipLevels));
        uint destinationIndex = checked((uint)(destinationMip + destinationSlice * dst.Desc.MipLevels));
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
            _context, dst.Image, destinationIndex, 0, 0, 0, src.Image, sourceIndex, null);
    }

    public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount)
    {
        if (byteCount == 0)
        {
            return;
        }
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Copy byte count must be non-negative.");
        }
        var src = GetComputeBuffer(srcBuffer);
        var dst = GetBuffer(dstBuffer);
        if (srcByteOffset < 0 || srcByteOffset + byteCount > src.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(srcByteOffset),
                $"Source copy range [{srcByteOffset}, {srcByteOffset + byteCount}) exceeds compute buffer size ({src.ByteWidth}).");
        }
        if (dstByteOffset < 0 || dstByteOffset + byteCount > dst.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(dstByteOffset),
                $"Destination copy range [{dstByteOffset}, {dstByteOffset + byteCount}) exceeds buffer size ({dst.ByteWidth}).");
        }
        if (srcByteOffset == 0 && dstByteOffset == 0 && byteCount == src.ByteWidth && byteCount == dst.ByteWidth)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, dst.Buffer, src.Buffer);
            return;
        }
        var box = new D3D11Box
        {
            Left = checked((uint)srcByteOffset),
            Top = 0u,
            Front = 0u,
            Right = checked((uint)(srcByteOffset + byteCount)),
            Bottom = 1u,
            Back = 1u
        };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
            _context, dst.Buffer, 0u, checked((uint)dstByteOffset), 0u, 0u, src.Buffer, 0u, &box);
    }

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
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

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
        ReadPixelsCore(source, width, height, format, default, 0, allocate: true)!;

    internal byte[] ReadPixelsMip(GpuTextureHandle source, int mipLevel, int width, int height, PreviewTextureFormat format)
    {
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        var result = new byte[checked(width * bytesPerPixel * height)];
        ReadPixelsInto(source, width, height, format, result, mipLevel);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) =>
        ReadPixelsCore(source, width, height, format, destination, 0, allocate: false);

    internal void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination, int mipLevel) =>
        ReadPixelsCore(source, width, height, format, destination, mipLevel, allocate: false);

    private byte[]? ReadPixelsCore(GpuTextureHandle source, int width, int height, PreviewTextureFormat format,
        Span<byte> destination, int mipLevel, bool allocate)
    {
        var src = GetTexture(source);
        if (mipLevel < 0 || mipLevel >= src.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {src.Desc.MipLevels - 1}].");
        }
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        int rowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(rowBytes * height);
        if (!allocate && destination.Length < totalBytes)
        {
            throw new ArgumentException("Destination buffer is smaller than the requested pixel region.", nameof(destination));
        }

        bool unpackDepth32Stencil8 = format == PreviewTextureFormat.Depth32Float
            && src.Desc.Format == PreviewTextureFormat.Depth32Float
            && src.Desc.IncludeStencil;
        int stagingFormat = unpackDepth32Stencil8
            ? DxgiR32G8X24Typeless
            : format == PreviewTextureFormat.Depth32Float
                ? DxgiR32Float
                : format == src.Desc.Format ? src.DxgiFormat : ToDxgiFormat(format);
        bool fullRgba = format == PreviewTextureFormat.Rgba8Unorm && src.DxgiFormat == DxgiRgba8
            && src.Desc is { Dimension: ShaderPreviewTextureDimension.Texture2D, MipLevels: 1,
                ArraySize: 1, SampleCount: 1, SharedKeyedMutex: false }
            && width == src.Desc.Width && height == src.Desc.Height;
        // Distinct heights keep both regions in separate entries of the staging texture cache.
        bool split = !allocate && fullRgba && totalBytes >= 1024 * 1024 && height >= 3;
        int firstRows = split ? (height - 1) / 2 : height;
        nint staging = GetOrCreateStagingTexture(width, firstRows, stagingFormat, format);
        nint second = split ? GetOrCreateStagingTexture(width, height - firstRows, stagingFormat, format) : 0;
        var profiler = ActiveProfiler is { IsFinalCopy: true } current ? current : null;
        profiler?.BeginTransfer(totalBytes);
        if (split)
        {
            var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46);
            D3D11Box box = new() { Right = (uint)width, Bottom = (uint)firstRows, Back = 1 };
            copy(_context, staging, 0, 0, 0, 0, src.Image, 0, &box);
            box.Top = box.Bottom;
            box.Bottom = (uint)height;
            copy(_context, second, 0, 0, 0, 0, src.Image, 0, &box);
        }
        else if (mipLevel == 0 && src.Desc.MipLevels == 1 && src.Desc.ArraySize <= 1)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, src.Image);
        }
        else
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
                _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), null);
        }

        profiler?.EndTransfer();
        // Issue a single flush only when allocating a large managed buffer so the GPU copy overlaps CPU allocation;
        // Map(READ) on staging flushes implicitly when needed, avoiding redundant double-Flush stalls.
        if (allocate && fullRgba)
        {
            Flush();
        }
        byte[]? result = null;
        if (allocate)
        {
            result = GC.AllocateUninitializedArray<byte>(totalBytes);
            destination = result;
        }
        CopyMappedRows(staging, rowBytes, firstRows, destination, unpackDepth32Stencil8, profiler);
        if (split)
        {
            CopyMappedRows(second, rowBytes, height - firstRows, destination[(firstRows * rowBytes)..], false, profiler);
        }
        return result;
    }

    private void CopyMappedRows(nint staging, int rowBytes, int height, Span<byte> destination,
        bool unpackDepth32Stencil8, GpuFrameProfiler? profiler)
    {
        int totalBytes = checked(rowBytes * height);
        int expectedMinPitch = unpackDepth32Stencil8 ? checked(rowBytes * 2) : rowBytes;
        MappedResource mapped = default;
        long start = profiler == null ? 0 : Stopwatch.GetTimestamp();
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, staging, 0, 1 /* read */, 0, &mapped);
        Check(hr, "read the rendered pixels");
        try
        {
            if (profiler != null)
            {
                profiler.WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                start = Stopwatch.GetTimestamp();
            }
            if (mapped.Data == null || mapped.RowPitch < expectedMinPitch || mapped.RowPitch > int.MaxValue / height)
            {
                throw new InvalidDataException("Direct3D 11 returned an invalid staging row pitch.");
            }
            if (unpackDepth32Stencil8)
            {
                int width = rowBytes / sizeof(float);
                var dstFloats = MemoryMarshal.Cast<byte, float>(destination[..totalBytes]);
                for (int row = 0; row < height; row++)
                {
                    byte* srcRow = (byte*)mapped.Data + row * (int)mapped.RowPitch;
                    int dstOffset = row * width;
                    for (int col = 0; col < width; col++)
                    {
                        dstFloats[dstOffset + col] = *(float*)(srcRow + col * 8);
                    }
                }
            }
            else if (mapped.RowPitch == rowBytes)
            {
                new ReadOnlySpan<byte>(mapped.Data, totalBytes).CopyTo(destination[..totalBytes]);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    new ReadOnlySpan<byte>((byte*)mapped.Data + row * (int)mapped.RowPitch, rowBytes)
                        .CopyTo(destination.Slice(row * rowBytes, rowBytes));
                }
            }
            if (profiler != null)
            {
                profiler.CpuCopyMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
        }
    }

    internal void ReleaseReadback()
    {
        foreach (var staging in _stagingTextures.Values)
            ReleaseTracked(staging);
        _stagingTextures.Clear();
        UntrackGpuMemory(_stagingBytes);
        _stagingBytes = 0;
    }

    private nint GetOrCreateStagingTexture(int width, int height, int dxgiFormat, PreviewTextureFormat format)
    {
        var key = (width, height, dxgiFormat);
        if (!_stagingTextures.TryGetValue(key, out nint staging))
        {
            staging = CreateTexture2DRaw(new TextureDesc
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleCount = 1,
                Usage = 3, // staging
                CpuAccess = 0x20000 // read
            });
            _stagingTextures.Add(key, staging);
            long bytes = PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                width, height, format, PreviewTextureUsage.CopyDestination, IncludeStencil: dxgiFormat == DxgiR32G8X24Typeless));
            _stagingBytes += bytes;
            TrackGpuMemory(bytes);
        }
        return staging;
    }

    private bool SupportsVertexRenderTargetArrayIndex()
    {
        const uint options3 = 15; // D3D11_FEATURE_D3D11_OPTIONS3
        uint supported = 0;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        return check(_device, options3, &supported, sizeof(uint)) >= 0 && supported != 0;
    }

    private nint CreateRawTexture(PreviewTextureDesc desc, int dxgiFormat, uint usage, uint bindFlags, bool cube, bool generateMips, SubresourceData* initialData, out bool hasKeyedMutex)
    {
        hasKeyedMutex = false;
        if (desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return CreateTexture3DRaw(new Texture3DDesc
            {
                Width = checked((uint)desc.Width),
                Height = checked((uint)desc.Height),
                Depth = checked((uint)Math.Max(1, desc.Depth)),
                MipLevels = checked((uint)desc.MipLevels),
                Format = dxgiFormat,
                Usage = usage,
                BindFlags = bindFlags
            }, initialData);
        }

        uint baseMisc = (cube ? MiscTextureCube : 0u) | (generateMips ? MiscGenerateMips : 0u);
        uint arraySize = cube ? checked((uint)Math.Max(6, desc.ArraySize)) : checked((uint)desc.ArraySize);
        var texDesc = new TextureDesc
        {
            Width = checked((uint)desc.Width),
            Height = checked((uint)desc.Height),
            MipLevels = checked((uint)desc.MipLevels),
            ArraySize = arraySize,
            Format = dxgiFormat,
            SampleCount = checked((uint)Math.Max(1, desc.SampleCount)),
            Usage = usage,
            BindFlags = bindFlags,
            MiscFlags = baseMisc
        };

        if (desc.SharedKeyedMutex)
        {
            texDesc.MiscFlags = baseMisc | MiscSharedKeyedMutex;
            if (TryCreateTexture2DRaw(texDesc, initialData, out nint keyedTexture))
            {
                hasKeyedMutex = true;
                return keyedTexture;
            }
            texDesc.MiscFlags = baseMisc | MiscShared;
        }

        return CreateTexture2DRaw(texDesc, initialData);
    }

    private bool TryCreateTexture2DRaw(TextureDesc desc, SubresourceData* initialData, out nint texture)
    {
        nint created = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(_device, 5);
        int hr = create(_device, &desc, initialData, &created);
        if (hr >= 0 && created != 0)
        {
            TrackResource(created);
            texture = created;
            return true;
        }
        Release(created);
        texture = 0;
        return false;
    }

    private static nint QuerySharedHandle(nint texture)
    {
        Guid iid = IidDxgiResource;
        nint dxgiResource = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(texture, 0))(texture, &iid, &dxgiResource) < 0 || dxgiResource == 0)
        {
            return 0;
        }
        try
        {
            nint sharedHandle = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiResource, 8))(dxgiResource, &sharedHandle);
            return hr >= 0 ? sharedHandle : 0;
        }
        finally
        {
            Release(dxgiResource);
        }
    }

    private nint QueryKeyedMutex(nint texture)
    {
        Guid iid = IidDxgiKeyedMutex;
        nint mutex = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(texture, 0))(texture, &iid, &mutex);
        if (hr >= 0 && mutex != 0)
        {
            TrackResource(mutex);
            return mutex;
        }
        Release(mutex);
        return 0;
    }

    private nint GetRenderTargetView(TextureResource resource, int arraySlice, int mipSlice)
    {
        if (arraySlice < 0 && mipSlice == 0)
        {
            return resource.RenderView;
        }
        if ((resource.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
        {
            throw new InvalidOperationException("Texture was not created with RenderTarget usage.");
        }
        if (mipSlice < 0 || mipSlice >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipSlice), mipSlice,
                $"Mip slice {mipSlice} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }

        int effectiveArraySize = resource.Desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? Math.Max(6, resource.Desc.ArraySize)
            : Math.Max(1, resource.Desc.ArraySize);
        if (arraySlice >= effectiveArraySize)
        {
            throw new ArgumentOutOfRangeException(nameof(arraySlice), arraySlice,
                $"Array slice {arraySlice} is outside the texture array range [0, {effectiveArraySize - 1}].");
        }

        var key = (arraySlice, mipSlice);
        if (resource.SubresourceRenderViews != null && resource.SubresourceRenderViews.TryGetValue(key, out nint cached))
        {
            return cached;
        }

        bool isArray = effectiveArraySize > 1 ||
            resource.Desc.Dimension is ShaderPreviewTextureDimension.Cube
                or ShaderPreviewTextureDimension.Texture2DArray
                or ShaderPreviewTextureDimension.TextureCubeArray;
        RenderTargetViewDesc rtvDesc;
        if (isArray)
        {
            rtvDesc = new RenderTargetViewDesc
            {
                Format = resource.DxgiFormat,
                ViewDimension = RtvDimensionTexture2DArray,
                MipSlice = checked((uint)mipSlice),
                FirstArraySlice = arraySlice >= 0 ? checked((uint)arraySlice) : 0u,
                ArraySize = arraySlice >= 0 ? 1u : checked((uint)effectiveArraySize)
            };
        }
        else
        {
            rtvDesc = new RenderTargetViewDesc
            {
                Format = resource.DxgiFormat,
                ViewDimension = RtvDimensionTexture2D,
                MipSlice = checked((uint)mipSlice)
            };
        }

        nint view = CreateView(9, resource.Image, "create a subresource render target view", &rtvDesc);
        resource.SubresourceRenderViews ??= new Dictionary<(int ArraySlice, int MipSlice), nint>();
        resource.SubresourceRenderViews[key] = view;
        return view;
    }

    private nint GetPerMipShaderView(TextureResource resource, int mipLevel)
    {
        if ((resource.Desc.Usage & PreviewTextureUsage.ShaderResource) == 0)
        {
            throw new InvalidOperationException("Texture was not created with ShaderResource usage.");
        }
        if (mipLevel < 0 || mipLevel >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }
        if (resource.Desc.MipLevels == 1 && mipLevel == 0 && resource.ShaderView != 0)
        {
            return resource.ShaderView;
        }
        if (resource.PerMipShaderViews != null && resource.PerMipShaderViews.TryGetValue(mipLevel, out nint cached))
        {
            return cached;
        }
        int viewFormat = resource.Desc.Format == PreviewTextureFormat.Depth32Float
            ? (resource.Desc.IncludeStencil ? DxgiR32FloatX8X24Typeless : DxgiR32Float)
            : resource.DxgiFormat;
        var srvDesc = new ShaderViewDesc
        {
            Format = viewFormat,
            Dimension = 4, // D3D11_SRV_DIMENSION_TEXTURE2D
            MostDetailedMip = checked((uint)mipLevel),
            MipLevels = 1u
        };
        nint view = CreateView(7, resource.Image, "create a per-mip shader resource view", &srvDesc);
        resource.PerMipShaderViews ??= new Dictionary<int, nint>();
        resource.PerMipShaderViews[mipLevel] = view;
        return view;
    }

    private nint GetPerMipUnorderedView(TextureResource resource, int mipLevel)
    {
        if ((resource.Desc.Usage & PreviewTextureUsage.UnorderedAccess) == 0)
        {
            throw new InvalidOperationException("Texture was not created with UnorderedAccess usage.");
        }
        if (mipLevel < 0 || mipLevel >= resource.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {resource.Desc.MipLevels - 1}].");
        }
        if (resource.Desc.MipLevels == 1 && mipLevel == 0 && resource.UnorderedView != 0)
        {
            return resource.UnorderedView;
        }
        if (resource.PerMipUnorderedViews != null && resource.PerMipUnorderedViews.TryGetValue(mipLevel, out nint cached))
        {
            return cached;
        }
        var uavDesc = new BufferUavDesc
        {
            Format = resource.DxgiFormat,
            Dimension = 4, // D3D11_UAV_DIMENSION_TEXTURE2D
            First = checked((uint)mipLevel) // Texture2D.MipSlice
        };
        nint view = CreateView(8, resource.Image, "create a per-mip unordered access view", &uavDesc);
        resource.PerMipUnorderedViews ??= new Dictionary<int, nint>();
        resource.PerMipUnorderedViews[mipLevel] = view;
        return view;
    }

    private nint CreateInputLayout(byte[] vertexBytecode, IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return 0;
        }
        var elements = stackalloc InputElement[attributes.Count];
        byte* names = stackalloc byte[attributes.Count * 32];
        for (int i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            uint format = (attribute.Format, attribute.ComponentCount) switch
            {
                (PreviewVertexAttributeFormat.Unorm8, _) => 28u, // DXGI_FORMAT_R8G8B8A8_UNORM
                (PreviewVertexAttributeFormat.UInt32, 1) => 42u, // DXGI_FORMAT_R32_UINT
                (PreviewVertexAttributeFormat.UInt32, 2) => 17u, // DXGI_FORMAT_R32G32_UINT
                (PreviewVertexAttributeFormat.UInt32, 3) => 7u,  // DXGI_FORMAT_R32G32B32_UINT
                (PreviewVertexAttributeFormat.UInt32, 4) => 3u,  // DXGI_FORMAT_R32G32B32A32_UINT
                (_, 1) => 41u,
                (_, 2) => 16u,
                (_, 3) => 6u,
                (_, 4) => 2u,
                _ => throw new NotSupportedException($"Unsupported vertex attribute component count {attribute.ComponentCount} for '{attribute.SemanticName}'.")
            };
            byte* semantic = names + i * 32;
            int length = Encoding.ASCII.GetBytes(attribute.SemanticName, new Span<byte>(semantic, 31));
            semantic[length] = 0;
            elements[i] = new InputElement
            {
                Semantic = semantic,
                SemanticIndex = checked((uint)attribute.SemanticIndex),
                InputSlot = checked((uint)attribute.InputSlot),
                Offset = checked((uint)attribute.ByteOffset),
                Format = format
            };
        }

        nint layout = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, InputElement*, uint, void*, nuint, nint*, int>)Slot(_device, 11);
        fixed (byte* code = vertexBytecode)
        {
            return Keep(create(_device, elements, (uint)attributes.Count, code, (nuint)vertexBytecode.Length, &layout),
                layout, "create the vertex input layout");
        }
    }

    private nint CreateDepth(ShaderPreviewState state)
    {
        var stencil = state.Stencil;
        return CreateDepthState(new DepthDesc
        {
            Enable = state.ZWrite || state.ZTest != ShaderPreviewDepth.Off ? 1 : 0,
            WriteMask = state.ZWrite ? 1 : 0,
            Function = state.ZTest == ShaderPreviewDepth.Off ? 8 : (int)state.ZTest,
            StencilEnable = stencil == null ? 0 : 1,
            StencilReadMask = stencil?.ReadMask ?? 255,
            StencilWriteMask = stencil?.WriteMask ?? 255,
            Front = MapFace(stencil?.Front),
            Back = MapFace(stencil?.Back)
        });

        static StencilFace MapFace(ShaderPreviewStencilFace? face) => new()
        {
            Fail = (int)(face?.Fail ?? ShaderPreviewStencilOp.Keep),
            DepthFail = (int)(face?.DepthFail ?? ShaderPreviewStencilOp.Keep),
            Pass = (int)(face?.Pass ?? ShaderPreviewStencilOp.Keep),
            Function = face == null || face.Function == ShaderPreviewDepth.Off ? 8 : (int)face.Function
        };
    }

    private nint CreateBlend(ShaderPreviewState state, IReadOnlyList<PreviewRenderTargetBlendDesc>? targetBlends)
    {
        var baseTarget = new BlendTarget
        {
            Enabled = state.Blend ? 1 : 0,
            Source = BlendFactor(state.Source, alpha: false),
            Destination = BlendFactor(state.Destination, alpha: false),
            Operation = (int)state.Operation + 1,
            SourceAlpha = BlendFactor(state.SourceAlpha, alpha: true),
            DestinationAlpha = BlendFactor(state.DestinationAlpha, alpha: true),
            AlphaOperation = (int)state.AlphaOperation + 1,
            ColorMask = state.ColorMask
        };
        var desc = new BlendDesc
        {
            AlphaToCoverage = state.AlphaToMask ? 1 : 0,
            IndependentBlend = targetBlends is { Count: > 0 } ? 1 : 0,
            Target = baseTarget
        };
        if (targetBlends is { Count: > 0 })
        {
            BlendTarget* targets = &desc.Target;
            for (int i = 0; i < 8; i++)
            {
                targets[i] = baseTarget;
            }
            int count = Math.Min(8, targetBlends.Count);
            for (int i = 0; i < count; i++)
            {
                var rt = targetBlends[i];
                targets[i] = new BlendTarget
                {
                    Enabled = rt.Blend ? 1 : 0,
                    Source = BlendFactor(rt.Source, alpha: false),
                    Destination = BlendFactor(rt.Destination, alpha: false),
                    Operation = (int)rt.Operation + 1,
                    SourceAlpha = BlendFactor(rt.SourceAlpha, alpha: true),
                    DestinationAlpha = BlendFactor(rt.DestinationAlpha, alpha: true),
                    AlphaOperation = (int)rt.AlphaOperation + 1,
                    ColorMask = rt.ColorMask
                };
            }
        }
        return CreateBlendState(desc);
    }

    private static int BlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => 1,
        ShaderPreviewBlend.One => 2,
        ShaderPreviewBlend.SrcColor => alpha ? 5 : 3,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? 6 : 4,
        ShaderPreviewBlend.SrcAlpha => 5,
        ShaderPreviewBlend.OneMinusSrcAlpha => 6,
        ShaderPreviewBlend.DstAlpha => 7,
        ShaderPreviewBlend.OneMinusDstAlpha => 8,
        ShaderPreviewBlend.DstColor => alpha ? 7 : 9,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? 8 : 10,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? 2 : 11,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private nint CreateStructuredView(nint buffer, uint count)
    {
        var desc = new ShaderViewDesc { Dimension = 1, MipLevels = count }; // BUFFER union: first element, number of elements.
        return CreateView(7, buffer, "create a structured buffer view", &desc);
    }

    private nint CreateRawBuffer(BufferDesc desc, SubresourceData* initialData = null)
    {
        nint buffer = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, BufferDesc*, SubresourceData*, nint*, int>)Slot(_device, 3);
        return Keep(create(_device, &desc, initialData, &buffer), buffer, "create a buffer");
    }

    private nint CreateWritableBuffer(uint count, uint stride) => CreateRawBuffer(new BufferDesc
    {
        ByteWidth = checked(count * stride),
        StructureStride = stride,
        BindFlags = 0x88,
        MiscFlags = 0x40 // Shader resource, unordered access and structured buffer.
    });

    private nint CreateUnorderedBufferView(nint buffer, uint count, uint flags)
    {
        var desc = new BufferUavDesc { Dimension = 1, Count = count, Flags = flags };
        return CreateView(8, buffer, "create the unordered buffer view", &desc);
    }

    private void UpdateResource(nint resource, void* data, uint rowPitch, uint subresource = 0) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)Slot(_context, 48))(
            _context, resource, subresource, null, data, rowPitch, 0);

    private void GenerateMipsRaw(nint shaderView) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 54))(_context, shaderView);

    private nint CreateTexture2DRaw(TextureDesc desc, SubresourceData* initialData = null)
    {
        nint texture = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(_device, 5);
        return Keep(create(_device, &desc, initialData, &texture), texture, "create a texture");
    }

    private nint CreateTexture3DRaw(Texture3DDesc desc, SubresourceData* initialData)
    {
        nint texture = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, Texture3DDesc*, SubresourceData*, nint*, int>)Slot(_device, 6);
        return Keep(create(_device, &desc, initialData, &texture), texture, "create a 3D texture");
    }

    private nint CreateShaderView(nint texture) => CreateView(7, texture, "create a shader resource view");
    private nint CreateCubeView(nint texture, int format, int mips)
    {
        var desc = new ShaderViewDesc { Format = format, Dimension = 9, MipLevels = (uint)mips }; // D3D11_SRV_DIMENSION_TEXTURECUBE
        return CreateView(7, texture, "create a cubemap shader resource view", &desc);
    }
    private nint CreateCubeArrayView(nint texture, int format, int mips, int numCubes)
    {
        // D3D11_SRV_DIMENSION_TEXTURECUBEARRAY = 10; Reserved0 = First2DArrayFace, Reserved1 = NumCubes.
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = 10,
            MostDetailedMip = 0,
            MipLevels = (uint)Math.Max(1, mips),
            Reserved0 = 0,
            Reserved1 = checked((uint)Math.Max(1, numCubes))
        };
        return CreateView(7, texture, "create a cubemap array shader resource view", &desc);
    }
    private nint CreateTexture2DArrayView(nint texture, int format, int mips, int arraySize)
    {
        // D3D11_SRV_DIMENSION_TEXTURE2DARRAY = 5; Reserved0 = FirstArraySlice, Reserved1 = ArraySize.
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = 5,
            MostDetailedMip = 0,
            MipLevels = (uint)Math.Max(1, mips),
            Reserved0 = 0,
            Reserved1 = (uint)Math.Max(1, arraySize)
        };
        return CreateView(7, texture, "create a 2D array shader resource view", &desc);
    }
    private nint CreateRenderView(nint texture) => CreateView(9, texture, "create the render target view");
    private nint CreateDepthView(nint texture) => CreateView(10, texture, "create the depth view");
    private nint CreateUnorderedTextureView(nint texture) => CreateView(8, texture, "create the unordered texture view");

    private nint CreateDepth32View(nint texture, uint samples)
    {
        var desc = new DepthViewDesc { Format = DxgiD32Float, Dimension = samples == 1 ? 3 : 5 }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(10, texture, "create the 32-bit depth view", &desc);
    }

    private nint CreateDepth32Stencil8View(nint texture, uint samples)
    {
        var desc = new DepthViewDesc { Format = DxgiD32FloatS8X24Uint, Dimension = samples == 1 ? 3 : 5 }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(10, texture, "create the 32-bit depth-stencil view", &desc);
    }

    private nint CreateDepthShaderView(nint texture, int format, int samples)
    {
        var desc = new ShaderViewDesc
        {
            Format = format,
            Dimension = samples == 1 ? 4 : 6,
            MipLevels = samples == 1 ? 1u : 0u
        }; // TEXTURE2D or TEXTURE2DMS
        return CreateView(7, texture, "create the depth shader resource view", &desc);
    }

    private nint CreateView(int slot, nint texture, string operation, void* desc = null)
    {
        nint view = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Slot(_device, slot);
        return Keep(create(_device, texture, desc, &view), view, operation);
    }

    private static (ulong HashA, ulong HashB) ComputeBytecodeHash(ReadOnlySpan<byte> data)
    {
        // 128-bit FNV-1a / Murmur-style dual-lane hash over 8-byte words for fast collision-resistant keying
        // (paired with exact byte length in cache keys).
        ulong h1 = 0xCBF29CE484222325UL ^ (ulong)data.Length;
        ulong h2 = 0x9E3779B97F4A7C15UL ^ ((ulong)data.Length * 0xBF58476D1CE4E5B9UL);
        int i = 0;
        int len = data.Length;
        while (i + 8 <= len)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8));
            h1 ^= word;
            h1 *= 0x100000001B3UL;
            h2 ^= BitOperations.RotateLeft(word, 27);
            h2 *= 0x94D049BB133111EBUL;
            i += 8;
        }
        while (i < len)
        {
            byte b = data[i++];
            h1 ^= b;
            h1 *= 0x100000001B3UL;
            h2 ^= ((ulong)b << ((i & 7) * 8));
            h2 *= 0x94D049BB133111EBUL;
        }
        h1 ^= h1 >> 33;
        h1 *= 0xFF51AFD7ED558CCDUL;
        h1 ^= h1 >> 33;
        h2 ^= h2 >> 30;
        h2 *= 0xBF58476D1CE4E5B9UL;
        h2 ^= h2 >> 27;
        return (h1, h2);
    }

    private static (ulong HashA, ulong HashB) ComputeAttributesHash(IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        ulong h1 = 0xCBF29CE484222325UL ^ (ulong)attributes.Count;
        ulong h2 = 0x9E3779B97F4A7C15UL ^ (ulong)attributes.Count;
        for (int i = 0; i < attributes.Count; i++)
        {
            var a = attributes[i];
            ulong packed = ((ulong)(uint)a.SemanticIndex << 48)
                | ((ulong)(uint)a.InputSlot << 36)
                | ((ulong)(uint)a.ByteOffset << 16)
                | ((ulong)(uint)a.ComponentCount << 8)
                | (uint)a.Format;
            h1 ^= packed;
            h1 *= 0x100000001B3UL;
            h2 ^= BitOperations.RotateLeft(packed, 19);
            h2 *= 0x94D049BB133111EBUL;

            string name = a.SemanticName;
            for (int c = 0; c < name.Length; c++)
            {
                ulong ch = name[c];
                h1 ^= ch;
                h1 *= 0x100000001B3UL;
                h2 ^= ch * 0xBF58476D1CE4E5B9UL;
            }
            h1 ^= 0xFFUL;
            h1 *= 0x100000001B3UL;
        }
        return (h1, h2);
    }

    private nint GetOrCreateShader(byte[] bytecode, ShaderPreviewProgramKind kind)
    {
        var (hashA, hashB) = ComputeBytecodeHash(bytecode);
        var key = new ShaderCacheKey(kind, bytecode.Length, hashA, hashB);
        if (_shaderCache.TryGetValue(key, out var entry))
        {
            _shaderCache[key] = new CachedComEntry(entry.Pointer, entry.RefCount + 1);
            return entry.Pointer;
        }
        nint created = CreateShader(bytecode, kind);
        _shaderCache.Add(key, new CachedComEntry(created, 1));
        _shaderKeyByPtr[created] = key;
        return created;
    }

    private bool IsLastCachedShaderReference(nint shader) =>
        shader != 0
        && _shaderKeyByPtr.TryGetValue(shader, out var key)
        && _shaderCache.TryGetValue(key, out var entry)
        && entry.RefCount <= 1;

    private void ReleaseCachedShader(nint shader)
    {
        if (shader == 0)
        {
            return;
        }
        if (_shaderKeyByPtr.TryGetValue(shader, out var key) && _shaderCache.TryGetValue(key, out var entry))
        {
            if (entry.RefCount > 1)
            {
                _shaderCache[key] = new CachedComEntry(entry.Pointer, entry.RefCount - 1);
                return;
            }
            _shaderCache.Remove(key);
            _shaderKeyByPtr.Remove(shader);
        }
        ReleaseTracked(shader);
    }

    private nint GetOrCreateInputLayout(byte[] vertexBytecode, IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return 0;
        }
        var (vsA, vsB) = ComputeBytecodeHash(vertexBytecode);
        var (attrA, attrB) = ComputeAttributesHash(attributes);
        var key = new InputLayoutCacheKey(vertexBytecode.Length, vsA, vsB, attributes.Count, attrA, attrB);
        if (_inputLayoutCache.TryGetValue(key, out var entry))
        {
            _inputLayoutCache[key] = new CachedComEntry(entry.Pointer, entry.RefCount + 1);
            return entry.Pointer;
        }
        nint created = CreateInputLayout(vertexBytecode, attributes);
        if (created != 0)
        {
            _inputLayoutCache.Add(key, new CachedComEntry(created, 1));
            _inputLayoutKeyByPtr[created] = key;
        }
        return created;
    }

    private bool IsLastCachedInputLayoutReference(nint layout) =>
        layout != 0
        && _inputLayoutKeyByPtr.TryGetValue(layout, out var key)
        && _inputLayoutCache.TryGetValue(key, out var entry)
        && entry.RefCount <= 1;

    private void ReleaseCachedInputLayout(nint layout)
    {
        if (layout == 0)
        {
            return;
        }
        if (_inputLayoutKeyByPtr.TryGetValue(layout, out var key) && _inputLayoutCache.TryGetValue(key, out var entry))
        {
            if (entry.RefCount > 1)
            {
                _inputLayoutCache[key] = new CachedComEntry(entry.Pointer, entry.RefCount - 1);
                return;
            }
            _inputLayoutCache.Remove(key);
            _inputLayoutKeyByPtr.Remove(layout);
        }
        ReleaseTracked(layout);
    }

    private nint CreateShader(byte[] bytecode, ShaderPreviewProgramKind kind)
    {
        nint shader = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, void*, nuint, nint, nint*, int>)Slot(_device, kind switch
        {
            ShaderPreviewProgramKind.Vertex => 12,
            ShaderPreviewProgramKind.Geometry => 13,
            ShaderPreviewProgramKind.Pixel => 15,
            ShaderPreviewProgramKind.Hull => 16,
            ShaderPreviewProgramKind.Domain => 17,
            ShaderPreviewProgramKind.Compute => 18,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });
        fixed (byte* code = bytecode)
        {
            return Keep(create(_device, code, (nuint)bytecode.Length, 0, &shader), shader,
                $"create the {kind.ToString().ToLowerInvariant()} shader");
        }
    }

    private nint CreateBlendState(BlendDesc desc) => CreateState(20, &desc, "create the blend state");
    private nint CreateDepthState(DepthDesc desc) => CreateState(21, &desc, "create the depth state");
    private nint CreateRasterizerState(RasterizerDesc desc) => CreateState(22, &desc, "create the rasterizer state");
    private nint CreateSamplerState(SamplerDesc desc) => CreateState(23, &desc, "create the sampler state");

    private nint CreateState(int slot, void* desc, string operation)
    {
        nint state = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, void*, nint*, int>)Slot(_device, slot);
        return Keep(create(_device, desc, &state), state, operation);
    }

    private void ClearDepthRaw(nint depth, float value, bool clearStencil = false) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, float, byte, void>)Slot(_context, 53))(
            _context, depth, clearStencil ? 3u : 1u, value, 0);

    private void ClearComputeOutputRaw(nint view)
    {
        uint* zeros = stackalloc uint[] { 0, 0, 0, 0 };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(_context, 51))(_context, view, zeros);
    }

    private void ClearColorRaw(nint surface, NumericsVector4 color)
    {
        float* clear = stackalloc float[] { color.X, color.Y, color.Z, color.W };
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)Slot(_context, 50))(_context, surface, clear);
    }

    private void ClearBackgroundTiles(nint surface, int size)
    {
        nint context1 = _context1;
        bool releaseLocal = false;
        if (context1 == 0)
        {
            Guid interfaceId = IidD3D11DeviceContext1;
            int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(_context, 0))(_context, &interfaceId, &context1);
            Check(result, "get the Direct3D 11.1 context for the GrabPass preview background");
            if (context1 == 0)
            {
                throw new InvalidOperationException("Direct3D 11.1 returned no context for the GrabPass preview background.");
            }
            releaseLocal = true;
        }
        try
        {
            const int tiles = 8;
            var rects = stackalloc ClearRect[tiles * tiles / 2];
            int count = 0;
            for (int row = 0; row < tiles; row++)
            {
                for (int column = row % 2; column < tiles; column += 2)
                {
                    rects[count++] = new ClearRect
                    {
                        Left = column * size / tiles,
                        Top = row * size / tiles,
                        Right = (column + 1) * size / tiles,
                        Bottom = (row + 1) * size / tiles
                    };
                }
            }
            float* color = stackalloc float[] { 0.32f, 0.35f, 0.40f, 1f };
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, ClearRect*, uint, void>)Slot(context1, 132))(
                context1, surface, color, rects, (uint)count);
        }
        finally
        {
            if (releaseLocal)
            {
                Release(context1);
            }
        }
    }

    private void SetShaderRaw(nint shader, ShaderPreviewProgramKind kind)
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, kind switch
        {
            ShaderPreviewProgramKind.Vertex => 11,
            ShaderPreviewProgramKind.Geometry => 23,
            ShaderPreviewProgramKind.Pixel => 9,
            ShaderPreviewProgramKind.Hull => 60,
            ShaderPreviewProgramKind.Domain => 64,
            ShaderPreviewProgramKind.Compute => 69,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }))(_context, shader, null, 0);
        _shadowStats.SetShaderCalls++;
    }

    private static int GetShaderResourceMethodSlot(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Vertex => 25,
        ShaderPreviewProgramKind.Geometry => 31,
        ShaderPreviewProgramKind.Pixel => 8,
        ShaderPreviewProgramKind.Compute => 67,
        ShaderPreviewProgramKind.Hull => 59,
        ShaderPreviewProgramKind.Domain => 63,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private void SetShaderResourceRaw(ShaderPreviewProgramKind stage, int slot, nint view, nint resource, int mipLevel)
    {
        if (view != 0)
        {
            UnbindConflictingWriteOutputsForSrv(resource, mipLevel);
        }
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ShaderResourceSlots)
        {
            int cacheIndex = stageIndex * ShaderResourceSlots + slot;
            if (_boundSrvs[cacheIndex].View == view)
            {
                return;
            }
            _boundSrvs[cacheIndex] = view != 0 ? new BoundSrvSlot(view, resource, mipLevel) : default;
            if (view != 0)
            {
                _boundSrvStageMask[stageIndex] |= 1u << slot;
            }
            else
            {
                _boundSrvStageMask[stageIndex] &= ~(1u << slot);
            }
        }
        Bind(view, slot, GetShaderResourceMethodSlot(stage));
        _shadowStats.SetShaderResourceCalls++;
    }

    private void SetComputeOutputRaw(nint view, nint resource, int mipLevel, int slot)
    {
        if ((uint)slot < CsUavSlots)
        {
            if (_boundCsUavs[slot] == view)
            {
                return;
            }
            _boundCsUavs[slot] = view;
            _boundCsUavResources[slot] = view != 0 ? resource : 0;
            _boundCsUavMips[slot] = view != 0 ? mipLevel : -1;
            if (view != 0)
            {
                _boundCsUavMask |= 1UL << slot;
            }
            else
            {
                _boundCsUavMask &= ~(1UL << slot);
            }
        }
        if (view != 0)
        {
            // Binding a UAV causes D3D11 to unbind only SRVs overlapping the same resource/subresource.
            ClearConflictingSrvs(resource, mipLevel, alsoUnbindRuntime: false);
        }
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
            _context, (uint)slot, 1, &view, null);
    }

    private void Bind(nint resource, int slot, int method) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, method))(_context, (uint)slot, 1, &resource);

    private BufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid buffer handle.");

    private ComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid compute buffer handle.");

    private AppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid append buffer handle.");

    private IndirectBufferResource GetIndirectBuffer(GpuIndirectBufferHandle handle) =>
        _indirectBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid indirect arguments buffer handle.");

    private TextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid texture handle.");

    private GraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid graphics pipeline handle.");

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        if (handle.IsValid && _buffers.Remove(handle.Id, out var resource))
        {
            for (int i = 0; i < MaxShadowVertexStreams; i++)
            {
                if (_boundVbIds[i] == handle.Id)
                {
                    _boundVbIds[i] = 0;
                    _boundVbStrides[i] = 0;
                    _boundVbOffsets[i] = 0;
                }
            }
            if (_boundIbId == handle.Id)
            {
                _boundIbId = 0;
                _boundIbOffset = 0;
                _boundIbFormat = 0;
            }
            for (int i = 0; i < _boundCbs.Length; i++)
            {
                if (_boundCbs[i].Buffer == resource.Buffer)
                {
                    _boundCbs[i] = default;
                }
            }
            if (resource.ShaderView != 0)
            {
                ClearBoundSrvByView(resource.ShaderView);
            }
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.Buffer);
            UntrackGpuMemory(resource.ByteWidth);
        }
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (handle.IsValid && _textures.Remove(handle.Id, out var resource))
        {
            bool invalidateTargets = resource.DepthView != 0 && resource.DepthView == _boundDepth;
            if (!invalidateTargets && _hasBoundTargets)
            {
                for (int i = 0; i < _boundRtvCount; i++)
                {
                    nint boundRtv = _boundRtvs[i];
                    if (boundRtv == 0)
                    {
                        continue;
                    }
                    if (resource.RenderView != 0 && boundRtv == resource.RenderView)
                    {
                        invalidateTargets = true;
                        break;
                    }
                    if (resource.SubresourceRenderViews != null)
                    {
                        foreach (nint subRtv in resource.SubresourceRenderViews.Values)
                        {
                            if (subRtv != 0 && subRtv == boundRtv)
                            {
                                invalidateTargets = true;
                                break;
                            }
                        }
                        if (invalidateTargets)
                        {
                            break;
                        }
                    }
                }
            }
            if (invalidateTargets)
            {
                _hasBoundTargets = false;
                _hasBoundOmAppendUav = false;
                _boundOmAppendResource = 0;
                _boundRtvCount = 0;
                Array.Clear(_boundRtvs);
                Array.Clear(_boundRtvResources);
                Array.Fill(_boundRtvMips, -1);
                _boundDepth = 0;
                _boundDepthResource = 0;
                _boundDepthMip = -1;
            }
            if (resource.ShaderView != 0)
            {
                ClearBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                ClearBoundCsUavByView(resource.UnorderedView);
            }
            if (resource.PerMipShaderViews != null)
            {
                foreach (nint mipSrv in resource.PerMipShaderViews.Values)
                {
                    if (mipSrv != 0)
                    {
                        ClearBoundSrvByView(mipSrv);
                        ReleaseTracked(mipSrv);
                    }
                }
                resource.PerMipShaderViews.Clear();
            }
            if (resource.PerMipUnorderedViews != null)
            {
                foreach (nint mipUav in resource.PerMipUnorderedViews.Values)
                {
                    if (mipUav != 0)
                    {
                        ClearBoundCsUavByView(mipUav);
                        ReleaseTracked(mipUav);
                    }
                }
                resource.PerMipUnorderedViews.Clear();
            }
            if (resource.SubresourceRenderViews != null)
            {
                foreach (nint subRtv in resource.SubresourceRenderViews.Values)
                {
                    ReleaseTracked(subRtv);
                }
                resource.SubresourceRenderViews.Clear();
            }
            ReleaseTracked(resource.KeyedMutex);
            ReleaseTracked(resource.UnorderedView);
            ReleaseTracked(resource.DepthView);
            ReleaseTracked(resource.RenderView);
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.Image);
            _textureBytes -= resource.EstimatedBytes;
            UntrackGpuMemory(resource.EstimatedBytes);
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (handle.IsValid && _samplers.Remove(handle.Id, out nint sampler))
        {
            for (int i = 0; i < _boundSamplers.Length; i++)
            {
                if (_boundSamplers[i] == sampler)
                {
                    _boundSamplers[i] = 0;
                }
            }
            ReleaseTracked(sampler);
        }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (handle.IsValid && _graphicsPipelines.Remove(handle.Id, out var pipeline))
        {
            if (_boundGraphicsPipelineId == handle.Id)
            {
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Blend != 0 && _boundBlend == pipeline.Blend)
            {
                _boundBlend = 0;
                _hasBoundBlend = false;
            }
            if (pipeline.Depth != 0 && _boundDepthState == pipeline.Depth)
            {
                _boundDepthState = 0;
                _hasBoundDepthState = false;
            }
            if (pipeline.Rasterizer != 0 && _boundRasterizer == pipeline.Rasterizer)
            {
                _boundRasterizer = 0;
            }
            if (pipeline.Layout != 0 && _boundInputLayout == pipeline.Layout && IsLastCachedInputLayoutReference(pipeline.Layout))
            {
                _boundInputLayout = 0;
            }
            if (pipeline.Vertex != 0 && _boundVs == pipeline.Vertex && IsLastCachedShaderReference(pipeline.Vertex)) _boundVs = 0;
            if (pipeline.Pixel != 0 && _boundPs == pipeline.Pixel && IsLastCachedShaderReference(pipeline.Pixel)) _boundPs = 0;
            if (pipeline.Hull != 0 && _boundHull == pipeline.Hull && IsLastCachedShaderReference(pipeline.Hull)) _boundHull = 0;
            if (pipeline.Domain != 0 && _boundDomain == pipeline.Domain && IsLastCachedShaderReference(pipeline.Domain)) _boundDomain = 0;
            if (pipeline.Geometry != 0 && _boundGeometry == pipeline.Geometry && IsLastCachedShaderReference(pipeline.Geometry)) _boundGeometry = 0;

            ReleaseTracked(pipeline.Rasterizer);
            ReleaseTracked(pipeline.Depth);
            ReleaseTracked(pipeline.Blend);
            ReleaseCachedShader(pipeline.Domain);
            ReleaseCachedShader(pipeline.Hull);
            ReleaseCachedShader(pipeline.Geometry);
            ReleaseCachedShader(pipeline.Pixel);
            ReleaseCachedShader(pipeline.Vertex);
            ReleaseCachedInputLayout(pipeline.Layout);
        }
    }

    private void TrackResource(nint resource)
    {
        if (resource != 0)
        {
            _resources[resource] = _resources.TryGetValue(resource, out int count) ? count + 1 : 1;
        }
    }

    private void ReleaseTracked(nint resource)
    {
        if (resource != 0 && _resources.TryGetValue(resource, out int count))
        {
            if (count <= 1)
            {
                _resources.Remove(resource);
            }
            else
            {
                _resources[resource] = count - 1;
            }
            Release(resource);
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
        TrackResource(resource);
        return resource;
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
        {
            throw new InvalidOperationException($"Direct3D 11 could not {operation} (0x{result:X8}).");
        }
    }

    private static void* Slot(nint owner, int index) => (*(void***)owner)[index];

    private static void Release(nint resource)
    {
        if (resource != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(resource, 2))(resource);
        }
    }

    private void TrackGpuMemory(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }
        _trackedGpuBytes += bytes;
        SyncMemoryPressure(force: false);
    }

    private void UntrackGpuMemory(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }
        _trackedGpuBytes = Math.Max(0L, _trackedGpuBytes - bytes);
        SyncMemoryPressure(force: _trackedGpuBytes == 0);
    }

    private void SyncMemoryPressure(bool force)
    {
        long delta = _trackedGpuBytes - _reportedMemoryPressureBytes;
        if (!force && Math.Abs(delta) < MemoryPressureSyncThresholdBytes)
        {
            return;
        }
        if (delta > 0)
        {
            GC.AddMemoryPressure(delta);
            _reportedMemoryPressureBytes += delta;
        }
        else if (delta < 0)
        {
            long remove = Math.Min(-delta, _reportedMemoryPressureBytes);
            if (remove > 0)
            {
                GC.RemoveMemoryPressure(remove);
                _reportedMemoryPressureBytes -= remove;
            }
        }
    }

    private void TrimDxgiDevice()
    {
        if (_device == 0)
        {
            return;
        }
        Guid iid = IidDxgiDevice3;
        nint dxgiDevice3 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(_device, 0))(_device, &iid, &dxgiDevice3);
        if (hr >= 0 && dxgiDevice3 != 0)
        {
            try
            {
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(dxgiDevice3, 17))(dxgiDevice3);
                LastDisposeTrimmedDxgi = true;
            }
            finally
            {
                Release(dxgiDevice3);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_context != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 110))(_context); // ClearState
        }
        foreach (var (ptr, count) in _resources)
        {
            for (int i = 0; i < count; i++)
            {
                Release(ptr);
            }
        }
        _resources.Clear();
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
        _shaderKeyByPtr.Clear();
        _inputLayoutCache.Clear();
        _inputLayoutKeyByPtr.Clear();
        _indirectUploadBuffer = 0;
        _indirectUploadCapacity = 0;
        _indirectUploadOffset = 0;
        _liveIndirectBufferCount = 0;
        ResetShadowState();
        if (_context != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 111))(_context); // Flush
        }
        Release(_context1);
        Release(_context);
        _trackedGpuBytes = 0;
        _textureBytes = _stagingBytes = 0;
        SyncMemoryPressure(force: true);
        TrimDxgiDevice();
        Release(_device);
    }

    private sealed class NoOpScope : IDisposable
    {
        internal static readonly NoOpScope Instance = new();
        public void Dispose() { }
    }

    internal struct D3D11ShadowStats
    {
        public int OmSetRenderTargetsCalls;
        public int OmSetBlendStateCalls;
        public int OmSetDepthStencilStateCalls;
        public int RsSetStateCalls;
        public int RsSetViewportsCalls;
        public int IaSetInputLayoutCalls;
        public int IaSetVertexBuffersCalls;
        public int IaSetIndexBufferCalls;
        public int IaSetTopologyCalls;
        public int SetShaderCalls;
        public int SetConstantBufferCalls;
        public int SetConstantBufferRangeCalls;
        public int SetShaderResourceCalls;
        public int SetSamplerCalls;
        public int DrawIndexedInstancedCalls;
        public int DrawIndexedInstancedIndirectCalls;
        public int IndirectStagingCopies;
    }

    internal int CachedShaderCount => _shaderCache.Count;
    internal int CachedInputLayoutCount => _inputLayoutCache.Count;

    private readonly record struct BoundCbSlot(nint Buffer, uint FirstConstant, uint NumConstants);
    private readonly record struct BoundSrvSlot(nint View, nint Resource, int MipLevel);
    private readonly record struct CachedComEntry(nint Pointer, int RefCount);
    private readonly record struct ShaderCacheKey(ShaderPreviewProgramKind Kind, int ByteLength, ulong HashA, ulong HashB);
    private readonly record struct InputLayoutCacheKey(int BytecodeLength, ulong VsHashA, ulong VsHashB, int AttributeCount, ulong AttrHashA, ulong AttrHashB);

    private sealed class DenseSlotTable<T>
    {
        private const int SlotBits = 20;
        private const int SlotMask = (1 << SlotBits) - 1;
        private const int MaxGeneration = 0x7FF; // 11 bits -> positive signed int handle IDs

        private struct Entry
        {
            public T Value;
            public int Generation;
            public bool Occupied;
        }

        private Entry[] _entries;
        private int _highWater = 1; // slot 0 is reserved for invalid handle (Id == 0)
        private int[] _freeSlots;
        private int _freeCount;

        public DenseSlotTable(int initialCapacity)
        {
            _entries = new Entry[Math.Max(4, initialCapacity + 1)];
            _freeSlots = new int[Math.Max(4, initialCapacity / 2)];
        }

        public int Add(T value)
        {
            int slot;
            if (_freeCount > 0)
            {
                slot = _freeSlots[--_freeCount];
            }
            else
            {
                slot = _highWater++;
                if (slot > SlotMask)
                {
                    throw new InvalidOperationException("Direct3D 11 resource slot table capacity exceeded.");
                }
                if (slot >= _entries.Length)
                {
                    Array.Resize(ref _entries, Math.Min(SlotMask + 1, _entries.Length * 2));
                }
            }

            ref var entry = ref _entries[slot];
            entry.Value = value;
            entry.Occupied = true;
            return (entry.Generation << SlotBits) | slot;
        }

        public bool TryGet(int id, out T value)
        {
            if (id > 0)
            {
                int slot = id & SlotMask;
                if ((uint)slot < (uint)_highWater)
                {
                    ref readonly var entry = ref _entries[slot];
                    if (entry.Occupied && entry.Generation == (id >>> SlotBits))
                    {
                        value = entry.Value;
                        return true;
                    }
                }
            }
            value = default!;
            return false;
        }

        public bool Remove(int id, out T value)
        {
            if (id > 0)
            {
                int slot = id & SlotMask;
                if ((uint)slot < (uint)_highWater)
                {
                    ref var entry = ref _entries[slot];
                    if (entry.Occupied && entry.Generation == (id >>> SlotBits))
                    {
                        value = entry.Value;
                        entry.Value = default!;
                        entry.Occupied = false;
                        int nextGen = entry.Generation + 1;
                        entry.Generation = nextGen > MaxGeneration ? 1 : nextGen;
                        if (_freeCount == _freeSlots.Length)
                        {
                            Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
                        }
                        _freeSlots[_freeCount++] = slot;
                        return true;
                    }
                }
            }
            value = default!;
            return false;
        }

        public void Clear()
        {
            Array.Clear(_entries, 0, Math.Min(_highWater, _entries.Length));
            _highWater = 1;
            _freeCount = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11OptionsData
    {
        public int OutputMergerLogicOp;
        public int UavOnlyRenderingForcedSampleCount;
        public int DiscardApisSeenByDriver;
        public int FlagsForUpdateAndCopySeenByDriver;
        public int ClearView;
        public int CopyWithOverlap;
        public int ConstantBufferPartialUpdate;
        public int ConstantBufferOffsetting;
        public int MapNoOverwriteOnDynamicConstantBuffer;
        public int MapNoOverwriteOnDynamicBufferSrv;
        public int MultisampleRtvWithForcedSampleCountOne;
        public int Sad4ShaderInstructions;
        public int ExtendedDoublesShaderInstructions;
        public int ExtendedResourceSharing;
    }

    private readonly record struct BufferResource(nint Buffer, nint ShaderView, int ByteWidth, bool IsDynamic, PreviewBufferKind Kind);
    private readonly record struct ComputeBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, int ByteWidth);
    private readonly record struct AppendBufferResource(nint Buffer, nint ShaderView, nint AppendView, nint DrawArguments, long ByteWidth);
    private readonly record struct IndirectBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, int ByteWidth);
    private sealed class TextureResource(nint image, nint shaderView, nint renderView, nint depthView,
        nint unorderedView, PreviewTextureDesc desc, int dxgiFormat, nint sharedHandle, nint keyedMutex, long estimatedBytes)
    {
        public nint Image { get; } = image;
        public nint ShaderView { get; } = shaderView;
        public nint RenderView { get; } = renderView;
        public nint DepthView { get; } = depthView;
        public nint UnorderedView { get; } = unorderedView;
        public PreviewTextureDesc Desc { get; } = desc;
        public int DxgiFormat { get; } = dxgiFormat;
        public nint SharedHandle { get; } = sharedHandle;
        public nint KeyedMutex { get; } = keyedMutex;
        public long EstimatedBytes { get; } = estimatedBytes;
        public Dictionary<(int ArraySlice, int MipSlice), nint>? SubresourceRenderViews { get; set; }
        public Dictionary<int, nint>? PerMipShaderViews { get; set; }
        public Dictionary<int, nint>? PerMipUnorderedViews { get; set; }
    }
    private readonly record struct GraphicsPipelineResource(nint Layout, nint Vertex, nint Pixel, nint Geometry,
        nint Hull, nint Domain, nint Blend, nint Depth, nint Rasterizer);

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc
    {
        public uint ByteWidth, Usage, BindFlags, CpuAccess, MiscFlags, StructureStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture3DDesc
    {
        public uint Width, Height, Depth, MipLevels;
        public int Format;
        public uint Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubresourceData
    {
        public void* Data;
        public uint RowPitch, SlicePitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderViewDesc
    {
        public int Format, Dimension;
        public uint MostDetailedMip, MipLevels, Reserved0, Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthViewDesc
    {
        public int Format, Dimension;
        public uint Flags, MipSlice, FirstArraySlice, ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferUavDesc
    {
        public int Format, Dimension;
        public uint First, Count, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Box
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedResource
    {
        public void* Data;
        public uint RowPitch, DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public float X, Y, Width, Height, MinDepth, MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClearRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputElement
    {
        public byte* Semantic;
        public uint SemanticIndex, Format, InputSlot, Offset, Classification, InstanceStepRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RasterizerDesc
    {
        public int FillMode, CullMode, FrontCounterClockwise, DepthBias;
        public float DepthBiasClamp, SlopeScaledDepthBias;
        public int DepthClipEnable, ScissorEnable, MultisampleEnable, AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StencilFace
    {
        public int Fail, DepthFail, Pass, Function;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthDesc
    {
        public int Enable, WriteMask, Function, StencilEnable;
        public byte StencilReadMask, StencilWriteMask;
        public StencilFace Front, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendTarget
    {
        public int Enabled, Source, Destination, Operation, SourceAlpha, DestinationAlpha, AlphaOperation;
        public byte ColorMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendDesc
    {
        public int AlphaToCoverage, IndependentBlend;
        public BlendTarget Target;
        private fixed uint _otherTargets[7 * 8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerDesc
    {
        public uint Filter, AddressU, AddressV, AddressW;
        public float LodBias;
        public uint MaxAnisotropy, Comparison;
        public fixed float BorderColor[4];
        public float MinLod, MaxLod;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderTargetViewDesc
    {
        public int Format, ViewDimension;
        public uint MipSlice, FirstArraySlice, ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc
    {
        public fixed ushort Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc1
    {
        public fixed ushort Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }
}
