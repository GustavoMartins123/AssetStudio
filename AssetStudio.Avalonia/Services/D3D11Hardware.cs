using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Sole owner of the DXGI adapter selection and D3D11 device/context references.
/// Borrowers release all device children before disposing this owner.
/// </summary>
internal sealed unsafe class D3D11Hardware : IDisposable
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    private const uint CreateDeviceSingleThreaded = 0x1u, CreateDeviceBgraSupport = 0x20u;
    private const uint DxgiAdapterFlagSoftware = 2u;
    private const uint FeatureD3D11Options = 5u;
    private const uint FeatureArchitectureInfo = 6u;
    private const uint FeatureD3D11Options2 = 14u;
    private const uint FeatureD3D11Options3 = 15u;
    private const uint DxgiMemorySegmentGroupLocal = 0u;
    private const uint DxgiMemorySegmentGroupNonLocal = 1u;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");
    private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private static readonly Guid IidDxgiAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    // Slots are from the Windows SDK definitions of ID3D11Device, ID3D11DeviceContext, ID3D11DeviceContext1,
    // IDXGIDevice, IDXGIDevice3, IDXGIAdapter1, and IDXGIAdapter3.
    private readonly nint _device;
    private readonly nint _context;
    private readonly nint _context1;
    private readonly nint _adapter3;
    private readonly bool _supportsMapNoOverwriteSrv;
    private readonly string _adapterName;
    private readonly long _dedicatedVideoMemoryBytes;
    private readonly long _sharedSystemMemoryBytes;
    private readonly GpuMemoryArchitecture _architecture;
    private readonly bool _tileBasedDeferredRenderer;
    private bool _disposed;

    internal nint Device => _device;
    internal nint Context => _context;
    internal nint Context1 => _context1;
    internal bool SupportsMapNoOverwriteSrv => _supportsMapNoOverwriteSrv;
    internal long AdapterLuid { get; }
    internal string AdapterName => _adapterName;

    internal long? QueryDriverVersion()
    {
        if (_adapter3 == 0 || _disposed) return null;
        Guid iid = IidDxgiDevice;
        long version = 0;
        // IDXGIAdapter::CheckInterfaceSupport accepts IID_IDXGIDevice on Direct3D 11.
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, long*, int>)Slot(_adapter3, 9))(_adapter3, &iid, &version);
        return hr >= 0 && version != 0 ? version : null;
    }
    internal long DedicatedVideoMemoryBytes => _dedicatedVideoMemoryBytes;
    internal long SharedSystemMemoryBytes => _sharedSystemMemoryBytes;
    internal GpuMemoryArchitecture Architecture => _architecture;
    internal bool IsTileBasedDeferredRenderer => _tileBasedDeferredRenderer;
    internal PreviewDeviceCapabilities Capabilities { get; }
    internal bool LastDisposeTrimmedDxgi { get; private set; }

    internal D3D11Hardware(long? preferredAdapterLuid, bool singleThreaded, bool forceSoftware)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Direct3D 11 shader preview requires Windows.");
        }

        uint createFlags = CreateDeviceBgraSupport | (singleThreaded ? CreateDeviceSingleThreaded : 0u);
        nint device = 0;
        nint context = 0;
        if (!forceSoftware && preferredAdapterLuid.HasValue && TryFindAdapterByLuid(preferredAdapterLuid.Value, out nint matchedAdapter))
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
            const uint hardwareDriver = 1, warpDriver = 5;
            int result = D3D11CreateDevice(0, forceSoftware ? warpDriver : hardwareDriver, 0, createFlags,
                null, 0, 7 /* SDK version */, &device, null, &context);
            if (result < 0 || device == 0 || context == 0)
            {
                Release(context);
                Release(device);
                Check(result, forceSoftware ? "create the WARP device" : "create the hardware device");
                throw new InvalidOperationException("Direct3D 11 did not return a device and context.");
            }
        }

        _device = device;
        _context = context;
        try
        {
            _context1 = QueryDeviceContext1(context);
            bool supportsCbOffsetting = false;
            bool supportsMapNoOverwriteCb = false;
            bool supportsMapNoOverwriteSrv = false;
            if (_context1 != 0)
            {
                QueryD3D11Options(out supportsCbOffsetting, out supportsMapNoOverwriteCb, out supportsMapNoOverwriteSrv);
            }
            _supportsMapNoOverwriteSrv = _context1 != 0 && supportsMapNoOverwriteSrv;

            QueryD3D11Options2(out bool unifiedMemoryArchitecture);
            _tileBasedDeferredRenderer = QueryArchitectureInfo();

            QueryAdapterDetails(
                _device,
                out _adapter3,
                out bool hasAdapterDesc,
                out long adapterLuid,
                out string adapterName,
                out uint vendorId,
                out uint deviceId,
                out uint adapterFlags,
                out long dedicatedVideoMemoryBytes,
                out long sharedSystemMemoryBytes);
            AdapterLuid = adapterLuid;
            _adapterName = adapterName;
            _dedicatedVideoMemoryBytes = dedicatedVideoMemoryBytes;
            _sharedSystemMemoryBytes = sharedSystemMemoryBytes;

            bool isSoftware = hasAdapterDesc && ((adapterFlags & DxgiAdapterFlagSoftware) != 0
                || (vendorId == 0x1414u && deviceId == 0x008Cu));
            if (forceSoftware && (!isSoftware || preferredAdapterLuid is long requested && requested != adapterLuid))
                throw new InvalidOperationException($"The WARP device does not match the requested adapter ({preferredAdapterLuid}).");
            _architecture = !hasAdapterDesc
                ? GpuMemoryArchitecture.Unknown
                : isSoftware
                    ? GpuMemoryArchitecture.Software
                    : (unifiedMemoryArchitecture || dedicatedVideoMemoryBytes == 0L
                        ? GpuMemoryArchitecture.UnifiedMemory
                        : GpuMemoryArchitecture.Discrete);

            Capabilities = new PreviewDeviceCapabilities(
                SupportsCompute: true,
                SupportsAppendBuffer: true,
                SupportsVertexRenderTargetArrayIndex: SupportsVertexRenderTargetArrayIndex(),
                SupportsClipControlZeroToOne: true,
                SupportsS3tc: true,
                SupportsRgtc: true,
                SupportsBptc: true,
                MaxMsaaSamples: 4,
                IsSoftwareRenderer: isSoftware,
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
                SupportsIndexBufferOffset: true,
                MaxTexture2DDimension: QueryMaxTexture2DDimension(_device));
        }
        catch
        {
            Release(_adapter3);
            Release(_context1);
            Release(_context);
            Release(_device);
            throw;
        }
    }

    private static int QueryMaxTexture2DDimension(nint device)
    {
        uint featureLevel = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(device, 37))(device);
        return featureLevel switch
        {
            >= 0xB000u => 16384,
            >= 0xA000u => 8192,
            >= 0x9300u => 4096,
            _ => 2048
        };
    }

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
        D3D11OptionsData options = default;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        if (check(_device, FeatureD3D11Options, &options, (uint)sizeof(D3D11OptionsData)) >= 0)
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

    private void QueryD3D11Options2(out bool unifiedMemoryArchitecture)
    {
        D3D11Options2Data options2 = default;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        if (check(_device, FeatureD3D11Options2, &options2, (uint)sizeof(D3D11Options2Data)) >= 0)
        {
            unifiedMemoryArchitecture = options2.UnifiedMemoryArchitecture != 0;
            return;
        }
        unifiedMemoryArchitecture = false;
    }

    private bool QueryArchitectureInfo()
    {
        D3D11ArchitectureInfoData info = default;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        return check(_device, FeatureArchitectureInfo, &info, (uint)sizeof(D3D11ArchitectureInfoData)) >= 0
            && info.TileBasedDeferredRenderer != 0;
    }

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
            Release(factory);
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
                    Release(adapter);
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

    private static void QueryAdapterDetails(
        nint device,
        out nint adapter3,
        out bool hasAdapterDesc,
        out long adapterLuid,
        out string adapterName,
        out uint vendorId,
        out uint deviceId,
        out uint adapterFlags,
        out long dedicatedVideoMemoryBytes,
        out long sharedSystemMemoryBytes)
    {
        adapter3 = 0;
        hasAdapterDesc = false;
        adapterLuid = 0L;
        adapterName = string.Empty;
        vendorId = 0u;
        deviceId = 0u;
        adapterFlags = 0u;
        dedicatedVideoMemoryBytes = 0L;
        sharedSystemMemoryBytes = 0L;

        Guid dxgiDeviceIid = IidDxgiDevice;
        nint dxgiDevice = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(device, 0))(device, &dxgiDeviceIid, &dxgiDevice) < 0 || dxgiDevice == 0)
        {
            Release(dxgiDevice);
            return;
        }

        nint adapter = 0;
        nint adapter1 = 0;
        nint queriedAdapter3 = 0;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiDevice, 7))(dxgiDevice, &adapter) < 0 || adapter == 0)
            {
                return;
            }

            Guid iid3 = IidDxgiAdapter3;
            int hr3 = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(adapter, 0))(adapter, &iid3, &queriedAdapter3);
            if (hr3 >= 0 && queriedAdapter3 != 0)
            {
                DxgiAdapterDesc1 desc1 = default;
                if (((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)Slot(queriedAdapter3, 10))(queriedAdapter3, &desc1) >= 0)
                {
                    hasAdapterDesc = true;
                    adapterName = ReadDescription(desc1.Description);
                    vendorId = desc1.VendorId;
                    deviceId = desc1.DeviceId;
                    adapterFlags = desc1.Flags;
                    dedicatedVideoMemoryBytes = ClampToLong(desc1.DedicatedVideoMemory);
                    sharedSystemMemoryBytes = ClampToLong(desc1.SharedSystemMemory);
                    adapterLuid = ((long)desc1.AdapterLuidHigh << 32) | desc1.AdapterLuidLow;
                }
                adapter3 = queriedAdapter3;
                queriedAdapter3 = 0;
                return;
            }

            Guid iid1 = IidDxgiAdapter1;
            int hr1 = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(adapter, 0))(adapter, &iid1, &adapter1);
            if (hr1 >= 0 && adapter1 != 0)
            {
                DxgiAdapterDesc1 desc1 = default;
                if (((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)Slot(adapter1, 10))(adapter1, &desc1) >= 0)
                {
                    hasAdapterDesc = true;
                    adapterName = ReadDescription(desc1.Description);
                    vendorId = desc1.VendorId;
                    deviceId = desc1.DeviceId;
                    adapterFlags = desc1.Flags;
                    dedicatedVideoMemoryBytes = ClampToLong(desc1.DedicatedVideoMemory);
                    sharedSystemMemoryBytes = ClampToLong(desc1.SharedSystemMemory);
                    adapterLuid = ((long)desc1.AdapterLuidHigh << 32) | desc1.AdapterLuidLow;
                }
                return;
            }

            DxgiAdapterDesc desc = default;
            if (((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc*, int>)Slot(adapter, 8))(adapter, &desc) >= 0)
            {
                hasAdapterDesc = true;
                adapterName = ReadDescription(desc.Description);
                vendorId = desc.VendorId;
                deviceId = desc.DeviceId;
                dedicatedVideoMemoryBytes = ClampToLong(desc.DedicatedVideoMemory);
                sharedSystemMemoryBytes = ClampToLong(desc.SharedSystemMemory);
                adapterLuid = ((long)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
            }
        }
        finally
        {
            Release(queriedAdapter3);
            Release(adapter1);
            Release(adapter);
            Release(dxgiDevice);
        }
    }

    private static string ReadDescription(ushort* description)
    {
        if (description == null)
        {
            return string.Empty;
        }
        int length = 0;
        while (length < 128 && description[length] != 0)
        {
            length++;
        }
        return length > 0 ? new string((char*)description, 0, length) : string.Empty;
    }

    private static long ClampToLong(ulong value) =>
        value > (ulong)long.MaxValue ? long.MaxValue : (long)value;

    internal GpuMemoryBudgetInfo QueryMemoryBudget()
    {
        if (_disposed)
        {
            return GpuMemoryBudgetInfo.Unavailable("Direct3D 11", GpuBackendKind.Direct3D11);
        }

        if (_adapter3 != 0)
        {
            var queryVideoMemoryInfo = (delegate* unmanaged[Stdcall]<nint, uint, uint, DxgiQueryVideoMemoryInfo*, int>)Slot(_adapter3, 14);
            DxgiQueryVideoMemoryInfo localInfo = default;
            DxgiQueryVideoMemoryInfo nonLocalInfo = default;
            bool localOk = queryVideoMemoryInfo(_adapter3, 0u, DxgiMemorySegmentGroupLocal, &localInfo) >= 0;
            bool nonLocalOk = queryVideoMemoryInfo(_adapter3, 0u, DxgiMemorySegmentGroupNonLocal, &nonLocalInfo) >= 0;
            if (localOk)
            {
                long localBudget = ClampToLong(localInfo.Budget);
                long localUsage = ClampToLong(localInfo.CurrentUsage);
                long nonLocalBudget = nonLocalOk ? ClampToLong(nonLocalInfo.Budget) : 0L;
                long nonLocalUsage = nonLocalOk ? ClampToLong(nonLocalInfo.CurrentUsage) : 0L;
                long overlap = _architecture == GpuMemoryArchitecture.UnifiedMemory ? localUsage : 0L;
                return new GpuMemoryBudgetInfo(
                    BackendKind: GpuBackendKind.Direct3D11,
                    BackendName: "Direct3D 11",
                    AdapterName: _adapterName,
                    AdapterLuid: AdapterLuid,
                    Architecture: _architecture,
                    BudgetQuerySupported: true,
                    BudgetSource: "IDXGIAdapter3.QueryVideoMemoryInfo",
                    LocalBudgetBytes: localBudget,
                    LocalUsageBytes: localUsage,
                    DedicatedVideoMemoryBytes: _dedicatedVideoMemoryBytes,
                    NonLocalBudgetBytes: nonLocalBudget,
                    NonLocalUsageBytes: nonLocalUsage,
                    SharedSystemMemoryBytes: _sharedSystemMemoryBytes,
                    SystemRamOverlapBytes: overlap,
                    CapturedUtc: DateTimeOffset.UtcNow);
            }
        }

        return new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.Direct3D11,
            BackendName: "Direct3D 11",
            AdapterName: _adapterName,
            AdapterLuid: AdapterLuid,
            Architecture: _architecture,
            BudgetQuerySupported: false,
            BudgetSource: "DXGI_ADAPTER_DESC1",
            LocalBudgetBytes: 0L,
            LocalUsageBytes: 0L,
            DedicatedVideoMemoryBytes: _dedicatedVideoMemoryBytes,
            NonLocalBudgetBytes: 0L,
            NonLocalUsageBytes: 0L,
            SharedSystemMemoryBytes: _sharedSystemMemoryBytes,
            SystemRamOverlapBytes: 0L,
            CapturedUtc: DateTimeOffset.UtcNow);
    }

    private bool SupportsVertexRenderTargetArrayIndex()
    {
        uint supported = 0;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        return check(_device, FeatureD3D11Options3, &supported, sizeof(uint)) >= 0 && supported != 0;
    }

    internal bool TrimDxgiDevice()
    {
        if (_device == 0)
        {
            return false;
        }
        Guid iid = IidDxgiDevice3;
        nint dxgiDevice3 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(_device, 0))(_device, &iid, &dxgiDevice3);
        if (hr >= 0 && dxgiDevice3 != 0)
        {
            try
            {
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(dxgiDevice3, 17))(dxgiDevice3);
                return true;
            }
            finally
            {
                Release(dxgiDevice3);
            }
        }
        Release(dxgiDevice3);
        return false;
    }

    internal void ClearState()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 110))(_context);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // D3D11 retains in-flight references. Flush deferred destruction only
        // during teardown, never wait for a GPU event or stall a frame here.
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 111))(_context);
        Release(_context1);
        Release(_context);
        LastDisposeTrimmedDxgi = TrimDxgiDevice();
        Release(_adapter3);
        Release(_device);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Options2Data
    {
        public int PSSpecifiedStencilRefSupported;
        public int TypedUavLoadAdditionalFormats;
        public int RovsSupported;
        public int ConservativeRasterizationTier;
        public int TiledResourcesTier;
        public int MapOnDefaultTextures;
        public int StandardSwizzle;
        public int UnifiedMemoryArchitecture;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11ArchitectureInfoData
    {
        public int TileBasedDeferredRenderer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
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
