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

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");

    // Slots are from the Windows SDK definitions of ID3D11Device, ID3D11DeviceContext, and ID3D11DeviceContext1.
    private readonly nint _device;
    private readonly nint _context;
    private readonly nint _context1;
    private readonly bool _supportsMapNoOverwriteSrv;
    private bool _disposed;

    internal nint Device => _device;
    internal nint Context => _context;
    internal nint Context1 => _context1;
    internal bool SupportsMapNoOverwriteSrv => _supportsMapNoOverwriteSrv;
    internal long AdapterLuid { get; }
    internal PreviewDeviceCapabilities Capabilities { get; }
    internal bool LastDisposeTrimmedDxgi { get; private set; }

    internal D3D11Hardware(long? preferredAdapterLuid, bool singleThreaded)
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
        catch
        {
            Release(_context1);
            Release(_context);
            Release(_device);
            throw;
        }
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

    private static long QueryDeviceAdapterLuid(nint device)
    {
        Guid dxgiDeviceIid = IidDxgiDevice;
        nint dxgiDevice = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(device, 0))(device, &dxgiDeviceIid, &dxgiDevice) < 0 || dxgiDevice == 0)
        {
            Release(dxgiDevice);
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

    private bool SupportsVertexRenderTargetArrayIndex()
    {
        const uint options3 = 15; // D3D11_FEATURE_D3D11_OPTIONS3
        uint supported = 0;
        var check = (delegate* unmanaged[Stdcall]<nint, uint, void*, uint, int>)Slot(_device, 33);
        return check(_device, options3, &supported, sizeof(uint)) >= 0 && supported != 0;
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
        TrimDxgiDevice();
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
