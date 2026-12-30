using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct OpenGlStageLimits(int Textures, int UniformBlocks, int StorageBlocks, int Images)
{
    internal int Count(string bank) => bank switch
    {
        "texture" => Textures,
        "uniform" => UniformBlocks,
        "storage" => StorageBlocks,
        "image" => Images,
        _ => throw new NotSupportedException($"Unknown OpenGL resource bank {bank}.")
    };
}

internal readonly record struct OpenGlComputeLimits(int CountX, int CountY, int CountZ,
    int SizeX, int SizeY, int SizeZ, int Invocations, int SharedBytes)
{
    internal void ValidateDispatch(uint x, uint y, uint z)
    {
        if (x > CountX || y > CountY || z > CountZ)
            throw new NotSupportedException($"OpenGL dispatch {x} × {y} × {z} exceeds {CountX} × {CountY} × {CountZ} groups.");
    }

    internal void ValidateGroup(uint x, uint y, uint z)
    {
        if (x == 0 || y == 0 || z == 0 || x > SizeX || y > SizeY || z > SizeZ)
            throw new NotSupportedException($"OpenGL local size {x} × {y} × {z} must be within 1 × 1 × 1 and {SizeX} × {SizeY} × {SizeZ}.");
        if ((ulong)x * y > (ulong)Invocations / z)
            throw new NotSupportedException($"OpenGL local size {x} × {y} × {z} exceeds {Invocations} invocations.");
    }
}

// Queried once while the producer's context is current. This describes the
// available desktop paths independently of the policy and the window compositor.
internal sealed record OpenGlDesktopProfile
{
    public required string Vendor { get; init; }
    public required string Renderer { get; init; }
    public required string Api { get; init; }
    public required string Version { get; init; }
    public required string ShadingLanguage { get; init; }
    public required int Major { get; init; }
    public required int Minor { get; init; }
    public int ProfileMask { get; init; }
    public string ContextProfile => (ProfileMask & 1) != 0 ? "Core" : (ProfileMask & 2) != 0 ? "Compatibility" : "Unknown";
    public long AdapterLuid { get; init; }
    public bool IsSoftware { get; init; }
    public bool ClipControl { get; init; }
    public bool NativeCompute { get; init; }
    public bool Geometry { get; init; }
    public bool Tessellation { get; init; }
    public bool MultiDrawIndirect { get; init; }
    public bool Sync { get; init; }
    public bool TimestampQueries { get; init; }
    public bool PersistentMapping { get; init; }
    public bool Bindless { get; init; }
    public bool ProgramBinary { get; init; }
    public IReadOnlyList<string> Extensions { get; init; } = [];
    public IReadOnlyDictionary<string, string>? AttachmentSupport { get; init; }
    public int MaxDrawBuffers { get; init; }
    public int MaxColorAttachments { get; init; }
    public int MaxTextureSize { get; init; }
    public int MaxSamples { get; init; }
    public int MaxAttributes { get; init; }
    public int UniformBufferAlignment { get; init; }
    public int StorageBufferAlignment { get; init; }
    public OpenGlStageLimits Vertex { get; init; }
    public OpenGlStageLimits Fragment { get; init; }
    public OpenGlStageLimits Hull { get; init; }
    public OpenGlStageLimits Domain { get; init; }
    public OpenGlStageLimits GeometryShader { get; init; }
    public OpenGlStageLimits Compute { get; init; }
    public OpenGlStageLimits Combined { get; init; }
    public OpenGlComputeLimits ComputeLimits { get; init; }
    public bool Desktop => !Version.StartsWith("OpenGL ES", StringComparison.OrdinalIgnoreCase);
    public bool GeneratedGraphics => SupportsGlsl450 && ClipControl;
    public bool GeneratedCompute => SupportsGlsl450 && NativeCompute;

    private bool SupportsGlsl450
    {
        get
        {
            if (!Desktop || Major < 4 || Major == 4 && Minor < 5) return false;
            var language = ShadingLanguage.AsSpan().TrimStart();
            int suffix = language.IndexOf(' ');
            if (suffix >= 0) language = language[..suffix];
            return double.TryParse(language, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double version)
                && version >= 4.5;
        }
    }

