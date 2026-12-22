#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Pure Win32/EGL interop bridge between a Direct3D 11 shared texture (<c>HANDLE</c>)
/// and Avalonia's Windows ANGLE OpenGL ES context (<c>av_libglesv2.dll</c>).
/// Contains zero Avalonia UI imports so pure-service architecture tests remain clean.
/// </summary>
internal sealed unsafe class D3D11AngleInterop : IDisposable
{
    private const int EglFalse = 0;
    private const int EglTrue = 1;
    private const int EglSuccess = 0x3000;
    private const int EglAlphaSize = 0x3021;
    private const int EglBlueSize = 0x3022;
    private const int EglGreenSize = 0x3023;
    private const int EglRedSize = 0x3024;
    private const int EglSurfaceType = 0x3033;
    private const int EglPbufferBit = 0x0001;
    private const int EglNone = 0x3038;
    private const int EglBindToTextureRgba = 0x303A;
    private const int EglRenderableType = 0x3040;
    private const int EglOpenGlEs2Bit = 0x0004;
    private const int EglOpenGlEs3Bit = 0x0040;
    private const int EglExtensions = 0x3055;
    private const int EglHeight = 0x3056;
    private const int EglWidth = 0x3057;
    private const int EglTextureRgba = 0x305E;
    private const int EglTexture2D = 0x305F;
    private const int EglTextureFormat = 0x3080;
    private const int EglTextureTarget = 0x3081;
    private const int EglBackBuffer = 0x3084;

    private const uint EglD3dTexture2DShareHandleAngle = 0x3200;
    private const int EglDeviceExt = 0x322C;
    private const int EglD3d11DeviceAngle = 0x33A1;
    private const uint EglD3dTextureAngle = 0x33A3;

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    private static readonly Guid IidD3d11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly nint _display;
    private readonly nint _config;
    private readonly bool _supportsD3dTextureClientBuffer;
    private readonly bool _supportsD3dShareHandleClientBuffer;
    private readonly Dictionary<nint, SurfaceSyncState> _trackedSurfaces = new();

    private readonly delegate* unmanaged[Stdcall]<nint, int, nint*, int> _queryDisplayAttribExt;
    private readonly delegate* unmanaged[Stdcall]<nint, int, nint*, int> _queryDeviceAttribExt;
    private readonly delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int*, nint> _createPbufferFromClientBuffer;
    private readonly delegate* unmanaged[Stdcall]<nint, nint, int, int> _bindTexImage;
    private readonly delegate* unmanaged[Stdcall]<nint, nint, int, int> _releaseTexImage;
    private readonly delegate* unmanaged[Stdcall]<nint, nint, int> _destroySurface;
    private readonly delegate* unmanaged[Stdcall]<int> _getError;
    private readonly delegate* unmanaged[Stdcall]<nint> _getCurrentContext;
    private readonly delegate* unmanaged[Stdcall]<void> _glFlush;

    private int _activeAcquiredSurfaceCount;
    private bool _disposed;

    public D3D11AngleInterop() : this(displayOverride: 0)
    {
    }

