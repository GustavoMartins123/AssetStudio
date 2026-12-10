using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe class D3D11PreviewDevice : IShaderPreviewDevice
{
    private const int DxgiRgba32Float = 2, DxgiRgba16Float = 10,
        DxgiR32G8X24Typeless = 19, DxgiD32FloatS8X24Uint = 20, DxgiR32FloatX8X24Typeless = 21,
        DxgiRgba8 = 28, DxgiRgba8Srgb = 29, DxgiRg16Float = 34,
        DxgiR32Typeless = 39, DxgiD32Float = 40, DxgiR32Float = 41, DxgiD24UnormS8Uint = 45,
        DxgiRg8Unorm = 49, DxgiR16Float = 54, DxgiR16Unorm = 56, DxgiR8Unorm = 61, DxgiA8Unorm = 65,
        DxgiBc1Unorm = 71, DxgiBc1UnormSrgb = 72, DxgiBc3Unorm = 77, DxgiBc3UnormSrgb = 78, DxgiBc4Unorm = 80, DxgiBc5Unorm = 83,
        DxgiB5G6R5Unorm = 85, DxgiBgra8Unorm = 87, DxgiBgra8UnormSrgb = 91, DxgiBc6hUf16 = 95, DxgiBc7Unorm = 98, DxgiBc7UnormSrgb = 99,
        DxgiB4G4R4A4Unorm = 115;

    private const uint BindVertexBuffer = 1, BindIndexBuffer = 2, BindConstantBuffer = 4,
        BindShaderResource = 8, BindRenderTarget = 32, BindDepthStencil = 64, BindUnorderedAccess = 128;

    private const uint MiscGenerateMips = 0x1u, MiscShared = 0x2u, MiscTextureCube = 0x4u, MiscSharedKeyedMutex = 0x100u;
    private const int RtvDimensionTexture2D = 4, RtvDimensionTexture2DArray = 5;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    private const uint TopologyPointList = 1, TopologyTriangleList = 4, TopologyTrianglePatchList = 35;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiResource = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
    private static readonly Guid IidDxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");

    // Slots are from the Windows SDK definitions of ID3D11Device and ID3D11DeviceContext.
    private readonly nint _device;
    private readonly nint _context;
    private readonly List<nint> _resources = new();
    private readonly Dictionary<int, BufferResource> _buffers = new();
    private readonly Dictionary<int, ComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, AppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, TextureResource> _textures = new();
    private readonly Dictionary<int, nint> _samplers = new();
    private readonly Dictionary<int, GraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, nint> _computePipelines = new();
    private readonly Dictionary<(int Width, int Height, int Format), nint> _stagingTextures = new();
    private int _nextHandleId = 1;
    private bool _disposed;
    private nint _boundHull, _boundDomain, _boundGeometry;
    private bool _hasBoundTargets, _hasBoundViewport;
    private int _boundColorCount;
    private nint _boundColor0, _boundDepth;
    private int _boundVpX, _boundVpY, _boundVpW, _boundVpH;

    public D3D11PreviewDevice() : this(preferredAdapterLuid: null)
    {
    }

    public D3D11PreviewDevice(long? preferredAdapterLuid)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Direct3D 11 shader preview requires Windows.");
        }

        nint device = 0;
        nint context = 0;
        if (preferredAdapterLuid.HasValue && TryFindAdapterByLuid(preferredAdapterLuid.Value, out nint matchedAdapter))
        {
            try
            {
                int adapterResult = D3D11CreateDevice(matchedAdapter, 0 /* D3D_DRIVER_TYPE_UNKNOWN */, 0,
                    0x20 /* BGRA support */, null, 0, 7 /* SDK version */, &device, null, &context);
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
            int result = D3D11CreateDevice(0, 1 /* Hardware */, 0, 0x20 /* BGRA support */,
                null, 0, 7 /* SDK version */, &device, null, &context);
            if (result < 0 || device == 0 || context == 0)
            {
                Release(context);
                Release(device);
                Check(result, "create the hardware device");
                throw new InvalidOperationException("Direct3D 11 did not return a hardware device and context.");
            }
        }

        _device = device;
        _context = context;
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
            MaxColorAttachments: 8);
    }

    public string BackendName => "Direct3D 11";
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal long AdapterLuid { get; }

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
        uint bindFlags = kind switch
        {
            PreviewBufferKind.Vertex => BindVertexBuffer,
            PreviewBufferKind.Index => BindIndexBuffer,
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
        int id = _nextHandleId++;
        _buffers.Add(id, new BufferResource(buffer, shaderView, initialData.Length, dynamicBuffer, kind));
        return new GpuBufferHandle(id);
    }

    internal bool IsBufferDynamic(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var resource) && resource.IsDynamic;

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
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
                    new Span<byte>((byte*)mapped.Data + data.Length, resource.ByteWidth - data.Length).Clear();
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
            }
            return;
        }
        fixed (byte* bytes = data)
        {
            UpdateResource(resource.Buffer, bytes, 0);
        }
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        uint count = checked((uint)elementCount);
        uint stride = checked((uint)elementStride);
        nint buffer = CreateWritableBuffer(count, stride);
        nint srv = CreateStructuredView(buffer, count);
        nint uav = CreateUnorderedBufferView(buffer, count, flags: 0);
        int id = _nextHandleId++;
        _computeBuffers.Add(id, new ComputeBufferResource(buffer, srv, uav));
        return new GpuComputeBufferHandle(id);
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        uint count = checked((uint)capacity);
        uint stride = checked((uint)elementStride);
        nint points = CreateWritableBuffer(count, stride);
        uint* args = stackalloc uint[] { 0, 1, 0, 0 };
        var initial = new SubresourceData { Data = args };
        nint indirect = CreateRawBuffer(new BufferDesc { ByteWidth = 16, MiscFlags = 0x10 }, &initial);
        nint srv = CreateStructuredView(points, count);
        nint appendView = CreateUnorderedBufferView(points, count, flags: 2 /* D3D11_BUFFER_UAV_FLAG_APPEND */);
        int id = _nextHandleId++;
        _appendBuffers.Add(id, new AppendBufferResource(points, srv, appendView, indirect));
        return new GpuAppendBufferHandle(id);
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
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

        int id = _nextHandleId++;
        _textures.Add(id, new TextureResource(image, shaderView, renderView, depthView, unorderedView, effectiveDesc, dxgiFormat, sharedHandle, keyedMutex));
        return new GpuTextureHandle(id);
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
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
        int id = _nextHandleId++;
        _samplers.Add(id, sampler);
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
        nint layout = CreateInputLayout(desc.Vertex.Bytecode, desc.VertexAttributes);
        nint vertex = CreateShader(desc.Vertex.Bytecode, ShaderPreviewProgramKind.Vertex);
        nint pixel = desc.Fragment != null ? CreateShader(desc.Fragment.Bytecode, ShaderPreviewProgramKind.Pixel) : 0;
        nint geometry = desc.Geometry != null ? CreateShader(desc.Geometry.Bytecode, ShaderPreviewProgramKind.Geometry) : 0;
        nint hull = desc.Hull != null ? CreateShader(desc.Hull.Bytecode, ShaderPreviewProgramKind.Hull) : 0;
        nint domain = desc.Domain != null ? CreateShader(desc.Domain.Bytecode, ShaderPreviewProgramKind.Domain) : 0;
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

        int id = _nextHandleId++;
        _graphicsPipelines.Add(id, new GraphicsPipelineResource(layout, vertex, pixel, geometry, hull, domain, blend, depth, rasterizer));
        return new GpuGraphicsPipelineHandle(id);
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        nint shader = CreateShader(desc.Kernel.Stage.Bytecode, ShaderPreviewProgramKind.Compute);
        int id = _nextHandleId++;
        _computePipelines.Add(id, shader);
        return new GpuComputePipelineHandle(id);
    }

    public void ClearBindings()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 110))(_context);
        _boundHull = 0;
        _boundDomain = 0;
        _boundGeometry = 0;
        _hasBoundTargets = false;
        _hasBoundViewport = false;
        _boundColorCount = 0;
        _boundColor0 = 0;
        _boundDepth = 0;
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
        handle.IsValid && _textures.TryGetValue(handle.Id, out var resource) ? resource.SharedHandle : 0;

    internal bool HasKeyedMutex(GpuTextureHandle handle) =>
        handle.IsValid && _textures.TryGetValue(handle.Id, out var resource) && resource.KeyedMutex != 0;

    internal bool TryAcquireKeyedMutex(GpuTextureHandle handle, uint timeoutMs, out bool timedOut)
    {
        timedOut = false;
        if (!handle.IsValid || !_textures.TryGetValue(handle.Id, out var resource))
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
        if (!handle.IsValid || !_textures.TryGetValue(handle.Id, out var resource) || resource.KeyedMutex == 0)
        {
            return true;
        }
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(resource.KeyedMutex, 8))(
            resource.KeyedMutex, 0UL, timeoutMs);
        return hr == 0;
    }

    public void ReleaseSharedTexture(GpuTextureHandle handle)
    {
        if (!handle.IsValid || !_textures.TryGetValue(handle.Id, out var resource) || resource.KeyedMutex == 0)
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
        for (int i = 0; i < colorCount; i++)
        {
            var tex = GetTexture(colorTargets[i]);
            outputs[i] = i == 0 && (pass.RenderTargetArraySlice >= 0 || pass.RenderTargetMipSlice > 0)
                ? GetRenderTargetView(tex, pass.RenderTargetArraySlice, pass.RenderTargetMipSlice)
                : tex.RenderView;
        }
        nint surface = colorCount > 0 ? outputs[0] : 0;
        nint depth = pass.DepthTarget.IsValid ? GetTexture(pass.DepthTarget).DepthView : 0;

        uint outputCount = checked((uint)colorCount);
        bool singleOrNoColorTarget = colorCount <= 1 && !pass.AppendTarget.IsValid;
        if (!singleOrNoColorTarget || !_hasBoundTargets || _boundColorCount != colorCount || _boundColor0 != surface || _boundDepth != depth)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                _context, outputCount, outputCount == 0 ? null : outputs, depth);
            _hasBoundTargets = singleOrNoColorTarget;
            _boundColorCount = colorCount;
            _boundColor0 = surface;
            _boundDepth = depth;
        }
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)Slot(_context, 35))(_context, pipeline.Blend, null, uint.MaxValue);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 36))(_context, pipeline.Depth, pass.StencilReference);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 43))(_context, pipeline.Rasterizer);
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
            _hasBoundViewport = true;
            _boundVpX = pass.ViewportX;
            _boundVpY = pass.ViewportY;
            _boundVpW = pass.ViewportWidth;
            _boundVpH = pass.ViewportHeight;
        }

        if (pass.AppendTarget.IsValid)
        {
            nint appendView = GetAppendBuffer(pass.AppendTarget).AppendView;
            uint resetCount = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 1, &surface, depth, 1, 1, &appendView, &resetCount);
            _hasBoundTargets = false;
        }

        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 17))(_context, pipeline.Layout);
        SetShaderRaw(pipeline.Vertex, ShaderPreviewProgramKind.Vertex);
        // Always bind/unbind Pixel shader explicitly so depth-only passes clear any previously bound pixel shader without ClearState().
        SetShaderRaw(pipeline.Pixel, ShaderPreviewProgramKind.Pixel);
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
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology)
    {
        nint vertices = GetBuffer(vertexBuffer).Buffer;
        nint indices = GetBuffer(indexBuffer).Buffer;
        uint stride = checked((uint)vertexStride);
        uint offset = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
            _context, 0, 1, &vertices, &stride, &offset);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, void>)Slot(_context, 19))(_context, indices, 42 /* R32_UINT */, 0);
        SetTopology(topology);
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
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(_context, 24))(_context, native);
    }

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (!_computePipelines.TryGetValue(pipeline.Id, out nint shader))
        {
            throw new InvalidOperationException("Invalid compute pipeline handle.");
        }
        SetShaderRaw(shader, ShaderPreviewProgramKind.Compute);
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        Bind(GetBuffer(buffer).Buffer, slot, stage switch
        {
            ShaderPreviewProgramKind.Vertex => 7,
            ShaderPreviewProgramKind.Geometry => 22,
            ShaderPreviewProgramKind.Pixel => 16,
            ShaderPreviewProgramKind.Compute => 71,
            ShaderPreviewProgramKind.Hull => 62,
            ShaderPreviewProgramKind.Domain => 66,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        });

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
        SetShaderResourceRaw(stage, slot, GetTexture(texture).ShaderView);

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        if (!_samplers.TryGetValue(sampler.Id, out nint handle))
        {
            throw new InvalidOperationException("Invalid sampler handle.");
        }
        Bind(handle, slot, stage switch
        {
            ShaderPreviewProgramKind.Vertex => 26,
            ShaderPreviewProgramKind.Geometry => 32,
            ShaderPreviewProgramKind.Pixel => 10,
            ShaderPreviewProgramKind.Compute => 70,
            ShaderPreviewProgramKind.Hull => 61,
            ShaderPreviewProgramKind.Domain => 65,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        });
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        SetShaderResourceRaw(stage, slot, GetBuffer(buffer).ShaderView);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        SetShaderResourceRaw(stage, slot, GetComputeBuffer(buffer).ShaderView);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
        SetShaderResourceRaw(stage, slot, GetAppendBuffer(buffer).ShaderView);

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
        SetComputeOutputRaw(GetComputeBuffer(buffer).UnorderedView, slot);

    public void SetComputeOutput(int slot, GpuTextureHandle texture) =>
        SetComputeOutputRaw(GetTexture(texture).UnorderedView, slot);

    public void DrawIndexed(int indexCount, int startIndex = 0) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, int, void>)Slot(_context, 12))(_context, (uint)indexCount, (uint)startIndex, 0);

    public void DrawVertices(int count) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)Slot(_context, 13))(_context, (uint)count, 0);

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var append = GetAppendBuffer(appendBuffer);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void>)Slot(_context, 49))(_context, append.DrawArguments, 0, append.AppendView);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(_context, 24))(_context, TopologyPointList);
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

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        var result = new byte[checked(width * bytesPerPixel * height)];
        ReadPixelsInto(source, width, height, format, result);
        return result;
    }

    internal void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var src = GetTexture(source);
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        int rowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(rowBytes * height);
        if (destination.Length < totalBytes)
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
        int expectedMinPitch = unpackDepth32Stencil8 ? checked(width * 8) : rowBytes;
        nint staging = GetOrCreateStagingTexture(width, height, stagingFormat);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, src.Image);

        MappedResource mapped = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, staging, 0, 1 /* read */, 0, &mapped);
        Check(hr, "read the rendered pixels");
        try
        {
            if (mapped.Data == null || mapped.RowPitch < expectedMinPitch || mapped.RowPitch > int.MaxValue / height)
            {
                throw new InvalidDataException("Direct3D 11 returned an invalid staging row pitch.");
            }
            if (unpackDepth32Stencil8)
            {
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
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
        }
    }

    private nint GetOrCreateStagingTexture(int width, int height, int dxgiFormat)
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
            _resources.Add(created);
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
            _resources.Add(mutex);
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

    private nint CreateInputLayout(byte[] vertexBytecode, IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return 0;
        }
        var elements = stackalloc InputElement[attributes.Count];
        byte* names = stackalloc byte[attributes.Count * 16];
        for (int i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            uint format = (attribute.Format, attribute.ComponentCount) switch
            {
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
            byte* semantic = names + i * 16;
            int length = Encoding.ASCII.GetBytes(attribute.SemanticName, new Span<byte>(semantic, 15));
            semantic[length] = 0;
            elements[i] = new InputElement
            {
                Semantic = semantic,
                SemanticIndex = checked((uint)attribute.SemanticIndex),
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
        Guid interfaceId = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1"); // ID3D11DeviceContext1
        nint context1 = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(_context, 0))(_context, &interfaceId, &context1);
        Check(result, "get the Direct3D 11.1 context for the GrabPass preview background");
        if (context1 == 0)
        {
            throw new InvalidOperationException("Direct3D 11.1 returned no context for the GrabPass preview background.");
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
            Release(context1);
        }
    }

    private void SetShaderRaw(nint shader, ShaderPreviewProgramKind kind) =>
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

    private void SetShaderResourceRaw(ShaderPreviewProgramKind stage, int slot, nint view) =>
        Bind(view, slot, stage switch
        {
            ShaderPreviewProgramKind.Vertex => 25,
            ShaderPreviewProgramKind.Geometry => 31,
            ShaderPreviewProgramKind.Pixel => 8,
            ShaderPreviewProgramKind.Compute => 67,
            ShaderPreviewProgramKind.Hull => 59,
            ShaderPreviewProgramKind.Domain => 63,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        });

    private void SetComputeOutputRaw(nint view, int slot) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
            _context, (uint)slot, 1, &view, null);

    private void Bind(nint resource, int slot, int method) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, method))(_context, (uint)slot, 1, &resource);

    private BufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid buffer handle.");

    private ComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGetValue(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid compute buffer handle.");

    private AppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGetValue(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid append buffer handle.");

    private TextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGetValue(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid texture handle.");

    private GraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGetValue(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid graphics pipeline handle.");

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        if (handle.IsValid && _buffers.Remove(handle.Id, out var resource))
        {
            ReleaseTracked(resource.ShaderView);
            ReleaseTracked(resource.Buffer);
        }
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (handle.IsValid && _textures.Remove(handle.Id, out var resource))
        {
            bool boundSubresourceRtv = false;
            if (resource.SubresourceRenderViews != null)
            {
                foreach (nint subRtv in resource.SubresourceRenderViews.Values)
                {
                    if (subRtv != 0 && subRtv == _boundColor0)
                    {
                        boundSubresourceRtv = true;
                        break;
                    }
                }
            }
            if (boundSubresourceRtv ||
                (resource.RenderView != 0 && resource.RenderView == _boundColor0) ||
                (resource.DepthView != 0 && resource.DepthView == _boundDepth))
            {
                _hasBoundTargets = false;
                _boundColorCount = 0;
                _boundColor0 = 0;
                _boundDepth = 0;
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
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (handle.IsValid && _samplers.Remove(handle.Id, out nint sampler))
        {
            ReleaseTracked(sampler);
        }
    }

    private void ReleaseTracked(nint resource)
    {
        if (resource != 0 && _resources.Remove(resource))
        {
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
        _resources.Add(resource);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Release(_context);
        for (int i = _resources.Count - 1; i >= 0; i--)
        {
            Release(_resources[i]);
        }
        _resources.Clear();
        _buffers.Clear();
        _computeBuffers.Clear();
        _appendBuffers.Clear();
        _textures.Clear();
        _samplers.Clear();
        _graphicsPipelines.Clear();
        _computePipelines.Clear();
        _stagingTextures.Clear();
        Release(_device);
    }

    private sealed class NoOpScope : IDisposable
    {
        internal static readonly NoOpScope Instance = new();
        public void Dispose() { }
    }

    private readonly record struct BufferResource(nint Buffer, nint ShaderView, int ByteWidth, bool IsDynamic, PreviewBufferKind Kind);
    private readonly record struct ComputeBufferResource(nint Buffer, nint ShaderView, nint UnorderedView);
    private readonly record struct AppendBufferResource(nint Buffer, nint ShaderView, nint AppendView, nint DrawArguments);
    private sealed class TextureResource(nint image, nint shaderView, nint renderView, nint depthView,
        nint unorderedView, PreviewTextureDesc desc, int dxgiFormat, nint sharedHandle, nint keyedMutex)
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
        public Dictionary<(int ArraySlice, int MipSlice), nint>? SubresourceRenderViews { get; set; }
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
