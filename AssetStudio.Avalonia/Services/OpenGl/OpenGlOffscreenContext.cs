using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct OpenGlContextCapabilities(
    int MajorVersion,
    int MinorVersion,
    string Vendor,
    string Renderer,
    string VersionString,
    string ContextApi,
    bool IsSoftwareRenderer,
    bool SupportsClipControl,
    bool SupportsVertexLayerSelect,
    bool SupportsCompute,
    bool SupportsImageLoadStore,
    bool SupportsShaderStorageBuffer,
    bool SupportsTessellation,
    bool SupportsCopyImage,
    bool SupportsClearTexture,
    bool SupportsS3tc,
    bool SupportsRgtc,
    bool SupportsBptc,
    bool SupportsAnisotropy,
    bool SupportsMirrorClampToEdge,
    int MaxMsaaSamples,
    float MaxAnisotropy,
    int MaxFragmentShaderStorageBlocks)
{
    internal bool SupportsBindlessTexture { get; init; }
    internal bool SupportsTextureArrays => MajorVersion >= 3;
    // Ordinary array textures are core in 3.0. The terrain renderer also creates
    // 2D views into immutable arrays using the desktop 4.3 path.
    internal bool HasTexStorage3D { get; init; }
    internal bool HasTextureView { get; init; }
    internal bool SupportsTerrainLayerViews => SupportsGl43 && HasTexStorage3D && HasTextureView;
    internal bool SupportsEtc2 { get; init; }
    internal bool SupportsAstcLdr { get; init; }
    internal bool SupportsNvxGpuMemoryInfo { get; init; }
    internal bool SupportsAtiMeminfo { get; init; }
    internal GpuMemoryArchitecture MemoryArchitecture { get; init; }
    internal OpenGlDesktopProfile? Profile { get; init; }
    internal long AdapterLuid => Profile?.AdapterLuid ?? 0;
    internal bool SupportsGl41 => MajorVersion > 4 || (MajorVersion == 4 && MinorVersion >= 1);
    internal bool SupportsGl43 => MajorVersion > 4 || (MajorVersion == 4 && MinorVersion >= 3);
    internal bool SupportsGl45 => MajorVersion > 4 || (MajorVersion == 4 && MinorVersion >= 5);
}

/// <summary>
/// Native offscreen OpenGL Core Profile context without any Avalonia or visible window dependency.
/// Linux: EGL 1.5 surfaceless (primary) -> EGL device enumeration -> EGL default display -> GLX Pbuffer fallback.
/// macOS: CGL offscreen Core Profile 4.1 (no NSWindow / main-thread requirement).
/// Thread-safe across Task.Run ThreadPool hops via re-entrant EnterScope() locking + MakeCurrent/ReleaseCurrent.
/// </summary>
internal sealed unsafe class OpenGlOffscreenContext : IDisposable
{
    private readonly object _sync = new();
    private readonly IPlatformContext _platform;
    private ContextScope? _activeScope;
    private bool _disposed;

    internal GlDispatchTable Gl { get; }
    internal OpenGlContextCapabilities Capabilities { get; }
    internal nint NativeDisplayHandle => _platform.NativeDisplayHandle;
    internal nint GetProcAddress(string name) => _platform.GetProcAddress(name);

    private OpenGlOffscreenContext(IPlatformContext platform, GlDispatchTable gl, OpenGlContextCapabilities capabilities)
    {
        _platform = platform;
        Gl = gl;
        Capabilities = capabilities;
    }

    internal static OpenGlOffscreenContext Create(bool? forceSoftware = null)
    {
        bool preferSoftware = forceSoftware ??
            (IsEnvEnabled("LIBGL_ALWAYS_SOFTWARE") || IsEnvEnabled("ASSETSTUDIO_OPENGL_SOFTWARE"));

        IPlatformContext platform;
        if (OperatingSystem.IsLinux())
        {
            platform = CreateLinuxContext(preferSoftware);
        }
        else if (OperatingSystem.IsMacOS())
        {
            platform = CreateMacOsContext(preferSoftware);
        }
        else if (OperatingSystem.IsWindows())
        {
            platform = CreateWindowsContext();
        }
        else
        {
            throw new PlatformNotSupportedException("Offscreen OpenGL shader preview context supports Linux (EGL/GLX), macOS (CGL), and Windows (WGL).");
        }

        return Initialize(platform);
    }

    private static OpenGlOffscreenContext Initialize(IPlatformContext platform)
    {
        try
        {
            var previous = platform.MakeCurrent();
            try
            {
                var gl = new GlDispatchTable(platform.GetProcAddress);
                var caps = ProbeCapabilities(gl, platform.ApiName, platform.GetProcAddress);
                return new OpenGlOffscreenContext(platform, gl, caps);
            }
            finally
            {
                platform.ReleaseCurrent(previous);
            }
        }
        catch
        {
            platform.Dispose();
            throw;
        }
    }

    // Captured only while the viewport is current. A new instance identifies a new
    // share group even if the driver reuses a native context handle after a reset.
    internal sealed class Viewport : IDisposable
    {
        private Func<IPlatformContext>? _create;
        private int _activeCreateCount;
        private readonly object _sync = new();
        internal readonly GlSyncCommands Gl;

        private Viewport(Func<IPlatformContext> create, Func<string, nint> getProcAddress)
        {
            _create = create;
            Gl = new GlSyncCommands(getProcAddress);
        }

        internal static Viewport Capture(Func<string, nint> getProcAddress)
        {
            if (OperatingSystem.IsWindows())
            {
                return new Viewport(WindowsWglContext.CaptureFactory(), getProcAddress);
            }
            if (OperatingSystem.IsMacOS())
            {
                nint context = MacOsCglContext.QueryCurrentContext();
                if (context != 0)
                    return new Viewport(() => MacOsCglContext.Create(false, context), getProcAddress);
            }
            if (OperatingSystem.IsLinux())
            {
                nint glx = GlxCurrentContext();
                if (glx != 0)
                {
                    nint display = GlxCurrentDisplay();
                    if (display == 0) throw new InvalidOperationException("The GLX viewport has no display.");
                    return new Viewport(() => LinuxGlxContext.Create(display, glx), getProcAddress);
                }
                nint egl = EglCurrentContext();
                nint eglDisplay = EglCurrentDisplay();
                if (egl != 0 && eglDisplay != 0)
                    return new Viewport(() => LinuxEglContext.Create(false, eglDisplay, egl), getProcAddress);
            }
            throw new PlatformNotSupportedException("The viewport has no current desktop OpenGL context.");
        }

        internal bool IsActive => Volatile.Read(ref _create) != null;

        internal OpenGlOffscreenContext CreateShared()
        {
            Func<IPlatformContext>? create;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_create == null, this);
                create = _create;
                _activeCreateCount++;
            }

            try
            {
                IPlatformContext platform = create();
                return Initialize(platform);
            }
            finally
            {
                lock (_sync)
                {
                    _activeCreateCount--;
                    if (_activeCreateCount == 0)
                    {
                        Monitor.PulseAll(_sync);
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                Volatile.Write(ref _create, null);
                while (_activeCreateCount > 0)
                {
                    Monitor.Wait(_sync);
                }
            }
        }

        [DllImport("libGL.so.1", EntryPoint = "glXGetCurrentContext")]
        private static extern nint GlxCurrentContext();
        [DllImport("libGL.so.1", EntryPoint = "glXGetCurrentDisplay")]
        private static extern nint GlxCurrentDisplay();
        [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentContext")]
        private static extern nint EglCurrentContext();
        [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentDisplay")]
        private static extern nint EglCurrentDisplay();
    }

    internal static bool IsAvailable(out string? reason)
    {
        try
        {
            using var ctx = Create();
            if (!ctx.Capabilities.SupportsGl41 || ctx.Capabilities.Profile?.Desktop != true)
            {
                reason = $"OpenGL 4.1 Core or newer is required (host reported {ctx.Capabilities.MajorVersion}.{ctx.Capabilities.MinorVersion}).";
                return false;
            }
            reason = null;
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    internal IDisposable EnterScope()
    {
        Monitor.Enter(_sync);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var scope = new ContextScope(this, _activeScope);
            // A call through another preview may have made a different context
            // current on this same thread. Each switch owns its restoration data.
            if (_activeScope == null || !_platform.IsCurrent)
                scope.Saved = _platform.MakeCurrent();
            return _activeScope = scope;
        }
        catch
        {
            Monitor.Exit(_sync);
            throw;
        }
    }

    private void ExitScope(ContextScope scope)
    {
        try
        {
            _activeScope = scope.Previous;
            if (scope.Saved is { } saved)
                _platform.ReleaseCurrent(saved);
        }
        finally
        {
            try
            {
                if (_disposed && _activeScope == null) _platform.Dispose();
            }
            finally { Monitor.Exit(_sync); }
        }
    }

    internal byte[] ExecuteSmokeDraw(string vertexSource, string fragmentSource, int width, int height,
        float clearR, float clearG, float clearB, float clearA)
    {
        using var scope = EnterScope();
        var gl = Gl;

        uint vsh = gl.CompileShaderStage(GlDispatchTable.GL_VERTEX_SHADER, vertexSource);
        uint fsh = gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, fragmentSource);
        uint prog = 0;
        uint fbo = 0;
        uint tex = 0;
        uint vao = 0;

        try
        {
            Span<uint> stages = stackalloc uint[] { vsh, fsh };
            prog = gl.LinkProgramStages(stages);
            gl.DeleteShader(vsh);
            gl.DeleteShader(fsh);
            vsh = fsh = 0;

            tex = gl.GenTexture();
            gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, tex);
            gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_RGBA8, width, height, 0,
                GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);

            fbo = gl.GenFramebuffer();
            gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, fbo);
            gl.FramebufferTexture2D(GlDispatchTable.GL_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                GlDispatchTable.GL_TEXTURE_2D, tex, 0);
            uint status = gl.CheckFramebufferStatus(GlDispatchTable.GL_FRAMEBUFFER);
            if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
            {
                throw new InvalidOperationException($"Offscreen FBO incomplete: 0x{status:X4}.");
            }

            uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0;
            gl.DrawBuffers(1, &attachment);
            gl.Viewport(0, 0, width, height);
            gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
            gl.Disable(GlDispatchTable.GL_CULL_FACE);
            gl.Disable(GlDispatchTable.GL_BLEND);

            float* clearColor = stackalloc float[] { clearR, clearG, clearB, clearA };
            gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, clearColor);

            vao = gl.GenVertexArray();
            gl.BindVertexArray(vao);
            gl.UseProgram(prog);
            gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
            gl.Finish();
            gl.CheckError("smoke draw");