    internal D3D11AngleInterop(nint displayOverride)
    {
        if (!OperatingSystem.IsWindows())
        {
            UnavailableReason = "ANGLE D3D11 texture interop is only supported on Windows.";
            return;
        }

        if (!TryAcquireAngleLibrary(out nint lib))
        {
            UnavailableReason = "Could not load av_libglesv2.dll.";
            return;
        }

        var getProcAddress = (delegate* unmanaged[Stdcall]<byte*, nint>)ResolveDirectExport(lib, "GetProcAddress");
        var getCurrentDisplay = (delegate* unmanaged[Stdcall]<nint>)ResolveEglProc(lib, getProcAddress, "GetCurrentDisplay");
        var queryString = (delegate* unmanaged[Stdcall]<nint, int, byte*>)ResolveEglProc(lib, getProcAddress, "QueryString");
        var queryDisplayAttribExt = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)ResolveEglProc(lib, getProcAddress, "QueryDisplayAttribEXT");
        var queryDeviceAttribExt = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)ResolveEglProc(lib, getProcAddress, "QueryDeviceAttribEXT");
        var queryDeviceStringExt = (delegate* unmanaged[Stdcall]<nint, int, byte*>)ResolveEglProc(lib, getProcAddress, "QueryDeviceStringEXT");
        var chooseConfig = (delegate* unmanaged[Stdcall]<nint, int*, nint*, int, int*, int>)ResolveEglProc(lib, getProcAddress, "ChooseConfig");
        var createPbuffer = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int*, nint>)ResolveEglProc(lib, getProcAddress, "CreatePbufferFromClientBuffer");
        var bindTexImage = (delegate* unmanaged[Stdcall]<nint, nint, int, int>)ResolveEglProc(lib, getProcAddress, "BindTexImage");
        var releaseTexImage = (delegate* unmanaged[Stdcall]<nint, nint, int, int>)ResolveEglProc(lib, getProcAddress, "ReleaseTexImage");
        var destroySurface = (delegate* unmanaged[Stdcall]<nint, nint, int>)ResolveEglProc(lib, getProcAddress, "DestroySurface");
        var getError = (delegate* unmanaged[Stdcall]<int>)ResolveEglProc(lib, getProcAddress, "GetError");

        if (getCurrentDisplay == null || queryString == null || queryDisplayAttribExt == null ||
            queryDeviceAttribExt == null || chooseConfig == null || createPbuffer == null ||
            bindTexImage == null || releaseTexImage == null || destroySurface == null)
        {
            UnavailableReason = "Required EGL entry points were not found in av_libglesv2.dll.";
            return;
        }

        nint display = displayOverride != 0 ? displayOverride : getCurrentDisplay();
        if (display == 0)
        {
            UnavailableReason = "No active EGL display on the current thread.";
            return;
        }

        string? clientExts = ReadAnsiString(queryString(0, EglExtensions));
        string? displayExts = ReadAnsiString(queryString(display, EglExtensions));

        bool supportsD3dTextureClientBuffer = HasExtension(displayExts, "EGL_ANGLE_d3d_texture_client_buffer");
        bool supportsD3dShareHandleClientBuffer = HasExtension(displayExts, "EGL_ANGLE_d3d_share_handle_client_buffer");
        if (!supportsD3dTextureClientBuffer && !supportsD3dShareHandleClientBuffer)
        {
            UnavailableReason = "EGL display does not support EGL_ANGLE_d3d_texture_client_buffer or EGL_ANGLE_d3d_share_handle_client_buffer.";
            return;
        }
        if (!HasExtension(clientExts, "EGL_EXT_device_query") && !HasExtension(displayExts, "EGL_EXT_device_query"))
        {
            UnavailableReason = "EGL implementation does not support EGL_EXT_device_query.";
            return;
        }

        nint eglDevice = 0;
        if (queryDisplayAttribExt(display, EglDeviceExt, &eglDevice) == EglFalse || eglDevice == 0)
        {
            LastEglError = getError != null ? getError() : EglSuccess;
            UnavailableReason = "eglQueryDisplayAttribEXT(EGL_DEVICE_EXT) failed.";
            return;
        }

        if (queryDeviceStringExt != null)
        {
            string? deviceExts = ReadAnsiString(queryDeviceStringExt(eglDevice, EglExtensions));
            if (!HasExtension(deviceExts, "EGL_ANGLE_device_d3d11"))
            {
                UnavailableReason = "EGL device does not support EGL_ANGLE_device_d3d11.";
                return;
            }
        }
        else
        {
            nint probeD3dDevice = 0;
            if (queryDeviceAttribExt(eglDevice, EglD3d11DeviceAngle, &probeD3dDevice) == EglFalse || probeD3dDevice == 0)
            {
                LastEglError = getError != null ? getError() : EglSuccess;
                UnavailableReason = "EGL device does not expose a Direct3D 11 device.";
                return;
            }
        }

        nint config = ChooseSharedTextureConfig(display, chooseConfig);
        if (config == 0)
        {
            LastEglError = getError != null ? getError() : EglSuccess;
            UnavailableReason = "No compatible 8-8-8-8 Pbuffer EGLConfig with EGL_BIND_TO_TEXTURE_RGBA was found.";
            return;
        }

        _display = display;
        _config = config;
        _queryDisplayAttribExt = queryDisplayAttribExt;
        _queryDeviceAttribExt = queryDeviceAttribExt;
        _createPbufferFromClientBuffer = createPbuffer;
        _bindTexImage = bindTexImage;
        _releaseTexImage = releaseTexImage;
        _destroySurface = destroySurface;
        _getError = getError;
        _getCurrentContext = (delegate* unmanaged[Stdcall]<nint>)ResolveEglProc(lib, getProcAddress, "GetCurrentContext");
        _glFlush = (delegate* unmanaged[Stdcall]<void>)ResolveGlProc(lib, getProcAddress, "glFlush");
        _supportsD3dTextureClientBuffer = supportsD3dTextureClientBuffer;
        _supportsD3dShareHandleClientBuffer = supportsD3dShareHandleClientBuffer;
        SupportsKeyedMutex = HasExtension(displayExts, "EGL_ANGLE_keyed_mutex");
        IsAvailable = true;
    }

    public bool IsAvailable { get; }
    public bool SupportsKeyedMutex { get; }
    public nint Display => _display;
    public int LastEglError { get; private set; } = EglSuccess;
    public string? UnavailableReason { get; }
    internal int ActiveAcquiredSurfaceCount => Volatile.Read(ref _activeAcquiredSurfaceCount);

    public static bool TryCreate(out D3D11AngleInterop? interop)
    {
        var candidate = new D3D11AngleInterop();
        if (candidate.IsAvailable)
        {
            interop = candidate;
            return true;
        }
        candidate.Dispose();
        interop = null;
        return false;
    }

    public bool TryQueryAdapterLuid(out long adapterLuid)
    {
        adapterLuid = 0;
        if (!IsAvailable || _disposed || _display == 0 ||
            _queryDisplayAttribExt == null || _queryDeviceAttribExt == null)
        {
            return false;
        }

        nint eglDevice = 0;
        if (_queryDisplayAttribExt(_display, EglDeviceExt, &eglDevice) == EglFalse || eglDevice == 0)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
            return false;
        }

        // EGL_ANGLE_device_d3d returns a borrowed ID3D11Device* (must not be Released).
        nint d3d11Device = 0;
        if (_queryDeviceAttribExt(eglDevice, EglD3d11DeviceAngle, &d3d11Device) == EglFalse || d3d11Device == 0)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
            return false;
        }

        Guid dxgiDeviceIid = IidDxgiDevice;
        nint dxgiDevice = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(d3d11Device, 0))(
            d3d11Device, &dxgiDeviceIid, &dxgiDevice);
        if (hr < 0 || dxgiDevice == 0)
        {
            return false;
        }

        nint adapter = 0;
        try
        {
            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiDevice, 7))(dxgiDevice, &adapter);
            if (hr < 0 || adapter == 0)
            {
                return false;
            }

            DxgiAdapterDesc desc = default;
            hr = ((delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc*, int>)Slot(adapter, 8))(adapter, &desc);
            if (hr < 0)
            {
                return false;
            }

            adapterLuid = ((long)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
            return true;
        }
        finally
        {
            ReleaseCom(adapter);
            ReleaseCom(dxgiDevice);
        }
    }

    public bool TryWrapSharedTexture(nint shareHandle, int width, int height, out nint eglSurface)
    {
        eglSurface = 0;
        if (!IsAvailable || _disposed || shareHandle == 0 || width <= 0 || height <= 0 ||
            _display == 0 || _config == 0 || _createPbufferFromClientBuffer == null)
        {
            return false;
        }

        // Preferred path for D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX textures:
        // Open the shared handle ONCE on ANGLE's D3D11 device so ANGLE binds the exact same
        // ID3D11Texture2D whose IDXGIKeyedMutex we acquire/release around BindTexImage/ReleaseTexImage.
        if (_supportsD3dTextureClientBuffer &&
            TryOpenSharedTextureOnAngleDevice(shareHandle, out nint angleTexture, out nint angleKeyedMutex))
        {
            int* texAttribs = stackalloc int[]
            {
                EglTextureFormat, EglTextureRgba,
                EglTextureTarget, EglTexture2D,
                EglNone
            };
            nint texSurface = _createPbufferFromClientBuffer(
                _display,
                EglD3dTextureAngle,
                angleTexture,
                _config,
                texAttribs);
            if (texSurface != 0)
            {
                _trackedSurfaces[texSurface] = new SurfaceSyncState(angleTexture, angleKeyedMutex);
                eglSurface = texSurface;
                LastEglError = EglSuccess;
                return true;
            }
            ReleaseCom(angleKeyedMutex);
            ReleaseCom(angleTexture);
        }

        // Fallback path: wrap the DXGI share handle directly via EGL_ANGLE_d3d_share_handle_client_buffer.
        if (!_supportsD3dShareHandleClientBuffer)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
            return false;
        }

        int* attribs = stackalloc int[]
        {
            EglWidth, width,
            EglHeight, height,
            EglTextureFormat, EglTextureRgba,
            EglTextureTarget, EglTexture2D,
            EglNone
        };

        nint surface = _createPbufferFromClientBuffer(
            _display,
            EglD3dTexture2DShareHandleAngle,
            shareHandle,
            _config,
            attribs);
        if (surface == 0)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
            return false;
        }

        _trackedSurfaces[surface] = new SurfaceSyncState(0, 0);
        eglSurface = surface;
        LastEglError = EglSuccess;
        return true;
    }

    public bool BindTexImage(nint eglSurface) => BindTexImage(eglSurface, timeoutMs: 0u, out _);

    public bool BindTexImage(nint eglSurface, out bool busy) => BindTexImage(eglSurface, timeoutMs: 0u, out busy);

    public bool BindTexImage(nint eglSurface, uint timeoutMs, out bool busy)
    {
        busy = false;
        if (!IsAvailable || _disposed || eglSurface == 0 || _display == 0 || _bindTexImage == null)
        {
            return false;
        }

        SurfaceSyncState? syncState = null;
        bool acquiredHere = false;
        if (_trackedSurfaces.TryGetValue(eglSurface, out syncState))
        {
            if (syncState.IsAcquired)
            {
                return false;
            }
            if (syncState.KeyedMutex != 0)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(syncState.KeyedMutex, 8))(
                    syncState.KeyedMutex, 0UL, timeoutMs);
                if (hr != 0)
                {
                    busy = hr == 0x102; // WAIT_TIMEOUT
                    return false;
                }
                syncState.IsAcquired = true;
                Interlocked.Increment(ref _activeAcquiredSurfaceCount);
                acquiredHere = true;
            }
        }

        int ok = _bindTexImage(_display, eglSurface, EglBackBuffer);
        if (ok == EglFalse)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
            if (acquiredHere && syncState != null && syncState.KeyedMutex != 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(syncState.KeyedMutex, 9))(syncState.KeyedMutex, 0UL);
                syncState.IsAcquired = false;
                Interlocked.Decrement(ref _activeAcquiredSurfaceCount);
            }
            return false;
        }
        return true;
    }

    public bool ReleaseTexImage(nint eglSurface)
    {
        if (!IsAvailable || _disposed || eglSurface == 0 || _display == 0 || _releaseTexImage == null)
        {
            return false;
        }

        // Flush pending GLES commands that sampled the shared texture while it is still bound
        // and while ANGLE's IDXGIKeyedMutex is still held.
        if (_glFlush != null)
        {
            _glFlush();
        }

        int ok = _releaseTexImage(_display, eglSurface, EglBackBuffer);
        if (ok == EglFalse)
        {
            LastEglError = _getError != null ? _getError() : EglSuccess;
        }

        if (_trackedSurfaces.TryGetValue(eglSurface, out var syncState) && syncState.KeyedMutex != 0 && syncState.IsAcquired)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(syncState.KeyedMutex, 9))(syncState.KeyedMutex, 0UL);
            syncState.IsAcquired = false;
            Interlocked.Decrement(ref _activeAcquiredSurfaceCount);
        }

        return ok != EglFalse;
    }

    public void DestroySurface(nint eglSurface)
    {
        if (eglSurface == 0 || _display == 0 || _destroySurface == null)
        {
            return;
        }
        if (_trackedSurfaces.Remove(eglSurface, out var syncState))
        {
            ReleaseAcquiredSurface(eglSurface, syncState, decrementCounter: true);
            _ = _destroySurface(_display, eglSurface);
            ReleaseCom(syncState.KeyedMutex);
            ReleaseCom(syncState.AngleTexture);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_display != 0 && _destroySurface != null && _trackedSurfaces.Count > 0)
        {
            foreach (var (surface, syncState) in _trackedSurfaces)
            {
                if (surface != 0)
                {
                    ReleaseAcquiredSurface(surface, syncState, decrementCounter: false);
                    _ = _destroySurface(_display, surface);
                }
                else if (syncState.KeyedMutex != 0 && syncState.IsAcquired)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(syncState.KeyedMutex, 9))(syncState.KeyedMutex, 0UL);
                    syncState.IsAcquired = false;
                }
                ReleaseCom(syncState.KeyedMutex);
                ReleaseCom(syncState.AngleTexture);
            }
        }
        Volatile.Write(ref _activeAcquiredSurfaceCount, 0);
        _trackedSurfaces.Clear();
    }

    private void ReleaseAcquiredSurface(nint eglSurface, SurfaceSyncState syncState, bool decrementCounter)
    {
        if (syncState.KeyedMutex == 0 || !syncState.IsAcquired)
        {
            return;
        }

        // Flush pending GLES draws and unbind the client buffer while the keyed mutex is still held,
        // whenever an EGL context is current on this thread.
        bool canIssueGlCalls = _getCurrentContext != null && _getCurrentContext() != 0;
        if (canIssueGlCalls)
        {
            if (_glFlush != null)
            {
                _glFlush();
            }
            if (_releaseTexImage != null && _releaseTexImage(_display, eglSurface, EglBackBuffer) == EglFalse)
            {
                LastEglError = _getError != null ? _getError() : EglSuccess;
            }
        }

        _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(syncState.KeyedMutex, 9))(syncState.KeyedMutex, 0UL);
        syncState.IsAcquired = false;
        if (decrementCounter)
        {
            Interlocked.Decrement(ref _activeAcquiredSurfaceCount);
        }
    }

    private bool TryOpenSharedTextureOnAngleDevice(nint shareHandle, out nint angleTexture, out nint angleKeyedMutex)
    {
        angleTexture = 0;
        angleKeyedMutex = 0;
        if (_display == 0 || _queryDisplayAttribExt == null || _queryDeviceAttribExt == null)
        {
            return false;
        }

        nint eglDevice = 0;
        if (_queryDisplayAttribExt(_display, EglDeviceExt, &eglDevice) == EglFalse || eglDevice == 0)
        {
            return false;
        }

        nint d3d11Device = 0;
        if (_queryDeviceAttribExt(eglDevice, EglD3d11DeviceAngle, &d3d11Device) == EglFalse || d3d11Device == 0)
        {
            return false;
        }

        // ID3D11Device::OpenSharedResource is vtable slot 28.
        Guid texIid = IidD3d11Texture2D;
        nint tex = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Slot(d3d11Device, 28))(
            d3d11Device, shareHandle, &texIid, &tex);
        if (hr < 0 || tex == 0)
        {
            return false;
        }

        Guid mutexIid = IidDxgiKeyedMutex;
        nint mutex = 0;
        int mutexHr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(tex, 0))(tex, &mutexIid, &mutex);
        if (mutexHr < 0)
        {
            mutex = 0;
        }

        angleTexture = tex;
        angleKeyedMutex = mutex;
        return true;
    }

    private static nint ResolveGlProc(nint lib, delegate* unmanaged[Stdcall]<byte*, nint> getProcAddress, string name)
    {
        if (NativeLibrary.TryGetExport(lib, name, out nint addr) && addr != 0)
        {
            return addr;
        }
        if (getProcAddress == null)
        {
            return 0;
        }
        int len = Encoding.ASCII.GetByteCount(name);
        Span<byte> utf8 = len < 64 ? stackalloc byte[len + 1] : new byte[len + 1];
        Encoding.ASCII.GetBytes(name, utf8);
        utf8[len] = 0;
        fixed (byte* ptr = utf8)
        {
            return getProcAddress(ptr);
        }
    }

    private sealed class SurfaceSyncState(nint angleTexture, nint keyedMutex)
    {
        public nint AngleTexture { get; } = angleTexture;
        public nint KeyedMutex { get; } = keyedMutex;
        public bool IsAcquired { get; set; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetModuleHandleW(string moduleName);

    private static bool TryAcquireAngleLibrary(out nint handle)
    {
        // Reuse the already-loaded av_libglesv2.dll module when Avalonia has initialized ANGLE
        // so we share its thread-local current EGL display/context state.
        handle = GetModuleHandleW("av_libglesv2.dll");
        if (handle != 0)
        {
            return true;
        }
        if (NativeLibrary.TryLoad("av_libglesv2.dll", typeof(D3D11AngleInterop).Assembly, null, out handle))
        {
            return true;
        }
        return NativeLibrary.TryLoad("av_libglesv2.dll", out handle);
    }

    private static nint ResolveDirectExport(nint lib, string suffix)
    {
        if (NativeLibrary.TryGetExport(lib, "EGL_" + suffix, out nint addr) && addr != 0)
        {
            return addr;
        }
        if (NativeLibrary.TryGetExport(lib, "egl" + suffix, out addr) && addr != 0)
        {
            return addr;
        }
        return 0;
    }

    private static nint ResolveEglProc(nint lib, delegate* unmanaged[Stdcall]<byte*, nint> getProcAddress, string suffix)
    {
        nint addr = ResolveDirectExport(lib, suffix);
        if (addr != 0)
        {
            return addr;
        }
        if (getProcAddress == null)
        {
            return 0;
        }

        string name = "egl" + suffix;
        int len = Encoding.ASCII.GetByteCount(name);
        Span<byte> utf8 = len < 64 ? stackalloc byte[len + 1] : new byte[len + 1];
        Encoding.ASCII.GetBytes(name, utf8);
        utf8[len] = 0;
        fixed (byte* ptr = utf8)
        {
            return getProcAddress(ptr);
        }
    }

    private static nint ChooseSharedTextureConfig(
        nint display,
        delegate* unmanaged[Stdcall]<nint, int*, nint*, int, int*, int> chooseConfig)
    {
        if (TryChooseConfig(display, chooseConfig, EglOpenGlEs3Bit, out nint config))
        {
            return config;
        }
        return TryChooseConfig(display, chooseConfig, EglOpenGlEs2Bit, out config) ? config : 0;
    }

    private static bool TryChooseConfig(
        nint display,
        delegate* unmanaged[Stdcall]<nint, int*, nint*, int, int*, int> chooseConfig,
        int renderableTypeBit,
        out nint config)
    {
        int* attribs = stackalloc int[]
        {
            EglSurfaceType, EglPbufferBit,
            EglRenderableType, renderableTypeBit,
            EglRedSize, 8,
            EglGreenSize, 8,
            EglBlueSize, 8,
            EglAlphaSize, 8,
            EglBindToTextureRgba, EglTrue,
            EglNone
        };

        nint selected = 0;
        int numConfigs = 0;
        if (chooseConfig(display, attribs, &selected, 1, &numConfigs) != EglFalse && numConfigs > 0 && selected != 0)
        {
            config = selected;
            return true;
        }
        config = 0;
        return false;
    }

    private static string? ReadAnsiString(byte* ptr) =>
        ptr == null ? null : Marshal.PtrToStringUTF8((nint)ptr);

    internal static bool HasExtension(string? extensions, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(extensions) || string.IsNullOrWhiteSpace(requiredExtension))
        {
            return false;
        }

        ReadOnlySpan<char> span = extensions.AsSpan();
        ReadOnlySpan<char> target = requiredExtension.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            if (i > start && span.Slice(start, i - start).Equals(target, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void* Slot(nint owner, int index) => (*(void***)owner)[index];

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr != 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(comPtr, 2))(comPtr);
        }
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
}