    internal void ValidateResources(DxbcShaderStage? stage, string bank, long count)
    {
        int limit = (stage switch
        {
            null => Combined,
            DxbcShaderStage.Vertex => Vertex,
            DxbcShaderStage.Pixel => Fragment,
            DxbcShaderStage.Hull => Hull,
            DxbcShaderStage.Domain => Domain,
            DxbcShaderStage.Geometry => GeometryShader,
            DxbcShaderStage.Compute => Compute,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        }).Count(bank);
        if (count > limit)
            throw new NotSupportedException($"OpenGL {stage?.ToString() ?? "combined"} {bank} binding count {count} exceeds {limit}.");
    }

    internal static unsafe OpenGlDesktopProfile Capture(GlDispatchTable gl, OpenGlContextCapabilities caps,
        HashSet<string> extensions, Func<string, nint> resolve)
    {
        var queries = new Queries(gl, caps);
        bool mdi = caps.SupportsGl43 || extensions.Contains("GL_ARB_multi_draw_indirect");
        bool storage = caps.MajorVersion > 4 || caps.MajorVersion == 4 && caps.MinorVersion >= 4 ||
            extensions.Contains("GL_ARB_buffer_storage");
        return new OpenGlDesktopProfile
        {
            Vendor = caps.Vendor, Renderer = caps.Renderer, Api = caps.ContextApi, Version = caps.VersionString,
            Major = caps.MajorVersion, Minor = caps.MinorVersion,
            ShadingLanguage = gl.GetAnsiString(GlDispatchTable.GL_SHADING_LANGUAGE_VERSION),
            ProfileMask = gl.GetInteger(0x9126),
            AdapterLuid = ReadLuid(gl, extensions, resolve),
            IsSoftware = caps.IsSoftwareRenderer, ClipControl = caps.SupportsClipControl,
            Geometry = caps.SupportsGl41, Tessellation = caps.SupportsTessellation,
            NativeCompute = caps.SupportsGl43 && caps.SupportsCompute,
            MultiDrawIndirect = mdi && resolve("glMultiDrawArraysIndirect") != 0 && resolve("glMultiDrawElementsIndirect") != 0,
            Sync = gl.FenceSync != null && gl.WaitSync != null && gl.ClientWaitSync != null && gl.DeleteSync != null,
            TimestampQueries = gl.GenQueries != null && gl.DeleteQueries != null && gl.QueryCounter != null && gl.GetQueryObjectui64v != null,
            PersistentMapping = storage && resolve("glBufferStorage") != 0 && gl.MapBufferRange != null && gl.UnmapBuffer != null,
            Bindless = caps.SupportsBindlessTexture,
            ProgramBinary = gl.SupportsProgramBinary,
            Extensions = Array.AsReadOnly(extensions.Order(StringComparer.Ordinal).ToArray()),
            AttachmentSupport = caps.SupportsGl43 || extensions.Contains("GL_ARB_internalformat_query2")
                ? QueryAttachments(gl) : null,
            MaxColorAttachments = gl.GetInteger(GlDispatchTable.GL_MAX_COLOR_ATTACHMENTS),
            MaxDrawBuffers = gl.GetInteger(0x8824),
            MaxTextureSize = gl.GetInteger(GlDispatchTable.GL_MAX_TEXTURE_SIZE),
            MaxSamples = caps.MaxMsaaSamples,
            MaxAttributes = gl.GetInteger(0x8869),
            UniformBufferAlignment = gl.GetInteger(GlDispatchTable.GL_UNIFORM_BUFFER_OFFSET_ALIGNMENT),
            StorageBufferAlignment = caps.SupportsShaderStorageBuffer ? gl.GetInteger(0x90DF) : 0,
            Vertex = queries.Stage(GlDispatchTable.GL_MAX_VERTEX_TEXTURE_IMAGE_UNITS, 0x8A2B, 0x90D6, 0x90CA),
            Fragment = queries.Stage(GlDispatchTable.GL_MAX_TEXTURE_IMAGE_UNITS, 0x8A2D, 0x90DA, 0x90CE),
            GeometryShader = queries.Stage(GlDispatchTable.GL_MAX_GEOMETRY_TEXTURE_IMAGE_UNITS, 0x8A2C, 0x90D7, 0x90CD),
            Hull = queries.Stage(GlDispatchTable.GL_MAX_TESS_CONTROL_TEXTURE_IMAGE_UNITS, 0x8E89, 0x90D8, 0x90CB),
            Domain = queries.Stage(GlDispatchTable.GL_MAX_TESS_EVALUATION_TEXTURE_IMAGE_UNITS, 0x8E8A, 0x90D9, 0x90CC),
            Compute = caps.SupportsCompute ? queries.Stage(0x91BC, 0x91BB, 0x90DB, 0x91BD) : default,
            ComputeLimits = caps.SupportsCompute ? queries.Workgroups() : default,
            Combined = queries.Combined()
        };
    }