            var pixels = new byte[width * height * 4];
            using var pack = new OpenGlReadback.PixelPackScope(gl);
            gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            fixed (byte* ptr = pixels)
            {
                gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, ptr);
            }
            gl.CheckError("smoke readPixels");
            return pixels;
        }
        finally
        {
            gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
            gl.BindVertexArray(0);
            gl.UseProgram(0);
            if (vao != 0) gl.DeleteVertexArray(vao);
            if (fbo != 0) gl.DeleteFramebuffer(fbo);
            if (tex != 0) gl.DeleteTexture(tex);
            if (prog != 0) gl.DeleteProgram(prog);
            if (vsh != 0) gl.DeleteShader(vsh);
            if (fsh != 0) gl.DeleteShader(fsh);
        }
    }

    public static void ShutdownHiddenWindowThread()
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsWglContext.ShutdownHiddenWindowThread();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_activeScope == null) _platform.Dispose();
        }
    }

    private sealed class ContextScope : IDisposable
    {
        private OpenGlOffscreenContext? _owner;

        internal readonly ContextScope? Previous;
        internal NativeBinding? Saved;

        internal ContextScope(OpenGlOffscreenContext owner, ContextScope? previous)
        {
            _owner = owner;
            Previous = previous;
        }

        public void Dispose()
        {
            var owner = Volatile.Read(ref _owner);
            if (owner == null) return;
            if (!Monitor.IsEntered(owner._sync) || owner._activeScope != this || !owner._platform.IsCurrent)
                throw new InvalidOperationException("Release OpenGL scopes in reverse order on the owning thread.");
            Volatile.Write(ref _owner, null);
            owner.ExitScope(this);
        }
    }

    internal static OpenGlContextCapabilities ProbeCapabilities(GlDispatchTable gl, string apiName, Func<string, nint> resolve)
    {
        gl.DrainErrors();
        int major = gl.GetInteger(GlDispatchTable.GL_MAJOR_VERSION);
        int minor = gl.GetInteger(GlDispatchTable.GL_MINOR_VERSION);
        string vendor = gl.GetAnsiString(GlDispatchTable.GL_VENDOR);
        string renderer = gl.GetAnsiString(GlDispatchTable.GL_RENDERER);
        string versionStr = gl.GetAnsiString(GlDispatchTable.GL_VERSION);

        int extCount = gl.GetInteger(GlDispatchTable.GL_NUM_EXTENSIONS);
        var extensions = new HashSet<string>(Math.Max(0, extCount), StringComparer.Ordinal);
        for (uint i = 0; i < (uint)Math.Max(0, extCount); i++)
        {
            string ext = gl.GetExtensionString(i);
            if (ext.Length > 0)
            {
                extensions.Add(ext);
            }
        }

        bool isVersionAtLeast(int reqMajor, int reqMinor) =>
            major > reqMajor || (major == reqMajor && minor >= reqMinor);

        bool supportsClipControl = gl.ClipControl != null &&
            (isVersionAtLeast(4, 5) || extensions.Contains("GL_ARB_clip_control"));
        // DxbcToGlslTranslator emits `#extension GL_ARB_shader_viewport_layer_array : require` when true;
        // do not accept AMD/NV-only extensions here so drivers without the ARB extension fall back to the synthesized GS.
        bool supportsVertexLayerSelect = extensions.Contains("GL_ARB_shader_viewport_layer_array");
        bool supportsImageLoadStore = gl.BindImageTexture != null && gl.MemoryBarrier != null &&
            (isVersionAtLeast(4, 2) || extensions.Contains("GL_ARB_shader_image_load_store"));
        bool supportsSsbo = gl.SupportsStorageBlockBindings &&
            (isVersionAtLeast(4, 3) || extensions.Contains("GL_ARB_shader_storage_buffer_object"));
        bool supportsCompute = gl.DispatchCompute != null && gl.SupportsIndexedQueries && supportsImageLoadStore && supportsSsbo &&
            (isVersionAtLeast(4, 3) || extensions.Contains("GL_ARB_compute_shader"));
        bool supportsTessellation = gl.PatchParameteri != null &&
            (isVersionAtLeast(4, 0) || extensions.Contains("GL_ARB_tessellation_shader"));
        bool supportsCopyImage = gl.CopyImageSubData != null &&
            (isVersionAtLeast(4, 3) || extensions.Contains("GL_ARB_copy_image"));
        bool supportsClearTex = gl.ClearTexImage != null &&
            (isVersionAtLeast(4, 4) || extensions.Contains("GL_ARB_clear_texture"));

        bool supportsS3tc = extensions.Contains("GL_EXT_texture_compression_s3tc") ||
            extensions.Contains("GL_NV_texture_compression_s3tc") ||
            extensions.Contains("GL_S3_s3tc");
        bool supportsRgtc = isVersionAtLeast(3, 0) ||
            extensions.Contains("GL_ARB_texture_compression_rgtc") ||
            extensions.Contains("GL_EXT_texture_compression_rgtc");
        bool supportsBptc = isVersionAtLeast(4, 2) ||
            extensions.Contains("GL_ARB_texture_compression_bptc") ||
            extensions.Contains("GL_EXT_texture_compression_bptc");
        bool isGles = versionStr.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);
        bool supportsEtc2 = (isGles && major >= 3) ||
            (!isGles && isVersionAtLeast(4, 3)) ||
            extensions.Contains("GL_ARB_ES3_compatibility") ||
            (extensions.Contains("GL_OES_compressed_ETC2_RGB8_texture") &&
                extensions.Contains("GL_OES_compressed_ETC2_sRGB8_texture") &&
                extensions.Contains("GL_OES_compressed_ETC2_RGBA8_texture") &&
                extensions.Contains("GL_OES_compressed_ETC2_sRGB8_alpha8_texture") &&
                extensions.Contains("GL_OES_compressed_ETC2_punchthroughA_RGBA8_texture") &&
                extensions.Contains("GL_OES_compressed_ETC2_punchthroughA_sRGB8_alpha_texture") &&
                extensions.Contains("GL_OES_compressed_EAC_R11_unsigned_texture") &&
                extensions.Contains("GL_OES_compressed_EAC_R11_signed_texture") &&
                extensions.Contains("GL_OES_compressed_EAC_RG11_unsigned_texture") &&
                extensions.Contains("GL_OES_compressed_EAC_RG11_signed_texture"));
        bool supportsAstcLdr = (isGles && isVersionAtLeast(3, 2)) ||
            extensions.Contains("GL_KHR_texture_compression_astc_ldr") ||
            extensions.Contains("GL_KHR_texture_compression_astc_hdr") ||
            extensions.Contains("GL_OES_texture_compression_astc");
        bool supportsAniso = isVersionAtLeast(4, 6) ||
            extensions.Contains("GL_ARB_texture_filter_anisotropic") ||
            extensions.Contains("GL_EXT_texture_filter_anisotropic");
        bool supportsMirrorClamp = isVersionAtLeast(4, 4) ||
            extensions.Contains("GL_ARB_texture_mirror_clamp_to_edge") ||
            extensions.Contains("GL_EXT_texture_mirror_clamp");

        int maxSamples = Math.Max(1, gl.GetInteger(GlDispatchTable.GL_MAX_SAMPLES));
        int maxColorSamples = gl.GetInteger(GlDispatchTable.GL_MAX_COLOR_TEXTURE_SAMPLES);
        int maxDepthSamples = gl.GetInteger(GlDispatchTable.GL_MAX_DEPTH_TEXTURE_SAMPLES);
        if (maxColorSamples > 0) maxSamples = Math.Min(maxSamples, maxColorSamples);
        if (maxDepthSamples > 0) maxSamples = Math.Min(maxSamples, maxDepthSamples);

        float maxAniso = 1f;
        if (supportsAniso)
        {
            int anisoInt = gl.GetInteger(GlDispatchTable.GL_MAX_TEXTURE_MAX_ANISOTROPY);
            if (anisoInt > 1) maxAniso = anisoInt;
        }

        int maxFragmentSsbos = supportsSsbo
            ? Math.Max(0, gl.GetInteger(GlDispatchTable.GL_MAX_FRAGMENT_SHADER_STORAGE_BLOCKS))
            : 0;

        bool isSoftware = renderer.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("softpipe", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("swrast", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Software Renderer", StringComparison.OrdinalIgnoreCase);

        bool supportsNvxGpuMemoryInfo = extensions.Contains("GL_NVX_gpu_memory_info");
        bool supportsAtiMeminfo = extensions.Contains("GL_ATI_meminfo");
        GpuMemoryArchitecture memoryArchitecture = ClassifyMemoryArchitecture(vendor, renderer, isSoftware);

        gl.DrainErrors();

        var caps = new OpenGlContextCapabilities(
            MajorVersion: major,
            MinorVersion: minor,
            Vendor: vendor,
            Renderer: renderer,
            VersionString: versionStr,
            ContextApi: apiName,
            IsSoftwareRenderer: isSoftware || memoryArchitecture == GpuMemoryArchitecture.Software,
            SupportsClipControl: supportsClipControl,
            SupportsVertexLayerSelect: supportsVertexLayerSelect,
            SupportsCompute: supportsCompute,
            SupportsImageLoadStore: supportsImageLoadStore,
            SupportsShaderStorageBuffer: supportsSsbo,
            SupportsTessellation: supportsTessellation,
            SupportsCopyImage: supportsCopyImage,
            SupportsClearTexture: supportsClearTex,
            SupportsS3tc: supportsS3tc,
            SupportsRgtc: supportsRgtc,
            SupportsBptc: supportsBptc,
            SupportsAnisotropy: supportsAniso,
            SupportsMirrorClampToEdge: supportsMirrorClamp,
            MaxMsaaSamples: maxSamples,
            MaxAnisotropy: maxAniso,
            MaxFragmentShaderStorageBlocks: maxFragmentSsbos)
        {
            SupportsBindlessTexture = extensions.Contains("GL_ARB_bindless_texture") &&
                gl.GetTextureHandleARB != null && gl.GetTextureSamplerHandleARB != null &&
                gl.MakeTextureHandleResidentARB != null && gl.MakeTextureHandleNonResidentARB != null &&
                gl.UniformHandleui64ARB != null,
            HasTexStorage3D = resolve("glTexStorage3D") != 0,
            HasTextureView = gl.TextureView != null,
            SupportsEtc2 = supportsEtc2,
            SupportsAstcLdr = supportsAstcLdr,
            SupportsNvxGpuMemoryInfo = supportsNvxGpuMemoryInfo,
            SupportsAtiMeminfo = supportsAtiMeminfo,
            MemoryArchitecture = memoryArchitecture
        };
        return caps with { Profile = OpenGlDesktopProfile.Capture(gl, caps, extensions, resolve) };
    }

    internal static GpuMemoryArchitecture ClassifyMemoryArchitecture(string vendor, string renderer, bool isSoftware)
    {
        if (isSoftware ||
            renderer.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("softpipe", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("swrast", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Software Renderer", StringComparison.OrdinalIgnoreCase))
        {
            return GpuMemoryArchitecture.Software;
        }

        if (renderer.Contains("Mali", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Adreno", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("PowerVR", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Xclipse", StringComparison.OrdinalIgnoreCase))
        {
            return GpuMemoryArchitecture.UnifiedMemory;
        }

        bool isApple = vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple", StringComparison.OrdinalIgnoreCase);
        if (isApple && (
            renderer.Contains("Apple GPU", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple M1", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple M2", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple M3", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple M4", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Apple M", StringComparison.OrdinalIgnoreCase)))
        {
            return GpuMemoryArchitecture.UnifiedMemory;
        }

        bool isIntel = vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Intel", StringComparison.OrdinalIgnoreCase);
        if (isIntel)
        {
            bool isDiscreteArc = renderer.Contains("Arc(TM) A", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Arc A", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Arc(TM) B", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Arc B", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Arc Pro", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("DG1", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("DG2", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Data Center GPU", StringComparison.OrdinalIgnoreCase);
            if (isDiscreteArc)
            {
                return GpuMemoryArchitecture.Discrete;
            }
            if (renderer.Contains("UHD", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Mesa Intel", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Lake", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Haswell", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Broadwell", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryArchitecture.UnifiedMemory;
            }
            return GpuMemoryArchitecture.UnifiedMemory;
        }

        bool isAmd = vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            vendor.Contains("ATI", StringComparison.OrdinalIgnoreCase) ||
            vendor.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
        if (isAmd)
        {
            bool isDiscreteAmd = renderer.Contains(" RX ", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Instinct", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Vega 56", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Vega 64", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("WX ", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("R9 ", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("R7 ", StringComparison.OrdinalIgnoreCase);
            if (isDiscreteAmd)
            {
                return GpuMemoryArchitecture.Discrete;
            }
            if (renderer.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Vega", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("610M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("660M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("740M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("760M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("840M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("860M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("880M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("890M", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("8040S", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("8050S", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("8060S", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Cezanne", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Phoenix", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Strix", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Krackan", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Gorgon", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("VanGogh", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Rembrandt", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Renoir", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Raven", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Picasso", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Mendocino", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Hawk Point", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryArchitecture.UnifiedMemory;
            }
            return GpuMemoryArchitecture.Discrete;
        }

        if (vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("Tesla", StringComparison.OrdinalIgnoreCase) ||
            renderer.Contains("TITAN", StringComparison.OrdinalIgnoreCase))
        {
            if (renderer.Contains("Tegra", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Orin", StringComparison.OrdinalIgnoreCase) ||
                renderer.Contains("Xavier", StringComparison.OrdinalIgnoreCase))
            {
                return GpuMemoryArchitecture.UnifiedMemory;
            }
            return GpuMemoryArchitecture.Discrete;
        }

        return GpuMemoryArchitecture.Unknown;
    }

    private static bool IsEnvEnabled(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value) &&
            !value.Equals("0", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    internal readonly record struct NativeBinding(nint Context, nint Display = 0, nint Draw = 0, nint Read = 0, uint Api = 0);

    private interface IPlatformContext : IDisposable
    {
        string ApiName { get; }
        nint NativeDisplayHandle => 0;
        bool IsCurrent { get; }
        NativeBinding MakeCurrent();
        void ReleaseCurrent(NativeBinding previous);
        nint GetProcAddress(string name);
    }

    // -------------------------------------------------------------------------
    // Linux: EGL 1.5 Surfaceless / Device / Default + GLX Pbuffer Fallback
    // -------------------------------------------------------------------------

    private static IPlatformContext CreateLinuxContext(bool preferSoftware)
    {
        var errors = new List<string>(2);
        try
        {
            return LinuxEglContext.Create(preferSoftware);
        }
        catch (Exception ex)
        {
            errors.Add($"EGL: {ex.Message}");
        }

        try
        {
            return LinuxGlxContext.Create();
        }
        catch (Exception ex)
        {
            errors.Add($"GLX: {ex.Message}");
        }

        throw new InvalidOperationException($"Could not create an offscreen Linux OpenGL context ({string.Join(" | ", errors)}).");
    }

    private sealed class LinuxEglContext : IPlatformContext
    {
        private const int EGL_FALSE = 0;
        private const int EGL_NONE = 0x3038;
        private const int EGL_RED_SIZE = 0x3024;
        private const int EGL_GREEN_SIZE = 0x3023;
        private const int EGL_BLUE_SIZE = 0x3022;
        private const int EGL_ALPHA_SIZE = 0x3021;
        private const int EGL_SURFACE_TYPE = 0x3033;
        private const int EGL_PBUFFER_BIT = 0x0001;
        private const int EGL_RENDERABLE_TYPE = 0x3040;
        private const int EGL_OPENGL_BIT = 0x0008;
        private const int EGL_EXTENSIONS = 0x3055;
        private const int EGL_WIDTH = 0x3057;
        private const int EGL_HEIGHT = 0x3056;
        private const int EGL_DRAW = 0x3059;
        private const int EGL_READ = 0x305A;
        private const uint EGL_OPENGL_API = 0x30A2;
        private const int EGL_CONTEXT_MAJOR_VERSION = 0x3098;
        private const int EGL_CONTEXT_MINOR_VERSION = 0x30FB;
        private const int EGL_CONTEXT_OPENGL_PROFILE_MASK = 0x30FD;
        private const int EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT = 0x00000001;
        private const uint EGL_PLATFORM_DEVICE_EXT = 0x313F;
        private const uint EGL_PLATFORM_SURFACELESS_MESA = 0x31DD;


        // EGL displays returned by eglGetPlatformDisplay / eglGetDisplay are process-global singletons.
        // Calling eglTerminate or dlclosing libEGL/libGL while other contexts or driver threads exist
        // tears down shared EGL state (and crashes NVIDIA GLVND on re-init). Load libraries and
        // initialize each unique EGLDisplay once per process, and destroy only per-instance contexts/surfaces.
        private static readonly object s_eglLock = new();
        private static nint s_eglLib;
        private static nint s_glLib;
        private static readonly HashSet<nint> s_initializedDisplays = [];

        private readonly nint _glLib;
        private readonly nint _display;
        private readonly nint _surface;
        private readonly nint _context;
        private bool _disposed;

        private readonly delegate* unmanaged<uint, int> _eglBindAPI;
        private readonly delegate* unmanaged<uint> _eglQueryAPI;
        private readonly delegate* unmanaged<nint, nint, int> _eglDestroySurface;
        private readonly delegate* unmanaged<nint, nint, int> _eglDestroyContext;
        private readonly delegate* unmanaged<nint, nint, nint, nint, int> _eglMakeCurrent;
        private readonly delegate* unmanaged<nint> _eglGetCurrentDisplay;
        private readonly delegate* unmanaged<int, nint> _eglGetCurrentSurface;
        private readonly delegate* unmanaged<nint> _eglGetCurrentContext;
        private readonly delegate* unmanaged<byte*, nint> _eglGetProcAddress;

        public string ApiName { get; }
        public nint NativeDisplayHandle => _display;

        private LinuxEglContext(
            nint glLib, nint display, nint surface, nint context, string apiName,
            delegate* unmanaged<uint, int> eglBindAPI,
            delegate* unmanaged<uint> eglQueryAPI,
            delegate* unmanaged<nint, nint, int> eglDestroySurface,
            delegate* unmanaged<nint, nint, int> eglDestroyContext,
            delegate* unmanaged<nint, nint, nint, nint, int> eglMakeCurrent,
            delegate* unmanaged<nint> eglGetCurrentDisplay,
            delegate* unmanaged<int, nint> eglGetCurrentSurface,
            delegate* unmanaged<nint> eglGetCurrentContext,
            delegate* unmanaged<byte*, nint> eglGetProcAddress)
        {
            _glLib = glLib;
            _display = display;
            _surface = surface;
            _context = context;
            ApiName = apiName;
            _eglBindAPI = eglBindAPI;
            _eglQueryAPI = eglQueryAPI;
            _eglDestroySurface = eglDestroySurface;
            _eglDestroyContext = eglDestroyContext;
            _eglMakeCurrent = eglMakeCurrent;
            _eglGetCurrentDisplay = eglGetCurrentDisplay;
            _eglGetCurrentSurface = eglGetCurrentSurface;
            _eglGetCurrentContext = eglGetCurrentContext;
            _eglGetProcAddress = eglGetProcAddress;
        }

        private static NativeBinding CaptureEglState(
            delegate* unmanaged<uint> eglQueryAPI,
            delegate* unmanaged<nint> eglGetCurrentDisplay,
            delegate* unmanaged<int, nint> eglGetCurrentSurface,
            delegate* unmanaged<nint> eglGetCurrentContext)
        {
            uint api = eglQueryAPI();
            nint ctx = eglGetCurrentContext();
            if (ctx == 0)
            {
                return new NativeBinding(0, Api: api);
            }
            return new NativeBinding(
                ctx,
                eglGetCurrentDisplay(),
                eglGetCurrentSurface(EGL_DRAW),
                eglGetCurrentSurface(EGL_READ),
                api);
        }

        private static bool RestoreEglState(
            NativeBinding saved,
            delegate* unmanaged<uint, int> eglBindAPI,
            delegate* unmanaged<nint, nint, nint, nint, int> eglMakeCurrent)
        {
            if (saved.Api != 0 && saved.Api != EGL_NONE && eglBindAPI(saved.Api) == EGL_FALSE)
                return false;
            return saved.Context == 0 || eglMakeCurrent(saved.Display, saved.Draw, saved.Read, saved.Context) != EGL_FALSE;
        }

        internal static LinuxEglContext Create(bool preferSoftware, nint sharedDisplay = 0, nint share = 0)
        {
            lock (s_eglLock)
            {
                if (s_eglLib == 0)
                {
                    if (!NativeLibrary.TryLoad("libEGL.so.1", out s_eglLib) &&
                        !NativeLibrary.TryLoad("libEGL.so", out s_eglLib))
                    {
                        throw new DllNotFoundException("libEGL.so.1 was not found.");
                    }
                }
                if (s_glLib == 0)
                {
                    if (!NativeLibrary.TryLoad("libGL.so.1", out s_glLib))
                    {
                        NativeLibrary.TryLoad("libGL.so", out s_glLib);
                    }
                }

                nint eglLib = s_eglLib;
                nint glLib = s_glLib;

                var eglGetDisplay = (delegate* unmanaged<nint, nint>)NativeLibrary.GetExport(eglLib, "eglGetDisplay");
                var eglInitialize = (delegate* unmanaged<nint, int*, int*, int>)NativeLibrary.GetExport(eglLib, "eglInitialize");
                var eglBindAPI = (delegate* unmanaged<uint, int>)NativeLibrary.GetExport(eglLib, "eglBindAPI");
                var eglQueryAPI = (delegate* unmanaged<uint>)NativeLibrary.GetExport(eglLib, "eglQueryAPI");
                var eglChooseConfig = (delegate* unmanaged<nint, int*, nint*, int, int*, int>)NativeLibrary.GetExport(eglLib, "eglChooseConfig");
                var eglCreatePbufferSurface = (delegate* unmanaged<nint, nint, int*, nint>)NativeLibrary.GetExport(eglLib, "eglCreatePbufferSurface");
                var eglDestroySurface = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(eglLib, "eglDestroySurface");
                var eglCreateContext = (delegate* unmanaged<nint, nint, nint, int*, nint>)NativeLibrary.GetExport(eglLib, "eglCreateContext");
                var eglDestroyContext = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(eglLib, "eglDestroyContext");
                var eglMakeCurrent = (delegate* unmanaged<nint, nint, nint, nint, int>)NativeLibrary.GetExport(eglLib, "eglMakeCurrent");
                var eglGetCurrentDisplay = (delegate* unmanaged<nint>)NativeLibrary.GetExport(eglLib, "eglGetCurrentDisplay");
                var eglGetCurrentSurface = (delegate* unmanaged<int, nint>)NativeLibrary.GetExport(eglLib, "eglGetCurrentSurface");
                var eglGetCurrentContext = (delegate* unmanaged<nint>)NativeLibrary.GetExport(eglLib, "eglGetCurrentContext");
                var eglGetProcAddress = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport(eglLib, "eglGetProcAddress");
                var eglQueryString = (delegate* unmanaged<nint, int, byte*>)NativeLibrary.GetExport(eglLib, "eglQueryString");
                var eglGetError = (delegate* unmanaged<int>)NativeLibrary.GetExport(eglLib, "eglGetError");

                delegate* unmanaged<uint, nint, nint*, nint> eglGetPlatformDisplay = null;
                if (NativeLibrary.TryGetExport(eglLib, "eglGetPlatformDisplay", out nint platPtr))
                {
                    eglGetPlatformDisplay = (delegate* unmanaged<uint, nint, nint*, nint>)platPtr;
                }
                delegate* unmanaged<uint, nint, int*, nint> eglGetPlatformDisplayExt =
                    (delegate* unmanaged<uint, nint, int*, nint>)GetEglProc(eglGetProcAddress, "eglGetPlatformDisplayEXT");
                var eglQueryDevicesExt =
                    (delegate* unmanaged<int, nint*, int*, int>)GetEglProc(eglGetProcAddress, "eglQueryDevicesEXT");
                var eglQueryDeviceStringExt =
                    (delegate* unmanaged<nint, int, byte*>)GetEglProc(eglGetProcAddress, "eglQueryDeviceStringEXT");

                var saved = CaptureEglState(eglQueryAPI, eglGetCurrentDisplay, eglGetCurrentSurface, eglGetCurrentContext);
                bool restored = false;
                try
                {
                    string clientExts = ReadUtf8(eglQueryString(0, EGL_EXTENSIONS));
                    List<(nint Display, string Label)> candidates = share != 0
                        ? [(sharedDisplay, "EGL shared")]
                        : BuildDisplayCandidates(
                        preferSoftware, clientExts,
                        eglGetDisplay, eglGetPlatformDisplay, eglGetPlatformDisplayExt,
                        eglQueryDevicesExt, eglQueryDeviceStringExt);

                    var failures = new List<string>();
                    foreach (var (display, label) in candidates)
                    {
                        if (display == 0)
                        {
                            continue;
                        }

                        if (share == 0 && !s_initializedDisplays.Contains(display))
                        {
                            int major = 0, minor = 0;
                            if (eglInitialize(display, &major, &minor) == EGL_FALSE)
                            {
                                failures.Add($"{label}: eglInitialize failed (0x{eglGetError():X})");
                                continue;
                            }
                            s_initializedDisplays.Add(display);
                        }

                        bool cleanupOnFailure = true;
                        nint surface = 0;
                        nint context = 0;
                        try
                        {
                            if (eglBindAPI(EGL_OPENGL_API) == EGL_FALSE)
                            {
                                failures.Add($"{label}: eglBindAPI(OPENGL) failed (0x{eglGetError():X})");
                                continue;
                            }

                            string dpyExts = ReadUtf8(eglQueryString(display, EGL_EXTENSIONS));
                            bool surfacelessCapable = dpyExts.Contains("EGL_KHR_surfaceless_context", StringComparison.Ordinal);
                            bool noConfigCapable = dpyExts.Contains("EGL_KHR_no_config_context", StringComparison.Ordinal);

                            nint config = 0;
                            bool hasPbufferConfig = TryChooseConfig(eglChooseConfig, display, requirePbuffer: true, out config);
                            if (!hasPbufferConfig)
                            {
                                TryChooseConfig(eglChooseConfig, display, requirePbuffer: false, out config);
                            }
                            if (config == 0 && !noConfigCapable)
                            {
                                failures.Add($"{label}: no OpenGL EGLConfig found");
                                continue;
                            }

                            // Try highest Core Profile down to 4.1 Core (minimum for GLSL 410).
                            ReadOnlySpan<(int Maj, int Min)> versions = [(4, 6), (4, 5), (4, 3), (4, 1)];
                            int* ctxAttribs = stackalloc int[7];
                            ctxAttribs[0] = EGL_CONTEXT_MAJOR_VERSION;
                            ctxAttribs[2] = EGL_CONTEXT_MINOR_VERSION;
                            ctxAttribs[4] = EGL_CONTEXT_OPENGL_PROFILE_MASK;
                            ctxAttribs[5] = EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT;
                            ctxAttribs[6] = EGL_NONE;
                            foreach (var (reqMaj, reqMin) in versions)
                            {
                                ctxAttribs[1] = reqMaj;
                                ctxAttribs[3] = reqMin;
                                context = eglCreateContext(display, config, share, ctxAttribs);
                                if (context != 0)
                                {
                                    break;
                                }
                            }

                            if (context == 0)
                            {
                                failures.Add($"{label}: eglCreateContext failed (0x{eglGetError():X})");
                                continue;
                            }

                            bool current = false;
                            if (surfacelessCapable)
                            {
                                current = eglMakeCurrent(display, 0, 0, context) != EGL_FALSE;
                            }
                            if (!current && hasPbufferConfig && config != 0)
                            {
                                int* pbAttribs = stackalloc int[] { EGL_WIDTH, 1, EGL_HEIGHT, 1, EGL_NONE };
                                surface = eglCreatePbufferSurface(display, config, pbAttribs);
                                if (surface != 0)
                                {
                                    current = eglMakeCurrent(display, surface, surface, context) != EGL_FALSE;
                                }
                            }
                            if (!current)
                            {
                                failures.Add($"{label}: eglMakeCurrent failed (0x{eglGetError():X})");
                                continue;
                            }

                            if (eglMakeCurrent(display, 0, 0, 0) == EGL_FALSE ||
                                !RestoreEglState(saved, eglBindAPI, eglMakeCurrent))
                                throw new InvalidOperationException($"Could not restore the EGL context after probing (0x{eglGetError():X}).");
                            restored = true;
                            var result = new LinuxEglContext(
                                glLib, display, surface, context, label,
                                eglBindAPI, eglQueryAPI, eglDestroySurface, eglDestroyContext,
                                eglMakeCurrent, eglGetCurrentDisplay, eglGetCurrentSurface, eglGetCurrentContext, eglGetProcAddress);
                            cleanupOnFailure = false;
                            return result;
                        }
                        finally
                        {
                            if (cleanupOnFailure)
                            {
                                if (eglGetCurrentContext() == context && context != 0)
                                {
                                    eglMakeCurrent(display, 0, 0, 0);
                                }
                                if (context != 0) eglDestroyContext(display, context);
                                if (surface != 0) eglDestroySurface(display, surface);
                            }
                        }
                    }

                    throw new InvalidOperationException(failures.Count > 0
                        ? string.Join("; ", failures)
                        : "No usable EGL display candidates were discovered.");
                }
                finally
                {
                    if (!restored) RestoreEglState(saved, eglBindAPI, eglMakeCurrent);
                }
            }
        }

        private static List<(nint Display, string Label)> BuildDisplayCandidates(
            bool preferSoftware,
            string clientExts,
            delegate* unmanaged<nint, nint> eglGetDisplay,
            delegate* unmanaged<uint, nint, nint*, nint> eglGetPlatformDisplay,
            delegate* unmanaged<uint, nint, int*, nint> eglGetPlatformDisplayExt,
            delegate* unmanaged<int, nint*, int*, int> eglQueryDevicesExt,
            delegate* unmanaged<nint, int, byte*> eglQueryDeviceStringExt)
        {
            var softwareDevices = new List<(nint Display, string Label)>();
            var hardwareDevices = new List<(nint Display, string Label)>();

            if (eglQueryDevicesExt != null &&
                (eglGetPlatformDisplay != null || eglGetPlatformDisplayExt != null))
            {
                int count = 0;
                if (eglQueryDevicesExt(0, null, &count) != EGL_FALSE && count > 0)
                {
                    int cap = Math.Min(count, 16);
                    var devices = stackalloc nint[cap];
                    int fetched = 0;
                    if (eglQueryDevicesExt(cap, devices, &fetched) != EGL_FALSE)
                    {
                        for (int i = 0; i < fetched; i++)
                        {
                            string devExts = eglQueryDeviceStringExt != null
                                ? ReadUtf8(eglQueryDeviceStringExt(devices[i], EGL_EXTENSIONS))
                                : string.Empty;
                            bool isSw = devExts.Contains("EGL_MESA_device_software", StringComparison.Ordinal);
                            nint dpy = eglGetPlatformDisplay != null
                                ? eglGetPlatformDisplay(EGL_PLATFORM_DEVICE_EXT, devices[i], null)
                                : eglGetPlatformDisplayExt(EGL_PLATFORM_DEVICE_EXT, devices[i], null);
                            if (dpy != 0)
                            {
                                var entry = (dpy, isSw ? $"EGL Device #{i} (Software)" : $"EGL Device #{i}");
                                if (isSw) softwareDevices.Add(entry);
                                else hardwareDevices.Add(entry);
                            }
                        }
                    }
                }
            }

            nint surfacelessDpy = 0;
            if (clientExts.Contains("EGL_MESA_platform_surfaceless", StringComparison.Ordinal))
            {
                if (eglGetPlatformDisplay != null)
                    surfacelessDpy = eglGetPlatformDisplay(EGL_PLATFORM_SURFACELESS_MESA, 0, null);
                else if (eglGetPlatformDisplayExt != null)
                    surfacelessDpy = eglGetPlatformDisplayExt(EGL_PLATFORM_SURFACELESS_MESA, 0, null);
            }

            var result = new List<(nint Display, string Label)>();
            if (preferSoftware)
            {
                result.AddRange(softwareDevices);
                if (surfacelessDpy != 0) result.Add((surfacelessDpy, "EGL Surfaceless"));
                result.AddRange(hardwareDevices);
            }
            else
            {
                if (surfacelessDpy != 0) result.Add((surfacelessDpy, "EGL Surfaceless"));
                result.AddRange(hardwareDevices);
                result.AddRange(softwareDevices);
            }

            nint defaultDpy = eglGetDisplay(0);
            if (defaultDpy != 0)
            {
                result.Add((defaultDpy, "EGL Default"));
            }

            return result;
        }

        private static bool TryChooseConfig(
            delegate* unmanaged<nint, int*, nint*, int, int*, int> eglChooseConfig,
            nint display, bool requirePbuffer, out nint config)
        {
            config = 0;
            int count = 0;
            nint chosen = 0;
            if (requirePbuffer)
            {
                int* attribs = stackalloc int[]
                {
                    EGL_SURFACE_TYPE, EGL_PBUFFER_BIT,
                    EGL_RENDERABLE_TYPE, EGL_OPENGL_BIT,
                    EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
                    EGL_NONE
                };
                if (eglChooseConfig(display, attribs, &chosen, 1, &count) != EGL_FALSE && count > 0 && chosen != 0)
                {
                    config = chosen;
                    return true;
                }
                return false;
            }
            else
            {
                int* attribs = stackalloc int[]
                {
                    EGL_RENDERABLE_TYPE, EGL_OPENGL_BIT,
                    EGL_NONE
                };
                if (eglChooseConfig(display, attribs, &chosen, 1, &count) != EGL_FALSE && count > 0 && chosen != 0)
                {
                    config = chosen;
                    return true;
                }
                return false;
            }
        }

        private static nint GetEglProc(delegate* unmanaged<byte*, nint> eglGetProcAddress, string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length >= 128)
            {
                return 0;
            }
            Span<byte> buf = stackalloc byte[128];
            int len = Encoding.ASCII.GetBytes(name, buf);
            if (len >= buf.Length)
            {
                return 0;
            }
            buf[len] = 0;
            fixed (byte* p = buf)
            {
                return eglGetProcAddress(p);
            }
        }

        private static string ReadUtf8(byte* ptr) =>
            ptr == null ? string.Empty : Marshal.PtrToStringUTF8((nint)ptr) ?? string.Empty;

        public bool IsCurrent => _eglQueryAPI() == EGL_OPENGL_API && _eglGetCurrentContext() == _context;

        public NativeBinding MakeCurrent()
        {
            var saved = CaptureEglState(_eglQueryAPI, _eglGetCurrentDisplay, _eglGetCurrentSurface, _eglGetCurrentContext);
            if (_eglBindAPI(EGL_OPENGL_API) == EGL_FALSE ||
                _eglMakeCurrent(_display, _surface, _surface, _context) == EGL_FALSE)
            {
                RestoreEglState(saved, _eglBindAPI, _eglMakeCurrent);
                throw new InvalidOperationException("eglMakeCurrent failed for offscreen OpenGL context.");
            }
            return saved;
        }

        public void ReleaseCurrent(NativeBinding saved)
        {
            bool released = _eglBindAPI(EGL_OPENGL_API) != EGL_FALSE &&
                (_eglGetCurrentContext() != _context || _eglMakeCurrent(_display, 0, 0, 0) != EGL_FALSE);
            if (!RestoreEglState(saved, _eglBindAPI, _eglMakeCurrent) || !released)
                throw new InvalidOperationException("Could not restore the previous EGL context.");
        }

        public nint GetProcAddress(string name)
        {
            nint ptr = GetEglProc(_eglGetProcAddress, name);
            if (ptr == 0 && _glLib != 0)
            {
                NativeLibrary.TryGetExport(_glLib, name, out ptr);
            }
            return ptr;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            lock (s_eglLock)
            {
                bool wasCurrent = _eglGetCurrentContext() == _context;
                uint prevApi = _eglQueryAPI();
                _eglBindAPI(EGL_OPENGL_API);
                if (wasCurrent)
                {
                    _eglMakeCurrent(_display, 0, 0, 0);
                }
                if (_context != 0) _eglDestroyContext(_display, _context);
                if (_surface != 0) _eglDestroySurface(_display, _surface);
                if (prevApi != 0 && prevApi != EGL_NONE && prevApi != EGL_OPENGL_API)
                {
                    _eglBindAPI(prevApi);
                }
            }
        }
    }

    private sealed class LinuxGlxContext : IPlatformContext
    {
        private const int GLX_RENDER_TYPE = 0x8011;
        private const int GLX_RGBA_BIT = 0x00000001;
        private const int GLX_DRAWABLE_TYPE = 0x8010;
        private const int GLX_PBUFFER_BIT = 0x00000004;
        private const int GLX_DOUBLEBUFFER = 5;
        private const int GLX_RED_SIZE = 8;
        private const int GLX_GREEN_SIZE = 9;
        private const int GLX_BLUE_SIZE = 10;
        private const int GLX_ALPHA_SIZE = 11;
        private const int GLX_PBUFFER_HEIGHT = 0x8040;
        private const int GLX_PBUFFER_WIDTH = 0x8041;
        private const int GLX_CONTEXT_MAJOR_VERSION_ARB = 0x2091;
        private const int GLX_CONTEXT_MINOR_VERSION_ARB = 0x2092;
        private const int GLX_CONTEXT_PROFILE_MASK_ARB = 0x9126;
        private const int GLX_CONTEXT_CORE_PROFILE_BIT_ARB = 0x00000001;


        private static readonly object s_glxLock = new();
        private static nint s_x11Lib;
        private static nint s_glLib;
        private static volatile int s_x11ErrorOccurred;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int IgnoreX11Error(nint display, nint errorEvent)
        {
            s_x11ErrorOccurred = 1;
            return 0;
        }

        private readonly nint _glLib;
        private readonly nint _display;
        private readonly nuint _pbuffer;
        private readonly nint _context;
        private bool _disposed;

        private readonly delegate* unmanaged<nint, int> _xCloseDisplay;
        private readonly delegate* unmanaged<nint, nuint, void> _glXDestroyPbuffer;
        private readonly delegate* unmanaged<nint, nint, void> _glXDestroyContext;
        private readonly delegate* unmanaged<nint, nuint, nuint, nint, int> _glXMakeContextCurrent;
        private readonly delegate* unmanaged<nint> _glXGetCurrentDisplay;
        private readonly delegate* unmanaged<nuint> _glXGetCurrentDrawable;
        private readonly delegate* unmanaged<nuint> _glXGetCurrentReadDrawable;
        private readonly delegate* unmanaged<nint> _glXGetCurrentContext;
        private readonly delegate* unmanaged<byte*, nint> _glXGetProcAddress;

        public string ApiName => "GLX Pbuffer";

        private LinuxGlxContext(
            nint glLib, nint display, nuint pbuffer, nint context,
            delegate* unmanaged<nint, int> xCloseDisplay,
            delegate* unmanaged<nint, nuint, void> glXDestroyPbuffer,
            delegate* unmanaged<nint, nint, void> glXDestroyContext,
            delegate* unmanaged<nint, nuint, nuint, nint, int> glXMakeContextCurrent,
            delegate* unmanaged<nint> glXGetCurrentDisplay,
            delegate* unmanaged<nuint> glXGetCurrentDrawable,
            delegate* unmanaged<nuint> glXGetCurrentReadDrawable,
            delegate* unmanaged<nint> glXGetCurrentContext,
            delegate* unmanaged<byte*, nint> glXGetProcAddress)
        {
            _glLib = glLib;
            _display = display;
            _pbuffer = pbuffer;
            _context = context;
            _xCloseDisplay = xCloseDisplay;
            _glXDestroyPbuffer = glXDestroyPbuffer;
            _glXDestroyContext = glXDestroyContext;
            _glXMakeContextCurrent = glXMakeContextCurrent;
            _glXGetCurrentDisplay = glXGetCurrentDisplay;
            _glXGetCurrentDrawable = glXGetCurrentDrawable;
            _glXGetCurrentReadDrawable = glXGetCurrentReadDrawable;
            _glXGetCurrentContext = glXGetCurrentContext;
            _glXGetProcAddress = glXGetProcAddress;
        }

        private static NativeBinding CaptureGlxState(
            delegate* unmanaged<nint> glXGetCurrentDisplay,
            delegate* unmanaged<nuint> glXGetCurrentDrawable,
            delegate* unmanaged<nuint> glXGetCurrentReadDrawable,
            delegate* unmanaged<nint> glXGetCurrentContext)
        {
            nint ctx = glXGetCurrentContext();
            if (ctx == 0)
            {
                return default;
            }
            return new NativeBinding(ctx, glXGetCurrentDisplay(),
                (nint)glXGetCurrentDrawable(), (nint)glXGetCurrentReadDrawable());
        }

        private static void RestoreGlxState(
            NativeBinding saved,
            delegate* unmanaged<nint, nuint, nuint, nint, int> glXMakeContextCurrent)
        {
            if (saved.Display != 0 && saved.Context != 0)
            {
                if (glXMakeContextCurrent(saved.Display, (nuint)saved.Draw, (nuint)saved.Read, saved.Context) == 0)
                    throw new InvalidOperationException("Could not restore the previous GLX context.");
            }
        }

        internal static LinuxGlxContext Create(nint sharedDisplay = 0, nint share = 0)
        {
            nint x11Lib;
            nint glLib;
            lock (s_glxLock)
            {
                if (s_x11Lib == 0 && !NativeLibrary.TryLoad("libX11.so.6", out s_x11Lib))
                    throw new DllNotFoundException("libX11.so.6 was not found.");
                if (s_glLib == 0 && !NativeLibrary.TryLoad("libGL.so.1", out s_glLib) && !NativeLibrary.TryLoad("libGL.so", out s_glLib))
                    throw new DllNotFoundException("libGL.so.1 was not found.");
                x11Lib = s_x11Lib;
                glLib = s_glLib;
            }

            nint display = 0;
            nuint pbuffer = 0;
            nint context = 0;
            delegate* unmanaged<nint, int> xCloseDisplay = null;
            delegate* unmanaged<nint, nuint, void> glXDestroyPbuffer = null;
            delegate* unmanaged<nint, nint, void> glXDestroyContext = null;

            try
            {
                var xOpenDisplay = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport(x11Lib, "XOpenDisplay");
                xCloseDisplay = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(x11Lib, "XCloseDisplay");
                var xDefaultScreen = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(x11Lib, "XDefaultScreen");
                var xFree = (delegate* unmanaged<void*, int>)NativeLibrary.GetExport(x11Lib, "XFree");
                var xSync = (delegate* unmanaged<nint, int, int>)NativeLibrary.GetExport(x11Lib, "XSync");
                var xSetErrorHandler = (delegate* unmanaged<nint, nint>)NativeLibrary.GetExport(x11Lib, "XSetErrorHandler");

                var glXChooseFBConfig = (delegate* unmanaged<nint, int, int*, int*, nint*>)NativeLibrary.GetExport(glLib, "glXChooseFBConfig");
                var glXCreatePbuffer = (delegate* unmanaged<nint, nint, int*, nuint>)NativeLibrary.GetExport(glLib, "glXCreatePbuffer");
                glXDestroyPbuffer = (delegate* unmanaged<nint, nuint, void>)NativeLibrary.GetExport(glLib, "glXDestroyPbuffer");
                glXDestroyContext = (delegate* unmanaged<nint, nint, void>)NativeLibrary.GetExport(glLib, "glXDestroyContext");
                var glXMakeContextCurrent = (delegate* unmanaged<nint, nuint, nuint, nint, int>)NativeLibrary.GetExport(glLib, "glXMakeContextCurrent");
                var glXGetCurrentDisplay = (delegate* unmanaged<nint>)NativeLibrary.GetExport(glLib, "glXGetCurrentDisplay");
                var glXGetCurrentDrawable = (delegate* unmanaged<nuint>)NativeLibrary.GetExport(glLib, "glXGetCurrentDrawable");
                var glXGetCurrentReadDrawable = (delegate* unmanaged<nuint>)NativeLibrary.GetExport(glLib, "glXGetCurrentReadDrawable");
                var glXGetCurrentContext = (delegate* unmanaged<nint>)NativeLibrary.GetExport(glLib, "glXGetCurrentContext");

                nint getProcPtr = 0;
                if (!NativeLibrary.TryGetExport(glLib, "glXGetProcAddressARB", out getProcPtr))
                {
                    getProcPtr = NativeLibrary.GetExport(glLib, "glXGetProcAddress");
                }
                var glXGetProcAddress = (delegate* unmanaged<byte*, nint>)getProcPtr;

                display = share != 0 ? sharedDisplay : xOpenDisplay(null);
                if (share != 0) xCloseDisplay = null; // The viewport owns the X11 connection.
                if (display == 0)
                {
                    throw new InvalidOperationException("XOpenDisplay returned null (no X11 DISPLAY available).");
                }

                int screen = xDefaultScreen(display);
                // Prefer a double-buffered Pbuffer FBConfig without forcing a 32-bit ARGB visual
                // (all rendering targets offscreen FBOs; double-buffered prevents Mesa drisw glFinish()
                // from issuing X_ShmPutImage on a single-buffered pbuffer against 24-bit Xvfb screens).
                int* fbAttribs = stackalloc int[]
                {
                    GLX_RENDER_TYPE, GLX_RGBA_BIT,
                    GLX_DRAWABLE_TYPE, GLX_PBUFFER_BIT,
                    GLX_DOUBLEBUFFER, 1,
                    GLX_RED_SIZE, 8, GLX_GREEN_SIZE, 8, GLX_BLUE_SIZE, 8,
                    0
                };
                int configCount = 0;
                nint* configs = glXChooseFBConfig(display, screen, fbAttribs, &configCount);
                if (configs == null || configCount <= 0)
                {
                    int* fallbackFbAttribs = stackalloc int[]
                    {
                        GLX_RENDER_TYPE, GLX_RGBA_BIT,
                        GLX_DRAWABLE_TYPE, GLX_PBUFFER_BIT,
                        GLX_RED_SIZE, 8, GLX_GREEN_SIZE, 8, GLX_BLUE_SIZE, 8, GLX_ALPHA_SIZE, 8,
                        0
                    };
                    configs = glXChooseFBConfig(display, screen, fallbackFbAttribs, &configCount);
                }
                if (configs == null || configCount <= 0)
                {
                    throw new InvalidOperationException("glXChooseFBConfig found no Pbuffer RGBA config.");
                }

                nint fbConfig = configs[0];
                xFree(configs);

                nint createCtxArbPtr = GetGlxProc(glXGetProcAddress, "glXCreateContextAttribsARB");
                if (createCtxArbPtr == 0)
                {
                    throw new InvalidOperationException("glXCreateContextAttribsARB is unavailable.");
                }
                var glXCreateContextAttribsARB = (delegate* unmanaged<nint, nint, nint, int, int*, nint>)createCtxArbPtr;

                // Try highest Core Profile down to 4.1 Core (minimum for GLSL 410).
                // Install a non-fatal X11 error handler around glXCreateContextAttribsARB so probing
                // unsupported GL versions (e.g. 4.6 on a GLX 4.5 server) does not abort the process.
                ReadOnlySpan<(int Maj, int Min)> versions = [(4, 6), (4, 5), (4, 3), (4, 1)];
                int* ctxAttribs = stackalloc int[7];
                ctxAttribs[0] = GLX_CONTEXT_MAJOR_VERSION_ARB;
                ctxAttribs[2] = GLX_CONTEXT_MINOR_VERSION_ARB;
                ctxAttribs[4] = GLX_CONTEXT_PROFILE_MASK_ARB;
                ctxAttribs[5] = GLX_CONTEXT_CORE_PROFILE_BIT_ARB;
                ctxAttribs[6] = 0;

                lock (s_glxLock)
                {
                    nint handlerPtr = (nint)(delegate* unmanaged[Cdecl]<nint, nint, int>)&IgnoreX11Error;
                    nint prevHandler = xSetErrorHandler(handlerPtr);
                    try
                    {
                        foreach (var (reqMaj, reqMin) in versions)
                        {
                            s_x11ErrorOccurred = 0;
                            ctxAttribs[1] = reqMaj;
                            ctxAttribs[3] = reqMin;
                            context = glXCreateContextAttribsARB(display, fbConfig, share, 1, ctxAttribs);
                            xSync(display, 0);
                            if (context != 0 && s_x11ErrorOccurred == 0)
                            {
                                break;
                            }
                            if (context != 0)
                            {
                                glXDestroyContext(display, context);
                                context = 0;
                            }
                        }
                    }
                    finally
                    {
                        xSetErrorHandler(prevHandler);
                    }
                }

                if (context == 0)
                {
                    throw new InvalidOperationException("glXCreateContextAttribsARB failed to create an OpenGL 4.1+ Core Profile context.");
                }

                int* pbAttribs = stackalloc int[] { GLX_PBUFFER_WIDTH, 1, GLX_PBUFFER_HEIGHT, 1, 0 };
                pbuffer = glXCreatePbuffer(display, fbConfig, pbAttribs);
                if (pbuffer == 0)
                {
                    throw new InvalidOperationException("glXCreatePbuffer failed.");
                }

                var saved = CaptureGlxState(glXGetCurrentDisplay, glXGetCurrentDrawable, glXGetCurrentReadDrawable, glXGetCurrentContext);
                try
                {
                    if (glXMakeContextCurrent(display, pbuffer, pbuffer, context) == 0)
                    {
                        throw new InvalidOperationException("glXMakeContextCurrent failed.");
                    }
                    if (glXMakeContextCurrent(display, 0, 0, 0) == 0)
                        throw new InvalidOperationException("Could not release the GLX probe context.");
                }
                finally
                {
                    RestoreGlxState(saved, glXMakeContextCurrent);
                }

                return new LinuxGlxContext(
                    glLib, display, pbuffer, context,
                    xCloseDisplay, glXDestroyPbuffer, glXDestroyContext,
                    glXMakeContextCurrent, glXGetCurrentDisplay, glXGetCurrentDrawable, glXGetCurrentReadDrawable, glXGetCurrentContext,
                    glXGetProcAddress);
            }
            catch
            {
                if (context != 0 && glXDestroyContext != null) glXDestroyContext(display, context);
                if (pbuffer != 0 && glXDestroyPbuffer != null) glXDestroyPbuffer(display, pbuffer);
                if (display != 0 && xCloseDisplay != null) xCloseDisplay(display);
                throw;
            }
        }

        private static nint GetGlxProc(delegate* unmanaged<byte*, nint> glXGetProcAddress, string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length >= 128)
            {
                return 0;
            }
            Span<byte> buf = stackalloc byte[128];
            int len = Encoding.ASCII.GetBytes(name, buf);
            if (len >= buf.Length)
            {
                return 0;
            }
            buf[len] = 0;
            fixed (byte* p = buf)
            {
                return glXGetProcAddress(p);
            }
        }

        public bool IsCurrent => _glXGetCurrentContext() == _context;

        public NativeBinding MakeCurrent()
        {
            var saved = CaptureGlxState(_glXGetCurrentDisplay, _glXGetCurrentDrawable, _glXGetCurrentReadDrawable, _glXGetCurrentContext);
            if (_glXMakeContextCurrent(_display, _pbuffer, _pbuffer, _context) == 0)
            {
                RestoreGlxState(saved, _glXMakeContextCurrent);
                throw new InvalidOperationException("glXMakeContextCurrent failed.");
            }
            return saved;
        }

        public void ReleaseCurrent(NativeBinding saved)
        {
            if (saved.Context == 0 && _glXGetCurrentContext() == _context && _glXMakeContextCurrent(_display, 0, 0, 0) == 0)
                throw new InvalidOperationException("Could not release the GLX context.");
            RestoreGlxState(saved, _glXMakeContextCurrent);
        }

        public nint GetProcAddress(string name)
        {
            nint ptr = GetGlxProc(_glXGetProcAddress, name);
            if (ptr == 0)
            {
                NativeLibrary.TryGetExport(_glLib, name, out ptr);
            }
            return ptr;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            bool wasCurrent = _glXGetCurrentContext() == _context;
            if (wasCurrent)
            {
                _glXMakeContextCurrent(_display, 0, 0, 0);
            }
            if (_context != 0) _glXDestroyContext(_display, _context);
            if (_pbuffer != 0) _glXDestroyPbuffer(_display, _pbuffer);
            if (_display != 0 && _xCloseDisplay != null) _xCloseDisplay(_display);
        }
    }

    // -------------------------------------------------------------------------
    // macOS: CGL Offscreen Core Profile 4.1 (Zero AppKit / NSWindow dependency)
    // -------------------------------------------------------------------------

    internal static IReadOnlyList<int[]> BuildMacOsCglPixelFormatAttributeAttempts(bool preferSoftware) =>
        MacOsCglContext.BuildPixelFormatAttributeAttempts(preferSoftware);

    internal static nint QueryCurrentMacOsCglContext() =>
        MacOsCglContext.QueryCurrentContext();

    private static IPlatformContext CreateMacOsContext(bool preferSoftware) =>
        MacOsCglContext.Create(preferSoftware);

    internal sealed class MacOsCglContext : IPlatformContext
    {
        internal const string OpenGlFramework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
        internal const string OpenGlFrameworkVersionA = "/System/Library/Frameworks/OpenGL.framework/Versions/A/OpenGL";
        internal const string OpenGlLibGlDylib = "/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib";
        internal const int kCGLPFAAllRenderers = 1;
        internal const int kCGLPFAColorSize = 8;
        internal const int kCGLPFAAlphaSize = 11;
        internal const int kCGLPFADepthSize = 12;
        internal const int kCGLPFAStencilSize = 13;
        internal const int kCGLPFARendererID = 70;
        internal const int kCGLPFAAccelerated = 73;
        internal const int kCGLPFAClosestPolicy = 74;
        internal const int kCGLPFAAllowOfflineRenderers = 96;
        internal const int kCGLPFAOpenGLProfile = 99;
        internal const int kCGLOGLPVersion_3_2_Core = 0x3200;
        internal const int kCGLOGLPVersion_GL4_Core = 0x4100;
        internal const int kCGLRendererGenericFloatID = 0x00020400;

        private static readonly object s_cglLock = new();
        private static nint s_glFrameworkLib;
        private static nint s_glDylib;

        private readonly nint _glFrameworkLib;
        private readonly nint _glDylib;
        private readonly nint _context;
        private bool _disposed;
        private readonly delegate* unmanaged<nint, int> _cglSetCurrentContext;
        private readonly delegate* unmanaged<nint> _cglGetCurrentContext;
        private readonly delegate* unmanaged<nint, int> _cglDestroyContext;
        private readonly delegate* unmanaged<int, byte*> _cglErrorString;

        public string ApiName => "CGL Core";

        private MacOsCglContext(
            nint glFrameworkLib,
            nint glDylib,
            nint context,
            delegate* unmanaged<nint, int> cglSetCurrentContext,
            delegate* unmanaged<nint> cglGetCurrentContext,
            delegate* unmanaged<nint, int> cglDestroyContext,
            delegate* unmanaged<int, byte*> cglErrorString)
        {
            _glFrameworkLib = glFrameworkLib;
            _glDylib = glDylib;
            _context = context;
            _cglSetCurrentContext = cglSetCurrentContext;
            _cglGetCurrentContext = cglGetCurrentContext;
            _cglDestroyContext = cglDestroyContext;
            _cglErrorString = cglErrorString;
        }

        internal static IReadOnlyList<int[]> BuildPixelFormatAttributeAttempts(bool preferSoftware)
        {
            ReadOnlySpan<int> profiles = [kCGLOGLPVersion_GL4_Core, kCGLOGLPVersion_3_2_Core];
            var attempts = new List<int[]>(8);

            if (preferSoftware)
            {
                // Explicitly request Apple's GenericFloat software renderer first when software mode is requested.
                foreach (int profile in profiles)
                {
                    attempts.Add([
                        kCGLPFAOpenGLProfile, profile,
                        kCGLPFARendererID, kCGLRendererGenericFloatID,
                        kCGLPFAAllRenderers,
                        kCGLPFAAllowOfflineRenderers,
                        kCGLPFAClosestPolicy,
                        kCGLPFAColorSize, 24,
                        kCGLPFAAlphaSize, 8,
                        kCGLPFADepthSize, 24,
                        kCGLPFAStencilSize, 8,
                        0
                    ]);
                }

                foreach (int profile in profiles)
                {
                    attempts.Add([
                        kCGLPFAOpenGLProfile, profile,
                        kCGLPFAAllRenderers,
                        kCGLPFAAllowOfflineRenderers,
                        kCGLPFAClosestPolicy,
                        kCGLPFAColorSize, 24,
                        kCGLPFAAlphaSize, 8,
                        kCGLPFADepthSize, 24,
                        kCGLPFAStencilSize, 8,
                        0
                    ]);
                }
            }
            else
            {
                // Primary path: hardware-accelerated Core Profile, allowing offline GPUs (headless Macs / dual-GPU MacBooks).
                foreach (int profile in profiles)
                {
                    attempts.Add([
                        kCGLPFAOpenGLProfile, profile,
                        kCGLPFAAccelerated,
                        kCGLPFAAllowOfflineRenderers,
                        kCGLPFAClosestPolicy,
                        kCGLPFAColorSize, 24,
                        kCGLPFAAlphaSize, 8,
                        kCGLPFADepthSize, 24,
                        kCGLPFAStencilSize, 8,
                        0
                    ]);
                }

                // Headless / CI VM fallback: allow software and offline renderers.
                foreach (int profile in profiles)
                {
                    attempts.Add([
                        kCGLPFAOpenGLProfile, profile,
                        kCGLPFAAllRenderers,
                        kCGLPFAAllowOfflineRenderers,
                        kCGLPFAClosestPolicy,
                        kCGLPFAColorSize, 24,
                        kCGLPFAAlphaSize, 8,
                        kCGLPFADepthSize, 24,
                        kCGLPFAStencilSize, 8,
                        0
                    ]);
                }
            }

            // Last-resort minimal attribute list (all rendering targets offscreen FBOs).
            foreach (int profile in profiles)
            {
                attempts.Add([
                    kCGLPFAOpenGLProfile, profile,
                    kCGLPFAAllRenderers,
                    kCGLPFAAllowOfflineRenderers,
                    0
                ]);
            }

            return attempts;
        }

        private static (nint FrameworkLib, nint GlDylib) LoadMacOsOpenGlLibraries()
        {
            lock (s_cglLock)
            {
                if (s_glFrameworkLib == 0)
                {
                    if (!NativeLibrary.TryLoad(OpenGlFramework, out s_glFrameworkLib) &&
                        !NativeLibrary.TryLoad(OpenGlFrameworkVersionA, out s_glFrameworkLib))
                    {
                        throw new DllNotFoundException($"Could not load {OpenGlFramework}.");
                    }
                }

                if (s_glDylib == 0)
                {
                    NativeLibrary.TryLoad(OpenGlLibGlDylib, out s_glDylib);
                }

                return (s_glFrameworkLib, s_glDylib);
            }
        }

        internal static nint QueryCurrentContext()
        {
            if (!OperatingSystem.IsMacOS())
            {
                return 0;
            }

            try
            {
                var (glFramework, _) = LoadMacOsOpenGlLibraries();
                if (NativeLibrary.TryGetExport(glFramework, "CGLGetCurrentContext", out nint fn))
                {
                    return ((delegate* unmanaged<nint>)fn)();
                }
            }
            catch
            {
            }

            return 0;
        }

        private static string FormatCglError(delegate* unmanaged<int, byte*> cglErrorString, int err)
        {
            if (cglErrorString != null)
            {
                byte* ptr = cglErrorString(err);
                string? text = ptr != null ? Marshal.PtrToStringUTF8((nint)ptr) : null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return $"{err} ({text})";
                }
            }
            return err.ToString();
        }

        internal static MacOsCglContext Create(bool preferSoftware, nint share = 0)
        {
            var (glLib, glDylib) = LoadMacOsOpenGlLibraries();

            var cglChoosePixelFormat = (delegate* unmanaged<int*, nint*, int*, int>)NativeLibrary.GetExport(glLib, "CGLChoosePixelFormat");
            var cglDestroyPixelFormat = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(glLib, "CGLDestroyPixelFormat");
            var cglCreateContext = (delegate* unmanaged<nint, nint, nint*, int>)NativeLibrary.GetExport(glLib, "CGLCreateContext");
            var cglDestroyContext = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(glLib, "CGLDestroyContext");
            var cglSetCurrentContext = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(glLib, "CGLSetCurrentContext");
            var cglGetCurrentContext = (delegate* unmanaged<nint>)NativeLibrary.GetExport(glLib, "CGLGetCurrentContext");
            delegate* unmanaged<int, byte*> cglErrorString = NativeLibrary.TryGetExport(glLib, "CGLErrorString", out nint errStrPtr)
                ? (delegate* unmanaged<int, byte*>)errStrPtr
                : null;

            nint pixelFormat = 0;
            int lastErr = 0;
            foreach (int[] attempt in BuildPixelFormatAttributeAttempts(preferSoftware))
            {
                int numScreens = 0;
                fixed (int* attribs = attempt)
                {
                    int err = cglChoosePixelFormat(attribs, &pixelFormat, &numScreens);
                    if (err == 0 && pixelFormat != 0)
                    {
                        break;
                    }
                    lastErr = err;
                    pixelFormat = 0;
                }
            }

            if (pixelFormat == 0)
            {
                throw new InvalidOperationException(
                    $"CGLChoosePixelFormat failed to find an OpenGL Core Profile pixel format (last error {FormatCglError(cglErrorString, lastErr)}).");
            }

            nint context = 0;
            try
            {
                int err = cglCreateContext(pixelFormat, share, &context);
                if (err != 0 || context == 0)
                {
                    throw new InvalidOperationException(
                        $"CGLCreateContext failed (error {FormatCglError(cglErrorString, err)}).");
                }
            }
            finally
            {
                cglDestroyPixelFormat(pixelFormat);
            }

            return new MacOsCglContext(
                glLib, glDylib, context,
                cglSetCurrentContext, cglGetCurrentContext, cglDestroyContext, cglErrorString);
        }

        public bool IsCurrent => _cglGetCurrentContext() == _context;

        public NativeBinding MakeCurrent()
        {
            var saved = _cglGetCurrentContext();
            int err = _cglSetCurrentContext(_context);
            if (err != 0)
            {
                if (saved != 0)
                {
                    _cglSetCurrentContext(saved);
                }
                throw new InvalidOperationException(
                    $"CGLSetCurrentContext failed (error {FormatCglError(_cglErrorString, err)}).");
            }
            return new NativeBinding(saved);
        }

        public void ReleaseCurrent(NativeBinding saved)
        {
            if (_cglGetCurrentContext() == _context)
            {
                if (_cglSetCurrentContext(saved.Context) != 0)
                    throw new InvalidOperationException("Could not restore the previous CGL context.");
            }
        }

        public nint GetProcAddress(string name)
        {
            if (NativeLibrary.TryGetExport(_glFrameworkLib, name, out nint ptr) && ptr != 0)
            {
                return ptr;
            }
            if (_glDylib != 0 && NativeLibrary.TryGetExport(_glDylib, name, out ptr) && ptr != 0)
            {
                return ptr;
            }
            return 0;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_cglGetCurrentContext() == _context)
            {
                _cglSetCurrentContext(0);
            }
            if (_context != 0)
            {
                _cglDestroyContext(_context);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Windows: WGL Offscreen Core Profile 4.1+ (Zero Avalonia / OpenTK dependency)
    // -------------------------------------------------------------------------

    private static IPlatformContext CreateWindowsContext() => WindowsWglContext.Create();

    private sealed class WindowsWglContext : IPlatformContext
    {
        private const uint PFD_DRAW_TO_WINDOW = 0x00000004;
        private const uint PFD_SUPPORT_OPENGL = 0x00000020;
        private const uint PFD_DOUBLEBUFFER = 0x00000001;
        private const byte PFD_TYPE_RGBA = 0;
        private const int WGL_CONTEXT_MAJOR_VERSION_ARB = 0x2091;
        private const int WGL_CONTEXT_MINOR_VERSION_ARB = 0x2092;
        private const int WGL_CONTEXT_PROFILE_MASK_ARB = 0x9126;
        private const int WGL_CONTEXT_CORE_PROFILE_BIT_ARB = 0x00000001;

        private readonly record struct SavedWglState(nint Hdc, nint Hglrc);

        private static readonly object s_wglLock = new();
        private static nint s_opengl32Lib;

        private readonly nint _opengl32Lib;
        private readonly nint _hwnd;
        private readonly nint _hdc;
        private readonly nint _hglrc;
        private bool _disposed;

        public string ApiName => "WGL Core";

        private WindowsWglContext(nint opengl32Lib, nint hwnd, nint hdc, nint hglrc)
        {
            _opengl32Lib = opengl32Lib;
            _hwnd = hwnd;
            _hdc = hdc;
            _hglrc = hglrc;
        }

        internal static Func<IPlatformContext> CaptureFactory()
        {
            nint context = WglGetCurrentContext();
            nint dc = WglGetCurrentDC();
            int pixelFormat = dc == 0 ? 0 : GetPixelFormat(dc);
            if (context == 0 || pixelFormat == 0)
                throw new PlatformNotSupportedException("The viewport requires a current WGL context and pixel format.");
            return () => Create(context, pixelFormat);
        }

        private sealed class WindowWorkItem
        {
            private int _state;
            public readonly Func<nint> Action;
            public readonly ManualResetEventSlim Done = new(false);
            public nint Result;
            public Exception? Error;

            public WindowWorkItem(Func<nint> action) => Action = action;
            public bool TryStart() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
            public bool TryCancel() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;
        }

        private const uint WM_QUIT = 0x0012;
        private const uint WM_APP_EXEC_WORK = 0x8001;
        private static readonly object s_windowHostLock = new();
        private static readonly System.Collections.Concurrent.ConcurrentQueue<WindowWorkItem> s_windowWork = new();
        private static Thread? s_windowThread;
        private static uint s_windowThreadId;
        private static bool s_windowThreadStarted;

        public static void ShutdownHiddenWindowThread()
        {
            Thread? threadToJoin;
            uint threadId;
            lock (s_windowHostLock)
            {
                if (!s_windowThreadStarted || s_windowThreadId == 0)
                {
                    return;
                }

                threadId = s_windowThreadId;
                threadToJoin = s_windowThread;
            }

            if (!PostThreadMessageW(threadId, WM_QUIT, 0, 0))
            {
                AssetStudio.Logger.Warning($"PostThreadMessageW(WM_QUIT) failed for hidden WGL window thread (win32={Marshal.GetLastWin32Error()}).");
                return;
            }

            if (threadToJoin != null && threadToJoin.IsAlive && Thread.CurrentThread != threadToJoin)
            {
                threadToJoin.Join();
            }
        }

        private static uint EnsureWindowHostThread()
        {
            lock (s_windowHostLock)
            {
                if (s_windowThreadStarted && s_windowThreadId != 0)
                {
                    return s_windowThreadId;
                }

                using var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    uint myThreadId = 0;
                    try
                    {
                        PeekMessageW(out _, 0, 0, 0, 0);
                        myThreadId = GetCurrentThreadId();
                        s_windowThreadId = myThreadId;
                        ready.Set();

                        while (GetMessageW(out var msg, 0, 0, 0) > 0)
                        {
                            if (msg.Message == WM_APP_EXEC_WORK)
                            {
                                while (s_windowWork.TryDequeue(out var item))
                                {
                                    if (!item.TryStart())
                                    {
                                        continue;
                                    }
                                    try
                                    {
                                        item.Result = item.Action();
                                    }
                                    catch (Exception ex)
                                    {
                                        item.Error = ex;
                                    }
                                    finally
                                    {
                                        item.Done.Set();
                                    }
                                }
                                continue;
                            }

                            TranslateMessage(ref msg);
                            DispatchMessageW(ref msg);
                        }
                    }
                    finally
                    {
                        lock (s_windowHostLock)
                        {
                            if (s_windowThreadId == myThreadId)
                            {
                                s_windowThreadId = 0;
                                s_windowThreadStarted = false;
                                s_windowThread = null;
                            }
                        }
                        ready.Set();
                        while (s_windowWork.TryDequeue(out var pending))
                        {
                            if (pending.TryStart())
                            {
                                pending.Error = new InvalidOperationException("The offscreen WGL window thread exited.");
                                pending.Done.Set();
                            }
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "WGL hidden window owner"
                };
                s_windowThread = thread;
                s_windowThreadStarted = true;
                thread.Start();
                ready.Wait();
                return s_windowThreadId;
            }
        }

        private static nint InvokeOnWindowThread(Func<nint> action, bool bestEffort = false)
        {
            uint threadId = EnsureWindowHostThread();
            if (GetCurrentThreadId() == threadId)
            {
                return action();
            }

            var item = new WindowWorkItem(action);
            s_windowWork.Enqueue(item);
            if (!PostThreadMessageW(threadId, WM_APP_EXEC_WORK, 0, 0))
            {
                if (item.TryCancel())
                {
                    if (bestEffort)
                    {
                        AssetStudio.Logger.Warning("PostThreadMessageW failed while scheduling hidden WGL window cleanup.");
                        return 0;
                    }
                    throw new InvalidOperationException("PostThreadMessageW failed for offscreen WGL window thread.");
                }
            }

            item.Done.Wait();
            if (item.Error != null)
            {
                if (bestEffort)
                {
                    AssetStudio.Logger.Warning($"Hidden WGL window action failed: {item.Error.Message}");
                    return 0;
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(item.Error).Throw();
            }

            return item.Result;
        }

        private static void DestroyHiddenWindow(nint hwnd)
        {
            if (hwnd == 0)
            {
                return;
            }

            int lastError = 0;
            nint ok = InvokeOnWindowThread(() =>
            {
                if (DestroyWindow(hwnd))
                {
                    return 1;
                }
                lastError = Marshal.GetLastWin32Error();
                return 0;
            }, bestEffort: true);
            if (ok == 0)
            {
                AssetStudio.Logger.Warning($"DestroyWindow failed for offscreen WGL window 0x{hwnd:X} (win32={lastError}).");
            }
        }

        internal static WindowsWglContext Create(nint share = 0, int sharedPixelFormat = 0)
        {
            nint opengl32Lib;
            lock (s_wglLock)
            {
                if (s_opengl32Lib == 0 && !NativeLibrary.TryLoad("opengl32.dll", out s_opengl32Lib))
                {
                    throw new DllNotFoundException("opengl32.dll could not be loaded.");
                }
                opengl32Lib = s_opengl32Lib;
            }

            nint hwnd = InvokeOnWindowThread(() => CreateWindowExW(0, "STATIC", "", 0, 0, 0, 1, 1, 0, 0, 0, 0));
            if (hwnd == 0)
            {
                throw new InvalidOperationException("CreateWindowExW failed for offscreen WGL context.");
            }

            nint hdc = 0;
            nint bootstrapRc = 0;
            nint coreRc = 0;
            var saved = new SavedWglState(WglGetCurrentDC(), WglGetCurrentContext());
            try
            {
                hdc = GetDC(hwnd);
                if (hdc == 0)
                {
                    throw new InvalidOperationException("GetDC failed for offscreen WGL window.");
                }

                var pfd = new PixelFormatDescriptor
                {
                    Size = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
                    Version = 1,
                    Flags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER,
                    PixelType = PFD_TYPE_RGBA,
                    ColorBits = 32,
                    AlphaBits = 8,
                    DepthBits = 24,
                    StencilBits = 8
                };

                int pixelFormat = share != 0 ? sharedPixelFormat : ChoosePixelFormat(hdc, ref pfd);
                if (pixelFormat == 0 || !SetPixelFormat(hdc, pixelFormat, ref pfd))
                {
                    throw new InvalidOperationException("ChoosePixelFormat/SetPixelFormat failed for offscreen WGL context.");
                }

                bootstrapRc = WglCreateContext(hdc);
                if (bootstrapRc == 0)
                {
                    throw new InvalidOperationException("wglCreateContext failed for offscreen WGL bootstrap context.");
                }

                if (!WglMakeCurrent(hdc, bootstrapRc))
                {
                    throw new InvalidOperationException("wglMakeCurrent failed for offscreen WGL bootstrap context.");
                }

                nint createCtxArbPtr = ResolveWglProc("wglCreateContextAttribsARB");
                if (createCtxArbPtr != 0)
                {
                    var createContextAttribs = (delegate* unmanaged[Stdcall]<nint, nint, int*, nint>)createCtxArbPtr;
                    ReadOnlySpan<(int Maj, int Min)> versions = [(4, 6), (4, 5), (4, 3), (4, 1)];
                    int* attribs = stackalloc int[7];
                    attribs[0] = WGL_CONTEXT_MAJOR_VERSION_ARB;
                    attribs[2] = WGL_CONTEXT_MINOR_VERSION_ARB;
                    attribs[4] = WGL_CONTEXT_PROFILE_MASK_ARB;
                    attribs[5] = WGL_CONTEXT_CORE_PROFILE_BIT_ARB;
                    attribs[6] = 0;

                    foreach (var (reqMaj, reqMin) in versions)
                    {
                        attribs[1] = reqMaj;
                        attribs[3] = reqMin;
                        coreRc = createContextAttribs(hdc, share, attribs);
                        if (coreRc != 0)
                        {
                            break;
                        }
                    }
                }

                if (share != 0 && coreRc == 0)
                    throw new PlatformNotSupportedException("WGL could not create a shared OpenGL 4.1+ context.");

                if (!WglMakeCurrent(saved.Hdc, saved.Hglrc))
                    throw new InvalidOperationException($"Could not restore the WGL context after probing (win32={Marshal.GetLastWin32Error()}).");
                if (coreRc != 0)
                {
                    if (!WglDeleteContext(bootstrapRc))
                        throw new InvalidOperationException($"Could not delete the WGL probe context (win32={Marshal.GetLastWin32Error()}).");
                    bootstrapRc = 0;
                }
                return new WindowsWglContext(opengl32Lib, hwnd, hdc, coreRc != 0 ? coreRc : bootstrapRc);
            }
            catch
            {
                if (WglGetCurrentContext() == bootstrapRc || WglGetCurrentContext() == coreRc)
                {
                    WglMakeCurrent(0, 0);
                }
                if (coreRc != 0 && !WglDeleteContext(coreRc))
                {
                    AssetStudio.Logger.Warning($"wglDeleteContext failed during WGL initialization rollback (win32={Marshal.GetLastWin32Error()}).");
                }
                if (bootstrapRc != 0 && !WglDeleteContext(bootstrapRc))
                {
                    AssetStudio.Logger.Warning($"wglDeleteContext failed for bootstrap context during rollback (win32={Marshal.GetLastWin32Error()}).");
                }
                if (hdc != 0 && ReleaseDC(hwnd, hdc) == 0)
                {
                    AssetStudio.Logger.Warning($"ReleaseDC failed during WGL initialization rollback (win32={Marshal.GetLastWin32Error()}).");
                }
                if (hwnd != 0) DestroyHiddenWindow(hwnd);
                if (saved.Hdc != 0 && saved.Hglrc != 0)
                {
                    WglMakeCurrent(saved.Hdc, saved.Hglrc);
                }
                throw;
            }
        }

        private static nint ResolveWglProc(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length >= 128)
            {
                return 0;
            }
            Span<byte> buf = stackalloc byte[128];
            int len = Encoding.ASCII.GetBytes(name, buf);
            if (len >= buf.Length)
            {
                return 0;
            }
            buf[len] = 0;
            fixed (byte* ptr = buf)
            {
                nint proc = WglGetProcAddress(ptr);
                // Per WGL spec, invalid return sentinels include 0, 1, 2, 3, and -1.
                if (proc != 0 && proc != 1 && proc != 2 && proc != 3 && proc != -1)
                {
                    return proc;
                }
                return 0;
            }
        }

        public bool IsCurrent => WglGetCurrentContext() == _hglrc && WglGetCurrentDC() == _hdc;

        public NativeBinding MakeCurrent()
        {
            var saved = new NativeBinding(WglGetCurrentContext(), WglGetCurrentDC());
            if (!WglMakeCurrent(_hdc, _hglrc))
            {
                if (saved.Display != 0 && saved.Context != 0)
                {
                    WglMakeCurrent(saved.Display, saved.Context);
                }
                throw new InvalidOperationException("wglMakeCurrent failed for offscreen WGL context.");
            }
            return saved;
        }

        public void ReleaseCurrent(NativeBinding saved)
        {
            if (!WglMakeCurrent(saved.Display, saved.Context))
                throw new InvalidOperationException($"Could not restore the previous WGL context (win32={Marshal.GetLastWin32Error()}).");
        }

        public nint GetProcAddress(string name)
        {
            nint proc = ResolveWglProc(name);
            if (proc != 0)
            {
                return proc;
            }
            return NativeLibrary.TryGetExport(_opengl32Lib, name, out nint export) ? export : 0;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            bool wasCurrent = WglGetCurrentContext() == _hglrc;
            if (wasCurrent)
            {
                WglMakeCurrent(0, 0);
            }
            if (_hglrc != 0 && !WglDeleteContext(_hglrc))
            {
                AssetStudio.Logger.Warning($"wglDeleteContext failed for offscreen WGL context (win32={Marshal.GetLastWin32Error()}).");
            }
            if (_hdc != 0 && ReleaseDC(_hwnd, _hdc) == 0)
            {
                AssetStudio.Logger.Warning($"ReleaseDC failed for offscreen WGL window (win32={Marshal.GetLastWin32Error()}).");
            }
            if (_hwnd != 0)
            {
                DestroyHiddenWindow(_hwnd);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Msg
        {
            public nint Hwnd;
            public uint Message;
            public nuint WParam;
            public nint LParam;
            public uint Time;
            public int PtX;
            public int PtY;
            public uint Private;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessageW(out Win32Msg msg, nint hwnd, uint msgFilterMin, uint msgFilterMax, uint removeMsg);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetMessageW(out Win32Msg msg, nint hwnd, uint msgFilterMin, uint msgFilterMax);

        [DllImport("user32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref Win32Msg msg);

        [DllImport("user32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint DispatchMessageW(ref Win32Msg msg);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelFormatDescriptor
        {
            public ushort Size;
            public ushort Version;
            public uint Flags;
            public byte PixelType;
            public byte ColorBits;
            public byte RedBits, RedShift, GreenBits, GreenShift, BlueBits, BlueShift;
            public byte AlphaBits, AlphaShift;
            public byte AccumBits, AccumRedBits, AccumGreenBits, AccumBlueBits, AccumAlphaBits;
            public byte DepthBits;
            public byte StencilBits;
            public byte AuxBuffers;
            public byte LayerType;
            public byte Reserved;
            public uint LayerMask;
            public uint VisibleMask;
            public uint DamageMask;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint CreateWindowExW(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint GetDC(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int ReleaseDC(nint hwnd, nint hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int ChoosePixelFormat(nint hdc, ref PixelFormatDescriptor pfd);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetPixelFormat(nint hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetPixelFormat(nint hdc, int format, ref PixelFormatDescriptor pfd);

        [DllImport("opengl32.dll", EntryPoint = "wglCreateContext", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint WglCreateContext(nint hdc);

        [DllImport("opengl32.dll", EntryPoint = "wglMakeCurrent", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WglMakeCurrent(nint hdc, nint hglrc);

        [DllImport("opengl32.dll", EntryPoint = "wglDeleteContext", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WglDeleteContext(nint hglrc);

        [DllImport("opengl32.dll", EntryPoint = "wglGetCurrentContext", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint WglGetCurrentContext();

        [DllImport("opengl32.dll", EntryPoint = "wglGetCurrentDC", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint WglGetCurrentDC();

        [DllImport("opengl32.dll", EntryPoint = "wglGetProcAddress", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint WglGetProcAddress(byte* name);
    }
}
