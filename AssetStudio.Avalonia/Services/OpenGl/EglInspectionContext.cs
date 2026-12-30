using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal enum EglDriver { Native, AngleD3D11, AngleVulkan }
internal sealed record EglInspectionProfile(GlslEsProfile Language, EglDriver Driver)
{
    public override string ToString() => $"GLES {(Language == GlslEsProfile.Es300 ? "3.0" : "3.1")} · {Driver switch
    {
        EglDriver.AngleD3D11 => "ANGLE / D3D11",
        EglDriver.AngleVulkan => "ANGLE / Vulkan",
        _ => "EGL"
    }}";
}

// EGL 1.5 §§3.4–3.7. A private context and pbuffer isolate every diagnostic from
// the application's GL state. Never terminate a display shared with the compositor.
internal sealed unsafe class EglInspectionContext : IDisposable
{
    private const int None = 0x3038;
    private readonly nint _library;
    private readonly uint _previousApi;
    private readonly nint _previousDisplay, _previousRead, _previousDraw, _previousContext;
    private nint _display, _surface, _context;
    private bool _bound, _disposed;
    internal string Description { get; private set; } = "";
    internal int ColorTargets { get; private set; }
    internal int Attributes { get; private set; }
    internal string[] Extensions { get; private set; } = [];

    // Drivers may retain thread-local callbacks after a context is destroyed. Keep the EGL
    // loader resident like the existing desktop backend, but load it only on an explicit test.
    private static readonly Lazy<nint> Library = new(() => NativeLibrary.Load(
        OperatingSystem.IsWindows() ? "libEGL.dll" : "libEGL.so.1",
        typeof(EglInspectionContext).Assembly, DllImportSearchPath.SafeDirectories), LazyThreadSafetyMode.PublicationOnly);