    private static unsafe IReadOnlyDictionary<string, string>? QueryAttachments(GlDispatchTable gl)
    {
        if (gl.GetInternalformativ == null) return null;
        var support = new Dictionary<string, string>(StringComparer.Ordinal);
        void Query(string name, uint format)
        {
            const uint Renderable = 0x8289;
            int result = 0;
            gl.GetInternalformativ(GlDispatchTable.GL_TEXTURE_2D, format, Renderable, 1, &result);
            support[name] = gl.GetError() == GlDispatchTable.GL_NO_ERROR
                ? result switch { 0x82B7 => "Full", 0x82B8 => "Caveat", 0 => "None", _ => "Unknown" }
                : "Unknown";
        }
        gl.DrainErrors();
        Query("RGBA8", 0x8058);
        Query("SRGB8_ALPHA8", 0x8C43);
        Query("RGBA16F", 0x881A);
        Query("R8", 0x8229);
        Query("DEPTH_COMPONENT32F", 0x8CAC);
        Query("DEPTH32F_STENCIL8", 0x8CAD);
        return support.AsReadOnly();
    }

    private static unsafe long ReadLuid(GlDispatchTable gl, HashSet<string> extensions, Func<string, nint> resolve)
    {
        if (!OperatingSystem.IsWindows() || !extensions.Contains("GL_EXT_memory_object_win32") &&
            !extensions.Contains("GL_EXT_semaphore_win32"))
            return 0;

        var get = (delegate* unmanaged<uint, byte*, void>)resolve("glGetUnsignedBytevEXT");
        if (get == null) return 0;
        const uint DeviceLuid = 0x9599;
        long luid = 0;
        gl.DrainErrors();
        get(DeviceLuid, (byte*)&luid);
        return gl.GetError() == GlDispatchTable.GL_NO_ERROR ? luid : 0;
    }

    // OpenGL 4.6 Core, implementation-dependent shader limits. Image and
    // storage queries are not legal on all supported desktop contexts.
    private readonly struct Queries(GlDispatchTable gl, OpenGlContextCapabilities caps)
    {
        internal OpenGlStageLimits Stage(uint textures, uint uniforms, uint storage, uint images) =>
            new(gl.GetInteger(textures), gl.GetInteger(uniforms),
                caps.SupportsShaderStorageBuffer ? gl.GetInteger(storage) : 0,
                caps.SupportsImageLoadStore ? gl.GetInteger(images) : 0);

        internal OpenGlStageLimits Combined()
        {
            var totals = Stage(GlDispatchTable.GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS, 0x8A2E, 0x90DC, 0x90CF);
            return new(totals.Textures, Math.Min(totals.UniformBlocks, gl.GetInteger(0x8A2F)),
                caps.SupportsShaderStorageBuffer ? Math.Min(totals.StorageBlocks, gl.GetInteger(0x90DD)) : 0,
                caps.SupportsImageLoadStore ? Math.Min(totals.Images, gl.GetInteger(0x8F38)) : 0);
        }

        internal OpenGlComputeLimits Workgroups() =>
            new(gl.GetIndexedInteger(0x91BE, 0), gl.GetIndexedInteger(0x91BE, 1), gl.GetIndexedInteger(0x91BE, 2),
                gl.GetIndexedInteger(0x91BF, 0), gl.GetIndexedInteger(0x91BF, 1), gl.GetIndexedInteger(0x91BF, 2),
                gl.GetInteger(0x90EB), gl.GetInteger(0x8262));
    }
}