    internal EglInspectionContext(EglInspectionProfile profile)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("This EGL preview is available on Windows and Linux.");
        _library = Library.Value;
        _previousApi = ((delegate* unmanaged<uint>)Egl("eglQueryAPI"))();
        _previousDisplay = ((delegate* unmanaged<nint>)Egl("eglGetCurrentDisplay"))();
        _previousContext = ((delegate* unmanaged<nint>)Egl("eglGetCurrentContext"))();
        var currentSurface = (delegate* unmanaged<int, nint>)Egl("eglGetCurrentSurface");
        _previousRead = currentSurface(0x305A);
        _previousDraw = currentSurface(0x3059);
        try { Initialize(profile); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private nint Egl(string name) => NativeLibrary.GetExport(_library, name);

    internal nint Proc(string name)
    {
        var get = (delegate* unmanaged<byte*, nint>)Egl("eglGetProcAddress");
        Span<byte> encoded = stackalloc byte[name.Length + 1];
        Encoding.ASCII.GetBytes(name, encoded);
        encoded[^1] = 0;
        fixed (byte* key = encoded)
        {
            nint proc = get(key);
            return proc != 0 ? proc : throw new PlatformNotSupportedException($"Missing EGL entry point {name}.");
        }
    }

    private void Require(bool valid, string operation)
    {
        if (valid) return;
        uint error = ((delegate* unmanaged<uint>)Egl("eglGetError"))();
        throw new PlatformNotSupportedException($"{operation} failed (EGL 0x{error:X}).");
    }

    private void Initialize(EglInspectionProfile profile)
    {
        if (profile.Driver == EglDriver.Native)
            _display = ((delegate* unmanaged<nint, nint>)Egl("eglGetDisplay"))(0);
        else
        {
            var platform = (delegate* unmanaged<uint, nint, int*, nint>)Proc("eglGetPlatformDisplayEXT");
            int* driver = stackalloc int[] { 0x3203, profile.Driver == EglDriver.AngleD3D11 ? 0x3208 : 0x3450, None };
            _display = platform(0x3202, 0, driver);
        }
        Require(_display != 0, "EGL display");
        int major, minor;
        Require(((delegate* unmanaged<nint, int*, int*, uint>)Egl("eglInitialize"))(_display, &major, &minor) != 0, "eglInitialize");
        Require(((delegate* unmanaged<uint, uint>)Egl("eglBindAPI"))(0x30A0) != 0, "eglBindAPI(OpenGL ES)");
        nint config = 0;
        int count = 0;
        int* attributes = stackalloc int[] { 0x3033, 1, 0x3040, 0x40, 0x3024, 8, 0x3023, 8, 0x3022, 8, None };
        var choose = (delegate* unmanaged<nint, int*, nint*, int, int*, uint>)Egl("eglChooseConfig");
        Require(choose(_display, attributes, &config, 1, &count) != 0 && count == 1, "EGL ES3 pbuffer configuration");
        int* surface = stackalloc int[] { 0x3057, 1, 0x3056, 1, None };
        _surface = ((delegate* unmanaged<nint, nint, int*, nint>)Egl("eglCreatePbufferSurface"))(_display, config, surface);
        Require(_surface != 0, "eglCreatePbufferSurface");
        int requiredMinor = profile.Language == GlslEsProfile.Es310 ? 1 : 0;
        int* version = stackalloc int[] { 0x3098, 3, 0x30FB, requiredMinor, None };
        _context = ((delegate* unmanaged<nint, nint, nint, int*, nint>)Egl("eglCreateContext"))(_display, config, 0, version);
        Require(_context != 0, $"eglCreateContext({profile})");
        _bound = MakeCurrent(_display, _surface, _surface, _context);
        Require(_bound, "eglMakeCurrent");
        string renderer = String(0x1F01);
        string active = String(0x1F02);
        Description = $"EGL {major}.{minor} · {String(0x1F00)} · {renderer} · {active} · {String(0x8B8C)}";
        if (!active.StartsWith("OpenGL ES", StringComparison.Ordinal) || Integer(0x821B) < 3 ||
            Integer(0x821B) == 3 && Integer(0x821C) < requiredMinor)
            throw new NotSupportedException($"Expected {profile}, received {Description}.");
        if (profile.Driver != EglDriver.Native && (!renderer.Contains("ANGLE", StringComparison.OrdinalIgnoreCase) ||
            !renderer.Contains(profile.Driver == EglDriver.AngleVulkan ? "Vulkan" : "Direct3D11", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException($"The requested ANGLE driver was not active. {Description}");
        ColorTargets = Math.Min(Integer(0x8824), Integer(0x8CDF));
        Attributes = Integer(0x8869);
        var readExtension = (delegate* unmanaged<uint, uint, nint>)Proc("glGetStringi");
        Extensions = new string[Integer(0x821D)];
        for (uint i = 0; i < Extensions.Length; i++)
            Extensions[i] = Marshal.PtrToStringUTF8(readExtension(0x1F03, i)) ?? "";
        Check("GLES capabilities");
    }

    internal int Integer(uint key)
    {
        int value;
        ((delegate* unmanaged<uint, int*, void>)Proc("glGetIntegerv"))(key, &value);
        return value;
    }

    private string String(uint key) =>
        Marshal.PtrToStringUTF8(((delegate* unmanaged<uint, nint>)Proc("glGetString"))(key)) ??
        throw new InvalidOperationException($"Missing GLES string 0x{key:X}.");

    internal void Check(string operation)
    {
        uint error = ((delegate* unmanaged<uint>)Proc("glGetError"))();
        if (error != 0) throw new InvalidOperationException($"{operation} failed (GLES 0x{error:X}). {Description}");
    }

    private bool MakeCurrent(nint display, nint draw, nint read, nint context) =>
        ((delegate* unmanaged<nint, nint, nint, nint, uint>)Egl("eglMakeCurrent"))(display, draw, read, context) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_bound) MakeCurrent(_display, 0, 0, 0);
        if (_context != 0) ((delegate* unmanaged<nint, nint, uint>)Egl("eglDestroyContext"))(_display, _context);
        if (_surface != 0) ((delegate* unmanaged<nint, nint, uint>)Egl("eglDestroySurface"))(_display, _surface);
        ((delegate* unmanaged<uint, uint>)Egl("eglBindAPI"))(_previousApi);
        if (_bound && _previousContext != 0)
            Require(MakeCurrent(_previousDisplay, _previousDraw, _previousRead, _previousContext), "EGL context restore");
    }
}
